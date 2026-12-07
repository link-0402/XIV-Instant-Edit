using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.ModJson;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Where a clip's silent twin goes in the mod's meta.json. A clip in the default files gets a single-select "Sounds and
/// effects" group whose Off option maps the clip's game path to its twin; a clip in an option of a single- or multi-select
/// group gets a "(no sounds)" twin option at the end of that group, a copy of the option with the clip pointing at the twin.
/// A clip in a combining group gets none. Pure JSON on a copy, no files written; every change is a <see cref="TwinEdit"/>
/// so an undo can take it back and tell when the mod changed since.
/// </summary>
internal static class SilentTwinMeta
{
    internal const string Group = "Sounds and effects", On = "On", Off = "Off", Suffix = " (no sounds)", Folder = "instant_edit/no_sounds/";

    /// <summary>The Description the Sounds and effects group is made with: the switch is recognised by it, or by holding only twins (<see cref="Switch.Is"/>).</summary>
    internal const string SwitchDescription = "Added by Instant Edit. Off plays these animations without sounds and effects.";

    private const string Changed = "The mod changed after this save. Undo will not discard newer work.";
    private const string TurnOn = "Turn Sounds and effects on in Penumbra to save this animation.";

    /// <summary>
    /// One change to the meta. "map" and "unmap" set <paramref name="GamePath"/> in option <paramref name="Option"/> of
    /// <paramref name="Group"/> to <paramref name="Relative"/> (null: taken out), where it was <paramref name="Previous"/> (null: not
    /// there). "group" and "option" made that group or option last in its place, or, with <paramref name="Previous"/> (its JSON),
    /// took it out from the end. "groups" made the Groups key itself, which the mod didn't have.
    /// </summary>
    internal sealed record TwinEdit(string Kind, string Group, string? Option, string GamePath, string? Relative, string? Previous);

    /// <summary>
    /// An On/Off group Instant Edit makes and its undo takes out: ours by a name of <paramref name="group"/> or "{group} N" with
    /// <paramref name="description"/>, its saves mapping into option <paramref name="mapped"/>, every file of its own one
    /// <paramref name="ownPath"/> knows. With <paramref name="empty"/>, the name of the option that stays empty, a group with a
    /// rewritten Description is ours by what it holds too (<see cref="Holds"/>).
    /// </summary>
    internal sealed class Switch(string group, string description, string mapped, Func<string?, bool> ownPath, string? empty = null)
    {
        private readonly Regex name = new("^" + Regex.Escape(group) + @"( \d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal string Mapped => mapped;

        internal bool Named(string text) => name.IsMatch(text.Trim());

        /// <summary>Whether <paramref name="found"/> is the group Instant Edit made: a switch name, and the switch's Description or its contents.</summary>
        internal bool Is(JsonObject found)
            => Named(JsonString(found["Name"]) ?? "") &&
               (string.Equals(JsonString(found["Description"])?.Trim(), description, StringComparison.Ordinal) || Holds(found));

        /// <summary>
        /// Whether <paramref name="found"/> holds what only the switch does: a single-select group of the empty option then the mapped one,
        /// the empty one holding nothing and the mapped one only files of its own, one at least. A look-alike the mod made, with nothing
        /// mapped yet or a file of its own, stays the mod's.
        /// </summary>
        private bool Holds(JsonObject found)
        {
            if (empty is null || !IsType(found, "Single") || found["Options"] is not JsonArray { Count: 2 } options ||
                options[0] is not JsonObject first || options[1] is not JsonObject second ||
                !string.Equals(JsonString(first["Name"])?.Trim(), empty, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(JsonString(second["Name"])?.Trim(), mapped, StringComparison.OrdinalIgnoreCase))
                return false;
            var files = ReadFiles(second);
            return Bare(first) && files.Count > 0 && files.All(pair => ownPath(JsonString(pair.Value))) && NoExtras(second);
        }

        internal bool OwnPath(string? relative) => ownPath(relative);

        /// <summary>
        /// The mod's group: the first with a switch name that is ours (<see cref="Is"/>). Null when there is none, with the first
        /// of those names no group has, for a new one. A group of that name that isn't ours is the mod's own, an ordinary group.
        /// </summary>
        internal (JsonObject? Group, string Name) Find(JsonObject meta)
        {
            if ((meta["Groups"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(Is) is { } found)
                return (found, JsonString(found["Name"]) ?? group);
            for (var n = 1; ; n++)
            {
                var next = n == 1 ? group : $"{group} {n}";
                if (FindGroup(meta, next) is null)
                    return (null, next);
            }
        }
    }

    /// <summary>The Sounds and effects switch, whose Off option maps the twins.</summary>
    private static readonly Switch Sounds = new(Group, SwitchDescription, Off, IsTwinPath, On);

    /// <summary>
    /// A copy of <paramref name="meta"/> with <paramref name="twinRelative"/> mapped for every place that maps
    /// <paramref name="gamePath"/> to <paramref name="clipRelative"/>: the Off option for the default files, the option's twin
    /// option (made at the group's end, else copied from the option again, keeping the twins it already maps) for an option.
    /// Without <paramref name="create"/> (a rebake, which only keeps twins in step) only a place that maps the clip's game path to a twin
    /// already is pointed at the new one: no switch, twin option or new twin mapping is made.
    /// </summary>
    internal static (JsonObject Meta, List<TwinEdit> Edits) Place(JsonObject meta, string gamePath, string clipRelative, string twinRelative,
        bool create = true, Func<string, string, bool>? sameFile = null)
    {
        var result = (JsonObject)meta.DeepClone();
        var edits = new List<TwinEdit>();
        var (defaults, options) = Sources(result, gamePath, clipRelative, sameFile);
        bool HoldsTwin(JsonObject option, string key) => create || IsTwinPath(KeyOf(ReadFiles(option), key) is { } at ? JsonString(ReadFiles(option)[at]) : null);
        foreach (var key in defaults)
        {
            var (toggle, name) = Toggle(result);
            if (toggle is null)
            {
                if (!create)
                    break;
                toggle = AnimationOptionMeta.NewGroup(name, "Single", 0);
                toggle["Description"] = SwitchDescription;
                ((JsonArray)toggle["Options"]!).Add(AnimationOptionMeta.NewOption(On, 0, new JsonObject(), new JsonArray()));
                ((JsonArray)toggle["Options"]!).Add(AnimationOptionMeta.NewOption(Off, 1, new JsonObject(), new JsonArray()));
                // Penumbra leaves Groups out of a mod with none: undo takes the key out again once it is empty.
                if (result["Groups"] is not JsonArray)
                    edits.Add(new("groups", "", null, gamePath, null, null));
                Groups(result).Add(toggle);
                edits.Add(new("group", name, null, gamePath, null, null));
            }
            // A switch whose Off option the user took out gets no twin.
            if (FindOption(toggle, Off) is { } off && HoldsTwin(off, key))
                Set(edits, "map", name, off, key, twinRelative);
        }
        foreach (var (group, source, keys) in options)
        {
            var groupName = JsonString(group["Name"]) ?? "";
            var list = (JsonArray)group["Options"]!;
            var (twin, twinName) = OwnTwin(group, source, sameFile);
            if (twin is null)
            {
                if (!create || IsType(group, "Multi") && list.Count >= AnimationOptionMeta.MaxOptions)
                    continue;
                var priority = list.OfType<JsonObject>().Max(o => JsonInt(o["Priority"])) + 1;
                twin = AnimationOptionMeta.NewOption(twinName, priority, new JsonObject(), new JsonArray());
                twin["Description"] = TwinDescription(source);
                Copy(source, twin);
                list.Add(twin);
                edits.Add(new("option", groupName, twinName, gamePath, null, null));
            }
            else
                Recopy(source, twin);
            foreach (var key in keys)
                if (HoldsTwin(twin, key))
                    Set(edits, "map", groupName, twin, key, twinRelative);
        }
        return (result, edits);
    }

    /// <summary>
    /// A copy of <paramref name="meta"/> with the clip's twin mappings taken out: the Off option's group goes once it maps nothing,
    /// a twin option once it maps no twin, each only while it is the last in its place (Penumbra keeps settings by position).
    /// </summary>
    internal static (JsonObject Meta, List<TwinEdit> Edits) Unplace(JsonObject meta, string gamePath, string clipRelative,
        Func<string, string, bool>? sameFile = null)
    {
        var result = (JsonObject)meta.DeepClone();
        var edits = new List<TwinEdit>();
        var (defaults, options) = Sources(result, gamePath, clipRelative, sameFile);
        if (defaults.Count > 0 && Toggle(result) is ({ } toggle, var name))
        {
            if (FindOption(toggle, Off) is { } off)
                foreach (var key in defaults)
                    Set(edits, "unmap", name, off, key, null);
            var groups = Groups(result);
            if (Empty(toggle) && groups[^1] == toggle)
            {
                edits.Add(new("group", name, null, gamePath, null, toggle.ToJsonString()));
                groups.RemoveAt(groups.Count - 1);
            }
        }
        // From the end, so twin options of several options of one group each come off the end in turn.
        for (var i = options.Count - 1; i >= 0; i--)
        {
            var (group, source, keys) = options[i];
            var groupName = JsonString(group["Name"]) ?? "";
            if (OwnTwin(group, source, sameFile) is not ({ } twin, var twinName))
                continue;
            Recopy(source, twin);
            var sourceFiles = ReadFiles(source);
            foreach (var key in keys)
                Set(edits, "unmap", groupName, twin, key, JsonString(sourceFiles[key]));
            var list = (JsonArray)group["Options"]!;
            if (SameOption(source, twin) && list[^1] == twin)
            {
                edits.Add(new("option", groupName, twinName, gamePath, null, twin.ToJsonString()));
                list.RemoveAt(list.Count - 1);
            }
        }
        return (result, edits);
    }

    /// <summary>
    /// The twins the mod maps for the clip at <paramref name="gamePath"/>, each once, with forward slashes: only paths in a
    /// twin's folder (<see cref="IsTwinPath"/>), so a stale copied mapping never passes for a twin. Leaves <paramref name="meta"/> as it is.
    /// </summary>
    internal static IReadOnlyList<string> Twins(JsonObject meta, string gamePath, string clipRelative, Func<string, string, bool>? sameFile = null)
    {
        var found = new List<string>();
        void Add(JsonObject? option)
        {
            var files = option is null ? null : ReadFiles(option);
            if (files is null || KeyOf(files, gamePath) is not { } key || JsonString(files[key]) is not { } value || !IsTwinPath(value) ||
                SamePath(value, clipRelative) || found.Any(f => SamePath(f, value)))
                return;
            found.Add(value.Trim().Replace('\\', '/').TrimStart('/'));
        }

        var (defaults, options) = Sources(meta, gamePath, clipRelative, sameFile);
        if (defaults.Count > 0 && Toggle(meta).Group is { } toggle)
            Add(FindOption(toggle, Off));
        foreach (var (group, source, _) in options)
            Add(OwnTwin(group, source, sameFile).Twin);
        return found;
    }

    /// <summary>Whether <paramref name="relativePath"/> is mapped, and only from the Off option or twin options. Leaves <paramref name="meta"/> as it is.</summary>
    internal static bool IsTwin(JsonObject meta, string relativePath, Func<string, string, bool>? sameFile = null)
    {
        var off = Toggle(meta).Group is { } toggle ? FindOption(toggle, Off) : null;
        var mapped = false;
        foreach (var (group, container) in Containers(meta))
        {
            if (!ReadFiles(container).Any(pair => SamePath(JsonString(pair.Value), relativePath)))
                continue;
            if (container != off && (group is null || !IsTwinOption(group, container, sameFile)))
                return false;
            mapped = true;
        }
        return mapped;
    }

    /// <summary>
    /// Why a save that writes <paramref name="resources"/> is refused: the collection plays a clip's twin for one of them (<see cref="IsTwin"/>),
    /// as Sounds and effects is Off or a twin option is picked, and the clip saved from it would lose its sounds and effects. Null otherwise;
    /// a file of no mod or a mod without a meta.json it can read maps nothing. Each mod's meta.json is read once, kept in <paramref name="metas"/>
    /// by mod root when given, so the checks of one save share it.
    /// </summary>
    internal static string? SilentTwinProblem(IEnumerable<AnimationResource> resources, Dictionary<string, JsonObject?>? metas = null)
    {
        metas ??= new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            if (resource is not { ModRoot: { } root, RelativePath: { } relative })
                continue;
            if (!metas.TryGetValue(root, out var meta))
                metas[root] = meta = ReadMeta(root);
            if (meta is not null && IsTwin(meta, relative, SameFileIn(root)))
                return Refusal(meta, relative, SameFileIn(root));
        }
        return null;
    }

    /// <summary>The mod's meta.json, or null when it has none or none it can read.</summary>
    private static JsonObject? ReadMeta(string root)
    {
        if (!File.Exists(Path.Combine(root, "meta.json")))
            return null;
        try { return ModMetadata.LoadV4ModMetadata(root); }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// What to do in Penumbra for the twin at <paramref name="relativePath"/> to save: turn the switch on when its Off option maps it, else
    /// untick the twin option of a multi-select group or pick the option of a single-select one. Leaves <paramref name="meta"/> as it is.
    /// </summary>
    private static string Refusal(JsonObject meta, string relativePath, Func<string, string, bool>? sameFile)
    {
        var off = Toggle(meta).Group is { } toggle ? FindOption(toggle, Off) : null;
        (JsonObject Group, JsonObject Twin)? found = null;
        foreach (var (group, container) in Containers(meta))
        {
            if (!ReadFiles(container).Any(pair => SamePath(JsonString(pair.Value), relativePath)))
                continue;
            if (container == off)
                return TurnOn;
            if (found is null && group is not null && IsTwinOption(group, container, sameFile))
                found = (group, container);
        }
        if (found is not { } twin)
            return TurnOn;
        return IsType(twin.Group, "Multi")
            ? $"Untick {(JsonString(twin.Twin["Name"]) ?? "").Trim()} in Penumbra to save this animation."
            : $"Select {(JsonString(SourceOf(twin.Group, twin.Twin, sameFile)!["Name"]) ?? "").Trim()} in Penumbra to save this animation.";
    }

    /// <summary>A copy of <paramref name="meta"/> with <paramref name="edits"/> taken back (<see cref="TakeBack"/>); throws when the mod changed since.</summary>
    internal static JsonObject Reverse(JsonObject meta, IReadOnlyList<TwinEdit> edits) => Reverse(meta, edits, Sounds);

    /// <summary>Why <paramref name="edits"/> can't be taken back from <paramref name="meta"/>, or null when they can.</summary>
    internal static string? ReverseProblem(JsonObject meta, IReadOnlyList<TwinEdit> edits) => ReverseProblem(meta, edits, Sounds);

    /// <summary><see cref="Reverse(JsonObject, IReadOnlyList{TwinEdit})"/> for edits into the group <paramref name="kind"/> describes.</summary>
    internal static JsonObject Reverse(JsonObject meta, IReadOnlyList<TwinEdit> edits, Switch kind)
    {
        var result = (JsonObject)meta.DeepClone();
        if (!TakeBack(result, edits, kind))
            throw new InvalidDataException(Changed);
        return result;
    }

    /// <summary><see cref="ReverseProblem(JsonObject, IReadOnlyList{TwinEdit})"/> for edits into the group <paramref name="kind"/> describes.</summary>
    internal static string? ReverseProblem(JsonObject meta, IReadOnlyList<TwinEdit> edits, Switch kind)
        => TakeBack((JsonObject)meta.DeepClone(), edits, kind) ? null : Changed;

    /// <summary>
    /// Takes <paramref name="edits"/> back in place, last first. Then the switch, or a twin option, that one of them mapped a twin into goes
    /// once it holds no twin of ours and is last in its place: a group or option another save made stays while that save's twins are
    /// in it, and goes with the undo that takes the last of them out. False when the meta no longer holds what an edit wrote.
    /// </summary>
    private static bool TakeBack(JsonObject meta, IReadOnlyList<TwinEdit> edits, Switch kind)
    {
        for (var i = edits.Count - 1; i >= 0; i--)
            if (!Undo(meta, edits[i], kind))
                return false;
        foreach (var edit in edits.Where(edit => edit.Kind == "map"))
        {
            if (FindGroup(meta, edit.Group) is not { } group)
                continue;
            var groups = Groups(meta);
            if (kind.Is(group))
            {
                if (Empty(group) && groups[^1] == group)
                    groups.RemoveAt(groups.Count - 1);
                continue;
            }
            if (FindOption(group, edit.Option ?? "") is not { } twin || SourceOf(group, twin, null) is not { } source || group["Options"] is not JsonArray list)
                continue;
            Recopy(source, twin);
            if (SameOption(source, twin) && list[^1] == twin)
                list.RemoveAt(list.Count - 1);
        }
        if (edits.Any(edit => edit.Kind == "groups") && meta["Groups"] is JsonArray { Count: 0 })
            meta.Remove("Groups");
        return true;
    }

    /// <summary>
    /// Whether <paramref name="meta"/> holds none of what <paramref name="edits"/> wrote: a write of meta.json that never landed, or one
    /// taken back already. Leaves <paramref name="meta"/> as it is.
    /// </summary>
    internal static bool HoldsNone(JsonObject meta, IReadOnlyList<TwinEdit> edits) => !edits.Any(edit =>
    {
        var group = FindGroup(meta, edit.Group);
        var option = group is null || edit.Option is null ? null : FindOption(group, edit.Option);
        return edit.Kind switch
        {
            "map" or "unmap" => option is not null && SamePath(KeyOf(ReadFiles(option), edit.GamePath) is { } key ? JsonString(ReadFiles(option)[key]) : null, edit.Relative),
            "group" => (group is null) == (edit.Previous is not null),
            "option" => (option is null) == (edit.Previous is not null),
            _ => false,
        };
    });

    /// <summary>
    /// The Sounds and effects switch's own options, On and Off, which only the switch fills: files and manipulations added beside a clip
    /// leave them out. A twin option is not one of them; it takes what its option takes, so the two stay equal.
    /// </summary>
    internal static HashSet<JsonObject> SwitchOptions(JsonObject meta)
    {
        var found = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        foreach (var option in (Toggle(meta).Group?["Options"] as JsonArray)?.OfType<JsonObject>() ?? [])
            found.Add(option);
        return found;
    }

    /// <summary>
    /// Takes <paramref name="edit"/> back in place. A piece of ours the user took out or renamed since (the switch, its Off option, a twin
    /// option, a twin mapping) counts as taken back already. False, leaving it, when the meta holds newer work there instead: a group or
    /// option after the one the save made, or a twin mapping pointed at another file.
    /// </summary>
    private static bool Undo(JsonObject meta, TwinEdit edit, Switch kind)
    {
        var group = FindGroup(meta, edit.Group);
        switch (edit.Kind)
        {
            case "map" or "unmap":
                // An Off mapping in a group that is no longer our switch (renamed, or the user's own of that name) went with it.
                if (group is null || FindOption(group, edit.Option ?? "") is not { } option ||
                    kind.Named(edit.Group) && string.Equals(edit.Option?.Trim(), kind.Mapped, StringComparison.OrdinalIgnoreCase) && !kind.Is(group))
                    return true;
                var key = KeyOf(ReadFiles(option), edit.GamePath);
                var current = key is null ? null : JsonString(ReadFiles(option)[key]);
                if (SamePath(current, edit.Relative))
                {
                    var files = Files(option);
                    if (edit.Previous is not null)
                        files[key ?? edit.GamePath] = edit.Previous;
                    else if (key is not null)
                        files.Remove(key);
                    return true;
                }
                // Taken back already, or the mapping taken out by hand; one pointed at another file is newer work.
                return current is null || SamePath(current, edit.Previous);
            case "group":
                var groups = Groups(meta);
                if (edit.Previous is not null)
                {
                    if (group is not null)
                        return false;
                    groups.Add(JsonNode.Parse(edit.Previous));
                    return true;
                }
                if (group is null || !kind.Is(group))
                    return true;
                if (Empty(group))
                {
                    if (groups[^1] != group)
                        return false;
                    groups.RemoveAt(groups.Count - 1);
                    return true;
                }
                // Still holding another save's twins: it stays, and goes with the undo that takes the last of them out.
                return HoldsOnlyOwn(group, kind);
            case "option":
                // The option's group taken out by hand: nothing to take out or put back.
                if (group?["Options"] is not JsonArray list)
                    return true;
                var twin = FindOption(group, edit.Option ?? "");
                if (edit.Previous is not null)
                {
                    if (twin is not null)
                        return false;
                    list.Add(JsonNode.Parse(edit.Previous));
                    return true;
                }
                if (twin is null || SourceOf(group, twin, null) is not { } source)
                    return true;
                // Copied from its option first, so an edit to the option in Penumbra doesn't keep it.
                Recopy(source, twin);
                if (!SameOption(source, twin))
                    return true;
                if (list[^1] != twin)
                    return false;
                list.RemoveAt(list.Count - 1);
                return true;
            case "groups":
                // Taken back after the rest (TakeBack): the key goes once nothing is left in it.
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether every option of <paramref name="group"/> maps only files of <paramref name="kind"/>'s own (twins: no_sounds files), with no swap or manipulation.</summary>
    private static bool HoldsOnlyOwn(JsonObject group, Switch kind)
        => (group["Options"] as JsonArray)?.OfType<JsonObject>().All(option => ReadFiles(option).All(pair => kind.OwnPath(JsonString(pair.Value))) &&
            ((option["FileSwaps"] as JsonObject)?.Count ?? 0) == 0 && ((option["Manipulations"] as JsonArray)?.Count ?? 0) == 0) ?? true;

    /// <summary>Sets <paramref name="gamePath"/> in <paramref name="option"/> to <paramref name="relative"/> (null: out) and logs it when that changes it.</summary>
    internal static void Set(List<TwinEdit> edits, string kind, string group, JsonObject option, string gamePath, string? relative)
    {
        var files = Files(option);
        var key = KeyOf(files, gamePath) ?? gamePath;
        var previous = JsonString(files[key]);
        if (SamePath(previous, relative))
            return;
        if (relative is null)
            files.Remove(key);
        else
            files[key] = relative;
        edits.Add(new(kind, group, JsonString(option["Name"]), key, relative, previous));
    }

    /// <summary>
    /// The default files' keys mapping <paramref name="gamePath"/> to <paramref name="clipRelative"/>, and each option of a single- or
    /// multi-select group (not the toggle, not a twin option) with its keys mapping it.
    /// </summary>
    private static (List<string> Defaults, List<(JsonObject Group, JsonObject Option, List<string> Keys)> Options) Sources(
        JsonObject meta, string gamePath, string clipRelative, Func<string, string, bool>? sameFile)
    {
        List<string> Keys(JsonObject container) => [.. ReadFiles(container)
            .Where(pair => ModPaths.SameGamePath(pair.Key, gamePath) && SamePath(JsonString(pair.Value), clipRelative)).Select(pair => pair.Key)];

        var defaults = meta["DefaultData"] is JsonObject data ? Keys(data) : [];
        var toggle = Toggle(meta).Group;
        var options = new List<(JsonObject, JsonObject, List<string>)>();
        foreach (var group in (meta["Groups"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (group == toggle || !(IsType(group, "Single") || IsType(group, "Multi")) || group["Options"] is not JsonArray list)
                continue;
            foreach (var option in list.OfType<JsonObject>().Where(o => !IsTwinOption(group, o, sameFile)))
                if (Keys(option) is { Count: > 0 } keys)
                    options.Add((group, option, keys));
        }
        return (defaults, options);
    }

    /// <summary>
    /// The mod's Sounds and effects switch: the first group named "Sounds and effects" or "Sounds and effects N" with the switch's
    /// Description, or with a rewritten one and On empty, Off mapping only twins (<see cref="Switch.Is"/>). Null when there is none,
    /// with the first of those names no group has, for a new one. A group of that name that isn't ours is the mod's own, an ordinary group.
    /// </summary>
    private static (JsonObject? Group, string Name) Toggle(JsonObject meta) => Sounds.Find(meta);

    /// <summary>The default files, every option and every combining container, each with its group (none for the default files).</summary>
    private static IEnumerable<(JsonObject? Group, JsonObject Container)> Containers(JsonObject meta)
    {
        if (meta["DefaultData"] is JsonObject data)
            yield return (null, data);
        foreach (var group in (meta["Groups"] as JsonArray)?.OfType<JsonObject>() ?? [])
            foreach (var container in new[] { group["Options"], group["Containers"] }.OfType<JsonArray>().SelectMany(list => list.OfType<JsonObject>()))
                yield return (group, container);
    }

    private static readonly Regex Numbered = new("^(.*)" + Regex.Escape(Suffix) + @" \d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// <paramref name="source"/>'s twin option: the first option, in list order, named "{option} (no sounds)" or "{option} (no sounds) N"
    /// that is ours (<see cref="IsOurs"/>), so of an older twin option and a later "(no sounds) 2" the older one is the twin. Null when there
    /// is none, with the first of those names no option has, for a new one. An option of that name that isn't ours is the user's and is left alone.
    /// </summary>
    private static (JsonObject? Twin, string Name) OwnTwin(JsonObject group, JsonObject source, Func<string, string, bool>? sameFile)
    {
        var first = (JsonString(source["Name"]) ?? "").Trim() + Suffix;
        var named = new Regex("^" + Regex.Escape(first) + @"( \d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if ((group["Options"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(option => option != source &&
                named.IsMatch((JsonString(option["Name"]) ?? "").Trim()) && IsOurs(source, option, sameFile)) is { } found)
            return (found, (JsonString(found["Name"]) ?? first).Trim());
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? first : $"{first} {n}";
            if (FindOption(group, name) is null)
                return (null, name);
        }
    }

    /// <summary>The Description a twin option of <paramref name="source"/> is made with, which marks it as ours.</summary>
    private static string TwinDescription(JsonObject source) => $"Same as {(JsonString(source["Name"]) ?? "").Trim()}, with sounds and effects off.";

    /// <summary>
    /// Whether <paramref name="twin"/> is the twin option made for <paramref name="source"/>: its Description is the one a twin
    /// option is made with, so later edits to the source in Penumbra don't make it the user's, or it is still tied to the source
    /// (<see cref="TiedTo"/>), so a Description the user rewrote doesn't either. A hand-made option that maps a no_sounds file but
    /// holds anything else of its own stays the user's.
    /// </summary>
    private static bool IsOurs(JsonObject source, JsonObject twin, Func<string, string, bool>? sameFile)
        => string.Equals(JsonString(twin["Description"])?.Trim(), TwinDescription(source), StringComparison.Ordinal) || TiedTo(source, twin, sameFile);

    /// <summary>
    /// Whether <paramref name="twin"/> is <paramref name="source"/> with twins in place of some of its files: the same game paths, every
    /// file that differs a twin (<see cref="IsTwinPath"/>, at least one), and the same swaps and manipulations, so a copy from the source again
    /// (<see cref="Recopy"/>) loses nothing. A file other than a clip in a folder Normalize Mod names (not a no_sounds one) counts only when
    /// <paramref name="sameFile"/> finds it the same as the source's: a mod imported from TexTools lays an option named "... (no sounds)"
    /// out in that folder too, and its own silent files must stay. Without <paramref name="sameFile"/> such a file never counts.
    /// </summary>
    private static bool TiedTo(JsonObject source, JsonObject twin, Func<string, string, bool>? sameFile)
    {
        var a = ReadFiles(source);
        var b = ReadFiles(twin);
        var twins = 0;
        foreach (var pair in a)
        {
            if (KeyOf(b, pair.Key) is not { } key)
                return false;
            var value = JsonString(b[key]);
            var mine = JsonString(pair.Value);
            if (SamePath(mine, value))
                continue;
            if (!IsTwinPath(value))
                return false;
            if (!IsClip(pair.Key) && !InNoSounds(value) && (sameFile is null || mine is null || !sameFile(mine, value!)))
                return false;
            twins++;
        }
        return twins > 0 && a.Count == b.Count && SameExtras(source, twin);
    }

    private static bool InNoSounds(string? relative)
        => relative is not null && ("/" + relative.Trim().Replace('\\', '/')).Contains("/no_sounds/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Compares two files of the mod at <paramref name="modRoot"/> by their bytes, for <see cref="Place"/>, <see cref="Unplace"/> and
    /// <see cref="Twins"/>; a file that can't be read is not the same.
    /// </summary>
    internal static Func<string, string, bool> SameFileIn(string modRoot) => (left, right) =>
    {
        try
        {
            var a = new FileInfo(Studio.Services.Project.PathNormalizer.ToDiskPath(modRoot, left));
            var b = new FileInfo(Studio.Services.Project.PathNormalizer.ToDiskPath(modRoot, right));
            return a.Exists && b.Exists && a.Length == b.Length && File.ReadAllBytes(a.FullName).AsSpan().SequenceEqual(File.ReadAllBytes(b.FullName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    };

    /// <summary>Whether <paramref name="option"/> is a twin option of another option of <paramref name="group"/> (see <see cref="TiedTo"/> for <paramref name="sameFile"/>).</summary>
    internal static bool IsTwinOption(JsonObject group, JsonObject option, Func<string, string, bool>? sameFile = null) => SourceOf(group, option, sameFile) is not null;

    /// <summary>Whether <paramref name="group"/> is <paramref name="meta"/>'s Sounds and effects switch.</summary>
    internal static bool IsSwitch(JsonObject meta, JsonObject group) => ReferenceEquals(Toggle(meta).Group, group);

    /// <summary>The option <paramref name="twin"/> is the twin option of (<see cref="OwnTwin"/>), or null when it is no twin option.</summary>
    private static JsonObject? SourceOf(JsonObject group, JsonObject twin, Func<string, string, bool>? sameFile)
    {
        var name = (JsonString(twin["Name"]) ?? "").Trim();
        var stem = name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? name[..^Suffix.Length]
            : Numbered.Match(name) is { Success: true } match ? match.Groups[1].Value : null;
        return stem is not null && FindOption(group, stem) is { } source && source != twin && OwnTwin(group, source, sameFile).Twin == twin ? source : null;
    }

    /// <summary>
    /// Whether a twin option's mapping is a twin: a path inside a no_sounds folder, as every twin is written, or inside the folder
    /// Penumbra's Normalize Mod moves a twin option's or the Off option's files to ("{group}/{option} (no sounds)/", "Sounds and
    /// effects/Off/"). A file the option maps elsewhere since is not one, so a copy from the option again doesn't keep it stale.
    /// </summary>
    internal static bool IsTwinPath(string? relative)
    {
        if (relative is null)
            return false;
        var path = "/" + relative.Trim().Replace('\\', '/');
        return path.Contains("/no_sounds/", StringComparison.OrdinalIgnoreCase) || Normalized.IsMatch(path);
    }

    private static readonly Regex Normalized = new("/[^/]*" + Regex.Escape(Suffix) + @"( \d+)?/|/" + Regex.Escape(Group) + @"( \d+)?/" + Off + "/",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="gamePath"/> is a clip's, the only kind of file a twin stands in for.</summary>
    private static bool IsClip(string gamePath) => gamePath.Trim().EndsWith(".pap", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes <paramref name="twin"/> map, swap and manipulate everything <paramref name="source"/> does.</summary>
    private static void Copy(JsonObject source, JsonObject twin)
    {
        twin["Files"] = ReadFiles(source).DeepClone();
        twin["FileSwaps"] = (source["FileSwaps"] as JsonObject)?.DeepClone() ?? new JsonObject();
        twin["Manipulations"] = CloneManipulations(source["Manipulations"] as JsonArray);
    }

    /// <summary>
    /// Copies <paramref name="source"/> into its twin option again, keeping each twin it maps for a clip the source still maps. Other
    /// files in a twin's folder (copies Normalize Mod made of the source's) take the source's again.
    /// </summary>
    private static void Recopy(JsonObject source, JsonObject twin)
    {
        var old = ReadFiles(twin);
        Copy(source, twin);
        var files = (JsonObject)twin["Files"]!;
        foreach (var pair in old)
            if (IsClip(pair.Key) && IsTwinPath(JsonString(pair.Value)) && KeyOf(files, pair.Key) is { } key && !SamePath(JsonString(files[key]), JsonString(pair.Value)))
                files[key] = JsonString(pair.Value);
    }

    /// <summary>Whether two options map, swap and manipulate the same, compared as Penumbra may rewrite them.</summary>
    private static bool SameOption(JsonObject left, JsonObject right)
    {
        var a = ReadFiles(left);
        var b = ReadFiles(right);
        return a.Count == b.Count && a.All(pair => KeyOf(b, pair.Key) is { } key && SamePath(JsonString(pair.Value), JsonString(b[key]))) &&
               SameExtras(left, right);
    }

    private static bool SameExtras(JsonObject left, JsonObject right)
        => ModMetadata.Canonical(left["FileSwaps"] as JsonObject ?? new JsonObject()) == ModMetadata.Canonical(right["FileSwaps"] as JsonObject ?? new JsonObject()) &&
           ModMetadata.Canonical(left["Manipulations"] as JsonArray ?? new JsonArray()) == ModMetadata.Canonical(right["Manipulations"] as JsonArray ?? new JsonArray());

    private static bool Empty(JsonObject group) => (group["Options"] as JsonArray)?.OfType<JsonObject>().All(Bare) ?? true;

    /// <summary>Whether <paramref name="option"/> maps, swaps and manipulates nothing.</summary>
    private static bool Bare(JsonObject option) => ReadFiles(option).Count == 0 && NoExtras(option);

    private static bool NoExtras(JsonObject option)
        => ((option["FileSwaps"] as JsonObject)?.Count ?? 0) == 0 && ((option["Manipulations"] as JsonArray)?.Count ?? 0) == 0;

    /// <summary>The container's files, or an empty object (not added to it) when it has none.</summary>
    internal static JsonObject ReadFiles(JsonObject container) => container["Files"] as JsonObject ?? new JsonObject();

    /// <summary>The container's files, added to it when it has none, for writing.</summary>
    private static JsonObject Files(JsonObject container)
    {
        if (container["Files"] is not JsonObject files)
            container["Files"] = files = new JsonObject();
        return files;
    }

    private static string? KeyOf(JsonObject files, string gamePath)
        => files.Select(pair => pair.Key).FirstOrDefault(key => ModPaths.SameGamePath(key, gamePath));

    private static bool SamePath(string? left, string? right)
        => left is null || right is null ? left is null && right is null : ModPaths.SameGamePath(left.Trim().TrimStart('/', '\\'), right.Trim().TrimStart('/', '\\'));

    private static bool IsType(JsonObject group, string type) => string.Equals(JsonString(group["Type"]), type, StringComparison.OrdinalIgnoreCase);

    internal static JsonArray Groups(JsonObject meta)
    {
        if (meta["Groups"] is not JsonArray groups)
            meta["Groups"] = groups = new JsonArray();
        return groups;
    }

    private static JsonObject? FindGroup(JsonObject meta, string name)
        => (meta["Groups"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(group =>
            string.Equals(JsonString(group["Name"])?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static JsonObject? FindOption(JsonObject group, string name)
        => (group["Options"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(option =>
            string.Equals(JsonString(option["Name"])?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
}
