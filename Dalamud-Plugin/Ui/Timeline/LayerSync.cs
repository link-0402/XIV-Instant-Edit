using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>One workspace as <see cref="LayerSync"/> sees it: its open body clip's editor, and whether an edit can land there now.</summary>
internal readonly record struct SyncSide(WorkspaceKey Key, TimelineEditor Editor, bool Settled);

/// <summary>
/// Keeps layers that share a <see cref="MotionLayer.Sync"/> id the same across the actors' open clips, on every framework update:
/// a layer that changed since the last update (an edit, an undo) is copied over its twins (<see cref="MotionEdits.Fit"/> for another
/// length), one undo step on each. The place in the list, a Fix clipping layer's measured body, a hand shape's fingertip check and a Match
/// startup to loop layer's loop pose stay each clip's own, and so do the span, keys, repeat, weight points and fades of a change that left
/// the span alone. Frame cuts and retimes (and their undo) stay on their own clip: a layer they moved is that side's new start, sent nowhere.
/// Twins that differ when first seen together, as after reopening one clip, wait for the next edit. A side that can't take the change now
/// gets it on a later update. A change that makes the layer follow a twin's own actor (<see cref="LayerShare.PointsAt"/>) stops that twin
/// syncing, as Sync with refuses it; with no twin left that way the source stops too.
/// </summary>
internal sealed class LayerSync
{
    /// <summary>
    /// A side's synced layer as it was after an update, with the editor and load it was in (a clip loaded since, in another editor or
    /// the same one, is seen for the first time again) and its clip's length and cuts, which change only with a frame cut or retime.
    /// </summary>
    private readonly record struct Seen(TimelineEditor Editor, int Load, int Length, MotionCuts? Cuts, MotionLayer Layer)
    {
        public static Seen Of(TimelineEditor editor, MotionLayer layer) =>
            new(editor, editor.Loads, editor.Document.Length, editor.Document.Cuts, layer);

        /// <summary>Whether <paramref name="editor"/>'s clip was cut or retimed since.</summary>
        public bool Retimed(TimelineEditor editor) => editor.Document.Length != Length || !Equals(editor.Document.Cuts, Cuts);
    }

    /// <summary>Each side's synced layer after the last update, by workspace and sync id.</summary>
    private readonly Dictionary<(WorkspaceKey Key, string Sync), Seen> seen = [];

    /// <param name="shown">The workspace shown, whose change wins when two sides changed in one update.</param>
    public void Update(IReadOnlyList<SyncSide> sides, WorkspaceKey shown)
    {
        var held = new Dictionary<string, List<(SyncSide Side, MotionLayer Layer)>>(StringComparer.Ordinal);
        foreach (var side in sides)
            foreach (var layer in side.Editor.Document.Motion)
                if (layer.Sync is { } sync)
                {
                    if (!held.TryGetValue(sync, out var list))
                        held[sync] = list = [];
                    if (!list.Exists(item => item.Side.Key == side.Key))
                        list.Add((side, layer));
                }
        foreach (var (entry, was) in seen.ToList())
            if (!held.TryGetValue(entry.Sync, out var list) ||
                !list.Exists(item => item.Side.Key == entry.Key && item.Side.Editor == was.Editor && item.Side.Editor.Loads == was.Load))
                seen.Remove(entry);
        foreach (var (sync, list) in held)
            Update(sync, list, shown);
    }

    private void Update(string sync, List<(SyncSide Side, MotionLayer Layer)> list, WorkspaceKey shown)
    {
        var changed = new List<(SyncSide Side, MotionLayer Layer)>();
        foreach (var item in list)
        {
            var at = (item.Side.Key, sync);
            if (!seen.TryGetValue(at, out var was))
                seen[at] = Seen.Of(item.Side.Editor, item.Layer);
            // A cut or retime (or its undo) that moved the layer leaves it that clip's own; one that left it alone still counts, so a
            // later edit isn't taken for one.
            else if (was.Retimed(item.Side.Editor) && (item.Side.Settled || MotionEdits.Same(was.Layer, item.Layer)))
                seen[at] = Seen.Of(item.Side.Editor, item.Layer);
            else if (item.Side.Settled && !MotionEdits.Same(was.Layer, item.Layer))
                changed.Add(item);
        }
        if (changed.Count == 0)
            return;
        var source = changed[Math.Max(0, changed.FindIndex(item => item.Side.Key == shown))];
        var before = seen[(source.Side.Key, sync)].Layer;
        // A change that left the span alone leaves each twin's own span, which a shorter clip may have cut.
        var spanKept = before.Start == source.Layer.Start && before.End == source.Layer.End;
        var length = source.Side.Editor.Document.Length;
        var all = true;
        var stopped = 0;
        foreach (var (side, layer) in list)
        {
            if (side.Key == source.Side.Key)
                continue;
            var doc = side.Editor.Document;
            // Re-pointed at this twin's own actor, the twin would follow itself: it stops syncing and keeps its own layer.
            if (LayerShare.PointsAt(source.Layer, side.Key))
            {
                if (!side.Settled)
                {
                    all = false;
                    continue;
                }
                side.Editor.Commit(MotionEdits.SetSync(doc, layer.Key, null));
                seen.Remove((side.Key, sync));
                stopped++;
                continue;
            }
            var incoming = source.Layer;
            if (spanKept)
            {
                // The weight points and fades this change left alone stay the twin's own too: a shorter clip cut its copies of them.
                // Changed points replace the twin's within the source's span; the twin's points past it stay.
                ImmutableArray<MotionWeight> weights = before.Weights.SequenceEqual(incoming.Weights)
                    ? layer.Weights
                    : [.. incoming.Weights, .. layer.Weights.Where(point => point.Frame < incoming.Start || point.Frame > incoming.End)];
                // So do keys and a repeat's source it left alone: a cut on one clip moved its own.
                incoming = incoming with
                {
                    Keys = before.Keys.SequenceEqual(incoming.Keys) ? layer.Keys : incoming.Keys,
                    Repeat = Equals(before.Repeat, incoming.Repeat) ? layer.Repeat : incoming.Repeat,
                    Start = layer.Start, End = layer.End, Weights = weights,
                    FadeIn = before.FadeIn == incoming.FadeIn ? layer.FadeIn : incoming.FadeIn,
                    FadeOut = before.FadeOut == incoming.FadeOut ? layer.FadeOut : incoming.FadeOut,
                };
            }
            // A Match startup to loop layer synced before these stopped syncing keeps the loop pose read from its own clip.
            if (incoming.Fix is { Kind: MotionFixKind.MatchLoop } match && layer.Fix is { Kind: MotionFixKind.MatchLoop } own)
                incoming = incoming with { Fix = match with { LoopFirst = own.LoopFirst, LoopSecond = own.LoopSecond, Fade = own.Fade } };
            var fitted = MotionEdits.Fit(incoming, spanKept ? doc.Length : length, doc.Length) with { Key = layer.Key };
            // A measured body is yours: each twin keeps its own, so a partner's stays unmeasured. So is who the partner is.
            if (fitted.Fix is { Kind: MotionFixKind.Clipping } fix)
                fitted = fitted with { Fix = fix with { Body = layer.Fix?.Body, Partner = layer.Fix?.Partner } };
            // So is an impact's skin, read from the actor's own body, and its hit sound, chosen for its own clip.
            if (fitted.Impact is { } impact)
                fitted = fitted with { Impact = impact with { Body = layer.Impact?.Body, Sound = layer.Impact?.Sound } };
            // So is a penetration's stroke sound, chosen for its own clip.
            if (fitted.Penetration is { } penetration)
                fitted = fitted with { Penetration = penetration with { Sound = layer.Penetration?.Sound } };
            // So is a hand shape's fingertip check: it is of the actor's own hands.
            if (fitted.Fix is { Hand: { } hand } shape && layer.Fix?.Hand is { } ownHand)
                fitted = fitted with { Fix = shape with { Hand = hand with { Tips = ownHand.Tips } } };
            if (!MotionEdits.Same(fitted, layer))
            {
                if (!side.Settled)
                {
                    all = false;
                    continue;
                }
                side.Editor.Commit(MotionEdits.Replace(doc, fitted));
            }
            seen[(side.Key, sync)] = Seen.Of(side.Editor, MotionEdits.Find(side.Editor.Document, layer.Key) ?? layer);
        }
        // No twin left because this change stopped them: the source stops syncing too. One whose twins' clips aren't open keeps its sync.
        if (all && stopped > 0 && stopped == list.Count - 1 && source.Side.Editor.Commit(MotionEdits.SetSync(source.Side.Editor.Document, source.Layer.Key, null)))
        {
            seen.Remove((source.Side.Key, sync));
            return;
        }
        // A side that couldn't take it yet: the source counts as changed again next update.
        if (all)
            seen[(source.Side.Key, sync)] = Seen.Of(source.Side.Editor, source.Layer);
    }
}

/// <summary>A workspace's way to copy and sync its layers with the other actors' open body clips, for the layer menu.</summary>
internal sealed class LayerShare(ITimelineHost host, WorkspaceKey key)
{
    /// <summary>The other workspaces with a body clip open whose actors are in the scene, with their actors' names: where a layer can go.</summary>
    public IEnumerable<(TimelineWorkspace Workspace, string Name)> Actors() => Open().Where(actor => host.Present(actor.Workspace.Key));

    /// <summary>The other workspaces with a body clip open, a despawned partner's too (its twins still sync), with their actors' names.</summary>
    private IEnumerable<(TimelineWorkspace Workspace, string Name)> Open() =>
        host.Workspaces.Where(workspace => workspace.Key != key && workspace.BodyEditor != null)
            .Select(workspace => (workspace, host.ActorName(workspace.Key.Preset) ?? "Partner"));

    /// <summary>The workspaces whose open clips hold a twin of <paramref name="sync"/>, with their actors' names.</summary>
    public IReadOnlyList<(WorkspaceKey Key, string Name)> SyncedWith(string? sync) =>
        sync == null ? [] : [.. Open().Where(actor => actor.Workspace.BodyEditor!.Document.Motion.Any(layer => layer.Sync == sync))
            .Select(actor => (actor.Workspace.Key, actor.Name))];

    /// <summary>The sync ids the other actors' open clips hold, so this clip's twins of them show as synced.</summary>
    public HashSet<string> SyncIds() =>
        [.. Open().SelectMany(actor => actor.Workspace.BodyEditor!.Document.Motion).Select(layer => layer.Sync).OfType<string>()];

    /// <summary>
    /// Adds a copy of <paramref name="layer"/> after <paramref name="to"/>'s layers as one undo step there; with
    /// <paramref name="sync"/> the copy and this layer share a sync id. The reason when it can't, else null.
    /// </summary>
    public string? Send(TimelineEditor from, MotionLayer layer, TimelineWorkspace to, bool sync)
    {
        if (to.BodyEditor is not { } target || !to.Settled)
            return "That actor's clip is busy.";
        if (MotionEdits.IsMotionKeys(layer))
            return "The Motion keys layer belongs to its own clip.";
        if (MotionEdits.IsMatch(layer))
            return "A Match startup to loop layer belongs to its own clip.";
        if (PointsAt(layer, to.Key))
            return "This layer follows that actor.";
        var next = Paste(target.Document, layer, from.Document.Length, to.Key, out var created, out var error);
        if (error != null || created.IsEmpty)
            return error;
        var id = sync ? layer.Sync ?? Guid.NewGuid().ToString("N") : null;
        target.Commit(id != null ? MotionEdits.SetSync(next, created[0], id) : next);
        if (id != null)
            from.Commit(MotionEdits.SetSync(from.Document, layer.Key, id));
        return null;
    }

    /// <summary>
    /// <paramref name="layer"/> pasted into <paramref name="doc"/> of another actor's workspace <paramref name="to"/>: a Fix clipping layer
    /// comes unmeasured unless that is yours, a hand shape's fingertips unchecked, as that actor's hands are its own, and a penetration
    /// layer without its stroke sound; an impact layer without its skin, read from another body, or its hit sound.
    /// </summary>
    public static TimelineDocument Paste(TimelineDocument doc, MotionLayer layer, int sourceLength, WorkspaceKey to, out ImmutableArray<string> created, out string? error)
    {
        if (layer.Fix is { Hand: { Tips: true } hand } shape)
            layer = layer with { Fix = shape with { Hand = hand with { Tips = false } } };
        // Stroke sounds go on the clip they were chosen for.
        if (layer.Penetration is { Sound: not null } penetration)
            layer = layer with { Penetration = penetration with { Sound = null } };
        if (layer.Impact is { } impact)
            layer = layer with { Impact = impact with { Body = null, Sound = null } };
        return MotionEdits.Paste(doc, [layer], sourceLength, out created, out error, keepBodies: to.IsSelf);
    }

    /// <summary>Whether <paramref name="layer"/> can be copied or synced to another actor's clip: not the Motion keys or a Match startup to loop layer, which belong to their own clip.</summary>
    public static bool Shareable(MotionLayer layer) => !MotionEdits.IsMotionKeys(layer) && !MotionEdits.IsMatch(layer);

    /// <summary>
    /// Whether <paramref name="layer"/> follows workspace <paramref name="to"/>'s actor: a link to it, a look at its bone, a pin on
    /// one, or a penetration with it. On that actor's own clip it would follow itself, so it isn't copied or synced there.
    /// </summary>
    public static bool PointsAt(MotionLayer layer, WorkspaceKey to) =>
        layer.Link is { } link ? new WorkspaceKey(link.Partner) == to
        : layer is { Kind: MotionLayerKind.Penetration, Penetration: { } penetration } ? new WorkspaceKey(penetration.Partner) == to
        : layer is { Kind: MotionLayerKind.Impact, Impact: { } impact } && MotionImpacts.HasPartner(impact) ? new WorkspaceKey(impact.Partner) == to
        : MotionLooks.FollowsPartner(layer) ? new WorkspaceKey(layer.Look!.Partner!.Workspace) == to
        : layer.Kind == MotionLayerKind.Pin && layer.Pins.Any(pin => pin.Partner is { } partner && new WorkspaceKey(partner.Workspace) == to);

    /// <summary>Stops <paramref name="sync"/> on this layer and on its twins in the other open clips.</summary>
    public void Stop(TimelineEditor from, MotionLayer layer)
    {
        if (layer.Sync is not { } sync)
            return;
        foreach (var (workspace, _) in Actors())
            if (workspace.BodyEditor is { } other && workspace.Settled && other.Document.Motion.FirstOrDefault(twin => twin.Sync == sync) is { } twin)
                other.Commit(MotionEdits.SetSync(other.Document, twin.Key, null));
        from.Commit(MotionEdits.SetSync(from.Document, layer.Key, null));
    }
}
