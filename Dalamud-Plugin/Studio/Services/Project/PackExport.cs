using System.IO.Compression;
using InstantEdit.Studio.Services.CleanUp;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// A mod's folder as a package to share: a .pmp, which is the folder zipped with meta.json at its root. Half-written
/// files, Instant Edit's backup of meta.json and .bak files stay out, unless the mod uses them.
/// </summary>
internal static class PackExport
{
    public const string Extension = ".pmp";

    /// <summary>The mod's own files, relative to its folder; <paramref name="backups"/>: its .bak files too.</summary>
    public static List<string> Files(string modFolder, bool backups)
    {
        // A .tmp or .bak file meta.json points at is one of the mod's own files, not a leftover.
        var used = PendingCleanup.ReferencedBy(modFolder, known: true) ?? [];
        return Directory.EnumerateFiles(modFolder, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(modFolder, file))
            .Where(rel => !Has(rel, PenumbraModMeta.TempSuffix) && !Has(rel, PenumbraModMeta.BackupSuffix)
                && (!Has(rel, ".tmp") && (backups || !Has(rel, ".bak")) || used.Contains(rel.Replace('\\', '/'))))
            .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool Has(string path, string suffix) => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The file name a package of a mod named <paramref name="modName"/> starts with, without its extension.</summary>
    public static string FileName(string modName, string folderName)
    {
        var bad = Path.GetInvalidFileNameChars();
        var name = new string(modName.Select(c => Array.IndexOf(bad, c) >= 0 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return name.Length > 0 ? name : folderName;
    }

    /// <summary>Why a package of the mod in <paramref name="modFolder"/> can't be written to <paramref name="path"/>, or null when it can.</summary>
    public static string? Problem(string modFolder, string path)
    {
        if (!File.Exists(Path.Combine(modFolder, PenumbraModMeta.FileName)))
            return "That folder has no meta.json.";
        if (!Path.IsPathFullyQualified(path) || Directory.Exists(path))
            return "That is not a file path.";
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) ? "Save it outside the mod's own folder." : null;
    }

    /// <summary>
    /// Writes the mod in <paramref name="modFolder"/> to <paramref name="path"/>, over a file that is there (the save dialog asked).
    /// It is written beside it first, so a package that fails or is cancelled leaves the earlier one as it was.
    /// </summary>
    public static (int Files, long Bytes) Write(string modFolder, string path, CancellationToken token = default)
    {
        if (Problem(modFolder, path) is { } problem)
            throw new InvalidOperationException(problem);
        var files = Files(modFolder, backups: false);
        var temp = $"{path}.{Guid.NewGuid():N}{PenumbraModMeta.TempSuffix}";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(Path.Combine(modFolder, file), file.Replace('\\', '/'), CompressionLevel.Optimal);
                }
            token.ThrowIfCancellationRequested();
            var bytes = new FileInfo(temp).Length;
            File.Move(temp, path, overwrite: true);
            return (files.Count, bytes);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* left beside it; the real error is the one to show */ }
            throw;
        }
    }
}
