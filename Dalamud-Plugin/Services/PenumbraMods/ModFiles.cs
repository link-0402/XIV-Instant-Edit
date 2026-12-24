using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> Writes files into a mod folder and removes staging folders, refusing paths that leave the folder. </summary>
internal static class ModFiles
{
    /// <summary> Writes a file into the mod. One that is there already is refused, unless <paramref name="overwrite"/> says nothing uses it. </summary>
    internal static void WriteBytesAtomic(string root, string relativePath, byte[] bytes, bool overwrite = false)
    {
        if (!IsSafeRelativeResourcePath(relativePath))
            throw new InvalidDataException("A generated mashup path is unsafe.");
        var target = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var parent = Path.GetDirectoryName(target) ?? throw new InvalidDataException("A mashup file path has no parent folder.");
        if (!IsPathWithin(target, root) || HasReparsePointInPath(root, parent) ||
            (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidDataException("A generated mashup destination is unsafe.");
        Directory.CreateDirectory(parent);
        ModFileWrite.Replace(target, bytes, overwrite);
    }

    /// <summary>
    /// Deletes a file a save created in the mod at <paramref name="root"/>, and the folders between it and the mod's folder
    /// that are empty then. The mod's folder itself stays.
    /// </summary>
    internal static void DeleteCreated(string root, string path)
    {
        try
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                ModFileWrite.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The game may still read it; nothing maps it, so it only takes space.
            return;
        }
        RemoveEmptyFolders(root, Path.GetDirectoryName(path));
    }

    /// <summary> Deletes <paramref name="folder"/> and then its parents, below <paramref name="root"/>, while they are empty and no links. </summary>
    internal static void RemoveEmptyFolders(string root, string? folder)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        try
        {
            for (var current = folder; current != null && IsPathWithin(current, root) &&
                 !string.Equals(Path.TrimEndingDirectorySeparator(current), root, StringComparison.OrdinalIgnoreCase);
                 current = Path.GetDirectoryName(current))
            {
                if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.EnumerateFileSystemEntries(current).Any())
                    break;
                Directory.Delete(current);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind holds nothing.
        }
    }

    internal static void TryDeleteMashupNamespace(string root, string folder)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(fullFolder) || !IsPathWithin(fullFolder, fullRoot) ||
                string.Equals(fullFolder, fullRoot, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(fullFolder) & FileAttributes.ReparsePoint) != 0)
                return;
            Directory.Delete(fullFolder, true);
        }
        catch
        {
            // Cleanup is best-effort; the error returned to Blender remains authoritative.
        }
    }
}
