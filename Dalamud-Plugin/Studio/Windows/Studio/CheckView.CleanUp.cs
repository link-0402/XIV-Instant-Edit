using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    private Task<IReadOnlyList<TextureCandidate>>? _textureScan;
    private IReadOnlyList<TextureCandidate>? _textures;
    private readonly Dictionary<string, (bool Ticked, int Format, int Cap)> _textureChoices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The texture picked in Clean up, for the inspector.</summary>
    internal TextureCandidate? SelectedTexture { get; private set; }

    // Why the last scan of each list failed, shown instead of an empty list.
    private string? _texturesError, _locationsError, _duplicatesError;
    private int _listsMadeAt;

    /// <summary>Lists made before an operation finished (a restore, another clean-up) are out of date: they are dropped.</summary>
    private void DropListsAfterOperations()
    {
        if (Check.OperationsDone == _listsMadeAt)
            return;
        _listsMadeAt = Check.OperationsDone;
        _textures = null;
        _locations = null;
        _duplicates = null;
        _texturesError = _locationsError = _duplicatesError = null;
        SelectedTexture = null;
    }

    private static string? ScanError(Task scan) => scan.IsFaulted ? $"Could not read the files: {scan.Exception?.GetBaseException().Message}" : null;

    partial void DrawMoreTabs()
    {
        DropListsAfterOperations();
        if (ImGui.BeginTabItem("Clean up###cleanup"))
        {
            DrawTextures();
            ImGui.Spacing();
            DrawLocations();
            ImGui.Spacing();
            DrawDuplicates();
            ImGui.EndTabItem();
        }
    }

    // ── Duplicate files ──────────────────────────────────────────────────────

    private Task<IReadOnlyList<DuplicateSet>>? _duplicateScan;
    private IReadOnlyList<DuplicateSet>? _duplicates;

    private void DrawDuplicates()
    {
        if (_duplicateScan is { IsCompleted: true } scan)
        {
            _duplicateScan = null;
            _duplicates = scan.IsCompletedSuccessfully ? scan.Result : null;
            _duplicatesError = ScanError(scan);
        }
        if (!ImGui.CollapsingHeader("Duplicate files###duplicates"))
            return;
        Lu.HintWrapped("Merges duplicate files into one copy and backs up the originals.");
        using (Lu.Disabled(_duplicateScan != null || Check.Busy || _session.Project == null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Search, _duplicates == null ? "Find duplicates" : "Look again##duplicates", "Scan the mod for identical files."))
                StartDuplicateScan();
        }
        if (_duplicateScan != null)
        {
            ImGui.SameLine();
            Lu.Hint("Comparing files");
        }
        if (_duplicatesError is { } duplicatesError)
            ImGui.TextColored(Theme.Bad, duplicatesError);
        if (_duplicates is not { } sets)
            return;
        if (sets.Count == 0)
        {
            Lu.Hint("No duplicate files found.");
            return;
        }
        var bytes = sets.Sum(s => s.BytesFreed);
        ImGui.TextUnformatted($"{sets.Sum(s => s.Others.Count)} duplicate file{(sets.Sum(s => s.Others.Count) == 1 ? string.Empty : "s")}, {Size(bytes)}.");
        foreach (var set in sets.Take(8))
        {
            ImGui.TextColored(Theme.Muted, set.Keeper);
            Lu.Tooltip("Kept. Also used for:\n" + string.Join("\n", set.Others));
        }
        if (sets.Count > 8)
            Lu.Hint($"and {sets.Count - 8} more");

        var why = Check.Busy ? "Wait until the current change finishes."
            : _editor.Sync.Busy ? Services.Check.RepairApplier.BusyReason
            : _editor.IsReplacing ? Services.Project.ModEditor.ReplacingReason
            : _editor.IsMoving ? Services.Project.ModEditor.MovingReason
            : !_host.PenumbraIpc.IsAvailable ? "Penumbra is not available."
            : null;
        using (Lu.Disabled(why != null))
        {
            bool removeClicked = Lu.PrimaryButton("Remove duplicates", FontAwesomeIcon.Clone, width: Theme.S(200));
            Lu.Tooltip(why ?? "Point every redirection at one copy, then delete the others.");
            if (removeClicked)
                StartDuplicates(sets);
        }
    }

    private void StartDuplicateScan()
    {
        if (_session.Project is not { } project)
            return;
        var meta = project.Meta.Clone();
        var folder = project.FolderPath;
        var ledger = FileLocations.LedgerKeys(project);
        _duplicatesError = null;
        _duplicateScan = Task.Run(() => DuplicateFiles.Scan(meta, folder, ledger, System.Threading.CancellationToken.None));
    }

    private void StartDuplicates(IReadOnlyList<DuplicateSet> sets)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _duplicates = null;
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
            return (true, message + ".");
        }, checkAfter: true);
    }

    // ── File locations ───────────────────────────────────────────────────────

    private Task<LocationPlan>? _locationScan;
    private LocationPlan? _locations;

    private void DrawLocations()
    {
        if (_locationScan is { IsCompleted: true } scan)
        {
            _locationScan = null;
            _locations = scan.IsCompletedSuccessfully ? scan.Result : null;
            _locationsError = ScanError(scan);
        }
        if (!ImGui.CollapsingHeader("File locations###locations"))
            return;
        Lu.HintWrapped("Moves the mod's files to where Penumbra keeps them and backs up the old ones.");
        using (Lu.Disabled(_locationScan != null || Check.Busy || _session.Project == null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Search, _locations == null ? "Preview moves" : "Look again##locations", "Show which files would move without changing anything."))
                StartLocationScan();
        }
        if (_locationsError is { } locationsError)
            ImGui.TextColored(Theme.Bad, locationsError);
        if (_locations is not { } plan)
            return;
        if (plan.Moves.Count == 0 && plan.Obsolete.Count == 0)
        {
            Lu.Hint("Everything is where Penumbra keeps it.");
            return;
        }
        ImGui.TextUnformatted($"{plan.Moves.Count} file{(plan.Moves.Count == 1 ? string.Empty : "s")} to move, {plan.Obsolete.Count} unused file{(plan.Obsolete.Count == 1 ? string.Empty : "s")} to remove.");
        foreach (var move in plan.Moves.Take(8))
            ImGui.TextColored(Theme.Faint, $"{move.FromRel}  to  {move.ToRel}");
        if (plan.Moves.Count > 8)
            Lu.Hint($"and {plan.Moves.Count - 8} more");

        var why = Check.Busy ? "Wait until the current change finishes."
            : _editor.Sync.Busy ? Services.Check.RepairApplier.BusyReason
            : _editor.IsReplacing ? Services.Project.ModEditor.ReplacingReason
            : _editor.IsMoving ? Services.Project.ModEditor.MovingReason
            : !_host.PenumbraIpc.IsAvailable ? "Penumbra is not available."
            : null;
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
        _locationsError = null;
        _locationScan = Task.Run(() => FileLocations.Plan(meta, folder, ledger));
    }

    private void StartLocations(LocationPlan plan)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _locations = null;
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
            return (true, message + ".");
        }, checkAfter: true);
    }

    private void DrawTextures()
    {
        if (_textureScan is { IsCompleted: true } scan)
        {
            _textureScan = null;
            _textures = scan.IsCompletedSuccessfully ? scan.Result : null;
            _texturesError = ScanError(scan);
            _textureChoices.Clear();
            foreach (var candidate in _textures ?? Array.Empty<TextureCandidate>())
                _textureChoices[candidate.RelPath] = (candidate.Preselected, 0, 0);
        }

        if (!ImGui.CollapsingHeader("Textures###textures", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        Lu.HintWrapped("Shrinks and compresses textures, checks the results, and backs up the originals.");
        using (Lu.Disabled(_textureScan != null || Check.Busy || ReferenceEquals(_session.Graph, ResourceGraph.Empty)))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Search, _textures == null ? "Find textures" : "Look again##textures", "List the mod's textures and how its materials use them."))
                StartTextureScan();
        }
        if (_textureScan != null)
        {
            ImGui.SameLine();
            Lu.Hint("Reading textures");
        }
        if (_texturesError is { } texturesError)
            ImGui.TextColored(Theme.Bad, texturesError);
        if (_textures is not { } textures)
            return;
        if (textures.Count == 0)
        {
            Lu.Hint("The mod has no textures of its own.");
            return;
        }

        if (ImGui.BeginTable("##textures", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new System.Numerics.Vector2(-1, Math.Min(ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() * 2, Theme.S(26) * (textures.Count + 1) + Theme.S(8)))))
        {
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, Theme.S(24));
            ImGui.TableSetupColumn("Texture");
            ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthFixed, Theme.S(110));
            ImGui.TableSetupColumn("Used as", ImGuiTableColumnFlags.WidthFixed, Theme.S(90));
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, Theme.S(100));
            ImGui.TableSetupColumn("Format", ImGuiTableColumnFlags.WidthFixed, Theme.S(110));
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var candidate in textures)
            {
                ImGui.PushID(candidate.RelPath);
                var choice = _textureChoices.GetValueOrDefault(candidate.RelPath);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                using (Lu.Disabled(!candidate.Selectable))
                {
                    var ticked = choice.Ticked;
                    if (ImGui.Checkbox("##tick", ref ticked))
                        _textureChoices[candidate.RelPath] = choice with { Ticked = ticked };
                }
                ImGui.TableNextColumn();
                if (ImGui.Selectable($"{Path.GetFileName(candidate.RelPath)}##sel", ReferenceEquals(SelectedTexture, candidate)))
                {
                    SelectedTexture = candidate;
                    SelectedFinding = null;
                }
                Lu.Tooltip(candidate.Note is { } note ? $"{candidate.RelPath}\n{note}" : candidate.RelPath);
                ImGui.TableNextColumn();
                ImGui.TextColored(Theme.Muted, $"{candidate.Info.Width}×{candidate.Info.Height} {TextureCost.FormatName(candidate.Info.Format)}");
                ImGui.TableNextColumn();
                ImGui.TextColored(Theme.Faint, string.Join(", ", candidate.Uses.Select(u => u.Role.ToString()).Distinct()));
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1);
                var cap = choice.Cap;
                if (Lu.Combo("##cap", ref cap, SizeCapLabels))
                    _textureChoices[candidate.RelPath] = (_textureChoices[candidate.RelPath].Ticked, choice.Format, cap);
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1);
                var format = choice.Format;
                if (Lu.Combo("##format", ref format, FormatLabels))
                    _textureChoices[candidate.RelPath] = (_textureChoices[candidate.RelPath].Ticked, format, _textureChoices[candidate.RelPath].Cap);
                Lu.Tooltip("BC5 keeps only red and green, so it only suits index maps.");
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        var jobs = textures.Where(c => c.Selectable && _textureChoices.GetValueOrDefault(c.RelPath).Ticked)
            .Select(c =>
            {
                var choice = _textureChoices[c.RelPath];
                var cap = SizeCaps[choice.Cap];
                return new TextureJob(c, Formats[choice.Format], cap == 0 ? int.MaxValue : cap);
            })
            .ToList();
        var unwritable = jobs.Select(j => (j.Candidate, Reason: TextureCleanUp.WhyNotFormat(j.Candidate.Info, j.Format))).FirstOrDefault(j => j.Reason != null);
        var why = jobs.Count == 0 ? "Tick the textures to change."
            : unwritable.Reason is { } formatReason ? $"{Path.GetFileName(unwritable.Candidate.RelPath)}: {formatReason}"
            : Check.Busy ? "Wait until the current change finishes."
            : _editor.Sync.Busy ? Services.Check.RepairApplier.BusyReason
            : _editor.IsReplacing ? Services.Project.ModEditor.ReplacingReason
            : _editor.IsMoving ? Services.Project.ModEditor.MovingReason
            : !_host.PenumbraIpc.CanConvertTextures ? "Penumbra is not available to convert textures."
            : null;
        using (Lu.Disabled(why != null))
        {
            bool changeClicked = Lu.PrimaryButton(jobs.Count == 1 ? "Change 1 texture" : $"Change {jobs.Count} textures", FontAwesomeIcon.Compress, width: Theme.S(200));
            Lu.Tooltip(why ?? "Back up each texture, convert it, check the result, and replace it only if it passes.");
            if (changeClicked)
                StartTextureCleanUp(jobs);
        }
    }

    private void StartTextureScan()
    {
        var graph = _session.Graph;
        var game = _host.GameData.VanillaFiles;
        _texturesError = null;
        _textureScan = Task.Run(() => TextureCleanUp.Scan(graph, node => node.Origin == OriginKind.ModFile
            ? File.Exists(node.DiskPath) ? File.ReadAllBytes(node.DiskPath) : null
            : game.TryReadBytes(node.GamePath)));
        SelectedTexture = null;
    }

    private void StartTextureCleanUp(IReadOnlyList<TextureJob> jobs)
    {
        if (_session.Project is not { } project)
            return;
        _editor.Flush();
        var host = _host;
        _textures = null;
        SelectedTexture = null;
        var progress = Check.OperationProgress;
        Check.StartOperation("Changing textures", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await TextureCleanUp.ApplyAsync(project, jobs, PenumbraConvert(host.PenumbraIpc), host.Backups, cacheRoot, host.Reloader,
                host.Configuration, progress, token).ConfigureAwait(false);
            var message = $"Changed {result.Changed} texture{(result.Changed == 1 ? string.Empty : "s")}, {Size(result.BytesSaved)} saved"
                        + (result.Problems.Count > 0 ? $"; {result.Problems.Count} unchanged (hover for details)." : ".");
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

    private static string Size(long bytes)
        => bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):0.#} MiB" : bytes >= 1 << 10 ? $"{bytes / 1024.0:0.#} KiB" : $"{Math.Max(0, bytes)} B";
}
