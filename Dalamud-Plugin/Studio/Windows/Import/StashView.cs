using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Stash;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Import;

/// <summary>
/// The import window's file stash: every extraction under the output folder, every folder Blender
/// saved models into, and every folder of loose files the user opened, on the left; the picked one's
/// files on the right, by kind and, for textures, by purpose. Every row drags onto a
/// texture or model tile of the build window or a mod window; a material's textures can also be
/// put into the build window's selected material in one go. Folders can be merged to read as one
/// (a model in one, its textures in another), here and when a model's materials are set up.
/// </summary>
internal sealed class StashView
{
    private const string ConfirmRemoveId = "Remove this extraction?##StashRemove";
    private const string MergePopupId = "##StashMerge";

    private static readonly (StashKind Kind, string Label, FontAwesomeIcon Icon)[] Tabs =
    {
        (StashKind.Model,     "Models",     FontAwesomeIcon.Cube),
        (StashKind.Texture,   "Textures",   FontAwesomeIcon.Image),
        (StashKind.Material,  "Materials",  FontAwesomeIcon.Palette),
        (StashKind.Animation, "Animations", FontAwesomeIcon.Running),
        (StashKind.Other,     "Other",      FontAwesomeIcon.File),
    };

    private static readonly TexturePurpose[] PurposeOrder =
        { TexturePurpose.Diffuse, TexturePurpose.Normal, TexturePurpose.Mask, TexturePurpose.Occlusion, TexturePurpose.Emission, TexturePurpose.Matcap, TexturePurpose.Other };

    private readonly StudioHost _host;
    private readonly TextureThumbnailCache _thumbnails;

    /// <summary>The cache's package-imports, where Blender saves its models whatever output folder is picked; null without a cache.</summary>
    private readonly string? _blenderDir;

    private IReadOnlyList<string> _folders = Array.Empty<string>();
    private IReadOnlyList<string> _opened = Array.Empty<string>();

    /// <summary>The merged groups of listed folders, worked out when the folders are listed.</summary>
    private IReadOnlyList<IReadOnlyList<string>> _merged = Array.Empty<IReadOnlyList<string>>();

    /// <summary>The folders merged with the one shown, whose files it shows too.</summary>
    private IReadOnlyList<string> _partners = Array.Empty<string>();

    /// <summary>The folder whose Merge button was clicked, for the merge picker.</summary>
    private string? _pendingMerge;
    private bool _openMerge;

    /// <summary>Lists the output folder once its path has stopped changing, not on every keystroke in its field.</summary>
    private readonly SettledInput _listing = new(TimeSpan.FromMilliseconds(400));
    private string? _folder;
    private StashManifest? _manifest;

    /// <summary>What Blender wrote since the folders were listed and the shown one read; looked at every couple of seconds.</summary>
    private readonly StashWatch _watch = new();
    private DateTime _checkedAt;

    /// <summary>Whether Blender alone made the folder shown, for its header.</summary>
    private bool _fromBlender;

    /// <summary>A folder without stash.json being scanned off the render thread; an opened folder can hold thousands of files.</summary>
    private Task<StashManifest?>? _scan;

    /// <summary>Whether <see cref="_scan"/> reads the shown folder again: its rows stay up meanwhile, and the tab stays.</summary>
    private bool _again;
    private StashKind _tab = StashKind.Texture;
    private string _search = string.Empty;
    private string? _pendingRemove;
    private bool _openRemove;
    private string _message = string.Empty;

    /// <summary>Rows marked to be dragged together, in the order they were marked: files of one kind only.</summary>
    private readonly StashMarks _marked = new();

    /// <summary>When Send to Blender was last clicked, so only that send's answer shows.</summary>
    private DateTimeOffset? _sendStarted;

    /// <summary>The markable rows in the order drawn: last frame's, for Shift + click ranges, and this frame's.</summary>
    private List<(string File, StashKind Kind)> _lastOrder = new();
    private List<(string File, StashKind Kind)> _rowOrder = new();

    public StashView(StudioHost host, TextureThumbnailCache thumbnails, string? blenderDir)
    {
        _host = host;
        _thumbnails = thumbnails;
        _blenderDir = blenderDir;
    }

    /// <summary>The extraction shown, or null.</summary>
    public string? Folder => _folder;

    /// <summary>Whether the stash has anything to show: an extraction in the output folder, a folder Blender saved into, or an opened folder.</summary>
    public bool HasFolders(string outputDir)
    {
        EnsureListed(outputDir);
        return _folders.Count > 0 || _opened.Count > 0;
    }

    /// <summary>Shows <paramref name="folder"/>, read again from disk.</summary>
    public void Show(string folder)
    {
        _folder = folder;
        _watch.Showing(folder);
        _fromBlender = StashFolders.IsFromBlender(folder);
        var partners = _partners = StashFolders.PartnersOf(_merged, folder);
        _manifest = partners.Count == 0 ? Read(folder) : null;
        _scan = _manifest == null ? Task.Run(() => SafeScan(folder, partners)) : null;
        _again = false;
        _listing.Invalidate();   // the list may have gained it
        _message = string.Empty;
        _marked.Clear();
        _exists.Clear();
        _imageCounts.Clear();
        _thumbnails.ForgetMemoryEntries();
        PickTab();
    }

    /// <summary>
    /// Reads the folder shown again after Blender saved into it. The tab, search and marked rows stay,
    /// and its rows stay up while a folder without stash.json is scanned again.
    /// </summary>
    private void ShowAgain(string folder)
    {
        if (_manifest == null)
        {
            Show(folder);   // nothing was shown, so nothing to keep
            return;
        }
        _watch.Showing(folder);
        _fromBlender = StashFolders.IsFromBlender(folder);
        _exists.Clear();
        _imageCounts.Clear();
        var partners = _partners;
        if (partners.Count == 0 && Read(folder) is { } manifest)
        {
            _manifest = manifest;
            return;
        }
        _scan = Task.Run(() => SafeScan(folder, partners));
        _again = true;
    }

    /// <summary>The folder's stash.json with the models Blender saved there added, or null when it has none.</summary>
    private static StashManifest? Read(string folder)
    {
        var manifest = StashManifest.Read(folder);
        if (manifest != null)
            BlenderExports.Merge(manifest, folder);
        return manifest;
    }

    /// <summary>Adds a folder of loose files to the stash and shows it. Returns why it wasn't added, or null.</summary>
    public string? OpenFolder(string folder)
    {
        var cfg = _host.Configuration;
        var problem = StashFolders.AddOpened(cfg.StashOpenedFolders, folder);
        if (problem != null)
        {
            _message = problem;
            return problem;
        }
        cfg.Save();
        Show(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        return null;
    }

    /// <summary>Asks for a folder of loose files to open in the stash; <paramref name="done"/> gets why it wasn't added, or null once it is shown.</summary>
    public void BrowseFolder(Action<string?>? done = null)
    {
        LocalWidgets.Dialogs.OpenFolderDialog("Open a folder in the stash", (ok, path) =>
        {
            if (!ok)
                return;
            var problem = OpenFolder(path);
            done?.Invoke(problem);
        });
    }

    /// <summary>The tab to land on: the current one if this folder has anything for it, else textures or models.</summary>
    private void PickTab()
    {
        if (_manifest != null && _manifest.Entries.All(e => e.Kind != _tab) && !(_tab == StashKind.Material && Listed(_manifest).Any()))
            _tab = _manifest.Entries.Any(e => e.Kind == StashKind.Texture) ? StashKind.Texture : StashKind.Model;
    }

    public void Draw(string outputDir)
    {
        EnsureListed(outputDir);
        if (_folder == null && (_folders.Count > 0 || _opened.Count > 0))
            Show(_folders.Count > 0 ? _folders[0] : _opened[0]);
        if (_scan is { IsCompleted: true } scan)
        {
            _scan = null;
            _manifest = scan.IsCompletedSuccessfully ? scan.Result : null;
            if (_manifest == null)
                _message = "This folder could not be read.";
            if (!_again)
                PickTab();
            _again = false;
        }

        float listW = Theme.S(230);
        if (ImGui.BeginChild("##StashFolders", new Vector2(listW, -1), true))
            DrawFolders(outputDir);
        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##StashFiles", new Vector2(-1, -1), true))
            DrawFiles();
        ImGui.EndChild();

        DrawRemovePopup(outputDir);
        DrawMergePopup();
    }

    private void EnsureListed(string outputDir)
    {
        // Every couple of seconds, what Blender saved: a new folder lists the folders again, and a new
        // export into the folder shown reads it again. Listing goes first, so a folder that is gone isn't read.
        var now = DateTime.UtcNow;
        bool check = now - _checkedAt >= RecheckEvery;
        if (check)
        {
            _checkedAt = now;
            if (_watch.FoldersChanged())
                _listing.Invalidate();
        }
        if (_listing.Due(outputDir, now))
        {
            _watch.Listing(outputDir, _blenderDir);
            _folders = StashFolders.ListStash(outputDir, _blenderDir);
            _opened = StashFolders.Opened(_host.Configuration.StashOpenedFolders)
                .Where(f => !_folders.Contains(f, StringComparer.OrdinalIgnoreCase))
                .ToList();
            _merged = ListMerged();
            if (_folder != null && !Directory.Exists(_folder))
            {
                _folder = null;
                _manifest = null;
                _scan = null;
            }
        }
        if (check && _folder != null && _scan == null && _watch.ShownChanged())
            ShowAgain(_folder);
    }

    private bool IsOpened(string folder) => _opened.Contains(folder, StringComparer.OrdinalIgnoreCase);

    /// <summary>The saved merged groups, with only the folders listed now.</summary>
    private IReadOnlyList<IReadOnlyList<string>> ListMerged()
        => StashFolders.Merged(_host.Configuration.StashMergedFolders)
                       .Select(g => (IReadOnlyList<string>)g.Where(f => _folders.Contains(f, StringComparer.OrdinalIgnoreCase) || IsOpened(f)).ToList())
                       .Where(g => g.Count > 1)
                       .ToList();

    /// <summary>Saves a change to the merged groups, then shows <paramref name="show"/> (else the folder shown) again, with its new partners.</summary>
    private void MergedChanged(string? show = null, bool reshow = true)
    {
        _host.Configuration.Save();
        _merged = ListMerged();
        if (reshow && (show ?? _folder) is { } folder)
            Show(folder);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Extractions
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawFolders(string outputDir)
    {
        Lu.Hint($"{_folders.Count} extraction(s)");
        ImGui.SameLine();
        float button = ImGui.GetFrameHeight();
        Lu.AlignRight(button * 2 + ImGui.GetStyle().ItemSpacing.X);
        if (Lu.IconButton("StashOpenFolder", FontAwesomeIcon.FolderPlus, "Open a folder of loose files in the stash. Nothing is written to it."))
            BrowseFolder();
        ImGui.SameLine();
        if (Lu.IconButton("StashRefresh", FontAwesomeIcon.Sync, "Refresh the folder list and current folder"))
        {
            _listing.Invalidate();
            if (_folder != null)
                Show(_folder);
        }
        ImGui.Separator();

        if (_folders.Count == 0 && _opened.Count == 0)
            Lu.HintWrapped("Nothing here yet. Import a package, or open or drop a folder of files.");

        // A merged group is drawn where its first listed folder is, with all its folders under it.
        var drawn = new HashSet<IReadOnlyList<string>>();
        foreach (var folder in _folders)
            DrawListed(folder, drawn);

        var opened = _opened.Where(f => StashFolders.GroupOf(_merged, f) is not { } group || !drawn.Contains(group)).ToList();
        if (opened.Count > 0)
        {
            ImGui.Spacing();
            Lu.Hint($"{opened.Count} opened folder(s)");
            ImGui.Separator();
            foreach (var folder in opened)
                DrawListed(folder, drawn);
        }

        // Folders dropped from Explorer anywhere on the list are opened in the stash.
        ImGui.Dummy(new Vector2(ImGui.GetContentRegionAvail().X, Math.Max(ImGui.GetContentRegionAvail().Y, button)));
        if (FileDrop.Target(p => p.Folders.Count > 0 && p.Files.Count == 0 ? null : "Drop folders to open them in the stash.", out var dropped))
            foreach (var folder in dropped.Folders)
                OpenFolder(folder);
    }

    private void DrawListed(string folder, HashSet<IReadOnlyList<string>> drawn)
    {
        if (StashFolders.GroupOf(_merged, folder) is not { } group)
            DrawFolderRow(folder, IsOpened(folder), merged: false);
        else if (drawn.Add(group))
            DrawGroup(group);
    }

    /// <summary>A merged group: one row that splits it again, then its folders, each still removable on its own.</summary>
    private void DrawGroup(IReadOnlyList<string> group)
    {
        ImGui.PushID("merged:" + group[0]);
        bool selected = _folder != null && group.Contains(_folder, StringComparer.OrdinalIgnoreCase);
        float button = ImGui.GetFrameHeight(), spacing = ImGui.GetStyle().ItemSpacing.X;
        Lu.Icon(FontAwesomeIcon.Link, Theme.Accent);
        ImGui.SameLine();
        if (ImGui.Selectable($"{Path.GetFileName(group[0])} + {group.Count - 1}", selected, ImGuiSelectableFlags.None,
                new Vector2(ImGui.GetContentRegionAvail().X - button - spacing, 0)) && !selected)
            Show(group[0]);
        Lu.Tooltip(string.Join("\n", group));
        ImGui.SameLine();
        if (Lu.IconButton("split", FontAwesomeIcon.Unlink, "Split these folders again"))
        {
            StashFolders.Split(_host.Configuration.StashMergedFolders, group[0]);
            MergedChanged();
        }
        ImGui.Indent();
        foreach (var folder in group)
            DrawFolderRow(folder, IsOpened(folder), merged: true);
        ImGui.Unindent();
        ImGui.PopID();
    }

    private void DrawFolderRow(string folder, bool opened, bool merged)
    {
        ImGui.PushID(folder);
        bool selected = string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase);
        float button = ImGui.GetFrameHeight(), spacing = ImGui.GetStyle().ItemSpacing.X;
        int buttons = merged ? 1 : 2;
        if (ImGui.Selectable(Path.GetFileName(folder), selected, ImGuiSelectableFlags.None,
                new Vector2(ImGui.GetContentRegionAvail().X - buttons * (button + spacing), 0)) && !selected)
            Show(folder);
        Lu.Tooltip(folder);
        ImGui.SameLine();
        if (!merged)
        {
            if (Lu.IconButton("merge", FontAwesomeIcon.Link, "Merge with another folder to treat them as one"))
            {
                _pendingMerge = folder;
                _openMerge = true;
            }
            ImGui.SameLine();
        }
        if (opened)
        {
            if (Lu.IconButton("forget", FontAwesomeIcon.Times, "Remove from the stash. The files stay on disk."))
            {
                StashFolders.Forget(_host.Configuration.StashOpenedFolders, folder);
                StashFolders.Unmerge(_host.Configuration.StashMergedFolders, folder);
                _host.Configuration.Save();
                if (selected)
                {
                    _folder = null;
                    _manifest = null;
                    _scan = null;
                }
                else if (merged)
                    MergedChanged();
                _listing.Invalidate();
            }
        }
        else if (Lu.IconButton("remove", FontAwesomeIcon.Trash, "Delete this extraction folder", danger: true))
        {
            _pendingRemove = folder;
            _openRemove = true;
        }
        ImGui.PopID();
    }

    private void DrawRemovePopup(string outputDir)
    {
        if (_openRemove)
        {
            _openRemove = false;
            ImGui.OpenPopup(ConfirmRemoveId);
        }
        Confirm.Modal(ConfirmRemoveId, () =>
        {
            ImGui.TextUnformatted($"Delete {Path.GetFileName(_pendingRemove)} and every file in it?");
            ImGui.TextColored(Theme.Muted, "Set-ups using these files will lose them. The package file is kept.");
        }, "Delete", () =>
        {
            if (_pendingRemove == null) return;
            var problem = StashFolders.Remove(StashFolders.RootOf(_pendingRemove, outputDir, _blenderDir), _pendingRemove);
            _message = problem ?? $"Removed {Path.GetFileName(_pendingRemove)}.";
            if (problem == null && string.Equals(_pendingRemove, _folder, StringComparison.OrdinalIgnoreCase))
            {
                _folder = null;
                _manifest = null;
                _scan = null;
                _again = false;
            }
            if (problem == null && _host.Configuration.StashMergedFolders.Exists(g => g.Contains(_pendingRemove, StringComparer.OrdinalIgnoreCase)))
            {
                var message = _message;
                StashFolders.Unmerge(_host.Configuration.StashMergedFolders, _pendingRemove);
                MergedChanged(reshow: _partners.Contains(_pendingRemove, StringComparer.OrdinalIgnoreCase));
                _message = message;
            }
            _pendingRemove = null;
            _listing.Invalidate();
        }, danger: true);
    }

    /// <summary>The picker the Merge button opens: every other listed folder, the first click merges.</summary>
    private void DrawMergePopup()
    {
        if (_openMerge)
        {
            _openMerge = false;
            ImGui.OpenPopup(MergePopupId);
        }
        if (_pendingMerge is not { } folder || !ImGui.BeginPopup(MergePopupId))
            return;
        Lu.Hint($"Merge {Path.GetFileName(folder)} with");
        ImGui.Separator();
        var others = _folders.Concat(_opened).Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count == 0)
            Lu.Hint("No other folders");
        foreach (var other in others)
        {
            var group = StashFolders.GroupOf(_merged, other);
            if (ImGui.Selectable($"{Path.GetFileName(other)}{(group != null ? $" (+ {group.Count - 1})" : string.Empty)}##{other}"))
            {
                StashFolders.Merge(_host.Configuration.StashMergedFolders, folder, other);
                _pendingMerge = null;
                MergedChanged(folder);
                ImGui.CloseCurrentPopup();
            }
            Lu.Tooltip(other);
        }
        ImGui.Separator();
        Lu.Hint("Nothing is moved or copied.");
        ImGui.EndPopup();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Files
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawFiles()
    {
        if (_folder != null && _scan != null && _manifest == null)
        {
            Lu.Icon(FontAwesomeIcon.Spinner, Theme.Accent);
            ImGui.SameLine();
            ImGui.TextColored(Theme.Accent, $"Reading {Path.GetFileName(_folder)}");
            return;
        }
        if (_folder == null || _manifest == null)
        {
            Lu.HintWrapped(string.IsNullOrEmpty(_message) ? "Pick a folder on the left." : _message);
            return;
        }

        (_lastOrder, _rowOrder) = (_rowOrder, _lastOrder);
        _rowOrder.Clear();

        DrawHeader(_folder, _manifest);
        DrawTabs(_manifest);
        if (_tab == StashKind.Model)
            DrawSendToBlender();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##StashSearch", "Search names and materials", ref _search, 256);
        ImGui.Spacing();

        if (ImGui.BeginChild("##StashRows", new Vector2(-1, -1), false))
        {
            if (_tab == StashKind.Material) DrawMaterials(_folder, _manifest);
            else if (_tab == StashKind.Texture) DrawTextures(_folder, _manifest);
            else DrawRows(_folder, Visible(_manifest).Where(e => e.Kind == _tab).ToList());
        }
        ImGui.EndChild();
    }

    /// <summary>
    /// Sends the marked models to Blender in one import, where models with a matching armature
    /// share one (a Sims hair's parts). Blender's answer shows beside the button.
    /// </summary>
    private void DrawSendToBlender()
    {
        var files = _marked.Kind == StashKind.Model ? _marked.Files.Where(f => Exists(f, false)).ToList() : new List<string>();
        var handoff = _host.Handoff;
        var block = handoff == null ? "Open the main window once so the plugin can connect to Blender." : handoff.ModelFilesBlock(files);
        var label = files.Count > 1 ? $"Send {files.Count} models to Blender" : "Send to Blender";
        using (Lu.Disabled(block != null))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Share, label) && handoff != null)
            {
                // Blender's Save to Stash saves each model back into the folder it came from, wherever that is.
                var shown = _folder == null ? _partners : _partners.Prepend(_folder).ToList();
                var stashFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                    if (StashFolders.Holding(shown, file) is { } holding)
                        stashFolders[file] = holding;
                handoff.SendModelFiles(files, stashFolders);
                _sendStarted = DateTimeOffset.Now;
            }
        }
        Lu.Tooltip(block ?? "Imports the marked models into Blender. Matching armatures are shared.");

        if (_sendStarted is { } started && handoff?.LatestMessage is { } latest && latest.Time >= started && latest.Text.Length > 0)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            var color = latest.Severity switch
            {
                InstantEdit.Ui.FeedbackSeverity.Error   => Theme.Bad,
                InstantEdit.Ui.FeedbackSeverity.Warning => Theme.Warn,
                InstantEdit.Ui.FeedbackSeverity.Success => Theme.Good,
                _                                       => Theme.Muted,
            };
            ImGui.TextColored(color, ResourceStyle.Fit(latest.Text, ImGui.GetContentRegionAvail().X));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(latest.Text);
        }
    }

    private void DrawHeader(string folder, StashManifest manifest)
    {
        using (LinkUi.Fonts.Title())
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(string.Join(" + ", _partners.Prepend(folder).Select(Path.GetFileName)));
        }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Lu.Hint(_partners.Count > 0 ? $"{_partners.Count + 1} folders merged" : manifest.SourceKind switch
        {
            "unity" => manifest.Sources.Count > 1 ? $"from {manifest.Sources.Count} Unity packages" : "from a Unity package",
            "sims"  => manifest.Sources.Count > 1 ? $"from {manifest.Sources.Count} Sims 4 packages" : "from a Sims 4 package",
            _       => IsOpened(folder) ? "an opened folder" :_fromBlender ? "from Blender" : "files in this folder",
        });
        Lu.AlignRight(ImGui.GetFrameHeight());
        if (Lu.IconButton("StashReveal", FontAwesomeIcon.FolderOpen, "Show in Explorer"))
            Reveal(folder);

        ImGui.TextColored(Theme.Accent, "Drag any row onto a texture or model node in the build window or a mod window.");
        if (_marked.Count > 1)
        {
            ImGui.TextColored(Theme.Muted, $"{_marked.Count} files marked. Drag one to drag all.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear##stashunmark"))
                _marked.Clear();
        }
        else
        {
            Lu.Hint("Ctrl+click or Shift+click to mark multiple files of the same kind.");
        }
        if (manifest.Truncated)
            ImGui.TextColored(Theme.Warn, $"More than {StashManifest.MaxScanFiles} files here; only the first {StashManifest.MaxScanFiles} are listed.");
        if (!string.IsNullOrEmpty(_message))
            Lu.Hint(_message);
    }

    private void DrawTabs(StashManifest manifest)
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float w = (ImGui.GetContentRegionAvail().X - spacing * (Tabs.Length - 1)) / Tabs.Length;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        for (int i = 0; i < Tabs.Length; i++)
        {
            var (kind, label, icon) = Tabs[i];
            int count = kind == StashKind.Material ? Listed(manifest).Count() : manifest.Entries.Count(e => e.Kind == kind);
            bool active = _tab == kind;
            if (i > 0) ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Button, active ? Theme.Accent with { W = 0.45f } : Theme.Band);
            ImGui.PushStyleColor(ImGuiCol.Text,   active ? new Vector4(1, 1, 1, 1) : count == 0 ? Theme.Faint : Theme.Muted);
            if (Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(icon, $"{label} ({count})##stashtab{i}", new Vector2(w, 0)))
                _tab = kind;
            ImGui.PopStyleColor(2);
        }
        ImGui.PopStyleVar();
    }

    private IEnumerable<StashEntry> Visible(StashManifest manifest)
    {
        var q = _search.Trim();
        return q.Length == 0
            ? manifest.Entries
            : manifest.Entries.Where(e => e.Path.Contains(q, StringComparison.OrdinalIgnoreCase)
                                       || e.Groups.Any(g => g.Contains(q, StringComparison.OrdinalIgnoreCase)));
    }

    private void DrawTextures(string folder, StashManifest manifest)
    {
        var textures = Visible(manifest).Where(e => e.Kind == StashKind.Texture).ToList();
        if (textures.Count == 0)
        {
            Lu.Hint(_search.Length > 0 ? "No matching textures" : "No textures");
            return;
        }

        var items = ItemsOf(folder, manifest);
        if (items == null)
        {
            Lu.Icon(FontAwesomeIcon.Spinner, Theme.Accent);
            ImGui.SameLine();
            Lu.Hint("Sorting textures into items");
            DrawTexturesByPurpose(folder, manifest, textures);
            return;
        }

        // One block per item, by its folder, its textures by purpose; then matcaps; then what belongs to no item.
        if (!ReferenceEquals(_headersFor, items))
        {
            _headersFor = items;
            _headers = TextureItems.Headers(items.Items, _partners);
        }
        var shown = textures.ToHashSet();
        foreach (var (i, header) in _headers)
        {
            var item = items.Items[i];
            var rows = item.Textures.Where(shown.Contains).ToList();
            if (rows.Count == 0 || !ImGui.CollapsingHeader($"{header} ({rows.Count})##item{i}", ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            if (item.Models.Count > 0)
                Lu.Hint($"Used on {string.Join(", ", item.Models)}");
            DrawTextureRows(folder, rows, item.ByLayout);
        }

        var matcaps = items.Matcaps.Where(shown.Contains).ToList();
        if (matcaps.Count > 0 && ImGui.CollapsingHeader($"Matcaps ({matcaps.Count})##items-matcaps", ImGuiTreeNodeFlags.DefaultOpen))
            DrawTextureRows(folder, matcaps, null);

        var loose = items.Loose.Where(shown.Contains).ToList();
        if (loose.Count > 0 && ImGui.CollapsingHeader($"{(items.Items.Count > 0 ? "Not part of an item" : "Textures")} ({loose.Count})##items-loose",
                ImGuiTreeNodeFlags.DefaultOpen))
        {
            DrawSwatchFolders(folder, manifest, loose.Where(t => t.Purpose == TexturePurpose.Diffuse));
            DrawTextureRows(folder, loose, null);
        }
    }

    /// <summary>The plain list, by purpose, while the textures are being sorted into items.</summary>
    private void DrawTexturesByPurpose(string folder, StashManifest manifest, List<StashEntry> textures)
    {
        foreach (var purpose in PurposeOrder)
        {
            var group = textures.Where(t => t.Purpose == purpose).ToList();
            if (group.Count == 0)
                continue;
            if (!ImGui.CollapsingHeader($"{PurposeLabel(purpose)} ({group.Count})##purpose{purpose}", ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            if (purpose == TexturePurpose.Diffuse)
                DrawSwatchFolders(folder, manifest, group);
            DrawRows(folder, group);
        }
    }

    /// <summary>
    /// Diffuse swatches that share a folder can go in together, as one variant group; a folder that
    /// also holds normals, masks or matcaps is a texture set, and would drop them all as swatches.
    /// </summary>
    private void DrawSwatchFolders(string folder, StashManifest manifest, IEnumerable<StashEntry> diffuses)
    {
        foreach (var shared in diffuses.GroupBy(t => StashManifest.FolderOf(t.Path), StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1 && manifest.HoldsOnlyDiffuses(g.Key)))
        {
            var full = Full(folder, shared.Key);
            int images = Images(full);
            if (images < 2) continue;
            DrawRow($"{Path.GetFileName(full)} (folder)", $"{images} images, drops as a variant group",
                DroppedPaths.Folder(full), full, true, FontAwesomeIcon.Folder, false);
        }
    }

    /// <summary>Texture rows that say what each texture is for.</summary>
    private void DrawTextureRows(string folder, IReadOnlyList<StashEntry> entries, ISet<StashEntry>? byLayout)
    {
        foreach (var entry in entries)
        {
            var full = Full(folder, entry.Path);
            var detail = string.Join(" · ", new[]
            {
                PurposeLabel(entry.Purpose), byLayout?.Contains(entry) == true ? "matched by layout" : string.Empty,
                entry.Detail, string.Join(", ", entry.Groups),
            }.Where(s => s.Length > 0));
            DrawRow(Path.GetFileName(entry.Path), detail, DroppedPaths.File(full), full, false, FontAwesomeIcon.File, entry.NeedsConversion, entry.Path, StashKind.Texture);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Items, worked out off the render thread: reading images and materials takes a moment.
    // ─────────────────────────────────────────────────────────────────────────

    private StashManifest? _itemsFor;
    private Task<TextureItemList?>? _items;
    private CancellationTokenSource? _itemsCancel;

    /// <summary>The headers of <see cref="_headersFor"/>'s items, in the order drawn.</summary>
    private TextureItemList? _headersFor;
    private List<(int Index, string Header)> _headers = new();

    /// <summary>The shown manifest's textures by item, or null while they are being sorted.</summary>
    private TextureItemList? ItemsOf(string folder, StashManifest manifest)
    {
        if (!ReferenceEquals(_itemsFor, manifest))
        {
            _itemsCancel?.Cancel();
            _itemsCancel?.Dispose();
            _itemsCancel = new CancellationTokenSource();
            var cancel = _itemsCancel.Token;
            _itemsFor = manifest;
            _items = Task.Run(() => SafeItems(manifest, folder, cancel), cancel);
        }
        return _items is { IsCompletedSuccessfully: true } done ? done.Result : null;
    }

    /// <summary>Everything loose, for a sort that failed: the rows still show, by purpose.</summary>
    private static TextureItemList Fallback(StashManifest manifest)
    {
        var list = new TextureItemList();
        list.Loose.AddRange(manifest.Entries.Where(e => e.Kind == StashKind.Texture).OrderBy(e => e.Purpose));
        return list;
    }

    private static TextureItemList? SafeItems(StashManifest manifest, string folder, CancellationToken cancel)
    {
        try
        {
            return TextureItems.Build(manifest, folder, layout: true, cancel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not sort the stash's textures into items in {0}", folder);
            return Fallback(manifest);
        }
    }

    private void DrawRows(string folder, IReadOnlyList<StashEntry> entries)
    {
        if (entries.Count == 0)
        {
            Lu.Hint(_search.Length > 0 ? "No matches" : "No files of this kind");
            return;
        }
        foreach (var entry in entries)
        {
            var full = Full(folder, entry.Path);
            var detail = string.Join(" · ", new[] { entry.Detail, string.Join(", ", entry.Groups) }.Where(s => s.Length > 0));
            var icon = entry.Kind switch
            {
                StashKind.Model     => FontAwesomeIcon.Cube,
                StashKind.Animation => FontAwesomeIcon.Running,
                StashKind.Material  => FontAwesomeIcon.Palette,
                _                   => FontAwesomeIcon.File,
            };
            DrawRow(Path.GetFileName(entry.Path), detail, DroppedPaths.File(full), entry.Kind == StashKind.Texture ? full : null,
                false, icon, entry.NeedsConversion, entry.Path, entry.Kind);
        }
    }

    /// <summary>
    /// One draggable row: thumbnail or icon, name, detail, and a reveal button. A file row of
    /// <paramref name="kind"/> can be marked; dragging a marked row drags every marked file.
    /// </summary>
    private void DrawRow(string label, string detail, DroppedPaths paths, string? preview, bool previewIsFolder, FontAwesomeIcon icon,
        bool warn, string? id = null, StashKind? kind = null)
    {
        var target = paths.Folders.Concat(paths.Files).First();
        bool exists = Exists(target, previewIsFolder);
        var file = kind != null && paths.Folders.Count == 0 && paths.Files.Count == 1 ? paths.Files[0] : null;
        bool marked = file != null && _marked.Contains(file, kind!.Value);
        if (file != null)
            _rowOrder.Add((file, kind!.Value));
        ImGui.PushID(id ?? target);

        float thumb = ImGui.GetFrameHeight() * 1.6f;
        // Only rows on screen load a thumbnail: a folder of thousands would otherwise load them all, every frame.
        if (preview != null && exists && ImGui.IsRectVisible(new Vector2(thumb)))
            _thumbnails.Draw(new TextureSlot { SourcePath = preview, UseVariants = previewIsFolder }, thumb);
        else if (preview != null && exists)
            ImGui.Dummy(new Vector2(thumb));
        else
            Lu.Icon(icon, warn ? Theme.Warn : Theme.Muted);
        ImGui.SameLine();

        ImGui.BeginGroup();
        if (ImGui.Selectable($"{label}##row", marked, ImGuiSelectableFlags.None,
                new Vector2(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X, 0)) && file != null)
            _marked.Click(file, kind!.Value, ImGui.GetIO().KeyCtrl, ImGui.GetIO().KeyShift, _lastOrder);
        if (exists)
        {
            var together = marked && _marked.Count > 1 ? _marked.Files.Where(f => Exists(f, false)).ToList() : null;
            if (together is { Count: > 1 })
                FileDrop.Source(new DroppedPaths(together, Array.Empty<string>()), $"{together.Count} files");
            else
                FileDrop.Source(paths, label);
        }
        if (ImGui.IsItemHovered() && !ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            ImGui.SetTooltip(exists ? $"{target}\n\nDrag onto a node in the build window or a mod window." : $"{target}\n\nThis file is missing.");
        ImGui.SameLine();
        if (Lu.IconButton("reveal", FontAwesomeIcon.FolderOpen, "Show in Explorer"))
            Reveal(target);
        if (!exists)
            ImGui.TextColored(Theme.Bad, "missing");
        else if (detail.Length > 0)
            ImGui.TextColored(warn ? Theme.Warn : Theme.Faint, ResourceStyle.Fit(detail, ImGui.GetContentRegionAvail().X));
        ImGui.EndGroup();

        ImGui.PopID();
    }

    /// <summary>The materials with textures to show: one that is only a colour has none (see <see cref="StashMaterial.Color"/>).</summary>
    private static IEnumerable<StashMaterial> Listed(StashManifest manifest) => manifest.Materials.Where(m => m.Textures.Count > 0);

    private void DrawMaterials(string folder, StashManifest manifest)
    {
        var q = _search.Trim();
        var materials = Listed(manifest).Where(m => q.Length == 0 || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (materials.Count == 0)
        {
            Lu.HintWrapped(!Listed(manifest).Any()
                ? "No materials found. The textures are on the Textures tab."
                : "No matching materials");
            return;
        }

        var target = _host.Pack.CurrentMaterial;
        for (int i = 0; i < materials.Count; i++)
        {
            var material = materials[i];
            ImGui.PushID(i);
            if (ImGui.CollapsingHeader($"{material.Name}##material", ImGuiTreeNodeFlags.DefaultOpen))
            {
                var full = material.Textures.ToDictionary(t => t.Key, t => Full(folder, t.Value));
                foreach (var purpose in PurposeOrder)
                {
                    if (!full.TryGetValue(purpose, out var path)) continue;
                    DrawRow(Path.GetFileName(path), PurposeLabel(purpose), DroppedPaths.File(path), path, false, FontAwesomeIcon.Image, false, $"{i}/{purpose}", StashKind.Texture);
                }

                using (Lu.Disabled(target == null))
                {
                    var label = target != null ? $"Apply to \"{target.Name}\"" : "Apply to the selected material";
                    if (Lu.IconTextButton(FontAwesomeIcon.ArrowRight, label,
                            target == null
                                ? "Select a material in the build window's Set-up view first."
                                : "Assigns these textures to the material's diffuse, normal and mask slots."))
                    {
                        var plan = StashApply.Plan(full, target!.Textures.Select(t => t.Type).ToList());
                        _message = _host.Pack.ApplyTextures(plan, material.Name);
                        _host.OpenBuild();
                        _host.Pack.GoToStage(StageId.Details);
                    }
                }
                ImGui.Spacing();
            }
            ImGui.PopID();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────

    // What the rows show of the disk, read again every couple of seconds rather than every frame:
    // an extraction can hold hundreds of files.
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(2);
    private readonly Dictionary<(string Path, bool Folder), (DateTime At, bool Exists)> _exists = new();
    private readonly Dictionary<string, (DateTime At, int Count)> _imageCounts = new(StringComparer.OrdinalIgnoreCase);

    private bool Exists(string path, bool folder)
    {
        var now = DateTime.UtcNow;
        if (_exists.TryGetValue((path, folder), out var known) && now - known.At < RecheckEvery)
            return known.Exists;
        bool exists = folder ? Directory.Exists(path) : File.Exists(path);
        _exists[(path, folder)] = (now, exists);
        return exists;
    }

    private int Images(string folder)
    {
        var now = DateTime.UtcNow;
        if (_imageCounts.TryGetValue(folder, out var known) && now - known.At < RecheckEvery)
            return known.Count;
        int count = StashFolders.CountImages(folder);
        _imageCounts[folder] = (now, count);
        return count;
    }

    private static string Full(string folder, string relative) => Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string PurposeLabel(TexturePurpose purpose) => purpose switch
    {
        TexturePurpose.Diffuse   => "Diffuse",
        TexturePurpose.Normal    => "Normal",
        TexturePurpose.Mask      => "Mask / specular",
        TexturePurpose.Occlusion => "Ambient occlusion",
        TexturePurpose.Emission  => "Emission",
        TexturePurpose.Matcap    => "Matcap",
        _                        => "Other",
    };

    /// <summary>
    /// The folder's files, from its stash.json or a scan, with Blender's models; and those of the folders merged
    /// with it (see <see cref="StashManifest.Absorb"/>). Null when the folder can't be read; a partner that can't be is left out.
    /// </summary>
    private static StashManifest? SafeScan(string folder, IReadOnlyList<string> partners)
    {
        var manifest = ReadOrScan(folder);
        if (manifest != null)
            foreach (var partner in partners)
                if (ReadOrScan(partner) is { } other)
                    manifest.Absorb(other, partner);
        return manifest;
    }

    private static StashManifest? ReadOrScan(string folder)
    {
        try
        {
            var manifest = StashManifest.Read(folder) ?? StashManifest.Scan(folder);
            BlenderExports.Merge(manifest, folder);
            return manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StudioServices.Log.Warning(ex, "[Studio] Could not open Explorer at {0}", path);
        }
    }
}
