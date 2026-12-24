using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.ModFiles;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;
using Lumina.Data.Files;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The file layout of a mashup: which material each contributor's model gets, where its textures go,
/// the group or new mod that maps them, and the checks of a staged mashup mod.
/// </summary>
internal static class MashupPlanning
{
    internal static string UniqueMashupGroupName(string modFolder, string requested)
    {
        var names = ReadAllVariantGroups(modFolder)
            .Select(group => JsonString(group["Name"]))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(requested))
            return requested;
        for (var suffix = 2; suffix < 10000; ++suffix)
        {
            var suffixText = $" ({suffix})";
            var prefix = requested[..Math.Min(requested.Length, 120 - suffixText.Length)].TrimEnd();
            var value = prefix + suffixText;
            if (!names.Contains(value))
                return value;
        }
        throw new InvalidDataException("Could not find a unique Penumbra group name.");
    }

    internal static string? WriteMashupGroup(
        string modFolder,
        string name,
        IReadOnlyDictionary<string, string> mappings,
        string? description = null,
        JsonArray? manipulations = null,
        IReadOnlyDictionary<string, string>? fileSwaps = null)
    {
        // meta.json is read and written as one step under the gate Studio's writers take too.
        lock (Studio.Services.Project.ModFiles.Gate)
            return WriteMashupGroupLocked(modFolder, name, mappings, description, manipulations, fileSwaps);
    }

    private static string? WriteMashupGroupLocked(
        string modFolder,
        string name,
        IReadOnlyDictionary<string, string> mappings,
        string? description,
        JsonArray? manipulations,
        IReadOnlyDictionary<string, string>? fileSwaps)
    {
        try
        {
            fileSwaps ??= new Dictionary<string, string>();
            ValidateMashupMappingsAndSwaps(mappings, fileSwaps);
            var metaPath = Path.Combine(modFolder, "meta.json");
            var meta = LoadV4ModMetadata(modFolder);
            var allGroups = ReadAllVariantGroups(modFolder);
            var priority = allGroups.Select(group => JsonInt(group["Priority"])).DefaultIfEmpty(0).Max();
            if (priority == int.MaxValue)
                return "penumbra_group_priority_exhausted";
            var group = new JsonObject
            {
                ["Type"] = "Single",
                ["Id"] = Guid.NewGuid(),
                ["Name"] = name,
                ["Description"] = description ?? $"Managed by XIV Instant Edit mashup: {name}",
                ["Priority"] = priority + 1,
                ["DefaultSettings"] = 1,
                ["Options"] = new JsonArray
                {
                    new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "None" },
                    new JsonObject
                    {
                        ["Id"] = Guid.NewGuid(),
                        ["Name"] = name,
                        ["Files"] = new JsonObject(mappings.Select(pair =>
                            KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value))),
                        ["FileSwaps"] = new JsonObject(fileSwaps.Select(pair =>
                            KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value))),
                        ["Manipulations"] = CloneManipulations(manipulations),
                    },
                },
            };

            var groups = meta["Groups"] as JsonArray ?? new JsonArray();
            meta["Groups"] = groups;
            groups.Add(group);
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(metaPath, meta);
            return null;
        }
        catch (Exception e)
        {
            return $"penumbra_group_write_failed: {e.Message}";
        }
    }

    internal static void ValidateStagedMashupMod(
        string staging,
        string modName,
        IReadOnlyDictionary<string, string> mappings,
        JsonArray? expectedManipulations = null,
        IReadOnlyDictionary<string, string>? expectedFileSwaps = null)
    {
        expectedFileSwaps ??= new Dictionary<string, string>();
        ValidateMashupMappingsAndSwaps(mappings, expectedFileSwaps);
        if ((File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The mashup staging folder is unsafe.");
        var meta = LoadV4ModMetadata(staging);
        if (!string.Equals(JsonString(meta["Name"]), modName, StringComparison.Ordinal) ||
            ReadGuid(meta["Identifier"]) is null ||
            !DateTimeOffset.TryParse(JsonString(meta["LastWrite"]), out _))
            throw new InvalidDataException("The mashup mod metadata is invalid.");
        if (meta["DefaultData"] is not JsonObject defaultData ||
            defaultData["Files"] is not JsonObject files || files.Count != mappings.Count)
            throw new InvalidDataException("The mashup default mappings are incomplete.");
        if (defaultData["FileSwaps"] is not JsonObject fileSwaps || fileSwaps.Count != expectedFileSwaps.Count)
            throw new InvalidDataException("The mashup default file swaps are incomplete.");
        var actualManipulations = defaultData["Manipulations"] as JsonArray;
        var expected = CloneManipulations(expectedManipulations);
        if ((expectedManipulations is not null && actualManipulations is null) ||
            !JsonNode.DeepEquals(actualManipulations ?? new JsonArray(), expected))
            throw new InvalidDataException("The mashup meta manipulations are incomplete.");
        foreach (var mapping in mappings)
        {
            if (!string.Equals(JsonString(files[mapping.Key]), mapping.Value, StringComparison.Ordinal) ||
                !IsSafeRelativeResourcePath(mapping.Value))
                throw new InvalidDataException("A mashup default mapping is invalid.");
            var physical = Path.GetFullPath(Path.Combine(
                staging, mapping.Value.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(physical, staging) || !File.Exists(physical) ||
                HasReparsePointInPath(staging, physical))
                throw new InvalidDataException("A staged mashup file is missing or unsafe.");
        }
        foreach (var swap in expectedFileSwaps)
            if (!string.Equals(JsonString(fileSwaps[swap.Key]), swap.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A mashup default file swap is invalid.");
    }

    internal static JsonObject CreateMashupDefaultData(
        IReadOnlyDictionary<string, string> mappings,
        JsonArray? manipulations,
        IReadOnlyDictionary<string, string>? fileSwaps = null)
    {
        fileSwaps ??= new Dictionary<string, string>();
        ValidateMashupMappingsAndSwaps(mappings, fileSwaps);
        return new JsonObject
        {
            ["Files"] = new JsonObject(mappings.Select(pair =>
                KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value))),
            ["FileSwaps"] = new JsonObject(fileSwaps.Select(pair =>
                KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value))),
            ["Manipulations"] = CloneManipulations(manipulations),
        };
    }

    private static void ValidateMashupMappingsAndSwaps(
        IReadOnlyDictionary<string, string> mappings,
        IReadOnlyDictionary<string, string> fileSwaps)
    {
        foreach (var mapping in mappings)
            if (!IsSafeGameResourcePath(NormalizeGamePath(mapping.Key), ".mdl", ".mtrl", ".tex") ||
                !IsSafeRelativeResourcePath(mapping.Value))
                throw new InvalidDataException("A generated mashup file mapping is unsafe.");
        foreach (var swap in fileSwaps)
            if (!IsSafeGameResourcePath(NormalizeGamePath(swap.Key), ".mtrl") ||
                !IsSafeGameResourcePath(NormalizeGamePath(swap.Value), ".mtrl") ||
                mappings.ContainsKey(swap.Key))
                throw new InvalidDataException("A generated mashup file swap is unsafe or conflicts with a file mapping.");
    }

    internal static string StageGameModelMod(
        string staging,
        string modName,
        string consumerGamePath,
        byte[] modelBytes,
        string? author = null)
    {
        if (!Directory.Exists(staging) || !IsSafeNewModName(modName) ||
            !IsSafeGamePath(consumerGamePath) ||
            modelBytes.Length == 0)
            throw new InvalidDataException("The vanilla model staging request is invalid.");

        var gamePath = NormalizeGamePath(consumerGamePath);
        var relativeModel = "Files/" + gamePath;
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [gamePath] = relativeModel,
        };
        WriteBytesAtomic(staging, relativeModel, modelBytes);
        WriteJsonAtomic(Path.Combine(staging, "meta.json"), CreateV4ModMetadata(
            modName,
            AuthorOrDefault(author),
            $"Vanilla model edit for {gamePath}",
            "",
            new JsonObject
            {
                ["Files"] = new JsonObject { [gamePath] = relativeModel },
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray(),
            }));
        ValidateStagedMashupMod(staging, modName, mappings);
        return relativeModel;
    }

    internal static MashupPlanResult BuildMashupPlan(
        InstantEditImportContext activeContext,
        IReadOnlyList<MashupContributor> contributors,
        bool bundleExternalDependencies = false)
    {
        if (contributors.Count is < 1 or > 16 ||
            contributors.All(item => !string.Equals(
                item.Context.ContextId, activeContext.ContextId, StringComparison.Ordinal)))
            return MashupPlanFailure(ResultCode.InvalidMashup, "The active model and at least one contributing model are required.");
        if (contributors.Any(item => item.Context.ResourceManifest?.Version != ResourceDependencyManifest.CurrentVersion))
            return MashupPlanFailure(ResultCode.MashupReimportRequired, "Re-import every contributing model before creating a mashup.");

        var ordered = contributors
            .OrderBy(item => string.Equals(item.Context.ContextId, activeContext.ContextId, StringComparison.Ordinal) ? 0 : 1)
            .ToArray();
        var participantDirectories = ordered
            .Select(item => item.Context.SourceModDirectory)
            .Where(IsSafeModName)
            .Select(item => item!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Gear slots 0-4 send b0001 skin names to the body folder; every other model loads them from its own folder.
        var activeIsGear = NormalizeGamePath(activeContext.GamePath)
            .StartsWith("chara/equipment/", StringComparison.OrdinalIgnoreCase);
        var resolved = new List<(MashupContributor Contributor, string ModelMaterial, MaterialDependency Dependency)>();
        var passThrough = new List<(MashupContributor Contributor, string ModelMaterial, string? GamePath, string? Sha256,
            bool MustResolveAtTarget)>();
        foreach (var contributor in ordered)
        {
            var isActiveContributor = string.Equals(
                contributor.Context.ContextId, activeContext.ContextId, StringComparison.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var requested in contributor.Materials)
            {
                var normalized = NormalizeModelMaterial(requested);
                if (!seen.Add(normalized))
                    continue;
                var dependency = contributor.Context.ResourceManifest!.Materials.FirstOrDefault(material =>
                    string.Equals(NormalizeModelMaterial(material.ModelMaterial), normalized,
                        StringComparison.OrdinalIgnoreCase));
                // A shared body material (bibo, pubes, piercings) the game didn't load at import comes
                // from the wearer's body mod; the model keeps naming it and nothing is copied. Only a b0001
                // name resolves to the body folder: a gear material named "piercing" is the item's own.
                if (dependency is null && IsSharedBodyMaterialAlias(normalized))
                {
                    if (!isActiveContributor && !activeIsGear)
                        return SkinMaterialNeedsGear(normalized);
                    passThrough.Add((contributor, normalized, null, null, false));
                    continue;
                }
                if (dependency is null)
                    return MashupPlanFailure(ResultCode.MashupReimportRequired,
                        $"Material {normalized} is missing from the saved dependencies of {contributor.Context.SourceModName ?? contributor.Context.ContextId}. Re-import that model.");
                if (!IsValidMashupLocator(dependency.Resource, ".mtrl") ||
                    !IsConsistentMashupMaterial(dependency))
                    return MashupPlanFailure(ResultCode.MashupReimportRequired,
                        $"Material {normalized} has invalid source data. Re-import that model.");
                // Penumbra FileSwaps do not chain through another mod's redirections, so an external
                // modded material on an incoming contributor that isn't bundled keeps its own name. The game
                // looks for it in the active model's material folder, so that has to be where it is (checked below).
                var isModSource = string.Equals(
                    dependency.Resource.Kind, InstantEditImportContext.ModSource, StringComparison.OrdinalIgnoreCase);
                var ownedByParticipant = isModSource &&
                    IsSafeModName(dependency.Resource.SourceModDirectory) &&
                    participantDirectories.Contains(dependency.Resource.SourceModDirectory!);
                if (!isActiveContributor && !ownedByParticipant)
                {
                    if (IsSharedBodyMaterialAlias(normalized))
                    {
                        if (!activeIsGear)
                            return SkinMaterialNeedsGear(normalized);
                        passThrough.Add((contributor, normalized, NormalizeGamePath(dependency.GamePath),
                            dependency.Resource.Sha256, false));
                        continue;
                    }
                    if (isModSource &&
                        !MashupService.CanBundleExternalMashupDependencies(dependency, bundleExternalDependencies))
                    {
                        passThrough.Add((contributor, normalized, NormalizeGamePath(dependency.GamePath),
                            dependency.Resource.Sha256, true));
                        continue;
                    }
                }
                resolved.Add((contributor, normalized, dependency));
            }
        }

        var activeMaterials = resolved.Where(item => string.Equals(
            item.Contributor.Context.ContextId, activeContext.ContextId, StringComparison.Ordinal)).ToArray();
        if (activeMaterials.Length == 0)
            return MashupPlanFailure(ResultCode.MashupMaterialMissing, "The active model has no saved materials.");
        var assignments = new List<MashupMaterialAssignment>(resolved.Count);
        var usedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathByAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in activeMaterials)
        {
            var gamePath = NormalizeGamePath(item.Dependency.GamePath);
            if (!IsSafeGameResourcePath(gamePath, ".mtrl"))
                return MashupPlanFailure(ResultCode.MashupMaterialPathUnsafe,
                    $"Active material path is unsafe: {item.Dependency.GamePath}.");
            var alias = item.ModelMaterial;
            // Some converted models name a material as "/" plus its full game path; the game loads that path.
            var namesItsPath = string.Equals(alias, "/" + gamePath, StringComparison.OrdinalIgnoreCase);
            if (!namesItsPath && !IsSafeModelMaterialAlias(alias))
                return MashupPlanFailure(ResultCode.MashupMaterialAliasUnsafe,
                    $"Active material alias is unsafe: {alias}.");
            var parsed = ParseCanonicalMaterialFamily(Path.GetFileName(gamePath));
            var slot = parsed?.Slot.ToString();
            if (!usedAliases.Add(alias))
                return MashupPlanFailure(ResultCode.MashupMaterialAliasConflict,
                    $"Active materials conflict at alias {alias}.");
            if (!usedPaths.Add(gamePath))
                return MashupPlanFailure(ResultCode.MashupMaterialPathConflict,
                    $"Active materials conflict at {gamePath}.");
            pathByAlias[alias] = gamePath;
            assignments.Add(new MashupMaterialAssignment(
                item.Contributor.Context.ContextId, item.ModelMaterial, alias, gamePath, slot));
        }

        // Reject pass-through materials that would collide with another material's alias pointing at a
        // different game path, or with a different file at the same one: the model can name only one of them.
        var hashByAlias = activeMaterials.ToDictionary(
            item => item.ModelMaterial, item => item.Dependency.Resource.Sha256, StringComparer.OrdinalIgnoreCase);
        foreach (var item in passThrough)
        {
            if (item.GamePath is not null)
            {
                if (pathByAlias.TryGetValue(item.ModelMaterial, out var existingPath) &&
                    !string.Equals(existingPath, item.GamePath, StringComparison.OrdinalIgnoreCase))
                    return MashupPlanFailure(ResultCode.MashupMaterialAliasConflict,
                        $"External material {item.ModelMaterial} conflicts with another material at {existingPath}. Enable Bundle Dependencies to include it.");
                // Skin materials load from the wearer's body mod whatever each import captured.
                if (item.Sha256 is not null && !IsSharedBodyMaterialAlias(item.ModelMaterial) &&
                    hashByAlias.TryGetValue(item.ModelMaterial, out var existingHash) &&
                    !string.Equals(existingHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    return MashupPlanFailure(ResultCode.MashupMaterialAliasConflict,
                        $"External material {item.ModelMaterial} differs from another material with the same name.");
                pathByAlias[item.ModelMaterial] = item.GamePath;
                if (item.Sha256 is not null)
                    hashByAlias.TryAdd(item.ModelMaterial, item.Sha256);
            }
            usedAliases.Add(item.ModelMaterial);
            if (item.GamePath is not null)
                usedPaths.Add(item.GamePath);
        }

        var incomingMaterials = resolved.Where(item => !string.Equals(
            item.Contributor.Context.ContextId, activeContext.ContextId, StringComparison.Ordinal)).ToArray();
        string? targetDirectory = null;
        if (incomingMaterials.Length > 0 || passThrough.Any(item => item.MustResolveAtTarget))
        {
            var target = SelectIncomingMashupMaterialDirectory(
                activeContext.GamePath, activeMaterials.Select(item => item.Dependency));
            if (target.Ambiguous)
                return MashupPlanFailure(ResultCode.MashupTargetMaterialDirectoryAmbiguous,
                    "Several material folders for this model match equally well.");
            if (target.Directory is null || !IsSafeGameResourcePath(
                    $"{target.Directory}/placeholder.mtrl", ".mtrl"))
                return MashupPlanFailure(ResultCode.MashupTargetMaterialDirectoryInvalid,
                    "Couldn't find a safe material folder for the active model.");
            targetDirectory = target.Directory;
        }

        // The game builds a gear material's path from the wearing model's folder, so a material another
        // mod serves keeps working under its own name only when it already sits in that folder.
        foreach (var item in passThrough.Where(item => item.MustResolveAtTarget))
            if (!string.Equals(GamePathDirectory(item.GamePath!), targetDirectory, StringComparison.OrdinalIgnoreCase))
                return MashupPlanFailure(ResultCode.MashupExternalMaterialUnresolved, bundleExternalDependencies
                    ? $"{item.ModelMaterial} comes from another mod and can't be bundled into this mashup."
                    : $"{item.ModelMaterial} comes from another mod. Turn on Bundle Dependencies to include it.");

        if (incomingMaterials.Length > 0 && targetDirectory is not null)
        {
            var modelStem = CanonicalTargetModelStem(activeContext.GamePath, targetDirectory);
            if (!Regex.IsMatch(modelStem, @"^[a-z]\d{4}[a-z]\d{4}.*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return MashupPlanFailure(ResultCode.MashupTargetMaterialFamilyAmbiguous,
                    "Couldn't work out the material naming pattern for the active model.");
            var prefix = $"mt_{modelStem}";
            var suffix = CanonicalTargetRaceSuffix(activeContext.GamePath, targetDirectory);
            var usedSlots = new HashSet<char> { 'a' };
            foreach (var assignment in assignments.Where(item => string.Equals(
                         GamePathDirectory(item.GamePath), targetDirectory, StringComparison.OrdinalIgnoreCase)))
            {
                var parsed = ParseCanonicalMaterialFamily(Path.GetFileName(assignment.GamePath));
                if (parsed is not null &&
                    string.Equals(parsed.Value.Prefix, prefix, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(parsed.Value.Suffix, suffix, StringComparison.OrdinalIgnoreCase))
                    usedSlots.Add(parsed.Value.Slot);
            }

            foreach (var item in incomingMaterials)
            {
                char? allocated = null;
                string? gamePath = null;
                string? alias = null;
                for (var candidate = 'b'; candidate <= 'z'; candidate++)
                {
                    if (usedSlots.Contains(candidate))
                        continue;
                    var fileName = $"{prefix}_{candidate}{suffix}.mtrl";
                    var candidateAlias = "/" + fileName;
                    var candidatePath = $"{targetDirectory}/{fileName}";
                    if (usedAliases.Contains(candidateAlias) || usedPaths.Contains(candidatePath))
                        continue;
                    allocated = candidate;
                    alias = candidateAlias;
                    gamePath = candidatePath;
                    break;
                }
                if (allocated is null || gamePath is null || alias is null)
                    return MashupPlanFailure(ResultCode.MashupMaterialSlotsExhausted,
                        "No material slots remain between b and z.");
                usedSlots.Add(allocated.Value);
                usedAliases.Add(alias);
                usedPaths.Add(gamePath);
                assignments.Add(new MashupMaterialAssignment(
                    item.Contributor.Context.ContextId,
                    item.ModelMaterial,
                    alias,
                    gamePath,
                    allocated.Value.ToString()));
            }
        }

        foreach (var item in passThrough)
            assignments.Add(new MashupMaterialAssignment(
                item.Contributor.Context.ContextId, item.ModelMaterial, item.ModelMaterial, string.Empty, null,
                PassThrough: true));

        var fingerprintSource = $"bundleExternalDependencies={bundleExternalDependencies}\n" +
            string.Join("\n", assignments.Select(item =>
                $"{item.ContextId}\0{item.ModelMaterial.ToLowerInvariant()}\0{item.Alias.ToLowerInvariant()}\0{item.GamePath.ToLowerInvariant()}\0{item.PassThrough}"));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintSource)))
            .ToLowerInvariant();
        return new MashupPlanResult(true, ResultCode.MashupPlanReady, "Mashup material plan is ready.", assignments, fingerprint);
    }

    private static MashupPlanResult MashupPlanFailure(ResultCode code, string message)
        => new(false, code, message, Array.Empty<MashupMaterialAssignment>());

    internal static bool IsValidMashupContributorCount(string destination, int count)
        => count is >= 1 and <= 16 &&
           (!string.Equals(destination, "active_mod", StringComparison.Ordinal) || count >= 2);

    private static (string Prefix, string Suffix, char Slot)? ParseCanonicalMaterialFamily(string fileName)
    {
        var match = Regex.Match(fileName,
            @"^(?<prefix>mt_.+)_(?<slot>[a-z])(?<suffix>_c\d{4})?\.mtrl$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success
            ? (match.Groups["prefix"].Value, match.Groups["suffix"].Value,
                char.ToLowerInvariant(match.Groups["slot"].Value[0]))
            : null;
    }

    private static string GamePathDirectory(string value)
    {
        var normalized = NormalizeGamePath(value);
        var separator = normalized.LastIndexOf('/');
        return separator > 0 ? normalized[..separator] : string.Empty;
    }

    private static (string? Directory, bool Ambiguous) SelectIncomingMashupMaterialDirectory(
        string modelGamePath,
        IEnumerable<MaterialDependency> activeMaterials)
    {
        var modelAssetDirectory = ModelAssetDirectory(modelGamePath);
        if (modelAssetDirectory is null)
            return (null, false);
        var modelFamily = AssetFamilyKey(modelAssetDirectory);
        var candidates = activeMaterials
            .Select(material => GamePathDirectory(material.GamePath))
            .Where(directory => IsSafeGameResourcePath($"{directory}/placeholder.mtrl", ".mtrl"))
            .Where(directory => string.Equals(
                AssetFamilyKey(MaterialAssetDirectory(directory)), modelFamily,
                StringComparison.OrdinalIgnoreCase))
            .GroupBy(directory => directory, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Directory: group.Key, Count: group.Count()))
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Directory, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length > 1 && candidates[0].Count == candidates[1].Count)
            return (null, true);
        if (candidates.Length > 0)
            return (candidates[0].Directory, false);

        var normalizedModelPath = NormalizeGamePath(modelGamePath);
        var fallback = normalizedModelPath.Contains("/face/f", StringComparison.OrdinalIgnoreCase) ||
                       normalizedModelPath.Contains("/zear/z", StringComparison.OrdinalIgnoreCase)
            ? $"{modelAssetDirectory}/material"
            : $"{modelAssetDirectory}/material/v0001";
        return IsSafeGameResourcePath($"{fallback}/placeholder.mtrl", ".mtrl")
            ? (fallback, false)
            : (null, false);
    }

    private static string? ModelAssetDirectory(string modelGamePath)
    {
        var normalized = NormalizeGamePath(modelGamePath);
        var marker = normalized.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase);
        return marker > 0 ? normalized[..marker] : null;
    }

    private static string? MaterialAssetDirectory(string materialDirectory)
    {
        var normalized = NormalizeGamePath(materialDirectory);
        var marker = normalized.LastIndexOf("/material", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0)
            return null;
        var suffix = normalized[(marker + "/material".Length)..];
        if (suffix.Length > 0 && !Regex.IsMatch(suffix, @"^/v\d{4}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return null;
        return normalized[..marker];
    }

    private static string? AssetFamilyKey(string? assetDirectory)
    {
        if (string.IsNullOrWhiteSpace(assetDirectory))
            return null;
        return string.Join("/", NormalizeGamePath(assetDirectory)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !Regex.IsMatch(segment, @"^c\d{4}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
    }

    private static MashupPlanResult SkinMaterialNeedsGear(string alias)
        => MashupPlanFailure(ResultCode.MashupExternalMaterialUnresolved,
            $"Skin material {alias} only loads on head, body, hands, legs or feet gear.");

    /// <summary>
    /// A captured material loads from <see cref="MaterialDependency.GamePath"/>, the path its model's name resolves to.
    /// Its file sits at the same path, except a game file a mashup reaches through a file swap
    /// (a mashup mod's own Context records the swap that way).
    /// </summary>
    internal static bool IsConsistentMashupMaterial(MaterialDependency dependency)
        => string.Equals(dependency.Resource.Kind, InstantEditImportContext.GameSource, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(NormalizeGamePath(dependency.GamePath),
               NormalizeGamePath(dependency.Resource.GamePath), StringComparison.OrdinalIgnoreCase);

    internal static bool IsSharedBodyMaterialAlias(string alias)
        => IsSafeModelMaterialAlias(alias) &&
           Regex.IsMatch(alias, @"^/mt_c\d{4}b0001(?:_[a-z0-9_]+)?\.mtrl$",
               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsSafeModelMaterialAlias(string alias)
        => alias.Length is > 1 and <= 260 &&
           alias[0] == '/' &&
           alias.IndexOf('/', 1) < 0 &&
           !alias.Contains('\\') &&
           !alias.Contains('\0') &&
           alias.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) &&
           alias.AsSpan(1) is not "." and not "..";

    private static string CanonicalTargetModelStem(string modelGamePath, string targetMaterialDirectory)
    {
        var stem = Path.GetFileNameWithoutExtension(NormalizeGamePath(modelGamePath));
        var componentMatches = Regex.Matches(
            NormalizeGamePath(targetMaterialDirectory),
            @"(?:^|/)(?<component>[a-uw-z]\d{4})(?=/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (Match match in componentMatches)
        {
            var component = match.Groups["component"].Value;
            stem = Regex.Replace(
                stem,
                $@"{Regex.Escape(component[..1])}\d{{4}}",
                component,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }
        return stem;
    }

    private static string CanonicalTargetRaceSuffix(string modelGamePath, string targetMaterialDirectory)
    {
        var modelStem = Path.GetFileNameWithoutExtension(NormalizeGamePath(modelGamePath));
        var modelRace = Regex.Match(modelStem, @"^c(?<id>\d{4})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var targetRace = Regex.Match(NormalizeGamePath(targetMaterialDirectory), @"(?:^|/)c(?<id>\d{4})(?=/|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return modelRace.Success && targetRace.Success && !string.Equals(
            modelRace.Groups["id"].Value, targetRace.Groups["id"].Value, StringComparison.OrdinalIgnoreCase)
            ? $"_c{modelRace.Groups["id"].Value}"
            : string.Empty;
    }

    internal static string AllocateMashupTexturePath(
        string activeModelGamePath,
        char slot,
        string usage,
        int textureIndex,
        IReadOnlyDictionary<string, string> mappings,
        IReadOnlyDictionary<string, string>? reserved = null)
    {
        var modelPath = NormalizeGamePath(activeModelGamePath);
        var marker = modelPath.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0)
            throw new InvalidDataException("The active model has no standard texture folder.");
        var directory = modelPath[..marker] + "/texture";
        var stem = Path.GetFileNameWithoutExtension(modelPath);
        var role = usage switch
        {
            "normal" => "n",
            "diffuse" => "d",
            "mask" or "specular" => "s",
            "index" => "id",
            "occlusion" => "o",
            "flow" => "f",
            "decal" => "decal",
            _ => $"t{textureIndex + 1:D2}",
        };
        var baseName = $"{stem}_{slot}_{role}";
        for (var suffix = 1; suffix < 10_000; suffix++)
        {
            var discriminator = suffix == 1 ? string.Empty : $"_{suffix}";
            var candidate = $"{directory}/{baseName}{discriminator}.tex";
            var dx11Candidate = Dx11TexturePath(candidate, 0x8000);
            if (!mappings.ContainsKey(candidate) && !mappings.ContainsKey(dx11Candidate) &&
                reserved?.ContainsKey(candidate) != true && reserved?.ContainsKey(dx11Candidate) != true)
                return candidate;
        }
        throw new InvalidDataException("No unused texture name is available.");
    }

    internal static string RetargetMashupTexturePath(
        string activeModelGamePath,
        string sourceModelGamePath,
        string storedTexturePath)
    {
        var targetModelPath = NormalizeGamePath(activeModelGamePath);
        var sourceModelPath = NormalizeGamePath(sourceModelGamePath);
        var texturePath = NormalizeGamePath(storedTexturePath);
        var modelMarker = targetModelPath.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase);
        if (modelMarker <= 0)
            throw new InvalidDataException("The active model has no standard texture folder.");
        if (!IsSafeGameResourcePath(texturePath, ".tex"))
            throw new InvalidDataException("The saved texture path is unsafe.");

        var separator = texturePath.LastIndexOf('/');
        var fileName = separator >= 0 ? texturePath[(separator + 1)..] : texturePath;
        var sourceIdentities = ModelPathIdentities(sourceModelPath);
        var targetIdentities = ModelPathIdentities(targetModelPath);
        var replacements = MatchModelIdentities(sourceIdentities, targetIdentities);

        // Retarget any same-kind identity present in the actual texture name as
        // well. This covers packs that borrow a texture from another item while
        // still keeping the dependency inside the active model's namespace.
        foreach (var targetIdentity in targetIdentities)
            replacements.TryAdd(targetIdentity.Kind, targetIdentity.Value);

        foreach (var source in sourceIdentities)
        {
            if (!replacements.TryGetValue(source.Kind, out var replacement) ||
                string.Equals(source.Value, replacement, StringComparison.OrdinalIgnoreCase))
                continue;
            fileName = ReplaceBoundedModelIdentity(fileName, source.Value, replacement);
        }

        foreach (Match match in Regex.Matches(
                     fileName,
                     @"(?<![a-z])(?<identity>[a-z]\d{4})(?!\d)",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            var identity = match.Groups["identity"].Value;
            if (replacements.TryGetValue(char.ToLowerInvariant(identity[0]), out var replacement))
                fileName = ReplaceBoundedModelIdentity(fileName, identity, replacement);
        }

        var target = $"{targetModelPath[..modelMarker]}/texture/{fileName}";
        if (!IsSafeGameResourcePath(target, ".tex"))
            throw new InvalidDataException("The retargeted texture path is unsafe.");
        return target;
    }

    internal static string PlanMashupTexturePath(
        string activeModelGamePath,
        string sourceModelGamePath,
        string storedTexturePath,
        string? materialSlot,
        string usage,
        int textureIndex,
        IReadOnlyList<(ushort Flags, string Hash)> textures,
        IReadOnlyDictionary<string, string> textureHashByGamePath,
        IReadOnlyDictionary<string, string> mappings)
    {
        if (textures.Count == 0)
            throw new InvalidDataException("The texture group is empty.");

        var target = RetargetMashupTexturePath(activeModelGamePath, sourceModelGamePath, storedTexturePath);
        if (MashupTexturePathConflicts(target, textures, textureHashByGamePath))
        {
            var slot = !string.IsNullOrWhiteSpace(materialSlot) &&
                       materialSlot!.Length == 1 && char.IsAsciiLetterLower(materialSlot[0])
                ? materialSlot[0]
                : 'a';
            target = AllocateMashupTexturePath(
                activeModelGamePath, slot, usage, textureIndex, mappings, textureHashByGamePath);
        }

        if (MashupTexturePathConflicts(target, textures, textureHashByGamePath))
            throw new InvalidDataException("The generated texture path still conflicts.");
        return target;
    }

    internal static bool MashupTexturePathConflicts(
        string storedTexturePath,
        IReadOnlyList<(ushort Flags, string Hash)> textures,
        IReadOnlyDictionary<string, string> textureHashByGamePath)
    {
        var proposed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var texture in textures)
        {
            var effective = Dx11TexturePath(storedTexturePath, texture.Flags);
            if ((textureHashByGamePath.TryGetValue(effective, out var existingHash) &&
                 !string.Equals(existingHash, texture.Hash, StringComparison.OrdinalIgnoreCase)) ||
                (proposed.TryGetValue(effective, out var proposedHash) &&
                 !string.Equals(proposedHash, texture.Hash, StringComparison.OrdinalIgnoreCase)))
                return true;
            proposed[effective] = texture.Hash;
        }
        return false;
    }

    private static IReadOnlyList<(char Kind, string Value)> ModelPathIdentities(string modelGamePath)
    {
        var marker = modelGamePath.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0)
            return [];
        return Regex.Matches(
                modelGamePath,
                @"(?<![a-z])(?<identity>[a-z]\d{4})(?!\d)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Groups["identity"].Value.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(identity => (identity[0], identity))
            .ToArray();
    }

    private static Dictionary<char, string> MatchModelIdentities(
        IReadOnlyList<(char Kind, string Value)> source,
        IReadOnlyList<(char Kind, string Value)> target)
    {
        var result = new Dictionary<char, string>();
        foreach (var sourceIdentity in source)
        {
            var sameKind = target.FirstOrDefault(item => item.Kind == sourceIdentity.Kind);
            if (sameKind.Value is not null)
                result[sourceIdentity.Kind] = sameKind.Value;
        }

        var unmatchedSource = source.Where(item => !result.ContainsKey(item.Kind)).ToArray();
        var usedTargetKinds = result.Values
            .Select(value => char.ToLowerInvariant(value[0]))
            .ToHashSet();
        var unmatchedTarget = target.Where(item => !usedTargetKinds.Contains(item.Kind)).ToArray();
        var count = Math.Min(unmatchedSource.Length, unmatchedTarget.Length);
        for (var index = 1; index <= count; ++index)
            result[unmatchedSource[^index].Kind] = unmatchedTarget[^index].Value;
        return result;
    }

    private static string ReplaceBoundedModelIdentity(string value, string source, string target)
        => Regex.Replace(
            value,
            $@"(?<![a-z]){Regex.Escape(source)}(?!\d)",
            target,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    internal static string NormalizeModelMaterial(string value)
    {
        var normalized = Regex.Replace((value ?? string.Empty).Trim(), @"\.\d{3}$", string.Empty);
        if (!normalized.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            normalized += ".mtrl";
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        return normalized;
    }

    /// <summary> What a mashup's description starts with; it tells a mashup's group in the active mod from any other. </summary>
    internal const string MashupDescriptionPrefix = "Mashup created by XIV Instant Edit from ";

    internal static string FormatMashupDescription(
        IReadOnlyList<MashupContributor> contributors,
        IReadOnlyList<string>? requiredExternalMods = null)
    {
        var names = contributors
            .Select(item => item.Context.SourceModName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!.Replace("\"", "'", StringComparison.Ordinal))
            .ToArray();
        var quoted = names.Select(name => $"\"{name}\"").ToArray();
        var joined = quoted.Length switch
        {
            0 => string.Empty,
            1 => quoted[0],
            2 => $"{quoted[0]} and {quoted[1]}",
            _ => $"{string.Join(", ", quoted[..^1])}, and {quoted[^1]}",
        };
        var description = $"{MashupDescriptionPrefix}{joined}.";
        return requiredExternalMods is { Count: > 0 }
            ? $"{description}\n\nRequires external mods: {string.Join(", ", requiredExternalMods)}."
            : description;
    }

    internal static IReadOnlyList<string> ExternalMashupWarnings(IReadOnlyList<string> requiredExternalMods)
        => requiredExternalMods.Count == 0
            ? Array.Empty<string>()
            : [$"Keep these external mods enabled in the active collection: {string.Join(", ", requiredExternalMods)}."];

    internal static bool IsValidMashupLocator(SourceResourceLocator locator, string extension)
        => IsSafeGameResourcePath(locator.GamePath, extension) &&
           locator.Sha256.Length == 64 && locator.Sha256.All(Uri.IsHexDigit) &&
           (string.Equals(locator.Kind, InstantEditImportContext.GameSource, StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(locator.Kind, InstantEditImportContext.ModSource, StringComparison.OrdinalIgnoreCase) &&
             IsSafeModName(locator.SourceModDirectory) &&
             IsSafeRelativeResourcePath(locator.SourceRelativePath)));

    internal static byte[] RewriteMaterialTexturePaths(
        byte[] materialBytes,
        IReadOnlyDictionary<string, string> rewrites)
    {
        if (rewrites.Count == 0)
            return materialBytes.ToArray();
        var mtrl = MaterialPreviewBundleBuilder.LooseLuminaFile.Load<MtrlFile>(materialBytes);
        var stringTableStart = checked(16 + 4 * (
            mtrl.FileHeader.TextureCount + mtrl.FileHeader.UvSetCount + mtrl.FileHeader.ColorSetCount));
        var oldStringTableEnd = checked(stringTableStart + mtrl.FileHeader.StringTableSize);
        if (oldStringTableEnd > materialBytes.Length)
            throw new InvalidDataException("the MTRL string table is truncated");

        var offsetMap = new Dictionary<int, int>();
        using var stringStream = new MemoryStream();
        for (var cursor = 0; cursor < mtrl.Strings.Length;)
        {
            var end = Array.IndexOf(mtrl.Strings, (byte)0, cursor);
            if (end < 0)
                end = mtrl.Strings.Length;
            var oldValue = Encoding.UTF8.GetString(mtrl.Strings, cursor, end - cursor);
            var value = rewrites.TryGetValue(NormalizeGamePath(oldValue), out var replacement)
                ? replacement
                : oldValue;
            offsetMap[cursor] = checked((int)stringStream.Position);
            stringStream.Write(Encoding.UTF8.GetBytes(value));
            if (end < mtrl.Strings.Length)
                stringStream.WriteByte(0);
            cursor = end < mtrl.Strings.Length ? end + 1 : end;
        }

        var newStrings = stringStream.ToArray();
        if (newStrings.Length > ushort.MaxValue)
            throw new InvalidDataException("rewritten MTRL string table is too large");
        var newLength = checked(materialBytes.Length - mtrl.Strings.Length + newStrings.Length);
        if (newLength > ushort.MaxValue)
            throw new InvalidDataException("rewritten MTRL is too large");
        var rewritten = new byte[newLength];
        materialBytes.AsSpan(0, stringTableStart).CopyTo(rewritten);
        newStrings.CopyTo(rewritten, stringTableStart);
        materialBytes.AsSpan(oldStringTableEnd).CopyTo(rewritten.AsSpan(stringTableStart + newStrings.Length));

        static void RewriteOffset(byte[] bytes, int position, IReadOnlyDictionary<int, int> offsets)
        {
            var oldOffset = BitConverter.ToUInt16(bytes, position);
            if (!offsets.TryGetValue(oldOffset, out var newOffset) || newOffset > ushort.MaxValue)
                throw new InvalidDataException("an MTRL string offset is invalid");
            BitConverter.TryWriteBytes(bytes.AsSpan(position, sizeof(ushort)), (ushort)newOffset);
        }

        BitConverter.TryWriteBytes(rewritten.AsSpan(4, sizeof(ushort)), (ushort)newLength);
        BitConverter.TryWriteBytes(rewritten.AsSpan(8, sizeof(ushort)), (ushort)newStrings.Length);
        RewriteOffset(rewritten, 10, offsetMap);
        var entryCount = mtrl.FileHeader.TextureCount + mtrl.FileHeader.UvSetCount + mtrl.FileHeader.ColorSetCount;
        for (var index = 0; index < entryCount; ++index)
            RewriteOffset(rewritten, 16 + index * 4, offsetMap);

        var validated = MaterialPreviewBundleBuilder.LooseLuminaFile.Load<MtrlFile>(rewritten);
        foreach (var replacement in rewrites.Values)
            if (!validated.TextureOffsets.Any(offset =>
                    string.Equals(ReadNullTerminated(validated.Strings, offset.Offset), replacement,
                        StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("rewritten MTRL did not retain every texture alias");
        return rewritten;
    }
}
