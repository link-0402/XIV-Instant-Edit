using System.Numerics;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Pose;

/// <summary>
/// The math between a prop's attach bone, its <see cref="AtchEntry"/> + <see cref="TimelinePropPlace"/> deltas,
/// and the ImGuizmo matrix in character model space. Pure math, free of ImGui and the game.
/// </summary>
internal static class PropPlaceGizmo
{
    private const float Degrees = 180f / MathF.PI;
    private const float Radians = MathF.PI / 180f;

    /// <summary>An attach rotation in radians as a quaternion (X, then Y, then Z, matching <see cref="MotionAngles"/>).</summary>
    public static Quaternion FromRadians(Vector3 radians) => MotionAngles.FromEuler(radians * Degrees);

    /// <summary>The radians <see cref="FromRadians"/> builds <paramref name="rotation"/> from.</summary>
    public static Vector3 ToRadians(Quaternion rotation) => MotionAngles.ToEuler(rotation) * Radians;

    /// <summary>The prop's gizmo matrix in character model space, on its attach bone.</summary>
    public static Matrix4x4 Matrix(Vector3 bonePos, Quaternion boneRot, AtchEntry from, TimelinePropPlace place)
    {
        boneRot = Quaternion.Normalize(boneRot);
        var pos = bonePos + Vector3.Transform(from.Offset + place.Move, boneRot);
        var rot = Quaternion.Normalize(boneRot * FromRadians(from.Rotation + place.Turn));
        return PoseGizmo.Bone(pos, rot);
    }

    /// <summary>
    /// The updated <see cref="TimelinePropPlace.Move"/> after translating the gizmo from <paramref name="before"/>
    /// to <paramref name="after"/> in character model space, clamped to <see cref="TimelineEffectEdit.MaxMove"/>.
    /// </summary>
    public static Vector3 Moved(Quaternion boneRot, TimelinePropPlace place, Matrix4x4 before, Matrix4x4 after)
    {
        var deltaModel = PoseGizmo.Delta(before, after).Move;
        var deltaLocal = Vector3.Transform(deltaModel, Quaternion.Inverse(Quaternion.Normalize(boneRot)));
        return Vector3.Clamp(place.Move + deltaLocal, new Vector3(-TimelineEffectEdit.MaxMove), new Vector3(TimelineEffectEdit.MaxMove));
    }

    /// <summary>
    /// The updated <see cref="TimelinePropPlace.Turn"/> (radians) after rotating the gizmo to <paramref name="after"/>
    /// in character model space, wrapped to (-pi, pi] and clamped to <see cref="TimelineEffectEdit.MaxTurn"/>.
    /// </summary>
    public static Vector3 Turned(Quaternion boneRot, AtchEntry from, Matrix4x4 after)
    {
        var worldRot = PoseGizmo.Rotation(after);
        var localRot = Quaternion.Normalize(Quaternion.Inverse(Quaternion.Normalize(boneRot)) * worldRot);
        var turn = MotionAngles.Wrap((ToRadians(localRot) - from.Rotation) * Degrees) * Radians;
        return Vector3.Clamp(turn, new Vector3(-TimelineEffectEdit.MaxTurn), new Vector3(TimelineEffectEdit.MaxTurn));
    }
}
