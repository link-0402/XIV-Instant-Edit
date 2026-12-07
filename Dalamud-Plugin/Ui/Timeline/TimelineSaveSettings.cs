using InstantEdit.Models;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Save to, the new mod's name and All races, one for the whole Timeline window: every workspace's save row shows and
/// changes the same ones. Fields, as the mod name field edits <see cref="ModName"/> in place.
/// </summary>
internal sealed class TimelineSaveSettings
{
    public AnimationDestination Destination = AnimationDestination.NewMod;
    public string ModName = string.Empty;
    public bool AllRaces;
}
