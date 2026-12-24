using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.History;
using InstantEdit.Services.Previews;
using InstantEdit.Ui.Timeline;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.Main;

/// <summary>
/// The History section of the History tab: every logged save by day with search and a kind filter, each row opening to its files,
/// what Undo does and its buttons, plus the animation edits that did not finish. Undo goes through <see cref="HistoryUndoFlow"/>
/// (an unfinished edit through the Timeline's own path). Which backups expired is planned off the framework thread when the log changes.
/// </summary>
/// <param name="restoreVersion">
/// Writes the version of a texture row back as a new save: the row, the index of its save in <see cref="HistoryEntry.Saves"/> (null for the
/// original) and whether to overwrite a file changed outside; says how it ended, and a file changed outside is asked about before it is
/// called again with overwrite. Null hides Restore this version.
/// </param>
/// <param name="versionFile">The texture file a version of a row shows (the row, its save or null for the original); null when it has none. Hovering a version draws it.</param>
internal sealed class HistoryList(HistoryLog log, HistoryUndo undo, HistoryUndoFlow flow, Func<AnimationEditService?> animations, TimelineWindow timeline,
    Func<int> keepDays, Func<HistoryEntry, int?, bool, Task<TextureRestoreResult>>? restoreVersion = null, PreviewService? previews = null,
    Func<HistoryEntry, int?, string?>? versionFile = null)
{
    /// <summary>The owner id this list's undo questions are drawn under.</summary>
    public const string PromptId = "history-tab";

    private const int FileRows = 20;
    private static readonly string[] KindNames = ["All changes", "Textures", "Materials", "Animations", "Models", "Fixes"];

    private readonly object _expiryLock = new();
    private IReadOnlyList<HistoryEntry>? _pending;
    private bool _expiryRunning;
    private int _dirty = 1;
    private int _rowsStale;
    private bool _subscribed;
    private IReadOnlyList<HistoryEntry> _entries = [];
    private Dictionary<Guid, HistoryEntry> _byId = [];
    private List<HistoryRow> _rows = [];
    private bool _anyDone;
    private volatile HashSet<Guid> _expired = [];
    private volatile Notice? _notice;
    private volatile bool _restoring;
    private string _search = string.Empty;
    private int _kind;
    private Guid? _open;

    private sealed record Notice(string Text, bool Error);

    /// <summary>A restore that stopped at a file changed outside, waiting for the answer.</summary>
    private sealed record OverwriteAsk(Guid EntryId, int? Save, string Question);

    private const string OverwritePopup = "Restore this version###history-restore-overwrite";
    private volatile OverwriteAsk? _overwrite;

    private void Refresh()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            log.Changed += () => Interlocked.Exchange(ref _dirty, 1);
        }
        if (Interlocked.Exchange(ref _dirty, 0) == 1)
        {
            var entries = log.Entries;
            _entries = entries;
            var byId = new Dictionary<Guid, HistoryEntry>();
            foreach (var entry in entries)
                byId.TryAdd(entry.Id, entry);
            _byId = byId;
            StartExpiry(entries);
            Interlocked.Exchange(ref _rowsStale, 1);
        }
        if (Interlocked.Exchange(ref _rowsStale, 0) == 1)
        {
            var expired = _expired;
            _rows = [.. _entries.Select(entry => HistoryViews.RowOf(entry, expired.Contains(entry.Id)))];
            _anyDone = _rows.Any(row => row.State == HistoryRowState.Done);
        }
    }

    /// <summary> The list shows a save that can be undone, as of its last draw: read again when the log changes, not every frame. </summary>
    public bool HasRows => log.Available && _anyDone;

    /// <summary>
    /// Checks which done entries' backups are gone, off the framework thread (the backups are looked up on disk, no file is hashed); one pass
    /// at a time, the newest log wins, and each pass checks every entry again. Until known, an entry isn't expired.
    /// </summary>
    private void StartExpiry(IReadOnlyList<HistoryEntry> entries)
    {
        lock (_expiryLock)
        {
            _pending = entries;
            if (_expiryRunning)
                return;
            _expiryRunning = true;
        }
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    IReadOnlyList<HistoryEntry> work;
                    lock (_expiryLock)
                    {
                        if (_pending is null)
                        {
                            _expiryRunning = false;
                            return;
                        }
                        work = _pending;
                        _pending = null;
                    }
                    try { _expired = [.. undo.Expired(work)]; }
                    catch (Exception) { }
                    Interlocked.Exchange(ref _rowsStale, 1);
                }
            }
            catch (Exception)
            {
                lock (_expiryLock)
                    _expiryRunning = false;
            }
        });
    }

    public void Draw()
    {
        var top = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        DrawList();
        // The tours point at the section from its header to its last row.
        TourTargets.MarkVisibleRect(TourTargetIds.HistoryListArea, top, new System.Numerics.Vector2(top.X + width, ImGui.GetCursorScreenPos().Y));
    }

    private void DrawList()
    {
        Refresh();
        var service = animations();
        DrawOverwrite();
        Lu.SectionHeader("History");
        // Unfinished edits don't use the log: they stay listed, with their Undo, while it is unavailable.
        var available = log.Available;
        if (!available)
            Lu.Banner("##history-unavailable", LinkUi.Severity.Error, "Save history is unavailable.");

        // Read after the main window drew the prompt this frame.
        var busy = flow.Busy;
        var unfinished = UnfinishedRows(service, out var journals);
        if (!available && unfinished.Count == 0)
            return;
        DrawBanners(busy, unfinished.Count);

        var width = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(120), width - Theme.Scaled(140) - ImGui.GetStyle().ItemSpacing.X));
        ImGui.InputTextWithHint("##history-search", "Search mods or files", ref _search, 120);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        Lu.Combo("##history-kind", ref _kind, KindNames);
        ImGui.Spacing();

        var all = (available ? _rows : []).Concat(unfinished).ToList();
        if (all.Count == 0)
        {
            Lu.EmptyState(FontAwesomeIcon.History, "No saves yet", "Changes saved to mod files appear here so you can undo them.");
            return;
        }
        HistoryKind? kind = _kind == 0 ? null : (HistoryKind)(_kind - 1);
        var now = DateTimeOffset.Now;
        var groups = HistoryViews.Group(HistoryViews.Filter(all, _search, kind), now, TimeZoneInfo.Local);
        if (groups.Count == 0)
        {
            Lu.HintWrapped("No matching saves.");
            return;
        }
        foreach (var (day, rows) in groups)
        {
            Lu.SectionHeader(day, rows.Count == 1 ? "1 save" : $"{rows.Count} saves");
            foreach (var row in rows)
                DrawRow(row, now, busy, service, journals);
            ImGui.Spacing();
        }
    }

    /// <summary>A row for each animation edit that did not finish (the Timeline's attention rule), with its journal by id.</summary>
    private static List<HistoryRow> UnfinishedRows(AnimationEditService? service, out Dictionary<Guid, AnimationEditJournal> journals)
    {
        journals = [];
        var rows = new List<HistoryRow>();
        if (service is null || service.Busy)
            return rows;
        foreach (var journal in service.Recovery)
        {
            if (!RecentEditsPage.NeedsAttention(journal))
                continue;
            var request = journal.Request;
            journals[journal.Id] = journal;
            rows.Add(HistoryViews.UnfinishedRow(journal.Id, AnimationPresentation.AnimationName(request.Capture, request.Timeline?.Startup == true),
                RecentEditsPage.ModLabel(journal), RecentEditsPage.DestinationLabel(request), journal.CreatedUtc, journal.State, journal.Message));
        }
        return rows;
    }

    private void DrawBanners(bool busy, int unfinished)
    {
        if (unfinished > 0)
            Lu.Banner("##history-unfinished", LinkUi.Severity.Warning, unfinished == 1
                ? "An edit did not finish. Undo it to restore its files."
                : $"{unfinished} edits did not finish. Undo them to restore their files.");
        var ours = flow.Owner == PromptId;
        if (busy && ours && flow.Progress is { } progress)
            Lu.Banner("##history-progress", LinkUi.Severity.Info, progress);
        else if (!busy && ours && flow.Banner is { } banner)
            Lu.Banner("##history-result", flow.BannerIsError ? LinkUi.Severity.Error : LinkUi.Severity.Info, banner);
        if (_notice is { } notice)
            Lu.Banner("##history-notice", notice.Error ? LinkUi.Severity.Error : LinkUi.Severity.Info, notice.Text);
    }

    private static string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, TimeZoneInfo.Local).ToString("HH:mm");

    private void DrawRow(HistoryRow row, DateTimeOffset now, bool busy, AnimationEditService? service, Dictionary<Guid, AnimationEditJournal> unfinished)
    {
        var key = row.EntryId ?? row.JournalId ?? Guid.Empty;
        using var id = ImRaii.PushId(key.ToString("N"));
        var style = ImGui.GetStyle();
        var frame = ImGui.GetFrameHeight();
        var greyed = row.State is HistoryRowState.Undone or HistoryRowState.Expired;
        var time = HistoryViews.Time(row, now, TimeZoneInfo.Local);
        var rightWidth = ImGui.CalcTextSize(time).X + Theme.Gap + frame + (row.CanEditAgain ? frame + style.ItemSpacing.X : 0);

        var start = ImGui.GetCursorScreenPos();
        var opened = _open == key;
        if (ImGui.Selectable("##row", opened, ImGuiSelectableFlags.AllowItemOverlap, new System.Numerics.Vector2(0, frame)))
            _open = opened ? null : key;
        // The tours point at the first save that can be undone, and at its Undo below.
        var done = row.State == HistoryRowState.Done;
        if (done)
            TourTargets.Mark(TourTargetIds.HistoryFirstRow);
        var below = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(start);
        ImGui.AlignTextToFramePadding();
        // The label, mod and files are cut at the buttons.
        var room = Math.Max(1, ImGui.GetContentRegionAvail().X - rightWidth - Theme.Gap);
        ImGui.PushClipRect(start, start + new System.Numerics.Vector2(room, frame), true);
        ImGui.TextColored(greyed ? Theme.Muted : Theme.Text, row.Label);
        switch (row.State)
        {
            case HistoryRowState.Undone:
                ImGui.SameLine(0, Theme.Gap);
                Lu.Badge($"Undone {(row.UndoneAt is { } undone ? Clock(undone) : string.Empty)}".TrimEnd(), Theme.Muted);
                break;
            case HistoryRowState.Expired:
                ImGui.SameLine(0, Theme.Gap);
                Lu.Badge("Backup expired", Theme.Warning);
                break;
            case HistoryRowState.Unfinished:
                ImGui.SameLine(0, Theme.Gap);
                Lu.Badge(row.StateLabel, Theme.Warning);
                // Why it stopped.
                if (row.Message.Length > 0 && ImGui.IsItemHovered())
                    ImGui.SetTooltip(row.Message);
                break;
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, row.Mod);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Hint, row.Files);
        ImGui.PopClipRect();

        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX() + Theme.Gap, ImGui.GetContentRegionMax().X - rightWidth));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, time);
        if (row.CanEditAgain)
        {
            ImGui.SameLine(0, Theme.Gap);
            EditAgainButton("##edit-again", FindJournal(service, row.JournalId));
        }
        ImGui.SameLine(0, row.CanEditAgain ? style.ItemSpacing.X : Theme.Gap);
        UndoButton("##undo", row, busy, service, unfinished);
        if (done)
            TourTargets.Mark(TourTargetIds.HistoryRowUndo);
        if (ImGui.GetCursorScreenPos().Y < below.Y)
            ImGui.SetCursorScreenPos(below);

        if (opened && row.EntryId is { } entryId && _byId.TryGetValue(entryId, out var entry))
            DrawDetail(row, entry, busy, service);
    }

    private static AnimationEditJournal? FindJournal(AnimationEditService? service, Guid? id)
    {
        if (service is null || id is null)
            return null;
        foreach (var journal in service.Recovery)
            if (journal.Id == id)
                return journal;
        return null;
    }

    private void EditAgainButton(string id, AnimationEditJournal? journal)
    {
        var problem = journal is null ? "This edit record has expired." : AnimationEditService.EditAgainProblem(journal) ?? timeline.EditAgainBlock;
        if (Lu.IconButton(id, FontAwesomeIcon.Edit, problem ?? "Edit again with its previous bone layers, cuts and length.", problem is null) && journal is not null)
        {
            timeline.Show();
            timeline.EditAgain(journal);
        }
    }

    private void UndoButton(string id, HistoryRow row, bool busy, AnimationEditService? service, Dictionary<Guid, AnimationEditJournal> unfinished)
    {
        if (row.State == HistoryRowState.Unfinished)
        {
            var journal = row.JournalId is { } journalId && unfinished.TryGetValue(journalId, out var found) ? found : null;
            if (Lu.IconButton(id, FontAwesomeIcon.Undo, "Undo this edit and restore its files.", journal is not null && service is not null && !busy)
                && journal is not null && service is not null)
                UndoUnfinished(service, journal);
            return;
        }
        var tip = !log.UndoReady ? "Waiting for older saves to be added."
            : row.State == HistoryRowState.Undone ? "Already undone."
            : row.State == HistoryRowState.Expired ? "Backup expired."
            : _restoring ? "A restore is running."
            : busy ? "Another undo is running."
            : "Undo";
        if (Lu.IconButton(id, FontAwesomeIcon.Undo, tip, tip == "Undo") && row.EntryId is { } entryId)
            StartUndo(entryId);
    }

    private void StartUndo(Guid entryId)
    {
        _notice = null;
        flow.Start(entryId, PromptId);
    }

    /// <summary>The Timeline's own undo: its refusals for an open clip, the open clips read again, then the service's undo (a batch's saves together).</summary>
    private void UndoUnfinished(AnimationEditService service, AnimationEditJournal journal)
    {
        var batch = journal.Request.Batch is { } of && journal.State is not ("Undone" or "FilesUndone") ? of : (Guid?)null;
        IReadOnlyList<AnimationEditJournal> saves = batch is { } batchId ? AnimationEditService.BatchJournals(service.Recovery, batchId) : [journal];
        if (saves.Count == 0)
            saves = [journal];
        if (timeline.HistoryUndoBlock(saves) is { } block)
        {
            _notice = new Notice(block, true);
            return;
        }
        _notice = null;
        timeline.HistoryUndoing(saves);
        _ = batch is { } id ? service.UndoBatch(id) : service.Undo(journal);
    }

    private void DrawDetail(HistoryRow row, HistoryEntry entry, bool busy, AnimationEditService? service)
    {
        ImGui.Indent(Theme.Scaled(16));
        try
        {
            if (row.IsBatch && row.JournalId is { } batch && service is not null && AnimationEditService.BatchJournals(service.Recovery, batch) is { Count: > 0 } saves)
            {
                foreach (var save in saves)
                {
                    using var id = ImRaii.PushId(save.Id.ToString("N"));
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Theme.Text, AnimationPresentation.AnimationName(save.Request.Capture, save.Request.Timeline?.Startup == true));
                    if (row.State == HistoryRowState.Done)
                    {
                        ImGui.SameLine(0, Theme.Gap);
                        EditAgainButton("##edit-again", save);
                    }
                }
            }
            else
            {
                foreach (var file in entry.Files.Take(FileRows))
                {
                    ImGui.TextColored(Theme.Text, Path.GetFileName(file.RelativePath));
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextColored(Theme.Muted, file.GamePath);
                }
                if (entry.Files.Count > FileRows)
                    ImGui.TextColored(Theme.Hint, $"{entry.Files.Count - FileRows} more");
            }

            if (row.State == HistoryRowState.Expired)
                ImGui.TextColored(Theme.Warning, $"Backup expired. Keep for is set to {keepDays()} days in Settings.");
            else if (row.State == HistoryRowState.Done)
                ImGui.TextColored(Theme.Muted, HistoryViews.UndoLine(entry));

            if (entry.Source == HistorySource.TextureSession && entry.Saves.Count > 0)
                DrawVersions(entry, busy);

            ImGui.Spacing();
            var canUndo = row.State == HistoryRowState.Done && !busy && !_restoring && log.UndoReady;
            using (ImRaii.Disabled(!canUndo))
                if (ImGui.Button("Undo"))
                    StartUndo(entry.Id);
            if (entry.Files.Count > 0)
            {
                ImGui.SameLine();
                if (ImGui.Button("Open mod folder"))
                    OpenModFolder(entry.Files[0]);
            }
            if (row.CanEditAgain && FindJournal(service, row.JournalId) is { } journal)
            {
                ImGui.SameLine();
                var problem = AnimationEditService.EditAgainProblem(journal) ?? timeline.EditAgainBlock;
                using (ImRaii.Disabled(problem is not null))
                    if (ImGui.Button("Edit again"))
                    {
                        timeline.Show();
                        timeline.EditAgain(journal);
                    }
                if (problem is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(problem);
            }
            ImGui.Spacing();
        }
        finally
        {
            ImGui.Unindent(Theme.Scaled(16));
        }
    }

    /// <summary>The saves of a texture row, newest first (the newest is the file as it is now), then the original.</summary>
    private void DrawVersions(HistoryEntry entry, bool busy)
    {
        ImGui.Spacing();
        foreach (var line in TextureRowRestore.Lines(entry))
        {
            using var id = ImRaii.PushId(line.Save);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Text, line.FileBefore ? $"Mod file before {Clock(line.At)}" : $"Saved {Clock(line.At)}");
            if (line.Current)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Muted, "current");
            }
            else
            {
                VersionTooltip(entry, line.Save);
                RestoreButton(entry, line.Save, busy);
            }
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Text, "Original");
        VersionTooltip(entry, null);
        using var original = ImRaii.PushId("original");
        RestoreButton(entry, null, busy);
    }

    /// <summary>The version's texture, shown larger while its label is hovered.</summary>
    private void VersionTooltip(HistoryEntry entry, int? save)
    {
        if (previews is null || versionFile is null || !ImGui.IsItemHovered())
            return;
        string? file;
        try { file = versionFile(entry, save); }
        catch (Exception) { return; }
        if (file is null)
            return;
        var shown = previews.GetTexture(previews.KeyFor(file, false));
        using var tooltip = ImRaii.Tooltip();
        LocalWidgets.PreviewImage(shown, new System.Numerics.Vector2(Theme.Scaled(256)));
        LocalWidgets.PreviewCaption(shown);
    }

    private void RestoreButton(HistoryEntry entry, int? save, bool busy)
    {
        if (restoreVersion is null)
            return;
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(busy || _restoring || !log.UndoReady))
            if (ImGui.Button("Restore this version"))
                Restore(entry, save, false);
    }

    /// <summary>The question a restore over a file changed outside waits on; draw every frame.</summary>
    private void DrawOverwrite()
    {
        if (_overwrite is not { } ask)
            return;
        if (!ImGui.IsPopupOpen(OverwritePopup))
            ImGui.OpenPopup(OverwritePopup);
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(560, 400));
        if (!ImGui.BeginPopupModal(OverwritePopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            ImGui.PushTextWrapPos(Theme.Scaled(520));
            ImGui.TextWrapped(ask.Question);
            ImGui.TextDisabled("A copy of the current file will be kept.");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            var yes = ImGui.Button("Overwrite");
            ImGui.SameLine();
            var no = ImGui.Button("Cancel");
            if (!yes && !no)
                return;
            _overwrite = null;
            ImGui.CloseCurrentPopup();
            if (yes && _byId.TryGetValue(ask.EntryId, out var entry))
                Restore(entry, ask.Save, true);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void Restore(HistoryEntry entry, int? save, bool overwrite)
    {
        if (restoreVersion is not { } restore || _restoring)
            return;
        // Another list or window may have started an undo since the button was drawn; it could write this very file.
        if (undo.TryHold() is not { } hold)
        {
            _notice = new Notice("Another undo is running.", true);
            return;
        }
        _restoring = true;
        _notice = null;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await restore(entry, save, overwrite).ConfigureAwait(false);
                if (result.ChangedOutside && result.Error is { } changed)
                    _overwrite = new OverwriteAsk(entry.Id, save, $"{changed} Overwrite it?");
                else
                    _notice = result.Error is null ? new Notice("Version restored.", false) : new Notice(result.Error, true);
            }
            catch (Exception e)
            {
                _notice = new Notice(e.Message, true);
            }
            finally
            {
                hold.Dispose();
                _restoring = false;
            }
        });
    }

    private void OpenModFolder(HistoryFile file)
    {
        try
        {
            var folder = Path.Combine(file.ModRoot, file.ModDirectory);
            if (!Directory.Exists(folder))
            {
                _notice = new Notice("The mod folder no longer exists.", true);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e)
        {
            _notice = new Notice(e.Message, true);
        }
    }
}
