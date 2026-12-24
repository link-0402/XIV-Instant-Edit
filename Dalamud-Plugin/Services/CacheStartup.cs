namespace InstantEdit.Services;

/// <summary>
/// What plugin start-up does with the cache folder before any backup store opens: the move into a newly chosen
/// folder, the sweep of the config folder's backups (and what an earlier move left in the old cache) into a
/// confirmed one, and which folder the stores open in. Dalamud-free.
/// </summary>
internal static class CacheStartup
{
    /// <summary>Where the backup stores, edit records and backup lists open.</summary>
    internal enum Roots
    {
        /// <summary>No folder confirmed yet: where they always were (backups in the cache, records and lists in the config folder).</summary>
        Today,
        /// <summary>All in the confirmed cache folder.</summary>
        Cache,
        /// <summary>The confirmed cache folder didn't open: backups and undos are refused.</summary>
        Unavailable,
    }

    /// <summary>
    /// The outcome of a waiting move: the settings to keep (<paramref name="Previous"/>: the old caches' base folders while
    /// files they kept may still wait there), and what to tell the user (empty when nothing).
    /// </summary>
    internal sealed record PendingOutcome(string CacheDirectory, string Pending, bool Confirmed, IReadOnlyList<string> Previous, string Report);

    /// <summary>The outcome of a sweep: the settings to keep, and what to tell the user (empty when nothing).</summary>
    internal sealed record SweepOutcome(bool Confirmed, IReadOnlyList<string> Previous, string Report);

    public static Roots Choose(bool confirmed, string? cacheRoot)
        => !confirmed ? Roots.Today : cacheRoot is null ? Roots.Unavailable : Roots.Cache;

    /// <summary>The main model backup store's folder; null for a store that refuses backups.</summary>
    public static string? BackupRoot(Roots roots, string? cacheRoot, string configDirectory)
        => roots == Roots.Unavailable ? null : cacheRoot ?? configDirectory;

    /// <summary>
    /// The folder of the animation records and backups and of the compression and mod backup lists; null while the
    /// confirmed cache is unavailable (saves and undos refused, the lists read-only in the config folder).
    /// </summary>
    public static string? RecoveryRoot(Roots roots, string? cacheRoot, string configDirectory) => roots switch
    {
        Roots.Cache => cacheRoot,
        Roots.Unavailable => null,
        _ => configDirectory,
    };

    /// <summary>Whether records an older version kept in the cache move to the config folder: only while that is where they live.</summary>
    public static bool ImportsLegacy(bool confirmed) => !confirmed;

    /// <summary>Refuses a save or undo while the folder that keeps its backups is unavailable.</summary>
    public static void RequireRecovery(bool unavailable)
    {
        if (unavailable)
            throw new IOException(CacheFolderRules.UnavailableMessage);
    }

    /// <summary>Why this start doesn't sweep into the cache: it is inside Penumbra's mod folder.</summary>
    public const string InsidePenumbraMessage = "The cache folder is inside Penumbra's mod folder. Choose another one.";

    /// <summary>
    /// What to tell the user when the cache is inside Penumbra's mod folder (read at start), or null: also when that folder
    /// couldn't be read, so start-up goes on as before.
    /// </summary>
    public static string? SweepBlock(string? cacheRoot, string? penumbraModDirectory)
        => cacheRoot is not null && CacheFolderRules.InsidePenumbra(cacheRoot, penumbraModDirectory) ? InsidePenumbraMessage : null;

    /// <summary>
    /// Whether this start sweeps backups into the cache: not after a move this start, only into a cache that opened outside
    /// temp and outside Penumbra's mod folder (when that is known), and once the folder is confirmed or first-time setup is done.
    /// </summary>
    public static bool ShouldSweep(bool movedThisStart, bool confirmed, bool firstTimeSetupCompleted, string cacheDirectory, string? cacheRoot,
        IReadOnlyList<string> tempRoots, string? penumbraModDirectory)
        => !movedThisStart && cacheRoot is not null && (confirmed || firstTimeSetupCompleted) && !CacheFolderRules.IsTemporary(cacheDirectory, tempRoots)
           && SweepBlock(cacheRoot, penumbraModDirectory) is null;

    /// <summary>The saved files whose absolute cache paths a move rewrites, where they sit after it.</summary>
    public static IReadOnlyList<string> PathFiles(string configDirectory, string toRoot) =>
    [
        Path.Combine(configDirectory, "TextureSessions.json"),
        Path.Combine(toRoot, "TextureSessions.json"),
        Path.Combine(configDirectory, "PainterJobs.json"),
        Path.Combine(toRoot, "CompressedTextures.json"),
        Path.Combine(configDirectory, "CompressedTextures.json"),
        Path.Combine(toRoot, "History.json"),
        Path.Combine(configDirectory, "History.json"),
    ];

    /// <summary>
    /// Moves the cache into <paramref name="pending"/>, and with it what earlier moves left in the old caches still
    /// remembered (<paramref name="previous"/>). A target that is refused (a temp folder, an invalid path, one inside
    /// the current cache's own folders, a folder another program uses) clears the waiting move and changes nothing else; a move that fails after that keeps it, so the next
    /// start runs it again (a move can run twice). A finished move remembers the folder it moved from, and keeps the old
    /// folders that still hold a file a later run may move, or whose own run failed (that doesn't fail the move). A current
    /// folder that can't be named is left as it is, said so, and not remembered.
    /// </summary>
    /// <param name="ensureCacheRoot">Opens a base folder's cache root (<see cref="TextureFiles.EnsureCacheRoot"/>).</param>
    /// <param name="exists">Whether a cache root folder exists.</param>
    /// <param name="run">The move (<see cref="CacheMove.Run(string, string, string, IReadOnlyList{string})"/>): from, to, path files.</param>
    public static PendingOutcome MovePending(string current, string pending, bool confirmed, IReadOnlyList<string> previous, string configDirectory,
        IReadOnlyList<string> tempRoots, Func<string, string> ensureCacheRoot, Func<string, bool> exists,
        Func<string, string, IReadOnlyList<string>, CacheMoveResult> run)
    {
        if (CacheFolderRules.Problem(pending, tempRoots, null, current) is { } problem)
            return new PendingOutcome(current, "", confirmed, previous, $"Couldn't move the cache: {problem}");
        string to;
        try { to = ensureCacheRoot(pending); }
        catch (Exception e) { return new PendingOutcome(current, "", confirmed, previous, $"Couldn't move the cache: {e.Message}"); }
        // A current folder that can't be named (reached through a link, an invalid older setting) is left where it is:
        // only the config folder's backups move, so the cache can still be moved away from it.
        string? from = null, unnamed = null;
        try { from = TextureFiles.CacheRootFor(current); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { unnamed = e.Message; }
        Run main;
        try
        {
            main = from is not null
                ? new Run(current, from, run(from, to, PathFiles(configDirectory, to)), null)
                : new Run(current, to, run(to, to, PathFiles(configDirectory, to)), $"Left the old cache at {current}: {unnamed}");
        }
        catch (Exception e) { return new PendingOutcome(current, pending, confirmed, previous, $"Couldn't finish moving the cache: {e.Message}"); }
        // Once the main move is done, an old cache that fails stays remembered for the next start; it doesn't undo the move.
        var runs = new List<Run> { main };
        runs.AddRange(RunOld(previous, to, configDirectory, exists, run));
        // The folder moved from is remembered even when it kept nothing: the next sweep finds that and forgets it. One that
        // can't be named is not: no later run could name it either.
        var remembered = from is null ? new List<string>() : new List<string> { current };
        remembered.AddRange(runs.Skip(1).Where(Remembered).Select(old => old.Base));
        return new PendingOutcome(pending, "", true, Distinct(remembered), Report(runs, configDirectory));
    }

    /// <summary>
    /// Sweeps into <paramref name="cacheRoot"/> the config folder's backups and records, and what earlier moves left in each
    /// old cache still remembered (<paramref name="previous"/>) whose folder is still there. An old folder is forgotten once a
    /// sweep finds nothing left in it that a later run may move (a different file at the target or a link is reported once,
    /// then left), or once it is gone from a drive that is there; one on a drive that isn't there waits for it. An old folder
    /// whose run fails stays remembered and doesn't stop the others; when no
    /// run got through, the config folder is swept on its own. Confirmed once a run got through.
    /// </summary>
    /// <param name="exists">Whether a cache root folder exists.</param>
    public static SweepOutcome Sweep(string cacheRoot, bool confirmed, IReadOnlyList<string> previous, string configDirectory, Func<string, bool> exists,
        Func<string, string, IReadOnlyList<string>, CacheMoveResult> run)
    {
        var runs = RunOld(previous, cacheRoot, configDirectory, exists, run);
        // Without an old cache that got through, the config folder alone.
        if (!runs.Any(old => old.Result is not null))
        {
            try { runs.Add(new Run("", cacheRoot, run(cacheRoot, cacheRoot, PathFiles(configDirectory, cacheRoot)), null)); }
            catch (Exception e) { runs.Add(new Run("", cacheRoot, null, $"Couldn't move the backups into the cache: {e.Message}")); }
        }
        var remembered = runs.Where(old => old.Base.Length > 0 && Remembered(old)).Select(old => old.Base).ToList();
        return new SweepOutcome(confirmed || runs.Any(old => old.Result is not null), Distinct(remembered), Report(runs, configDirectory));
    }

    /// <summary> One run: the old cache's base folder ("" for the config folder alone), its root, and what it did or why it failed. </summary>
    private sealed record Run(string Base, string Root, CacheMoveResult? Result, string? Failure);

    /// <summary> An old cache stays remembered while it keeps a file a later run may move, or while its run failed. </summary>
    private static bool Remembered(Run old) => old.Result is null || old.Result.KeptFromOldCache > 0;

    /// <summary>
    /// Each remembered old cache whose folder is still there, moved into <paramref name="to"/>, each on its own; an invalid one,
    /// or one gone from a drive that is there, is skipped. One on a drive that isn't there (unplugged) is kept for a later start.
    /// </summary>
    private static List<Run> RunOld(IReadOnlyList<string> previous, string to, string configDirectory,
        Func<string, bool> exists, Func<string, string, IReadOnlyList<string>, CacheMoveResult> run)
    {
        var runs = new List<Run>();
        foreach (var old in Distinct(previous))
        {
            string root;
            try { root = TextureFiles.CacheRootFor(old); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { continue; }
            if (!exists(root))
            {
                // No result and no failure: remembered, and nothing to report.
                if (Path.GetPathRoot(root) is { Length: > 0 } volume && !exists(volume))
                    runs.Add(new Run(old, root, null, null));
                continue;
            }
            // A second list the old cache keeps names its backups where they now sit.
            IReadOnlyList<string> pathFiles =
                [.. PathFiles(configDirectory, to), Path.Combine(root, "CompressedTextures.json"), Path.Combine(root, "TextureSessions.json"),
                    Path.Combine(root, "History.json")];
            try { runs.Add(new Run(old, root, run(root, to, pathFiles), null)); }
            catch (Exception e) { runs.Add(new Run(old, root, null, $"Couldn't move {root} into the cache: {e.Message}")); }
        }
        return runs;
    }

    private static List<string> Distinct(IEnumerable<string> folders)
        => folders.Where(folder => !string.IsNullOrWhiteSpace(folder)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// What the runs left, each folder named once: the config folder's files (the same for every run, so listed once), each
    /// old cache's, the saved files whose paths weren't rewritten, and the runs that failed.
    /// </summary>
    private static string Report(IReadOnlyList<Run> runs, string configDirectory)
    {
        var parts = new List<string>();
        var done = runs.Where(old => old.Result is not null).Select(old => old.Result!).ToList();
        var config = done.SelectMany(result => result.FromConfig).Distinct(StringComparer.Ordinal).ToList();
        if (config.Count > 0)
            parts.Add($"Left in {configDirectory}:\n" + string.Join("\n", config));
        foreach (var old in runs)
            if (old.Result?.FromOldCache.Any() == true)
                parts.Add($"Left in {old.Root}:\n" + string.Join("\n", old.Result.FromOldCache));
        var paths = done.SelectMany(result => result.FromPathFiles).Distinct(StringComparer.Ordinal).ToList();
        if (paths.Count > 0)
            parts.Add("Paths not updated in:\n" + string.Join("\n", paths));
        parts.AddRange(runs.Select(old => old.Failure).OfType<string>());
        return string.Join("\n", parts);
    }
}
