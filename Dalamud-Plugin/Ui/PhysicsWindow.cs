using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// The physics builder: lists the physics files your character loads (body, face, hair, headgear and
/// top) in a top file strip and edits the open file through a single-selection outline (Areas, Chains,
/// Points, and Collision shapes) paired with a pinned context header and focused tabbed inspector.
/// </summary>
internal sealed partial class PhysicsWindow : LinkUi.ToolWindow, IDisposable
{
    private const string DiscardPopup = "##physics-discard";
    private const string SavePopup = "##physics-save";
    private const int AutoPreviewDelayMs = 400;
    private const int ShapesView = -2;

    private readonly PhysicsBuilderService service;
    private readonly AnimationPlayback playback;
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly IPluginLog log;
    private readonly IFramework framework;
    private readonly Timeline.ShortcutKeys keys;
    private readonly FileDialogManager fileDialog = new();
    private readonly CancellationTokenSource life = new();

    private PhysicsTarget? target;
    private Task<PhysicsTarget>? finding;
    // A read asked for while one ran, which may have read before what changed.
    private bool findAgain;
    private string? findProblem;
    private PhysicsDocument? document;
    // Fresh: the character as a load that ended the open slot's preview read it.
    private Task<(PhysicsTarget? Fresh, PhysicsDocument Document)>? loading;
    private Task<PhybFile>? importing;
    private string importName = string.Empty;
    private PhybFile? importFile;
    private Task<string?>? working;
    private Func<string?, string>? workDone;
    private string message = string.Empty;
    private FeedbackSeverity messageSeverity = FeedbackSeverity.Info;
    // The file to load once the discard popup says so, and that popup to open at the window's level.
    private PhysicsSlot? pendingSlot;
    private bool openDiscard;
    // The body's file loads by itself once each time the window opens.
    private bool autoLoaded;
    // A load that stopped the preview, whose tab still says so until the character is read again.
    private bool loadStoppedPreview;
    // The open document is a hair the hair export manages.
    private bool documentManagedHair;
    // The file the open document's slot loads, as last read without a preview: the mod a save can go into.
    private PhysicsLoadedFile? documentFile;
    // The last save into the mod a file came from, which Undo puts back, that mod's name, and the document's
    // source and saved file before it, which the document goes back to.
    private Services.PenumbraMods.PhysicsOwnerEdit? lastOwnerEdit;
    private string lastOwnerName = string.Empty;
    private bool lastOwnerTurnedOff;
    private (PhysicsDocument Document, PhysicsSource Source, byte[] Saved)? beforeOwnerEdit;
    // The last save into your own mod that replaced its file, which only the save history undoes, that mod's name, and the
    // document's source and saved file before it.
    private Services.PenumbraMods.PhysicsOwnerEdit? lastBuilderEdit;
    private string lastBuilderName = string.Empty;
    private (PhysicsDocument Document, PhysicsSource Source, byte[] Saved)? beforeBuilderEdit;
    // Changes when the window closes or a load or save starts, so a save finishing after that offers no Undo.
    // The Undo itself goes only once the load or save succeeds.
    private int ownerEditGeneration;
    // The file the save popup offers to save into, read when it opens, and whether that is picked.
    private PhysicsLoadedFile? intoFile;
    private bool saveInto;
    // Where a hair save goes, read when the popup opens: hair saves only into its own mod. The line says why when nowhere.
    private HairSaveTarget hairSave;
    private string hairSaveProblem = string.Empty;
    // Unified single selection in the open physics file.
    private PhysicsFocus focus = PhysicsFocus.Empty;
    // Kept in sync with focus for diagnostics and overlay helpers.
    private int selected = -1;
    private long autoPreviewDue;
    private int issuesRevision = -1;
    private PhysicsDocument? issuesDocument;
    private PhysicsSkeleton? issuesSkeleton;
    private IReadOnlyList<PhysicsIssue> issues = [];
    private string lastFolder = string.Empty;
    private string saveName = string.Empty;

    internal PhysicsWindow(PhysicsBuilderService service, AnimationPlayback playback, Configuration config, Action saveConfig, IPluginLog log,
        IFramework framework, Timeline.ShortcutKeys keys)
        : base("Physics###InstantEditPhysics")
    {
        this.service = service;
        this.playback = playback;
        this.config = config;
        this.saveConfig = saveConfig;
        this.log = log;
        this.framework = framework;
        this.keys = keys;
        overlayWindow = new PhysicsOverlay(this);
        Size = new Vector2(1020, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(760, 460), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    public void Open()
    {
        IsOpen = true;
        autoLoaded = false;
        tourSimple = null;
        UseLastMode(document);
        Find();
    }

    public void DrawFileDialog() => fileDialog.Draw();

    public override void OnClose()
    {
        ForgetOwnerEdit();
        moveWaiting = null;
        StopMoving();
        autoPreviewDue = 0;
        // The preview is a look at unsaved settings; closing the builder puts your saved physics back,
        // also after a preview that was still on its way (unless the builder is open again by then).
        if (!service.Preview.Active && working == null)
            return;
        var found = target;
        _ = ((Task?)working ?? Task.CompletedTask)
            .ContinueWith(_ => IsOpen ? Task.CompletedTask : service.StopPreviewAsync(found), TaskScheduler.Default).Unwrap()
            .ContinueWith(task => log.Warning(task.Exception!, "Could not stop the physics preview."), TaskContinuationOptions.OnlyOnFaulted);
    }

    public void Dispose()
    {
        moveWaiting = null;
        Unhook();
        life.Cancel();
        life.Dispose();
    }

    private bool Busy => finding != null || loading != null || importing != null || working != null || fitting != null ||
                         service.Preview.Busy;

    private void Find()
    {
        if (finding != null)
        {
            // The one running may have read before a preview or save landed: read again after it.
            findAgain = true;
            return;
        }
        findAgain = false;
        findProblem = null;
        var previous = target;
        finding = Task.Run(() => service.FindAsync(previous));
    }

    protected override void DrawContent()
    {
        Poll();
        TakeHover();
        DrawHeader();
        if (target is { } found)
            DrawFileStrip(found);
        ImGui.Separator();
        if (document is not { } current)
        {
            var failed = loading == null && finding == null
                ? messageSeverity == FeedbackSeverity.Error && message.Length > 0 ? message : findProblem
                : null;
            Lu.EmptyState(FontAwesomeIcon.Feather, failed ?? "Loading");
            DrawDiscardPopup();
            return;
        }
        if (current.Race != target?.Character.Race && target != null)
            Lu.Banner("##physics-race", LinkUi.Severity.Warning,
                $"This physics file is for c{current.Race:D4}, but your character is c{target.Character.Race:D4} now. Pick {PhysicsSlots.Label(current.Slot)} again to edit it for your race.");
        ShowSimple(current);
        DrawToolbar(current);
        ImGui.Separator();
        var bottom = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2;
        if (message.Length > 0)
        {
            var wrapW = Math.Max(Theme.Scaled(120), ImGui.GetContentRegionAvail().X - Theme.Scaled(24));
            bottom += Math.Max(ImGui.GetTextLineHeightWithSpacing(), ImGui.CalcTextSize(message, false, wrapW).Y + ImGui.GetStyle().ItemSpacing.Y);
            if (lastOwnerEdit != null)
                bottom += ImGui.GetFrameHeightWithSpacing();
        }
        var height = Math.Max(1, ImGui.GetContentRegionAvail().Y - bottom);
        DrawWorkspace(current, height);
        ImGui.Separator();
        DrawActions(current);
        DrawSavePopup(current);
        DrawDiscardPopup();
        DrawAddAreaPopup(current);
        DrawImportPopup(current);
        DrawNewShapePopup(current);
        DrawFitPopup(current);
        HandleShortcuts(current);
        PumpAutoPreview(current);
    }

    // ---- Unified selection ----

    /// <summary> Selects an area, chain, point or shape, syncing the outline expansion and overlay state. </summary>
    private void SetFocus(PhysicsFocus next, bool scrollOutline = false, bool scrollInspector = false, bool openLinksTab = false)
    {
        focus = next;
        SyncSelectionFromFocus();
        if (next.Area >= 0)
        {
            if (next.Kind is PhysicsFocusKind.Chain or PhysicsFocusKind.Point)
                expandedAreas.Add(next.Area);
            if (next.Kind == PhysicsFocusKind.Point && next.Chain >= 0)
                expandedChains.Add((next.Area, next.Chain));
        }
        if (openLinksTab && next.Kind == PhysicsFocusKind.Point)
            pointTab = PointTabLinks;
        if (scrollOutline)
            scrollOutlineToFocus = true;
        if (scrollInspector)
            scrollToSelection = true;
    }

    private void SyncSelectionFromFocus()
    {
        selected = focus.Kind switch
        {
            PhysicsFocusKind.Shape => ShapesView,
            PhysicsFocusKind.Area or PhysicsFocusKind.Chain or PhysicsFocusKind.Point => focus.Area,
            _ => -1,
        };
        selection = PhysicsNavigation.ToSelection(focus);
        selectionAreas = document?.File.Simulators.Count ?? 0;
    }

    // ---- Tasks ----

    private void Poll()
    {
        HandlePicked();
        PollFit();
        KeepMoving();
        if (finding is { IsCompleted: true } found)
        {
            finding = null;
            if (found.IsCompletedSuccessfully)
            {
                target = found.Result;
                // While the preview is on, the slot's row names the preview, not the mod.
                if (document != null && target.File(document.Slot) is { Preview: false, Problem: null } file &&
                    string.Equals(file.GamePath, document.GamePath, StringComparison.OrdinalIgnoreCase))
                    documentFile = file;
                // The window opens on the body's file, as it always started from the body.
                if (document == null && loading == null && !autoLoaded)
                {
                    autoLoaded = true;
                    Load(PhysicsSlot.Body);
                }
            }
            else
                findProblem = Unwrap(found.Exception);
            if (findAgain)
                Find();
        }
        if (loading is { IsCompleted: true } loaded)
        {
            loading = null;
            var stopped = loadStoppedPreview;
            loadStoppedPreview = false;
            if (loaded.IsCompletedSuccessfully)
            {
                document = loaded.Result.Document;
                target = loaded.Result.Fresh ?? target;
                // Undo belongs to the document it was saved from.
                lastOwnerEdit = null;
                beforeOwnerEdit = null;
                lastBuilderEdit = null;
                beforeBuilderEdit = null;
                // Read now: while the preview is on, the hair's row names the preview, not the mod.
                documentManagedHair = target?.File(document.Slot).ManagedHair == true;
                documentFile = target?.File(document.Slot);
                expandedAreas.Clear();
                expandedChains.Clear();
                areaTab = 0;
                chainTab = 0;
                pointTab = 0;
                SetFocus(PhysicsNavigation.Default(document.File));
                UseLastMode(document);
                Say(FeedbackSeverity.Info, $"Started from {document.Source.Label}.");
            }
            else
                Say(FeedbackSeverity.Error, Unwrap(loaded.Exception));
            // A failed load may mean the character changed; a stopped preview changed what its tab says.
            if (!loaded.IsCompletedSuccessfully || stopped)
                Find();
        }
        if (importing is { IsCompleted: true } imported)
        {
            importing = null;
            if (imported.IsCompletedSuccessfully)
            {
                importFile = imported.Result;
                ImGui.OpenPopup(ImportPopup);
            }
            else
                Say(FeedbackSeverity.Error, Unwrap(imported.Exception));
        }
        if (working is { IsCompleted: true } work)
        {
            working = null;
            var done = workDone;
            workDone = null;
            // Previews, saves and turning the mod off all redraw your character.
            motionCheckDue = Environment.TickCount64 + MotionCheckDelayMs;
            if (work.IsCompletedSuccessfully)
                Say(work.Result is null ? FeedbackSeverity.Success : FeedbackSeverity.Warning, done?.Invoke(work.Result) ?? work.Result ?? "Done.");
            else
                Say(FeedbackSeverity.Error, Unwrap(work.Exception));
            Find();
        }
        if (service.Preview.TakeNotice() is { } notice)
        {
            // The check after a preview's redraw added the preview again and redrew your character.
            motionCheckDue = Environment.TickCount64 + MotionCheckDelayMs;
            if (notice.Warning != null)
                Say(FeedbackSeverity.Warning, notice.Warning);
            Find();
        }
    }

    private void Run(Func<Task<string?>> action, Func<string?, string> done)
    {
        if (working != null)
            return;
        // A save, a stop or a preview of its own replaces a pending automatic preview, which would show the preview again after it.
        autoPreviewDue = 0;
        workDone = done;
        working = Task.Run(action);
    }

    private void Say(FeedbackSeverity severity, string text)
    {
        messageSeverity = severity;
        message = text;
    }

    private static string Unwrap(AggregateException? error)
    {
        var inner = error?.InnerExceptions.Count == 1 ? error.InnerExceptions[0] : error;
        return inner switch
        {
            OperationCanceledException => "Cancelled.",
            null => "Something went wrong.",
            _ => inner.Message,
        };
    }

    // ---- Header and toolbar ----

    private void DrawHeader()
    {
        if (target is { } found)
        {
            var character = found.Character;
            ImGui.AlignTextToFramePadding();
            Lu.Icon(FontAwesomeIcon.User, Theme.Accent);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Text, character.Name);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, $"{Services.GameFiles.GameRaces.Label(character.Race)} (c{character.Race:D4})");
            ImGui.SameLine(0, Theme.Gap * 2);
            ImGui.TextColored(Theme.Hint, $"{character.Skeleton.Family} · {character.Skeleton.Count} bones");
            Tip($"Skeleton from {found.Skeleton.Label}");
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            Lu.Icon(FontAwesomeIcon.User, Theme.Inactive);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Hint, finding != null ? "Looking for your character" : findProblem ?? "Couldn't find your character yet.");
        }
        var button = ImGui.GetFrameHeight();
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - button));
        if (Lu.IconButton("##physics-refresh", FontAwesomeIcon.Sync, "Read your character and its mods again", finding == null))
            Find();
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsRefresh);
    }

    private void DrawToolbar(PhysicsDocument current)
    {
        var history = ImGui.GetFrameHeight() * 2 + ImGui.GetStyle().ItemSpacing.X;
        var right = OverlayButtonWidth + Theme.Gap * 2 + MotionsWidth + Theme.Gap * 2 + history;
        DrawModeSwitch();
        ImGui.SameLine(0, Theme.Gap * 2);
        var source = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Source");
        ImGui.SameLine(0, Theme.Gap);
        // A long name is cut off where the buttons after it need the room.
        var room = ImGui.GetWindowContentRegionMax().X - ImGui.GetCursorPosX() - right - FitButtonWidth(current) - ImGui.CalcTextSize("Unsaved").X - Theme.Gap * 8;
        var cut = ImGui.CalcTextSize(current.Source.Label).X > room;
        if (!cut)
            ImGui.TextColored(Theme.Text, current.Source.Label);
        else
        {
            var at = ImGui.GetCursorScreenPos();
            var shown = new Vector2(Math.Max(Theme.Scaled(40), room), ImGui.GetFrameHeight());
            ImGui.Dummy(shown);
            var drawList = ImGui.GetWindowDrawList();
            drawList.PushClipRect(at, at + shown, true);
            drawList.AddText(at with { Y = at.Y + ImGui.GetStyle().FramePadding.Y }, ImGui.GetColorU32(Theme.Text), current.Source.Label);
            drawList.PopClipRect();
        }
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsSource, source);
        if (ImGui.IsItemHovered() && (cut || current.Source.Path.Length > 0))
            ImGui.SetTooltip(cut ? $"{current.Source.Label}\n{current.Source.Path}".TrimEnd() : current.Source.Path);
        if (current.Dirty)
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Badge("Unsaved", Theme.Warning);
        }
        ImGui.SameLine(0, Theme.Gap * 2);
        DrawFitButton(current);

        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - right));
        DrawOverlayToggle();
        ImGui.SameLine(0, Theme.Gap * 2);
        DrawMotions();
        ImGui.SameLine(0, Theme.Gap * 2);
        var undo = ImGui.GetCursorScreenPos();
        if (Lu.IconButton("##physics-undo", FontAwesomeIcon.Undo, null, current.CanUndo))
            Undo(current);
        HistoryTip(current, undo: true);
        ImGui.SameLine();
        if (Lu.IconButton("##physics-redo", FontAwesomeIcon.Redo, null, current.CanRedo))
            Redo(current);
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsHistory, undo);
        HistoryTip(current, undo: false);
    }

    /// <summary>
    /// Starts editing a slot's file. Stops the preview first, since that shows the file it leaves; for the
    /// open slot the character is read again, as its row names the preview.
    /// </summary>
    internal void Load(PhysicsSlot slot, PhysicsSourceKind kind = PhysicsSourceKind.Loaded)
    {
        if (target is not { } found || loading != null)
            return;
        var stop = service.Preview.Active && document != null;
        var again = stop && document!.Slot == slot;
        loadStoppedPreview = stop;
        autoPreviewDue = 0;
        // A save still running offers no Undo; the last one's stays until the load succeeds.
        ownerEditGeneration++;
        loading = Task.Run<(PhysicsTarget?, PhysicsDocument)>(async () =>
        {
            if (again)
                return await service.ReloadAsync(found, slot, kind, life.Token).ConfigureAwait(false);
            if (stop)
                await service.StopPreviewAsync(found).ConfigureAwait(false);
            return (null, await service.LoadAsync(found, slot, kind).ConfigureAwait(false));
        });
    }

    /// <summary> Drops the last into-mod save's Undo, and the last re-save the history may undo, also for a save still running. </summary>
    private void ForgetOwnerEdit()
    {
        lastOwnerEdit = null;
        beforeOwnerEdit = null;
        lastBuilderEdit = null;
        beforeBuilderEdit = null;
        ownerEditGeneration++;
    }

    private void OpenFileDialog()
    {
        var start = lastFolder.Length > 0 && Directory.Exists(lastFolder) ? lastFolder : null;
        // The dialog calls back while it draws, outside this window; the pick is handled in Poll.
        fileDialog.OpenFileDialog("Import an area from a physics file", "Physics files{.phyb}", (success, files) =>
        {
            if (success && files.Count > 0)
                picked = files[0];
        }, 1, start, false);
    }

    private string? picked;

    private void HandlePicked()
    {
        if (picked is not { } file)
            return;
        picked = null;
        lastFolder = Path.GetDirectoryName(file) ?? lastFolder;
        importName = Path.GetFileName(file);
        importing = Task.Run(() => PhysicsBuilderService.ReadFileAsync(file));
    }

    private void DrawDiscardPopup()
    {
        // Asked for from the file strip, opened here where the popup is drawn.
        if (openDiscard)
        {
            openDiscard = false;
            // A preview due now would land while the next file loads, showing the one left behind.
            autoPreviewDue = 0;
            ImGui.OpenPopup(DiscardPopup);
        }
        using var popup = ImRaii.Popup(DiscardPopup);
        if (!popup.Success)
            return;
        ImGui.TextColored(Theme.Text, "Discard your unsaved changes?");
        using (ImRaii.Disabled(Busy))
        {
            if (ImGui.Button("Discard##physics-discard-yes") && !Busy && pendingSlot is { } slot)
            {
                pendingSlot = null;
                Load(slot);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing##physics-discard-no"))
        {
            pendingSlot = null;
            ImGui.CloseCurrentPopup();
        }
    }

    // ---- Undo / Redo & Shortcuts ----

    private (PhysicsDocument? Document, int Revision, int History) historyShown;
    private string undoTip = string.Empty;
    private string redoTip = string.Empty;

    /// <summary> Undo's and redo's tooltip: what the step changes, in the controls' own words and values. </summary>
    private void HistoryTip(PhysicsDocument current, bool undo)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        if (!ReferenceEquals(historyShown.Document, current) || historyShown.Revision != current.Revision || historyShown.History != current.History)
        {
            historyShown = (current, current.Revision, current.History);
            undoTip = StepText("Undo (Ctrl+Z)", current, current.NextUndo());
            redoTip = StepText("Redo (Ctrl+Y)", current, current.NextRedo());
        }
        Tip(undo ? undoTip : redoTip);
    }

    private static string StepText(string action, PhysicsDocument current, PhysicsStep? step)
    {
        if (step is null)
            return action;
        var lines = new List<string> { action };
        if (step.Name is { } name)
            lines.Add(name);
        lines.AddRange(PhysicsChanges.Describe(current.File, step.File));
        return string.Join("\n", lines);
    }

    private void Undo(PhysicsDocument current)
    {
        if (current.Undo())
            Edited(current);
    }

    private void Redo(PhysicsDocument current)
    {
        if (current.Redo())
            Edited(current);
    }

    /// <summary> Ctrl+Z undoes, Ctrl+Y and Ctrl+Shift+Z redo, while the window has the focus and nothing is held or typed. </summary>
    private void HandleShortcuts(PhysicsDocument current)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (keys.UndoRedo() is not { } undo)
            return;
        if (undo)
            Undo(current);
        else
            Redo(current);
    }

    /// <summary> After a finished change: keep the selection valid and queue the automatic preview. </summary>
    private void Edited(PhysicsDocument current)
    {
        if (current.File.Simulators.Count != selectionAreas && focus.Kind is PhysicsFocusKind.Area or PhysicsFocusKind.Chain or PhysicsFocusKind.Point)
            focus = PhysicsNavigation.Validate(current.File, focus);
        else
            focus = PhysicsNavigation.Validate(current.File, focus);
        SyncSelectionFromFocus();
        if (config.PhysicsAutoPreview && target != null)
            autoPreviewDue = Environment.TickCount64 + AutoPreviewDelayMs;
    }

    private void PumpAutoPreview(PhysicsDocument current)
    {
        if (autoPreviewDue == 0 || Environment.TickCount64 < autoPreviewDue || working != null || loading != null || finding != null ||
            ImGui.IsAnyItemActive())
            return;
        autoPreviewDue = 0;
        if (Issues(current).Any(issue => issue.Level == PhysicsIssueLevel.Error))
        {
            Say(FeedbackSeverity.Warning, "Not previewed: fix the problems marked in red first.");
            return;
        }
        StartPreview(current);
    }

    /// <summary> The file to write, made here on the thread that edits the document; null after saying why it can't be. </summary>
    private byte[]? Prepare(PhysicsDocument current, PhysicsTarget found)
    {
        try
        {
            return PhysicsBuilderService.Prepare(current, found);
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
        {
            Say(FeedbackSeverity.Error, e.Message);
            return null;
        }
    }

    private void StartPreview(PhysicsDocument current)
    {
        if (target is not { } found || Prepare(current, found) is not { } bytes)
            return;
        Run(() => service.PreviewAsync(found, current.GamePath, bytes, life.Token),
            warning => warning ?? (service.Preview.Shared
                ? $"Previewing on your character. Others using {service.Preview.CollectionName} see it too."
                : "Previewing on your character. Your mods aren't changed until you save."));
    }

    private void DrawActions(PhysicsDocument current)
    {
        var errors = Issues(current).Count(issue => issue.Level == PhysicsIssueLevel.Error);
        if (Lu.IconTextButton(FontAwesomeIcon.Eye, "Preview", enabled: !(target == null || Busy || errors > 0)))
            StartPreview(current);
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsPreview);
        Tip(errors > 0 ? "Fix the problems marked in red first." : "Shows these settings on your character. Your mods aren't changed until you save.");
        ImGui.SameLine();
        var auto = config.PhysicsAutoPreview;
        if (Lu.Checkbox("Auto##physics-auto", ref auto))
        {
            config.PhysicsAutoPreview = auto;
            saveConfig();
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsAuto);
        Tip("Previews after every change once you release the control.");
        ImGui.SameLine();
        using (ImRaii.Disabled(!service.Preview.Active || Busy))
        {
            if (ImGui.Button("Stop preview"))
                Run(async () =>
                {
                    await service.StopPreviewAsync(target).ConfigureAwait(false);
                    return null;
                }, _ => "Preview off. Your character shows your saved physics again.");
        }
        ImGui.SameLine(0, Theme.Gap * 3);
        var canSave = !(target == null || Busy || errors > 0);
        // Filled while there are unsaved changes.
        var saveClicked = current.Dirty
            ? Lu.PrimaryButton("Save", FontAwesomeIcon.Save, enabled: canSave)
            : Lu.IconTextButton(FontAwesomeIcon.Save, "Save", enabled: canSave);
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsSave);
        if (saveClicked)
        {
            saveName = TourSaveName ?? SuggestedName(current);
            saveOthers = service.ModsMapping(current.GamePath);
            heldShown = default;
            // Saving into the mod writes a file other options share, so it's never the one picked.
            saveInto = false;
            // Only the file the document came from: another option or mod above it may load something else now.
            intoFile = documentFile is { } loaded && loaded.GamePath == current.GamePath && PhysicsSlots.IsDocumentSource(loaded, current.Source.Path) &&
                       service.OwnerMaps(loaded) ? loaded : null;
            if (current.Slot == PhysicsSlot.Hair)
            {
                // Into what loads now; with the preview on, the file as read before it.
                var hair = target?.File(PhysicsSlot.Hair) is { Preview: false } now ? now : documentFile;
                var maps = hair is not null && (PhysicsSlots.CanSaveIntoOwner(hair) ? service.OwnerMaps(hair) : service.HairModMaps(hair));
                hairSave = hair is null || hair.GamePath != current.GamePath ? HairSaveTarget.None : PhysicsSlots.HairSave(hair, maps, current.Source.Path);
                hairSaveProblem = hair is null || hair.GamePath != current.GamePath ? "Read your character again."
                    : PhysicsSlots.HairSaveProblem(hair, maps, current.Source.Path);
                intoFile = hairSave == HairSaveTarget.None ? null : hair;
                saveInto = true;
            }
            ImGui.OpenPopup(SavePopup);
        }
        Tip(current.Slot == PhysicsSlot.Hair ? "Saves into the mod your hair comes from."
            : "Saves as a mod above your other mods. Use a new name for each version you want to keep.");
        if (working != null || fitting != null || service.Preview.Busy)
        {
            ImGui.SameLine();
            Lu.Spinner();
        }

        if (message.Length > 0)
        {
            var (accent, _, icon) = Theme.Severity(messageSeverity);
            ImGui.TextColored(accent, icon);
            ImGui.SameLine(0, Theme.Gap);
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Text, message);
            // On its own line, under a message of any length.
            if (lastOwnerEdit != null)
            {
                using (ImRaii.Disabled(Busy))
                {
                    if (ImGui.SmallButton("Undo save##physics-owner-undo"))
                        UndoOwner();
                }
                Tip($"Restores {lastOwnerName}'s previous physics.");
            }
        }
    }

    private void DrawSavePopup(PhysicsDocument current)
    {
        using var popup = ImRaii.Popup(SavePopup);
        if (!popup.Success)
            return;
        saveShownFrame = ImGui.GetFrameCount();
        var slot = PhysicsSlots.Label(current.Slot).ToLowerInvariant();
        ImGui.TextColored(Theme.Text, $"Save {slot} physics");
        if (current.Slot == PhysicsSlot.Hair)
        {
            DrawHairSave(current);
            return;
        }
        var own = !saveInto || intoFile is null;
        if (ImGui.RadioButton("As its own mod##physics-save-own", own))
            saveInto = false;
        var enter = false;
        var name = string.Empty;
        var named = true;
        if (own)
        {
            using var indent = ImRaii.PushIndent();
            ImGui.TextColored(Theme.Label, "Mod name");
            ImGui.SetNextItemWidth(Theme.Scaled(320));
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            enter = ImGui.InputText("##physics-save-name", ref saveName, 100, ImGuiInputTextFlags.EnterReturnsTrue);
            Tours.TourTargets.MarkRect(Tours.TourTargetIds.PhysicsSaveName, ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
            saveName = Services.PathRules.PlainDashes(saveName);
            name = saveName.Trim();
            var valid = Services.PenumbraMods.ModPaths.IsSafeNewModName(name);
            var held = valid ? HeldSlot(name, current.GamePath) : null;
            ImGui.TextColored(valid && held is null ? Theme.Muted : Theme.Warning, name.Length == 0 ? "Type a name."
                : !valid ? "Use a name without \\ / : * ? \" < > |."
                : held is { } other ? $"{name} already holds your {PhysicsSlots.Label(other).ToLowerInvariant()} physics. Pick another name."
                : service.IsMine(name) ? $"Replaces what you saved in {name}."
                : "Creates a new mod.");
            if (saveOthers.Any(mod => !string.Equals(mod, name, StringComparison.OrdinalIgnoreCase)))
                ImGui.TextColored(Theme.Muted, $"Your other saved {slot} physics mods will be turned off.");
            if (current.Slot == PhysicsSlot.Hair && documentManagedHair)
                ImGui.TextColored(Theme.Muted, "Hair exports don't change the physics while this mod is on.");
            named = valid && held is null;
        }
        if (intoFile is { } owner)
        {
            if (ImGui.RadioButton($"Into {owner.Label}##physics-save-into", !own))
                saveInto = true;
            using var indent = ImRaii.PushIndent();
            ImGui.TextColored(Theme.Muted, "Every option using this file will change.");
            if (current.Slot == PhysicsSlot.Hair && documentManagedHair)
                ImGui.TextColored(Theme.Muted, "Exporting the hair again will reset springs and shapes.");
        }
        // A save waits for a running preview, which Run would otherwise drop it for.
        var waiting = working != null;
        if (waiting)
            ImGui.TextColored(Theme.Muted, "Waiting for the preview to finish.");
        var allowed = named && !waiting;
        using (ImRaii.Disabled(!allowed))
        {
            if ((ImGui.Button("Save##physics-save-yes") || enter) && allowed)
            {
                if (own)
                    Save(current, name);
                else if (intoFile is { } into)
                    SaveIntoOwner(current, into);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##physics-save-no"))
            ImGui.CloseCurrentPopup();
    }

    /// <summary> The hair's save popup: only into the hair's own mod, or why it can't be saved. </summary>
    private void DrawHairSave(PhysicsDocument current)
    {
        var into = intoFile;
        if (into is null)
            ImGui.TextColored(Theme.Warning, hairSaveProblem);
        else
        {
            var name = hairSave == HairSaveTarget.HairMod ? into.HairMod!.Name : into.Label;
            ImGui.TextColored(Theme.Muted, $"Saves into {name}.");
            ImGui.TextColored(Theme.Muted, hairSave == HairSaveTarget.HairMod ? "Every option with this hair will use it." : "Every option using this file will change.");
            if (hairSave == HairSaveTarget.HairMod && saveOthers.Count > 0)
                ImGui.TextColored(Theme.Muted, "Your saved hair physics mods will be turned off.");
            if (documentManagedHair)
                ImGui.TextColored(Theme.Muted, "Exporting the hair again will reset springs and shapes.");
        }
        var waiting = working != null;
        if (waiting)
            ImGui.TextColored(Theme.Muted, "Waiting for the preview to finish.");
        var allowed = into != null && !waiting;
        using (ImRaii.Disabled(!allowed))
        {
            if (ImGui.Button("Save##physics-save-yes") && allowed)
            {
                SaveIntoOwner(current, into!, hairSave == HairSaveTarget.HairMod);
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##physics-save-no"))
            ImGui.CloseCurrentPopup();
    }

    /// <summary>
    /// The name the save offers: the builder mod the file came from, followed to its new folder when it
    /// was renamed in Penumbra (what loads now, if that is one of yours), else a free name.
    /// </summary>
    private string SuggestedName(PhysicsDocument current)
    {
        if (current.Source is not { Kind: PhysicsSourceKind.Mine, Mod.Length: > 0 } source)
            return service.FreeModName(current.Slot);
        if (service.IsMine(source.Mod))
            return source.Mod;
        return target?.File(current.Slot) is { Mine: true, Mod.Length: > 0 } loaded && service.IsMine(loaded.Mod)
            ? loaded.Mod
            : service.FreeModName(current.Slot);
    }

    // Your mods that map the edited file's game path, read when the save popup opens.
    private IReadOnlyList<string> saveOthers = [];
    private (string? Name, string? GamePath, PhysicsSlot? Held) heldShown;

    /// <summary> The other slot your mod <paramref name="name"/> holds physics for, read once per name typed. </summary>
    private PhysicsSlot? HeldSlot(string name, string gamePath)
    {
        if (heldShown.Name != name || heldShown.GamePath != gamePath)
            heldShown = (name, gamePath, service.HeldSlot(name, gamePath));
        return heldShown.Held;
    }

    private void Save(PhysicsDocument current, string name)
    {
        if (target is not { } found || Prepare(current, found) is not { } bytes || working != null)
            return;
        // The last into-mod save's Undo stays should this save be refused.
        var generation = ++ownerEditGeneration;
        PhysicsSaveResult? result = null;
        Run(async () =>
        {
            result = await service.SaveAsync(found, current, bytes, name, life.Token).ConfigureAwait(false);
            return result.Warnings.Count == 0 ? null : string.Join(" ", result.Warnings);
        }, warning =>
        {
            lastOwnerEdit = null;
            beforeOwnerEdit = null;
            lastBuilderEdit = null;
            beforeBuilderEdit = null;
            // The character as the save read it; the read after the save's redraw follows.
            if (result?.Target is { } fresh)
                target = fresh;
            var into = result?.Directory ?? name;
            // A re-save the save history can undo: the document goes back to how it was then. Not when closed or another document loaded meanwhile.
            if (result?.Edit is { } edit && generation == ownerEditGeneration)
            {
                lastBuilderEdit = edit;
                lastBuilderName = into;
                beforeBuilderEdit = (current, current.Source, current.SavedBytes);
            }
            current.MarkSaved(new PhysicsSource(PhysicsSourceKind.Mine, into, into, into), bytes);
            ownSaves++;
            var off = result is { TurnedOff.Count: > 0 } ? $" {string.Join(", ", result.TurnedOff)} {(result.TurnedOff.Count == 1 ? "is" : "are")} off." : "";
            return (warning ?? $"Saved into {into}. Your character uses it now.") + off;
        });
    }

    /// <summary>
    /// Saves into the mod <paramref name="owner"/> comes from, in place of that file, or with <paramref name="hairMod"/> into the mod its
    /// hair model comes from; Undo puts it back until the next save.
    /// </summary>
    private void SaveIntoOwner(PhysicsDocument current, PhysicsLoadedFile owner, bool hairMod = false)
    {
        if (target is not { } found || Prepare(current, found) is not { } bytes || working != null)
            return;
        // The last into-mod save's Undo stays should this save be refused.
        var generation = ++ownerEditGeneration;
        var name = hairMod ? owner.HairMod!.Name : owner.Label;
        (PhysicsSaveResult Result, Services.PenumbraMods.PhysicsOwnerEdit Edit)? saved = null;
        Run(async () =>
        {
            saved = hairMod
                ? await service.SaveIntoHairModAsync(found, current, bytes, owner, life.Token).ConfigureAwait(false)
                : await service.SaveIntoOwnerAsync(found, current, bytes, owner, life.Token).ConfigureAwait(false);
            return saved.Value.Result.Warnings.Count == 0 ? null : string.Join(" ", saved.Value.Result.Warnings);
        }, warning =>
        {
            if (saved is not { } done)
                return warning ?? "Done.";
            if (done.Result.Target is { } fresh)
                target = fresh;
            lastOwnerEdit = null;
            beforeOwnerEdit = null;
            lastBuilderEdit = null;
            beforeBuilderEdit = null;
            // Closed or another document loaded meanwhile: Undo belongs to that window and document, so it isn't offered.
            if (generation == ownerEditGeneration)
            {
                lastOwnerEdit = done.Edit;
                lastOwnerName = name;
                lastOwnerTurnedOff = done.Result.TurnedOff.Count > 0;
                beforeOwnerEdit = (current, current.Source, current.SavedBytes);
            }
            current.MarkSaved(new PhysicsSource(PhysicsSourceKind.Loaded, name, service.OwnerFile(done.Edit), ""), bytes);
            // The Undo after the line needs to say what it undoes, also beside a warning.
            var off = done.Result.TurnedOff.Count > 0
                ? $" {string.Join(", ", done.Result.TurnedOff)} {(done.Result.TurnedOff.Count == 1 ? "is" : "are")} off."
                : "";
            return (warning is null ? $"Saved into {name}." : $"Saved into {name}. {warning}") + off;
        });
    }

    /// <summary> Points the mod of the last into-mod save back at the file it used before. </summary>
    private void UndoOwner()
    {
        if (lastOwnerEdit is not { } edit || target is not { } found || working != null)
            return;
        lastOwnerEdit = null;
        var name = lastOwnerName;
        var off = lastOwnerTurnedOff ? " Mods it turned off stay off." : "";
        var before = beforeOwnerEdit;
        beforeOwnerEdit = null;
        lastBuilderEdit = null;
        beforeBuilderEdit = null;
        Run(() => service.UndoOwnerAsync(found, edit), warning =>
        {
            // The mod has the old file again, so the document's edits are unsaved again.
            if (before is { } state)
                state.Document.MarkSaved(state.Source, state.Saved);
            return (warning ?? $"Restored {name}'s previous physics.") + off;
        });
    }

    /// <summary> Why the save history can't undo a physics save now: the window is saving, previewing or undoing. Null when it can. Framework thread. </summary>
    // A closed window keeps its last task until it draws again: only one still running counts.
    internal string? HistoryUndoBlock => working is { IsCompleted: false } ? "Wait for the Physics window to finish." : null;

    /// <summary>
    /// The save history undid an into-mod save, or a re-save into your own mod. When it is this window's last one, its Undo goes and the
    /// document's edits are unsaved again, as after the window's own Undo. Framework thread.
    /// </summary>
    internal void HistoryUndone(Services.PenumbraMods.PhysicsOwnerEdit edit)
    {
        bool Same(Services.PenumbraMods.PhysicsOwnerEdit? last)
            => last is not null && string.Equals(last.ModDirectory, edit.ModDirectory, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(last.GamePath, edit.GamePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(last.NewRelative, edit.NewRelative, StringComparison.OrdinalIgnoreCase);
        (PhysicsDocument Document, PhysicsSource Source, byte[] Saved)? before;
        string name;
        if (Same(lastOwnerEdit))
            (before, name) = (beforeOwnerEdit, lastOwnerName);
        else if (Same(lastBuilderEdit))
            (before, name) = (beforeBuilderEdit, lastBuilderName);
        else
            return;
        if (before is { } state)
            state.Document.MarkSaved(state.Source, state.Saved);
        lastOwnerEdit = null;
        beforeOwnerEdit = null;
        lastBuilderEdit = null;
        beforeBuilderEdit = null;
        Say(FeedbackSeverity.Success, $"Restored {name}'s previous physics.");
        // The undo redrew your character, as the window's own does.
        motionCheckDue = Environment.TickCount64 + MotionCheckDelayMs;
        if (IsOpen)
            Find();
    }

    // ---- Shared helpers ----

    private IReadOnlyList<PhysicsIssue> Issues(PhysicsDocument current)
    {
        // Reading the character again may bring another skeleton.
        var skeleton = target?.Character.Skeleton;
        if (!ReferenceEquals(issuesDocument, current) || issuesRevision != current.Revision || !ReferenceEquals(issuesSkeleton, skeleton))
        {
            issues = PhysicsValidation.Check(current.File, skeleton, GameBody(current));
            issuesDocument = current;
            issuesSkeleton = skeleton;
            issuesRevision = current.Revision;
        }
        return issues;
    }

    /// <summary> The game's own body physics for the document's race, which a body file's tail is checked against; null for other slots. </summary>
    private PhybFile? GameBody(PhysicsDocument current) => current.Slot == PhysicsSlot.Body ? service.GameFile(current.Race) : null;

    private static void Tip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        using var tooltip = ImRaii.Tooltip();
        using var wrap = ImRaii.TextWrapPos(Theme.Scaled(480));
        ImGui.TextUnformatted(text);
    }
}
