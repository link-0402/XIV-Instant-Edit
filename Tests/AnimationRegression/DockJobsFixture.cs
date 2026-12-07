using InstantEdit.Services.Animations;

/// <summary>
/// The Timeline dock's note on the animation service's jobs (<see cref="JobReports"/>), fed frame by frame as the dock's Poll and JobNotes
/// read the service (phase 4 Task 7): a job no owner started is the dock's, shown while it runs and how it ended (finding a: a preview
/// waiting or a save waiting for its redraw owned it before), a job that ends and the next that starts in one frame each keep their own
/// (finding b), and the dock's ending stays until a later job ends (the coordinator's ruling, 2026-11-27).
/// </summary>
internal static class DockJobsFixture
{
    public static void Run(Action<bool, string> check)
    {
        NoOwner(check);
        BackToBack(check);
        Lifetime(check);
        Unseen(check);
        Lingering(check);
        CharacterSend(check);
        Owners(check);
        FirstPoll(check);
    }

    // The animation service as the dock reads it: its newest job's number and last ending (Poll), and whether it is busy (JobNotes); which
    // jobs an owner (a save row, a preview build) started.
    private sealed class Service
    {
        public long Latest;
        public JobEnding? Ended;
        public readonly HashSet<long> Owned = [];
        // The job's task is still completing after its ending was written; a character send's sample, which has no number.
        public bool Lingers;
        public bool Sampling;

        public bool Busy => Latest > (Ended?.Job ?? 0) || Lingers || Sampling;

        public long Start(bool owned = false)
        {
            Latest++;
            if (owned)
                Owned.Add(Latest);
            return Latest;
        }

        public void End(string status, bool failed) => Ended = new JobEnding(Latest, status, failed);
    }

    // One framework update's dock Poll: the service's newest number and last ending, and the owners' jobs.
    private static void Frame(JobReports reports, Service service, Func<long, bool>? owned = null) =>
        reports.Poll(service.Latest, service.Ended, owned ?? service.Owned.Contains);

    // What the status line shows as running, as JobNotes asks it.
    private static bool Running(JobReports reports, Service service) => reports.ShowsRunning(service.Busy);

    /// <summary>(a) A send to Blender no owner started is the dock's, whatever waits meanwhile.</summary>
    private static void NoOwner(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        Frame(reports, service);
        service.Start();
        Frame(reports, service);
        check(Running(reports, service), "Dock jobs (a): a job no owner started shows as running");
        service.End("Sent to Blender.", false);
        Frame(reports, service);
        check(reports.Result == ("Sent to Blender.", false) && !Running(reports, service), "Dock jobs (a): a job no owner started shows how it ended");
    }

    /// <summary>(b) One job ends and the next starts between two frames: each keeps its own tag and ending.</summary>
    private static void BackToBack(Action<bool, string> check)
    {
        // The dock's undo fails, a preview build starts in the same frame.
        var service = new Service();
        var reports = new JobReports();
        service.Start();
        Frame(reports, service);
        service.End("The undo failed.", true);
        service.Start(owned: true);
        Frame(reports, service);
        check(reports.Result == ("The undo failed.", true) && !Running(reports, service),
            "Dock jobs (b): the dock's job that ended as a build started shows its own ending, the build not as running");
        service.End("Preview playing.", false);
        Frame(reports, service);
        check(reports.Result == null, "Dock jobs (b): the build's ending isn't the dock's, and clears the dock's older one");

        // A preview build ends, the dock's undo starts in the same frame.
        var after = new Service();
        var afterReports = new JobReports();
        after.Start(owned: true);
        Frame(afterReports, after);
        after.End("Preview playing.", false);
        after.Start();
        Frame(afterReports, after);
        check(Running(afterReports, after), "Dock jobs (b): the dock's job started as a build ended shows as running");
        after.End("Files recovered.", false);
        Frame(afterReports, after);
        check(afterReports.Result == ("Files recovered.", false), "Dock jobs (b): the dock's job started as a build ended shows how it ended");

        // Two of the dock's own: the first's ending, then the second running in its place.
        var both = new Service();
        var bothReports = new JobReports();
        both.Start();
        Frame(bothReports, both);
        both.End("Sent to Blender.", false);
        both.Start();
        Frame(bothReports, both);
        check(Running(bothReports, both), "Dock jobs (b): the dock's second job runs in the first's place");
        both.End("The send failed.", true);
        Frame(bothReports, both);
        check(bothReports.Result == ("The send failed.", true), "Dock jobs (b): the second job's own ending");
    }

    /// <summary>The dock's ending stays while a later job runs, and goes once that job ends (ruling 2026-11-27).</summary>
    private static void Lifetime(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        service.Start();
        Frame(reports, service);
        service.End("The send failed.", true);
        Frame(reports, service);
        service.Start(owned: true);
        Frame(reports, service);
        check(reports.Result == ("The send failed.", true) && !Running(reports, service), "Dock jobs: the dock's ending stays while a later save runs");
        service.End("Saved.", false);
        Frame(reports, service);
        check(reports.Result == null, "Dock jobs: the dock's ending goes once a later save ends");
    }

    /// <summary>A job that starts and ends between two frames (an undo refused at once) still shows how it ended.</summary>
    private static void Unseen(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        Frame(reports, service);
        service.Start();
        service.End("The cache folder isn't available.", true);
        Frame(reports, service);
        check(reports.Result == ("The cache folder isn't available.", true) && !Running(reports, service),
            "Dock jobs: a job that ran between two frames shows how it ended");
        // An owner's job never shows here, seen or not; its ending is newer news.
        service.Start(owned: true);
        service.End("Saved.", false);
        Frame(reports, service);
        check(reports.Result == null, "Dock jobs: an owner's job that ran between two frames isn't shown, and clears the dock's older ending");
    }

    /// <summary>The ending is written while the job's task still completes: the ending shows, the job no longer as running.</summary>
    private static void Lingering(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        service.Start();
        Frame(reports, service);
        service.End("Sent to Blender.", false);
        service.Lingers = true;
        Frame(reports, service);
        check(service.Busy && !Running(reports, service) && reports.Result == ("Sent to Blender.", false),
            "Dock jobs: an ending written before the job's task completes shows, the job not as running");
        service.Lingers = false;
        Frame(reports, service);
        check(reports.Result == ("Sent to Blender.", false) && !Running(reports, service), "Dock jobs: that ending stays once the task completes");
    }

    /// <summary>A character send's sample holds the service busy without a job of its own: its card reports it, the dock keeps its last ending.</summary>
    private static void CharacterSend(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        service.Start();
        Frame(reports, service);
        service.End("Sent to Blender.", false);
        Frame(reports, service);
        service.Sampling = true;
        Frame(reports, service);
        check(service.Busy && !Running(reports, service), "Dock jobs: a character send's sample isn't shown as the dock's job");
        service.Sampling = false;
        Frame(reports, service);
        check(reports.Result == ("Sent to Blender.", false), "Dock jobs: a character send keeps the dock's last ending");
    }

    /// <summary>
    /// An owner (<see cref="OwnedJobs"/>) takes only a job its own call started, or the one another caller starts for it right after its
    /// claim (an undo from the History tab that reaches its clip); a refused call or a claim never started takes none.
    /// </summary>
    private static void Owners(Action<bool, string> check)
    {
        var service = new Service();
        var reports = new JobReports();
        var row = new OwnedJobs();
        // The dock's send runs; the row's save is refused meanwhile (the service busy): the send stays the dock's.
        service.Start();
        Frame(reports, service, row.Owns);
        var refused = row.Took(service.Latest, (Guid?)null, service.Latest);
        check(refused == null && !row.Owns(service.Latest), "Dock jobs: an owner's refused call doesn't take the job running");
        service.End("Sent to Blender.", false);
        Frame(reports, service, row.Owns);
        check(reports.Result == ("Sent to Blender.", false), "Dock jobs: the job running during an owner's refused call reports in the dock");

        // The row's save starts: its job is the row's; the send's ending stays while it runs.
        var saved = row.Took(service.Latest, service.Start(), service.Latest);
        Frame(reports, service, row.Owns);
        check(row.Owns(saved) && !Running(reports, service) && reports.Result == ("Sent to Blender.", false),
            "Dock jobs: an owner's call that starts a job takes it");
        service.End("Saved.", false);
        Frame(reports, service, row.Owns);
        check(reports.Result == null, "Dock jobs: an owner's job ends in its own report, not the dock's");

        // Claimed for an undo whose start was refused: the claim lapses at the row's next poll, and a later send is the dock's.
        row.Claim(service.Latest);
        row.Settle(service.Latest);
        service.Start();
        Frame(reports, service, row.Owns);
        check(Running(reports, service), "Dock jobs: a claim whose job never started takes no later job");
        service.End("The send failed.", true);
        Frame(reports, service, row.Owns);

        // Claimed, and the undo starts: the row's before its next poll (another workspace's dock may ask first), and after it.
        row.Claim(service.Latest);
        var undo = service.Start();
        Frame(reports, service, row.Owns);
        check(!Running(reports, service) && row.Owns(undo), "Dock jobs: the job started after a claim is the owner's before it settles");
        row.Settle(service.Latest);
        service.End("Files recovered.", false);
        Frame(reports, service, row.Owns);
        check(row.Owns(undo) && reports.Result == null, "Dock jobs: the claimed job stays the owner's once settled");
    }

    /// <summary>A dock made after a job ended (the Timeline opened later) doesn't show that ending; a job running at its first poll is its own.</summary>
    private static void FirstPoll(Action<bool, string> check)
    {
        var service = new Service();
        service.Start();
        service.End("The rebake failed.", true);
        var reports = new JobReports();
        Frame(reports, service);
        check(reports.Result == null && !Running(reports, service), "Dock jobs: an ending from before the dock's first poll doesn't show");

        var running = new Service();
        running.Start();
        running.End("Sent to Blender.", false);
        running.Start();
        var late = new JobReports();
        Frame(late, running);
        check(Running(late, running), "Dock jobs: a job running at the dock's first poll shows as running");
        running.End("Files recovered.", false);
        Frame(late, running);
        check(late.Result == ("Files recovered.", false), "Dock jobs: a job running at the dock's first poll shows how it ended");
    }
}
