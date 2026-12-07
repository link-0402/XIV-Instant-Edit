using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>Where a penetration layer's stroke hits stand.</summary>
internal enum StrokeHitState : byte
{
    /// <summary>The partner's track isn't there (its clip isn't open, out of GPose, still read): the hits stay where they are.</summary>
    Waiting,
    /// <summary>The strokes are being found on a worker.</summary>
    Finding,
    /// <summary>The hits stand on the strokes found; <see cref="StrokeHitBuilds.Count"/> says how many.</summary>
    Placed,
    /// <summary>The strokes couldn't be read: a track of the other role, or a bone the clip lacks.</summary>
    Failed,
}

/// <summary>
/// Finds the strokes of one workspace's penetration layers that have a sound, on a worker, and places their hits
/// (<see cref="StrokeHits.Place"/>) in the document in place, as no undo step (<see cref="TimelineEditor.Refresh"/>). The strokes are
/// read from the clip as it plays with the layers up to the penetration layer applied (the giving side's own included) and its
/// partner track; they are found again only when those change. While a layer's partner track isn't there its hits stay as they are.
/// Every call comes from the framework thread; no ImGui.
/// </summary>
internal sealed class StrokeHitBuilds : IDisposable
{
    /// <summary>
    /// What a layer's strokes are read from: the clip as it plays and the partner tracks by reference (the set is replaced whenever a
    /// track is), the layers up to the penetration layer by reference and the layer itself by value without its sound, which the
    /// strokes don't depend on.
    /// </summary>
    private sealed record Inputs(MotionClip Played, ImmutableArray<MotionLayer> Motion, int At, LinkTrack Track, MotionLinkSet Links)
    {
        public bool Same(Inputs? other) =>
            other != null && ReferenceEquals(Played, other.Played) && ReferenceEquals(Links, other.Links) && ReferenceEquals(Track, other.Track) && At == other.At &&
            Enumerable.Range(0, At).All(i => ReferenceEquals(Motion[i], other.Motion[i])) && MotionEdits.Same(Bare(Motion[At]), Bare(other.Motion[At]));

        private static MotionLayer Bare(MotionLayer layer) =>
            layer.Penetration is { Sound: not null } penetration ? layer with { Penetration = penetration with { Sound = null } } : layer;
    }

    private sealed class Entry
    {
        public Inputs? Built;
        public ImmutableArray<int>? Peaks;
        public Inputs? Running;
        public Task<ImmutableArray<int>?>? Task;
        public CancellationTokenSource? Cancel;
        public StrokeHitState State;
        public int Count;
        public bool Warned;
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Action<Exception, string> warn;

    /// <param name="warn">Logs strokes that couldn't be read, once per layer until they read again.</param>
    public StrokeHitBuilds(Action<Exception, string> warn) => this.warn = warn;

    /// <summary>Where layer <paramref name="layerKey"/>'s hits stand; Waiting for a layer without a sound or not seen yet.</summary>
    public StrokeHitState State(string layerKey) => entries.TryGetValue(layerKey, out var entry) ? entry.State : StrokeHitState.Waiting;

    /// <summary>How many hits layer <paramref name="layerKey"/> placed on the strokes last found.</summary>
    public int Count(string layerKey) => entries.TryGetValue(layerKey, out var entry) ? entry.Count : 0;

    /// <summary>
    /// Every framework update: takes finished searches, starts the ones whose inputs changed, and places the hits of every layer whose
    /// strokes are known into <paramref name="editor"/>'s document, both only while <paramref name="canApply"/> (no read, save or drag runs).
    /// <paramref name="played"/> is the clip as it plays, null while its motion is read.
    /// </summary>
    public void Update(TimelineEditor? editor, MotionClip? played, MotionLinkSet links, IReadOnlyDictionary<string, LinkState> states, bool canApply)
    {
        Poll();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (editor != null)
        {
            var doc = editor.Document;
            var next = doc;
            var motion = doc.Motion;
            for (var at = 0; at < motion.Length; at++)
            {
                var layer = motion[at];
                if (StrokeHits.SoundOf(layer) is not { } sound)
                    continue;
                seen.Add(layer.Key);
                if (!entries.TryGetValue(layer.Key, out var entry))
                    entries[layer.Key] = entry = new Entry();
                if (InputsOf(layer.Key, played, motion, at, links, states) is not { } inputs)
                {
                    entry.State = StrokeHitState.Waiting;
                    continue;
                }
                if (!inputs.Same(entry.Built))
                {
                    entry.State = StrokeHitState.Finding;
                    // Not through a drag, which changes the clip every frame: the search starts once it ends.
                    if (entry.Task == null && canApply)
                        Start(entry, inputs);
                    else if (!inputs.Same(entry.Running))
                        entry.Cancel?.Cancel();
                    continue;
                }
                if (entry.Peaks is not { } peaks)
                {
                    entry.State = StrokeHitState.Failed;
                    continue;
                }
                var frames = PenetrationStrokes.Placed(peaks, sound.Timing, doc.Length, inputs.Played.Loops);
                entry.State = StrokeHitState.Placed;
                entry.Count = frames.Length;
                next = StrokeHits.Place(next, layer.Key, frames);
            }
            if (canApply && !ReferenceEquals(next, doc))
                editor.Refresh(next);
        }
        foreach (var key in entries.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            entries[key].Cancel?.Cancel();
            entries.Remove(key);
        }
    }

    /// <summary>
    /// Whether a save or Preview of <paramref name="doc"/> waits for hits: a layer with a sound and its partner track whose strokes
    /// aren't found for what it is now, or whose hits don't stand on them yet. Read where the save starts, so it holds the hits Live shows.
    /// </summary>
    public bool Waits(TimelineDocument doc, MotionClip? played, MotionLinkSet links, IReadOnlyDictionary<string, LinkState> states)
    {
        var motion = doc.Motion;
        for (var at = 0; at < motion.Length; at++)
        {
            var layer = motion[at];
            if (StrokeHits.SoundOf(layer) is not { } sound || InputsOf(layer.Key, played, motion, at, links, states) is not { } inputs)
                continue;
            if (!entries.TryGetValue(layer.Key, out var entry) || !inputs.Same(entry.Built))
                return true;
            if (entry.Peaks is { } peaks &&
                !ReferenceEquals(StrokeHits.Place(doc, layer.Key, PenetrationStrokes.Placed(peaks, sound.Timing, doc.Length, inputs.Played.Loops)), doc))
                return true;
        }
        return false;
    }

    /// <summary>What layer <paramref name="key"/> at <paramref name="at"/> reads its strokes from; null while its partner track isn't there.</summary>
    private static Inputs? InputsOf(string key, MotionClip? played, ImmutableArray<MotionLayer> motion, int at, MotionLinkSet links,
        IReadOnlyDictionary<string, LinkState> states) =>
        played != null && states.GetValueOrDefault(key, LinkState.NotOpen) == LinkState.On && links.For(key) is { } track
            ? new Inputs(played, motion, at, track, links)
            : null;

    /// <summary>
    /// Finds <paramref name="inputs"/>' strokes on a worker: the layers before the penetration layer applied to a copy of the clip, the
    /// giving side's own too, then its depths (<see cref="PenetrationStrokes.Depths"/>) and their peaks.
    /// </summary>
    private static void Start(Entry entry, Inputs inputs)
    {
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        entry.Cancel = cancel;
        entry.Running = inputs;
        var layer = inputs.Motion[inputs.At];
        var through = layer.Penetration!.Role == PenetrationRole.Giving ? inputs.At + 1 : inputs.At;
        var layers = inputs.Motion[..through];
        entry.Task = Task.Run(() =>
        {
            var clip = inputs.Played.CloneInto(null);
            if (layers.Length > 0)
                MotionEvaluator.Apply(clip, layers, token, inputs.Links);
            if (PenetrationStrokes.Depths(clip, layer, inputs.Track, token) is not { } depths)
                return (ImmutableArray<int>?)null;
            var frames = new float[clip.Samples];
            for (var i = 0; i < frames.Length; i++)
                frames[i] = clip.Frame(i);
            var end = clip.Samples > 0 ? clip.Frame(clip.Samples - 1) : 0;
            return PenetrationStrokes.Peaks(frames, depths, clip.Loops, MotionEvaluator.Wraps(layer, clip.Loops ? end : 0));
        }, token);
    }

    /// <summary>Takes the finished searches: their peaks, or none for strokes that couldn't be read, which stays until the inputs change.</summary>
    private void Poll()
    {
        foreach (var (key, entry) in entries)
        {
            if (entry.Task is not { IsCompleted: true } done || entry.Running is not { } inputs)
                continue;
            entry.Task = null;
            entry.Running = null;
            entry.Cancel?.Dispose();
            entry.Cancel = null;
            if (done.IsCanceled)
                continue;
            entry.Built = inputs;
            if (done.IsFaulted)
            {
                entry.Peaks = null;
                if (!entry.Warned)
                    warn(done.Exception!.GetBaseException(), "A Penetration layer's strokes couldn't be read for its sound.");
                entry.Warned = true;
                continue;
            }
            entry.Peaks = done.Result;
            entry.Warned = false;
        }
    }

    /// <summary>Cancels every search and forgets every layer.</summary>
    public void Dispose()
    {
        foreach (var entry in entries.Values)
            entry.Cancel?.Cancel();
        entries.Clear();
    }
}
