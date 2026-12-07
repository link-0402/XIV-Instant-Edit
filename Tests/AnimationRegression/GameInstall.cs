using System.Text.Json.Nodes;

/// <summary>Where the checks that read vanilla files find the installed game: the folder XIVLauncher says it is in.</summary>
internal static class GameInstall
{
    /// <summary>The game's sqpack folder; empty without an install, so <see cref="Directory.Exists(string)"/> says there is none.</summary>
    public static string Sqpack { get; } = Find() ?? "";

    private static string? Find()
    {
        try
        {
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "launcherConfigV3.json");
            if (!File.Exists(config))
                return null;
            var game = JsonNode.Parse(File.ReadAllText(config))?["GamePath"]?.GetValue<string>();
            var sqpack = game is null ? null : Path.Combine(game, "game", "sqpack");
            return sqpack is not null && Directory.Exists(sqpack) ? sqpack : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
