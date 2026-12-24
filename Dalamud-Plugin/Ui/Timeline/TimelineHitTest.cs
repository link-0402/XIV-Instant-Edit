using System.Numerics;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>What is under the pointer.</summary>
internal enum TimelinePart : byte
{
    None,
    /// <summary>The lane names left of the tracks.</summary>
    Legend,
    Ruler,
    /// <summary>Empty space in a lane.</summary>
    Lane,
    Body,
    LeftEdge,
    RightEdge,
    /// <summary>The end of the timeline, on the ruler and the motion lane.</summary>
    LengthHandle,
    /// <summary>Empty space in a bone layer row, or the empty row below the event lanes.</summary>
    MotionLane,
    LayerBody,
    LayerLeft,
    LayerRight,
    /// <summary>The handle where a layer's fade in ends, on its top edge.</summary>
    LayerFadeIn,
    /// <summary>The handle where a layer's fade out begins, on its top edge.</summary>
    LayerFadeOut,
    /// <summary>A layer's key, a diamond on its bar.</summary>
    LayerKey,
    /// <summary>The arrow at the right of a layer's name that folds its bone rows in and out.</summary>
    LayerUnfold,
    /// <summary>Empty space in one bone's row under its layer.</summary>
    BoneLane,
    /// <summary>One bone's value in a layer's key, on that bone's row.</summary>
    BoneKey,
    /// <summary>Empty space in the clip band, under the ruler.</summary>
    ClipRow,
    /// <summary>A part of the cut motion, on the clip band.</summary>
    ClipPart,
    /// <summary>A part's left edge, which trims its start.</summary>
    ClipLeft,
    /// <summary>A part's right edge, which trims its end.</summary>
    ClipRight,
    /// <summary>A join's blend, where two parts meet.</summary>
    Join,
    /// <summary>The outer edge of a join's blend, which sets its length.</summary>
    JoinEdge,
    /// <summary>The loop seam's blend, at the clip's end (or its start).</summary>
    Seam,
    /// <summary>The outer edge of the loop seam's blend, which sets its length.</summary>
    SeamEdge,
    /// <summary>Where the loop start's ease ends, which sets its length.</summary>
    EaseEdge,
    /// <summary>A weight point on the row of the layer whose weight is being edited.</summary>
    WeightPoint,
    /// <summary>The bar of the layer whose weight is being edited, where a click adds a weight point.</summary>
    WeightLane,
    /// <summary>The Motion band of a prop's view, its name included: what the prop's motion starts from.</summary>
    MotionBand,
    /// <summary>A mouth shapes layer's key, a chip with its shape's letters on the bar.</summary>
    MouthKey,
    /// <summary>The start of the looped section, on the lower half of the ruler.</summary>
    LoopStart,
    /// <summary>The end of the looped section, on the lower half of the ruler.</summary>
    LoopEnd,
}

/// <param name="Frame">The fractional frame under the pointer; the editor rounds it.</param>
/// <param name="Lane">The lane of the row under the pointer, null on the ruler or outside the rows.</param>
/// <param name="Key">The event under the pointer for Body, LeftEdge and RightEdge.</param>
/// <param name="Row">The row under the pointer, -1 outside the rows.</param>
/// <param name="Layer">The bone layer of the row under the pointer, also on the legend and on its bone rows.</param>
/// <param name="KeyFrame">The frame of the layer's key under the pointer for LayerKey, BoneKey and MouthKey, or of its weight point for WeightPoint, else -1.</param>
/// <param name="Bone">The bone of a bone row under the pointer, also on the legend.</param>
/// <param name="Cut">On the clip band, the part (ClipPart, ClipLeft, ClipRight) or join (Join, JoinEdge) under the pointer, else -1.</param>
/// <param name="Weight">For WeightPoint and WeightLane, the weight at the pointer's height (0 to 1), else -1.</param>
internal readonly record struct TimelineHit(TimelinePart Part, float Frame, TimelineLane? Lane = null, string? Key = null, int Row = -1,
    string? Layer = null, int KeyFrame = -1, string? Bone = null, int Cut = -1, float Weight = -1)
{
    public static TimelineHit None(float frame = 0) => new(TimelinePart.None, frame);
    /// <summary>On an event: its body or an edge, or the bar of lips whose weight is edited (their point or line, no layer).</summary>
    public bool OnEvent => Key != null && (Part is TimelinePart.Body or TimelinePart.LeftEdge or TimelinePart.RightEdge ||
        Layer == null && Part is TimelinePart.WeightPoint or TimelinePart.WeightLane);
    public bool OnLayer => Layer != null && Part is TimelinePart.LayerBody or TimelinePart.LayerLeft or TimelinePart.LayerRight or
        TimelinePart.LayerFadeIn or TimelinePart.LayerFadeOut or TimelinePart.LayerKey or TimelinePart.BoneKey or TimelinePart.WeightPoint or
        TimelinePart.WeightLane or TimelinePart.MouthKey;
    /// <summary>On a key, a whole one on its layer's bar or one bone's on its row.</summary>
    public bool OnKey => Layer != null && KeyFrame >= 0 && Part is TimelinePart.LayerKey or TimelinePart.BoneKey;
}

/// <summary>
/// Pixel sizes of the drawn timeline, all already scaled: legend width, ruler height, row height,
/// the edge grab tolerance and the narrowest an event may be to still be grabbed. Rows scroll up by
/// <paramref name="ScrollY"/> under a fixed ruler. Points are relative to the canvas' top left corner,
/// legend included. <paramref name="Unfold"/> is the width of the arrow at the legend's right edge
/// that folds a layer's bone rows; 0 leaves it out. <paramref name="Clip"/> is the height of the clip
/// band under the ruler, where the cut motion's parts are; 0 leaves it out. <paramref name="Layout"/> places the
/// rows, a layer's own taller than the rest (<see cref="TimelineLayout.TallRow"/>); without it every row is
/// <paramref name="Row"/> tall. No ImGui or Dalamud dependencies.
/// </summary>
internal readonly record struct TimelineGeometry(float Legend, float Ruler, float Row, float Edge, float Marker, float ScrollY = 0,
    float Unfold = 0, float Clip = 0, TimelineLayout? Layout = null)
{
    /// <summary>The fixed rows above the scrolling ones: the ruler and the clip band.</summary>
    public float Header => Ruler + Clip;

    /// <summary>How tall <paramref name="row"/> is in pixels.</summary>
    public float RowHeight(int row) => Layout?.RowHeight(row, Row) ?? Row;

    /// <summary>
    /// Where an event is drawn and grabbed, in track pixels. A marker (no duration) is centred on its
    /// frame and at least <see cref="Marker"/> wide; a clip starts at its frame and is never narrower.
    /// <paramref name="end"/> is the layout's end for it (<see cref="TimelineLayout.EndOf"/>).
    /// </summary>
    public (float Left, float Right) EventSpan(TimelineEvent ev, int end, TimelineView view)
    {
        var left = view.X(ev.Start);
        var right = view.X(Math.Max(end, (float)ev.Start + Math.Max(ev.Duration, 1)));
        if (ev.Duration <= 0)
            return (Math.Min(left, left - Marker / 2), Math.Max(right, left + Marker / 2));
        return (left, Math.Max(right, left + Marker));
    }

    /// <summary>
    /// The x of a clip's right edge: the end of its duration, which a visible tail may pass, and never
    /// closer to the start than the narrowest drawn clip.
    /// </summary>
    public float RightEdgeX(TimelineEvent ev, TimelineView view)
    {
        var left = view.X(ev.Start);
        return Math.Max(view.X((float)ev.Start + ev.Duration), left + Marker);
    }

    /// <summary>The top of a row in canvas pixels.</summary>
    public float RowTop(int row) => Layout?.RowTop(row, Row, Header, ScrollY) ?? Header + row * Row - ScrollY;

    /// <summary>How far a weight line keeps from <paramref name="row"/>'s edges: half a marker, so a point at 0 or 100% is grabbed whole.</summary>
    public float WeightInset(int row) => Math.Min(Marker / 2, RowHeight(row) / 4);

    /// <summary>Where a layer's weight <paramref name="value"/> is drawn on its row, in canvas pixels: 100% at the top, 0 at the bottom.</summary>
    public float WeightY(int row, float value) =>
        RowTop(row) + WeightInset(row) + (1 - Math.Clamp(value, 0, 1)) * (RowHeight(row) - 2 * WeightInset(row));

    /// <summary>The weight at height <paramref name="y"/> (canvas pixels) on a layer's row, within 0 to 1, in whole percent.</summary>
    public float WeightValue(int row, float y)
    {
        var span = Math.Max(1, RowHeight(row) - 2 * WeightInset(row));
        var value = Math.Clamp(1 - (y - RowTop(row) - WeightInset(row)) / span, 0, 1);
        return float.IsFinite(value) ? MathF.Round(value * 100) / 100 : 1;
    }

    /// <summary>
    /// What is at <paramref name="point"/>. Order: the length handle; then the events of the row, where
    /// one whose own frames lie under the pointer wins at once, from the last drawn to the first, its
    /// edges before its body; where only widened grab zones reach the pointer (a marker's minimum
    /// width, an edge's tolerance) the nearest event wins, so stacked markers all stay grabbable; then
    /// the ruler; then the clip band (see <see cref="HitClip"/>), where the seam is only hit on a clip
    /// that <paramref name="loops"/>; then empty lane space. The Motion keys layer's rows take the keys of its plan
    /// <paramref name="keys"/> (see <see cref="KeyFrames"/>). The row of <paramref name="weightLayer"/>,
    /// the layer whose weight is being edited, takes its weight points and the weight line instead (see <see cref="HitWeight"/>), and
    /// so do the bar of <paramref name="weightLips"/>, the lips whose weight is being edited (see <see cref="HitLipWeight"/>).
    /// The looped <paramref name="section"/>'s ends are on the ruler's lower half, before the length handle, which keeps the upper half.
    /// </summary>
    public TimelineHit HitTest(TimelineDocument doc, TimelineLayout layout, TimelineView view, Vector2 point, bool loops = false,
        MotionKeyPlan? keys = null, string? weightLayer = null, string? weightLips = null, Func<TimelineEvent, bool>? soundCuts = null,
        (int From, int To)? section = null)
    {
        // Rows are placed by the layout tested against, so the rows hit are the rows drawn.
        if (!ReferenceEquals(Layout, layout))
            return (this with { Layout = layout }).HitTest(doc, layout, view, point, loops, keys, weightLayer, weightLips, soundCuts, section);
        var x = point.X - Legend;
        var y = point.Y;
        var frame = view.FrameAt(x);
        if (!float.IsFinite(x) || !float.IsFinite(y) || point.X < 0 || y < 0 || x > view.Width)
            return TimelineHit.None(float.IsFinite(frame) ? frame : 0);
        var row = layout.RowAt(y, Row, Header, ScrollY);
        // The empty space below the rows of a document with bone layers is the row under the layers: a right-click there adds one.
        if (row < 0 && x >= 0 && y >= Header && layout.MotionRows > 0 && y >= RowTop(layout.RowCount - 1))
            row = layout.RowCount - 1;
        TimelineLane? lane = row >= 0 ? layout.LaneAt(row)?.Lane : null;
        var layerIndex = row >= 0 ? layout.LayerIndexAt(row) : -1;
        if (x < 0)
        {
            if (row < 0)
                return TimelineHit.None(frame);
            if (layout.IsMotionBand(row))
                return new TimelineHit(TimelinePart.MotionBand, frame, null, null, row);
            var motionRow = layout.MotionRowAt(row);
            var owner = motionRow is { Layer: >= 0 and var at } ? doc.Motion[at].Key : null;
            if (Unfold > 0 && layerIndex >= 0 && x >= -Unfold && TimelineLayout.Unfolds(doc.Motion[layerIndex]))
                return new TimelineHit(TimelinePart.LayerUnfold, frame, lane, null, row, owner);
            return new TimelineHit(TimelinePart.Legend, frame, lane, null, row, owner, Bone: motionRow?.Bone);
        }

        if (section is { } looped && y >= Ruler / 2 && y < Ruler)
        {
            float toStart = MathF.Abs(x - view.X(looped.From)), toEnd = MathF.Abs(x - view.X(looped.To));
            if (Math.Min(toStart, toEnd) <= Edge)
                return new TimelineHit(toStart < toEnd ? TimelinePart.LoopStart : TimelinePart.LoopEnd, frame);
        }
        if (MathF.Abs(x - view.X(doc.Length)) <= Edge && (y < Ruler || lane == TimelineLane.Motion))
            return new TimelineHit(TimelinePart.LengthHandle, frame, lane, null, row);
        if (y < Ruler)
            return new TimelineHit(TimelinePart.Ruler, frame);
        if (y < Header)
            return !doc.HasClip ? TimelineHit.None(frame) : HitClip(doc, view, x, frame, loops);
        if (row < 0)
            return TimelineHit.None(frame);
        // A prop's view has no events: its first row is the Motion band, wherever on it the pointer is.
        if (layout.IsMotionBand(row))
            return new TimelineHit(TimelinePart.MotionBand, frame, null, null, row);
        if (layout.BoneAt(row) is { } boneRow)
            return HitBone(doc.Motion[boneRow.Layer], boneRow.Bone, view, x, frame, row, keys);
        if (layout.IsMotionRow(row))
            return layerIndex < 0
                ? new TimelineHit(TimelinePart.MotionLane, frame, null, null, row)
                : weightLayer != null && doc.Motion[layerIndex] is { } weighted && weighted.Key == weightLayer && MotionEdits.TakesWeights(weighted)
                    ? HitWeight(weighted, view, x, y, frame, row)
                    : HitLayer(MotionEdits.Shown(doc.Motion[layerIndex], doc.Length), view, x, y - RowTop(row), frame, row, keys);

        var events = doc.Events.IsDefault ? [] : doc.Events;
        if (weightLips != null && layout.IndexOf(weightLips) is var lipsIndex and >= 0 && lipsIndex < events.Length && layout.RowOf(lipsIndex) == row &&
            events[lipsIndex] is { LipsOf: not null } lips && EventSpan(layout.Shown(lipsIndex), layout.EndOf(lipsIndex), view) is var (barLeft, barRight) &&
            x >= barLeft - Marker / 2 && x <= barRight + Marker / 2)
            // The whole bar as drawn, which can outlast the lips before they settle on their sound, and half a point past its ends.
            return HitLipWeight(lips, view, x, y, frame, row, lane);
        TimelineHit? nearest = null;
        var nearestDistance = float.MaxValue;
        for (var index = events.Length - 1; index >= 0; index--)
        {
            if (layout.RowOf(index) != row)
                continue;
            var ev = layout.Shown(index);
            var part = PartAt(ev, layout.EndOf(index), view, x, soundCuts);
            if (part == TimelinePart.None)
                continue;
            var hit = new TimelineHit(part, frame, lane, ev.Key, row);
            var own = (Left: view.X(ev.Start), Right: view.X(Math.Max(layout.EndOf(index), ev.Start + 1f)));
            var distance = x < own.Left ? own.Left - x : x > own.Right ? x - own.Right : 0;
            if (distance == 0)
                return hit;
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = hit;
            }
        }
        return nearest ?? new TimelineHit(TimelinePart.Lane, frame, lane, null, row);
    }

    /// <summary>
    /// What of a bone layer is at <paramref name="x"/>, <paramref name="y"/> (y from the row's top):
    /// a key first (see <see cref="KeyFrames"/>, or a mouth key's chip), then a fade handle in the top third, then an edge, then the bar.
    /// Outside the bar and its grab zones, the empty row.
    /// </summary>
    private TimelineHit HitLayer(MotionLayer layer, TimelineView view, float x, float y, float frame, int row, MotionKeyPlan? keys)
    {
        var left = view.X(layer.Start);
        var right = Math.Max(view.X(layer.End), left + 1);
        var height = RowHeight(row);
        var middle = height / 2;
        // A chip is wider and taller than a key's diamond: a marker's reach each way from its frame and the bar's middle.
        if (layer.Mouth is { Keys.IsEmpty: false } mouth && MathF.Abs(y - middle) <= Marker)
        {
            TimelineHit? nearest = null;
            var best = float.MaxValue;
            foreach (var key in mouth.Keys)
            {
                var distance = MathF.Abs(x - view.X(key.Frame));
                if (distance <= Marker && distance < best)
                {
                    best = distance;
                    nearest = new TimelineHit(TimelinePart.MouthKey, frame, null, null, row, layer.Key, key.Frame);
                }
            }
            if (nearest is { } chip)
                return chip;
        }
        if (MathF.Abs(y - middle) <= Marker / 2 + 1)
        {
            TimelineHit? nearest = null;
            var best = float.MaxValue;
            foreach (var keyFrame in KeyFrames(layer, null, keys))
            {
                var distance = MathF.Abs(x - view.X(keyFrame));
                if (distance <= Marker / 2 + 1 && distance < best)
                {
                    best = distance;
                    nearest = new TimelineHit(TimelinePart.LayerKey, frame, null, null, row, layer.Key, keyFrame);
                }
            }
            if (nearest is { } key0)
                return key0;
        }
        // The Motion keys layer covers the whole clip: no fades or edges to grab, only its bar.
        if (MotionEdits.IsMotionKeys(layer))
            return x >= left && x <= right
                ? new TimelineHit(TimelinePart.LayerBody, frame, null, null, row, layer.Key)
                : new TimelineHit(TimelinePart.MotionLane, frame, null, null, row, layer.Key);
        // A match or a close loop has no fades, so its edges are grabbed at any height. Its centered start piece isn't grabbed.
        if (y < height / 3 && right - left > Edge * 2 && !MotionEdits.IsAnchored(layer))
        {
            if (MathF.Abs(x - view.X(layer.Start + layer.FadeIn)) <= Edge)
                return new TimelineHit(TimelinePart.LayerFadeIn, frame, null, null, row, layer.Key);
            if (MathF.Abs(x - view.X(layer.End - layer.FadeOut)) <= Edge)
                return new TimelineHit(TimelinePart.LayerFadeOut, frame, null, null, row, layer.Key);
        }
        // Inside the bar each edge takes at most a third, so a narrow layer can still be moved.
        var inner = Math.Min(Edge, (right - left) / 3);
        if (x >= left - Edge && x <= left + inner)
            return new TimelineHit(TimelinePart.LayerLeft, frame, null, null, row, layer.Key);
        if (x >= right - inner && x <= right + Edge)
            return new TimelineHit(TimelinePart.LayerRight, frame, null, null, row, layer.Key);
        return x >= left && x <= right
            ? new TimelineHit(TimelinePart.LayerBody, frame, null, null, row, layer.Key)
            : new TimelineHit(TimelinePart.MotionLane, frame, null, null, row, layer.Key);
    }

    /// <summary>
    /// The row of the layer whose weight is being edited, at <paramref name="x"/> and <paramref name="y"/> (canvas pixels): the
    /// nearest weight point within a marker's reach, then the ends' grab zones outside the bar, then the bar itself, where a
    /// click adds a point; its keys and fades pause. Each carries the weight at the pointer's height.
    /// </summary>
    private TimelineHit HitWeight(MotionLayer layer, TimelineView view, float x, float y, float frame, int row)
    {
        var value = WeightValue(row, y);
        var reach = Marker / 2 + 1;
        TimelineHit? nearest = null;
        var best = float.MaxValue;
        foreach (var point in layer.Weights)
        {
            var distance = MathF.Abs(x - view.X(point.Frame));
            if (distance <= reach && distance < best && MathF.Abs(y - WeightY(row, point.Value)) <= reach)
            {
                best = distance;
                nearest = new TimelineHit(TimelinePart.WeightPoint, frame, null, null, row, layer.Key, point.Frame, Weight: value);
            }
        }
        if (nearest is { } found)
            return found;
        var left = view.X(layer.Start);
        var right = Math.Max(view.X(layer.End), left + 1);
        if (x >= left - Edge && x < left)
            return new TimelineHit(TimelinePart.LayerLeft, frame, null, null, row, layer.Key);
        if (x > right && x <= right + Edge)
            return new TimelineHit(TimelinePart.LayerRight, frame, null, null, row, layer.Key);
        return x >= left && x <= right
            ? new TimelineHit(TimelinePart.WeightLane, frame, null, null, row, layer.Key, Weight: value)
            : new TimelineHit(TimelinePart.MotionLane, frame, null, null, row, layer.Key);
    }

    /// <summary>
    /// The bar of lips whose weight is being edited, at <paramref name="x"/> and <paramref name="y"/> (canvas pixels): the nearest weight
    /// point within a marker's reach (its frame from the lips' start), else the bar, where a click adds a point. Each carries the weight
    /// at the pointer's height.
    /// </summary>
    private TimelineHit HitLipWeight(TimelineEvent lips, TimelineView view, float x, float y, float frame, int row, TimelineLane? lane)
    {
        var value = WeightValue(row, y);
        var reach = Marker / 2 + 1;
        TimelineHit? nearest = null;
        var best = float.MaxValue;
        foreach (var point in LipWeights.OnLips(lips))
        {
            var distance = MathF.Abs(x - view.X(lips.Start + point.Frame));
            if (distance <= reach && distance < best && MathF.Abs(y - WeightY(row, point.Value)) <= reach)
            {
                best = distance;
                nearest = new TimelineHit(TimelinePart.WeightPoint, frame, lane, lips.Key, row, KeyFrame: point.Frame, Weight: value);
            }
        }
        return nearest ?? new TimelineHit(TimelinePart.WeightLane, frame, lane, lips.Key, row, Weight: value);
    }

    /// <summary>
    /// What of the clip band is at <paramref name="x"/>: a part's edge first (left of a boundary the part
    /// before ends, right of it the next one starts; the clip's start and end are edges too), then the
    /// outer edge of a join's blend, then a join's blend, then on a loop the seam blend's edge, the start
    /// ease's edge and either's body, then the part, else the empty band.
    /// </summary>
    private TimelineHit HitClip(TimelineDocument doc, TimelineView view, float x, float frame, bool loops)
    {
        var cuts = CutEdits.CutsOf(doc);
        var length = doc.Length;
        var count = cuts.Parts.Length;
        for (var i = 0; i <= count; i++)
        {
            var at = view.X((float)(i == count ? cuts.PartEnd(count - 1, length) : cuts.PartStart(i, length)));
            if (MathF.Abs(x - at) > Edge)
                continue;
            return i == count || i > 0 && x < at
                ? new TimelineHit(TimelinePart.ClipRight, frame, Cut: i - 1)
                : new TimelineHit(TimelinePart.ClipLeft, frame, Cut: i);
        }
        var windows = new (float Left, float Right, bool Before, bool After)[cuts.Joins.Length];
        for (var j = 0; j < windows.Length; j++)
        {
            var (before, after) = MotionCutter.Window(cuts, j, length);
            var at = cuts.PartEnd(j, length);
            windows[j] = (view.X((float)(at - before)), view.X((float)(at + after)), before > 0, after > 0);
        }
        for (var j = 0; j < windows.Length; j++)
            if (windows[j].Before && MathF.Abs(x - windows[j].Left) <= Edge || windows[j].After && MathF.Abs(x - windows[j].Right) <= Edge)
                return new TimelineHit(TimelinePart.JoinEdge, frame, Cut: j);
        for (var j = 0; j < windows.Length; j++)
            if ((windows[j].Before || windows[j].After) && x >= windows[j].Left && x <= windows[j].Right)
                return new TimelineHit(TimelinePart.Join, frame, Cut: j);
        if (loops)
        {
            var (before, after) = MotionCutter.Window(cuts, -1, length);
            float end = view.X(length), left = view.X((float)(length - before)), right = view.X((float)after), start = view.X(0);
            if (before > 0 && MathF.Abs(x - left) <= Edge || after > 0 && MathF.Abs(x - right) <= Edge)
                return new TimelineHit(TimelinePart.SeamEdge, frame);
            // The ease is part of the seam: its body selects the seam, its inner edge sets its length.
            var (from, to) = cuts.EaseSpan(length);
            var edge = view.X((float)(cuts.EaseEnd ? from : to));
            if (cuts.Ease > 0 && MathF.Abs(x - edge) <= Edge)
                return new TimelineHit(TimelinePart.EaseEdge, frame);
            if (before > 0 && x >= left && x <= end || after > 0 && x >= start && x <= right ||
                cuts.Ease > 0 && x >= view.X((float)from) && x <= view.X((float)to))
                return new TimelineHit(TimelinePart.Seam, frame);
        }
        return frame >= 0 && frame <= length
            ? new TimelineHit(TimelinePart.ClipPart, frame, Cut: cuts.PartAt(frame, length))
            : new TimelineHit(TimelinePart.ClipRow, frame);
    }

    /// <summary>One bone's row: the nearest of its keys within a marker's reach (see <see cref="KeyFrames"/>), else the empty row.</summary>
    private TimelineHit HitBone(MotionLayer layer, string bone, TimelineView view, float x, float frame, int row, MotionKeyPlan? keys)
    {
        var best = float.MaxValue;
        var found = -1;
        foreach (var keyFrame in KeyFrames(layer, bone, keys))
        {
            var distance = MathF.Abs(x - view.X(keyFrame));
            if (distance <= Marker / 2 + 1 && distance < best)
            {
                best = distance;
                found = keyFrame;
            }
        }
        return found >= 0
            ? new TimelineHit(TimelinePart.BoneKey, frame, null, null, row, layer.Key, found, bone)
            : new TimelineHit(TimelinePart.BoneLane, frame, null, null, row, layer.Key, Bone: bone);
    }

    /// <summary>
    /// The frames of the keys drawn and grabbed on <paramref name="layer"/>'s own row, or with <paramref name="bone"/> on that bone's
    /// row. On the Motion keys layer with its plan <paramref name="keys"/>: its key poses, or the bone's planned keys, with a value or
    /// without. Otherwise (and while its keys are still found) the layer's keys, those holding the bone on a bone's row.
    /// </summary>
    public static IEnumerable<int> KeyFrames(MotionLayer layer, string? bone, MotionKeyPlan? keys) =>
        keys != null && MotionEdits.IsMotionKeys(layer)
            ? bone == null ? keys.Poses.Select(pose => pose.Frame) : keys.Of(bone).Select(key => key.Frame)
            : layer.Keys.Where(key => bone == null || key.Bones.ContainsKey(bone)).Select(key => key.Frame);

    /// <summary>
    /// Which part of one event's grab zones <paramref name="x"/> is in, or None. A sound that <paramref name="soundCuts"/> lets be cut has
    /// edges where its bar starts and where its audio ends (<paramref name="end"/>, its layout end).
    /// </summary>
    private TimelinePart PartAt(TimelineEvent ev, int end, TimelineView view, float x, Func<TimelineEvent, bool>? soundCuts = null)
    {
        var (left, right) = EventSpan(ev, end, view);
        if (ev.Duration <= 0 && ev.Magic == "C063" && soundCuts?.Invoke(ev) == true)
        {
            // The diamond on the start frame still moves the sound: its start edge is grabbed just right of it.
            var start = view.X(ev.Start) + Marker / 2;
            var stop = Math.Max(view.X(end), start + Marker);
            var inner = Math.Min(Edge, (stop - start) / 3);
            var nearStart = x > start && x <= start + inner;
            var nearStop = x >= stop - inner && x <= stop + Edge;
            if (nearStart && nearStop)
                return MathF.Abs(x - start) <= MathF.Abs(x - stop) ? TimelinePart.LeftEdge : TimelinePart.RightEdge;
            if (nearStart)
                return TimelinePart.LeftEdge;
            if (nearStop)
                return TimelinePart.RightEdge;
        }
        if (TimelineEdits.CanResize(ev) && ev.Duration > 0)
        {
            var edge = RightEdgeX(ev, view);
            // Inside the clip each edge takes at most a third, so a narrow clip can still be moved.
            var inner = Math.Min(Edge, (edge - left) / 3);
            var nearLeft = x >= left - Edge && x <= left + inner;
            var nearRight = x >= edge - inner && x <= edge + Edge;
            if (nearLeft && nearRight)
                return MathF.Abs(x - left) <= MathF.Abs(x - edge) ? TimelinePart.LeftEdge : TimelinePart.RightEdge;
            if (nearLeft)
                return TimelinePart.LeftEdge;
            if (nearRight)
                return TimelinePart.RightEdge;
        }
        return x >= left && x <= right ? TimelinePart.Body : TimelinePart.None;
    }
}
