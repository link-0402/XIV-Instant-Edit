using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The properties panel for the clip band: a part (its frames, removing frames or playing them again, removing it, a blend in its place), a join
/// (its blend's length and place, the jump it blends away) and the loop seam (its state, the jump, a stall, and the
/// blend or ease an older edit gave it).
/// </summary>
internal sealed class CutPanel(TimelineSession session, MotionDecode decode, TimelineClipBand clipBand)
{
    // The Remove frames and Repeat frames fields of the selected part, Copy events and keys, and which part and range they were filled for.
    private int removeFrom, removeTo, repeatFrom, repeatTo;
    private bool repeatCopy;
    private string? removeFor;

    public void Draw(TimelineEditor current)
    {
        if (current.SelectedCut is not { } cut)
            return;
        var doc = current.Document;
        var cuts = CutEdits.CutsOf(doc);
        var decoded = session.Source is { Standalone: false } loaded ? decode.DecodedPose(loaded) : null;
        switch (cut.Target)
        {
            case TimelineCutTarget.Part when cut.Index >= 0 && cut.Index < cuts.Parts.Length:
                DrawPartPanel(current, cuts, cut.Index, decoded);
                break;
            case TimelineCutTarget.Join when cut.Index >= 0 && cut.Index < cuts.Joins.Length:
                DrawJoinPanel(current, cuts, cut.Index, decoded);
                break;
            case TimelineCutTarget.Seam when current.Loops:
                DrawSeamPanel(current, cuts, decoded);
                break;
            default:
                Lu.EmptyState(FontAwesomeIcon.MousePointer, "Select an event",
                    "Click an event or a bone layer to edit it. Double-click a lane to add one.");
                break;
        }
    }

    private void DrawPartPanel(TimelineEditor current, MotionCuts cuts, int index, MotionClip? decoded)
    {
        var doc = current.Document;
        var readOnly = session.ReadOnly;
        var part = cuts.Parts[index];
        var start = cuts.PartStart(index, doc.Length);
        var end = cuts.PartEnd(index, doc.Length);
        Title(FontAwesomeIcon.Film, cuts.Parts.Length == 1 ? "Clip motion" : $"Part {index + 1} of {cuts.Parts.Length}");
        Lu.HintWrapped(part.Blend ? TimelineWindowViews.BlendRange(start, end) : TimelineWindowViews.PartRange(part, start, end, cuts.Repeats(index)));
        ImGui.Spacing();
        if (part.Blend)
            DrawBlendPart(current, part, index, start, end, decoded, readOnly);
        else
            DrawPlaysOver(current, part, index, start, end, readOnly);
        var key = $"{index}|{TimelineSnap.Round(start)}|{TimelineSnap.Round(end)}";
        if (removeFor != key)
        {
            removeFor = key;
            (removeFrom, removeTo) = (TimelineSnap.Round(start), TimelineSnap.Round(end));
            (repeatFrom, repeatTo, repeatCopy) = (removeFrom, removeTo, false);
        }
        var row = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Remove frames");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(70));
        ImGui.InputInt("##remove-from", ref removeFrom, 0, 0);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "to");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(70));
        ImGui.InputInt("##remove-to", ref removeTo, 0, 0);
        (removeFrom, removeTo) = (Math.Clamp(removeFrom, 0, doc.Length), Math.Clamp(removeTo, 0, doc.Length));
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly || removeTo <= removeFrom))
        {
            if (ImGui.Button("Remove"))
                current.RemoveRange(removeFrom, removeTo);
        }
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.CutRemoveFrames, row);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Remove these frames and shift what follows earlier.");
        row = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Repeat frames");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(70));
        ImGui.InputInt("##repeat-from", ref repeatFrom, 0, 0);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "to");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(70));
        ImGui.InputInt("##repeat-to", ref repeatTo, 0, 0);
        (repeatFrom, repeatTo) = (Math.Clamp(repeatFrom, 0, doc.Length), Math.Clamp(repeatTo, 0, doc.Length));
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly || repeatTo <= repeatFrom))
        {
            if (ImGui.Button("Repeat"))
                current.Repeat(repeatFrom, repeatTo, repeatCopy);
        }
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.CutRepeatFrames, row);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Play these frames again right after and shift what follows later.");
        using (ImRaii.Disabled(readOnly))
            Lu.Checkbox("Copy events and keys##repeat-copy", ref repeatCopy);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Also repeat events and bone layer keys in these frames.");
        ImGui.Spacing();
        using (ImRaii.Disabled(readOnly || cuts.Parts.Length < 2))
        {
            if (ImGui.Button("Remove part"))
                current.RemoveSelectedPart();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(cuts.Parts.Length < 2 ? "Cut the motion first: right-click the clip row and choose Cut here." : "Remove this part and shift what follows earlier.");
        ImGui.SameLine(0, Theme.Gap);
        var can = part.Blend || CutEdits.CanBlend(cuts, index);
        using (ImRaii.Disabled(readOnly || !can))
        {
            if (ImGui.Button(part.Blend ? TimelineWindowViews.PlayItsMotion : TimelineWindowViews.ReplaceWithBlend))
                current.ToggleSelectedBlend();
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.CutReplaceBlend);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.BlendTip(part.Blend, can));
    }

    /// <summary>A blend part's length and how it goes from pose to pose, each change one undo step, then what a natural one came out as.</summary>
    private void DrawBlendPart(TimelineEditor current, MotionPart part, int index, double start, double end, MotionClip? decoded, bool readOnly)
    {
        var held = readOnly || current.Gesture != TimelineGesture.None;
        var result = part.Natural && decoded != null ? decode.Transition(current, decoded, index) : null;
        using (var facts = ImRaii.Table("##blend-part", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                TimelineUi.Fact(TimelineWindowViews.BlendFrames);
                DrawBlendLength(current, index, start, end, readOnly);
                using (ImRaii.Disabled(held))
                {
                    TimelineUi.Fact(TimelineWindowViews.Transition);
                    if (Choose("##transition", Naturals, part.Natural, TimelineWindowViews.TransitionName, TimelineWindowViews.TransitionTip, held, out var natural))
                        current.SetTransition(index, natural, part.First);
                    // A step chosen earlier can go back to Auto even where nothing steps.
                    if (result is { Route: TransitionRoute.Steps, Steps.Choice: true } || part.Natural && part.First != FirstStep.Auto)
                    {
                        TimelineUi.Fact(TimelineWindowViews.FirstStep);
                        if (Choose("##first-step", Enum.GetValues<FirstStep>(), part.First, TimelineWindowViews.FirstStepName, null, held, out var first))
                            current.SetTransition(index, true, first);
                    }
                }
            }
        }
        if (part.Natural && decoded == null)
            decode.DrawNote();
        else if (result is { Route: TransitionRoute.NeedsGuides } && decode.ReadingGuides)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, TimelineWindowViews.TransitionLoading);
        }
        else if (result != null)
        {
            var (text, tooShort) = TimelineWindowViews.TransitionLine(result);
            if (!tooShort)
                Lu.HintWrapped(text);
            else
            {
                using (ImRaii.TextWrapPos(0f))
                    ImGui.TextColored(Theme.Warning, text);
                using (ImRaii.Disabled(held))
                    if (ImGui.Button(TimelineWindowViews.UseFrames(result.Shortest) + "##use-frames"))
                        current.SetBlendLength(index, result.Shortest, atLeast: true);
            }
        }
        ImGui.Spacing();
    }

    private static readonly bool[] Naturals = [true, false];

    /// <summary>A dropdown of a few choices, which the wheel goes through too; true when another was picked.</summary>
    private static bool Choose<T>(string id, T[] choices, T now, Func<T, string> name, string? tip, bool readOnly, out T picked) where T : struct
    {
        picked = now;
        var changed = false;
        ImGui.SetNextItemWidth(Theme.Scaled(120));
        using (var combo = ImRaii.Combo(id, name(now)))
        {
            if (combo.Success)
            {
                foreach (var choice in choices)
                    if (ImGui.Selectable(name(choice), choice.Equals(now)) && !choice.Equals(now))
                        (picked, changed) = (choice, true);
                return changed;
            }
        }
        if (tip != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tip);
        return !readOnly && LinkUi.ComboWheel.Scroll(choices, now, out picked);
    }

    /// <summary>A blend part's length in frames; a change moves what follows, and each is one undo step.</summary>
    private static void DrawBlendLength(TimelineEditor current, int index, double start, double end, bool readOnly)
    {
        var frames = TimelineSnap.Round(end - start);
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        using (ImRaii.Disabled(readOnly || current.Gesture != TimelineGesture.None))
        {
            var changed = ImGui.InputInt("##blend-frames", ref frames, 1, 6);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(TimelineWindowViews.BlendFramesTip);
            if (ImGui.IsItemActivated())
                current.BeginFieldEdit();
            if (changed)
                current.SetBlendLength(index, Math.Max(1, frames));
            if (ImGui.IsItemDeactivated())
                current.EndFieldEdit();
        }
    }

    /// <summary>
    /// How many output frames a part that plays its own motion plays over, which slows or speeds it (live during the edit,
    /// one undo step), its speed, and a button back to normal speed.
    /// </summary>
    private static void DrawPlaysOver(TimelineEditor current, MotionPart part, int index, double start, double end, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, TimelineWindowViews.PlaysOver);
        ImGui.SameLine(0, Theme.Gap);
        var frames = TimelineSnap.Round(end - start);
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        using (ImRaii.Disabled(readOnly || current.Gesture != TimelineGesture.None))
        {
            var changed = ImGui.InputInt("##plays-over", ref frames, 1, 6);
            Tours.TourTargets.Mark(Tours.TourTargetIds.CutPlaysOver);
            if (ImGui.IsItemActivated())
                current.BeginFieldEdit();
            if (changed)
                current.SetPartLength(index, Math.Max(1, frames));
            if (ImGui.IsItemDeactivated())
                current.EndFieldEdit();
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, "frames");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(part.Stretch == 1 ? Theme.Muted : Theme.Label, TimelineWindowViews.SpeedPercent(part.Stretch));
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly || current.Gesture != TimelineGesture.None || part.Stretch == 1))
        {
            if (ImGui.Button(TimelineWindowViews.NormalSpeed))
                current.ResetPartSpeed(index);
            Tours.TourTargets.Mark(Tours.TourTargetIds.CutNormalSpeed);
        }
        ImGui.Spacing();
    }

    private void DrawJoinPanel(TimelineEditor current, MotionCuts cuts, int index, MotionClip? decoded)
    {
        var doc = current.Document;
        Title(FontAwesomeIcon.Link, $"Join {index + 1}");
        Lu.HintWrapped("Smooths the transition where two parts meet so the motion doesn't jump.");
        ImGui.Spacing();
        var join = cuts.Joins[index];
        if (cuts.BesideBlend(index))
        {
            Lu.HintWrapped(TimelineWindowViews.JoinBesideBlend);
            return;
        }
        DrawBlend(current, join, MotionCutter.Window(cuts, index, doc.Length), value => current.SetJoin(index, value), session.ReadOnly);
        if (decoded != null)
            Lu.HintWrapped(TimelineWindowViews.GapText(LoopSeam.Gap(decoded, cuts.Parts[index].To, cuts.Parts[index + 1].From)));
        else
            decode.DrawNote();
    }

    private void DrawSeamPanel(TimelineEditor current, MotionCuts cuts, MotionClip? decoded)
    {
        var readOnly = session.ReadOnly;
        Title(FontAwesomeIcon.SyncAlt, "Loop seam");
        Lu.HintWrapped("Where the end of the loop connects back to the start.");
        ImGui.Spacing();
        if (decoded == null)
        {
            decode.DrawNote();
            return;
        }
        var (raw, cut, edited) = clipBand.SeamOf(current, decoded, out var measured);
        ImGui.TextColored(edited.State == SeamState.Clean ? Theme.Success : Theme.Warning, TimelineWindowViews.SeamBadge(edited.State));
        Lu.HintWrapped(TimelineWindowViews.GapText(edited.Gap));
        if (cut.State == SeamState.Clean && edited.State != SeamState.Clean)
            Lu.HintWrapped(TimelineWindowViews.LayersJumpText);
        // The hold is the source's, in its frames; what still jumps is the cut output's. Ending on a repeat, the seam is the output's, with no source hold.
        if (cut.State != SeamState.Clean && !cuts.Repeats(cuts.Parts.Length - 1) && raw.StallFrom is { } stall && stall < cuts.Parts[^1].To)
            Lu.HintWrapped(TimelineWindowViews.StallText(cuts.Parts[^1].To - stall));
        else if (cut.State == SeamState.Stalls)
            Lu.HintWrapped(TimelineWindowViews.JumpText(cut.Gap.SpeedIn, cut.Gap.SpeedOut));
        if (cuts.Seam is { } seam)
        {
            ImGui.Spacing();
            DrawBlend(current, seam, MotionCutter.Window(cuts, -1, current.Document.Length), value => current.SetSeam(value), readOnly);
            if (seam.Placement != JoinPlacement.Before)
                Lu.HintWrapped(TimelineWindowViews.SeamPlacementNote);
        }
        // Close loop fixes a seam now. A blend or an ease an older edit gave the seam still plays and can be changed or removed.
        if (cuts.Ease > 0)
        {
            ImGui.Spacing();
            DrawEase(current, cuts, readOnly);
        }
        if (cuts.Seam != null)
        {
            ImGui.Spacing();
            using (ImRaii.Disabled(readOnly))
            {
                if (ImGui.Button("Remove blend"))
                    current.SetSeam(null);
            }
        }
    }

    /// <summary>A blend's length and place, each change one undo step, and the frames it really uses when the parts are too short.</summary>
    private static void DrawBlend(TimelineEditor current, MotionJoin blend, (double Before, double After) used, Func<MotionJoin, bool> set, bool readOnly)
    {
        readOnly |= current.Gesture != TimelineGesture.None;
        using (var facts = ImRaii.Table("##cut-blend", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                TimelineUi.Fact("Blend");
                var frames = blend.Frames;
                ImGui.SetNextItemWidth(Theme.Scaled(90));
                using (ImRaii.Disabled(readOnly))
                {
                    var changed = ImGui.InputInt("##blend", ref frames, 1, 6);
                    Tours.TourTargets.Mark(Tours.TourTargetIds.CutBlend);
                    if (ImGui.IsItemActivated())
                        current.BeginFieldEdit();
                    if (changed)
                        set(blend with { Frames = Math.Clamp(frames, 0, MotionJoin.MaxFrames) });
                    if (ImGui.IsItemDeactivated())
                        current.EndFieldEdit();
                }
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Muted, "frames");
                TimelineUi.Fact("Placement");
                Tours.TourTargets.MarkNext(Tours.TourTargetIds.CutPlacement, Theme.Scaled(120));
                ImGui.SetNextItemWidth(Theme.Scaled(120));
                using var combo = ImRaii.Combo("##place", TimelineWindowViews.PlacementName(blend.Placement));
                if (combo.Success)
                {
                    foreach (var place in Enum.GetValues<JoinPlacement>())
                        if (ImGui.Selectable(TimelineWindowViews.PlacementName(place), place == blend.Placement) && place != blend.Placement && !readOnly)
                            set(blend with { Placement = place });
                }
                else if (!readOnly && LinkUi.ComboWheel.Scroll(Enum.GetValues<JoinPlacement>(), blend.Placement, out var picked))
                    set(blend with { Placement = picked });
            }
        }
        var total = used.Before + used.After;
        if (blend.Frames > 0 && total < blend.Frames - .5)
            Lu.HintWrapped(TimelineWindowViews.ShortenedText(total));
    }

    /// <summary>The loop seam's ease: over how many frames (0 for none) and on which side, each change one undo step.</summary>
    private static void DrawEase(TimelineEditor current, MotionCuts cuts, bool readOnly)
    {
        readOnly |= current.Gesture != TimelineGesture.None;
        using var facts = ImRaii.Table("##seam-ease", 2, ImGuiTableFlags.SizingFixedFit);
        if (!facts.Success)
            return;
        ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
        TimelineUi.Fact(TimelineWindowViews.EaseLegend);
        var frames = cuts.Ease;
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        using (ImRaii.Disabled(readOnly))
        {
            var changed = ImGui.InputInt("##ease", ref frames, 1, 6);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(TimelineWindowViews.EaseTip);
            if (ImGui.IsItemActivated())
                current.BeginFieldEdit();
            if (changed)
                current.SetEase(frames);
            if (ImGui.IsItemDeactivated())
                current.EndFieldEdit();
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, "frames");
        if (cuts.Ease <= 0)
            return;
        TimelineUi.Fact("Side");
        var sides = TimelineWindowViews.EaseSides;
        ImGui.SetNextItemWidth(Theme.Scaled(120));
        using var combo = ImRaii.Combo("##ease-side", sides[cuts.EaseEnd ? 1 : 0]);
        if (combo.Success)
        {
            for (var i = 0; i < sides.Length; i++)
                if (ImGui.Selectable(sides[i], (i == 1) == cuts.EaseEnd) && (i == 1) != cuts.EaseEnd && !readOnly)
                    current.SetEase(cuts.Ease, atEnd: i == 1);
        }
        else
        {
            var side = cuts.EaseEnd ? 1 : 0;
            if (!readOnly && LinkUi.ComboWheel.Scroll(ref side, sides.Length))
                current.SetEase(cuts.Ease, atEnd: side == 1);
        }
    }

    private static void Title(FontAwesomeIcon icon, string text)
    {
        Lu.Icon(icon, TimelineWindowViews.LaneColour(TimelineLane.Motion));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, text);
    }
}
