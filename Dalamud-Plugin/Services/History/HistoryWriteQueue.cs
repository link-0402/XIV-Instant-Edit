namespace InstantEdit.Services.History;

/// <summary>Runs history writes on the thread pool, one at a time in the order they were queued. Dalamud-free.</summary>
internal sealed class HistoryWriteQueue
{
    private readonly object gate = new();
    private Task tail = Task.CompletedTask;

    /// <summary>Queues <paramref name="write"/> after every write queued before it; it must handle its own faults.</summary>
    public void Enqueue(Action write)
    {
        lock (gate)
            tail = tail.ContinueWith(_ => write(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the queued writes; false when some are still running.</summary>
    public bool Drain(TimeSpan timeout)
    {
        Task last;
        lock (gate)
            last = tail;
        try { return last.Wait(timeout); }
        catch (AggregateException) { return true; }
    }
}
