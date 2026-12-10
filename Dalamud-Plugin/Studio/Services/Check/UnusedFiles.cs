using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Check;

/// <summary>
/// The files in a mod's folder that no option uses. One rule for the check's "Unused file" findings
/// and for the whole-mod node view, so both always list the same files. Dalamud-free.
/// </summary>
internal static class UnusedFiles
{
    /// <summary>Files this plugin or Penumbra keep for themselves: temporary files and backups.</summary>
    public static bool IsHousekeeping(string relPath)
        => relPath.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
        || relPath.EndsWith(".instant-edit-tmp", StringComparison.OrdinalIgnoreCase)
        || relPath.EndsWith(PenumbraModMeta.BackupSuffix, StringComparison.OrdinalIgnoreCase)
        || relPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The files the sidecar's ledger keeps, as comparison keys: what this plugin wrote into the mod,
    /// and the file an entry goes back to once its replacement is removed.
    /// </summary>
    public static HashSet<string> LedgerKeys(IEnumerable<LedgerFile> files)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            keys.Add(PathNormalizer.RelKey(file.RelPath));
            if (!string.IsNullOrWhiteSpace(file.OriginalRelPath))
                keys.Add(PathNormalizer.RelKey(file.OriginalRelPath));
        }
        return keys;
    }

    /// <summary>
    /// Every file under <paramref name="folder"/> that no option uses, with forward slashes: not in
    /// <paramref name="referenced"/> (see <see cref="CheckModel.ReferencedFiles"/>), not one of Penumbra's
    /// own files at the top, not a backup or temporary file, not kept by the ledger, not Explorer's.
    /// Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the folder
    /// can't be listed; a file that goes away while it is looked at is left out.
    /// </summary>
    public static List<UnusedFile> Find(string folder, IReadOnlySet<string> referenced, IReadOnlySet<string> ledgerRelKeys, CancellationToken ct = default)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToArray();
        var unused = new List<UnusedFile>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relPath = Path.GetRelativePath(folder, file).Replace('\\', '/');
            var name = Path.GetFileName(relPath);
            if (referenced.Contains(relPath)
             || (!relPath.Contains('/') && Path.GetExtension(relPath).Equals(".json", StringComparison.OrdinalIgnoreCase))
             || IsHousekeeping(relPath)
             || ledgerRelKeys.Contains(PathNormalizer.RelKey(relPath))
             || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
             || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(file);
                unused.Add(new UnusedFile(relPath, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Gone or locked since the folder was listed.
            }
        }
        return unused;
    }
}
