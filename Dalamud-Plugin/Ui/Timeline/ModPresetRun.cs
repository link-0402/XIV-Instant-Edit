using System.Collections.Immutable;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>What of a layer preset lands on a mod's animations, which no partner plays beside. Dalamud-free.</summary>
internal static class ModPresetLayers
{
    /// <summary>
    /// The layers of <paramref name="preset"/> a body animation takes on its own, and how many need a partner and are left out. Face layers and
    /// those of a prop's owner are left out too, as on any body clip.
    /// </summary>
    public static (ImmutableArray<MotionLayer> Layers, int Partner) Usable(LayerPreset preset)
    {
        var body = preset.Layers.Where(layer => LayerShare.Shareable(layer) && layer.Kind is not (MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes) &&
            layer.Link is not { Owner: true }).ToList();
        return ([.. body.Where(layer => !MotionLinks.Tracked(layer))], body.Count(MotionLinks.Tracked));
    }

    /// <summary>The line under the preset: what is left out, or why it can't be applied; null for nothing to say.</summary>
    public static string? Note(LayerPreset preset)
    {
        var (layers, partner) = Usable(preset);
        return (layers.Length, partner) switch
        {
            (0, > 0) => "This preset only works with a partner.",
            (0, _) => "This preset has no body layers.",
            (_, 1) => "1 layer needs a partner and is left out.",
            (_, > 1) => $"{partner} layers need a partner and are left out.",
            _ => layers.Any(layer => layer.Impact is { Sound: not null }) ? "Hit sounds are left out." : null,
        };
    }

    /// <summary>Whether a layer needs your body measured before it does anything.</summary>
    public static bool NeedsBody(IEnumerable<MotionLayer> layers) => layers.Any(layer => layer.Fix is { Kind: MotionFixKind.Clipping });

    /// <summary>Whether a layer needs the skin read that hands hit.</summary>
    public static bool NeedsSkin(IEnumerable<MotionLayer> layers) => layers.Any(layer => layer.Impact != null);

    /// <summary>
    /// <paramref name="doc"/> with <paramref name="preset"/>'s <paramref name="layers"/> after its own, stretched to its length as Load preset does, with
    /// <paramref name="body"/> in the Fix clipping layers and <paramref name="skin"/> in the impacts, whose hit sounds stay out: the open Timeline
    /// places those. Throws <see cref="InvalidDataException"/> with the reason when it can't take them.
    /// </summary>
    public static TimelineDocument Add(TimelineDocument doc, LayerPreset preset, ImmutableArray<MotionLayer> layers, ClipBody? body, ImpactBody? skin)
    {
        var length = Math.Max(TimelineDocument.MinLength, doc.Length);
        var scaled = TimelineEdits.ScaledLayers(layers, preset.Length, length).Select(layer =>
            layer.Fix is { Kind: MotionFixKind.Clipping } fix ? layer with { Fix = fix with { Body = body } }
            : layer.Impact is { } impact ? layer with { Impact = impact with { Body = skin, Sound = null } } : layer).ToImmutableArray();
        var next = MotionEdits.Paste(doc, scaled, length, out var created, out var error);
        return error != null || created.IsEmpty ? throw new InvalidDataException(error ?? "The preset has no layers for this animation.") : next;
    }

    /// <summary>Whether an animation saved with the layers <paramref name="saved"/> has every one of <paramref name="layers"/>, by kind and name.</summary>
    public static bool Applied(IEnumerable<(MotionLayerKind Kind, string Name)> saved, IReadOnlyCollection<MotionLayer> layers)
    {
        var left = saved.ToList();
        return layers.Count > 0 && layers.All(layer => left.Remove((layer.Kind, layer.Name)));
    }
}

/// <summary>
/// The list in Apply preset to a mod: a mod's animations by option, what each file holds as it is read, and the ticks. The reader posts from a worker,
/// so <see cref="Post"/> may be called on any thread; the rest is the window's. Dalamud-free.
/// </summary>
internal sealed class ModPresetList(ImmutableArray<ModAnimationGroup> groups)
{
    /// <summary>An animation's note: its text, and whether it is a problem.</summary>
    public readonly record struct RowNote(string Text, bool Problem);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModAnimationInfo> infos = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> ticked = new(StringComparer.Ordinal);

    public ImmutableArray<ModAnimationGroup> Groups { get; } = groups;

    /// <summary>Every animation, in the order shown.</summary>
    public IEnumerable<ModAnimationRow> Rows => Groups.SelectMany(group => group.Rows);

    /// <summary>What was read of the file at <paramref name="relativePath"/>.</summary>
    public void Post(string relativePath, ModAnimationInfo info) => infos[relativePath] = info;

    public ModAnimationInfo? Info(ModAnimationFile file) => infos.GetValueOrDefault(file.RelativePath);

    /// <summary>The files of <paramref name="row"/> a save writes: those not found unusable.</summary>
    public ImmutableArray<ModAnimationFile> Files(ModAnimationRow row) => [.. row.Files.Where(file => Info(file) is not { Problem: not null })];

    /// <summary>Whether <paramref name="row"/> can be ticked: a file of it can be saved and <paramref name="blocked"/> says nothing against it.</summary>
    public bool CanTick(ModAnimationRow row, Func<ModAnimationRow, string?> blocked) => Files(row).Length > 0 && blocked(row) == null;

    /// <summary>How long <paramref name="row"/>'s animation lasts, in seconds; null until read.</summary>
    public float? Seconds(ModAnimationRow row) => row.Files.Select(Info).FirstOrDefault(info => info is { Seconds: > 0 })?.Seconds;

    /// <summary>
    /// What <paramref name="row"/>'s last column says: why it can't be saved (<paramref name="blocked"/>, or its files' problem), that
    /// <paramref name="layers"/> are there already, or the layers an earlier edit left; null for nothing.
    /// </summary>
    public RowNote? Note(ModAnimationRow row, IReadOnlyCollection<MotionLayer> layers, Func<ModAnimationRow, string?> blocked)
    {
        if (blocked(row) is { } why)
            return new RowNote(why, true);
        var known = row.Files.Select(Info).OfType<ModAnimationInfo>().ToList();
        var problems = known.Where(info => info.Problem != null).ToList();
        if (problems.Count == row.Files.Length)
            return new RowNote(problems[0].Problem!, true);
        if (problems.Count > 0)
            return new RowNote($"{problems.Count} of {row.Files.Length} files can't be used", true);
        if (Applied(row, layers))
            return new RowNote("Preset already applied", false);
        return known.MaxBy(info => info.Layers.Length) is { Layers: { Length: > 0 and var count }, LayersStay: var stay }
            ? new RowNote((count == 1 ? "1 layer" : $"{count} layers") + (stay ? " kept as motion" : " already"), false) : null;
    }

    /// <summary>Whether every file of <paramref name="row"/> was saved with <paramref name="layers"/> already.</summary>
    public bool Applied(ModAnimationRow row, IReadOnlyCollection<MotionLayer> layers) =>
        Files(row) is { Length: > 0 } files && files.All(file => Info(file) is { } info && ModPresetLayers.Applied(info.Layers, layers));

    public bool Ticked(ModAnimationRow row) => ticked.Contains(row.Id);

    public void Tick(ModAnimationRow row, bool on)
    {
        if (on)
            ticked.Add(row.Id);
        else
            ticked.Remove(row.Id);
    }

    /// <summary>All: every animation that can be, but those with <paramref name="layers"/> already.</summary>
    public void TickAll(IReadOnlyCollection<MotionLayer> layers, Func<ModAnimationRow, string?> blocked)
    {
        foreach (var row in Rows.Where(row => CanTick(row, blocked) && !Applied(row, layers)))
            ticked.Add(row.Id);
    }

    public void TickNone() => ticked.Clear();

    /// <summary>The ticks of <paramref name="other"/>, the same mod's list from before it was read again.</summary>
    public void TakeTicks(ModPresetList other) => ticked.UnionWith(other.ticked);

    /// <summary>The ticked animations that can be saved, in the order shown.</summary>
    public ImmutableArray<ModAnimationRow> Chosen(Func<ModAnimationRow, string?> blocked) => [.. Rows.Where(row => Ticked(row) && CanTick(row, blocked))];
}

/// <summary>Where an animation of a <see cref="ModPresetRun"/> stands.</summary>
internal enum ModPresetState
{
    Waiting,
    Saving,
    Saved,
    Failed,
}

/// <summary>
/// One Apply of a preset to several animations: each file saved after the other as one batch, a failure not stopping the rest. Its loop runs on a
/// worker while the window reads the states. Dalamud-free.
/// </summary>
/// <param name="rows">The animations, each with the files to save.</param>
/// <param name="save">Saves one file as part of the batch: null once saved, else why not.</param>
/// <param name="finished">After a pass that saved something: the redraw.</param>
internal sealed class ModPresetRun(IReadOnlyList<(ModAnimationRow Row, ImmutableArray<ModAnimationFile> Files)> rows,
    Func<ModAnimationRow, ModAnimationFile, Guid, CancellationToken, Task<string?>> save, Func<Task> finished)
{
    private readonly object gate = new();
    private readonly HashSet<string> savedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> failures = new(StringComparer.Ordinal);
    private CancellationTokenSource? cancel;
    private Task? loop;
    private string? current;

    /// <summary>The id its saves are journaled under, which one Undo takes back.</summary>
    public Guid Batch { get; } = Guid.NewGuid();

    public int Total => rows.Count;

    /// <summary>Whether files are still being saved.</summary>
    public bool Running => loop is { IsCompleted: false };

    /// <summary>The running pass; done once it ended.</summary>
    internal Task Ended => loop ?? Task.CompletedTask;

    public int Saved => rows.Count(row => Of(row.Row).State == ModPresetState.Saved);
    public int Failed => rows.Count(row => Of(row.Row).State == ModPresetState.Failed);

    /// <summary>The place of the animation being saved, from 1.</summary>
    public int Position
    {
        get
        {
            lock (gate)
                return Math.Max(1, rows.ToList().FindIndex(row => row.Row.Id == current) + 1);
        }
    }

    /// <summary>Whether any file was saved, a half-saved animation's too: something to undo.</summary>
    public bool AnySaved
    {
        get
        {
            lock (gate)
                return savedFiles.Count > 0;
        }
    }

    /// <summary>Where <paramref name="row"/> stands, and why its save failed; null for an animation that isn't part of the run.</summary>
    public (ModPresetState State, string? Error)? Find(ModAnimationRow row) => rows.Any(known => known.Row.Id == row.Id) ? Of(row) : null;

    private (ModPresetState State, string? Error) Of(ModAnimationRow row)
    {
        lock (gate)
            return current == row.Id ? (ModPresetState.Saving, null)
                : failures.TryGetValue(row.Id, out var error) ? (ModPresetState.Failed, (string?)error)
                : rows.First(known => known.Row.Id == row.Id).Files.All(file => savedFiles.Contains(file.RelativePath)) ? (ModPresetState.Saved, null)
                : (ModPresetState.Waiting, null);
    }

    /// <summary>Saves the files not saved yet: all at first, the failed and the cancelled ones after. Does nothing while running.</summary>
    public void Start()
    {
        if (Running)
            return;
        cancel?.Dispose();
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        lock (gate)
            failures.Clear();
        loop = Task.Run(() => PassAsync(token));
    }

    /// <summary>Stops after the file whose save can't be stopped any more; the rest wait.</summary>
    public void Cancel()
    {
        if (Running)
            cancel?.Cancel();
    }

    private async Task PassAsync(CancellationToken token)
    {
        var any = false;
        foreach (var (row, files) in rows)
        {
            foreach (var file in files)
            {
                if (token.IsCancellationRequested)
                    break;
                lock (gate)
                {
                    if (savedFiles.Contains(file.RelativePath))
                        continue;
                    current = row.Id;
                }
                string? error;
                try { error = await save(row, file, Batch, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { error = "Cancelled."; }
                catch (Exception e) { error = e.Message; }
                lock (gate)
                {
                    if (error == null)
                    {
                        any = true;
                        savedFiles.Add(file.RelativePath);
                    }
                    // A cancelled save isn't a failure: the animation waits like the ones after it.
                    else if (!token.IsCancellationRequested)
                        failures.TryAdd(row.Id, error);
                }
            }
            lock (gate)
                current = null;
        }
        if (any)
            await finished().ConfigureAwait(false);
    }
}
