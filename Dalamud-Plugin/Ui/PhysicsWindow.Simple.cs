using System.Numerics;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// Simple mode: a body part, four sliders for how it looks and a ball on a stick that shows it (<see cref="PhysicsSimpleModel"/>). It edits
/// the same open file as Advanced, the outline and inspector, and shares its undo, preview and save.
/// </summary>
internal sealed partial class PhysicsWindow
{
    private readonly PhysicsSimpleModel simpleModel = new();
    // The mode wanted; a file without a part Simple can set shows in Advanced either way.
    private bool simple;
    // A tour opened the window: it stays in the tour's mode, true for Simple, until it's next opened, also when a file loads.
    private bool? tourSimple;

    private bool SimpleShown => simple && SimpleFits;

    /// <summary> The open file has a part Simple can set. </summary>
    private bool SimpleFits => simpleModel.Parts.Count > 0 && ReferenceEquals(simpleModel.Document, document);

    /// <summary> Hands the open file to Simple mode, which reads it again only when it changed. </summary>
    private void ShowSimple(PhysicsDocument current)
    {
        if (target?.Character.Skeleton is { } skeleton && RestPose() is { } rest)
            simpleModel.Show(current, skeleton, rest);
    }

    /// <summary> Goes to the mode used last, or to Advanced for a file Simple can't set, which then stays there when a part is added. </summary>
    private void UseLastMode(PhysicsDocument? current)
    {
        if (current != null)
            ShowSimple(current);
        simple = (tourSimple ?? config.PhysicsSimple) && (current == null || SimpleFits);
    }

    private void DrawModeSwitch()
    {
        var can = SimpleFits;
        var on = SimpleShown;
        var from = ImGui.GetCursorScreenPos();
        if (Lu.ToggleButton("Simple##physics-simple", ref on, can) && !SimpleShown)
            SetMode(true);
        Tip(can ? "Set how each part looks when it moves." : "Only for chest, pecs, butt, belly and thighs.");
        ImGui.SameLine(0, Theme.Scaled(4));
        on = !SimpleShown;
        if (Lu.ToggleButton("Advanced##physics-advanced", ref on) && SimpleShown)
            SetMode(false);
        Tip("Every setting of every area.");
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsMode, from);
    }

    private void SetMode(bool wanted)
    {
        simple = wanted;
        tourSimple = null;
        config.PhysicsSimple = wanted;
        saveConfig();
    }

    private void DrawSimple(PhysicsDocument current, float height)
    {
        using var child = ImRaii.Child("##physics-simple-pane", new Vector2(0, height), true);
        if (!child.Success)
            return;
        FollowFocus();
        if (Issues(current).Any(issue => issue.Level == PhysicsIssueLevel.Error))
            Lu.Banner("##physics-simple-issues", LinkUi.Severity.Warning, "This file has a problem to fix. Open Advanced.");
        DrawParts(current);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        var room = ImGui.GetContentRegionAvail();
        var balls = Math.Clamp(room.X * 0.36f, Theme.Scaled(200), Theme.Scaled(340));
        using (var sliders = ImRaii.Child("##physics-simple-sliders", new Vector2(room.X - balls - Theme.Gap * 2, 0)))
        {
            if (sliders.Success)
            {
                foreach (var look in simpleModel.Looks)
                    DrawLook(current, look);
                if (simpleModel.NeedsSpring)
                    DrawAddSpring(current);
            }
        }
        ImGui.SameLine(0, Theme.Gap * 2);
        using var side = ImRaii.Child("##physics-simple-balls", new Vector2(0, Math.Min(room.Y, Theme.Scaled(300))), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (side.Success)
            DrawBalls();
    }

    /// <summary> Keeps the part and the area picked in Advanced, which the overlay draws, together: a newly picked area takes its part along. </summary>
    private void FollowFocus()
    {
        if (simpleModel.Areas.Contains(focus.Area))
            return;
        if (simpleModel.PartIn(focus.Area) is { } part)
            simpleModel.Pick(part);
        else
            SetFocus(PhysicsFocus.ForArea(simpleModel.Areas[0]));
    }

    private void DrawParts(PhysicsDocument current)
    {
        var from = ImGui.GetCursorScreenPos();
        foreach (var part in simpleModel.Parts)
        {
            var on = simpleModel.Part == part;
            if (Lu.ToggleButton($"{part}##physics-part", ref on) && simpleModel.Part != part)
            {
                simpleModel.Pick(part);
                SetFocus(PhysicsFocus.ForArea(simpleModel.Areas[0]));
            }
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.PhysicsSimpleParts, from, ImGui.GetItemRectMax());
            ImGui.SameLine(0, Theme.Scaled(4));
        }
        var width = ImGui.CalcTextSize("Reset").X + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - width));
        if (Lu.IconTextButton(FontAwesomeIcon.History, "Reset", enabled: simpleModel.CanReset))
        {
            simpleModel.Reset();
            Edited(current);
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsSimpleReset);
        Tip("Puts this part back to how you opened it.");
    }

    private static (string Low, string High, string Tip, PhysicsOverlayPart Part) Words(PhysicsLook look) => look switch
    {
        PhysicsLook.Sag => ("Lifted", "Heavy", "How far it hangs while you stand still.", PhysicsOverlayPart.Tip),
        PhysicsLook.Bounce => ("Firm", "Bouncy", "How much it swings while you walk and run.", PhysicsOverlayPart.Tip),
        PhysicsLook.Wobble => ("Settles fast", "Keeps going", "How long it swings on after you stop.", PhysicsOverlayPart.Tip),
        _ => ("Held", "Free", "How far it can swing at all.", PhysicsOverlayPart.Cone),
    };

    /// <summary> A slider with words for its ends, the start mark and, in red, the stretches it can't get to as the others stand. </summary>
    private void DrawLook(PhysicsDocument current, PhysicsLook look)
    {
        var slide = simpleModel.Slide(look);
        var (low, high, tip, part) = Words(look);
        var words = ImGui.CalcTextSize("Settles fast").X;
        var row = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(slide.Off == null ? Theme.Text : Theme.Inactive, look.ToString());
        Tip(tip);
        Lights(part);
        ImGui.SameLine(ImGui.CalcTextSize("Wobble").X + Theme.Gap * 2 + words - ImGui.CalcTextSize(low).X);
        ImGui.TextColored(Theme.Hint, low);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(100), ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize("Keeps going").X - Theme.Gap * 2));
        var at = slide.At;
        bool changed;
        // The format is a space: the slider has no number to show.
        using (ImRaii.Disabled(slide.Off != null))
            changed = ImGui.SliderFloat($"##physics-look-{look}", ref at, 0, 1, " ", ImGuiSliderFlags.NoInput | ImGuiSliderFlags.AlwaysClamp);
        // One that ended without its slider seeing it, such as by the window closing, isn't gone on with.
        if (ImGui.IsItemActivated())
            simpleModel.Release();
        if (changed)
            simpleModel.Drag(look, at);
        var held = ImGui.IsItemActive();
        if (ImGui.IsItemDeactivated())
            simpleModel.Release();
        if (ImGui.IsItemDeactivatedAfterEdit())
            Edited(current);
        Lights(part);

        var (min, max) = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
        float X(float ratio) => SliderScale.X(ratio, min.X, max.X, ImGui.GetStyle().GrabMinSize);
        var mouse = ImGui.GetIO().MousePos.X;
        var stuck = slide.Off;
        if (slide.Off == null)
        {
            var red = ImGui.GetColorU32(Theme.WithAlpha(Theme.Error, 0.3f));
            var rounding = LinkUi.Theme.Current.Metrics.FrameRounding;
            var gap = ImGui.GetStyle().GrabMinSize / 2 + 1;
            if (slide.Least > 0.01f)
            {
                ImGui.GetWindowDrawList().AddRectFilled(min, new Vector2(Math.Max(min.X, X(slide.Least) - gap), max.Y), red, rounding, ImDrawFlags.RoundCornersLeft);
                if (mouse < X(slide.Least) - gap)
                    stuck = slide.LeastWhy;
            }
            if (slide.Most < 0.99f)
            {
                ImGui.GetWindowDrawList().AddRectFilled(new Vector2(Math.Min(max.X, X(slide.Most) + gap), min.Y), max, red, rounding, ImDrawFlags.RoundCornersRight);
                if (mouse > X(slide.Most) + gap)
                    stuck = slide.MostWhy;
            }
            if (slide.Start is { } start)
                DrawStartTick(start, min, max);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || held)
        {
            if (stuck is { Length: > 0 })
                ImGui.SetTooltip(stuck);
            else if (!held)
                ImGui.SetTooltip(tip);
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Hint, high);
        MarkLook(look, row, new Vector2(ImGui.GetItemRectMax().X, max.Y));
        ImGui.Spacing();
    }

    private void DrawAddSpring(PhysicsDocument current)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Warning, "No spring pulls it back.");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button("Add spring##physics-simple-spring"))
        {
            simpleModel.AddSprings();
            Edited(current);
        }
        Tip("Pulls it back to where it rests, so Sag and Bounce work.");
    }

    private void DrawBalls()
    {
        var top = ImGui.GetCursorScreenPos();
        foreach (var motion in Enum.GetValues<PhysicsStandIn>())
        {
            var on = simpleModel.Motion == motion;
            if (Lu.ToggleButton($"{motion}##physics-ball", ref on))
                simpleModel.Motion = motion;
            ImGui.SameLine(0, Theme.Scaled(4));
        }
        if (ImGui.Button("Nudge##physics-ball"))
            simpleModel.Nudge();

        var from = ImGui.GetCursorScreenPos();
        var size = ImGui.GetContentRegionAvail();
        if (size.X < 1 || size.Y < 1)
            return;
        ImGui.InvisibleButton("##physics-ball-view", size);
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsSimpleBall, top);
        Tip("How it moves now. The outline is how you opened it.");
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(from, from + size, ImGui.GetColorU32(Theme.PanelBg), LinkUi.Theme.Current.Metrics.FrameRounding);
        drawList.PushClipRect(from, from + size, true);
        var balls = simpleModel.Balls(ImGui.GetIO().DeltaTime);
        for (var i = 0; i < balls.Count; i++)
        {
            var ball = balls[i];
            var each = size.X / balls.Count;
            var length = Math.Min(each, size.Y) * 0.4f;
            // The bone's middle sits in the middle, whichever way it points.
            var middle = from + new Vector2(each * (i + 0.5f), size.Y / 2);
            Vector2 Place(Vector2 view) => middle + new Vector2(view.X - ball.Rest.X / 2, ball.Rest.Y / 2 - view.Y) * length;
            var head = Place(ball.Head);
            var radius = length * 0.16f;
            if (ball.Was is { } was)
            {
                drawList.AddLine(head, Place(was), ImGui.GetColorU32(Theme.WithAlpha(Theme.Hint, 0.5f)), Theme.Scaled(1));
                drawList.AddCircle(Place(was), radius, ImGui.GetColorU32(Theme.Hint), 32, Theme.Scaled(1.5f));
            }
            drawList.AddLine(head, Place(ball.Tip), ImGui.GetColorU32(Theme.Muted), Theme.Scaled(3));
            drawList.AddCircleFilled(head, Theme.Scaled(4), ImGui.GetColorU32(Theme.Muted));
            drawList.AddCircleFilled(Place(ball.Tip), radius, ImGui.GetColorU32(Theme.Accent), 32);
            if (ball.Name.Length > 0)
                drawList.AddText(new Vector2(middle.X - ImGui.CalcTextSize(ball.Name).X / 2, from.Y + size.Y - ImGui.GetTextLineHeightWithSpacing()), ImGui.GetColorU32(Theme.Hint), ball.Name);
        }
        drawList.PopClipRect();
    }

    /// <summary> Simple mode for the XIV Bridge test tools: the part, and where each of its sliders stands from 0 to 1. </summary>
    private JsonObject SimpleState() => new()
    {
        ["shown"] = SimpleShown,
        ["parts"] = new JsonArray(simpleModel.Parts.Select(part => (JsonNode)part.ToString()).ToArray()),
        ["part"] = simpleModel.Part?.ToString(),
        ["sliders"] = !SimpleShown ? null : new JsonObject(simpleModel.Looks.Select(look =>
        {
            var slide = simpleModel.Slide(look);
            return KeyValuePair.Create(look.ToString(), (JsonNode?)new JsonObject
            {
                ["at"] = slide.At, ["start"] = slide.Start, ["least"] = slide.Least, ["most"] = slide.Most, ["off"] = slide.Off,
            });
        })),
    };
}
