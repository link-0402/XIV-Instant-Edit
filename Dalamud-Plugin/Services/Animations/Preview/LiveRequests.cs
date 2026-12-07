namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// What Live's display (<see cref="MotionLiveDisplay"/>) was asked to show and what its builds made of it, without Dalamud: the edits the
/// current session asks for and shows, the build that runs and the session it is for, the session's last failed edits, and the error the
/// display reports. A build's fault shows only while the request is the edits that failed, in the session they failed in: a newer
/// request builds (or needs no build), an ended session's fault is dropped, and a fault of the newest request waits for the next
/// request, which says whether the edits that failed are still the newest (the rules read the error before they hand the display the
/// document's layers, so an edit made since isn't requested yet). Failed edits are never shown, and aren't built again until asked for
/// anew after another request. Every call from the framework thread.
/// </summary>
internal sealed class LiveRequests<TEdits> where TEdits : struct, IEquatable<TEdits>
{
    // The current session; null between sessions.
    private object? session;
    // The running build's edits and the session it is for.
    private TEdits? running;
    private object? runningFor;
    // The session's last failed edits and why; held while the fault waits for the next request.
    private (TEdits Edits, string Message)? failed;
    private bool held;
    // Why the display stopped or couldn't start, between sessions.
    private string stopped = string.Empty;

    /// <summary>The edits to show; a new set is built as soon as the last build ends.</summary>
    public TEdits Requested { get; private set; }

    /// <summary>The edits the last build or the clip's own motion stands for: what the controls hold.</summary>
    public TEdits Shown { get; private set; }

    /// <summary>
    /// In a session, the fault of the edits requested once no fault waits for the next request, else empty; between sessions, why the
    /// display stopped or couldn't start (set only then).
    /// </summary>
    public string Error
    {
        get => session == null ? stopped : !held && RequestFailed ? failed!.Value.Message : string.Empty;
        set => stopped = value;
    }

    /// <summary>Whether a build runs.</summary>
    public bool Running => running != null;

    /// <summary>
    /// Whether layers are being applied for the display, or may be: a build runs, a newer request waits for one (MayBuild puts it off),
    /// or a fault waits for the next request.
    /// </summary>
    public bool Building => running != null || session != null && (held || !Requested.Equals(Shown) && !RequestFailed);

    // The request is the edits that failed last in this session.
    private bool RequestFailed => failed is { } fault && fault.Edits.Equals(Requested);

    /// <summary>A session starts, asking for <paramref name="requested"/> over what its controls show (<paramref name="shown"/>).</summary>
    public void Begin(object owner, TEdits requested, TEdits shown)
    {
        session = owner;
        Requested = requested;
        Shown = shown;
        failed = null;
        held = false;
        stopped = string.Empty;
    }

    /// <summary>The session ended; its fault goes with it.</summary>
    public void End()
    {
        session = null;
        failed = null;
        held = false;
    }

    /// <summary>The session asks for <paramref name="edits"/>: the fault of the same edits shows, one of others doesn't.</summary>
    public void Request(TEdits edits)
    {
        if (session == null)
            return;
        Requested = edits;
        held = false;
    }

    /// <summary>
    /// The edits a build may start for now: none without a session, while a build runs, with the request shown, or with the request the
    /// edits that failed.
    /// </summary>
    public bool Wanted(out TEdits edits)
    {
        edits = Requested;
        return session != null && running == null && !Requested.Equals(Shown) && !RequestFailed;
    }

    /// <summary><paramref name="edits"/> need no build: the clip shows its own motion.</summary>
    public void NeedsNoBuild(TEdits edits) => Shown = edits;

    /// <summary>A build of <paramref name="edits"/> starts for the current session.</summary>
    public void Started(TEdits edits)
    {
        running = edits;
        runningFor = session;
    }

    /// <summary>The running build was cancelled.</summary>
    public void Canceled() => Take();

    /// <summary>The running build ended with a copy: true when it was the current session's, whose edits it now shows.</summary>
    public bool Built()
    {
        var (edits, mine) = Take();
        if (!mine)
            return false;
        Shown = edits;
        return true;
    }

    /// <summary>
    /// The running build failed with <paramref name="message"/>: its edits aren't built again while they are the request, and the fault
    /// waits for the next request while they are the newest; nothing for an ended session's build. The controls keep what they show.
    /// </summary>
    public void Faulted(string message)
    {
        var (edits, mine) = Take();
        if (!mine)
            return;
        failed = (edits, message);
        held = Requested.Equals(edits);
    }

    private (TEdits Edits, bool Mine) Take()
    {
        var edits = running.GetValueOrDefault();
        var mine = session != null && ReferenceEquals(session, runningFor);
        running = null;
        runningFor = null;
        return (edits, mine);
    }
}
