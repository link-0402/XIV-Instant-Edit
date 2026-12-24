using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string BlenderKey = "blender";

    /// <summary>
    /// Tour 3, a model edited in Blender: the model of your best shown gear (<see cref="TourPicks"/>) sent with the pencil, edited and
    /// exported in Blender, then back in game. A Game data model's first export makes a new mod, whose row's Source then names it; a
    /// modded model's Quick Export writes into its mod, which History lists. The tour goes on only once such an export landed.
    /// </summary>
    private static TourDefinition Blender(TourSeams s)
    {
        var prepare = ShowOnScreen(s, ResourceKinds.Model);
        var ticked = false;
        return new(BlenderKey, "Edit a model in Blender", TourIcon.Cube, 4, TourNeeds.Blender,
        [
            new(MainDotBlender, "Start Blender", "Open Blender with the add-on enabled. The tour goes on once it's connected.", TourStepKind.Gate)
            {
                NoSkip = true,
                Extra = true,
                Prepare = prepare,
                Arm = () => s.BlenderOnline,
                Waiting = "Waiting for Blender",
                Met = "Blender is connected",
            },
            // Only when On Screen shows no model of your gear: Include vanilla lists the game's own.
            VanillaStep(s, OnScreenRowPencilPick, () => ticked = true, prepare),
            new(OnScreenRowPencilPick, "Send a model", "The pencil sends this model to Blender.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                YourTurnLabel = "Press the pencil",
                Prepare = prepare,
                Arm = () =>
                {
                    var sent = s.ModelsSent();
                    return () => s.ModelsSent() > sent;
                },
                Lost = RowLost(s, "model"),
            },
            // In place of the next step for a modded model: its export goes back into its mod.
            new(null, "In Blender", "Press N, open the IE - Instant Edit tab, change the model, then press Quick Export.", TourStepKind.Pointer)
            {
                NoSkip = true,
                Extra = true,
                SkipIf = s.LastSentWasGame,
                Arm = () =>
                {
                    var exports = s.ModExports();
                    return () => s.ModExports() > exports;
                },
            },
            new(null, "In Blender", "Press N, open the IE - Instant Edit tab, change the model, then press Create Penumbra Mod and name the mod.", TourStepKind.Pointer)
            {
                NoSkip = true,
                SkipIf = () => !s.LastSentWasGame(),
                Arm = () =>
                {
                    var exports = s.NewModExports();
                    return () => s.NewModExports() > exports;
                },
            },
            // In place of the next step for a modded model: History lists its export. A new mod's export has no row there.
            new(MainTabHistory, "History", "Your export went into its mod. Undo it here.")
            {
                Extra = true,
                Prepare = ShowMain(s, MainTab.TextureEdits),
                SkipIf = s.LastSentWasGame,
            },
            new(OnScreenRowSource, "Back in game", "The model now comes from your new mod.")
            {
                Prepare = () =>
                {
                    prepare();
                    s.PointAtSource(s.LastSentGamePath());
                },
                SkipIf = () => !s.LastSentWasGame(),
                Lost = Lost("Its row's Source now names your new mod.", OnScreenList),
            },
        ])
        {
            Started = () => ticked = false,
            TickedVanilla = () => ticked,
        };
    }
}
