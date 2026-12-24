using InstantEdit.Services;
using InstantEdit.Studio.Models;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// What is done to a whole mod, from its window, the library or a build's report: a copy beside it, a .pmp to share, deleting it, and
/// turning it on or off for the player. One runs at a time; its outcome shows in the mod's window, or in the library
/// (<see cref="Status"/>) when it has none, and what runs shows in both. Render thread, but for the work itself.
/// </summary>
internal sealed class ModJobs : IDisposable
{
    public const string BusyReason = "Wait until the current copy or export finishes.";

    private readonly StudioHost _host;
    private readonly CancellationTokenSource _stop = new();
    private Task<Action>? _running;
    private bool _writesFiles;
    private bool _deletes;
    private string _folder = string.Empty;
    private StatusMessage? _status;

    // What the running job does, and what stops it; null for one that has no line or can't be stopped.
    private string? _line;
    private CancellationTokenSource? _cancel;

    public ModJobs(StudioHost host) => _host = host;

    /// <summary>Turns a mod on or off in a collection and redraws the player; set by the plugin, null until then.</summary>
    public Func<string, bool, (Guid Id, string Name), Task<ExportResult>>? Turn { get; set; }

    /// <summary>What the last job on a mod without a window came to, until it has aged out; then the job that runs, for as long as it does.</summary>
    public StatusMessage? Status
        => _status is { } status && DateTime.UtcNow - status.At < TimeSpan.FromSeconds(10) ? status
         : _running != null && _line is { } line ? new StatusMessage(line, Severity.Info, DateTime.UtcNow) : null;

    /// <summary>What the job on the mod in <paramref name="folder"/> does, while it runs.</summary>
    public string? LineOf(string folder) => RunsOn(folder) ? _line : null;

    /// <summary>Whether the running job can still be stopped (<see cref="Cancel"/>): a copy or an export.</summary>
    public bool CanCancel => _cancel is { IsCancellationRequested: false };

    /// <summary>Stops the running copy or export; what it wrote so far goes.</summary>
    public void Cancel() => _cancel?.Cancel();

    /// <summary>Whether a job reads or copies the mod in <paramref name="folder"/>.</summary>
    public bool RunsOn(string folder) => _running != null && string.Equals(_folder, Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a job copies, exports or deletes the files of the mod in <paramref name="folder"/>, which must stay as they are until it is done.</summary>
    public bool Copies(string folder) => _writesFiles && RunsOn(folder);

    /// <summary>Whether the mod in <paramref name="folder"/> is being deleted.</summary>
    public bool Deletes(string folder) => _deletes && RunsOn(folder);

    /// <summary>Why the mod in <paramref name="folder"/> can't be copied or exported now, or null when it can.</summary>
    public string? WhyNotRead(string folder) => _running != null ? BusyReason : _host.CopyBlockFor(folder);

    /// <summary>As <see cref="WhyNotRead"/>, for a copy Penumbra has to add.</summary>
    public string? WhyNotDuplicate(string folder) => WhyNotRead(folder) ?? (_host.PenumbraIpc.IsAvailable ? null : "Penumbra is not available.");

    /// <summary>Why the mod can't be turned on or off here, or null when it can.</summary>
    public string? WhyNotTurn(string folder)
        => _running != null ? BusyReason
         : Turn == null || !_host.PenumbraIpc.IsAvailable ? "Penumbra is not available."
         : !ModLibrary.IsModFolder(folder, _host.PenumbraIpc.GetModDirectory(), Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)))
             ? "This folder is not in Penumbra's mod directory."
         : _host.Library.PlayerCollection() == null ? "Your character's collection is not known yet." : null;

    /// <summary>
    /// Copies the mod (as it is on disk, every change written) into a new folder beside it ("Name (copy)"), then has
    /// Penumbra add it and opens the copy in a window of its own. The original stays as it is.
    /// </summary>
    public void Duplicate(string folder)
    {
        if (Refused(folder, WhyNotDuplicate(folder)))
            return;
        var source = Path.TrimEndingDirectorySeparator(folder);
        var root = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(root))
        {
            Tell(folder, "The mod folder has no parent folder for the copy.", Severity.Error);
            return;
        }
        var target = Path.Combine(root, ModEditor.CopyFolderName(root, Path.GetFileName(source)));
        var name = Path.GetFileName(target);
        Start(folder, $"Copying the mod to {name}.", "The mod could not be copied", "Copy cancelled.", token =>
        {
            ModEditor.CopyMod(source, target, token);
            return () =>
            {
                var added = _host.PenumbraIpc.AddMod(name);
                _host.Library.MarkStale();
                if (!_host.OpenMod(target, out var error))
                    Tell(folder, $"Copied the mod to {name}, but the copy could not be opened: {error}", Severity.Warning);
                else if (added is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)
                    Tell(folder, $"Copied the mod to {name} and opened the copy. The original is unchanged.", Severity.Info);
                else
                    Tell(folder, $"Copied the mod to {name} and opened the copy. Penumbra did not detect it ({added}); rediscover mods.", Severity.Warning);
            };
        });
    }

    /// <summary>Why the mod in <paramref name="folder"/> can't be deleted now, or null when it can.</summary>
    public string? WhyNotDelete(string folder)
        => WhyNotRead(folder) ?? (!_host.PenumbraIpc.IsAvailable ? "Penumbra is not available."
            : !ModLibrary.IsModFolder(folder, _host.PenumbraIpc.GetModDirectory(), Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)))
                ? "This folder is not in Penumbra's mod directory." : null);

    /// <summary>Moves the mod's folder to the Recycle Bin, then has Penumbra drop the mod, which closes its window.</summary>
    public void Delete(string folder)
    {
        // Held until it is done: a save in between would write into a folder half gone.
        if (Refused(folder, WhyNotDelete(folder) ?? _host.HoldForRestore(folder, "Deleting")))
            return;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        Start(folder, $"Deleting {name}.", "The mod could not be deleted", async () =>
        {
            await RecycleBin.MoveAsync(folder).ConfigureAwait(false);
            return () =>
            {
                // The folder is gone, so nothing may write into it again, whatever Penumbra says.
                _host.OnModDeleted(Path.GetDirectoryName(_folder), name);
                var dropped = _host.PenumbraIpc.DeleteMod(name);
                _host.Library.MarkStale();
                if (dropped is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)
                    Tell(folder, $"Moved {name} to the Recycle Bin.", Severity.Info);
                else
                    Tell(folder, $"Moved {name} to the Recycle Bin, but Penumbra still lists it ({dropped}); rediscover mods.", Severity.Warning);
            };
        });
        _deletes = true;
    }

    /// <summary>Asks where to save the mod as a .pmp, then writes it there.</summary>
    public void AskExport(string folder, string modName)
    {
        if (Refused(folder, WhyNotRead(folder)))
            return;
        LocalWidgets.Dialogs.SaveFileDialog("Export as .pmp", PackExport.Extension,
            PackExport.FileName(modName, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))), PackExport.Extension,
            (ok, path) => { if (ok) Export(folder, path); });
    }

    private void Export(string folder, string path)
    {
        // Asked again: the mod can have changed while the dialog was open.
        if (Refused(folder, WhyNotRead(folder) ?? PackExport.Problem(folder, path)))
            return;
        Start(folder, $"Exporting to {Path.GetFileName(path)}.", "The mod could not be exported", "Export cancelled.", token =>
        {
            var (files, bytes) = PackExport.Write(folder, path, token);
            return () => Tell(folder, $"Exported {files} files to {path} ({bytes / 1048576.0:0.#} MB).", Severity.Info);
        });
    }

    /// <summary>Turns the mod on or off in the collection of the player's character.</summary>
    public void SetOn(string folder, bool on)
    {
        if (Refused(folder, WhyNotTurn(folder)) || Turn is not { } turn || _host.Library.PlayerCollection() is not { } collection)
            return;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        Start(folder, null, "Penumbra did not change the mod", async () =>
        {
            var result = await turn(name, on, collection).ConfigureAwait(false);
            return () =>
            {
                _host.Library.Scans.InvalidateUsage();
                _host.RefreshSettingsOf(folder);
                Tell(folder, result.Success ? $"Turned {(on ? "on" : "off")} in {collection.Name}." : result.Message, result.Success ? Severity.Info : Severity.Error);
            };
        });
    }

    /// <summary>A job that <see cref="Cancel"/> can stop, said as <paramref name="cancelled"/> then.</summary>
    internal void Start(string folder, string starting, string failed, string cancelled, Func<CancellationToken, Action> work)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Start(folder, starting, failed, () => Task.Run(() => work(cancel.Token), cancel.Token), cancelled);
        _cancel = cancel;
    }

    /// <param name="work">Runs off the render thread; what it returns runs on it.</param>
    private void Start(string folder, string? starting, string failed, Func<Task<Action>> work, string? cancelled = null)
    {
        _host.FlushEditorFor(folder);
        _folder = Path.TrimEndingDirectorySeparator(folder);
        if (starting != null)
            Tell(folder, starting, Severity.Info);
        _line = starting;
        _writesFiles = starting != null;
        _running = Guarded();

        async Task<Action> Guarded()
        {
            try { return await work().ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return () =>
                {
                    if (cancelled != null)
                        Tell(folder, cancelled, Severity.Info);
                };
            }
            catch (Exception ex)
            {
                StudioServices.Log.Warning(ex, "[Studio] {0}: {1}", failed, folder);
                return () => Tell(folder, $"{failed}: {ex.Message}", Severity.Error);
            }
        }
    }

    /// <summary>Finishes the job that is done. Once per frame, on the render thread.</summary>
    public void Update()
    {
        if (_running is not { IsCompleted: true } done)
            return;
        _running = null;
        _cancel?.Dispose();
        _cancel = null;
        var deleted = _deletes ? _folder : null;
        _deletes = false;
        try
        {
            if (done.IsCompletedSuccessfully)
                done.Result();
        }
        finally
        {
            if (deleted != null)
                _host.ReleaseRestoreHold(deleted);
        }
    }

    private bool Refused(string folder, string? why)
    {
        if (why != null)
            Tell(folder, why, Severity.Warning);
        return why != null;
    }

    private void Tell(string folder, string text, Severity severity)
    {
        if (!_host.NotifyIn(folder, text, severity))
            _status = new StatusMessage(text, severity, DateTime.UtcNow);
    }

    /// <summary>Stops a copy or an export; what it wrote so far goes.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        // Turning a mod on waits for the framework thread this may run on, so only the file work is given a moment.
        if (_writesFiles)
            _running?.Wait(TimeSpan.FromSeconds(5));
    }
}
