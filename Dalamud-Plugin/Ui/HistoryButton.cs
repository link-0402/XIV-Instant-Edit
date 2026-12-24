using InstantEdit.Services.History;

namespace InstantEdit.Ui;

/// <summary>
/// A kept undo button's way through the save history: it finds its entry in the log and undoes it through the shared flow, whose questions
/// the window <see cref="Owner"/> names draws. Without an entry (the log unavailable, the older saves not in yet, no flow) the button keeps
/// its own undo. <paramref name="ended"/> is told once for each undo it started: with the run's result once the run began (through the flow's
/// post, the framework thread in the plugin), or without one when it never ran (from <see cref="Poll"/>): the plan's refusal, or null for a
/// no to its first question. Dalamud-free.
/// </summary>
internal sealed class HistoryButton(HistoryLog log, Func<HistoryUndoFlow?> flow, string owner, Action<HistoryEntry, HistoryRunResult?, string?> ended)
{
    private readonly object _lock = new();
    private HistoryEntry? _pending;
    private HistoryUndoFlow? _flow;
    private bool _began;
    // What FindShown looked up last, and for what.
    private (object Result, bool Ready, (int, int) Counts)? _shownFor;
    private HistoryEntry? _shown;

    /// <summary>The window that draws this button's questions (<see cref="HistoryPrompt.Draw"/>).</summary>
    public string Owner => owner;

    /// <summary>The shared flow, once the plugin made it.</summary>
    public HistoryUndoFlow? Flow => flow();

    /// <summary>An undo this button started hasn't ended yet.</summary>
    public bool Pending
    {
        get { lock (_lock) return _pending is not null; }
    }

    /// <summary>What a button greyed out by <see cref="OtherRunning"/> says.</summary>
    public const string OtherRunningText = "Another undo is running.";

    /// <summary>
    /// The flow is busy with an undo this button didn't start (another window's, or the History tab's): the button is greyed out, as a click
    /// would start nothing. Read it after the windows drew their questions.
    /// </summary>
    public bool OtherRunning => !Pending && flow() is { Busy: true };

    /// <summary>The log's entries (a copy, newest first), or null when the button keeps its own undo. Read it on a click, not every frame.</summary>
    public IReadOnlyList<HistoryEntry>? Entries => flow() is not null && log.Available && log.UndoReady ? log.Entries : null;

    /// <summary>The entry <paramref name="find"/> picks from the log, or null when the button keeps its own undo.</summary>
    public HistoryEntry? Find(Func<IReadOnlyList<HistoryEntry>, HistoryEntry?> find) => Entries is { } entries ? find(entries) : null;

    /// <summary>
    /// <see cref="Find"/> for a button drawn every frame under <paramref name="result"/>: the log's entries are read again only for another
    /// result or once their number or how many are undone changed.
    /// </summary>
    public HistoryEntry? FindShown(object result, Func<IReadOnlyList<HistoryEntry>, HistoryEntry?> find)
    {
        var state = (Result: result, Ready: flow() is not null && log.UndoReady, log.Counts);
        if (_shownFor is not { } last || !ReferenceEquals(last.Result, result) || last.Ready != state.Ready || last.Counts != state.Counts)
            (_shownFor, _shown) = (state, Find(find));
        return _shown;
    }

    /// <summary>
    /// Undoes <paramref name="entry"/> (a texture row back to before <paramref name="save"/>) through the flow; <paramref name="beforeRun"/> goes
    /// right before the run starts. False, starting nothing, while the flow is busy or this button's last undo hasn't ended.
    /// </summary>
    public bool Start(HistoryEntry entry, int? save = null, Action? beforeRun = null)
    {
        if (flow() is not { } current || current.Busy)
            return false;
        lock (_lock)
        {
            if (_pending is not null)
                return false;
            _pending = entry;
            _flow = current;
            _began = false;
        }
        current.Finished += OnFinished;
        current.Start(entry.Id, owner, save, () =>
        {
            // The run begins: a Finished follows whatever happens next.
            lock (_lock)
                _began = true;
            beforeRun?.Invoke();
        });
        return true;
    }

    /// <summary>Every frame, from the owner window after its question is drawn: ends an undo that stopped before its run began.</summary>
    public void Poll()
    {
        HistoryEntry entry;
        HistoryUndoFlow current;
        lock (_lock)
        {
            if (_pending is null || _flow is null || _began)
                return;
            entry = _pending;
            current = _flow;
        }
        // Planning or asking: still going. A flow that moved on to another window's undo ended this one.
        var mine = current.Owner == owner;
        if (mine && current.Busy)
            return;
        var refused = mine && current.BannerIsError ? current.Banner : null;
        lock (_lock)
        {
            // A run that began in between ends through Finished.
            if (_began || !ReferenceEquals(_pending, entry))
                return;
            _pending = null;
            _flow = null;
        }
        current.Finished -= OnFinished;
        ended(entry, null, refused);
    }

    private void OnFinished(HistoryEntry entry, HistoryRunResult result)
    {
        HistoryUndoFlow? current;
        lock (_lock)
        {
            if (_pending is null || _pending.Id != entry.Id || !_began)
                return;
            _pending = null;
            current = _flow;
            _flow = null;
        }
        if (current is not null)
            current.Finished -= OnFinished;
        ended(entry, result, null);
    }
}
