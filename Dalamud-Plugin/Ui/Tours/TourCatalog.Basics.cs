using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string BasicsKey = "basics";

    /// <summary> Tour 1, the main window: On Screen's files and their sources, filters, a row's menu, the dots and History. Only points. </summary>
    private static TourDefinition Basics(TourSeams s)
    {
        var ticked = false;
        var listLost = new TourLost("Open the menu of a texture row in this list.", OnScreenList);
        var chipsLost = new TourLost("Pick Textures to list your textures.", OnScreenChips);
        // All draws texture rows inside collapsed models, where nothing marks the target: list textures again.
        void ListTextures()
        {
            if (!s.TexturesPicked())
                s.ShowOnly(ResourceKinds.Texture);
        }
        return new(BasicsKey, "Find what you're wearing", TourIcon.Eye, 2, TourNeeds.None,
        [
            PenumbraGate(s, MainTab.OnScreen),
            new(MainTabOnScreen, "On Screen", "The modded files on your character, and the mod each comes from.")
            {
                Prepare = ShowMain(s, MainTab.OnScreen),
            },
            new(OnScreenSourceColumn, "Source", "The mod each file comes from. The game's own files say Game data and show with Include vanilla."),
            new(OnScreenChips, "Filter by type", "List only one kind of file. Click Textures.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Pick Textures",
                Arm = () => s.TexturesPicked,
            },
            // Only when your character shows no texture row.
            VanillaStep(s, OnScreenRowMore, () => ticked = true, ListTextures),
            new(OnScreenRowMore, "More actions", "Every row has a menu with all its actions.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Open the menu",
                Prepare = ListTextures,
                Arm = () => s.TextureMenuOpen,
                Lost = () => s.TexturesPicked() ? listLost : chipsLost,
            },
            new(OnScreenEditHere, "Edit here", "This paints a texture right in game. Don't press it now: click outside the menu to go on.", TourStepKind.Pointer)
            {
                InPopup = true,
                Arm = () => () => !s.TextureMenuOpen(),
            },
            new(MainDots, "Connections", "Green means Penumbra and Blender are ready."),
            new(MainTabHistory, "History", "Changes saved into your mods are listed here, each with an Undo."),
        ])
        {
            Started = () => ticked = false,
            TickedVanilla = () => ticked,
        };
    }
}
