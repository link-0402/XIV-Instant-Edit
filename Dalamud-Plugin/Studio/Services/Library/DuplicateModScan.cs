using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Library;

/// <summary>
/// What makes two installs of a mod the same: every payload file by relative path, size and SHA-256,
/// and its option structure with ids and write times removed. Not its name: a copy may be renamed.
/// </summary>
internal sealed record ModFingerprint(IReadOnlyList<(string Rel, long Size, string Sha256)> Files, string Structure)
{
    /// <summary>One string that is equal exactly when two fingerprints are.</summary>
    public string Key { get; } = string.Join('\n', Files.Select(f => $"{f.Rel}\0{f.Size}\0{f.Sha256}").Prepend(Structure));
}

/// <summary>The SHA-256 of files read before, each kept while the file's size and write time stay the same.</summary>
internal sealed class FileHashes
{
    private readonly ConcurrentDictionary<string, (long Size, DateTime Written, string Sha256)> _known = new(StringComparer.OrdinalIgnoreCase);
    private int _read;

    /// <summary>How many files had to be read.</summary>
    public int Read => Volatile.Read(ref _read);

    public string Of(string path, Stream stream)
    {
        var (size, written) = (stream.Length, File.GetLastWriteTimeUtc(path));
        if (_known.TryGetValue(path, out var known) && known.Size == size && known.Written == written)
            return known.Sha256;
        var sha = Convert.ToHexString(SHA256.HashData(stream));
        Interlocked.Increment(ref _read);
        _known[path] = (size, written, sha);
        return sha;
    }
}

/// <summary>
/// Mods installed more than once: the same fingerprint, among the mods that share a name (ignoring case and
/// surrounding spaces) or a mod id with another; no others are read. Neither is enough alone: Penumbra gives
/// a TexTools import a new id each time, a copy can be renamed, and mods made from one another share an id
/// with other files. Mod Optimizer's duplicate mod finder, rebuilt here. Dalamud-free.
/// </summary>
internal static class DuplicateModScan
{
    private static readonly HashSet<string> VolatileKeys = new(StringComparer.Ordinal) { "Id", "Identifier", "LastWrite", "ParentSetting" };

    /// <summary>The fingerprint of the mod in a folder, or null when its meta.json can't be read.</summary>
    public static ModFingerprint? Fingerprint(string folder) => Fingerprint(folder, CancellationToken.None);

    public static ModFingerprint? Fingerprint(string folder, CancellationToken token) => Fingerprint(folder, token, null);

    /// <param name="hashes">Files it knows aren't read again; null reads every file.</param>
    public static ModFingerprint? Fingerprint(string folder, CancellationToken token, FileHashes? hashes)
    {
        PenumbraModMeta meta;
        try
        {
            if (!File.Exists(Path.Combine(folder, PenumbraModMeta.FileName)))
                return null;
            meta = PenumbraModMeta.Load(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }

        var structure = new JObject
        {
            ["Default"] = meta.Root["DefaultData"]?.DeepClone(),
            ["Groups"]  = meta.Root["Groups"]?.DeepClone(),
        };
        if (meta.Root["PageNames"] is { } pages)
            structure["PageNames"] = pages.DeepClone();
        Canonicalize(structure);

        var files = new List<(string Rel, long Size, string Sha256)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(folder, path).Replace('\\', '/').ToLowerInvariant();
                if (IsMetadata(rel))
                    continue;
                token.ThrowIfCancellationRequested();
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                files.Add((rel, stream.Length, hashes?.Of(path, stream) ?? Convert.ToHexString(SHA256.HashData(stream))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        files.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        return new ModFingerprint(files, structure.ToString(Formatting.None));
    }

    /// <summary>
    /// Sets of folder names of identical installs, each set sorted by folder name. Mods that share a
    /// name or an id are first compared by their file list (paths and sizes, no reading); only those
    /// whose lists match are hashed.
    /// </summary>
    /// <param name="fingerprint">Reads a mod by its full path; null leaves the mod out.</param>
    public static IReadOnlyList<IReadOnlyList<string>> Find(IReadOnlyList<InstalledMod> mods, Func<string, ModFingerprint?> fingerprint,
        IProgress<CheckProgress>? progress = null, CancellationToken token = default)
    {
        var names = mods.CountBy(mod => NameKey(mod.Name)).ToDictionary();
        var ids = mods.CountBy(mod => mod.Id).ToDictionary();
        var candidates = mods.Where(mod => names[NameKey(mod.Name)] > 1 || mod.Id != Guid.Empty && ids[mod.Id] > 1)
            .GroupBy(mod => Listing(mod.FullPath) ?? $"\0unreadable\0{mod.FolderName}", StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .ToArray();
        var prints = new List<(InstalledMod Mod, string Key)>();
        for (int i = 0; i < candidates.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new CheckProgress("Comparing similar mods", i + 1, candidates.Length));
            if (fingerprint(candidates[i].FullPath) is { } print)
                prints.Add((candidates[i], print.Key));
        }
        return prints.GroupBy(item => item.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => (IReadOnlyList<string>)group.Select(item => item.Mod.FolderName).Order(StringComparer.OrdinalIgnoreCase).ToArray())
            .ToArray();
    }

    internal static string NameKey(string name) => name.Trim().ToLowerInvariant();

    /// <summary>The mod's payload files by relative path and size, without reading them; null when the folder can't be listed.</summary>
    internal static string? Listing(string folder)
    {
        try
        {
            var files = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .Select(file => (Rel: Path.GetRelativePath(folder, file.FullName).Replace('\\', '/').ToLowerInvariant(), file.Length))
                .Where(file => !IsMetadata(file.Rel))
                .OrderBy(file => file.Rel, StringComparer.Ordinal)
                .Select(file => $"{file.Rel}\0{file.Length}");
            return string.Join('\n', files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>meta.json and Penumbra's other root .json files, backups and half-written files: not the mod's payload.</summary>
    private static bool IsMetadata(string rel)
        => rel.EndsWith(".bak", StringComparison.Ordinal)
        || rel.EndsWith(".instant-edit-tmp", StringComparison.Ordinal)
        || rel.Contains(".modopt-", StringComparison.Ordinal)
        || (!rel.Contains('/') && rel.EndsWith(".json", StringComparison.Ordinal));

    private static void Canonicalize(JToken token)
    {
        switch (token)
        {
            case JObject obj:
                foreach (var property in obj.Properties().Where(p => VolatileKeys.Contains(p.Name)).ToArray())
                    property.Remove();
                var ordered = obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                obj.RemoveAll();
                foreach (var property in ordered)
                {
                    if (property.Name is "Files" or "FileSwaps" && property.Value is JObject mapping)
                    {
                        // Game paths and relative paths are compared without case or slash style, as Penumbra does.
                        // Keys that differ only in case (Penumbra uses one of them) are kept together, sorted.
                        var entries = mapping.Properties()
                            .Select(p => (Key: p.Name.ToLowerInvariant(),
                                Value: p.Value.Type == JTokenType.String ? p.Value.Value<string>()!.Replace('\\', '/').ToLowerInvariant() : p.Value.ToString(Formatting.None)))
                            .GroupBy(e => e.Key, StringComparer.Ordinal)
                            .OrderBy(g => g.Key, StringComparer.Ordinal)
                            .Select(g => g.Count() == 1
                                ? new JProperty(g.Key, g.First().Value)
                                : new JProperty(g.Key, new JArray(g.Select(e => e.Value).Order(StringComparer.Ordinal))));
                        obj.Add(new JProperty(property.Name, new JObject(entries)));
                        continue;
                    }
                    Canonicalize(property.Value);
                    obj.Add(property);
                }
                break;
            case JArray array:
                foreach (var child in array)
                    Canonicalize(child);
                break;
        }
    }
}
