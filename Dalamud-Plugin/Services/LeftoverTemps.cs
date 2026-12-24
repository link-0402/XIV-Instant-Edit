using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace InstantEdit.Services;

/// <summary>
/// Deletes what a crash left of our own writes: the temporary files beside a mod's files, and the staging folders of new mods in
/// Penumbra's mod folder. Only names we make (".instant-edit-", an optional word and a 32-digit id, ".tmp") and only a day old, so
/// never those of a write in progress. Dalamud-free; never throws.
/// </summary>
internal static partial class LeftoverTemps
{
    private static readonly TimeSpan Age = TimeSpan.FromDays(1);
    private static readonly ConcurrentDictionary<string, bool> Swept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A file's temporary name, alone or after the name of the file it was for.</summary>
    [GeneratedRegex(@"\.instant-edit-(?:(?<word>[a-z]+(?:-[a-z]+)*)-)?[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant)]
    private static partial Regex TempName();

    /// <summary>Sweeps <paramref name="folder"/> the first time it is asked for since the plugin started.</summary>
    public static void SweepOnce(string? folder)
    {
        if (!string.IsNullOrEmpty(folder) && Swept.TryAdd(folder, true))
            Sweep(folder, DateTime.UtcNow);
    }

    /// <summary>Deletes the leftovers directly in <paramref name="folder"/>. The caller holds the gate its writes hold.</summary>
    public static void Sweep(string folder, DateTime nowUtc)
    {
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*.instant-edit-*.tmp", options))
                if (IsLeftover(entry, nowUtc))
                    Delete(entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static bool IsLeftover(FileSystemInfo entry, DateTime nowUtc)
    {
        var match = TempName().Match(entry.Name);
        // A cleanup snapshot can be the only intact copy of a mod whose restore failed: it stays for the user.
        if (!match.Success || match.Groups["word"].Value == "cleanup")
            return false;
        // A folder named after a mod is a texture mod's staging, which that session cleans up itself.
        if (entry is DirectoryInfo && match.Index != 0)
            return false;
        // Both times: a copied file keeps its source's write time.
        return nowUtc - entry.CreationTimeUtc > Age && nowUtc - entry.LastWriteTimeUtc > Age;
    }

    private static void Delete(FileSystemInfo entry)
    {
        try
        {
            if (entry is DirectoryInfo directory)
                directory.Delete(recursive: true);
            else
                entry.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
