namespace InstantEdit.Services.History;

/// <summary>The question the flow waits on: undo the newer entries too, or overwrite a file changed outside.</summary>
internal enum HistoryAsk { None, Chain, Changed }

/// <summary>
/// The one plan, ask, run sequence every undo button shares: plans the undo (on a pool thread), asks the chain and changed-file questions
/// it needs, then runs it. One undo at a time: <see cref="Start"/> does nothing while it plans, a question is open or a run is going.
/// The window that started it (<see cref="Owner"/>) draws the question and says so every frame through <see cref="Observe"/>; a question
/// its owner stops drawing for <see cref="SeenTimeout"/> counts as cancelled. The beforeRun callback and <see cref="Finished"/> go
/// through <paramref name="post"/> (the plugin posts to the framework thread; a test runs them inline). State is read by draw code every
/// frame while plans and runs end on pool threads. Dalamud-free.
/// </summary>
internal sealed class HistoryUndoFlow(HistoryUndo undo, Func<bool> importDone, Action<Action> post, Action<Exception>? warn = null, Func<DateTime>? now = null)
{
    private const string HistoryChanged = "The history has changed.";

    /// <summary>How long an open question may go without its owner drawing it.</summary>
    public static readonly TimeSpan SeenTimeout = TimeSpan.FromSeconds(1);

    private readonly object _lock = new();
    private HistoryPlan? _plan;
    private HistoryEntry? _asked;
    private int? _save;
    private Action? _beforeRun;
    private bool _chain;
    private bool _replanned;
    private bool _started;
    private bool _planning;
    private bool _running;
    private int _generation;
    private HistoryAsk _asking;
    private string _question = string.Empty;
    private string _title = string.Empty;
    private string _owner = string.Empty;
    private DateTime _seenAt;
    private string? _banner;
    private bool _bannerIsError;
    private string? _progress;
    private Task _current = Task.CompletedTask;

    /// <summary>
    /// The undo ended once its run had begun (also a no to a question asked again, a refused re-plan and a stale question): the entry that
    /// was asked for and what happened, "Cancelled" in <see cref="HistoryRunResult.Stopped"/> for a no. Not raised for a first question
    /// that was never answered or a plan that refused to start. Goes through the injected post, so on the framework thread in the plugin.
    /// </summary>
    public event Action<HistoryEntry, HistoryRunResult>? Finished;

    private DateTime Now() => now?.Invoke() ?? DateTime.UtcNow;

    /// <summary>Planning, a question open or a run going (here, or anywhere in the plugin). An unseen question is dropped first.</summary>
    public bool Busy
    {
        get
        {
            Expire();
            lock (_lock) return _planning || _running || _asking != HistoryAsk.None || undo.Running;
        }
    }

    public HistoryAsk Asking
    {
        get { lock (_lock) return _asking; }
    }

    public string Question
    {
        get { lock (_lock) return _question; }
    }

    /// <summary>"Undo {label}" while a question is open or a run is going.</summary>
    public string Title
    {
        get { lock (_lock) return _title; }
    }

    /// <summary>The window that started the undo, the one that draws its question.</summary>
    public string Owner
    {
        get { lock (_lock) return _owner; }
    }

    public string? Banner
    {
        get { lock (_lock) return _banner; }
    }

    public bool BannerIsError
    {
        get { lock (_lock) return _bannerIsError; }
    }

    /// <summary>"Undoing {k} of {m}." while running (entries undone of the plan's entries), else null.</summary>
    public string? Progress
    {
        get { lock (_lock) return _progress; }
    }

    /// <summary>The window <paramref name="owner"/> draws the open question this frame: true when it is the owner's to draw.</summary>
    public bool Observe(string owner)
    {
        lock (_lock)
        {
            if (_asking == HistoryAsk.None || _owner != owner)
                return false;
            _seenAt = Now();
            return true;
        }
    }

    /// <summary>Ends when the plan, run and re-plans in progress, and the <see cref="Finished"/> handlers after them, are done. For tests and shutdown.</summary>
    public async Task WhenIdle()
    {
        while (true)
        {
            Task current;
            lock (_lock) current = _current;
            await current.ConfigureAwait(false);
            lock (_lock)
                if (ReferenceEquals(current, _current))
                    return;
        }
    }

    /// <summary>
    /// Plans the undo of <paramref name="entryId"/> (a texture row back to before <paramref name="save"/>) on a pool thread, then asks or runs
    /// it. <paramref name="owner"/> is the window that draws the question. <paramref name="beforeRun"/> goes through the post right before the
    /// run starts (a caller's own preparation).
    /// </summary>
    public void Start(Guid entryId, string owner, int? save = null, Action? beforeRun = null)
    {
        Expire();
        if (!importDone())
            return;
        lock (_lock)
        {
            if (_planning || _running || _asking != HistoryAsk.None || undo.Running)
                return;
            _planning = true;
            var generation = ++_generation;
            _owner = owner;
            _save = save;
            _beforeRun = beforeRun;
            _chain = false;
            _replanned = false;
            _started = false;
            _banner = null;
            _bannerIsError = false;
            _progress = null;
            _current = Task.Run(async () =>
            {
                HistoryPlan plan;
                try { plan = undo.Plan(entryId, save); }
                catch (Exception e)
                {
                    lock (_lock)
                        if (generation == _generation)
                        {
                            _banner = e.Message;
                            _bannerIsError = true;
                            ClearLocked();
                        }
                    return;
                }
                await Proceed(generation, plan).ConfigureAwait(false);
            });
        }
    }

    /// <summary>Answers the open question: no clears everything, yes goes on to the next question or runs.</summary>
    public void Answer(bool yes)
    {
        Expire();
        (HistoryEntry, HistoryRunResult)? finished = null;
        lock (_lock)
        {
            if (_asking == HistoryAsk.None || _plan is not { } plan)
                return;
            var generation = _generation;
            if (!yes)
            {
                _generation++;
                if (_started && _asked is { } asked)
                    finished = (asked, new HistoryRunResult(0, Entries(plan), "Cancelled"));
                ClearLocked();
            }
            else
            {
                if (_asking == HistoryAsk.Chain)
                    _chain = true;
                var overwrite = _asking == HistoryAsk.Changed;
                var chain = _chain;
                if (!overwrite && plan.Verdict == HistoryVerdict.ChangedOutside)
                {
                    _asking = HistoryAsk.Changed;
                    _question = HistoryPlanner.ChangedQuestion(plan);
                    _seenAt = Now();
                    return;
                }
                _asking = HistoryAsk.None;
                _question = string.Empty;
                _running = true;
                _current = Task.Run(() => RunPlan(generation, plan, chain, overwrite));
                return;
            }
        }
        if (finished is { } done)
            Raise(done.Item1, done.Item2);
    }

    /// <summary>A question its owner hasn't drawn for <see cref="SeenTimeout"/> is cancelled.</summary>
    private void Expire()
    {
        (HistoryEntry, HistoryRunResult)? finished = null;
        lock (_lock)
        {
            if (_asking == HistoryAsk.None || Now() - _seenAt <= SeenTimeout)
                return;
            _generation++;
            if (_started && _asked is { } asked && _plan is { } plan)
                finished = (asked, new HistoryRunResult(0, Entries(plan), "Cancelled"));
            ClearLocked();
        }
        if (finished is { } done)
            Raise(done.Item1, done.Item2);
    }

    private void ClearLocked()
    {
        _planning = false;
        _running = false;
        _asking = HistoryAsk.None;
        _question = string.Empty;
        _title = string.Empty;
        _progress = null;
        _plan = null;
        _asked = null;
        _beforeRun = null;
    }

    /// <summary>Decides what a fresh plan needs: refuse, ask, or run.</summary>
    private async Task Proceed(int generation, HistoryPlan plan)
    {
        (HistoryEntry, HistoryRunResult)? finished = null;
        var run = false;
        lock (_lock)
        {
            if (generation != _generation)
                return;
            if (plan.Verdict is HistoryVerdict.Refused or HistoryVerdict.Expired or HistoryVerdict.AlreadyUndone)
            {
                var reason = plan.Reason ?? (plan.Verdict == HistoryVerdict.AlreadyUndone ? "Already undone." : "Can't undo this.");
                _banner = reason;
                _bannerIsError = true;
                if (_started && (_asked ?? plan.Steps.LastOrDefault()) is { } asked)
                    finished = (asked, new HistoryRunResult(0, Entries(plan), reason));
                ClearLocked();
            }
            else
            {
                _planning = false;
                _plan = plan;
                _asked = plan.Steps[^1];
                _title = $"Undo {_asked.Label}";
                _seenAt = Now();
                if (plan.Steps.Count > 1)
                {
                    _asking = HistoryAsk.Chain;
                    _question = HistoryPlanner.ChainQuestion(plan);
                }
                else if (plan.Verdict == HistoryVerdict.ChangedOutside)
                {
                    _asking = HistoryAsk.Changed;
                    _question = HistoryPlanner.ChangedQuestion(plan);
                }
                else
                {
                    _running = true;
                    run = true;
                }
            }
        }
        if (finished is { } done)
            Raise(done.Item1, done.Item2);
        if (run)
            await RunPlan(generation, plan, chain: false, overwrite: false).ConfigureAwait(false);
    }

    private async Task RunPlan(int generation, HistoryPlan plan, bool chain, bool overwrite)
    {
        Action? before;
        HistoryEntry asked;
        lock (_lock)
        {
            if (generation != _generation)
                return;
            _started = true;
            _planning = false;
            _running = true;
            _progress = Count(plan, 0);
            before = _beforeRun;
            _beforeRun = null;
            asked = _asked!;
        }
        HistoryRunResult result;
        try
        {
            if (before is not null)
                await Post(before).ConfigureAwait(false);
            var progress = new StepProgress(done =>
            {
                lock (_lock)
                    if (generation == _generation && _running)
                        _progress = Count(plan, done);
            });
            result = await undo.RunAsync(plan, chain, overwrite, CancellationToken.None, progress).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            result = new HistoryRunResult(0, Entries(plan), e.Message);
        }

        var replan = false;
        lock (_lock)
        {
            if (generation != _generation)
                return;
            if (result.Stopped == HistoryChanged && !_replanned)
            {
                // Stays busy while it plans again, so no Start slips in before the flow asks again.
                _replanned = true;
                _chain = false;
                _running = false;
                _planning = true;
                _progress = null;
                replan = true;
            }
            else
            {
                var text = result.Stopped ?? $"Undid {asked.Label}.";
                _banner = result.Warnings.Count == 0 ? text : $"{text}\n{string.Join("\n", result.Warnings)}";
                _bannerIsError = result.Stopped is not null;
                ClearLocked();
            }
        }
        if (replan)
        {
            var save = _save;
            HistoryPlan fresh;
            try { fresh = await Task.Run(() => undo.Plan(asked.Id, save)).ConfigureAwait(false); }
            catch (Exception e)
            {
                lock (_lock)
                    if (generation == _generation)
                    {
                        _banner = e.Message;
                        _bannerIsError = true;
                        ClearLocked();
                    }
                Raise(asked, new HistoryRunResult(0, Entries(plan), e.Message));
                return;
            }
            await Proceed(generation, fresh).ConfigureAwait(false);
            return;
        }
        Raise(asked, result);
    }

    /// <summary>Runs <paramref name="action"/> through the post and ends when it has run (or failed).</summary>
    private Task Post(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    private void Raise(HistoryEntry entry, HistoryRunResult result) => post(() =>
    {
        try { Finished?.Invoke(entry, result); }
        catch (Exception e) { warn?.Invoke(e); }
    });

    private static int Entries(HistoryPlan plan) => plan.Operations.Select(op => op.Entry.Id).Distinct().Count();

    private static string Count(HistoryPlan plan, int done) => $"Undoing {done} of {Entries(plan)}.";

    private sealed class StepProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
