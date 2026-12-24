using System.Collections.Immutable;
using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// What a Turn with IK keeps from one frame to the next: the swing and the turn <see cref="TurnSolver"/> goes on from, and what the
/// editor keyed for it. One per gizmo or ball turn.
/// </summary>
internal sealed class TurnIkState : Ape.Posing.TurnIkState
{
    /// <summary>The bones any frame of this turn keyed, so a frame that no longer turns one keys it back.</summary>
    public HashSet<int> Keyed { get; } = [];

    /// <summary>What a hip turn holds (<see cref="HipSolver.Turn"/>), found on its first frame; null before it.</summary>
    public ImmutableArray<HipAnchor>? Anchors { get; set; }

    /// <summary>The back base's move (model space) a hip turn has keyed so far, so each frame keys only the step since.</summary>
    public Vector3 BackMove { get; set; }
}

/// <summary>
/// Where a gizmo or ball turn began, so each of its frames solves from there: the pose the layers through the edited one gave, the
/// whole turn since (character space) and what Turn with IK carries. A step outside a drag (a wheel notch), or on another layer, frame
/// or skeleton, starts over from the pose it's given.
/// </summary>
internal sealed class TurnStart
{
    private bool dragging;
    private string? layerKey;
    private int frame;

    /// <summary>The pose the turn began on; null before the first step.</summary>
    public MotionTransform[]? From { get; private set; }

    /// <summary>The whole turn since it began.</summary>
    public Quaternion Turn { get; private set; } = Quaternion.Identity;

    public TurnIkState Ik { get; private set; } = new();

    /// <summary>A drag starts: its steps add up until <see cref="End"/>.</summary>
    public void Begin()
    {
        Reset();
        dragging = true;
    }

    public void End()
    {
        Reset();
        dragging = false;
    }

    /// <summary>Adds <paramref name="turn"/> (this frame's) to the turn, starting over from <paramref name="through"/> when the turn can't go on; returns <see cref="From"/>.</summary>
    public MotionTransform[] Step(string layerKey, int frame, ReadOnlySpan<MotionTransform> through, Quaternion turn)
    {
        if (!dragging || From is not { } from || from.Length != through.Length || this.layerKey != layerKey || this.frame != frame)
        {
            Reset();
            From = through.ToArray();
            this.layerKey = layerKey;
            this.frame = frame;
        }
        Turn = Quaternion.Normalize(turn * Turn);
        return From!;
    }

    private void Reset()
    {
        From = null;
        Turn = Quaternion.Identity;
        Ik = new();
        layerKey = null;
    }
}
