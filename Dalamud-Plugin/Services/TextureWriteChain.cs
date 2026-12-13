using InstantEdit.Services.History;

namespace InstantEdit.Services;

/// <summary>
/// Reads the save history for chains of Instant Edit's own writes to one mod file, so a texture session can take the file
/// on disk as its last save when only the plugin's own features (compression, fixes, undos; not refits or face asymmetry) rewrote it. Dalamud-free.
/// </summary>
internal static class TextureWriteChain
{
    /// <summary>
    /// Whether the history's <paramref name="path"/> is the session's file: the same full path when the entry knows Penumbra's
    /// mod folder, or the same mod and path inside it.
    /// </summary>
    public static bool IsFile(HistoryFile path, string file, string modDirectory, string relativePath)
    {
        if (path.ModRoot.Length > 0 && file.Length > 0)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(path.FullPath), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
        }
        return path.ModDirectory.Length > 0 && relativePath.Length > 0 &&
               string.Equals(path.ModDirectory, modDirectory, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Relative(path.RelativePath), Relative(relativePath), StringComparison.OrdinalIgnoreCase);
    }

    private static string Relative(string path)
    {
        path = path.Replace('\\', '/');
        while (true)
        {
            var trimmed = path.TrimStart('/');
            if (trimmed.StartsWith("./", StringComparison.Ordinal)) trimmed = trimmed[2..];
            if (trimmed == path) return path;
            path = trimmed;
        }
    }

    /// <summary>
    /// The writes the history records at the file, each as the hash it found and the hash it left. An undone entry also wrote its
    /// before-state back, and so can Optimize textures' Restore originals, which leaves the entry as it is. A refit or a face asymmetry
    /// write is never one: a refit moves the UV layout with the model and face asymmetry splits or mirrors the face texture, so a
    /// working image from before either would land wrong.
    /// </summary>
    private static List<(string From, string To)> Edges(IEnumerable<HistoryEntry> entries, string file, string modDirectory, string relativePath)
    {
        var edges = new List<(string, string)>();
        void Add(string before, string after, bool back)
        {
            if (before.Length == 0 || after.Length == 0) return;
            edges.Add((before, after));
            if (back) edges.Add((after, before));
        }
        foreach (var entry in entries)
        {
            if (entry.Source is HistorySource.Refit or HistorySource.FaceAsymmetry) continue;
            var back = entry.State == HistoryState.Undone || entry.Source == HistorySource.Compression;
            foreach (var path in entry.Files)
                if (IsFile(path, file, modDirectory, relativePath))
                    Add(path.BeforeHash, path.AfterHash, back);
            if (entry.Saves.Count > 0 && entry.Files.Count > 0 && IsFile(entry.Files[0], file, modDirectory, relativePath))
                foreach (var save in entry.Saves)
                    Add(save.BeforeHash, save.AfterHash, back);
        }
        return edges;
    }

    /// <summary>Whether some write the history records at the file found it holding <paramref name="from"/>; a cheap check before the file is read.</summary>
    public static bool StartsFrom(IEnumerable<HistoryEntry> entries, string file, string modDirectory, string relativePath, string from)
        => from.Length > 0 && Edges(entries, file, modDirectory, relativePath).Any(edge => string.Equals(edge.From, from, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the history's writes at the file lead from <paramref name="from"/> to <paramref name="to"/>, one after another
    /// (true for equal hashes). False when either is empty.
    /// </summary>
    public static bool Reaches(IEnumerable<HistoryEntry> entries, string file, string modDirectory, string relativePath, string from, string to)
    {
        if (from.Length == 0 || to.Length == 0) return false;
        var edges = Edges(entries, file, modDirectory, relativePath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { from };
        var queue = new Queue<string>([from]);
        while (queue.TryDequeue(out var hash))
        {
            if (string.Equals(hash, to, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var (edgeFrom, edgeTo) in edges)
                if (string.Equals(edgeFrom, hash, StringComparison.OrdinalIgnoreCase) && seen.Add(edgeTo))
                    queue.Enqueue(edgeTo);
        }
        return false;
    }
}
