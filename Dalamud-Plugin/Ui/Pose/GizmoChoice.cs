namespace InstantEdit.Ui.Pose;

/// <summary>
/// The Bones window's gizmo row as <see cref="InstantEdit.Ui.TimelineWindowViews.Gizmo"/> works it out: whether the IK box shows set
/// and can be clicked, its tip, and whether the gizmo on the character drags the bone (with IK, where it can) rather than moving it.
/// </summary>
internal readonly record struct GizmoChoice(bool Ik, bool IkEnabled, bool Drags, string IkTip);
