using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// One mod open in a mod window, and everything that works on it: the session the views edit, the
/// sync that writes their changes into the mod, the resource graph built from its files, how the
/// player has it set in Penumbra, and a watch on its folder for changes made elsewhere.
///
/// Closing it lets go of the mod at once. Changes not yet written are still written afterwards:
/// the host keeps updating a closed editor until its sync has nothing left (<see cref="Finished"/>).
/// </summary>
internal sealed class ModEditor : IDisposable
{
    /// <summary>How long the mod's folder must be quiet before changes in it are read.</summary>
    private static readonly TimeSpan WatchQuiet = TimeSpan.FromMilliseconds(400);

    /// <summary>How often the mod's files are looked at when its folder cannot be watched.</summary>
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(5);

    private readonly ModFolderWatcher _watcher = new();
    private DateTime _nextPoll;

    private Task<(IReadOnlyList<string> Written, BackupOperation? Backup)>? _pasting;
    private PastePlan? _pastePlan;

    private Task<(IReadOnlyList<string> Written, BackupOperation Backup)>? _moving;
    private MovePlan? _movePlan;
    private MergePlan? _mergePlan;
    private bool _moveReplaces;

    private Task<ReplaceDone>? _replacing;
    private CancellationTokenSource? _replaceCancel;
    /// <summary>The copy running in <see cref="_replacing"/> is one of the mod's own files (<see cref="MakeUnique"/>).</summary>
    private bool _replacingUnique;

    /// <summary>Why nothing else may change the mod's files while a local file is copied in.</summary>
    public const string ReplacingReason = "A file is being copied into the mod.";

    /// <summary>Why nothing else may change the mod's files while a move runs (see <see cref="Move"/>).</summary>
    public const string MovingReason = "A move is in progress.";

    /// <summary>Why something waits for a paste into the mod.</summary>
    public const string PastingReason = "A paste is in progress.";

    public StudioHost Host { get; }
    public ModSession Session { get; }
    public ModSync Sync { get; }
    public ResourceGraphService Graphs { get; }

    /// <summary>The Check view's check of the mod, its report and the repairs and clean-up started from it.</summary>
    public InstantEdit.Studio.Services.Check.CheckSession Check { get; } = new();

    /// <summary>How the mod is set for the player in Penumbra (enabled, which options).</summary>
    public ActiveSettings Settings { get; }

    /// <summary>The mod, as it was opened; it stays the same object when Penumbra renames its folder.</summary>
    public ModProject Project { get; }

    private ModEditor(StudioHost host, ModProject project)
    {
        Host     = host;
        Project  = project;
        Session  = new ModSession(this);
        Sync     = new ModSync(this, Session);
        Graphs   = new ResourceGraphService(host);
        Settings = new ActiveSettings(host.PenumbraIpc);
        project.IsOn = Settings.IsOn;

        _watcher.Watch(project.FolderPath);
        Session.Attach(project);
        Session.Focus(new Target(TargetKind.Project));   // opens on the overview

        if (project.SidecarError != null)
            Session.Notify($"Could not read this mod's {StudioProject.FileName} ({project.SidecarError}). It will stay unchanged until you make an edit here.", Severity.Warning);
        else if (project.NotCopied.Count > 0)
            Session.Notify($"Not copied into the mod; pick again: {string.Join(", ", project.NotCopied)}", Severity.Warning);
    }

    /// <summary>Opens a mod folder. Null, with the reason, when it is not a mod that can be read.</summary>
    public static ModEditor? TryOpen(StudioHost host, string folder, out string error)
    {
        error = string.Empty;
        if (!Directory.Exists(folder))
        {
            error = "That folder does not exist.";
            return null;
        }
        if (!File.Exists(Path.Combine(folder, PenumbraModMeta.FileName)) && !LegacyMetaReader.HasLegacyLayout(folder, null))
        {
            error = "That folder is not a Penumbra mod (it has no meta.json).";
            return null;
        }

        try
        {
            return new ModEditor(host, ModProject.Load(folder));
        }
        catch (Exception ex)
        {
            error = $"Could not read meta.json: {ex.Message}";
            StudioServices.Log.Warning(ex, "[Studio] Could not open {0}", folder);
            return null;
        }
    }

    /// <summary>Whether the mod is still open here (not closed, and not deleted in Penumbra).</summary>
    public bool IsOpen => Session.Project != null;

    /// <summary>Closed, with nothing left to write into the mod (a repair or clean-up included): the host can let go of it.</summary>
    public bool Finished => !IsOpen && !Sync.Busy && _pasting == null && _moving == null && _replacing == null && !Check.Busy;

    /// <summary>The mod's name, or its folder's when it has none.</summary>
    public string Name => string.IsNullOrWhiteSpace(Project.Meta.Name) ? Project.FolderName : Project.Meta.Name;

    // ─────────────────────────────────────────────────────────────────────────
    // Per-frame
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Called once per frame on the render thread, whether its window is drawn or not.</summary>
    public void Update()
    {
        var open = Session.Project;
        Settings.Update(open);
        Session.SettleMoveStatus();
        FollowFolder();
        FinishPaste();
        FinishMove();
        FinishReplace();

        // meta.json written from here (the mod's name or description edited): let Penumbra read it again.
        if (open != null && open.TakeMetaWritten() && Host.PenumbraIpc.IsAvailable)
            Host.PenumbraIpc.ReloadMod(open.FolderName);
        if (open != null && open.TakeRedraw() && Host.PenumbraIpc.IsAvailable)
            Host.RedrawPlayer();

        Sync.Update();
        Check.Update();
        Check.Watch(open);
        Graphs.Update(Session);
        Session.Graph = Graphs.Current;
        if (!IsCopied)
            Session.FlushIfDue();
    }

    /// <summary>
    /// Reads the mod again when its folder changed (in Penumbra's editor, in Explorer, or by an
    /// update from here), so what is shown is the mod as it is on disk. Penumbra already knows about
    /// changes it made itself, so it is not asked to read the mod again for these.
    /// </summary>
    private void FollowFolder()
    {
        if (Session.Project is not { } project)
            return;

        if (_watcher.TakeChanges(WatchQuiet, out var meta, out _))
        {
            if (meta)
                project.RefreshFromDisk();
            Graphs.Refresh();
        }
        else if (_watcher.Failed && DateTime.UtcNow >= _nextPoll)
        {
            _nextPoll = DateTime.UtcNow + PollEvery;
            // A watcher that stopped (a network share dropped, say) is started again when it can be;
            // until then the files are looked at on this timer.
            _watcher.Watch(project.FolderPath);
            Graphs.Refresh();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Closing, and Penumbra's events
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Writes pending edits now.</summary>
    public void Flush() => Session.Flush();

    /// <summary>Closes the mod here, writing what is pending (the sync finishes it after the window is gone).</summary>
    public void Close()
    {
        Session.Detach();
        _watcher.Stop();
    }

    /// <summary>Penumbra deleted the mod: closed here, writing nothing more into it.</summary>
    public void OnDeleted()
    {
        var name = Project.FolderName;
        Session.Detach(flush: false);
        _watcher.Stop();
        StudioServices.Log.Information("[Studio] {0} was deleted in Penumbra, so its window was closed.", name);
    }

    /// <summary>Penumbra renamed the mod's folder to <paramref name="to"/>.</summary>
    public void OnMoved(string to)
    {
        var parent = Path.GetDirectoryName(Project.FolderPath.TrimEnd(Path.DirectorySeparatorChar)) ?? string.Empty;
        using (Session.NoStep())
            Project.Relocate(Path.Combine(parent, to));
        _watcher.Watch(Project.FolderPath);
        Host.Configuration.TouchRecent(Project.FolderPath);
        Host.Configuration.Save();
        Session.Notify($"Penumbra renamed the mod's folder to {to}.", Severity.Info);
    }

    public void Dispose()
    {
        // A repair or clean-up under way is given a moment to finish what it changed (and record it in the backups).
        Check.Cancel();
        Check.WaitForOperation(TimeSpan.FromSeconds(5));
        // A paste's files that meta.json never got to point at are taken out again.
        if (_pasting != null)
        {
            try
            {
                _pasting.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // It deleted what it wrote.
            }
            if (_pasting.IsCompletedSuccessfully)
                ModPaste.Delete(_pasting.Result.Written);
        }
        // So are a move's copies; its backup is never recorded.
        if (_moving != null)
        {
            try
            {
                _moving.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // It deleted what it wrote.
            }
            if (_moving.IsCompletedSuccessfully)
                ModPaste.Delete(_moving.Result.Written);
        }
        // A file replaced in place already has its backup; an added one that meta.json never got to point at is taken out again.
        if (_replacing != null)
        {
            // Stopped first: Penumbra's encode waits for the framework thread this may run on, and a copy
            // that runs on past the wait writes nothing into the mod once cancelled.
            _replaceCancel?.Cancel();
            try
            {
                _replacing.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Nothing was written, or cancelled: it took out what it wrote.
            }
            if (_replacing.IsCompletedSuccessfully && _replacing.Result.Target.Adds)
                ModPaste.Delete(new[] { _replacing.Result.FullPath });
            _replacing = null;
        }
        Sync.Dispose();
        Graphs.Dispose();
        _watcher.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Copying the mod
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Whether a local file is being copied into the mod (see <see cref="ReplaceFile"/>).</summary>
    public bool IsReplacing => _replacing != null;

    /// <summary>Whether the mod is being copied or exported (see <see cref="ModJobs"/>): nothing changes its files meanwhile, or the copy would mix old and new ones.</summary>
    public bool IsCopied => Host?.Jobs?.Copies(Project.FolderPath) == true;

    /// <summary>
    /// Why the mod's entries stay as they are just now: a move, a file or a paste is on its way into the mod, worked out from them, or
    /// the mod is being copied. Null when nothing is. No update of the mod starts meanwhile either.
    /// </summary>
    public string? EntriesBlock
        => _moving != null    ? MovingReason
         : _replacing != null ? ReplacingReason
         : _pasting != null   ? PastingReason
         : IsCopied           ? ModJobs.BusyReason
         : null;

    /// <summary>
    /// Why a restore from the save history must wait: a repair or clean-up, update, copy, paste, move or replace still runs on the mod. Null when
    /// none does. A check only reads the mod (one runs after each restore), so it doesn't stop the next one.
    /// </summary>
    public string? RestoreBlock()
        => Check.OperationLabel != null ? "Wait until the current change finishes."
         : Sync.Busy                    ? Services.Check.RepairApplier.BusyReason
         : _replacing != null           ? ReplacingReason
         : _moving != null              ? MovingReason
         : Host.Jobs?.RunsOn(Project.FolderPath) == true ? ModJobs.BusyReason
         : _pasting != null             ? PastingReason
         : null;

    /// <summary>Why the mod can't be copied or exported now: something is on its way into it. Null when nothing is (see <see cref="ModJobs"/>).</summary>
    public string? CopyBlock()
        => !IsOpen    ? "The mod is closed."
         : Sync.Busy  ? "Wait until your changes finish saving to the mod."
         : Check.OperationLabel != null ? "Wait for the repair or clean-up to finish."
         : EntriesBlock;

    /// <summary>
    /// Copies a mod folder (leaving out half-written files and the meta.json backup), and makes the
    /// copy a mod of its own: a new id and a name that tells it apart. One that fails or is cancelled is deleted again.
    /// </summary>
    internal static void CopyMod(string source, string target, CancellationToken token = default)
    {
        if (Directory.Exists(target))
            throw new IOException($"{Path.GetFileName(target)} already exists.");

        try
        {
            foreach (var rel in PackExport.Files(source, backups: true))
            {
                token.ThrowIfCancellationRequested();
                var dest = Path.Combine(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(source, rel), dest);
            }
            token.ThrowIfCancellationRequested();

            var meta = PenumbraModMeta.Load(target);
            meta.Identifier = Guid.NewGuid();
            meta.Name = $"{(string.IsNullOrWhiteSpace(meta.Name) ? Path.GetFileName(source) : meta.Name)} (copy)";
            meta.Save(target, backupFirst: false);

            // Replacements of the user's own go with the copy, which needs no backup of its meta.json
            // (the original keeps its own). A mod without any stays without a sidecar.
            StudioProject? sidecar;
            try
            {
                sidecar = StudioProjectStore.Load(target);
            }
            catch (Exception)
            {
                sidecar = null;
            }
            if (sidecar != null)
            {
                // The copy names its own files under its own folder, and takes nothing from the original's
                // file of local paths an older version kept: that one stays the original's.
                OldLocalSources.Restore(sidecar);
                SourceLinks.Rebase(sidecar, source, target);
                sidecar.LocalId = null;
                sidecar.CreatedHere = true;
                StudioProjectStore.Save(target, sidecar);
            }
        }
        catch (Exception)
        {
            try
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
            }
            catch (Exception)
            {
                // Left behind half-copied; Penumbra does not know it, and it can be deleted by hand.
            }
            throw;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Copying out of the mod, pasting into it
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Whether files, options or groups can be copied out of the mod now (every change written into it), and if not, why.</summary>
    public bool CanCopy(out string reason)
    {
        reason = !IsOpen     ? "The mod is closed."
               : Sync.Busy   ? "Wait until your changes finish saving to the mod."
               : Check.Busy  ? "Wait for the repair or clean-up to finish."
               : string.Empty;
        return reason.Length == 0;
    }

    /// <summary>Whether a copy can be pasted into the mod now, and if not, why.</summary>
    public bool CanPaste(out string reason)
    {
        reason = !IsOpen                       ? "The mod is closed."
               : EntriesBlock is { } entries   ? entries
               : Sync.Busy                     ? "Wait until your changes finish saving to the mod."
               : Check.Busy                    ? "Wait for the repair or clean-up to finish."
               : string.Empty;
        return reason.Length == 0;
    }

    /// <summary>
    /// Pastes <paramref name="plan"/> (see <see cref="ModPaste.Plan"/>): its files are copied into the
    /// mod folder on a worker, then meta.json is pointed at them in one write, kept in a backup before it.
    /// </summary>
    public void Paste(PastePlan plan)
    {
        if (!CanPaste(out var reason))
        {
            Session.Notify(reason, Severity.Warning);
            return;
        }
        var folder = Project.FolderPath;
        var host = Host;
        _pastePlan = plan;
        _pasting = Task.Run(() =>
        {
            BackupOperation? backup = null;
            var cacheRoot = BackupFolder.TryResolve(() => host.CacheRoot, out var problem);
            // A paste that replaces nothing goes in without a backup when there can be none: only its undo is lost.
            if (cacheRoot == null && plan.Replaced.Count > 0)
                throw new IOException(problem);
            if (cacheRoot != null)
            {
                // meta.json is kept right before it is written (ModSession.ApplyPaste), so an edit made while the files copy is in it.
                backup = host.Backups.Begin(folder, ModBackupStore.IdOf(folder), $"{plan.Verb} {plan.Clip.Name}", cacheRoot);
                return backup.OrEnd(() =>
                {
                    foreach (var file in plan.Files)
                        backup.Keep(file.RelPath);   // not there yet: undoing the paste deletes it
                    return (ModPaste.Write(folder, plan), backup);
                });
            }
            return (ModPaste.Write(folder, plan), backup);
        });
        Session.Notify(plan.Files.Count > 0 ? $"Copying {plan.Files.Count} file(s) into the mod." : $"Pasting {plan.Clip.Name}.", Severity.Info);
    }

    private void FinishPaste()
    {
        if (_pasting is not { IsCompleted: true } pasting || _pastePlan is not { } plan)
            return;

        _pasting = null;
        _pastePlan = null;
        if (!pasting.IsCompletedSuccessfully)
        {
            Session.Notify($"Nothing was pasted: {pasting.Exception?.GetBaseException().Message}", Severity.Error);
            return;
        }
        // Closed meanwhile, or meta.json can't take it: the copied files are deleted again, the backup isn't recorded.
        Session.ApplyPaste(plan, pasting.Result.Written, pasting.Result.Backup);
    }

    /// <summary>
    /// Whether something can be moved between the mod's options now, and if not, why: as for a paste
    /// (an update of the open mod, <see cref="ModSync.WritingOpenMod"/>, counts as <see cref="ModSync.Busy"/>).
    /// </summary>
    public bool CanMove(out string reason) => CanPaste(out reason);

    /// <summary>Puts options at a place of a group (see <see cref="ModSession.PlaceOptions"/>); see <see cref="MoveOption"/>.</summary>
    public void PlaceOptions(IReadOnlyList<OptionRef> options, string groupId, int at) => Reorder(() => Session.PlaceOptions(options, groupId, at));

    /// <summary>Moves an option up or down in its group (see <see cref="ModSession.MoveOption"/>); the picks in Penumbra stay on the same options.</summary>
    public void MoveOption(OptionRef option, int delta) => Reorder(() => Session.MoveOption(option, delta));

    /// <summary>Moves an option of a combining or IMC group (see <see cref="ModSession.MoveChoice"/>); see <see cref="MoveOption"/>.</summary>
    public void MoveChoice(string groupId, int index, int delta) => Reorder(() => Session.MoveChoice(groupId, index, delta));

    /// <summary>Moves a group up or down among the mod's groups; see <see cref="MoveOption"/>.</summary>
    public void MoveGroup(string groupId, int delta) => Reorder(() => Session.MoveGroup(groupId, delta));

    /// <summary>Lets an option's files apply over another's (see <see cref="ModSession.LetWin"/>); see <see cref="MoveOption"/>.</summary>
    public void LetWin(OptionRef mine, OptionRef over) => Reorder(() => Session.LetWin(mine, over));

    /// <summary>Makes a Single group Multi or the other way round (see <see cref="ModSession.SetGroupType"/>); the picks in Penumbra stay on the same options.</summary>
    public void SetGroupType(string groupId, ModGroupType type) => Reorder(() => Session.SetGroupType(groupId, type));

    private void Reorder(Func<bool> move)
    {
        if (!CanMove(out var reason))
        {
            Session.Notify(reason, Severity.Warning);
            return;
        }
        if (!move() || Session.Project is not { } project)
            return;

        // Penumbra keeps a collection's picks by position: read again here, once, with the picks put back by name.
        if (Host.PenumbraIpc.IsAvailable && project.TakeMetaWritten())
            Host.PenumbraIpc.ReloadModKeepingPicks(project.FolderName);
        Settings.Refresh();
    }

    /// <summary>
    /// Moves what <paramref name="plan"/> takes into its target (see <see cref="OptionMove.Plan"/>): on a
    /// worker, meta.json and the files the move leaves behind go into a backup and the files it copies are
    /// written; then meta.json and the set-ups here follow in one write (see <see cref="ModSession.ApplyMove"/>).
    /// <paramref name="replaceClashes"/>: the user said the moved entries replace what is in the way.
    /// </summary>
    public void Move(MovePlan plan, bool replaceClashes)
    {
        if (!CanMove(out var reason))
        {
            Session.Notify(reason, Severity.Warning);
            return;
        }
        var folder = Project.FolderPath;
        var host = Host;
        var keep = ModSession.MoveLeftBehind(Project.Meta, plan);
        _movePlan = plan;
        _moveReplaces = replaceClashes;
        _moving = Task.Run(() =>
        {
            var cacheRoot = BackupFolder.TryResolve(() => host.CacheRoot, out var problem) ?? throw new IOException(problem);
            var backup = host.Backups.Begin(folder, ModBackupStore.IdOf(folder), $"Moved {plan.Name}", cacheRoot);
            return backup.OrEnd(() =>
            {
                backup.KeepMeta();
                foreach (var rel in keep)
                    backup.Keep(rel);
                return (OptionMove.Write(folder, plan), backup);
            });
        });
        Session.Notify($"Moving {plan.Name}.", Severity.Info);
    }

    /// <summary>
    /// Merges a group into another (see <see cref="GroupMerge.Plan"/>), as <see cref="Move"/> moves one
    /// option: on a worker, meta.json and the files the merge leaves behind go into one backup and the
    /// files it copies are written; then meta.json and the set-ups here follow in one write (see
    /// <see cref="ModSession.ApplyMerge"/>).
    /// </summary>
    public void Merge(MergePlan plan, bool replaceClashes)
    {
        if (!CanMove(out var reason))
        {
            Session.Notify(reason, Severity.Warning);
            return;
        }
        var folder = Project.FolderPath;
        var host = Host;
        var keep = plan.LeftBehind;
        _mergePlan = plan;
        _moveReplaces = replaceClashes;
        _moving = Task.Run(() =>
        {
            var cacheRoot = BackupFolder.TryResolve(() => host.CacheRoot, out var problem) ?? throw new IOException(problem);
            var backup = host.Backups.Begin(folder, ModBackupStore.IdOf(folder), $"Merged {plan.FromName} into {plan.IntoName}", cacheRoot);
            return backup.OrEnd(() =>
            {
                backup.KeepMeta();
                foreach (var rel in keep)
                    backup.Keep(rel);
                return (GroupMerge.Write(folder, plan), backup);
            });
        });
        Session.Notify($"Merging {plan.FromName} into {plan.IntoName}.", Severity.Info);
    }

    private void FinishMove()
    {
        // An update under way finishes first: it writes by the options' addresses before the move.
        if (_moving is not { IsCompleted: true } moving || (_movePlan == null && _mergePlan == null) || Sync.Running != null)
            return;

        var plan = _movePlan;
        var merge = _mergePlan;
        _moving = null;
        _movePlan = null;
        _mergePlan = null;
        if (!moving.IsCompletedSuccessfully)
        {
            Session.Notify($"Nothing was {(merge != null ? "merged" : "moved")}: {moving.Exception?.GetBaseException().Message}", Severity.Error);
            return;
        }
        // Closed meanwhile, or meta.json can't take it: the copied files are deleted again, the backup isn't recorded.
        if (merge != null)
            Session.ApplyMerge(merge, _moveReplaces, moving.Result.Written, moving.Result.Backup);
        else if (plan != null)
            Session.ApplyMove(plan, _moveReplaces, moving.Result.Written, moving.Result.Backup);
    }

    /// <summary>
    /// Copies <paramref name="source"/> into the mod once (see <see cref="ModFileReplace"/>): over the
    /// file the option has at <paramref name="gamePath"/>, or as a new file with an entry. The mod's
    /// file goes into its backups first. False when the file there is one a set-up here makes: that
    /// is replaced as a set-up instead. <paramref name="vanilla"/>: the game's own file shows there,
    /// which a texture many materials share refuses (see <see cref="ModFileReplace.Block"/>).
    /// </summary>
    public bool ReplaceFile(string gamePath, OptionRef option, string source, bool vanilla)
    {
        if (Session.Project is not { } project)
            return false;
        if (ModFileReplace.Block(gamePath, vanilla) is { Length: > 0 } blocked)
        {
            Session.Notify(blocked, Severity.Warning);
            return true;
        }
        var record = Session.FindReplacement(gamePath, option);
        var folder = project.FolderPath;
        var inUse = project.RelKeysInUse(readDisk: true);
        var target = ModFileReplace.Target(project.Meta, project.Sidecar.Ledger, record, option, gamePath,
            rel => inUse.Contains(PathNormalizer.RelKey(rel)) || File.Exists(PathNormalizer.ToDiskPath(folder, rel)));
        if (target == null)
            return false;

        StartReplace(folder, gamePath, option, null, source, target);
        return true;
    }

    /// <summary>
    /// <see cref="ReplaceFile(string, OptionRef, string, bool)"/> for a file several options have at
    /// <paramref name="gamePath"/> (one node of a group's view): copied in once for all of them (see
    /// <see cref="ModFileReplace.SharedTarget"/>). Never a set-up: an option that has one there is named instead.
    /// </summary>
    public void ReplaceFile(string gamePath, IReadOnlyList<OptionRef> options, string source)
    {
        if (Session.Project is not { } project || options.Count == 0)
            return;
        if (ModFileReplace.Block(gamePath, vanilla: false) is { Length: > 0 } blocked)
        {
            Session.Notify(blocked, Severity.Warning);
            return;
        }
        var folder = project.FolderPath;
        var inUse = project.RelKeysInUse(readDisk: true);
        var target = ModFileReplace.SharedTarget(project.Meta, project.Sidecar.Ledger, option => Session.FindReplacement(gamePath, option), options, gamePath,
            rel => inUse.Contains(PathNormalizer.RelKey(rel)) || File.Exists(PathNormalizer.ToDiskPath(folder, rel)), out var odd);
        if (target == null)
        {
            Session.Notify($"Open {project.Meta.OptionLabel(odd ?? options[0])} to replace it there.", Severity.Warning);
            return;
        }
        StartReplace(folder, gamePath, options[0], options, source, target);
    }

    /// <summary>
    /// Copies <paramref name="source"/> over the mod's file <paramref name="relPath"/>, for every entry using it (a node of the
    /// Files view, see <see cref="ModFileReplace.FileTarget"/>). An option that has a set-up there is named instead.
    /// </summary>
    public void ReplaceFileEverywhere(string relPath, string source)
    {
        if (Session.Project is not { } project)
            return;
        var target = ModFileReplace.FileTarget(project.Meta, project.Sidecar.Ledger, Session.FindReplacement, relPath, out var entries, out var odd);
        if (target == null)
        {
            Session.Notify(odd is { } option ? $"Open {project.Meta.OptionLabel(option)} to replace it there." : "No option uses this file.", Severity.Warning);
            return;
        }
        // The entry whose path needs a redraw stands for all of them.
        int first = Math.Max(0, entries.ToList().FindIndex(entry => Models.Resources.ResourceKinds.NeedsRedraw(entry.GamePath)));
        StartReplace(project.FolderPath, entries[first].GamePath, entries[first].Option, null, source, target);
    }

    /// <summary>
    /// Starts the copy of <paramref name="source"/> into the mod off the render thread, unless another change of the
    /// mod still runs (said then). <paramref name="options"/>: every option the file is for, when it is for several.
    /// </summary>
    private void StartReplace(string folder, string gamePath, OptionRef option, IReadOnlyList<OptionRef>? options, string source, ReplaceTarget target)
    {
        var reason = ReplaceBusy;
        if (reason.Length > 0)
        {
            Session.Notify(reason, Severity.Warning);
            return;
        }

        var host = Host;
        InstantEdit.Services.TextureCompression.TexConvert? check = host.PenumbraTextures.Available ? host.PenumbraTextures.ConvertChecked : null;
        _replaceCancel = new CancellationTokenSource();
        var token = _replaceCancel.Token;
        _replacingUnique = false;
        _replacing = Task.Run(() =>
        {
            var content = ModFileReplace.Make(source, gamePath, check, token);
            token.ThrowIfCancellationRequested();
            var cacheRoot = BackupFolder.TryResolve(() => host.CacheRoot, out var problem) ?? throw new IOException(problem);
            var backup = host.Backups.Begin(folder, ModBackupStore.IdOf(folder), ModFileReplace.BackupLabel(gamePath), cacheRoot);
            return backup.OrEnd(() => new ReplaceDone(gamePath, option, source, target, ModFileReplace.Write(folder, target, content, backup, token), backup, Options: options));
        }, token);
        Session.Notify($"Copying {Path.GetFileName(source)} into the mod.", Severity.Info);
    }

    /// <summary>Why no file can be copied into the mod just now, or empty: another change of the mod still runs.</summary>
    public string ReplaceBusy
        => _pasting != null || _moving != null || _replacing != null ? ReplacingReason
         : IsCopied   ? ModJobs.BusyReason
         : Sync.Busy  ? "Wait until your changes finish saving to the mod."
         : Check.Busy ? "Wait for the repair or clean-up to finish."
         : string.Empty;

    /// <summary>
    /// Why <paramref name="option"/> can't get its own copy of the mod's file <paramref name="source"/> at
    /// <paramref name="gamePath"/> (see <see cref="MakeUnique"/>), or null. Says nothing of a change that
    /// still runs (<see cref="ReplaceBusy"/>).
    /// </summary>
    public string? UniqueBlock(string gamePath, OptionRef option, string source)
    {
        if (Session.Project is not { } project)
            return null;
        ModFileReplace.UniqueTarget(project.Meta, project.Sidecar.Ledger, Session.FindReplacement(gamePath, option), option, gamePath,
            File.Exists(source), _ => false, out var block);
        return block.Length > 0 ? block : null;
    }

    /// <summary>
    /// Gives <paramref name="option"/> its own copy of <paramref name="source"/>, a file of the mod, at
    /// <paramref name="gamePath"/> (Make unique): a new file with an entry of its own, so the file the
    /// option only used, or shared with another, stays as it is. meta.json goes into the mod's backups
    /// first. False, with the reason shown, when nothing was started.
    /// </summary>
    public bool MakeUnique(string gamePath, OptionRef option, string source)
    {
        if (Session.Project is not { } project)
            return false;
        var folder = project.FolderPath;
        HashSet<string>? inUse = null;
        var target = ModFileReplace.UniqueTarget(project.Meta, project.Sidecar.Ledger, Session.FindReplacement(gamePath, option), option, gamePath,
            File.Exists(source),
            rel => (inUse ??= project.RelKeysInUse(readDisk: true)).Contains(PathNormalizer.RelKey(rel)) || File.Exists(PathNormalizer.ToDiskPath(folder, rel)),
            out var block);
        if (block.Length == 0)
            block = ReplaceBusy;
        if (target == null || block.Length > 0)
        {
            Session.Notify(block, Severity.Warning);
            return false;
        }

        var host = Host;
        _replaceCancel = new CancellationTokenSource();
        var token = _replaceCancel.Token;
        _replacingUnique = true;
        _replacing = Task.Run(() => ModFileReplace.CopyUnique(folder, gamePath, option, source, target, () =>
        {
            var cacheRoot = BackupFolder.TryResolve(() => host.CacheRoot, out var problem) ?? throw new IOException(problem);
            return host.Backups.Begin(folder, ModBackupStore.IdOf(folder), ModFileReplace.BackupLabel(gamePath), cacheRoot);
        }, token), token);
        return true;
    }

    private void FinishReplace()
    {
        if (_replacing is not { IsCompleted: true } replacing)
            return;

        _replacing = null;
        _replaceCancel?.Dispose();
        _replaceCancel = null;
        if (!replacing.IsCompletedSuccessfully)
        {
            Session.Notify($"Nothing was {(_replacingUnique ? "copied" : "replaced")}: {replacing.Exception?.GetBaseException().Message}", Severity.Error);
            return;
        }
        var done = replacing.Result;
        if (!ModFileReplace.ReloadsMod(Session.ApplyReplace(done), IsOpen, done.Target.Adds))
            return;

        Graphs.Refresh();
        if (Host.PenumbraIpc.IsAvailable)
        {
            Project.TakeMetaWritten();   // reloaded here, once
            Host.PenumbraIpc.ReloadMod(Project.FolderName);
            // Also for a copy of the mod's own file: one made from a copy that was not in use changes what loads.
            if (Models.Resources.ResourceKinds.NeedsRedraw(done.GamePath))
                Project.OweRedraw();   // with this frame's Update, once
        }
    }

    /// <summary>
    /// Saves an item effect change into <paramref name="option"/> (see <see cref="ModSession.AddItemEffect"/>), with meta.json kept in
    /// the backups, and reloads the mod in Penumbra. Null, with <paramref name="error"/> saying why, when nothing was written.
    /// </summary>
    public IReadOnlyList<ModHandoffCopiedFile>? SaveItemEffect(OptionRef option, global::InstantEdit.Services.ItemEffects.ItemEffectSave save,
        out string error)
    {
        BackupOperation backup;
        try
        {
            var cacheRoot = BackupFolder.TryResolve(() => Host.CacheRoot, out var problem) ?? throw new IOException(problem);
            backup = Host.Backups.Begin(Project.FolderPath, ModBackupStore.IdOf(Project.FolderPath), "Item effect", cacheRoot);
        }
        catch (IOException ex)
        {
            error = $"Nothing was saved: {ex.Message}";
            return null;
        }
        using (backup)
        {
            var written = Session.AddItemEffect(option, save, backup, out error);
            if (written == null)
                return null;
            Graphs.Refresh();
            if (Host.PenumbraIpc.IsAvailable)
            {
                Project.TakeMetaWritten();   // reloaded here, once
                Host.PenumbraIpc.ReloadMod(Project.FolderName);
            }
            Project.TakeRedraw();   // who saves an effect redraws after it
            return written;
        }
    }

    /// <summary>A folder name next to an existing mod for a copy of it ("Name (copy)", "Name (copy 2)", and so on).</summary>
    public static string CopyFolderName(string root, string folderName)
    {
        var candidate = $"{folderName} (copy)";
        for (int i = 2; Directory.Exists(Path.Combine(root, candidate)); i++)
            candidate = $"{folderName} (copy {i})";
        return candidate;
    }
}
