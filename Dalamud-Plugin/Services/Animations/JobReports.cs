namespace InstantEdit.Services.Animations;

/// <summary>How a job of the animation service ended: its number, its last status and whether it failed.</summary>
internal sealed record JobEnding(long Job, string Status, bool Failed);

/// <summary>
/// The Timeline dock's note on the animation service's jobs, without Dalamud: whether it reports the job running, and how the last job it
/// reports ended. Each job is told by its number (<see cref="AnimationEditService.Job"/>) and its own ending (<see cref="AnimationEditService.Ended"/>),
/// so one that ends and the next that starts between two frames each keep their own, and a job an owner started (a save row's, a preview
/// build's: <see cref="OwnedJobs"/>) is that owner's to report whatever else waits meanwhile. Every call from the framework thread.
/// </summary>
internal sealed class JobReports
{
    // The job seen running (0: none), and whether an owner started it, asked once when it was first seen.
    private long running;
    private bool runningOwned;
    // The number of the last ending dealt with; at the first poll, the ending from before this dock existed, which it doesn't report.
    private long handled;
    private bool primed;

    /// <summary>
    /// How the last job this dock reports ended; null until one ends, and once a later job ends (an owner's or the dock's own replaces it).
    /// It stays while the next job runs: the status line shows the dock's own running job over it (<see cref="ShowsRunning"/>).
    /// </summary>
    public (string Text, bool Failed)? Result { get; private set; }

    /// <summary>
    /// The status line shows the job running as the dock's: the service is <paramref name="busy"/> and the job this dock last saw start is its
    /// own. Busy without a new job (a character send's sample, a job's task completing after its ending) isn't.
    /// </summary>
    public bool ShowsRunning(bool busy) => busy && running != 0 && !runningOwned;

    /// <summary>
    /// Every frame, with the service's newest job number (<paramref name="latest"/>), its last ending and whether an owner started a job:
    /// a job that ended takes its own ending here unless an owner started it, and the newest job runs while no ending carries it.
    /// </summary>
    public void Poll(long latest, JobEnding? ended, Func<long, bool> owned)
    {
        if (!primed)
        {
            primed = true;
            handled = ended?.Job ?? 0;
        }
        // The service keeps one ending: of two jobs that both end between two polls, only the later one's is read here.
        if (ended is { } end && end.Job > handled)
        {
            handled = end.Job;
            // A job never seen running (it started and ended between two frames) is asked about now. Any later job's end is newer news:
            // an owner's clears the dock's ending (ruling 2026-11-27), the dock's own replaces it.
            Result = !(end.Job == running ? runningOwned : owned(end.Job)) ? (end.Status, end.Failed) : null;
            if (running <= end.Job)
                running = 0;
        }
        if (latest > handled && latest != running)
        {
            running = latest;
            runningOwned = owned(latest);
        }
    }
}

/// <summary>
/// The animation service's jobs one owner (a save row, a preview build) started and reports itself, by number
/// (<see cref="AnimationEditService.Job"/>), for the dock's <see cref="JobReports"/>. Framework thread, where the owner starts them.
/// </summary>
internal sealed class OwnedJobs
{
    // The job this owner started last (one number: an earlier one has ended by the time the next starts); a claim on the first job started
    // after that number, until settled.
    private long own;
    private long? after;

    /// <summary>
    /// <paramref name="started"/>, the result of a call that may start a job: the job is this owner's when the newest number changed across
    /// the call, from <paramref name="before"/> to <paramref name="latest"/>. C# reads the arguments in order: the number, the call, the number.
    /// </summary>
    public T Took<T>(long before, T started, long latest)
    {
        Took(before, latest);
        return started;
    }

    /// <summary>A call returned: its job is this owner's when the newest number changed from <paramref name="before"/> to <paramref name="latest"/>.</summary>
    public void Took(long before, long latest)
    {
        if (latest != before)
            own = latest;
    }

    /// <summary>The first job to start after <paramref name="latest"/> is this owner's (another caller starts it for the owner) until <see cref="Settle"/>.</summary>
    public void Claim(long latest) => after = latest;

    /// <summary>Once that caller's start has run: the claimed job is this owner's when one started, else the claim lapses.</summary>
    public void Settle(long latest)
    {
        if (after is { } from && latest > from)
            own = from + 1;
        after = null;
    }

    /// <summary>Whether job <paramref name="job"/> is this owner's.</summary>
    public bool Owns(long job) => job != 0 && (job == own || after is { } from && job == from + 1);
}
