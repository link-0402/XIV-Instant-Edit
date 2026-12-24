using System.Collections.Immutable;
using System.Globalization;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Every change the editor makes to a document. Each takes a document and returns a new one, or the
/// same instance when nothing changes, so history can tell a real edit by reference. Locked events
/// are never changed by the user. No ImGui or Dalamud dependencies.
/// </summary>
internal static class TimelineEdits
{
    /// <summary>Whether the event can move or be deleted on its own: Editable or Movable, and not a stroke hit, which its penetration layer places.</summary>
    public static bool CanMove(TimelineEvent ev) => ev.Access is TimelineAccess.Editable or TimelineAccess.Movable && ev.HitsOf == null;

    /// <summary>
    /// Whether the event's length can change: never for a motion at its own speed, whose length the
    /// game ignores, nor for a kept face, which has none.
    /// </summary>
    public static bool CanResize(TimelineEvent ev) => ev.Access == TimelineAccess.Editable && ev.Resizable &&
        !TimelineDocument.OwnPace(ev) && !TimelineDocument.Kept(ev) && ev.Follows == null;

    public static bool CanEdit(TimelineEvent ev) => ev.Access == TimelineAccess.Editable;

    /// <summary>
    /// Start plus duration without overflowing: durations are int32 and mods use values such as
    /// 9999999 for "until the end", which the editor keeps as they are.
    /// </summary>
    public static int End(TimelineEvent ev) => (int)Math.Min(int.MaxValue, (long)ev.Start + Math.Max(0, ev.Duration));

    /// <summary>
    /// How far an Add moves <paramref name="added"/> back together (0 or less) so that none starts past the end of
    /// <paramref name="doc"/>, never before frame 0 (<see cref="TimelineEditor.Add"/>).
    /// </summary>
    public static int FitShift(TimelineDocument doc, IReadOnlyCollection<TimelineEvent> added)
    {
        if (added.Count == 0)
            return 0;
        var first = added.Min(ev => ev.Start);
        return first < 0 ? 0 : Math.Max(-first, Math.Min(0, Math.Min(doc.Length - 1, TimelineDocument.MaxFrames) - added.Max(ev => ev.Start)));
    }

    /// <summary>
    /// The summon slot free (<see cref="TimelineTemplates.FreeSummon"/>) where a prop's <paramref name="events"/> land once an Add
    /// has fitted them into <paramref name="doc"/> (<see cref="FitShift"/>). A prop asked for late lands earlier: asked for at
    /// 66 on a 70-frame clip it starts at 14, over a prop that ends at 64 (seen 2026-10-29).
    /// </summary>
    public static int LandedSummon(TimelineDocument doc, IReadOnlyCollection<TimelineEvent> events)
        => events.Count == 0 ? 0 : TimelineTemplates.FreeSummon(doc, Math.Max(0, events.Min(ev => ev.Start) + FitShift(doc, events)));

    /// <summary>Why a prop from a mod can't show while another one does (<see cref="ModPropSlots"/>).</summary>
    public const string OneModProp = "Only one prop from a mod can be shown at a time.";

    /// <summary>Why a prop from a mod can't show over the clip's own summoned weapon (a C043, always Summon 0).</summary>
    public const string ClipPropOnSummon0 = "A prop from a mod can't overlap the clip's own prop.";

    /// <summary>
    /// <paramref name="next"/>, an add, move or resize of <paramref name="before"/>, with the summon rule for props from a mod
    /// (<see cref="PropModelSources.FromMod"/>): the game loads their private body only on Summon 0 (seen in game 2026-10-29:
    /// on Summon 1 it never asks for its files). A prop from a mod the edit added or changed goes to Summon 0, and a vanilla prop
    /// on Summon 0 over its span to Summon 1, its animation and controls along (<see cref="SwapSlot"/>). Refused, with
    /// <paramref name="error"/> and <paramref name="before"/> back, when two props from mods would show at once, or one over the
    /// clip's own summoned weapon. Only summons the edit added or changed count, so an opened timeline stays as it is.
    /// </summary>
    public static TimelineDocument ModPropSlots(TimelineDocument before, TimelineDocument next, out string? error)
    {
        error = null;
        var events = Events(next);
        if (ReferenceEquals(before, next) || !events.Any(PropModelSources.FromMod))
            return next;
        var old = Events(before).ToDictionary(ev => ev.Key, StringComparer.Ordinal);
        bool Changed(TimelineEvent ev) => !old.TryGetValue(ev.Key, out var was) || was.Start != ev.Start || was.Duration != ev.Duration ||
            SummonSlot(was) != SummonSlot(ev) || PropModelSources.FromMod(was) != PropModelSources.FromMod(ev);
        int SpanEnd(TimelineEvent ev) => ev.Duration <= 0 ? next.Length : End(ev);
        bool Overlap(TimelineEvent a, TimelineEvent b) => a.Start < SpanEnd(b) && SpanEnd(a) > b.Start;
        var summons = events.Where(ev => ev.Magic is "C198" or "C043" && ev.Values?.GetValueOrDefault("Model") > 0).ToList();
        var mods = summons.Where(PropModelSources.FromMod).ToList();
        // A prop from a mod the edit leaves alone keeps its slot; one it touches takes Summon 0.
        bool OnZero(TimelineEvent mod) => Changed(mod) || SummonSlot(mod) == 0;
        bool Meets(TimelineEvent mod, TimelineEvent other) => (Changed(mod) || Changed(other)) && Overlap(mod, other);
        foreach (var a in mods)
            foreach (var b in mods)
                // Two summons of one prop (a chain) never show at once.
                if (string.CompareOrdinal(a.Key, b.Key) < 0 && (a.Group == null || a.Group != b.Group) && Meets(a, b))
                {
                    error = OneModProp;
                    return before;
                }
        if (mods.Any(mod => OnZero(mod) && summons.Any(other => other.Magic == "C043" && Meets(mod, other))))
        {
            error = ClipPropOnSummon0;
            return before;
        }
        var moving = mods.Where(mod => Changed(mod) && SummonSlot(mod) == 1)
            .Concat(summons.Where(other => other.Magic == "C198" && !PropModelSources.FromMod(other) && SummonSlot(other) == 0 &&
                mods.Any(mod => OnZero(mod) && Meets(mod, other))))
            .DistinctBy(summon => summon.Group ?? "\0" + summon.Key)
            .ToList();
        if (moving.Count == 0)
            return next;
        var builder = events.ToBuilder();
        foreach (var summon in moving)
            for (var index = 0; index < builder.Count; index++)
                if (summon.Group == null ? builder[index].Key == summon.Key : builder[index].Group == summon.Group)
                    builder[index] = SwapSlot(builder[index]);
        return next with { Events = builder.ToImmutable() };
    }

    /// <summary>A summon's slot: a C198's SummonId; a C043 is always slot 0; -1 for anything else.</summary>
    private static int SummonSlot(TimelineEvent ev) => ev.Magic switch
    {
        "C198" => (int)(ev.Values?.GetValueOrDefault("SummonId") ?? 0),
        "C043" => 0,
        _ => -1,
    };

    /// <summary>
    /// <paramref name="ev"/>, a part of a prop, on the other summon slot: a C198's SummonId, a C031's target (2 for summon 0,
    /// 3 for summon 1) and a C014 or C174's object (the same). Any other part, or a value outside those, stays.
    /// </summary>
    private static TimelineEvent SwapSlot(TimelineEvent ev)
    {
        var (field, offset) = ev.Magic switch
        {
            "C198" => ("SummonId", 0),
            "C031" => ("TargetType", 2),
            "C014" or "C174" => ("ObjectControl", 2),
            _ => ("", 0),
        };
        if (field.Length == 0 || ev.Values is not { } values || !values.TryGetValue(field, out var value) || value - offset is not (0d or 1d))
            return ev;
        return ev with { Values = values.SetItem(field, offset + 1 - (value - offset)) };
    }

    /// <summary>The index of the event with <paramref name="key"/>, or -1.</summary>
    public static int IndexOf(TimelineDocument doc, string key)
    {
        var events = Events(doc);
        for (var index = 0; index < events.Length; index++)
            if (events[index].Key == key)
                return index;
        return -1;
    }

    public static TimelineEvent? Find(TimelineDocument doc, string? key) =>
        key != null && IndexOf(doc, key) is var index and >= 0 ? doc.Events[index] : null;

    /// <summary>
    /// <paramref name="delta"/> limited so every movable event in <paramref name="keys"/> keeps its
    /// start in [0, Length - 1]. An event already past the end may move back but not further out.
    /// </summary>
    public static int ClampMoveDelta(TimelineDocument doc, IEnumerable<string> keys, int delta)
    {
        var set = Set(keys);
        var first = int.MaxValue;
        var last = int.MinValue;
        foreach (var ev in Events(doc))
            if (set.Contains(ev.Key) && CanMove(ev))
            {
                first = Math.Min(first, ev.Start);
                last = Math.Max(last, ev.Start);
            }
        return first == int.MaxValue ? 0 : ClampGroup(doc, first, last, delta);
    }

    /// <summary>Moves the Editable and Movable events in <paramref name="keys"/> together by <paramref name="delta"/> frames.</summary>
    public static TimelineDocument Move(TimelineDocument doc, IEnumerable<string> keys, int delta)
    {
        var set = Set(keys);
        delta = ClampMoveDelta(doc, set, delta);
        if (delta == 0)
            return doc;
        var events = Events(doc).ToBuilder();
        for (var index = 0; index < events.Count; index++)
            if (set.Contains(events[index].Key) && CanMove(events[index]))
                events[index] = events[index] with { Start = events[index].Start + delta };
        return doc with { Events = events.ToImmutable() };
    }

    /// <summary>
    /// Drags one edge of an Editable, Resizable event by <paramref name="delta"/> frames. The other
    /// edge stays put; the duration stays at least one frame and the start at frame 0 or later. The
    /// right edge grows to at most <see cref="TimelineDocument.MaxFrames"/>, or the duration it had.
    /// </summary>
    public static TimelineDocument Resize(TimelineDocument doc, string key, bool leftEdge, int delta)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || delta == 0 || !CanResize(doc.Events[index]))
            return doc;
        var ev = doc.Events[index];
        int start, duration;
        if (leftEdge)
        {
            var end = (long)ev.Start + Math.Max(0, ev.Duration);
            start = (int)Math.Clamp((long)ev.Start + delta, 0, Math.Max(0, Math.Min(TimelineDocument.MaxFrames, end - 1)));
            // "Until the end" (past MaxFrames) stays that: only the start moves.
            duration = ev.Duration > TimelineDocument.MaxFrames ? ev.Duration : (int)Math.Clamp(end - start, 1, int.MaxValue);
        }
        else
        {
            start = ev.Start;
            duration = (int)Math.Clamp((long)ev.Duration + delta, 1, Math.Max(Math.Max(1, TimelineDocument.MaxFrames - start), ev.Duration));
        }
        if (start == ev.Start && duration == ev.Duration)
            return doc;
        return doc with { Events = doc.Events.SetItem(index, ev with { Start = start, Duration = duration }) };
    }

    /// <summary>
    /// <paramref name="kept"/> (edits an older build kept, such as an autosave) with every field its events' kinds
    /// now have and they lack: the value of the entry it was loaded from or copies (in <paramref name="loaded"/>,
    /// the file read again), else 0. Saving refuses an event without all of its kind's fields. Unless <paramref name="placesKept"/>,
    /// a prop summon without a place takes the loaded one's, which the mod's attach override makes: kept by an older build,
    /// it never had it, and a save would take it for one put back. With <paramref name="placesKept"/> one without a place was
    /// put back (Reset place) and stays so. The same instance when nothing is missing.
    /// </summary>
    public static TimelineDocument FillFields(TimelineDocument kept, TimelineDocument loaded, bool placesKept = false)
    {
        var events = Events(kept);
        var sources = Events(loaded).ToDictionary(ev => ev.Key, StringComparer.Ordinal);
        ImmutableArray<TimelineEvent>.Builder? builder = null;
        for (var index = 0; index < events.Length; index++)
        {
            var ev = events[index];
            if (!placesKept && ev.Place == null && sources.TryGetValue(ev.Key, out var placed) && placed.Magic == ev.Magic && placed.Place != null)
            {
                builder ??= events.ToBuilder();
                builder[index] = ev = ev with { Place = placed.Place };
            }
            if (TmbEntrySchema.Find(ev.Magic) is not { } kind)
                continue;
            var values = ev.Values ?? ImmutableDictionary<string, double>.Empty;
            var missing = kind.Fields.Where(field => !values.ContainsKey(field.Name)).ToList();
            if (missing.Count == 0)
                continue;
            var from = (ev.Key.StartsWith('t') ? ev.Key : ev.CloneOf) is { } key && sources.TryGetValue(key, out var source) && source.Magic == ev.Magic
                ? source.Values : null;
            foreach (var field in missing)
                values = values.Add(field.Name, from?.GetValueOrDefault(field.Name) ?? 0);
            builder ??= events.ToBuilder();
            builder[index] = ev with { Values = values };
        }
        return builder == null ? kept : kept with { Events = builder.ToImmutable() };
    }

    /// <summary>
    /// <see cref="OntoTimeline(TimelineDocument, TimelineDocument, bool)"/> with the lengths standing in for the file: the same header and loaded
    /// length count as the file the edits were made on. A file saved again at the same lengths isn't caught; callers that know the file pass it.
    /// </summary>
    public static TimelineDocument OntoTimeline(TimelineDocument kept, TimelineDocument loaded) =>
        OntoTimeline(kept, loaded, kept.HeaderLength == loaded.HeaderLength && kept.SourceLength == loaded.SourceLength);

    /// <summary>
    /// <paramref name="kept"/> edits whose motion replaced the clip's own, moved onto <paramref name="loaded"/>'s timeline unless it is
    /// <paramref name="sameFile"/>, the file they were made on: a save state brings a replaced motion back onto whatever file plays, which may have
    /// been saved again since, at the same lengths or not. A save writes the edits into the file's own timeline, so they take its lengths and its own
    /// events, stretched to the edit's length as a length change stretches them; the edit keeps its motion, length, face set and the events it
    /// added. Changes to the file's own events stay behind: a file saved again numbers its entries anew, so a key may name another entry. A copy
    /// of an event the file no longer has as that kind saves as an added one. Anything else, the same instance.
    /// </summary>
    public static TimelineDocument OntoTimeline(TimelineDocument kept, TimelineDocument loaded, bool sameFile)
    {
        if (kept.Replacement == null || !kept.HasClip || sameFile)
            return kept;
        var own = Events(SetLength(loaded, kept.Length, scaleEvents: true, loaded));
        var kinds = own.ToDictionary(ev => ev.Key, ev => ev.Magic, StringComparer.Ordinal);
        ImmutableArray<TimelineEvent> events =
        [
            .. own,
            .. Events(kept).Where(ev => !ev.Key.StartsWith('t')).Select(ev =>
                ev.CloneOf is { } from && !(kinds.TryGetValue(from, out var kind) && kind == ev.Magic) ? ev with { CloneOf = null } : ev)
                // A copy of the file's own entry may name another entry now: it keeps what it plays, on its own.
                .Select(ev => ev.Follows is ['t', ..] ? ev with { Follows = null } : ev),
        ];
        var keys = events.Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal);
        return kept with
        {
            SourceLength = loaded.SourceLength,
            HeaderLength = loaded.HeaderLength,
            Events = events,
            SoundCuts = kept.SoundCuts.Where(cut => keys.Contains(cut.Key)).ToImmutableDictionary(StringComparer.Ordinal),
        };
    }

    /// <summary>Whether <paramref name="ev"/> is the summon of a prop group (a C198 or C043), whose length is the prop's.</summary>
    public static bool IsGroupSummon(TimelineEvent ev) => ev.Group != null && ev.Magic is "C198" or "C043";

    /// <summary>How far from the prop's start a part counts as one of its opening parts (sync effect, animation, hide, fade-in).</summary>
    public const int OpeningFrames = 10;

    /// <summary>
    /// Drags one edge of a prop's summon (<see cref="IsGroupSummon"/>) by <paramref name="delta"/> frames, taking its
    /// group along; any other event resizes on its own (<see cref="Resize"/>). The left edge moves every part the same
    /// way. The right edge changes the summon's length as <see cref="Resize"/> does, and then: a fade-out (a fade
    /// from visible to 0) keeps its distance to the end, starting no earlier than the summon; a 0 to 0 hold that
    /// started where a fade-out ended starts where it now ends, with its length, or still ending at the clip's end when it
    /// did; a summon that now lasts to the clip's end loses both, so a looping clip never hides it; other parts starting within
    /// <see cref="OpeningFrames"/> of the prop's start keep their frames; the rest, past a shorter end, move inside
    /// it, and those that can be resized end with it. A part that can only be moved keeps its length.
    /// </summary>
    public static TimelineDocument ResizeGroup(TimelineDocument doc, string summonKey, bool leftEdge, int delta)
    {
        var index = IndexOf(doc, summonKey);
        if (index < 0 || delta == 0 || !CanResize(doc.Events[index]) || !IsGroupSummon(doc.Events[index]))
            return Resize(doc, summonKey, leftEdge, delta);
        var summon = doc.Events[index];
        var group = summon.Group;
        var events = Events(doc);
        if (leftEdge)
            return Move(doc, events.Where(ev => ev.Group == group).Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal), delta);
        var resized = Resize(doc, summonKey, false, delta);
        if (ReferenceEquals(resized, doc))
            return doc;
        var oldEnd = End(summon);
        var newEnd = End(resized.Events[index]);
        var shift = newEnd - oldEnd;
        var opening = events.Where(ev => ev.Group == group && IsGroupSummon(ev)).Min(ev => ev.Start) + OpeningFrames;
        static bool FadesOut(TimelineEvent ev) => ev.Magic == "C094" && ev.Values?.GetValueOrDefault("StartVisibility") > 0 &&
            ev.Values.GetValueOrDefault("EndVisibility") == 0;
        // Where each fade-out ended before and ends now, for the holds that follow them.
        var fadeEnds = new Dictionary<int, int>();
        // The holds that follow a fade-out.
        var holds = new HashSet<string>(StringComparer.Ordinal);
        var builder = resized.Events.ToBuilder();
        for (var i = 0; i < builder.Count; i++)
        {
            var ev = builder[i];
            if (i == index || ev.Group != group || !CanMove(ev) || !FadesOut(ev))
                continue;
            var start = Math.Clamp(ev.Start + shift, summon.Start, TimelineDocument.MaxFrames);
            var duration = CanResize(ev) ? Math.Max(1, End(ev) + shift - start) : ev.Duration;
            fadeEnds.TryAdd(End(ev), (int)Math.Min(TimelineDocument.MaxFrames, (long)start + duration));
            builder[i] = ev with { Start = start, Duration = duration };
        }
        for (var i = 0; i < builder.Count; i++)
        {
            var ev = builder[i];
            if (i == index || ev.Group != group || !CanMove(ev) || FadesOut(ev))
                continue;
            if (Hold(ev) && fadeEnds.TryGetValue(ev.Start, out var after))
            {
                // One that held to the clip's end still ends there, shrinking or growing with the prop.
                builder[i] = ev with { Start = after, Duration = End(ev) >= doc.Length && CanResize(ev) ? Math.Max(1, doc.Length - after) : ev.Duration };
                holds.Add(ev.Key);
            }
            else if (ev.Start > opening && shift < 0 && End(ev) > newEnd)
            {
                // Past the shorter end: inside it, and ending with it when its length can change.
                var start = Math.Max(0, Math.Min(ev.Start, newEnd - 1));
                builder[i] = ev with { Start = start, Duration = CanResize(ev) ? Math.Max(1, newEnd - start) : ev.Duration };
            }
        }
        // Lasting to the clip's end, it keeps no fade-out or hold after it: they would hide it for good once the clip loops.
        if (newEnd >= doc.Length)
            builder.RemoveAll(ev => ev.Group == group && ev.Key != summonKey && CanMove(ev) &&
                (FadesOut(ev) || holds.Contains(ev.Key)));
        return resized with { Events = builder.ToImmutable() };

        static bool Hold(TimelineEvent ev) => ev.Magic == "C094" && ev.Values?.GetValueOrDefault("StartVisibility") == 0 &&
            ev.Values.GetValueOrDefault("EndVisibility") == 0;
    }

    /// <summary>
    /// Puts a motion from Blender in place of the clip's. It already holds the layers and cuts the motion
    /// was sent with, so they go; the clip takes its length, the events moving as <see cref="SetLength"/> moves them.
    /// </summary>
    public static TimelineDocument ReplaceMotion(TimelineDocument doc, MotionReplacement replacement, bool scaleEvents, TimelineDocument? loaded = null) =>
        SetLength(doc with { Replacement = replacement, Motion = [], Cuts = null }, replacement.Frames, scaleEvents, loaded);

    /// <summary>
    /// Puts a motion that holds the timeline as it played and another clip after it in place of the clip's: like
    /// <see cref="ReplaceMotion"/>, but the events stay on their frames, as the motion before them does, even back at the loaded length
    /// (the motion holds the cuts that moved them). The layers that follow a partner (<see cref="MotionAppend.StaysLive"/>), which the motion
    /// can't hold, stay as they are on the part that was there. With <paramref name="blend"/> a natural blend part leads from one into the other;
    /// without that part they play right after each other, as an append without it does.
    /// </summary>
    public static TimelineDocument AppendMotion(TimelineDocument doc, MotionReplacement replacement, TimelineDocument? loaded = null, AppendedBlend? blend = null)
    {
        MotionCuts? cuts = null;
        var length = replacement.Frames;
        if (blend is { At: var at } && at > 0 && at + 1 < length && Math.Min(blend.Frames, TimelineDocument.MaxLength - length + 1) is > 0 and var frames)
        {
            var none = new MotionJoin(0, JoinPlacement.Centered, Clear: true);
            // The blend's own frames don't follow on from the part before, so the join without it stays the plain one.
            cuts = new MotionCuts(length, [new(0, at), new(at + 1, at + 1 + frames, Blend: true, Natural: true), new(at + 1, length)], [none, none]);
            length += frames - 1;
        }
        var appended = Resized(doc with { Replacement = replacement, Motion = [], Cuts = cuts }, length, false, loaded, null, out _, false,
            putBack: false);
        ImmutableArray<MotionLayer> partnered = doc.Motion.IsDefault ? [] : [.. doc.Motion.Where(MotionAppend.StaysLive)];
        return partnered.IsEmpty ? appended : appended with { Motion = partnered };
    }

    /// <summary>
    /// Goes back to the clip's own motion and its loaded length (Use the clip's motion). The Motion keys layer's changes were made on
    /// the motion that goes: they stretch as they are, with no plan, pins or refusal.
    /// </summary>
    public static TimelineDocument DropReplacement(TimelineDocument doc, bool scaleEvents, TimelineDocument? loaded = null) =>
        doc.Replacement == null ? doc : Resized(doc with { Replacement = null }, doc.SourceLength, scaleEvents, loaded, null, out _, false);

    /// <summary>
    /// Changes the length to <paramref name="frames"/>, clamped to the editor's limits. Motion clips
    /// and bone layers that lasted the whole old length (give or take a frame) last the new one. With
    /// <paramref name="scaleEvents"/> every start, every non-zero duration and every effect's Stops at
    /// scales with the length (rounded half away from zero), and a start that played before still plays, and every bone layer
    /// but a match or a close loop scales too, fades, keys and weight points with it; without it nothing else moves. Durations past <see cref="TimelineDocument.MaxFrames"/> mean "until the end" in
    /// mods and never scale, nor do those of motions at their own speed, which the game ignores.
    /// With <paramref name="loaded"/> (the document as it was loaded), the motions that follow are
    /// the ones that lasted the loaded length, and going back to that length puts what the user
    /// can't move (Locked starts and lengths, Movable lengths) back exactly where it was.
    /// The Motion keys layer stretches with the motion either way, its valued found keys pinned first through <paramref name="keys"/>, its plan.
    /// </summary>
    public static TimelineDocument SetLength(TimelineDocument doc, int frames, bool scaleEvents, TimelineDocument? loaded = null, MotionKeyPlan? keys = null) =>
        SetLength(doc, frames, scaleEvents, loaded, keys, out _);

    /// <summary>
    /// <see cref="SetLength(TimelineDocument, int, bool, TimelineDocument?, MotionKeyPlan?)"/>; refused, the same document with
    /// <paramref name="refused"/>, when the Motion keys layer can't follow (<see cref="CutEdits.KeysRefusal"/>).
    /// </summary>
    public static TimelineDocument SetLength(TimelineDocument doc, int frames, bool scaleEvents, TimelineDocument? loaded, MotionKeyPlan? keys, out string? refused) =>
        Resized(doc, frames, scaleEvents, loaded, keys, out refused, true);

    /// <summary>
    /// The length change of <see cref="SetLength(TimelineDocument, int, bool, TimelineDocument?, MotionKeyPlan?, out string?)"/>; refused only when
    /// <paramref name="check"/>. Without <paramref name="putBack"/>, what the user can't move stays where it is back at the loaded length too.
    /// </summary>
    private static TimelineDocument Resized(TimelineDocument doc, int frames, bool scaleEvents, TimelineDocument? loaded, MotionKeyPlan? keys, out string? refused, bool check,
        bool putBack = true)
    {
        refused = null;
        var length = Math.Clamp(frames, TimelineDocument.MinLength, TimelineDocument.MaxLength);
        var old = doc.Length;
        if (length == old)
            return doc;
        if (check && old > 0 && (refused = CutEdits.KeysRefusal(doc, keys)) != null)
            return doc;
        var ratio = old > 0 ? (double)length / old : 1;
        var original = loaded == null ? null : Events(loaded).ToDictionary(ev => ev.Key, StringComparer.Ordinal);
        // A cut moved what the user can't, with the motion: back at the loaded length it stays where the cut put it.
        var restore = putBack && loaded != null && length == loaded.Length && !doc.Cut;
        var events = Events(doc).ToBuilder();
        for (var index = 0; index < events.Count; index++)
        {
            var ev = events[index];
            var start = ev.Start;
            var duration = ev.Duration;
            var look = ev.Look;
            if (scaleEvents && old > 0)
            {
                start = TimelineSnap.Round(ev.Start * ratio);
                if (ev.Start < old)
                    start = Math.Min(start, length - 1);
                start = Math.Clamp(start, 0, TimelineDocument.MaxFrames);
                if (duration is > 0 and <= TimelineDocument.MaxFrames && !TimelineDocument.OwnPace(ev))
                    duration = Math.Clamp(TimelineSnap.Round(ev.Duration * ratio), 1, TimelineDocument.MaxFrames);
                // An effect's stop is a length too.
                if (look is { Stop: { } stop })
                    look = look with { Stop = Math.Clamp(TimelineSnap.Round(stop * ratio), 1, TimelineDocument.MaxFrames) };
            }
            if (ev.Lane == TimelineLane.Motion && (original == null
                    ? doc.LastsWhole(ev.Duration)
                    : original.TryGetValue(ev.Key, out var motion) && loaded!.LastsWhole(motion.Duration)))
                duration = length;
            if (restore && original!.TryGetValue(ev.Key, out var before))
            {
                if (ev.Access == TimelineAccess.Locked)
                    (start, duration) = (before.Start, before.Duration);
                else if (ev.Access == TimelineAccess.Movable)
                    duration = before.Duration;
            }
            if (start != ev.Start || duration != ev.Duration || !ReferenceEquals(look, ev.Look))
                events[index] = ev with { Start = start, Duration = duration, Look = look };
        }
        var next = doc with { Length = length, Events = events.ToImmutable() };
        // Where a frame of the motion goes as it stretches; what started before the end still does.
        int Map(int frame) => TimelineSnap.Round(frame * ratio);
        int Inside(int frame) => frame < old ? Math.Min(Map(frame), length - 1) : Map(frame);
        if (scaleEvents && old > 0)
        {
            // A bending prop's own layers stretch as the character's do; its Motion keys layer has no plan here, so nothing of it is pinned.
            return PropMotions.MapLayers(next with { Motion = ScaledLayers(doc.Motion, old, length, keys) }, layers => ScaledLayers(layers, old, length, null));
        }
        // Bone layers that lasted to the end (a still pose, an idle) last to the new one, keys where they were. A match or a
        // close loop follows the end by itself. The Motion keys layer is part of the motion: it stretches with it, changes and values too.
        TimelineDocument Extended(TimelineDocument target, ImmutableArray<MotionLayer> layers, MotionKeyPlan? plan)
        {
            foreach (var layer in layers)
                if (MotionEdits.IsMotionKeys(layer) && old > 0)
                    target = MotionEdits.Replace(target, CutEdits.Retimed(layer, Map, Inside, out _, plan) with { End = length });
                else if (layer.End != length && layer.Start < length && !MotionEdits.IsAnchored(layer) && MotionEvaluator.ReachesEnd(layer, old))
                    target = MotionEdits.Replace(target, layer with { End = length });
            return target;
        }
        // A bending prop's own layers, each list standing in for the document's.
        var resized = next;
        return PropMotions.MapLayers(Extended(next, doc.Motion, keys), layers => Extended(resized with { Motion = layers }, layers, null).Motion);
    }

    /// <summary>
    /// <paramref name="from"/>, bone layers of a motion <paramref name="old"/> frames long, stretched with it to <paramref name="length"/> frames:
    /// start, end, fades, keys and weight points keep their place in it, and what started before the end still does. A fade keeps a frame
    /// at least; a layer that reached the end reaches the new one. An anchored layer stays as it is: it follows the end by itself. The Motion keys
    /// layer pins its valued found keys first through <paramref name="plan"/>. The same array when the length doesn't change.
    /// </summary>
    internal static ImmutableArray<MotionLayer> ScaledLayers(ImmutableArray<MotionLayer> from, int old, int length, MotionKeyPlan? plan = null)
    {
        if (old <= 0 || old == length)
            return from;
        var ratio = (double)length / old;
        int Map(int frame) => TimelineSnap.Round(frame * ratio);
        int Inside(int frame) => frame < old ? Math.Min(Map(frame), length - 1) : Map(frame);
        int Fade(int frames) => frames > 0 ? Math.Max(1, Map(frames)) : frames;
        var layers = from.ToBuilder();
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (MotionEdits.IsAnchored(layer))
                continue;
            // Retimed fits the fades into the new span.
            var scaled = CutEdits.Retimed(layer with { FadeIn = Fade(layer.FadeIn), FadeOut = Fade(layer.FadeOut) }, Map, Inside, out _, plan);
            // A layer may have ended a little past the old end: cut to the new one, its fades and weight points come inside with it.
            layers[i] = MotionEvaluator.ReachesEnd(layer, old) && scaled.Start < length
                ? CutEdits.Fit(scaled with { End = length }, scaled.Weights.Select(point => point.Frame > length ? point with { Frame = length } : point))
                : scaled;
        }
        return layers.ToImmutable();
    }

    /// <summary>Events that start at or after the end of the clip's motion. Vanilla has none.</summary>
    public static ImmutableArray<TimelineEvent> PastEnd(TimelineDocument doc) => [.. Events(doc).Where(ev => ev.Start >= doc.Length)];

    /// <summary>The frames the view scrolls over: the length, or up to the last start when events start past it.</summary>
    public static int Extent(TimelineDocument doc)
    {
        var extent = doc.Length;
        foreach (var ev in Events(doc))
            extent = Math.Max(extent, Math.Min(TimelineDocument.MaxFrames, ev.Start) + 1);
        return extent;
    }

    /// <summary>
    /// The expression library <paramref name="ev"/> plays its face or lip motion from: its own <see cref="TimelineEvent.Pack"/>
    /// (a face from another set, <see cref="MixedFaces"/>), else the timeline's (TMB TMPP); null for an event on another lane,
    /// one without a motion, or one of the motions the face always has loaded (<paramref name="resident"/>, by motion name).
    /// Without that list every face counts, so a library is never dropped while it might be needed.
    /// </summary>
    public static string? PackOf(TimelineDocument doc, TimelineEvent ev, IReadOnlySet<string>? resident) =>
        ev.Lane is TimelineLane.Expression or TimelineLane.LipSync && ev.LipsOf == null && ev.Path.Length > 0 && resident?.Contains(ev.Path) != true
            ? !string.IsNullOrEmpty(ev.Pack) ? ev.Pack : string.IsNullOrEmpty(doc.FacePack) ? null : doc.FacePack
            : null;

    /// <summary>
    /// The own length in frames a face or lip motion <paramref name="path"/> placed from library <paramref name="pack"/> plays:
    /// the one the library has as the collection loads it (<paramref name="packFrames"/>; a mod may make a game library's face
    /// move), else the picker row's <paramref name="rowFrames"/>, which comes from the game's own file.
    /// </summary>
    public static int PlacedFrames(string path, string? pack, Func<string, IReadOnlyDictionary<string, int>?> packFrames, int rowFrames) =>
        pack != null && packFrames(pack) is { } lengths && lengths.TryGetValue(path, out var frames) ? frames : rowFrames;

    /// <summary>The slowest and fastest a face's Speed goes, in percent.</summary>
    public const int MinSpeed = 10, MaxSpeed = 400;

    /// <summary>
    /// Whether <paramref name="ev"/> takes a Speed: a face with time control and a length whose motion moves
    /// (<see cref="TimelineDocument.Moves"/>), not kept on. A pose has no speed; a kept face loops at its own.
    /// </summary>
    public static bool TakesSpeed(TimelineEvent ev, IReadOnlyDictionary<string, int>? motionFrames) =>
        ev.Magic == "C010" && ev.Path.StartsWith("cfxf_", StringComparison.Ordinal) && ev.Duration > 0 && !TimelineDocument.OwnPace(ev) &&
        !TimelineDocument.Kept(ev) && TimelineDocument.Moves(ev, motionFrames) != null;

    /// <summary><paramref name="ev"/>'s speed in whole percent, 100 at its own speed.</summary>
    public static int SpeedPercent(TimelineEvent ev) => (int)MathF.Round((ev.Speed ?? 1) * 100);

    /// <summary><paramref name="ev"/> at <paramref name="percent"/> of its own speed, within <see cref="MinSpeed"/> to <see cref="MaxSpeed"/>; 100 stores none.</summary>
    public static TimelineEvent WithSpeed(TimelineEvent ev, int percent)
    {
        var clamped = Math.Clamp(percent, MinSpeed, MaxSpeed);
        return ev with { Speed = clamped == 100 ? null : clamped / 100f };
    }

    /// <summary>Whether <paramref name="ev"/> plays a face or lip motion from an expression library (<see cref="PackOf"/>).</summary>
    public static bool FromPack(TimelineDocument doc, TimelineEvent ev, IReadOnlySet<string>? resident) => PackOf(doc, ev, resident) != null;

    /// <summary>Whether <paramref name="ev"/> plays from a set other than the timeline's own (<see cref="TimelineEvent.Pack"/>).</summary>
    public static bool FromOtherPack(TimelineDocument doc, TimelineEvent ev, IReadOnlySet<string>? resident) =>
        PackOf(doc, ev, resident) is { } pack && !string.Equals(pack, doc.FacePack, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an event of <paramref name="doc"/>, other than <paramref name="except"/>, plays a motion from the timeline's own library.</summary>
    public static bool UsesPack(TimelineDocument doc, IReadOnlySet<string>? resident, string? except = null) =>
        !string.IsNullOrEmpty(doc.FacePack) && Events(doc).Any(ev => ev.Key != except &&
            string.Equals(PackOf(doc, ev, resident), doc.FacePack, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <paramref name="next"/>, an edit of <paramref name="before"/>, without its expression library once
    /// the edit took away the last face that played from it, so another library's faces can come in. A library the timeline
    /// never used keeps its place until replaced. Then the sets settle (<see cref="SettlePacks"/>).
    /// </summary>
    public static TimelineDocument ReleasePack(TimelineDocument before, TimelineDocument next, IReadOnlySet<string>? resident) =>
        SettlePacks(!string.IsNullOrEmpty(next.FacePack) && string.Equals(before.FacePack, next.FacePack, StringComparison.OrdinalIgnoreCase) &&
        UsesPack(before, resident) && !UsesPack(next, resident)
            ? next with { FacePack = null }
            : next, resident);

    /// <summary>
    /// Faces from several sets kept in order: an event names its own set only when it isn't the timeline's, and a timeline
    /// whose own set no face plays from (or that has none) takes the set of its first face that names one. The same
    /// instance when nothing changes.
    /// </summary>
    public static TimelineDocument SettlePacks(TimelineDocument doc, IReadOnlySet<string>? resident)
    {
        var events = Events(doc);
        if (!events.Any(ev => !string.IsNullOrEmpty(ev.Pack)))
            return doc;
        var facePack = doc.FacePack;
        if (string.IsNullOrEmpty(facePack) || !UsesPack(doc, resident))
            facePack = events.FirstOrDefault(ev => !string.IsNullOrEmpty(ev.Pack) && FromPack(doc, ev, resident))?.Pack ?? facePack;
        var builder = events.ToBuilder();
        var changed = false;
        for (var i = 0; i < builder.Count; i++)
            if (!string.IsNullOrEmpty(builder[i].Pack) && (string.Equals(builder[i].Pack, facePack, StringComparison.OrdinalIgnoreCase) ||
                                                           builder[i].Lane is not (TimelineLane.Expression or TimelineLane.LipSync)))
            {
                builder[i] = builder[i] with { Pack = null };
                changed = true;
            }
        if (!changed && string.Equals(facePack, doc.FacePack, StringComparison.Ordinal))
            return doc;
        return doc with { Events = changed ? builder.ToImmutable() : doc.Events, FacePack = facePack };
    }

    /// <summary>The timeline on <paramref name="pack"/> for all its faces: a set that holds them all (<see cref="TimelinePackChoice.Switches"/>).</summary>
    public static TimelineDocument SwitchPack(TimelineDocument doc, string pack) => doc with
    {
        FacePack = pack,
        Events = doc.Events.IsDefault || doc.Events.All(ev => ev.Pack == null) ? doc.Events : [.. doc.Events.Select(ev => ev.Pack == null ? ev : ev with { Pack = null })],
    };

    /// <summary>
    /// Appends <paramref name="events"/> with new "n" keys. Events sharing a group keep sharing one,
    /// new for this Add. A <paramref name="pack"/> (the expression library they need) becomes the
    /// timeline's when it has none, or one no face plays from (<see cref="UsesPack"/> with
    /// <paramref name="resident"/>); while another is in use, the faces keep their own set (<see cref="TimelineEvent.Pack"/>)
    /// and saving copies them all into one library (<see cref="MixedFaces"/>).
    /// Added events are never conditional: saving puts each on a new track without a condition, even
    /// a copy of a conditional one.
    /// </summary>
    public static TimelineDocument Add(TimelineDocument doc, IEnumerable<TimelineEvent> events, string? pack, out string? error,
        IReadOnlySet<string>? resident = null) =>
        Add(doc, events, pack, out _, out error, resident);

    public static TimelineDocument Add(TimelineDocument doc, IEnumerable<TimelineEvent> events, string? pack,
        out ImmutableArray<string> created, out string? error, IReadOnlySet<string>? resident = null)
    {
        created = [];
        error = null;
        var added = events.ToList();
        if (added.Count == 0)
            return doc;
        if (added.Any(ev => ev.Start < 0 || ev.Start > TimelineDocument.MaxFrames || ev.Duration < 0 && !TimelineDocument.Kept(ev)))
        {
            error = "The event is outside the timeline.";
            return doc;
        }
        var facePack = doc.FacePack;
        if (!string.IsNullOrEmpty(pack) && (string.IsNullOrEmpty(facePack) ||
                                            !string.Equals(facePack, pack, StringComparison.OrdinalIgnoreCase) && !UsesPack(doc, resident)))
            facePack = pack;
        // A face without a set of its own comes from pack; one from the timeline's set needs no set of its own.
        string? OwnPack(TimelineEvent ev) =>
            ev.Lane is not (TimelineLane.Expression or TimelineLane.LipSync) || ev.LipsOf != null || resident?.Contains(ev.Path) == true ? null
            : (string.IsNullOrEmpty(ev.Pack) ? pack : ev.Pack) is { Length: > 0 } own && !string.Equals(own, facePack, StringComparison.OrdinalIgnoreCase) ? own
            : null;

        var existing = Events(doc);
        var keys = existing.Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal);
        var groups = existing.Where(ev => ev.Group != null).Select(ev => ev.Group!).ToHashSet(StringComparer.Ordinal);
        var newGroups = new Dictionary<string, string>(StringComparer.Ordinal);
        var next = Math.Max(0, doc.NextKey);
        var builder = existing.ToBuilder();
        var names = ImmutableArray.CreateBuilder<string>(added.Count);
        foreach (var ev in added)
        {
            string key;
            do key = "n" + (next++).ToString(CultureInfo.InvariantCulture);
            while (!keys.Add(key));
            string? group = null;
            if (ev.Group != null && !newGroups.TryGetValue(ev.Group, out group))
            {
                group = "g" + key[1..];
                for (var suffix = 2; !groups.Add(group); suffix++)
                    group = "g" + key[1..] + "-" + suffix.ToString(CultureInfo.InvariantCulture);
                newGroups[ev.Group] = group;
            }
            // A copy of a loaded entry remembers it, so saving copies all of its bytes. Faces loop
            // only on an expression's timeline.
            builder.Add(ev with { Key = key, Group = group, Conditional = false, CloneOf = ev.Key.StartsWith('t') ? ev.Key : ev.CloneOf,
                Loop = ev.Loop && doc.Expression, Pack = OwnPack(ev) });
            names.Add(key);
        }
        created = names.MoveToImmutable();
        return SettlePacks(doc with { Events = builder.ToImmutable(), NextKey = next, FacePack = facePack }, resident);
    }

    /// <summary>
    /// Copies the Editable events in <paramref name="keys"/> <paramref name="offset"/> frames later,
    /// with new keys and groups. The offset is limited like a move so the copies start inside the timeline.
    /// A copy of a sound or effect follows its original (<see cref="TimelineCopies"/>).
    /// </summary>
    public static TimelineDocument Duplicate(TimelineDocument doc, IEnumerable<string> keys, int offset, out ImmutableArray<string> created)
    {
        var set = Set(keys);
        // Lips made from a sound go only with it, never as a copy; a stroke hit belongs to its layer.
        var sources = Events(doc).Where(ev => set.Contains(ev.Key) && CanEdit(ev) && ev.LipsOf == null && ev.HitsOf == null).ToList();
        if (sources.Count == 0)
        {
            created = [];
            return doc;
        }
        offset = ClampGroup(doc, sources.Min(ev => ev.Start), sources.Max(ev => ev.Start), offset);
        return Add(doc, sources.Select(ev => ev with { Start = ev.Start + offset, Follows = TimelineCopies.FollowsFor(ev) }), null, out created, out _);
    }

    /// <summary>Removes the Editable and Movable events in <paramref name="keys"/>. The expression library stays.</summary>
    public static TimelineDocument Delete(TimelineDocument doc, IEnumerable<string> keys)
    {
        var set = Set(keys);
        var events = Events(doc);
        var kept = events.Where(ev => !(set.Contains(ev.Key) && CanMove(ev))).ToImmutableArray();
        return kept.Length == events.Length ? doc : doc with { Events = kept };
    }

    /// <summary>
    /// Replaces the event with <paramref name="ev"/>'s key by <paramref name="ev"/>, as far as its access
    /// allows: an Editable event takes everything but its key, kind, lane and access; a Movable one
    /// only its start (a C043 its prop place too); a Locked one nothing. What the loader derives from the entry's kind and track
    /// (Resizable, LockReason, Conditional) is kept too, since saving checks it against the written
    /// file, and only a resizable event takes a new duration (at least one frame; an unchanged one is
    /// kept exactly). Starts stay inside the TMB's range. A motion at its own speed that gets time
    /// control and no new duration lasts what it played (<see cref="TimelineDocument.PlayedFrames"/>
    /// with <paramref name="motionFrames"/>), so it keeps playing the same. Only an effect keeps a
    /// look, and only while it keeps its file: a look is made for one effect's colours. A looping face
    /// that becomes one that can't loop (<see cref="CanLoop"/>), such as a pose, stops looping. Only a
    /// sound keeps a pin, and only while it plays the same sound of the same file. A prop from a mod keeps its source
    /// only while it keeps its model and body.
    /// </summary>
    public static TimelineDocument Replace(TimelineDocument doc, TimelineEvent ev, IReadOnlyDictionary<string, int>? motionFrames = null)
    {
        var index = IndexOf(doc, ev.Key);
        if (index < 0)
            return doc;
        var old = doc.Events[index];
        var start = Math.Clamp(ev.Start, 0, TimelineDocument.MaxFrames);
        var updated = old.Access switch
        {
            TimelineAccess.Editable => ev with
            {
                Key = old.Key, Magic = old.Magic, Lane = old.Lane, Access = old.Access, Start = old.HitsOf != null ? old.Start : start,
                Resizable = old.Resizable, LockReason = old.LockReason, Conditional = old.Conditional, CloneOf = old.CloneOf,
                Duration = !old.Resizable || ev.Duration == old.Duration ? old.Duration : Math.Max(1, ev.Duration),
                Values = ev.Values ?? old.Values,
                Look = old.Lane == TimelineLane.Effect && ev.Path == old.Path && ev.Look is { IsEmpty: false } look ? look : null,
                // A pin names an alternative of one sound of one file.
                Pin = old.Lane == TimelineLane.Sound && TimelineSoundKey.Of(ev) is { } key && key == TimelineSoundKey.Of(old) ? ev.Pin : null,
                Place = old.Lane == TimelineLane.Prop ? ev.Place : null,
                // A prop's source is the model and body it was picked as.
                Source = SameModel(old, ev) ? ev.Source : null,
                // Lips stay with the sound they were made from.
                LipsOf = old.LipsOf,
                MouthOpen = old.LipsOf != null && ev.MouthOpen is { } open ? LipSyncLinks.ClampMouthOpen(open) : null,
                Weights = old.LipsOf != null && ev.Weights is { IsDefaultOrEmpty: false } points ? points : null,
                // A stroke hit stays its layer's, where the layer put it.
                HitsOf = old.HitsOf,
            },
            // A summon weapon (C043) only moves, but takes a prop place like a C198.
            TimelineAccess.Movable => old with { Start = start, Place = old.Magic == "C043" ? ev.Place : old.Place },
            _ => old,
        };
        // Another face loops only when it moves too: a pose has no length to repeat.
        if (updated.Loop && updated.Path != old.Path && !CanLoop(doc, updated, motionFrames))
            updated = updated with { Loop = false };
        if (TimelineDocument.OwnPace(old) && old.Resizable && updated.Duration == old.Duration &&
            updated.Values.GetValueOrDefault(TmbEntrySchema.TimeControlField) != 0)
            updated = updated with { Duration = Math.Max(1, doc.PlayedFrames(old, motionFrames)) };
        return Same(old, updated) ? doc : doc with { Events = doc.Events.SetItem(index, updated) };
    }

    /// <summary>
    /// Keeps the face <paramref name="key"/> on, or stops keeping it. Kept, it gets time control and
    /// the endless length (<see cref="TimelineDocument.KeptDuration"/>), so the game shows it after the
    /// timeline ends until another face replaces it; a moving face (<paramref name="motionFrames"/>
    /// knows its length) on an expression's timeline loops (<see cref="TimelineDocument.Loops"/>).
    /// Keeping a kept moving face that doesn't loop yet makes it loop. No longer kept, a moving face
    /// lasts its own length, a pose holds until the next face or the end of the timeline.
    /// </summary>
    public static TimelineDocument Keep(TimelineDocument doc, string key, bool keep, IReadOnlyDictionary<string, int>? motionFrames = null)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || !TimelineDocument.CanKeep(doc.Events[index]))
            return doc;
        var ev = doc.Events[index];
        var loop = keep && CanLoop(doc, ev, motionFrames);
        if (keep == TimelineDocument.Kept(ev) && loop == ev.Loop)
            return doc;
        var values = (ev.Values ?? ImmutableDictionary<string, double>.Empty).SetItem(TmbEntrySchema.TimeControlField, 1);
        var duration = keep ? TimelineDocument.KeptDuration
            : TimelineDocument.Moves(ev, motionFrames) is { } own ? own
            : Math.Clamp(doc.HeldEnd(ev) - ev.Start, 1, TimelineDocument.MaxFrames);
        return doc with { Events = doc.Events.SetItem(index, ev with { Duration = duration, Values = values, Loop = loop }) };
    }

    /// <summary>
    /// Whether keeping <paramref name="ev"/> makes it loop: a moving face on an expression's timeline
    /// that starts early enough for a second play to fit, and long enough to need at most
    /// <see cref="TimelineDocument.MaxLoopCopies"/> copies.
    /// </summary>
    public static bool CanLoop(TimelineDocument doc, TimelineEvent ev, IReadOnlyDictionary<string, int>? motionFrames) =>
        doc.Expression && TimelineDocument.CanKeep(ev) && TimelineDocument.Moves(ev, motionFrames) is { } own &&
        TimelineDocument.LoopCopies(ev.Start, own) is >= 1 and <= TimelineDocument.MaxLoopCopies;

    /// <summary>
    /// The face <paramref name="key"/>, which shows on the first loop only (<see cref="TimelineDocument.FirstLoopOnly"/>), started on frame 1
    /// with its end where it was: the game then plays it on every pass (measured in game 2026-12-10). Its time control and speed stay; a
    /// save keeps a timed moving face's speed, so it starts its motion a frame later. Returns <paramref name="doc"/> for any other event.
    /// </summary>
    public static TimelineDocument StartOnFrameOne(TimelineDocument doc, string key, IReadOnlyDictionary<string, int>? motionFrames = null) =>
        Find(doc, key) is { } ev && doc.FirstLoopOnly(ev, true)
            ? Replace(doc, ev with { Start = 1, Duration = ev.Start + ev.Duration - 1 }, motionFrames)
            : doc;

    /// <summary>Whether <paramref name="ev"/> would loop (<see cref="CanLoop"/>) but is too short: it needs more than <see cref="TimelineDocument.MaxLoopCopies"/> copies.</summary>
    public static bool TooShortToLoop(TimelineDocument doc, TimelineEvent ev, IReadOnlyDictionary<string, int>? motionFrames) =>
        doc.Expression && TimelineDocument.CanKeep(ev) && TimelineDocument.Moves(ev, motionFrames) is { } own &&
        TimelineDocument.LoopCopies(ev.Start, own) > TimelineDocument.MaxLoopCopies;

    /// <summary>
    /// The expression library to place a face from, of the ones that hold it (<paramref name="packs"/>,
    /// its own first; empty when the face always has it loaded). A timeline loads only one, so while
    /// faces play from libraries (<see cref="FromPack"/>, other than <paramref name="except"/>, the
    /// event being given the face) it keeps the timeline's when that holds the face too, else switches to one that
    /// holds the face and all of them (<paramref name="motionPacks"/>: every library each motion is in;
    /// one it doesn't list, or doesn't list in a face's own, is only in that face's), the face's own first. When none does,
    /// the face keeps a set of its own (<see cref="TimelinePackChoice.Mixes"/>), one the timeline's faces already use first,
    /// and saving copies the faces into one library (<see cref="MixedFaces"/>).
    /// </summary>
    public static TimelinePackChoice ChoosePack(TimelineDocument doc, ImmutableArray<string> packs, IReadOnlySet<string>? resident,
        IReadOnlyDictionary<string, ImmutableArray<string>>? motionPacks, string? except = null)
    {
        var current = doc.FacePack;
        if (packs.IsDefaultOrEmpty)
            return new(null, false);
        if (!string.IsNullOrEmpty(current) && packs.Contains(current, StringComparer.OrdinalIgnoreCase))
            return new(current, false);
        var faces = Events(doc).Where(ev => ev.Key != except).Select(ev => (Face: ev.Path, Set: PackOf(doc, ev, resident)))
            .Where(f => f.Set != null).Distinct().ToList();
        if (faces.Count == 0)
            return new(packs[0], false);
        // The catalog knows the game's own libraries only. A face it doesn't list in its own
        // library plays from one it doesn't know, such as a mod's own with a vanilla face's name, so
        // that face stays where it is.
        bool Holds(string face, string set, string pack) => motionPacks != null && motionPacks.TryGetValue(face, out var sets) && !sets.IsDefault &&
            sets.Contains(set, StringComparer.OrdinalIgnoreCase)
            ? sets.Contains(pack, StringComparer.OrdinalIgnoreCase)
            : string.Equals(pack, set, StringComparison.OrdinalIgnoreCase);
        foreach (var pack in packs)
            if (faces.All(face => Holds(face.Face, face.Set!, pack)))
                return new(pack, true);
        return new(packs.FirstOrDefault(pack => faces.Any(f => string.Equals(f.Set, pack, StringComparison.OrdinalIgnoreCase))) ?? packs[0], false, true);
    }

    /// <summary>
    /// The face event Edit face was opened from (<paramref name="origin"/>) in <paramref name="doc"/>: the editable C010 face on the
    /// Expression lane with its key that still plays its motion, else one that plays that motion from the same start; null when none does.
    /// </summary>
    public static TimelineEvent? FindFaceEvent(TimelineDocument doc, FaceOrigin origin)
    {
        static bool Face(TimelineEvent ev) => ev.Magic == "C010" && ev.Lane == TimelineLane.Expression && ev.Access == TimelineAccess.Editable;
        var events = Events(doc);
        return events.FirstOrDefault(ev => ev.Key == origin.EventKey && Face(ev) && ev.Path == origin.Motion)
            ?? events.FirstOrDefault(ev => Face(ev) && ev.Path == origin.Motion && ev.Start == origin.Start);
    }

    /// <summary>
    /// <paramref name="doc"/> with the face event <paramref name="ev"/> playing <paramref name="motion"/> from the library that plays as
    /// <paramref name="pack"/>, at its own length: <paramref name="frames"/> long, without time control and not looping. The library comes
    /// with it as <see cref="TimelineEditor.ReplaceFace"/> takes one (<paramref name="choice"/>, <see cref="ChoosePack"/> for <paramref name="pack"/>).
    /// </summary>
    public static TimelineDocument UseLibraryFace(TimelineDocument doc, TimelineEvent ev, string motion, string pack, int frames,
        TimelinePackChoice choice, IReadOnlyDictionary<string, int>? motionFrames = null)
    {
        var used = ev with
        {
            Path = motion,
            Duration = Math.Clamp(frames, 1, TimelineDocument.MaxFrames),
            Values = (ev.Values ?? ImmutableDictionary<string, double>.Empty).SetItem(TmbEntrySchema.TimeControlField, 0),
            Loop = false,
        };
        var chosen = choice.Pack ?? pack;
        if (string.Equals(chosen, doc.FacePack, StringComparison.OrdinalIgnoreCase))
            return Replace(doc, used with { Pack = null }, motionFrames);
        var next = choice.Switches ? SwitchPack(doc, chosen) : choice.Mixes ? doc : doc with { FacePack = chosen };
        return Replace(next, used with { Pack = choice.Mixes ? chosen : null }, motionFrames);
    }

    /// <summary>The note after a face brought the timeline over to <paramref name="pack"/> (<see cref="TimelinePackChoice.Switches"/>).</summary>
    public static string PackSwitched(string pack) => $"Switched to the {pack} expressions, which have all these faces.";

    /// <summary>The note once a timeline's faces come from more than one set (<see cref="MixedFaces"/>).</summary>
    public static string PacksMixed(string library) => $"Faces come from multiple sets. Saving copies them into {library}.";

    /// <summary>
    /// Whether two documents are the same: their events by <see cref="Same(TimelineEvent, TimelineEvent)"/>,
    /// their sound edits by content (<see cref="TimelineSoundEdits.Same"/>), the rest as records.
    /// </summary>
    public static bool Same(TimelineDocument a, TimelineDocument b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a with { Events = b.Events, SoundEdits = b.SoundEdits } != b || !TimelineSoundEdits.Same(a.SoundEdits, b.SoundEdits))
            return false;
        var x = Events(a);
        var y = Events(b);
        if (x.Length != y.Length)
            return false;
        for (var i = 0; i < x.Length; i++)
            if (!Same(x[i], y[i]))
                return false;
        return true;
    }

    /// <summary>
    /// Field-by-field equality, comparing values by content rather than by dictionary instance. <see cref="TimelineEvent.Follows"/> is left
    /// out: only the editor knows it, and unlinking a copy changes nothing that plays.
    /// </summary>
    public static bool Same(TimelineEvent a, TimelineEvent b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Key != b.Key || a.Magic != b.Magic || a.Lane != b.Lane || a.Start != b.Start || a.Duration != b.Duration ||
            a.Resizable != b.Resizable || a.Path != b.Path || a.Access != b.Access || a.LockReason != b.LockReason ||
            a.Conditional != b.Conditional || a.Group != b.Group || a.CloneOf != b.CloneOf || a.Loop != b.Loop || !Equals(a.Look, b.Look) ||
            a.Pin != b.Pin || !Equals(a.Place, b.Place) || !SameSource(a.Source, b.Source) || a.Pack != b.Pack || a.LipsOf != b.LipsOf ||
            a.MouthOpen != b.MouthOpen || !LipWeights.Same(a.Weights, b.Weights) || a.HitsOf != b.HitsOf ||
            a.Speed != b.Speed)
            return false;
        if (ReferenceEquals(a.Values, b.Values))
            return true;
        if (a.Values is null || b.Values is null || a.Values.Count != b.Values.Count)
            return false;
        foreach (var (name, value) in a.Values)
            if (!b.Values.TryGetValue(name, out var other) || !value.Equals(other))
                return false;
        return true;
    }

    /// <summary> Prop sources are the same by their private body or slot and source model; their file maps are snapshots of those. </summary>
    private static bool SameSource(TimelinePropSource? a, TimelinePropSource? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Set == b.Set && a.Body == b.Body && a.SourceModel == b.SourceModel && Equals(a.Slot, b.Slot);

    /// <summary> Whether <paramref name="b"/> keeps <paramref name="a"/>'s Model and Body values. </summary>
    private static bool SameModel(TimelineEvent a, TimelineEvent b) =>
        b.Values is not { } values || a.Values is { } old &&
        values.GetValueOrDefault("Model") == old.GetValueOrDefault("Model") && values.GetValueOrDefault("Body") == old.GetValueOrDefault("Body");

    /// <summary>
    /// Sets the changes to the sound <paramref name="key"/>, or drops them with null, in one document
    /// change. Every event playing that sound whose pin names an alternative the new edit no longer
    /// has plays any again; dropping the edit keeps pins on the file's own alternatives only.
    /// Returns <paramref name="doc"/> itself when nothing changes.
    /// </summary>
    public static TimelineDocument SetSound(TimelineDocument doc, TimelineSoundKey key, TimelineSoundEdit? edit)
    {
        var current = doc.SoundEdits.TryGetValue(key, out var found) ? found : null;
        var edits = edit == null ? doc.SoundEdits.Remove(key) : doc.SoundEdits.Remove(key).Add(key, edit);
        var ids = edit?.Alternatives.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        bool Stale(string pin) => ids?.Contains(pin) == false || ids == null && !pin.StartsWith(TimelineSoundAlternative.OwnPrefix, StringComparison.Ordinal);
        var events = Events(doc);
        var unpinned = events.Select(ev => ev.Pin is { } pin && TimelineSoundKey.Of(ev) == key && Stale(pin) ? ev with { Pin = null } : ev).ToImmutableArray();
        var pinsChanged = !unpinned.SequenceEqual(events);
        if (Equals(current, edit) && !pinsChanged)
            return doc;
        return doc with { SoundEdits = edits, Events = pinsChanged ? unpinned : doc.Events };
    }

    /// <summary>A group offset that keeps starts from <paramref name="first"/> to <paramref name="last"/> in [0, Length - 1].</summary>
    private static int ClampGroup(TimelineDocument doc, int first, int last, int delta)
    {
        var low = Math.Min(0, -first);
        var high = Math.Max(0, Math.Min(doc.Length - 1, TimelineDocument.MaxFrames) - last);
        return Math.Clamp(delta, low, high);
    }

    private static ImmutableArray<TimelineEvent> Events(TimelineDocument doc) => doc.Events.IsDefault ? [] : doc.Events;

    private static IReadOnlySet<string> Set(IEnumerable<string> keys) =>
        keys as IReadOnlySet<string> ?? keys.ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Where a face comes from (<see cref="TimelineEdits.ChoosePack"/>): its expression library, null for
/// one always loaded; whether that replaces the library the timeline's faces play from; and whether the
/// face keeps it as a set of its own beside the timeline's (<see cref="TimelineEvent.Pack"/>).
/// </summary>
internal sealed record TimelinePackChoice(string? Pack, bool Switches, bool Mixes = false);

/// <summary>
/// The face event Edit face opened a face from: its key, the motion it played, its start in frames and its name as the timeline shows it.
/// </summary>
internal sealed record FaceOrigin(string EventKey, string Motion, int Start, string Label);

/// <summary>
/// A face saved into an expression library from a face session: its motion there, the pack the library plays as, its own length in frames,
/// the library's name, and whether the event Edit face came from (<see cref="FaceOrigin"/>) plays it now. <paramref name="Expression"/> and
/// <paramref name="ExpressionError"/> say how All races and Use for went (<see cref="Services.Animations.FaceCopyOutcome.Expression"/>), so Back's status says it too.
/// </summary>
internal sealed record LibraryFaceUse(string Motion, string Pack, int Frames, string LibraryName, bool OnEvent, string? Expression = null,
    string? ExpressionError = null);
