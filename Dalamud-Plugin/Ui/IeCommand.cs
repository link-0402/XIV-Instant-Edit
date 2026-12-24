namespace InstantEdit.Ui;

/// <summary>What a word after /ie does. Dalamud-free: the plugin runs it.</summary>
internal enum IeAction
{
    Toggle,
    OnScreen,
    Mods,
    Build,
    Textures,
    GameFiles,
    QuickActions,
    Timeline,
    Physics,
    Camera,
    Tours,
    Changes,
    Settings,
    Refresh,
}

/// <summary>The words /ie takes, in the order the help lists them.</summary>
internal static class IeCommand
{
    private static readonly (string Word, IeAction Action)[] Words =
    [
        ("screen", IeAction.OnScreen),
        ("mods", IeAction.Mods),
        ("build", IeAction.Build),
        ("textures", IeAction.Textures),
        ("game", IeAction.GameFiles),
        ("quick", IeAction.QuickActions),
        ("timeline", IeAction.Timeline),
        ("physics", IeAction.Physics),
        ("tour", IeAction.Tours),
        ("changes", IeAction.Changes),
        ("settings", IeAction.Settings),
        ("refresh", IeAction.Refresh),
        ("cam", IeAction.Camera),
    ];

    /// <summary>The action <paramref name="args"/> asks for: the main window without a word, null for a word /ie doesn't know.</summary>
    public static IeAction? Parse(string args)
    {
        var word = args.Trim();
        if (word.Length == 0)
            return IeAction.Toggle;
        foreach (var (known, action) in Words)
            if (word.Equals(known, StringComparison.OrdinalIgnoreCase))
                return action;
        return null;
    }

    /// <summary>The answer to a word /ie doesn't know.</summary>
    public static string Unknown(string args) => $"/ie {args.Trim()} isn't a command. Use one of: {string.Join(", ", Words.Select(entry => entry.Word))}.";

    /// <summary>The command's line in Dalamud's plugin installer.</summary>
    public const string Help = "Opens the XIV Instant Edit window. /ie screen, mods, build, textures, game, quick, timeline, physics, tour, changes or settings opens that part; " +
                               "/ie refresh updates the On Screen list; /ie cam flies the camera (Escape stops it).";
}
