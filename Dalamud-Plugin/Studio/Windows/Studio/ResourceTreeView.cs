using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;
using LocalWidgets = InstantEdit.Ui.LocalWidgets;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The centre of Edit mode: what is picked on the left, as nodes in columns with wires between them:
/// a model, the materials it names, their textures; an animation, the effects and sounds it plays;
/// and so on. An option shows the files it carries and the whole chain around them, each file from
/// elsewhere naming the place it lives in; a group shows the files of all its options; an entry by
/// kind shows its files as the mod lists them. Every node takes a dropped file (or a picked one,
/// through its menu) to replace what it stands for, whatever made the mod; several files dropped on
/// one become options at its game path, and files dropped beside the nodes are added. The Files half
/// (every file in the mod's folder) is in <c>ResourceTreeView.Files.cs</c>.
/// </summary>
internal sealed partial class ResourceTreeView
{
    private const string NodeMenuId = "##resourcenodemenu";
    private const string PlaceMenuId = "##resourcenodeplace";
    private const string BackgroundMenuId = "##resourcebackground";

    /// <summary>How many folds are kept with a mod.</summary>
    private const int MostFolds = 4000;

    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly ModSession _session;
    private readonly TextureThumbnailCache _thumbs;
    private readonly TextureSlotEditor _textures;
    private readonly ResourceActions _actions;
    private readonly HandoffActions _handoffs;
    private readonly PasteActions _paste;
    private readonly MoveActions _move;
    private readonly NodeCanvas _canvas;

    /// <summary>What the centre shows: an entry (by kind, or one option's), or every option of a group.</summary>
    private sealed record Scope(string Id, ResourceRoot? Root, ModGroupView? Group, OptionRef? Option);

    // Popups are opened and drawn outside the canvas, in one ID scope.
    private string? _openPopup;
    private string? _menuCard;
    private int _menuSocket = -1;

    // A Metadata node picked in the centre. It is no file, so the selection stays on what the centre
    // shows and the node is remembered here; the inspector asks for it (DrawMetaInspector).
    private string? _metaPick;

    // The nodes a dropped effect file sets an item's effect through, worked out once per scene.
    private NodeScene? _effectRowsScene;
    private Dictionary<string, (NodeCard Model, NodeSocket Row)> _effectRows = new();

    // The game's IMC files read for the Effect rows, by game path.
    private readonly Dictionary<string, byte[]?> _gameImc = new(StringComparer.Ordinal);

    // The scene, built again only when something it depends on changed: a mod can list tens of
    // thousands of files under one entry.
    private NodeScene? _scene;
    private FileSceneIndex? _index;
    private ResourceGraph? _sceneGraph;
    private string? _sceneScope;
    private int _sceneSession = -1;
    private int _sceneSettings = -1;
    private OptionPrecedence? _precedence;
    private readonly PrecedenceKey _precedenceKey = new();

    private ModProject? _foldsFor;
    private int _savedFolds;

    // Make unique: what each node of the scene offers and why the mod can't take it (worked out once
    // per scene), and the file picked when a copy of it was started, with the copy the pick goes to.
    private NodeScene? _uniqueScene;
    private readonly Dictionary<string, (UniqueCopy? Copy, string? Block)> _unique = new();
    private (Target From, Target To)? _follow;

    public ResourceTreeView(ModEditor editor, ModSession session, TextureThumbnailCache thumbs,
        TextureSlotEditor textures, ResourceActions actions, HandoffActions handoffs, PasteActions paste, MoveActions move)
    {
        _host   = editor.Host;
        _editor = editor;
        _session  = session;
        _thumbs   = thumbs;
        _textures = textures;
        _actions  = actions;
        _handoffs = handoffs;
        _paste    = paste;
        _move     = move;
        _canvas = new NodeCanvas(_host.Configuration);
        _canvas.Wiring  = true;
        _canvas.CanWire = FileWires.CanWire;
        _canvas.WhyNot  = FileWires.WhyNot;
    }

    private bool ShowThumbs => _host.Configuration.ShowThumbnails;

    /// <summary>The filter of the list on the left: chains with a file of that name come first into view.</summary>
    public string Filter
    {
        set => _canvas.State.Filter = value;
    }

    /// <summary>Whether the last draw showed nodes, which ask the window for room.</summary>
    public bool ShowsNodes { get; private set; }

    /// <summary>What the selection asks the centre to show, if it still exists.</summary>
    private Scope? CurrentScope()
    {
        if (_session.Selection is not { Kind: TargetKind.Resource } s || _session.Project is not { } project)
            return null;
        if (ResourceGraph.GroupOf(s.Root) is { } groupId)
            return project.Meta.FindGroupView(groupId) is { } group ? new Scope(s.Root, null, group, null) : null;
        if (ResourceGraph.OptionOf(s.Root) is { } option)
            return project.Meta.OptionExists(option) ? new Scope(s.Root, _session.Graph.OptionRoot(option), null, option) : null;
        return _session.Graph.FindRoot(s.Root) is { } root ? new Scope(root.Id, root, null, null) : null;
    }

    public void Draw()
    {
        FollowCopy();
        var scope = CurrentScope();
        var project = _session.Project;
        var scene = scope != null && project != null ? SceneFor(scope, project) : null;
        ShowsNodes = scene is { Cards.Count: > 0 };
        if (scope == null || project == null || scene == null || _index == null)
        {
            DrawEmpty();
            return;
        }

        SyncFolds(project);

        if (_session.PendingReveal is { } reveal)
        {
            if (CardOf(reveal) is { } wanted && _session.TakeScrollRequest(reveal))
                _canvas.Reveal(scene, wanted);
            else if (reveal.IsResourceRoot)
                _session.TakeScrollRequest(reveal);   // a whole entry was asked for: it is shown by being open
        }

        if (_metaPick != null && (_session.Selection != TargetOf(scope) || scene.Find(_metaPick) == null))
            _metaPick = null;
        if (NodeHeader.Draw(_canvas, scene, HeaderOf(scope, project.Meta)))
        {
            _session.Selection = TargetOf(scope);
            _metaPick = null;
        }
        if (scope.Group is { Type: ModGroupType.Single or ModGroupType.Multi } shown)
            DrawOptionRow(shown);

        var result = _canvas.Draw("##nodes", scene, _metaPick ?? (_session.Selection is { } selected ? CardOf(selected) : null),
            card => SpecFor(card, scene), Background(scope), scene.Note);
        Handle(result, scope, scene);
        DrawPopups(scope, scene);
    }

    /// <summary>What was folded is remembered per mod: read when the mod is first drawn, written when a fold changed.</summary>
    private void SyncFolds(ModProject project)
    {
        if (!ReferenceEquals(_foldsFor, project))
        {
            _foldsFor = project;
            _canvas.LoadFolds(project.Sidecar.Ui.Collapsed);
            _savedFolds = _canvas.FoldStamp;   // just read; nothing to write back
        }
        else if (_savedFolds != _canvas.FoldStamp)
        {
            _savedFolds = _canvas.FoldStamp;
            project.Sidecar.Ui.Collapsed = _canvas.State.Saved(MostFolds);
            project.MarkUiStateDirty();
        }
    }

    /// <summary>Which option's copy of a file is in use, read again when meta.json changed; the scenes are built again then.</summary>
    private OptionPrecedence PrecedenceOf(ModProject project)
    {
        if (_precedenceKey.Changed(project, project.Meta) || _precedence == null)
        {
            _precedence = OptionPrecedence.For(project.Meta, project.FolderPath, _editor.Settings.IsOn);
            _sceneGraph = null;
            _filesGraph = null;
        }
        return _precedence;
    }

    /// <summary>The scene of what the centre shows, kept until the mod, the pick, the set-up or the collection's picks change.</summary>
    private NodeScene? SceneFor(Scope scope, ModProject project)
    {
        var precedence = PrecedenceOf(project);
        if (!ReferenceEquals(_sceneGraph, _session.Graph) || _sceneScope != scope.Id || _sceneSession != _session.Revision
            || _sceneSettings != _editor.Settings.Revision)
        {
            _scene = FileSceneBuilder.ForScope(scope.Id, SourceOf(project, precedence));
            _index = _scene != null ? new FileSceneIndex(_scene) : null;
            _sceneGraph    = _session.Graph;
            _sceneScope    = scope.Id;
            _sceneSession  = _session.Revision;
            _sceneSettings = _editor.Settings.Revision;
        }
        return _scene;
    }

    /// <summary>What the scenes are built from. An item's IMC rows are read from the mod's own IMC file when it has one, else the game's.</summary>
    private FileSceneSource SourceOf(ModProject project, OptionPrecedence precedence)
        => new(_session.Graph, project.Meta, precedence)
        {
            Imc = (option, item) => ReadFile(ItemEffectModWrite.MappedFile(project.FolderPath, project.Meta, option, item.ImcPath)) ?? GameImc(item),
        };

    private byte[]? GameImc(ItemEffectTarget item)
    {
        if (!_gameImc.TryGetValue(item.ImcPath, out var bytes))
            _gameImc[item.ImcPath] = bytes = _host.GameData.VanillaFiles.TryReadBytes(item.ImcPath);
        return bytes;
    }

    private static byte[]? ReadFile(string? path)
    {
        try
        {
            return path != null && File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void DrawEmpty()
    {
        var graph = _session.Graph;
        Lu.Icon(FontAwesomeIcon.ArrowLeft, Theme.Muted);
        ImGui.SameLine();
        if (graph.Roots.Count == 0 && _editor.Graphs.IsBuilding)
            Lu.HintWrapped("Reading mod files");
        else if (graph.Roots.Count == 0 && !_session.ByOption)
            Lu.HintWrapped("This mod has no files yet. Drop files onto the list on the left to add them.");
        else
            Lu.HintWrapped("Select an item on the left to inspect its files. Drop a file on a node to replace it.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // The line over the nodes, and what the empty canvas takes
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The selection target of what the centre shows: an entry, an option's entry or a group.</summary>
    private static Target TargetOf(Scope scope)
        => scope.Group is { } group ? Target.ForRoot(ResourceGraph.GroupRootId(group.Id))
            : scope.Option is { } option ? Target.ForRoot(ResourceGraph.OptionRootId(option))
            : scope.Root!.Target;

    private NodeHeaderSpec HeaderOf(Scope scope, PenumbraModMeta meta)
    {
        bool selected = _metaPick == null && _session.Selection == TargetOf(scope);
        if (scope.Group is { } group)
        {
            return new NodeHeaderSpec(group.Name)
            {
                Detail = group.Type == ModGroupType.Combining
                    ? $"{ResourceStyle.GroupTypeLabel(group.Type)} · {group.Options.Count} option(s) · {group.FileSets.Count} combination(s)"
                    : $"{ResourceStyle.GroupTypeLabel(group.Type)} · {group.Options.Count} option(s)",
                Tooltip = ResourceStyle.GroupTypeHelp(group.Type),
                Selected = selected,
            };
        }

        var root = scope.Root;
        var chips = new List<Badge>();
        if (scope.Option is { } option)
        {
            var settings = _editor.Settings;
            if (settings.IsOn(option) is { } on)
                chips.Add(new Badge(on ? "in use" : "off", on ? Theme.Good : Theme.Faint,
                    on ? $"Currently active in {settings.Collection}." : $"Not active in {settings.Collection}."));
            AddCounts(chips, root);
            var parts = new List<string>();
            if (!option.IsDefault && meta.FindGroupView(option.Group) is { } parent)
                parts.Add(ResourceStyle.GroupTypeLabel(parent.Type));
            parts.Add($"{root?.FileCount ?? 0} file(s)");
            if (root is { SwapCount: > 0 }) parts.Add($"{root.SwapCount} file swap(s)");
            if (root is { ManipulationCount: > 0 }) parts.Add($"{root.ManipulationCount} manipulation(s)");
            return new NodeHeaderSpec(meta.OptionLabel(option))
            {
                Detail = string.Join(" · ", parts),
                Chips = chips,
                Tooltip = option.IsDefault ? "Always active while the mod is enabled" : null,
                Selected = selected,
            };
        }

        AddCounts(chips, root);
        var worst = PortValidator.WorstUnder(_session.Issues, root!.Target);
        return new NodeHeaderSpec(root.Title)
        {
            Detail = $"{ResourceKinds.SectionLabel(root.Section)} · {root.FileCount} file(s)"
                   + (root.Options.Count > 1 || root.Options.Any(o => !o.IsDefault) ? $" · {root.Options.Count} option(s)" : string.Empty),
            Chips = chips,
            Tooltip = root.Subtitle.Length > 0 ? root.Subtitle : null,
            Selected = selected,
            Issue = worst,
            IssueText = worst != null ? IssuesText(i => i.Target.IsWithin(root.Target)) : null,
        };
    }

    private static void AddCounts(List<Badge> chips, ResourceRoot? root)
    {
        if (root is { ReplacedCount: > 0 })
            chips.Add(new Badge($"{root.ReplacedCount} replaced", Theme.Good));
        if (root is { MissingCount: > 0 })
            chips.Add(new Badge($"{root.MissingCount} missing", Theme.Bad, "Referenced files not found in the mod or game."));
    }

    /// <summary>
    /// A group's options as a row of buttons over its nodes, in their order, as the build window draws them: a
    /// click opens one, files dropped on one are added to it and a file of the mod dragged there moves into it,
    /// through the left pane's option rules. An option with no files is fainter.
    /// </summary>
    private void DrawOptionRow(ModGroupView group)
    {
        var style = ImGui.GetStyle();
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        bool first = true;
        foreach (var set in group.FileSets)
        {
            var option = set.Ref;
            if (!first && ImGui.GetItemRectMax().X + style.ItemSpacing.X + ImGui.CalcTextSize(set.Name).X + style.FramePadding.X * 2 <= right)
                ImGui.SameLine();
            first = false;

            bool empty = _session.Graph.FilesIn(option) == 0;
            ImGui.PushID(option.Serialize());
            if (empty)
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Faint);
            bool clicked = ImGui.Button(set.Name);
            if (empty)
                ImGui.PopStyleColor();
            ImGui.PopID();

            if (clicked)
                _session.FocusOption(option);
            Lu.Tooltip(empty ? "No files yet. Drop files here to add them." : "Click to view its files. Drop files here to add them.");
            var moveTo = new MoveDrop(option, null);
            if (FileDrop.Target(FileDrop.RejectForAdding, out var dropped))
                _actions.BeginAdd(dropped.All, _session.Graph.OptionRoot(option), option);
            if (ModEntryDrop.Target(e => _move.Reject(e, moveTo), e => _move.Hint(e, moveTo)) is { } moved)
                _move.Drop(moved, moveTo);
        }
        ImGui.Spacing();
    }

    /// <summary>Where an option or a file dragged onto the empty canvas goes: into the option shown, or the group.</summary>
    private static MoveDrop? MoveTarget(Scope scope)
        => scope.Group is { } group ? new MoveDrop(null, group.Id)
            : scope.Option is { } option ? new MoveDrop(option, null)
            : null;

    /// <summary>
    /// Beside the nodes: files dropped there are added to what is shown (to a group as one option per
    /// file), and an option or a file of the mod dragged there moves into it.
    /// </summary>
    private NodeSpec Background(Scope scope)
    {
        FileDropRule drop;
        if (scope.Group is { } group)
        {
            bool takes = PenumbraModMeta.TakesOptions(group);
            drop = new FileDropRule(p => takes ? FileDrop.RejectForAdding(p) : PenumbraModMeta.WhyNoNewOption(group),
                p => _actions.BeginAddToGroup(p.All, group.Id));
        }
        else
        {
            drop = new FileDropRule(FileDrop.RejectForAdding, p => _actions.BeginAdd(p.All, scope.Root, scope.Option));
        }

        return MoveTarget(scope) is { } moveTo
            ? new NodeSpec { Drop = drop, MoveReject = e => _move.Reject(e, moveTo), MoveHint = e => _move.Hint(e, moveTo) }
            : new NodeSpec { Drop = drop };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Nodes
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The selection target of a node as listed in what the centre shows. A file several entries share
    /// (a texture two sets use) is selected where it is being looked at, so picking it does not jump to
    /// whichever entry the graph listed it under first.
    /// </summary>
    private static Target TargetIn(Scope scope, ResourceNode node)
        => Target.ForResource(scope.Id, node.GamePath, node.Option.Serialize());

    /// <summary>Whether a target names this node: the same file in the same option.</summary>
    private static bool Names(Target target, ResourceNode node)
    {
        return target.Kind == TargetKind.Resource
            && string.Equals(target.Path, node.GamePath, StringComparison.OrdinalIgnoreCase)
            && OptionRef.Parse(target.Option) == node.Option;
    }

    /// <summary>The node a target names in the scene shown: the same file in the same option.</summary>
    private string? CardOf(Target target)
        => target.Kind == TargetKind.Resource ? _index?.Find(target.Path, OptionRef.Parse(target.Option)) : null;

    private static ResourceNode? NodeOf(NodeScene scene, string? card) => scene.Find(card)?.Tag as ResourceNode;

    /// <summary>What a node shows and takes: the badges, thumbnail, issue mark, drop rule and drag source its row had in the tree.</summary>
    private NodeSpec? SpecFor(NodeCard card, NodeScene scene)
    {
        if (card.Tag is FileMeta rows)
            return new NodeSpec { Chips = NodeChips.For(card, scene, _canvas.State), Tooltip = $"{rows.AppliesTo}\n{rows.Counts}" };
        if (card.Tag is not ResourceNode node)
            return null;

        // A texture of a material made here takes its slot's image; any other file one that replaces it,
        // in the place it lives in.
        // A node standing for one file in several options of a group takes one file for all of them.
        var options = NodeActions.OptionsOf(card, scene);
        var drop = node.AuthoredSlot is { } slot ? _textures.DropRule(slot)
            : !ResourceActions.CanReplace(node) ? null
            : options.Count > 1 ? _actions.DropRuleFor(node, options, NodeActions.OneOptionOnly(card, scene))
            : _actions.DropRuleFor(node);
        (drop, var dropHint) = EffectDrop(card, scene, drop);

        var (worst, issueText) = MarkOf(node);
        return new NodeSpec
        {
            Chips       = NodeChips.For(card, scene, _canvas.State, ConflictOf(node)?.Reason),
            Icon        = ResourceStyle.Icon(node.Kind),
            IconColor   = ResourceStyle.OriginColor(node.Origin),
            DrawThumb   = NodeThumb(node),
            Dimmed      = node.Origin is OriginKind.Vanilla or OriginKind.Shared && node.Replacement == null,
            Issue       = worst,
            IssueText   = issueText,
            Drop        = drop,
            DropHint    = dropHint,
            // A node standing for one file in several options starts no move: the drag carries one option's entry.
            AfterButton = MoveInputs.Carried(node, node.Option) && options.Count < 2
                ? () => _move.Source(new ModEntry(node.Option, node.GamePath, node.FileName)) : null,
            Tooltip     = $"{node.GamePath}\n{Details(node)}",
        };
    }

    /// <summary>A node's issue mark: the worst problem and check finding about its file, and what they say.</summary>
    private (Severity? Worst, string? Text) MarkOf(ResourceNode node)
    {
        var worst = WorstFor(node);
        var text = worst == null ? null : IssuesText(i => Names(i.Target, node));
        if (CheckMark(node) is { } mark)
        {
            if (worst == null || mark.Severity > worst.Value)
                worst = mark.Severity;
            text = text == null ? $"Check: {mark.Title}" : $"{text}\nCheck: {mark.Title}";
        }
        return (worst, text);
    }

    private void Handle(NodeCanvasResult result, Scope scope, NodeScene scene)
    {
        var hit = scene.Find(result.Clicked ?? result.Navigated ?? result.Dropped);
        if (hit?.Tag is ResourceNode picked)
        {
            _session.Selection = TargetIn(scope, picked);
            _metaPick = null;
        }
        else if (hit?.Tag is FileMeta)
        {
            _session.Selection = TargetOf(scope);
            _metaPick = hit.Id;
        }
        if (scene.Find(result.DoubleClicked) is { } twice && scene.Children(twice).Any())
            _canvas.SetFolded(scene, twice, !_canvas.IsFolded(scene, twice));

        if ((result.RightClicked ?? result.Menu) is { } menu && NodeOf(scene, menu) is { } menuNode)
        {
            _session.Selection = TargetIn(scope, menuNode);
            _menuCard = menu;
            _openPopup = NodeMenuId;
        }
        if (result.Locked is { } locked)
        {
            _menuCard = locked.Card;
            _menuSocket = locked.Socket;
            _openPopup = PlaceMenuId;
        }

        if (result.Chip is { } chip && scene.Find(chip.Card) is { } chipped)
        {
            if (chip.Chip is { Action: NodeChipAction.GoTo, Place: { } place })
                GoTo(place, chipped.Tag as ResourceNode);
            else if (chip.Chip.Action == NodeChipAction.ToggleCopies && chipped.CopiesKey is { } copies)
                _canvas.ShowCopies(scene, copies, !_canvas.ShowsCopies(scene, copies));
        }

        if (result.AddRow is { } row && scene.Find(row.Card) is { Tag: ResourceNode { Kind: ResourceKind.Model } model } rowCard)
        {
            if (NodeActions.OneOptionOnly(rowCard, scene) is { } oneOnly)
                _session.Notify(oneOnly, Severity.Warning);
            else
                _actions.BeginNewMaterial(model, -1);
        }
        if (result.Wired is { } wired)
            Wire(scope, scene, wired.From, wired.Socket, wired.To);
        if (result.Delete is { } delete && scene.Find(delete) is { Tag: ResourceNode { Origin: OriginKind.ModFile } gone } goneCard)
            _actions.AskRemove(gone, NodeActions.OptionsOf(goneCard, scene));

        if (result.BackgroundClicked)
        {
            _session.Selection = TargetOf(scope);
            _metaPick = null;
        }
        if (result.BackgroundRightClicked && scope.Option != null)
            _openPopup = BackgroundMenuId;
        if (result.BackgroundMoved is { } moved && MoveTarget(scope) is { } moveTo)
            _move.Drop(moved, moveTo);
    }

    /// <summary>
    /// A wire dropped on a node (<see cref="FileWires"/>): a model's meshes load that material, a
    /// material's slot reads that texture, or a gear item gets that effect. The node the wire came from
    /// stays picked, where its inspector takes the change back, and the view stays where it is.
    /// </summary>
    private void Wire(Scope scope, NodeScene scene, string from, int socket, string to)
    {
        if (scene.Find(from) is not { Tag: ResourceNode node } card || socket < 0 || socket >= card.Sockets.Count || scene.Find(to) is not { } target)
            return;
        bool done = false;
        if (FileWires.ForMaterial(card, card.Sockets[socket], target) is { } material)
        {
            _session.WireMaterial(material.Model, material.Meshes);
            done = true;
        }
        else if (FileWires.ForTexture(card, card.Sockets[socket], target) is { } texture)
        {
            done = _session.WireTexture(texture.Material, texture.Type, texture.Path);
        }
        else if (FileWires.ForEffect(card, card.Sockets[socket], target) is { } effect)
        {
            done = WireEffect(effect);
        }
        if (!done)
            return;

        // The session picks an option's file where the list has it and asks to scroll there.
        if (_session.PendingReveal is { } reveal && Names(reveal, node))
            _session.TakeScrollRequest(reveal);
        _session.Selection = TargetIn(scope, node);
    }

    /// <summary>
    /// An Effect row dropped on an effect file. The item's IMC rows name only its own effect path, so the
    /// file is copied there, into the model's place, as the effect window saves a new effect
    /// (<see cref="ModEditor.SaveItemEffect"/>: a row in the save history, and the mod reloaded).
    /// </summary>
    private bool WireEffect(FileWires.EffectWire wire)
        => SaveEffect(wire.Model, wire.Item,
            wire.Effect.Origin == OriginKind.ModFile ? ReadFile(wire.Effect.DiskPath) : _host.GameData.VanillaFiles.TryReadBytes(wire.Effect.GamePath));

    /// <summary>
    /// A gear model, or an effect file its Effect row leads to, takes an .avfx dropped from disk: the item gets
    /// that effect through the save and refusals of the Effect wire. Any other drop goes to <paramref name="own"/>.
    /// The hint is what an .avfx held over the node does there.
    /// </summary>
    private (FileDropRule? Drop, Func<DroppedPaths, string?>? Hint) EffectDrop(NodeCard card, NodeScene scene, FileDropRule? own)
    {
        if (!ReferenceEquals(_effectRowsScene, scene))
        {
            _effectRowsScene = scene;
            _effectRows = FileWires.EffectRows(scene);
        }
        if (!_effectRows.TryGetValue(card.Id, out var found) || found.Model.Tag is not ResourceNode model
            || ItemEffectTarget.FromModel(model.GamePath) is not { } item)
            return (own, null);
        static bool IsEffect(DroppedPaths p) => p.Folders.Count == 0 && p.Files.Count == 1 && p.Files[0].EndsWith(".avfx", StringComparison.OrdinalIgnoreCase);
        var rule = new FileDropRule(
            p => FileWires.EffectDropReject(IsEffect(p), () => FileWires.EffectDropRefusal(found.Model, found.Row, scene), own == null ? null : () => own.Reject(p)),
            p =>
            {
                if (IsEffect(p))
                    SaveEffect(model, item, ReadFile(p.Files[0]));
                else
                    own?.OnDrop(p);
            });
        return (rule, p => IsEffect(p) ? NodeRules.DropHint(found.Row) : null);
    }

    /// <summary>Saves <paramref name="bytes"/> as the item's effect, into the model's place.</summary>
    private bool SaveEffect(ResourceNode model, ItemEffectTarget item, byte[]? bytes)
    {
        if (_session.Project is not { } project)
            return false;
        var option = model.Option;
        if (FileWires.EffectSave(project.Meta, option, item, bytes, GameImc(item), out var error) is not { } save)
        {
            _session.Notify(error, Severity.Error);
            return false;
        }
        var saved = new ModEditorCopies(_editor).SaveItemEffect(option.Serialize(), save);
        if (saved.Error is { Length: > 0 } failed)
        {
            _session.Notify(failed, Severity.Error);
            return false;
        }
        _host.RedrawPlayer();   // the item's IMC rows changed: it shows after a redraw, as a replaced file does
        return true;
    }

    /// <summary>
    /// The inspector of a Metadata node picked in the centre: what its rows apply to, the place that has
    /// them and the rows. False when none is picked, and the selection's own inspector is drawn.
    /// </summary>
    public bool DrawMetaInspector()
    {
        if (_metaPick == null || _scene?.Find(_metaPick) is not { Tag: FileMeta rows } card || _session.Project is not { } project
            || _session.Selection is not { IsResourceRoot: true } selected || selected.Root != _sceneScope)
            return false;

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(card.Title);
        ResourceStyle.BadgeItem(new Badge(rows.Counts, Theme.Accent));
        ImGui.Separator();
        ImGui.Spacing();

        Lu.LabeledValue("Applies to", rows.AppliesTo, "What these manipulations change.");
        Lu.LabeledValue("Lives in", project.Meta.OptionLabel(rows.Option), "The place of the mod that has them.");
        if (card.From is { } from)
        {
            Lu.Label(string.Empty);
            if (ImGui.SmallButton(NodeActions.Label(new NodeMenuItem(NodeAction.GoTo, from))))
                GoTo(from, null);
        }

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("Manipulations");
        Lu.Tooltip("Penumbra metadata edits: hidden gear, race-specific files, skeletons and variants.");
        const int most = 60;
        foreach (var row in rows.Rows.Take(most))
            ImGui.BulletText(row.Description);
        if (rows.Rows.Count > most)
            Lu.Hint($"and {rows.Rows.Count - most} more");
        return true;
    }

    /// <summary>Opens the place a file lives in, with the file picked and in view.</summary>
    private void GoTo(NodePlace place, ResourceNode? node)
    {
        if (ResourceGraph.OptionOf(place.Key) is not { } option)
            return;
        if (node != null)
            _session.Focus(Target.ForResource(place.Key, node.GamePath, option.Serialize()));
        else
            _session.FocusOption(option);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Make unique
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The copy a node offers (<see cref="UniqueCopies.For"/>) and why the mod can't take it now; null
    /// when the node offers none here.
    /// </summary>
    private (UniqueCopy Copy, string? Block)? UniqueOf(NodeCard card, NodeScene scene)
    {
        if (!ReferenceEquals(_uniqueScene, scene))
        {
            _uniqueScene = scene;
            _unique.Clear();
        }
        if (!_unique.TryGetValue(card.Id, out var known))
        {
            var offered = UniqueCopies.For(card, scene);
            known = (offered, offered != null ? _editor.UniqueBlock(offered.GamePath, offered.Option, offered.Source) : null);
            _unique[card.Id] = known;
        }
        if (known.Copy is not { } copy)
            return null;
        var busy = _editor.ReplaceBusy;
        return (copy, known.Block ?? (busy.Length > 0 ? busy : null));
    }

    private string UniqueHelp(UniqueCopy copy)
        => $"Gives {_session.Project?.Meta.OptionLabel(copy.Option)} its own copy.";

    /// <summary>
    /// Starts the copy. A file from elsewhere that is picked stays picked until the graph lists the
    /// option's own copy, which is picked then (<see cref="FollowCopy"/>).
    /// </summary>
    private void RunUnique(UniqueCopy copy, NodeCard card)
    {
        if (!_editor.MakeUnique(copy.GamePath, copy.Option, copy.Source))
            return;
        if (card.Origin == NodeOrigin.Elsewhere && card.Tag is ResourceNode node && _sceneScope is { } scope
            && _session.Selection is { } selected && selected.Root == scope && Names(selected, node))
            _follow = (selected, Target.ForResource(scope, copy.GamePath, copy.Option.Serialize()));
    }

    private void FollowCopy()
    {
        if (_follow is not { } follow)
            return;
        var step = UniqueCopies.Follow(_session.Selection, follow.From, follow.To, _session.Graph, _session.Project?.Meta, _editor.IsReplacing);
        if (step == CopyFollow.Wait)
            return;
        _follow = null;
        if (step == CopyFollow.Move)
            _session.Focus(follow.To);
    }

    /// <summary>"Make unique" in a menu: greyed, with the reason, while the mod can't take the copy.</summary>
    private void DrawUnique((UniqueCopy Copy, string? Block) unique, NodeCard card)
    {
        if (ImGui.MenuItem(NodeActions.Label(new NodeMenuItem(NodeAction.MakeUnique)), string.Empty, false, unique.Block == null))
            RunUnique(unique.Copy, card);
        Lu.Tooltip(unique.Block ?? UniqueHelp(unique.Copy));
    }

    /// <summary>
    /// The inspector's rows on where a file lives: the place that has it and, for the node picked in the
    /// centre, the other places using the very same file, the way to them and "Make unique".
    /// </summary>
    public void DrawLivesIn(ResourceNode node)
    {
        if (_session.Project is not { } project)
            return;
        var source = new FileSceneSource(_session.Graph, project.Meta, PrecedenceOf(project));
        Lu.LabeledValue("Lives in", NodeLives.Of(node, option => FileSceneBuilder.Place(option, source)), "Where this file is kept.");

        // What the node in the centre says about sharing; a file not drawn there has only the row above.
        if (_scene is not { } scene || _session.Selection is not { } selected || _sceneScope != selected.Root
            || scene.Find(CardOf(selected)) is not { } card || !ReferenceEquals(card.Tag, node))
            return;
        if (NodeRules.SameFileIn(card, scene) is { } same)
            Lu.LabeledValue("Same file in", same, "Other places that use this very file.");

        var unique = UniqueOf(card, scene);
        var places = NodeRules.Popup(card, scene)?.GoTo ?? [];
        if (unique == null && places.Count == 0)
            return;

        // The buttons, wrapped onto further rows when the inspector is narrow.
        var style = ImGui.GetStyle();
        Lu.Label(string.Empty);
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        bool first = true;
        void Next(string label)
        {
            if (first)
                first = false;
            else if (ImGui.GetItemRectMax().X + style.ItemSpacing.X + ImGui.CalcTextSize(label).X + style.FramePadding.X * 2 <= right)
                ImGui.SameLine();
            else
                Lu.Label(string.Empty);
        }

        foreach (var place in places)
        {
            var label = NodeActions.Label(new NodeMenuItem(NodeAction.GoTo, place));
            Next(label);
            ImGui.PushID(place.Key);
            if (ImGui.SmallButton(label))
                GoTo(place, node);
            ImGui.PopID();
        }
        if (unique is { } offered)
        {
            var label = NodeActions.Label(new NodeMenuItem(NodeAction.MakeUnique));
            Next(label);
            using (Lu.Disabled(offered.Block != null))
            {
                if (ImGui.SmallButton(label))
                    RunUnique(offered.Copy, card);
            }
            Lu.Tooltip(offered.Block ?? UniqueHelp(offered.Copy));
        }
    }

    /// <summary>
    /// For the inspector: the options the node picked in the centre stands for (<see cref="NodeActions.OptionsOf"/>)
    /// and why what changes one option's entry is refused there; the file's own option when it is not drawn.
    /// </summary>
    public (IReadOnlyList<OptionRef> Options, string? OneOnly) MergedOf(ResourceNode node)
    {
        if (_scene is not { } scene || _session.Selection is not { } selected || _sceneScope != selected.Root
            || scene.Find(CardOf(selected)) is not { } card || !ReferenceEquals(card.Tag, node))
            return ([node.Option], null);
        return (NodeActions.OptionsOf(card, scene), NodeActions.OneOptionOnly(card, scene));
    }

    /// <summary>A file changed both here and elsewhere, waiting for a choice.</summary>
    private WriteConflict? ConflictOf(ResourceNode node)
        => node.IsModContent ? _editor.Sync.ConflictFor(node.Option, node.GamePath) : null;

    internal static string EditedElsewhereHelp(ResourceNode node) => NodeChips.EditedElsewhereHelp(node);

    /// <summary>Under a node's game path in its tooltip: what the file is, its format, and what is notable about it.</summary>
    private static string Details(ResourceNode node)
    {
        var parts = new List<string> { ResourceKinds.Label(node.Kind) };
        if (node.Texture is { } tex)
            parts.Add($"{tex.FormatName} {tex.Size}");
        if (node.Size > 0 && node.Origin == OriginKind.ModFile)
            parts.Add(FormatSize(node.Size));
        if (node.Origin == OriginKind.Swap)
            parts.Add($"swapped to {node.SwapTarget}");
        if (node.Note != null)
            parts.Add(node.Note);
        if (node.Error != null)
            parts.Add($"could not be read: {node.Error}");
        if (node.Origin is OriginKind.ModFile or OriginKind.Added && node.Children.Count > 0)
            parts.Add($"{node.Children.Count} reference(s)");
        return string.Join(" · ", parts);
    }

    internal static string FormatSize(long bytes) => FileSceneBuilder.SizeText(bytes);

    private Action<float>? NodeThumb(ResourceNode node)
    {
        if (!ShowThumbs || node.Kind is not (ResourceKind.Texture or ResourceKind.VfxTexture or ResourceKind.Interface))
            return null;

        if (node.AuthoredSlot is { } slot)
        {
            var hair = _session.Project?.Sidecar.Replacements.Any(r => r.Authored is { ShaderType: ShaderType.Hair } m && m.Textures.Contains(slot)) == true;
            return side => _thumbs.Draw(slot, side, hair);
        }

        switch (node.Origin)
        {
            case OriginKind.ModFile:
                return side => _thumbs.DrawFile(node.DiskPath, side);
            case OriginKind.Vanilla:
                return side => _thumbs.DrawGame(node.GamePath, side);
            default:
                return null;
        }
    }

    private void BrowseSlot(TextureSlot slot)
    {
        LocalWidgets.Dialogs.OpenFileDialog("Texture image", "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}", (ok, path) =>
        {
            if (!ok) return;
            slot.SourcePath = path;
            slot.UseVariants = slot.UseWhiteDummy = false;
            _session.TouchReplacements();
        });
    }

    /// <summary>The worst finding of the mod's last check about this file, while that check still matches the mod.</summary>
    private (Severity Severity, string Title)? CheckMark(ResourceNode node)
    {
        var check = _editor.Check;
        if (check.Report is null || check.IsStale)
            return null;
        return check.Markers(_session.Graph).TryGetValue(node.Id, out var mark) ? mark : null;
    }

    private string IssuesText(Func<PortIssue, bool> about)
        => PortValidator.Describe(_session.Issues.Where(about));

    /// <summary>
    /// The worst issue about a file of the mod. Matched by the file, not by the entry it is listed
    /// under, so a file shared by several entries shows its issues in each of them.
    /// </summary>
    private Severity? WorstFor(ResourceNode node)
    {
        Severity? worst = null;
        foreach (var issue in _session.Issues)
            if (Names(issue.Target, node) && (worst == null || issue.Severity > worst.Value))
                worst = issue.Severity;
        return worst;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Popups
    // ─────────────────────────────────────────────────────────────────────────

    private void DrawPopups(Scope scope, NodeScene scene)
    {
        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }
        DrawPlaceMenu(scene);
        DrawNodeMenu(scope, scene);
        DrawBackgroundMenu(scope);
    }

    /// <summary>The empty canvas of an option's view: what the option's row on the left offers to put into it.</summary>
    private void DrawBackgroundMenu(Scope scope)
    {
        if (!ImGui.BeginPopup(BackgroundMenuId))
            return;
        if (scope.Option is not { } option || _session.Project is not { } project)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        ImGui.TextColored(Theme.Muted, project.Meta.OptionLabel(option));
        ImGui.Separator();
        if (ImGui.MenuItem("Add files"))
            _actions.BrowseAdd(scope.Root, option);
        _paste.PasteItem(PasteTarget.Into(option));
        ImGui.EndPopup();
    }

    /// <summary>What the dot of a socket that starts no wire opens: where the file lives, and the way there.</summary>
    private void DrawPlaceMenu(NodeScene scene)
    {
        if (!ImGui.BeginPopup(PlaceMenuId))
            return;
        var card = scene.Find(_menuCard);
        var pressed = card != null && _menuSocket >= 0 && _menuSocket < card.Sockets.Count ? card.Sockets[_menuSocket] : null;
        if (card == null || NodeRules.Popup(card, scene, pressed) is not { } popup)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var node = card.Tag as ResourceNode;
        bool replace = popup.Replace && node != null && ResourceActions.CanReplace(node) && node.AuthoredSlot == null;
        var unique = UniqueOf(card, scene);
        ImGui.TextColored(Theme.Muted, popup.Text);
        if (unique != null || popup.GoTo.Count > 0 || replace)
            ImGui.Separator();
        if (unique is { } offered)
            DrawUnique(offered, card);
        foreach (var place in popup.GoTo)
            if (ImGui.MenuItem(NodeActions.Label(new NodeMenuItem(NodeAction.GoTo, place))))
                GoTo(place, node);
        if (replace && ImGui.MenuItem(NodeActions.Label(new NodeMenuItem(NodeAction.ReplaceWithOwnFile))))
            _actions.BrowseReplacement(node!, NodeActions.OptionsOf(card, scene));
        ImGui.EndPopup();
    }

    /// <summary>A node's menu (its menu button, or a right click): <see cref="NodeActions"/> says what it offers.</summary>
    private void DrawNodeMenu(Scope scope, NodeScene scene)
    {
        if (!ImGui.BeginPopup(NodeMenuId))
            return;
        if (scene.Find(_menuCard) is not { Tag: ResourceNode node } card)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var conflict = ConflictOf(node);
        var handoff = _handoffs.For(node);
        var effect = _handoffs.EffectFor(node);
        var own = _session.FindReplacement(node.GamePath, _session.OptionFor(node));
        var unique = UniqueOf(card, scene);
        // One node of a group's view can stand for the file in several options: Remove, Revert and Replace act in
        // each, what changes one option's entry is greyed with the way to do it.
        var options = NodeActions.OptionsOf(card, scene);
        var oneOnly = NodeActions.OneOptionOnly(card, scene);
        // Left out: what the services do not offer for this file now, and what another entry draws.
        var menu = NodeActions.Without(NodeActions.For(card, scene, _canvas.State, conflict != null), item => item.Action switch
        {
            NodeAction.MakeUnique              => unique == null,
            NodeAction.CopyWithReferencedFiles => true,   // drawn with "Copy file"
            NodeAction.EditModelInBlender or NodeAction.EditTextureInImageEditor or NodeAction.OpenInMaterialEditor
                or NodeAction.SendAnimationToBlender => handoff == null,
            NodeAction.EditItemEffect          => effect == null,
            NodeAction.ShowInExplorer          => !File.Exists(node.DiskPath),
            NodeAction.GoTo                    => item.Place == null,
            NodeAction.ChooseSourceImage       => node.AuthoredSlot == null,
            NodeAction.ResetMeshMaterials      => own is not { ReassignsMaterials: true },
            NodeAction.EditThisMaterial        => own != null,
            _                                  => false,
        });

        ImGui.TextColored(Theme.Muted, node.FileName);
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
                        ImGui.SetClipboardText(node.GamePath);
                    break;
                case NodeAction.CopyFile:
                    _paste.CopyFileItems(node);
                    break;
                case NodeAction.EditModelInBlender or NodeAction.EditTextureInImageEditor or NodeAction.OpenInMaterialEditor
                    or NodeAction.SendAnimationToBlender:
                    DrawHandoff(handoff!);
                    break;
                case NodeAction.EditItemEffect:
                    DrawHandoff(effect!);
                    break;
                case NodeAction.UseSetupHere:
                    if (ImGui.MenuItem(label))
                        _editor.Sync.Resolve(conflict!, ConflictChoice.UseMine);
                    Lu.Tooltip(NodeActions.UseSetupHereHelp);
                    break;
                case NodeAction.KeepExternalChange:
                    if (ImGui.MenuItem(label))
                        _editor.Sync.Resolve(conflict!, ConflictChoice.KeepTheirs);
                    Lu.Tooltip(NodeActions.KeepExternalChangeHelp);
                    break;
                case NodeAction.GoTo:
                    if (ImGui.MenuItem(label))
                        GoTo(item.Place!, node);
                    break;
                case NodeAction.MakeUnique:
                    DrawUnique(unique!.Value, card);
                    break;
                case NodeAction.ShowInExplorer:
                    if (ImGui.MenuItem(label))
                        ShowInExplorer(node.DiskPath);
                    break;
                case NodeAction.ReplaceWithOwnFile or NodeAction.ProvideFile:
                    if (ImGui.MenuItem(label))
                        _actions.BrowseReplacement(node, options);
                    if (options.Count > 1)
                        Lu.Tooltip("Replaces it in each of these options.");
                    break;
                case NodeAction.ChooseSourceImage:
                    if (ImGui.MenuItem(label))
                        BrowseSlot(node.AuthoredSlot!);
                    break;
                case NodeAction.RevertToModFile or NodeAction.DontAddFile:
                    if (ImGui.MenuItem(label))
                    {
                        if (options.Count > 1)
                            _actions.ClearReplacements(node, options);
                        else
                            _actions.ClearReplacement(node);
                    }
                    break;
                case NodeAction.ResetMeshMaterials:
                    if (ImGui.MenuItem(label, string.Empty, false, oneOnly == null))
                        _session.ResetMaterials(node);
                    if (oneOnly != null)
                        Lu.Tooltip(oneOnly);
                    break;
                case NodeAction.NewMaterialForModel:
                    if (ImGui.MenuItem(label, string.Empty, false, oneOnly == null))
                        _actions.BeginNewMaterial(node, -1);
                    Lu.Tooltip(oneOnly ?? "Create a material for this model from a preset or copy, and choose which meshes use it.");
                    break;
                case NodeAction.CreateMaterialFromThis:
                    if (ImGui.MenuItem(label, string.Empty, false, oneOnly == null))
                        _actions.BeginNewMaterialFrom(node);
                    if (oneOnly != null)
                        Lu.Tooltip(oneOnly);
                    break;
                case NodeAction.EditThisMaterial:
                    if (ImGui.MenuItem(label, string.Empty, false, oneOnly == null))
                    {
                        _session.EditMaterial(node);
                        _session.Selection = TargetIn(scope, node);
                    }
                    Lu.Tooltip(oneOnly ?? "Starts from this material's shader, colour table and textures; swap what you want.");
                    break;
                case NodeAction.RemoveFromMod:
                    ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
                    if (ImGui.MenuItem(label))
                        _actions.AskRemove(node, options);
                    ImGui.PopStyleColor();
                    break;
                case NodeAction.ShowEveryCopy or NodeAction.ShowOnlyInUse:
                    if (ImGui.MenuItem(label) && card.CopiesKey is { } copies)
                        _canvas.ShowCopies(scene, copies, item.Action == NodeAction.ShowEveryCopy);
                    break;
                case NodeAction.Fold or NodeAction.Unfold:
                    if (ImGui.MenuItem(label))
                        _canvas.SetFolded(scene, card, item.Action == NodeAction.Fold);
                    break;
            }
        }
        ImGui.EndPopup();
    }

    private static void DrawHandoff(HandoffAction handoff)
    {
        if (ImGui.MenuItem(handoff.Label, string.Empty, false, handoff.Block == null))
            handoff.Run();
        if (handoff.Block != null)
            Lu.Tooltip(handoff.Block);
    }

    internal static void ShowInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
        }
        catch (Exception)
        {
            // Nothing useful to do; the path is in the tooltip.
        }
    }
}
