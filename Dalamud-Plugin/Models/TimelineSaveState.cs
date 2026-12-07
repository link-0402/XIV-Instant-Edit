using System.Collections.Immutable;
using System.Numerics;

namespace InstantEdit.Models;

/// <summary>
/// One actor of a save state: you (no <paramref name="Preset"/>) or a Partner, with its spot and facing relative to your
/// GPose actor, the game animation it plays (0 for none), its open clip with the unsaved edits, if any, and the upper body
/// or additive emote it plays over the base (0 for none; files from before it read 0).
/// </summary>
internal sealed record SaveStateActor(Guid? Preset, string Name, Vector3 Offset, float Yaw, ushort Timeline, TimelineAutosave? Clip, ushort Overlay = 0);

/// <summary>The Timeline scene as a file: its actors and the shared playhead.</summary>
internal sealed record TimelineSaveState(int Format, DateTime SavedUtc, float PlayheadSeconds, ImmutableArray<SaveStateActor> Actors)
{
    public const int CurrentFormat = 1;
}
