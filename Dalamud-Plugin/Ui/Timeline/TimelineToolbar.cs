using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The action bar above the lanes, on one row: undo, redo, the play bar and on the right Scale events, Curves, the free camera,
/// Slappy and the Bones window. Also the status line's notes. Live, Preview and the time are in the header; layers are added from the lanes.
/// </summary>
/// <param name="slappy">Slappy &amp; Grabby's pairs for the Slappy popup; null until the plugin attaches them.</param>
internal sealed class TimelineToolbar(TimelineSession session, TimelinePickers pickers, TimelineLoader loader, LivePosePanel livePose,
    TimelineTexts texts, SaveFooter saveFooter, Window bonesWindow, BlenderMotionPanel blenderMotion, MirrorControl mirror, PlayBar playBar, FreeCamera freeCamera,
    CurveView curves, Func<SlappyPairs?> slappy)
{
    /// <summary>The reason an item waits while the timeline reads, saves or builds.</summary>
    public const string Busy = "Wait for the timeline to finish.";

    // The right end's width last frame and which switches were in it, to right-align it; 0 before it was drawn.
    private float rightWidth;
    private bool rightBones, rightScale, rightSlappy;
    // The right end is on a line of its own, the bar leaving no room for it.
    private bool rightBelow;

    private const string SlappyLabel = "Slappy";
    private const string SlappyPopupId = "##timeline-slappy-popup";
    // The Slappy button's corners this frame, which the popup opens under.
    private Vector2 slappyMin, slappyMax;
    // The popup was open last frame, and the press on the button now closed it: that click doesn't open it again.
    private bool slappyWasOpen, slappyPressClosed;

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
    /// (an expression's own timeline has no bones to pose; its face does), Free camera, and Slappy while Slappy &amp; Grabby is
    /// loaded. On the bar's right, or on a line of its own when the bar is full.
    /// </summary>
    private void DrawRight(TimelineEditor current)
    {
        var bones = current.Document.Layered;
        var scale = !current.KeepsLength && current.Document.Face == null;
        var pairs = slappy();
        var slappyButton = pairs?.Button() ?? default;
        var showSlappy = slappyButton.Shown;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = rightWidth > 0 && rightBones == bones && rightScale == scale && rightSlappy == showSlappy ? rightWidth
            : ButtonWidth("Free camera") + (bones ? 2 * spacing + ButtonWidth("Curves") + ButtonWidth("Bones") : 0) +
              (scale ? spacing + ButtonWidth(ScaleEventsLabel) : 0) + (showSlappy ? spacing + ButtonWidth(SlappyLabel) : 0);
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
        if (showSlappy)
        {
            ImGui.SameLine();
            DrawSlappyButton(slappyButton);
        }
        if (bones)
        {
            ImGui.SameLine();
            DrawBonesButton(current);
        }
        rightWidth = ImGui.GetItemRectMax().X - start;
        rightBones = bones;
        rightScale = scale;
        rightSlappy = showSlappy;
        if (showSlappy && pairs != null)
            DrawSlappyPopup(pairs);
        else
            slappyWasOpen = false;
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

    /// <summary> Slappy, a toggle filled while its popup is open; greyed while Slappy &amp; Grabby has no pair calls. </summary>
    private void DrawSlappyButton(SlappyButton button)
    {
        bool clicked;
        var on = ImGui.IsPopupOpen(SlappyPopupId);
        using (ImRaii.PushId("##timeline-slappy"))
            clicked = Lu.ToggleButton(SlappyLabel, ref on, enabled: button.Enabled);
        if (ImGui.IsItemActivated())
            slappyPressClosed = slappyWasOpen;
        TimelineUi.Tip(button.Tooltip);
        slappyMin = ImGui.GetItemRectMin();
        slappyMax = ImGui.GetItemRectMax();
        if (clicked && button.Enabled && !slappyPressClosed)
            ImGui.OpenPopup(SlappyPopupId);
    }

    /// <summary>
    /// The Slappy popup under its button: the GPose note outside GPose, the off note while Slappy's switch is off; else DPS's state, Giver, Receiver and Spot with Add and
    /// Clear all, then Slappy's pairs, read each frame, each with its remove button.
    /// </summary>
    private void DrawSlappyPopup(SlappyPairs pairs)
    {
        ImGui.SetNextWindowPos(new Vector2(slappyMax.X, slappyMax.Y), ImGuiCond.Appearing, new Vector2(1, 0));
        using var popup = ImRaii.Popup(SlappyPopupId);
        slappyWasOpen = popup.Success;
        if (!popup.Success)
            return;
        var view = pairs.Popup();
        if (view.Stage is SlappyStage.Hidden or SlappyStage.Greyed)
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.TextColored(Theme.Label, SlappyLabel);
        if (view.Stage == SlappyStage.OutsideGPose)
        {
            ImGui.TextColored(Theme.Muted, "Slappy pairs work in GPose.");
            return;
        }
        if (view.Stage == SlappyStage.Off)
        {
            ImGui.TextColored(Theme.Muted, "Slappy is off.");
            return;
        }
        if (view.DpsOff)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Warning, "DPS is off in Slappy.");
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.Button("Turn it on##slappy-turn-on"))
                pairs.TurnOn();
        }
        using (var facts = ImRaii.Table("##slappy-form", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthFixed);
                TimelineUi.Fact("Giver");
                SlappyActorCombo("##slappy-giver", view.Actors, view.Giver, pairs.PickGiver);
                TimelineUi.Fact("Receiver");
                SlappyActorCombo("##slappy-receiver", view.Actors, view.Receiver, pairs.PickReceiver);
                TimelineUi.Fact("Spot");
                SlappySpotCombo(view.Spot, pairs.PickSpot);
            }
        }
        if (view.LeftOut)
            ImGui.TextColored(Theme.Muted, "Only adult bodies can be paired.");
        using (ImRaii.Disabled(view.AddBlocked != null))
        {
            if (ImGui.Button("Add##slappy-add"))
                pairs.Add(view);
        }
        if (view.AddBlocked is { } blocked)
            TimelineUi.Tip(blocked);
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(view.Rows.Count == 0))
        {
            if (ImGui.Button("Clear all##slappy-clear"))
                pairs.Clear();
        }
        if (view.Refused is { } refused)
            ImGui.TextColored(Theme.Warning, refused);
        ImGui.Separator();
        if (view.Rows.Count == 0)
            ImGui.TextColored(Theme.Muted, SlappyPairs.PickBoth);
        for (var i = 0; i < view.Rows.Count; i++)
        {
            var row = view.Rows[i];
            using var id = ImRaii.PushId(i);
            if (Lu.GhostIconButton("##slappy-remove", FontAwesomeIcon.Times, "Remove"))
                pairs.Remove(row.Pair);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(row.Giver);
            ImGui.SameLine();
            Lu.Icon(FontAwesomeIcon.ArrowRight, Theme.Muted);
            ImGui.SameLine();
            ImGui.TextUnformatted(row.Target);
        }
    }

    /// <summary> Giver or Receiver: the offered actors, "None" until one is picked. </summary>
    private static void SlappyActorCombo(string id, IReadOnlyList<SlappyActor> actors, SlappyActor? picked, Action<int> pick)
    {
        ImGui.SetNextItemWidth(Theme.Scaled(160));
        using var combo = ImRaii.Combo(id, picked?.Name ?? "None");
        if (combo.Success)
        {
            foreach (var actor in actors)
                if (ImGui.Selectable($"{actor.Name}##{actor.Index}", actor.Index == picked?.Index))
                    pick(actor.Index);
            return;
        }
        var at = -1;
        for (var i = 0; i < actors.Count && at < 0; i++)
            if (actors[i].Index == picked?.Index)
                at = i;
        if (LinkUi.ComboWheel.Scroll(ref at, actors.Count))
            pick(actors[at].Index);
    }

    private static void SlappySpotCombo(int spot, Action<int> pick)
    {
        ImGui.SetNextItemWidth(Theme.Scaled(160));
        using var combo = ImRaii.Combo("##slappy-spot", SlappyPairs.SpotName(spot));
        if (combo.Success)
        {
            for (var i = 0; i < SlappyPairs.Spots.Length; i++)
                if (ImGui.Selectable(SlappyPairs.Spots[i], i == spot))
                    pick(i);
            return;
        }
        if (LinkUi.ComboWheel.Scroll(ref spot, SlappyPairs.Spots.Length))
            pick(spot);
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
