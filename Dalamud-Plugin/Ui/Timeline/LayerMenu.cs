using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>One entry of the layer menu (see <see cref="LayerMenu.Items"/>).</summary>
internal enum LayerMenuItem : byte
{
    Separator, NeutralFace, Pose, Offset, LookAt, HandShape, Pin, MotionKeys, Amplitude, Smooth, Swing, Noise, Repeat, Idle, Symmetry, Link, Fix, Balance, CopyMotion,
    /// <summary>Add key at the playhead, in the Motion keys layer; drawn only while there is one.</summary>
    AddMotionKey,
    ExpressionMix,
    Penetration,
    MouthShapes,
    Impact,
    Jiggle,
    Tail,
}

/// <summary>
/// The layer menu that "+ Add layer" under the layers, a right-click on the layer rows and the Bones window's Add layer open:
/// the layer kinds by how often they are used, grouped, with pop-outs for an offset layer from a .livepose file, Pin feet and
/// the fix kinds. A face gets Neutral face and the kinds a face takes. Each layer covers the whole clip (a face's, the whole
/// face); items that can't apply now stay greyed with their reason.
/// </summary>
internal sealed class LayerMenu(TimelineSession session, LivePosePanel livePose, BlenderMotionPanel blenderMotion, BonePosing posing)
{
    private static readonly ImmutableArray<LayerMenuItem> BodyItems =
    [
        LayerMenuItem.Pose, LayerMenuItem.Offset, LayerMenuItem.LookAt, LayerMenuItem.HandShape, LayerMenuItem.Pin, LayerMenuItem.Balance, LayerMenuItem.MotionKeys,
        LayerMenuItem.AddMotionKey,
        LayerMenuItem.Separator,
        LayerMenuItem.Amplitude, LayerMenuItem.Smooth, LayerMenuItem.Swing, LayerMenuItem.Noise, LayerMenuItem.Jiggle, LayerMenuItem.Tail, LayerMenuItem.Repeat,
        LayerMenuItem.Idle, LayerMenuItem.CopyMotion, LayerMenuItem.Symmetry,
        LayerMenuItem.Separator,
        LayerMenuItem.Link, LayerMenuItem.Penetration, LayerMenuItem.Impact,
        LayerMenuItem.Separator,
        LayerMenuItem.Fix,
    ];

    private static readonly ImmutableArray<LayerMenuItem> FaceItems =
    [
        LayerMenuItem.NeutralFace, LayerMenuItem.ExpressionMix, LayerMenuItem.MouthShapes, LayerMenuItem.Pose, LayerMenuItem.Offset,
        LayerMenuItem.Separator,
        LayerMenuItem.Amplitude, LayerMenuItem.Smooth, LayerMenuItem.Swing, LayerMenuItem.Noise, LayerMenuItem.Repeat,
        LayerMenuItem.Symmetry,
        LayerMenuItem.Separator,
        LayerMenuItem.Fix,
    ];

    // A bending prop's: the kinds a prop holds (PropMotions.Takes), its Link following its character's bone.
    private static readonly ImmutableArray<LayerMenuItem> PropItems =
    [
        LayerMenuItem.Pose, LayerMenuItem.Offset, LayerMenuItem.MotionKeys, LayerMenuItem.AddMotionKey,
        LayerMenuItem.Separator,
        LayerMenuItem.Swing, LayerMenuItem.Noise, LayerMenuItem.Smooth,
        LayerMenuItem.Separator,
        LayerMenuItem.Link,
    ];

    /// <summary>The menu's entries in their order: a prop's view's (<paramref name="prop"/>), a face's (<paramref name="face"/>) or a body clip's.</summary>
    public static ImmutableArray<LayerMenuItem> Items(bool face, bool prop = false) => prop ? PropItems : face ? FaceItems : BodyItems;

    /// <summary>The layer kind an entry adds; null for those that add something else (a fix, Motion keys) or open a pop-out of their own.</summary>
    public static MotionLayerKind? KindOf(LayerMenuItem item) => item switch
    {
        LayerMenuItem.Pose => MotionLayerKind.Pose,
        LayerMenuItem.Offset => MotionLayerKind.Offset,
        LayerMenuItem.LookAt => MotionLayerKind.LookAt,
        LayerMenuItem.Pin => MotionLayerKind.Pin,
        LayerMenuItem.Amplitude => MotionLayerKind.Amplitude,
        LayerMenuItem.Smooth => MotionLayerKind.Smooth,
        LayerMenuItem.Swing => MotionLayerKind.Swing,
        LayerMenuItem.Noise => MotionLayerKind.Noise,
        LayerMenuItem.Repeat => MotionLayerKind.Repeat,
        LayerMenuItem.Idle => MotionLayerKind.Idle,
        LayerMenuItem.CopyMotion => MotionLayerKind.CopyMotion,
        LayerMenuItem.Symmetry => MotionLayerKind.Symmetry,
        LayerMenuItem.Link => MotionLayerKind.Link,
        LayerMenuItem.Balance => MotionLayerKind.Balance,
        LayerMenuItem.ExpressionMix => MotionLayerKind.ExpressionMix,
        LayerMenuItem.Penetration => MotionLayerKind.Penetration,
        LayerMenuItem.MouthShapes => MotionLayerKind.MouthShapes,
        LayerMenuItem.Impact => MotionLayerKind.Impact,
        LayerMenuItem.Jiggle => MotionLayerKind.Jiggle,
        LayerMenuItem.Tail => MotionLayerKind.Tail,
        _ => null,
    };

    /// <summary>The menu's items, drawn into the popup or menu that is open; <paramref name="bones"/> opens a link's picker in the Bones window.</summary>
    public void Draw(TimelineEditor current, bool bones = false)
    {
        var readOnly = session.ReadOnly;
        var face = current.Document.Face;
        var prop = current.Document.Prop != null;
        foreach (var item in Items(face != null, prop))
        {
            // A body clip's entries are marked for the guided tours from where each starts: once open, a submenu is the window drawing.
            var tour = Tours.TourTargets.Active && face == null && !prop ? TourTarget(item) : null;
            var at = tour != null ? ImGui.GetCursorScreenPos() : default;
            var width = tour != null ? ImGui.GetContentRegionAvail().X : 0;
            switch (item)
            {
                case LayerMenuItem.Separator:
                    ImGui.Separator();
                    break;
                case LayerMenuItem.NeutralFace:
                    DrawNeutralFace(current);
                    break;
                // A .livepose file poses a character's bones, so a prop's offset is a plain item.
                case LayerMenuItem.Offset when face == null && !prop:
                    using (var menu = ImRaii.Menu("Offset layer", !readOnly))
                    {
                        if (menu.Success)
                        {
                            DrawKind(current, MotionLayerKind.Offset, readOnly, face);
                            livePose.DrawItems();
                        }
                    }
                    break;
                case LayerMenuItem.Pin:
                    using (var menu = ImRaii.Menu("Pin layer", !readOnly))
                    {
                        if (menu.Success)
                        {
                            DrawKind(current, MotionLayerKind.Pin, readOnly, face);
                            DrawPinFeet(current, readOnly);
                        }
                    }
                    break;
                case LayerMenuItem.HandShape:
                    if (ImGui.MenuItem(TimelineWindowViews.HandShapeName, "", false, !readOnly))
                        current.AddFix(new MotionFix(MotionFixKind.HandShape, Hand: new MotionHand(MotionHandSide.Right, "relaxed")));
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(TimelineWindowViews.HandShapeHint);
                    break;
                case LayerMenuItem.MotionKeys:
                    // As the clip row's Edit motion keys: the layer's keys are the motion's markers, so it waits for them.
                    var markers = current.ShownMarkers != null;
                    if (ImGui.MenuItem(MotionEdits.MotionKeysName, "", false, !readOnly && markers))
                        current.EditMotionKeys(current.Playhead);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(TimelineWindowViews.MotionKeysTip(markers));
                    break;
                // No shortcut until the user picks one.
                case LayerMenuItem.AddMotionKey when MotionEdits.MotionKeysLayer(current.Document) != null:
                    var found = current.KeyPlan != null;
                    if (ImGui.MenuItem(TimelineWindowViews.AddMotionKeyName, "", false, !readOnly && found))
                        current.AddMotionKey();
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(readOnly ? TimelineToolbar.Busy : found ? TimelineWindowViews.AddMotionKeyTip : TimelineWindowViews.MotionKeysPending);
                    break;
                case LayerMenuItem.Fix:
                    using (var menu = ImRaii.Menu("Fix layer", !readOnly))
                    {
                        if (menu.Success)
                            session.LoopPose.DrawFixItems(current, readOnly, (label, enabled) => ImGui.MenuItem(label, "", false, enabled),
                                () => session.Source is { Standalone: false } loaded ? posing.CloseSettings(loaded, current.Document) : null);
                    }
                    if (readOnly && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(TimelineToolbar.Busy);
                    break;
                case LayerMenuItem.Link when prop:
                    DrawOwnerLink(current, readOnly);
                    break;
                case LayerMenuItem.Link:
                    // A link needs its partner: the item opens the link picker.
                    session.LinkPicker?.DrawAddItem($"{MotionEdits.KindName(MotionLayerKind.Link)} layer", readOnly,
                        TimelineWindowViews.LayerKindHint(MotionLayerKind.Link), bones);
                    break;
                case LayerMenuItem.Penetration:
                    // A penetration needs its partner: the item opens the penetration picker.
                    session.PenetrationPicker?.DrawAddItem($"{MotionEdits.KindName(MotionLayerKind.Penetration)} layer", readOnly,
                        TimelineWindowViews.LayerKindHint(MotionLayerKind.Penetration), bones);
                    break;
                case LayerMenuItem.Impact:
                    // An impact picks its areas and hitters first: the item opens the impact picker.
                    session.ImpactPicker?.DrawAddItem($"{MotionEdits.KindName(MotionLayerKind.Impact)} layer", readOnly,
                        TimelineWindowViews.LayerKindHint(MotionLayerKind.Impact), bones);
                    break;
                default:
                    if (KindOf(item) is { } kind)
                        DrawKind(current, kind, readOnly, face);
                    break;
            }
            // An entry a missing picker leaves out takes no room.
            if (tour != null && ImGui.GetCursorScreenPos().Y > at.Y)
                Tours.TourTargets.MarkMenuItem(tour, at, at + new System.Numerics.Vector2(width, ImGui.GetTextLineHeight()));
        }
    }

    /// <summary>The guided tours' id of a body clip's entry (<see cref="Tours.TourTargetIds.LayerMenu"/>); null for one they don't point at.</summary>
    public static string? TourTarget(LayerMenuItem item) => item switch
    {
        LayerMenuItem.Pose => Tours.TourTargetIds.MenuLayerPose,
        LayerMenuItem.Offset => Tours.TourTargetIds.MenuOffsetLayer,
        LayerMenuItem.LookAt => Tours.TourTargetIds.MenuLayerLookAt,
        LayerMenuItem.HandShape => Tours.TourTargetIds.MenuLayerHandShape,
        LayerMenuItem.Pin => Tours.TourTargetIds.MenuLayerPin,
        LayerMenuItem.Balance => Tours.TourTargetIds.MenuLayerBalance,
        LayerMenuItem.MotionKeys => Tours.TourTargetIds.MenuLayerMotionKeys,
        LayerMenuItem.Amplitude => Tours.TourTargetIds.MenuLayerAmplitude,
        LayerMenuItem.Smooth => Tours.TourTargetIds.MenuLayerSmooth,
        LayerMenuItem.Swing => Tours.TourTargetIds.MenuLayerSwing,
        LayerMenuItem.Noise => Tours.TourTargetIds.MenuLayerNoise,
        LayerMenuItem.Jiggle => Tours.TourTargetIds.MenuLayerJiggle,
        LayerMenuItem.Tail => Tours.TourTargetIds.MenuLayerTail,
        LayerMenuItem.Repeat => Tours.TourTargetIds.MenuLayerRepeat,
        LayerMenuItem.Idle => Tours.TourTargetIds.MenuLayerIdle,
        LayerMenuItem.CopyMotion => Tours.TourTargetIds.MenuLayerCopyMotion,
        LayerMenuItem.Symmetry => Tours.TourTargetIds.MenuLayerSymmetry,
        LayerMenuItem.Link => Tours.TourTargetIds.MenuLayerLink,
        LayerMenuItem.Penetration => Tours.TourTargetIds.MenuLayerPenetration,
        LayerMenuItem.Impact => Tours.TourTargetIds.MenuLayerImpact,
        LayerMenuItem.Fix => Tours.TourTargetIds.MenuLayerFix,
        _ => null,
    };

    /// <summary>A layer kind's item: the layer over the whole clip, or over the whole face for a face.</summary>
    private static void DrawKind(TimelineEditor current, MotionLayerKind kind, bool readOnly, TimelineFace? face)
    {
        if (ImGui.MenuItem($"{MotionEdits.KindName(kind)} layer", "", false, !readOnly))
        {
            if (face != null)
                current.AddLayer(kind, face.Anchor, face.Anchor + Math.Max(TimelineDocument.MinLength, face.Frames));
            else
                current.AddLayer(kind, 0, Math.Max(TimelineDocument.MinLength, current.Document.Length));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(readOnly ? TimelineToolbar.Busy : TimelineWindowViews.LayerKindHint(kind));
    }

    /// <summary>
    /// A prop's Link layer: its first item bone following the bone it hangs on, selected so its panel picks the bones. Waits while
    /// the prop is read.
    /// </summary>
    private void DrawOwnerLink(TimelineEditor current, bool readOnly)
    {
        var data = session.Prop?.Data;
        var bone = data != null ? PropRows.FirstItemBone(data.Layout) : null;
        if (ImGui.MenuItem($"{MotionEdits.KindName(MotionLayerKind.Link)} layer", "", false, !readOnly && bone != null) && data != null && bone != null)
            current.AddOwnerLink(bone, data.Attach.Bone);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(readOnly ? TimelineToolbar.Busy : data == null ? PropRows.Reading : TimelineWindowViews.OwnerLinkHint);
    }

    /// <summary>Pin feet: a pin layer that plants both feet, when the skeleton has them.</summary>
    private void DrawPinFeet(TimelineEditor current, bool readOnly)
    {
        var skeleton = session.EditingSkeleton();
        var feet = TimelineWindowViews.CanPinFeet(skeleton);
        if (ImGui.MenuItem(TimelineWindowViews.PinFeetName, "", false, !readOnly && feet))
            current.AddPinFeet(skeleton);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.PinFeetTip(skeleton));
    }

    /// <summary>Neutral face: the face at rest in place of its motion, with a pose layer to key the new face.</summary>
    private void DrawNeutralFace(TimelineEditor current)
    {
        var unavailable = blenderMotion.FaceUnavailable(current);
        if (ImGui.MenuItem("Neutral face", "", false, unavailable == null))
            blenderMotion.NeutralFace(current);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(unavailable ?? "Start from a resting face and add a pose layer to key it.");
    }
}
