using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string QuickKey = "quick";

    /// <summary>
    /// Tour 6, Quick Actions: the two groups, a card's bin and the + that brings it back. Only points, and never
    /// asks for a card button that writes files (Optimise now, Restore originals, Fix offset and the rest).
    /// </summary>
    private static TourDefinition Quick(TourSeams s) => new(QuickKey, "One-click fixes", TourIcon.Bolt, 1, TourNeeds.None,
    [
        new(MainTabQuick, "Quick Actions", "Fixes for your character, one card each.")
        {
            Prepare = ShowMain(s, MainTab.QuickActions),
        },
        new(QuickGroupAuto, "Automatic", "These run by themselves while they're on.")
        {
            SkipIf = () => !s.QuickGroupShown(true),
        },
        new(QuickGroupOnce, "One-time", "These run when you press their button.")
        {
            SkipIf = () => !s.QuickGroupShown(false),
        },
        new(QuickCardTrash, "Remove a card", "The bin hides a card and turns it off.")
        {
            SkipIf = () => !s.QuickGroupShown(true) && !s.QuickGroupShown(false),
        },
        new(QuickAdd, "Add it back", "Hidden cards come back from here."),
    ]);
}
