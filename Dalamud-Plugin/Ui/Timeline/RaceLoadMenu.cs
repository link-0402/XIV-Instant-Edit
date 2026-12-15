using System.Collections.Immutable;
using InstantEdit.Services.Animations;
using InstantEdit.Studio.Models;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What an actor's Load as different race menu needs: the actor's race (801 for c0801; null while unknown), the race chosen (null for its own)
/// and whether a pick can apply now (no read or save runs).
/// </summary>
internal readonly record struct RaceLoadState(ushort? Actor, ushort? Chosen, bool Enabled);

/// <summary>One row of the menu: the race it loads as (null for the actor's own), its label and whether it is the one chosen.</summary>
internal readonly record struct RaceLoadEntry(ushort? Race, string Label, bool Checked);

/// <summary>
/// The actor list's Load as different race submenu: Own race, then each race the actor can load its body clips as, the chosen one checked.
/// No ImGui or Dalamud dependencies.
/// </summary>
internal static class RaceLoadMenu
{
    /// <summary>The submenu's name in the actor's right-click menu.</summary>
    public const string Title = "Load as different race";

    /// <summary>The row that reads the actor's own files.</summary>
    public const string Own = "Own race";

    /// <summary>The rows for <paramref name="state"/>: Own race first, checked when no race is chosen, then the races by name (see <see cref="RaceLoads.Choices"/>).</summary>
    public static ImmutableArray<RaceLoadEntry> Entries(RaceLoadState state) =>
    [
        new(null, Own, state.Chosen == null),
        .. RaceLoads.Choices(state.Actor).Select(race => new RaceLoadEntry(race, RaceInfo.NameOf(race), state.Chosen == race)),
    ];
}
