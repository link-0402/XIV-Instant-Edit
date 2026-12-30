using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Penumbra 1.7's mod metadata (meta.json FileVersion 4): reading and writing it, and the game paths,
/// options and files it maps.
/// </summary>
internal static class ModMetadata
{
    internal static JsonObject LoadV4ModMetadata(string modRoot)
    {
        const string compatibilityError =
            "Unsupported Penumbra mod metadata. Update and reload this mod in Penumbra 1.7.1.0 or newer, then retry.";
        var path = Path.Combine(modRoot, "meta.json");
        if (!File.Exists(path))
            throw new InvalidDataException(compatibilityError);
        JsonObject meta;
        try
        {
            meta = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new InvalidDataException(compatibilityError);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(compatibilityError, error);
        }
        if (JsonInt(meta["FileVersion"]) != 4)
            throw new InvalidDataException(compatibilityError);
        return meta;
    }

    /// <summary>
    /// Read Penumbra 1.7's stable mod identifier without making metadata validity a
    /// prerequisite for legacy imports. A missing or malformed identifier is treated
    /// as unavailable so callers can retain the pre-1.7 directory-key behavior.
    /// </summary>
    internal static Guid? ReadModStableIdentifier(string modRoot)
    {
        try
        {
            var root = NormalizePhysicalPath(modRoot);
            if (root is null)
                return null;
            if (string.Equals(Path.GetFileName(root), "Files", StringComparison.OrdinalIgnoreCase))
                root = Directory.GetParent(root)?.FullName;
            if (root is null)
                return null;

            var path = Path.Combine(root, "meta.json");
            if (!File.Exists(path))
                return null;
            var meta = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (JsonInt(meta?["FileVersion"]) != 4 ||
                !Guid.TryParse(meta?["Identifier"]?.GetValue<string>(), out var identifier) ||
                identifier == Guid.Empty)
                return null;
            return identifier;
        }
        catch
        {
            return null;
        }
    }

    internal static Guid? ReadModStableIdentifierForRegression(string modRoot)
        => ReadModStableIdentifier(modRoot);

    /// <summary>The author of new mods when Settings names none.</summary>
    internal const string DefaultAuthor = "XIV Instant Edit";

    /// <summary>The author written into a new mod: <paramref name="author"/> from Settings, else <see cref="DefaultAuthor"/>.</summary>
    internal static string AuthorOrDefault(string? author) => string.IsNullOrWhiteSpace(author) ? DefaultAuthor : author.Trim();

    internal static JsonObject CreateV4ModMetadata(
        string name,
        string author,
        string description,
        string version,
        JsonObject defaultData)
        => new()
        {
            ["FileVersion"] = 4,
            ["Identifier"] = Guid.NewGuid().ToString("D"),
            ["LastWrite"] = DateTime.UtcNow.ToString("O"),
            ["Name"] = name,
            ["Author"] = author,
            ["Description"] = description,
            ["Version"] = version,
            ["DefaultData"] = defaultData,
            ["Groups"] = new JsonArray(),
        };

    internal static void TouchV4ModMetadata(JsonObject meta)
    {
        if (JsonInt(meta["FileVersion"]) != 4)
            throw new InvalidDataException("Only Penumbra FileVersion 4 metadata can be updated.");
        meta["LastWrite"] = DateTime.UtcNow.ToString("O");
    }

    internal sealed record ModMappings(
        IReadOnlyDictionary<string, string?> GamePaths,
        IReadOnlyDictionary<string, string> OptionLabels,
        IReadOnlyDictionary<string, IReadOnlyList<string>> OptionMemberships,
        IReadOnlyDictionary<string, IReadOnlyList<string>> AllGamePaths);

    internal static ModMappings ReadModMappings(string modRoot)
    {
        var meta = LoadV4ModMetadata(modRoot);
        var gamePathsByModPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var labelsByPath = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        var membershipsByPath = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        // Every game path each file is mapped to: GamePaths keeps only one, null for several.
        var allByModPath = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);

        void AddFileMappings(JsonNode? container, string label, IEnumerable<string> membershipValues)
        {
            if (container is not JsonObject value || value["Files"] is not JsonObject files)
                return;
            var stableMemberships = membershipValues.ToArray();

            foreach (var file in files)
            {
                var relativePath = JsonString(file.Value);
                if (string.IsNullOrWhiteSpace(relativePath))
                    continue;

                var gamePath = NormalizeCanonicalGamePath(file.Key);
                if (gamePath.Length > 0)
                {
                    foreach (var key in ModPathKeys(relativePath))
                    {
                        if (!gamePathsByModPath.TryGetValue(key, out var existing))
                            gamePathsByModPath[key] = gamePath;
                        else if (existing is not null && !SameGamePath(existing, gamePath))
                            gamePathsByModPath[key] = null;
                        if (!allByModPath.TryGetValue(key, out var all))
                            allByModPath[key] = all = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                        all.Add(gamePath);
                    }
                }

                foreach (var key in ModPathKeys(relativePath))
                {
                    if (!labelsByPath.TryGetValue(key, out var labels))
                        labelsByPath[key] = labels = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    labels.Add(label);
                    if (!membershipsByPath.TryGetValue(key, out var memberships))
                        membershipsByPath[key] = memberships = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var membership in stableMemberships)
                        memberships.Add(membership);
                }
            }
        }

        void AddGroup(JsonNode? group)
        {
            if (group is not JsonObject value)
                return;

            var groupName = JsonString(value["Name"]);
            if (string.IsNullOrWhiteSpace(groupName))
                groupName = "Unnamed group";
            var groupId = ReadGuid(value["Id"]);

            var options = value["Options"] as JsonArray;
            if (options is not null)
            {
                for (var optionIndex = 0; optionIndex < options.Count; optionIndex++)
                {
                    if (options[optionIndex] is not JsonObject option)
                        continue;
                    var optionName = JsonString(option["Name"]);
                    var label = string.IsNullOrWhiteSpace(optionName)
                        ? groupName
                        : $"{groupName}: {optionName}";
                    var optionId = ReadGuid(option["Id"]);
                    if (groupId is null || optionId is null)
                        continue;
                    AddFileMappings(option, label,
                        [$"option:{groupId.Value:D}:{optionId.Value:D}"]);
                }
            }

            if (value["Containers"] is JsonArray containers)
            {
                for (var containerIndex = 0; containerIndex < containers.Count; containerIndex++)
                {
                    if (containers[containerIndex] is not JsonObject container)
                        continue;
                    if (groupId is null)
                        continue;
                    var selectedOptions = (options ?? [])
                        .Select((option, optionIndex) => (Option: option as JsonObject, Index: optionIndex))
                        .Where(item => item.Option is not null && item.Index < 31 &&
                                       (containerIndex & (1 << item.Index)) != 0)
                        .Select(item => (Name: JsonString(item.Option!["Name"]), Id: ReadGuid(item.Option["Id"])))
                        .Where(item => item.Id is not null)
                        .ToArray();
                    var selectedNames = selectedOptions.Select(item => item.Name)
                        .Where(name => !string.IsNullOrWhiteSpace(name));
                    var labelSuffix = string.Join(" + ", selectedNames);
                    var label = labelSuffix.Length == 0 ? groupName : $"{groupName}: {labelSuffix}";
                    AddFileMappings(container, label, selectedOptions.Select(item =>
                        $"option:{groupId.Value:D}:{item.Id!.Value:D}"));
                }
            }
        }

        AddFileMappings(meta["DefaultData"], "Default", ["default"]);
        if (meta["Groups"] is JsonArray metaGroups)
            foreach (var group in metaGroups)
                AddGroup(group);

        return new ModMappings(
            gamePathsByModPath,
            labelsByPath.ToDictionary(
                pair => pair.Key,
                pair => string.Join(" | ", pair.Value),
                StringComparer.OrdinalIgnoreCase),
            membershipsByPath.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase),
            allByModPath.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase));
    }

    internal static string CanonicalGamePathFor(
        string relativePath,
        IReadOnlyDictionary<string, string?> mappings)
    {
        foreach (var key in ModPathKeys(relativePath))
            if (mappings.TryGetValue(key, out var gamePath) && gamePath is not null)
                return gamePath;

        return NormalizeCanonicalGamePath(relativePath);
    }

    internal static string NormalizeCanonicalGamePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        if (normalized.StartsWith("Files/", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[6..];
        return normalized;
    }

    internal static string OptionMappingFor(string relativePath, IReadOnlyDictionary<string, string> mappings)
    {
        foreach (var key in ModPathKeys(relativePath))
            if (mappings.TryGetValue(key, out var label))
                return label;
        return "Unmapped";
    }

    internal static IReadOnlyList<string> OptionMembershipsFor(
        string relativePath,
        IReadOnlyDictionary<string, IReadOnlyList<string>> mappings)
    {
        foreach (var key in ModPathKeys(relativePath))
            if (mappings.TryGetValue(key, out var memberships))
                return memberships;
        return Array.Empty<string>();
    }

    internal static IEnumerable<string> ModPathKeys(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        if (normalized.Length == 0)
            yield break;

        yield return normalized;
        if (normalized.StartsWith("Files/", StringComparison.OrdinalIgnoreCase))
            yield return normalized[6..];
        else
            yield return "Files/" + normalized;
    }

    /// <summary>
    /// Repoint every mapping of <paramref name="gamePath"/> to <paramref name="oldRelativePath"/>
    /// so it resolves to <paramref name="newRelativePath"/> instead. A mod can offer
    /// the same override from several mutually exclusive options, so every
    /// DefaultData, group, option, and container mapping that matches is updated
    /// together. Returns true when some other game path still maps to the old
    /// physical file, meaning the caller must not delete it. With <paramref name="owner"/>,
    /// only the containers that map its game path to one of its files are repointed (an option's
    /// own, as <see cref="OptionMappedFiles"/> reads them): any other mapping of the old file keeps it. With
    /// <paramref name="every"/> the file's mappings at other game paths are repointed too, so none is left.
    /// </summary>
    internal static bool RenameAnimationFileMapping(string modRoot, string gamePath, string oldRelativePath, string newRelativePath,
        (string GamePath, IReadOnlyCollection<string> Files)? owner = null, bool every = false)
    {
        var oldNormalized = oldRelativePath.Replace('\\', '/').Trim();
        var renamed = false;
        var stillReferenced = false;
        var ownerFiles = owner?.Files.Select(NormalizedModFile).ToArray();

        void Visit(JsonObject? container)
        {
            if (container?["Files"] is not JsonObject files) return;
            var own = owner is not { } named || files.Any(pair => SameGamePath(pair.Key, named.GamePath) &&
                ownerFiles!.Contains(NormalizedModFile(JsonString(pair.Value)), StringComparer.OrdinalIgnoreCase));
            foreach (var pair in files.ToArray())
            {
                var value = JsonString(pair.Value);
                if (string.IsNullOrWhiteSpace(value) ||
                    !string.Equals(value.Replace('\\', '/').Trim(), oldNormalized, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Written with the separators the mod used, so undoing the rename gives back exactly what was there.
                if (own && (every || SameGamePath(pair.Key, gamePath))) { files[pair.Key] = SeparatorsLike(value, newRelativePath); renamed = true; }
                else stillReferenced = true;
            }
        }

        // Read, changed and written under the gate every writer of a mod's meta.json takes, so a Studio save isn't lost.
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            Visit(meta["DefaultData"] as JsonObject);
            if (meta["Groups"] is JsonArray groups)
                foreach (var group in groups.OfType<JsonObject>())
                {
                    Visit(group);
                    if (group["Options"] is JsonArray options)
                        foreach (var option in options.OfType<JsonObject>()) Visit(option);
                    if (group["Containers"] is JsonArray containers)
                        foreach (var container in containers.OfType<JsonObject>()) Visit(container);
                }

            if (!renamed) throw new InvalidDataException($"{gamePath} is no longer mapped to {oldRelativePath} in this mod.");
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
        return stillReferenced;
    }

    /// <summary>The game paths <paramref name="meta"/> maps to the mod's file <paramref name="relativePath"/> in any DefaultData, group, option or container, each once.</summary>
    internal static IReadOnlyList<string> GamePathsOf(JsonObject meta, string relativePath) =>
        [.. AnimationMappingContainers(meta).SelectMany(files => files)
            .Where(pair => string.Equals(NormalizedModFile(JsonString(pair.Value)), NormalizedModFile(relativePath), StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary><paramref name="path"/> with backslashes when <paramref name="like"/> has them and no forward slashes, else as it is.</summary>
    internal static string SeparatorsLike(string like, string path) =>
        like.Contains('\\') && !like.Contains('/') ? path.Replace('/', '\\') : path;

    /// <summary>Whether a DefaultData, group, option or container of the mod maps <paramref name="gamePath"/> to a file.</summary>
    internal static bool ModMapsGamePath(string modRoot, string gamePath)
    {
        try { return AnimationMappingContainers(LoadV4ModMetadata(modRoot)).Any(files => files.Any(pair => SameGamePath(pair.Key, gamePath))); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Whether a DefaultData, group, option or container of <paramref name="meta"/> maps <paramref name="gamePath"/> to a file, an off option's too.</summary>
    internal static bool MapsGamePath(JsonObject meta, string gamePath) =>
        AnimationMappingContainers(meta).Any(files => files.Any(pair => SameGamePath(pair.Key, gamePath)));

    /// <summary>
    /// Whether every DefaultData, group, option or container of <paramref name="meta"/> that maps <paramref name="gamePath"/> to
    /// <paramref name="file"/> maps <paramref name="ownerGamePath"/> to <paramref name="ownerFile"/> too: the file goes only with that owner's
    /// file, so writing it over changes nothing another option plays. False when none maps it there.
    /// </summary>
    internal static bool MappedOnlyBeside(JsonObject meta, string gamePath, string file, string ownerGamePath, string ownerFile)
    {
        static bool Maps(JsonObject files, string path, string to) => files.Any(pair => SameGamePath(pair.Key, path) &&
            string.Equals(NormalizedModFile(JsonString(pair.Value)), NormalizedModFile(to), StringComparison.OrdinalIgnoreCase));
        var holders = AnimationMappingContainers(meta).Where(files => Maps(files, gamePath, file)).ToList();
        return holders.Count > 0 && holders.All(files => Maps(files, ownerGamePath, ownerFile));
    }

    /// <summary>
    /// The mod's meta.json, read under the gate every writer of it takes, for several questions of one save
    /// (<see cref="OwnerContainersMap"/>); null when it can't be read. Reads a file: off the framework thread.
    /// </summary>
    internal static JsonObject? ReadV4ModMetadata(string modRoot)
    {
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
                return LoadV4ModMetadata(modRoot);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// Whether some and whether every container of <paramref name="meta"/> that maps <paramref name="ownerGamePath"/> (but the Sounds and
    /// effects switch's, as <see cref="AddAnimationResourceMappings"/> fills them) maps <paramref name="gamePath"/> too, to any file; neither
    /// when none maps the owner.
    /// </summary>
    internal static (bool Some, bool Every) OwnerContainersMap(JsonObject? meta, string ownerGamePath, string gamePath)
    {
        var owners = meta == null ? [] : OwnerContainers(meta, AnimationMappingContainers(meta).ToArray(), ownerGamePath, null);
        var mapping = owners.Count(files => files.Any(pair => SameGamePath(pair.Key, gamePath)));
        return (mapping > 0, owners.Length > 0 && mapping == owners.Length);
    }

    /// <summary>
    /// The Files objects of <paramref name="containers"/> that map <paramref name="ownerGamePath"/> (to <paramref name="ownerFile"/>, when
    /// given), but the Sounds and effects switch's: its Off option maps the owner to its silent twin, and only the switch fills it.
    /// </summary>
    private static JsonObject[] OwnerContainers(JsonObject meta, JsonObject[] containers, string ownerGamePath, string? ownerFile)
    {
        var switchFiles = new HashSet<JsonObject>(SilentTwinMeta.SwitchOptions(meta).Select(option => option["Files"]).OfType<JsonObject>(),
            ReferenceEqualityComparer.Instance);
        return containers.Where(files => !switchFiles.Contains(files) && files.Any(pair => SameGamePath(pair.Key, ownerGamePath) &&
            (ownerFile == null || string.Equals(NormalizedModFile(JsonString(pair.Value)), NormalizedModFile(ownerFile),
                StringComparison.OrdinalIgnoreCase))))
            .ToArray();
    }

    /// <summary>Whether a DefaultData, group, option or container of the mod maps a game path other than <paramref name="gamePaths"/>.</summary>
    internal static bool MapsOtherGamePaths(string modRoot, IReadOnlyCollection<string> gamePaths) =>
        AnimationMappingContainers(LoadV4ModMetadata(modRoot)).Any(files => files.Any(pair => !gamePaths.Any(path => SameGamePath(pair.Key, path))));

    /// <summary>Whether a DefaultData, group, option or container of the mod maps any game path to <paramref name="relativePath"/>.</summary>
    internal static bool MapsFile(string modRoot, string relativePath) =>
        AnimationMappingContainers(LoadV4ModMetadata(modRoot)).Any(files => files.Any(pair => JsonString(pair.Value) is { } value && SameRelative(value, relativePath)));

    /// <summary>
    /// The mod-relative files the DefaultData, groups, options and containers of the mod map
    /// <paramref name="gamePath"/> to, each once, in the order they come.
    /// </summary>
    internal static IReadOnlyList<string> AnimationMappedFiles(string modRoot, string gamePath)
    {
        var result = new List<string>();
        foreach (var files in AnimationMappingContainers(LoadV4ModMetadata(modRoot)))
            foreach (var pair in files)
                if (SameGamePath(pair.Key, gamePath) && NormalizedModFile(JsonString(pair.Value)) is { Length: > 0 } file &&
                    !result.Contains(file, StringComparer.OrdinalIgnoreCase))
                    result.Add(file);
        return result;
    }

    /// <summary>
    /// The mod-relative files the options that map <paramref name="ownerGamePath"/> to <paramref name="ownerFile"/> (that file's own
    /// DefaultData, options and containers) map <paramref name="gamePath"/> to, each once: what the mod's other options map doesn't count.
    /// </summary>
    internal static IReadOnlyList<string> OptionMappedFiles(string modRoot, string ownerGamePath, string ownerFile, string gamePath)
    {
        var owner = NormalizedModFile(ownerFile);
        var result = new List<string>();
        foreach (var files in AnimationMappingContainers(LoadV4ModMetadata(modRoot)))
            if (files.Any(pair => SameGamePath(pair.Key, ownerGamePath) && string.Equals(NormalizedModFile(JsonString(pair.Value)), owner, StringComparison.OrdinalIgnoreCase)))
                foreach (var pair in files)
                    if (SameGamePath(pair.Key, gamePath) && NormalizedModFile(JsonString(pair.Value)) is { Length: > 0 } file &&
                        !result.Contains(file, StringComparer.OrdinalIgnoreCase))
                        result.Add(file);
        return result;
    }

    /// <summary>
    /// Whether no container that can play beside the options mapping <paramref name="ownerGamePath"/> to <paramref name="ownerFile"/> maps
    /// <paramref name="gamePath"/> to <paramref name="file"/> too: a rename of that file in those options then leaves nothing else giving it.
    /// Those options themselves, the other options of a Single group one of them is in (never on with it) and the Sounds and effects
    /// switch's (only the switch fills them) don't count; the default data, other groups' options and a Multi group's other options do.
    /// </summary>
    internal static bool OnlyOwnerOptionsMap(string modRoot, string ownerGamePath, string ownerFile, string gamePath, string file)
    {
        var meta = LoadV4ModMetadata(modRoot);
        var (owner, mapped) = (NormalizedModFile(ownerFile), NormalizedModFile(file));
        static bool Maps(JsonObject files, string path, string to) => files.Any(pair => SameGamePath(pair.Key, path) &&
            string.Equals(NormalizedModFile(JsonString(pair.Value)), to, StringComparison.OrdinalIgnoreCase));
        var apart = new HashSet<JsonObject>(SilentTwinMeta.SwitchOptions(meta).Select(option => option["Files"]).OfType<JsonObject>(),
            ReferenceEqualityComparer.Instance);
        if (meta["Groups"] is JsonArray groups)
            foreach (var group in groups.OfType<JsonObject>())
                if (string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase) && group["Options"] is JsonArray options &&
                    options.OfType<JsonObject>().Select(option => option["Files"]).OfType<JsonObject>().ToArray() is var files &&
                    files.Any(option => Maps(option, ownerGamePath, owner)))
                    apart.UnionWith(files);
        return AnimationMappingContainers(meta).Where(files => Maps(files, gamePath, mapped))
            .All(files => apart.Contains(files) || Maps(files, ownerGamePath, owner));
    }

    /// <summary>
    /// Every game path the DefaultData, groups, options and containers of the mod map that <paramref name="wanted"/> takes, each
    /// with its mod-relative file, in the order they come, read under the gate every writer of meta.json takes. With
    /// <paramref name="beside"/>, only those of the containers that map that game path too.
    /// </summary>
    internal static IReadOnlyList<(string GamePath, string RelativePath)> MappedFilesWhere(string modRoot, Func<string, bool> wanted, string? beside = null)
    {
        JsonObject meta;
        lock (Studio.Services.Project.ModFiles.Gate)
            meta = LoadV4ModMetadata(modRoot);
        var result = new List<(string, string)>();
        foreach (var files in AnimationMappingContainers(meta).Where(files => beside == null || files.Any(pair => SameGamePath(pair.Key, beside))))
            foreach (var pair in files)
                if (wanted(pair.Key) && NormalizedModFile(JsonString(pair.Value)) is { Length: > 0 } file)
                    result.Add((pair.Key, file));
        return result;
    }

    /// <summary>
    /// The mod-relative file the mod maps <paramref name="gamePath"/> to beside <paramref name="ownerFile"/>:
    /// from a container that maps <paramref name="ownerGamePath"/> to that file, else <paramref name="loadedFile"/>
    /// (the full path the character loads) when it lies in <paramref name="modRoot"/>, as that is the option turned on,
    /// else the first mapping (default files come first); null when the mod doesn't map it or can't be read.
    /// </summary>
    internal static string? MappedFileBeside(string modRoot, string ownerGamePath, string ownerFile, string gamePath, string? loadedFile = null)
    {
        try
        {
            var containers = AnimationMappingContainers(LoadV4ModMetadata(modRoot)).ToList();
            var owner = NormalizedModFile(ownerFile);
            string? In(JsonObject files) => files.Where(pair => SameGamePath(pair.Key, gamePath))
                .Select(pair => NormalizedModFile(JsonString(pair.Value))).FirstOrDefault(file => file is { Length: > 0 });
            foreach (var files in containers)
                if (files.Any(pair => SameGamePath(pair.Key, ownerGamePath) && string.Equals(NormalizedModFile(JsonString(pair.Value)), owner, StringComparison.OrdinalIgnoreCase))
                    && In(files) is { } beside)
                    return beside;
            if (loadedFile != null && Path.IsPathRooted(loadedFile) && PathRules.IsPathWithin(loadedFile, modRoot)
                && !PathRules.SamePhysicalPath(loadedFile, modRoot))
                return NormalizedModFile(Path.GetRelativePath(Path.GetFullPath(modRoot), Path.GetFullPath(loadedFile)));
            return containers.Select(In).FirstOrDefault(file => file != null);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The mod-relative file the mod's default data maps <paramref name="gamePath"/> to, as meta.json writes it; null when the default
    /// data doesn't map it. Read under the gate every writer of meta.json takes.
    /// </summary>
    internal static string? DefaultFileMapping(string modRoot, string gamePath)
    {
        JsonObject meta;
        lock (Studio.Services.Project.ModFiles.Gate)
            meta = LoadV4ModMetadata(modRoot);
        return DefaultFileMapping(meta, gamePath);
    }

    /// <summary><see cref="DefaultFileMapping(string, string)"/> in meta.json read already.</summary>
    internal static string? DefaultFileMapping(JsonObject meta, string gamePath) =>
        meta["DefaultData"] is JsonObject defaults && defaults["Files"] is JsonObject files
            ? files.Where(pair => SameGamePath(pair.Key, gamePath)).Select(pair => JsonString(pair.Value)).FirstOrDefault(file => !string.IsNullOrWhiteSpace(file))
            : null;

    [return: NotNullIfNotNull(nameof(value))]
    private static string? NormalizedModFile(string? value) => value?.Replace('\\', '/').Trim().TrimStart('/');

    /// <summary>A game path as <see cref="SameGamePath"/> compares it, for a dictionary that ignores case.</summary>
    private static string GamePathKey(string gamePath) => gamePath.Replace('\\', '/');

    /// <summary>
    /// Map <paramref name="gamePath"/> to <paramref name="relativePath"/> in every DefaultData,
    /// group, option and container that maps <paramref name="ownerGamePath"/>, so a file an
    /// animation edit added (an imported sound) plays wherever that animation does, or a copy
    /// wherever its original is. Refuses when the mod already maps <paramref name="gamePath"/> anywhere
    /// to another file; a mapping to this same file is kept as it is (a save made again).
    /// With <paramref name="ownerFile"/>, only where the owner is that mod-relative file: a copy made
    /// from one of the files a mod's options map its original to. Then only those must not map
    /// <paramref name="gamePath"/> yet, since the other files' own copies take it in the others.
    /// </summary>
    internal static void AddAnimationResourceMapping(string modRoot, string ownerGamePath, string gamePath, string relativePath,
        string? ownerFile = null) => AddAnimationResourceMappings(modRoot, ownerGamePath, [(gamePath, relativePath)], ownerFile);

    /// <summary>
    /// <see cref="AddAnimationResourceMapping"/> for several game paths at once, in one write of meta.json: a file
    /// and the game paths that share it (a prop material's 256 version folders). Nothing is written when one is refused.
    /// With <paramref name="fillOnly"/> (a library file copied into the mod, which it holds beside its owner) nothing is refused:
    /// only the owner's containers that don't map a game path yet get it, whatever the mod maps there elsewhere.
    /// </summary>
    internal static void AddAnimationResourceMappings(string modRoot, string ownerGamePath,
        IReadOnlyList<(string GamePath, string RelativePath)> mappings, string? ownerFile = null, bool fillOnly = false)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            var containers = AnimationMappingContainers(meta).ToArray();
            var owners = OwnerContainers(meta, containers, ownerGamePath, ownerFile);
            // By game path as SameGamePath compares them, so a mod with thousands of files is read once per container.
            var wanted = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (gamePath, relativePath) in mappings)
                if (!wanted.TryAdd(GamePathKey(gamePath), NormalizedModFile(relativePath)))
                    throw new InvalidDataException($"{gamePath} is mapped twice.");
            foreach (var files in fillOnly ? Array.Empty<JsonObject>() : ownerFile == null ? containers : owners)
                foreach (var pair in files)
                    if (wanted.TryGetValue(GamePathKey(pair.Key), out var file) &&
                        !string.Equals(NormalizedModFile(JsonString(pair.Value)), file, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"The mod already maps {pair.Key}.");
            if (owners.Length == 0) throw new InvalidDataException($"The mod no longer maps {ownerGamePath}{(ownerFile == null ? "" : $" to {ownerFile}")}.");
            foreach (var files in owners)
            {
                var mapped = files.Select(pair => GamePathKey(pair.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (gamePath, relativePath) in mappings)
                    if (!mapped.Contains(GamePathKey(gamePath)))
                        files[gamePath] = relativePath;
            }
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
    }

    /// <summary>
    /// Undo <see cref="AddAnimationResourceMapping"/>: drop every mapping of <paramref name="gamePath"/>
    /// to <paramref name="relativePath"/>. Nothing to drop is fine, since a failed commit rolls back
    /// before it mapped anything.
    /// </summary>
    internal static void RemoveAnimationResourceMapping(string modRoot, string gamePath, string relativePath)
        => RemoveAnimationResourceMappings(modRoot, [(gamePath, relativePath)]);

    /// <summary><see cref="RemoveAnimationResourceMapping"/> for several game paths at once, in one write of meta.json.</summary>
    internal static void RemoveAnimationResourceMappings(string modRoot, IReadOnlyList<(string GamePath, string RelativePath)> mappings)
    {
        var dropped = new HashSet<(string, string)>(mappings.Select(m => (GamePathKey(m.GamePath).ToUpperInvariant(),
            m.RelativePath.Replace('\\', '/').Trim().ToUpperInvariant())));
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            var removed = false;
            foreach (var files in AnimationMappingContainers(meta))
                foreach (var pair in files.ToArray())
                    if (JsonString(pair.Value) is { } value &&
                        dropped.Contains((GamePathKey(pair.Key).ToUpperInvariant(), value.Replace('\\', '/').Trim().ToUpperInvariant())))
                    {
                        files.Remove(pair.Key);
                        removed = true;
                    }
            if (!removed) return;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
    }

    /// <summary>
    /// Maps <paramref name="gamePath"/> to <paramref name="relativePath"/> in the mod's default data, in one write of
    /// meta.json: a library's file for a face folder it had none for. Refuses when the mod maps that game path anywhere.
    /// </summary>
    internal static void AddDefaultFileMapping(string modRoot, string gamePath, string relativePath)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            if (AnimationMappingContainers(meta).Any(files => files.Any(pair => SameGamePath(pair.Key, gamePath))))
                throw new InvalidDataException($"The mod already maps {gamePath}.");
            if (meta["DefaultData"] is not JsonObject defaults) meta["DefaultData"] = defaults = new JsonObject();
            if (defaults["Files"] is not JsonObject files) defaults["Files"] = files = new JsonObject();
            files[gamePath] = relativePath;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
    }

    /// <summary>
    /// A library's files in one write of meta.json: each game path to its new file (<c>To</c>), in place of the file it maps now
    /// (<c>From</c>) wherever it is mapped so, as <see cref="RenameAnimationFileMapping"/> does, or in the default data when it had none
    /// (<c>From</c> null), as <see cref="AddDefaultFileMapping"/> does. Refuses, writing nothing, when a path no longer maps its old file
    /// or maps one already. Returns the old files no game path maps any more.
    /// </summary>
    internal static IReadOnlyList<string> MapLibraryFiles(string modRoot, IReadOnlyList<(string GamePath, string? From, string To)> mappings)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            foreach (var (gamePath, from, to) in mappings)
            {
                if (from == null)
                {
                    if (AnimationMappingContainers(meta).Any(files => files.Any(pair => SameGamePath(pair.Key, gamePath))))
                        throw new InvalidDataException($"The mod already maps {gamePath}.");
                    if (meta["DefaultData"] is not JsonObject defaults) meta["DefaultData"] = defaults = new JsonObject();
                    if (defaults["Files"] is not JsonObject added) defaults["Files"] = added = new JsonObject();
                    added[gamePath] = to;
                    continue;
                }
                var renamed = false;
                foreach (var files in AnimationMappingContainers(meta))
                    foreach (var pair in files.ToArray())
                        if (SameGamePath(pair.Key, gamePath) && JsonString(pair.Value) is { } value && SameRelative(value, from))
                        {
                            files[pair.Key] = SeparatorsLike(value, to);
                            renamed = true;
                        }
                if (!renamed) throw new InvalidDataException($"{gamePath} is no longer mapped to {from} in this mod.");
            }
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
            var mapped = AnimationMappingContainers(meta).SelectMany(files => files.Select(pair => JsonString(pair.Value)))
                .OfType<string>().ToArray();
            return [.. mappings.Select(m => m.From).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(from => !mapped.Any(value => SameRelative(value, from)))];
        }
    }

    /// <summary>
    /// Undoes <see cref="MapLibraryFiles"/> in one write of meta.json: each game path back to its old file, or its mapping to the new
    /// file dropped. A path put back already is left as it is.
    /// </summary>
    internal static void UnmapLibraryFiles(string modRoot, IReadOnlyList<(string GamePath, string? From, string To)> mappings)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            var changed = false;
            foreach (var files in AnimationMappingContainers(meta))
                foreach (var pair in files.ToArray())
                    if (JsonString(pair.Value) is { } value &&
                        mappings.FirstOrDefault(m => SameGamePath(pair.Key, m.GamePath) && SameRelative(value, m.To)) is { GamePath: not null } undone)
                    {
                        if (undone.From is { } from) files[pair.Key] = SeparatorsLike(value, from);
                        else files.Remove(pair.Key);
                        changed = true;
                    }
            if (!changed) return;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
    }

    private static bool SameRelative(string left, string right) =>
        string.Equals(left.Replace('\\', '/').Trim(), right.Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds <paramref name="manipulations"/> (Penumbra JSON) to every DefaultData, group, option and container that
    /// maps <paramref name="ownerGamePath"/>, as <see cref="AddAnimationResourceMapping"/> maps files: one there with
    /// the same identifier (its type and every field but the entry) is replaced in its place. One there with the
    /// identifier of one of <paramref name="removed"/> is taken out. <paramref name="record"/> gets the changes before
    /// meta.json is written, so a journal holds them if writing fails.
    /// </summary>
    internal static IReadOnlyList<AnimationManipulationChange> AddAnimationManipulations(string modRoot, string ownerGamePath,
        IReadOnlyList<string> manipulations, Action<IReadOnlyList<AnimationManipulationChange>>? record = null,
        IReadOnlyList<string>? removed = null, IReadOnlyList<ImcManipulation>? imc = null)
    {
        if (imc is { Count: > 0 })
        {
            manipulations = [.. manipulations, .. imc.Where(m => !m.Remove).Select(m => m.Json())];
            removed = [.. removed ?? [], .. imc.Where(m => m.Remove).Select(m => m.Json())];
        }
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            // The Sounds and effects switch's Off option maps the owner to its silent twin: only the switch fills it.
            var switchOptions = SilentTwinMeta.SwitchOptions(meta);
            var owners = ManipulationContainers(meta)
                .Where(c => !switchOptions.Contains(c.Container) && c.Container["Files"] is JsonObject files &&
                            files.Any(pair => SameGamePath(pair.Key, ownerGamePath))).ToArray();
            if (owners.Length == 0) throw new InvalidDataException($"The mod no longer maps {ownerGamePath}.");
            var changes = new List<AnimationManipulationChange>();
            foreach (var (locator, container) in owners)
            {
                if (container["Manipulations"] is not JsonArray list)
                    container["Manipulations"] = list = new JsonArray();
                foreach (var text in manipulations)
                {
                    var added = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("A manipulation is not a JSON object.");
                    var at = IndexOfManipulation(list, added);
                    changes.Add(new AnimationManipulationChange(locator, added.ToJsonString(), at < 0 ? null : list[at]!.ToJsonString()));
                    if (at < 0) list.Add(added);
                    else list[at] = added;
                }
                foreach (var text in removed ?? [])
                {
                    var at = IndexOfManipulation(list, JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("A manipulation is not a JSON object."));
                    if (at < 0)
                        continue;
                    changes.Add(new AnimationManipulationChange(locator, null, list[at]!.ToJsonString()));
                    list.RemoveAt(at);
                }
            }
            record?.Invoke(changes);
            if (changes.Count == 0)
                return changes;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
            return changes;
        }
    }

    /// <summary>
    /// Before undoing <paramref name="changes"/>: each option must still hold what the edit wrote, or what it replaced
    /// (none when it replaced none), which is what undone looks like. Anything else is newer work.
    /// </summary>
    /// <remarks>
    /// <paramref name="undoneFirst"/> are the changes of other edits undone before this one (a Save every actor batch's newer saves), in the
    /// order their undos take them: a manipulation one of them wrote is expected back as that undo leaves it.
    /// </remarks>
    internal static void CheckAnimationManipulations(string modRoot, IReadOnlyList<AnimationManipulationChange> changes,
        IReadOnlyList<AnimationManipulationChange>? undoneFirst = null)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
            CheckAnimationManipulations(LoadV4ModMetadata(modRoot), changes, undoneFirst ?? []);
    }

    private static void CheckAnimationManipulations(JsonObject meta, IReadOnlyList<AnimationManipulationChange> changes,
        IReadOnlyList<AnimationManipulationChange> undoneFirst)
    {
        foreach (var change in changes)
        {
            var now = CurrentManipulation(meta, change);
            // An undo puts back what it replaced where the option still holds what it wrote (RemoveAnimationManipulations).
            foreach (var before in undoneFirst.Where(before => SameManipulation(before, change)))
                if (now == Canonical(before.Written))
                    now = Canonical(before.Replaced);
            if (now != Canonical(change.Written) && now != Canonical(change.Replaced))
                throw new IOException("A meta manipulation written by this edit has changed, so Undo left it unchanged.");
        }
    }

    /// <summary>
    /// Undo <see cref="AddAnimationManipulations"/>, last change first: where an option still holds what was
    /// written, the one it replaced goes back in its place, or it is removed; one the edit took out comes back where
    /// the option holds none there. Nothing to undo is fine.
    /// </summary>
    internal static void RemoveAnimationManipulations(string modRoot, IReadOnlyList<AnimationManipulationChange> changes)
    {
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modRoot);
            var containers = ManipulationContainers(meta).ToDictionary(c => c.Locator, c => c.Container, StringComparer.Ordinal);
            var changed = false;
            foreach (var change in changes.Reverse())
            {
                if (!containers.TryGetValue(change.Container, out var container))
                    continue;
                if (change.Written == null)
                {
                    if (change.Replaced is not { } taken)
                        continue;
                    if (container["Manipulations"] is not JsonArray into)
                        container["Manipulations"] = into = new JsonArray();
                    var back = JsonNode.Parse(taken) as JsonObject ?? throw new InvalidDataException("A manipulation is not a JSON object.");
                    if (IndexOfManipulation(into, back) >= 0)
                        continue;
                    into.Add(back);
                    changed = true;
                    continue;
                }
                if (container["Manipulations"] is not JsonArray list)
                    continue;
                var written = JsonNode.Parse(change.Written) as JsonObject ?? throw new InvalidDataException("A manipulation is not a JSON object.");
                var at = IndexOfManipulation(list, written);
                if (at < 0 || Canonical(list[at]) != Canonical(written))
                    continue;
                if (change.Replaced == null) list.RemoveAt(at);
                else list[at] = JsonNode.Parse(change.Replaced);
                changed = true;
            }
            if (!changed) return;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modRoot, "meta.json"), meta);
        }
    }

    /// <summary>What the option <paramref name="change"/> names holds at its manipulation's identifier now, <see cref="Canonical(JsonNode?)"/>; null for none.</summary>
    private static string? CurrentManipulation(JsonObject meta, AnimationManipulationChange change)
    {
        var container = ManipulationContainers(meta).FirstOrDefault(c => c.Locator == change.Container).Container;
        if (container?["Manipulations"] is not JsonArray list)
            return null;
        var at = IndexOfManipulation(list, JsonNode.Parse(change.Written ?? change.Replaced ?? "null") as JsonObject
            ?? throw new InvalidDataException("A manipulation is not a JSON object."));
        return at < 0 ? null : Canonical(list[at]);
    }

    /// <summary>
    /// The attach overrides (Penumbra <c>Atch</c> manipulations) of the mod at <paramref name="modRoot"/> for the races in
    /// <paramref name="genderRaces"/>, in the options that map <paramref name="ownerGamePath"/>: the first per race,
    /// point and state.
    /// </summary>
    internal static ImmutableArray<AtchManipulation> AttachOverrides(string modRoot, string ownerGamePath, IReadOnlyList<ushort> genderRaces)
    {
        static float Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) ? (float)number : 0;
        var names = genderRaces.ToDictionary(race => AnimationMetadata.GenderRaceNames(race), race => race);
        var result = ImmutableArray.CreateBuilder<AtchManipulation>();
        JsonObject meta;
        lock (Studio.Services.Project.ModFiles.Gate)
            meta = LoadV4ModMetadata(modRoot);
        var owners = ManipulationContainers(meta)
            .Where(c => c.Container["Files"] is JsonObject files && files.Any(pair => SameGamePath(pair.Key, ownerGamePath)));
        foreach (var item in owners.SelectMany(c => (c.Container["Manipulations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()))
        {
            if (JsonString(item["Type"]) != "Atch" || item["Manipulation"] is not JsonObject fields || fields["Entry"] is not JsonObject entry ||
                JsonString(fields["Type"]) is not { Length: 3 } code || JsonString(entry["Bone"]) is not { } bone ||
                !names.TryGetValue((JsonString(fields["Gender"]) ?? "", JsonString(fields["Race"]) ?? ""), out var race))
                continue;
            var state = (int)Number(fields["Index"]);
            if (result.Any(m => m.GenderRace == race && m.Code == code && m.State == state))
                continue;
            result.Add(new AtchManipulation(race, code, state, new AtchEntry(bone, Number(entry["Scale"]),
                new Vector3(Number(entry["OffsetX"]), Number(entry["OffsetY"]), Number(entry["OffsetZ"])),
                new Vector3(Number(entry["RotationX"]), Number(entry["RotationY"]), Number(entry["RotationZ"])))));
        }
        return result.ToImmutable();
    }

    private static string? Canonical(string? json) => json == null ? null : Canonical(JsonNode.Parse(json));

    /// <summary>
    /// JSON by meaning, for telling whether a manipulation is still the one written: keys in order and numbers by value,
    /// since Penumbra saving the mod again writes 1.0 where this writes 1.
    /// </summary>
    internal static string Canonical(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject item => "{" + string.Join(",", item.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray list => "[" + string.Join(",", list.Select(Canonical)) + "]",
        JsonValue value when value.GetValueKind() == JsonValueKind.Number =>
            value.GetValue<double>().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ => node.ToJsonString(),
    };

    /// <summary>A manipulation's identifier: its type and every field but the entry; "" for none.</summary>
    private static string Identity(JsonNode? node) => node is JsonObject { } item && item["Manipulation"] is JsonObject fields
        ? JsonString(item["Type"]) + "|" + string.Join("|", fields.Where(f => f.Key != "Entry").OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => f.Key + "=" + Canonical(f.Value)))
        : "";

    /// <summary>Whether two edits' changes are to one manipulation: the same option, the same identifier.</summary>
    private static bool SameManipulation(AnimationManipulationChange left, AnimationManipulationChange right) =>
        left.Container == right.Container &&
        Identity(JsonNode.Parse(left.Written ?? left.Replaced ?? "null")) == Identity(JsonNode.Parse(right.Written ?? right.Replaced ?? "null"));

    /// <summary>Where <paramref name="list"/> holds a manipulation with <paramref name="manipulation"/>'s identifier: its type and every field but the entry.</summary>
    internal static int IndexOfManipulation(JsonArray list, JsonObject manipulation)
    {
        var identity = Identity(manipulation);
        for (var i = 0; i < list.Count; i++)
            if (Identity(list[i]) == identity)
                return i;
        return -1;
    }

    /// <summary>
    /// The DefaultData, groups, options and containers of a mod that carry files, each with a name a journal can
    /// find it by again: "DefaultData", or the group and its option or container by their Id, else by position.
    /// </summary>
    private static IEnumerable<(string Locator, JsonObject Container)> ManipulationContainers(JsonObject meta)
    {
        static string Name(JsonObject item, int index) => JsonString(item["Id"]) is { Length: > 0 } id ? id : "#" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (meta["DefaultData"] is JsonObject defaults) yield return ("DefaultData", defaults);
        if (meta["Groups"] is not JsonArray groups) yield break;
        for (var g = 0; g < groups.Count; g++)
        {
            if (groups[g] is not JsonObject group) continue;
            var name = "Groups/" + Name(group, g);
            if (group["Files"] is JsonObject) yield return (name, group);
            foreach (var key in new[] { "Options", "Containers" })
                if (group[key] is JsonArray entries)
                    for (var o = 0; o < entries.Count; o++)
                        if (entries[o] is JsonObject entry)
                            yield return ($"{name}/{key}/{Name(entry, o)}", entry);
        }
    }

    /// <summary>The Files objects of a mod's DefaultData, groups, options and containers.</summary>
    private static IEnumerable<JsonObject> AnimationMappingContainers(JsonObject meta)
    {
        if (meta["DefaultData"] is JsonObject { } defaults && defaults["Files"] is JsonObject defaultFiles) yield return defaultFiles;
        if (meta["Groups"] is not JsonArray groups) yield break;
        foreach (var group in groups.OfType<JsonObject>())
        {
            if (group["Files"] is JsonObject groupFiles) yield return groupFiles;
            foreach (var key in new[] { "Options", "Containers" })
                if (group[key] is JsonArray entries)
                    foreach (var entry in entries.OfType<JsonObject>())
                        if (entry["Files"] is JsonObject files) yield return files;
        }
    }

    internal static void WriteJsonAtomic(string path, JsonObject value)
        => ModFileWrite.Replace(path, Encoding.UTF8.GetBytes(value.ToJsonString(JsonOpts)), flush: true);

    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// What Penumbra reads a mod's files from: the default data, then each group's options and containers, in the file's order and
    /// whether or not they have an Id. A group's own Files is left out, as Penumbra ignores it.
    /// </summary>
    internal static IEnumerable<JsonObject> DataContainers(JsonObject meta)
    {
        if (meta["DefaultData"] is JsonObject defaults)
            yield return defaults;
        foreach (var group in (meta["Groups"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var key in new[] { "Options", "Containers" })
                foreach (var container in (group[key] as JsonArray ?? []).OfType<JsonObject>())
                    yield return container;
    }

    /// <summary>The mod-relative files the default data and every option of the mod map.</summary>
    internal static HashSet<string> MappedModFiles(JsonObject meta)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var container in DataContainers(meta))
            if (container["Files"] is JsonObject files)
                foreach (var pair in files)
                    if (JsonString(pair.Value) is { } path)
                        used.Add(path.Replace('\\', '/').TrimStart('/'));
        return used;
    }
}
