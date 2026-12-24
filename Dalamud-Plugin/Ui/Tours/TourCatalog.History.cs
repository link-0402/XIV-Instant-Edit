using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string HistoryKey = "history";

    /// <summary>
    /// Tour 7, the History tab: the list, a save and its Undo, then the open texture sessions. Only points, Undo included. With no save
    /// to undo, one step says where saves show up in place of the row and its Undo.
    /// </summary>
    private static TourDefinition History(TourSeams s) => new(HistoryKey, "Undo a save", TourIcon.History, 1, TourNeeds.None,
    [
        new(MainTabHistory, "History", "Changes saved into your mods are listed here.")
        {
            Prepare = ShowMain(s, MainTab.TextureEdits),
        },
        new(HistoryListArea, "Saves", "Newest first, one row per save."),
        // In place of the next two steps, so it isn't counted in n of N.
        new(HistoryListArea, "Nothing to undo", "Saves you can undo show up here.")
        {
            Extra = true,
            SkipIf = () => s.HistoryHasRows(),
        },
        new(HistoryFirstRow, "One save", "What was saved and where.")
        {
            SkipIf = () => !s.HistoryHasRows(),
        },
        new(HistoryRowUndo, "Undo", "Puts the files back as they were.")
        {
            SkipIf = () => !s.HistoryHasRows(),
        },
        new(HistorySessions, "Open sessions", "Textures you're still editing.")
        {
            SkipIf = () => !s.TextureSessionsAny(),
        },
    ]);
}
