using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using InstantEdit.Services.Animations.Preview;
using Kind = InstantEdit.Services.Animations.Preview.PlaybackEventKind;

/// <summary>
/// The rules' state record: how it shows in the trace, how a recorded state seeds it, and the facts' copy with stand-ins. The
/// loop that carries the rules' orders out, the call text the port and the fake hands share, and the recorded traces replayed
/// through the loop: each line from the state recorded before it, each recording whole from its start line, the quiet frames between
/// lines, the rows no recording reaches, and the lines a ruling changed on purpose (<see cref="Superseded"/>).
/// </summary>
internal static class PlaybackRulesFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        States(check);
        Seeds(check);
        Stood(check);
        Runner(check);
        Nested(check);
        Noted(check);
        Grouped(check);
        CallText(check);
        // The rows the row cases reach (each slice's cases add theirs here), and the rows the replays reach.
        var cases = new HashSet<string>(StringComparer.Ordinal);
        var replayed = new HashSet<string>(StringComparer.Ordinal);
        Start(check, cases);
        Body(check, cases);
        End(check, cases);
        Live(check, cases);
        Build(check, cases);
        Redrawn(check, cases);
        OneWait(check, cases);
        Held(check, cases);
        Restarts(check, cases);
        Saved(check, cases);
        Waits(check, cases);
        LooseEnds(check, cases);
        Races(check, cases);
        RedrawRest(check, cases);
        Marks(check);
        Replays(check, replayed);
        Whole(check, replayed);
        Reseeded(check);
        Versions(check);
        Quiet(check);
        SupersededLines(check);
        Covered(check, cases, replayed);
        Relettered(check);
        Compared(check);
        Cost(check);
    }

    // The entries the rules step, by the trace's entry name, with the events stepped inside each, in order. The payloads come
    // with the slice that moves the entry.
    private static readonly Dictionary<string, Kind[]> Events = new(StringComparer.Ordinal)
    {
        ["Poll"] = [Kind.Poll],
        ["Update.Relive"] = [Kind.Relive],
        // SyncHold no longer (phase 3 Task 5): a clip paused before a redraw is paused in its play. A version 2 line that holds it replays it.
        ["Update.Sync"] = [Kind.SyncEnd],
        ["Update.Live"] = [Kind.Live],
        ["Update.Looks"] = [Kind.LooksEnded, Kind.LooksSettled],
        ["StartPreview"] = [Kind.PreviewPressed],
        ["QueuePreview"] = [Kind.PreviewQueued],
        ["ToggleLive"] = [Kind.LiveToggled],
        ["StartLive"] = [Kind.LiveOn],
        ["TogglePlay"] = [Kind.PlayToggled],
        ["PauseForStep"] = [Kind.StepPause],
        ["SetPlaying.On"] = [Kind.PlayingSet],
        ["SetPlaying.Off"] = [Kind.PlayingSet],
        ["Replay"] = [Kind.BackToStart],
        ["Replay.Play"] = [Kind.BackToStart],
        ["Group.Seek"] = [Kind.GroupSeek],
        ["Group.Hold"] = [Kind.GroupHold],
        ["Group.PlayAgain"] = [Kind.GroupPlayAgain],
        ["Group.Pause"] = [Kind.GroupPause],
        ["Group.Resume"] = [Kind.GroupResume],
        ["Group.TakeStarted"] = [Kind.TookStarted],
        ["Job.BuildPlay"] = [Kind.BuildPlay],
        ["Job.BeforeReload"] = [Kind.BeforeReload],
        ["Job.AfterReload"] = [Kind.AfterReload],
        ["Stop"] = [Kind.Stop],
        ["Stop.Keep"] = [Kind.Stop],
        ["ActorGone"] = [Kind.ActorGone],
        ["StopTemporaryMod"] = [Kind.ModOff],
        ["StopClip"] = [Kind.SaveStop],
        ["PlayGameClip"] = [Kind.GameClip],
        ["Redraw"] = [Kind.ReloadRedraw],
        ["OutsidePlay"] = [Kind.OutsidePlay],
        ["Job.SaveWait"] = [Kind.SaveWait],
        ["ForgetRelive"] = [Kind.ReliveForgotten],
        ["ReleaseSave"] = [Kind.SaveReleased],
        ["HandOver"] = [Kind.HandOver],
    };

    // The entry the shell decides alone (the mirror calls), and the lines of a job's calls: neither is stepped.
    private static readonly string[] ShellOnly = ["Update.Mirror"];
    private static readonly string[] Workers = [PlaybackTrace.Worker];

    /// <summary>The entries Step decides in full: every entry the rules step (Whole checks it). Each slice added its names.</summary>
    private static readonly string[] Decided =
    [
        // Slice 1, the Start door.
        "TogglePlay", "PauseForStep", "SetPlaying.On", "SetPlaying.Off", "Replay", "Replay.Play", "Group.Seek", "Group.Hold", "Group.PlayAgain",
        "Group.Pause", "Group.Resume", "Group.TakeStarted", "Job.BuildPlay", "Update.Sync", "PlayGameClip",
        // Slice 2, the Body door.
        "Job.BeforeReload", "Job.AfterReload", "Redraw",
        // Slice 3, the End door.
        "Stop", "Stop.Keep", "ActorGone", "StopTemporaryMod", "StopClip",
        // Slice 4, Live's gates.
        "Update.Live", "Update.Relive", "StartLive", "ToggleLive",
        // Slice 5, the build's lifecycle.
        "Poll", "StartPreview", "QueuePreview", "Update.Looks",
        // Phase 3 Task 8, cell 23: the Physics window's walk or run.
        "OutsidePlay",
        // Phase 3 Task 9: a save's wait for its stop's redraw to end and its release at the window's close (cell 14), and an outside play
        // forgetting Live's return (R-F2).
        "Job.SaveWait", "ForgetRelive", "ReleaseSave",
        // A face opening over the body's build (ruling 2026-11-29).
        "HandOver",
    ];

    // The rows a row case reaches and no recording does. Edited by hand in each slice.
    private static readonly string[] RowsOnly =
    [
        // Slice 1. A paused back to the start makes no call and changes no state, so its entry isn't stored.
        "back to start: nothing shown", "back to start: paused", "back to start: the group replays", "back to start: the group to frame 0",
        "build: another epoch", "end: a loop or Live", "end: not armed", "group: nothing to play again", "live start: display refused",
        "live start: no actor", "live start: refused", "play bar: nothing to do", "play bar: the group plays so", "play bar: the group toggles",
        "step: in the group", "step: nothing to pause", "toggle: in the group", "toggle: nothing to play", "toggle: plays the target",
        // Slice 2. A wait for a stop or a look reload changes no state and calls nothing, so its Update.Live isn't stored; no recording
        // waited 10 s, had a reload overtaken, a look reload under Live over a built preview, or a reload with nothing shown.
        "after reload: another epoch", "after reload: nothing shown", "before reload: another epoch", "before reload: Live over a preview",
        "body: a stop or a look reload runs", "body: gave up waiting",
        // Slice 3. No recording has the workspace's StopTemporaryMod on its own, a Live error on the clip's own file other than the
        // display ending itself, or Live refused for another reason than the file changed.
        "live blocked: a Live error", "live failed: Live ends", "mod off: the mod alone",
        // Slice 4. A frame that waits (for the match, the read, a save) or asks for a read calls nothing the port logs and changes no state,
        // so its Update.Live isn't stored: Quiet reaches the wait for the match on the recorded lines before such frames, Traces3 the wait for
        // the read, no recording the others. No recording has a failed read, the clip or the target changed under Live, a motion read again, a
        // display that didn't start again, layers that threw, Live refused when toggled, a face opened on its own, or Live's return with no
        // built preview.
        "live: another motion, the clip changed", "live: display refused again", "live: reads the changed motion", "live: reads the motion",
        "live: the clip changed", "live: the layers threw", "live: the read failed", "live: waits for the match", "live: waits while busy",
        "relive: no built preview", "toggle live: a face on its own builds first", "toggle live: refused",
        // Slice 5. No recording has a preview pressed out of GPose, while a link track builds, while one builds or waits, or refused by the
        // content side; a wait blocked when its turn came; a failed build; a failed removal; or a look update failed, cancelled, overtaken
        // or with files that can't be made. A removal's end where it matters is reached by the version 2 recordings (Traces2, Task 13),
        // whose Poll steps are stored with their inputs.
        "looks ended: another epoch", "looks ended: cancelled", "looks ended: failed", "looks settled: the files can't be made",
        "poll: the build failed", "poll: the removal failed", "poll: the wait is over, blocked", "preview: no actor",
        "preview: the content refuses", "preview: waits for a link track", "queue: a preview is being built",
        // Phase 3 Task 3 (Q2/5.6). In Traces and Traces2 the lines where a redraw from outside took the body are marked, and the lines after
        // them replay from a recorded state that owes no play; Traces3 has the play, the wait for the body and the seek back. No recording has
        // the playback ending during a redraw, another play on the actor through one, a play again refused, or Live over a preview toggled
        // off while it waits for the body. Traces3 gives the replay back at a stop and at Live's end, none at a Poll.
        "live end: the preview plays it again after the redraw", "poll: gives the replay back",
        // No recording lets go of a clip whose play again after a redraw is still owed, or has a step or scrub while one waits for its control.
        "let go: plays the clip owed once more, the playback's", "redraw: the user's frame wins",
        // Rows whose every line in Traces and Traces2 gives the replay back, so is marked, and that Traces3 doesn't reach either.
        "redraw: another play is replayed by the service", "redraw: nothing to go back to", "redraw: plays again paused",
        "redraw: the play again refused", "redraw: the playback ended meanwhile", "redraw: waits for the clip",
        // Phase 3 Task 4 (Q3, Q6, the slow redraw, cell 3). No recording waited 10 s for the character (the give-up), had a build's job end
        // while its play waited, or a lone clip's end while a preview waited for its body.
        "body: the character didn't come back", "end: held while the body is away", "poll: the job ended while its play waited",
        // Nor a character drawn and never shown (hidden in GPose) for 10 s, or Live turned on over a preview owing its play after a redraw.
        "body: drawn and not shown at the deadline, goes on", "live on: takes the preview's play after the redraw",
        // Nor Live waiting while a look reload's step waits for the character (review F1).
        "body: a job's step waits for the character",
        // The slow redraw's build play: its every line is marked, and only Traces has it (recorded once, by chance). Since the ruling
        // 2026-11-27 it ends the preview, which no recording has either.
        "build: refused",
        // Phase 3 Task 7. No recording waited out a deadline on a hidden character (review F1) or paused while a seek back was owed (F4).
        "body: went on at this redraw's deadline, goes on", "toggle: pauses at the frame it goes back to",
        // A row whose every line in Traces and Traces2 is marked (cell 9: the play tells the play group it started) and that Traces3 doesn't reach.
        "end: plays again",
        // No recording has a seek back owed in the play group (the rules keep none there now).
        "redraw: the group puts it on the shared frame",
        // Phase 3 Task 8, cell 23. No recording has the display's error with its session up (every displayerror fact is on a display that
        // ended), nor the Physics window's walk with nothing to end (Traces3's ends the preview and Live; the older recordings predate it).
        "live: the display failed", "outside play: nothing to end",
        // Phase 3 Task 9. Traces3 has a save's wait for its stop's redraw (Job.SaveWait, then Poll while owed) and the save going on after it;
        // no recording has a save going on without the character or with no redraw to wait for, its release at the window's close, or an
        // outside play forgetting Live's return over a build (R-F2).
        "relive: forgotten", "save: goes on without the character", "save: no redraw to wait for", "save: released, the window closes",
        // Phase 3 Task 10. Traces3 has a wait whose turn came while the partner's preview mod was busy (preview-waits-busy) or its clip was
        // held as for a save (preview-waits-save); no recording has Preview pressed again while a preview waited, nor the queue's waits for
        // its own build or the preview mod.
        "queue: a second press replaces the wait", "queue: waits for its own build", "queue: waits for the preview mod",
        // Phase 4 Task 2 (ruling 2026-11-27). Every recorded hold's pause paused: no recording has one refused or thrown, nor one that ended
        // the playback.
        "group: holds, nothing to seek", "group: the hold's pause refused",
        // Phase 4 Task 5. No recording has a build whose job never started, a build's give-up, a wait's turn with no playback followed by GPose
        // back, or a job's step owed while a stop's job runs.
        "body: a stop runs, the job's step waits with no deadline", "build: never started", "build: the character didn't come back",
        "poll: playback is back, the wait's why goes", "poll: the build failed after its preview ended",
        // Phase 4 Task 9 (e). No recording has the play group's play again while a look reload's job runs.
        "group: held while a look reload runs",
        // Review M2 (2026-11-29). No recording has a look reload under Live over a built preview (Slice 2 above).
        "live start: over a preview its look reload played",
        // Body under a face (ruling 2026-11-29): no recording has a hand-over yet.
        "hand over: the body plays on", "stop: makes the redraw the hand-over held",
        // A face's preview under Live over a handed-over body (user report 2026-12-01): no recording has it.
        "live end: the body under the face plays on",
    ];

    // The asked calls a recording shows refused, by file and line time, as the port logs them: a replay takes every other answer as Ok
    // (the trace doesn't record answers). The build's play at 2497 ms was made before the redrawn character showed: no started mark, the
    // preview kept (the slow redraw ruling marks that line: the rules now wait there, and make no play to refuse; were it refused, the
    // ruling 2026-11-27 would end the preview there). It is the only refused build play any recording holds.
    private static readonly Dictionary<(string File, long Ms), string[]> Refused = new()
    {
        [("preview-redraw-slow.a.trace.txt", 2497)] = ["Play@StartPreview(3182 A 201 body)"],
    };

    // The recorded lines a ruling changed on purpose, by folder (Traces, Traces2; Traces3 was recorded on phase 3's rules and has none),
    // file and line number as the failures print it; a version 2 mark names its entry's first line, and the entry is the unit. Each
    // holds the line's time and entry name (a mark whose line doesn't have them names no line) and the ruling's name. A replay must
    // decide otherwise there, then goes on from the state recorded after it.
    private static readonly Dictionary<(string Folder, string File, int Line), Mark> Superseded = new()
    {
        // Phase 3 Task 3 (design 5.6, ruling Q2): the frame a redraw from outside took the body of a clip the Timeline plays is kept, to
        // play it again from there; under a plain preview it is what owes that play (so a face's, at its start, too), under Live it is
        // kept for a clip playing alone past its start. The replay and the seek after it come on lines the recorded state no longer owes.
        [("Traces", "redraw-face-preview.a.trace.txt", 13)] = new(177, "Poll", "Q2/5.6"),
        [("Traces", "redraw-face-preview.b.trace.txt", 12)] = new(176, "Poll", "Q2/5.6"),
        [("Traces", "redraw-lone-nonloop.a.trace.txt", 16)] = new(594, "Poll", "Q2/5.6"),
        [("Traces", "redraw-lone-nonloop.b.trace.txt", 17)] = new(597, "Poll", "Q2/5.6"),
        [("Traces", "redraw-overlay-preview.a.trace.txt", 14)] = new(209, "Poll", "Q2/5.6"),
        [("Traces", "redraw-overlay-preview.b.trace.txt", 13)] = new(210, "Poll", "Q2/5.6"),
        [("Traces", "redraw-playing-preview.a.trace.txt", 14)] = new(1827, "Poll", "Q2/5.6"),
        [("Traces", "redraw-playing-preview.b.trace.txt", 13)] = new(1827, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-face-preview.a.trace.txt", 15)] = new(414, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-face-preview.b.trace.txt", 15)] = new(177, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-lone-nonloop.a.trace.txt", 19)] = new(595, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-lone-nonloop.b.trace.txt", 19)] = new(594, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-overlay-preview.a.trace.txt", 16)] = new(211, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-overlay-preview.b.trace.txt", 16)] = new(212, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-playing-preview.a.trace.txt", 15)] = new(1826, "Poll", "Q2/5.6"),
        [("Traces2", "redraw-playing-preview.b.trace.txt", 15)] = new(1826, "Poll", "Q2/5.6"),
        // The same ruling: where the rules let go of their target while its clip plays on (the loader's stop, Live ending with its clip
        // playing on), the replay goes back to the playback, a call of its own before the mod's removal.
        [("Traces", "live-error.you.a.trace.txt", 17)] = new(1632, "Update.Live", "Q2/5.6"),
        [("Traces", "live-error.you.b.trace.txt", 18)] = new(1501, "Update.Live", "Q2/5.6"),
        [("Traces", "loader-over-preview.a.trace.txt", 16)] = new(1732, "Stop.Keep", "Q2/5.6"),
        [("Traces", "loader-over-preview.b.trace.txt", 16)] = new(1749, "Stop.Keep", "Q2/5.6"),
        [("Traces", "mod-off-partner-live.you.a.trace.txt", 35)] = new(7578, "Update.Live", "Q2/5.6"),
        [("Traces", "mod-off-partner-live.you.b.trace.txt", 33)] = new(7645, "Update.Live", "Q2/5.6"),
        [("Traces", "mod-off-reload.a.trace.txt", 16)] = new(597, "Update.Live", "Q2/5.6"),
        [("Traces", "mod-off-reload.b.trace.txt", 16)] = new(595, "Update.Live", "Q2/5.6"),
        [("Traces2", "live-error.you.a.trace.txt", 22)] = new(1368, "Update.Live", "Q2/5.6"),
        [("Traces2", "live-error.you.b.trace.txt", 22)] = new(1434, "Update.Live", "Q2/5.6"),
        [("Traces2", "loader-over-preview.a.trace.txt", 19)] = new(1732, "Stop.Keep", "Q2/5.6"),
        [("Traces2", "loader-over-preview.b.trace.txt", 18)] = new(1749, "Stop.Keep", "Q2/5.6"),
        [("Traces2", "mod-off-partner-live.you.a.trace.txt", 42)] = new(7630, "Update.Live", "Q2/5.6"),
        [("Traces2", "mod-off-partner-live.you.b.trace.txt", 42)] = new(7595, "Update.Live", "Q2/5.6"),
        [("Traces2", "mod-off-reload.a.trace.txt", 22)] = new(598, "Update.Live", "Q2/5.6"),
        [("Traces2", "mod-off-reload.b.trace.txt", 22)] = new(609, "Update.Live", "Q2/5.6"),
        // Phase 3 Task 4, the one wait for the character after every redraw. Ruling Q3: Live starts, or starts again after a redraw, once the
        // character shows, not when it is drawn (each of these lines played on a character drawn and not shown).
        [("Traces", "live-after-stop.a.trace.txt", 21)] = new(282, "Update.Live", "Q3"),
        [("Traces", "live-after-stop.b.trace.txt", 21)] = new(281, "Update.Live", "Q3"),
        [("Traces", "live-error.you.a.trace.txt", 6)] = new(35, "Update.Live", "Q3"),
        [("Traces", "live-error.you.b.trace.txt", 6)] = new(33, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.partner1.a.trace.txt", 22)] = new(559, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.partner1.b.trace.txt", 22)] = new(627, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.you.a.trace.txt", 15)] = new(657, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.you.a.trace.txt", 29)] = new(7128, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.you.b.trace.txt", 15)] = new(726, "Update.Live", "Q3"),
        [("Traces", "mod-off-partner-live.you.b.trace.txt", 27)] = new(7195, "Update.Live", "Q3"),
        [("Traces", "mod-off-reload.a.trace.txt", 11)] = new(147, "Update.Live", "Q3"),
        [("Traces", "mod-off-reload.b.trace.txt", 11)] = new(145, "Update.Live", "Q3"),
        [("Traces", "redraw-paused-live.a.trace.txt", 14)] = new(1736, "Update.Live", "Q3"),
        [("Traces", "redraw-paused-live.b.trace.txt", 14)] = new(1736, "Update.Live", "Q3"),
        [("Traces", "redraw-paused-over-preview.a.trace.txt", 26)] = new(1932, "Update.Live", "Q3"),
        [("Traces", "redraw-paused-over-preview.b.trace.txt", 26)] = new(1917, "Update.Live", "Q3"),
        [("Traces", "redraw-playing-live.a.trace.txt", 11)] = new(118, "Update.Live", "Q3"),
        [("Traces", "redraw-playing-live.b.trace.txt", 11)] = new(118, "Update.Live", "Q3"),
        [("Traces", "redraw-playing-over-preview.a.trace.txt", 23)] = new(323, "Update.Live", "Q3"),
        [("Traces", "redraw-playing-over-preview.b.trace.txt", 23)] = new(320, "Update.Live", "Q3"),
        [("Traces2", "live-after-stop.a.trace.txt", 25)] = new(298, "Update.Live", "Q3"),
        [("Traces2", "live-after-stop.b.trace.txt", 25)] = new(298, "Update.Live", "Q3"),
        [("Traces2", "live-error.you.a.trace.txt", 7)] = new(50, "Update.Live", "Q3"),
        [("Traces2", "live-error.you.b.trace.txt", 7)] = new(34, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.partner1.a.trace.txt", 26)] = new(604, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.partner1.b.trace.txt", 26)] = new(554, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.you.a.trace.txt", 19)] = new(706, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.you.a.trace.txt", 34)] = new(7180, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.you.b.trace.txt", 19)] = new(658, "Update.Live", "Q3"),
        [("Traces2", "mod-off-partner-live.you.b.trace.txt", 34)] = new(7145, "Update.Live", "Q3"),
        [("Traces2", "mod-off-reload.a.trace.txt", 15)] = new(148, "Update.Live", "Q3"),
        [("Traces2", "mod-off-reload.b.trace.txt", 15)] = new(161, "Update.Live", "Q3"),
        [("Traces2", "redraw-paused-live.a.trace.txt", 18)] = new(1779, "Update.Live", "Q3"),
        [("Traces2", "redraw-paused-live.b.trace.txt", 18)] = new(1757, "Update.Live", "Q3"),
        [("Traces2", "redraw-paused-over-preview.a.trace.txt", 30)] = new(1924, "Update.Live", "Q3"),
        [("Traces2", "redraw-paused-over-preview.b.trace.txt", 30)] = new(1921, "Update.Live", "Q3"),
        [("Traces2", "redraw-playing-live.a.trace.txt", 15)] = new(124, "Update.Live", "Q3"),
        [("Traces2", "redraw-playing-live.b.trace.txt", 15)] = new(124, "Update.Live", "Q3"),
        [("Traces2", "redraw-playing-over-preview.a.trace.txt", 25)] = new(418, "Update.Live", "Q3"),
        [("Traces2", "redraw-playing-over-preview.b.trace.txt", 26)] = new(320, "Update.Live", "Q3"),
        // Cell 3: while Live waits for its character after a redraw the play group's play again plays nothing (it was refused on a body that
        // wasn't there, "The character is not drawn."); Live plays the clip once the character shows.
        [("Traces", "mod-off-partner-live.partner1.a.trace.txt", 20)] = new(484, "Group.PlayAgain", "cell 3"),
        [("Traces", "mod-off-partner-live.you.a.trace.txt", 13)] = new(582, "Group.PlayAgain", "cell 3"),
        [("Traces", "mod-off-partner-live.you.a.trace.txt", 27)] = new(7054, "Group.PlayAgain", "cell 3"),
        [("Traces", "mod-off-partner-live.you.b.trace.txt", 25)] = new(7121, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.partner1.a.trace.txt", 24)] = new(512, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.partner1.b.trace.txt", 24)] = new(478, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.you.a.trace.txt", 17)] = new(614, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.you.a.trace.txt", 32)] = new(7104, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.you.b.trace.txt", 17)] = new(582, "Group.PlayAgain", "cell 3"),
        [("Traces2", "mod-off-partner-live.you.b.trace.txt", 32)] = new(7070, "Group.PlayAgain", "cell 3"),
        // The slow redraw: the build's play waits until the character shows (it was made 2 s after the redraw on a character neither drawn nor
        // shown, and refused).
        [("Traces", "preview-redraw-slow.a.trace.txt", 10)] = new(2497, "Job.BuildPlay", "slow redraw"),
        // Phase 3 Task 5. Cell 8: a look reload under a paused clip plays it again paused at its held clip time in the play's own call (the
        // recordings predate the held time's fact: the frame last sought's, under Live the playhead's), not playing with a hold for later.
        [("Traces", "look-reload-paused-live.a.trace.txt", 30)] = new(2866, "Update.Live", "cell 8"),
        [("Traces", "look-reload-paused-live.b.trace.txt", 30)] = new(2850, "Update.Live", "cell 8"),
        [("Traces", "look-reload-paused-preview.a.trace.txt", 23)] = new(2445, "Job.AfterReload", "cell 8"),
        [("Traces", "look-reload-paused-preview.b.trace.txt", 23)] = new(2447, "Job.AfterReload", "cell 8"),
        [("Traces2", "look-reload-paused-live.a.trace.txt", 37)] = new(2816, "Update.Live", "cell 8"),
        [("Traces2", "look-reload-paused-live.b.trace.txt", 37)] = new(2851, "Update.Live", "cell 8"),
        [("Traces2", "look-reload-paused-preview.a.trace.txt", 25)] = new(2464, "Job.AfterReload", "cell 8"),
        [("Traces2", "look-reload-paused-preview.b.trace.txt", 25)] = new(2447, "Job.AfterReload", "cell 8"),
        // 881: the late pause once the clip's control showed (its sound running until then) is gone after a look reload: the play paused it.
        [("Traces", "look-reload-paused-live.a.trace.txt", 33)] = new(2883, "Update.Sync", "881"),
        [("Traces", "look-reload-paused-live.b.trace.txt", 33)] = new(2866, "Update.Sync", "881"),
        [("Traces", "look-reload-paused-preview.a.trace.txt", 25)] = new(2446, "Update.Sync", "881"),
        [("Traces", "look-reload-paused-preview.b.trace.txt", 25)] = new(2448, "Update.Sync", "881"),
        [("Traces2", "look-reload-paused-live.a.trace.txt", 42)] = new(2833, "Update.Sync", "881"),
        [("Traces2", "look-reload-paused-live.b.trace.txt", 42)] = new(2868, "Update.Sync", "881"),
        [("Traces2", "look-reload-paused-preview.a.trace.txt", 27)] = new(2465, "Update.Sync", "881"),
        [("Traces2", "look-reload-paused-preview.b.trace.txt", 27)] = new(2449, "Update.Sync", "881"),
        // Cell 6: after a redraw from outside, paused Live (on the clip's own file, over a built preview) is paused at its held clip time in its
        // play, which Q3's marks already hold; the late pause at the playhead's frame after it is gone.
        [("Traces", "redraw-paused-live.a.trace.txt", 18)] = new(1785, "Update.Sync", "cell 6"),
        [("Traces", "redraw-paused-live.b.trace.txt", 18)] = new(1785, "Update.Sync", "cell 6"),
        [("Traces", "redraw-paused-over-preview.a.trace.txt", 30)] = new(1981, "Update.Sync", "cell 6"),
        [("Traces", "redraw-paused-over-preview.b.trace.txt", 30)] = new(1966, "Update.Sync", "cell 6"),
        [("Traces2", "redraw-paused-live.a.trace.txt", 24)] = new(1811, "Update.Sync", "cell 6"),
        [("Traces2", "redraw-paused-live.b.trace.txt", 24)] = new(1790, "Update.Sync", "cell 6"),
        [("Traces2", "redraw-paused-over-preview.a.trace.txt", 36)] = new(1957, "Update.Sync", "cell 6"),
        [("Traces2", "redraw-paused-over-preview.b.trace.txt", 36)] = new(1953, "Update.Sync", "cell 6"),
        // Phase 3 Task 7, cell 9: every play of the target tells the play group it started, back to the start's too (the state gains started).
        [("Traces", "back-to-start.a.trace.txt", 17)] = new(1235, "Replay", "cell 9"),
        [("Traces", "back-to-start.b.trace.txt", 17)] = new(1249, "Replay", "cell 9"),
        [("Traces", "redraw-lone-nonloop.a.trace.txt", 13)] = new(198, "Replay.Play", "cell 9"),
        [("Traces", "redraw-lone-nonloop.b.trace.txt", 14)] = new(197, "Replay.Play", "cell 9"),
        [("Traces2", "back-to-start.a.trace.txt", 19)] = new(1233, "Replay", "cell 9"),
        [("Traces2", "back-to-start.b.trace.txt", 19)] = new(1233, "Replay", "cell 9"),
        [("Traces2", "redraw-lone-nonloop.a.trace.txt", 15)] = new(198, "Replay.Play", "cell 9"),
        [("Traces2", "redraw-lone-nonloop.b.trace.txt", 15)] = new(198, "Replay.Play", "cell 9"),
        // The same: a clip that doesn't loop played again at its end.
        [("Traces", "redraw-lone-nonloop.a.trace.txt", 17)] = new(594, "Update.Sync", "cell 9"),
        [("Traces", "redraw-lone-nonloop.b.trace.txt", 18)] = new(598, "Update.Sync", "cell 9"),
        [("Traces2", "redraw-lone-nonloop.a.trace.txt", 20)] = new(595, "Update.Sync", "cell 9"),
        [("Traces2", "redraw-lone-nonloop.b.trace.txt", 20)] = new(594, "Update.Sync", "cell 9"),
        // Cell 9's case split: Live's start tells the play group how it started, with no play over a preview that plays (noplay) and played
        // again after a redraw, a look reload's too, to go back onto the shared frame (toframe).
        [("Traces", "display-ends-over-preview.a.trace.txt", 16)] = new(197, "Update.Live", "cell 9"),
        [("Traces", "display-ends-over-preview.b.trace.txt", 15)] = new(197, "Update.Live", "cell 9"),
        [("Traces", "live-off-over-preview.a.trace.txt", 15)] = new(201, "Update.Live", "cell 9"),
        [("Traces", "live-off-over-preview.b.trace.txt", 15)] = new(201, "Update.Live", "cell 9"),
        [("Traces", "look-reload-live.a.trace.txt", 17)] = new(583, "Update.Live", "cell 9"),
        [("Traces", "look-reload-live.b.trace.txt", 17)] = new(583, "Update.Live", "cell 9"),
        [("Traces", "look-reload-paused-live.a.trace.txt", 17)] = new(600, "Update.Live", "cell 9"),
        [("Traces", "look-reload-paused-live.b.trace.txt", 17)] = new(600, "Update.Live", "cell 9"),
        [("Traces", "preview-over-live.a.trace.txt", 18)] = new(201, "Update.Live", "cell 9"),
        [("Traces", "preview-over-live.b.trace.txt", 18)] = new(201, "Update.Live", "cell 9"),
        [("Traces", "redraw-paused-over-preview.a.trace.txt", 14)] = new(198, "Update.Live", "cell 9"),
        [("Traces", "redraw-paused-over-preview.b.trace.txt", 14)] = new(198, "Update.Live", "cell 9"),
        [("Traces", "redraw-playing-over-preview.a.trace.txt", 15)] = new(200, "Update.Live", "cell 9"),
        [("Traces", "redraw-playing-over-preview.b.trace.txt", 15)] = new(200, "Update.Live", "cell 9"),
        [("Traces", "save-live-look.a.trace.txt", 17)] = new(682, "Update.Live", "cell 9"),
        [("Traces", "save-live-look.b.trace.txt", 17)] = new(682, "Update.Live", "cell 9"),
        [("Traces2", "display-ends-over-preview.a.trace.txt", 18)] = new(197, "Update.Live", "cell 9"),
        [("Traces2", "display-ends-over-preview.b.trace.txt", 18)] = new(197, "Update.Live", "cell 9"),
        [("Traces2", "live-off-over-preview.a.trace.txt", 17)] = new(201, "Update.Live", "cell 9"),
        [("Traces2", "live-off-over-preview.b.trace.txt", 17)] = new(201, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-live.a.trace.txt", 21)] = new(599, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-live.b.trace.txt", 21)] = new(600, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-paused-live.a.trace.txt", 21)] = new(583, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-paused-live.b.trace.txt", 21)] = new(600, "Update.Live", "cell 9"),
        [("Traces2", "preview-over-live.a.trace.txt", 24)] = new(201, "Update.Live", "cell 9"),
        [("Traces2", "preview-over-live.b.trace.txt", 23)] = new(201, "Update.Live", "cell 9"),
        [("Traces2", "redraw-paused-over-preview.a.trace.txt", 16)] = new(200, "Update.Live", "cell 9"),
        [("Traces2", "redraw-paused-over-preview.b.trace.txt", 16)] = new(199, "Update.Live", "cell 9"),
        [("Traces2", "redraw-playing-over-preview.a.trace.txt", 16)] = new(294, "Update.Live", "cell 9"),
        [("Traces2", "redraw-playing-over-preview.b.trace.txt", 16)] = new(200, "Update.Live", "cell 9"),
        [("Traces2", "save-live-look.a.trace.txt", 20)] = new(682, "Update.Live", "cell 9"),
        [("Traces2", "save-live-look.b.trace.txt", 20)] = new(666, "Update.Live", "cell 9"),
        [("Traces", "look-reload-live.a.trace.txt", 28)] = new(2734, "Update.Live", "cell 9"),
        [("Traces", "look-reload-live.b.trace.txt", 28)] = new(2733, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-live.a.trace.txt", 35)] = new(2699, "Update.Live", "cell 9"),
        [("Traces2", "look-reload-live.b.trace.txt", 35)] = new(2700, "Update.Live", "cell 9"),
        // The user's ruling 2026-11-26: in the play group a look reload under a preview goes back onto the shared frame too (started=toframe).
        [("Traces", "look-reload-preview.a.trace.txt", 22)] = new(2318, "Job.AfterReload", "cell 9, user 2026-11-26"),
        [("Traces", "look-reload-preview.b.trace.txt", 22)] = new(2299, "Job.AfterReload", "cell 9, user 2026-11-26"),
        [("Traces2", "look-reload-preview.a.trace.txt", 25)] = new(2298, "Job.AfterReload", "cell 9, user 2026-11-26"),
        [("Traces2", "look-reload-preview.b.trace.txt", 24)] = new(2315, "Job.AfterReload", "cell 9, user 2026-11-26"),
    };

    // The call sites a ruling of phase 3 added, which no recording holds until the scenarios are recorded again (Traces3).
    private static readonly string[] Unrecorded = [PlaybackSites.AfterRedraw, PlaybackSites.Poll];

    /// <summary>A superseded line: its time and entry name as the recording has them, and the ruling that changed it.</summary>
    private readonly record struct Mark(long Ms, string Name, string Ruling);

    private static readonly IReadOnlyDictionary<int, Mark> NoMarks = new Dictionary<int, Mark>();

    // The events stepped every frame, by their entry, and whether only with a clip open (Update runs only then, Poll always). Update.Looks
    // steps none every frame: LooksEnded only once a look update's job ended, LooksSettled only once the content side has new looks settled
    // to show; a frame where neither happens steps nothing there.
    private static readonly (string Entry, Kind Kind, bool Clip)[] PerFrame =
    [
        ("Poll", Kind.Poll, false), ("Update.Relive", Kind.Relive, true), ("Update.Sync", Kind.SyncEnd, true),
        ("Update.Live", Kind.Live, true),
    ];

    private static readonly string TraceFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Traces");

    // The same scenarios recorded again as version 2 (phase 2's second run in game, 2026-11-25).
    private static readonly string Trace2Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Traces2");

    // Every scenario recorded again as version 2 on phase 3's rules (its second run in game, 2026-11-27): what Compared compares with.
    private static readonly string Trace3Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Traces3");

    private static string Stand(string? print) => string.IsNullOrEmpty(print) ? "-" : print;

    private static void States(Action<bool, string> check)
    {
        var over = new LiveOver("B", 3182, 201, 60);
        var state = new PlaybackState("A", 3184, 201, true, true, true, true, true, true, true, true, true, true, 5000, 12, true,
            "The preview is busy.", "Live stopped.", over, 7, 3);
        var shown = state.Shown(Stand);
        check(shown.Text() == "print=A timeline=3184 actor=201 face loop armed job waiting live livestarted liveredrawn liveafter livelooks drawwait " +
              "hold=12 started previewerror liveerror over(print=B timeline=3182 actor=201 length=60)",
            "rules: the state shows in the trace as phase 1 wrote it");
        check(state with { BuildEpoch = 8, LooksEpoch = 9, PreviewError = "x", LiveError = "y", DrawWaitUntil = 1 } is var other && other.Shown(Stand) == shown,
            "rules: an epoch, an error's text and a deadline's time don't show");
        check(default(PlaybackState).Shown(Stand).Text() == "idle", "rules: nothing set shows as idle");
        check((state with { Print = "" }).Shown(Stand).Print == "-" && PlaybackState.From((state with { Print = "" }).Shown(Stand), 0).Print == "",
            "rules: a binding that is set but empty shows as - and reads back empty");
        var seeded = PlaybackState.From(shown, 100);
        check(seeded.Shown(Stand) == shown && seeded.DrawWaitUntil == 10100 && seeded.PreviewError != null && seeded.LiveError != null,
            "rules: a state read from a trace shows as that trace's state");
        var redrawn = state with { Away = 48, Again = 1.523f };
        check(redrawn.Shown(Stand) is { Away: 48, Again: 1523 } again && again.Text().Contains(" hold=12 away=48 again=1.523 started ", StringComparison.Ordinal) &&
              PlaybackState.From(again, 100) is { Away: 48, Again: 1.523f } && (state with { Again = 1.6f }).Shown(Stand).Again == 1600,
            "rules: the frame a redraw took the clip at and the clip time it goes back to show in the trace and read back [Q2/5.6]");
    }

    // Every state of every recorded trace, its start line's too, seeds a rules' state that shows as it was recorded.
    private static void Seeds(Action<bool, string> check)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Traces");
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.trace.txt") : [];
        check(files.Length > 0, "rules: the recorded traces are there to seed from");
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var (start, entries) = PlaybackTrace.Read(File.ReadAllText(file).Replace("\r\n", "\n"));
            var states = entries.Where(e => e.State != null).Select(e => (Ms: e.Ms, State: e.State!.Value));
            if (start is { } first)
                states = states.Prepend((0, first));
            var wrong = states.Where(line => PlaybackState.From(line.State, line.Ms).Shown(Stand) != line.State).Select(line => line.State.Text()).FirstOrDefault();
            check(wrong == null, $"rules: every state of {name} seeds a state that shows as recorded{(wrong == null ? "" : $" (not \"{wrong}\")")}");
        }
    }

    // The facts' copy for the trace: the clip's four bindings through the stand function, in their order, and nothing else.
    private static void Stood(Action<bool, string> check)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, true, true, false, false, false, true, false, false, false, 14, 13, false, 3124,
            "print-bound", "print-clip", "", "print-base");
        var facts = new PlaybackFacts(true, 201, true, true, true, true, false, 3124, true, false, true, false, true, false, false, false, false, false,
            false, false, true, true, true, 1.5f, clip);
        var asked = new List<string?>();
        string? Recording(string? print)
        {
            asked.Add(print);
            return print == "" ? "-" : ((char)('A' + asked.Count - 1)).ToString();
        }
        var stood = facts.Stood(Recording);
        check(asked.SequenceEqual(["print-bound", "print-clip", "", "print-base"]),
            "rules: the facts' bindings are stood in the order Bound, ClipBound, FileBound, BaseBound");
        check(stood.Clip is { Bound: "A", ClipBound: "B", FileBound: "-", BaseBound: "D" }, "rules: each binding gets its stand-in, an empty one -");
        check(stood with { Clip = null } == facts with { Clip = null } &&
              stood.Clip! with { Bound = "print-bound", ClipBound = "print-clip", FileBound = "", BaseBound = "print-base" } == clip,
            "rules: nothing but the four bindings changes");
        check(stood is { Released: true, HeldSeconds: 1.5f }, "rules: the copy keeps the redraw's replay owed and the held clip time");
        asked.Clear();
        var holes = (facts with { Clip = clip with { ClipBound = null, BaseBound = null } }).Stood(Recording);
        check(asked.SequenceEqual(["print-bound", ""]) && holes.Clip is { Bound: "A", ClipBound: null, FileBound: "-", BaseBound: null },
            "rules: a null binding stays null and isn't asked for");
        var bare = facts with { Clip = null };
        check(ReferenceEquals(bare.Stood(_ => throw new InvalidOperationException("never asked")), bare), "rules: facts without a clip come back as they are");
        check(PlaybackFacts.Unknown.Text() == "" && PlaybackFacts.Unknown.Clip == null && PlaybackFacts.Unknown.Actor == null &&
              PlaybackFacts.Unknown.AtEnd == null && !PlaybackFacts.Unknown.Released && PlaybackFacts.Unknown.HeldSeconds == null &&
              ReferenceEquals(PlaybackFacts.Unknown, PlaybackFacts.Unknown),
            "rules: the unknown facts have everything false or absent");
    }

    // The loop by itself, over step functions the test writes: the rules decide nothing yet.
    private static void Runner(Action<bool, string> check)
    {
        var play = new PlaybackOrder(PlaybackAct.Play, PlaybackSites.Replay, 3184, "A", 201, Asks: true);
        var pause = new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.Pause, Flag: true, Catch: OrderCatch.Guarded);
        var resume = new PlaybackOrder(PlaybackAct.Resume, PlaybackSites.Resume);
        var target = default(PlaybackState) with { Print = "A", Timeline = 3184, Actor = 201 };

        // In order, the state written before the first, an asking order's answer stepped at once with fresh facts, and its orders run.
        var box = new Box();
        string? printAtFirst = null;
        var hands = new FakeHands(PlaybackFacts.Unknown, default) { During = _ => printAtFirst ??= box.State.Print ?? "none" };
        var script = new Script(_ => (target, [pause, play]), state => (state with { Loop = true }, [resume]), state => (state, []));
        PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.PlayToggled), script.Step);
        check(hands.Calls.SequenceEqual(["Pause@Pause(sounds)", "Play@Replay(3184 A 201 body)", "Resume@Resume()"]),
            "rules: the runner carries the orders out in order, and an asking order's answer's orders after it");
        check(printAtFirst == "A", "rules: the runner writes the step's state before it carries the first order out");
        check(script.Seen.Count == 2 && script.Seen[1].Event is { Kind: Kind.Answered, Answer: Answer.Ok, Text: null } answered && answered.Asked == play &&
              hands.FactsAsked == 2 && box.State == target with { Loop = true },
            "rules: an asking order's answer is stepped once, right after it, with the facts asked again");

        // An order after an asking one isn't carried out: the asking order is the last of its list.
        box = new Box();
        hands = new FakeHands(PlaybackFacts.Unknown, default);
        hands.Answers.Enqueue((Answer.No, "The character is not drawn."));
        script = new Script(_ => (target, [play, resume]), state => (state, []));
        PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.BackToStart), script.Step);
        check(hands.Calls.SequenceEqual(["Play@Replay(3184 A 201 body)"]) &&
              script.Seen[1].Event is { Kind: Kind.Answered, Answer: Answer.No, Text: "The character is not drawn." },
            "rules: an asking order ends its list, and a refusal comes back with the service's text");

        // Guarded: cleared when the call worked, set to the message when it threw, left as it was when it refused.
        foreach (var (given, error, name) in new (Answer, string?, string)[]
                 {
                     (Answer.Ok, null, "cleared when the call worked"), (Answer.Threw, "The playback is disposed.", "set to the message when it threw"),
                     (Answer.No, "Before.", "left as it was when the call refused"),
                 })
        {
            box = new Box { State = default(PlaybackState) with { PreviewError = "Before." } };
            hands = new FakeHands(PlaybackFacts.Unknown, default);
            hands.Answers.Enqueue((given, given == Answer.Threw ? error : null));
            PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.PlayToggled), (state, _, _, _, _) => (state, [pause, resume]));
            check(box.State.PreviewError == error && hands.Calls.Count == 2, $"rules: a guarded call's preview error is {name}, and the list goes on");
        }

        // StopNote sets the preview error and goes on; LiveNote sets the Live error and skips the later LiveNote orders.
        var stopOwn = new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.Stop, Catch: OrderCatch.StopNote);
        var stopDisplay = new PlaybackOrder(PlaybackAct.StopDisplay, PlaybackSites.StopLive, Catch: OrderCatch.LiveNote);
        var stopLive = new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.StopLive, Catch: OrderCatch.LiveNote);
        box = new Box();
        hands = new FakeHands(PlaybackFacts.Unknown, default);
        hands.Answers.Enqueue((Answer.Threw, "The display is gone."));
        PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.Stop), (state, _, _, _, _) => (state, [stopDisplay, stopLive, stopLive, stopOwn]));
        check(hands.Calls.SequenceEqual(["StopDisplay@StopLive()", "StopPlayback@Stop()"]) && box.State.LiveError == "The display is gone." &&
              box.State.PreviewError == null,
            "rules: a LiveNote throw sets the Live error and skips every later LiveNote order of the list, and the others still run");
        box = new Box();
        hands = new FakeHands(PlaybackFacts.Unknown, default);
        hands.Answers.Enqueue((Answer.Threw, "The playback is disposed."));
        PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.Stop), (state, _, _, _, _) => (state, [stopOwn, resume]));
        check(hands.Calls.Count == 2 && box.State.PreviewError == "The playback is disposed." && box.State.LiveError == null,
            "rules: a StopNote throw sets the preview error, and the list goes on");

        // Answer: a throw drops the rest of the list and comes back as the answer, once, also for an asking order.
        var tried = new PlaybackOrder(PlaybackAct.Play, PlaybackSites.LiveOwnFile, 3182, "A", 201, Catch: OrderCatch.Answer);
        foreach (var asks in new[] { false, true })
        {
            box = new Box();
            hands = new FakeHands(PlaybackFacts.Unknown, default);
            hands.Answers.Enqueue((Answer.Threw, "The character is gone."));
            script = new Script(_ => (target, [tried with { Asks = asks }, .. asks ? Array.Empty<PlaybackOrder>() : [resume]]), state => (state, []));
            PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.Live), script.Step);
            check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3182 A 201 body)"]) && script.Seen.Count == 2 &&
                  script.Seen[1].Event is { Kind: Kind.Answered, Answer: Answer.Threw, Text: "The character is gone." },
                asks
                    ? "rules: an asking order whose throw is caught is answered once, with Threw"
                    : "rules: an Answer throw drops the rest of the list and is stepped as the answer");
        }

        // None: the throw reaches the caller, and the state is the one the step left.
        box = new Box();
        hands = new FakeHands(PlaybackFacts.Unknown, default);
        hands.Answers.Enqueue((Answer.Threw, "The playback is disposed."));
        var game = new PlaybackOrder(PlaybackAct.PlayGame, PlaybackSites.PlayGameClip, 3124, Actor: 201);
        var reached = false;
        try { PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.GameClip), (state, _, _, _, _) => (target, [game, resume])); }
        catch (InvalidOperationException e) when (e.Message == "The playback is disposed.") { reached = true; }
        check(reached && box.State == target && hands.Calls.SequenceEqual(["Play@PlayGameClip(3124 - 201 body)"]),
            "rules: a throw no catch takes reaches the caller, with the state as the step left it");

        // A step that orders nothing allocates nothing in the loop, through the rules' own Step.
        var quiet = new FakeHands(PlaybackFacts.Unknown, default);
        var still = default(PlaybackState);
        var poll = new PlaybackEvent(Kind.Poll);
        PlaybackRunner.Run(ref still, quiet, poll);
        PlaybackRunner.Run(ref still, quiet, poll, (state, _, _, _, _) => (state, default));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            PlaybackRunner.Run(ref still, quiet, poll);
        check(GC.GetAllocatedBytesForCurrentThread() == before && quiet.Calls.Count == 0,
            "rules: a step that orders nothing allocates nothing, and a step's default list of orders is none");
    }

    // A run inside a run: the hands' call runs another event on the same state, and the outer run goes on from what it left.
    private static void Nested(Action<bool, string> check)
    {
        var box = new Box();
        var pause = new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.Pause, Flag: true, Catch: OrderCatch.Guarded, Asks: true);
        PlaybackState? answeredOn = null;
        PlaybackStep step = (state, _, happened, _, _) =>
        {
            switch (happened.Kind)
            {
                case Kind.PlayToggled:
                    return (state with { Print = "A", PreviewError = "Before." }, [pause]);
                case Kind.StepPause:
                    return (state with { Timeline = 99 }, []);
                default:
                    answeredOn = state;
                    return (state, []);
            }
        };
        var inner = new FakeHands(PlaybackFacts.Unknown, default);
        var hands = new FakeHands(PlaybackFacts.Unknown, default) { During = _ => PlaybackRunner.Run(ref box.State, inner, new PlaybackEvent(Kind.StepPause), step) };
        PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.PlayToggled), step);
        check(answeredOn is { Print: "A", Timeline: 99, PreviewError: null } && box.State == answeredOn,
            "rules: a run inside a run's call changes the same state, and the outer run folds its answer into what the inner one left");
    }

    // The port's call text, as the recordings hold it; each logged call name read back from a recording and written again.
    private static void CallText(Action<bool, string> check)
    {
        var recorded = Recordings().SelectMany(r => r.Entries).SelectMany(e => e.Calls).Select(Unmarked).ToHashSet(StringComparer.Ordinal);
        (string Written, string Recorded)[] calls =
        [
            ($"Play@StartPreview({PlaybackCallText.Play(3184, "A", 201, false)})", "Play@StartPreview(3184 A 201 body)"),
            ($"Play@PlayGameClip({PlaybackCallText.Play(3124, "-", 201, false)})", "Play@PlayGameClip(3124 - 201 body)"),
            ($"Pause@Hold({PlaybackCallText.Pause(false)})", "Pause@Hold(nosounds)"),
            ($"Seek@SyncPlayback({PlaybackCallText.Seek(1.5f, "A")})", "Seek@SyncPlayback(1.5 A)"),
            ($"ShowMod@ShowAndReload({PlaybackCallText.ShowMod(201, 1)})", "ShowMod@ShowAndReload(201 1files)"),
            ($"StartDisplay@StartDisplay({PlaybackCallText.StartDisplay(201, "A")})", "StartDisplay@StartDisplay(201 A)"),
            ($"Redraw@StopAndRedraw({PlaybackCallText.Redraw(201)})", "Redraw@StopAndRedraw(201)"),
        ];
        foreach (var (written, text) in calls)
            check(written == text && recorded.Contains(text), $"rules: the call text {text} is written as the recordings hold it");
        // No recording has a speed change: its text by hand.
        check(PlaybackCallText.SetSpeed(1) == "1" && PlaybackCallText.SetSpeed(.5f) == "0.5" && PlaybackCallText.SetSpeed(1.23456f) == "1.235" &&
              PlaybackCallText.Play(3184, "B", null, true) == "3184 B - face" && PlaybackCallText.Pause(true) == "sounds",
            "rules: a speed is written to three decimals at most, an absent actor as -, a face's play as face");
        // No recording has a play that pauses in its own call: its text by hand, the paused time last and only when set.
        check(PlaybackCallText.Play(3182, "A", 201, false, 1.5234f) == "3182 A 201 body paused=1.523" && PlaybackCallText.Play(3182, "A", 201, false, 0) == "3182 A 201 body paused=0" &&
              Rewritten("Play", ["3182", "A", "201", "body", "paused=1.523"]) == "3182 A 201 body paused=1.523" &&
              Written(new PlaybackOrder(PlaybackAct.Play, PlaybackSites.AfterReload, 3182, "A", 201, Flag: true, Seconds: 1.523f)) == "Play@AfterReload(3182 A 201 body paused=1.523)",
            "rules: a play paused in its own call writes its clip time last, to three decimals at most, also at 0; read back and written again [cells 6, 8; 881]");
        // The fake hands write an order as the port logs its call.
        check(Written(new PlaybackOrder(PlaybackAct.Play, PlaybackSites.StartPreview, 3184, "A", 201)) == "Play@StartPreview(3184 A 201 body)" &&
              Written(new PlaybackOrder(PlaybackAct.PlayGame, PlaybackSites.PlayGameClip, 3124, Actor: 201)) == "Play@PlayGameClip(3124 - 201 body)" &&
              Written(new PlaybackOrder(PlaybackAct.Seek, PlaybackSites.SyncPlayback, Print: "A", Seconds: 1.5f)) == "Seek@SyncPlayback(1.5 A)" &&
              Written(new PlaybackOrder(PlaybackAct.StopDisplay, PlaybackSites.BeforeReload)) == "StopDisplay@BeforeReload()" &&
              Written(new PlaybackOrder(PlaybackAct.RedrawActor, PlaybackSites.Redraw, Actor: 201)) == "Redraw@Redraw(201)",
            "rules: the fake hands write each order as the port logs its call");
        var sites = recorded.Select(call => call[(call.IndexOf('@') + 1)..call.IndexOf('(')]).ToHashSet(StringComparer.Ordinal);
        var unknown = typeof(PlaybackSites).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!).Where(site => !sites.Contains(site) && !Unrecorded.Contains(site)).ToArray();
        check(unknown.Length == 0, $"rules: every site of PlaybackSites is one the recordings hold{(unknown.Length == 0 ? "" : $" (not {string.Join(", ", unknown)})")}");
        foreach (var first in recorded.Order(StringComparer.Ordinal).GroupBy(call => call[..call.IndexOf('@')]).Select(group => group.First()))
        {
            var (name, _, args) = Parsed(first);
            var again = Rewritten(name, args);
            check(again == string.Join(' ', args), $"rules: {first} reads back and writes again through the call text{(again == null ? " (no reader for it)" : "")}");
        }
    }

    // A recorded call's arguments read and written again through PlaybackCallText; null for a name the port doesn't log.
    private static string? Rewritten(string name, string[] args)
    {
        static ushort Short(string text) => ushort.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        static float Real(string text) => float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        return name switch
        {
            "Play" => PlaybackCallText.Play(Short(args[0]), args[1], args[2] == "-" ? null : Short(args[2]), args[3] == "face",
                args is [_, _, _, _, var paused] && paused.StartsWith("paused=", StringComparison.Ordinal) ? Real(paused["paused=".Length..]) : null),
            "Pause" => PlaybackCallText.Pause(args[0] == "sounds"),
            "Seek" => PlaybackCallText.Seek(Real(args[0]), args[1]),
            "SetSpeed" => PlaybackCallText.SetSpeed(Real(args[0])),
            "ShowMod" => PlaybackCallText.ShowMod(Short(args[0]), int.Parse(args[1][..^"files".Length], NumberStyles.None, CultureInfo.InvariantCulture)),
            "Redraw" => PlaybackCallText.Redraw(Short(args[0])),
            "StartDisplay" => PlaybackCallText.StartDisplay(Short(args[0]), args[1]),
            "Resume" or "StopPlayback" or "StopMod" or "StopDisplay" or "GiveReplayBack" => "",
            _ => null,
        };
    }

    /// <summary>
    /// The Start door's rows, one case per line of the plan's row table, through the runner and the rules' own Step; each check's
    /// text ends with its source in brackets. The target's binding is A, the clip's own B, the built preview's C, the one the game
    /// plays for the play group D, so a call names which it acted on.
    /// </summary>
    private static void Start(Action<bool, string> check, ICollection<string> rows)
    {
        var target = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true };
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null);
        // The built preview Live runs over plays on actor 202, not the GPose actor 201: it shows too (the one wait reads it, ruling Q3).
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, false, false, true, false, false, false, false,
            false, false, false, false, true, false, null, clip, TargetShown: true);
        var paused = playing with { Paused = true };
        var stopped = playing with { Active = false, Control = false, AtEnd = null };
        var grouped = playing with { Grouped = true };
        var extra = new PlaybackExtra(1000, "D", 201, false, false, false, false, null, 30, null, null, null);
        var live = default(PlaybackState) with { Timeline = 3100, LiveWanted = true };
        var over = live with { Print = "C", Timeline = 3184, Actor = 202, Loop = true, LivePreview = new LiveOver("C", 3184, 202, null) };

        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null, params (Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, given ?? extra);
            foreach (var answer in answers)
                hands.Answers.Enqueue(answer);
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        // Live's start, as its gates reach it: Live wanted and not started, the body there, the motion decoded, nothing refusing.
        var liveStart = new PlaybackEvent(Kind.Live);

        // A refused play publishes nothing: Live's play on the clip's own file answers No, or throws; over a preview the hold isn't stored.
        // Live then ends through the End door, as any Live error does (its calls after the play).
        string[] liveEnds = ["ForgetMotion", "StopDisplay@StopLive()", "Sought"];
        var state = live;
        var hands = Step(ref state, stopped, liveStart, answers: [(Answer.No, "The character is not drawn.")]);
        check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3184 B 201 body)", .. liveEnds]) &&
              state == live with { LiveWanted = false, LiveError = "The character is not drawn." },
            "rules: a refused play on the clip's own file publishes nothing, and Live ends on the playback's text [read]");
        state = live;
        hands = Step(ref state, stopped, liveStart, answers: [(Answer.Threw, "The playback is disposed.")]);
        check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3184 B 201 body)", .. liveEnds]) &&
              state == live with { LiveWanted = false, LiveError = "The playback is disposed." },
            "rules: a play that throws on the clip's own file publishes nothing, and Live ends on the message [read]");
        state = over with { LiveRedrawn = true, ReloadHold = 12 };
        hands = Step(ref state, paused, liveStart, answers: [(Answer.No, "The character is not drawn.")]);
        check(hands.Calls is ["Play@LiveOverPreview(3184 C 202 body paused=1.5)", "ForgetMotion", "StopDisplay@StopLive()", "StopPlayback@StopLive()", ..] &&
              state is { ReloadHold: null, LiveRedrawn: false, Print: null, LiveError: "The character is not drawn." },
            "rules: a refused play over a preview stores no hold, and Live ends with the preview, as any Live error there [read]");
        state = live;
        hands = Step(ref state, stopped with { Actor = null }, liveStart);
        check(hands.Calls.SequenceEqual(liveEnds) && state == live with { LiveWanted = false, LiveError = "Enter GPose to show your edits live." },
            "rules: Live on the clip's own file with no actor in GPose ends, playing nothing [read]");
        state = live;
        hands = Step(ref state, playing, liveStart, answers: [(Answer.Ok, null), (Answer.Ok, null), (Answer.Ok, null), (Answer.No, "The display is gone.")]);
        check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3184 B 201 body)", "ForgetDocument", "Sought", "StartDisplay@StartDisplay(201 B)", "ForgetMotion",
                  "StopDisplay@StopLive()", "StopPlayback@StopLive()", "Sought"]) &&
              state is { Print: null, Actor: 201, LiveWanted: false, LiveStarted: false, MemberStarted: false, LiveError: "The display is gone." },
            "rules: a display that doesn't start ends Live on its text, with the clip it played, and Live isn't started [read]");

        // The hold after a redraw (ReplayHold's three cases, moved from PartnerTimelineFixture): paused at the playback's held clip time in the
        // play's own call (cell 6), the playhead on its frame after it; playing, or in the play group, not paused.
        var held = paused with { HeldSeconds = 1.523f };
        state = over with { LiveRedrawn = true };
        hands = Step(ref state, held, liveStart);
        check(hands.Calls.SequenceEqual(["Play@LiveOverPreview(3184 C 202 body paused=1.523)", "Playhead", "Sought", "StartDisplay@StartDisplay(202 C)"]) &&
              hands.Orders[1].Frame == 46 && hands.Orders[2].Frame == 46 && state is { ReloadHold: null, LiveStarted: true, MemberStarted: true, LiveRedrawn: false },
            "rules: live over a preview: a paused clip played again after a redraw is paused at its held clip time in its play, the playhead on that " +
            "time's frame [cell 6; ruling Q1; 3c (884)]");
        state = over with { LiveRedrawn = true };
        hands = Step(ref state, playing, liveStart);
        check(hands.Calls[0] == "Play@LiveOverPreview(3184 C 202 body)" && state.ReloadHold == null,
            "rules: live over a preview: a playing clip played again after a redraw plays on [ruling Q1; 3c (884)]");
        state = over with { LiveRedrawn = true };
        hands = Step(ref state, held with { Grouped = true }, liveStart);
        check(hands.Calls[0] == "Play@LiveOverPreview(3184 C 202 body)" && state.ReloadHold == null,
            "rules: live over a preview: in the play group the group puts a clip played again back on the shared frame [ruling Q1; 3c (884)]");

        // Over a preview the hold is stored also when it is none: an older one is gone.
        state = over with { LiveRedrawn = true, ReloadHold = 12, RepeatArmed = true };
        Step(ref state, playing, liveStart);
        check(state is { ReloadHold: null, RepeatArmed: false }, "rules: a play over a built preview replaces an older hold with none, and disarms [read]");

        // On the clip's own file only a redraw holds, and only a redraw disarms.
        state = live with { RepeatArmed = true };
        hands = Step(ref state, paused, liveStart);
        check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3184 B 201 body)", "ForgetDocument", "Sought", "StartDisplay@StartDisplay(201 B)"]) &&
              state is { ReloadHold: null, RepeatArmed: true, Print: "B", Timeline: 3184, Actor: 201, Face: false, LiveStarted: true, MemberStarted: true } &&
              hands.Orders[2].Frame == -1,
            "rules: on the clip's own file without a redraw nothing holds and the arm stays; the clip's own file is the target [3c (881 rerun)]");
        state = live with { RepeatArmed = true, LiveRedrawn = true, ReloadHold = 12 };
        hands = Step(ref state, held, liveStart);
        check(hands.Calls.SequenceEqual(["Play@LiveOwnFile(3184 B 201 body paused=1.523)", "ForgetDocument", "Playhead", "Sought", "StartDisplay@StartDisplay(201 B)"]) &&
              hands.Orders[3].Frame == 46 && state is { ReloadHold: null, RepeatArmed: false, LiveRedrawn: false },
            "rules: on the clip's own file a redraw plays the paused clip again paused at its held clip time, the frame sought its frame (not none), and " +
            "disarms [cell 6; D]");
        state = live with { LiveRedrawn = true, ReloadHold = 12 };
        Step(ref state, playing, liveStart);
        check(state.ReloadHold == null, "rules: on the clip's own file a redraw of a playing clip replaces an older hold with none [D]");
        state = live;
        Step(ref state, playing with { Clip = clip with { Face = true } }, liveStart);
        check(state.Face, "rules: on the clip's own file a face plays in the face slot [read]");

        // Over a preview that plays, not redrawn: no play, the display only.
        state = over;
        hands = Step(ref state, playing, liveStart);
        check(hands.Calls.SequenceEqual(["StartDisplay@StartDisplay(202 C)"]) && state is { LiveStarted: true, MemberStarted: true },
            "rules: over a preview that plays and wasn't redrawn Live only starts the display [trace redraw-paused-over-preview]");
        state = over;
        hands = Step(ref state, stopped, liveStart);
        check(hands.Calls.SequenceEqual(["Play@LiveOverPreview(3184 C 202 body)", "StartDisplay@StartDisplay(202 C)"]),
            "rules: over a preview that no longer plays Live plays it again [read]");

        // Back to the start, paused: the playhead at 0, no play.
        var back = new PlaybackEvent(Kind.BackToStart);
        state = target with { RepeatArmed = true };
        hands = Step(ref state, paused, back);
        check(hands.Calls.SequenceEqual(["Playhead"]) && hands.Orders[0] is { Frame: 0, Flag: false } && state == target with { RepeatArmed = true },
            "rules: back to the start paused moves the playhead to 0 and plays nothing [ruling 836c2482]");

        // Back to the start, playing: plays from 0, disarmed.
        state = target with { RepeatArmed = true };
        hands = Step(ref state, playing, back);
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(3182 A 201 body)", "Sought"]) && hands.Orders[2].Frame == 0 && !state.RepeatArmed,
            "rules: back to the start playing plays from 0, disarmed, the frame sought 0 [ruling 836c2482]");
        state = target;
        hands = Step(ref state, paused, back with { Flag = true });
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(3182 A 201 body)", "Sought"]), "rules: back to the start with play plays a paused clip from 0 [ruling 836c2482]");
        state = default;
        hands = Step(ref state, playing, back);
        check(hands.Calls.Count == 0, "rules: back to the start with nothing shown does nothing [read]");

        // Back to the start in the group: the group's replay when it plays or with play, else its frame 0; the playhead as the mirror's.
        state = target;
        hands = Step(ref state, grouped, back, extra with { GroupPlaying = true });
        check(hands.Calls.SequenceEqual(["GroupReplay", "Playhead"]) && hands.Orders[1] is { Frame: 0, Flag: true },
            "rules: back to the start in a playing group replays the group, the playhead at 0 as the mirror's [read]");
        hands = Step(ref state, grouped, back with { Flag = true });
        check(hands.Calls.SequenceEqual(["GroupReplay", "Playhead"]), "rules: back to the start with play in a paused group replays the group [read]");
        hands = Step(ref state, grouped, back);
        check(hands.Calls.SequenceEqual(["GroupFrame", "Playhead"]) && hands.Orders[0].Seconds == 0,
            "rules: back to the start in a paused group sets the group's frame to 0 [read]");

        // The end of a clip that doesn't loop: plays again only when armed; a loop never; Live never.
        var end = new PlaybackEvent(Kind.SyncEnd);
        var once = target with { Loop = false };
        state = once with { RepeatArmed = true };
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(3182 A 201 body)", "Sought"]) && !state.RepeatArmed,
            "rules: a clip that doesn't loop plays again at its end once armed [script 185; cell 17]");
        state = once;
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.Count == 0 && state == once, "rules: an end not armed plays nothing [script 185; cell 17]");
        state = once;
        Step(ref state, playing, end);
        check(state.RepeatArmed, "rules: a clip seen before its end arms its repeat [script 185; cell 17]");
        state = target with { RepeatArmed = true };
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.Count == 0, "rules: a loop is never played again at its end [script 185; cell 17]");
        state = once with { RepeatArmed = true, LiveWanted = true };
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.Count == 0, "rules: under Live the end plays nothing [script 185; cell 17]");
        // A face under Live: its expression plays once and leaves the face slot empty, so it plays again at its end as without Live.
        var faceOnce = once with { Timeline = 6261, Face = true, LiveWanted = true, LiveStarted = true };
        state = faceOnce with { RepeatArmed = true };
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(6261 A 201 face)", "Sought"]) && !state.RepeatArmed && state.LiveWanted,
            "rules: a face under Live plays again at its end once armed, Live staying on [probe 996, 2026-12-01]");
        state = faceOnce with { RepeatArmed = true };
        hands = Step(ref state, playing with { AtEnd = null, Control = false }, end);
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(6261 A 201 face)", "Sought"]),
            "rules: a face under Live whose control is gone plays again once armed [probe 996, 2026-12-01]");
        state = faceOnce;
        hands = Step(ref state, playing with { AtEnd = true }, end);
        check(hands.Calls.Count == 0 && state == faceOnce, "rules: a face under Live not seen before its end isn't played again [probe 996, 2026-12-01]");
        state = once with { RepeatArmed = true };
        hands = Step(ref state, paused with { AtEnd = true }, end);
        check(hands.Calls.Count == 0, "rules: a paused clip's end plays nothing (SyncPlayback's follow branch only) [read]");

        // An end unknown counts as the end once armed.
        state = once with { RepeatArmed = true };
        hands = Step(ref state, playing with { AtEnd = null }, end);
        check(hands.Calls.SequenceEqual(["Playhead", "Play@Replay(3182 A 201 body)", "Sought"]), "rules: an end unknown and armed plays the clip again [read]");

        // Play pressed with nothing playing: a target, disarm and play; none, nothing.
        var toggle = new PlaybackEvent(Kind.PlayToggled);
        state = target with { RepeatArmed = true };
        hands = Step(ref state, stopped, toggle);
        check(hands.Calls.SequenceEqual(["Play@TogglePlay(3182 A 201 body)"]) && !state.RepeatArmed, "rules: play pressed with nothing playing plays the target, disarmed [read]");
        state = default;
        hands = Step(ref state, stopped, toggle);
        check(hands.Calls.Count == 0, "rules: play pressed with nothing playing and no target does nothing [read]");
        state = target;
        hands = Step(ref state, paused, toggle);
        check(hands.Calls.SequenceEqual(["Resume@TogglePlay()"]), "rules: play pressed while paused resumes [read]");
        hands = Step(ref state, playing, toggle);
        check(hands.Calls.SequenceEqual(["Pause@TogglePlay(sounds)"]), "rules: play pressed while playing pauses [read]");
        hands = Step(ref state, grouped, toggle);
        check(hands.Calls.SequenceEqual(["GroupToggle"]), "rules: play pressed in the play group toggles the group [read]");

        // A step pauses: alone its own pause; in the group the group's.
        var step = new PlaybackEvent(Kind.StepPause);
        state = target;
        hands = Step(ref state, playing, step);
        check(hands.Calls.SequenceEqual(["Pause@PauseForStep(sounds)"]), "rules: a step pauses a lone playing clip [ruling (cell 15); Task 2 step-pauses]");
        hands = Step(ref state, grouped, step);
        check(hands.Calls.SequenceEqual(["GroupPause"]), "rules: a step in the play group pauses the group [ruling (cell 15); Task 2 step-pauses]");
        hands = Step(ref state, paused, step);
        check(hands.Calls.Count == 0, "rules: a step on a paused clip pauses nothing [ruling (cell 15); Task 2 step-pauses]");

        // The play bar over every actor.
        var on = new PlaybackEvent(Kind.PlayingSet, Flag: true);
        var off = on with { Flag = false };
        state = target;
        check(Step(ref state, grouped, on, extra with { GroupPlaying = true }).Calls.Count == 0 &&
              Step(ref state, grouped, on).Calls.SequenceEqual(["GroupToggle"]) && Step(ref state, grouped, off).Calls.Count == 0,
            "rules: the play bar in the group toggles only when the group plays otherwise [read]");
        check(Step(ref state, playing, off).Calls.SequenceEqual(["Pause@TogglePlay(sounds)"]) && Step(ref state, playing, on).Calls.Count == 0 &&
              Step(ref state, paused, on).Calls.SequenceEqual(["Resume@TogglePlay()"]) && Step(ref state, stopped, on).Calls.SequenceEqual(["Play@TogglePlay(3182 A 201 body)"]),
            "rules: the play bar alone toggles only when it differs, as the play button does [read]");
        state = default;
        check(Step(ref state, stopped, on).Calls.Count == 0, "rules: the play bar alone with nothing there to play does nothing [read]");

        // The build's play, the character shown: another epoch, nothing; refused, the preview ends with the refusal's text (ruling 2026-11-27);
        // either way its job is told (it keeps the animation service busy until then).
        var build = new PlaybackEvent(Kind.BuildPlay, Epoch: 3, Timeline: 3184, Print: "E", Actor: 201, Face: true, Loop: false);
        var building = default(PlaybackState) with { Timeline = 3182, Actor = 201, Loop = true, Job = true, BuildEpoch = 3, RepeatArmed = true };
        state = building;
        hands = Step(ref state, playing, build);
        check(hands.Calls.SequenceEqual(["Publish", "Play@StartPreview(3184 E 201 face)", "LearnProps", "BuildDone"]) && hands.Orders[2].Actor == 201 &&
              hands.Orders[3].Flag && state == building with { Print = "E", Timeline = 3184, Face = true, Loop = false, RepeatArmed = false, MemberStarted = true },
            "rules: the build plays its binding and timeline, disarmed, and once it plays it is started, learns its props and its job is told it played " +
            "[read; slow redraw, Review Focus 4]");
        state = building;
        hands = Step(ref state, playing, build with { Epoch = 2 });
        check(hands.Calls.SequenceEqual(["BuildDone"]) && !hands.Orders[0].Flag && state == building,
            "rules: a build of another epoch plays nothing and changes nothing; its job is told it didn't play [read; slow redraw, Review Focus 4]");
        // Refused (the GPose target changed): its job is told it didn't play, then the preview ends as Stop ends it, the mod coming down with the
        // redraw the build owes, and the status shows why. Alone, nothing playing; in the play group (a member only while a clip plays: the
        // one from before, which stops; alone with an older clip playing, it stops too): no started mark, out of the group, nothing for the
        // group. The job is told the refusal's text, its status (review F1).
        var changed = "The GPose target changed. Press Preview again.";
        string[] refusedEnds = ["Publish", "Play@StartPreview(3184 E 201 face)", "BuildDone", "ForgetBuilt", "ForgetLooks", "ForgetDocument", "Sought",
            "ClearMember", "ClearFiles", "StopMod@StopAndRedraw()"];
        string[] playingEnds = [.. refusedEnds[..5], "StopPlayback@Stop()", .. refusedEnds[5..]];
        foreach (var (facts, ends, where) in new[] { (stopped with { ModUp = true, Redrawn = true }, refusedEnds, "alone"),
                     (playing with { ModUp = true, Redrawn = true }, playingEnds, "alone, an older clip playing"),
                     (grouped with { ModUp = true, Redrawn = true }, playingEnds, "in the play group") })
        {
            state = building;
            hands = Step(ref state, facts, build, answers: [(Answer.Ok, null), (Answer.No, changed)]);
            check(hands.Calls.SequenceEqual(ends) && hands.Orders[2] is { Act: PlaybackAct.BuildDone, Flag: false, Text: var told } && told == changed &&
                  hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true } &&
                  state == building with
                  {
                      Print = null, Actor = null, Timeline = 3184, Loop = false, RepeatArmed = false, PreviewError = changed, BuildEpoch = 4, LooksEpoch = 1,
                  },
                $"rules: a build whose play is refused ({where}) ends the preview with the refusal's text: its job told it didn't play and why, the " +
                "target and the built preview gone, the mod down with the redraw the build owes, no started mark [ruling 2026-11-27; review F1]");
        }
        // Live on when Preview was pressed: refused at its content step Live stays on, so refused at its play Live comes back on the clip's own
        // file (Live on's End door, then Live's fields and the read), the text kept (review R1). A face opened on its own has Live only over its
        // build: it stays off.
        {
            state = building with { LiveAfterPreview = true };
            var refusedOn = stopped with { ModUp = true, Redrawn = true };
            hands = Step(ref state, refusedOn, build, answers: [(Answer.Ok, null), (Answer.No, changed)]);
            check(hands.Calls.SequenceEqual([.. refusedEnds, "ForgetStale", "ReadAgain", "EnsureRead"]) &&
                  state is { LiveWanted: true, LiveStarted: false, LivePreview: null, LiveAfterPreview: false, Print: null, Actor: null } &&
                  state.PreviewError == changed,
                "rules: a build refused at its play brings Live back on the clip's own file when Live was on, as a refusal at the content step " +
                "leaves it on, the refusal's text kept [ruling 2026-11-27; review R1]");
            state = building with { LiveAfterPreview = true };
            hands = Step(ref state, refusedOn, build, extra with { Carried = true }, (Answer.Ok, null), (Answer.No, changed));
            check(hands.Calls.SequenceEqual(refusedEnds) && state is { LiveWanted: false, LiveAfterPreview: false, Print: null } && state.PreviewError == changed,
                "rules: a face opened on its own whose build is refused at its play stays without Live, which plays only over its build [review R1]");
        }
        // A preview pressed while the build ran waits beside it (Waiting): the refused build's end keeps that wait, which starts once the job has
        // ended, as before the ruling; nothing of the refused build goes with it (review R2).
        {
            state = building with { Waiting = true };
            var beside = stopped with { ModUp = true, Redrawn = true };
            hands = Step(ref state, beside, build, answers: [(Answer.Ok, null), (Answer.No, changed)]);
            var kept = state is { Waiting: true, Print: null, Actor: null } && hands.Calls.SequenceEqual(refusedEnds);
            var ended = stopped;
            var running = Step(ref state, ended with { Building = true }, new PlaybackEvent(Kind.Poll));
            var turn = Step(ref state, ended, new PlaybackEvent(Kind.Poll));
            var starts = Step(ref state, ended, new PlaybackEvent(Kind.Poll));
            check(kept && running.Calls.Count == 0 && turn.Calls.Count == 0 && starts.Calls is ["StartWaiting", ..] && state is { Waiting: false, Job: false },
                "rules: a wait queued beside a build whose play is refused is kept, and starts once the job has ended [ruling 2026-11-27; review R2]");
        }

        // After a look reload: in the group no hold; alone and paused, the frame last sought.
        var reload = new PlaybackEvent(Kind.AfterReload);
        state = target with { ReloadHold = 12, RepeatArmed = true };
        hands = Step(ref state, paused with { Grouped = true }, reload);
        check(hands.Calls.SequenceEqual(["Play@AfterReload(3182 A 201 body)", "ReloadDone"]) && state is { ReloadHold: null, RepeatArmed: false, MemberStarted: true },
            "rules: after a look reload in the group nothing holds, an older hold is gone, the reload counts as a start, and its job ends " +
            "[read (C10); slow redraw, cell 7]");
        state = target;
        hands = Step(ref state, held, reload);
        check(hands.Calls.SequenceEqual(["Play@AfterReload(3182 A 201 body paused=1.523)", "Playhead", "Sought", "ReloadDone"]) && hands.Orders[1].Frame == 46 &&
              state.ReloadHold == null,
            "rules: after a look reload a lone paused clip plays again paused at its held clip time, not the frame last sought, the playhead on its frame [cell 8]");
        state = target;
        hands = Step(ref state, paused, reload);
        check(hands.Calls[0] == "Play@AfterReload(3182 A 201 body paused=1)" && state.ReloadHold == null,
            "rules: after a look reload a lone paused clip with no held time plays again paused at the frame last sought [cell 8; read (C10)]");
        state = target;
        hands = Step(ref state, paused, reload, extra with { Sought = -1 });
        check(hands.Calls[0] == "Play@AfterReload(3182 A 201 body)" && state.ReloadHold == null,
            "rules: after a look reload with no held time and no frame sought nothing holds [read (C10)]");
        state = target;
        Step(ref state, playing, reload, answers: [(Answer.No, null)]);
        check(state.MemberStarted, "rules: after a look reload the started mark is set whatever the play answered [read]");

        // The group's play again: own target, its timeline, actor, face; a loader's clip, the playing timeline on the workspace's actor.
        var again = new PlaybackEvent(Kind.GroupPlayAgain);
        state = target with { Face = true, RepeatArmed = true };
        hands = Step(ref state, grouped, again);
        check(hands.Calls.SequenceEqual(["Play@PlayAgain(3182 D 201 face)"]) && !state.RepeatArmed,
            "rules: the group's play again plays the own target's timeline and face, on the binding the game plays, disarmed [trace group-hold]");
        state = target with { Actor = null };
        hands = Step(ref state, grouped, again, extra with { SessionActor = 205 });
        check(hands.Calls.SequenceEqual(["Play@PlayAgain(3182 D 205 body)"]), "rules: the group's play again of a target without an actor plays on the workspace's [read]");
        state = default;
        hands = Step(ref state, grouped with { Timeline = 700 }, again, extra with { SessionActor = 205 });
        check(hands.Calls.SequenceEqual(["Play@PlayAgain(700 D 205 body)"]), "rules: the group's play again of a loader's clip plays the playing timeline on the workspace's actor, body [trace group-hold]");
        hands = Step(ref state, grouped, again, extra with { Played = null });
        check(hands.Calls.Count == 0, "rules: the group's play again with no binding played does nothing [read]");
        hands = Step(ref state, grouped with { Active = false }, again);
        check(hands.Calls.Count == 0, "rules: the group's play again of a loader's clip no longer playing does nothing [read]");

        // The group's hold: the pause lets the sounds play on, and the seek after it is decided on the facts after the pause.
        state = target;
        hands = Step(ref state, grouped, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f));
        check(hands.Calls.SequenceEqual(["Pause@Hold(nosounds)", "Seek@Seek(2.333 D)"]),
            "rules: the group's hold pauses with the sounds playing on, then seeks the binding the game plays, the playback still active after its pause [trace group-hold]");
        var (_, asking) = PlaybackRules.Step(target, grouped, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f), extra);
        var (gone, onceGone) = PlaybackRules.Step(target, grouped with { Active = false },
            new PlaybackEvent(Kind.Answered, Asked: asking[0], Answer: Answer.No, Text: "The character is gone."), extra, rows);
        check(asking is [{ Act: PlaybackAct.Pause, Asks: true }] && onceGone.IsEmpty && gone == target,
            "rules: the group's hold seeks nothing when its pause ended the playback, as before the ruling [read; ruling 2026-11-27]");
        // A pause refused, or thrown, with the playback still there: the clip is left where it is, no seek onto the shared frame (a throw's
        // text is the guarded call's preview error, as before).
        state = target;
        hands = Step(ref state, grouped, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f), answers: [(Answer.No, null)]);
        check(hands.Calls.SequenceEqual(["Pause@Hold(nosounds)"]) && state == target,
            "rules: the group's hold whose pause was refused orders no seek and leaves the state as it was [ruling 2026-11-27]");
        state = target;
        hands = Step(ref state, grouped, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f), answers: [(Answer.Threw, "The playback is disposed.")]);
        check(hands.Calls.SequenceEqual(["Pause@Hold(nosounds)"]) && state == target with { PreviewError = "The playback is disposed." },
            "rules: the group's hold whose pause threw orders no seek, the throw's text the preview error [ruling 2026-11-27]");
        state = target;
        hands = Step(ref state, grouped, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f), answers: [(Answer.Ok, null)]);
        check(hands.Calls.SequenceEqual(["Pause@Hold(nosounds)", "Seek@Seek(2.333 D)"]) && state == target,
            "rules: the group's hold whose pause paused still seeks onto the shared frame [ruling 2026-11-27; trace group-hold]");
        hands = Step(ref state, grouped with { Paused = true }, new PlaybackEvent(Kind.GroupHold, Seconds: 2.333f));
        check(hands.Calls.SequenceEqual(["Seek@Seek(2.333 D)"]), "rules: the group's hold of a paused clip only seeks [read]");

        // A guarded call: Ok clears the preview error, Threw sets it, No leaves it.
        foreach (var (answer, text, after, how) in new (Answer, string?, string?, string)[]
                 {
                     (Answer.Ok, null, null, "Ok clears the preview error"), (Answer.Threw, "The playback is disposed.", "The playback is disposed.", "Threw sets it"),
                     (Answer.No, null, "Before.", "No leaves it"),
                 })
        {
            state = target with { PreviewError = "Before." };
            Step(ref state, playing, toggle, answers: [(answer, text)]);
            check(state.PreviewError == after, $"rules: a guarded call through the rules: {how} [read]");
        }

        // Every frame a lone clip plays the shell steps the end (and a recording's hold step decides nothing): a frame they decide nothing on
        // allocates nothing.
        var quiet = new FakeHands(playing, extra);
        var still = target with { RepeatArmed = true };
        var hold = new PlaybackEvent(Kind.SyncHold);
        PlaybackRunner.Run(ref still, quiet, hold);
        PlaybackRunner.Run(ref still, quiet, end);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            PlaybackRunner.Run(ref still, quiet, hold);
            PlaybackRunner.Run(ref still, quiet, end);
        }
        check(GC.GetAllocatedBytesForCurrentThread() == before && quiet.Calls.Count == 0 && still == target with { RepeatArmed = true },
            "rules: a frame the hold and the end decide nothing on allocates nothing and keeps the state [read]");
    }

    /// <summary>
    /// The Body door's rows, one case per line of the plan's row table, through the runner and the rules' own Step; each check's text
    /// ends with its source in brackets. Live plays the clip's own binding B on actor 201, or over the built preview C; the looks' epoch is 4.
    /// </summary>
    private static void Body(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null);
        var there = new PlaybackFacts(true, 201, true, true, true, true, false, 3184, true, false, false, false, true, false, false, false, false,
            false, false, false, false, false, false, null, clip);
        // Mid-redraw the actor is there but not drawn, its control gone; back, it is drawn again and not shown yet.
        var gone = there with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        var back = gone with { Available = true, Drawn = true, TargetDrawn = true };
        var seen = back with { Shown = true };
        var paused = there with { Paused = true };
        var extra = new PlaybackExtra(1000, "B", 201, false, false, false, false, null, 45, null, null, null);
        var live = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, LooksEpoch = 4 };
        var over = live with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
        var waiting = live with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 };
        var shown = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, RepeatArmed = true, LooksEpoch = 4 };

        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null)
        {
            var hands = new FakeHands(facts, given ?? extra);
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        // The Body door is the first of Live's gates: a wait orders nothing after it, a body back lets the gates go on to Live's start.
        var body = new PlaybackEvent(Kind.Live);
        var starts = "Play@LiveOwnFile(3184 B 201 body)";
        var beforeReload = new PlaybackEvent(Kind.BeforeReload, Epoch: 4);
        var afterReload = new PlaybackEvent(Kind.AfterReload, Epoch: 4);

        // The body goes under Live: the display let go, uncaught; Live not started, redrawn, and waiting from this frame on.
        foreach (var (start, where) in new[] { (live, "on the clip's own file"), (over, "over a built preview") })
        {
            var state = start;
            var hands = Step(ref state, gone, body);
            check(hands.Calls.SequenceEqual(["StopDisplay@UpdateLive()", "ForgetMotion"]) && hands.Orders is [{ Catch: OrderCatch.None, Asks: true }, ..] &&
                  state == start with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 },
                $"rules: the body goes under Live {where}: the display is let go, and Live waits for the body 10 s from now " +
                "[traces redraw-playing-live, redraw-paused-over-preview, mod-off-partner-live (both workspaces)]");
        }
        {
            var state = live;
            var throwing = new FakeHands(gone, extra);
            throwing.Answers.Enqueue((Answer.Threw, "The display is disposed."));
            var reached = false;
            try { PlaybackRunner.Run(ref state, throwing, body, rows); }
            catch (InvalidOperationException e) when (e.Message == "The display is disposed.") { reached = true; }
            check(reached && state == live, "rules: a display's stop that throws reaches the caller, Live still started as before the stop [read]");
        }
        {
            // The wait after the let go reads the facts as they are after the display's stop, as WaitingForDraw read them after it.
            var (_, asking) = PlaybackRules.Step(live, gone, body, extra);
            var stopped = new PlaybackEvent(Kind.Answered, Asked: asking is [var stop] ? stop : default, Answer: Answer.Ok);
            var (whileStopping, stoppingOrders) = PlaybackRules.Step(live, gone with { Display = false, Stopping = true }, stopped, extra);
            var (onceBack, backOrders) = PlaybackRules.Step(live, seen with { Display = false }, stopped, extra);
            check(asking is [{ Act: PlaybackAct.StopDisplay, Asks: true }] &&
                  stoppingOrders is [{ Act: PlaybackAct.ForgetMotion }] && whileStopping.DrawWaitUntil == null &&
                  backOrders is [{ Act: PlaybackAct.ForgetMotion }, { Act: PlaybackAct.Play, Site: PlaybackSites.LiveOwnFile, Asks: true }] &&
                  onceBack is { DrawWaitUntil: null, LiveStarted: false, LiveRedrawn: false },
                "rules: once the display is let go the wait is decided on the facts after the stop: a stop running then waits, a character shown then goes " +
                "on to Live's start [read; Q3]");
        }

        // Back: the character shown, not only its skeleton back (ruling Q3).
        {
            var state = waiting;
            var drawnOnly = Step(ref state, back, body);
            var hands = Step(ref state, seen, body);
            check(drawnOnly.Calls.Count == 0 && hands.Calls is [var first, ..] && first == starts && state.DrawWaitUntil == null,
                "rules: Live starts again once the character shows, not when its skeleton is back: the wait ends, and Live plays the clip again " +
                "[Q3; trace redraw-paused-over-preview (1932 ms); cell 5]");
        }

        // The deadline is set once, from the first frame without the character; once it passed Live ends with the note (ruling Q6).
        {
            var state = live with { LiveStarted = false };
            var calls = new List<List<string>>();
            foreach (var now in new long[] { 1000, 5000, 11_000 })
                calls.Add(Step(ref state, gone with { Available = true }, body, extra with { Now = now }).Calls);
            check(calls[0].Count == 0 && calls[1].Count == 0 && !calls[2].Contains(starts) &&
                  state is { LiveWanted: false, DrawWaitUntil: null, LiveError: PlaybackRules.CharacterGone },
                "rules: Live gives up waiting 10 s after the first frame without the character and ends with the note, playing nothing [Q6; cell 10]");
            state = live with { LiveStarted = false, DrawWaitUntil = 11_000 };
            Step(ref state, seen, body, extra with { Now = 10_000 });
            check(state.DrawWaitUntil == null, "rules: the deadline goes once the character shows [Q3; cell 10]");
        }

        // A stop or a look reload redraws the character itself: Live waits for it to end, with no deadline.
        foreach (var (facts, what) in new[] { (gone with { Stopping = true }, "a stop"), (gone with { Looks = true, LooksLive = true }, "a look reload") })
        {
            var state = live with { LiveStarted = false };
            var hands = Step(ref state, facts, body);
            check(hands.Calls.Count == 0 && state.DrawWaitUntil == null, $"rules: while {what} still runs Live waits, with no deadline [trace live-after-stop; cell 2]");
        }

        // No actor to wait for: no wait, and the deadline goes; Live's start then finds no actor in GPose.
        {
            var state = waiting;
            var hands = Step(ref state, gone with { Actor = null, Available = true }, body);
            check(!hands.Calls.Contains("StopDisplay@UpdateLive()") && state is { DrawWaitUntil: null, LiveWanted: false, LiveError: PlaybackRules.EnterGPose },
                "rules: with no actor to wait for nothing waits, and the deadline goes [read]");
        }

        // Nothing to lose: Live not started (its body there) goes on to its start; no target, Live shows on.
        {
            var state = live with { LiveStarted = false };
            var notStarted = Step(ref state, there, body).Calls is [var first, ..] && first == starts;
            state = live with { Actor = null };
            var hands = Step(ref state, gone with { Actor = null, Available = true }, body);
            check(notStarted && hands.Calls.SequenceEqual(["ShowLayers"]) && state == live with { Actor = null },
                "rules: with Live not started, or no target, nothing is let go [read]");
        }

        // Every frame Live is wanted the shell steps the Body door: a body there, or a wait running, allocates nothing.
        {
            var (still, shows) = PlaybackRules.Step(live, there, body, extra);
            var (held, none) = PlaybackRules.Step(waiting, gone, body, extra);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                PlaybackRules.Step(live, there, body, extra);
                PlaybackRules.Step(waiting, gone, body, extra);
            }
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && still == live && shows is [{ Act: PlaybackAct.ShowLayers }] && held == waiting &&
                  none == ImmutableArray<PlaybackOrder>.Empty,
                "rules: a frame with the body there only shows the layers and keeps the state, a waiting frame orders nothing, and neither allocates [read]");
        }

        // A look reload under Live on the clip's own file: the redraw owed, disarmed, the display let go, uncaught; Live plays the clip again.
        {
            var state = live with { RepeatArmed = true };
            var hands = Step(ref state, there, beforeReload);
            check(hands.Calls.SequenceEqual(["OweRedraw", "StopDisplay@BeforeReload()", "ForgetMotion"]) && hands.Orders is [_, { Catch: OrderCatch.None, Asks: true }, _] &&
                  state == live with { LiveStarted = false, LiveRedrawn = true },
                "rules: a look reload under Live on the clip's own file lets go of the display, disarms, owes the redraw, and marks Live redrawn [trace look-reload-live]");
        }

        // Over a built preview: the display let go, but not redrawn (ReloadReplaysLive's two cases, moved from PartnerTimelineFixture).
        {
            var state = over;
            var hands = Step(ref state, there, beforeReload);
            // The reload's own play then puts the build back onto the shared frame: Live's display starting again is no start (review M2).
            check(hands.Calls.SequenceEqual(["OweRedraw", "StopDisplay@BeforeReload()", "ForgetMotion"]) && state == over with { LiveStarted = false, LiveReloaded = true },
                "rules: a look reload under Live over a built preview lets go of the display and doesn't mark Live redrawn [ReloadReplaysLive's two cases, moved; trace look-reload-paused-live]");
            state = live;
            Step(ref state, paused, beforeReload);
            hands = Step(ref state, paused, body);
            check(state is { LiveRedrawn: false, LiveStarted: true, ReloadHold: null } && hands.Calls is ["Play@LiveOwnFile(3184 B 201 body paused=1.5)", ..],
                "rules: live on the clip's own file: a look update's redraw plays the clip again as after a redraw from outside, so a paused one is paused " +
                "again in its play [ReloadReplaysLive's two cases, moved; trace look-reload-paused-live; cell 8]");
            state = over;
            Step(ref state, paused, beforeReload);
            var redrawn = state.LiveRedrawn;
            hands = Step(ref state, paused, afterReload);
            check(!redrawn && hands.Calls.SequenceEqual(["Play@AfterReload(3184 C 201 body paused=1.5)", "Playhead", "Sought", "ReloadDone"]) && state.ReloadHold == null,
                "rules: live over a preview: a look update's redraw leaves the replay to the preview, which plays it paused at its time; the reload's job ends " +
                "then [ReloadReplaysLive's two cases, moved; slow redraw, cell 7; cell 8]");
        }

        // Under a plain preview: no display call; disarmed, the redraw owed.
        {
            var state = shown;
            var hands = Step(ref state, there, beforeReload);
            check(hands.Calls.SequenceEqual(["OweRedraw"]) && state == shown with { RepeatArmed = false },
                "rules: a look reload under a plain preview calls nothing, disarms, and owes the redraw [trace look-reload-preview]");
        }

        // Overtaken (a stop or a new preview since: another epoch): nothing before the redraw, no redraw owed, and nothing after it.
        foreach (var (start, what) in new[] { (shown, "a preview"), (live, "Live") })
        {
            var state = start;
            var beforeCalls = Step(ref state, there, beforeReload with { Epoch = 3 }).Calls;
            var afterCalls = Step(ref state, there, afterReload with { Epoch = 3 }).Calls;
            check(beforeCalls.Count == 0 && afterCalls.SequenceEqual(["ReloadDone"]) && state == start,
                $"rules: a reload under {what} that was overtaken does nothing before or after its redraw but end its job [read; slow redraw, cell 7]");
        }
        {
            var state = default(PlaybackState) with { LooksEpoch = 4 };
            check(Step(ref state, there, afterReload).Calls.SequenceEqual(["ReloadDone"]), "rules: after a reload with nothing shown nothing plays, and its job ends [read; slow redraw]");
        }

        // After the reload, Live on the clip's own file plays it itself, once the character shows; the reload's job ends first.
        {
            var state = live with { LiveStarted = false, LiveRedrawn = true };
            var hands = Step(ref state, there, afterReload);
            check(hands.Calls.SequenceEqual(["ReloadDone"]) && state == live with { LiveStarted = false, LiveRedrawn = true },
                "rules: after a look reload Live on the clip's own file isn't played: Live plays it itself, once the reload's job ended " +
                "[trace look-reload-live; slow redraw, cell 7]");
        }

        // Reload's redraw: the actor it names, the state as it was.
        {
            var state = live;
            var hands = Step(ref state, there, new PlaybackEvent(Kind.ReloadRedraw, Actor: 203));
            check(hands.Calls.SequenceEqual(["Redraw@Redraw(203)"]) && state == live, "rules: Reload's redraw redraws the actor it names and changes no state [trace mod-off-reload]");
        }

        // The same redraw on a partner and on yourself goes through the same door rows.
        {
            var you = DoorRows("mod-off-partner-live.you.a.trace.txt");
            var partner = DoorRows("mod-off-partner-live.partner1.a.trace.txt");
            var differs = you.Except(partner).Concat(partner.Except(you)).Order(StringComparer.Ordinal).ToArray();
            check(you.Contains("body: gone under Live") && differs.Length == 0,
                $"rules: the two mod-off-partner-live files decide the same door rows [design section 10, update order]{(differs.Length == 0 ? "" : $" (differ: {string.Join(", ", differs)})")}");
        }
    }

    /// <summary>
    /// The End door's rows, one case per reason of the plan's reason table and one per line of its row table, through the runner and
    /// the rules' own Step; each check's text ends with its source in brackets. A built preview plays A on actor 201, its mod up and
    /// the redraw that loaded it owed; Live plays the clip's own binding B there, or runs over that preview.
    /// </summary>
    private static void End(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        var shown = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        // Live on the clip's own file: its display up, no mod; over the preview: the display up beside the mod.
        var own = shown with { ModUp = false, Redrawn = false, Built = false, Display = true };
        var overShown = shown with { Display = true };
        // GPose left: the actor and the playback gone, the service took the mod down itself.
        var left = shown with { Available = false, Actor = null, Drawn = false, Shown = false, TargetDrawn = false, Active = false, Control = false, AtEnd = null,
            ModUp = false };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, 45, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, BuildEpoch = 5, LooksEpoch = 4 };
        var live = default(PlaybackState) with { Print = "B", Timeline = 3182, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, BuildEpoch = 5, LooksEpoch = 4 };
        var over = preview with { LiveWanted = true, LiveStarted = true, LivePreview = new LiveOver("A", 3182, 201, null) };
        // What a stop leaves: no target, no actor, no Live; the build and the looks an epoch on.
        var stopped = preview with { Print = null, Actor = null, BuildEpoch = 6, LooksEpoch = 5 };

        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, params (Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, extra);
            foreach (var answer in answers)
                hands.Answers.Enqueue(answer);
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        var stop = new PlaybackEvent(Kind.Stop);
        string[] previewStops = ["ForgetBuilt", "ForgetLooks", "StopPlayback@Stop()", "ForgetDocument", "Sought", "ClearMember", "ClearFiles", "StopMod@StopAndRedraw()"];
        string[] liveStops = ["ForgetMotion", "StopDisplay@StopLive()", "StopPlayback@StopLive()", "Sought"];
        string[] restStops = ["ForgetBuilt", "ForgetLooks", "ForgetDocument", "Sought", "ClearMember", "ClearFiles"];

        // Stop pressed (the clip closing, a save's first call, a read): everything comes down, the mod with the redraw it owes.
        {
            var state = preview with { Face = true, Waiting = true, LiveAfterPreview = true, ReloadHold = 12, RepeatArmed = true, MemberStarted = true };
            var hands = Step(ref state, shown, stop);
            check(hands.Calls.SequenceEqual(previewStops) && hands.Orders[2].Catch == OrderCatch.StopNote && hands.Orders[4].Frame == -1 &&
                  hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true } && state == stopped with { RepeatArmed = true, MemberStarted = true },
                "rules: Stop ends everything: the waiting preview, Live's return, the target and its face, the looks, the playback, and the mod with the redraw it owes [trace preview-start-stop]");
        }

        // The loader keeps what plays: no stop of the playback. Under Live, Live's own stop still stops it, as StopLive always did.
        {
            var state = preview;
            var hands = Step(ref state, shown, stop with { Flag = true });
            // The replay goes back to the playback where the stop would have stopped it, before the mod's removal and its redraw (Q2/5.6).
            check(hands.Calls.SequenceEqual(previewStops.Select(call => call == "StopPlayback@Stop()" ? "GiveReplayBack@Stop()" : call)) && state == stopped,
                "rules: the loader keeps what plays: Stop.Keep stops no playback, gives its replay back and ends the rest as Stop [trace loader-over-preview; cell 20; Q2/5.6]");
            state = live;
            hands = Step(ref state, own, stop with { Flag = true });
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "DropRedraw"]) && state == stopped,
                "rules: Stop.Keep under Live still stops Live's playback, as Live's end always did; only the preview's own stop is kept [read]");
        }

        // The actor despawned: the redraw owed is dropped first, so the mod comes down without one.
        {
            var state = preview;
            var hands = Step(ref state, shown, new PlaybackEvent(Kind.ActorGone));
            check(hands.Calls.SequenceEqual(["DropRedraw", .. previewStops[..^1], "StopMod@StopTemporaryMod()"]) && state == stopped,
                "rules: an actor that is gone is never redrawn: the redraw owed is dropped first, then everything ends as Stop [trace partner-despawned; cell 21]");
        }

        // A face opens over the body's build (ruling 2026-11-29): the replay goes back, the mod comes down with no redraw, the redraw held.
        {
            var handOver = new PlaybackEvent(Kind.HandOver);
            string[] handOvers = ["ForgetBuilt", "ForgetLooks", "GiveReplayBack@Stop()", "ForgetDocument", "Sought", "ClearMember", "ClearFiles",
                "StopMod@StopTemporaryMod()"];
            var state = preview;
            var hands = Step(ref state, shown, handOver);
            check(hands.Calls.SequenceEqual(handOvers) && hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: null, Flag: false } &&
                  state == stopped with { HeldRedraw = 201 },
                "rules: a hand-over gives the replay back and takes the mod down without the redraw it owes, held for the target's actor [read]");
            var heldState = state;
            var trace = heldState.Shown(Stand).Text();
            check(trace.Contains("heldredraw=201", StringComparison.Ordinal) &&
                  PlaybackState.From(TraceState.Parse(trace), 0) is { HeldRedraw: 201 },
                $"rules: the redraw a hand-over held shows in the trace and reads back ({trace}) [read]");

            // The next Stop, no mod up and the redraw still owed: it is made once, for the actor held.
            var noMod = shown with { ModUp = false };
            hands = Step(ref state, noMod, stop);
            check(hands.Calls.SequenceEqual(previewStops) && hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true } &&
                  state == stopped with { BuildEpoch = 7, LooksEpoch = 6 },
                "rules: a Stop after a hand-over makes the redraw it held, with no mod up [read]");
            hands = Step(ref state, noMod, stop);
            check(hands.Calls.SequenceEqual([.. previewStops[..^1], "DropRedraw"]),
                "rules: the held redraw is made once: a second Stop makes none [read]");

            // The clip opening after the hand-over takes the mod down alone (ModOff), gone or still busy: the redraw stays held for the Stop.
            foreach (var modOff in new[] { noMod, noMod with { ModBusy = true } })
            {
                state = heldState;
                hands = Step(ref state, modOff, new PlaybackEvent(Kind.ModOff));
                check(!hands.Calls.Contains("DropRedraw") && !hands.Calls.Contains("StopMod@StopAndRedraw()") && state == heldState,
                    $"rules: the mod taken down alone after a hand-over keeps the redraw held (busy {modOff.ModBusy}) [read]");
            }
            hands = Step(ref state, noMod, stop);
            check(hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true } && state.HeldRedraw == null,
                "rules: the Stop after the hand-over and the mod's removal alone makes the held redraw [read]");

            // The redraw taken meanwhile (another redraw took the mark): the Stop drops it as before.
            state = heldState;
            hands = Step(ref state, noMod with { Redrawn = false }, stop);
            check(hands.Calls.SequenceEqual([.. previewStops[..^1], "DropRedraw"]) && state.HeldRedraw == null,
                "rules: a held redraw already taken is dropped at the Stop [read]");

            // A face's build over it: its mod up, the Stop takes it down with the redraw for the face's actor.
            state = heldState with { Print = "F", Actor = 201, Face = true };
            hands = Step(ref state, shown, stop);
            check(hands.Calls.SequenceEqual(previewStops) && hands.Orders[^1] is { Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true } && state.HeldRedraw == null,
                "rules: a face's build over a hand-over stops as any preview, the held redraw with it [read]");

            // The actor gone: nothing is redrawn.
            state = heldState;
            hands = Step(ref state, left, new PlaybackEvent(Kind.ActorGone));
            check(!hands.Calls.Contains("StopMod@StopAndRedraw()") && state.HeldRedraw == null,
                "rules: a held redraw is dropped when the actor is gone [read]");

            // Back from a face built over the body: the face's redraw is held now, the earlier one with it.
            state = heldState with { Print = "F", Actor = 201, Face = true };
            Step(ref state, shown, handOver);
            check(state.HeldRedraw == 201 && state.Print == null && !state.Face, "rules: a face handed over again holds the redraw for its actor [read]");
            state = preview;
            Step(ref state, shown with { Redrawn = false }, handOver);
            check(state.HeldRedraw == null, "rules: a hand-over with no redraw owed holds none [read]");

            // Live over the build: Live comes down back to the build, which plays on.
            state = over;
            hands = Step(ref state, overShown, handOver);
            check(hands.Calls.SequenceEqual(["ForgetMotion", "StopDisplay@StopLive()", "BackToBuilt", "Sought", .. handOvers]) &&
                  state == stopped with { HeldRedraw = 201 },
                "rules: a hand-over under Live over the build ends Live back to the build, which plays on [read]");
        }

        // Live toggled off on the clip's own file is a Stop; Live's stop of the playback leaves none for Stop's own (stops once).
        {
            var state = live;
            var hands = Step(ref state, own, stop);
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "DropRedraw"]) && hands.Orders[1].Catch == OrderCatch.LiveNote &&
                  hands.Orders[2].Catch == OrderCatch.LiveNote && state == stopped,
                "rules: Live toggled off on the clip's own file ends as Stop: Live's display and playback stop, and with no mod up nothing is removed, the redraw owed dropped [read]");
            state = over;
            hands = Step(ref state, overShown, stop);
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "StopMod@StopAndRedraw()"]) && state == stopped,
                "rules: stops once: Live's stop of the playback leaves none for Stop's own [trace redraw-paused-over-preview (7930 ms)]");
        }

        // The redraw is owed once: a second Stop, the mod still busy, removes it again without a redraw.
        {
            var state = over;
            var first = Step(ref state, overShown, stop);
            var second = Step(ref state, overShown with { Active = false, Display = false, ModBusy = true, Stopping = true, Redrawn = false }, stop);
            check(first.Calls.LastOrDefault() == "StopMod@StopAndRedraw()" && second.Calls.SequenceEqual([.. restStops, "StopMod@StopTemporaryMod()"]) &&
                  state == stopped with { BuildEpoch = 7, LooksEpoch = 6 },
                "rules: the redraw is owed once: a second Stop while the mod is still busy removes it again without a redraw [trace redraw-paused-over-preview]");
        }

        // Two removals: Live's looks come down first, with the redraw owed; the preview's mod again after, decided on the facts after the first.
        {
            var looks = live with { LiveLooks = true };
            var withLooks = own with { ModUp = true, Redrawn = true };
            var state = looks;
            var hands = Step(ref state, withLooks, stop);
            check(hands.Calls.SequenceEqual(["ForgetMotion", "ForgetLooks", "ClearFiles", "StopMod@StopAndRedraw()", .. liveStops[1..], .. restStops,
                      "StopMod@StopTemporaryMod()"]) && hands.Orders[^2] is { Act: PlaybackAct.ClearFiles, Asks: true } && state == stopped with { LooksEpoch = 6 },
                "rules: two removals: Live's looks come down with the redraw owed, then the preview's mod again without one [trace save-live-look]");
            var (_, first) = PlaybackRules.Step(looks, withLooks, stop, extra);
            var asked = first.IsDefaultOrEmpty ? default : first[^1];
            PlaybackEvent Answered() => new(Kind.Answered, Asked: asked, Answer: Answer.Ok);
            var (_, gone) = PlaybackRules.Step(stopped, withLooks with { ModUp = false, ModBusy = false }, Answered(), extra);
            var (_, busy) = PlaybackRules.Step(stopped, withLooks with { ModUp = false, ModBusy = true }, Answered(), extra);
            check(asked is { Act: PlaybackAct.ClearFiles, Asks: true, Actor: 201, Flag: true } && gone is [{ Act: PlaybackAct.DropRedraw }] &&
                  busy is [{ Act: PlaybackAct.RemoveMod, Actor: 201, Flag: true }],
                "rules: the second removal reads the mod as it is after the first: gone, nothing is removed; still busy, it is removed again [read]");
            state = live;
            hands = Step(ref state, own with { ModUp = true, Looks = true, LooksLive = true }, stop);
            check(hands.Calls.Take(4).SequenceEqual(["ForgetMotion", "ForgetLooks", "ClearFiles", "StopMod@StopTemporaryMod()"]),
                "rules: a look reload of Live still running ends with Live: its mod comes down [read]");
        }

        // Live toggled off over a built preview: back to that preview, as built.
        {
            var state = over with { DrawWaitUntil = 5000, LiveRedrawn = true };
            var hands = Step(ref state, overShown, new PlaybackEvent(Kind.EndLive, Flag: true));
            // Live still owed the play after a redraw from outside (LiveRedrawn): the preview owes it now, from the start.
            check(hands.Calls.SequenceEqual(["ForgetMotion", "StopDisplay@StopLive()", "BackToBuilt", "Sought"]) && state == preview with { Away = 0 },
                "rules: Live off over a preview goes back to it: the target stays and plays on as built [Task 2 live-off-over-preview; Q2/5.6]");
            state = over with { DrawWaitUntil = 5000 };
            Step(ref state, overShown, new PlaybackEvent(Kind.EndLive, Flag: true));
            check(state == preview, "rules: Live off over a preview that owes no play after a redraw leaves none to the preview [Task 2 live-off-over-preview]");
        }

        // A preview starting: Live ends with its playback, and the looks shown are forgotten.
        {
            var state = live;
            var hands = Step(ref state, own, new PlaybackEvent(Kind.EndLive));
            check(hands.Calls.SequenceEqual(liveStops) && hands.Orders[^1].Frame == -1 && state == live with { Print = null, LiveWanted = false, LiveStarted = false },
                "rules: a preview starting ends Live with its playback, and the target with it [trace preview-over-live]");
            state = preview;
            hands = Step(ref state, shown, new PlaybackEvent(Kind.EndLive));
            check(hands.Calls.Count == 0 && state == preview, "rules: with Live not on, its end does nothing [read]");
            state = preview with { ReloadHold = 12, LiveLooks = true };
            hands = Step(ref state, shown, new PlaybackEvent(Kind.PreviewPressed));
            check(hands.Calls.SequenceEqual(["Prepare", "SetFiles", "ForgetLooks", "Sought", "Build"]) &&
                  state == preview with { LooksEpoch = 5, BuildEpoch = 6, Job = true, JobEpoch = 6 },
                "rules: a preview starting forgets the looks shown, the hold and Live's looks with them, its job on the build's epoch [read; review F1]");
        }

        // Any other Live error (here the clip changed, through Live's gates): Live ends with its playback; over a preview the preview ends
        // too. The error is the text; a Live error without one leaves none (Live's rows).
        var frame = new PlaybackEvent(Kind.Live);
        var other = clip with { Key = ReadKey.Other };
        {
            const string changed = PlaybackRules.ClipChanged;
            var state = live with { LiveError = "Before." };
            var hands = Step(ref state, own with { Clip = other }, frame);
            check(hands.Calls.SequenceEqual(liveStops) && state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = changed },
                "rules: any other Live error ends Live with its playback, the error its text [ruling 0dc0b54c; Task 2 live-error]");
            state = over;
            hands = Step(ref state, overShown with { Clip = other }, frame);
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "StopMod@StopAndRedraw()"]) && state == stopped with { LiveError = changed },
                "rules: a Live error over a preview ends the preview too, its mod with the redraw it owes [ruling 0dc0b54c; Task 2 live-error]");
        }

        // The display ended itself (DisplayEndPlaysOn's two cases, moved from PartnerTimelineFixture), through Live's gates: its error, or the
        // general text when it has none.
        {
            const string why = PlaybackRules.LiveStopped;
            var state = live;
            var hands = Step(ref state, own with { Display = false, DisplayError = true }, frame);
            check(hands.Calls.SequenceEqual(["GiveReplayBack@StopLive()", "ForgetMotion", "StopDisplay@StopLive()", "Sought"]) &&
                  state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = why },
                "rules: live on the clip's own file: the display ending itself leaves the clip playing, the error set [ruling 947; DisplayEndPlaysOn, moved]");
            state = over;
            hands = Step(ref state, shown with { DisplayError = true }, frame);
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "StopMod@StopAndRedraw()"]) && state == stopped with { LiveError = why },
                "rules: live over a preview: the display ending itself ends the preview too, so its temporary mod goes, with its redraw " +
                "[ruling 947; trace display-ends-over-preview; DisplayEndPlaysOn, moved]");
            state = live;
            var hands2 = new FakeHands(own with { Display = false, DisplayError = true }, extra with { DisplayError = "A bone the layers move is missing." });
            PlaybackRunner.Run(ref state, hands2, frame, rows);
            check(state.LiveError == "A bone the layers move is missing.", "rules: the display ending itself with its own error ends Live on that error [read]");
        }

        // Cell 23 (a): the display shows an error with no newer build running, such as a layer keying a bone the decoded motion's skeleton
        // lacks (it keeps its session): Live ends as on every other Live error, with the display's own text, so the other actors' Live ends
        // too (LiveScene reads LiveError). A newer build running may clear it: Live waits.
        {
            const string missing = "This animation's skeleton doesn't have bone Stand In (j_stand_in).";
            var failed = extra with { DisplayError = missing };
            var state = live;
            var hands = new FakeHands(own with { DisplayError = true }, failed);
            PlaybackRunner.Run(ref state, hands, frame, rows);
            check(hands.Calls.SequenceEqual(["GiveReplayBack@StopLive()", "ForgetMotion", "StopDisplay@StopLive()", "Sought"]) &&
                  state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = missing },
                "rules: live on the clip's own file: the display's error with no newer build ends Live, its display stopped, the clip playing on, the error the display's [cell 23]");
            state = over;
            hands = new FakeHands(overShown with { DisplayError = true }, failed);
            PlaybackRunner.Run(ref state, hands, frame, rows);
            check(hands.Calls.SequenceEqual([.. liveStops, .. restStops, "StopMod@StopAndRedraw()"]) && state == stopped with { LiveError = missing },
                "rules: live over a preview: the display's error with no newer build ends the preview too, its mod with the redraw it owes [cell 23]");
            state = live;
            hands = new FakeHands(own with { DisplayError = true, DisplayBuilding = true }, failed);
            PlaybackRunner.Run(ref state, hands, frame, rows);
            check(state == live && !hands.Calls.Contains("StopDisplay@StopLive()"),
                "rules: the display's error while a newer build runs leaves Live on: that build may clear it [cell 23]");
            state = live;
            hands = new FakeHands(own, extra);
            PlaybackRunner.Run(ref state, hands, frame, rows);
            check(state == live && !hands.Calls.Contains("StopDisplay@StopLive()"), "rules: a lone Live with no display error plays on [cell 23]");
        }

        // Cell 23 (b): the Physics window's walk or run on the workspace's playback or actor (OutsidePlay) ends the preview and Live first, as
        // the loader's play does (Stop.Keep): what plays is kept. With nothing of the Timeline's up, nothing happens and no line is stored.
        {
            var outside = new PlaybackEvent(Kind.OutsidePlay);
            FakeHands? Outside(ref PlaybackState state, PlaybackFacts facts)
            {
                var hands = new FakeHands(facts, extra);
                try { PlaybackRunner.Run(ref state, hands, outside, rows); }
                catch (ArgumentOutOfRangeException) { return null; }
                return hands;
            }
            var state = preview;
            var hands = Outside(ref state, shown);
            check(hands != null && hands.Calls.SequenceEqual(previewStops.Select(call => call == "StopPlayback@Stop()" ? "GiveReplayBack@Stop()" : call)) &&
                  state == stopped,
                "rules: the Physics window's walk ends the preview as the loader's play does: no stop of the playback, its replay given back, the mod with its redraw [cell 23]");
            state = live;
            hands = Outside(ref state, own);
            check(hands != null && hands.Calls.SequenceEqual([.. liveStops, .. restStops, "DropRedraw"]) && state == stopped,
                "rules: the walk under Live on the clip's own file ends Live as Stop.Keep does [cell 23]");
            state = over;
            hands = Outside(ref state, overShown);
            check(hands != null && hands.Calls.Contains("StopDisplay@StopLive()") && hands.Calls[^1] == "StopMod@StopAndRedraw()" && state == stopped,
                "rules: the walk under Live over a preview ends both, the mod with its redraw [cell 23]");
            var idle = default(PlaybackState) with { Timeline = 3182, BuildEpoch = 5, LooksEpoch = 4 };
            state = idle;
            hands = Outside(ref state, shown with { ModUp = false, Redrawn = false, Built = false });
            check(hands != null && hands.Calls.Count == 0 && state == idle, "rules: the walk with nothing of the Timeline's up ends nothing [cell 23]");
        }

        // Live refused under way, through Live's gates: the game plays another file under Live on the clip's own file; any other refusal is
        // a Live error.
        {
            const string why = PlaybackRules.FileChanged;
            var state = live;
            var hands = Step(ref state, own with { Clip = clip with { FileChanged = true } }, frame);
            check(hands.Calls.SequenceEqual(["GiveReplayBack@StopLive()", "ForgetMotion", "StopDisplay@StopLive()", "Sought"]) &&
                  state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = why },
                "rules: the file changing under Live ends Live, the clip playing on with the file the game plays, the error set [rulings 817, Q7; trace mod-off-partner-live]");
            const string away = "Enter GPose to use the playback.";
            state = over;
            var refused = new FakeHands(overShown with { Available = false, Clip = clip with { FileChanged = true } }, extra with { Unavailable = away });
            PlaybackRunner.Run(ref state, refused, frame, rows);
            check(refused.Calls.SequenceEqual([.. liveStops, .. restStops, "StopMod@StopAndRedraw()"]) && state == stopped with { LiveError = away },
                "rules: Live refused over a preview is a Live error there, whatever file the game plays: the preview ends too [read]");
            state = live;
            refused = new FakeHands(own with { Available = false }, extra with { Unavailable = away });
            PlaybackRunner.Run(ref state, refused, frame, rows);
            check(refused.Calls.SequenceEqual(liveStops) && state.LiveError == away,
                "rules: Live refused for any other reason is a Live error: Live ends with its playback [ruling 0dc0b54c]");
        }

        // The service ended the preview itself (GPose left, Penumbra restarted): the target and the looks go, no call; else Poll ends nothing.
        {
            var poll = new PlaybackEvent(Kind.Poll);
            var state = preview with { ReloadHold = 12, LiveLooks = true };
            var hands = Step(ref state, left, poll);
            check(hands.Calls.SequenceEqual(["DropDocument", "Sought", "ForgetLooks"]) && hands.Orders[1].Frame == -1 && state == preview with { Print = null, LooksEpoch = 5 },
                "rules: the service ended the preview itself: the target and the looks go, the actor stays, no call [trace gpose-left; cell 22]");
            foreach (var (start, facts, what) in new[]
                     {
                         (preview, left with { ModBusy = true }, "its mod still busy"), (preview with { Job = true }, left with { Building = true }, "a build running"),
                         (over, left, "Live on"), (preview with { Print = null }, left, "nothing shown"), (preview, shown, "its mod up"),
                     })
            {
                state = start;
                hands = Step(ref state, facts, poll);
                check(hands.Calls.Count == 0 && state == start, $"rules: Poll ends nothing with {what} [read]");
            }
            PlaybackRules.Step(preview, shown, poll, extra);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                PlaybackRules.Step(preview, shown, poll, extra);
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && PlaybackRules.Step(preview, shown, poll, extra) == (preview, ImmutableArray<PlaybackOrder>.Empty),
                "rules: a Poll that ends nothing orders nothing, keeps the state and allocates nothing [read]");
        }

        // The mod alone, from the workspace: the files let go; the mod removed while up or busy, redrawing only the actor it names.
        {
            var off = new PlaybackEvent(Kind.ModOff);
            var state = preview;
            var hands = Step(ref state, shown, off);
            check(hands.Calls.SequenceEqual(["ClearFiles", "StopMod@StopTemporaryMod()"]) && hands.Orders[1] is { Actor: null, Flag: false } && state == preview,
                "rules: the mod alone comes down without a redraw, the redraw owed left for the stop [read]");
            hands = Step(ref state, shown, off with { Actor = 203 });
            check(hands.Calls.SequenceEqual(["ClearFiles", "StopMod@StopAndRedraw()"]) && hands.Orders[1].Actor == 203, "rules: the mod alone comes down and redraws the actor it names [read]");
            hands = Step(ref state, shown with { ModUp = false, ModBusy = true }, off);
            check(hands.Calls.SequenceEqual(["ClearFiles", "StopMod@StopTemporaryMod()"]), "rules: a mod still busy is removed again [read]");
            hands = Step(ref state, shown with { ModUp = false }, off);
            check(hands.Calls.SequenceEqual(["ClearFiles"]) && state == preview, "rules: nothing up: only the files are let go [read]");
        }

        // A save's second call: the playback stopped, uncaught, the state untouched.
        {
            var state = preview;
            var hands = Step(ref state, shown, new PlaybackEvent(Kind.SaveStop));
            check(hands.Calls.SequenceEqual(["StopPlayback@StopClip()"]) && hands.Orders[0].Catch == OrderCatch.None && state == preview,
                "rules: a save's second call stops the playback and changes no state [trace save-live-look]");
            var throwing = new FakeHands(shown, extra);
            throwing.Answers.Enqueue((Answer.Threw, "The playback is disposed."));
            var reached = false;
            try { PlaybackRunner.Run(ref state, throwing, new PlaybackEvent(Kind.SaveStop), rows); }
            catch (InvalidOperationException e) when (e.Message == "The playback is disposed.") { reached = true; }
            check(reached && state == preview, "rules: a save's stop that throws reaches the caller, the state as it was [read]");
        }

        // Each catch: Stop's own stop sets the preview error and the rest goes on; Live's display stop sets the Live error and skips Live's
        // stop of the playback. Stop doesn't make its own then either: the rule counted the playback stopped (the accepted difference after a throw).
        {
            var state = preview;
            var hands = Step(ref state, shown, stop, (Answer.Ok, null), (Answer.Ok, null), (Answer.Threw, "The playback is disposed."));
            check(hands.Calls.SequenceEqual(previewStops) && state == stopped with { PreviewError = "The playback is disposed." },
                "rules: a throw of Stop's own stop sets the preview error, and the rest still comes down [read]");
            state = live;
            hands = Step(ref state, own, stop, (Answer.Ok, null), (Answer.Threw, "The display is disposed."));
            check(hands.Calls.SequenceEqual(["ForgetMotion", "StopDisplay@StopLive()", "Sought", .. restStops, "DropRedraw"]) &&
                  state == stopped with { LiveError = "The display is disposed." },
                "rules: a throw of Live's display stop sets the Live error and skips Live's stop of the playback, and Stop makes none of its own [read]");
        }
    }

    /// <summary>
    /// Live's rows, one case per line of the plan's row table, through the runner and the rules' own Step; each check's text ends with
    /// its source in brackets. Live plays the clip's own binding B on actor 201, or runs over the built preview A there.
    /// </summary>
    private static void Live(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null);
        // Live shows on the clip's own file, playing, its display up; a built preview plays with its mod up, its files and document there.
        var shows = new PlaybackFacts(true, 201, true, true, true, true, false, 3184, true, false, false, false, true, false, false, false, false,
            false, false, false, false, false, false, null, clip);
        var built = shows with { ModUp = true, Redrawn = true, Built = true, Display = false };
        var extra = new PlaybackExtra(1000, "B", 201, false, false, false, false, 60, 45, null, "No skeleton fits this animation.", "The face's file is gone.",
            "A bone the layers move is missing.");
        var live = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true };
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true };
        var over = preview with { LiveWanted = true, LiveStarted = true, LivePreview = new LiveOver("A", 3182, 201, 60) };
        string[] liveStops = ["ForgetMotion", "StopDisplay@StopLive()", "StopPlayback@StopLive()", "Sought"];
        // The clip plays on without its target: its replay goes back to the playback first (Q2/5.6).
        string[] playsOn = ["GiveReplayBack@StopLive()", "ForgetMotion", "StopDisplay@StopLive()", "Sought"];
        string[] comesOn = ["ForgetStale", "ReadAgain", "EnsureRead"];
        ClipFacts With(Func<ClipFacts, ClipFacts> change) => change(clip);

        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null, params (Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, given ?? extra);
            foreach (var answer in answers)
                hands.Answers.Enqueue(answer);
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        var frame = new PlaybackEvent(Kind.Live);
        var on = new PlaybackEvent(Kind.LiveOn);
        var toggle = new PlaybackEvent(Kind.LiveToggled);

        // Live on over a built preview: the preview kept, its changed length taken, the motion read again; nothing stops.
        {
            var state = preview with { LiveError = "Before.", DrawWaitUntil = 5000, LiveRedrawn = true };
            var hands = Step(ref state, built, on);
            check(hands.Calls.SequenceEqual(comesOn) && state == preview with { LiveWanted = true, LivePreview = new LiveOver("A", 3182, 201, 60) },
                "rules: Live on over a built preview keeps it and its playback, runs over it at its changed length, and asks for the motion [trace redraw-paused-over-preview (StartLive)]");
            state = preview with { Job = true };
            hands = Step(ref state, built, on);
            check(hands.Calls.Contains("StopPlayback@Stop()") && state is { LiveWanted: true, LivePreview: null, Print: null },
                "rules: a preview still being built is none to run over: Live on ends it first [read]");
        }

        // Live on with no preview: the End door first, then Live's fields; a face keeps playing.
        {
            var state = preview;
            var hands = Step(ref state, shows, on);
            check(hands.Calls.SequenceEqual(["ForgetBuilt", "ForgetLooks", "StopPlayback@Stop()", "ForgetDocument", "Sought", "ClearMember", "ClearFiles",
                      "DropRedraw", .. comesOn]) &&
                  state == default(PlaybackState) with { Timeline = 3182, Loop = true, LiveWanted = true, BuildEpoch = 1, LooksEpoch = 1 },
                "rules: Live on with no built preview ends what plays through the End door, then comes on [trace live-after-stop]");
            state = preview;
            hands = Step(ref state, shows, on, extra with { FaceClip = true });
            check(!hands.Calls.Contains("StopPlayback@Stop()") && hands.Calls.TakeLast(3).SequenceEqual(comesOn) && state.LiveWanted,
                "rules: Live on for a face keeps it playing until Live plays it again [read]");
            state = live with { LiveError = "Before." };
            var throwing = new FakeHands(shows, extra);
            throwing.Answers.Enqueue((Answer.Ok, null));
            throwing.Answers.Enqueue((Answer.Threw, "The display is disposed."));
            PlaybackRunner.Run(ref state, throwing, on, rows);
            check(throwing.Calls.TakeLast(3).SequenceEqual(comesOn) && state is { LiveWanted: true, LiveError: null },
                "rules: Live's fields are written after the End door's calls: a throw there leaves no error once Live is on [read]");
            state = live with { LiveLooks = true };
            hands = Step(ref state, shows with { ModUp = true, Redrawn = true }, on);
            var mod = hands.Calls.IndexOf("StopMod@StopTemporaryMod()");
            check(mod > 0 && hands.Calls.Skip(mod + 1).SequenceEqual(comesOn) && hands.Orders[mod - 1] is { Act: PlaybackAct.ClearFiles, Asks: true } &&
                  state is { LiveWanted: true, LiveStarted: false, LiveLooks: false },
                "rules: Live on while on, its looks up, comes on once the mod was read again after their removal [read]");
        }

        // Live waits for the match, and while a save or read is busy: nothing ordered, the state kept.
        foreach (var (start, where) in new[] { (live, "on the clip's own file"), (over, "over a built preview") })
        {
            var state = start;
            var hands = Step(ref state, shows with { Clip = With(c => c with { Match = ClipMatch.Searching, Key = ReadKey.None }) }, frame);
            check(hands.Calls.Count == 0 && state == start,
                $"rules: Live {where} waits while the skeleton is searched for, also before its first read [traces (a Searching line under Live in redraw-paused-over-preview)]");
            state = start;
            hands = Step(ref state, shows with { Available = false, Clip = With(c => c with { Busy = true }) }, frame);
            check(hands.Calls.Count == 0 && state == start, $"rules: Live {where} waits while a save or read is busy, before any refusal [read]");
        }

        // Each refusal, as the query gives it, in its order, with its text.
        {
            (LiveRefusal, string?) Block(PlaybackState state, PlaybackFacts facts, PlaybackExtra? given = null) => PlaybackRules.LiveBlock(state, facts, given ?? extra);
            var every = shows with { Available = false, Clip = With(c => c with { Standalone = true, Busy = true, Match = ClipMatch.Other, FileChanged = true }) };
            check(Block(live, shows) == (LiveRefusal.None, null) && Block(preview, shows) == (LiveRefusal.None, null) &&
                  Block(live, every, extra with { NoDisplay = true }) == (LiveRefusal.NoDisplay, PlaybackRules.LiveUnavailable) &&
                  Block(live, every, extra with { Unavailable = "Enter GPose." }) == (LiveRefusal.Standalone, "The face's file is gone.") &&
                  Block(live, every with { Clip = every.Clip! with { Standalone = false } }, extra with { Unavailable = "Enter GPose." }) == (LiveRefusal.Unavailable, "Enter GPose.") &&
                  Block(live, every with { Available = true, Clip = every.Clip! with { Standalone = false } }) == (LiveRefusal.Busy, PlaybackRules.SaveRunning) &&
                  Block(live, shows with { Clip = With(c => c with { Match = ClipMatch.Other, FileChanged = true }) }) == (LiveRefusal.NoSkeleton, "No skeleton fits this animation.") &&
                  Block(live, shows with { Clip = With(c => c with { FileChanged = true }) }) == (LiveRefusal.FileChanged, PlaybackRules.FileChanged),
                "rules: Live is refused for no display, a face on its own, playback unavailable, a save, no skeleton, the file changed, in that order, each with its text [read]");
            check(Block(live, shows with { Clip = With(c => c with { Standalone = true }) }, extra with { FaceProblem = null }) == (LiveRefusal.Standalone, PlaybackRules.FaceUneditable) &&
                  Block(live, shows with { Clip = With(c => c with { Match = ClipMatch.Searching }) }, extra with { Skeleton = null }) == (LiveRefusal.NoSkeleton, PlaybackRules.SkeletonUnknown),
                "rules: a face on its own without a problem named, and a skeleton without a reason, take the general texts [read]");
            var changed = With(c => c with { FileChanged = true });
            check(Block(over, built with { Clip = changed }) == (LiveRefusal.None, null) && Block(preview, built with { Clip = changed }) == (LiveRefusal.None, null) &&
                  Block(preview, shows with { Clip = changed }) == (LiveRefusal.FileChanged, PlaybackRules.FileChanged) &&
                  // A preview being built comes before the file changed (ruling 2026-11-28): the build may give Live a preview to run over.
                  Block(preview with { Job = true }, built with { Clip = changed }) == (LiveRefusal.Building, PlaybackRules.PreviewBuilding),
                "rules: the file changed refuses only Live on the clip's own file: under Live over a preview, or off with a built preview to run over, it doesn't [rulings 817, Q7]");
            check(PlaybackRules.BuiltOver(preview, built, extra) == new LiveOver("A", 3182, 201, 60) && PlaybackRules.BuiltOver(preview, built, extra with { BuiltFrames = null }) == new LiveOver("A", 3182, 201, null) &&
                  PlaybackRules.BuiltOver(over, built, extra) == null && PlaybackRules.BuiltOver(preview with { Job = true }, built, extra) == null &&
                  PlaybackRules.BuiltOver(preview, built with { ModUp = false }, extra) == null && PlaybackRules.BuiltOver(preview, built with { Built = false }, extra) == null &&
                  PlaybackRules.BuiltOver(preview with { Print = null }, built, extra) == null && PlaybackRules.BuiltOver(preview with { Actor = null }, built, extra) == null,
                "rules: the built preview Live runs over: Live off, no build running, its mod up, its files and document there, a target with its actor [read]");
        }

        // Each refusal under way: the file changed on the clip's own file ends Live and plays on; any other is the Live error.
        {
            var state = live;
            var hands = Step(ref state, shows with { Clip = With(c => c with { FileChanged = true }) }, frame);
            check(hands.Calls.SequenceEqual(playsOn) && state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = PlaybackRules.FileChanged },
                "rules: the file changed under Live on the clip's own file ends Live, the clip playing on, the error its text [rulings 817, Q7; trace mod-off-partner-live]");
            state = live;
            hands = Step(ref state, shows with { Available = false }, frame, extra with { Unavailable = "Enter GPose." });
            check(hands.Calls.SequenceEqual(liveStops) && state.LiveError == "Enter GPose." && !state.LiveWanted,
                "rules: any other refusal under way is a Live error: Live ends with its playback [ruling 0dc0b54c]");
            state = live;
            hands = Step(ref state, shows with { Available = false, Clip = With(c => c with { FileChanged = true }) }, frame, extra with { Unavailable = "Enter GPose." });
            check(hands.Calls.SequenceEqual(playsOn) && state.LiveError == "Enter GPose.",
                "rules: a refusal for another reason while the file changed on the clip's own file plays on too, with that reason's text [read]");
            state = live;
            hands = Step(ref state, shows with { Clip = With(c => c with { Match = ClipMatch.Other }) }, frame);
            check(hands.Calls.SequenceEqual(liveStops) && state.LiveError == "No skeleton fits this animation.", "rules: no skeleton under way ends Live on the skeleton's reason [read]");
            state = over;
            hands = Step(ref state, built with { Display = true, Clip = With(c => c with { FileChanged = true }) }, frame);
            check(hands.Calls.SequenceEqual(["ShowLayers"]) && state == over, "rules: over a built preview the file changed refuses nothing: the game plays the build [read]");
            state = over;
            hands = Step(ref state, built with { Display = true, Available = false, Clip = With(c => c with { FileChanged = true }) }, frame,
                extra with { Unavailable = "Enter GPose." });
            check(hands.Calls.Contains("StopMod@StopAndRedraw()") && state is { LiveWanted: false, Print: null, LiveError: "Enter GPose." },
                "rules: a refusal over a built preview ends the preview too, whatever file the game plays [ruling 0dc0b54c]");
            state = preview;
            hands = Step(ref state, shows, toggle, extra with { NoDisplay = true });
            check(hands.Calls.Count == 0 && state == preview, "rules: Live refused when toggled on does nothing [read]");
        }

        // The first read doesn't end the frame: the gates after it read the facts after the read was asked for.
        {
            var state = live with { LiveStarted = false };
            var hands = Step(ref state, shows with { Clip = With(c => c with { Key = ReadKey.None, Decoded = false }) }, frame);
            check(hands.Calls.SequenceEqual(["EnsureRead"]) && hands.Orders[0] is { Asks: true, Flag: false } && state == live with { LiveStarted = false },
                "rules: with nothing decoded yet Live asks for the read, then waits for it [read]");
            state = live with { LiveStarted = false };
            hands = Step(ref state, shows with { Available = false, Clip = With(c => c with { Key = ReadKey.None, Decoded = false }) }, frame, extra with { Unavailable = "Enter GPose." });
            check(hands.Calls.SequenceEqual(["EnsureRead", .. liveStops]) && state.LiveError == "Enter GPose.",
                "rules: a refusal after the read was asked for still ends Live that frame [read]");
        }

        // Only the motion changed: read again, no error; the clip changed: the error.
        {
            var state = live;
            var hands = Step(ref state, shows with { Clip = With(c => c with { Key = ReadKey.MotionOnly }) }, frame);
            check(hands.Calls.SequenceEqual(["EnsureRead"]) && hands.Orders[0] is { Asks: true, Flag: true } && state == live,
                "rules: only the motion changed: Live reads it again, no error, and waits for it [read]");
            state = live;
            hands = Step(ref state, shows with { Clip = With(c => c with { Key = ReadKey.Other }) }, frame);
            check(hands.Calls.SequenceEqual(liveStops) && state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = PlaybackRules.ClipChanged },
                "rules: the clip changed under Live: Live ends with its playback, the error said [read]");
        }

        // Another motion decoded: the display starts again on it, the clip playing on; the target differs, the error.
        {
            var fresh = shows with { Clip = With(c => c with { NewMotion = true }) };
            var state = live;
            var hands = Step(ref state, fresh, frame);
            check(hands.Calls.SequenceEqual(["StartDisplay@StartDisplay(201 B)"]) && hands.Orders[0] is { Asks: true, Flag: true, Catch: OrderCatch.Answer } && state == live,
                "rules: another motion decoded starts the display again on the target, the clip playing on, no start counted [traces live-error.you (580 ms), display-ends-over-preview (298 ms)]");
            state = over;
            hands = Step(ref state, built with { Display = true, Clip = fresh.Clip }, frame);
            check(hands.Calls.SequenceEqual(["StartDisplay@StartDisplay(201 A)"]) && state == over,
                "rules: over a built preview the display starts again on the build [trace display-ends-over-preview (298 ms)]");
            foreach (var (start, what) in new[] { (live with { Print = "C" }, "another binding"), (live with { Actor = null }, "no actor") })
            {
                state = start;
                hands = Step(ref state, fresh, frame);
                check(hands.Calls.Take(1).SequenceEqual(["ForgetMotion"]) && state is { LiveWanted: false, LiveError: PlaybackRules.ClipChanged },
                    $"rules: another motion decoded with {what} as the target is the clip changed [read]");
            }
            state = live;
            hands = Step(ref state, fresh, frame, answers: (Answer.No, "The display could not start."));
            check(hands.Calls.SequenceEqual(["StartDisplay@StartDisplay(201 B)", .. liveStops]) && state.LiveError == "The display could not start.",
                "rules: a display that doesn't start again ends Live on its text [read]");
            state = live;
            hands = Step(ref state, fresh, frame, answers: (Answer.No, null));
            check(state is { LiveWanted: false, LiveError: null }, "rules: a Live error without a text leaves none [read]");
        }

        // A frame of Live: the layers shown, one cached order, nothing else, and nothing allocated.
        {
            var state = live;
            var hands = Step(ref state, shows, frame);
            var (_, first) = PlaybackRules.Step(live, shows, frame, extra);
            var (again, second) = PlaybackRules.Step(live, shows, frame, extra);
            check(hands.Calls.SequenceEqual(["ShowLayers"]) && hands.Orders[0] is { Catch: OrderCatch.Answer, Asks: false } && state == live && again == live && first == second,
                "rules: a frame of Live shows the layers and nothing else, through one list kept for it [Quiet on every Live recording]");
            var still = new StillHands(shows, extra);
            var looping = live;
            PlaybackRunner.Run(ref looping, still, frame);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                PlaybackRules.Step(live, shows, frame, extra);
                PlaybackRunner.Run(ref looping, still, frame);
            }
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && still.Carried == 1001 && looping == live,
                "rules: a frame of Live allocates nothing in the rules or the runner [read]");
            state = live;
            hands = Step(ref state, shows, frame, answers: (Answer.Threw, "The display is disposed."));
            check(hands.Calls.SequenceEqual(["ShowLayers", .. liveStops]) && state.LiveError == "The display is disposed.",
                "rules: layers that throw end Live on the message [read]");
        }

        // The read failed under Live: Live ends with the read's text; off, nothing.
        {
            var failed = frame with { Flag = true, Text = "The file is gone." };
            var state = live;
            var hands = Step(ref state, shows, failed);
            check(hands.Calls.SequenceEqual(liveStops) && state == live with { Print = null, LiveWanted = false, LiveStarted = false, LiveError = PlaybackRules.ReadFailed + "The file is gone." },
                "rules: a read that failed under Live ends it with the read's text [read]");
            state = preview;
            hands = Step(ref state, shows, failed);
            check(hands.Calls.Count == 0 && state == preview, "rules: a read that failed with Live off does nothing [read]");
            state = live;
            hands = Step(ref state, shows, frame, extra with { NoDisplay = true });
            check(hands.Calls.Count == 0 && state == live, "rules: with no Live display Live does nothing [read]");
        }

        // A face opened on its own with no built preview builds first, Live over it; with one, Live comes on over it.
        {
            var state = default(PlaybackState) with { Timeline = 3182 };
            var hands = Step(ref state, shows, toggle, extra with { Carried = true, FaceClip = true });
            check(hands.Calls.SequenceEqual(["Prepare", "SetFiles", "ForgetLooks", "Sought", "Build"]) && hands.Orders[0] is { Act: PlaybackAct.Prepare, Flag: true } &&
                  state == default(PlaybackState) with { Timeline = 3182, Actor = 201, Job = true, LiveAfterPreview = true, BuildEpoch = 1, LooksEpoch = 1, JobEpoch = 1 },
                "rules: a face opened on its own with no built preview starts the preview, Live over it once it plays [read]");
            state = preview;
            hands = Step(ref state, built, toggle, extra with { Carried = true, FaceClip = true });
            check(hands.Calls.SequenceEqual(comesOn) && state.LivePreview != null, "rules: a face opened on its own over its built preview turns Live on over it [read]");
        }

        // Toggled off: over a preview back to it; on the clip's own file everything ends.
        {
            var state = over;
            var hands = Step(ref state, built with { Display = true }, toggle);
            check(hands.Calls.SequenceEqual(["ForgetMotion", "StopDisplay@StopLive()", "BackToBuilt", "Sought"]) && state == preview,
                "rules: Live toggled off over a preview goes back to it, playing on [Task 2 live-off-over-preview]");
            state = live;
            hands = Step(ref state, shows, toggle);
            check(hands.Calls.Take(4).SequenceEqual(liveStops) && state is { LiveWanted: false, Print: null, Actor: null },
                "rules: Live toggled off on the clip's own file ends everything [trace live-error.partner1]");
        }

        // Live comes back over a new build once the job ended; no built preview: the mark cleared, nothing more.
        {
            var relive = new PlaybackEvent(Kind.Relive);
            var state = preview with { LiveAfterPreview = true };
            var hands = Step(ref state, built, relive);
            check(hands.Calls.SequenceEqual(comesOn) && state == preview with { LiveWanted = true, LivePreview = new LiveOver("A", 3182, 201, 60) },
                "rules: Live comes back over the new build once it plays [cell 1; Task 2 preview-over-live]");
            state = preview with { LiveAfterPreview = true, Job = true };
            hands = Step(ref state, built, relive);
            check(hands.Calls.Count == 0 && state == preview with { LiveAfterPreview = true, Job = true }, "rules: while the build runs Live waits to come back [cell 1]");
            state = preview with { LiveAfterPreview = true };
            hands = Step(ref state, shows, relive);
            check(hands.Calls.Count == 0 && state == preview, "rules: with no built preview to come back over the mark is cleared and nothing more [cell 1]");
            var (_, none) = PlaybackRules.Step(preview, built, relive, extra);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                PlaybackRules.Step(preview, built, relive, extra);
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && none.IsEmpty, "rules: a frame with nothing to come back orders nothing and allocates nothing [read]");
        }
    }

    /// <summary>
    /// The build's lifecycle, one case per line of the plan's row table, through the runner and the rules' own Step; each check's text
    /// ends with its source in brackets. The GPose actor is 201, the open clip's own binding B; Live plays B there, a shown preview A.
    /// </summary>
    private static void Build(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        // Nothing plays, nothing runs: a preview can start.
        var idle = new PlaybackFacts(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        var building = idle with { Building = true };
        var links = idle with { Links = true };
        // Live plays the clip's own file, its display up.
        var shows = idle with { Active = true, Timeline = 3182, Control = true, AtEnd = false, Display = true };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, 45, null, null, null);
        var start = default(PlaybackState) with { Timeline = 3182, Loop = true, BuildEpoch = 5, LooksEpoch = 4 };
        var live = start with { Print = "B", Actor = 201, LiveWanted = true, LiveStarted = true };
        var shown = start with { Print = "A", Actor = 201 };
        var pressed = new PlaybackEvent(Kind.PreviewPressed);
        var queued = new PlaybackEvent(Kind.PreviewQueued);
        var poll = new PlaybackEvent(Kind.Poll);
        string[] starts = ["Prepare", "SetFiles", "ForgetLooks", "Sought", "Build"];
        string[] liveEnds = ["ForgetMotion", "StopDisplay@StopLive()", "StopPlayback@StopLive()", "Sought"];

        // The state in a box, so the hands' StartWaiting runs the preview's press on the same state, as the shell's StartPreview does.
        FakeHands Step(Box box, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null, params (PlaybackAct, Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, given ?? extra);
            foreach (var (act, answer, text) in answers)
                hands.Given[act] = (answer, text);
            hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, rows);
            PlaybackRunner.Run(ref box.State, hands, happened, rows);
            return hands;
        }

        // A preview starts: Live ended first, then the files held, the looks forgotten, the frame last sought and the build on the next epoch.
        {
            var box = new Box { State = live with { PreviewError = "Before.", ReloadHold = 12, Waiting = true } };
            var hands = Step(box, shows, pressed);
            check(hands.Calls.SequenceEqual(["Prepare", .. liveEnds, .. starts[1..]]) && hands.Orders[0] is { Act: PlaybackAct.Prepare, Actor: 201, Asks: true } &&
                  hands.Orders[^2].Frame == -1 && hands.Orders[^1] is { Act: PlaybackAct.Build, Frame: 6 } &&
                  box.State == start with { Actor = 201, Job = true, LiveAfterPreview = true, BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 6 },
                "rules: a preview starts: Live ended first, the files held, the looks forgotten, the job, the epoch one higher, the build on it [trace preview-start-stop]");
            box.State = start;
            hands = Step(box, idle, queued);
            check(hands.Calls.SequenceEqual(starts) && box.State == start with { Actor = 201, Job = true, BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 6 },
                "rules: Preview pressed with nothing in the way starts the preview at once [every QueuePreview line]");
        }

        // A face's preview over a body handed over under it (HeldRedraw), started with Live on (Moves ticked, user report 2026-12-01): Live
        // ends but the playback stays, as with Live off, so the body comes back under the face after the build's redraw.
        {
            var face = live with { Face = true, HeldRedraw = 201 };
            var box = new Box { State = face };
            var hands = Step(box, shows, queued);
            var withLive = box.State;
            check(hands.Calls.SequenceEqual(["Prepare", "ForgetMotion", "StopDisplay@StopLive()", "Sought", .. starts[1..]]) &&
                  withLive.HeldRedraw == 201 && withLive.Job,
                "rules: a face's preview under Live over a handed-over body ends Live but keeps the playback holding the body [game 2026-12-01]");
            box.State = face with { LiveWanted = false, LiveStarted = false };
            hands = Step(box, shows with { Display = false }, queued);
            check(!hands.Calls.Contains("StopPlayback@StopLive()") && box.State with { LiveAfterPreview = true, Print = null } == withLive,
                "rules: that preview leaves the state a face's preview with Live off leaves, Live's return apart [read]");
        }

        // Preview pressed with Live on: Live comes back over the new build once it plays; a face opened on its own asks for it too.
        {
            var box = new Box { State = live };
            Step(box, shows, pressed);
            var on = box.State.LiveAfterPreview;
            box.State = start;
            Step(box, idle, pressed with { Flag = true });
            var face = box.State.LiveAfterPreview;
            box.State = start;
            Step(box, idle, pressed);
            check(on && face && !box.State.LiveAfterPreview, "rules: Preview pressed with Live on marks Live's return; a face's preview too; else none [cell 1; Task 2 preview-over-live]");
        }

        // A preview waits for a link track, and for another actor's build: waiting, no build; its arguments kept by the shell.
        {
            var box = new Box { State = start };
            var hands = Step(box, links, pressed with { Flag = true });
            check(hands.Calls.SequenceEqual(["Wait"]) && hands.Orders[0].Flag && box.State == start with { Waiting = true },
                "rules: a preview pressed while a link track builds waits for it, its arguments kept [read; Task 2 preview-waits]");
            box.State = start;
            hands = Step(box, links, queued);
            check(hands.Calls.SequenceEqual(["Wait"]) && !hands.Orders[0].Flag && box.State == start with { Waiting = true },
                "rules: Preview pressed for every actor while a link track builds waits for it too [read; Task 2 preview-waits]");
            box.State = start;
            hands = Step(box, building, queued);
            check(hands.Calls.SequenceEqual(["Wait"]) && box.State == start with { Waiting = true },
                "rules: Preview pressed for every actor while another actor's build runs waits for it [read; Task 2 preview-waits]");
            box.State = start;
            hands = Step(box, building with { Clip = clip with { PastEnd = true } }, queued);
            check(hands.Calls.Count == 0 && box.State == start with { PreviewError = PlaybackRules.PastEnd },
                "rules: another actor's build running, Preview pressed for every actor past this clip's end says so at once, no wait (it waits only for a running edit) [Task 10]");
            foreach (var (facts, what) in new[] { (building with { Clip = clip with { Busy = true } }, "a save"), (building with { Available = false }, "no playback") })
            {
                box.State = start;
                hands = Step(box, facts, queued, extra with { Unavailable = "Enter GPose." });
                check(hands.Calls.Count == 0 && box.State == start with { PreviewError = box.State.PreviewError } && box.State.PreviewError != null,
                    $"rules: another actor's build running with {what} in the way, Preview pressed for every actor doesn't wait: the block's text [read]");
            }
            // A wait already there is replaced by the press (ruling B: Waits).
            box.State = start with { Job = true };
            hands = Step(box, building, queued);
            check(hands.Calls.Count == 0 && box.State == start with { Job = true }, "rules: Preview pressed for every actor with a build already there does nothing [read; Task 10]");
        }

        // The wait is over: the preview starts, inside Poll's step, and keeps the job it started.
        {
            var box = new Box { State = start with { Waiting = true } };
            var hands = Step(box, idle, poll);
            check(hands.Calls.SequenceEqual(["StartWaiting", .. starts]) && hands.Orders[0].Asks && box.State == start with { Actor = 201, Job = true, BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 6 },
                "rules: a preview started this Poll keeps its job: StartWaiting answered yes, the job check doesn't clear it [read; Task 2 preview-waits]");
            box.State = start with { Waiting = true };
            hands = Step(box, idle, poll, extra with { BuildFailed = "The build failed." }, (PlaybackAct.StartWaiting, Answer.No, null));
            check(hands.Calls.SequenceEqual(["StartWaiting", .. starts, "BuildDone", "ForgetBuilt", "ForgetLooks", "ForgetDocument", "Sought", "ClearMember", "ClearFiles",
                      "DropRedraw"]) && box.State == start with { BuildEpoch = 7, LooksEpoch = 6, JobEpoch = 6, PreviewError = "The build failed." },
                "rules: a preview started this Poll whose service runs nothing after it is checked at once, as the old job check read it; failed, it " +
                "ends as a refused build [read; phase 4 Task 5 (f)]");
            box.State = start with { Waiting = true };
            hands = Step(box, idle, poll, answers: (PlaybackAct.Prepare, Answer.No, "Game file not found: attach table for c0101."));
            check(hands.Calls.SequenceEqual(["StartWaiting", "Prepare"]) && box.State == start with { PreviewError = "Game file not found: attach table for c0101." },
                "rules: a waiting preview the content side refuses when its turn comes: the wait cleared, the error [read]");
            box.State = start with { Waiting = true };
            hands = Step(box, idle, poll, extra with { StopEnded = true });
            check(hands.Calls.SequenceEqual(["StartWaiting", .. starts, "StopEnded"]), "rules: after the waiting preview started, Poll's removal block still runs [read]");
        }

        // The wait still held, or blocked once it is over: no build, no error.
        {
            foreach (var (facts, what) in new[] { (links, "a link track still building"), (building, "another build still running") })
            {
                var box = new Box { State = start with { Waiting = true } };
                var hands = Step(box, facts, poll);
                check(hands.Calls.Count == 0 && box.State == start with { Waiting = true }, $"rules: a waiting preview with {what} waits on [read]");
            }
            // The preview busy, a save, past the end or no playback at its turn: Waits (Task 10, ruling C).
            {
                var box = new Box { State = start with { Waiting = true } };
                var hands = Step(box, idle with { Clip = null }, poll);
                check(hands.Calls.Count == 0 && box.State == start, "rules: a waiting preview whose clip closed when its turn comes: the wait cleared, no build, no error [read; Task 10]");
            }
        }

        // Each block, as PreviewBlocked gave it: in today's order, with today's texts.
        {
            (PreviewRefusal, string?) Block(PlaybackState state, bool available = true, bool pastEnd = false, bool saving = false, bool edit = false, bool busy = false) =>
                PlaybackRules.PreviewBlock(state, available, "Enter GPose.", pastEnd, saving, edit, busy);
            var all = start with { Job = true };
            check(Block(start) == (PreviewRefusal.None, null) &&
                  Block(all, false, true, true, true, true) == (PreviewRefusal.Unavailable, "Enter GPose.") &&
                  Block(all, pastEnd: true, saving: true, edit: true, busy: true) == (PreviewRefusal.PastEnd, "Past this clip's end.") &&
                  Block(all, saving: true, edit: true, busy: true) == (PreviewRefusal.Saving, "Wait for the save to finish.") &&
                  Block(all, edit: true, busy: true) == (PreviewRefusal.Building, "The preview is being built.") &&
                  Block(start with { Waiting = true }, edit: true, busy: true) == (PreviewRefusal.Building, "The preview is being built.") &&
                  Block(start, edit: true, busy: true) == (PreviewRefusal.EditRunning, "Another edit is running. Wait for it to finish.") &&
                  Block(start, busy: true) == (PreviewRefusal.PreviewBusy, "The preview is busy."),
                "rules: Preview is refused for no playback, past the clip's end, a save, a build or wait, another edit, the preview busy, in that order, each with its text [read; Task 2 preview-refused]");
            var every = idle with { Available = false, Building = true, ModBusy = true, Clip = clip with { PastEnd = true, Busy = true } };
            check(PlaybackRules.PreviewBlock(all, every, extra with { Unavailable = "Enter GPose." }) == (PreviewRefusal.Unavailable, "Enter GPose.") &&
                  PlaybackRules.PreviewBlock(all, every with { Available = true }, extra) == (PreviewRefusal.PastEnd, PlaybackRules.PastEnd) &&
                  PlaybackRules.PreviewBlock(all, every with { Available = true, Clip = clip with { Busy = true } }, extra) == (PreviewRefusal.Saving, PlaybackRules.SaveRunning) &&
                  PlaybackRules.PreviewBlock(start, every with { Available = true, Clip = clip }, extra) == (PreviewRefusal.EditRunning, PlaybackRules.EditRunning) &&
                  PlaybackRules.PreviewBlock(start, idle with { ModBusy = true }, extra) == (PreviewRefusal.PreviewBusy, PlaybackRules.PreviewBusy) &&
                  PlaybackRules.PreviewBlock(start, idle with { Clip = null }, extra) == (PreviewRefusal.Saving, PlaybackRules.SaveRunning) &&
                  PlaybackRules.PreviewBlock(start, idle, extra) == (PreviewRefusal.None, null),
                "rules: the block on the facts reads playback, the clip's end, the save, the build, the service and the preview as PreviewBlocked read them; no clip open counts as a save [read]");
            var box = new Box { State = start with { PreviewError = null } };
            var hands = Step(box, idle with { Available = false }, queued, extra with { Unavailable = "Enter GPose." });
            check(hands.Calls.Count == 0 && box.State == start with { PreviewError = "Enter GPose." }, "rules: Preview pressed for every actor while refused says why [Task 2 preview-refused]");
        }

        // The content side refuses (a look or sound missing, no attach table, another actor holding the files), or no actor: the error, Live on.
        {
            var box = new Box { State = live with { Waiting = true } };
            var hands = Step(box, shows, pressed, answers: (PlaybackAct.Prepare, Answer.No, "Another actor previews this file."));
            check(hands.Calls.SequenceEqual(["Prepare"]) && box.State == live with { PreviewError = "Another actor previews this file." },
                "rules: the content side refuses: the error, Live untouched, the wait cleared [read]");
            box.State = live;
            hands = Step(box, shows with { Actor = null }, pressed);
            check(hands.Calls.Count == 0 && box.State == live with { PreviewError = PlaybackRules.PreviewNoActor },
                "rules: Preview pressed out of GPose: the error, Live untouched [read]");
        }

        // The build's job ended: cleared, and a failed build's status is the error; one still running stays. The built preview's mod is up.
        {
            var up = idle with { ModUp = true, Redrawn = true, Built = true };
            var box = new Box { State = shown with { Job = true, JobEpoch = 5, PreviewError = "Before." } };
            var hands = Step(box, up, poll, extra with { BuildFailed = "The skeleton is gone." });
            check(hands.Calls.SequenceEqual(["BuildDone", "ForgetBuilt", "ForgetLooks", "ForgetDocument", "Sought", "ClearMember", "ClearFiles", "StopMod@StopAndRedraw()"]) &&
                  box.State == start with { BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 5, PreviewError = "The skeleton is gone." },
                "rules: the build fails: the job cleared, the preview ended as a refused build's, the mod down with its redraw, the build's status as the " +
                "error [read; phase 4 Task 5 (f)]");
            box.State = shown with { Job = true, PreviewError = "Before." };
            Step(box, up, poll);
            check(box.State == shown with { PreviewError = "Before." }, "rules: the build ends well: the job cleared, the error as it was [read]");
            box.State = shown with { Job = true };
            hands = Step(box, up with { Building = true }, poll, extra with { BuildFailed = "The skeleton is gone." });
            check(hands.Calls.Count == 0 && box.State == shown with { Job = true }, "rules: a build still running keeps its job [trace preview-start-stop]");
            box.State = shown with { Job = true };
            hands = Step(box, idle, poll);
            check(hands.Calls.SequenceEqual(["DropDocument", "Sought", "ForgetLooks"]) && box.State == start with { Actor = 201, LooksEpoch = 5 },
                "rules: a job that ended with the mod gone: Poll's last block ends the preview in the same step [read]");
            var job = shown with { Job = true };
            var running = up with { Building = true };
            var (_, none) = PlaybackRules.Step(job, running, poll, extra);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                PlaybackRules.Step(job, running, poll, extra);
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && none.IsEmpty, "rules: a Poll while the build runs orders nothing and allocates nothing [read]");
        }

        // The mod's removal ended: taken, and a fault's text is the error; then Poll's last block.
        {
            var box = new Box { State = start with { Actor = 201 } };
            var hands = Step(box, idle, poll, extra with { StopEnded = true }, (PlaybackAct.StopEnded, Answer.No, "Penumbra is not running."));
            check(hands.Calls.SequenceEqual(["StopEnded"]) && hands.Orders[0].Asks && box.State == start with { Actor = 201, PreviewError = "Couldn't remove the preview. Penumbra is not running." },
                "rules: the removal fails: the error \"The preview could not be removed.\" with the fault's text [read]");
            box.State = start with { Actor = 201 };
            hands = Step(box, idle, poll, extra with { StopEnded = true });
            check(hands.Calls.SequenceEqual(["StopEnded"]) && box.State == start with { Actor = 201 }, "rules: a removal that ended well is taken, no error [read]");
            box.State = shown;
            hands = Step(box, idle, poll, extra with { StopEnded = true });
            check(hands.Calls.SequenceEqual(["StopEnded", "DropDocument", "Sought", "ForgetLooks"]) && box.State == start with { Actor = 201, LooksEpoch = 5 },
                "rules: after the removal's end Poll's last block still ends a preview the service ended [read]");
        }

        // A look reload starts with the looks' epoch, and ends: well for Live with looks, Live's looks are up; well without, they aren't.
        {
            var box = new Box { State = live };
            var hands = Step(box, shows, new PlaybackEvent(Kind.LooksSettled, Flag: true));
            check(hands.Calls.SequenceEqual(["LookReload"]) && hands.Orders[0] is { Frame: 4, Flag: true } && box.State == live,
                "rules: a look reload starts on the looks' epoch, for Live [traces look-reload-live, save-live-look]");
            hands = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: true, Epoch: 4, Answer: Answer.Ok));
            check(hands.Calls.SequenceEqual(["ShowLooks"]) && box.State == live with { LiveLooks = true },
                "rules: a look reload ended well for Live with looks: they are shown, and Live's looks are up [traces look-reload-live, save-live-look]");
            hands = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: false, Epoch: 4, Answer: Answer.Ok));
            check(hands.Calls.SequenceEqual(["ShowLooks"]) && box.State == live, "rules: a look reload ended well without Live's looks: they are shown, Live's looks down [read]");
            hands = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: true, Epoch: 4, Answer: Answer.Threw, Text: "The file is locked."));
            check(hands.Calls.Count == 0 && box.State == live with { PreviewError = "Couldn't show the effect looks. The file is locked." },
                "rules: a look reload that failed: its error [read]");
            box.State = live;
            hands = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: true, Epoch: 4));
            check(hands.Calls.Count == 0 && box.State == live, "rules: a look reload cancelled: nothing [read]");
            hands = Step(box, shows, new PlaybackEvent(Kind.LooksSettled, Text: "The effect's file is gone."));
            check(hands.Calls.Count == 0 && box.State == live with { PreviewError = "The effect's file is gone." },
                "rules: looks whose files can't be made: the error, no reload [read]");
            box.State = shown;
            hands = Step(box, idle, new PlaybackEvent(Kind.LooksSettled));
            check(hands.Calls.SequenceEqual(["LookReload"]) && hands.Orders[0] is { Frame: 4, Flag: false }, "rules: a look reload under a preview [trace look-reload-preview]");
            check(PlaybackRules.LooksFor(live) == (true, false) && PlaybackRules.LooksFor(live with { LiveStarted = false }) == (false, false) &&
                  PlaybackRules.LooksFor(shown) == (false, true) && PlaybackRules.LooksFor(shown with { Job = true }) == (false, false) &&
                  PlaybackRules.LooksFor(start) == (false, false) &&
                  PlaybackRules.LooksFor(shown with { LiveWanted = true, LivePreview = new LiveOver("A", 3182, 201, null) }) == (false, true),
                "rules: looks go to Live started on the clip's own file, or to a shown preview not being built, also under Live over it [read]");
        }

        // Looks that ended after a stop or a new preview (another epoch): nothing shown, nothing set.
        {
            var box = new Box { State = live with { LooksEpoch = 5 } };
            var hands = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: true, Epoch: 4, Answer: Answer.Ok));
            var failed = Step(box, shows, new PlaybackEvent(Kind.LooksEnded, Flag: true, Epoch: 4, Answer: Answer.Threw, Text: "The file is locked."));
            check(hands.Calls.Count == 0 && failed.Calls.Count == 0 && box.State == live with { LooksEpoch = 5 }, "rules: looks that ended after a stop: another epoch, nothing shown [read]");
        }
    }

    /// <summary>
    /// A redraw from outside (design 5.6, ruling Q2): the rules play the Timeline's own clip again once the body is back, from the frame it
    /// was on, and the playback replays only what the Timeline didn't play. Each frame is a step of its own, through the runner and the
    /// rules' own Step; each check's text ends with its source in brackets. A preview plays A on actor 201 at frame 48; Live plays the
    /// clip's own binding B there, or runs over the built preview C.
    /// </summary>
    private static void Redrawn(Action<bool, string> check, ICollection<string> rows)
    {
        // The playhead took the clip's time since its play (Followed): it is the frame the clip is on.
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 48, 48, false, 3184,
            "B", "B", "B", null, Followed: true);
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        // The frame the body goes (the playback's session stays, its control goes), the frames it is away, back drawn but not shown, then
        // the clip's control again once a play bound it.
        PlaybackFacts Gone(PlaybackFacts facts) =>
            facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null, Released = true };
        PlaybackFacts Back(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true };
        // The character shows again: the clip is played again only then (ruling Q3).
        PlaybackFacts Seen(PlaybackFacts facts) => Back(facts) with { Shown = true };
        PlaybackFacts Bound(PlaybackFacts facts) => facts with { Released = false };
        var paused = playing with { Paused = true, HeldSeconds = 1.523f };
        var extra = new PlaybackExtra(1000, "A", 201, false, false, false, false, null, 48, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, RepeatArmed = true, LooksEpoch = 4 };
        var poll = new PlaybackEvent(Kind.Poll);
        var live = new PlaybackEvent(Kind.Live);
        var end = new PlaybackEvent(Kind.SyncEnd);

        // The frames in order, each stepped on its facts: the calls of all of them, and the orders.
        (List<string> Calls, List<PlaybackOrder> Orders) Frames(ref PlaybackState state, PlaybackExtra given, params (PlaybackFacts Facts, PlaybackEvent Happened)[] frames)
        {
            var calls = new List<string>();
            var orders = new List<PlaybackOrder>();
            foreach (var (facts, happened) in frames)
            {
                var hands = new FakeHands(facts, given);
                PlaybackRunner.Run(ref state, hands, happened, rows);
                calls.AddRange(hands.Calls);
                orders.AddRange(hands.Orders);
            }
            return (calls, orders);
        }
        static int Plays(List<string> calls) => calls.Count(call => call.StartsWith("Play@", StringComparison.Ordinal));

        // (a) A plain preview playing: nothing while the body is away (the end's repeat neither) or back but not shown, one play once the
        // character shows, and the seek back to its frame once the play bound the clip.
        {
            var state = preview with { Loop = false };
            var (calls, orders) = Frames(ref state, extra, (Gone(playing), poll), (Gone(playing), end), (Gone(playing), poll), (Back(playing), poll),
                (Seen(playing), poll), (Bound(playing), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)", "Seek@AfterRedraw(1.6 A)"]) &&
                  orders is [{ Act: PlaybackAct.Play, Owned: true }, { Act: PlaybackAct.Seek }] &&
                  state == preview with { Loop = false, RepeatArmed = false, MemberStarted = true, StartedAs = GroupStart.ToFrame },
                "rules: a preview playing when a redraw from outside takes the body plays again once the character shows, once, then goes back to " +
                "the frame it was on, the play group told it started [Q2/5.6; Q3; cell 9]");
        }
        {
            var state = preview with { Loop = false };
            var (calls, _) = Frames(ref state, extra, (Gone(playing), poll), (Gone(playing), end));
            check(calls.Count == 0 && state.RepeatArmed == false && state.Away == 48,
                "rules: while the body is away the end's repeat plays nothing, so no play is refused on a body that isn't there [Q2/5.6; cell 3]");
        }
        // The frame it was on is the playhead's only once it took this play's clip time; a playhead that didn't (the editor's own, an older
        // play's, a frame sought before) is never taken: the clip plays again from its start.
        foreach (var (stale, how) in new[] { (clip with { Followed = false }, "a playhead that never took this play's clip time"),
                     (clip with { Followed = false, Sought = -1 }, "a clip never seen playing") })
        {
            var state = preview;
            var (calls, _) = Frames(ref state, extra, (Gone(playing with { Clip = stale }), poll), (Back(playing), poll), (Bound(playing), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)"]) && state.Again == null,
                $"rules: after a redraw {how} plays again from its start [Q2/5.6; trace redraw-overlay-preview]");
        }
        // In the play group the group puts it back on the shared frame: played again, no seek.
        {
            var state = preview;
            var grouped = playing with { Grouped = true };
            var (calls, _) = Frames(ref state, extra, (Gone(grouped), poll), (Back(grouped), poll), (Bound(grouped), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)"]), "rules: in the play group a clip played again after a redraw goes back to no frame of its own [Q2/5.6; call 9]");
        }

        // (b) Live on the clip's own file and over a built preview: the display let go, Live's own wait, one play, the display after it,
        // then the seek back to the frame; the preview's Poll plays nothing under Live.
        {
            var liveFacts = playing with { Timeline = 3184, Display = true };
            var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true };
            var over = own with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
            foreach (var (start, print, site, where) in new[] { (own, "B", "LiveOwnFile", "on the clip's own file"), (over, "C", "LiveOverPreview", "over a built preview") })
            {
                var state = start;
                var given = extra with { Played = print };
                var (calls, orders) = Frames(ref state, given, (Gone(liveFacts), poll), (Gone(liveFacts), live), (Gone(liveFacts) with { Display = false }, poll),
                    (Back(liveFacts) with { Display = false }, poll), (Back(liveFacts) with { Display = false }, live), (Seen(liveFacts) with { Display = false }, live),
                    (Back(liveFacts), poll), (Bound(liveFacts), poll), (Bound(liveFacts), live));
                check(Plays(calls) == 1 && calls.Contains($"Play@{site}(3184 {print} 201 body)") &&
                      calls.IndexOf($"StartDisplay@StartDisplay(201 {print})") > calls.IndexOf($"Play@{site}(3184 {print} 201 body)") &&
                      calls.Count(call => call.StartsWith("Seek@", StringComparison.Ordinal)) == 1 && calls.Contains($"Seek@AfterRedraw(1.6 {print})") &&
                      orders.Where(order => order.Act == PlaybackAct.Play).All(order => order.Owned) && state is { Away: null, Again: null, LiveStarted: true },
                    $"rules: Live {where} through a redraw from outside plays the clip once the character shows, from the frame it was on, the display " +
                    "after it, not twice [Q2/5.6; Q3; cell 5]");
            }
            // Live started a moment before the redraw, its clip never seen playing: Live plays it again from the start, as before.
            {
                var state = own;
                var fresh = liveFacts with { Clip = clip with { Sought = -1, Playhead = 20, Followed = false } };
                var (calls, _) = Frames(ref state, extra with { Played = "B" }, (Gone(fresh), live), (Seen(fresh) with { Display = false }, live), (Bound(fresh), poll));
                check(Plays(calls) == 1 && !calls.Any(call => call.StartsWith("Seek@", StringComparison.Ordinal)) && state.Away == null,
                    "rules: Live a redraw took before its clip was seen playing plays it again from the start, once the character shows [trace redraw-playing-live; Q3]");
            }
        }

        // (c) A face and a clip over the base: played again too, the face in the face slot, the overlay as its play puts it. A face's control
        // can't be read, so its playhead never takes its clip time: it plays again from its start.
        {
            var face = preview with { Timeline = 605, Face = true };
            var faceFacts = playing with { Timeline = 605, Clip = clip with { Face = true, Playhead = 12, Sought = 12, Followed = false }, Released = false };
            var state = face;
            var (calls, _) = Frames(ref state, extra, (Gone(faceFacts) with { Released = false }, poll), (Back(faceFacts) with { Released = false }, poll), (faceFacts, poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(605 A 201 face)"]),
                "rules: a face's preview through a redraw from outside plays again in the face slot, from its start (the playback never replays a face) [cell 4]");
            var overlay = preview with { Timeline = 7404 };
            var overlayFacts = playing with { Timeline = 7404 };
            state = overlay;
            (calls, _) = Frames(ref state, extra, (Gone(overlayFacts), poll), (Back(overlayFacts), poll), (Seen(overlayFacts), poll), (Bound(overlayFacts), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(7404 A 201 body)", "Seek@AfterRedraw(1.6 A)"]),
                "rules: a clip over the base through a redraw from outside plays again as its play puts it once the character shows, from the frame it " +
                "was on [cell 4; Q3]");
        }

        // (d) A game clip the loader played: the rules play nothing (the playback replays it); its play and the group's play again of it
        // aren't the rules' own, the target's are.
        {
            var state = default(PlaybackState);
            var loaded = playing with { Timeline = 3124, Clip = clip with { ClipTimeline = 3124 } };
            var (calls, _) = Frames(ref state, extra, (Gone(loaded), poll), (Back(loaded), poll), (Bound(loaded), poll));
            var (_, game) = PlaybackRules.Step(default, loaded, new PlaybackEvent(Kind.GameClip, Timeline: 3124, Actor: 201), extra);
            var (_, againLoader) = PlaybackRules.Step(default, loaded with { Grouped = true }, new PlaybackEvent(Kind.GroupPlayAgain), extra with { Played = "D" });
            var (_, againOwn) = PlaybackRules.Step(preview, playing with { Grouped = true }, new PlaybackEvent(Kind.GroupPlayAgain), extra with { Played = "D" });
            check(calls.Count == 0 && state == default(PlaybackState) && game is [{ Act: PlaybackAct.PlayGame, Owned: false }] &&
                  againLoader is [{ Act: PlaybackAct.Play, Owned: false }] && againOwn is [{ Act: PlaybackAct.Play, Owned: true }],
                "rules: a game clip from the loader through a redraw is the playback's to play again: the rules order nothing, and neither its play " +
                "nor the group's play again of it is the rules' own [5.6; Review Focus 1]");
        }

        // (e) The Physics window's walk on the actor the preview played on: the rules order nothing (the playback replays the walk).
        {
            var state = preview;
            var walking = playing with { Timeline = 13 };
            var (calls, _) = Frames(ref state, extra, (Gone(walking), poll), (Back(walking), poll), (Bound(walking), poll));
            check(calls.Count == 0 && state == preview, "rules: the Physics window's play on the actor through a redraw is the playback's to play again [5.6; cell 23]");
        }

        // (f) Paused through a redraw from outside: one held time for both, the playback's held clip time (cell 6). A preview's play pauses in
        // its own call, its sounds held, and its time holds once the clip binds; Live's the same.
        {
            var state = preview;
            var (calls, orders) = Frames(ref state, extra, (Gone(paused), poll), (Back(paused), poll), (Seen(paused), poll), (Back(paused), poll),
                (Bound(paused), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body paused=1.523)", "Playhead", "Sought"]) &&
                  orders[0].Owned && state is { Away: null, Again: null },
                "rules: a paused preview through a redraw from outside plays again paused at the playback's held clip time once the character shows [cell 6; call 9; Q3]");
            var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true };
            var liveFacts = paused with { Timeline = 3184, Display = true, Clip = clip with { Playhead = 45, Sought = 45 } };
            state = own;
            (calls, _) = Frames(ref state, extra with { Played = "B" }, (Gone(liveFacts), live), (Seen(liveFacts) with { Display = false }, live), (Bound(liveFacts), poll));
            check(Plays(calls) == 1 && calls[0] == "StopDisplay@UpdateLive()" && calls.Contains("Play@LiveOwnFile(3184 B 201 body paused=1.523)") &&
                  !calls.Any(call => call.StartsWith("Seek@", StringComparison.Ordinal)) && state is { ReloadHold: null, Away: null, Again: null },
                "rules: paused Live through a redraw from outside plays again once the character shows, paused at the playback's held clip time, not the " +
                "playhead's frame [cell 6; call 9; Q3]");
        }

        // (g) A look reload of a playing clip: its own redraw, and the play from 0 after it, as before.
        {
            var state = preview;
            var reloading = playing with { Looks = true };
            var (calls, _) = Frames(ref state, extra, (playing, new PlaybackEvent(Kind.BeforeReload, Epoch: 4)), (Gone(reloading), poll), (Back(reloading), poll),
                (Back(reloading) with { Shown = true }, new PlaybackEvent(Kind.AfterReload, Epoch: 4)), (Bound(reloading), poll));
            check(calls.SequenceEqual(["OweRedraw", "Play@AfterReload(3182 A 201 body)", "ReloadDone"]) && state.Away == null && state.Again == null,
                "rules: a look reload of a playing clip plays it again from 0, once: the effect has to start over; then its job ends [cell 7; slow redraw]");
        }

        // (h) Preview pressed: the build's own redraw, then the play from 0, as before.
        {
            var state = preview with { Job = true, BuildEpoch = 3 };
            var building = playing with { Building = true };
            var (calls, orders) = Frames(ref state, extra, (Gone(building), poll), (Back(building), poll),
                (Back(building) with { Shown = true }, new PlaybackEvent(Kind.BuildPlay, Epoch: 3, Timeline: 3182, Print: "E", Actor: 201, Loop: true)),
                (Bound(building), poll));
            check(calls.SequenceEqual(["Publish", "Play@StartPreview(3182 E 201 body)", "LearnProps", "BuildDone"]) && orders[1].Owned && state.Away == null,
                "rules: Preview pressed plays the build from 0 after its own redraw, the rules' own play, and its job is told [cell 1; slow redraw]");
        }

        // The play again refused (a new body without bones the clip moves, the GPose target changed): the playback ends with why, as the
        // playback's own replay ended it, and nothing is left to go back to; paused, no pause follows.
        foreach (var (facts, how, play) in new[] { (playing, "playing", "Play@AfterRedraw(3182 A 201 body)"),
                     (paused, "paused", "Play@AfterRedraw(3182 A 201 body paused=1.523)") })
        {
            var state = preview;
            var hands = new FakeHands(Seen(facts), extra);
            PlaybackRunner.Run(ref state, new FakeHands(Gone(facts), extra), poll, rows);
            hands.Answers.Enqueue((Answer.No, "This animation moves bones your character lacks."));
            PlaybackRunner.Run(ref state, hands, poll, rows);
            check(hands.Calls.SequenceEqual([play, "StopPlayback@AfterRedraw()"]) &&
                  state is { Away: null, Again: null, PreviewError: "This animation moves bones your character lacks.", Print: "A" },
                $"rules: a {how} preview's play again refused after a redraw, once the character shows, ends the playback with why, as the playback's " +
                "own replay did [5.6; Q3]");
        }

        // Live over a built preview toggled off while it waits to play the clip again after a redraw: the preview owes that play now.
        {
            var over = default(PlaybackState) with { Print = "C", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveRedrawn = true,
                DrawWaitUntil = 11_000, Away = 48, LivePreview = new LiveOver("C", 3184, 201, null) };
            var liveFacts = Gone(playing with { Timeline = 3184 });
            var state = over;
            var (calls, _) = Frames(ref state, extra with { Played = "C" }, (liveFacts, new PlaybackEvent(Kind.LiveToggled)), (Seen(playing with { Timeline = 3184 }), poll));
            check(calls.Contains("BackToBuilt") && calls.Contains("Play@AfterRedraw(3184 C 201 body)") && state is { LiveWanted: false, Print: "C", Again: 1.6f },
                "rules: Live over a preview toggled off while it waits to play the clip again after a redraw leaves that play to the preview, made once the " +
                "character shows [Q2/5.6; Q3]");
        }

        // Wherever the rules let go of their target while its clip plays on, the replay goes back to the playback, before anything that can
        // redraw (a mod's removal): the rules then order nothing through a redraw, and the playback plays the clip again itself.
        {
            static bool Before(List<string> calls, string first, string then) =>
                calls.IndexOf(first) >= 0 && (calls.IndexOf(then) < 0 || calls.IndexOf(first) < calls.IndexOf(then));
            var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true };
            var liveFacts = playing with { Timeline = 3184, Display = true };
            (string Row, PlaybackState Start, PlaybackFacts Facts, PlaybackEvent Happened, string Call)[] lets =
            [
                ("the loader's or Reload's stop keeps what plays", preview, playing, new PlaybackEvent(Kind.Stop, Flag: true), "GiveReplayBack@Stop()"),
                ("Live ends with its clip playing on", own, liveFacts, new PlaybackEvent(Kind.EndLive, Flag: true), "GiveReplayBack@StopLive()"),
                ("Live with its looks up ends with its clip playing on", own with { LiveLooks = true }, liveFacts, new PlaybackEvent(Kind.EndLive, Flag: true),
                    "GiveReplayBack@StopLive()"),
                ("Live's display ends itself on the clip's own file", own, liveFacts with { Display = false }, live, "GiveReplayBack@StopLive()"),
                ("Live ends on a file changed in the mods", own, liveFacts with { Clip = clip with { FileChanged = true } }, live, "GiveReplayBack@StopLive()"),
                ("the service ends the preview while its clip plays on", preview, playing with { ModUp = false }, poll, "GiveReplayBack@Poll()"),
            ];
            foreach (var (row, start, facts, happened, call) in lets)
            {
                var state = start;
                var (calls, orders) = Frames(ref state, extra with { Played = start.Print }, (facts, happened));
                var (after, _) = Frames(ref state, extra, (Gone(facts with { ModUp = true }), poll), (Back(facts with { ModUp = true }), poll),
                    (Bound(facts with { ModUp = true }), poll));
                check(calls.Count(made => made.StartsWith("GiveReplayBack@", StringComparison.Ordinal)) == 1 && calls.Contains(call) &&
                      Before(calls, call, "StopMod@StopAndRedraw()") && Before(calls, call, "StopMod@StopTemporaryMod()") &&
                      !calls.Any(made => made.StartsWith("StopPlayback@", StringComparison.Ordinal)) && state.Print == null && after.Count == 0,
                    $"rules: {row}: the replay goes back to the playback before any redraw, and the rules order nothing through one [5.6; Review Focus 1]");
            }
            // Over a built preview Live's end keeps the target, and with nothing playing there is nothing to give back.
            var over = own with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
            var kept = over;
            var (overCalls, _) = Frames(ref kept, extra, (liveFacts, new PlaybackEvent(Kind.EndLive, Flag: true)));
            var idle = preview;
            var (idleCalls, _) = Frames(ref idle, extra, (playing with { Active = false, Control = false }, new PlaybackEvent(Kind.Stop, Flag: true)));
            check(!overCalls.Concat(idleCalls).Any(made => made.StartsWith("GiveReplayBack@", StringComparison.Ordinal)),
                "rules: a kept target, or nothing playing, gives no replay back [5.6]");
            // A kept clip is replayed by the service after a redraw: the rules hold no target, so they order nothing (the switch is off, and
            // AnimationPlayback's Resume plays it, an in-game check).
            var given = preview;
            Frames(ref given, extra, (playing, new PlaybackEvent(Kind.Stop, Flag: true)));
            var (through, _) = Frames(ref given, extra, (Gone(playing), poll), (Back(playing), poll), (Bound(playing), poll));
            check(through.Count == 0 && given is { Print: null, Away: null, Again: null },
                "rules: a kept clip is replayed by the service after a redraw: the rules order nothing [5.6; Review Focus 1]");
        }

        // A second redraw from outside before the clip played again showed its control (a Penumbra redraw, then Glamourer's): the playback
        // released the rules' own play again and leaves it to them, so they play it once more, and still go back to the frame it was on.
        {
            var state = preview;
            var (calls, _) = Frames(ref state, extra, (Gone(playing), poll), (Seen(playing), poll), (Gone(playing), poll), (Gone(playing), poll),
                (Seen(playing), poll), (Bound(playing), poll));
            check(calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)", "Play@AfterRedraw(3182 A 201 body)", "Seek@AfterRedraw(1.6 A)"]) &&
                  state is { Away: null, Again: null },
                "rules: a preview's clip a second redraw takes before it played again plays once more, once the character shows, then goes back to the " +
                "frame it was on [review F1; Q3]");
            var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true };
            var liveFacts = playing with { Timeline = 3184, Display = true };
            state = own;
            (calls, _) = Frames(ref state, extra with { Played = "B" }, (Gone(liveFacts), live), (Seen(liveFacts) with { Display = false }, live),
                (Gone(liveFacts), poll), (Gone(liveFacts), live), (Seen(liveFacts) with { Display = false }, live), (Bound(liveFacts), poll));
            check(Plays(calls) == 2 && calls.Count(made => made.StartsWith("Seek@", StringComparison.Ordinal)) == 1 && calls[^1] == "Seek@AfterRedraw(1.6 B)",
                "rules: Live through a second redraw before its clip played again plays it once more through its Body door, once the character shows, then " +
                "goes back to the frame [review F1; Q3]");
        }

        // The rules' play after a redraw goes to the actor it played on, whoever the GPose target is now, as the playback's own replay did;
        // a press after the target changed still expects it (cell 24).
        {
            var state = preview;
            var (_, orders) = Frames(ref state, extra, (Gone(playing), poll), (Seen(playing), poll));
            var (_, toggled) = PlaybackRules.Step(preview, playing with { Active = false }, new PlaybackEvent(Kind.PlayToggled), extra);
            check(orders is [{ Act: PlaybackAct.Play, Actor: 201, OnActor: true, Owned: true }] && toggled is [{ Act: PlaybackAct.Play, OnActor: false }],
                "rules: the play after a redraw goes to its actor by index, a press's to the target it expects [review F2; cell 24; Q3]");
        }

        // Let go of while a replay is still owed and the body is back (the playback skipped its own replay of the rules' play): the rules
        // play it once, not as their own, then the playback owns it; with the body still away the replay given back is enough.
        {
            var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveRedrawn = true,
                DrawWaitUntil = 11_000 };
            var liveFacts = Seen(playing with { Timeline = 3184 });
            // (Live's gates wait for the character before its file check: a changed file under Live ends it only once it shows, ruling Q3.)
            (string Row, PlaybackState Start, PlaybackFacts Facts, PlaybackEvent Happened, string Call, bool Away)[] owed =
            [
                ("Live on the clip's own file ends on a changed file before it played again", own, liveFacts with { Clip = clip with { FileChanged = true } }, live,
                    "Play@StopLive(3184 B 201 body)", false),
                ("Live on the clip's own file ends, its clip playing on, before it played again", own, liveFacts, new PlaybackEvent(Kind.EndLive, Flag: true),
                    "Play@StopLive(3184 B 201 body)", true),
                ("the loader's stop while a preview's play again is owed", preview with { Away = 48 }, Back(playing), new PlaybackEvent(Kind.Stop, Flag: true),
                    "Play@Stop(3182 A 201 body)", true),
                ("the service ending a preview whose play again is owed", preview with { Away = 48 }, Back(playing) with { ModUp = false }, poll,
                    "Play@Poll(3182 A 201 body)", true),
            ];
            foreach (var (row, start, facts, happened, call, awayToo) in owed)
            {
                var state = start;
                var (calls, orders) = Frames(ref state, extra with { Played = start.Print }, (facts, happened));
                var away = start;
                var (stillAway, _) = awayToo ? Frames(ref away, extra with { Played = start.Print }, (Gone(facts), happened)) : ([], []);
                check(calls.Contains(call) && orders.Single(order => order.Act == PlaybackAct.Play) is { Owned: false, OnActor: true } &&
                      !calls.Any(made => made.StartsWith("GiveReplayBack@", StringComparison.Ordinal)) && state.Print == null &&
                      !stillAway.Any(made => made.StartsWith("Play@", StringComparison.Ordinal)) &&
                      (!awayToo || stillAway.Any(made => made.StartsWith("GiveReplayBack@", StringComparison.Ordinal))),
                    $"rules: {row}: with the body back the rules play the clip once, the playback's from then on; still away, the replay goes back " +
                    "[review F3; Live's gates past the one wait, Q3]");
            }
        }

        // Another play on the actor while the body was away (the Physics window's walk): the playback plays that again, the preview's play
        // is owed no more.
        {
            var state = preview with { Away = 48, RepeatArmed = false };
            var (calls, _) = Frames(ref state, extra, (Back(playing with { Timeline = 13 }), poll));
            check(calls.Count == 0 && state.Away == null, "rules: another play started on the actor while the body was away is the playback's to play again [review (a); cell 23]");
        }

        // A step or a scrub while the clip played again waits for its control: the user's own frame wins over the seek back. While it waits
        // nothing but a user's seek sets a held time (the play cleared it, the pause read none, the clip being unbound).
        foreach (var (moved, how) in new[] { (Bound(playing) with { Clip = clip with { Scrub = true } }, "a scrub"),
                     (Bound(playing) with { Paused = true, HeldSeconds = 0.5f }, "a step") })
        {
            var state = preview with { Again = 1.6f };
            var (calls, _) = Frames(ref state, extra, (moved, poll));
            check(calls.Count == 0 && state.Again == null, $"rules: {how} while the clip played again waits for its control wins over the seek back [review (b)]");
        }

        // The playback ended while the body was away, or before the clip played again showed: nothing owed any more.
        {
            var state = preview with { Away = 48, RepeatArmed = false };
            var (calls, _) = Frames(ref state, extra, (Gone(playing) with { Active = false }, poll));
            var after = preview with { Again = 1.6f };
            var (seeks, _) = Frames(ref after, extra, (playing with { Active = false, Control = false }, poll));
            check(calls.Count == 0 && state.Away == null && seeks.Count == 0 && after.Again == null,
                "rules: a playback that ended meanwhile owes no play and no seek after a redraw [read]");
        }

        // A frame waiting for the body (its deadline already set, ruling Q6), and a frame with nothing owed, allocate nothing.
        {
            var away = preview with { Away = 48, RepeatArmed = false, DrawWaitUntil = 11_000 };
            var gone = Gone(playing);
            var (waits, none) = PlaybackRules.Step(away, gone, poll, extra);
            PlaybackRules.Step(preview, playing, poll, extra);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                PlaybackRules.Step(away, gone, poll, extra);
                PlaybackRules.Step(preview, playing, poll, extra);
            }
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && waits == away && none.IsEmpty,
                "rules: a frame waiting for the body orders nothing, and neither it nor a quiet frame allocates [read]");
        }
    }

    /// <summary>
    /// One wait for the character after every redraw (rulings Q3, Q6, the slow redraw, cell 3): ours (the build's, a look reload's, a stop's)
    /// and from outside, until the character shows, 10 s at most from its first frame without it, then Preview and Live end with "The
    /// character didn't come back."; no play while the rules wait for it; no deadline while a stop or a look reload still runs; and a job
    /// whose step waited is told once that step ran or the preview ended. Each frame is a step of its own, through the runner and the rules'
    /// own Step; each check's text ends with its source in brackets. A preview plays A on actor 201 at frame 48; the build plays E.
    /// </summary>
    private static void OneWait(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 48, 48, false, 3182,
            "A", "A", "A", null, Followed: true);
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        // Nothing plays and no mod is up (Live after a preview's stop); the build's job runs, its mod up and its redraw owed.
        var idle = playing with { Active = false, Timeline = 0, Control = false, AtEnd = null, ModUp = false, Redrawn = false, Built = false };
        var building = idle with { Building = true, ModUp = true, Redrawn = true };
        // Mid-redraw the actor is there but not drawn; back, its body skeleton is there and the character not shown yet; then shown.
        PlaybackFacts Gone(PlaybackFacts facts) => facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        PlaybackFacts Back(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true };
        PlaybackFacts Seen(PlaybackFacts facts) => Back(facts) with { Shown = true };
        var extra = new PlaybackExtra(1000, "A", 201, false, false, false, false, null, 48, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, BuildEpoch = 3, LooksEpoch = 4 };
        var own = preview with { LiveWanted = true, LiveStarted = true };
        var over = own with { LivePreview = new LiveOver("A", 3182, 201, null) };
        var job = preview with { Print = null, Job = true };
        var poll = new PlaybackEvent(Kind.Poll);
        var live = new PlaybackEvent(Kind.Live);
        var built = new PlaybackEvent(Kind.BuildPlay, Epoch: 3, Timeline: 3182, Print: "E", Actor: 201, Loop: true);
        var reloaded = new PlaybackEvent(Kind.AfterReload, Epoch: 4);

        // One frame at ms now, through the runner; an act given an answer answers so.
        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, long now, params (PlaybackAct, Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, extra with { Now = now });
            foreach (var (act, answer, text) in answers)
                hands.Given[act] = (answer, text);
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        static bool Plays(FakeHands hands) => hands.Calls.Any(call => call.StartsWith("Play@", StringComparison.Ordinal));
        // The build's job told once, and whether its play played.
        static bool Told(FakeHands hands, bool played) =>
            hands.Orders.Where(order => order.Act == PlaybackAct.BuildDone).ToArray() is [{ Flag: var flag }] && flag == played;

        // The waits a job's step owes show in the trace and read back.
        {
            var owing = over with { BuildOwed = new OwedPlay("E", 3182, 201, false, true), ReloadOwed = true };
            var text = owing.Shown(Stand).Text();
            check(text.Contains(" reloadowed ", StringComparison.Ordinal) && text.Contains(" build(print=E timeline=3182 actor=201 loop) over(", StringComparison.Ordinal) &&
                  PlaybackState.From(owing.Shown(Stand), 100) is { BuildOwed: { Print: "E", Timeline: 3182, Actor: 201, Loop: true, Face: false }, ReloadOwed: true },
                $"rules: the build's play and a look reload's step owed until the character shows show in the trace and read back ({text}) [slow redraw]");
        }

        // (a) Live right after a preview's stop: it waits for the stop, then until the character shows, not only until it is drawn.
        {
            var state = default(PlaybackState) with { Timeline = 3182, Loop = true, LiveWanted = true, LooksEpoch = 4 };
            var stopping = Step(ref state, Gone(idle) with { Stopping = true }, live, 1000);
            var away = Step(ref state, Gone(idle), live, 1100);
            var drawn = Step(ref state, Back(idle), live, 1200);
            var waited = state.DrawWaitUntil;
            var seen = Step(ref state, Seen(idle), live, 1300);
            check(!Plays(stopping) && !Plays(away) && !Plays(drawn) && waited == 11_100 && seen.Calls is ["Play@LiveOwnFile(3182 A 201 body)", ..] &&
                  state.DrawWaitUntil == null,
                "rules: Live after a preview's stop waits for the stop, then until the character shows, not only until it is drawn, 10 s from the first " +
                "frame without it [Q3; cell 2]");
        }

        // (b) A redraw from outside whose body is back but not shown: nothing plays yet, under a plain preview and under Live; once the
        // character shows, the clip plays once.
        {
            var state = preview;
            var drawn = new List<string>();
            drawn.AddRange(Step(ref state, Gone(playing), poll, 1000).Calls);
            drawn.AddRange(Step(ref state, Back(playing), poll, 1100).Calls);
            drawn.AddRange(Step(ref state, Back(playing), poll, 1200).Calls);
            var seen = Step(ref state, Seen(playing), poll, 1300);
            check(drawn.Count == 0 && seen.Calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)"]) && state.DrawWaitUntil == null,
                "rules: a preview's body back from a redraw but not shown plays nothing yet; once the character shows it plays once [Q3; cell 3]");
            state = own;
            drawn.Clear();
            drawn.AddRange(Step(ref state, Gone(playing), live, 1000).Calls);
            drawn.AddRange(Step(ref state, Back(playing), live, 1100).Calls);
            seen = Step(ref state, Seen(playing), live, 1200);
            check(!drawn.Any(call => call.StartsWith("Play@", StringComparison.Ordinal)) && seen.Calls is ["Play@LiveOwnFile(3182 A 201 body)", ..],
                "rules: Live's body back from a redraw but not shown plays nothing yet; once the character shows Live plays the clip again [Q3; cell 5]");
        }
        // Under the You workspace whose GPose target changed: the wait is for the target's own actor, not the GPose actor.
        {
            var state = preview with { Away = 48, RepeatArmed = false };
            var other = Back(playing) with { Actor = 202, Shown = true };
            var hidden = Step(ref state, other, poll, 1000);
            var seen = Step(ref state, other with { TargetShown = true }, poll, 1100);
            check(!Plays(hidden) && seen.Calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)"]),
                "rules: with the GPose target changed the wait is for the target's own actor to show, not the GPose actor [Q3; read]");
        }

        // (c) 10 s without the character: Preview and Live end with the note, through the End door; nothing plays.
        {
            var state = preview;
            Step(ref state, Gone(playing), poll, 1000);
            Step(ref state, Gone(playing), poll, 1016);
            var before = Step(ref state, Gone(playing), poll, 11_000);
            var ended = Step(ref state, Gone(playing), poll, 11_020);
            check(before.Calls.Count == 0 && !Plays(ended) && ended.Calls.Contains("StopPlayback@Stop()") && ended.Calls.Contains("StopMod@StopAndRedraw()") &&
                  state is { Print: null, Away: null, DrawWaitUntil: null, PreviewError: PlaybackRules.CharacterGone },
                "rules: a preview whose character doesn't show 10 s after a redraw from outside took it ends, its mod with it, and says so [Q6; cell 10]");
            foreach (var (start, where) in new[] { (own, "on the clip's own file"), (over, "over a built preview") })
            {
                state = start;
                Step(ref state, Gone(playing), live, 1000);
                var waiting = Step(ref state, Gone(playing), live, 10_900);
                var gone = Step(ref state, Gone(playing), live, 11_001);
                check(!Plays(waiting) && !Plays(gone) && state is { LiveWanted: false, LiveError: PlaybackRules.CharacterGone } &&
                      (start.LivePreview == null || state.Print == null && gone.Calls.Contains("StopMod@StopAndRedraw()")),
                    $"rules: Live {where} whose character doesn't show 10 s after a redraw ends with the note{(start.LivePreview == null ? "" : ", the preview with it")} [Q6; cell 10]");
            }
            state = job;
            var waits = Step(ref state, Gone(building), built, 1000);
            var none = Step(ref state, Gone(building), poll, 10_000);
            var end = Step(ref state, Gone(building), poll, 11_001);
            check(!Plays(waits) && !Plays(none) && !Plays(end) && !waits.Calls.Contains("BuildDone") && Told(end, false) &&
                  state is { Print: null, BuildOwed: null, PreviewError: PlaybackRules.CharacterGone } && end.Calls.Contains("StopMod@StopAndRedraw()"),
                "rules: a build whose character doesn't show 10 s after its redraw never plays: its job is told and the preview ends with the note [Q6; slow redraw]");
            state = preview;
            var reload = Step(ref state, Gone(playing) with { Looks = true }, reloaded, 1000);
            var gaveUp = Step(ref state, Gone(playing) with { Looks = true }, poll, 11_001);
            check(!Plays(reload) && !reload.Calls.Contains("ReloadDone") && gaveUp.Calls.Contains("ReloadDone") && !Plays(gaveUp) &&
                  state is { Print: null, ReloadOwed: false, PreviewError: PlaybackRules.CharacterGone },
                "rules: a look reload whose character doesn't show 10 s after its redraw ends the preview with the note, its job told [Q6; cell 7]");
        }

        // (d) A build whose redraw is slower than the old 2 s wait: its play waits until the character shows, then plays once, from the
        // per-frame step, and only then is its job told.
        {
            var state = job;
            var first = Step(ref state, Gone(building), built, 2497);
            var owed = state.BuildOwed;
            var drawn = Step(ref state, Back(building), poll, 2531);
            var seen = Step(ref state, Seen(building), poll, 2566);
            var after = Step(ref state, Seen(building) with { Active = true, Timeline = 3182, Control = true }, poll, 2583);
            check(first.Calls.Count == 0 && owed == new OwedPlay("E", 3182, 201, false, true) && drawn.Calls.Count == 0 &&
                  seen.Calls.SequenceEqual(["Publish", "Play@StartPreview(3182 E 201 body)", "LearnProps", "BuildDone"]) && Told(seen, true) && !Plays(after) &&
                  state is { Print: "E", Timeline: 3182, Loop: true, Job: true, BuildOwed: null, DrawWaitUntil: null, MemberStarted: true },
                "rules: a build whose redraw is slower than 2 s plays only once the character shows, once, and its job is told it played " +
                "[slow redraw; trace preview-redraw-slow]");
        }

        // (e) While the rules wait for the body nothing plays it: not the end's repeat of a clip that doesn't loop, not the play group's play
        // again (refused on a body that isn't there: "The character is not drawn."); and a waiting frame allocates nothing.
        {
            var state = preview with { Loop = false, RepeatArmed = true, Away = 48 };
            var end = Step(ref state, Back(playing) with { Control = true, AtEnd = true }, new PlaybackEvent(Kind.SyncEnd), 1100);
            check(end.Calls.Count == 0, "rules: while a preview waits for its body the end's repeat plays nothing [cell 3]");
            var redrawn = own with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 };
            foreach (var (start, what) in new[] { (redrawn, "Live"), (preview with { Away = 48, RepeatArmed = false }, "a preview") })
            {
                state = start;
                var group = Step(ref state, Gone(playing) with { Grouped = true }, new PlaybackEvent(Kind.GroupPlayAgain), 1100);
                check(group.Calls.Count == 0 && state == start,
                    $"rules: while {what} waits for its body the play group's play again plays nothing [cell 3; trace mod-off-partner-live]");
            }
            var awaiting = preview with { Away = 48, RepeatArmed = false, DrawWaitUntil = 11_000 };
            var owing = job with { BuildOwed = new OwedPlay("E", 3182, 201, false, true), DrawWaitUntil = 11_000 };
            var liveWaits = own with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 };
            var given = extra with { Now = 2000 };
            (PlaybackState State, PlaybackFacts Facts, PlaybackEvent Happened)[] waiting =
                [(awaiting, Back(playing), poll), (owing, Back(building), poll), (liveWaits, Back(playing), live)];
            var quiet = waiting.All(wait => PlaybackRules.Step(wait.State, wait.Facts, wait.Happened, given) is var (next, orders) && next == wait.State && orders.IsEmpty);
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                foreach (var (from, facts, happened) in waiting)
                    PlaybackRules.Step(from, facts, happened, given);
            check(quiet && GC.GetAllocatedBytesForCurrentThread() == allocated,
                "rules: a frame waiting for the character (a preview's replay, the build's play, Live's start) orders nothing and allocates nothing [cell 3]");
        }

        // (f) A stop or a look reload that still runs redraws the character itself: no deadline runs until it has ended, however long it takes.
        {
            var state = default(PlaybackState) with { Timeline = 3182, Loop = true, LiveWanted = true, LooksEpoch = 4 };
            var during = new List<string>();
            foreach (var now in new long[] { 1000, 15_000, 30_000 })
                during.AddRange(Step(ref state, Gone(idle) with { Stopping = true }, live, now).Calls);
            var noDeadline = state.DrawWaitUntil == null && state.LiveWanted;
            Step(ref state, Gone(idle), live, 30_100);
            var after = Step(ref state, Gone(idle), live, 35_000);
            check(during.Count == 0 && noDeadline && state is { LiveWanted: true, DrawWaitUntil: 40_100 } && after.Calls.Count == 0,
                "rules: while a stop still runs Live waits with no deadline, and the 10 s start once it has ended [Review Focus 5; cell 2]");
            state = preview with { Away = 48, RepeatArmed = false };
            var looks = Step(ref state, Gone(playing) with { Looks = true }, poll, 1000);
            var later = Step(ref state, Gone(playing) with { Looks = true }, poll, 30_000);
            check(looks.Calls.Count == 0 && later.Calls.Count == 0 && state is { DrawWaitUntil: null, Print: "A" },
                "rules: a preview waiting for its body while a look reload of its own runs sets no deadline and doesn't end [Review Focus 5]");
        }

        // (g) The build's job is told once its play ran (played or refused) or the preview ended, for every reason, the give-up included: it
        // keeps the animation service busy until then, as the old 2 s wait did, never longer than the 10 s (Review Focus 4).
        {
            var state = job;
            var played = Step(ref state, Seen(building), built, 1000);
            state = job;
            var refused = Step(ref state, Seen(building), built, 1000, (PlaybackAct.Play, Answer.No, "The character is not drawn."));
            state = job with { BuildEpoch = 4 };
            var other = Step(ref state, Seen(building), built, 1000);
            check(Told(played, true) && Told(refused, false) && Told(other, false),
                "rules: the build's job is told when its play ran (played or refused), and when the preview it built for ended before [Review Focus 4]");
            // The play the wait put off, refused or thrown once the character shows: the preview ends with the refusal's text or the throw's,
            // its job told once, the mod down with the redraw the build owes (ruling 2026-11-27).
            foreach (var (answer, text) in new[] { (Answer.No, "The GPose target changed. Press Preview again."), (Answer.Threw, "The playback is disposed.") })
            {
                state = job;
                Step(ref state, Back(building), built, 1000);
                var late = Step(ref state, Seen(building), poll, 1100, (PlaybackAct.Play, answer, text));
                check(late.Calls is ["Publish", "Play@StartPreview(3182 E 201 body)", "BuildDone", ..] && Told(late, false) &&
                      late.Orders.Single(order => order.Act == PlaybackAct.BuildDone).Text == text &&
                      late.Calls[^1] == "StopMod@StopAndRedraw()" && state is { Print: null, Actor: null, BuildOwed: null, MemberStarted: false } &&
                      state.PreviewError == text,
                    $"rules: a build whose play waited for the character and was {(answer == Answer.No ? "refused" : "thrown")} ends the preview with its text, " +
                    "its job told once, the mod down with its redraw [ruling 2026-11-27]");
                // Its job then ends well (told it didn't play, it fails nothing): the status keeps the text, which shows once the job is gone.
                var endedWell = Step(ref state, Seen(building) with { Building = false, ModUp = false, ModBusy = true }, poll, 1200);
                check(state is { Job: false, Print: null } && state.PreviewError == text && !Plays(endedWell),
                    $"rules: a build {(answer == Answer.No ? "refused" : "thrown")} keeps the refusal's text once its job ended well [ruling 2026-11-27]");
            }
            // The job's own play, right after its redraw on a shown character, thrown (a disposed playback): the throw is answered, not thrown
            // into the job, and the preview ends as a refused one; Poll then finds the job ended well.
            {
                state = job;
                var hands = new FakeHands(Seen(building), extra with { Now = 1000 });
                hands.Answers.Enqueue((Answer.Ok, null));
                hands.Answers.Enqueue((Answer.Threw, "The playback is disposed."));
                var threw = false;
                try { PlaybackRunner.Run(ref state, hands, built, rows); }
                catch (InvalidOperationException) { threw = true; }
                // Thrown into the job, the job fails with it.
                var failed = new FakeHands(Seen(building) with { Building = false }, extra with { Now = 1100, BuildFailed = threw ? "The playback is disposed." : null });
                PlaybackRunner.Run(ref state, failed, poll, rows);
                check(!threw && Told(hands, false) && hands.Orders.Single(order => order.Act == PlaybackAct.BuildDone).Text == "The playback is disposed." &&
                      hands.Calls[^1] == "StopMod@StopAndRedraw()" &&
                      state is { Print: null, Actor: null, Job: false, MemberStarted: false, PreviewError: "The playback is disposed." },
                    "rules: a build whose own play throws right after its redraw ends the preview with the throw's text, its job told once and why, " +
                    "the mod down with its redraw [ruling 2026-11-27; review F1]");
            }
            (string Why, PlaybackEvent Happened)[] ends =
            [
                ("Stop", new PlaybackEvent(Kind.Stop)), ("the loader's stop", new PlaybackEvent(Kind.Stop, Flag: true)),
                ("the actor gone", new PlaybackEvent(Kind.ActorGone)), ("Live turned on", new PlaybackEvent(Kind.LiveOn)),
            ];
            foreach (var (why, happened) in ends)
            {
                state = job;
                Step(ref state, Gone(building), built, 1000);
                var ended = Step(ref state, Gone(building), happened, 1100);
                check(Told(ended, false) && state.BuildOwed == null && !Plays(ended),
                    $"rules: a build waiting for the character is told when {why} ends the preview [Review Focus 4]");
            }
            state = job;
            Step(ref state, Gone(building), built, 1000);
            var noActor = Step(ref state, Gone(building) with { Actor = null }, poll, 1100, (PlaybackAct.Play, Answer.No, PlaybackRules.PreviewNoActor));
            check(Told(noActor, false) && state is { BuildOwed: null, Print: null, PreviewError: PlaybackRules.PreviewNoActor },
                "rules: a build waiting for the character with no actor any more (GPose left) plays, refused, its job is told at once and the preview " +
                "ends with why [Review Focus 4; ruling 2026-11-27]");
            state = job;
            Step(ref state, Gone(building), built, 1000);
            var cancelled = Step(ref state, Gone(building) with { Building = false }, poll, 1100);
            check(!Plays(cancelled) && state is { BuildOwed: null, DrawWaitUntil: null, Job: false },
                "rules: a build whose job ended (cancelled) while its play waited owes it no more [read]");
        }

        // (h) A look reload's job ends once its step after the redraw ran on a shown character, before Live plays the clip again (Live waits
        // while that job runs): the one wait never waits on another.
        {
            var redrawn = own with { LiveStarted = false, LiveRedrawn = true };
            var reloading = Seen(playing) with { Looks = true, LooksLive = true };
            var state = redrawn;
            var after = Step(ref state, reloading, reloaded, 1000);
            var waits = Step(ref state, reloading, live, 1016);
            var plays = Step(ref state, Seen(playing), live, 1033);
            check(after.Calls.SequenceEqual(["ReloadDone"]) && waits.Calls.Count == 0 && plays.Calls is ["Play@LiveOwnFile(3182 A 201 body)", ..],
                "rules: a look reload's job under Live on the clip's own file ends once its step ran on a shown character, before Live plays the clip " +
                "again [Review Focus 4; cell 7]");
            state = redrawn;
            var notYet = Step(ref state, Back(playing) with { Looks = true, LooksLive = true }, reloaded, 1000);
            var owedThen = state.ReloadOwed;
            var shown = Step(ref state, reloading, poll, 1100);
            check(notYet.Calls.Count == 0 && owedThen && shown.Calls.SequenceEqual(["ReloadDone"]) && !state.ReloadOwed,
                "rules: a look reload's step that finds the character not shown waits for it, then its job ends, from the per-frame step [slow redraw; cell 7]");
            state = preview;
            var previewNotYet = Step(ref state, Back(playing) with { Looks = true }, reloaded, 1000);
            var previewShown = Step(ref state, Seen(playing) with { Looks = true }, poll, 1100);
            check(previewNotYet.Calls.Count == 0 && previewShown.Calls.SequenceEqual(["Play@AfterReload(3182 A 201 body)", "ReloadDone"]),
                "rules: a look reload under a preview plays the clip again from 0 once the character shows, then its job ends [slow redraw; cell 7]");
        }

        // A character hidden in GPose (Brio, Ktisis) never shows, though its body came back: at the deadline a target drawn and not shown goes
        // on as if it showed, with no note and no end; only one not drawn gives up.
        {
            var state = preview;
            Step(ref state, Gone(playing), poll, 1000);
            Step(ref state, Back(playing), poll, 1016);
            var replay = Step(ref state, Back(playing), poll, 11_020);
            check(replay.Calls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body)"]) && state is { Print: "A", PreviewError: null, DrawWaitUntil: null },
                "rules: a preview's character drawn and not shown at the deadline plays again as if it showed, no note [hidden character]");
            state = job;
            Step(ref state, Back(building), built, 1000);
            var play = Step(ref state, Back(building), poll, 11_001);
            check(play.Calls.SequenceEqual(["Publish", "Play@StartPreview(3182 E 201 body)", "LearnProps", "BuildDone"]) && state is { Print: "E", PreviewError: null },
                "rules: a build whose character is drawn and not shown at the deadline plays, no note [hidden character]");
            state = preview;
            Step(ref state, Back(playing) with { Looks = true }, reloaded, 1000);
            var step = Step(ref state, Back(playing) with { Looks = true }, poll, 11_001);
            check(step.Calls.SequenceEqual(["Play@AfterReload(3182 A 201 body)", "ReloadDone"]) && state is { Print: "A", PreviewError: null },
                "rules: a look reload whose character is drawn and not shown at the deadline plays the clip again, no note [hidden character]");
            state = own;
            Step(ref state, Gone(playing), live, 1000);
            var start = Step(ref state, Back(playing), live, 11_001);
            check(start.Calls is ["Play@LiveOwnFile(3182 A 201 body)", ..] && state is { LiveWanted: true, LiveError: null },
                "rules: Live whose character is drawn and not shown at the deadline starts again, no note [hidden character]");
        }

        // A look reload (our redraw, which plays the clip again from 0) supersedes a play owed after a redraw from outside: no second play,
        // and no seek back to the old frame after it.
        {
            var state = preview with { Away = 48, Again = 1.6f, RepeatArmed = false };
            var calls = new List<string>();
            calls.AddRange(Step(ref state, Back(playing), new PlaybackEvent(Kind.BeforeReload, Epoch: 4), 1000).Calls);
            var cleared = state is { Away: null, Again: null };
            calls.AddRange(Step(ref state, Seen(playing) with { Looks = true }, poll, 1016).Calls);
            calls.AddRange(Step(ref state, Seen(playing) with { Looks = true }, reloaded, 1033).Calls);
            calls.AddRange(Step(ref state, playing, poll, 1050).Calls);
            check(cleared && calls.Count(call => call.StartsWith("Play@", StringComparison.Ordinal)) == 1 && calls.Contains("Play@AfterReload(3182 A 201 body)") &&
                  !calls.Any(call => call.StartsWith("Seek@", StringComparison.Ordinal)),
                "rules: a look reload drops a play owed after a redraw from outside: the clip plays once, from 0, and seeks back to no old frame [cell 7]");
        }

        // Live turned on over a built preview that owes its play after a redraw from outside takes that play over: played once, from the frame.
        {
            var state = preview with { Away = 48, RepeatArmed = false };
            var calls = new List<string>();
            calls.AddRange(Step(ref state, Back(playing), new PlaybackEvent(Kind.LiveOn), 1000).Calls);
            var taken = state is { LiveWanted: true, LiveRedrawn: true, Away: 48 };
            calls.AddRange(Step(ref state, Seen(playing), live, 1016).Calls);
            calls.AddRange(Step(ref state, playing, poll, 1033).Calls);
            check(taken && calls.Count(call => call.StartsWith("Play@", StringComparison.Ordinal)) == 1 && calls.Contains("Play@LiveOverPreview(3182 A 201 body)") &&
                  calls.Contains("Seek@AfterRedraw(1.6 A)"),
                "rules: Live on over a preview that owes its play after a redraw takes the play over: once, from the frame it was on [Q2/5.6]");
        }

        // No deadline counts while a stop's or a look reload's job runs: one set before is cleared, and the wait starts afresh after it.
        {
            var state = default(PlaybackState) with { Timeline = 3182, Loop = true, LiveWanted = true, LooksEpoch = 4 };
            Step(ref state, Gone(idle), live, 1000);
            Step(ref state, Gone(idle) with { Stopping = true }, live, 5000);
            var clearedThen = state.DrawWaitUntil == null;
            var after = Step(ref state, Gone(idle), live, 20_000);
            check(clearedThen && after.Calls.Count == 0 && state is { LiveWanted: true, DrawWaitUntil: 30_000 },
                "rules: a deadline set before a stop began is cleared while it runs, and the wait starts afresh once it ended [Review Focus 5]");
        }

        // Live on the clip's own file through a look reload, Poll and Update.Live stepped in turn each frame as the shell steps them: once the
        // reload's step is owed to the rules its wait and deadline are the one wait, which Live's own wait keeps; the reload's job counts as
        // running (Looks) until it is told.
        foreach (var (body, what) in new[] { (Back(playing), "hidden (drawn, never shown)"), (Gone(playing), "not drawn"), (Seen(playing), "shown") })
        {
            var state = own with { LiveStarted = false, LiveRedrawn = true };
            long? endedAt = null, playedAt = null;
            var deadlines = new List<long?>();
            for (long now = 1000; now <= 23_000 && playedAt == null && state.LiveWanted; now += 250)
            {
                // The job's task ends a moment after it is told (its continuation runs asynchronously): Looks reads false from the next frame.
                foreach (var happened in now == 1000 ? new[] { reloaded, live } : new[] { poll, live })
                {
                    var looks = endedAt == null || endedAt == now;
                    var hands = Step(ref state, body with { Looks = looks, LooksLive = looks }, happened, now);
                    if (hands.Calls.Contains("ReloadDone"))
                        endedAt ??= now;
                    if (Plays(hands))
                        playedAt ??= now;
                    if (state.ReloadOwed)
                        deadlines.Add(state.DrawWaitUntil);
                }
            }
            var ok = what switch
            {
                "shown" => endedAt == 1000 && playedAt == 1250 && deadlines.Count == 0,
                "not drawn" => endedAt is >= 11_000 and < 11_500 && playedAt == null && state is { LiveWanted: false, LiveError: PlaybackRules.CharacterGone },
                _ => endedAt is >= 11_000 and < 11_500 && playedAt != null && deadlines.Count > 0 && deadlines.All(until => until == 11_000) && state.LiveWanted,
            };
            check(ok, $"rules: Live through a look reload, the character {what}: the reload's wait keeps its deadline against Live's own, so it ends " +
                $"(reload ended {endedAt?.ToString() ?? "never"}, Live played {playedAt?.ToString() ?? "never"}) [review F1]");
        }

        // Every exit of a preview's wait for its body clears the deadline: a later look reload's step doesn't find it expired.
        foreach (var (exit, what) in new[] { (Gone(playing) with { Active = false }, "the playback ended meanwhile"), (Gone(playing) with { Timeline = 13 }, "another play") })
        {
            var state = preview;
            Step(ref state, Gone(playing), poll, 1000);
            Step(ref state, Gone(playing), poll, 1016);
            Step(ref state, exit, poll, 1100);
            var cleared = state is { Away: null, DrawWaitUntil: null };
            var reload = Step(ref state, Gone(playing) with { Looks = true }, reloaded, 20_000);
            check(cleared && !reload.Calls.Contains("ReloadDone") && state is { ReloadOwed: true, PreviewError: null },
                $"rules: a preview's wait ended by {what} clears its deadline, so a later look reload waits afresh [review F3]");
        }
    }

    /// <summary>
    /// A paused clip after a redraw, from outside or a look reload's, under Preview or Live, comes back paused at the clip time it was paused
    /// at (the playback's held time, the facts' HeldSeconds), not at the playhead's frame (cells 6, 8); its play pauses in its own call, so no
    /// frame plays it and no Pause follows (881's blip); the newest redraw's held time replaces an older hold (ruling D); the playhead goes to
    /// the held time's frame after the hold. Each frame is a step of its own, through the runner and the rules' own Step; each check's text
    /// ends with its source in brackets. The clip was paused at 1.523 s with the playhead on frame 45 (1.5 s): the held time's frame is 46.
    /// A preview plays A (3182) on actor 201; Live plays the clip's own B (3184) there, or runs over the built preview C.
    /// </summary>
    private static void Held(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null, Followed: true);
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        var paused = playing with { Paused = true, HeldSeconds = 1.523f };
        var livePlaying = playing with { Timeline = 3184, Display = true };
        var livePaused = paused with { Timeline = 3184, Display = true };
        PlaybackFacts Gone(PlaybackFacts facts) => facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        PlaybackFacts Back(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true };
        PlaybackFacts Seen(PlaybackFacts facts) => Back(facts) with { Shown = true };
        // The display let go, the character shown again: Live's start.
        PlaybackFacts Undisplayed(PlaybackFacts facts) => Seen(facts) with { Display = false };
        var extra = new PlaybackExtra(1000, "A", 201, false, false, false, false, null, 45, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, LooksEpoch = 4 };
        var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, LooksEpoch = 4 };
        var over = own with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
        var poll = new PlaybackEvent(Kind.Poll);
        var live = new PlaybackEvent(Kind.Live);
        var sync = new PlaybackEvent(Kind.SyncHold);
        var end = new PlaybackEvent(Kind.SyncEnd);
        var beforeReload = new PlaybackEvent(Kind.BeforeReload, Epoch: 4);
        var afterReload = new PlaybackEvent(Kind.AfterReload, Epoch: 4);

        // The frames in order, each stepped on its facts: the calls of all of them (an order that isn't a call as its act's name), and the orders.
        (List<string> Calls, List<PlaybackOrder> Orders) Frames(ref PlaybackState state, PlaybackExtra given, params (PlaybackFacts Facts, PlaybackEvent Happened)[] frames)
        {
            var calls = new List<string>();
            var orders = new List<PlaybackOrder>();
            foreach (var (facts, happened) in frames)
            {
                var hands = new FakeHands(facts, given);
                PlaybackRunner.Run(ref state, hands, happened, rows);
                calls.AddRange(hands.Calls);
                orders.AddRange(hands.Orders);
            }
            return (calls, orders);
        }
        static int Count(List<string> calls, string name) => calls.Count(call => call.StartsWith(name + "@", StringComparison.Ordinal));
        // One play, paused at the held time in its own call: no Pause and no seek after it.
        static bool OnePausedPlay(List<string> calls, List<PlaybackOrder> orders, string play) =>
            Count(calls, "Play") == 1 && calls.Contains(play) && Count(calls, "Pause") == 0 && Count(calls, "Seek") == 0 &&
            orders.Single(order => order.Act == PlaybackAct.Play) is { Flag: true, Seconds: 1.523f };
        // The playhead goes to the held time's frame after the play, and the frame sought with it (the paused mirror seeks nothing then).
        static bool PlayheadAfter(List<PlaybackOrder> orders, int frame)
        {
            var play = orders.FindIndex(order => order.Act == PlaybackAct.Play);
            var after = orders.Skip(play + 1).ToList();
            return play >= 0 && after.Where(order => order.Act == PlaybackAct.Playhead).ToArray() is [{ Frame: var moved, Flag: false }] && moved == frame &&
                   after.Where(order => order.Act == PlaybackAct.Sought).ToArray() is [{ Frame: var sought }] && sought == frame;
        }

        // (a) Live paused through a redraw from outside, on the clip's own file and over a built preview: at the held clip time, the playhead on
        // its frame after the play (e); the frames after it play nothing more.
        foreach (var (start, print, site, where) in new[] { (own, "B", PlaybackSites.LiveOwnFile, "on the clip's own file"),
                     (over, "C", PlaybackSites.LiveOverPreview, "over a built preview") })
        {
            var state = start;
            var (calls, orders) = Frames(ref state, extra with { Played = print }, (Gone(livePaused), live), (Undisplayed(livePaused), live), (livePaused, poll),
                (livePaused, sync), (livePaused, end), (livePaused, live));
            check(OnePausedPlay(calls, orders, $"Play@{site}(3184 {print} 201 body paused=1.523)") && state is { ReloadHold: null, LiveStarted: true },
                $"rules: paused Live {where} through a redraw from outside comes back paused at the clip time it was paused at, not the playhead's frame [cell 6]");
            check(PlayheadAfter(orders, 46), $"rules: paused Live {where} through a redraw from outside: the playhead goes to the held time's frame after the hold [cell 6; e]");
        }

        // (b) A look reload under a paused preview, under paused Live on the clip's own file and over a built preview: at the held clip time, not
        // the frame last sought; its job ends after the play.
        {
            var state = preview;
            var reloading = paused with { Looks = true };
            var (calls, orders) = Frames(ref state, extra, (paused, beforeReload), (Gone(reloading), poll), (Back(reloading), poll), (Seen(reloading), afterReload),
                (paused, sync), (paused, end), (paused, poll));
            check(OnePausedPlay(calls, orders, "Play@AfterReload(3182 A 201 body paused=1.523)") && calls[^1] == "ReloadDone" && PlayheadAfter(orders, 46) &&
                  state is { ReloadHold: null, MemberStarted: true },
                "rules: a look reload under a paused preview plays the clip again paused at the clip time it was paused at, the playhead on its frame after " +
                "it, and its job ends [cell 8; e]");
        }
        {
            var state = own;
            var reloading = livePaused with { Looks = true, LooksLive = true, Display = false };
            var (calls, orders) = Frames(ref state, extra with { Played = "B" }, (livePaused, beforeReload), (Gone(reloading), live), (Seen(reloading), afterReload),
                (Undisplayed(livePaused), live), (livePaused, sync), (livePaused, end));
            check(OnePausedPlay(calls, orders, "Play@LiveOwnFile(3184 B 201 body paused=1.523)") && PlayheadAfter(orders, 46) &&
                  calls.IndexOf("ReloadDone") < calls.IndexOf("Play@LiveOwnFile(3184 B 201 body paused=1.523)") && state is { ReloadHold: null, LiveStarted: true },
                "rules: a look reload under paused Live on the clip's own file: Live plays the clip again paused at the clip time it was paused at, once the " +
                "reload's job ended [cell 8; e]");
        }
        {
            var state = over;
            var reloading = livePaused with { Looks = true, LooksLive = true, Display = false };
            var (calls, orders) = Frames(ref state, extra with { Played = "C" }, (livePaused, beforeReload), (Gone(reloading), live), (Seen(reloading), afterReload),
                (Undisplayed(livePaused), live), (livePaused, sync), (livePaused, end));
            check(OnePausedPlay(calls, orders, "Play@AfterReload(3184 C 201 body paused=1.523)") && PlayheadAfter(orders, 46) && state is { ReloadHold: null, LiveStarted: true },
                "rules: a look reload under paused Live over a built preview: the preview plays again paused at the clip time it was paused at, then Live's " +
                "display [cell 8; e]");
        }

        // (c) A paused preview through a redraw from outside: one play that pauses in its own call (asked: a refused one ends the playback), no
        // Pause in its answer, no seek back once the clip binds; the playhead on the held time's frame.
        {
            var state = preview;
            var (calls, orders) = Frames(ref state, extra, (Gone(paused), poll), (Back(paused), poll), (Seen(paused), poll), (paused, poll), (paused, sync),
                (paused, end), (paused, poll));
            check(OnePausedPlay(calls, orders, "Play@AfterRedraw(3182 A 201 body paused=1.523)") && PlayheadAfter(orders, 46) &&
                  orders.Single(order => order.Act == PlaybackAct.Play) is { Asks: true, Owned: true, OnActor: true } && state is { Away: null, Again: null },
                "rules: a paused preview through a redraw from outside plays again paused at the clip time it was paused at in its one play: no Pause after " +
                "it and no seek back, so no frame plays it [881; cell 6; e]");
        }
        // A pause that read no held time (its clip not bound yet), or a recording made before the fact: the frame's own time. Live and a look
        // reload take the playhead's and the frame last sought's, a preview the frame the redraw took the clip at.
        {
            var state = own;
            var (calls, _) = Frames(ref state, extra with { Played = "B" }, (Gone(livePaused with { HeldSeconds = null }), live), (Undisplayed(livePaused with { HeldSeconds = null }), live));
            var looked = preview;
            var (reloadCalls, _) = Frames(ref looked, extra with { Sought = 30 }, (paused with { HeldSeconds = null }, beforeReload),
                (Seen(paused with { HeldSeconds = null }), afterReload));
            var redrawn = preview;
            var (redrawCalls, _) = Frames(ref redrawn, extra, (Gone(paused with { HeldSeconds = null }), poll), (Seen(paused with { HeldSeconds = null }), poll));
            check(calls.Contains("Play@LiveOwnFile(3184 B 201 body paused=1.5)") && reloadCalls.Contains("Play@AfterReload(3182 A 201 body paused=1)") &&
                  redrawCalls.Contains("Play@AfterRedraw(3182 A 201 body paused=1.5)"),
                "rules: a paused clip with no held time comes back paused at its frame's time: the playhead's, the frame last sought's, the frame the redraw " +
                "took it at [cells 6, 8; read]");
        }
        // The paused mirror's late pause is gone: an older hold (as a recording holds it) on a clip whose control shows pauses nothing.
        {
            var state = preview with { ReloadHold = 45 };
            var (calls, _) = Frames(ref state, extra, (playing, sync));
            check(calls.Count == 0 && state.ReloadHold == 45, "rules: the sync no longer pauses a clip played again: its play paused it [881]");
        }

        // (d) The newest redraw's held time replaces an older hold, on the clip's own file and over a built preview alike: an older one (as a
        // recording holds it) goes, and a second redraw after a step comes back at the newer held time; a playing clip's redraw leaves none.
        foreach (var (start, print, site, where) in new[] { (own, "B", PlaybackSites.LiveOwnFile, "on the clip's own file"),
                     (over, "C", PlaybackSites.LiveOverPreview, "over a built preview") })
        {
            var state = start with { ReloadHold = 12 };
            var stepped = livePaused with { HeldSeconds = 0.5f, Clip = clip with { Playhead = 15, Sought = 15 } };
            var (calls, orders) = Frames(ref state, extra with { Played = print }, (Gone(livePaused), live), (Undisplayed(livePaused), live), (stepped, live),
                (Gone(stepped), live), (Undisplayed(stepped), live));
            var plays = calls.Where(call => call.StartsWith("Play@", StringComparison.Ordinal)).ToArray();
            check(plays.SequenceEqual([$"Play@{site}(3184 {print} 201 body paused=1.523)", $"Play@{site}(3184 {print} 201 body paused=0.5)"]) &&
                  orders.Where(order => order.Act == PlaybackAct.Playhead).Select(order => order.Frame).SequenceEqual([46, 15]) && state.ReloadHold == null,
                $"rules: Live {where}: the newest redraw's held clip time replaces an older hold, and the playhead follows each [D; cell 6]");
            var replaced = start with { ReloadHold = 12 };
            Frames(ref replaced, extra with { Played = print }, (Gone(livePlaying), live), (Undisplayed(livePlaying), live));
            check(replaced.ReloadHold == null, $"rules: Live {where}: a playing clip's redraw replaces an older hold with none [D]");
        }
        {
            var state = preview;
            var stepped = paused with { HeldSeconds = 0.5f, Clip = clip with { Playhead = 15, Sought = 15 } };
            var (calls, _) = Frames(ref state, extra, (Gone(paused), poll), (Seen(paused), poll), (stepped, poll), (Gone(stepped), poll), (Seen(stepped), poll));
            check(calls.Where(call => call.StartsWith("Play@", StringComparison.Ordinal))
                    .SequenceEqual(["Play@AfterRedraw(3182 A 201 body paused=1.523)", "Play@AfterRedraw(3182 A 201 body paused=0.5)"]),
                "rules: a paused preview through a second redraw after a step comes back at the newer held clip time [D; cell 6]");
        }

        // (f) Guards. A playing clip through a redraw or a look reload plays as before: Live from the frame it was on (the seek back), its frame
        // sought none; a look reload from 0.
        {
            var state = own;
            var (calls, orders) = Frames(ref state, extra with { Played = "B" }, (Gone(livePlaying), live), (Undisplayed(livePlaying), live), (livePlaying, poll));
            var looked = preview;
            var (reloadCalls, _) = Frames(ref looked, extra, (playing, beforeReload), (Seen(playing with { Looks = true }), afterReload));
            check(calls.Contains("Play@LiveOwnFile(3184 B 201 body)") && calls.Contains("Seek@AfterRedraw(1.5 B)") && Count(calls, "Pause") == 0 &&
                  orders.Single(order => order.Act == PlaybackAct.Play) is { Flag: false } && orders.Any(order => order.Act == PlaybackAct.Sought && order.Frame == -1) &&
                  !orders.Any(order => order.Act == PlaybackAct.Playhead) && reloadCalls.SequenceEqual(["OweRedraw", "Play@AfterReload(3182 A 201 body)", "ReloadDone"]),
                "rules: a playing clip through a redraw goes on from its frame, and through a look reload plays from 0, as before: no pause, no playhead moved " +
                "[Q2/5.6; cell 7]");
        }
        // A paused clip in the play group: the group puts it on the shared frame. Live's start and a look reload play it as before (not paused);
        // a preview's play again after a redraw pauses as before, at the held time, and moves no playhead (the group's mirror holds it).
        {
            var grouped = livePaused with { Grouped = true };
            var state = own;
            var (calls, orders) = Frames(ref state, extra with { Played = "B" }, (Gone(grouped), live), (Undisplayed(grouped), live));
            var looked = preview;
            var groupedPreview = paused with { Grouped = true };
            var (reloadCalls, reloadOrders) = Frames(ref looked, extra, (groupedPreview, beforeReload), (Seen(groupedPreview with { Looks = true }), afterReload));
            var redrawn = preview;
            var (redrawCalls, redrawOrders) = Frames(ref redrawn, extra, (Gone(groupedPreview), poll), (Seen(groupedPreview), poll), (groupedPreview, poll));
            check(calls.Contains("Play@LiveOwnFile(3184 B 201 body)") && reloadCalls.Contains("Play@AfterReload(3182 A 201 body)") &&
                  redrawCalls.SequenceEqual(["Play@AfterRedraw(3182 A 201 body paused=1.523)"]) &&
                  !orders.Concat(reloadOrders).Concat(redrawOrders).Any(order => order.Act == PlaybackAct.Playhead),
                "rules: a paused clip in the play group is put on the shared frame by the group: Live's start and a look reload play it, a preview's play " +
                "again pauses at the held time, and no playhead moves [call 9; guard]");
        }

        // Let go of while its play again is still owed and the body is back (the loader's stop of a preview, Live ending with its clip playing on):
        // the one play, the playback's, paused at the held clip time in its own call, no Pause after it.
        {
            var owed = Back(paused) with { Shown = true };
            var state = preview with { Away = 45 };
            var (calls, orders) = Frames(ref state, extra, (owed, new PlaybackEvent(Kind.Stop, Flag: true)));
            var redrawn = own with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 };
            var (liveCalls, liveOrders) = Frames(ref redrawn, extra with { Played = "B" }, (owed with { Timeline = 3184 }, new PlaybackEvent(Kind.EndLive, Flag: true)));
            check(calls.Contains("Play@Stop(3182 A 201 body paused=1.523)") && liveCalls.Contains("Play@StopLive(3184 B 201 body paused=1.523)") &&
                  Count(calls, "Pause") + Count(liveCalls, "Pause") == 0 &&
                  orders.Concat(liveOrders).Where(order => order.Act == PlaybackAct.Play).All(order => order is { Owned: false, OnActor: true, Flag: true, Seconds: 1.523f }),
                "rules: a paused clip let go of while its play again is owed plays once, the playback's, paused at its held clip time in that play [cell 6; 881]");
        }

        // A paused replay through the trace as the shell writes it: its play's call reads back, writes back as read, and replays with nothing
        // inferred (no recording holds one yet: the scenarios recorded again will).
        {
            long now = 0;
            var box = new Box { State = preview };
            var trace = new PlaybackTrace(() => now, () => box.State.Shown(Stand), stood: true);
            foreach (var (facts, at) in new[] { (Gone(paused), 1000L), (Back(paused), 1016L), (Seen(paused), 1032L), (paused, 1048L) })
            {
                now = at;
                var hands = new FakeHands(facts, extra with { Now = at }) { Notes = trace };
                using (trace.Enter("Poll", () => facts))
                    PlaybackRunner.Run(ref box.State, hands, poll);
            }
            var dump = trace.Dump();
            var (start, lines) = PlaybackTrace.Read(dump);
            var (wrong, _) = ReplayLines(start, lines);
            check(dump.Contains("Play@AfterRedraw(3182 A 201 body paused=1.523)", StringComparison.Ordinal) && PlaybackTrace.Dump(start, lines) == dump && wrong == null,
                $"rules: a paused replay's play written into the trace reads back, writes back as read and replays with nothing inferred [cell 6; 881]{(wrong == null ? "" : $" ({wrong})")}");
        }
    }

    /// <summary>
    /// Phase 3 Task 7. Cell 9 (the user's ruling 2026-11-25, the play group is told of every restart): every play of the target sets the
    /// group's started mark, but the group's own play again (it would answer its own order); the mark is set in the step that plays, so the
    /// group, which updates after every workspace's own update, takes it the same frame (Review Focus 3). Review F1: one redraw has one
    /// deadline. Review F4: a pause while the seek back after a redraw is still owed holds at the frame it goes back to.
    /// </summary>
    private static void Restarts(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null, Followed: true);
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        var paused = playing with { Paused = true, HeldSeconds = 1.523f };
        var stopped = playing with { Active = false, Control = false, AtEnd = null };
        var livePlaying = playing with { Timeline = 3184, Display = true };
        PlaybackFacts Gone(PlaybackFacts facts) => facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        PlaybackFacts Back(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true };
        PlaybackFacts Seen(PlaybackFacts facts) => Back(facts) with { Shown = true };
        // Drawn and never shown (hidden in GPose), Live's display let go.
        PlaybackFacts Hidden(PlaybackFacts facts) => Back(facts) with { Display = false };
        var extra = new PlaybackExtra(1000, "A", 201, false, false, false, false, null, 45, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, LooksEpoch = 4 };
        var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, LooksEpoch = 4 };
        var over = own with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
        var poll = new PlaybackEvent(Kind.Poll);
        var live = new PlaybackEvent(Kind.Live);
        static int First(List<string> calls, string name) => calls.FindIndex(call => call.StartsWith(name, StringComparison.Ordinal));

        // The frames in order, each stepped on its facts at its clock: the calls of all of them, and the started mark after each.
        (List<string> Calls, List<bool> Started) Frames(ref PlaybackState state, PlaybackExtra given, params (PlaybackFacts Facts, PlaybackEvent Happened, long Now)[] frames)
        {
            var calls = new List<string>();
            var started = new List<bool>();
            foreach (var (facts, happened, now) in frames)
            {
                var hands = new FakeHands(facts, given with { Now = now });
                PlaybackRunner.Run(ref state, hands, happened, rows);
                calls.AddRange(hands.Calls);
                started.Add(state.MemberStarted);
            }
            return (calls, started);
        }

        // Every play of the target marks it started, in the step that plays: the toggle's, back to the start's, a clip's play again at its end.
        {
            var toggled = preview;
            var (toggleCalls, toggleStarted) = Frames(ref toggled, extra, (stopped, new PlaybackEvent(Kind.PlayToggled), 1000));
            var replayed = preview;
            var (replayCalls, replayStarted) = Frames(ref replayed, extra, (playing, new PlaybackEvent(Kind.BackToStart), 1000));
            var ended = preview with { Loop = false, RepeatArmed = true };
            var (endCalls, endStarted) = Frames(ref ended, extra, (playing with { AtEnd = true }, new PlaybackEvent(Kind.SyncEnd), 1000));
            check(toggleCalls.Contains("Play@TogglePlay(3182 A 201 body)") && toggleStarted is [true] &&
                  replayCalls.Contains("Play@Replay(3182 A 201 body)") && replayStarted is [true] &&
                  endCalls.Contains("Play@Replay(3182 A 201 body)") && endStarted is [true],
                "rules: the toggle's play, back to the start's and a clip's play again at its end tell the play group it started [cell 9]");
        }
        // The rules' replay after a redraw from outside, playing and paused.
        {
            var redrawn = preview;
            var (calls, started) = Frames(ref redrawn, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016));
            var pausedRedrawn = preview;
            var (pausedCalls, pausedStarted) = Frames(ref pausedRedrawn, extra, (Gone(paused), poll, 1000), (Seen(paused), poll, 1016));
            check(calls.Contains("Play@AfterRedraw(3182 A 201 body)") && started is [false, true] &&
                  pausedCalls.Contains("Play@AfterRedraw(3182 A 201 body paused=1.523)") && pausedStarted is [false, true],
                "rules: the rules' replay after a redraw from outside, playing or paused, tells the play group it started [cell 9]");
        }
        // Live's play after a redraw, on the clip's own file and over a built preview: marked once its display started, in the same entry.
        {
            var ownFile = own;
            var (ownCalls, ownStarted) = Frames(ref ownFile, extra with { Played = "B" }, (Gone(livePlaying), live, 1000), (Seen(livePlaying) with { Display = false }, live, 1016));
            var overPreview = over;
            var (overCalls, overStarted) = Frames(ref overPreview, extra with { Played = "C" }, (Gone(livePlaying), live, 1000), (Seen(livePlaying) with { Display = false }, live, 1016));
            check(ownCalls.Contains("Play@LiveOwnFile(3184 B 201 body)") && ownStarted is [false, true] &&
                  overCalls.Contains("Play@LiveOverPreview(3184 C 201 body)") && overStarted is [false, true],
                "rules: Live's play after a redraw, on the clip's own file and over a built preview, tells the play group it started [cell 9]");
        }
        // The play let go of while its play again after a redraw is owed: the loader's stop of a preview, Live ending with its clip playing on.
        {
            var owed = Seen(playing);
            var stopping = preview with { Away = 45 };
            var (stopCalls, stopStarted) = Frames(ref stopping, extra, (owed, new PlaybackEvent(Kind.Stop, Flag: true), 1000));
            var ending = own with { LiveStarted = false, LiveRedrawn = true, DrawWaitUntil = 11_000 };
            var (endCalls, endStarted) = Frames(ref ending, extra with { Played = "B" }, (owed with { Timeline = 3184 }, new PlaybackEvent(Kind.EndLive, Flag: true), 1000));
            check(stopCalls.Contains("Play@Stop(3182 A 201 body)") && stopStarted is [true] && endCalls.Contains("Play@StopLive(3184 B 201 body)") && endStarted is [true],
                "rules: a clip let go of while its play again after a redraw is owed tells the play group it started with that play [cell 9]");
        }
        // The group's own play again sets no mark: it would answer its own order.
        {
            var grouped = preview;
            var (calls, started) = Frames(ref grouped, extra, (playing with { Grouped = true }, new PlaybackEvent(Kind.GroupPlayAgain), 1000));
            check(calls.Contains("Play@PlayAgain(3182 A 201 body)") && started is [false],
                "rules: the play group's own play again leaves the started mark unset [cell 9; call 8]");
        }
        // Cell 9's case split: how each play marks the clip for the play group. From frame 0: Play, Live's first play; back onto the shared
        // frame: the rules' replay after a redraw, Live's play after one, a play let go of while owed; no play: Live over a preview that plays.
        {
            var toggled = preview;
            Frames(ref toggled, extra, (stopped, new PlaybackEvent(Kind.PlayToggled), 1000));
            var redrawn = preview;
            Frames(ref redrawn, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016));
            var ownFile = own;
            Frames(ref ownFile, extra with { Played = "B" }, (Gone(livePlaying), live, 1000), (Seen(livePlaying) with { Display = false }, live, 1016));
            var first = own with { LiveStarted = false };
            Frames(ref first, extra with { Played = "B" }, (Seen(livePlaying) with { Display = false }, live, 1000));
            var onPlaying = over with { LiveStarted = false };
            Frames(ref onPlaying, extra with { Played = "C" }, (livePlaying with { Display = false }, live, 1000));
            var stopping = preview with { Away = 45 };
            Frames(ref stopping, extra, (Seen(playing), new PlaybackEvent(Kind.Stop, Flag: true), 1000));
            check(toggled.Taken == GroupStart.FromStart && first.Taken == GroupStart.FromStart && redrawn.Taken == GroupStart.ToFrame &&
                  ownFile.Taken == GroupStart.ToFrame && stopping.Taken == GroupStart.ToFrame && onPlaying.Taken == GroupStart.NoPlay,
                $"rules: a play from frame 0, a replay after a redraw and a start with no play tell the play group apart [cell 9] " +
                $"({toggled.Taken} {first.Taken} {redrawn.Taken} {ownFile.Taken} {stopping.Taken} {onPlaying.Taken})");

            // A look reload under a preview: in the play group it goes back onto the shared frame too, as Live's on the clip's own file does.
            var reloaded = preview;
            var (reloadCalls, _) = Frames(ref reloaded, extra, (playing, new PlaybackEvent(Kind.BeforeReload, Epoch: 4), 1000),
                (Seen(playing with { Looks = true }), new PlaybackEvent(Kind.AfterReload, Epoch: 4), 1016));
            check(reloadCalls.Contains("Play@AfterReload(3182 A 201 body)") && reloaded.Taken == GroupStart.ToFrame,
                $"rules: a look reload under a preview tells the play group to put the clip back onto the shared frame ({reloaded.Taken}) [cell 9, user 2026-11-26]");

            // Under Live over a built preview too (review M2): the reload's play put the build back onto the shared frame, so Live's display
            // starting again after it is no start, whether the group took the reload's mark before that start or after it. The group never
            // reads a start with no play or from frame 0, which would play every member again from frame 0.
            GroupStart[] Takes(ref PlaybackState state, params (PlaybackFacts Facts, PlaybackEvent Happened, long Now)[] frames)
            {
                var taken = new GroupStart[frames.Length];
                for (var at = 0; at < frames.Length; at++)
                {
                    Frames(ref state, extra with { Played = "C" }, frames[at]);
                    taken[at] = state.Taken;
                }
                return taken;
            }
            var inGroup = livePlaying with { Grouped = true };
            var undisplayed = inGroup with { Display = false };
            var reloadFrames = new[]
            {
                (inGroup, new PlaybackEvent(Kind.BeforeReload, Epoch: 4), 1000L),
                (Seen(inGroup with { Looks = true }) with { Display = false }, new PlaybackEvent(Kind.AfterReload, Epoch: 4), 1016L),
            };
            var takenFirst = over;
            var takenFirstMarks = Takes(ref takenFirst, [.. reloadFrames, (undisplayed, new PlaybackEvent(Kind.TookStarted), 1032), (undisplayed, live, 1048)]);
            var startedFirst = over;
            var startedFirstMarks = Takes(ref startedFirst, [.. reloadFrames, (undisplayed, live, 1032), (undisplayed, new PlaybackEvent(Kind.TookStarted), 1048)]);
            check(takenFirstMarks.SequenceEqual([GroupStart.None, GroupStart.ToFrame, GroupStart.None, GroupStart.None]) &&
                  startedFirstMarks.SequenceEqual([GroupStart.None, GroupStart.ToFrame, GroupStart.ToFrame, GroupStart.None]) &&
                  takenFirst is { LiveStarted: true, MemberStarted: false } && startedFirst is { LiveStarted: true, MemberStarted: false },
                $"rules: a look reload under Live over a built preview puts the clip back onto the shared frame, Live's display starting again after it no " +
                $"start, the group taking the reload's mark before or after it [review M2, user 2026-11-26] " +
                $"({string.Join(" ", takenFirstMarks)}; {string.Join(" ", startedFirstMarks)})");

            // The reload's play refused (the playback ended with it): Live plays the build again, and that play is the reload's, back onto the
            // shared frame too, not a start from frame 0 that plays the others again.
            var refusedReload = over;
            var refusedMarks = Takes(ref refusedReload, [.. reloadFrames, (inGroup with { Active = false, Control = false, AtEnd = null, Display = false }, live, 1032)]);
            check(refusedMarks[^1] == GroupStart.ToFrame && refusedReload.LiveStarted,
                $"rules: Live's play again after a look reload whose play was refused, over a built preview, goes back onto the shared frame [review M2, user 2026-11-26] " +
                $"({string.Join(" ", refusedMarks)})");
            // Live still coming on over the preview when the reload ran (its display not started yet): its first start restarts every member,
            // as Live coming on over a preview that plays does [cell 9].
            var comingOn = over with { LiveStarted = false };
            var comingOnMarks = Takes(ref comingOn, [.. reloadFrames, (undisplayed, live, 1032)]);
            check(comingOnMarks[^1] == GroupStart.NoPlay && comingOn.LiveStarted,
                $"rules: Live coming on over a built preview through a look reload still starts with no play of its own [cell 9; review M2] ({string.Join(" ", comingOnMarks)})");
            check(takenFirst is { LiveReloaded: false } && startedFirst is { LiveReloaded: false } && refusedReload is { LiveReloaded: false } &&
                  (default(PlaybackState) with { LiveWanted = true, LiveReloaded = true }).Shown(Stand).Text() == "live livereloaded" &&
                  PlaybackState.From(TraceState.Parse("live livereloaded"), 0) is { LiveWanted: true, LiveReloaded: true },
                "rules: the reload's play under Live over a built preview is forgotten once Live starts again, and shows in the trace and reads back [review M2]");

            // Through the group: the member the rules replayed after a redraw beside one that plays on. No play again for either, the shared
            // time goes on, and the replayed one is put on it once its control reads.
            var calls = new List<string>();
            var group = new TimelinePlayGroup();
            var mine = new RulesMember("you", calls, preview, playing) { TimeSeconds = 3 };
            var hers = new RulesMember("partnerOne", calls, preview, playing) { TimeSeconds = 3 };
            group.Add(mine);
            group.Add(hers);
            group.Update();
            group.Update();
            calls.Clear();
            hers.State = redrawn;
            hers.TimeSeconds = null;
            mine.TimeSeconds = 3.5f;
            group.Update();
            mine.TimeSeconds = 3.52f;
            hers.TimeSeconds = 0;
            group.Update();
            check(calls.SequenceEqual(["partnerOne seek 3.52"]) && group.SharedSeconds == 3.52f && !hers.State.MemberStarted,
                $"rules and play group: a clip the rules replayed after a redraw goes onto the shared frame, the other plays on untouched [cell 9; Q2; a] ({string.Join(", ", calls)})");

            // The group owns that frame: Live played again in the group keeps no frame of its own to go back to (the seek back ran after the
            // group's play again in run 1c's mod-off-partner-live).
            var grouped = own;
            Frames(ref grouped, extra with { Played = "B" }, (Gone(livePlaying), live, 1000), (Seen(livePlaying with { Grouped = true }) with { Display = false }, live, 1016));
            check(grouped is { LiveStarted: true, Again: null } && grouped.Taken == GroupStart.ToFrame,
                "rules: Live played again after a redraw in the play group keeps no frame to seek back to: the group puts it on the shared frame [cell 9; Q2]");
            var owing = preview with { Again = 1.5f };
            var (owingCalls, _) = Frames(ref owing, extra, (playing with { Grouped = true }, poll, 1000));
            check(First(owingCalls, "Seek@") < 0 && owing.Again == null,
                "rules: a seek back still owed when the clip is in the play group is dropped: the group puts it on the shared frame [cell 9; Q2]");
        }
        // The group's update comes after every workspace's own in the window's framework update (TimelineWindow: each workspace's Tick, its
        // Poll then its Update, then the group's Update): the replay the rules play in Poll is marked in that step, the sync after it keeps
        // the mark, and the group's take the same frame finds it and clears it.
        {
            var state = preview;
            var (_, started) = Frames(ref state, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016), (Seen(playing), new PlaybackEvent(Kind.SyncEnd), 1016),
                (Seen(playing), new PlaybackEvent(Kind.TookStarted), 1016));
            check(started is [false, true, true, false],
                "rules: the group takes a replay in its own frame: marked in the step that plays, taken by the group's update that frame [RF3]");
        }

        // F1: a look reload under Live on a character drawn and never shown (hidden in GPose), on the clip's own file and over a built preview.
        // The reload's wait goes on at its 10 s deadline, and Live's start after it goes on once the reload's files are in, not after another
        // 10 s; a redraw after that waits anew.
        foreach (var (start, print, play, where) in new[] { (own, "B", "Play@LiveOwnFile(3184 B 201 body)", "on the clip's own file"),
                     (over, "C", "Play@AfterReload(3184 C 201 body)", "over a built preview") })
        {
            var state = start;
            var reloading = livePlaying with { Looks = true, LooksLive = true, Display = false };
            var (calls, _) = Frames(ref state, extra with { Played = print },
                (livePlaying, new PlaybackEvent(Kind.BeforeReload, Epoch: 4), 1000), (Gone(reloading), live, 1016),
                (Hidden(reloading), new PlaybackEvent(Kind.AfterReload, Epoch: 4), 1032), (Hidden(reloading), live, 1048),
                (Hidden(reloading), poll, 11_040), (Hidden(reloading), live, 11_056), (Hidden(livePlaying), live, 11_072));
            check(calls.Where(call => call.StartsWith("Play@", StringComparison.Ordinal)).SequenceEqual([play]) && calls.Contains("ReloadDone") &&
                  state is { LiveStarted: true, DrawWaitUntil: null, PastDeadline: true },
                $"rules: one redraw has one deadline: Live {where}, after a look reload whose wait went on at its deadline, starts without waiting 10 s again [F1]");
            check(state.Taken == GroupStart.ToFrame,
                $"rules: Live {where}, after a look reload whose step Poll made once the character was waited for, goes back onto the shared frame ({state.Taken}) [review M2]");
            var (again, _) = Frames(ref state, extra with { Played = print }, (Gone(livePlaying), live, 11_100), (Hidden(livePlaying), live, 11_200));
            check(First(again, "Play@") < 0 && state is { LiveStarted: false, DrawWaitUntil: not null, PastDeadline: false },
                $"rules: Live {where}: a redraw after that waits for the character with a deadline of its own [F1; guard]");
        }
        check((default(PlaybackState) with { PastDeadline = true }).Shown(Stand).Text() == "pastdeadline" &&
              PlaybackState.From(TraceState.Parse("print=A pastdeadline started"), 0) is { PastDeadline: true, MemberStarted: true },
            "rules: a wait gone on at its deadline shows in the trace and reads back [F1]");

        // F4: a pause in the frame the replayed clip's control binds read about 0.03 s into the held time, and the next Poll took that for the
        // user's frame and dropped the seek back. A pause while the seek back is owed holds at the frame it goes back to; a step still wins.
        {
            var bound = Seen(playing) with { Control = true, AtEnd = false };
            var state = preview;
            var (calls, _) = Frames(ref state, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016), (bound, new PlaybackEvent(Kind.PlayToggled), 1020),
                (bound with { Paused = true, HeldSeconds = 0.03f }, poll, 1032));
            var pause = calls.IndexOf("Pause@TogglePlay(sounds)");
            check(pause >= 0 && calls.IndexOf("Seek@AfterRedraw(1.5 A)") == pause + 1 && calls.Skip(pause + 2).Take(2).SequenceEqual(["Playhead", "Sought"]) &&
                  calls.Count(call => call.StartsWith("Seek@", StringComparison.Ordinal)) == 1 && state.Again == null,
                "rules: a pause in the frame the replayed clip binds, while the seek back after a redraw is owed, holds at the frame it goes back to, " +
                "the playhead with it, not the bound control's fresh time [F4]");
            var unbound = preview;
            var (unboundCalls, _) = Frames(ref unbound, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016), (Seen(playing), new PlaybackEvent(Kind.PlayToggled), 1020),
                (bound with { Paused = true }, poll, 1032));
            check(unboundCalls.SkipWhile(call => call != "Pause@TogglePlay(sounds)").SequenceEqual(["Pause@TogglePlay(sounds)", "Seek@AfterRedraw(1.5 A)"]) && unbound.Again == null,
                "rules: a pause before the replayed clip binds reads no time: the seek back comes once it binds [F4; guard]");
            var stepped = preview;
            var (stepCalls, _) = Frames(ref stepped, extra, (Gone(playing), poll, 1000), (Seen(playing), poll, 1016), (Seen(playing), new PlaybackEvent(Kind.StepPause), 1020),
                (bound with { Paused = true, HeldSeconds = 0.8f }, poll, 1032));
            check(stepCalls.Contains("Pause@PauseForStep(sounds)") && First(stepCalls, "Seek@") < 0 && stepped.Again == null,
                "rules: a step while the seek back after a redraw is owed still wins: no seek back [F4; guard]");
        }
    }

    // The Body and Start doors' rows one recording's Update.Live lines reach, replayed through Live's gates.
    private static HashSet<string> DoorRows(string file)
    {
        var (_, start, entries) = Recordings().Single(recording => recording.Name == file);
        return DoorRows(file, start, entries, MarksOf(1, file));
    }

    // The same, on any recording: a marked line's rows are left out (the recording doesn't show what its replay decides).
    private static HashSet<string> DoorRows(string file, TraceState? start, ImmutableArray<TraceEntry> entries, IReadOnlyDictionary<int, Mark> marks)
    {
        var rows = new HashSet<string>(StringComparer.Ordinal);
        var before = start ?? default;
        for (var i = 0; i < entries.Length; i++)
        {
            var line = entries[i];
            if (line.Name == "Update.Live" && !marks.ContainsKey(i + 3))
            {
                var reached = new HashSet<string>(StringComparer.Ordinal);
                Replay(file, line, before, false, reached);
                rows.UnionWith(reached.Where(row => row.StartsWith("body: ", StringComparison.Ordinal) || row.StartsWith("live start: ", StringComparison.Ordinal)));
            }
            if (line.State is { } after)
                before = after;
        }
        return rows;
    }

    // Every line of every recording has an entry kind; the lines of the decided entries replay with the recorded calls and state.
    private static void Replays(Action<bool, string> check, ICollection<string> rows)
    {
        var recordings = Recordings();
        check(recordings.Count > 0, "rules: the recorded traces are there to replay");
        foreach (var (name, start, entries) in recordings)
        {
            var wrong = ReplaysEach(name, start, entries, MarksOf(1, name), rows);
            check(wrong == null, $"rules: every line of {name} has an entry kind, and the decided ones replay as recorded{(wrong == null ? "" : $" ({wrong})")}");
        }
    }

    /// <summary>
    /// One version 1 recording's lines, each replayed from the state recorded before it: an unmarked decided line as recorded, a marked
    /// one otherwise. Gives the first line that doesn't (or a mark that names no line), and adds the rows the unmarked lines reach.
    /// </summary>
    private static string? ReplaysEach(string file, TraceState? start, ImmutableArray<TraceEntry> entries, IReadOnlyDictionary<int, Mark> marks,
        ICollection<string> rows)
    {
        if (Unnamed(marks, entries) is { } unnamed)
            return unnamed;
        var before = start ?? default;
        for (var i = 0; i < entries.Length; i++)
        {
            var line = entries[i];
            if (!Workers.Contains(line.Name) && !ShellOnly.Contains(line.Name))
            {
                if (!Events.ContainsKey(line.Name))
                    return $"line {i + 3}: no entry kind for {line.Name}";
                Mark? mark = marks.TryGetValue(i + 3, out var found) ? found : null;
                var (calls, after) = Replay(file, line, before, Reloads(line, before, i + 1 < entries.Length ? entries[i + 1] : null),
                    mark == null ? rows : new HashSet<string>(StringComparer.Ordinal));
                if (Decided.Contains(line.Name) && Verdict(i, line, calls, after, mark) is { } wrong)
                    return wrong;
            }
            if (line.State is { } state)
                before = state;
        }
        return null;
    }

    // A version 1 line's replay against the line: null when an unmarked line made its calls and left its state, or a marked one didn't;
    // else why.
    private static string? Verdict(int i, TraceEntry line, IReadOnlyList<string> calls, PlaybackState after, Mark? mark)
    {
        var got = calls.Where(call => call.Contains('@')).ToArray();
        var want = line.Calls.Where(call => !Mirror(call) && !Marked(call)).ToArray();
        var same = got.SequenceEqual(want) && (line.State is not { } recorded || after.Shown(Stand) == recorded);
        if (mark is { } marked)
            return same ? $"line {i + 3} ({line.Ms} {line.Name}, {marked.Ruling}): superseded but unchanged: the ruling didn't reach it" : null;
        return same ? null : $"line {i + 3} ({line.Ms} {line.Name}): {string.Join("; ", got)} | {after.Shown(Stand).Text()}";
    }

    // The marks of one recording, by line number.
    private static Dictionary<int, Mark> MarksOf(int folder, string file) =>
        Superseded.Where(mark => mark.Key.Folder == FolderName(folder) && mark.Key.File == file).ToDictionary(mark => mark.Key.Line, mark => mark.Value);

    // The folders by number, as Recordings reads them: Traces holds version 1, Traces2 and Traces3 version 2.
    private static string FolderName(int folder) => folder switch
    {
        2 => "Traces2",
        3 => "Traces3",
        _ => "Traces",
    };

    /// <summary>
    /// The first mark that names no line of the recording: no line at its number, another time or entry name there, a line no replay
    /// steps (version 1: an entry the rules don't step; version 2: a worker's or a loose line), or in version 2 a line inside its entry.
    /// Null when each names one.
    /// </summary>
    private static string? Unnamed(IReadOnlyDictionary<int, Mark> marks, ImmutableArray<TraceEntry> entries)
    {
        foreach (var (number, mark) in marks.OrderBy(mark => mark.Key))
        {
            var at = number - 3;
            var named = at >= 0 && at < entries.Length && entries[at] is var line && line.Ms == mark.Ms && line.Name == mark.Name &&
                        (line.Version == 2
                            ? !line.Place.Continues && line.Name is not (PlaybackTrace.Worker or PlaybackTrace.Loose)
                            : Events.ContainsKey(line.Name));
            if (!named)
                return $"line {number} ({mark.Ms} {mark.Name}, {mark.Ruling}): the mark names no line";
        }
        return null;
    }

    // Every mark names a line of a recording there is: a mark on a file no replay reads would never be checked.
    private static void Marks(Action<bool, string> check)
    {
        string? wrong = null;
        foreach (var group in Superseded.GroupBy(mark => (mark.Key.Folder, mark.Key.File)))
        {
            var folder = group.Key.Folder switch
            {
                "Traces" => 1,
                "Traces2" => 2,
                "Traces3" => 3,
                _ => 0,
            };
            var recording = folder == 0 ? default : Recordings(folder).FirstOrDefault(found => found.Name == group.Key.File);
            wrong ??= recording.Name == null
                ? $"{group.Key.Folder}/{group.Key.File}: the mark names no recording"
                : Unnamed(MarksOf(folder, group.Key.File), recording.Entries) is { } unnamed ? $"{group.Key.Folder}/{group.Key.File} {unnamed}" : null;
        }
        check(wrong == null, $"rules: every superseded mark names a line of a recording ({Superseded.Count} marks){(wrong == null ? "" : $" ({wrong})")}");
    }

    /// <summary>
    /// One recorded line, replayed: the state before it (the line before's, or the start line), its facts, the events its entry
    /// steps with their payloads, the extras taken from the line. Returns the calls made and the state after.
    /// </summary>
    private static (IReadOnlyList<string> Calls, PlaybackState After) Replay(string file, TraceEntry line, TraceState before, bool reloads,
        ICollection<string> rows) =>
        Replay(file, line, PlaybackState.From(before, line.Ms), before, reloads, rows);

    /// <summary>
    /// One recorded line, replayed from <paramref name="from"/> (Whole carries it from the line before; the others seed it from that line's
    /// state). The state is held in a box: an order the shell carries out by calling its own method (StartWaiting) steps the rules again on
    /// the same state, as StartPreview does inside Poll.
    /// </summary>
    private static (IReadOnlyList<string> Calls, PlaybackState After) Replay(string file, TraceEntry line, PlaybackState from, TraceState before, bool reloads,
        ICollection<string> rows, PlaybackTrace? notes = null)
    {
        var box = new Box { State = from };
        var hands = Hands(file, line, before, notes);
        hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, rows);
        foreach (var kind in Events[line.Name])
        {
            if (Happened(kind, line, box.State, before, reloads) is not { } happened)
                continue;
            PlaybackRunner.Run(ref box.State, hands, happened, rows);
        }
        return (hands.Calls, box.State);
    }

    // The hands a line replays with: its facts, its extras, the calls the table says were refused, the content side ready for a preview
    // when the line's state gains the job and refusing it else, and a look reload's first call as the line has it (its file count is the
    // content side's); with a trace, the steps noted into it.
    private static FakeHands Hands(string file, TraceEntry line, TraceState before, PlaybackTrace? notes = null)
    {
        var hands = new FakeHands(line.Facts ?? PlaybackFacts.Unknown, Extras(line, before))
        {
            Refuse = Refused.TryGetValue((file, line.Ms), out var refused) ? [.. refused] : [],
            LookCall = line.Calls.FirstOrDefault(call => call.StartsWith($"ShowMod@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal) ||
                                                          call.StartsWith($"StopMod@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal)),
            Notes = notes,
        };
        if (!(!before.Job && line.State is { Job: true }))
            hands.Given[PlaybackAct.Prepare] = (Answer.No, "?");
        return hands;
    }

    // An event with the payload the line gives (the plan's "Inputs the trace doesn't hold"): the play bar's and the replay's flag from
    // the entry's name, a seek's or a hold's seconds from the line's Seek call, a game animation's from its Play call, and the build's
    // binding, timeline, actor and face from its Play call with the loop from the line's state; the build's epoch is the state's when the
    // line played, another when it didn't. A look reload's epoch is the state's when the line shows the reload going on (Reloads),
    // another when it doesn't; Reload's redraw names the actor of the line's Redraw call. Stop keeps what plays when the entry is
    // Stop.Keep; the mod alone (StopTemporaryMod) redraws no actor: the workspace names none, and no recording has one. A preview pressed
    // (StartPreview) is never a face's: no recording has one. Update.Looks steps only what happened there: a look update's end where the
    // line's Live looks change or its error comes (ended well, Live's looks as the line has them, on the state's epoch; a fault else), and
    // the looks settled where the line makes a look reload's first call (for Live as the rules give the looks to it); null, nothing stepped.
    private static PlaybackEvent? Happened(Kind kind, TraceEntry line, in PlaybackState state, TraceState before, bool reloads)
    {
        if (kind == Kind.LooksEnded)
            return line.State is { } after && (after.LiveLooks != before.LiveLooks || after.PreviewError && !before.PreviewError)
                ? new PlaybackEvent(kind, Flag: after.LiveLooks, Epoch: state.LooksEpoch,
                    Answer: after.PreviewError && !before.PreviewError ? Answer.Threw : Answer.Ok, Text: "?")
                : null;
        if (kind == Kind.LooksSettled)
            return line.Calls.Any(call => call.Contains($"@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal))
                ? new PlaybackEvent(kind, Flag: PlaybackRules.LooksFor(state).Live)
                : null;
        var calls = line.Calls.Select(Parsed).ToArray();
        var play = calls.FirstOrDefault(call => call.Name == "Play").Args;
        var seek = calls.FirstOrDefault(call => call.Name == "Seek").Args;
        var redraw = calls.FirstOrDefault(call => call.Name == "Redraw").Args;
        static ushort Short(string text) => ushort.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        static ushort? Index(string text) => text == "-" ? null : Short(text);
        return kind switch
        {
            Kind.PlayingSet => new PlaybackEvent(kind, Flag: line.Name == "SetPlaying.On"),
            Kind.BackToStart => new PlaybackEvent(kind, Flag: line.Name == "Replay.Play"),
            Kind.GroupSeek or Kind.GroupHold => new PlaybackEvent(kind,
                Seconds: seek is [var seconds, ..] ? float.Parse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture) : 0),
            Kind.BuildPlay => play is [var timeline, var print, var actor, var face]
                ? new PlaybackEvent(kind, Epoch: state.BuildEpoch, Timeline: Short(timeline), Print: print == "-" ? "" : print, Actor: Index(actor),
                    Face: face == "face", Loop: line.State?.Loop == true)
                : new PlaybackEvent(kind, Epoch: state.BuildEpoch + 1),
            Kind.GameClip when play is [var timeline, _, var actor, var face] =>
                new PlaybackEvent(kind, Timeline: Short(timeline), Actor: Index(actor), Face: face == "face"),
            Kind.BeforeReload or Kind.AfterReload => new PlaybackEvent(kind, Epoch: reloads ? state.LooksEpoch : state.LooksEpoch + 1),
            Kind.ReloadRedraw when redraw is [var actor] => new PlaybackEvent(kind, Actor: Short(actor)),
            Kind.Stop => new PlaybackEvent(kind, Flag: line.Name == "Stop.Keep"),
            _ => new PlaybackEvent(kind),
        };
    }

    /// <summary>
    /// Whether a look reload's line shows its reload going on, not overtaken by a stop or a new preview: a call or a state change in
    /// the line, or, before the redraw, the job's redraw on the worker's line right after it (a reload under a plain preview whose
    /// clip wasn't armed calls nothing and changes nothing itself). Every recorded <c>Job.BeforeReload</c> is followed by its redraw.
    /// </summary>
    private static bool Reloads(TraceEntry line, TraceState before, TraceEntry? next) =>
        line.Calls.Length > 0 || line.State is { } after && after != before ||
        line.Name == "Job.BeforeReload" && next is { Name: PlaybackTrace.Worker } &&
        next.Calls.Any(call => call.StartsWith($"Redraw@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal));

    /// <summary>
    /// Every recording replayed whole, the proof of the phase: the state seeded once from its start line and carried by Step through
    /// every line (the epochs, the errors' texts and the deadlines with it); after each line it shows as the line's state, and the
    /// line's calls are the ones made. The jobs' lines carry nothing. Every entry the rules step is decided. A version 2 recording
    /// replays with nothing inferred (<see cref="ReplayLines"/>); the inputs below are a version 1 recording's.
    /// </summary>
    private static void Whole(Action<bool, string> check, ICollection<string> rows)
    {
        check(Events.Keys.All(Decided.Contains) && Decided.All(Events.ContainsKey), "rules: every entry the rules step is decided, and only those");
        var recordings = Recordings();
        var passed = 0;
        var later = 0;
        // Traces3's checks name their folder: its files are named as Traces2's.
        foreach (var folder in new[] { 2, 3 })
        {
            foreach (var (name, start, entries) in Recordings(folder))
            {
                later++;
                var wrong = ReplayLines(start, entries, rows, MarksOf(folder, name)).Wrong;
                if (wrong == null)
                    passed++;
                check(wrong == null, $"rules: {(folder == 2 ? "" : FolderName(folder) + "/")}{name} replays whole from its start line with nothing inferred, every step's calls and state{(wrong == null ? "" : $" ({wrong})")}");
            }
        }
        foreach (var (name, start, entries) in recordings)
        {
            var wrong = WholeLines(name, start, entries, MarksOf(1, name), rows);
            if (wrong == null)
                passed++;
            check(wrong == null, $"rules: {name} replays whole from its start line, every line's calls and state{(wrong == null ? "" : $" ({wrong})")}");
        }
        Console.WriteLine($"[INFO] rules: {passed} of {recordings.Count + later} recordings replay whole");
    }

    /// <summary>
    /// One version 1 recording replayed whole: the state seeded from its start line and carried through every line. A marked line must
    /// replay otherwise; then the state is seeded again from the state recorded after it, on the marked line's own time (<see cref="Replays"/>
    /// seeds from the same state on the next line's; both are no earlier than the line that set a deadline), with <paramref name="reseed"/>
    /// after every line that has a state. Gives the first line that replays otherwise, and adds to <paramref name="rows"/> the rows the
    /// unmarked lines reach.
    /// </summary>
    private static string? WholeLines(string file, TraceState? start, ImmutableArray<TraceEntry> entries, IReadOnlyDictionary<int, Mark> marks,
        ICollection<string>? rows, bool reseed = false)
    {
        if (Unnamed(marks, entries) is { } unnamed)
            return unnamed;
        var before = start ?? default;
        var state = PlaybackState.From(before, 0);
        for (var i = 0; i < entries.Length; i++)
        {
            var line = entries[i];
            if (Workers.Contains(line.Name))
                continue;
            if (!Events.ContainsKey(line.Name))
            {
                // The shell's own entry (the mirror) can't be carried: one that shows another state than the one carried is a line
                // this replay can't read.
                if (line.State is { } own && state.Shown(Stand) != own)
                    return $"line {i + 3} ({line.Ms} {line.Name}): a shell entry changed the state to {own.Text()}";
                if (reseed && line.State is { } shell)
                    state = PlaybackState.From(shell, line.Ms);
                continue;
            }
            Mark? mark = marks.TryGetValue(i + 3, out var found) ? found : null;
            var (calls, after) = Replay(file, line, state, before, Reloads(line, before, i + 1 < entries.Length ? entries[i + 1] : null),
                mark == null && rows != null ? rows : new HashSet<string>(StringComparer.Ordinal));
            if (Verdict(i, line, calls, after, mark) is { } wrong)
                return wrong;
            if (mark is { } marked && line.State == null)
                return $"line {i + 3} ({line.Ms} {line.Name}, {marked.Ruling}): the marked line has no state to go on from";
            state = (mark != null || reseed) && line.State is { } recorded ? PlaybackState.From(recorded, line.Ms) : after;
            if (line.State is { } shown)
                before = shown;
        }
        return null;
    }

    /// <summary>
    /// A version 2 recording replayed with nothing inferred: the state seeded once from its start line; each entry's steps of its own
    /// stepped with the events their lines hold (the epochs on the state's), the facts, extras and answers their lines hold, through
    /// <see cref="LineHands"/>; a line without a step leaves the state as it was. A marked entry (<paramref name="marks"/>, by its first
    /// line) must replay otherwise; then the state is seeded again for the next entry from the one recorded after it (its last line of its
    /// own level that has one: a run inside a run's line can come last), on the rules' clock its steps were given (with
    /// <paramref name="reseed"/>, before every entry). Gives the first line that replays otherwise, and for each entry its name, the calls
    /// its steps made and the state after it; the rows the unmarked entries reach go into <paramref name="rows"/>.
    /// </summary>
    private static (string? Wrong, List<(string Name, List<string> Calls, TraceState State)> Entries) ReplayLines(TraceState? start,
        ImmutableArray<TraceEntry> lines, ICollection<string>? rows = null, IReadOnlyDictionary<int, Mark>? marks = null, bool reseed = false)
    {
        marks ??= NoMarks;
        if (Unnamed(marks, lines) is { } unnamed)
            return (unnamed, []);
        var box = new Box { State = PlaybackState.From(start ?? default, 0) };
        var hands = new LineHands(lines, box, rows);
        var entries = new List<(string Name, List<string> Calls, TraceState State)>();
        // The state recorded after the last entry and the latest rules' clock a step was given: what a re-seed starts from.
        var recorded = start ?? default;
        long clock = 0;
        var at = 0;
        while (at < lines.Length && hands.Wrong == null)
        {
            var end = at + 1;
            while (end < lines.Length && lines[end].Place.Continues)
                end++;
            Mark? mark = marks.TryGetValue(at + 3, out var found) ? found : null;
            hands.Begin(at, end, mark == null ? rows : null);
            if (lines[at].Name is not (PlaybackTrace.Worker or PlaybackTrace.Loose))
            {
                try
                {
                    while (hands.Cursor < end && hands.Wrong == null)
                    {
                        var line = lines[hands.Cursor];
                        if (line.Step is not { } step)
                        {
                            // The entry's own line: its calls are the shell's, and the rules' state stays as it was.
                            if (line.State is { } own && box.State.Shown(Stand) != own)
                                hands.Fail($"line {hands.Cursor + 3} ({line.Ms} {line.Name}): the entry's own line changed the state to {own.Text()}");
                            hands.Cursor++;
                            continue;
                        }
                        if (line.Place.Depth != 0 || step.Event.Kind == Kind.Answered)
                        {
                            hands.Fail($"line {hands.Cursor + 3} ({line.Ms} {line.Name}): no step before it in its entry ran it");
                            break;
                        }
                        PlaybackRunner.Run(ref box.State, hands, PlaybackStepText.Absolute(step.Event, box.State), hands.Rows);
                    }
                }
                catch (Exception e) { hands.Fail($"line {hands.Cursor + 3}: the replay threw {e.GetType().Name}: {e.Message}"); }
            }
            entries.Add((lines[at].Name, [.. hands.Calls], box.State.Shown(Stand)));
            for (var i = at; i < end; i++)
            {
                if (lines[i].Step is { } given)
                    clock = Math.Max(clock, given.Extra.Now);
                if (lines[i] is { Place.Depth: 0, State: { } after })
                    recorded = after;
            }
            if (mark is { } marked)
            {
                if (hands.Wrong == null)
                {
                    hands.Fail($"line {at + 3} ({lines[at].Ms} {lines[at].Name}, {marked.Ruling}): superseded but unchanged: the ruling didn't reach it");
                    break;
                }
                hands.Recover();
            }
            if (mark != null || reseed)
                box.State = PlaybackState.From(recorded, clock);
            at = end;
        }
        return (hands.Wrong, entries);
    }

    /// <summary>
    /// The re-seed loses nothing: with no marks, every recording replays whole seeded again from its recorded state at every line
    /// (version 1, on the line's time) or before every entry (version 2, on the latest rules' clock its steps were given). A re-seed
    /// drops the epochs (the events' are counted from the state's), the errors' texts (the trace shows only that one is set) and a
    /// deadline's time: it counts Live's 10 s draw wait from the re-seed's clock, never earlier than the line that set it, and no
    /// recording waited that long ("body: gave up waiting" is in RowsOnly).
    /// </summary>
    private static void Reseeded(Action<bool, string> check)
    {
        foreach (var folder in new[] { 1, 2, 3 })
        {
            var recordings = Recordings(folder);
            // A line a ruling changed decides otherwise at its own mark: seeded again after it as after any other.
            var wrong = recordings
                .Select(recording => (recording.Name, Wrong: folder == 1
                    ? WholeLines(recording.Name, recording.Start, recording.Entries, MarksOf(1, recording.Name), null, reseed: true)
                    : ReplayLines(recording.Start, recording.Entries, marks: MarksOf(folder, recording.Name), reseed: true).Wrong))
                .FirstOrDefault(replayed => replayed.Wrong != null);
            check(recordings.Count > 0 && wrong.Name == null,
                $"rules: every {(folder == 3 ? FolderName(folder) : $"version {folder}")} recording replays whole seeded again from its recorded state at every {(folder == 1 ? "line" : "entry")} " +
                $"({recordings.Count} files){(wrong.Name == null ? "" : $" ({wrong.Name} {wrong.Wrong})")}");
        }
    }

    /// <summary>
    /// A version 1 recording written again as version 2, offline: replayed as Whole replays it (its inputs inferred as there: the table
    /// "Inputs the trace doesn't hold") while a trace notes the steps through the fake hands as the shell's port and hands note them; the
    /// shell's own calls (the mirror's, the play group's inside another entry) and the workers' lines as recorded. Writes the first
    /// <paramref name="count"/> lines, and gives the state carried after them and the recorded state before the next.
    /// </summary>
    private static (string Dump, PlaybackState State, TraceState Before) Version2(string file, TraceState? start, ImmutableArray<TraceEntry> entries, int count)
    {
        long now = 0;
        var shown = start ?? default;
        var trace = new PlaybackTrace(() => now, () => shown, stood: true);
        var before = start ?? default;
        var state = PlaybackState.From(before, 0);
        var rows = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var line = entries[i];
            now = line.Ms;
            if (Workers.Contains(line.Name))
            {
                foreach (var call in line.Calls)
                    Note(trace, call, job: true);
                continue;
            }
            using (trace.Enter(line.Name, () => line.Facts))
            {
                var decided = Events.ContainsKey(line.Name);
                foreach (var call in line.Calls.Where(call => !decided || Mirror(call) || Marked(call)))
                    Note(trace, call);
                if (decided)
                {
                    (_, state) = Replay(file, line, state, before, Reloads(line, before, i + 1 < entries.Length ? entries[i + 1] : null), rows, trace);
                    shown = state.Shown(Stand);
                }
                else if (line.State is { } own)
                    shown = own;
            }
            if (line.State is { } recorded)
                before = recorded;
        }
        return (trace.Dump(), state, before);
    }

    // A recorded call made again into the trace, one the play group ordered inside another entry inside the group's scope.
    private static void Note(PlaybackTrace trace, string call, bool job = false)
    {
        var (name, site, args) = Parsed(call);
        using (Marked(call) ? trace.Enter(call[..call.IndexOf('>')], () => null) : default)
            trace.Call(name, site, string.Join(' ', args), job);
    }

    /// <summary>
    /// Every version 1 recording written again as version 2 offline (<see cref="Version2"/>), then read back and replayed from its text
    /// with nothing inferred (<see cref="ReplayLines"/>): it writes back byte for byte, decides and compares as the recording, and every
    /// entry makes the recording's calls and leaves its state.
    /// </summary>
    private static void Versions(Action<bool, string> check)
    {
        var recordings = Recordings();
        var passed = 0;
        foreach (var (name, start, entries) in recordings)
        {
            var wrong = VersionOne(name, start, entries, MarksOf(1, name));
            if (wrong == null)
                passed++;
            check(wrong == null, $"trace v2: {name} written as version 2 reads back, decides as recorded and replays with nothing inferred{(wrong == null ? "" : $" ({wrong})")}");
        }
        Console.WriteLine($"[INFO] trace v2: {passed} of {recordings.Count} recordings written as version 2 replay with nothing inferred");
    }

    /// <summary>
    /// One version 1 recording written as version 2 and checked as <see cref="Versions"/> says, up to its first marked line: from there a
    /// ruling decides otherwise than the recording, and what today's rules write there would only replay as itself. The marked line
    /// must replay otherwise, carried as Whole carries it; the lines after it are Whole's and Replays' to check, one by one.
    /// </summary>
    private static string? VersionOne(string name, TraceState? start, ImmutableArray<TraceEntry> entries, IReadOnlyDictionary<int, Mark> marks)
    {
        if (Unnamed(marks, entries) is { } unnamed)
            return unnamed;
        var first = marks.Count == 0 ? entries.Length : marks.Keys.Min() - 3;
        ImmutableArray<TraceEntry> kept = [.. entries.Take(first)];
        var recorded = PlaybackTrace.Dump(start, kept);
        var (dump, state, before) = Version2(name, start, entries, first);
        var (from, lines) = PlaybackTrace.Read(dump);
        if (!dump.StartsWith("# playback trace 2\n", StringComparison.Ordinal) || !lines.All(line => line.Version == 2))
            return "not written as version 2";
        if (PlaybackTrace.Dump(from, lines) != dump)
            return "it doesn't write back to its own text";
        if (!PlaybackTrace.Decisions(dump).SequenceEqual(PlaybackTrace.Decisions(recorded)))
            return "it decides otherwise than the recording";
        if (!Relettered(dump).SequenceEqual(Relettered(recorded)))
            return "it compares otherwise than the recording";
        var (replayed, made) = ReplayLines(from, lines);
        if ((replayed ?? Unlike(kept, made)) is { } wrong)
            return wrong;
        if (first == entries.Length)
            return null;
        var line = entries[first];
        var (calls, after) = Replay(name, line, state, before, Reloads(line, before, first + 1 < entries.Length ? entries[first + 1] : null),
            new HashSet<string>(StringComparer.Ordinal));
        return Verdict(first, line, calls, after, marks[first + 3]);
    }

    // Where a version 2 replay's entries differ from the version 1 recording's lines: the names, the decided entries' calls (but the mirror's
    // and the play group's inside another entry), the states.
    private static string? Unlike(ImmutableArray<TraceEntry> entries, List<(string Name, List<string> Calls, TraceState State)> made)
    {
        if (made.Count != entries.Length)
            return $"{made.Count} entries, the recording has {entries.Length}";
        for (var i = 0; i < entries.Length; i++)
        {
            var line = entries[i];
            var (name, calls, state) = made[i];
            if (name != line.Name)
                return $"entry {i + 1} is {name}, recorded {line.Name}";
            var want = line.Calls.Where(call => !Mirror(call) && !Marked(call)).ToArray();
            if (Events.ContainsKey(name) && !calls.SequenceEqual(want))
                return $"line {i + 3} ({line.Ms} {name}): {string.Join("; ", calls)}, recorded {string.Join("; ", want)}";
            if (line.State is { } recorded && state != recorded)
                return $"line {i + 3} ({line.Ms} {name}): left {state.Text()}, recorded {recorded.Text()}";
        }
        return null;
    }

    // The loop's steps noted into a trace through the fake hands, and a dump of them: each step its line under the entry's name, an asked
    // call's answer after it, the asked order's answer as the next step's event, and the state after each step's orders.
    private static void Noted(Action<bool, string> check)
    {
        var play = new PlaybackOrder(PlaybackAct.Play, PlaybackSites.Replay, 3184, "A", 201, Asks: true);
        var pause = new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.Pause, Flag: true, Catch: OrderCatch.Guarded);
        var resume = new PlaybackOrder(PlaybackAct.Resume, PlaybackSites.Resume);
        var target = default(PlaybackState) with { Print = "A", Timeline = 3184, Actor = 201 };
        var box = new Box();
        var trace = new PlaybackTrace(() => 40, () => box.State.Shown(Stand), stood: true);
        var hands = new FakeHands(PlaybackFacts.Unknown, new PlaybackExtra(40, "A", 201, false, false, false, false, null, -1, null, null, null))
        {
            Notes = trace,
            Refuse = ["Play@Replay(3184 A 201 body)"],
        };
        var script = new Script(_ => (target, [pause, play]), state => (state with { Loop = true }, [resume]));
        using (trace.Enter("Replay", () => PlaybackFacts.Unknown))
            PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.BackToStart), script.Step);
        var dump = trace.Dump();
        check(dump == "# playback trace 2\nstart | idle\n" +
              "40 Replay |  | BackToStart played=A actor=201 sought=-1 | print=A timeline=3184 actor=201 | Pause@Pause(sounds); Play@Replay(3184 A 201 body)=no\n" +
              "40 Replay + |  | Answered(asked=Play answer=No text) played=A actor=201 sought=-1 | print=A timeline=3184 actor=201 loop | Resume@Resume()\n",
            $"rules: the loop's steps reach the trace through the hands, a line a step with what it was given and its calls' answers ({dump.Replace("\n", "\\n")})");
        check(PlaybackTrace.Decisions(dump).SequenceEqual(["Replay: Pause@Pause(sounds)", "Replay: Play@Replay(3184 A 201 body)", "Replay: Resume@Resume()"]),
            "rules: the decisions of the noted steps leave their answers out");

        // Answers no recording has, noted through the rules and replayed from the text alone: a guarded pause that threw (written after its
        // call), and the content side refusing a preview (an asked order that logs nothing: its answer is the next step's event).
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        var shows = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, false, false, true, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        var extra = new PlaybackExtra(1000, "B", 201, false, false, false, false, null, 45, null, null, null);
        var live = default(PlaybackState) with { Print = "B", Timeline = 3182, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, BuildEpoch = 5 };
        box = new Box { State = live };
        trace = new PlaybackTrace(() => 1000, () => box.State.Shown(Stand), stood: true);
        var refusing = new FakeHands(shows, extra) { Notes = trace };
        refusing.Given[PlaybackAct.Prepare] = (Answer.No, "Another actor previews this file.");
        using (trace.Enter("StartPreview", () => shows))
            PlaybackRunner.Run(ref box.State, refusing, new PlaybackEvent(Kind.PreviewPressed));
        var throwing = new FakeHands(shows, extra) { Notes = trace };
        throwing.Answers.Enqueue((Answer.Threw, "The playback is disposed."));
        using (trace.Enter("TogglePlay", () => shows))
            PlaybackRunner.Run(ref box.State, throwing, new PlaybackEvent(Kind.PlayToggled));
        dump = trace.Dump();
        var (from, lines) = PlaybackTrace.Read(dump);
        var (wrong, made) = ReplayLines(from, lines);
        check(dump.Contains(" | Answered(asked=Prepare answer=No text) ", StringComparison.Ordinal) && dump.Contains("Pause@TogglePlay(sounds)=threw\n", StringComparison.Ordinal) &&
              wrong == null && made is [{ Name: "StartPreview", State.PreviewError: true }, { Name: "TogglePlay", Calls: ["Pause@TogglePlay(sounds)"] } paused] &&
              paused.State == box.State.Shown(Stand),
            $"rules: a call that threw and a refused asked order replay from the text with nothing inferred{(wrong == null ? "" : $" ({wrong})")}");
    }

    /// <summary>
    /// A press on a workspace in the play group, as the shell runs it: the group order's call reaches the presser too (a member of its own
    /// group), whose Group.X method opens the group's scope inside the open entry and runs the group's event on the same state, into the
    /// same trace. Each nested run is a line one level down under the group order, its calls marked; the dump writes back, decides as the
    /// version 1 line of the same calls in the order made, and replays from the text with nothing inferred.
    /// </summary>
    private static void Grouped(Action<bool, string> check)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        // A built preview playing in the play group, which plays.
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false, false,
            false, true, false, true, false, null, clip);
        var extra = new PlaybackExtra(1000, "B", 201, true, false, false, false, null, 45, null, null, null);
        // The group paused: back to the start takes the group to frame 0.
        var paused = extra with { GroupPlaying = false };
        var shown = default(PlaybackState) with { Print = "B", Timeline = 3182, Actor = 201, Loop = true };
        var facts = playing.Text();
        var state = shown.Shown(Stand).Text();

        // The play bar's press (GroupToggle: the group pauses every member), the play group to frame 0 (GroupFrame: every member paused,
        // then sought there), and to a frame past this clip's end (held there: an asked pause, then its seek).
        (string Name, string Entry, PlaybackEvent Pressed, PlaybackExtra Given, (string Scope, PlaybackEvent Happened)[] Nested, string Lines, string[] Made)[] cases =
        [
            ("the play bar's press pauses the group", "TogglePlay", new PlaybackEvent(Kind.PlayToggled), extra,
                [("Group.Pause", new PlaybackEvent(Kind.GroupPause))],
                $"1000 TogglePlay | {facts} | PlayToggled played=B actor=201 groupplaying sought=45 | {state} | \n" +
                $"1000 TogglePlay >1 | {facts} | GroupPause played=B actor=201 groupplaying sought=45 | {state} | Group.Pause>Pause@Pause(sounds)\n",
                ["Pause@Pause(sounds)"]),
            ("back to the start pauses and seeks the group", "Replay", new PlaybackEvent(Kind.BackToStart), paused,
                [("Group.Pause", new PlaybackEvent(Kind.GroupPause)), ("Group.Seek", new PlaybackEvent(Kind.GroupSeek))],
                $"1000 Replay | {facts} | BackToStart played=B actor=201 sought=45 | {state} | \n" +
                $"1000 Replay >1 | {facts} | GroupPause played=B actor=201 sought=45 | {state} | Group.Pause>Pause@Pause(sounds)\n" +
                $"1000 Replay >1 | {facts} | GroupSeek played=B actor=201 sought=45 | {state} | Group.Seek>Seek@Seek(0 B)\n",
                ["Pause@Pause(sounds)", "Seek@Seek(0 B)"]),
            ("a frame past the clip's end holds it", "Replay", new PlaybackEvent(Kind.BackToStart), paused,
                [("Group.Pause", new PlaybackEvent(Kind.GroupPause)), ("Group.Hold", new PlaybackEvent(Kind.GroupHold, Seconds: 1.5f))],
                $"1000 Replay | {facts} | BackToStart played=B actor=201 sought=45 | {state} | \n" +
                $"1000 Replay >1 | {facts} | GroupPause played=B actor=201 sought=45 | {state} | Group.Pause>Pause@Pause(sounds)\n" +
                $"1000 Replay >1 | {facts} | GroupHold(seconds=1.5) played=B actor=201 sought=45 | {state} | Group.Hold>Pause@Hold(nosounds)\n" +
                $"1000 Replay >+ | {facts} | Answered(asked=Pause answer=Ok) played=B actor=201 sought=45 | {state} | Group.Hold>Seek@Seek(1.5 B)\n",
                ["Pause@Pause(sounds)", "Pause@Hold(nosounds)", "Seek@Seek(1.5 B)"]),
        ];
        foreach (var (name, entry, pressed, given, nested, written, calls) in cases)
        {
            var box = new Box { State = shown };
            var trace = new PlaybackTrace(() => 1000, () => box.State.Shown(Stand), stood: true);
            FakeHands? hands = null;
            hands = new FakeHands(playing, given)
            {
                Notes = trace,
                // The group's call into this member: its Group.X scope, its event run on the same state with the same hands, as the shell's.
                During = order =>
                {
                    if (order.Act is not (PlaybackAct.GroupToggle or PlaybackAct.GroupPause or PlaybackAct.GroupReplay or PlaybackAct.GroupFrame))
                        return;
                    foreach (var (scope, happened) in nested)
                        using (trace.Enter(scope, () => throw new InvalidOperationException("never asked")))
                            PlaybackRunner.Run(ref box.State, hands!, happened);
                },
            };
            using (trace.Enter(entry, () => playing))
                PlaybackRunner.Run(ref box.State, hands, pressed);
            var dump = trace.Dump();
            var (from, lines) = PlaybackTrace.Read(dump);
            // Phase 1 wrote the entry as one line, the group's calls marked among the entry's others in the order they were made.
            var once = $"# playback trace 1\nstart | {state}\n1000 {entry} | {facts} | {state} | " +
                       string.Join("; ", lines.SelectMany(line => line.Calls)) + "\n";
            var (wrong, made) = ReplayLines(from, lines);
            var shaped = dump == $"# playback trace 2\nstart | {state}\n" + written && PlaybackTrace.Dump(from, lines) == dump;
            check(shaped, $"rules: grouped, {name}: the nested group runs are lines one level down under the group order, their calls marked, and write back" +
                          (shaped ? "" : $" ({dump.Replace("\n", "\\n")})"));
            check(PlaybackTrace.Decisions(dump).SequenceEqual(PlaybackTrace.Decisions(once)),
                $"rules: grouped, {name}: the decisions are the version 1 line's of the same calls");
            check(wrong == null && made is [var only] && only.Calls.SequenceEqual(calls) && only.State == box.State.Shown(Stand),
                $"rules: grouped, {name}: the dump replays from its text with nothing inferred, the group's runs where their lines name them{(wrong == null ? "" : $" ({wrong})")}");
        }

        // A step that makes a call before and after the group order: the version 1 line has them outer, group, outer, in the order made, and
        // the version 2 lines decide the same (the group's calls are marked, and the decisions leave them out). No rule orders one so today.
        {
            var box = new Box { State = shown };
            var trace = new PlaybackTrace(() => 1000, () => box.State.Shown(Stand), stood: true);
            var before = new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.TogglePlay, Flag: true, Catch: OrderCatch.Guarded);
            var after = new PlaybackOrder(PlaybackAct.Resume, PlaybackSites.TogglePlay, Catch: OrderCatch.Guarded);
            FakeHands? hands = null;
            hands = new FakeHands(playing, extra)
            {
                Notes = trace,
                During = order =>
                {
                    if (order.Act != PlaybackAct.GroupPause)
                        return;
                    using (trace.Enter("Group.Pause", () => throw new InvalidOperationException("never asked")))
                        PlaybackRunner.Run(ref box.State, hands!, new PlaybackEvent(Kind.GroupPause));
                },
            };
            PlaybackStep step = (now, seen, happened, extras, rows) => happened.Kind == Kind.PlayToggled
                ? (now, [before, new PlaybackOrder(PlaybackAct.GroupPause), after])
                : PlaybackRules.Step(now, seen, happened, extras, rows);
            using (trace.Enter("TogglePlay", () => playing))
                PlaybackRunner.Run(ref box.State, hands, new PlaybackEvent(Kind.PlayToggled), step);
            var dump = trace.Dump();
            var once = $"# playback trace 1\nstart | {state}\n1000 TogglePlay | {facts} | {state} | " +
                       "Pause@TogglePlay(sounds); Group.Pause>Pause@Pause(sounds); Resume@TogglePlay()\n";
            check(PlaybackTrace.Parse(dump) is [{ Calls: ["Pause@TogglePlay(sounds)", "Resume@TogglePlay()"] }, { Place: { Depth: 1, Under: 2 }, Calls: ["Group.Pause>Pause@Pause(sounds)"] }] &&
                  PlaybackTrace.Decisions(dump).SequenceEqual(PlaybackTrace.Decisions(once)) &&
                  PlaybackTrace.Decisions(dump).SequenceEqual(["TogglePlay: Pause@TogglePlay(sounds)", "TogglePlay: Resume@TogglePlay()"]),
                "rules: grouped, a call after the group order's nested run: the decisions keep the order made, the group's calls left out");
        }
    }

    // What a replay takes for the inputs the trace doesn't hold (the plan's "Inputs the trace doesn't hold"). From the line's own
    // outcome, so a replay proves the rest of the step and not these: the binding the game plays (the line's first Play or Seek
    // call), the workspace's actor (its first Play call), the built preview's changed length (its state). From its facts: the clip
    // is a face, a face opened on its own (a face without standalone), the frame last sought, and whether playback is available.
    // The clock is the line's time. The texts are placeholders: the trace shows only that an error is set. No recording has the
    // group playing for SetPlaying or Replay, no Live display, or a failed read: false. The build failed when the line's state gains the
    // preview error (from the state <paramref name="before"/> it); no recording has the mod's removal ending where it matters (a
    // fault): it never ended.
    private static PlaybackExtra Extras(TraceEntry line, TraceState? before = null)
    {
        var calls = line.Calls.Select(Parsed).ToArray();
        var bound = calls.FirstOrDefault(call => call.Name is "Play" or "Seek");
        var played = calls.FirstOrDefault(call => call.Name == "Play");
        var facts = line.Facts ?? PlaybackFacts.Unknown;
        return new PlaybackExtra(line.Ms, bound.Args is [_, var print, ..] ? (print == "-" ? "" : print) : null,
            played.Args is [_, _, var actor, ..] && actor != "-" ? ushort.Parse(actor, NumberStyles.None, CultureInfo.InvariantCulture) : null,
            false, false, facts.Clip?.Face == true, facts.Clip is { Face: true, Standalone: false }, line.State?.LivePreview?.Frames,
            facts.Clip?.Sought ?? -1, facts.Available ? null : "?", "?", "?",
            BuildFailed: before is { PreviewError: false } && line.State is { PreviewError: true } ? "?" : null);
    }

    // A quiet frame (after a stored line with facts, in a gap of 100 ms or more to the next): each per-frame event of a decided
    // entry, stepped on that line's facts and state one frame on, calls nothing the port logs and keeps the state.
    private static void Quiet(Action<bool, string> check)
    {
        // Live's quiet frames: the rows they reach, how many show the layers where Live runs and shows, and the first that doesn't.
        var liveRows = new HashSet<string>(StringComparer.Ordinal);
        var shown = new QuietShown();
        foreach (var (name, _, entries) in Recordings())
        {
            var wrong = QuietFrames(name, entries, MarksOf(1, name), liveRows, shown);
            check(wrong == null, $"rules: the quiet frames of {name} call nothing and keep the state{(wrong == null ? "" : $" ({wrong})")}");
        }
        check(shown.Frames > 0 && shown.Hidden == null,
            $"rules: every quiet frame where Live runs and shows gives the layers and nothing else ({shown.Frames} frames){(shown.Hidden == null ? "" : $" (not {shown.Hidden})")}");
        check(liveRows.Contains("live: waits for the match"), "rules: Live's quiet frames reach its wait for the match");
    }

    // How many quiet frames showed Live's layers, and the first where Live runs and shows that didn't.
    private sealed class QuietShown
    {
        public int Frames;
        public string? Hidden;
    }

    /// <summary>
    /// One recording's quiet frames (see <see cref="Quiet"/>); none after a marked line, whose recorded state is one the rules no longer
    /// leave on its facts. Gives the first that calls something or changes the state (or a mark that names no line).
    /// </summary>
    private static string? QuietFrames(string name, ImmutableArray<TraceEntry> entries, IReadOnlyDictionary<int, Mark> marks, ICollection<string> liveRows,
        QuietShown shown)
    {
        const long Gap = 100;
        const long Frame = 16;
        if (Unnamed(marks, entries) is { } unnamed)
            return unnamed;
        for (var i = 0; i + 1 < entries.Length; i++)
        {
            var line = entries[i];
            if (line.Facts is not { } facts || line.State is not { } recorded || entries[i + 1].Ms - line.Ms < Gap || marks.ContainsKey(i + 3))
                continue;
            foreach (var (entry, kind, clip) in PerFrame)
            {
                if (!Decided.Contains(entry) || clip && facts.Clip == null)
                    continue;
                var state = PlaybackState.From(recorded, line.Ms);
                var hands = new FakeHands(facts, Extras(line with { Calls = [] }) with { Now = line.Ms + Frame });
                PlaybackRunner.Run(ref state, hands, new PlaybackEvent(kind), kind == Kind.Live ? liveRows : null);
                if (hands.Calls.Any(call => call.Contains('@')) || state.Shown(Stand) != recorded)
                    return $"{kind} after line {i + 3} ({line.Ms} {line.Name}): {string.Join("; ", hands.Calls)} | {state.Shown(Stand).Text()}";
                // Live started, its display up on the target drawn, the clip matched and read as it is, nothing busy or changed: shown.
                if (kind == Kind.Live && recorded is { LiveWanted: true, LiveStarted: true } &&
                    facts is { Available: true, TargetDrawn: true, Display: true, Clip: { Match: ClipMatch.Matched, Key: ReadKey.Same, Decoded: true,
                        NewMotion: false, Busy: false, FileChanged: false, Standalone: false } })
                {
                    if (hands.Calls.SequenceEqual(["ShowLayers"]))
                        shown.Frames++;
                    else
                        shown.Hidden ??= $"after line {i + 3} of {name} ({line.Ms} {line.Name}): {string.Join("; ", hands.Calls)}";
                }
            }
        }
        return null;
    }

    // A recording written for the marks: Live toggled on over the clip's own file on actor 202, played again by the play group, toggled
    // off; as version 1 (lines 3 to 8) and as version 2 (the same steps a line each, the play group's at line 10, the toggle off at 11).
    private const string MarkClip = "clip(match=Matched key=Same decoded newmotion playhead=8 sought=8 clipline=3124 bound=A clipbound=A filebound=A)";
    private const string MarkShown = "available actor=202 drawn shown target active timeline=3124 control end=0 display";

    private const string MarkedOnce =
        "# playback trace 1\nstart | timeline=3124\n" +
        "0 ToggleLive | available actor=202 drawn shown target " + MarkClip + " | timeline=3124 live | \n" +
        "1 Update.Live | available actor=202 drawn shown target " + MarkClip + " | print=A timeline=3124 actor=202 live livestarted started | " +
        "Play@LiveOwnFile(3124 A 202 body); StartDisplay@StartDisplay(202 A)\n" +
        "1 Update.Looks | " + MarkShown + " clip(match=Matched key=Same decoded playhead=8 sought=-1 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "print=A timeline=3124 actor=202 live livestarted started | \n" +
        "18 Group.TakeStarted | " + MarkShown + " clip(match=Matched key=Same decoded playhead=1 sought=1 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "print=A timeline=3124 actor=202 live livestarted | \n" +
        "51 Group.PlayAgain | " + MarkShown + " grouped clip(match=Matched key=Same decoded playhead=2 sought=2 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "print=A timeline=3124 actor=202 live livestarted | Play@PlayAgain(3124 A 202 body)\n" +
        "1634 ToggleLive | " + MarkShown + " grouped clip(match=Matched key=Same decoded playhead=44 sought=44 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "timeline=3124 | StopDisplay@StopLive(); StopPlayback@StopLive()\n";

    private const string MarkedTwice =
        "# playback trace 2\nstart | timeline=3124\n" +
        "0 ToggleLive | available actor=202 drawn shown target " + MarkClip + " | LiveToggled actor=202 sought=8 displayerror=- | timeline=3124 | \n" +
        "0 ToggleLive + | available actor=202 drawn shown target " + MarkClip + " | Answered(asked=ForgetStale answer=Ok) actor=202 sought=-1 displayerror=- | " +
        "timeline=3124 live | \n" +
        "1 Update.Live | available actor=202 drawn shown target " + MarkClip + " | Live now=0 actor=202 sought=8 displayerror=- | timeline=3124 live | " +
        "Play@LiveOwnFile(3124 A 202 body)\n" +
        "1 Update.Live + | available actor=202 drawn shown target active timeline=3124 " + MarkClip + " | Answered(asked=Play answer=Ok) now=0 actor=202 " +
        "sought=8 displayerror=- | print=A timeline=3124 actor=202 live | StartDisplay@StartDisplay(202 A)\n" +
        "1 Update.Live + | " + MarkShown + " clip(match=Matched key=Same decoded playhead=8 sought=-1 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "Answered(asked=StartDisplay answer=Ok) now=0 actor=202 sought=-1 displayerror=- | print=A timeline=3124 actor=202 live livestarted started | \n" +
        "1 Update.Looks | " + MarkShown + " clip(match=Matched key=Same decoded playhead=8 sought=-1 clipline=3124 bound=A clipbound=A filebound=A) | - | " +
        "print=A timeline=3124 actor=202 live livestarted started | \n" +
        "18 Group.TakeStarted | " + MarkShown + " clip(match=Matched key=Same decoded playhead=1 sought=1 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "TookStarted now=16 played=A actor=202 sought=1 displayerror=- | print=A timeline=3124 actor=202 live livestarted | \n" +
        "68 Group.PlayAgain | " + MarkShown + " grouped clip(match=Matched key=Same decoded playhead=2 sought=2 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "GroupPlayAgain now=78 played=A actor=202 groupplaying sought=2 displayerror=- | print=A timeline=3124 actor=202 live livestarted | Play@PlayAgain(3124 A 202 body)\n" +
        "1368 ToggleLive | " + MarkShown + " grouped clip(match=Matched key=Same decoded playhead=38 sought=38 clipline=3124 bound=A clipbound=A filebound=A) | " +
        "LiveToggled now=1375 played=A actor=202 groupplaying sought=38 displayerror=- | timeline=3124 | StopDisplay@StopLive(); StopPlayback@StopLive()\n";

    /// <summary>
    /// The marks on a written recording, through each check that replays recorded lines: a ruling stands in as a call the recording holds
    /// on the play group's line and the rules don't make, and on the toggle's after it. A marked line that replays otherwise passes and
    /// the replay goes on from its recorded state; a marked line that replays as recorded fails; an unmarked line after a marked one that
    /// replays otherwise fails; a mark that names no line fails. Versions checks up to the first mark, the quiet frames skip a marked line's,
    /// and a marked line's rows count neither for the door rows nor for the rows the replays reach.
    /// </summary>
    /// <summary>
    /// Phase 3 Task 9, cell 14: a save's job, the preview's removal it took ended, starts once that stop's redraw has ended (the character
    /// drawn again), on the one wait's deadline (10 s, then the note, the save going ahead), keeps waiting through a Stop, and starts at the
    /// window's close; a stop that redrew nothing lets it start at once. And review R-F2: an outside play's end of Live on every actor takes Live's return over a build with it,
    /// a waiting preview's too. Each frame is a step of its own; each check's text ends with its source in brackets.
    /// </summary>
    private static void Saved(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, true, false, false, false, false, 30, 30, false, 3182,
            "A", "A", "A", null);
        // After the save's stop: nothing plays, no mod up, the clip busy (the save runs); the character away, back but not shown, or shown.
        var shown = new PlaybackFacts(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        var gone = shown with { Available = false, Drawn = false, Shown = false, TargetDrawn = false };
        var back = shown with { Shown = false };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, -1, null, null, null);
        var stopped = default(PlaybackState) with { Timeline = 3182, Loop = true, BuildEpoch = 3, LooksEpoch = 5 };
        var redrawn = new PlaybackEvent(Kind.SaveWait, Flag: true);
        var poll = new PlaybackEvent(Kind.Poll);
        FakeHands Step(ref PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, long now)
        {
            var hands = new FakeHands(facts, extra with { Now = now });
            PlaybackRunner.Run(ref state, hands, happened, rows);
            return hands;
        }
        static int Told(FakeHands hands) => hands.Orders.Count(order => order.Act == PlaybackAct.SaveDone);
        static bool Plays(FakeHands hands) => hands.Calls.Any(call => call.StartsWith("Play@", StringComparison.Ordinal));

        // The save's start owed until the character shows shows in the trace and reads back.
        {
            var owing = stopped with { SaveOwed = true, DrawWaitUntil = 11_000 };
            var text = owing.Shown(Stand).Text();
            check(text == "timeline=3182 loop drawwait saveowed" && PlaybackState.From(owing.Shown(Stand), 100) is { SaveOwed: true, DrawWaitUntil: 10_100 },
                $"rules: a save's start owed until the character shows shows in the trace and reads back ({text}) [cell 14]");
        }

        // Live's look up, the save's stop redrew the character (in game: the body gone at 17-26 ms, drawn again about 100 ms, shown about 142 ms):
        // the save starts once the redraw has ended, the character drawn again, not waiting for it to show.
        {
            var state = stopped;
            var first = Step(ref state, gone, redrawn, 1026);
            var (owed, deadline) = (state.SaveOwed, state.DrawWaitUntil);
            var away = Step(ref state, gone, poll, 1050);
            var drawn = Step(ref state, back, poll, 1100);
            var after = Step(ref state, shown, poll, 1142);
            check(Told(first) == 0 && owed && deadline == 11_026 && Told(away) == 0 && drawn.Calls.SequenceEqual(["SaveDone"]) && Told(after) == 0 &&
                  state is { SaveOwed: false, DrawWaitUntil: null } && !Plays(drawn),
                "rules: a save whose stop redrew the character starts once it is drawn again (about 100 ms), not once it shows, told once [cell 14]");
        }

        // Drawn already when the save's job gets there, no actor, or no redraw (the stop had no look up): the save starts at once, a character
        // hidden in GPose (drawn, never shown) too.
        {
            var state = stopped;
            var at = Step(ref state, back, redrawn, 1000);
            var plain = Step(ref state, gone, new PlaybackEvent(Kind.SaveWait), 1000);
            var noActor = Step(ref state, gone with { Actor = null }, redrawn, 1000);
            check(at.Calls.SequenceEqual(["SaveDone"]) && plain.Calls.SequenceEqual(["SaveDone"]) && noActor.Calls.SequenceEqual(["SaveDone"]) && state == stopped,
                "rules: a save starts at once when the character is drawn already (hidden too), with no actor, or when its stop redrew nothing [cell 14]");
        }

        // Never drawn again in 10 s: the save goes ahead, told, with the note; nothing plays.
        {
            var state = stopped;
            Step(ref state, gone, redrawn, 1000);
            var before = Step(ref state, gone, poll, 10_900);
            var gaveUp = Step(ref state, gone, poll, 11_001);
            check(Told(before) == 0 && gaveUp.Orders.Count(order => order is { Act: PlaybackAct.SaveDone, Flag: true }) == 1 && Told(gaveUp) == 1 && !Plays(gaveUp) &&
                  state is { SaveOwed: false, DrawWaitUntil: null, PreviewError: PlaybackRules.CharacterGone, LiveWanted: false },
                "rules: a save whose character isn't drawn again 10 s after its stop's redraw goes ahead, told it gave up, with the note [cell 14; Q6]");
        }

        // A Stop (the play bar's, the loader's) or an outside play while the save waits ends the preview, but the save keeps waiting for the redraw
        // to end, on the same deadline; the window's close starts it now (Poll no longer steps); an actor gone ends the wait at the next Poll.
        {
            (string Why, PlaybackEvent Happened)[] ends =
            [
                ("Stop", new PlaybackEvent(Kind.Stop)), ("the loader's stop", new PlaybackEvent(Kind.Stop, Flag: true)),
                ("an outside play", new PlaybackEvent(Kind.OutsidePlay)),
            ];
            foreach (var (why, happened) in ends)
            {
                var state = stopped;
                Step(ref state, gone, redrawn, 1000);
                var ended = Step(ref state, gone, happened, 1050);
                var kept = state is { SaveOwed: true, DrawWaitUntil: 11_000 };
                var drawn = Step(ref state, back, poll, 1100);
                check(Told(ended) == 0 && kept && drawn.Calls.SequenceEqual(["SaveDone"]) && !state.SaveOwed,
                    $"rules: {why} while a save waits leaves it waiting for the redraw to end, on its deadline, and it starts once drawn [cell 14; coordinator 2026-11-26]");
            }
            {
                var state = stopped;
                Step(ref state, gone, redrawn, 1000);
                var closed = Step(ref state, gone, new PlaybackEvent(Kind.SaveReleased), 1050);
                var idle = stopped;
                var nothing = Step(ref idle, gone, new PlaybackEvent(Kind.SaveReleased), 1050);
                check(closed.Calls.SequenceEqual(["SaveDone"]) && state is { SaveOwed: false, DrawWaitUntil: null } && nothing.Calls.Count == 0 && idle == stopped,
                    "rules: the window's close starts a save waiting for its stop's redraw now; with none waiting it does nothing [cell 14]");
            }
            {
                var state = stopped;
                Step(ref state, gone, redrawn, 1000);
                Step(ref state, gone with { Actor = null }, new PlaybackEvent(Kind.ActorGone), 1050);
                var gone2 = Step(ref state, gone with { Actor = null }, poll, 1066);
                check(gone2.Calls.SequenceEqual(["SaveDone"]) && !state.SaveOwed,
                    "rules: the actor gone while a save waits lets the save start at the next Poll [cell 14]");
            }
        }
        // Another workspace's preview while this save waits for its stop's redraw: the shell's Building fact counts that wait as an edit running
        // (SaveFooter.WaitsForBody through WorkspaceChoice.SaveHolds), so the press queues and starts once the save's edit has the service.
        {
            var other = shown with { Building = true, Clip = clip with { Busy = false } };
            var state = default(PlaybackState);
            var queued = Step(ref state, other, new PlaybackEvent(Kind.PreviewQueued), 1000);
            var still = Step(ref state, other, poll, 1050);
            var free = Step(ref state, other with { Building = false }, poll, 1100);
            check(queued.Calls.SequenceEqual(["Wait"]) && still.Calls.Count == 0 && free.Calls.SequenceEqual(["StartWaiting"]),
                "rules: another workspace's preview queues behind a save waiting for its stop's redraw, as behind a running edit [cell 14; Review Focus 4]");
        }

        // A frame of the save's wait orders nothing and allocates nothing.
        {
            var waiting = stopped with { SaveOwed = true, DrawWaitUntil = 11_000 };
            var given = extra with { Now = 2000 };
            var quiet = PlaybackRules.Step(waiting, gone, poll, given) is var (next, orders) && next == waiting && orders.IsEmpty;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                PlaybackRules.Step(waiting, gone, poll, given);
            check(quiet && GC.GetAllocatedBytesForCurrentThread() == allocated, "rules: a frame of a save's wait for the character orders nothing and allocates nothing [cell 14]");
        }

        // Review R-F2: an outside play ended Live on every actor; Live coming back here over a build, or over a waiting preview once it plays,
        // doesn't any more, and the build goes on.
        {
            var building = default(PlaybackState) with { Actor = 201, Job = true, LiveAfterPreview = true, BuildEpoch = 3 };
            var state = building;
            var forgot = Step(ref state, shown, new PlaybackEvent(Kind.ReliveForgotten), 1000);
            check(forgot.Calls.Count == 0 && state == building with { LiveAfterPreview = false },
                "rules: an outside play's end of Live on every actor forgets Live's return over a build here, the build going on [R-F2]");
            var waiting = default(PlaybackState) with { Waiting = true };
            state = waiting;
            var kept = Step(ref state, shown, new PlaybackEvent(Kind.ReliveForgotten), 1000);
            check(kept.Calls.SequenceEqual(["WaitWithoutLive"]) && state == waiting,
                "rules: an outside play's end of Live on every actor lets a waiting preview wait on without Live over it once it plays [R-F2]");
            state = stopped;
            var none = Step(ref state, shown, new PlaybackEvent(Kind.ReliveForgotten), 1000);
            check(none.Calls.Count == 0 && state == stopped, "rules: with nothing coming back the forget does nothing [R-F2]");
        }
    }

    /// <summary>
    /// Phase 3 Task 10: a waiting preview whose turn comes while something of a job still runs (this workspace's own build, whose job Poll takes
    /// after the wait's block; the preview mod busy, such as a removal) waits on with its own arguments; blocked then by a save, the shared
    /// frame past this clip's end or no playback, the wait ends with that block's text (ruling C). A second press while waiting replaces the
    /// wait as a whole (ruling B). And the guards that must not change. Each check's text ends with its source in brackets.
    /// </summary>
    private static void Waits(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        // Nothing plays, nothing runs: a preview can start. Another edit running, a link track building, the preview mod busy.
        var idle = new PlaybackFacts(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        var building = idle with { Building = true };
        var links = idle with { Links = true };
        var busy = idle with { ModBusy = true };
        var saving = clip with { Busy = true };
        var pastEnd = clip with { PastEnd = true };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, 45, null, null, null);
        var away = extra with { Unavailable = "Enter GPose." };
        var start = default(PlaybackState) with { Timeline = 3182, Loop = true, BuildEpoch = 5, LooksEpoch = 4 };
        var waiting = start with { Waiting = true };
        // A preview started: the files held, the looks forgotten, the job, the build on the next epoch.
        var started = start with { Actor = 201, Job = true, BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 6 };
        var poll = new PlaybackEvent(Kind.Poll);
        var queued = new PlaybackEvent(Kind.PreviewQueued);
        var pressed = new PlaybackEvent(Kind.PreviewPressed);
        string[] starts = ["Prepare", "SetFiles", "ForgetLooks", "Sought", "Build"];

        // The state in a box, so the hands' StartWaiting runs the preview's press on the same state, as the shell's StartPreview does.
        FakeHands Step(Box box, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null)
        {
            var hands = new FakeHands(facts, given ?? extra);
            hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, rows);
            PlaybackRunner.Run(ref box.State, hands, happened, rows);
            return hands;
        }

        // (a) Its turn comes while this workspace's own earlier build still holds it (the service idle: the job Poll takes after the wait's
        // block): it waits on, the job goes, and the next Poll starts it.
        {
            var box = new Box { State = waiting with { Job = true } };
            var turn = Step(box, idle, poll);
            var kept = box.State;
            var next = Step(box, idle, poll);
            check(turn.Calls.Count == 0 && kept == waiting && next.Calls.SequenceEqual(["StartWaiting", .. starts]) && box.State == started,
                "rules: a waiting preview whose turn comes while its own earlier build's job still holds it waits on, then starts once that job is gone [Task 10]");
        }

        // (a) Its turn comes while the preview mod is busy (a removal running): it waits on with its own arguments (no new Wait), no error,
        // and starts once the mod is free.
        {
            var box = new Box { State = waiting };
            var turn = Step(box, busy, poll);
            var kept = box.State;
            var again = Step(box, busy, poll);
            var free = Step(box, idle, poll);
            check(turn.Orders.Count == 0 && again.Orders.Count == 0 && kept == waiting && free.Calls.SequenceEqual(["StartWaiting", .. starts]) && box.State == started,
                "rules: a waiting preview whose turn comes while the preview mod is busy waits on with its own arguments, then starts once the mod is free [Task 10]");
        }

        // (a) Ruling C: blocked at its turn by a save or by the shared frame past this clip's end, the wait ends and says that block's text; a save
        // also over the preview mod busy (the blocks' order). No playback (GPose ended): it ends with why too (my call).
        foreach (var (facts, given, text, what) in new[]
                 {
                     (idle with { Clip = saving }, extra, PlaybackRules.SaveRunning, "a save"), (idle with { Clip = pastEnd }, extra, PlaybackRules.PastEnd, "past this clip's end"),
                     (busy with { Clip = saving }, extra, PlaybackRules.SaveRunning, "a save, the preview mod busy too"),
                 })
        {
            var box = new Box { State = waiting };
            var turn = Step(box, facts, poll, given);
            check(turn.Calls.Count == 0 && box.State == start with { PreviewError = text },
                $"rules: a waiting preview blocked at its turn by {what} ends, and the status says \"{text}\" [Task 10; ruling C]");
        }

        // Ruling 2026-11-27 (phase 4 Task 6): a held turn says what holds it. Every hold but a save has its own text, as Blender's motion
        // being read in does; a save (and the rest: an undo, a sound check, a clip read) keeps the save's. The same at a second press, and in
        // the window's tooltip, which asks the block on the values (TimelinePreview.PreviewRefused) and shows it through the Preview switch.
        var (otherHold, otherText) = (ClipHold.BlenderMotion, "Wait for the Blender motion to finish.");
        foreach (var (hold, text, what) in new[]
                 {
                     (ClipHold.BlenderMotion, "Wait for the Blender motion to finish.", "Blender's motion"),
                     (ClipHold.Save, "Wait for the save to finish.", "a save"),
                 })
        {
            var held = idle with { Clip = saving with { Hold = hold } };
            var box = new Box { State = waiting };
            var turn = Step(box, held, poll);
            var ended = box.State;
            box.State = waiting;
            var again = Step(box, building with { Clip = held.Clip }, queued);
            check(turn.Calls.Count == 0 && ended == start with { PreviewError = text } && again.Calls.Count == 0 && box.State == start with { PreviewError = text },
                $"rules: a waiting preview held by {what} ends its turn, and a second press, with \"{text}\" [ruling 2026-11-27, Task 6]");
            var (refused, blocked) = PlaybackRules.PreviewBlock(waiting, true, null, false, true, false, false, hold);
            check(refused == PreviewRefusal.Saving && blocked == text &&
                  InstantEdit.Ui.TimelineWindowViews.PreviewSwitch(refused, blocked, null, false, true, false) == (false, "Waiting", text) &&
                  InstantEdit.Ui.TimelineWindowViews.PreviewSwitch(PlaybackRules.PreviewBlock(start, true, null, false, true, false, false, hold).Reason,
                      PlaybackRules.PreviewBlock(start, true, null, false, true, false, false, hold).Text, null, false, false, false) == (false, "Build and play", text),
                $"window: Preview held by {what} is greyed with the tooltip \"{text}\", waiting or not [ruling 2026-11-27, Task 6]");
        }
        // What holds the clip counts only while it is busy, and past this clip's end or with no playback their own texts come first.
        check(PlaybackRules.PreviewBlock(start, true, null, false, false, false, false, otherHold) == (PreviewRefusal.None, null) &&
              PlaybackRules.PreviewBlock(start, idle with { Clip = clip with { Hold = otherHold } }, extra) == (PreviewRefusal.None, null) &&
              PlaybackRules.PreviewBlock(start, idle with { Clip = pastEnd with { Busy = true, Hold = ClipHold.BlenderMotion } }, extra) == (PreviewRefusal.PastEnd, PlaybackRules.PastEnd) &&
              PlaybackRules.PreviewBlock(start, idle with { Clip = null }, extra) == (PreviewRefusal.Saving, "Wait for the save to finish."),
            "rules: what holds a clip names the block only while it is busy; past the end comes first, no clip open reads as a save [ruling 2026-11-27, Task 6]");
        // Live's refusal (its own block, LiveBlock) names the hold as the waiting preview does (ruling 2026-11-27, after Task 6).
        check(PlaybackRules.LiveBlock(start, idle with { Clip = saving with { Hold = ClipHold.BlenderMotion } }, extra) ==
                (LiveRefusal.Busy, "Wait for the Blender motion to finish.") &&
              PlaybackRules.LiveBlock(start, idle with { Clip = saving with { Hold = otherHold } }, extra) == (LiveRefusal.Busy, otherText) &&
              PlaybackRules.LiveBlock(start, idle with { Clip = saving }, extra) == (LiveRefusal.Busy, "Wait for the save to finish.") &&
              PlaybackRules.LiveBlock(start, true, false, true, ClipMatch.Matched, false, false, false, extra, otherHold) == (LiveRefusal.Busy, otherText) &&
              PlaybackRules.LiveBlock(start, true, false, false, ClipMatch.Matched, false, false, false, extra, otherHold) == (LiveRefusal.None, null),
            "rules: Live held by anything but a save names it as the waiting preview does, a save keeps its text, the hold counts only while busy [ruling 2026-11-27, Live]");
        // The recording: the hold written after busy only when not a save, so a line recorded before it reads a save; a change of it is stored.
        {
            var blender = idle with { Clip = saving with { Hold = ClipHold.BlenderMotion } };
            var other = idle with { Clip = saving with { Hold = otherHold } };
            var old = (idle with { Clip = saving }).Text();
            bool Refused(string text)
            {
                try
                {
                    PlaybackFacts.Parse(text);
                    return false;
                }
                catch (InvalidDataException)
                {
                    return true;
                }
            }
            check(PlaybackFacts.Parse(blender.Text()) == blender && PlaybackFacts.Parse(other.Text()) == other &&
                  blender.Text().Contains(" busy hold=BlenderMotion ", StringComparison.Ordinal) && !old.Contains("hold=", StringComparison.Ordinal) &&
                  PlaybackFacts.Parse(old).Clip!.Hold == ClipHold.Save && Refused(old.Replace(" busy ", " busy hold=Save ", StringComparison.Ordinal)) &&
                  Refused(old.Replace(" busy ", " busy hold=Other ", StringComparison.Ordinal)) && !blender.SameButPlayhead(idle with { Clip = saving }),
                "trace: what holds a busy clip is written after busy only when not a save, an older line reads a save, and a change of it is stored [ruling 2026-11-27, Task 6]");
        }
        {
            var box = new Box { State = waiting };
            var turn = Step(box, idle with { Available = false }, poll, away);
            check(turn.Calls.Count == 0 && box.State == start with { PreviewError = "Enter GPose.", UnavailableAtTurn = "Enter GPose." },
                "rules: a waiting preview whose turn comes with no playback (GPose ended) ends, and the status says why, until GPose is back [Task 10; phase 4 Task 5 (c)]");
        }

        // Ruling 2026-11-26 ("Only when paused"): past this clip's end stops Preview only while the play group is paused. While the group plays,
        // a shorter clip in its end's tail starts like any other: pressed for every actor, at a wait's turn, and on the block itself.
        {
            var playing = extra with { GroupPlaying = true };
            var box = new Box { State = start };
            var pressedNow = Step(box, idle with { Clip = pastEnd }, queued, playing);
            var nowState = box.State;
            box.State = start;
            var behind = Step(box, building with { Clip = pastEnd }, queued, playing);
            var behindState = box.State;
            box.State = waiting;
            var turn = Step(box, idle with { Clip = pastEnd }, poll, playing);
            check(pressedNow.Calls.SequenceEqual(starts) && nowState == started && behind.Orders is [{ Act: PlaybackAct.Wait }] && behindState == waiting &&
                  turn.Calls.SequenceEqual(["StartWaiting", .. starts]) && box.State == started &&
                  PlaybackRules.PreviewBlock(start, idle with { Clip = pastEnd }, playing).Reason == PreviewRefusal.None &&
                  PlaybackRules.PreviewBlock(start, idle with { Clip = pastEnd }, extra).Reason == PreviewRefusal.PastEnd,
                "rules: past this clip's end stops Preview only while the play group is paused: while it plays, pressed for every actor it starts (or waits behind another edit), a wait's turn starts it [ruling 2026-11-26]");
        }

        // A wait kept at its turn always ends: by the start once nothing holds it (above), and by Stop (the play bar's, the window's close, a
        // save's or a read's first call), the loader's stop, the actor gone and an outside play.
        foreach (var (happened, what) in new[]
                 {
                     (new PlaybackEvent(Kind.Stop), "Stop"), (new PlaybackEvent(Kind.Stop, Flag: true), "the loader's stop"), (new PlaybackEvent(Kind.ActorGone), "the actor gone"),
                     (new PlaybackEvent(Kind.OutsidePlay), "an outside play"),
                 })
        {
            var box = new Box { State = waiting };
            Step(box, busy, poll);
            var kept = box.State.Waiting;
            Step(box, busy, happened);
            check(kept && !box.State.Waiting, $"rules: a wait kept at its turn ends with {what} [Task 10]");
        }

        // A Poll of a wait kept while the mod is busy orders nothing and allocates nothing.
        {
            var quiet = PlaybackRules.Step(waiting, busy, poll, extra) is var (next, orders) && next == waiting && orders.IsEmpty;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                PlaybackRules.Step(waiting, busy, poll, extra);
            check(quiet && GC.GetAllocatedBytesForCurrentThread() == allocated, "rules: a Poll of a wait kept at its turn orders nothing and allocates nothing [Task 10]");
        }

        // (b) Ruling B: Preview for every actor pressed again while waiting decides as if the first wait weren't there. Nothing else in the way:
        // it starts now.
        {
            var box = new Box { State = waiting };
            var again = Step(box, idle, queued);
            check(again.Calls.SequenceEqual(starts) && box.State == started,
                "rules: Preview pressed again while waiting, with nothing else in the way, starts the preview now [Task 10; ruling B]");
        }

        // Phase 4 Task 4 (ruling 2026-11-27): the waiting preview's own Preview switch can be pressed while it waits behind another edit, the
        // preview mod busy or nothing more, and that press reaches the row that starts the wait over; a save, no playback or past this clip's end
        // hold the switch, so no press reaches the rules there.
        foreach (var (facts, given, pressable, what) in new[]
                 {
                     (idle, extra, true, "nothing more"), (building, extra, true, "another edit running"), (busy, extra, true, "the preview mod busy"),
                     (idle with { Clip = saving }, extra, false, "a save"), (idle with { Available = false }, away, false, "no playback"),
                     (idle with { Clip = pastEnd }, extra, false, "past this clip's end"),
                 })
        {
            var (refused, blocked) = PlaybackRules.PreviewBlock(waiting, facts, given);
            var (enabled, _, _) = InstantEdit.Ui.TimelineWindowViews.PreviewSwitch(refused, blocked, null, waiting.Job, waiting.Waiting, false);
            var box = new Box { State = waiting };
            var seen = new List<string>();
            var hands = new FakeHands(facts, given);
            hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, seen);
            PlaybackRunner.Run(ref box.State, hands, queued, seen);
            check(enabled == pressable && (!pressable || seen.Contains("queue: a second press replaces the wait")),
                $"rules: a waiting preview's switch with {what} {(pressable ? "can be pressed, and the press starts the wait over" : "is held")} " +
                $"(rows: {string.Join(", ", seen)}) [phase 4 Task 4; ruling 2026-11-27]");
        }

        // Still behind a running edit: it waits again with the second press's own arguments, the Wait order's (Live over it: the second press's,
        // none for every actor, not the first's Live too), which the shell keeps whole.
        {
            var box = new Box { State = start };
            var first = Step(box, links, pressed with { Flag = true });
            var again = Step(box, links with { Building = true }, queued);
            check(first.Orders is [{ Act: PlaybackAct.Wait, Flag: true }] && again.Calls.SequenceEqual(["Wait"]) && again.Orders is [{ Act: PlaybackAct.Wait, Flag: false }] &&
                  box.State == waiting,
                "rules: Preview pressed again while waiting, another edit still running, waits again with its own arguments, nothing of the first [Task 10; ruling B]");
            box.State = waiting;
            again = Step(box, links, queued);
            check(again.Orders is [{ Act: PlaybackAct.Wait, Flag: false }] && box.State == waiting,
                "rules: Preview pressed again while waiting for a link track waits for it with its own arguments [Task 10; ruling B]");
            box.State = waiting with { Job = true };
            again = Step(box, idle, queued);
            check(again.Orders is [{ Act: PlaybackAct.Wait, Flag: false }] && box.State == waiting with { Job = true },
                "rules: Preview pressed again on a wait over this workspace's own running build waits again with its own arguments [Task 10; ruling B]");
        }

        // The preview mod busy: it waits on with its own arguments, as the wait it replaces would at its turn; a first press there is refused.
        {
            var box = new Box { State = waiting };
            var again = Step(box, busy, queued);
            box.State = start;
            var first = Step(box, busy, queued);
            check(again.Orders is [{ Act: PlaybackAct.Wait, Flag: false }] && first.Calls.Count == 0 && box.State == start with { PreviewError = PlaybackRules.PreviewBusy },
                "rules: Preview pressed again while waiting, the preview mod busy, waits on with its own arguments; a first press there is refused [Task 10; ruling B]");
        }

        // Refused: the wait ends with the refusal's text (past the end, a save, no playback).
        foreach (var (facts, given, text, what) in new[]
                 {
                     (building with { Clip = pastEnd }, extra, PlaybackRules.PastEnd, "past this clip's end"), (building with { Clip = saving }, extra, PlaybackRules.SaveRunning, "a save"),
                     (building with { Available = false }, away, "Enter GPose.", "no playback"),
                 })
        {
            var box = new Box { State = waiting };
            var again = Step(box, facts, queued, given);
            check(again.Calls.Count == 0 && box.State == start with { PreviewError = text },
                $"rules: Preview pressed again while waiting, refused for {what}: the wait ends with \"{text}\" [Task 10; ruling B]");
        }

        // The workspace's own press (StartPreview, the Live toggle's for a face on its own) already decides as if no wait were there: started now,
        // or a new wait with its own arguments.
        {
            var box = new Box { State = waiting };
            var again = Step(box, idle, pressed with { Flag = true });
            var now = box.State;
            box.State = waiting;
            var linked = Step(box, links, pressed);
            check(again.Calls.SequenceEqual(starts) && now == started with { LiveAfterPreview = true } && linked.Orders is [{ Act: PlaybackAct.Wait, Flag: false }] && box.State == waiting,
                "rules: a preview pressed again while waiting starts now with its own arguments, or waits again with them [Task 10; ruling B: so already]");
        }

        // The guards: a wait for another actor's build starts once that build ends; a wait for a link track once it is ready; a plain refusal.
        {
            var box = new Box { State = start };
            var wait = Step(box, building, queued);
            var on = Step(box, building, poll);
            var go = Step(box, idle, poll);
            check(wait.Calls.SequenceEqual(["Wait"]) && on.Calls.Count == 0 && go.Calls.SequenceEqual(["StartWaiting", .. starts]) && box.State == started,
                "rules: a wait for another actor's build starts once that build ends [Task 10 guard; trace preview-waits]");
            box.State = start;
            wait = Step(box, links, pressed);
            on = Step(box, links, poll);
            go = Step(box, idle, poll);
            check(wait.Calls.SequenceEqual(["Wait"]) && on.Calls.Count == 0 && go.Calls.SequenceEqual(["StartWaiting", .. starts]) && box.State == started,
                "rules: a wait for a link track starts once it is ready [Task 10 guard]");
            box.State = start;
            var refused = Step(box, idle with { Available = false }, queued, away);
            check(refused.Calls.Count == 0 && box.State == start with { PreviewError = "Enter GPose." }, "rules: Preview pressed for every actor while refused says why [Task 10 guard; trace preview-refused]");
        }

        // The build's job ended with no failure of its own (ended well, or cancelled: its own result reads none, PlaybackDoorFixture): the job goes,
        // the error as it was; its own failure is the error.
        {
            var shown = start with { Print = "A", Actor = 201 };
            var up = idle with { ModUp = true, Redrawn = true, Built = true };
            var box = new Box { State = shown with { Job = true, JobEpoch = 5, PreviewError = "Before." } };
            Step(box, up, poll);
            var well = box.State;
            box.State = shown with { Job = true, JobEpoch = 5 };
            Step(box, up, poll, extra with { BuildFailed = "A prop's file is gone." });
            check(well == shown with { PreviewError = "Before.", JobEpoch = 5 } && box.State == start with { BuildEpoch = 6, LooksEpoch = 5, JobEpoch = 5, PreviewError = "A prop's file is gone." },
                "rules: a build that ends well or was cancelled shows no error; its own failure is the error, the preview ended [Task 10 guard; phase 4 Task 5 (f)]");
        }
    }

    /// <summary>
    /// Phase 4 Task 5, the preview job's loose ends, each a step of its own through the runner and the rules' own Step: (a) a build whose job
    /// never started (the animation service busy) ends as a refused build does, nothing kept; (c) the why a wait's turn ended on with no
    /// playback clears once GPose is back; (d) no deadline runs for a job's own step while a stop's job runs; (f) the 10 s give-up of a build's
    /// owed play and a failed build end as a refused build does (Live back, a wait beside it kept, the text on BuildDone).
    /// </summary>
    private static void LooseEnds(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        var idle = new PlaybackFacts(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        // Live plays the clip's own file, its display up; the build's job runs, its mod up and its redraw owed.
        var shows = idle with { Active = true, Timeline = 3182, Control = true, AtEnd = false, Display = true };
        var building = idle with { Building = true, ModUp = true, Redrawn = true };
        // Mid-redraw the actor is there but not drawn; then its body is back, the character shown.
        PlaybackFacts Gone(PlaybackFacts facts) => facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        PlaybackFacts Seen(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true, Shown = true };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, 45, null, null, null);
        var start = default(PlaybackState) with { Timeline = 3182, Loop = true, BuildEpoch = 5, LooksEpoch = 4 };
        var live = start with { Print = "B", Actor = 201, LiveWanted = true, LiveStarted = true };
        var job = default(PlaybackState) with { Timeline = 3182, Actor = 201, Loop = true, Job = true, BuildEpoch = 3, LooksEpoch = 4 };
        var poll = new PlaybackEvent(Kind.Poll);
        var pressed = new PlaybackEvent(Kind.PreviewPressed);
        var built = new PlaybackEvent(Kind.BuildPlay, Epoch: 3, Timeline: 3182, Print: "E", Actor: 201, Loop: true);
        const string Failed = "A prop's file is gone.";

        FakeHands Step(Box box, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra? given = null, params (PlaybackAct, Answer, string?)[] answers)
        {
            var hands = new FakeHands(facts, given ?? extra);
            foreach (var (act, answer, text) in answers)
                hands.Given[act] = (answer, text);
            hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, rows);
            PlaybackRunner.Run(ref box.State, hands, happened, rows);
            return hands;
        }
        // The build's job told once that it didn't play, with the text its preview ended on.
        static bool Told(FakeHands hands, string? text) =>
            hands.Orders.Where(order => order.Act == PlaybackAct.BuildDone).ToArray() is [{ Flag: false, Text: var told }] && told == text;

        // (a) The build's job never started (the animation service busy, which a face on its own's Live toggle and a script's StartPreview don't
        // check): the shell answers its Build as a throw with why. The preview ends as a refused build's does, with no job left: what it was
        // built with, its looks, its document and its held files go, no redraw owed; Live on before the press comes back.
        {
            var box = new Box { State = start };
            var hands = Step(box, idle, pressed, answers: (PlaybackAct.Build, Answer.Threw, PlaybackRules.EditRunning));
            check(hands.Calls.SequenceEqual(["Prepare", "SetFiles", "ForgetLooks", "Sought", "Build", "BuildDone", "ForgetBuilt", "ForgetLooks", "ForgetDocument", "Sought",
                      "ClearMember", "ClearFiles", "DropRedraw"]) &&
                  box.State == start with { BuildEpoch = 7, LooksEpoch = 6, JobEpoch = 6, PreviewError = PlaybackRules.EditRunning },
                "rules: a build whose job never started ends the preview as a refused one, with why: no job, nothing it was built with, its looks, " +
                $"document or held files kept, no redraw owed ({string.Join(", ", hands.Calls)}) [phase 4 Task 5 (a)]");
            box.State = live;
            hands = Step(box, shows, pressed, answers: (PlaybackAct.Build, Answer.Threw, PlaybackRules.EditRunning));
            check(box.State is { LiveWanted: true, LiveStarted: false, Job: false, Print: null } && box.State.PreviewError == PlaybackRules.EditRunning &&
                  hands.Calls[^3..].SequenceEqual(["ForgetStale", "ReadAgain", "EnsureRead"]),
                "rules: a build whose job never started, pressed with Live on, brings Live back on the clip's own file, as a refused build does [phase 4 Task 5 (a)]");
        }

        // (c) A wait's turn with no playback (GPose ended) ends the wait with why; once playback is available again that text goes. Another
        // error set since stays, and so does a save's text from a turn that had playback.
        {
            var away = extra with { Unavailable = "Enter GPose." };
            var box = new Box { State = start with { Waiting = true } };
            Step(box, idle with { Available = false }, poll, away);
            var said = box.State.PreviewError;
            Step(box, idle with { Available = false }, poll, away);
            var still = box.State.PreviewError;
            Step(box, idle, poll);
            check(said == "Enter GPose." && still == "Enter GPose." && box.State.PreviewError == null,
                "rules: the why a wait's turn ended on with no playback stays while GPose is off and goes once it is back [phase 4 Task 5 (c)]");
            box.State = start with { Waiting = true };
            Step(box, idle with { Available = false }, poll, away);
            box.State = box.State with { PreviewError = "The playback is disposed." };
            Step(box, idle, poll);
            var replaced = box.State.PreviewError;
            box.State = start with { Waiting = true };
            Step(box, idle with { Clip = clip with { Busy = true } }, poll);
            Step(box, idle, poll);
            check(replaced == "The playback is disposed." && box.State.PreviewError == PlaybackRules.SaveRunning,
                "rules: GPose back clears only the wait's own why: an error set since stays, and a turn ended by a save keeps its text [phase 4 Task 5 (c)]");
        }

        // (d) The build's play waits for the character while a stop's job runs (its removal, which redraws the character itself): no deadline
        // runs then, so a slow stop doesn't shorten it; the 10 s start once the stop ended. Shown, it plays as before.
        {
            var stopping = Gone(building) with { Stopping = true };
            var box = new Box { State = job };
            var first = Step(box, stopping, built);
            var during = Step(box, stopping, poll, extra with { Now = 12_000 });
            var waits = box.State is { BuildOwed: not null, DrawWaitUntil: null, PreviewError: null, Job: true };
            Step(box, Gone(building), poll, extra with { Now = 12_100 });
            var deadline = box.State.DrawWaitUntil;
            var before = Step(box, Gone(building), poll, extra with { Now = 22_000 });
            var gaveUp = Step(box, Gone(building), poll, extra with { Now = 22_200 });
            check(first.Calls.Count == 0 && during.Calls.Count == 0 && waits && deadline == 22_100 && before.Calls.Count == 0 &&
                  gaveUp.Orders.Any(order => order.Act == PlaybackAct.BuildDone) && box.State.PreviewError == PlaybackRules.CharacterGone,
                "rules: a build's play owed while a stop's job runs waits with no deadline, so a slow stop doesn't shorten its 10 s, which start once " +
                $"the stop ended (deadline {deadline?.ToString() ?? "none"}) [phase 4 Task 5 (d)]");
            box.State = job;
            var seen = Step(box, Seen(building) with { Stopping = true }, built);
            check(seen.Calls is ["Publish", "Play@StartPreview(3182 E 201 body)", ..],
                "rules: a build whose character shows plays while a stop's job runs, as before [phase 4 Task 5 (d); read]");
            var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, BuildEpoch = 3, LooksEpoch = 4 };
            var reloading = Gone(shows with { ModUp = true }) with { Looks = true, Stopping = true };
            box.State = preview;
            Step(box, reloading, new PlaybackEvent(Kind.AfterReload, Epoch: 4));
            var reloadWaits = Step(box, reloading, poll, extra with { Now = 12_000 });
            check(reloadWaits.Calls.Count == 0 && box.State is { ReloadOwed: true, DrawWaitUntil: null, Print: "A", PreviewError: null },
                "rules: a look reload's step owed while a stop's job runs waits with no deadline too [phase 4 Task 5 (d)]");
        }

        // (f) The 10 s give-up of a build whose play was owed ends as a refused build does: Live on before the press comes back, a wait queued
        // beside the build is kept, and its job is told the note, its status. A face opened on its own stays without Live.
        {
            var box = new Box { State = job with { LiveAfterPreview = true, Waiting = true } };
            Step(box, Gone(building), built);
            var end = Step(box, Gone(building), poll, extra with { Now = 11_001 });
            check(Told(end, PlaybackRules.CharacterGone) && end.Calls.Contains("StopMod@StopAndRedraw()") &&
                  box.State is { LiveWanted: true, Waiting: true, Print: null, BuildOwed: null } && box.State.PreviewError == PlaybackRules.CharacterGone,
                "rules: a build whose character doesn't come back in 10 s ends as a refused build: Live back, the wait beside it kept, its job told the note " +
                "[phase 4 Task 5 (f)]");
            box.State = job with { LiveAfterPreview = true, Waiting = true };
            Step(box, Gone(building), built, extra with { Carried = true });
            Step(box, Gone(building), poll, extra with { Now = 11_001, Carried = true });
            check(box.State is { LiveWanted: false, LiveAfterPreview: false, Waiting: true } && box.State.PreviewError == PlaybackRules.CharacterGone,
                "rules: a face on its own whose build's character doesn't come back stays without Live, the wait beside it kept [phase 4 Task 5 (f)]");
        }

        // (f) A failed build ("poll: the build failed") ends as a refused build does: Live back, a wait beside it (here held by a link track) kept,
        // the mod down with its redraw, the failure the text. Its Poll stops there (the ending may ask); the next Poll takes the removal's end.
        {
            var box = new Box { State = start with { Actor = 201, Job = true, JobEpoch = 5, LiveAfterPreview = true, Waiting = true } };
            var facts = idle with { Links = true, ModUp = true, Redrawn = true };
            var failed = Step(box, facts, poll, extra with { BuildFailed = Failed, StopEnded = true });
            var ended = box.State;
            var next = Step(box, facts with { Stopping = true }, poll, extra with { StopEnded = true });
            check(Told(failed, Failed) && failed.Calls.Contains("StopMod@StopAndRedraw()") && !failed.Calls.Contains("StopEnded") &&
                  ended is { LiveWanted: true, Waiting: true, Job: false, Print: null } && ended.PreviewError == Failed && next.Calls.SequenceEqual(["StopEnded"]),
                "rules: a failed build ends as a refused build: Live back, the wait beside it kept, the mod down with its redraw, its failure the text; " +
                $"the next Poll takes the removal's end ({string.Join(", ", failed.Calls)}) [phase 4 Task 5 (f)]");
        }

        // A build whose preview ended before its job failed (Stop, then a loader's clip playing; Live turned on meanwhile, playing the clip's own
        // file): what plays now isn't the build's, so its failure is the error alone, as before the ending; nothing stops or comes down.
        {
            var box = new Box { State = start with { Actor = 201, Job = true, JobEpoch = 5 } };
            Step(box, building, new PlaybackEvent(Kind.Stop));
            var loader = Step(box, idle with { Active = true, Timeline = 700, Control = true }, poll, extra with { BuildFailed = Failed });
            var stopped = box.State;
            box.State = start with { Print = "B", Actor = 201, Job = true, JobEpoch = 4, LiveWanted = true, LiveStarted = true };
            var underLive = Step(box, shows, poll, extra with { BuildFailed = Failed });
            check(loader.Calls.Count == 0 && stopped is { Job: false, Print: null } && stopped.PreviewError == Failed && underLive.Calls.Count == 0 &&
                  box.State == start with { Print = "B", Actor = 201, JobEpoch = 4, LiveWanted = true, LiveStarted = true, PreviewError = Failed },
                "rules: a build that fails after its preview ended (a stop, then a loader's clip; Live on meanwhile) ends nothing that plays now: its " +
                "failure is the error alone [phase 4 Task 5 (f); read]");
        }

        // Live turned on during the build (through the End door), played on the clip's own file (its actor the target's again), then ended by
        // itself with the clip playing on: the build's job failing then is no longer this preview's, so the clip plays on and nothing comes down.
        {
            var box = new Box { State = start };
            Step(box, idle, pressed);
            Step(box, idle with { Building = true }, new PlaybackEvent(Kind.LiveOn));
            var on = Step(box, shows with { Building = true }, new PlaybackEvent(Kind.Live));
            var playing = box.State is { LiveStarted: true, Actor: 201, Job: true };
            Step(box, shows with { Building = true }, new PlaybackEvent(Kind.EndLive, Flag: true));
            var ended = box.State is { LiveWanted: false, Actor: 201, Job: true };
            var failed = Step(box, shows, poll, extra with { BuildFailed = Failed });
            check(playing && ended && failed.Calls.Count == 0 && box.State is { Job: false, LiveWanted: false } && box.State.PreviewError == Failed,
                "rules: a build that fails after Live came on during it and ended by itself, the clip playing on, ends nothing: its failure is the " +
                $"error alone (Live's start: {string.Join(", ", on.Calls)}; then {string.Join(", ", failed.Calls)}) [phase 4 Task 5 (f); review F1]");
        }

        // The why a wait's turn ended on with no playback shows in the trace and reads back: a replay seeded from the recorded state clears it
        // once GPose is back, as the run that recorded it did (review F2).
        {
            var box = new Box { State = start with { Waiting = true } };
            Step(box, idle with { Available = false }, poll, extra with { Unavailable = "Enter GPose." });
            var shown = box.State.Shown(Stand).Text();
            box.State = PlaybackState.From(TraceState.Parse(shown), 1000);
            Step(box, idle, poll);
            check(box.State.PreviewError == null && shown.Contains("previewerror turnunavailable", StringComparison.Ordinal) &&
                  !TraceState.Parse("timeline=3182 previewerror").UnavailableAtTurn,
                "rules: a state seeded from a trace after a wait's turn with no playback clears its why once GPose is back [phase 4 Task 5 (c); review F2]");
        }
    }

    /// <summary>
    /// Phase 4 Task 8, the two races left from F5, on the rules' side, each a step of its own through the runner and the rules' own Step. (a) A
    /// stop while Live's look reload runs, its mod not up yet (the job's ShowMod not at the gate), orders no removal: only the job's own return
    /// can take that mod down (PlaybackDoorFixture's reload mod). (b) Live toggled on while a build's job runs came on through the End door: now
    /// it is refused while a preview builds (ruling 2026-11-28); Live can still be on while a build's job is held (back after a refused build),
    /// and its looks wait until Poll finds the job ended, so Live's look reload never shares the build's redraw mark and mod with a job that may
    /// still mark it or take it down.
    /// </summary>
    private static void Races(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3182,
            "B", "B", "B", null);
        var idle = new PlaybackFacts(true, 201, true, true, true, false, false, 0, false, null, false, false, false, false, false, false, false, false,
            false, false, false, false, false, null, clip);
        var shows = idle with { Active = true, Timeline = 3182, Control = true, AtEnd = false, Display = true };
        var extra = new PlaybackExtra(1000, null, 201, false, false, false, false, null, 45, null, null, null);
        var start = default(PlaybackState) with { Timeline = 3182, Loop = true, BuildEpoch = 5, LooksEpoch = 4 };

        FakeHands Step(Box box, PlaybackFacts facts, PlaybackEvent happened)
        {
            var hands = new FakeHands(facts, extra);
            hands.Nest = inner => PlaybackRunner.Run(ref box.State, hands, inner, rows);
            PlaybackRunner.Run(ref box.State, hands, happened, rows);
            return hands;
        }

        // (a) Live plays the clip's own file, its first look reload running (Live's), nothing in the mod yet and the gate free: the stop moves the
        // looks' epoch on and finds nothing to remove.
        {
            var box = new Box { State = start with { Print = "B", Actor = 201, LiveWanted = true, LiveStarted = true } };
            var hands = Step(box, shows with { Looks = true, LooksLive = true }, new PlaybackEvent(Kind.Stop));
            check(hands.Calls.Contains("DropRedraw") && !hands.Calls.Any(call => call.StartsWith("StopMod", StringComparison.Ordinal)) &&
                  box.State is { Print: null, LiveWanted: false } && box.State.LooksEpoch > 4,
                "rules: a stop while Live's look reload runs, its mod not up yet, orders no removal and moves the looks' epoch on: the reload's job, " +
                $"ending on another epoch, is the one left to take its mod down ({string.Join(", ", hands.Calls)}) [phase 4 Task 8 (a)]");
        }

        // The same stop with the mod up removes it: the check above can fail (FakeHands writes a removal as StopMod@...).
        {
            var box = new Box { State = start with { Print = "B", Actor = 201, LiveWanted = true, LiveStarted = true } };
            var hands = Step(box, shows with { Looks = true, LooksLive = true, ModUp = true }, new PlaybackEvent(Kind.Stop));
            check(hands.Calls.Any(call => call.StartsWith("StopMod", StringComparison.Ordinal)),
                $"rules: a stop while Live's look reload runs with its mod up removes it ({string.Join(", ", hands.Calls)}) [phase 4 Task 8 (a); control]");
        }

        // (b), ruling 2026-11-28: while a preview builds, Live doesn't come on. Preview pressed, then the Live toggle: refused with "The preview is
        // being built.", nothing ordered, the build going on. The window's query says so too; once the job ended Live can come on.
        {
            var box = new Box { State = start };
            Step(box, idle, new PlaybackEvent(Kind.PreviewPressed));
            var building = box.State;
            var toggled = Step(box, idle with { Building = true }, new PlaybackEvent(Kind.LiveToggled));
            check(building.Job && toggled.Calls.Count == 0 && box.State == building,
                $"rules: the Live toggle while a preview builds is refused, nothing ordered, the build going on ({string.Join(", ", toggled.Calls)}) [ruling 2026-11-28; Task 8 (b)]");
            check(PlaybackRules.LiveBlock(building, idle with { Building = true }, extra) == (LiveRefusal.Building, PlaybackRules.PreviewBuilding) &&
                  PlaybackRules.LiveBlock(building, true, false, false, ClipMatch.Matched, false, false, false, extra) == (LiveRefusal.Building, PlaybackRules.PreviewBuilding) &&
                  PlaybackRules.LiveBlock(building with { Job = false }, idle, extra) == (LiveRefusal.None, null),
                "rules: Live can't come on while a preview builds, \"The preview is being built.\", in the rules' and the window's query; once the build " +
                "ended it can [ruling 2026-11-28; Task 8 (b)]");
            // No display, a face on its own, playback unavailable, a save and no skeleton still come first; the file changed after.
            var changed = idle with { Clip = clip with { FileChanged = true } };
            check(PlaybackRules.LiveBlock(building, idle, extra with { NoDisplay = true }).Reason == LiveRefusal.NoDisplay &&
                  PlaybackRules.LiveBlock(building, idle with { Clip = clip with { Standalone = true } }, extra).Reason == LiveRefusal.Standalone &&
                  PlaybackRules.LiveBlock(building, idle with { Available = false }, extra).Reason == LiveRefusal.Unavailable &&
                  PlaybackRules.LiveBlock(building, idle with { Clip = clip with { Busy = true } }, extra).Reason == LiveRefusal.Busy &&
                  PlaybackRules.LiveBlock(building, idle with { Clip = clip with { Match = ClipMatch.Other } }, extra).Reason == LiveRefusal.NoSkeleton &&
                  PlaybackRules.LiveBlock(building, changed, extra).Reason == LiveRefusal.Building &&
                  PlaybackRules.LiveBlock(building with { Job = false }, changed, extra).Reason == LiveRefusal.FileChanged,
                "rules: a preview being built refuses Live after no display, a face on its own, playback unavailable, a save and no skeleton, before " +
                "the file changed [ruling 2026-11-28; Task 8 (b)]");
            // A preview that only waits (no build of its own running) leaves Live as today: Live comes on through the End door, which ends the wait.
            var waits = new Box { State = start with { Waiting = true } };
            var waitToggled = Step(waits, idle, new PlaybackEvent(Kind.LiveToggled));
            check(waits.State is { LiveWanted: true, Waiting: false, Job: false } && waitToggled.Calls[^3..].SequenceEqual(["ForgetStale", "ReadAgain", "EnsureRead"]),
                $"rules: the Live toggle while a preview only waits turns Live on and ends the wait, as before ({string.Join(", ", waitToggled.Calls)}) [ruling 2026-11-28; read]");
        }

        // (b) Live can still be on while a build's job is held: a build whose play was refused, pressed with Live on, brings Live back on the
        // clip's own file through Live on (phase 4 Task 5), its job held until Poll finds it ended. Live under way isn't ended by the build's
        // refusal; its looks wait (LooksFor), so its look reload never shares the build's redraw mark and mod with a job that may still mark it or
        // take it down.
        {
            var job = default(PlaybackState) with { Timeline = 3182, Actor = 201, Loop = true, Job = true, BuildEpoch = 3, LooksEpoch = 4, LiveAfterPreview = true };
            var built = idle with { Building = true, ModUp = true, Redrawn = true };
            var box = new Box { State = job };
            var refusedPlay = new FakeHands(built, extra) { Refuse = ["Play@StartPreview(3182 E 201 body)"] };
            refusedPlay.Nest = inner => PlaybackRunner.Run(ref box.State, refusedPlay, inner, rows);
            PlaybackRunner.Run(ref box.State, refusedPlay, new PlaybackEvent(Kind.BuildPlay, Epoch: 3, Timeline: 3182, Print: "E", Actor: 201, Loop: true), rows);
            Step(box, shows with { Building = true }, new PlaybackEvent(Kind.Live));
            var during = box.State;
            var frame = Step(box, shows with { Building = true }, new PlaybackEvent(Kind.Live));
            check(during is { Job: true, LiveWanted: true, LiveStarted: true, Print: "B" } && box.State == during && frame.Calls.SequenceEqual(["ShowLayers"]),
                $"rules: Live back on the clip's own file after a refused build plays on while that build's job is held, not ended by the build's refusal " +
                $"({string.Join(", ", refusedPlay.Calls)}; then {string.Join(", ", frame.Calls)}) [ruling 2026-11-28; Task 8 (b)]");
            check(PlaybackRules.LooksFor(during) == (false, false),
                "rules: while a build's job runs, Live on the clip's own file gets no looks: its look reload would share the build's redraw mark and mod " +
                "[phase 4 Task 8 (b)]");
            // Live's end meanwhile, its looks never up, takes no redraw mark and removes nothing; with its looks up it would (the check can fail).
            var ending = new Box { State = during };
            var ended = Step(ending, shows with { Building = true }, new PlaybackEvent(Kind.EndLive, Flag: true));
            var withLooks = new Box { State = during with { LiveLooks = true } };
            var lookEnd = Step(withLooks, shows with { Building = true, ModUp = true }, new PlaybackEvent(Kind.EndLive, Flag: true));
            check(!ended.Calls.Any(call => call.StartsWith("StopMod", StringComparison.Ordinal) || call == "DropRedraw") && ending.State is { LiveWanted: false, Job: true } &&
                  lookEnd.Calls.Any(call => call.StartsWith("StopMod", StringComparison.Ordinal)),
                $"rules: Live's end while a build's job runs, its looks never up, takes no redraw mark and removes nothing ({string.Join(", ", ended.Calls)}; " +
                $"with looks up: {string.Join(", ", lookEnd.Calls)}) [phase 4 Task 8 (b)]");
            Step(box, shows, new PlaybackEvent(Kind.Poll));
            check(box.State is { Job: false, LiveWanted: true, LiveStarted: true } && PlaybackRules.LooksFor(box.State) == (true, false),
                "rules: once Poll finds the build's job ended, Live on the clip's own file gets its looks again [phase 4 Task 8 (b)]");
        }
    }

    /// <summary>
    /// Phase 4 Task 9, replays after a redraw, the rest. (a) Live's own replay after a redraw goes to Live's own actor whoever the GPose target is
    /// now, on the clip's own file and over a built preview, as the preview's own replay does (phase 3 Task 3); Live's first start still goes to
    /// the GPose actor. (b) A paused clip let go of while its play again is owed comes back paused at its held time: no longer so at the head
    /// (LetGoOfClip pauses its play at the held time since phase 3 Task 5), a guard. (e) The play group's play again waits while a look reload's
    /// job runs, its redraw not returned yet: the reload plays the clip again, back onto the shared frame. (c) and (d) are the playback's own
    /// (PlaybackHoldFixture).
    /// </summary>
    private static void RedrawRest(Action<bool, string> check, ICollection<string> rows)
    {
        var clip = new ClipFacts(ClipMatch.Matched, ReadKey.Same, false, true, false, false, false, false, false, false, false, 45, 45, false, 3184,
            "B", "B", "B", null, Followed: true);
        var playing = new PlaybackFacts(true, 201, true, true, true, true, false, 3182, true, false, true, false, false, false, false, false, false,
            false, false, false, true, true, false, null, clip);
        var paused = playing with { Paused = true, HeldSeconds = 1.523f };
        var livePlaying = playing with { Timeline = 3184, Display = true };
        PlaybackFacts Gone(PlaybackFacts facts) => facts with { Available = false, Drawn = false, Shown = false, TargetDrawn = false, Control = false, AtEnd = null };
        PlaybackFacts Back(PlaybackFacts facts) => Gone(facts) with { Available = true, Drawn = true, TargetDrawn = true };
        PlaybackFacts Seen(PlaybackFacts facts) => Back(facts) with { Shown = true };
        // The body back, the display let go, and the GPose target another character meanwhile: the facts' actor is the new one, the target's own shows.
        PlaybackFacts Retargeted(PlaybackFacts facts) => Seen(facts) with { Actor = 202, TargetShown = true, Display = false };
        var extra = new PlaybackExtra(1000, "A", 201, false, false, false, false, null, 45, null, null, null);
        var preview = default(PlaybackState) with { Print = "A", Timeline = 3182, Actor = 201, Loop = true, LooksEpoch = 4 };
        var own = default(PlaybackState) with { Print = "B", Timeline = 3184, Actor = 201, Loop = true, LiveWanted = true, LiveStarted = true, LooksEpoch = 4 };
        var over = own with { Print = "C", LivePreview = new LiveOver("C", 3184, 201, null) };
        var live = new PlaybackEvent(Kind.Live);
        var again = new PlaybackEvent(Kind.GroupPlayAgain);
        var beforeReload = new PlaybackEvent(Kind.BeforeReload, Epoch: 4);
        var afterReload = new PlaybackEvent(Kind.AfterReload, Epoch: 4);

        (List<string> Calls, List<PlaybackOrder> Orders) Frames(ref PlaybackState state, PlaybackExtra given, params (PlaybackFacts Facts, PlaybackEvent Happened)[] frames)
        {
            var calls = new List<string>();
            var orders = new List<PlaybackOrder>();
            foreach (var (facts, happened) in frames)
            {
                var hands = new FakeHands(facts, given);
                PlaybackRunner.Run(ref state, hands, happened, rows);
                calls.AddRange(hands.Calls);
                orders.AddRange(hands.Orders);
            }
            return (calls, orders);
        }

        // (a) Live through a redraw from outside, the GPose target changed before the character showed again: the play goes to Live's own actor by
        // index, not to the new target (on the clip's own file), and isn't refused for the target change (over a built preview: the playback refuses
        // a play whose expected actor isn't the GPose actor, "The GPose target changed. Press Preview again.", which ended Live and the preview).
        foreach (var (start, print, site, where) in new[] { (own, "B", PlaybackSites.LiveOwnFile, "on the clip's own file"),
                     (over, "C", PlaybackSites.LiveOverPreview, "over a built preview") })
        {
            var state = start;
            var (calls, orders) = Frames(ref state, extra with { Played = print }, (Gone(livePlaying), live), (Retargeted(livePlaying), live));
            var play = orders.Where(order => order.Act == PlaybackAct.Play).ToArray();
            check(play is [{ Actor: 201, OnActor: true, Owned: true } made] && made.Site == site && calls.Contains($"StartDisplay@StartDisplay(201 {print})") &&
                  state is { Actor: 201, LiveWanted: true },
                $"rules: Live {where} through a redraw, the GPose target changed meanwhile, plays again on its own actor, not the target now " +
                $"({string.Join(", ", calls)}; {string.Join(", ", play.Select(order => $"actor {order.Actor} onactor {order.OnActor}"))}) [phase 4 Task 9 (a)]");
        }
        // Live's first start on the clip's own file goes to the GPose actor, as before: a start, not a replay.
        {
            var state = default(PlaybackState) with { Timeline = 3184, Loop = true, LiveWanted = true, LooksEpoch = 4 };
            var (_, orders) = Frames(ref state, extra with { Played = "B" }, (Seen(livePlaying) with { Actor = 202, Display = false }, live));
            check(orders.Where(order => order.Act == PlaybackAct.Play).ToArray() is [{ Actor: 202, OnActor: false }],
                "rules: Live's first start on the clip's own file plays on the GPose actor, as before [phase 4 Task 9 (a); control]");
        }

        // (b) Holds no longer: a paused clip let go of while its play again is owed (the loader's stop of a preview) plays once, paused at its held
        // clip time in that play (LetGoOfClip's PausedAt, phase 3 Task 5, fba0a2aa).
        {
            var state = preview with { Away = 45 };
            var (calls, orders) = Frames(ref state, extra, (Seen(paused), new PlaybackEvent(Kind.Stop, Flag: true)));
            check(calls.Contains("Play@Stop(3182 A 201 body paused=1.523)") &&
                  orders.Single(order => order.Act == PlaybackAct.Play) is { Flag: true, Seconds: 1.523f, Owned: false, OnActor: true },
                "rules: a paused clip let go of while its play again is owed comes back paused at its held time, not its start [phase 4 Task 9 (b); read]");
        }

        // (e) A look reload's redraw has the body (away, or back without the clip's control before the redraw returned): the play group's play
        // again plays nothing, under a preview and Live over a built preview; the reload plays the clip again itself, back onto the shared frame.
        // While its files go in, the body and the clip still there, it plays (review F2: a held leader's play again would leave the group at its end
        // with nothing played): the reload's redraw then takes that play and plays the clip again from 0, so the clip starts twice (a frame-0 sound
        // may sound twice). Without a look reload, it plays as before.
        {
            var reloading = playing with { Looks = true, Grouped = true };
            var liveReloading = livePlaying with { Looks = true, LooksLive = true, Grouped = true };
            (string Where, PlaybackState Start, PlaybackFacts Facts, string Played)[] held =
            [
                ("a preview, the body away in the reload's redraw", preview, Gone(reloading), "A"),
                ("a preview, the body back before the redraw returned", preview, Back(reloading), "A"),
                ("Live over a built preview, the body away in the reload's redraw", over, Gone(liveReloading), "C"),
            ];
            foreach (var (where, start, facts, played) in held)
            {
                var state = start;
                var (calls, _) = Frames(ref state, extra with { Played = played }, (facts, again));
                check(calls.Count == 0 && state == start,
                    $"rules: the play group's play again under {where} plays nothing while a look reload's redraw has the body ({string.Join(", ", calls)}) [phase 4 Task 9 (e)]");
            }
            (string Where, PlaybackState Start, PlaybackFacts Facts, string Call)[] plays =
            [
                ("a preview", preview, reloading, "Play@PlayAgain(3182 A 201 body)"),
                ("Live on the clip's own file", own, liveReloading, "Play@PlayAgain(3184 B 201 body)"),
            ];
            foreach (var (where, start, facts, call) in plays)
            {
                var state = start;
                var (calls, _) = Frames(ref state, extra with { Played = start.Print }, (facts, again));
                check(calls.SequenceEqual([call]),
                    $"rules: the play group's play again under {where} plays while a look reload's files go in, the body and the clip still there " +
                    $"({string.Join(", ", calls)}) [phase 4 Task 9 (e); review F2]");
            }
            var reloaded = preview;
            var (reloadCalls, _) = Frames(ref reloaded, extra, (reloading, beforeReload), (Gone(reloading), again), (Seen(reloading), afterReload));
            check(reloadCalls.SequenceEqual(["OweRedraw", "Play@AfterReload(3182 A 201 body)", "ReloadDone"]) && reloaded.Taken == GroupStart.ToFrame,
                $"rules: the look reload plays the clip the group's play again waited for, back onto the shared frame ({string.Join(", ", reloadCalls)}) [phase 4 Task 9 (e)]");
            var plain = preview;
            var (plainCalls, _) = Frames(ref plain, extra, (playing with { Grouped = true }, again));
            check(plainCalls.SequenceEqual(["Play@PlayAgain(3182 A 201 body)"]),
                $"rules: without a look reload the play group's play again plays as before ({string.Join(", ", plainCalls)}) [phase 4 Task 9 (e); control]");
            // No target of the rules' (the loader's clip plays; a look reload still running is a stale one's, which plays nothing again): it plays.
            var loader = default(PlaybackState) with { LooksEpoch = 5 };
            var (loaderCalls, _) = Frames(ref loader, extra, (reloading, again));
            check(loaderCalls.SequenceEqual(["Play@PlayAgain(3182 A 201 body)"]),
                $"rules: the play group's play again of the loader's clip plays while a stale look reload's job runs ({string.Join(", ", loaderCalls)}) [phase 4 Task 9 (e); control]");
        }

        // Phase 4 Task 17 (3): a look reload whose redraw returns with the GPose target another character plays the preview again on the
        // reload's own actor by index, as Live's replay (a), not on the actor the play expects the target on, which the playback refuses
        // for the target change ("The GPose target changed. Press Preview again.").
        {
            var reloading = playing with { Looks = true };
            var state = preview;
            var (calls, orders) = Frames(ref state, extra, (reloading, beforeReload), (Retargeted(reloading), afterReload));
            var play = orders.Where(order => order.Act == PlaybackAct.Play).ToArray();
            check(play is [{ Actor: 201, OnActor: true, Owned: true } made] && made.Site == PlaybackSites.AfterReload && calls.Contains("Play@AfterReload(3182 A 201 body)"),
                $"rules: a look reload after the GPose target changed plays the preview again on the reload's own actor, not the target now " +
                $"({string.Join(", ", calls)}; {string.Join(", ", play.Select(order => $"actor {order.Actor} onactor {order.OnActor}"))}) [phase 4 Task 17 (3)]");
        }
    }

    private static void SupersededLines(Action<bool, string> check)
    {
        const string Dumped = "marks.a.trace.txt";
        const string PlayAgain = "| Play@PlayAgain(3124 A 202 body)\n";
        // A ruling stands in as a call the recording holds after the line's own and the rules don't make: the inputs a version 1 replay
        // takes from the line's calls stay as they were.
        static string Ruled(string calls) => calls[..^1] + "; Resume@Resume()\n";
        const string ToggleOff = "| StopDisplay@StopLive(); StopPlayback@StopLive()\n";
        static Dictionary<int, Mark> MarksAt(params (int Line, long Ms, string Name)[] marks) =>
            marks.ToDictionary(mark => mark.Line, mark => new Mark(mark.Ms, mark.Name, "test ruling"));
        foreach (var version in new[] { 1, 2 })
        {
            var text = version == 1 ? MarkedOnce : MarkedTwice;
            var (start, once) = PlaybackTrace.Read(text);
            var ruled = PlaybackTrace.Read(text.Replace(PlayAgain, Ruled(PlayAgain), StringComparison.Ordinal)).Entries;
            var twice = PlaybackTrace.Read(text.Replace(PlayAgain, Ruled(PlayAgain), StringComparison.Ordinal).Replace(ToggleOff, Ruled(ToggleOff), StringComparison.Ordinal)).Entries;
            var (played, off) = version == 1 ? (7, 8) : (10, 11);
            var playAgain = MarksAt((played, once[played - 3].Ms, "Group.PlayAgain"));
            var toggleOff = MarksAt((off, once[off - 3].Ms, "ToggleLive"));
            Dictionary<int, Mark>[] astray = version == 1
                ? [MarksAt((7, 52, "Group.PlayAgain")), MarksAt((7, 51, "Replay")), MarksAt((9, 51, "Group.PlayAgain")), MarksAt((2, 0, "start"))]
                : [MarksAt((10, 69, "Group.PlayAgain")), MarksAt((4, 0, "ToggleLive")), MarksAt((12, 68, "Group.PlayAgain"))];
            (string Name, Func<ImmutableArray<TraceEntry>, IReadOnlyDictionary<int, Mark>, string?> Run)[] consumers = version == 1
                ?
                [
                    ("Replays", (entries, marks) => ReplaysEach(Dumped, start, entries, marks, new HashSet<string>(StringComparer.Ordinal))),
                    ("Whole", (entries, marks) => WholeLines(Dumped, start, entries, marks, null)),
                    ("Versions", (entries, marks) => VersionOne(Dumped, start, entries, marks)),
                ]
                : [("Traces2 Whole", (entries, marks) => ReplayLines(start, entries, null, marks).Wrong)];
            foreach (var (name, run) in consumers)
            {
                check(run(once, NoMarks) == null, $"rules: superseded, {name}: the written recording replays as recorded");
                var refused = run(ruled, NoMarks);
                check(refused != null, $"rules: superseded, {name}: the line the ruling changed, unmarked, fails{(refused == null ? "" : $" ({refused})")}");
                var passed = run(ruled, playAgain);
                check(passed == null, $"rules: superseded, {name}: a marked line that replays otherwise passes, and the replay goes on from its recorded state{(passed == null ? "" : $" ({passed})")}");
                var same = run(once, toggleOff);
                check(same?.Contains("superseded but unchanged: the ruling didn't reach it", StringComparison.Ordinal) == true,
                    $"rules: superseded, {name}: a marked line that replays as recorded fails ({same ?? "passed"})");
                // Versions checks up to the first mark only: the lines after it are Whole's and Replays'.
                if (name != "Versions")
                {
                    var after = run(twice, playAgain);
                    check(after?.StartsWith($"line {off} ", StringComparison.Ordinal) == true,
                        $"rules: superseded, {name}: an unmarked line after a marked one that replays otherwise fails ({after ?? "passed"})");
                }
                foreach (var marks in astray)
                {
                    var unnamed = run(ruled, marks);
                    check(unnamed?.Contains("the mark names no line", StringComparison.Ordinal) == true,
                        $"rules: superseded, {name}: a mark that names no line fails ({string.Join(", ", marks.Select(mark => $"line {mark.Key} {mark.Value.Ms} {mark.Value.Name}"))}: {unnamed ?? "passed"})");
                }
            }

            // The rows a marked line's replay reaches aren't the recording's: Covered doesn't count them.
            var all = new HashSet<string>(StringComparer.Ordinal);
            var kept = new HashSet<string>(StringComparer.Ordinal);
            if (version == 1)
            {
                WholeLines(Dumped, start, once, NoMarks, all);
                WholeLines(Dumped, start, ruled, playAgain, kept);
            }
            else
            {
                ReplayLines(start, once, all);
                ReplayLines(start, ruled, kept, playAgain);
            }
            check(kept.IsSubsetOf(all) && kept.Count < all.Count,
                $"rules: superseded, {(version == 1 ? "" : "Traces2 ")}Whole: a marked line's rows don't count as replayed " +
                $"(left out: {string.Join(", ", all.Except(kept).Order(StringComparer.Ordinal))})");
        }

        // The quiet frames: Live wanted on the toggle's line, with 200 ms to the next, starts Live on a frame between them; marked, they're skipped.
        var (_, slow) = PlaybackTrace.Read(MarkedOnce.Replace("\n1 Update.", "\n200 Update.", StringComparison.Ordinal));
        var quiet = QuietFrames(Dumped, slow, NoMarks, new HashSet<string>(StringComparer.Ordinal), new QuietShown());
        check(quiet?.Contains("after line 3 ", StringComparison.Ordinal) == true,
            $"rules: superseded, Quiet: a quiet frame that calls something fails ({quiet ?? "passed"})");
        check(QuietFrames(Dumped, slow, MarksAt((3, 0, "ToggleLive")), new HashSet<string>(StringComparer.Ordinal), new QuietShown()) == null,
            "rules: superseded, Quiet: no quiet frame is stepped after a marked line");
        check(QuietFrames(Dumped, slow, MarksAt((3, 1, "ToggleLive")), new HashSet<string>(StringComparer.Ordinal), new QuietShown())
                ?.Contains("the mark names no line", StringComparison.Ordinal) == true,
            "rules: superseded, Quiet: a mark that names no line fails");

        // The door rows of a marked Update.Live line are left out.
        var (doorStart, door) = PlaybackTrace.Read(MarkedOnce);
        var rows = DoorRows(Dumped, doorStart, door, NoMarks);
        check(rows.Count > 0 && DoorRows(Dumped, doorStart, door, MarksAt((4, 1, "Update.Live"))).Count == 0,
            $"rules: superseded, DoorRows: a marked Update.Live line's rows are left out ({string.Join(", ", rows)})");
    }

    // The rows the row cases reach and no replay does are the ones RowsOnly names: a row that lost its recording shows.
    private static void Covered(Action<bool, string> check, IReadOnlySet<string> cases, IReadOnlySet<string> replayed)
    {
        var unreached = cases.Where(row => !replayed.Contains(row)).Order(StringComparer.Ordinal).ToArray();
        var named = RowsOnly.Order(StringComparer.Ordinal).ToArray();
        check(unreached.SequenceEqual(named), $"rules: the rows no recording reaches are the ones RowsOnly names{(unreached.SequenceEqual(named) ? "" : $" (unreached: {string.Join(", ", unreached)})")}");
    }

    // The compare's lettering, on two traces that differ only in the stand-ins and the partner's object index, and one that decides otherwise.
    private static void Relettered(Action<bool, string> check)
    {
        static string Dump(params string[][] lines) => PlaybackTrace.Dump(default(TraceState),
            lines.Select((calls, at) => new TraceEntry(at * 16, at == lines.Length - 1 ? PlaybackTrace.Worker : "Update.Live", null, null, [.. calls])));
        var one = Dump(["Play@LiveOwnFile(3182 A 201 body)", "StartDisplay@StartDisplay(201 A)"], ["StartDisplay@StartDisplay(240 B)"], ["Redraw@StopAndRedraw(240)"]);
        var other = Dump(["Play@LiveOwnFile(3182 C 201 body)", "StartDisplay@StartDisplay(201 C)"], ["StartDisplay@StartDisplay(238 A)"], ["Redraw@StopAndRedraw(238)"]);
        var differs = Dump(["Play@LiveOwnFile(3182 C 201 body)", "StartDisplay@StartDisplay(201 A)"], ["StartDisplay@StartDisplay(238 A)"], ["Redraw@StopAndRedraw(238)"]);
        check(!PlaybackTrace.Decisions(one).SequenceEqual(PlaybackTrace.Decisions(other)) && Relettered(one).SequenceEqual(Relettered(other)),
            "trace compare: two recordings that differ only in their stand-ins and a partner's object index compare the same");
        check(!Relettered(one).SequenceEqual(Relettered(differs)), "trace compare: a recording whose calls name another binding compares different");
        check(Relettered(one).SequenceEqual(["Update.Live: Play@LiveOwnFile(3182 A #1 body)", "Update.Live: StartDisplay@StartDisplay(#1 A)",
                  "Update.Live: StartDisplay@StartDisplay(#2 B)", "Worker: Redraw@StopAndRedraw(#2)"]),
            "trace compare: stand-ins and object indexes are named again in order of first appearance");
        var paused = Dump(["Play@AfterReload(3182 A 201 body paused=1.509)"], ["Redraw@StopAndRedraw(201)"]);
        var later = Dump(["Play@AfterReload(3182 C 238 body paused=1.517)"], ["Redraw@StopAndRedraw(238)"]);
        var playing = Dump(["Play@AfterReload(3182 A 201 body)"], ["Redraw@StopAndRedraw(201)"]);
        check(Relettered(paused).SequenceEqual(Relettered(later)) && !Relettered(paused).SequenceEqual(Relettered(playing)) &&
              Relettered(paused)[0] == "Update.Live: Play@AfterReload(3182 A #1 body paused)",
            "trace compare: a paused play compares the same at another held time, and different from a play that doesn't pause");
        // The seek back after a redraw goes to the frame the redraw took the playing clip at, which a run may take a frame later (run 3's
        // redraw-playing-preview sought 1.633 where Traces3 has 1.6): its clip time is left out too; any other call keeps its own.
        var back = Dump(["Seek@AfterRedraw(1.6 A)"], ["Redraw@StopAndRedraw(201)"]);
        var backLater = Dump(["Seek@AfterRedraw(1.633 C)"], ["Redraw@StopAndRedraw(238)"]);
        var userSeek = Dump(["Seek@Seek(1.6 A)"], ["Redraw@StopAndRedraw(201)"]);
        var userSeekLater = Dump(["Seek@Seek(1.633 A)"], ["Redraw@StopAndRedraw(201)"]);
        check(Relettered(back).SequenceEqual(Relettered(backLater)) && !Relettered(back).SequenceEqual(Relettered(userSeek)) &&
              !Relettered(back).SequenceEqual(Relettered(playing)) && !Relettered(userSeek).SequenceEqual(Relettered(userSeekLater)),
            "trace compare: a seek back after a redraw compares the same at another clip time; another call, or another seek at another time, compares different " +
            $"({string.Join(", ", Relettered(back))}; {string.Join(", ", Relettered(backLater))})");
    }

    // With IE_TRACE_COMPARE naming a folder: every <scenario>.<x>.trace.txt in it decides as Traces3's <scenario>.a.trace.txt (phase 3's
    // rules); Traces and Traces2 stay as the record.
    private static void Compared(Action<bool, string> check)
    {
        if (Environment.GetEnvironmentVariable("IE_TRACE_COMPARE") is not { Length: > 0 } folder)
        {
            Console.WriteLine("[SKIP] trace compare: IE_TRACE_COMPARE is not set");
            return;
        }
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.trace.txt") : [];
        check(files.Length > 0, "trace compare: the folder IE_TRACE_COMPARE names holds traces");
        var unstablePath = Path.Combine(Trace3Folder, "unstable.txt");
        var unstable = File.Exists(unstablePath) ? File.ReadAllLines(unstablePath) : [];
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var stem = name[..^".trace.txt".Length];
            var dot = stem.LastIndexOf('.');
            if (dot <= 0)
            {
                check(false, $"trace compare: {name} is named <scenario>.<x>.trace.txt");
                continue;
            }
            var scenario = stem[..dot];
            if (unstable.Any(line => line.StartsWith(scenario + " ", StringComparison.Ordinal) || line == scenario))
                continue;
            var fixture = Path.Combine(Trace3Folder, scenario + ".a.trace.txt");
            if (!File.Exists(fixture))
            {
                check(false, $"trace compare: {name} has a recorded {scenario}.a.trace.txt to compare with");
                continue;
            }
            var now = Relettered(Text(file));
            var then = Relettered(Text(fixture));
            var at = Enumerable.Range(0, Math.Max(now.Length, then.Length)).FirstOrDefault(i => i >= now.Length || i >= then.Length || now[i] != then[i], -1);
            check(at < 0, $"trace compare: {name} decides as {scenario}.a{(at < 0 ? "" : $" (decision {at + 1}: {(at < now.Length ? now[at] : "none")}, recorded {(at < then.Length ? then[at] : "none")})")}");
        }
    }

    // A dump's decisions with its stand-ins and its actors' object indexes named again in order of first appearance, and a paused play's
    // clip time (PlaybackTraceFixture.Decisions) and the seek back after a redraw's left out.
    private static ImmutableArray<string> Relettered(string dump)
    {
        var prints = new Dictionary<string, string>(StringComparer.Ordinal);
        var actors = new Dictionary<string, string>(StringComparer.Ordinal);
        string Print(string standIn) =>
            standIn == "-" ? standIn
            : prints.TryGetValue(standIn, out var named) ? named
            : prints[standIn] = prints.Count < 26 ? ((char)('A' + prints.Count)).ToString() : "F" + (prints.Count + 1).ToString(CultureInfo.InvariantCulture);
        string Actor(string index) =>
            index == "-" ? index : actors.TryGetValue(index, out var named) ? named : actors[index] = "#" + (actors.Count + 1).ToString(CultureInfo.InvariantCulture);
        return [.. PlaybackTraceFixture.Decisions(dump).Select(decision =>
        {
            var split = decision.IndexOf(": ", StringComparison.Ordinal);
            var (name, site, args) = Parsed(decision[(split + 2)..]);
            string[] again = name switch
            {
                "Play" when args.Length == 4 => [args[0], Print(args[1]), Actor(args[2]), args[3]],
                "Play" when args.Length == 5 => [args[0], Print(args[1]), Actor(args[2]), args[3], args[4]],
                // The seek back after a redraw: to the frame the redraw took the clip at, which a run may take a frame apart.
                "Seek" when args.Length == 2 && site == PlaybackSites.AfterRedraw => ["back", Print(args[1])],
                "Seek" when args.Length == 2 => [args[0], Print(args[1])],
                "ShowMod" when args.Length == 2 => [Actor(args[0]), args[1]],
                "Redraw" when args.Length == 1 => [Actor(args[0])],
                "StartDisplay" when args.Length == 2 => [Actor(args[0]), Print(args[1])],
                _ => args,
            };
            return $"{decision[..split]}: {name}@{site}({string.Join(' ', again)})";
        })];
    }

    // Steps each per-frame event 100,000 times on a recorded Live line and prints the time a step: a figure, never a check. Then the
    // shell's path to the trace on a quiet frame: a check that it stores and allocates nothing, and its time.
    private static void Cost(Action<bool, string> check)
    {
        const int Steps = 100_000;
        var live = Recordings().SelectMany(r => r.Entries.Select(line => (r.Name, Line: line)))
            .FirstOrDefault(found => found.Line is { Name: "Update.Live", State.LiveStarted: true, Facts: { Display: true, Clip: not null } });
        if (live.Line is not { State: { } shown, Facts: { } facts } line)
        {
            Console.WriteLine("[INFO] rules cost: no recorded Live line to step on");
            return;
        }
        var state = PlaybackState.From(shown, line.Ms);
        var extra = Extras(line);
        var parts = new List<string>();
        var orders = 0;
        foreach (var kind in PerFrame.Select(frame => frame.Kind).Distinct())
        {
            var happened = new PlaybackEvent(kind);
            orders += PlaybackRules.Step(state, facts, happened, extra).Orders.Length;
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Steps; i++)
                orders += PlaybackRules.Step(state, facts, happened, extra).Orders.Length;
            watch.Stop();
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{kind} {watch.Elapsed.TotalNanoseconds / Steps:0.#} ns"));
        }
        Console.WriteLine($"[INFO] rules cost, a step on {live.Name} at {line.Ms} ms ({orders} orders): {string.Join(", ", parts)}");

        // The hot path: a recorded frame where Live shows the layers, stepped and run through the loop with hands that keep nothing.
        var frame = new PlaybackEvent(Kind.Live);
        var shows = Recordings().SelectMany(r => r.Entries.Select(entry => (r.Name, Line: entry)))
            .FirstOrDefault(found => found.Line is { Name: "Update.Live", State: { } at, Facts: { } seen } &&
                                     PlaybackRules.Step(PlaybackState.From(at, found.Line.Ms), seen, frame, Extras(found.Line)).Orders is [{ Act: PlaybackAct.ShowLayers }]);
        if (shows.Line is not { State: { } shownAt, Facts: { } shownFacts } showsLine)
        {
            Console.WriteLine("[INFO] rules cost: no recorded Live line shows the layers");
            return;
        }
        var start = PlaybackState.From(shownAt, showsLine.Ms);
        var showsExtra = Extras(showsLine);
        var hands = new StillHands(shownFacts, showsExtra);
        var looping = start;
        var stepWatch = Stopwatch.StartNew();
        for (var i = 0; i < Steps; i++)
            PlaybackRules.Step(start, shownFacts, frame, showsExtra);
        stepWatch.Stop();
        var runWatch = new Stopwatch();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        runWatch.Start();
        for (var i = 0; i < Steps; i++)
            PlaybackRunner.Run(ref looping, hands, frame);
        runWatch.Stop();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;

        // The same frame as the shell runs it with its trace: an entry opened, the loop run with hands that hand each step to the trace as
        // the shell's do, the entry ended. The first frame is stored; every one after it is quiet: nothing stored, nothing allocated.
        var trace = new PlaybackTrace(() => showsLine.Ms, () => shownAt, stood: true);
        var noting = new StillHands(shownFacts, showsExtra) { Notes = trace };
        Func<PlaybackFacts?> seen = () => shownFacts;
        var traced = start;
        using (trace.Enter("Update.Live", seen))
            PlaybackRunner.Run(ref traced, noting, frame);
        var stored = PlaybackTrace.Parse(trace.Dump()).Length;
        var traceWatch = new Stopwatch();
        var traceAllocated = GC.GetAllocatedBytesForCurrentThread();
        traceWatch.Start();
        for (var i = 0; i < Steps; i++)
        {
            using (trace.Enter("Update.Live", seen))
                PlaybackRunner.Run(ref traced, noting, frame);
        }
        traceWatch.Stop();
        var traceBytes = GC.GetAllocatedBytesForCurrentThread() - traceAllocated;
        check(traceBytes == 0 && stored == 1 && PlaybackTrace.Parse(trace.Dump()).Length == 1,
            $"rules: a quiet Live frame through the shell's path to the trace stores nothing and allocates nothing ({traceBytes} bytes in {Steps} frames)");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[INFO] rules cost, a frame of Live shown on {shows.Name} at {showsLine.Ms} ms: Step {stepWatch.Elapsed.TotalNanoseconds / Steps:0.#} ns, " +
            $"through the loop {runWatch.Elapsed.TotalNanoseconds / Steps:0.#} ns, {bytes} bytes allocated in {Steps} frames; " +
            $"with the trace's entry and its notes {traceWatch.Elapsed.TotalNanoseconds / Steps:0.#} ns, {traceBytes} bytes allocated"));
    }

    // The recorded traces of one folder (1 Traces, 2 Traces2, 3 Traces3; the line-by-line replays, the quiet frames and the costs read
    // Traces'), in its version of the text (version 1 in Traces, version 2 in the others), by file name, in order.
    private static List<(string Name, TraceState? Start, ImmutableArray<TraceEntry> Entries)> Recordings(int folder = 1)
    {
        var (path, version) = folder switch
        {
            2 => (Trace2Folder, 2),
            3 => (Trace3Folder, 2),
            _ => (TraceFolder, 1),
        };
        var files = Directory.Exists(path) ? Directory.GetFiles(path, "*.trace.txt") : [];
        return [.. files.Order(StringComparer.Ordinal).Select(file => (File: file, Text: Text(file)))
            .Where(read => read.Text.StartsWith($"# playback trace {version}\n", StringComparison.Ordinal))
            .Select(read =>
            {
                var (start, entries) = PlaybackTrace.Read(read.Text);
                return (Path.GetFileName(read.File), start, entries);
            })];
    }

    private static string Text(string file) => File.ReadAllText(file).Replace("\r\n", "\n");

    // A call as the trace writes it, without the play group's mark: its name, its site and its arguments.
    private static (string Name, string Site, string[] Args) Parsed(string call)
    {
        call = Unmarked(call);
        var at = call.IndexOf('@');
        var open = call.IndexOf('(', at);
        var args = call[(open + 1)..^1];
        return (call[..at], call[(at + 1)..open], args.Length == 0 ? [] : args.Split(' '));
    }

    private static string Unmarked(string call) =>
        call.StartsWith("Group.", StringComparison.Ordinal) && call.IndexOf('>') is > 0 and var mark ? call[(mark + 1)..] : call;

    // The calls that only keep the game on the Timeline's playhead and speed, and the ones the play group ordered inside another entry.
    private static bool Mirror(string call) =>
        call.StartsWith("Seek@SyncPlayback(", StringComparison.Ordinal) || call.StartsWith("SetSpeed@KeepSpeed(", StringComparison.Ordinal);

    private static bool Marked(string call) => call.StartsWith("Group.", StringComparison.Ordinal) && call.Contains('>');

    // An order as the port would log its call; any other order as its act's name.
    private static string Written(in PlaybackOrder order) => order.Act switch
    {
        PlaybackAct.Play => $"Play@{order.Site}({PlaybackCallText.Play(order.Timeline, Stand(order.Print), order.Actor, order.Face, order.Flag ? order.Seconds : null)})",
        PlaybackAct.PlayGame => $"Play@{order.Site}({PlaybackCallText.Play(order.Timeline, Stand(null), order.Actor, order.Face)})",
        PlaybackAct.Pause => $"Pause@{order.Site}({PlaybackCallText.Pause(order.Flag)})",
        PlaybackAct.Resume => $"Resume@{order.Site}()",
        PlaybackAct.Seek => $"Seek@{order.Site}({PlaybackCallText.Seek(order.Seconds, Stand(order.Print))})",
        PlaybackAct.StopPlayback => $"StopPlayback@{order.Site}()",
        PlaybackAct.StopDisplay => $"StopDisplay@{order.Site}()",
        PlaybackAct.StartDisplay => $"StartDisplay@{order.Site}({PlaybackCallText.StartDisplay(order.Actor ?? 0, Stand(order.Print))})",
        PlaybackAct.RedrawActor => $"Redraw@{order.Site}({PlaybackCallText.Redraw(order.Actor ?? 0)})",
        PlaybackAct.GiveBack => $"GiveReplayBack@{order.Site}()",
        _ => order.Act.ToString(),
    };

    // The state a test runs on, in a field, so a run inside a call can reach the same one by ref.
    private sealed class Box
    {
        public PlaybackState State;
    }

    // A play group member over the rules' state, as the shell is: its take of the started mark steps TookStarted; the group's calls are logged.
    private sealed class RulesMember(string name, List<string> calls, PlaybackState state, PlaybackFacts facts) : IPlayGroupMember
    {
        public PlaybackState State = state;
        public string ActorName => name;
        public float? PlayedSeconds { get; set; } = 7.33f;
        public float? TimeSeconds { get; set; }
        public bool? AtEnd => false;
        public bool Paused => false;
        public bool OverBody => false;
        public GroupStart TakeStarted()
        {
            var taken = State.Taken;
            State = PlaybackRules.Step(State, facts, new PlaybackEvent(Kind.TookStarted), default).Next;
            return taken;
        }
        public void Seek(float seconds) => calls.Add(FormattableString.Invariant($"{name} seek {seconds:0.##}"));
        public void Hold(float seconds) => calls.Add(FormattableString.Invariant($"{name} hold {seconds:0.##}"));
        public void PlayAgain() => calls.Add($"{name} again");
        public void PlayOver() => calls.Add($"{name} over");
        public void Pause() => calls.Add($"{name} pause");
        public void Resume() => calls.Add($"{name} resume");
    }

    // A step function a test writes: the n-th step gives the n-th answer, from the state it was given; it keeps what each step saw.
    private sealed class Script(params Func<PlaybackState, (PlaybackState Next, PlaybackOrder[] Orders)>[] steps)
    {
        public List<(PlaybackEvent Event, PlaybackState State)> Seen { get; } = [];

        public (PlaybackState Next, ImmutableArray<PlaybackOrder> Orders) Step(PlaybackState state, PlaybackFacts facts, PlaybackEvent happened,
            PlaybackExtra extra, ICollection<string>? rows)
        {
            Seen.Add((happened, state));
            var (next, orders) = steps[Seen.Count - 1](state);
            return (next, [.. orders]);
        }
    }

    /// <summary>
    /// The orders a test's hands carried out: service calls as the port logs them ("Play@Replay(3184 A 201 body)"), every other
    /// order as its act's name; answers come from a queue, Ok when it is empty, but a call written as one in <see cref="Refuse"/> is
    /// refused. A queued Threw is thrown when the order's catch doesn't catch, and returned when it does. Without a Live display a
    /// display's stop writes nothing, as the port logs none. The mod's removal is written as the shell makes its first call: through
    /// StopAndRedraw when it redraws (the actor it names, or the target's when it takes the redraw owed and the facts owe one).
    /// A call that worked leaves the facts as the service is after it (<see cref="After"/>), for a later step of the same run.
    /// </summary>
    private sealed class FakeHands(PlaybackFacts facts, PlaybackExtra extra) : IPlaybackHands
    {
        private PlaybackFacts facts = facts;

        public List<string> Calls { get; } = [];

        // The orders as given, for what their text doesn't show (an order's text, a mirror's mark).
        public List<PlaybackOrder> Orders { get; } = [];

        public Queue<(Answer Answer, string? Text)> Answers { get; } = new();

        public HashSet<string> Refuse { get; init; } = [];

        // The answers given by act, whatever the queue holds: the content side's to Prepare, the service's to StartWaiting and StopEnded.
        public Dictionary<PlaybackAct, (Answer Answer, string? Text)> Given { get; } = [];

        // A look reload's first call as the line holds it (the file count is the content side's), written for its LookReload.
        public string? LookCall { get; init; }

        // What the shell's method the order calls does besides the call, after the call is written: a nested run, a read.
        public Action<PlaybackOrder>? During { get; init; }

        // The shell's StartPreview, which StartWaiting calls: the preview's press, stepped on the same state (never a face's here).
        public Action<PlaybackEvent>? Nest { get; set; }

        // The trace the steps and the calls go to, as the shell hands them to its own.
        public PlaybackTrace? Notes { get; init; }

        public int FactsAsked { get; private set; }

        public PlaybackFacts Facts()
        {
            FactsAsked++;
            return facts;
        }

        public PlaybackExtra Extra() => extra;

        public void Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts given, in PlaybackExtra extras) =>
            Notes?.Stepping(before, happened, given, extras);

        public void Done(in PlaybackOrder order, Answer answer) => Notes?.Done(answer);

        public void Stepped(in PlaybackState after) => Notes?.Stepped(after);

        public (Answer Answer, string? Text) Do(in PlaybackOrder order)
        {
            var written = order.Act switch
            {
                PlaybackAct.RemoveMod => (order.Flag ? facts.Redrawn : true) && order.Actor != null
                    ? $"StopMod@{PlaybackSites.StopAndRedraw}()" : $"StopMod@{order.Site}()",
                PlaybackAct.LookReload when LookCall != null => LookCall,
                _ => Written(order),
            };
            if (order.Act != PlaybackAct.StopDisplay || !extra.NoDisplay)
            {
                Calls.Add(written);
                // A port call is logged into the trace as the port logs it.
                if (Notes != null && written.Contains('@'))
                {
                    var (name, site, args) = Parsed(written);
                    Notes.Call(name, site, string.Join(' ', args));
                }
            }
            Orders.Add(order);
            During?.Invoke(order);
            if (order.Act == PlaybackAct.StartWaiting)
                Nest?.Invoke(new PlaybackEvent(Kind.PreviewPressed));
            if (Refuse.Contains(written))
                return (Answer.No, "?");
            if (Given.TryGetValue(order.Act, out var given))
                return given;
            var (answer, text) = Answers.Count > 0 ? Answers.Dequeue() : (Answer.Ok, null);
            if (answer == Answer.Threw && order.Catch == OrderCatch.None)
                throw new InvalidOperationException(text);
            if (answer != Answer.Threw)
                facts = After(facts, order);
            return (answer, text);
        }

        /// <summary>
        /// What a call leaves the services at, as they read right after it: a stopped playback is gone (AnimationPlayback.Stop ends its
        /// session first), a stopped display too; the mod's removal runs on a task, so the mod reads as it was, its stop running, and the
        /// redraw owed is gone once taken or dropped; a read asked for another version of the motion runs, nothing decoded yet (as
        /// MotionDecode.Ensure leaves it). Every other order leaves the facts as they are.
        /// </summary>
        private static PlaybackFacts After(PlaybackFacts facts, in PlaybackOrder order) => order.Act switch
        {
            PlaybackAct.StopPlayback => facts with { Active = false, Paused = false, Control = false, AtEnd = null },
            PlaybackAct.StopDisplay => facts with { Display = false },
            PlaybackAct.RemoveMod => facts with { Stopping = true, Redrawn = facts.Redrawn && !order.Flag },
            PlaybackAct.DropRedraw => facts with { Redrawn = false },
            PlaybackAct.Build => facts with { Building = true },
            PlaybackAct.EnsureRead when facts.Clip is { Key: not ReadKey.Same } clip =>
                facts with { Clip = clip with { Key = ReadKey.Same, Reading = true, Decoded = false, NewMotion = false } },
            _ => facts,
        };
    }

    // Hands that keep nothing, for what a frame allocates: the facts and extras given, every call answered Ok; with a trace, each step
    // handed to it as the shell hands its own.
    private sealed class StillHands(PlaybackFacts facts, PlaybackExtra extra) : IPlaybackHands
    {
        public int Carried { get; private set; }

        public PlaybackTrace? Notes { get; init; }

        public PlaybackFacts Facts() => facts;

        public PlaybackExtra Extra() => extra;

        public (Answer Answer, string? Text) Do(in PlaybackOrder order)
        {
            Carried++;
            return (Answer.Ok, null);
        }

        public void Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts given, in PlaybackExtra extras) =>
            Notes?.Stepping(before, happened, given, extras);

        public void Done(in PlaybackOrder order, Answer answer) => Notes?.Done(answer);

        public void Stepped(in PlaybackState after) => Notes?.Stepped(after);
    }

    /// <summary>
    /// Hands that replay a version 2 recording with nothing inferred: each step takes its line's facts and extras, in the order the lines
    /// began, and is checked against the line's event; an order's call is checked against the line's next one and answered as written
    /// after it (<c>=no</c>, <c>=threw</c>), an asked order (or one whose throw is stepped) as its run's next step was given; a run inside
    /// a run starts in the order its line names. After a step its calls and its state are the line's.
    /// </summary>
    private sealed class LineHands(ImmutableArray<TraceEntry> lines, Box box, ICollection<string>? rows) : IPlaybackHands
    {
        // The steps under way: the line each is, its orders carried out, its line's calls made, and whether a stop owes the redraw (the
        // shell reads it at the mod's removal: the step's facts', then as its orders set and clear it).
        private readonly List<(int Line, int Done, int Made, bool Redrawn)> frames = [];
        private int end;

        public int Cursor { get; set; }

        public string? Wrong { get; private set; }

        // The calls the entry's steps made, as the port would log them.
        public List<string> Calls { get; } = [];

        // Where the entry's steps add the rows they reach: none for a superseded entry.
        public ICollection<string>? Rows { get; private set; } = rows;

        /// <summary>
        /// The entry on the lines from <paramref name="from"/> to before <paramref name="to"/> is replayed next, its rows into
        /// <paramref name="reached"/>.
        /// </summary>
        public void Begin(int from, int to, ICollection<string>? reached)
        {
            Cursor = from;
            end = to;
            Rows = reached;
            Calls.Clear();
        }

        public void Fail(string why) => Wrong ??= why;

        /// <summary>A superseded entry replayed otherwise, as it must: what it failed on is forgotten, and the next entry replays as any.</summary>
        public void Recover()
        {
            Wrong = null;
            frames.Clear();
        }

        private TraceEntry? Next => Cursor < end && lines[Cursor].Step != null ? lines[Cursor] : null;

        public PlaybackFacts Facts() => Next?.Facts ?? PlaybackFacts.Unknown;

        public PlaybackExtra Extra() => Next?.Step?.Extra ?? default;

        public void Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts given, in PlaybackExtra extras)
        {
            if (Next is not { Step: { } step } line)
            {
                Fail($"line {Cursor + 3}: a {happened.Kind} step the recording doesn't have");
                frames.Add((-1, 0, 0, false));
                return;
            }
            var made = PlaybackStepText.Text(new TraceStep(PlaybackStepText.Relative(happened, before), step.Extra), line.Ms);
            var recorded = PlaybackStepText.Text(step, line.Ms);
            if (made != recorded)
                Fail($"line {Cursor + 3} ({line.Ms} {line.Name}): stepped {made}, recorded {recorded}");
            frames.Add((Cursor, 0, 0, line.Facts?.Redrawn == true));
            Cursor++;
        }

        public (Answer Answer, string? Text) Do(in PlaybackOrder order)
        {
            var (at, done, made, redrawn) = frames[^1];
            if (at < 0)
                return (Answer.Ok, null);
            // The redraw a stop owes, as the shell's own field: set by OweRedraw, cleared by DropRedraw and by a removal that takes it.
            var owed = order.Act switch
            {
                PlaybackAct.OweRedraw => true,
                PlaybackAct.DropRedraw => false,
                PlaybackAct.RemoveMod when order.Flag => false,
                _ => redrawn,
            };
            frames[^1] = (at, done, made, owed);
            var line = lines[at];
            var answer = Answer.Ok;
            string? text = null;
            string? recorded = null;
            var recordedAnswer = Answer.Ok;
            if (made < line.Calls.Length)
            {
                var (call, given) = PlaybackStepText.Split(line.Calls[made]);
                (recorded, recordedAnswer) = (Unmarked(call), given);
            }
            if (Logged(order, line.Step!.Value.Extra, redrawn, recorded) is { } logged)
            {
                if (recorded != logged)
                    Fail($"line {at + 3} ({line.Ms} {line.Name}): called {logged}, recorded {recorded ?? "nothing"}");
                Calls.Add(logged);
                frames[^1] = (at, done, made + 1, owed);
                answer = recordedAnswer;
                text = answer == Answer.Threw ? "?" : null;
            }
            if (order.Asks || order.Catch == OrderCatch.Answer)
            {
                if (Answered(at, order) is { } given)
                    (answer, text) = given;
                else if (order.Asks)
                    Fail($"line {at + 3} ({line.Ms} {line.Name}): its asked {order.Act} has no answer after it");
            }
            // The runs inside this one, as the lines after it name them.
            while (Wrong == null && Cursor < end && lines[Cursor] is { Step: { } inner, Place: var place } &&
                   place.Depth == line.Place.Depth + 1 && place.Under == done + 1)
                PlaybackRunner.Run(ref box.State, this, PlaybackStepText.Absolute(inner.Event, box.State), Rows);
            if (answer == Answer.Threw && order.Catch == OrderCatch.None)
                throw new InvalidOperationException("?");
            return (answer, text);
        }

        public void Done(in PlaybackOrder order, Answer answer)
        {
            var (at, done, made, redrawn) = frames[^1];
            frames[^1] = (at, done + 1, made, redrawn);
        }

        public void Stepped(in PlaybackState after)
        {
            var (at, _, made, _) = frames[^1];
            frames.RemoveAt(frames.Count - 1);
            if (at < 0)
                return;
            var line = lines[at];
            if (made != line.Calls.Length)
                Fail($"line {at + 3} ({line.Ms} {line.Name}): made {made} of its {line.Calls.Length} calls");
            else if (line.State is { } state && after.Shown(Stand) != state)
                Fail($"line {at + 3} ({line.Ms} {line.Name}): left {after.Shown(Stand).Text()}, recorded {state.Text()}");
        }

        // The answer the run's next step was given, when it is this order's: the first line after the step's own runs inside it, at its
        // level. An order that doesn't ask is answered there only by a throw.
        private (Answer Answer, string? Text)? Answered(int at, in PlaybackOrder order)
        {
            var depth = lines[at].Place.Depth;
            for (var i = at + 1; i < end; i++)
            {
                var place = lines[i].Place;
                if (place.Depth > depth)
                    continue;
                return place.Depth == depth && lines[i].Step is { Event: { Kind: Kind.Answered } answered } && answered.Asked.Act == order.Act &&
                       (order.Asks || answered.Answer == Answer.Threw)
                    ? (answered.Answer, answered.Text)
                    : null;
            }
            return null;
        }
    }

    // The call the port logs for an order, as Written gives it (a display's only with a display); the mod's removal through
    // StopAndRedraw when it redraws (the actor it names, or the target's when it takes the redraw a stop owes and one is owed); for a look
    // reload's first call, which the content side's own state names, the recorded call when it is one of its; null for an order the port
    // logs nothing for.
    private static string? Logged(in PlaybackOrder order, in PlaybackExtra extra, bool redrawn, string? recorded) => order.Act switch
    {
        PlaybackAct.Play or PlaybackAct.PlayGame or PlaybackAct.Pause or PlaybackAct.Resume or PlaybackAct.Seek or PlaybackAct.StopPlayback or
            PlaybackAct.RedrawActor or PlaybackAct.GiveBack => Written(order),
        PlaybackAct.StopDisplay or PlaybackAct.StartDisplay => extra.NoDisplay ? null : Written(order),
        PlaybackAct.RemoveMod => (order.Flag ? redrawn : true) && order.Actor != null
            ? $"StopMod@{PlaybackSites.StopAndRedraw}()" : $"StopMod@{order.Site}()",
        PlaybackAct.LookReload => recorded is { } call && (call.StartsWith($"ShowMod@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal) ||
                                                          call.StartsWith($"StopMod@{PlaybackSites.ShowAndReload}(", StringComparison.Ordinal))
            ? call
            : $"ShowMod@{PlaybackSites.ShowAndReload}()",
        _ => null,
    };
}
