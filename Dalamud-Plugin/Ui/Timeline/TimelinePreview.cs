using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What plays on the GPose actor for the open clip. The play bar's Preview builds the edited clip, shows it
/// through a Penumbra temporary mod on the actor's collection and plays it there, with pause,
/// replay and stop: paused, the playhead scrubs the pose; playing, it follows the clip. Live plays the
/// clip's own file instead and shows its bone layers over it, swapped in by <see cref="MotionLiveDisplay"/>
/// whenever the document changes. While either runs, effect looks reach the game without building again;
/// sound changes wait for Preview. Outside GPose the playhead may follow the clip your character plays. Every
/// playback call runs here, on the framework thread.
/// </summary>
internal sealed class TimelinePreview : IPlayGroupMember, IPlaybackHands
{
    private readonly TimelineSession session;
    private readonly MotionDecode decode;
    // What the preview shows: the built preview, the content half of a start, the looks and what Live's display starts on. The shell reads
    // it through its properties and carries its orders out by calling into it.
    private readonly PreviewContent content;
    // Every call of the playback, the preview mod and the Live display goes through the port, into the trace, which reads the
    // playback state here (State) after each entry.
    private readonly PlaybackPort port;
    // The playback state, written only by the rules (Run) and the mirror's Guarded folds; the trace shows it (State). Of its fields:
    // the target's Actor is the GPose actor whose collection got the preview (playing on another would show the unedited clip), Face
    // an expression's timeline playing on the face only, and Loop a clip that loops on its own (one that doesn't is played again at its
    // end, RepeatAtEnd, once RepeatArmed saw it playing before its end since it last started). MemberStarted: it started again by itself
    // since the play group last looked (a new Preview, Live, a look reload). DrawWaitUntil: until when the rules wait for the character
    // to show again after a redraw, ours or from outside, before Preview and Live end (ms of Environment.TickCount64); BuildOwed and
    // ReloadOwed: the build's play and a look reload's step that wait for it. LiveRedrawn: a redraw from
    // outside took the body away under Live, so Live plays the clip again (over a built preview, the build) and a paused one pauses
    // again; a look update's redraw under Live on the clip's own file counts too (BeforeReload). Away and Again: after a redraw from
    // outside the rules play the Timeline's own clip again themselves, a plain preview's too, from the frame it was on (the playback
    // plays again only what the Timeline didn't play: the loader's, Reload's, a save state's, the Physics window's). LivePreview: Live turned on over a built preview, its layers on the file the
    // preview built, which the game plays as it is (a rebuild already in the character's race, so every position shows); turning Live
    // off goes back to that preview. LiveAfterPreview: Preview was pressed while Live was on, so Live comes back on over the new build.
    // LiveLooks: Live's temporary mod with looks is up (Live itself plays the clip's own file and needs none). ReloadHold: the frame the
    // rules once held a paused clip at after a look update or a redraw, read from older recordings only: such a clip is now paused at its
    // held clip time in its play (cells 6, 8).
    private PlaybackState state;
    // The facts as gathered, with the real bindings, and the copy the entries hand the trace, with its stand-ins: gathered again
    // once something they read changed without a port call, the port called since, or the trace forgot its stand-ins.
    private (PlaybackFacts? Real, PlaybackFacts? Stood) facts;
    private bool factsStale = true;
    private int factsCalls;
    private int factsClears;
    private int factsGathered;
    private Func<PlaybackFacts?>? factsRead;

    public TimelinePreview(TimelineSession session, MotionDecode decode, EffectLookEditor effectLooks, SoundFiles soundFiles)
    {
        this.session = session;
        this.decode = decode;
        port = new PlaybackPort(session, State);
        content = new PreviewContent(session, effectLooks, soundFiles, FacesChoice);
    }

    /// <summary>What playback saw and did here.</summary>
    internal PlaybackTrace Trace => port.Trace;

    // What this workspace plays through the Timeline for the play group, as of its last update: the binding and the
    // played length in seconds; null while it plays nothing (a clip only playing by itself isn't driven).
    private string? memberFingerprint;
    private float? memberLength;
    // A clip the loader plays, as a member: its binding and the timeline playing it (LoaderFingerprint).
    private string? loaderFingerprint;
    private ushort loaderTimeline;
    // The frame the editor's playhead was last set to from the group's, so a step or scrub is told from it; and the shared
    // frame past this clip's end it was last set to.
    private int lastMirror = -1;
    private int? lastGroupFrame;
    // The playhead took the clip's time from its control since the last play through the port (the facts' Followed): only then is it
    // the frame the clip is on.
    private bool playheadFollowed;

    /// <summary>Why key edits and gizmo drags wait while the shared frame is past this clip's end.</summary>
    internal const string PastEnd = PlaybackRules.PastEnd;

    /// <summary>The warning while GPose's Face Camera turns the head.</summary>
    internal const string FaceCameraTurnsHead = "⚠ Face Camera is overriding head turns.";

    /// <summary>The warning while GPose's own motion pause holds the playing clip still.</summary>
    internal const string MotionPaused = "⚠ Motion is paused in GPose.";
    // The build's worker (StartPreview's callback) reads this copy, never the state: it is written with the state's field.
    private volatile int workerGeneration;

    // A preview redrew the character to load its files, so ending it redraws it again: marked by the build's worker and the framework
    // thread, and taken by whichever side makes that redraw (F5).
    private readonly RedrawMark previewRedrawn = new();
    private Task? previewStop;
    private int lastSeekFrame = -1;
    // A redrawn character shows 65 to 120 ms after Penumbra's redraw event (in game, 2026-10-10), once in 2.5 s (2026-11-24). Reload's
    // wait gives up when the rules' wait does.
    private static readonly TimeSpan ShowWait = TimeSpan.FromMilliseconds(PlaybackState.DrawWait);
    private static readonly TimeSpan ShowPoll = TimeSpan.FromMilliseconds(15);
    // The build's job and a look reload's job, each waiting on the framework thread to be told their step after the redraw ran or their
    // preview ended (the rules' BuildDone, ReloadDone), so the animation service stays busy as long as before (Review Focus 4); and what
    // the build shows once it plays (its Publish and LearnProps), kept until then.
    private TaskCompletionSource<(bool Played, string? Text)>? buildDone;
    private PreviewContent.BuildShown? buildShown;
    private TaskCompletionSource? reloadDone;
    // The last build's own job's result, which its job writes before the animation service reads idle: its failure is the build's note
    // (Task 10), not the service's last failed job of any kind.
    private PreviewJobResult? buildJob;
    // The builds' jobs by number: this preview reports them, not the dock (Task 7).
    private readonly OwnedJobs buildJobs = new();
    // A save's job, waiting on the framework thread to be told it starts (the rules' SaveDone, cell 14: true when their wait gave up), and
    // whether the mod's removal running redraws the character (a stop that took the redraw owed), which a save waits for.
    private TaskCompletionSource<bool>? saveDone;
    private bool stopRedraws;
    // The save was released (the window's close, its Cancel) since the last Stop: the next save's wait isn't set up (F1).
    private bool saveReleased;

    // A look update's job (ShowAndReload), and its looks, whether it was Live's and its epoch, while it runs.
    private Task? lookSync;
    private (ImmutableDictionary<string, TimelineEffectEdit> Looks, PreviewContent.PlacesShown? Placed, bool Live, int Generation)? lookSyncing;
    // A preview asked for while a link track built, or another actor's build ran: it starts once that is done (see Poll), with the tracks
    // Live shows. The state holds whether one waits; the wait's arguments are kept here, set whole by the rules' Wait order (a second press
    // replaces them, ruling B), kept as they are while a job still holds the wait at its turn (Task 10), and read only while the state waits.
    private (SkeletonStandard? Repair, bool Live)? waitingFor;

    /// <summary>Live is on, or waits to start.</summary>
    public bool LiveWanted => state.LiveWanted;

    /// <summary>Why Live ended, when it ended with an error; null after a plain stop and once Live starts again.</summary>
    public string? LiveError => state.LiveError;

    /// <summary>Whether Live starts again by itself once the preview being built plays.</summary>
    public bool LiveAfterPreview => state.LiveAfterPreview;
    /// <summary>Live plays on the character.</summary>
    public bool LiveStarted => state.LiveStarted;
    /// <summary>The GPose actor the preview or Live plays on.</summary>
    public ushort? Actor => state.Actor;
    /// <summary>The binding fingerprint of what the preview or Live plays; null while neither does.</summary>
    public string? Fingerprint => state.Print;
    /// <summary>A full preview was built and shown for <paramref name="loaded"/>'s clip since the window opened.</summary>
    public bool BuiltOnce(AnimationTimelineSource loaded) => content.BuiltOnce(loaded);
    /// <summary>A preview is being built, or waits for a link track to build first.</summary>
    public bool Building => state.Job || state.Waiting && waitingFor != null;
    /// <summary>The preview's build runs (its job).</summary>
    internal bool Job => state.Job;
    /// <summary>The face of the document the preview was built from; null for none or a clip's.</summary>
    internal TimelineFace? BuiltFace => content.BuiltFace;
    /// <summary>Live runs over a built preview, not over the clip's own file.</summary>
    internal bool LiveOverBuild => state.LivePreview != null;
    /// <summary>The preview waits its turn: behind another edit, a link track, its own build or the preview mod.</summary>
    internal bool Waiting => state.Waiting;
    /// <summary>The animation service's job <paramref name="job"/> is one of this preview's builds, which it reports itself.</summary>
    internal bool OwnsJob(long job) => buildJobs.Owns(job);
    /// <summary>The removal of the preview's temporary mod, while it runs.</summary>
    public Task? Stopping => previewStop;

    /// <summary>The removal of the temporary mod running redraws the character: a save that takes it waits for the character to show (cell 14).</summary>
    internal bool StopRedraws => previewStop != null && stopRedraws;

    /// <summary>
    /// For a save's job, on the framework thread, once the preview's removal it took has ended (cell 14): the task the save starts after. With
    /// <paramref name="redrawn"/> (that removal redrew the character, <see cref="StopRedraws"/>) the rules wait until that redraw has ended, the
    /// character drawn again, on the one wait's 10 s deadline, through a Stop meanwhile, or until the window closes (<see cref="ReleaseSave"/>);
    /// the task gives true when the wait gave up. Without, it has ended already.
    /// </summary>
    internal Task<bool> SaveWaits(bool redrawn)
    {
        factsStale = true;
        using var entry = Enter("Job.SaveWait");
        // One save runs at a time: an earlier one never told goes on now.
        saveDone?.TrySetResult(false);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        saveDone = done;
        // Released since its stop (the window closed while its removal ran, F1): no wait is set up, which nothing would step.
        var waits = SaveWaitsFor(redrawn, saveReleased);
        saveReleased = false;
        try { Run(new PlaybackEvent(PlaybackEventKind.SaveWait, Flag: waits)); }
        catch
        {
            // A call threw into the save, which fails with it: nothing is told.
            if (ReferenceEquals(saveDone, done))
                saveDone = null;
            throw;
        }
        return done.Task;
    }

    /// <summary>
    /// Whether a save in another workspace waits for its stop's redraw (<see cref="SaveFooter.WaitsForBody"/>): the animation service counts as running an edit then, for this
    /// workspace's builds (the facts' Building, Preview's block), so they queue behind that save as behind its edit (Review Focus 4).
    /// </summary>
    public Func<bool>? OtherSaveWaits { get; set; }

    /// <summary>
    /// Whether a save's job waits for its stop's redraw to end: only when that stop redrew the character, and not once the save was released
    /// since its stop (<paramref name="released"/>: the window closed while the save still awaited the removal, so Poll would never step the
    /// wait; the save then goes on as a save running at a close does, F1).
    /// </summary>
    internal static bool SaveWaitsFor(bool redrawn, bool released) => redrawn && !released;

    /// <summary>
    /// The window closes, or the save's Cancel: a save waiting for its stop's redraw starts now (the rules' SaveReleased), as Poll no longer
    /// steps; one still awaiting its removal sets no wait up (<see cref="SaveWaitsFor"/>).
    /// </summary>
    internal void ReleaseSave()
    {
        saveReleased = true;
        factsStale = true;
        using var entry = Enter("ReleaseSave");
        Run(new PlaybackEvent(PlaybackEventKind.SaveReleased));
    }

    /// <summary>
    /// The window closes, or its workspace goes (TimelineWorkspace.Close): no preview was built since it opened, so Preview reads plain when it
    /// opens again (<see cref="BuiltOnce"/>, phase 4 Task 5 (e)). A save's Cancel keeps it.
    /// </summary>
    internal void WindowClosed() => content.WindowClosed();

    /// <summary>An outside play ended Live on every actor: Live doesn't come back here by itself over a build (the rules' ReliveForgotten, R-F2).</summary>
    internal void ForgetRelive()
    {
        factsStale = true;
        using var entry = Enter("ForgetRelive");
        Run(new PlaybackEvent(PlaybackEventKind.ReliveForgotten));
    }

    /// <summary>The removal of the temporary mod still running, which the caller waits for instead from now on.</summary>
    public Task TakeStopping()
    {
        var stop = previewStop ?? Task.CompletedTask;
        previewStop = null;
        return stop;
    }

    /// <summary>Plays a game animation on the actor at <paramref name="index"/>, plain: the loader's, Reload's, a save state's. Throws what the playback throws.</summary>
    internal bool PlayGameClip(ushort timeline, ushort index, bool face = false)
    {
        factsStale = true;
        using var entry = Enter("PlayGameClip");
        lastPlayed = false;
        Run(new PlaybackEvent(PlaybackEventKind.GameClip, Timeline: timeline, Actor: index, Face: face));
        return lastPlayed;
    }

    /// <summary>Redraws the actor at <paramref name="index"/> for Reload; the text when it wasn't redrawn in time.</summary>
    internal Task<string?> Redraw(ushort index)
    {
        factsStale = true;
        using var entry = Enter("Redraw");
        // The rules order the redraw (ReloadRedraw); its task comes back through the hands.
        try
        {
            Run(new PlaybackEvent(PlaybackEventKind.ReloadRedraw, Actor: index));
            return lastRedraw!;
        }
        finally { lastRedraw = null; }
    }

    /// <summary>
    /// For a read or a save: a function to await on its own task. Once the temporary mod's removal running now has ended, it removes the
    /// mod again. With <paramref name="take"/> the removal is taken, as <see cref="TakeStopping"/> does (a save); without, it is left in
    /// place, as <see cref="Stopping"/> reads it (a read).
    /// </summary>
    internal Func<Task> ModGone(bool take)
    {
        var ending = take ? TakeStopping() : previewStop ?? Task.CompletedTask;
        return After(ending, () => port.StopMod());
    }

    /// <summary>Stops the playback for a save, from the save's own framework-thread callback. Throws what the playback throws.</summary>
    internal void StopClip()
    {
        factsStale = true;
        using var entry = Enter("StopClip");
        Run(new PlaybackEvent(PlaybackEventKind.SaveStop));
    }

    /// <summary>What <see cref="ModGone"/> returns: awaits <paramref name="ending"/>, then calls <paramref name="remove"/>, not before the function is called nor before <paramref name="ending"/> has ended.</summary>
    internal static Func<Task> After(Task ending, Func<Task> remove) => async () =>
    {
        // A join of removals that failed more than once (Live's looks, then the mod again) throws every failure, not only the first an await
        // rethrows: a save shows them all (FaultText).
        try { await ending; }
        catch (Exception) when (ending.Exception is { InnerExceptions.Count: > 1 } all) { throw all; }
        await remove();
    };

    /// <summary>
    /// The text of what a save's task failed with: every distinct message of <paramref name="error"/>'s faults, a join's too, in order; for one
    /// fault its message, as <see cref="TimelineSession.ErrorText"/> gives it.
    /// </summary>
    internal static string FaultText(Exception? error)
    {
        IReadOnlyList<Exception> faults = error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : error != null ? [error] : [];
        var texts = faults.Select(fault => fault.Message).Where(message => message.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return texts.Count > 0 ? string.Join(" ", texts) : "Something went wrong.";
    }

    /// <summary>A gizmo drag runs: Live builds every few frames, which the status doesn't flash for.</summary>
    public bool Dragging { get; set; }

    /// <summary>Outside the preview, the playhead moves with this clip while your character plays it.</summary>
    public bool Follow { get; set; } = true;

    /// <summary>Whether copied expressions and lip sync go into the saved mod (the settings' Expressions to), so the preview plays them as a save would.</summary>
    public Func<bool>? ExpressionsIntoMod { get; set; }

    /// <summary>Where the next save goes (the footer's Save to): with <see cref="ExpressionsIntoMod"/>, which mod's pack the preview plays copied faces from.</summary>
    public Func<AnimationDestination>? SaveDestination { get; set; }

    /// <summary>
    /// The game plays another file for the open clip now (a mod switched on or off, set by the workspace every frame): Live on
    /// the clip's own file and a clip the loader plays would follow a binding the game no longer has.
    /// </summary>
    public bool FileChanged { get; set; }

    /// <summary>The play group while this clip plays in it with another actor's; null when it plays alone or not at all.</summary>
    private TimelinePlayGroup? Grouped => session.Group is { Grouped: true } group && memberFingerprint != null ? group : null;

    /// <summary>This clip plays in the play group with another actor's: the group plays, pauses and replays them together.</summary>
    internal bool InGroup => Grouped != null;

    /// <summary>The play bar's Speed in percent, the same for every actor; 100 without a game.</summary>
    public float SpeedPercent
    {
        get => session.Group?.SpeedPercent ?? 100;
        set
        {
            if (session.Group is { } group)
                group.SpeedPercent = value;
        }
    }

    /// <summary>
    /// Every frame: what plays through the Timeline here plays at the play bar's Speed, also after a new Preview, Live, a play
    /// again or a reload. A clip your character plays by itself keeps its own speed.
    /// </summary>
    private void KeepSpeed()
    {
        var speed = SpeedPercent / 100f;
        if (memberFingerprint != null && session.Playback.Active && Math.Abs(session.Playback.Speed - speed) > .001f)
            PlaybackCall(() => port.SetSpeed(speed));
    }

    string IPlayGroupMember.ActorName => session.ActorName();

    // A face playing over the body's build plays in the group on the body's time (user report 2026-11-30: on the face's own time the actors
    // went out of step): the body's length, time and end are this member's, and the group's seeks move the body with the face.
    private PreviewContent.PreviewUnderlay? UnderBody =>
        UnderlayRules.MemberIsBody(state.Face, memberFingerprint != null, content.Underlay != null) ? content.Underlay : null;

    float? IPlayGroupMember.PlayedSeconds => UnderBody?.Seconds ?? memberLength;

    float? IPlayGroupMember.TimeSeconds => (UnderBody?.Fingerprint ?? memberFingerprint) is { } fingerprint
        ? Safely(() => session.Playback.CurrentTime(fingerprint, newest: true)) : null;

    bool? IPlayGroupMember.AtEnd => (UnderBody?.Fingerprint ?? memberFingerprint) is { } fingerprint
        ? Safely(() => session.Playback.AtEnd(fingerprint, newest: true)) : null;

    // The body under the face onto the group's frame, after the rules moved the face; a body not playing just now (a redraw) is left alone.
    private void BodyFollows(float seconds)
    {
        if (UnderBody is not { } under)
            return;
        try { port.SeekUnder(seconds, under.Fingerprint); }
        catch (InvalidOperationException) { }
    }

    bool IPlayGroupMember.Paused => session.Playback.Paused;

    bool IPlayGroupMember.OverBody => UnderBody != null;

    GroupStart IPlayGroupMember.TakeStarted()
    {
        // The group's update, on the framework thread after every workspace's: no decision, only the state's started mark goes.
        // Gathered again as for every entry: facts cached before a Clear hold the stand-ins it forgot.
        factsStale = true;
        using var entry = Enter("Group.TakeStarted");
        var started = state.Taken;
        Run(new PlaybackEvent(PlaybackEventKind.TookStarted));
        return started;
    }

    // The play group's calls into this clip, on the binding the game plays for it (memberFingerprint): the rules decide (Start door).
    void IPlayGroupMember.Seek(float seconds)
    {
        factsStale = true;
        using var entry = Enter("Group.Seek");
        Run(new PlaybackEvent(PlaybackEventKind.GroupSeek, Seconds: seconds));
        BodyFollows(seconds);
    }

    void IPlayGroupMember.Hold(float seconds)
    {
        factsStale = true;
        using var entry = Enter("Group.Hold");
        Run(new PlaybackEvent(PlaybackEventKind.GroupHold, Seconds: seconds));
        BodyFollows(seconds);
    }

    void IPlayGroupMember.PlayAgain()
    {
        factsStale = true;
        using var entry = Enter("Group.PlayAgain");
        Run(new PlaybackEvent(PlaybackEventKind.GroupPlayAgain));
        BodyFollows(0);
    }

    // The body under the face looped by itself and plays on: only the face, which the game dropped at its end, plays again.
    void IPlayGroupMember.PlayOver()
    {
        factsStale = true;
        using var entry = Enter("Group.PlayAgain");
        Run(new PlaybackEvent(PlaybackEventKind.GroupPlayAgain));
    }

    void IPlayGroupMember.Pause()
    {
        factsStale = true;
        using var entry = Enter("Group.Pause");
        Run(new PlaybackEvent(PlaybackEventKind.GroupPause));
    }

    void IPlayGroupMember.Resume()
    {
        factsStale = true;
        using var entry = Enter("Group.Resume");
        Run(new PlaybackEvent(PlaybackEventKind.GroupResume));
    }


    private T? Safely<T>(Func<T?> read) where T : struct
    {
        try { return read(); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Plays nothing through the Timeline now (no editable clip, or stopped): out of the play group.</summary>
    public void ClearMember()
    {
        memberFingerprint = null;
        memberLength = null;
        loaderFingerprint = null;
    }

    /// <summary>
    /// The binding of a clip the loader plays (a session with no preview or Live), once its control was seen. It stays a
    /// member while that playback runs the same timeline, also on a frame its control isn't there (right after a play), so
    /// it doesn't leave and join again, which would restart every member.
    /// </summary>
    private string? LoaderFingerprint(AnimationTimelineSource loaded)
    {
        var fingerprint = loaded.Clip.BindingFingerprint;
        // The game plays another file now: the clip isn't there to hold on the shared frame.
        if (fingerprint.Length == 0 || FileChanged)
            return null;
        if (loaderFingerprint == fingerprint && loaderTimeline == session.Playback.Timeline)
            return fingerprint;
        if (session.Playback.CurrentTime(fingerprint) == null)
            return null;
        loaderFingerprint = fingerprint;
        loaderTimeline = session.Playback.Timeline;
        return fingerprint;
    }

    /// <summary>
    /// The binding the game plays for <paramref name="own"/>: Live on the clip's own file also takes the file from before a save (and
    /// the one the clip was read from), which the game plays until it loads the clip again, so the playhead and the play group read
    /// and set that one. Read through it, the clip's time was always null and the play group held every actor on one frame.
    /// </summary>
    private string Played(string own, AnimationTimelineSource loaded)
    {
        if (!state.LiveStarted || state.LivePreview != null || session.Playback.CurrentTime(own) != null)
            return own;
        var motion = session.Fresh(loaded).MotionTarget;
        foreach (var other in new[] { motion.FileFingerprint, motion.BaseFingerprint })
            if (!string.IsNullOrEmpty(other) && other != own && session.Playback.CurrentTime(other) != null)
                return other;
        return own;
    }

    /// <summary>
    /// What this workspace plays through the Timeline, for the play group: a Preview or Live, or a clip the loader played
    /// (it has a session); a Preview's built length, Live's cut or stretched one, else the clip's.
    /// </summary>
    private void UpdateMember(TimelineEditor current, AnimationTimelineSource loaded)
    {
        memberFingerprint = null;
        memberLength = null;
        try
        {
            if (!session.Playback.Active)
            {
                loaderFingerprint = null;
                return;
            }
            var fingerprint = state.Print is { } own ? Played(own, loaded) : LoaderFingerprint(loaded);
            if (fingerprint == null)
                return;
            var frames = state.LiveStarted && PreviewContent.LiveLength(current.Document) is > 0 and var live ? live : content.BuiltPlayedFrames ?? current.Document.Length;
            memberFingerprint = fingerprint;
            memberLength = Math.Max(1, frames) / (float)TimelineDocument.Fps;
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Why Preview can't start now (the rules' PreviewBlock), from what the services say now, with no facts gathered; null when it can. The
    /// window asks every frame.
    /// </summary>
    internal string? PreviewBlocked() => PreviewRefused().Text;

    /// <summary><see cref="PreviewBlocked"/> with the block's reason: the Preview switch reads both (TimelineWindowViews.PreviewSwitch).</summary>
    internal (PreviewRefusal Reason, string? Text) PreviewRefused()
    {
        var available = PlaybackAvailable(out var reason);
        // Each is read only when the ones before it don't block, as the old chain read them: the save's read walks every workspace.
        // Past this clip's end only while the play group is paused (ruling 2026-11-26), as the rules' block reads the group's playing.
        var pastEnd = available && session.Editor?.PastEnd == true && Grouped?.Playing != true;
        var saving = available && !pastEnd && session.Busy;
        var free = available && !pastEnd && !saving && !state.Job && !state.Waiting;
        var edit = free && EditRunning;
        return PlaybackRules.PreviewBlock(state, available, reason, pastEnd, saving, edit, free && !edit && session.Preview.Busy,
            saving ? session.Hold : ClipHold.Save);
    }

    /// <summary> Every frame: the playhead and the pose together, Live's layers, and the looks and sounds shown. </summary>
    public void Update(TimelineEditor current, AnimationTimelineSource loaded)
    {
        factsStale = true;
        // Live comes back over a new build once its job ended (the rules' Relive, which leads into Live on).
        using (Enter("Update.Relive"))
            RunLive(current, loaded, new PlaybackEvent(PlaybackEventKind.Relive));
        using (Enter("Update.Mirror"))
        {
            UpdateMember(current, loaded);
            factsStale = true;
            KeepSpeed();
        }
        using (Enter("Update.Sync"))
            SyncPlayback(current, loaded);
        var readFailed = decode.Poll();
        factsStale = true;
        using (Enter("Update.Live"))
            UpdateLive(current, loaded, readFailed);
        // The looks decide on tasks that worker threads end while Live updates.
        factsStale = true;
        using (Enter("Update.Looks"))
            SyncLooks(current);
    }

    /// <summary>
    /// The status line's notes for the preview and Live: work running, else an error, else why playback is unavailable;
    /// then bones Live can't show and the shared collection. What the preview still needs shows on its button (<see cref="PreviewWanted"/>).
    /// </summary>
    internal IEnumerable<StatusNote> Notes(TimelineEditor current)
    {
        var notes = new List<StatusNote>();
        var available = PlaybackAvailable(out var reason);
        var shown = state.Print != null;

        // One of these at a time, as on the preview bar before: an error waits for the work, a status for the error.
        if (state.Job)
            notes.Add(new StatusNote("preview-work", StatusKind.Working, session.Animations!.Status));
        else if (state.LiveWanted && (decode.Reading || session.MotionDisplay?.Building == true && !Dragging || state.DrawWaitUntil != null))
            notes.Add(new StatusNote("live-work", StatusKind.Working,
                decode.Reading ? decode.Status : state.DrawWaitUntil != null ? "Waiting for the character" : "Applying bone layers"));
        else if (FirstText(state.LiveError, state.LiveWanted ? session.MotionDisplay?.Error : null, state.PreviewError, session.Preview.Error, session.Playback.Error) is { } error)
            notes.Add(new StatusNote("preview-error", StatusKind.Error, error));
        // What plays now shows on the play bar and the Preview and Live buttons: only why nothing can play is a note.
        else if (!available)
            notes.Add(new StatusNote("playback", StatusKind.Notice, reason));

        // The shared frame is past this clip's end: it stands on its last frame, and its keys wait.
        if (current.PastEnd)
            notes.Add(new StatusNote("past-end", StatusKind.Notice, PastEnd));

        // The body's build a face plays over, or that plays on after Back; none once nothing plays (a stop the rules made, such as a failed build).
        var underName = session.Playback.Active || state.Job ? content.Underlay?.Name : null;
        if (UnderlayRules.Note(underName, session.Source is { Standalone: true } || current.Document.Face != null, shown, state.Job) is { } under)
            notes.Add(new StatusNote("underlay", StatusKind.Notice, under));

        // GPose's own pause holds whatever plays on its first frame.
        if (session.Playback.MotionPaused())
            notes.Add(new StatusNote("motion-paused", StatusKind.Warning, MotionPaused, "Resume motion", session.Playback.ResumeMotion));

        // GPose's Face Camera turns the head after the animation, over the layers' head and neck turns.
        if (session.Playback.FaceCameraTurnsHead())
            notes.Add(new StatusNote("face-camera", StatusKind.Warning, FaceCameraTurnsHead));

        if (state.LiveWanted)
        {
            if (session.MotionDisplay?.Unshown is > 0 and var unshown)
                notes.Add(new StatusNote("live-unshown", StatusKind.Warning, TimelineWindowViews.LiveUnshown(unshown)));
            return notes;
        }
        if ((shown || session.Preview.Active) && session.Preview.CollectionShared)
            notes.Add(new StatusNote("collection-shared", StatusKind.Warning, "⚠ Others using this collection see the preview too."));
        return notes;
    }

    /// <summary>
    /// Why Preview should be pressed to show the document as it is, for its outline and tooltip; null when nothing waits.
    /// Live without a preview shows the bone layers itself. <paramref name="repair"/> is the standard skeleton a preview
    /// repairs the clip onto.
    /// </summary>
    internal string? PreviewWanted(TimelineEditor current, AnimationTimelineSource loaded, SkeletonStandard? repair) =>
        state.LiveWanted && state.LivePreview == null && !RaceLoads.NeedsPreview(loaded) ? null
            : content.PreviewNeeded(current, loaded, repair, shown: state.Print != null, live: state.LiveWanted);

    /// <summary>Why Live can't come on now; null while it is on or can come on.</summary>
    public string? LiveBlockedNow(TimelineEditor current, AnimationTimelineSource loaded) =>
        state.LiveWanted ? null : LiveBlocked(current, session.Fresh(loaded), PlaybackAvailable(out var reason), reason);

    /// <summary>Turns Live on, or off again, as a click on the toggle does; nothing while it can't come on.</summary>
    public void ToggleLive(TimelineEditor current, AnimationTimelineSource loaded)
    {
        factsStale = true;
        using var entry = Enter("ToggleLive");
        // The rules decide (LiveToggled): refused, a face opened on its own built first (the old StartPreview, by order), Live on, or off.
        RunLive(current, loaded, new PlaybackEvent(PlaybackEventKind.LiveToggled));
    }

    private static string? FirstText(params string?[] texts)
    {
        foreach (var text in texts)
            if (!string.IsNullOrEmpty(text))
                return text;
        return null;
    }

    public bool PlaybackAvailable(out string reason)
    {
        try { return session.Playback.Available(out reason); }
        catch (InvalidOperationException e)
        {
            reason = e.Message;
            return false;
        }
    }

    /// <summary>Whether the GPose character at <paramref name="index"/> is drawn with its skeleton; false while it can't be read.</summary>
    internal bool ActorDrawn(ushort index)
    {
        try { return session.Playback.Drawn(index); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Whether the GPose character at <paramref name="index"/> shows (drawn and visible); false while it can't be read.</summary>
    internal bool ActorShown(ushort index)
    {
        try { return session.Playback.Shown(index); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary> A playback call that reports failure in the bar rather than throwing into the draw (the mirror's; the rules' go through their orders). </summary>
    private void PlaybackCall(Func<bool> call)
    {
        try
        {
            if (call())
                state = PlaybackRules.Guarded(state, Answer.Ok, null);
        }
        catch (InvalidOperationException e)
        {
            state = PlaybackRules.Guarded(state, Answer.Threw, e.Message);
        }
    }

    /// <summary>Opens an entry of the trace: a decision point, with the facts it saw. Framework thread.</summary>
    private PlaybackTrace.Scope Enter(string name) => port.Trace.Enter(name, factsRead ??= Facts);

    /// <summary>
    /// The playback state for the trace, after each entry and at its start: this class's own state only, with stand-ins for the
    /// bindings and only whether a wait, a deadline or an error is set. Calls no service and can't throw.
    /// </summary>
    private TraceState State() =>
        // Set but empty (Live on a clip whose binding is unknown) is "-", not left out: the rules read it as set.
        state.Shown(port.Trace.Stand);

    /// <summary>A binding of the open clip as a stand-in in the facts: <c>-</c> when empty, as the state and the calls write it; null for none.</summary>
    private string? Bound(string? fingerprint) => fingerprint is { } print ? port.Trace.Stand(print) : null;

    /// <summary>
    /// The facts for an entry, with the trace's stand-ins for the bindings: gathered again once something they read changed or the
    /// trace forgot its stand-ins, else the last ones.
    /// </summary>
    private PlaybackFacts? Facts()
    {
        var calls = port.Calls;
        var clears = port.Trace.Clears;
        if (factsStale || calls != factsCalls || clears != factsClears)
        {
            factsStale = false;
            factsCalls = calls;
            factsClears = clears;
            var real = GatherFacts();
            facts = (real, real?.Stood(Bound));
        }
        return facts.Stood;
    }

    // The skeleton's reason as the last gathering read it from the open clip's match; null when matched without one or no clip is open.
    // And why playback is unavailable, as it read it with the facts' Available; null while available.
    private string? factsSkeleton;
    private string? factsUnavailable;

    // The animation service runs an edit, or another workspace's save waits for its stop's redraw before its edit (cell 14, Review Focus 4).
    private bool EditRunning => session.Animations?.Busy == true || OtherSaveWaits?.Invoke() == true;

    // The shown preview's own files and document (a face's preview with its face): with the state and the mod, whether a built preview plays.
    private bool PreviewBuilt => content.HasBuilt(state.Face);

    /// <summary>What playback sees now, read only; null when the services can't be read (off the framework thread, disposed).</summary>
    private PlaybackFacts? GatherFacts()
    {
        factsGathered++;
        factsSkeleton = null;
        try
        {
            var playback = session.Playback;
            var available = playback.Available(out var why);
            // Why playback is unavailable, from the same read as whether it is: the extras hand it to Live's refusal.
            factsUnavailable = available ? null : why;
            var actor = playback.ActorIndex();
            var fingerprint = memberFingerprint ?? state.Print;
            ClipFacts? clip = null;
            if (session.Editor is { } editor && session.Source is { Document: not null } source)
            {
                var fresh = session.Fresh(source);
                var match = fresh.Clip.Resolution is { State: SkeletonResolutionState.Matched, Selected: not null } ? ClipMatch.Matched
                    : fresh.Clip.Resolution is { State: SkeletonResolutionState.Searching } ? ClipMatch.Searching
                    : ClipMatch.Other;
                // Why the skeleton isn't matched, from the same match: the extras hand it to Live's refusal.
                factsSkeleton = fresh.Clip.Resolution?.Reason;
                var key = ReadKey.None;
                if (decode.DecodedKey is { } decoded)
                {
                    var now = MotionDecode.KeyOf(fresh);
                    key = decoded == now ? ReadKey.Same
                        : MotionDecode.ClipPart(decoded) == MotionDecode.ClipPart(now) ? ReadKey.MotionOnly
                        : ReadKey.Other;
                }
                // The bindings UpdateLive, StartDisplay, Played and LoaderFingerprint play or accept.
                var motionTarget = fresh.MotionTarget;
                // What holds a busy clip, read only while it is busy (a hold may walk every workspace).
                var busy = session.Busy;
                clip = new ClipFacts(match, key, decode.Reading, decode.Decoded != null, decode.Error != null,
                    decode.Decoded is { } motion && !ReferenceEquals(motion, content.LiveDecoded), busy, editor.Document.Face != null,
                    motionTarget.Standalone, FileChanged, editor.PastEnd, editor.Playhead, lastSeekFrame, editor.Gesture == TimelineGesture.Scrub,
                    fresh.Clip.Timeline, motionTarget.Clip.BindingFingerprint, source.Clip.BindingFingerprint,
                    motionTarget.FileFingerprint, motionTarget.BaseFingerprint, playheadFollowed, busy ? session.Hold : ClipHold.Save);
            }
            return new PlaybackFacts(available, actor, actor is { } drawn && playback.Drawn(drawn), actor is { } shown && playback.Shown(shown),
                (state.Actor ?? actor) is { } target && playback.Drawn(target), playback.Active, playback.Paused, playback.Timeline,
                fingerprint != null && playback.CurrentTime(fingerprint) != null, fingerprint != null ? playback.AtEnd(fingerprint) : null,
                session.Preview.Active, session.Preview.Busy, session.MotionDisplay?.Active == true, session.MotionDisplay?.Error.Length > 0,
                EditRunning, previewStop is { IsCompleted: false }, lookSync is { IsCompleted: false },
                lookSyncing is { Live: true }, session.LinksBuilding || session.HitsWait(), Grouped != null, previewRedrawn.Owed, PreviewBuilt,
                // Plain reads of the session (Current() would end one whose GPose or actor is gone): the service owes a replay only for
                // a timeline the redraw took from a play it owns, not the Timeline's; a held time that isn't a number reads as none.
                playback.ReleasedTimeline is > 0, playback.HeldTime is { } held && float.IsFinite(held) ? held : null, clip,
                // The target's own actor shows, read only where it isn't the GPose actor (the facts' Shown is the target's otherwise).
                state.Actor is { } own && actor is { } posed && own != posed && playback.Shown(own),
                // A newer set of layers building, which may clear the display's error (cell 23).
                session.MotionDisplay?.Building == true);
        }
        catch (InvalidOperationException e)
        {
            // Unreadable (off the framework thread): the message, as PlaybackAvailable gives it for a playback that throws.
            factsUnavailable = e.Message;
            return null;
        }
    }

    /// <summary>
    /// Builds the edited clip in the service, writes it with the imports it uses into a temporary
    /// mod on the GPose actor's collection, then plays the clip's timeline on that actor.
    /// </summary>
    internal void StartPreview(TimelineEditor current, AnimationTimelineSource loaded, SkeletonStandard? repair, bool live = false)
    {
        factsStale = true;
        using var entry = Enter("StartPreview");
        // The rules decide (PreviewPressed): a link track still building, the preview waits for it, so it shows what Live will; else the
        // content half (Prepare), then Live's end, the files, the epoch and the build (Build). With live (a face opened on its own) Live
        // starts over it once it plays.
        // Still stale here, the entry wasn't this call's (Poll's waiting preview starts inside Poll's): Live's end gathers the facts again
        // after the content half. This call's own entry read them, and Live's end reads those, as the old code did either way.
        RunPressed(current, loaded, repair, new PlaybackEvent(PlaybackEventKind.PreviewPressed, Flag: live), regather: factsStale);
    }

    /// <summary>
    /// <see cref="Run"/> for a preview's press, with the editor, the clip and the repair its orders build with, and whether the facts are
    /// gathered again once the content half is ready (<paramref name="regather"/>).
    /// </summary>
    private void RunPressed(TimelineEditor current, AnimationTimelineSource loaded, SkeletonStandard? repair, PlaybackEvent happened, bool regather)
    {
        var outer = running;
        running = running with { Editor = current, Loaded = loaded, Fresh = null, Repair = repair, Prepared = null, Regather = regather };
        try { Run(happened); }
        finally { running = outer; }
    }

    /// <summary>
    /// Starts the build on <paramref name="generation"/> (the rules' Build), after Live's end, the files held, the looks forgotten and the
    /// frame last sought: what the run's Prepare kept, with what is taken now, on the framework thread, as the old code took it there (the
    /// skeleton choice, the link tracks, where copied faces go). The build writes the clip with the imports it uses into a temporary mod on
    /// the GPose actor's collection, then plays the clip's timeline on that actor (Job.BuildPlay). False, keeping nothing, when its job can't
    /// start: the service runs another, read here on the framework thread before the call, as the service's own MakeInstantStartup reads it,
    /// or one a worker thread launched since (PreviewTimeline hands back Launch's null then; phase 4 Task 17 (8)).
    /// </summary>
    private bool Build(int generation)
    {
        // This build's own result, new for every build (also one whose job never starts, the service busy, or whose start throws before it):
        // its failure is the build's note, never an earlier build's.
        buildJob = new PreviewJobResult();
        var service = session.Animations!;
        if (service.Busy)
            return false;
        var (index, document, target, rest, shown, added, lookFiles, looks, placed, manipulations, lipSounds, types, _) = running.Prepared!;
        var current = running.Editor!;
        var repair = running.Repair;
        var clip = target.Clip;
        // The preview shows the document from now; the link tracks and where copied faces go are taken there, on the framework thread.
        var (links, (facesIntoMod, saveTo)) = content.StartBuild(document, target, repair, rest);
        // A face over the body's build shows the body's files with its own, so the body comes back edited after the redraw.
        var under = content.FaceOverUnderlay(target, shown) ? content.Underlay : null;
        Func<string, byte[]?> game = path => session.Data.GetFile(path)?.Data;
        var before = service.Job;
        var job = service.PreviewTimeline(target, shown, async (built, token) =>
        {
            // A clip moving bones the actor lacks (an edit made for a bigger skeleton) is never handed to the game.
            if (!target.Standalone &&
                await session.Framework.RunOnFrameworkThread(() => service.PlayProblem(index, clip.Partial, built.Bytes, built.BindingFingerprint)) is { } problem)
                throw new InvalidOperationException(problem);
            // Props from other mods play from their private copy, its files (textures of several MB) read here off the
            // framework thread; a file gone fails the preview with the copy's text. The preview's mod has no alias to
            // follow, so each alias holds its target's bytes.
            var props = await Task.Run(() => TimelineWindowViews.PropAdded(shown, game), token);
            if (props.Error != null)
                throw new InvalidDataException(props.Error);
            // Bending props show from their game prop slot's files and IMC edit, built for the clip's race as a save builds them
            // (a framework tick per Havok step), in this temporary mod only.
            var gear = await service.PreviewGearPropFilesAsync(target, shown, built, session.Preview.SessionFolder, token);
            var shownManipulations = gear.Imc.IsEmpty ? manipulations : gear.Manipulations(placed);
            // An expression's face and a carried face's carrier go with the built file.
            var baseFiles = added.SetItems(PropCopies.Flatten(new PropCopy(props.Files, props.Aliases, []))).SetItems(gear.Flat)
                .SetItem(built.GamePath, built.Bytes).SetItems(built.Also);
            (baseFiles, shownManipulations) = PreviewContent.OverUnderlay(under, baseFiles, shownManipulations);
            // The sites are StartPreview's, where the build started before the rules decided it.
            await port.ShowMod(index, baseFiles.SetItems(lookFiles), shownManipulations, token, PlaybackSites.StartPreview);
            // The character keeps the clip's loaded file until it is drawn again, as after an in-place edit; a stop redraws it once more to
            // put its own file back. The redraw is owed before the epoch is read (F5), so a stop after the read always finds it; stopped or
            // replaced while it was being built, the job takes its mark back and the mod comes down again, with no redraw, as before.
            if (!await previewRedrawn.BuildGoesOn(() => generation == workerGeneration, () => port.StopMod(PlaybackSites.StartPreview)))
                return "Preview ended.";
            var redraw = await port.Redraw(index, token, PlaybackSites.StartPreview);
            // The rules decide right after the redraw (BuildPlay): the character shown, it plays; else it plays once it shows (Poll), or the
            // preview ends 10 s on without it. This job is told then (BuildDone), and only then ends, so another actor's build still queues
            // behind it (Review Focus 4).
            var done = new TaskCompletionSource<(bool Played, string? Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
            await session.Framework.RunOnFrameworkThread(() =>
            {
                factsStale = true;
                using var job = Enter("Job.BuildPlay");
                // A face opened on its own has no expression of its own: the carrier plays it.
                var timeline = PreviewContent.Carried(target) ? FaceCarrier.TimelineId(session.Data) ?? 0 : clip.Timeline;
                // The files, the looks and the props it shows go in from here once it plays, now or later.
                buildDone = done;
                buildShown = new PreviewContent.BuildShown(baseFiles, shownManipulations, looks, target, document, types, built.Written);
                try
                {
                    Run(new PlaybackEvent(PlaybackEventKind.BuildPlay, Epoch: generation, Timeline: timeline, Print: built.BindingFingerprint, Actor: index,
                        Face: target.Standalone || shown.Face != null, Loop: clip.IsLoop));
                }
                catch
                {
                    // A throw the rules don't answer (the play's own is answered, and ends the preview) goes into this job, which fails with
                    // it: nothing is told.
                    if (ReferenceEquals(buildDone, done))
                        (buildDone, buildShown) = (null, null);
                    throw;
                }
            });
            // Not played, the preview ended on the text the rules told (the playback's error is gone by now: its Stop cleared it).
            var (played, ended) = await done.Task.WaitAsync(token);
            return BuildStatus(played, redraw, ended);
        }, current.MotionFrames, target.Standalone ? null : repair, links, session.CatalogKey is { } faces ? (faces.RaceCode, faces.Face) : null,
            lipSounds.IsEmpty ? null : lipSounds, facesIntoMod: facesIntoMod, saveTo: saveTo, result: buildJob);
        if (job == null)
            return false;
        buildJobs.Took(before, service.Job);
        return true;
    }

    /// <summary>
    /// The status a build's job ends on: playing, with the redraw's note when it has one; else its preview has ended (another epoch, ended
    /// while it waited, or its play refused: ruling 2026-11-27), and the status is the text it ended on alone.
    /// </summary>
    internal static string BuildStatus(bool played, string? redraw, string? error) =>
        played ? redraw == null ? "Preview playing." : "Preview playing. " + redraw : error ?? "";

    /// <summary>The build's job told by the rules' BuildDone: whether it played, and the text its preview ended on (the order's).</summary>
    internal static void TellBuild(TaskCompletionSource<(bool Played, string? Text)>? told, in PlaybackOrder order) =>
        told?.TrySetResult((order.Flag, order.Text));

    /// <summary>Where copied faces go now: Expressions to, and the next save's destination.</summary>
    private (bool IntoMod, AnimationDestination SaveTo) FacesChoice() =>
        (ExpressionsIntoMod?.Invoke() ?? true, SaveDestination?.Invoke() ?? AnimationDestination.NewMod);

    /// <summary>
    /// Reload's wait before its play (not a preview: no rules' state waits for it): until the redrawn character at
    /// <paramref name="index"/> shows, at most <see cref="ShowWait"/>, the rules' own limit (a character hidden in GPose never does). It
    /// shows a few frames after Penumbra's redraw event, and a clip started before that plays without its sounds.
    /// </summary>
    internal async Task WaitUntilShown(ushort index, CancellationToken token)
    {
        var until = DateTime.UtcNow + ShowWait;
        while (DateTime.UtcNow < until && !await session.Framework.RunOnFrameworkThread(() => session.Playback.Shown(index)))
            await Task.Delay(ShowPoll, token);
    }

    /// <summary>
    /// Plays or pauses this clip to match <paramref name="play"/>, for the play bar over every actor: in the play group the
    /// group plays or pauses them all, once.
    /// </summary>
    public void SetPlaying(bool play)
    {
        factsStale = true;
        using var entry = Enter(play ? "SetPlaying.On" : "SetPlaying.Off");
        Run(new PlaybackEvent(PlaybackEventKind.PlayingSet, Flag: play));
    }

    /// <summary>
    /// Preview for the play bar over every actor: starts building now, or once the edit running ends, such as another actor's
    /// build, since the animation service builds one at a time. Says why when it can't. Pressed again while a preview waits, it
    /// replaces that wait as a whole (ruling B).
    /// </summary>
    internal void QueuePreview(TimelineEditor current, AnimationTimelineSource loaded, SkeletonStandard? repair)
    {
        factsStale = true;
        using var entry = Enter("QueuePreview");
        // The rules decide (PreviewQueued): pressed now, a wait, nothing, or why not.
        RunPressed(current, loaded, repair, new PlaybackEvent(PlaybackEventKind.PreviewQueued), regather: true);
    }

    public void TogglePlay()
    {
        factsStale = true;
        using var entry = Enter("TogglePlay");
        Run(new PlaybackEvent(PlaybackEventKind.PlayToggled));
    }

    /// <summary>
    /// A playhead moved by a key pauses a playing preview: while it plays the playhead follows the clip,
    /// which would undo the step the next frame (with GPose's motion paused, the clip's time stands still).
    /// Paused, the pose follows the playhead instead.
    /// </summary>
    public void PauseForStep()
    {
        factsStale = true;
        using var entry = Enter("PauseForStep");
        Run(new PlaybackEvent(PlaybackEventKind.StepPause));
    }

    /// <summary>
    /// The shown preview back to frame 0, the playhead with it: playing (or with <paramref name="play"/>) it plays again from
    /// there; paused it stays paused there.
    /// </summary>
    internal void Replay(TimelineEditor current, bool play = false)
    {
        factsStale = true;
        using var entry = Enter(play ? "Replay.Play" : "Replay");
        RunOn(current, new PlaybackEvent(PlaybackEventKind.BackToStart, Flag: play));
    }

    /// <summary>
    /// Ends the preview: the character is put back now, the temporary mod is removed on a task.
    /// Runs when the window closes, the clip changes, before a save and from Stop. With <paramref name="keepPlaying"/>
    /// (the loader about to play another animation) the character keeps what it plays until that one starts: putting it
    /// back first would flash the animation it had before GPose, startup and all.
    /// </summary>
    public void Stop(bool keepPlaying = false)
    {
        // A save's own stop comes before its wait: a release before it was for another one.
        saveReleased = false;
        content.DropUnderlay();
        factsStale = true;
        using var entry = Enter(keepPlaying ? "Stop.Keep" : "Stop");
        // The rules decide what comes down (the End door's Stop); the mod's removal is made here, inside the entry (RemoveMod).
        Run(new PlaybackEvent(PlaybackEventKind.Stop, Flag: keepPlaying));
    }

    /// <summary>
    /// Another play comes on this preview's playback or actor, the Physics window's walk or run: the preview and Live end first as the
    /// loader's play ends them, keeping what plays (cell 23). Returns the mod's removal and its redraw while they run, which that play waits
    /// for; null when none runs.
    /// </summary>
    internal Task? OutsidePlay()
    {
        content.DropUnderlay();
        factsStale = true;
        using (Enter("OutsidePlay"))
            Run(new PlaybackEvent(PlaybackEventKind.OutsidePlay));
        return previewStop is { IsCompleted: false } stop ? stop : null;
    }

    /// <summary>The actor despawned: the preview and Live end as <see cref="Stop"/> ends them, with no redraw of an actor that is gone.</summary>
    public void ActorGone()
    {
        content.DropUnderlay();
        factsStale = true;
        using var entry = Enter("ActorGone");
        Run(new PlaybackEvent(PlaybackEventKind.ActorGone));
    }

    /// <summary>
    /// Whether the body's build plays and can play on under a face (<see cref="HandOver"/>): a body clip's build is the target, no build or wait
    /// runs, and Live is off or runs over that build without looks of its own.
    /// </summary>
    internal bool CanHandOver => UnderlayRules.CanHandOver(state.Print != null, state.Face, content.BodyBuilt, state.Job || state.Waiting,
        state.LiveWanted, state.LivePreview != null, state.LiveLooks);

    /// <summary>Live is on over the clip's own file, not over a build.</summary>
    internal bool LiveOnOwnFile => state.LiveWanted && state.LivePreview == null;

    /// <summary>The body a face plays over, kept from the body's build; null when none.</summary>
    internal PreviewContent.PreviewUnderlay? Underlay => content.Underlay;

    /// <summary>
    /// A face opens over what plays (the rules' HandOver): the body's build, when it is the target (<see cref="CanHandOver"/>), is kept for the
    /// face's builds under the open clip's name; the body plays on, the mod comes down without a redraw, which the next Stop makes.
    /// </summary>
    internal void HandOver()
    {
        // The play group follows the body under the face: the binding the game plays the build on and its length, as this member had them.
        if (CanHandOver && session.Source is { } body && (memberFingerprint ?? state.Print) is { } bound)
            content.TakeUnderlay(AnimationPresentation.AnimationName(body.Capture, body.Startup), bound,
                memberLength ?? Math.Max(1, content.BuiltFrames ?? 1) / (float)TimelineDocument.Fps);
        factsStale = true;
        using var entry = Enter("HandOver");
        Run(new PlaybackEvent(PlaybackEventKind.HandOver));
    }

    /// <summary>The body a face played over is let go, while it plays on: another clip opened.</summary>
    internal void DropUnderlay() => content.DropUnderlay();

    /// <summary>
    /// Removes the preview's temporary mod on a task, then redraws <paramref name="redraw"/>, the character
    /// a preview redrew, so it drops the previewed files and loads its own again.
    /// </summary>
    public void StopTemporaryMod(ushort? redraw = null)
    {
        factsStale = true;
        using var entry = Enter("StopTemporaryMod");
        Run(new PlaybackEvent(PlaybackEventKind.ModOff, Actor: redraw));
    }

    private async Task StopAndRedraw(ushort index)
    {
        await port.StopMod();
        if (await port.Redraw(index, CancellationToken.None) is { } error)
            session.Log.Warning("The character was not redrawn after the preview: {Error}", error);
    }

    public void Poll()
    {
        factsStale = true;
        using var entry = Enter("Poll");
        // The rules decide (Poll), block by block: a waiting preview whose wait is over starts (StartWaiting, a run inside this one), waits on
        // while a job still holds it, or ends with the block's text; the build's job that ended goes, the mod's removal that ended is taken
        // (StopEnded), and the service ending the preview on its own when GPose ends or Penumbra restarts (the End door).
        Run(new PlaybackEvent(PlaybackEventKind.Poll));
    }

    /// <summary>
    /// Keeps the playhead and the GPose pose together: paused (or while scrubbing) the pose follows
    /// the playhead; playing, the playhead follows the clip. Without a preview, Follow reads the
    /// clip your character plays, read only.
    /// </summary>
    private void SyncPlayback(TimelineEditor current, AnimationTimelineSource loaded)
    {
        session.PlayheadFollows = false;
        // Set again below while the clip plays.
        current.PlayTime = null;
        try
        {
            // With another actor's clip playing too, the play group holds the frame: the playhead mirrors it, and a step or
            // scrub goes to the group.
            if (Grouped is { } group)
            {
                MirrorGroup(current, group);
                return;
            }
            LeaveGroup(current);
            if (session.Playback.Active && state.Print != null)
            {
                // The binding the game plays (UpdateMember): after a save, under Live, it can be the file from before it.
                var fingerprint = memberFingerprint ?? state.Print;
                if (session.Playback.Paused || current.Gesture == TimelineGesture.Scrub)
                {
                    if (current.Playhead != lastSeekFrame)
                    {
                        // The user's seek moves the held time also while a redraw has the clip away; the mirror's own, after the frame was
                        // forgotten, doesn't (phase 4 Task 9 (c), ruling 2026-11-28).
                        port.Seek(current.Playhead / (float)TimelineDocument.Fps, fingerprint,
                            user: PlaybackHold.UserSeek(current.Gesture == TimelineGesture.Scrub, lastSeekFrame));
                        lastSeekFrame = current.Playhead;
                    }
                }
                else
                {
                    // (A clip paused before a look update or a redraw started it again is paused in that play itself, cells 6 and 8: there is
                    // no late pause to step here.) The newest round: after a play again (From start, a repeat, a loop's seam) the old one keeps the most
                    // weight for about 0.17 s, still on its end, which would snap the playhead back there.
                    if (session.Playback.CurrentTime(fingerprint, newest: true) is { } seconds)
                    {
                        current.Playhead = TimelineWindowViews.Frames(seconds);
                        lastSeekFrame = current.Playhead;
                        playheadFollowed = true;
                        Glide(current, seconds * TimelineDocument.Fps, current.Document.Length);
                        session.PlayheadFollows = true;
                    }
                    RepeatAtEnd(current, fingerprint);
                }
                return;
            }
            // After a save the game plays the clip as captured until it loads the saved file, then that file.
            if (Follow && !session.Playback.Active && current.Gesture == TimelineGesture.None && loaded.Clip.BindingFingerprint.Length > 0 &&
                (session.Playback.CurrentTime(loaded.Clip.BindingFingerprint) ??
                 (loaded.FileFingerprint.Length > 0 && loaded.FileFingerprint != loaded.Clip.BindingFingerprint
                     ? session.Playback.CurrentTime(loaded.FileFingerprint) : null)) is { } live)
            {
                current.Playhead = TimelineWindowViews.Frames(live);
                lastSeekFrame = current.Playhead;
                Glide(current, live * TimelineDocument.Fps, current.Document.Length);
                session.PlayheadFollows = true;
            }
        }
        catch (InvalidOperationException e)
        {
            state = PlaybackRules.Guarded(state, Answer.Threw, e.Message);
        }
    }

    /// <summary>
    /// The playhead on the group's shared frame, capped at this clip's last frame; a playhead moved since (a step, a scrub)
    /// moves the group's frame instead. A step pauses every clip there; a scrub of a playing group lets them play on, the
    /// playhead where the mouse puts it, as a lone clip does.
    /// </summary>
    private void MirrorGroup(TimelineEditor current, TimelinePlayGroup group)
    {
        var length = current.Document.Length;
        var scrub = current.Gesture == TimelineGesture.Scrub && group.Playing;
        if (scrub)
            group.Scrubbing = true;
        // A step or scrub since: past this clip's end it moved the shared frame, inside it the playhead.
        if (lastMirror >= 0 && (current.Playhead != lastMirror || current.GroupFrame != lastGroupFrame))
            group.SetFrame((current.GroupFrame ?? current.Playhead) / (float)TimelineDocument.Fps, keepPlaying: scrub);
        var shared = TimelineWindowViews.Frames(group.SharedSeconds);
        var end = TimelineWindowViews.Frames(group.EndSeconds);
        // The ruler goes on to the longest clip's end, with a mark where each other shorter clip ends.
        current.GroupEnd = end > length ? end : null;
        var own = session.ActorName();
        current.GroupEnds = [.. group.ShorterEnds.Where(shorter => shorter.Actor != own).Select(shorter => (TimelineWindowViews.Frames(shorter.End), shorter.Actor))];
        if (scrub)
        {
            lastMirror = current.Playhead;
            lastGroupFrame = current.GroupFrame;
            lastSeekFrame = current.Playhead;
            return;
        }
        current.GroupFrame = shared > length && current.GroupEnd != null ? Math.Min(shared, end) : null;
        var frame = Math.Min(shared, length);
        current.Playhead = frame;
        lastMirror = frame;
        lastGroupFrame = current.GroupFrame;
        lastSeekFrame = frame;
        if (group.Playing)
        {
            Glide(current, group.SharedSeconds * TimelineDocument.Fps, current.GroupFrame != null ? end : length);
            session.PlayheadFollows = true;
        }
    }

    /// <summary>
    /// While the clip plays: the playhead drawn at <paramref name="frames"/> with its fraction, capped at <paramref name="end"/>,
    /// and the view moving with it.
    /// </summary>
    private static void Glide(TimelineEditor current, float frames, int end)
    {
        if (!float.IsFinite(frames))
            return;
        var time = Math.Clamp(frames, 0, Math.Max(0, end));
        current.PlayTime = time;
        current.Follow(time);
    }

    /// <summary>Out of the play group: the ruler ends with this clip again, and the playhead is its own.</summary>
    private void LeaveGroup(TimelineEditor current)
    {
        lastMirror = -1;
        lastGroupFrame = null;
        current.GroupEnd = null;
        current.GroupFrame = null;
        if (!current.GroupEnds.IsEmpty)
            current.GroupEnds = [];
    }

    /// <summary>
    /// A clip that doesn't loop plays again from the start once it ends, as GPose repeats it (the rules' SyncEnd): its end is the
    /// facts', gathered for <paramref name="fingerprint"/>, the binding the game plays.
    /// </summary>
    private void RepeatAtEnd(TimelineEditor current, string fingerprint) => RunOn(current, new PlaybackEvent(PlaybackEventKind.SyncEnd));

    /// <summary>
    /// Why Live can't start now (the rules' LiveBlock), from what the services say now, with no facts gathered; null when it can. The
    /// window asks every frame through <see cref="LiveBlockedNow"/>; a probe script calls it.
    /// </summary>
    private string? LiveBlocked(TimelineEditor current, AnimationTimelineSource loaded, bool available, string reason)
    {
        var fileChanged = FileChanged;
        var resolution = loaded.Clip.Resolution;
        // Whether a built preview plays counts only while the file changed with Live off (OnBuiltPreview was read only then); what holds a busy
        // clip only while it is busy (a hold may walk every workspace).
        var busy = session.Busy;
        return PlaybackRules.LiveBlock(state, available, loaded.MotionTarget.Standalone, busy,
            resolution is { State: SkeletonResolutionState.Matched, Selected: not null } ? ClipMatch.Matched : ClipMatch.Other, fileChanged,
            fileChanged && !state.LiveWanted && PreviewBuilt, fileChanged && !state.LiveWanted && session.Preview.Active,
            new PlaybackExtra(0, null, null, false, session.MotionDisplay == null, false, false, null, -1, reason, resolution?.Reason, loaded.FaceProblem),
            busy ? session.Hold : ClipHold.Save).Text;
    }

    /// <summary>Turns Live on (the rules' LiveOn). A test script calls it on its own; ToggleLive and Update.Relive turn Live on inside their own step.</summary>
    private void StartLive(AnimationTimelineSource loaded)
    {
        factsStale = true;
        using var entry = Enter("StartLive");
        var outer = running;
        running = running with { Loaded = loaded, Fresh = null };
        try { Run(new PlaybackEvent(PlaybackEventKind.LiveOn)); }
        finally { running = outer; }
    }

    /// <summary>
    /// Puts the clip's own motion back and ends its playback (the End door's EndLive); <paramref name="keepPlaying"/> leaves the clip
    /// playing, over a built preview that preview. A test script calls it outside any entry: the facts are read again first.
    /// </summary>
    private void StopLive(bool keepPlaying = false)
    {
        factsStale = true;
        Run(new PlaybackEvent(PlaybackEventKind.EndLive, Flag: keepPlaying));
    }

    /// <summary>
    /// Every frame: the rules decide Live's gates (Live); the display starts once the motion is decoded, then is handed the document's
    /// layers, through the hands. The read's error is read here, after the read was taken (decode.Poll), as the old code read it.
    /// </summary>
    private void UpdateLive(TimelineEditor current, AnimationTimelineSource loaded, bool readFailed)
    {
        var outer = running;
        // The clip's latest is taken here, before any order, as the old code took it at the top of the frame once Live was on with a
        // display: Live's play may make the game load the clip anew, and the display starts on the clip as it was before that.
        running = running with { Editor = current, Loaded = loaded, Fresh = state.LiveWanted && session.MotionDisplay != null ? session.Fresh(loaded) : null };
        try { Run(new PlaybackEvent(PlaybackEventKind.Live, Flag: readFailed, Text: readFailed ? decode.Error : null)); }
        finally { running = outer; }
    }

    /// <summary>
    /// <see cref="Run"/> for Live's events, with <paramref name="current"/> as the editor the display starts and the layers show with and
    /// <paramref name="loaded"/> as the clip they act on (its latest, taken once in the run where an order first needs it).
    /// </summary>
    private void RunLive(TimelineEditor current, AnimationTimelineSource loaded, PlaybackEvent happened)
    {
        var outer = running;
        // A face opened on its own is built first with no repair (the toggle's press).
        running = running with { Editor = current, Loaded = loaded, Fresh = null, Repair = null, Prepared = null, Regather = true };
        try { Run(happened); }
        finally { running = outer; }
    }

    /// <summary>
    /// The clip Live's orders act on for the run: the latest of the loaded one, taken where the first order needs it and kept for the run,
    /// as the old UpdateLive took it once a frame and StartLive once for its read. A run that set no clip (Poll's, the build's own step: Live
    /// back on after a build that won't play) acts on the clip open now, its latest taken again each time, as the run keeps nothing it set
    /// (review M3); null with no clip open.
    /// </summary>
    private AnimationTimelineSource? LiveSource() =>
        running.Loaded is { } loaded ? running.Fresh ??= session.Fresh(loaded) : session.Source is { } open ? session.Fresh(open) : null;

    /// <summary>The display's start itself, logged at <paramref name="site"/>: true, with the motion it started on kept, when it started.</summary>
    private bool DisplayStarted(TimelineEditor current, AnimationTimelineSource fresh, MotionClip decoded, ushort actor, string site)
    {
        // What the display starts on is the content's (over a built preview, the built file; else the clip's own), in the port's order.
        var shown = content.Display(current.Document, fresh, actor, state.LivePreview is { } built ? (built.Print, built.Frames) : null);
        if (!port.StartDisplay(actor, shown.Print, shown.Also, decoded, shown.Layers, shown.Excluded, shown.Cuts, shown.Length, shown.SavedDuration,
                shown.BaseDiffers, shown.PlayedOn, shown.PlayedTracks, shown.SameRace, shown.Links, shown.OwnTracks, decode.GuidesFor(shown.Cuts), site))
            return false;
        content.DisplayStarted(decoded);
        return true;
    }

    /// <summary>
    /// Every frame: while Preview or Live runs, puts the document's effect looks into the temporary mod
    /// when they changed, one update at a time; under Preview, VFX events moved too (the built timeline
    /// written again, PreviewContent.SettleLooks). A preview whose document changed otherwise is stale
    /// and needs Preview again; Live shows looks over the clip's own file.
    /// </summary>
    private void SyncLooks(TimelineEditor current)
    {
        if (lookSync != null)
        {
            if (!lookSync.IsCompleted)
                return;
            var task = lookSync;
            lookSync = null;
            // The rules decide what the update leaves (LooksEnded): on its epoch, its looks shown (ShowLooks) and Live's looks up when it was
            // Live's with looks, or its error; nothing when cancelled or overtaken.
            if (lookSyncing is { } done)
            {
                var failed = !task.IsCompletedSuccessfully && !task.IsCanceled;
                Run(new PlaybackEvent(PlaybackEventKind.LooksEnded, Flag: done.Live && done.Looks.Count > 0, Epoch: done.Generation,
                    Answer: task.IsCompletedSuccessfully ? Answer.Ok : failed ? Answer.Threw : Answer.None,
                    Text: failed ? TimelineSession.ErrorText(task.Exception) : null));
            }
            lookSyncing = null;
            content.ForgetLookCheck();
        }
        // Live over a built preview keeps the preview's files: looks and sounds go in beside them, as for the preview. Whom the looks are for
        // is the rules' (LooksFor); the preview's files and rest are the content side's.
        var (live, shows) = PlaybackRules.LooksFor(state);
        var previewing = content.Previewing(shows);
        if (!live && !previewing)
            return;
        var doc = current.Document;
        // Only looks changed: the preview shows the document once they are in (the content's check, once per document).
        if (previewing)
            content.CheckStale(doc, state.LivePreview != null);
        if (previewing && content.PreviewStale || content.LooksChecked(doc) || previewStop is { IsCompleted: false } || session.Preview.Busy ||
            state.Actor is not { } actor || content.LookMissing(doc))
            return;
        // Each update redraws the character: an edit is shown once it has settled, with the files the content settled, or their refusal.
        var (reload, refusal) = content.SettleLooks(doc, previewing, actor, Environment.TickCount64);
        if (refusal != null)
        {
            // The rules set the error (LooksSettled with the files' refusal).
            Run(new PlaybackEvent(PlaybackEventKind.LooksSettled, Text: refusal));
            return;
        }
        if (reload == null)
            return;
        // The rules order the update on the looks' epoch (LooksSettled); the shell starts it by calling ShowAndReload, inside this entry.
        var outer = running;
        running = running with { Reload = reload };
        try { Run(new PlaybackEvent(PlaybackEventKind.LooksSettled, Flag: live)); }
        finally { running = outer; }
    }

    /// <summary>
    /// Puts <paramref name="files"/> into the temporary mod (Live without looks needs none: it is taken down), then redraws
    /// the character and starts the clip again, as Preview does: the playing timeline keeps the effects and sounds it loaded
    /// when it started, through every loop. Live goes back to the clip's own motion for the redraw and starts its display
    /// again after it (UpdateLive). A stop or a new preview meanwhile (another <paramref name="generation"/>) leaves the character be, and the
    /// job takes its files down again (only while the mod still shows them) and redraws, unless the new preview holds the mod
    /// (<see cref="RedrawMark.ReloadGoesOn"/>, phase 4 Task 8).
    /// </summary>
    private async Task ShowAndReload(ushort actor, ImmutableDictionary<string, byte[]> files, string manipulations, int generation)
    {
        AnimationPreviewRevision? shown = null;
        if (files.Count == 0)
            await port.StopMod();
        else
            shown = await port.ShowMod(actor, files, manipulations, CancellationToken.None);
        if (!await RedrawMark.ReloadGoesOn(() => session.Framework.RunOnFrameworkThread(() => BeforeReload(generation)),
                // Live without looks put nothing up: nothing of its own to take down.
                async () => shown != null && await port.StopModIf(shown, PlaybackSites.ShowAndReload),
                async () =>
                {
                    if (await port.Redraw(actor, CancellationToken.None, PlaybackSites.ShowAndReload) is { } stale)
                        session.Log.Warning("The character was not redrawn after the effect looks were taken down: {Error}", stale);
                }))
            return;
        if (await port.Redraw(actor, CancellationToken.None) is { } error)
            session.Log.Warning("The character was not redrawn for the effect looks: {Error}", error);
        // The rules decide right after the redraw (AfterReload): the character shown, the clip plays again; else once it shows (Poll), or
        // Preview and Live end 10 s on without it. This job ends once told (ReloadDone): Live on the clip's own file waits while it runs.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.Framework.RunOnFrameworkThread(() => AfterReload(generation, done));
        await done.Task;
    }

    /// <summary>
    /// On the framework thread, before a look update's redraw: false when the preview or Live it was for has ended; and whether someone else
    /// holds the mod now (<see cref="ModOwned"/>), read in the same step.
    /// </summary>
    private (bool GoesOn, bool Owned) BeforeReload(int generation)
    {
        factsStale = true;
        using var entry = Enter("Job.BeforeReload");
        // The rules decide (BeforeReload): the job goes on once they owe the redraw.
        reloadGoesOn = false;
        Run(new PlaybackEvent(PlaybackEventKind.BeforeReload, Epoch: generation));
        return (reloadGoesOn, ModOwned(state));
    }

    /// <summary>
    /// Whether someone holds the preview's mod in <paramref name="state"/>, so a look reload's job that ended on another epoch leaves it up
    /// (phase 4 Task 8): the build running on the epoch now, whose job writes the mod, or a preview built and shown since, also under Live
    /// over it. Live on the clip's own file needs no mod, and a newer look reload can't run while the older one's job does. A reload whose
    /// mod a build holds trusts that build to replace or remove the files; a build whose job just ends (PollJob's "the job ended") does
    /// neither, which would leave them (review F4, unproven).
    /// </summary>
    internal static bool ModOwned(PlaybackState state) =>
        state.Job && state.JobEpoch == state.BuildEpoch || state.Print != null && (!state.LiveWanted || state.LivePreview != null);

    /// <summary>
    /// On the framework thread, once the redraw returned: the preview plays again from the start once the character shows (the rules'
    /// AfterReload), and <paramref name="done"/> is told then.
    /// </summary>
    private void AfterReload(int generation, TaskCompletionSource done)
    {
        factsStale = true;
        using var entry = Enter("Job.AfterReload");
        reloadDone = done;
        try { Run(new PlaybackEvent(PlaybackEventKind.AfterReload, Epoch: generation)); }
        catch
        {
            // A call threw into this job, which fails with it: nothing is told.
            if (ReferenceEquals(reloadDone, done))
                reloadDone = null;
            throw;
        }
    }

    // What an order's call needs that the rules never see, for the length of the run that orders it: the editor a playhead order
    // moves and Live's display starts and shows the layers with (and a preview builds from), the clip Live's orders act on and its latest
    // (LiveSource), the repair a preview builds with and what its Prepare kept for its Build, whether the facts are gathered again once its
    // content half is ready, and a look update's files. Set by the method that runs the event and put back as it was after (a group order
    // runs this member's events inside, Poll's StartWaiting a preview's press). The built preview's files, looks and props outlive the run
    // (buildShown): its play may wait for the character.
    private (TimelineEditor? Editor, AnimationTimelineSource? Loaded, AnimationTimelineSource? Fresh, SkeletonStandard? Repair,
        PreviewContent.PreviewPrepared? Prepared, PreviewContent.LooksReload? Reload, bool Regather) running;

    // Whether the last play an order made played: PlayGameClip and the build's job hand it back. Reset before each such run.
    private bool lastPlayed;
    // What the Body door's orders hand back to the method that ran the event, each reset before its run: the redraw's task for
    // Redraw, and whether a look reload's job goes on (the rules owed the redraw) for BeforeReload.
    private Task<string?>? lastRedraw;
    private bool reloadGoesOn;

    /// <summary>Steps the rules for <paramref name="happened"/> on the state and carries their orders out here; the build's copy of the epoch follows.</summary>
    private void Run(PlaybackEvent happened)
    {
        var (build, reload, save) = (buildDone, reloadDone, saveDone);
        try { PlaybackRunner.Run(ref state, this, happened); }
        catch
        {
            // Nor a save waiting to start (cell 14): it goes on.
            if (save != null && ReferenceEquals(saveDone, save) && !state.SaveOwed)
            {
                saveDone = null;
                save.TrySetResult(false);
            }
            // A throw past an order's catch after the rules took an owed step (from Poll: LearnProps, Publish, a play's other throw) would
            // leave its job waiting for good, the animation service busy: told here, the build as not played.
            if (build != null && ReferenceEquals(buildDone, build) && state.BuildOwed == null)
            {
                (buildDone, buildShown) = (null, null);
                build.TrySetResult((false, null));
            }
            if (reload != null && ReferenceEquals(reloadDone, reload) && !state.ReloadOwed)
            {
                reloadDone = null;
                reload.TrySetResult();
            }
            throw;
        }
        finally
        {
            KeepWorkerGeneration();
            // The wait's kept arguments follow the state's wait, as the epoch's copy does: every end of a wait clears them (phase 4 Task 5 (b)),
            // after StartWaiting read them in this run.
            waitingFor = KeptWait(state.Waiting, waitingFor);
        }
    }

    /// <summary>The waiting preview's kept arguments after a run: <paramref name="kept"/> while the state waits, none once it doesn't.</summary>
    internal static (SkeletonStandard? Repair, bool Live)? KeptWait(bool waiting, (SkeletonStandard? Repair, bool Live)? kept) => waiting ? kept : null;

    /// <summary><see cref="Run"/> with <paramref name="current"/> as the editor its playhead orders move.</summary>
    private void RunOn(TimelineEditor current, PlaybackEvent happened)
    {
        var outer = running;
        running = running with { Editor = current };
        try { Run(happened); }
        finally { running = outer; }
    }

    /// <summary>The build's worker reads its copy of the epoch, never the state: the runner writes the state, and the copy follows it here.</summary>
    private void KeepWorkerGeneration()
    {
        if (workerGeneration != state.BuildEpoch)
            workerGeneration = state.BuildEpoch;
    }

    // The facts of the cached gathering, gathered again once stale (every logged port call makes them so), with the real bindings.
    PlaybackFacts IPlaybackHands.Facts()
    {
        Facts();
        return facts.Real ?? PlaybackFacts.Unknown;
    }

    // What the rules need beyond the facts: fields and properties, none of which allocates. The runner asks for the facts first, and
    // the actor is theirs; why playback is unavailable and the skeleton's reason are the ones the facts' gathering read with their
    // Available and their match. The built preview's changed length is kept for its document (the content's PreviewLength). The face, the carried face
    // and the face's problem read the open source, which Fresh keeps them of. The build's own job's failure (buildJob, never the service's
    // last job of any kind) and the removal's end are read at every step, after the facts: a worker ends the job and the removal, and once
    // ended they stay as read.
    PlaybackExtra IPlaybackHands.Extra()
    {
        var seen = facts.Real;
        return new(Environment.TickCount64, memberFingerprint, seen?.Actor, Grouped?.Playing == true, session.MotionDisplay == null,
            session.Source?.Document?.Face != null, session.Source is { } source && PreviewContent.Carried(source), content.PreviewLength(),
            lastSeekFrame, factsUnavailable, factsSkeleton, session.Source?.FaceProblem, session.MotionDisplay?.Error,
            BuildFailed(buildJob), previewStop is { IsCompleted: true });
    }

    /// <summary>A failed build's note: its own job's error (<paramref name="job"/>, the build's own result), never another job's; null for none.</summary>
    internal static string? BuildFailed(PreviewJobResult? job) => job?.Failed;

    // The runner's steps go to the trace as they are taken, with the copy of the facts the trace shows (stand-ins), of the gathering the
    // runner was just handed the real facts of. Nothing is allocated here.
    void IPlaybackHands.Stepping(in PlaybackState before, in PlaybackEvent happened, PlaybackFacts facts, in PlaybackExtra extra) =>
        port.Trace.Stepping(before, happened, this.facts.Stood, extra);

    void IPlaybackHands.Done(in PlaybackOrder order, Answer answer) => port.Trace.Done(answer);

    void IPlaybackHands.Stepped(in PlaybackState after) => port.Trace.Stepped(after);

    (Answer Answer, string? Text) IPlaybackHands.Do(in PlaybackOrder order)
    {
        // The step before may have moved the epoch, and a job this order starts reads the copy.
        KeepWorkerGeneration();
        try
        {
            switch (order.Act)
            {
                case PlaybackAct.Play:
                    // The rules' own target plays again after a redraw by their order, not the playback's (Owned); the loader's clip by the playback's.
                    // A new play: the playhead hasn't taken its time yet.
                    playheadFollowed = false;
                    // OnActor: on its actor whoever the GPose target is now (the logged text names the actor either way). Flag: paused at the
                    // order's seconds in the same call (a paused clip after a redraw). A build and a look reload redraw the character and play from 0.
                    lastPlayed = port.Play(order.Timeline, order.Print, order.OnActor ? null : order.Actor, order.Face, order.OnActor ? order.Actor : null,
                        ownedReplay: order.Owned, pausedAt: order.Flag ? order.Seconds : null,
                        fromZero: order.Site is PlaybackSites.StartPreview or PlaybackSites.AfterReload, site: order.Site);
                    return lastPlayed ? (Answer.Ok, null) : (Answer.No, session.Playback.Error);
                case PlaybackAct.PlayGame:
                    playheadFollowed = false;
                    lastPlayed = port.Play(order.Timeline, null, null, order.Face, order.Actor, site: order.Site);
                    return lastPlayed ? (Answer.Ok, null) : (Answer.No, session.Playback.Error);
                case PlaybackAct.GiveBack:
                    port.GiveReplayBack(order.Site);
                    return (Answer.Ok, null);
                case PlaybackAct.BuildDone:
                {
                    // The build's job goes on, off this thread (its continuation runs asynchronously), and ends on the text the order carries.
                    var told = buildDone;
                    (buildDone, buildShown) = (null, null);
                    TellBuild(told, order);
                    return (Answer.Ok, null);
                }
                case PlaybackAct.ReloadDone:
                {
                    var told = reloadDone;
                    reloadDone = null;
                    told?.TrySetResult();
                    return (Answer.Ok, null);
                }
                case PlaybackAct.SaveDone:
                {
                    // The save's job goes on, off this thread, and starts its edit (the flag: the wait gave up).
                    var told = saveDone;
                    saveDone = null;
                    told?.TrySetResult(order.Flag);
                    return (Answer.Ok, null);
                }
                case PlaybackAct.WaitWithoutLive:
                    if (waitingFor is { } kept)
                        waitingFor = kept with { Live = false };
                    return (Answer.Ok, null);
                case PlaybackAct.Pause:
                    return (port.Pause(order.Flag, order.Site) ? Answer.Ok : Answer.No, null);
                case PlaybackAct.Resume:
                    return (port.Resume(order.Site) ? Answer.Ok : Answer.No, null);
                case PlaybackAct.Seek:
                    return (port.Seek(order.Seconds, order.Print!, order.Site) ? Answer.Ok : Answer.No, null);
                case PlaybackAct.StopPlayback:
                    port.StopPlayback(order.Site);
                    return (Answer.Ok, null);
                case PlaybackAct.StopDisplay:
                    port.StopDisplay(order.Site);
                    return (Answer.Ok, null);
                case PlaybackAct.StartDisplay:
                    // On the motion decoded: the gates read it decoded this run, and nothing since reads the clip again. Only Live's own runs
                    // order it (the gates past a read, a Live play's answer), which set the editor and the clip.
                    return DisplayStarted(running.Editor!, LiveSource()!, decode.Decoded!, order.Actor!.Value, order.Site)
                        ? (Answer.Ok, null) : (Answer.No, session.MotionDisplay!.Error);
                case PlaybackAct.ShowLayers:
                {
                    var current = running.Editor!;
                    port.ShowDisplay(PreviewContent.LiveLayers(current.Document), current.Document.ExcludedBones, current.Document.Cuts,
                        PreviewContent.LiveLength(current.Document), PreviewContent.LiveLinks(current.Document, session.Links),
                        decode.GuidesFor(current.Document.Cuts));
                    return (Answer.Ok, null);
                }
                case PlaybackAct.EnsureRead:
                    // Not a port call: the facts are gathered again before the gates after it read them, as the old code's were. With no
                    // clip open nothing is read.
                    if (LiveSource() is { } fresh)
                        decode.Ensure(fresh);
                    factsStale = true;
                    return (Answer.Ok, null);
                case PlaybackAct.ReadAgain:
                    // Turning Live on reads a clip again whose last read failed.
                    decode.ReadAgain();
                    return (Answer.Ok, null);
                case PlaybackAct.ForgetStale:
                    content.ForgetStale();
                    return (Answer.Ok, null);
                case PlaybackAct.Wait:
                    waitingFor = (running.Repair, order.Flag);
                    return (Answer.Ok, null);
                case PlaybackAct.Prepare:
                {
                    // Ready, the facts Live's end reads are gathered again after the content half where the old Run(EndLive) gathered them
                    // there (a press inside another entry: the jobs' threads may have moved the mod while it read the files); a press with
                    // its own entry keeps the ones that entry read.
                    // The content half's record is kept for the run's Build here, as the content returns it.
                    var (refusal, prepared) = content.Prepare(running.Editor!, running.Loaded!, order.Actor!.Value);
                    if (prepared == null)
                        return (Answer.No, refusal);
                    running = running with { Prepared = prepared };
                    factsStale |= running.Regather;
                    return (Answer.Ok, null);
                }
                case PlaybackAct.SetFiles:
                    // Taken on the framework thread before the build starts, as the content half left them.
                    content.HoldFiles(running.Prepared!, () => state.Job || session.Preview.Active);
                    return (Answer.Ok, null);
                case PlaybackAct.Build:
                    // The epoch's copy is the state's already (the first line above): the build's worker reads it. A job that never started
                    // is answered as a throw (the order's catch is Answer), with why: the rules end the preview (phase 4 Task 5 (a)).
                    return Build(order.Frame) ? (Answer.Ok, null) : (Answer.Threw, PlaybackRules.EditRunning);
                case PlaybackAct.StartWaiting:
                {
                    // A run inside this one: the waiting preview starts with the arguments kept for it (the state no longer waits), on the
                    // clip open now, which the facts the rules read held. Answered by whether the animation service runs a job now.
                    var (repair, live) = waitingFor!.Value;
                    StartPreview(session.Editor!, session.Source!, repair, live);
                    return (session.Animations is { Busy: true } ? Answer.Ok : Answer.No, null);
                }
                case PlaybackAct.StopEnded:
                {
                    // Read again now: only a removal that has ended is taken, not one a preview's start made since.
                    if (previewStop is not { IsCompleted: true } stop)
                        return (Answer.Ok, null);
                    previewStop = null;
                    return stop.IsFaulted ? (Answer.No, TimelineSession.ErrorText(stop.Exception)) : (Answer.Ok, null);
                }
                case PlaybackAct.ShowLooks:
                    content.ShowLooks(lookSyncing!.Value.Looks, lookSyncing.Value.Placed);
                    return (Answer.Ok, null);
                case PlaybackAct.LookReload:
                {
                    // The first call is made here, inside the entry; the rest runs on its task.
                    var reload = running.Reload!;
                    lookSyncing = (reload.Looks, reload.Placed, order.Flag, order.Frame);
                    lookSync = ShowAndReload(reload.Actor, reload.Files, reload.Manipulations, order.Frame);
                    return (Answer.Ok, null);
                }
                case PlaybackAct.Publish:
                    content.Publish(buildShown!);
                    return (Answer.Ok, null);
                case PlaybackAct.LearnProps:
                {
                    // The props whose attach point is unknown are watched as they appear, to 2 s after the last one does; none ends
                    // the last preview's watch.
                    var build = buildShown!;
                    var starts = TimelinePropPlaces.PropStarts(build.Document);
                    var unknown = starts.Keys.Where(model => build.Types.CodeOf(model) == null).ToArray();
                    session.Playback.LearnProps(order.Actor!.Value, unknown, unknown.Length == 0 ? TimeSpan.Zero
                        : TimeSpan.FromSeconds(unknown.Max(model => starts[model]) / (double)TimelineDocument.Fps / (SpeedPercent / 100f) + 2), build.Types.Learn);
                    return (Answer.Ok, null);
                }
                case PlaybackAct.ForgetDocument:
                    content.ForgetDocument();
                    return (Answer.Ok, null);
                case PlaybackAct.GroupToggle:
                    Grouped?.TogglePlay();
                    return (Answer.Ok, null);
                case PlaybackAct.GroupPause:
                    Grouped?.Pause();
                    return (Answer.Ok, null);
                case PlaybackAct.GroupReplay:
                    Grouped?.Replay();
                    return (Answer.Ok, null);
                case PlaybackAct.GroupFrame:
                    Grouped?.SetFrame(order.Seconds);
                    return (Answer.Ok, null);
                case PlaybackAct.Playhead:
                    // Poll's run and a look reload's step name no editor: the clip's own, whose playhead the facts read.
                    if ((running.Editor ?? session.Editor) is { } editor)
                        editor.Playhead = order.Frame;
                    // Back to the start in the play group: the mirror takes the frame as its own, not as a step.
                    if (order.Flag)
                        lastMirror = order.Frame;
                    return (Answer.Ok, null);
                case PlaybackAct.Sought:
                    lastSeekFrame = order.Frame;
                    return (Answer.Ok, null);
                case PlaybackAct.RedrawActor:
                    lastRedraw = port.Redraw(order.Actor!.Value, CancellationToken.None, order.Site);
                    return (Answer.Ok, null);
                case PlaybackAct.OweRedraw:
                    // A stop redraws the character again to put its own files back; marked here, on the framework thread, and by the
                    // build's worker in Build.
                    previewRedrawn.Owe();
                    reloadGoesOn = true;
                    return (Answer.Ok, null);
                case PlaybackAct.ForgetMotion:
                    // The facts' new motion reads it: they are gathered again before the next step reads them, as the old code's were.
                    content.ForgetMotion();
                    factsStale = true;
                    return (Answer.Ok, null);
                case PlaybackAct.ForgetBuilt:
                    content.ForgetBuilt();
                    return (Answer.Ok, null);
                case PlaybackAct.ForgetLooks:
                    // The state forgot its part (the looks' epoch, Live's looks, the hold); a running update is ignored.
                    content.ForgetLooks();
                    return (Answer.Ok, null);
                case PlaybackAct.ClearMember:
                    ClearMember();
                    return (Answer.Ok, null);
                case PlaybackAct.BackToBuilt:
                    // The preview shows the bone layers it was built with again: its document is checked anew.
                    content.BackToBuilt();
                    return (Answer.Ok, null);
                case PlaybackAct.ClearFiles:
                    session.Files?.Clear(session.WorkspaceId);
                    // Asked when the mod is read again after an earlier removal: the facts are gathered again for it.
                    factsStale |= order.Asks;
                    return (Answer.Ok, null);
                case PlaybackAct.RemoveMod:
                {
                    // The redraw a stop owes is read and cleared now, in one exchange: the build's worker marks it and takes it back from its
                    // own thread, and only the side that clears a set mark redraws (F5). The epoch's copy the worker reads was written before
                    // it (KeepWorkerGeneration, this method's first line), so a worker that marks after this reads the new epoch.
                    var redraw = order.Flag ? previewRedrawn.Take() ? order.Actor : null : order.Actor;
                    // The first call is made here, inside the entry; the rest runs on its task.
                    var stop = redraw is { } index ? StopAndRedraw(index) : port.StopMod(order.Site);
                    // The window may close before this ends; a failure still reaches the log.
                    _ = stop.ContinueWith(task => session.Log.Warning(task.Exception!, "Could not end the animation preview."),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    // A stop still running (Live's looks, with its redraw) stays part of it: whoever waits for the stop waits for both, its
                    // redraw too (StopRedraws).
                    var joined = previewStop is { IsCompleted: false };
                    stopRedraws = redraw != null || joined && stopRedraws;
                    previewStop = joined ? Task.WhenAll(previewStop!, stop) : stop;
                    return (Answer.Ok, null);
                }
                case PlaybackAct.DropRedraw:
                    // Taken and not made: the actor is gone, or nothing was up to remove.
                    previewRedrawn.Take();
                    return (Answer.Ok, null);
                case PlaybackAct.DropDocument:
                    content.DropDocument();
                    return (Answer.Ok, null);
                default:
                    throw new NotSupportedException($"The shell carries out no {order.Act} order.");
            }
        }
        catch (InvalidOperationException e) when (order.Catch != OrderCatch.None)
        {
            return (Answer.Threw, e.Message);
        }
    }
}
