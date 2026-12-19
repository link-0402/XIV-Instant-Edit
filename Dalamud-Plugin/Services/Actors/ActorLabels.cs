namespace InstantEdit.Services.Actors;

/// <summary>
/// How the plugin names characters in what it shows, saves and sends: your character is "You" and never its real name,
/// partners go by their preset names, and a character sent to Blender is "Character". Lookups that compare live game names
/// keep the real name in memory only.
/// </summary>
internal static class ActorLabels
{
    public const string You = "You";

    /// <summary>The name a character send gives Blender, which names the send's collection after it.</summary>
    public const string Character = "Character";

    /// <summary><see cref="You"/> for your character (a game object named <paramref name="playerName"/>, such as your GPose copy), else its own name.</summary>
    public static string Label(string name, string? playerName)
        => playerName is { Length: > 0 } && string.Equals(name, playerName, StringComparison.Ordinal) ? You : name;

    /// <summary>The actor starting a sentence: "Your character", or the name.</summary>
    public static string Subject(string label) => label == You ? "Your character" : label;

    /// <summary>The actor inside a sentence: "your character", or the name.</summary>
    public static string Object(string label) => label == You ? "your character" : label;

    /// <summary>The actor's possessive: "Your", or "Name's".</summary>
    public static string Possessive(string label) => label == You ? "Your" : label + "'s";

    /// <summary>A recorded pose by whom it was recorded on, as the Timeline's pose source names it: "Your pose", "Name's pose".</summary>
    public static string PoseName(string label) => $"{Possessive(label)} pose";
}
