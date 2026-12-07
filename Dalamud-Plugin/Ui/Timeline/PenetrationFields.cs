using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The layer panel's section for a penetration layer: whether it follows its partner, Link back while the partner has no layer for the
/// other side, the partner and the opening, then a giving layer's mode and held feet or a receiving layer's spread. A pick or a tick is
/// one undo step; the Spread slider's changes until it is left are one.
/// </summary>
internal static class PenetrationFields
{
    // The Link back last asked for: its layer and the partner's document then, so the button waits while that document stays.
    private static (string Layer, TimelineDocument Partner)? asked;

    /// <summary>
    /// The layer's state line: hint coloured while it is on, warning coloured when it isn't; nothing while it is off itself. Then, for a
    /// giving layer whose actor's physics moves the shaft, a warning that it can't shrink inside.
    /// </summary>
    public static void DrawState(MotionLayer layer, TimelineSession session)
    {
        if (layer.Penetration is not { } penetration)
            return;
        var state = session.LinkStates.TryGetValue(layer.Key, out var known) ? known : (LinkState?)null;
        using var wrap = ImRaii.TextWrapPos(0f);
        if (TimelineWindowViews.PenetrationStateText(state, layer, session.PartnerName, session.ActorName()) is { } line)
            ImGui.TextColored(state == LinkState.On ? Theme.Hint : Theme.Warning, line);
        if (penetration.Role != PenetrationRole.Giving)
            return;
        session.KeepPhysicsBones();
        if (TimelineWindowViews.PenetrationPhysicsText(layer, session.PhysicsBones) is { } physics)
            ImGui.TextColored(Theme.Warning, physics);
    }

    /// <summary>
    /// Under the layer's facts: the state line, Link back, the settings as fact rows, and a giving follow's Hold boxes.
    /// <paramref name="index"/> is <paramref name="skeleton"/>'s bone index.
    /// </summary>
    public static void Draw(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, Dictionary<string, int> index, TimelineSession session,
        bool readOnly)
    {
        if (layer.Penetration is not { } penetration)
            return;
        DrawState(layer, session);
        var picker = session.PenetrationPicker;
        // The partner's view is ready on the clip the layer names only while the layer is on; the layer reads it, so it isn't asked for.
        var view = picker != null && session.LinkStates.GetValueOrDefault(layer.Key, LinkState.NotOpen) == LinkState.On ? picker.Linked(penetration.Partner) : null;
        // The partner's document changed since the click (the other side came, or an undo took it away): the button may show again.
        if (view != null && asked is { } waiting && waiting.Layer == layer.Key && !ReferenceEquals(waiting.Partner, view.Document))
            asked = null;
        if (picker != null && view != null && MotionPenetrations.Counterpart(view.Document.Motion, penetration, picker.Key.Preset) == null && asked?.Layer != layer.Key)
        {
            var refused = picker.BackRefused(view, penetration);
            using (ImRaii.Disabled(refused != null))
            {
                if (ImGui.Button("Link back##penetration-back"))
                {
                    picker.AddBack(view, penetration);
                    asked = (layer.Key, view.Document);
                }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(refused ?? TimelineWindowViews.PenetrationBackMissing(view.Name));
        }

        using (ImRaii.Disabled(readOnly))
        using (var table = ImRaii.Table("##penetration-settings", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                DrawSettings(current, layer, penetration, skeleton, session, picker);
            }
        }
        DrawHits(current, layer, session);
        if (penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow })
            DrawHolds(current, layer, penetration, skeleton, index, readOnly);
    }

    /// <summary>
    /// The fact rows: Partner, Target, then Mode for a giving layer or Spread for a receiving one. Picking the partner the layer names
    /// re-points it at that partner's open clip (<see cref="PenetrationPicker.Repoints"/>); a target <paramref name="skeleton"/> lacks the
    /// bones for is greyed.
    /// </summary>
    private static void DrawSettings(TimelineEditor current, MotionLayer layer, MotionPenetration penetration, SkeletonDescription skeleton, TimelineSession session,
        PenetrationPicker? picker)
    {
        TimelineUi.Fact("Partner");
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using (var combo = ImRaii.Combo("##penetration-partner", session.PartnerName(penetration.Partner) ?? "No partner"))
        {
            // Listed only while open: asking for the partners reads their motion.
            if (combo.Success && picker != null)
            {
                var views = picker.Partners();
                if (views.Count == 0)
                {
                    using (ImRaii.Disabled())
                        ImGui.Selectable(picker.Available ? LinkPicker.Waiting : TimelineWindowViews.LinkNoPartner);
                }
                foreach (var view in views)
                {
                    if (ImGui.Selectable($"{view.Name}##{view.Key.Id}", view.Key.Preset == penetration.Partner) && PenetrationPicker.Repoints(penetration, view))
                        Commit(current, layer, Retarget(penetration, view));
                }
            }
            else if (!combo.Success && picker != null && LinkUi.ComboWheel.Steps() is var steps and not 0 && picker.Partners() is { Count: > 0 } views)
            {
                var next = LinkUi.ComboWheel.Pick(views, view => view.Key.Preset == penetration.Partner, steps);
                if (PenetrationPicker.Repoints(penetration, next))
                    Commit(current, layer, Retarget(penetration, next));
            }
        }

        Choice<PenetrationTarget>(current, layer, "Target", "##penetration-target", null, AnimationPresentation.BoneName(MotionPenetrations.Opening(penetration.Target)),
            [.. Enum.GetValues<PenetrationTarget>().Select(target => (target, AnimationPresentation.BoneName(MotionPenetrations.Opening(target))))],
            penetration.Target, target => penetration with { Target = target }, target => PenetrationPicker.TargetRefused(skeleton, penetration.Role, target));

        if (penetration.Role == PenetrationRole.Giving)
        {
            // Follow starts with both feet held (MotionEdits.SetPenetration).
            Choice<PenetrationMode>(current, layer, "Mode", "##penetration-mode", TimelineWindowViews.PenetrationModeTip, TimelineWindowViews.PenetrationModeName(penetration.Mode),
                [.. Enum.GetValues<PenetrationMode>().Select(mode => (mode, TimelineWindowViews.PenetrationModeName(mode)))],
                penetration.Mode, mode => penetration with { Mode = mode });
        }
        else
        {
            // Stored in metres, shown in centimetres. One undo step per drag.
            TimelineUi.Fact("Spread");
            var spread = penetration.Spread * 100;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
            var changed = ImGui.SliderFloat("##penetration-spread", ref spread, 0, MotionPenetrations.MaxSpread * 100, "%.1f cm", ImGuiSliderFlags.AlwaysClamp);
            LayerPanel.TrackLayer(current, changed,
                changed ? layer with { Penetration = penetration with { Spread = Math.Clamp(spread / 100, 0, MotionPenetrations.MaxSpread) } } : null);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(TimelineWindowViews.PenetrationSpreadTip);
        }
        DrawSound(current, layer, penetration, session);
    }

    // The Timing slider's value while it is dragged or typed into, and its layer: it goes in once, when the slider is left.
    private static (string Layer, float Seconds)? timing;

    /// <summary>
    /// The Sound row: Choose opens the sound picker for the stroke sound, or the sound's name does once there is one, beside a button
    /// that takes it off; then the Timing row, in seconds, which goes in as one undo step when it is left.
    /// </summary>
    private static void DrawSound(TimelineEditor current, MotionLayer layer, MotionPenetration penetration, TimelineSession session)
    {
        TimelineUi.Fact("Sound");
        if (penetration.Sound is not { } sound)
        {
            if (ImGui.Button("Choose##penetration-sound"))
                session.ChooseStrokeSound(layer.Key);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(TimelineWindowViews.StrokeSoundTip);
            return;
        }
        var width = Math.Max(Theme.Scaled(110), ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - Theme.Gap);
        if (ImGui.Button($"{Path.GetFileNameWithoutExtension(sound.Path)}##penetration-sound", new System.Numerics.Vector2(width, 0)))
            session.ChooseStrokeSound(layer.Key);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip($"{sound.Path}\n{TimelineWindowViews.StrokeSoundTip}");
        ImGui.SameLine(0, Theme.Gap);
        if (Lu.GhostIconButton("##penetration-sound-off", Dalamud.Interface.FontAwesomeIcon.Times, "Removes the sound hits."))
            Commit(current, layer, penetration with { Sound = null });

        TimelineUi.Fact("Timing");
        var seconds = timing is { } held && held.Layer == layer.Key ? held.Seconds : sound.Timing / (float)TimelineDocument.Fps;
        var most = PenetrationStrokes.MaxTiming / (float)TimelineDocument.Fps;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        if (ImGui.SliderFloat("##penetration-timing", ref seconds, -most, most, "%+.2f s", ImGuiSliderFlags.AlwaysClamp))
            timing = (layer.Key, seconds);
        if (ImGui.IsItemDeactivated() && timing is { } left && left.Layer == layer.Key)
        {
            timing = null;
            var frames = Math.Clamp((int)MathF.Round(left.Seconds * TimelineDocument.Fps), -PenetrationStrokes.MaxTiming, PenetrationStrokes.MaxTiming);
            Commit(current, layer, penetration with { Sound = sound with { Timing = frames } });
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.StrokeTimingTip);
    }

    /// <summary>The line under the settings for a layer with a stroke sound: how many hits it placed, or why they wait.</summary>
    private static void DrawHits(TimelineEditor current, MotionLayer layer, TimelineSession session)
    {
        if (StrokeHits.SoundOf(layer) == null)
            return;
        var (state, count) = session.StrokeHitsOf(layer.Key);
        if (TimelineWindowViews.StrokeHitsText(state, count, StrokeHits.Of(current.Document, layer.Key).Count()) is not { } line)
            return;
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(state == StrokeHitState.Failed || state == StrokeHitState.Placed && count == 0 ? Theme.Warning : Theme.Muted, line);
    }

    /// <summary>A giving follow's Hold boxes: each foot the skeleton has that can stay put while the hips move.</summary>
    private static void DrawHolds(TimelineEditor current, MotionLayer layer, MotionPenetration penetration, SkeletonDescription skeleton,
        Dictionary<string, int> index, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Hold");
        string[] feet = [PinChains.FootL, PinChains.FootR];
        using (ImRaii.Disabled(readOnly))
            foreach (var (bone, label) in DragHolds.Ends.Where(end => feet.Contains(end.Bone)))
            {
                if (!index.ContainsKey(bone) || HipSolver.Candidates(skeleton, [bone]).Count == 0)
                    continue;
                ImGui.SameLine(0, Theme.Scaled(10));
                var on = penetration.Holds.Contains(bone);
                if (ImGui.Checkbox(label + "##penetration-hold-" + bone, ref on))
                    Commit(current, layer, penetration with { Holds = [.. feet.Where(foot => foot == bone ? on : penetration.Holds.Contains(foot))] });
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("Stays where it is while the hips move.");
            }
    }

    /// <summary>The layer on <paramref name="view"/>'s workspace and its open clip, the rest kept.</summary>
    private static MotionPenetration Retarget(MotionPenetration penetration, LinkView view) =>
        penetration with { Partner = view.Key.Preset, PartnerClip = view.GamePath, PartnerBinding = view.Binding };

    private static void Commit(TimelineEditor current, MotionLayer layer, MotionPenetration penetration) =>
        current.Commit(MotionEdits.SetPenetration(current.Document, layer.Key, penetration));

    /// <summary>
    /// A fact row with a combo of <paramref name="options"/>; a pick, or the wheel over it, commits the changed record. An option
    /// <paramref name="refused"/> gives a reason for is greyed with it as its hover, and the wheel passes over it.
    /// </summary>
    private static void Choice<T>(TimelineEditor current, MotionLayer layer, string label, string id, string? tooltip, string preview,
        IReadOnlyList<(T Value, string Name)> options, T value, Func<T, MotionPenetration> with, Func<T, string?>? refused = null)
    {
        TimelineUi.Fact(label);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using (var combo = ImRaii.Combo(id, preview))
        {
            if (combo.Success)
            {
                var at = 0;
                foreach (var (option, name) in options)
                {
                    at++;
                    var chosen = EqualityComparer<T>.Default.Equals(option, value);
                    var why = refused?.Invoke(option);
                    using (ImRaii.Disabled(why != null))
                    {
                        if (ImGui.Selectable($"{name}##{at}", chosen) && !chosen && why == null)
                            Commit(current, layer, with(option));
                    }
                    if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(why);
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
            {
                var open = options.Where(option => EqualityComparer<T>.Default.Equals(option.Value, value) || refused?.Invoke(option.Value) == null).ToArray();
                var next = LinkUi.ComboWheel.Pick(open, option => EqualityComparer<T>.Default.Equals(option.Value, value), steps).Value;
                if (!EqualityComparer<T>.Default.Equals(next, value))
                    Commit(current, layer, with(next));
            }
        }
        if (tooltip != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
    }
}
