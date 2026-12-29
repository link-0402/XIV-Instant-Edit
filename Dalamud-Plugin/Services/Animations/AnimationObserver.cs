using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Diagnostics;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

internal sealed class AnimationObserver : IDisposable
{
    /// <summary>
    /// What an active timeline's TMBs name: the motions it plays, the face libraries it loads and,
    /// read first, its own file (an expression's timeline, for the Timeline tool).
    /// </summary>
    private sealed record TimelineReferences(ImmutableHashSet<string> Motions, ImmutableArray<string> FacePacks, AnimationResource? Root)
    {
        public static readonly TimelineReferences None = new(ImmutableHashSet<string>.Empty, [], null);
    }

    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly ITargetManager targets;
    private readonly PenumbraIpc penumbra;
    private readonly AnimationNative native;
    private readonly AnimationResources resources;
    private readonly AnimationCatalog catalog;
    private readonly AnimationSkeletonIndex skeletons;
    private readonly IPluginLog log;
    private readonly ConcurrentDictionary<string, (DateTime At, SkeletonResolution Result)> resolutions = [];
    private readonly ConcurrentDictionary<string, string> manualChoices = [];
    // The choices and matches above by choice key, with the choices saves carry to the files they wrote.
    private readonly SkeletonChoices choices;
    private readonly ConcurrentDictionary<string, string> operationErrors = [];
    // Timelines outside the emotes, idles and movement that the loader played: heard from then on.
    private readonly ConcurrentDictionary<ushort, AnimationCatalog.Timeline> heard = [];
    private Task matching = Task.CompletedTask;
    private readonly CancellationTokenSource lifetime = new();
    private readonly RuntimeCaptureCache runtimeCache = new();
    private readonly AnimationResourceCache resourceCache = new();
    private readonly ConcurrentDictionary<string, AnimationPap> parsedPaps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimelineReferences> motionCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ImmutableDictionary<int, float>> durations = new(StringComparer.Ordinal);
    private CancellationTokenSource? listening;
    private CancellationTokenSource? observation;
    private volatile bool listeningEnabled;
    private readonly ConcurrentDictionary<string, ImmutableDictionary<int, string>> prints = new(StringComparer.Ordinal);
    private RuntimeChangeStamp? lastStamp;
    private DateTime nextFallback;
    private Guid resourceCollection;
    private string? resourceMapKey;
    // Penumbra's resource paths of the followed character, reused while nothing that changes them happened:
    // the query takes over a millisecond on the framework thread, and observations come every 1.5 s or
    // more often (blinks and blends change the stamp's controls every couple of seconds).
    private const long ResourcePathsMaxAgeMs = 10_000;
    // A new timeline's files load over the first moments: until then each observation asks again.
    private const long ResourcesSettleMs = 2_000;
    // One object, swapped whole: the worker, the framework thread and Penumbra's event thread all touch it.
    private sealed record CachedPaths(ushort Index, Guid Collection, int Key, bool Settled, long At, int Generation,
        Dictionary<string, HashSet<string>> Paths);
    private volatile CachedPaths? resourcePaths;
    private volatile bool resourcePathsStale;
    // When something last changed what the character loads besides its timelines: a redraw, a mod
    // setting, another character. Paths read sooner than ResourcesSettleMs after it aren't settled.
    private long resourcesChangedAt;
    // The stamp's timelines and skeletons, which decide what is loaded, and since when they are as they are.
    private int resourceKey;
    private long resourceKeySince;
    private Task pending = Task.CompletedTask;
    private ulong actor;
    private int generation;
    private ImmutableArray<AnimationCapture> history = [];
    // The other actors' lists, kept while the listener follows this one (framework thread only).
    private readonly CaptureHistories histories = new();
    /// <summary>The recent clips of the actor followed now.</summary>
    public ImmutableArray<AnimationCapture> History => history;
    /// <summary>
    /// The recent clips of the actor at <paramref name="objectIndex"/>: the followed one's as they come, another's as they were
    /// when the listener last followed it. Framework thread.
    /// </summary>
    public ImmutableArray<AnimationCapture> HistoryAt(ushort objectIndex)
    {
        var followed = history;
        return !followed.IsEmpty && followed[0].ActorIndex == objectIndex ? followed : histories.At(objectIndex);
    }
    public ulong Actor => actor;
    public string Status { get; private set; } = "Waiting for your character";
    /// <summary>The startup to loop fades measured while listening (<see cref="LoopFadeWatch"/>).</summary>
    public LoopFades LoopFades { get; }
    private readonly LoopFadeWatch fadeWatch;

    public AnimationObserver(IFramework framework, IObjectTable objects, IClientState clientState, ITargetManager targets, PenumbraIpc penumbra,
        AnimationNative native, AnimationResources resources, AnimationCatalog catalog, AnimationSkeletonIndex skeletons, IPluginLog log,
        LoopFades loopFades)
    {
        this.framework = framework; this.objects = objects; this.clientState = clientState; this.targets = targets; this.penumbra = penumbra;
        this.native = native; this.resources = resources; this.catalog = catalog;
        this.skeletons = skeletons;
        this.log = log;
        choices = new SkeletonChoices(resolutions, manualChoices, ChoiceKey);
        LoopFades = loopFades;
        loopFades.KeyOf = id => catalog.FindAny(id)?.Key;
        fadeWatch = new LoopFadeWatch(loopFades, StartsInto);
    }

    /// <summary>
    /// Whether <paramref name="startup"/> leads into <paramref name="loop"/>: a heard capture pairs them, the Emote sheet's
    /// family does, or their keys are one name's "_start" and "_loop" (idle and pose siblings the sheet doesn't pair).
    /// </summary>
    private bool StartsInto(ushort startup, ushort loop)
    {
        if (history.Any(capture => capture.Startup?.Timeline == startup && capture.Clip.Timeline == loop))
            return true;
        if (catalog.FindAny(loop) is not { } looped)
            return false;
        return looped.Startups.Contains(startup) || catalog.FindAny(startup) is { Key: var key } &&
               key.EndsWith("_start", StringComparison.Ordinal) && looped.Key == key[..^"_start".Length] + "_loop";
    }
    public void Start()
    {
        if (listeningEnabled || lifetime.IsCancellationRequested) return;
        listeningEnabled = true;
        skeletons.StartSessionLibrary(lifetime.Token);
        listening = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lastStamp = null;
        nextFallback = DateTime.MinValue;
        resourcePaths = null;
        penumbra.ResourcesChanged += MarkResourcePathsStale;
        penumbra.ObjectRedrawn += OnObjectRedrawn;
        framework.Update += Update;
    }

    private void MarkResourcePathsStale()
    {
        resourcePathsStale = true;
        Volatile.Write(ref resourcesChangedAt, Environment.TickCount64);
    }

    private void OnObjectRedrawn(int index)
    {
        if (resourcePaths is not { } cached || cached.Index == index)
            MarkResourcePathsStale();
    }

    /// <summary>
    /// The followed character's resource paths: the last ones while its timelines and skeletons are as they
    /// were when those settled, no mod setting changed, it wasn't redrawn and they are less than 10 s old;
    /// otherwise Penumbra's again.
    /// </summary>
    private async Task<Dictionary<string, HashSet<string>>> ResourcePathsAsync(ushort index, Guid collection, int key, long keySince)
    {
        var now = Environment.TickCount64;
        var asked = Volatile.Read(ref generation);
        if (!resourcePathsStale && resourcePaths is { } cached && cached.Generation == asked && cached.Index == index &&
            cached.Collection == collection && cached.Key == key && cached.Settled && now - cached.At < ResourcePathsMaxAgeMs)
            return cached.Paths;
        // Cleared before asking, so a change while Penumbra answers asks again next time.
        resourcePathsStale = false;
        var paths = await penumbra.GetResourcePathsAsync(index) ?? throw new IOException("Penumbra's loaded files for your character are unavailable.");
        var since = Math.Max(keySince, Volatile.Read(ref resourcesChangedAt));
        // An observation of a character followed before isn't kept for the one followed now.
        if (asked == Volatile.Read(ref generation))
            resourcePaths = new CachedPaths(index, collection, key, now - since >= ResourcesSettleMs, now, asked, paths);
        return paths;
    }
    public void Stop()
    {
        if (!listeningEnabled) return;
        listeningEnabled = false;
        framework.Update -= Update;
        penumbra.ResourcesChanged -= MarkResourcePathsStale;
        penumbra.ObjectRedrawn -= OnObjectRedrawn;
        resourcePaths = null;
        observation?.Cancel();
        observation?.Dispose();
        observation = null;
        listening?.Cancel();
        listening?.Dispose();
        listening = null;
        lastStamp = null;
        runtimeCache.Clear();
        resourceCache.Clear();
        parsedPaps.Clear();
        motionCache.Clear();
        durations.Clear();
        generation++;
        MarkNotPlaying();
        Status = "Open Instant Edit to detect player animations.";
    }
    /// <summary>
    /// The character to follow: in GPose the GPose actor (the GPose target, else the posed copy of
    /// the player), which is what plays animations there; otherwise the local player.
    /// </summary>
    private Dalamud.Game.ClientState.Objects.Types.IGameObject? Subject() =>
        AnimationRuntime.Subject(objects, clientState.IsGPosing, targets.GPoseTarget);

    // Whether the character followed is a GPose actor, for the status line.
    private volatile bool followingGPose;
    private string Listening => followingGPose ? "Listening in GPose" : "Listening";

    private void Update(IFramework _)
    {
        var listeningToken = listening;
        if (!listeningEnabled || listeningToken is null || listeningToken.IsCancellationRequested) return;
        RuntimeChangeStamp? stamp;
        var subject = Subject();
        try { stamp = AnimationRuntime.CaptureChangeStamp(subject); }
        catch (Exception e) { log.Debug(e, "Could not capture the animation change stamp."); return; }
        try { fadeWatch.Update(subject, (float)framework.UpdateDelta.TotalSeconds); }
        catch (Exception e) { log.Debug(e, "Could not measure a loop fade."); }
        followingGPose = stamp?.ObjectIndex >= 200;
        var current = stamp?.ActorId ?? 0;
        if (current != actor)
        {
            observation?.Cancel();
            // The actor left keeps its clips (no longer heard playing); the one followed now gets its own back. Skeleton
            // choices, matches and errors are keyed by actor, parsed files by content: they stay. Pointers and the
            // character's loaded paths don't.
            if (actor != 0)
                histories.Set(actor, history.Select(c => c with { Playing = false }).ToImmutableArray());
            actor = current; generation++; history = histories.Of(current);
            runtimeCache.Clear(); resourceCache.Clear();
            resourceCollection = Guid.Empty; resourceMapKey = null; resourcePaths = null;
            Volatile.Write(ref resourcesChangedAt, Environment.TickCount64);
        }
        if (current == 0) { Status = "Log in to detect emotes, idles and movement."; return; }
        var changed = !lastStamp.HasValue || stamp is null || !lastStamp.Value.SameAs(stamp.Value);
        var key = stamp is { } loaded ? HashCode.Combine(loaded.TimelineFingerprint, loaded.PartialCount, loaded.SkeletonFingerprint) : 0;
        if (key != resourceKey)
        {
            resourceKey = key;
            resourceKeySince = Environment.TickCount64;
        }
        var now = DateTime.UtcNow;
        // Leave the last scheduled stamp untouched while work is in flight. If
        // the player changes during a capture, the next framework tick after
        // completion will immediately schedule a fresh capture instead of
        // accidentally treating the change as already observed.
        if (!pending.IsCompleted) return;
        if (!changed && now < nextFallback) return;
        lastStamp = stamp;
        nextFallback = now.AddMilliseconds(1500);
        observation?.Dispose();
        observation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, listeningToken.Token);
        // On a worker: started here, the observation would run inline on the framework thread up to its
        // first real wait, Penumbra's queries and the timeline reading included. From a worker only the
        // capture and the queries visit the framework thread.
        var expected = generation;
        var token = observation.Token;
        var keySince = resourceKeySince;
        pending = Task.Run(() => ObserveAsync(expected, key, keySince, token));
    }

    private async Task ObserveAsync(int expectedGeneration, int resourcesKey, long resourcesKeySince, CancellationToken token)
    {
        var observationStarted = Stopwatch.GetTimestamp();
        try
        {
            // Timed inside the visit: from a worker, the wait for the next frame isn't framework time.
            var frameworkMillis = 0.0;
            var observed = await framework.RunOnFrameworkThread(() =>
            {
                var frameworkStarted = Stopwatch.GetTimestamp();
                token.ThrowIfCancellationRequested();
                var runtime = AnimationRuntime.Capture(Subject(), runtimeCache);
                // Another character than the one this observation began with: the next update starts over.
                if (runtime != null && runtime.ActorId != actor) runtime = null;
                frameworkMillis = Stopwatch.GetElapsedTime(frameworkStarted).TotalMilliseconds;
                return runtime;
            });
            var capturedUtc = DateTime.UtcNow;
            if (frameworkMillis >= 2)
                log.Debug($"Animation observation framework capture took {frameworkMillis:F2} ms.");
            token.ThrowIfCancellationRequested();
            if (observed is not { } runtime) { await NotPlayingAsync(expectedGeneration, "Waiting for a supported player animation."); return; }
            var active = runtime.Timelines.Distinct().Select(id => catalog.Find(id) ?? heard.GetValueOrDefault(id))
                .OfType<AnimationCatalog.Timeline>().ToArray();
            if (active.Length == 0) { await NotPlayingAsync(expectedGeneration, "No supported emote, idle or movement is playing."); return; }
            var collection = await penumbra.GetCollectionTargetAsync(runtime.ObjectIndex) ?? throw new IOException("Your character's collection is unavailable.");
            token.ThrowIfCancellationRequested();
            var paths = await ResourcePathsAsync(runtime.ObjectIndex, collection.Id, resourcesKey, resourcesKeySince);
            token.ThrowIfCancellationRequested();
            var mapKey = AnimationResources.ResourceMapKey(paths);
            var aliases = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var pathMap in paths)
                aliases[pathMap.Key] = AnimationSkeletonIndex.NormalizeAliases(pathMap.Value);
            var resourceAliases = aliases.ToImmutable();
            if (resourceCollection != collection.Id || resourceMapKey != mapKey)
            {
                resourceCache.Clear();
                motionCache.Clear();
                durations.Clear();
                resourceCollection = collection.Id;
                resourceMapKey = mapKey;
            }
            var gamePaths = paths.Values.SelectMany(p => p).Distinct(StringComparer.Ordinal).ToArray();
            var timelineReferences = new Dictionary<ushort, TimelineReferences>();
            async Task<TimelineReferences> ReadTimeline(AnimationCatalog.Timeline timeline)
            {
                if (timelineReferences.TryGetValue(timeline.Id, out var found)) return found;
                var motionKey = $"{collection.Id:N}:{mapKey}:{timeline.Id}";
                // An expression's timeline is one small TMB a mod option may swap, so it is always read again.
                if (!timeline.IsExpression && motionCache.TryGetValue(motionKey, out found)) return timelineReferences[timeline.Id] = found;
                var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
                var packs = new List<string>();
                AnimationResource? root = null;
                var pendingPaths = new Queue<string>(); pendingPaths.Enqueue($"chara/action/{timeline.Key}.tmb");
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (pendingPaths.TryDequeue(out var path))
                {
                    if (!visited.Add(path)) continue;
                    if (visited.Count > 128) throw new InvalidDataException("Too many linked timelines are active to inspect.");
                    (AnimationResource Resource, byte[] Bytes) source;
                    try { source = await resources.ReadAsync(collection.Id, path, token, resourceCache); }
                    catch (FileNotFoundException) when (visited.Count == 1) { break; }
                    root ??= source.Resource;
                    foreach (var reference in AnimationDependencies.Read(path, source.Bytes).References)
                        if (reference.Kind == "animation") names.Add(reference.Path);
                        else if (reference.Kind == "facepack") { if (!packs.Contains(reference.Path)) packs.Add(reference.Path); }
                        else if (reference.Kind == "timeline") pendingPaths.Enqueue(reference.Path.EndsWith(".tmb", StringComparison.Ordinal) ? reference.Path : $"chara/action/{reference.Path}.tmb");
                }
                found = new TimelineReferences(names.ToImmutable(), [.. packs], root);
                if (timeline.IsExpression) return timelineReferences[timeline.Id] = found;
                if (motionCache.Count >= 128) motionCache.TryRemove(motionCache.Keys.First(), out _);
                motionCache[motionKey] = found;
                return timelineReferences[timeline.Id] = found;
            }
            async Task<ImmutableHashSet<string>> TimelineMotions(AnimationCatalog.Timeline timeline) => (await ReadTimeline(timeline)).Motions;
            foreach (var timeline in active)
                try { await ReadTimeline(timeline); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { timelineReferences[timeline.Id] = TimelineReferences.None; }
            var motionReferences = timelineReferences.ToDictionary(pair => pair.Key, pair => pair.Value.Motions);
            // Read once, off the framework thread: the table is 1.6 MB.
            var papTable = await Task.Run(() => catalog.PapTable, token);
            var inferredPaths = active.SelectMany(t => AnimationCatalog.CandidatePapPaths(t, gamePaths, papTable,
                timelineReferences.GetValueOrDefault(t.Id)?.FacePacks)).ToHashSet(StringComparer.Ordinal);
            var candidatePaths = gamePaths.Where(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
                .Concat(inferredPaths).Distinct(StringComparer.Ordinal).ToArray();
            var candidates = new List<AnimationPapCandidate>();
            var missingPaths = new List<string>();
            foreach (var path in candidatePaths)
            {
                try
                {
                token.ThrowIfCancellationRequested();
                (AnimationResource Resource, byte[] Bytes) source;
                try { source = await resources.ReadAsync(collection.Id, path, token, resourceCache); }
                catch (FileNotFoundException) when (inferredPaths.Contains(path)) { missingPaths.Add(path); continue; }
                if (!prints.TryGetValue(source.Resource.Hash, out var bindings))
                {
                    bindings = await framework.RunOnTick(() => { token.ThrowIfCancellationRequested(); return AnimationRuntime.InspectPap(source.Bytes); }, delayTicks: 1);
                    if (prints.Count >= 128) prints.Clear();
                    prints[source.Resource.Hash] = bindings;
                }
                if (!durations.TryGetValue(source.Resource.Hash, out var bindingDurations))
                {
                    bindingDurations = await framework.RunOnTick(() => { token.ThrowIfCancellationRequested(); return AnimationRuntime.InspectPapDurations(source.Bytes); }, delayTicks: 1);
                    if (durations.Count >= 128) durations.TryRemove(durations.Keys.First(), out _);
                    durations[source.Resource.Hash] = bindingDurations;
                }
                if (!parsedPaps.TryGetValue(source.Resource.Hash, out var parsed))
                {
                    parsed = new AnimationPap(source.Bytes);
                    if (parsedPaps.Count >= 128) parsedPaps.TryRemove(parsedPaps.Keys.First(), out _);
                    parsedPaps[source.Resource.Hash] = parsed;
                }
                candidates.Add(new AnimationPapCandidate(source.Resource, parsed, bindings, bindingDurations));
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { missingPaths.Add(path); }
            }
            gamePaths = gamePaths.Concat(candidates.Select(c => c.Resource.GamePath)).Distinct(StringComparer.Ordinal).ToArray();
            var captures = new List<AnimationCapture>();
            var matchedBindings = 0; var ambiguousBindings = 0;
            foreach (var binding in runtime.Bindings)
            {
                // Scope by the active timeline before testing uniqueness. An unrelated
                // PAP with identical motion data does not make the current idle ambiguous.
                var matches = AnimationMatching.Find(binding.Fingerprint, candidates, active, motionReferences);
                if (matches.Length == 0) continue;
                matchedBindings++;
                if (matches.Length != 1) { ambiguousBindings++; continue; }
                var match = matches[0];
                var timeline = match.Timeline;
                var pap = candidates.First(candidate => candidate.Resource == match.Resource).Pap;
                var sourceIdentity = AnimationSkeletonIndex.SourceIdentity(
                    AnimationSkeletonIndex.AliasesFor(paths, match.Resource.ResolvedPath),
                    pap.ModelType == 0 ? AnimationSkeletonIndex.ModelCode(pap.ModelId) : null);
                var skeletonPaths = paths.Where(p => string.Equals(p.Key, binding.SkeletonResource, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(p => p.Value).Where(p => p.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
                if (skeletonPaths.Length == 0 && AnimationDependencies.SafeGamePath(binding.SkeletonResource)) skeletonPaths = [binding.SkeletonResource];
                var clip = new AnimationClip(match.Resource.GamePath, match.Entry.Name, match.Entry.Binding,
                    binding.Partial, timeline.Id, skeletonPaths.FirstOrDefault() ?? "", binding.SkeletonFingerprint,
                    binding.Skeleton, new(SkeletonResolutionState.Searching, [], Reason: "Finding a compatible source skeleton"), binding.Fingerprint,
                    $"{collection.Id}:{match.Resource.Hash}:{match.Resource.ResolvedPath}:{sourceIdentity.MappingFingerprint}:{sourceIdentity.CanonicalModel}",
                    SourceIdentity: sourceIdentity,
                    Duration: candidates.First(candidate => candidate.Resource == match.Resource).Durations?.GetValueOrDefault(match.Entry.Binding) ?? 0,
                    IsLoop: timeline.Loop);
                if (clip.SkeletonPath.Length == 0)
                    clip = clip with { SkeletonPath = AnimationSkeletonIndex.RelevantPaths(clip, []).FirstOrDefault() ?? "" };
                var family = new HashSet<string>(StringComparer.Ordinal) { clip.GamePath };
                var skeletonIdentity = string.Join('/', clip.SkeletonPath.Split('/').Take(3)) + "/";
                family.UnionWith(gamePaths.Where(p => p.StartsWith(skeletonIdentity, StringComparison.Ordinal) &&
                    Path.GetExtension(p) is ".skp" or ".phyb" or ".eid"));
                // Family members only locate the startup. A rebake rewrites motion data
                // alone, so a member that cannot be placed never blocks an edit.
                var startupPaths = new List<(AnimationCatalog.Timeline? Timeline, string Path)>();
                foreach (var id in timeline.Family)
                {
                    if (catalog.Find(id) is not { } relative ||
                        AnimationCatalog.PapPath(relative, clip.GamePath, gamePaths, papTable) is not { } familyPap) continue;
                    family.Add(familyPap);
                    if (timeline.Startups.Contains(id)) startupPaths.Add((relative, familyPap));
                }
                // Some idle loops, including pose01_loop, have a valid sibling
                // startup but no Emote-sheet relationship. Discover it through the
                // captured game path, then still validate its effective PAP below.
                if (startupPaths.Count == 0 && AnimationCatalog.SiblingStartupPath(clip.GamePath, gamePaths, papTable) is { } sibling)
                {
                    family.Add(sibling);
                    startupPaths.Add((null, sibling));
                }
                var sources = new List<AnimationResource> { match.Resource };
                AnimationClip? startup = null;
                if (startupPaths.Count == 1)
                {
                    try
                    {
                    var item = startupPaths[0];
                    var startupSource = await resources.ReadAsync(collection.Id, item.Path, token, resourceCache);
                    var startupPap = GetPap(startupSource);
                    var startupIdentity = AnimationSkeletonIndex.SourceIdentity(
                        AnimationSkeletonIndex.AliasesFor(paths, startupSource.Resource.ResolvedPath),
                        startupPap.ModelType == 0 ? AnimationSkeletonIndex.ModelCode(startupPap.ModelId) : null);
                    var papEntries = startupPap.Entries;
                    var startupMotions = item.Timeline == null ? null : await TimelineMotions(item.Timeline);
                    var entries = startupMotions == null ? papEntries.ToArray() : papEntries.Where(e => startupMotions.Contains(e.Name)).ToArray();
                    if (entries.Length == 0 && papEntries.Length == 1) entries = papEntries.ToArray();
                    if (entries.Length == 1)
                    {
                        if (!prints.TryGetValue(startupSource.Resource.Hash, out var startupPrints))
                        {
                            startupPrints = await framework.RunOnTick(() => AnimationRuntime.InspectPap(startupSource.Bytes), delayTicks: 1);
                            if (prints.Count >= 128) prints.Clear();
                            prints[startupSource.Resource.Hash] = startupPrints;
                        }
                        if (!durations.TryGetValue(startupSource.Resource.Hash, out var startupDurations))
                        {
                            startupDurations = await framework.RunOnTick(() => AnimationRuntime.InspectPapDurations(startupSource.Bytes), delayTicks: 1);
                            if (durations.Count >= 128) durations.TryRemove(durations.Keys.First(), out _);
                            durations[startupSource.Resource.Hash] = startupDurations;
                        }
                        startup = new AnimationClip(item.Path, entries[0].Name, entries[0].Binding, clip.Partial,
                            // A sibling startup plays its own start row; the loop's id would make Play and Live play the loop.
                            item.Timeline?.Id ?? catalog.FindStartup(item.Path)?.Id ?? timeline.Id, clip.SkeletonPath, clip.SkeletonFingerprint, binding.Skeleton,
                            new(SkeletonResolutionState.Searching, []), startupPrints.GetValueOrDefault(entries[0].Binding, ""),
                            $"{collection.Id}:{startupSource.Resource.Hash}:{startupSource.Resource.ResolvedPath}:{startupIdentity.MappingFingerprint}:{startupIdentity.CanonicalModel}",
                            SourceIdentity: startupIdentity,
                            Duration: startupDurations.GetValueOrDefault(entries[0].Binding),
                            IsLoop: item.Timeline?.Loop ?? false);
                        sources.Add(startupSource.Resource);
                    }
                    }
                    // An unreadable startup is left out; the loop stays editable on its own.
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
                }
                var idString = $"{runtime.ActorId}:{timeline.Id}:{clip.GamePath}:{clip.BindingIndex}:{clip.Partial}";
                // The face packs the clip's timeline and its startup's load, which Edit face opens their face events from.
                var facePacks = new[] { timeline.Id, startup?.Timeline ?? timeline.Id }.Distinct()
                    .SelectMany(id => timelineReferences.GetValueOrDefault(id)?.FacePacks ?? []).Distinct(StringComparer.Ordinal).ToImmutableArray();
                captures.Add(new AnimationCapture(idString, runtime.ActorId, runtime.Address, collection.Id, collection.Name,
                    timeline.Name, clip, startup, family.ToImmutableArray(), sources.Distinct().ToImmutableArray(),
                    capturedUtc, true, LoadedResourcePaths: gamePaths.ToImmutableArray(), ResourceAliases: resourceAliases,
                    ExpressionTimeline: timeline.IsExpression ? timelineReferences.GetValueOrDefault(timeline.Id)?.Root : null,
                    ActorIndex: runtime.ObjectIndex, FacePacks: facePacks));
            }
            // Publish identified clips before any native source-skeleton search.
            await PublishAsync(captures, expectedGeneration, token);
            // The match outlives this observation, whose token is disposed (and so unlinked) at the next one: it stops
            // at Dispose through the lifetime, and at Stop or a new character at its generation check.
            if (matching.IsCompleted) matching = MatchAsync(captures.ToArray(), expectedGeneration, lifetime.Token);
            token.ThrowIfCancellationRequested();
            await framework.RunOnFrameworkThread(() =>
            {
                if (expectedGeneration != generation) return;
                Status = captures.Count > 0 ? $"{Listening} · {captures.Count} playing · {history.Length} recent" :
                    $"No editable animation matched. Active: {string.Join(", ", active.Select(t => $"{t.Id} ({t.Key})"))}. " +
                    $"Playing bindings: {runtime.Bindings.Length}; PAPs checked: {candidates.Count}; " +
                    $"timeline matches: {matchedBindings}; ambiguous: {ambiguousBindings}." +
                    (missingPaths.Count == 0 ? "" : $" Missing PAPs: {string.Join(", ", missingPaths)}.");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (token.IsCancellationRequested || expectedGeneration != generation) return;
            await NotPlayingAsync(expectedGeneration, e.InnerException?.Message ?? e.Message);
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(observationStarted).TotalMilliseconds;
            if (elapsed >= 2)
                log.Debug($"Animation observation pipeline took {elapsed:F2} ms.");
        }
    }
    private async Task MatchAsync(AnimationCapture[] captures, int expectedGeneration, CancellationToken token)
    {
        var expectedRevision = skeletons.Revision;
        try
        {
            foreach (var capture in captures)
            {
                if (expectedGeneration != generation || expectedRevision != skeletons.Revision) return;
                var resolved = await ResolveClip(capture, capture.Clip, token);
                var startup = capture.Startup == null ? null : await ResolveClip(capture, capture.Startup, token);
                await framework.RunOnFrameworkThread(() =>
                {
                    if (expectedGeneration != generation || expectedRevision != skeletons.Revision) return;
                    // A skeleton chosen under Source while this match ran wins over what it found before: the
                    // choice is in the kept matches, which this match's own result went into too, and is put back
                    // on that result when it was written after the choice.
                    history = history.Select(c => c.Id == capture.Id && ChoiceKey(c.ActorId, c.Clip) == ChoiceKey(capture.ActorId, capture.Clip)
                        ? c with { Clip = choices.Latest(capture.ActorId, resolved), Startup = startup == null ? null : choices.Latest(capture.ActorId, startup) }
                        : c).ToImmutableArray();
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (token.IsCancellationRequested || expectedGeneration != generation || expectedRevision != skeletons.Revision) return;
            log.Warning(e, "Animation skeleton matching failed.");
            await framework.RunOnFrameworkThread(() =>
            {
                if (expectedGeneration != generation || expectedRevision != skeletons.Revision) return;
                foreach (var capture in captures)
                {
                    var result = new SkeletonResolution(SkeletonResolutionState.Incompatible, [], Reason: e.GetBaseException().Message);
                    resolutions[ChoiceKey(capture.ActorId, capture.Clip)] = (DateTime.UtcNow, result);
                }
                history = history.Select(c => resolutions.TryGetValue(ChoiceKey(c.ActorId, c.Clip), out var result)
                    ? c with { Clip = c.Clip with { Resolution = result.Result } } : c).ToImmutableArray();
            });
        }
    }
    private Task PublishAsync(IEnumerable<AnimationCapture> captures, int expectedGeneration, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested();
        if (expectedGeneration != generation) return;
        // A saved file's capture takes the choice its save carries into the kept matches first.
        if (choices.Carrying) choices.Hear(captures);
        AnimationClip Cached(ulong owner, AnimationClip clip) => clip with
        {
            Resolution = choices.Kept(owner, clip) ?? clip.Resolution,
            LastOperationError = operationErrors.GetValueOrDefault(ChoiceKey(owner, clip)),
        };
        var current = captures.DistinctBy(c => c.Id)
            .Select(c => c with { Clip = Cached(c.ActorId, c.Clip), Startup = c.Startup == null ? null : Cached(c.ActorId, c.Startup) }).ToArray();
        history = MergeHistory(current, history);
        Status = $"{Listening} · {current.Length} playing · {history.Length} recent";
    });
    internal static ImmutableArray<AnimationCapture> MergeHistory(IEnumerable<AnimationCapture> captures, ImmutableArray<AnimationCapture> previous)
    {
        var current = captures.DistinctBy(c => c.Id).ToArray();
        var ids = current.Select(c => c.Id).ToHashSet();
        return current.Concat(previous.Where(c => !ids.Contains(c.Id)).Select(c => c with { Playing = false })).Take(50).ToImmutableArray();
    }
    // A clip's choices, matches and errors are its actor's (AnimationCapture.ActorId): a match reads that character's loaded files.
    private string ChoiceKey(ulong actorId, AnimationClip clip) => $"{actorId}:{clip.SourceContext}:{clip.GamePath}:{clip.BindingIndex}:{clip.BindingFingerprint}:{clip.SkeletonFingerprint}:{clip.SourceIdentity?.MappingFingerprint}:{clip.SourceIdentity?.CanonicalModel}:{skeletons.Revision}";
    // Keyed on the actor whose clips hold the clip (Owner), for XIV Bridge's probes, which hold the clip alone.
    private string ChoiceKey(AnimationClip clip) => ChoiceKey(Owner(clip), clip);

    // The actor whose recent clips hold clip, among the followed one's and the others' (OwnerOf). Framework thread.
    private ulong Owner(AnimationClip clip) => OwnerOf(clip, actor, history, OtherClips());

    // The other actors' recent clips, read only when the followed one's don't hold the clip. Map gives each list back unchanged.
    private IEnumerable<AnimationCapture> OtherClips()
    {
        var lists = new List<ImmutableArray<AnimationCapture>>();
        histories.Map(list => { lists.Add(list); return list; });
        foreach (var list in lists)
            foreach (var capture in list)
                yield return capture;
    }

    /// <summary>
    /// The actor whose recent clips hold <paramref name="clip"/> under its own key: <paramref name="followed"/> when its
    /// <paramref name="history"/> does, else the one other actor among <paramref name="others"/> that does. The followed one when none
    /// or several do: the clip alone doesn't tell two characters apart that play one file from one collection on one skeleton, nor
    /// names its actor once the listener heard its file again under another key.
    /// </summary>
    internal static ulong OwnerOf(AnimationClip clip, ulong followed, ImmutableArray<AnimationCapture> history, IEnumerable<AnimationCapture> others)
    {
        if (history.Any(capture => Holds(capture, clip)))
            return followed;
        var owners = others.Where(capture => capture.ActorId != followed && Holds(capture, clip)).Select(capture => capture.ActorId).Distinct().Take(2).ToArray();
        return owners.Length == 1 ? owners[0] : followed;
    }

    // Whether capture's clip or startup is clip under its own key, but the actor and skeleton revision.
    private static bool Holds(AnimationCapture capture, AnimationClip clip)
    {
        bool Same(AnimationClip held) => held.SourceContext == clip.SourceContext && held.GamePath == clip.GamePath &&
            held.BindingIndex == clip.BindingIndex && held.BindingFingerprint == clip.BindingFingerprint && held.SkeletonFingerprint == clip.SkeletonFingerprint &&
            held.SourceIdentity?.MappingFingerprint == clip.SourceIdentity?.MappingFingerprint &&
            held.SourceIdentity?.CanonicalModel == clip.SourceIdentity?.CanonicalModel;
        return Same(capture.Clip) || capture.Startup is { } startup && Same(startup);
    }

    /// <summary>
    /// <paramref name="history"/>, the followed actor's clips, and every other actor's in <paramref name="histories"/>, through
    /// <paramref name="patch"/> (a choice or a carry, <see cref="SkeletonChoices"/>), which changes only its own actor's clips: a
    /// partner's workspace chooses on the partner's list. The followed list first, as a carry is given once. Framework thread.
    /// </summary>
    internal static ImmutableArray<AnimationCapture> PatchLists(ImmutableArray<AnimationCapture> history, CaptureHistories histories,
        Func<ImmutableArray<AnimationCapture>, ImmutableArray<AnimationCapture>> patch)
    {
        var patched = patch(history);
        histories.Map(patch);
        return patched;
    }

    private async Task<AnimationClip> ResolveClip(AnimationCapture capture, AnimationClip clip, CancellationToken token)
    {
        var key = ChoiceKey(capture.ActorId, clip);
        if (resolutions.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(30)) return clip with { Resolution = cached.Result };
        SkeletonResolution result;
        try
        {
            var source = await resources.ReadAsync(capture.CollectionId, clip.GamePath, token, resourceCache);
            var pathMap = capture.ResourceAliases.ToDictionary(pair => pair.Key,
                pair => pair.Value.ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
            result = await skeletons.ResolveAsync(capture.CollectionId, clip, source.Bytes, capture.LoadedResourcePaths,
                pathMap, choices.ChoiceFor(key), token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            log.Warning(e, $"Skeleton matching failed for {clip.GamePath}, binding {clip.BindingIndex}.");
            result = new(SkeletonResolutionState.Incompatible, [], Reason: e.GetBaseException().Message);
        }
        return clip with { Resolution = choices.Resolved(key, result) };
    }
    private AnimationPap GetPap((AnimationResource Resource, byte[] Bytes) source)
    {
        if (parsedPaps.TryGetValue(source.Resource.Hash, out var pap)) return pap;
        pap = new AnimationPap(source.Bytes);
        if (parsedPaps.Count >= 128) parsedPaps.TryRemove(parsedPaps.Keys.First(), out _);
        parsedPaps[source.Resource.Hash] = pap;
        return pap;
    }

    /// <summary>Matches every animation to a source skeleton again, for example after the skeleton library was rebuilt.</summary>
    public void RefreshSkeletonMatches()
    {
        choices.Clear(); operationErrors.Clear();
        lastStamp = null; nextFallback = DateTime.MinValue; resourceCache.Clear(); motionCache.Clear(); parsedPaps.Clear(); durations.Clear();
        // Recent animations are not observed again; send them back through matching.
        history = history.Select(c => c with
        {
            Clip = c.Clip with { Resolution = new(SkeletonResolutionState.Searching, [], Reason: "Finding a compatible source skeleton") },
            Startup = c.Startup == null ? null : c.Startup with { Resolution = new(SkeletonResolutionState.Searching, []) },
        }).ToImmutableArray();
        // A match still running from before the rebuild stops at its revision check.
        if (!history.IsEmpty)
            matching = MatchAsync(history.ToArray(), generation, lifetime.Token);
    }
    // An in-place edit changes a file's hash but does not itself change what
    // the game has resident in memory (Penumbra does not hot-reload PAPs). The
    // edited clip then stops matching any live binding and is never revisited
    // by the passive scan above, so its captured Sources would stay stale
    // forever and every retry would fail CheckAsync against its own last edit.
    public void UpdateSources(string captureId, ImmutableArray<AnimationResource> updatedResources)
    {
        history = ApplyUpdatedSources(history, captureId, updatedResources);
        // A job outlives a target switch: the actor it saved for may be one the listener follows no longer.
        histories.Map(list => ApplyUpdatedSources(list, captureId, updatedResources));
        // Timelines are kept with the file they were read from, which a save in place just replaced.
        motionCache.Clear();
    }
    internal static ImmutableArray<AnimationCapture> ApplyUpdatedSources(ImmutableArray<AnimationCapture> history,
        string captureId, ImmutableArray<AnimationResource> updatedResources)
    {
        // Other clips read from the same file (the walk and the run both live in move_a) get its new version too.
        var before = history.FirstOrDefault(c => c.Id == captureId) is { } edited
            ? edited.Sources.Select(s => (edited.CollectionId, s)).ToHashSet()
            : [];
        AnimationResource Updated(AnimationResource source) => updatedResources.FirstOrDefault(u => u.GamePath == source.GamePath) ?? source;
        return history.Select(c => c.Id != captureId
            ? c.Sources.Any(s => before.Contains((c.CollectionId, s)))
                ? c with { Sources = c.Sources.Select(s => before.Contains((c.CollectionId, s)) ? Updated(s) : s).ToImmutableArray() }
                : c
            : c with
            {
                Sources = c.Sources.Select(Updated).ToImmutableArray(),
                ExpressionTimeline = c.ExpressionTimeline is { } timeline
                    ? updatedResources.FirstOrDefault(u => u.GamePath == timeline.GamePath) ?? timeline
                    : null,
            }).ToImmutableArray();
    }
    /// <summary>Hears <paramref name="timeline"/> from now on, when it is one of the game's other timelines (the loader's Other rows).</summary>
    public void Hear(ushort timeline, string? name = null)
    {
        if (catalog.Find(timeline) != null || catalog.FindAny(timeline) is not { } entry)
            return;
        // Only the loader has read the action names. A reload keeps the name it supplied.
        if (name != null)
            heard[timeline] = entry with { Name = name };
        else
            heard.TryAdd(timeline, entry);
    }
    /// <summary>
    /// The last edit of <paramref name="clip"/> failed with <paramref name="error"/>, or null when one starts. The edit names the clip
    /// alone: every actor whose recent clips hold it gets it, and the followed one, as every list did while keys named the followed actor.
    /// </summary>
    public void ReportOperationError(AnimationClip clip, string? error)
    {
        var keys = history.Concat(OtherClips()).Where(capture => Holds(capture, clip)).Select(capture => capture.ActorId).Append(actor)
            .Select(owner => ChoiceKey(owner, clip)).ToHashSet(StringComparer.Ordinal);
        foreach (var key in keys)
            if (error == null) operationErrors.TryRemove(key, out _); else operationErrors[key] = error;
        ImmutableArray<AnimationCapture> Marked(ImmutableArray<AnimationCapture> list) =>
            list.Select(c => keys.Contains(ChoiceKey(c.ActorId, c.Clip)) ? c with { Clip = c.Clip with { LastOperationError = error } } : c).ToImmutableArray();
        history = Marked(history);
        histories.Map(Marked);
    }
    /// <summary>The latest skeleton match for this clip from this file, or null when none is kept; on the actor whose clips hold it (<see cref="OwnerOf"/>).</summary>
    public SkeletonResolution? LatestResolution(AnimationClip clip) => LatestResolution(Owner(clip), clip);
    /// <summary>The latest skeleton match for <paramref name="clip"/>, heard on <paramref name="actorId"/>, from this file, or null when none is kept.</summary>
    public SkeletonResolution? LatestResolution(ulong actorId, AnimationClip clip) => choices.Kept(actorId, clip);
    /// <summary>Makes <paramref name="candidate"/> the skeleton chosen for <paramref name="clip"/>, on the actor whose clips hold it (<see cref="OwnerOf"/>).</summary>
    public AnimationClip ChooseSkeleton(AnimationClip clip, SkeletonCandidate candidate) => ChooseSkeleton(Owner(clip), clip, candidate);
    /// <summary>
    /// Makes <paramref name="candidate"/> the skeleton chosen for <paramref name="clip"/>, heard on <paramref name="actorId"/>, in that
    /// actor's recent clips. Framework thread.
    /// </summary>
    public AnimationClip ChooseSkeleton(ulong actorId, AnimationClip clip, SkeletonCandidate candidate)
    {
        if (clip.Resolution == null || !clip.Resolution.Candidates.Contains(candidate)) throw new InvalidOperationException("The available skeletons changed. Refresh the capture.");
        if (clip.Resolution.State == SkeletonResolutionState.Incompatible)
            throw new InvalidOperationException("Choose a compatible source skeleton before retargeting.");
        operationErrors.TryRemove(ChoiceKey(actorId, clip), out _);
        var (patch, chosen) = choices.Choose(actorId, clip, candidate);
        history = PatchLists(history, histories, patch);
        return chosen;
    }
    /// <summary>
    /// A save of <paramref name="clip"/>, <paramref name="capture"/>'s loop or startup, wrote the file whose hash is
    /// <paramref name="savedHash"/>: the skeleton chosen on the clip holds on that file once the listener hears it
    /// (<see cref="SkeletonChoices.Register"/>). Framework thread.
    /// </summary>
    public void CarryChoice(AnimationCapture capture, AnimationClip clip, string savedHash) =>
        history = PatchLists(history, histories, choices.Register(capture.ActorId, capture.Id, capture.CollectionId, clip, savedHash));
    /// <summary>The skeleton chosen under the key of <paramref name="clip"/> on <paramref name="actorId"/>, by selection id; null when none is. Framework thread.</summary>
    public string? ChoiceFor(ulong actorId, AnimationClip clip) => choices.ChoiceFor(ChoiceKey(actorId, clip));
    private void MarkNotPlaying() => history = history.Select(c => c with { Playing = false }).ToImmutableArray();
    // An observation that found nothing to publish, on the framework thread, where a choice's or a carry's patch of the list is made, or
    // it could drop one made meanwhile; not when the listener has moved on to another character since it began. An edit's launch hands
    // its ReportOperationError there too, from whatever thread launched it.
    private Task NotPlayingAsync(int expectedGeneration, string status) => framework.RunOnFrameworkThread(() =>
    {
        if (expectedGeneration != generation) return;
        MarkNotPlaying();
        Status = status;
    });
    public void Dispose()
    {
        Stop();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
