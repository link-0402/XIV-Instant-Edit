using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The gizmo on a selected grouped prop's attach spot, drawn for <see cref="BonesOverlay"/> in GPose in place of the bones:
/// Move or Rotate (<see cref="PropPlaceEditor.RotateGizmo"/>), positioned on the prop's attach bone plus its attach offset and
/// rotation. A drag moves or turns only the gizmo; letting go writes the updated <see cref="TimelinePropPlace"/> as one undo step.
/// </summary>
internal sealed partial class TimelineWorkspace
{
    // Its own ImGuizmo id, apart from the bones' gizmo and the effect gizmo.
    private const int PropGizmoId = 0x1E62;
    // A drag: the editor it began in, the summon's key, and the in-flight place deltas.
    private (TimelineEditor Editor, string Key, TimelinePropPlace Place)? propDrag;
    private bool propGizmoOver;

    /// <summary>The prop gizmo shows: one editable grouped prop with a learned attach point is selected, in GPose.</summary>
    internal bool PropGizmoWanted => host.IsOpen && animations != null && source is { Document: not null } && !session.PropShown &&
                                     PlacedProp() != null && OverlayActor() != null;

    /// <summary>The prop gizmo is dragged or under the mouse: the overlay takes the mouse.</summary>
    internal bool PropGizmoHeld => propDrag != null || propGizmoOver;

    /// <summary>
    /// The selected prop summon the gizmo moves/rotates, with its vanilla attach entry and current place; null when
    /// read-only, not a grouped prop with Placement shown, or its attach point hasn't been learned yet.
    /// </summary>
    private (TimelineEvent Summon, AtchEntry Base, TimelinePropPlace Place)? PlacedProp()
    {
        if (session.ReadOnly || editor is not { Selected.Count: 1, PrimaryEvent: { } ev } current)
            return null;
        // A prop control shows its prop's Placement with only the state to pick: the gizmo is the summon's own.
        if (!PropPlaceEditor.IsSummon(ev) || !PropPlaceEditor.Shows(current.Document, ev, PropRace()) ||
            PropPlaceEditor.SummonOf(current.Document, ev) is not { } summon)
            return null;
        return AttachOf(current, summon) is { } at ? (summon, at.Base, at.Place) : null;
    }

    private ushort? PropRace() => session.Source?.Clip.Resolution?.ActorModel is ['c', .. var digits] && ushort.TryParse(digits, out var race)
        ? race : session.CatalogKey?.Race;

    /// <summary>A summon's vanilla attach entry and current place; null while its attach point hasn't been learned yet.</summary>
    private (AtchEntry Base, TimelinePropPlace Place)? AttachOf(TimelineEditor current, TimelineEvent summon)
    {
        if (PropRace() is not { } race)
            return null;
        var model = (ushort)(summon.Values?.GetValueOrDefault("Model") ?? 0);
        if (animations?.PropTypes.CodeOf(model) is not { } code || session.AttachTable(race) is not { } table)
            return null;
        var shownState = TimelinePropPlaces.CurrentState(current.Document, summon);
        var place = summon.Place ?? new TimelinePropPlace(shownState, false, null, Vector3.Zero, Vector3.Zero, 1);
        return table.Entry(code, place.State) is { } from ? (from, place) : null;
    }

    /// <summary>The prop gizmo; called from the overlay's draw.</summary>
    internal void DrawPropGizmo()
    {
        propGizmoOver = false;
        EndGizmo(true);
        EndEffectGizmo();
        if (editor is not { } current || PlacedProp() is not { } target || OverlayActor() is not { } actor || !ReadActorPose(actor) ||
            GameCamera.Read() is not { } camera)
        {
            EndPropGizmo();
            return;
        }
        if (propDrag is { } running && (!ReferenceEquals(running.Editor, current) || running.Key != target.Summon.Key))
            EndPropGizmo();
        if (propDrag == null && OverlayWanted)
            HandleCharacterKeys(current);

        var active = propDrag?.Place ?? target.Place;
        var attachBone = active.Bone ?? target.Base.Bone;
        var bonePos = Vector3.Zero;
        var boneRot = Quaternion.Identity;
        if (actorPose.Index.TryGetValue(attachBone, out var boneIdx))
        {
            bonePos = actorPose.Positions[boneIdx];
            boneRot = actorPose.Rotations[boneIdx];
        }

        var viewport = ImGui.GetMainViewport();
        var view = PoseGizmo.World(actorPose.Position, actorPose.Rotation, actorPose.Scale) * camera.View;
        var projection = camera.Projection;
        var matrix = PropPlaceGizmo.Matrix(bonePos, boneRot, target.Base, active);
        var before = matrix;
        var rotate = propPlace.RotateGizmo;
        ImGuizmo.SetID(PropGizmoId);
        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist();
        ImGuizmo.SetRect(viewport.Pos.X, viewport.Pos.Y, viewport.Size.X, viewport.Size.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.AllowAxisFlip(false);
        ImGuizmo.Manipulate(ref view, ref projection,
            rotate ? ImGuizmoOperation.Rotate : ImGuizmoOperation.Translate,
            rotate ? ImGuizmoMode.Local : ImGuizmoMode.World,
            ref matrix);
        var dragging = ImGuizmo.IsUsing();
        propGizmoOver = ImGuizmo.IsOver();
        ImGuizmo.AllowAxisFlip(true);
        ImGuizmo.SetID(NoGizmoId);
        if (dragging || propGizmoOver)
            ImGui.SetNextFrameWantCaptureMouse(true);

        if (dragging)
        {
            var next = rotate
                ? active with { Turn = PropPlaceGizmo.Turned(boneRot, target.Base, matrix) }
                : active with { Move = PropPlaceGizmo.Moved(boneRot, active, before, matrix) };
            propDrag = (current, target.Summon.Key, next);
        }
        else if (propDrag is { } finished)
        {
            propDrag = null;
            PlaceProp(current, target.Summon, finished.Place);
        }
    }

    /// <summary>Ends a prop drag the overlay no longer draws; called every frame by the overlay.</summary>
    internal void CheckPropGizmo()
    {
        if (PropGizmoWanted)
            return;
        // The overlay may stay up for the bones: a gizmo gone from under the mouse would keep taking its clicks.
        propGizmoOver = false;
        EndPropGizmo();
    }

    /// <summary>Ends a prop drag: its move/turn so far is kept on its summon while its editor is still the open one.</summary>
    private void EndPropGizmo()
    {
        if (propDrag is not { } drag)
            return;
        propDrag = null;
        if (ReferenceEquals(drag.Editor, editor) && TimelineEdits.Find(drag.Editor.Document, drag.Key) is { } summon)
            PlaceProp(drag.Editor, summon, drag.Place);
        ImGuizmo.SetID(PropGizmoId);
        ImGuizmo.Enable(false);
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(NoGizmoId);
    }

    /// <summary>Applies <paramref name="place"/> to <paramref name="summon"/> as one undo step.</summary>
    private static void PlaceProp(TimelineEditor current, TimelineEvent summon, TimelinePropPlace place)
    {
        var settled = PropPlaceEditor.Settled(place, TimelinePropPlaces.CurrentState(current.Document, summon));
        if (Equals(summon.Place, settled))
            return;
        current.BeginFieldEdit();
        current.Replace(summon with { Place = settled });
        current.EndFieldEdit();
    }
}
