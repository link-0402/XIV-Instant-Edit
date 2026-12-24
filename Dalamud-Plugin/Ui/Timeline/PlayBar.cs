using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Timeline window's play controls: Play/Pause, From start, Stop, Loop section and Speed. Each acts on every actor with a clip open at once
/// (<paramref name="transport"/>); <paramref name="preview"/> is this workspace's, which says whether anything can play.
/// Live, Preview and the time are in the window's header.
/// </summary>
internal sealed class PlayBar(TimelinePreview preview, ITimelineTransport transport)
{
    /// <summary>
    /// Draws the controls on one line for <paramref name="current"/>, the editor on screen, whose selected layer or playhead Loop section
    /// starts from. <paramref name="id"/> starts every control's id.
    /// </summary>
    public void Draw(string id, TimelineEditor current)
    {
        var available = preview.PlaybackAvailable(out _);
        var shown = transport.AnyShown;
        var playing = transport.Playing;

        if (Lu.IconButton(id + "-play", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                !shown ? "Press Preview first." : playing ? "Pause" : "Play", shown && available))
            transport.PlayPause();
        Tours.TourTargets.Mark(Tours.TourTargetIds.ToolbarPlay);
        ImGui.SameLine(0, Theme.Scaled(2));
        if (Lu.IconButton(id + "-start", FontAwesomeIcon.StepBackward, shown ? "Back to the start" : "Press Preview first.",
                shown && available))
            transport.FromStart();
        ImGui.SameLine(0, Theme.Scaled(2));
        if (Lu.IconButton(id + "-stop", FontAwesomeIcon.Stop, "Stop", transport.AnyActive))
            transport.Stop();
        ImGui.SameLine(0, Theme.Scaled(2));
        if (Lu.IconButton(id + "-section", FontAwesomeIcon.Retweet, "Loop section"))
            current.ToggleLoop();
        if (current.Section.On)
            ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), TimelineUi.U32(Theme.Warning), Theme.Scaled(3),
                ImDrawFlags.None, Theme.Scaled(1.5f));

        ImGui.SameLine(0, Theme.Scaled(12));
        ImGui.SetNextItemWidth(Theme.Scaled(56));
        var speed = preview.SpeedPercent;
        if (ImGui.DragFloat(id + "-speed", ref speed, 1, 10, 200, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
            preview.SpeedPercent = speed;
        Tours.TourTargets.Mark(Tours.TourTargetIds.ToolbarSpeed);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Speed");
        if (TimelineWindowViews.SectionText(current.Section) is { } section)
        {
            ImGui.SameLine(0, Theme.Scaled(12));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(current.Section.On ? Theme.Warning : Theme.Muted, section);
        }
    }

    /// <summary> Whether the bar's Play/Pause button can be pressed now. </summary>
    public bool CanPlay => transport.AnyShown && preview.PlaybackAvailable(out _);

    /// <summary> Space: Play or Pause for every actor, while the bar's button can be pressed. </summary>
    public void PlayKey()
    {
        if (CanPlay)
            transport.PlayPause();
    }
}
