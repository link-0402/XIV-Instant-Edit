using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The clip band under the ruler: the cut motion's parts, each labelled with the motion's own frames
/// it keeps and a line of how fast the motion moves, the blends where parts join, the loop seam's,
/// and on the ruler how many frames each cut took out. Its right-click menu cuts at the pointer or starts the clip from a
/// still pose there, and the seam's badge at its end selects the seam. The loop seam is measured here for the cut panel too.
/// While the clip is paused it marks the frames that play the playhead's pose the same way, for finding a loop.
/// </summary>
internal sealed class TimelineClipBand(TimelineSession session, MotionDecode decode, BlenderMotionPanel blenderMotion, MirrorControl mirror, ITimelineHost host,
    WorkspaceKey key)
{
    // The motion's speed per frame for the speed line, from the decode it was read from, and its top speed.
    private float[]? speedLine;
    private string? speedLineKey;
    private float speedLineMax;
    // The loop seam as the motion has it (cached per decode and range), and as the cut output plays it.
    private string? rawSeamKey;
    private SeamReport? rawSeam;
    private MotionCuts? outputSeamCuts;
    private int outputSeamLength;
    private string? outputSeamDecode;
    private SeamReport? outputSeam;
    // The seam of what plays, for a clip that ends on frames played again, and the cut output it was measured on.
    private MotionClip? playedSeamOf;
    private int playedSeamLength;
    private SeamReport? playedSeam;
    // The loop seam as the cut output plays with its bone layers, measured on a task.
    private readonly EditedSeam editedSeam = new();
    // Where the seam's badge was drawn last, in screen pixels: a click there selects the seam.
    private (Vector2 Min, Vector2 Max)? seamBadge;
    // The motion as the cuts play it, sampled for pose matches once per output motion; the frames playing
    // the playhead's pose the same way, for the samples and playhead they were found for; and where their
    // marks were drawn last, in screen pixels.
    private (MotionClip Motion, Quaternion[][] Poses)? matchPoses;
    private (Quaternion[][] Poses, int Playhead, IReadOnlyList<PoseMatch> Found)? matches;
    private readonly List<(float X, PoseMatch Match)> marks = [];
    private (float Top, float Bottom) markBand;
    // The chain after the band's legend while this clip's timing is linked with other actors' clips.
    private static readonly string ChainGlyph = FontAwesomeIcon.Link.ToIconString();
    // The motion's key poses as ticks along the band's bottom edge, below the pose matches' marks: where they were drawn last, in screen pixels.
    private readonly List<(float X, KeyPose Pose)> keyTicks = [];
    private (float Top, float Bottom) tickBand;

    /// <summary>The clip band's height for <paramref name="doc"/>: none on an expression's timeline, which is never cut.</summary>
    public static float Height(TimelineDocument doc, float row) => !doc.HasClip ? 0 : row * TimelineLayout.TallRow;

    public void Draw(ImDrawListPtr drawList, TimelineEditor current, TimelineGeometry geometry, Vector2 min, Vector2 max,
        float trackLeft, TimelineHit hit)
    {
        marks.Clear();
        keyTicks.Clear();
        if (geometry.Clip <= 0)
        {
            // No band drawn (an expression's timeline, a prop's view): the badge of one drawn before takes no click.
            seamBadge = null;
            return;
        }
        var doc = current.Document;
        var view = current.View;
        var top = min.Y + geometry.Ruler;
        var bottom = top + geometry.Clip;
        var line = Math.Max(1, MathF.Floor(Theme.Scale));
        var fontSize = ImGui.GetFontSize();
        var motion = TimelineWindowViews.LaneColour(TimelineLane.Motion);
        drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(max.X, bottom), TimelineUi.U32(Theme.PanelBg));
        drawList.AddRectFilled(new Vector2(min.X, top), new Vector2(min.X + Theme.Scaled(3), bottom), TimelineUi.U32(motion));
        drawList.AddText(new Vector2(min.X + Theme.Scaled(30), top + (geometry.Clip - fontSize) / 2), TimelineUi.U32(Theme.Label), TimelineWindowViews.ClipLegend);
        // Linked timing: a chain after the legend, naming the actors whose clips take this clip's timing edits.
        if (current.Timing?.PeersOf(current) is { Count: > 0 } peers)
        {
            var chain = new Vector2(min.X + Theme.Scaled(36) + ImGui.CalcTextSize(TimelineWindowViews.ClipLegend).X, top + (geometry.Clip - fontSize) / 2);
            using (LinkUi.Fonts.Icons())
                drawList.AddText(ImGui.GetFont(), fontSize * .8f, chain + new Vector2(0, fontSize * .1f), TimelineUi.U32(Theme.Accent), ChainGlyph);
            if (ImGui.IsMouseHoveringRect(chain, chain + new Vector2(fontSize, fontSize)))
                ImGui.SetTooltip(TimelineWindowViews.TimingLinkedWith(peers.Select(peer => peer.Name)));
        }

        var cuts = CutEdits.CutsOf(doc);
        var speeds = session.Source is { Standalone: false } loaded ? SpeedLine(loaded) : null;
        var ease = cuts.Ease > 0 && decode.Decoded is { } decoded && speeds != null ? MotionCutter.EaseOf(decoded, cuts, doc.Length) : (Frames: 0d, Rate: 1d, AtEnd: false);
        var barTop = top + Theme.Scaled(3);
        var barBottom = bottom - Theme.Scaled(3);
        var middle = (barTop + barBottom) / 2;
        drawList.PushClipRect(new Vector2(trackLeft, top), new Vector2(max.X, bottom), true);
        for (var i = 0; i < cuts.Parts.Length; i++)
        {
            var start = cuts.PartStart(i, doc.Length);
            var end = cuts.PartEnd(i, doc.Length);
            var left = trackLeft + view.X((float)start);
            var right = trackLeft + view.X((float)end);
            if (right < trackLeft || left > max.X)
                continue;
            var hot = hit.Part is TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight && hit.Cut == i;
            var rounding = Theme.Scaled(3);
            drawList.AddRectFilled(new Vector2(left, barTop), new Vector2(right, barBottom), TimelineUi.U32(Theme.WithAlpha(motion, hot ? .5f : .35f)), rounding);
            drawList.AddRect(new Vector2(left, barTop), new Vector2(right, barBottom), TimelineUi.U32(Theme.WithAlpha(motion, .9f)), rounding, ImDrawFlags.None, line);
            if (current.SelectedCut is { Target: TimelineCutTarget.Part, Index: var selected } && selected == i)
                drawList.AddRect(new Vector2(left - 1, barTop - 1), new Vector2(right + 1, barBottom + 1), TimelineUi.U32(Theme.Accent), rounding, ImDrawFlags.None, Theme.Scaled(2));
            // The first part that shows, as much as shows.
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.BandPart, new Vector2(Math.Max(left, trackLeft), barTop), new Vector2(Math.Min(right, max.X), barBottom));
            // A blend part plays none of the motion's own frames: no speed line, a ramp from its start to its end instead.
            if (cuts.Parts[i].Blend)
                drawList.AddLine(new Vector2(left, barBottom - Theme.Scaled(2)), new Vector2(right, middle), TimelineUi.U32(Theme.WithAlpha(Theme.Accent, .8f)), line);
            else if (speeds != null && speedLineMax > 0)
                DrawSpeedLine(drawList, cuts, ease, doc.Length, view, trackLeft, start, end, cuts.Parts[i].Stretch, speeds, middle, barBottom, line);
            drawList.PushClipRect(new Vector2(left, top), new Vector2(right, bottom), true);
            drawList.AddText(new Vector2(left + Theme.Scaled(4), barTop + Theme.Scaled(1)), TimelineUi.U32(Theme.Label), TimelineWindowViews.PartLabel(cuts.Parts[i], end - start, cuts.Repeats(i)) +
                (i == 0 && MirrorEdits.On(doc) ? TimelineWindowViews.MirroredPart : ""));
            drawList.PopClipRect();
        }
        // Joins: a bow-tie as wide as the frames each blend really uses.
        for (var j = 0; j < cuts.Joins.Length; j++)
        {
            var (before, after) = MotionCutter.Window(cuts, j, doc.Length);
            var at = cuts.PartEnd(j, doc.Length);
            var x = trackLeft + view.X((float)at);
            var chosen = current.SelectedCut is { Target: TimelineCutTarget.Join, Index: var index } && index == j ||
                         hit.Part is TimelinePart.Join or TimelinePart.JoinEdge && hit.Cut == j;
            var fill = TimelineUi.U32(Theme.WithAlpha(Theme.Accent, chosen ? .85f : .55f));
            if (before > 0)
                drawList.AddTriangleFilled(new Vector2(trackLeft + view.X((float)(at - before)), barTop),
                    new Vector2(trackLeft + view.X((float)(at - before)), barBottom), new Vector2(x, middle), fill);
            if (after > 0)
                drawList.AddTriangleFilled(new Vector2(trackLeft + view.X((float)(at + after)), barTop),
                    new Vector2(x, middle), new Vector2(trackLeft + view.X((float)(at + after)), barBottom), fill);
            drawList.AddLine(new Vector2(TimelineUi.Crisp(x), barTop), new Vector2(TimelineUi.Crisp(x), barBottom), TimelineUi.U32(Theme.Accent), line);
            if (x >= trackLeft && x <= max.X)
                Tours.TourTargets.MarkRect(Tours.TourTargetIds.BandJoin, new Vector2(x - Theme.Scaled(6), barTop), new Vector2(x + Theme.Scaled(6), barBottom));
        }
        // The seam, on a loop: a wedge rising into the end, or out of the start for a blend placed after.
        if (current.Loops && cuts.Seam != null)
        {
            var (before, after) = MotionCutter.Window(cuts, -1, doc.Length);
            var chosen = current.SelectedCut is { Target: TimelineCutTarget.Seam } || hit.Part is TimelinePart.Seam or TimelinePart.SeamEdge;
            var fill = TimelineUi.U32(Theme.WithAlpha(Theme.Accent, chosen ? .85f : .55f));
            var end = trackLeft + view.X(doc.Length);
            if (before > 0)
                drawList.AddTriangleFilled(new Vector2(trackLeft + view.X((float)(doc.Length - before)), barBottom),
                    new Vector2(end, barTop), new Vector2(end, barBottom), fill);
            if (after > 0)
                drawList.AddTriangleFilled(new Vector2(trackLeft + view.X(0), barTop),
                    new Vector2(trackLeft + view.X((float)after), barBottom), new Vector2(trackLeft + view.X(0), barBottom), fill);
        }
        // The seam's ease, on a loop: a ramp from slow at the seam up to normal speed, and its inner edge as a line to drag.
        if (current.Loops && cuts.Ease > 0)
        {
            var chosen = current.SelectedCut is { Target: TimelineCutTarget.Seam } || hit.Part is TimelinePart.Seam or TimelinePart.EaseEdge;
            var (from, to) = cuts.EaseSpan(doc.Length);
            float slow = trackLeft + view.X((float)(cuts.EaseEnd ? to : from)), full = trackLeft + view.X((float)(cuts.EaseEnd ? from : to));
            drawList.AddTriangleFilled(new Vector2(slow, barBottom), new Vector2(full, barTop), new Vector2(full, barBottom),
                TimelineUi.U32(Theme.WithAlpha(Theme.Accent, chosen ? .6f : .35f)));
            drawList.AddLine(new Vector2(TimelineUi.Crisp(full), barTop), new Vector2(TimelineUi.Crisp(full), barBottom), TimelineUi.U32(Theme.Accent), line);
        }
        DrawMatches(drawList, current, max, trackLeft, barTop, barBottom, line);
        DrawKeyPoses(drawList, current, max, trackLeft, bottom, line);
        DrawDecodeState(drawList, max, top, bottom);
        DrawSeamBadge(drawList, current, max, trackLeft, top, bottom);
        drawList.PopClipRect();
        DrawRemovedMarkers(drawList, cuts, doc.Length, view, min, max, trackLeft, top);
        drawList.AddLine(new Vector2(min.X, TimelineUi.Crisp(top)), new Vector2(max.X, TimelineUi.Crisp(top)), TimelineUi.U32(Theme.WithAlpha(Theme.TreeLine, .5f)), line);
    }

    /// <summary>
    /// The speed line inside one part: the motion's speed at the source frame each output frame plays, in the
    /// bar's lower half; under the start's <paramref name="ease"/> slowed as much as the ease slows it, and divided by the
    /// part's <paramref name="stretch"/>, so a slowed part reads as slower.
    /// </summary>
    private void DrawSpeedLine(ImDrawListPtr drawList, MotionCuts cuts, (double Frames, double Rate, bool AtEnd) ease, int length, TimelineView view,
        float trackLeft, double start, double end, double stretch, float[] speeds, float middle, float barBottom, float line)
    {
        var first = Math.Max(start, view.First);
        var last = Math.Min(end, view.Last);
        if (last <= first)
            return;
        var step = Math.Max(1, 2 / view.Scale);
        var colour = TimelineUi.U32(Theme.WithAlpha(Theme.Label, .55f));
        var height = (barBottom - middle) * .9f;
        Vector2? previous = null;
        for (var o = first; o <= last + step / 2; o += step)
        {
            var at = Math.Min(o, last);
            var played = MotionCutter.EasedTime(at, ease, length);
            // How fast the ease plays this frame, a step forward, or back at the very end.
            var probe = at + .1 <= length ? .1 : -.1;
            var pace = ease.Frames > 0 ? (MotionCutter.EasedTime(at + probe, ease, length) - played) / probe : 1;
            var frame = Math.Clamp((int)cuts.SourceAt(played, length), 0, speeds.Length - 1);
            var speed = (float)(speeds[frame] * pace / stretch);
            var point = new Vector2(trackLeft + view.X((float)at), barBottom - Math.Min(1, speed / speedLineMax) * height);
            if (previous is { } from)
                drawList.AddLine(from, point, colour, line);
            previous = point;
        }
    }

    /// <summary>
    /// The frames playing the playhead's pose the same way (see <see cref="PoseMatches"/>), in the motion as
    /// the cuts play it; null while the clip plays (the editor's clock, or the playhead following the game in
    /// Preview, Live or Follow), during a drag, or before its motion is read. The motion
    /// is sampled once per cut and length (<see cref="MotionDecode.OutputMotion"/> keeps it), and searched once per playhead.
    /// </summary>
    public IReadOnlyList<PoseMatch>? Matches(TimelineEditor current)
    {
        if (current.Playing || session.PlayheadFollows || current.Gesture != TimelineGesture.None || !current.Document.HasClip ||
            session.Source is not { Standalone: false } loaded || decode.DecodedPose(loaded) is not { } decoded)
            return null;
        var motion = decode.OutputMotion(current, decoded);
        if (matchPoses is not { } sampled || !ReferenceEquals(sampled.Motion, motion))
            matchPoses = sampled = (motion, PoseMatches.Sample(motion));
        if (matches is { } cached && ReferenceEquals(cached.Poses, sampled.Poses) && cached.Playhead == current.Playhead)
            return cached.Found;
        var found = PoseMatches.Find(sampled.Poses, current.Playhead);
        matches = (sampled.Poses, current.Playhead, found);
        return found;
    }

    /// <summary>On a paused clip, a mark at each frame playing the playhead's pose the same way; the one under the pointer brighter.</summary>
    private void DrawMatches(ImDrawListPtr drawList, TimelineEditor current, Vector2 max, float trackLeft, float top, float bottom, float line)
    {
        markBand = (top, bottom);
        if (Matches(current) is not { Count: > 0 } found)
            return;
        var size = Theme.Scaled(4);
        foreach (var match in found)
        {
            var x = TimelineUi.Crisp(trackLeft + current.View.X(match.Frame));
            if (x >= trackLeft - size && x <= max.X + size)
                marks.Add((x, match));
        }
        var hot = MarkAt(ImGui.GetIO().MousePos);
        foreach (var (x, match) in marks)
        {
            var lit = hot == match;
            var colour = TimelineUi.U32(Theme.WithAlpha(Theme.Success, lit ? 1f : .75f));
            drawList.AddLine(new Vector2(x, top), new Vector2(x, bottom), colour, lit ? line * 2 : line);
            var middle = top + size;
            drawList.AddTriangleFilled(new Vector2(x - size, middle), new Vector2(x, middle - size), new Vector2(x + size, middle), colour);
            drawList.AddTriangleFilled(new Vector2(x - size, middle), new Vector2(x + size, middle), new Vector2(x, middle + size), colour);
        }
    }

    /// <summary>The pose match whose mark is under <paramref name="mouse"/> (screen pixels), as last drawn.</summary>
    public PoseMatch? MarkAt(Vector2 mouse)
    {
        if (marks.Count == 0 || mouse.Y < markBand.Top || mouse.Y > markBand.Bottom)
            return null;
        var reach = Theme.Scaled(5);
        PoseMatch? best = null;
        var closest = float.MaxValue;
        foreach (var (x, match) in marks)
            if (Math.Abs(mouse.X - x) is var distance && distance <= reach && distance < closest)
                (best, closest) = (match, distance);
        return best;
    }

    /// <summary>
    /// With the motion's markers shown, a tick at each key pose rising from the band's bottom edge into the bar, a small
    /// triangle at its foot; the pose matches' marks are checked first where they overlap. The one under the pointer brighter.
    /// </summary>
    private void DrawKeyPoses(ImDrawListPtr drawList, TimelineEditor current, Vector2 max, float trackLeft, float bottom, float line)
    {
        tickBand = (bottom - Theme.Scaled(7), bottom);
        if (!current.Document.HasClip || current.ShownMarkers is not { } markers)
            return;
        var reach = Theme.Scaled(4);
        foreach (var pose in markers.Poses)
        {
            var x = TimelineUi.Crisp(trackLeft + current.View.X(pose.Frame));
            if (x >= trackLeft - reach && x <= max.X + reach)
                keyTicks.Add((x, pose));
        }
        var hot = KeyPoseAt(ImGui.GetIO().MousePos);
        var cap = Theme.Scaled(3);
        foreach (var (x, pose) in keyTicks)
        {
            var lit = hot == pose;
            var colour = TimelineUi.U32(lit ? Theme.Text : Theme.Label);
            drawList.AddLine(new Vector2(x, tickBand.Top), new Vector2(x, tickBand.Bottom), colour, lit ? line * 2 : line);
            drawList.AddTriangleFilled(new Vector2(x - cap, bottom), new Vector2(x, bottom - cap - Theme.Scaled(1)), new Vector2(x + cap, bottom), colour);
        }
    }

    /// <summary>The key pose whose tick is under <paramref name="mouse"/> (screen pixels), as last drawn; the tick strip only.</summary>
    public KeyPose? KeyPoseAt(Vector2 mouse)
    {
        if (keyTicks.Count == 0 || mouse.Y < tickBand.Top || mouse.Y > tickBand.Bottom)
            return null;
        var reach = Theme.Scaled(4);
        KeyPose? best = null;
        var closest = float.MaxValue;
        foreach (var (x, pose) in keyTicks)
            if (Math.Abs(mouse.X - x) is var distance && distance <= reach && distance < closest)
                (best, closest) = (pose, distance);
        return best;
    }

    /// <summary>The tooltip of the key pose tick under the pointer; whether there is one.</summary>
    public bool DrawKeyPoseTooltip(bool readOnly)
    {
        if (KeyPoseAt(ImGui.GetIO().MousePos) is not { } pose)
            return false;
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (Lu.HoverDelay($"key-pose:{pose.Frame}"))
            ImGui.SetTooltip(KeyPoseText(pose, readOnly));
        return true;
    }

    /// <summary>A key pose tick's tooltip: its frame, how many bones key there, and what a click does.</summary>
    public static string KeyPoseText(KeyPose pose, bool readOnly)
    {
        var at = pose.Bones switch
        {
            0 => $"Frame {pose.Frame}.",
            1 => $"Frame {pose.Frame}: 1 bone keyed.",
            _ => $"Frame {pose.Frame}: {pose.Bones} bones keyed.",
        };
        return at + (readOnly ? " Click to go there." : " Click to edit motion keys.");
    }

    /// <summary>While the motion is read, how far along on the band's right; why it failed when it did.</summary>
    private void DrawDecodeState(ImDrawListPtr drawList, Vector2 max, float top, float bottom)
    {
        string? text = null;
        var colour = Theme.Muted;
        if (decode.Reading)
            text = decode.Status;
        else if (session.Source != null && decode.FailedFor(session.Source))
            (text, colour) = ("Couldn't read the motion: " + decode.Error, Theme.Warning);
        if (text == null)
            return;
        var size = ImGui.CalcTextSize(text);
        drawList.AddText(new Vector2(max.X - size.X - Theme.Scaled(6), top + (bottom - top - size.Y) / 2), TimelineUi.U32(colour), text);
    }

    /// <summary>On the ruler, where frames were cut out and how many: at each join, and at a trimmed start or end.</summary>
    private static void DrawRemovedMarkers(ImDrawListPtr drawList, MotionCuts cuts, int length, TimelineView view, Vector2 min, Vector2 max,
        float trackLeft, float rulerBottom)
    {
        drawList.PushClipRect(new Vector2(trackLeft, min.Y), new Vector2(max.X, rulerBottom), true);
        var colour = TimelineUi.U32(Theme.Warning);
        foreach (var (at, frames) in CutEdits.RemovedMarks(cuts, length))
        {
            var x = TimelineUi.Crisp(trackLeft + view.X((float)at));
            var text = TimelineWindowViews.RemovedMarker(frames);
            var size = ImGui.CalcTextSize(text);
            drawList.AddLine(new Vector2(x, rulerBottom - Theme.Scaled(6)), new Vector2(x, rulerBottom), colour, Math.Max(1, MathF.Floor(Theme.Scale)));
            drawList.AddText(new Vector2(Math.Max(trackLeft, x - size.X / 2), rulerBottom - size.Y - Theme.Scaled(5)), colour, text);
        }
        drawList.PopClipRect();
    }

    /// <summary>The motion's speed per frame for the speed line, read once per decode; null until the motion is decoded, which this starts.</summary>
    private float[]? SpeedLine(AnimationTimelineSource loaded)
    {
        if (decode.DecodedPose(loaded) is not { } clip)
            return null;
        if (speedLineKey != decode.DecodedKey || speedLine == null)
        {
            speedLine = LoopSeam.Speeds(clip);
            speedLineMax = speedLine.Length == 0 ? 0 : speedLine.Max();
            speedLineKey = decode.DecodedKey;
        }
        return speedLine;
    }

    /// <summary>The clip band's tooltip: what the part, edge, join or seam under the pointer does.</summary>
    public static bool DrawTooltip(TimelineHit hit, MotionCuts cuts, bool readOnly)
    {
        if (hit.Part is not (TimelinePart.ClipRow or TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight or
                TimelinePart.Join or TimelinePart.JoinEdge or TimelinePart.Seam or TimelinePart.SeamEdge or TimelinePart.EaseEdge))
            return false;
        if (!Lu.HoverDelay($"clip:{hit.Part}:{hit.Cut}"))
            return true;
        // At a blend part, its own edges resize it and its neighbours' edges roll into it.
        bool Blend(int part) => part >= 0 && part < cuts.Parts.Length && cuts.Parts[part].Blend;
        var edgeBlend = hit.Part is TimelinePart.ClipLeft or TimelinePart.ClipRight && Blend(hit.Cut);
        var edgeRoll = hit.Part == TimelinePart.ClipLeft && Blend(hit.Cut - 1) || hit.Part == TimelinePart.ClipRight && Blend(hit.Cut + 1);
        ImGui.SetTooltip(hit.Part switch
        {
            TimelinePart.ClipLeft or TimelinePart.ClipRight when !readOnly && edgeBlend => TimelineWindowViews.BlendEdgeTip,
            TimelinePart.ClipLeft when !readOnly && edgeRoll => TimelineWindowViews.RollEdgeTip,
            // Shift+drag stretches any part that isn't a blend, this one beside a blend included.
            TimelinePart.ClipRight when !readOnly && edgeRoll => TimelineWindowViews.RollEdgeTip + " " + TimelineWindowViews.StretchEdgeTip,
            TimelinePart.ClipLeft when !readOnly => "Drag to trim the start of this part.",
            TimelinePart.ClipRight when !readOnly => "Drag to trim the end of this part. " + TimelineWindowViews.StretchEdgeTip,
            TimelinePart.JoinEdge or TimelinePart.SeamEdge when !readOnly => "Drag to change the blend length.",
            TimelinePart.EaseEdge when !readOnly => "Drag to change the ease-in length.",
            TimelinePart.Join => "Blend where two parts meet. Click to select it, or click again for the part underneath.",
            TimelinePart.Seam => "Loop seam where the end meets the start. Click to select it, or click again for the part underneath.",
            TimelinePart.ClipPart when !readOnly && hit.Cut > 0 && hit.Cut < cuts.Parts.Length && !Blend(hit.Cut) =>
                TimelineWindowViews.PartMoveTip + "\n" + TimelineWindowViews.ClipBodyTip,
            TimelinePart.ClipPart when !readOnly && hit.Cut == 0 && cuts.Parts.Length > 1 => TimelineWindowViews.FirstPartTip + "\n" + TimelineWindowViews.ClipBodyTip,
            _ => TimelineWindowViews.ClipBodyTip,
        });
        return true;
    }

    // The frame the menu last drew in, for the guided tours.
    private int menuShownFrame = -1;

    /// <summary>The clip band's menu drew this frame or the last.</summary>
    public bool MenuShown => ImGui.GetFrameCount() - menuShownFrame <= 1;

    /// <summary>The clip band's right-click menu, at the frame it was opened on.</summary>
    public void DrawMenu(TimelineEditor current, bool readOnly, int frame)
    {
        menuShownFrame = ImGui.GetFrameCount();
        var menu = TimelineWindowViews.ClipMenu;
        if (ImGui.MenuItem(menu[0], "", false, !readOnly))
            current.CutAt(frame);
        Tours.TourTargets.Mark(Tours.TourTargetIds.MenuCutHere);
        if (ImGui.MenuItem(menu[1], "", false, !readOnly))
            current.RemoveAfter(frame);
        Tours.TourTargets.Mark(Tours.TourTargetIds.MenuRemoveToEnd);
        if (ImGui.MenuItem(menu[2], "", false, !readOnly))
            current.RemoveBefore(frame);
        var part = current.SelectedCut is { Target: TimelineCutTarget.Part };
        if (ImGui.MenuItem(menu[3], "Del", false, !readOnly && part))
            current.RemoveSelectedPart();
        var repeatable = current.SelectedCut is { Target: TimelineCutTarget.Part, Index: var picked } && CutEdits.CanRepeat(current.Document, picked);
        if (ImGui.MenuItem(menu[4], "", false, !readOnly && repeatable))
            current.RepeatSelectedPart();
        var cuts = CutEdits.CutsOf(current.Document);
        if (current.SelectedCut is { Target: TimelineCutTarget.Part, Index: var selected } && selected < cuts.Parts.Length)
        {
            var blend = cuts.Parts[selected].Blend;
            if (ImGui.MenuItem(blend ? TimelineWindowViews.PlayItsMotion : TimelineWindowViews.ReplaceWithBlend, "B", false,
                    !readOnly && (blend || CutEdits.CanBlend(cuts, selected))))
                current.ToggleSelectedBlend();
        }
        if (current.Timing is { } timing && timing.PeersOf(current).Count > 0 && ImGui.MenuItem(TimelineWindowViews.UnlinkTiming, "", false, !readOnly))
            timing.Unlink(current);
        // Without markers (still read, failed, or a standalone source) the layer would have no keys to show.
        if (ImGui.MenuItem("Edit motion keys", "", false, !readOnly && current.ShownMarkers != null))
            current.EditMotionKeys(frame);
        Tours.TourTargets.Mark(Tours.TourTargetIds.MenuMotionKeys);
        // A face starts from Neutral face instead.
        if (current.Document.Face == null)
        {
            var still = readOnly ? "Wait for the timeline to finish." : blenderMotion.StillUnavailable(current);
            if (ImGui.MenuItem("Still pose (start from scratch)", "", false, still == null))
                blenderMotion.HoldStill(current, frame);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(still ?? "Hold this pose for the whole clip and add a pose layer to animate it.");
            DrawMirror();
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Fit", "Shift+F"))
            current.Fit();
    }

    /// <summary>
    /// Mirror animation, ticked while on, and the same with the other actors' clips. Turning it off turns off theirs too, so a pair is never
    /// left half mirrored.
    /// </summary>
    private void DrawMirror()
    {
        var others = host.MirrorWith(key);
        var (on, state) = (mirror.On, mirror.State);
        var why = mirror.Unavailable;
        if (ImGui.MenuItem(TimelineWindowViews.MirrorAnimation, "", on, why == null))
            host.Mirror(on ? [key, .. others.Where(other => other.Control.On && other.Control.State == state).Select(other => other.Key)] : [key], !state);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(why ?? "Swaps left and right. Your bone layers follow.");
        var together = others.All(other => other.Control.State == state);
        var whyAll = others.Count == 0 ? "No partner has an animation open." : why ?? others.Select(other => other.Control.Unavailable).FirstOrDefault(reason => reason != null);
        // With only this one mirrored, the others follow it.
        if (ImGui.MenuItem(TimelineWindowViews.MirrorWithPartners, "", on && others.Count > 0 && together, whyAll == null))
            host.Mirror([key, .. others.Select(other => other.Key)], on && !together ? state : !state);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(whyAll ?? "Mirrors everyone, so the pose still fits together.");
    }

    /// <summary>
    /// The loop seam as the motion has it between the first part's start and the last part's end (what
    /// a blend absorbs and Fix loop works from), as the cuts play it (with a seam blend or an eased start,
    /// the cut motion is measured, once per change and never during a drag or a field edit), and as it plays with the bone
    /// layers (see <see cref="EditedSeam"/>): while that is measured the last measure of the same decode stands,
    /// else the cut seam, and <paramref name="measured"/> is false. With no layer changing the motion, or layers
    /// the measure fails on, it is the cut seam.
    /// </summary>
    public (SeamReport Raw, SeamReport Cut, SeamReport Edited) SeamOf(TimelineEditor current, MotionClip decoded, out bool measured)
    {
        var (raw, cut) = CutSeamOf(current, decoded);
        measured = true;
        var doc = current.Document;
        if (!MotionEvaluator.Changes(doc.Motion))
            return (raw, cut, cut);
        var output = decode.OutputMotion(current, decoded);
        var decodeKey = decode.DecodedKey ?? "";
        // A field drag holds history open without a pointer gesture; both edit the document every frame.
        var gesture = current.Gesture != TimelineGesture.None || current.History.InGesture;
        if (editedSeam.Report(decodeKey, output, doc, gesture, out var failed) is { } edited)
            return (raw, cut, edited);
        if (failed)
            return (raw, cut, cut);
        measured = false;
        return (raw, cut, editedSeam.Last(decodeKey) ?? cut);
    }

    /// <summary>
    /// The loop seam as the motion has it between the first part's start and the last part's end, and as the cuts play it.
    /// When the clip ends on frames played again, both are the seam of what plays (<see cref="CutEdits.SeamSourceRange"/>).
    /// </summary>
    private (SeamReport Raw, SeamReport Cut) CutSeamOf(TimelineEditor current, MotionClip decoded)
    {
        var doc = current.Document;
        var cuts = CutEdits.CutsOf(doc);
        // The last cut stands through a drag or a field edit (MotionDecode.OutputMotion): its seam isn't the new cuts'.
        var gesture = current.Gesture != TimelineGesture.None || current.History.InGesture;
        if (CutEdits.SeamSourceRange(cuts) is not (var from, var to))
        {
            // The output is cut once per change and kept during a drag, so this measures once per change too.
            var played = decode.OutputMotion(current, decoded);
            if (playedSeam == null || !ReferenceEquals(playedSeamOf, played) || playedSeamLength != doc.Length && !gesture)
            {
                playedSeam = LoopSeam.Analyze(played, 0, doc.Length);
                (playedSeamOf, playedSeamLength) = (played, doc.Length);
            }
            return (playedSeam, playedSeam);
        }
        var key = $"{decode.DecodedKey}|{from}|{to}";
        if (rawSeam == null || rawSeamKey != key)
        {
            rawSeam = LoopSeam.Analyze(decoded, from, to);
            rawSeamKey = key;
        }
        if (cuts.Seam is not { Frames: > 0 } && cuts.Ease <= 0)
            return (rawSeam, rawSeam);
        var stale = !ReferenceEquals(outputSeamCuts, doc.Cuts) || outputSeamLength != doc.Length || outputSeamDecode != decode.DecodedKey;
        if (stale && !gesture)
        {
            outputSeam = LoopSeam.Analyze(decode.OutputMotion(current, decoded), 0, doc.Length);
            (outputSeamCuts, outputSeamLength, outputSeamDecode) = (doc.Cuts, doc.Length, decode.DecodedKey);
            stale = false;
        }
        return (rawSeam, !stale && outputSeam is { } shown ? shown : rawSeam);
    }

    /// <summary>The seam's badge at the clip band's end, on a loop whose motion is read; a click on it selects the seam.</summary>
    private void DrawSeamBadge(ImDrawListPtr drawList, TimelineEditor current, Vector2 max, float trackLeft, float top, float bottom)
    {
        seamBadge = null;
        if (!current.Loops || session.Source is not { Standalone: false } loaded || decode.DecodedPose(loaded) is not { } decoded)
            return;
        var shown = SeamOf(current, decoded, out _).Edited.State;
        var text = TimelineWindowViews.SeamBadge(shown);
        var size = ImGui.CalcTextSize(text);
        var pad = Theme.Scaled(4);
        var end = trackLeft + current.View.X(current.Document.Length);
        var left = Math.Min(end + Theme.Scaled(6), max.X - size.X - pad * 2 - Theme.Scaled(4));
        var rect = (new Vector2(left, top + Theme.Scaled(3)), new Vector2(left + size.X + pad * 2, bottom - Theme.Scaled(3)));
        var colour = shown == SeamState.Clean ? Theme.Muted : Theme.Warning;
        drawList.AddRectFilled(rect.Item1, rect.Item2, TimelineUi.U32(Theme.WithAlpha(colour, .18f)), Theme.Scaled(3));
        drawList.AddRect(rect.Item1, rect.Item2, TimelineUi.U32(Theme.WithAlpha(colour, .7f)), Theme.Scaled(3));
        drawList.AddText(new Vector2(left + pad, (top + bottom - size.Y) / 2), TimelineUi.U32(colour), text);
        seamBadge = rect;
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.BandSeam, rect.Item1, rect.Item2);
    }

    /// <summary>Whether a click at <paramref name="mouse"/> (screen pixels) is on the seam's badge.</summary>
    public bool OnSeamBadge(Vector2 mouse) =>
        seamBadge is { } badge && mouse.X >= badge.Min.X && mouse.X <= badge.Max.X && mouse.Y >= badge.Min.Y && mouse.Y <= badge.Max.Y;
}
