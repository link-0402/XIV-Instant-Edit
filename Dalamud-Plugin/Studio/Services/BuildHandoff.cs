namespace InstantEdit.Studio.Services;

internal enum BuildHandoffAction { StayOnBuild, OpenLive }

/// <summary>
/// Whether a finished build hands off from the builder to the new mod's own window. Only a clean build does:
/// nothing failed or was skipped, Penumbra registered the mod, its folder is there and the modpack was not
/// changed while the build ran (that change is not in the mod, and clearing the modpack would lose it).
/// Anything else stays on the Build tab with its report and keeps the set-up.
/// </summary>
internal static class BuildHandoff
{
    public static BuildHandoffAction Decide(BuildReport report, bool folderExists, bool draftUnchanged = true)
        => report.Succeeded && report.Skipped == 0 && report.RegisteredWithPenumbra && folderExists && draftUnchanged
            ? BuildHandoffAction.OpenLive
            : BuildHandoffAction.StayOnBuild;
}