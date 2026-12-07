using System.Collections.Immutable;
using System.Globalization;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Sound and effect copies that follow their original (<see cref="TimelineEvent.Follows"/>): a Duplicate, a paste into the
/// clip copied from, or, when a clip opens, an entry with the same file and settings as an earlier one. A copy keeps its own
/// start; its file, length, fields, look and pin are the original's, so every edit settles the copies onto it (<see cref="Settle"/>).
/// Unlink makes a copy an event on its own. No ImGui or Dalamud dependencies.
/// </summary>
internal static class TimelineCopies
{
    /// <summary>
    /// Whether <paramref name="ev"/> can follow another or be followed: an editable sound or effect on its own, not a prop's part
    /// (a group's parts keep their lengths with their prop), nor a penetration layer's stroke hit, whose layer gives it its sound.
    /// </summary>
    public static bool Links(TimelineEvent ev) =>
        ev.Access == TimelineAccess.Editable && ev.Lane is TimelineLane.Sound or TimelineLane.Effect && ev.Group == null && ev.HitsOf == null;

    /// <summary>The Choose button's tooltip for an event that <paramref name="linked"/> other entries follow or share an original with.</summary>
    public static string ChooseTip(string kind, int linked) =>
        linked == 0 ? $"Pick another {kind}." : $"Pick another {kind} for this and {linked} linked {(linked == 1 ? "entry" : "entries")}.";

    /// <summary>What a copy of <paramref name="ev"/> follows: the event it follows itself, else <paramref name="ev"/>; null for a kind that doesn't link.</summary>
    public static string? FollowsFor(TimelineEvent ev) => Links(ev) ? ev.Follows ?? ev.Key : null;

    /// <summary>The event <paramref name="ev"/> follows; null when it is on its own.</summary>
    public static TimelineEvent? OriginalOf(TimelineDocument doc, TimelineEvent ev) =>
        ev.Follows is { } key ? TimelineEdits.Find(doc, key) : null;

    /// <summary>How many copies follow the event <paramref name="key"/>.</summary>
    public static int CopiesOf(TimelineDocument doc, string key) => doc.Events.IsDefault ? 0 : doc.Events.Count(ev => ev.Follows == key);

    /// <summary>The line a copy shows: which event it follows, by kind and start.</summary>
    public static string CopyText(TimelineEvent original) =>
        $"Copy of the {(original.Lane == TimelineLane.Sound ? "sound" : "effect")} at {TimelineText.Seconds(original.Start)}";

    /// <summary><paramref name="doc"/> with the copy <paramref name="key"/> on its own; the same instance when it follows nothing.</summary>
    public static TimelineDocument Unlink(TimelineDocument doc, string key)
    {
        if (doc.Events.IsDefault)
            return doc;
        for (var i = 0; i < doc.Events.Length; i++)
            if (doc.Events[i].Key == key)
                return doc.Events[i].Follows == null ? doc : doc with { Events = doc.Events.SetItem(i, doc.Events[i] with { Follows = null }) };
        return doc;
    }

    /// <summary>
    /// Every copy as its original plays (<see cref="Like"/>), keeping its start. A copy whose original is gone, or no longer a
    /// sound or effect of its kind, passes the original's place to the earliest of its copies, which the rest then follow; a copy
    /// of a copy follows that copy's original. The same instance when every copy already plays as its original.
    /// </summary>
    public static TimelineDocument Settle(TimelineDocument doc)
    {
        if (doc.Events.IsDefault || doc.Events.All(ev => ev.Follows == null))
            return doc;
        var events = doc.Events.ToBuilder();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < events.Count; i++)
            index.TryAdd(events[i].Key, i);
        bool Followable(int copy, string key) =>
            index.TryGetValue(key, out var at) && at != copy && Links(events[at]) && Links(events[copy]) && events[at].Magic == events[copy].Magic;

        // Copies whose original is gone: the earliest becomes the original, the others follow it.
        var lost = Enumerable.Range(0, events.Count).Where(i => events[i].Follows is { } key && !Followable(i, key))
            .GroupBy(i => events[i].Follows!, StringComparer.Ordinal).ToList();
        foreach (var group in lost)
        {
            var order = group.OrderBy(i => events[i].Start).ThenBy(i => i).ToList();
            events[order[0]] = events[order[0]] with { Follows = null };
            foreach (var i in order.Skip(1))
                events[i] = events[i] with { Follows = Followable(i, events[order[0]].Key) ? events[order[0]].Key : null };
        }
        // A copy of a copy follows that copy's original; a loop (no edit makes one) leaves the copy on its own.
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Follows is not { } key)
                continue;
            var at = index[key];
            var seen = new HashSet<int> { i };
            while (events[at].Follows is { } next && seen.Add(at))
                at = index[next];
            if (events[at].Follows != null)
                events[i] = events[i] with { Follows = null };
            else if (at != index[key])
                events[i] = events[i] with { Follows = events[at].Key };
        }
        var changed = false;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Follows is { } key)
                events[i] = Like(events[i], events[index[key]]);
            changed |= !Equals(events[i], doc.Events[i]);
        }
        return changed ? doc with { Events = events.ToImmutable() } : doc;
    }

    /// <summary><paramref name="copy"/> playing as <paramref name="original"/> does: the same file, length, fields, look and pin, at its own start.</summary>
    private static TimelineEvent Like(TimelineEvent copy, TimelineEvent original) =>
        copy with { Path = original.Path, Duration = original.Duration, Values = original.Values, Look = original.Look, Pin = original.Pin };

    /// <summary>
    /// A clip as read from its file, with the sounds and effects that play the same file with the same settings linked: each
    /// follows the earliest of them (by start, then entry order). Entries that play under a condition, or already follow one,
    /// stay as they are. Returned settled, so the copies share their original's fields and the first edit settles nothing.
    /// The same instance when none match.
    /// </summary>
    public static TimelineDocument Relink(TimelineDocument doc)
    {
        if (doc.Events.IsDefault)
            return doc;
        var events = doc.Events;
        var groups = Enumerable.Range(0, events.Length)
            .Where(i => Links(events[i]) && !events[i].Conditional && events[i].Follows == null && events[i].Look == null && events[i].Pin == null &&
                        events[i].Path.Length > 0)
            .GroupBy(i => Signature(events[i]), StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToList();
        if (groups.Count == 0)
            return doc;
        var builder = events.ToBuilder();
        foreach (var group in groups)
        {
            var order = group.OrderBy(i => events[i].Start).ThenBy(i => i).ToList();
            foreach (var i in order.Skip(1))
                builder[i] = events[i] with { Follows = events[order[0]].Key };
        }
        return Settle(doc with { Events = builder.ToImmutable() });
    }

    /// <summary>How many other entries change with <paramref name="ev"/>'s file: its copies, or its original and the original's other copies.</summary>
    public static int LinkedWith(TimelineDocument doc, TimelineEvent ev) =>
        ev.Follows is { } original ? CopiesOf(doc, original) : CopiesOf(doc, ev.Key);

    /// <summary>
    /// What two entries must share to link when a clip opens: kind, file, length and every field. The file as written, so
    /// settling a copy never rewrites another entry's path.
    /// </summary>
    private static string Signature(TimelineEvent ev) =>
        string.Join('\u001f', [
            ev.Magic, ev.Path, ev.Duration.ToString(CultureInfo.InvariantCulture),
            .. (ev.Values ?? ImmutableDictionary<string, double>.Empty).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "=" + pair.Value.ToString("R", CultureInfo.InvariantCulture)),
        ]);
}
