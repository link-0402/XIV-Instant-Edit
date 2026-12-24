using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// A mod's option groups: finding the option an imported model came from, the Single groups an
/// export can extend, and building the groups an export writes.
/// </summary>
internal static class ModOptionGroups
{
    internal const string VariantGroupDescriptionPrefix = "Managed by XIV Instant Edit variant group: ";

    internal sealed record VariantOptionResolution(string? FilePath, ResultCode Code, string? Error);

    internal sealed record SourceOptionResolution(
        JsonObject? Option,
        SourceOptionLocator? Locator,
        string? Error,
        bool DefaultMatches = false);

    internal static SourceOptionResolution ResolveSourceOption(
        string modFolder,
        string sourceGamePath,
        string sourceRelativePath,
        SourceOptionLocator? locator = null)
    {
        sourceRelativePath = sourceRelativePath.Replace('\\', '/');
        var candidates = new List<(JsonObject Option, SourceOptionLocator Locator)>();
        var meta = LoadV4ModMetadata(modFolder);
        var groups = meta["Groups"] as JsonArray ?? [];
        foreach (var group in groups.OfType<JsonObject>())
            AddSourceOptionCandidates(group, sourceGamePath, sourceRelativePath, candidates);

        if (locator is not null)
        {
            var exactMembership = candidates.Where(candidate =>
                string.Equals(candidate.Locator.Membership, locator.Membership, StringComparison.Ordinal)).ToArray();
            if (exactMembership.Length == 1)
                return new SourceOptionResolution(exactMembership[0].Option, exactMembership[0].Locator, null);
            if (IsV4OptionMembership(locator.Membership))
                return new SourceOptionResolution(null, null,
                    "The saved Penumbra option no longer exists. Re-import the model from the intended option.");

            // Pre-v4 persisted locators used array/file indexes. They can only be recovered by an
            // unambiguous name pair; an index must never silently select a different v4 option.
            var nameMatches = candidates.Where(candidate =>
                !string.IsNullOrWhiteSpace(locator.GroupName) &&
                !string.IsNullOrWhiteSpace(locator.OptionName) &&
                string.Equals(candidate.Locator.GroupName, locator.GroupName, StringComparison.Ordinal) &&
                string.Equals(candidate.Locator.OptionName, locator.OptionName, StringComparison.Ordinal)).ToArray();
            if (nameMatches.Length == 1)
                return new SourceOptionResolution(nameMatches[0].Option, nameMatches[0].Locator, null);
            if (!string.IsNullOrWhiteSpace(locator.Membership))
                return new SourceOptionResolution(null, null,
                    "Couldn't match the saved Penumbra option. Re-import the model from the intended option.");
        }
        var defaultData = meta["DefaultData"] as JsonObject;
        var defaultMapping = defaultData?["Files"] is JsonObject defaultFiles
            ? defaultFiles.FirstOrDefault(pair => SameGamePath(pair.Key, sourceGamePath)).Value
            : null;
        var mapsFromDefault = TryNormalizeRelativeModPath(JsonString(defaultMapping), out var defaultPath) &&
                              string.Equals(defaultPath, sourceRelativePath, StringComparison.OrdinalIgnoreCase);
        return (candidates.Count, mapsFromDefault) switch
        {
            (0, true) => new SourceOptionResolution(null, null, null, true),
            (0, false) => new SourceOptionResolution(null, null,
                "Couldn't find the source Penumbra option. Re-import the model, then export again."),
            (1, false) => new SourceOptionResolution(candidates[0].Option, candidates[0].Locator, null),
            _ => new SourceOptionResolution(null, null,
                "Several Penumbra options (or Default) provide the imported model. Re-import it from the intended option, then export again.",
                mapsFromDefault),
        };
    }

    private static void AddSourceOptionCandidates(
        JsonObject? group, string gamePath, string relativePath,
        ICollection<(JsonObject Option, SourceOptionLocator Locator)> candidates)
    {
        var groupId = ReadGuid(group?["Id"]);
        if (groupId is null || group?["Options"] is not JsonArray options)
            return;
        foreach (var option in options.OfType<JsonObject>())
        {
            var optionId = ReadGuid(option["Id"]);
            if (optionId is null || option["Files"] is not JsonObject files)
                continue;
            var mapping = files.FirstOrDefault(pair => SameGamePath(pair.Key, gamePath));
            if (!TryNormalizeRelativeModPath(JsonString(mapping.Value), out var mapped) ||
                !string.Equals(mapped, relativePath, StringComparison.OrdinalIgnoreCase))
                continue;
            candidates.Add((option, new SourceOptionLocator
            {
                Membership = $"option:{groupId:D}:{optionId:D}",
                GroupName = JsonString(group["Name"]) ?? "",
                OptionName = JsonString(option["Name"]) ?? "",
            }));
        }
    }

    private static bool IsV4OptionMembership(string? membership)
    {
        var parts = membership?.Split(':');
        return parts is ["option", var group, var option] &&
               Guid.TryParse(group, out _) && Guid.TryParse(option, out _);
    }

    internal static IReadOnlyList<VariantGroupTarget> ReadVariantTargets(
        string modFolder, string sourceGamePath, string? modDirectory = null,
        ModelBackupStore? backups = null)
    {
        var meta = LoadV4ModMetadata(modFolder);
        var groups = (meta["Groups"] as JsonArray ?? []).OfType<JsonObject>();

        var result = new List<VariantGroupTarget>();
        foreach (var group in groups)
        {
            if (!string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(JsonString(group["Name"])) ||
                group["Options"] is not JsonArray options)
                continue;
            var groupId = ReadGuid(group["Id"]);
            if (groupId is null)
                continue;
            var targets = new List<VariantOptionTarget>();
            for (var optionIndex = 0; optionIndex < options.Count; ++optionIndex)
            {
                if (options[optionIndex] is not JsonObject option || option["Files"] is not JsonObject files)
                    continue;
                var mapping = files.FirstOrDefault(pair => SameGamePath(pair.Key, sourceGamePath));
                if (!TryNormalizeRelativeModPath(JsonString(mapping.Value), out var modelPath))
                    continue;
                var optionId = ReadGuid(option["Id"]);
                if (optionId is null)
                    continue;
                var selector = $"option:{groupId.Value:D}:{optionId.Value:D}";
                var backupTarget = backups is not null && modDirectory is not null
                    ? backups.Describe(modDirectory, modelPath) : null;
                targets.Add(new VariantOptionTarget(selector,
                    JsonString(option["Name"]) ?? "Unnamed option", modelPath,
                    backupTarget?.Id, backupTarget?.Directory));
            }
            if (targets.Count > 0)
            {
                var selector = $"group:{groupId.Value:D}";
                result.Add(new VariantGroupTarget(selector, JsonString(group["Name"])!, targets));
            }
        }
        return result;
    }

    internal static VariantOptionResolution ResolveVariantOptionTarget(
        string modFolder, string sourceGamePath, string? targetId)
    {
        try
        {
            if (!TryParseOptionTargetId(targetId, out var groupId, out var optionId))
                return new VariantOptionResolution(null, ResultCode.InvalidVariantTarget, "The selected Penumbra option is invalid.");
            var group = ReadAllVariantGroups(modFolder).FirstOrDefault(candidate => ReadGuid(candidate["Id"]) == groupId);
            var option = group?["Options"] is JsonArray options
                ? options.OfType<JsonObject>().FirstOrDefault(candidate => ReadGuid(candidate["Id"]) == optionId)
                : null;
            if (option?["Files"] is not JsonObject files)
                return new VariantOptionResolution(null, ResultCode.StaleVariantTarget, "The selected Penumbra option no longer exists.");
            var mapping = files.FirstOrDefault(pair => SameGamePath(pair.Key, sourceGamePath));
            if (!TryNormalizeRelativeModPath(JsonString(mapping.Value), out var relative))
                return new VariantOptionResolution(null, ResultCode.StaleVariantTarget, "The selected option no longer replaces this model.");
            var path = Path.GetFullPath(Path.Combine(modFolder, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(path, modFolder))
                return new VariantOptionResolution(null, ResultCode.DestinationUnsafe, "The selected option has an unsafe model path.");
            return new VariantOptionResolution(path, ResultCode.Accepted, null);
        }
        catch (Exception e)
        {
            return new VariantOptionResolution(null, ResultCode.VariantTargetUnavailable, $"Could not read the selected Penumbra option: {e.Message}");
        }
    }

    internal static IReadOnlyList<JsonObject> ReadAllVariantGroups(string modFolder)
    {
        var meta = LoadV4ModMetadata(modFolder);
        return (meta["Groups"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
    }

    private static bool TryParseOptionTargetId(string? value, out Guid groupId, out Guid optionId)
    {
        groupId = Guid.Empty;
        optionId = Guid.Empty;
        var parts = value?.Split(':');
        return parts is ["option", var group, var option] &&
               Guid.TryParse(group, out groupId) && Guid.TryParse(option, out optionId);
    }

    private static bool TryParseGroupTargetId(string? value, out Guid groupId)
    {
        groupId = Guid.Empty;
        var parts = value?.Split(':');
        return parts is ["group", var group] && Guid.TryParse(group, out groupId);
    }

    /// <summary>A planned group write; <paramref name="Replan"/> makes the same plan again from meta.json as it is then.</summary>
    internal sealed record VariantGroupWrite(string Path, JsonObject Document, Func<(string? Error, VariantGroupWrite? Prepared)> Replan);

    internal static string? CommitVariantGroup(VariantGroupWrite prepared)
    {
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
            {
                // The plan was read before the model write; planned again under the gate, a Studio save since then stays.
                var (error, current) = prepared.Replan();
                if (error is not null)
                    return error;
                WriteJsonAtomic(current!.Path, current.Document);
            }
            return null;
        }
        catch (Exception error)
        {
            return $"penumbra_group_write_failed: {error.Message}";
        }
    }

    /// <summary>An option an export writes: its name and the mod-relative model file it maps the game path to.</summary>
    internal sealed record GroupOptionFile(string Name, string RelativePath);

    /// <summary>
    /// Prepare an update to a Penumbra group that redirects the original model path
    /// to the newly exported sibling while preserving unrelated v4 metadata.
    /// </summary>
    internal static string? PrepareVariantGroup(
        string modFolder,
        string sourceGamePath,
        string relativeVariantPath,
        string variantName,
        string variantGroupName,
        out VariantGroupWrite? prepared,
        JsonObject? sourceOption = null,
        string? targetId = null)
    {
        prepared = null;
        if (!IsSafeVariantName(variantName))
            return "invalid_penumbra_variant";
        return PrepareOptionGroup(modFolder, sourceGamePath, [new GroupOptionFile(variantName, relativeVariantPath)],
            variantGroupName, variantName, true, out prepared, sourceOption, targetId);
    }

    /// <summary>
    /// Prepare an update to a Penumbra group whose options redirect the original model path to
    /// exported models, preserving unrelated v4 metadata. A new group starts with a None option when
    /// <paramref name="addNone"/>; <paramref name="selectedName"/> is the option the group turns on by default.
    /// With <paramref name="sizeSections"/> (one per option file), the options are sizes: see OrderSizeOptions.
    /// </summary>
    internal static string? PrepareOptionGroup(
        string modFolder,
        string sourceGamePath,
        IReadOnlyList<GroupOptionFile> optionFiles,
        string groupName,
        string selectedName,
        bool addNone,
        out VariantGroupWrite? prepared,
        JsonObject? sourceOption = null,
        string? targetId = null,
        IReadOnlyList<string?>? sizeSections = null)
    {
        prepared = null;
        try
        {
            optionFiles = optionFiles
                .Select(file => file with { RelativePath = file.RelativePath.Replace('\\', '/') }).ToArray();
            if (!IsSafeGamePath(sourceGamePath) || optionFiles.Count == 0 ||
                optionFiles.Any(file => !IsSafeRelativeModPath(file.RelativePath) || !IsSafeVariantGroupName(file.Name)) ||
                (targetId is null && !IsSafeVariantGroupName(groupName)))
                return "invalid_penumbra_variant";

            var metaPath = Path.Combine(modFolder, "meta.json");
            var meta = LoadV4ModMetadata(modFolder);
            var groups = meta["Groups"] as JsonArray;
            if (groups is null)
            {
                groups = new JsonArray();
                meta["Groups"] = groups;
            }
            var lookupError = FindOptionGroup(
                groups, sourceGamePath, groupName, targetId, out var existingGroup, out var existingIndex,
                out var highestOtherPriority);
            if (lookupError is not null)
                return lookupError;

            var updatedGroup = BuildOptionGroup(
                existingGroup,
                VariantGroupDescriptionPrefix + groupName + " -> " + sourceGamePath,
                sourceGamePath,
                optionFiles,
                targetId is null ? groupName : JsonString(existingGroup!["Name"])!,
                existingGroup is null ? highestOtherPriority + 1 : JsonInt(existingGroup["Priority"]),
                selectedName,
                addNone,
                sourceOption,
                sizeSections);
            if (existingIndex >= 0)
                groups[existingIndex] = updatedGroup;
            else
                groups.Add(updatedGroup);
            TouchV4ModMetadata(meta);
            prepared = new VariantGroupWrite(metaPath, meta, () =>
            {
                var error = PrepareOptionGroup(modFolder, sourceGamePath, optionFiles, groupName, selectedName, addNone,
                    out var again, sourceOption, targetId, sizeSections);
                return (error, again);
            });
            return null;
        }
        catch (Exception e)
        {
            return $"penumbra_group_write_failed: {e.Message}";
        }
    }

    /// <summary>
    /// Find the group an export extends: the one <paramref name="targetId"/> names, else New Group's
    /// compatible group named <paramref name="groupName"/>; null when New Group makes a new one. Returns
    /// why it can't be used, if so.
    /// </summary>
    internal static string? FindOptionGroup(
        JsonArray groups,
        string sourceGamePath,
        string groupName,
        string? targetId,
        out JsonObject? existingGroup,
        out int existingIndex,
        out int highestOtherPriority)
    {
        existingGroup = null;
        existingIndex = -1;
        highestOtherPriority = 0;
        // Existing targets are resolved by identity; only New Group uses name matching.
        Guid selectedGroupId = default;
        if (targetId is not null && !TryParseGroupTargetId(targetId, out selectedGroupId))
            return "The selected Penumbra group is invalid.";
        var nameConflict = false;
        for (var index = 0; index < groups.Count; ++index)
        {
            if (groups[index] is not JsonObject group)
                continue;
            var sameName = string.Equals(
                JsonString(group["Name"]), groupName, StringComparison.OrdinalIgnoreCase);
            var selected = targetId is null ? sameName : ReadGuid(group["Id"]) == selectedGroupId;
            if (selected && IsReusableVariantGroup(group, sourceGamePath))
            {
                existingGroup = group;
                existingIndex = index;
                continue;
            }
            if (sameName)
                nameConflict = true;
            highestOtherPriority = Math.Max(highestOtherPriority, JsonInt(group["Priority"]));
        }

        if (targetId is not null && existingGroup is null)
            return "The selected Penumbra group no longer replaces this model.";
        if (existingGroup is null && nameConflict)
            return "A Penumbra group with this name already exists, but it isn't a Single group for this model.";
        if (existingGroup is null && highestOtherPriority == int.MaxValue)
            return "penumbra_group_priority_exhausted";
        return null;
    }

    internal static JsonObject BuildVariantGroup(
        JsonObject? existingGroup,
        string marker,
        string sourceGamePath,
        string relativeVariantPath,
        string variantName,
        string variantGroupName,
        int priority,
        JsonObject? sourceOption = null)
        => BuildOptionGroup(existingGroup, marker, sourceGamePath,
            [new GroupOptionFile(variantName, relativeVariantPath)], variantGroupName, priority, variantName, true,
            sourceOption);

    internal static JsonObject BuildOptionGroup(
        JsonObject? existingGroup,
        string marker,
        string sourceGamePath,
        IReadOnlyList<GroupOptionFile> optionFiles,
        string groupName,
        int priority,
        string selectedName,
        bool addNone,
        JsonObject? sourceOption = null,
        IReadOnlyList<string?>? sizeSections = null)
    {
        var groupId = ReadGuid(existingGroup?["Id"]) ?? Guid.NewGuid();
        var options = existingGroup?["Options"]?.DeepClone() as JsonArray ?? new JsonArray();
        var defaultOption = existingGroup is null ? null
            : options.ElementAtOrDefault(Math.Max(0, JsonInt(existingGroup["DefaultSettings"]))) as JsonObject;
        if (existingGroup is null && addNone)
        {
            // A newly created Single group gets a disable entry. When extending
            // an existing group, preserve its options exactly and add only the
            // exported variants.
            options.Insert(0, new JsonObject
            {
                ["Id"] = Guid.NewGuid(),
                ["Name"] = "None",
            });
        }

        // A new option copies the source option's files, swaps and meta changes only in the source's own group, where
        // picking it turns the source off. In any other group the source keeps serving them, and a copy at the higher
        // priority would hide what the source group's other options change.
        var carried = ReadGuid(sourceOption?["Id"]) is { } sourceId &&
                      options.OfType<JsonObject>().Any(option => ReadGuid(option["Id"]) == sourceId)
            ? sourceOption
            : null;
        foreach (var optionFile in optionFiles)
        {
            var option = FindOption(options, optionFile.Name);
            if (option is null)
            {
                var files = carried?["Files"]?.DeepClone() as JsonObject ?? new JsonObject();
                foreach (var key in files.Select(pair => pair.Key)
                             .Where(key => SameGamePath(key, sourceGamePath)).ToArray())
                    files.Remove(key);
                files[sourceGamePath] = optionFile.RelativePath;
                option = new JsonObject
                {
                    ["Id"] = Guid.NewGuid(),
                    ["Name"] = optionFile.Name,
                    ["Files"] = files,
                };
                if (carried?["FileSwaps"] is JsonNode fileSwaps)
                    option["FileSwaps"] = fileSwaps.DeepClone();
                if (carried?["Manipulations"] is JsonNode manipulations)
                    option["Manipulations"] = manipulations.DeepClone();
                options.Add(option);
            }
            else
            {
                var files = option["Files"]?.DeepClone() as JsonObject ?? new JsonObject();
                foreach (var key in files.Select(pair => pair.Key)
                             .Where(key => SameGamePath(key, sourceGamePath)).ToArray())
                    files.Remove(key);
                files[sourceGamePath] = optionFile.RelativePath;
                option["Files"] = files;
            }
        }
        if (sizeSections is not null)
            OrderSizeOptions(options, optionFiles.Select(file => FindOption(options, file.Name)!).ToArray(), sizeSections);
        var selected = FindOption(options, selectedName);
        var selectedIndex = selected is null ? -1 : options.IndexOf(selected);
        if (selectedIndex < 0)
            throw new InvalidOperationException("The exported variant option was not added to its group.");

        var result = existingGroup?.DeepClone() as JsonObject ?? new JsonObject
        {
            ["Type"] = "Single",
            ["Id"] = groupId,
            ["Name"] = groupName,
            ["Description"] = marker,
            ["Priority"] = priority,
        };
        // An existing group keeps its own default: its options keep their places, or sizes moved it with them.
        if (existingGroup is null)
            result["DefaultSettings"] = selectedIndex;
        else if (sizeSections is not null)
            result["DefaultSettings"] = Math.Max(0, defaultOption is null ? 0 : options.IndexOf(defaultOption));
        result["Options"] = options;
        return result;
    }

    /// <summary>The name of the options that separate sizes of different bodies.</summary>
    internal const string SizeSeparatorName = "----------";

    internal static bool IsSizeSeparator(JsonObject option)
        => JsonString(option["Name"]) == SizeSeparatorName && option["Files"] is not JsonObject { Count: > 0 } &&
           option["FileSwaps"] is not JsonObject { Count: > 0 } && option["Manipulations"] is not JsonArray { Count: > 0 };

    /// <summary>
    /// List the size options <paramref name="sizes"/> in their order where the first of them was (at the end
    /// when the group had none), the group's other options around them as they were, with a separator
    /// between sizes of different <paramref name="sections"/>. When the group separates its options or the
    /// sizes have several sections, separators also set the sizes apart from the other options; separators
    /// never come first, last or twice in a row.
    /// </summary>
    internal static void OrderSizeOptions(JsonArray options, IReadOnlyList<JsonObject> sizes, IReadOnlyList<string?> sections)
    {
        static JsonObject Separator() => new() { ["Id"] = Guid.NewGuid(), ["Name"] = SizeSeparatorName };
        var all = options.OfType<JsonObject>().ToList();
        var inSizes = new HashSet<JsonObject>(sizes, ReferenceEqualityComparer.Instance);
        var others = all.Where(option => !inSizes.Contains(option)).ToList();
        var first = all.FindIndex(option => inSizes.Contains(option));
        var at = first < 0 ? others.Count : first;
        var separated = others.Any(IsSizeSeparator) ||
                        sections.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;

        var listed = others.Take(at).ToList();
        if (separated)
            listed.Add(Separator());
        for (var index = 0; index < sizes.Count; index++)
        {
            if (index > 0 && sections[index] is { } section && sections[index - 1] is { } previous &&
                !string.Equals(section, previous, StringComparison.OrdinalIgnoreCase))
                listed.Add(Separator());
            listed.Add(sizes[index]);
        }
        if (separated)
            listed.Add(Separator());
        listed.AddRange(others.Skip(at));

        options.Clear();
        foreach (var option in listed)
            if (!IsSizeSeparator(option) || (options.Count > 0 && !IsSizeSeparator((JsonObject)options[^1]!)))
                options.Add(option);
        while (options.Count > 0 && IsSizeSeparator((JsonObject)options[^1]!))
            options.RemoveAt(options.Count - 1);
    }

    internal static JsonObject? FindOption(JsonArray options, string name)
        => options.OfType<JsonObject>().FirstOrDefault(option =>
            string.Equals(JsonString(option["Name"]), name, StringComparison.OrdinalIgnoreCase));

    private static bool IsReusableVariantGroup(JsonObject group, string sourceGamePath)
        => string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase) &&
           GroupHasGamePath(group, sourceGamePath);

    private static bool GroupHasGamePath(JsonObject group, string sourceGamePath)
    {
        if (group["Options"] is not JsonArray options)
            return false;

        foreach (var option in options.OfType<JsonObject>())
        {
            if (option["Files"] is not JsonObject files)
                continue;

            if (files.Any(file => SameGamePath(file.Key, sourceGamePath)))
                return true;
        }

        return false;
    }

    /// <summary>Whether the default data or an option or container other than <paramref name="owner"/> maps <paramref name="file"/>.</summary>
    internal static bool IsMappedOutsideOption(JsonObject meta, string modRoot, string file, JsonObject? owner)
    {
        var relative = Path.GetRelativePath(modRoot, file).Replace('\\', '/');
        if (MapsFile(meta["DefaultData"], relative))
            return true;
        if (meta["Groups"] is not JsonArray groups)
            return false;
        foreach (var group in groups.OfType<JsonObject>())
            foreach (var key in new[] { "Options", "Containers" })
                if (group[key] is JsonArray options)
                    foreach (var option in options.OfType<JsonObject>())
                        if (!ReferenceEquals(option, owner) && MapsFile(option, relative))
                            return true;
        return false;
    }

    internal static bool MapsFile(JsonNode? container, string relative)
        => container is JsonObject value && value["Files"] is JsonObject files &&
           files.Any(pair => string.Equals(JsonString(pair.Value)?.Replace('\\', '/').TrimStart('/'), relative,
               StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a variant may write over its existing <paramref name="file"/>: only when the option that receives
    /// it (<paramref name="variantName"/> in the group it goes into) maps the file and nothing else does, so the
    /// same variant can be saved again. Without a receiving group (<paramref name="groupName"/> and
    /// <paramref name="groupTargetId"/> null: not set up in Penumbra) a file no option maps is taken, so a
    /// variant saved that way can be saved again.
    /// </summary>
    internal static bool MayOverwriteVariantFile(JsonObject meta, string modRoot, string file, string sourceGamePath,
        string variantName, string? groupName, string? groupTargetId)
    {
        if (groupName is null && groupTargetId is null)
            return !IsMappedOutsideOption(meta, modRoot, file, owner: null);
        if (FindOptionGroup(meta["Groups"] as JsonArray ?? [], sourceGamePath, groupName ?? "", groupTargetId,
                out var group, out _, out _) is not null ||
            group?["Options"] is not JsonArray options || FindOption(options, variantName) is not { } option)
            return false;
        return MapsFile(option, Path.GetRelativePath(modRoot, file).Replace('\\', '/')) &&
               !IsMappedOutsideOption(meta, modRoot, file, option);
    }

    internal static JsonObject BuildVariantOptionForRegression(
        JsonObject sourceOption, string sourceGamePath, string relativeVariantPath)
    {
        var group = BuildVariantGroup(null, "test", sourceGamePath, relativeVariantPath,
            "Variant", "Variants", 1, sourceOption);
        return (group["Options"] as JsonArray)![1]!.AsObject();
    }

    internal static IReadOnlyList<VariantGroupTarget> ReadVariantTargetsForRegression(
        string modFolder, string sourceGamePath)
        => ReadVariantTargets(modFolder, sourceGamePath);

    internal static string? ResolveVariantOptionPathForRegression(
        string modFolder, string sourceGamePath, string selector)
        => ResolveVariantOptionTarget(modFolder, sourceGamePath, selector).FilePath;

    internal static IReadOnlyList<string> ReadOptionMembershipsForRegression(
        string modFolder, string relativePath)
    {
        var mappings = ReadModMappings(modFolder);
        return OptionMembershipsFor(relativePath, mappings.OptionMemberships);
    }

    internal static (string? Membership, string? Error) ResolveSourceOptionForRegression(
        string modFolder, string sourceGamePath, string sourceRelativePath, SourceOptionLocator locator)
    {
        var resolution = ResolveSourceOption(modFolder, sourceGamePath, sourceRelativePath, locator);
        return (resolution.Locator?.Membership, resolution.Error);
    }

    /// <summary>
    /// The mod's enabled Eqp, Eqdp, Imc, Est and Atr manipulations; of several about the same thing the one Penumbra applies, in the
    /// order <see cref="EffectiveFiles"/> takes files. With a <paramref name="modelGamePath"/> that names
    /// a model, only the entries about that model (<see cref="ModelManipulations.TargetsModel"/>), so a mod that
    /// changes a whole character's gear stays under the size cap; without one, every entry.
    /// </summary>
    internal static JsonArray CaptureEffectiveManipulations(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enabledOptions,
        string? modelGamePath = null)
    {
        var model = modelGamePath is null ? null : Studio.Models.ModelNaming.Parse(modelGamePath);
        var meta = LoadV4ModMetadata(modFolder);
        var groups = ReadAllVariantGroups(modFolder)
            .Select((group, index) => (Group: group, Index: index))
            .OrderByDescending(item => JsonInt(item.Group["Priority"]))
            .ThenByDescending(item => item.Index)
            .ToArray();
        var result = new JsonArray();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var serializedBytes = 2;

        static string CanonicalJson(JsonNode? node)
            => node switch
            {
                null => "null",
                JsonObject value => "{" + string.Join(",", value
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => JsonSerializer.Serialize(pair.Key) + ":" + CanonicalJson(pair.Value))) + "}",
                JsonArray value => "[" + string.Join(",", value.Select(CanonicalJson)) + "]",
                _ => node.ToJsonString(),
            };

        static string Identity(JsonObject manipulation)
        {
            var identity = manipulation.DeepClone().AsObject();
            if (identity["Manipulation"] is JsonObject payload)
                payload.Remove("Entry");
            else
                identity.Remove("Entry");
            return CanonicalJson(identity);
        }

        void Append(JsonNode? container)
        {
            if (container?["Manipulations"] is not JsonArray manipulations)
                return;
            foreach (var manipulation in manipulations)
            {
                if (manipulation is not JsonObject entry)
                    throw new InvalidDataException("A source meta manipulation is invalid.");
                var type = JsonString(entry["Type"]);
                if (type is not ("Eqp" or "Eqdp" or "Imc" or "Est" or "Atr"))
                    continue;
                if (model is not null && !ModelManipulations.TargetsModel(entry, model))
                    continue;
                if (!identities.Add(Identity(entry)))
                    continue;
                var clone = entry.DeepClone();
                serializedBytes += Encoding.UTF8.GetByteCount(clone.ToJsonString()) + 1;
                if (result.Count >= 4096 || serializedBytes > 4 * 1024 * 1024)
                    throw new InvalidDataException("The source meta manipulation data is too large.");
                result.Add(clone);
            }
        }

        var groupNames = GroupNames(groups.Select(item => item.Group));
        foreach (var (group, _index) in groups)
        {
            var selected = GroupPicks(enabledOptions, JsonString(group["Name"]), groupNames);
            if (selected is null)
                continue;

            if (string.Equals(JsonString(group["Type"]), "Combining", StringComparison.OrdinalIgnoreCase))
            {
                if (group["Options"] is not JsonArray combinationOptions ||
                    group["Containers"] is not JsonArray combinationContainers)
                    continue;
                var containerIndex = 0;
                for (var optionIndex = 0; optionIndex < combinationOptions.Count && optionIndex < 31; ++optionIndex)
                    if (combinationOptions[optionIndex] is JsonObject option &&
                        selected.Contains(JsonString(option["Name"]) ?? "", StringComparer.OrdinalIgnoreCase))
                        containerIndex |= 1 << optionIndex;
                if (containerIndex < combinationContainers.Count)
                    Append(combinationContainers[containerIndex]);
                continue;
            }

            if (selected.Count == 0 || group["Options"] is not JsonArray options)
                continue;
            foreach (var option in PickedOptions(group, options, selected))
                Append(option);
        }

        Append(meta["DefaultData"]);
        return result;
    }

    /// <summary>
    /// A selection for every group of the mod, for <see cref="EffectiveFiles"/>: the group's entry in
    /// <paramref name="settings"/> (Penumbra's current settings, matched as <see cref="GroupPicks"/> does) when it has one,
    /// else the group's DefaultSettings from meta.json (a Single the option at that index, a Multi or Combining the options
    /// whose bit is set). Null <paramref name="settings"/>, for a mod Penumbra has no settings for, gives every
    /// group its default. Groups whose names differ only in case keep their own entries.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> Selection(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? settings)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (settings is not null)
            foreach (var (group, options) in settings)
                result[group] = options;
        var groups = ReadAllVariantGroups(modFolder);
        var groupNames = GroupNames(groups);
        foreach (var group in groups)
        {
            if (JsonString(group["Name"]) is not { } name ||
                (settings is not null && GroupPicks(settings, name, groupNames) is not null))
                continue;
            var options = (group["Options"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(option => JsonString(option["Name"]) ?? "").ToArray();
            var value = DefaultSetting(group["DefaultSettings"]);
            if (string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase))
                result[name] = value < (ulong)options.Length ? [options[value]] : options.Length > 0 ? [options[0]] : [];
            else
                result[name] = options.Where((_, index) => index < 64 && (value & (1UL << index)) != 0).ToArray();
        }
        return result;
    }

    /// <summary>
    /// <paramref name="groupName"/>'s picked options in <paramref name="enabledOptions"/>: the entry of that exact name, else
    /// one whose name differs only in case and isn't the exact name of another of the mod's <paramref name="groupNames"/>
    /// (Penumbra keeps groups like "TOP" and "Top" apart). Null without either.
    /// </summary>
    private static IReadOnlyList<string>? GroupPicks(
        IReadOnlyDictionary<string, IReadOnlyList<string>> enabledOptions, string? groupName, IReadOnlySet<string> groupNames)
    {
        if (groupName is null)
            return null;
        IReadOnlyList<string>? loose = null;
        foreach (var (key, picks) in enabledOptions)
        {
            if (string.Equals(key, groupName, StringComparison.Ordinal))
                return picks;
            if (loose is null && string.Equals(key, groupName, StringComparison.OrdinalIgnoreCase) && !groupNames.Contains(key))
                loose = picks;
        }
        return loose;
    }

    /// <summary>
    /// The options of a Single or Multi group that are on, in the order Penumbra applies them: a Single's picked one, a Multi's picked
    /// ones highest option priority first (of equal priority the one listed first).
    /// </summary>
    private static IEnumerable<JsonObject> PickedOptions(JsonObject group, JsonArray options, IReadOnlyList<string> selected)
    {
        var picked = options.OfType<JsonObject>().Where(option => selected.Contains(JsonString(option["Name"]) ?? "", StringComparer.OrdinalIgnoreCase));
        return string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase)
            ? picked.Take(1)
            : picked.OrderByDescending(option => JsonInt(option["Priority"]));
    }

    private static HashSet<string> GroupNames(IEnumerable<JsonObject> groups)
        => groups.Select(group => JsonString(group["Name"])).OfType<string>().ToHashSet(StringComparer.Ordinal);

    internal static ulong DefaultSetting(JsonNode? node)
        => node is not JsonValue value ? 0
            : value.TryGetValue<ulong>(out var bits) ? bits
            : value.TryGetValue<long>(out var signed) && signed > 0 ? (ulong)signed
            // A value set in memory reads only as the type it was set with.
            : value.TryGetValue<int>(out var number) && number > 0 ? (ulong)number
            : 0;

    /// <summary>
    /// The file a mod serves for each game path under <paramref name="enabledOptions"/> (group name to picked
    /// option names), as Penumbra builds it: the first mapping of a path wins, taken from the groups highest
    /// priority first (of equal priority the group listed later), then the default files. In a group a Single
    /// serves its picked option, a Multi its picked options highest option priority first (of equal priority the
    /// option listed first) and a Combining the container its picked options select. A file swap takes its path
    /// too, though no file of the mod serves it, so the path is left out. A group without an entry in
    /// <paramref name="enabledOptions"/> contributes nothing. Keys are lower case with '/', values absolute
    /// paths under <paramref name="modFolder"/>; a mapping whose file is missing, or lies outside the mod, is skipped.
    /// </summary>
    internal static ImmutableDictionary<string, string> EffectiveFiles(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enabledOptions)
        => EffectiveMapping(modFolder, enabledOptions).Files;

    /// <summary>
    /// Every game path a mod serves under <paramref name="enabledOptions"/>, by a file or a file swap
    /// (<see cref="EffectiveFiles"/> leaves out the swapped ones). Keys as in <see cref="EffectiveFiles"/>.
    /// </summary>
    internal static IReadOnlySet<string> ServedGamePaths(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enabledOptions)
        => EffectiveMapping(modFolder, enabledOptions).Taken;

    /// <summary>
    /// Every game path a mod can serve under any option: its default files and swaps, and those of every option
    /// and container of every group. Keys as in <see cref="EffectiveFiles"/>; no file is checked to exist.
    /// </summary>
    internal static IReadOnlySet<string> AllGamePaths(string modFolder)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in AllContainers(LoadV4ModMetadata(modFolder)))
            foreach (var table in new[] { container?["Files"], container?["FileSwaps"] })
                if (table is JsonObject mappings)
                    foreach (var (key, _) in mappings)
                        if (PathRules.NormalizeGamePath(key).ToLowerInvariant() is { Length: > 0 } gamePath)
                            paths.Add(gamePath);
        return paths;
    }

    /// <summary>
    /// Every game path the mod maps under any option, with the files each mapping points at (null for a swap).
    /// Keys as in <see cref="AllGamePaths"/>; no file is checked to exist.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string?>> AllFileMappings(string modFolder)
    {
        var result = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        foreach (var container in AllContainers(LoadV4ModMetadata(modFolder)))
            foreach (var (table, swap) in new[] { (container?["Files"], false), (container?["FileSwaps"], true) })
                if (table is JsonObject mappings)
                    foreach (var (key, value) in mappings)
                        if (PathRules.NormalizeGamePath(key).ToLowerInvariant() is { Length: > 0 } gamePath)
                        {
                            if (!result.TryGetValue(gamePath, out var files))
                                result[gamePath] = files = [];
                            files.Add(swap ? null : JsonString(value)?.Replace('\\', '/'));
                        }
        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string?>)pair.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// The entries of <paramref name="manipulations"/> the mod doesn't already set under some option: its own
    /// manipulations and IMC groups. A new group above the mod's groups would otherwise freeze those entries.
    /// </summary>
    internal static JsonArray ManipulationsMissingFromMod(JsonArray? manipulations, string modFolder)
    {
        var meta = LoadV4ModMetadata(modFolder);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in AllContainers(meta))
            foreach (var item in container?["Manipulations"] as JsonArray ?? [])
                if (ManipulationIdentity(item) is { } identity)
                    known.Add(identity);
        var imcGroups = (meta["Groups"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(group => string.Equals(JsonString(group["Type"]), "Imc", StringComparison.OrdinalIgnoreCase))
            .Select(group => (Identifier: group["Identifier"] as JsonObject, AllVariants: group["AllVariants"]?.GetValueKind() == JsonValueKind.True))
            .Where(group => group.Identifier is not null)
            .ToArray();

        var result = new JsonArray();
        foreach (var item in manipulations ?? [])
        {
            if (ManipulationIdentity(item) is { } identity && known.Contains(identity))
                continue;
            if (item is JsonObject value &&
                string.Equals(JsonString(value["Type"]), "Imc", StringComparison.OrdinalIgnoreCase) &&
                value["Manipulation"] is JsonObject imc &&
                imcGroups.Any(group => SameImcTarget(group.Identifier!, imc, group.AllVariants)))
                continue;
            result.Add(item?.DeepClone());
        }
        return result;
    }

    private static string? ManipulationIdentity(JsonNode? item)
    {
        if (item is not JsonObject value || value["Manipulation"] is not JsonObject manipulation)
            return null;
        var keys = manipulation
            .Where(pair => !string.Equals(pair.Key, "Entry", StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key.ToLowerInvariant()}={pair.Value?.ToJsonString()}");
        return $"{JsonString(value["Type"])?.ToLowerInvariant()}|{string.Join("|", keys)}";
    }

    private static bool SameImcTarget(JsonObject identifier, JsonObject manipulation, bool allVariants)
        => string.Equals(JsonString(identifier["ObjectType"]), JsonString(manipulation["ObjectType"]), StringComparison.OrdinalIgnoreCase) &&
           JsonIntFlexible(identifier["PrimaryId"]) == JsonIntFlexible(manipulation["PrimaryId"]) &&
           JsonIntFlexible(identifier["SecondaryId"]) == JsonIntFlexible(manipulation["SecondaryId"]) &&
           string.Equals(JsonString(identifier["EquipSlot"]), JsonString(manipulation["EquipSlot"]), StringComparison.OrdinalIgnoreCase) &&
           string.Equals(JsonString(identifier["BodySlot"]), JsonString(manipulation["BodySlot"]), StringComparison.OrdinalIgnoreCase) &&
           (allVariants || JsonIntFlexible(identifier["Variant"]) == JsonIntFlexible(manipulation["Variant"]));

    /// <summary>Whether the mod carries meta manipulations (EQP, EQDP, IMC and the like) under any option: in its default data or any option or container.</summary>
    internal static bool HasManipulations(string modFolder)
        => AllContainers(LoadV4ModMetadata(modFolder)).Any(container => container?["Manipulations"] is JsonArray { Count: > 0 });

    /// <summary>The default data, then every option and container of every group.</summary>
    private static IEnumerable<JsonNode?> AllContainers(JsonObject meta)
    {
        yield return meta["DefaultData"];
        foreach (var group in meta["Groups"] as JsonArray ?? [])
        {
            foreach (var option in group?["Options"] as JsonArray ?? [])
                yield return option;
            foreach (var container in group?["Containers"] as JsonArray ?? [])
                yield return container;
        }
    }

    private static (ImmutableDictionary<string, string> Files, IReadOnlySet<string> Taken) EffectiveMapping(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>> enabledOptions)
    {
        var meta = LoadV4ModMetadata(modFolder);
        var root = Path.GetFullPath(modFolder);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);

        void Apply(JsonNode? container)
        {
            if (container?["Files"] is JsonObject files)
                foreach (var (key, value) in files)
                {
                    var relative = JsonString(value);
                    var gamePath = PathRules.NormalizeGamePath(key).ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(relative) || gamePath.Length == 0)
                        continue;
                    var file = Path.Combine(root, relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
                    if (IsSafeModResourceFile(root, file) && taken.Add(gamePath))
                        result[gamePath] = Path.GetFullPath(file);
                }
            if (container?["FileSwaps"] is JsonObject swaps)
                foreach (var (key, _) in swaps)
                    if (PathRules.NormalizeGamePath(key).ToLowerInvariant() is { Length: > 0 } gamePath)
                        taken.Add(gamePath);
        }

        var allGroups = ReadAllVariantGroups(modFolder);
        var groupNames = GroupNames(allGroups);
        var groups = allGroups
            .Select((group, index) => (Group: group, Index: index))
            .OrderByDescending(item => JsonInt(item.Group["Priority"]))
            .ThenByDescending(item => item.Index);
        foreach (var (group, _) in groups)
        {
            var selected = GroupPicks(enabledOptions, JsonString(group["Name"]), groupNames);
            if (selected is null || group["Options"] is not JsonArray options)
                continue;

            if (string.Equals(JsonString(group["Type"]), "Combining", StringComparison.OrdinalIgnoreCase))
            {
                if (group["Containers"] is not JsonArray containers)
                    continue;
                var containerIndex = 0;
                for (var optionIndex = 0; optionIndex < options.Count && optionIndex < 31; ++optionIndex)
                    if (options[optionIndex] is JsonObject option &&
                        selected.Contains(JsonString(option["Name"]) ?? "", StringComparer.OrdinalIgnoreCase))
                        containerIndex |= 1 << optionIndex;
                if (containerIndex < containers.Count)
                    Apply(containers[containerIndex]);
                continue;
            }

            foreach (var option in PickedOptions(group, options, selected))
                Apply(option);
        }
        Apply(meta["DefaultData"]);
        return (result.ToImmutableDictionary(StringComparer.Ordinal), taken);
    }
}
