using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The bones and the gizmo on the GPose character, as the bone editor and the Bones window use them.
/// The Timeline workspace draws them (TimelineWorkspace.Overlay.cs) and implements this.
/// </summary>
internal interface IBonesOverlay
{
    /// <summary>Whether the bones show on the character now.</summary>
    bool Shown { get; }

    /// <summary>The Bones window's switch: which bones show on the character in GPose, if any.</summary>
    BoneOverlayMode OnCharacter { get; set; }

    /// <summary>The gizmo row's IK box: the ball keeps joints in range, the gizmo drags the limb; not saved.</summary>
    bool Ik { get; set; }

    /// <summary>How far a Drag on a hand or a foot turns the elbow or knee about the line to the aim, in degrees; not saved.</summary>
    float DragBend { get; set; }

    /// <summary>What a Drag on the hips or the head holds where it is: the Hold boxes; not saved.</summary>
    DragHolds Holds { get; }

    /// <summary>What to do so the gizmo can pose the character with <paramref name="layer"/> at <paramref name="frame"/>; null when nothing the user does helps.</summary>
    string? GizmoWaits(MotionLayer layer, int frame, SkeletonDescription skeleton);

    /// <summary>The turn from a face's <paramref name="frames"/> to the character's, as the body holds the head; none for a body clip.</summary>
    Quaternion RootTurn(SkeletonDescription skeleton, BonePosing.BoneFrames frames);
}

/// <summary>
/// The selected bones' values in a bone layer at the playhead, in the Bones window: the turn and scale fields, Key,
/// Delete key, Reset and Clear, pose copy and paste and Mirror, the rotation ball and the gizmo's choice, and an amplitude's
/// and a symmetry's bones. A field's changes until it is left are one undo step.
/// </summary>
internal sealed class BoneEditor(TimelineSession session, MotionDecode decode, BonePosing posing, IBonesOverlay overlay)
{
    // The angles a turn field shows while it is being dragged: read back from the rotation they make,
    // they could flip to an equivalent set mid-drag.
    private (string Id, Vector3 Degrees)? turnEdit;
    private bool characterAxes;
    // A drag on the rotation ball is running as one undo step.
    private bool ballEditing;
    // Where a ball turn began, which each of its frames solves from; a wheel notch starts over.
    private readonly TurnStart ballStart = new();
    // Static so a copied pose carries to another clip and between the panel and the Bones window.
    private static PoseCopy? poseClipboard;
    // The breakdown row's mode and each mode's own slider value, as fractions.
    private BreakdownMode breakdownMode;
    private readonly float[] breakdownAmounts = [.. Enum.GetValues<BreakdownMode>().Select(mode => MotionBreakdown.Range(mode).Default)];

    /// <summary>Puts <paramref name="copy"/> on the clipboard Paste pose reads.</summary>
    public static void CopyPose(PoseCopy copy) => poseClipboard = copy;

    /// <summary>Whether the ball and the gizmo use the character's axes rather than the primary bone's own.</summary>
    public bool CharacterAxes => characterAxes;

    /// <summary>
    /// The selected bones' values at the playhead, for an offset or a pose layer: the rotation ball, then the primary bone's
    /// turn and scale, each change keyed there and made to every other selected bone too; then Key, Delete key, Reset
    /// and Clear, and pose copy and paste and Mirror, for all of them.
    /// </summary>
    public void Draw(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded, bool readOnly)
    {
        var (index, _) = posing.BoneTree(skeleton);
        if (posing.Selection.Primary is not { } bone || !index.ContainsKey(bone))
        {
            Lu.HintWrapped("Click a bone on the map to edit it at the playhead.");
            return;
        }
        var frame = current.Playhead;
        var inside = frame >= layer.Start && frame <= layer.End;
        var pose = layer.Kind == MotionLayerKind.Pose;
        if (posing.Targets(layer, frame, skeleton, loaded, current.Document) is not { Count: > 0 } targets)
        {
            decode.DrawWait();
            return;
        }
        var primary = targets[0];
        // Several bones change the way the primary one does, as the character sees it, which needs
        // their frames from the motion; so does the ball. One bone alone changes in its own space.
        var turned = targets.Count > 1 ? PoseEdits.Turned(targets, bone, skeleton) : targets;
        var frames = posing.FramesAt(loaded, current.Document, layer, frame);
        if (turned.Count > 1 && frames == null)
        {
            decode.DrawWait();
            return;
        }
        Func<string, Quaternion> space = frames != null ? frames.Space : _ => Quaternion.Identity;
        List<PoseTarget> others = [.. turned.Where(target => target.Bone != bone)];

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, $"At {TimelineWindowViews.FrameText(frame)}");
        if (PoseEdits.Keyed(layer, bone, frame))
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Badge("key", Theme.Accent);
        }
        if (targets.Count > 1)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, $"· {targets.Count} bones");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Showing values for {AnimationPresentation.BoneName(bone)}. Other selected bones move and rotate the same way.");
        }
        if (!inside)
            Lu.HintWrapped("The playhead is outside this layer. Move it inside to edit.");

        using (ImRaii.Disabled(readOnly || !inside))
        {
            DrawBall(current, layer, skeleton, loaded, frames, turned, primary, frame);
            using var table = ImRaii.Table("##bone-value", 2, ImGuiTableFlags.SizingFixedFit);
            if (table.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                if (layer.Components.HasFlag(PoseComponents.Rotation))
                    DrawTurn(current, layer, primary, others, space, frame, pose);
                if (layer.Components.HasFlag(PoseComponents.Scale))
                    DrawScale(current, layer, primary, others, space, frame, pose);
            }
        }
        DrawBoneButtons(current, layer, skeleton, loaded, targets, frame, readOnly, inside);
    }

    /// <summary> Keys a copied pose at the playhead as one undo step, saying how many bones the skeleton lacks; the Motion keys layer keys it as posing does. </summary>
    internal static void Paste(TimelineEditor current, string layer, SkeletonDescription skeleton, PoseCopy copy, int frame, bool mirrored,
        MotionTransform[]? local)
    {
        if (PoseEdits.Paste(current.Document, layer, frame, copy, mirrored, skeleton, local, out var skipped) is not { } pasted)
            return;
        // Refused (the Motion keys layer has no room for another change): its LastError says why, alone.
        var keyed = current.WithMotionKeys(pasted);
        if (current.LastError != null)
            return;
        current.Commit(keyed);
        if (skipped > 0)
            current.Note(skipped == 1 ? "Skipped 1 bone not in this skeleton." : $"Skipped {skipped} bones not in this skeleton.");
    }

    /// <summary>
    /// Two groups of buttons, each for every selected bone at once: Key, Delete key, Reset, Reset to rest and Clear; then on a line of its
    /// own Copy pose, Paste pose, Paste mirrored and Mirror.
    /// </summary>
    private void DrawBoneButtons(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded,
        List<PoseTarget> targets, int frame, bool readOnly, bool inside)
    {
        var pose = layer.Kind == MotionLayerKind.Pose;
        var (index, _) = posing.BoneTree(skeleton);
        string[] bones = [.. targets.Select(target => target.Bone)];
        var several = bones.Length > 1;
        using (ImRaii.Disabled(readOnly || !inside))
        {
            if (ImGui.Button("Key"))
                current.Commit(current.WithMotionKeys(PoseEdits.Key(current.Document, layer.Key, frame, targets, pose)));
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesKeyButton);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several ? "Key the selected bones' current values at the playhead." : "Key this bone's current value at the playhead.");

        FlowLine("Delete key");
        using (ImRaii.Disabled(readOnly || !bones.Any(bone => PoseEdits.Keyed(layer, bone, frame))))
        {
            if (ImGui.Button("Delete key"))
                current.Commit(current.WithMotionKeys(PoseEdits.Unkey(current.Document, layer.Key, frame, bones)));
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesDeleteKey);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several ? "Remove the selected bones from the key at the playhead." : "Remove this bone from the key at the playhead.");

        FlowLine("Reset");
        using (ImRaii.Disabled(readOnly || !inside))
        {
            if (ImGui.Button("Reset"))
            {
                var before = pose ? posing.FramesAt(loaded, current.Document, layer, frame)?.Before : null;
                current.Commit(current.WithMotionKeys(PoseEdits.Reset(current.Document, layer.Key, frame, bones, pose,
                    bone => before != null && index.TryGetValue(bone, out var at) ? before[at] : null)));
            }
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesReset);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(pose ? "Key the pose from the layers above at the playhead." : "Key no change at the playhead so the layers above show through.");

        // An offset keys the change from the motion under it to rest, which may still be read.
        var restFrames = pose ? null : posing.FramesAt(loaded, current.Document, layer, frame);
        var restWaits = !pose && restFrames == null;
        FlowLine("Reset to rest");
        using (ImRaii.Disabled(readOnly || !inside || restWaits))
        {
            if (ImGui.Button("Reset to rest"))
                current.Commit(current.WithMotionKeys(PoseEdits.ResetToRest(current.Document, layer, frame, skeleton, bones,
                    restFrames?.Before ?? [], restFrames?.Through ?? [])));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(restWaits ? decode.Status : several ? "Key the selected bones in their rest pose, following their parents." : "Key this bone in its rest pose, following its parent.");

        FlowLine("Clear");
        using (ImRaii.Disabled(readOnly || !bones.Any(bone => layer.Keys.Any(key => key.Bones.ContainsKey(bone)))))
        {
            if (ImGui.Button("Clear"))
                current.Commit(current.WithMotionKeys(PoseEdits.Clear(current.Document, layer.Key, bones)));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several ? "Remove the selected bones from all keys in this layer." : "Remove this bone from all keys in this layer.");

        // The pose group starts its own line: the panel is too narrow for both groups on one.
        if (ImGui.Button("Copy pose"))
        {
            poseClipboard = new PoseCopy(layer.Kind, [.. targets]);
            current.Note(targets.Count == 1 ? "Copied 1 bone." : $"Copied {targets.Count} bones.");
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesCopyPose);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(several ? "Copy the selected bones' values at the playhead to paste into any clip." : "Copy this bone's value at the playhead to paste into any clip.");

        var copied = poseClipboard is { } copy && copy.Kind == layer.Kind ? copy : null;
        var noPaste = poseClipboard == null ? "Copy a pose first."
            : copied == null ? $"Copied from {(poseClipboard.Kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer. Paste into the same layer type."
            : !inside ? "Move the playhead into the layer."
            : null;
        FlowLine("Paste pose");
        using (ImRaii.Disabled(readOnly || noPaste != null))
        {
            if (ImGui.Button("Paste pose") && copied != null)
                Paste(current, layer.Key, skeleton, copied, frame, false, null);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(noPaste ?? "Key the copied bones at the playhead.");

        // An offset mirrors against the pose the layers before this one leave here, which may still be read; a pose
        // mirrors against the skeleton at rest.
        var local = noPaste == null && !pose ? posing.FramesAt(loaded, current.Document, layer, frame)?.Before : null;
        var waiting = !pose && local == null;
        FlowLine("Paste mirrored");
        using (ImRaii.Disabled(readOnly || noPaste != null || waiting))
        {
            if (ImGui.Button("Paste mirrored") && copied != null && !waiting)
                Paste(current, layer.Key, skeleton, copied, frame, true, local);
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesPasteMirrored);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(noPaste ?? (waiting ? decode.Status : "Key the copied bones mirrored onto the opposite side at the playhead."));

        var pairs = PoseEdits.MirrorPairs(posing.Selection.Bones, posing.Selection.Primary, index.ContainsKey)
            .Where(pair => layer.Keys.Any(key => key.Bones.ContainsKey(pair.From))).ToList();
        var mirrorReady = pairs.Count == 0 || decode.DecodedPose(loaded) != null;
        FlowLine("Mirror");
        using (ImRaii.Disabled(readOnly || pairs.Count == 0 || !mirrorReady))
        {
            // The motion as the layers before this one leave it, as Paste mirrored reads it for an offset.
            if (ImGui.Button("Mirror") && PoseEdits.Mirror(current.Document, layer.Key, pairs, skeleton,
                    at => posing.FramesAt(loaded, current.Document, layer, at)?.Before) is { } mirrored)
                current.Commit(current.WithMotionKeys(mirrored));
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesMirror);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(pairs.Count == 0 ? "Select a keyed bone in this layer that has a matching bone on the opposite side."
                : !mirrorReady ? decode.Status
                : "Mirror these edits onto the opposite side, replacing its keys in this layer.");
    }

    /// <summary>
    /// A pin layer's buttons for the selected keyed pins: Pin here keys them where they are at the playhead,
    /// as the layers before this one leave them; Delete key and Clear as for other layers; then, on a pin that
    /// holds its turn too, the rotation ball, which turns its key (<see cref="BonePosing.BallPins"/>); and with
    /// the bones on the character, what the gizmo waits for. Unpinned and planted bones have no keys.
    /// </summary>
    public void DrawPinButtons(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded, bool readOnly)
    {
        var frame = current.Playhead;
        var inside = frame >= layer.Start && frame <= layer.End;
        var index = posing.BoneTree(skeleton).Index;
        string[] bones = [.. posing.Selection.Bones.Where(bone =>
            index.ContainsKey(bone) && MotionEdits.PinIndex(layer, bone) is var at and >= 0 && !layer.Pins[at].Planted)];
        var several = bones.Length > 1;
        // Selected bones this layer doesn't pin yet.
        string[] unpinned = [.. posing.Selection.Bones.Where(bone => index.ContainsKey(bone) && MotionEdits.PinIndex(layer, bone) < 0)];
        using (ImRaii.Disabled(readOnly || unpinned.Length == 0))
        {
            if (ImGui.Button("Pin selected"))
                current.PinSelected(unpinned);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Pin the selected bones in this layer.");
        if (bones.Length == 0)
            Lu.HintWrapped("Select a bone with a keyed pin to key it here.");
        else if (!inside)
            Lu.HintWrapped("The playhead is outside this layer. Move it inside to edit.");
        var spots = bones.Length > 0 && inside ? posing.Targets(layer, frame, skeleton, loaded, current.Document, spots: true) : [];
        if (spots == null)
            decode.DrawWait();
        using (ImRaii.Disabled(readOnly || spots is not { Count: > 0 }))
        {
            if (ImGui.Button("Pin here") && spots is { Count: > 0 })
                current.Commit(PoseEdits.Key(current.Document, layer.Key, frame, spots, false));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Key the selected pinned bones at their current positions at the playhead.");

        FlowLine("Delete key");
        using (ImRaii.Disabled(readOnly || !bones.Any(bone => PoseEdits.Keyed(layer, bone, frame))))
        {
            if (ImGui.Button("Delete key"))
                current.Commit(PoseEdits.Unkey(current.Document, layer.Key, frame, bones));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several ? "Remove the selected bones from the key at the playhead." : "Remove this bone from the key at the playhead.");

        FlowLine("Clear");
        using (ImRaii.Disabled(readOnly || !bones.Any(bone => layer.Keys.Any(key => key.Bones.ContainsKey(bone)))))
        {
            if (ImGui.Button("Clear"))
                current.Commit(PoseEdits.Clear(current.Document, layer.Key, bones));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several ? "Remove the selected bones from all keys in this layer." : "Remove this bone from all keys in this layer.");

        // A pin holding its turn too has its key's turn on the ball; the ball draws the axes and the gizmo choice itself.
        if (bones.Length > 0 && posing.Targets(layer, frame, skeleton, loaded, current.Document) is { } keyed &&
            BonePosing.BallPins(layer, posing.Selection.Primary, keyed) is { Count: > 0 } held)
        {
            var turned = held.Count > 1 ? PoseEdits.Turned(held, held[0].Bone, skeleton) : held;
            using (ImRaii.Disabled(readOnly || !inside))
                DrawBall(current, layer, skeleton, loaded, posing.FramesAt(loaded, current.Document, layer, frame), turned, held[0], frame);
        }
        else if (overlay.Shown)
        {
            DrawAxes(several);
            DrawGizmoChoice(layer, frame, skeleton);
        }
    }

    /// <summary>
    /// The breakdown row: Tween, Push / pull or Relax, its slider and Apply, which keys the selected bones at the playhead
    /// against the layer's keys either side as one undo step (<see cref="PoseEdits.Breakdown"/>). Only the layers
    /// <see cref="ShowsBreakdown"/> names have the keys it needs, and only they draw it. It reads only the layer's keys, so
    /// it never waits for the motion.
    /// </summary>
    public void DrawBreakdown(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded, bool readOnly)
    {
        var frame = current.Playhead;
        var index = posing.BoneTree(skeleton).Index;
        string[] bones = [.. posing.Selection.Bones.Where(index.ContainsKey)];
        var waits = bones.Length == 0 ? "Select bones first."
            : frame < layer.Start || frame > layer.End ? "Move the playhead into the layer."
            : null;
        using (ImRaii.Disabled(readOnly))
        {
            Tours.TourTargets.MarkNext(Tours.TourTargetIds.BonesBreakdown, ImGui.GetContentRegionAvail().X);
            ImGui.SetNextItemWidth(Theme.Scaled(96));
            using (var combo = ImRaii.Combo("##breakdown-mode", BreakdownName(breakdownMode)))
            {
                if (combo.Success)
                    foreach (var mode in Enum.GetValues<BreakdownMode>())
                        if (ImGui.Selectable(BreakdownName(mode), mode == breakdownMode))
                            breakdownMode = mode;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(BreakdownHint(breakdownMode));
            ImGui.SameLine();
            var (min, max, _) = MotionBreakdown.Range(breakdownMode);
            var percent = breakdownAmounts[(int)breakdownMode] * 100;
            var apply = ImGui.CalcTextSize("Apply").X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(70), ImGui.GetContentRegionAvail().X - apply));
            if (ImGui.SliderFloat("##breakdown-amount", ref percent, min * 100, max * 100, "%.0f%%"))
                breakdownAmounts[(int)breakdownMode] = Math.Clamp(percent / 100, min, max);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(breakdownMode switch
                {
                    BreakdownMode.Push => "100% makes no change; lower softens, higher exaggerates. Ctrl+click to type.",
                    BreakdownMode.Relax => "How far to blend towards the neighbouring keys. Ctrl+click to type.",
                    _ => "0% matches the previous key; 100% matches the next key. Ctrl+click to type.",
                });
            ImGui.SameLine();
            using (ImRaii.Disabled(waits != null))
            {
                if (ImGui.Button("Apply##breakdown"))
                {
                    var next = PoseEdits.Breakdown(current.Document, layer.Key, frame, bones, breakdownMode, breakdownAmounts[(int)breakdownMode], out var status,
                        BonePosing.LoopFrames(loaded, current.Document));
                    if (status != null)
                        current.Note(status);
                    else
                        current.Commit(current.WithMotionKeys(next));
                }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(waits ?? BreakdownHint(breakdownMode));
        }
    }

    /// <summary> Whether a layer of <paramref name="kind"/> gets the breakdown row: offset and pose layers, whose keys it reads. </summary>
    public static bool ShowsBreakdown(MotionLayerKind kind) => kind is MotionLayerKind.Offset or MotionLayerKind.Pose;

    private static string BreakdownName(BreakdownMode mode) => mode switch
    {
        BreakdownMode.Push => "Push / pull",
        BreakdownMode.Relax => "Relax",
        _ => "Tween",
    };

    private static string BreakdownHint(BreakdownMode mode) => mode switch
    {
        BreakdownMode.Push => "Exaggerate or soften the key at the playhead relative to the neighbouring keys.",
        BreakdownMode.Relax => "Blend the key at the playhead towards the neighbouring keys.",
        _ => "Key the selected bones between the previous and next keys.",
    };

    /// <summary> The next button on this line, or on a new one when it would not fit. </summary>
    private static void FlowLine(string label)
    {
        var width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < width)
            ImGui.NewLine();
    }

    /// <summary>
    /// Turn: an offset's extra rotation about the bone's own axes, or a pose's whole local rotation, in
    /// degrees. <paramref name="others"/> turn the same way, as the character sees it.
    /// </summary>
    private void DrawTurn(TimelineEditor current, MotionLayer layer, PoseTarget primary, IReadOnlyList<PoseTarget> others,
        Func<string, Quaternion> space, int frame, bool pose)
    {
        TimelineUi.Fact("Rotation");
        var id = $"{layer.Key}|{primary.Bone}|{frame}";
        var degrees = turnEdit is { } editing && editing.Id == id ? editing.Degrees : MotionAngles.Wrap(MotionAngles.ToEuler(primary.Value.Rotation));
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(150), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.DragFloat3("##turn", ref degrees, .25f, -360, 360, "%.1f");
        if (ImGui.IsItemActivated())
        {
            turnEdit = (id, degrees);
            current.BeginFieldEdit();
        }
        if (changed)
        {
            turnEdit = (id, degrees);
            current.Change(current.WithMotionKeys(PoseEdits.Set(current.Document, layer.Key, frame, primary,
                primary.Value with { Rotation = MotionAngles.FromEuler(degrees) }, others, space, !pose)));
        }
        if (ImGui.IsItemDeactivated())
        {
            turnEdit = null;
            current.EndFieldEdit();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(pose
                ? "Bone rotation relative to its parent (X, Y, Z in degrees). Drag, or Ctrl+click to type."
                : "Extra rotation around the bone's own X, Y and Z axes, in degrees. Drag, or Ctrl+click to type.");
    }

    /// <summary> Scale: an offset's scale factor, or a pose's local scale, in percent. <paramref name="others"/> scale as much. </summary>
    private static void DrawScale(TimelineEditor current, MotionLayer layer, PoseTarget primary, IReadOnlyList<PoseTarget> others,
        Func<string, Quaternion> space, int frame, bool pose)
    {
        TimelineUi.Fact("Scale");
        var percent = primary.Value.Scale * 100;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(150), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.DragFloat3("##scale", ref percent, .5f, MotionEvaluator.MinScale * 100, MotionEvaluator.MaxScale * 100, "%.0f%%");
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.Change(current.WithMotionKeys(PoseEdits.Set(current.Document, layer.Key, frame, primary,
                primary.Value with { Scale = Vector3.Clamp(percent / 100, new Vector3(MotionEvaluator.MinScale), new Vector3(MotionEvaluator.MaxScale)) },
                others, space, !pose)));
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(pose ? "Bone scale as a percentage." : "Bone scale as a percentage (100% makes no change).");
    }

    /// <summary>
    /// An amplitude's bones: every bone, or the ones it is limited to. The selected bones join the limit.
    /// </summary>
    public void DrawLimit(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Bones");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        // A swing or a noise with none listed moves nothing; the other limited kinds then change every bone.
        var swing = layer.Kind is MotionLayerKind.Swing or MotionLayerKind.Noise;
        // A swing marks the bones the game's physics also moves.
        var marks = layer.Kind == MotionLayerKind.Swing;
        if (marks)
            session.KeepPhysicsBones();
        var physics = marks ? session.PhysicsBones : null;
        ImGui.TextUnformatted(layer.Bones.IsEmpty ? swing ? "None" : "All bones" : layer.Bones.Length == 1 ? "1 bone" : $"{layer.Bones.Length} bones");
        foreach (var bone in layer.Bones)
        {
            using var id = ImRaii.PushId(bone);
            using (ImRaii.Disabled(readOnly))
            {
                if (Lu.GhostIconButton("##remove", Dalamud.Interface.FontAwesomeIcon.Times, "Remove this bone from the layer"))
                    current.Commit(MotionEdits.SetBones(current.Document, layer.Key, layer.Bones.Remove(bone)));
            }
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            if (physics?.Contains(bone) == true)
            {
                ImGui.TextColored(Theme.Warning, AnimationPresentation.BoneName(bone));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Game physics also affect this bone.");
            }
            else
                ImGui.TextUnformatted(AnimationPresentation.BoneName(bone));
        }
        var index = posing.BoneTree(skeleton).Index;
        string[] picked = [.. posing.Selection.Bones.Where(index.ContainsKey)];
        using (ImRaii.Disabled(readOnly || picked.Length == 0 || picked.All(layer.Bones.Contains)))
        {
            if (ImGui.Button(picked.Length > 1 ? "Add selected" : "Add this bone"))
                current.Commit(MotionEdits.SetBones(current.Document, layer.Key, layer.Bones.Concat(picked)));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(layer.Kind switch
            {
                MotionLayerKind.Fix => "Add the selected bones to this layer. If none are listed, it fixes all bones.",
                MotionLayerKind.Swing => "Add the selected bones for this layer to swing.",
                MotionLayerKind.Noise => "Add the selected bones for this layer to wobble.",
                MotionLayerKind.Smooth => "Add the selected bones to this layer. If none are listed, it smooths all bones.",
                MotionLayerKind.Repeat => "Add the selected bones to this layer. If none are listed, it repeats all bones.",
                _ => "Add the selected bones to this layer. If none are listed, it scales all bones.",
            });
        ImGui.SameLine();
        using (ImRaii.Disabled(readOnly || layer.Bones.IsEmpty))
        {
            if (ImGui.Button(swing ? "Clear" : "All bones"))
                current.Commit(MotionEdits.SetBones(current.Document, layer.Key, []));
        }
    }

    /// <summary>
    /// A symmetry layer's bones: the picked ones, each bringing everything below it, how many bones that
    /// copies, and the ones on the changed side without a twin. The selected bones can be added.
    /// </summary>
    public void DrawSymmetryBones(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Bones");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(layer.Bones.IsEmpty ? "None yet" : layer.Bones.Length == 1 ? "1 bone" : $"{layer.Bones.Length} bones");
        foreach (var bone in layer.Bones)
        {
            using var id = ImRaii.PushId(bone);
            using (ImRaii.Disabled(readOnly))
            {
                if (Lu.GhostIconButton("##remove", Dalamud.Interface.FontAwesomeIcon.Times, "Remove this bone and its branch"))
                    current.Commit(MotionEdits.SetBones(current.Document, layer.Key, layer.Bones.Remove(bone)));
            }
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(AnimationPresentation.BoneName(bone));
        }
        // A bone added here brings its whole branch, however it was picked.
        Lu.HintWrapped("Each bone includes everything below it.");
        var index = posing.BoneTree(skeleton).Index;
        string[] chosen = [.. posing.Selection.Bones.Where(index.ContainsKey)];
        using (ImRaii.Disabled(readOnly || chosen.Length == 0 || chosen.All(layer.Bones.Contains)))
        {
            if (ImGui.Button("Add selected"))
                current.Commit(MotionEdits.SetBones(current.Document, layer.Key, layer.Bones.Concat(chosen)));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Copy the selected bones and everything below them.");

        var (plan, problem, _) = posing.Symmetry(layer, skeleton);
        if (problem != null)
        {
            Lu.HintWrapped(problem);
            return;
        }
        var from = layer.From == MotionSide.Left ? "left" : "right";
        Lu.HintWrapped(plan.Pairs.Length == 1 ? $"Copies 1 bone from the {from} side." : $"Copies {plan.Pairs.Length} bones from the {from} side.");
        if (!plan.Unpaired.IsEmpty)
        {
            var names = string.Join(", ", plan.Unpaired.Take(5).Select(AnimationPresentation.BoneName));
            Lu.HintWrapped($"No matching bone, left unchanged: {names}" + (plan.Unpaired.Length > 5 ? $" and {plan.Unpaired.Length - 5} more." : "."));
        }
    }

    /// <summary>
    /// The rotation ball over the primary bone: its rings show the bone's own axes as the camera sees
    /// it, or the character's. A drag is one undo step and turns every bone the edit changes (see
    /// <see cref="PoseEdits.Turned"/>). With several of them the rings are the character's: each bone's
    /// own axes point elsewhere, so only those turn them all the same way.
    /// </summary>
    private void DrawBall(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded, BonePosing.BoneFrames? frames,
        IReadOnlyList<PoseTarget> turned, PoseTarget primary, int frame)
    {
        if (CameraRotation() is not { } view)
            return;
        var actor = ActorRotation() ?? Quaternion.Identity;
        // With IK the ball keeps joints in range; a drag's character axes are the gizmo's only.
        var choice = TimelineWindowViews.Gizmo(layer, posing.Selection.Primary, skeleton, overlay.Ik, posing.BoneTree(skeleton).Index);
        var drag = overlay.Shown && choice.Drags;
        var ik = overlay.Shown && choice.Ik;
        // A hip turn with holds turns the hips alone: the other selected bones are what holds.
        var hipTurn = drag && posing.Selection.Primary == PinChains.Hips;
        var several = turned.Count > 1 && !hipTurn;
        var character = characterAxes || several;
        // The primary bone as the layers turn it, in character space.
        Quaternion? bone = frames is { } known ? Quaternion.Normalize(known.Space(primary.Bone) * Quaternion.Normalize(primary.Value.Rotation)) : null;
        // A face's frames stand on its own head; the rings show the bone as the body holds the head.
        var head = frames != null ? overlay.RootTurn(skeleton, frames) : Quaternion.Identity;
        var ring = character || bone is not { } own ? actor : actor * head * own;
        var size = Math.Min(ImGui.GetContentRegionAvail().X, Theme.Scaled(220));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, (ImGui.GetContentRegionAvail().X - size) / 2));
        var ballAt = ImGui.GetCursorScreenPos();
        var result = RotationBall.Draw("##bone-ball", size, ring, view);
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.BonesBall, ballAt, ballAt + new Vector2(size));
        // Turns need the bones' frames from the motion, which may still be read.
        if (result.Started && frames != null)
        {
            current.BeginFieldEdit();
            ballEditing = true;
            ballStart.Begin();
        }
        if (result.Turn is { } turn && frames != null && bone is { } axes)
        {
            turn = character ? PoseGizmo.Into(head, turn, default).Turn : PoseEdits.Around(axes, turn);
            var weight = MotionEvaluator.Weight(layer, frame, BonePosing.MotionEnd(loaded, current.Document));
            var loop = BonePosing.LoopFrames(loaded, current.Document);
            var start = ballStart.Step(layer.Key, frame, frames.Through, turn);
            if (hipTurn)
                // The hips turn with the back they carry and the ticked bones stay put, as for a move.
                current.Change(current.WithMotionKeys(PoseEdits.TurnHips(current.Document, layer, frame, skeleton, frames.Before, frames.Through, start,
                    ballStart.Turn, (ballStart.Ik.Anchors ??= overlay.Holds.Anchors(skeleton, false, posing.Selection.Bones)).AsSpan(), weight, loop,
                    ballStart.Ik, frames.Space)));
            else if (ik)
                // Each frame solves the whole turn so far from where it began; TurnIk keys it over the layer's weight itself.
                current.Change(current.WithMotionKeys(PoseEdits.TurnIk(current.Document, layer, frame, skeleton, frames.Before, frames.Through, start,
                    [.. turned.Select(t => t.Bone)], ballStart.Turn, weight, loop, ballStart.Ik)));
            else
            {
                // A turned hand's wrist helper rolls with it by half.
                var changed = PoseEdits.Turn(current.Document, layer.Key, frame, turned, turn, frames.Space);
                changed = PoseEdits.WristFollow(changed, layer.Key, frame, skeleton, frames.Before, frames.Through, start, turned.Select(t => t.Bone), weight, loop);
                current.Change(current.WithMotionKeys(changed));
            }
        }
        if (result.Ended)
        {
            if (ballEditing)
                current.EndFieldEdit();
            ballEditing = false;
            ballStart.End();
        }
        if (frames == null)
            decode.DrawWait();
        DrawAxes(several, drag);
        if (overlay.Shown)
            DrawGizmoChoice(layer, frame, skeleton);
    }

    /// <summary>
    /// Whether the ball and the gizmo use the bone's own axes or the character's; several bones always use the
    /// character's, and so does a drag's gizmo (<paramref name="drag"/>).
    /// </summary>
    private void DrawAxes(bool several, bool drag = false)
    {
        using (ImRaii.Disabled(several))
        {
            if (ImGui.RadioButton("Bone axes", !(characterAxes || several)))
                characterAxes = false;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(several
                ? "Multiple bones rotate around the character's axes because their own axes point in different directions."
                : drag ? "The ball uses the bone's own axes."
                : "The ball and the gizmo use the bone's own axes.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Character axes", characterAxes || several))
            characterAxes = true;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The ball and the gizmo use the character's axes: up, forward and to the side.");
    }

    /// <summary> What the gizmo on the character waits for, for a layer with no gizmo choice (a look moves its target only). </summary>
    public void DrawGizmoWaits(MotionLayer layer, int frame, SkeletonDescription skeleton)
    {
        if (overlay.GizmoWaits(layer, frame, skeleton) is { } reason)
            Lu.HintWrapped(reason);
    }

    /// <summary> Whether the gizmo on the character drags with IK, and what it waits for. </summary>
    private void DrawGizmoChoice(MotionLayer layer, int frame, SkeletonDescription skeleton)
    {
        var choice = TimelineWindowViews.Gizmo(layer, posing.Selection.Primary, skeleton, overlay.Ik, posing.BoneTree(skeleton).Index);
        var drag = choice.Drags;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Gizmo");
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(!choice.IkEnabled))
        {
            var ik = choice.Ik;
            if (Lu.Checkbox("IK##gizmo-ik", ref ik))
                overlay.Ik = ik;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(choice.IkTip);
        if (overlay.GizmoWaits(layer, frame, skeleton) is { } reason)
            Lu.HintWrapped(reason);
        if (drag && posing.Selection.Primary == PinChains.Hips)
            DrawHolds(skeleton, false);
        else if (drag && TimelineWindowViews.HeadDrag(layer, posing.Selection.Primary, skeleton))
            DrawHolds(skeleton, true, posing.Selection.Primary!);
        // A hand's or a foot's drag can turn the elbow or knee about the line to the aim; the drag keys the turned pose.
        if (drag && posing.Selection.Primary is { } end && posing.BoneTree(skeleton).Index is var bones && bones.ContainsKey(end) &&
            PinChains.Chain(skeleton, bones, new PinSpec(end)).Shape == PinChainShape.Limb)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Bend");
            ImGui.SameLine(0, Theme.Gap);
            var bend = overlay.DragBend;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(120), ImGui.GetContentRegionAvail().X));
            if (ImGui.SliderFloat("##drag-bend", ref bend, -180, 180, "%.0f°", ImGuiSliderFlags.AlwaysClamp))
                overlay.DragBend = Math.Clamp(bend, -180, 180);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Rotates the knee or elbow around the line to the target as you drag. Ctrl+click to type.");
        }
    }

    /// <summary>
    /// The Hold boxes under the gizmo radios while Drag is chosen on the hips or on the <paramref name="head"/> or a bone of its back
    /// (<paramref name="end"/>): a box for each bone that can hold where it is (<see cref="DragHolds"/>), wrapping under the first.
    /// </summary>
    private void DrawHolds(SkeletonDescription skeleton, bool head, string end = PinChains.Head)
    {
        var holds = overlay.Holds;
        var bones = holds.Bones(skeleton, head, posing.Selection.Bones, end);
        var any = false;
        if (bones.Length > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Hold");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(!head
                    ? "Ticked bones stay put while you move or turn the hips. Select a bone, then Ctrl+click the hips to add it."
                    : end == PinChains.Head
                        ? "Ticked bones stay put while you drag the head. Select a bone, then Ctrl+click the head to add it."
                        : "Ticked bones stay put while you drag the back. Select a bone, then Ctrl+click the back bone to add it.");
            ImGui.SameLine(0, Theme.Gap);
            var start = ImGui.GetCursorPosX();
            for (var i = 0; i < bones.Length; i++)
            {
                var bone = bones[i];
                var label = DragHolds.Label(bone);
                if (i > 0)
                {
                    ImGui.SameLine();
                    if (ImGui.GetContentRegionAvail().X < ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(label).X)
                    {
                        ImGui.NewLine();
                        ImGui.SetCursorPosX(start);
                    }
                }
                var held = holds.Holds(head, bone);
                if (Lu.Checkbox($"{label}##hold-{bone}", ref held))
                    holds.Hold(head, bone, held);
                any |= held;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(AnimationPresentation.BoneName(bone));
            }
        }
        if (!any)
            Lu.HintWrapped(!head ? "Nothing is held; the hips move alone." : end == PinChains.Head ? "Nothing is held; the whole body follows the head." : "Nothing is held; the whole body follows the back.");
    }

    /// <summary>The rotation of the game camera's view, for the ball; null without a camera.</summary>
    private static unsafe Quaternion? CameraRotation()
    {
        var manager = CameraManager.Instance();
        if (manager == null)
            return null;
        var camera = manager->GetActiveCamera();
        if (camera == null)
            return null;
        Matrix4x4 view = camera->CameraBase.SceneCamera.ViewMatrix;
        view.M44 = 1;
        return Matrix4x4.Decompose(view, out _, out var rotation, out _) ? Quaternion.Normalize(rotation) : null;
    }

    private Quaternion? ActorRotation()
    {
        try { return session.Playback.ActorRotation(); }
        catch (InvalidOperationException) { return null; }
    }
}
