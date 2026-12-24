using System.Text.Json.Nodes;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.ModJson;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The meta.json groups a Timeline save of every actor writes: each actor's clip in an option of one multi-select
/// group, "Actors" in a new mod or "Instant Edit" in the mod the clip came from. Pure JSON, no files written.
/// </summary>
internal static class AnimationOptionMeta
{
    internal const string ActorsGroup = "Actors";
    internal const string EditGroup = "Instant Edit";

    /// <summary>The most options Penumbra lets a multi-select group hold.</summary>
    internal const int MaxOptions = 32;

    /// <summary>
    /// Why <paramref name="adding"/> options can't be added to <paramref name="group"/> of the mod, or null when they can: only a single- or
    /// multi-select group takes options, a multi-select one up to <see cref="MaxOptions"/>.
    /// </summary>
    internal static string? GroupProblem(JsonObject? meta, string group, int adding = 1)
    {
        var found = meta is null ? null : FindGroup(meta, group);
        if (found is null || IsType(found, "Single"))
            return null;
        var name = (JsonString(found["Name"]) ?? group).Trim();
        if (!IsType(found, "Multi"))
            return $"The mod's {name} group can't take options.";
        var count = (found["Options"] as JsonArray)?.Count ?? 0;
        if (count >= MaxOptions)
            return $"The mod's {name} group is full.";
        var room = MaxOptions - count;
        return count + adding > MaxOptions
            ? $"The mod's {name} group has room for {room} more option{(room == 1 ? "" : "s")}."
            : null;
    }

    /// <summary>Whether the mod's <paramref name="group"/> is single-select; false without a meta.json or such a group.</summary>
    internal static bool IsSingleGroup(JsonObject? meta, string group) => meta is not null && FindGroup(meta, group) is { } found && IsType(found, "Single");

    /// <summary>
    /// The group a New option save of a clip adds its option to: that of the option the clip plays from (an option of a single- or multi-select
    /// group mapping <paramref name="gamePath"/> to <paramref name="relativePath"/>), not Instant Edit's Sounds and effects switch or Expressions
    /// and lip sync group; else (the mod's default files, or no such option) <see cref="EditGroup"/>.
    /// </summary>
    internal static string SourceGroup(JsonObject? meta, string? gamePath, string? relativePath)
    {
        if (meta?["Groups"] is not JsonArray groups || gamePath is null || relativePath is null)
            return EditGroup;
        var found = groups.OfType<JsonObject>()
            .Where(group => (IsType(group, "Single") || IsType(group, "Multi")) && !SilentTwinMeta.IsSwitch(meta, group) && !ModFacePackMeta.IsGroup(group))
            .FirstOrDefault(group => (group["Options"] as JsonArray)?.OfType<JsonObject>()
                .Any(option => Maps(option["Files"] as JsonObject ?? new JsonObject(), gamePath, relativePath.Replace('\\', '/'))) == true);
        return found is null ? EditGroup : (JsonString(found["Name"]) ?? EditGroup).Trim();
    }

    /// <summary>Why <paramref name="name"/> can't name a new option of <paramref name="group"/>, or null when it can.</summary>
    internal static string? OptionNameProblem(JsonObject? meta, string group, string name, IEnumerable<string> alsoTaken)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "Enter an option name.";
        var taken = OptionNames(meta is null ? null : FindGroup(meta, group)).Concat(alsoTaken)
            .Any(other => string.Equals(other.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        return taken ? "That option name is taken." : null;
    }

    /// <summary>Why <paramref name="name"/> can't name a new group of the mod, or null when it can: blank, or a group of the mod has it.</summary>
    internal static string? GroupNameProblem(JsonObject? meta, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "Enter a group name.";
        return meta is not null && FindGroup(meta, trimmed) is not null ? "That group name is taken." : null;
    }

    /// <summary>
    /// The mod-relative folder an option's files go in: <paramref name="prefix"/> and the option's name made safe,
    /// with a number added while a folder of that name is already in the mod, is All races' copies folder or is a
    /// name Windows keeps for a device (Con, Nul, Com1).
    /// </summary>
    internal static string OptionFolder(string modRoot, string prefix, string option)
    {
        var safe = new string(option.Trim(' ', '.').Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-' ? c : '_').ToArray());
        if (safe.Length == 0)
            safe = "Option";
        var folder = prefix + safe + "/";
        for (var n = 2; string.Equals(folder, Animations.RaceCopies.Folder, StringComparison.OrdinalIgnoreCase) ||
                        PathRules.IsReservedDeviceName(folder[prefix.Length..^1]) || Path.Exists(Path.Combine(modRoot, folder)); n++)
            folder = prefix + safe + "_" + n + "/";
        return folder;
    }

    /// <summary>
    /// A new mod's meta.json with nothing in its default data and <paramref name="option"/> as the one option of its group, single-select for
    /// one actor's save (<see cref="AnimationOptionTarget.Single"/>, its variants are alternatives), else multi-select (an option per actor).
    /// </summary>
    internal static JsonObject NewModWithOption(string modName, string? author, string description, AnimationOptionTarget option,
        JsonObject files, JsonArray manipulations)
    {
        RequireName(null, option);
        var meta = ModMetadata.CreateV4ModMetadata(modName, ModMetadata.AuthorOrDefault(author), description, "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(),
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        var group = NewGroup(option.Group, option.Single ? "Single" : "Multi", 0);
        ((JsonArray)group["Options"]!).Add(NewOption(option.Option, 0, files, manipulations));
        ((JsonArray)meta["Groups"]!).Add(group);
        return meta;
    }

    /// <summary>
    /// A copy of <paramref name="meta"/> with <paramref name="option"/> last in its single- or multi-select group, a multi-select group
    /// added above every other one when the mod has none of that name. The option outranks the group's others, so where
    /// several are on and map the same game path, the newest save plays.
    /// </summary>
    internal static (JsonObject Meta, bool GroupCreated) AddOption(JsonObject meta, AnimationOptionTarget option, JsonObject files,
        JsonArray manipulations)
    {
        var result = (JsonObject)meta.DeepClone();
        if (GroupProblem(result, option.Group) is { } problem)
            throw new InvalidDataException(problem);
        var group = FindGroup(result, option.Group);
        RequireName(group, option);
        var created = group is null;
        if (group is null)
        {
            if (result["Groups"] is not JsonArray groups)
                result["Groups"] = groups = new JsonArray();
            var objects = groups.OfType<JsonObject>().ToArray();
            group = NewGroup(option.Group, "Multi", objects.Length == 0 ? 0 : objects.Max(g => JsonInt(g["Priority"])) + 1);
            groups.Add(group);
        }
        if (group["Options"] is not JsonArray options)
            group["Options"] = options = new JsonArray();
        var existing = options.OfType<JsonObject>().ToArray();
        var priority = existing.Length == 0 ? 0 : existing.Max(o => JsonInt(o["Priority"])) + 1;
        options.Add(NewOption(option.Option, priority, files, manipulations));
        return (result, created);
    }

    /// <summary>
    /// Whether <paramref name="option"/> is in <paramref name="meta"/> as a save wrote it: mapping exactly <paramref name="files"/>
    /// and holding no manipulation but those of <paramref name="manipulations"/>. Compared by meaning, as Penumbra saving the
    /// mod again rewrites paths and numbers and drops manipulations equal to the game's. False when the option isn't there.
    /// </summary>
    internal static bool Holds(JsonObject meta, AnimationOptionTarget option, JsonObject files, IEnumerable<string> manipulations)
    {
        if (FindOption(meta, option) is not { } found)
            return false;
        var mapped = found.Option["Files"] as JsonObject ?? new JsonObject();
        if (mapped.Count != files.Count || files.Any(file => !mapped.Any(pair => ModPaths.SameGamePath(pair.Key, file.Key) &&
                ModPaths.SameGamePath(JsonString(pair.Value)?.Trim().TrimStart('/', '\\') ?? "", JsonString(file.Value) ?? ""))))
            return false;
        var written = manipulations.Select(m => ModMetadata.Canonical(JsonNode.Parse(m))).ToHashSet(StringComparer.Ordinal);
        return (found.Option["Manipulations"] as JsonArray ?? new JsonArray()).All(m => written.Contains(ModMetadata.Canonical(m)));
    }

    /// <summary>
    /// Takes <paramref name="option"/> out of <paramref name="meta"/>, and its group with it when <paramref name="dropEmptyGroup"/>,
    /// the group holds no other option and it is the mod's last group: Penumbra keeps a collection's settings by group position, so
    /// an earlier group stays, empty. False when the option isn't there.
    /// </summary>
    internal static bool RemoveOption(JsonObject meta, AnimationOptionTarget option, bool dropEmptyGroup)
    {
        if (FindOption(meta, option) is not { } found)
            return false;
        var options = (JsonArray)found.Group["Options"]!;
        options.RemoveAt(options.IndexOf(found.Option));
        if (dropEmptyGroup && options.Count == 0 && meta["Groups"] is JsonArray { Count: > 0 } groups && groups[groups.Count - 1] == found.Group)
            groups.RemoveAt(groups.Count - 1);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="option"/> is the last option of its group. Penumbra keeps a multi-select group's settings as a
    /// bit per option by position, so only the last one can go without moving the others' bits.
    /// </summary>
    internal static bool IsLastOption(JsonObject meta, AnimationOptionTarget option)
        => FindOption(meta, option) is { } found && found.Group["Options"] is JsonArray { Count: > 0 } options && options[options.Count - 1] == found.Option;

    /// <summary>
    /// Whether every option after <paramref name="option"/> in its group is one of <paramref name="later"/>, which an undo takes out
    /// first: <paramref name="option"/> is the last one (<see cref="IsLastOption"/>) once they are gone.
    /// </summary>
    internal static bool IsLastBut(JsonObject meta, AnimationOptionTarget option, IReadOnlyCollection<AnimationOptionTarget> later)
        => FindOption(meta, option) is { } found && found.Group["Options"] is JsonArray options &&
           options.Skip(options.IndexOf(found.Option) + 1).All(after =>
               later.Any(other => IsOption((option.Group, JsonString((after as JsonObject)?["Name"]) ?? ""), other)));

    /// <summary>An option the mod has that a save can go into: <paramref name="Group"/>'s <paramref name="Option"/>, its group single-select or not.</summary>
    internal sealed record ExistingOption(string Group, string Option, bool Single);

    /// <summary>Why a save can't go into an existing option: the mod no longer has it.</summary>
    internal const string OptionGone = "That option no longer exists.";

    /// <summary>
    /// The options of the mod's single- and multi-select groups a save can go into, in the mod's order: not those of Instant Edit's
    /// Sounds and effects switch or Expressions and lip sync group, nor a "(no sounds)" twin option. None without a meta.json.
    /// </summary>
    internal static IReadOnlyList<ExistingOption> ExistingOptions(JsonObject? meta) =>
        meta?["Groups"] is not JsonArray groups ? [] :
        [
            .. groups.OfType<JsonObject>()
                .Where(group => (IsType(group, "Single") || IsType(group, "Multi")) && !SilentTwinMeta.IsSwitch(meta, group) && !ModFacePackMeta.IsGroup(group))
                .SelectMany(group => (group["Options"] as JsonArray)?.OfType<JsonObject>()
                    .Where(option => !SilentTwinMeta.IsTwinOption(group, option))
                    .Select(option => new ExistingOption((JsonString(group["Name"]) ?? "").Trim(), (JsonString(option["Name"]) ?? "").Trim(), IsType(group, "Single"))) ?? []),
        ];

    /// <summary>The option of <see cref="ExistingOptions"/> that is <paramref name="option"/>, or null when the mod has none such.</summary>
    internal static ExistingOption? FindExisting(JsonObject? meta, AnimationOptionTarget option) =>
        ExistingOptions(meta).FirstOrDefault(found => IsOption((found.Group, found.Option), option));

    /// <summary>
    /// A copy of <paramref name="meta"/> with <paramref name="files"/> mapped in the existing <paramref name="option"/>, each over what the
    /// option mapped at that game path, and those of <paramref name="manipulations"/> it doesn't hold yet added; its other files, swaps and
    /// manipulations stay. Also what each game path mapped before (null: nothing) and the manipulations added, for undo (<see cref="Unmerge"/>).
    /// </summary>
    internal static (JsonObject Meta, Dictionary<string, string?> Replaced, List<string> Added) MergeIntoOption(JsonObject meta, AnimationOptionTarget option,
        JsonObject files, JsonArray manipulations)
    {
        var result = (JsonObject)meta.DeepClone();
        if (FindExisting(result, option) is null || FindOption(result, option) is not { } found)
            throw new InvalidDataException(OptionGone);
        if (found.Option["Files"] is not JsonObject mapped)
            found.Option["Files"] = mapped = new JsonObject();
        var replaced = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, relative) in files)
        {
            var keys = mapped.Select(pair => pair.Key).Where(key => ModPaths.SameGamePath(key, gamePath)).ToArray();
            replaced[gamePath] = keys.Length == 0 ? null : JsonString(mapped[keys[0]]);
            foreach (var key in keys)
                mapped.Remove(key);
            mapped[gamePath] = relative?.DeepClone();
        }
        if (found.Option["Manipulations"] is not JsonArray held)
            found.Option["Manipulations"] = held = new JsonArray();
        var have = held.Select(ModMetadata.Canonical).ToHashSet(StringComparer.Ordinal);
        var added = new List<string>();
        foreach (var manipulation in manipulations.OfType<JsonNode>())
            if (have.Add(ModMetadata.Canonical(manipulation)))
            {
                held.Add(manipulation.DeepClone());
                added.Add(manipulation.ToJsonString());
            }
        return (result, replaced, added);
    }

    /// <summary>
    /// Whether the existing <paramref name="option"/> maps each of <paramref name="files"/> as a save into it wrote them, compared by meaning
    /// (Penumbra saving the mod again rewrites paths). Its manipulations aren't compared: Penumbra drops those equal to the game's, and
    /// <see cref="Unmerge"/> takes out only those still there. False when the option isn't there.
    /// </summary>
    internal static bool HoldsMerged(JsonObject meta, AnimationOptionTarget option, JsonObject files) =>
        FindOption(meta, option) is { } found && files.All(file => Maps(found.Option["Files"] as JsonObject ?? new JsonObject(), file.Key, JsonString(file.Value)));

    /// <summary>Whether <paramref name="option"/> maps none of <paramref name="files"/> as a save wrote them: a write that never landed, or one taken back.</summary>
    internal static bool HoldsNoneMerged(JsonObject meta, AnimationOptionTarget option, JsonObject files) =>
        FindOption(meta, option) is not { } found ||
        !files.Any(file => Maps(found.Option["Files"] as JsonObject ?? new JsonObject(), file.Key, JsonString(file.Value)));

    /// <summary>
    /// Takes a save into the existing <paramref name="option"/> back, in place: each game path of <paramref name="replaced"/> maps what it
    /// mapped before again (taken out where it mapped nothing), and the manipulations the save <paramref name="added"/> go. False when the
    /// option isn't there.
    /// </summary>
    internal static bool Unmerge(JsonObject meta, AnimationOptionTarget option, IReadOnlyDictionary<string, string?> replaced, IEnumerable<string> added)
    {
        if (FindOption(meta, option) is not { } found)
            return false;
        if (found.Option["Files"] is not JsonObject mapped)
            found.Option["Files"] = mapped = new JsonObject();
        foreach (var (gamePath, before) in replaced)
        {
            foreach (var key in mapped.Select(pair => pair.Key).Where(key => ModPaths.SameGamePath(key, gamePath)).ToArray())
                mapped.Remove(key);
            if (before != null)
                mapped[gamePath] = before;
        }
        if (found.Option["Manipulations"] is JsonArray held)
            foreach (var canonical in added.Select(m => ModMetadata.Canonical(JsonNode.Parse(m))))
                if (held.FirstOrDefault(m => ModMetadata.Canonical(m) == canonical) is { } hit)
                    held.Remove(hit);
        return true;
    }

    /// <summary>
    /// Whether another option of the mod plays over <paramref name="option"/> at one of <paramref name="gamePaths"/> once a save turned it on: one
    /// picked in a group of higher priority (on a tie, a later group), or in its own multi-select group one of higher priority (on a tie, an earlier
    /// option) that stays picked, as the others do where the mod plays (<paramref name="played"/>, see <see cref="OptionActivation.Plan"/>). A
    /// single-select group's pick switches to the option, so it never counts. <paramref name="picks"/> are the collection's picks by group, null
    /// where the mod has none (each group's default then). Not Instant Edit's switches nor a twin option: the save rewrites those.
    /// </summary>
    internal static bool Outranked(JsonObject meta, ExistingOption option, IReadOnlyDictionary<string, IReadOnlyList<string>>? picks, bool played,
        IReadOnlySet<string> gamePaths)
    {
        var groups = (meta["Groups"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        var own = Array.FindIndex(groups, group => SameName(group["Name"], option.Group));
        if (own < 0)
            return false;
        var ownPriority = JsonInt(groups[own]["Priority"]);
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (!(IsType(group, "Single") || IsType(group, "Multi")) || SilentTwinMeta.IsSwitch(meta, group) || ModFacePackMeta.IsGroup(group))
                continue;
            var options = (group["Options"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
            var picked = Picked(group, options, picks);
            if (index == own)
            {
                var mine = Array.FindIndex(options, o => SameName(o["Name"], option.Option));
                if (!played || IsType(group, "Single") || mine < 0)
                    continue;
                var priority = JsonInt(options[mine]["Priority"]);
                picked = picked.Where(i => i != mine && (JsonInt(options[i]["Priority"]) > priority || JsonInt(options[i]["Priority"]) == priority && i < mine));
            }
            else if (JsonInt(group["Priority"]) is var other && (other < ownPriority || other == ownPriority && index < own))
                continue;
            if (picked.Any(i => !SilentTwinMeta.IsTwinOption(group, options[i]) && MapsAny(options[i], gamePaths)))
                return true;
        }
        return false;
    }

    /// <summary>The options picked in <paramref name="group"/>, by index: as <paramref name="picks"/> names them, else the group's default.</summary>
    private static IEnumerable<int> Picked(JsonObject group, JsonObject[] options, IReadOnlyDictionary<string, IReadOnlyList<string>>? picks)
    {
        if (picks?.FirstOrDefault(pair => SameName(group["Name"], pair.Key)) is { Value: { } names })
            return Enumerable.Range(0, options.Length).Where(i => names.Any(name => SameName(options[i]["Name"], name)));
        var defaults = (uint)ModOptionGroups.DefaultSetting(group["DefaultSettings"]);
        if (IsType(group, "Single"))
            return defaults < options.Length ? [(int)defaults] : [];
        return Enumerable.Range(0, Math.Min(options.Length, 32)).Where(i => (defaults >> i & 1) != 0);
    }

    private static bool MapsAny(JsonObject option, IReadOnlySet<string> gamePaths) =>
        new[] { option["Files"], option["FileSwaps"] }.OfType<JsonObject>().SelectMany(map => map)
            .Any(pair => gamePaths.Contains(PathRules.NormalizeGamePath(pair.Key).ToLowerInvariant()));

    private static bool SameName(JsonNode? name, string other) => string.Equals(JsonString(name)?.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Maps(JsonObject mapped, string gamePath, string? relative) => mapped.Any(pair => ModPaths.SameGamePath(pair.Key, gamePath) &&
        ModPaths.SameGamePath(JsonString(pair.Value)?.Trim().TrimStart('/', '\\') ?? "", relative ?? ""));

    private static bool IsType(JsonObject group, string type) => string.Equals(JsonString(group["Type"]), type, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every option of the mod's groups, by group and option name.</summary>
    internal static IEnumerable<(string Group, string Option)> Options(JsonObject meta)
        => (meta["Groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().SelectMany(group => OptionNames(group)
            .Select(option => (JsonString(group["Name"]) ?? "", option)));

    /// <summary>The options of the mod's group <paramref name="group"/>, by name; none when the mod has no such group.</summary>
    internal static IReadOnlyList<string> GroupOptions(JsonObject meta, string group) => [.. OptionNames(FindGroup(meta, group))];

    /// <summary>Whether a group and option name (as <see cref="Options"/> lists them) are <paramref name="option"/>'s.</summary>
    internal static bool IsOption((string Group, string Option) named, AnimationOptionTarget option)
        => string.Equals(named.Group.Trim(), option.Group.Trim(), StringComparison.OrdinalIgnoreCase) &&
           string.Equals(named.Option.Trim(), option.Option.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (JsonObject Group, JsonObject Option)? FindOption(JsonObject meta, AnimationOptionTarget option)
    {
        if (FindGroup(meta, option.Group) is not { } group || group["Options"] is not JsonArray options)
            return null;
        var found = options.OfType<JsonObject>().FirstOrDefault(o => IsOption((option.Group, JsonString(o["Name"]) ?? ""), option));
        return found is null ? null : (group, found);
    }

    private static void RequireName(JsonObject? group, AnimationOptionTarget option)
    {
        if (OptionNameProblem(null, option.Group, option.Option, OptionNames(group)) is { } problem)
            throw new InvalidDataException(problem);
    }

    private static JsonObject? FindGroup(JsonObject meta, string name)
        => (meta["Groups"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(group =>
            string.Equals(JsonString(group["Name"])?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> OptionNames(JsonObject? group)
        => (group?["Options"] as JsonArray)?.OfType<JsonObject>().Select(option => JsonString(option["Name"]) ?? "") ?? [];

    /// <summary>An empty group of <paramref name="type"/> ("Multi" or "Single") with its first option picked when it is single-select.</summary>
    internal static JsonObject NewGroup(string name, string type, int priority) => new()
    {
        ["Type"] = type,
        ["Id"] = Guid.NewGuid().ToString("D"),
        ["Name"] = name,
        ["Description"] = "",
        ["Priority"] = priority,
        ["Page"] = 0,
        ["DefaultSettings"] = 0,
        ["Options"] = new JsonArray(),
    };

    internal static JsonObject NewOption(string name, int priority, JsonObject files, JsonArray manipulations) => new()
    {
        ["Id"] = Guid.NewGuid().ToString("D"),
        ["Name"] = name.Trim(),
        ["Description"] = "",
        ["Priority"] = priority,
        ["Files"] = files.DeepClone(),
        ["FileSwaps"] = new JsonObject(),
        ["Manipulations"] = manipulations.DeepClone(),
    };
}
