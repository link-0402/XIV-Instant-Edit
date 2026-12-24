using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>One animation file of a mod: its path in the mod and every game path the mod maps to it, in any option.</summary>
internal sealed record ModAnimationFile(string RelativePath, ImmutableArray<string> GamePaths);

/// <summary>
/// One animation an option gives: the timeline it plays (<paramref name="Key"/>, such as "emote/dance01"), its files (one, or several made
/// for different races) and the races that play them.
/// </summary>
internal sealed record ModAnimationRow(string Id, string Name, string Key, ImmutableArray<ModAnimationFile> Files, ImmutableArray<ushort> Races);

/// <summary>The animations one option of a mod gives. <paramref name="Group"/> is null for the mod's default files, <paramref name="Option"/> also for combined options.</summary>
internal sealed record ModAnimationGroup(string Title, string? Group, string? Option, ImmutableArray<ModAnimationRow> Rows);

/// <summary>
/// The body animations a mod holds, read from its meta.json: whichever options are on. Each file is listed once, under the first option that maps
/// it; the files the Sounds and effects switch and the "(no sounds)" options play are the listed ones without their sounds, so they aren't. Dalamud-free.
/// </summary>
internal static class ModAnimationList
{
    public const string DefaultTitle = "Default";

    /// <param name="nameOf">The name of a timeline by its key.</param>
    /// <param name="playedBy">The races that load a game path.</param>
    /// <param name="sameFile">Whether two of the mod's files are alike (<see cref="SilentTwinMeta.SameFileIn"/>), to tell "(no sounds)" options.</param>
    public static ImmutableArray<ModAnimationGroup> Read(JsonObject meta, Func<string, string> nameOf, Func<string, IReadOnlyList<ushort>> playedBy,
        Func<string, string, bool>? sameFile = null)
    {
        var places = Places(meta, sameFile).ToList();
        // Every game path of a file, a twin option's copy of its option's mapping too: a save repoints them all.
        var gamePaths = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, file) in places.SelectMany(place => Clips(place.Files)))
        {
            if (!gamePaths.TryGetValue(file, out var paths))
                gamePaths[file] = paths = [];
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                paths.Add(path);
        }
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<(Place Place, List<(string Slot, List<ModAnimationFile> Files)> Rows)>();
        foreach (var place in places.Where(place => !place.Twin))
        {
            foreach (var (path, file) in Clips(place.Files))
            {
                if (!listed.Add(file))
                    continue;
                // Combined options have no names of their own: they share their group's heading.
                var at = groups.FindIndex(group => group.Place.Title == place.Title && group.Place.Group == place.Group);
                if (at < 0)
                {
                    groups.Add((place, []));
                    at = groups.Count - 1;
                }
                var rows = groups[at].Rows;
                var slot = SlotOf(path);
                var row = rows.FindIndex(known => string.Equals(known.Slot, slot, StringComparison.OrdinalIgnoreCase));
                if (row < 0)
                {
                    rows.Add((slot, []));
                    row = rows.Count - 1;
                }
                rows[row].Files.Add(new ModAnimationFile(file, [.. gamePaths[file]]));
            }
        }
        return [.. groups.Select(group => new ModAnimationGroup(group.Place.Title, group.Place.Group, group.Place.Option,
            Named(group.Place, group.Rows, nameOf, playedBy)))];
    }

    /// <summary>The races of a row as its column says them: "All races", one race's name, or how many.</summary>
    public static string RacesText(IReadOnlyCollection<ushort> races) =>
        RaceInfo.PlayableCodes.All(races.Contains) ? "All races"
        : races.Count == 1 ? RaceInfo.NameOf(races.First())
        : $"{races.Count} races";

    /// <summary>
    /// The clip of a PAP a row stands for, by its place in <paramref name="clips"/> (name, and whether it plays on the face): the only body clip, else
    /// the only one <paramref name="matches"/> says the row's timeline plays; null when that leaves none or several.
    /// </summary>
    public static int? BodyClip(IReadOnlyList<(string Name, bool Face)> clips, Func<string, bool> matches)
    {
        var body = Enumerable.Range(0, clips.Count).Where(i => !clips[i].Face).ToList();
        if (body.Count > 1)
            body = [.. body.Where(i => matches(clips[i].Name))];
        return body.Count == 1 ? body[0] : null;
    }

    /// <summary>The race in a human game path (801 for chara/human/c0801/...), or null.</summary>
    public static ushort? RaceOf(string gamePath) =>
        gamePath.Split('/') is [_, "human", ['c', .. var code], ..] && ushort.TryParse(code, out var race) ? race : null;

    /// <summary>Whether a timeline's key names a startup, which the Timeline opens as one.</summary>
    public static bool IsStartup(string key) => key.EndsWith("_start", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="gamePath"/> is a body animation: a PAP in a race's a0001 folder (and its like), never a face's or a prop's.</summary>
    internal static bool IsBodyPap(string gamePath) =>
        gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) && AnimationDependencies.SafeGamePath(gamePath) &&
        gamePath.Split('/') is ["chara", "human", ['c', ..], "animation", ['a', ..], _, _, ..];

    // Where the mod maps files: its default files, an option, or a combination of a group's options.
    private sealed record Place(string Title, string? Group, string? Option, JsonObject Files, bool Twin);

    private static IEnumerable<Place> Places(JsonObject meta, Func<string, string, bool>? sameFile)
    {
        if (meta["DefaultData"] is JsonObject defaults && defaults["Files"] is JsonObject defaultFiles)
            yield return new Place(DefaultTitle, null, null, defaultFiles, false);
        foreach (var group in (meta["Groups"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var name = Text(group["Name"]) is { Length: > 0 } given ? given : "Options";
            var isSwitch = SilentTwinMeta.IsSwitch(meta, group);
            foreach (var option in (group["Options"] as JsonArray)?.OfType<JsonObject>() ?? [])
                if (option["Files"] is JsonObject files)
                {
                    var own = Text(option["Name"]);
                    yield return new Place($"{name}: {own}", name, own, files, isSwitch || SilentTwinMeta.IsTwinOption(group, option, sameFile));
                }
            foreach (var container in (group["Containers"] as JsonArray)?.OfType<JsonObject>() ?? [])
                if (container["Files"] is JsonObject files)
                    yield return new Place(Text(container["Name"]) is { Length: > 0 } own ? $"{name}: {own}" : name, name, null, files, false);
        }
    }

    // The body animations of a Files object, with the file each is mapped to as the mod names it, in forward slashes.
    private static IEnumerable<(string GamePath, string File)> Clips(JsonObject files)
    {
        foreach (var (key, value) in files)
        {
            var path = key.Replace('\\', '/').Trim().ToLowerInvariant();
            if (IsBodyPap(path) && Text(value).Replace('\\', '/') is { Length: > 0 } file && AnimationResources.SafeModRelativePath(file, path))
                yield return (path, file);
        }
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    // What a game path plays whatever the race: "a0001/bt_common/emote/dance01".
    private static string SlotOf(string gamePath) => string.Join('/', gamePath[..^".pap".Length].Split('/')[4..]);

    // A slot's timeline key, without its animation set and weapon folder: "emote/dance01".
    private static string KeyOf(string slot) => string.Join('/', slot.Split('/')[2..]);

    private static ImmutableArray<ModAnimationRow> Named(Place place, List<(string Slot, List<ModAnimationFile> Files)> rows, Func<string, string> nameOf,
        Func<string, IReadOnlyList<ushort>> playedBy)
    {
        var names = rows.Select(row =>
        {
            var key = KeyOf(row.Slot);
            var name = nameOf(key);
            return IsStartup(key) && !name.Contains("start", StringComparison.OrdinalIgnoreCase) ? name + " start" : name;
        }).ToArray();
        // Two animations of one name (an emote's loop and its ending) are told apart by their files, then by their weapon's folder.
        string Full(int i)
        {
            var same = Enumerable.Range(0, rows.Count).Where(j => j != i && names[j] == names[i]).ToList();
            if (same.Count == 0)
                return names[i];
            var parts = rows[i].Slot.Split('/');
            return same.Any(j => rows[j].Slot.Split('/')[^1] == parts[^1]) ? $"{names[i]} ({parts[1]}, {parts[^1]})" : $"{names[i]} ({parts[^1]})";
        }
        return [.. rows.Select((row, i) => new ModAnimationRow($"{place.Title}\n{row.Slot}", Full(i), KeyOf(row.Slot), [.. row.Files],
                Races(row.Files.SelectMany(file => file.GamePaths), playedBy)))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(row => row.Key, StringComparer.Ordinal)];
    }

    // The races that load any of the paths; a path the game's table gives to none counts for the race it names.
    private static ImmutableArray<ushort> Races(IEnumerable<string> paths, Func<string, IReadOnlyList<ushort>> playedBy) =>
        [.. paths.SelectMany(path => playedBy(path) is { Count: > 0 } races ? races : RaceOf(path) is { } own ? [own] : []).Distinct().Order()];
}
