using System.Collections.Immutable;
using System.Text.Json.Serialization;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>Where a <see cref="MotionReplacement"/> came from. Kept edits store the number: never reorder.</summary>
internal enum ReplacementKind : byte
{
    /// <summary>Motion from Blender.</summary>
    Blender,
    /// <summary>A still pose, a face's neutral face or hold, or the wind-up.</summary>
    Still,
    /// <summary>The motion before it mirrored left to right (Mirror animation).</summary>
    Mirrored = 3,
    /// <summary>The timeline as it played with another animation after it (Append in the animation list).</summary>
    Appended = 4,
}

/// <summary>
/// A motion in place of the clip's own: one brought in from Blender (Motion from Blender) or a still
/// pose the clip starts from scratch with. It holds the clip's PAP with only this clip's motion replaced,
/// its binding's fingerprint, its hash and the motion's length in frames. From Blender, the action and
/// armature it was read from and what Blender changed (<see cref="Report"/>); for a still pose,
/// <see cref="Report"/> is null and <see cref="Action"/> names the frame it was held from; appended,
/// <see cref="Action"/> names the animations in their order. A timeline document holds it, so undo swaps
/// it back; the window makes it the clip's base motion.
/// </summary>
internal sealed record MotionReplacement(byte[] Pap, string Fingerprint, string Hash, int Frames, string Action, string Armature,
    BlenderMotionReport? Report, ReplacementKind Kind)
{
    /// <summary>
    /// Where it came from. Kept edits from before kinds load without one, as <see cref="ReplacementKind.Blender"/>:
    /// without Blender's report that was a still pose.
    /// </summary>
    public ReplacementKind Kind { get; init; } = Kind == ReplacementKind.Blender && Report == null ? ReplacementKind.Still : Kind;

    /// <summary>What a mirrored motion mirrors, where turning Mirror animation off goes back to; null for the clip's own, and for every other kind.</summary>
    public MotionReplacement? Before { get; init; }

    /// <summary>The props moved to a mirrored motion's other side, by their summon's key, each with the place it had before; null for none.</summary>
    public ImmutableDictionary<string, TimelinePropPlace?>? Places { get; init; }

    /// <summary>Where the motion came from, mirrored or not: null for the clip's own motion mirrored.</summary>
    [JsonIgnore]
    public MotionReplacement? Origin => Kind == ReplacementKind.Mirrored ? Before : this;

    /// <summary>Whether this is a still pose rather than a moving one.</summary>
    public bool Still => Origin?.Kind == ReplacementKind.Still;
}
