using System.Collections.Concurrent;
using System.Collections.Immutable;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations;

/// <summary>
/// The skeletons chosen under Source and the matches kept, by the listener's choice key (<see cref="AnimationObserver"/>) of a clip on
/// an actor, which holds the skeleton revision and so comes as a delegate; and the choices a save carries to the file it wrote:
/// a skeleton chosen on a saved clip holds once the game plays that file (vault ruling 2026-11-25). The listener hears that file as
/// the same capture under another key. Framework thread, except <see cref="ChoiceFor"/> and <see cref="Resolved"/>, which a match
/// calls on its worker. A choice keeps to the actor its clip was heard on, whichever one the listener follows when it is made.
/// </summary>
internal sealed class SkeletonChoices
{
    // A save's carry: the choice made under From goes to capture Capture's clip or startup at GamePath and Binding once its sources
    // hold the saved file's Hash in Collection.
    private sealed record Carry(string From, string Capture, Guid Collection, string GamePath, int Binding, string Hash);

    // Few clips are saved between two library rebuilds: past this the oldest carry goes.
    private const int MaxCarries = 16;
    private readonly ConcurrentDictionary<string, (DateTime At, SkeletonResolution Result)> resolutions;
    private readonly ConcurrentDictionary<string, string> manualChoices;
    // The choice key of a clip on the actor it was heard on (AnimationCapture.ActorId).
    private readonly Func<ulong, AnimationClip, string> keyOf;
    private readonly List<Carry> carries = [];
    // The order each choice was made in; a carried choice keeps its own, so an older one never overwrites a newer.
    private readonly Dictionary<string, long> madeAt = [];
    private long made;

    public SkeletonChoices(ConcurrentDictionary<string, (DateTime At, SkeletonResolution Result)> resolutions,
        ConcurrentDictionary<string, string> manualChoices, Func<ulong, AnimationClip, string> keyOf)
    {
        this.resolutions = resolutions;
        this.manualChoices = manualChoices;
        this.keyOf = keyOf;
    }

    /// <summary>A save's carry waits for its file: without one, hearing a capture costs nothing.</summary>
    public bool Carrying => carries.Count > 0;

    /// <summary>The skeleton chosen under <paramref name="key"/>, which the match prefers. Any thread.</summary>
    public string? ChoiceFor(string key) => manualChoices.GetValueOrDefault(key);

    /// <summary>The match kept for the key of <paramref name="clip"/> on <paramref name="actor"/>; null when none is.</summary>
    public SkeletonResolution? Kept(ulong actor, AnimationClip clip) => resolutions.TryGetValue(keyOf(actor, clip), out var cached) ? cached.Result : null;

    /// <summary>
    /// <paramref name="result"/>, a match found for <paramref name="key"/>, with the skeleton chosen there when its candidates hold it,
    /// kept as that key's match. Any thread.
    /// </summary>
    public SkeletonResolution Resolved(string key, SkeletonResolution result)
    {
        if (resolutions.Count >= 128) resolutions.Clear();
        if (manualChoices.TryGetValue(key, out var latestChoice) && WithChoice(result, latestChoice) is { } chosen)
            result = chosen;
        resolutions[key] = (DateTime.UtcNow, result);
        return result;
    }

    /// <summary>
    /// <paramref name="clip"/> on <paramref name="actor"/>, just matched off the framework thread, with the match kept for its key, which a
    /// choice made while the match ran went into. A choice that landed after the match read the choices, but before it wrote its result,
    /// is put back on that result here. Framework thread.
    /// </summary>
    public AnimationClip Latest(ulong actor, AnimationClip clip)
    {
        var key = keyOf(actor, clip);
        if (!resolutions.TryGetValue(key, out var latest))
            return clip;
        var result = latest.Result;
        if (manualChoices.TryGetValue(key, out var choice) && (result.Selected is not { } selected || AnimationSkeletonIndex.SelectionId(selected) != choice) &&
            WithChoice(result, choice) is { } chosen)
        {
            result = chosen;
            resolutions[key] = (latest.At, result);
        }
        return clip with { Resolution = result };
    }

    /// <summary>
    /// Makes <paramref name="candidate"/> the skeleton chosen for the key of <paramref name="clip"/> on <paramref name="actor"/>, and the
    /// change that puts it in the listener's lists (<see cref="AnimationObserver.PatchLists"/>), on the files saves of that clip wrote too,
    /// among their captures heard already. Framework thread.
    /// </summary>
    public (Func<ImmutableArray<AnimationCapture>, ImmutableArray<AnimationCapture>> Patch, AnimationClip Clip) Choose(ulong actor, AnimationClip clip,
        SkeletonCandidate candidate)
    {
        var key = keyOf(actor, clip);
        manualChoices[key] = AnimationSkeletonIndex.SelectionId(candidate);
        madeAt[key] = ++made;
        var resolution = clip.Resolution! with { State = SkeletonResolutionState.Matched, Selected = candidate, Reason = null };
        resolutions[key] = (DateTime.UtcNow, resolution);
        ImmutableArray<AnimationCapture> Patch(ImmutableArray<AnimationCapture> history)
        {
            history = Patched(history, key, resolution, true);
            foreach (var carry in carries)
                if (carry.From == key)
                    history = Deliver(history, carry);
            return history;
        }
        return (Patch, clip with { Resolution = resolution, LastOperationError = null });
    }

    /// <summary>
    /// A save of <paramref name="clip"/>, capture <paramref name="captureId"/>'s loop or startup on <paramref name="actor"/> in
    /// <paramref name="collection"/>, wrote the file whose hash is <paramref name="savedHash"/>: the skeleton chosen under the clip's key,
    /// then or later, goes to that file's captures, those in the listener's lists at once through the change returned
    /// (<see cref="AnimationObserver.PatchLists"/>), others as they are heard (<see cref="Hear"/>). It replaces the carry an earlier save
    /// of the clip made. Framework thread.
    /// </summary>
    public Func<ImmutableArray<AnimationCapture>, ImmutableArray<AnimationCapture>> Register(ulong actor, string captureId, Guid collection,
        AnimationClip clip, string savedHash)
    {
        var carry = new Carry(keyOf(actor, clip), captureId, collection, clip.GamePath, clip.BindingIndex, savedHash);
        carries.RemoveAll(kept => kept.From == carry.From);
        if (carries.Count >= MaxCarries)
            carries.RemoveAt(0);
        carries.Add(carry);
        return history => Deliver(history, carry);
    }

    /// <summary>
    /// The listener heard <paramref name="captures"/>, not matched yet: those of a saved file get the choice its save carries, into the
    /// matches kept, which their publish then takes. Call only while <see cref="Carrying"/>; a carry whose clip has no choice yet
    /// costs a lookup. Framework thread.
    /// </summary>
    public void Hear(IEnumerable<AnimationCapture> captures)
    {
        foreach (var carry in carries)
        {
            if (!manualChoices.ContainsKey(carry.From))
                continue;
            foreach (var capture in captures)
                foreach (var clip in Targets(carry, capture))
                    Give(carry.From, keyOf(capture.ActorId, clip), clip.Resolution);
        }
    }

    /// <summary>Forgets the choices, the matches kept and the carries: the skeleton library was rebuilt. Framework thread.</summary>
    public void Clear()
    {
        resolutions.Clear();
        manualChoices.Clear();
        madeAt.Clear();
        carries.Clear();
    }

    /// <summary>
    /// Whether the Timeline window's reload carries its clip's choice to the file it read (<see cref="Register"/>): a save's own
    /// reload of the clip shown (<paramref name="keepView"/>, <paramref name="sameClip"/>), not Edit again (<paramref name="again"/>) or
    /// an undo's (<paramref name="afterUndo"/>), not an expression opened on its own (<paramref name="standalone"/>) and not a file matched
    /// for its own binding or race (<paramref name="fileMatched"/>) unless the clip is still read as the race it was read as before the
    /// save (<paramref name="readAsHolds"/>, <see cref="OnReload"/>) and the choice under its key (<paramref name="choice"/>) is the
    /// skeleton the window kept (<paramref name="shown"/>): one made under another race must not reach the saved file. Nor a file not
    /// matched whose header race (<paramref name="fileModel"/>) isn't the captured header's (<paramref name="captured"/>): its rematch
    /// failed, the clip holds its capture's match and the choice may be the old race's, read as another race or not. Reading what
    /// <paramref name="lastSave"/> wrote at <paramref name="gamePath"/> (hash <paramref name="hash"/>) while that save stands.
    /// </summary>
    internal static bool CarriesOnReload(bool keepView, bool sameClip, bool again, bool afterUndo, bool standalone, bool fileMatched,
        string? captured, string? fileModel, bool readAsHolds, string? choice, SkeletonResolution? shown, AnimationEditJournal? lastSave,
        string gamePath, string hash) =>
        keepView && sameClip && !again && !afterUndo && !standalone &&
        (fileMatched
            ? readAsHolds && choice != null && shown?.Selected is { } kept && AnimationSkeletonIndex.SelectionId(kept) == choice
            : captured == null || fileModel == null || captured == fileModel) &&
        lastSave is { State: "Completed" } && lastSave.Files.Any(file => file.GamePath == gamePath && file.AfterHash == hash);

    /// <summary>
    /// The other half of <paramref name="loaded"/>'s loop and startup, and the hash <paramref name="lastSave"/> wrote for it, when that
    /// save wrote its file too: a save to a new mod takes the loop's startup, or the startup's loop, along unchanged
    /// (<see cref="AnimationBakeRules.CompanionClip"/>), and the skeleton chosen on that half holds on that file once the game plays it.
    /// Only on a save's own reload of the file it wrote (as <see cref="CarriesOnReload"/> reads them), and only onto that half as it was
    /// captured: one the save rebuilt or that changed since keeps its own match, as a rebuilt clip does. Null otherwise, for a clip
    /// without its other half and for halves in one file.
    /// </summary>
    internal static (AnimationClip Clip, string Hash)? OtherHalfOnReload(bool keepView, bool sameClip, bool again, bool afterUndo,
        AnimationTimelineSource loaded, AnimationEditJournal? lastSave) =>
        keepView && sameClip && !again && !afterUndo && !loaded.Standalone &&
        (loaded.Startup ? loaded.Capture.Clip : loaded.Capture.Startup) is { } other && other.GamePath != loaded.Resource.GamePath &&
        lastSave is { State: "Completed" } && lastSave.Files.Any(file => file.GamePath == loaded.Resource.GamePath && file.AfterHash == loaded.Resource.Hash) &&
        lastSave.Files.FirstOrDefault(file => file.GamePath == other.GamePath && file.AddedFor == null && !file.Twin &&
            loaded.Capture.Sources.Any(source => source.GamePath == other.GamePath && source.Hash == file.AfterHash)) is { } written
            ? (other, written.AfterHash)
            : null;

    /// <summary>
    /// The Timeline window's reload of the clip it shows (<paramref name="keepView"/>, <paramref name="sameClip"/>) as
    /// <paramref name="before"/>, read again as <paramref name="loaded"/>: the match it shows, with the skeleton <paramref name="before"/>
    /// had when the clip was read as another race than its capture's and is read as that race again (<see cref="ReadAsHolds"/>), and
    /// whether that race holds. <paramref name="before"/> must have been matched for its file: one whose match failed still holds its
    /// capture's, from the old race. Framework thread.
    /// </summary>
    internal static (SkeletonResolution? Shown, bool ReadAsHolds) OnReload(bool keepView, bool sameClip, AnimationTimelineSource? before,
        AnimationTimelineSource loaded)
    {
        var holds = keepView && sameClip && before is { FileMatched: true } &&
            ReadAsHolds(loaded.Clip.SourceIdentity?.PapModel, before.FileModel, loaded.FileModel);
        return (holds && loaded.FileMatched && !loaded.Standalone ? KeptSelection(loaded.Clip.Resolution, before!.Clip.Resolution) : loaded.Clip.Resolution,
            holds);
    }

    /// <summary>
    /// Whether a reload of a clip the window read as <paramref name="before"/>, another race than its capture's header names
    /// (<paramref name="captured"/>), reads it as that race again (<paramref name="now"/>, the header a save wrote or a read-as again): the
    /// skeleton selected under that race holds (vault ruling 2026-11-27). Not a clip read as its captured race, nor one whose capture
    /// names none, which its file's match keeps on its own (<see cref="AnimationSkeletonIndex.KeepsSelection"/>), nor a race changed
    /// since, as by a save that rebuilt it for another (in game 2026-11-17).
    /// </summary>
    internal static bool ReadAsHolds(string? captured, string? before, string? now) =>
        captured != null && before != null && before != captured && before == now;

    /// <summary>
    /// <paramref name="reloaded"/>, a clip's match for the file read again, with the skeleton <paramref name="had"/> selected when its
    /// candidates hold it; as it is otherwise.
    /// </summary>
    internal static SkeletonResolution? KeptSelection(SkeletonResolution? reloaded, SkeletonResolution? had) =>
        had?.Selected is { } selected && WithChoice(reloaded, AnimationSkeletonIndex.SelectionId(selected)) is { } kept ? kept : reloaded;

    /// <summary><paramref name="resolution"/> with the candidate whose selection id is <paramref name="choice"/> selected; null when it has none.</summary>
    internal static SkeletonResolution? WithChoice(SkeletonResolution? resolution, string choice) =>
        resolution != null && resolution.Candidates.FirstOrDefault(c => AnimationSkeletonIndex.SelectionId(c) == choice) is { } selected
            ? resolution with { State = SkeletonResolutionState.Matched, Selected = selected, Reason = null }
            : null;

    // Every capture of carry's file in history: their clip's or startup's key gets the choice made under carry.From.
    private ImmutableArray<AnimationCapture> Deliver(ImmutableArray<AnimationCapture> history, Carry carry)
    {
        foreach (var capture in history)
            foreach (var clip in Targets(carry, capture))
            {
                var key = keyOf(capture.ActorId, clip);
                if (Give(carry.From, key, clip.Resolution) is { } resolution)
                    history = Patched(history, key, resolution, false);
            }
        return history;
    }

    // The clip and startup of capture that carry's choice goes to: the saved clip's, heard from the saved file, under another key
    // than the one chosen under (a save in place moves the captured clip's sources onto the saved file, but not its key).
    private IEnumerable<AnimationClip> Targets(Carry carry, AnimationCapture capture)
    {
        if (capture.Id != carry.Capture || capture.CollectionId != carry.Collection ||
            !capture.Sources.Any(source => source.GamePath == carry.GamePath && source.Hash == carry.Hash))
            yield break;
        foreach (var clip in capture.Startup is { } startup ? [capture.Clip, startup] : new[] { capture.Clip })
            if (clip.GamePath == carry.GamePath && clip.BindingIndex == carry.Binding && keyOf(capture.ActorId, clip) != carry.From)
                yield return clip;
    }

    // Gives `to` the choice made under `from`, unless `to` has one made since (or that one). A key not matched yet takes it for its
    // match; a matched one selects that skeleton, returned, when its candidates hold it, and otherwise keeps its own match.
    private SkeletonResolution? Give(string from, string to, SkeletonResolution? known)
    {
        if (!manualChoices.TryGetValue(from, out var choice) || !madeAt.TryGetValue(from, out var at) ||
            madeAt.TryGetValue(to, out var own) && own >= at)
            return null;
        var kept = resolutions.TryGetValue(to, out var found) ? found.Result : known;
        if (kept is null or { State: SkeletonResolutionState.Searching })
        {
            manualChoices[to] = choice;
            madeAt[to] = at;
            return null;
        }
        if (WithChoice(kept, choice) is not { } chosen)
            return null;
        manualChoices[to] = choice;
        madeAt[to] = at;
        resolutions[to] = (DateTime.UtcNow, chosen);
        return chosen;
    }

    // history with the clips and startups under key matched to resolution; a choice made there clears its clip's last error.
    private ImmutableArray<AnimationCapture> Patched(ImmutableArray<AnimationCapture> history, string key, SkeletonResolution resolution, bool chosen) =>
        history.Select(c => c with
        {
            Clip = keyOf(c.ActorId, c.Clip) == key ? c.Clip with { Resolution = resolution, LastOperationError = chosen ? null : c.Clip.LastOperationError } : c.Clip,
            Startup = c.Startup != null && keyOf(c.ActorId, c.Startup) == key ? c.Startup with { Resolution = resolution } : c.Startup,
        }).ToImmutableArray();
}
