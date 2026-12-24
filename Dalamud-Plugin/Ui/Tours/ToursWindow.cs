using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace InstantEdit.Ui.Tours;

/// <summary> Every tour, one row each: what it needs, whether it's done, and Start. </summary>
internal sealed class ToursWindow : LinkUi.ToolWindow
{
    private readonly Configuration _config;
    private readonly Action _saveConfig;
    private readonly TourRunner _runner;
    private readonly IReadOnlyList<TourDefinition> _tours;
    private readonly TourSeams _seams;

    public ToursWindow(Configuration config, Action saveConfig, TourRunner runner, IReadOnlyList<TourDefinition> tours, TourSeams seams)
        : base("Tours##InstantEditTours")
    {
        _config = config;
        _saveConfig = saveConfig;
        _runner = runner;
        _tours = tours;
        _seams = seams;

        Size = new Vector2(560, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440, 200),
            MaximumSize = new Vector2(1000, 900),
        };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    public void Open()
    {
        IsOpen = true;
        BringToFront();
    }

    protected override void DrawContent()
    {
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2;
        using (var list = ImRaii.Child("##tours-list", new Vector2(0, -footer)))
        {
            if (list.Success)
                DrawTours();
        }
        ImGui.Separator();
        ImGui.Spacing();
        var hints = _config.TourHints;
        if (Lu.Checkbox("Show tour hints on new windows", ref hints))
        {
            _config.TourHints = hints;
            _saveConfig();
        }
    }

    private void DrawTours()
    {
        using var table = ImRaii.Table("##tours", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##title", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##needs", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##start", ImGuiTableColumnFlags.WidthFixed);
        string? group = null;
        foreach (var tour in _tours)
        {
            if (tour.Group != group)
            {
                group = tour.Group;
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                Lu.Muted(group);
            }
            using var id = ImRaii.PushId(tour.Key);
            var done = _config.CompletedTours.Contains(tour.Key);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Lu.Icon(done ? FontAwesomeIcon.CheckCircle : IconOf(tour.Icon), done ? Theme.Online : Theme.Accent);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(tour.Title);
            ImGui.SameLine(0, Theme.Gap);
            var paused = _runner.Paused?.Key == tour.Key;
            if (paused)
                ImGui.TextColored(Theme.Accent, "Tour paused");
            else
                Lu.Muted($"{tour.Minutes} min");

            ImGui.TableNextColumn();
            var first = true;
            foreach (var need in TourCatalog.NeedOrder)
            {
                if ((tour.Needs & need) == 0)
                    continue;
                if (!first)
                    ImGui.SameLine(0, Theme.Scaled(10));
                first = false;
                var met = TourCatalog.NeedMet(need, _seams);
                NeedDot(TourCatalog.NeedText(need, met), met);
            }
            if (first)
                ImGui.Dummy(new Vector2(0, ImGui.GetFrameHeight()));

            ImGui.TableNextColumn();
            if (paused ? Lu.PrimaryButton("Go on") : done ? ImGui.Button("Again") : Lu.PrimaryButton("Start"))
            {
                _runner.Resume(tour);
                // The tour opens the windows it needs; this one would sit under the dim.
                IsOpen = false;
            }
        }
    }

    /// <summary> A dot, green when the need is met, and its label. </summary>
    private static void NeedDot(string text, bool met)
    {
        var frame = ImGui.GetFrameHeight();
        var radius = Theme.Scaled(3.5f);
        var textSize = ImGui.CalcTextSize(text);
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(radius * 2 + Theme.Gap + textSize.X, frame));
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircleFilled(new Vector2(position.X + radius, position.Y + frame / 2), radius, ImGui.GetColorU32(met ? Theme.Online : Theme.Offline));
        drawList.AddText(new Vector2(position.X + radius * 2 + Theme.Gap, position.Y + (frame - textSize.Y) / 2),
            ImGui.GetColorU32(met ? Theme.Muted : Theme.Text), text);
    }

    private static FontAwesomeIcon IconOf(TourIcon icon) => icon switch
    {
        TourIcon.Eye => FontAwesomeIcon.Eye,
        TourIcon.Bolt => FontAwesomeIcon.Bolt,
        TourIcon.History => FontAwesomeIcon.History,
        TourIcon.Image => FontAwesomeIcon.Image,
        TourIcon.Cube => FontAwesomeIcon.Cube,
        TourIcon.Palette => FontAwesomeIcon.Palette,
        TourIcon.Running => FontAwesomeIcon.Running,
        TourIcon.Layers => FontAwesomeIcon.LayerGroup,
        TourIcon.Hammer => FontAwesomeIcon.Hammer,
        TourIcon.Cut => FontAwesomeIcon.Cut,
        TourIcon.Bone => FontAwesomeIcon.Bone,
        TourIcon.Music => FontAwesomeIcon.Music,
        TourIcon.Loop => FontAwesomeIcon.SyncAlt,
        TourIcon.People => FontAwesomeIcon.UserFriends,
        TourIcon.Wave => FontAwesomeIcon.Water,
        TourIcon.Sliders => FontAwesomeIcon.SlidersH,
        TourIcon.Ruler => FontAwesomeIcon.RulerCombined,
        TourIcon.Link => FontAwesomeIcon.Link,
        _ => FontAwesomeIcon.Route,
    };
}
