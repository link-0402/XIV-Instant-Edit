using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>A row's step in Save every actor, as its save row reports it (<see cref="SaveFooter.BatchState"/>).</summary>
internal enum BatchStep { Waiting, Asking, Running, Saved, Failed, Skipped }

/// <summary>Save every actor's turns, without ImGui: which row starts next, when the batch is done, and where each row saves.</summary>
internal static class SaveBatchRun
{
    /// <summary>
    /// Where one row saves: <see cref="Place"/>, the mod's name for Save history, the option it goes into, and All races as it was when the
    /// batch's Save was pressed, the same for every row. <see cref="Alone"/>: the batch's only turn, saved as a save on its own (<see cref="SaveBatchRun.Alone(int)"/>).
    /// <see cref="Collections"/>: the collections the batch's actors play through, where each save reads its files before its option goes on.
    /// </summary>
    internal sealed record Target(AnimationDestination Place, string ModName, AnimationOptionTarget? Option, bool AllRaces = false, bool Alone = false,
        IReadOnlyList<Guid>? Collections = null);

    /// <summary>A batch of one turn is a save on its own: its journal names no batch, and Undo last save undoes that save.</summary>
    internal static bool Alone(int turns) => turns == 1;

    /// <summary>
    /// Whether Undo last save undoes an ended batch whole, by its <paramref name="steps"/>: more than one turn (<see cref="Alone(int)"/>), one of
    /// them saved, and not into a library, whose saves undo on their own.
    /// </summary>
    internal static bool UndoesWhole(AnimationDestination d, ImmutableArray<BatchStep> steps) =>
        d != AnimationDestination.Library && !Alone(steps.Length) && steps.Contains(BatchStep.Saved);

    /// <summary>The row to start next: the first waiting one, none while a row runs or asks, and none after a failure.</summary>
    internal static int? Next(ImmutableArray<BatchStep> steps)
    {
        if (steps.Any(step => step is BatchStep.Running or BatchStep.Asking or BatchStep.Failed))
            return null;
        var next = steps.IndexOf(BatchStep.Waiting);
        return next < 0 ? null : next;
    }

    /// <summary>Whether the batch is done: nothing runs or asks, and no row starts next.</summary>
    internal static bool Done(ImmutableArray<BatchStep> steps) =>
        !steps.Any(step => step is BatchStep.Running or BatchStep.Asking) && Next(steps) == null;

    /// <summary>
    /// Where the row at <paramref name="turn"/> goes, its option named <paramref name="name"/>. New mod: the first row that saves makes the
    /// mod <paramref name="modName"/> with its option in the Actors group, single-select when it is the batch's only turn
    /// (<paramref name="alone"/>), every later one adds its option there, in the folder that one made (<paramref name="newMod"/>, null until
    /// one saved: the rows before may have been skipped). New
    /// option: every row into the pressed clip's mod (<paramref name="targetMod"/>, named <paramref name="targetModName"/>), a new option of
    /// <paramref name="group"/> (its clip's own, <see cref="SaveBatchRules.NewOptionGroup"/>; the Instant Edit group without one), or the
    /// existing option <paramref name="into"/>. In place and Library have no option.
    /// </summary>
    internal static Target For(AnimationDestination d, int turn, string name, string modName, string? newMod, string? targetMod, string? targetModName,
        AnimationOptionMeta.ExistingOption? into = null, string? group = null, bool alone = false)
    {
        name = name.Trim();
        modName = modName.Trim();
        return d switch
        {
            AnimationDestination.NewMod when turn == 0 || newMod == null => new(AnimationDestination.NewMod, modName,
                new(modName, AnimationOptionMeta.ActorsGroup, name, Single: alone)),
            AnimationDestination.NewMod => new(AnimationDestination.NewOption, modName, new(newMod, AnimationOptionMeta.ActorsGroup, name)),
            AnimationDestination.NewOption when into != null => new(AnimationDestination.NewOption, targetModName ?? targetMod ?? "",
                new(targetMod ?? "", into.Group, into.Option, Existing: true)),
            AnimationDestination.NewOption => new(AnimationDestination.NewOption, targetModName ?? targetMod ?? "",
                new(targetMod ?? "", group ?? AnimationOptionMeta.EditGroup, name)),
            _ => new(d, modName, null),
        };
    }
}

/// <summary>
/// The save popup every Save opens, and the saves it runs in turn: the pressed clip's save settings, then a row per actor with more
/// than one clip open (or for New option, <see cref="SaveBatchRules.ShowRows"/>). Each ticked actor's clip goes through its own save
/// row (<see cref="SaveFooter.BatchStart"/>), you first, then the partners as listed, one after another; a failure stops the rest.
/// The Timeline window owns it, polls it every framework update and draws its popup.
/// </summary>
/// <param name="workspaces">Every workspace, you first, then the partners as the Partners page lists them.</param>
/// <param name="animations">The animation service, null while animation editing is unavailable.</param>
/// <param name="actorName">An actor's name by its preset ("You" for null), as <see cref="ITimelineHost.ActorName"/> names it.</param>
/// <param name="present">Whether an actor is in the scene: a despawned partner's clip stays open, but isn't listed and can't be saved.</param>
internal sealed class SaveBatch(TimelineSaveSettings settings, Func<IReadOnlyList<TimelineWorkspace>> workspaces,
    Func<AnimationEditService?> animations, Func<Guid?, string?> actorName, Func<WorkspaceKey, bool> present, Action<Exception, string> warn)
{
    private const string PopupId = "###timeline-save-batch";

    // The actor whose Save opened the popup (New option's target is its clip's mod); null while closed. The popup opens on the next draw.
    private WorkspaceKey? pressed;
    private bool openAsked;
    // The popup closes on its next draw: every ticked save worked, or Cancel or Close.
    private bool closeAsked;
    // The ticks taken off and the option names typed, by actor.
    private readonly Dictionary<WorkspaceKey, bool> ticks = [];
    private readonly Dictionary<WorkspaceKey, string> names = [];
    // New option: the existing option each actor goes into, by actor; absent for a new option.
    private readonly Dictionary<WorkspaceKey, AnimationOptionMeta.ExistingOption> into = [];
    // New option: the new group's name typed for each actor whose new option goes into a new group; absent for any other pick.
    private readonly Dictionary<WorkspaceKey, string> newGroups = [];
    // New option: the target mod's meta.json, read off the framework thread when the popup opens, or why it couldn't be.
    private Task<JsonObject>? metaTask;
    private JsonObject? meta;
    private string? metaError;
    // The notes for collections that don't play the target mod, by collection, none when they can't be: read when the popup opens, and again
    // when the rows' game paths change (an All races plan came in). The target mod (folder and name) and the paths they were asked for.
    private Task<(Dictionary<Guid, string> Notes, Dictionary<Guid, ModPicks> Picks)>? notesTask;
    private Dictionary<Guid, string>? notes;
    // The target mod's picks in each of those collections, and whether it plays there: which existing options another option plays over (Outranked).
    private Dictionary<Guid, ModPicks>? modPicks;
    private (string Mod, string Name)? noteTarget;
    private string? notesAsked;
    // Penumbra's mod folder, for whether a new mod's name is free, and that answer for the name last asked.
    private Task<string>? rootTask;
    private string? modsRoot;
    private (string Name, string? Root, bool Free)? nameFree;
    // The rows as the popup last showed them, kept while the saves run.
    private ImmutableArray<SaveBatchRules.BatchRow> rows = [];
    private Run? run;
    // Sounds to and Effects to as picked, by kind: a library's mod folder, null for this mod; absent without a pick. Save moves the files there.
    private readonly Dictionary<TimelineAddKind, string?> picks = [];
    // Expressions to as picked in this popup (null: no pick), and the pack the expression library plays as, read when the popup opens
    // (null: not installed, or not read yet while the task runs). Each footer reads which of its faces come from your libraries (ReadOwnLibraryFaces).
    private bool? expressionsPick;
    // The Expressions tick: off keeps the faces and lip sync as last saved. Ticked again each time the popup opens.
    private bool buildExpressions = true;
    private Task<string?>? packTask;
    private string? libraryPack;

    /// <summary>
    /// One ticked actor's turn: its actor, the option name it saves under or the existing option it goes into, the clip ticked
    /// (<see cref="TimelineSession.ClipKey"/>), its step, and why it waits or failed.
    /// </summary>
    /// <summary>The target mod in one collection: whether it plays there as it is (not turned on nor raised), and every group's picks (null: none set).</summary>
    private sealed record ModPicks(bool Played, IReadOnlyDictionary<string, IReadOnlyList<string>>? Groups);

    private sealed class Turn(WorkspaceKey key, string actor, string name, string clip, AnimationOptionMeta.ExistingOption? into = null, string? group = null)
    {
        public WorkspaceKey Key { get; } = key;
        public string Actor { get; } = actor;
        public string Name { get; } = name;
        public string Clip { get; } = clip;
        public AnimationOptionMeta.ExistingOption? Into { get; } = into;
        // New option: the group its new option goes into (SaveBatchRules.NewOptionGroup).
        public string? Group { get; } = group;
        public BatchStep Step { get; set; }
        public string? Text { get; set; }
    }

    /// <summary>
    /// The saves running: the batch's id, where they go, All races as Save found it, the turns and the new mod's folder once its first
    /// row saved.
    /// </summary>
    private sealed class Run(Guid id, AnimationDestination destination, string modName, bool allRaces, string? targetMod, string? targetModName, List<Turn> turns)
    {
        public Guid Id { get; } = id;
        public AnimationDestination Destination { get; } = destination;
        public string ModName { get; } = modName;
        public bool AllRaces { get; } = allRaces;
        public string? TargetMod { get; } = targetMod;
        public string? TargetModName { get; } = targetModName;
        public List<Turn> Turns { get; } = turns;
        // The collections the ticked actors play through.
        public IReadOnlyList<Guid> Collections { get; init; } = [];
        public string? NewMod { get; set; }
        public bool Stopping { get; set; }
        public bool Finished { get; set; }
        public ImmutableArray<BatchStep> Steps => [.. Turns.Select(turn => turn.Step)];
    }

    /// <summary>
    /// Save was pressed in <paramref name="key"/>'s workspace: the popup opens on the next draw, its option names filled with each actor's
    /// name, and every clip with All races on has its copies planned. New option reads the target mod's meta.json, and the notes for
    /// collections that don't play it, off the framework thread (<see cref="AskMeta"/>).
    /// </summary>
    internal void Begin(WorkspaceKey key)
    {
        if (run != null || animations() is not { } service)
            return;
        Reset();
        pressed = key;
        openAsked = true;
        var all = workspaces();
        // New option puts every actor's option into the pressed clip's mod.
        var optionMod = all.FirstOrDefault(workspace => workspace.Key == key)?.Footer.OwnMod;
        foreach (var workspace in all)
        {
            names[workspace.Key] = workspace.Footer.OptionName;
            workspace.Footer.AskBatchRaces();
            workspace.Footer.ReadLibraries?.Invoke();
            workspace.Footer.PopupOpened(workspace.Key == key);
            workspace.Footer.ReadOwnLibraryFaces(optionMod);
        }
        rootTask = service.ModRootAsync();
        packTask = Task.Run(service.ExpressionLibraryPackAsync);
        AskMeta(service, key);
    }

    /// <summary>
    /// New option, chosen when Save was pressed or later in the popup: reads the pressed clip's mod's (<paramref name="key"/>) meta.json and
    /// the notes for collections that don't play it, once.
    /// </summary>
    private void AskMeta(AnimationEditService service, WorkspaceKey key)
    {
        if (settings.Destination != AnimationDestination.NewOption || metaTask != null || meta != null || metaError != null || noteTarget != null)
            return;
        var actors = Actors();
        if (actors.FirstOrDefault(actor => actor.Key == key) is not { SourceMod: { } target } own)
            return;
        // The mod folder comes from the framework thread; the file is read on a worker, never there.
        metaTask = Task.Run(async () =>
        {
            var folder = Path.Combine(await service.ModRootAsync().ConfigureAwait(false), target);
            return await Task.Run(() =>
            {
                lock (Studio.Services.Project.ModFiles.Gate)
                    return ModMetadata.LoadV4ModMetadata(folder);
            }).ConfigureAwait(false);
        });
        noteTarget = (target, own.SourceModName ?? target);
        AskNotes(service, actors);
    }

    /// <summary>
    /// New option: reads the notes for every collection a row plays through, yours too (the target mod may be off or outranked in any of
    /// them), with the game paths activation reads for each collection's rows and whether one adds attach overrides of its own; again once
    /// those changed, one read at a time.
    /// </summary>
    private void AskNotes(AnimationEditService service, IReadOnlyList<SaveBatchRules.BatchActor> actors)
    {
        if (noteTarget is not { } goal || notesTask != null)
            return;
        var asks = actors.Where(actor => !actor.Loading && actor.SaveProblem == null)
            .GroupBy(actor => actor.Collection)
            .Select(group => (Collection: group.Key,
                Paths: (IReadOnlySet<string>)group.SelectMany(actor => actor.OptionPaths ?? actor.GamePaths).ToHashSet(StringComparer.Ordinal),
                AboveEvery: group.Any(actor => actor.AttachOverrides)))
            .OrderBy(ask => ask.Collection)
            .ToArray();
        var asked = string.Join("\n", asks.Select(ask => ask.Collection + ":" + ask.AboveEvery + ":" + string.Join(",", ask.Paths.Order(StringComparer.Ordinal))));
        if (asked == notesAsked)
            return;
        notesAsked = asked;
        if (asks.Length == 0)
            return;
        var (target, modName) = goal;
        notesTask = Task.Run(async () =>
        {
            var collections = await service.CollectionNamesAsync().ConfigureAwait(false);
            var found = new Dictionary<Guid, string>();
            var picked = new Dictionary<Guid, ModPicks>();
            foreach (var (collection, paths, aboveEvery) in asks)
            {
                if (!collections.TryGetValue(collection, out var collectionName))
                    continue;
                var (turnsOn, raises, groups) = await service.OptionChangeAsync(collection, target, AnimationOptionMeta.EditGroup, paths, aboveEvery).ConfigureAwait(false);
                if (turnsOn || raises)
                    found[collection] = SaveBatchRules.CollectionNote(turnsOn, modName, collectionName);
                picked[collection] = new(!turnsOn && !raises, groups);
            }
            return (found, picked);
        });
    }

    /// <summary>The popup is open, or opens on the next draw.</summary>
    internal bool IsOpen => pressed != null;

    /// <summary>Its saves run.</summary>
    internal bool Running => run is { Finished: false };

    /// <summary>
    /// A guided tour's save, every frame its steps show: what the save copies goes into its new mod, never into a library. Sounds to and
    /// Effects to pick This mod for a kind the save writes files of, and Expressions to picks This mod, for this popup only; the settings
    /// keep their own choice.
    /// </summary>
    internal void KeepInNewMod()
    {
        if (run != null || pressed is not { } key || FooterOf(key) is not { } pressedFooter)
            return;
        var d = settings.Destination;
        var showRows = SaveBatchRules.ShowRows(rows.Length, d);
        foreach (var kind in new[] { TimelineAddKind.Sound, TimelineAddKind.Effect })
            if (picks.ContainsKey(kind) || SavingFooters(pressedFooter, showRows)
                    .Any(footer => footer.PendingFiles(kind, d, TimelineLibraryCopies.Kinds(picks, footer.OwnMod, d)).Count > 0))
                picks[kind] = null;
        expressionsPick = true;
    }

    /// <summary>The popup closes and everything it read goes; a running batch's rows end their turns (each save already started finishes).</summary>
    internal void Reset()
    {
        if (run is { Finished: false })
            End(run);
        run = null;
        pressed = null;
        openAsked = false;
        closeAsked = false;
        ticks.Clear();
        names.Clear();
        into.Clear();
        newGroups.Clear();
        metaTask = null;
        meta = null;
        metaError = null;
        notesTask = null;
        notes = null;
        modPicks = null;
        noteTarget = null;
        notesAsked = null;
        rootTask = null;
        modsRoot = null;
        nameFree = null;
        rows = [];
        picks.Clear();
        expressionsPick = null;
        buildExpressions = true;
        packTask = null;
        libraryPack = null;
    }

    /// <summary>
    /// Every workspace with a clip open, as the popup lists it; a partner not in the scene isn't listed, unless its Save opened the popup
    /// (it despawned since): that row stays, greyed, so the popup never saves its clip alone.
    /// </summary>
    private List<SaveBatchRules.BatchActor> Actors() =>
    [
        .. workspaces().Select(workspace => workspace.Footer.BatchActor(workspace.Key, actorName(workspace.Key.Preset) ?? "Partner"))
            .OfType<SaveBatchRules.BatchActor>()
            .Where(actor => present(actor.Key) || actor.Loading || actor.Key == pressed)
            .Select(actor => present(actor.Key) || actor.Loading ? actor : actor with { SaveProblem = "Not in the scene." }),
    ];

    private SaveFooter? FooterOf(WorkspaceKey key) => workspaces().FirstOrDefault(workspace => workspace.Key == key)?.Footer;

    /// <summary>
    /// Every framework update: takes in what the popup read, and before Save asks for the All races plans and the notes the rows still need;
    /// then while the saves run follows each started row's save and starts the next row once the one before it saved or was skipped. Done
    /// without a failure, the popup closes; after one it stays with the reason.
    /// </summary>
    internal void Poll()
    {
        if (pressed is { } key && run == null && animations() is { } service)
        {
            foreach (var workspace in workspaces())
                workspace.Footer.AskBatchRaces();
            AskMeta(service, key);
            if (noteTarget != null && notesTask == null)
                AskNotes(service, Actors());
        }
        if (metaTask is { IsCompleted: true } read)
        {
            metaTask = null;
            meta = read.IsCompletedSuccessfully ? read.Result : null;
            metaError = read.IsCompletedSuccessfully ? null : "Couldn't read the mod's meta.json.";
        }
        if (notesTask is { IsCompleted: true } noted)
        {
            notesTask = null;
            notes = noted.IsCompletedSuccessfully ? noted.Result.Notes : [];
            modPicks = noted.IsCompletedSuccessfully ? noted.Result.Picks : null;
            if (noted.Exception is { } error)
                warn(error, "Could not read which collections play the mod.");
        }
        if (rootTask is { IsCompleted: true } root)
        {
            rootTask = null;
            modsRoot = root.IsCompletedSuccessfully ? root.Result : null;
        }
        if (packTask is { IsCompleted: true } pack)
        {
            packTask = null;
            libraryPack = pack.IsCompletedSuccessfully ? pack.Result : null;
            if (pack.Exception is { } error)
                warn(error, "Could not read the expression library.");
        }
        if (run is not { Finished: false } going)
            return;
        foreach (var turn in going.Turns.Where(turn => turn.Step is BatchStep.Running or BatchStep.Asking))
            Follow(going, turn);
        if (!going.Stopping && SaveBatchRun.Next(going.Steps) is { } next && FooterOf(going.Turns[next].Key) is { } footer)
        {
            var turn = going.Turns[next];
            var alone = SaveBatchRun.Alone(going.Turns.Count);
            var target = SaveBatchRun.For(going.Destination, next, turn.Name, going.ModName, going.NewMod, going.TargetMod, going.TargetModName, turn.Into,
                turn.Group, alone) with { AllRaces = going.AllRaces, Alone = alone, Collections = going.Collections };
            // A row that can't start yet says why it waits, and is asked again on the next update.
            if (footer.BatchStart(target, going.Id, turn.Clip) is { } waits)
                turn.Text = waits;
            else
                Follow(going, turn);
        }
        else if (!going.Stopping && SaveBatchRun.Next(going.Steps) is { } gone)
        {
            going.Turns[gone].Step = BatchStep.Failed;
            going.Turns[gone].Text = "The actor's timeline is closed.";
        }
        var steps = going.Steps;
        if (!SaveBatchRun.Done(steps) && !(going.Stopping && !steps.Any(step => step is BatchStep.Running or BatchStep.Asking)))
            return;
        going.Finished = true;
        End(going);
        if (!steps.Contains(BatchStep.Failed))
            closeAsked = true;
    }

    /// <summary>A started row's step as its save row reports it; the New mod's folder once the first row saved. A row whose workspace went fails.</summary>
    private void Follow(Run going, Turn turn)
    {
        if (FooterOf(turn.Key) is not { } footer)
        {
            (turn.Step, turn.Text) = (BatchStep.Failed, "The actor's timeline is closed.");
            return;
        }
        (turn.Step, turn.Text) = footer.BatchState;
        if (turn.Step == BatchStep.Saved && going.Destination == AnimationDestination.NewMod && going.NewMod == null)
            going.NewMod = footer.BatchModDirectory ?? going.ModName;
    }

    /// <summary>Whether <paramref name="name"/> can name a new mod: a safe name whose folder isn't in Penumbra's mod folder yet (unknown: the save checks).</summary>
    private bool ModNameFree(string name)
    {
        if (nameFree is { } known && known.Name == name && known.Root == modsRoot)
            return known.Free;
        var free = ModPaths.IsSafeNewModName(name) && (modsRoot == null || !Directory.Exists(Path.Combine(modsRoot, name)));
        nameFree = (name, modsRoot, free);
        return free;
    }

    /// <summary>
    /// The popup, at the window's own level: the pressed clip's save settings, the header, a row per actor with an open clip when
    /// <see cref="SaveBatchRules.ShowRows"/> (tick, actor, clip, option name, race list, why it can't save or what it changes in its
    /// collection), the shared collection warning, then Save and Cancel. While the saves run, each row's state and a question under its
    /// row (or under the settings without rows); after a failure the reason and Close.
    /// </summary>
    internal void Draw()
    {
        if (pressed is not { } key)
            return;
        var d = run?.Destination ?? settings.Destination;
        if (run == null)
            rows = Rows(key, d);
        var title = SaveBatchRules.Title(rows.Length, d, TickedInto(d).One != null) + PopupId;
        if (openAsked)
        {
            openAsked = false;
            ImGui.OpenPopup(title);
        }
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            // Closed by something else than its buttons: it opens again, whether or not the saves run; only a batch done without a failure goes.
            if (!ImGui.IsPopupOpen(title))
            {
                if (closeAsked)
                    Reset();
                else
                    openAsked = true;
            }
            return;
        }
        try
        {
            if (closeAsked)
            {
                ImGui.CloseCurrentPopup();
                Reset();
                return;
            }
            DrawContent(key, d);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    /// <summary>
    /// The rows as the popup shows them before Save: the ticks taken off are off while the rows show (<see cref="SaveBatchRules.Ticked"/>),
    /// New option's notes once read, and In place a second row on a clip file another ticked row saves greyed (<see cref="SaveBatchRules.SameFile"/>).
    /// </summary>
    private ImmutableArray<SaveBatchRules.BatchRow> Rows(WorkspaceKey key, AnimationDestination d)
    {
        var actors = Actors();
        if (actors.Count == 0)
            return [];
        var own = actors.FirstOrDefault(actor => actor.Key == key) ?? actors[0];
        var shown = SaveBatchRules.Ticked(SaveBatchRules.Rows(actors, d, own, (collection, _, _) => notes?.GetValueOrDefault(collection)), d,
            actor => ticks.GetValueOrDefault(actor, true));
        return d == AnimationDestination.InPlace ? SaveBatchRules.SameFile(shown, actor => FooterOf(actor)?.BatchClip?.File) : shown;
    }

    private void DrawContent(WorkspaceKey key, AnimationDestination d)
    {
        var showRows = SaveBatchRules.ShowRows(rows.Length, d);
        // Where the save goes, as the save row once held it; greyed while the saves run. Without rows the race list sits there too.
        var footer = FooterOf(key);
        using (ImRaii.Disabled(run != null))
        {
            footer?.DrawSaveSettings(!showRows, SavingFooters(footer, showRows).Any(saving => saving.SaveAddsSwitch));
            // One actor's new mod holds one option: its name goes here, as each row holds it with more actors.
            if (!showRows && d == AnimationDestination.NewMod)
                DrawOptionName(key);
            ImGui.Separator();
            // Then where what the save copies goes, a line for each kind it copies. Expressions counts as This mod copies, so a line
            // only This mod needs (a face from one of your libraries) stays while the library is picked, and can be picked back.
            if (footer != null && ExpressionsIntoMod(footer, showRows) is var intoMod &&
                footer.ExpressionsRow(d, ExpressionCounts(footer, showRows, d), intoMod) is { } expressions)
                footer.DrawExpressionsTo(expressions, intoMod, picked => expressionsPick = picked, buildExpressions,
                    footer.KeepExpressionsProblem(d, intoMod, libraryPack), build => buildExpressions = build);
            if (footer != null)
                foreach (var kind in new[] { TimelineAddKind.Sound, TimelineAddKind.Effect })
                    if (FilesRow(kind, d, footer, showRows) is { } files)
                        DrawFilesTo(kind, d, files, footer, showRows);
        }
        ImGui.Spacing();
        // The pressed actor's clip: New option goes into its mod.
        var own = rows.FirstOrDefault(row => row.Actor.Key == key)?.Actor;
        var modName = run?.ModName ?? settings.ModName.Trim();
        var (one, any) = TickedInto(d);
        ImGui.TextColored(Theme.Muted, SaveBatchRules.Header(d, modName, own?.SourceModName ?? own?.SourceMod, !showRows, one, any));
        ImGui.Spacing();
        var named = d is AnimationDestination.NewMod or AnimationDestination.NewOption;
        if (showRows)
        {
            // The columns line up: as wide as the widest actor and clip, and a race list's column while All races is on.
            var actorWidth = rows.Select(row => ImGui.CalcTextSize(row.Actor.Name).X).DefaultIfEmpty(0).Max();
            var clipWidth = rows.Select(row => ImGui.CalcTextSize(ClipText(row, d)).X).DefaultIfEmpty(0).Max();
            var raceWidth = run == null && settings.AllRaces && d != AnimationDestination.Library
                ? ImGui.CalcTextSize("99 files").X + ImGui.GetStyle().FramePadding.X * 2 + Theme.Scaled(16) : 0;
            foreach (var row in rows)
            {
                using var id = ImRaii.PushId(row.Actor.Key.Id);
                DrawRow(row, d, named, actorWidth, clipWidth, raceWidth);
            }
        }
        else if (run?.Turns.FirstOrDefault() is { } turn)
        {
            // One actor without a row: its state, and the question its save asks.
            DrawState(turn);
            if (turn.Step == BatchStep.Asking && FooterOf(turn.Key) is { } asking)
            {
                using var group = ImRaii.Group();
                asking.DrawBatchQuestion();
            }
        }
        if (rows.IsEmpty)
            ImGui.TextColored(Theme.Muted, "No actor has a clip open.");
        ImGui.Spacing();
        if (run == null)
        {
            // Only options can both be on in one collection; In place greys a second row on the same file instead.
            if (named && SaveBatchRules.Conflict(rows) is { } conflict)
            {
                using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + Theme.Scaled(420));
                ImGui.TextColored(Theme.Warning, "⚠ " + conflict);
            }
            DrawButtons(d, modName, own, showRows);
            return;
        }
        if (run.Finished && run.Turns.FirstOrDefault(turn => turn.Step == BatchStep.Failed) is { } failed)
        {
            using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + Theme.Scaled(420)))
                ImGui.TextColored(Theme.Error, $"{failed.Actor}: {failed.Text ?? "The save stopped before starting."}");
            ImGui.Spacing();
            if (ImGui.Button("Close"))
            {
                ImGui.CloseCurrentPopup();
                Reset();
            }
            return;
        }
        using (ImRaii.Disabled())
            ImGui.Button("Save");
        ImGui.SameLine();
        // Cancel stops the running save's job when it can be stopped, and the actors after it; a batch of one, before its save runs, ends.
        var running = run.Turns.FirstOrDefault(turn => turn.Step == BatchStep.Running) is { } now ? FooterOf(now.Key) : null;
        var (enabled, tooltip) = SaveBatchRules.Cancel(running is { CanCancelBatchSave: true }, run.Stopping, SaveBatchRun.Alone(run.Turns.Count), running != null);
        using (ImRaii.Disabled(!enabled))
        {
            if (ImGui.Button("Cancel"))
            {
                run.Stopping = true;
                running?.CancelBatchSave();
            }
        }
        if (tooltip != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
    }

    /// <summary>
    /// The faces and lips a save to <paramref name="d"/> copies into This mod, each clip's faces from your libraries as its footer read them
    /// (<see cref="SaveFooter.OwnLibrarySets"/>): with actor rows (<paramref name="showRows"/>) every ticked row's together, else the pressed
    /// actor's (<paramref name="pressedFooter"/>).
    /// </summary>
    private (int Faces, int Lips) ExpressionCounts(SaveFooter pressedFooter, bool showRows, AnimationDestination d)
    {
        if (!showRows)
            return pressedFooter.ExpressionCounts(true, pressedFooter.OwnLibrarySets(d));
        var (faces, lips) = (0, 0);
        foreach (var row in rows.Where(row => row.Enabled && row.Ticked))
            if (FooterOf(row.Actor.Key) is { } footer)
            {
                var counts = footer.ExpressionCounts(true, footer.OwnLibrarySets(d));
                (faces, lips) = (faces + counts.Faces, lips + counts.Lips);
            }
        return (faces, lips);
    }

    /// <summary>
    /// Expressions to as the popup shows it: picked here, else the expression library when the faces of every actor whose save copies
    /// any (<see cref="SavingFooters"/>) play from it (<see cref="SaveFooter.ExpressionsPlayFrom"/>), else as the settings say.
    /// </summary>
    private bool ExpressionsIntoMod(SaveFooter pressedFooter, bool showRows)
    {
        if (expressionsPick is { } picked)
            return picked;
        // A face from one of your libraries, which only This mod copies, doesn't count: it would always start on that library.
        var copying = SavingFooters(pressedFooter, showRows).Where(footer => footer.ExpressionCounts() != (0, 0)).ToList();
        if (copying.Count > 0 && copying.All(footer => footer.ExpressionsPlayFrom(libraryPack)))
            return false;
        return pressedFooter.ExpressionsIntoMod?.Invoke() ?? true;
    }

    /// <summary>
    /// Sounds to or Effects to (<paramref name="kind"/>): the files of the kind every ticked row's save writes together (without rows, <paramref name="showRows"/>
    /// false, the pressed actor's), and the pick held, by the name the pressed actor's pickers give it. Library files count only for an
    /// actor whose save copies them under the picks (<see cref="TimelineLibraryCopies.Kinds"/>).
    /// </summary>
    private SaveResourceRow? FilesRow(TimelineAddKind kind, AnimationDestination d, SaveFooter pressedFooter, bool showRows)
    {
        var held = Picks(d, pressedFooter, showRows);
        List<PendingFile> files = [.. SavingFooters(pressedFooter, showRows).SelectMany(footer => footer.PendingFiles(kind, d, TimelineLibraryCopies.Kinds(held, footer.OwnMod, d)))];
        var hasPick = held.TryGetValue(kind, out var picked);
        return SaveResourceRows.Files(kind, d, files, picked == null ? null : pressedFooter.PickerLibraryName?.Invoke(picked) ?? picked, hasPick);
    }

    /// <summary>The footers whose saves the popup's lines count: every ticked row's, without rows (<paramref name="showRows"/> false) the pressed actor's.</summary>
    private IEnumerable<SaveFooter> SavingFooters(SaveFooter pressedFooter, bool showRows) =>
        showRows ? rows.Where(row => row.Enabled && row.Ticked).Select(row => FooterOf(row.Actor.Key)).OfType<SaveFooter>() : [pressedFooter];

    /// <summary>
    /// The Sounds to and Effects to picks a save uses: those held, and for a kind without one, the library every file of the kind plays from
    /// now (<see cref="SaveResourceRows.DefaultPick"/>), once the libraries are read; none for a library save.
    /// </summary>
    private Dictionary<TimelineAddKind, string?> Picks(AnimationDestination d, SaveFooter pressedFooter, bool showRows)
    {
        var held = new Dictionary<TimelineAddKind, string?>(picks);
        if (d == AnimationDestination.Library || LibrariesWait(d) != null)
            return held;
        foreach (var kind in new[] { TimelineAddKind.Sound, TimelineAddKind.Effect })
        {
            if (held.ContainsKey(kind))
                continue;
            List<PendingFile> files = [.. SavingFooters(pressedFooter, showRows).SelectMany(footer => footer.PendingFiles(kind, d, TimelineLibraryCopies.Kinds(picks, footer.OwnMod, d)))];
            var choices = (pressedFooter.SaveToLibraries?.Invoke(kind) ?? []).Select(library => library.ModDirectory);
            if (SaveResourceRows.DefaultPick(files, choices) is { } library)
                held[kind] = library;
        }
        return held;
    }

    /// <summary>
    /// A Sounds to or Effects to line, under Expressions to: the choice (This mod, then the pressed actor's libraries of the kind) and the
    /// muted count. The pick is held until Save moves the files (<see cref="StartRun"/>); Cancel drops it. Without one, the line starts on
    /// the library the files play from (<see cref="Picks"/>).
    /// </summary>
    private void DrawFilesTo(TimelineAddKind kind, AnimationDestination d, SaveResourceRow row, SaveFooter pressedFooter, bool showRows)
    {
        var column = ImGui.GetCursorPosX() + Theme.Scaled(110);
        SaveFooter.SettingsLabel(row.Label, column);
        (string? Directory, string Name)[] choices =
            [(null, "This mod"), .. (pressedFooter.SaveToLibraries?.Invoke(kind) ?? []).Select(library => ((string?)library.ModDirectory, library.Name))];
        var hasPick = Picks(d, pressedFooter, showRows).TryGetValue(kind, out var picked);
        // Without a pick, the place every file goes now, when they share one.
        bool Current((string? Directory, string Name) choice) =>
            hasPick ? string.Equals(picked, choice.Directory, StringComparison.OrdinalIgnoreCase) : row.Value == choice.Name;
        var widest = Math.Max(choices.Max(choice => ImGui.CalcTextSize(choice.Name).X), ImGui.CalcTextSize(row.Value).X);
        ImGui.SetNextItemWidth(widest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight());
        using (var combo = ImRaii.Combo(kind == TimelineAddKind.Sound ? "##timeline-sounds-to" : "##timeline-effects-to", row.Value))
        {
            if (combo.Success)
            {
                for (var index = 0; index < choices.Length; index++)
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(choices[index].Name, Current(choices[index])))
                        picks[kind] = choices[index].Directory;
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                picks[kind] = LinkUi.ComboWheel.Pick(choices, Current, steps).Directory;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(row.Tooltip ?? (kind == TimelineAddKind.Sound ? "Where to save the sounds." : "Where to save the effects."));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, row.Count);
    }

    /// <summary>
    /// Why Save waits: a ticked actor's libraries are read, which its save moves files into or copies files from, or which of its faces
    /// come from your expression libraries, or the expression library Expressions to may start on; not for a library save.
    /// </summary>
    private string? LibrariesWait(AnimationDestination d) =>
        d != AnimationDestination.Library && (packTask != null ||
        rows.Where(row => row.Enabled && row.Ticked).Any(row => FooterOf(row.Actor.Key) is { } footer &&
            (footer.LibrariesReading?.Invoke() == true || footer.OwnLibraryFacesReading)))
            ? "Reading the libraries." : null;

    /// <summary>The clip column: the clip's file, for In place the mod it comes from.</summary>
    private static string ClipText(SaveBatchRules.BatchRow row, AnimationDestination d) =>
        d == AnimationDestination.InPlace && row.Actor.SourceModName is { } mod ? mod : row.Actor.ClipName;

    /// <summary>
    /// One actor's row: the tick, the actor, the clip, for New mod and New option the option's name, and with All races on
    /// (<paramref name="raceWidth"/> not 0) its race list; then why it can't save, or while the saves run its state; under it the note on
    /// its collection, or the question its save asks.
    /// </summary>
    private void DrawRow(SaveBatchRules.BatchRow row, AnimationDestination d, bool named, float actorWidth, float clipWidth, float raceWidth)
    {
        var start = ImGui.GetCursorPosX();
        var turn = run?.Turns.FirstOrDefault(turn => turn.Key == row.Actor.Key);
        using (ImRaii.Disabled(!row.Enabled || run != null))
        {
            var ticked = row.Enabled && row.Ticked;
            if (Lu.Checkbox("##tick", ref ticked))
                ticks[row.Actor.Key] = ticked;
        }
        if (row.Enabled && run == null && ImGui.IsItemHovered())
            ImGui.SetTooltip(row.Ticked ? "Included in this save." : "Left out of this save.");
        var colour = row.Enabled ? Theme.Label : Theme.Muted;
        var column = start + ImGui.GetFrameHeight() + Theme.Gap;
        ImGui.SameLine(column);
        ImGui.TextColored(colour, row.Actor.Name);
        column += actorWidth + Theme.Scaled(16);
        ImGui.SameLine(column);
        ImGui.TextColored(Theme.Muted, ClipText(row, d));
        column += clipWidth + Theme.Scaled(16);
        if (named && row.Enabled)
        {
            ImGui.SameLine(column);
            // New option: a new option, or one the mod has, which needs no name.
            if (d == AnimationDestination.NewOption)
            {
                using (ImRaii.Disabled(run != null || !row.Ticked))
                    DrawOptionPick(row.Actor.Key);
                ImGui.SameLine(0, Theme.Gap);
            }
            if (IntoOf(row.Actor.Key, d) == null && NewGroupOf(row.Actor.Key, d) is { } newGroup)
            {
                ImGui.SetNextItemWidth(Theme.Scaled(150));
                using (ImRaii.Disabled(run != null || !row.Ticked))
                {
                    if (ImGui.InputTextWithHint("##group-name", "Group name", ref newGroup, 64))
                        newGroups[row.Actor.Key] = PathRules.PlainDashes(newGroup);
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("The new group's name in the mod.");
                ImGui.SameLine(0, Theme.Gap);
            }
            if (IntoOf(row.Actor.Key, d) == null)
            {
                ImGui.SetNextItemWidth(Theme.Scaled(150));
                var name = names.GetValueOrDefault(row.Actor.Key) ?? "";
                using (ImRaii.Disabled(run != null || !row.Ticked))
                {
                    if (ImGui.InputTextWithHint("##option-name", "Option name", ref name, 64))
                        names[row.Actor.Key] = PathRules.PlainDashes(name);
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(d != AnimationDestination.NewOption ? "The option's name in the mod."
                        : NewGroupOf(row.Actor.Key, d) != null ? "The option's name in the new group."
                        : $"A new option in {SaveBatchRules.NewOptionGroup(row.Actor, rows.FirstOrDefault(other => other.Actor.Key == pressed)?.Actor.SourceMod, meta)}.");
            }
        }
        if (named)
            column += Theme.Scaled(150 + 16) + (d == AnimationDestination.NewOption ? OptionPickWidth + Theme.Gap : 0);
        // A row going into a new group has its group's name first: every row's later columns move over by it.
        if (d == AnimationDestination.NewOption && rows.Any(other => other.Enabled && NewGroupOf(other.Actor.Key, d) != null))
            column += Theme.Scaled(150) + Theme.Gap;
        if (raceWidth > 0)
        {
            if (row.Enabled && FooterOf(row.Actor.Key) is { AllRacesShown: true } races)
            {
                ImGui.SameLine(column);
                races.DrawRaceButton();
            }
            column += raceWidth;
        }
        ImGui.SameLine(column);
        if (turn != null)
            DrawState(turn);
        else if (row.Reason != null)
            ImGui.TextColored(Theme.Muted, row.Reason);
        else if (run != null)
            ImGui.TextColored(Theme.Muted, "Left out");
        else
            ImGui.NewLine();
        if (run == null && row.Note != null)
        {
            ImGui.SetCursorPosX(start + ImGui.GetFrameHeight() + Theme.Gap);
            ImGui.TextColored(Theme.Muted, row.Note);
        }
        if (turn is { Step: BatchStep.Asking } && FooterOf(turn.Key) is { } footer)
        {
            ImGui.SetCursorPosX(start + ImGui.GetFrameHeight() + Theme.Gap);
            using var group = ImRaii.Group();
            footer.DrawBatchQuestion();
        }
    }

    /// <summary>New option: the existing option <paramref name="key"/>'s actor goes into, or null for a new one; null for any other Save to.</summary>
    private AnimationOptionMeta.ExistingOption? IntoOf(WorkspaceKey key, AnimationDestination d) =>
        d == AnimationDestination.NewOption ? into.GetValueOrDefault(key) : null;

    /// <summary>New option: the new group's name typed for <paramref name="key"/>'s actor when its new option goes into a new group, else null.</summary>
    private string? NewGroupOf(WorkspaceKey key, AnimationDestination d) =>
        d == AnimationDestination.NewOption ? newGroups.GetValueOrDefault(key) : null;

    /// <summary>The existing options the ticked rows go into: the option when one row is ticked and goes into one (else null), and whether any does.</summary>
    private (string? One, bool Any) TickedInto(AnimationDestination d)
    {
        var picks = rows.Where(row => row.Enabled && row.Ticked).Select(row => IntoOf(row.Actor.Key, d)).ToArray();
        return (picks is [{ } only] ? only.Option : null, picks.Any(pick => pick != null));
    }

    private static float OptionPickWidth => Theme.Scaled(130);

    /// <summary>
    /// Whether another option of the target mod plays over <paramref name="choice"/> for <paramref name="key"/>'s actor once its save turned it on
    /// in the actor's collection (<see cref="AnimationOptionMeta.Outranked"/>); false until the mod and that collection's picks are read.
    /// </summary>
    private bool Outranked(WorkspaceKey key, AnimationOptionMeta.ExistingOption choice) =>
        meta != null && rows.FirstOrDefault(row => row.Actor.Key == key)?.Actor is { } actor && modPicks?.GetValueOrDefault(actor.Collection) is { } picked &&
        AnimationOptionMeta.Outranked(meta, choice, picked.Groups, picked.Played, actor.OptionPaths ?? actor.GamePaths);

    /// <summary>
    /// New option's pick for an actor: New option, New group (a new option in a new group, <see cref="newGroups"/>), then the mod's options
    /// by group (<see cref="AnimationOptionMeta.ExistingOptions"/>), once its meta.json is read, and the collections' picks, which say the
    /// options another one plays over.
    /// </summary>
    private void DrawOptionPick(WorkspaceKey key)
    {
        var choices = AnimationOptionMeta.ExistingOptions(meta);
        var pick = into.GetValueOrDefault(key);
        var inNewGroup = newGroups.ContainsKey(key);
        // An existing option, or none for New option (group false) or New group (group true).
        bool Current(AnimationOptionMeta.ExistingOption? choice, bool group = false) =>
            choice == null ? pick == null && inNewGroup == group : pick != null && SaveBatchRules.SameOption(pick, choice);
        void Pick(AnimationOptionMeta.ExistingOption? choice, bool group = false)
        {
            if (choice == null)
                into.Remove(key);
            else
                into[key] = choice;
            if (choice == null && group)
                newGroups.TryAdd(key, "");
            else
                newGroups.Remove(key);
        }
        // The first read only: a read again keeps the last picks, and one that failed doesn't hold the pick.
        var reading = meta == null || notesTask != null && modPicks == null;
        ImGui.SetNextItemWidth(OptionPickWidth);
        using (ImRaii.Disabled(reading))
        using (var combo = ImRaii.Combo("##option-pick", reading ? "Reading the mod" : pick?.Option ?? (inNewGroup ? "New group" : "New option")))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable("New option", Current(null)))
                    Pick(null);
                if (ImGui.Selectable("New group", Current(null, true)))
                    Pick(null, true);
                string? group = null;
                for (var index = 0; index < choices.Count; index++)
                {
                    var choice = choices[index];
                    if (choice.Group != group)
                    {
                        group = choice.Group;
                        ImGui.Separator();
                        ImGui.TextColored(Theme.Muted, group);
                    }
                    using var id = ImRaii.PushId(index);
                    ImGui.Indent();
                    var outranked = Outranked(key, choice);
                    using (ImRaii.Disabled(outranked))
                    {
                        if (ImGui.Selectable(choice.Option, Current(choice)))
                            Pick(choice);
                    }
                    if (outranked && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip("Another option in this mod overrides it.");
                    ImGui.Unindent();
                }
            }
            else if (!reading && LinkUi.ComboWheel.Steps() is var steps and not 0)
            {
                var (option, newGroup) = LinkUi.ComboWheel.Pick<(AnimationOptionMeta.ExistingOption? Option, bool Group)>(
                    [(null, false), (null, true), .. choices.Where(choice => Current(choice) || !Outranked(key, choice)).Select(choice => ((AnimationOptionMeta.ExistingOption?)choice, false))],
                    choice => Current(choice.Option, choice.Group), steps);
                Pick(option, newGroup);
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(pick != null ? $"Replaces the clip in {pick.Group}: {pick.Option}."
                : inNewGroup ? "A new option in a new group." : "Create a new option, or pick an existing one.");
    }

    /// <summary>One actor's new mod: the Option line with the name of the one option it holds.</summary>
    private void DrawOptionName(WorkspaceKey key)
    {
        SaveFooter.SettingsLabel("Option", ImGui.GetCursorPosX() + Theme.Scaled(110));
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        var name = names.GetValueOrDefault(key) ?? "";
        if (ImGui.InputTextWithHint("##option-name", "Option name", ref name, 64))
            names[key] = PathRules.PlainDashes(name);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The option's name in the new mod.");
    }

    /// <summary>A running batch's row: Waiting, the save's status, the question below, Saved, Skipped or Failed.</summary>
    private static void DrawState(Turn turn)
    {
        switch (turn.Step)
        {
            case BatchStep.Saved:
                ImGui.TextColored(Theme.Success, "Saved");
                break;
            case BatchStep.Failed:
                ImGui.TextColored(Theme.Error, "Failed");
                break;
            case BatchStep.Skipped:
                ImGui.TextColored(Theme.Muted, "Skipped");
                break;
            case BatchStep.Running:
                Lu.Spinner();
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Muted, turn.Text ?? "Saving");
                break;
            case BatchStep.Asking:
                ImGui.TextColored(Theme.Muted, "Answer below");
                break;
            default:
                // Why it can't start yet, once it was asked to.
                ImGui.TextColored(Theme.Muted, turn.Text ?? "Waiting");
                break;
        }
    }

    /// <summary>
    /// Save, greyed with why it waits (<see cref="SaveBatchRules.Problem"/>; without rows, <paramref name="showRows"/> false, the one
    /// actor's own reason, <see cref="SaveBatchRules.HiddenRowProblem"/>), and Cancel.
    /// </summary>
    private void DrawButtons(AnimationDestination d, string modName, SaveBatchRules.BatchActor? own, bool showRows)
    {
        var problem = SaveBatchRules.HiddenRowProblem(rows, showRows, SaveBatchRules.Problem(rows, names, d, modName, ModNameFree, own?.SourceMod, meta, into,
                (row, pick) => Outranked(row.Actor.Key, pick), newGroups))
            ?? LibrariesWait(d);
        // A meta.json that couldn't be read says so, rather than waiting for it.
        if (d == AnimationDestination.NewOption && own?.SourceMod != null && meta == null && metaError != null && problem == "Reading the mod.")
            problem = metaError;
        using (ImRaii.Disabled(problem != null))
        {
            if (ImGui.Button("Save"))
                StartRun(d, modName, own);
        }
        var (one, any) = TickedInto(d);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(problem ?? SaveBatchRules.SaveTooltip(d, showRows,
                !showRows && d == AnimationDestination.Library && own != null ? FooterOf(own.Key)?.LibraryTooltip() : null, one, any));
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            ImGui.CloseCurrentPopup();
            Reset();
        }
    }

    /// <summary>
    /// Save: the ticked rows in turn, you first, as one batch, each on the clip it shows now and All races as it is now; the first starts on
    /// the next framework update. The Sounds to and Effects to picks decide which kinds of library files each ticked actor's save copies into
    /// its mod (<see cref="TimelineLibraryCopies.Kinds"/>), then move each one's new files, one undo step per actor; an actor whose files
    /// can't move fails its turn, which stops the batch.
    /// </summary>
    private void StartRun(AnimationDestination d, string modName, SaveBatchRules.BatchActor? own)
    {
        var turns = rows.Where(row => row.Enabled && row.Ticked)
            .Select(row => new Turn(row.Actor.Key, row.Actor.Name, names.GetValueOrDefault(row.Actor.Key) ?? "", FooterOf(row.Actor.Key)?.BatchClip?.Clip ?? "",
                IntoOf(row.Actor.Key, d), d == AnimationDestination.NewOption ? SaveBatchRules.GroupOf(row.Actor, own?.SourceMod, meta, NewGroupOf(row.Actor.Key, d)) : null))
            .ToList();
        // The picks as the lines show them: a line left on the library its files play from keeps them there.
        var pressedFooter = pressed is { } key ? FooterOf(key) : null;
        var showRows = SaveBatchRules.ShowRows(rows.Length, d);
        var used = pressedFooter != null ? Picks(d, pressedFooter, showRows) : new(picks);
        // Expressions to too, as the line shows it; without the pressed actor, as picked or as the settings say.
        bool? intoMod = pressedFooter != null ? ExpressionsIntoMod(pressedFooter, showRows) : expressionsPick;
        foreach (var turn in turns)
            if (FooterOf(turn.Key) is { } footer)
            {
                footer.LibraryCopyKinds = TimelineLibraryCopies.Kinds(used, footer.OwnMod, d);
                footer.SaveExpressionsIntoMod = intoMod;
                // Each actor's save checks again that its own faces and lips may stay.
                footer.SaveKeepsExpressions = !buildExpressions;
                footer.SaveLibraryPack = libraryPack;
            }
        if (d != AnimationDestination.Library && used.Count > 0)
            foreach (var turn in turns)
                if (FooterOf(turn.Key)?.MoveImports?.Invoke(used, d) is { } why)
                {
                    (turn.Step, turn.Text) = (BatchStep.Failed, why);
                    break;
                }
        run = new Run(Guid.NewGuid(), d, modName, settings.AllRaces, own?.SourceMod, own?.SourceModName ?? own?.SourceMod, turns)
        {
            Collections = [.. rows.Where(row => row.Enabled && row.Ticked).Select(row => row.Actor.Collection).Distinct()],
        };
    }

    /// <summary>Every started row's save row ends its turn; Undo last save undoes the batch when it undoes whole (<see cref="SaveBatchRun.UndoesWhole"/>).</summary>
    private void End(Run ended)
    {
        var undoable = SaveBatchRun.UndoesWhole(ended.Destination, ended.Steps);
        foreach (var turn in ended.Turns.Where(turn => turn.Step != BatchStep.Waiting))
            FooterOf(turn.Key)?.BatchEnd(ended.Id, undoable);
        // Expressions to as this popup showed it held only for its saves.
        foreach (var turn in ended.Turns)
            if (FooterOf(turn.Key) is { } footer)
                (footer.SaveExpressionsIntoMod, footer.SaveKeepsExpressions) = (null, false);
    }
}
