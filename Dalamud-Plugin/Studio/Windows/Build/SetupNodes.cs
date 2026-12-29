using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Windows.Nodes;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// What an open mod adds to the nodes of its items' set-ups: the hand-offs of its own files, the effect
/// an item has today, which game paths the mod has a file for, and the way to an option's files. The
/// build window has none of these.
/// </summary>
internal sealed record SetupModLinks
{
    /// <summary>The hand-off of the mod's file behind a node: the item, the file's disk or game path, the node's place.</summary>
    public required Func<PortItem, string, string, Studio.HandoffAction?> Handoff { get; init; }

    /// <summary>"Edit the item's effect and sound" for an item, or null when it has no model file to start from.</summary>
    public required Func<PortItem, Studio.HandoffAction?> EffectHandoff { get; init; }

    public required Func<PortItem, SetupEffect?> EffectOf { get; init; }
    public required Func<string, bool> Has { get; init; }

    /// <summary>Opens a place of the items in the mod window: an option's view of what it changes, the default files' files.</summary>
    public required Action<string> GoToPlace { get; init; }

    /// <summary>Lets the first place's parts apply over the second's, in the mod's own order and priorities (see <c>ModSession.LetWin</c>).</summary>
    public required Action<string, string> LetWin { get; init; }
}

/// <summary>
/// The nodes of a set-up on a canvas, for an item (<see cref="ItemSetupView"/>) and for the build
/// window's options and groups (<see cref="PackStructureView"/>): the scene as
/// <see cref="SetupSceneBuilder"/> makes it, what each node shows and takes as its tile did (chips,
/// thumbnail, issue mark, dropped files), and its menu, mapped from <see cref="SetupActions"/> to the
/// calls the tiles made. An item's nodes are edited in the item's own set-up: an option or a group
/// shows what Build will make and leads there.
/// </summary>
internal sealed class SetupNodes
{
    private const string NodeMenuId  = "##setupnodemenu";
    private const string PlaceMenuId = "##setupnodeplace";
    private const string BackgroundMenuId = "##setupnodebackground";

    /// <summary>A scene is built again after every edit, and this often for files changing on disk.</summary>
    private static readonly TimeSpan RebuildEvery = TimeSpan.FromSeconds(2);

    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly TextureThumbnailCache _thumbs;
    private readonly TextureSlotEditor _textures;
    private readonly PortEditor _editor;
    private readonly SetupModLinks? _mod;
    private readonly SetupSource _source;

    private NodeScene? _scene;
    private string? _sceneSignature;
    private int _sceneRevision = -1;
    private int _sceneStamp;
    private readonly Stopwatch _sinceBuilt = new();

    // What each node shows, until the scene is built again or the folds, the findings or the thumbnail setting change.
    private readonly Dictionary<string, NodeSpec> _specs = new(StringComparer.Ordinal);
    private NodeScene? _specsScene;
    private PortItem? _specsItem;
    private int _specsStamp = -1;
    private IReadOnlyList<PortIssue>? _specsIssues;
    private bool _specsThumbs;

    /// <summary>The node last clicked, while the selection is still the one that click made: several nodes can select the same thing.</summary>
    private (string Scene, string Card, Target? Selection)? _picked;

    /// <summary>The part a "Go to" was about, to show in the scene it opens.</summary>
    private (string Scene, Target Part)? _carried;

    // Popups are opened and drawn outside the canvas, in one ID scope.
    private string? _openPopup;
    private string? _menuCard;
    private int _menuSocket = -1;
    private int _popupMaterial = -1;

    /// <param name="mod">An open mod's links; null in the build window.</param>
    public SetupNodes(StudioHost host, PortSession session, TextureThumbnailCache thumbs, TextureSlotEditor textures, PortEditor editor,
        SetupModLinks? mod = null)
    {
        _host     = host;
        _session  = session;
        _thumbs   = thumbs;
        _textures = textures;
        _editor   = editor;
        _mod      = mod;
        Canvas    = new NodeCanvas(host.Configuration);
        _source   = new SetupSource
        {
            ModelFacts   = path => host.ModelFiles.Read(path),
            MaterialRace = (subject, race) => host.GameData.MaterialRaceFor(subject, race),
            GameHas      = path => host.GameData.VanillaFiles.Exists(path),
            ModHas       = mod?.Has,
            EffectOf     = mod?.EffectOf,
            NativeRaces  = subject => host.GameData.GetNativeRaces(subject),
        };
    }

    /// <summary>The canvas the scenes are drawn on: their folds, shown copies and the "Whole chain" tick.</summary>
    public NodeCanvas Canvas { get; }

    private bool ShowThumbs => _host.Configuration.ShowThumbnails;

    // ─────────────────────────────────────────────────────────────────────────
    // Scenes
    // ─────────────────────────────────────────────────────────────────────────

    public NodeScene ForItem(PortItem item)
        => Cached(SetupSceneBuilder.ItemKey(item.Key), () => SetupSceneBuilder.ForItem(item, _session, _source));

    public NodeScene ForPlace(string place)
        => Cached(SetupSceneBuilder.PlaceKey(place), () => SetupSceneBuilder.ForPlace(place, _session, _source));

    /// <summary>What an option of the draft could change (<see cref="SetupSceneBuilder.ForOptionView"/>), each group at its first option.</summary>
    public NodeScene ForOption(string place)
        => Cached(SetupSceneBuilder.PlaceKey(place), () =>
        {
            var precedence = PlacePrecedence.ForDraft(_session.Groups);
            return SetupSceneBuilder.ForOptionView(place, _session, _source, precedence, precedence.DraftPicks());
        });

    /// <summary>
    /// What an option of an open mod could change: the mod's own order and priorities (<paramref name="precedence"/>) with the
    /// collection's picks (<paramref name="picks"/>). <paramref name="stamp"/> changes whenever either of them does.
    /// </summary>
    public NodeScene ForOption(string place, PlacePrecedence precedence, IReadOnlySet<string> picks, int stamp)
        => Cached(SetupSceneBuilder.PlaceKey(place), () => SetupSceneBuilder.ForOptionView(place, _session, _source, precedence, picks), stamp);

    public NodeScene ForGroup(PackGroup group)
        => Cached(SetupSceneBuilder.GroupKey(group.Id), () => SetupSceneBuilder.ForGroup(group, _session, _source));

    /// <summary>
    /// The scene shown, built again when the set-up or <paramref name="stamp"/> (what else it is built from) changed, and every
    /// few seconds. One built with nothing changed keeps the object it had, and with it what the canvas arranged for it.
    /// </summary>
    private NodeScene Cached(string key, Func<NodeScene> build, int stamp = 0)
    {
        if (_scene != null && _scene.Key == key && _sceneRevision == _session.Revision && _sceneStamp == stamp
            && _sinceBuilt.IsRunning && _sinceBuilt.Elapsed < RebuildEvery)
            return _scene;
        _sceneStamp = stamp;

        var built = build();
        var signature = SetupSceneBuilder.Signature(built);
        if (_scene == null || _scene.Key != key || signature != _sceneSignature)
        {
            _scene = built;
            _sceneSignature = signature;
        }
        _sceneRevision = _session.Revision;
        _sinceBuilt.Restart();
        _specsScene = null;   // chips, marks and drop rules are read from the set-up again
        return _scene;
    }

    /// <summary>Forgets the node last clicked: the item itself was picked.</summary>
    public void ClearPick() => _picked = null;

    // ─────────────────────────────────────────────────────────────────────────
    // Drawing
    // ─────────────────────────────────────────────────────────────────────────

    /// <param name="item">The item whose set-up the scene is; null for an option or a group.</param>
    /// <param name="afterCanvas">Called right after the canvas, while it is the last item: what is dropped on it goes here.</param>
    public void Draw(NodeScene scene, PortItem? item, Action? afterCanvas = null)
    {
        // Wires are dragged in an item's own set-up; an option or a group only shows what Build will make.
        Canvas.Wiring = item != null;
        Canvas.CanWire = item != null ? (card, socket, target) => SetupWires.CanWire(item, _session, card, socket, target) : null;
        Canvas.WhyNot  = item != null ? (card, socket, target) => SetupWires.WhyNot(item, _session, card, socket, target) : null;
        Reveal(scene, item);
        // Beside the nodes of an item's own set-up a .mtrl is added, as on its "Material" add node.
        var beside = item != null && scene.Cards.Any(card => card.Tag is SetupPart { Kind: SetupPartKind.AddMaterial })
            ? new NodeSpec { Drop = _editor.AddMaterialDropRule(item) }
            : null;
        var result = Canvas.Draw("##setupnodes", scene, Selected(scene, item), card => SpecFor(card, scene, item), beside, scene.Note);
        afterCanvas?.Invoke();
        Handle(result, scene, item);
        DrawPopups(scene, item);
    }

    /// <summary>Brings into view what a "Go to" asked for: the part another view carried here, or one an issue or a report named.</summary>
    private void Reveal(NodeScene scene, PortItem? item)
    {
        if (_carried is { } carried)
        {
            _carried = null;
            if (carried.Scene == scene.Key && SetupSceneBuilder.Find(scene, carried.Part) is { } wanted)
            {
                Canvas.Reveal(scene, wanted);
                _picked = (scene.Key, wanted, _session.Selection);
            }
        }

        // A whole item, an option or a group is shown by being open; the list on the left scrolls to it.
        if (item != null
            && _session.PendingReveal is { Kind: TargetKind.Model or TargetKind.Material or TargetKind.Texture or TargetKind.Meta or TargetKind.Effect } reveal
            && reveal.Item == item.Key && _session.TakeScrollRequest(reveal) && SetupSceneBuilder.Find(scene, reveal) is { } card)
            Canvas.Reveal(scene, card);
    }

    /// <summary>The node drawn as selected: the one last clicked while its selection stands, else the one the selection names.</summary>
    private string? Selected(NodeScene scene, PortItem? item)
    {
        if (_picked is { } picked && picked.Scene == scene.Key && picked.Selection == _session.Selection && scene.Find(picked.Card) != null)
            return picked.Card;
        return (item != null || scene.Viewed != null && _session.SelectedIn == scene.Viewed) && _session.Selection is { } selection
            ? SetupSceneBuilder.Find(scene, selection)
            : null;
    }

    /// <summary>
    /// Picks a node. In an item's set-up that selects what the inspector shows for it; in an option's view, its part as the
    /// option sees it (<see cref="PortSession.SelectIn"/>); in the default files or a group the selection stays, and the node is only marked.
    /// </summary>
    private void Pick(NodeScene scene, PortItem? item, NodeCard card, int row)
    {
        if (item != null)
            _session.Selection = SetupSceneBuilder.SelectionFor(item, scene, card, row, _session);
        else if (SetupSceneBuilder.PickIn(scene, card, row, _session) is { } pick)
            _session.SelectIn(pick.Target, pick.Place, pick.From);
        else if (scene.Viewed is { } viewed)
            _session.Selection = Target.ForPackOption(viewed);   // a node of no part: the option itself
        _picked = (scene.Key, card.Id, _session.Selection);
    }

    private void Handle(NodeCanvasResult result, NodeScene scene, PortItem? item)
    {
        // The add nodes open what the "+" rows of the tiles opened; any other node is picked.
        if (scene.Find(result.Clicked) is { } clicked)
        {
            if (clicked.Tag is SetupPart { Kind: SetupPartKind.AddRace or SetupPartKind.AddMaterial or SetupPartKind.AddEffect } add)
            {
                if (item != null && !ReadOnlyUi.Active)
                    OpenAdd(add.Kind, item);
            }
            else
            {
                Pick(scene, item, clicked, result.ClickedRow ?? -1);
            }
        }
        else if (scene.Find(result.Navigated ?? (scene.Viewed == null ? result.Dropped : null)) is { } moved)
        {
            // In an option's view a drop has picked what it made (OptionDropRule).
            Pick(scene, item, moved, -1);
        }

        // In an option or a group a double-click opens the node in its item, as its menu does; elsewhere it folds.
        if (scene.Find(result.DoubleClicked) is { } twice)
        {
            if (item == null && MenuFor(twice, -1, scene).Any(entry => entry.Action == SetupAction.OpenInItem))
                Run(new SetupMenuItem(SetupAction.OpenInItem), twice, -1, scene);
            else if (scene.Children(twice).Any())
                Canvas.SetFolded(scene, twice, !Canvas.IsFolded(scene, twice));
        }

        if (scene.Find(result.RightClicked ?? result.Menu) is { } menuOn)
        {
            // A right click on the row of a slot without a node of its own, or on the add row, opens that row's menu.
            int row = result.RightClicked != null && result.RightClickedRow is { } on && SetupActions.ForSocket(menuOn, on, scene, _session).Count > 0 ? on : -1;
            if (MenuFor(menuOn, row, scene).Count > 0)
            {
                if (menuOn.Origin != NodeOrigin.Add)
                    Pick(scene, item, menuOn, row);
                _menuCard = menuOn.Id;
                _menuSocket = row;
                _openPopup = NodeMenuId;
            }
        }
        if (result.Locked is { } locked)
        {
            _menuCard = locked.Card;
            _openPopup = PlaceMenuId;
        }

        if (result.Chip is { } chip && scene.Find(chip.Card) is { } chipped)
        {
            if (chip.Chip is { Action: NodeChipAction.GoTo, Place: { } place })
                GoTo(place, chipped);
            else if (chip.Chip.Action == NodeChipAction.ToggleCopies && chipped.CopiesKey is { } copies)
                Canvas.ShowCopies(scene, copies, !Canvas.ShowsCopies(scene, copies));
            else if (!ReadOnlyUi.Active && OptionViewCalls.ForChip(chip.Chip, chipped, scene) is { } call)
                Do(call, chipped);
        }

        if (result.AddRow is { } addRow && item != null
            && scene.Find(addRow.Card) is { Origin: NodeOrigin.Here, Tag: Target { Kind: TargetKind.Material } material } && material.Item == item.Key)
        {
            _popupMaterial = material.Index;
            _openPopup = PortEditor.AddTexturePopup;
        }

        // A wire dropped on a node (SetupWires). What it changed is picked: the model, whose mesh table sets
        // a mesh back, or the slot, which then reads the other's file and offers "Separate".
        if (result.Wired is { } wired && item != null && scene.Find(wired.From) is { } from && wired.Socket >= 0 && wired.Socket < from.Sockets.Count
            && scene.Find(wired.To) is { } onto && SetupWires.Apply(item, _session, _source, from, from.Sockets[wired.Socket], onto))
        {
            _session.MarkDirty();
            _picked = null;
            _session.Selection = SetupSceneBuilder.SlotOf(from, wired.Socket) ?? from.Tag as Target? ?? _session.Selection;
        }

        // Delete takes out the part that is selected, as its menu does, after asking.
        if (scene.Find(result.Delete) is { } gone && SetupActions.DeleteKey(gone, _session.Selection, MenuFor(gone, -1, scene)) is { } removal)
            AskRemove(removal, gone);

        if (result.BackgroundClicked)
        {
            _picked = null;
            if (item != null)
                _session.Selection = new Target(TargetKind.Item, item.Key);
            else if (scene.Viewed is { } viewed && _session.SelectedIn == viewed)
                _session.Selection = Target.ForPackOption(viewed);
        }
        if (result.BackgroundRightClicked && !ReadOnlyUi.Active && SetupActions.ForBackground(scene, _session).Count > 0)
            _openPopup = BackgroundMenuId;
    }

    /// <summary>The removal the Delete key picked, after the question its menu's Remove material asks.</summary>
    private void AskRemove(SetupMenuItem removal, NodeCard card)
    {
        var part = card.Tag is Target target ? Resolve(target) : null;
        switch (removal.Action)
        {
            case SetupAction.RemoveMaterial when part is { Material: { } material, Texture: null } p:
                _editor.AskRemoveMaterial(p.Item, p.Item.Materials.IndexOf(material));
                break;
            case SetupAction.RemoveRace when part is { Model: { } model } p:
                _editor.AskRemoveRace(p.Item, model);
                break;
            case SetupAction.RemoveTextureSlot when part is { Material: { } material, Texture: { } slot } p:
                _editor.AskRemoveTexture(p.Item, material, slot);
                break;
            case SetupAction.RemoveEffect when EffectItemOf(card) is { } owner:
                _editor.AskRemoveEffect(owner);
                break;
        }
    }

    private void OpenAdd(SetupPartKind kind, PortItem item)
    {
        if (kind == SetupPartKind.AddMaterial)
            _openPopup = PortEditor.AddMaterialPopup;
        else if (kind == SetupPartKind.AddEffect)
            OpenEffect(item);
        else if (_session.AddableRaces(item).Count > 0)
            _openPopup = PortEditor.AddRacePopup;
        else
            _session.Notify("All supported races have a model.", Severity.Info);
    }

    /// <summary>Opens the effects an item can take, or says why its place takes none.</summary>
    private void OpenEffect(PortItem item)
    {
        if (_session.EffectRefusal(item) is { } refusal)
            _session.Notify(refusal, Severity.Warning);
        else
            _openPopup = PortEditor.EffectPopup;
    }

    /// <summary>The item whose effect a node is: the one set up here, the mod's or the game's own, or the node that adds one.</summary>
    private PortItem? EffectItemOf(NodeCard card) => card.Tag switch
    {
        Target { Kind: TargetKind.Effect } effect                                         => _session.FindItem(effect.Item),
        SetupPart { Kind: SetupPartKind.Effect or SetupPartKind.AddEffect } effect => _session.FindItem(effect.Item),
        _                                                                                  => null,
    };

    /// <summary>
    /// Opens the place a node's chip or menu names. An option: its view (the build window's, or an open mod's) with the
    /// node's part in view. Another item: its set-up, with the part picked.
    /// </summary>
    private void GoTo(NodePlace place, NodeCard card)
    {
        if (SetupSceneBuilder.TargetOf(place) is not { } target)
            return;
        if (target.Kind == TargetKind.Option)
        {
            if (_mod != null)
                _mod.GoToPlace(target.Option);
            else
                _session.Focus(target);
            if (card.Tag is Target part)
                _carried = (SetupSceneBuilder.PlaceKey(target.Option), part);
            return;
        }
        _session.Focus(card.Tag is Target own && own.Item == target.Item ? own : target);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // What a node shows and takes
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>What a node's target names in the set-up, while it is still there.</summary>
    private readonly record struct Part(PortItem Item, RaceModelEntry? Model = null, MaterialSetup? Material = null, TextureSlot? Texture = null);

    private Part? Resolve(Target target)
    {
        if (_session.FindItem(target.Item) is not { } item)
            return null;
        switch (target.Kind)
        {
            case TargetKind.Model:
                return target.Index >= 0 && target.Index < item.Models.Count ? new Part(item, Model: item.Models[target.Index]) : null;
            case TargetKind.Material:
                return target.Index >= 0 && target.Index < item.Materials.Count ? new Part(item, Material: item.Materials[target.Index]) : null;
            case TargetKind.Texture:
                return target.Index >= 0 && target.Index < item.Materials.Count
                       && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
                    ? new Part(item, Material: item.Materials[target.Index], Texture: item.Materials[target.Index].Textures[target.SubIndex])
                    : null;
            default:
                return new Part(item);
        }
    }

    private NodeSpec SpecFor(NodeCard card, NodeScene scene, PortItem? item)
    {
        // The item is part of what the specs were made for: their drop rules hold its models and slots.
        if (!ReferenceEquals(_specsScene, scene) || !ReferenceEquals(_specsItem, item) || _specsStamp != Canvas.FoldStamp
            || !ReferenceEquals(_specsIssues, _session.Issues) || _specsThumbs != ShowThumbs)
        {
            _specs.Clear();
            _specsScene  = scene;
            _specsItem   = item;
            _specsStamp  = Canvas.FoldStamp;
            _specsIssues = _session.Issues;
            _specsThumbs = ShowThumbs;
        }
        if (!_specs.TryGetValue(card.Id, out var spec))
            _specs[card.Id] = spec = BuildSpec(card, scene, item);
        return spec;
    }

    /// <summary>The chips, thumbnail, issue mark, drop rule and tooltip a node's tile had.</summary>
    private NodeSpec BuildSpec(NodeCard card, NodeScene scene, PortItem? item)
    {
        var chips = SetupChips.For(card, scene, _session, _source, Canvas.State);
        if (card.Tag is SetupPart extra)
        {
            // Files are dropped on an add node, and on the effect, in the item's own set-up: a model for a race, materials, an effect file.
            var mine = item != null && extra.Item == item.Key ? item : null;
            FileDropRule? drop = null;
            if (extra.Kind == SetupPartKind.AddRace)
            {
                chips.Add(new NodeChip(item != null && _session.AddableRaces(item).Count > 0 ? "For another race" : "All supported races have one", NodeChipTone.Text));
                drop = mine != null ? _editor.AddRaceDropRule(mine, () => _openPopup = PortEditor.AddRacePopup) : null;
            }
            else if (extra.Kind == SetupPartKind.AddMaterial)
            {
                chips.Add(new NodeChip("Another mesh slot", NodeChipTone.Text));
                drop = mine != null ? _editor.AddMaterialDropRule(mine) : null;
            }
            else if (extra.Kind == SetupPartKind.AddEffect)
            {
                // A place that takes no effect says why.
                chips.Add(new NodeChip("Glow or particles", NodeChipTone.Text));
                return new NodeSpec { Chips = chips, Tooltip = item != null ? _session.EffectRefusal(item) : null, Drop = mine != null ? _editor.EffectDropRule(mine) : null };
            }
            else if (extra.Kind == SetupPartKind.Effect)
                drop = mine != null ? _editor.EffectDropRule(mine) : null;
            return new NodeSpec { Chips = chips, Tooltip = extra.GamePath.Length > 0 ? extra.GamePath : null, Drop = drop };
        }
        if (card.Tag is not Target target || Resolve(target) is not { } part)
            return new NodeSpec { Chips = chips };

        var owner = part.Item;
        var subject = owner.Subject;
        // Files are dropped on a node in its item's own set-up; another item's node, and an option's, only show.
        bool own = item != null && owner == item && card.Origin is not (NodeOrigin.Elsewhere or NodeOrigin.Beneath);
        var variantFile = SetupSceneBuilder.VariantFileOf(card, _session);
        // In an option's view a model, a material or a slot from underneath takes a file, which the option then has as its own; so does its
        // own material, its own file for a slot, and its variant.
        var optionDrop = scene.Viewed is { } viewed && target.Kind is TargetKind.Model or TargetKind.Material or TargetKind.Texture
                         && (card.Origin == NodeOrigin.Beneath
                             || card.Origin == NodeOrigin.Here && (variantFile != null || target.Kind == TargetKind.Material || target.Kind == TargetKind.Texture && _session.ChangesIn(target, viewed)))
            ? OptionDropRule(target, viewed)
            : null;
        var accent = card.Origin == NodeOrigin.Here ? Theme.Accent : (System.Numerics.Vector4?)null;
        var worst = card.Origin is not (NodeOrigin.Elsewhere or NodeOrigin.Beneath) ? PortValidator.WorstUnder(_session.Issues, target) : null;
        var issueText = worst != null ? PortValidator.Describe(_session.Issues.Where(issue => issue.Target.IsWithin(target))) : null;
        // In an option the first node of an item that goes where the item goes drags the whole item to another option.
        Action? drag = item == null && card.Origin == NodeOrigin.Here && variantFile == null && scene.Tops.Contains(card.Id)
                       && PlaceOf(part) == _session.PlaceOf(owner)
            ? () => SubjectDrop.Source(subject, true, hint: "Drop onto an option to move it.")
            : null;
        // Among several items a model, and an item without files, shows the item's icon.
        uint icon = item == null && target.Kind is TargetKind.Model or TargetKind.Item ? GameIcons.Of(subject) : 0;
        Action<float>? itemIcon = icon != 0 ? side => GameIcons.Draw(icon, side) : null;
        var gamePath = GamePathOf(card, -1);

        switch (target.Kind)
        {
            case TargetKind.Model when part.Model is { } model:
            {
                var file = variantFile ?? (model.UseDummy || model.UseVariants || string.IsNullOrWhiteSpace(model.SourcePath) ? null : model.SourcePath);
                return new NodeSpec
                {
                    Chips = chips, IconColor = accent, DrawThumb = itemIcon, Issue = worst, IssueText = issueText,
                    Drop = own ? _editor.ModelDropRule(owner, model) : optionDrop, AfterButton = drag,
                    Tooltip = Lines(gamePath, file),
                };
            }

            case TargetKind.Material when part.Material is { } material:
                return new NodeSpec
                {
                    Chips = chips, IconColor = accent, Issue = worst, IssueText = issueText, AfterButton = drag,
                    // The default files' and a group's views take one on the materials that go there too.
                    Drop = own || scene.Viewed == null && card.Origin == NodeOrigin.Here ? _editor.MaterialDropRule(owner, material) : optionDrop,
                    Tooltip = Lines(gamePath, material.SourcePath, $"Shader pack: {ShaderInfo.ShaderPackName(material.ShaderType)}"),
                };

            case TargetKind.Texture when part is { Material: { } material, Texture: { } slot }:
            {
                var from = slot.IsShared || slot.UseWhiteDummy ? null
                    : variantFile != null ? variantFile
                    : slot.UseVariants && slot.VariantPaths.Count > 0 ? string.Join(", ", _session.VariantNames(slot, slot.VariantPaths))
                    : string.IsNullOrWhiteSpace(slot.SourcePath) ? null : slot.SourcePath;
                return new NodeSpec
                {
                    Chips = chips, IconColor = accent, DrawThumb = ShowThumbs ? Thumb(card, material, slot, variantFile) : null,
                    Issue = worst, IssueText = issueText,
                    Drop = own && !slot.IsShared ? _textures.DropRule(slot, material) : optionDrop, AfterButton = drag,
                    Tooltip = Lines(gamePath, from),
                };
            }

            case TargetKind.Item:
                return new NodeSpec
                {
                    Chips = chips, Icon = GameIcons.Glyph(subject), IconColor = accent, DrawThumb = itemIcon, Issue = worst, IssueText = issueText,
                    AfterButton = drag,
                };

            case TargetKind.Effect when owner.Meta.Effect is { } effect:
                return new NodeSpec
                {
                    Chips = chips, IconColor = accent, Issue = worst, IssueText = issueText,
                    Drop = own ? _editor.EffectDropRule(owner) : null,
                    Tooltip = Lines(gamePath, effect.File.Length > 0 ? effect.File : effect.GamePath),
                };

            default:
                return new NodeSpec { Chips = chips, IconColor = accent, Issue = worst, IssueText = issueText };
        }
    }

    /// <summary>
    /// A drop on a node of an option's view (<see cref="OptionViewCalls.Drop"/>): one .mdl becomes the option's own copy of the
    /// model, fitted as any new model is; one .mtrl its own material; one image the option's own file for the slot. What it made
    /// is picked in the view.
    /// </summary>
    private FileDropRule OptionDropRule(Target target, string place) => new(
        paths => OptionViewCalls.Drop(target, paths.Files, paths.Folders.Count, _session, place).Why,
        paths =>
        {
            var drop = OptionViewCalls.Drop(target, paths.Files, paths.Folders.Count, _session, place);
            if (drop.Kind == OptionDropKind.Refused || Resolve(target) is not { } part)
                return;
            if (drop.Kind == OptionDropKind.Model)
            {
                // An option's copy changes only its file: the item's materials and the other models' links stay as they are.
                if (!_session.ChangeModelIn(part.Item, target.Index, place, drop.File))
                    return;   // why is in the status
                if (_session.Selection is { Kind: TargetKind.Model } copy)
                    _session.SelectIn(copy, place);   // the copy ChangeModelIn picked
            }
            else if (drop.Kind == OptionDropKind.Material)
            {
                if (!_session.ChangeMaterialIn(part.Item, target.Index, place, drop.File))
                    return;   // why is in the status
                if (_session.Selection is { Kind: TargetKind.Material } copy)
                    _session.SelectIn(copy, place);   // the copy ChangeMaterialIn picked
            }
            else
            {
                if (!_session.ChangeTextureIn(part.Item, target.Index, target.SubIndex, place, drop.File))
                    return;   // why is in the status
                _session.SelectIn(target, place);
            }
            _session.Notify($"{_session.Label(place)} ← {Path.GetFileName(drop.File)}", Severity.Info);
        });

    /// <summary>A texture node's picture: its one variant's image, the game's file for a texture kept from the game, else the slot's own.</summary>
    private Action<float>? Thumb(NodeCard card, MaterialSetup material, TextureSlot slot, string? variantFile)
    {
        if (variantFile is { } file)
            return FileDrop.IsImage(file) ? side => _thumbs.DrawFile(file, side) : null;
        if (slot.IsShared)
            return card.Origin == NodeOrigin.Game ? side => _thumbs.DrawGame(slot.SharedGamePath, side) : null;
        bool hair = material.ShaderType == ShaderType.Hair;
        return side => _thumbs.Draw(slot, side, hair);
    }

    /// <summary>The lines that say something, one under the other; null when none does.</summary>
    private static string? Lines(params string?[] lines)
    {
        var text = string.Join("\n", lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        return text.Length > 0 ? text : null;
    }

    /// <summary>The place Build writes a part into.</summary>
    private string PlaceOf(Part part)
        => part.Texture is { } texture ? _session.PlaceOf(part.Item, part.Material!, texture)
         : part.Material is { } material ? _session.PlaceOf(part.Item, material)
         : part.Model is { } model ? _session.PlaceOf(part.Item, model)
         : _session.PlaceOf(part.Item);

    /// <summary>A node's game path, or that of the slot behind one of its rows, for its tooltip and "Copy game path".</summary>
    private string GamePathOf(NodeCard card, int socket) => SetupActions.GamePath(card, socket, _session, _source);

    // ─────────────────────────────────────────────────────────────────────────
    // Menus
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>An open mod's hand-off of the file behind a node (Blender, the image editor, the Material editor); none in the build window.</summary>
    private Studio.HandoffAction? HandoffOf(NodeCard card)
    {
        if (_mod == null || card.Tag is not Target target || Resolve(target) is not { } part)
            return null;
        string? path;
        string place;
        if (part.Texture is { } slot)
            (path, place) = (slot.IsShared || slot.UseWhiteDummy || slot.UseVariants ? null : slot.SourcePath, ItemFileNodes.Place(part.Item, material: part.Material, texture: slot));
        else if (part.Material is { } material)
            (path, place) = (material.FromMod, ItemFileNodes.Place(part.Item, material: material));
        else if (part.Model is { } model)
            (path, place) = (model.UseDummy || model.UseVariants ? null : model.SourcePath, ItemFileNodes.Place(part.Item, model: model));
        else
            return null;
        return string.IsNullOrEmpty(path) ? null : _mod.Handoff(part.Item, path, place);
    }

    private Studio.HandoffAction? EffectHandoffOf(NodeCard card)
        => _mod != null && EffectItemOf(card) is { } item ? _mod.EffectHandoff(item) : null;

    /// <summary>
    /// A node's menu, or the menu of one of its socket rows, without what cannot be offered now: a
    /// hand-off the mod has none for, a path that is empty, and in a read-only set-up everything that edits.
    /// </summary>
    private List<SetupMenuItem> MenuFor(NodeCard card, int socket, NodeScene scene)
    {
        var menu = socket >= 0 ? SetupActions.ForSocket(card, socket, scene, _session) : SetupActions.For(card, scene, _session, Canvas.State, _source);
        bool readOnly = ReadOnlyUi.Active;
        return SetupActions.Without(menu, entry => entry.Action switch
        {
            SetupAction.Handoff        => readOnly || HandoffOf(card) == null,
            SetupAction.EditItemEffect => readOnly || EffectHandoffOf(card) == null,
            SetupAction.CopyGamePath   => GamePathOf(card, socket).Length == 0,
            SetupAction.OpenInItem or SetupAction.GoTo or SetupAction.ShowEveryCopy or SetupAction.ShowOnlyInUse
                or SetupAction.Fold or SetupAction.Unfold => false,
            _ => readOnly,
        });
    }

    private void DrawPopups(NodeScene scene, PortItem? item)
    {
        if (_openPopup != null)
        {
            ImGui.OpenPopup(_openPopup);
            _openPopup = null;
        }

        if (item != null)
        {
            _editor.DrawAddRacePopup(item);
            _editor.DrawAddMaterialPopup(item);
            _editor.DrawAddTexturePopup(item, _popupMaterial);
            _editor.DrawEffectPopup(item);
        }
        DrawPlaceMenu(scene);
        DrawNodeMenu(scene, item);
        DrawBackgroundMenu(scene, item);
    }

    /// <summary>A right click on the empty canvas: <see cref="SetupActions.ForBackground"/> says what it offers.</summary>
    private void DrawBackgroundMenu(NodeScene scene, PortItem? item)
    {
        if (!ImGui.BeginPopup(BackgroundMenuId))
            return;
        List<SetupMenuItem> menu = ReadOnlyUi.Active ? [] : SetupActions.ForBackground(scene, _session);
        if (menu.Count == 0)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        foreach (var entry in menu)
        {
            if (entry.Action == SetupAction.Separator)
            {
                ImGui.Separator();
                continue;
            }
            bool pressed = ImGui.MenuItem(SetupActions.Label(entry, _session.CopiedMaterial?.Name), string.Empty, false, entry.Enabled);
            if (entry.Why != null)
                Lu.Tooltip(entry.Why);
            else if (entry.Action == SetupAction.PasteMaterialIntoOption)
                Lu.Tooltip("Pastes a separate copy used only when this option is enabled.");
            if (!pressed)
                continue;
            switch (entry.Action)
            {
                case SetupAction.PasteMaterialOnto when item != null:
                    _editor.RequestPaste(item, -1);
                    break;
                case SetupAction.AddMaterial:
                    _openPopup = PortEditor.AddMaterialPopup;
                    break;
                case SetupAction.PasteMaterialIntoOption when scene.Viewed is { } place:
                    _session.PasteMaterialInto(place);
                    break;
            }
        }
        ImGui.EndPopup();
    }

    /// <summary>What the dot of a socket that starts no wire opens: where the node lives, and the way there.</summary>
    private void DrawPlaceMenu(NodeScene scene)
    {
        if (!ImGui.BeginPopup(PlaceMenuId))
            return;
        if (scene.Find(_menuCard) is not { } card || NodeRules.Popup(card, scene) is not { } popup)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextColored(Theme.Muted, popup.Text);
        if (popup.GoTo.Count > 0)
            ImGui.Separator();
        foreach (var place in popup.GoTo)
            if (ImGui.MenuItem(SetupActions.Label(new SetupMenuItem(SetupAction.GoTo, place))))
                GoTo(place, card);
        ImGui.EndPopup();
    }

    /// <summary>A node's menu (its menu button, or a right click): <see cref="SetupActions"/> says what it offers.</summary>
    private void DrawNodeMenu(NodeScene scene, PortItem? item)
    {
        if (!ImGui.BeginPopup(NodeMenuId))
            return;
        if (scene.Find(_menuCard) is not { } card || MenuFor(card, _menuSocket, scene) is not { Count: > 0 } menu)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        bool onSlot = _menuSocket >= 0 && _menuSocket < card.Sockets.Count && !card.Sockets[_menuSocket].Placeholder;
        ImGui.TextColored(Theme.Muted, onSlot ? $"{card.Title} · {card.Sockets[_menuSocket].Label}" : card.Title);
        ImGui.Separator();
        foreach (var entry in menu)
        {
            switch (entry.Action)
            {
                case SetupAction.Separator:
                    ImGui.Separator();
                    continue;
                case SetupAction.Handoff:
                    DrawHandoff(HandoffOf(card));
                    continue;
                case SetupAction.EditItemEffect:
                    DrawHandoff(EffectHandoffOf(card));
                    continue;
            }

            // Every greyed entry says why. The page greys two itself: an effect where the place takes none, and a race once none is left.
            var refusal = entry.Action is SetupAction.ChooseEffect or SetupAction.AddEffect && EffectItemOf(card) is { } effectItem
                ? _session.EffectRefusal(effectItem)
                : entry.Action == SetupAction.AddRace && (item == null || _session.AddableRaces(item).Count == 0) ? SetupActions.NoRaceLeft
                : entry.Why;
            bool enabled = entry.Enabled && refusal == null;
            if (entry.Danger)
                ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            bool pressed = ImGui.MenuItem(SetupActions.Label(entry, _session.CopiedMaterial?.Name), string.Empty, false, enabled);
            if (entry.Danger)
                ImGui.PopStyleColor();
            if (refusal != null)
                Lu.Tooltip(refusal);
            if (pressed)
                Run(entry, card, _menuSocket, scene);
        }
        ImGui.EndPopup();
    }

    private static void DrawHandoff(Studio.HandoffAction? handoff)
    {
        if (handoff == null)
            return;
        if (ImGui.MenuItem(handoff.Label, string.Empty, false, handoff.Block == null))
            handoff.Run();
        if (handoff.Block != null)
            Lu.Tooltip(handoff.Block);
    }

    /// <summary>Performs a menu entry with the call its tile made (see <see cref="SetupAction"/>).</summary>
    private void Run(SetupMenuItem entry, NodeCard card, int socket, NodeScene scene)
    {
        if (OptionViewCalls.For(entry, card, scene, _session) is { } call)
        {
            Do(call, card);
            return;
        }
        var target = SetupActions.SubjectOf(card, socket);
        var part = target is { } named ? Resolve(named) : null;
        int index = target?.Index ?? -1;
        switch (entry.Action)
        {
            case SetupAction.CopyGamePath:
                ImGui.SetClipboardText(GamePathOf(card, socket));
                break;
            case SetupAction.ChooseModelFile when part is { Model: { } model } p:
                _editor.BrowseModel(p.Item, model);
                break;
            case SetupAction.ChooseMaterialFile when part is { Material: { } material, Texture: null } p:
                _editor.BrowseMaterial(p.Item, material);
                break;
            case SetupAction.ResetMeshMaterials when part is { Model: { } model }:
                SetupWires.ResetMeshLinks(model);
                _session.MarkDirty();
                break;
            case SetupAction.ChooseSourceImage when part is { Texture: { } slot } p:
                _editor.BrowseTexture(slot, p.Material);
                break;
            case SetupAction.CopyMaterial when part is { Material: not null, Texture: null } p:
                _session.CopyMaterial(p.Item, index);
                break;
            case SetupAction.PasteMaterial when part is { Material: not null, Texture: null } p:
                _editor.RequestPaste(p.Item, index);
                break;
            case SetupAction.PasteMaterialOnto when part is { Model: not null } p:
                _editor.RequestPaste(p.Item, -1);
                break;
            case SetupAction.MoveMaterialUp when part is { Material: not null, Texture: null } p:
                _session.MoveMaterial(p.Item, index, -1);
                break;
            case SetupAction.MoveMaterialDown when part is { Material: not null, Texture: null } p:
                _session.MoveMaterial(p.Item, index, +1);
                break;
            case SetupAction.AddTextureSlot when part is { Material: not null, Texture: null }:
                _popupMaterial = index;
                _openPopup = PortEditor.AddTexturePopup;
                break;
            case SetupAction.SeparateTexture when part is { Texture: { } shared }:
                shared.SharedGamePath = string.Empty;   // its own file again, from the source fields it kept
                _session.MarkDirty();
                break;
            case SetupAction.RemoveRace when part is { Model: not null } p:
                _session.RemoveModel(p.Item, index);
                break;
            case SetupAction.RemoveMaterial when part is { Material: not null, Texture: null } p:
                _editor.AskRemoveMaterial(p.Item, index);
                break;
            case SetupAction.RemoveTextureSlot when part is { Texture: not null } p:
                _session.RemoveTexture(p.Item, index, target!.Value.SubIndex);
                break;
            case SetupAction.AddRace when card.Tag is SetupPart add && _session.FindItem(add.Item) is { } owner:
                OpenAdd(SetupPartKind.AddRace, owner);
                break;
            case SetupAction.AddMaterial:
                _openPopup = PortEditor.AddMaterialPopup;
                break;
            case SetupAction.ChooseEffect or SetupAction.AddEffect when EffectItemOf(card) is { } effectOwner:
                OpenEffect(effectOwner);
                break;
            case SetupAction.RemoveEffect when card.Tag is Target { Kind: TargetKind.Effect } && EffectItemOf(card) is { } effectOwner:
                _session.RemoveEffect(effectOwner);
                break;
            case SetupAction.OpenInItem:
                if (card.Tag is Target own)
                    _session.Focus(own);
                else if (card.Tag is SetupPart extra)
                    _session.Focus(new Target(TargetKind.Item, extra.Item));
                break;
            case SetupAction.GoTo when entry.Place is { } place:
                GoTo(place, card);
                break;
            case SetupAction.ShowEveryCopy or SetupAction.ShowOnlyInUse when card.CopiesKey is { } copies:
                Canvas.ShowCopies(scene, copies, entry.Action == SetupAction.ShowEveryCopy);
                break;
            case SetupAction.Fold or SetupAction.Unfold:
                Canvas.SetFolded(scene, card, entry.Action == SetupAction.Fold);
                break;
        }
    }

    /// <summary>Picks the file option <paramref name="place"/> has for the model or texture slot <paramref name="target"/> names.</summary>
    public void ChooseFileIn(Target target, string place)
    {
        var part = Resolve(target);
        if (part is { Model: { } model } m)
            _editor.BrowseModelIn(m.Item, model, place);
        else if (part is { Material: { } material, Texture: { } slot } t)
            _editor.BrowseTextureIn(t.Item, material, slot, place);
    }

    /// <summary>Makes a call of an option's view: a menu entry or a chip of one of its nodes (<see cref="OptionViewCalls"/>).</summary>
    private void Do(OptionCall call, NodeCard card)
    {
        var part = Resolve(call.Part);
        switch (call.Kind)
        {
            case OptionCallKind.ChangeNow:
                _session.ChangeIn(call.Part, call.Place);
                break;
            case OptionCallKind.PickModelFile when part is { Model: { } model } p:
                _editor.BrowseModelIn(p.Item, model, call.Place);
                break;
            case OptionCallKind.PickTextureFile when part is { Material: { } material, Texture: { } slot } p:
                _editor.BrowseTextureIn(p.Item, material, slot, call.Place);
                break;
            case OptionCallKind.ShowIn when call.To is { } to:
                GoTo(to, card);
                break;
            case OptionCallKind.UseUnderneath:
                _session.UseUnderneath(call.Part, call.Place);
                break;
            case OptionCallKind.LetWin when call.Over is { } over:
                if (_mod != null)
                    _mod.LetWin(call.Place, over);
                else
                    _session.LetWin(call.Place, over);
                break;
        }
    }
}
