using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Which body a read of the skin openings is for: the actor's object index, its draw object's address, the skeleton's fingerprint, the
/// redraws Penumbra reported of this actor (<see cref="TimelineSession.RedrawsOf(int, int?)"/>: a redraw may keep the address) and the Customize+ profile a
/// spawned partner wears (null otherwise).
/// </summary>
internal readonly record struct OpeningKey(ushort Actor, nint Drawn, string Skeleton, int Redraws = 0, Guid? Profile = null)
{
    /// <summary>Whether <paramref name="other"/> is the same actor on the same skeleton, whose last openings stand while it is read again.</summary>
    public bool SameBody(OpeningKey other) => Actor == other.Actor && Skeleton == other.Skeleton;
}

/// <summary>
/// A workspace's read of its actor's skin openings for penetration layers: the last finished read, and at most one read running. The
/// same key never reads twice, and one whose read failed isn't read again. A new key cancels the read running and reads for it: for
/// the same actor and skeleton (a redraw) the last openings stand until the new read lands, and a failed new read leaves them; for
/// another actor or skeleton they clear. No ImGui or Dalamud, so the regression suite can run it.
/// </summary>
internal sealed class OpeningMeasure
{
    private OpeningKey? key;
    private Task<BodyOpenings>? running;
    private CancellationTokenSource? cancel;

    /// <summary>Runs a read off the draw thread; tests run it in place.</summary>
    internal Func<Func<Task<BodyOpenings>>, Task<BodyOpenings>> Run = Task.Run;

    /// <summary>The openings last read for this actor and skeleton; null until a read finished for them.</summary>
    public BodyOpenings? Current { get; private set; }

    /// <summary>A read runs.</summary>
    public bool Pending => running != null;

    /// <summary>
    /// Reads the openings for <paramref name="wanted"/> with <paramref name="read"/> unless they are, or were, read for it.
    /// </summary>
    public void Want(OpeningKey wanted, Func<CancellationToken, Task<BodyOpenings>> read)
    {
        if (key == wanted)
            return;
        var same = key is { } known && known.SameBody(wanted);
        Stop();
        key = wanted;
        if (!same)
            Current = null;
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        running = Run(() => read(token));
    }

    /// <summary>Takes a finished read: its openings, or for a failed one a warning through <paramref name="warn"/>, once.</summary>
    public void Poll(Action<Exception> warn)
    {
        if (running is not { IsCompleted: true } done)
            return;
        running = null;
        cancel?.Dispose();
        cancel = null;
        if (done.IsCanceled)
            return;
        if (done.Exception is { } failed)
        {
            if (failed.GetBaseException() is not OperationCanceledException and var error)
                warn(error);
            return;
        }
        Current = done.Result;
    }

    /// <summary>Cancels the read running and forgets the key and its openings.</summary>
    public void Drop()
    {
        Stop();
        key = null;
        Current = null;
    }

    private void Stop()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        running = null;
    }
}
