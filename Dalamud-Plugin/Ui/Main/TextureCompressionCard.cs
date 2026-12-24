using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.TextureCompression;

namespace InstantEdit.Ui.Main;

/// <summary> Quick Actions' Optimize textures: compresses your character's textures shortly after they load, with backups to restore. </summary>
internal sealed class TextureCompressionCard
{
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly UiNotifications _notifications;
    private readonly CancellationToken _lifetime;
    private TextureCompressionService? _compression;
    private bool _compressionConfirmRestore;
    private string _compressionMessage = string.Empty;
    private IReadOnlyList<string> _compressionDetails = [];
    // The totals lines, worked out again only when the list of compressed textures or the cleanup setting changes.
    private (IReadOnlyList<CompressedTexture>? Entries, IReadOnlyList<RefitGroup>? Refits, bool Cleanup, int Days, string Totals, string Backups) _compressionTotals;
    private (string? Directory, bool InTemp) _compressionCacheInTemp;
    // Restore originals through the save history: the button, the rows still to undo (newest first), how many were undone of how many, and
    // whether records no row lists are left for the service's own restore once the rows are done.
    private HistoryButton? _historyUndo;
    private volatile Queue<HistoryEntry>? _restoreRows;
    private int _restoredRows;
    private int _restoreRowCount;
    private bool _restoreLeftover;
    // Which rows cover what is loaded is being read.
    private volatile bool _restoreReading;

    /// <summary> The window that draws Restore originals' questions when it goes through the save history. </summary>
    public const string HistoryPromptId = "compression-restore";

    public TextureCompressionCard(Configuration config, IPluginLog log, UiNotifications notifications, CancellationToken lifetime)
    {
        _config = config;
        _log = log;
        _notifications = notifications;
        _lifetime = lifetime;
        Card = new QuickAction("texture-compression", FontAwesomeIcon.CompressArrowsAlt, "Optimise textures",
            "Automatically optimise your character's textures after they load, checking visual quality. Originals are backed up and can be restored.",
            DrawTextureCompressionAction,
            () =>
            {
                if (_compression is { Enabled: true } service)
                    service.SetEnabled(false);
            },
            () => _compression is { Enabled: true });
    }

    public QuickAction Card { get; }

    public void Attach(TextureCompressionService service)
    {
        _compression = service;
        service.Optimized += NotifyOptimized;
    }

    /// <summary> Restore originals undoes the save history rows that cover what your character has loaded, when <paramref name="log"/> lists them. </summary>
    public void AttachHistory(HistoryLog log, HistoryUndoFlow flow) => _historyUndo = new HistoryButton(log, () => flow, HistoryPromptId, RowEnded);

    /// <summary>
    /// Every frame, after the main window drew the undo's questions: ends a row's undo that never ran, and starts the next row once the last
    /// one ended (waiting while another undo runs).
    /// </summary>
    public void PollHistory()
    {
        if (_historyUndo is not { } history)
            return;
        history.Poll();
        if (_restoreReading || _restoreRows is not { } rows || history.Pending)
            return;
        if (rows.Count > 0)
        {
            if (history.Start(rows.Peek()))
                rows.Dequeue();
            return;
        }
        _restoreRows = null;
        if (_restoreLeftover && _compression is { } service)
            RestoreOwnWay(service);
        else
            _compressionMessage = "Restored the original textures.";
    }

    /// <summary> One row's undo ended: the next starts on the next poll; the first that stops ends the restore and says why. </summary>
    private void RowEnded(HistoryEntry entry, HistoryRunResult? result, string? refused)
    {
        if (result is { Stopped: null })
        {
            _restoredRows++;
            if (result.Warnings.Count > 0)
                _compressionDetails = [.. _compressionDetails, .. result.Warnings];
            return;
        }
        _restoreRows = null;
        var why = refused ?? (result?.Stopped is { } stopped && stopped != "Cancelled" ? stopped : null);
        _compressionMessage = why ?? (_restoredRows > 0 ? $"Restored {_restoredRows} of {_restoreRowCount}." : string.Empty);
        if (result is { Warnings.Count: > 0 })
            _compressionDetails = [.. _compressionDetails, .. result.Warnings];
    }

    public void Detach()
    {
        if (_compression is not null)
            _compression.Optimized -= NotifyOptimized;
    }

    /// <summary> Runs mostly happen while the window is closed, so each one that changed something shows a toast. </summary>
    private void NotifyOptimized(CompressionRun run)
    {
        if (_config.ShowNotifications)
            _notifications.ShowNotification(TextureCompressionViews.Toast(run), NotificationType.Success);
    }

    private void DrawTextureCompressionAction()
    {
        if (_compression is not { } service)
        {
            Lu.Hint("Unavailable: texture optimisation did not start.");
            return;
        }
        // Restore originals through the save history holds the buttons until its last row is undone.
        var busy = service.Busy || _restoreReading || _restoreRows is not null || _historyUndo?.Pending == true;
        var enabled = service.Enabled;
        using (ImRaii.Disabled(service.Phase == CompressionPhase.Restoring))
        {
            if (Lu.Checkbox("Optimise textures automatically##quick-compression", ref enabled))
            {
                _compressionMessage = string.Empty;
                _compressionDetails = [];
                service.SetEnabled(enabled);
            }
        }
        if (busy)
        {
            ImGui.SameLine();
            Lu.Spinner();
        }
        using (ImRaii.PushIndent())
        using (ImRaii.Disabled(service.Phase == CompressionPhase.Restoring))
        {
            var refit = service.RefitHair;
            if (Lu.Checkbox("Also refit hair and gear that use only part of their textures##quick-compression-refit", ref refit))
                service.SetRefitHair(refit);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Hair ported from other games often uses only a corner of a large texture.\nThis crops the textures to that area " +
                                 "and moves the UVs of every model using them.");
        }
        Lu.HintWrapped(TextureCompressionViews.Status(service.Phase, service.Progress));
        if (service.Backups.LoadError.Length > 0)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Error, service.Backups.LoadError);
        }

        var entries = service.Backups.Compressed;
        var refits = service.Backups.Refits;
        var cleanup = _config.AutomaticCacheCleanup;
        var days = _config.CacheRetentionDays;
        if (!ReferenceEquals(entries, _compressionTotals.Entries) || !ReferenceEquals(refits, _compressionTotals.Refits)
            || cleanup != _compressionTotals.Cleanup || days != _compressionTotals.Days)
            _compressionTotals = (entries, refits, cleanup, days, TextureCompressionViews.Totals(entries, refits),
                TextureCompressionViews.Backups(service.Backups.BackupTotals(), cleanup, days));
        Lu.HintWrapped(_compressionTotals.Totals);
        if (service.LastRun is { } run)
            DrawCompressionRun(run);

        ImGui.Spacing();
        DrawCompressionButtons(service, entries.Count > 0 || refits.Count > 0, busy);
        if (_compressionMessage.Length > 0)
        {
            Lu.HintWrapped(_compressionMessage);
            if (_compressionDetails.Count > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", _compressionDetails));
        }
        if (CacheInTempFolder())
            Lu.HintWrapped("The cache folder is in Windows' temporary folder, which cleanup tools may empty. Choose another folder in Settings.");
    }

    private static void DrawCompressionRun(CompressionRun run)
    {
        if (TextureCompressionViews.LastRun(run) is { Length: > 0 } line)
            Lu.HintWrapped(line);
        if (TextureCompressionViews.Kept(run) is { Length: > 0 } kept)
        {
            Lu.HintWrapped(kept);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", run.Kept));
        }
        if (TextureCompressionViews.NotRefit(run) is { Length: > 0 } notRefit)
        {
            Lu.HintWrapped(notRefit);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", run.NotRefit));
        }
        if (TextureCompressionViews.LeftRestored(run) is { Length: > 0 } restored)
        {
            Lu.HintWrapped(restored);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", run.Restored));
        }
        if (TextureCompressionViews.InSession(run) is { Length: > 0 } inSession)
        {
            Lu.HintWrapped(inSession);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", run.InSession));
        }
        foreach (var problem in run.Failed.Concat(run.Warnings))
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Warning, problem);
        }
    }

    private void DrawCompressionButtons(TextureCompressionService service, bool backups, bool busy)
    {
        if (backups && _compressionTotals.Backups.Length > 0)
            Lu.HintWrapped(_compressionTotals.Backups);
        using (ImRaii.Disabled(busy))
        {
            if (_compressionConfirmRestore && backups)
            {
                Lu.HintWrapped("Restore your character's original textures? They will be skipped until you use Optimise now.");
                using (ImRaii.PushColor(ImGuiCol.Button, Theme.WithAlpha(Theme.Important, .45f)))
                {
                    if (ImGui.Button("Restore##quick-compression-restore"))
                        RestoreCompressedTextures(service);
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##quick-compression-restore"))
                    _compressionConfirmRestore = false;
                return;
            }
            if (ImGui.Button("Optimise now##quick-compression"))
            {
                _compressionMessage = string.Empty;
                _compressionDetails = [];
                service.OptimizeNow();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Optimise all loaded textures for your current appearance.");
            if (!backups)
                return;
            ImGui.SameLine();
            if (ImGui.Button("Restore originals##quick-compression"))
            {
                _compressionConfirmRestore = true;
                _compressionMessage = string.Empty;
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Restore your character's original textures.");
        }
    }

    private void RestoreCompressedTextures(TextureCompressionService service)
    {
        _compressionConfirmRestore = false;
        _compressionMessage = string.Empty;
        _compressionDetails = [];
        if (_historyUndo?.Entries is not { } entries)
        {
            RestoreOwnWay(service);
            return;
        }
        // The rows of the runs and refits that cover what your character has loaded, undone one by one through the save history, newest first.
        // Records no row lists (older than the history) go back through the service's own restore after them.
        _restoreReading = true;
        _ = Task.Run(() =>
        {
            try
            {
                var (compressed, refits) = service.CoveringLoaded();
                var runs = compressed.Select(texture => texture.Run).ToHashSet();
                var times = refits.Select(group => group.Refit).ToHashSet();
                var rows = HistoryViews.Covering(entries, runs, times);
                if (rows.Count == 0)
                {
                    RestoreOwnWay(service);
                    return;
                }
                // One row per run and per refit: a run or refit without one is left for the service's own restore.
                var listedRuns = rows.Count(row => row.Source == HistorySource.Compression);
                _restoreLeftover = runs.Count > listedRuns || times.Count > rows.Count - listedRuns;
                _restoredRows = 0;
                _restoreRowCount = rows.Count;
                _restoreRows = new Queue<HistoryEntry>(rows);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not read which original textures to restore.");
                _compressionMessage = "Restore failed: " + error.Message;
            }
            finally { _restoreReading = false; }
        });
    }

    /// <summary> The service's own restore of every original that covers what your character has loaded. </summary>
    private void RestoreOwnWay(TextureCompressionService service)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await service.RestoreAsync().ConfigureAwait(false);
                _compressionDetails = result.Changed.Select(label => $"{label}: changed since it was compressed").Concat(result.Failed).Concat(result.Warnings).ToList();
                _compressionMessage = TextureCompressionViews.Restored(result);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not restore the original textures.");
                _compressionMessage = "Restore failed: " + error.Message;
            }
        });
    }

    /// <summary> Whether the configured cache folder is in the temp folder, worked out again only when the setting changes. </summary>
    private bool CacheInTempFolder()
    {
        var directory = _config.TextureCacheDirectory;
        if (_compressionCacheInTemp.Directory != directory)
        {
            bool inTemp;
            try
            {
                inTemp = TextureCompressionViews.InTempFolder(TextureFiles.CacheRootFor(directory), Path.GetTempPath());
            }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
            {
                inTemp = false;
            }
            _compressionCacheInTemp = (directory, inTemp);
        }
        return _compressionCacheInTemp.InTemp;
    }
}
