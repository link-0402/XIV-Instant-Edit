using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Windows.UI;
using Penumbra.Api.Enums;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>The Check view's Clean up tab: the mod's textures, resized and compressed.</summary>
internal sealed partial class CheckView
{
    private static readonly int[] SizeCaps = { 0, 4096, 2048, 1024, 512, 256, 128, 64, 32, 16 };
    private static readonly string[] SizeCapLabels = { "Keep size", "4096", "2048", "1024", "512", "256", "128", "64", "32", "16" };
    private static readonly TextureFormatChoice[] Formats = Enum.GetValues<TextureFormatChoice>();
    private static readonly string[] FormatLabels = { "Auto", "Keep format", "BC1", "BC3", "BC4", "BC5", "BC7" };

    // The tab's lists, each made on a worker when asked for.
    private readonly ListScan<TextureChoices> _textures = new();
    private readonly ListScan<SharedPlan> _shared = new();
    private readonly ListScan<LocationPlan> _locations = new();
    private readonly ListScan<DuplicateList> _duplicates = new();
    private int _listsMadeAt;

    /// <summary>The texture picked in Clean up, for the inspector.</summary>
    internal TextureCandidate? SelectedTexture { get; private set; }

    /// <summary>Lists made before an operation finished (a restore, another clean-up) are out of date: they are dropped.</summary>
    private void DropListsAfterOperations()
    {
        if (Check.OperationsDone == _listsMadeAt)
            return;
        _listsMadeAt = Check.OperationsDone;
        _textures.Clear();
        _shared.Clear();
        _locations.Clear();
        _duplicates.Clear();
        SelectedTexture = null;
    }

    /// <summary>Stops the lists being made (the window is closing).</summary>
    internal void StopScans()
    {
        _textures.Stop();
        _shared.Stop();
        _locations.Stop();
        _duplicates.Stop();
    }

    partial void DrawMoreTabs()
    {
        DropListsAfterOperations();
        _textures.Update();
        _shared.Update();
        _locations.Update();
        _duplicates.Update();
        if (ImGui.BeginTabItem("Clean up###cleanup"))
        {
            DrawWaiting();
            DrawTextures();
            ImGui.Spacing();
            DrawShared();
            ImGui.Spacing();
            DrawLocations();
            ImGui.Spacing();
            DrawDuplicates();
            ImGui.EndTabItem();
        }
    }

    /// <summary>The button that makes a list; while it is made, what is going on and a button to stop it; then why it failed. True when clicked.</summary>
    private bool DrawScanButton<T>(ListScan<T> scan, string id, string find, string tooltip, string doing, bool ready) where T : class
    {
        bool clicked;
        using (Lu.Disabled(scan.Running || Check.Busy || !ready))
            clicked = Lu.IconTextButton(FontAwesomeIcon.Search, scan.Result == null ? find : $"Look again##{id}", tooltip);
        if (scan.Running)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            Lu.Hint(doing);
            ImGui.SameLine();
            if (Lu.IconButton($"stop{id}", FontAwesomeIcon.Times, "Stop"))
                scan.Stop();
        }
        if (scan.Error is { } error)
            ImGui.TextColored(Theme.Bad, error);
        return clicked;
    }

    /// <summary>Why the mod can't be changed just now, or null.</summary>
    private string? WhyNotChange()
        => Check.Busy ? "Wait until the current change finishes."
            : _editor.Sync.Busy ? Services.Check.RepairApplier.BusyReason
            : _editor.EntriesBlock;

    /// <summary><see cref="WhyNotChange"/> for a change Penumbra has to read afterwards.</summary>
    private string? WhyNotRemap() => WhyNotChange() ?? (_host.PenumbraIpc.IsAvailable ? null : "Penumbra is not available.")
        ?? (_session.Project is { } project ? Services.Check.RepairApplier.Unreadable(project.Meta) : null);

    /// <summary>A long list in a scrolling box, up to eight lines high; only the lines in view are drawn.</summary>
    private static void DrawList(string id, int count, Action<int> line)
    {
        if (ImGui.BeginChild(id, new Vector2(-1, ImGui.GetTextLineHeightWithSpacing() * Math.Min(count, 8)), false))
            DrawVisible(count, line);
        ImGui.EndChild();
    }

    private static void DrawVisible(int count, Action<int> draw)
    {
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(count, -1);
            while (clipper.Step())
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    draw(i);
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    /// <summary>The files a change moves, then the ones it removes without a new place.</summary>
    private static void DrawFiles(LocationPlan plan)
    {
        if (plan.Paths.Count > 0)
        {
            ImGui.TextUnformatted("Files to move");
            DrawList("##moves", plan.Paths.Count, i => DrawPath($"{plan.Paths[i].From}  to  {plan.Paths[i].To}"));
        }
        if (plan.Unused.Count > 0)
        {
            ImGui.TextUnformatted("Unused files to remove");
            DrawList("##unused", plan.Unused.Count, i => DrawPath(plan.Unused[i]));
        }
    }

    /// <summary>A line that may be cut off, whole in its tooltip.</summary>
    private static void DrawPath(string text)
    {
        ImGui.TextColored(Theme.Faint, text);
        Lu.Tooltip(text);
    }

    // ── Files waiting to be removed ──────────────────────────────────────────

    private List<PendingFile>? _waitingFrom;
    private string _waitingFolder = string.Empty;
    private string _waitingTip = string.Empty;
    private int _waiting;

    /// <summary>Files an earlier change couldn't delete, with a button to try now. Nothing when none wait.</summary>
    private void DrawWaiting()
    {
        if (_session.Project is not { } project)
            return;
        // The settings' list is replaced when it changes, so the same one needs no second look.
        var all = _host.Configuration.PendingCleanup;
        if (!ReferenceEquals(all, _waitingFrom) || _waitingFolder != project.FolderPath)
        {
            _waitingFrom   = all;
            _waitingFolder = project.FolderPath;
            var waiting = PendingCleanup.For(_host.Configuration, project.FolderPath);
            _waiting    = waiting.Count;
            _waitingTip = string.Join("\n", waiting.Take(20).Select(p => $"{p.RelPath}\n    {p.Reason}")) + (waiting.Count > 20 ? $"\nand {waiting.Count - 20} more" : string.Empty);
        }
        if (_waiting == 0)
            return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Warn, _waiting == 1 ? "1 file waits to be removed." : $"{_waiting} files wait to be removed.");
        Lu.Tooltip(_waitingTip);
        ImGui.SameLine();
        var why = WhyNotChange();
        using (Lu.Disabled(why != null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Redo, "Try again", why ?? "Remove the files nothing holds any more."))
                StartWaiting(project.FolderPath);
        }
        ImGui.Spacing();
    }

    private void StartWaiting(string folder)
    {
        _editor.Flush();
        var settings = _host.Configuration;
        Check.StartOperation("Removing files", async token =>
        {
            var before = PendingCleanup.For(settings, folder).Count;
            int removed;
            try
            {
                removed = await PendingCleanup.RetryAsync(settings, _ => false, token, folder).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                var left = PendingCleanup.For(settings, folder).Count;
                return (true, $"Stopped after {Plural(before - left, "file", "files")}; {left} still {(left == 1 ? "waits" : "wait")}.");
            }
            var waiting = PendingCleanup.For(settings, folder).Count;
            var message = removed == 0 ? "No file removed" : $"Removed {Plural(removed, "file", "files")}";
            if (waiting > 0)
                message += $"; {waiting} still {(waiting == 1 ? "waits" : "wait")}";
            if (before - removed - waiting is > 0 and var kept)
                message += $"; {kept} used again or changed, so kept";
            return (waiting == 0 || removed > 0, message + ".");
        }, checkAfter: true);
    }

    // ── Duplicate files ──────────────────────────────────────────────────────

    private void DrawDuplicates()
    {
        if (!ImGui.CollapsingHeader("Duplicate files###duplicates"))
            return;
        Lu.HintWrapped("Merges duplicate files into one copy and backs up the originals.");
        if (DrawScanButton(_duplicates, "duplicates", "Find duplicates", "Scan the mod for identical files.", "Comparing files", _session.Project != null))
            StartDuplicateScan();
        if (_duplicates.Result is not { } list)
            return;
        if (list.Skipped > 0)
            Lu.Hint(list.Skipped == 1 ? "1 file couldn't be opened and was skipped." : $"{list.Skipped} files couldn't be opened and were skipped.");
        if (list.Sets.Count == 0)
        {
            Lu.Hint("No duplicate files found.");
            return;
        }
        ImGui.TextUnformatted($"{Plural(list.Copies, "duplicate file", "duplicate files")} to remove, {Size(list.BytesFreed)}.");
        if (ImGui.BeginTable("##duplicatesets", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(-1, Theme.S(26) * (Math.Min(list.Sets.Count, 8) + 1) + Theme.S(8))))
        {
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, Theme.S(24));
            ImGui.TableSetupColumn("Kept file");
            ImGui.TableSetupColumn("Copies", ImGuiTableColumnFlags.WidthFixed, Theme.S(60));
            ImGui.TableSetupColumn("Frees", ImGuiTableColumnFlags.WidthFixed, Theme.S(80));
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            DrawVisible(list.Sets.Count, i => DrawDuplicateSet(list, list.Sets[i], i));
            ImGui.EndTable();
        }

        var why = list.Ticked.Count == 0 ? "Tick the files to merge." : WhyNotRemap();
        using (Lu.Disabled(why != null))
        {
            bool removeClicked = Lu.PrimaryButton("Remove duplicates", FontAwesomeIcon.Clone, width: Theme.S(200));
            Lu.Tooltip(why ?? "Point every redirection at one copy, then delete the others.");
            if (removeClicked)
                StartDuplicates(list.Ticked);
        }
    }

    private static void DrawDuplicateSet(DuplicateList list, DuplicateSet set, int row)
    {
        ImGui.PushID(row);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var ticked = list.IsTicked(set);
        if (Lu.Checkbox("##tick", ref ticked))
            list.Tick(set, ticked);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(set.Keeper);
        if (ImGui.IsItemHovered())
            Lu.Tooltip($"Kept: {set.Keeper}\nRemoved:\n{string.Join("\n", set.Others)}");
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.Muted, set.Others.Count.ToString());
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.Muted, Size(set.BytesFreed));
        ImGui.PopID();
    }

    private void StartDuplicateScan()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta.Clone();
        var folder = project.FolderPath;
        var ledger = FileLocations.LedgerKeys(project);
        _duplicates.Start(token => DuplicateFiles.Find(meta, folder, ledger, token));
    }

    private void StartDuplicates(IReadOnlyList<DuplicateSet> sets)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _duplicates.Clear();
        Check.StartOperation("Removing duplicates", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await DuplicateFiles.ApplyAsync(project, sets, host.Backups, cacheRoot, host.Reloader, host.Configuration, token, OnFramework)
                .ConfigureAwait(false);
            if (result.Problems.Count > 0)
                return (false, result.Problems[0]);
            var message = $"Removed {result.Changed} duplicate file{(result.Changed == 1 ? string.Empty : "s")}, {Size(result.BytesSaved)} freed";
            if (result.Pending > 0)
                message += $"; {result.Pending} locked file{(result.Pending == 1 ? " is" : "s are")} removed later";
            return (true, message + "." + Unrecorded(result.Unrecorded));
        }, checkAfter: true);
    }

    // ── Shared entries ───────────────────────────────────────────────────────

    private void DrawShared()
    {
        if (!ImGui.CollapsingHeader("Shared entries###shared"))
            return;
        Lu.HintWrapped("Moves what every option of a group shares into the default files, then puts the files where Penumbra keeps them. Backs up everything it changes.");
        if (DrawScanButton(_shared, "shared", "Find shared entries", "Show what would move without changing anything.", "Comparing files", _session.Project != null))
            StartSharedScan();
        if (_shared.Result is not { } plan)
            return;
        if (plan.Empty)
        {
            Lu.Hint("No option shares an entry with every other option.");
            return;
        }

        var edits = plan.Edits;
        var counts = new List<string>();
        if (edits.Hoists.Count > 0)
            counts.Add($"{Plural(edits.Hoists.Count, "entry", "entries")} to move to the default files");
        if (edits.Removals.Count > 0)
            counts.Add($"{Plural(edits.Removals.Count, "repeated copy", "repeated copies")} to remove");
        if (plan.FilesToMove > 0)
            counts.Add($"{Plural(plan.FilesToMove, "file", "files")} to move");
        if (plan.Merges > 0)
            counts.Add($"{Plural(plan.Merges, "duplicate file", "duplicate files")} to merge");
        if (plan.Unused > 0)
            counts.Add($"{Plural(plan.Unused, "unused file", "unused files")} to remove");
        ImGui.TextWrapped(string.Join(", ", counts) + ".");

        if (edits.Hoists.Count > 0)
        {
            ImGui.TextUnformatted("To the default files");
            DrawList("##hoists", edits.Hoists.Count, i =>
            {
                var hoist = edits.Hoists[i];
                ImGui.TextUnformatted(hoist.Label);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, hoist.KeepOwn == 0 ? $"{hoist.Group}: {hoist.Shared} of {hoist.Options} options"
                    : $"{hoist.Group}: {hoist.Shared} of {hoist.Options}, {(hoist.KeepOwn == 1 ? "1 keeps its own" : $"{hoist.KeepOwn} keep their own")}");
            });
        }
        if (edits.Removals.Count > 0)
        {
            ImGui.TextUnformatted("Repeated copies");
            DrawList("##removals", edits.Removals.Count, i =>
            {
                var removal = edits.Removals[i];
                ImGui.TextUnformatted(removal.Label);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, $"{removal.Group} / {removal.Option}");
            });
        }
        ImGui.PushID("shared");
        DrawFiles(plan.Files);
        ImGui.PopID();
        if (plan.FilesStaying > 0)
            Lu.Hint(plan.FilesStaying == 1 ? "1 file stays where it is: another file has its place." : $"{plan.FilesStaying} files stay where they are: other files have their places.");
        if (edits.Stay > 0)
            Lu.Hint(edits.Stay == 1 ? "1 entry stays: it changes what applies beneath." : $"{edits.Stay} entries stay: they change what applies beneath.");

        var why = WhyNotRemap();
        using (Lu.Disabled(why != null))
        {
            var filesOnly = edits.Empty;
            bool moveClicked = Lu.PrimaryButton(filesOnly ? "Move files" : "Move to default", FontAwesomeIcon.ArrowDown, width: Theme.S(200));
            Lu.Tooltip(why ?? (filesOnly ? "Puts the files where Penumbra keeps them and merges duplicates." : "Penumbra shows the same for every pick of options."));
            if (moveClicked)
                StartShared(plan);
        }
    }

    private void StartSharedScan()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta.Clone();
        var folder = project.FolderPath;
        var sidecar = SidecarGuard.Capture(project);
        _shared.Start(token =>
        {
            var (guard, ledger) = sidecar.Read();
            return SharedEntries.Scan(meta, folder, ledger, guard, token);
        });
    }

    private void StartShared(SharedPlan plan)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _shared.Clear();
        Check.StartOperation("Moving shared entries", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await SharedEntries.ApplyAsync(project, plan, host.Backups, cacheRoot, host.Reloader, host.Configuration, token, OnFramework,
                log: message => StudioServices.Log.Warning(message)).ConfigureAwait(false);
            return result.Problem is { } failed ? (false, failed) : (true, SharedMessage(result) + Unrecorded(result.Unrecorded));
        }, checkAfter: true);
    }

    /// <summary>"Moved 3 entries to the default files and removed 1 repeated copy; 2 files moved, 1 duplicate merged (4 KiB freed)." with what stayed.</summary>
    private static string SharedMessage(SharedResult result)
    {
        var message = string.Empty;
        if (result.Hoisted > 0)
            message = $"Moved {Plural(result.Hoisted, "entry", "entries")} to the default files";
        if (result.Removed > 0)
            message += (message.Length > 0 ? " and removed " : "Removed ") + Plural(result.Removed, "repeated copy", "repeated copies");
        var files = new List<string>();
        if (result.FilesMoved > 0)
            files.Add($"{Plural(result.FilesMoved, "file", "files")} moved");
        if (result.Merged > 0)
            files.Add($"{Plural(result.Merged, "duplicate", "duplicates")} merged");
        if (result.Unused > 0)
            files.Add($"{Plural(result.Unused, "unused file", "unused files")} removed");
        if (files.Count > 0)
        {
            var list = string.Join(", ", files);
            message += message.Length > 0 ? "; " + list : char.ToUpperInvariant(list[0]) + list[1..];
        }
        if (message.Length == 0)
            message = "No file moved";
        if (result.Freed > 0)
            message += $" ({Size(result.Freed)} freed)";
        if (result.Pending > 0)
            message += $"; {result.Pending} locked file{(result.Pending == 1 ? " is" : "s are")} removed later";
        message += ".";
        if (result.Locked > 0)
        {
            var holder = result.Holder ?? "another program";
            message += result.Locked == 1
                ? $" 1 file stays where it is: {holder} has it open. Run it again later."
                : $" {result.Locked} files stay where they are: {holder} has the first one open. Run it again later.";
        }
        if (result.Blocked > 0)
            message += result.Blocked == 1 ? " 1 file stays where it is: another file has its place."
                : $" {result.Blocked} files stay where they are: other files have their places.";
        return message;
    }

    private static string Plural(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    // ── File locations ───────────────────────────────────────────────────────

    private void DrawLocations()
    {
        if (!ImGui.CollapsingHeader("File locations###locations"))
            return;
        Lu.HintWrapped("Moves the mod's files to where Penumbra keeps them and backs up the old ones.");
        if (DrawScanButton(_locations, "locations", "Preview moves", "Show which files would move without changing anything.", "Listing files", _session.Project != null))
            StartLocationScan();
        if (_locations.Result is not { } plan)
            return;
        if (plan.Moves.Count == 0 && plan.Obsolete.Count == 0)
        {
            Lu.Hint("Everything is where Penumbra keeps it.");
            return;
        }
        ImGui.TextUnformatted($"{Plural(plan.Moves.Count, "file", "files")} to move, {Plural(plan.Unused.Count, "unused file", "unused files")} to remove.");
        ImGui.PushID("locations");
        DrawFiles(plan);
        ImGui.PopID();

        var why = WhyNotRemap();
        using (Lu.Disabled(why != null))
        {
            bool moveClicked = Lu.PrimaryButton("Move files", FontAwesomeIcon.FolderOpen, width: Theme.S(200));
            Lu.Tooltip(why ?? "Copy files to their new locations, update redirections, then delete the old files.");
            if (moveClicked)
                StartLocations(plan);
        }
    }

    private void StartLocationScan()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta.Clone();
        var folder = project.FolderPath;
        var ledger = FileLocations.LedgerKeys(project);
        _locations.Start(token => FileLocations.Plan(meta, folder, ledger, token: token));
    }

    private void StartLocations(LocationPlan plan)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _locations.Clear();
        Check.StartOperation("Moving files", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await FileLocations.ApplyAsync(project, plan, host.Backups, cacheRoot, host.Reloader, host.Configuration, token, OnFramework)
                .ConfigureAwait(false);
            if (result.Problems.Count > 0)
                return (false, result.Problems[0]);
            var message = $"Moved {result.Changed} file{(result.Changed == 1 ? string.Empty : "s")}";
            if (result.Pending > 0)
                message += $"; {result.Pending} locked file{(result.Pending == 1 ? " is" : "s are")} removed later";
            return (true, message + "." + Unrecorded(result.Unrecorded));
        }, checkAfter: true);
    }

    /// <summary>What a result adds when its backup couldn't be saved in the list.</summary>
    private static string Unrecorded(bool unrecorded) => unrecorded ? " " + ModBackupStore.NotSaved : string.Empty;

    private void DrawTextures()
    {
        if (!ImGui.CollapsingHeader("Textures###textures", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        Lu.HintWrapped("Shrinks and compresses textures, checks the results, and backs up the originals.");
        if (DrawScanButton(_textures, "textures", "Find textures", "List the mod's textures and how its materials use them.", "Reading textures",
                !ReferenceEquals(_session.Graph, ResourceGraph.Empty)))
            StartTextureScan();
        if (_textures.Result is not { } choices)
            return;
        var textures = choices.Textures;
        if (textures.Count == 0)
        {
            Lu.Hint("The mod has no textures of its own.");
            return;
        }

        DrawTickedTextures(choices);
        if (ImGui.BeginTable("##textures", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(-1, Math.Min(ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() * 2, Theme.S(26) * (textures.Count + 1) + Theme.S(8)))))
        {
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, Theme.S(24));
            ImGui.TableSetupColumn("Texture");
            ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthFixed, Theme.S(110));
            ImGui.TableSetupColumn("File size", ImGuiTableColumnFlags.WidthFixed, Theme.S(70));
            ImGui.TableSetupColumn("Used as", ImGuiTableColumnFlags.WidthFixed, Theme.S(90));
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, Theme.S(150));
            ImGui.TableSetupColumn("Format", ImGuiTableColumnFlags.WidthFixed, Theme.S(110));
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var candidate in textures)
                DrawTextureRow(choices, candidate);
            ImGui.EndTable();
        }

        var totals = choices.Totals;
        var why = totals.WhyNot ?? WhyNotChange() ?? (_host.PenumbraIpc.CanConvertTextures ? null : "Penumbra is not available to convert textures.");
        using (Lu.Disabled(why != null))
        {
            bool changeClicked = Lu.PrimaryButton($"Change {Plural(totals.Jobs.Count, "texture", "textures")}", FontAwesomeIcon.Compress, width: Theme.S(200));
            Lu.Tooltip(why ?? "Back up each texture, convert it, check the result, and replace it only if it passes.");
            if (changeClicked)
                StartTextureCleanUp(totals.Jobs);
        }
    }

    /// <summary>What is listed and ticked, the buttons for the ticks, and a size and a format for every ticked texture.</summary>
    private static void DrawTickedTextures(TextureChoices choices)
    {
        var totals = choices.Totals;
        ImGui.TextUnformatted($"{Plural(choices.Textures.Count, "texture", "textures")}, {Size(totals.Bytes)}. {totals.Ticked} ticked"
            + (totals.Jobs.Count > 0 ? $", {Size(totals.TickedBytes)} to about {Size(totals.TickedAfter)}." : "."));

        if (Lu.IconTextButton(FontAwesomeIcon.CheckSquare, "Tick suggested", "Tick the large uncompressed textures."))
            choices.TickSuggested();
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Square, "Untick all##textures", "Untick every texture in the list."))
            choices.UntickAll();
        using (Lu.Disabled(totals.Ticked == 0))
        {
            ImGui.SameLine(0, Theme.S(18));
            ImGui.AlignTextToFramePadding();
            Lu.Hint("All ticked");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Theme.S(100));
            // Blank while the ticked textures differ.
            var size = totals.MaxSide is { } maxSide ? Array.IndexOf(SizeCaps, maxSide) : -1;
            if (Lu.Combo("##tickedsize", ref size, SizeCapLabels))
                choices.SetSize(SizeCaps[size]);
            Lu.Tooltip("Sets the size of every ticked texture.");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Theme.S(110));
            var format = totals.Format is { } common ? Array.IndexOf(Formats, common) : -1;
            if (Lu.Combo("##tickedformat", ref format, FormatLabels))
                choices.SetFormat(Formats[format]);
            Lu.Tooltip("Sets the format of every ticked texture.");
        }
    }

    private void DrawTextureRow(TextureChoices choices, TextureCandidate candidate)
    {
        ImGui.PushID(candidate.RelPath);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        using (Lu.Disabled(!candidate.Selectable))
        {
            var ticked = choices[candidate].Ticked;
            if (Lu.Checkbox("##tick", ref ticked))
                choices[candidate] = choices[candidate] with { Ticked = ticked };
        }
        ImGui.TableNextColumn();
        if (ImGui.Selectable($"{Path.GetFileName(candidate.RelPath)}##sel", ReferenceEquals(SelectedTexture, candidate)))
        {
            SelectedTexture = candidate;
            SelectedFinding = null;
        }
        Lu.Tooltip(candidate.Note is { } note ? $"{candidate.RelPath}\n{note}" : candidate.RelPath);
        ImGui.TableNextColumn();
        if (candidate.Unreadable is { } unreadable)
            ImGui.TextColored(Theme.Warn, unreadable);
        else
            ImGui.TextColored(Theme.Muted, $"{candidate.Info.Width}×{candidate.Info.Height} {TextureCost.FormatName(candidate.Info.Format)}");
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.Muted, Size(candidate.Length));
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.Faint, string.Join(", ", candidate.Uses.Select(u => u.Role.ToString()).Distinct()));
        using (Lu.Disabled(!candidate.Selectable))
        {
            ImGui.TableNextColumn();
            var planned = TextureCleanUp.PlannedSize(choices.JobOf(candidate));
            var resized = planned != (candidate.Info.Width, candidate.Info.Height);
            ImGui.SetNextItemWidth(resized ? Theme.S(64) : -1);
            var cap = Array.IndexOf(SizeCaps, choices[candidate].MaxSide);
            if (Lu.Combo("##cap", ref cap, SizeCapLabels))
                choices[candidate] = choices[candidate] with { MaxSide = SizeCaps[cap] };
            if (resized)
            {
                ImGui.SameLine();
                ImGui.TextColored(Theme.Muted, $"{planned.Width}×{planned.Height}");
            }
            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            var format = Array.IndexOf(Formats, choices[candidate].Format);
            if (Lu.Combo("##format", ref format, FormatLabels))
                choices[candidate] = choices[candidate] with { Format = Formats[format] };
            Lu.Tooltip("BC5 keeps only red and green, so it only suits index maps.");
        }
        ImGui.PopID();
    }

    private void StartTextureScan()
    {
        var graph = _session.Graph;
        var game = _host.GameData.VanillaFiles;
        _textures.Start(token => new TextureChoices(TextureCleanUp.Scan(graph, node => node.Origin == OriginKind.ModFile
            ? File.Exists(node.DiskPath) ? File.ReadAllBytes(node.DiskPath) : null
            : game.TryReadBytes(node.GamePath), token)));
        SelectedTexture = null;
    }

    private void StartTextureCleanUp(IReadOnlyList<TextureJob> jobs)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _textures.Clear();
        SelectedTexture = null;
        var progress = Check.OperationProgress;
        Check.StartOperation("Changing textures", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await TextureCleanUp.ApplyAsync(project, jobs, PenumbraConvert(host.PenumbraIpc), host.Backups, cacheRoot, host.Reloader,
                host.Configuration, progress, token).ConfigureAwait(false);
            var changed = Plural(result.Changed, "texture", "textures");
            var saved = result.BytesSaved >= 0 ? $"{Size(result.BytesSaved)} saved" : $"{Size(-result.BytesSaved)} larger";
            var message = (result.Cancelled ? $"Stopped after {changed}, {saved}" : $"Changed {changed}, {saved}")
                        + (result.Problems.Count > 0 ? $"; {result.Problems.Count} unchanged (hover for details)." : ".")
                        + (result.NotReloaded ? " Penumbra didn't reload the mod; reload it there." : string.Empty) + Unrecorded(result.Unrecorded);
            return (result.Problems.Count == 0 || result.Changed > 0, result.Problems.Count > 0 ? $"{message}\n{string.Join("\n", result.Problems)}" : message);
        }, checkAfter: false);
    }

    /// <summary>Penumbra's texture conversion, asked on the framework thread; the conversion itself runs where Penumbra puts it.</summary>
    private static TexConvert PenumbraConvert(PenumbraIpcService ipc) => async (input, output, type, mipMaps) =>
    {
        var work = StudioServices.Framework.RunOnTick(() =>
            ipc.ConvertTextureFile(input, output, (int)type, mipMaps) ?? Task.FromException(new IOException("Penumbra could not convert the texture.")));
        if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromMinutes(5))).ConfigureAwait(false) != work)
            throw new TimeoutException("Penumbra took too long to convert the texture.");
        await work.ConfigureAwait(false);
    };

    internal static string Size(long bytes)
        => bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):0.#} MiB" : bytes >= 1 << 10 ? $"{bytes / 1024.0:0.#} KiB" : $"{Math.Max(0, bytes)} B";
}
