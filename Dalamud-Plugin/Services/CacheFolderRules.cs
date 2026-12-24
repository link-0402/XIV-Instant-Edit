using System.Runtime.InteropServices;
using System.Text;
using InstantEdit.Ui;

namespace InstantEdit.Services;

/// <summary>Which folders the cache may live in: never a temp folder, never inside Penumbra's mod folder.</summary>
internal static class CacheFolderRules
{
    /// <summary>Why a backup or undo is refused while the confirmed cache folder doesn't open.</summary>
    public const string UnavailableMessage = "The cache folder can't be opened. Choose another one in Settings.";

    /// <summary>Windows' temp folders, which cleanup tools empty.</summary>
    public static IReadOnlyList<string> TempRoots()
    {
        var windows = Environment.GetEnvironmentVariable("WINDIR");
        var candidates = new[]
        {
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable("TEMP"),
            Environment.GetEnvironmentVariable("TMP"),
            string.IsNullOrWhiteSpace(windows) ? null : Path.Combine(windows, "Temp"),
            // Where TEMP points by default, even when this process was given another TEMP.
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"),
        };
        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
                continue;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                    roots.Add(full);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return roots;
    }

    /// <summary>Whether the cache for this base folder lands in a temp folder. A blank base means %TEMP%.</summary>
    public static bool IsTemporary(string baseDirectory, IReadOnlyList<string> tempRoots)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return true;
        string root;
        try { root = TextureFiles.CacheRootFor(baseDirectory); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return false; }
        // A short (8.3) form on one side and the long form on the other name the same folder.
        var longRoot = LongPath(root);
        return tempRoots.Any(temp => TextureCompressionViews.InTempFolder(longRoot, LongPath(temp)));
    }

    /// <summary>
    /// The path with every short (8.3) name of its existing part spelled out; the part that doesn't exist yet is kept as it is.
    /// The input when the path can't be read.
    /// </summary>
    internal static string LongPath(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        var existing = Path.TrimEndingDirectorySeparator(full);
        var rest = "";
        while (!Directory.Exists(existing) && !File.Exists(existing))
        {
            var parent = Path.GetDirectoryName(existing);
            if (string.IsNullOrEmpty(parent))
                return full;
            rest = rest.Length == 0 ? Path.GetFileName(existing) : Path.Combine(Path.GetFileName(existing), rest);
            existing = parent;
        }
        var buffer = new StringBuilder(1024);
        var length = GetLongPathName(existing, buffer, (uint)buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity)
            return full;
        var expanded = buffer.ToString();
        return rest.Length == 0 ? expanded : Path.Combine(expanded, rest);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);

    /// <summary>Why this base folder can't hold the cache, or null when it can.</summary>
    /// <param name="currentCacheDirectory">The base folder of the cache a move would leave, when there is one to check against.</param>
    public static string? Problem(string baseDirectory, IReadOnlyList<string> tempRoots, string? penumbraModDirectory, string? currentCacheDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return "Choose a folder.";
        string root;
        try
        {
            Path.GetFullPath(baseDirectory);
            root = TextureFiles.CacheRootFor(baseDirectory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return "This folder path isn't valid.";
        }
        if (IsTemporary(baseDirectory, tempRoots))
            return "Temp folders get emptied. Choose another folder.";
        if (InsidePenumbra(root, penumbraModDirectory))
            return "Choose a folder outside Penumbra's mod folder.";
        if (InsideCacheFolder(root, currentCacheDirectory))
            return "Choose a folder outside the current cache's own folders.";
        return null;
    }

    /// <summary>
    /// Whether this cache root lies inside one of the folders the current cache keeps its files in (backups and so on). A move never
    /// merges a folder into itself, so that folder's files would stay behind.
    /// </summary>
    private static bool InsideCacheFolder(string cacheRoot, string? currentCacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(currentCacheDirectory))
            return false;
        string current;
        try { current = LongPath(TextureFiles.CacheRootFor(currentCacheDirectory)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return false; }
        var chosen = LongPath(cacheRoot);
        return PathRules.IsPathWithin(chosen, current)
               && TextureFiles.IsOwnedRootDirectory(Path.GetRelativePath(current, chosen).Split(Path.DirectorySeparatorChar)[0]);
    }

    /// <summary>Whether this cache root lies inside Penumbra's mod folder; false while that folder isn't known.</summary>
    public static bool InsidePenumbra(string cacheRoot, string? penumbraModDirectory)
        => !string.IsNullOrWhiteSpace(penumbraModDirectory) && TextureCompressionViews.InTempFolder(LongPath(cacheRoot), LongPath(penumbraModDirectory));

    /// <summary>The parent of Penumbra's mod folder, or local app data when that has no parent or is refused.</summary>
    public static string SuggestedBase(string? penumbraModDirectory, string localAppData, IReadOnlyList<string> tempRoots)
    {
        if (string.IsNullOrWhiteSpace(penumbraModDirectory))
            return localAppData;
        string? parent;
        try { parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(penumbraModDirectory))); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return localAppData; }
        return string.IsNullOrEmpty(parent) || Problem(parent, tempRoots, penumbraModDirectory) is not null ? localAppData : parent;
    }

    /// <summary>The folder a cache folder picker starts with: the suggestion, or empty when even that is refused.</summary>
    public static string Prefill(string? penumbraModDirectory, string localAppData, IReadOnlyList<string> tempRoots)
    {
        var suggested = SuggestedBase(penumbraModDirectory, localAppData, tempRoots);
        return Problem(suggested, tempRoots, penumbraModDirectory) is null ? suggested : "";
    }

    /// <summary>
    /// What first-time setup starts with: a waiting move's folder, so running setup again keeps it; else the cache folder when it
    /// is set and outside temp; else <see cref="Prefill"/>.
    /// </summary>
    public static string SetupPrefill(string current, string pending, string? penumbraModDirectory, string localAppData, IReadOnlyList<string> tempRoots)
        => !string.IsNullOrWhiteSpace(pending) ? pending
            : !string.IsNullOrWhiteSpace(current) && !IsTemporary(current, tempRoots) ? current
            : Prefill(penumbraModDirectory, localAppData, tempRoots);

    /// <summary>
    /// What the cache folder window starts with: a waiting move's folder; else, when first-time setup changed the folder this
    /// session, that folder, so confirming moves nothing; else <see cref="Prefill"/>.
    /// </summary>
    public static string WindowPrefill(string current, string pending, bool changedSinceStart, string? penumbraModDirectory, string localAppData,
        IReadOnlyList<string> tempRoots)
        => !string.IsNullOrWhiteSpace(pending) ? pending
            : changedSinceStart && !string.IsNullOrWhiteSpace(current) ? current
            : Prefill(penumbraModDirectory, localAppData, tempRoots);

    /// <summary>
    /// Whether this base folder's cache holds a file a move would carry: anything but the ownership marker, or a link.
    /// An invalid or missing folder holds nothing; one that can't be read counts as holding something.
    /// </summary>
    public static bool HoldsFiles(string baseDirectory)
    {
        string root;
        try { root = TextureFiles.CacheRootFor(baseDirectory); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return false; }
        try { return Directory.Exists(root) && Holds(root, top: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }

        static bool Holds(string folder, bool top)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (top && string.Equals(Path.GetFileName(entry), TextureFiles.CacheMarker, StringComparison.OrdinalIgnoreCase))
                        continue;
                    return true;
                }
                if (Holds(entry, top: false))
                    return true;
            }
            return false;
        }
    }

    /// <summary>The cache settings after a folder is chosen.</summary>
    internal sealed record Choice(string CacheDirectory, string Pending, bool Confirmed, IReadOnlyList<string> Previous);

    /// <summary>
    /// The cache settings after choosing <paramref name="chosen"/>. The current folder moves nothing and drops a waiting move.
    /// With <paramref name="useAtOnce"/> (first-time setup while the current cache holds no files) the folder is used at once and
    /// confirmed, and the current one is remembered, so the next start sweeps what this session's stores still write there.
    /// Otherwise the move waits for the next start.
    /// </summary>
    public static Choice Choose(string current, string chosen, bool confirmed, IReadOnlyList<string> previous, bool useAtOnce)
    {
        if (SameRoot(current, chosen))
            return new Choice(current, "", confirmed, previous);
        if (!useAtOnce)
            return new Choice(current, chosen, confirmed, previous);
        var old = string.IsNullOrWhiteSpace(current) ? Path.GetTempPath() : current;
        return new Choice(chosen, "", true, [.. previous.Append(old).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>Whether two base folders give the same cache root; false when either is invalid.</summary>
    public static bool SameRoot(string first, string second)
    {
        try
        {
            return string.Equals(LongPath(TextureFiles.CacheRootFor(first)), LongPath(TextureFiles.CacheRootFor(second)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return false; }
    }
}
