using System.Globalization;

namespace InstantEdit.Services.History;

/// <summary>Takes back one source's writes. Both throw <see cref="IOException"/> or <see cref="InvalidOperationException"/> with a short reason to refuse.</summary>
internal interface IHistoryUndoer
{
    /// <summary>Whether <see cref="UndoAsync"/> would succeed; writes nothing.</summary>
    Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token);

    /// <summary>
    /// Puts the entry's files back; a texture row (<paramref name="save"/> not null) to before that save. What the restore warns about goes
    /// in <paramref name="warnings"/>, also when it then throws.
    /// </summary>
    Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null);
}

/// <summary>An undoer that keeps what one step of a run leaves for a later step of the same run: told when each run starts and ends.</summary>
internal interface IHistoryRunScope
{
    void RunStarts();

    void RunEnds();
}

/// <summary>How many of the plan's entries were undone (or trimmed back to a save), of how many, and why the run stopped (null when it didn't).</summary>
internal sealed record HistoryRunResult(int Undone, int Of, string? Stopped)
{
    /// <summary>What the undoers warned about, in the order they ran, also when the run stopped.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Runs an undo plan: checks every operation before anything is written, keeps a copy of each file changed outside, then undoes newest
/// first, one undoer per source, and marks each entry once its last operation is done. Never adds an entry. Dalamud-free.
/// </summary>
internal sealed class HistoryUndo
{
    private readonly HistoryLog _log;
    private readonly IReadOnlyDictionary<HistorySource, IHistoryUndoer> _undoers;
    private readonly Func<string, string> _hashOf;
    private readonly Func<HistoryEntry, HistoryFile, bool> _backupExists;
    private readonly Func<Guid, string?>? _modFolderOf;

    /// <summary>
    /// A <paramref name="hashOf"/> that throws reads as an absent file, a <paramref name="backupExists"/> that throws as no backup.
    /// <paramref name="modFolderOf"/> finds an installed mod's folder by its id (null when none or several have it), for a Mod Browser row whose
    /// folder Penumbra renamed; one that throws finds none.
    /// </summary>
    public HistoryUndo(HistoryLog log, IReadOnlyDictionary<HistorySource, IHistoryUndoer> undoers, Func<string, string> hashOf,
        Func<HistoryEntry, HistoryFile, bool> backupExists, Func<Guid, string?>? modFolderOf = null)
    {
        _log = log;
        _undoers = undoers;
        _modFolderOf = modFolderOf;
        _hashOf = path =>
        {
            try { return hashOf(path) ?? string.Empty; }
            catch (Exception) { return string.Empty; }
        };
        _backupExists = (entry, file) =>
        {
            try { return backupExists(entry, file); }
            catch (Exception) { return false; }
        };
    }

    /// <summary>The sources this runner has an undoer for.</summary>
    public IReadOnlyCollection<HistorySource> Sources => [.. _undoers.Keys];

    public HistoryPlan Plan(Guid id, int? save = null)
    {
        // Another game client may have saved over the files, or undone the entry.
        _log.Refresh();
        var entries = _log.Entries;
        return HistoryPlanner.Plan(Located(entries, id), id, save, _hashOf, _backupExists);
    }

    /// <summary>
    /// The Done entries of <paramref name="entries"/> (one snapshot of the log) whose undo needs a backup that is gone, as <see cref="Plan"/>
    /// would say Expired. Hashes no file and looks at each backup once.
    /// </summary>
    public IReadOnlySet<Guid> Expired(IReadOnlyList<HistoryEntry> entries)
    {
        var seen = new Dictionary<(Guid, HistoryFile), bool>();
        bool Exists(HistoryEntry entry, HistoryFile file)
        {
            if (!seen.TryGetValue((entry.Id, file), out var exists))
                seen[(entry.Id, file)] = exists = _backupExists(entry, file);
            return exists;
        }
        var expired = new HashSet<Guid>();
        foreach (var entry in entries)
            if (entry.State == HistoryState.Done && HistoryPlanner.Plan(entries, entry.Id, null, _ => string.Empty, Exists).Verdict == HistoryVerdict.Expired)
                expired.Add(entry.Id);
        return expired;
    }

    /// <summary>
    /// <paramref name="entries"/>, with the files of the Mod Browser rows of the asked row's mod where that mod is now, when the asked row's
    /// folder is gone (Penumbra renamed it): each such row whose folder is gone moves to the folder found by the mod's id. As they are otherwise.
    /// </summary>
    private IReadOnlyList<HistoryEntry> Located(IReadOnlyList<HistoryEntry> entries, Guid id)
    {
        if (_modFolderOf is null || entries.FirstOrDefault(entry => entry.Id == id) is not { Source: HistorySource.ModBrowser } asked ||
            ModOf(asked) is not { } mod || FolderExists(asked))
            return entries;
        string folder;
        try
        {
            if (_modFolderOf(mod) is not { Length: > 0 } found)
                return entries;
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(found));
        }
        catch (Exception) { return entries; }
        var root = Path.GetDirectoryName(folder) ?? string.Empty;
        var name = Path.GetFileName(folder);
        return [.. entries.Select(entry => entry.Source != HistorySource.ModBrowser || ModOf(entry) != mod || FolderExists(entry) ? entry : Moved(entry))];

        HistoryEntry Moved(HistoryEntry entry)
        {
            var copy = entry.Copy();
            copy.ModDirectory = name;
            copy.Files = [.. entry.Files.Select(file => file with { ModRoot = root, ModDirectory = name })];
            return copy;
        }
    }

    /// <summary>A Mod Browser row's mod id, recorded on each of its files; null without one.</summary>
    private static Guid? ModOf(HistoryEntry entry) => entry.Files.Count > 0 && entry.Files[0].ModStableId is { } mod && mod != Guid.Empty ? mod : null;

    private static bool FolderExists(HistoryEntry entry)
        => entry.Files.Count > 0 && Directory.Exists(Path.Combine(entry.Files[0].ModRoot, entry.Files[0].ModDirectory));

    /// <summary>The runs in progress, or -1 while a restore holds them off.</summary>
    private int _running;

    /// <summary>A run is in progress, from <see cref="RunAsync"/> being called until it returns, or a restore holds them off (<see cref="TryHold"/>).</summary>
    public bool Running => Volatile.Read(ref _running) != 0;

    /// <summary>Holds off every run until disposed, for a restore that writes what a run may write; null while a run or another restore is in progress.</summary>
    public IDisposable? TryHold() => Interlocked.CompareExchange(ref _running, -1, 0) == 0 ? new Hold(this) : null;

    private sealed class Hold(HistoryUndo undo) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Volatile.Write(ref undo._running, 0);
        }
    }

    /// <summary>Counts a run in; false while a restore holds them off.</summary>
    private bool TryStart()
    {
        for (var running = Volatile.Read(ref _running); running >= 0;)
        {
            var seen = Interlocked.CompareExchange(ref _running, running + 1, running);
            if (seen == running)
                return true;
            running = seen;
        }
        return false;
    }

    /// <summary>Whether the undo of <paramref name="entry"/> overwrites a file something else changed: it wrote one of the plan's changed files.</summary>
    internal static bool Overwrites(HistoryPlan plan, HistoryEntry entry)
    {
        if (plan.Changed.Count == 0)
            return false;
        var written = entry.Files.SelectMany(HistoryPlanner.Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return plan.Changed.SelectMany(HistoryPlanner.Paths).Any(written.Contains);
    }

    /// <summary>
    /// Runs the plan. <paramref name="stepDone"/> gets the number of entries undone so far, after each one is done (called on the run's own thread).
    /// </summary>
    public async Task<HistoryRunResult> RunAsync(HistoryPlan plan, bool undoChain, bool overwriteChanged, CancellationToken token, IProgress<int>? stepDone = null)
    {
        if (!TryStart())
            return new HistoryRunResult(0, plan.Operations.Select(op => op.Entry.Id).Distinct().Count(), "A restore is running.");
        var scopes = _undoers.Values.OfType<IHistoryRunScope>().Distinct().ToArray();
        foreach (var scope in scopes)
            scope.RunStarts();
        try { return await RunCoreAsync(plan, undoChain, overwriteChanged, token, stepDone).ConfigureAwait(false); }
        finally
        {
            foreach (var scope in scopes)
                scope.RunEnds();
            Interlocked.Decrement(ref _running);
        }
    }

    private async Task<HistoryRunResult> RunCoreAsync(HistoryPlan plan, bool undoChain, bool overwriteChanged, CancellationToken token, IProgress<int>? stepDone)
    {
        // The re-plan hashes files and Keep copies them: neither may run on the game thread the caller may be on.
        await PenumbraMods.FrameworkThread.LeaveFrameworkThread();
        var of = plan.Operations.Select(op => op.Entry.Id).Distinct().Count();
        var warnings = new List<string>();
        HistoryRunResult Result(int undone, string? reason) => new(undone, of, reason) { Warnings = warnings.Count == 0 ? Array.Empty<string>() : [.. warnings] };
        HistoryRunResult Stop(string reason, int undone = 0) => Result(undone, reason);

        if (Refusal(plan, undoChain, overwriteChanged) is { } refused)
            return Stop(refused);
        // A save that landed since the plan was made changes what the undo takes: the asked entry is the plan's last step.
        var fresh = Plan(plan.Steps[^1].Id, plan.Save);
        if (!SamePlan(plan, fresh))
            return Stop("The history has changed.");
        var ops = fresh.Operations;
        var keep = overwriteChanged && fresh.Changed.Count > 0;
        if (keep && _log.Directory is null)
            return Stop("The history isn't saved.");

        var current = ops[0];
        try
        {
            foreach (var op in ops)
            {
                token.ThrowIfCancellationRequested();
                current = op;
                try { await _undoers[op.Entry.Source].CheckAsync(op.Entry, op.Save, overwriteChanged && Overwrites(fresh, op.Entry), token).ConfigureAwait(false); }
                // A feature's restore can end on the game thread: the log writes, hashing and copies that follow must not stall it.
                finally { await PenumbraMods.FrameworkThread.LeaveFrameworkThread(); }
            }
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return Stop("Cancelled");
        }
        catch (Exception e)
        {
            return Stop($"{current.Entry.Label}: {e.Message}");
        }

        if (keep && Keep(_log.Directory!, fresh) is { } failed)
            return Stop(failed);

        // An entry is done once its last operation is. A texture row is trimmed after each operation that takes it back to a later save,
        // so the log matches the disk even when the run stops there; only its last operation counts it.
        var last = new Dictionary<Guid, int>();
        var saves = new Dictionary<Guid, int>();
        for (var i = 0; i < ops.Count; i++)
        {
            last[ops[i].Entry.Id] = i;
            saves[ops[i].Entry.Id] = ops[i].Entry.Saves.Count;
        }
        var undone = 0;
        for (var i = 0; i < ops.Count; i++)
        {
            if (token.IsCancellationRequested)
                return Stop("Cancelled", undone);
            var op = ops[i];
            try
            {
                // Never cancelled midway: a half-written undo is worse than a late stop.
                try { await _undoers[op.Entry.Source].UndoAsync(op.Entry, op.Save, overwriteChanged && Overwrites(fresh, op.Entry), CancellationToken.None, warnings).ConfigureAwait(false); }
                finally { await PenumbraMods.FrameworkThread.LeaveFrameworkThread(); }
                var trimmed = op.Entry.Source == HistorySource.TextureSession && op.Save is int save && save > 0;
                if (trimmed)
                {
                    Trim(op.Entry, op.Save!.Value, saves[op.Entry.Id]);
                    saves[op.Entry.Id] = op.Save.Value;
                }
                if (last[op.Entry.Id] != i)
                    continue;
                if (!trimmed)
                    _log.MarkUndone(op.Entry.Id, DateTimeOffset.UtcNow);
                undone++;
                stepDone?.Report(undone);
            }
            catch (Exception e)
            {
                return Stop(undone > 0 ? $"{op.Entry.Label}: {e.Message} {undone} of {of} were undone." : $"{op.Entry.Label}: {e.Message}", undone);
            }
        }
        return Result(undone, null);
    }

    private string? Refusal(HistoryPlan plan, bool undoChain, bool overwriteChanged) => plan.Verdict switch
    {
        HistoryVerdict.Refused or HistoryVerdict.Expired => plan.Reason ?? "Can't undo this.",
        HistoryVerdict.AlreadyUndone => plan.Reason ?? "Already undone.",
        _ when Entries(plan) > 1 && !undoChain => Entries(plan) == 2 ? "Undo the newer change first." : "Undo the newer changes first.",
        HistoryVerdict.ChangedOutside when !overwriteChanged => plan.Reason ?? "The file changed.",
        _ when plan.Operations.Any(op => !_undoers.ContainsKey(op.Entry.Source)) => "This type of change can't be undone.",
        _ => null,
    };

    private static int Entries(HistoryPlan plan) => plan.Operations.Select(op => op.Entry.Id).Distinct().Count();

    /// <summary>
    /// The same verdict, the same operations (entry and save) in the same order, each entry with as many saves and the same last time,
    /// and the same changed files.
    /// </summary>
    private static bool SamePlan(HistoryPlan a, HistoryPlan b)
    {
        static HashSet<string> Changed(HistoryPlan plan) => plan.Changed.SelectMany(HistoryPlanner.Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static IEnumerable<(Guid, int?, int, DateTimeOffset)> Ops(HistoryPlan plan)
            => plan.Operations.Select(op => (op.Entry.Id, op.Save, op.Entry.Saves.Count, op.Entry.LastAt));
        return a.Verdict == b.Verdict && Ops(a).SequenceEqual(Ops(b)) && Changed(a).SetEquals(Changed(b));
    }

    /// <summary>
    /// Copies each changed file that is there into history-kept\&lt;owner id&gt;\&lt;run stamp&gt;\&lt;mod&gt;\&lt;relative path&gt;, the owner
    /// being the newest entry of the plan that wrote it, then lists the copies in their owners' Kept. A file that is there but can't be
    /// hashed, or a copy that fails, removes this run's copies: the reason, else null.
    /// </summary>
    private string? Keep(string directory, HistoryPlan plan)
    {
        var items = new List<(HistoryEntry Owner, HistoryFile File, string Relative)>();
        foreach (var file in plan.Changed)
        {
            var paths = HistoryPlanner.Paths(file).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var owner = plan.Operations.Select(op => op.Entry).FirstOrDefault(entry => entry.Files.SelectMany(HistoryPlanner.Paths).Any(paths.Contains))
                        ?? plan.Operations[^1].Entry;
            foreach (var relative in file.PreviousRelativePath is { } previous ? new[] { file.RelativePath, previous } : [file.RelativePath])
                items.Add((owner, file, relative));
        }

        // One stamp for the run, later than any folder an earlier run left for the same entries.
        var at = DateTimeOffset.UtcNow;
        string Folder(Guid owner) => Path.Combine(HistoryLog.KeptPath(directory, owner), at.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture));
        while (items.Any(item => Directory.Exists(Folder(item.Owner.Id))))
            at = at.AddMilliseconds(1);

        var copies = new List<(Guid Owner, HistoryFile Kept)>();
        // A file can be listed more than once: a move is changed at both its places, and a later entry names the place it went to.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var name = string.Empty;
        try
        {
            foreach (var (owner, file, relative) in items)
            {
                var local = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                var source = Path.Combine(file.ModRoot, file.ModDirectory, local);
                name = Path.GetFileName(local);
                if (!taken.Add($"{owner.Id:N}|{source}") || !File.Exists(source))
                    continue;
                var hash = _hashOf(source);
                if (hash.Length == 0)
                    throw new IOException("The file can't be read.");
                var target = Path.Combine(Folder(owner.Id), file.ModDirectory, local);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: false);
                copies.Add((owner.Id, file with
                {
                    RelativePath = relative, PreviousRelativePath = null, BeforeHash = hash, AfterHash = string.Empty,
                    BackupTargetId = string.Empty, BackupName = string.Empty, BackupPath = target, KeptAt = at,
                }));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            foreach (var owner in items.Select(item => item.Owner.Id).Distinct())
            {
                try
                {
                    if (Directory.Exists(Folder(owner)))
                        Directory.Delete(Folder(owner), recursive: true);
                }
                catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException) { }
            }
            return $"Couldn't keep a copy of {name}.";
        }

        foreach (var owner in copies.GroupBy(copy => copy.Owner))
            _log.Update(owner.Key, entry =>
            {
                entry.Kept.AddRange(owner.Select(copy => copy.Kept));
                return entry;
            });
        return null;
    }

    /// <summary>
    /// A texture row taken back to before its save <paramref name="save"/> keeps only the saves before it, so the log matches the disk: its
    /// file holds what that save replaced, last changed at the save before. Throws when the row isn't the one the plan had, or was saved
    /// again since (it no longer has <paramref name="expected"/> saves).
    /// </summary>
    private void Trim(HistoryEntry row, int save, int expected) => _log.Upsert(HistorySource.TextureSession, row.Record, current =>
    {
        if (current is null || current.Id != row.Id || current.Files.Count == 0 || save >= expected)
            throw new InvalidOperationException("The history has changed.");
        if (current.Saves.Count != expected)
            throw new InvalidOperationException("The file was saved again.");
        var target = current.Saves[save];
        current.Files[0] = current.Files[0] with { AfterHash = target.BeforeHash };
        current.LastAt = current.Saves[save - 1].At;
        current.Saves.RemoveRange(save, current.Saves.Count - save);
        return current;
    });
}
