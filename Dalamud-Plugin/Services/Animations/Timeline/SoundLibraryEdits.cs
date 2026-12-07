using System.Collections.Immutable;
using InstantEdit.Services.Audio;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>A sound the Sound library window adds: its game path, the file it came from, and its .scd once converted (null while converting) or why it failed.</summary>
internal sealed record SoundLibraryAdded(string GamePath, string SourceName, byte[]? Bytes, string? Error);

/// <summary>
/// The Sound library window's pending changes to one library, with their own undo and redo: sound edits by (game path, sound), sounds
/// added, and files marked for removal. A conversion finishing or failing, and the import bytes the edits' added alternatives play, are
/// data rather than steps, so undo never loses them. <paramref name="readFile"/> gives a library file's bytes, null while they aren't
/// read (the window's own copy, so nothing is read on the framework thread); without it the file is read from disk. Dalamud-free.
/// </summary>
internal sealed class SoundLibraryEdits(SoundLibraryContents contents, Func<string, bool> gameHas, Func<SoundLibraryFile, byte[]?>? readFile = null)
{
    /// <summary>One pending add; <paramref name="Id"/> keeps its conversion result through renames, undo and redo.</summary>
    private sealed record PendingAdd(int Id, string GamePath, string SourceName);

    private sealed record State(ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit> Edits, ImmutableList<PendingAdd> Adds, ImmutableHashSet<string> Removed)
    {
        public static readonly State Clean = new(ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty, [],
            ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase));

        public bool Same(State other) => TimelineSoundEdits.Same(Edits, other.Edits) && Adds.SequenceEqual(other.Adds) && Removed.SetEquals(other.Removed);
    }

    private readonly List<State> _undo = [];
    private readonly List<State> _redo = [];
    private readonly Dictionary<int, (byte[]? Bytes, string? Error)> _results = [];
    // The path each conversion still running was started on: taken until it ends, and how its result finds its add.
    private readonly Dictionary<string, int> _converting = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _imports = new(StringComparer.OrdinalIgnoreCase);
    // Each sound's edit that changes nothing, by its file (or add) and sound; null when the file can't be read.
    private readonly Dictionary<(string File, int Add, int Sound), TimelineSoundEdit?> _initials = [];
    private State _state = State.Clean;
    private int _nextId;
    private bool _grouping, _groupStep;
    private IReadOnlyList<SoundLibraryAdded>? _added;

    public SoundLibraryContents Contents { get; private set; } = contents;
    public IReadOnlyDictionary<TimelineSoundKey, TimelineSoundEdit> Edits => _state.Edits;
    public IReadOnlyList<SoundLibraryAdded> Added => _added ??= [.. _state.Adds.Select(Shown)];
    public IReadOnlySet<string> Removed => _state.Removed;

    /// <summary>Import game path to .scd bytes, for <see cref="TimelineSoundEdits.Apply"/>'s import callback.</summary>
    public IReadOnlyDictionary<string, byte[]> Imports => _imports;

    /// <summary>Something would be saved or lost: an edit, an add that hasn't failed, a removal.</summary>
    public bool Dirty => !_state.Edits.IsEmpty || _state.Adds.Any(add => _results.GetValueOrDefault(add.Id).Error is null) || !_state.Removed.IsEmpty;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Bumps on every change, for the window's caches.</summary>
    public int Revision { get; private set; }

    /// <summary>
    /// One sound's edit, one undo step; inside <see cref="BeginGroup"/> and <see cref="EndGroup"/> (a slider drag) one step for them all.
    /// An edit equal to the current one, or to the file's own when there is none, adds no step. Reads the file the first time one of its
    /// sounds is edited, to know what changes nothing (asked again while its bytes aren't read).
    /// </summary>
    public void SetEdit(TimelineSoundKey key, TimelineSoundEdit edit)
    {
        var current = _state.Edits.GetValueOrDefault(key);
        if (current is not null && current.Equals(edit))
            return;
        var unchanged = Initial(key) is { } initial && initial.Equals(edit);
        if (current is null && unchanged)
            return;
        Step(_state with { Edits = unchanged ? _state.Edits.Remove(key) : _state.Edits.SetItem(key, edit) }, grouped: true);
    }

    public void BeginGroup()
    {
        _grouping = true;
        _groupStep = false;
    }

    /// <summary>Ends a group; a group that came back to where it started leaves no step.</summary>
    public void EndGroup()
    {
        if (_grouping && _groupStep && _undo.Count > 0 && _undo[^1].Same(_state))
        {
            _state = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            Changed();
        }
        _grouping = false;
        _groupStep = false;
    }

    /// <summary>An import an edit's added or replaced alternative plays; data, no step.</summary>
    public void AddImport(string gamePath, byte[] scd)
    {
        _imports[gamePath] = scd;
        Changed();
    }

    /// <summary>
    /// A new sound named after <paramref name="sourceName"/>, at a free path in the folder most of the library's sounds are in; one step.
    /// Its path stays taken until <see cref="FinishAdd"/> or <see cref="FailAdd"/>, even when undone.
    /// </summary>
    public string StartAdd(string sourceName)
    {
        var folder = TimelineLibraries.DefaultFolder(Contents.Files.Select(file => file.GamePath), TimelineAddKind.Sound, Contents.ModDirectory);
        var path = TimelineLibraries.FreePath(folder, sourceName, TimelineAddKind.Sound, candidate => Taken(candidate, -1));
        var id = ++_nextId;
        _converting[path] = id;
        Step(_state with { Adds = _state.Adds.Add(new PendingAdd(id, path, sourceName)) });
        return path;
    }

    /// <summary>The converted sound for the add <see cref="StartAdd"/> gave <paramref name="gamePath"/>; no step, ignored when that conversion is gone.</summary>
    public void FinishAdd(string gamePath, byte[] scd) => Finish(gamePath, (scd, null));

    /// <summary>Why the add <see cref="StartAdd"/> gave <paramref name="gamePath"/> couldn't be converted; no step, ignored when that conversion is gone.</summary>
    public void FailAdd(string gamePath, string error) => Finish(gamePath, (null, error));

    /// <summary>
    /// Moves a new sound to <paramref name="newPath"/>, with its edits; one step. Null when it moved (or was there), else why not: a path
    /// that isn't a safe .scd game path, or one that is taken.
    /// </summary>
    public string? Rename(string gamePath, string newPath)
    {
        var add = Add(gamePath) ?? throw new InvalidOperationException("Only a new sound can be renamed.");
        var path = newPath.Trim().Trim('"').Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (Same(path, add.GamePath))
            return null;
        try
        {
            // Anything but an .scd is refused with the unsafe path's message.
            TimelineImports.RequireSafe(path.EndsWith(".scd", StringComparison.Ordinal) ? path : string.Empty);
        }
        catch (InvalidDataException e)
        {
            return e.Message;
        }
        if (Taken(path, add.Id))
            return $"{path} is already in use.";
        var edits = _state.Edits;
        foreach (var (key, edit) in _state.Edits.Where(pair => Same(pair.Key.Path, add.GamePath)))
            edits = edits.Remove(key).SetItem(new TimelineSoundKey(path, key.Sound), edit);
        Step(_state with { Adds = _state.Adds.Replace(add, add with { GamePath = path }), Edits = edits });
        return null;
    }

    /// <summary>A new sound is dropped, with its edits; a file the library has is marked for removal. One step.</summary>
    public void Remove(string gamePath)
    {
        if (Add(gamePath) is { } add)
            Step(_state with { Adds = _state.Adds.Remove(add), Edits = _state.Edits.RemoveRange(_state.Edits.Keys.Where(key => Same(key.Path, add.GamePath))) });
        else if (Contents.Files.FirstOrDefault(file => Same(file.GamePath, gamePath)) is { } file && !_state.Removed.Contains(file.GamePath))
            Step(_state with { Removed = _state.Removed.Add(file.GamePath) });
    }

    /// <summary>A file marked for removal stays after all; one step.</summary>
    public void Keep(string gamePath)
    {
        if (_state.Removed.Contains(gamePath))
            Step(_state with { Removed = _state.Removed.Remove(gamePath) });
    }

    public void Undo()
    {
        if (_undo.Count == 0)
            return;
        EndGroup();
        _redo.Add(_state);
        _state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Changed();
    }

    public void Redo()
    {
        if (_redo.Count == 0)
            return;
        EndGroup();
        _undo.Add(_state);
        _state = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Changed();
    }

    /// <summary>Drops every pending change and the undo history, on the library as read again; a conversion still running is let go.</summary>
    public void Revert(SoundLibraryContents fresh)
    {
        Contents = fresh;
        _state = State.Clean;
        _undo.Clear();
        _redo.Clear();
        _results.Clear();
        _converting.Clear();
        _imports.Clear();
        _initials.Clear();
        _grouping = false;
        _groupStep = false;
        Changed();
    }

    /// <summary>"No changes.", else what is pending: "2 files changed, 1 to remove.", "1 new sound."; failed adds don't count.</summary>
    public string Footer()
    {
        var changed = _state.Edits.Keys.Select(key => key.Path).Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(path => !_state.Removed.Contains(path) && Contents.Files.Any(file => Same(file.GamePath, path)));
        var added = _state.Adds.Count(add => _results.GetValueOrDefault(add.Id).Error is null);
        var parts = new List<string>();
        if (changed > 0) parts.Add(changed == 1 ? "1 file changed" : $"{changed} files changed");
        if (added > 0) parts.Add(added == 1 ? "1 new sound" : $"{added} new sounds");
        if (_state.Removed.Count > 0) parts.Add($"{_state.Removed.Count} to remove");
        return parts.Count == 0 ? "No changes." : string.Join(", ", parts) + ".";
    }

    private void Step(State next, bool grouped = false)
    {
        if (grouped && _grouping && _groupStep)
        {
            _state = next;
            Changed();
            return;
        }
        _undo.Add(_state);
        _redo.Clear();
        _state = next;
        if (_grouping)
            _groupStep = grouped;
        Changed();
    }

    private void Changed()
    {
        Revision++;
        _added = null;
    }

    private void Finish(string gamePath, (byte[]? Bytes, string? Error) result)
    {
        if (!_converting.Remove(gamePath, out var id))
            return;
        _results[id] = result;
        Changed();
    }

    private PendingAdd? Add(string gamePath) => _state.Adds.FirstOrDefault(add => Same(add.GamePath, gamePath));

    private SoundLibraryAdded Shown(PendingAdd add)
    {
        var (bytes, error) = _results.GetValueOrDefault(add.Id);
        return new SoundLibraryAdded(add.GamePath, add.SourceName, bytes, error);
    }

    /// <summary>
    /// Whether a new sound (other than the add <paramref name="except"/>) can't go at <paramref name="path"/>: a file the library lists
    /// (one marked for removal too), another pending add or a conversion still running there, a game file, or a file on disk.
    /// </summary>
    private bool Taken(string path, int except) =>
        Contents.Files.Any(file => Same(file.GamePath, path)) ||
        _state.Adds.Any(add => add.Id != except && Same(add.GamePath, path)) ||
        _converting.TryGetValue(path, out var converting) && converting != except ||
        gameHas(path) ||
        File.Exists(Path.Combine(Contents.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>The edit of <paramref name="key"/> that changes nothing; null while its sound can't be read.</summary>
    private TimelineSoundEdit? Initial(TimelineSoundKey key)
    {
        var add = Add(key.Path);
        var cacheKey = add is null ? (key.Path.ToLowerInvariant(), -1, key.Sound) : (string.Empty, add.Id, key.Sound);
        if (_initials.TryGetValue(cacheKey, out var known))
            return known;
        byte[]? bytes;
        try
        {
            bytes = add is not null ? _results.GetValueOrDefault(add.Id).Bytes
                : Contents.Files.FirstOrDefault(file => Same(file.GamePath, key.Path)) is { } file ? (readFile is null ? File.ReadAllBytes(file.FullPath) : readFile(file))
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bytes = null;
        }
        // An add still converting, or a file whose bytes the window hasn't read, is asked again once it has its bytes.
        if (bytes is null)
            return null;
        TimelineSoundEdit? initial;
        try
        {
            var model = ScdModel.Read(bytes);
            initial = key.Sound >= 0 && key.Sound < model.Sounds.Count ? TimelineSoundEdits.Initial(model, key.Sound) : null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            initial = null;
        }
        _initials[cacheKey] = initial;
        return initial;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
