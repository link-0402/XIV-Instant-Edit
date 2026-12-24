using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What a cut took with it: the events it deleted and the bone layer keys it dropped; or, when the Motion keys layer stopped it,
/// why (<see cref="CutEdits.KeysRefusal"/>).
/// </summary>
internal readonly record struct CutRemoval(int Events, int Keys, string? Refused = null);

/// <summary>Why a repeat changed nothing when it otherwise would: the clip would pass 10 minutes, or the cut list its most parts.</summary>
internal enum CutLimit : byte
{
    None,
    Length,
    Parts,
}

/// <summary>
/// Cutting a timeline's motion like a video editor: cut a part in two, remove frames, trim a part's
/// edges, set the blends at joins and at the loop seam, play a blend in a part's place, and fix a loop that stalls. Removing frames
/// ripples: what played after them moves left, what started inside goes (a locked entry can't, so it
/// moves to the cut), and bone layers lose their keys inside. Frames are output frames, as the
/// timeline shows them; with a stretch they map to the motion's own frames, rounded to whole ones.
/// Each edit returns the same document when nothing changes, and never cuts an expression's timeline.
/// </summary>
internal static class CutEdits
{
    /// <summary>The document's cut list, or one that keeps its whole motion.</summary>
    public static MotionCuts CutsOf(TimelineDocument doc) => doc.Cuts ?? MotionCuts.WholeOf(doc.MotionLength);

    /// <summary>
    /// Cuts the part under output frame <paramref name="frame"/> in two there. The new join gets the default blend. Nothing changes
    /// at <see cref="MotionCuts.MaxParts"/>.
    /// </summary>
    public static TimelineDocument CutAt(TimelineDocument doc, int frame)
    {
        if (!doc.HasClip || doc.Length <= 0)
            return doc;
        var cuts = CutsOf(doc);
        if (cuts.Parts.Length >= MotionCuts.MaxParts)
            return doc;
        var at = CutFrame(doc, cuts, frame);
        var start = 0;
        for (var i = 0; i < cuts.Parts.Length; i++)
        {
            var part = cuts.Parts[i];
            if (at <= start)
                return doc;
            if (at < start + part.Frames)
            {
                // A blend part plays one blend from end to end: cutting it in two would make two next to each other.
                if (part.Blend)
                    return doc;
                var split = part.From + (at - start);
                return With(doc, cuts with
                {
                    Parts = cuts.Parts.SetItem(i, part with { To = split }).Insert(i + 1, part with { From = split }),
                    Joins = cuts.Joins.Insert(i, MotionJoin.ForCut),
                });
            }
            start += part.Frames;
        }
        return doc;
    }

    /// <summary>Removes output frames <paramref name="from"/> up to <paramref name="to"/> and ripples.</summary>
    public static TimelineDocument RemoveRange(TimelineDocument doc, int from, int to, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        if (!doc.HasClip || doc.Length <= 0)
            return doc;
        var cuts = CutsOf(doc);
        from = Math.Clamp(from, 0, doc.Length);
        to = Math.Clamp(to, 0, doc.Length);
        return Remove(doc, cuts, CutFrame(doc, cuts, from), CutFrame(doc, cuts, to), out removed, keys);
    }

    /// <summary>
    /// Keeps only output frames <paramref name="from"/> up to <paramref name="to"/> (either way round): what
    /// plays after them and before them goes, and ripples. Nothing changes when that would keep everything
    /// or leave under <see cref="TimelineDocument.MinLength"/> frames.
    /// </summary>
    public static TimelineDocument KeepRange(TimelineDocument doc, int from, int to, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        if (from > to)
            (from, to) = (to, from);
        from = Math.Clamp(from, 0, doc.Length);
        to = Math.Clamp(to, 0, doc.Length);
        if (!doc.HasClip || to - from < TimelineDocument.MinLength || from == 0 && to == doc.Length)
            return doc;
        // The end goes first, so the start's frames are still where the caller counted them.
        var next = doc;
        CutRemoval after = default, before = default;
        if (to < doc.Length)
        {
            next = RemoveRange(doc, to, doc.Length, out after, keys);
            if (ReferenceEquals(next, doc))
            {
                removed = after;
                return doc;
            }
        }
        if (from > 0)
        {
            var trimmed = RemoveRange(next, 0, from, out before, keys);
            if (ReferenceEquals(trimmed, next))
            {
                removed = before;
                return doc;
            }
            next = trimmed;
        }
        removed = new CutRemoval(after.Events + before.Events, after.Keys + before.Keys);
        return next;
    }

    /// <summary>
    /// Plays output frames <paramref name="from"/> up to <paramref name="to"/> again at output frame
    /// <paramref name="at"/> (<paramref name="to"/> or later), every part at its own speed, and ripples. A blend
    /// part at either edge of the range is left out, and <paramref name="at"/> inside a blend part means its start.
    /// With <paramref name="copy"/> the events and keys of the frames played again are copied along. Nothing
    /// changes for an empty range, one that is only a blend part, or a clip that would pass
    /// <see cref="TimelineDocument.MaxLength"/> or <see cref="MotionCuts.MaxParts"/>.
    /// </summary>
    public static TimelineDocument Repeat(TimelineDocument doc, int from, int to, int at, bool copy, out CutRemoval removed, MotionKeyPlan? keys = null) =>
        Repeat(doc, from, to, at, copy, out removed, out _, keys);

    /// <summary>
    /// <see cref="Repeat(TimelineDocument, int, int, int, bool, out CutRemoval)"/>, with <paramref name="limit"/> saying which limit
    /// stopped it when it changed nothing only because of one.
    /// </summary>
    public static TimelineDocument Repeat(TimelineDocument doc, int from, int to, int at, bool copy, out CutRemoval removed, out CutLimit limit,
        MotionKeyPlan? keys = null)
    {
        removed = default;
        limit = CutLimit.None;
        if (!doc.HasClip || doc.Length <= 0)
            return doc;
        var cuts = CutsOf(doc);
        from = Math.Clamp(from, 0, doc.Length);
        to = Math.Clamp(to, 0, doc.Length);
        at = Math.Clamp(at, to, doc.Length);
        return Repeat(doc, cuts, CutFrame(doc, cuts, from), CutFrame(doc, cuts, to), CutFrame(doc, cuts, at), copy, out removed, out limit, keys);
    }

    /// <summary>
    /// Plays part <paramref name="part"/> again right after itself, exactly its frames at its own speed, without copying events or keys,
    /// and ripples. Nothing changes for a blend part or a part that isn't there; <paramref name="limit"/> says which limit stopped it
    /// when it changed nothing only because the clip would pass <see cref="TimelineDocument.MaxLength"/> or <see cref="MotionCuts.MaxParts"/>.
    /// </summary>
    public static TimelineDocument RepeatPart(TimelineDocument doc, int part, out CutRemoval removed, out CutLimit limit, MotionKeyPlan? keys = null)
    {
        removed = default;
        limit = CutLimit.None;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length || cuts.Parts[part].Blend)
            return doc;
        var start = Start(cuts, part);
        var end = start + cuts.Parts[part].Frames;
        return Repeat(doc, cuts, start, end, end, false, out removed, out limit, keys);
    }

    /// <summary>The repeat of cut frames <paramref name="from"/> up to <paramref name="to"/> at cut frame <paramref name="insert"/>.</summary>
    private static TimelineDocument Repeat(TimelineDocument doc, MotionCuts cuts, int from, int to, int insert, bool copy, out CutRemoval removed, out CutLimit limit,
        MotionKeyPlan? keys)
    {
        removed = default;
        limit = CutLimit.None;
        var slices = Slices(cuts, from, to);
        if (slices.Count == 0)
            return doc;
        var length = LengthWith(doc, cuts, slices.Sum(s => s.Part.Frames * s.Part.Stretch));
        if (!Fits(doc, length))
        {
            limit = length > TimelineDocument.MaxLength ? CutLimit.Length : CutLimit.None;
            return doc;
        }
        var delta = (int)length - doc.Length;

        var parts = cuts.Parts;
        var joins = cuts.Joins;
        var index = parts.Length;
        var start = 0;
        var split = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (insert < start + part.Frames)
            {
                index = i;
                if (part.Blend)
                    insert = start;
                else if (insert > start)
                {
                    var at = part.From + (insert - start);
                    parts = parts.SetItem(i, part with { To = at }).Insert(i + 1, part with { From = at });
                    joins = joins.Insert(i, MotionJoin.ForCut);
                    index = i + 1;
                    split = true;
                }
                break;
            }
            start += part.Frames;
        }
        if (parts.Length + slices.Count > MotionCuts.MaxParts)
        {
            limit = CutLimit.Parts;
            return doc;
        }

        // Where the copied frames play now: a blend part left out moves these in from the range's edges.
        var (first, last) = (slices[0], slices[^1]);
        var copyFrom = Output(doc, cuts, Start(cuts, first.Index) + first.Part.From - cuts.Parts[first.Index].From);
        var copyTo = Output(doc, cuts, Start(cuts, last.Index) + last.Part.To - cuts.Parts[last.Index].From);
        var outAt = Output(doc, cuts, insert);

        // The jump back blends, joins inside the range stay, and where the next part carries on from the copy nothing jumps.
        // At a part boundary the join there keeps its blend, now after the copy.
        var added = new List<MotionJoin> { MotionJoin.ForCut };
        added.AddRange(SliceJoins(cuts, slices));
        if (index < parts.Length)
        {
            var next = parts[index];
            added.Add(!next.Blend && next.From == last.Part.To ? new MotionJoin(0, JoinPlacement.Centered, Clear: true) : split ? MotionJoin.ForCut : joins[index - 1]);
            joins = joins.RemoveAt(index - 1);
        }
        var repeated = cuts with
        {
            Parts = parts.InsertRange(index, slices.Select(s => s.Part)),
            Joins = joins.InsertRange(index - 1, added),
        };
        var rippled = Ripple(doc, outAt, delta, out removed, outAt == doc.Length, keys);
        if (ReferenceEquals(rippled, doc))
            return doc;
        var played = With(rippled, repeated);
        // Rounding can make the copy a frame longer than the frames it was given: what follows has moved only as far as those.
        return copy ? CopyFrames(played, copyFrom, Math.Min(copyTo, copyFrom + delta), outAt - copyFrom) : played;
    }

    /// <summary>
    /// Makes the clip <paramref name="frames"/> output frames long without changing its speed: longer plays its
    /// parts again from the start, whole as many times as fit and then the first frames of the rest, shorter cuts the end. Nothing
    /// changes at the same length or outside <see cref="TimelineDocument.MinLength"/> to <see cref="TimelineDocument.MaxLength"/>.
    /// </summary>
    public static TimelineDocument PlayOn(TimelineDocument doc, int frames, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        if (!doc.HasClip || doc.Length <= 0 || frames == doc.Length || frames < TimelineDocument.MinLength || frames > TimelineDocument.MaxLength)
            return doc;
        if (frames < doc.Length)
            return RemoveRange(doc, frames, doc.Length, out removed, keys);
        if (TooManyParts(doc, frames))
            return doc;
        var cuts = CutsOf(doc);
        var parts = cuts.Parts.ToBuilder();
        var joins = cuts.Joins.ToBuilder();
        var added = frames - doc.Length;
        for (var i = 0; i < added / doc.Length; i++)
        {
            parts.AddRange(cuts.Parts);
            joins.Add(MotionJoin.ForCut);
            joins.AddRange(cuts.Joins);
        }
        var rest = Slices(cuts, 0, CutFrame(doc, cuts, added % doc.Length));
        if (rest.Count > 0)
        {
            parts.AddRange(rest.Select(s => s.Part));
            joins.Add(MotionJoin.ForCut);
            joins.AddRange(SliceJoins(cuts, rest));
        }
        var rippled = Ripple(doc, doc.Length, added, out removed, true, keys);
        return ReferenceEquals(rippled, doc) ? doc : With(rippled, cuts with { Parts = parts.ToImmutable(), Joins = joins.ToImmutable() });
    }

    /// <summary>The most parts <see cref="PlayOn"/> makes, as any cut list holds (<see cref="MotionCuts.MaxParts"/>).</summary>
    public const int MaxPlayOnParts = MotionCuts.MaxParts;

    /// <summary>
    /// Whether playing the clip on to <paramref name="frames"/> would pass <see cref="MaxPlayOnParts"/>: a short clip played on to
    /// minutes. Counts the last copy as whole.
    /// </summary>
    public static bool TooManyParts(TimelineDocument doc, int frames) =>
        doc.Length > 0 && frames > doc.Length && (long)CutsOf(doc).Parts.Length * ((frames - doc.Length) / doc.Length + 2) > MaxPlayOnParts;

    /// <summary>
    /// Whether part <paramref name="part"/> can play again: a motion part of a clip that stays within <see cref="TimelineDocument.MaxLength"/>
    /// and <see cref="MotionCuts.MaxParts"/>.
    /// </summary>
    public static bool CanRepeat(TimelineDocument doc, int part)
    {
        var cuts = CutsOf(doc);
        return doc.HasClip && doc.Length > 0 && part >= 0 && part < cuts.Parts.Length && !cuts.Parts[part].Blend && cuts.Parts.Length < MotionCuts.MaxParts &&
               Fits(doc, LengthWith(doc, cuts, cuts.Parts[part].Frames * cuts.Parts[part].Stretch));
    }

    /// <summary>The whole length with <paramref name="added"/> more of the span, so every part keeps its speed, as <see cref="ResetPartSpeed"/> counts it.</summary>
    private static double LengthWith(TimelineDocument doc, MotionCuts cuts, double added) =>
        Math.Round(doc.Length * (cuts.Span + added) / cuts.Span, MidpointRounding.AwayFromZero);

    private static bool Fits(TimelineDocument doc, double length) => length > doc.Length && length <= TimelineDocument.MaxLength;

    /// <summary>
    /// The parts playing cut frames <paramref name="from"/> up to <paramref name="to"/>, sliced as <see cref="Remove"/> slices them, each with its
    /// part's index. A blend part needs a motion part on both sides, so one at either end is left out.
    /// </summary>
    private static List<(MotionPart Part, int Index)> Slices(MotionCuts cuts, int from, int to)
    {
        var slices = new List<(MotionPart Part, int Index)>();
        var start = 0;
        for (var i = 0; i < cuts.Parts.Length; i++)
        {
            var part = cuts.Parts[i];
            var end = start + part.Frames;
            if (end > from && start < to)
                slices.Add((part with { From = part.From + Math.Max(from - start, 0), To = part.From + Math.Min(to, end) - start }, i));
            start = end;
        }
        if (slices.Count > 0 && slices[^1].Part.Blend)
            slices.RemoveAt(slices.Count - 1);
        if (slices.Count > 0 && slices[0].Part.Blend)
            slices.RemoveAt(0);
        return slices;
    }

    /// <summary>The joins between consecutive <see cref="Slices"/>, as they were between their parts.</summary>
    private static IEnumerable<MotionJoin> SliceJoins(MotionCuts cuts, List<(MotionPart Part, int Index)> slices) =>
        slices.Skip(1).Select((s, k) => cuts.Joins[slices[k].Index]);

    /// <summary>
    /// Copies what plays in output frames <paramref name="from"/> up to <paramref name="to"/> on by <paramref name="offset"/>: the events
    /// <see cref="TimelineEdits.Duplicate"/> can copy, a sound with the lips made from it, and the keys of keyed bone layers. A layer wholly inside is duplicated;
    /// others take the keys and grow to cover them, as far as <see cref="MotionEvaluator.MaxKeys"/> allows. A key copied onto a frame
    /// that has one (the Motion keys layer keeps a key whose source plays before the frames copied in on a frame past them) merges into
    /// it, the key there winning.
    /// </summary>
    private static TimelineDocument CopyFrames(TimelineDocument doc, int from, int to, int offset)
    {
        // The events Duplicate copies, so each copy stands at its original's place in the list.
        var sources = doc.Events.Where(ev => ev.Start >= from && ev.Start < to && TimelineEdits.CanEdit(ev) && ev.LipsOf == null && ev.HitsOf == null)
            .Select(ev => ev.Key).ToList();
        doc = TimelineEdits.Duplicate(doc, sources, offset, out var created);
        for (var i = 0; i < created.Length; i++)
            doc = LipSyncLinks.CopyLips(doc, sources[i], created[i]);
        doc = CopyLayerFrames(doc, from, to, offset);
        // A bending prop's layers copy as the character's do, its list standing in for the document's; the keys a copy takes stay unique.
        foreach (var (set, entry) in doc.PropMotion)
        {
            var copied = CopyLayerFrames(doc with { Motion = entry.Layers }, from, to, offset);
            if (copied.Motion != entry.Layers)
                doc = PropMotions.With(doc, set, entry with { Layers = copied.Motion }) with { NextMotionKey = copied.NextMotionKey };
        }
        return doc;
    }

    /// <summary>The bone layers' part of <see cref="CopyFrames"/>, on <paramref name="doc"/>'s <see cref="TimelineDocument.Motion"/>.</summary>
    private static TimelineDocument CopyLayerFrames(TimelineDocument doc, int from, int to, int offset)
    {
        foreach (var layer in doc.Motion)
        {
            if (!Keyed(layer.Kind))
                continue;
            var keys = layer.Keys.Where(k => k.Frame >= from && k.Frame < to).ToList();
            if (keys.Count == 0)
                continue;
            if (layer.Start >= from && layer.End <= to)
            {
                doc = MotionEdits.Duplicate(doc, layer.Key, out var created);
                doc = MotionEdits.Move(doc, created, offset);
                continue;
            }
            keys = keys.Take(MotionEvaluator.MaxKeys - layer.Keys.Length).Select(k => k with { Frame = k.Frame + offset }).ToList();
            if (keys.Count == 0)
                continue;
            doc = doc with
            {
                Motion = doc.Motion.Replace(layer, layer with
                {
                    End = Math.Max(layer.End, keys[^1].Frame + 1),
                    Keys = [.. Merged(layer.Keys, keys)],
                }),
            };
        }
        return doc;
    }

    /// <summary><paramref name="keys"/> with <paramref name="copies"/> in frame order, a copy onto a frame with a key merged into it, the key there winning.</summary>
    private static IEnumerable<MotionKey> Merged(ImmutableArray<MotionKey> keys, List<MotionKey> copies)
    {
        var merged = new SortedDictionary<int, MotionKey>(keys.ToDictionary(k => k.Frame));
        foreach (var copy in copies)
            merged[copy.Frame] = merged.TryGetValue(copy.Frame, out var there) ? Merge(copy, there) : copy;
        return merged.Values;
    }

    /// <summary>Removes part <paramref name="part"/> and ripples.</summary>
    public static TimelineDocument RemovePart(TimelineDocument doc, int part, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length)
            return doc;
        var start = Start(cuts, part);
        return Remove(doc, cuts, start, start + cuts.Parts[part].Frames, out removed, keys);
    }

    /// <summary>
    /// Makes part <paramref name="part"/> play a blend from the part before it into the part after it
    /// (<paramref name="blend"/>), a natural one, or its own motion again. Its frames and the length stay, unless a blend
    /// longer than the source frames between its neighbours goes back: it gives up the frames that don't
    /// fit, and what follows moves up. Only a part <see cref="CanBlend"/> allows becomes one.
    /// </summary>
    public static TimelineDocument SetBlend(TimelineDocument doc, int part, bool blend, MotionKeyPlan? keys = null) => SetBlend(doc, part, blend, out _, keys);

    /// <summary><see cref="SetBlend(TimelineDocument, int, bool, MotionKeyPlan?)"/>, with what the frames that go took or why it was refused in <paramref name="removed"/>.</summary>
    public static TimelineDocument SetBlend(TimelineDocument doc, int part, bool blend, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || part < 0 || part >= cuts.Parts.Length || cuts.Parts[part].Blend == blend || blend && !CanBlend(cuts, part))
            return doc;
        if (!blend)
        {
            var room = InOrder(cuts.Parts[part - 1], cuts.Parts[part + 1]) ? cuts.Parts[part + 1].From - cuts.Parts[part - 1].To : 0;
            if (room <= 0)
                return RemovePart(doc, part, out removed, keys);
            if (cuts.Parts[part].Frames > room)
            {
                var fitted = Resize(doc, cuts, part, false, room - cuts.Parts[part].Frames, out removed, keys);
                if (ReferenceEquals(fitted, doc))
                    return doc;
                (doc, cuts) = (fitted, CutsOf(fitted));
            }
        }
        var p = cuts.Parts[part];
        // A blend's frames are only a count: back as motion they must lie between its neighbours' source frames.
        if (!blend)
        {
            var from = Math.Clamp(p.From, cuts.Parts[part - 1].To, cuts.Parts[part + 1].From - p.Frames);
            p = p with { From = from, To = from + p.Frames };
        }
        // A blend plays at normal speed: it takes as many frames as the stretched part played, so the length stays.
        if (blend && p.Stretch != 1)
            p = p with { To = p.From + Math.Clamp((int)Math.Round(p.Frames * p.Stretch, MidpointRounding.AwayFromZero), 1, TimelineDocument.MaxLength), Stretch = 1 };
        return With(doc, cuts with { Parts = cuts.Parts.SetItem(part, p with { Blend = blend, Natural = blend, First = FirstStep.Auto }) });
    }

    /// <summary>
    /// Makes blend part <paramref name="part"/> move as a person would (<paramref name="natural"/>), stepping with <paramref name="first"/>
    /// first, or glide from pose to pose. Its length stays.
    /// </summary>
    public static TimelineDocument SetTransition(TimelineDocument doc, int part, bool natural, FirstStep first)
    {
        var cuts = CutsOf(doc);
        if (!doc.HasClip || part < 0 || part >= cuts.Parts.Length || !cuts.Parts[part].Blend)
            return doc;
        var changed = cuts.Parts[part] with { Natural = natural, First = natural ? first : FirstStep.Auto };
        return changed == cuts.Parts[part] ? doc : With(doc, cuts with { Parts = cuts.Parts.SetItem(part, changed) });
    }

    /// <summary>
    /// Makes blend part <paramref name="part"/> <paramref name="frames"/> output frames long, at least one,
    /// growing or shrinking at its end; what follows moves with it and the length changes as much. A stretched clip only has the lengths
    /// its cut frames make: the nearest, or with <paramref name="atLeast"/> the next that isn't shorter.
    /// </summary>
    public static TimelineDocument SetBlendLength(TimelineDocument doc, int part, int frames, out CutRemoval removed, MotionKeyPlan? keys = null, bool atLeast = false)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length || !cuts.Parts[part].Blend)
            return doc;
        var exact = ToSource(cuts, part, doc.Length, frames);
        var target = Math.Max(1, (int)(atLeast ? Math.Ceiling(exact - 1e-6) : Math.Round(exact, MidpointRounding.AwayFromZero)));
        return Resize(doc, cuts, part, false, target - cuts.Parts[part].Frames, out removed, keys);
    }

    /// <summary>
    /// Moves motion part <paramref name="part"/> <paramref name="delta"/> output frames right, left when negative, by the blend part
    /// before it: right inserts one (its join to the part before keeps its blend) or makes it longer, left makes it shorter, and at
    /// no frames it goes. What starts at the part or later moves with it, and the length changes as much, up to
    /// <see cref="TimelineDocument.MaxLength"/>. The first part, a blend part, a left move without a blend before the part and an
    /// insert at <see cref="MotionCuts.MaxParts"/> change nothing.
    /// </summary>
    public static TimelineDocument MovePart(TimelineDocument doc, int part, int delta, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part <= 0 || part >= cuts.Parts.Length || cuts.Parts[part].Blend)
            return doc;
        delta = Math.Min(delta, TimelineDocument.MaxLength - doc.Length);
        // A blend plays at normal speed: its frames are cut frames at the clip's even stretch only. The drag itself converts, not the
        // blend's rounded shown length, so a drag back to its start changes nothing, as StretchPart does.
        var change = (int)Math.Round(delta * cuts.Span / doc.Length, MidpointRounding.AwayFromZero);
        if (cuts.Parts[part - 1].Blend)
        {
            if (change == 0)
                return doc;
            return cuts.Parts[part - 1].Frames + change <= 0
                ? RemovePart(doc, part - 1, out removed, keys)
                : Resize(doc, cuts, part - 1, false, change, out removed, keys);
        }
        if (delta <= 0 || cuts.Parts.Length >= MotionCuts.MaxParts)
            return doc;
        var count = Math.Max(1, change);
        var from = cuts.Parts[part - 1].To;
        var opened = cuts with
        {
            Parts = cuts.Parts.Insert(part, new MotionPart(from, from + count, Blend: true, Natural: true)),
            Joins = cuts.Joins.Insert(part, MotionJoin.ForCut),
        };
        var outFrames = Math.Max(1, (int)Math.Round(count * (double)doc.Length / cuts.Span, MidpointRounding.AwayFromZero));
        var rippled = Ripple(doc, Output(doc, cuts, Start(cuts, part)), outFrames, out removed, keys: keys);
        return ReferenceEquals(rippled, doc) ? doc : With(rippled, opened);
    }

    /// <summary>
    /// Makes part <paramref name="part"/> play over <paramref name="frames"/> output frames by changing its
    /// stretch, within <see cref="MotionPart.MinStretch"/> to <see cref="MotionPart.MaxStretch"/> and the
    /// clip's length limits. Every other part keeps its speed; the length changes by the difference. What
    /// starts inside the part stretches with it, what follows moves; keys a squeeze puts on one frame merge,
    /// counted in <paramref name="removed"/>. A blend part has no speed.
    /// </summary>
    public static TimelineDocument SetPartLength(TimelineDocument doc, int part, int frames, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        var cuts = CutsOf(doc);
        var length = doc.Length > 0 && part >= 0 && part < cuts.Parts.Length ? cuts.PartEnd(part, doc.Length) - cuts.PartStart(part, doc.Length) : 0;
        // From the length the field shows, so a part of a half-frame length shows the number typed.
        return StretchBy(doc, part, frames - TimelineSnap.Round(length), out removed, keys);
    }

    /// <summary>
    /// Makes part <paramref name="part"/> play <paramref name="delta"/> output frames longer, shorter when
    /// negative, as <see cref="SetPartLength"/> does. A drag of its end uses this, so a part whose output
    /// length is a fraction never changes on a drag that hasn't moved.
    /// </summary>
    public static TimelineDocument StretchPart(TimelineDocument doc, int part, int delta, out CutRemoval removed, MotionKeyPlan? keys = null) =>
        StretchBy(doc, part, delta, out removed, keys);

    /// <summary>The stretch edit of <see cref="SetPartLength"/> and <see cref="StretchPart"/>, by <paramref name="wanted"/> output frames before the clamps.</summary>
    private static TimelineDocument StretchBy(TimelineDocument doc, int part, int wanted, out CutRemoval removed, MotionKeyPlan? keys)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length || cuts.Parts[part].Blend)
            return doc;
        var p = cuts.Parts[part];
        double from = cuts.PartStart(part, doc.Length), to = cuts.PartEnd(part, doc.Length);
        // The stretch S + D * Span / (Length * F) stays in range for D within these, rounded inward.
        var low = Math.Max((int)Math.Ceiling((MotionPart.MinStretch - p.Stretch) * doc.Length * p.Frames / cuts.Span - Tolerance),
            TimelineDocument.MinLength - doc.Length);
        var high = Math.Min((int)Math.Floor((MotionPart.MaxStretch - p.Stretch) * doc.Length * p.Frames / cuts.Span + Tolerance),
            TimelineDocument.MaxLength - doc.Length);
        if (low > high)
            return doc;
        var delta = Math.Clamp(wanted, low, high);
        if (delta == 0)
            return doc;
        var stretch = Snap(p.Stretch + delta * cuts.Span / ((double)doc.Length * p.Frames));
        var retimed = Retime(doc, from, to, delta, out var merged, keys, out var refused);
        if (ReferenceEquals(retimed, doc))
        {
            removed = new CutRemoval(0, 0, refused);
            return doc;
        }
        removed = new CutRemoval(0, merged);
        return With(retimed, cuts with { Parts = cuts.Parts.SetItem(part, p with { Stretch = stretch }) });
    }

    /// <summary>
    /// Plays part <paramref name="part"/> at normal speed again: its stretch exactly 1, and the length
    /// <c>round(Length * Span' / Span)</c> so the clip's even stretch stays, within the clip's length limits.
    /// What starts inside the part scales with it and what follows moves, as <see cref="SetPartLength"/> does;
    /// keys a squeeze puts on one frame merge, counted in <paramref name="removed"/>. A blend part, a part
    /// already at normal speed and an expression's are left alone.
    /// </summary>
    public static TimelineDocument ResetPartSpeed(TimelineDocument doc, int part, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length || cuts.Parts[part].Blend || cuts.Parts[part].Stretch == 1)
            return doc;
        var normal = cuts with { Parts = cuts.Parts.SetItem(part, cuts.Parts[part] with { Stretch = 1 }) };
        var length = Math.Clamp((int)Math.Round(doc.Length * normal.Span / cuts.Span, MidpointRounding.AwayFromZero),
            TimelineDocument.MinLength, TimelineDocument.MaxLength);
        var delta = length - doc.Length;
        var retimed = doc;
        if (delta != 0)
        {
            retimed = Retime(doc, cuts.PartStart(part, doc.Length), cuts.PartEnd(part, doc.Length), delta, out var merged, keys, out var refused);
            if (ReferenceEquals(retimed, doc))
            {
                removed = new CutRemoval(0, 0, refused);
                return doc;
            }
            removed = new CutRemoval(0, merged);
        }
        return With(retimed, normal);
    }

    /// <summary>How far a stretch or a frame bound may drift in floating point and still count as its exact value.</summary>
    private const double Tolerance = 1e-9;

    /// <summary>A new stretch held in range, exactly at a limit or at normal speed when float drift left it a hair off.</summary>
    private static double Snap(double stretch)
    {
        stretch = Math.Clamp(stretch, MotionPart.MinStretch, MotionPart.MaxStretch);
        foreach (var exact in (ReadOnlySpan<double>)[MotionPart.MinStretch, 1, MotionPart.MaxStretch])
            if (Math.Abs(stretch - exact) < Tolerance)
                return exact;
        return stretch;
    }

    /// <summary>
    /// The source frames the loop seam runs over, from the first part's start to the last part's end; null when the last
    /// part plays frames again or that range is empty, so the seam is measured on the cut output.
    /// </summary>
    public static (int From, int To)? SeamSourceRange(MotionCuts cuts) =>
        cuts.Parts[0].From < cuts.Parts[^1].To && !cuts.Repeats(cuts.Parts.Length - 1) ? (cuts.Parts[0].From, cuts.Parts[^1].To) : null;

    /// <summary>
    /// Where the ruler marks frames cut out, in output frames of a clip <paramref name="length"/> long, and how many: a trimmed
    /// start, each join that skips frames (a join going back plays frames again and skips none), and a trimmed end.
    /// </summary>
    public static IEnumerable<(double At, int Frames)> RemovedMarks(MotionCuts cuts, int length)
    {
        var marks = new List<(double At, int Frames)> { (0, cuts.Parts[0].From) };
        // Frames played earlier aren't removed: a join skips only those past every motion part before it. A join beside a blend counts from its neighbour.
        var reached = 0;
        for (var j = 0; j < cuts.Joins.Length; j++)
        {
            if (!cuts.Parts[j].Blend)
                reached = Math.Max(reached, cuts.Parts[j].To);
            var before = cuts.Parts[j].Blend || cuts.Parts[j + 1].Blend ? cuts.Parts[j].To : reached;
            marks.Add((cuts.PartEnd(j, length), cuts.Parts[j + 1].From - before));
        }
        if (TimelineSoundCuts.EndTrimmed(cuts))
            marks.Add((length, cuts.Source - cuts.Parts.Where(p => !p.Blend).Max(p => p.To)));
        return marks.Where(m => m.Frames > 0);
    }

    /// <summary>Whether part <paramref name="part"/> can become a blend part: it has a part on both sides, neither of them one.</summary>
    public static bool CanBlend(MotionCuts cuts, int part) =>
        part > 0 && part < cuts.Parts.Length - 1 && !cuts.Parts[part - 1].Blend && !cuts.Parts[part + 1].Blend;

    /// <summary>Whether <paramref name="after"/> starts where or after <paramref name="before"/> ends in the source, rather than going back to play frames again.</summary>
    private static bool InOrder(MotionPart before, MotionPart after) => before.To <= after.From;

    /// <summary>Whether the motion carries on from <paramref name="before"/> into <paramref name="after"/>: two motion parts, the second starting where the first ends.</summary>
    private static bool Continues(MotionPart before, MotionPart after) => !before.Blend && !after.Blend && before.To == after.From;

    /// <summary>Whether a layer of <paramref name="kind"/> plays keys, rather than working out its motion as it goes.</summary>
    private static bool Keyed(MotionLayerKind kind) => kind is MotionLayerKind.Offset or MotionLayerKind.Pose or MotionLayerKind.LookAt;

    /// <summary>
    /// Moves one edge of part <paramref name="part"/> by <paramref name="delta"/> output frames, right when
    /// positive. It can go back into removed frames up to the neighbouring part, which it then joins
    /// again, and never past the part's other edge; a neighbour that isn't <see cref="InOrder"/> doesn't
    /// limit it, so it can go on to the source's start or end. Frames it takes away ripple out; frames it brings
    /// back push what follows to the right. A blend part's own edges make the blend longer or shorter, and
    /// what follows moves. A neighbour's edge at a blend part rolls instead: the one part grows as much
    /// as the other shrinks, both keep a frame, and the length stays.
    /// </summary>
    public static TimelineDocument TrimPart(TimelineDocument doc, int part, bool left, int delta, out CutRemoval removed, MotionKeyPlan? keys = null)
    {
        removed = default;
        var cuts = CutsOf(doc);
        if (!doc.HasClip || doc.Length <= 0 || part < 0 || part >= cuts.Parts.Length || delta == 0)
            return doc;
        var frames = (int)Math.Round(ToSource(cuts, part, doc.Length, delta), MidpointRounding.AwayFromZero);
        var p = cuts.Parts[part];
        if (p.Blend)
            return Resize(doc, cuts, part, left, left ? -frames : frames, out removed, keys);
        var other = left ? part - 1 : part + 1;
        if (other >= 0 && other < cuts.Parts.Length && cuts.Parts[other].Blend)
            return Roll(doc, cuts, Math.Min(part, other), frames);
        var start = Start(cuts, part);
        if (left)
        {
            var ordered = part > 0 && InOrder(cuts.Parts[part - 1], p);
            var from = Math.Clamp(p.From + frames, ordered ? cuts.Parts[part - 1].To : 0, p.To - 1);
            frames = from - p.From;
            if (frames > 0)
                return Remove(doc, cuts, start, start + frames, out removed, keys);
            if (frames == 0)
                return doc;
            var parts = cuts.Parts.SetItem(part, p with { From = from });
            var joins = cuts.Joins;
            // Back to the part before at the same speed: the two are one again.
            if (ordered && cuts.Parts[part - 1].To == from && cuts.Parts[part - 1].Stretch == p.Stretch)
            {
                parts = parts.SetItem(part - 1, cuts.Parts[part - 1] with { To = p.To }).RemoveAt(part);
                joins = joins.RemoveAt(part - 1);
            }
            return Insert(doc, cuts, cuts with { Parts = parts, Joins = joins }, start, -frames, part, out removed, keys);
        }
        else
        {
            var ordered = part < cuts.Parts.Length - 1 && InOrder(p, cuts.Parts[part + 1]);
            var to = Math.Clamp(p.To + frames, p.From + 1, ordered ? cuts.Parts[part + 1].From : cuts.Source);
            frames = to - p.To;
            var end = start + p.Frames;
            if (frames < 0)
                return Remove(doc, cuts, end + frames, end, out removed, keys);
            if (frames == 0)
                return doc;
            var parts = cuts.Parts.SetItem(part, p with { To = to });
            var joins = cuts.Joins;
            if (ordered && cuts.Parts[part + 1].From == to && cuts.Parts[part + 1].Stretch == p.Stretch)
            {
                parts = parts.SetItem(part, p with { To = cuts.Parts[part + 1].To }).RemoveAt(part + 1);
                joins = joins.RemoveAt(part);
            }
            return Insert(doc, cuts, cuts with { Parts = parts, Joins = joins }, end, frames, part, out removed, keys);
        }
    }

    /// <summary>Sets join <paramref name="join"/>'s blend, its length clamped to 0 to <see cref="MotionJoin.MaxFrames"/>.</summary>
    public static TimelineDocument SetJoin(TimelineDocument doc, int join, MotionJoin value)
    {
        var cuts = CutsOf(doc);
        if (!doc.HasClip || join < 0 || join >= cuts.Joins.Length)
            return doc;
        var clamped = Clamp(value)!;
        return clamped == cuts.Joins[join] ? doc : With(doc, cuts with { Joins = cuts.Joins.SetItem(join, clamped) });
    }

    /// <summary>Sets the loop seam's blend, clamped as a join's is; null removes it.</summary>
    public static TimelineDocument SetSeam(TimelineDocument doc, MotionJoin? seam)
    {
        var cuts = CutsOf(doc);
        if (!doc.HasClip)
            return doc;
        seam = Clamp(seam);
        return seam == cuts.Seam ? doc : With(doc, cuts with { Seam = seam });
    }

    /// <summary>
    /// Sets over how many frames the loop's seam eases, clamped to 0 to <see cref="MotionJoin.MaxFrames"/>
    /// (0 removes it), and on which side: the end when <paramref name="atEnd"/>, the start when not, the
    /// side it has when null.
    /// </summary>
    public static TimelineDocument SetEase(TimelineDocument doc, int frames, bool? atEnd = null)
    {
        var cuts = CutsOf(doc);
        if (!doc.HasClip)
            return doc;
        frames = Math.Clamp(frames, 0, MotionJoin.MaxFrames);
        var end = atEnd ?? cuts.EaseEnd;
        return frames == cuts.Ease && end == cuts.EaseEnd ? doc : With(doc, cuts with { Ease = frames, EaseEnd = end });
    }

    /// <summary>
    /// Moves events and bone layers for <paramref name="delta"/> output frames that go (negative: from
    /// <paramref name="at"/> up to <paramref name="at"/> - <paramref name="delta"/>) or come (positive, at
    /// <paramref name="at"/>), and the length with them. With <paramref name="playOn"/> the frames that come play the motion on past its end,
    /// so a layer without keys lasting to the end lasts to the new end. The cut list is left as it is. <paramref name="at"/> and the frames
    /// that go or come are frames of the motion the Motion keys layer plays: its changes and values move by what their sources do, through
    /// <paramref name="keys"/>, its plan (<see cref="TimelineEditor.KeyPlan"/>). Refused, the same document with the reason in
    /// <paramref name="removed"/>, when the layer can't follow (<see cref="KeysRefusal"/>).
    /// </summary>
    public static TimelineDocument Ripple(TimelineDocument doc, int at, int delta, out CutRemoval removed, bool playOn = false, MotionKeyPlan? keys = null)
    {
        removed = default;
        var length = doc.Length + delta;
        if (delta == 0 || !doc.HasClip || length < TimelineDocument.MinLength || length > TimelineDocument.MaxLength)
            return doc;
        if (KeysRefusal(doc, keys) is { } refused)
        {
            removed = new CutRemoval(0, 0, refused);
            return doc;
        }
        var events = (doc.Events.IsDefault ? [] : doc.Events).ToBuilder();
        int deletedEvents = 0, droppedKeys = 0;
        if (delta < 0)
        {
            int y = at, z = at - delta, gap = z - y;
            for (var i = events.Count - 1; i >= 0; i--)
            {
                var ev = events[i];
                var start = ev.Start;
                if (start >= y && start < z)
                {
                    if (ev.Access != TimelineAccess.Locked)
                    {
                        events.RemoveAt(i);
                        deletedEvents++;
                        continue;
                    }
                    start = Math.Min(y, length - 1);
                }
                else if (start >= z)
                    start -= gap;
                var duration = ev.Duration;
                if (ev.Lane == TimelineLane.Motion && doc.LastsWhole(ev.Duration))
                    duration = length;
                else if (ev.Resizable && ev.Duration is > 0 and <= TimelineDocument.MaxFrames && ev.Start < y && TimelineEdits.End(ev) > y)
                    duration = Math.Max(1, ev.Duration - (Math.Min(TimelineEdits.End(ev), z) - y));
                if (start != ev.Start || duration != ev.Duration)
                    events[i] = ev with { Start = start, Duration = duration };
            }
        }
        else
        {
            for (var i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var start = ev.Start >= at ? Math.Min(ev.Start + delta, TimelineDocument.MaxFrames) : ev.Start;
                var duration = ev.Lane == TimelineLane.Motion && doc.LastsWhole(ev.Duration) ? length : ev.Duration;
                if (start != ev.Start || duration != ev.Duration)
                    events[i] = ev with { Start = start, Duration = duration };
            }
        }
        // A bending prop's own layers go through what the character's do. Its Motion keys layer has no plan here: its changes move by
        // their frames (MotionKeyEdits.Moved), unpinned, and never hold the edit back.
        var rippled = PropMotions.MapLayers(doc with { Length = length, Events = events.ToImmutable(), Motion = Layers(doc.Motion, keys) },
            layers => Layers(layers, null));
        removed = new CutRemoval(deletedEvents, droppedKeys);
        return rippled;

        ImmutableArray<MotionLayer> Layers(ImmutableArray<MotionLayer> from, MotionKeyPlan? plan)
        {
            var layers = from.ToBuilder();
            if (delta < 0)
            {
                int y = at, z = at - delta, gap = z - y;
                for (var i = layers.Count - 1; i >= 0; i--)
                {
                    var layer = layers[i];
                    // A match or a close loop is anchored to the clip's ends, so it stays there with its length, as far as the clip allows.
                    if (MotionEdits.IsAnchored(layer))
                    {
                        layers[i] = MotionEdits.Anchored(layer, length);
                        continue;
                    }
                    if (layer.Start >= y && layer.End <= z)
                    {
                        layers.RemoveAt(i);
                        droppedKeys += layer.Keys.Length + (layer.Mouth?.Keys.Length ?? 0);
                        continue;
                    }
                    int Shift(int frame, bool end) => frame < y || end && frame == y ? frame : frame < z || end && frame == z ? y : frame - gap;
                    if (plan != null && Retimes(layer))
                    {
                        layers[i] = KeysThrough(layer, plan, source => MotionKeyEdits.Through(frame => Shift(frame, false), source), frame => frame >= y && frame < z,
                            Shift(layer.End, true), out var gone);
                        droppedKeys += gone;
                        continue;
                    }
                    var kept = layer.Keys.Where(k => k.Frame < y || k.Frame >= z).Select(k => k.Frame >= z ? k with { Frame = k.Frame - gap } : k).ToImmutableArray();
                    droppedKeys += layer.Keys.Length - kept.Length;
                    // Weight points go as keys do: inside the range they go, after it they move back.
                    var weights = layer.Weights.Where(w => w.Frame < y || w.Frame >= z).Select(w => w.Frame >= z ? w with { Frame = w.Frame - gap } : w);
                    // A repeat's source moves with the motion it plays, as the layer's own span does.
                    var next = MotionRepeats.Moved(Fit(layer with
                    {
                        Start = Shift(layer.Start, false), End = Shift(layer.End, true), Keys = kept,
                        Timing = layer.Timing is { } timing ? MotionKeyEdits.Moved(timing, frame => Shift(frame, false), frame => frame >= y && frame < z) : null,
                    }, weights), Shift);
                    // Mouth shapes keys go as keys do.
                    next = MotionMouths.Fitted(next, frame => frame >= y && frame < z ? null : frame >= z ? frame - gap : frame, out var mouthGone);
                    droppedKeys += mouthGone;
                    if (next.End <= next.Start)
                    {
                        layers.RemoveAt(i);
                        droppedKeys += kept.Length + (next.Mouth?.Keys.Length ?? 0);
                        continue;
                    }
                    if (next != layer)
                        layers[i] = next;
                }
            }
            else
            {
                for (var i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    if (MotionEdits.IsAnchored(layer))
                    {
                        layers[i] = MotionEdits.Anchored(layer, length);
                        continue;
                    }
                    // A fraction of a frame before the frames that come stays before them.
                    if (plan != null && Retimes(layer))
                    {
                        layers[i] = KeysThrough(layer, plan, source => source >= at ? source + delta : source, _ => false, layer.End + delta, out _);
                        continue;
                    }
                    // The Motion keys layer covers the whole clip: frames added at its end are in it too.
                    var grows = layer.End > at || layer.End == at && (layer.Timing != null || playOn && !Keyed(layer.Kind));
                    var next = layer with
                    {
                        // The Motion keys layer covers the whole clip: frames brought back before it still start it at frame 0.
                        Start = layer.Start >= at && layer.Timing == null ? layer.Start + delta : layer.Start,
                        End = grows ? layer.End + delta : layer.End,
                        Keys = [.. layer.Keys.Select(k => k.Frame >= at ? k with { Frame = k.Frame + delta } : k)],
                        Timing = layer.Timing is { } timing ? MotionKeyEdits.Moved(timing, frame => frame >= at ? frame + delta : frame, _ => false) : null,
                    };
                    // A point on the layer's last frame stays with its end, which moves only when the layer goes on past the insert. Mouth
                    // shapes keys move as keys do.
                    layers[i] = MotionMouths.Fitted(
                        MotionRepeats.Moved(Fit(next, layer.Weights.Select(w => w.Frame > at || w.Frame == at && grows ? w with { Frame = w.Frame + delta } : w)),
                            (frame, end) => end ? frame > at ? frame + delta : frame : frame >= at ? frame + delta : frame),
                        frame => frame >= at ? frame + delta : frame, out _);
                }
            }
            return layers.ToImmutable();
        }
    }

    /// <summary>Whether <paramref name="layer"/> is the Motion keys layer with changes, whose keys move by their sources through its plan.</summary>
    private static bool Retimes(MotionLayer layer) => layer.Timing is { Moves.IsEmpty: false };

    /// <summary>
    /// Why the Motion keys layer with changes in <paramref name="doc"/> can't follow frames that go, come or stretch: without
    /// <paramref name="keys"/>, its plan, its keys are still being found; pinning its valued found keys (<see cref="MotionKeyEdits.Pinned"/>)
    /// may pass the most changes. Null when it can, or there is none.
    /// </summary>
    public static string? KeysRefusal(TimelineDocument doc, MotionKeyPlan? keys)
    {
        if (doc.Motion.FirstOrDefault(Retimes) is not { } layer)
            return null;
        if (keys == null)
            return TimelineWindowViews.MotionKeysPending;
        return MotionKeyEdits.Pinned(layer, keys, out var error) == null ? error : null;
    }

    /// <summary>
    /// The Motion keys layer <paramref name="layer"/>, <paramref name="end"/> frames long now, once frames of the motion it plays move
    /// through <paramref name="map"/>, those <paramref name="removed"/> going. Its valued found keys are pinned first (<see cref="MotionKeyEdits.Pinned"/>).
    /// Its changes move by what their sources do (<see cref="MotionKeyEdits.Shifted"/>), and each bone's value by what the source the bone
    /// plays at its frame in <paramref name="plan"/> does; a value from a removed frame goes. The ends' values stay the ends'. Changes
    /// and values pushed past an end step back inside, a frame each, pushing those in their way inward, in order; those inside the clip
    /// keep their frames, sharing one where they land together. A change and its value step together.
    /// Values landing on one frame merge, the later key's winning. <paramref name="dropped"/> counts the keys that went whole.
    /// </summary>
    private static MotionLayer KeysThrough(MotionLayer layer, MotionKeyPlan plan, Func<float, float> map, Func<int, bool> removed, int end, out int dropped)
    {
        dropped = 0;
        var last = layer.End;
        layer = MotionKeyEdits.Pinned(layer, plan, out _) ?? layer;
        // Where each change and value would go, by its old frame: null when its source goes.
        int? Shifted(float source, int frame) => removed((int)MathF.Floor(source)) ? null : frame + MotionKeyPlans.Round(map(source) - source);
        int? Target(string? bone, int frame) => frame == 0 || frame == last ? null : Shifted(bone == null ? frame : plan.SourceAt(bone, frame), frame);
        var targets = new HashSet<(int Frame, int Target)>();
        foreach (var key in layer.Keys)
            foreach (var bone in key.Bones.IsEmpty ? new string?[] { null } : key.Bones.Keys.Cast<string?>())
                if (Target(bone, key.Frame) is { } target)
                    targets.Add((key.Frame, target));
        foreach (var move in layer.Timing!.Moves)
            if (move.Change != MotionKeyChange.Deleted && Shifted(move.Source, move.Frame) is { } target)
                targets.Add((move.Frame, target));
        // From the end, a pair past the frame left for it takes that frame and leaves the one before it to the next; a pair inside keeps
        // its frame, which pairs landing with it share. The same from the start. So only a chain pushed from an end moves pairs inside the
        // clip. With more than fit, they crowd onto the edge frames.
        var ordered = targets.OrderBy(p => p.Target).ThenBy(p => p.Frame).ToArray();
        var frames = ordered.Select(p => p.Target).ToArray();
        var limit = end - 1;
        for (var i = ordered.Length - 1; i >= 0; i--)
            limit = frames[i] > limit ? (frames[i] = limit) - 1 : frames[i];
        limit = 1;
        for (var i = 0; i < ordered.Length; i++)
            limit = frames[i] < limit ? (frames[i] = limit) + 1 : frames[i];
        var stepped = new Dictionary<(int Frame, int Target), int>();
        for (var i = 0; i < ordered.Length; i++)
            stepped[ordered[i]] = frames[i];
        int Land(int frame, int target) => MotionKeyEdits.Inside(stepped.TryGetValue((frame, target), out var at) ? at : target, end);
        int? Value(string? bone, int frame) =>
            frame == 0 || frame == last ? frame == 0 ? 0 : end : Target(bone, frame) is { } target ? Land(frame, target) : null;
        var placed = new SortedDictionary<int, MotionKey>();
        void Place(MotionKey key) => placed[key.Frame] = placed.TryGetValue(key.Frame, out var there) ? Merge(there, key) : key;
        foreach (var key in layer.Keys)
        {
            // A key without values goes by its own frame.
            var groups = key.Bones.IsEmpty
                ? new[] { new Grouped(Value(null, key.Frame), []) }
                : key.Bones.Keys.GroupBy(bone => Value(bone, key.Frame)).Select(group => new Grouped(group.Key, [.. group])).ToArray();
            if (groups.All(group => group.Frame == null))
            {
                dropped++;
                continue;
            }
            foreach (var (frame, bones) in groups)
                if (frame is { } at)
                    Place(groups.Length == 1 ? key with { Frame = at } : key with
                    {
                        Frame = at,
                        Bones = key.Bones.RemoveRange(key.Bones.Keys.Where(bone => !bones.Contains(bone))),
                        Moved = [.. key.Moved.Where(bones.Contains)],
                    });
        }
        return layer with { End = end, Keys = [.. placed.Values], Timing = MotionKeyEdits.Shifted(layer.Timing!, map, removed, Land) };
    }

    /// <summary>A key's bones that land on one frame, or go (null).</summary>
    private readonly record struct Grouped(int? Frame, string[] Bones);

    /// <summary>
    /// Moves events and bone layers for output frames <paramref name="from"/> up to <paramref name="to"/>
    /// now playing over <paramref name="delta"/> frames more (fewer when negative): frames before them stay,
    /// frames inside scale with them, rounded, and frames after them move by <paramref name="delta"/>, as
    /// does the length. Keys that land on one frame merge into the later one, whose bone values win;
    /// <paramref name="merged"/> counts the keys merged away. The cut list is left as it is. The Motion keys layer's valued found keys
    /// are pinned through <paramref name="keys"/>, its plan, first; refused, with <paramref name="refused"/>, when it can't follow
    /// (<see cref="KeysRefusal"/>).
    /// </summary>
    private static TimelineDocument Retime(TimelineDocument doc, double from, double to, int delta, out int merged, MotionKeyPlan? keys, out string? refused)
    {
        merged = 0;
        refused = null;
        var length = doc.Length + delta;
        var span = to - from;
        if (delta == 0 || span <= 0 || !doc.HasClip || length < TimelineDocument.MinLength || length > TimelineDocument.MaxLength)
            return doc;
        if ((refused = KeysRefusal(doc, keys)) != null)
            return doc;
        int Map(int frame) =>
            frame < from ? frame
            : frame < to ? (int)Math.Round(from + (frame - from) * (span + delta) / span, MidpointRounding.AwayFromZero)
            : frame + delta;
        // A squeezed last part can round its last frame onto the new end: what started before the end stays before it, as SetLength keeps it.
        int Inside(int frame) => frame < doc.Length ? Math.Min(Map(frame), length - 1) : Map(frame);
        var events = (doc.Events.IsDefault ? [] : doc.Events).ToBuilder();
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            var start = Math.Min(Inside(ev.Start), TimelineDocument.MaxFrames);
            var duration = ev.Duration;
            if (ev.Lane == TimelineLane.Motion && doc.LastsWhole(ev.Duration))
                duration = length;
            else if (ev.Duration is > 0 and <= TimelineDocument.MaxFrames)
                duration = Math.Max(1, Map(TimelineEdits.End(ev)) - Map(ev.Start));
            if (start != ev.Start || duration != ev.Duration)
                events[i] = ev with { Start = start, Duration = duration };
        }
        var total = 0;
        // A bending prop's own layers stretch as the character's do; its Motion keys layer has no plan here, so nothing of it is pinned.
        var retimed = PropMotions.MapLayers(doc with { Length = length, Events = events.ToImmutable(), Motion = Layers(doc.Motion, keys) },
            layers => Layers(layers, null));
        merged = total;
        return retimed;

        ImmutableArray<MotionLayer> Layers(ImmutableArray<MotionLayer> source, MotionKeyPlan? plan)
        {
            var layers = source.ToBuilder();
            for (var i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (MotionEdits.IsAnchored(layer))
                {
                    layers[i] = MotionEdits.Anchored(layer, length);
                    continue;
                }
                layers[i] = Retimed(layer, Map, Inside, out var count, plan);
                total += count;
            }
            return layers.ToImmutable();
        }
    }

    /// <summary>
    /// <paramref name="layer"/> with its start, keys, mouth shapes keys and weight points moved through <paramref name="inside"/> and its end through
    /// <paramref name="map"/>, at least a frame after the start; a repeat's source moves with them. Keys that land on one frame merge
    /// into the later one (<see cref="Merge"/>), and <paramref name="merged"/> counts the keys merged away. The Motion keys layer with
    /// changes first pins its valued found keys through <paramref name="plan"/>, its plan (<see cref="MotionKeyEdits.Pinned"/>), so they
    /// keep their values; the caller checks it can (<see cref="KeysRefusal"/>).
    /// </summary>
    internal static MotionLayer Retimed(MotionLayer layer, Func<int, int> map, Func<int, int> inside, out int merged, MotionKeyPlan? plan = null)
    {
        merged = 0;
        if (plan != null && Retimes(layer))
            layer = MotionKeyEdits.Pinned(layer, plan, out _) ?? layer;
        var keys = ImmutableArray.CreateBuilder<MotionKey>(layer.Keys.Length);
        foreach (var key in layer.Keys)
        {
            var frame = inside(key.Frame);
            var moved = frame == key.Frame ? key : key with { Frame = frame };
            if (keys.Count > 0 && keys[^1].Frame == frame)
            {
                keys[^1] = Merge(keys[^1], moved);
                merged++;
            }
            else
                keys.Add(moved);
        }
        var layerStart = inside(layer.Start);
        // Weight points scale as keys do; two landing on one frame keep the later one. The Motion keys layer's changes go with its keys.
        var next = Fit(layer with
            {
                Start = layerStart, End = Math.Max(map(layer.End), layerStart + 1), Keys = keys.ToImmutable(),
                Timing = layer.Timing is { } timing ? MotionKeyEdits.Moved(timing, inside, _ => false) : null,
            },
            layer.Weights.Select(w => w with { Frame = inside(w.Frame) }));
        // Mouth shapes keys scale as keys do; two landing on one frame keep the later one.
        next = MotionMouths.Fitted(next, frame => inside(frame), out var mouthMerged);
        merged += mouthMerged;
        return MotionRepeats.Moved(next, (frame, end) => end ? map(frame) : inside(frame));
    }

    /// <summary>Two keys on one frame as one: <paramref name="later"/>'s bone values, ease and curve, with the bones only <paramref name="earlier"/> holds.</summary>
    private static MotionKey Merge(MotionKey earlier, MotionKey later) => later with
    {
        Bones = earlier.Bones.SetItems(later.Bones),
        Moved = [.. later.Moved, .. earlier.Moved.Where(bone => !later.Bones.ContainsKey(bone) && !later.Moved.Contains(bone))],
    };

    /// <summary>Removes cut frames <paramref name="from"/> up to <paramref name="to"/> from the parts and ripples the output frames they played at.</summary>
    private static TimelineDocument Remove(TimelineDocument doc, MotionCuts cuts, int from, int to, out CutRemoval removed, MotionKeyPlan? keys)
    {
        removed = default;
        if (to <= from || to - from >= cuts.Kept)
            return doc;
        var outFrom = Output(doc, cuts, from);
        var outTo = Output(doc, cuts, to);
        if (doc.Length - (outTo - outFrom) < TimelineDocument.MinLength)
            return doc;
        var pieces = new List<(MotionPart Part, int Index)>();
        var start = 0;
        for (var i = 0; i < cuts.Parts.Length; i++)
        {
            var part = cuts.Parts[i];
            var end = start + part.Frames;
            if (end <= from || start >= to)
                pieces.Add((part, i));
            // A blend plays one blend from end to end: frames taken from its middle leave it one part, shorter.
            else if (part.Blend && from > start && to < end)
                pieces.Add((part with { To = part.To - (to - from) }, i));
            else
            {
                if (from > start)
                    pieces.Add((part with { To = part.From + (from - start) }, i));
                if (to < end)
                    pieces.Add((part with { From = part.From + (to - start) }, i));
            }
            start = end;
        }
        // Frames taken from inside one part leave it two: not at the most parts.
        if (pieces.Count > cuts.Parts.Length && pieces.Count > MotionCuts.MaxParts)
            return doc;
        // A part cut in two gets a new join; parts that still meet keep theirs, and so does a part whose neighbours went. A join without
        // a blend where the motion carried on gets one once the motion jumps there.
        MotionJoin Kept(int k)
        {
            var join = cuts.Joins[pieces[k - 1].Index];
            return join.Frames == 0 && Continues(cuts.Parts[pieces[k - 1].Index], cuts.Parts[pieces[k - 1].Index + 1]) && !Continues(pieces[k - 1].Part, pieces[k].Part)
                ? MotionJoin.ForCut : join;
        }
        var joins = Enumerable.Range(1, pieces.Count - 1)
            .Select(k => pieces[k - 1].Index == pieces[k].Index ? MotionJoin.ForCut : Kept(k));
        var cut = cuts with { Parts = [.. pieces.Select(p => p.Part)], Joins = [.. joins] };
        var rippled = outTo > outFrom ? Ripple(doc, outFrom, outFrom - outTo, out removed, keys: keys) : doc;
        if (ReferenceEquals(rippled, doc) && outTo > outFrom)
            return doc;
        return With(rippled, cut);
    }

    /// <summary>
    /// <paramref name="cut"/>, with its frames brought back at cut frame <paramref name="at"/> of <paramref name="cuts"/>, rippled in;
    /// they play at the speed of <paramref name="cuts"/>' part <paramref name="part"/>.
    /// </summary>
    private static TimelineDocument Insert(TimelineDocument doc, MotionCuts cuts, MotionCuts cut, int at, int frames, int part, out CutRemoval removed, MotionKeyPlan? keys)
    {
        var outAt = Output(doc, cuts, at);
        var outFrames = Math.Max(1, (int)Math.Round(frames * (double)doc.Length * cuts.Parts[part].Stretch / cuts.Span, MidpointRounding.AwayFromZero));
        var rippled = Ripple(doc, outAt, outFrames, out removed, keys: keys);
        return ReferenceEquals(rippled, doc) ? doc : With(rippled, cut);
    }

    /// <summary>
    /// Moves the boundary between part <paramref name="join"/> and the next by <paramref name="frames"/> cut
    /// frames of the part that plays its own motion, right when positive: the one part grows as much as the
    /// other shrinks, and each keeps a frame. One of them is a blend part, which gives or takes those frames
    /// times the other's stretch, rounded, so the span and every other part stay; the other grows up to the
    /// source frames of the part past the blend when that's <see cref="InOrder"/>, otherwise up to the source's start or end.
    /// </summary>
    private static TimelineDocument Roll(TimelineDocument doc, MotionCuts cuts, int join, int frames)
    {
        MotionPart a = cuts.Parts[join], b = cuts.Parts[join + 1];
        // A blend's frames are only a count, so its source end moves apart from the other part's edge.
        var stretch = b.Blend ? a.Stretch : b.Stretch;
        int low, high;
        if (b.Blend)
        {
            low = 1 - a.Frames;
            high = Math.Min((int)Math.Floor((b.Frames - 1) / stretch + Tolerance), (join + 2 < cuts.Parts.Length && InOrder(a, cuts.Parts[join + 2]) ? cuts.Parts[join + 2].From : cuts.Source) - a.To);
        }
        else
        {
            low = Math.Max((int)Math.Ceiling((1 - a.Frames) / stretch - Tolerance), (join > 0 && InOrder(cuts.Parts[join - 1], b) ? cuts.Parts[join - 1].To : 0) - b.From);
            high = b.Frames - 1;
        }
        frames = Math.Clamp(frames, low, high);
        if (frames == 0)
            return doc;
        var blendFrames = (int)Math.Round(frames * stretch, MidpointRounding.AwayFromZero);
        var parts = b.Blend
            ? cuts.Parts.SetItem(join, a with { To = a.To + frames }).SetItem(join + 1, b with
            {
                From = b.From + frames,
                To = b.From + frames + Math.Clamp(b.Frames - blendFrames, 1, TimelineDocument.MaxLength),
            })
            : cuts.Parts.SetItem(join, a with { To = a.From + Math.Clamp(a.Frames + blendFrames, 1, TimelineDocument.MaxLength) })
                .SetItem(join + 1, b with { From = b.From + frames });
        return With(doc, cuts with { Parts = parts });
    }

    /// <summary>
    /// Makes blend part <paramref name="part"/> <paramref name="change"/> cut frames longer (shorter when
    /// negative, keeping a frame) at its start or end: frames it gains push what follows to the right,
    /// frames it loses ripple out.
    /// </summary>
    private static TimelineDocument Resize(TimelineDocument doc, MotionCuts cuts, int part, bool atStart, int change, out CutRemoval removed, MotionKeyPlan? keys)
    {
        removed = default;
        var p = cuts.Parts[part];
        change = Math.Max(change, 1 - p.Frames);
        if (change == 0)
            return doc;
        var start = Start(cuts, part);
        var at = atStart ? start : start + p.Frames;
        if (change < 0)
            return atStart ? Remove(doc, cuts, start, start - change, out removed, keys) : Remove(doc, cuts, at + change, at, out removed, keys);
        // Its frames are only a count, so it grows at its end in the source whichever edge moved.
        return Insert(doc, cuts, cuts with { Parts = cuts.Parts.SetItem(part, p with { To = p.To + change }) }, at, change, part, out removed, keys);
    }

    /// <summary>
    /// The document with <paramref name="cuts"/>; a cut list that keeps the whole loaded motion is none. A
    /// blend part that an edit left first, last or right after another one plays its own motion again:
    /// the source frames from where it starts, as many as fit between its neighbours' (the rest of the
    /// clip stretching to keep the length), and with none it goes. Between neighbours that aren't
    /// <see cref="InOrder"/> no frames lie between them, so it keeps its count, as much as the source holds.
    /// </summary>
    private static TimelineDocument With(TimelineDocument doc, MotionCuts cuts)
    {
        var parts = cuts.Parts;
        var joins = cuts.Joins;
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (!p.Blend || i > 0 && i < parts.Length - 1 && !parts[i - 1].Blend)
                continue;
            int low = 0, high = cuts.Source;
            MotionPart? before = null, after = null;
            for (var j = i - 1; j >= 0; j--)
            {
                if (!parts[j].Blend)
                {
                    before = parts[j];
                    low = before.To;
                    break;
                }
            }
            for (var j = i + 1; j < parts.Length; j++)
            {
                if (!parts[j].Blend)
                {
                    after = parts[j];
                    high = after.From;
                    break;
                }
            }
            if (before != null && after != null && !InOrder(before, after))
                (low, high) = (0, cuts.Source);
            var frames = Math.Min(p.Frames, high - low);
            if (frames <= 0 && parts.Length > 1)
            {
                parts = parts.RemoveAt(i);
                joins = joins.RemoveAt(i == 0 ? 0 : i - 1);
                i--;
                continue;
            }
            var from = Math.Clamp(p.From, low, high - frames);
            parts = parts.SetItem(i, new MotionPart(from, from + frames));
        }
        if (parts != cuts.Parts)
            cuts = cuts with { Parts = parts, Joins = joins };
        return doc with { Cuts = cuts.Whole && cuts.Source == doc.SourceLength ? null : cuts };
    }

    /// <summary>The cut frame (a frame of the kept motion, 0 to its length) output frame <paramref name="output"/> plays.</summary>
    private static int CutFrame(TimelineDocument doc, MotionCuts cuts, double output) =>
        Math.Clamp((int)Math.Round(cuts.CutOf(output, doc.Length), MidpointRounding.AwayFromZero), 0, cuts.Kept);

    /// <summary>The output frame cut frame <paramref name="cut"/> plays at, rounded.</summary>
    private static int Output(TimelineDocument doc, MotionCuts cuts, int cut) =>
        (int)Math.Round(cuts.OutputOf(cut, doc.Length), MidpointRounding.AwayFromZero);

    /// <summary>
    /// How many source frames <paramref name="output"/> output frames of part <paramref name="part"/> play, unrounded.
    /// Multiplied before dividing, so at stretch 1 it is exactly output * Kept / length.
    /// </summary>
    private static double ToSource(MotionCuts cuts, int part, int length, int output) =>
        output * cuts.Span / (length * cuts.Parts[part].Stretch);

    /// <summary>Where part <paramref name="part"/> starts, in cut frames.</summary>
    private static int Start(MotionCuts cuts, int part)
    {
        var start = 0;
        for (var i = 0; i < part; i++)
            start += cuts.Parts[i].Frames;
        return start;
    }

    private static MotionJoin? Clamp(MotionJoin? join) =>
        join == null ? null : join with { Frames = Math.Clamp(join.Frames, 0, MotionJoin.MaxFrames) };

    /// <summary>The layer with its fades fitting its new length and <paramref name="weights"/>, its points at their new frames, inside it.</summary>
    internal static MotionLayer Fit(MotionLayer layer, IEnumerable<MotionWeight> weights)
    {
        var span = Math.Max(0, layer.End - layer.Start);
        var fadeIn = Math.Clamp(layer.FadeIn, 0, span);
        var fadeOut = Math.Clamp(layer.FadeOut, 0, span - fadeIn);
        var fitted = MotionEvaluator.FitWeights(layer, weights);
        return fadeIn == layer.FadeIn && fadeOut == layer.FadeOut && fitted == layer.Weights ? layer
            : layer with { FadeIn = fadeIn, FadeOut = fadeOut, Weights = fitted };
    }
}
