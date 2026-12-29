using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.UI;
using LocalWidgets = InstantEdit.Ui.LocalWidgets;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// An item picked on the left, as what it marks in the whole mod's view: the option and game path of
/// each file it makes, or, while those are not known, the entries it is made of.
/// </summary>
internal sealed record FilesItem(uint Key, IReadOnlyList<(OptionRef Option, string GamePath)>? Files, IReadOnlyList<string> Roots);

/// <summary>
/// The Files half of the Set-up view: every file in the mod's folder as nodes, whatever is picked on
/// the left. That pick only marks its files. A node says which options use its file and leads to each
/// of them; the changes made here are replacing a model or material, wherever it is used, and removing
/// a file no option uses, through Check's own fix.
/// </summary>
internal sealed partial class ResourceTreeView
{
    private const string FilesMenuId = "##filesnodemenu";
    private const string RemoveUnusedId = "Remove unused file##removeunused";

    /// <summary>The unused file the removal popup asks about.</summary>
    private UnusedFile? _removeUnused;

    // The whole mod's scene, built again only when the mod, the collection's picks or the pick on the left change.
    private FilesScene? _files;
    private ResourceGraph? _filesGraph;
    private int _filesSession = -1;
    private int _filesSettings = -1;
    private string? _filesPick;
    private FilesItem? _filesItem;

    /// <summary>The pick whose first file was last brought into view.</summary>
    private string? _shownPick;

    /// <param name="item">The item picked on the left; null when an entry, or nothing, is picked there.</param>
    public void DrawFiles(LiveFocus focus, FilesItem? item)
    {
        var project = _session.Project;
        if (project == null || ReferenceEquals(_session.Graph, ResourceGraph.Empty))
        {
            ShowsNodes = false;
            Lu.HintWrapped("Reading mod files");
            return;
        }

        var files = FilesFor(project, item);
        var scene = files.Scene;
        ShowsNodes = scene.Cards.Count > 0;
        SyncFolds(project);
        if (scene.Find(focus.File) == null)
            focus.File = null;

        // A new pick on the left: its first file comes into view.
        if (_shownPick != _filesPick)
        {
            _shownPick = _filesPick;
            if (FirstMarked(scene) is { } marked)
                _canvas.ScrollTo(marked);
        }

        if (_session.PendingReveal is { Kind: TargetKind.Resource } reveal)
        {
            if (reveal.IsResourceRoot)
            {
                _session.TakeScrollRequest(reveal);   // an entry was picked: its files are marked
            }
            else if (files.Find(reveal.Path, OptionRef.Parse(reveal.Option)) is { } wanted)
            {
                if (_session.TakeScrollRequest(reveal))
                {
                    focus.File = wanted;
                    _canvas.Reveal(scene, wanted);
                }
            }
            else if (_session.Graph.Find(reveal) != null)
            {
                // A file the mod only uses (the game's, a missing one) has no node here: its entry shows it.
                focus.Files = false;
            }
        }

        var header = new NodeHeaderSpec("Every file in the mod") { Detail = $"{scene.Cards.Count} file(s) · {files.UnusedCount} not used" };
        if (NodeHeader.Draw(_canvas, scene, header))
            focus.File = null;

        var result = _canvas.Draw("##files", scene, focus.File, card => FilesSpec(card, files, project), null, scene.Note);
        if ((result.Clicked ?? result.Navigated) is { } picked)
            focus.File = picked;
        if (scene.Find(result.DoubleClicked) is { } twice && scene.Children(twice).Any())
            _canvas.SetFolded(scene, twice, !_canvas.IsFolded(scene, twice));
        if ((result.RightClicked ?? result.Menu) is { } menu)
        {
            focus.File = menu;
            _menuCard = menu;
            _openPopup = FilesMenuId;
        }
        if (result.BackgroundClicked)
            focus.File = null;
        if (scene.Find(result.Delete)?.Tag is UnusedFile gone)
            AskRemoveUnused(gone);

        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }
        DrawFilesMenu(focus, files, project);
        DrawRemoveUnused(project);
    }

    /// <summary>Why an unused file can't be removed now, in Check's words for its Apply; null when it can.</summary>
    private string? UnusedRemoveBlock()
        => _editor.Check.Busy ? "Wait until the current check or operation finishes."
            : _editor.EntriesBlock is { } entries ? entries
            : _editor.Sync.Busy ? RepairApplier.BusyReason
            : !_host.PenumbraIpc.IsAvailable ? "Penumbra is not available."
            : null;

    /// <summary>Asks before deleting a file no option uses.</summary>
    private void AskRemoveUnused(UnusedFile file)
    {
        if (UnusedRemoveBlock() is { } block)
        {
            _session.Notify(block, Severity.Warning);
            return;
        }
        _removeUnused = file;
        _openPopup = RemoveUnusedId;
    }

    private void DrawRemoveUnused(ModProject project)
    {
        if (!ImGui.BeginPopupModal(RemoveUnusedId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        if (_removeUnused is not { } file)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var key = Confirm.Keys();
        ImGui.TextUnformatted($"Delete {Path.GetFileName(file.RelPath)} from the mod folder?");
        ImGui.TextColored(Theme.Muted, file.RelPath);
        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, "No option uses it. It is backed up first.");
        ImGui.Spacing();
        var block = UnusedRemoveBlock();
        bool confirmed;
        using (Lu.Disabled(block != null))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            confirmed = ImGui.Button("Delete", new Vector2(Theme.S(110), 0));
            ImGui.PopStyleColor();
            if (block != null)
                Lu.Tooltip(block);
        }
        if (confirmed)
        {
            RemoveUnused(project, file);
            _removeUnused = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || key == DialogKey.Cancel)
        {
            _removeUnused = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    /// <summary>
    /// Check's own fix for an unused file (<see cref="ModCheck.UnusedFileReport"/>), applied as Check applies
    /// its fixes: backed up, deleted, Penumbra told, and a new check asked for.
    /// </summary>
    private void RemoveUnused(ModProject project, UnusedFile file)
    {
        _editor.Flush();
        var report = ModCheck.UnusedFileReport(project.FolderPath, file);
        if (RepairApplier.WhyNot(project, report, _editor.Sync.Busy, _host.PenumbraIpc.IsAvailable, false, _editor.IsReplacing) is { } why)
        {
            _session.Notify(why, Severity.Warning);
            return;
        }
        var selection = new RepairSelection(report);
        selection.Set(report.Repairs[0].Id, true);
        var host = _host;
        var session = _session;
        var name = Path.GetFileName(file.RelPath);
        _editor.Check.StartOperation("Removing an unused file", async token =>
        {
            if (BackupFolder.TryResolve(() => host.CacheRoot, out var problem) is not { } cacheRoot)
                return (false, problem);
            var result = await RepairApplier.ApplyAsync(project, report, selection, host.Backups, cacheRoot, host.Reloader, host.Configuration, token,
                CheckView.OnFramework).ConfigureAwait(false);
            // The fix deletes nothing where the file changed since it was listed, and a locked file goes later.
            var (text, severity) = !result.Ok ? (result.Message, Severity.Error)
                : result.Deleted > 0 ? ($"Removed {name} from the mod.", Severity.Info)
                : result.Pending > 0 ? ($"{name} is locked and will be removed later.", Severity.Warning)
                : ($"{name} has changed and was not removed.", Severity.Warning);
            if (result.Unrecorded)
                (text, severity) = ($"{text} {ModBackupStore.NotSaved}", Severity.Warning);
            await CheckView.OnFramework(() => session.Notify(text, severity)).ConfigureAwait(false);
            return (result.Ok, result.Message);
        }, checkAfter: true);
    }

    /// <summary>The whole mod's scene with the files of the pick on the left marked.</summary>
    private FilesScene FilesFor(ModProject project, FilesItem? item)
    {
        var precedence = PrecedenceOf(project);
        var graph = _session.Graph;
        var scope = item == null && _session.Selection is { Kind: TargetKind.Resource, Root.Length: > 0 } selected ? selected.Root : null;
        var pick = item != null ? $"item:{item.Key}" : scope != null ? "scope:" + scope : string.Empty;
        if (_files == null || !ReferenceEquals(_filesGraph, graph) || _filesSession != _session.Revision
            || _filesSettings != _editor.Settings.Revision || _filesPick != pick || !ReferenceEquals(_filesItem, item))
        {
            var source = SourceOf(project, precedence);
            var marks = item == null ? FilePick.ForScope(scope, source)
                : item.Files != null ? FilePick.ForFiles(pick, item.Files)
                : FilePick.ForRoots(pick, item.Roots, graph);
            _files         = FileSceneBuilder.ForMod(source, marks);
            _filesGraph    = graph;
            _filesSession  = _session.Revision;
            _filesSettings = _editor.Settings.Revision;
            _filesPick     = pick;
            _filesItem     = item;
        }
        return _files;
    }

    /// <summary>The first marked node, in the order the chains are laid out.</summary>
    private static string? FirstMarked(NodeScene scene)
    {
        if (!scene.HasMarks)
            return null;
        foreach (var top in scene.Tops)
            if (scene.Find(top) is { } card && scene.Subtree(card).FirstOrDefault(inside => inside.Marked) is { } marked)
                return marked.Id;
        return null;
    }

    private static string? DiskPathOf(NodeCard card, ModProject project) => card.Tag switch
    {
        ResourceNode node => node.DiskPath,
        UnusedFile file   => Path.Combine(project.FolderPath, file.RelPath.Replace('/', Path.DirectorySeparatorChar)),
        _                 => null,
    };

    /// <summary>The entry of a place that names a file: "Go to" opens that place with it picked.</summary>
    private static ResourceNode? EntryIn(IReadOnlyList<ResourceNode> entries, NodePlace place)
        => entries.FirstOrDefault(entry => ResourceGraph.OptionRootId(entry.Option) == place.Key);

    /// <summary>Leaves the Files half for a place using a file, with the file picked there.</summary>
    private void LeaveFor(LiveFocus focus, NodePlace place, ResourceNode entry)
    {
        focus.Files = false;
        GoTo(place, entry);
    }

    /// <summary>
    /// Puts a local file in place of a model or material of the whole mod's view: everywhere it is used, as the node stands
    /// for the file. One entry's file goes the way an option's view replaces it, which also knows its set-up.
    /// </summary>
    private void ReplaceInFiles(ResourceNode node, IReadOnlyList<ResourceNode> entries, string source)
    {
        if (entries.Count > 1 && ResourceKinds.Accepts(node.GamePath, source))
            _session.ReplaceFileEverywhere(node.RelPath, source);
        else
            _actions.Replace(node, source);
    }

    private void BrowseInFiles(ResourceNode node, IReadOnlyList<ResourceNode> entries)
        => LocalWidgets.Dialogs.OpenFileDialog($"Replace {node.FileName}", ResourceKinds.DialogFilter(node.GamePath), (ok, paths) =>
        {
            if (ok && paths.Count > 0)
                ReplaceInFiles(node, entries, paths[0]);
        }, 1);

    /// <summary>What a node of the whole mod shows: its badges, thumbnail and issue mark. A model or material takes a file; none starts a drag.</summary>
    private NodeSpec? FilesSpec(NodeCard card, FilesScene files, ModProject project)
    {
        if (card.Tag is UnusedFile stray)
        {
            Action<float>? preview = null;
            if (ShowThumbs && card.Kind == NodeKind.Texture && DiskPathOf(card, project) is { } disk)
                preview = side => _thumbs.DrawFile(disk, side);
            return new NodeSpec
            {
                Chips     = NodeChips.For(card, files.Scene, _canvas.State),
                IconColor = Theme.Faint,
                DrawThumb = preview,
                Tooltip   = stray.RelPath,
            };
        }
        if (card.Tag is not ResourceNode node)
            return null;

        // One file can be several entries (an option each): a problem with any of them shows on its node.
        Severity? worst = null;
        var texts = new List<string>();
        var entries = files.EntriesOf(card.Id);
        foreach (var entry in entries)
        {
            var (severity, text) = MarkOf(entry);
            if (severity != null && (worst == null || severity.Value > worst.Value))
                worst = severity;
            if (text != null && !texts.Contains(text))
                texts.Add(text);
        }

        return new NodeSpec
        {
            Chips     = NodeChips.For(card, files.Scene, _canvas.State),
            Icon      = ResourceStyle.Icon(node.Kind),
            IconColor = ResourceStyle.OriginColor(node.Origin),
            DrawThumb = NodeThumb(node),
            Issue     = worst,
            IssueText = texts.Count > 0 ? string.Join("\n", texts) : null,
            Drop      = NodeActions.ReplacesInFiles(node)
                ? new FileDropRule(p => FileDrop.RejectForResource(p, node.GamePath), p => ReplaceInFiles(node, entries, p.Files[0])) : null,
            Tooltip   = $"{node.RelPath}\n{node.GamePath}\n{Details(node)}",
        };
    }

    /// <summary>A node's menu in the whole mod's view: where its file is, and the way to each place using it.</summary>
    private void DrawFilesMenu(LiveFocus focus, FilesScene files, ModProject project)
    {
        if (!ImGui.BeginPopup(FilesMenuId))
            return;
        var scene = files.Scene;
        if (scene.Find(_menuCard) is not { } card)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var entries = files.EntriesOf(card.Id);
        var disk = DiskPathOf(card, project);
        var menu = NodeActions.Without(NodeActions.For(card, scene, _canvas.State), item => item.Action switch
        {
            NodeAction.CopyGamePath   => entries.Count == 0,
            NodeAction.ShowInExplorer => disk == null || !File.Exists(disk),
            NodeAction.GoTo           => item.Place == null || EntryIn(entries, item.Place) == null,
            _                         => false,
        });

        ImGui.TextColored(Theme.Muted, card.Title);
        if (menu.Count > 0)
            ImGui.Separator();
        foreach (var item in menu)
        {
            var label = NodeActions.Label(item);
            switch (item.Action)
            {
                case NodeAction.Separator:
                    ImGui.Separator();
                    break;
                case NodeAction.CopyGamePath:
                    if (ImGui.MenuItem(label))
                        ImGui.SetClipboardText(entries[0].GamePath);
                    break;
                case NodeAction.ShowInExplorer:
                    if (ImGui.MenuItem(label))
                        ShowInExplorer(disk!);
                    break;
                case NodeAction.GoTo:
                    if (ImGui.MenuItem(label))
                        LeaveFor(focus, item.Place!, EntryIn(entries, item.Place!)!);
                    break;
                case NodeAction.ReplaceWithOwnFile when card.Tag is ResourceNode replaced:
                    if (ImGui.MenuItem(label))
                        BrowseInFiles(replaced, entries);
                    if (NodeRules.FileDropHint(card, scene) is { } hint)
                        Lu.Tooltip(hint);
                    break;
                case NodeAction.RemoveFromMod when card.Tag is UnusedFile unused:
                    var block = UnusedRemoveBlock();
                    ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                    if (ImGui.MenuItem(label, string.Empty, false, block == null))
                        AskRemoveUnused(unused);
                    ImGui.PopStyleColor();
                    if (block != null)
                        Lu.Tooltip(block);
                    break;
                case NodeAction.Fold or NodeAction.Unfold:
                    if (ImGui.MenuItem(label))
                        _canvas.SetFolded(scene, card, item.Action == NodeAction.Fold);
                    break;
            }
        }
        ImGui.EndPopup();
    }

    /// <summary>The inspector of the Files half: the file picked there, the options using it and the way to each.</summary>
    public void DrawFilesInspector(LiveFocus focus)
    {
        if (_session.Project is not { } project || _files is not { } files || files.Scene.Find(focus.File) is not { } card)
        {
            Lu.HintWrapped("Select a file to see which options use it.");
            return;
        }

        var entries = files.EntriesOf(card.Id);
        var node = card.Tag as ResourceNode;
        var unused = card.Tag as UnusedFile;
        var disk = DiskPathOf(card, project);

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(card.Title);
        if (node != null)
            ResourceStyle.BadgeItem(new Badge(ResourceKinds.Label(node.Kind), Theme.Accent));
        else
            ResourceStyle.BadgeItem(new Badge("not used", Theme.Warn, "No option of the mod uses this file."));
        ImGui.Separator();
        ImGui.Spacing();

        var thumb = node != null ? NodeThumb(node) : null;
        if (node == null && ShowThumbs && card.Kind == NodeKind.Texture && disk != null)
            thumb = side => _thumbs.DrawFile(disk, side);
        if (thumb != null)
        {
            thumb(Math.Min(Theme.S(200), ImGui.GetContentRegionAvail().X));
            ImGui.Spacing();
        }

        int row = 0;
        foreach (var path in entries.Select(entry => entry.GamePath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ImGui.PushID(row++);
            Lu.LabeledValue("Game path", path, "Where the game loads it from.");
            ImGui.PopID();
        }
        Lu.LabeledValue("Mod path", node?.RelPath ?? unused?.RelPath ?? string.Empty, "The file inside the mod folder.");
        if (disk != null && File.Exists(disk))
        {
            Lu.Label(string.Empty);
            if (ImGui.SmallButton("Show in Explorer"))
                ShowInExplorer(disk);
        }
        if (NodeActions.ReplacesInFiles(node))
        {
            Lu.Label(string.Empty);
            if (ImGui.SmallButton("Replace with your own file"))
                BrowseInFiles(node!, entries);
            if (NodeRules.FileDropHint(card, files.Scene) is { } hint)
                Lu.Tooltip(hint);
        }
        if (node?.Texture is { } texture)
            Lu.LabeledValue("Format", $"{texture.FormatName} · {texture.Size} · {texture.MipCount} mip(s)");
        long size = node?.Size ?? unused?.Size ?? -1;
        if (size >= 0)
            Lu.LabeledValue("Size", FormatSize(size));

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("Used in options");
        if (card.UsedBy is not { Count: > 0 } places)
        {
            ImGui.TextColored(Theme.Warn, "None");
            ImGui.Spacing();
            if (Lu.IconTextButton(FontAwesomeIcon.Stethoscope, "Open Check", "Check lists unused files and can delete them."))
                _session.GoToView(StudioView.Check);
            if (unused != null)
            {
                ImGui.SameLine();
                var block = UnusedRemoveBlock();
                using (Lu.Disabled(block != null))
                {
                    if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove from mod", block ?? "Deletes the file, backed up first."))
                        AskRemoveUnused(unused);
                }
            }
            return;
        }

        var settings = _editor.Settings;
        foreach (var place in places)
        {
            ImGui.PushID(place.Key);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(place.Label);
            if (place.On is { } on)
            {
                ImGui.SameLine();
                ResourceStyle.BadgeItem(new Badge(on ? "in use" : "off", on ? Theme.Good : Theme.Faint,
                    on ? $"Currently active in {settings.Collection}." : $"Not active in {settings.Collection}."));
            }
            if (EntryIn(entries, place) is { } entry)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Go to"))
                    LeaveFor(focus, place, entry);
                Lu.Tooltip("Open this option with the file picked.");
            }
            ImGui.PopID();
        }
    }
}
