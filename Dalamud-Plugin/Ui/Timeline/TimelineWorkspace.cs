using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>Which workspace: your character's, or a partner's by its preset.</summary>
internal readonly record struct WorkspaceKey(Guid? Preset)
{
    public static WorkspaceKey Self => default;

    public bool IsSelf => Preset == null;

    /// <summary>The key in ImGui ids and file names: "self", or the preset's Id.</summary>
    public string Id => Preset is { } preset ? preset.ToString("N") : "self";
}

/// <summary>
/// The services a workspace's parts act through; a partner's playback, Live and preview act on its actor only.
/// <paramref name="Files"/> is shared by every workspace; <paramref name="ActorName"/> names the actor ("You", or the partner).
/// </summary>
internal sealed record WorkspaceServices(AnimationEditService? Animations, TimelineCatalog Catalog, AnimationPreviewService Preview,
    AnimationPlayback Playback, MotionLiveDisplay? MotionDisplay, AnimationRecorder Recorder, IDataManager Data, IFramework Framework,
    ITextureProvider Textures, IPluginLog Log, GameSoundPlayer? SoundPlayer, PreviewFiles Files, Func<string> ActorName, TimelinePlayGroup Group,
    MediaTools? SoundTools = null);

/// <summary>
/// The play bar's controls over every actor's workspace with an editable clip at once: Live, Preview, Play and Pause, From
/// start and Stop. The Timeline window holds it.
/// </summary>
internal interface ITimelineTransport
{
    /// <summary>The actors whose Live is on, the shown one first.</summary>
    IReadOnlyList<string> LiveActors { get; }

    /// <summary>Live is on for any actor.</summary>
    bool AnyLive { get; }

    /// <summary>Why Live can come on for none of them; null when it can for one.</summary>
    string? LiveBlocked { get; }

    /// <summary>Turns Live off for every actor while it is on for any, else on for every actor it can come on for.</summary>
    void ToggleLive();

    /// <summary>Builds every actor's preview and plays it, one build after another.</summary>
    void Preview();

    /// <summary>Why Preview should be pressed for an actor, the shown one first, others named; null when none waits.</summary>
    string? PreviewWanted { get; }

    /// <summary>Any actor's preview or Live plays now.</summary>
    bool Playing { get; }

    /// <summary>Any actor has a preview or Live shown, which Play, Pause and From start act on.</summary>
    bool AnyShown { get; }

    /// <summary>Any actor has something Stop ends: a preview, Live, a build or a clip playing.</summary>
    bool AnyActive { get; }

    /// <summary>Pauses every actor while any plays, else plays every actor with something shown.</summary>
    void PlayPause();

    /// <summary>Plays every shown preview again from frame 0.</summary>
    void FromStart();

    /// <summary>Ends every actor's preview and Live and puts the actors back.</summary>
    void Stop();
}

/// <summary>What a workspace takes from the Timeline window around it.</summary>
internal interface ITimelineHost
{
    bool IsOpen { get; }
    BonesWindow Bones { get; }
    PoseBrowserWindow Poses { get; }
    ShortcutKeys Keys { get; }
    FreeCamera FreeCamera { get; }

    /// <summary>Slappy &amp; Grabby's pairs for the action bar's Slappy popup, the same for every workspace; null until the plugin attaches them.</summary>
    SlappyPairs? Slappy { get; }
    PoseThumbnails Thumbnails { get; }
    string? AnimationError { get; }

    /// <summary>The window's layout, the same for every workspace: the dock, the side panel's width, the curve strip, the loader.</summary>
    WindowLayout Layout { get; }

    /// <summary>Save to, the new mod's name and All races, the same for every workspace's save row.</summary>
    TimelineSaveSettings SaveSettings { get; }

    /// <summary>Whether <paramref name="key"/>'s workspace is the one the window shows.</summary>
    bool IsShown(WorkspaceKey key);

    /// <summary>
    /// Whether <paramref name="key"/>'s workspace may keep its edits: the window has read the edits an earlier run kept and no longer offers
    /// this actor's (<see cref="KeptScene.MayKeep"/>). It keeps none of its own over them before.
    /// </summary>
    bool KeptRead(WorkspaceKey key);

    /// <summary>The name an actor's option takes: your character's, or the partner's; null when unknown. Framework thread.</summary>
    string? OptionActorName(WorkspaceKey key);

    /// <summary>The play bar's controls over every actor at once.</summary>
    ITimelineTransport Transport { get; }

    /// <summary>
    /// After an outside play stopped a workspace (the loader's play, the Physics window's walk): a Live it ended (<paramref name="endedLive"/>)
    /// ends on every actor, as the play bar's Live toggle turns it off (cell 23, user 2026-11-26).
    /// </summary>
    void AfterOutsidePlay(bool endedLive);

    /// <summary>The other actors' playback notes, each with its actor's name in front, for this workspace's status line.</summary>
    IEnumerable<StatusNote> OtherNotes(WorkspaceKey self);

    /// <summary>Opens the window and brings it to the front.</summary>
    void Show();

    /// <summary>
    /// The dock's actors: You and the spawned partners, a click switching to one, with the + popup of presets; folded
    /// (<paramref name="folded"/>), their icons alone. Nothing without the partner spawner.
    /// </summary>
    void DrawActors(bool folded);

    /// <summary>Why <paramref name="key"/>'s actor can't be acted on yet ("Partner One is still spawning."); null when it can.</summary>
    string? Waiting(WorkspaceKey key);

    /// <summary>
    /// Whether <paramref name="key"/>'s actor is in the scene: You always, a partner while its workspace is tied to its spawn. A despawned
    /// partner's workspace keeps its clip for a respawn, but no list of actors names it.
    /// </summary>
    bool Present(WorkspaceKey key);

    /// <summary>
    /// The other workspaces' ready link views, as the last framework update found them: what a link can join. Asking keeps their
    /// motion read for a couple of seconds, so call it only while the picker is open.
    /// </summary>
    IReadOnlyList<LinkView> LinkPartners(WorkspaceKey self);

    /// <summary>
    /// <paramref name="key"/>'s ready link view as the last framework update found it, null when it wasn't read. Asks for nothing, so
    /// what draws every frame can call it.
    /// </summary>
    LinkView? LinkView(WorkspaceKey key);

    /// <summary>The other workspaces with an editable body clip to link to, as the last framework update found them; reads no motion.</summary>
    IReadOnlyList<LinkCandidate> LinkCandidates(WorkspaceKey self);

    /// <summary>
    /// The Customize+ profile <paramref name="key"/>'s spawned partner wears now from its preset (a temporary one Customize+ doesn't
    /// report): null for You, a preset without one, or one lifted for a recording. Framework thread.
    /// </summary>
    Guid? PartnerProfile(WorkspaceKey key);

    /// <summary>
    /// Whether <paramref name="key"/>'s spawned partner stands on your spot in the scene, facing your way
    /// (<see cref="Services.Actors.PartnerPlacement.OnYourSpot"/>); null for You and one that isn't spawned or drawn. Framework thread.
    /// </summary>
    bool? OnYourSpot(WorkspaceKey key);

    /// <summary>Whether another workspace has an editable body clip to link to, for the Add menu; reads no motion.</summary>
    bool HasLinkPartner(WorkspaceKey self);

    /// <summary>
    /// Adds <paramref name="link"/> as a link layer named <paramref name="name"/> to <paramref name="partner"/>'s document on the next
    /// framework update, through that workspace's own editor (its own key and undo step), if its clip is still
    /// <paramref name="expectedPath"/> at <paramref name="expectedBinding"/>; dropped otherwise.
    /// </summary>
    void AddLinkBack(WorkspaceKey partner, MotionLink link, string name, string expectedPath, int expectedBinding);

    /// <summary>
    /// Adds <paramref name="penetration"/> as a penetration layer named <paramref name="name"/> to <paramref name="partner"/>'s document on
    /// the next framework update, through that workspace's own editor (its own key and undo step), if its clip is still
    /// <paramref name="expectedPath"/> at <paramref name="expectedBinding"/>; dropped otherwise.
    /// </summary>
    void AddPenetrationBack(WorkspaceKey partner, MotionPenetration penetration, string name, string expectedPath, int expectedBinding);

    /// <summary>The actor of a workspace by its preset, as link texts name it: "You" for null, the partner's name, null once its preset is gone.</summary>
    string? ActorName(Guid? preset);

    /// <summary>
    /// The other workspaces whose link layers follow <paramref name="self"/>'s open clip, by actor name, as the last framework update
    /// found them (<see cref="TimelineWindowViews.LinkedBy"/>); reads no motion.
    /// </summary>
    IReadOnlyList<string> LinkedBy(WorkspaceKey self);

    /// <summary>Every workspace, the asking one too.</summary>
    IEnumerable<TimelineWorkspace> Workspaces { get; }

    /// <summary>The other actors in the scene with a body clip open, for Mirror animation.</summary>
    IReadOnlyList<MirrorSide> MirrorWith(WorkspaceKey self);

    /// <summary>Makes the clips of <paramref name="keys"/> mirrored or not (<see cref="MirrorControl.Set"/>), each through its own editor as one undo step.</summary>
    void Mirror(IReadOnlyList<WorkspaceKey> keys, bool mirrored);

    /// <summary>Opens Apply preset to a mod, on <paramref name="modDirectory"/>: the open clip's mod, null for a clip of the game.</summary>
    void ApplyPresetToMod(string? modDirectory);

    /// <summary>Opens Save every actor's popup for the Save pressed in <paramref name="pressed"/>'s workspace.</summary>
    void SaveEveryActor(WorkspaceKey pressed);
}

/// <summary>
/// One actor's timeline editor for one animation clip: its motion, expressions, lip sync, sounds, effects
/// and props on lanes like a video editor, its length, a side panel (properties, source, animated
/// bones, saved edits, recorder), pickers and imports, a loader that plays any animation on the GPose
/// actor, a save footer and a GPose preview. Slow work runs on tasks polled every framework update
/// (<see cref="Tick"/>), so the draw path never reads files. Each part is a class of its own in Ui/Timeline,
/// sharing a <see cref="TimelineSession"/>; this workspace builds them, reads clips in and lays the parts
/// out. The Timeline window hosts it. The bones on the character are in TimelineWorkspace.Overlay.cs.
/// </summary>
internal sealed partial class TimelineWorkspace : IBonesOverlay, IDisposable
{
    private enum PendingAction : byte { None, Switch }

    private readonly ITimelineHost host;
    private readonly TimelineSession session;
    private readonly TimelineReader reader;
    private readonly MotionDecode decode;
    private readonly EffectLookEditor effectLooks;
    private readonly EffectPlaceEditor effectPlace;
    private readonly PropPlaceEditor propPlace;
    private readonly SoundFiles soundFiles;
    private readonly TimelinePickers pickers;
    private readonly LinkPicker linkPicker;
    private readonly PenetrationPicker penetrationPicker;
    private readonly SoundInspector soundInspector;
    private readonly TimelinePreview timelinePreview;
    private readonly PlayBar playBar;
    // The one line of notes under the bars.
    private readonly StatusLine statusLine = new();
    private readonly BonePosing posing;
    private readonly BoneEditor boneEditor;
    private readonly PoseSourcePanel poseSources;
    private readonly LayerPanel layerPanel;
    private readonly BonesPanel bonesPanel;
    private readonly TimelineTexts texts;
    private readonly TimelineClipBand clipBand;
    private readonly MirrorControl mirror;
    // The view of one of the open clip's bending props, shown in place of the clip's own timeline (session.Prop).
    private readonly PropView propView;
    private readonly KeyMarkers keyMarkers;
    private readonly NaturalMarkers naturalMarkers;
    private readonly CutPanel cutPanel;
    private readonly TimelineCanvas canvas;
    private readonly CurveView curveView;
    private readonly ShortcutKeys keys;
    private readonly PropertiesPanel properties;
    private readonly SoundSaveCheck soundSave;
    private readonly SaveFooter saveFooter;
    private readonly RecentEditsPage recentEdits;
    private readonly TimelineLoader loader;
    private readonly LivePosePanel livePose;
    private readonly SidePanel sidePanel;
    private readonly TimelineDock dock;
    private readonly TimelineToolbar toolbar;
    private readonly LayerMenu layerMenu;
    private readonly LengthPopup lengthPopup;
    private readonly BonesKeptPage bonesKept;
    private readonly BlenderMotionPanel blenderMotion;
    private readonly BonesWindow bonesWindow;
    private readonly PoseBrowserWindow poseBrowserWindow;
    private readonly PoseBrowser poseBrowser;
    private readonly TimelineAutosaver autosaver;
    // Plays a sound file in game for the sound inspector's listen buttons; null when unavailable.
    private readonly GameSoundPlayer? soundPlayer;

    private string title = string.Empty;
    private string subtitle = string.Empty;

    private PendingAction pending;
    private (AnimationCapture Capture, bool Startup)? pendingOpen;
    // Reload was pressed for a file the listener hadn't heard yet (TimelineSession.ClipKey): it opens once the capture comes.
    private string? reloadWhenHeard;
    // When a Reload that played the clip stops waiting for the listener (Environment.TickCount64); null while it redraws.
    private long? reloadGivesUp;
    // When that Reload played the clip (UTC, as captures are stamped); null while it redraws.
    private DateTime? reloadPlayedUtc;
    // When the last read began (UTC, as captures are stamped), and the read the open clip came from: a capture heard before it can't say the
    // game plays another file now (ChangedCapture).
    private DateTime? readStartedUtc;
    private DateTime? sourceReadUtc;
    private const long ReloadPatienceMs = 5000;
    private string? reloadError;
    // The change the changed-file banner was closed for, until another change or the clip opens again; null for none.
    private TimelineWindowViews.FileChange? fileChangeClosed;
    // The partner despawned (ActorGone) and hasn't spawned again (ActorBack).
    private bool actorGone;
    // The saved edit the pending open brings back (Edit again).
    private AnimationEditJournal? pendingAgain;
    // The timeline Edit face left (Back returns to it) and its unsaved edits, which come back with it; null for none.
    private (AnimationCapture Capture, bool Startup)? parkedClip;
    private TimelineAutosave? parkedEdits;
    // The face event of that timeline Edit face opened the face from; null for none, as for an expression opened over it.
    private FaceOrigin? faceOrigin;
    // A face saved into a library with Use on this event: Back is on its way, and once the timeline is read the event plays it.
    private (LibraryFaceUse Use, FaceOrigin Origin)? pendingUse;
    // The next Load opens an expression over the clip set aside (ParkAndOpen) or comes back to it (Back): it keeps the clip set aside and
    // the body's build a face plays over.
    private bool keepParkOnce;
    // Edit face under Live on the clip's own file: the face that opens once the body's build plays (UnderlayRules.BuildsFirst).
    private (string GamePath, string Motion, FaceOrigin? Origin)? faceAfterBuild;
    private float footerHeight;
    private bool disposed;
    // The catalog's face lengths with an expression's own face, kept while neither changes.
    private IReadOnlyDictionary<string, int>? framesKnown;
    private IReadOnlyDictionary<string, int>? framesPack;
    private AnimationTimelineSource? framesSource;
    private IReadOnlyDictionary<string, int>? framesMerged;
    private int? framesFace;
    // The lengths of the sets faces from another set play from, and those merged with the timeline's own set's.
    private List<ImmutableDictionary<string, int>>? framesOwn;
    private ImmutableDictionary<string, int>? framesOwnMerged;
    // The editor's re-tick of unticked bones a layer starts moving, for the skeleton and clip match it was made for.
    private (SkeletonDescription Skeleton, SkeletonResolution? Resolution, Func<TimelineDocument, TimelineDocument, TimelineDocument> Retick)? retick;
    // The open clip came before its skeleton match, so it may be read as another race once the match is in; and that read, with the clip it started on.
    private bool readAsLater;
    // A clip just opened as another race (Load as different race): a preview is built for it once its rebuild for the actor's race is picked.
    private bool previewOnLoad;
    private Task<AnimationTimelineSource?>? readAsLate;
    private AnimationTimelineSource? readAsFrom;
    // Stops that read when another clip loads or the workspace closes, as the reader's own reads stop.
    private CancellationTokenSource? readAsCancel;

    internal TimelineWorkspace(WorkspaceKey key, WorkspaceServices services, ITimelineHost host)
    {
        Key = key;
        this.host = host;
        session = new TimelineSession(services.Animations, services.Catalog, services.Preview, services.Playback, services.MotionDisplay,
            services.Data, services.Framework, services.Log) { WorkspaceId = key.Id, ActorName = services.ActorName, Files = services.Files, Group = services.Group };
        reader = new TimelineReader();
        soundPlayer = services.SoundPlayer;
        bonesWindow = host.Bones;
        poseBrowserWindow = host.Poses;
        keys = host.Keys;
        decode = new MotionDecode(session);
        propView = new PropView(session, decode);
        session.Prop = propView;
        texts = new TimelineTexts(session);
        blenderMotion = new BlenderMotionPanel(session, decode) { Appended = PlayFromStart };
        mirror = new MirrorControl(session, decode, blenderMotion, host, key, () => BodyEditor, summon => editor is { } current ? AttachOf(current, summon) : null);
        clipBand = new TimelineClipBand(session, decode, blenderMotion, mirror, host, key);
        keyMarkers = new KeyMarkers(session, decode);
        naturalMarkers = new NaturalMarkers(session, decode);
        cutPanel = new CutPanel(session, decode, clipBand);
        effectLooks = new EffectLookEditor(session);
        effectPlace = new EffectPlaceEditor(session, effectLooks);
        propPlace = new PropPlaceEditor(session);
        soundFiles = new SoundFiles(session);
        pickers = new TimelinePickers(session, soundFiles, services.SoundTools);
        soundInspector = new SoundInspector(session, soundFiles, pickers, soundPlayer);
        timelinePreview = new TimelinePreview(session, decode, effectLooks, soundFiles);
        playBar = new PlayBar(timelinePreview, host.Transport);
        posing = new BonePosing(session, decode);
        livePose = new LivePosePanel(session);
        layerMenu = new LayerMenu(session, livePose, blenderMotion, posing);
        // The Add menus open the link picker, and link texts name partners, through the session.
        session.PartnerName = host.ActorName;
        session.LinkedBy = () => host.LinkedBy(key);
        session.ApplyPresetToMod = () => host.ApplyPresetToMod(session.Source?.Resource.ModDirectory);
        strokeHits = new StrokeHitBuilds((error, text) => session.Log.Warning(error, text));
        session.HitsWait = () => BodyEditor is { } body && strokeHits.Waits(body.Document, StrokePlayed(body), session.Links, session.LinkStates);
        session.StrokeHitsOf = layerKey => (strokeHits.State(layerKey), strokeHits.Count(layerKey));
        session.HitTicksOf = strokeHits.Ticks;
        session.ChooseStrokeSound = layerKey => pickers.Request(TimelineAddKind.Sound, 0, null, layerKey);
        session.LinkPicker = linkPicker = new LinkPicker(session, posing, host, key);
        session.PenetrationPicker = penetrationPicker = new PenetrationPicker(session, host, key);
        session.ImpactPicker = new ImpactPicker(session, host, key);
        session.ImpactRead = ImpactRead;
        session.ClipPartnerRead = preset => host.Workspaces.FirstOrDefault(workspace => workspace.Key == new WorkspaceKey(preset))?.ClipBodyRead();
        session.NewClipPartner = doc => session.OwnBody ? ClipPartnerPick.Start(doc, host.LinkCandidates(Key), other => host.OnYourSpot(other) == true) : null;
        session.PartnerElsewhere = preset => host.OnYourSpot(new WorkspaceKey(preset)) == false;
        session.LayerShare = new LayerShare(host, key);
        boneEditor = new BoneEditor(session, decode, posing, this);
        var poseOptions = new PoseKeyOptions(posing);
        poseBrowser = new PoseBrowser(session, decode, posing, poseOptions, host.Thumbnails, timelinePreview.PauseForStep);
        poseSources = new PoseSourcePanel(session, decode, posing, services.Recorder, poseOptions, poseBrowserWindow);
        layerPanel = new LayerPanel(session, decode, posing, bonesWindow, timelinePreview.PauseForStep);
        canvas = new TimelineCanvas(session, posing, clipBand, pickers, soundFiles, texts, keys, layerMenu, timelinePreview.PauseForStep);
        curveView = new CurveView(session, decode, posing, host.Layout, timelinePreview.PauseForStep);
        properties = new PropertiesPanel(session, effectPlace, propPlace, effectLooks, soundInspector, cutPanel, layerPanel, texts, pickers)
            { OpenFace = OpenFace };
        soundSave = new SoundSaveCheck(session, soundFiles);
        saveFooter = new SaveFooter(session, timelinePreview, decode, effectLooks, soundFiles, soundSave, texts, () => reader.Busy,
            afterUndo =>
            {
                ForgetSounds();
                Load(source!.Capture, source.Startup, true, afterUndo: afterUndo);
            },
            EditAgain, host.SaveSettings, () => host.IsShown(key), () => host.OptionActorName(key));
        recentEdits = new RecentEditsPage(session, () => host.Workspaces, host.ActorName);
        // With other actors' clips open (or for New option), Save opens Save every actor; its undo undoes the whole batch.
        saveFooter.OpenClips = () => host.Workspaces.Count(workspace => workspace.Session.Source != null && host.Present(workspace.Key));
        saveFooter.SaveEveryActor = () => host.SaveEveryActor(key);
        // Another workspace's save waiting for its stop's redraw holds this one's builds and saves as its edit would (cell 14, Review Focus 4).
        timelinePreview.OtherSaveWaits = saveFooter.OtherSaveWaits =
            () => WorkspaceChoice.SaveHolds(key, host.Workspaces.Select(workspace => (workspace.Key, workspace.Footer.WaitsForBody)));
        // The popup's Sounds to and Effects to go through the pickers' libraries and their own move.
        saveFooter.ReadLibraries = pickers.ReadLibraries;
        saveFooter.EditedFrom = () => faceOrigin;
        saveFooter.LibrariesReading = () => pickers.LibrariesReading;
        saveFooter.SaveToLibraries = pickers.SaveToLibraries;
        saveFooter.PickerLibraryName = pickers.LibraryName;
        saveFooter.MoveImports = pickers.MoveImports;
        // A save copies the library files its events play into the saved mod, from the same read.
        saveFooter.Libraries = pickers.LibrariesOf;
        saveFooter.BatchUndoBlock = recentEdits.BatchUndoBlock;
        saveFooter.UndoBatch = recentEdits.UndoBatch;
        // The loader's play is an outside play: a Live here that would come back after a save ends with it too, and is forgotten (F2).
        loader = new TimelineLoader(session, timelinePreview, host.Layout, blenderMotion, Pick, wasLive =>
        {
            var ended = WorkspaceChoice.EndedByOutsidePlay(wasLive, false, LiveResumes, LiveKeptBySave);
            saveFooter.ForgetLive();
            host.AfterOutsidePlay(ended);
        });
        sidePanel = new SidePanel(properties, effectLooks, soundInspector, new PropMotionPanel(session));
        // The animation service is every workspace's: a job another workspace's save row or preview build started reports there.
        dock = new TimelineDock(session, host.Layout, host, loader, blenderMotion, () => sidePanel.Recorder,
            job => host.Workspaces.Any(workspace => workspace.Footer.OwnsJob(job) || workspace.Preview.OwnsJob(job)));
        toolbar = new TimelineToolbar(session, pickers, loader, livePose, texts, saveFooter, bonesWindow, blenderMotion, mirror, playBar, host.FreeCamera, curveView,
            () => host.Slappy);
        lengthPopup = new LengthPopup(session, blenderMotion);
        bonesKept = new BonesKeptPage(session, timelinePreview);
        bonesPanel = new BonesPanel(session, host.AnimationError, posing, boneEditor, poseSources, timelinePreview, playBar,
            this, services.Textures, keys, () =>
        {
            // Save pose: the pose browser at its last folder, the name to type in focused.
            poseBrowserWindow.IsOpen = true;
            poseBrowserWindow.BringToFront();
            poseBrowser.FocusSave();
        }, bonesKept, layerMenu);
        // What holds it, in the same order: a save or read first, then Blender's motion.
        session.KeepReadOnlyWhile(() => reader.Busy || saveFooter.Busy || blenderMotion.Working,
            () => reader.Busy || saveFooter.Busy ? ClipHold.Save : blenderMotion.Working ? ClipHold.BlenderMotion : ClipHold.Save);
        autosaver = new TimelineAutosaver(session, () => host.KeptRead(key), key.IsSelf ? null : key.Id);
    }

    internal WorkspaceKey Key { get; }

    internal TimelineSession Session => session;

    internal TimelinePreview Preview => timelinePreview;

    /// <summary>The open clip's bending props, each a row under this actor in the Actor list.</summary>
    internal ImmutableArray<PropRow> Props => propView.Rows();

    /// <summary>The slot set of the prop whose view shows in place of the clip's own timeline; null while the clip's shows.</summary>
    internal ushort? ShownProp => propView.Editor != null ? propView.Set : null;

    /// <summary>Shows the view of the prop on <paramref name="set"/>, or the clip's own timeline again (null), from the next update on.</summary>
    internal void ShowProp(ushort? set) => propView.Ask(set);

    /// <summary>Opening another clip waits for a running read, save or undo: Edit again refuses meanwhile.</summary>
    internal bool OpenWaits => reader.Busy || saveFooter.Working;

    /// <summary>The save row, which Save every actor saves this workspace's clip through.</summary>
    internal SaveFooter Footer => saveFooter;

    /// <summary>
    /// <paramref name="journal"/>, an edit of the open clip, is being undone from a Save history page: the preview ends, and the clip is read again once
    /// the undo ends. True when its layers come back with it as unsaved edits (<paramref name="carryLayers"/>).
    /// </summary>
    internal bool UndoingOpenClip(AnimationEditJournal journal, bool carryLayers = false)
    {
        timelinePreview.Stop();
        return saveFooter.UndoingOpenClip(journal, carryLayers);
    }

    /// <summary>
    /// A save history run undoes an older save of the open clip after a newer one, whose undo carried its layers back here as unsaved edits:
    /// they go, and the clip shows its file again, at the same view and playhead. Gives back the layers it dropped, with their clip, for
    /// <see cref="PutBackCarriedLayers"/>; null when there were none.
    /// </summary>
    internal (string Clip, ImmutableArray<MotionLayer> Motion, int NextKey, ImmutableDictionary<ushort, PropMotion> Props)? DropCarriedLayers()
    {
        if (editor is not { Dirty: true } open || session.Source is not { } shown)
            return null;
        var dropped = (TimelineSession.ClipKey(shown), open.Document.Motion, open.Document.NextMotionKey, open.Document.PropMotion);
        var view = open.View;
        var playhead = open.Playhead;
        open.Reset(open.History.Saved);
        open.View = view.Clamp(TimelineEdits.Extent(open.Document));
        open.Playhead = playhead;
        return dropped;
    }

    /// <summary>
    /// The undo the layers were dropped for didn't go through: they come back as unsaved edits on the file as it reads now, as after the
    /// undo that carried them. Only onto the same clip, read again and without changes of its own.
    /// </summary>
    internal void PutBackCarriedLayers((string Clip, ImmutableArray<MotionLayer> Motion, int NextKey, ImmutableDictionary<ushort, PropMotion> Props) dropped)
    {
        if (editor is not { Dirty: false } open || session.Busy || session.Source is not { } shown || TimelineSession.ClipKey(shown) != dropped.Clip)
            return;
        var doc = open.Document;
        open.Commit(MotionEdits.ForWorkspace(
            doc with { Motion = dropped.Motion, PropMotion = dropped.Props, NextMotionKey = Math.Max(doc.NextMotionKey, dropped.NextKey) }, Key.IsSelf));
    }

    public void DrawFileDialog() => session.FileDialog.Draw();

    /// <summary>The main window's live pose recorder, which sends to Blender through it; the dock's Blender tab shows it.</summary>
    internal void AttachRecorder(Action? recorderPanel) => sidePanel.AttachRecorder(recorderPanel);

    /// <summary>The main window's connection to Blender, which Send motion to Blender and Motion from Blender go through.</summary>
    internal void AttachBlender(Main.AnimationDelivery delivery) => blenderMotion.Attach(delivery);

    /// <summary>The main window's Now playing list for the dock and how many animations play now for its tab.</summary>
    internal void AttachPlayingNow(Action draw, Func<int> playing) => dock.AttachPlayingNow(draw, playing);

    /// <summary>The settings the pose browser keeps its folders in.</summary>
    internal void AttachPoseFolders(Configuration config, Action save)
    {
        poseBrowser.Attach(config, save);
        pickers.Libraries = () => config.SoundEffectLibraries;
        soundSave.Libraries = () => config.SoundEffectLibraries;
        saveFooter.StoredLibraryName = directory => config.SoundEffectLibraries
            .FirstOrDefault(setting => string.Equals(setting.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))?.Name;
        session.ExpressionLibraryName = () => FaceLibraryMod.LibraryName(config.ExpressionLibrary);
        session.CopiedFacesPlace = () => config.ExpressionsIntoMod ? AnimationEditService.ThisModName : FaceLibraryMod.LibraryName(config.ExpressionLibrary);
        saveFooter.ExpressionsIntoMod = timelinePreview.ExpressionsIntoMod = () => config.ExpressionsIntoMod;
        timelinePreview.SaveDestination = () => saveFooter.Destination;
        saveFooter.SetExpressionsIntoMod = intoMod =>
        {
            config.ExpressionsIntoMod = intoMod;
            save();
        };
        saveFooter.SilentTwinOn = () => config.SilentTwinOn;
        saveFooter.SetSilentTwinOn = on =>
        {
            config.SilentTwinOn = on;
            save();
        };
        AttachViewSettings(config, save);
    }

    /// <summary>Restores the Bones window's View switches from the settings and saves them as they change.</summary>
    private void AttachViewSettings(Configuration config, Action save)
    {
        showOnCharacter = Enum.IsDefined((BoneOverlayMode)config.BonesOverlayMode) ? (BoneOverlayMode)config.BonesOverlayMode : BoneOverlayMode.All;
        posing.EveryBone = config.BonesEveryBone;
        posing.Ghosts = config.BonesOnionSkins;
        posing.Paths = config.BonesPaths;
        posing.PathRange = config.BonesPathRange;
        bonesPanel.SwapSides = !config.BonesMirrorView;
        // Only the switches changed here are saved: another workspace's own switches may be the saved ones.
        var last = ViewSwitches();
        bonesPanel.ViewChanged = () =>
        {
            var now = ViewSwitches();
            if (now == last)
                return;
            if (now.Overlay != last.Overlay) config.BonesOverlayMode = now.Overlay;
            if (now.EveryBone != last.EveryBone) config.BonesEveryBone = now.EveryBone;
            if (now.Ghosts != last.Ghosts) config.BonesOnionSkins = now.Ghosts;
            if (now.Paths != last.Paths) config.BonesPaths = now.Paths;
            if (now.PathRange != last.PathRange) config.BonesPathRange = now.PathRange;
            if (now.Mirror != last.Mirror) config.BonesMirrorView = now.Mirror;
            last = now;
            save();
        };
    }

    private (int Overlay, bool EveryBone, bool Ghosts, bool Paths, int PathRange, bool Mirror) ViewSwitches() =>
        ((int)showOnCharacter, posing.EveryBone, posing.Ghosts, posing.Paths, posing.PathRange, !bonesPanel.SwapSides);

    /// <summary>The open clip's title, for the Bones window's title; null with no editable clip open.</summary>
    internal string? ClipTitle => source?.Document != null && editor != null ? title : null;

    // ---- What the guided tours read (Ui/Tours/TourSeams) ----

    /// <summary>The clip band's menu, the sound picker or the add-layer menu drew this frame or the last.</summary>
    internal bool ClipMenuShown => clipBand.MenuShown;
    internal bool SoundPickerShown => pickers.SoundPickerShown;
    internal bool AddLayerMenuShown => canvas.AddLayerMenuShown;

    /// <summary>The length popup drew this frame or the last.</summary>
    internal bool LengthPopupShown => ImGui.GetFrameCount() - lengthShownFrame <= 1;
    private int lengthShownFrame = -10;

    /// <summary>Scrolls the lanes back to the top.</summary>
    internal void ResetCanvasScroll() => canvas.ResetScroll();

    /// <summary>The bone picked first in the Bones window and the lanes; null for none.</summary>
    internal string? PrimaryBone => posing.Selection.Primary;

    /// <summary>The Bones window's whole content; called from its draw.</summary>
    internal void DrawBones() => bonesPanel.Draw();

    /// <summary>The pose browser's whole content; called from its draw.</summary>
    internal void DrawPoseBrowser() => poseBrowser.Draw();

    internal void PoseBrowserClosed() => poseBrowser.Closed();

    /// <summary>Reads whether the live character has fingertip bones; the plugin sets it once the physics builder exists.</summary>
    internal Func<ushort?, CancellationToken, Task<HandTipFacts>>? HandTips { get => session.HandTips; set => session.HandTips = value; }

    /// <summary>Reads the bones the game's physics moves on the GPose actor, to mark them in a swing's bone list; the plugin sets it.</summary>
    internal Func<ushort?, CancellationToken, Task<ImmutableHashSet<string>?>>? PhysicsBones
    {
        get => session.ReadPhysicsBones;
        set => session.ReadPhysicsBones = value;
    }

    /// <summary>Measures your character's body for Fix clipping layers; the plugin sets it once the physics builder exists.</summary>
    internal Func<CancellationToken, Task<ClipBodyMeasure>>? MeasureClipBody { get => session.MeasureClipBody; set => session.MeasureClipBody = value; }

    /// <summary>Measures a GPose actor's body for a Fix clipping layer's partner; the plugin sets it once the physics builder exists.</summary>
    internal Func<ushort, Guid?, CancellationToken, Task<ClipBodyMeasure>>? MeasureClipPartner
    {
        get => session.MeasureClipPartner;
        set => session.MeasureClipPartner = value;
    }

    /// <summary>The measure of this actor's body as it is drawn now, for another actor's Fix clipping layer: null without a game or an actor.</summary>
    private Func<CancellationToken, Task<ClipBodyMeasure>>? ClipBodyRead()
    {
        if (session.MeasureClipPartner is not { } read || playback.ActorIndex() is not { } actor)
            return null;
        var profile = host.PartnerProfile(Key);
        return token => read(actor, profile, token);
    }

    /// <summary>Reads a GPose actor's skin openings for penetration layers; the plugin sets it once the physics builder exists.</summary>
    internal Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<BodyOpenings>>? ReadOpenings
    {
        get => session.ReadOpenings;
        set => session.ReadOpenings = value;
    }

    /// <summary>Reads where a GPose actor's soft areas' skin is for impact layers; the plugin sets it once the physics builder exists.</summary>
    internal Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<ImpactBody>>? ReadImpactBody
    {
        get => session.ReadImpactBody;
        set => session.ReadImpactBody = value;
    }

    /// <summary>The read of this actor's skin as it is drawn now, for an impact layer: null without a game, an actor or the editing skeleton.</summary>
    private Func<CancellationToken, Task<ImpactBody>>? ImpactRead()
    {
        if (session.ReadImpactBody is not { } read || playback.ActorIndex() is not { } actor || source is not { } loaded ||
            session.EditingSkeleton(loaded) is not { } skeleton)
            return null;
        var profile = host.PartnerProfile(Key);
        return token => read(actor, profile, skeleton, token);
    }

    /// <summary>A drag runs on the lanes, which Escape cancels: Escape must not also close the window then.</summary>
    internal bool HoldsEscape { get; private set; }

    // The shared state and the bone helpers under the names TimelineWorkspace.Overlay.cs reads.
    private AnimationEditService? animations => session.Animations;
    private AnimationPlayback playback => session.Playback;
    private MotionLiveDisplay? motionDisplay => session.MotionDisplay;
    private AnimationTimelineSource? source { get => session.Source; set => session.Source = value; }
    private TimelineEditor? editor { get => session.Editor; set => session.Editor = value; }
    private bool ReadOnly => session.ReadOnly;
    private AnimationTimelineSource Fresh(AnimationTimelineSource current) => session.Fresh(current);
    private bool liveWanted => timelinePreview.LiveWanted;
    private bool liveStarted => timelinePreview.LiveStarted;
    private ushort? previewActor => timelinePreview.Actor;
    private PoseSelection selection => posing.Selection;
    private void KeepSelection(SkeletonDescription skeleton) => posing.KeepSelection(skeleton);
    private (Dictionary<string, int> Index, int[][] Children) BoneTree(SkeletonDescription skeleton) => posing.BoneTree(skeleton);
    private void ClickBone(string bone, SkeletonDescription skeleton) => posing.ClickBone(bone, skeleton);
    private BonePosing.BoneFrames? FramesAt(AnimationTimelineSource loaded, TimelineDocument doc, MotionLayer layer, int frame) =>
        posing.FramesAt(loaded, doc, layer, frame);
    private List<PoseTarget>? Targets(MotionLayer layer, int frame, SkeletonDescription skeleton, AnimationTimelineSource loaded, TimelineDocument doc) =>
        posing.Targets(layer, frame, skeleton, loaded, doc);
    private static BoneState StateOf(string bone, MotionLayer? layer, int frame, IReadOnlySet<string>? animated, LayerBoneSets? layerBones) =>
        BonePosing.StateOf(bone, layer, frame, animated, layerBones);
    private LayerBoneSets? BonesOf(MotionLayer? layer, SkeletonDescription skeleton) => posing.BonesOf(layer, skeleton);
    private static string StateText(BoneState state, MotionLayer? layer) => BonePosing.StateText(state, layer);

    /// <summary>
    /// The editor's <see cref="TimelineHistory.Normalize"/> for <paramref name="source"/> on <paramref name="skeleton"/>: an edit that
    /// makes a layer move an unticked bone ticks it again. None while the skeleton is unknown. Made again only when it or the clip's tracks change.
    /// </summary>
    private Func<TimelineDocument, TimelineDocument, TimelineDocument>? Retick(AnimationTimelineSource source, SkeletonDescription? skeleton)
    {
        if (skeleton == null)
            return null;
        var clip = session.Fresh(source).Clip;
        if (retick is { } made && ReferenceEquals(made.Skeleton, skeleton) && ReferenceEquals(made.Resolution, clip.Resolution))
            return made.Retick;
        var tracks = AnimationBones.TracksOn(clip, skeleton);
        // A gesture's previews all tick against where it began: what that start's layers move is worked out once.
        (ImmutableArray<MotionLayer> Motion, HashSet<string> Moved)? start = null;
        HashSet<string> Moved(ImmutableArray<MotionLayer> motion)
        {
            if (start is { } known && known.Motion == motion)
                return known.Moved;
            var moved = MotionEdits.LayerMoved(skeleton, tracks, motion);
            start = (motion, moved);
            return moved;
        }
        Func<TimelineDocument, TimelineDocument, TimelineDocument> next = (before, after) => MotionEdits.Retick(before, after, skeleton, tracks, Moved);
        retick = (skeleton, clip.Resolution, next);
        return next;
    }
    private static Vector4 StateColour(BoneState state, MotionLayer? layer) => BonePosing.StateColour(state, layer);
    private static bool IsBelow(SkeletonDescription skeleton, int bone, int ancestor) => BonePosing.IsBelow(skeleton, bone, ancestor);
    private static float MotionEnd(AnimationTimelineSource loaded, TimelineDocument doc) => BonePosing.MotionEnd(loaded, doc);
    private bool characterAxes => boneEditor.CharacterAxes;

    // The overlay's state as the bone editor and the Bones window see it.
    bool IBonesOverlay.Shown => OverlayWanted;
    BoneOverlayMode IBonesOverlay.OnCharacter { get => showOnCharacter; set => showOnCharacter = value; }
    bool IBonesOverlay.Ik { get => gizmoIk; set => gizmoIk = value; }
    float IBonesOverlay.DragBend { get => dragBend; set => dragBend = value; }
    DragHolds IBonesOverlay.Holds => dragHolds;
    string? IBonesOverlay.GizmoWaits(MotionLayer layer, int frame, SkeletonDescription skeleton) =>
        GizmoOperation(layer, frame, skeleton, out var reason) == null ? reason : null;
    Quaternion IBonesOverlay.RootTurn(SkeletonDescription skeleton, BonePosing.BoneFrames frames) => RootTurn(skeleton, frames);

    /// <summary>The partner tracks of this clip's link layers (<see cref="PartnerLinks"/>); the same instance while none changed.</summary>
    internal MotionLinkSet Links => session.Links;

    /// <summary>Each planned link layer's state, by layer key.</summary>
    internal ImmutableDictionary<string, LinkState> LinkStates => session.LinkStates;

    /// <summary>Mirror animation on the open body clip.</summary>
    internal MirrorControl Mirror => mirror;

    /// <summary>The editor of the open body clip (not a face or an expression on its own); null without one.</summary>
    internal TimelineEditor? BodyEditor =>
        animations != null && source is { Document: not null } loaded && editor != null && editor.Document.Face == null &&
        !loaded.MotionTarget.Standalone ? editor : null;

    /// <summary>Which clip <see cref="BodyEditor"/> edits, for linked timing (<see cref="TimingLinks"/>); null without one.</summary>
    internal string? TimingClipId => BodyEditor != null && source is { } loaded ? TimelineSession.ClipKey(loaded) : null;

    /// <summary>No read, save or drag runs here: an edit from another workspace can land now.</summary>
    internal bool Settled => !session.Busy && editor is { Gesture: TimelineGesture.None, History.InGesture: false };

    /// <summary>
    /// What a link or the picker sees of this workspace before its motion is read, on the framework thread with no ImGui: null
    /// without an editable body clip (none open, a face, an expression on its own). Reads nothing and starts no read.
    /// </summary>
    internal LinkCandidate? LinkCandidate()
    {
        if (BodyEditor is not { } body || source is not { } loaded)
            return null;
        // A clip whose layers were baked in stops counting as baked once it has layers again (Edit again, or one added).
        if (session.BakedClip != null && !body.Document.Motion.IsEmpty)
            session.BakedClip = null;
        return new LinkCandidate(Key, session.ActorName(), loaded.Clip.GamePath, loaded.Clip.BindingIndex, PropMotions.RequireWhole(body.Document), session.Busy,
            session.EditingSkeleton(loaded), decode.FailedFor(loaded), session.BakedClip == TimelineSession.ClipKey(loaded));
    }

    /// <summary>
    /// What the other workspaces' links see of this one, on the framework thread with no ImGui: the <see cref="LinkCandidate"/> with
    /// the clip as it plays and the actor's size, and with <paramref name="openings"/> (some workspace has a penetration layer) the skin
    /// openings read from the actor's drawn body on that clip's skeleton, once read. Starts reading the motion, so only a workspace a link
    /// or the picker wants is asked; null without an editable body clip or while the motion is still read.
    /// </summary>
    internal LinkView? LinkView(bool openings = false)
    {
        if (LinkCandidate() is not { } candidate || decode.DecodedPose(source!) is not { } decoded)
            return null;
        var played = decode.OutputMotion(editor!, decoded);
        var (read, pending) = Openings(openings, played.Skeleton);
        return new LinkView(Key, candidate.Name, candidate.GamePath, candidate.Binding, played, candidate.Document, candidate.ReadOnly, playback.ActorScale(),
            read, pending);
    }

    /// <summary>
    /// The actor's skin openings on <paramref name="skeleton"/> while they are <paramref name="wanted"/>, and whether a read of them runs:
    /// read once per actor, draw object, skeleton, the actor's own redraws and partner profile (<see cref="OpeningMeasure"/>), only once
    /// the actor shows, the last ones standing until a redraw's read lands. A read that fails logs one warning and the layers aim at the
    /// opening bone's joint, or at the last openings read. Not wanted, the read is dropped; with the actor not drawn, nothing is pending.
    /// </summary>
    private (BodyOpenings? Openings, bool Pending) Openings(bool wanted, SkeletonDescription skeleton)
    {
        var measure = session.Openings;
        if (!wanted || session.ReadOpenings is not { } read)
        {
            measure.Drop();
            return (null, false);
        }
        void Warn(Exception error) =>
            session.Log.Warning(error, $"Couldn't read {(session.IsSelf ? "your" : "another actor's")} body for a Penetration layer.");
        if (playback.ActorIndex() is not { } actor || playback.ActorDrawObject() is var drawn && drawn == 0)
        {
            measure.Poll(Warn);
            return (measure.Current, false);
        }
        var profile = host.PartnerProfile(Key);
        // A redraw gives the actor its skeleton a few frames before its models show: the read starts once it shows, and an actor hidden
        // in GPose, which never shows, keeps its last openings and holds nothing.
        if (playback.Shown(actor))
        {
            // Penumbra may report a redraw of your posed copy under your own character's index.
            var redraws = TimelineSession.RedrawsOf(actor, ClipMeasure.OwnBody(session.IsSelf, actor) ? playback.PlayerIndex() : null);
            measure.Want(new OpeningKey(actor, drawn, skeleton.Fingerprint, redraws, profile), token => read(actor, profile, skeleton, token));
        }
        measure.Poll(Warn);
        return (measure.Current, measure.Pending);
    }

    /// <summary>
    /// A partner's link back: adds <paramref name="link"/> as a link layer named <paramref name="name"/> through this workspace's own
    /// editor, so this document gives it its key and it is one undo step here. True when it is done or can't be (no editable body
    /// clip, no room, the same link already here, a bone that can't be linked or no skeleton to tell); false while an edit runs here,
    /// to try again on the next update.
    /// </summary>
    internal bool AddLinkLayer(MotionLink link, string name)
    {
        if (source?.Document == null || editor == null)
            return true;
        // A read or save running, or a drag, here: Commit would end the drag, and the clip may still change.
        if (session.Busy || editor.Gesture != TimelineGesture.None || editor.History.InGesture)
            return false;
        // A second link of the same bones would move the bone twice as far.
        if (MotionLinks.HasLink(editor.Document.Motion, link))
            return true;
        if (session.EditingSkeleton(source) is not { } skeleton)
            return true;
        var index = MotionEvaluator.Index(skeleton);
        if (!index.TryGetValue(link.Bone, out var bone) || !LinkPicker.Linkable(skeleton, index, bone))
            return true;
        editor.Commit(MotionEdits.AddLink(editor.Document, link, name, out _));
        return true;
    }

    /// <summary>
    /// A partner's Link back for a penetration layer: adds <paramref name="penetration"/> as a penetration layer named
    /// <paramref name="name"/> through this workspace's own editor, as one undo step here. True when it is done or can't be (no editable
    /// body clip, a face, no room, the same layer already here, or a skeleton unknown or without the role's bones); false while an edit
    /// runs here, to try again on the next update.
    /// </summary>
    internal bool AddPenetrationLayer(MotionPenetration penetration, string name)
    {
        if (source?.Document == null || editor == null)
            return true;
        // A read or save running, or a drag, here: Commit would end the drag, and the clip may still change.
        if (session.Busy || editor.Gesture != TimelineGesture.None || editor.History.InGesture)
            return false;
        // A second layer of the same role, partner and opening would aim or spread twice.
        if (editor.Document.Face != null || MotionPenetrations.Has(editor.Document.Motion, penetration))
            return true;
        if (session.EditingSkeleton(source) is not { } skeleton || !MotionPenetrations.Has(skeleton, penetration.Role, penetration.Target))
            return true;
        var next = MotionEdits.AddPenetration(editor.Document, penetration, name, out var added);
        if (added.Length > 0)
            editor.Commit(next);
        return true;
    }

    /// <summary>No clip is open, being read or asked about, and no read failed: the window may open what plays now.</summary>
    internal bool Idle => animations != null && source == null && !reader.Busy && reader.Error == null && pending == PendingAction.None;

    /// <summary>The play bar acts on this workspace too: it has an editable clip and its actor is there.</summary>
    internal bool OnTransport => animations != null && source?.Document != null && editor != null && host.Waiting(Key) == null && host.Present(Key);

    /// <summary>Live is on, or waits to start.</summary>
    internal bool LiveOn => timelinePreview.LiveWanted;

    /// <summary>Why Live ended here, when it ended with an error; null otherwise.</summary>
    internal string? LiveError => timelinePreview.LiveError;

    /// <summary>
    /// Whether Live comes back here by itself: a preview is being built, which Live runs over again once it is built, or the loader
    /// waits for what it played, whose clip joins Live once it opens (Live on the clip open now would play it over the loader's), or a library
    /// save's own Back waits to put the face on its event (<see cref="ApplyLibraryUse"/>): Live comes on once the event plays it, not before.
    /// </summary>
    internal bool LiveComesBack => timelinePreview.Building || timelinePreview.LiveAfterPreview || loader.Waiting || pendingUse != null;

    /// <summary>A save that turned Live off here has ended: Live comes on again, also with no other actor live.</summary>
    internal bool LiveResumes => saveFooter.LiveAfterSave;

    /// <summary>Live comes back here by itself over the preview being built (Preview pressed while Live was on).</summary>
    internal bool LiveRelives => timelinePreview.LiveAfterPreview;

    /// <summary>A save running here turned Live off and brings it back once it ends (its kept clip, before it ended).</summary>
    internal bool LiveKeptBySave => saveFooter.KeepsLive;

    /// <summary>Why Live can't come on here now; null while it is on or can come on.</summary>
    internal string? LiveBlocked => OnTransport ? timelinePreview.LiveBlockedNow(editor!, source!) : "No animation is open.";

    /// <summary>Turns Live on or off here, for the play bar over every actor; nothing while it can't come on. Whether it acted.</summary>
    internal bool SetLive(bool on)
    {
        // The user's own press, or Live ended for every actor: the join presses a held face again (review LM3).
        joinPressed = null;
        // Turning Live off is no edit: past this clip's end in the play group (read-only) it still goes off (F3).
        if (!OnTransport || timelinePreview.LiveWanted == on || on && (session.ReadOnly || LiveBlocked != null))
            return false;
        timelinePreview.ToggleLive(editor!, source!);
        saveFooter.ForgetLive();
        return true;
    }

    // The clip and document the window's join turned Live on for here while Live came on only over a build (a face opened on its own), and
    // whether that build ran since; until Live came on (review LM3).
    private (string Clip, TimelineDocument Document, bool Built)? joinPressed;

    /// <summary>
    /// Live turned on here by the window's join (<see cref="WorkspaceChoice.LiveScene"/>). A face opened on its own builds first and has Live
    /// off until the build plays: that press is kept, so the join leaves this actor out once the build failed (<see cref="JoinHeld"/>).
    /// </summary>
    internal void JoinLive()
    {
        // Only a face opened on its own: any other clip the rules refuse now is pressed again at the next update, as before.
        if (SetLive(true) && !LiveOn && PreviewContent.Carried(source!))
            joinPressed = (TimelineSession.ClipKey(source!), editor!.Document, timelinePreview.Job);
    }

    /// <summary>
    /// Whether the window's join leaves this actor out now: its Live build the join pressed ran and failed, on the same clip and document
    /// (<see cref="WorkspaceChoice.JoinHeld"/>, review LM3). The press is forgotten once it no longer holds.
    /// </summary>
    internal bool JoinHeld()
    {
        if (joinPressed is not { } pressed)
            return false;
        // A press that waited for its turn builds later.
        if (timelinePreview.Job && !pressed.Built)
            joinPressed = pressed = pressed with { Built = true };
        var sameClip = source != null && editor != null && TimelineSession.ClipKey(source) == pressed.Clip && ReferenceEquals(editor.Document, pressed.Document);
        var (held, kept) = WorkspaceChoice.JoinHeld(true, pressed.Built, sameClip, LiveOn, LiveComesBack);
        if (!kept)
            joinPressed = null;
        return held;
    }

    /// <summary>
    /// Live turned on or off from the play bar, Stop, or an error that ended Live for every actor: a save running or ended here no
    /// longer brings its Live back, also where <see cref="SetLive"/> had nothing to do (Live already off for the save).
    /// </summary>
    internal void ForgetSaveLive() => saveFooter.ForgetLive();

    /// <summary>An outside play ended Live on every actor: Live doesn't come back here by itself over a build (review R-F2).</summary>
    internal void ForgetRelive() => timelinePreview.ForgetRelive();

    /// <summary>
    /// After the window's join this frame: a save's Live whose chance right after the save passed with Live still off is forgotten
    /// (<see cref="WorkspaceChoice.SaveLiveLapsed"/>), so it doesn't come on by itself later.
    /// </summary>
    internal void ForgetLapsedSaveLive()
    {
        if (!saveFooter.LiveAfterSave)
            return;
        var back = saveFooter.BodyGaveUp ||
                   session.ActorIndex is { } index && timelinePreview.ActorShown(index) && timelinePreview.PlaybackAvailable(out _);
        // The skeleton's match not in yet after the re-read (Live's "isn't known yet" while it is searched for) is inside the window too.
        var matching = session.Source is { } shown && session.Fresh(shown).Clip.Resolution is null or { State: SkeletonResolutionState.Searching };
        // The holds Live's toggle reads (SetLive): the re-read, a sound check, Blender's motion, past this clip's end in the play group.
        if (WorkspaceChoice.SaveLiveLapsed(saveFooter.Working, session.ReadOnly, back, matching, LiveOn || LiveComesBack))
            saveFooter.ForgetLive();
    }

    /// <summary>Builds and plays this clip's preview, now or after the build running, for the play bar over every actor.</summary>
    internal void StartPreview()
    {
        // The user's own press: Live comes on over a preview that plays, so the join presses a held face again (review LM3).
        joinPressed = null;
        if (OnTransport)
            timelinePreview.QueuePreview(editor!, source!, saveFooter.RepairTarget);
    }

    /// <summary>
    /// Another motion went in: with Live on, Live shows it and plays on from the start, nothing stopped; otherwise its preview builds and
    /// plays from the start.
    /// </summary>
    internal void PlayFromStart()
    {
        if (!OnTransport)
            return;
        editor!.Playhead = 0;
        if (LiveOn)
            timelinePreview.Replay(editor, play: true);
        else
            StartPreview();
    }

    /// <summary>A preview or Live is shown here.</summary>
    internal bool PreviewShown => timelinePreview.Fingerprint != null;

    /// <summary>The clip plays here now.</summary>
    internal bool Playing => playback.Active && !playback.Paused;

    /// <summary>The clip plays here and is paused.</summary>
    internal bool Paused => playback.Active && playback.Paused;

    /// <summary>Something here that Stop ends: a preview, Live, a build or a clip playing.</summary>
    internal bool PlaybackActive => PreviewShown || playback.Active || session.Preview.Active || timelinePreview.Building || LiveOn;

    /// <summary>The preview is being built here, or waits to be.</summary>
    internal bool PreviewBuilding => timelinePreview.Building;

    /// <summary>The clip plays in the play group with another actor's.</summary>
    internal bool InGroup => timelinePreview.InGroup;

    /// <summary>Plays or pauses here to match <paramref name="play"/>; in the play group the group does it once.</summary>
    internal void SetPlaying(bool play) => timelinePreview.SetPlaying(play);

    /// <summary>The shown preview back to frame 0: playing it plays again from there, paused it stays paused.</summary>
    internal void Replay()
    {
        if (editor != null)
            timelinePreview.Replay(editor);
    }

    /// <summary>Playing alone on the shared playhead's frame <paramref name="frame"/>, or paused there: Back to the start while a section loops.</summary>
    internal void PlayheadTo(int frame) => editor?.MoveTo(frame);

    /// <summary>Ends the preview and Live here and puts the actor back.</summary>
    internal void StopPlayback()
    {
        saveFooter.ForgetLive();
        timelinePreview.Stop();
    }

    /// <summary>The preview's and Live's notes, for the shown workspace's status line.</summary>
    internal IEnumerable<StatusNote> PlaybackNotes() => OnTransport ? timelinePreview.Notes(editor!) : [];

    /// <summary>Why Preview should be pressed for this actor; null when nothing waits or the play bar doesn't act on it.</summary>
    internal string? PreviewWanted => OnTransport ? timelinePreview.PreviewWanted(editor!, source!, saveFooter.RepairTarget) : null;

    /// <summary> Unsaved edits of an editable timeline. </summary>
    // The edits of the timeline Edit face left count too: opening another clip would lose them. So does a partner that changed
    // what a link layer follows since the last save.
    internal bool HasUnsavedChanges => (editor is { Dirty: true } || session.LinksUnsaved) && source?.Document != null || parkedEdits != null;

    /// <summary>The files of the clips with unsaved edits here: the open one's, and the one Edit face left.</summary>
    internal IEnumerable<AnimationResource> UnsavedFiles => !HasUnsavedChanges ? []
        : (source is { } open ? [open.Resource] : Enumerable.Empty<AnimationResource>()).Concat(parkedClip is { } parked ? parked.Capture.Sources : []);

    /// <summary>
    /// Edit face: opens face <paramref name="motion"/> in <paramref name="gamePath"/> on its own, for the open clip's
    /// character. The open timeline waits with its unsaved edits until Back. <paramref name="origin"/> is the face event it was opened
    /// from, which a library save can switch to the saved face (Use on this event).
    /// </summary>
    internal void OpenFace(string gamePath, string motion, FaceOrigin? origin)
    {
        if (animations is not { } service || source is not { Document: not null } current || editor == null || reader.Busy || faceAfterBuild != null)
            return;
        // Live on the clip's own file has nothing built to play on under the face: the body is built first, as Preview builds it, and the face
        // opens once that build plays (Tick; user ruling 2026-11-30).
        if (UnderlayRules.BuildsFirst(timelinePreview.CanHandOver, timelinePreview.Underlay != null, timelinePreview.LiveOnOwnFile))
        {
            faceAfterBuild = (gamePath, motion, origin);
            StartPreview();
            return;
        }
        parkedClip = (current.Capture, current.Startup);
        parkedEdits = editor.Dirty ? autosaver.Snapshot(editor) : null;
        faceOrigin = origin;
        autosaver.Parked = parkedEdits;
        // The body's build plays on under the face (user ruling 2026-11-29); else the preview ends as before.
        if (UnderlayRules.HandsOver(timelinePreview.CanHandOver, timelinePreview.Underlay != null))
            timelinePreview.HandOver();
        else
            timelinePreview.Stop();
        pending = PendingAction.None;
        pendingOpen = null;
        pendingAgain = null;
        // No read runs, so no kept edits wait for one.
        _ = autosaver.TakeWaiting();
        autosaver.Error = null;
        source = null;
        session.CatalogKey = null;
        title = TimelineCatalogBuilder.Readable(motion);
        saveFooter.ForgetMotion();
        blenderMotion.Forget();
        mirror.Forget();
        session.LoopPose.Drop();
        session.ClipMeasure.Drop();
        session.ImpactMeasure.Drop();
        session.DropExpressionFaces();
        readStartedUtc = DateTime.UtcNow;
        reader.StartFace(service, current.Capture, gamePath, motion, timelinePreview.ModGone(take: false));
    }

    /// <summary>Back from Edit face: the timeline it left, with its unsaved edits.</summary>
    private void Back()
    {
        if (parkedClip is not { } clip)
            return;
        var edits = parkedEdits;
        parkedClip = null;
        parkedEdits = null;
        faceOrigin = null;
        // The body's build a face played over plays on: the face's preview hands it back, and the body's timeline opens without a stop.
        if (timelinePreview.Underlay != null)
        {
            timelinePreview.HandOver();
            keepParkOnce = true;
        }
        if (edits != null)
            Restore(edits);
        else
            Load(clip.Capture, clip.Startup, false);
    }

    /// <summary>
    /// A face saved into a library from Edit face: with Use on this event ticked, Back to the timeline it was opened from, whose face event
    /// then plays it (<see cref="ApplyLibraryUse"/>). Ticked off, the face stays open.
    /// </summary>
    private void UseLibrarySave(LibraryFaceUse use)
    {
        if (!use.OnEvent || faceOrigin is not { } origin || parkedClip == null || reader.Busy)
            return;
        Back();
        // Back's load let go of any older one: this one waits for the timeline it reads.
        pendingUse = (use, origin);
    }

    /// <summary>
    /// Once Back's timeline is read (and its unsaved edits are back): the face event Edit face came from plays the library's face at its
    /// own length, as one more undo step (<see cref="TimelineEdits.UseLibraryFace"/>), and the bar knows the face's length at once. It waits
    /// for the read's lips to link to their sounds again (<see cref="PollLipRelink"/>), which would otherwise join that step.
    /// </summary>
    private void ApplyLibraryUse(TimelineEditor current, AnimationTimelineSource loaded)
    {
        if (pendingUse is not { } pending || reader.Busy || lipRecords != null || session.ReadOnly || current.Gesture != TimelineGesture.None ||
            current.History.InGesture)
            return;
        pendingUse = null;
        var (use, origin) = pending;
        session.SeedPackFrames(use.Pack, use.Motion, use.Frames);
        // Back lands on the body's timeline (or the expression's own one Edit face was opened from), never on a face session.
        var ev = loaded.Document is { Face: null } ? TimelineEdits.FindFaceEvent(current.Document, origin) : null;
        if (ev != null)
            current.Commit(TimelineEdits.UseLibraryFace(current.Document, ev, use.Motion, use.Pack, use.Frames,
                current.ChoosePack([use.Pack], ev.Key), current.MotionFrames));
        saveFooter.UsedLibraryFace(use, ev != null);
    }

    /// <summary>How many clips the user picked here (<see cref="Pick"/>).</summary>
    internal int ClipPicks { get; private set; }

    /// <summary>Whether it asks to discard unsaved edits before another clip opens.</summary>
    internal bool AsksDiscard => pending != PendingAction.None;

    /// <summary><see cref="Open"/> for a clip the user clicked, which the guided tours count.</summary>
    internal void Pick(AnimationCapture capture, bool startup)
    {
        ClipPicks++;
        Open(capture, startup);
    }

    /// <summary>
    /// Shows the timeline of <paramref name="capture"/>'s clip, or of its startup. The clip already
    /// shown is read again only when its file changed (<see cref="ChangedCapture"/>). With unsaved
    /// changes it first asks, inline, whether to discard them.
    /// </summary>
    internal void Open(AnimationCapture capture, bool startup)
    {
        host.Show();
        if (animations == null)
            return;
        startup &= capture.Startup != null;
        // The clip already open, such as its row in Now playing, stays as it is.
        if (Showing(capture, startup) && ChangedCapture() == null)
            return;
        LoadOrAsk(capture, startup);
    }

    /// <summary>Reads <paramref name="capture"/>'s clip; with unsaved changes it first asks, inline, whether to discard them.</summary>
    private void LoadOrAsk(AnimationCapture capture, bool startup)
    {
        // An expression opens over the body clip as Edit face does, with Back, instead of asking to lose its edits (user ruling 2026-11-29).
        if (UnderlayRules.Parks(source is { Document.Face: null, Standalone: false } && editor != null, parkedClip != null, editor is { Dirty: true },
                AnimationPresentation.IsExpression(capture)))
        {
            ParkAndOpen(capture, startup);
            return;
        }
        if (HasUnsavedChanges)
        {
            pending = PendingAction.Switch;
            pendingOpen = (capture, startup);
            pendingAgain = null;
            racePending = false;
            return;
        }
        Load(capture, startup, false);
    }

    /// <summary>
    /// Opens the expression <paramref name="capture"/> over the open body clip, which waits with its unsaved edits until Back, as Edit face
    /// leaves it; a face open over a clip set aside already is replaced, the clip staying aside. The body's build plays on under the face.
    /// </summary>
    private void ParkAndOpen(AnimationCapture capture, bool startup)
    {
        if (parkedClip == null && source is { Document: not null } current && editor != null)
        {
            parkedClip = (current.Capture, current.Startup);
            parkedEdits = editor.Dirty ? autosaver.Snapshot(editor) : null;
            autosaver.Parked = parkedEdits;
        }
        // An expression is no face event's face.
        faceOrigin = null;
        if (UnderlayRules.HandsOver(timelinePreview.CanHandOver, timelinePreview.Underlay != null))
            timelinePreview.HandOver();
        keepParkOnce = true;
        Load(capture, startup, false);
    }

    /// <summary>
    /// Opens the clip <paramref name="journal"/>'s edit saved, with that edit's bone layers back on the
    /// motion from before it (Edit again), so saving changes them instead of stacking new ones on top.
    /// With unsaved changes it asks first, like <see cref="Open"/>.
    /// </summary>
    internal void EditAgain(AnimationEditJournal journal) => EditAgain(journal, null);

    /// <summary>
    /// <see cref="EditAgain(AnimationEditJournal)"/> with <paramref name="capture"/>, the clip's capture to use;
    /// null for the best one the listener heard (see <see cref="AnimationEditService.EditAgainCapture"/>).
    /// </summary>
    private void EditAgain(AnimationEditJournal journal, AnimationCapture? capture)
    {
        host.Show();
        if (animations is not { } service || journal.Request.Timeline is not { } edit)
            return;
        capture ??= AnimationEditService.EditAgainCapture(journal, session.History, session.ActorIndex ?? journal.Request.Capture.ActorIndex);
        if (HasUnsavedChanges)
        {
            pending = PendingAction.Switch;
            pendingOpen = (capture, edit.Startup);
            pendingAgain = journal;
            racePending = false;
            return;
        }
        Load(capture, edit.Startup, false, journal);
    }

    /// <summary>
    /// Opens the clip of kept edits (a save state's, or an earlier run's) with them as unsaved edits. A base motion from a
    /// layered save comes back as after an undo to it. A body clip is read as the race it was loaded as when they were kept.
    /// </summary>
    private void Restore(TimelineAutosave kept)
    {
        host.Show();
        LoadAsRace = RaceLoads.RestoredRace(LoadAsRace, kept.AsRace, kept.Document.Face == null && !AnimationPresentation.IsExpression(kept.Capture));
        // The kept capture names the character of the run that kept it; the clip is opened on the newest capture of it.
        var capture = animations != null
            ? AnimationEditService.LatestCapture(kept.Capture, kept.Startup, session.History, session.ActorIndex ?? kept.Capture.ActorIndex)
            : kept.Capture;
        Load(capture, kept.Startup, false, afterUndo: kept.BaseHash != null);
        autosaver.Wait(kept);
    }

    /// <summary>The open clip with its edits for a save state: also a clip without edits; null with no clip read.</summary>
    internal TimelineAutosave? SaveStateClip() =>
        session.Source is { Document: not null } && session.Editor is { } open && !session.Busy ? autosaver.Snapshot(open) : null;

    /// <summary>Whether a clip is being read, or the open one is being saved, imported into or sent away.</summary>
    internal bool ClipBusy => reader.Busy || session.Source is { Document: not null } && session.Busy;

    /// <summary>Whether Edit face holds the timeline's clip and edits aside.</summary>
    internal bool EditingFace => parkedClip != null || parkedEdits != null;

    /// <summary>Whether this workspace's kept edits file holds this run's edits, not an earlier run's.</summary>
    internal bool KeepsOwnEdits => autosaver.HoldsFile;

    /// <summary>Whether a save state's clip is still being read; see <see cref="RestoreProblem"/> for how it went.</summary>
    internal bool Restoring { get; private set; }

    /// <summary>Why the last save state clip didn't come back; null when it did or none was asked.</summary>
    internal string? RestoreProblem { get; private set; }

    /// <summary>A save state's clip and edits, without asking about unsaved changes: the load asked once for all actors.</summary>
    internal void RestoreSaved(TimelineAutosave kept)
    {
        pending = PendingAction.None;
        pendingOpen = null;
        pendingAgain = null;
        parkedClip = null;
        parkedEdits = null;
        faceOrigin = null;
        Restoring = true;
        RestoreProblem = null;
        Restore(kept);
    }

    /// <summary>The game animation in this workspace's actor's base slot now; 0 for none.</summary>
    internal ushort PlayingTimeline() =>
        session.ActorIndex is { } index ? session.Playback.BaseTimelineAt(index) ?? 0 : (ushort)0;

    /// <summary>Closes the clip and plays the game animation <paramref name="timeline"/> on this workspace's actor.</summary>
    internal bool PlayVanilla(ushort timeline)
    {
        if (timeline == 0 || session.ActorIndex is not { } index)
            return false;
        Close(false);
        return timelinePreview.PlayGameClip(timeline, index);
    }

    /// <summary>Plays the game animation <paramref name="timeline"/> on the actor at <paramref name="index"/>, through the preview's door.</summary>
    internal bool PlayGameClip(ushort timeline, ushort index) => timelinePreview.PlayGameClip(timeline, index);

    /// <summary>
    /// The window closes (the window asked about unsaved changes first) or the preset went: everything this workspace runs
    /// ends and its clip closes. <paramref name="shared"/> closes the window's Bones window and pose browser too and stops a
    /// sound playing to listen to; a hidden workspace leaves them to the one shown.
    /// </summary>
    internal void Close(bool shared = true)
    {
        if (Restoring)
        {
            Restoring = false;
            RestoreProblem = "The clip closed";
        }
        pending = PendingAction.None;
        pendingOpen = null;
        pendingAgain = null;
        parkedClip = null;
        parkedEdits = null;
        faceOrigin = null;
        pendingUse = null;
        autosaver.Closed();
        loader.Reset();
        // A sound still downloading or converting can't be placed into a closed clip; stop its tools.
        pickers.CancelLink();
        livePose.ForgetNote();
        if (shared)
        {
            // The Bones window poses this window's clip; it goes with it, and so do its bones on the character.
            bonesWindow.IsOpen = false;
            // So does the pose browser, which keys into it.
            poseBrowserWindow.IsOpen = false;
            poseBrowser.Forget();
        }
        EndGizmo(true);
        timelinePreview.Stop();
        // The clip closes: a save's Live doesn't come back on it (a save running finishes on its own, one waiting for its stop's redraw
        // starts now: Poll no longer steps its wait).
        timelinePreview.ReleaseSave();
        timelinePreview.WindowClosed();
        saveFooter.ForgetLive();
        blenderMotion.Forget();
        mirror.Forget();
        decode.Forget();
        curveView.Forget();
        poseSources.Drop();
        session.LoopPose.Drop();
        session.ClipMeasure.Drop();
        session.ImpactMeasure.Drop();
        session.Openings.Drop();
        session.DropExpressionFaces();
        reader.Stop();
        source = null;
        session.CatalogKey = null;
        saveFooter.ForgetMotion();
        effectLooks.Forget();
        ForgetSounds();
        // A sound played to listen to stops being served with the window.
        if (shared)
            _ = soundPlayer?.StopAsync();
    }

    /// <summary>Another workspace shows now: a gizmo drag on this one's actor ends.</summary>
    internal void Hidden() => EndGizmo(true);

    /// <summary>
    /// The partner despawned (Despawn, GPose end, a zone change or a lost actor): Preview and Live stop and its temporary mod
    /// goes without a redraw, the actor being gone. The clip and its unsaved edits stay.
    /// </summary>
    internal void ActorGone()
    {
        EndGizmo(true);
        timelinePreview.ActorGone();
        // Preview and Live stay off at its respawn (ActorBack): a save's Live doesn't come back there either.
        saveFooter.ForgetLive();
        actorGone = true;
    }

    /// <summary>The preset spawned again: the open clip points at the new actor, so saves check it; Preview and Live stay off.</summary>
    internal void ActorBack(ushort index, ulong actorId, long address)
    {
        actorGone = false;
        session.Retarget(index, actorId, address);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (source != null || autosaver.Parked != null)
            autosaver.Flush(editor);
        pickers.CancelLink();
        propView.Leave();
        layerPanel.CancelReads();
        readAsCancel?.Cancel();
        reader.Dispose();
        decode.Forget();
        poseSources.Drop();
        poseBrowser.Closed();
        session.LoopPose.Drop();
        session.ClipMeasure.Drop();
        session.ImpactMeasure.Drop();
        session.Openings.Drop();
        session.DropExpressionFaces();
        strokeHits.Dispose();
    }

    // The stroke hits of this clip's penetration layers that have a sound, and its impact layers' hits (StrokeHitBuilds).
    private readonly StrokeHitBuilds strokeHits;

    /// <summary>
    /// The clip as it plays, which a penetration layer's strokes and an impact layer's hits are read on: only while <paramref name="body"/>'s
    /// document has a layer with a sound or an impact layer that may change the motion, as asking starts reading the motion; null while it is read.
    /// </summary>
    private MotionClip? StrokePlayed(TimelineEditor body) =>
        source != null && body.Document.Motion.Any(layer => StrokeHits.SoundOf(layer) != null || MotionImpacts.MayChange(layer)) &&
        decode.DecodedPose(source) is { } decoded
            ? decode.OutputMotion(body, decoded)
            : null;

    private bool Showing(AnimationCapture capture, bool startup)
    {
        var shown = reader.Reading ?? (source is { } current ? (current.Capture, current.Startup) : null);
        if (shown is not { } open || open.Capture.Id != capture.Id || open.Startup != startup)
            return false;
        var before = ClipOf(open.Capture, open.Startup);
        var after = ClipOf(capture, startup);
        return before.GamePath == after.GamePath && before.BindingFingerprint == after.BindingFingerprint;
    }

    private static AnimationClip ClipOf(AnimationCapture capture, bool startup) => startup && capture.Startup is { } clip ? clip : capture.Clip;

    /// <summary>
    /// The listener's newest capture of the open clip when it heard a file other than the one read and
    /// the one opened: the file changed in the mods since (<see cref="TimelineWindowViews.ChangedCapture"/>).
    /// Null when unknown, unchanged, or while a load, save or preview build runs. A preview that shows counts:
    /// captures of its temporary file are skipped, and a mod switched off under it is still a change.
    /// </summary>
    private AnimationCapture? ChangedCapture()
    {
        if (animations == null || source is not { } current || reader.Busy || saveFooter.Working ||
            session.Preview.Busy || timelinePreview.Building)
            return null;
        return TimelineWindowViews.ChangedCapture(session.History, current, sourceReadUtc);
    }

    /// <summary>
    /// The capture a Reload waiting since it played the clip opens (<see cref="TimelineWindowViews.ReloadCapture"/>), the file opened
    /// included. Null when no Reload played it yet, and while a load, save or preview build runs, as for <see cref="ChangedCapture"/>.
    /// </summary>
    private AnimationCapture? ReloadCapture()
    {
        if (animations == null || source is not { } current || reader.Busy || saveFooter.Working ||
            session.Preview.Busy || timelinePreview.Building)
            return null;
        return TimelineWindowViews.ReloadCapture(session.History, current, reloadPlayedUtc);
    }

    /// <summary>
    /// The game plays another file for the open clip now: the listener heard it (<see cref="ChangedCapture"/>), or the collection
    /// resolves the clip elsewhere (<see cref="TimelineSession.ResolvesElsewhere"/>), which also holds for an actor the listener doesn't follow.
    /// </summary>
    private bool FileMoved() => ChangedCapture() != null || session.ResolvesElsewhere && !reader.Busy && !saveFooter.Working;

    /// <summary>
    /// Whether the changed-file banner shows for <paramref name="change"/>, the file <paramref name="heard"/> heard or the collection
    /// resolves the clip to now (<see cref="TimelineWindowViews.ShowsFileChanged"/>): not while the actor is gone, nor after Close.
    /// </summary>
    private bool FileChangedShows(AnimationTimelineSource current, AnimationCapture? heard, out TimelineWindowViews.FileChange change)
    {
        change = TimelineWindowViews.ChangeOf(current, heard, session.ResolvedNow);
        return TimelineWindowViews.ShowsFileChanged(actorGone, change, ref fileChangeClosed);
    }

    /// <summary>Close, after the banner's Reload: hides the banner until another change.</summary>
    private void DrawFileChangedClose(TimelineWindowViews.FileChange change)
    {
        ImGui.SameLine();
        if (Lu.IconButton("##timeline-file-changed-close", FontAwesomeIcon.Times, "Close"))
            fileChangeClosed = change;
    }

    /// <summary>
    /// Reload for a file the listener hasn't heard: redraws the actor, since a playing clip keeps the file it loaded and a mod switched
    /// on meanwhile reaches the game only on a redraw, then plays the clip's timeline, so the listener hears the file the game plays now,
    /// and opens that capture once it comes (<see cref="ReloadOnceHeard"/>). False for a face, which plays through another clip.
    /// </summary>
    private bool PlayToReload()
    {
        if (animations is not { } service || source is not { } current || current.Standalone || current.Document?.Face != null ||
            session.ActorIndex is not { } index)
            return false;
        timelinePreview.Stop(keepPlaying: true);
        service.StartObservation();
        service.Observer.Hear(current.Clip.Timeline);
        var key = TimelineSession.ClipKey(current);
        reloadWhenHeard = key;
        reloadGivesUp = null;
        reloadPlayedUtc = null;
        reloadError = null;
        _ = RedrawToReload(index, current.Clip.Timeline, key);
        return true;
    }

    private async Task RedrawToReload(ushort index, ushort timeline, string key)
    {
        try
        {
            if (await timelinePreview.Redraw(index) is { } error)
                session.Log.Warning("The character was not redrawn for Reload: {Error}", error);
            await timelinePreview.WaitUntilShown(index, CancellationToken.None);
            await session.Framework.RunOnFrameworkThread(() =>
            {
                // Another clip opened, or the capture came, meanwhile.
                if (reloadWhenHeard != key)
                    return;
                var played = DateTime.UtcNow;
                if (timelinePreview.PlayGameClip(timeline, index))
                {
                    reloadPlayedUtc = played;
                    reloadGivesUp = Environment.TickCount64 + ReloadPatienceMs;
                    return;
                }
                reloadWhenHeard = null;
                reloadError = playback.Error.Length > 0 ? playback.Error : "Play the clip on this actor, then click Reload.";
            });
        }
        catch (Exception e)
        {
            session.Log.Warning(e, "Could not redraw the character for Reload.");
            await session.Framework.RunOnFrameworkThread(() => { if (reloadWhenHeard == key) reloadWhenHeard = null; });
        }
    }

    /// <summary>Every frame: a Reload waiting for the listener opens the new capture once it is heard, with the usual ask about edits.</summary>
    private void ReloadOnceHeard()
    {
        if (reloadWhenHeard == null)
            return;
        if (source is not { } current || TimelineSession.ClipKey(current) != reloadWhenHeard || !FileMoved())
        {
            reloadWhenHeard = null;
            return;
        }
        if (pending == PendingAction.None && (ChangedCapture() ?? ReloadCapture()) is { } heard)
        {
            reloadWhenHeard = null;
            // Not through Open: the file heard may be the one the clip was opened from, which Open takes for the clip already shown.
            host.Show();
            LoadOrAsk(heard, current.Startup && heard.Startup != null);
        }
        // The clip plays and the listener still hasn't heard another file: Reload stops waiting, so it can be pressed again.
        else if (reloadGivesUp is { } until && Environment.TickCount64 > until)
        {
            reloadWhenHeard = null;
            reloadError = "The game didn't play the new file. Click Reload again.";
        }
    }

    /// <summary>
    /// Reads the clip's timeline on a task. <paramref name="keepView"/> reloads the clip already
    /// shown after a save or undo, keeping its view and playhead. With <paramref name="again"/> the
    /// clip comes with that saved edit's bone layers back (Edit again). <paramref name="afterUndo"/> brings
    /// back the layers of the edit an undone save went back to, if there is one, as the saved state.
    /// </summary>
    private void Load(AnimationCapture capture, bool startup, bool keepView, AnimationEditJournal? again = null, bool afterUndo = false)
    {
        if (animations is not { } service)
            return;
        // A face waiting for the body's build is let go with the clip, and so is a library face waiting for its event (Back sets it after).
        faceAfterBuild = null;
        pendingUse = null;
        // An expression opening over the clip set aside, or Back to it, keeps both; any other clip lets go of the body a face played over.
        var keepPark = keepParkOnce;
        keepParkOnce = false;
        if (!keepView && !keepPark)
            timelinePreview.DropUnderlay();
        // What the loader plays keeps playing while its timeline opens, so does the body's build handed over to a face; a preview or Live ends.
        if (UnderlayRules.KeepsPlaying(playback.Active, timelinePreview.Fingerprint == null, liveWanted, timelinePreview.Building, session.Preview.Active,
                timelinePreview.Underlay != null))
            timelinePreview.StopTemporaryMod();
        else
            timelinePreview.Stop();
        pending = PendingAction.None;
        pendingOpen = null;
        pendingAgain = null;
        autosaver.DropWaiting();
        autosaver.Error = null;
        if (!keepView)
        {
            // Another clip: the timeline Edit face left is let go (opening asked first when it had edits). Back
            // cleared them first, and its parked edits keep their file until they are back. An expression opened over it keeps it.
            if (!keepPark)
            {
                if (parkedEdits != null) autosaver.Parked = null;
                parkedClip = null;
                parkedEdits = null;
                faceOrigin = null;
            }
            source = null;
            // Opened again: a closed changed-file banner shows again.
            fileChangeClosed = null;
            session.CatalogKey = null;
            title = AnimationPresentation.AnimationName(capture, startup);
            // Another clip, or this one opened afresh: its own file is the motion to edit.
            saveFooter.ForgetMotion();
            blenderMotion.Forget();
            mirror.Forget();
            session.LoopPose.Drop();
            session.ClipMeasure.Drop();
            session.ImpactMeasure.Drop();
            session.DropExpressionFaces();
        }
        // The preview's temporary mod must be gone first, or the read would get the previewed file.
        readStartedUtc = DateTime.UtcNow;
        racePending = false;
        reader.Start(service, capture, startup, keepView, again, afterUndo, timelinePreview.ModGone(take: false), LoadAsRace);
    }

    /// <summary>
    /// The race whose files this actor's body clips are read from (Load as different race), such as 201 for Midlander (Female); null for its own.
    /// Kept for the session, until set back to its own race.
    /// </summary>
    internal ushort? LoadAsRace { get; private set; }

    // A race picked while the open clip had unsaved edits: it applies once they are discarded.
    private bool racePending;
    private ushort? pendingRace;

    /// <summary>What the actor list's Load as different race menu shows for this actor.</summary>
    internal RaceLoadState RaceLoad => new(ActorRace(), LoadAsRace, !OpenWaits);

    /// <summary>The actor's race (801 for c0801): its GPose character's, else the open clip's character's; null while unknown.</summary>
    private ushort? ActorRace() =>
        (session.ActorIndex is { } index ? session.Playback.ActorRace(index) : null) ??
        (source is { } open ? RaceFit.Code(AnimationEditService.CharacterRace(open)) : null);

    /// <summary>
    /// Reads this actor's body clips from <paramref name="race"/>'s files from now on, or its own again (null). The open body clip is read again
    /// with it at once; with unsaved edits it first asks, inline, and the race applies once they are discarded.
    /// </summary>
    internal void LoadAs(ushort? race)
    {
        if (race == LoadAsRace && !racePending)
            return;
        if (animations == null || source is not { Document: { Face: null } } current || current.Standalone)
        {
            // Edit face holds the body clip's unsaved edits aside, made on its race's motion: another race reads it afresh, so it asks first.
            if (animations != null && parkedEdits != null && parkedClip is { } parked)
            {
                pending = PendingAction.Switch;
                pendingOpen = parked;
                pendingAgain = null;
                racePending = true;
                pendingRace = race;
                return;
            }
            LoadAsRace = race;
            racePending = false;
            return;
        }
        if (HasUnsavedChanges)
        {
            pending = PendingAction.Switch;
            pendingOpen = (current.Capture, current.Startup);
            pendingAgain = null;
            racePending = true;
            pendingRace = race;
            return;
        }
        LoadAsRace = race;
        Load(current.Capture, current.Startup, false);
    }

    // The lip records of the library a clip just opened plays its faces from, read off the framework thread.
    private (string Clip, Task<ImmutableArray<GeneratedLip>> Read)? lipRecords;

    /// <summary>Reads the lip records for <paramref name="doc"/> when it has lip events and sounds that could link (see <see cref="LipSyncLinks.Relink"/>).</summary>
    private void StartLipRelink(AnimationTimelineSource loaded, TimelineDocument doc)
    {
        lipRecords = null;
        if (animations is not { } service || session.CatalogKey is not { } key || doc.Events.IsDefault || !doc.Events.Any(ev => ev.Magic == "C063") ||
            !doc.Events.Any(ev => ev.Lane == TimelineLane.LipSync && ev.LipsOf == null && ev.Path.StartsWith("cfxl_", StringComparison.Ordinal)))
            return;
        var collection = loaded.Capture.CollectionId;
        var pack = doc.FacePack;
        lipRecords = (TimelineSession.ClipKey(loaded), Task.Run(() => service.GeneratedLipsAsync(collection, key.RaceCode, key.Face, pack, CancellationToken.None)));
    }

    /// <summary>
    /// Every frame: read lip records link the open clip's lips to their sounds again, an untouched clip staying unchanged, an edited one
    /// within its current undo step (<see cref="LipSyncLinks.ApplyRelink"/>).
    /// </summary>
    private void PollLipRelink()
    {
        if (lipRecords is not { } run || !run.Read.IsCompleted || editor == null || session.ReadOnly ||
            editor.Gesture != TimelineGesture.None || editor.History.InGesture)
            return;
        lipRecords = null;
        if (source == null || run.Clip != TimelineSession.ClipKey(source) || !run.Read.IsCompletedSuccessfully || run.Read.Result.IsEmpty)
            return;
        LipSyncLinks.ApplyRelink(editor, run.Read.Result);
    }

    private void PollLoad()
    {
        if (reader.Poll() is { } read)
        {
            Apply(read.Loaded, read.KeepView, read.Again, read.AfterUndo);
            Restoring = false;
        }
        else if (reader.Error != null)
        {
            autosaver.DropWaiting();
            pendingUse = null;
            if (Restoring)
                RestoreProblem = "The animation could not be read";
            Restoring = false;
        }
    }

    private void Apply(AnimationTimelineSource loaded, bool keepView, AnimationEditJournal? again = null, bool afterUndo = false)
    {
        var restore = autosaver.TakeWaiting();
        var sameClip = source != null && TimelineSession.ClipKey(source) == TimelineSession.ClipKey(loaded);
        // A clip read as another race than its capture's, read as that race again: the file's match dropped the skeleton it had, which
        // holds while the race does (vault ruling 2026-11-27). A save that rebuilt the clip for another race changed the race.
        var (kept, readAsHolds) = SkeletonChoices.OnReload(keepView, sameClip, source, loaded);
        if (!ReferenceEquals(kept, loaded.Clip.Resolution))
            loaded = TimelineSession.WithResolution(loaded, kept);
        // A save's own reload: the skeleton chosen on the clip, before or after, holds on the file the save wrote once the game plays it.
        // An undo's reload reads another file (or its save is undone); a file matched for its own binding keeps its choice here already.
        // The choice is the clip's actor's, whichever character the listener follows now.
        var lastSave = saveFooter.LastSaveId is { } saveId ? animations?.Recovery.FirstOrDefault(journal => journal.Id == saveId) : null;
        if (animations is { } service && SkeletonChoices.CarriesOnReload(keepView, sameClip, again != null, afterUndo, loaded.Standalone, loaded.FileMatched,
                loaded.Clip.SourceIdentity?.PapModel, loaded.FileModel, readAsHolds, service.Observer.ChoiceFor(loaded.Capture.ActorId, loaded.Clip),
                loaded.Clip.Resolution, lastSave, loaded.Resource.GamePath, loaded.Resource.Hash))
            service.Observer.CarryChoice(loaded.Capture, loaded.Clip, loaded.Resource.Hash);
        // The save wrote the clip's other half too (a new mod takes the loop's startup along): the skeleton chosen on that half holds on it.
        if (animations is { } carrier && SkeletonChoices.OtherHalfOnReload(keepView, sameClip, again != null, afterUndo, loaded, lastSave) is { } half)
            carrier.Observer.CarryChoice(loaded.Capture, half.Clip, half.Hash);
        // Edit again, or an undo back to a layered edit: the saved layers apply to the motion from before
        // their edit while this clip stays open. Another race's motion read from its file is no saved edit's base.
        if ((again != null || afterUndo) && loaded.LoadedAs is not { DonorPath: not null })
            saveFooter.KeepBaseOf(loaded);
        // A clip read again after this window saved bone layers into it keeps editing them on the motion
        // from before: the carried layers come back, and the base stays the motion they apply to.
        loaded = saveFooter.WithMotionBase(loaded);
        source = loaded;
        // A reload that keeps the view (after a save or an undo) doesn't preview by itself.
        previewOnLoad = loaded.Document != null && RaceLoads.NeedsPreview(loaded) && !(keepView && sameClip);
        sourceReadUtc = readStartedUtc;
        readAsLater = AnimationEditService.ReadsAsLater(loaded);
        readAsCancel?.Cancel();
        readAsLate = null;
        readAsFrom = null;
        pickers.ClipLoaded();
        session.CatalogKey = TimelineWindowViews.CatalogKey(loaded.Capture.LoadedResourcePaths, loaded.Clip.GamePath, loaded.Resource.ModRoot);
        title = AnimationPresentation.AnimationName(loaded.Capture, loaded.Startup);
        subtitle = $"{AnimationPresentation.AnimationState(loaded.Capture, loaded.Startup)} · " +
                   (loaded.Resource.ModName ?? loaded.Resource.ModDirectory ?? "Game data");
        texts.Forget();
        effectLooks.ForgetEdit();
        soundInspector.ForgetEdit();
        if (!sameClip)
        {
            // Another clip's props are others: a reload of the same clip keeps the view.
            propView.Leave();
            effectLooks.Forget();
            ForgetSounds();
            canvas.ResetScroll();
            bonesKept.ClearFilter();
            livePose.ForgetNote();
        }
        // Back after a library save (pendingUse, set only for the read Back started) keeps the save's Live, which comes on there once the face
        // event plays the saved face (LiveComesBack holds it until ApplyLibraryUse).
        saveFooter.Loaded(loaded, sameClip, again != null, libraryBack: pendingUse != null);
        // Edit again: the file holds the links as that save baked them.
        if (again != null)
            session.SavedPrints = TimelineSession.SavedPrintsOf(again);
        // After an undo (or kept edits on a layered save's base) the file is again what an earlier edit saved, whose layers came
        // back: the links are saved as that edit baked them, or not known without one.
        else if (afterUndo)
            session.SavedPrints = animations != null && loaded.LoadedAs is not { DonorPath: not null } &&
                                  AnimationEditService.SavedLayersJournal(animations.Recovery, loaded) is { } back
                ? TimelineSession.SavedPrintsOf(back) : MotionLinks.NoPrints;
        if (restore != null && !(Restoring ? TimelineAutosaver.FitsSaveState(loaded, restore) : TimelineAutosaver.Fits(loaded, restore)))
        {
            // Kept edits restored as a save state report through the load; Back from Edit face says it here.
            if (Restoring)
                RestoreProblem = "The animation changed since this save";
            else
                autosaver.Error = "The animation changed since these edits were kept, so they can't be restored.";
            autosaver.Restored(restore, offerAgain: true);
            restore = null;
        }
        // Kept cuts that don't fit their motion make the kept edits unreadable.
        try { restore?.Document.Cuts?.Validate(); }
        catch (InvalidDataException e)
        {
            session.Log.Warning(e, "Could not read the kept timeline edits.");
            if (Restoring)
                RestoreProblem = "The animation changed since this save";
            autosaver.Restored(restore!, offerAgain: false);
            restore = null;
        }
        if (loaded.Document is not { } read)
            return;
        // A file doesn't keep which sounds a penetration layer placed on its strokes: the journal of the edit that saved it holds their
        // frames (Edit again's, else the one whose layers this file holds, as after a save's own reload or an undo).
        // Another race's motion read from its file holds no saved edit's layers.
        var hitFrames = (again ?? (animations != null && loaded.LoadedAs is not { DonorPath: not null }
            ? AnimationEditService.SavedLayersJournal(animations.Recovery, loaded) : null))?.Request.Timeline?.StrokeHits;
        // Every document landing here (read, Edit again, after an undo, carried or kept edits): a partner's never holds your measured body,
        // and its layers' stroke sounds are theirs again, so placing them doesn't add a second set.
        TimelineDocument Landing(TimelineDocument document) => StrokeHits.Relink(MotionEdits.ForWorkspace(document, Key.IsSelf), hitFrames);
        // A file doesn't keep which sounds and effects were copies either: those that still match link up again.
        var doc = TimelineCopies.Relink(Landing(read));
        var carried = saveFooter.TakeCarriedLayers(loaded);
        if (carried is { Unsaved: false } saved)
            doc = Landing(saved.Document);
        if (editor == null)
        {
            editor = new TimelineEditor(doc);
            if (session.Group is { } group)
                editor.Section = group.Section;
            editor.VisibleLength = pickers.VisibleFrames;
            editor.History.SoundFrames = pickers.LipFrames;
            editor.SoundCutOf = soundFiles.SoundCutOf;
            editor.MixedLibraryName = () => session.CopiedFacesPlace();
        }
        else if (keepView && sameClip)
        {
            var view = editor.View;
            var playhead = editor.Playhead;
            editor.Reset(doc);
            editor.View = view.Clamp(TimelineEdits.Extent(doc));
            editor.Playhead = playhead;
        }
        else
        {
            editor.Reset(doc);
            if (!sameClip)
            {
                editor.UnfoldAll();
                // Its frames were another clip's. Every actor shares the section, so only the one on screen ends it.
                if (session.Group == null || host.IsShown(Key))
                    editor.Section.Clear();
            }
        }
        // Lips made from sounds aren't in the file either: their library says which sound made each (PollLipRelink).
        StartLipRelink(loaded, doc);
        // Edits brought back come back as they were; the next tick re-ticks for this clip.
        editor.History.Normalize = null;
        // After an undo the layers stay as unsaved edits: one undo step away from the file.
        if (carried is { Unsaved: true } unsaved)
            editor.Commit(Landing(unsaved.Document));
        // Kept edits come back the same way: one undo step away from the file. Fields an older build didn't
        // keep come from the file, so the edits save.
        if (restore != null)
        {
            autosaver.Restored(restore, offerAgain: false);
            saveFooter.KeepRebuild(restore.Repair, restore.RepairModel, restore.KeepOwn);
            // A library import the kept copy says isn't written may be: this window's own copy says so, or its library holds it.
            foreach (var import in restore.Imports)
                session.Imports[import.GamePath] = TimelineLibraries.Restored(import with { Files = import.Files.WithComparers(StringComparer.OrdinalIgnoreCase) },
                    session.Imports);
            saveFooter.CheckLibraryImports([.. restore.Imports.Select(import => session.Imports[import.GamePath])]);
            editor.Commit(Landing(TimelineEdits.FillFields(TimelineEdits.OntoTimeline(restore.Restored, doc, TimelineAutosaver.SameFile(loaded, restore)), doc,
                restore.Format >= TimelineAutosave.PlacesFormat)));
        }
    }

    /// <summary>
    /// Facial motions' own lengths: the catalog's, read from the game's face files, with those of the expression library
    /// the timeline loads when a mod adds it (<see cref="TimelineSession.PackFrames"/>), the face an
    /// expression plays as the collection resolves it, which a mod may have made a moving one, and a face session's face
    /// at its edited length. The same instance until any of them changes, so the layout is rebuilt only then.
    /// </summary>
    private IReadOnlyDictionary<string, int> MotionFrames(AnimationTimelineSource current, TimelineDocument document)
    {
        var known = session.Catalog.Data.MotionFrames;
        var pack = session.PackFrames(document.FacePack);
        // Faces from another set (MixedFaces) take their lengths from it too, merged once per set of reads.
        var own = document.Events.IsDefault ? [] : document.Events.Select(ev => ev.Pack).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(session.PackFrames).OfType<ImmutableDictionary<string, int>>().Where(f => f.Count > 0).ToList();
        if (own.Count > 0)
        {
            own.Add(pack ?? ImmutableDictionary<string, int>.Empty);
            if (framesOwn == null || !own.SequenceEqual(framesOwn, ReferenceEqualityComparer.Instance))
            {
                framesOwn = own;
                framesOwnMerged = own.Aggregate(ImmutableDictionary<string, int>.Empty, (merged, frames) => merged.SetItems(frames));
            }
            pack = framesOwnMerged;
        }
        if (!current.Standalone && pack is not { Count: > 0 })
            return known;
        if (!ReferenceEquals(known, framesKnown) || !ReferenceEquals(pack, framesPack) || !ReferenceEquals(current, framesSource) ||
            document.Face?.Frames != framesFace || framesMerged == null)
        {
            framesKnown = known;
            framesPack = pack;
            framesSource = current;
            framesFace = document.Face?.Frames;
            var merged = pack is { Count: > 0 } ? known.SetItems(pack) : known;
            framesMerged = current.Standalone ? merged.SetItems(current.EditedFrames(document)) : merged;
        }
        return framesMerged;
    }

    /// <summary>
    /// Every framework update while the window is open, shown or not: the reads, saves, imports, previews and Live
    /// polled, and the open clip's playback kept in step. No ImGui here: this runs outside the ImGui frame.
    /// </summary>
    internal void Tick()
    {
        if (animations == null)
            return;
        PollLoad();
        autosaver.Poll(editor);
        saveFooter.Poll();
        if (saveFooter.TakeLibraryUse() is { } use)
            UseLibrarySave(use);
        pickers.PollImport();
        timelinePreview.Poll();
        // Edit face under Live: the face opens once the body's build plays, over it.
        if (faceAfterBuild is { } face)
        {
            var wait = UnderlayRules.Waits(timelinePreview.CanHandOver, timelinePreview.Building || timelinePreview.LiveAfterPreview);
            if (wait != UnderlayRules.FaceWait.Wait)
            {
                faceAfterBuild = null;
                if (wait == UnderlayRules.FaceWait.Open)
                    OpenFace(face.GamePath, face.Motion, face.Origin);
            }
        }
        pickers.PollLengths();
        loader.PollLibrary();
        loader.Poll();
        dock.Poll();
        // Every frame: the bone rows' order, Live and the save all read the clip's match.
        session.KeepMatch();
        session.KeepFileCheck();
        ReloadOnceHeard();
        // Leaves a prop's view whose clip, editor or prop is gone, and takes its finished read.
        propView.Poll();
        if (source?.Document == null || editor == null)
        {
            // No editable clip plays through the Timeline here, so none is in the play group.
            timelinePreview.ClearMember();
            return;
        }
        PollReadAs();
        // Another race's motion shows only through a preview: built once the rebuild for the actor's race is picked and Preview can start.
        if (previewOnLoad && session.Rebuild != null && OnTransport && timelinePreview.PreviewBlocked() == null)
        {
            previewOnLoad = false;
            StartPreview();
        }
        // A pasted expression mix takes this face's changes once they are read, also while the layer panel isn't drawn.
        LayerPanel.FillMixes(editor, session.ReadOnly, () => session.ExpressionFaces(start: true));
        // A new or pasted mouth shapes layer takes this face's bases once they are read, likewise.
        LayerPanel.FillMouths(editor, session.ReadOnly, () => session.MouthShapes(start: true));
        // Other parts read the texts every frame, also while another workspace shows.
        texts.Refresh(editor.Document);
        livePose.Poll(editor, source);
        // A finished face hold or Blender read goes in here, also while another workspace shows.
        blenderMotion.Poll(editor);
        mirror.Poll();
        session.LoopPose.Poll(editor);
        session.ClipMeasure.Poll(editor, TimelineSession.ClipKey(source), session.ReadOnly, e => session.Log.Warning(e, "Couldn't measure a body for Fix clipping."));
        session.ImpactMeasure.Poll(editor, TimelineSession.ClipKey(source), session.ReadOnly, e => session.Log.Warning(e, "Couldn't read the body for an Impact layer."));
        PollLipRelink();
        // A penetration layer's stroke hits follow its strokes, and an impact layer's its hits, found on a worker and placed with no undo step.
        // A save waiting for them is the one thing busy that lets them in.
        strokeHits.Update(BodyEditor, BodyEditor is { } body ? StrokePlayed(body) : null, session.Links, session.LinkStates,
            (!session.Busy || saveFooter.WaitsForLinks && !reader.Busy) && editor.Gesture == TimelineGesture.None && !editor.History.InGesture);
        if (session.CatalogKey != null)
            session.Catalog.Request(session.CatalogKey);
        session.KeepPackFrames();
        editor.MotionFrames = MotionFrames(source, editor.Document);
        editor.FaceMotion = source.Face?.Clip.Name;
        editor.SelfWorkspace = session.IsSelf;
        editor.Workspace = Key;
        editor.ResidentMotions = session.Catalog.Data.ResidentMotions;
        editor.MotionPacks = session.Catalog.Data.MotionPacks;
        ApplyLibraryUse(editor, source);
        var editing = session.EditingSkeleton(source);
        editor.BoneOrder = editing is { } skeleton ? BoneTree(skeleton).Index : null;
        editor.History.Normalize = Retick(source, editing);
        (editor.Markers, editor.ShownMarkers) = keyMarkers.For(editor, source);
        editor.MarkerBones = editor.ShownMarkers?.Moving ?? [];
        (editor.JointMarks, editor.JointMarksCurrent) = naturalMarkers.For(editor, source);
        // A prop's view gets what its layer rows need, as the clip's editor above: the prop's bone order, and the keys of the motion
        // its layers apply to for an Edit motion keys layer. It has no events, so no motion lengths.
        if (propView.Editor is { } view)
        {
            view.SelfWorkspace = session.IsSelf;
            view.Workspace = Key;
            // Only the bones the prop lists: what a paste may bring in (TimelineEditor.PasteLayers).
            view.BoneOrder = propView.Listed;
            (view.Markers, view.ShownMarkers) = propView.Markers();
            view.MarkerBones = view.ShownMarkers?.Moving ?? [];
        }

        timelinePreview.Dragging = OverlayDragging;
        timelinePreview.FileChanged = FileMoved();
        timelinePreview.Update(editor, source);
        RebuildRetimedFace();
    }

    // The document a face was last built again for by itself under Live: a press the rules refused isn't made again.
    private TimelineDocument? retimedFor;

    /// <summary>
    /// Live over a face: a new length (Moves, Length, an undo) changes what the game plays (a face opened on its own through its carrier,
    /// an expression's through its own entry and file), which only a build shows, so the face builds again by itself, as Preview pressed,
    /// once nothing else runs.
    /// </summary>
    private void RebuildRetimedFace()
    {
        if (editor is not { Gesture: TimelineGesture.None, History.InGesture: false } current || source is not { } loaded ||
            !timelinePreview.LiveStarted || timelinePreview.Building || timelinePreview.LiveAfterPreview || session.Busy || session.ReadOnly ||
            loaded.Document?.Face == null ||
            !PreviewContent.Retimed(PreviewContent.PlayedFace(timelinePreview.LiveOverBuild, timelinePreview.BuiltFace, current.Document.Face),
                current.Document.Face) ||
            ReferenceEquals(retimedFor, current.Document))
            return;
        retimedFor = current.Document;
        timelinePreview.QueuePreview(current, loaded, saveFooter.RepairTarget);
    }

    /// <summary>
    /// A clip opened before its skeleton match came (<see cref="AnimationEditService.ReadsAsLater"/>): once the match is in, it is
    /// read as the race its motion is built for, as an open after the match reads it, while it has no edits. The read's result goes onto
    /// the clip as it is then (<see cref="AnimationEditService.WithLateReadAs"/>), and waits while a save runs.
    /// </summary>
    private void PollReadAs()
    {
        if (readAsLate is { IsCompleted: true } done && !saveFooter.Working)
        {
            readAsLate = null;
            var from = readAsFrom;
            readAsFrom = null;
            if (done.IsCompletedSuccessfully && done.Result is { } fitted && from != null && source is { } shown && !HasUnsavedChanges && !reader.Busy &&
                shown.MotionTarget.BaseMotion == null && AnimationEditService.WithLateReadAs(shown, from, fitted) is { } read)
                source = read;
            else if (done.IsFaulted)
                session.Log.Warning(done.Exception!, "Could not read the clip as the race its motion is built for.");
        }
        if (!readAsLater || readAsLate != null || animations is not { } service || source is not { } current)
            return;
        // Edits made under the header's race stay on it.
        if (HasUnsavedChanges || current.MotionTarget.BaseMotion != null)
            readAsLater = false;
        else if (current.Clip.Resolution?.State == SkeletonResolutionState.Matched && !reader.Busy && !saveFooter.Working)
        {
            readAsLater = false;
            // Off the framework thread, as a read is: the measure goes back to it for its Havok work only.
            readAsCancel = new CancellationTokenSource();
            var token = readAsCancel.Token;
            readAsFrom = current;
            readAsLate = Task.Run(() => service.ReadAsLateAsync(current, token));
        }
    }

    internal void Draw()
    {
        HoldsEscape = false;
        if (animations == null)
        {
            Lu.Banner("##timeline-unavailable", LinkUi.Severity.Warning, host.AnimationError ?? "Animation editing is unavailable.");
            if (sidePanel.Recorder is { } recorder)
            {
                ImGui.Spacing();
                recorder();
            }
            return;
        }

        var layout = host.Layout;
        var area = ImGui.GetContentRegionAvail();
        // The splitter with room on each side, so the dock and the timeline don't touch.
        var margin = Theme.Scaled(6);
        var splitter = Theme.Scaled(6) + margin * 2;
        var rest = Theme.Scaled(MainMinimum) + splitter;
        // The width set stays as it was set: a narrow window only narrows the dock while it is narrow.
        var dockWidth = layout.DockFolded ? Theme.Scaled(40) : WindowLayout.Dock(layout.DockWidth, area.X, rest, Theme.Scale);
        using (var side = ImRaii.Child("##timeline-dock", new Vector2(dockWidth, area.Y), false))
        {
            if (side.Success)
                dock.Draw(host.Waiting(Key));
        }
        ImGui.SameLine(0, margin);
        if (layout.DockFolded)
            ImGui.Dummy(new Vector2(Theme.Scaled(6), area.Y));
        else
        {
            var low = Theme.Scaled(WindowLayout.MinimumDock);
            var dragged = dockWidth;
            Lu.Splitter("##timeline-dock-splitter", ref dragged, low, Math.Max(low, Math.Min(Theme.Scaled(WindowLayout.MaximumDock), area.X - rest)), area.Y);
            if (dragged != dockWidth)
                layout.DockWidth = dragged;
        }
        ImGui.SameLine(0, margin);
        // The timeline's ids are this actor's, so its popups and child windows stay its own; the dock's are shared, so it keeps
        // its scroll and popups when the actor changes.
        using var id = ImRaii.PushId(Key.Id);
        using var main = ImRaii.Child("##timeline-main", new Vector2(0, area.Y), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (main.Success)
            DrawMain();
    }

    /// <summary>The narrowest the timeline beside the dock gets, before scaling.</summary>
    private const float MainMinimum = 560;

    /// <summary>
    /// Right of the dock: the banners, then with no clip open where to pick one; with one the header with its status panel,
    /// the action bar, the lanes beside the side panel, and the save row.
    /// </summary>
    private void DrawMain()
    {
        DrawPendingBanner();
        if (autosaver.Error is { } error)
        {
            Lu.Banner("##timeline-autosave-error", LinkUi.Severity.Error, error);
            ImGui.Spacing();
        }
        if (source == null)
        {
            DrawEmpty();
            return;
        }
        if (source.Document == null || editor == null)
        {
            DrawHeader(source);
            // Back in the header may have started reading the timeline Edit face left.
            if (source == null)
                return;
            Lu.Banner("##timeline-read-only", LinkUi.Severity.Warning,
                "This timeline can't be edited. " + (source.ReadOnlyReason ?? "Its file could not be read."));
            ImGui.Spacing();
            loader.DrawStatus(dock.JobNotes());
            return;
        }
        DrawHeader(source);
        // Back in the header may have started reading the timeline Edit face left.
        if (source == null)
            return;
        if (reader.Error is { } readError)
            Lu.Banner("##timeline-reload-error", LinkUi.Severity.Error, "Couldn't reload the timeline: " + readError);
        if (pending == PendingAction.None && ChangedCapture() is { } changed)
        {
            // Opened before the mod's file reached the game: its match never comes, so an unedited clip reads the new file. Not one
            // with saved layers back on the motion from before (Edit again): a plain read would drop them.
            if (!HasUnsavedChanges && source.MotionTarget.BaseMotion == null && source.Clip.Resolution?.State == SkeletonResolutionState.Searching)
            {
                Open(changed, source.Startup);
                return;
            }
            if (FileChangedShows(source, changed, out var change))
            {
                Lu.Banner("##timeline-file-changed", LinkUi.Severity.Info, TimelineWindowViews.FileChangedBanner(source.Resource));
                if (ImGui.Button("Reload##timeline-file-changed"))
                    Open(changed, source.Startup);
                DrawFileChangedClose(change);
                ImGui.Spacing();
            }
        }
        // Not heard yet: Reload redraws the actor and plays the clip so the listener hears the file the game plays now, then opens it.
        else if (pending == PendingAction.None && FileMoved())
        {
            if (FileChangedShows(source, null, out var moved))
            {
                Lu.Banner("##timeline-file-changed", LinkUi.Severity.Info, TimelineWindowViews.FileChangedBanner(source.Resource));
                using (ImRaii.Disabled(reloadWhenHeard != null))
                {
                    if (ImGui.Button("Reload##timeline-file-changed") && !PlayToReload())
                        reloadError = playback.Error.Length > 0 ? playback.Error : "Play the clip on this actor, then click Reload.";
                }
                DrawFileChangedClose(moved);
                if (reloadError != null)
                    Lu.HintWrapped(reloadError);
                ImGui.Spacing();
            }
        }
        else
        {
            reloadError = null;
            // The file is back to the one read (the last check says so and no other file was heard): a closed banner shows for the
            // next change, as when the mod goes off again.
            if (!session.ResolvesElsewhere && TimelineWindowViews.ChangedCapture(session.History, source, sourceReadUtc) == null)
                fileChangeClosed = null;
        }
        // Back in the header, or Reload, may have started reading a clip.
        if (source == null)
            return;
        CheckGizmo();
        // The action bar, the lanes, the curves and the side panel show a prop's view while one is open; the save row's Save and the
        // pickers stay the clip's. Until the prop's skeleton and motion are read its layers have nothing to be edited on.
        var shown = session.ShownEditor ?? editor;
        var propWaits = session.PropShown && propView.Data == null;
        toolbar.Draw(shown);
        if (session.PropShown && !propWaits && propView.Error is { } propError)
            Lu.Banner("##timeline-prop-error", LinkUi.Severity.Error, propError);

        var avail = ImGui.GetContentRegionAvail();
        if (footerHeight <= 0)
            footerHeight = ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Max(Theme.Scaled(120), avail.Y - footerHeight - ImGui.GetStyle().ItemSpacing.Y);
        if (propWaits)
            DrawPropWait(avail.X, height);
        else
            DrawBody(shown, avail.X, height);
        // Edit face in the side panel may have started reading the face.
        if (source == null)
            return;

        var footerStart = ImGui.GetCursorPosY();
        saveFooter.Draw(editor, source, session.PropShown ? PropRows.SavedWith(propView.Partner) : null);
        footerHeight = Math.Max(1, ImGui.GetCursorPosY() - footerStart);

        pickers.Draw(editor);
        linkPicker.Draw(editor, false);
        penetrationPicker.Draw(editor, false);
        session.ImpactPicker?.Draw(editor, false);
        // Keys act on what the lanes show; a prop's view sends undo and redo on to the clip's editor and shares its playhead.
        // While the prop is read the lanes aren't drawn, and the keys stay the clip's.
        shown = propWaits ? editor : session.ShownEditor ?? editor;
        var playhead = shown.Playhead;
        canvas.HandleKeys(shown, playBar.PlayKey);
        if (shown.Playhead != playhead)
            timelinePreview.PauseForStep();
        // Escape cancels a drag; it must not also close the window.
        HoldsEscape = shown.Gesture != TimelineGesture.None || editor.Gesture != TimelineGesture.None;
    }

    /// <summary>In place of the lanes while a prop's skeleton and motion are read: the wait line, or why the read failed.</summary>
    private void DrawPropWait(float width, float height)
    {
        using var body = ImRaii.Child("##timeline-prop-wait", new Vector2(width, height), true);
        if (!body.Success)
            return;
        if (propView.Error is { } error)
        {
            Lu.Banner("##timeline-prop-read-error", LinkUi.Severity.Error, error);
            return;
        }
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, PropRows.Reading);
    }

    /// <summary>
    /// No clip open: the spinner line while one is read; a read that failed, with Back when Edit face couldn't open its face;
    /// else where to pick one. Then the loader's line with the dock's job.
    /// </summary>
    private void DrawEmpty()
    {
        if (reader.Busy)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, title.Length > 0 ? $"Reading the timeline for {title}" : "Reading the timeline");
            return;
        }
        if (reader.Error is { } readError)
        {
            Lu.Banner("##timeline-load-error", LinkUi.Severity.Error,
                (reader.ErrorAgain ? "Couldn't reopen the edit. " : "Couldn't read the timeline: ") + readError);
            ImGui.Spacing();
            // A face Edit face couldn't open: the timeline it was opened from waits with its edits.
            if (parkedClip != null)
            {
                DrawBack(null);
                ImGui.Spacing();
            }
        }
        else
            Lu.EmptyState(FontAwesomeIcon.Running, "Pick an animation on the left", "Choose what's playing now, or any game animation.");
        loader.DrawStatus(dock.JobNotes());
    }

    /// <summary>Back from Edit face to the timeline it left; <paramref name="open"/> is the face open, null when it couldn't be read.</summary>
    private void DrawBack(AnimationTimelineSource? open)
    {
        if (parkedClip is not { } parked)
            return;
        var can = TimelineWindow.CanGoBack(open, editor is { Dirty: true }, reader.Busy);
        using (ImRaii.Disabled(!can))
        {
            if (ImGui.SmallButton("Back##timeline-face-back"))
                Back();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!can && !reader.Busy ? "Save or undo your face changes first."
                : $"Back to {AnimationPresentation.AnimationName(parked.Capture, parked.Startup)}.");
    }

    /// <summary>
    /// The header, two lines tall: the Live switch; Back after Edit face, the clip's name, which clears the selection, and
    /// under it its state and mod; then the status panel; on the right the frame and the time over the total, which open the length popup. A
    /// timeline that can't be edited shows its name alone.
    /// </summary>
    private void DrawHeader(AnimationTimelineSource current)
    {
        var style = ImGui.GetStyle();
        var start = ImGui.GetCursorPos();
        var height = ImGui.GetFrameHeight() * 2 + style.ItemSpacing.Y;
        var editable = current.Document != null && editor != null;
        var left = start.X;
        if (editable)
        {
            var switchWidth = SwitchWidth();
            DrawLive(editor!, new Vector2(switchWidth, height));
            ImGui.SetCursorPos(new Vector2(start.X + switchWidth + Theme.Scaled(6), start.Y));
            DrawPreview(current, new Vector2(switchWidth, height));
            left = start.X + switchWidth * 2 + Theme.Scaled(6) + Theme.Scaled(10);
        }
        // The frame and time first, so the name knows where to stop.
        var timeLeft = editable ? DrawTime(editor!, start.Y, height) : ImGui.GetContentRegionMax().X;
        if (editable && TimelineWindowViews.ReplacementShown(editor!.Document, editor.FixedLength))
            timeLeft = DrawReplacement(editor, start.Y, height, timeLeft);
        var room =Math.Max(Theme.Scaled(40), timeLeft - Theme.Scaled(12) - left);
        // Editable, the name takes at most half; the status panel the rest, so notes never move what is below.
        var nameRoom = editable ? room / 2 : room;

        ImGui.SetCursorPos(new Vector2(left, start.Y));
        if (parkedClip != null)
        {
            DrawBack(current);
            ImGui.SameLine(0, Theme.Gap);
        }
        // A prop's view is named after the prop, and says whose clip it is on where the clip's state and mod are.
        var prop = editable && session.PropShown ? propView.Name : null;
        var shownTitle = prop ?? title;
        var shownSubtitle = prop != null ? PropRows.Header(propView.Partner, title) : subtitle;
        Lu.Icon(prop != null ? FontAwesomeIcon.Tools : current.Standalone || current.Document?.Face != null ? FontAwesomeIcon.Smile : FontAwesomeIcon.Running,
            Theme.AnimationKind);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        bool name;
        var nameWidth = Math.Max(1, Math.Min(ImGui.CalcTextSize(shownTitle).X, left + nameRoom - ImGui.GetCursorPosX()));
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Label))
            name = ImGui.Selectable(shownTitle + "##timeline-clip-name", false, ImGuiSelectableFlags.None, new Vector2(nameWidth, 0));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(editor != null ? shownTitle + "\nClick to clear the selection." : shownTitle);
        if (name)
            (prop != null ? session.ShownEditor : editor)?.ClearSelection();
        var nameEnd = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        ImGui.SetCursorPos(new Vector2(left, start.Y + ImGui.GetFrameHeight() + style.ItemSpacing.Y));
        ImGui.AlignTextToFramePadding();
        var at = ImGui.GetCursorScreenPos();
        ImGui.PushClipRect(at, at + new Vector2(nameRoom, ImGui.GetFrameHeight()), true);
        ImGui.TextColored(Theme.Muted, shownSubtitle);
        ImGui.PopClipRect();
        if (editable)
            DrawStatusPanel(Math.Max(nameEnd, left + Math.Min(ImGui.CalcTextSize(shownSubtitle).X, nameRoom)) + Theme.Scaled(16),
                left + room, start.Y, height);
        ImGui.SetCursorPos(new Vector2(start.X, start.Y + (editable ? height : ImGui.GetFrameHeight() * 2) + style.ItemSpacing.Y));
    }

    /// <summary>
    /// The header's status panel from <paramref name="from"/> to <paramref name="to"/>, as tall as the header: work running,
    /// errors, warnings and the kept notices, one line each, scrolling past two.
    /// </summary>
    private void DrawStatusPanel(float from, float to, float top, float height)
    {
        if (to - from < 1)
            return;
        ImGui.SetCursorPos(new Vector2(from, top));
        using var panel = ImRaii.Child("##timeline-status", new Vector2(to - from, height));
        if (panel.Success)
            statusLine.Draw("##timeline", (session.PropShown ? TimelineToolbar.ViewNotes(session.ShownEditor!) : [])
                .Concat(toolbar.Notes(editor!)).Concat(timelinePreview.Notes(editor!)).Concat(dock.JobNotes())
                .Concat(host.OtherNotes(Key)));
    }

    /// <summary>The line under "Live off".</summary>
    private const string LiveOffHint = "Click to show edits";

    /// <summary>The line under "LIVE".</summary>
    private const string LiveOnHint = "Playing animation";

    /// <summary>The Live and Preview switches' width: room for their longest fixed text, so they keep their size as they change.</summary>
    private static float SwitchWidth() => Math.Max(Theme.Scaled(96),
        new[] { LiveOffHint, LiveOnHint, TimelineWindowViews.PreviewHint, TimelineWindowViews.PreviewBuiltHint }.Max(text => ImGui.CalcTextSize(text).X) + Theme.Scaled(20));

    /// <summary>
    /// Preview, as big as Live beside it: builds every actor's edited clip and plays it. Outlined in purple once a preview was
    /// built for this clip, in amber while the character waits for one to show the clip as it is; greyed while it can't
    /// start, saying why.
    /// </summary>
    private void DrawPreview(AnimationTimelineSource current, Vector2 size)
    {
        var (refused, blocked) = timelinePreview.PreviewRefused();
        var built = timelinePreview.BuiltOnce(current);
        var wanted = host.Transport.PreviewWanted;
        var (enabled, hint, tip) = TimelineWindowViews.PreviewSwitch(refused, blocked, wanted, timelinePreview.Job, timelinePreview.Waiting, built);
        var at = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton("##timeline-preview", size) && enabled;
        Tours.TourTargets.Mark(Tours.TourTargetIds.HeaderPreview);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (hovered)
            ImGui.SetTooltip(tip);
        var draw = ImGui.GetWindowDrawList();
        var rounding = Theme.Scaled(6);
        var alpha = enabled ? 1f : .45f;
        var edge = wanted != null ? Theme.Warning : built ? Theme.PreviewBuilt : Theme.Info;
        draw.AddRectFilled(at, at + size, TimelineUi.U32(Theme.WithAlpha(edge, .1f + (hovered && enabled ? .1f : 0))), rounding);
        draw.AddRect(at, at + size, TimelineUi.U32(Theme.WithAlpha(edge, (built || wanted != null ? 1f : .6f) * alpha)), rounding, ImDrawFlags.None, Theme.Scaled(2));
        const string label = "Preview";
        var line = ImGui.GetTextLineHeight();
        string glyph;
        float glyphWidth;
        using (LinkUi.Fonts.Icons())
        {
            glyph = FontAwesomeIcon.Video.ToIconString();
            glyphWidth = ImGui.CalcTextSize(glyph).X;
        }
        var gap = Theme.Scaled(5);
        var top = at.Y + (size.Y - line * 2 - Theme.Scaled(2)) / 2;
        var labelLeft = at.X + (size.X - glyphWidth - gap - ImGui.CalcTextSize(label).X) / 2;
        using (LinkUi.Fonts.Icons())
            draw.AddText(new Vector2(labelLeft, top), TimelineUi.U32(Theme.WithAlpha(edge, alpha)), glyph);
        draw.AddText(new Vector2(labelLeft + glyphWidth + gap, top), TimelineUi.U32(Theme.WithAlpha(Theme.Text, alpha)), label);
        draw.AddText(new Vector2(at.X + (size.X - ImGui.CalcTextSize(hint).X) / 2, top + line + Theme.Scaled(2)),
            TimelineUi.U32(Theme.WithAlpha(Theme.Muted, alpha)), hint);
        if (clicked)
            host.Transport.Preview();
    }

    /// <summary>
    /// The Live switch, big and <paramref name="size"/>, for every actor at once: a red dot and "Live off" while off, green
    /// "LIVE" and "Playing animation" while on; greyed while it can come on for none, saying why.
    /// </summary>
    private void DrawLive(TimelineEditor current, Vector2 size)
    {
        var transport = host.Transport;
        var on = transport.AnyLive;
        var blocked = on ? null : transport.LiveBlocked;
        var enabled = (on || blocked == null) && !session.ReadOnly;
        var at = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton("##timeline-live", size) && enabled;
        Tours.TourTargets.Mark(Tours.TourTargetIds.HeaderLive);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (hovered)
            ImGui.SetTooltip(TimelineWindowViews.LiveTip(on, transport.LiveActors, blocked));
        var draw = ImGui.GetWindowDrawList();
        var rounding = Theme.Scaled(6);
        var alpha = enabled ? 1f : .45f;
        var colour = on ? Theme.Success : Theme.Error;
        draw.AddRectFilled(at, at + size, TimelineUi.U32(Theme.WithAlpha(colour, (on ? .32f : .1f) + (hovered && enabled ? .1f : 0))), rounding);
        draw.AddRect(at, at + size, TimelineUi.U32(Theme.WithAlpha(colour, (on ? 1f : .6f) * alpha)), rounding, ImDrawFlags.None, Theme.Scaled(2));
        var label = on ? "LIVE" : "Live off";
        var hint = on ? LiveOnHint : LiveOffHint;
        var line = ImGui.GetTextLineHeight();
        var dot = Theme.Scaled(4);
        var labelWidth = ImGui.CalcTextSize(label).X + dot * 2 + Theme.Scaled(5);
        var top = at.Y + (size.Y - line * 2 - Theme.Scaled(2)) / 2;
        var labelLeft = at.X + (size.X - labelWidth) / 2;
        draw.AddCircleFilled(new Vector2(labelLeft + dot, top + line / 2), dot, TimelineUi.U32(Theme.WithAlpha(on ? Theme.Success : Theme.Error, alpha)));
        draw.AddText(new Vector2(labelLeft + dot * 2 + Theme.Scaled(5), top), TimelineUi.U32(Theme.WithAlpha(Theme.Text, alpha)), label);
        // Long actor names are cut at the switch's edge, never drawn past it.
        var pad = Theme.Scaled(6);
        draw.PushClipRect(at + new Vector2(pad, 0), at + size - new Vector2(pad, 0), true);
        draw.AddText(new Vector2(Math.Max(at.X + pad, at.X + (size.X - ImGui.CalcTextSize(hint).X) / 2), top + line + Theme.Scaled(2)),
            TimelineUi.U32(Theme.WithAlpha(Theme.Muted, alpha)), hint);
        draw.PopClipRect();
        if (clicked)
            transport.ToggleLive();
    }

    /// <summary>
    /// The frame over the total frames and the time over the total time, right-aligned at the header's top, <paramref name="height"/>
    /// tall; a click opens the length popup. Each number sits in a slot as wide as the total's, and the time shows whole seconds
    /// while it plays, so the text keeps still. Returns where it starts.
    /// </summary>
    private float DrawTime(TimelineEditor current, float top, float height)
    {
        // While the clip drives the playhead (a preview, Live, Follow or the play group), whole seconds.
        var pair = TimelineWindowViews.TimePair(current.Playhead, current.Document.Length, current.PlayTime != null);
        var frameSlot = ImGui.CalcTextSize(pair.Frames).X;
        var timeSlot = ImGui.CalcTextSize(pair.Length).X;
        var frameTail = ImGui.CalcTextSize(" / " + pair.Frames).X;
        var timeTail = ImGui.CalcTextSize(" / " + pair.Length).X;
        var width = Math.Max(frameSlot + frameTail, timeSlot + timeTail);
        var left = ImGui.GetContentRegionMax().X - width;
        ImGui.SetCursorPos(new Vector2(left, top));
        if (ImGui.InvisibleButton("##timeline-time", new Vector2(width, height)))
            ImGui.OpenPopup("##timeline-length");
        Tours.TourTargets.Mark(Tours.TourTargetIds.HeaderTime);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(current.FixedLength ? "An expression's timeline has a fixed length."
                : current.Document.LengthChanged ? TimelineWindowViews.NewLengthTip(current.PlayOnLength && current.Document.HasClip)
                : "Click to change the length.");
        var total = current.Document.LengthChanged ? Theme.Warning : Theme.Muted;
        var line = ImGui.GetTextLineHeight();
        var gap = (height - line * 2) / 3;
        var right = left + width;
        TimeLine(new Vector2(right - frameTail - ImGui.CalcTextSize(pair.Frame).X, top + gap), pair.Frame, Theme.Text);
        TimeLine(new Vector2(right - frameTail, top + gap), " / " + pair.Frames, total);
        TimeLine(new Vector2(right - timeTail - ImGui.CalcTextSize(pair.Time).X, top + gap * 2 + line), pair.Time, Theme.Text);
        TimeLine(new Vector2(right - timeTail, top + gap * 2 + line), " / " + pair.Length, total);
        using (var popup = ImRaii.Popup("##timeline-length"))
        {
            if (popup.Success)
            {
                lengthShownFrame = ImGui.GetFrameCount();
                lengthPopup.Draw(current);
            }
        }
        return left;
    }

    /// <summary>
    /// The box left of the frame and time while a motion plays in place of the clip's (from Blender, imported, or a still pose): where it
    /// came from over its action or held frame, <paramref name="height"/> tall, ending before <paramref name="right"/>. A click
    /// asks whether to remove it; Remove goes back to the clip's own motion as one undo step. Returns where it starts.
    /// </summary>
    private float DrawReplacement(TimelineEditor current, float top, float height, float right)
    {
        var replacement = current.Document.Replacement!.Origin!;
        var (title, detail) = TimelineWindowViews.ReplacementBadge(replacement);
        string glyph;
        float glyphWidth, glyphHeight;
        using (LinkUi.Fonts.Icons())
        {
            glyph = (replacement.Kind switch
            {
                ReplacementKind.Still => FontAwesomeIcon.Pause,
                ReplacementKind.Appended => FontAwesomeIcon.Plus,
                _ => FontAwesomeIcon.Download,
            }).ToIconString();
            glyphWidth = ImGui.CalcTextSize(glyph).X;
            glyphHeight = ImGui.GetTextLineHeight();
        }
        var pad = Theme.Scaled(10);
        var gap = Theme.Scaled(6);
        var textWidth = Math.Min(Math.Max(ImGui.CalcTextSize(title).X, ImGui.CalcTextSize(detail).X), Theme.Scaled(180));
        var size = new Vector2(pad * 2 + glyphWidth + gap + textWidth, height);
        var left = right - Theme.Scaled(12) - size.X;
        ImGui.SetCursorPos(new Vector2(left, top));
        var at = ImGui.GetCursorScreenPos();
        var enabled = !session.ReadOnly;
        var clicked = ImGui.InvisibleButton("##timeline-replacement", size) && enabled;
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (hovered)
            ImGui.SetTooltip(enabled ? TimelineWindowViews.ReplacementTip(replacement) : TimelineToolbar.Busy);
        var draw = ImGui.GetWindowDrawList();
        var rounding = Theme.Scaled(6);
        var edge = Theme.PreviewBuilt;
        draw.AddRectFilled(at, at + size, TimelineUi.U32(Theme.WithAlpha(edge, .14f + (hovered && enabled ? .12f : 0))), rounding);
        draw.AddRect(at, at + size, TimelineUi.U32(Theme.WithAlpha(edge, enabled ? 1f : .45f)), rounding, ImDrawFlags.None, Theme.Scaled(2));
        using (LinkUi.Fonts.Icons())
            draw.AddText(new Vector2(at.X + pad, at.Y + (size.Y - glyphHeight) / 2), TimelineUi.U32(edge), glyph);
        var line = ImGui.GetTextLineHeight();
        var textLeft = at.X + pad + glyphWidth + gap;
        var textTop = at.Y + (size.Y - line * 2 - Theme.Scaled(2)) / 2;
        // A long action name is cut at the box's edge.
        draw.PushClipRect(new Vector2(textLeft, at.Y), at + size - new Vector2(pad, 0), true);
        draw.AddText(new Vector2(textLeft, textTop), TimelineUi.U32(Theme.Text), title);
        draw.AddText(new Vector2(textLeft, textTop + line + Theme.Scaled(2)), TimelineUi.U32(Theme.Muted), detail);
        draw.PopClipRect();
        if (clicked)
            ImGui.OpenPopup("##timeline-replacement-remove");
        using (var popup = ImRaii.Popup("##timeline-replacement-remove"))
        {
            if (popup.Success)
            {
                ImGui.TextUnformatted(TimelineWindowViews.ReplacementQuestion(replacement));
                Lu.Hint(TimelineWindowViews.ReplacementRemoveHint);
                ImGui.Spacing();
                bool remove;
                // A mirrored motion's layers are mirrored back with it, which takes the skeleton.
                using (ImRaii.Disabled(session.ReadOnly || MirrorEdits.On(current.Document) && mirror.FlipNow() == null))
                    remove = ImGui.Button("Remove");
                if (remove)
                {
                    current.DropReplacement(mirror.FlipNow());
                    ImGui.CloseCurrentPopup();
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    ImGui.CloseCurrentPopup();
            }
        }
        return left;
    }

    /// <summary>One piece of the header's frame and time, at <paramref name="at"/> in the window.</summary>
    private static void TimeLine(Vector2 at, string text, Vector4 colour)
    {
        ImGui.SetCursorPos(at);
        ImGui.TextColored(colour, text);
    }

    /// <summary> The inline question before unsaved changes are lost: Discard or Keep editing, never a modal. </summary>
    private void DrawPendingBanner()
    {
        if (pending == PendingAction.None)
            return;
        if (pendingOpen is not { } next)
            return;
        var text = pendingAgain == null && source != null && next.Capture.Id == source.Capture.Id && next.Startup == source.Startup
                ? "This timeline has unsaved changes. Reload and discard them?"
            : $"This timeline has unsaved changes. Open {AnimationPresentation.AnimationName(next.Capture, next.Startup)} and discard them?";
        Lu.Banner("##timeline-unsaved", LinkUi.Severity.Warning, text);
        if (ImGui.Button("Discard"))
            Discard();
        ImGui.SameLine();
        if (ImGui.Button("Keep editing"))
        {
            pending = PendingAction.None;
            pendingOpen = null;
            pendingAgain = null;
            racePending = false;
        }
        ImGui.Spacing();
    }

    private void Discard()
    {
        if (pendingOpen is not { } next)
        {
            pending = PendingAction.None;
            return;
        }
        if (racePending)
            LoadAsRace = pendingRace;
        Load(next.Capture, next.Startup, false, pendingAgain);
    }

    /// <summary> The lanes on the left, the curves under them when shown, and the side panel on the right, with a splitter between them. </summary>
    private void DrawBody(TimelineEditor current, float width, float height)
    {
        var layout = host.Layout;
        var splitter = Theme.Scaled(6);
        if (layout.SideWidth <= 0)
            layout.SideWidth = Theme.Scaled(340);
        var minimumCanvas = Theme.Scaled(320);
        var minimumProperties = Theme.Scaled(260);
        // The width set stays as it was set: a narrow window only narrows the panel while it is narrow.
        var side = Math.Clamp(layout.SideWidth, minimumProperties, Math.Max(minimumProperties, width - minimumCanvas - splitter));
        var canvasWidth = Math.Max(Theme.Scaled(120), width - side - splitter);
        // An expression's own timeline has no bones to draw.
        var curves = curveView.Shown && current.Document.Layered;
        var strip = curves ? curveView.Height(height) : 0;
        using (ImRaii.Group())
        {
            canvas.Draw(current, new Vector2(canvasWidth, Math.Max(1, height - strip - (curves ? ImGui.GetStyle().ItemSpacing.Y : 0))));
            if (curves)
                curveView.Draw(current, new Vector2(canvasWidth, strip));
        }
        ImGui.SameLine(0, 0);
        var dragged = canvasWidth;
        Lu.Splitter("##timeline-splitter", ref dragged, minimumCanvas, Math.Max(minimumCanvas, width - minimumProperties - splitter), height);
        if (dragged != canvasWidth)
            layout.SideWidth = side - (dragged - canvasWidth);
        ImGui.SameLine(0, 0);
        using var panel = ImRaii.Child("##timeline-properties", new Vector2(0, height), true);
        if (panel.Success && source != null)
        {
            // A look or sound edit still open on the clip ends on the clip's editor, also while a prop's view shows.
            if (editor != null && !ReferenceEquals(current, editor))
            {
                effectLooks.EndEdit(editor);
                soundInspector.EndEdit(editor);
            }
            sidePanel.Draw(current);
        }
    }

    /// <summary> Forgets the sounds read for another clip. </summary>
    private void ForgetSounds()
    {
        soundFiles.Forget();
        session.ForgetPathOrigins();
        // A save's check of the mod, or its question, belongs to the clip it was for.
        soundSave.Forget();
        // So is a listen's error.
        soundInspector.Forget();
    }
}
