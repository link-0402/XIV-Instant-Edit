using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The lanes: one child with one invisible button over it. Input goes to the editor model (hits,
/// drags, keys); drawing uses the window draw list, clipped per region and culled to the frames in
/// view. Labels, prop groups and tick texts are cached per document.
/// </summary>
internal sealed class TimelineCanvas(TimelineSession session, BonePosing posing, TimelineClipBand clipBand, TimelinePickers pickers,
    SoundFiles soundFiles, TimelineTexts texts, ShortcutKeys keys, LayerMenu layerMenu, Action pause)
{
    private const string CanvasMenu = "##timeline-canvas-menu";
    private const string MatchMenu = "##timeline-match-menu";
    private const string AddLayerMenu = "##timeline-add-layer";
    private static readonly string AddGlyph = FontAwesomeIcon.Plus.ToIconString();
    private static readonly string SavedGlyph = FontAwesomeIcon.Save.ToIconString();

    private static readonly string[] LaneGlyphs = [.. TimelineUi.LaneIcons.Select(icon => icon.ToIconString())];
    // One per layer kind, as TimelineUi.LayerIcons.
    private static readonly string[] LayerGlyphs = [.. TimelineUi.LayerIcons.Select(icon => icon.ToIconString())];
    // A layer's bone rows, folded and unfolded.
    private static readonly string FoldedGlyph = FontAwesomeIcon.CaretRight.ToIconString();
    private static readonly string UnfoldedGlyph = FontAwesomeIcon.CaretDown.ToIconString();
    private static readonly string[] AddHereLabels =
        ["Add expression here", "Add lip sync here", "Add sound here", "Add effect here", "Add prop here"];

    private readonly record struct GroupSpan(int Start, int End, int FirstRow, int LastRow);

    private float scrollY;
    private bool rightPressed;
    private TimelineHit menuHit;
    // The percent Scale timing last used, offered again.
    private int scalePercent = 100;
    private int menuFrame;
    // The pose match a right-click opened its menu on, and the playhead it matched then.
    private (PoseMatch Match, int Playhead)? menuMatch;
    private TimelineLayout? groupLayout;
    private readonly List<GroupSpan> groupSpans = [];
    private readonly Dictionary<long, string> tickLabels = [];
    private readonly LayerPresetMenu presets = new(session);

    /// <summary> Scrolls the lanes back to the top, for another clip. </summary>
    public void ResetScroll() => scrollY = 0;

    /// <summary>The names' column at the left of a strip <paramref name="width"/> wide, so the curve view's frames line up with the lanes'.</summary>
    public static float LegendWidth(float width) => Math.Min(Theme.Scaled(118), width * .35f);

    private static string LaneGlyph(TimelineLane lane) => LaneGlyphs[Math.Min((int)lane, LaneGlyphs.Length - 1)];

    private static string LayerGlyph(MotionLayerKind kind) => LayerGlyphs[Math.Min((int)kind, LayerGlyphs.Length - 1)];

    public void Draw(TimelineEditor current, Vector2 size)
    {
        var readOnly = session.ReadOnly;
        var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var background = ImRaii.PushColor(ImGuiCol.ChildBg, Theme.PanelBg);
        using var child = ImRaii.Child("##timeline-canvas", size, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        background.Dispose();
        padding.Dispose();
        if (!child.Success)
            return;

        var io = ImGui.GetIO();
        var origin = ImGui.GetCursorScreenPos();
        var area = Vector2.Max(ImGui.GetContentRegionAvail(), Vector2.One);
        var row = ImGui.GetFrameHeight() + Theme.Scaled(4);
        var ruler = ImGui.GetFrameHeight() + Theme.Scaled(2);
        var legend = LegendWidth(area.X);
        current.SnapTolerance = Theme.Scaled(8);
        current.SetWidth(Math.Max(1, area.X - legend));
        // Only a clip the game loops has a seam to blend or fix. A prop's view plays its clip, as its clip's editor last knew it.
        current.Loops = current.Owner is { } owner ? owner.Loops
            : session.Source is { } loaded && session.Fresh(loaded).Clip.IsLoop && current.Document.HasClip;
        var clip = TimelineClipBand.Height(current.Document, row);
        ClampScroll(current, row, ruler + clip, area.Y);
        var geometry = new TimelineGeometry(legend, ruler, row, Theme.Scaled(5), Theme.Scaled(9), scrollY, Theme.Scaled(18), clip, current.Layout);

        ImGui.InvisibleButton("##canvas", area,
            ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var activated = ImGui.IsItemActivated();
        var local = io.MousePos - origin;
        var hit = hovered || active ? current.HitTest(geometry, local) : TimelineHit.None();

        // A weight point's drag reads the pointer's height on its own layer's row, wherever the pointer is.
        var weight = current.WeightRow is { } weightRow ? geometry.WeightValue(weightRow, local.Y) : float.NaN;
        HandlePointer(current, hit, local.X - legend, weight, hovered, active, activated, readOnly, row);
        // The input above may have changed the document, the view or the scroll.
        clip = TimelineClipBand.Height(current.Document, row);
        ClampScroll(current, row, ruler + clip, area.Y);
        geometry = geometry with { ScrollY = scrollY, Clip = clip, Layout = current.Layout };
        if (hovered && !active)
            hit = current.HitTest(geometry, local);

        DrawTimeline(current, origin, area, geometry, hit, hovered);
        DrawTooltip(current, hit, hovered && !active, readOnly);
        // While a Motion keys key is dragged: where it is and was, and what retimes.
        if (current.MotionKeyDrag is { } keyDrag)
            ImGui.SetTooltip(TimelineWindowViews.MotionKeyDragText(keyDrag.Frame, keyDrag.Was, keyDrag.Bone));
        // While a sound's cut is dragged: where it now starts or ends in the file.
        if (current.CuttingSound is { } cutting && current.Document.SoundEdits.GetValueOrDefault(cutting.Key) is var cutEdit)
            ImGui.SetTooltip(TimelineWindowViews.SoundCutDragText(current.Gesture == TimelineGesture.SoundCutStart, cutEdit, cutting.Full));
        else if (hovered && !active && !readOnly && hit.Part is TimelinePart.LeftEdge or TimelinePart.RightEdge && hit.Key is { } edgeKey &&
                 TimelineEdits.Find(current.Document, edgeKey) is { Magic: "C063", Duration: <= 0 })
            ImGui.SetTooltip("Drag to trim the sound.");
        DrawCanvasMenu(current, readOnly);
        DrawMatchMenu(current, readOnly);
        presets.DrawPopups(current);
        using var addLayer = ImRaii.Popup(AddLayerMenu);
        if (addLayer.Success)
        {
            addLayerShownFrame = ImGui.GetFrameCount();
            layerMenu.Draw(current);
        }
    }

    // The frame the add-layer menu last drew in, for the guided tours.
    private int addLayerShownFrame = -1;

    /// <summary>The add-layer menu "+ Add layer" opens drew this frame or the last.</summary>
    public bool AddLayerMenuShown => ImGui.GetFrameCount() - addLayerShownFrame <= 1;

    /// <summary>
    /// Marks the ruler, the clip band, the event lanes, the layers and "+ Add layer" for the guided tours, each cut to what the lanes show of it.
    /// They are painted, so their rects come from the layout. A lane the running tour wants that is scrolled away is scrolled to.
    /// </summary>
    private void MarkTourTargets(TimelineLayout layout, TimelineGeometry geometry, Vector2 min, Vector2 max, float trackLeft, float rowsTop)
    {
        if (!Tours.TourTargets.Active)
            return;
        if (geometry.Ruler > 0)
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.Ruler, new Vector2(trackLeft, min.Y), new Vector2(max.X, min.Y + geometry.Ruler));
        if (geometry.Clip > 0)
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.BandClip, new Vector2(min.X, min.Y + geometry.Ruler), new Vector2(max.X, min.Y + geometry.Ruler + geometry.Clip));
        foreach (var lane in layout.Lanes)
            if (TourLane(lane.Lane) is { } id)
                MarkRows(id, min.Y + geometry.RowTop(lane.FirstRow), min.Y + geometry.RowTop(lane.EndRow), max.X);
        if (layout.MotionRows > 0)
        {
            var row = layout.MotionFirstRow + layout.MotionRows - 1;
            var addRow = layout.MotionRowAt(row) is { Layer: < 0 };
            if (addRow)
                MarkRows(Tours.TourTargetIds.LaneAddLayer, min.Y + geometry.RowTop(row), min.Y + geometry.RowTop(row) + geometry.RowHeight(row), trackLeft);
            var end = addRow ? row : row + 1;
            if (end > layout.MotionFirstRow)
                MarkRows(Tours.TourTargetIds.LaneLayers, min.Y + geometry.RowTop(layout.MotionFirstRow), min.Y + geometry.RowTop(end), max.X);
        }

        void MarkRows(string id, float top, float bottom, float right)
        {
            if ((top < rowsTop || bottom > max.Y) && Tours.TourTargets.MayScroll(id, bottom - top, max.Y - rowsTop))
                scrollY += top < rowsTop ? top - rowsTop : bottom - max.Y;
            top = Math.Max(top, rowsTop);
            bottom = Math.Min(bottom, max.Y);
            if (bottom > top)
                Tours.TourTargets.MarkRect(id, new Vector2(min.X, top), new Vector2(right, bottom));
        }
    }

    private static string? TourLane(TimelineLane lane) => lane switch
    {
        TimelineLane.Sound => Tours.TourTargetIds.LaneSounds,
        TimelineLane.Expression => Tours.TourTargetIds.LaneExpressions,
        TimelineLane.LipSync => Tours.TourTargetIds.LaneLipSync,
        TimelineLane.Effect => Tours.TourTargetIds.LaneEffects,
        TimelineLane.Prop => Tours.TourTargetIds.LaneProps,
        _ => null,
    };

    private void ClampScroll(TimelineEditor current, float row, float ruler, float height) =>
        scrollY = Math.Clamp(scrollY, 0, Math.Max(0, current.Layout.RowsHeight(row) - Math.Max(0, height - ruler)));

    /// <summary>
    /// Mouse input: presses, drags and releases to the editor; pan, zoom and the context menu here. A right-click on a weight
    /// point deletes it.
    /// </summary>
    private void HandlePointer(TimelineEditor current, TimelineHit hit, float trackX, float weight, bool hovered, bool active, bool activated,
        bool readOnly, float row)
    {
        var io = ImGui.GetIO();
        // A scale drag (S) follows the mouse with no button held: a click or Enter applies it, Escape or a right click puts it back.
        if (current.Gesture == TimelineGesture.ScaleKeys)
        {
            if (keys.Pressed(ImGuiKey.Escape, VirtualKey.ESCAPE) || ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                current.Cancel();
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter))
                current.Release();
            else
                current.Drag(current.View.FrameAt(trackX));
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
            return;
        }
        if (activated)
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                PressLeft(current, hit, readOnly);
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                rightPressed = true;
        }

        if (current.Gesture != TimelineGesture.None)
        {
            if (keys.Pressed(ImGuiKey.Escape, VirtualKey.ESCAPE))
                current.Cancel();
            else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                current.Release();
            else if (current.Gesture == TimelineGesture.Scrub || ImGui.IsMouseDragging(ImGuiMouseButton.Left, Theme.Scaled(3)))
                current.Drag(current.View.FrameAt(trackX), io.KeyAlt, hit.Row, weight);
        }

        if (active && ImGui.IsMouseDown(ImGuiMouseButton.Middle))
        {
            current.Pan(io.MouseDelta.X);
            scrollY -= io.MouseDelta.Y;
        }

        if (hovered)
        {
            var wheel = io.MouseWheel;
            if (wheel != 0)
            {
                if (io.KeyCtrl)
                    current.Zoom(trackX, MathF.Pow(1.2f, wheel));
                else if (io.KeyShift)
                    scrollY -= wheel * row;
                else
                    current.Pan(wheel * Theme.Scaled(60));
            }
            if (io.MouseWheelH != 0)
                current.Pan(-io.MouseWheelH * Theme.Scaled(60));
        }

        if (rightPressed && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
        {
            rightPressed = false;
            // A click, not a drag: the delta stays zero below the drag threshold.
            if (hovered && current.Gesture == TimelineGesture.None && ImGui.GetMouseDragDelta(ImGuiMouseButton.Right) == Vector2.Zero &&
                hit.Part is TimelinePart.WeightPoint or TimelinePart.MouthKey)
            {
                if (!readOnly && hit.Part == TimelinePart.WeightPoint)
                    current.DeleteWeight(hit);
                else if (!readOnly)
                    current.DeleteMouthKey(hit);
            }
            else if (hovered && current.Gesture == TimelineGesture.None && ImGui.GetMouseDragDelta(ImGuiMouseButton.Right) == Vector2.Zero &&
                clipBand.MarkAt(io.MousePos) is { } match)
            {
                menuMatch = (match, current.Playhead);
                ImGui.OpenPopup(MatchMenu);
            }
            else if (hovered && current.Gesture == TimelineGesture.None && hit.Part != TimelinePart.None &&
                ImGui.GetMouseDragDelta(ImGuiMouseButton.Right) == Vector2.Zero)
            {
                menuHit = hit;
                menuFrame = hit.Part == TimelinePart.Legend ? current.Playhead : current.ContextMenu(hit, io.KeyAlt);
                ImGui.OpenPopup(CanvasMenu);
            }
        }
        else if (rightPressed && !ImGui.IsMouseDown(ImGuiMouseButton.Right))
        {
            rightPressed = false;
        }

        var resizing = current.Gesture is TimelineGesture.ResizeLeft or TimelineGesture.ResizeRight or TimelineGesture.Length or
            TimelineGesture.LayerLeft or TimelineGesture.LayerRight or TimelineGesture.LayerFadeIn or TimelineGesture.LayerFadeOut or TimelineGesture.LayerKey or
            TimelineGesture.BoneKey or TimelineGesture.LayerKeys or TimelineGesture.TrimLeft or TimelineGesture.TrimRight or TimelineGesture.BlendLength or TimelineGesture.EaseLength or
            TimelineGesture.Stretch or TimelineGesture.PartMove or TimelineGesture.SoundCutStart or TimelineGesture.SoundCutEnd;
        if (!readOnly && (resizing || hovered && current.Gesture == TimelineGesture.None &&
                hit.Part is TimelinePart.LeftEdge or TimelinePart.RightEdge or TimelinePart.LengthHandle or TimelinePart.LayerLeft or
                    TimelinePart.LayerRight or TimelinePart.LayerFadeIn or TimelinePart.LayerFadeOut or TimelinePart.LayerKey or TimelinePart.BoneKey or
                    TimelinePart.ClipLeft or TimelinePart.ClipRight or TimelinePart.JoinEdge or TimelinePart.SeamEdge or TimelinePart.EaseEdge) ||
            // The looped section is no edit: its ends move while the document can't change too.
            current.Gesture is TimelineGesture.LoopNew or TimelineGesture.LoopStart or TimelineGesture.LoopEnd ||
            hovered && current.Gesture == TimelineGesture.None && hit.Part is TimelinePart.LoopStart or TimelinePart.LoopEnd)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
        else if (current.Gesture == TimelineGesture.LayerOrder && ImGui.IsMouseDragging(ImGuiMouseButton.Left, Theme.Scaled(3)))
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);
    }

    /// <summary>
    /// A left press: a double click on an empty lane opens its picker at that frame; anything else
    /// goes to the editor. While the document can't change, only selection, scrubbing and the looped section work.
    /// </summary>
    private void PressLeft(TimelineEditor current, TimelineHit hit, bool readOnly)
    {
        var io = ImGui.GetIO();
        // The seam's badge at the clip band's end selects the seam, set or not.
        if (clipBand.OnSeamBadge(io.MousePos))
        {
            current.SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
            return;
        }
        // A pose match's mark moves the playhead to it, which then marks the frames matching that one.
        if (clipBand.MarkAt(io.MousePos) is { } match)
        {
            current.MoveTo(match.Frame);
            pause();
            return;
        }
        // A key pose's tick goes there and shows the Motion keys layer; read-only, it only moves the playhead. The clip
        // band's trim and blend edges keep their presses: the end ticks sit on them.
        if (!OnBandEdge(hit) && clipBand.KeyPoseAt(io.MousePos) is { } pose)
        {
            if (readOnly)
                current.MoveTo(pose.Frame);
            else
                current.EditMotionKeys(pose.Frame);
            pause();
            return;
        }
        // "+ Add layer", the name of the row under the layers, opens the layer menu.
        if (IsAddLayer(current, hit))
        {
            if (!readOnly)
                ImGui.OpenPopup(AddLayerMenu);
            return;
        }
        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !readOnly &&
            hit.Part is TimelinePart.Lane or TimelinePart.Legend && hit.Lane is { } lane && TimelineWindowViews.AddKind(lane) is { } kind)
        {
            pickers.Request(kind, hit.Part == TimelinePart.Legend ? current.Playhead : current.SnappedFrame(hit.Frame, io.KeyAlt), null);
            return;
        }
        // A double click on a mouth shapes layer's bar adds a key there.
        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !readOnly && hit.Part == TimelinePart.LayerBody &&
            MotionEdits.Find(current.Document, hit.Layer) is { Mouth: not null })
        {
            current.AddMouthKey(hit, io.KeyAlt);
            return;
        }
        // A double click on the empty bone row adds an offset layer.
        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !readOnly && hit.Part == TimelinePart.MotionLane && hit.Layer == null)
        {
            AddLayer(current, MotionLayerKind.Offset);
            return;
        }
        // A bone's row picks that bone for the panel and the Bones window; Ctrl adds it.
        if (hit.Bone is { } bone && hit.Layer != null && hit.Part is TimelinePart.BoneKey or TimelinePart.BoneLane or TimelinePart.Legend)
            posing.Selection.Click(bone, io.KeyCtrl && hit.Part != TimelinePart.BoneKey);
        // The Motion lane's name stands for the clip: a click there clears the selection, so the side panel shows the clip.
        if (hit.Part == TimelinePart.Legend && hit.Lane == TimelineLane.Motion && hit.Layer == null && !io.KeyCtrl && !io.KeyShift)
            current.ClearSelection();
        if (!readOnly)
        {
            current.Press(hit, io.KeyCtrl, io.KeyShift, io.KeyAlt);
            return;
        }
        if (hit.Part is TimelinePart.Ruler or TimelinePart.LoopStart or TimelinePart.LoopEnd)
            current.Press(hit, shift: io.KeyShift, alt: io.KeyAlt);
        else if (hit.Part == TimelinePart.LayerUnfold && hit.Layer is { } folding)
            current.SetUnfolded(folding, !current.IsUnfolded(folding));
        else if (hit.OnEvent)
            current.Select(hit.Key!, io.KeyCtrl, io.KeyShift);
        else if (hit.OnLayer)
            current.SelectLayer(hit.Layer!, hit.OnKey ? hit.KeyFrame : null, hit.Part == TimelinePart.BoneKey ? hit.Bone : null);
        else if (hit.Part is TimelinePart.BoneLane or TimelinePart.Legend && hit.Layer != null)
            current.SelectLayer(hit.Layer);
        else if (hit.Part is TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight && hit.Cut >= 0)
            current.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
        else if (hit.Part is TimelinePart.Join or TimelinePart.JoinEdge && hit.Cut >= 0 || hit.Part is TimelinePart.Seam or TimelinePart.SeamEdge)
            current.ClickBlend(hit);
        else if (!io.KeyCtrl && !io.KeyShift)
            current.ClearSelection();
    }

    /// <summary>
    /// Adds a bone layer over the whole clip.
    /// </summary>
    private static void AddLayer(TimelineEditor current, MotionLayerKind kind) =>
        current.AddLayer(kind, 0, Math.Max(TimelineDocument.MinLength, current.Document.Length));

    /// <summary>Whether <paramref name="hit"/> is the name of the row under the layers, "+ Add layer".</summary>
    private static bool IsAddLayer(TimelineEditor current, TimelineHit hit) =>
        hit is { Part: TimelinePart.Legend, Lane: null, Layer: null, Bone: null } && current.Layout.MotionRowAt(hit.Row) is { Layer: < 0 };

    private void RefreshGroups(TimelineDocument doc, TimelineLayout layout)
    {
        if (ReferenceEquals(groupLayout, layout))
            return;
        groupLayout = layout;
        groupSpans.Clear();
        var events = doc.Events.IsDefault ? [] : doc.Events;
        var spans = new Dictionary<string, (GroupSpan Span, int Count)>(StringComparer.Ordinal);
        for (var index = 0; index < events.Length; index++)
        {
            if (events[index].Group is not { } group)
                continue;
            var rowIndex = layout.RowOf(index);
            var span = new GroupSpan(events[index].Start, layout.EndOf(index), rowIndex, rowIndex);
            spans[group] = spans.TryGetValue(group, out var known)
                ? (new GroupSpan(Math.Min(known.Span.Start, span.Start), Math.Max(known.Span.End, span.End),
                    Math.Min(known.Span.FirstRow, rowIndex), Math.Max(known.Span.LastRow, rowIndex)), known.Count + 1)
                : (span, 1);
        }
        foreach (var (span, count) in spans.Values)
            if (count > 1)
                groupSpans.Add(span);
    }

    private string TickLabel(int frame, int major)
    {
        var key = ((long)frame << 16) | (uint)(major & 0xFFFF);
        if (tickLabels.TryGetValue(key, out var text))
            return text;
        if (tickLabels.Count > 2048)
            tickLabels.Clear();
        return tickLabels[key] = TimelineText.Tick(frame, major);
    }

    private void DrawTimeline(TimelineEditor current, Vector2 origin, Vector2 area, TimelineGeometry geometry, TimelineHit hit, bool hovered)
    {
        var drawList = ImGui.GetWindowDrawList();
        var doc = current.Document;
        var layout = current.Layout;
        var view = current.View;
        // A prop's view has no events to label, and the texts stay the clip's: the save row asks for them with the clip's document.
        if (doc.Prop == null)
            texts.Refresh(doc);
        RefreshGroups(doc, layout);
        var min = origin;
        var max = origin + area;
        var trackLeft = min.X + geometry.Legend;
        var rowsTop = min.Y + geometry.Header;
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var fontSize = ImGui.GetFontSize();
        var major = view.MajorStep(Theme.Scaled(64));
        var minor = view.MinorStep(major, Theme.Scaled(8));
        var handleHot = current.Gesture == TimelineGesture.Length || hovered && hit.Part == TimelinePart.LengthHandle;

        // Lanes: alternating bands over the legend and the track, each named once with its glyph.
        drawList.PushClipRect(new Vector2(min.X, rowsTop), max, true);
        for (var index = 0; index < layout.Lanes.Length; index++)
        {
            var lane = layout.Lanes[index];
            var top = min.Y + geometry.RowTop(lane.FirstRow);
            var bottom = min.Y + geometry.RowTop(lane.EndRow);
            if (bottom < rowsTop || top > max.Y)
                continue;
            var colour = TimelineWindowViews.LaneColour(lane.Lane);
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), TimelineUi.U32(index % 2 == 0 ? Theme.PanelBg : Theme.RowAlt));
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(min.X + Theme.Scaled(3), bottom), TimelineUi.U32(colour));
            var textY = top + (geometry.Row - fontSize) / 2;
            drawList.PushClipRect(new Vector2(min.X, top), new Vector2(trackLeft - Theme.Scaled(3), bottom), true);
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize, new Vector2(min.X + Theme.Scaled(9), textY), TimelineUi.U32(colour), LaneGlyph(lane.Lane));
            drawList.AddText(new Vector2(min.X + Theme.Scaled(30), textY), TimelineUi.U32(Theme.Label), TimelineWindowViews.LaneName(lane.Lane));
            drawList.PopClipRect();
        }
        // A prop's view: the Motion band in place of the lanes, named as the Motion lane is, lit while it is the selection.
        var band = layout.IsMotionBand(TimelineLayout.MotionBandRow) ? session.Prop : null;
        if (band != null)
        {
            var top = min.Y + geometry.RowTop(TimelineLayout.MotionBandRow);
            var bottom = top + geometry.RowHeight(TimelineLayout.MotionBandRow);
            var colour = TimelineWindowViews.LaneColour(TimelineLane.Motion);
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), TimelineUi.U32(Theme.PanelBg));
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(min.X + Theme.Scaled(3), bottom), TimelineUi.U32(colour));
            var textY = top + (bottom - top - fontSize) / 2;
            drawList.PushClipRect(new Vector2(min.X, top), new Vector2(trackLeft - Theme.Scaled(3), bottom), true);
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize, new Vector2(min.X + Theme.Scaled(9), textY), TimelineUi.U32(colour), LaneGlyph(TimelineLane.Motion));
            drawList.AddText(new Vector2(min.X + Theme.Scaled(30), textY), TimelineUi.U32(current.BandSelected ? Theme.Accent : Theme.Label),
                TimelineWindowViews.LaneName(TimelineLane.Motion));
            drawList.PopClipRect();
        }
        DrawLayerLegend(drawList, current, doc, layout, geometry, min, max, trackLeft, rowsTop, hovered ? hit : TimelineHit.None());
        drawList.PopClipRect();

        // The track: grid, the shade past the end, prop groups, events, then the lines on top.
        drawList.PushClipRect(new Vector2(trackLeft, rowsTop), max, true);
        var grid = TimelineUi.U32(Theme.WithAlpha(Theme.TreeLine, .28f));
        for (var frame = view.FirstTick(major); frame <= view.Last; frame += major)
        {
            var x = TimelineUi.Crisp(trackLeft + view.X(frame));
            drawList.AddLine(new Vector2(x, rowsTop), new Vector2(x, max.Y), grid, line);
        }
        var endX = trackLeft + view.X(doc.Length);
        if (endX < max.X)
            drawList.AddRectFilled(new Vector2(Math.Max(endX, trackLeft), rowsTop), max, TimelineUi.U32(Theme.PastEnd));
        DrawGroups(drawList, geometry, view, min, max, trackLeft);
        DrawEvents(drawList, current, doc, layout, geometry, view, min, max, trackLeft, rowsTop, hovered && hit.OnEvent ? hit.Key : null,
            hovered ? hit : TimelineHit.None());
        if (band != null)
            TimelinePainter.DrawMotionBand(drawList, geometry, view, min, max, trackLeft, doc.Length, PropRows.BaseName(band.ShownBase, band.Partner),
                current.BandSelected, hovered && hit.Part == TimelinePart.MotionBand);
        // A Near keys band wraps where the evaluator wraps the keys: the motion's own end, which may be a frame off the timeline's.
        var loop = session.Source is { } loaded ? BonePosing.LoopFrames(session.Fresh(loaded), doc) : 0;
        TimelinePainter.DrawLayers(drawList, current, doc, layout, geometry, view, min, max, trackLeft, rowsTop, loop, hovered ? hit : TimelineHit.None(),
            session.LayerShare?.SyncIds(), session.HitTicksOf);
        if (doc.LengthChanged)
        {
            var ghost = TimelineUi.Crisp(trackLeft + view.X(doc.SourceLength));
            drawList.AddLine(new Vector2(ghost, rowsTop), new Vector2(ghost, max.Y), TimelineUi.U32(Theme.WithAlpha(Theme.Muted, .45f)), line);
        }
        drawList.AddLine(new Vector2(TimelineUi.Crisp(endX), rowsTop), new Vector2(TimelineUi.Crisp(endX), max.Y),
            TimelineUi.U32(handleHot ? Theme.Accent : Theme.WithAlpha(Theme.Muted, .7f)), handleHot ? Theme.Scaled(2) : line);
        drawList.PopClipRect();

        DrawRuler(drawList, current, doc, geometry, view, min, max, trackLeft, min.Y + geometry.Ruler, major, minor, handleHot);
        clipBand.Draw(drawList, current, geometry, min, max, trackLeft, hovered ? hit : TimelineHit.None());
        MarkTourTargets(layout, geometry, min, max, trackLeft, rowsTop);

        // Lines that cross the ruler and the lanes.
        drawList.PushClipRect(new Vector2(trackLeft, min.Y), max, true);
        if (current.SnapGuide is { } guide)
        {
            var x = TimelineUi.Crisp(trackLeft + view.X(guide));
            drawList.AddLine(new Vector2(x, min.Y), new Vector2(x, max.Y), TimelineUi.U32(Theme.SnapGuide), line);
        }
        // Past this clip's end the shared frame's playhead runs on, faded, while this clip stands on its last frame.
        var playheadX = TimelineUi.Crisp(trackLeft + view.X(current.ShownPlayhead));
        if (playheadX >= trackLeft - 1 && playheadX <= max.X + 1)
        {
            var playhead = TimelineUi.U32(current.PastEnd ? Theme.WithAlpha(Theme.Playhead, .5f) : Theme.Playhead);
            var size = Theme.Scaled(6);
            drawList.AddLine(new Vector2(playheadX, min.Y), new Vector2(playheadX, max.Y), playhead, line);
            drawList.AddTriangleFilled(new Vector2(playheadX - size, min.Y), new Vector2(playheadX + size, min.Y),
                new Vector2(playheadX, min.Y + size * 1.4f), playhead);
        }
        drawList.PopClipRect();

        var border = TimelineUi.U32(Theme.WithAlpha(Theme.TreeLine, .7f));
        drawList.AddLine(new Vector2(min.X, TimelineUi.Crisp(rowsTop)), new Vector2(max.X, TimelineUi.Crisp(rowsTop)), border, line);
        drawList.AddLine(new Vector2(TimelineUi.Crisp(trackLeft), min.Y), new Vector2(TimelineUi.Crisp(trackLeft), max.Y), border, line);
    }

    private void DrawRuler(ImDrawListPtr drawList, TimelineEditor current, TimelineDocument doc, TimelineGeometry geometry, TimelineView view,
        Vector2 min, Vector2 max, float trackLeft, float rowsTop, int major, int minor, bool handleHot)
    {
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        drawList.PushClipRect(new Vector2(trackLeft, min.Y), new Vector2(max.X, rowsTop), true);
        drawList.AddRectFilled(new Vector2(trackLeft, min.Y), new Vector2(max.X, rowsTop), TimelineUi.U32(Theme.RowAlt));
        var tick = TimelineUi.U32(Theme.Muted);
        var faint = TimelineUi.U32(Theme.WithAlpha(Theme.Muted, .4f));
        var text = TimelineUi.U32(Theme.Hint);
        for (var frame = view.FirstTick(minor); frame <= view.Last; frame += minor)
        {
            var x = TimelineUi.Crisp(trackLeft + view.X(frame));
            var isMajor = frame % major == 0;
            drawList.AddLine(new Vector2(x, min.Y + geometry.Ruler * (isMajor ? .45f : .72f)), new Vector2(x, rowsTop), isMajor ? tick : faint, line);
            if (isMajor)
                drawList.AddText(new Vector2(x + Theme.Scaled(3), min.Y + Theme.Scaled(1)), text, TickLabel(frame, major));
        }
        var endX = trackLeft + view.X(doc.Length);
        if (endX < max.X)
            drawList.AddRectFilled(new Vector2(Math.Max(endX, trackLeft), min.Y), new Vector2(max.X, rowsTop), TimelineUi.U32(Theme.PastEnd));
        if (doc.LengthChanged)
        {
            var ghost = TimelineUi.Crisp(trackLeft + view.X(doc.SourceLength));
            drawList.AddLine(new Vector2(ghost, min.Y), new Vector2(ghost, rowsTop), TimelineUi.U32(Theme.WithAlpha(Theme.Muted, .6f)), line);
        }
        // The length handle: a grip at the end, dragged to change the length.
        var grip = Theme.Scaled(3);
        drawList.AddRectFilled(new Vector2(endX - grip, min.Y + geometry.Ruler * .15f), new Vector2(endX + grip, rowsTop),
            TimelineUi.U32(handleHot ? Theme.Accent : Theme.Muted), Theme.Scaled(2));
        // Another actor's longer clip plays on the same playhead: the ruler goes on, greyed, to its end, with a mark where
        // each other shorter clip ends.
        if (current.GroupEnd is { } groupEnd)
        {
            var groupX = TimelineUi.Crisp(trackLeft + view.X(groupEnd));
            drawList.AddLine(new Vector2(groupX, min.Y), new Vector2(groupX, rowsTop), TimelineUi.U32(Theme.WithAlpha(Theme.Muted, .6f)), line);
        }
        DrawSection(drawList, current, view, trackLeft, min.Y + geometry.Ruler / 2, rowsTop);
        var mark = Theme.Scaled(5);
        foreach (var (frame, actor) in current.GroupEnds)
        {
            var x = TimelineUi.Crisp(trackLeft + view.X(frame));
            drawList.AddTriangleFilled(new Vector2(x - mark, rowsTop), new Vector2(x + mark, rowsTop), new Vector2(x, rowsTop - mark * 1.4f),
                TimelineUi.U32(Theme.Hint));
            if (ImGui.IsMouseHoveringRect(new Vector2(x - mark * 1.5f, min.Y), new Vector2(x + mark * 1.5f, rowsTop)))
                ImGui.SetTooltip($"{actor} ends here");
        }
        drawList.PopClipRect();
    }

    /// <summary> The looped section on the ruler's lower half, between its two handles: coloured while it loops, grey while it is off. </summary>
    private static void DrawSection(ImDrawListPtr drawList, TimelineEditor current, TimelineView view, float trackLeft, float top, float bottom)
    {
        if (current.Section.Span is not { } span)
            return;
        var colour = current.Section.On ? Theme.Warning : Theme.Muted;
        float left = trackLeft + view.X(span.From), right = trackLeft + view.X(span.To);
        drawList.AddRectFilled(new Vector2(left, top), new Vector2(right, bottom), TimelineUi.U32(Theme.WithAlpha(colour, .35f)));
        var grip = Theme.Scaled(2);
        foreach (var x in (ReadOnlySpan<float>)[left, right])
            drawList.AddRectFilled(new Vector2(x - grip, top), new Vector2(x + grip, bottom), TimelineUi.U32(colour), Theme.Scaled(1));
    }

    private void DrawGroups(ImDrawListPtr drawList, TimelineGeometry geometry, TimelineView view, Vector2 min, Vector2 max, float trackLeft)
    {
        if (groupSpans.Count == 0)
            return;
        var fill = TimelineUi.U32(Theme.WithAlpha(Theme.TrackProp, .07f));
        var outline = TimelineUi.U32(Theme.WithAlpha(Theme.TrackProp, .4f));
        var rounding = Theme.Scaled(4);
        var margin = Theme.Scaled(3);
        foreach (var span in groupSpans)
        {
            var x0 = trackLeft + view.X(span.Start) - margin;
            var x1 = trackLeft + view.X(Math.Max(span.End, span.Start + 1)) + margin;
            var y0 = min.Y + geometry.RowTop(span.FirstRow) + 1;
            var y1 = min.Y + geometry.RowTop(span.LastRow + 1) - 1;
            if (x1 < trackLeft || x0 > max.X || y1 < min.Y || y0 > max.Y)
                continue;
            drawList.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), fill, rounding);
            drawList.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), outline, rounding);
        }
    }

    private void DrawEvents(ImDrawListPtr drawList, TimelineEditor current, TimelineDocument doc, TimelineLayout layout, TimelineGeometry geometry,
        TimelineView view, Vector2 min, Vector2 max, float trackLeft, float rowsTop, string? hotKey, TimelineHit hit)
    {
        var events = doc.Events.IsDefault ? [] : doc.Events;
        // Markers are drawn wider than their frame; keep the ones whose glyph still reaches the view.
        var margin = geometry.Marker / view.Scale;
        var first = view.First - margin;
        var last = view.Last + margin;
        var pad = Theme.Scaled(2);
        for (var index = 0; index < events.Length && index < texts.Labels.Length; index++)
        {
            var ev = layout.Shown(index);
            var row = layout.RowOf(index);
            var top = min.Y + geometry.RowTop(row);
            var height = geometry.RowHeight(row);
            if (top + height < rowsTop || top > max.Y)
                continue;
            var end = layout.EndOf(index);
            if (end < first || ev.Start > last)
                continue;
            TimelinePainter.DrawEvent(drawList, current, ev, texts.Labels[index], end, geometry, view, trackLeft, top + pad, top + height - pad,
                hotKey != null && string.Equals(ev.Key, hotKey, StringComparison.Ordinal), SoundMarkOf(current, doc, ev), FaceMarkOf(doc, ev));
            // Lips' weight over their bar, full while it is edited, faint otherwise.
            var weighing = current.WeightLips == ev.Key;
            if (events[index] is { LipsOf: not null } lips && (weighing || lips.Weights != null))
                TimelinePainter.DrawLipWeight(drawList, lips, geometry, view, row, min.Y, trackLeft, max.X, weighing, current.SelectedWeightPoint, hit);
        }
    }

    /// <summary>A face's fades into and out of the faces it overlaps; null when it has none.</summary>
    private static TimelinePainter.FaceMark? FaceMarkOf(TimelineDocument doc, TimelineEvent ev)
    {
        if (ev.Lane != TimelineLane.Expression)
            return null;
        var fadeOut = doc.FadeOut(ev);
        var fadeIn = doc.FadeIn(ev);
        return fadeOut == null && fadeIn == null ? null
            : new TimelinePainter.FaceMark(fadeOut?.From ?? -1, fadeOut?.To ?? -1, fadeIn?.From ?? -1, fadeIn?.To ?? -1);
    }

    private TimelinePainter.SoundMark? SoundMarkOf(TimelineEditor current, TimelineDocument doc, TimelineEvent ev)
    {
        if (SoundMarkBase(doc, ev) is not { } mark || TimelineSoundKey.Of(ev) is not { } key)
            return null;
        var edit = doc.SoundEdits.GetValueOrDefault(key);
        // A fade drawn as a slope over the bar's last stretch.
        if (edit?.FadeOut is > 0f and var fade && mark.SolidEnd < int.MaxValue && soundFiles.ShownIfRead(doc, key) is { Seconds.IsEmpty: false } faded)
            mark = mark with { FadeFrom = ev.Start + SoundCutEdits.Frames(faded.Seconds.Max() - fade) };
        // While its cut is dragged, the audio being cut off shows hatched.
        if (current.CuttingSound is { } dragged && dragged.Key == key && edit != null &&
            // Each bar as long as it shows: its pinned alternative, else the longest.
            dragged with { Alternative = ev.Pin is { } pin && soundFiles.ShownIfRead(doc, key) is { } pinned && pinned.Ids.IndexOf(pin) is >= 0 and var at ? at : null }
                is var cut)
            mark = current.Gesture == TimelineGesture.SoundCutStart
                ? mark with { CutFrom = Math.Max(0, ev.Start - SoundCutEdits.Frames(edit.PlayFrom ?? 0)), CutTo = ev.Start }
                : mark with
                {
                    CutFrom = ev.Start + SoundCutEdits.PlayedFrames(cut, edit),
                    CutTo = ev.Start + SoundCutEdits.PlayedFrames(cut, edit with { PlayTo = null }),
                };
        return mark;
    }

    private TimelinePainter.SoundMark? SoundMarkBase(TimelineDocument doc, TimelineEvent ev)
    {
        if (ev.Magic != "C063" || TimelineSoundKey.Of(ev) is not { } key)
            return null;
        var pinned = ev.Pin != null;
        var changed = doc.SoundEdits.ContainsKey(key);
        if (soundFiles.ShownIfRead(doc, key) is not { Seconds.IsEmpty: false } shown)
            return pinned || changed ? new TimelinePainter.SoundMark(int.MaxValue, pinned, changed, false) : null;
        var span = TimelineWindowViews.SoundSpan(shown.Seconds, ev.Pin is { } pin && shown.Ids.IndexOf(pin) is >= 0 and var index ? index : null);
        var loop = ev.Values?.GetValueOrDefault("Loop", 1) ?? 1;
        var crosses = doc.Cut && TimelineSoundCuts.Crosses(doc, ev, shown.Seconds.Max());
        return new TimelinePainter.SoundMark(ev.Start + span.Solid, pinned, changed, shown.EndsEarly || loop == -1 && !shown.Loops || crosses);
    }

    /// <summary>
    /// The bone layer rows below the event lanes: each layer's kind and name over a band in its colour,
    /// with an arrow at the right that unfolds a row per bone; each bone row its bone's name, indented;
    /// and "+ Add layer" over the row under them. A line sets them apart from the events.
    /// </summary>
    private void DrawLayerLegend(ImDrawListPtr drawList, TimelineEditor current, TimelineDocument doc, TimelineLayout layout,
        TimelineGeometry geometry, Vector2 min, Vector2 max, float trackLeft, float rowsTop, TimelineHit hit)
    {
        if (layout.MotionRows == 0)
            return;
        var fontSize = ImGui.GetFontSize();
        var layerBand = 0;
        // After a save with layers: a disk after the name of each layer the saved file has as it is, a dot on one changed since.
        var layersSaved = session.Source?.MotionTarget.BaseMotion != null;
        var saved = current.History.Saved;
        for (var row = layout.MotionFirstRow; row < layout.MotionFirstRow + layout.MotionRows; row++)
        {
            var top = min.Y + geometry.RowTop(row);
            var height = geometry.RowHeight(row);
            var bottom = top + height;
            var entry = layout.MotionRowAt(row)!.Value;
            if (entry.Bone == null)
                layerBand++;
            if (bottom < rowsTop || top > max.Y)
                continue;
            var layer = entry.Layer >= 0 ? doc.Motion[entry.Layer] : null;
            var colour = layer == null ? Theme.Muted : TimelineWindowViews.LayerColour(layer.Kind);
            var band = TimelineUi.U32(layerBand % 2 == 1 ? Theme.RowAlt : Theme.PanelBg);
            var textY = top + (height - fontSize) / 2;
            if (entry.Bone is { } bone && layer != null)
            {
                drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), band);
                drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), TimelineUi.U32(Theme.WithAlpha(colour, .05f)));
                drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(min.X + Theme.Scaled(3), bottom), TimelineUi.U32(Theme.WithAlpha(colour, .45f)));
                var picked = current.SelectedLayer == layer.Key && posing.Selection.Contains(bone);
                var hot = hit.Part == TimelinePart.Legend && hit.Row == row;
                drawList.PushClipRect(new Vector2(min.X, top), new Vector2(trackLeft - Theme.Scaled(3), bottom), true);
                drawList.AddText(new Vector2(min.X + Theme.Scaled(22), textY),
                    TimelineUi.U32(picked ? Theme.Accent : hot ? Theme.Text : !layer.Enabled ? Theme.Muted : Theme.Label), AnimationPresentation.BoneName(bone));
                drawList.PopClipRect();
                continue;
            }
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), band);
            drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(min.X + Theme.Scaled(3), bottom), TimelineUi.U32(colour));
            var unfolds = layer != null && TimelineLayout.Unfolds(layer);
            var inFile = layer != null ? MotionEdits.InSavedFile(layer, saved, layersSaved) : null;
            var markWidth = inFile != null ? fontSize + Theme.Scaled(4) : 0;
            var nameRight = trackLeft - Theme.Scaled(3) - (unfolds ? geometry.Unfold : 0) - markWidth;
            // The row under the layers: "+ Add layer", lit while the pointer is on it.
            var adding = layer == null && hit.Part == TimelinePart.Legend && hit.Row == row;
            drawList.PushClipRect(new Vector2(min.X, top), new Vector2(nameRight, bottom), true);
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize, new Vector2(min.X + Theme.Scaled(9), textY),
                    TimelineUi.U32(layer == null ? adding ? Theme.Text : Theme.Hint : Theme.WithAlpha(colour, !layer.Enabled ? .5f : 1)),
                    layer == null ? AddGlyph : LayerGlyph(layer.Kind));
            var name = layer == null ? adding ? Theme.Text : Theme.Hint : !layer.Enabled ? Theme.Muted : current.SelectedLayer == layer.Key ? Theme.Accent : Theme.Label;
            drawList.AddText(new Vector2(min.X + Theme.Scaled(30), textY), TimelineUi.U32(name), layer?.Name ?? TimelineWindowViews.AddLayerName);
            drawList.PopClipRect();
            if (inFile == true)
            {
                var markSize = fontSize * .85f;
                using (LinkUi.Fonts.Icons())
                    drawList.AddText(ImGui.GetFont(), markSize, new Vector2(nameRight + Theme.Scaled(2), top + (height - markSize) / 2),
                        TimelineUi.U32(Theme.WithAlpha(Theme.Success, layer!.Enabled ? .85f : .45f)), SavedGlyph);
            }
            else if (inFile == false)
                drawList.AddCircleFilled(new Vector2(nameRight + Theme.Scaled(2) + fontSize / 2, top + height / 2), fontSize * .22f,
                    TimelineUi.U32(Theme.Warning));
            if (unfolds)
            {
                var hot = hit.Part == TimelinePart.LayerUnfold && hit.Row == row;
                var glyph = current.IsUnfolded(layer!.Key) ? UnfoldedGlyph : FoldedGlyph;
                using (LinkUi.Fonts.Icons())
                    drawList.AddText(ImGui.GetFont(), fontSize, new Vector2(trackLeft - geometry.Unfold + Theme.Scaled(3), textY),
                        TimelineUi.U32(hot ? Theme.Accent : Theme.Muted), glyph);
            }
        }
        var y = TimelineUi.Crisp(min.Y + geometry.RowTop(layout.MotionFirstRow));
        if (y > rowsTop && y < max.Y)
            drawList.AddLine(new Vector2(min.X, y), new Vector2(max.X, y), TimelineUi.U32(Theme.WithAlpha(Theme.TreeLine, .8f)), Math.Max(1, MathF.Floor(Theme.Scale)));
    }

    /// <summary>Whether <paramref name="hit"/> is on one of the clip band's trim or blend edges, which key pose ticks give way to.</summary>
    private static bool OnBandEdge(TimelineHit hit) =>
        hit.Part is TimelinePart.ClipLeft or TimelinePart.ClipRight or TimelinePart.JoinEdge or TimelinePart.SeamEdge or TimelinePart.EaseEdge;

    private void DrawTooltip(TimelineEditor current, TimelineHit hit, bool hovering, bool readOnly)
    {
        if (!hovering || current.Gesture != TimelineGesture.None)
            return;
        if (hit.Part == TimelinePart.WeightPoint && MotionEdits.Find(current.Document, hit.Layer) is { } weighted &&
            MotionEdits.WeightIndex(weighted, hit.KeyFrame) is var point and >= 0)
        {
            if (!Lu.HoverDelay($"weight:{weighted.Key}:{hit.KeyFrame}"))
                return;
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextUnformatted(TimelineWindowViews.WeightText(weighted.Weights[point]));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Drag to move. Right-click to delete.");
            return;
        }
        if (hit is { Part: TimelinePart.WeightPoint, Layer: null, Key: { } lipsKey } && TimelineEdits.Find(current.Document, lipsKey) is { } lips &&
            LipWeights.Index(lips, hit.KeyFrame) is var lipPoint and >= 0)
        {
            if (!Lu.HoverDelay($"lip-weight:{lips.Key}:{hit.KeyFrame}"))
                return;
            using var tooltip = ImRaii.Tooltip();
            var held = lips.Weights!.Value[lipPoint];
            ImGui.TextUnformatted(TimelineWindowViews.WeightText(new MotionWeight(lips.Start + held.Frame, held.Value)));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Drag to move. Right-click to delete.");
            return;
        }
        if (hit.Part == TimelinePart.MouthKey && MotionEdits.Find(current.Document, hit.Layer) is { Mouth: { } mouth } shaped &&
            MotionEdits.MouthKeyIndex(shaped, hit.KeyFrame) is var mouthKey and >= 0)
        {
            if (!Lu.HoverDelay($"mouth:{shaped.Key}:{hit.KeyFrame}"))
                return;
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextUnformatted(MouthShapesViews.KeyText(mouth.Keys[mouthKey]));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Drag to move. Right-click to delete.");
            return;
        }
        if (hit.Part == TimelinePart.WeightLane)
        {
            if (!readOnly && Lu.HoverDelay("weight-lane:" + (hit.Layer ?? hit.Key)))
                ImGui.SetTooltip("Click to add a weight point.");
            return;
        }
        if (hit.OnLayer && MotionEdits.Find(current.Document, hit.Layer) is { } layer)
        {
            if (!Lu.HoverDelay($"layer:{layer.Key}:{hit.Part}:{hit.KeyFrame}:{hit.Bone}"))
                return;
            DrawLayerTooltip(MotionEdits.Shown(layer, current.Document.Length), hit, readOnly, current.KeyPlan);
            return;
        }
        if (hit.Part == TimelinePart.LayerUnfold && hit.Layer is { } folding && Lu.HoverDelay("layer-unfold:" + folding))
        {
            ImGui.SetTooltip(current.IsUnfolded(folding) ? "Hide bone rows." : "Show a row for each bone so you can move its keys on their own.");
            return;
        }
        if (!readOnly && hit is { Part: TimelinePart.Legend, Layer: { } named, Bone: null } && current.Document.Motion.Length > 1 &&
            Lu.HoverDelay("layer-name:" + named))
        {
            ImGui.SetTooltip("Drag up or down to reorder layers.");
            return;
        }
        if (hit.Part is TimelinePart.BoneLane or TimelinePart.Legend && hit.Bone is { } boneRow &&
            MotionEdits.Find(current.Document, hit.Layer) is { } owner && Lu.HoverDelay($"bone-row:{owner.Key}:{boneRow}"))
        {
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextColored(Theme.Label, AnimationPresentation.BoneName(boneRow));
            ImGui.TextUnformatted(TimelineWindowViews.BoneKeysText(owner, boneRow, current.KeyPlan));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Click to select this bone. Ctrl+click to add it.");
            return;
        }
        if (clipBand.MarkAt(ImGui.GetIO().MousePos) is { } match)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (!Lu.HoverDelay($"pose-match:{current.Playhead}:{match.Frame}"))
                return;
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextUnformatted(TimelineWindowViews.MatchText(match, current.Playhead));
            ImGui.TextColored(Theme.Hint, readOnly ? "Click to go here." : TimelineWindowViews.MatchHint);
            return;
        }
        if (!OnBandEdge(hit) && clipBand.DrawKeyPoseTooltip(readOnly))
            return;
        if (TimelineClipBand.DrawTooltip(hit, CutEdits.CutsOf(current.Document), readOnly))
            return;
        if (hit.Part == TimelinePart.MotionLane && hit.Layer == null && !readOnly && Lu.HoverDelay("timeline-bones-lane"))
        {
            ImGui.SetTooltip("Right-click to add a layer. Double-click to add an offset layer.");
            return;
        }
        if (IsAddLayer(current, hit) && !readOnly && Lu.HoverDelay("timeline-add-layer"))
        {
            ImGui.SetTooltip("Add a layer over the whole clip.");
            return;
        }
        if (hit.OnEvent && TimelineEdits.Find(current.Document, hit.Key) is { } ev)
        {
            // Event keys are unique in the document, so they serve as the hover id.
            if (!Lu.HoverDelay(ev.Key))
                return;
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextColored(Theme.Label, TimelineWindowViews.EventLabel(ev, current.Document));
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, TimelineWindowViews.KindName(ev.Magic));
            ImGui.TextUnformatted("Starts at " + TimelineWindowViews.FrameText(ev.Start));
            if (TimelineDocument.Holds(ev) && TimelineDocument.Moves(ev, current.MotionFrames) == null)
                ImGui.TextUnformatted(TimelineWindowViews.HoldText(current.Document, ev));
            else if (TimelineDocument.Kept(ev))
                ImGui.TextUnformatted(TimelineDocument.Loops(ev) ? TimelineWindowViews.LoopText(ev) : TimelineWindowViews.KeptText);
            else if (current.Document.PlayedFrames(ev, current.MotionFrames) is var played and > 0)
                ImGui.TextUnformatted("Lasts " + TimelineWindowViews.DurationText(played));
            if (current.Document.FadeIn(ev) is { } fadeIn)
                ImGui.TextUnformatted(TimelineWindowViews.FadeInText(TimelineWindowViews.EventLabel(fadeIn.Over, current.Document), fadeIn.From, fadeIn.To,
                    ev.Start + ev.Duration));
            if (current.Document.FadeOut(ev) is { } fadeOut)
            {
                var by = TimelineWindowViews.EventLabel(fadeOut.By, current.Document);
                ImGui.TextUnformatted(TimelineWindowViews.FadeOutText(by, fadeOut.To - fadeOut.From));
                if (fadeOut.By.Start + fadeOut.By.Duration < fadeOut.To)
                    ImGui.TextColored(Theme.Warning, $"Doesn't come back after {by}");
            }
            if (ev.Path.Length > 0)
                ImGui.TextColored(Theme.Hint, ev.Path);
            if (TimelinePainter.FromPack(current, ev))
                ImGui.TextUnformatted($"From the {TimelineEdits.PackOf(current.Document, ev, current.ResidentMotions)} expressions.");
            if (ev.LockReason is { Length: > 0 } reason)
                ImGui.TextColored(Theme.Warning, (ev.Access == TimelineAccess.Locked ? "Locked: " : "Move only: ") + reason);
            if (ev.Conditional)
                ImGui.TextColored(Theme.Info, "Plays only under a condition.");
            if (ev.Look != null)
                ImGui.TextColored(Theme.Accent, "Look changed.");
            if (soundFiles.CrossesCut(current.Document, ev, false))
                ImGui.TextColored(Theme.Warning, soundFiles.CrossesRepeat(current.Document, ev, false) ? TimelineWindowViews.CrossesRepeatTip : TimelineWindowViews.CrossesCutTip);
            return;
        }
        if (hit.Part is TimelinePart.LoopStart or TimelinePart.LoopEnd && Lu.HoverDelay("timeline-loop-handle"))
            ImGui.SetTooltip(TimelineWindowViews.SectionText(current.Section) ?? "");
        if (hit.Part == TimelinePart.LengthHandle && Lu.HoverDelay("timeline-length-handle"))
            ImGui.SetTooltip(readOnly || current.KeepsLength ? "The end of the clip." : TimelineWindowViews.LengthHandleTip(current.PlayOnLength && current.Document.HasClip));
    }

    /// <summary>
    /// A bone layer's or key's tooltip: what it is, where it lies and what dragging the part under the pointer does. The Motion keys
    /// layer's keys, with <paramref name="keys"/> found, retime the motion, with a value or without.
    /// </summary>
    private void DrawLayerTooltip(MotionLayer layer, TimelineHit hit, bool readOnly, MotionKeyPlan? keys)
    {
        using var tooltip = ImRaii.Tooltip();
        ImGui.TextColored(Theme.Label, layer.Name);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, MotionEdits.KindName(layer.Kind) + (layer.Enabled ? "" : " · off"));
        if (session.LayerShare?.SyncedWith(layer.Sync) is { Count: > 0 } twins)
            ImGui.TextColored(Theme.Success, "Synced with " + string.Join(", ", twins.Select(twin => twin.Name)));
        if (keys != null && MotionEdits.IsMotionKeys(layer) && hit.OnKey)
        {
            var keyBone = hit.Part == TimelinePart.BoneKey ? hit.Bone : null;
            ImGui.TextUnformatted(keyBone != null
                ? $"{AnimationPresentation.BoneName(keyBone)} at {TimelineWindowViews.FrameText(hit.KeyFrame)}"
                : $"Key pose at {TimelineWindowViews.FrameText(hit.KeyFrame)}");
            if (MotionEdits.KeyIndex(layer, hit.KeyFrame) is var valued and >= 0)
                ImGui.TextUnformatted(TimelineWindowViews.KeyEaseText(layer, layer.Keys[valued]));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, keyBone != null ? "Drag to retime only this bone." : "Drag to retime the motion around it.");
            return;
        }
        if (hit.Part == TimelinePart.BoneKey && hit.Bone is { } bone && MotionEdits.KeyIndex(layer, hit.KeyFrame) is var own and >= 0)
        {
            ImGui.TextUnformatted($"{AnimationPresentation.BoneName(bone)} at {TimelineWindowViews.FrameText(hit.KeyFrame)}");
            ImGui.TextUnformatted(TimelineWindowViews.KeyEaseText(layer, layer.Keys[own]));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Drag to move only this bone's key. Merges with any key it lands on.");
            return;
        }
        if (hit.Part == TimelinePart.LayerKey && MotionEdits.KeyIndex(layer, hit.KeyFrame) is var at and >= 0)
        {
            var bones = layer.Keys[at].Bones.Count;
            ImGui.TextUnformatted($"Key at {TimelineWindowViews.FrameText(hit.KeyFrame)} · {(bones == 1 ? "1 bone" : $"{bones} bones")}");
            ImGui.TextUnformatted(TimelineWindowViews.KeyEaseText(layer, layer.Keys[at]));
            if (!readOnly)
                ImGui.TextColored(Theme.Hint, "Drag to move the key.");
            return;
        }
        // The Motion keys layer's bar covers the whole clip and doesn't move: its summary line, once its keys are found.
        if (MotionEdits.IsMotionKeys(layer))
        {
            if (keys != null)
                ImGui.TextUnformatted(TimelineWindowViews.MotionKeysSummary(keys.Bones.Count, keys.Poses.Length, layer, keys.Loops));
            return;
        }
        ImGui.TextUnformatted($"From {TimelineWindowViews.FrameText(layer.Start)} to {TimelineWindowViews.FrameText(layer.End)}");
        if (layer.FadeIn > 0 || layer.FadeOut > 0)
            ImGui.TextUnformatted($"Fades in {TimelineText.Seconds(layer.FadeIn)}, out {TimelineText.Seconds(layer.FadeOut)}");
        ImGui.TextUnformatted(TimelineWindowViews.LayerContent(layer, session.PartnerName));
        if (readOnly)
            return;
        // An anchored layer's inner edge sets its length: the left one, or for a close loop placed After the right one.
        var anchored = MotionEdits.IsAnchored(layer);
        var after = layer.Fix is { Kind: MotionFixKind.CloseLoop, Placement: JoinPlacement.After };
        ImGui.TextColored(Theme.Hint, hit.Part switch
        {
            TimelinePart.LayerLeft when anchored && !after => "Drag to change the blend length.",
            TimelinePart.LayerRight when after => "Drag to change the blend length.",
            _ when after => "Starts on the clip's first frame.",
            _ when anchored => "Ends on the clip's last frame.",
            TimelinePart.LayerLeft => "Drag to change where it starts.",
            TimelinePart.LayerRight => "Drag to change where it ends.",
            TimelinePart.LayerFadeIn => "Drag to change the fade-in length.",
            TimelinePart.LayerFadeOut => "Drag to change the fade-out length.",
            _ => "Drag to move the layer and its keys.",
        });
    }

    /// <summary> A pose match's right-click menu: keep only the frames from the playhead to it, or go to it. </summary>
    private void DrawMatchMenu(TimelineEditor current, bool readOnly)
    {
        using var popup = ImRaii.Popup(MatchMenu);
        if (!popup.Success || menuMatch is not { } chosen)
            return;
        int from = Math.Min(chosen.Playhead, chosen.Match.Frame), to = Math.Max(chosen.Playhead, chosen.Match.Frame);
        if (ImGui.MenuItem(TimelineWindowViews.KeepLoop, "", false, !readOnly))
            current.KeepOnly(from, to);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.KeepLoopTip(from, to));
        if (ImGui.MenuItem($"Go to frame {chosen.Match.Frame}"))
        {
            current.MoveTo(chosen.Match.Frame);
            pause();
        }
    }

    /// <summary> The right-click menu: actions on the event under the pointer, or adds and the length at that frame. </summary>
    private void DrawCanvasMenu(TimelineEditor current, bool readOnly)
    {
        using var popup = ImRaii.Popup(CanvasMenu);
        if (!popup.Success)
            return;
        if (menuHit.OnLayer && MotionEdits.Find(current.Document, menuHit.Layer) is { } layer)
        {
            DrawLayerMenu(current, layer, readOnly);
            return;
        }
        if (menuHit.Part is TimelinePart.ClipRow or TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight or
            TimelinePart.Join or TimelinePart.JoinEdge or TimelinePart.Seam or TimelinePart.SeamEdge)
        {
            clipBand.DrawMenu(current, readOnly, menuFrame);
            return;
        }
        if (menuHit.Part is TimelinePart.BoneLane or TimelinePart.Legend && menuHit.Bone is { } bone &&
            MotionEdits.Find(current.Document, menuHit.Layer) is { } owner)
        {
            ImGui.TextColored(Theme.Label, AnimationPresentation.BoneName(bone));
            ImGui.Separator();
            if (ImGui.MenuItem("Remove from this layer", "", false, !readOnly))
                current.Commit(MotionEdits.ClearBone(current.Document, owner.Key, bone));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Delete this bone's keys in this layer.");
            if (ImGui.MenuItem("Hide bone rows"))
                current.SetUnfolded(owner.Key, false);
            return;
        }
        if (menuHit.Part == TimelinePart.MotionLane || menuHit.Part == TimelinePart.Legend && current.Layout.IsMotionRow(menuHit.Row))
        {
            layerMenu.Draw(current);
            ImGui.Separator();
            if (ImGui.MenuItem("Copy all layers", "", false, !current.Document.Motion.IsEmpty))
                current.CopyLayers();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Copy all bone layers to paste into another animation.");
            DrawPasteLayers(current, readOnly);
            ImGui.Separator();
            presets.DrawLaneItems(current, readOnly);
            ImGui.Separator();
            if (ImGui.MenuItem("Fit", "Shift+F"))
                current.Fit();
            return;
        }
        if (menuHit.OnEvent && TimelineEdits.Find(current.Document, menuHit.Key) is { } ev)
        {
            DrawEventItems(current, ev, readOnly);
            return;
        }
        if (menuHit.Part is TimelinePart.Ruler or TimelinePart.LoopStart or TimelinePart.LoopEnd)
        {
            DrawSectionItems(current);
            ImGui.Separator();
        }
        // A prop's view has no events to add or paste and no length of its own to set.
        if (current.Document.Prop != null)
        {
            if (ImGui.MenuItem("Fit", "Shift+F"))
                current.Fit();
            return;
        }
        for (var index = 0; index < TimelineWindowViews.AddKinds.Length; index++)
            if (ImGui.MenuItem(AddHereLabels[index], "", false, !readOnly))
                pickers.Request(TimelineWindowViews.AddKinds[index], menuFrame, null);
        ImGui.Separator();
        if (ImGui.MenuItem("Paste here", "Ctrl+V", false, !readOnly && current.CanPaste))
        {
            current.Playhead = menuFrame;
            current.Paste();
        }
        if (ImGui.MenuItem("Set length here", "", false, !readOnly && !current.FixedLength && menuFrame >= TimelineDocument.MinLength))
            current.SetLength(menuFrame);
        if (ImGui.MenuItem("Fit", "Shift+F"))
            current.Fit();
    }

    /// <summary> The ruler's menu items for the section that loops, at the frame the menu opened on. </summary>
    private void DrawSectionItems(TimelineEditor current)
    {
        if (ImGui.MenuItem("Loop from here", "I"))
            current.LoopFrom(menuFrame);
        if (ImGui.MenuItem("Loop to here", "O"))
            current.LoopTo(menuFrame);
        if (ImGui.MenuItem("Loop selected layer", "", false, current.SelectedLayerSpan != null))
            current.LoopSelectedLayer();
        if (ImGui.MenuItem("Clear section", "", false, current.Section.Span != null))
            current.Section.Clear();
    }

    /// <summary>
    /// The selected events' items under <paramref name="ev"/>'s name: Duplicate, Delete, Move to playhead (when
    /// <paramref name="ev"/> can move) and Copy. The right-click menu draws them.
    /// </summary>
    private void DrawEventItems(TimelineEditor current, TimelineEvent ev, bool readOnly)
    {
        ImGui.TextColored(Theme.Label, TimelineWindowViews.EventLabel(ev, current.Document));
        ImGui.Separator();
        var canCopy = current.CanDuplicateSelection;
        if (ImGui.MenuItem("Duplicate", "Ctrl+D", false, !readOnly && canCopy))
            current.DuplicateSelection();
        if (!canCopy && ev.LipsOf != null)
            TimelineUi.Tip(TimelineWindowViews.LipsCopyTip);
        if (LipSyncLinks.CanAdd(current.Document, ev))
        {
            var shown = TimelineSoundKey.Of(ev) is { } key ? soundFiles.ShownIfRead(current.Document, key) : null;
            var state = LipSyncRows.State(false, shown != null, shown?.Model, TimelineSoundKey.Of(ev)?.Sound ?? 0,
                LipSyncSource.Alternative(shown?.Ids ?? [], ev.Pin));
            if (ImGui.MenuItem("Add lip sync", "", false, !readOnly && state != LipSyncRowState.Unreadable))
                current.AddLipSync(ev.Key);
            TimelineUi.Tip(state == LipSyncRowState.Unreadable ? "This sound's format can't be read." : "Moves the mouth with this sound.");
        }
        if (ImGui.MenuItem("Delete", "Del", false, !readOnly && CanDeleteSelection(current)))
            current.DeleteSelection();
        if (ImGui.MenuItem("Move to playhead", "", false, !readOnly && TimelineEdits.CanMove(ev)))
            current.MoveSelectionTo(current.Playhead);
        if (ImGui.MenuItem("Copy", "Ctrl+C", false, canCopy))
            current.Copy();
        if (!canCopy && ev.LipsOf != null)
            TimelineUi.Tip(TimelineWindowViews.LipsCopyTip);
    }

    /// <summary> A bone layer's menu: its key under the pointer, turning it on or off, copying, ordering and deleting it. </summary>
    private void DrawLayerMenu(TimelineEditor current, MotionLayer layer, bool readOnly)
    {
        ImGui.TextColored(Theme.Label, layer.Name);
        ImGui.Separator();
        var doc = current.Document;
        var index = MotionEdits.IndexOf(doc, layer.Key);
        // The Motion keys layer's keys are its plan's, with a value or without; only a key with a value has an ease of its own.
        var at = current.SelectedKey is { } valued ? MotionEdits.KeyIndex(layer, valued) : -1;
        var planned = MotionEdits.IsMotionKeys(layer) && current.KeyPlan is { } plan && current.SelectedKey is { } keyFrame &&
                      (current.SelectedBone is { } keyBone ? plan.KeyAt(keyBone, keyFrame) != null : plan.PoseAt(keyFrame) != null);
        if (current.SelectedKey != null && (at >= 0 || planned))
        {
            var label = current.SelectedKeys.Count > 1 ? $"Delete {current.SelectedKeys.Count} selected keys"
                : current.SelectedBone is { } bone ? $"Delete key for {AnimationPresentation.BoneName(bone)}" : "Delete key";
            if (ImGui.MenuItem(label, "Del", false, !readOnly))
                current.DeleteLayerSelection();
            if (ImGui.MenuItem("Copy keys", "Ctrl+C"))
                current.CopyKeys();
            if (ImGui.MenuItem("Duplicate keys at playhead", "Ctrl+D", false, !readOnly))
                current.DuplicateKeys();
            DrawScaleMenu(current, readOnly);
            if (ImGui.MenuItem("Reverse timing", "", false, !readOnly && current.PickedKeys.Frames.Count > 1))
                current.ReverseTiming();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Play the selected keys backwards. Each keeps its values and ease.");
            if (at >= 0)
                DrawEaseMenu(current, layer, layer.Keys[at], readOnly);
            ImGui.Separator();
        }
        if (TimelineEditor.CanPasteKeys && ImGui.MenuItem("Paste keys at playhead", "Ctrl+V", false, !readOnly))
        {
            current.SelectLayer(layer.Key);
            current.PasteKeys();
        }
        DrawCopyShown(current);
        if (TimelineLayout.Unfolds(layer) && ImGui.MenuItem(current.IsUnfolded(layer.Key) ? "Hide bone rows" : "Show bone rows"))
            current.SetUnfolded(layer.Key, !current.IsUnfolded(layer.Key));
        if (ImGui.MenuItem(layer.Enabled ? "Turn off" : "Turn on", "", false, !readOnly))
            current.Commit(MotionEdits.SetEnabled(doc, layer.Key, !layer.Enabled));
        // With a key picked, Ctrl+D duplicates the keys.
        if (ImGui.MenuItem("Duplicate", current.SelectedKey == null ? "Ctrl+D" : "", false, !readOnly))
            current.DuplicateLayer();
        DrawShareMenus(current, layer, readOnly);
        if (ImGui.MenuItem("Copy layer"))
            current.CopyLayers(layer.Key);
        if (ImGui.MenuItem("Copy all layers"))
            current.CopyLayers();
        DrawPasteLayers(current, readOnly);
        presets.DrawLayerItem(layer);
        if (ImGui.MenuItem("Apply earlier", "", false, !readOnly && index > 0))
            current.Commit(MotionEdits.Reorder(doc, layer.Key, -1));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Move layer up. Layers apply from top to bottom.");
        if (ImGui.MenuItem("Apply later", "", false, !readOnly && index < doc.Motion.Length - 1))
            current.Commit(MotionEdits.Reorder(doc, layer.Key, 1));
        if (ImGui.MenuItem("Delete layer", "", false, !readOnly))
            current.Commit(MotionEdits.Remove(doc, layer.Key));
    }

    /// <summary>
    /// Duplicate to and Sync with: a copy of the layer after another actor's layers, kept the same as this one or not; Stop syncing
    /// ends it here and on the twins.
    /// </summary>
    private void DrawShareMenus(TimelineEditor current, MotionLayer layer, bool readOnly)
    {
        // A prop's layers stay the prop's: no other actor has its bones.
        if (session.LayerShare is not { } share || current.Document.Prop != null)
            return;
        var actors = share.Actors().ToList();
        var synced = share.SyncedWith(layer.Sync);
        // A face clip is never synced: its layers stay its own.
        var shareable = !readOnly && actors.Count > 0 && LayerShare.Shareable(layer) && current.Document.Face == null;
        DrawSendMenu("Duplicate to", false);
        DrawSendMenu("Sync with", true);
        if (ImGui.MenuItem("Stop syncing", "", false, !readOnly && layer.Sync != null))
            share.Stop(current, layer);

        void DrawSendMenu(string label, bool sync)
        {
            using var menu = ImRaii.Menu(label, shareable);
            if (actors.Count == 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Open a clip on another actor first.");
            if (!menu.Success)
                return;
            foreach (var (workspace, name) in actors)
            {
                var twin = sync && synced.Any(other => other.Key == workspace.Key);
                // A link or look at this actor would follow itself on its own clip.
                var follows = LayerShare.PointsAt(layer, workspace.Key);
                if (ImGui.MenuItem(name, "", twin, !twin && !follows && workspace.Settled))
                    current.Refused(share.Send(current, layer, workspace, sync));
                if (follows && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("This layer follows this actor.");
            }
        }
    }

    /// <summary> Scale timing: the picked keys' timing about the playhead, by a typed percent. </summary>
    private void DrawScaleMenu(TimelineEditor current, bool readOnly)
    {
        using var menu = ImRaii.Menu("Scale timing", !readOnly);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Scale the selected keys around the playhead. Press S to scale with the mouse.");
        if (!menu.Success)
            return;
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        ImGui.InputInt("%##scale-timing", ref scalePercent, 0, 0);
        var entered = ImGui.IsItemDeactivatedAfterEdit() && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter));
        var percent = Math.Clamp(scalePercent, KeyTiming.MinPercent, KeyTiming.MaxPercent);
        if (ImGui.MenuItem($"Scale to {percent}%") || entered)
        {
            scalePercent = percent;
            current.ScaleTiming(percent);
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary> Copy what you see: every bone as the lowest pose layer leaves it at the playhead, for Paste pose. </summary>
    private void DrawCopyShown(TimelineEditor current)
    {
        var lowest = PoseEdits.LowestPose(current.Document);
        if (ImGui.MenuItem("Copy what you see", "", false, lowest != null && session.Source != null) && lowest != null && session.Source is { } loaded)
        {
            var frames = posing.FramesAt(loaded, current.Document, lowest, current.Playhead);
            // A prop's view poses the prop's skeleton.
            var data = session.PropShown ? session.Prop!.Data : null;
            var shown = session.PropShown ? data?.Skeleton : session.EditingSkeleton(loaded);
            if (frames == null || shown is not { } skeleton || frames.Through.Length != skeleton.Bones.Length)
                current.Note("Still loading the motion. Try again in a moment.");
            else
            {
                // The bones the clip has tracks for and the layers through the lowest pose move, not the whole skeleton; on a prop
                // the bones its Bones window lists, which its base moves.
                var at = MotionEdits.IndexOf(current.Document, lowest.Key);
                var moving = data != null
                    ? MotionEvaluator.Index(skeleton) is var index ? PropRows.ListedBones(data.Layout).Where(index.ContainsKey).Select(bone => index[bone]).ToHashSet() : null
                    : MotionSymmetry.Animated(skeleton, posing.DecodedTracks(skeleton), current.Document.Motion, at + 1);
                var copy = PoseEdits.Shown(lowest, current.Playhead, skeleton, frames.Through, moving);
                // Both clipboards, so Paste pose and Paste keys (Ctrl+V) each key the whole pose.
                BoneEditor.CopyPose(copy);
                current.CopyKeys(PoseEdits.AsKeys(copy));
                current.Note($"Copied {copy.Bones.Count} bones from this frame. Paste into {lowest.Name} to apply this pose.");
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(lowest == null ? "Add a pose layer first to paste into."
                : $"Copy all moving bones at the playhead. Paste into {lowest.Name} to apply this pose at another frame.");
    }

    private static void DrawPasteLayers(TimelineEditor current, bool readOnly)
    {
        if (ImGui.MenuItem("Paste layers", "", false, !readOnly && TimelineEditor.CanPasteLayers))
            current.PasteLayers();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Add the copied bone layers to this animation. Whole-clip layers span the entire clip.");
    }

    /// <summary>
    /// The ease to the next key of the clicked key, with the other picked keys when it is one of them: the layer's way or one of the
    /// presets, ticked where they all agree. A key's own curve is made in the panel.
    /// </summary>
    private static void DrawEaseMenu(TimelineEditor current, MotionLayer layer, MotionKey key, bool readOnly)
    {
        using var menu = ImRaii.Menu("Ease to next key", !readOnly);
        if (!menu.Success)
            return;
        var agree = current.EaseKeys(layer, key).All(item => item.Ease == key.Ease);
        if (ImGui.MenuItem($"Layer default ({TimelineWindowViews.EaseName(layer.Interpolation)})", "", agree && key.Ease == null))
            current.SetKeyEase(layer, key, null);
        foreach (var mode in TimelineWindowViews.LayerEases)
        {
            if (ImGui.MenuItem(TimelineWindowViews.EaseName(mode), "", agree && key.Ease == mode))
                current.SetKeyEase(layer, key, mode);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(TimelineWindowViews.EaseHint(mode));
        }
    }

    /// <summary> Whether the selection holds an event that can be deleted. </summary>
    public static bool CanDeleteSelection(TimelineEditor current)
    {
        var events = current.Document.Events.IsDefault ? [] : current.Document.Events;
        foreach (var ev in events)
            // Delete takes a stroke hit off with every hit of its layer (StrokeHits.Release), though it doesn't move.
            if (current.IsSelected(ev.Key) && (TimelineEdits.CanMove(ev) || ev.HitsOf != null))
                return true;
        return false;
    }

    /// <summary>
    /// Shortcuts, only while this window is focused, no text is being typed, no control is active
    /// and no menu is open. Space calls <paramref name="togglePlay"/>; taken from the game, it doesn't jump.
    /// Shift+F fits the view. In GPose with no window focused (a click on the character), the Ctrl shortcuts work too.
    /// </summary>
    public void HandleKeys(TimelineEditor current, Action togglePlay)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
        {
            // Plain keys stay the game's there: the GPose and free camera use them.
            if (ShortcutKeys.GameHasKeyboardInGPose() && !ImGui.IsAnyItemActive() && keys.Ctrl)
                CtrlKey(current);
            return;
        }
        var io = ImGui.GetIO();
        if (io.WantTextInput)
            return;
        ImGui.SetNextFrameWantCaptureKeyboard(true);
        keys.Claim();
        // No shortcut uses Up or Down, but the game would tilt the GPose camera with them.
        keys.Hold(VirtualKey.UP);
        keys.Hold(VirtualKey.DOWN);
        if (ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        var readOnly = session.ReadOnly;
        var ctrl = keys.Ctrl;
        var shift = keys.Shift;
        var alt = keys.Alt;
        if (ctrl && CtrlKey(current))
            return;
        if (!ctrl && (keys.Pressed(ImGuiKey.Delete, VirtualKey.DELETE, ctrl: false) || keys.Pressed(ImGuiKey.Backspace, VirtualKey.BACK, ctrl: false)))
        {
            if (!readOnly)
                current.Key(TimelineKey.Delete);
        }
        else if (keys.Pressed(ImGuiKey.LeftArrow, VirtualKey.LEFT, true))
        {
            if (!alt || !readOnly)
                current.Key(TimelineKey.Left, shift, alt);
        }
        else if (keys.Pressed(ImGuiKey.RightArrow, VirtualKey.RIGHT, true))
        {
            if (!alt || !readOnly)
                current.Key(TimelineKey.Right, shift, alt);
        }
        else if (keys.Pressed(ImGuiKey.Home, VirtualKey.HOME))
            current.Key(TimelineKey.Home);
        else if (keys.Pressed(ImGuiKey.End, VirtualKey.END))
            current.Key(TimelineKey.End);
        else if (!ctrl && !alt && keys.Pressed(ImGuiKey.S, VirtualKey.S, ctrl: false))
        {
            // Asked about with no key picked too, so S never walks the character while the Timeline has the keyboard.
            if (!readOnly && current.SelectedKey != null)
                current.Key(TimelineKey.ScaleTiming);
        }
        else if (!ctrl && !alt && keys.Pressed(ImGuiKey.F, VirtualKey.F, ctrl: false))
        {
            // Asked about without Shift too, so the game never takes F while the Timeline has the keyboard.
            if (shift)
                current.Key(TimelineKey.Fit);
        }
        else if (!ctrl && !alt && keys.Pressed(ImGuiKey.Space, VirtualKey.SPACE, ctrl: false))
            togglePlay();
        else if (!ctrl && !alt && keys.Pressed(ImGuiKey.B, VirtualKey.B, ctrl: false))
        {
            if (!readOnly)
                current.Key(TimelineKey.Blend);
        }
        else if (!ctrl && !alt && !shift && keys.Pressed(ImGuiKey.I, VirtualKey.I, ctrl: false))
            current.LoopFrom();
        else if (!ctrl && !alt && !shift && keys.Pressed(ImGuiKey.O, VirtualKey.O, ctrl: false))
            current.LoopTo();
    }

    /// <summary> The Ctrl shortcuts, with Ctrl held; whether one was pressed. </summary>
    private bool CtrlKey(TimelineEditor current)
    {
        var readOnly = session.ReadOnly;
        if (keys.Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
        {
            if (!readOnly)
                current.Key(keys.Shift ? TimelineKey.Redo : TimelineKey.Undo);
        }
        else if (keys.Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true))
        {
            if (!readOnly)
                current.Key(TimelineKey.Redo);
        }
        else if (keys.Pressed(ImGuiKey.D, VirtualKey.D, ctrl: true))
        {
            if (!readOnly)
                current.Key(TimelineKey.Duplicate);
        }
        else if (keys.Pressed(ImGuiKey.C, VirtualKey.C, ctrl: true))
            current.Key(TimelineKey.Copy);
        else if (keys.Pressed(ImGuiKey.V, VirtualKey.V, ctrl: true))
        {
            if (!readOnly)
                current.Key(TimelineKey.Paste);
        }
        else if (keys.Pressed(ImGuiKey.A, VirtualKey.A, ctrl: true))
            current.Key(TimelineKey.SelectAll);
        else
            return false;
        return true;
    }
}
