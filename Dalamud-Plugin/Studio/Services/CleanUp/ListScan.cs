using System;
using System.Threading;
using System.Threading.Tasks;

namespace InstantEdit.Studio.Services.CleanUp;

/// <summary>
/// A list the Clean up tab makes on a worker: the last one, or why it couldn't be made. A stopped scan is
/// neither; the list before it stays. The render thread starts it and takes it in (<see cref="Update"/>). Dalamud-free.
/// </summary>
internal sealed class ListScan<T> where T : class
{
    private Task<T>? _task;
    private CancellationTokenSource? _cancel;

    public T? Result { get; private set; }
    public string? Error { get; private set; }
    public bool Running => _task is not null;

    public void Start(Func<CancellationToken, T> make)
    {
        if (Running)
            return;
        Error = null;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _task = Task.Run(() => make(token), token);
    }

    public void Stop() => _cancel?.Cancel();

    /// <summary>Drops the list, which is out of date, and the one being made: it may have read the files before they changed.</summary>
    public void Clear()
    {
        Stop();
        _task = null;
        Result = null;
        Error = null;
    }

    /// <summary>Takes in a finished scan.</summary>
    public void Update()
    {
        if (_task is not { IsCompleted: true } task)
            return;
        _task = null;
        if (task.IsCanceled)
            return;
        Result = task.IsCompletedSuccessfully ? task.Result : null;
        Error = task.IsFaulted ? $"Could not read the files: {task.Exception?.GetBaseException().Message}" : null;
    }
}
