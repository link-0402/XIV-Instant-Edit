using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The action bar above the lanes, on one row: undo, redo, the play bar and on the right Scale events, Curves, the free camera
/// and the Bones window. Also the status line's notes. Live, Preview and the time are in the header; layers are added from the lanes.
/// </summary>
internal sealed class TimelineToolbar(TimelineSession session, TimelinePickers pickers, TimelineLoader loader, LivePosePanel livePose,
    TimelineTexts texts, SaveFooter saveFooter, Window bonesWindow, BlenderMotionPanel blenderMotion, MirrorControl mirror, PlayBar playBar, FreeCamera freeCamera,
    CurveView curves)
{
    /// <summary>The reason an item waits while the timeline reads, saves or builds.</summary>
    public const string Busy = "Wait for the timeline to finish.";

    // The right end's width last frame and which switches were in it, to right-align it; 0 before it was drawn.
    private float rightWidth;
    private bool rightBones, rightScale;
    // The right end is on a line of its own, the bar leaving no room for it.
    private bool rightBelow;

    /// <summary> The free camera's tooltip: its keys and its speed now, in metres a second. </summary>
    internal static string FreeCameraTip(float speed) =>
        $"Fly the camera with WASD, E and Q.\nDrag to look, scroll to change speed ({speed:0.#} m/s), and hold Shift to move faster.";

    /// <summary>
    /// Draws the bar for <paramref name="current"/>, the editor on screen: a prop's view's undoes and redoes on the clip's
    /// history and has no Scale events. Curves, Free camera and Bones keep to
    /// the right and move to a line of their own when the bar leaves no room for them.
    /// </summary>
    public void Draw(TimelineEditor current)
    {
        var start = ImGui.GetCursorScreenPos();
        TimelineUi.DrawUndoRedo("##timeline", current, session.ReadOnly);
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.ToolbarHistory, start);
        ImGui.SameLine(0, Theme.Scaled(12));
        playBar.Draw("##timeline-play", current);
        DrawRight(current);
    }

    /// <summary>
    /// The status line's notes of a prop's view <paramref name="view"/>: an edit of the prop's layers its editor refused or noted.
    /// The clip's own notes come from <see cref="Notes"/>, with the clip's editor.
    /// </summary>
    public static IEnumerable<StatusNote> ViewNotes(TimelineEditor view)
    {
        if (view.LastError is { } error)
            yield return new StatusNote("prop-edit-error", StatusKind.Error, error);
        if (view.LastNotice is { } notice)
            yield return new StatusNote("prop-edit-notice", StatusKind.Notice, notice);
    }

    /// <summary>
    /// The bar's right end: Scale events when the clip's length can change, Curves and Bones when the document takes bone layers
    /// (an expression's own timeline has no bones to pose; its face does), and Free camera. On the bar's right, or on a line of
    /// its own when the bar is full.
    /// </summary>
    private void DrawRight(TimelineEditor current)
    {
        var bones = current.Document.Layered;
        var scale = !current.KeepsLength && current.Document.Face == null;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = rightWidth > 0 && rightBones == bones && rightScale == scale ? rightWidth
            : ButtonWidth("Free camera") + (bones ? 2 * spacing + ButtonWidth("Curves") + ButtonWidth("Bones") : 0) +
              (scale ? spacing + ButtonWidth(ScaleEventsLabel) : 0);
        var after = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + Theme.Scaled(12);
        var right = ImGui.GetContentRegionMax().X - width;
        // Some room to spare before it comes back up, so the bar doesn't jump back and forth at one width.
        rightBelow = rightBelow ? right < after + Theme.Scaled(24) : right < after;
        if (!rightBelow)
            ImGui.SameLine(right);
        else
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right));
        var start = ImGui.GetCursorScreenPos().X;
        if (scale)
        {
            DrawScaleEvents(current);
            ImGui.SameLine();
        }
        if (bones)
        {
            DrawCurves();
            ImGui.SameLine();
        }
        DrawFreeCamera();
        if (bones)
        {
            ImGui.SameLine();
            DrawBonesButton(current);
        }
        rightWidth = ImGui.GetItemRectMax().X - start;
        rightBones = bones;
        rightScale = scale;
    }

    private static float ButtonWidth(string label) => ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;

    private const string ScaleEventsLabel = "Scale events";

    /// <summary> Scale events with length, a toggle filled while a new length moves and stretches the events. </summary>
    private static void DrawScaleEvents(TimelineEditor current)
    {
        bool clicked;
        var on = current.ScaleEvents;
        using (ImRaii.PushId("##timeline-scale-events"))
            clicked = Lu.ToggleButton(ScaleEventsLabel, ref on);
        TimelineUi.Tip(TimelineUi.ScaleEventsTip(current.ScaleEvents));
        if (clicked)
            current.ScaleEvents = !current.ScaleEvents;
    }

    /// <summary> Curves, a toggle filled while the curve strip shows under the lanes. </summary>
    private void DrawCurves()
    {
        bool clicked;
        var on = curves.Shown;
        using (ImRaii.PushId("##timeline-curves"))
            clicked = Lu.ToggleButton("Curves", ref on);
        Tours.TourTargets.Mark(Tours.TourTargetIds.ToolbarCurves);
        TimelineUi.Tip(curves.Shown ? "Hide the curves." : "Show the selected bone's rotation and position curves below the lanes.");
        if (clicked)
            curves.Shown = !curves.Shown;
    }

    /// <summary> Free camera, a toggle filled while it flies, also from /ie cam. </summary>
    private void DrawFreeCamera()
    {
        var blocked = freeCamera.On ? null : freeCamera.Blocked;
        bool clicked;
        var on = freeCamera.On;
        using (ImRaii.PushId("##timeline-free-camera"))
            clicked = Lu.ToggleButton("Free camera", ref on, enabled: blocked == null);
        TimelineUi.Tip(blocked ?? FreeCameraTip(freeCamera.Speed));
        if (clicked && blocked == null)
        {
            freeCamera.Toggle();
            // The keys fly it at once: the game gets the keyboard, not this window and its shortcuts.
            if (freeCamera.On)
                ImGuiP.FocusWindow(default(ImGuiWindowPtr));
        }
    }

    /// <summary> Bones, a toggle filled while the Bones window is open. </summary>
    private void DrawBonesButton(TimelineEditor current)
    {
        bool clicked;
        var on = bonesWindow.IsOpen;
        using (ImRaii.PushId("##timeline-bones"))
            clicked = Lu.ToggleButton("Bones", ref on);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(TimelineUi.BonesWindowTip(bonesWindow.IsOpen, current.Document.Face != null));
        if (clicked)
            TimelineUi.Toggle(bonesWindow);
    }

    /// <summary>
    /// The status line's notes from the editor and the panels: an edit the editor refused or noted, a header length the
    /// motion disagrees with, an import, the loader, effects that stop, Blender, saved
    /// layers and the .livepose note. Each kind keeps the order the status line shows it in.
    /// </summary>
    public IEnumerable<StatusNote> Notes(TimelineEditor current)
    {
        var notes = new List<StatusNote>();
        if (current.LastError is { } error)
            notes.Add(new StatusNote("edit-error", StatusKind.Error, error));
        if (current.LastNotice is { } notice)
            notes.Add(new StatusNote("edit-notice", StatusKind.Notice, notice));
        if (current.LastRemoval is { } removal && TimelineWindowViews.RemovalStatus(removal) is { } removed)
            notes.Add(new StatusNote("removal", StatusKind.Notice, removed));
        if (texts.HeaderNote != null)
            notes.Add(new StatusNote("header", StatusKind.Notice, texts.HeaderNote));
        notes.AddRange(pickers.Notes());
        notes.AddRange(loader.Notes());
        if (EffectProblems(current) is { } effects)
            notes.Add(effects);
        notes.AddRange(blenderMotion.Notes(current));
        notes.AddRange(mirror.Notes());
        notes.AddRange(saveFooter.Notes());
        notes.AddRange(livePose.Notes());
        return notes;
    }

    /// <summary> Effects that stop although the animation goes on, with the button that keeps them going; null when none do. </summary>
    private StatusNote? EffectProblems(TimelineEditor current)
    {
        if (texts.EffectWarning is not { } warning || texts.EffectProblems.IsEmpty)
            return null;
        return new StatusNote("effects", StatusKind.Warning, "⚠ " + warning, texts.EffectEvents == 1 ? "Keep it looping" : "Keep them looping", () =>
            {
                // The copies are packaged like imports; the edit's own undo puts the original effects back.
                foreach (var copy in texts.EffectCopies)
                    session.Imports[copy.GamePath] = copy;
                current.Commit(TimelineEffectCheck.Fix(current.Document, texts.EffectProblems));
            },
            string.Join("\n", texts.EffectProblems.Select(p => p.Text)),
            texts.EffectCopies.IsEmpty
                ? "Sets Loop/wait to -1 so effects loop until the animation ends. Save to keep the change."
                : "Sets Loop/wait to -1 and uses copies of the effects that don't stop early, with looping sounds. " +
                  "Save to keep the change.",
            !session.ReadOnly);
    }
}
