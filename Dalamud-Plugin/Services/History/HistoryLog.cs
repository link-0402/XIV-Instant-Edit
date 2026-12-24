using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InstantEdit.Services.History;

/// <summary>
/// The save history: one entry per write to mod files, kept in History.json in the recovery folder (the cache once it is
/// confirmed, else the config folder). A failed write never throws: it is warned about and the entry stays in memory.
/// An unreadable log is set aside under a stamped name and the log starts empty. Without a folder the log keeps entries
/// in memory only. Another game client may write the log too: each change and each undo's plan first takes in what is
/// there now (<see cref="SharedFile"/>). Dalamud-free.
/// </summary>
internal sealed class HistoryLog
{
    public const string FileName = "History.json";
    public const string KeptFolder = "history-kept";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly Lock _lock = new();
    private readonly Action<string>? _warn;
    private readonly Func<TimeSpan>? _retention;
    private readonly SharedFile? _file;
    private HistoryJournal _journal = new();
    // Entries changed here that the file doesn't hold yet, as it couldn't be written: they go onto what is read next.
    private readonly HashSet<Guid> _unsaved = [];
    private bool _closed;

    public HistoryLog(string? directory, Action<string>? warn = null, Func<TimeSpan>? retention = null)
    {
        Directory = directory;
        _warn = warn;
        _retention = retention;
        if (directory is null)
            return;
        _file = new SharedFile(Path.Combine(directory, FileName));
        Reread();
    }

    public bool Available => Directory is not null;
    /// <summary>The log's folder; null without one, or when an unreadable log couldn't be set aside (then nothing is written this session).</summary>
    public string? Directory { get; private set; }

    /// <summary>Copies of the entries, newest <see cref="HistoryEntry.LastAt"/> first.</summary>
    public IReadOnlyList<HistoryEntry> Entries
    {
        get
        {
            lock (_lock)
                return _journal.Entries.OrderByDescending(entry => entry.LastAt).Select(entry => entry.Copy()).ToArray();
        }
    }

    /// <summary>How many entries the log holds, and how many of them are undone; without copying them.</summary>
    public (int Entries, int Undone) Counts
    {
        get
        {
            lock (_lock)
                return (_journal.Entries.Count, _journal.Entries.Count(entry => entry.State == HistoryState.Undone));
        }
    }

    public event Action? Changed;

    /// <summary>
    /// The plugin unloads: what couldn't be written gets a last try, and from then on nothing here is written or deleted, as the next instance
    /// has the log. Work still running changes it in memory only.
    /// </summary>
    public void Close()
    {
        lock (_lock)
        {
            if (_unsaved.Count > 0 && Reread())
                Save();
            _closed = true;
        }
    }

    /// <summary>Takes in what another game client saved since, for an undo about to be planned from <see cref="Entries"/>.</summary>
    public void Refresh()
    {
        lock (_lock)
        {
            var before = _journal;
            Reread();
            if (ReferenceEquals(before, _journal))
                return;
        }
        RaiseChanged();
    }

    public bool ImportedOldStores
    {
        get { lock (_lock) return _journal.ImportedOldStores; }
    }

    private bool _importDeferred;

    /// <summary>Whether rows can be undone: the old stores are in, or their import waits for a later start (<see cref="DeferImport"/>).</summary>
    public bool UndoReady
    {
        get { lock (_lock) return _journal.ImportedOldStores || _importDeferred; }
    }

    /// <summary>Lets this session undo its rows while the old stores' import waits for a later start; nothing is saved.</summary>
    public void DeferImport()
    {
        lock (_lock)
            _importDeferred = true;
        RaiseChanged();
    }

    /// <summary>Where an entry's kept copies go: history-kept\&lt;id&gt; under the log's folder.</summary>
    internal static string KeptPath(string directory, Guid id) => Path.Combine(directory, KeptFolder, id.ToString("N"));

    public HistoryEntry Add(HistoryEntry entry)
    {
        lock (_lock)
        {
            Reread();
            _journal.Entries.Add(entry.Copy());
            Save(entry.Id);
        }
        RaiseChanged();
        return entry;
    }

    /// <summary>
    /// Finds the Done entry with this source and record (or null), hands <paramref name="update"/> a copy of it, and stores a copy
    /// of what it returns in its place. An <paramref name="update"/> that throws leaves the log as it was.
    /// </summary>
    public HistoryEntry Upsert(HistorySource source, string record, Func<HistoryEntry?, HistoryEntry> update)
    {
        HistoryEntry result;
        lock (_lock)
        {
            Reread();
            var index = _journal.Entries.FindIndex(entry => entry.State == HistoryState.Done && entry.Source == source && entry.Record == record);
            result = update(index < 0 ? null : _journal.Entries[index].Copy());
            if (index < 0)
                _journal.Entries.Add(result.Copy());
            else
                _journal.Entries[index] = result.Copy();
            Save(result.Id);
        }
        RaiseChanged();
        return result;
    }

    /// <summary>
    /// Hands <paramref name="update"/> a copy of the entry with this id and stores a copy of what it returns in its place; null, changing
    /// nothing, when the log has no such entry. An <paramref name="update"/> that throws leaves the log as it was.
    /// </summary>
    public HistoryEntry? Update(Guid id, Func<HistoryEntry, HistoryEntry> update)
    {
        HistoryEntry result;
        lock (_lock)
        {
            Reread();
            var index = _journal.Entries.FindIndex(entry => entry.Id == id);
            if (index < 0)
                return null;
            result = update(_journal.Entries[index].Copy());
            _journal.Entries[index] = result.Copy();
            Save(result.Id);
        }
        RaiseChanged();
        return result;
    }

    public void MarkUndone(Guid id, DateTimeOffset at)
    {
        lock (_lock)
        {
            Reread();
            if (_journal.Entries.FirstOrDefault(entry => entry.Id == id) is not { } found)
                return;
            found.State = HistoryState.Undone;
            found.UndoneAt = at;
            Save(id);
        }
        RaiseChanged();
    }

    public void SetImported()
    {
        lock (_lock)
        {
            Reread();
            _journal.ImportedOldStores = true;
            Save();
        }
    }

    /// <summary>
    /// Adds the entries the old stores held and marks them imported, in one save; false, adding nothing, when they already were. An entry
    /// whose source and record a Done entry the log already had shares goes through <paramref name="merge"/> (imported, current): what it
    /// returns takes the current one's place, and for null the entry is left out. False too while the log can't be opened: it may be
    /// marked by another game client.
    /// </summary>
    public bool AddImported(IReadOnlyList<HistoryEntry> entries, Func<HistoryEntry, HistoryEntry, HistoryEntry?>? merge = null)
    {
        lock (_lock)
        {
            if (!Reread() || _journal.ImportedOldStores)
                return false;
            var before = _journal.Entries.Count;
            var added = new List<Guid>();
            foreach (var entry in entries)
            {
                var index = entry.Record.Length == 0
                    ? -1
                    : _journal.Entries.FindIndex(0, before, listed => listed.State == HistoryState.Done && listed.Source == entry.Source && listed.Record == entry.Record);
                if (index < 0)
                    _journal.Entries.Add(entry.Copy());
                else if (merge?.Invoke(entry.Copy(), _journal.Entries[index].Copy()) is { } merged)
                    _journal.Entries[index] = merged.Copy();
                else
                    continue;
                added.Add(index < 0 ? entry.Id : _journal.Entries[index].Id);
            }
            _journal.ImportedOldStores = true;
            Save(added);
        }
        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Drops entries whose last save, undo and newest kept copy are all older than the retention, and their kept copies. Returns how many went.
    /// </summary>
    public int Prune(DateTimeOffset now)
    {
        var keep = _retention?.Invoke() ?? ModelBackupStore.Retention;
        static DateTimeOffset Latest(HistoryEntry entry)
            => entry.Kept.Select(kept => kept.KeptAt).Append(entry.UndoneAt).Append(entry.LastAt).Max() ?? entry.LastAt;
        List<HistoryEntry> old;
        lock (_lock)
        {
            // Another game client may have undone one since.
            if (!Reread())
                return 0;
            old = _journal.Entries.Where(entry => now - Latest(entry) > keep).ToList();
            if (old.Count == 0)
                return 0;
            _journal.Entries.RemoveAll(old.Contains);
            Save();
            if (!_closed && Directory is { } directory)
                foreach (var entry in old)
                {
                    var kept = KeptPath(directory, entry.Id);
                    try
                    {
                        if (System.IO.Directory.Exists(kept))
                            System.IO.Directory.Delete(kept, recursive: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _warn?.Invoke($"The save history's kept copies in {kept} couldn't be deleted: {e.Message}");
                    }
                }
        }
        RaiseChanged();
        return old.Count;
    }

    // A listener that throws never fails the write it is told about (that is already saved), nor keeps the others from hearing of it.
    private void RaiseChanged()
    {
        if (Changed is not { } changed)
            return;
        foreach (var listener in changed.GetInvocationList().Cast<Action>())
        {
            try { listener(); }
            catch (Exception e)
            {
                _warn?.Invoke($"A save history listener failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Reads the file when it isn't as last seen here, keeping the entries it doesn't hold yet (<see cref="_unsaved"/>); false when it can't be
    /// opened now. Under the lock, or from the constructor.
    /// </summary>
    private bool Reread()
    {
        if (_closed || _file is null || Directory is not { } directory)
            return true;
        var bytes = _file.Reread(out var problem);
        if (problem is not null)
        {
            _warn?.Invoke($"The save history couldn't be opened: {problem}");
            return false;
        }
        if (bytes is null || Parse(bytes, Path.Combine(directory, FileName)) is not { } read)
            return true;
        read.ImportedOldStores |= _journal.ImportedOldStores;
        foreach (var mine in _journal.Entries.Where(entry => _unsaved.Contains(entry.Id)))
        {
            var index = read.Entries.FindIndex(entry => entry.Id == mine.Id);
            if (index < 0)
                read.Entries.Add(mine);
            else
                read.Entries[index] = mine;
        }
        _journal = read;
        return true;
    }

    /// <summary>The log in <paramref name="bytes"/>; null, setting the file aside, when it doesn't read.</summary>
    private HistoryJournal? Parse(byte[] bytes, string path)
    {
        try
        {
            var journal = JsonSerializer.Deserialize<HistoryJournal>(bytes, JsonOptions) ?? new HistoryJournal();
            journal.Entries ??= [];
            journal.Entries.RemoveAll(entry => entry is null);
            foreach (var entry in journal.Entries)
            {
                entry.Files ??= [];
                entry.Saves ??= [];
                entry.Kept ??= [];
                entry.Files.RemoveAll(file => file is null);
                entry.Saves.RemoveAll(save => save is null);
                entry.Kept.RemoveAll(file => file is null);
                entry.Label ??= string.Empty;
                entry.ModDirectory ??= string.Empty;
                entry.ModName ??= string.Empty;
                entry.Record ??= string.Empty;
            }
            return journal;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            var aside = $"{path}.unreadable-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)}";
            try { File.Move(path, aside); }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                // Writing now would overwrite the unreadable log: this session keeps its history in memory only.
                Directory = null;
                _warn?.Invoke($"The save history couldn't be read ({e.Message}) or moved aside ({moveError.Message}), so "
                              + "this session's history won't be saved.");
                return null;
            }
            _warn?.Invoke($"The save history couldn't be read ({e.Message}) and was kept as {Path.GetFileName(aside)}.");
            return null;
        }
    }

    // Under the lock, after Reread; the entries changed since the last save.
    private void Save(params IEnumerable<Guid> changed)
    {
        _unsaved.UnionWith(changed);
        if (_closed || _file is null || Directory is not { } directory)
            return;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            if (_file.Write(JsonSerializer.SerializeToUtf8Bytes(_journal, JsonOptions)))
                _unsaved.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _warn?.Invoke($"The save history couldn't be saved: {e.Message}");
        }
    }
}
