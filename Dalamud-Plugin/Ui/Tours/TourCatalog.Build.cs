using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string BuildKey = "build";
    private const string BuildTitle = "Build a mod from your files";

    /// <summary>
    /// Tour 5, the Mod Browser's build window: opened from its tile, its three panes, a game item added, the set-up, the name, then
    /// Build mod. A build only makes a new mod's folder: it refuses one that exists, so it never writes into another mod. The tour
    /// never adds to a draft that holds items: its steps in the build window wait behind a gate until Start over emptied the draft. When Build
    /// mod can't run, the tour says why and finishes without building.
    /// </summary>
    private static TourDefinition BuildMod(TourSeams s)
    {
        // The tour's item went into the draft; the name it offered; the successful builds before its Build step; its build worked.
        var added = false;
        string? name = null;
        var builds = int.MaxValue;
        var built = false;
        var prepare = ShowMain(s, MainTab.ModBrowser);
        var openFirst = Lost("Open Build a new mod in the Mod Browser.", LibBuildTile, prepare);
        var openDraft = new TourLost("Open your draft with Continue building.", LibBuildTile, prepare);
        bool EmptyDraft() => s.BuildItems() == 0 || added;
        // The indexes of opening the draft that holds items, the gate, "Add from game" and "Pick an item".
        const int draftStep = 1;
        const int gateStep = 2;
        const int addStep = 7;
        const int pickStep = 8;
        return new(BuildKey, BuildTitle, TourIcon.Hammer, 3, TourNeeds.None,
        [
            new(MainTabModBrowser, "Mod Browser", "Your mods, and new ones you build.")
            {
                Prepare = prepare,
            },
            // These two only while the draft holds items and the tour added none of them (Back after its item went in): the tour adds
            // only to an empty draft, which Start over makes; a build keeps its items. Skip can't pass them.
            new(LibBuildTile, "Your draft first", "You have a draft already, and this tour needs an empty one. Open it.", TourStepKind.YourTurn)
            {
                Extra = true,
                NoSkip = true,
                YourTurnLabel = "Press Continue building",
                Prepare = prepare,
                SkipIf = () => EmptyDraft() || s.BuildOpen(),
                Arm = () => s.BuildOpen,
            },
            new(BuildStartOver, "Empty your draft", "Press Start over to empty it. Undo brings it back. To keep it, close the tour.", TourStepKind.Gate)
            {
                Extra = true,
                NoSkip = true,
                Arm = () => EmptyDraft,
                Lost = () => s.BuildOpen() ? null : openDraft,
                Waiting = "Waiting for an empty draft",
                Met = "Your draft is empty",
            },
            new(LibBuildTile, "Build a new mod", "Make a mod from your own files.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Open it",
                Prepare = prepare,
                SkipIf = s.BuildOpen,
                Arm = () => s.BuildOpen,
            },
            new(BuildLeft, "Contents", "Your new mod and everything in it.")
            {
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                Lost = openFirst,
            },
            new(BuildCanvas, "Views", "The view you pick above shows here.")
            {
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                Lost = openFirst,
            },
            new(BuildInspector, "Details", "Settings for what you picked.")
            {
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                Lost = openFirst,
            },
            new(BuildAddFromGame, "Add from game", "Start from a game item.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Press it",
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                Arm = () => s.BuildBrowsing,
                Lost = openFirst,
            },
            new(BuildBrowseTile, "Pick an item", "Search for the item your files replace and press its +. To try it out, add this one.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Press + on an item",
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                Arm = () => () =>
                {
                    if (s.BuildItems() == 0)
                        return false;
                    added = true;
                    return true;
                },
                Lost = Lost("Find an item in Add from game.", BuildAddFromGame),
            },
            new(BuildCanvas, "Set-up", "Drop your model and textures on these boxes. Build mod works once an item has files.")
            {
                Window = s.BuildOpen,
                Prepare = () =>
                {
                    s.OpenBuild();
                    s.ShowBuildSetUp();
                },
                Lost = openFirst,
            },
            // Puts the tour's name in while the draft has none of its own.
            new(BuildName, "Name", "The name of your new mod.")
            {
                Window = s.BuildOpen,
                Prepare = () =>
                {
                    s.OpenBuild();
                    s.ShowBuildOverview();
                },
                Arm = () =>
                {
                    name ??= NewModName(BuildTitle, s.Now());
                    var current = s.BuildModName();
                    var next = Prefill(current, s.BuildDefaultModName(), name);
                    if (!string.Equals(next, current, StringComparison.Ordinal))
                        s.SetBuildModName(next);
                    return () => false;
                },
                Lost = openFirst,
            },
            // Passed when Build mod can't run (not while it runs): the next step says why. Only a build that worked after the step began counts.
            new(BuildButton, "Build mod", "Writes a new mod. It never changes your other mods.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Build mod",
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                SkipIf = () => !s.BuildRunning() && s.BuildsSucceeded() <= builds && s.BuildBlocked() is not null,
                Arm = () =>
                {
                    builds = s.BuildsSucceeded();
                    return () =>
                    {
                        if (s.BuildsSucceeded() <= builds)
                            return false;
                        built = true;
                        return true;
                    };
                },
                Lost = openFirst,
            },
            // In place of the build: why Build mod can't run. The tour finishes here.
            new(BuildButton, "Not ready to build", "Build mod can't run yet.")
            {
                Extra = true,
                Window = s.BuildOpen,
                Prepare = s.OpenBuild,
                SkipIf = () => built || s.BuildBlocked() is null,
                Warning = s.BuildBlocked,
            },
            new(null, "Done", "Your new mod is built. Enable it in Penumbra to wear it.")
            {
                SkipIf = () => !built,
            },
        ])
        {
            Started = () =>
            {
                added = false;
                name = null;
                builds = int.MaxValue;
                built = false;
            },
            // A draft that holds items the tour didn't add goes back behind the gate; with the tour's item gone, back to adding one.
            ResumeAt = index =>
            {
                if (index > gateStep && !EmptyDraft())
                    return draftStep;
                if (index > pickStep && s.BuildItems() == 0)
                {
                    added = false;
                    return addStep;
                }
                return index;
            },
        };
    }
}
