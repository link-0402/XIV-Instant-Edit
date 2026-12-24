using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The layer panel's rows for a look-at layer: what it looks at, its limit, and the head chain's bones it turns. A slider's
/// changes until it is left are one undo step; a pick or a tick is one.
/// </summary>
internal static class LookFields
{
    // The open bone list's search; only one combo is open at a time.
    private static string filter = string.Empty;

    // Which choice each look's Looks at row shows, by workspace, clip and layer, until a bone is picked: panel state only, never in the document.
    // Keyed by clip too, so another clip's look with the same layer key doesn't show this one's pick.
    private static readonly Dictionary<(WorkspaceKey Self, string Clip, string Layer), LookPick> picks = [];

    /// <summary>
    /// Drawn in the facts table: Looks at (Spot, You or a partner), the Bone that actor's list holds, and Limit. Spot is one undo step;
    /// another choice only changes the list, and the look changes once a bone is picked, which drops the keyed spots.
    /// </summary>
    public static void Draw(TimelineEditor current, MotionLayer layer, SkeletonDescription? skeleton, TimelineSession session)
    {
        if (layer.Look is not { } look)
            return;
        var self = session.LinkPicker?.Key ?? WorkspaceKey.Self;
        var candidates = session.LinkPicker?.Candidates().ToList() ?? [];
        var followed = LookTargets.Followed(look, self);
        var choices = LookTargets.Choices(look, self, session.ActorName(), candidates, session.PartnerName(followed.Actor?.Preset));
        var id = (self, session.Source is { } source ? TimelineSession.ClipKey(source) : string.Empty, layer.Key);
        var shown = LookTargets.Shown(picks.TryGetValue(id, out var pick) ? pick : null, followed, choices);

        TimelineUi.Fact("Looks at");
        var first = true;
        foreach (var (target, name) in choices)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Gap);
            first = false;
            if (ImGui.RadioButton($"{name}##look-target-{target.Actor?.Id ?? "spot"}", shown == target) && shown != target)
            {
                if (target.Spot)
                {
                    picks.Remove(id);
                    if (look.Follow != null)
                        current.Commit(MotionEdits.Replace(current.Document, layer with { Look = look with { Follow = null, Partner = null } }));
                }
                else
                    picks[id] = new LookPick(target, followed);
                shown = target;
            }
            if (target.Actor == self)
                Tours.TourTargets.Mark(Tours.TourTargetIds.LayerPanelLookYou);
            if (target.Spot && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Move the target with the gizmo.");
        }
        if (shown.Actor is { } actor)
            DrawBone(current, layer, look, skeleton, actor == self ? null : candidates.FirstOrDefault(candidate => candidate.Key == actor),
                actor == self, followed == shown ? look.Follow : null, choices.First(choice => choice.Target == shown).Name, id);

        TimelineUi.Fact("Limit");
        var limit = look.Limit;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat("##look-limit", ref limit, 0, MotionLooks.MaxLimit, "%.0f°");
        LayerPanel.TrackLayer(current, changed, changed ? layer with { Look = look with { Limit = Math.Clamp(limit, 0, MotionLooks.MaxLimit) } } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How far the head can turn. Ctrl+click to type.");
    }

    /// <summary>
    /// The Bone row: the bones of the actor picked in Looks at, this skeleton's (<paramref name="own"/>, without the head chain nor what hangs
    /// from the head) or the open partner clip's (<paramref name="partner"/>, listing them reads none of its motion). <paramref name="followed"/>
    /// is the bone the look follows on that actor, null for none. The wheel on the closed combo steps through the same list.
    /// </summary>
    private static void DrawBone(TimelineEditor current, MotionLayer layer, MotionLook look, SkeletonDescription? skeleton, LinkCandidate? partner, bool own, string? followed, string actorName, (WorkspaceKey Self, string Clip, string Layer) id)
    {
        var bones = own ? skeleton : partner?.Skeleton;
        // Listed only while open or turned by the wheel.
        string[] Names()
        {
            if (bones == null)
                return [];
            var head = own ? MotionEvaluator.Index(bones).GetValueOrDefault(MotionLooks.KeyBone, -1) : -1;
            return [.. Enumerable.Range(0, bones.Bones.Length).Where(b => !own || MotionLooks.CanFollow(bones, b, head)).Select(b => bones.Bones[b].Name)];
        }
        string? picked = null;
        TimelineUi.Fact("Bone");
        var width = Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X);
        // Marked for the guided tours from where it starts: while open, its list is the window drawing.
        var at = ImGui.GetCursorScreenPos();
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##look-follow", followed is { } shown ? AnimationPresentation.BoneName(shown) : "Choose a bone", ImGuiComboFlags.HeightLarge))
        {
            if (combo.Success)
            {
                ImGui.SetNextItemWidth(-1);
                if (ImGui.IsWindowAppearing())
                {
                    filter = string.Empty;
                    ImGui.SetKeyboardFocusHere();
                }
                ImGui.InputTextWithHint("##look-search", "Search bones", ref filter, 64);
                if (bones == null)
                    using (ImRaii.Disabled())
                        ImGui.Selectable(own ? TimelineWindowViews.SkeletonUnknown : TimelineWindowViews.PinNoClip(actorName));
                var names = Names();
                for (var i = 0; i < names.Length; i++)
                {
                    var name = AnimationPresentation.BoneName(names[i]);
                    if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var chosen = names[i] == followed;
                    if (ImGui.Selectable($"{name}##look-{i}", chosen) && !chosen)
                        picked = names[i];
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0 && Names() is { Length: > 0 } names &&
                     LinkUi.ComboWheel.Pick(names, followed ?? string.Empty, steps) is var next && next != followed)
                picked = next;
        }
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.LayerPanelLookBone, at, at + new System.Numerics.Vector2(width, ImGui.GetFrameHeight()));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(look.Follow == null ? "Picking a bone removes the keyed spots." : "Pick Spot to key spots again.");
        if (picked == null || !own && partner == null)
            return;
        // Following a bone drops the keyed spots in the same step (MotionEdits.Replace).
        var partnerLook = own ? null : new MotionLookPartner(partner!.Key.Preset, partner.GamePath, partner.Binding);
        if (current.Commit(MotionEdits.Replace(current.Document, layer with { Look = look with { Follow = picked, Partner = partnerLook } })))
            picks.Remove(id);
    }

    /// <summary> A look at a partner's line, in the warning colour, while it can't follow the partner: why, as a link's line says it. </summary>
    public static void DrawState(MotionLayer layer, TimelineSession session)
    {
        if (!MotionLooks.MayChange(layer) || !session.LinkStates.TryGetValue(layer.Key, out var state) || state == LinkState.On ||
            TimelineWindowViews.LinkStateText(state, MotionLooks.AsLink(layer), session.PartnerName, session.ActorName()) is not { } line)
            return;
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(Theme.Warning, line);
    }

    /// <summary> Under the facts: a tick for each bone of the head chain the turn is shared over, and what to do with none. </summary>
    public static void DrawBones(TimelineEditor current, MotionLayer layer, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Turns");
        using (ImRaii.Disabled(readOnly))
            foreach (var bone in MotionLooks.Chain)
            {
                ImGui.SameLine(0, Theme.Scaled(10));
                var on = layer.Bones.Contains(bone);
                if (Lu.Checkbox(Label(bone) + "##look-bone-" + bone, ref on))
                    current.Commit(MotionEdits.SetBones(current.Document, layer.Key, MotionLooks.Chain.Where(b => b == bone ? on : layer.Bones.Contains(b))));
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip($"Takes {MotionLooks.Share(bone) * 100:0}% of the turn, split across the ticked bones.");
            }
        if (layer.Bones.IsEmpty)
            Lu.HintWrapped("Tick a bone to turn.");
    }

    private static string Label(string bone) => bone switch
    {
        MotionLooks.KeyBone => "Head",
        "j_kubi" => "Neck",
        _ => "Upper back",
    };
}
