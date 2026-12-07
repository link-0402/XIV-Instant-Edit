using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The dock at the Timeline window's left: the button that folds it, the tabs (<see cref="Tabs"/>), the
/// actors, and the chosen tab's page. Folded it is a strip with the button and the actors alone. Its tab, width and fold
/// are the window's (<see cref="WindowLayout"/>), so every actor's workspace shows the same dock. It also keeps how an
/// animation job ended that neither the save row nor a preview build started (an undo from the History tab, a wind-up, a send to Blender),
/// for the status line.
/// </summary>
/// <param name="recorder">The live pose recorder's page; null until the main window attaches it.</param>
/// <param name="ownedElsewhere">Whether the service's job of that number is a save row's or a preview build's, any workspace's, which report on their own.</param>
internal sealed class TimelineDock(TimelineSession session, WindowLayout layout, ITimelineHost host, TimelineLoader loader,
    BlenderMotionPanel blenderMotion, Func<Action?> recorder, Func<long, bool> ownedElsewhere)
{
    /// <summary> The tabs in their order. </summary>
    public static readonly ImmutableArray<DockTab> Tabs = [DockTab.Animations, DockTab.Blender];

    private Action? drawPlaying;
    private Func<int>? playing;
    // The playing box's height last frame, to fit its rows; 0 before it was drawn.
    private float playingHeight;
    // The animation jobs this dock reports (a send to Blender, an undo, a wind-up) and how the last one ended, for the status line.
    private readonly Services.Animations.JobReports jobs = new();

    /// <summary> The main window's Now playing list and how many animations play now, for the Animations tab. </summary>
    public void AttachPlayingNow(Action draw, Func<int> count)
    {
        drawPlaying = draw;
        playing = count;
    }

    /// <summary> Every frame: keeps how each animation service job ended, unless a save row or a preview build started it. </summary>
    public void Poll()
    {
        if (session.Animations is { } service)
            jobs.Poll(service.Job, service.Ended, ownedElsewhere);
    }

    /// <summary>
    /// The status line's note on the animation job: running with Cancel when it can stop, else how the last one this dock reports ended
    /// (also while a job another owner reports runs, until a later job ends).
    /// </summary>
    public IEnumerable<StatusNote> JobNotes()
    {
        if (session.Animations is not { } service)
            return [];
        if (jobs.ShowsRunning(service.Busy))
            return service.CanCancel ? [new StatusNote("animation-job", StatusKind.Working, service.Status, "Cancel", service.Cancel)]
                : [new StatusNote("animation-job", StatusKind.Working, service.Status)];
        return jobs.Result is { } result ? [new StatusNote("animation-job", result.Failed ? StatusKind.Error : StatusKind.Notice, result.Text)] : [];
    }

    /// <summary>
    /// The dock: open, the tabs, the actors and the tab's page; folded, the arrow and the actors. A partner still spawning
    /// (<paramref name="waiting"/>) greys the page out until its actor is there.
    /// </summary>
    public void Draw(string? waiting)
    {
        if (layout.DockFolded)
        {
            if (FoldButton("##dock-unfold", FontAwesomeIcon.AngleDoubleRight, null, "Show the dock"))
                layout.DockFolded = false;
            ImGui.Spacing();
            host.DrawActors(true);
            return;
        }
        if (FoldButton("##dock-fold", FontAwesomeIcon.AngleDoubleLeft, "Hide the dock", null))
            layout.DockFolded = true;
        ImGui.Spacing();
        DrawTabs();
        ImGui.Spacing();
        host.DrawActors(false);
        ImGui.Spacing();
        if (waiting != null)
            Lu.HintWrapped(waiting);
        using var page = ImRaii.Child("##dock-page", new Vector2(0, Math.Max(1, ImGui.GetContentRegionAvail().Y)), false);
        using (ImRaii.Disabled(waiting != null))
        {
            if (page.Success)
                DrawPage(layout.Tab);
        }
    }

    /// <summary>
    /// The full-width button that folds or unfolds the dock, filled like an active tab: its arrow, with <paramref name="label"/>
    /// beside it, or centred alone with <paramref name="tooltip"/> in the folded strip.
    /// </summary>
    private static bool FoldButton(string id, FontAwesomeIcon icon, string? label, string? tooltip)
    {
        var at = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), ImGui.GetFrameHeight());
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.Button, Theme.Selection).Push(ImGuiCol.ButtonHovered, Theme.WithAlpha(Theme.Selection, .85f))
                   .Push(ImGuiCol.ButtonActive, Theme.WithAlpha(Theme.Selection, .7f)))
            clicked = ImGui.Button(id, size);
        if (tooltip != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        string glyph;
        float glyphWidth;
        using (LinkUi.Fonts.Icons())
        {
            glyph = icon.ToIconString();
            glyphWidth = ImGui.CalcTextSize(glyph).X;
        }
        var gap = label != null ? Theme.Gap : 0;
        var width = glyphWidth + gap + (label != null ? ImGui.CalcTextSize(label).X : 0);
        var left = at.X + Math.Max(0, (size.X - width) / 2);
        var top = at.Y + ImGui.GetStyle().FramePadding.Y;
        var draw = ImGui.GetWindowDrawList();
        var colour = ImGui.GetColorU32(Theme.Text);
        using (LinkUi.Fonts.Icons())
            draw.AddText(new Vector2(left, top), colour, glyph);
        if (label != null)
            draw.AddText(new Vector2(left + glyphWidth + gap, top), colour, label);
        return clicked;
    }

    /// <summary> The tabs, one row each with its count, across the dock's width. </summary>
    private void DrawTabs()
    {
        var style = ImGui.GetStyle();
        var height = Tabs.Length * ImGui.GetFrameHeight() + (Tabs.Length - 1) * style.ItemSpacing.Y + style.WindowPadding.Y * 2;
        using var tabs = ImRaii.Child("##dock-tabs", new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), height), true, ImGuiWindowFlags.NoScrollbar);
        if (tabs.Success)
            foreach (var tab in Tabs)
                DrawTab(tab);
    }

    /// <summary> One tab: its icon and name, and on the right how many play now. </summary>
    private void DrawTab(DockTab tab)
    {
        var left = ImGui.GetCursorPosX();
        if (ImGui.Selectable($"##dock-tab-{tab}", layout.Tab == tab, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight())))
            layout.Tab = tab;
        ImGui.SameLine(left + Theme.Scaled(4));
        Lu.Icon(Icon(tab), Theme.Muted);
        ImGui.SameLine(left + Theme.Scaled(26));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Name(tab));
        var (count, colour) = tab switch
        {
            DockTab.Animations => (playing?.Invoke() ?? 0, Theme.Muted),
            _ => (0, Theme.Muted),
        };
        if (count <= 0)
            return;
        var text = count.ToString();
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - ImGui.CalcTextSize(text).X - Theme.Scaled(4)));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(colour, text);
    }

    /// <summary> The tab's page. </summary>
    private void DrawPage(DockTab tab)
    {
        switch (tab)
        {
            case DockTab.Animations:
                DrawPlaying();
                ImGui.Spacing();
                loader.Draw(ImGui.GetContentRegionAvail().Y);
                break;
            case DockTab.Blender:
                Lu.SectionHeader("Motion");
                blenderMotion.DrawButtons(session.Editor);
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                Lu.SectionHeader("Record");
                if (recorder() is { } record)
                    record();
                else
                    Lu.HintWrapped("Recording isn't available.");
                break;
        }
    }

    /// <summary>
    /// What plays now, in a tinted box so it stands out above the animation list; as tall as its rows were last frame.
    /// </summary>
    private void DrawPlaying()
    {
        if (drawPlaying == null)
            return;
        var style = ImGui.GetStyle();
        var height = playingHeight > 0 ? playingHeight : ImGui.GetFrameHeight() + style.WindowPadding.Y * 2;
        using var colours = ImRaii.PushColor(ImGuiCol.ChildBg, Theme.WithAlpha(Theme.AnimationKind, .08f))
            .Push(ImGuiCol.Border, Theme.WithAlpha(Theme.AnimationKind, .55f));
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, Theme.Scaled(4));
        using var box = ImRaii.Child("##dock-playing", new Vector2(0, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!box.Success)
            return;
        drawPlaying();
        playingHeight = ImGui.GetCursorPosY() - style.ItemSpacing.Y + style.WindowPadding.Y;
    }

    /// <summary> The tab's name. </summary>
    private static string Name(DockTab tab) => tab switch
    {
        DockTab.Animations => "Animations",
        _ => "Blender",
    };

    /// <summary> The tab's icon, used nowhere else in the Timeline and Bones windows. </summary>
    private static FontAwesomeIcon Icon(DockTab tab) => tab switch
    {
        DockTab.Animations => FontAwesomeIcon.PlayCircle,
        _ => FontAwesomeIcon.ExchangeAlt,
    };
}
