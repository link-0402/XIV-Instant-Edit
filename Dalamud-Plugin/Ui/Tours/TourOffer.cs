namespace InstantEdit.Ui.Tours;

/// <summary> Which tours card the main window shows. </summary>
internal enum TourOfferKind
{
    None,
    /// <summary> Right after first-time setup: "You're set up". </summary>
    SetUp,
    /// <summary> Once for users who set up before tours existed: "New: tours". </summary>
    NewTours,
}

/// <summary> When the tours card and the changelog show by themselves. Dalamud-free. </summary>
internal static class TourOffer
{
    /// <summary> At load: users set up before tours existed get the card once. </summary>
    public static TourOfferKind AtLoad(bool setupCompleted, bool offered)
        => setupCompleted && !offered ? TourOfferKind.NewTours : TourOfferKind.None;

    /// <summary> When first-time setup finishes, unless the card was answered before. </summary>
    public static TourOfferKind AfterSetup(bool offered) => offered ? TourOfferKind.None : TourOfferKind.SetUp;

    /// <summary> The changelog opens at load for a new version, but never over first-time setup. </summary>
    public static bool ChangelogOpensAtLoad(bool setupCompleted, string? lastSeenVersion, string currentVersion)
        => setupCompleted && ChangelogCatalog.ShouldAutoOpen(lastSeenVersion, currentVersion);
}
