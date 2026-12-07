using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> Normalizes a committed mod's file layout and removes duplicate files, all or nothing. </summary>
internal static class ModCleanup
{
    private const string OwnershipMarkerFile = ".instant-edit-owner.json";

    private sealed record CleanupMapping(
        JsonObject Files,
        string GamePath,
        string OldRelativePath,
        string CanonicalPath);

    internal sealed record ModCleanupResult(
        IReadOnlyList<string> Warnings,
        ModPathRemap? PathRemap);

    /// <summary>
    /// Normalize and deduplicate a committed mod without relying on a
    /// Penumbra-version-specific IPC endpoint. The complete directory is
    /// snapshotted before mutation so a failure puts back every file cleanup
    /// wrote and leaves the rest of the folder alone. Once meta.json is written the
    /// mod is complete: old files that can't be deleted are warnings.
    /// With <paramref name="onlyGroupName"/> only that group's mappings are moved and merged: a mashup into
    /// a mod the user already has leaves every other mapping and file where it is, so what is keyed by path
    /// (restore points, the Studio ledger, hair skeleton physics) stays valid.
    /// </summary>
    internal static ModCleanupResult NormalizeAndDeduplicateMod(
        string modRoot, string modDirectory, string? onlyGroupName = null)
    {
        try
        {
            var root = NormalizePhysicalPath(modRoot)
                ?? throw new InvalidDataException("The Penumbra mod folder is invalid.");
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The Penumbra mod folder is unavailable or unsafe.");

            var mappings = new List<CleanupMapping>();
            // With onlyGroupName, the files the rest of the mod maps: the group's new paths must not land on one.
            var mappedOutside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddOutside(JsonNode? container)
            {
                if (container is JsonObject value && value["Files"] is JsonObject files)
                    foreach (var pair in files)
                        if (TryNormalizeModContentPath(JsonString(pair.Value), out var path))
                            mappedOutside.Add(path);
            }

            void AddContainer(JsonNode? container, string? groupName, string? optionName, string jsonPath)
            {
                if (container is not JsonObject value || value["Files"] is not JsonObject files)
                    return;
                if (onlyGroupName is not null && groupName is null)
                {
                    AddOutside(value);
                    return;
                }

                var group = SafeModPathSegment(groupName);
                var option = SafeModPathSegment(optionName);
                foreach (var pair in files.ToArray())
                {
                    var oldRelative = JsonString(pair.Value);
                    if (string.IsNullOrWhiteSpace(oldRelative))
                        continue;
                    if (!TryNormalizeModContentPath(oldRelative, out var normalizedOld))
                        throw new InvalidDataException($"The mapping {jsonPath}:{pair.Key} has a file path that isn't allowed.");

                    var gamePath = NormalizeCanonicalGamePath(pair.Key);
                    if (!TryNormalizeModContentPath(gamePath, out gamePath))
                        throw new InvalidDataException($"The mapping {jsonPath}:{pair.Key} has a game path that isn't allowed.");

                    var canonical = BuildCanonicalModPath(group, option, gamePath);
                    mappings.Add(new CleanupMapping(files, pair.Key, normalizedOld, canonical));
                }
            }

            void AddGroup(JsonNode? group, string jsonPath)
            {
                if (group is not JsonObject value)
                    return;
                var groupName = JsonString(value["Name"]);
                if (string.IsNullOrWhiteSpace(groupName))
                    groupName = "Unnamed group";
                if (onlyGroupName is not null && !string.Equals(groupName, onlyGroupName, StringComparison.Ordinal))
                {
                    AddOutside(value);
                    foreach (var key in new[] { "Options", "Containers" })
                        if (value[key] is JsonArray entries)
                            foreach (var entry in entries)
                                AddOutside(entry);
                    return;
                }

                if (value["Files"] is JsonObject)
                    AddContainer(value, groupName, "None", jsonPath);
                if (value["Options"] is JsonArray options)
                    for (var index = 0; index < options.Count; ++index)
                    {
                        var option = options[index] as JsonObject;
                        AddContainer(option, groupName, JsonString(option?["Name"]) ?? $"Option {index + 1}",
                            $"{jsonPath}.Options[{index}]");
                    }
                if (value["Containers"] is JsonArray containers)
                    for (var index = 0; index < containers.Count; ++index)
                    {
                        var container = containers[index] as JsonObject;
                        AddContainer(container, groupName, JsonString(container?["Name"]) ?? $"Container {index + 1}",
                            $"{jsonPath}.Containers[{index}]");
                    }
            }

            var meta = LoadV4ModMetadata(root);
            var loadedMeta = meta.ToJsonString();
            AddContainer(meta["DefaultData"], null, null, "meta.json.DefaultData");
            if (meta["Groups"] is JsonArray groups)
                for (var index = 0; index < groups.Count; ++index)
                    AddGroup(groups[index], $"meta.json.Groups[{index}]");

            // A mod without any Files mappings cannot be safely normalized: it
            // may use a layout owned by a newer Penumbra schema. Keep it intact.
            if (mappings.Count == 0)
                return new ModCleanupResult([], null);

            // A file that many options map is read and held once: the bytes are kept per distinct content,
            // not per mapping, so a 40 MB texture shared by thirty options is 40 MB in memory, not 1.2 GB.
            var contentByHash = new Dictionary<string, List<CleanupMapping>>(StringComparer.OrdinalIgnoreCase);
            var bytesByHash = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var hashBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pathHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mapping in mappings)
            {
                var source = SafeContentPath(root, mapping.OldRelativePath);
                if (!File.Exists(source) || !IsSafeModResourceFile(root, source))
                    throw new InvalidDataException($"A referenced file is missing or not allowed: {mapping.OldRelativePath}");
                if (!hashBySource.TryGetValue(source, out var hash))
                {
                    var bytes = File.ReadAllBytes(source);
                    hash = Convert.ToHexString(SHA256.HashData(bytes));
                    hashBySource[source] = hash;
                    bytesByHash.TryAdd(hash, bytes);   // identical files under different names are kept once too
                }
                if (pathHash.TryGetValue(mapping.CanonicalPath, out var existingHash) &&
                    !string.Equals(existingHash, hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Different files map to the same destination path: {mapping.CanonicalPath}");
                pathHash[mapping.CanonicalPath] = hash;
                if (!contentByHash.TryGetValue(hash, out var sameContent))
                    contentByHash[hash] = sameContent = [];
                sameContent.Add(mapping);
            }

            var keeperByHash = contentByHash.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Select(mapping => mapping.CanonicalPath)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(path => path, StringComparer.Ordinal)
                    .First(),
                StringComparer.OrdinalIgnoreCase);
            var desiredFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var remappedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var content in contentByHash)
            {
                var keeper = keeperByHash[content.Key];
                desiredFiles[keeper] = bytesByHash[content.Key];
                foreach (var mapping in content.Value)
                {
                    mapping.Files[mapping.GamePath] = keeper;
                    AddPathRemap(remappedPaths, mapping.OldRelativePath, keeper);
                }
            }
            // Another group can map the path this group's file goes to (an earlier mashup group renamed in Penumbra keeps
            // its files where they are); writing there would change that group too.
            foreach (var (keeper, bytes) in desiredFiles)
            {
                if (!mappedOutside.Contains(keeper))
                    continue;
                var existing = SafeContentPath(root, keeper);
                if (File.Exists(existing) && !File.ReadAllBytes(existing).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException($"Another group in this mod already uses {keeper}.");
            }

            var image = onlyGroupName is null ? JsonString(meta["Image"]) : null;
            if (!string.IsNullOrWhiteSpace(image))
            {
                if (!TryNormalizeModContentPath(image, out var imagePath))
                    throw new InvalidDataException("The linked mod image path is unsafe.");
                var imagePhysical = SafeContentPath(root, imagePath);
                if (File.Exists(imagePhysical) && IsSafeModResourceFile(root, imagePhysical))
                {
                    var imageBytes = File.ReadAllBytes(imagePhysical);
                    if (desiredFiles.TryGetValue(imagePath, out var mappedBytes) &&
                        !mappedBytes.AsSpan().SequenceEqual(imageBytes))
                        throw new InvalidDataException($"The mod image uses the same path as a mapped file: {imagePath}");
                    desiredFiles[imagePath] = imageBytes;
                }
            }

            EnsureNoReparsePoints(root);
            var snapshot = CreateCleanupSnapshot(root, desiredFiles.Keys);
            try
            {
                foreach (var file in desiredFiles)
                    WriteModContentAtomic(root, file.Key, file.Value);
                lock (Studio.Services.Project.ModFiles.Gate)
                {
                    // A Studio save in the meantime would be lost by writing the copy read above.
                    if (LoadV4ModMetadata(root).ToJsonString() != loadedMeta)
                        throw new IOException("meta.json changed while the mod was being cleaned up.");
                    TouchV4ModMetadata(meta);
                    WriteJsonAtomic(Path.Combine(root, "meta.json"), meta);
                }
            }
            catch
            {
                RestoreCleanupSnapshot(root, snapshot, desiredFiles.Keys);
                throw;
            }

            // The mod is complete from here; an old file that can't be deleted is only left over.
            var warnings = new List<string>();
            // Only files an old mapping pointed at can have become redundant; readmes,
            // images and unmapped extras belong to the mod and stay.
            var previouslyMapped = mappings.Select(mapping => mapping.OldRelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var emptied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray())
                {
                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (IsModMetadataFile(relative) || desiredFiles.ContainsKey(relative) ||
                        !previouslyMapped.Contains(relative) || mappedOutside.Contains(relative))
                        continue;
                    try
                    {
                        File.Delete(file);
                        emptied.Add(Path.GetDirectoryName(file)!);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"Mashup cleanup could not delete the unused file {relative}: {e.Message}");
                    }
                }
                // A mod of its own is laid out whole; in someone's mod only the folders this cleanup emptied go.
                if (onlyGroupName is null)
                    DeleteEmptyDirectories(root);
                else
                    DeleteEmptiedDirectories(root, emptied);
            }
            catch (Exception e)
            {
                // meta.json already maps the new paths, so the remap still goes back to the caller.
                warnings.Add($"Mashup cleanup couldn't remove the old files: {e.Message}");
            }
            TryDeleteCleanupSnapshot(snapshot);

            return new ModCleanupResult(warnings, new ModPathRemap(modDirectory, root, remappedPaths));
        }
        catch (Exception e)
        {
            return new ModCleanupResult(
                [$"Mashup cleanup failed, so the mashup was kept as is: {e.Message}"],
                null);
        }
    }

    internal static (IReadOnlyList<string> Warnings, ModPathRemap? PathRemap)
        NormalizeAndDeduplicateModForRegression(string modRoot, string modDirectory, string? onlyGroupName = null)
    {
        var result = NormalizeAndDeduplicateMod(modRoot, modDirectory, onlyGroupName);
        return (result.Warnings, result.PathRemap);
    }

    private static string? SafeModPathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed is "." or ".." || trimmed.EndsWith(".", StringComparison.Ordinal) ||
            trimmed.EndsWith(" ", StringComparison.Ordinal) || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Any(char.IsControl) || trimmed.Contains('/') || trimmed.Contains('\\'))
            throw new InvalidDataException($"The Penumbra group or option name can't be used as a folder name: {value}");
        return trimmed;
    }

    private static string BuildCanonicalModPath(string? group, string? option, string gamePath)
    {
        var parts = new List<string> { "Files" };
        if (group is not null)
            parts.Add(group);
        if (option is not null)
            parts.Add(option);
        parts.Add(gamePath);
        return string.Join('/', parts);
    }

    private static bool TryNormalizeModContentPath(string? path, out string normalized)
    {
        normalized = (path ?? string.Empty).Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        if (normalized.Length == 0 || normalized.Length > 4096 || normalized.Contains('\0') ||
            Path.IsPathRooted(normalized))
            return false;
        return normalized.Split('/').All(segment => segment.Length > 0 && segment is not ("." or ".."));
    }

    private static string SafeContentPath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsPathWithin(path, root) || HasReparsePointInPath(root, path))
            throw new InvalidDataException($"The file path is outside the mod folder: {relative}");
        return path;
    }

    private static void AddPathRemap(IDictionary<string, string> paths, string oldPath, string newPath)
    {
        paths[oldPath] = newPath;
        if (oldPath.StartsWith("Files/", StringComparison.OrdinalIgnoreCase))
            paths[oldPath[6..]] = newPath;
        else
            paths["Files/" + oldPath] = newPath;
    }

    private static bool IsModMetadataFile(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        return normalized.IndexOf('/') < 0 &&
               (normalized.Equals(OwnershipMarkerFile, StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureNoReparsePoints(string root)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The mod contains an unsupported linked path: {entry}");
    }

    /// <summary>
    /// Keeps what a rollback needs, beside the mod: a copy of each file this run is about to write over, and
    /// the folders the mod already has above the files it writes. Never the whole mod. The folder is hidden
    /// and has no meta.json, so Penumbra doesn't take it for a mod.
    /// </summary>
    private static string CreateCleanupSnapshot(string root, IEnumerable<string> filesToWrite)
    {
        var parent = Path.GetDirectoryName(root)
            ?? throw new InvalidDataException("The mod folder has no parent folder.");
        var snapshot = Path.Combine(parent, $".instant-edit-cleanup-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(snapshot).Attributes |= FileAttributes.Hidden;
            foreach (var relative in filesToWrite)
            {
                var native = relative.Replace('/', Path.DirectorySeparatorChar);
                var source = SafeContentPath(root, relative);
                for (var folder = Path.GetDirectoryName(native); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
                {
                    if (!Directory.Exists(Path.Combine(root, folder)))
                        continue;
                    Directory.CreateDirectory(Path.Combine(snapshot, folder));
                    break;
                }
                if (File.Exists(source))
                    File.Copy(source, Path.Combine(snapshot, native), false);
            }
            return snapshot;
        }
        catch
        {
            TryDeleteCleanupSnapshot(snapshot);
            throw;
        }
    }

    private static void RestoreCleanupSnapshot(string root, string snapshot, IEnumerable<string> writtenFiles)
    {
        try
        {
            // A rollback always comes before this run writes meta.json, and only the files this run wrote go
            // back: meta.json and anything else in the folder may be a Studio save made meanwhile.
            foreach (var relative in writtenFiles)
            {
                var native = relative.Replace('/', Path.DirectorySeparatorChar);
                var target = SafeContentPath(root, relative);
                var saved = Path.Combine(snapshot, native);
                if (File.Exists(saved))
                {
                    // A read-only file can't be copied over; the copy brings its attributes back.
                    if (File.Exists(target))
                        File.SetAttributes(target, FileAttributes.Normal);
                    File.Copy(saved, target, true);
                    continue;
                }
                if (File.Exists(target))
                    File.Delete(target);
                // Folders this run made for the file go once empty; folders the mod already had stay.
                for (var parent = Path.GetDirectoryName(native); !string.IsNullOrEmpty(parent);
                     parent = Path.GetDirectoryName(parent))
                {
                    var directory = Path.Combine(root, parent);
                    if (Directory.Exists(Path.Combine(snapshot, parent)) || !Directory.Exists(directory) ||
                        Directory.EnumerateFileSystemEntries(directory).Any())
                        break;
                    Directory.Delete(directory);
                }
            }
        }
        catch (Exception e)
        {
            // The snapshot is now the only intact copy of the mod, so it stays.
            throw new IOException($"Could not restore the mod from its cleanup snapshot, kept at {snapshot}: {e.Message}", e);
        }
        TryDeleteCleanupSnapshot(snapshot);
    }

    private static void TryDeleteCleanupSnapshot(string snapshot)
    {
        try
        {
            if (!Directory.Exists(snapshot))
                return;
            // A copy of a read-only file would stop the delete.
            foreach (var file in Directory.EnumerateFiles(snapshot, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(snapshot, true);
        }
        catch
        {
            // Nothing sweeps it later. What stays is hidden, has no meta.json and holds only the files this run wrote over.
        }
    }

    private static void WriteModContentAtomic(string root, string relative, byte[] bytes)
    {
        if (!TryNormalizeModContentPath(relative, out var normalized))
            throw new InvalidDataException("A normalised content path is unsafe.");
        var target = SafeContentPath(root, normalized);
        var parent = Path.GetDirectoryName(target)
            ?? throw new InvalidDataException("A normalised content path has no parent.");
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, $".instant-edit-cleanup-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static void DeleteEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An empty folder left behind is harmless.
            }
        }
    }

    /// <summary> Deletes each of <paramref name="folders"/> and then its parents, below <paramref name="root"/>, while they are empty. </summary>
    private static void DeleteEmptiedDirectories(string root, IEnumerable<string> folders)
    {
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        foreach (var start in folders.OrderByDescending(path => path.Length))
            for (var folder = Path.GetFullPath(start).TrimEnd(Path.DirectorySeparatorChar);
                 folder.Length > top.Length && IsPathWithin(folder, top);
                 folder = Path.GetDirectoryName(folder)!)
            {
                try
                {
                    if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
                        break;
                    Directory.Delete(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    break;
                }
            }
    }
}
