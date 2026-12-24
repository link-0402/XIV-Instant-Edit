using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The gizmo on the selected VFX event's spot, drawn for <see cref="BonesOverlay"/> in GPose in place of the bones: Move only, in the
/// character's axes, at the character's root plus the event's Position (<see cref="TimelineEffectPlaces.FromRoot"/>). A drag moves only
/// the gizmo; letting go writes the move as one undo step, which the preview shows once it settled (<see cref="PreviewContent.SettleLooks"/>).
/// </summary>
internal sealed partial class TimelineWorkspace
{
    // Its own ImGuizmo id, apart from the bones' gizmo and the item effect editor's.
    private const int EffectGizmoId = 0x1E61;
    // A drag: the editor it began in, its event's key and where the gizmo is, in the character's space.
    private (TimelineEditor Editor, string Key, Vector3 Move)? effectDrag;
    private bool effectGizmoOver;

    /// <summary>The effect gizmo shows: one VFX event placed from the character's root is selected, in GPose.</summary>
    internal bool EffectGizmoWanted => host.IsOpen && animations != null && source is { Document: not null } && !session.PropShown &&
                                       PlacedEffect() != null && OverlayActor() != null;

    /// <summary>The effect gizmo is dragged or under the mouse: the overlay takes the mouse.</summary>
    internal bool EffectGizmoHeld => effectDrag != null || effectGizmoOver;

    /// <summary>
    /// The selected event the gizmo moves: the only one selected, a VFX event of its own placed from the root, editable, whose effect is
    /// read and not attached to a bone (an attached effect sits at its attach point).
    /// </summary>
    private TimelineEvent? PlacedEffect() =>
        !session.ReadOnly && editor is { Selected.Count: 1, PrimaryEvent: { } ev } current && ev.Lane == TimelineLane.Effect &&
        ev.Access == TimelineAccess.Editable && TimelineCopies.OriginalOf(current.Document, ev) == null && TimelineEffectPlaces.FromRoot(ev) &&
        effectLooks.LookIfRead(ev) is { Bound: false }
            ? ev
            : null;

    /// <summary>The effect gizmo; called from the overlay's draw.</summary>
    internal void DrawEffectGizmo()
    {
        effectGizmoOver = false;
        // The bones don't draw meanwhile: a drag of theirs ends.
        EndGizmo(true);
        if (editor is not { } current || PlacedEffect() is not { } ev || OverlayActor() is not { } actor || !ReadActorPose(actor) ||
            GameCamera.Read() is not { } camera)
        {
            EndEffectGizmo();
            return;
        }
        if (effectDrag is { } running && (!ReferenceEquals(running.Editor, current) || running.Key != ev.Key))
            EndEffectGizmo();
        // The keys on the character the bones' overlay takes while it shows (Space, the arrows) still work.
        if (effectDrag == null && OverlayWanted)
            HandleCharacterKeys(current);
        var viewport = ImGui.GetMainViewport();
        var view = PoseGizmo.World(actorPose.Position, actorPose.Rotation, actorPose.Scale) * camera.View;
        var projection = camera.Projection;
        var spot = effectDrag?.Move ?? TimelineEffectPlaces.Move(ev);
        var matrix = PoseGizmo.Bone(spot, Quaternion.Identity);
        var before = matrix;
        ImGuizmo.SetID(EffectGizmoId);
        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist();
        ImGuizmo.SetRect(viewport.Pos.X, viewport.Pos.Y, viewport.Size.X, viewport.Size.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.AllowAxisFlip(false);
        ImGuizmo.Manipulate(ref view, ref projection, ImGuizmoOperation.Translate, ImGuizmoMode.World, ref matrix);
        var dragging = ImGuizmo.IsUsing();
        effectGizmoOver = ImGuizmo.IsOver();
        ImGuizmo.AllowAxisFlip(true);
        ImGuizmo.SetID(NoGizmoId);
        // The game must not turn its camera with the drag.
        if (dragging || effectGizmoOver)
            ImGui.SetNextFrameWantCaptureMouse(true);
        var moved = spot + PoseGizmo.Delta(before, matrix).Move;
        if (dragging)
            effectDrag = (current, ev.Key, moved);
        else if (effectDrag != null)
        {
            effectDrag = null;
            PlaceEffect(current, ev, moved);
        }
    }

    /// <summary>Ends an effect drag the overlay no longer draws; called every frame by the overlay.</summary>
    internal void CheckEffectGizmo()
    {
        if (EffectGizmoWanted)
            return;
        // The overlay may stay up for the bones: a gizmo gone from under the mouse would keep taking its clicks.
        effectGizmoOver = false;
        EndEffectGizmo();
    }

    /// <summary>Ends an effect drag: its move so far is kept, on its event, while its editor is still the open one.</summary>
    private void EndEffectGizmo()
    {
        if (effectDrag is not { } drag)
            return;
        effectDrag = null;
        if (ReferenceEquals(drag.Editor, editor) && TimelineEdits.Find(drag.Editor.Document, drag.Key) is { } ev)
            PlaceEffect(drag.Editor, ev, drag.Move);
        ImGuizmo.SetID(EffectGizmoId);
        ImGuizmo.Enable(false);
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(NoGizmoId);
    }

    /// <summary>Moves <paramref name="ev"/> to <paramref name="move"/>, as one undo step.</summary>
    private static void PlaceEffect(TimelineEditor current, TimelineEvent ev, Vector3 move)
    {
        var placed = TimelineEffectPlaces.WithMove(ev, move);
        if (ReferenceEquals(placed, ev))
            return;
        current.BeginFieldEdit();
        current.Replace(placed);
        current.EndFieldEdit();
    }
}
