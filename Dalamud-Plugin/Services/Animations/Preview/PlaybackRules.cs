using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// Everything the rules carry from one step to the next: the target (binding, timeline, actor, face, loop), the playback's and Live's
/// flags, the deadline of the wait for the body (clock ms), the errors' texts, the built preview Live runs over (its length in
/// frames, as LiveLength gives it) and the epochs of the build and of the looks. Bindings are the real fingerprints in the plugin and
/// the trace's stand-ins in a replay: the rules only compare them and test them for null or empty. <see cref="Shown"/> is what the
/// trace shows of it.
/// <para>
/// A redraw from outside (design 5.6, ruling Q2): <see cref="Away"/> is the frame the clip was on when such a redraw took its body,
/// kept until it plays again (under a plain preview it is also what owes that play; under Live, LiveRedrawn owes it and the frame is
/// kept only for a clip playing alone past its start). <see cref="Again"/> is the clip time in seconds a playing clip played again goes to
/// once its control shows: a play binds the clip a frame or more later, and a seek before that finds nothing to move.
/// </para>
/// <para>
/// A paused clip played again after a redraw, from outside or a look reload's, is paused in its play at the playback's held clip time
/// (cells 6, 8; the order's seconds), which the playback holds from then on: the rules keep no hold. <see cref="ReloadHold"/> is the frame
/// the rules held such a clip at before (phase 2, <c>hold=</c> in the recordings), read and shown so the recordings replay; nothing sets it
/// now, and Live's start and a look reload's play clear it, as they replaced it before (ruling D: the newest redraw's held time replaces
/// an older hold).
/// </para>
/// <para>
/// The one wait for the body after every redraw (rulings Q3, Q6, the slow redraw): <see cref="DrawWaitUntil"/> is its deadline, waiting until
/// the character shows. A job whose redraw returned before the character showed owes its step until then: the build's play
/// (<see cref="BuildOwed"/>, what it plays) and a look reload's step after its redraw (<see cref="ReloadOwed"/>). One redraw has one
/// deadline: once a wait went on at it with the character drawn and not shown (hidden in GPose), <see cref="PastDeadline"/>, the waits
/// after it for the same body go on as soon as it is drawn, until the character shows or a redraw takes the body again (review F1). A save's
/// job whose stop redrew the character owes its start to the redraw's end (<see cref="SaveOwed"/>, cell 14), on the same deadline: the save
/// starts once the character is drawn again, not shown; no end of the preview but the window's close lets it start sooner.
/// </para>
/// <para>
/// The play group's started mark (<see cref="MemberStarted"/>, cell 9) says how the clip started (<see cref="StartedAs"/>, which counts and
/// shows only with the mark; none is from frame 0): played again after a redraw (back onto the shared frame), or with no play of its own.
/// <see cref="LiveReloaded"/>: Live started over a built preview let go of its display for a look reload, whose play puts the build back onto
/// the shared frame and tells the play group so, so Live's display starting again after it is no start of its own (review M2, the user's
/// ruling 2026-11-26: in a group a look reload goes onto the shared frame under Preview and Live alike). It goes once Live starts again, when
/// Live comes on or ends and with the looks forgotten (the reload's epoch gone). The trace shows it (<c>livereloaded</c>).
/// </para>
/// <para>
/// <see cref="UnavailableAtTurn"/>: the text a wait's turn ended on with no playback (why it is unavailable), the preview error then; it goes
/// once playback is available again, with that error unless another replaced it (phase 4 Task 5 (c)). The trace shows only that it is set
/// (<c>turnunavailable</c>), as it shows the errors. <see cref="JobEpoch"/>: the build's epoch the running job was started on; an end of the
/// preview since moved <see cref="BuildEpoch"/> on, so a job that fails then is no longer this preview's (review F1). Not shown, as the epochs
/// aren't.
/// </para>
/// </summary>
internal readonly record struct PlaybackState(
    string? Print, ushort Timeline, ushort? Actor, bool Face, bool Loop, bool RepeatArmed, bool Job, bool Waiting,
    bool LiveWanted, bool LiveStarted, bool LiveRedrawn, bool LiveAfterPreview, bool LiveLooks, long? DrawWaitUntil, int? ReloadHold,
    bool MemberStarted, string? PreviewError, string? LiveError, LiveOver? LivePreview, int BuildEpoch, int LooksEpoch, int? Away = null,
    float? Again = null, OwedPlay? BuildOwed = null, bool ReloadOwed = false, bool PastDeadline = false, GroupStart StartedAs = GroupStart.None,
    bool SaveOwed = false, string? UnavailableAtTurn = null, int JobEpoch = 0, bool LiveReloaded = false, ushort? HeldRedraw = null)
{
    // The wait for the body, from the first frame without the character shown; a deadline read back from a trace, which shows only that
    // one is set, ends this long after the line.
    internal const long DrawWait = 10_000;

    /// <summary>
    /// The state as the trace shows it: the bindings through <paramref name="stand"/>, <see cref="Print"/> first, then the built
    /// preview's (a binding set but empty is the stand-in of an empty one); a deadline and an error only as set; no epoch; the clip time
    /// to go back to in whole milliseconds.
    /// </summary>
    public TraceState Shown(Func<string?, string> stand) =>
        new(Print is { } print ? stand(print) : null, Timeline, Actor, Face, Loop, RepeatArmed, Job, Waiting, LiveWanted, LiveStarted,
            LiveRedrawn, LiveAfterPreview, LiveLooks, DrawWaitUntil != null, ReloadHold, MemberStarted, PreviewError != null, LiveError != null,
            LivePreview is { } over ? over with { Print = stand(over.Print) } : null, Away, Again is { } again ? (int)MathF.Round(again * 1000) : null,
            BuildOwed is { } owed ? owed with { Print = stand(owed.Print) } : null, ReloadOwed, PastDeadline,
            MemberStarted ? StartedAs : GroupStart.None, SaveOwed, UnavailableAtTurn != null, LiveReloaded, HeldRedraw);

    /// <summary>What the play group's take of the started mark finds: how the clip started, or none without the mark.</summary>
    public GroupStart Taken => !MemberStarted ? GroupStart.None : StartedAs == GroupStart.None ? GroupStart.FromStart : StartedAs;

    /// <summary>
    /// A replay's seed from what a trace shows: <c>-</c> reads back as an empty binding, a set error as <c>?</c> (a wait's turn's why too,
    /// so it matches the preview error it was, and clears it at GPose's return), a set deadline as <paramref name="now"/> plus Live's 10 s
    /// wait; the epochs are 0, the job's too.
    /// </summary>
    public static PlaybackState From(TraceState shown, long now) =>
        new(Read(shown.Print), shown.Timeline, shown.Actor, shown.Face, shown.Loop, shown.RepeatArmed, shown.Job, shown.Waiting, shown.LiveWanted,
            shown.LiveStarted, shown.LiveRedrawn, shown.LiveAfterPreview, shown.LiveLooks, shown.DrawWait ? now + DrawWait : null, shown.ReloadHold,
            shown.MemberStarted, shown.PreviewError ? "?" : null, shown.LiveError ? "?" : null,
            shown.LivePreview is { } over ? over with { Print = Read(over.Print)! } : null, 0, 0, shown.Away, shown.Again is { } ms ? ms / 1000f : null,
            shown.BuildOwed is { } owed ? owed with { Print = Read(owed.Print)! } : null, shown.ReloadOwed, shown.PastDeadline, shown.StartedAs, shown.SaveOwed,
            shown.UnavailableAtTurn ? "?" : null, LiveReloaded: shown.LiveReloaded, HeldRedraw: shown.HeldRedraw);

    private static string? Read(string? standIn) => standIn == "-" ? "" : standIn;
}

/// <summary>What a service call gave: nothing asked yet, it worked, it refused, or it threw (only where the order's catch catches).</summary>
internal enum Answer : byte
{
    None,
    Ok,
    No,
    Threw,
}

/// <summary>
/// What happened, one kind per decision point of the shell's entries (the trace's entry name in brackets), and the answer to an
/// asking order. The play group's callbacks are stepped inside the entry of the member that pressed.
/// </summary>
internal enum PlaybackEventKind : byte
{
    None,
    // Poll
    Poll,
    // Update.Relive, Update.Sync, Update.Live, Update.Looks (LooksEnded: Flag, Live's update with looks; Epoch, the update's; Answer, Ok
    // when it ended well, Threw with the fault's text, None when cancelled. LooksSettled: Flag, for Live; Text, why its files can't be made).
    // SyncHold is no longer stepped (phase 3 Task 5): it stays for the recordings that hold it, and decides nothing.
    Relive,
    SyncHold,
    SyncEnd,
    Live,
    LooksEnded,
    LooksSettled,
    // StartPreview (Flag: Live over it once it plays, a face opened on its own), QueuePreview, ToggleLive, StartLive
    PreviewPressed,
    PreviewQueued,
    LiveToggled,
    LiveOn,
    // TogglePlay, PauseForStep, SetPlaying.On and .Off, Replay and Replay.Play
    PlayToggled,
    StepPause,
    PlayingSet,
    BackToStart,
    // Group.Seek, .Hold, .PlayAgain, .Pause, .Resume, .TakeStarted
    GroupSeek,
    GroupHold,
    GroupPlayAgain,
    GroupPause,
    GroupResume,
    TookStarted,
    // Job.BuildPlay, Job.BeforeReload, Job.AfterReload
    BuildPlay,
    BeforeReload,
    AfterReload,
    // Stop and Stop.Keep, ActorGone, StopTemporaryMod, StopClip
    Stop,
    ActorGone,
    ModOff,
    SaveStop,
    // PlayGameClip, Redraw
    GameClip,
    ReloadRedraw,
    // An asking order's answer (PlaybackEvent.Asked, Answer, Text).
    Answered,
    // Live ends (Flag: it keeps playing): StopLive's own event, which a test script calls.
    EndLive,
    // OutsidePlay: another play comes on the workspace's playback or actor, the Physics window's walk or run (cell 23).
    OutsidePlay,
    // Job.SaveWait: a save's job, the preview's removal it took ended, starts once that stop's redraw has ended (Flag: it redrew; cell 14).
    SaveWait,
    // ReleaseSave: the window closes, so a save waiting for its stop's redraw starts now (cell 14).
    SaveReleased,
    // ForgetRelive: an outside play ended Live on every actor, so Live doesn't come back here by itself over a build (review R-F2).
    ReliveForgotten,
    // HandOver: a face opens over the body's built preview, which plays on under it; the mod comes down without its redraw, held for later.
    HandOver,
}

/// <summary>
/// What happened. One kind per decision point; the payload fields a kind doesn't use stay at their defaults. An
/// <see cref="PlaybackEventKind.Answered"/> event carries the order that asked, its answer and the service's text.
/// </summary>
internal readonly record struct PlaybackEvent(PlaybackEventKind Kind, bool Flag = false, int Epoch = 0, float Seconds = 0,
    ushort Timeline = 0, string? Print = null, ushort? Actor = null, bool Face = false, bool Loop = false,
    PlaybackOrder Asked = default, Answer Answer = Answer.None, string? Text = null);

/// <summary>
/// What an order does. The service calls: <see cref="Play"/> is the target's play (timeline, binding, expected actor, face; with
/// <see cref="PlaybackOrder.Flag"/>, paused in its own call at <see cref="PlaybackOrder.Seconds"/>, a paused clip after a redraw);
/// <see cref="PlayGame"/> a game animation's, as <c>PlayGameClip</c> plays it (no binding, no expected actor, the actor index);
/// <see cref="Pause"/>'s flag holds the sounds; <see cref="Seek"/> goes to seconds on a binding; <see cref="StartDisplay"/> starts Live's
/// display on the actor and binding, with the editor's content the shell holds for the run. The rest are the shell's own:
/// <see cref="Publish"/> the built preview's files and looks, <see cref="LearnProps"/> the props whose attach point is unknown on the
/// actor, <see cref="ForgetDocument"/> the previewed document and skeleton, the play group's <see cref="GroupToggle"/>,
/// <see cref="GroupPause"/>, <see cref="GroupReplay"/> and <see cref="GroupFrame"/> (to seconds), the editor's
/// <see cref="Playhead"/> (to the frame; with the flag the group mirror's mark too), the frame last <see cref="Sought"/>, Reload's
/// <see cref="RedrawActor"/> of the order's actor (its task handed back to the caller), the redraw a stop owes once a look reload
/// redrew the character (<see cref="OweRedraw"/>, which also tells the reload's job to go on), and <see cref="ForgetMotion"/>, the
/// decoded motion the display was started on. The End
/// door's: <see cref="ForgetBuilt"/>, what the preview was built with (its document, skeleton choice and link prints);
/// <see cref="ForgetLooks"/>, the content side's looks shown with it; <see cref="ClearMember"/>, out of the play group;
/// <see cref="BackToBuilt"/>, the previewed document back to the built one once Live over it ends; <see cref="ClearFiles"/>, the
/// game paths the preview held on its collection (asked where the mod is read again after it); <see cref="RemoveMod"/>, the mod's
/// removal on the jobs' threads, its first call made at once (with the flag, taking the redraw a stop owes for the order's actor,
/// read and cleared then; without it, redrawing the order's actor when one is named); <see cref="DropRedraw"/>, the redraw owed
/// dropped; and <see cref="DropDocument"/>, the previewed document alone. Live's: <see cref="EnsureRead"/>, the clip's motion read
/// unless that version is read or being read (asked inside Live's gates, with the flag for a motion that changed);
/// <see cref="ReadAgain"/>, a clip whose last read failed may be read again; <see cref="ForgetStale"/>, the preview's stale check made
/// anew; and <see cref="ShowLayers"/>, the document's layers handed to the display, every frame Live shows. The build's: <see cref="Wait"/>,
/// the preview's arguments kept as the waiting one's (the flag: Live over it); <see cref="Prepare"/>, the content half of a preview's start
/// for the order's actor, asked (ready, or No with the refusal's text; the flag: Live over it); <see cref="SetFiles"/>, the game paths the
/// preview's files take on its collection; <see cref="Build"/>, the build's start on the epoch in <see cref="PlaybackOrder.Frame"/>;
/// <see cref="StartWaiting"/>, the waiting preview started with its kept arguments, asked (Ok while the animation service runs a job
/// then); <see cref="StopEnded"/>, the mod's removal that ended taken, asked (No with the fault's text); <see cref="ShowLooks"/>, an
/// ended look update's looks as the ones shown; and <see cref="LookReload"/>, a look update on the epoch in
/// <see cref="PlaybackOrder.Frame"/> (the flag: for Live), its first call made at once.
/// </summary>
internal enum PlaybackAct : byte
{
    None,
    Play,
    PlayGame,
    Pause,
    Resume,
    Seek,
    StopPlayback,
    StopDisplay,
    StartDisplay,
    Publish,
    LearnProps,
    ForgetDocument,
    GroupToggle,
    GroupPause,
    GroupReplay,
    GroupFrame,
    Playhead,
    Sought,
    RedrawActor,
    OweRedraw,
    ForgetMotion,
    ForgetBuilt,
    ForgetLooks,
    ClearMember,
    BackToBuilt,
    ClearFiles,
    RemoveMod,
    DropRedraw,
    DropDocument,
    EnsureRead,
    ReadAgain,
    ForgetStale,
    ShowLayers,
    Wait,
    Prepare,
    SetFiles,
    Build,
    StartWaiting,
    StopEnded,
    ShowLooks,
    LookReload,
    // The playback plays the clip again after a redraw itself from now on: the rules let go of a target that plays on (design 5.6).
    GiveBack,
    // The build's job goes on and ends (with the flag: its play ran and played), and a look reload's job ends: their step after their
    // redraw was owed until the character showed, and they keep the services busy until then (Review Focus 4).
    BuildDone,
    ReloadDone,
    // A save's job starts (cell 14): its wait for the character its stop redrew is over or given up, or the preview ended meanwhile.
    SaveDone,
    // The waiting preview's kept arguments lose Live over it once it plays (review R-F2).
    WaitWithoutLive,
}

/// <summary>Why Preview can't start now (<see cref="PlaybackRules.PreviewBlock(in PlaybackState, PlaybackFacts, in PlaybackExtra)"/>).</summary>
internal enum PreviewRefusal : byte
{
    None,
    Unavailable,
    PastEnd,
    Saving,
    Building,
    EditRunning,
    PreviewBusy,
}

/// <summary>Why Live can't come on, or ends under way (<see cref="PlaybackRules.LiveBlock(in PlaybackState, PlaybackFacts, in PlaybackExtra)"/>).</summary>
internal enum LiveRefusal : byte
{
    None,
    NoDisplay,
    Standalone,
    Unavailable,
    Busy,
    NoSkeleton,
    FileChanged,
    Building,
}

/// <summary>
/// What a throw of the order's call does, one per kind of call site today. <see cref="None"/>: it goes to the caller.
/// <see cref="Guarded"/>: <c>PlaybackCall</c>, folded with <see cref="PlaybackRules.Guarded"/>. <see cref="StopNote"/>: Stop's own
/// stop sets the preview error. <see cref="LiveNote"/>: StopLive's calls set the Live error and the later ones are skipped.
/// <see cref="Answer"/>: UpdateLive's <c>try</c>, the rest dropped and the throw stepped as the answer.
/// </summary>
internal enum OrderCatch : byte
{
    None,
    Guarded,
    StopNote,
    LiveNote,
    Answer,
}

/// <summary>
/// One thing the shell does. <paramref name="Site"/> is the call site the port logs (<see cref="PlaybackSites"/>). An asking order
/// is the last of its list: its answer comes back as an <see cref="PlaybackEventKind.Answered"/> event. <paramref name="Owned"/> marks
/// a play of the rules' own target (a preview, Live): the playback leaves its replay after a redraw from outside to the rules
/// (design 5.6); a game animation's play, and the play group's play again of a clip the loader played, leave it to the playback.
/// <paramref name="OnActor"/>: a play goes to its <see cref="PlaybackOrder.Actor"/> whoever the GPose target is now, as the playback's
/// own replay after a redraw played it; without it the actor is the one the play expects to find the target on.
/// </summary>
internal readonly record struct PlaybackOrder(PlaybackAct Act, string Site = "", ushort Timeline = 0, string? Print = null,
    ushort? Actor = null, bool Face = false, bool Flag = false, float Seconds = 0, int Frame = 0, string? Text = null,
    OrderCatch Catch = OrderCatch.None, bool Asks = false, bool Owned = false, bool OnActor = false);

/// <summary>
/// What a step needs that the phase 1 trace text doesn't hold: the clock (ms), the binding the game plays for the play group,
/// the workspace's actor, whether the play group plays, whether there is no Live display, whether the open clip is a face and a
/// face opened on its own, the built preview's changed length, the frame last sought and the texts of why playback is
/// unavailable, the skeleton's reason, the face's problem and the Live display's error; the animation service's status when its
/// last job failed, and whether the mod's removal has ended and isn't taken yet.
/// </summary>
internal readonly record struct PlaybackExtra(long Now, string? Played, ushort? SessionActor, bool GroupPlaying, bool NoDisplay,
    bool FaceClip, bool Carried, int? BuiltFrames, int Sought, string? Unavailable, string? Skeleton, string? FaceProblem, string? DisplayError = null,
    string? BuildFailed = null, bool StopEnded = false);

/// <summary>The call sites the port logs, as the recordings hold them: an order names one, and the shell passes it to the port.</summary>
internal static class PlaybackSites
{
    public const string StartPreview = "StartPreview";
    public const string TogglePlay = "TogglePlay";
    public const string Replay = "Replay";
    public const string PlayAgain = "PlayAgain";
    public const string AfterReload = "AfterReload";
    public const string LiveOverPreview = "LiveOverPreview";
    public const string LiveOwnFile = "LiveOwnFile";
    public const string SyncPlayback = "SyncPlayback";
    public const string PauseForStep = "PauseForStep";
    public const string Pause = "Pause";
    public const string Resume = "Resume";
    public const string Seek = "Seek";
    public const string Hold = "Hold";
    public const string Stop = "Stop";
    public const string StopLive = "StopLive";
    public const string UpdateLive = "UpdateLive";
    public const string BeforeReload = "BeforeReload";
    public const string StopTemporaryMod = "StopTemporaryMod";
    public const string StopAndRedraw = "StopAndRedraw";
    public const string ShowAndReload = "ShowAndReload";
    public const string StartDisplay = "StartDisplay";
    public const string PlayGameClip = "PlayGameClip";
    public const string Redraw = "Redraw";
    public const string StopClip = "StopClip";
    // The rules' own play after a redraw from outside, and its pause and its seek back to the frame (phase 3, design 5.6).
    public const string AfterRedraw = "AfterRedraw";
    // Poll's own call: the replay given back when the service ended the preview while its clip plays on.
    public const string Poll = "Poll";
}

/// <summary>
/// The Timeline's playback decisions, pure: <see cref="Step"/> reads nothing but its arguments and returns the next state with the
/// orders the shell carries out, in order; every state change the runner makes after an order goes through a function here.
/// </summary>
internal static class PlaybackRules
{
    // Live's texts: why it can't come on, or why it ended.
    public const string LiveUnavailable = "Live edits are unavailable.";
    public const string FaceUneditable = "This expression's face can't be edited.";
    public const string SaveRunning = "Wait for the save to finish.";
    public const string SkeletonUnknown = "This animation's skeleton isn't known yet.";
    public const string FileChanged = "This file changed in your mods.";
    public const string ClipChanged = "The clip changed. Turn Live on again.";
    public const string EnterGPose = "Enter GPose to show your edits live.";
    public const string LiveStopped = "Live stopped.";
    public const string ReadFailed = "Couldn't read the motion: ";

    // The preview's texts: why it can't start, and why it failed.
    public const string PastEnd = "Past this clip's end.";
    public const string PreviewBuilding = "The preview is being built.";
    public const string EditRunning = "Another edit is running. Wait for it to finish.";
    public const string PreviewBusy = "The preview is busy.";
    // A waiting preview's hold other than a save (ruling 2026-11-27): Blender's motion being read in.
    public const string BlenderMotionRunning = "Wait for the Blender motion to finish.";

    // What a busy clip's hold says, for a waiting preview and for Live alike (rulings 2026-11-27).
    private static string HoldText(ClipHold hold) => hold switch
    {
        ClipHold.BlenderMotion => BlenderMotionRunning,
        _ => SaveRunning,
    };
    public const string PreviewNoActor = "Enter GPose to play the preview.";
    public const string RemovalFailed = "Couldn't remove the preview. ";
    public const string LooksFailed = "Couldn't show the effect looks. ";

    // Preview's and Live's end once the character doesn't show within the wait after a redraw (ruling Q6).
    public const string CharacterGone = "The character didn't reappear.";

    private static readonly ImmutableArray<PlaybackOrder> Nothing = ImmutableArray<PlaybackOrder>.Empty;

    // Every frame Live shows: the one list, so that frame allocates nothing. Inside UpdateLive's try: a throw ends Live on its message.
    private static readonly ImmutableArray<PlaybackOrder> Layers = [new PlaybackOrder(PlaybackAct.ShowLayers, Catch: OrderCatch.Answer)];

    // The body went under Live: the display let go, asked, outside UpdateLive's try (a throw reaches the caller).
    private static readonly ImmutableArray<PlaybackOrder> LetGo = [new PlaybackOrder(PlaybackAct.StopDisplay, PlaybackSites.UpdateLive, Asks: true)];

    // Live's reads, asked inside its gates: the gates after each read the facts after it. The first, with nothing decoded yet, and again
    // for a motion that changed (the flag).
    private static readonly ImmutableArray<PlaybackOrder> FirstRead = [new PlaybackOrder(PlaybackAct.EnsureRead, Asks: true)];
    private static readonly ImmutableArray<PlaybackOrder> ReadChanged = [new PlaybackOrder(PlaybackAct.EnsureRead, Flag: true, Asks: true)];

    // Live coming on after the End door's calls: the stale mark asked, so Live's fields are written after them, as StartLive wrote them
    // after its Stop. And the End door's last order asked already (the mod read again after Live's looks): the mark comes after its answer.
    private static readonly PlaybackOrder StaleAsked = new(PlaybackAct.ForgetStale, Asks: true);
    private const string ThenLiveOn = "then Live on";

    // Poll's asked orders: the waiting preview started, and the mod's removal that ended taken. And an ended look update's looks shown.
    private static readonly ImmutableArray<PlaybackOrder> StartWaitingAsked = [new PlaybackOrder(PlaybackAct.StartWaiting, Asks: true)];
    private static readonly ImmutableArray<PlaybackOrder> StopEndedAsked = [new PlaybackOrder(PlaybackAct.StopEnded, Asks: true)];
    private static readonly ImmutableArray<PlaybackOrder> LooksShown = [new PlaybackOrder(PlaybackAct.ShowLooks)];

    // The jobs whose step waited for the character told: the build's (its play played, or not) and a look reload's.
    private static readonly PlaybackOrder BuildPlayed = new(PlaybackAct.BuildDone, Flag: true);
    private static readonly ImmutableArray<PlaybackOrder> BuildUnplayed = [new PlaybackOrder(PlaybackAct.BuildDone)];
    private static readonly ImmutableArray<PlaybackOrder> ReloadEnds = [new PlaybackOrder(PlaybackAct.ReloadDone)];
    // A save's job told to start (cell 14), and told so once its wait gave up (the flag); a waiting preview's Live over it forgotten (R-F2).
    private static readonly ImmutableArray<PlaybackOrder> SaveGoesOn = [new PlaybackOrder(PlaybackAct.SaveDone)];
    private static readonly PlaybackOrder SaveGaveUp = new(PlaybackAct.SaveDone, Flag: true);
    private static readonly ImmutableArray<PlaybackOrder> WaitsAlone = [new PlaybackOrder(PlaybackAct.WaitWithoutLive)];

    /// <summary>
    /// Why Live can't come on now, or ends under way, with its text; <see cref="LiveRefusal.None"/> when it can: no Live display; the open
    /// clip a face opened on its own (its problem, when one is named); playback unavailable (why); a save running; the skeleton not
    /// matched (why, when known); a preview being built, for Live coming on only (ruling 2026-11-28); the game playing another file for the
    /// clip, under Live on the clip's own file, or with Live off when there is no built preview to run over.
    /// </summary>
    public static (LiveRefusal Reason, string? Text) LiveBlock(in PlaybackState state, PlaybackFacts facts, in PlaybackExtra extra) =>
        LiveBlock(state, facts.Available, facts.Clip?.Standalone == true, facts.Clip?.Busy == true, facts.Clip?.Match ?? ClipMatch.Other,
            facts.Clip?.FileChanged == true, facts.Built, facts.ModUp, extra, facts.Clip?.Hold ?? ClipHold.Save);

    /// <summary>
    /// <see cref="LiveBlock(in PlaybackState, PlaybackFacts, in PlaybackExtra)"/> on the values themselves: the window asks every frame from
    /// what the services say then, with no facts gathered. <paramref name="built"/> and <paramref name="modUp"/> count only while the file
    /// changed with Live off; <paramref name="hold"/> only while <paramref name="busy"/>, its text named as a waiting preview's (ruling 2026-11-27).
    /// </summary>
    public static (LiveRefusal Reason, string? Text) LiveBlock(in PlaybackState state, bool available, bool standalone, bool busy, ClipMatch match,
        bool fileChanged, bool built, bool modUp, in PlaybackExtra extra, ClipHold hold = ClipHold.Save)
    {
        if (extra.NoDisplay)
            return (LiveRefusal.NoDisplay, LiveUnavailable);
        if (standalone)
            return (LiveRefusal.Standalone, extra.FaceProblem ?? FaceUneditable);
        if (!available)
            return (LiveRefusal.Unavailable, extra.Unavailable);
        // Busy, not ReadOnly: past this clip's end in the play group Live keeps showing its last frame.
        if (busy)
            return (LiveRefusal.Busy, HoldText(hold));
        if (match != ClipMatch.Matched)
            return (LiveRefusal.NoSkeleton, extra.Skeleton ?? SkeletonUnknown);
        // While a preview builds Live doesn't come on; once the build is done or ended it can (ruling 2026-11-28). After the blocks above,
        // which still hold once the build ends; before the file changed, which a built preview to run over may lift. Only for Live coming on:
        // Live already on (back on the clip's own file after a build that won't play, its job still held) isn't ended by it.
        if (state.Job && !state.LiveWanted)
            return (LiveRefusal.Building, PreviewBuilding);
        // Live shows the layers on the clip's own file as the game plays it; over a built preview the game plays the build.
        if (fileChanged && (state.LiveWanted ? state.LivePreview == null : BuiltOver(state, built, modUp, null) == null))
            return (LiveRefusal.FileChanged, FileChanged);
        return (LiveRefusal.None, null);
    }

    /// <summary>
    /// Why Preview can't start now, with its text; <see cref="PreviewRefusal.None"/> when it can: playback unavailable (why); the shared frame
    /// past this clip's end while the play group is paused (ruling 2026-11-26: while it plays, a shorter clip in its end's tail previews as any
    /// other); a save running, or what else holds the clip (its text names it, ruling 2026-11-27); a preview being built or waiting; another
    /// edit running in the animation service; the preview mod busy. No clip open counts as a save running, as <c>TimelineSession.Busy</c>
    /// reads a session without a document.
    /// </summary>
    public static (PreviewRefusal Reason, string? Text) PreviewBlock(in PlaybackState state, PlaybackFacts facts, in PlaybackExtra extra) =>
        PreviewBlock(state, facts.Available, extra.Unavailable, facts.Clip?.PastEnd == true && !extra.GroupPlaying, Saving(facts), facts.Building, facts.ModBusy,
            facts.Clip?.Hold ?? ClipHold.Save);

    /// <summary>
    /// <see cref="PreviewBlock(in PlaybackState, PlaybackFacts, in PlaybackExtra)"/> on the values themselves: the window asks every frame
    /// from what the services say then, with no facts gathered. <paramref name="hold"/> counts only while <paramref name="saving"/>.
    /// </summary>
    public static (PreviewRefusal Reason, string? Text) PreviewBlock(in PlaybackState state, bool available, string? unavailable, bool pastEnd, bool saving,
        bool editRunning, bool previewBusy, ClipHold hold = ClipHold.Save)
    {
        if (!available)
            return (PreviewRefusal.Unavailable, unavailable);
        if (pastEnd)
            return (PreviewRefusal.PastEnd, PastEnd);
        if (saving)
            return (PreviewRefusal.Saving, HoldText(hold));
        if (state.Job || state.Waiting)
            return (PreviewRefusal.Building, PreviewBuilding);
        if (editRunning)
            return (PreviewRefusal.EditRunning, EditRunning);
        if (previewBusy)
            return (PreviewRefusal.PreviewBusy, PreviewBusy);
        return (PreviewRefusal.None, null);
    }

    // A save running, as the facts have it: the clip's; with no clip open, the session has no document, which reads as busy.
    private static bool Saving(PlaybackFacts facts) => facts.Clip?.Busy ?? true;

    /// <summary>
    /// Whom a look update is for: Live started on the clip's own file, or a shown preview not being built (also under Live over it). The
    /// content side adds what it holds of the preview (its files without the looks, its document's rest). Neither while a build's job runs:
    /// Live on during a build's job (back on the clip's own file after a build that won't play, or a script's Live on) plays while the job may
    /// still mark the redraw or take the mod down, which its look reload would share (phase 4 Task 8). The job clears only once Poll reads the
    /// shared animation service idle, so Live's looks also wait for another actor's work running then; they come once it ends (review F3).
    /// </summary>
    public static (bool Live, bool Preview) LooksFor(in PlaybackState state) =>
        (state.LiveWanted && state.LiveStarted && state.LivePreview == null && !state.Job,
            (!state.LiveWanted || state.LivePreview != null) && state.Print != null && !state.Job);

    /// <summary>The preview built and playing now, which Live can run over, at its changed length (the extras'); null when there is none.</summary>
    public static LiveOver? BuiltOver(in PlaybackState state, PlaybackFacts facts, in PlaybackExtra extra) =>
        BuiltOver(state, facts.Built, facts.ModUp, extra.BuiltFrames);

    // Live off, no build running, the preview's own files and document there (an expression's own timeline has no motion to run over; a
    // face's preview has its face: the facts' Built), its mod up, a target with its actor.
    private static LiveOver? BuiltOver(in PlaybackState state, bool built, bool modUp, int? frames) =>
        !state.LiveWanted && !state.Job && built && state.Print is { } print && modUp && state.Actor is { } actor
            ? new LiveOver(print, state.Timeline, actor, frames)
            : null;

    /// <summary>
    /// The state after <paramref name="happened"/> and the orders for it; each branch adds its row's name to <paramref name="rows"/>
    /// when one is passed. The Start door decides here: every play of the target, what carries over it (the paused clip time, the repeat
    /// arm, the play group's started mark, the playhead), the play group's calls into this clip and a game animation's play. So does
    /// the Body door: every redraw, ours or from outside, lets go of Live's display, waits for the character with one deadline
    /// (BodyWait) and starts again (Body, a look reload's two steps, Reload's redraw, and Poll's redraw block, where the build's play and a
    /// look reload's step owed until the character shows are made, a plain preview's clip plays again after a redraw from outside and
    /// every clip played again so goes back to its frame). And the End door: every ending takes a reason and
    /// decides what comes down (Stop and the loader's, an actor gone, the mod alone, a save's stop, Live's end, a Live error, the display ending itself,
    /// Live refused, and Poll's last block, the service ending the preview itself). And Live itself: its gates every frame (Live), Live on
    /// (LiveOn), the toggle (LiveToggled) and Live's return over a new build (Relive). And the build's lifecycle: a preview pressed
    /// (PreviewPressed, PreviewQueued) waits or starts, Poll starts a waiting one and takes the jobs that ended, and the look updates start
    /// (LooksSettled) and end (LooksEnded). An event with nothing to decide leaves the state as it is and orders nothing.
    /// </summary>
    public static (PlaybackState Next, ImmutableArray<PlaybackOrder> Orders) Step(PlaybackState state, PlaybackFacts facts,
        PlaybackEvent happened, PlaybackExtra extra, ICollection<string>? rows = null)
    {
        switch (happened.Kind)
        {
            case PlaybackEventKind.PlayToggled:
                return Toggle(state, facts, extra, rows);
            case PlaybackEventKind.StepPause:
                return StepPause(state, facts, rows);
            case PlaybackEventKind.PlayingSet:
                return PlayingSet(state, facts, happened.Flag, extra, rows);
            case PlaybackEventKind.BackToStart:
                return BackToStart(state, facts, happened.Flag, extra, rows);
            // The late pause of a clip played again after a look update or a redraw, once its control showed (the playhead's frame, about 2.5
            // frames before its clip time, its sound running until then): gone with cells 6, 8 and 881's blip, its play pauses it in its own
            // call. The kind stays for the recordings that hold the step, and decides nothing.
            case PlaybackEventKind.SyncHold:
                return (state, Nothing);
            case PlaybackEventKind.SyncEnd:
                return SyncEnd(state, facts, extra, rows);
            case PlaybackEventKind.GroupSeek:
                return GroupSeek(state, facts, happened.Seconds, extra, rows);
            case PlaybackEventKind.GroupHold:
                return GroupHold(state, facts, happened.Seconds, extra, rows);
            case PlaybackEventKind.GroupPlayAgain:
                return GroupPlayAgain(state, facts, extra, rows);
            case PlaybackEventKind.GroupPause:
                return GroupPause(state, facts, rows);
            case PlaybackEventKind.GroupResume:
                return GroupResume(state, facts, rows);
            case PlaybackEventKind.TookStarted:
                Row(rows, "group: started taken");
                return (state.MemberStarted ? state with { MemberStarted = false, StartedAs = GroupStart.None } : state, Nothing);
            case PlaybackEventKind.BuildPlay:
                return BuildPlay(state, facts, happened, extra, rows);
            case PlaybackEventKind.Live:
                return Live(state, facts, happened, extra, rows);
            case PlaybackEventKind.LiveOn:
                return LiveOn(state, facts, extra, rows);
            case PlaybackEventKind.LiveToggled:
                return LiveToggled(state, facts, extra, rows);
            case PlaybackEventKind.Relive:
                return Relive(state, facts, extra, rows);
            case PlaybackEventKind.BeforeReload:
                return BeforeReload(state, happened.Epoch, rows);
            case PlaybackEventKind.AfterReload:
                return AfterReload(state, facts, happened.Epoch, extra, rows);
            case PlaybackEventKind.ReloadRedraw:
                Row(rows, "redraw: redraws");
                return (state, [new PlaybackOrder(PlaybackAct.RedrawActor, PlaybackSites.Redraw, Actor: happened.Actor)]);
            case PlaybackEventKind.GameClip:
                Row(rows, "game clip: plays");
                return (state, [new PlaybackOrder(PlaybackAct.PlayGame, PlaybackSites.PlayGameClip, happened.Timeline, Actor: happened.Actor, Face: happened.Face)]);
            case PlaybackEventKind.Stop:
                return Stop(state, facts, happened.Flag, gone: false, rows);
            case PlaybackEventKind.ActorGone:
                return Stop(state, facts, keep: false, gone: true, rows);
            case PlaybackEventKind.HandOver:
                return HandOver(state, facts, rows);
            case PlaybackEventKind.OutsidePlay:
                return OutsidePlay(state, facts, rows);
            case PlaybackEventKind.SaveWait:
                return SaveWait(state, facts, happened.Flag, extra, rows);
            case PlaybackEventKind.SaveReleased:
                return SaveReleased(state, rows);
            case PlaybackEventKind.ReliveForgotten:
                return ReliveForgotten(state, rows);
            case PlaybackEventKind.ModOff:
            {
                Row(rows, "mod off: the mod alone");
                var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(2);
                ModDown(facts, happened.Actor, owed: false, orders, rows);
                return (state, orders.ToImmutable());
            }
            case PlaybackEventKind.SaveStop:
                Row(rows, "save stop: stops the playback");
                return (state, [new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.StopClip)]);
            case PlaybackEventKind.EndLive:
                return LiveEnd(state, facts, happened.Flag, rows);
            case PlaybackEventKind.Poll:
                return Poll(state, facts, extra, rows);
            case PlaybackEventKind.PreviewPressed:
                return Pressed(state, facts, happened.Flag, rows);
            case PlaybackEventKind.PreviewQueued:
                return Queued(state, facts, extra, rows);
            case PlaybackEventKind.LooksEnded:
                return LooksEnded(state, happened, rows);
            case PlaybackEventKind.LooksSettled:
                return LooksSettled(state, happened, rows);
            case PlaybackEventKind.Answered:
                return Answered(state, facts, happened, extra, rows);
            case PlaybackEventKind.None:
                return (state, Nothing);
            default:
                throw new ArgumentOutOfRangeException(nameof(happened), happened.Kind, "No rule for this event.");
        }
    }

    private static void Row(ICollection<string>? rows, string name) => rows?.Add(name);

    // The play group's started mark, with how the clip started (cell 9): from frame 0 (shown as plain started), played again after a redraw,
    // back onto the shared frame, or with no play of its own.
    private static PlaybackState Started(in PlaybackState state, GroupStart how) =>
        state with { MemberStarted = true, StartedAs = how == GroupStart.FromStart ? GroupStart.None : how };

    // The target's play, as PlaybackCall makes it: its timeline on the binding, on its actor, face or body; the rules' own.
    private static PlaybackOrder Target(in PlaybackState state, string print, string site) =>
        new(PlaybackAct.Play, site, state.Timeline, print, state.Actor, state.Face, Catch: OrderCatch.Guarded, Owned: true);

    // The rules let go of a target whose clip plays on: after a redraw the playback plays it again, as before the rules played it. Made
    // before anything that can redraw (a mod's removal).
    private static PlaybackOrder GiveBack(string site) => new(PlaybackAct.GiveBack, site, Catch: OrderCatch.StopNote);

    // The rules let go of a target whose clip plays on. Still owed its play after a redraw (Away, or Live's LiveRedrawn) with the body
    // already back, the playback has skipped its own replay of the rules' play: the clip plays once, not as the rules' own, on its actor
    // (paused, paused at its held clip time in the play's own call, cell 6), and the playback owns it from then on. Else its replay goes back
    // to the playback. Whether it played (the play group is told: cell 9).
    private static bool LetGoOfClip(in PlaybackState state, PlaybackFacts facts, string site, ImmutableArray<PlaybackOrder>.Builder orders,
        ICollection<string>? rows)
    {
        if ((state.Away != null || state.LiveRedrawn) && facts.TargetDrawn && state.Print is { } print)
        {
            Row(rows, "let go: plays the clip owed once more, the playback's");
            var play = new PlaybackOrder(PlaybackAct.Play, site, state.Timeline, print, state.Actor, state.Face, Catch: OrderCatch.StopNote, OnActor: true);
            orders.Add(PausedAt(play, facts.Paused ? ReplayHold(state, facts) : null));
            return true;
        }
        orders.Add(GiveBack(site));
        return false;
    }

    // The clip time of a frame the clip goes back to after a redraw; none at its start, where a play starts it anyway.
    private static float? AgainAt(int? frame) => frame is > 0 and var at ? Seconds(at) : null;

    private static float Seconds(int frame) => frame / (float)InstantEdit.Services.Animations.Timeline.TimelineDocument.Fps;

    // The frame of a clip time, as the editor's playhead takes one (TimelineSnap.Round: half away from zero).
    private static int FrameOf(float seconds) =>
        (int)Math.Round(seconds * (double)InstantEdit.Services.Animations.Timeline.TimelineDocument.Fps, MidpointRounding.AwayFromZero);

    private static PlaybackOrder Playhead(int frame, bool mirrored = false) => new(PlaybackAct.Playhead, Frame: frame, Flag: mirrored);

    private static PlaybackOrder Sought(int frame) => new(PlaybackAct.Sought, Frame: frame);

    // A play paused at a clip time in its own call (cells 6, 8, 881): the flag, and the time in seconds; none, the play as it is.
    private static PlaybackOrder PausedAt(in PlaybackOrder play, float? seconds) => seconds is { } at ? play with { Flag = true, Seconds = at } : play;

    // The playhead after a paused play's hold (it follows the hold, not the other way round): on the held time's frame, and that frame sought,
    // so the paused mirror (SyncPlayback) seeks nothing and the held time stays the clip time it was paused at.
    private static ImmutableArray<PlaybackOrder> PlayheadAfter(float seconds, ICollection<string>? rows)
    {
        Row(rows, "paused: the playhead to the held time's frame");
        var frame = FrameOf(seconds);
        return [Playhead(frame), Sought(frame)];
    }

    // Live's display on the actor and binding it plays, asked: what follows depends on whether it started.
    private static PlaybackOrder Display(ushort? actor, string? print) =>
        new(PlaybackAct.StartDisplay, PlaybackSites.StartDisplay, Print: print, Actor: actor, Catch: OrderCatch.Answer, Asks: true);

    /// <summary>
    /// The clip time a clip played again after a redraw is paused at in its play (cells 6, 8): when it was paused, the playback's held time
    /// (a pause that read none, or a recording made before the fact, the playhead's frame's); none when it was playing, or in the play
    /// group, which puts it back on the shared frame itself.
    /// </summary>
    private static float? RedrawHold(PlaybackFacts facts) =>
        !facts.Grouped && facts.Active && facts.Paused ? facts.HeldSeconds ?? Seconds(facts.Clip?.Playhead ?? 0) : null;

    // The clip time the rules' own clip played again after a redraw from outside is paused at: the playback's held time; else the frame it
    // goes back to, the frame the redraw took it at, or its start.
    private static float ReplayHold(in PlaybackState state, PlaybackFacts facts) => facts.HeldSeconds ?? state.Again ?? AgainAt(state.Away) ?? 0;

    // Play and Pause: with another actor's clip playing too, they act on every one.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Toggle(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (facts.Grouped)
        {
            Row(rows, "toggle: in the group");
            return (state, [new PlaybackOrder(PlaybackAct.GroupToggle)]);
        }
        return ToggleAlone(state, facts, extra, rows);
    }

    // Every play of the target tells the play group it started (cell 9), here and wherever a rule plays it, but the group's own play again.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) ToggleAlone(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (!facts.Active)
        {
            if (state.Print is not { } print)
            {
                Row(rows, "toggle: nothing to play");
                return (state, Nothing);
            }
            Row(rows, "toggle: plays the target");
            return (Started(state with { RepeatArmed = false }, GroupStart.FromStart), [Target(state, print, PlaybackSites.TogglePlay)]);
        }
        if (facts.Paused)
        {
            Row(rows, "toggle: resumes");
            return (state, [new PlaybackOrder(PlaybackAct.Resume, PlaybackSites.TogglePlay, Catch: OrderCatch.Guarded)]);
        }
        var pause = new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.TogglePlay, Flag: true, Catch: OrderCatch.Guarded);
        // The seek back after a redraw still owed on a clip whose control bound since Poll looked: the pause would hold the time the control
        // reads as it binds (about 0.03 s), which Poll then took for the user's frame. It holds at the frame it goes back to instead, through a
        // seek the paused playback holds, the playhead with it (review F4). Unbound, the pause reads no time and Poll's seek back comes once
        // it binds; a step still wins.
        if (state.Again is { } again && facts.Control && (extra.Played ?? state.Print) is { } bound)
        {
            Row(rows, "toggle: pauses at the frame it goes back to");
            return (state with { Again = null },
                [pause, new PlaybackOrder(PlaybackAct.Seek, PlaybackSites.AfterRedraw, Print: bound, Seconds: again, Catch: OrderCatch.Guarded),
                    .. PlayheadAfter(again, rows)]);
        }
        Row(rows, "toggle: pauses");
        return (state, [pause]);
    }

    // A playhead moved by a key pauses a playing clip: while it plays the playhead follows the clip, which would undo the step.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) StepPause(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        if (facts.Grouped)
        {
            Row(rows, "step: in the group");
            return (state, [new PlaybackOrder(PlaybackAct.GroupPause)]);
        }
        if (!facts.Active || facts.Paused)
        {
            Row(rows, "step: nothing to pause");
            return (state, Nothing);
        }
        Row(rows, "step: pauses");
        return (state, [new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.PauseForStep, Flag: true, Catch: OrderCatch.Guarded)]);
    }

    // The play bar over every actor: plays or pauses to match play; in the play group the group plays or pauses them all, once.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) PlayingSet(PlaybackState state, PlaybackFacts facts, bool play, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (facts.Grouped)
        {
            if (extra.GroupPlaying == play)
            {
                Row(rows, "play bar: the group plays so");
                return (state, Nothing);
            }
            Row(rows, "play bar: the group toggles");
            return (state, [new PlaybackOrder(PlaybackAct.GroupToggle)]);
        }
        var playing = facts.Active && !facts.Paused;
        if (playing == play || !facts.Active && state.Print == null)
        {
            Row(rows, "play bar: nothing to do");
            return (state, Nothing);
        }
        // TogglePlay as the old code called it, its site and all: not in the group, read the same moment.
        Row(rows, "play bar: toggles");
        return ToggleAlone(state, facts, extra, rows);
    }

    // Back to frame 0, the playhead with it: playing (or with play) it plays again from there; paused it stays paused there.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BackToStart(PlaybackState state, PlaybackFacts facts, bool play, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (facts.Grouped)
        {
            PlaybackOrder group;
            if (play || extra.GroupPlaying)
            {
                Row(rows, "back to start: the group replays");
                group = new PlaybackOrder(PlaybackAct.GroupReplay);
            }
            else
            {
                Row(rows, "back to start: the group to frame 0");
                group = new PlaybackOrder(PlaybackAct.GroupFrame, Seconds: 0);
            }
            return (state, [group, Playhead(0, mirrored: true)]);
        }
        if (state.Print is not { } print)
        {
            Row(rows, "back to start: nothing shown");
            return (state, Nothing);
        }
        // Paused, the pose follows the playhead (SyncPlayback).
        if (!play && facts.Active && facts.Paused)
        {
            Row(rows, "back to start: paused");
            return (state, [Playhead(0)]);
        }
        Row(rows, "back to start: plays");
        return (Started(state with { RepeatArmed = false }, GroupStart.FromStart), [Playhead(0), Target(state, print, PlaybackSites.Replay), Sought(0)]);
    }

    // Where SyncPlayback's follow branch runs: alone, the target playing on its own, neither paused nor scrubbed.
    private static bool Follows(in PlaybackState state, PlaybackFacts facts) =>
        !facts.Grouped && facts.Active && state.Print != null && !facts.Paused && facts.Clip?.Scrub != true;

    /// <summary>
    /// A clip that doesn't loop, such as a startup, plays again from the start once it ends, as GPose repeats it. The game holds such
    /// a clip on its last frame or drops it; either counts only after the clip was seen playing before its end since the last start,
    /// so a clip that isn't on the character yet, or a native GPose freeze, never restarts it every frame. Live plays the clip's own
    /// file under swapped bone layers and is left alone, but for a face: an expression plays once (a still face 150 frames, a moving
    /// one its length) and the face slot is empty after it, so under Live the face was gone after one play (measured 2026-12-01); Live's
    /// display takes each new play's control as it took the first.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) SyncEnd(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (!Follows(state, facts))
            return (state, Nothing);
        if (state.Loop || state.LiveWanted && !state.Face)
        {
            Row(rows, "end: a loop or Live");
            return (state, Nothing);
        }
        // While the rules wait for the body (mid-redraw the clip has no control) nothing plays: a play there is refused (cell 3).
        if (Awaits(state))
        {
            Row(rows, "end: held while the body is away");
            return (state, Nothing);
        }
        if (facts.AtEnd == false)
        {
            Row(rows, "end: arms");
            return (state.RepeatArmed ? state : state with { RepeatArmed = true }, Nothing);
        }
        if (!state.RepeatArmed)
        {
            Row(rows, "end: not armed");
            return (state, Nothing);
        }
        Row(rows, "end: plays again");
        return BackToStart(state, facts, false, extra, rows);
    }

    // A member whose playback ended this frame after the group took its facts (Live ending on a redraw) has nothing to drive.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GroupSeek(PlaybackState state, PlaybackFacts facts, float seconds, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (extra.Played is not { } played || !facts.Active)
        {
            Row(rows, "group: nothing to seek");
            return (state, Nothing);
        }
        Row(rows, "group: seeks");
        return (state, [new PlaybackOrder(PlaybackAct.Seek, PlaybackSites.Seek, Print: played, Seconds: seconds, Catch: OrderCatch.Guarded)]);
    }

    // The group plays on: the clip's sounds play on too. The pause is asked, and it carries the seconds: a pause can end the playback
    // (GPose left, the actor gone), and the seek after it is decided on its answer and the facts as they are then (HoldSeek), as the old code
    // read them; a refused one seeks nothing (ruling 2026-11-27).
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GroupHold(PlaybackState state, PlaybackFacts facts, float seconds, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (facts.Active && !facts.Paused)
            return (state, [new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.Hold, Flag: false, Seconds: seconds, Catch: OrderCatch.Guarded, Asks: true)]);
        return HoldSeek(state, facts, seconds, extra, rows);
    }

    // The hold's seek, after its pause when it made one: on the binding the game plays, while the playback is there.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) HoldSeek(PlaybackState state, PlaybackFacts facts, float seconds, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (extra.Played is not { } played || !facts.Active)
        {
            Row(rows, "group: holds, nothing to seek");
            return (state, Nothing);
        }
        Row(rows, "group: holds");
        return (state, [new PlaybackOrder(PlaybackAct.Seek, PlaybackSites.Seek, Print: played, Seconds: seconds, Catch: OrderCatch.Guarded)]);
    }

    // A preview or Live plays its own timeline on its own actor; a clip the loader played, the one playing on the workspace's actor,
    // on the body. Either on the binding the game plays for this member.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GroupPlayAgain(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (extra.Played is not { } played || state.Print == null && !facts.Active)
        {
            Row(rows, "group: nothing to play again");
            return (state, Nothing);
        }
        // While the rules wait for the body the group's play would be refused on a body that isn't there (cell 3): the rules play the clip
        // once the character shows.
        if (Awaits(state))
        {
            Row(rows, "group: held while the body is away");
            return (state, Nothing);
        }
        // A look reload's redraw has the body (away, or back without the clip's control before the redraw returned): the reload plays the clip
        // again itself, back onto the shared frame (AfterReload, cell 9), and the group's play would be refused on a body that isn't there (phase 4
        // Task 9 (e)). While its files go in the body and the clip are there: it plays, and the reload's redraw plays it again (review F2).
        if (facts.Looks && state.Print != null && (!facts.TargetDrawn || !facts.Control))
        {
            Row(rows, "group: held while a look reload runs");
            return (state, Nothing);
        }
        var own = state.Print != null;
        Row(rows, own ? "group: plays again, own" : "group: plays again, the loader's");
        var timeline = own ? state.Timeline : facts.Timeline;
        var actor = own ? state.Actor ?? extra.SessionActor : extra.SessionActor;
        // The loader's clip is the playback's to play again after a redraw, the target the rules'.
        return (state with { RepeatArmed = false },
            [new PlaybackOrder(PlaybackAct.Play, PlaybackSites.PlayAgain, timeline, played, actor, own && state.Face, Catch: OrderCatch.Guarded, Owned: own)]);
    }

    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GroupPause(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        if (!facts.Active || facts.Paused)
            return (state, Nothing);
        Row(rows, "group: pauses");
        return (state, [new PlaybackOrder(PlaybackAct.Pause, PlaybackSites.Pause, Flag: true, Catch: OrderCatch.Guarded)]);
    }

    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GroupResume(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        if (!facts.Active || !facts.Paused)
            return (state, Nothing);
        Row(rows, "group: resumes");
        return (state, [new PlaybackOrder(PlaybackAct.Resume, PlaybackSites.Resume, Catch: OrderCatch.Guarded)]);
    }

    /// <summary>
    /// The built preview plays once its redraw's character shows (the slow redraw ruling: the one wait, from the job's step right after its
    /// redraw, then from Poll), unless it was stopped or replaced while it was built (another epoch: its job is told at once). Its files and
    /// looks are the shown ones, its binding, timeline, face and loop the target, the repeat disarmed; the play is asked (BuildPlayed), and
    /// its answer tells the job; refused, the preview ends with why (BuildRefused). Until the character shows the play is owed (BuildOwed) and
    /// the target stays unset; 10 s without it, the preview ends as a refused one does, with the note (BuildEnded, phase 4 Task 5 (f)). A play
    /// that throws, from the job's step or from Poll, is answered, not thrown into the job or the frame: it ends the preview as a refused one
    /// (ruling 2026-11-27).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BuildPlay(PlaybackState state, PlaybackFacts facts, PlaybackEvent happened,
        PlaybackExtra extra, ICollection<string>? rows)
    {
        if (happened.Epoch != state.BuildEpoch)
        {
            Row(rows, "build: another epoch");
            return (state, BuildUnplayed);
        }
        var owed = new OwedPlay(happened.Print ?? "", happened.Timeline, happened.Actor, happened.Face, happened.Loop);
        var (next, wait) = BodyWait(state, facts, extra, job: true, rows);
        if (wait == Wait.Waits)
        {
            Row(rows, "build: waits for the character");
            return (next with { BuildOwed = owed }, Nothing);
        }
        if (wait == Wait.GaveUp)
        {
            // Owed no more, so the End door tells its job nothing more: the ending tells it once, with the note.
            Row(rows, "build: the character didn't come back");
            return BuildEnded(next with { BuildOwed = null }, facts, CharacterGone, extra, rows);
        }
        Row(rows, "build: plays");
        return (next with { Print = happened.Print, Timeline = happened.Timeline, Face = happened.Face, Loop = happened.Loop, RepeatArmed = false, BuildOwed = null },
            [new PlaybackOrder(PlaybackAct.Publish),
                new PlaybackOrder(PlaybackAct.Play, PlaybackSites.StartPreview, happened.Timeline, happened.Print, happened.Actor, happened.Face, Asks: true,
                    Owned: true, Catch: OrderCatch.Answer)]);
    }

    /// <summary>
    /// Live starts. Over a built preview the preview plays on: Live swaps its copy in where the built file plays; after a redraw from
    /// outside it plays again, and paused, it is paused in its play at the clip time it was paused at (cell 6). On the clip's own file it
    /// plays the clip there, a face in the face slot, after a redraw paused the same way. Then the display starts. Each play is asked, so a
    /// refused one publishes no target; its answer moves the playhead onto the held time's frame after the hold. Played again after a redraw it
    /// goes to Live's own actor by index (the preview's, or the one Live played on), whoever the GPose target is now, as the preview's own
    /// replay does; Live's first start plays on the GPose actor (phase 4 Task 9 (a)).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveStart(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        if (state.LivePreview is { } built)
        {
            if (facts.Active && !state.LiveRedrawn)
            {
                // A look reload played the build again and told the play group so, back onto the shared frame: the display alone starts
                // again, no start of its own, and its answer leaves the group's mark as the reload left it (review M2, user 2026-11-26).
                if (state.LiveReloaded)
                {
                    Row(rows, "live start: over a preview its look reload played");
                    return (state, [Display(built.Actor, built.Print)]);
                }
                Row(rows, "live start: over a preview that plays");
                return (state with { StartedAs = GroupStart.NoPlay }, [Display(built.Actor, built.Print)]);
            }
            // After a look reload whose play didn't play the build, Live's play is the reload's: back onto the shared frame too (review M2).
            Row(rows, "live start: over a preview, plays again");
            return (state with
                {
                    LiveRedrawn = false, LiveReloaded = false, RepeatArmed = false,
                    StartedAs = state.LiveRedrawn || state.LiveReloaded ? GroupStart.ToFrame : GroupStart.None,
                },
                [PausedAt(new PlaybackOrder(PlaybackAct.Play, PlaybackSites.LiveOverPreview, built.Timeline, built.Print, built.Actor, state.Face,
                    Catch: OrderCatch.Answer, Asks: true, Owned: true, OnActor: state.LiveRedrawn), RedrawHold(facts))]);
        }
        if (facts.Actor is not { } actor)
        {
            Row(rows, "live start: no actor");
            return LiveFailed(state, facts, EnterGPose, rows);
        }
        // After a redraw from outside or a look update's, a paused clip is paused at its clip time in its play: Play alone would set it playing.
        var pausedAt = state.LiveRedrawn ? RedrawHold(facts) : null;
        // Played again on the actor Live played on, not a GPose target changed since. By index alone, with no identity check (GPose left and entered
        // again within the wait, a despawned partner's index taken by another character), as PollRedraw's and LetGoOfClip's replays (review F3).
        var mine = state.LiveRedrawn ? state.Actor : null;
        Row(rows, "live start: own file");
        var clip = facts.Clip;
        return (state with { LiveRedrawn = false, RepeatArmed = !state.LiveRedrawn && state.RepeatArmed, StartedAs = state.LiveRedrawn ? GroupStart.ToFrame : GroupStart.None },
            [PausedAt(new PlaybackOrder(PlaybackAct.Play, PlaybackSites.LiveOwnFile, clip?.ClipTimeline ?? 0, clip?.Bound, mine ?? actor, clip?.Face == true,
                Catch: OrderCatch.Answer, Asks: true, Owned: true, OnActor: mine != null), pausedAt)]);
    }

    /// <summary>
    /// Every frame (Update.Live), Live's gates in the old UpdateLive's order, each with its exit: a read that failed under Live ends it (Live
    /// is then off, where the next gate returned); Live not on, or no Live display, nothing; the Body door; then the rest (LiveGates).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Live(PlaybackState state, PlaybackFacts facts, PlaybackEvent happened, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (happened.Flag && state.LiveWanted)
        {
            Row(rows, "live: the read failed");
            return LiveFailed(state, facts, ReadFailed + happened.Text, rows);
        }
        if (!state.LiveWanted || extra.NoDisplay)
            return (state, Nothing);
        var (next, exit) = Body(state, facts, extra, rows);
        return exit switch
        {
            BodyExit.LetGo => (next, LetGo),
            BodyExit.Waits => (next, Nothing),
            BodyExit.GaveUp => GiveUp(next, facts, rows),
            _ => LiveGates(next, facts, extra, Gate.Match, rows),
        };
    }

    // How the Body door lets Live's gates go on: past it, the display let go (asked; the gates go on after its answer), waiting, or the
    // wait given up (Live ends).
    private enum BodyExit : byte
    {
        GoesOn,
        LetGo,
        Waits,
        GaveUp,
    }

    /// <summary>
    /// A redraw from outside (a mod switched on or off) takes the body away for a few frames: Live lets go of the display (asked, so a
    /// throw leaves Live started, as before the stop) and starts again once the character shows (BodyLetGo), as after a look update,
    /// instead of ending as if the character were gone. Before Live starts it waits for the character (BodyWait). With Live started and
    /// its body there, the gates go on.
    /// </summary>
    private static (PlaybackState Next, BodyExit Exit) Body(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        // The character Live plays on: the target's actor, else the GPose actor (the facts' target is drawn for that one).
        var target = state.Actor ?? facts.Actor;
        if (state.LiveStarted && target != null && !facts.TargetDrawn)
        {
            Row(rows, "body: gone under Live");
            return (state, BodyExit.LetGo);
        }
        if (state.LiveStarted && target != null)
            return (state, BodyExit.GoesOn);
        Row(rows, "body: nothing to lose");
        if (state.LiveStarted)
            return (state, BodyExit.GoesOn);
        var (next, wait) = BodyWait(state, facts, extra, job: false, rows);
        return (next, wait switch
        {
            Wait.Waits => BodyExit.Waits,
            Wait.GaveUp => BodyExit.GaveUp,
            _ => BodyExit.GoesOn,
        });
    }

    // The display let go: Live isn't started and starts again as after a redraw (LiveStart), on the motion it decodes then. The wait
    // reads the facts as they are after the stop, as the old code read them; past the wait the gates go on in the same frame, on those
    // facts. Their ForgetMotion changes only the motion the display started on (the facts' NewMotion), which no gate reads with Live
    // not started. A clip playing alone, seen playing since its start (the playhead took its clip time), goes on from the frame it was on once
    // Live plays it again (ruling Q2); a paused one Live's start pauses at its held clip time (RedrawHold); in the play group the group puts it on
    // the shared frame, and one the redraw took before it was seen playing was at its start.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BodyLetGo(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        Row(rows, "body: let go");
        int? away = null;
        if (!facts.Grouped && facts.Active && !facts.Paused && facts.Clip is { Followed: true, Playhead: > 0 } clip)
        {
            Row(rows, "body: keeps the frame it was on");
            away = clip.Playhead;
        }
        var (next, wait) = BodyWait(state with { LiveStarted = false, LiveRedrawn = true, LiveReloaded = false, Away = away }, facts, extra, job: false, rows);
        var forget = new PlaybackOrder(PlaybackAct.ForgetMotion);
        if (wait == Wait.Waits)
            return (next, [forget]);
        var (after, rest) = wait == Wait.GaveUp ? GiveUp(next, facts, rows) : LiveGates(next, facts, extra, Gate.Match, rows);
        return (after, [forget, .. rest]);
    }

    // Where Live's gates go on after an order of their own: from the match (past the Body door), from the busy gate (after the first
    // read was asked for) and from the decoded gate (after the changed motion's read).
    private enum Gate : byte
    {
        Match,
        Busy,
        Decoded,
    }

    /// <summary>
    /// Live's gates past the Body door, from <paramref name="from"/> on, in the old UpdateLive's order: the skeleton still searched for,
    /// wait; nothing decoded yet, the read asked for; a save or read busy, wait; refused (LiveBlock); another key: only the motion
    /// changed, read again, else the clip changed; not decoded, wait; the display ended itself (the End door); not started (the Start
    /// door); another motion decoded: the display again on the target, or the clip changed when the target differs; else the layers.
    /// A read's gates after it read the facts after it (Answered).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveGates(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, Gate from,
        ICollection<string>? rows)
    {
        var clip = facts.Clip;
        if (from <= Gate.Match)
        {
            // Back in GPose the game's replay is observed again and matched for a moment: Live waits for that match.
            if (clip?.Match == ClipMatch.Searching)
            {
                Row(rows, "live: waits for the match");
                return (state, Nothing);
            }
            // A read that waited for that match starts now.
            if (clip is not { Key: not ReadKey.None })
            {
                Row(rows, "live: reads the motion");
                return (state, FirstRead);
            }
        }
        if (from <= Gate.Busy)
        {
            // A motion read from Blender runs: Live holds what it shows and plays the new motion once it is in. Saves and reads end Live
            // themselves before they start.
            if (clip?.Busy == true)
            {
                Row(rows, "live: waits while busy");
                return (state, Nothing);
            }
            if (LiveBlock(state, facts, extra) is { Reason: not LiveRefusal.None } blocked)
            {
                // Whether the game plays another file is the fact's, whatever the refusal's reason.
                Row(rows, "live: refused");
                return LiveBlocked(state, facts, clip?.FileChanged == true, blocked.Text, rows);
            }
            // Only the motion changed (a motion from Blender put in or taken out, another skeleton choice): it is read, and the display
            // starts again on it.
            if (clip?.Key == ReadKey.MotionOnly)
            {
                Row(rows, "live: reads the changed motion");
                return (state, ReadChanged);
            }
            if (clip?.Key == ReadKey.Other)
            {
                Row(rows, "live: the clip changed");
                return LiveFailed(state, facts, ClipChanged, rows);
            }
        }
        if (clip is not { Decoded: true } decoded)
        {
            Row(rows, "live: waits for the read");
            return (state, Nothing);
        }
        // The display ended itself, such as on a skeleton without a bone the layers move.
        if (state.LiveStarted && !facts.Display)
        {
            Row(rows, "live: the display ended");
            return DisplayEnded(state, facts, extra.DisplayError is { Length: > 0 } ended ? ended : LiveStopped, rows);
        }
        // The display shows an error and builds no newer set of layers, which could clear it: a layer keying a bone the decoded motion's
        // skeleton lacks, a link layer's too (cell 23). Live ends as on every other Live error, with the display's own text.
        if (state.LiveStarted && facts.DisplayError && !facts.DisplayBuilding)
        {
            Row(rows, "live: the display failed");
            return DisplayEnded(state, facts, extra.DisplayError is { Length: > 0 } failed ? failed : LiveStopped, rows);
        }
        if (!state.LiveStarted)
            return LiveStart(state, facts, rows);
        // The display keeps the motion it started on: it starts again on the new one, the clip playing on.
        if (decoded.NewMotion)
        {
            var print = state.LivePreview?.Print ?? decoded.Bound;
            if (print != state.Print || state.Actor is not { } shown)
            {
                Row(rows, "live: another motion, the clip changed");
                return LiveFailed(state, facts, ClipChanged, rows);
            }
            Row(rows, "live: another motion, the display again");
            return (state, [Display(shown, print) with { Flag = true }]);
        }
        return (state, Layers);
    }

    /// <summary>
    /// Live on (StartLive): over a built preview Live keeps it, its files and its playback; otherwise the End door first, keeping a face
    /// playing until Live plays it again (putting the neutral face back first would leave the face on it), and Live comes on after its
    /// calls. Live's fields, the stale check made anew, and the motion read again (a clip whose last read failed too).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveOn(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (BuiltOver(state, facts, extra) is { } built)
        {
            Row(rows, "live on: over a built preview");
            var on = Comes(state, built);
            // The preview owes its play after a redraw from outside: Live takes it over, the frame kept, so the clip plays once (Q2/5.6).
            if (state.Away != null)
            {
                Row(rows, "live on: takes the preview's play after the redraw");
                on = on with { LiveRedrawn = true };
            }
            return (on, [new PlaybackOrder(PlaybackAct.ForgetStale), new PlaybackOrder(PlaybackAct.ReadAgain), new PlaybackOrder(PlaybackAct.EnsureRead)]);
        }
        Row(rows, "live on: the End door first");
        var (stopped, orders) = Stop(state, facts, keep: extra.FaceClip, gone: false, rows);
        if (orders[^1] is { Asks: true } asked)
            return (stopped, orders.SetItem(orders.Length - 1, asked with { Text = ThenLiveOn }));
        return (stopped, [.. orders, StaleAsked]);
    }

    // Live's fields as it comes on, over the built preview it runs over or none.
    private static PlaybackState Comes(PlaybackState state, LiveOver? built) =>
        state with { LivePreview = built, LiveWanted = true, LiveStarted = false, LiveError = null, DrawWaitUntil = null, LiveRedrawn = false, LiveReloaded = false };

    /// <summary>
    /// The Live toggle. Off: refused, nothing; a face opened on its own with no built preview plays only through the carrier, so the
    /// preview starts, Live over it once it plays (a preview pressed, in this step); else Live on. On: over a preview, back to that preview as built;
    /// else everything ends (Stop).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveToggled(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (!state.LiveWanted)
        {
            if (LiveBlock(state, facts, extra).Reason != LiveRefusal.None)
            {
                Row(rows, "toggle live: refused");
                return (state, Nothing);
            }
            if (extra.Carried && BuiltOver(state, facts, extra) == null)
            {
                // A preview pressed inside the toggle's step, on its facts: Live over it once it plays.
                Row(rows, "toggle live: a face on its own builds first");
                return Pressed(state, facts, live: true, rows);
            }
            Row(rows, "toggle live: on");
            return LiveOn(state, facts, extra, rows);
        }
        if (state.LivePreview != null)
        {
            Row(rows, "toggle live: off, back to the preview");
            return LiveEnd(state, facts, keep: true, rows);
        }
        Row(rows, "toggle live: off");
        return Stop(state, facts, keep: false, gone: false, rows);
    }

    /// <summary>
    /// Every frame (Update.Relive): Preview was pressed while Live was on, so Live comes back once the build's job ended: the mark cleared,
    /// and over the built preview, Live on. A frame with nothing to come back orders nothing.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Relive(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (!state.LiveAfterPreview || state.Job)
            return (state, Nothing);
        var next = state with { LiveAfterPreview = false };
        if (BuiltOver(next, facts, extra) == null)
        {
            Row(rows, "relive: no built preview");
            return (next, Nothing);
        }
        Row(rows, "relive: Live over the build");
        return LiveOn(next, facts, extra, rows);
    }

    // How the one wait for the character stands: over (it shows, or there is no actor to wait for), waiting, or given up.
    private enum Wait : byte
    {
        Over,
        Waits,
        GaveUp,
    }

    /// <summary>
    /// The one wait for the character after a redraw, ours (the build's, a look reload's, a stop's) or from outside (rulings Q3, Q6, the
    /// slow redraw): Penumbra reports a redraw done before the character has its skeleton again, and a clip started before it shows plays
    /// without its sounds. Over once the character shows (not only drawn) or there is no actor to wait for, the deadline cleared; else it
    /// waits, at most 10 s from its first frame without the character (the deadline set then). Then a target drawn and not shown (hidden
    /// in GPose) goes on as if it showed, and one not drawn gives up. A stop's and a look reload's job redraw the character themselves:
    /// while one still runs no deadline counts, a deadline set before is cleared (Review Focus 5). A job's own step after
    /// its redraw (<paramref name="job"/>: the build's play, a look reload's step) is that job, and waits against the deadline, but not while a
    /// stop's job runs: then it waits for the character with no deadline either, so a slow stop doesn't shorten it (phase 4 Task 5 (d)).
    /// </summary>
    private static (PlaybackState Next, Wait Wait) BodyWait(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, bool job,
        ICollection<string>? rows)
    {
        // A redraw that takes the body again has a deadline of its own (review F1).
        if (state.PastDeadline && !facts.TargetDrawn)
            state = state with { PastDeadline = false };
        var unset = state.DrawWaitUntil == null ? state : state with { DrawWaitUntil = null };
        // A job whose step is owed to the rules (its redraw returned) no longer counts as running: its wait, from Poll, owns the deadline,
        // and every other wait waits with it, keeping the deadline (review F1).
        if (!job && (state.ReloadOwed || state.BuildOwed != null))
        {
            Row(rows, "body: a job's step waits for the character");
            return (state, Wait.Waits);
        }
        if (!job && (facts.Stopping || facts.Looks))
        {
            // No deadline counts while it runs: the wait starts afresh once it ended.
            Row(rows, "body: a stop or a look reload runs");
            return (unset, Wait.Waits);
        }
        if (facts.Actor == null || Shows(state, facts))
        {
            Row(rows, "body: shown or no actor");
            return (unset.PastDeadline ? unset with { PastDeadline = false } : unset, Wait.Over);
        }
        // This redraw's wait went on at its deadline already, the character drawn and not shown (hidden in GPose): one redraw has one
        // deadline, so a wait after it (Live's start after a look reload's job) goes on too, not after another 10 s (review F1).
        if (state.PastDeadline && facts.TargetDrawn)
        {
            Row(rows, "body: went on at this redraw's deadline, goes on");
            return (unset, Wait.Over);
        }
        // A job's own step with a stop's job running (it redraws the character itself): no deadline counts until it has ended. A look reload's
        // own job is its step's (Looks), never a stop's. As the wait without a job above, it relies on the removal ending; Stop and the window's
        // close still end it.
        if (job && facts.Stopping)
        {
            Row(rows, "body: a stop runs, the job's step waits with no deadline");
            return (unset, Wait.Waits);
        }
        var next = state.DrawWaitUntil == null ? state with { DrawWaitUntil = extra.Now + PlaybackState.DrawWait } : state;
        if (next.DrawWaitUntil > extra.Now)
        {
            Row(rows, "body: waits");
            return (next, Wait.Waits);
        }
        // A character hidden in GPose (Brio, Ktisis) never shows though its body came back: drawn, it goes on as if it showed.
        if (facts.TargetDrawn)
        {
            Row(rows, "body: drawn and not shown at the deadline, goes on");
            return (unset with { PastDeadline = true }, Wait.Over);
        }
        Row(rows, "body: gave up waiting");
        return (next, Wait.GaveUp);
    }

    // The character the rules wait for shows: the target's actor, which the facts' Shown reads unless the GPose target changed under it.
    private static bool Shows(in PlaybackState state, PlaybackFacts facts) =>
        state.Actor is { } target && facts.Actor is { } actor && target != actor ? facts.TargetShown : facts.Shown;

    // The rules wait for the character after a redraw: a preview's play again owed (Away), a job's step owed, or Live waiting to start again
    // after a redraw (the redraw owes it the play, or its deadline runs). Nothing plays the clip meanwhile (cell 3).
    private static bool Awaits(in PlaybackState state) =>
        state.Away != null || state.BuildOwed != null || state.ReloadOwed ||
        state.LiveWanted && !state.LiveStarted && (state.LiveRedrawn || state.DrawWaitUntil != null);

    /// <summary>
    /// The wait gave up (ruling Q6): Preview and Live end through the End door, as Live's errors end it (over a built preview the preview
    /// too, and Live on every actor: the window's Live scene reads the error), with "The character didn't come back." as the error the
    /// status shows. A job whose step waited is told first; nothing the wait held back plays.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) GiveUp(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        Row(rows, "body: the character didn't come back");
        var told = ImmutableArray.CreateBuilder<PlaybackOrder>(2);
        var settled = Settled(state, told);
        PlaybackState next;
        ImmutableArray<PlaybackOrder> orders;
        if (settled.LiveWanted)
            (next, orders) = LiveFailed(settled, facts, CharacterGone, rows);
        else
        {
            (next, orders) = Stop(settled, facts, keep: false, gone: false, rows);
            next = next with { PreviewError = CharacterGone };
        }
        return (next, [.. told, .. orders]);
    }

    // A job's step owed until the character shows is owed no more: the job is told (the build's: not played), and the wait's deadline goes, but
    // a save's still waiting for its stop's redraw to end, which keeps it (cell 14, the coordinator's ruling 2026-11-26: a Stop meanwhile
    // doesn't start the save sooner).
    private static PlaybackState Settled(PlaybackState state, ImmutableArray<PlaybackOrder>.Builder orders)
    {
        if (state.BuildOwed == null && !state.ReloadOwed)
            return state;
        if (state.BuildOwed != null)
            orders.Add(BuildUnplayed[0]);
        if (state.ReloadOwed)
            orders.Add(ReloadEnds[0]);
        return state with { BuildOwed = null, ReloadOwed = false, DrawWaitUntil = SaveDeadline(state) };
    }

    // The wait's deadline a save still waiting for its stop's redraw keeps through an end of the preview (cell 14); none else.
    private static long? SaveDeadline(in PlaybackState state) => state.SaveOwed ? state.DrawWaitUntil : null;

    /// <summary>
    /// On the framework thread, before a look update's redraw: unless the preview or Live it was for has ended (another epoch), the
    /// redraw is owed to a stop, which redraws the character again to put its own files back, and the job goes on (OweRedraw); the
    /// clip is disarmed (mid-redraw it has no control, which the end's repeat would take for its end). Under Live the redraw frees the
    /// controls holding Live's copy: they get the clip's own motion back first (asked, so a throw leaves Live started).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BeforeReload(PlaybackState state, int epoch, ICollection<string>? rows)
    {
        if (epoch != state.LooksEpoch)
        {
            Row(rows, "before reload: another epoch");
            return (state, Nothing);
        }
        var next = state.RepeatArmed ? state with { RepeatArmed = false } : state;
        // The reload plays the clip again from 0 (cell 7): a play owed after a redraw from outside, and its frame to go back to, go with it.
        // Here, not when the reload was ordered: its files are in the mod by now, so its redraw and its play again follow.
        if (next.Away != null || next.Again != null)
            next = next with { Away = null, Again = null };
        // Its redraw has a deadline of its own (review F1).
        if (next.PastDeadline)
            next = next with { PastDeadline = false };
        var owe = new PlaybackOrder(PlaybackAct.OweRedraw);
        if (!state.LiveWanted)
        {
            Row(rows, "before reload: under a preview");
            return (next, [owe]);
        }
        Row(rows, "before reload: under Live");
        return (next, [owe, new PlaybackOrder(PlaybackAct.StopDisplay, PlaybackSites.BeforeReload, Asks: true)]);
    }

    // Live let go for the reload: on the clip's own file Live plays the clip again itself, as after a redraw from outside, so a paused
    // one pauses again; over a built preview AfterReload plays the build again and holds its frame, back onto the shared frame in the play
    // group, so Live started before it starts its display again with no start of its own (review M2). Live still coming on isn't started:
    // its first start restarts every member, as Live coming on over a preview that plays does.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) ReloadLetGo(PlaybackState state, ICollection<string>? rows)
    {
        var own = state.LivePreview == null;
        Row(rows, own ? "before reload: Live on its own file" : "before reload: Live over a preview");
        return (state with { LiveStarted = false, LiveRedrawn = own || state.LiveRedrawn, LiveReloaded = !own && (state.LiveStarted || state.LiveReloaded) },
            [new PlaybackOrder(PlaybackAct.ForgetMotion)]);
    }

    /// <summary>
    /// On the framework thread, once a look reload's redraw returned, and from Poll while the character doesn't show yet (the one wait,
    /// ReloadOwed): once it shows, the preview plays again from the start, and in the play group a reload counts as a start (the group puts
    /// it back on the shared frame, paused or not); alone, paused, it is paused in its play at the clip time it was paused at (cell 8: the
    /// playback's held time; with none, the frame last sought's), the playhead on that time's frame. Live without a built preview plays the
    /// clip's own file again itself (its Body door waits while this job runs). Either way the job ends then (ReloadDone), not when Live
    /// plays; with nothing shown or another epoch it ends at once; 10 s without the character, Preview and Live end (GiveUp). The ways out
    /// are one condition in the old code: their order only names the row.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) AfterReload(PlaybackState state, PlaybackFacts facts, int epoch, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        var current = epoch == state.LooksEpoch;
        // Owed no more, its wait's deadline goes with it.
        var unowed = state.ReloadOwed ? state with { ReloadOwed = false, DrawWaitUntil = null } : state;
        if (state.LiveWanted && state.LivePreview == null)
        {
            Row(rows, "after reload: Live plays it");
            if (!current)
                return (unowed, ReloadEnds);
            var (seen, waits) = BodyWait(state, facts, extra, job: true, rows);
            return waits switch
            {
                Wait.Waits => (seen with { ReloadOwed = true }, Nothing),
                Wait.GaveUp => GiveUp(seen with { ReloadOwed = true }, facts, rows),
                _ => (seen with { ReloadOwed = false }, ReloadEnds),
            };
        }
        if (state.Print is not { } print)
        {
            Row(rows, "after reload: nothing shown");
            return (unowed, ReloadEnds);
        }
        if (!current)
        {
            Row(rows, "after reload: another epoch");
            return (unowed, ReloadEnds);
        }
        var (next, wait) = BodyWait(state, facts, extra, job: true, rows);
        if (wait == Wait.Waits)
        {
            Row(rows, "after reload: waits for the character");
            return (next with { ReloadOwed = true }, Nothing);
        }
        if (wait == Wait.GaveUp)
            return GiveUp(next with { ReloadOwed = true }, facts, rows);
        Row(rows, "after reload: plays");
        var hold = !facts.Grouped && facts.Active && facts.Paused ? facts.HeldSeconds ?? (extra.Sought >= 0 ? Seconds(extra.Sought) : (float?)null) : null;
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(4);
        // On the reload's own actor whoever the GPose target is now, as Live's replay after a redraw (phase 4 Task 17 (3)).
        orders.Add(PausedAt(Target(state, print, PlaybackSites.AfterReload) with { OnActor = true }, hold));
        if (hold is { } seconds)
            orders.AddRange(PlayheadAfter(seconds, rows));
        orders.Add(ReloadEnds[0]);
        // In the play group a look reload goes back onto the shared frame, the others untouched (cell 9, the user's ruling 2026-11-26); alone it
        // plays from 0 (cell 7).
        return (Started(next with { ReloadHold = null, RepeatArmed = false, ReloadOwed = false }, GroupStart.ToFrame), orders.ToImmutable());
    }

    // What follows an asked call: the order that asked says which. Only the hold's seek (on its pause's answer too), the wait for the body and Live's gates after Live
    // let go of its display, Live's gates after a read, Stop's mod after Live's looks' removal, Live's end and the build's preview's end after
    // a refused or thrown call, a preview's start after its content half, and Poll's blocks after the waiting preview's start and after the
    // removal's end read the facts, which are the ones after the pause, the display's stop, the read asked for (gathered again then), the files let go
    // (gathered again then), the call, the content half (gathered again once it was ready), the nested start (gathered again once its
    // calls made them stale) and the removal taken (a field only); the others read the state, the order and the answer. A display's stop is never refused,
    // and a throw of it never comes back here (its catch is None). The layers come back only when they threw (their catch is Answer).
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Answered(PlaybackState state, PlaybackFacts facts, PlaybackEvent happened,
        PlaybackExtra extra, ICollection<string>? rows)
    {
        var asked = happened.Asked;
        var ok = happened.Answer == Answer.Ok;
        switch (asked.Act, asked.Site)
        {
            case (PlaybackAct.Prepare, _):
                return Prepared(state, facts, happened, rows);
            case (PlaybackAct.Build, _):
                // Only a throw comes back (its catch is Answer): the build's job never started, the animation service busy (the press checks
                // no block when a face on its own toggles Live, nor a script's StartPreview). No job runs: the preview ends as a refused one's,
                // nothing it was built with kept, with why (phase 4 Task 5 (a)).
                Row(rows, "build: never started");
                return BuildEnded(state with { Job = false }, facts, happened.Text, extra, rows);
            case (PlaybackAct.StartWaiting, _):
                // The service read after the start, as the old job check read it: a job running then is the one just started.
                if (ok)
                {
                    Row(rows, "poll: a preview started this Poll keeps its job");
                    return PollStop(state, facts, extra, rows);
                }
                return PollJob(state, building: false, facts, extra, rows);
            case (PlaybackAct.StopEnded, _):
                if (!ok)
                {
                    Row(rows, "poll: the removal failed");
                    state = state with { PreviewError = RemovalFailed + happened.Text };
                }
                return PollEnd(state, facts, extra, rows);
            case (PlaybackAct.Pause, PlaybackSites.Hold):
                // Refused or thrown with the playback still there, the clip is left where it is: only a clip that paused goes onto the shared
                // frame (ruling 2026-11-27). A pause that ended the playback seeks nothing, as before.
                if (!ok && extra.Played != null && facts.Active)
                {
                    Row(rows, "group: the hold's pause refused");
                    return (state, Nothing);
                }
                return HoldSeek(state, facts, asked.Seconds, extra, rows);
            case (PlaybackAct.ClearFiles, _):
            {
                // The removal of Live's looks runs on a task: whether the preview's mod is still up or busy is read now, as the old code
                // read it, the redraw owed (asked.Flag) for the target's actor it named. Live on after the End door comes on after it.
                Row(rows, "stop: the mod read again after Live's looks");
                var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(2);
                Removal(facts, asked.Actor, asked.Flag, orders, rows);
                if (asked.Text == ThenLiveOn)
                    orders.Add(StaleAsked);
                return (state, orders.ToImmutable());
            }
            case (PlaybackAct.ForgetStale, _):
                // Live on after the End door's calls: its fields, and the motion read again.
                Row(rows, "live on: comes on");
                return (Comes(state, null), [new PlaybackOrder(PlaybackAct.ReadAgain), new PlaybackOrder(PlaybackAct.EnsureRead)]);
            case (PlaybackAct.EnsureRead, _):
                // The busy gate after the first read, the decoded gate after the changed motion's.
                return LiveGates(state, facts, extra, asked.Flag ? Gate.Decoded : Gate.Busy, rows);
            case (PlaybackAct.ShowLayers, _):
                Row(rows, "live: the layers threw");
                return LiveFailed(state, facts, happened.Text, rows);
            case (PlaybackAct.StartDisplay, _) when asked.Flag:
                // The display again on another motion: the clip plays on, Live started as it was.
                if (!ok)
                {
                    Row(rows, "live: display refused again");
                    return LiveFailed(state, facts, happened.Text, rows);
                }
                Row(rows, "live: display started again");
                return (state, Nothing);
            case (PlaybackAct.StopDisplay, PlaybackSites.UpdateLive):
                return BodyLetGo(state, facts, extra, rows);
            case (PlaybackAct.StopDisplay, PlaybackSites.BeforeReload):
                return ReloadLetGo(state, rows);
            case (PlaybackAct.Play, PlaybackSites.StartPreview):
                // The build's job is told either way, and ends.
                if (!ok)
                    return BuildRefused(state, facts, happened.Text, extra, rows);
                // The props whose attach point is unknown are watched as they appear.
                Row(rows, "build: played");
                return (Started(state, GroupStart.FromStart), [new PlaybackOrder(PlaybackAct.LearnProps, Actor: asked.Actor), BuildPlayed]);
            case (PlaybackAct.Play, PlaybackSites.AfterRedraw):
                if (!ok)
                {
                    // Refused (the new body lacks bones the clip moves, the GPose target changed): the playback ends with why, nothing to go
                    // back to.
                    Row(rows, "redraw: the play again refused");
                    return (state with { Again = null, PreviewError = happened.Text },
                        [new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.AfterRedraw, Catch: OrderCatch.StopNote)]);
                }
                // Paused before the redraw: paused in the play's own call at its held clip time, its sounds held, before a frame plays it
                // (cell 6, 881); the playhead goes onto that time's frame, but in the play group, whose mirror holds it. Either way the play
                // group is told the clip was played again, so it goes back onto the shared frame (cell 9), in this Poll, so its update this frame
                // takes it (Review Focus 3).
                if (!asked.Flag || facts.Grouped)
                    return (Started(state, GroupStart.ToFrame), Nothing);
                return (Started(state, GroupStart.ToFrame), PlayheadAfter(asked.Seconds, rows));
            case (PlaybackAct.Play, PlaybackSites.LiveOverPreview):
            {
                if (!ok)
                    return LiveRefused(state, facts, happened.Text, rows);
                // After a redraw from outside a playing clip goes back to the frame it was on once its control shows (Poll), but in the play
                // group, which puts it on the shared frame (cell 9, on both Live answers); a paused one was
                // paused at its held clip time in the play. No older hold stays (ruling D).
                Row(rows, "live start: played over the preview");
                var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(3);
                if (asked.Flag)
                    orders.AddRange(PlayheadAfter(asked.Seconds, rows));
                orders.Add(Display(asked.Actor, asked.Print));
                return (state with { ReloadHold = null, Away = null, Again = asked.Flag || facts.Grouped ? null : AgainAt(state.Away) ?? state.Again }, orders.ToImmutable());
            }
            case (PlaybackAct.Play, PlaybackSites.LiveOwnFile):
            {
                if (!ok)
                    return LiveRefused(state, facts, happened.Text, rows);
                // The clip's own file is the target now. Paused at its held clip time in the play, the playhead goes onto that time's frame and
                // the frame sought with it; else the frame sought is none. No older hold stays (ruling D).
                Row(rows, "live start: played on the own file");
                var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(4);
                orders.Add(new PlaybackOrder(PlaybackAct.ForgetDocument));
                if (asked.Flag)
                    orders.AddRange(PlayheadAfter(asked.Seconds, rows));
                else
                    orders.Add(Sought(-1));
                orders.Add(Display(asked.Actor, asked.Print));
                return (state with
                    {
                        ReloadHold = null, Print = asked.Print, Timeline = asked.Timeline, Actor = asked.Actor,
                        Face = asked.Face, Away = null, Again = asked.Flag || facts.Grouped ? null : AgainAt(state.Away) ?? state.Again,
                    },
                    orders.ToImmutable());
            }
            case (PlaybackAct.StartDisplay, _):
                if (!ok)
                {
                    Row(rows, "live start: display refused");
                    return LiveFailed(state, facts, happened.Text, rows);
                }
                Row(rows, "live start: display started");
                // After a look reload over a built preview the group has the reload's mark, taken or not (review M2).
                return (state with { LiveStarted = true, MemberStarted = state.MemberStarted || !state.LiveReloaded, LiveReloaded = false }, Nothing);
            default:
                return (state, Nothing);
        }
    }

    /// <summary>
    /// The build's play refused (the GPose target changed, the actor gone) or thrown, from the job's step or once the wait put it off: the
    /// preview ends (ruling 2026-11-27, BuildEnded).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BuildRefused(PlaybackState state, PlaybackFacts facts, string? text, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        Row(rows, "build: refused");
        return BuildEnded(state, facts, text, extra, rows);
    }

    /// <summary>
    /// A build that won't play ends the preview, every way the same (phase 4 Task 5): its play refused or thrown (ruling 2026-11-27), its wait
    /// for the character given up, its job failed, or its job never started. Its job, when one waits, is told first that it didn't play and
    /// why, then the End door's Stop, on the facts after the call (the mod down with the redraw the build owes), and <paramref name="text"/> is
    /// the error the status shows and the job's status (review F1). Live on when Preview was pressed comes back on the clip's own file, through
    /// Live on, as a refusal at the content step leaves Live on (review R1); a face opened on its own has Live only over its build. A preview
    /// pressed meanwhile keeps waiting with its own arguments, and starts once the job has ended (review R2). The job flag is the caller's: a job
    /// that runs still holds it until Poll finds it ended.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) BuildEnded(PlaybackState state, PlaybackFacts facts, string? text, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        var (next, orders) = state.LiveAfterPreview && !extra.Carried
            ? LiveOn(state with { LiveAfterPreview = false }, facts, extra, rows)
            : Stop(state, facts, keep: false, gone: false, rows);
        return (next with { PreviewError = text, Waiting = state.Waiting }, [BuildUnplayed[0] with { Text = text }, .. orders]);
    }

    // A play of Live's start refused or thrown: Live fails on its text, through the End door, on the facts after the call.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveRefused(PlaybackState state, PlaybackFacts facts, string? text, ICollection<string>? rows)
    {
        Row(rows, "live start: refused");
        return LiveFailed(state, facts, text, rows);
    }

    /// <summary>
    /// The End door, Stop: everything ends (Stop pressed, the clip closing, a save's first call, a read; Live toggled off on the clip's
    /// own file; Live failed over a built preview). Live comes down as its own end takes it down, then the waiting preview and Live's
    /// return, the build (its epoch on, so a job still running takes its mod down again), the looks, the playback unless the loader
    /// keeps what plays (<paramref name="keep"/>), the target, the play group's membership, the actor and the face, and last the mod
    /// with the redraw it owes for that actor. An actor that is gone (<paramref name="gone"/>) has the redraw owed dropped first.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Stop(PlaybackState state, PlaybackFacts facts, bool keep, bool gone, ICollection<string>? rows)
    {
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>();
        if (gone)
        {
            Row(rows, "stop: the actor is gone");
            orders.Add(new PlaybackOrder(PlaybackAct.DropRedraw));
        }
        else
            Row(rows, keep ? "stop: keeps what plays" : "stop: everything");
        // Live's end stops its playback also for the loader: only the preview's own stop below keeps what plays.
        var (next, removed, playing) = LiveDown(state, facts, keep: false, orders, rows);
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetBuilt));
        next = Forgotten(next with { Waiting = false, LiveAfterPreview = false, BuildEpoch = next.BuildEpoch + 1 }, orders);
        // The playback as Live's end left it: stopped there when it played, so it stops once.
        if (playing && !keep)
        {
            Row(rows, "stop: stops the playback");
            orders.Add(new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.Stop, Catch: OrderCatch.StopNote));
        }
        else if (playing && next.Print != null)
        {
            // The loader's or Reload's play comes after the stop's redraw: until then the playback replays what plays on.
            Row(rows, "stop: gives the replay back");
            if (LetGoOfClip(state, facts, PlaybackSites.Stop, orders, rows))
                next = Started(next, GroupStart.ToFrame);
        }
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetDocument));
        orders.Add(Sought(-1));
        orders.Add(new PlaybackOrder(PlaybackAct.ClearMember));
        // The redraw owed goes to the target's actor; a clip the loader plays later replays on the workspace's actor, never this one. A
        // redraw a hand-over held goes to the actor it held it for when no target names one (HandOver).
        var held = state.HeldRedraw;
        var actor = next.Actor ?? (gone ? null : held);
        next = next with { Print = null, Actor = null, Face = false, HeldRedraw = null };
        if (removed)
        {
            // Live's looks came down with their own removal, which runs on a task: the mod is read again after the files are let go.
            Row(rows, "stop: the mod again after Live's looks");
            orders.Add(new PlaybackOrder(PlaybackAct.ClearFiles, Actor: actor, Flag: true, Asks: true));
        }
        else if (!gone && held is { } heldFor && !facts.ModUp && !facts.ModBusy && facts.Redrawn && facts.Available)
        {
            // The mod came down at the hand-over, but the character still holds the body's built file: it is redrawn once now for its own.
            Row(rows, "stop: makes the redraw the hand-over held");
            orders.Add(new PlaybackOrder(PlaybackAct.ClearFiles));
            orders.Add(new PlaybackOrder(PlaybackAct.RemoveMod, PlaybackSites.StopTemporaryMod, Actor: heldFor, Flag: true));
        }
        else
            ModDown(facts, actor, owed: true, orders, rows);
        return (next, orders.ToImmutable());
    }

    /// <summary>
    /// A face opens over the body's built preview (Edit face, an expression from the loader, Back from the face): the End door's Stop keeping
    /// what plays, so the playback replays the body after the face's redraw, but the mod comes down without the redraw it owes. The character
    /// keeps the built file it loaded and plays on; the face's builds carry the body's files in their own mod. The redraw stays owed for the
    /// target's actor (<see cref="PlaybackState.HeldRedraw"/>): the next Stop makes it once, also with no mod up. Live comes down keeping
    /// what plays, over a built preview back to the build. The workspace hands over only a body build with no Live looks up.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) HandOver(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        Row(rows, "hand over: the body plays on");
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>();
        var (next, _, playing) = LiveDown(state, facts, keep: true, orders, rows);
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetBuilt));
        next = Forgotten(next with { Waiting = false, LiveAfterPreview = false, BuildEpoch = next.BuildEpoch + 1 }, orders);
        if (playing && next.Print != null && LetGoOfClip(state, facts, PlaybackSites.Stop, orders, rows))
            next = Started(next, GroupStart.ToFrame);
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetDocument));
        orders.Add(Sought(-1));
        orders.Add(new PlaybackOrder(PlaybackAct.ClearMember));
        var held = facts.Redrawn ? next.Actor ?? state.HeldRedraw : state.HeldRedraw;
        next = next with { Print = null, Actor = null, Face = false, HeldRedraw = held };
        ModDown(facts, null, owed: false, orders, rows);
        return (next, orders.ToImmutable());
    }

    /// <summary>
    /// Another play comes on the workspace's playback or actor, the Physics window's walk or run (cell 23): the preview and Live end as the
    /// loader's play ends them, the End door's Stop keeping what plays; with nothing of the Timeline's up, nothing.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) OutsidePlay(PlaybackState state, PlaybackFacts facts, ICollection<string>? rows)
    {
        if (state is { Print: null, LiveWanted: false, Job: false, Waiting: false } && !facts.ModUp)
        {
            Row(rows, "outside play: nothing to end");
            return (state, Nothing);
        }
        Row(rows, "outside play: ends the preview and Live");
        return Stop(state, facts, keep: true, gone: false, rows);
    }

    /// <summary>
    /// A save's job, the preview's removal it took ended (Job.SaveWait, cell 14), then from Poll while it waits: a stop that redrew the character
    /// (<paramref name="redrawn"/>) starts the save once that redraw has ended, the character drawn again (its body skeleton back, the facts'
    /// TargetDrawn; the save doesn't need it shown, so a character hidden in GPose doesn't wait). The removal it awaited returned after
    /// Penumbra's redraw, which comes before the body does: drawn from then on is drawn again. The wait's deadline is the one wait's
    /// (DrawWaitUntil, 10 s from its first frame without the character); until then the start is owed (SaveOwed), kept through any end of the
    /// preview but the window's close (SaveReleased). Never drawn again by the deadline, the save is told it gave up (the flag) and goes ahead,
    /// and the preview's end says why (GiveUp). A stop that redrew nothing, the character drawn already, or no actor starts it at once.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) SaveWait(PlaybackState state, PlaybackFacts facts, bool redrawn, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        var unowed = state.SaveOwed ? state with { SaveOwed = false, DrawWaitUntil = null } : state;
        if (!redrawn)
        {
            Row(rows, "save: no redraw to wait for");
            return (unowed, SaveGoesOn);
        }
        if (facts.Actor == null || facts.TargetDrawn)
        {
            Row(rows, "save: goes on");
            return (unowed, SaveGoesOn);
        }
        var until = SaveDeadline(state) ?? extra.Now + PlaybackState.DrawWait;
        if (until > extra.Now)
        {
            Row(rows, "save: waits for the redraw to end");
            return (state with { SaveOwed = true, DrawWaitUntil = until }, Nothing);
        }
        Row(rows, "save: goes on without the character");
        var (after, orders) = GiveUp(unowed, facts, rows);
        return (after, [SaveGaveUp, .. orders]);
    }

    /// <summary>The window closes while a save waits for its stop's redraw: it starts now, as Poll no longer steps its wait (cell 14).</summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) SaveReleased(PlaybackState state, ICollection<string>? rows)
    {
        if (!state.SaveOwed)
            return (state, Nothing);
        Row(rows, "save: released, the window closes");
        return (state with { SaveOwed = false, DrawWaitUntil = null }, SaveGoesOn);
    }

    /// <summary>
    /// An outside play ended Live on every actor (review R-F2): Live coming back here by itself over a build doesn't any more, the build going
    /// on, and a waiting preview keeps waiting without Live over it once it plays. With neither, nothing.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) ReliveForgotten(PlaybackState state, ICollection<string>? rows)
    {
        if (!state.LiveAfterPreview && !state.Waiting)
            return (state, Nothing);
        Row(rows, "relive: forgotten");
        return (state.LiveAfterPreview ? state with { LiveAfterPreview = false } : state, state.Waiting ? WaitsAlone : Nothing);
    }

    /// <summary>
    /// Live comes down, as StopLive took it down: nothing while Live isn't on; else Live's fields and the motion its display started on;
    /// Live's looks with their mod, when it has looks up or a look reload of Live runs (the redraw owed taken); the display; the playback
    /// unless it keeps playing (<paramref name="keep"/>) or holds a body handed over under a face (<paramref name="keepBody"/>); and the
    /// target, unless Live ran over a built preview and keeps it, which then shows as built again. Returns whether the looks' mod was
    /// removed, and whether the playback still plays after.
    /// </summary>
    private static (PlaybackState Next, bool Removed, bool Playing) LiveDown(PlaybackState state, PlaybackFacts facts, bool keep,
        ImmutableArray<PlaybackOrder>.Builder orders, ICollection<string>? rows, bool keepBody = false)
    {
        if (!state.LiveWanted)
        {
            Row(rows, "live end: not on");
            return (state, false, facts.Active);
        }
        var onPreview = state.LivePreview != null;
        var next = state with
        {
            LiveWanted = false, LiveStarted = false, DrawWaitUntil = null, LiveRedrawn = false, LiveReloaded = false, LivePreview = null, Away = null, Again = null,
            PastDeadline = false,
        };
        // On the clip's own file the target goes while the clip plays on: the playback replays it after a redraw, Live's looks' too.
        if (keep && !onPreview && facts.Active && state.Print != null)
        {
            Row(rows, "live end: gives the replay back");
            if (LetGoOfClip(state, facts, PlaybackSites.StopLive, orders, rows))
                next = Started(next, GroupStart.ToFrame);
        }
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetMotion));
        var removed = false;
        if (state.LiveLooks || facts.LooksLive)
        {
            // A look update redrew the character to load them, so it is redrawn again for the effects' own files, however Live ends.
            Row(rows, "live end: its looks come down");
            next = Forgotten(next, orders);
            removed = ModDown(facts, state.Actor, owed: true, orders, rows);
        }
        orders.Add(new PlaybackOrder(PlaybackAct.StopDisplay, PlaybackSites.StopLive, Catch: OrderCatch.LiveNote));
        // The display's stop leaves the playback as it was (MotionLiveDisplay never reaches it), and so does the mod's removal: the
        // facts still say whether it plays.
        var playing = facts.Active;
        if (playing && keepBody && !keep)
            // The playback holds the body a face was handed over onto: stopped, the face's build would play on the actor's idle.
            Row(rows, "live end: the body under the face plays on");
        else if (playing && !keep)
        {
            orders.Add(new PlaybackOrder(PlaybackAct.StopPlayback, PlaybackSites.StopLive, Catch: OrderCatch.LiveNote));
            playing = false;
        }
        if (onPreview && keep)
        {
            Row(rows, "live end: back to the built preview");
            orders.Add(new PlaybackOrder(PlaybackAct.BackToBuilt));
            // Live still owed the play after a redraw from outside: the preview owes it now (PollRedraw).
            if (state.LiveRedrawn)
            {
                Row(rows, "live end: the preview plays it again after the redraw");
                next = next with { Away = state.Away ?? 0 };
            }
        }
        else
        {
            Row(rows, keep ? "live end: the clip plays on" : "live end: with its playback");
            next = next with { Print = null };
        }
        orders.Add(Sought(-1));
        return (next, removed, playing);
    }

    // Live's end by itself (StopLive): a preview starting, Live toggled off over a built preview (keeping it), a test script.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveEnd(PlaybackState state, PlaybackFacts facts, bool keep, ICollection<string>? rows)
    {
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>();
        var (next, _, _) = LiveDown(state, facts, keep, orders, rows);
        return (next, orders.Count == 0 ? Nothing : orders.ToImmutable());
    }

    /// <summary>
    /// Live ends on <paramref name="text"/>. Over a built preview the preview ends too: its temporary mod would otherwise keep playing a
    /// build that may be stale, with nothing left to remove it. Else Live ends with its playback. The Live error is the text, also none.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveFailed(PlaybackState state, PlaybackFacts facts, string? text, ICollection<string>? rows)
    {
        var onPreview = state.LivePreview != null;
        Row(rows, onPreview ? "live failed: the preview too" : "live failed: Live ends");
        var (next, orders) = onPreview ? Stop(state, facts, keep: false, gone: false, rows) : LiveEnd(state, facts, keep: false, rows);
        return (next with { LiveError = text }, orders);
    }

    /// <summary>
    /// Live's display ended itself, such as on a skeleton without a bone the layers move, the character left, an error: on the clip's
    /// own file the clip plays on, the error set; over a built preview the preview ends too, as for every other Live error, so its
    /// temporary mod goes. A redraw from outside never gets here: the Body door lets go of the display first and starts it again.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) DisplayEnded(PlaybackState state, PlaybackFacts facts, string? text, ICollection<string>? rows)
    {
        if (state.LivePreview != null)
        {
            Row(rows, "display ended: over a preview");
            return LiveFailed(state, facts, text, rows);
        }
        Row(rows, "display ended: the clip plays on");
        var (next, orders) = LiveEnd(state, facts, keep: true, rows);
        return (next with { LiveError = text }, orders);
    }

    /// <summary>
    /// Live refused under way: the game playing another file for the clip (<paramref name="fileChanged"/>) on the clip's own file ends
    /// Live, the character playing on with the file the game plays now, the error set; anything else is a Live error.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LiveBlocked(PlaybackState state, PlaybackFacts facts, bool fileChanged, string? text,
        ICollection<string>? rows)
    {
        if (!fileChanged || state.LivePreview != null)
        {
            Row(rows, "live blocked: a Live error");
            return LiveFailed(state, facts, text, rows);
        }
        Row(rows, "live blocked: the file changed, the clip plays on");
        var (next, orders) = LiveEnd(state, facts, keep: true, rows);
        return (next with { LiveError = text }, orders);
    }

    // The looks shown with a preview that ended or is replaced are forgotten (ForgetPreviewLooks): a running update is ignored (another
    // epoch), Live's looks and the hold go, and so does a play owed after a redraw, with the wait's deadline; a job whose step waited for
    // the character is told (Settled); the content side's own fields go by order.
    private static PlaybackState Forgotten(PlaybackState state, ImmutableArray<PlaybackOrder>.Builder orders)
    {
        state = Settled(state, orders);
        orders.Add(new PlaybackOrder(PlaybackAct.ForgetLooks));
        return state with
        {
            LooksEpoch = state.LooksEpoch + 1, LiveLooks = false, ReloadHold = null, Away = null, Again = null, DrawWaitUntil = SaveDeadline(state), PastDeadline = false,
            LiveReloaded = false,
        };
    }

    // The mod comes down, as StopTemporaryMod took it down: the files it shows let go, then the removal. Whether it ordered the removal.
    private static bool ModDown(PlaybackFacts facts, ushort? actor, bool owed, ImmutableArray<PlaybackOrder>.Builder orders, ICollection<string>? rows)
    {
        orders.Add(new PlaybackOrder(PlaybackAct.ClearFiles));
        return Removal(facts, actor, owed, orders, rows);
    }

    /// <summary>
    /// The mod's removal while it is up or busy. A stop's (<paramref name="owed"/>) takes the redraw owed for <paramref name="actor"/>,
    /// which the shell reads and clears at the moment of the order; else <paramref name="actor"/> is the one to redraw, when named. With
    /// nothing to remove, a stop's owed redraw is dropped. Whether it ordered the removal.
    /// </summary>
    private static bool Removal(PlaybackFacts facts, ushort? actor, bool owed, ImmutableArray<PlaybackOrder>.Builder orders, ICollection<string>? rows)
    {
        if (facts.ModUp || facts.ModBusy)
        {
            Row(rows, "mod: removed");
            orders.Add(new PlaybackOrder(PlaybackAct.RemoveMod, PlaybackSites.StopTemporaryMod, Actor: actor, Flag: owed));
            return true;
        }
        Row(rows, "mod: nothing up");
        if (owed)
            orders.Add(new PlaybackOrder(PlaybackAct.DropRedraw));
        return false;
    }

    /// <summary>
    /// A preview pressed (StartPreview, and inside QueuePreview's and the toggle's steps): while a link track builds it waits for it, so it
    /// shows what Live will, its arguments kept by the shell (<paramref name="live"/>: Live over it once it plays); else the wait goes, and
    /// with an actor in GPose the content side is asked to prepare it for that actor. Live stays on until the preview is sure to start.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Pressed(PlaybackState state, PlaybackFacts facts, bool live, ICollection<string>? rows)
    {
        if (facts.Links)
        {
            Row(rows, "preview: waits for a link track");
            return (state with { Waiting = true }, [new PlaybackOrder(PlaybackAct.Wait, Flag: live)]);
        }
        var next = state with { Waiting = false };
        if (facts.Actor is not { } actor)
        {
            Row(rows, "preview: no actor");
            return (next with { PreviewError = PreviewNoActor }, Nothing);
        }
        Row(rows, "preview: asks the content");
        return (next, [new PlaybackOrder(PlaybackAct.Prepare, Actor: actor, Flag: live, Asks: true)]);
    }

    /// <summary>
    /// The content half answered. A refusal is the error, Live left on. Ready: Live's return marked (Live on, or a face's preview), Live ends
    /// through the End door, the files are held on the collection, the build moves to the next epoch (a job still running takes its mod
    /// down again), the looks shown are forgotten, the actor is the target's, the error goes, the job runs, the frame last sought is none,
    /// and the build starts on that epoch. Live's end reads the facts after the content half (gathered again then, as the old code gathered
    /// them for its End door there).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Prepared(PlaybackState state, PlaybackFacts facts, PlaybackEvent happened,
        ICollection<string>? rows)
    {
        if (happened.Answer != Answer.Ok)
        {
            Row(rows, "preview: the content refuses");
            return (state with { PreviewError = happened.Text }, Nothing);
        }
        Row(rows, "preview: starts");
        var asked = happened.Asked;
        var relive = state.LiveWanted || asked.Flag;
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>();
        // A face's preview over a handed-over body (HeldRedraw) keeps the playback, as it does with Live off: it puts the body back after the redraw.
        var (next, _, _) = LiveDown(state, facts, keep: false, orders, rows, keepBody: state.HeldRedraw != null);
        orders.Add(new PlaybackOrder(PlaybackAct.SetFiles));
        next = Forgotten(next with { BuildEpoch = next.BuildEpoch + 1 }, orders);
        next = next with { Actor = asked.Actor, PreviewError = null, Job = true, JobEpoch = next.BuildEpoch, LiveAfterPreview = relive };
        orders.Add(Sought(-1));
        // A job that never started comes back as a throw (Answer), and ends the preview (phase 4 Task 5 (a)).
        orders.Add(new PlaybackOrder(PlaybackAct.Build, Frame: next.BuildEpoch, Catch: OrderCatch.Answer));
        return (next, orders.ToImmutable());
    }

    /// <summary>
    /// Preview for the play bar over every actor: nothing in the way, pressed now; a preview already building, nothing; another edit running
    /// in the animation service (such as another actor's build), it waits for it; else the block's text is the error, past this clip's end and
    /// a save at once (Task 10: it waits only when the block is a running edit). Pressed again while a preview waits, the press replaces the
    /// wait as a whole (ruling B): it decides as if that wait weren't there, so it starts now, waits again with its own arguments (behind a
    /// running edit, this workspace's own build under a wait for a link track, or the preview mod busy) or ends the wait with the refusal's text.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Queued(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        var (reason, text) = PreviewBlock(state, facts, extra);
        if (reason == PreviewRefusal.None)
        {
            Row(rows, "queue: not blocked");
            return Pressed(state, facts, live: false, rows);
        }
        var replaced = state.Waiting;
        if (replaced)
        {
            Row(rows, "queue: a second press replaces the wait");
            state = state with { Waiting = false };
            (reason, text) = PreviewBlock(state, facts, extra);
            if (reason == PreviewRefusal.None)
            {
                Row(rows, "queue: not blocked");
                return Pressed(state, facts, live: false, rows);
            }
        }
        else if (state.Job)
        {
            Row(rows, "queue: a preview is being built");
            return (state, Nothing);
        }
        // Building only for a wait replaced over this workspace's own build: it waits for that build as for another edit. A replaced wait
        // also waits on the preview mod busy, as the wait it replaces would at its turn (Poll); a first press there is refused as before.
        if (reason is PreviewRefusal.EditRunning or PreviewRefusal.Building || reason == PreviewRefusal.PreviewBusy && replaced)
        {
            Row(rows, reason switch
            {
                PreviewRefusal.Building => "queue: waits for its own build",
                PreviewRefusal.PreviewBusy => "queue: waits for the preview mod",
                _ => "queue: waits for another edit",
            });
            return (state with { Waiting = true }, [new PlaybackOrder(PlaybackAct.Wait)]);
        }
        Row(rows, "queue: refused");
        return (state with { PreviewError = text }, Nothing);
    }

    /// <summary>
    /// Every frame (Poll), its blocks in the old order. A preview waiting for a link track, or for another actor's build, starts once that is
    /// done: the block reads the state without the wait; the start is asked, and the blocks after it follow its answer (a preview started this
    /// Poll keeps its job). Something of a job still running holding it then (this workspace's own build, whose job PollJob takes below; the
    /// preview mod busy, such as a removal), it waits on with its own arguments (Task 10). Blocked for another reason, the wait ends: by a save
    /// or the shared frame past this clip's end with that block's text (ruling C), with no playback with why, and with no clip open (the clip
    /// gone) without a word. Then the job that ended (PollJob), the removal that ended (PollStop) and the service ending the preview itself
    /// (PollEnd). The wait's block calls nothing and writes only the wait and its text: the service the job's block reads is as the old block
    /// read it. First of all, once playback is available again, the why a wait's turn ended on with none goes (phase 4 Task 5 (c)).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) Poll(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (state.UnavailableAtTurn is { } why && facts.Available)
        {
            Row(rows, "poll: playback is back, the wait's why goes");
            state = state with { UnavailableAtTurn = null, PreviewError = state.PreviewError == why ? null : state.PreviewError };
        }
        if (state.Waiting && !facts.Links && !facts.Building)
        {
            var next = state with { Waiting = false };
            // No clip open reads as a save (Saving): checked first, so it ends the wait as before, without the save's text.
            if (facts.Clip == null)
            {
                Row(rows, "poll: the wait is over, blocked");
                state = next;
            }
            else
            {
                var (reason, text) = PreviewBlock(next, facts, extra);
                if (reason == PreviewRefusal.None)
                {
                    Row(rows, "poll: the wait is over, the preview starts");
                    return (next, StartWaitingAsked);
                }
                // Another edit running can't block here (the facts' Building is the wait's own condition).
                if (reason is PreviewRefusal.Building or PreviewRefusal.PreviewBusy)
                    Row(rows, "poll: a job still runs at the wait's turn, it waits on");
                else
                {
                    Row(rows, "poll: the wait is over, refused");
                    state = next with { PreviewError = text, UnavailableAtTurn = reason == PreviewRefusal.Unavailable ? text : null };
                }
            }
        }
        return PollJob(state, facts.Building, facts, extra, rows);
    }

    // The build's job ended (the animation service runs nothing, as building reads it): the job goes. It writes the job only: the removal read
    // after it is as the old block read it. A failed build ends the preview as a refused one does, its failure the text (BuildEnded, phase 4
    // Task 5 (f)); its orders may end in an asked one, so this Poll stops there and the next takes the removal's end and the rest.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) PollJob(PlaybackState state, bool building, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (state.Job && !building)
        {
            // Its job gone (cancelled) while the build's play waited for the character: nothing owes that play, or waits to be told.
            if (state.BuildOwed != null)
            {
                Row(rows, "poll: the job ended while its play waited");
                state = state with { BuildOwed = null, DrawWaitUntil = null };
            }
            if (extra.BuildFailed is { } failed)
            {
                Row(rows, "poll: the build failed");
                // Still this preview's build: no end of the preview since its job started (every end moves the build's epoch on). Ended
                // meanwhile, what plays now (Live, a loader's clip) isn't the build's to end: its failure is the error alone, as before.
                if (state.JobEpoch == state.BuildEpoch)
                    return BuildEnded(state with { Job = false }, facts, failed, extra, rows);
                Row(rows, "poll: the build failed after its preview ended");
                state = state with { Job = false, PreviewError = failed };
            }
            else
            {
                Row(rows, "poll: the job ended");
                state = state with { Job = false };
            }
        }
        return PollStop(state, facts, extra, rows);
    }

    // The mod's removal ended: taken, asked (a fault comes back with its text); the last block follows its answer.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) PollStop(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra, ICollection<string>? rows)
    {
        if (extra.StopEnded)
        {
            Row(rows, "poll: the removal ended");
            return (state, StopEndedAsked);
        }
        return PollEnd(state, facts, extra, rows);
    }

    /// <summary>
    /// A look update ended. On another epoch (a stop or a new preview since) nothing. Ended well: its looks are the ones shown, and Live's
    /// looks are up when it was Live's with looks (else down). Failed: its error. Cancelled: nothing.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LooksEnded(PlaybackState state, PlaybackEvent happened, ICollection<string>? rows)
    {
        if (happened.Epoch != state.LooksEpoch)
        {
            Row(rows, "looks ended: another epoch");
            return (state, Nothing);
        }
        switch (happened.Answer)
        {
            case Answer.Ok:
                Row(rows, "looks ended: shown");
                return (state.LiveLooks == happened.Flag ? state : state with { LiveLooks = happened.Flag }, LooksShown);
            case Answer.Threw:
                Row(rows, "looks ended: failed");
                return (state with { PreviewError = LooksFailed + happened.Text }, Nothing);
            default:
                Row(rows, "looks ended: cancelled");
                return (state, Nothing);
        }
    }

    // New looks settled, the content side says (when to settle, what is stale and which files go in are its): the update on the looks'
    // epoch, for Live or the preview; looks whose files can't be made are the error instead.
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) LooksSettled(PlaybackState state, PlaybackEvent happened, ICollection<string>? rows)
    {
        if (happened.Text is { } failed)
        {
            Row(rows, "looks settled: the files can't be made");
            return (state with { PreviewError = failed }, Nothing);
        }
        Row(rows, "looks settled: reload");
        return (state, [new PlaybackOrder(PlaybackAct.LookReload, Flag: happened.Flag, Frame: state.LooksEpoch)]);
    }

    /// <summary>
    /// Poll's last block: the service ends the preview on its own when GPose ends or Penumbra restarts. The target, the previewed
    /// document (not the skeleton choice: the old block left it) and the looks go, with no call. Live plays the clip's own file and
    /// needs no temporary mod. Read after Poll's own blocks: a job they found ended no longer holds the preview. The removal's block takes
    /// a field only: the mod read here is as the old block read it. A preview that goes on comes to the redraw's block (PollRedraw).
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) PollEnd(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        if (state.Print == null || state.Job || facts.ModUp || facts.ModBusy || state.LiveWanted)
            return PollRedraw(state, facts, extra, rows);
        Row(rows, "poll: the service ended the preview");
        var orders = ImmutableArray.CreateBuilder<PlaybackOrder>(5);
        // Penumbra restarted under a clip that plays on: the playback replays it after a redraw.
        var played = false;
        if (facts.Active)
        {
            Row(rows, "poll: gives the replay back");
            played = LetGoOfClip(state, facts, PlaybackSites.Poll, orders, rows);
        }
        orders.Add(new PlaybackOrder(PlaybackAct.DropDocument));
        orders.Add(Sought(-1));
        var next = Forgotten(played ? Started(state with { Print = null }, GroupStart.ToFrame) : state with { Print = null }, orders);
        return (next, orders.ToImmutable());
    }

    /// <summary>
    /// Poll's redraw block (design 5.6, ruling Q2): the Timeline's own clip after a redraw from outside, played again by the rules, not
    /// the playback (its plays are the rules' own, Owned). First a clip played again goes back to its frame once its control shows (Again:
    /// a play binds the clip a frame or more later), under a preview or Live, unless the user stepped or scrubbed meanwhile; nothing to go
    /// back to once the playback or the target is gone; a second redraw before then owes the play once more, the frame kept. Then, under a plain preview (Live has its own Body door; a build redraws for itself): the target's body taken by a redraw
    /// from outside while its clip plays, paused or not (not a look reload's redraw, which plays it again itself), is remembered with the
    /// frame it was on (Away), the end's repeat disarmed (mid-redraw the clip has no control, which it would take for its end); once the
    /// character shows (the one wait, BodyWait: 10 s at most, then the preview ends), the clip plays again once and goes back to the frame it was on (not in the
    /// play group, which puts it on the shared frame, nor from its start); paused, it is paused in the play's own call at the playback's
    /// held clip time, its sounds held (cell 6, 881), and the playhead goes onto that time's frame (the play's answer). A refused play ends the
    /// playback with why, as the playback's own replay did. A game clip (no target) and another play on the actor (another timeline,
    /// such as the Physics window's walk) are the playback's to play again.
    /// </summary>
    private static (PlaybackState, ImmutableArray<PlaybackOrder>) PollRedraw(PlaybackState state, PlaybackFacts facts, PlaybackExtra extra,
        ICollection<string>? rows)
    {
        // A job's step owed until the character shows (the one wait): the build's play, a look reload's step after its redraw.
        if (state.BuildOwed is { } owed)
            return BuildPlay(state, facts, new PlaybackEvent(PlaybackEventKind.BuildPlay, Epoch: state.BuildEpoch, Timeline: owed.Timeline, Print: owed.Print,
                Actor: owed.Actor, Face: owed.Face, Loop: owed.Loop), extra, rows);
        if (state.ReloadOwed)
            return AfterReload(state, facts, state.LooksEpoch, extra, rows);
        // A save's start owed until the character its stop redrew shows (cell 14).
        if (state.SaveOwed)
            return SaveWait(state, facts, redrawn: true, extra, rows);
        if (state.Again != null && (state.Print == null || !facts.Active))
        {
            Row(rows, "redraw: nothing to go back to");
            return (state with { Again = null }, Nothing);
        }
        // In the play group the group puts a clip played again on the shared frame (cell 9): no frame of its own to go back to.
        if (state.Again != null && facts.Grouped)
        {
            Row(rows, "redraw: the group puts it on the shared frame");
            return (state with { Again = null }, Nothing);
        }
        // Played again, the body there. Taken away again before the clip bound (a second redraw), the clip is owed once more and the
        // frame kept (below, or Live's Body door).
        if (state.Again is { } seconds && state.Away == null && facts.TargetDrawn)
        {
            // While the clip waits for its control nothing but a user's seek sets a held time (the play cleared it, the pause read none):
            // a step or a scrub since wins over the seek back.
            if (facts.Clip is { Scrub: true } || facts.HeldSeconds != null)
            {
                Row(rows, "redraw: the user's frame wins");
                return (state with { Again = null }, Nothing);
            }
            if (!facts.Control)
            {
                Row(rows, "redraw: waits for the clip");
                return (state, Nothing);
            }
            Row(rows, "redraw: back to the frame it was on");
            return (state with { Again = null },
                [new PlaybackOrder(PlaybackAct.Seek, PlaybackSites.AfterRedraw, Print: extra.Played ?? state.Print, Seconds: seconds, Catch: OrderCatch.Guarded)]);
        }
        if (state.LiveWanted || state.Job)
            return (state, Nothing);
        if (state.Print is not { } print)
        {
            if (facts.Active && !facts.TargetDrawn && facts.Actor != null)
                Row(rows, "redraw: a game clip is replayed by the service");
            return (state, Nothing);
        }
        if (state.Away is { } frame)
        {
            // Each exit of the wait clears its deadline (review F3).
            if (!facts.Active)
            {
                Row(rows, "redraw: the playback ended meanwhile");
                return (state with { Away = null, Again = null, DrawWaitUntil = null }, Nothing);
            }
            // Another play started on the actor meanwhile (the Physics window's walk): the playback plays that again.
            if (facts.Timeline != state.Timeline)
            {
                Row(rows, "redraw: another play is replayed by the service");
                return (state with { Away = null, Again = null, DrawWaitUntil = null }, Nothing);
            }
            // The one wait: until the character shows, so its sounds play (Q3); 10 s without it, the preview ends (Q6).
            var (seen, wait) = BodyWait(state, facts, extra, job: false, rows);
            if (wait == Wait.Waits)
            {
                Row(rows, "redraw: waits for the body");
                return (seen, Nothing);
            }
            if (wait == Wait.GaveUp)
                return GiveUp(seen, facts, rows);
            state = seen;
            // The play is asked (its flag: paused), so a refused one ends the playback, as the playback's own replay ended it; it goes to the
            // actor it played on, whoever the GPose target is now, as the playback's own replay did. A frame kept from a redraw before
            // (Again) still is the one to go back to.
            Row(rows, "redraw: the rules replay what they played");
            var play = Target(state, print, PlaybackSites.AfterRedraw) with { Asks = true, OnActor = true };
            if (facts.Paused)
            {
                // Paused at its held clip time in the play's own call (cell 6): the playback holds that time once the clip binds, so no
                // seek back is owed.
                Row(rows, "redraw: plays again paused");
                return (state with { Away = null, Again = null, RepeatArmed = false }, [PausedAt(play, ReplayHold(state, facts))]);
            }
            return (state with { Away = null, Again = state.Again ?? (facts.Grouped ? null : AgainAt(frame)), RepeatArmed = false }, [play]);
        }
        if (facts.TargetDrawn || !facts.Active || facts.Actor == null || facts.Looks)
            return (state, Nothing);
        if (facts.Timeline != state.Timeline)
        {
            Row(rows, "redraw: another play is replayed by the service");
            return (state, Nothing);
        }
        // The playhead is the clip's frame only once it took this play's clip time; a clip never seen playing since its start was at its
        // start (a face's never is: its control can't be read).
        Row(rows, "redraw: the body went under a preview");
        return (state with { Away = facts.Clip is { Followed: true } clip ? clip.Playhead : 0, RepeatArmed = false, PastDeadline = false }, Nothing);
    }

    /// <summary>
    /// <c>PlaybackCall</c>'s effect on the preview error: cleared when the call returned true, set to the message when it threw,
    /// left as it was when it returned false.
    /// </summary>
    public static PlaybackState Guarded(PlaybackState state, Answer answer, string? text) => answer switch
    {
        Answer.Ok => state with { PreviewError = null },
        Answer.Threw => state with { PreviewError = text },
        _ => state,
    };

    /// <summary>
    /// A caught throw's note: Stop's own stop sets the preview error (<see cref="OrderCatch.StopNote"/>), StopLive's calls the Live
    /// error (<see cref="OrderCatch.LiveNote"/>). Any other catch, or a call that didn't throw, leaves the state as it was.
    /// </summary>
    public static PlaybackState Noted(PlaybackState state, OrderCatch caught, Answer answer, string? text) => (caught, answer) switch
    {
        (OrderCatch.StopNote, Answer.Threw) => state with { PreviewError = text },
        (OrderCatch.LiveNote, Answer.Threw) => state with { LiveError = text },
        _ => state,
    };
}
