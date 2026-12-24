using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// How the canvas draws an event and the bone layers: bars, markers and their badges, each layer's
/// weight and keys, and the bone rows of an unfolded layer. Stateless, so the canvas hands it what to draw.
/// </summary>
internal static class TimelinePainter
{
    private static readonly string LockGlyph = FontAwesomeIcon.Lock.ToIconString();
    // A face from the timeline's expression library.
    private static readonly string PackGlyph = FontAwesomeIcon.Book.ToIconString();
    private static readonly string PinGlyph = FontAwesomeIcon.Thumbtack.ToIconString();
    private static readonly string LinkGlyph = FontAwesomeIcon.Link.ToIconString();
    private const string BendsTag = "bends";

    /// <summary>
    /// What a sound clip shows besides its bar: the frame its solid part ends at (int.MaxValue while
    /// its file is read), a pin, its file's changes, and something to check (a sound that ends before
    /// its audio, or Keep looping on a file that plays once). <paramref name="FadeFrom"/> is the frame its fade out starts at, and
    /// <paramref name="CutFrom"/> to <paramref name="CutTo"/> the frames of audio a cut being dragged takes off; -1 for none.
    /// </summary>
    public readonly record struct SoundMark(int SolidEnd, bool Pinned, bool Changed, bool Check, int FadeFrom = -1, int CutFrom = -1, int CutTo = -1);

    /// <summary>
    /// A face's fades (<see cref="TimelineDocument.FadeOut"/>, <see cref="TimelineDocument.FadeIn"/>), in frames; -1 for none. Each is drawn as
    /// the fade's curve over the bar, falling for a fade out, rising for a fade in and cut off where the bar ends.
    /// </summary>
    public readonly record struct FaceMark(int OutFrom, int OutTo, int InFrom, int InTo);

    /// <summary> One face fade's curve from <paramref name="from"/> to <paramref name="to"/> between the bar's top and bottom. </summary>
    private static void FadeCurve(ImDrawListPtr drawList, TimelineView view, float trackLeft, int from, int to, float y0, float y1, bool rising,
        uint colour, float thickness)
    {
        var x0 = trackLeft + view.X(from);
        var x1 = trackLeft + view.X(to);
        var steps = Math.Clamp((int)((x1 - x0) / Theme.Scaled(3)), 4, 32);
        for (var i = 0; i <= steps; i++)
        {
            var weight = TimelineDocument.FadeWeight(i / (float)steps);
            drawList.PathLineTo(new Vector2(x0 + (x1 - x0) * i / steps, rising ? y1 - weight * (y1 - y0) : y0 + weight * (y1 - y0)));
        }
        drawList.PathStroke(colour, ImDrawFlags.None, thickness);
    }

    /// <summary> Diagonal hatching over a cut being dragged: the audio it takes off. </summary>
    private static void Hatched(ImDrawListPtr drawList, float x0, float y0, float x1, float y1, uint colour, float thickness)
    {
        if (x1 <= x0)
            return;
        var step = Theme.Scaled(6);
        var height = y1 - y0;
        drawList.PushClipRect(new Vector2(x0, y0), new Vector2(x1, y1), true);
        for (var x = x0 - height; x < x1; x += step)
            drawList.AddLine(new Vector2(x, y1), new Vector2(x + height, y0), colour, thickness);
        drawList.PopClipRect();
        drawList.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), colour, 0, ImDrawFlags.None, thickness);
    }

    /// <summary>
    /// The Motion band of a prop's view: a hatched bar over the whole clip, which no drag moves, with what the prop's motion
    /// starts from (<paramref name="label"/>) on it; outlined in the accent while it is the selection.
    /// </summary>
    public static void DrawMotionBand(ImDrawListPtr drawList, TimelineGeometry geometry, TimelineView view, Vector2 min, Vector2 max, float trackLeft,
        int length, string label, bool selected, bool hot)
    {
        var pad = Theme.Scaled(2);
        var rounding = Theme.Scaled(3);
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var top = min.Y + geometry.RowTop(TimelineLayout.MotionBandRow);
        var height = geometry.RowHeight(TimelineLayout.MotionBandRow);
        var y0 = top + pad;
        var y1 = top + height - pad;
        var x0 = trackLeft + view.X(0);
        var x1 = Math.Max(trackLeft + view.X(length), x0 + 1);
        if (y1 < min.Y || y0 > max.Y || x1 < trackLeft || x0 > max.X)
            return;
        var colour = TimelineWindowViews.LaneColour(TimelineLane.Motion);
        drawList.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(colour, hot ? .2f : .12f)), rounding);
        // The hatching keeps its place on the bar while the view scrolls, and only the lines in view are drawn.
        var step = Theme.Scaled(8);
        var rise = y1 - y0;
        var from = Math.Max(x0, trackLeft);
        var to = Math.Min(x1, max.X);
        var hatch = TimelineUi.U32(Theme.WithAlpha(colour, hot ? .4f : .28f));
        drawList.PushClipRect(new Vector2(from, y0), new Vector2(to, y1), true);
        for (var x = x0 - rise + MathF.Max(0, MathF.Floor((from - x0) / step)) * step; x < to; x += step)
            drawList.AddLine(new Vector2(x, y1), new Vector2(x + rise, y0), hatch, line);
        drawList.PopClipRect();
        drawList.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(colour, .9f)), rounding, ImDrawFlags.None, line);
        if (selected)
            drawList.AddRect(new Vector2(x0 - 1, y0 - 1), new Vector2(x1 + 1, y1 + 1), TimelineUi.U32(Theme.Accent), rounding, ImDrawFlags.None, Theme.Scaled(2));
        var labelLeft = from + Theme.Scaled(4);
        var labelRight = x1 - Theme.Scaled(4);
        if (labelRight - labelLeft > Theme.Scaled(18))
        {
            drawList.PushClipRect(new Vector2(labelLeft, y0), new Vector2(labelRight, y1), true);
            drawList.AddText(new Vector2(labelLeft, top + (height - ImGui.GetFontSize()) / 2), TimelineUi.U32(Theme.Text), label);
            drawList.PopClipRect();
        }
    }

    /// <summary> A dashed outline: what a random sound may still play after its shortest alternative ends. </summary>
    private static void DashedOutline(ImDrawListPtr drawList, float x0, float y0, float x1, float y1, uint colour, float thickness)
    {
        var dash = Theme.Scaled(4);
        var gap = Theme.Scaled(3);
        for (var x = x0; x < x1; x += dash + gap)
        {
            var end = Math.Min(x + dash, x1);
            drawList.AddLine(new Vector2(x, y0), new Vector2(end, y0), colour, thickness);
            drawList.AddLine(new Vector2(x, y1), new Vector2(end, y1), colour, thickness);
        }
        drawList.AddLine(new Vector2(x1, y0), new Vector2(x1, y1), colour, thickness);
    }

    /// <summary>
    /// Whether <paramref name="ev"/> is a face from the timeline's expression library, marked with a
    /// book; unmarked until the catalog knows which faces are always loaded.
    /// </summary>
    public static bool FromPack(TimelineEditor current, TimelineEvent ev) =>
        current.ResidentMotions is { } resident && TimelineEdits.FromPack(current.Document, ev, resident);

    /// <summary>
    /// One event: a clip is a filled bar over its duration, a marker a diamond on its frame, and a
    /// sound also shows how long its file plays: solid to its shortest alternative, dashed to its
    /// longest. Selected events get an accent outline, locked ones are dimmed with a lock, pinned
    /// sounds get a pin, conditional ones a small dot, a changed look or sound an accent dot and a
    /// sound with something to check an amber one.
    /// </summary>
    public static void DrawEvent(ImDrawListPtr drawList, TimelineEditor current, TimelineEvent ev, string label, int end,
        TimelineGeometry geometry, TimelineView view, float trackLeft, float y0, float y1, bool hot, SoundMark? sound = null, FaceMark? face = null)
    {
        var (left, right) = geometry.EventSpan(ev, end, view);
        var x0 = trackLeft + left;
        var x1 = trackLeft + right;
        var colour = TimelineWindowViews.LaneColour(ev.Lane);
        var locked = ev.Access == TimelineAccess.Locked;
        var selected = current.IsSelected(ev.Key);
        var rounding = Theme.Scaled(3);
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var middle = (y0 + y1) / 2;
        var fontSize = ImGui.GetFontSize();
        float labelLeft, labelRight, badgeX;
        if (ev.Duration > 0)
        {
            var edge = Math.Max(trackLeft + geometry.RightEdgeX(ev, view), x0 + 1);
            var inset = (y1 - y0) * .25f;
            if (x1 > edge + 1)
                drawList.AddRectFilled(new Vector2(edge, y0 + inset), new Vector2(x1, y1 - inset), TimelineUi.U32(Theme.WithAlpha(colour, .2f)), rounding);
            drawList.AddRectFilled(new Vector2(x0, y0), new Vector2(edge, y1), TimelineUi.U32(Theme.WithAlpha(colour, locked ? .24f : hot ? .8f : .6f)), rounding);
            drawList.AddRect(new Vector2(x0, y0), new Vector2(edge, y1), TimelineUi.U32(Theme.WithAlpha(colour, locked ? .45f : .95f)), rounding, ImDrawFlags.None, line);
            if (face is { } fades)
            {
                var curve = TimelineUi.U32(Theme.WithAlpha(Theme.Text, .85f));
                drawList.PushClipRect(new Vector2(x0, y0), new Vector2(edge, y1), true);
                if (fades.OutTo > fades.OutFrom && fades.OutFrom >= 0)
                    FadeCurve(drawList, view, trackLeft, fades.OutFrom, fades.OutTo, y0, y1, false, curve, line);
                if (fades.InTo > fades.InFrom && fades.InFrom >= 0)
                    FadeCurve(drawList, view, trackLeft, fades.InFrom, fades.InTo, y0, y1, true, curve, line);
                drawList.PopClipRect();
            }
            if (selected)
                drawList.AddRect(new Vector2(x0 - 1, y0 - 1), new Vector2(edge + 1, y1 + 1), TimelineUi.U32(Theme.Accent), rounding, ImDrawFlags.None, Theme.Scaled(2));
            labelLeft = x0 + Theme.Scaled(4);
            labelRight = edge - Theme.Scaled(4);
            badgeX = edge - Theme.Scaled(5);
        }
        else
        {
            var centre = trackLeft + view.X(ev.Start);
            var half = Math.Min((y1 - y0) / 2, Theme.Scaled(7));
            // A random sound is solid while every alternative plays, dashed while only the longer ones do.
            var solid = sound is { SolidEnd: var solidEnd and < int.MaxValue } ? Math.Clamp(trackLeft + view.X(solidEnd), centre, x1) : x1;
            if (solid > centre + half + 1)
                drawList.AddRectFilled(new Vector2(centre, middle - half * .6f), new Vector2(solid, middle + half * .6f),
                    TimelineUi.U32(Theme.WithAlpha(colour, hot ? .32f : .22f)), rounding);
            if (x1 > solid + 1)
                DashedOutline(drawList, Math.Max(solid, centre + half), middle - half * .6f, x1, middle + half * .6f,
                    TimelineUi.U32(Theme.WithAlpha(colour, hot ? .7f : .5f)), line);
            if (sound is { FadeFrom: >= 0 } fading)
            {
                // The fade out: a slope from the bar's top where it starts down to its end.
                var fadeX = Math.Clamp(trackLeft + view.X(fading.FadeFrom), centre, x1);
                if (x1 > fadeX + 1)
                    drawList.AddLine(new Vector2(fadeX, middle - half * .6f), new Vector2(x1, middle + half * .6f), TimelineUi.U32(Theme.WithAlpha(colour, .95f)), line);
            }
            if (sound is { CutFrom: >= 0, CutTo: var cutTo } cutting && cutTo > cutting.CutFrom)
                Hatched(drawList, trackLeft + view.X(cutting.CutFrom), middle - half * .6f, trackLeft + view.X(cutTo), middle + half * .6f,
                    TimelineUi.U32(Theme.WithAlpha(colour, .6f)), line);
            if (selected)
            {
                var ring = half + Theme.Scaled(2);
                drawList.AddQuadFilled(new Vector2(centre, middle - ring), new Vector2(centre + ring, middle), new Vector2(centre, middle + ring),
                    new Vector2(centre - ring, middle), TimelineUi.U32(Theme.Accent));
            }
            drawList.AddQuadFilled(new Vector2(centre, middle - half), new Vector2(centre + half, middle), new Vector2(centre, middle + half),
                new Vector2(centre - half, middle), TimelineUi.U32(Theme.WithAlpha(colour, locked ? .5f : hot ? 1 : .9f)));
            labelLeft = centre + half + Theme.Scaled(4);
            labelRight = x1 - Theme.Scaled(3);
            badgeX = centre + half;
        }
        if (locked && labelRight - labelLeft > Theme.Scaled(14))
        {
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize * .8f, new Vector2(labelLeft, middle - fontSize * .4f), TimelineUi.U32(Theme.Muted), LockGlyph);
            labelLeft += fontSize;
        }
        if (FromPack(current, ev) && labelRight - labelLeft > Theme.Scaled(14))
        {
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize * .8f, new Vector2(labelLeft, middle - fontSize * .4f), TimelineUi.U32(Theme.Text), PackGlyph);
            labelLeft += fontSize;
        }
        if ((ev.LipsOf != null || ev.HitsOf != null) && labelRight - labelLeft > Theme.Scaled(14))
        {
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize * .8f, new Vector2(labelLeft, middle - fontSize * .4f), TimelineUi.U32(Theme.Text), LinkGlyph);
            labelLeft += fontSize;
        }
        if (sound is { Pinned: true } && labelRight - labelLeft > Theme.Scaled(14))
        {
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize * .8f, new Vector2(labelLeft, middle - fontSize * .4f), TimelineUi.U32(Theme.Text), PinGlyph);
            labelLeft += fontSize;
        }
        if (labelRight - labelLeft > Theme.Scaled(18))
        {
            drawList.PushClipRect(new Vector2(labelLeft, y0), new Vector2(labelRight, y1), true);
            drawList.AddText(new Vector2(labelLeft, middle - fontSize / 2), TimelineUi.U32(locked ? Theme.Muted : Theme.Text), label);
            // A prop on a game prop slot keeps the picker's tag.
            if (ev.Source?.Slot != null)
                drawList.AddText(new Vector2(labelLeft + ImGui.CalcTextSize(label).X + Theme.Gap, middle - fontSize / 2), TimelineUi.U32(Theme.Muted), BendsTag);
            drawList.PopClipRect();
        }
        var dot = badgeX;
        if (ev.Conditional)
        {
            drawList.AddCircleFilled(new Vector2(dot, y0 + Theme.Scaled(3)), Theme.Scaled(2.5f), TimelineUi.U32(Theme.Info));
            dot -= Theme.Scaled(7);
        }
        if (ev.Look != null || sound is { Changed: true })
        {
            drawList.AddCircleFilled(new Vector2(dot, y0 + Theme.Scaled(3)), Theme.Scaled(2.5f), TimelineUi.U32(Theme.Accent));
            dot -= Theme.Scaled(7);
        }
        if (sound is { Check: true })
            drawList.AddCircleFilled(new Vector2(dot, y0 + Theme.Scaled(3)), Theme.Scaled(2.5f), TimelineUi.U32(Theme.Warning));
    }

    /// <summary>
    /// Each bone layer: a faint bar over its frames with its weight drawn on it, rising over the fade in
    /// and falling over the fade out; its keys as diamonds (the Motion keys layer's key poses, see
    /// <see cref="TimelineGeometry.KeyFrames"/>); and, when it is selected or under the pointer, handles where
    /// the fades end. A layer turned off is dimmed. <paramref name="loop"/> is the motion's loop length as the evaluator wraps keys
    /// round it (<see cref="BonePosing.LoopFrames"/>), 0 for a clip that plays once. An impact layer has a thin tick at each hit it
    /// found (<paramref name="ticks"/>, by layer key).
    /// </summary>
    public static void DrawLayers(ImDrawListPtr drawList, TimelineEditor current, TimelineDocument doc, TimelineLayout layout,
        TimelineGeometry geometry, TimelineView view, Vector2 min, Vector2 max, float trackLeft, float rowsTop, float loop, TimelineHit hit,
        IReadOnlySet<string>? synced = null, Func<string, ImmutableArray<int>>? ticks = null)
    {
        var pad = Theme.Scaled(2);
        var rounding = Theme.Scaled(3);
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var fontSize = ImGui.GetFontSize();
        var pickedFrames = current.PickedKeys.Frames;
        var plan = current.KeyPlan;
        MotionRepeat? source = null;
        for (var index = 0; index < layout.LayerCount; index++)
        {
            if (doc.Motion[index] is { Repeat: { } repeat } shown && current.SelectedLayer == shown.Key)
                source = repeat;
            var layer = MotionEdits.Shown(doc.Motion[index], doc.Length);
            var top = min.Y + geometry.RowTop(layout.LayerRow(index));
            var height = geometry.RowHeight(layout.LayerRow(index));
            if (top + height >= rowsTop && top <= max.Y)
                DrawClosePiece(drawList, current, doc.Motion[index], doc.Length, view, top, height, trackLeft, hit);
            if (top + height < rowsTop || top > max.Y || layer.End < view.First || layer.Start > view.Last)
                continue;
            var y0 = top + pad;
            var y1 = top + height - pad;
            var x0 = trackLeft + view.X(layer.Start);
            var x1 = Math.Max(trackLeft + view.X(layer.End), x0 + 1);
            var fadeInX = Math.Clamp(trackLeft + view.X(layer.Start + layer.FadeIn), x0, x1);
            var fadeOutX = Math.Clamp(trackLeft + view.X(layer.End - layer.FadeOut), fadeInX, x1);
            var colour = TimelineWindowViews.LayerColour(layer.Kind);
            var selected = current.SelectedLayer == layer.Key;
            var hot = hit.OnLayer && hit.Layer == layer.Key;
            var alpha = layer.Enabled ? 1f : .4f;
            drawList.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(colour, .14f * alpha)), rounding);
            drawList.AddQuadFilled(new Vector2(x0, y1), new Vector2(fadeInX, y0), new Vector2(fadeOutX, y0), new Vector2(x1, y1),
                TimelineUi.U32(Theme.WithAlpha(colour, (hot ? .62f : .46f) * alpha)));
            DrawSeamCap(drawList, doc.Motion[index], doc.Length, layer.Start, layer.End, view, trackLeft, y0, y1, colour, alpha, rounding);
            // A layer synced with another actor's clip has its outline tinted.
            var edge = layer.Sync is { } sync && synced?.Contains(sync) == true ? Vector4.Lerp(colour, Theme.Success, .6f) : colour;
            drawList.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(edge, .9f * alpha)), rounding, ImDrawFlags.None, line);
            if (selected)
                drawList.AddRect(new Vector2(x0 - 1, y0 - 1), new Vector2(x1 + 1, y1 + 1), TimelineUi.U32(Theme.Accent), rounding, ImDrawFlags.None, Theme.Scaled(2));
            if (layer.Fix?.Kind is MotionFixKind.NaturalJoints or MotionFixKind.Clipping && current.JointMarks is { } jointMarks && jointMarks.TryGetValue(layer.Key, out var marks))
                DrawJointMarks(drawList, layer.Fix.Kind, marks, view, trackLeft, x0, x1, y0, y1, alpha);
            if (layer.Kind == MotionLayerKind.Impact && ticks?.Invoke(layer.Key) is { IsDefaultOrEmpty: false } hits)
                foreach (var frame in hits)
                {
                    var x = TimelineUi.Crisp(trackLeft + view.X(frame));
                    if (x >= x0 && x <= x1 && x >= trackLeft && x <= max.X)
                        drawList.AddLine(new Vector2(x, y0 + Theme.Scaled(2)), new Vector2(x, y1 - Theme.Scaled(2)), TimelineUi.U32(Theme.WithAlpha(Theme.Text, .7f * alpha)), line);
                }
            var labelLeft = Math.Max(x0, trackLeft) + Theme.Scaled(4);
            var labelRight = x1 - Theme.Scaled(4);
            if (labelRight - labelLeft > Theme.Scaled(18))
            {
                drawList.PushClipRect(new Vector2(labelLeft, y0), new Vector2(labelRight, y1), true);
                drawList.AddText(new Vector2(labelLeft, top + (height - fontSize) / 2), TimelineUi.U32(layer.Enabled ? Theme.Text : Theme.Muted),
                    TimelineWindowViews.LayerLabel(layer));
                drawList.PopClipRect();
            }
            // The weight line over the bar, full while its weight is edited (its keys then pause and fade), faint otherwise.
            var weighing = current.WeightLayer == layer.Key && MotionEdits.TakesWeights(layer);
            if (weighing || !layer.Weights.IsEmpty)
                DrawWeight(drawList, layer, geometry, view, layout.LayerRow(index), min.Y, trackLeft, max.X, weighing, current.SelectedWeightPoint, hit, alpha);
            var keyAlpha = weighing ? alpha * .35f : alpha;
            var middle = (y0 + y1) / 2;
            var half = Math.Min((y1 - y0) / 2, Theme.Scaled(5));
            // A Near keys offset: a faint band over the frames each key reaches, inside the layer, round a loop's seam too.
            if (layer.Reach > 0)
                foreach (var key in layer.Keys)
                    foreach (var (reachFrom, reachTo) in MotionEvaluator.NearSpans(layer, key.Frame, loop))
                    {
                        var bandLeft = Math.Max(trackLeft + view.X(reachFrom), x0);
                        var bandRight = Math.Min(trackLeft + view.X(reachTo), x1);
                        if (bandRight > bandLeft)
                            drawList.AddRectFilled(new Vector2(bandLeft, y0 + Theme.Scaled(2)), new Vector2(bandRight, y1 - Theme.Scaled(2)),
                                TimelineUi.U32(Theme.WithAlpha(colour, .3f * keyAlpha)), rounding);
                    }
            foreach (var (frame, shape) in RowKeys(layer, null, plan))
            {
                var x = trackLeft + view.X(frame);
                if (x < trackLeft - half || x > max.X + half)
                    continue;
                // A whole picked key gets a full ring, a key with only bones picked a faint one.
                if (selected && pickedFrames.Contains(frame))
                    DrawKeyMark(drawList, shape, x, middle, half + Theme.Scaled(2),
                        TimelineUi.U32(current.IsPicked(layer.Key, frame) ? Theme.Accent : Theme.WithAlpha(Theme.Accent, .45f)));
                // A key outside the layer still shapes the curve but never applies on its own.
                var inside = frame >= layer.Start && frame <= layer.End;
                var hotKey = hot && hit.Part == TimelinePart.LayerKey && hit.KeyFrame == frame;
                DrawKeyMark(drawList, shape, x, middle, half, TimelineUi.U32(Theme.WithAlpha(Theme.Text, (inside ? hotKey ? 1 : .88f : .4f) * keyAlpha)));
            }
            if (layer.Mouth is { Keys.IsEmpty: false } mouth)
                DrawMouthKeys(drawList, current, layer, mouth, view, trackLeft, max.X, middle, hot, hit, colour, keyAlpha);
            // A match or a close loop has no fades to drag: its blend is its own. Nor has a row editing its weight, nor the Motion keys layer.
            if ((selected || hot) && !MotionEdits.IsAnchored(layer) && !weighing && !MotionEdits.IsMotionKeys(layer))
            {
                var radius = Theme.Scaled(3);
                drawList.AddCircleFilled(new Vector2(fadeInX, y0), radius,
                    TimelineUi.U32(hot && hit.Part == TimelinePart.LayerFadeIn ? Theme.Accent : Theme.WithAlpha(Theme.Text, .8f)));
                drawList.AddCircleFilled(new Vector2(fadeOutX, y0), radius,
                    TimelineUi.U32(hot && hit.Part == TimelinePart.LayerFadeOut ? Theme.Accent : Theme.WithAlpha(Theme.Text, .8f)));
            }
        }
        // A selected repeat's source: the frames it plays, shaded faintly over the rows.
        if (source != null)
        {
            var shadeLeft = Math.Max(trackLeft + view.X(source.From), trackLeft);
            var shadeRight = Math.Min(trackLeft + view.X(source.To), max.X);
            if (shadeRight > shadeLeft)
                drawList.AddRectFilled(new Vector2(shadeLeft, rowsTop), new Vector2(shadeRight, max.Y),
                    TimelineUi.U32(Theme.WithAlpha(TimelineWindowViews.LayerColour(MotionLayerKind.Repeat), .08f)));
        }
        DrawBoneRows(drawList, current, doc, layout, geometry, view, min, max, trackLeft, rowsTop, hit, plan);
        if (current.KeyBox is var (from, to, first, last))
        {
            var corner = new Vector2(trackLeft + view.X(from), Math.Max(rowsTop, min.Y + geometry.RowTop(first)));
            var end = new Vector2(Math.Max(trackLeft + view.X(to), corner.X + 1), Math.Max(corner.Y, min.Y + geometry.RowTop(last) + geometry.RowHeight(last)));
            drawList.AddRectFilled(corner, end, TimelineUi.U32(Theme.WithAlpha(Theme.Accent, .12f)));
            drawList.AddRect(corner, end, TimelineUi.U32(Theme.WithAlpha(Theme.Accent, .7f)), 0, ImDrawFlags.None, line);
        }
    }

    /// <summary>
    /// A centered close loop changes the clip's first frames as well as its last, which its bar shows: this is the thin matching
    /// piece over frame 0, drawn as the bar is but unlabeled and not grabbed. Nothing for any other layer.
    /// </summary>
    private static void DrawClosePiece(ImDrawListPtr drawList, TimelineEditor current, MotionLayer layer, int length, TimelineView view,
        float top, float row, float trackLeft, TimelineHit hit)
    {
        if (layer.Fix is not { Kind: MotionFixKind.CloseLoop, Placement: JoinPlacement.Centered })
            return;
        var (pieceStart, pieceEnd) = MotionFixes.CloseSpans(layer, length).Start;
        if (pieceEnd <= pieceStart || pieceEnd < view.First || pieceStart > view.Last)
            return;
        var pad = Theme.Scaled(2);
        var rounding = Theme.Scaled(3);
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var colour = TimelineWindowViews.LayerColour(layer.Kind);
        var alpha = layer.Enabled ? 1f : .4f;
        var hot = hit.OnLayer && hit.Layer == layer.Key;
        var x0 = trackLeft + view.X(pieceStart);
        var x1 = Math.Max(trackLeft + view.X(pieceEnd), x0 + 1);
        var y0 = top + pad;
        var y1 = top + row - pad;
        drawList.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(colour, (hot ? .62f : .46f) * alpha)), rounding);
        DrawSeamCap(drawList, layer, length, pieceStart, pieceEnd, view, trackLeft, y0, y1, colour, alpha, rounding);
        drawList.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), TimelineUi.U32(Theme.WithAlpha(colour, .9f * alpha)), rounding, ImDrawFlags.None, line);
        if (current.SelectedLayer == layer.Key)
            drawList.AddRect(new Vector2(x0 - 1, y0 - 1), new Vector2(x1 + 1, y1 + 1), TimelineUi.U32(Theme.Accent), rounding, ImDrawFlags.None, Theme.Scaled(2));
    }

    /// <summary>
    /// A close loop's or a match's Smooth seam over the part of its bar from <paramref name="barStart"/> to <paramref name="barEnd"/>:
    /// a cap across the frames it smooths there (<see cref="MotionFixes.SeamSpans"/>), in the bar's colour, stronger. Nothing
    /// for any other layer, or where it smooths no frames.
    /// </summary>
    private static void DrawSeamCap(ImDrawListPtr drawList, MotionLayer stored, int length, int barStart, int barEnd, TimelineView view,
        float trackLeft, float y0, float y1, Vector4 colour, float alpha, float rounding)
    {
        if (stored.Fix?.Kind is not (MotionFixKind.CloseLoop or MotionFixKind.MatchLoop))
            return;
        var (endSpan, startSpan) = MotionFixes.SeamSpans(stored, length);
        foreach (var (from, to) in (ReadOnlySpan<(int, int)>)[endSpan, startSpan])
        {
            var (capFrom, capTo) = (Math.Max(from, barStart), Math.Min(to, barEnd));
            if (capTo <= capFrom)
                continue;
            var left = trackLeft + view.X(capFrom);
            var right = Math.Max(trackLeft + view.X(capTo), left + 1);
            drawList.AddRectFilled(new Vector2(left, y0), new Vector2(right, y1), TimelineUi.U32(Theme.WithAlpha(colour, .75f * alpha)), rounding);
        }
    }

    /// <summary>
    /// A layer's weight over its bar on <paramref name="row"/>: a line from 0 at the row's bottom to 100% at its top, sampled
    /// every two pixels in view, and while it is edited a diamond per point, the one under the pointer lit and the one at
    /// <paramref name="picked"/> filled.
    /// </summary>
    private static void DrawWeight(ImDrawListPtr drawList, MotionLayer layer, TimelineGeometry geometry, TimelineView view, int row, float minY,
        float trackLeft, float maxX, bool editing, int? picked, TimelineHit hit, float alpha) =>
        DrawWeightLine(drawList, layer.Weights, 0, layer.Start, layer.End, frame => MotionEvaluator.WeightAt(layer, frame), geometry, view, row, minY,
            trackLeft, maxX, editing, picked, frame => hit.Part == TimelinePart.WeightPoint && hit.Layer == layer.Key && hit.KeyFrame == frame, alpha);

    /// <summary>
    /// The weight of lips made from a sound over their bar on <paramref name="row"/>, as a layer's is drawn: full while it is edited, faint
    /// otherwise.
    /// </summary>
    public static void DrawLipWeight(ImDrawListPtr drawList, TimelineEvent lips, TimelineGeometry geometry, TimelineView view, int row, float minY,
        float trackLeft, float maxX, bool editing, int? picked, TimelineHit hit) =>
        DrawWeightLine(drawList, LipWeights.OnLips(lips), lips.Start, lips.Start, lips.Start + lips.Duration, frame => LipWeights.At(lips, frame - lips.Start),
            geometry, view, row, minY, trackLeft, maxX, editing, picked,
            frame => hit.Part == TimelinePart.WeightPoint && hit.Layer == null && hit.Key == lips.Key && hit.KeyFrame == frame, 1);

    /// <summary>
    /// A weight line from <paramref name="start"/> to <paramref name="end"/> (timeline frames) on <paramref name="row"/>: <paramref name="weightAt"/>
    /// sampled every two pixels in view, and while it is edited a diamond per point (its frame plus <paramref name="offset"/>), the one
    /// <paramref name="hot"/> names lit and the one at <paramref name="picked"/> filled.
    /// </summary>
    private static void DrawWeightLine(ImDrawListPtr drawList, ImmutableArray<MotionWeight> points, int offset, float start, float end, Func<float, float> weightAt,
        TimelineGeometry geometry, TimelineView view, int row, float minY, float trackLeft, float maxX, bool editing, int? picked, Func<int, bool> hot, float alpha)
    {
        var from = Math.Max(trackLeft + view.X(start), trackLeft);
        var to = Math.Min(trackLeft + view.X(end), maxX);
        if (to <= from)
            return;
        var colour = TimelineUi.U32(Theme.WithAlpha(editing ? Theme.Accent : Theme.Text, (editing ? .95f : .35f) * alpha));
        var thickness = editing ? Theme.Scaled(1.5f) : Math.Max(1, MathF.Floor(Theme.Scale));
        var step = Math.Max(1, Theme.Scaled(2));
        Vector2? previous = null;
        for (var x = from; ; x += step)
        {
            var at = Math.Min(x, to);
            var point = new Vector2(at, minY + geometry.WeightY(row, weightAt(view.FrameAt(at - trackLeft))));
            if (previous is { } last)
                drawList.AddLine(last, point, colour, thickness);
            previous = point;
            if (at >= to)
                break;
        }
        if (!editing)
            return;
        var half = geometry.WeightInset(row);
        foreach (var weight in points)
        {
            var x = trackLeft + view.X(offset + weight.Frame);
            if (x < trackLeft - half || x > maxX + half)
                continue;
            var y = minY + geometry.WeightY(row, weight.Value);
            if (hot(weight.Frame))
                DrawKeyMark(drawList, KeyShape.Diamond, x, y, half + Theme.Scaled(1.5f), TimelineUi.U32(Theme.Accent));
            DrawKeyMark(drawList, KeyShape.Diamond, x, y, half, TimelineUi.U32(Theme.WithAlpha(weight.Frame == picked ? Theme.Accent : Theme.Text, alpha)));
        }
    }

    /// <summary>
    /// A mouth shapes layer's keys: a chip per key centred on its frame with its shape's letters, lit under the pointer, ringed when
    /// selected, faint outside the layer, and faded with <paramref name="alpha"/> (the keys' while the weight is edited).
    /// </summary>
    private static void DrawMouthKeys(ImDrawListPtr drawList, TimelineEditor current, MotionLayer layer, MotionMouth mouth, TimelineView view,
        float trackLeft, float maxX, float middle, bool hot, TimelineHit hit, Vector4 colour, float alpha)
    {
        var padX = Theme.Scaled(3);
        var rounding = Theme.Scaled(3);
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var halfHeight = ImGui.GetFontSize() / 2 + Theme.Scaled(1);
        var picked = current.SelectedLayer == layer.Key ? current.SelectedMouthKey : null;
        foreach (var key in mouth.Keys)
        {
            var x = trackLeft + view.X(key.Frame);
            var text = MouthShapesViews.Chip(key.Shape);
            var size = ImGui.CalcTextSize(text);
            var halfWidth = Math.Max(size.X / 2 + padX, halfHeight);
            if (x + halfWidth < trackLeft || x - halfWidth > maxX)
                continue;
            var from = new Vector2(x - halfWidth, middle - halfHeight);
            var to = new Vector2(x + halfWidth, middle + halfHeight);
            var shown = (key.Frame >= layer.Start && key.Frame <= layer.End ? 1 : .45f) * alpha;
            var lit = hot && hit.Part == TimelinePart.MouthKey && hit.KeyFrame == key.Frame;
            drawList.AddRectFilled(from, to, TimelineUi.U32(Theme.WithAlpha(Theme.PanelBg, .92f * shown)), rounding);
            drawList.AddRect(from, to, TimelineUi.U32(Theme.WithAlpha(lit ? Theme.Text : colour, shown)), rounding, ImDrawFlags.None, line);
            if (picked == key.Frame)
                drawList.AddRect(from - Vector2.One * 2, to + Vector2.One * 2, TimelineUi.U32(Theme.WithAlpha(Theme.Accent, alpha)), rounding,
                    ImDrawFlags.None, Theme.Scaled(2));
            drawList.AddText(new Vector2(x - size.X / 2, middle - size.Y / 2), TimelineUi.U32(Theme.WithAlpha(Theme.Text, shown)), text);
        }
    }

    private enum KeyShape : byte { Diamond, Circle, Square }

    /// <summary>A hold is a square, a key with its own ease a circle, a key going the layer's way a diamond.</summary>
    private static KeyShape KeyShapeOf(MotionLayer layer, MotionKey key) =>
        MotionEvaluator.KeyEase(layer, key) == MotionInterpolation.Step ? KeyShape.Square : key.Ease != null ? KeyShape.Circle : KeyShape.Diamond;

    /// <summary>
    /// The keys drawn on <paramref name="layer"/>'s own row, or with <paramref name="bone"/> on that bone's, in frame order: the frames of
    /// <see cref="TimelineGeometry.KeyFrames"/>, each with its key's shape. A Motion keys key without a value goes the layer's way. One
    /// pass: the layer's keys and the plan's are both in frame order.
    /// </summary>
    private static IEnumerable<(int Frame, KeyShape Shape)> RowKeys(MotionLayer layer, string? bone, MotionKeyPlan? plan)
    {
        if (plan == null || !MotionEdits.IsMotionKeys(layer))
        {
            foreach (var key in layer.Keys)
                if (bone == null || key.Bones.ContainsKey(bone))
                    yield return (key.Frame, KeyShapeOf(layer, key));
            yield break;
        }
        var keys = layer.Keys;
        var layerShape = layer.Interpolation == MotionInterpolation.Step ? KeyShape.Square : KeyShape.Diamond;
        var at = 0;
        foreach (var frame in TimelineGeometry.KeyFrames(layer, bone, plan))
        {
            while (at < keys.Length && keys[at].Frame < frame)
                at++;
            yield return (frame, at < keys.Length && keys[at].Frame == frame ? KeyShapeOf(layer, keys[at]) : layerShape);
        }
    }

    /// <summary>
    /// A Natural joints or Fix clipping layer's marks inside its bar: corrected frames in the warning colour, frames where a hand or foot
    /// moved, or a hand stayed in the body, in the error colour, each with its tooltip by the fix's <paramref name="kind"/>.
    /// </summary>
    private static void DrawJointMarks(ImDrawListPtr drawList, MotionFixKind kind, NaturalMarks marks, TimelineView view, float trackLeft, float x0, float x1, float y0, float y1, float alpha)
    {
        var inset = Theme.Scaled(3);
        foreach (var span in marks.Spans)
        {
            var left = Math.Max(x0, trackLeft + view.X(span.First));
            var right = Math.Min(x1, Math.Max(trackLeft + view.X(span.Last + 1), left + Theme.Scaled(2)));
            if (right <= left)
                continue;
            var (from, to) = (new Vector2(left, y0 + inset), new Vector2(right, y1 - inset));
            drawList.AddRectFilled(from, to, TimelineUi.U32(Theme.WithAlpha(span.Moved ? Theme.Error : Theme.Warning, .85f * alpha)), Theme.Scaled(2));
            if (ImGui.IsMouseHoveringRect(from, to))
                ImGui.SetTooltip(TimelineWindowViews.MarkTip(kind, span));
        }
    }

    private static void DrawKeyMark(ImDrawListPtr drawList, KeyShape shape, float x, float y, float half, uint colour)
    {
        switch (shape)
        {
            case KeyShape.Square:
                var side = half * .8f;
                drawList.AddRectFilled(new Vector2(x - side, y - side), new Vector2(x + side, y + side), colour);
                break;
            case KeyShape.Circle:
                drawList.AddCircleFilled(new Vector2(x, y), half * .9f, colour);
                break;
            default:
                drawList.AddQuadFilled(new Vector2(x, y - half), new Vector2(x + half, y), new Vector2(x, y + half), new Vector2(x - half, y), colour);
                break;
        }
    }

    /// <summary>
    /// An unfolded layer's bone rows: a thin line over the layer's frames and the bone's own keys, smaller
    /// than the layer's (on the Motion keys layer the bone's planned keys, <paramref name="plan"/>). The selected one
    /// gets a ring, and so does each bone's part of a selected whole key.
    /// </summary>
    private static void DrawBoneRows(ImDrawListPtr drawList, TimelineEditor current, TimelineDocument doc, TimelineLayout layout,
        TimelineGeometry geometry, TimelineView view, Vector2 min, Vector2 max, float trackLeft, float rowsTop, TimelineHit hit, MotionKeyPlan? plan)
    {
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        for (var row = layout.MotionFirstRow; row < layout.MotionFirstRow + layout.MotionRows; row++)
        {
            if (layout.BoneAt(row) is not { } entry)
                continue;
            var top = min.Y + geometry.RowTop(row);
            if (top + geometry.Row < rowsTop || top > max.Y)
                continue;
            var layer = doc.Motion[entry.Layer];
            var colour = TimelineWindowViews.LayerColour(layer.Kind);
            var alpha = layer.Enabled ? 1f : .4f;
            var middle = top + geometry.Row / 2;
            var x0 = trackLeft + view.X(layer.Start);
            var x1 = Math.Max(trackLeft + view.X(layer.End), x0 + 1);
            drawList.AddLine(new Vector2(x0, middle), new Vector2(x1, middle), TimelineUi.U32(Theme.WithAlpha(colour, .45f * alpha)), line);
            var half = Math.Min(geometry.Row / 2 - Theme.Scaled(2), Theme.Scaled(4));
            var selectedLayer = current.SelectedLayer == layer.Key;
            foreach (var (frame, shape) in RowKeys(layer, entry.Bone, plan))
            {
                var x = trackLeft + view.X(frame);
                if (x < trackLeft - half || x > max.X + half)
                    continue;
                var bonePicked = selectedLayer && current.IsPicked(layer.Key, frame, entry.Bone);
                if (bonePicked || selectedLayer && current.IsPicked(layer.Key, frame))
                    DrawKeyMark(drawList, shape, x, middle, half + Theme.Scaled(2),
                        TimelineUi.U32(bonePicked ? Theme.Accent : Theme.WithAlpha(Theme.Accent, .45f)));
                var inside = frame >= layer.Start && frame <= layer.End;
                var hotKey = hit.Part == TimelinePart.BoneKey && hit.Row == row && hit.KeyFrame == frame;
                DrawKeyMark(drawList, shape, x, middle, half, TimelineUi.U32(Theme.WithAlpha(hotKey ? Theme.Text : colour, (inside ? hotKey ? 1 : .95f : .4f) * alpha)));
            }
        }
    }
}
