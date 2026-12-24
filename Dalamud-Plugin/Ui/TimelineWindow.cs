using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui;

/// <summary>
/// The Timeline window: it hosts a <see cref="TimelineWorkspace"/> per actor, each with its own clip, edits, preview and
/// Live, and shows one of them. It keeps what the workspaces share: the Bones window, the bones on the character, the
/// pose browser, the shortcut keys and the pose thumbnails. Every workspace is ticked on the framework update while the
/// window is open, so a hidden or collapsed one keeps running.
/// </summary>
public sealed class TimelineWindow : LinkUi.ToolWindow, IDisposable, ITimelineHost, ITimelineTransport
{
    private readonly WorkspaceServiceFactory services;
    private readonly WorkspaceServices selfServices;
    private readonly IFramework framework;
    private readonly Dictionary<WorkspaceKey, TimelineWorkspace> workspaces = [];
    private readonly BonesWindow bonesWindow;
    private readonly BonesOverlay overlayWindow;
    private readonly PoseBrowserWindow poseBrowserWindow;
    private readonly ModPresetWindow modPresetWindow;
    private readonly PoseThumbnails poseThumbnails;
    private readonly ShortcutKeys keys;
    private readonly FreeCamera freeCamera;
    private readonly string? animationError;
    // The layout every workspace shares, so switching actors keeps it.
    private readonly WindowLayout layout = new();
    // Save to, the mod name and All races every workspace's save row shares.
    private readonly TimelineSaveSettings saveSettings = new();
    // Save every actor: its popup and the saves it runs in turn.
    private readonly SaveBatch saveBatch;
    private Func<bool>? mainListens;
    // The dialogs Now playing's rows open, such as Send animation to Blender; drawn every frame.
    private Action? drawDialogs;
    // What the plugin attached, replayed into every workspace this window makes.
    private Action? recorder;
    private Main.AnimationDelivery? blender;
    private (Action Draw, Func<int> Playing)? playingNow;
    // The dock's actors; null until the partner spawner is attached.
    private ActorList? actors;
    // Saves and loads the scene; null until the partner spawner is attached.
    private SaveStateLoad? saveStates;
    // Every actor's kept edits, asked about once the window opens; null until the partner spawner is attached.
    private KeptScene? kept;
    private (Configuration Config, Action Save)? poseFolders;
    private Func<ushort?, CancellationToken, Task<HandTipFacts>>? handTips;
    private Func<ushort?, CancellationToken, Task<System.Collections.Immutable.ImmutableHashSet<string>?>>? physicsBones;
    private Func<CancellationToken, Task<ClipBodyMeasure>>? measureClipBody;
    private Func<ushort, Guid?, CancellationToken, Task<ClipBodyMeasure>>? measureClipPartner;
    private Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<BodyOpenings>>? readOpenings;
    private Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<ImpactBody>>? readImpactBody;
    // The save history Undo last save goes through: the log it finds its save in and the shared undo; null until the plugin attaches them.
    private (Services.History.HistoryLog Log, Services.History.HistoryUndoFlow Flow)? history;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly ITargetManager targets;
    // The spawned partners, whose presets get workspaces of their own; null until the plugin attaches them.
    private PartnerService? partners;
    // Slappy & Grabby's pairs for the action bar's Slappy popup; null until the plugin attaches Slappy's IPC.
    private SlappyPairs? slappy;
    // Tells the main window which partner shows (null for you): Playing now names it and the recorder records it.
    private Action<string?>? showingPartner;
    private string? shownPartner;
    // Each partner workspace's spawn its clip is tied to; none while the partner is despawned.
    private readonly Dictionary<WorkspaceKey, int> tied = [];
    // Presets deleted since the last framework update, whose workspaces go then.
    private readonly List<Guid> deleted = [];
    // Link backs asked for since the last framework update, added to their workspaces then.
    private readonly List<(WorkspaceKey Partner, MotionLink Link, string Name, string Path, int Binding)> linkBacks = [];
    // Penetration layers' Link backs asked for since the last framework update, added to their workspaces then.
    private readonly List<(WorkspaceKey Partner, MotionPenetration Penetration, string Name, string Path, int Binding)> penetrationBacks = [];
    // The partner tracks of every workspace's link layers, built after the workspaces' own update.
    private readonly PartnerLinks links;
    // Keeps synced layers the same across the actors' clips.
    private readonly LayerSync layerSync = new();
    // Puts partners on your other side while your clip and theirs are mirrored.
    private readonly MirrorPlaces mirrorPlaces;
    private readonly TimingLinks timingLinks = new();
    // The actors Live was on for after the last update: one of them whose Live ended with an error since ends it for every actor.
    private HashSet<WorkspaceKey> wasLive = [];
    // Since when the window, just opened with no clip, waits to open what plays now; null once it did or gave up.
    private DateTime? pickPlaying;
    // How long it waits for the listener to hear what plays.
    private static readonly TimeSpan PickPatience = TimeSpan.FromSeconds(3);
    // The window's close waits for the question about unsaved changes; Discard confirms it.
    private bool closeAsked;
    private bool closeConfirmed;
    // The header's Keys button was clicked: the key map opens on the next draw.
    private bool keyMapAsked;
    // The last draw took Space from the game (TimelineWorkspace.HandleGameSpace); until the next framework update.
    private bool gameSpace;
    // The window drew since the last framework update: when it didn't (the UI hidden), Space plays from the update (HiddenSpace).
    private bool drewSinceUpdate;
    // This update took Space from the game while nothing drew (TimelineWorkspace.HandleHiddenSpace).
    private bool hiddenSpace;
    private bool disposed;

    // The canvas reads the wheel itself; the window around it must not scroll.
    internal TimelineWindow(WorkspaceServiceFactory services, string? animationError, IFramework framework, ITextureProvider textures, IKeyState keyState,
        IObjectTable objects, IClientState clientState, ITargetManager targets, IGameInteropProvider interop)
        : base("Timeline###XIVInstantEditTimeline", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.services = services;
        this.framework = framework;
        this.animationError = animationError;
        this.objects = objects;
        this.clientState = clientState;
        this.targets = targets;
        selfServices = services.For(WorkspaceKey.Self);
        mirrorPlaces = new MirrorPlaces(preset => partners?.Placement(preset), PlaceMirrored);
        links = new PartnerLinks((error, message) => selfServices.Log.Warning(error, message));
        bonesWindow = new BonesWindow(this);
        overlayWindow = new BonesOverlay(this);
        poseBrowserWindow = new PoseBrowserWindow(this);
        modPresetWindow = new ModPresetWindow(this, () => Animations);
        poseThumbnails = new PoseThumbnails(textures);
        keys = new ShortcutKeys(keyState, framework);
        // After the shortcut keys' update and before the free camera's, which asks SpacePlays.
        framework.Update += HiddenSpace;
        freeCamera = new FreeCamera(interop, framework, clientState, keyState, selfServices.Log);
        saveBatch = new SaveBatch(saveSettings, InListOrder, () => Animations, preset => ((ITimelineHost)this).ActorName(preset),
            Present, (error, message) => selfServices.Log.Warning(error, message));
        Shown = Workspace(WorkspaceKey.Self);
        // While the bones show on the character, Space plays there (TimelineWorkspace.HandleCharacterKeys); else while the last draw took
        // it from the game (HandleGameSpace): this update's ShortcutKeys.Take took it already, which it doesn't with Ctrl or Alt held.
        // With nothing drawn, while this update took it (HiddenSpace).
        freeCamera.SpacePlays = () => hiddenSpace || Shown.OverlayWanted ||
                                      gameSpace && !ShortcutKeys.Down(VirtualKey.CONTROL) && !ShortcutKeys.Down(VirtualKey.MENU);

        Size = new Vector2(1240, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(900, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        AllowPinning = true;
        RespectCloseHotkey = true;
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.InfoCircle, "Keys", () => keyMapAsked = true));
        framework.Update += OnUpdate;
    }

    /// <summary>The workspace the window shows.</summary>
    internal TimelineWorkspace Shown { get; private set; }

    private AnimationEditService? Animations => selfServices.Animations;

    WindowLayout ITimelineHost.Layout => layout;
    TimelineSaveSettings ITimelineHost.SaveSettings => saveSettings;
    // Shown is set once the first workspace is made, so it can be null while that one is built.
    bool ITimelineHost.IsShown(WorkspaceKey key) => Shown?.Key == key;
    bool ITimelineHost.KeptRead(WorkspaceKey key) => kept?.MayKeep(key.Preset) ?? true;
    string? ITimelineHost.OptionActorName(WorkspaceKey key) => key.IsSelf ? ActorLabels.You : NameOf(key);
    ITimelineTransport ITimelineHost.Transport => this;
    BonesWindow ITimelineHost.Bones => bonesWindow;
    PoseBrowserWindow ITimelineHost.Poses => poseBrowserWindow;
    ShortcutKeys ITimelineHost.Keys => keys;
    FreeCamera ITimelineHost.FreeCamera => freeCamera;
    SlappyPairs? ITimelineHost.Slappy => slappy;

    /// <summary>The free camera, which /ie cam also turns on and off.</summary>
    internal FreeCamera FreeCamera => freeCamera;
    PoseThumbnails ITimelineHost.Thumbnails => poseThumbnails;
    string? ITimelineHost.AnimationError => animationError;

    /// <summary>The actor as the window names it: "You", or the partner's name.</summary>
    private string NameOf(WorkspaceKey key) => services.For(key).ActorName();

    /// <summary>The workspace the GPose target shows: a spawned partner's own, else yours.</summary>
    private WorkspaceKey ShownKey()
    {
        if (partners == null)
            return WorkspaceKey.Self;
        var target = targets.GPoseTarget is ICharacter { Address: not 0 } character ? character.ObjectIndex : (ushort?)null;
        return WorkspaceChoice.Shown(clientState.IsGPosing, target, partners.PresetAt);
    }

    /// <summary>
    /// Ties each partner workspace to its actor: a despawn ends its Preview and Live, a spawn again points its clip at the new
    /// actor. Its clip and unsaved edits stay either way.
    /// </summary>
    private void TieActors()
    {
        if (partners == null)
            return;
        foreach (var (key, workspace) in workspaces)
        {
            if (key.Preset is not { } preset)
                continue;
            var view = partners.Find(preset);
            var spawn = view is { Stage: PartnerStage.Ready } ? view.Spawn : (int?)null;
            if (tied.TryGetValue(key, out var was) && spawn != was)
            {
                workspace.ActorGone();
                tied.Remove(key);
            }
            if (spawn is { } now && !tied.ContainsKey(key))
            {
                if (AnimationRuntime.Identity(objects[view!.ObjectIndex]) is { } actor)
                    workspace.ActorBack(actor.Index, actor.ActorId, actor.Address);
                tied[key] = now;
            }
        }
    }

    void ITimelineHost.DrawActors(bool folded)
    {
        if (actors == null)
            return;
        if (folded)
            actors.DrawFolded();
        else
            actors.Draw();
    }

    /// <summary>The workspaces the play bar acts on, the shown one first: each with an editable clip whose actor is there.</summary>
    private List<TimelineWorkspace> Transported() =>
        [.. workspaces.Values.Where(workspace => workspace.OnTransport).OrderBy(workspace => ReferenceEquals(workspace, Shown) ? 0 : 1)];

    IReadOnlyList<string> ITimelineTransport.LiveActors => [.. Transported().Where(workspace => workspace.LiveOn).Select(workspace => NameOf(workspace.Key))];

    bool ITimelineTransport.AnyLive => Transported().Any(workspace => workspace.LiveOn);

    string? ITimelineTransport.LiveBlocked =>
        Transported() is var on && on.Any(workspace => workspace.LiveOn || workspace.LiveBlocked == null) ? null : Shown.LiveBlocked;

    void ITimelineTransport.ToggleLive()
    {
        var all = Transported();
        var on = !all.Any(workspace => workspace.LiveOn);
        var forgetRelive = WorkspaceChoice.ReliveForgotten(!on, Scene(all));
        foreach (var workspace in all)
            workspace.SetLive(on);
        // Turned off, an actor building over Live doesn't bring it back once built (review M1): SetLive had nothing to do there.
        if (forgetRelive)
            ForgetRelive();
        // An actor that can't come on yet joins once it can (JoinLive). A save's Live doesn't come back after this, also where
        // SetLive had nothing to do: an actor saving now has Live off already.
        ForgetSaveLive();
    }

    /// <summary>The play bar's actors for <see cref="WorkspaceChoice"/>'s Live decisions.</summary>
    private static List<WorkspaceChoice.LiveActor> Scene(List<TimelineWorkspace> all) =>
    [
        .. all.Select(workspace => new WorkspaceChoice.LiveActor(workspace.Key, workspace.LiveOn, workspace.LiveError != null, workspace.LiveComesBack,
            workspace.LiveResumes, workspace.LiveRelives, workspace.LiveKeptBySave)),
    ];

    /// <summary>No workspace brings Live back by itself over a build (<see cref="TimelineWorkspace.ForgetRelive"/>).</summary>
    private void ForgetRelive()
    {
        foreach (var workspace in workspaces.Values)
            workspace.ForgetRelive();
    }

    /// <summary>No workspace brings back the Live a save turned off (<see cref="TimelineWorkspace.ForgetSaveLive"/>).</summary>
    private void ForgetSaveLive()
    {
        foreach (var workspace in workspaces.Values)
            workspace.ForgetSaveLive();
    }

    /// <summary>
    /// Keeps Live one state for every actor (<see cref="WorkspaceChoice.LiveScene"/>): while it is on for one, it comes on for each other
    /// actor as soon as it can there; an actor whose Live ended with an error ends it for all. A save's Live comes back once the save ends.
    /// </summary>
    private void JoinLive()
    {
        var all = Transported();
        // A face on its own whose Live build the join pressed failed is left out (JoinHeld, review LM3).
        var scene = Scene(all).Select((actor, at) => actor with { Held = all[at].JoinHeld() }).ToList();
        var (endAll, join) = WorkspaceChoice.LiveScene(wasLive, scene);
        foreach (var workspace in all)
        {
            if (endAll && workspace.LiveOn)
                workspace.SetLive(false);
            else if (!endAll && join.Contains(workspace.Key))
                workspace.JoinLive();
        }
        // Ended for all, an actor building over Live doesn't bring it back once built (review M1).
        if (WorkspaceChoice.ReliveForgotten(endAll, scene))
            ForgetRelive();
        if (endAll)
            ForgetSaveLive();
        // A save's Live that had its chance right after the save, this join included, and didn't come on is forgotten.
        foreach (var workspace in all)
            workspace.ForgetLapsedSaveLive();
        wasLive = [.. all.Where(workspace => workspace.LiveOn).Select(workspace => workspace.Key)];
    }

    void ITimelineTransport.Preview()
    {
        foreach (var workspace in Transported())
            workspace.StartPreview();
    }

    string? ITimelineTransport.PreviewWanted =>
        Transported().Select(workspace => workspace.PreviewWanted is { } why ? ReferenceEquals(workspace, Shown) ? why : $"{NameOf(workspace.Key)}: {why}" : null)
            .FirstOrDefault(why => why != null);

    bool ITimelineTransport.Playing => Transported().Any(workspace => workspace.Playing);

    bool ITimelineTransport.AnyShown => Transported().Any(workspace => workspace.PreviewShown);

    bool ITimelineTransport.AnyActive => Transported().Any(workspace => workspace.PlaybackActive);

    IEnumerable<TimelineWorkspace> ITimelineHost.Workspaces => workspaces.Values;

    void ITimelineHost.SaveEveryActor(WorkspaceKey pressed) => saveBatch.Begin(pressed);

    /// <summary>Every workspace, you first, then the partners as the Partners page lists them: Save every actor's order.</summary>
    private IReadOnlyList<TimelineWorkspace> InListOrder()
    {
        var presets = partners?.Store.Presets.Select(preset => preset.Id).ToList() ?? [];
        return [.. workspaces.Values.OrderBy(workspace => workspace.Key.Preset is { } id ? presets.IndexOf(id) is >= 0 and var at ? at + 1 : int.MaxValue : 0)];
    }

    void ITimelineTransport.PlayPause()
    {
        var all = Transported();
        var play = !all.Any(workspace => workspace.Playing);
        foreach (var workspace in all)
            if (!play || workspace.PreviewShown)
                workspace.SetPlaying(play);
    }

    void ITimelineTransport.FromStart()
    {
        // While a section loops, its start is the start.
        if (selfServices.Group.Section.Start is > 0 and var section && Transported().Any(workspace => workspace.PreviewShown))
        {
            selfServices.Group.ToSection(section / (float)TimelineDocument.Fps);
            foreach (var workspace in Transported().Where(workspace => workspace.PreviewShown && !workspace.InGroup))
                workspace.PlayheadTo(section);
            return;
        }
        // The play group plays all its clips again at once: one of them asks it.
        var grouped = false;
        foreach (var workspace in Transported().Where(workspace => workspace.PreviewShown))
        {
            if (workspace.InGroup)
            {
                if (grouped)
                    continue;
                grouped = true;
            }
            workspace.Replay();
        }
    }

    void ITimelineTransport.Stop()
    {
        foreach (var workspace in Transported())
            workspace.StopPlayback();
        ForgetSaveLive();
    }

    IEnumerable<StatusNote> ITimelineHost.OtherNotes(WorkspaceKey self) =>
        Transported().Where(workspace => workspace.Key != self).SelectMany(workspace => workspace.PlaybackNotes()
            .Select(note => note with { Key = workspace.Key.Id + ":" + note.Key, Text = $"{NameOf(workspace.Key)}: {note.Text}" }));

    /// <summary>
    /// The Physics window's walk or run is about to play through <paramref name="playback"/> on the actor at <paramref name="actor"/>: each
    /// workspace playing through that playback (it takes it, whatever actor that workspace plays on) or on that actor ends its preview and
    /// Live first, keeping what plays, as a loader play does (cell 23). Returns the removals of their temporary mods still running, which
    /// the walk waits for; null when none runs.
    /// </summary>
    internal Task? OutsidePlay(AnimationPlayback playback, ushort actor)
    {
        Task? stopping = null;
        var endedLive = false;
        foreach (var workspace in workspaces.Values)
        {
            if (!ReferenceEquals(workspace.Session.Playback, playback) && workspace.Preview.Actor != actor)
                continue;
            // Its Live on, or off and coming back by itself (over a build, after a save), ends with this play: on every actor (R-F2, F2). A save's
            // Live there is forgotten, as by a Stop.
            endedLive |= WorkspaceChoice.EndedByOutsidePlay(workspace.LiveOn, workspace.LiveRelives, workspace.LiveResumes, workspace.LiveKeptBySave);
            workspace.ForgetSaveLive();
            if (workspace.Preview.OutsidePlay() is { } stop)
                stopping = stopping == null ? stop : Task.WhenAll(stopping, stop);
        }
        AfterOutsidePlay(endedLive);
        return stopping;
    }

    void ITimelineHost.AfterOutsidePlay(bool endedLive) => AfterOutsidePlay(endedLive);

    /// <summary>
    /// A Live an outside play ended ends on every actor (<see cref="WorkspaceChoice.OutsidePlayEndsLive"/>), also where it is off but comes back by
    /// itself: off on each as the Live toggle turns it off, its return over a build forgotten and a save's Live with it, so <see cref="JoinLive"/>
    /// has none to join (cell 23, user 2026-11-26; review R-F2). Not through the toggle, which turns Live on for all while it is on for none. The
    /// other actors keep a built preview, as the toggle keeps it. An outside play that ended no Live ends nothing.
    /// </summary>
    private void AfterOutsidePlay(bool endedLive)
    {
        var all = Transported();
        // Another actor's running save that keeps its Live counts too (review LM1).
        if (!WorkspaceChoice.OutsidePlayEndsLive(endedLive, Scene(all)))
            return;
        foreach (var workspace in all)
            workspace.SetLive(false);
        ForgetRelive();
        ForgetSaveLive();
    }

    /// <summary>What <paramref name="key"/>'s workspace does now, for the dock's dot by its actor.</summary>
    private ActorActivity Activity(WorkspaceKey key)
    {
        if (!workspaces.TryGetValue(key, out var workspace))
            return ActorActivity.Idle;
        return workspace.Preview.LiveWanted ? ActorActivity.Live
            : workspace.Session.Playback.Active && !workspace.Session.Playback.Paused ? ActorActivity.Playing
            : ActorActivity.Idle;
    }

    /// <summary>Makes the GPose character at <paramref name="index"/> the GPose target, which shows its workspace.</summary>
    private void Target(int index)
    {
        if (objects[index] is { Address: not 0 } actor)
            targets.GPoseTarget = actor;
    }

    string? ITimelineHost.Waiting(WorkspaceKey key) =>
        key.Preset is { } preset && partners?.Find(preset) is { Stage: not PartnerStage.Ready } view ? TimelineWindowViews.Spawning(view.Name) : null;

    // A partner is in the scene while its workspace is tied to its spawn (TieActors).
    bool ITimelineHost.Present(WorkspaceKey key) => Present(key);

    private bool Present(WorkspaceKey key) => key.IsSelf || tied.ContainsKey(key);

    /// <summary>
    /// The spawned partners, whose presets get workspaces of their own, and how the main window learns which partner shows
    /// (null for you).
    /// </summary>
    internal void AttachPartnerService(PartnerService service, Action<string?> showing)
    {
        partners = service;
        showingPartner = showing;
        saveStates = new SaveStateLoad(service, Workspace, () => workspaces.Values.ToArray(), () => Shown, () => Animations, selfServices.Group,
            PartnerMoved, RetargetToActor, (error, message) => selfServices.Log.Warning(error, message), () => poseFolders);
        kept = new KeptScene(saveStates, service, () => Animations, Workspace, () => workspaces.Values.ToArray(),
            (error, message) => selfServices.Log.Warning(error, message));
        if (IsOpen)
            kept.Opened();
        actors = new ActorList(service, () => Shown.Key, Target, Activity,
            key => workspaces.TryGetValue(key, out var workspace) ? workspace.Props : [],
            key => workspaces.TryGetValue(key, out var workspace) ? workspace.ShownProp : null,
            (key, set) =>
            {
                if (workspaces.TryGetValue(key, out var workspace))
                    workspace.ShowProp(set);
            },
            HasUnsaved, PresetDeleted, PartnerMoved, saveStates.DrawButtons,
            key => Workspace(key).RaceLoad, (key, race) => Workspace(key).LoadAs(race));
    }

    /// <summary>Slappy &amp; Grabby's IPC, for the action bar's Slappy popup.</summary>
    internal void AttachSlappy(Services.ISlappy ipc) =>
        slappy = new SlappyPairs(ipc, () => clientState.IsGPosing, SlappyActors,
            index => index >= 0 && index < objects.Length && objects[index] is { Address: not 0 } actor
                ? ActorLabels.Label(actor.Name.TextValue, objects.LocalPlayer?.Name.TextValue)
                : null,
            index => SlappyBodies.At(objects, index));

    /// <summary>
    /// The actors the Slappy popup offers: You, the actor your workspace plays on in GPose (<see cref="WorkspaceChoice.SelfIndex"/>),
    /// then each spawned partner that is ready and not hidden, by preset name as the actor list shows them.
    /// </summary>
    private IReadOnlyList<SlappyActor> SlappyActors()
    {
        var offered = new List<SlappyActor>();
        if (SelfIndex() is { } self)
            offered.Add(new SlappyActor(self, TimelineWindowViews.PinYou, true));
        if (partners == null)
            return offered;
        foreach (var preset in partners.Store.Presets.OrderBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase))
            if (partners.Find(preset.Id) is { Stage: PartnerStage.Ready } view && partners.Actors.Visible(view.ObjectIndex) != false)
                offered.Add(new SlappyActor(view.ObjectIndex, view.Name));
        return offered;
    }

    /// <summary>The actor your workspace plays on in GPose (<see cref="WorkspaceChoice.SelfIndex"/>); null for none.</summary>
    private ushort? SelfIndex()
    {
        var target = targets.GPoseTarget is ICharacter { Address: not 0 } character ? character.ObjectIndex : (ushort?)null;
        return WorkspaceChoice.SelfIndex(clientState.IsGPosing, target, index => partners?.PresetAt(index), WorkspaceActors.Posed(objects));
    }

    /// <summary>The preset's partner was moved to you: its playback stops holding the draw offset it found.</summary>
    private void PartnerMoved(Guid preset)
    {
        mirrorPlaces.Forget(preset);
        OffsetCleared(preset);
    }

    private void OffsetCleared(Guid preset)
    {
        if (workspaces.TryGetValue(new WorkspaceKey(preset), out var workspace))
            workspace.Session.Playback.OffsetCleared();
    }

    /// <summary>Whether the preset's workspace has unsaved edits, for the Partners page's Delete question.</summary>
    internal bool HasUnsaved(Guid preset) => workspaces.TryGetValue(new WorkspaceKey(preset), out var workspace) && workspace.HasUnsavedChanges;

    /// <summary>
    /// The preset was deleted (from the Partners page, inside a workspace's draw): its workspace, its kept edits and its services
    /// go on the next framework update.
    /// </summary>
    internal void PresetDeleted(Guid preset) => deleted.Add(preset);

    /// <summary>The workspace of <paramref name="key"/>, made with what the plugin attached the first time it is asked for.</summary>
    private TimelineWorkspace Workspace(WorkspaceKey key)
    {
        if (workspaces.TryGetValue(key, out var found))
            return found;
        var made = new TimelineWorkspace(key, services.For(key), this);
        made.AttachRecorder(recorder);
        if (blender != null)
            made.AttachBlender(blender);
        if (playingNow is { } playing)
            made.AttachPlayingNow(playing.Draw, playing.Playing);
        if (poseFolders is { } folders)
            made.AttachPoseFolders(folders.Config, folders.Save);
        made.HandTips = handTips;
        made.PhysicsBones = physicsBones;
        made.MeasureClipBody = measureClipBody;
        made.MeasureClipPartner = measureClipPartner;
        made.ReadOpenings = readOpenings;
        made.ReadImpactBody = readImpactBody;
        if (history is { } attached)
            made.Footer.AttachHistory(attached.Log, attached.Flow);
        workspaces[key] = made;
        made.Session.Group?.Add(made.Preview);
        return made;
    }

    // Every workspace keeps running while the window is open, collapsed or not, shown or not.
    private void OnUpdate(IFramework _)
    {
        // After the free camera's own update, which asked SpacePlays: Space is taken for it again only by the next draw.
        gameSpace = false;
        DropDeleted();
        slappy?.DropUnfit();
        if (!IsOpen || Animations is not { } animations)
            return;
        // The listener runs while this window is open: the loader and the clip's skeleton choice read it.
        animations.StartObservation();
        TieActors();
        SyncShown();
        TellShown(Shown.Key.IsSelf ? null : NameOf(Shown.Key));
        // A copy: a workspace's poll may make the workspaces of partners never shown yet.
        foreach (var workspace in workspaces.Values.ToArray())
            workspace.Tick();
        // After the save rows' own poll: Save every actor starts its next actor once the one before it ended.
        saveBatch.Poll();
        JoinLive();
        PickPlaying(animations);
        mirrorPlaces.Update(MirrorStateOf(WorkspaceKey.Self), [.. tied.Keys.Select(key => (key.Preset!.Value, MirrorStateOf(key)))]);
        // The links read each clip as this frame's update left it.
        AddLinkBacks();
        AddPenetrationBacks();
        // Clips with the same timing carry each other's timing edits.
        var timed = workspaces.Values.Where(workspace => workspace.BodyEditor != null && workspace.TimingClipId != null).ToList();
        timingLinks.Update([.. timed.Select(workspace =>
            new TimingSide(workspace.Key, workspace.BodyEditor!, workspace.Settled, workspace.TimingClipId!, NameOf(workspace.Key)))]);
        foreach (var workspace in timed)
            workspace.BodyEditor!.Timing = timingLinks;
        layerSync.Update([.. workspaces.Values.Where(workspace => workspace.BodyEditor != null)
            .Select(workspace => new SyncSide(workspace.Key, workspace.BodyEditor!, workspace.Settled))], Shown.Key);
        links.Update(workspaces.Values, clientState.IsGPosing, PresetExists);
        saveStates?.Update();
        kept?.Update();
        // After every workspace's own update, so every clip it plays again starts on this framework frame.
        selfServices.Group.Update();
    }

    /// <summary>The window opens on what plays now, unless a clip is opened first, and asks once about the edits an earlier run kept.</summary>
    public override void OnOpen()
    {
        pickPlaying = DateTime.UtcNow;
        kept?.Opened();
    }

    /// <summary>
    /// After the window opened with no clip, opens the shown actor's playing animation (its loop, not its startup) once the
    /// listener hears it; gives up when a clip opens or nothing plays for a few seconds.
    /// </summary>
    private void PickPlaying(AnimationEditService animations)
    {
        // Kept edits being read or asked about open their own clips.
        if (pickPlaying is not { } since || kept?.Holds == true)
            return;
        if (!Shown.Idle || DateTime.UtcNow - since > PickPatience)
        {
            pickPlaying = null;
            return;
        }
        if (AnimationRows.Build(animations.Observer.History).FirstOrDefault(row => row.Group == AnimationGroup.Playing && !row.Startup) is not { } playing)
            return;
        pickPlaying = null;
        Shown.Open(playing.Capture, false);
    }

    /// <summary>Whether the partner preset still exists.</summary>
    private bool PresetExists(Guid preset) => partners?.Store.Presets.Any(known => known.Id == preset) == true;

    IReadOnlyList<LinkView> ITimelineHost.LinkPartners(WorkspaceKey self)
    {
        links.Want(self);
        return [.. links.Views.Where(view => view.Key != self && Present(view.Key))];
    }

    LinkView? ITimelineHost.LinkView(WorkspaceKey key) => links.Views.FirstOrDefault(view => view.Key == key);

    // A despawned partner's clip stays open for a respawn, but isn't offered as a target.
    IReadOnlyList<LinkCandidate> ITimelineHost.LinkCandidates(WorkspaceKey self) =>
        [.. links.Candidates.Where(candidate => candidate.Key != self && Present(candidate.Key))];

    bool ITimelineHost.HasLinkPartner(WorkspaceKey self) => links.Candidates.Any(candidate => candidate.Key != self && Present(candidate.Key));

    IReadOnlyList<MirrorSide> ITimelineHost.MirrorWith(WorkspaceKey self) =>
        [.. workspaces.Values.Where(workspace => workspace.Key != self && Present(workspace.Key) && workspace.Mirror.Open)
            .Select(workspace => new MirrorSide(workspace.Key, NameOf(workspace.Key), workspace.Mirror))];

    void ITimelineHost.Mirror(IReadOnlyList<WorkspaceKey> keys, bool mirrored)
    {
        foreach (var key in keys)
            if (workspaces.TryGetValue(key, out var workspace))
                workspace.Mirror.Set(mirrored);
    }

    /// <summary>Whether the actor's clip plays mirrored, for its place; null without a clip, or while that changes or a scene is restored.</summary>
    private bool? MirrorStateOf(WorkspaceKey key) =>
        workspaces.TryGetValue(key, out var workspace) && workspace is { Restoring: false, Mirror: { Open: true, Busy: false } mirror } ? mirror.State : null;

    private bool PlaceMirrored(Guid preset, Vector3 offset, float yaw)
    {
        if (partners?.Place(preset, offset, yaw) is { } refusal)
        {
            selfServices.Log.Warning($"Could not move a partner to the mirrored spot: {refusal}");
            return false;
        }
        OffsetCleared(preset);
        return true;
    }

    Guid? ITimelineHost.PartnerProfile(WorkspaceKey key) => key.Preset is { } preset ? partners?.ProfileOn(preset) : null;

    bool? ITimelineHost.OnYourSpot(WorkspaceKey key) =>
        key.Preset is { } preset && partners?.Placement(preset) is var (offset, yaw) ? Services.Actors.PartnerPlacement.OnYourSpot(offset, yaw) : null;

    // From the presets, not the workspaces' services, which a preset without a workspace would build.
    string? ITimelineHost.ActorName(Guid? preset) =>
        preset is not { } id ? "You"
        : partners?.Store.Presets.FirstOrDefault(known => known.Id == id) is { } stored ? partners.Find(id)?.Name ?? stored.Name
        : null;

    IReadOnlyList<string> ITimelineHost.LinkedBy(WorkspaceKey self) =>
        links.Candidates.FirstOrDefault(candidate => candidate.Key == self) is { } mine
            ? TimelineWindowViews.LinkedBy(links.Candidates.Where(candidate => candidate.Key != self && Present(candidate.Key)).Select(candidate => (candidate.Name, candidate.Document)),
                self.Preset, mine.GamePath, mine.Binding)
            : [];

    void ITimelineHost.AddLinkBack(WorkspaceKey partner, MotionLink link, string name, string expectedPath, int expectedBinding) =>
        linkBacks.Add((partner, link, name, expectedPath, expectedBinding));

    /// <summary>
    /// The link backs asked for since the last update, outside any draw: each through its workspace's own editor while that clip is
    /// still the one the link names; one waiting on an edit there tries again on the next update.
    /// </summary>
    private void AddLinkBacks()
    {
        if (linkBacks.Count == 0)
            return;
        var waiting = new List<(WorkspaceKey, MotionLink, string, string, int)>();
        foreach (var back in linkBacks)
        {
            if (!workspaces.TryGetValue(back.Partner, out var workspace) || workspace.Session.Source?.Clip is not { } clip ||
                !string.Equals(clip.GamePath, back.Path, StringComparison.OrdinalIgnoreCase) || clip.BindingIndex != back.Binding)
                continue;
            if (!workspace.AddLinkLayer(back.Link, back.Name))
                waiting.Add(back);
        }
        linkBacks.Clear();
        linkBacks.AddRange(waiting);
    }

    void ITimelineHost.AddPenetrationBack(WorkspaceKey partner, MotionPenetration penetration, string name, string expectedPath, int expectedBinding) =>
        penetrationBacks.Add((partner, penetration, name, expectedPath, expectedBinding));

    /// <summary>
    /// The penetration layers' Link backs asked for since the last update, as <see cref="AddLinkBacks"/> adds a link's: each through its
    /// workspace's own editor while that clip is still the one the layer names; one waiting on an edit there tries again on the next update.
    /// </summary>
    private void AddPenetrationBacks()
    {
        if (penetrationBacks.Count == 0)
            return;
        var waiting = new List<(WorkspaceKey, MotionPenetration, string, string, int)>();
        foreach (var back in penetrationBacks)
        {
            if (!workspaces.TryGetValue(back.Partner, out var workspace) || workspace.Session.Source?.Clip is not { } clip ||
                !string.Equals(clip.GamePath, back.Path, StringComparison.OrdinalIgnoreCase) || clip.BindingIndex != back.Binding)
                continue;
            if (!workspace.AddPenetrationLayer(back.Penetration, back.Name))
                waiting.Add(back);
        }
        penetrationBacks.Clear();
        penetrationBacks.AddRange(waiting);
    }

    /// <summary>Tells the main window which partner shows, null for you: Playing now names it and the recorder records it.</summary>
    private void TellShown(string? partner)
    {
        if (partner == shownPartner)
            return;
        shownPartner = partner;
        showingPartner?.Invoke(partner);
    }

    /// <summary>
    /// The workspaces of presets deleted since the last update go, outside any draw: the actor is already despawned, so
    /// first as a despawn, then closed, leaving the shared Bones window and pose browser alone unless that workspace showed.
    /// </summary>
    private void DropDeleted()
    {
        if (deleted.Count == 0)
            return;
        foreach (var preset in deleted)
        {
            var key = new WorkspaceKey(preset);
            if (workspaces.Remove(key, out var workspace))
            {
                var shown = ReferenceEquals(Shown, workspace);
                if (shown)
                    Shown = Workspace(WorkspaceKey.Self);
                workspace.Session.Group?.Remove(workspace.Preview);
                workspace.ActorGone();
                workspace.Close(shown);
                workspace.Dispose();
            }
            tied.Remove(key);
            try { Animations?.Journals.ClearAutosave(key.Id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { selfServices.Log.Warning(e, "Could not remove a partner's kept timeline edits."); }
            services.Release(key);
        }
        deleted.Clear();
    }

    /// <summary>Shows the GPose target's workspace, made the first time that partner is the target.</summary>
    private TimelineWorkspace SyncShown()
    {
        var shown = Workspace(ShownKey());
        if (!ReferenceEquals(shown, Shown))
        {
            Shown.Hidden();
            Shown = shown;
        }
        return shown;
    }

    public void DrawFileDialog()
    {
        // A copy: a save state's dialog makes the workspaces of partners never shown yet.
        foreach (var workspace in workspaces.Values.ToArray())
            workspace.DrawFileDialog();
    }

    /// <summary>Points a restored clip at the actor its workspace has now, as a respawn does.</summary>
    private void RetargetToActor(TimelineWorkspace workspace)
    {
        if (workspace.Session.ActorIndex is { } index && AnimationRuntime.Identity(objects[index]) is { } actor)
            workspace.ActorBack(actor.Index, actor.ActorId, actor.Address);
    }

    /// <summary>The main window's live pose recorder, which sends to Blender through it; the dock's Blender tab shows it.</summary>
    internal void AttachRecorder(Action? recorderPanel)
    {
        recorder = recorderPanel;
        foreach (var workspace in workspaces.Values)
            workspace.AttachRecorder(recorderPanel);
    }

    /// <summary>The main window's connection to Blender, which Send motion to Blender and Motion from Blender go through.</summary>
    internal void AttachBlender(Main.AnimationDelivery delivery)
    {
        blender = delivery;
        foreach (var workspace in workspaces.Values)
            workspace.AttachBlender(delivery);
    }

    /// <summary>
    /// The main window's Now playing list for the dock, how many animations play now for its tab, and the dialogs its rows
    /// open, which this window draws every frame.
    /// </summary>
    internal void AttachPlayingNow(Action draw, Func<int> playing, Action dialogs)
    {
        playingNow = (draw, playing);
        drawDialogs = dialogs;
        foreach (var workspace in workspaces.Values)
            workspace.AttachPlayingNow(draw, playing);
    }


    /// <summary>How many recorded edits did not finish and need an undo; none while an edit is still running.</summary>
    internal static int RecoveryAttention(AnimationEditService service) => RecentEditsPage.RecoveryAttention(service);


    /// <summary>
    /// Whether Back can run: not while a read runs, nor while the face that is open (<paramref name="open"/>, null when its
    /// read failed) has unsaved edits (<paramref name="dirty"/>).
    /// </summary>
    internal static bool CanGoBack(AnimationTimelineSource? open, bool dirty, bool busy) => !busy && !(dirty && open?.Document != null);


    internal BonesWindow Bones => bonesWindow;

    internal BonesOverlay Overlay => overlayWindow;

    internal PoseBrowserWindow Poses => poseBrowserWindow;

    internal ModPresetWindow ModPresets => modPresetWindow;

    // ---- What Apply preset to a mod asks of the open clips ----

    void ITimelineHost.ApplyPresetToMod(string? modDirectory) => modPresetWindow.Open(modDirectory);

    /// <summary>The object index of the actor your workspace plays on, else of your character.</summary>
    internal ushort CharacterIndex => SelfIndex() ?? objects.LocalPlayer?.ObjectIndex ?? 0;

    /// <summary>The files of the mod <paramref name="directory"/>, by their path in it, that a clip with unsaved edits is open from.</summary>
    internal HashSet<string> UnsavedModFiles(string directory) => workspaces.Values.SelectMany(workspace => workspace.UnsavedFiles)
        .Where(file => string.Equals(file.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))
        .Select(file => file.RelativePath?.Replace('\\', '/')).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ends every actor's Preview and Live; a save's Live doesn't come back.</summary>
    internal void StopEveryPlayback()
    {
        foreach (var workspace in workspaces.Values)
            workspace.StopPlayback();
        ForgetSaveLive();
    }

    /// <summary>The shown clip's title, for the Bones window's title; null with no editable clip open.</summary>
    internal string? ClipTitle => Shown.ClipTitle;

    // ---- What the guided tours read and do (Ui/Tours/TourSeams), on the shown workspace. None of it loads, closes or clears a clip ----

    /// <summary>The dock unfolded on its Animations tab, where the loader is.</summary>
    internal void ShowLoader()
    {
        layout.DockFolded = false;
        layout.Tab = DockTab.Animations;
    }

    /// <summary>Edits an earlier run kept are read or asked about: they open their own clips.</summary>
    internal bool KeptHolds => kept?.Holds == true;

    /// <summary>How many clips the user picked, over every actor; what <see cref="PickPlaying"/> opens doesn't count.</summary>
    internal int ClipPicks => workspaces.Values.Sum(workspace => workspace.ClipPicks);

    /// <summary>Which clip the shown workspace has open (the same through its edits); null with no editable clip open.</summary>
    internal string? ClipKey => ClipTitle != null && Shown.Session.Source is { } source ? TimelineSession.ClipKey(source) : null;

    /// <summary>The shown clip's parts, each cut adding one; none with no clip open.</summary>
    internal int CutParts => Shown.Session.Editor?.Document is { } doc ? CutEdits.CutsOf(doc).Parts.Length : 0;

    /// <summary>The shown clip's length in frames, as its cuts play it; none with no clip open.</summary>
    internal int ClipLength => Shown.Session.Editor?.Document.Length ?? 0;

    /// <summary>The shown clip's motion repeats, so its seam shows.</summary>
    internal bool ClipLoops => Shown.Session.ShownEditor?.Loops == true;

    /// <summary>What is selected in the clip band; null for nothing.</summary>
    internal TimelineCutTarget? CutSelected => Shown.Session.ShownEditor?.SelectedCut?.Target;

    /// <summary>The popup that spawns a partner is open.</summary>
    internal bool SpawnPopupShown => actors?.SpawnShown == true;

    /// <summary>How many partners are spawned.</summary>
    internal int PartnersHere => partners?.Store.Presets.Count(preset => partners.Find(preset.Id) != null) ?? 0;

    /// <summary>The frame of the playhead the lanes show.</summary>
    internal int ShownPlayhead => Shown.Session.ShownEditor?.Playhead ?? 0;

    /// <summary>Live is on for any actor the play bar acts on.</summary>
    internal bool LiveOnAny => ((ITimelineTransport)this).AnyLive;

    /// <summary>Why Live can't come on now, as the greyed switch says; null while it is on or can come on.</summary>
    internal string? LiveBlockedNow => ((ITimelineTransport)this).LiveBlocked;

    /// <summary>A clip plays now, for any actor the play bar acts on.</summary>
    internal bool PlayingAny => ((ITimelineTransport)this).Playing;

    /// <summary>The shown clip's sound events.</summary>
    internal int SoundEvents => Shown.Session.Editor?.Document is { Events.IsDefault: false } doc ? doc.Events.Count(ev => ev.Lane == TimelineLane.Sound) : 0;

    /// <summary>The offset layers of what the lanes show.</summary>
    internal int OffsetLayers => LayersOf(MotionLayerKind.Offset);

    /// <summary>The layers of <paramref name="kind"/> on what the lanes show.</summary>
    internal int LayersOf(MotionLayerKind kind) => Shown.Session.ShownEditor?.Document.Motion.Count(layer => layer.Kind == kind) ?? 0;

    /// <summary>The fix layers that smooth jitter on what the lanes show.</summary>
    internal int JitterFixes => Shown.Session.ShownEditor?.Document.Motion.Count(layer => layer.Fix?.Kind == MotionFixKind.SmoothJitter) ?? 0;

    /// <summary>The selected layer of what the lanes show; null for none.</summary>
    internal MotionLayer? SelectedLayer => Shown.Session.ShownEditor?.SelectedLayerValue;

    /// <summary>The document the lanes show: every edit makes another.</summary>
    internal object? ShownDocument => Shown.Session.ShownEditor?.Document;

    /// <summary>The bone picked first has a key at the playhead in the selected layer.</summary>
    internal bool BoneKeyed => Shown.Session.ShownEditor is { SelectedLayerValue: { } layer } current && Shown.PrimaryBone is { } bone &&
                               PoseEdits.Keyed(layer, bone, current.Playhead);

    internal bool SavePopupOpen => saveBatch.IsOpen;

    /// <summary>A save or an undo runs, the shown clip's or Save every actor's.</summary>
    internal bool SaveWorking => Shown.Footer.Working || saveBatch.Running;

    internal bool SavesToNewMod => saveSettings.Destination == AnimationDestination.NewMod;

    internal string SaveModName => saveSettings.ModName;

    /// <summary>The mod name a save of the shown clip starts with.</summary>
    internal string OfferedModName => Shown.Session.Source is { } loaded
        ? TimelineWindowViews.DefaultModName(AnimationPresentation.DefaultModName(loaded.Capture)) : string.Empty;

    /// <summary>A guided tour's save: Save to New mod named <paramref name="modName"/>, and what the save copies goes into that mod.</summary>
    internal void KeepSaveInNewMod(string modName)
    {
        saveSettings.Destination = AnimationDestination.NewMod;
        saveSettings.ModName = modName;
        saveBatch.KeepInNewMod();
    }

    /// <summary>The Bones window's whole content; called from its draw.</summary>
    internal void DrawBones() => Shown.DrawBones();

    /// <summary>The pose browser's whole content; called from its draw.</summary>
    internal void DrawPoseBrowser() => Shown.DrawPoseBrowser();

    internal void PoseBrowserClosed() => Shown.PoseBrowserClosed();

    /// <summary>Whether the bones show on the shown workspace's character now.</summary>
    internal bool OverlayWanted => Shown.OverlayWanted;

    /// <summary>A gizmo drag is running: the overlay takes the mouse.</summary>
    internal bool OverlayDragging => Shown.OverlayDragging;

    /// <summary>The overlay's whole content; called from its draw.</summary>
    internal void DrawBonesOverlay() => Shown.DrawBonesOverlay();

    /// <summary>Ends a gizmo drag the overlay no longer draws; called every frame by the overlay.</summary>
    internal void CheckGizmo() => Shown.CheckGizmo();

    /// <summary>Whether the selected VFX event's gizmo shows on the shown workspace's character now, in place of the bones.</summary>
    internal bool EffectGizmoWanted => Shown.EffectGizmoWanted;

    /// <summary>The effect gizmo is dragged or under the mouse: the overlay takes the mouse.</summary>
    internal bool EffectGizmoHeld => Shown.EffectGizmoHeld;

    /// <summary>The effect gizmo; called from the overlay's draw.</summary>
    internal void DrawEffectGizmo() => Shown.DrawEffectGizmo();

    /// <summary>Ends an effect gizmo drag the overlay no longer draws; called every frame by the overlay.</summary>
    internal void CheckEffectGizmo() => Shown.CheckEffectGizmo();

    /// <summary>Whether the selected prop's gizmo shows on the shown workspace's character now, in place of the bones.</summary>
    internal bool PropGizmoWanted => Shown.PropGizmoWanted;

    /// <summary>The prop gizmo is dragged or under the mouse: the overlay takes the mouse.</summary>
    internal bool PropGizmoHeld => Shown.PropGizmoHeld;

    /// <summary>The prop gizmo; called from the overlay's draw.</summary>
    internal void DrawPropGizmo() => Shown.DrawPropGizmo();

    /// <summary>Ends a prop gizmo drag the overlay no longer draws; called every frame by the overlay.</summary>
    internal void CheckPropGizmo() => Shown.CheckPropGizmo();

    /// <summary>The settings the pose browser keeps its folders in.</summary>
    internal void AttachPoseFolders(Configuration config, Action save)
    {
        poseFolders = (config, save);
        foreach (var workspace in workspaces.Values)
            workspace.AttachPoseFolders(config, save);
    }

    /// <summary>Whether the main window keeps the listener running too; the Timeline window leaves it on then.</summary>
    internal void AttachListening(Func<bool> mainWindowListens) => mainListens = mainWindowListens;

    /// <summary>Reads whether the live character has fingertip bones; the plugin sets it once the physics builder exists.</summary>
    internal Func<ushort?, CancellationToken, Task<HandTipFacts>>? HandTips
    {
        get => handTips;
        set
        {
            handTips = value;
            foreach (var workspace in workspaces.Values)
                workspace.HandTips = value;
        }
    }

    /// <summary>Reads the bones the game's physics moves on a GPose actor, for follow-through swings; the plugin sets it.</summary>
    internal Func<ushort?, CancellationToken, Task<System.Collections.Immutable.ImmutableHashSet<string>?>>? PhysicsBones
    {
        get => physicsBones;
        set
        {
            physicsBones = value;
            foreach (var workspace in workspaces.Values)
                workspace.PhysicsBones = value;
        }
    }

    /// <summary>Measures your character's body for Fix clipping layers; the plugin sets it.</summary>
    internal Func<CancellationToken, Task<ClipBodyMeasure>>? MeasureClipBody
    {
        get => measureClipBody;
        set
        {
            measureClipBody = value;
            foreach (var workspace in workspaces.Values)
                workspace.MeasureClipBody = value;
        }
    }

    /// <summary>Measures a GPose actor's body for a Fix clipping layer's partner; the plugin sets it.</summary>
    internal Func<ushort, Guid?, CancellationToken, Task<ClipBodyMeasure>>? MeasureClipPartner
    {
        get => measureClipPartner;
        set
        {
            measureClipPartner = value;
            foreach (var workspace in workspaces.Values)
                workspace.MeasureClipPartner = value;
        }
    }

    /// <summary>Reads a GPose actor's skin openings from its drawn body for penetration layers; the plugin sets it.</summary>
    internal Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<BodyOpenings>>? ReadOpenings
    {
        get => readOpenings;
        set
        {
            readOpenings = value;
            foreach (var workspace in workspaces.Values)
                workspace.ReadOpenings = value;
        }
    }

    /// <summary>Reads where a GPose actor's soft areas' skin is from its drawn body for impact layers; the plugin sets it.</summary>
    internal Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<ImpactBody>>? ReadImpactBody
    {
        get => readImpactBody;
        set
        {
            readImpactBody = value;
            foreach (var workspace in workspaces.Values)
                workspace.ReadImpactBody = value;
        }
    }

    /// <summary>Undo last save goes through the save history when it lists the save: <paramref name="log"/> to find it in, <paramref name="flow"/> to undo it.</summary>
    internal void AttachHistory(Services.History.HistoryLog log, Services.History.HistoryUndoFlow flow)
    {
        history = (log, flow);
        foreach (var workspace in workspaces.Values)
            workspace.Footer.AttachHistory(log, flow);
    }

    /// <summary>The Timeline window listens while it is open: the loader and the clip's skeleton choice need it.</summary>
    internal bool Listens => IsOpen;

    /// <summary>Opens the window as it is: its clip, or with none the loader.</summary>
    internal void Show()
    {
        IsOpen = true;
        BringToFront();
    }

    void ITimelineHost.Show() => Show();

    /// <summary>Shows the timeline of <paramref name="capture"/>'s clip in the GPose target's workspace.</summary>
    internal void Open(AnimationCapture capture, bool startup) => SyncShown().Pick(capture, startup);

    /// <summary>Opens the clip <paramref name="journal"/>'s edit saved in the GPose target's workspace (Edit again).</summary>
    internal void EditAgain(AnimationEditJournal journal) => SyncShown().EditAgain(journal);

    /// <summary>Why Edit again can't open a clip now, or null: the workspace it opens in is reading, saving or undoing.</summary>
    internal string? EditAgainBlock => workspaces.TryGetValue(ShownKey(), out var shown) && shown.OpenWaits ? "Wait for the timeline to finish." : null;

    /// <summary>
    /// Why an undo of <paramref name="saves"/> (one save, or a batch's) from the History tab can't run now, or null: as the Timeline's own Undo says
    /// for the workspaces showing a clip one of them wrote.
    /// </summary>
    internal string? HistoryUndoBlock(IReadOnlyList<AnimationEditJournal> saves)
    {
        var open = RecentEditsPage.OpenFor(workspaces.Values, saves);
        return open.Count == 0 ? null
            : RecentEditsPage.UndoBlock(saves[0], [.. open.Select(hit => (hit.Workspace.Session, hit.Workspace.Key.Preset))], Shown.Session,
                preset => ((ITimelineHost)this).ActorName(preset));
    }

    /// <summary>
    /// Each workspace showing a clip a save of <paramref name="saves"/> wrote prepares to read it again once the undo ends; those whose layers come
    /// back with it as unsaved edits.
    /// </summary>
    internal IReadOnlyList<TimelineWorkspace> HistoryUndoing(IReadOnlyList<AnimationEditJournal> saves)
    {
        var carrying = new List<TimelineWorkspace>();
        foreach (var (workspace, journal, carry) in RecentEditsPage.OpenFor(workspaces.Values, saves))
            if (workspace.UndoingOpenClip(journal, carryLayers: carry))
                carrying.Add(workspace);
        return carrying;
    }

    /// <summary>
    /// Once the undo's open clips have read it back: the layers it carried back onto <paramref name="carrying"/> as unsaved edits, each clip with its
    /// document as it is now, for a later step of the same save history run (null when none came back). Given that step's saves, the drop of those
    /// layers, or null: only clips the step reads again whose document hasn't changed since, and only when nothing else stops the step, as
    /// <see cref="HistoryUndoBlock"/> says with those clips counted clean. The drop gives back what puts those layers back as unsaved edits.
    /// </summary>
    internal Func<IReadOnlyList<AnimationEditJournal>, Func<Action>?>? HistoryCarried(IReadOnlyList<TimelineWorkspace> carrying)
    {
        var held = carrying.Where(workspace => workspace.Session.Editor is { Dirty: true })
            .Select(workspace => (Workspace: workspace, Document: workspace.Session.Editor!.Document)).ToList();
        if (held.Count == 0)
            return null;
        return saves =>
        {
            var open = RecentEditsPage.OpenFor(workspaces.Values, saves);
            var intact = held.Where(kept => open.Any(hit => ReferenceEquals(hit.Workspace, kept.Workspace)) &&
                    kept.Workspace.Session.Editor is { Dirty: true } editor && ReferenceEquals(editor.Document, kept.Document))
                .Select(kept => kept.Workspace).ToList();
            if (intact.Count == 0 || intact.Any(workspace => workspace.Session.Busy))
                return null;
            var others = open.Where(hit => !intact.Contains(hit.Workspace)).Select(hit => (hit.Workspace.Session, hit.Workspace.Key.Preset)).ToList();
            if (RecentEditsPage.UndoBlock(saves[0], others, Shown.Session, preset => ((ITimelineHost)this).ActorName(preset)) != null)
                return null;
            return () =>
            {
                var dropped = intact.Select(workspace => (Workspace: workspace, Layers: workspace.DropCarriedLayers())).ToList();
                return () =>
                {
                    foreach (var (workspace, layers) in dropped)
                        if (layers is { } kept)
                            workspace.PutBackCarriedLayers(kept);
                };
            };
        };
    }

    /// <summary>Whether no workspace showing a clip a save of <paramref name="saves"/> wrote is busy any more: its undo read and reload are done.</summary>
    internal bool HistoryUndoSettled(IReadOnlyList<AnimationEditJournal> saves) =>
        RecentEditsPage.OpenFor(workspaces.Values, saves).All(hit => !hit.Workspace.Session.Busy);

    /// <summary>The actors whose workspaces have unsaved changes, you first: what the close question names.</summary>
    private List<string> UnsavedNames() =>
        workspaces.Where(pair => pair.Value.HasUnsavedChanges).OrderBy(pair => pair.Key.IsSelf ? 0 : 1).Select(pair => NameOf(pair.Key)).ToList();

    public override void OnClose()
    {
        // Closing with unsaved changes in any workspace asks first; the window stays open until Discard.
        if (!closeConfirmed && UnsavedNames().Count > 0)
        {
            closeAsked = true;
            IsOpen = true;
            return;
        }
        closeConfirmed = false;
        closeAsked = false;
        // The game gets its camera back.
        freeCamera.Off();
        // Save every actor's popup goes; a save it started finishes on its own.
        saveBatch.Reset();
        // Every Preview and Live ends, and every workspace's clip closes.
        foreach (var workspace in workspaces.Values)
            workspace.Close();
        // A save state still loading, or waiting for its answer, doesn't go on at the next open, over another scene.
        saveStates?.Closed();
        // So does this run's kept scene; an earlier run's edits not asked about yet are asked about at the next open.
        kept?.Closed();
        // So does every link, with its builds.
        linkBacks.Clear();
        penetrationBacks.Clear();
        links.Forget();
        // The main window's recorder and Playing now are yours again.
        TellShown(null);
        // Every actor the eye hid shows again.
        partners?.Actors.ShowAll();
        // The listener stays on while the Send character card still waits on it.
        if (mainListens?.Invoke() != true)
            Animations?.StopObservation();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        framework.Update -= OnUpdate;
        framework.Update -= HiddenSpace;
        links.Dispose();
        // The scene the workspaces' kept edits come back in, before they keep theirs.
        if (IsOpen)
        {
            try { kept?.Flush(); }
            catch (Exception e) when (e is not OutOfMemoryException) { selfServices.Log.Warning(e, "Could not keep the Timeline scene."); }
        }
        foreach (var workspace in workspaces.Values)
            workspace.Dispose();
        modPresetWindow.Dispose();
        keys.Dispose();
        freeCamera.Dispose();
        poseThumbnails.Dispose();
    }


    /// <summary>Every frame while the window is open: Space plays from the game while the free camera flies or in GPose, and the window's other keys.</summary>
    public override void Update()
    {
        drewSinceUpdate = true;
        gameSpace = Shown.HandleGameSpace();
    }

    /// <summary>
    /// Every framework update, before the free camera's: when the window is open but didn't draw since the last one (the UI hidden),
    /// Space plays or pauses from here (<see cref="TimelineWorkspace.HandleHiddenSpace"/>).
    /// </summary>
    private void HiddenSpace(IFramework _)
    {
        var hidden = !drewSinceUpdate;
        drewSinceUpdate = false;
        hiddenSpace = hidden && IsOpen && Animations != null && Shown.HandleHiddenSpace(clientState.IsGPosing);
    }

    protected override void DrawContent()
    {
        RespectCloseHotkey = true;
        keys.Refresh();
        // Undo last save's questions, at the window's own level and before anything reads the undo's busy state.
        if (history is { } attached)
        {
            HistoryPrompt.Draw(attached.Flow, SaveFooter.HistoryPromptId);
            foreach (var workspace in workspaces.Values)
                workspace.Footer.PollHistory();
        }
        // At the window's own level, so a dialog opened from a page inside a child keeps its popup.
        if (Animations != null)
            drawDialogs?.Invoke();
        if (closeAsked)
            DrawCloseQuestion();
        saveStates?.Draw();
        DrawKeyMap();
        // The workspace scopes its timeline's ids to its actor itself; the dock beside it is shared.
        Shown.Draw();
        // At the window's own level, as Save in the shown workspace opens it for every actor.
        saveBatch.Draw();
        kept?.Draw();
        // Escape cancels a drag; it must not also close the window.
        RespectCloseHotkey = !Shown.HoldsEscape;
    }

    /// <summary> The key map the header's Keys button opens: every Timeline key, what it does and where it works. </summary>
    private void DrawKeyMap()
    {
        // Opened here, at the window's own level, so the popup's id matches.
        if (keyMapAsked)
        {
            ImGui.OpenPopup("##timeline-keys");
            keyMapAsked = false;
        }
        using var popup = ImRaii.Popup("##timeline-keys");
        if (!popup.Success)
            return;
        using (var table = ImRaii.Table("##timeline-keys-table", 3, ImGuiTableFlags.SizingFixedFit))
        {
            if (table.Success)
                foreach (var section in TimelineKeyMap.Sections)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Muted, section.Heading);
                    foreach (var row in section.Rows)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(row.Keys);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(row.Action);
                        ImGui.TableNextColumn();
                        ImGui.TextColored(row.Place == KeyMapPlace.Everywhere ? Theme.Accent : Theme.Muted, TimelineKeyMap.Label(row.Place));
                    }
                }
        }
        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, TimelineKeyMap.Note);
    }

    /// <summary> The inline question before every workspace's unsaved changes are lost: Discard or Keep editing, never a modal. </summary>
    private void DrawCloseQuestion()
    {
        var names = UnsavedNames();
        if (names.Count == 0)
        {
            closeAsked = false;
            return;
        }
        Lu.Banner("##timeline-unsaved-close", LinkUi.Severity.Warning, TimelineWindowViews.CloseQuestion(names));
        if (ImGui.Button("Discard##timeline-close"))
        {
            closeConfirmed = true;
            IsOpen = false;
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing##timeline-close"))
            closeAsked = false;
        ImGui.Spacing();
    }
}
