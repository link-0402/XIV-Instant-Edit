using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Unified mod builder, step 1: only a clean build (nothing failed or skipped, registered with Penumbra,
/// folder present) hands off from the builder to the new mod's window; anything else stays on the Build tab.
/// </summary>
internal static class BuildHandoffScenarios
{
    public static void Run()
    {
        Require(BuildHandoff.Decide(Clean(), true) == BuildHandoffAction.OpenLive,
            "a clean, registered build with its folder opens the mod window");

        var unchanged = Clean();
        unchanged.AddModResult = PenumbraApiEc.NothingChanged;
        Require(BuildHandoff.Decide(unchanged, true) == BuildHandoffAction.OpenLive,
            "Penumbra answering NothingChanged still counts as registered");

        var skipped = Clean();
        skipped.Add(BuildOutcome.Skipped, BuildCategory.Model, "Ring Mod model", "chara/accessory/a0001/model/c0101a0001_rir.mdl", "no local file set");
        Require(BuildHandoff.Decide(skipped, true) == BuildHandoffAction.StayOnBuild,
            "a build that skipped something stays on the Build tab");

        var failed = Clean();
        failed.Add(BuildOutcome.Failed, BuildCategory.Texture, "Ring Mod texture", null, "conversion failed");
        Require(BuildHandoff.Decide(failed, true) == BuildHandoffAction.StayOnBuild,
            "a build with a failed file stays on the Build tab");

        var fatal = Clean();
        fatal.FatalError = "x";
        Require(BuildHandoff.Decide(fatal, true) == BuildHandoffAction.StayOnBuild,
            "a build with a fatal error stays on the Build tab");

        var cancelled = Clean();
        cancelled.Cancelled = true;
        Require(BuildHandoff.Decide(cancelled, true) == BuildHandoffAction.StayOnBuild,
            "a cancelled build stays on the Build tab");

        var unregistered = Clean();
        unregistered.AddModResult = null;
        Require(BuildHandoff.Decide(unregistered, true) == BuildHandoffAction.StayOnBuild,
            "a build Penumbra never answered for stays on the Build tab");

        var missing = Clean();
        missing.AddModResult = PenumbraApiEc.ModMissing;
        Require(BuildHandoff.Decide(missing, true) == BuildHandoffAction.StayOnBuild,
            "a build Penumbra could not find stays on the Build tab");

        Require(BuildHandoff.Decide(Clean(), false) == BuildHandoffAction.StayOnBuild,
            "a clean build whose folder is gone stays on the Build tab");

        Require(BuildHandoff.Decide(Clean(), true, draftUnchanged: false) == BuildHandoffAction.StayOnBuild,
            "a clean build whose modpack changed while it ran stays on the Build tab and keeps the change");
    }

    private static BuildReport Clean()
    {
        var report = new BuildReport
        {
            ModName      = "Ring Mod",
            ModPath      = Path.Combine(Path.GetTempPath(), "Ring Mod"),
            ItemsSummary = "1 item",
            AddModResult = PenumbraApiEc.Success,
        };
        report.Add(BuildOutcome.Ok, BuildCategory.Model, "Ring Mod model", "chara/accessory/a0001/model/c0101a0001_rir.mdl");
        report.Add(BuildOutcome.Ok, BuildCategory.Meta, "meta.json");
        return report;
    }
}