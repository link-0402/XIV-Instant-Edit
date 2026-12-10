using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The layer panel's section for an impact layer: what hits it, the body its skin was read from with Read again, the areas and hitters
/// as the picker has them, how each hit swings, the sound each hit plays, and how many hits it found. A tick is one undo step; a
/// slider's changes until it is left are one.
/// </summary>
internal static class ImpactFields
{
    /// <summary>
    /// The layer's state line: what hits it, hint coloured; warning coloured when nothing does, or while its partner doesn't hit it now,
    /// saying why (<see cref="TimelineWindowViews.ImpactPartnerText"/>).
    /// </summary>
    public static void DrawState(MotionLayer layer, TimelineSession session)
    {
        if (layer.Impact is not { } impact)
            return;
        using var wrap = ImRaii.TextWrapPos(0f);
        var state = session.LinkStates.TryGetValue(layer.Key, out var known) ? known : (LinkState?)null;
        if (TimelineWindowViews.ImpactPartnerText(state, layer, session.PartnerName, session.ActorName()) is { } off)
        {
            ImGui.TextColored(Theme.Warning, off);
            return;
        }
        var partner = MotionImpacts.HasPartner(impact) ? session.PartnerName(impact.Partner) : null;
        var hit = impact.OwnHands || MotionImpacts.HasPartner(impact) && impact.PartnerHits != ImpactHitters.None;
        ImGui.TextColored(hit ? Theme.Hint : Theme.Warning, TimelineWindowViews.ImpactStateText(impact, partner));
    }

    /// <summary>Under the layer's facts: the state line, the body line, the areas and hitters, and the swing's rows.</summary>
    public static void Draw(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, TimelineSession session, bool readOnly)
    {
        if (layer.Impact is not { } impact)
            return;
        DrawState(layer, session);
        DrawBody(layer, impact, session, readOnly);
        using (ImRaii.Disabled(readOnly))
        using (var table = ImRaii.Table("##impact-settings", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (!table.Success)
                return;
            ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
            var areas = DrawAreas("##impact-area", impact.Areas, skeleton);
            if (areas != impact.Areas)
                Commit(current, layer, impact with { Areas = areas });
            TimelineUi.Fact("Hit by");
            var hands = impact.OwnHands;
            if (ImGui.Checkbox("Own hands##impact-hands", ref hands))
                Commit(current, layer, impact with { OwnHands = hands });
            var partnered = MotionImpacts.HasPartner(impact);
            var shown = partnered ? session.PartnerName(impact.Partner) ?? TimelineWindowViews.ImpactPartnerGone : TimelineWindowViews.ImpactNoPartner;
            if (DrawPartner("##impact-partner", shown, session.ImpactPicker,
                    view => view == null ? !partnered : partnered && view.Key.Preset == impact.Partner, out var picked) &&
                ImpactPicker.Picked(impact, picked) is { } repointed)
                Commit(current, layer, repointed);
            if (partnered)
            {
                var hits = DrawHitters("##impact-hits", impact.PartnerHits);
                if (hits != impact.PartnerHits)
                    Commit(current, layer, impact with { PartnerHits = hits });
            }
            Slider(current, layer, "Tilt", "##impact-tilt", TimelineWindowViews.ImpactTiltTip, impact.Tilt, 0, MotionImpacts.MaxTilt, "%.0f°", 1,
                value => impact with { Tilt = value });
            Slider(current, layer, "Push", "##impact-push", TimelineWindowViews.ImpactPushTip, impact.Push, 0, MotionImpacts.MaxPush, "%.1f cm", 100,
                value => impact with { Push = value });
            Slider(current, layer, "Wobble", "##impact-wobble", TimelineWindowViews.ImpactWobbleTip, impact.Wobble, MotionImpacts.MinWobble, MotionImpacts.MaxWobble,
                "%.1f /s", 1, value => impact with { Wobble = value });
            Slider(current, layer, "Settle", "##impact-settle", TimelineWindowViews.ImpactSettleTip, impact.Settle, MotionImpacts.MinSettle, MotionImpacts.MaxSettle,
                "%.2f s", 1, value => impact with { Settle = value });
            DrawSound(current, layer, impact, session);
        }
        DrawHits(current, layer, impact, session);
    }

    // The Timing slider's value while it is dragged or typed into, and its layer: it goes in once, when the slider is left.
    private static (string Layer, float Seconds)? timing;

    /// <summary>
    /// The Sound row: Choose opens the sound picker for the hit sound, or the sound's name does once there is one, beside a button that
    /// takes it off; then the Timing row, in seconds, which goes in as one undo step when it is left.
    /// </summary>
    private static void DrawSound(TimelineEditor current, MotionLayer layer, MotionImpact impact, TimelineSession session)
    {
        TimelineUi.Fact("Sound");
        if (impact.Sound is not { } sound)
        {
            if (ImGui.Button("Choose##impact-sound"))
                session.ChooseStrokeSound(layer.Key);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(TimelineWindowViews.ImpactSoundTip);
            return;
        }
        var width = Math.Max(Theme.Scaled(110), ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - Theme.Gap);
        if (ImGui.Button($"{Path.GetFileNameWithoutExtension(sound.Path)}##impact-sound", new System.Numerics.Vector2(width, 0)))
            session.ChooseStrokeSound(layer.Key);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip($"{sound.Path}\n{TimelineWindowViews.ImpactSoundTip}");
        ImGui.SameLine(0, Theme.Gap);
        if (Lu.GhostIconButton("##impact-sound-off", Dalamud.Interface.FontAwesomeIcon.Times, "Removes the sound hits."))
            Commit(current, layer, impact with { Sound = null });

        TimelineUi.Fact("Timing");
        var seconds = timing is { } held && held.Layer == layer.Key ? held.Seconds : sound.Timing / (float)TimelineDocument.Fps;
        var most = PenetrationStrokes.MaxTiming / (float)TimelineDocument.Fps;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        if (ImGui.SliderFloat("##impact-timing", ref seconds, -most, most, "%+.2f s", ImGuiSliderFlags.AlwaysClamp))
            timing = (layer.Key, seconds);
        if (ImGui.IsItemDeactivated() && timing is { } left && left.Layer == layer.Key)
        {
            timing = null;
            var frames = Math.Clamp((int)MathF.Round(left.Seconds * TimelineDocument.Fps), -PenetrationStrokes.MaxTiming, PenetrationStrokes.MaxTiming);
            Commit(current, layer, impact with { Sound = sound with { Timing = frames } });
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.StrokeTimingTip);
    }

    /// <summary>The line under the settings for a layer that may change the motion: how many hits it found, or why they wait.</summary>
    private static void DrawHits(TimelineEditor current, MotionLayer layer, MotionImpact impact, TimelineSession session)
    {
        if (!MotionImpacts.Searches(layer))
            return;
        var (state, count) = session.StrokeHitsOf(layer.Key);
        if (TimelineWindowViews.ImpactHitsText(state, count, StrokeHits.SoundOf(layer) != null, StrokeHits.Of(current.Document, layer.Key).Count()) is not { } line)
            return;
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(state == StrokeHitState.Failed || state == StrokeHitState.Placed && count == 0 ? Theme.Warning : Theme.Muted, line);
    }

    /// <summary>
    /// The Areas row: a tick per area, greyed with its reason when <paramref name="skeleton"/> has none of its bones. The areas as ticked
    /// now. Draws in a two-column table.
    /// </summary>
    public static ImpactAreas DrawAreas(string id, ImpactAreas areas, SkeletonDescription skeleton)
    {
        TimelineUi.Fact("Areas");
        var first = true;
        foreach (var area in MotionImpacts.AreaList)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var refused = ImpactPicker.AreaRefused(skeleton, area);
            var flag = MotionImpacts.Flag(area);
            var on = refused == null && (areas & flag) != 0;
            using (ImRaii.Disabled(refused != null))
            {
                if (ImGui.Checkbox($"{TimelineWindowViews.ImpactAreaName(area)}{id}-{(int)area}", ref on))
                    areas = on ? areas | flag : areas & ~flag;
            }
            if (refused != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(refused);
        }
        return areas;
    }

    /// <summary>
    /// The Partner row: a combo of None and the other workspaces' views, listed only while it is open (asking for them reads their
    /// motion); the mouse wheel steps through them while it is shut, and only from the current entry (<paramref name="isCurrent"/>). True
    /// with the pick, null for None: a partner clicked, the current one too (it may have opened another clip), or None or a step of the
    /// wheel off the current entry. Without <paramref name="picker"/> only None is listed. Draws in a two-column table.
    /// </summary>
    public static bool DrawPartner(string id, string shown, ImpactPicker? picker, Func<LinkView?, bool> isCurrent, out LinkView? picked)
    {
        picked = null;
        TimelineUi.Fact("Partner");
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using var combo = ImRaii.Combo(id, shown);
        if (combo.Success)
        {
            if (ImGui.Selectable($"{TimelineWindowViews.ImpactNoPartner}{id}-none", isCurrent(null)))
                return !isCurrent(null);
            if (picker == null)
                return false;
            var views = picker.Partners();
            if (views.Count == 0)
            {
                using (ImRaii.Disabled())
                    ImGui.Selectable(picker.Available ? LinkPicker.Waiting : TimelineWindowViews.LinkNoPartner);
            }
            foreach (var view in views)
                if (ImGui.Selectable($"{view.Name}##{view.Key.Id}", isCurrent(view)))
                {
                    picked = view;
                    return true;
                }
            return false;
        }
        var steps = picker == null ? 0 : LinkUi.ComboWheel.Steps();
        if (steps == 0)
            return false;
        LinkView?[] items = [null, .. picker!.Partners()];
        // While the current partner isn't listed yet (its view not read), a step would land on None and drop it.
        if (!items.Any(isCurrent))
            return false;
        picked = LinkUi.ComboWheel.Pick(items, isCurrent, steps);
        return !isCurrent(picked);
    }

    /// <summary>The Parts row: a tick per part of the partner that hits. The parts as ticked now. Draws in a two-column table.</summary>
    public static ImpactHitters DrawHitters(string id, ImpactHitters hits)
    {
        TimelineUi.Fact("Parts");
        var first = true;
        foreach (var part in new[] { ImpactHitters.Hands, ImpactHitters.Hips, ImpactHitters.Genitals })
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = (hits & part) != 0;
            if (ImGui.Checkbox($"{TimelineWindowViews.ImpactHitterName(part)}{id}-{(int)part}", ref on))
                hits = on ? hits | part : hits & ~part;
        }
        return hits;
    }

    /// <summary>The body line: whose body the skin was read from, a read running, or what went wrong; with Read again beside it.</summary>
    private static void DrawBody(MotionLayer layer, MotionImpact impact, TimelineSession session, bool readOnly)
    {
        var measure = session.ImpactMeasure;
        var line = ImpactBodyLine.For(session.IsSelf, session.ActorName(), measure.Reading(layer.Key), measure.Problem(layer.Key), impact.Body);
        using (ImRaii.TextWrapPos(0f))
        {
            if (line.Tone == ClipLineTone.Busy)
            {
                Lu.Spinner();
                ImGui.SameLine(0, Theme.Gap);
            }
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(line.Tone == ClipLineTone.Error ? Theme.Warning : Theme.Muted, line.Text);
        }
        if (!line.Button)
            return;
        var read = session.ImpactRead();
        using (ImRaii.Disabled(readOnly || read == null || session.Source == null))
        {
            if (ImGui.Button((impact.Body == null ? "Read body" : "Read again") + "##impact-read") && session.Source is { } source)
                measure.Start(TimelineSession.ClipKey(source), layer.Key, null, read);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Reads where the skin is on the body as it is drawn now.");
    }

    /// <summary>A labelled slider row whose value shows as <paramref name="scale"/> times the setting; its changes until it is left are one undo step.</summary>
    private static void Slider(TimelineEditor current, MotionLayer layer, string label, string id, string tooltip, float value, float min, float max,
        string format, float scale, Func<float, MotionImpact> with)
    {
        TimelineUi.Fact(label);
        var shown = value * scale;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat(id, ref shown, min * scale, max * scale, format, ImGuiSliderFlags.AlwaysClamp);
        LayerPanel.TrackLayer(current, changed, changed ? layer with { Impact = with(Math.Clamp(shown / scale, min, max)) } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip + " Ctrl+click to type.");
    }

    private static void Commit(TimelineEditor current, MotionLayer layer, MotionImpact impact) =>
        current.Commit(MotionEdits.SetImpact(current.Document, layer.Key, impact));
}
