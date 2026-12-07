using System.Collections.Immutable;
using System.Numerics;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A VFX event's (C012) place: its Position, Rotation and Scale fields. A preview shows a change of place without a build: its
/// timeline is written again from what the build wrote it from (<see cref="Written"/>), with the new places, and put back in the built
/// file (<see cref="Rewrite"/>). The gizmo moves an event placed from the character's root (<see cref="FromRoot"/>).
/// </summary>
internal static class TimelineEffectPlaces
{
    public const string EventMagic = "C012";
    private static readonly string[] Axes = ["X", "Y", "Z"];

    /// <summary>The fields a VFX event's place is.</summary>
    public static readonly ImmutableArray<string> Fields =
        [.. new[] { "Position", "Rotation", "Scale" }.SelectMany(vector => Axes.Select(axis => vector + "." + axis))];

    /// <summary>
    /// What a build wrote its timeline from (<c>BuildTimelineAsync</c>): the file it went into at <paramref name="GamePath"/>, the
    /// loaded timeline, the document handed to <see cref="TimelineConvert.Apply"/> with its motion lengths and clip motion, and the PAP
    /// entry it went into; null for a timeline that is its own file (an expression's).
    /// </summary>
    internal sealed record Written(string GamePath, byte[] Timeline, TimelineDocument Document, IReadOnlyDictionary<string, int>? MotionFrames,
        string? ClipMotion, int? Entry);

    /// <summary>Whether <paramref name="name"/> is one of a VFX event's place fields.</summary>
    public static bool IsField(string name) => Fields.Contains(name);

    /// <summary>
    /// The VFX events of <paramref name="doc"/> whose place isn't the place of the event at the same spot in <paramref name="built"/>,
    /// and <paramref name="doc"/> with their places as built; null when the events don't pair up (another count, key or kind at a spot).
    /// </summary>
    public static (ImmutableArray<TimelineEvent> Moved, TimelineDocument Unmoved)? Moves(TimelineDocument doc, TimelineDocument built)
    {
        if (doc.Events.IsDefault || built.Events.IsDefault || doc.Events.Length != built.Events.Length)
            return null;
        var moved = ImmutableArray.CreateBuilder<TimelineEvent>();
        var events = doc.Events.ToBuilder();
        for (var i = 0; i < events.Count; i++)
        {
            var (ev, was) = (events[i], built.Events[i]);
            if (ev.Key != was.Key || ev.Magic != was.Magic)
                return null;
            if (ev.Magic != EventMagic || SamePlace(ev, was))
                continue;
            moved.Add(ev);
            events[i] = WithPlaceOf(ev, was);
        }
        return (moved.ToImmutable(), moved.Count == 0 ? doc : doc with { Events = events.MoveToImmutable() });
    }

    /// <summary><paramref name="written"/> with each of <paramref name="moved"/>'s places on its event of the same key; refused when one has none.</summary>
    public static TimelineDocument Placed(TimelineDocument written, IEnumerable<TimelineEvent> moved)
    {
        var events = written.Events.ToBuilder();
        foreach (var ev in moved)
        {
            var at = 0;
            while (at < events.Count && events[at].Key != ev.Key)
                at++;
            if (at == events.Count || events[at].Magic != EventMagic)
                throw new InvalidDataException($"The preview has no effect '{ev.Key}'.");
            events[at] = WithPlaceOf(events[at], ev);
        }
        return written with { Events = events.MoveToImmutable() };
    }

    /// <summary>The built <paramref name="file"/> with its timeline written again from <paramref name="written"/> as <paramref name="placed"/>.</summary>
    public static byte[] Rewrite(byte[] file, Written written, TimelineDocument placed)
    {
        var timeline = TimelineConvert.Apply(written.Timeline, placed, written.MotionFrames, clipMotion: written.ClipMotion);
        return written.Entry is { } entry ? new AnimationPap(file).WithTimeline(entry, timeline) : timeline;
    }

    /// <summary>
    /// Whether <paramref name="ev"/> is a VFX event placed from the character's root: its first bind point is the character itself
    /// (Default or Caster, Character, point -1), so its Position is a spot in the character's space.
    /// </summary>
    public static bool FromRoot(TimelineEvent ev) =>
        ev.Magic == EventMagic && Value(ev, "Bind1.Origin") is 0 or 1 && Value(ev, "Bind1.Type") == 0 && Value(ev, "Bind1.Id") == -1;

    /// <summary>The event's Position, in metres.</summary>
    public static Vector3 Move(TimelineEvent ev) =>
        new((float)Value(ev, "Position.X"), (float)Value(ev, "Position.Y"), (float)Value(ev, "Position.Z"));

    /// <summary>The event with its Position at <paramref name="move"/>, within the field's range; the same instance when nothing changes.</summary>
    public static TimelineEvent WithMove(TimelineEvent ev, Vector3 move)
    {
        var values = ev.Values ?? ImmutableDictionary<string, double>.Empty;
        for (var i = 0; i < Axes.Length; i++)
        {
            var field = TmbEntrySchema.Get(EventMagic).Fields.First(f => f.Name == "Position." + Axes[i]);
            var value = (double)(float)Math.Clamp(move[i], field.Min, field.Max);
            if (Value(ev, field.Name) != value)
                values = values.SetItem(field.Name, value);
        }
        return ReferenceEquals(values, ev.Values) ? ev : ev with { Values = values };
    }

    private static double Value(TimelineEvent ev, string name) => ev.Values?.GetValueOrDefault(name) ?? 0;

    private static bool SamePlace(TimelineEvent a, TimelineEvent b) =>
        Fields.All(name => a.Values.TryGetValue(name, out var x) == b.Values.TryGetValue(name, out var y) && x == y);

    private static TimelineEvent WithPlaceOf(TimelineEvent ev, TimelineEvent from)
    {
        var values = ev.Values;
        foreach (var name in Fields)
            values = from.Values.TryGetValue(name, out var value) ? values.SetItem(name, value) : values.Remove(name);
        return ev with { Values = values };
    }
}
