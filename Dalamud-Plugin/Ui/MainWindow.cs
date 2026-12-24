using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.GameFiles;
using InstantEdit.Services.Heels;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio;
using InstantEdit.Ui.Main;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui;

/// <summary>
/// The main window: the tab row with the connection dots, the active tab and the status strip. Each tab, card
/// and dialog is a class of its own in Ui/Main; this window builds them, routes drawing, and passes on what the
/// plugin attaches once its services have started.
/// </summary>
public sealed class MainWindow : LinkUi.ToolWindow, IDisposable
{
    private const string KofiUrl = "https://ko-fi.com/luci_xiv";
    private const string DiscordUrl = "https://discord.gg/w5vzsPXsE7";
    private readonly Configuration _config;
    private readonly PenumbraIpc _penumbra;
    private readonly OnScreenService _onScreen;
    private readonly IPluginLog _log;
    private readonly PreviewService _previews;
    private readonly Action _saveConfig;
    private readonly Action _openChangelog;
    private readonly Action _openSettings;
    private readonly IUiBuilder _uiBuilder;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly StatusFeed _feed = new();
    private readonly UiNotifications _notifications;
    private readonly OptionsPopup _options;
    private readonly StatusStrip _statusStrip;
    private readonly BlenderConnection _blenderConnection;
    private readonly ModelSender _models;
    private readonly PainterPanel _painter;
    private readonly TextureSessionsTab _textureTab;
    private readonly ResourceHoverCards _hoverCards;
    private readonly AnimationIntegration _animationHub = new();
    private readonly AnimationDelivery _animationDelivery;
    private readonly RecorderPanel _recorder;
    private readonly AnimationSendDialog _animationSend;
    private readonly ModBrowserTab _modBrowser;
    private readonly MainModHandoff _handoff;
    private readonly ResourceRows _rows;
    private readonly SlotIcons _slotIcons;
    private readonly ExpansionState _expansion = new();
    private readonly OnScreenTab _onScreenTab;
    private readonly GameFileExportDialog _gameExportDialog;
    private readonly GameFilesTab _gameFilesTab;
    private readonly PlayingNowPage _playingNow;
    private readonly SkinSeamDialog _skinSeams;
    private readonly TextureCompressionCard _compressionCard;
    private readonly HeelsOffsetCard _heelsCard;
    private readonly BodyPartsCard _bodyPartsCard;
    private readonly FaceAsymmetryCard _faceAsymmetryCard;
    private readonly HeadTrackingCard _headTrackingCard;
    private readonly SendCharacterCard _sendCharacterCard;
    private readonly QuickActionsTab _quickActions;
    private readonly TourOfferCard _tourOffer;
    // The Tours window's open, and whether a tour runs; null until attached.
    private Action? _openTours;
    private Func<bool>? _touring;
    // Whether the Timeline window keeps the listener running.
    private Func<bool>? _timelineListens;
    private Func<string?>? _listenerProblem;
    // Opens the Timeline window as it is.
    private Action? _showTimeline;
    // Opens the Physics window.
    private Action? _showPhysics;
    private MainTab _activeTab = MainTab.OnScreen;
    private MainTab? _pendingTab;

    internal MainWindow(Configuration config, PenumbraIpc penumbra, SourceMods sourceMods, OnScreenService onScreen,
        ResourceSourceAttributor resourceSources, BlenderClient blender,
        IDataManager data, IChatGui chat, IPluginLog log, Action saveConfig, Action restartExportListener, IUiBuilder uiBuilder,
        ITextureProvider textureProvider, TextureEditService textures, INotificationManager notifications,
        PreviewService previews, Action openChangelog, Action openSettings)
        : base("XIV Instant Edit##Main")
    {
        _config = config; _penumbra = penumbra; _onScreen = onScreen; _log = log;
        _previews = previews;
        _saveConfig = saveConfig;
        _openChangelog = openChangelog;
        _openSettings = openSettings;
        _uiBuilder = uiBuilder;
        var lifetime = _lifetimeCts.Token;

        _notifications = new UiNotifications(config, notifications, log);
        _options = new OptionsPopup(config, saveConfig);
        _statusStrip = new StatusStrip(_feed);
        _blenderConnection = new BlenderConnection(blender, config, textures, log);
        _models = new ModelSender(config, penumbra, sourceMods, blender, _blenderConnection, data, chat, log, resourceSources, _feed, lifetime);
        _painter = new PainterPanel(config, log, textures, _models, _feed, lifetime);
        _textureTab = new TextureSessionsTab(config, textures, previews, _painter, _feed, data, log, lifetime);
        _hoverCards = new ResourceHoverCards(previews);
        _animationDelivery = new AnimationDelivery(config, blender, _blenderConnection);
        _recorder = new RecorderPanel(config, saveConfig, log, _feed, _animationDelivery, lifetime);
        _animationSend = new AnimationSendDialog(_animationHub, _animationDelivery, _feed, lifetime);
        _modBrowser = new ModBrowserTab(penumbra, _feed);
        _handoff = new MainModHandoff(_models, _textureTab, _animationSend, _feed);
        _rows = new ResourceRows(_models, _painter, _textureTab, _animationSend, _modBrowser, penumbra, log, _feed);
        _slotIcons = new SlotIcons(uiBuilder, textureProvider, data, log);
        _onScreenTab = new OnScreenTab(config, saveConfig, onScreen, _rows, _hoverCards, _textureTab, _slotIcons, _expansion);
        _gameExportDialog = new GameFileExportDialog(config, saveConfig, penumbra, log, _feed, _rows);
        _gameFilesTab = new GameFilesTab(onScreen, _rows, _hoverCards, _gameExportDialog);
        _playingNow = new PlayingNowPage(onScreen, _animationHub, _animationSend, _rows);
        _skinSeams = new SkinSeamDialog(onScreen, config, log, _feed, lifetime);
        _compressionCard = new TextureCompressionCard(config, log, _notifications, lifetime);
        _heelsCard = new HeelsOffsetCard(config, saveConfig, _feed);
        _bodyPartsCard = new BodyPartsCard(config);
        _faceAsymmetryCard = new FaceAsymmetryCard(config, saveConfig, _feed, onScreen);
        _headTrackingCard = new HeadTrackingCard();
        _sendCharacterCard = new SendCharacterCard(config, saveConfig, onScreen, penumbra, blender, _blenderConnection, _models, _animationHub,
            _animationDelivery, _recorder, resourceSources, chat, log, _feed, lifetime);
        // The cards in their built-in order; the user's order and removed cards are applied by the tab.
        _quickActions = new QuickActionsTab(config, saveConfig,
        [
            _compressionCard.Card,
            _heelsCard.Card,
            new SkinSeamCard(onScreen, _skinSeams).Card,
            _faceAsymmetryCard.Card,
            _headTrackingCard.Card,
            new PaintSkinCard(config, onScreen, _painter, openSettings).Card,
            _sendCharacterCard.Card,
            _bodyPartsCard.Card,
        ]);
        _tourOffer = new TourOfferCard(config, saveConfig);

        _feed.Reported += _notifications.Notify;
        Size = new Vector2(960, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(660, 400),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        AllowPinning = true;
        AllowClickthrough = true;
        AllowBackgroundBlur = true;
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.Heart, "♥ Support me on Ko-fi", () => OpenPage(KofiUrl, "Ko-fi")));
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.Comments, "Join the Discord", () => OpenPage(DiscordUrl, "Discord")));
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.BookBookmark, "View changelog", () => _openChangelog()));
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.Cog, "Settings", () => _openSettings()));
        HeaderActions.Add(new LinkUi.HeaderAction(FontAwesomeIcon.Route, "Tours", () => _openTours?.Invoke(), () => _touring?.Invoke() == true,
            static (min, max) => TourTargets.MarkRect(TourTargetIds.MainHeaderTours, min, max)));
    }

    public void Dispose()
    {
        _feed.Reported -= _notifications.Notify;
        _compressionCard.Detach();
        _skinSeams.Detach();
        _painter.Detach();
        _gameExportDialog.Detach();
        _lifetimeCts.Cancel();
        _slotIcons.Dispose();
        _lifetimeCts.Dispose();
    }

    // ---- What the plugin attaches once its services have started ---------------------------------

    public void RequestCacheSynchronization() => _blenderConnection.RequestCacheSynchronization();

    public void ReportImportFailure(BridgeFailure failure) => _models.ReportImportFailure(failure);

    public void ReportImport(ImportReport report) => _models.StatusLine.Report(report);

    /// <summary>Why exports from Blender can't arrive, or null, for the Blender dot.</summary>
    internal void AttachListener(Func<string?> problem) => _listenerProblem = problem;

    internal void AttachSkeletons(ModelSkeletonResolver? value) => _models.Skeletons = value;

    internal void AttachPainter(PainterJobService painter) => _painter.Attach(painter);

    internal void AttachAnimations(AnimationEditService? service, string? error) => _animationHub.Attach(service, error);

    internal void AttachRecorder(AnimationRecorder? value) => _recorder.Recorder = value;

    /// <summary>The recorder, drawn in the Timeline window's Record page; it sends to Blender through this window.</summary>
    internal void DrawRecorderPanel() => _recorder.Draw();

    /// <summary>The connection animations go to Blender through; the Timeline window sends and reads motion with it.</summary>
    internal AnimationDelivery AnimationDelivery => _animationDelivery;

    internal void AttachTimeline(Action<AnimationCapture, bool>? open, Action? show = null, Func<bool>? listens = null)
    {
        if (open is not null)
            _playingNow.AttachOpen(open);
        _showTimeline = show;
        _timelineListens = listens;
    }

    /// <summary>The History tab's list of every logged save, with its undo; <paramref name="restoreVersion"/> null hides Restore this version.</summary>
    /// <remarks>The kept one-click undos here (Heels offset's Undo, Undo replace, Restore originals) go through <paramref name="flow"/> too.</remarks>
    internal void AttachHistory(HistoryLog history, HistoryUndo undo, HistoryUndoFlow flow, TimelineWindow timeline,
        Func<HistoryEntry, int?, bool, Task<TextureRestoreResult>>? restoreVersion = null, Func<HistoryEntry, int?, string?>? versionFile = null)
    {
        _textureTab.AttachHistory(new HistoryList(history, undo, flow, () => _animationHub.Service, timeline,
            () => _config.CacheRetentionDays, restoreVersion, _previews, versionFile));
        _historyFlow = flow;
        _heelsCard.AttachHistory(history, flow);
        _bodyPartsCard.AttachHistory(history, flow);
        _textureTab.AttachReplaceHistory(history, flow);
        _compressionCard.AttachHistory(history, flow);
        _skinSeams.AttachHistory(flow);
    }

    // The save history's undo the kept one-click undos here go through; null until attached.
    private HistoryUndoFlow? _historyFlow;

    /// <summary>The Timeline dock's Now playing list, drawn by the Timeline window.</summary>
    internal void DrawPlayingNow() => _playingNow.Draw();

    /// <summary>How many animations play now, for the Timeline dock's Animations tab.</summary>
    internal int PlayingCount => _playingNow.Playing;

    /// <summary>
    /// The partner the Timeline window shows, or null for you: Playing now names it, and the recorder records it (the GPose
    /// target) in place of the You and Target choice.
    /// </summary>
    internal void ShowingPartner(string? name)
    {
        _playingNow.ActorName = name;
        _recorder.RecordsTarget = name;
    }

    /// <summary>The dialogs the Timeline window's rows open, such as Send animation to Blender from Playing now.</summary>
    internal void DrawTimelineDialogs() => _animationSend.Draw(AnimationSendDialog.TimelineOwner);

    /// <summary>Whether this window keeps the listener running: Quick Actions' Send my character waits for it.</summary>
    internal bool ListensForAnimations => IsOpen && _activeTab == MainTab.QuickActions && _sendCharacterCard.Listens;

    /// <summary> The Mod Browser: Penumbra's mods as tiles, a window per open mod, and the modpack builder. </summary>
    internal void AttachStudio(StudioHost studio) => _modBrowser.Attach(studio, _handoff);

    internal void AttachGameFiles(GameFileBrowserService browser, GameFileExportService export)
    {
        _gameFilesTab.Attach(browser);
        _gameExportDialog.Attach(browser, export);
    }

    /// <summary> Draws the Game Files export folder picker; the plugin hooks it to the UI builder like the setup window's. </summary>
    // When the window was last drawn; 0 once its previews were let go.
    private long _drawnAt;
    private const long ReleasePreviewsAfterMs = 120_000;

    /// <summary>
    /// Every frame, open or not: the export file dialog, and letting go of what only the window shows once it
    /// hasn't for a while: Game Files' data, and the hover cards' previews two minutes after the window closed.
    /// </summary>
    public void DrawFileDialog()
    {
        _gameExportDialog.DrawFileDialog();
        _gameFilesTab.ReleaseWhenUnused();
        if (_drawnAt != 0 && !IsOpen && Environment.TickCount64 - _drawnAt >= ReleasePreviewsAfterMs)
        {
            _drawnAt = 0;
            _previews.Release();
        }
    }

    internal void AttachNeckSeam(NeckSeamService service) => _skinSeams.Attach(service);

    internal void AttachTextureCompression(TextureCompressionService service) => _compressionCard.Attach(service);

    internal void AttachHeelsOffset(HeelsOffsetService service) => _heelsCard.Attach(service);

    internal void AttachBodyParts(Services.BodyParts.BodyPartsService service) => _bodyPartsCard.Attach(service);

    internal void AttachFaceAsymmetry(Services.FaceAsymmetry.FaceAsymmetryService service) => _faceAsymmetryCard.Attach(service);

    internal void AttachPhysics(Action open) => _showPhysics = open;

    internal void AttachHeadTracking(Services.Skeletons.HeadTrackingService service) => _headTrackingCard.Attach(service);

    /// <summary> Material rows of On Screen, Game Files and the mod windows open the Material window; a mod window's can save a copy into an option. </summary>
    internal void AttachMaterials(Action<ResourceView, ActorView, IModFileCopies?> edit, Func<ResourceView, string?> block)
    {
        _rows.AttachMaterials((row, actor) => edit(row, actor, null), block);
        _handoff.AttachMaterials(edit, block);
    }

    /// <summary> Gear model rows of On Screen and the mod windows open the Item effects window; a mod window's saves into its mod. </summary>
    internal void AttachItemEffects(Action<ResourceView, ActorView, IModFileCopies?> edit, Func<ResourceView, string?> block)
    {
        _rows.AttachItemEffects((row, actor) => edit(row, actor, null));
        _handoff.AttachItemEffects(edit, block);
    }

    /// <summary> Model rows of On Screen open the Model parts window. </summary>
    internal void AttachModelParts(Action<ResourceView, ActorView> edit) => _rows.AttachModelParts(edit);

    /// <summary> Sends a row's model to Blender, as its row's button does. </summary>
    internal void EditModelInBlender(ResourceView row, ActorView actor) => _models.TryEditNode(row, actor);

    /// <summary> Texture rows open the Texture Editor once their session is ready. </summary>
    internal void AttachTextureEditor(Action<Guid, TextureEditRequest, ActorView, ResourceView?> open) => _textureTab.AttachTextureEditor(open);

    internal void AttachMaterialHighlight(Services.Materials.MaterialHighlight highlight) => _onScreenTab.AttachMaterialHighlight(highlight);

    internal void AttachCharacterDrawState(PainterLiveReader? reader) => _sendCharacterCard.AttachDrawState(reader);

    /// <summary>
    /// The tours: the header's Tours button opens <paramref name="openTours"/>, lit while <paramref name="touring"/>; the tours card's
    /// answers start the first tour, open the Tours window or point at its button.
    /// </summary>
    internal void AttachTours(Action startFirst, Action openTours, Action pointAtTours, Func<bool> touring)
    {
        _openTours = openTours;
        _touring = touring;
        _tourOffer.Attach(startFirst, openTours, pointAtTours, touring);
    }

    // ---- What the tours read and do ----------------------------------------------------------------

    /// <summary> First-time setup finished: the window opens with the tours card. </summary>
    internal void OpenAfterSetup()
    {
        Open();
        _tourOffer.OfferAfterSetup();
    }

    /// <summary> The tours card waits for its answer: no window's hint shows meanwhile. </summary>
    internal bool TourOfferPending => _tourOffer.Pending;

    /// <summary> Switches to <paramref name="tab"/> on the next frame. </summary>
    internal void ShowTab(MainTab tab) => _pendingTab = tab;

    internal MainTab ActiveTab => _activeTab;

    internal BlenderConnectionState BlenderState => _blenderConnection.State;

    /// <summary> The add-on version the last check found; null when Blender didn't answer. </summary>
    internal string? BlenderAddonVersion => _blenderConnection.AddonVersion;

    /// <summary> On Screen lists textures. </summary>
    internal bool OnScreenTexturesPicked => _onScreenTab.TexturesPicked;

    /// <summary> The menu of a texture row of a character is open. </summary>
    internal bool TextureMenuOpen => _rows.TextureMenuOpen;

    /// <summary> Quick Actions shows a card of the automatic group, or of the one-time group. </summary>
    internal bool QuickGroupShown(bool automatic) => _quickActions.GroupShown(automatic);

    /// <summary> History lists a save that can be undone. </summary>
    internal bool HistoryHasRows => _textureTab.HistoryHasRows;

    /// <summary> On Screen lists only this kind of file. </summary>
    internal void ShowOnly(ResourceKinds kind) => _onScreenTab.ShowOnly(kind);

    /// <summary> The menu of the texture row the tours picked is open. </summary>
    internal bool PickedTextureMenuOpen => _rows.PickedTextureMenuOpen;

    /// <summary> Edit here on a game texture waits for its new mod's name, and a tour's name for it. </summary>
    internal bool TextureModNamePending => _textureTab.NamingInGameMod;
    internal void PrefillTextureModName(string name) => _textureTab.PrefillTourModName(name);

    /// <summary> On Screen marks the Source of this game path's row of your character for the tours. </summary>
    internal void PointAtSource(string? gamePath) => _onScreenTab.TourSourcePath = gamePath;

    /// <summary> A model row's send ended (see <see cref="ModelSender.Sent"/>); raised on a worker. </summary>
    internal event Action<bool, string, bool>? ModelSent
    {
        add => _models.Sent += value;
        remove => _models.Sent -= value;
    }

    /// <summary> Says in the status strip that a tour paused. </summary>
    internal void TourPaused() => _feed.SetStatus("Tour paused. Open Tours to go on.", FeedbackSeverity.Info);

    // ---- The window ------------------------------------------------------------------------------

    public void Open() => IsOpen = true;
    public void Close() => IsOpen = false;

    public override void OnOpen()
    {
        if (_onScreen.Items.Count == 0)
            RequestRefresh();
    }

    public override void OnClose()
    {
        // The Timeline window keeps the listener running while it is open.
        if (_timelineListens?.Invoke() != true)
            _animationHub.Service?.StopObservation();
    }

    private void RequestRefresh(bool fresh = false) { try { _feed.SetStatus(string.Empty, FeedbackSeverity.Success); _onScreen.RequestRefresh(fresh); } catch (Exception e) { _log.Debug(e.Message); _feed.SetStatus("Refresh unavailable. Is Penumbra running?", FeedbackSeverity.Warning); } }

    private void OpenPage(string url, string name)
    {
        try
        {
            Util.OpenLink(url);
        }
        catch (Exception e)
        {
            _log.Error(e, $"Could not open the XIV Instant Edit {name} page.");
        }
    }

    protected override void DrawContent()
    {
        _drawnAt = Math.Max(1, Environment.TickCount64);
        // The undo questions of the History tab and the kept one-click undos, at the window's own level whichever tab shows, before anything
        // reads the undo's busy state.
        if (_historyFlow is { } flow)
        {
            HistoryPrompt.Draw(flow, HistoryList.PromptId);
            HistoryPrompt.Draw(flow, HeelsOffsetCard.HistoryPromptId);
            HistoryPrompt.Draw(flow, BodyPartsCard.HistoryPromptId);
            HistoryPrompt.Draw(flow, TextureSessionsTab.ReplacePromptId);
            HistoryPrompt.Draw(flow, TextureCompressionCard.HistoryPromptId);
        }
        if (_config.AutoRefreshOnScreen)
            _onScreen.KeepFresh();
        _previews.Pump();
        var activeTab = DrawToolbar();
        var stripHeight = ImGui.GetFrameHeight();
        var contentHeight = Math.Max(1, ImGui.GetContentRegionAvail().Y - stripHeight - ImGui.GetStyle().ItemSpacing.Y);
        var regionMin = ImGui.GetCursorScreenPos();
        var regionSize = new Vector2(ImGui.GetContentRegionAvail().X, contentHeight);
        using (var region = ImRaii.Child("##instant-edit-tab-region", new Vector2(0, contentHeight), false, ImGuiWindowFlags.NoBackground))
        {
            if (region.Success)
            {
                switch (activeTab)
                {
                    case MainTab.ModBrowser:
                        _modBrowser.Draw();
                        break;
                    case MainTab.GameFiles:
                        _gameFilesTab.Draw();
                        break;
                    case MainTab.TextureEdits:
                        _textureTab.Draw();
                        break;
                    case MainTab.QuickActions:
                        _quickActions.Draw();
                        break;
                    default:
                        _onScreenTab.Draw();
                        break;
                }
            }
        }
        // The tours card sits over the tab; the status strip keeps its place below.
        var belowRegion = ImGui.GetCursorScreenPos();
        _tourOffer.Draw(regionMin, regionSize);
        ImGui.SetCursorScreenPos(belowRegion);

        _activeTab = activeTab;
        // The listener runs only while the Timeline window is open, or Quick Actions waits to send your
        // character in the animation it plays: until a skeleton library is saved, its first match builds one.
        if (!ListensForAnimations && _timelineListens?.Invoke() != true)
            _animationHub.Service?.StopObservation();
        _textureTab.DrawDialogs();
        _animationSend.Draw(AnimationSendDialog.MainOwner);
        _painter.DrawDialogs();
        _gameExportDialog.Draw();
        _skinSeams.Draw();
        // After every question this window draws (the History tab's too): undos that ended without running, and Restore originals' next row.
        _heelsCard.PollHistory();
        _bodyPartsCard.PollHistory();
        _textureTab.PollHistory();
        _compressionCard.PollHistory();
        DrawStatusStrip(GetFeedback(activeTab));
    }

    /// <summary> The plugin's visibility option, at the end of the window options menu. </summary>
    protected override void DrawExtraOptions()
    {
        var keepVisible = _config.KeepVisibleWhenUiHidden;
        if (Lu.Checkbox("Keep window visible when hiding UI", ref keepVisible))
        {
            _config.KeepVisibleWhenUiHidden = keepVisible;
            _uiBuilder.DisableUserUiHide = keepVisible;
            _saveConfig();
        }
        Lu.HelpTip("Keep XIV Instant Edit visible when the game UI is hidden with Scroll Lock.");
    }

    /// <summary> The tab row with the connection dots, refresh and options at its right edge. </summary>
    private MainTab DrawToolbar()
    {
        var active = _pendingTab ?? _activeTab;
        _pendingTab = null;
        var style = ImGui.GetStyle();
        var frame = ImGui.GetFrameHeight();

        // The Animations and Physics buttons follow the two strips and are never tabs.
        var firstIndex = Array.IndexOf(FirstTabs, active);
        var unfinished = _animationHub.Service is { } animations ? TimelineWindow.RecoveryAttention(animations) : 0;
        if (Lu.TabStrip("##main-tabs", ["On Screen", "Mod Browser", "Game Files", _textureTab.SessionsTabLabel(unfinished)], ref firstIndex, MarkFirstTab))
            active = FirstTabs[firstIndex];
        ImGui.SameLine(0, Theme.Gap);
        var quickIndex = active == MainTab.QuickActions ? 0 : -1;
        if (Lu.TabStrip("##main-tabs-quick", ["Quick Actions"], ref quickIndex, MarkQuickTab))
            active = MainTab.QuickActions;
        ImGui.SameLine(0, Theme.Gap);
        DrawAnimationsButton(unfinished);
        ImGui.SameLine(0, Theme.Gap);
        DrawPhysicsButton();

        var penumbra = false;
        try { penumbra = _penumbra.Available; } catch (Exception e) { _log.Debug(e.Message); }
        _blenderConnection.StartCheckIfNeeded();
        var blender = _blenderConnection.State;
        var penumbraValue = penumbra ? "OK" : "Unavailable";
        var listenerProblem = blender == BlenderConnectionState.Online ? _listenerProblem?.Invoke() : null;
        var (blenderValue, blenderDetail) = blender switch
        {
            BlenderConnectionState.Online when listenerProblem is not null => ("No exports", $"Exports from Blender can't reach the game. {listenerProblem}"),
            BlenderConnectionState.Online when _blenderConnection.WaitingForAnswer => ("Waiting", $"{BlenderStatus.WaitingText}."),
            BlenderConnectionState.Online => ("Online", "Connected to the XIV Instant Edit add-on."),
            BlenderConnectionState.VersionMismatch => ("Mismatch", BlenderClient.VersionMismatchMessage(_blenderConnection.AddonVersion, ComponentVersions.BlenderAddonMinimum)),
            _ => ("Offline", "Start Blender and enable the XIV Instant Edit add-on to edit models."),
        };

        var painterDot = _painter.Enabled ? PainterPanel.Dot(_painter.State, _painter.PainterPluginVersion) : default;
        var rightWidth = Lu.StatusDotWidth("Penumbra", penumbraValue) + Theme.Scaled(10)
                         + Lu.StatusDotWidth("Blender", blenderValue) + Theme.Scaled(10)
                         + (_painter.Enabled ? Lu.StatusDotWidth("Painter", painterDot.Value) + Theme.Scaled(10) : 0)
                         + frame + style.ItemSpacing.X + frame + style.ItemSpacing.X + frame;
        ImGui.SameLine();
        var rightStart = ImGui.GetWindowContentRegionMax().X - rightWidth;
        if (rightStart > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(rightStart);
        ImGui.AlignTextToFramePadding();
        Lu.StatusDot("Penumbra", penumbra ? Theme.Online : Theme.Offline, penumbraValue,
            penumbra ? "Penumbra is running and connected." : "Penumbra is not available. Install or enable it to browse and edit resources.");
        TourTargets.Mark(TourTargetIds.MainDotPenumbra);
        var dotsMin = ImGui.GetItemRectMin();
        ImGui.SameLine(0, Theme.Scaled(10));
        ImGui.AlignTextToFramePadding();
        Lu.StatusDot("Blender", listenerProblem is null ? ConnectionColour(blender) : Theme.Mismatch, blenderValue, blenderDetail);
        TourTargets.Mark(TourTargetIds.MainDotBlender);
        TourTargets.MarkRect(TourTargetIds.MainDots, dotsMin, ImGui.GetItemRectMax());
        ImGui.SameLine(0, Theme.Scaled(10));
        if (_painter.Enabled)
        {
            ImGui.AlignTextToFramePadding();
            Lu.StatusDot("Painter", painterDot.Colour, painterDot.Value, painterDot.Detail);
            ImGui.SameLine(0, Theme.Scaled(10));
        }
        var refreshing = _onScreen.IsRefreshing;
        if (Lu.IconButton("##refresh", FontAwesomeIcon.Sync, refreshing ? "Refreshing the on-screen resource list" : "Refresh the on-screen resource list", !refreshing))
            RequestRefresh(fresh: true);
        ImGui.SameLine();
        if (Lu.IconButton("##options", FontAwesomeIcon.SlidersH, "Model import, texture and animation export options"))
            _options.Open();
        _options.Draw();
        ImGui.SameLine();
        if (Lu.IconButton("##settings", FontAwesomeIcon.Cog, "Plugin settings"))
            _openSettings();
        ImGui.Separator();
        return active;
    }

    /// <summary>
    /// The Animations button: opens the Timeline window or brings it to front, and never becomes the active tab.
    /// With unfinished edits it shows their count in the warning colour.
    /// </summary>
    private void DrawAnimationsButton(int unfinished)
    {
        bool clicked;
        // "###" keeps the button's id when its label gains or loses the count, so a click then isn't dropped.
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning, unfinished > 0))
            clicked = ImGui.Button((unfinished > 0 ? $"Animations ({unfinished})" : "Animations") + "###main-animations");
        TourTargets.Mark(TourTargetIds.MainAnimations);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(unfinished > 0 ? TimelineWindowViews.UnfinishedText(unfinished) : "Open the Timeline window.");
        if (clicked)
            _showTimeline?.Invoke();
    }

    /// <summary> The Physics button: opens the Physics window, and like Animations never becomes the active tab. </summary>
    private void DrawPhysicsButton()
    {
        var clicked = ImGui.Button("Physics##main-physics");
        TourTargets.Mark(TourTargetIds.MainPhysics);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open the Physics window.");
        if (clicked)
            _showPhysics?.Invoke();
    }

    private static Vector4 ConnectionColour(BlenderConnectionState state)
        => state switch
        {
            BlenderConnectionState.Online => Theme.Online,
            BlenderConnectionState.VersionMismatch => Theme.Mismatch,
            _ => Theme.Offline,
        };

    // ---- The status strip ------------------------------------------------------------------------

    private static StatusChannel ChannelOf(MainTab tab)
        => tab switch
        {
            MainTab.TextureEdits => StatusChannel.Textures,
            _ => StatusChannel.Models,
        };

    private FeedbackState GetFeedback(MainTab tab)
    {
        // Sends would otherwise look stuck: Blender runs none of them until it is answered.
        if (ChannelOf(tab) == StatusChannel.Models && _blenderConnection.WaitingForAnswer)
            return new FeedbackState($"{BlenderStatus.WaitingText}.", FeedbackSeverity.Info);
        var latest = _feed.Latest(ChannelOf(tab));
        return latest is null
            ? new FeedbackState(string.Empty, FeedbackSeverity.Success)
            : new FeedbackState(latest.Text, latest.Severity);
    }

    /// <summary> The bottom row's inputs: whether anything runs, and what its Cancel button stops. </summary>
    private void DrawStatusStrip(FeedbackState feedback)
    {
        var exporting = _gameExportDialog.Export?.Busy ?? false;
        var busy = _models.Busy.IsBusy || _textureTab.Busy.IsBusy || _skinSeams.Busy.IsBusy ||
                   _onScreen.IsRefreshing || (_animationHub.Service?.Busy ?? false) || exporting;
        var animationCancel = _animationHub.Service is { Busy: true, CanCancel: true };
        // Cancel stops the Game Files export on its own tab, or when no animation work can be cancelled.
        var cancelExport = exporting && (_activeTab == MainTab.GameFiles || !animationCancel);
        Action? cancel = cancelExport ? () => _gameExportDialog.Export!.Cancel() : animationCancel ? () => _animationHub.Service!.Cancel() : null;
        _statusStrip.Draw(feedback, busy, cancel);
    }

    private static readonly MainTab[] FirstTabs = [MainTab.OnScreen, MainTab.ModBrowser, MainTab.GameFiles, MainTab.TextureEdits];

    // The tabs by position for the tours, so their ids stay put while the labels change.
    private static readonly Action<int, Vector2, Vector2> MarkFirstTab = static (index, min, max) => TourTargets.MarkRect(TourTargetIds.MainTabs[index], min, max);
    private static readonly Action<int, Vector2, Vector2> MarkQuickTab = static (_, min, max) => TourTargets.MarkRect(TourTargetIds.MainTabQuick, min, max);
}

/// <summary> The main window's tabs. </summary>
internal enum MainTab
{
    OnScreen,
    ModBrowser,
    TextureEdits,
    GameFiles,
    QuickActions,
}
