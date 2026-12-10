using System.Collections.Immutable;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

internal sealed partial class AnimationEditService : IDisposable
{
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly PenumbraIpc penumbra;
    private readonly AnimationModService animationMods;
    private readonly AnimationNative native;
    private readonly AnimationBakeService baker;
    private readonly AnimationResources resources;
    private readonly AnimationJournalStore journals;
    private readonly AnimationCommitService commits;
    private readonly AnimationCatalog catalog;
    private readonly AnimationSkeletonIndex skeletons;
    private readonly IDataManager data;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, AtchTable> atchTables = new();
    private readonly IPluginLog log;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? cancellation;
    private Task work = Task.CompletedTask;
    // Starting work checks Busy and replaces work; the UI and a character send can both start some.
    private readonly object launchLock = new();
    // Each job's number, counted under launchLock (0 before the first), and how the last one to end ended, written by its own task.
    private long jobNumber;
    private volatile JobEnding? jobEnded;
    private bool disposed;
    private ImmutableArray<AnimationEditJournal> recovery;
    // What the saves of the latest Save every actor batch read and wrote (see BatchSources): one batch runs at a time.
    private (Guid Id, BatchSources Sources)? latestBatch;
    // The instant startup jobs of this session, by id: their journals read as timeline saves, so the save history is told.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> instantStartups = new();
    // The save history's writes from journal saves, off the saving thread.
    private readonly History.HistoryWriteQueue historyWrites = new();
    public AnimationObserver Observer { get; }
    /// <summary>PAP files no character is playing, such as a mod's animations sent from a mod window.</summary>
    public AnimationFiles Files { get; }
    /// <summary>The hand shapes the user saved from a posed hand.</summary>
    public HandShapeLibrary HandShapes { get; }
    /// <summary>The Timeline bone layers the user saved as presets.</summary>
    public LayerPresetLibrary LayerPresets { get; }
    /// <summary>Which attach point each prop model is held with, learned from props seen held.</summary>
    internal PropAttachTypes PropTypes { get; }
    public bool Busy => !work.IsCompleted;
    public bool CanCancel { get; private set; }
    public string Status { get; private set; } = "Select an animation.";
    public ImmutableArray<AnimationEditJournal> Recovery => recovery;
    /// <summary>The backups the saves took of the files they replaced, beside the edit records; the save history checks them by name.</summary>
    internal ModelBackupStore RecoveryBackups { get; }
    public AnimationEditResult? LastResult { get; private set; }
    /// <summary>Whether the most recent operation of any kind ended in an error.</summary>
    public bool LastFailed { get; private set; }
    /// <summary>
    /// The newest job's number, 0 before the first: counted as the job starts, under the launch lock, on the thread that starts it; read on any
    /// thread. A character send's sample (<see cref="SampleForCharacterAsync"/>) holds the service busy without one.
    /// </summary>
    public long Job => Interlocked.Read(ref jobNumber);
    /// <summary>How the last job to end ended, by its number; written by the job's own task before it completes, read on the framework thread.</summary>
    public JobEnding? Ended => jobEnded;
    /// <summary>How many days edit records are kept (Settings > Cache).</summary>
    public int RecordDays => (int)Math.Round(journals.CurrentRetention.TotalDays);
    /// <summary>Where the Timeline window keeps its unsaved edits (<see cref="TimelineAutosave"/>).</summary>
    internal AnimationJournalStore Journals => journals;
    public void StartObservation() => Observer.Start();
    public void StopObservation() => Observer.Stop();

    public AnimationEditService(IDalamudPluginInterface pi, IFramework framework, IObjectTable objects, IClientState clientState,
        ITargetManager targets, IDataManager data, ISigScanner scanner, PenumbraIpc penumbra, AnimationModService animationMods, ModelBackupStore backups,
        Configuration configuration, IPluginLog log, string? recoveryRoot, History.HistoryLog? history = null)
    {
        this.framework = framework; this.objects = objects; this.penumbra = penumbra; this.animationMods = animationMods; this.log = log; this.data = data;
        native = new AnimationNative(scanner);
        expressionLibrary = () => configuration.ExpressionLibrary;
        catalog = new AnimationCatalog(data);
        // Read now, off the framework thread: a play's skeleton check (PlayProblemNow) needs it there.
        _ = Task.Run(() => catalog.PapTable);
        resources = new AnimationResources(penumbra, animationMods, data, framework, log);
        // Journals and the pre-edit file backups are the only copies Undo relies on: they live in the config folder until a
        // cache folder outside temp is confirmed (temp cleaners empty the default %TEMP% cache, issue #8), then in that cache.
        // Null: the confirmed cache didn't open, so edits and undos are refused. The Timeline's autosaves stay in the config folder.
        var configDirectory = pi.ConfigDirectory.FullName;
        recoveryUnavailable = recoveryRoot is null;
        // Records an older version kept in the cache move to the config folder, only while that is where they live.
        if (CacheStartup.ImportsLegacy(configuration.CacheFolderConfirmed))
        {
            try { AnimationJournalStore.ImportLegacy(TextureFiles.CacheRootFor(configuration.TextureCacheDirectory), configDirectory); }
            catch (Exception error) { log.Warning(error, "Could not move animation recovery records out of the cache."); }
        }
        journals = new AnimationJournalStore(recoveryRoot ?? configDirectory, message => log.Warning("{Message}", message), () => configuration.CacheRetention,
            autosaveDirectory: configDirectory);
        recovery = journals.Load().ToImmutableArray();
        // Each save and undo goes into the save history once its journal says so; this only touches the history log.
        // The saving thread can be the game's: what the save changes is read from its journal here, and written on the thread pool, one
        // save at a time in the order they came.
        if (history != null)
        {
            void Warn(Exception error) => log.Warning(error, "An animation save couldn't be added to the save history.");
            journals.Saved += journal =>
            {
                if (journal.State is not ("Completed" or "Undone" or "FilesUndone"))
                    return;
                Action<History.HistoryLog>? change;
                try { change = History.AnimationHistory.Change(journal, recovery, instantStartups.ContainsKey(journal.Id), DateTimeOffset.UtcNow); }
                catch (Exception error)
                {
                    Warn(error);
                    return;
                }
                if (change != null)
                    historyWrites.Enqueue(() => History.AnimationHistory.Apply(history, change, Warn));
            };
        }
        RecoveryBackups = recoveryRoot is null ? ModelBackupStore.Unavailable(CacheFolderRules.UnavailableMessage) : new ModelBackupStore(recoveryRoot, () => configuration.CacheRetention);
        commits = new AnimationCommitService(animationMods, resources, RecoveryBackups, journals, backups, () => configuration.Studio.ModAuthor);
        baker = new AnimationBakeService(native, framework);
        skeletons = new AnimationSkeletonIndex(animationMods, resources, framework, log, () => TextureFiles.EnsureCacheRoot(configuration.TextureCacheDirectory),
            () => configuration.ReadInstalledMods);
        FaceLibraries = new FaceLibraryIndex(animationMods.FaceLibraryRootsAsync, path =>
            {
                try { return data.FileExists(path); }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            },
            () => TextureFiles.EnsureCacheRoot(configuration.TextureCacheDirectory), () => configuration.ReadInstalledMods, log);
        Observer =new AnimationObserver(framework, objects, clientState, targets, penumbra, native, resources, catalog, skeletons, log,
            new LoopFades(configDirectory, message => log.Warning("{Message}", message)));
        Files = new AnimationFiles(framework, objects, penumbra, resources, skeletons);
        HandShapes = new HandShapeLibrary(configDirectory, message => log.Warning("{Message}", message));
        LayerPresets = new LayerPresetLibrary(Path.Combine(configDirectory, "LayerPresets"), message => log.Warning("{Message}", message));
        PropTypes = new PropAttachTypes(configDirectory, message => log.Warning("{Message}", message));
    }

    // The confirmed cache folder didn't open: nothing may be saved or undone without its backups.
    private readonly bool recoveryUnavailable;

    /// <summary>Refuses a save or undo while the cache folder that keeps their backups is unavailable.</summary>
    private void RequireRecovery() => CacheStartup.RequireRecovery(recoveryUnavailable);
    public void Cancel() { if (CanCancel) cancellation?.Cancel(); }

    /// <summary>The skeleton library saved in the cache folder, which source skeletons are matched from.</summary>
    public SkeletonLibraryStatus SkeletonLibrary => skeletons.Status;
    /// <summary>The game's PAP load table, read on first use; null when the game's file can't be read.</summary>
    internal PapLoadTable? PapTable => catalog.PapTable;
    public DateTime? SavedSkeletonLibraryUtc() => skeletons.SavedLibraryUtc();

    /// <summary>Builds the skeleton library again, then matches every listed animation to a skeleton again.</summary>
    public void RebuildSkeletonLibrary() => _ = RebuildSkeletonLibraryAsync();

    private async Task RebuildSkeletonLibraryAsync()
    {
        try
        {
            await skeletons.RebuildAsync(lifetime.Token);
            if (!disposed) await framework.RunOnFrameworkThread(Observer.RefreshSkeletonMatches);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { log.Warning(e, "Could not rebuild the skeleton library."); }
    }

    /// <summary>The expression libraries the installed mods add, saved in the cache folder like the skeleton library.</summary>
    public FaceLibraryIndex FaceLibraries { get; }

    /// <summary>
    /// The face animation folders a race's player faces use (<see cref="LipSyncRaces.PlayerFolders"/>); null when they can't be read.
    /// Reads the game's sheets the first time, so only off the game thread.
    /// </summary>
    public Func<ushort, IReadOnlySet<ushort>?> PlayerFaceFolders { get; set; } = _ => null;

    /// <summary>Builds the expression set list again; the Timeline's pickers use the new one once it is done.</summary>
    public void RebuildFaceLibraries() => _ = RebuildFaceLibrariesAsync();

    private async Task RebuildFaceLibrariesAsync()
    {
        try { await FaceLibraries.RebuildAsync(lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception e) { log.Warning(e, "Could not rebuild the expression set list."); }
    }

    /// <summary>Loads the saved expression set list, or builds it the first time.</summary>
    public void StartFaceLibraries() => FaceLibraries.Start(lifetime.Token);

    /// <summary>After Read my installed mods is turned on: loads both saved lists, or builds the ones not saved yet.</summary>
    public void StartModLibraries()
    {
        // Animations matched while it was off are matched again once the library is built. Rebuild also waits for a
        // load or build another caller started in the meantime, then matches again.
        if (skeletons.Status.State is SkeletonLibraryState.Ready or SkeletonLibraryState.NotLoaded) skeletons.StartSessionLibrary(lifetime.Token);
        else RebuildSkeletonLibrary();
        StartFaceLibraries();
    }

    /// <summary>Every installed mod's folder name, display name and folder on disk, by name, for the Timeline's props from mods.</summary>
    internal async Task<ImmutableArray<(string Directory, string Name, string Root)>> InstalledModsAsync() =>
        [.. (await animationMods.FaceLibraryRootsAsync().ConfigureAwait(false))
            .Where(mod => mod.Directory.Length > 0 && mod.Root.Length > 0)
            .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ThenBy(mod => mod.Directory, StringComparer.OrdinalIgnoreCase)];

    /// <summary>A mod's option settings in <paramref name="collection"/>; null when the collection has none for it (see <see cref="AnimationModService.ModSettingsAsync"/>).</summary>
    internal Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> ModSettingsAsync(Guid collection, string modDirectory) =>
        animationMods.ModSettingsAsync(collection, modDirectory);

    /// <summary>Whether a mod is on in <paramref name="collection"/> (see <see cref="AnimationModService.ModEnabledAsync"/>).</summary>
    internal Task<bool> ModEnabledAsync(Guid collection, string modDirectory) =>
        animationMods.ModEnabledAsync(collection, modDirectory);

    /// <summary>What a New option save would change in <paramref name="collection"/> (see <see cref="AnimationModService.OptionChangeAsync"/>).</summary>
    internal Task<(bool TurnsOn, bool Raises, IReadOnlyDictionary<string, IReadOnlyList<string>>? Picks)> OptionChangeAsync(Guid collection,
        string modDirectory, string group, IReadOnlySet<string> gamePaths, bool aboveEvery = false) =>
        animationMods.OptionChangeAsync(collection, modDirectory, group, gamePaths, aboveEvery);

    /// <summary>Every collection Penumbra has, by Id, with its name.</summary>
    internal Task<IReadOnlyDictionary<Guid, string>> CollectionNamesAsync() => animationMods.CollectionNamesAsync();

    /// <summary>Penumbra's mod folder; throws when it has none.</summary>
    internal Task<string> ModRootAsync() => animationMods.AnimationModRootAsync();

    /// <summary>What Penumbra resolves <paramref name="gamePath"/> to in <paramref name="collection"/>: a file, or the game path itself when no mod serves it.</summary>
    internal Task<string> ResolvePathAsync(Guid collection, string gamePath) =>
        animationMods.ResolveAnimationPathAsync(collection, gamePath);
    /// <summary>The collection Penumbra uses for the object at <paramref name="objectIndex"/>; null when it can't tell.</summary>
    internal async Task<Guid?> CollectionOfAsync(ushort objectIndex) => (await penumbra.GetCollectionTargetAsync(objectIndex))?.Id;
    /// <summary>The file <paramref name="gamePath"/> resolves to in <paramref name="collection"/>, with its hash and mod.</summary>
    internal async Task<AnimationResource> ReadResourceAsync(Guid collection, string gamePath, CancellationToken token) =>
        (await resources.ReadAsync(collection, gamePath, token)).Resource;

    /// <summary>
    /// The installed expression libraries for <paramref name="race"/>'s <paramref name="face"/> that
    /// <paramref name="collection"/> plays: each game path is resolved through Penumbra. Nothing in game changes.
    /// </summary>
    public async Task<ImmutableArray<FaceLibrary>> ActiveFaceLibrariesAsync(Guid collection, string race, string face, CancellationToken token)
    {
        var candidates = FaceLibraries.Libraries.Where(l => l.Race == race && l.Face == face).ToList();
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var gamePath in candidates.Select(l => l.GamePath).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try { resolved[gamePath] = await animationMods.ResolveAnimationPathAsync(collection, gamePath); }
            catch (Exception e) when (e is IOException or InvalidDataException) { resolved[gamePath] = null; }
        }
        return FaceLibraryIndex.Active(candidates, race, face, path => resolved.GetValueOrDefault(path));
    }

    /// <summary>Starts the job and returns its task, which takes a failure into <see cref="Status"/>. Null, starting nothing, while busy.</summary>
    private Task? Launch(Func<CancellationToken, Task> action, Guid? jobId = null, AnimationClip? clip = null)
    {
        lock (launchLock)
        {
            if (Busy || disposed) return null;
            return LaunchLocked(action, jobId, clip);
        }
    }

    private Task LaunchLocked(Func<CancellationToken, Task> action, Guid? jobId, AnimationClip? clip)
    {
        // The listener's lists are the framework thread's: inline there, queued from a worker thread's launch (phase 4 Task 17 (7)). The job
        // waits for it, so its own failure's report never lands first on the same tick, and a throw in it fails the job (review F2).
        var cleared = clip != null ? framework.RunOnFrameworkThread(() => Observer.ReportOperationError(clip, null)) : Task.CompletedTask;
        cancellation?.Dispose(); cancellation = new CancellationTokenSource();
        var token = cancellation.Token; CanCancel = true; LastFailed = false;
        var job = Interlocked.Increment(ref jobNumber);
        work = Task.Run(async () =>
        {
            var failed = false;
            try
            {
                await cleared;
                await action(token);
                if (jobId is { } id) LastResult = new AnimationEditResult(id, true, Status, recovery.FirstOrDefault(r => r.Id == id)?.ModDirectory);
            }
            catch (OperationCanceledException)
            {
                Status = "Cancelled before saving.";
                if (jobId is { } id) LastResult = new AnimationEditResult(id, false, Status);
            }
            catch (Exception e)
            {
                LastFailed = failed = true;
                Status = e.InnerException?.Message ?? e.Message; log.Warning(e, "Animation edit operation failed.");
                if (clip != null) await framework.RunOnFrameworkThread(() => Observer.ReportOperationError(clip, Status));
                if (jobId is { } id) LastResult = new AnimationEditResult(id, false, Status);
            }
            finally
            {
                CanCancel = false;
                jobEnded = new JobEnding(job, Status, failed);
            }
        });
        return work;
    }

    public void Edit(AnimationBakeRequest request) => Launch(async token =>
    {
        RequireRecovery();
        native.EnsureAvailable();
        if (request.Destination == AnimationDestination.NewMod && !ModPaths.IsSafeNewModName(request.ModName))
            throw new InvalidDataException("Choose a valid mod name before saving.");
        if (request.Operation is not (AnimationOperation.ExcludeBones or AnimationOperation.RepairSkeleton))
            throw new InvalidOperationException("This kind of edit is no longer supported.");
        if (request.Operation == AnimationOperation.ExcludeBones && request.ExcludedBones.IsEmpty)
            throw new InvalidDataException("Untick at least one animated bone first.");
        if (AnimationBones.Problem(request.Capture.Clip, request.ExcludedBones) is { } exclusion)
            throw new InvalidDataException(exclusion);
        if (request.Capture.UnavailableReason != null) throw new InvalidOperationException(request.Capture.UnavailableReason);
        if (request.IncludeStartup && request.Capture.Startup == null) throw new InvalidOperationException("No unique startup animation was found.");
        // Rebakes use only the selected source skeleton and, on repair, a standard
        // skeleton; none of them touches the current rig.
        await CheckActorAsync(request.Capture, false);
        await resources.CheckAsync(request.Capture.CollectionId, request.Capture.Sources, token);
        Status = "Reading animation files";
        var clips = request.IncludeStartup ? new[] { request.Capture.Clip, request.Capture.Startup! } : [request.Capture.Clip];
        foreach (var clip in clips)
            if (clip.Resolution is { } resolution &&
                (resolution.Selected == null || resolution.State != SkeletonResolutionState.Matched))
                throw new InvalidOperationException(resolution.Reason ?? "Choose a compatible skeleton first.");
        if (request.Operation == AnimationOperation.RepairSkeleton &&
            clips.FirstOrDefault(clip => request.RepairTarget is not { } target || AnimationBones.Standard(clip, target) == null) is { } unrepairable)
            throw new InvalidOperationException(request.RepairTarget is { } missing
                ? $"No {AnimationBones.StandardName(missing)} skeleton was found for {unrepairable.GamePath}."
                : "Choose the skeleton to repair onto first.");
        await resources.CheckSkeletonsAsync(request.Capture, clips, token);
        var manifest = await resources.ManifestAsync(request.Capture, clips.Select(clip => clip.GamePath), request.Destination, token);
        // Sounds and effects Off: the collection plays a clip's twin, and rebaking it would drop the clip's sounds and effects.
        if (SilentTwinMeta.SilentTwinProblem(manifest.Resources) is { } off)
            throw new InvalidOperationException(off);
        var outputs = ImmutableDictionary.CreateBuilder<string, byte[]>();
        var dir = journals.DirectoryFor(request.Id); Directory.CreateDirectory(dir);
        var races = await RaceRestsAsync(request.Capture, token);
        string? note = null;
        foreach (var clip in clips.Distinct())
        {
            await CheckActorAsync(request.Capture, false);
            var source = outputs.TryGetValue(clip.GamePath, out var prior) ? prior : manifest.Files[clip.GamePath];
            var skeletonBytes = clip.Resolution?.Selected is { } selected
                ? (await resources.ReadSkeletonAsync(request.Capture.CollectionId, selected.Source, token)).Bytes
                : manifest.Files[clip.SkeletonPath];
            var baked = await baker.BakeAsync(source, skeletonBytes, clip, request, dir, message => Status = message, token,
                () => CheckIdentityOnFramework(request.Capture, true), races);
            outputs[clip.GamePath] = baked.Bytes;
            note ??= baked.Note;
        }
        var journal = await commits.PrepareAsync(request, manifest, outputs.ToImmutable(), token);
        recovery = recovery.Insert(0, journal);
        await commits.CommitAsync(journal, manifest, async () =>
        {
            await CheckActorAsync(request.Capture, false);
            await resources.CheckSkeletonsAsync(request.Capture, clips, token);
            await framework.RunOnFrameworkThread(() => CheckIdentityOnFramework(request.Capture, true));
        }, message =>
        {
            Status = message;
            if (message.StartsWith("Committing", StringComparison.Ordinal)) CanCancel = false;
        }, token);
        // An in-place commit just changed the hash of its own captured sources -
        // and, for a rebake that had to land at a fresh path, their resolved
        // location too. The game may not reload the file, so the observer will
        // never revisit this clip to notice on its own; update it now so a retry
        // (or Refresh) does not immediately fail CheckAsync against this same edit.
        if (request.Destination == AnimationDestination.InPlace)
        {
            var updatedSources = request.Capture.Sources.Select(s =>
                journal.Files.FirstOrDefault(f => f.GamePath == s.GamePath) is { } file
                    ? s with
                    {
                        Hash = file.AfterHash, ResolvedPath = file.Target,
                        ModDirectory = file.ModDirectory, ModRoot = file.ModRoot, RelativePath = file.RelativePath,
                    }
                    : s).ToImmutableArray();
            await framework.RunOnFrameworkThread(() => Observer.UpdateSources(request.Capture.Id, updatedSources));
        }
        journal.State = "Completed";
        journal.Message = (request.Operation == AnimationOperation.ExcludeBones
            ? "Animation activated without the unticked bones."
            : "Repaired animation activated.") + (note == null ? "" : " " + note);
        journals.Save(journal); Status = journal.Message;
    }, request.Id, request.Capture.Clip);

    /// <summary>
    /// Samples the clip's animation file on the skeleton it was made for and hands the take to
    /// <paramref name="deliver"/>, whose message becomes the status. Nothing in game changes.
    /// </summary>
    public void SendToBlender(AnimationCapture capture, bool startup, Func<AnimationTake, CancellationToken, Task<string>> deliver) => Launch(async token =>
    {
        var take = await SampleForBlenderAsync(capture, startup, message => Status = message, token);
        Status = "Sending the animation to Blender";
        Status = await deliver(take, token);
    });

    /// <summary>
    /// Samples the playing animation for a character send, holding the service busy meanwhile so no
    /// other animation job reads and samples at the same time; refused while it is busy itself.
    /// </summary>
    public Task<AnimationTake> SampleForCharacterAsync(AnimationCapture capture, Action<string> status, CancellationToken token)
    {
        lock (launchLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Busy)
                throw new InvalidOperationException("Another animation job is running. Wait for it to finish, then send again.");
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var sample = Task.Run(() => SampleForBlenderAsync(capture, false, status, linked.Token), linked.Token);
            work = sample.ContinueWith(_ => linked.Dispose(), TaskScheduler.Default);
            return sample;
        }
    }

    /// <summary>
    /// Samples a detected clip's animation file on the skeleton it was made for, into a take for
    /// Blender, reporting progress to <paramref name="status"/>. Nothing in game changes.
    /// </summary>
    private async Task<AnimationTake> SampleForBlenderAsync(AnimationCapture capture, bool startup, Action<string> status, CancellationToken token)
    {
        var clip = startup ? capture.Startup ?? throw new InvalidOperationException("No linked startup animation was found.") : capture.Clip;
        if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } source })
            throw new InvalidOperationException(clip.Resolution?.Reason ?? "Choose the skeleton this animation was made for first.");
        status("Reading the animation file");
        var (resource, pap) = await resources.ReadAsync(capture.CollectionId, clip.GamePath, token);
        var (_, skeleton) = await resources.ReadSkeletonAsync(capture.CollectionId, source.Source, token);
        var name = AnimationPresentation.ExportName(capture, startup);
        var facts = new Dictionary<string, string>
        {
            ["gamePath"] = clip.GamePath,
            ["clip"] = clip.Name,
            ["skeleton"] = source.Source.Resource.GamePath,
            ["mod"] = resource.ModName ?? resource.ModDirectory ?? "",
        };
        return await AnimationClipExport.SampleAsync(framework, pap, skeleton, clip, source, name, facts, status, token);
    }

    /// <summary>Samples a clip of a PAP file on the chosen skeleton and hands the take to <paramref name="deliver"/>.</summary>
    public void SendFileToBlender(AnimationFileClip clip, SkeletonCandidate skeleton, Func<AnimationTake, CancellationToken, Task<string>> deliver) => Launch(async token =>
    {
        Status = $"Reading {clip.Source.DisplayName}";
        var take = await Files.SampleAsync(clip, skeleton, message => Status = message, token);
        Status = "Sending the animation to Blender";
        Status = await deliver(take, token);
    });

    /// <summary>Undoes a save; the job's task, which completes once the journal is undone or the undo failed (null while busy).</summary>
    public Task? Undo(AnimationEditJournal journal) => Launch(async _ =>
    {
        RequireRecovery();
        if (LaterEditUsesAdded(journal, recovery))
            throw new IOException("A later timeline edit uses a file this edit added. Undo that edit first.");
        // Files undo by their hashes alone, so no character is needed.
        CanCancel = false;
        await commits.UndoFilesAsync(journal, LibraryInUse(journal, recovery));
        // The expression set list follows the library files the undo put back.
        if (journal.Library is { } library)
            await FaceLibraries.UpdateAsync(library.ModDirectory, library.Name, library.ModRoot, LibraryPaths(journal));
        journal.State = "Undone"; journal.Message = UndoneMessage(journal.Message); journals.Save(journal); Status = journal.Message;
    });

    /// <summary>
    /// Undoes every save of Save every actor's <paramref name="batch"/> as one job, newest first (see <see cref="BatchJournals"/>). Every
    /// save is checked first as its own undo will find it once the newer ones are undone (<see cref="AnimationCommitService.CheckBatchUndo"/>),
    /// so a refusal leaves them all as they are; only an older save's switch, in a mod whose switch a newer save changes, is checked at its own turn.
    /// The job's task, as <see cref="Undo"/>'s.
    /// </summary>
    public Task? UndoBatch(Guid batch) => Launch(async _ =>
    {
        RequireRecovery();
        var saves = BatchJournals(recovery, batch);
        if (saves.Count == 0) throw new InvalidOperationException("These saves have already been undone.");
        var others = recovery.Where(journal => journal.Request.Batch != batch).ToArray();
        CanCancel = false;
        await UndoInTurnAsync(saves, async all =>
        {
            if (all.Any(journal => LaterEditUsesAdded(journal, others)))
                throw new IOException("A later timeline edit uses a file this edit added. Undo that edit first.");
            await commits.PreflightBatchUndoAsync(all, journal => LibraryInUse(journal, others));
        }, async journal =>
        {
            await commits.UndoFilesAsync(journal, LibraryInUse(journal, others));
            if (journal.Library is { } library)
                await FaceLibraries.UpdateAsync(library.ModDirectory, library.Name, library.ModRoot, LibraryPaths(journal));
            journal.State = "Undone"; journal.Message = UndoneMessage(journal.Message); journals.Save(journal); Status = journal.Message;
        });
    });

    /// <summary>The game paths of the library files a save wrote, its race files' too: all in one library mod.</summary>
    private static string[] LibraryPaths(AnimationEditJournal journal) => [.. AnimationCommitService.Libraries(journal).Select(library => library.File.GamePath)];

    /// <summary>The reads and writes of Save every actor's <paramref name="batch"/>, kept while it is the latest batch.</summary>
    private BatchSources SourcesOf(Guid batch)
    {
        lock (launchLock)
        {
            if (latestBatch is not { } known || known.Id != batch)
                latestBatch = known = (batch, new BatchSources());
            return known.Sources;
        }
    }

    /// <summary>The saves of <paramref name="batch"/> an undo puts back, newest first: not those undone already or never written (Not saved).</summary>
    internal static List<AnimationEditJournal> BatchJournals(IEnumerable<AnimationEditJournal> journals, Guid batch) =>
        [.. journals.Where(journal => journal.Request.Batch == batch && journal.State is not ("Undone" or "FilesUndone")).OrderByDescending(journal => journal.CreatedUtc)];

    /// <summary><paramref name="check"/> on every save of <paramref name="newestFirst"/>, then each undone in turn: a refusal undoes none.</summary>
    internal static async Task UndoInTurnAsync(IReadOnlyList<AnimationEditJournal> newestFirst, Func<IReadOnlyList<AnimationEditJournal>, Task> check,
        Func<AnimationEditJournal, Task> undo)
    {
        await check(newestFirst);
        foreach (var journal in newestFirst)
            await undo(journal);
    }

    /// <summary>An undo's message: "Files recovered.", and the note that copied faces stay when the library was left (<see cref="AnimationCommitService.LibraryUndo.Leave"/>).</summary>
    internal static string UndoneMessage(string before) =>
        before.Contains(AnimationCommitService.LibraryLeftMessage, StringComparison.Ordinal)
            ? "Files recovered. " + AnimationCommitService.LibraryLeftMessage
            : "Files recovered.";
    /// <summary>
    /// Whether a later edit of <paramref name="journals"/> that isn't undone relies on a file <paramref name="journal"/> added (a face pack
    /// in its own mod too), or saved over it (an in-place save of an added startup renames it): that edit must be undone first. An older
    /// edit that reused the file never holds a newer one's undo, which puts back what was there. A face pack of the mod's own the save wrote
    /// over where the mod maps it counts as added: a later save may play faces only it holds. A file the later edit found in a known mod
    /// (<see cref="AnimationEditJournal.ReusedFrom"/>) holds only an edit that added it to that mod.
    /// </summary>
    internal static bool LaterEditUsesAdded(AnimationEditJournal journal, IEnumerable<AnimationEditJournal> journals)
    {
        var files = journal.Files.Where(f => f.AddedFor != null || f.FacePack || !f.Twin && ModFacePackMeta.IsPackPath(f.GamePath)).ToList();
        bool SavedOver(AnimationFileChange change) => change.AddedFor == null && files.Any(f =>
            string.Equals(f.GamePath, change.GamePath, StringComparison.OrdinalIgnoreCase) && string.Equals(f.ModRoot, change.ModRoot, StringComparison.OrdinalIgnoreCase));
        bool Reuses(AnimationEditJournal other, string path)
        {
            var from = other.ReusedFrom.FirstOrDefault(pair => string.Equals(pair.Key, path, StringComparison.OrdinalIgnoreCase)).Value;
            return files.Any(f => string.Equals(f.GamePath, path, StringComparison.OrdinalIgnoreCase) &&
                (from == null || string.Equals(f.ModDirectory, from, StringComparison.OrdinalIgnoreCase)));
        }
        return files.Count > 0 && journals.Any(other => other.Id != journal.Id && other.State is not ("Undone" or "FilesUndone") &&
            other.CreatedUtc > journal.CreatedUtc && (other.ReusedFiles.Any(path => Reuses(other, path)) || other.Files.Any(SavedOver)));
    }

    /// <summary>
    /// Whether a later edit of <paramref name="journals"/> that isn't undone plays its faces from a library file
    /// <paramref name="journal"/> wrote (its race files too), having found them all there already (<see cref="AnimationEditJournal.ReusedFiles"/>).
    /// </summary>
    internal static bool LibraryInUse(AnimationEditJournal journal, IEnumerable<AnimationEditJournal> journals)
    {
        var paths = AnimationCommitService.Libraries(journal).Select(library => library.File.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return paths.Count > 0 && journals.Any(other => other.Id != journal.Id && other.State is not ("Undone" or "FilesUndone") &&
            other.CreatedUtc > journal.CreatedUtc && other.ReusedFiles.Any(paths.Contains));
    }

    /// <summary>Why a clip can't be played on a character: it moves bones the character's skeleton lacks.</summary>
    public const string SkeletonTooSmall = "Your character's skeleton lacks bones this animation moves. Playing it could crash the game.";

    /// <summary>Why a body clip can't play while the character's body skeleton can't be read, as during a redraw.</summary>
    public const string NotDrawn = "The character is not drawn.";

    /// <summary>A save's result when <see cref="SkeletonTooSmall"/> holds for the capture's character: saved all the same, as the mod may be meant for others.</summary>
    public const string SavedSkeletonTooSmall = "Saved. Your character's skeleton lacks bones this animation moves, so playing it could crash the game.";

    /// <summary>
    /// <see cref="SkeletonTooSmall"/> when <paramref name="pap"/>'s clip of binding fingerprint <paramref name="fingerprint"/> has a
    /// track past the bones or float slots of the character at <paramref name="actor"/>'s partial skeleton <paramref name="partial"/>,
    /// another problem when the file has no such clip, else null (also when the character or the file can't be read). Framework thread.
    /// </summary>
    public string? PlayProblem(ushort actor, int partial, byte[] pap, string fingerprint)
    {
        if (AnimationRuntime.PartialSize(objects[actor], partial) is not { } size) return null;
        try
        {
            return AnimationSkeleton.PapFitsSize(pap, size.Bones, size.Floats, fingerprint) switch
            {
                false => SkeletonTooSmall,
                null => "The edited clip is missing from the built file.",
                true => null,
            };
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// <see cref="SkeletonTooSmall"/> when the body PAP <paramref name="timeline"/> plays on the character at
    /// <paramref name="actor"/>, as its collection resolves it, has a clip with a track past the character's body skeleton:
    /// the game would sample it outside the pose. Every clip of the file counts, as they all play on the body skeleton.
    /// Null when it fits or can't be told: expressions, timelines without a body PAP, files that can't be read.
    /// </summary>
    public async Task<string?> PlayProblemAsync(ushort actor, ushort timeline, CancellationToken token)
    {
        // shortcut: only bt_common body PAPs of LoadType 0/2 timelines on human characters with a collection are checked, never
        // expressions (their faces come from face PAPs the face skeleton plays); widen it if another kind of mod ever crashes the game.
        if (catalog.FindAny(timeline) is not { IsExpression: false } entry) return null;
        var (size, race) = await framework.RunOnFrameworkThread(() => (AnimationRuntime.PartialSize(objects[actor], 0), AnimationRuntime.RaceCode(objects[actor])));
        if (size is not { } body || race == null) return null;
        var collection = await penumbra.GetCollectionTargetAsync(actor);
        if (collection == null) return null;
        var table = await Task.Run(() => catalog.PapTable, token);
        foreach (var path in AnimationCatalog.CandidatePapPaths(entry, [$"chara/human/{race}/skeleton/base/b0001/skl_{race}b0001.sklb"], table))
        {
            byte[] bytes;
            try { bytes = (await resources.ReadAsync(collection.Id, path, token)).Bytes; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { continue; }
            var fits = await framework.RunOnFrameworkThread(() =>
            {
                try { return AnimationSkeleton.PapFitsSize(bytes, body.Bones, body.Floats) != false; }
                catch (InvalidDataException) { return true; }
            });
            if (!fits) return SkeletonTooSmall;
        }
        return null;
    }

    // PlayProblemNow's verdicts: whether a file fits a body skeleton of so many bones and float slots, until the file changes.
    private readonly Dictionary<(string File, long Length, long Written, int Bones, int Floats), bool> fitVerdicts = [];

    // The body timelines PlayProblemNow found no file to check for, each logged once.
    private readonly HashSet<ushort> uncheckedTimelines = [];

    /// <summary>
    /// <see cref="PlayProblemAsync"/> on the framework thread, right before a play: <see cref="SkeletonTooSmall"/> when the body
    /// PAP <paramref name="timeline"/> plays on the character at <paramref name="actor"/> has a clip past its body skeleton,
    /// <see cref="NotDrawn"/> while that skeleton can't be read (after a redraw the game binds the clip as soon as it is back),
    /// else null, also when it can't be told. Each file is read once per skeleton size until it changes.
    /// </summary>
    public string? PlayProblemNow(ushort actor, ushort timeline)
    {
        if (catalog.FindAny(timeline) is not { IsExpression: false } entry) return null;
        var subject = objects[actor];
        if (AnimationRuntime.RaceCode(subject) is not { } race) return null;
        var size = AnimationRuntime.PartialSize(subject, 0);
        var collection = size == null ? null : penumbra.GetCollectionTargetOnFramework(actor);
        var paths = AnimationCatalog.CandidatePapPaths(entry, [$"chara/human/{race}/skeleton/base/b0001/skl_{race}b0001.sklb"], catalog.PapTable);
        // No body PAP known for it (a load type other than 0 or 2): it can't be told, and plays unchecked.
        if (paths.IsEmpty && uncheckedTimelines.Add(timeline))
            log.Information("Timeline {Timeline} has no known body file, so it plays without the skeleton check.", timeline);
        return AnimationPreviewRules.BodyPlayProblem(size != null,
            size is { } body && collection != null && paths.Any(path => FitsNow(collection.Id, path, body.Bones, body.Floats) == false));
    }

    /// <summary>Whether the file <paramref name="collection"/> loads at <paramref name="gamePath"/> fits the skeleton; null when it can't be read.</summary>
    private bool? FitsNow(Guid collection, string gamePath, int bones, int floats)
    {
        try
        {
            var resolved = animationMods.ResolveAnimationPathOnFramework(collection, gamePath);
            var file = Path.IsPathRooted(resolved) ? new FileInfo(resolved) : null;
            var key = (resolved, file?.Length ?? 0, file?.LastWriteTimeUtc.Ticks ?? 0, bones, floats);
            if (fitVerdicts.TryGetValue(key, out var known)) return known;
            bool fits;
            try { fits = AnimationSkeleton.PapFitsSize(resources.ReadResolvedNow(gamePath, resolved), bones, floats) != false; }
            catch (InvalidDataException) { fits = true; }
            if (fitVerdicts.Count >= 256) fitVerdicts.Clear();
            fitVerdicts[key] = fits;
            return fits;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Debug(e, "Could not check {GamePath} against the skeleton.", gamePath);
            return null;
        }
    }

    /// <summary>
    /// The character the capture came from (your own, or a GPose actor) must still be there with the
    /// same collection, and with <paramref name="skeleton"/> the same object and partial skeleton.
    /// </summary>
    private async Task CheckActorAsync(AnimationCapture capture, bool skeleton = true)
    {
        if (disposed) throw new OperationCanceledException();
        var player = await framework.RunOnFrameworkThread(() => AnimationRuntime.Capture(objects[capture.ActorIndex], null));
        if (player == null || player.ActorId != capture.ActorId || skeleton && player.Address != capture.ActorAddress)
            throw new InvalidOperationException(capture.ActorIndex >= 200
                ? "The GPose character this animation was captured from is gone or has changed. Refresh the capture."
                : "The captured player is gone or has changed. Refresh the capture.");
        var collection = await penumbra.GetCollectionTargetAsync(player.ObjectIndex);
        if (collection?.Id != capture.CollectionId) throw new InvalidOperationException("The player's collection changed. Refresh the capture.");
        if (skeleton && !player.Bindings.Any(b => b.Partial == capture.Clip.Partial && b.SkeletonFingerprint == capture.Clip.SkeletonFingerprint))
            throw new InvalidOperationException("The player's skeleton changed. Refresh the capture.");
    }
    private void CheckIdentityOnFramework(AnimationCapture capture, bool address)
    {
        if (disposed) throw new OperationCanceledException();
        var identity = AnimationRuntime.Identity(objects[capture.ActorIndex]);
        if (identity == null || identity.Value.ActorId != capture.ActorId || address && identity.Value.Address != capture.ActorAddress)
            throw new InvalidOperationException("The captured player changed. Refresh the capture.");
        animationMods.CheckAnimationCollectionOnFramework(identity.Value.Index, capture.CollectionId);
    }
    public void Dispose()
    {
        disposed = true; cancellation?.Cancel(); lifetime.Cancel(); Observer.Dispose();
        baker.Dispose();
        // A history write still queued would land after the next load read the log.
        if (!historyWrites.Drain(TimeSpan.FromSeconds(2)))
            log.Warning("An animation save was still being added to the save history at unload.");
    }
}
