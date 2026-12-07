using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// The per-race clips of a bending gear prop: one clip per race in the slot's weapon.pap, played by a C031 whose
/// WeaponTimeline value is the race's row.
/// </summary>
internal static class GearPropRows
{
    private const int FirstRow = 274;

    /// <summary> The races with a row, in row order (no c1201). </summary>
    private static readonly ushort[] Races = [101, 201, 301, 401, 501, 601, 701, 801, 901, 1001, 1101, 1301, 1401, 1501, 1601, 1701, 1801];

    /// <summary> The WeaponTimeline row and clip name for a race; null for c1201 and any race without one. </summary>
    internal static (ushort Row, string Clip)? For(ushort race)
    {
        var index = Array.IndexOf(Races, race);
        return index < 0 ? null : ((ushort)(FirstRow + index), $"cbew_sp54_c{race:D4}");
    }

    /// <summary> Whether <paramref name="name"/> is some race's clip of the family. </summary>
    internal static bool IsClip(string name) => Array.Exists(Races, race => For(race)!.Value.Clip == name);

    /// <summary>
    /// The entries of the mod's current slot weapon.pap (<paramref name="modEntries"/>, the slot's own <paramref name="slotEntries"/>
    /// first) a save carries over: the row family's clips of races it doesn't bake again (<paramref name="baked"/>), each once, so the
    /// race copies it leaves as they are still find theirs. None when the mod's slot skeleton (<paramref name="modBones"/>) isn't the
    /// new one (<paramref name="newBones"/>), bone for bone in order: the old clips bind by index to bones that moved.
    /// </summary>
    internal static IReadOnlyList<int> Kept(IReadOnlyList<string> modEntries, int slotEntries, IReadOnlyCollection<string> baked,
        IReadOnlyList<string> modBones, IReadOnlyList<string> newBones)
    {
        if (!modBones.SequenceEqual(newBones, StringComparer.Ordinal))
            return [];
        var clips = Races.Select(race => For(race)!.Value.Clip).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<int>();
        for (var i = slotEntries; i < modEntries.Count; i++)
            if (clips.Contains(modEntries[i]) && !baked.Contains(modEntries[i]) && seen.Add(modEntries[i]))
                kept.Add(i);
        return kept;
    }

    /// <summary>
    /// The prop model an Add of <paramref name="source"/>, a prop on a gear prop slot, makes: variant 1, playing the row of
    /// <paramref name="race"/> (the race the clip is edited for), or the family's first row when that race has none or
    /// isn't known. It always gets its C031: each build points it at its race's row or drops it (<see cref="Retarget"/>).
    /// </summary>
    internal static TimelinePropModel PropModel(TimelinePropSource source, ushort? race)
        => new(source.Set, source.Body, 1, (race is { } known ? For(known)?.Row : null) ?? (ushort)FirstRow, source);

    /// <summary>
    /// Points every C031 of a prop on a gear prop slot at the race's row; a race without a row loses that C031. The
    /// C031 belongs to the C198 with the same summon (target type 2 is summon 0, 3 is summon 1), unless another prop's group
    /// holds it (<see cref="SlotAnimation"/>). Other C031s stay.
    /// </summary>
    internal static TimelineDocument Retarget(TimelineDocument doc, ushort race)
    {
        if (doc.Events.IsDefault)
            return doc;
        var slotSummons = doc.Events.Where(SlotSummon).ToList();
        var summons = slotSummons.Select(e => (int)e.Values!.GetValueOrDefault("SummonId")).ToHashSet();
        if (summons.Count == 0)
            return doc;
        var groups = slotSummons.Select(e => e.Group).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var row = For(race);
        var changed = false;
        var events = ImmutableArray.CreateBuilder<TimelineEvent>(doc.Events.Length);
        foreach (var e in doc.Events)
        {
            if (!SlotAnimation(e, summons, groups))
            {
                events.Add(e);
                continue;
            }
            changed = true;
            if (row is { } r)
                events.Add(e with { Values = e.Values.SetItem("WeaponTimeline", r.Row) });
        }
        return changed ? doc with { Events = events.ToImmutable() } : doc;
    }

    /// <summary>
    /// Every prop on a gear prop slot made to last the whole timeline, as vanilla loops hold theirs (c0101 emote_sp sp65_loop, sp72_loop,
    /// sp77_loop): its summon from frame 0 for the length the header is written with (<see cref="TimelineDocument.SavedHeaderLength"/>,
    /// the timeline's length when the header is endless), its sync effect at 0 too. A summon that starts later or ends sooner is made
    /// again at each loop wrap and gone 2 ticks later, before its model loads (seen in game 2026-11-21). In a <paramref name="loop"/> the
    /// prop's fades (its C094s) go, as vanilla loops have none: they would hide it again on every pass; outside one its opening hide and
    /// fade-in go back to frames 0 and <see cref="TimelineTemplates.AnimationDelay"/>, wherever it was dragged. Its animation (the C031 on its
    /// summon) plays <see cref="TimelineTemplates.AnimationDelay"/> frames in, as in vanilla loops. Other props stay as they are.
    /// <paramref name="headerAsLoaded"/>: the save writes the header as loaded whatever the timeline's length (an expression's face
    /// session, <see cref="AnimationEditService.ExpressionTimeline"/>), so the summon lasts that.
    /// </summary>
    internal static TimelineDocument Whole(TimelineDocument doc, bool loop, bool headerAsLoaded = false)
    {
        if (doc.Events.IsDefault)
            return doc;
        var summons = doc.Events.Where(SlotSummon).ToList();
        if (summons.Count == 0)
            return doc;
        var header = headerAsLoaded ? (doc with { Length = doc.SourceLength }).SavedHeaderLength : doc.SavedHeaderLength;
        var length = header > 0 ? header : headerAsLoaded ? doc.SourceLength : doc.Length;
        var groups = summons.Select(e => e.Group).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var slots = summons.Select(e => (int)e.Values.GetValueOrDefault("SummonId")).ToHashSet();
        // A whole-clip summon read from a file takes every summon fade (TimelineConvert.PropGroups), another prop's too. With another
        // summon (a C198 or C043 given a model) in the timeline, a saved fade goes only when it opens the slot prop (starts up to
        // TimelineConvert.AnimationWindow frames after it) and no other summon starts that shortly before it; the fades an Add made go.
        var others = doc.Events.Where(e => e.Magic is "C198" or "C043" && !SlotSummon(e) && e.Values?.GetValueOrDefault("Model") > 0)
            .Select(e => e.Start).ToList();
        bool Opens(int start, int time) => time - start is >= 0 and <= TimelineConvert.AnimationWindow;
        bool Owned(TimelineEvent fade) => others.Count == 0 || !fade.Key.StartsWith('t') ||
            summons.Any(s => Opens(s.Start, fade.Start)) && !others.Any(o => Opens(o, fade.Start));
        // Outside a loop the opening hide and fade-in (the first 0-to-0 and 0-to-1 C094s of a slot group) go back to frames 0 and 5,
        // in step with the pinned animation, wherever the user dragged the group.
        bool Fade(TimelineEvent e, int to) => e.Magic == "C094" && e.Values != null && e.Values.GetValueOrDefault("StartVisibility") == 0 &&
            e.Values.GetValueOrDefault("EndVisibility") == to && e.Group is { } g && groups.Contains(g) && Owned(e);
        var opening = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var g in loop ? [] : groups)
        {
            var hide = doc.Events.Where(e => e.Group == g && Fade(e, 0)).MinBy(e => e.Start);
            var show = doc.Events.Where(e => e.Group == g && Fade(e, 1)).MinBy(e => e.Start);
            if (hide is null || show is null || hide.Start > show.Start)
                continue;
            opening[hide.Key] = 0;
            opening[show.Key] = TimelineTemplates.AnimationDelay;
        }
        var changed = false;
        var events = ImmutableArray.CreateBuilder<TimelineEvent>(doc.Events.Length);
        foreach (var e in doc.Events)
        {
            var part = e.Group is { } group && groups.Contains(group);
            if (part && loop && e.Magic == "C094" && Owned(e))
            {
                changed = true;
                continue;
            }
            var target = SlotSummon(e) ? e with { Start = 0, Duration = length }
                : part && e.Magic == "C173" && string.Equals(e.Path, TimelineTemplates.SyncEffect, StringComparison.OrdinalIgnoreCase) ? e with { Start = 0 }
                : SlotAnimation(e, slots, groups) ? e with { Start = TimelineTemplates.AnimationDelay }
                : opening.TryGetValue(e.Key, out var start) ? e with { Start = start }
                : e;
            changed |= target.Start != e.Start || target.Duration != e.Duration;
            events.Add(target);
        }
        return changed ? doc with { Events = events.ToImmutable() } : doc;
    }

    /// <summary>
    /// A slot prop's animation: a C031 on a slot summon (target type 2 is summon 0, 3 is summon 1) in that prop's group, or in none.
    /// A C031 in another prop's group on the same summon number is that prop's.
    /// </summary>
    private static bool SlotAnimation(TimelineEvent e, HashSet<int> summons, HashSet<string> groups) =>
        e.Magic == "C031" && e.Values != null && summons.Contains((int)e.Values.GetValueOrDefault("TargetType") - 2) &&
        (e.Group is null || groups.Contains(e.Group));

    private static bool SlotSummon(TimelineEvent e) =>
        e.Magic == "C198" && e.Values != null && GearPropSlots.Of((ushort)e.Values.GetValueOrDefault("Model"), (ushort)e.Values.GetValueOrDefault("Body")) != null;
}
