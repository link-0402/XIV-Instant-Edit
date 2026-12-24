using System.Collections.Immutable;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What the parts of the Timeline window share: the services, the clip that is open with its editor,
/// and the files imported into it. The window owns it and hands it to each part.
/// </summary>
internal sealed class TimelineSession
{
    private Func<bool> busy = () => false;
    private Func<ClipHold> heldBy = () => ClipHold.Save;
    private readonly object templateLock = new();
    private byte[]? scdTemplate;

    internal TimelineSession(AnimationEditService? animations, TimelineCatalog catalog, AnimationPreviewService preview,
        AnimationPlayback playback, MotionLiveDisplay? motionDisplay, IDataManager data, IFramework framework, IPluginLog log)
    {
        Animations = animations;
        Catalog = catalog;
        Preview = preview;
        Playback = playback;
        MotionDisplay = motionDisplay;
        Data = data;
        Framework = framework;
        Log = log;
        LoopPose = new LoopPoseReader(this);
    }

    /// <summary>The workspace's key in ids and file names: "self", or a partner preset's Id.</summary>
    public string WorkspaceId { get; init; } = "self";

    /// <summary>Whether the workspace is your own character's, not a partner's.</summary>
    public bool IsSelf => WorkspaceId == WorkspaceKey.Self.Id;

    /// <summary>The workspace's actor as texts name it: "You", or the partner's name.</summary>
    public Func<string> ActorName { get; init; } = () => "You";

    /// <summary>The game paths every workspace's preview shows, shared by them all; null without a game.</summary>
    public PreviewFiles? Files { get; init; }

    /// <summary>The one playhead over every workspace's clip that plays, shared by them all; null without a game.</summary>
    public TimelinePlayGroup? Group { get; init; }

    /// <summary>Reads whether the live character's skeleton and hand model have fingertip bones; set by the plugin, null without a game.</summary>
    public Func<ushort?, CancellationToken, Task<HandTipFacts>>? HandTips { get; set; }

    /// <summary>
    /// Reads the bones the game's physics moves on the GPose actor at an object index (null: unknown, as outside GPose); set by the
    /// plugin, null without a game.
    /// </summary>
    public Func<ushort?, CancellationToken, Task<ImmutableHashSet<string>?>>? ReadPhysicsBones { get; set; }

    /// <summary>
    /// Measures your character's body, with its face when it can be read, for a Fix clipping layer; throws <see cref="IOException"/> with
    /// the problem. Set by the plugin, null without a game.
    /// </summary>
    public Func<CancellationToken, Task<ClipBodyMeasure>>? MeasureClipBody { get; set; }

    /// <summary>
    /// Measures the body of the GPose actor at an object index as <see cref="MeasureClipBody"/> does yours, with a spawned partner's
    /// Customize+ profile, for a Fix clipping layer's partner. Set by the plugin, null without a game.
    /// </summary>
    public Func<ushort, Guid?, CancellationToken, Task<ClipBodyMeasure>>? MeasureClipPartner { get; set; }

    /// <summary>The measure of a partner's body as it is drawn now, by its workspace's preset; null without a game or while it isn't there. Set by the workspace.</summary>
    public Func<Guid?, Func<CancellationToken, Task<ClipBodyMeasure>>?> ClipPartnerRead { get; set; } = _ => null;

    /// <summary>The partner a new Fix clipping layer of a document starts with (<see cref="ClipPartnerPick.Start"/>). Set by the workspace.</summary>
    public Func<TimelineDocument, ClipPartner?> NewClipPartner { get; set; } = _ => null;

    /// <summary>Whether a partner, by its workspace's preset, stands somewhere else in the scene than you; false while it isn't there. Set by the workspace.</summary>
    public Func<Guid?, bool> PartnerElsewhere { get; set; } = _ => false;

    /// <summary>The measures of your body and a partner's running for the open clip's Fix clipping layers (<see cref="MeasureClipBody"/>).</summary>
    public ClipMeasure ClipMeasure { get; } = new();

    /// <summary>
    /// Reads the skin openings of the GPose actor at an object index from its drawn body, with a spawned partner's Customize+ profile
    /// (null for any other actor), on a skeleton, for penetration layers; throws <see cref="IOException"/> with the problem. Set by the
    /// plugin, null without a game.
    /// </summary>
    public Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<BodyOpenings>>? ReadOpenings { get; set; }

    /// <summary>The read of the workspace's actor's skin openings (<see cref="ReadOpenings"/>).</summary>
    public OpeningMeasure Openings { get; } = new();

    /// <summary>
    /// Reads where the soft areas' skin is on the GPose actor at an object index, as <see cref="ReadOpenings"/> reads its openings, for
    /// impact layers; throws <see cref="IOException"/> with the problem. Set by the plugin, null without a game.
    /// </summary>
    public Func<ushort, Guid?, SkeletonDescription, CancellationToken, Task<ImpactBody>>? ReadImpactBody { get; set; }

    /// <summary>The reads of the workspace's actor's skin running for the open clip's impact layers (<see cref="ReadImpactBody"/>).</summary>
    public ImpactMeasure ImpactMeasure { get; } = new();

    /// <summary>
    /// The read of the workspace's actor's skin as it is drawn now, for an impact layer (<see cref="ReadImpactBody"/> on the actor, its
    /// partner profile and the editing skeleton); null without a game, an actor or a skeleton. Set by the workspace.
    /// </summary>
    public Func<Func<CancellationToken, Task<ImpactBody>>?> ImpactRead { get; set; } = () => null;

    /// <summary>Whether the workspace acts on your own character, the one <see cref="MeasureClipBody"/> reads (<see cref="ClipMeasure.OwnBody"/>).</summary>
    public bool OwnBody => ClipMeasure.OwnBody(IsSelf, ActorIndex);

    /// <summary>
    /// The bones the game's physics moves on the workspace's actor, read for the open clip, and again after a redraw, by <see cref="KeepPhysicsBones"/>;
    /// null while unknown or when they can't be read, which leaves nothing out.
    /// </summary>
    public ImmutableHashSet<string>? PhysicsBones { get; private set; }

    // What PhysicsBones was read for (the clip, the actor and the redraws seen), the clip and actor it belongs to, and the read running.
    private string? physicsKey;
    private string? physicsPlace;
    private (string Key, Task<ImmutableHashSet<string>?> Task, CancellationTokenSource Cancel)? physicsRead;

    // Counts redraws: one can load other physics files (a physics mod switched on), so the next ask reads them again.
    private static int physicsRedraws;

    /// <summary>Called, on any thread, when Penumbra redrew a character: every workspace reads its physics bones again.</summary>
    public static void PhysicsMayHaveChanged() => Interlocked.Increment(ref physicsRedraws);

    // How many redraws Penumbra reported of each object index.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> objectRedraws = new();

    /// <summary>Called, on any thread, when Penumbra redrew the object at <paramref name="index"/>: its body is read again (<see cref="RedrawsOf(int, int?)"/>).</summary>
    public static void Redrawn(int index) => objectRedraws.AddOrUpdate(index, 1, (_, count) => count + 1);

    /// <summary>How many redraws Penumbra reported of the object at <paramref name="index"/>.</summary>
    public static int RedrawsOf(int index) => objectRedraws.GetValueOrDefault(index);

    /// <summary>
    /// The redraws of <paramref name="actor"/>, with those of your own character's index <paramref name="player"/> when the actor is your
    /// posed copy, since Penumbra may report its redraw under either: a redraw can keep a draw object's address and still change the body.
    /// </summary>
    public static int RedrawsOf(int actor, int? player) => RedrawsOf(actor) + (player is { } own && own != actor ? RedrawsOf(own) : 0);

    // Counts mod setting changes and redraws, and when the last one came: every open clip asks again where its file resolves.
    private static int fileChanges;
    private static long fileChangedAt;
    // Penumbra may still be applying a change when it reports it: the check waits until changes stop this long.
    private const long FileCheckSettleMs = 500;

    /// <summary>Called, on any thread, when a mod setting changed or Penumbra redrew a character (<see cref="KeepFileCheck"/>).</summary>
    public static void FilesMayHaveChanged()
    {
        Volatile.Write(ref fileChangedAt, Environment.TickCount64);
        Interlocked.Increment(ref fileChanges);
    }

    /// <summary>
    /// The collection resolves the open clip's game path to another file than the one read, as after its mod was switched off
    /// (<see cref="TimelineWindowViews.ResolvesElsewhere"/>). Unlike the listener's captures this holds for every workspace's actor,
    /// followed or not. False until a check says otherwise.
    /// </summary>
    public bool ResolvesElsewhere { get; private set; }

    /// <summary>The file the collection resolves the open clip's game path to while <see cref="ResolvesElsewhere"/>, else null.</summary>
    public string? ResolvedNow { get; private set; }

    // The file the check is for (the open clip's as read), the changes counted when it last asked, and the ask running.
    private AnimationResource? fileCheckedFor;
    private int fileChecked;
    private (AnimationResource For, Task<string> Resolved)? fileCheck;

    /// <summary>
    /// Every frame: once mod changes or redraws stop for a moment, asks Penumbra where the open clip's file resolves now, off the
    /// draw, and keeps <see cref="ResolvesElsewhere"/>. A clip read anew starts from what it read.
    /// </summary>
    public void KeepFileCheck()
    {
        var resource = Source?.Resource;
        if (resource != fileCheckedFor)
        {
            fileCheckedFor = resource;
            fileChecked = Volatile.Read(ref fileChanges);
            ResolvesElsewhere = false;
            ResolvedNow = null;
        }
        if (fileCheck is { Resolved.IsCompleted: true } done)
        {
            fileCheck = null;
            // A failure is read here so it isn't reported as unobserved; the next change asks again.
            if (done.Resolved.Exception is { } error)
                Log.Debug(error, "Could not check where the open clip's file resolves.");
            else if (done.For == resource && TimelineWindowViews.ResolvesElsewhere(done.Resolved.Result, done.For) is { } elsewhere)
            {
                ResolvesElsewhere = elsewhere;
                ResolvedNow = elsewhere ? done.Resolved.Result : null;
            }
        }
        if (fileCheck != null || resource == null || Source is not { } source || Animations is not { } service)
            return;
        var changes = Volatile.Read(ref fileChanges);
        if (changes == fileChecked || Environment.TickCount64 - Volatile.Read(ref fileChangedAt) < FileCheckSettleMs)
            return;
        fileChecked = changes;
        fileCheck = (resource, service.ResolvePathAsync(source.Capture.CollectionId, resource.GamePath));
    }

    /// <summary>
    /// Keeps <see cref="PhysicsBones"/> to the open clip and actor: takes a finished read, and starts one, off the draw, the first
    /// time it is asked for a clip or an actor it wasn't read for, or after a redraw. Cheap to call every frame.
    /// </summary>
    public void KeepPhysicsBones()
    {
        if (physicsRead is { Task.IsCompleted: true } done)
        {
            physicsRead = null;
            done.Cancel.Dispose();
            // A failure is read here so it isn't reported as unobserved; a read cancelled for another clip runs again on coming back.
            _ = done.Task.Exception;
            physicsKey = done.Task.IsCanceled ? null : done.Key;
            // A cancelled read keeps the bones there were: after a redraw they stand until the new read ends.
            if (!done.Task.IsCanceled)
                PhysicsBones = done.Task.IsCompletedSuccessfully ? done.Task.Result : null;
        }
        if (Source is not { } source || ReadPhysicsBones is not { } read)
            return;
        var actor = ActorIndex;
        var place = $"{ClipKey(source)}|{actor}|";
        var key = place + Volatile.Read(ref physicsRedraws);
        if (physicsRead is { } running)
        {
            if (running.Key != key)
                running.Cancel.Cancel();
            return;
        }
        if (physicsKey == key)
            return;
        // Another clip or actor starts from nothing; a redraw keeps the old bones until the new ones are read.
        if (physicsPlace != place)
            PhysicsBones = null;
        physicsPlace = place;
        physicsKey = null;
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        physicsRead = (key, Task.Run(() => ReadLoaded(read, actor, token), token), cancel);
    }

    // Right after a redraw the character's files are still loading and the tree lists no physics file: an empty read is tried
    // again for a few seconds before it counts.
    private static async Task<ImmutableHashSet<string>?> ReadLoaded(Func<ushort?, CancellationToken, Task<ImmutableHashSet<string>?>> read,
        ushort? actor, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            var bones = await read(actor, token).ConfigureAwait(false);
            if (bones is not { IsEmpty: true } || attempt == 10)
                return bones;
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }

    // The faces' own lengths by expression library for the open clip's collection, race and face (packFramesKey), the
    // libraries asked for and not read yet, and the one read running.
    private readonly Dictionary<string, ImmutableDictionary<string, int>> packFrames = new(StringComparer.OrdinalIgnoreCase);
    // Lengths known before their library is read (SeedPackFrames): they stand for it until the read, which reads them from the file.
    private readonly Dictionary<string, ImmutableDictionary<string, int>> packSeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> packsAsked = [];
    private (string Pack, Task<ImmutableDictionary<string, int>> Task)? packRead;
    private (Guid Collection, string Race, string Face, string Clip)? packFramesKey;

    /// <summary>Moves on whenever <see cref="PackFrames"/> learns a library's lengths or starts over.</summary>
    public int PackFramesVersion { get; private set; }

    /// <summary>
    /// The own lengths of the faces in expression library <paramref name="pack"/> as the open clip's collection resolves it, by
    /// motion name: a mod's library, or a mod's copy of one the game has, may hold moving faces, which only their file knows
    /// the length of. Null while unknown; empty for the game's own file (the catalog lists those lengths). Asking for one
    /// reads it soon (<see cref="KeepPackFrames"/>).
    /// </summary>
    public ImmutableDictionary<string, int>? PackFrames(string? pack)
    {
        if (pack == null || packFramesKey == null)
            return null;
        if (packFrames.TryGetValue(pack, out var known))
            return known;
        if (!string.Equals(packRead?.Pack, pack, StringComparison.OrdinalIgnoreCase) && !packsAsked.Contains(pack, StringComparer.OrdinalIgnoreCase))
            packsAsked.Add(pack);
        return packSeeds.GetValueOrDefault(pack);
    }

    /// <summary>
    /// The face <paramref name="motion"/> of library <paramref name="pack"/> is <paramref name="frames"/> long, as a save into it just wrote
    /// it, for the open clip (<see cref="KeepPackFrames"/> having run for it): <see cref="PackFrames"/> knows it at once, also before and
    /// after the library is read.
    /// </summary>
    public void SeedPackFrames(string pack, string motion, int frames)
    {
        if (packFramesKey == null)
            return;
        packSeeds[pack] = (packSeeds.GetValueOrDefault(pack) ?? ImmutableDictionary<string, int>.Empty).SetItem(motion, frames);
        if (packFrames.TryGetValue(pack, out var known))
            packFrames[pack] = known.SetItem(motion, frames);
        PackFramesVersion++;
    }

    /// <summary>
    /// Every frame: takes a finished library read and starts the next one asked for, one at a time so many libraries don't
    /// load at once. Starts over for another clip, collection, race or face; a library changed while the clip is open is
    /// read again only when it opens again.
    /// </summary>
    public void KeepPackFrames()
    {
        (Guid, string, string, string)? key = Source is { } source && CatalogKey is { } catalog
            ? (source.Capture.CollectionId, catalog.RaceCode, catalog.Face, ClipKey(source))
            : null;
        if (key != packFramesKey)
        {
            packFramesKey = key;
            packFrames.Clear();
            packSeeds.Clear();
            packsAsked.Clear();
            packRead = null;
            PackFramesVersion++;
        }
        if (packRead is { Task.IsCompleted: true } done)
        {
            packRead = null;
            if (done.Task.Exception is { } error)
                Log.Debug(error, $"Could not read the face lengths of {done.Pack}.");
            var read = done.Task.IsCompletedSuccessfully ? done.Task.Result : ImmutableDictionary<string, int>.Empty;
            packFrames[done.Pack] = packSeeds.TryGetValue(done.Pack, out var seeds) ? seeds.SetItems(read) : read;
            PackFramesVersion++;
        }
        if (packRead != null || packsAsked.Count == 0 || packFramesKey is not { } wanted || Animations is not { } service)
            return;
        var pack = packsAsked[0];
        packsAsked.RemoveAt(0);
        packRead = (pack, Task.Run(() => service.FacePackFramesAsync(wanted.Collection, wanted.Race, wanted.Face, pack, CancellationToken.None)));
    }

    // The expression faces read for the open clip's collection, race and face and clip (as packFramesKey), and the cancel that
    // stops the read when another opens.
    private ((Guid Collection, TimelineCatalogKey Face, string Clip) Key, Task<ImmutableArray<ExpressionFace>> Task, CancellationTokenSource Cancel)?
        expressionFacesRead;

    /// <summary>
    /// The expression faces for the open clip, read once per clip, collection, race and face (a save, an undo or a new skeleton
    /// match keeps them); null until asked with <paramref name="start"/>, and without a service, a clip or a face folder.
    /// Never blocks the draw.
    /// </summary>
    public Task<ImmutableArray<ExpressionFace>>? ExpressionFaces(bool start)
    {
        (Guid, TimelineCatalogKey, string)? key = Source is { } open && CatalogKey is { } catalog
            ? (open.Capture.CollectionId, catalog, ClipKey(open))
            : null;
        if (expressionFacesRead is { } kept && kept.Key != key)
            DropExpressionFaces();
        if (expressionFacesRead is { } read)
            return read.Task;
        if (!start || Animations is not { } service || Source is not { } source || key is not { } wanted)
            return null;
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var task = Task.Run(() => service.ReadExpressionFacesAsync(source,
            global::InstantEdit.Services.Animations.Timeline.ExpressionFaces.Standalone(AnimationLibrary.Read(Data)), wanted.Item2, _ => { },
            token), token);
        expressionFacesRead = (wanted, task, cancel);
        return task;
    }

    // The expressions a library save can be used for (Use for), read from the game's data once; and whether a failed read was logged.
    private Task<ImmutableArray<ExpressionChoice>>? expressionChoices;
    private bool expressionChoicesLogged;

    /// <summary>
    /// The expressions a face saved into a library can be used for (<see cref="ExpressionUse.Choices"/>), read once off the framework thread,
    /// an expression whose timeline can't be read left out; the default while the read runs, empty when it failed (until
    /// <see cref="RetryExpressionChoices"/>).
    /// </summary>
    public ImmutableArray<ExpressionChoice> ExpressionChoices()
    {
        var read = expressionChoices ??= Task.Run(() => ExpressionUse.Choices(
            global::InstantEdit.Services.Animations.Timeline.ExpressionFaces.Standalone(AnimationLibrary.Read(Data)), path => Data.GetFile(path)?.Data,
            (key, e) => Log.Debug(e, $"Use for leaves out {key}: its timeline couldn't be read.")));
        if (!read.IsCompleted)
            return default;
        if (read.IsCompletedSuccessfully)
            return read.Result;
        if (!expressionChoicesLogged)
            Log.Warning(read.Exception, "Couldn't read the expressions for Use for.");
        expressionChoicesLogged = true;
        return [];
    }

    /// <summary>The save popup opened: a read of the expressions that failed is tried again.</summary>
    public void RetryExpressionChoices()
    {
        if (expressionChoices is { IsCompleted: true, IsCompletedSuccessfully: false })
        {
            expressionChoices = null;
            expressionChoicesLogged = false;
        }
    }

    /// <summary>Stops and forgets the expression faces' read and the mouth shapes' read: the clip or the window closes.</summary>
    public void DropExpressionFaces()
    {
        DropMouthShapes();
        if (expressionFacesRead is not { } read)
            return;
        expressionFacesRead = null;
        read.Cancel.Cancel();
        read.Cancel.Dispose();
        // Read so a failure isn't reported as unobserved once it ends.
        _ = read.Task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    // The mouth shapes bases read for the open clip, keyed as expressionFacesRead, and the cancel that stops the read.
    private ((Guid Collection, TimelineCatalogKey Face, string Clip) Key, Task<MouthShapesRead> Task, CancellationTokenSource Cancel)? mouthShapesRead;

    /// <summary>
    /// The mouth shapes bases for the open clip's face, read once per clip, collection, race and face, as <see cref="ExpressionFaces"/>;
    /// null until asked with <paramref name="start"/>, and without a service, a clip or a face folder. Never blocks the draw.
    /// </summary>
    public Task<MouthShapesRead>? MouthShapes(bool start)
    {
        (Guid, TimelineCatalogKey, string)? key = Source is { } open && CatalogKey is { } catalog
            ? (open.Capture.CollectionId, catalog, ClipKey(open))
            : null;
        if (mouthShapesRead is { } kept && kept.Key != key)
            DropMouthShapes();
        if (mouthShapesRead is { } read)
            return read.Task;
        if (!start || Animations is not { } service || Source is not { } source || key is not { } wanted)
            return null;
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var task = Task.Run(() => service.MouthShapesAsync(source, wanted.Item2, token), token);
        mouthShapesRead = (wanted, task, cancel);
        return task;
    }

    /// <summary>Stops and forgets the mouth shapes' read (<see cref="DropExpressionFaces"/> does too).</summary>
    public void DropMouthShapes()
    {
        if (mouthShapesRead is not { } read)
            return;
        mouthShapesRead = null;
        read.Cancel.Cancel();
        read.Cancel.Dispose();
        _ = read.Task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    /// <summary>The open startup's loop read for Match startup to loop, shared by the Add menus and the layer panel.</summary>
    public LoopPoseReader LoopPose { get; }

    public AnimationEditService? Animations { get; }
    public TimelineCatalog Catalog { get; }
    public AnimationPreviewService Preview { get; }
    public AnimationPlayback Playback { get; }
    /// <summary>Shows bone layers live on the GPose actor; null when animation editing is unavailable.</summary>
    public MotionLiveDisplay? MotionDisplay { get; }
    public IDataManager Data { get; }
    public IFramework Framework { get; }
    public IPluginLog Log { get; }
    public FileDialogManager FileDialog { get; } = new();

    /// <summary>The clip shown, null before one is read.</summary>
    public AnimationTimelineSource? Source { get; set; }
    /// <summary>The editor of the clip's document; kept from clip to clip. Its copies and pastes carry this session's <see cref="Imports"/>.</summary>
    public TimelineEditor? Editor
    {
        get => clipEditor;
        set
        {
            clipEditor = value;
            if (value != null)
                value.Imports = Imports;
        }
    }
    private TimelineEditor? clipEditor;

    /// <summary>The view of one of the clip's bending props, which edits that prop's layers in <see cref="Editor"/>'s document; set by the workspace.</summary>
    public PropView? Prop { get; set; }

    /// <summary>Whether a prop's view is on screen in place of the clip's own timeline.</summary>
    public bool PropShown => Prop?.Editor != null;

    /// <summary>
    /// The editor on screen: a prop's view's while one is shown, else <see cref="Editor"/>. For what draws and edits layers. Saving,
    /// Preview, Live, kept edits, partner links and imports keep <see cref="Editor"/>, the clip's own.
    /// </summary>
    public TimelineEditor? ShownEditor => Prop?.Editor ?? Editor;

    /// <summary>The skeleton the layers on screen name bones of: the shown prop's, else the clip's (<see cref="EditingSkeleton()"/>).</summary>
    public SkeletonDescription? ShownSkeleton() => PropShown ? Prop!.Skeleton : EditingSkeleton();

    /// <summary>The catalog's lists for the clip's race; null for a clip not made for a player race.</summary>
    public TimelineCatalogKey? CatalogKey { get; set; }
    /// <summary>Whether the playhead followed the game's play of the clip last frame (Preview, Live or Follow playing).</summary>
    public bool PlayheadFollows { get; set; }

    /// <summary>Files imported for the document, by game path: sounds, effects and the copies a fix or a look makes.</summary>
    public Dictionary<string, TimelineImport> Imports { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Where the collection gets each sound's or effect's path, by collection and path (see PathOrigin).
    private readonly Dictionary<(Guid Collection, string Path), Task<(TimelinePathOrigin Origin, string? ModName)>> pathOrigins = [];

    /// <summary>
    /// Where the open clip's collection gets <paramref name="gamePath"/>, read once on a task (<see cref="AnimationEditService.PathOriginAsync"/>);
    /// null with no clip open. The properties panel and the save row share it. Framework thread.
    /// </summary>
    public Task<(TimelinePathOrigin Origin, string? ModName)>? PathOrigin(string gamePath)
    {
        if (Source == null || gamePath.Length == 0 || Animations is not { } service)
            return null;
        var collection = Source.Capture.CollectionId;
        var key = (collection, gamePath.ToLowerInvariant());
        if (!pathOrigins.TryGetValue(key, out var read))
            pathOrigins[key] = read = Task.Run(() => service.PathOriginAsync(collection, gamePath, CancellationToken.None));
        return read;
    }

    /// <summary> Forgets where the collection got each path, with the sounds read for another clip. </summary>
    public void ForgetPathOrigins() => pathOrigins.Clear();

    private readonly Dictionary<ushort, AtchTable?> attachTables = [];

    /// <summary>The game's own attach table of a race (101 for c0101), read once; null when the game has none or it can't be read.</summary>
    public AtchTable? AttachTable(ushort race)
    {
        if (!attachTables.TryGetValue(race, out var table))
        {
            try { table = Data.GetFile(AtchTable.GamePath(race))?.Data is { } bytes ? AtchTable.Parse(bytes) : null; }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                Log.Warning(e, $"Could not read the attach table of c{race:D4}.");
                table = null;
            }
            attachTables[race] = table;
        }
        return table;
    }

    /// <summary> Whether the document must not change now: nothing to edit, or a save, undo or reload is running. </summary>
    /// <summary>Edits wait: no editable clip, a read or save running, or (in the play group) the shared frame past this clip's end.</summary>
    public bool ReadOnly => Busy || Editor?.PastEnd == true;

    /// <summary>No editable clip, or a read or save running. What stops Live and holds the autosave; past the end doesn't.</summary>
    public bool Busy => Source?.Document == null || busy();

    /// <summary>What holds the clip while <see cref="Busy"/>, as a waiting preview names it: no editable clip reads as a save.</summary>
    public ClipHold Hold => Source?.Document == null ? ClipHold.Save : heldBy();

    /// <summary> What else keeps the document read-only: a read, save or undo running, set once the window has built its parts. </summary>
    public void KeepReadOnlyWhile(Func<bool> running) => busy = running;

    /// <summary><see cref="KeepReadOnlyWhile(Func{bool})"/> with what holds it (<see cref="Hold"/>).</summary>
    public void KeepReadOnlyWhile(Func<bool> running, Func<ClipHold> holder)
    {
        busy = running;
        heldBy = holder;
    }

    /// <summary> An imported file's own bytes by its game path, such as a sound added to a set. </summary>
    public byte[]? ImportBytes(string gamePath) =>
        Imports.TryGetValue(gamePath, out var import) && import.Files.TryGetValue(gamePath, out var bytes) ? bytes : null;

    /// <summary>The open clip's rebuild for the character's race, chosen in the save footer; null keeps its race.</summary>
    public RaceRebuild? Rebuild { get; set; }

    /// <summary>The clip (<see cref="ClipKey"/>) Keep its own was picked for by hand in the save footer, so kept edits keep that choice; null for none.</summary>
    public string? KeepOwnFor { get; set; }

    /// <summary>
    /// The partner tracks of the document's link layers, set by <see cref="PartnerLinks"/> on the framework update: the same
    /// instance while no track was added, replaced or removed, as the views and Live compare it by reference.
    /// </summary>
    public MotionLinkSet Links { get; set; } = MotionLinkSet.Empty;

    /// <summary>Each planned link layer's state, by layer key; replaced only when a state changed, so views can key on it.</summary>
    public ImmutableDictionary<string, LinkState> LinkStates { get; set; } = PartnerLinks.NoStates;

    /// <summary>A link track of this workspace is being built or waits to be: a save or Preview start waits for it.</summary>
    public bool LinksBuilding { get; set; }

    /// <summary>Whether what puts <paramref name="layers"/> into the motion waits: one bakes with a partner's body track (<see cref="MotionAppend.BakesPartner"/>), and tracks are being built.</summary>
    public bool BakeWaits(IReadOnlyList<MotionLayer> layers) => LinksBuilding && MotionAppend.BakesPartner(layers);

    /// <summary>
    /// Whether a penetration layer's stroke hits aren't placed for the clip as it is now (<see cref="StrokeHitBuilds.Waits"/>): a save or
    /// Preview start waits for them as for a link track. Set by the workspace.
    /// </summary>
    public Func<bool> HitsWait { get; set; } = () => false;

    /// <summary>Where a penetration or impact layer's hits stand and how many it placed, by layer key, for its panel. Set by the workspace.</summary>
    public Func<string, (StrokeHitState State, int Count)> StrokeHitsOf { get; set; } = _ => (StrokeHitState.Waiting, 0);

    /// <summary>The frames of an impact layer's hits last found, by layer key, for the ticks on its bar (<see cref="StrokeHitBuilds.Ticks"/>). Set by the workspace.</summary>
    public Func<string, System.Collections.Immutable.ImmutableArray<int>> HitTicksOf { get; set; } = _ => [];

    /// <summary>Opens the sound picker for a penetration or impact layer's hit sound, by layer key. Set by the workspace.</summary>
    public Action<string> ChooseStrokeSound { get; set; } = _ => { };

    /// <summary>
    /// A penetration layer's track waits for a skin opening: a read of the body it reads runs, or its track was built without the skin it
    /// now has and its new build runs or waits. Its link doesn't count as changed meanwhile (<see cref="LinksUnsaved"/>).
    /// </summary>
    public bool LinksAwaitOpenings { get; set; }

    /// <summary>A link's partner as texts name it, by preset: "You" for null, the partner's name, null once its preset is gone. Set by the workspace.</summary>
    public Func<Guid?, string?> PartnerName { get; set; } = preset => preset == null ? "You" : null;

    /// <summary>Opens Apply preset to a mod on the open clip's mod. Set by the workspace.</summary>
    public Action? ApplyPresetToMod { get; set; }

    /// <summary>The expression library a save copies faces from several sets into, as texts name it. Set by the workspace.</summary>
    public Func<string> ExpressionLibraryName { get; set; } = () => FaceLibraryMod.AutoLibraryName;

    /// <summary>Where a save copies faces from several sets, as texts name it: "this mod" with Expressions to on This mod, else the library. Set by the workspace.</summary>
    public Func<string> CopiedFacesPlace { get; set; } = () => FaceLibraryMod.AutoLibraryName;

    /// <summary>The other workspaces whose link layers follow this clip, by actor name (<see cref="ITimelineHost.LinkedBy"/>). Set by the workspace.</summary>
    public Func<IReadOnlyList<string>> LinkedBy { get; set; } = () => [];

    /// <summary>The Link layer picker the Add menus open and the link panel asks for partners; set by the workspace.</summary>
    public LinkPicker? LinkPicker { get; set; }

    /// <summary>The Penetration layer picker the Add menus open and the penetration panel asks for partners; set by the workspace.</summary>
    public PenetrationPicker? PenetrationPicker { get; set; }

    /// <summary>The Impact layer picker; set by the workspace.</summary>
    public ImpactPicker? ImpactPicker { get; set; }

    /// <summary>Copies and syncs layers with the other actors' clips, for the layer menu; set by the workspace.</summary>
    public LayerShare? LayerShare { get; set; }

    /// <summary>
    /// The content of the partner tracks the clip's file holds its active link layers baked with, by layer key (<see cref="LinkTrack.Print"/>):
    /// from the last save in this window, or the saved edit Edit again opened; empty before either.
    /// </summary>
    public ImmutableDictionary<string, string> SavedPrints { get; set; } = MotionLinks.NoPrints;

    /// <summary>
    /// The clip (<see cref="ClipKey"/>) whose last save in this window baked the layers in, while it has none since: the others' links
    /// to it keep their last track (<see cref="LinkCandidate.Baked"/>). Null otherwise.
    /// </summary>
    public string? BakedClip { get; set; }

    /// <summary>
    /// The open document's link layers follow partner tracks of other content than its file holds (see <see cref="MotionLinks.Unsaved"/>),
    /// once no track waits for a skin opening (<see cref="LinksAwaitOpenings"/>).
    /// </summary>
    public bool LinksUnsaved => !LinksAwaitOpenings && Editor is { } editor && MotionLinks.Unsaved(editor.Document.Motion, Links, SavedPrints);

    /// <summary>The prints <paramref name="journal"/>'s save baked its links with, for <see cref="SavedPrints"/> once Edit again opens it.</summary>
    public static ImmutableDictionary<string, string> SavedPrintsOf(AnimationEditJournal journal) =>
        journal.Request.Timeline?.LinkPrints is { Count: > 0 } prints ? prints : MotionLinks.NoPrints;

    /// <summary>
    /// The skeleton <paramref name="loaded"/>'s motion is edited on: its rebuild's, else the one it was made for;
    /// null while it is unknown.
    /// </summary>
    public SkeletonDescription? EditingSkeleton(AnimationTimelineSource loaded)
    {
        var fresh = Fresh(loaded);
        return fresh.Rebuild?.Target.Skeleton ?? fresh.Clip.Resolution?.Selected?.Skeleton;
    }

    /// <summary>The open clip's <see cref="EditingSkeleton(AnimationTimelineSource)"/>; null while nothing is open.</summary>
    public SkeletonDescription? EditingSkeleton() => Source is { } source ? EditingSkeleton(source) : null;

    /// <summary>
    /// The source with the clip's latest skeleton match: choosing a skeleton under Source after
    /// opening the timeline must still allow a length change. Only a capture of the same file counts:
    /// the Live preview plays a copy under the same capture, and its match knows no choice. The
    /// capture gets the match too, since saves, face edits and reloads send it. With a motion from Blender in
    /// the document, that motion is the source's base motion; with a <see cref="Rebuild"/>, the source carries it.
    /// </summary>
    public AnimationTimelineSource Fresh(AnimationTimelineSource current)
    {
        // A motion from Blender in the document is the motion everything edits, previews and saves. The
        // same source, motion and rebuild give the same instance, so per-frame callers don't churn.
        var matched = Matched(current);
        var replacement = Editor?.Document.Replacement;
        var rebuild = Rebuild;
        if (replacement == null && rebuild == null)
            return matched;
        if (freshCache is { } cached && ReferenceEquals(cached.Source, matched) && ReferenceEquals(cached.Replacement, replacement) &&
            cached.Rebuild == rebuild)
            return cached.Result;
        var result = matched.WithReplacement(replacement) with { Rebuild = rebuild };
        freshCache = (matched, replacement, rebuild, result);
        return result;
    }

    private (AnimationTimelineSource Source, MotionReplacement? Replacement, RaceRebuild? Rebuild, AnimationTimelineSource Result)? freshCache;

    /// <summary>
    /// Every frame: keeps the open clip's latest skeleton match in <see cref="Source"/>. A motion from Blender
    /// is never kept there: it is the document's, so undo takes it away, and <see cref="Fresh"/> adds it.
    /// </summary>
    public void KeepMatch()
    {
        if (Source is { } current)
            Source = Matched(current);
    }

    /// <summary><paramref name="current"/> with the clip's latest skeleton match, without the document's motion from Blender (see <see cref="Fresh"/>).</summary>
    public AnimationTimelineSource Matched(AnimationTimelineSource current)
    {
        // Matched for the file as loaded (after a save or an undo): the listener's matches are for the file captured.
        // The capture still gets the clip's match, as below; never another race's (Load as different race), which is for that race's file.
        if (current.FileMatched)
            return current.LoadedAs is { DonorPath: not null } ||
                   ReferenceEquals((current.Startup ? current.Capture.Startup : current.Capture.Clip)?.Resolution, current.Clip.Resolution)
                ? current : WithResolution(current, current.Clip.Resolution);
        var resolution = LatestMatch(current.Capture, current.Clip, current.Startup, current.Resource.Hash);
        return ReferenceEquals(resolution, current.Clip.Resolution) ? current : WithResolution(current, resolution);
    }

    /// <summary>
    /// <paramref name="current"/>'s capture with its loop's latest skeleton match, to read the loop while its startup
    /// is open: the capture kept with the startup holds the loop as it was when the startup opened.
    /// </summary>
    public AnimationCapture WithLoopMatch(AnimationTimelineSource current)
    {
        var loop = current.Capture.Clip;
        var resolution = LatestMatch(current.Capture, loop, false);
        return ReferenceEquals(resolution, loop.Resolution) ? current.Capture : current.Capture with { Clip = loop with { Resolution = resolution } };
    }

    /// <summary>
    /// <paramref name="capture"/> pointed at another actor: a respawned partner is a new object, and the save checks the actor the
    /// capture names. Its clip, Id and collection stay, so a preset whose collection changed is still refused.
    /// </summary>
    public static AnimationCapture Retargeted(AnimationCapture capture, ushort index, ulong actorId, long address) =>
        capture with { ActorIndex = index, ActorId = actorId, ActorAddress = address };

    /// <summary>The open clip, its expression's face too, points at the actor now at <paramref name="index"/> (a respawn).</summary>
    public void Retarget(ushort index, ulong actorId, long address)
    {
        if (Source is not { } current)
            return;
        var moved = current with { Capture = Retargeted(current.Capture, index, actorId, address) };
        if (moved.Face is { } face)
            moved = moved with { Face = face with { Capture = Retargeted(face.Capture, index, actorId, address) } };
        Source = moved;
    }

    /// <summary>The object index of the workspace's actor in GPose; null outside it or when its actor isn't there.</summary>
    public ushort? ActorIndex
    {
        get
        {
            try { return Playback.ActorIndex(); }
            catch (InvalidOperationException) { return null; }
        }
    }

    /// <summary>
    /// The listener's recent clips of this workspace's actor: as they come while the listener follows it, as they were
    /// while it follows another; outside GPose your own character's.
    /// </summary>
    public ImmutableArray<AnimationCapture> History => Animations is not { } service ? []
        : ActorIndex is { } index ? service.Observer.HistoryAt(index) : service.Observer.History;

    /// <summary>The listener's latest skeleton match for <paramref name="clip"/>, the loop or startup of <paramref name="owner"/>; its own when there is none.</summary>
    private SkeletonResolution? LatestMatch(AnimationCapture owner, AnimationClip clip, bool startup, string? fileHash = null)
    {
        if (Animations == null)
            return clip.Resolution;
        foreach (var capture in History)
        {
            if (capture.Id != owner.Id)
                continue;
            var latest = startup ? capture.Startup : capture.Clip;
            // Another source context is still this clip when the listener heard the file the window read: a capture taken
            // before a mod's file reached the game, read again from the mod.
            if (latest != null && latest.GamePath == clip.GamePath && latest.BindingFingerprint == clip.BindingFingerprint &&
                (latest.SourceContext == clip.SourceContext ||
                 fileHash is { Length: > 0 } && capture.Sources.Any(s => s.GamePath == clip.GamePath && s.Hash == fileHash)))
                return latest.Resolution;
            break;
        }
        // The capture shows another file now (the preview copy), so a choice made under Source
        // reaches the timeline through the match kept for its own file, on the capture's actor.
        return Animations.Observer.LatestResolution(owner.ActorId, clip) ?? clip.Resolution;
    }

    /// <summary>
    /// <paramref name="current"/> with its clip matched to <paramref name="resolution"/>, in its capture too, and in the face
    /// an expression plays: that face is the expression's clip. Another race's clip (Load as different race) leaves the capture
    /// as it is: its clip is that race's file's, and saves and reloads send the capture of the actor's own.
    /// </summary>
    internal static AnimationTimelineSource WithResolution(AnimationTimelineSource current, SkeletonResolution? resolution)
    {
        var clip = current.Clip with { Resolution = resolution };
        var face = current.Face is { } played ? played with { Clip = played.Clip with { Resolution = resolution },
            Capture = played.Capture with { Clip = played.Capture.Clip with { Resolution = resolution } } } : null;
        var capture = current.LoadedAs is { DonorPath: not null } ? current.Capture
            : current.Startup ? current.Capture with { Startup = clip } : current.Capture with { Clip = clip };
        return current with { Clip = clip, Capture = capture, Face = face };
    }

    /// <summary> A key for "the same clip", which survives a reload after a save. </summary>
    public static string ClipKey(AnimationTimelineSource current) => $"{current.Capture.Id}|{current.Startup}|{current.Clip.GamePath}";

    /// <summary> <see cref="ClipKey(AnimationTimelineSource)"/> for a capture's loop or startup. </summary>
    public static string ClipKey(AnimationCapture capture, bool startup) =>
        $"{capture.Id}|{startup}|{(startup ? capture.Startup : capture.Clip)?.GamePath}";

    public static string ErrorText(Exception? error)
    {
        var inner = error is AggregateException aggregate ? aggregate.InnerException ?? aggregate : error;
        return inner?.Message is { Length: > 0 } message ? message : "Something went wrong.";
    }

    /// <summary> The vanilla sound .wav and .ogg imports are built on, read once from game data off the draw path. </summary>
    public byte[] ScdTemplate()
    {
        lock (templateLock)
        {
            if (scdTemplate != null)
                return scdTemplate;
            byte[]? bytes = null;
            try { bytes = Data.GetFile(ScdBuilder.TemplatePath)?.Data; }
            catch (Exception e) when (e is not OutOfMemoryException) { Log.Warning(e, "Could not read the template sound for imports."); }
            if (bytes == null)
                throw new InvalidDataException("Couldn't read the game's template sound, so .wav and .ogg files can't be imported. You can still import .scd files.");
            try { ScdBuilder.CheckTemplate(bytes); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Warning(e, "The template sound for imports changed.");
                throw new InvalidDataException("The game's template sound changed, so .wav and .ogg files can't be imported. You can still import .scd files.");
            }
            return scdTemplate = bytes;
        }
    }

    public bool GameFileExists(string gamePath)
    {
        try { return Data.FileExists(gamePath); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }
}
