using System.Text.RegularExpressions;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// House rules checked over the plugin's source, so a break fails here instead of waiting for a review. A rule with files
/// listed was already broken there when it was written: those stay allowed, a new file isn't. Take a file off its list once it
/// no longer needs it.
/// </summary>
internal static class HouseRuleScenarios
{
    /// <param name="Name">What the rule asks for.</param>
    /// <param name="Broken">A line that breaks it.</param>
    /// <param name="Allowed">Files that may, relative to Dalamud-Plugin, with forward slashes.</param>
    private sealed record Rule(string Name, Regex Broken, params string[] Allowed);

    private static readonly Rule[] Rules =
    [
        // ImageSharp 3.1 has open advisories in formats the plugin never reads; a decoder of ours names the ones it does.
        new("images are read through a decoder that limits the formats (StudioImages.Decoder)",
            new Regex(@"\bImage\.(Load|Identify|DetectFormat)(Async)?(<[^>]+>)?\((?!StudioImages\.Decoder|InstantEdit\.Studio\.Services\.StudioImages\.Decoder|SmallImages)")),
        // LinkUi's Theme, ComboWheel and Ui collide with the plugin's own names.
        new("LinkUi is reached through the aliases in LinkUiAliases.cs, never \"using LinkUi;\"",
            new Regex(@"^\s*(global\s+)?using\s+LinkUi\s*;"),
            "Ui/ItemEffects/ItemEffectsWindow.cs"),
        // An exception in one ends the game.
        new("no async void", new Regex(@"\basync\s+void\b")),
        // In GPose key presses don't always reach ImGui.
        new("shortcuts go through ShortcutKeys, not ImGui.IsKeyPressed",
            new Regex(@"\bImGui\.IsKeyPressed\("),
            "Ui/Timeline/ShortcutKeys.cs", "Ui/Timeline/TimelineCanvas.cs", "Ui/Material/MaterialWindow.cs", "Ui/PhysicsWindow.cs",
            "Studio/Windows/Build/PackContents.cs", "Studio/Windows/Nodes/NodeCanvas.cs", "Studio/Windows/PackageImportWindow.cs",
            "Studio/Windows/UI/DyeableFitPopup.cs", "Studio/Windows/UI/Confirm.cs"),
        // ImGui's own unticked box barely shows on our windows.
        new("checkboxes are Lu.Checkbox, which outlines the box", new Regex(@"\bImGui\.Checkbox\(")),
    ];

    public static void Run()
    {
        var root = Path.Combine(ResultCodeScenarios.RepositoryRoot(), "Dalamud-Plugin");
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: path, Name: Path.GetRelativePath(root, path).Replace('\\', '/')))
            .Where(file => !file.Name.StartsWith("bin/", StringComparison.Ordinal) && !file.Name.StartsWith("obj/", StringComparison.Ordinal))
            .Select(file => (file.Name, Lines: File.ReadAllLines(file.Path))).ToList();
        Require(files.Count > 100, "house rules: the plugin's source was found");
        foreach (var rule in Rules)
        {
            var broken = Broken(rule, files);
            Require(broken.Count == 0, $"house rule: {rule.Name}" + (broken.Count == 0 ? "" : ": " + string.Join("; ", broken)));
        }

        // The changelog opens by version: a release without its own entry would show the last one's.
        Require(InstantEdit.Ui.ChangelogCatalog.Releases[0].Version == InstantEdit.Ui.ChangelogCatalog.CurrentVersion,
            "house rule: the newest changelog entry is for the current version");

        // The rules catch what they are for.
        Require(Catches(0, "using var a = Image.Load<Rgba32>(path);") && Catches(0, "SixLabors.ImageSharp.Image.Identify(stream)") &&
                !Catches(0, "Image.Load<Rgba32>(StudioImages.Decoder, path)") && !Catches(0, "Image.LoadPixelData<Rgba32>(pixels, 1, 1)"),
            "house rules: an image read without our decoder is caught, raw pixels aren't");
        Require(Catches(1, "using LinkUi;") && !Catches(1, "global using Lu = LinkUi.Ui;"), "house rules: the LinkUi namespace is caught, an alias isn't");
        Require(Catches(2, "private async void Load()") && Catches(3, "if (ImGui.IsKeyPressed(ImGuiKey.Z))") && !Catches(3, "// ImGui.IsKeyPressed(key) misses keys in GPose"),
            "house rules: async void and direct key presses are caught, a comment isn't");
        Require(Catches(4, "if (ImGui.Checkbox(\"On\", ref on))") && !Catches(4, "if (Lu.Checkbox(\"On\", ref on))"),
            "house rules: ImGui's plain checkbox is caught, the outlined one isn't");
    }

    private static bool Catches(int rule, string line) => Broken(Rules[rule], [("Example.cs", [line])]).Count == 1;

    private static List<string> Broken(Rule rule, IEnumerable<(string Name, string[] Lines)> files)
        => [.. files.Where(file => !rule.Allowed.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
            .SelectMany(file => file.Lines.Select((line, at) => (Line: line, At: at + 1))
                .Where(entry => !entry.Line.TrimStart().StartsWith("//", StringComparison.Ordinal) && rule.Broken.IsMatch(entry.Line))
                .Select(entry => $"{file.Name}:{entry.At}"))];
}
