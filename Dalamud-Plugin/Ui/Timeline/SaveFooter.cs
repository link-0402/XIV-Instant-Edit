using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The layers the save footer puts back on <paramref name="Clip"/> once it is read again: after a save as saved, after an undo as
/// unsaved edits (<paramref name="Unsaved"/>). <paramref name="Props"/> is the bending props' own motion to put back with them;
/// null leaves the props as the file reads.
/// </summary>
internal sealed record CarriedLayers(string Clip, ImmutableArray<MotionLayer> Motion, int NextKey, bool Unsaved,
    ImmutableDictionary<ushort, PropMotion>? Props)
{
    /// <summary>
    /// The frames of the sounds each penetration layer placed on its strokes, by layer key: the file read back holds them as plain
    /// sounds, which become the layer's again (<c>StrokeHits.Relink</c>). Null without any.
    /// </summary>
    public ImmutableDictionary<string, ImmutableArray<int>>? StrokeHits { get; init; }
}

/// <summary>
/// The save row, like the rebakes': a warning line when something blocks the save, then the skeleton repair choice, Save
/// with the reason it is unavailable, Undo last save and the running job's status with Cancel. Save opens the save popup,
/// which draws this row's settings (<see cref="DrawSaveSettings"/>). A save first ends the preview, then reads the timeline
/// again (<paramref name="reload"/>) once it is committed. Bone layers saved into the clip are carried over the save, so they stay editable.
/// </summary>
/// <param name="loading">Whether the timeline is being read.</param>
/// <param name="reload">Reads the open clip again after a save or an undo: true after an undo.</param>
/// <param name="editAgain">Opens a saved edit again with its layers (Edit again).</param>
/// <param name="settings">Save to, the mod name and All races, shared by every workspace's save row.</param>
/// <param name="shown">Whether this workspace is the one the window shows: only there does a clip read start the shared choices over.</param>
/// <param name="actorName">The actor's own name, for the option its save goes into (<see cref="OptionName"/>).</param>
internal sealed class SaveFooter(TimelineSession session, TimelinePreview timelinePreview, MotionDecode decode, EffectLookEditor effectLooks, SoundFiles soundFiles,
    SoundSaveCheck soundSave, TimelineTexts texts, Func<bool> loading, Action<bool> reload, Action<AnimationEditJournal, AnimationCapture> editAgain,
    TimelineSaveSettings settings, Func<bool> shown, Func<string?> actorName)
{
    // Save to, the mod name and All races as they were when Save was clicked: the save may start frames later, and they are every workspace's.
    private (AnimationDestination Place, string Name, bool Races) saveChoice;
    // Where the running save goes, for its saved line, and whether into an option the mod has.
    private AnimationDestination jobDestination;
    private bool jobIntoOption;
    // All races as it applied to the open clip when this footer last followed it (see FollowAllRaces).
    private bool racesFollowed;
    private Task<SaveStart>? saveTask;
    private Guid? pendingSaveId;
    private Guid? lastSaveId;
    private bool undoPending;
    // The clip a running save or undo belongs to; the window may show another one by the time it ends.
    private string? jobClip;
    // The clip a save turned Live off on, until Live comes on again, any Stop, the clip closing or another opening, or its chance right after
    // the save passing (WorkspaceChoice.SaveLiveLapsed). And whether the save's wait for the character its stop redrew gave up (cell 14).
    private string? liveClip;
    private bool bodyGaveUp;
    // That wait runs: from its start to the edit's start; and Cancel was pressed during it.
    private bool waitsForBody;
    private bool waitCancelled;
    private string? saveError;
    private string? saveMessage;
    // The clip's motion before this window first saved bone layers into it, kept while the clip stays
    // open: later saves bake the layers onto it again instead of onto the saved result.
    private (string Clip, byte[] Bytes, string Fingerprint, string Hash)? motionBase;
    // The bending props' saved motion from before this window first saved prop layers, kept with motionBase: As saved goes on
    // starting from it instead of from the saved result.
    private (string Clip, ImmutableDictionary<ushort, PropBaseFile> Bases)? propBases;
    // Layers to put back once the clip is read again: after a save as saved, after an undo as unsaved edits.
    private CarriedLayers? motionCarry;
    // The save the running undo carries layers over, and the layers the editor held before it (null for none), saved: see PollJobs.
    private (AnimationEditJournal Journal, CarriedLayers? Held)? undoCarry;
    // Whether the last save that baked the layers in did so onto an earlier edit's base, whose layers it carried.
    private bool bakedOnBase;
    // Whether the running save bakes layers in, and the clip such a save succeeded on until it is read back (TimelineSession.BakedClip).
    private bool saveBakes;
    private string? bakedClip;
    // Whether the running save changes the clip's timing (Retimes), and the clip such a save succeeded on until it is read back.
    private bool saveRetimes;
    private string? retimedClip;
    // The clip whose automatic rebuild pick has run, so a choice made afterwards stays.
    private string? rebuildDecided;
    // Whether the session's rebuild is the automatic pick, not chosen by hand.
    private bool rebuildAutomatic;
    // Why the automatic rebuild went back to Keep its own: its motion couldn't be read on the target.
    private string? rebuildFailed;
    // The skeleton choice kept edits were made on, put back once the clip's match is in.
    private (SkeletonStandard Standard, string? Model)? keptRebuild;
    // The clip Keep its own was picked for by hand: no rebuild or repair is picked for it again after a save or a read. The clip it was
    // last picked for, kept when another clip opens, is the session's KeepOwnFor, so its kept edits come back on Keep its own too.
    private string? ownChosen;
    // The rebuild's line naming the other races that play the file, for the clip path and race it was made for.
    private (string Path, string Model, string? Note)? borrowNote;
    // The races All races (settings.AllRaces) leaves out, by the race in the file's path, and why the clip can't be saved for every race, for the clip it was asked for.
    private readonly HashSet<ushort> skippedRaces = [];
    private (string Key, string? Why)? allRacesWhy;
    // What that save would do with each file, read off the framework thread for the key it was asked for; and with the other half of a loop
    // and its startup (null for none, or when it couldn't be read), whose copy paths Save every actor's rows count too.
    private RaceCopyPlan? racePlan;
    private RaceCopyPlan? racePlanHalf;
    private string? racePlanKey;
    private string? racePlanError;
    private Task<(RaceCopyPlan Plan, RaceCopyPlan? Half)>? racePlanTask;
    // Whether saving the document adds attach overrides of its own, for Save every actor's New option note: for the document, clip and rebuild it was worked out for.
    private (TimelineDocument Doc, AnimationTimelineSource Source, string? Model, bool Adds)? attachOverrides;
    // A clip just opened: whether an earlier All races save left copies of it, so it goes on saving for every race.
    private (string Clip, Task<bool> Task)? raceCopiesCheck;
    // Whether the edit can be written over in place (see CanReplace).
    private bool canReplace;
    // The width last frame of Save with what follows it, to keep it to the right; 0 before drawn.
    private float saveGroupWidth;
    // Save and what follows are on a line of their own, the row leaving no room for them.
    private bool saveBelow;
    // A save asked for while a link track built: it starts once the track is in (see Poll), so it bakes what Live shows.
    private bool linksWait;
    // The content of the partner tracks the running save bakes the link layers with, for SavedPrints once it succeeds.
    private ImmutableDictionary<string, string> savePrints = MotionLinks.NoPrints;
    // Save to Library (face sessions): your libraries once read, the one chosen by mod folder ("" for New library, null
    // before a choice), a new one's name and the face's name without cfxf_.
    private ImmutableArray<InstantEditLibrary>? libraries;
    private Task<ImmutableArray<InstantEditLibrary>>? librariesTask;
    private string? libraryChoice;
    private string newLibraryName = string.Empty;
    private string faceStem = string.Empty;
    // A new library's name and why it can't be one, for the libraries read: the check looks at every race's face folders.
    private (string Name, ImmutableArray<InstantEditLibrary> Libraries, string? Problem)? newLibraryCheck;
    // The game's faces for the character's face, by the catalog they were read from.
    private (TimelineCatalogData Data, IReadOnlySet<string> Names)? gameFaces;
    // A save into a library: the running one, and one waiting for a yes to replace a face of the same name.
    private Task<FaceCopyOutcome>? libraryTask;
    private FaceLibrarySave? librarySave;
    private (FaceLibrarySave Save, string Text)? libraryAsk;
    // Use on this event: ticked again each time this actor's Save opens the save popup, which draws it only for that actor; unticked
    // for every other actor. A library save that worked, for the workspace to take.
    private bool useOnEvent;
    private LibraryFaceUse? libraryUse;
    // Use for: unticked again each time the save popup opens, and the expression chosen (null: the one that plays the face, else the first).
    private bool useFor;
    private string? useForKey;
    // The face session a library save started from (its clip key) and the event it was opened from: Back may change both before it ends.
    private (string Clip, FaceOrigin? Origin)? libraryFrom;
    // The library saves that counted the face session's edits as saved.
    private readonly LibrarySaveMarks libraryMarks = new();
    // The undo running is a library save's, which leaves the open clip as it is.
    private bool undoLibrary;
    // The undo running is a batch's that wrote nothing of the open clip: this row only says how it ended, and the clip stays as it is.
    private bool undoLeavesClip;
    // Undo last save through the save history (null until attached), and whether the undo it started is yet to reach this clip: until its job
    // starts here (UndoingOpenClip), the run's end is this row's to report.
    private HistoryButton? history;
    private bool historyWaiting;
    // The animation service's jobs this row started, or an undo that reaches this clip from elsewhere, by number: this row reports them, not the dock (Task 7).
    private readonly OwnedJobs ownJobs = new();
    private const string LibraryAskPopup = "##timeline-library-replace";
    // Installed mods' names by folder, read once a sound or effect from a library is added.
    private IReadOnlyDictionary<string, string>? modNames;
    private Task<ImmutableArray<(string Directory, string Name, string Root)>>? modNamesTask;
    // The library imports the running save writes into their libraries, marked as there once it succeeds.
    private ImmutableArray<string> jobLibraryImports = [];
    // Those of them with sound edits written in, as the save writes them: the imports become these once it succeeds.
    private ImmutableDictionary<string, TimelineImport> jobLibraryEdited = ImmutableDictionary<string, TimelineImport>.Empty;
    // The library sounds it writes over: imports an earlier save wrote take the new bytes once it succeeds.
    private ImmutableArray<TimelineLibraryFile> jobLibraryOverwrites = [];
    // An In place save's own imports and the mod it writes them into, marked as there once it succeeds (TimelineLibraries.MarkInMod).
    private (string Mod, ImmutableArray<string> Paths)? jobOwnImports;
    // Those the last save that worked marked as in its mod for the first time: Undo last save makes them new again.
    private (string Mod, List<string> Paths)? lastInMod;
    // Library imports checked against their libraries off the framework thread: those already there are marked as written once it ends.
    private Task<ImmutableArray<TimelineImport>>? libraryHeldTask;
    // Save every actor: this clip's turn in a batch (where it saves, its step and why it failed), whether its save worked and the
    // mod folder it went into; and the batch the last one was, whose undo Undo last save runs.
    private BatchTurn? batchTurn;
    private bool batchSaved;
    private string? batchModDirectory;
    private Guid? lastBatch;

    /// <summary>A clip's turn in Save every actor's <see cref="Batch"/>, saving to <see cref="Target"/>.</summary>
    private sealed record BatchTurn(Guid Batch, SaveBatchRun.Target Target, BatchStep Step, string? Text = null);

    /// <summary>The face event the open face session came from (Edit face), null for none; set by the workspace.</summary>
    public Func<FaceOrigin?>? EditedFrom { get; set; }

    /// <summary>
    /// The save popup opened: Use on this event is ticked again for the actor whose Save opened it (<paramref name="pressed"/>), the one
    /// actor it shows, and unticked for the others; Use for unticked, its expression the face's own again, and a failed read of the
    /// expressions tried again.
    /// </summary>
    internal void PopupOpened(bool pressed)
    {
        useOnEvent = pressed;
        useFor = false;
        useForKey = null;
        session.RetryExpressionChoices();
    }

    /// <summary>The library save that worked since the last call (<see cref="LibraryFaceUse"/>), once; null for none.</summary>
    internal LibraryFaceUse? TakeLibraryUse()
    {
        var use = libraryUse;
        libraryUse = null;
        return use;
    }

    /// <summary>
    /// After Back from a library save with Use on this event: the status says the face went into <paramref name="use"/>'s library, and when the
    /// event wasn't <paramref name="found"/>, that the face is to be chosen on it; and how Use for went.
    /// </summary>
    internal void UsedLibraryFace(LibraryFaceUse use, bool found)
    {
        saveMessage = Joined(found ? $"Saved into {use.LibraryName}. Save the animation to keep it." : $"Saved into {use.LibraryName}.", use.Expression);
        saveError = Joined(found ? null : "The face event wasn't found. Choose the face on it.", use.ExpressionError);
    }

    /// <summary>Two status sentences as one line; either may be missing.</summary>
    private static string? Joined(string? first, string? second) => first == null ? second : second == null ? first : $"{first} {second}";

    /// <summary>A library's name as the settings keep it, by mod folder; for when Penumbra's isn't known.</summary>
    public Func<string, string?>? StoredLibraryName { get; set; }

    /// <summary>Whether copied expressions and lip sync go into the saved mod (the settings' choice), else into the expression library.</summary>
    public Func<bool>? ExpressionsIntoMod { get; set; }

    /// <summary>Keeps the Expressions to choice in the settings and saves them.</summary>
    public Action<bool>? SetExpressionsIntoMod { get; set; }

    /// <summary>Whether a save adds the clip's option without sounds (the settings' choice, <see cref="DrawSilentTwin"/>); on when unset.</summary>
    public Func<bool>? SilentTwinOn { get; set; }

    /// <summary>Keeps the option without sounds' choice in the settings and saves them.</summary>
    public Action<bool>? SetSilentTwinOn { get; set; }

    /// <summary>The option without sounds is wanted for the next save (<see cref="SilentTwinOn"/>).</summary>
    private bool SilentTwinWanted => SilentTwinOn?.Invoke() ?? true;

    /// <summary>How many workspaces have a clip open: with more than one, the save popup lists every actor (<see cref="SaveBatchRules.ShowRows"/>).</summary>
    public Func<int>? OpenClips { get; set; }

    /// <summary>Opens the save popup (<see cref="SaveBatch"/>) for this workspace's Save.</summary>
    public Action? SaveEveryActor { get; set; }

    /// <summary>Reads the sound and effect libraries again for the save popup (<see cref="TimelinePickers.ReadLibraries"/>).</summary>
    public Action? ReadLibraries { get; set; }

    /// <summary>Whether that read runs (<see cref="TimelinePickers.LibrariesReading"/>).</summary>
    public Func<bool>? LibrariesReading { get; set; }

    /// <summary>The libraries Sounds to or Effects to offers after This mod (<see cref="TimelinePickers.SaveToLibraries"/>).</summary>
    public Func<TimelineAddKind, IReadOnlyList<TimelineLibraryFiles>>? SaveToLibraries { get; set; }

    /// <summary>
    /// The libraries of a kind the last read found, the animation's own mod too (<see cref="TimelinePickers.LibrariesOf"/>): a save copies the
    /// files of theirs its events play into the saved mod (<see cref="TimelineLibraryCopies"/>).
    /// </summary>
    internal Func<TimelineAddKind, IReadOnlyList<TimelineLibraryFiles>>? Libraries { get; set; }

    /// <summary>The kinds of library files a save copies into the saved mod.</summary>
    internal IReadOnlySet<TimelineAddKind> LibraryCopyKinds { get; set; } = new HashSet<TimelineAddKind> { TimelineAddKind.Sound, TimelineAddKind.Effect };

    /// <summary>A library's name as the pickers show it, by mod folder (<see cref="TimelinePickers.LibraryName"/>).</summary>
    public Func<string, string>? PickerLibraryName { get; set; }

    /// <summary>
    /// Moves the new sounds and effects this clip's save to a destination writes where the save popup's picks say, by kind (null: this mod),
    /// as one undo step; why nothing moved, or null (<see cref="TimelinePickers.MoveImports"/>).
    /// </summary>
    public Func<IReadOnlyDictionary<TimelineAddKind, string?>, AnimationDestination, string?>? MoveImports { get; set; }

    /// <summary>Why the saves of a batch can't be undone now, or null (see <see cref="RecentEditsPage.BatchUndoBlock"/>).</summary>
    public Func<Guid, string?>? BatchUndoBlock { get; set; }

    /// <summary>
    /// Undoes a batch's saves, the workspaces whose clips they wrote reading them again (see <see cref="RecentEditsPage.UndoBatch"/>);
    /// true leaves this workspace's own clip to this footer.
    /// </summary>
    public Action<Guid, bool>? UndoBatch { get; set; }

    /// <summary>The window that draws Undo last save's questions when it goes through the save history.</summary>
    internal const string HistoryPromptId = "timeline-undo";

    /// <summary>Undo last save goes through the save history when <paramref name="log"/> lists the save, its questions drawn by the Timeline window.</summary>
    internal void AttachHistory(Services.History.HistoryLog log, Services.History.HistoryUndoFlow flow)
        => history = new HistoryButton(log, () => flow, HistoryPromptId, HistoryEnded);

    /// <summary>Every frame, after the Timeline window drew the undo's questions: ends an undo through the history that never ran.</summary>
    internal void PollHistory() => history?.Poll();

    /// <summary>Save to, the mod name and All races every workspace shares, for XIV Bridge scripts that read the footer.</summary>
    internal TimelineSaveSettings Settings => settings;

    /// <summary>This clip's last save, which Undo last save undoes: in a batch's undo only its layers come back here (<see cref="RecentEditsPage.BatchUndoFor"/>).</summary>
    internal Guid? LastSaveId => lastSaveId;

    /// <summary>Where the next save goes, as the footer's choice says.</summary>
    public AnimationDestination Destination => settings.Destination;
    /// <summary>The new mod's name, as typed.</summary>
    public string ModName => settings.ModName;
    /// <summary>The option this actor's save goes into: named after the actor (<see cref="TimelineWindowViews.ActorOptionName"/>). Framework thread.</summary>
    public string OptionName => TimelineWindowViews.ActorOptionName(actorName());
    /// <summary>
    /// The standard skeleton the next save repairs or rebuilds onto; null keeps the clip's own. Both live in the
    /// session (<see cref="TimelineSession.Rebuild"/>, a repair without a race), so the bones are edited on that standard.
    /// </summary>
    public SkeletonStandard? RepairTarget => session.Rebuild?.Target.Standard;
    /// <summary>A save or an undo runs, waits for a link track to build first, or waits for the service's result.</summary>
    public bool Working => saveTask != null || pendingSaveId != null || undoPending || linksWait || libraryTask != null || libraryAsk != null;
    /// <summary>The animation service's job <paramref name="job"/> is this row's, which it reports itself.</summary>
    internal bool OwnsJob(long job) => ownJobs.Owns(job);
    /// <summary>The document must not change: a save with its sound check or question, or an undo, runs.</summary>
    public bool Busy => Working || soundSave.Checking || soundSave.Asking;

    /// <summary>A save waits for a link track or a penetration layer's stroke hits, and nothing else of the save runs yet: the hits may still go in.</summary>
    public bool WaitsForLinks => linksWait && saveTask == null && pendingSaveId == null && !undoPending && libraryTask == null && libraryAsk == null &&
                                 !soundSave.Checking && !soundSave.Asking;

    /// <summary>A save turned Live off here and has ended, with the same clip open: Live comes on again (<see cref="WorkspaceChoice.LiveScene"/>).</summary>
    public bool LiveAfterSave => liveClip != null && !Working && session.Source is { } shown && TimelineSession.ClipKey(shown) == liveClip;

    /// <summary>
    /// Live came on again, the user turned it on or off, a Stop (the play bar's, an outside play's), the clip closed, or its chance right after
    /// the save passed: a save's Live is no longer brought back.
    /// </summary>
    public void ForgetLive() => liveClip = null;

    /// <summary>A save running here turned Live off and keeps its clip to bring Live back (<see cref="LiveAfterSave"/> once it ended).</summary>
    internal bool KeepsLive => liveClip != null && Working;

    /// <summary>The last save's wait for the character its stop redrew gave up after 10 s (cell 14): the character counts as back for its Live.</summary>
    internal bool BodyGaveUp => bodyGaveUp;

    /// <summary>
    /// A clip was read: another clip starts over with a new mod of its own name; one opened again with a
    /// saved edit's layers (Edit again) saves over that edit's file when it can. Those choices are every workspace's
    /// (<see cref="TimelineSaveSettings"/>): only a clip read in the shown workspace changes them. <paramref name="libraryBack"/>: the timeline
    /// a library save went Back to by itself (Use on this event), which takes over that save's Live.
    /// </summary>
    public void Loaded(AnimationTimelineSource loaded, bool sameClip, bool editAgain, bool libraryBack = false)
    {
        // Another clip forgets a save's Live, judged by the key: the save's own re-read keeps it, as a reopen of the same clip does.
        liveClip = WorkspaceChoice.SaveLiveAfterRead(liveClip, TimelineSession.ClipKey(loaded), libraryBack);
        canReplace = CanReplace(loaded, loaded.Document);
        session.BakedClip = BakedAfterRead(session.BakedClip, bakedClip, retimedClip == TimelineSession.ClipKey(loaded), loaded, sameClip, editAgain);
        bakedClip = null;
        retimedClip = null;
        if (!sameClip)
        {
            StartOver(settings, shown(), TimelineWindowViews.DefaultModName(AnimationPresentation.DefaultModName(loaded.Capture)));
            saveError = null;
            saveMessage = null;
            lastSaveId = null;
            libraryMarks.Clear();
            lastBatch = null;
            linksWait = false;
            session.SavedPrints = MotionLinks.NoPrints;
            session.Rebuild = null;
            rebuildDecided = null;
            rebuildAutomatic = false;
            rebuildFailed = null;
            keptRebuild = null;
            ownChosen = null;
            skippedRaces.Clear();
            racePlan = null;
            racePlanHalf = null;
            racePlanKey = null;
            racePlanError = null;
            racePlanTask = null;
            raceCopiesCheck = loaded is { Standalone: false, Document.Face: null } && session.Animations is { } animations
                ? (TimelineSession.ClipKey(loaded), animations.HasRaceCopiesAsync(loaded.Resource)) : null;
            // A face starts with its own name, so a copy matches it where a timeline plays it.
            faceStem = loaded.Document?.Face != null ? LibrarySaveRules.Stem(loaded.MotionTarget.Clip.Name) : string.Empty;
            if (libraryAsk != null && InBatch)
                saveError = "The clip changed.";
            libraryAsk = null;
        }
        if (editAgain && loaded.MotionTarget.BaseMotion != null)
        {
            // Saving again writes over the edit's file; the new save's journal keeps it for Undo.
            if (shown())
                settings.Destination = canReplace ? AnimationDestination.InPlace : AnimationDestination.NewMod;
            saveMessage = "Saved layers restored.";
        }
    }

    /// <summary>
    /// The shared choices once a new clip is read: in the shown workspace they start over (New mod named <paramref name="modName"/>,
    /// All races off); a hidden one only fills a blank mod name.
    /// </summary>
    internal static void StartOver(TimelineSaveSettings settings, bool shown, string modName)
    {
        if (shown)
        {
            settings.Destination = AnimationDestination.NewMod;
            settings.AllRaces = false;
        }
        if (shown || string.IsNullOrWhiteSpace(settings.ModName))
            settings.ModName = modName;
    }

    /// <summary>
    /// The option a save goes into without the popup: a new mod's one option in its Actors group, named <paramref name="option"/>, single-select
    /// as one actor's save; null otherwise.
    /// </summary>
    internal static AnimationOptionTarget? OptionFor(AnimationDestination place, string modName, string option) =>
        place == AnimationDestination.NewMod ? new(modName, AnimationOptionMeta.ActorsGroup, option, Single: true) : null;

    /// <summary>Whether All races applies to a clip: the shared switch is on and the clip can be saved for every race (no <paramref name="why"/>).</summary>
    internal static bool AllRacesApplies(bool shared, string? why) => shared && why == null;

    /// <summary>
    /// Whether saving <paramref name="doc"/> to <paramref name="place"/> gives its clip a silent twin, and so the mod a choice without
    /// sounds (the Sounds and effects switch, or a twin option): a clip's own timeline (not <paramref name="standalone"/>) with a sound or effect, saved into a mod.
    /// </summary>
    internal static bool AddsSwitch(TimelineDocument doc, bool standalone, AnimationDestination place) =>
        !standalone && place != AnimationDestination.Library && doc.Events.Any(e => SilentTwin.Magics.Contains(e.Magic));

    /// <summary>All races for the open clip's body (see <see cref="AllRacesApplies"/>); off without one, and for a face session (<see cref="FaceRacesOn"/>).</summary>
    private bool AllRacesOn => session.Source is { } open && session.Editor?.Document is { Face: null } doc && AllRacesApplies(settings.AllRaces, AllRacesWhy(open, doc));

    /// <summary>
    /// All races for a face session: the shared switch, for every Save to choice, Library too (<see cref="LibrarySaveRules.FaceRacesWhy"/>). Its own
    /// save (every face folder), never the body's plan, race list or rebuild.
    /// </summary>
    private bool FaceRacesOn => session.Source is { } open && session.Editor?.Document is { Face: not null } && AllRacesApplies(settings.AllRaces, FaceRacesWhy(open));

    /// <summary>Why a face session's All races is greyed (<see cref="LibrarySaveRules.FaceRacesWhy"/>), or null.</summary>
    private static string? FaceRacesWhy(AnimationTimelineSource loaded) => LibrarySaveRules.FaceRacesWhy(loaded.LoadedAs is { DonorPath: not null });

    /// <summary>All races is on and its plan, read and current, adds a race copy no earlier save made: an unedited clip can be saved for it.</summary>
    private bool RacesAddCopies => AllRacesOn && racePlanKey != null && racePlanTask == null &&
        new[] { racePlan, racePlanHalf }.OfType<RaceCopyPlan>().Any(plan => RaceCopies.AddsCopies(RaceCopies.Without(plan, skippedRaces)));

    /// <summary> Edit again, or an undo back to a layered edit: the saved layers apply to the motion from before their edit while this clip stays open. </summary>
    public void KeepBaseOf(AnimationTimelineSource loaded)
    {
        if (loaded.MotionTarget is { BaseMotion: { } kept, BaseHash: { } keptHash } motion)
        {
            motionBase = (TimelineSession.ClipKey(loaded), kept, motion.BaseFingerprint ?? string.Empty, keptHash);
            // The props' layers came back on their motion from before that edit too.
            propBases = loaded.Document is { PropsLayered: true } ? (TimelineSession.ClipKey(loaded), loaded.PropBases) : null;
        }
    }

    /// <summary> Another clip, or this one opened afresh: its own file is the motion to edit. </summary>
    public void ForgetMotion()
    {
        motionBase = null;
        propBases = null;
        motionCarry = null;
        bakedOnBase = false;
        bakedClip = null;
        retimedClip = null;
        session.BakedClip = null;
        if (linksWait && InBatch)
            saveError = "The clip changed.";
        linksWait = false;
        session.SavedPrints = MotionLinks.NoPrints;
    }

    /// <summary>
    /// <paramref name="journal"/>, an edit of the open clip, is being undone from the Edits page or with Save every actor's batch; the clip is
    /// read again once it ends. With <paramref name="carryLayers"/> (a batch's undo) the layers come back as Undo last save brings them: true when they do.
    /// </summary>
    public bool UndoingOpenClip(AnimationEditJournal journal, bool carryLayers = false)
    {
        jobClip = TimelineSession.ClipKey(session.Source!);
        var carried = carryLayers && journal.Request.Destination != AnimationDestination.Library && session.Editor is { } current && CarryLayers(journal, current);
        // Undoing a rebuild brings the borrowed file back: the rebuild is picked for it again.
        if (journal.Request.RepairModel != null)
            rebuildDecided = null;
        undoPending = true;
        // The race libraries go back too: the next All races save builds the lips again.
        racesBuiltFor = null;
        undoLeavesClip = false;
        // Its caller starts the undo next: that job is this row's.
        ownJobs.Claim(session.Animations?.Job ?? 0);
        // An undo through the save history reached this clip: the service's result is this row's again.
        historyWaiting = false;
        saveError = null;
        saveMessage = null;
        return carried;
    }

    /// <summary>
    /// Before an undo of <paramref name="journal"/>: the layers stay, as unsaved edits on the motion they apply to; layers keyed in cut or
    /// stretched frames don't fit the file the undo brings back. A save that baked them in keeps them in its journal. True when layers come back.
    /// </summary>
    private bool CarryLayers(AnimationEditJournal journal, TimelineEditor current)
    {
        if (session.Source is not { } open)
            return false;
        var clip = TimelineSession.ClipKey(open);
        // What a refused undo puts back: the layers the editor holds now, as saved.
        var held = HeldLayers(clip, current.Document);
        if (BakedBack(clip, journal.Request, current.Document.NextMotionKey) is { } baked)
        {
            motionCarry = baked;
            undoCarry = (journal, held);
            return true;
        }
        if (held != null && AnimationBakeRules.KeepsLayersOverSave(current.Document, RepairTarget))
        {
            motionCarry = held with { Unsaved = true };
            undoCarry = (journal, held);
            return true;
        }
        return false;
    }

    /// <summary>What <paramref name="document"/> carries over a save or an undo of <paramref name="clip"/>: the character's layers, and the props' motion when a prop has layers.</summary>
    internal static CarriedLayers Carry(string clip, TimelineDocument document, bool unsaved) =>
        new(clip, document.Motion, document.NextMotionKey, unsaved, document.PropsLayered ? document.PropMotion : null)
        {
            StrokeHits = AnimationEditService.StrokeHitFrames(document),
        };

    /// <summary>The layers <paramref name="document"/> holds, as saved, for an undo to carry or put back; null when neither the character nor a prop has any.</summary>
    internal static CarriedLayers? HeldLayers(string clip, TimelineDocument document) =>
        document.Motion.IsEmpty && !document.PropsLayered ? null : Carry(clip, document, false);

    /// <summary>
    /// What undoing <paramref name="request"/>'s save brings back as unsaved edits when it baked the layers in for good: the
    /// character's layers and the props' motion its journal holds (<see cref="AnimationBakeRules.LayersBackAfterUndo"/>,
    /// <see cref="AnimationBakeRules.PropsBackAfterUndo"/>); null when it holds neither.
    /// </summary>
    internal static CarriedLayers? BakedBack(string clip, AnimationBakeRequest request, int nextKey)
    {
        var layers = AnimationBakeRules.LayersBackAfterUndo(request);
        var props = AnimationBakeRules.PropsBackAfterUndo(request);
        return layers.IsEmpty && props == null ? null : new CarriedLayers(clip, layers, nextKey, true, props);
    }

    /// <summary>
    /// The document read after a save or an undo with <paramref name="carry"/>'s layers back on it; null when it carries none. Props
    /// it carries no motion for stay as read: a reopened prop keeps the base its file gave it.
    /// </summary>
    internal static TimelineDocument? WithCarried(TimelineDocument read, CarriedLayers carry) =>
        carry.Motion.IsEmpty && carry.Props == null ? null
        : StrokeHits.Relink(PropMotions.Prune(read with
        {
            Motion = carry.Motion, PropMotion = carry.Props ?? read.PropMotion, NextMotionKey = Math.Max(read.NextMotionKey, carry.NextKey),
        }), carry.StrokeHits);

    /// <summary>
    /// Whether a save of <paramref name="document"/> keeps anything for the clip read back: layers of the character or of a prop, or
    /// a motion kept from an earlier save whose layers are gone now.
    /// </summary>
    internal static bool CarriesOverSave(AnimationTimelineSource loaded, TimelineDocument document) =>
        !document.Motion.IsEmpty || document.PropsLayered || loaded.MotionTarget.BaseMotion != null;

    /// <summary>
    /// Draws the save row under the lanes: one warning line when something blocks or concerns the save, then Skeleton (body
    /// clips only), and on the right Save, Undo last save and the running job or the result. When the row has no room beside
    /// Skeleton, the right group moves to a line of its own. Save opens the save popup, which holds where the save goes.
    /// In a prop's view <paramref name="propLine"/> stands where Skeleton is, and Undo last save is left to the clip's own row:
    /// the prop is saved with its clip, by the same Save.
    /// </summary>
    public void Draw(TimelineEditor current, AnimationTimelineSource loaded, string? propLine = null)
    {
        var doc = current.Document;
        var clip = session.Fresh(loaded).Clip;
        // Only a face goes into a library; the choice is every workspace's, so only the shown one's clip changes it.
        if (settings.Destination == AnimationDestination.Library && doc.Face == null && shown())
            settings.Destination = AnimationDestination.NewMod;
        ImGui.Separator();

        texts.Refresh(doc);
        // An expression's own timeline and a face keep their own skeleton: no repair or rebuild.
        var skeleton = !loaded.Standalone && doc.Face == null;
        var repair = skeleton ? RepairTarget : null;
        var inPlace = settings.Destination == AnimationDestination.InPlace;
        // A face session writes the face's file, not the expression's timeline it was opened from, unless that changes too.
        canReplace = CanReplace(session.Fresh(loaded), doc);
        var problem = ClipProblem(loaded, doc, inPlace);
        var (warning, colour) = problem != null ? (problem, Theme.Warning)
            : saveError != null ? (saveError, Theme.Error)
            : saveMessage == AnimationEditService.SavedSkeletonTooSmall ? (saveMessage, Theme.Warning)
            : (texts.PastEndWarning ?? texts.LayerBonesWarning ?? texts.LinkBakeWarning(!doc.Motion.IsEmpty && DropsLayers(doc, repair)) ??
               texts.LinkOffWarning ?? MissingCopyWarning(doc) ?? LeftOutWarning(clip, doc, repair) ?? PastPlayedWarning(doc), Theme.Warning);
        if (warning != null)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(colour, "⚠ " + warning);
        }

        var rightWidth = saveGroupWidth > 0 ? saveGroupWidth
            : ImGui.CalcTextSize("Save").X + ImGui.CalcTextSize("Undo last save").X + ImGui.GetStyle().FramePadding.X * 4 + Theme.Scaled(16);
        var right = ImGui.GetContentRegionMax().X - rightWidth;
        // What comes before Save on its line: Skeleton, or in a prop's view its line.
        var leads = skeleton || propLine != null;
        if (leads)
        {
            if (propLine != null)
            {
                // Skeleton isn't drawn here, yet its choice still follows the match, as its own draw keeps it (DrawRepairChoice).
                if (skeleton && session.Rebuild is { } rebuild)
                    session.Rebuild = AnimationBones.CurrentRebuild(clip, loaded.FileModel, rebuild, loaded.HoldsOthers);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Muted, propLine);
            }
            else
                // A rebuild for another race keeps the edits open (AnimationBakeRules.RebuildKeepsEdits): only a repair bakes them in.
                DrawRepairChoice(loaded, AnimationBakeRules.BakeInNote(doc, session.Rebuild?.Model != null ? null : RepairTarget));
            // Save and what follows keep to the right, on a line of their own when the row has no room for them beside Skeleton;
            // some room to spare before they come back up, so a status a few letters longer doesn't make them jump.
            var room = right - (ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X) - Theme.Scaled(16);
            saveBelow = saveBelow ? room < Theme.Scaled(24) : room < 0;
        }
        // Without Skeleton nothing comes before Save on its line.
        if (leads && !saveBelow)
            ImGui.SameLine(Math.Max(right, ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + Theme.Scaled(16)));
        else
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right));
        var groupStart = ImGui.GetCursorScreenPos().X;
        // The popup says what blocks the save where it goes; Save here only waits for what blocks every destination.
        var missing = (inPlace ? ClipProblem(loaded, doc, false) : problem) ?? SaveWaits(current);
        using (ImRaii.Disabled(missing != null))
        {
            if (ImGui.Button("Save"))
                SaveEveryActor!();
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.FooterSave);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(missing ?? "Choose where to save.");
        // In the popup the questions show under this actor's row, or under its settings (DrawBatchQuestion).
        if (!InBatch)
        {
            soundSave.Draw();
            DrawLibraryAsk();
        }
        if (propLine == null)
        {
            ImGui.SameLine(0, Theme.Scaled(16));
            DrawUndoLastSave(current);
        }

        var service = session.Animations!;
        if (saveTask != null || pendingSaveId != null || undoPending || linksWait || libraryTask != null || service.Busy && !timelinePreview.Building)
        {
            ImGui.SameLine(0, Theme.Scaled(16));
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, linksWait ? "Reading the link"
                : saveTask != null || libraryTask != null && !service.Busy ? "Stopping the preview" : service.Status);
            // A save waiting for its stop's redraw has no job in the service yet: its own Cancel stops it before its edit starts.
            if (CanCancelSave)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton("Cancel"))
                    CancelSave();
            }
        }
        else if (saveMessage != null && saveMessage != AnimationEditService.SavedSkeletonTooSmall)
        {
            ImGui.SameLine(0, Theme.Scaled(16));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Success, saveMessage);
        }
        saveGroupWidth = ImGui.GetItemRectMax().X - groupStart;
    }

    /// <summary>
    /// The save popup's settings for this clip, one labelled line each: Save to (with the mod name for New mod), for Library the
    /// Library and Face name, else All races, with the race list (<paramref name="showRaces"/>: the popup shows no actor rows, which
    /// would hold it), and the option without sounds when a clip the popup saves adds one (<paramref name="addsSwitch"/>). The choices are
    /// every workspace's (<see cref="TimelineSaveSettings"/>). Framework thread, inside the popup.
    /// </summary>
    internal void DrawSaveSettings(bool showRaces, bool addsSwitch)
    {
        if (session.Source is not { } loaded || session.Editor?.Document is not { } doc)
            return;
        var column = ImGui.GetCursorPosX() + Theme.Scaled(110);
        DrawDestination(loaded, doc.Face != null, column);
        if (settings.Destination == AnimationDestination.Library)
            DrawLibrary(column, loaded, doc);
        else
        {
            DrawAllRaces(loaded, doc, showRaces);
            if (addsSwitch)
                DrawSilentTwin();
        }
    }

    /// <summary>Whether a save of the open clip adds an option without sounds (<see cref="AddsSwitch"/>).</summary>
    internal bool SaveAddsSwitch =>
        session.Source is { } loaded && session.Editor?.Document is { } doc && AddsSwitch(doc, loaded.Standalone, settings.Destination);

    /// <summary>
    /// The save popup's option without sounds, for clips whose save adds one (<see cref="SaveAddsSwitch"/>): unticked, the save adds none, and an In
    /// place save takes out the one the mod has. The choice is every workspace's, kept in the settings.
    /// </summary>
    private void DrawSilentTwin()
    {
        var on = SilentTwinWanted;
        ImGui.AlignTextToFramePadding();
        if (Lu.Checkbox("No sounds option##timeline-silent-twin", ref on))
            SetSilentTwinOn?.Invoke(on);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Adds an option without sounds or effects for the mod's Sounds and effects switch.\nUnticked, an In place save takes out the one the mod has.");
    }

    /// <summary>
    /// The faces and lips this clip's save copies (<see cref="SaveResourceRows.ExpressionCounts"/>, into the saved mod with
    /// <paramref name="intoMod"/>, its sets from your libraries <paramref name="ownPacks"/>, <see cref="OwnLibrarySets"/>); none without an open
    /// document or for a face session.
    /// </summary>
    internal (int Faces, int Lips) ExpressionCounts(bool intoMod = false, IReadOnlySet<string>? ownPacks = null) =>
        session.Editor?.Document is { Face: null } doc
            ? SaveResourceRows.ExpressionCounts(doc, session.Catalog.Data.ResidentMotions, intoMod, ownPacks) : (0, 0);

    /// <summary>
    /// The save popup's Expressions to row for a save to <paramref name="d"/> with <paramref name="counts"/> faces and lips (several
    /// actors' together), or null; on This mod or not as <paramref name="intoMod"/> says, else as the settings do.
    /// </summary>
    internal SaveResourceRow? ExpressionsRow(AnimationDestination d, (int Faces, int Lips) counts, bool? intoMod = null) =>
        SaveResourceRows.Expressions(d, intoMod ?? ExpressionsIntoMod?.Invoke() ?? true, session.ExpressionLibraryName(), counts.Faces, counts.Lips);

    /// <summary>Whether this clip's faces play from the expression library that plays as <paramref name="libraryPack"/> (<see cref="SaveResourceRows.PlaysFromLibrary"/>).</summary>
    internal bool ExpressionsPlayFrom(string? libraryPack) =>
        session.Editor?.Document is { Face: null } doc && SaveResourceRows.PlaysFromLibrary(doc, session.Catalog.Data.ResidentMotions, libraryPack);

    /// <summary>
    /// Where the save popup's Save puts this clip's copied expressions and lips (null: as the settings say), set by
    /// <see cref="SaveBatch"/> before each save as the line showed it.
    /// </summary>
    internal bool? SaveExpressionsIntoMod { get; set; }

    /// <summary>
    /// Whether the save popup's Save keeps this clip's faces and lip sync as last saved (the Expressions tick off), set by
    /// <see cref="SaveBatch"/> before each save; the save still builds them when <see cref="KeepExpressionsProblem"/> says so.
    /// </summary>
    internal bool SaveKeepsExpressions { get; set; }

    /// <summary>
    /// The expression library's pack as the save popup read it (null: not installed or not read), set by <see cref="SaveBatch"/> before
    /// each save for <see cref="KeepExpressionsProblem"/>.
    /// </summary>
    internal string? SaveLibraryPack { get; set; }

    // The face sets of the open clip from your libraries, read when the save popup opens (ReadOwnLibraryFaces), with the clip they were read for.
    private (string Clip, Task<OwnLibraryFaces> Read)? ownFaces;

    /// <summary>
    /// The save popup opened: reads which face sets the open clip's timeline names its collection gives for its face folder from one of your
    /// Instant Edit libraries, as its save reads them, and whether a save in place or into a new option of <paramref name="optionMod"/> leaves
    /// them there (<see cref="AnimationEditService.OwnLibraryFacesAsync"/>), off the framework thread. Nothing for a timeline that names no set.
    /// </summary>
    internal void ReadOwnLibraryFaces(string? optionMod)
    {
        ownFaces = null;
        if (session.Animations is not { } service || session.Source is not { } loaded || session.Editor?.Document is not { Face: null } doc ||
            session.CatalogKey is not { } key)
            return;
        var sets = new[] { doc.FacePack }
            .Concat(doc.Events.IsDefault ? [] : doc.Events.Where(ev => ev.Lane is TimelineLane.Expression or TimelineLane.LipSync).Select(ev => ev.Pack))
            .OfType<string>().Where(set => set.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sets.Length == 0)
            return;
        var log = session.Log;
        ownFaces = (TimelineSession.ClipKey(loaded), Task.Run(async () =>
        {
            try
            {
                return await service.OwnLibraryFacesAsync(loaded, key.RaceCode, key.Face, sets, optionMod);
            }
            catch (Exception e)
            {
                log.Warning(e, "Couldn't read which faces come from your expression libraries.");
                return new OwnLibraryFaces(new HashSet<string>(), false, optionMod, false);
            }
        }));
    }

    /// <summary>
    /// The face sets of the open clip a save to <paramref name="d"/> copies into the mod as from your libraries (<see cref="ReadOwnLibraryFaces"/>,
    /// <see cref="OwnLibraryFaces.For"/>), a new option's into <paramref name="optionMod"/> (null: the popup's, the mod read); null until read.
    /// </summary>
    internal IReadOnlySet<string>? OwnLibrarySets(AnimationDestination d, string? optionMod = null) =>
        ownFaces is { Read.IsCompletedSuccessfully: true } read && session.Source is { } shown && TimelineSession.ClipKey(shown) == read.Clip
            ? read.Read.Result.For(d, optionMod ?? read.Read.Result.OptionMod) : null;

    /// <summary>The read of <see cref="ReadOwnLibraryFaces"/> still runs: the save popup's Save waits for it.</summary>
    internal bool OwnLibraryFacesReading => ownFaces is { Read.IsCompleted: false };

    /// <summary>
    /// Why this clip's save to <paramref name="d"/> builds its faces and lips again (<see cref="SaveResourceRows.KeepExpressionsProblem"/>), with
    /// the expression library playing as <paramref name="libraryPack"/> and the clip's faces from your libraries as read (<see cref="OwnLibrarySets"/>).
    /// </summary>
    internal string? KeepExpressionsProblem(AnimationDestination d, bool intoMod, string? libraryPack) =>
        session.Editor is { } editor
            ? SaveResourceRows.KeepExpressionsProblem(d, intoMod, editor.History.Saved, editor.Document, AllRacesOn, RacesBuilt,
                ExpressionCounts(intoMod, OwnLibrarySets(d)).Faces, KeptInLibrary(editor.History.Saved, libraryPack))
            : "No clip is open.";

    /// <summary>Whether the faces and lips <paramref name="saved"/> plays come from the expression library's pack, lips' pack included.</summary>
    private bool KeptInLibrary(TimelineDocument saved, string? libraryPack) =>
        SaveResourceRows.PlaysFromLibrary(saved, session.Catalog.Data.ResidentMotions, libraryPack) &&
        (string.IsNullOrEmpty(saved.FacePack) || string.Equals(saved.FacePack, libraryPack, StringComparison.OrdinalIgnoreCase));

    // The clip whose last save built its faces and lips for every race, with the races it left out then (racesBuiltFor), and what the
    // running save builds (null: it keeps them, or makes none).
    private (string Clip, string Skipped)? racesBuiltFor;
    private (string Clip, bool Races, string Skipped)? jobBuilds;

    private string SkippedKey() => string.Join(',', skippedRaces.Order());

    /// <summary>Whether the open clip's last save built its faces and lips for every race it would now (<see cref="racesBuiltFor"/>).</summary>
    private bool RacesBuilt => session.Source is { } open && racesBuiltFor == (TimelineSession.ClipKey(open), SkippedKey());

    /// <summary>
    /// The save popup's Expressions to line, under the settings: a tick (<paramref name="build"/>; unticked, the faces and lips stay as
    /// last saved, which <paramref name="buildPicked"/> hears; ticked and greyed while <paramref name="keepProblem"/> says why not), the
    /// choice (This mod, or the expression library) as <paramref name="intoMod"/> shows it, and the muted count. A choice made here is every
    /// workspace's, kept in the settings, and <paramref name="picked"/> hears it. Framework thread, inside the popup.
    /// </summary>
    internal void DrawExpressionsTo(SaveResourceRow row, bool intoMod, Action<bool> picked, bool build, string? keepProblem, Action<bool> buildPicked)
    {
        var start = ImGui.GetCursorPosX();
        var ticked = build || keepProblem != null;
        using (ImRaii.Disabled(keepProblem != null))
        {
            if (Lu.Checkbox("##timeline-expressions-build", ref ticked) && keepProblem == null)
                buildPicked(ticked);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(keepProblem ?? (ticked ? "Rebuilds faces and lip sync." : "Keeps faces and lip sync as last saved."));
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        var column = Math.Max(start + Theme.Scaled(110), ImGui.GetCursorPosX() + ImGui.CalcTextSize(row.Label).X + Theme.Gap);
        SettingsLabel(row.Label, column);
        using var kept = ImRaii.Disabled(!ticked);
        var library = session.ExpressionLibraryName();
        void Pick(bool choice)
        {
            picked(choice);
            SetExpressionsIntoMod?.Invoke(choice);
        }
        var widest = Math.Max(ImGui.CalcTextSize("This mod").X, ImGui.CalcTextSize(library).X);
        ImGui.SetNextItemWidth(widest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight());
        using (var combo = ImRaii.Combo("##timeline-expressions-to", row.Value))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable("This mod", intoMod) && !intoMod)
                    Pick(true);
                if (ImGui.Selectable(library, !intoMod) && intoMod)
                    Pick(false);
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0 && LinkUi.ComboWheel.Pick([true, false], intoMod, steps) is var wheeled && wheeled != intoMod)
                Pick(wheeled);
        }
        if (row.Tooltip != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(row.Tooltip);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, ticked ? row.Count : "Kept as last saved");
    }

    /// <summary>The mod the open clip comes from, or null: library files it holds are this mod's (<see cref="TimelineLibraryCopies.Wanted"/>).</summary>
    internal string? OwnMod => session.Source?.Resource.ModDirectory;

    /// <summary>
    /// The sounds or effects (<paramref name="kind"/>) this clip's save to <paramref name="d"/> writes: the new ones (<see cref="TimelineLibraries.Unsaved"/>;
    /// In place, not those an earlier In place save wrote there), each by its file name and the library it goes into by the name the pickers
    /// show (null: this mod); then, when <paramref name="copyKinds"/> (the kinds the save copies, <see cref="TimelineLibraryCopies.Kinds"/>)
    /// holds the kind, the library files it copies into this mod (<see cref="TimelineLibraryCopies.WantedFrom"/>, of the libraries as the
    /// save reads them). None without an open document. Every frame while the popup shows: no file is read, and the name isn't hashed
    /// (<see cref="TimelineLibraries.FileName"/>).
    /// </summary>
    internal IReadOnlyList<PendingFile> PendingFiles(TimelineAddKind kind, AnimationDestination d, IReadOnlySet<TimelineAddKind> copyKinds)
    {
        if (session.Editor?.Document is not { } doc)
            return [];
        var own = OwnMod;
        List<PendingFile> files = [.. TimelineLibraries.Unsaved(doc, session.Imports.Values, kind, d == AnimationDestination.InPlace ? own : null)
            .Select(import => new PendingFile(Path.GetFileName(import.GamePath),
                import.Library is { } library ? PickerLibraryName?.Invoke(library) ?? LibraryName(library) : null, import.Library))];
        if (d != AnimationDestination.Library && copyKinds.Contains(kind))
            files.AddRange(TimelineLibraryCopies.WantedFrom(doc, Libraries, new HashSet<TimelineAddKind> { kind }, own, session.Imports, session.GameFileExists)
                .Select(source => new PendingFile(Path.GetFileName(source.GamePath), null, source.Library)));
        return files;
    }

    /// <summary>A settings line's label, then the line's control at <paramref name="column"/>.</summary>
    internal static void SettingsLabel(string label, float column)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, label);
        ImGui.SameLine(column);
    }

    /// <summary>A library's name (<see cref="TimelineLibraries.DisplayName"/>): Penumbra's once the mod list is in, else the settings', else its folder.</summary>
    private string LibraryName(string modDirectory) =>
        TimelineLibraries.DisplayName(modNames?.GetValueOrDefault(modDirectory), StoredLibraryName?.Invoke(modDirectory), modDirectory);

    /// <summary>
    /// "Save to" with its choice, New mod, In place or New option, and Library for a <paramref name="face"/>; its tooltip says
    /// when a new mod takes the loop's startup along, or the startup's loop. New mod's name follows it on its line.
    /// </summary>
    private void DrawDestination(AnimationTimelineSource loaded, bool face, float column)
    {
        var destinations = LibrarySaveRules.Destinations(face);
        SettingsLabel("Save to", column);
        // As wide as the longest choice of any clip, so it keeps its width from a body clip to a face.
        var widest = LibrarySaveRules.Destinations(true).Max(place => ImGui.CalcTextSize(LibrarySaveRules.Name(place)).X);
        var comboWidth = widest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight();
        // The guided tours mark the choice with the name after it; taken here, as an open combo's list is the window drawing after it.
        var tourAt = ImGui.GetCursorScreenPos();
        ImGui.SetNextItemWidth(comboWidth);
        using (var combo = ImRaii.Combo("##timeline-save-to", LibrarySaveRules.Name(settings.Destination)))
        {
            if (combo.Success)
            {
                foreach (var place in destinations)
                {
                    if (ImGui.Selectable(LibrarySaveRules.Name(place), settings.Destination == place))
                        settings.Destination = place;
                    if (place == AnimationDestination.NewOption && ImGui.IsItemHovered())
                        ImGui.SetTooltip("Save into a new option in the mod it comes from.");
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                settings.Destination = LinkUi.ComboWheel.Pick(destinations, settings.Destination, steps);
        }
        var choices = face ? "Save into a new mod, the mod it comes from, a new option in that mod, or an expression library."
            : "Save into a new mod, the mod it comes from, or a new option in that mod.";
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(AnimationBakeRules.CompanionClip(loaded.Capture, loaded.Startup, loaded.Resource, settings.Destination) != null
                ? choices + "\n" + AnimationBakeRules.CompanionNote(loaded.Startup)
                : choices);
        if (settings.Destination != AnimationDestination.NewMod)
        {
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.SaveDestination, tourAt, tourAt + new System.Numerics.Vector2(comboWidth, ImGui.GetFrameHeight()));
            return;
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        if (ImGui.InputTextWithHint("##timeline-mod-name", "Mod name", ref settings.ModName, 128))
            settings.ModName = PathRules.PlainDashes(settings.ModName);
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.SaveDestination, tourAt, ImGui.GetItemRectMax());
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The new mod's name.");
    }

    /// <summary>
    /// Save to Library's own lines: Library (your expression libraries, then New library with a name field), Face name and All races; Use on this event
    /// for a face opened from one, and Use for with its expression.
    /// </summary>
    private void DrawLibrary(float column, AnimationTimelineSource loaded, TimelineDocument doc)
    {
        var list = libraries ?? [];
        var chosen = LibrarySaveRules.Choice([.. list.Select(l => l.ModDirectory)], libraryChoice);
        SettingsLabel("Library", column);
        ImGui.SetNextItemWidth(Theme.Scaled(150));
        using (var combo = ImRaii.Combo("##timeline-library", chosen.Length == 0 ? "New library" : list.First(l => l.ModDirectory == chosen).Marker.Name))
        {
            if (combo.Success)
            {
                foreach (var library in list)
                    if (ImGui.Selectable(library.Marker.Name, chosen == library.ModDirectory))
                        libraryChoice = library.ModDirectory;
                if (list.Length > 0)
                    ImGui.Separator();
                if (ImGui.Selectable("New library", chosen.Length == 0))
                    libraryChoice = "";
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                libraryChoice = LinkUi.ComboWheel.Pick([.. list.Select(l => l.ModDirectory), ""], chosen, steps);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(libraries == null ? "Reading your libraries." : "Choose an expression library, or create a new one.");
        if (chosen.Length == 0)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.SetNextItemWidth(Theme.Scaled(130));
            if (ImGui.InputTextWithHint("##timeline-library-name", "Library name", ref newLibraryName, 64))
                newLibraryName = PathRules.PlainDashes(newLibraryName);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The new library's name.");
        }
        SettingsLabel("Face name", column);
        ImGui.SetNextItemWidth(Theme.Scaled(150));
        ImGui.InputTextWithHint("##timeline-face-name", "Name", ref faceStem, 32);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(LibrarySaveRules.Motion(faceStem) is { } motion ? $"The face's name in the library: {motion}." : "The face's name in the library.");
        // The same All races as every other Save to choice's.
        DrawAllRaces(loaded, doc, false);
        // A face opened from an animation's face event (Edit face): that event can play the saved face.
        if (EditedFrom?.Invoke() is { } origin)
        {
            ImGui.AlignTextToFramePadding();
            Lu.Checkbox("Use on this event##timeline-library-use", ref useOnEvent);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{origin.Label} at {origin.Start} plays it at its own length.");
        }
        DrawUseFor(loaded);
    }

    /// <summary>Use for: a tick and the expression that plays the saved face from a new mod, the one that plays the face opened first.</summary>
    private void DrawUseFor(AnimationTimelineSource loaded)
    {
        var choices = session.ExpressionChoices();
        var chosen = ChosenExpression(choices, loaded);
        ImGui.AlignTextToFramePadding();
        using (ImRaii.Disabled(chosen == null))
            Lu.Checkbox("Use for##timeline-library-use-for", ref useFor);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(choices.IsDefault ? "Reading the expressions." : chosen == null ? "No expression can play it." : $"{chosen.Name} plays it from a new mod.");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(150));
        using (ImRaii.Disabled(!useFor || chosen == null))
        using (var combo = ImRaii.Combo("##timeline-library-expression", chosen?.Name ?? ""))
        {
            if (combo.Success)
            {
                foreach (var choice in choices)
                    if (ImGui.Selectable($"{choice.Name}##{choice.Key}", choice == chosen))
                        useForKey = choice.Key;
            }
            else if (chosen != null && LinkUi.ComboWheel.Steps() is var steps and not 0)
                useForKey = LinkUi.ComboWheel.Pick([.. choices.Select(c => c.Key)], chosen.Key, steps);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && chosen != null)
            ImGui.SetTooltip("The expression that plays it.");
    }

    /// <summary>The expression Use for plays (<see cref="ExpressionUse.Chosen"/>): the one chosen, else the one that plays the face opened.</summary>
    private ExpressionChoice? ChosenExpression(ImmutableArray<ExpressionChoice> choices, AnimationTimelineSource loaded) =>
        ExpressionUse.Chosen(choices, useForKey, loaded.MotionTarget.Clip.Name);

    /// <summary>The library the next save goes into, or null for a new one; with its name either way.</summary>
    private (InstantEditLibrary? Library, string Name) ChosenLibrary()
    {
        var list = libraries ?? [];
        var chosen = LibrarySaveRules.Choice([.. list.Select(l => l.ModDirectory)], libraryChoice);
        if (chosen.Length == 0)
            return (null, newLibraryName.Trim());
        var library = list.First(l => l.ModDirectory == chosen);
        return (library, library.Marker.Name);
    }

    /// <summary>The save popup's Save tooltip for this face into a library: what goes into which library, under which name; null without a face.</summary>
    internal string? LibraryTooltip()
    {
        if (session.Editor?.Document is not { Face: not null } doc)
            return null;
        var (library, name) = ChosenLibrary();
        return LibrarySaveRules.Tooltip(AnimationEditService.FaceChanged(doc), name, library == null, LibrarySaveRules.Motion(faceStem) ?? faceStem, FaceRacesOn);
    }

    /// <summary>
    /// Why Save into a library waits (see <see cref="LibrarySaveRules.Missing"/>), or null. A new library's name is checked
    /// once per name, as the check looks at every race's face folders.
    /// </summary>
    private string? LibraryMissing(TimelineDocument doc, AnimationTimelineSource loaded)
    {
        var service = session.Animations!;
        var (library, name) = ChosenLibrary();
        string? newProblem = null;
        if (library == null && libraries is { } read)
        {
            if (newLibraryCheck is not { } check || check.Name != name || check.Libraries != read)
                newLibraryCheck = check = (name, read, service.NewLibraryProblem(name, read));
            newProblem = check.Problem;
        }
        var edited = AnimationEditService.FaceChanged(doc);
        // A new length is the face's own (baked into its entry); only the expression's events and face set stay behind.
        var opened = session.Fresh(loaded);
        var timelineChanged = opened.Face != null && opened.Document is { } before && (doc.Events != before.Events || doc.FacePack != before.FacePack);
        return LibrarySaveRules.Missing(timelineChanged, libraries != null, library == null, newProblem,
            LibrarySaveRules.FaceNameProblem(faceStem, loaded.MotionTarget.Clip.Name, edited, GameFaceNames()));
    }

    /// <summary>The faces the game has for the character's face, as the catalog lists them; null while it is being read.</summary>
    private IReadOnlySet<string>? GameFaceNames()
    {
        var data = session.Catalog.Data;
        if (data.Expressions.IsDefault || data.LipShapes.IsDefault)
            return null;
        if (gameFaces is not { } faces || faces.Data != data)
            gameFaces = faces = (data, data.Expressions.Concat(data.LipShapes).Select(item => item.Path).ToHashSet(StringComparer.Ordinal));
        return faces.Names;
    }

    /// <summary>
    /// Ends the preview, then saves the face into the chosen library: an edited face under its new name, an unedited one
    /// copied. The open clip stays as it is; only the library's file is written.
    /// </summary>
    private void StartLibrarySave(TimelineEditor current, AnimationTimelineSource loaded, bool races)
    {
        var (library, name) = ChosenLibrary();
        if (LibrarySaveRules.Motion(faceStem) is not { } motion)
        {
            saveError = "Enter a face name.";
            return;
        }
        // Save waits for the game's faces when they matter (LibrarySaveRules.FaceNameProblem): an unedited face under its own name needs none.
        // Use for goes with the save, also through a yes to replace a face of the same name.
        var expression = useFor && ChosenExpression(session.ExpressionChoices(), loaded) is { } use ? new ExpressionUseTarget(use.Key, use.Name) : null;
        var save = new FaceLibrarySave(session.Fresh(loaded), current.Document, new FaceCopyTarget(library, library == null ? name : null), motion,
            GameFaceNames() ?? new HashSet<string>(StringComparer.Ordinal), false, expression, AllRacesApplies(races, FaceRacesWhy(loaded)));
        saveError = null;
        saveMessage = null;
        KeepLive(loaded);
        timelinePreview.Stop();
        var redrawn = timelinePreview.StopRedraws;
        var modGone = timelinePreview.ModGone(take: true);
        var service = session.Animations!;
        librarySave = save;
        libraryFrom = (TimelineSession.ClipKey(loaded), EditedFrom?.Invoke());
        libraryTask = Task.Run(async () =>
        {
            await modGone();
            // The edit service starts jobs from the framework thread, where the observer it updates lives; once the stop's redraw
            // has ended (cell 14).
            return await await StartAfterRedraw(redrawn, () =>
            {
                timelinePreview.StopClip();
                return ownJobs.Took(service.Job, service.SaveFaceToLibraryAsync(save), service.Job);
            }, Task.FromCanceled<FaceCopyOutcome>(new CancellationToken(true)));
        });
    }

    /// <summary>
    /// Off the framework thread, once the preview's removal a save took has ended: <paramref name="start"/> (the save's stop of the playback and
    /// its edit) on the framework thread, after the rules' wait for the redraw that removal made to end (<paramref name="redrawn"/>,
    /// <see cref="TimelinePreview.SaveWaits"/>, cell 14), in the same framework call when nothing waits. Meanwhile the other workspaces' builds
    /// and saves treat the animation service as running this save's edit (<see cref="WaitsForBody"/>), so none takes it first. Cancelled during
    /// the wait (<see cref="CancelWait"/>), the save gives <paramref name="cancelled"/> instead of starting its edit.
    /// </summary>
    private async Task<T> StartAfterRedraw<T>(bool redrawn, Func<T> start, T cancelled)
    {
        Task<bool>? waiting = null;
        T started = default!;
        await session.Framework.RunOnFrameworkThread(() =>
        {
            var shown = timelinePreview.SaveWaits(redrawn);
            if (!shown.IsCompleted)
            {
                waiting = shown;
                // Until the edit starts, the other workspaces' builds and saves wait as behind a running edit (Review Focus 4).
                waitsForBody = true;
            }
            else
            {
                bodyGaveUp = shown.Result;
                started = start();
            }
        });
        if (waiting == null)
            return started;
        var gaveUp = await waiting;
        return await session.Framework.RunOnFrameworkThread(() =>
        {
            waitsForBody = false;
            bodyGaveUp = gaveUp;
            return waitCancelled ? cancelled : start();
        });
    }

    /// <summary>
    /// A save here waits for its stop's redraw to end, from the wait's start to the edit's (cell 14): the other workspaces' builds and saves treat
    /// the animation service as running an edit meanwhile, so they queue behind this save as behind its edit (Review Focus 4). Framework thread.
    /// </summary>
    internal bool WaitsForBody => waitsForBody;

    /// <summary>Cancel while the save waits for its stop's redraw: it doesn't start its edit (the service never had it) and says it was cancelled.</summary>
    private void CancelWait()
    {
        waitCancelled = true;
        timelinePreview.ReleaseSave();
    }

    /// <summary>Cancel can stop what runs here now: the service's job, or a save that waits for its stop's redraw or for a link track.</summary>
    internal bool CanCancelSave => linksWait || waitsForBody || session.Animations is { CanCancel: true } && saveTask == null;

    /// <summary>The save row's Cancel. A save waiting for a link track has started nothing yet, so it only stops waiting.</summary>
    internal void CancelSave()
    {
        if (linksWait)
        {
            linksWait = false;
            saveError = "The save was cancelled.";
        }
        else if (waitsForBody)
            CancelWait();
        else
            session.Animations?.Cancel();
    }

    /// <summary>Whether another workspace's save waits for its stop's redraw (<see cref="WaitsForBody"/>): Save waits for it as for a running edit.</summary>
    public Func<bool>? OtherSaveWaits { get; set; }

    /// <summary>Before a save ends the preview: Live on here comes back once the save ends (<see cref="LiveAfterSave"/>).</summary>
    private void KeepLive(AnimationTimelineSource loaded)
    {
        bodyGaveUp = false;
        waitCancelled = false;
        if (timelinePreview.LiveWanted)
            liveClip = TimelineSession.ClipKey(loaded);
    }

    /// <summary>A save into a library ended: its result, the question to replace a face of the same name, or why it failed.</summary>
    private void LibraryDone(Task<FaceCopyOutcome> task)
    {
        var save = librarySave;
        librarySave = null;
        if (task.IsCanceled)
        {
            saveError = "The save was cancelled.";
            return;
        }
        if (task.IsFaulted)
        {
            // The removal it took (every fault of a join's), or the save itself.
            saveError = TimelinePreview.FaultText(task.Exception);
            return;
        }
        var outcome = task.Result;
        // A library that has the face already needs no save: in Save every actor that counts as saved.
        batchSaved = outcome.Asks.IsEmpty || save == null;
        if (!outcome.Asks.IsEmpty && save != null)
            libraryAsk = (save, $"{outcome.LibraryName} has another face named {LibrarySaveRules.Stem(outcome.Asks[0])}. Replace it?");
        else if (outcome.JournalId is { } id)
        {
            lastSaveId = id;
            if (!InBatch)
                lastBatch = null;
            saveMessage = $"Saved into {outcome.LibraryName}.";
            // A new library is chosen from now on; the list is read again with it.
            if (save?.Target.Library == null && save?.Target.NewName is { } created)
                libraryChoice = created;
            libraries = null;
        }
        else
            saveMessage = $"{outcome.LibraryName} already has this face.";
        // All races: how many other faces got it; Use for: the expression's new mod, or why there is none. The library save stands either way.
        var (races, racesProblem) = LibrarySaveRules.Races(outcome.RaceFaces, outcome.RacesMissing);
        if (outcome.Asks.IsEmpty)
        {
            saveMessage = Joined(Joined(saveMessage, races), outcome.Expression);
            saveError = Joined(racesProblem, outcome.ExpressionError);
        }
        // The library holds the face now: the face session's edits count as saved, so Back goes, and the event it came from may play it.
        // Only while that face session is still open (Back can leave it during the save), opened from the same event; a cancelled Use for
        // leaves the face open.
        if (outcome.Asks.IsEmpty && save is { Document.Face: { } face } && libraryFrom is { } from && session.Source is { } open &&
            TimelineSession.ClipKey(open) == from.Clip)
        {
            if (session.Editor is { History: var edits })
                libraryMarks.Saved(edits, outcome.JournalId);
            libraryUse = new LibraryFaceUse(save.Name, outcome.Pack, face.Frames, outcome.LibraryName,
                LibrarySaveRules.OnEvent(useOnEvent, from.Origin != null && from.Origin == EditedFrom?.Invoke(), outcome), Joined(races, outcome.Expression),
                Joined(racesProblem, outcome.ExpressionError));
        }
    }

    /// <summary>The last save, into a library, was undone: the face it held is in no file any more, so its edits are unsaved again.</summary>
    private void LibrarySaveUndone()
    {
        if (lastSaveId is { } save)
            libraryMarks.Undone(session.Editor?.History, save);
    }

    /// <summary>The question when the library has another face of the save's name: replace it, or leave the library as it is.</summary>
    private void DrawLibraryAsk()
    {
        if (libraryAsk is not { } asking)
            return;
        if (!ImGui.IsPopupOpen(LibraryAskPopup))
            ImGui.OpenPopup(LibraryAskPopup);
        if (!ImGui.BeginPopupModal(LibraryAskPopup, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            return;
        try
        {
            ImGui.TextUnformatted(asking.Text);
            ImGui.Spacing();
            if (ImGui.Button("Replace"))
            {
                libraryAsk = null;
                ImGui.CloseCurrentPopup();
                librarySave = asking.Save with { Replace = true };
                libraryTask = ownJobs.Took(session.Animations!.Job, session.Animations!.SaveFaceToLibraryAsync(librarySave), session.Animations!.Job);
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                libraryAsk = null;
                ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    /// <summary>The warning line's entry for sounds and effects that play an Instant Edit copy no mod has (<see cref="TimelineWindowViews.MissingCopies"/>).</summary>
    private string? MissingCopyWarning(TimelineDocument doc)
    {
        var (sounds, effects) = TimelineWindowViews.MissingCopies(doc, session.Imports.ContainsKey,
            path => session.PathOrigin(path) is { IsCompletedSuccessfully: true } read ? read.Result.Origin == TimelinePathOrigin.Missing : null);
        return TimelineWindowViews.MissingCopyWarning(sounds, effects);
    }

    /// <summary>
    /// The warning line's entry for random sets whose rolls land on sounds past the 16 the game plays, so part of their plays are
    /// silent (<see cref="TimelineWindowViews.PastPlayedWarning"/>). Each file counts once, and only once it is read: nothing is read for this.
    /// </summary>
    private string? PastPlayedWarning(TimelineDocument doc)
    {
        var silent = new List<int>();
        foreach (var key in doc.Events.Select(TimelineSoundKey.Of).OfType<TimelineSoundKey>().Distinct())
            if (soundFiles.ShownIfRead(doc, key) is { Model: { } model } && key.Sound >= 0 && key.Sound < model.Sounds.Count &&
                ScdEdits.PastPlayedShare(model.Sounds[key.Sound]) is > 0 and var share)
                silent.Add(share);
        return TimelineWindowViews.PastPlayedWarning(silent);
    }

    /// <summary>
    /// The warning line's last entry: how many bones the animation moves that the repair or rebuild onto
    /// <paramref name="repair"/> leaves out of the save. Null without one, or when it keeps them all.
    /// </summary>
    private string? LeftOutWarning(AnimationClip clip, TimelineDocument doc, SkeletonStandard? repair)
    {
        if (repair is not { } standard || AnimationBones.Plan(clip, standard, doc.ExcludedBones, session.Rebuild?.Model) is not { Dropped.IsEmpty: false } plan)
            return null;
        var name = session.Rebuild?.Model is { } model ? AnimationBones.RebuildName(model, standard) : "Repair onto " + AnimationBones.StandardName(standard);
        return plan.Dropped.Length == 1 ? $"{name} leaves out 1 bone." : $"{name} leaves out {plan.Dropped.Length} bones.";
    }

    /// <summary>
    /// Why a face's save can't go in place: the face's file, and an expression's timeline when it changes too (<see cref="TimelineChanged"/>), must
    /// come from a mod (see <see cref="AnimationEditService.FaceInPlaceProblem"/>). Null when it can, and when no face is written.
    /// </summary>
    private string? FaceInPlaceProblem(AnimationTimelineSource loaded, TimelineDocument doc) =>
        AnimationEditService.FaceChanged(doc) ? AnimationEditService.FaceInPlaceProblem(session.Fresh(loaded), TimelineChanged(loaded, doc)) : null;

    /// <summary>
    /// Whether saving <paramref name="doc"/> can go in place: a changed face needs the face's file, and an expression's own
    /// timeline too when that changes as well (<see cref="AnimationEditService.FaceInPlaceProblem"/>); anything else needs
    /// the file it edits.
    /// </summary>
    internal static bool CanReplace(AnimationTimelineSource loaded, TimelineDocument? doc) =>
        doc != null && AnimationEditService.FaceChanged(doc)
            ? AnimationEditService.FaceInPlaceProblem(loaded, TimelineChanged(loaded, doc)) == null
            : AnimationResources.CanReplace(loaded.Resource);

    /// <summary>
    /// Whether saving <paramref name="doc"/>'s face writes its expression's own timeline as well: its events or face library
    /// changed, or the face's length, which retimes its face events.
    /// </summary>
    internal static bool TimelineChanged(AnimationTimelineSource loaded, TimelineDocument doc) =>
        loaded.Face != null && loaded.Document is { } opened &&
        (doc.Events != opened.Events || doc.FacePack != opened.FacePack || doc.Face is { LengthChanged: true });

    /// <summary>
    /// Why Save is unavailable now, shown on the button; null when it can run. <paramref name="batchPlace"/> is where Save every actor
    /// saves this clip: a copy (New mod, New option) takes an unedited clip as it is (ruling 8), so "Nothing changed" doesn't apply.
    /// </summary>
    private string? SaveMissing(TimelineEditor current, string? problem, AnimationDestination? batchPlace = null)
    {
        var library = (batchPlace ?? settings.Destination) == AnimationDestination.Library;
        if (problem != null)
            return problem;
        if (SaveWaits(current) is { } waits)
            return waits;
        // An unedited face can go into a library: it is copied there as it is; with All races on, into a mod for every race and face too.
        if (!library && batchPlace is not (AnimationDestination.NewMod or AnimationDestination.NewOption) &&
            !LibrarySaveRules.HasChange(current.Dirty, session.LinksUnsaved, RepairTarget != null, RacesAddCopies, FaceRacesOn))
            return "Nothing changed since the last save.";
        if ((batchPlace ?? settings.Destination) == AnimationDestination.NewMod && !ModPaths.IsSafeNewModName(settings.ModName.Trim()))
            return "Enter a valid mod name.";
        // A library takes the face's motion only, not the timeline's looks or sounds.
        if (library)
            return session.Source is { } loaded ? LibraryMissing(current.Document, loaded) : "Reading the timeline.";
        return effectLooks.LookMissing(current.Document) ?? soundFiles.SoundMissing(current.Document) ?? soundFiles.SoundCutMissing(current.Document);
    }

    /// <summary>Why Save has to wait: a save, a check, a question, an undo, a read, a drag or another job runs; null when none does.</summary>
    private string? SaveWaits(TimelineEditor current)
    {
        if (saveTask != null || pendingSaveId != null || linksWait || libraryTask != null || libraryAsk != null)
            return "Saving.";
        if (soundSave.Checking)
            return "Checking the mod.";
        if (soundSave.Asking)
            return "Answer the question about the sound first.";
        if (undoPending)
            return "Undoing the last save.";
        if (loading())
            return "Reading the timeline.";
        if (current.Gesture != TimelineGesture.None)
            return "Finish the drag first.";
        // A pasted expression mix takes the face's changes once they are read (LayerPanel.FillMixes); saved before, it moves nothing.
        if (current.Document.Motion.Any(layer => layer.Mix is { } mix && MotionExpressionMixes.Waiting(mix)) &&
            session.ExpressionFaces(start: false) is { IsCompleted: false })
            return "Reading the faces.";
        // A new or pasted mouth shapes layer takes the face's bases once read (LayerPanel.FillMouths), also a frame after the read lands;
        // a failed read no longer holds it.
        var mouthRead = session.MouthShapes(start: false);
        var mouthBases = mouthRead is { IsCompletedSuccessfully: true } landed ? landed.Result : null;
        if (current.Document.Motion.Any(layer => layer.Mouth is { } mouth &&
                                                 MouthShapesViews.Holds(mouth, ExpressionMixViews.State(mouthRead), mouthBases)))
            return "Reading the faces.";
        // Another workspace's save waiting for its stop's redraw counts as its edit running (cell 14, Review Focus 4).
        if (session.Animations!.Busy || OtherSaveWaits?.Invoke() == true)
            return "Another edit is running. Wait for it to finish.";
        return null;
    }

    /// <summary>
    /// What blocks saving <paramref name="doc"/> of <paramref name="loaded"/>, the warning line's problem: a clip that can't be edited, a
    /// motion change without the skeleton it was made for, bones; with <paramref name="inPlace"/> also a clip or face with no file of a mod.
    /// </summary>
    private string? ClipProblem(AnimationTimelineSource loaded, TimelineDocument doc, bool inPlace)
    {
        var fresh = session.Fresh(loaded);
        var repair = !loaded.Standalone && doc.Face == null ? RepairTarget : null;
        return (inPlace ? FaceInPlaceProblem(loaded, doc) : null)
            ?? TimelineWindowViews.SaveProblem(loaded.Document != null, loaded.ReadOnlyReason, inPlace, CanReplace(fresh, doc), doc.LengthChanged,
                fresh.Clip.Resolution, AnimationBakeRules.ChangesMotion(doc, repair))
            ?? (loaded.MotionTarget.Standalone ? null : TimelineWindowViews.BonesProblem(doc, fresh.Clip, session.EditingSkeleton(loaded), repair, session.Rebuild?.Model))
            ?? (doc.Face == null ? RaceLoads.SaveProblem(loaded, session.Rebuild?.Model) : null);
    }

    /// <summary>This clip's turn in Save every actor runs or waits for an answer.</summary>
    private bool InBatch => batchTurn is { Step: BatchStep.Running or BatchStep.Asking };

    /// <summary>
    /// This workspace's actor for Save every actor's popup (<paramref name="key"/>, named <paramref name="name"/>): its clip, mod and collection,
    /// and what blocks its save wherever it goes. Never "Nothing changed" or the mod name (ruling 8), nor In place's writable source, which
    /// the rows say themselves; a face under Library has why it can't go into the library chosen. Its game paths are those of
    /// <see cref="BatchPaths"/>, with its All races copies (the other half's too); for New option also whether its save adds attach overrides
    /// of its own, which raise the option above every mod. It counts as loading while its All races plan is read (<see cref="AskBatchRaces"/>,
    /// <see cref="PlanReading"/>). Null with no clip open.
    /// </summary>
    internal SaveBatchRules.BatchActor? BatchActor(WorkspaceKey key, string name)
    {
        if (session.Source is not { } loaded)
            return null;
        var resource = loaded.Resource;
        string[] edited = loaded.Face is { } face ? [resource.GamePath, face.Resource.GamePath] : [resource.GamePath];
        var clipName = Path.GetFileName(resource.GamePath);
        if (loaded.Document == null || session.Editor is not { } current)
            return new(key, name, clipName, null, null, loaded.Capture.CollectionId, false, loading(),
                loaded.ReadOnlyReason ?? "This timeline can't be edited.", BatchPaths(edited, [], [], null).Conflict, false);
        var doc = current.Document;
        var races = AllRacesOn;
        RaceCopyPlan[] plans = races ? [.. new[] { racePlan, racePlanHalf }.OfType<RaceCopyPlan>().Select(plan => RaceCopies.Without(plan, skippedRaces))] : [];
        var (paths, optionPaths) = BatchPaths(edited, plans, TimelineWindowViews.Used(doc, session.Imports.Values),
            AnimationBakeRules.CompanionClip(loaded.Capture, loaded.Startup, resource, AnimationDestination.NewOption));
        // New option goes into the clip's mod, any mod; In place needs a file of it the save can write (else "Not from a mod").
        var mod = settings.Destination != AnimationDestination.InPlace || CanReplace(session.Fresh(loaded), doc) ? resource.ModDirectory : null;
        // A library takes the face's motion only, not the timeline's looks or sounds.
        var problem = ClipProblem(loaded, doc, false) ?? (settings.Destination == AnimationDestination.Library
            ? doc.Face != null ? LibraryMissing(doc, loaded) : null
            : effectLooks.LookMissing(doc) ?? soundFiles.SoundMissing(doc) ?? soundFiles.SoundCutMissing(doc));
        return new(key, name, clipName, mod, mod == null ? null : resource.ModName ?? mod, loaded.Capture.CollectionId,
            LibrarySaveRules.HasChange(current.Dirty, session.LinksUnsaved, RepairTarget != null, RacesAddCopies, FaceRacesOn), loading() || PlanReading(races, racePlanTask), problem, paths, doc.Face != null,
            optionPaths, settings.Destination == AnimationDestination.NewOption && AddsAttachOverrides(loaded, doc), resource.GamePath, resource.RelativePath);
    }

    /// <summary>
    /// A Save every actor row's game paths, as Penumbra's conflict check compares them (<see cref="GamePathKey"/>). The shared collection
    /// warning compares the files the save makes itself (<see cref="SaveBatchRules.BatchActor.GamePaths"/>): <paramref name="edited"/> (the clip,
    /// and its face), the copies of its All races <paramref name="plans"/> and the files of the <paramref name="used"/> imports not from a
    /// library, which go into their libraries instead (see <see cref="StartSave"/>). The note on what a New option changes in a collection
    /// takes what activation reads for the option (<see cref="OptionActivation.OptionPaths"/>): those without the race copies, with the
    /// <paramref name="companion"/> half and the mod's own other race files, which come along unchanged.
    /// </summary>
    internal static (IReadOnlySet<string> Conflict, IReadOnlySet<string> Option) BatchPaths(IReadOnlyList<string> edited, IReadOnlyList<RaceCopyPlan> plans,
        IEnumerable<TimelineImport> used, string? companion)
    {
        var added = used.Where(import => import.Library == null).SelectMany(import => import.Files.Keys).ToArray();
        var copies = plans.SelectMany(plan => RaceCopies.CopyPaths(plan)).ToArray();
        var kept = plans.SelectMany(plan => RaceCopies.ManifestPaths(plan, AnimationDestination.NewOption));
        var conflict = edited.Concat(copies).Concat(added).Select(GamePathKey).ToHashSet(StringComparer.Ordinal);
        var option = OptionActivation.OptionPaths(edited.Concat(added).Concat(kept).Concat(companion == null ? [] : [companion])
            .Select(path => (path, false)).Concat(copies.Select(path => (path, true))));
        return (conflict, option);
    }

    /// <summary>Whether a row's All races plan is still being read, with All races on (<paramref name="races"/>): one that failed or was cancelled has ended.</summary>
    internal static bool PlanReading(bool races, Task? plan) => races && plan is { IsCompleted: false };

    /// <summary>
    /// Whether saving <paramref name="doc"/> adds attach overrides of its own (<see cref="AnimationEditService.AddsAttachOverrides"/>), worked out
    /// again only when the document, the clip or the rebuild changes.
    /// </summary>
    private bool AddsAttachOverrides(AnimationTimelineSource loaded, TimelineDocument doc)
    {
        var model = session.Rebuild?.Model;
        if (attachOverrides is { } known && ReferenceEquals(known.Doc, doc) && ReferenceEquals(known.Source, loaded) && known.Model == model)
            return known.Adds;
        // Not known yet (a prop not placed once) is asked again, as a preview may place it without changing the document.
        var adds = session.Animations?.AddsAttachOverrides(session.Fresh(loaded), doc, model);
        if (adds is { } sure)
            attachOverrides = (doc, loaded, model, sure);
        return adds ?? false;
    }

    /// <summary>
    /// Save every actor's popup is open: with All races on for this clip, the plan of its copies is asked for (the shown workspace's row asks
    /// as it draws), so its row knows the paths they map. Asked again only when the plan's inputs change.
    /// </summary>
    internal void AskBatchRaces()
    {
        if (AllRacesOn && session.Source is { } loaded && session.Editor?.Document is { } doc)
            AskRacePlan(loaded, doc);
    }

    /// <summary>The open clip's key (<see cref="TimelineSession.ClipKey"/>) and its file, for Save every actor's turns; null with none.</summary>
    internal (string Clip, string File)? BatchClip => session.Source is { } open ? (TimelineSession.ClipKey(open), open.Resource.ResolvedPath) : null;

    /// <summary>A game path as Penumbra's conflict check compares it.</summary>
    private static string GamePathKey(string gamePath) => PathRules.NormalizeGamePath(gamePath).ToLowerInvariant();

    /// <summary>
    /// Save every actor's turn for this clip: saves it to <paramref name="target"/> as part of <paramref name="batch"/>, through Save's own
    /// steps (the sound question, the link wait, the bake). Null once started; else why it waits (a read, a save or another job runs),
    /// and the batch asks again. A clip that is gone, isn't the one ticked (<paramref name="clip"/>, its <see cref="TimelineSession.ClipKey"/>)
    /// or can't be saved there ends its turn as failed, with why (<see cref="BatchState"/>).
    /// </summary>
    internal string? BatchStart(SaveBatchRun.Target target, Guid batch, string clip)
    {
        if (loading())
            return "Reading the timeline.";
        string? Fail(string why)
        {
            batchTurn = new(batch, target, BatchStep.Failed, why);
            saveError = why;
            return null;
        }
        if (session.Source is not { } loaded || session.Editor is not { } current)
            return Fail("The clip is closed.");
        if (TimelineSession.ClipKey(loaded) != clip)
            return Fail("The clip changed.");
        if (loaded.Document == null)
            return Fail(loaded.ReadOnlyReason ?? "This timeline can't be edited.");
        if (SaveWaits(current) is { } waits)
            return waits;
        batchSaved = false;
        batchModDirectory = null;
        saveError = null;
        saveMessage = null;
        if ((ClipProblem(loaded, current.Document, target.Place == AnimationDestination.InPlace) ?? SaveMissing(current, null, target.Place)) is { } missing)
            return Fail(missing);
        batchTurn = new(batch, target, BatchStep.Running);
        if (target.Place == AnimationDestination.Library)
        {
            // All races as it was when the batch's Save was pressed.
            StartLibrarySave(current, loaded, target.AllRaces);
            return null;
        }
        // All races as it was when the batch's Save was pressed, for every actor.
        saveChoice = (target.Place, target.ModName, target.AllRaces);
        soundSave.Begin(current, loaded, target.Place, () =>
        {
            if (session.Editor is { } editor && session.Source is { Document: not null } source)
                StartSave(editor, source);
            else
                saveError = "The clip is closed.";
        });
        return null;
    }

    /// <summary>
    /// This clip's turn in Save every actor: running with the job's status, asking (<see cref="DrawBatchQuestion"/>), saved, skipped, or
    /// failed with why; Waiting before it started.
    /// </summary>
    internal (BatchStep Step, string? Text) BatchState => batchTurn switch
    {
        null => (BatchStep.Waiting, null),
        { Step: BatchStep.Running } => (BatchStep.Running, linksWait ? "Reading the link" : soundSave.Checking ? "Checking the mod"
            : saveTask != null || libraryTask != null && session.Animations is { Busy: false } ? "Stopping the preview" : session.Animations?.Status),
        { } turn => (turn.Step, turn.Text),
    };

    /// <summary>This clip's turn runs a job the service can stop now, as the row's own Cancel would (the popup covers the row).</summary>
    internal bool CanCancelBatchSave => InBatch && CanCancelSave;

    /// <summary>The popup's Cancel during this clip's turn: stops its running job, which ends the turn as failed.</summary>
    internal void CancelBatchSave()
    {
        if (CanCancelBatchSave)
            CancelSave();
    }

    /// <summary>The mod folder this clip's batch save went into, once it saved: a new mod's, for the batch's later options.</summary>
    internal string? BatchModDirectory => batchModDirectory;

    /// <summary>
    /// Save every actor ended: this footer's turn is over, and when the batch saved anything its undo reaches (<paramref name="undoable"/>),
    /// Undo last save undoes the whole batch. A turn that saved where it can't (Library) undoes its own save, not an earlier batch.
    /// </summary>
    internal void BatchEnd(Guid batch, bool undoable)
    {
        if (batchTurn?.Batch != batch)
            return;
        var saved = batchTurn.Step == BatchStep.Saved;
        batchTurn = null;
        if (undoable)
            lastBatch = batch;
        else if (saved)
            lastBatch = null;
    }

    /// <summary>
    /// Under this actor's row of Save every actor's popup: the sound question or the library's, as buttons. Skip leaves this clip
    /// unsaved and the batch goes on.
    /// </summary>
    internal void DrawBatchQuestion()
    {
        if (batchTurn is not { Step: BatchStep.Asking } turn)
            return;
        if (soundSave.DrawInline())
        {
            batchTurn = turn with { Step = BatchStep.Skipped };
            return;
        }
        if (libraryAsk is not { } asking)
            return;
        ImGui.TextUnformatted(asking.Text);
        if (ImGui.SmallButton("Replace"))
        {
            libraryAsk = null;
            librarySave = asking.Save with { Replace = true };
            libraryTask = ownJobs.Took(session.Animations!.Job, session.Animations!.SaveFaceToLibraryAsync(librarySave), session.Animations!.Job);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Skip##library"))
        {
            libraryAsk = null;
            batchTurn = turn with { Step = BatchStep.Skipped };
        }
    }

    /// <summary>
    /// Every frame after the jobs' poll: this clip's batch turn follows its save. Asking while a question waits, running while anything of
    /// the save runs, then saved once its job worked, else failed with why (the save's error).
    /// </summary>
    private void FollowBatch()
    {
        if (batchTurn is not { Step: BatchStep.Running or BatchStep.Asking } turn)
            return;
        var asking = soundSave.Asking || libraryAsk != null;
        var going = Working || soundSave.Checking;
        batchTurn = asking ? turn with { Step = BatchStep.Asking }
            : going ? turn with { Step = BatchStep.Running }
            : batchSaved ? turn with { Step = BatchStep.Saved }
            : turn with { Step = BatchStep.Failed, Text = saveError ?? "The save stopped before starting." };
    }

    /// <summary>
    /// Ends the preview (Penumbra must resolve the clip's own file again before a commit checks it),
    /// then hands the document to the service. The editor stays read-only until the job ends.
    /// </summary>
    internal void StartSave(TimelineEditor current, AnimationTimelineSource loaded)
    {
        // A link track still building, or stroke hits not placed yet: the save waits for them, so the file holds what Live shows (see Poll).
        if (session.LinksBuilding || session.HitsWait())
        {
            linksWait = true;
            return;
        }
        // Save, Save every actor's turn (BatchStart) and scripts set the choice first; a start without one saves nothing.
        if (saveChoice.Name == null)
        {
            soundSave.SaveStarted();
            saveError = "Choose where to save, then save again.";
            return;
        }
        var document = current.Document;
        // Taken here, on the framework thread: the bake runs on a worker.
        var links = PreviewContent.LiveLinks(document, session.Links);
        var motionFrames = current.MotionFrames;
        var target = session.Fresh(loaded);
        var (place, name, races) = saveChoice;
        var repair = target.Standalone || document.Face != null ? null : RepairTarget;
        // The shared All races, switched on for another actor's clip, leaves out a clip that can't be saved for every race. A face's is its own:
        // every face folder, none of the body's race copies.
        var faceRaces = document.Face != null && AllRacesApplies(races, FaceRacesWhy(loaded));
        races = document.Face == null && AllRacesApplies(races, AllRacesWhy(loaded, document));
        var skip = races ? skippedRaces.ToHashSet() : null;
        // A single actor's new mod holds one option, named after the actor; Save every actor names each clip's option itself. A batch's
        // only turn is journaled as a save on its own (SaveBatchRun.Alone).
        var batch = InBatch ? batchTurn : null;
        var option = batch != null ? batch.Target.Option : OptionFor(place, name, OptionName);
        // Effect looks are saved as copies of their effects, packaged like imports. Sound changes and
        // pins go into copies too, or over the mod's own sound files where BeginSave allowed it.
        TimelineDocument saved;
        ImmutableDictionary<string, byte[]> added;
        ImmutableDictionary<string, string> beside;
        ImmutableDictionary<string, Func<byte[], byte[]>> rebuild;
        ImmutableDictionary<string, TimelineSoundReplacement> replaced;
        ImmutableDictionary<string, string> copied;
        ImmutableDictionary<string, string> cutSounds;
        ImmutableArray<TimelineLibraryFile> library;
        ImmutableDictionary<string, byte[]> lipSounds;
        ImmutableArray<LibrarySource> wanted;
        ImmutableDictionary<string, byte[]> overwritten;
        try
        {
            (saved, var used) = effectLooks.WithLooks(document);
            // A sound from a library no save has written yet takes its edits into the file the library gets.
            var route = TimelineLibraries.SoundRoute(soundSave.Route(place), session.Imports);
            var sounds = soundFiles.WithSoundCuts(soundFiles.WithSounds(saved, route), saved, soundFiles.SoundBytes);
            saved = sounds.Document;
            cutSounds = sounds.CutFrom;
            (replaced, var edited) = TimelineLibraries.IntoImports(sounds.InPlace, session.Imports);
            // Library sounds answered Everywhere are written over in their library.
            (replaced, var overwrites) = TimelineLibraries.Overwrites(replaced, soundSave.LibraryTargets, LibraryName);
            used = TimelineLibraries.WithEdited(used, edited);
            used.AddRange(sounds.Copies);
            jobLibraryEdited = edited;
            // Lips made from sounds follow the audio the save writes: taken here, as the bake runs on a worker.
            lipSounds = LipSyncLinks.LipSounds(saved, sounds.Copies, sounds.InPlace, soundFiles.SoundBytes);
            // The sounds copies were made from, as read from the collection (an import's own file isn't there yet).
            copied = sounds.Bases.Where(b => soundFiles.Resource(b.Key) != null)
                .ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
            // Two imports needing different files at one path are refused across the animation's and the libraries' alike.
            TimelineWindowViews.AddedFiles(saved, used);
            // Sounds and effects from your libraries go into them, once the bake has moved edited ones onto copies.
            var intoLibraries = TimelineLibraries.Saved(saved, used);
            library = TimelineLibraries.SaveFiles(intoLibraries, LibraryName).AddRange(overwrites);
            jobLibraryImports = [.. intoLibraries.Select(import => import.GamePath)];
            jobLibraryOverwrites = overwrites;
            var own = used.Where(import => import.Library == null).ToList();
            jobOwnImports = place == AnimationDestination.InPlace && loaded.Resource.ModDirectory is { Length: > 0 } mod
                ? (mod, [.. own.Select(import => import.GamePath)]) : null;
            // The library sounds and effects the events play as they are get copies in the saved mod, read on the worker below; a sound
            // written over in its library is copied as edited. A save into a library has none.
            wanted = place == AnimationDestination.Library ? []
                : TimelineLibraryCopies.WantedFrom(saved, Libraries, LibraryCopyKinds, loaded.Resource.ModDirectory, session.Imports, session.GameFileExists);
            overwritten = overwrites.ToImmutableDictionary(file => file.GamePath, file => file.Bytes, StringComparer.OrdinalIgnoreCase);
            added = TimelineWindowViews.AddedFiles(saved, own);
            beside = TimelineWindowViews.AddedBeside(saved, own);
            rebuild = TimelineWindowViews.AddedRebuild(saved, own);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            saveError = e.Message;
            return;
        }
        finally
        {
            soundSave.SaveStarted();
        }
        var service = session.Animations!;
        saveError = null;
        saveMessage = null;
        savePrints = MotionLinks.Prints(document.Motion, links);
        jobClip = TimelineSession.ClipKey(loaded);
        jobDestination = place;
        jobIntoOption = option is { Existing: true };
        saveRetimes = Retimes(document);
        // An All races save builds a file whose header names another race for its path's: it reads back as another race's, as any rebuild does.
        KeepMotionForSave(target, document, repair, races && document.Face == null && RaceCopies.HeaderDiffers(target.Resource.GamePath, target.FileModel));
        KeepLive(loaded);
        timelinePreview.Stop();
        var redrawn = timelinePreview.StopRedraws;
        var modGone = timelinePreview.ModGone(take: true);
        Func<string, byte[]?> game = path => session.Data.GetFile(path)?.Data;
        Func<string, bool> gameHas = session.GameFileExists;
        (string, string)? faces = session.CatalogKey is { } key ? (key.RaceCode, key.Face) : null;
        var facesIntoMod = SaveExpressionsIntoMod ?? ExpressionsIntoMod?.Invoke() ?? true;
        var silentTwin = SilentTwinWanted;
        // The Expressions tick off: faces and lips stay as last saved, where nothing about them changed since. Without the face folder the
        // save copies no face and makes no lips; the timeline plays them as it already does.
        if (SaveKeepsExpressions && SaveResourceRows.KeepExpressionsProblem(place, facesIntoMod, current.History.Saved, document, races, RacesBuilt,
                ExpressionCounts(facesIntoMod, OwnLibrarySets(place, option?.ModDirectory)).Faces, KeptInLibrary(current.History.Saved, SaveLibraryPack)) == null)
            faces = null;
        jobBuilds = faces == null ? null : (TimelineSession.ClipKey(loaded), races, SkippedKey());
        saveTask = Task.Run(async () =>
        {
            // The library files' copies are read here, off the framework thread: the saved document plays them, the open one stays as
            // it is, and lips follow their sounds onto them. A file that can't be read stops the save before it starts.
            TimelineLibraryCopies.Copied withCopies;
            try { withCopies = TimelineLibraryCopies.Into(saved, added, lipSounds, wanted, overwritten, gameHas); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                // Before the props are read: the save stops here, so their files aren't read for nothing.
                await modGone();
                return new SaveStart(null, e.Message);
            }
            var toSave = withCopies.Document;
            var lips = withCopies.LipSounds;
            // Props from other mods are saved as private copies of their snapshot, packaged like imports. Their files
            // (textures of several MB) are read here, off the framework thread; a file gone stops the save before it starts.
            (ImmutableDictionary<string, byte[]> Files, ImmutableDictionary<string, string> Aliases, string? Error) props;
            try { props = TimelineWindowViews.PropAdded(toSave, game); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                props = (ImmutableDictionary<string, byte[]>.Empty, ImmutableDictionary<string, string>.Empty, e.Message);
            }
            await modGone();
            if (props.Error != null)
                return new SaveStart(null, props.Error);
            var files = withCopies.Added.SetItems(props.Files);
            var aliases = props.Aliases;
            // The edit service starts jobs from the framework thread, where the observer it updates lives; once the stop's
            // redraw has ended (cell 14).
            return await StartAfterRedraw(redrawn, () =>
            {
                timelinePreview.StopClip();
                return new SaveStart(ownJobs.Took(service.Job, service.EditTimeline(target, toSave, place, name, files, beside, motionFrames, repair, rebuild,
                    replaced.IsEmpty ? null : replaced, copied.IsEmpty ? null : copied, cutSounds, aliases.IsEmpty ? null : aliases, links, races || faceRaces, skip, faces: faces,
                    libraryFiles: library.IsEmpty ? null : library, option: option, batch: batch is { Target.Alone: false } ? batch.Batch : null,
                    lipSounds: lips.IsEmpty ? null : lips, facesIntoMod: facesIntoMod, ownFiles: withCopies.Owned,
                    batchCollections: batch is { Target.Alone: false } ? batch.Target.Collections : null, silentTwin: silentTwin), service.Job), null);
            }, new SaveStart(null, "The save was cancelled."));
        });
    }

    /// <summary>How a save's start ended: the job's id (null when another job was running), or why it didn't start.</summary>
    private sealed record SaveStart(Guid? Id, string? Error);

    /// <summary>
    /// Every frame, also while another workspace shows: the mod's check of a save's sounds, the save's start and its result,
    /// an undo's result and the rebuild picked for you; then this clip's turn in Save every actor follows them.
    /// </summary>
    public void Poll()
    {
        // An undo claimed here (UndoingOpenClip, this row's Undo last save) has started by now, or wasn't.
        ownJobs.Settle(session.Animations?.Job ?? 0);
        PollJobs();
        FollowBatch();
    }

    private void PollJobs()
    {
        // All races is every workspace's: switched in another, or coming to apply to this clip, it changes the clip's rebuild too.
        if (racesFollowed != AllRacesOn)
            FollowAllRaces();
        PickRebuild();
        soundSave.Poll(error => saveError = error);
        if (session.Animations is not { } service)
            return;
        PollRaceCopies();
        // A library save that marked this face saved was undone elsewhere, as in the save history.
        if (!service.Busy)
            foreach (var save in libraryMarks.Saves)
                if (service.Recovery.Any(entry => entry.Id == save && entry.State == "Undone"))
                {
                    libraries = null;
                    libraryMarks.Undone(session.Editor?.History, save);
                }
        // Your libraries are read while a face session can save into one, and again after a save or an undo into one.
        if (libraries == null && librariesTask == null && session.Editor is { Document.Face: not null })
            librariesTask = service.InstantEditLibrariesAsync();
        if (librariesTask is { IsCompleted: true } read)
        {
            librariesTask = null;
            libraries = read.IsCompletedSuccessfully ? read.Result : [];
        }
        // Library names for the save, once a sound or effect from a library is added.
        if (modNames == null && modNamesTask == null && session.Imports.Values.Any(import => import.Library != null))
            modNamesTask = service.InstalledModsAsync();
        if (modNamesTask is { IsCompleted: true } names)
        {
            modNamesTask = null;
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (names.IsCompletedSuccessfully)
                foreach (var mod in names.Result)
                    found.TryAdd(mod.Directory, mod.Name);
            modNames = found;
        }
        if (libraryHeldTask is { IsCompleted: true } held)
        {
            libraryHeldTask = null;
            if (held.IsCompletedSuccessfully)
                TimelineLibraries.MarkHeld(session.Imports, held.Result);
        }
        if (libraryTask is { IsCompleted: true } library)
        {
            libraryTask = null;
            LibraryDone(library);
        }
        // A save waiting for a link track starts once the track is in, with the clip as it is then.
        if (linksWait && !session.LinksBuilding && !session.HitsWait())
        {
            linksWait = false;
            if (session.Editor is { } editor && session.Source is { Document: not null } source)
                StartSave(editor, source);
            else
                saveError = "The clip is closed.";
        }
        if (saveTask is { IsCompleted: true } task)
        {
            saveTask = null;
            if (task.IsFaulted || task.IsCanceled)
            {
                // The removal it took faulted (every fault of a join's), or its start did.
                saveError = "Could not stop the preview, so nothing was saved. " + TimelinePreview.FaultText(task.Exception);
                motionCarry = null;
            }
            else if (task.Result.Error is { } error)
            {
                saveError = error;
                motionCarry = null;
            }
            else if (task.Result.Id is { } id)
                pendingSaveId = id;
            else
            {
                saveError = "Another edit is running. Save again when it finishes.";
                motionCarry = null;
            }
        }
        // A save that never started, or whose result a later job replaced while the window was closed.
        if (pendingSaveId is { } stale && !service.Busy && service.LastResult?.Id != stale)
        {
            pendingSaveId = null;
            saveError = "Save result unknown. Check the History tab.";
            motionCarry = null;
            // It may have written its library files: those their libraries hold with the same bytes count as written. One with
            // sound edits stays pending, its edits still in the timeline: saving again writes the same bytes, which the library keeps.
            CheckLibraryImports([.. jobLibraryImports.Select(path => session.Imports.GetValueOrDefault(path)).OfType<TimelineImport>()]);
            libraries = null;
            jobLibraryImports = [];
            jobLibraryEdited = jobLibraryEdited.Clear();
            jobLibraryOverwrites = [];
            jobOwnImports = null;
        }
        var sameClip = session.Source != null && TimelineSession.ClipKey(session.Source) == jobClip;
        if (pendingSaveId is { } job && service.LastResult is { } result && result.Id == job)
        {
            pendingSaveId = null;
            // The library files are there now, whichever clip shows: later saves don't write them again (Undo keeps them).
            if (result.Success)
            {
                TimelineLibraries.MarkWritten(session.Imports, jobLibraryImports, jobLibraryEdited);
                TimelineLibraries.MarkOverwritten(session.Imports, jobLibraryOverwrites);
                // An In place save's own sounds and effects are in its mod now: a resave there doesn't count them as new.
                lastInMod = jobOwnImports is { } own ? (own.Mod, TimelineLibraries.MarkInMod(session.Imports, own.Paths, own.Mod)) : null;
                // A save can rewrite a library's marker (its lips' records): Save to Library reads your libraries again.
                libraries = null;
                // A save that built the faces and lips decides whether an All races save may keep them next; one that kept them doesn't.
                if (jobBuilds is { } builds)
                    racesBuiltFor = builds.Races ? (builds.Clip, builds.Skipped) : null;
                // Save every actor's later options go into the mod this one made; a save on its own forgets an earlier batch.
                (batchSaved, batchModDirectory) = (true, result.ModDirectory);
                if (!InBatch)
                    lastBatch = null;
            }
            jobLibraryImports = [];
            jobLibraryEdited = jobLibraryEdited.Clear();
            jobLibraryOverwrites = [];
            jobOwnImports = null;
            jobBuilds = null;
            // Save every actor's row says why it failed, whichever clip shows now.
            if (!result.Success && InBatch)
                saveError = result.Message;
            if (!sameClip)
                return;
            if (result.Success)
            {
                session.Editor?.MarkSaved();
                // The copies it made are old copies now, even when the clip's own file reads back the same.
                racePlanKey = null;
                // The link layers are saved as the partner was then: a partner that changes since makes the clip unsaved again.
                session.SavedPrints = savePrints;
                bakedClip = saveBakes ? jobClip : null;
                retimedClip = saveRetimes ? jobClip : null;
                lastSaveId = job;
                libraryMarks.Clear();
                // A rebuilt file's header names the character's race, so it offers no rebuild. A repaired one is
                // repaired again when it reads back as a smaller skeleton (see PickRebuild).
                session.Rebuild = null;
                rebuildAutomatic = false;
                saveMessage = SavedLine(result.Message, jobDestination == AnimationDestination.NewMod, jobDestination == AnimationDestination.NewOption, jobIntoOption);
                // A sound saved in place is another file now; read it again.
                reload(false);
            }
            else
            {
                saveError = result.Message;
                motionCarry = null;
            }
        }
        if (undoPending && !service.Busy)
        {
            undoPending = false;
            var libraryUndone = undoLibrary;
            undoLibrary = false;
            var leavesClip = undoLeavesClip;
            undoLeavesClip = false;
            if (libraryUndone)
                libraries = null;
            if (libraryUndone && !service.LastFailed)
                LibrarySaveUndone();
            // An undone All races save took its copies with it.
            racePlanKey = null;
            // An undo refused, failed or never started left the file as the save wrote it: the carried layers don't come on top of it,
            // and the editor gets back the layers it held, as saved.
            if (undoCarry is { } carried && carried.Journal.State != "Undone")
                motionCarry = carried.Held;
            undoCarry = null;
            // The own sounds and effects the undone save wrote into its mod count as new again; those an earlier save wrote stay.
            if (!service.LastFailed && !libraryUndone && lastInMod is { } marked)
            {
                TimelineLibraries.ClearInMod(session.Imports, marked.Mod, marked.Paths);
                lastInMod = null;
            }
            if (!sameClip)
                return;
            if (service.LastFailed)
                saveError = service.Status;
            else
            {
                saveMessage = "The last save was undone.";
                if (!leavesClip)
                {
                    session.BakedClip = null;
                    // The file is another save's now, whose links aren't known.
                    if (!libraryUndone)
                        session.SavedPrints = MotionLinks.NoPrints;
                }
            }
            // A library's undo, or a batch's that wrote nothing of this clip, leaves the open clip as it is.
            if (libraryUndone || leavesClip)
                return;
            // While this window edits layers on a motion of its own, or brings back layers baked onto one, a file that is
            // again what an earlier layered edit saved brings that edit's layers back as the saved state, so it matches the file.
            reload(motionBase?.Clip == TimelineSession.ClipKey(session.Source!) || motionCarry is { Unsaved: true } && bakedOnBase);
        }
    }

    /// <summary>
    /// The footer's line for a save that ended with <paramref name="message"/>: what it says when the skeleton is too small or
    /// every race was saved (with the races whose copy couldn't keep the penetration), else where it went (<paramref name="newMod"/>,
    /// <paramref name="newOption"/>, or an option the mod has, <paramref name="intoOption"/>); with the header note when the save set the
    /// header to the motion's race.
    /// </summary>
    internal static string SavedLine(string message, bool newMod, bool newOption = false, bool intoOption = false)
    {
        var note = RaceFit.NoteIn(message);
        var head = note == null ? message : message[..^note.Length].TrimEnd();
        var line = head == AnimationEditService.SavedSkeletonTooSmall || head.StartsWith(AnimationEditService.SavedForEveryRace, StringComparison.Ordinal) ? head
            : newMod ? "Saved into a new mod." : newOption && intoOption ? "Saved into the option." : newOption ? "Saved into a new option." : "Saved.";
        // A face saved for every race whose other faces all got none says so.
        if (line != head && head.Contains(ExpressionUse.FacelessText, StringComparison.Ordinal))
            line += " " + ExpressionUse.FacelessText;
        return note == null ? line : line + " " + note;
    }

    /// <summary>
    /// Every frame, before Live: once per file, when its match is in, a clip borrowed from another race is rebuilt for
    /// the character's, and a file a save repaired onto a standard of its own race is repaired onto it again, as it may
    /// read back as a smaller one (see <see cref="AnimationEditService.SavedRepair"/>). A rebuild picked that way whose
    /// motion can't be read on the target goes back to Keep its own.
    /// </summary>
    private void PickRebuild()
    {
        // A save, an undo or a read runs: the file the decision is for comes once it ends.
        if (session.Source is not { Document: not null, Standalone: false } loaded || Working || loading())
            return;
        var fresh = session.Fresh(loaded);
        // By the file's hash too: a save reads the clip back as another file, decided again. So is one read as another race once its match came.
        var key = TimelineSession.ClipKey(loaded) + "|" + loaded.Resource.Hash + "|" + loaded.FileModel;
        if (rebuildDecided != key && fresh.Clip.Resolution is { State: SkeletonResolutionState.Matched } resolution)
        {
            rebuildDecided = key;
            // A rebuild picked for the header's race may not fit the race the clip is read as now.
            if (session.Rebuild is { } had)
            {
                session.Rebuild = AnimationBones.CurrentRebuild(fresh.Clip, loaded.FileModel, had, loaded.HoldsOthers);
                if (session.Rebuild == null)
                    rebuildAutomatic = false;
            }
            // Keep its own picked by hand stays over a save and a read, and when the clip it was last picked for opens again: nothing is picked for it.
            // Not onto another race's motion (Load as different race), which saves only rebuilt for the character's race.
            var own = loaded.LoadedAs is not { DonorPath: not null } &&
                      (ownChosen == TimelineSession.ClipKey(loaded) || session.KeepOwnFor == TimelineSession.ClipKey(loaded));
            // All races builds each file for the race in its path, so the character's race gets no rebuild of its own.
            if (!own && !AllRacesOn && AnimationBones.AutomaticRebuild(fresh.Clip, loaded.FileModel, session.Editor?.Document.ExcludedBones ?? [], loaded.HoldsOthers) is { } rebuild)
            {
                session.Rebuild = rebuild;
                rebuildAutomatic = true;
                rebuildFailed = null;
            }
            else if (!own && session.Rebuild == null && session.Animations is { } service && AnimationEditService.SavedRepair(service.Recovery, loaded) is { } saved &&
                     AnimationBones.Standard(fresh.Clip, saved) is { } target && target.Skeleton.Fingerprint != resolution.Selected?.Skeleton.Fingerprint)
                session.Rebuild = new(null, target);
            // Kept edits (a save state, an autosave) come back on the skeleton they were made on.
            if (keptRebuild is { } kept && AnimationBones.Standard(fresh.Clip, kept.Standard, kept.Model) is { } chosen)
            {
                session.Rebuild = new(kept.Model, chosen);
                rebuildAutomatic = false;
                rebuildFailed = null;
            }
            keptRebuild = null;
        }
        if (rebuildAutomatic && session.Rebuild is { Model: { } picked } && decode.FailedFor(loaded))
        {
            rebuildFailed = AnimationBones.RebuildFailedNote(picked, decode.Error!);
            session.Rebuild = null;
            rebuildAutomatic = false;
        }
    }

    /// <summary>
    /// Before a save: keeps the motion the layers apply to, and the layers themselves, so the clip read
    /// back after the save goes on editing them rather than stacking them on the saved result. Cuts, a
    /// new length, bones left out or a repair read the saved file back as it is instead (see
    /// <see cref="AnimationBakeRules.KeepsLayersOverSave"/>); Edit again brings cuts and layers back.
    /// </summary>
    private void KeepMotionForSave(AnimationTimelineSource loaded, TimelineDocument document, SkeletonStandard? repair, bool rebuilt)
    {
        var clip = TimelineSession.ClipKey(loaded);
        saveBakes = false;
        if (rebuilt || DropsLayers(document, repair))
        {
            saveBakes = !document.Motion.IsEmpty;
            // An undo of a bake onto an earlier edit's base reads that edit back, so its layers come back with these.
            bakedOnBase = loaded.MotionTarget.BaseMotion != null && document.Replacement == null;
            motionBase = null;
            propBases = null;
            motionCarry = null;
            return;
        }
        // Before the early out below: a save without prop layers lets go of bases an earlier save kept.
        propBases = KeptProps(loaded, document) is { } bases ? (clip, bases) : null;
        if (!CarriesOverSave(loaded, document))
        {
            // Layers an earlier save's failed read back left waiting: this save is without them.
            motionCarry = null;
            return;
        }
        if (motionBase?.Clip != clip)
            motionBase = KeptMotion(loaded);
        motionCarry = Carry(clip, document, false);
    }

    /// <summary>
    /// The saved prop motion a save of <paramref name="document"/> keeps for the clip read back: <paramref name="loaded"/>'s, while a
    /// prop has layers, so they go on applying to it. Null without prop layers: the clip read back then gives each prop the base
    /// its saved file has, as the save's journal sees it.
    /// </summary>
    internal static ImmutableDictionary<ushort, PropBaseFile>? KeptProps(AnimationTimelineSource loaded, TimelineDocument document) =>
        document.PropsLayered ? loaded.PropBases : null;

    /// <summary>
    /// Whether saving <paramref name="document"/> with <paramref name="repair"/> reads the saved file back without its layers: they
    /// are baked in (<see cref="AnimationBakeRules.KeepsLayersOverSave"/>), or a motion from Blender is saved without layers, which
    /// is the saved file's own motion. What <see cref="KeepMotionForSave"/> and the footer's bake-in line decide by.
    /// </summary>
    internal static bool DropsLayers(TimelineDocument document, SkeletonStandard? repair) =>
        !AnimationBakeRules.KeepsLayersOverSave(document, repair) || document.Replacement != null && document.Motion.IsEmpty && !document.PropsLayered;

    /// <summary>Whether saving <paramref name="document"/> changes its clip's timing: its motion is cut or plays at a new length.</summary>
    internal static bool Retimes(TimelineDocument document) => document.Cut || document.Stretched;

    /// <summary>
    /// <see cref="TimelineSession.BakedClip"/> once <paramref name="loaded"/> is read: the clip whose save just baked the layers in
    /// (<paramref name="baked"/>) while it reads back without them, so the others' links keep following its last edit; else, for the
    /// same clip, the one kept (<paramref name="kept"/>), unless Edit again opened it or a save cut or stretched it
    /// (<paramref name="retimed"/>): the frozen track no longer matches its timing.
    /// </summary>
    internal static string? BakedAfterRead(string? kept, string? baked, bool retimed, AnimationTimelineSource loaded, bool sameClip, bool editAgain) =>
        baked == TimelineSession.ClipKey(loaded) && loaded.Document is { Motion.IsEmpty: true } ? baked
        : sameClip && !editAgain && !retimed ? kept : null;

    /// <summary> The clip as read, with the base its layers apply to while this window has saved layers into it. </summary>
    public AnimationTimelineSource WithMotionBase(AnimationTimelineSource loaded)
    {
        // Another race's motion (Load as different race) is its own base, read from that race's file.
        if (loaded.Document == null || loaded.LoadedAs is { DonorPath: not null })
            return loaded;
        var props = propBases is { } held && held.Clip == TimelineSession.ClipKey(loaded) ? held.Bases : null;
        if (motionBase is { } kept && kept.Clip == TimelineSession.ClipKey(loaded))
            loaded = WithKeptMotion(loaded, kept, props);
        return props == null ? loaded : loaded with { PropBases = props };
    }

    /// <summary>
    /// The motion <paramref name="loaded"/>'s layers apply to, kept over a save: its base, else its file as read. An
    /// expression's are its face's (<see cref="AnimationTimelineSource.MotionTarget"/>).
    /// </summary>
    internal static (string Clip, byte[] Bytes, string Fingerprint, string Hash) KeptMotion(AnimationTimelineSource loaded)
    {
        var clip = TimelineSession.ClipKey(loaded);
        var motion = loaded.MotionTarget;
        return motion.BaseMotion is { } kept
            ? (clip, kept, motion.BaseFingerprint ?? string.Empty, motion.BaseHash ?? AnimationPap.Hash(kept))
            : (clip, motion.Pap, motion.FileFingerprint, motion.Resource.Hash);
    }

    /// <summary>
    /// <paramref name="loaded"/>, read again after a save, with <paramref name="kept"/> (<see cref="KeptMotion"/>) as the base its
    /// layers apply to; back at that motion, as after undoing the first save, the file's own motion is the base again.
    /// An expression's base goes onto its face. With <paramref name="keptProps"/> (the props' saved motion kept with it, while a prop
    /// has layers) the mod is back at the kept state only when its prop files are the kept ones too: a save of prop layers alone leaves
    /// the clip's own file as it was, and the base then stays, so kept edits find that save again after a restart.
    /// </summary>
    internal static AnimationTimelineSource WithKeptMotion(AnimationTimelineSource loaded, (string Clip, byte[] Bytes, string Fingerprint, string Hash) kept,
        ImmutableDictionary<ushort, PropBaseFile>? keptProps = null) =>
        kept.Hash == loaded.MotionTarget.Resource.Hash && (keptProps == null || SameProps(loaded.PropFileHashes, keptProps))
            ? loaded.WithMotionTarget(motion => motion with { BaseMotion = null, BaseFingerprint = null, BaseHash = null })
            : loaded.WithMotionTarget(motion => motion with { BaseMotion = kept.Bytes, BaseFingerprint = kept.Fingerprint, BaseHash = kept.Hash });

    /// <summary>Whether the mod's prop files as read (<paramref name="read"/>, by slot set) are exactly the <paramref name="kept"/> ones.</summary>
    internal static bool SameProps(ImmutableDictionary<ushort, string> read, ImmutableDictionary<ushort, PropBaseFile> kept) =>
        read.Count == kept.Count && read.All(file => kept.TryGetValue(file.Key, out var held) && held.Hash == file.Value);

    /// <summary> The read document with the layers carried over a save or an undo, once; null when none are carried. </summary>
    public (TimelineDocument Document, bool Unsaved)? TakeCarriedLayers(AnimationTimelineSource loaded)
    {
        if (motionCarry is not { } carry || carry.Clip != TimelineSession.ClipKey(loaded) || loaded.Document is not { } doc)
            return null;
        motionCarry = null;
        return WithCarried(doc, carry) is { } carried ? (carried, carry.Unsaved) : null;
    }

    /// <summary>
    /// The saved edit whose bone layers the open clip's file holds baked in, while this window doesn't edit
    /// them: the newest finished edit with layers that saved exactly this file. Null when there is none.
    /// </summary>
    private AnimationEditJournal? SavedLayers(AnimationTimelineSource current)
    {
        if (session.Animations is not { } service || current.MotionTarget.BaseMotion != null)
            return null;
        return AnimationEditService.SavedLayersJournal(service.Recovery, current);
    }

    /// <summary>
    /// The status line's notes from the save row: the race a file is read as when its header names another (see
    /// <see cref="AnimationTimelineSource.RaceNote"/>); a rebuild picked for you that went back to Keep its own, or why the clip
    /// can't be rebuilt for the character's race; the offer to bring back the layers the open clip was saved with,
    /// which new layers would otherwise go on top of; and the choice without sounds the save adds (<see cref="AddsSwitch"/>).
    /// </summary>
    public IEnumerable<StatusNote> Notes()
    {
        if (session.Source is not { } current)
            return [];
        var notes = new List<StatusNote>();
        if (current.RaceNote is { } readAs)
            notes.Add(new StatusNote("race-fit", StatusKind.Notice, readAs));
        if (current.AsRaceNote is { } asRace)
            notes.Add(new StatusNote("load-as-race", StatusKind.Notice, asRace));
        // Only body clips have the skeleton choice (see Draw).
        if (!AllRacesOn && !current.Standalone && current.Document != null && session.Editor is { Document.Face: null } editor && session.Rebuild?.Model == null)
        {
            if (session.Rebuild == null && rebuildFailed != null)
                notes.Add(new StatusNote("rebuild-failed", StatusKind.Warning, rebuildFailed));
            else if (AnimationBones.RebuildNote(session.Fresh(current).Clip, current.FileModel, editor.Document.ExcludedBones, false, current.HoldsOthers) is { } cannot)
                notes.Add(new StatusNote("rebuild-note", StatusKind.Notice, cannot));
        }
        if (SavedLayers(current) is { } saved)
            notes.Add(new StatusNote("saved-layers", StatusKind.Notice, "Saved with edits you can reopen.", "Edit again", () => editAgain(saved, current.Capture),
                ButtonTooltip: "Reopen the saved bone layers, cuts and length so you can edit them.\nOtherwise they stay baked in.",
                ButtonEnabled: !session.ReadOnly));
        if (session.Editor?.Document is { } doc && AddsSwitch(doc, current.Standalone, settings.Destination) && SilentTwinWanted)
            notes.Add(new StatusNote("sound-switch", StatusKind.Notice, "Adds an option without sounds in Penumbra."));
        return notes;
    }

    /// <summary>
    /// Reverts this window's last save through its journal, then reads the timeline again. After Save every actor it undoes every save of
    /// the batch, and each workspace whose clip one of them wrote reads it again. A wind-up made since for this clip goes first.
    /// </summary>
    private void DrawUndoLastSave(TimelineEditor current)
    {
        var service = session.Animations!;
        AnimationEditJournal? journal = null;
        if (lastSaveId is { } id)
            foreach (var entry in service.Recovery)
                if (entry.Id == id)
                {
                    journal = entry.State == "Undone" || entry.LayersOnly ? null : entry;
                    break;
                }
        // A batch is undone whole, newest first: this clip's own save, when it saved, says what comes back here.
        var batch = lastBatch ?? journal?.Request.Batch;
        var saves = batch is { } inBatch && UndoBatch != null ? AnimationEditService.BatchJournals(service.Recovery, inBatch) : null;
        if (saves is { Count: 0 })
            saves = null;
        var own = saves == null ? journal : saves.FirstOrDefault(save => save.Id == lastSaveId);
        // A wind-up is no save of this row: its undo brings no layers back, and reads this clip again only when it wrote it.
        var windUp = session.Source is { } open
            ? RecentEditsPage.WindUpToUndo(service.Recovery, open, saves?.Max(save => save.CreatedUtc) ?? journal?.CreatedUtc) : null;
        if (windUp != null)
            (journal, saves, own) = (windUp, null, null);
        var writesClip = own != null || windUp != null && RecentEditsPage.EditsFile(windUp, session.Source!);
        // A save into a library wrote only the library: the open clip and its edits stay as they are.
        var library = own?.Request.Destination == AnimationDestination.Library;
        // Without a save of its own in the batch, this clip's changes block only if a save of the batch wrote it (BatchUndoBlock).
        var blocked = journal == null && saves == null ? "Older saves are in Save history."
            : current.Dirty && !library && writesClip ? "Save or undo your changes first."
            : service.Busy || session.ReadOnly || libraryTask != null || libraryAsk != null ? "Another edit is running. Wait for it to finish."
            : history?.OtherRunning == true ? HistoryButton.OtherRunningText
            : saves != null ? BatchUndoBlock?.Invoke(batch!.Value)
            : null;
        using (ImRaii.Disabled(blocked != null))
        {
            if (ImGui.Button("Undo last save") && (journal != null || saves != null) &&
                !StartedThroughHistory(saves != null ? batch!.Value : journal!.Id, own, library))
            {
                jobClip = session.Source is { } shown ? TimelineSession.ClipKey(shown) : null;
                if (own != null && !library)
                {
                    CarryLayers(own, current);
                    // Undoing a rebuild brings the borrowed file back: the rebuild is picked for it again.
                    if (own.Request.RepairModel != null)
                        rebuildDecided = null;
                    timelinePreview.Stop();
                }
                // This row says how the undo ended, also a refusal. Without a save of its own in the batch, this clip is read again only if a
                // save of the batch wrote it (UndoingOpenClip clears undoLeavesClip then); else its changes stay as they are.
                undoPending = true;
                // The race libraries go back too: the next All races save builds the lips again.
                racesBuiltFor = null;
                undoLibrary = library;
                undoLeavesClip = own == null;
                saveError = null;
                saveMessage = null;
                ownJobs.Claim(service.Job);
                if (windUp != null && writesClip)
                {
                    timelinePreview.Stop();
                    UndoingOpenClip(windUp);
                }
                if (saves != null)
                    UndoBatch!(batch!.Value, own != null);
                else
                    service.Undo(journal!);
            }
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.FooterUndo);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ?? (saves != null ? "Restore the files for every actor from before the last save." : "Restore the files to how they were before the last save."));
    }

    /// <summary>
    /// Undo last save through the save history, when it lists <paramref name="saveOrBatch"/> (a save's journal or a batch): its questions first,
    /// then the run, whose Timeline hooks prepare this clip as its job starts (<see cref="UndoingOpenClip"/>), so a Cancel leaves this row as it is.
    /// False when the history doesn't list it: the row undoes it itself.
    /// </summary>
    private bool StartedThroughHistory(Guid saveOrBatch, AnimationEditJournal? own, bool library)
    {
        if (history?.Find(entries => HistoryViews.ForJournal(entries, saveOrBatch)) is not { } entry)
            return false;
        history.Start(entry, beforeRun: () =>
        {
            // What the job's hooks don't see to: a library's undo leaves the clip, as does a batch's without a save of this clip. Not the
            // undo's pending state, which would make the run's own check wait for this clip.
            jobClip = session.Source is { } shown ? TimelineSession.ClipKey(shown) : null;
            undoLibrary = library;
            undoLeavesClip = own == null;
            historyWaiting = true;
            saveError = null;
            saveMessage = null;
        });
        return true;
    }

    /// <summary>
    /// An undo this row started through the save history ended. One that never ran (<paramref name="result"/> null) left the row as it was, but for
    /// its refusal. One whose job reached this clip ends as the service says (see <see cref="Poll"/>), with a later step's stop shown once the row
    /// is idle; one that never reached it (a library's save, a batch that wrote none of this clip, or a stop before its job) is told here.
    /// </summary>
    private void HistoryEnded(Services.History.HistoryEntry entry, Services.History.HistoryRunResult? result, string? refused)
    {
        if (result is null)
        {
            if (refused != null)
                saveError = refused;
            return;
        }
        var stop = result.Stopped is { } stopped && stopped != "Cancelled" ? stopped : null;
        if (!historyWaiting)
        {
            if (stop != null && !undoPending && saveError == null)
                saveError = stop;
            return;
        }
        historyWaiting = false;
        var libraryUndone = undoLibrary;
        undoLibrary = false;
        undoLeavesClip = false;
        if (result.Undone > 0)
        {
            if (libraryUndone)
            {
                libraries = null;
                LibrarySaveUndone();
            }
            // An undone All races save took its copies with it.
            racePlanKey = null;
        }
        if (session.Source == null || TimelineSession.ClipKey(session.Source) != jobClip)
            return;
        if (stop != null)
            saveError = stop;
        else if (result.Undone > 0)
            saveMessage = "The last save was undone.";
    }

    /// <summary>
    /// The save row's skeleton choice: keep the clip's own, repair it onto a standard skeleton so
    /// every bone sits at the index other players' skeletons and sync plugins expect, or, for a clip
    /// borrowed from another race, rebuild it onto a standard skeleton of the character's race. Its notes,
    /// and <paramref name="bakeIn"/> when the save bakes the layers in, are its tooltip (<see cref="RepairNotes"/>).
    /// </summary>
    private void DrawRepairChoice(AnimationTimelineSource loaded, string? bakeIn)
    {
        var clip = session.Fresh(loaded).Clip;
        // All races builds each file for the race in its path: no rebuild for the character's alone.
        var race = AllRacesOn ? null : AnimationBones.RebuildRace(clip, loaded.FileModel, loaded.HoldsOthers);
        // The match can change under the choice: a skeleton chosen in the Bones window, another character.
        if (session.Rebuild is { } rebuild)
            session.Rebuild = AnimationBones.CurrentRebuild(clip, loaded.FileModel, rebuild, loaded.HoldsOthers);
        var excluded = session.Editor?.Document.ExcludedBones ?? [];
        // A rebuild is offered only onto the character's standards that hold every kept bone.
        IEnumerable<Choice> Rebuilds() => race == null ? [] : clip.Resolution!.ActorStandards
            .Where(s => AnimationBones.Plan(clip, s.Standard, excluded, race) is { Dropped.IsEmpty: true })
            .Select(s => new Choice(s.Standard, race));
        var current = session.Rebuild is { } shown ? new Choice(shown.Target.Standard, shown.Model) : new Choice(null, null);
        // Another race's motion (Load as different race) offers only the rebuilds for the character's race.
        var own = RaceLoads.OffersOwnSkeleton(loaded);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Skeleton");
        ImGui.SameLine(0, Theme.Gap);
        Tours.TourTargets.MarkNext(Tours.TourTargetIds.FooterSkeleton, Theme.Scaled(race != null ? 300 : 170));
        ImGui.SetNextItemWidth(Theme.Scaled(race != null ? 300 : 170));
        using (ImRaii.Disabled(session.ReadOnly))
        using (var combo = ImRaii.Combo("##repair", current.Name))
        {
            if (combo.Success)
            {
                if (own && ImGui.Selectable("Keep its own", current == new Choice(null, null)))
                    Choose(clip, new(null, null));
                foreach (var standard in own ? Enum.GetValues<SkeletonStandard>() : [])
                {
                    var found = AnimationBones.Standard(clip, standard);
                    if (ImGui.Selectable("Repair onto " + AnimationBones.StandardName(standard), current == new Choice(standard, null),
                            found is null ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
                        Choose(clip, new(standard, null));
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(found is not null
                            ? $"{found.Skeleton.Bones.Length} bones, from {found.Origin}"
                            : standard == SkeletonStandard.Vanilla
                                ? "The game's own skeleton for this model was not found."
                                : $"The skeleton library has no {AnimationBones.StandardName(standard)} skeleton for this model.");
                }
                foreach (var entry in Rebuilds())
                {
                    if (ImGui.Selectable(entry.Name, current == entry))
                        Choose(clip, entry);
                    if (ImGui.IsItemHovered() && AnimationBones.Standard(clip, entry.Standard!.Value, entry.Model) is { } target)
                        ImGui.SetTooltip($"{target.Skeleton.Bones.Length} bones, from {target.Origin}");
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
            {
                // "Keep its own", the standards this model has (the greyed-out ones are skipped), then the rebuilds.
                Choice[] targets = own
                    ? [new(null, null), .. Enum.GetValues<SkeletonStandard>().Where(standard => AnimationBones.Standard(clip, standard) is not null)
                        .Select(standard => new Choice(standard, null)), .. Rebuilds()]
                    : [.. Rebuilds()];
                if (targets.Length > 0)
                    Choose(clip, LinkUi.ComboWheel.Pick(targets, current, steps));
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(string.Join("\n", RepairNotes(clip, loaded, excluded, bakeIn)));
    }

    /// <summary>
    /// The lines of the skeleton choice's tooltip: what a repair does, the chosen standard's highest index and the bones it
    /// lacks, what a rebuild does or why it can't, the other races that play a rebuilt file, and the bake-in hint.
    /// </summary>
    private IEnumerable<string> RepairNotes(AnimationClip clip, AnimationTimelineSource loaded, IReadOnlyCollection<string> excluded, string? bakeIn)
    {
        yield return "Repair puts every bone at the index other players' skeletons use.";
        yield return "Only bones moved by the animation are saved.";
        if (RepairTarget is { } repair && AnimationBones.Plan(clip, repair, excluded, session.Rebuild?.Model) is { } plan)
        {
            yield return plan.Dropped.IsEmpty
                ? $"Highest index {plan.HighestIndex}"
                : $"Highest index {plan.HighestIndex} · {plan.Dropped.Length} bones left out";
            if (!plan.Dropped.IsEmpty)
                yield return $"The {AnimationBones.StandardName(repair)} skeleton is missing " +
                             string.Join(", ", plan.Dropped.Take(8).Select(AnimationPresentation.BoneName)) +
                             (plan.Dropped.Length > 8 ? $" and {plan.Dropped.Length - 8} more." : ".");
        }
        if (!AllRacesOn && ((session.Rebuild == null ? rebuildFailed : null) ?? AnimationBones.RebuildNote(clip, loaded.FileModel, excluded, session.Rebuild?.Model != null, loaded.HoldsOthers)) is { } note)
            yield return note;
        if (session.Rebuild is { Model: { } rebuilding })
        {
            // The PAP load table is read once per clip and race, not every time the tooltip shows.
            if (borrowNote is not { } borrow || borrow.Path != clip.GamePath || borrow.Model != rebuilding)
                borrowNote = borrow = (clip.GamePath, rebuilding,
                    session.Animations?.PapTable is { } table && ushort.TryParse(rebuilding.AsSpan(1), out var actor)
                        ? AnimationBakeRules.BorrowNote(table.PlayedBy(clip.GamePath, Studio.Models.RaceInfo.PlayableCodes), actor)
                        : null);
            if (borrow.Note is { } others)
                yield return others;
        }
        if (bakeIn != null)
            yield return bakeIn;
    }

    /// <summary>
    /// The All races switch, greyed with its reason when the clip can't be saved for every race, and once it's on, with
    /// <paramref name="showRaces"/>, the race list (<see cref="DrawRaceButton"/>). Greyed, it shows off for this clip and leaves the shared switch as it is.
    /// A face session's has no race list: it saves the face for every player race and face (<see cref="FaceRacesOn"/>).
    /// </summary>
    private void DrawAllRaces(AnimationTimelineSource loaded, TimelineDocument doc, bool showRaces)
    {
        var face = doc.Face != null;
        var why = face ? FaceRacesWhy(loaded) : AllRacesWhy(loaded, doc);
        var on = AllRacesApplies(settings.AllRaces, why);
        ImGui.AlignTextToFramePadding();
        using (ImRaii.Disabled(why != null || session.ReadOnly))
        {
            if (Lu.Checkbox("All races", ref on))
                SetAllRaces(on);
        }
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.SaveAllRaces, ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(why ?? (face ? LibrarySaveRules.FaceRacesTooltip : AllRacesTooltip()));
        if (!LibrarySaveRules.ShowsRaceList(face, showRaces) || ShownRacePlan() == null)
            return;
        ImGui.SameLine(0, Theme.Gap);
        DrawRaceButton();
    }

    /// <summary>Whether All races applies to this clip (<see cref="AllRacesApplies"/>), so its actor row in the save popup gets the race list.</summary>
    internal bool AllRacesShown => AllRacesOn;

    /// <summary>The All races plan the race list shows, asked for as it draws; null while All races doesn't apply or it is being read.</summary>
    private RaceCopyPlan? ShownRacePlan()
    {
        if (!AllRacesOn || session.Source is not { } loaded || session.Editor?.Document is not { } doc)
            return null;
        AskRacePlan(loaded, doc);
        return racePlan;
    }

    /// <summary>The race list: how many files the races load, listed in its tooltip, opening the race picker. Nothing before the plan is in.</summary>
    internal void DrawRaceButton()
    {
        if (ShownRacePlan() is not { } plan)
            return;
        if (ImGui.SmallButton(RaceCopies.CountLabel(RaceCopies.Without(plan, skippedRaces)) + "##race-pick"))
            ImGui.OpenPopup(RacePopup);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(AllRacesTooltip());
        DrawRacePicker(plan);
    }

    private const string RacePopup = "##race-pick-list";

    /// <summary>The races All races saves a copy for, one checkbox each; the edited file's race always is.</summary>
    private void DrawRacePicker(RaceCopyPlan plan)
    {
        using var popup = ImRaii.Popup(RacePopup);
        if (!popup.Success)
            return;
        foreach (var file in plan.Files.Where(file => file.Action is RaceFileAction.Edited or RaceFileAction.Rebuild))
        {
            var on = file.Action == RaceFileAction.Edited || !skippedRaces.Contains(file.Race);
            using (ImRaii.Disabled(file.Action == RaceFileAction.Edited))
            {
                if (Lu.Checkbox($"{RaceCopies.PickLabel(file)}##race{file.Race}", ref on))
                {
                    if (on)
                        skippedRaces.Remove(file.Race);
                    else
                        skippedRaces.Add(file.Race);
                }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(RaceCopies.PickTooltip(file, on));
            if (!on && RaceCopies.KeepsOldCopy(file))
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Muted, "Old copy stays");
            }
        }
    }

    private string AllRacesTooltip() =>
        string.Join("\n", RaceCopies.TooltipLines(racePlan is { } plan ? RaceCopies.Without(plan, skippedRaces) : null)
            .Concat(racePlanError == null ? [] : [racePlanError]));

    /// <summary>Why this clip can't be saved for every race, asked again only when one of its inputs changes: the answer walks the load table.</summary>
    private string? AllRacesWhy(AnimationTimelineSource loaded, TimelineDocument doc)
    {
        if (loaded.LoadedAs is { DonorPath: not null })
            return RaceLoads.NoAllRaces;
        var newMotion = doc.Replacement != null;
        var key = $"{loaded.Resource.GamePath}|{loaded.HoldsOthers}|{newMotion}|{session.Animations?.PapTable != null}";
        if (allRacesWhy is { } known && known.Key == key)
            return known.Why;
        var why = session.Animations?.RaceCopiesUnavailable(loaded.Resource, loaded.HoldsOthers, newMotion);
        allRacesWhy = (key, why);
        return why;
    }

    /// <summary>
    /// Takes All races on or off. On, each file is built for the race in its path, so a rebuild for the character's race goes, read
    /// again on the clip's own skeleton; off, that rebuild is picked again. Every workspace's footer follows it (<see cref="FollowAllRaces"/>).
    /// </summary>
    private void SetAllRaces(bool on)
    {
        settings.AllRaces = on;
        FollowAllRaces();
    }

    /// <summary>
    /// This footer's part of <see cref="SetAllRaces"/>, for All races as it applies to the open clip now (<see cref="AllRacesOn"/>): switched
    /// here or in another workspace, or another clip read. A clip it doesn't apply to keeps its rebuild.
    /// </summary>
    private void FollowAllRaces()
    {
        var on = racesFollowed = AllRacesOn;
        rebuildAutomatic = false;
        rebuildFailed = null;
        if (on && session.Rebuild is { Model: not null })
            session.Rebuild = null;
        // A repair chosen meanwhile stays; with none, the rebuild is picked again.
        if (!on && session.Rebuild == null)
            rebuildDecided = null;
    }

    /// <summary>Asks for the plan when what it depends on changed: the file, the match, the bones left out, the repair or the destination's mod.</summary>
    private void AskRacePlan(AnimationTimelineSource loaded, TimelineDocument doc)
    {
        var fresh = session.Fresh(loaded);
        if (fresh.Clip.Resolution is not { State: SkeletonResolutionState.Matched } resolution || session.Animations is not { } service || Working || service.Busy)
            return;
        var repair = RepairTarget;
        var excluded = doc.ExcludedBones;
        var layers = doc.Motion;
        var key = $"{TimelineSession.ClipKey(loaded)}|{loaded.Resource.Hash}|{resolution.Selected?.Skeleton.Fingerprint}|{repair}|{string.Join(',', excluded)}|" +
                  string.Join(',', RaceCopies.MovedBones([], layers, []));
        if (key == racePlanKey)
            return;
        racePlanKey = key;
        racePlanError = null;
        racePlanTask = Task.Run(async () =>
        {
            var plan = await service.RaceCopyPlanAsync(fresh, excluded, layers, repair, CancellationToken.None);
            // The other half only adds paths to Save every actor's rows: one that can't be read leaves them out here, and the save says why.
            RaceCopyPlan? half = null;
            try { half = await service.OtherHalfPlanAsync(fresh, excluded, repair, CancellationToken.None); }
            catch (Exception e) { session.Log.Debug(e, "Could not plan the other half's race copies."); }
            return (plan, half);
        });
    }

    /// <summary>
    /// Every frame: takes in the plan asked for, and turns All races on for a clip an earlier All races save left copies of, when it is
    /// the shown workspace's: the switch is every workspace's.
    /// </summary>
    private void PollRaceCopies()
    {
        if (racePlanTask is { IsCompleted: true } plan)
        {
            racePlanTask = null;
            racePlan = plan.IsCompletedSuccessfully ? plan.Result.Plan : null;
            racePlanHalf = plan.IsCompletedSuccessfully ? plan.Result.Half : null;
            racePlanError = plan.IsCompletedSuccessfully ? null : TimelineSession.ErrorText(plan.Exception);
        }
        if (raceCopiesCheck is { Task.IsCompleted: true } check)
        {
            raceCopiesCheck = null;
            if (check.Task.IsCompletedSuccessfully && check.Task.Result && session.Source is { } open && TimelineSession.ClipKey(open) == check.Clip && shown())
                SetAllRaces(true);
        }
    }

    /// <summary>One entry of the skeleton choice: keep (no standard), repair onto a standard, or with a race's model rebuild onto its standard.</summary>
    private sealed record Choice(SkeletonStandard? Standard, string? Model)
    {
        public string Name => this switch
        {
            { Standard: { } standard, Model: { } model } => AnimationBones.RebuildName(model, standard),
            { Standard: { } standard } => "Repair onto " + AnimationBones.StandardName(standard),
            _ => "Keep its own",
        };
    }

    /// <summary>
    /// Kept edits came back: their skeleton choice is picked again once the clip's match is in. None is Keep its own as read, kept by
    /// hand when the kept edits say it was picked so (<paramref name="keepOwn"/>), or it was for this clip in this run.
    /// </summary>
    public void KeepRebuild(SkeletonStandard? standard, string? model, bool keepOwn = false)
    {
        if (standard is not { } kept)
        {
            if (session.Source is { } open && RaceLoads.OffersOwnSkeleton(open) && (keepOwn || session.KeepOwnFor == TimelineSession.ClipKey(open)))
                ownChosen = session.KeepOwnFor = TimelineSession.ClipKey(open);
            return;
        }
        keptRebuild = (kept, model);
        rebuildDecided = null;
        ownChosen = null;
        session.KeepOwnFor = null;
    }

    /// <summary>
    /// Checks <paramref name="imports"/>, library imports that may be written already (a save whose result is unknown, kept edits
    /// brought back), against their libraries off the framework thread; those a library holds with the same bytes are marked written
    /// once the check ends (<see cref="TimelineLibraries.Held"/>), so no rename is offered and no second copy is saved.
    /// </summary>
    public void CheckLibraryImports(IReadOnlyList<TimelineImport> imports)
    {
        TimelineImport[] pending = [.. imports.Where(TimelineLibraries.Pending)];
        if (pending.Length == 0 || session.Animations is not { } service)
            return;
        var mods = service.InstalledModsAsync();
        var running = libraryHeldTask;
        libraryHeldTask = Task.Run(async () =>
        {
            // A check still running keeps its result: this one adds to it.
            var earlier = running != null ? await running : [];
            try { return earlier.AddRange(TimelineLibraries.Held(pending, await mods)); }
            catch (Exception e)
            {
                session.Log.Debug(e, "Could not check the library files.");
                return earlier;
            }
        });
    }

    private void Choose(AnimationClip clip, Choice choice)
    {
        session.Rebuild = choice.Standard is { } standard && AnimationBones.Standard(clip, standard, choice.Model) is { } target
            ? new(choice.Model, target) : null;
        rebuildAutomatic = false;
        rebuildFailed = null;
        // Never for another race's motion: its key is the actor's own clip's, whose automatic rebuild it would turn off.
        ownChosen = session.KeepOwnFor = choice.Standard == null && session.Source is { } open && RaceLoads.OffersOwnSkeleton(open)
            ? TimelineSession.ClipKey(open) : null;
    }
}
