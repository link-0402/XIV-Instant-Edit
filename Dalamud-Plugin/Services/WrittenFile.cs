namespace InstantEdit.Services;

/// <summary>Whether a mod file a save wrote is there: a file that can't be looked at (a missing drive, one another program holds) isn't gone.</summary>
internal static class WrittenFile
{
    public enum Presence { There, Gone, Unknown }

    /// <summary>Reads <paramref name="target"/>, a file of the mod at <paramref name="modRoot"/>, through <paramref name="read"/> when it is there.</summary>
    public static Presence Read(string target, string modRoot, Action<FileStream> read)
    {
        try
        {
            using var stream = Open(target);
            read(stream);
            return Presence.There;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ModsReachable(modRoot) ? Presence.Gone : Presence.Unknown; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Presence.Unknown; }
    }

    // The game or a mod manager may have the file open, or replace it, meanwhile.
    public static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Whether the folder the mod at <paramref name="modRoot"/> is in can be listed, and the mod's own when it is there: a missing drive, or a link to
    /// one, says nothing about the mod's files. Nor does a mods folder with nothing in it, as an empty mount point or a library that moved leaves.
    /// </summary>
    private static bool ModsReachable(string modRoot)
    {
        try
        {
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(modRoot)) is not { Length: > 0 } mods || !Directory.EnumerateFileSystemEntries(mods).Any())
                return false;
            if (Directory.Exists(modRoot))
                _ = Directory.EnumerateFileSystemEntries(modRoot).Any();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
