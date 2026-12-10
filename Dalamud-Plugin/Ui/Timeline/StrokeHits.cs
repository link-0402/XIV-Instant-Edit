using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The sounds a penetration layer plays at the deepest point of each stroke, or an impact layer at each hit (<see cref="TimelineEvent.HitsOf"/>):
/// sound events on the clip's sound lane that the layer places and gives its sound (<see cref="MotionPenetration.Sound"/>,
/// <see cref="MotionImpact.Sound"/>). They don't move, copy or delete on their own; deleting one takes the layer's sound off, and with it
/// every hit. No ImGui or Dalamud dependencies.
/// </summary>
internal static class StrokeHits
{
    /// <summary>The hits of layer <paramref name="layerKey"/>, in timeline order.</summary>
    public static IEnumerable<TimelineEvent> Of(TimelineDocument doc, string layerKey) =>
        Events(doc).Where(ev => ev.HitsOf == layerKey).OrderBy(ev => ev.Start);

    /// <summary>
    /// The hit sound of <paramref name="layer"/>, a penetration's or an impact's; null for another kind, one without a sound, and one
    /// turned off or at no amount, whose hits go with its motion (and come back with it).
    /// </summary>
    public static StrokeSound? SoundOf(MotionLayer? layer) => layer is { Enabled: true, Amount: > 0 } ? Stored(layer) : null;

    /// <summary>Whether <paramref name="layer"/> is a kind that places hits: a penetration or an impact layer with its record.</summary>
    public static bool Takes(MotionLayer? layer) => layer is { Kind: MotionLayerKind.Penetration, Penetration: not null } or { Kind: MotionLayerKind.Impact, Impact: not null };

    /// <summary>The layer that placed <paramref name="hit"/>; null for another event or once the layer is gone.</summary>
    public static MotionLayer? LayerOf(TimelineDocument doc, TimelineEvent hit) =>
        hit.HitsOf is { } key && MotionEdits.Find(doc, key) is { } layer && Takes(layer) ? layer : null;

    /// <summary><paramref name="doc"/> with layer <paramref name="layerKey"/>'s hit sound set to <paramref name="sound"/>; the same instance for a layer that takes none.</summary>
    public static TimelineDocument WithSound(TimelineDocument doc, string layerKey, StrokeSound? sound) => MotionEdits.Find(doc, layerKey) switch
    {
        { Kind: MotionLayerKind.Penetration, Penetration: { } penetration } => MotionEdits.SetPenetration(doc, layerKey, penetration with { Sound = sound }),
        { Kind: MotionLayerKind.Impact, Impact: { } impact } => MotionEdits.SetImpact(doc, layerKey, impact with { Sound = sound }),
        _ => doc,
    };

    /// <summary>The hit sound <paramref name="layer"/> holds, on or off.</summary>
    private static StrokeSound? Stored(MotionLayer? layer) => layer switch
    {
        { Kind: MotionLayerKind.Penetration, Penetration.Sound: { } sound } => sound,
        { Kind: MotionLayerKind.Impact, Impact.Sound: { } sound } => sound,
        _ => null,
    };

    /// <summary>
    /// <paramref name="doc"/> with layer <paramref name="layerKey"/>'s hits at <paramref name="frames"/> (ascending, each once), playing its
    /// sound: the hits there move in order, so they keep their keys, extra ones go and missing ones are added. The same instance when
    /// they already stand so, and for a layer without a sound.
    /// </summary>
    public static TimelineDocument Place(TimelineDocument doc, string layerKey, IReadOnlyList<int> frames)
    {
        if (SoundOf(MotionEdits.Find(doc, layerKey)) is not { } sound)
            return doc;
        var events = Events(doc).ToBuilder();
        var placed = Enumerable.Range(0, events.Count).Where(i => events[i].HitsOf == layerKey).OrderBy(i => events[i].Start).ToList();
        var changed = false;
        for (var j = 0; j < Math.Min(placed.Count, frames.Count); j++)
        {
            var hit = Hit(events[placed[j]], sound, frames[j]);
            if (!Equals(hit, events[placed[j]]))
            {
                events[placed[j]] = hit;
                changed = true;
            }
        }
        // From the last place back, so each removal leaves the places still to remove as they were.
        foreach (var i in placed.Skip(frames.Count).OrderDescending())
        {
            events.RemoveAt(i);
            changed = true;
        }
        var next = changed ? doc with { Events = events.ToImmutable() } : doc;
        if (frames.Count <= placed.Count)
            return next;
        ImmutableArray<TimelineEvent> template;
        try { template = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Sound, 0, sound.Path)); }
        catch (InvalidDataException) { return next; }
        var added = frames.Skip(placed.Count).Select(frame => Hit(template[0] with { HitsOf = layerKey }, sound, frame));
        var with = TimelineEdits.Add(next, added, null, out _, out var error);
        return error == null ? with : next;
    }

    /// <summary>
    /// <paramref name="next"/>, an edit of <paramref name="from"/>, with its hits on their layers: a hit whose layer is gone or has no
    /// sound goes, the rest play their layer's sound, and a layer whose timing changed moves its hits by as much (kept on the timeline;
    /// the next placing wraps them round a loop). The same instance when nothing changes.
    /// </summary>
    public static TimelineDocument Settle(TimelineDocument from, TimelineDocument next)
    {
        if (next.Events.IsDefault || next.Events.All(ev => ev.HitsOf == null))
            return next;
        var events = next.Events.ToBuilder();
        var changed = false;
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].HitsOf is not { } key)
                continue;
            if (SoundOf(MotionEdits.Find(next, key)) is not { } sound)
            {
                events.RemoveAt(i);
                changed = true;
                continue;
            }
            var shift = SoundOf(MotionEdits.Find(from, key)) is { } was ? sound.Timing - was.Timing : 0;
            var hit = Hit(events[i], sound, Math.Clamp(events[i].Start + shift, 0, Math.Max(0, next.Length)));
            if (!Equals(hit, events[i]))
            {
                events[i] = hit;
                changed = true;
            }
        }
        return changed ? next with { Events = events.ToImmutable() } : next;
    }

    /// <summary>
    /// <paramref name="doc"/> with the sound taken off every layer one of <paramref name="keys"/> is a hit of, so its hits go with the
    /// next settling (<see cref="Settle"/>). The same instance when none is a hit.
    /// </summary>
    public static TimelineDocument Release(TimelineDocument doc, IEnumerable<string> keys)
    {
        var set = keys.ToHashSet(StringComparer.Ordinal);
        foreach (var layerKey in Events(doc).Where(ev => ev.HitsOf != null && set.Contains(ev.Key)).Select(ev => ev.HitsOf!).Distinct().ToList())
            if (Stored(MotionEdits.Find(doc, layerKey)) != null)
                doc = WithSound(doc, layerKey, null);
        return doc;
    }

    /// <summary>
    /// A clip as read again (Edit again), its file holding the hits as plain sounds: for each layer with a hit sound and its
    /// saved <paramref name="frames"/> (<c>AnimationEditService.StrokeHitFrames</c>) and no hits yet, the sound events on those frames
    /// that play its entry in the file most of them play become its hits again, one per frame, and the layer takes that file (a save
    /// writes an edited sound under a name of its own). The rest stay as they are; the same instance when none link.
    /// </summary>
    public static TimelineDocument Relink(TimelineDocument doc, IReadOnlyDictionary<string, ImmutableArray<int>>? frames)
    {
        if (frames == null || frames.Count == 0 || doc.Events.IsDefault)
            return doc;
        var events = doc.Events.ToBuilder();
        var next = doc;
        var changed = false;
        foreach (var (layerKey, saved) in frames)
        {
            // A layer that has its hits already (kept edits, or linked once) takes no more.
            if (Stored(MotionEdits.Find(doc, layerKey)) is not { } sound || saved.IsDefaultOrEmpty || events.Any(ev => ev.HitsOf == layerKey))
                continue;
            var wanted = saved.ToHashSet();
            // The sounds on the saved frames playing the layer's entry, by file: the file most of the frames have is the hits', so a
            // sound of the user's own that shares a frame stays theirs. A tie keeps the layer's own file.
            var candidates = Enumerable.Range(0, events.Count)
                .Where(i => events[i] is { Magic: "C063", Lane: TimelineLane.Sound, HitsOf: null, LipsOf: null } ev && wanted.Contains(ev.Start) &&
                            TimelineSoundKey.Of(ev)?.Sound == sound.Entry)
                .GroupBy(i => events[i].Path, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Select(i => events[i].Start).Distinct().Count())
                .ThenByDescending(group => string.Equals(group.Key, sound.Path, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (candidates == null)
                continue;
            var path = candidates.Key;
            foreach (var i in candidates)
            {
                if (!wanted.Remove(events[i].Start))
                    continue;
                events[i] = events[i] with { HitsOf = layerKey, Follows = null };
                changed = true;
            }
            if (path != null && !string.Equals(path, sound.Path, StringComparison.OrdinalIgnoreCase))
                next = WithSound(next, layerKey, sound with { Path = path });
        }
        return changed ? next with { Events = events.ToImmutable() } : doc;
    }

    /// <summary><paramref name="ev"/> as a hit at <paramref name="frame"/> playing <paramref name="sound"/>: once, on its own.</summary>
    private static TimelineEvent Hit(TimelineEvent ev, StrokeSound sound, int frame)
    {
        var values = ev.Values ?? ImmutableDictionary<string, double>.Empty;
        values = values.SetItem(TimelineSoundKey.SoundIndexField, sound.Entry).SetItem("Loop", 1);
        return ev with
        {
            Start = frame, Path = sound.Path, Pin = sound.Pin, Values = values, Follows = null, Group = null, Duration = 0,
        };
    }

    private static ImmutableArray<TimelineEvent> Events(TimelineDocument doc) => doc.Events.IsDefault ? [] : doc.Events;
}
