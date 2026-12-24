using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>
/// Build mode's builds: starts them, tracks the running one, and finishes it on the render thread:
/// once the worker is done, Penumbra is told about the mod here rather than from the worker, and
/// the result is kept for the Build stage to show.
///
/// A build writes the whole pack into "&lt;mod directory&gt;/&lt;mod name&gt;" as a plain Penumbra mod —
/// nothing of the pack is kept in the mod. A build makes a new mod: it writes into a folder that does not
/// exist yet, never into one that does. Only <see cref="BuildAgain"/> replaces a mod, the one the last build
/// of this session made, while nothing changed it since. A built mod is changed by opening it in Edit mode.
/// </summary>
internal sealed class BuildController
{
    private readonly StudioHost _host;
    private readonly PortSession _session;

    public BuildController(StudioHost host, PortSession session)
    {
        _host  = host;
        _session = session;
    }

    /// <summary>The build in progress, or null.</summary>
    public BuildJob? Running { get; private set; }

    /// <summary>The most recent finished build — one mod made from every item that was in the pack.</summary>
    public BuildReport? LastReport { get; private set; }

    public bool IsRunning => Running != null;

    private int _startRevision;

    /// <summary>Whether the modpack changed since the last build took its copy of it: those changes are not in the built mod.</summary>
    public bool DraftChangedSinceStart => _session.Revision != _startRevision;

    private Dictionary<uint, string> _layouts = new();

    /// <summary>Where a click on a row of <see cref="LastReport"/> goes (<see cref="BuildAdvice.TargetOf"/>); null for nowhere.</summary>
    public Target? TargetOf(BuildEntry entry) => BuildAdvice.TargetOf(entry, _session, _layouts);

    /// <summary>Raised on the render thread once per finished build, after <see cref="LastReport"/> is set.</summary>
    public event Action<BuildReport>? Finished;

    /// <summary>The folder name the pack builds into: its mod name, made safe for a folder.</summary>
    public string FolderName
        => PortSession.SanitizeFolderName(string.IsNullOrWhiteSpace(_session.ModName) ? _session.DefaultModName() : _session.ModName.Trim());

    /// <summary>The folder the pack builds into, or null while Penumbra's mod folder isn't known.</summary>
    private string? Folder
        => _host.PenumbraIpc.GetModDirectory() is { Length: > 0 } root ? Path.Combine(root, FolderName) : null;

    /// <summary>The mod the last build of this session made, and how it was then; no state when it couldn't be read.</summary>
    private (string Folder, BuiltModFolder? State)? _built;

    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(2);
    private readonly Stopwatch _sinceRead = new();
    private bool _unchanged;

    /// <summary>Whether the mod the last build made is as that build left it, so <see cref="BuildAgain"/> may replace it. Read from disk every couple of seconds.</summary>
    public bool BuiltUnchanged
    {
        get
        {
            if (_built?.State is not { } state)
                return false;
            if (!_sinceRead.IsRunning || _sinceRead.Elapsed >= ReadEvery)
            {
                _unchanged = state.Unchanged;
                _sinceRead.Restart();
            }
            return _unchanged;
        }
    }

    /// <summary>Whether a build can start now, and if not, why.</summary>
    public bool CanBuild(out string reason) => Blocked(out reason) == BuildBlock.None;

    /// <summary>What keeps a build from starting now, and the reason to show.</summary>
    public BuildBlock Blocked(out string reason)
    {
        var lacks = BuildAdvice.Lacks(_session);
        (var block, reason) = this switch
        {
            _ when Running != null                 => (BuildBlock.Running,      "A build is already running."),
            _ when lacks == BuildBlock.NoItems     => (BuildBlock.NoItems,      "Add an item, or name the mod to build it empty."),
            _ when lacks != BuildBlock.None        => (BuildBlock.NothingSetUp, BuildAdvice.NothingSetUp(_session.Items)),
            _ when !_host.PenumbraIpc.IsAvailable  => (BuildBlock.NoPenumbra,   "Penumbra isn't available, so the mod folder can't be found."),
            _ when _host.AnySyncRunning            => (BuildBlock.Saving,       "Wait for the current edit to finish saving to the mod."),
            _                                      => (BuildBlock.None,         string.Empty),
        };
        if (block != BuildBlock.None || Folder is not { } folder)
            return block;

        if (string.Equals(_built?.Folder, folder, StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder))
        {
            reason = "This mod is already built. Press \"Edit built mod\", or rename it to build a new one.";
            return BuildBlock.BuiltHere;
        }
        if (BuildTarget.Problem(folder) is { } problem)
        {
            reason = problem;
            return BuildBlock.NameTaken;
        }
        return BuildBlock.None;
    }

    public void Start()
    {
        if (CanBuild(out var reason))
            Run(null);
        else
            _session.Notify(reason, Severity.Warning);
    }

    /// <summary>
    /// Builds in place of the mod the last build made: after files failed, or once the set-up changed. Refused once
    /// that mod was changed since, or while its window is open. The mod stays as it is until the new one is finished.
    /// </summary>
    public void BuildAgain()
    {
        var block = Blocked(out var reason);
        if (block == BuildBlock.BuiltHere)
            reason = _built?.State is not { Unchanged: true } built ? "The built mod was changed since. Use another name to build a new one."
                   : _host.WhyNotReplace(built.Folder) ?? string.Empty;

        if (reason.Length > 0)
            _session.Notify(reason, Severity.Warning);
        else
            Run(block == BuildBlock.BuiltHere ? _built?.State : null);
    }

    private void Run(BuiltModFolder? replaces)
    {
        var modRoot = _host.PenumbraIpc.GetModDirectory();
        if (string.IsNullOrEmpty(modRoot))
        {
            _session.Notify("Penumbra did not return a mod folder.", Severity.Error);
            return;
        }

        // Save first, so a crash mid-build cannot lose the edits being built.
        _session.Flush();
        var request = _session.CreateBuildRequest(modRoot, replaces);
        _startRevision = _session.Revision;
        _layouts = _session.Items.ToDictionary(i => i.Key, BuildAdvice.Layout);
        Running = new BuildJob(request);
        _session.GoToStage(StageId.Build);
    }

    /// <summary>Opens the mod in the folder the pack would build into, in its own window.</summary>
    public void OpenFolderMod()
    {
        if (Folder is { } folder && !_host.OpenMod(folder, out var error))
            _session.Notify($"Could not open the mod: {error}", Severity.Error);
    }

    /// <summary>Gives the mod the next name no mod folder has: a step Undo takes back.</summary>
    public void UseFreeName()
    {
        if (_host.PenumbraIpc.GetModDirectory() is not { Length: > 0 } root)
            return;
        var name = string.IsNullOrWhiteSpace(_session.ModName) ? _session.DefaultModName() : _session.ModName;
        _session.ModName = BuildAdvice.FreeName(name, candidate => BuildTarget.Problem(Path.Combine(root, PortSession.SanitizeFolderName(candidate))) != null);
        _session.MarkDirty();
        _session.Notify($"Renamed the mod to {_session.ModName}.", Severity.Info);
    }

    public void Cancel() => Running?.Cancel();

    /// <summary>Drops the last build's report: the modpack it was built from is gone.</summary>
    public void ForgetReport()
    {
        LastReport = null;
        _built     = null;
    }

    /// <summary>Called once per frame from the render thread.</summary>
    public void Update()
    {
        var job = Running;
        if (job == null || !job.IsDone)
            return;

        Running = null;
        BuildReport report;
        if (job.Task.IsCompletedSuccessfully)
        {
            report = job.Task.Result;
        }
        else
        {
            var itemsSummary = job.Request.Items.Count switch
            {
                0 => "(no items)",
                1 => job.Request.Items[0].Subject.DisplayName,
                _ => $"{job.Request.Items.Count} items",
            };
            report = new BuildReport { ModName = job.Request.ModName, ModPath = job.Request.ModPath, ItemsSummary = itemsSummary };
            report.FatalError = job.Task.Exception?.GetBaseException().Message ?? "unknown error";
        }

        // The new mod is registered with Penumbra directly, so it shows up without the user having
        // to run a full mod-directory rediscovery.
        if (report.FatalError == null && !report.Cancelled)
        {
            var ipc = _host.PenumbraIpc;
            var result = ipc.ReloadMod(report.ModName);
            if (result == PenumbraApiEc.ModMissing)
                result = ipc.AddMod(report.ModName);
            report.AddModResult = result;

            // Read once Penumbra is done with it: it may save meta.json as it adds the mod.
            _built = (report.ModPath, BuiltModFolder.Of(report.ModPath));
            _sinceRead.Reset();

            // That folder is a mod of its own now, changed in Edit mode. The next build (under
            // another name, or in its place) makes another mod, with an id of its own.
            _session.ForgetModId();
        }

        LastReport = report;

        _session.Notify(report.Summary(), report.Succeeded ? Severity.Info : report.Failed > 0 || report.FatalError != null
            ? Severity.Error
            : Severity.Warning);

        Finished?.Invoke(report);
    }

    /// <summary>Whether a build is writing <paramref name="folder"/> right now.</summary>
    public bool IsWriting(string folder)
    {
        if (Running is not { } job)
            return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(job.Request.ModPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>Where a new mod may be written: only into a mod folder that does not exist yet.</summary>
internal static class BuildTarget
{
    /// <summary>
    /// Why a build may not write into <paramref name="folder"/>, or null when it may. A build only
    /// makes new mods, so any folder that is already there is refused, empty or not, whoever made it:
    /// a mod that exists is changed by opening it, never by building over it.
    /// </summary>
    public static string? Problem(string folder)
    {
        bool exists;
        try
        {
            exists = Directory.Exists(folder) || File.Exists(folder);
        }
        catch (Exception)
        {
            exists = true;
        }
        return exists
            ? $"{Path.GetFileName(folder)} is already in Penumbra. Open it from the library, or rename this mod in the Overview."
            : null;
    }
}
