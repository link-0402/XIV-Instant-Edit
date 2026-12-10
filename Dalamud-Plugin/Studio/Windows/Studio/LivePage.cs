using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Build;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// One mod, whatever made it, in the shared frame (<see cref="BuildScreen"/>): its contents on the left,
/// one tile per top-level resource; the overview or the picked entry's nodes in the middle; the inspector
/// for whatever is selected on the right. Every change is written into the mod as it is made (see
/// <see cref="ModSync"/>); the status bar says how far that has got. The page runs the per-frame ticks
/// (validation, remembering the selection); the views draw themselves.
/// </summary>
internal sealed class LivePage : IScreenPage
{
    private static readonly TimeSpan RevalidateEvery = TimeSpan.FromSeconds(2);
    private const string MoreMenuId = "##StudioMoreMenu";

    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly ModSession _session;
    private readonly ModSync _sync;
    private readonly Action _close;

    private readonly ResourceActions _actions;
    private readonly HandoffActions _handoffs;
    private readonly PasteActions _paste;
    private readonly MoveActions _move;
    private readonly PackContents _contents;
    private readonly ResourceTreeView _tree;
    private readonly PackOverview _overview;
    private readonly ModBrowseView _browse;
    private readonly SyncStatus _status;
    private readonly ResourceInspector _resources;
    private readonly OptionInspector _options;
    private readonly CheckView _check;

    // The mod's items, read from its files; gear and features are edited here and saved into the mod (see ModStore).
    private readonly ModStore _store;
    private readonly PortSession _pack;
    private readonly PortEditor _packEditor;
    private readonly LiveFocus _focus = new();
    private readonly ItemSetupView _setup;
    private readonly ModelInspector _itemInspector;
    private readonly AnimationSetupView _animation;

    private int _validatedRevision = -1;
    private int _validatedPack = -1;
    private readonly Stopwatch _sinceValidated = new();
    private bool _penumbraAvailable;
    private bool _restored;

    private static readonly ScreenView[] ViewList =
    {
        new((int)StudioView.Overview,  "Overview",      FontAwesomeIcon.BoxOpen,     "The mod and its contents at a glance."),
        new((int)StudioView.Resources, "Set-up",        FontAwesomeIcon.Sitemap,     "View the selected entry as nodes and drop files on any node to replace it."),
        new((int)StudioView.Browse,    "Add from game", FontAwesomeIcon.Tshirt,      "Add a game item to replace its files with your own."),
        new((int)StudioView.Check,     "Check",         FontAwesomeIcon.Stethoscope, "Find out why items don't show up and clean up the mod's files."),
    };

    public LivePage(StudioHost host, ModEditor editor, TextureThumbnailCache thumbnails, string windowId, Action close)
    {
        _host    = host;
        _editor  = editor;
        _session = editor.Session;
        _sync    = editor.Sync;
        _close   = close;

        _store = new ModStore(editor, host.GameData);
        _pack  = new PortSession(host, _store);
        _store.Requests = _pack.ItemRequest;
        _store.Issues   = () => _pack.Issues;
        _pack.MaterialCopied = CopyMaterialFile;
        _pack.EffectRows      = SetupEffectRows;
        _pack.EffectProblem   = SetupEffectProblem;
        _pack.EffectRowsStamp = () => _session.Project?.Meta.Revision ?? 0;
        var packTextures = new TextureSlotEditor(_pack, thumbnails);
        _packEditor    = new PortEditor(host, _pack);
        var nodes = new SetupNodes(host, _pack, thumbnails, packTextures, _packEditor, new SetupModLinks
        {
            Handoff       = ItemHandoff,
            EffectHandoff = ItemEffectHandoff,
            EffectOf      = ItemEffect,
            Has           = ModHasFile,
            GoToPlace     = GoToOption,
        });
        _setup         = new ItemSetupView(host, _pack, _packEditor, nodes);
        _itemInspector = new ModelInspector(host, _pack, packTextures, _packEditor);
        _animation     = new AnimationSetupView(_pack, _packEditor);

        var textures = new TextureSlotEditor(_session, thumbnails);
        _actions   = new ResourceActions(host, _session);
        _handoffs  = new HandoffActions(editor, $"mod:{windowId}");
        _paste     = new PasteActions(editor, _session);
        _move      = new MoveActions(editor, _session);
        var contents = new LiveContentsActions(editor, _session, _pack, _store, _actions, _paste, _move, thumbnails, PickItem);
        _contents  = new PackContents(contents);
        _tree      = new ResourceTreeView(editor, _session, thumbnails, textures, _actions, _handoffs, _paste, _move);
        _overview  = new PackOverview(_pack, contents, new MetaDetails(_session));
        _browse    = new ModBrowseView(host, _session);
        _status    = new SyncStatus(host, _session, _sync, () => _store.NotSaved.Count);
        _check     = new CheckView(host, editor, _session);
        _resources = new ResourceInspector(editor, _session, thumbnails, _actions, textures, _handoffs) { LivesIn = _tree.DrawLivesIn, Merged = _tree.MergedOf };
        _options   = new OptionInspector(editor, _session, _actions);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Frame
    // ─────────────────────────────────────────────────────────────────────────

    public bool BeginFrame()
    {
        if (_session.Project is not { } project)
            return false;

        _penumbraAvailable = _host.PenumbraIpc.IsAvailable;
        Revalidate(project);
        TrackSelection(project);
        TrackItems();
        _pack.FlushIfDue();
        return true;
    }

    /// <summary>Saves the items' pending edits into the mod now (the window is closing).</summary>
    public void Flush() => _pack.Flush();

    /// <summary>
    /// Reads the mod's items again when the mod changed, and lets go of the item or the entry that
    /// was picked when the other one is picked (see <see cref="LiveFocus"/>).
    /// </summary>
    private void TrackItems()
    {
        _pack.EnsureLoaded();
        var clear = _focus.Track(_pack.Selection?.Item ?? 0, PickedEntry(_session.Selection), _store.Read);
        if (clear.HasFlag(LiveClear.Item))
            _pack.Selection = null;
        if (clear.HasFlag(LiveClear.Root))
            _session.Selection = null;
    }

    /// <summary>What is picked in the mod, as one key: an entry's id, or the mod itself.</summary>
    private static string? PickedEntry(Target? selection) => selection switch
    {
        null                            => null,
        { Kind: TargetKind.Project }    => "project",
        { Kind: TargetKind.Resource } s => s.Root.Length > 0 ? s.Root : s.Path,
        { } s                           => s.Kind.ToString(),
    };

    /// <summary>Shows an item's set-up in the centre: its tile on the left was clicked.</summary>
    private void PickItem(PortItem item)
    {
        _pack.Selection = new Target(TargetKind.Item, item.Key);
        _session.Selection = null;
        _session.GoToView(StudioView.Resources);
    }

    // The files of the item picked on the left, for the Files half to mark: read once per item and state of the mod.
    private FilesItem? _pickedFiles;
    private ModItems? _pickedFilesRead;

    private FilesItem? PickedItemFiles()
    {
        if (_focus.Item == 0 || _pack.FindItem(_focus.Item) == null)
            return null;
        var read = _store.Read;
        if (_pickedFiles is not { } known || known.Key != _focus.Item || !ReferenceEquals(_pickedFilesRead, read))
        {
            _pickedFiles = new FilesItem(_focus.Item, _store.FilesOf(_focus.Item), read.RootsByItem.GetValueOrDefault(_focus.Item) ?? Array.Empty<string>());
            _pickedFilesRead = read;
        }
        return _pickedFiles;
    }

    /// <summary>
    /// A material copied in an item's set-up copies its .mtrl files too, so an option's Paste puts the
    /// option's own copy at the same game path. A material not written into the mod yet copies nothing.
    /// </summary>
    private void CopyMaterialFile(PortItem item, MaterialSetup material)
    {
        _pack.Flush();   // pending set-up edits go into the file first
        if (_session.Project is not { } project || !_editor.CanCopy(out _)
            || _store.Read.Ids.OptionOf(_pack.PlaceOf(item, material)) is not { } option)
            return;
        var files = material.ModPaths.Values
            .Select(path => project.Meta.TryGetFile(option, path, out var rel) ? (path, rel) : default)
            .Where(f => f.path != null)
            .ToList();
        if (files.Count == 0)
            return;
        _host.Clipboard = ModPaste.CopyFiles(project.Meta, project.FolderPath, _editor.Name, option, files);
    }

    /// <summary>The hand-off of the mod's own file behind a node of an item's set-up: under the item's entries, in the node's option first.</summary>
    private HandoffAction? ItemHandoff(PortItem item, string path, string place)
        => _store.Read.RootsByItem.GetValueOrDefault(item.Key) is { } roots
           && Services.Live.ItemFileNodes.Find(_session.Graph, roots, path, _store.Read.Ids.OptionOf(place)) is { } node
            ? _handoffs.For(node)
            : null;

    /// <summary>"Edit the item's effect and sound" from an item's set-up: the hand-off its model file's own node offers.</summary>
    private HandoffAction? ItemEffectHandoff(PortItem item)
    {
        if (_store.Read.RootsByItem.GetValueOrDefault(item.Key) is not { } roots)
            return null;
        foreach (var model in item.Models)
        {
            if (model.UseDummy || model.UseVariants || string.IsNullOrEmpty(model.SourcePath))
                continue;
            var option = _store.Read.Ids.OptionOf(Services.Live.ItemFileNodes.Place(item, model: model));
            if (Services.Live.ItemFileNodes.Find(_session.Graph, roots, model.SourcePath, option) is { } node && _handoffs.EffectFor(node) is { } handoff)
                return handoff;
        }
        return null;
    }

    // The effect each gear item loads today, read once per state of the mod and place of the item.
    private readonly Dictionary<uint, (string Place, SetupEffect? Effect)> _itemEffects = new();
    private PenumbraModMeta? _effectsMeta;
    private int _effectsRevision = -1;

    /// <summary>The effect an item's gear loads in the mod today, for the Effect node of its set-up.</summary>
    private SetupEffect? ItemEffect(PortItem item)
    {
        if (item.Subject is not GearSubject || _session.Project is not { } project)
            return null;
        var meta = project.Meta;
        if (!ReferenceEquals(_effectsMeta, meta) || _effectsRevision != meta.Revision)
        {
            _itemEffects.Clear();
            _effectsMeta = meta;
            _effectsRevision = meta.Revision;
        }
        var place = _pack.PlaceOf(item);
        if (_itemEffects.TryGetValue(item.Key, out var known) && known.Place == place)
            return known.Effect;

        var option = _store.Read.Ids.OptionOf(place) ?? OptionRef.Default;
        // The rows come from the mod's own IMC file when it has one, else from the game's, as the effect window reads them.
        var effect = SetupEffects.OfMod(meta, option, item.Subject.ModelGamePath(RaceInfo.BaseFor(PlayerGender.Male)), target =>
            ReadFile(ItemEffectModWrite.MappedFile(project.FolderPath, meta, option, target.ImcPath)) ?? _host.GameData.VanillaFiles.TryReadBytes(target.ImcPath));
        _itemEffects[item.Key] = (place, effect);
        return effect;
    }

    private static byte[]? ReadFile(string? path)
    {
        try
        {
            return path != null && System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The IMC rows the effect of an item's set-up is written into: the mod's own IMC file or the game's, under the
    /// rows the item's place holds, as the item effect window reads them. Null when they can't be read.
    /// </summary>
    private ItemEffectRows? SetupEffectRows(PortItem item, ItemEffectTarget target)
    {
        if (_session.Project is not { } project)
            return null;
        var meta = project.Meta;
        var option = _store.Read.Ids.OptionOf(_pack.PlaceOf(item)) ?? OptionRef.Default;
        var imc = ReadFile(ItemEffectModWrite.MappedFile(project.FolderPath, meta, option, target.ImcPath)) ?? _host.GameData.VanillaFiles.TryReadBytes(target.ImcPath);
        return imc != null ? ItemEffectRows.From(target, imc, ItemEffectModWrite.Overrides(meta, option)) : null;
    }

    /// <summary>
    /// Why the mod can't take an effect in an item's set-up (its own IMC file, or other IMC rows for the item), or null. The
    /// item's own Parts group is no reason where it can carry the effect's entry (<see cref="SetupEffectPlan.ModProblem"/>).
    /// </summary>
    private string? SetupEffectProblem(PortItem item, ItemEffectTarget target)
    {
        if (_session.Project is not { } project || item.Subject is not GearSubject gear)
            return null;
        var option = _store.Read.Ids.OptionOf(_pack.PlaceOf(item)) ?? OptionRef.Default;
        return SetupEffectPlan.ModProblem(project.Meta, option, target, PartToggleGroups.IdFor(gear.Item.Slot, gear.Item.ModelId),
            () => _pack.PartsCarryEffect(item, !option.IsDefault));
    }

    // The game paths the mod has a file for, in any option.
    private HashSet<string>? _modPaths;
    private PenumbraModMeta? _modPathsMeta;
    private int _modPathsRevision = -1;

    /// <summary>Whether the mod has a file for a game path: a material an item's model keeps is then the mod's own.</summary>
    private bool ModHasFile(string gamePath)
    {
        if (_session.Project is not { } project)
            return false;
        var meta = project.Meta;
        if (_modPaths == null || !ReferenceEquals(_modPathsMeta, meta) || _modPathsRevision != meta.Revision)
        {
            _modPaths = meta.AllFiles().Select(file => PathNormalizer.GamePath(file.GamePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _modPathsMeta = meta;
            _modPathsRevision = meta.Revision;
        }
        return _modPaths.Contains(PathNormalizer.GamePath(gamePath));
    }

    /// <summary>
    /// Opens an option's files from an item's set-up: the place a node's chip or menu names, with the node's
    /// file picked and in view where the option carries it.
    /// </summary>
    private void GoToOption(string place, string? gamePath)
    {
        if (_store.Read.Ids.OptionOf(place) is not { } option || _session.Project is not { } project || !project.Meta.OptionExists(option))
        {
            _session.Notify("That option is no longer in the mod.", Severity.Warning);
            return;
        }
        var target = FileSceneIndex.TargetFor(project.Meta, option, gamePath);
        if (target.IsResourceRoot)
            _session.FocusOption(option);
        else
            _session.Focus(target);
    }

    public void DrawPopups()
    {
        _actions.DrawPopups();
        _packEditor.DrawPopups();   // the item set-up's confirmations: paste, remove, presets
        _paste.DrawPopups();
        _move.DrawPopups();
        _handoffs.DrawDialogs();
        IssueList.DrawPopup(_session.Issues, _session.Focus);
    }

    /// <summary>Re-runs the validator after edits, and every few seconds for files changing on disk.</summary>
    private void Revalidate(ModProject project)
    {
        if (_session.Revision == _validatedRevision && _pack.Revision == _validatedPack
            && _sinceValidated.IsRunning && _sinceValidated.Elapsed < RevalidateEvery)
            return;

        // The builder items, as the draft page checks them: a part with an error is held back from saving.
        // Penumbra counts as there: the mod's folder is open already.
        // A slot switched to variants gets its group, and each new file its option, as on the draft page.
        _pack.SyncEditedVariants();
        _validatedPack = _pack.Revision;
        _pack.Issues = PortValidator.Validate(_pack, _host.GameData, _host.MaterialTemplates, _host.ModelFiles, _host.ImageFiles, penumbraAvailable: true);
        if (_store.Recheck())
            _pack.MarkDirty();   // an item held back for a problem that changed is saved again
        if (_session.Revision == _validatedRevision && _sinceValidated.IsRunning && _sinceValidated.Elapsed < RevalidateEvery)
            return;

        // meta.json may have been changed in Penumbra meanwhile; the graph follows when it is read again.
        if (_sinceValidated.Elapsed >= RevalidateEvery)
            project.RefreshFromDisk();

        _validatedRevision = _session.Revision;
        _sinceValidated.Restart();
        var issues = ReplacementValidator.Validate(_session, _host.ImageFiles);
        if (!_penumbraAvailable)
            issues.Add(new PortIssue(Severity.Warning, new Target(TargetKind.Project),
                "Penumbra is not available. Changes are still saved to the mod."));
        foreach (var conflict in _sync.Conflicts)
            issues.Add(new PortIssue(Severity.Warning, conflict.Source ?? Target.ForResource(string.Empty, conflict.GamePath, conflict.Option.Serialize()),
                $"{conflict.Label}: {conflict.Reason}."));
        issues.Sort((a, b) => b.Severity.CompareTo(a.Severity));
        _session.Issues = issues;
    }

    /// <summary>
    /// Opening a mod shows what was picked when it was left (once its resources are read); after
    /// that, what is picked is remembered in its sidecar, if it has one.
    /// </summary>
    private void TrackSelection(ModProject project)
    {
        var graph = _session.Graph;
        if (!_restored)
        {
            if (ReferenceEquals(graph, Models.Resources.ResourceGraph.Empty))
                return;
            _restored = true;

            var saved = project.Sidecar.Ui.SelectedRoot;
            if (string.IsNullOrEmpty(saved) || saved == "project")
                return;
            if (graph.FindRoot(saved) is { } root)
                _session.Focus(root.Target);
            else if (Models.Resources.ResourceGraph.GroupOf(saved) is { } group && project.Meta.FindGroupView(group) != null)
                _session.FocusGroup(group);
            return;
        }
        _session.SettleSelection();

        var current = _session.Selection switch
        {
            { Kind: TargetKind.Project }    => "project",
            { Kind: TargetKind.Resource } s => s.Root,
            _                               => null,
        };
        if (!string.IsNullOrEmpty(current) && current != project.Sidecar.Ui.SelectedRoot)
        {
            project.Sidecar.Ui.SelectedRoot = current;
            project.MarkUiStateDirty();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Toolbar
    // ─────────────────────────────────────────────────────────────────────────

    public string Title => _editor.Name;
    public string Subtitle => _session.Project?.FolderName ?? string.Empty;
    public string? TitleHelp => "Click to see the mod's details.";
    public void OnTitleClicked() => _session.Focus(new Target(TargetKind.Project));

    public float ToolbarButtonsWidth
        => Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.FileImport, "File Stash")
         + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;

    public void DrawToolbarButtons()
    {
        if (Lu.IconTextButton(FontAwesomeIcon.FileImport, "File Stash",
                "Extracts models and textures from a Sims 4 .package or Unity .unitypackage."))
            _host.TogglePackageImport();
        ImGui.SameLine();
        if (Lu.IconButton("more", FontAwesomeIcon.EllipsisV, "More"))
            ImGui.OpenPopup(MoreMenuId);

        if (_session.Project is { } project && ImGui.BeginPopup(MoreMenuId))
        {
            if (ImGui.MenuItem("Open mod folder"))
                OpenFolder(project.FolderPath);
            if (ImGui.MenuItem("Reload in Penumbra", "", false, _penumbraAvailable))
                _host.PenumbraIpc.ReloadMod(project.FolderName);
            Lu.Tooltip("Reloads the mod in Penumbra.");
            bool canCopy = _editor.CanDuplicate(out var copyReason);
            if (ImGui.MenuItem("Duplicate mod", "", false, canCopy))
                _editor.Duplicate();
            Lu.Tooltip(canCopy
                ? "Copies the mod to \"Name (copy)\", adds it to Penumbra and opens the copy."
                : copyReason);
            ImGui.Separator();
            if (ImGui.MenuItem("Close window"))
                _close();
            ImGui.EndPopup();
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _session.Notify($"Could not open the folder: {ex.Message}", Severity.Error);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Views
    // ─────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<ScreenView> Views => ViewList;
    public int ActiveView => (int)_session.ActiveView;
    public void SelectView(int id) => _session.GoToView((StudioView)id);
    public void OnSubjectDropped(PortSubject subject) => _session.AddItem(subject, _session.AddInto);

    public void DrawViewBadge(int id)
    {
        var view = (StudioView)id;
        if (view == StudioView.Resources)
            DrawBadge(_session.Issues.Where(i => i.Target.Kind == TargetKind.Resource).Select(i => i.Severity));
        else if (view == StudioView.Check && _editor.Check is { Report: { } report, IsStale: false })
            DrawBadge(report.Findings.Select(f => f.Severity));
    }

    private static void DrawBadge(IEnumerable<Severity> severities)
    {
        int errors = 0, warnings = 0;
        foreach (var severity in severities)
        {
            if (severity == Severity.Error) errors++;
            else if (severity == Severity.Warning) warnings++;
        }
        BuildScreen.DrawCountBadge(errors, warnings);
    }

    public void DrawLeft() => _contents.Draw();

    public void DrawCanvas()
    {
        switch (_session.ActiveView)
        {
            case StudioView.Overview: _overview.DrawCanvas(); break;
            case StudioView.Browse:   _browse.DrawCanvas();  break;
            case StudioView.Check:    _check.DrawCanvas();   break;
            default:                  DrawSetUp();           break;
        }
    }

    /// <summary>The Set-up view's nodes ask for the room of three columns; the other views take what the panes leave.</summary>
    public float WantedCanvasWidth
        => _session.ActiveView is not (StudioView.Overview or StudioView.Browse or StudioView.Check) && ShowsNodes ? NodeCanvas.WantedWidth : 0;

    /// <summary>Whether the Set-up view draws nodes: an entry's files or the whole mod's, or an item's set-up (an animation has a set-up of its own).</summary>
    private bool ShowsNodes
        => _focus.Canvas != LiveCanvas.ItemSetUp || _pack.FindItem(_focus.Item) is not { } item ? _tree.ShowsNodes
         : item.Animation == null && _setup.ShowsNodes;

    /// <summary>The Set-up view: the picked entry's nodes or the picked item's set-up, or every file of the mod.</summary>
    private void DrawSetUp()
    {
        _tree.Filter = _contents.Filter;
        DrawFilesSwitch();
        if (_focus.Canvas == LiveCanvas.Files)
            _tree.DrawFiles(_focus, PickedItemFiles());
        else if (_focus.Canvas == LiveCanvas.Root || _pack.FindItem(_focus.Item) is not { } item)
            _tree.Draw();
        else if (item.Animation != null)
            _animation.Draw(item);
        else
            _setup.Draw();
    }

    /// <summary>Two halves over the centre: what is picked on the left, or every file of the mod with the pick's files marked.</summary>
    private void DrawFilesSwitch()
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X * 0.5f;
        float w = (ImGui.GetContentRegionAvail().X - spacing) * 0.5f;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, ImGui.GetStyle().ItemSpacing.Y));
        if (Half(FontAwesomeIcon.Sitemap, "Set-up", !_focus.Files, w, "View what is picked on the left."))
            _focus.Files = false;
        ImGui.SameLine();
        if (Half(FontAwesomeIcon.FolderOpen, "Files", _focus.Files, w, "View every file in the mod."))
            _focus.Files = true;
        ImGui.PopStyleVar();
        ImGui.Spacing();

        static bool Half(FontAwesomeIcon icon, string label, bool active, float width, string help)
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        active ? Theme.Accent with { W = 0.35f } : Theme.Band);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Theme.Accent with { W = active ? 0.45f : 0.2f });
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  Theme.Accent with { W = 0.55f });
            ImGui.PushStyleColor(ImGuiCol.Text,          active ? new Vector4(1, 1, 1, 1) : Theme.Muted);
            bool clicked = Dalamud.Interface.Components.ImGuiComponents.IconButtonWithText(icon, $"{label}##itemview", new Vector2(width, 0));
            ImGui.PopStyleColor(4);
            Lu.Tooltip(help);
            return clicked && !active;
        }
    }

    public void DrawInspector()
    {
        if (_session.ActiveView == StudioView.Browse)
            _browse.DrawInspector();
        else if (_session.ActiveView == StudioView.Check)
            _check.DrawInspector();
        else if (_session.ActiveView == StudioView.Resources && _focus.Canvas == LiveCanvas.Files)
            _tree.DrawFilesInspector(_focus);
        else if (_session.ActiveView == StudioView.Resources && _focus.Canvas == LiveCanvas.ItemSetUp && _pack.FindItem(_focus.Item) is { } item)
            DrawItemInspector(item);
        else if (_session.ActiveView == StudioView.Overview || _session.Selection is { Kind: TargetKind.Project })
            _overview.DrawInspector();
        else
            DrawSelection();
    }

    /// <summary>Whatever is picked in the mod, in full: a group or option, an entry of the left pane, or one of its files.</summary>
    private void DrawSelection()
    {
        // A Metadata node picked in the centre is no file: the selection stays on what the centre shows.
        if (_tree.DrawMetaInspector())
            return;
        switch (_session.Selection)
        {
            case null:
                Lu.HintWrapped("Select the mod, an entry on the left or a file in the tree to view it here.");
                break;

            // An option picked in a group's list, or a group, or an option's entry.
            case { IsResourceRoot: true } picked when Models.Resources.ResourceGraph.GroupOf(picked.Root) is { } groupId:
                if (!string.IsNullOrEmpty(picked.Option))
                    _options.DrawOption(OptionRef.Parse(picked.Option));
                else if (_session.Project?.Meta.FindGroupView(groupId) is { } group)
                    _options.DrawGroup(group);
                else
                    Lu.Hint("This group is no longer in the mod.");
                break;

            case { IsResourceRoot: true } picked when Models.Resources.ResourceGraph.OptionOf(picked.Root) is { } option:
                _options.DrawOption(option);
                break;

            case { IsResourceRoot: true } root:
                if (_session.Graph.FindRoot(root.Root) is { } entry)
                    _resources.DrawRoot(entry);
                else
                    Lu.Hint("This entry is no longer in the mod.");
                break;

            case { Kind: TargetKind.Resource } target:
                if (_session.Graph.Find(target) is { } node)
                    _resources.Draw(node);
                else
                    Lu.Hint(_session.Graph.Roots.Count == 0 ? "Reading mod files" : "This file is no longer in the mod.");
                break;

            default:
                Lu.Hint("Nothing to show.");
                break;
        }
    }

    /// <summary>The picked tile of an item's set-up, or an animation's details.</summary>
    private void DrawItemInspector(PortItem item)
    {
        if (item.Animation != null)
            _animation.DrawInspector(item);
        else
            _itemInspector.Draw();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Status bar
    // ─────────────────────────────────────────────────────────────────────────

    public string PenumbraOffHint => "Changes are still saved to the mod.";
    public IReadOnlyList<PortIssue> Issues => _session.Issues;
    public string IssueSummary(int errors, int warnings)
        => errors + warnings == 0 ? "No problems" : $"{errors} error(s), {warnings} warning(s)";

    public void DrawStatusIndicators()
    {
        if (!_editor.Graphs.IsBuilding)
            return;
        ImGui.SameLine(0, Theme.S(18));
        Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Faint);
        Lu.Tooltip("Reading mod files");
    }

    /// <summary>What a change here did, or what Instant Edit reported for the last hand-off started from this window.</summary>
    public (string Text, Vector4 Color)? StatusLine
        => _session.LiveStatus is { } status ? (status.Text, LocalWidgets.SeverityColor(status.Severity))
         : _handoffs.Message is { } h ? (h.Text, HandoffColor(h.Severity))
         : null;

    public float StatusRightWidth => SyncStatus.Width;

    /// <summary>Where the mod stands against what is set up here.</summary>
    public void DrawStatusRight()
    {
        ImGui.SameLine();
        _status.Draw();
    }

    private static Vector4 HandoffColor(InstantEdit.Ui.FeedbackSeverity severity) => severity switch
    {
        InstantEdit.Ui.FeedbackSeverity.Error   => Theme.Bad,
        InstantEdit.Ui.FeedbackSeverity.Warning => Theme.Warn,
        InstantEdit.Ui.FeedbackSeverity.Success => Theme.Good,
        _                                       => Theme.Muted,
    };
}