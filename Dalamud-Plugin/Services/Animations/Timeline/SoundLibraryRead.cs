using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>Why a library's sound file can't be changed in the Sound library window: none, mapped in options, or shared with other paths.</summary>
internal enum SoundLibraryBlock { None, InOptions, Shared }

/// <summary>
/// One sound file of a library: the game path it is listed by, the file meta.json maps it to (as meta.json writes it) and where that is
/// on disk, the file's hash when it was read, why it can't be changed, if it can't, and how many paths map that file (listed or not).
/// </summary>
internal sealed record SoundLibraryFile(string GamePath, string RelativePath, string FullPath, string Hash, SoundLibraryBlock Block, int Users = 1);

/// <summary>A library's sound files as read, sorted by game path; <paramref name="Problem"/> says why none could be read.</summary>
internal sealed record SoundLibraryContents(string ModDirectory, string Name, string Root, ImmutableArray<SoundLibraryFile> Files, string? Problem);

/// <summary>Reads a sound library mod's sound files for the Sound library window. Dalamud-free.</summary>
internal static class SoundLibraryRead
{
    /// <summary>
    /// Every .scd game path the library at <paramref name="root"/> maps to a file on disk, with that file's hash. A path mapped anywhere
    /// but the default files is <see cref="SoundLibraryBlock.InOptions"/>; one whose file another path maps too (listed or not) is
    /// <see cref="SoundLibraryBlock.Shared"/>. Reads files: off the framework thread.
    /// </summary>
    public static SoundLibraryContents Read(string modDirectory, string name, string root)
    {
        SoundLibraryContents Refused(string problem) => new(modDirectory, name, root, [], problem);
        if (!Directory.Exists(root))
            return Refused($"{name} isn't installed.");
        JsonObject meta;
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
                meta = ModMetadata.LoadV4ModMetadata(root);
        }
        catch (InvalidDataException)
        {
            return Refused($"Open {name} in Penumbra once to update it.");
        }

        var listed = TimelineCatalogBuilder.ModFiles(root);
        // Each listed path's mappings in every container, and the paths each file is mapped by, listed or not.
        var mappings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var users = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, relative) in ModMetadata.MappedFilesWhere(root, _ => true))
        {
            var key = Key(gamePath);
            if (listed.ContainsKey(gamePath))
            {
                if (!mappings.TryGetValue(key, out var files))
                    mappings[key] = files = [];
                files.Add(relative);
            }
            if (!users.TryGetValue(relative, out var paths))
                users[relative] = paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            paths.Add(key);
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var result = ImmutableArray.CreateBuilder<SoundLibraryFile>();
        foreach (var gamePath in listed.Keys.Where(path => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
        {
            var key = Key(gamePath);
            var own = ModMetadata.DefaultFileMapping(meta, gamePath);
            var mapped = mappings.GetValueOrDefault(key) ?? [];
            var count = mapped.Count > 0 && users.TryGetValue(mapped[0], out var paths) ? paths.Count : 1;
            var block = own is null || mapped.Count != 1 ? SoundLibraryBlock.InOptions
                : count > 1 ? SoundLibraryBlock.Shared
                : SoundLibraryBlock.None;
            var relative = own ?? Path.GetRelativePath(full, listed[gamePath]);
            var path = Path.GetFullPath(Path.Combine(full, relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            if (!PathRules.IsPathWithin(path, full) || !File.Exists(path))
                continue;
            result.Add(new SoundLibraryFile(gamePath, relative, path, AnimationPap.Hash(File.ReadAllBytes(path)), block, count));
        }
        return new SoundLibraryContents(modDirectory, name, root, result.ToImmutable(), null);
    }

    /// <summary>A game path as meta.json's lookups compare it, for a dictionary that ignores case.</summary>
    private static string Key(string gamePath) => gamePath.Replace('\\', '/');
}
