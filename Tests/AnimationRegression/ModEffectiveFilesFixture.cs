using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// Which file a Penumbra mod serves for each game path under the user's option settings: the default files,
/// then the picked options of each group, a higher-priority group over a lower one. Written on a temporary mod
/// folder in the plugin's meta.json layout, plus a check against a real mod in a local file when there is one.
/// </summary>
internal static partial class ModEffectiveFilesFixture
{
    /// <summary> The check against a real mod in your library, in an untracked ModEffectiveFilesFixture.Local.cs; skipped without it. </summary>
    static partial void Real(Action<bool, string> check);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> None =
        new Dictionary<string, IReadOnlyList<string>>();

    public static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-effective-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            Layers(check, dir);
            Priority(check, dir);
            Multi(check, dir);
            Combining(check, dir);
            Selection(check, dir);
            Served(check, dir);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        Real(check);
    }

    private static Dictionary<string, IReadOnlyList<string>> Picks(params (string Group, string[] Options)[] picks)
        => picks.ToDictionary(pick => pick.Group, pick => (IReadOnlyList<string>)pick.Options, StringComparer.Ordinal);

    private static JsonObject Files(params (string GamePath, string Relative)[] files)
    {
        var result = new JsonObject();
        foreach (var (gamePath, relative) in files)
            result[gamePath] = relative;
        return result;
    }

    private static JsonObject Option(string name, params (string GamePath, string Relative)[] files)
        => new() { ["Name"] = name, ["Files"] = Files(files) };

    private static JsonObject Group(string name, string type, int priority, params JsonObject[] options)
        => new() { ["Name"] = name, ["Type"] = type, ["Priority"] = priority, ["Options"] = new JsonArray(options) };

    /// <summary>A mod folder with a meta.json holding these files and groups, and the named files written on disk.</summary>
    private static string Mod(string root, string name, JsonObject defaultFiles, IEnumerable<JsonObject> groups, params string[] onDisk)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        foreach (var relative in onDisk)
        {
            var file = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, relative);
        }
        var meta = new JsonObject
        {
            ["FileVersion"] = 4,
            ["Name"] = name,
            ["DefaultData"] = new JsonObject { ["Files"] = defaultFiles },
            ["Groups"] = new JsonArray(groups.Select(group => (JsonNode?)group).ToArray()),
        };
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
        return folder;
    }

    private static string? At(IReadOnlyDictionary<string, string> files, string gamePath, string folder)
        => files.TryGetValue(gamePath, out var path) && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            ? path[folder.Length..].TrimStart('\\', '/').Replace('\\', '/')
            : null;

    private static void Layers(Action<bool, string> check, string dir)
    {
        var folder = Mod(dir, "layers",
            Files(("chara/x/model.mdl", "def/model.mdl"), ("chara/x/tex_d.tex", "def/tex_d.tex"),
                ("Chara\\X\\Mixed.TEX", "def\\mixed.tex"), ("chara/x/gone.tex", "def/gone.tex"),
                ("chara/x/escape.tex", "../outside.tex")),
            [Group("Color", "Single", 1,
                Option("Red", ("chara/x/tex_d.tex", "color/red/tex_d.tex"), ("chara/x/gone.tex", "color/red/gone.tex")),
                Option("Blue", ("chara/x/tex_d.tex", "color/blue/tex_d.tex")))],
            "def/model.mdl", "def/tex_d.tex", "def/mixed.tex", "color/red/tex_d.tex", "color/blue/tex_d.tex");
        File.WriteAllText(Path.Combine(dir, "outside.tex"), "outside");

        var none = ModOptionGroups.EffectiveFiles(folder, None);
        check(none.Count == 3 && At(none, "chara/x/model.mdl", folder) == "def/model.mdl" &&
              At(none, "chara/x/tex_d.tex", folder) == "def/tex_d.tex",
            "effective files with no options are the default mapping, with absolute paths under the mod");
        check(At(none, "chara/x/mixed.tex", folder) == "def/mixed.tex",
            "a game path is lower case with forward slashes however the mod wrote it");
        check(!none.ContainsKey("chara/x/gone.tex") && !none.ContainsKey("chara/x/escape.tex"),
            "a mapping to a missing file, or to a file outside the mod, is skipped");

        var blue = ModOptionGroups.EffectiveFiles(folder, Picks(("Color", ["Blue"])));
        check(At(blue, "chara/x/tex_d.tex", folder) == "color/blue/tex_d.tex" &&
              At(blue, "chara/x/model.mdl", folder) == "def/model.mdl",
            "a Single group's picked option overrides the default mapping of the same game path");
        var red = ModOptionGroups.EffectiveFiles(folder, Picks(("color", ["red"])));
        check(At(red, "chara/x/tex_d.tex", folder) == "color/red/tex_d.tex" && !red.ContainsKey("chara/x/gone.tex"),
            "group and option names match without regard to case, and a picked option's missing file is skipped");
        var unknown = ModOptionGroups.EffectiveFiles(folder, Picks(("Color", ["Green"]), ("Elsewhere", ["Red"])));
        check(unknown.Count == none.Count && At(unknown, "chara/x/tex_d.tex", folder) == "def/tex_d.tex",
            "an unknown group or option changes nothing");
    }

    private static void Priority(Action<bool, string> check, string dir)
    {
        static JsonObject[] Pair(bool highFirst)
        {
            var low = Group("Low", "Single", 1, Option("Pick", ("chara/x/shared.tex", "low/shared.tex")));
            var high = Group("High", "Single", 3, Option("Pick", ("chara/x/shared.tex", "high/shared.tex")));
            return highFirst ? [high, low] : [low, high];
        }
        var picks = Picks(("Low", ["Pick"]), ("High", ["Pick"]));
        foreach (var highFirst in new[] { false, true })
        {
            var folder = Mod(dir, "priority-" + highFirst, Files(), Pair(highFirst), "low/shared.tex", "high/shared.tex");
            var files = ModOptionGroups.EffectiveFiles(folder, picks);
            check(At(files, "chara/x/shared.tex", folder) == "high/shared.tex",
                $"of two groups mapping one path, the higher priority wins ({(highFirst ? "listed first" : "listed second")})");
        }

        var tie = Mod(dir, "tie", Files(), [
            Group("First", "Single", 2, Option("Pick", ("chara/x/shared.tex", "first/shared.tex"))),
            Group("Second", "Single", 2, Option("Pick", ("chara/x/shared.tex", "second/shared.tex")))],
            "first/shared.tex", "second/shared.tex");
        check(At(ModOptionGroups.EffectiveFiles(tie, Picks(("First", ["Pick"]), ("Second", ["Pick"]))),
                  "chara/x/shared.tex", tie) == "second/shared.tex",
            "of two groups of equal priority, the one listed later wins, as in Penumbra");

        var swapped = Mod(dir, "swapped", Files(("chara/x/shared.tex", "def/shared.tex")), [
            Group("Swap", "Single", 3, new JsonObject { ["Name"] = "Pick", ["FileSwaps"] = new JsonObject { ["chara/x/shared.tex"] = "chara/y/other.tex" } }),
            Group("Low", "Single", 1, Option("Pick", ("chara/x/shared.tex", "low/shared.tex")))],
            "def/shared.tex", "low/shared.tex");
        check(!ModOptionGroups.EffectiveFiles(swapped, Picks(("Swap", ["Pick"]), ("Low", ["Pick"]))).ContainsKey("chara/x/shared.tex"),
            "a higher-priority file swap takes the path: no lower file of the mod serves it");

        var fallback = Mod(dir, "fallback", Files(("chara/x/shared.tex", "def/shared.tex")), [
            Group("High", "Single", 3, Option("Pick", ("chara/x/shared.tex", "high/missing.tex"))),
            Group("Low", "Single", 1, Option("Pick", ("chara/x/shared.tex", "low/shared.tex")))],
            "def/shared.tex", "low/shared.tex");
        check(At(ModOptionGroups.EffectiveFiles(fallback, Picks(("High", ["Pick"]), ("Low", ["Pick"]))),
                  "chara/x/shared.tex", fallback) == "low/shared.tex",
            "a higher-priority mapping whose file is missing leaves the lower one in place");
    }

    private static void Multi(Action<bool, string> check, string dir)
    {
        var folder = Mod(dir, "multi", Files(("chara/x/extra.tex", "def/extra.tex")), [
            Group("Extras", "Multi", 0,
                Option("One", ("chara/x/extra.tex", "one/extra.tex"), ("chara/x/one.tex", "one/one.tex")),
                Option("Two", ("chara/x/extra.tex", "two/extra.tex")),
                Option("Three", ("chara/x/extra.tex", "three/extra.tex"), ("chara/x/three.tex", "three/three.tex")))],
            "def/extra.tex", "one/extra.tex", "one/one.tex", "two/extra.tex", "three/extra.tex", "three/three.tex");

        var files = ModOptionGroups.EffectiveFiles(folder, Picks(("Extras", ["One", "Two"])));
        check(At(files, "chara/x/extra.tex", folder) == "one/extra.tex" && At(files, "chara/x/one.tex", folder) == "one/one.tex",
            "of two picked options of equal priority in a Multi group, the one listed first wins, as in Penumbra");
        check(!files.ContainsKey("chara/x/three.tex"), "a Multi option that isn't picked contributes no paths");
        var reversed = ModOptionGroups.EffectiveFiles(folder, Picks(("Extras", ["Two", "One"])));
        check(At(reversed, "chara/x/extra.tex", folder) == "one/extra.tex",
            "the options of a Multi group count in the group's order, not the order they were picked in");

        var two = Option("Two", ("chara/x/extra.tex", "two/extra.tex"));
        two["Priority"] = 5;
        var ranked = Mod(dir, "multi-ranked", Files(), [
            Group("Extras", "Multi", 0, Option("One", ("chara/x/extra.tex", "one/extra.tex")), two)],
            "one/extra.tex", "two/extra.tex");
        check(At(ModOptionGroups.EffectiveFiles(ranked, Picks(("Extras", ["One", "Two"]))), "chara/x/extra.tex", ranked) == "two/extra.tex",
            "in a Multi group the option of higher priority wins, wherever it is listed");
        var empty = ModOptionGroups.EffectiveFiles(folder, Picks(("Extras", [])));
        check(At(empty, "chara/x/extra.tex", folder) == "def/extra.tex" && empty.Count == 1,
            "a Multi group with nothing picked leaves the default mapping");
    }

    private static void Combining(Action<bool, string> check, string dir)
    {
        var combining = new JsonObject
        {
            ["Name"] = "Parts", ["Type"] = "Combining", ["Priority"] = 0,
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "A" }, new JsonObject { ["Name"] = "B" }),
            ["Containers"] = new JsonArray(
                new JsonObject { ["Files"] = Files() },
                new JsonObject { ["Files"] = Files(("chara/x/part.tex", "a/part.tex")) },
                new JsonObject { ["Files"] = Files(("chara/x/part.tex", "b/part.tex")) },
                new JsonObject { ["Files"] = Files(("chara/x/part.tex", "ab/part.tex")) }),
        };
        var folder = Mod(dir, "combining", Files(), [combining], "a/part.tex", "b/part.tex", "ab/part.tex");
        check(At(ModOptionGroups.EffectiveFiles(folder, Picks(("Parts", ["A", "B"]))), "chara/x/part.tex", folder) == "ab/part.tex" &&
              At(ModOptionGroups.EffectiveFiles(folder, Picks(("Parts", ["B"]))), "chara/x/part.tex", folder) == "b/part.tex" &&
              At(ModOptionGroups.EffectiveFiles(folder, Picks(("Parts", ["A"]))), "chara/x/part.tex", folder) == "a/part.tex" &&
              ModOptionGroups.EffectiveFiles(folder, Picks(("Parts", []))).Count == 0,
            "a Combining group serves the container its picked options select");
    }

    /// <summary>
    /// Every group's selection for <see cref="ModOptionGroups.EffectiveFiles"/>: Penumbra's settings where it has them,
    /// else the group's DefaultSettings (Single an index, Multi and Combining a bit per option).
    /// </summary>
    private static void Served(Action<bool, string> check, string dir)
    {
        var folder = Mod(dir, "served", Files(("chara/x/a.pap", "def/a.pap")),
            [Group("Pose", "Single", 1,
                Option("One", ("chara/x/b.pap", "one/b.pap")),
                Option("Two", ("chara/x/c.pap", "two/c.pap")))],
            "def/a.pap", "one/b.pap", "two/c.pap");
        var metaPath = Path.Combine(folder, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        meta["DefaultData"]!["FileSwaps"] = new JsonObject { ["chara/x/s.pap"] = "chara/x/a.pap" };
        File.WriteAllText(metaPath, meta.ToJsonString());

        var all = ModOptionGroups.AllGamePaths(folder);
        check(all.SetEquals(["chara/x/a.pap", "chara/x/b.pap", "chara/x/c.pap", "chara/x/s.pap"]),
            "every game path of a mod counts, whatever the option, a file swap included");
        var one = ModOptionGroups.ServedGamePaths(folder, Picks(("Pose", ["One"])));
        check(one.SetEquals(["chara/x/a.pap", "chara/x/b.pap", "chara/x/s.pap"]),
            "the paths a mod serves under its options are the default files, the picked option's files and the file swaps");
    }

    private static void Selection(Action<bool, string> check, string dir)
    {
        static JsonObject WithDefault(JsonObject group, int? value)
        {
            if (value is { } set)
                group["DefaultSettings"] = set;
            return group;
        }
        var combining = new JsonObject
        {
            ["Name"] = "Parts", ["Type"] = "Combining", ["Priority"] = 0, ["DefaultSettings"] = 2,
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "A" }, new JsonObject { ["Name"] = "B" }),
            ["Containers"] = new JsonArray(new JsonObject(), new JsonObject(), new JsonObject(), new JsonObject()),
        };
        var folder = Mod(dir, "selection", Files(), [
            WithDefault(Group("Color", "Single", 0, Option("Red"), Option("Blue")), 1),
            WithDefault(Group("Extras", "Multi", 0, Option("One"), Option("Two"), Option("Three")), 5),
            combining,
            WithDefault(Group("Plain", "Single", 0, Option("First"), Option("Second")), null),
            WithDefault(Group("None", "Multi", 0, Option("X")), null)]);
        static string Show(IReadOnlyDictionary<string, IReadOnlyList<string>> picks)
            => string.Join("; ", picks.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} = {string.Join(", ", pair.Value)}"));

        var defaults = ModOptionGroups.Selection(folder, null);
        check(Show(defaults) == "Color = Blue; Extras = One, Three; None = ; Parts = B; Plain = First",
            $"without Penumbra's settings every group gets its default selection: {Show(defaults)}");
        var settings = ModOptionGroups.Selection(folder, Picks(("color", ["Red"]), ("Extras", [])));
        check(Show(settings) == "Extras = ; None = ; Parts = B; Plain = First; color = Red",
            $"Penumbra's settings win, and a group they leave out gets its default: {Show(settings)}");
    }
}
