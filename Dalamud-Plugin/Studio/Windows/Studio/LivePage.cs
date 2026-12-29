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
    private const string DeletePopupId = "Delete mod##StudioDelete";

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
    private readonly TextureSlotEditor _packTextures;
    private readonly LiveFocus _focus = new();
    private readonly SetupNodes _nodes;
    private readonly ItemSetupView _setup;

    // The mod's order and the collection's picks an option's view is seen with, read again when meta.json or the picks change.
    private PlacePrecedence? _order;
    private HashSet<string> _picks = new();
    private PenumbraModMeta? _orderMeta;
    private int _orderRevision = -1;
    private int _picksRevision = -1;
    private int _orderStamp;
    private readonly ModelInspector _itemInspector;
    private readonly AnimationSetupView _animation;

    private readonly HistoryButton? _undo;

    private int _validatedRevision = -1;
    private int _validatedPack = -1;
    private readonly Stopwatch _sinceValidated = new();
    private bool _penumbraAvailable;
    private bool _restored;
    private bool _askDelete;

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

        _undoOwner = $"mod-undo:{windowId}";
        if (host.History is { } history)
            _undo = new HistoryButton(history.Log, history.Flow, _undoOwner, UndoEnded);

        _store = new ModStore(editor, host.GameData);
        host.Backups.Recorded += RowMade;
        host.Backups.Undone   += RowUndone;
        host.Backups.Restored += RowRestored;
        _pack  = new PortSession(host, _store);
        _store.Requests = _pack.ItemRequest;
        _store.Issues   = () => _pack.Issues;
        _store.Items    = () => _pack.Items;
        _store.Reindexed = _pack.ItemReindexed;
        _store.Readdressed = _pack.FollowPlaces;
        _pack.PartsRules = _store.PartsRules();
        // A Parts group taken out of the mod here stays out: its items leave it out, or their next save makes it again.
        _session.GroupsRemoved += ids => _pack.LeaveOutParts(ids);
        _pack.MaterialCopied = CopyMaterialFile;
        _pack.EffectRows      = SetupEffectRows;
        _pack.EffectProblem   = SetupEffectProblem;
        _pack.EffectRowsStamp = () => _session.Project?.Meta.Revision ?? 0;
        var packTextures = _packTextures = new TextureSlotEditor(_pack, thumbnails);
        _packEditor    = new PortEditor(host, _pack);
        var nodes = _nodes = new SetupNodes(host, _pack, thumbnails, packTextures, _packEditor, new SetupModLinks
        {
            Handoff       = ItemHandoff,
            EffectHandoff = ItemEffectHandoff,
            EffectOf      = ItemEffect,
            Has           = ModHasFile,
            GoToPlace     = GoToOption,
            LetWin        = LetWin,
        });
        _setup         = new ItemSetupView(host, _pack, _packEditor, nodes);
        _itemInspector = new ModelInspector(host, _pack, packTextures, _packEditor);
        _animation     = new AnimationSetupView(_pack, _packEditor);

        var textures = new TextureSlotEditor(_session, thumbnails);
        _actions   = new ResourceActions(host, _session);
        _handoffs  = new HandoffActions(editor, $"mod:{windowId}");
        _paste     = new PasteActions(editor, _session);
        _move      = new MoveActions(editor, _session) { HeldClash = HeldClash };
        var contents = new LiveContentsActions(editor, _session, _pack, _store, _actions, _paste, _move, thumbnails, PickItem);
        _contents  = new PackContents(contents);
        _tree      = new ResourceTreeView(editor, _session, thumbnails, textures, _actions, _handoffs, _paste, _move);
        _overview  = new PackOverview(_pack, contents, new MetaDetails(_session));
        _browse    = new ModBrowseView(host, _session);
        _status    = new SyncStatus(host, _session, _sync, () => _store.NotSaved.Count);
        _check     = new CheckView(host, editor, _session);
        _resources = new ResourceInspector(editor, _session, thumbnails, _actions, textures, _handoffs) { LivesIn = _tree.DrawLivesIn, Merged = _tree.MergedOf };
        _options   = new OptionInspector(editor, _session, _actions, () => _pack.Flush()) { PartsOf = PartsOf };
        // A write in flight holds what this window made of the mod's groups: a Parts group removed meanwhile could come back.
        _actions.RemoveGroupBlock = id => _store.IsMadeHereParts(id) && editor.Sync.WritingOpenMod ? Services.Check.RepairApplier.BusyReason : null;
        // A Parts group is listed by option only: opening one from a model turns the list to options.
        _itemInspector.OpenParts = view =>
        {
            if (!contents.ByOption)
                contents.ByOption = true;
            _session.FocusGroup(view.Id.ToString("D"));
        };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Parts groups
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>The Parts group picked on the left (a group's entry with no option), in the mod or not yet; null for anything else.</summary>
    private PartsGroupView? PickedParts()
        => _session.Selection is { IsResourceRoot: true, Option.Length: 0 } picked && Models.Resources.ResourceGraph.GroupOf(picked.Root) is { } groupId
           && Guid.TryParse(groupId, out var id) ? _pack.FindPartsGroup(id) : null;

    /// <summary>A Parts group by its id, with this window's edits of it; null for any other group.</summary>
    private (PartsGroupView View, PartsGroupEdits Edits)? PartsOf(string groupId)
        => Guid.TryParse(groupId, out var id) && _pack.FindPartsGroup(id) is { } view ? (view, LiveEdits(view)) : null;

    /// <summary>
    /// The mod window's edits of a Parts group: names and parts go into its items' set-ups, which the next save writes. For a
    /// group the mod has, unticking asks to remove it (see <see cref="ModSession.RemoveGroup"/>), and a part's default is also
    /// set in meta.json at once, since a save keeps the mod's defaults. Never renamed in meta.json here.
    /// </summary>
    private PartsGroupEdits LiveEdits(PartsGroupView view)
    {
        var items = _pack.PartsItems(view);
        var groupId = view.Id.ToString("D");
        bool Marked(bool done)
        {
            if (done)
                _pack.MarkDirty();
            return done;
        }
        return new PartsGroupEdits(
            added =>
            {
                if (!added && InMod(view))
                {
                    _actions.AskRemoveGroup(groupId);
                    return;
                }
                PartsGroupViews.SetLeftOut(items, view, !added);
                _pack.MarkDirty();
            },
            name => Marked(PartsGroupViews.SetName(items, view, name, _store.PartsTakenNames(), _pack.PartsGroups())),
            (letter, name) => Marked(PartsGroupViews.SetPartName(items, view, letter, name)),
            (letter, on) =>
            {
                if (InMod(view) && OptionIndex(groupId, letter) is >= 0 and var index)
                    _session.SetOptionDefault(groupId, index, on);
                PartsGroupViews.SetPartOn(items, view, letter, on);
                _pack.MarkDirty();
            },
            text => _session.Notify(text, Severity.Warning),
            () => MoveToDefault(view),
            InMod(view));
    }

    /// <summary>Whether the mod has the Parts group: one that can't be made then stays as it was last written.</summary>
    private bool InMod(PartsGroupView view) => _session.Project?.Meta.FindGroupView(view.Id.ToString("D")) != null;

    /// <summary>The position in the mod's group of the option for the part tagged with <paramref name="letter"/>; -1 when it has none.</summary>
    private int OptionIndex(string groupId, char letter)
    {
        if (_session.Project?.Meta.CopyGroup(groupId)?["Options"] is not Newtonsoft.Json.Linq.JArray options)
            return -1;
        for (int i = 0; i < options.Count; i++)
            if (Services.Check.JsonNumbers.GetInt(options[i]["AttributeMask"], 0) == 1 << (letter - 'a'))
                return i;
        return -1;
    }

    /// <summary>Moves the items holding a Parts group back to the default files, as dropping each on them does; one that can't go there says why.</summary>
    private void MoveToDefault(PartsGroupView view)
    {
        foreach (var item in view.ItemsInOption.Select(_pack.FindItem).OfType<PortItem>().ToList())
        {
            if (_pack.PlaceOf(item) == PackPlace.Default)
                continue;
            if (_pack.WhyNotPlace(item, PackPlace.Default) is { } why)
            {
                _session.Notify(why, Severity.Warning);
                continue;
            }
            _pack.SetPlace(item, PackPlace.Default);
            _session.PlaceAddedItem(item.Key, OptionRef.Default);
            _session.Notify($"{item.Subject.DisplayName} goes into {_pack.Label(PackPlace.Default)}.", Severity.Info);
        }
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
        if (!_editor.IsCopied)
            _pack.FlushIfDue();
        HandleKeys();
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Undo
    // ─────────────────────────────────────────────────────────────────────────

    // What Ctrl+Z takes back: changes made since the window opened. Older ones are undone in the History tab.
    private readonly DateTimeOffset _opened = DateTimeOffset.UtcNow;
    private readonly string _undoOwner;
    private global::InstantEdit.Services.History.HistoryEntry? _undoNext;
    private (int, int) _undoCounts = (-1, -1);

    // Redoing a row runs on another thread; which one, for the message.
    private (Services.Backups.BackupEntry Row, System.Threading.Tasks.Task<IReadOnlyList<string>> Run)? _redoing;

    // When a row was last undone or redone here: the mod is read again after it.
    private DateTime _rowAt = DateTime.MinValue;
    private static readonly TimeSpan RowReadWithin = TimeSpan.FromSeconds(10);

    // The save history's events, from whichever thread made the change.
    private void RowMade(Services.Backups.BackupEntry row)
    {
        if (OfThisMod(row))
            _store.Steps.Changed();
    }

    private void RowUndone(Services.Backups.BackupEntry row, Services.Backups.BackupEntry redo)
    {
        if (OfThisMod(row))
            _store.Steps.RowUndone(row, redo);
    }

    private void RowRestored(Services.Backups.BackupEntry row)
    {
        if (!OfThisMod(row))
            return;
        _store.Steps.RowUndone(row, null);
        _store.Steps.Changed();
    }

    private bool OfThisMod(Services.Backups.BackupEntry row)
        => string.Equals(Path.TrimEndingDirectorySeparator(row.ModFolder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(_editor.Project.FolderPath)), StringComparison.OrdinalIgnoreCase)
        || row.ModId != Guid.Empty && row.ModId == _editor.Project.Meta.Identifier;

    /// <summary>What Undo takes back next: the mod's newest change in the save history, or a step of the items' set-ups or the files' replacements made since.</summary>
    private (global::InstantEdit.Services.History.HistoryEntry? Row, ModStep? Step) NextUndo()
    {
        var row = UndoNext();
        return _store.Steps.Newest is { } step && (row == null || step.At > row.At) ? (null, step) : (row, null);
    }

    /// <summary>The newest change of the mod in the save history, read again when the history changed.</summary>
    private global::InstantEdit.Services.History.HistoryEntry? UndoNext()
    {
        if (_host.History is not { } history || _session.Project is not { } project)
            return null;
        var counts = history.Log.Counts;
        if (counts != _undoCounts)
        {
            _undoCounts = counts;
            _undoNext = ModUndo.Newest(history.Log.Entries, project.FolderName, project.Meta.Identifier, _opened);
        }
        return _undoNext;
    }

    /// <summary>Why no change of the save history can be undone or redone just now, or null.</summary>
    private string? UndoBlock()
        => _redoing != null                       ? "Redoing."
         : _undo == null || _undo.Entries == null ? "The save history isn't ready."
         : _undo.Pending                          ? "Undoing."
         : _undo.OtherRunning                     ? HistoryButton.OtherRunningText
         : _editor.RestoreBlock();

    /// <summary>
    /// Why no step can be undone or redone just now, or null: something restores the mod, a restore isn't read back
    /// yet, or files from outside the mod are on their way in, whose row in the save history comes first.
    /// </summary>
    private string? StepBlock()
        => _redoing != null                        ? "Redoing."
         : _undo is { Pending: true }              ? "Undoing."
         : _editor.Check.OperationLabel != null    ? "Wait until the current change finishes."
         : _editor.EntriesBlock is { } entries     ? entries
         : _sync.Running is { Committing: true }    ? Services.Check.RepairApplier.BusyReason   // its row in the save history would come after the undo
         : _session.Graph.BuiltAt < _rowAt && DateTime.UtcNow - _rowAt < RowReadWithin ? "Reading the mod again."
         : _sync.Busy && _session.Project is { } project && project.Sidecar.Replacements.Any(r => SourceLinks.LinksOutside(r, project.FolderPath))
                                                   ? Services.Check.RepairApplier.BusyReason
         : null;

    private void StepUndo()
    {
        _pack.Flush();   // an edit not saved yet is what is undone
        _session.SettleStep();
        while (NextUndo() is var (row, step) && (row != null || step != null))
        {
            if ((row != null ? UndoBlock() : StepBlock()) is { } why)
                _session.Notify(why, Severity.Warning);
            else if (row != null)
                _undo!.Start(row);
            else if (RunStep(step!, undo: true) is var outcome && outcome == StepOutcome.Nothing)
                continue;   // an undone row took it back too
            else if (outcome == StepOutcome.Changed)
                _session.Notify($"Not undone: {step!.Label} changed since.", Severity.Warning);
            else
                _session.Notify($"Undone: {step!.Label}.", Severity.Info);
            return;
        }
    }

    private void StepRedo()
    {
        _pack.Flush();   // an edit not saved yet leaves nothing to redo
        _session.SettleStep();
        var next = _store.Steps.Next;
        if (next == null)
            return;
        if ((next is ModStep ? StepBlock() : UndoBlock()) is { } why)
        {
            _session.Notify(why, Severity.Warning);
        }
        else if (next is ModStep step)
        {
            if (RunStep(step, undo: false) == StepOutcome.Done)
                _session.Notify($"Redone: {step.Label}.", Severity.Info);
            else
                _session.Notify($"Not redone: {step.Label} changed since.", Severity.Warning);
        }
        else if (next is Services.Backups.BackupEntry row && _host.RedoRow is { } redo && _session.Project is { } project)
        {
            _store.Steps.BeginRow(row);
            _redoing = (row, redo(row, project.FolderPath));
        }
    }

    private StepOutcome RunStep(ModStep step, bool undo)
        => step is ReplacementStep files ? _store.StepReplacements(files, undo) : _pack.StepSetUps((SetUpStep)step, undo);

    /// <summary>Every frame: ends a redo of a save history row once it has run.</summary>
    private void PollRedo()
    {
        if (_redoing is not { Run.IsCompleted: true } done)
            return;
        _redoing = null;
        _rowAt = DateTime.UtcNow;
        _store.Steps.EndRow(done.Run.IsCompletedSuccessfully);
        if (!done.Run.IsCompletedSuccessfully)
            _session.Notify($"Not redone: {done.Run.Exception?.GetBaseException().Message}", Severity.Warning);
        else if (done.Run.Result.Count > 0)
            _session.Notify($"Redone: {done.Row.Label}. {done.Run.Result[0]}", Severity.Warning);
        else
            _session.Notify($"Redone: {done.Row.Label}.", Severity.Info);
    }

    private static string LabelOf(object redo) => redo is ModStep step ? step.Label : ((Services.Backups.BackupEntry)redo).Label;

    private void UndoEnded(global::InstantEdit.Services.History.HistoryEntry entry, global::InstantEdit.Services.History.HistoryRunResult? result, string? refused)
    {
        _rowAt = DateTime.UtcNow;
        if (refused != null || result is { Stopped: { } } && result.Stopped != "Cancelled")
            _session.Notify($"Not undone: {refused ?? result!.Stopped}", Severity.Warning);
        else if (result is { Stopped: null })
            _session.Notify($"Undone: {entry.Label}.", Severity.Info);
    }

    /// <summary>Ctrl+Z takes back the mod's newest change, Ctrl+Y and Ctrl+Shift+Z put it back, while the window has the focus and nothing is held or typed.</summary>
    private void HandleKeys()
    {
        if (_host.Keys is not { } keys || !ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        if (keys.Ctrl && keys.Pressed(ImGuiKey.Z, Dalamud.Game.ClientState.Keys.VirtualKey.Z, ctrl: true))
        {
            if (keys.Shift) StepRedo();
            else            StepUndo();
        }
        else if (keys.Ctrl && keys.Pressed(ImGuiKey.Y, Dalamud.Game.ClientState.Keys.VirtualKey.Y, ctrl: true))
            StepRedo();
    }

    /// <summary>Saves the items' pending edits into the mod now (the window is closing).</summary>
    public void Flush()
    {
        _pack.Flush();
        _packTextures.ReleaseUnusedParts();
    }

    public void Release()
    {
        _check.StopScans();
        _host.Backups.Recorded -= RowMade;
        _host.Backups.Undone   -= RowUndone;
        _host.Backups.Restored -= RowRestored;
    }

    /// <summary>
    /// Reads the mod's items again when the mod changed, and lets go of the item or the entry that
    /// was picked when the other one is picked (see <see cref="LiveFocus"/>).
    /// </summary>
    private void TrackItems()
    {
        _pack.EnsureLoaded();
        foreach (var (key, skin) in _session.StartSkins.ToList())
        {
            if (_pack.FindItem(key) is not { } added)
                continue;
            _session.StartSkins.Remove(key);
            _pack.AddSkin(added, skin);
        }
        // A part picked in an option's view is seen from the option: the option stays picked on the left.
        var clear = _focus.Track(LiveFocus.PickedItem(_pack.Selection?.Item ?? 0, _pack.SelectedIn), PickedEntry(_session.Selection), _store.Read);
        if (clear.HasFlag(LiveClear.Item))
            _pack.Selection = null;
        if (clear.HasFlag(LiveClear.Root))
            _session.Selection = null;
        _focus.OptionPicked = PickedOption() != null;
    }

    /// <summary>The place of the option picked on the left (or one of its files), while the items can go there; null for anything else and the default files.</summary>
    private string? PickedOption()
    {
        if (_session.Selection is not { Kind: TargetKind.Resource } picked
            || Models.Resources.ResourceGraph.OptionOf(picked.Root) is not { IsDefault: false } option)
            return null;
        var place = _store.Read.Ids.Place(option);
        return _pack.Find(place) != null ? place : null;
    }

    /// <summary>
    /// The mod's order and the collection's picks (the mod's defaults where those aren't known) an option's view is seen with,
    /// and a stamp that changes with them.
    /// </summary>
    private (PlacePrecedence Order, HashSet<string> Picks, int Stamp) ModOrder(ModProject project)
    {
        var meta = project.Meta;
        var settings = _editor.Settings;
        if (_order == null || !ReferenceEquals(_orderMeta, meta) || _orderRevision != meta.Revision || _picksRevision != settings.Revision)
        {
            _order = PlacePrecedence.ForMod(meta, project.FolderPath);
            _picks = PlacePrecedence.ModPicks(meta, settings.Picked);
            _orderMeta = meta;
            _orderRevision = meta.Revision;
            _picksRevision = settings.Revision;
            _orderStamp++;
        }
        return (_order, _picks, _orderStamp);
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

    /// <summary>"Let win" in an option's view: the mod's own order and priorities change, so it is saved into meta.json.</summary>
    private void LetWin(string place, string over)
    {
        var ids = _store.Read.Ids;
        if (ids.OptionOf(place) is { } mine && ids.OptionOf(over) is { } winner)
            _editor.LetWin(mine, winner);
        else
            _session.Notify("That option is no longer in the mod.", Severity.Warning);
    }

    /// <summary>
    /// Why options joining others would put two of an item's parts in one option, for the items shown as the user has them:
    /// those are not read back from the mod after the move (see <see cref="ModStore.Holds"/>).
    /// </summary>
    private string? HeldClash(IReadOnlyDictionary<OptionRef, OptionRef> joins)
    {
        var ids = _store.Read.Ids;
        var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (from, into) in joins)
            places[ids.Place(from)] = ids.Place(into);
        return places.Count > 0 ? _pack.WhyNotMove(places, _store.Holds) : null;
    }

    /// <summary>
    /// Opens the place a node's chip or menu names: an option in its view of what it changes in the items (the node's
    /// part is brought into view there), the default files as their files.
    /// </summary>
    private void GoToOption(string place)
    {
        if (_store.Read.Ids.OptionOf(place) is not { } option || _session.Project is not { } project || !project.Meta.OptionExists(option))
        {
            _session.Notify("That option is no longer in the mod.", Severity.Warning);
            return;
        }
        _focus.Files = false;
        _session.FocusOption(option);
    }

    public void DrawPopups()
    {
        _packTextures.ReleaseUnusedParts();
        _actions.DrawPopups();
        _packEditor.DrawPopups();   // the item set-up's confirmations: paste, remove, presets
        _paste.DrawPopups();
        _move.DrawPopups();
        _handoffs.DrawDialogs();
        IssueList.DrawPopup(_session.Issues, _session.Focus);
        if (_undo?.Flow is { } flow)
            HistoryPrompt.Draw(flow, _undoOwner);
        _undo?.Poll();
        PollRedo();
        if (_askDelete)
            ImGui.OpenPopup(DeletePopupId);
        _askDelete = false;
        ModJobItems.DeletePopup(_host, DeletePopupId, _editor.Project.FolderPath, _editor.Name);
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
        ImcGroupLook.AddIssues(_session, imc => ImcGroupLook.GameRows(_host.GameData, imc), issues);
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
         + ImGui.GetFrameHeight() * 3 + ImGui.GetStyle().ItemSpacing.X * 3;

    public void DrawToolbarButtons()
    {
        var (row, step) = NextUndo();
        var undo = step?.Label ?? row?.Label;
        var undoBlock = undo == null ? null : row != null ? UndoBlock() : StepBlock();
        if (Lu.IconButton("##undo", FontAwesomeIcon.Undo,
                undo == null ? "Nothing to undo since you opened this window." : undoBlock ?? $"Undo: {undo} (Ctrl+Z)", undo != null && undoBlock == null))
            StepUndo();
        ImGui.SameLine();
        var redo = _store.Steps.Next;
        var redoBlock = redo == null ? null : redo is ModStep ? StepBlock() : UndoBlock();
        if (Lu.IconButton("##redo", FontAwesomeIcon.Redo,
                redo == null ? "Nothing to redo." : redoBlock ?? $"Redo: {LabelOf(redo)} (Ctrl+Y)", redo != null && redoBlock == null))
            StepRedo();
        ImGui.SameLine();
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
            // Penumbra selects by folder name: a folder opened from elsewhere would select another mod.
            bool listed = _penumbraAvailable && ModLibrary.IsModFolder(project.FolderPath, _host.PenumbraIpc.GetModDirectory(), project.FolderName);
            if (ImGui.MenuItem("Select in Penumbra", "", false, listed) && _host.PenumbraIpc.OpenModPage(project.FolderName) is { } failed)
                _session.Notify(failed, Severity.Error);
            _askDelete |= ModJobItems.Draw(_host, project.FolderPath, _editor.Name, _editor.Settings.Enabled == true);
            if (_host.OpenHistory is { } openHistory && ImGui.MenuItem("Save history"))
                openHistory();
            Lu.Tooltip("Every change saved into your mods, with its undo.");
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
        {
            var resources = _session.Issues.Where(i => i.Target.Kind == TargetKind.Resource).ToList();
            BuildScreen.DrawCountBadge(PortValidator.Count(resources, Severity.Error), PortValidator.Count(resources, Severity.Warning));
        }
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
        => _focus.Canvas == LiveCanvas.OptionSetUp ? _optionShowsNodes
         : _focus.Canvas != LiveCanvas.ItemSetUp || _pack.FindItem(_focus.Item) is not { } item ? _tree.ShowsNodes && (_focus.Canvas != LiveCanvas.Root || PickedParts() == null)
         : item.Animation == null && _setup.ShowsNodes;

    // Whether the last option view drawn had nodes.
    private bool _optionShowsNodes;

    /// <summary>The Set-up view: the picked entry's nodes, the picked item's set-up or what the picked option changes, or every file of the mod.</summary>
    private void DrawSetUp()
    {
        _tree.Filter = _contents.Filter;
        DrawFilesSwitch();
        if (_focus.Canvas == LiveCanvas.Files)
            _tree.DrawFiles(_focus, PickedItemFiles());
        else if (_focus.Canvas == LiveCanvas.Root && PickedParts() is { } parts)
            PartsGroupPanel.DrawCanvas(parts, InMod(parts));
        else if (_focus.Canvas == LiveCanvas.OptionSetUp && PickedOption() is { } place)
            DrawOptionSetUp(place);
        else if (_focus.Canvas is LiveCanvas.Root or LiveCanvas.OptionSetUp || _pack.FindItem(_focus.Item) is not { } item)
            _tree.Draw();
        else if (item.Animation != null)
            _animation.Draw(item);
        else
            _setup.Draw();
    }

    /// <summary>
    /// An option picked on the left: what it changes in the items, seen with the mod's own order and the collection's picks. A part
    /// picked here is picked as the option sees it (the item inspector shows it), and what is changed here saves into the mod.
    /// An option that changes none of them but has files shows those, as an entry that is no item does.
    /// </summary>
    private void DrawOptionSetUp(string place)
    {
        if (_session.Project is not { } project || _pack.Find(place) is not { } found)
            return;
        var (order, picks, stamp) = ModOrder(project);
        var scene = _nodes.ForOption(place, order, picks, stamp);
        if (_session.Selection is { } picked && Models.Resources.ResourceGraph.OptionOf(picked.Root) is { } option
            && LiveFocus.ShowsOwnFiles(scene.Note == null, _store.Reading, _session.Graph.OptionRoot(option)))
        {
            if (_pack.SelectedIn != null)
                _pack.Selection = null;   // a part picked in the view of what it changes: the inspector shows the files' pick now
            _tree.Draw();
            _optionShowsNodes = _tree.ShowsNodes;
            return;
        }
        _optionShowsNodes = scene.Cards.Count > 0;
        if (NodeHeader.Draw(_nodes.Canvas, scene, new NodeHeaderSpec(found.Option.Name)
            {
                Detail   = $"{found.Group.Name} · {SetupSceneBuilder.KindLabel(found.Group)}",
                Selected = _pack.SelectedIn == null,
            }))
            _pack.Selection = Target.ForPackOption(place);
        if (scene.Cards.Count == 0)
        {
            ImGui.Spacing();
            Lu.HintWrapped(SetupSceneBuilder.NothingChanged);
            return;
        }
        _nodes.Draw(scene, null);
    }

    /// <summary>Two halves over the centre: what is picked on the left, or every file of the mod with the pick's files marked.</summary>
    private void DrawFilesSwitch()
    {
        if (FilesSwitch.Draw(_focus.Files, "View what is picked on the left.", "View every file in the mod.") is { } files)
            _focus.Files = files;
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
        else if (_session.ActiveView == StudioView.Resources && _focus.Canvas == LiveCanvas.OptionSetUp && _pack.SelectedIn is { } place
                 && place == PickedOption())
            _itemInspector.Draw();   // a part picked in the option's view, as the option sees it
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
                    _options.DrawGroup(group, picked.Index);
                else if (!_options.DrawParts(groupId, picked.Index))   // a Parts group the mod doesn't have yet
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
        if (_host.Jobs.LineOf(_editor.Project.FolderPath) != null)
            ModJobItems.CancelButton(_host);
        if (!_editor.Graphs.IsBuilding)
            return;
        ImGui.SameLine(0, Theme.S(18));
        Lu.Icon(FontAwesomeIcon.Hourglass, Theme.Faint);
        Lu.Tooltip("Reading mod files");
    }

    /// <summary>What a change here did, what copies or exports the mod, or what Instant Edit reported for the last hand-off started from this window.</summary>
    public (string Text, Vector4 Color)? StatusLine
        => _session.LiveStatus is { } status ? (status.Text, LocalWidgets.SeverityColor(status.Severity))
         : _host.Jobs.LineOf(_editor.Project.FolderPath) is { } job ? (job, LocalWidgets.SeverityColor(Severity.Info))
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