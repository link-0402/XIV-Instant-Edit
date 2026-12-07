using System;
using System.Collections.Generic;
using System.IO;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// Where the package importer extracts to: a folder of the Instant Edit cache, so extractions sit
/// with the plugin's other working files and follow the cache location set in Settings.
/// </summary>
internal static class PackageImportPaths
{
    /// <summary>The cache's folder for extractions; one of the cache's owned root folders.</summary>
    public const string FolderName = "package-imports";

    public static string DefaultOutput(string cacheRoot) => Path.Combine(cacheRoot, FolderName);

    /// <summary>
    /// The folder to extract into: <paramref name="saved"/> when the user picked one, else the cache
    /// default. The old default under %TEMP% (InstantEdit\sims-import) counts as never picked.
    /// </summary>
    public static string ChooseOutput(string saved, string cacheRoot, string tempPath)
    {
        if (string.IsNullOrWhiteSpace(saved))
            return DefaultOutput(cacheRoot);
        var oldDefault = Path.Combine(tempPath, "InstantEdit", "sims-import");
        return string.Equals(Normal(saved), Normal(oldDefault), StringComparison.OrdinalIgnoreCase)
            ? DefaultOutput(cacheRoot)
            : saved;
    }

    /// <summary>
    /// What to save for the output folder: nothing while it is the cache default, so it follows the cache
    /// when that moves (see <see cref="ChooseOutput"/>).
    /// </summary>
    public static string SavedOutput(string output, string cacheRoot)
        => string.Equals(Normal(output), Normal(DefaultOutput(cacheRoot)), StringComparison.OrdinalIgnoreCase) ? string.Empty : output;

    /// <summary>
    /// The folders the stash lists extractions from: the output folder (see <see cref="ChooseOutput"/>) and the
    /// cache's package-imports, where Blender saves whatever output folder is picked. Without a cache (one that
    /// can't be set up), the output folder falls back as in the import window.
    /// </summary>
    public static IReadOnlyList<string> StashRoots(string saved, string? cacheRoot, string tempPath)
    {
        var roots = new List<string> { ChooseOutput(saved, cacheRoot ?? Path.Combine(tempPath, "InstantEdit"), tempPath) };
        if (cacheRoot != null && !string.Equals(Normal(roots[0]), Normal(DefaultOutput(cacheRoot)), StringComparison.OrdinalIgnoreCase))
            roots.Add(DefaultOutput(cacheRoot));
        return roots;
    }

    private static string Normal(string path)
    {
        try { return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }
}
