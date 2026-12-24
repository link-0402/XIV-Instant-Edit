using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Previews;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Studio;
using InstantEdit.Studio.Services;

namespace InstantEdit.Ui.Material;

/// <summary>
/// A Material window: one material at a time, opened from a row's menu in On Screen, Game Files
/// or a mod window; <see cref="MaterialWindows"/> opens more of them for more materials. Every setting
/// is named; edits show on the character (through the window's own temporary mod and a redraw) and
/// Save writes the mod's file with a backup, or a new mod for a game file.
/// </summary>
internal sealed partial class MaterialWindow : LinkUi.ToolWindow, IDisposable
{
    private const string SwitchPopup = "##material-switch";
    private const string NewModPopup = "New material mod##material-new-mod";
    private const string MenuPopup = "##material-menu";
    private const int PreviewDelayMs = 300;
    private const string Recheck = "Open the material again";

    // Windows save into the same mods (one may be the other's), so saves and restores take turns.
    private static readonly SemaphoreSlim ModWrites = new(1, 1);
    // 1 while an undo through the save history holds ModWrites for its run (taken in its beforeRun, given back as it ends).
    private int historyHoldsWrites;

    private readonly string windowId;
    private readonly PreviewModService previewMods;
    private readonly MaterialPreviewService preview;
    private readonly PenumbraIpc penumbra;
    private readonly PreviewService previews;
    private readonly IDataManager data;
    private readonly ITextureProvider textures;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private readonly LiveMaterial live;
    private readonly LiveColorTable liveTable;
    private readonly TextureArraySlices slices;
    private readonly CancellationTokenSource life = new();
    // Undo last save through the save history, its questions drawn by this window.
    private readonly HistoryButton historyUndo;

    private MaterialSession? session;
    private Task<Opened>? opening;
    private string? openingPath, openingFile;
    private (ResourceView Row, ActorView Actor, IModFileCopies? Copies)? pendingOpen;
    private bool openSwitchPopup;
    // The switch question is asked over a file written since it was read: Save first replaces that newer file.
    private bool switchFileChanged;
    private bool openNewModPopup;
    private bool openAfterSave;
    private string newModName = string.Empty;
    private Task<string?>? working;
    private Func<string?, string>? workDone;
    // Set by a job's completion that refused its change, so its text shows as a warning.
    private bool workWarned;
    // Set by a save that fails after taking the preview down, so the preview comes back.
    private volatile bool previewAfterFailure;
    private string message = string.Empty;
    private FeedbackSeverity messageSeverity = FeedbackSeverity.Info;
    private long previewDue;
    private Guid? collection;
    private bool customShader;

    private sealed record Opened(MaterialSource Source, MaterialDocument Document, Guid? Collection, bool CustomShader, IModFileCopies? Copies,
        IReadOnlyList<PreviewSource> Models, bool Restored = false);

    /// <param name="slot">The window's number; window 0 keeps the first window's id (and its saved place).</param>
    /// <param name="picker">The Material windows' picker, for picking a row from the character.</param>
    /// <param name="keys">The Material windows' shared keys, which take the pick's Escape from the game.</param>
    /// <param name="history">The save history Undo last save finds the save in; <paramref name="historyFlow"/> undoes it, null until the plugin made it.</param>
    internal MaterialWindow(int slot, PreviewModService previewMods, MaterialPreviewService preview, PenumbraIpc penumbra, PreviewService previews,
        IDataManager data, ITextureProvider textures, IFramework framework, IObjectTable objects, IPluginLog log, LookPicker picker,
        Main.UiNotifications notifications, Configuration config, Timeline.ShortcutKeys keys, Services.History.HistoryLog history,
        Func<Services.History.HistoryUndoFlow?> historyFlow)
        : base("Material" + IdFor(slot))
    {
        historyUndo = new HistoryButton(history, historyFlow, $"material-undo-{slot}", HistoryUndoEnded);
        Slot = slot;
        windowId = IdFor(slot);
        this.previewMods = previewMods;
        this.preview = preview;
        this.penumbra = penumbra;
        this.previews = previews;
        this.data = data;
        this.textures = textures;
        this.framework = framework;
        this.objects = objects;
        this.log = log;
        this.picker = picker;
        this.notifications = notifications;
        this.config = config;
        this.keys = keys;
        live = new LiveMaterial(objects, log);
        liveTable = new LiveColorTable(objects, log);
        slices = new TextureArraySlices(framework, log);
        Size = new Vector2(1020, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(760, 420), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    /// <summary>Why the row's material can't be opened here, or null when it can.</summary>
    public static string? EditBlock(ResourceView row)
    {
        if ((row.Kinds & ResourceKinds.Material) == 0 || !row.GamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            return "Not a material.";
        return row.SourceState switch
        {
            ResourceSourceState.GameData => null,
            ResourceSourceState.LoadedMod when Path.IsPathRooted(row.ActualPath) && row.SourceModDirectory.Length > 0 => null,
            _ => "This material file can't be found in a mod.",
        };
    }

    private static string IdFor(int slot) => slot == 0 ? "###InstantEditMaterial" : $"###InstantEditMaterial{slot + 1}";

    public int Slot { get; }

    /// <summary>Where the window was last drawn, for placing the next one beside it.</summary>
    public Vector2? LastPosition { get; private set; }

    /// <summary>
    /// The row's material is open here (closed windows keep theirs) or on its way: its game path, or the
    /// same mod file at another game path, which loads as the same material. Two windows on it would
    /// write into the same loaded material.
    /// </summary>
    public bool Holds(ResourceView row)
    {
        var normalized = PathRules.NormalizeGamePath(row.GamePath);
        if (string.Equals(session?.Source.GamePath, normalized, StringComparison.OrdinalIgnoreCase)
            || (opening != null && string.Equals(openingPath, normalized, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (row.SourceState == ResourceSourceState.GameData || !Path.IsPathRooted(row.ActualPath))
            return false;
        return string.Equals(session?.Source.ActualPath, row.ActualPath, StringComparison.OrdinalIgnoreCase)
               || (opening != null && string.Equals(openingFile, row.ActualPath, StringComparison.OrdinalIgnoreCase));
    }

    // ---- What the tours read ----

    /// <summary>The last material opened here: the tours mark this window's controls only.</summary>
    internal bool TourFocus { get; set; }

    /// <summary>Edits, undos and redos so far.</summary>
    internal int Edits { get; private set; }

    /// <summary>The window shows its material, read.</summary>
    internal bool Loaded => IsOpen && session != null && opening == null;

    internal bool Dirty => session?.History.Dirty == true;

    /// <summary>The material comes from the game's files: Save writes a new mod.</summary>
    internal bool SourceIsGame => session?.Source.IsGameData == true;

    /// <summary>The Presets button can open: the material has a character shader.</summary>
    internal bool PresetsAvailable => session?.Current is { Editable: true } doc && ShaderPackages.Get(doc.ShaderPackage) != null;

    internal bool Saving => working != null;

    /// <summary>What the tour's edit step points at: a colour row's Base colour, else the first value; null when there is neither.</summary>
    internal string? TourEditTarget => session?.Current is not { Editable: true } doc ? null
        : RowsShowEdits(doc) ? Tours.TourTargetIds.MatRowBaseColour
        : TourValue(ValueRows(doc, ShaderPackages.Get(doc.ShaderPackage))) != null ? Tours.TourTargetIds.MatFirstValue
        : null;

    // The tab a tour step last opened, so it opens it once as the step starts.
    private string? tourTab;

    // The frame the new mod's name popup last drew.
    private int newModPopupFrame = int.MinValue / 2;

    /// <summary>Save waits for the new mod's name.</summary>
    internal bool NamingMod => openNewModPopup || ImGui.GetFrameCount() - newModPopupFrame <= 1;

    // The name Save offered for a game material's new mod, which a tour may replace with its own.
    private string newModOffered = string.Empty;

    /// <summary>A tour's name for that new mod, put in while the field is empty or still holds the name offered.</summary>
    internal void PrefillModName(string name)
    {
        if (NamingMod)
            newModName = Tours.TourCatalog.Prefill(newModName, newModOffered, name);
    }

    /// <summary>Opens the window again when it was closed; it still holds its material.</summary>
    internal void Reopen()
    {
        if (IsOpen)
            return;
        IsOpen = true;
        BringToFront();
    }

    private void TourMark(string id)
    {
        if (TourFocus)
            Tours.TourTargets.Mark(id);
    }

    /// <summary>Another material can open here without losing anything: no job running, and empty or closed with nothing unsaved.</summary>
    public bool Free => opening == null && working == null && pendingOpen == null && !historyUndo.Pending && (session == null || (!IsOpen && !session.History.Dirty));

    /// <summary>Opens a row's material; <paramref name="copies"/> is the mod window it came from, which a copy can be saved into.</summary>
    public void Open(ResourceView row, ActorView actor, IModFileCopies? copies)
    {
        IsOpen = true;
        if (EditBlock(row) is { } blocked)
        {
            Say(FeedbackSeverity.Warning, blocked);
            return;
        }
        // Unsaved edits stay; a clean session reads its file again, which another tool or a save elsewhere may have changed.
        // A job in flight may be writing that file (a restore reads it again itself).
        if (session != null && (session.History.Dirty || working != null) && SameFile(session.Source, row) && opening == null)
        {
            this.copies = copies ?? this.copies;
            // Written since by an undo or another tool, the file refuses a save of these edits: ask which one stays.
            if (working != null || !session.FileChanged())
                return;
            copies = this.copies;
        }
        if (session is { History.Dirty: true })
        {
            pendingOpen = (row, actor, copies);
            switchFileChanged = session.FileChanged();
            openSwitchPopup = true;
            return;
        }
        if (session != null && SameFile(session.Source, row))
            copies ??= this.copies;
        Load(row, actor, copies);
    }

    private static bool SameFile(MaterialSource source, ResourceView row)
        => string.Equals(source.GamePath, PathRules.NormalizeGamePath(row.GamePath), StringComparison.OrdinalIgnoreCase)
           && string.Equals(source.ActualPath, row.ActualPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads a row's material and shows it; <paramref name="discard"/> puts it over the open one's unsaved edits, once it is read.</summary>
    private void Load(ResourceView row, ActorView actor, IModFileCopies? copies, bool discard = false)
    {
        if (opening != null)
            return;
        previewDue = 0;
        openingPath = PathRules.NormalizeGamePath(row.GamePath);
        openingFile = row.ActualPath;
        opening = Task.Run(async () =>
        {
            var bytes = row.SourceState == ResourceSourceState.GameData
                ? (await data.GetFileAsync<Lumina.Data.FileResource>(row.GamePath, life.Token).ConfigureAwait(false))?.Data
                  ?? throw new IOException("Could not read the game file.")
                : await File.ReadAllBytesAsync(row.ActualPath, life.Token).ConfigureAwait(false);
            return (await ReadAsync(MaterialSource.FromRow(row, actor, bytes), bytes, copies, ModelsFor(row, actor)).ConfigureAwait(false)) with { Restored = discard };
        });
    }

    /// <summary>
    /// An undo this window didn't start (the History tab's, another window's) put files back: without unsaved edits the window reads its
    /// file again when it was among them. With edits they stay, and opening the material again asks (<see cref="Open"/>).
    /// </summary>
    internal void FilesRestored()
    {
        if (!IsOpen || Busy || session is not { History.Dirty: false } current || !current.FileChanged())
            return;
        Reload(current.Source, restored: false);
        Say(FeedbackSeverity.Info, "Loaded the file the undo restored.");
    }

    /// <summary>Reads the session's own file again, after a restore put an older one back; <paramref name="restored"/> puts it over edits made meanwhile.</summary>
    private void Reload(MaterialSource source, bool restored = true)
    {
        if (opening != null)
            return;
        var from = copies;
        opening = Task.Run(async () =>
        {
            var bytes = await File.ReadAllBytesAsync(source.ActualPath, life.Token).ConfigureAwait(false);
            return (await ReadAsync(source with { Sha256 = PreviewSource.Hash(bytes) }, bytes, from, models).ConfigureAwait(false)) with { Restored = restored };
        });
    }

    private async Task<Opened> ReadAsync(MaterialSource source, byte[] bytes, IModFileCopies? copies, IReadOnlyList<PreviewSource> drawnWith)
    {
        if (!MtrlReader.LooksLikeMtrl(bytes))
            throw new InvalidDataException("This file is not a material.");
        var info = MtrlReader.Read(bytes);
        var target = await penumbra.GetCollectionTargetAsync(source.ObjectIndex).ConfigureAwait(false);
        var custom = false;
        if (target != null && info.ShaderPackageName.Length > 0)
        {
            var shader = (await penumbra.ResolveCollectionPathsAsync(target.Id, ["shader/sm5/shpk/" + info.ShaderPackageName]).ConfigureAwait(false))[0];
            custom = shader != null && Path.IsPathRooted(shader);
        }
        return new Opened(source, MaterialDocument.From(info), target?.Id, custom, copies, drawnWith);
    }

    public override void OnClose()
    {
        // A pick already clicked still lands in the clipboard (see PollClosed).
        pick.Cancel();
        previewDue = 0;
        // A material waiting for the question or for a save doesn't open in a closed window.
        openSwitchPopup = openAfterSave = false;
        pendingOpen = null;
        ReleaseDyeable();
        // The previews show unsaved edits; closing puts the character's own look back. The edits stay until another material opens.
        RestoreLive();
        // A preview still on its way (working) is shown only once it lands, so its discard waits for it.
        if (session is not { } current || (!current.PreviewShown && working == null))
            return;
        loadedDoc = current.History.Saved;
        if (working is not { } previous)
        {
            _ = current.DiscardAsync(preview)
                .ContinueWith(task => log.Warning(task.Exception!, "Could not stop the material preview."), TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        // The discard joins the job in flight, so that job's completion runs once the preview is down
        // (a preview's own then sees it gone), and the window isn't free for another material before.
        working = Task.Run(async () =>
        {
            try { return await previous.ConfigureAwait(false); }
            finally
            {
                try
                {
                    if (!IsOpen)
                        await current.DiscardAsync(preview).ConfigureAwait(false);
                }
                catch (Exception e) { log.Warning(e, "Could not stop the material preview."); }
            }
        });
    }

    /// <summary>Ends a closed window's job (see <see cref="OnClose"/>), which <see cref="DrawContent"/> no longer polls; call every frame.</summary>
    public void PollClosed()
    {
        if (IsOpen)
            return;
        historyUndo.Poll();
        PollWork();
        PollPick();
    }

    /// <summary>Puts the loaded material's own values back (on the framework thread, waiting briefly when called elsewhere).</summary>
    public void Dispose()
    {
        life.Cancel();
        try
        {
            if (framework.IsInFrameworkUpdateThread)
                RestoreLive();
            else
                framework.RunOnFrameworkThread(RestoreLive).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not put the material's own values back while unloading.");
        }
        ReleaseUsage();
        ReleaseDyeable();
        slices.Dispose();
        life.Dispose();
    }

    // An undo through the save history writes the file too: nothing else starts until it ends.
    private bool Busy => opening != null || working != null || preview.Busy || historyUndo.Pending;

    protected override void DrawContent()
    {
        // The whole window's place, not the content's below the header.
        LastPosition = ImGuiP.GetCurrentWindow().RootWindow.Pos;
        // Undo last save's questions, at the window's own level and before anything reads the undo's busy state.
        if (historyUndo.Flow is { } flow)
            HistoryPrompt.Draw(flow, historyUndo.Owner);
        previews.Pump();
        Poll();
        InstantEdit.Studio.Windows.UI.FileDrop.BeginExternalSource();
        if (openSwitchPopup)
        {
            openSwitchPopup = false;
            ImGui.OpenPopup(SwitchPopup);
        }
        if (openNewModPopup)
        {
            openNewModPopup = false;
            ImGui.OpenPopup(NewModPopup);
        }
        if (session is not { } current)
        {
            Lu.EmptyState(FontAwesomeIcon.Palette, opening != null ? "Opening" : "No material open",
                "Open a material from its menu in On Screen, Game Files or a mod window.");
            DrawMessage();
            DrawSwitchPopup();
            return;
        }
        WindowName = $"Material: {current.Source.FileName}{windowId}";
        var doc = current.Current;
        DrawToolbar(current, doc);
        DrawPick(current);
        DrawMessage();
        DrawBanners(doc);
        var height = Math.Max(1, ImGui.GetContentRegionAvail().Y);
        var left = Math.Min(Theme.Scaled(400), ImGui.GetContentRegionAvail().X * .45f);
        using (var child = ImRaii.Child("##material-left", new Vector2(left, height), true))
        {
            if (child.Success)
            {
                DrawShader(current, doc);
                ImGui.Spacing();
                DrawTextures(current, doc);
            }
        }
        ImGui.SameLine();
        using (var child = ImRaii.Child("##material-main", new Vector2(-1, height), true))
        {
            if (child.Success)
                DrawMain(current, doc);
        }
        DrawSwitchPopup();
        DrawNewModPopup(current);
        DrawCleanUpPopup(current);
        DrawDyeablePopup(current);
        DrawCopyPopup(current);
        DrawVariantPopup(current);
        HandleShortcuts(current);
        // A control that went away while held never reports letting go.
        if (current.History.InGesture && !ImGui.IsAnyItemActive())
            current.History.EndGesture();
        PumpLive(current);
        PumpPreview(current);
        liveTable.Update((float)ImGui.GetTime());
    }

    /// <summary>The main column: the values, and the colour rows when the shader reads them.</summary>
    private void DrawMain(MaterialSession current, MaterialDocument doc)
    {
        if (!doc.Editable)
        {
            Lu.EmptyState(FontAwesomeIcon.Lock, "Read only", "This material's shader data can't be read. Only its texture paths can be edited.");
            return;
        }
        if (!ShowsRows(doc))
        {
            DrawValues(current, doc);
            return;
        }
        using var tabs = ImRaii.TabBar("##material-tabs");
        if (!tabs.Success)
            return;
        var wanted = !TourFocus ? null
            : Tours.TourTargets.Store.Wants(Tours.TourTargetIds.MatRowBaseColour) ? Tours.TourTargetIds.MatRowsTab
            : Tours.TourTargets.Store.Wants(Tours.TourTargetIds.MatFirstValue) ? Tours.TourTargetIds.MatValuesTab : null;
        var select = wanted != tourTab ? wanted : null;
        tourTab = wanted;
        // The tour's colour row is one the index texture uses, so the edit shows on the character.
        if (select == Tours.TourTargetIds.MatRowsTab && usage is { RowUsed.Length: ColorTable.DtRowCount } read && !read.PairUsed(selectedPair))
            selectedPair = Enumerable.Range(0, PairCount).MaxBy(read.PairShare);
        var rows = ImGui.BeginTabItem("Colour rows###material-rows", select == Tours.TourTargetIds.MatRowsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
        TourMark(Tours.TourTargetIds.MatRowsTab);
        if (rows)
        {
            DrawRows(current, doc);
            ImGui.EndTabItem();
        }
        var values = ImGui.BeginTabItem("Values###material-values", select == Tours.TourTargetIds.MatValuesTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
        TourMark(Tours.TourTargetIds.MatValuesTab);
        if (values)
        {
            DrawValues(current, doc);
            ImGui.EndTabItem();
        }
    }

    // ---- Tasks ----

    private void Poll()
    {
        if (opening is { IsCompleted: true } opened)
        {
            opening = null;
            if (opened.IsCompletedSuccessfully)
                Show(opened.Result);
            else
                Say(FeedbackSeverity.Error, Unwrap(opened.Exception));
        }
        historyUndo.Poll();
        PollWork();
        PollTextures();
        PollModels();
        PollUsage();
        PollDye();
        PollPick();
    }

    private void PollWork()
    {
        if (working is { IsCompleted: true } work)
        {
            working = null;
            var done = workDone;
            workDone = null;
            if (work.IsCompletedSuccessfully)
            {
                var text = done?.Invoke(work.Result) ?? work.Result ?? "Done.";
                Say(work.Result is null && !workWarned ? FeedbackSeverity.Success : FeedbackSeverity.Warning, text);
            }
            else
            {
                Say(FeedbackSeverity.Error, Unwrap(work.Exception));
                // A save that failed took the preview down first: show the unsaved edits again.
                if (previewAfterFailure)
                    previewDue = Environment.TickCount64;
            }
            previewAfterFailure = false;
            workWarned = false;
            if (openAfterSave)
            {
                openAfterSave = false;
                var waiting = pendingOpen;
                pendingOpen = null;
                if (work.IsCompletedSuccessfully && session is { History.Dirty: false } && waiting is { } next)
                    Load(next.Row, next.Actor, next.Copies);
            }
        }
    }

    /// <summary>Makes a freshly read material the open one; the last one's preview comes down first.</summary>
    private void Show(Opened opened)
    {
        var old = session;
        var reload = old != null && string.Equals(old.Source.ActualPath, opened.Source.ActualPath, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(old.Source.GamePath, opened.Source.GamePath, StringComparison.OrdinalIgnoreCase);
        // Edits made while the file was read again stay; only a restore puts the file over them.
        if (reload && old!.History.Dirty && !opened.Restored)
        {
            copies = opened.Copies;
            Say(FeedbackSeverity.Info, "Kept your edits; the file was not reloaded.");
            return;
        }
        // A re-read file replaces what a preview still shows (or a job in flight is about to show) of the old one.
        if (old != null && (!reload || old.PreviewShown || working != null))
            DiscardAfterWork(old, opened.Source.FileName);
        if (!reload)
            RestoreLive();
        ReleaseDyeable();
        if (reload && old != null)
            old.Reload(opened.Source, opened.Document);
        else
        {
            session = new MaterialSession(opened.Source, opened.Document, OnEdit);
            selectedPair = 0;
            pathEdits.Clear();
            ReleaseUsage();
        }
        collection = opened.Collection;
        models = opened.Models;
        ForgetModels();
        customShader = opened.CustomShader;
        copies = opened.Copies;
        loadedDoc = opened.Document;
        shownDoc = null;
        everBound = false;
        RestoreLive();
        BindLive(session!);
        ResolveTextures(session!.Current);
        if (!reload)
            Say(FeedbackSeverity.Info, $"Opened {opened.Source.FileName} from {(opened.Source.IsGameData ? "the game's files" : opened.Source.ModName)}.");
    }

    /// <summary>
    /// Every edit, undo and redo lands here. Value edits are written into the loaded material at
    /// once; edits that change what the game loads (or values it can't take live) redraw through a
    /// temporary mod once the controls let go.
    /// </summary>
    private Task OnEdit(MaterialDocument doc, EditClass kind)
    {
        Edits++;
        if (kind == EditClass.Structural)
            ResolveTextures(doc);
        else if (WriteLive(doc))
            return Task.CompletedTask;
        if (kind == EditClass.Structural || everBound)
            previewDue = Environment.TickCount64 + PreviewDelayMs;
        return Task.CompletedTask;
    }

    private void PumpPreview(MaterialSession current)
    {
        if (previewDue == 0 || Environment.TickCount64 < previewDue || working != null || historyUndo.Pending || ImGui.IsAnyItemActive() ||
            current.History.InGesture)
            return;
        previewDue = 0;
        if (!current.Current.Editable && current.Current.Slots.Count == 0)
            return;
        var shown = current.Current;
        Run(() => current.PreviewStructuralAsync(preview, life.Token),
            warning =>
            {
                // Closed while it was on its way: the preview was taken down again (see OnClose).
                if (!current.PreviewShown)
                    return "The preview was cleared when the window closed.";
                // The redraw loads the preview's file; the live binding finds it again and adds what changed since.
                loadedDoc = shown;
                shownDoc = null;
                nextLiveCheck = Environment.TickCount64 + LiveCheckMs;
                ShowNewFiles();
                return warning ?? (preview.Shared
                    ? $"Previewing on the character. Others using {preview.CollectionName} see it too. Not saved yet."
                    : "Previewing on the character. Not saved yet.");
            });
    }

    /// <summary>
    /// Takes the last material's preview down once the job in flight is done (a preview still on its
    /// way lands first). The job's own completion is for the last material, so it is dropped.
    /// </summary>
    private void DiscardAfterWork(MaterialSession old, string opened)
    {
        var previous = working;
        workDone = _ => $"Opened {opened}.";
        working = Task.Run(async () =>
        {
            if (previous != null)
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception e) { log.Debug(e, "The last material's job failed before its preview was taken down."); }
            }
            await old.DiscardAsync(preview).ConfigureAwait(false);
            return (string?)null;
        });
    }

    private void Run(Func<Task<string?>> action, Func<string?, string> done)
    {
        if (working != null)
            return;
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

    // ---- Toolbar ----

    private void DrawToolbar(MaterialSession current, MaterialDocument doc)
    {
        Lu.Icon(FontAwesomeIcon.Palette, Theme.MaterialKind);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Text, current.Source.FileName);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(current.Source.IsGameData ? current.Source.GamePath : $"{current.Source.GamePath}\n{current.Source.ActualPath}");
        ImGui.SameLine(0, Theme.Gap);
        if (current.Source.IsGameData)
            Lu.Badge("Game file", Theme.GameSource);
        else
            Lu.Badge(current.Source.ModName, Theme.ModSource);
        if (current.History.Dirty)
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Badge("Unsaved", Theme.Warning);
        }

        var state = LiveState(out var stateColour);
        var reload = !live.Bound;
        var buttons = ImGui.GetFrameHeight() * (reload ? 6 : 5) + ImGui.GetStyle().ItemSpacing.X * (reload ? 6 : 5) + Theme.Gap * 4
                      + ImGui.CalcTextSize("Save").X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.CalcTextSize(state).X;
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - buttons));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(stateColour, state);
        Tip(live.Bound ? "Value edits appear on the character immediately. Not saved yet."
            : everBound ? "The material was redrawn or left the screen. Use Reload live preview to find it again."
            : "This material isn't shown on the character. You can still save edits.");
        if (reload)
        {
            ImGui.SameLine();
            if (Lu.IconButton("##material-reload-live", FontAwesomeIcon.Sync, "Reload live preview", working == null))
                BindLive(current);
        }
        ImGui.SameLine(0, Theme.Gap * 2);
        using (ImRaii.Disabled(Busy || !current.History.Dirty))
        {
            if (ImGui.Button("Save"))
                StartSave(current, afterwards: false);
            TourMark(Tours.TourTargetIds.MatSave);
        }
        Tip(current.Source.IsGameData ? "Saves into a new mod." : $"Saves the material to {current.Source.ModName} and backs up the old file.");
        ImGui.SameLine();
        if (Lu.IconButton("##material-undo", FontAwesomeIcon.Undo, null, current.History.CanUndo && working == null))
            _ = current.Undo();
        Tip(current.History.UndoLabel.Length > 0 ? $"Undo (Ctrl+Z): {current.History.UndoLabel}" : "Undo (Ctrl+Z)");
        ImGui.SameLine();
        if (Lu.IconButton("##material-redo", FontAwesomeIcon.Redo, null, current.History.CanRedo && working == null))
            _ = current.Redo();
        Tip(current.History.RedoLabel.Length > 0 ? $"Redo (Ctrl+Y): {current.History.RedoLabel}" : "Redo (Ctrl+Y)");
        ImGui.SameLine();
        var presets = doc.Editable && ShaderPackages.Get(doc.ShaderPackage) != null;
        if (Lu.IconButton("##material-presets", FontAwesomeIcon.Magic, null, presets && working == null))
            OpenPresets(current);
        TourMark(Tours.TourTargetIds.MatPresets);
        Tip(presets ? "Presets: metal, glow, scrolling patterns, glass and more." : "Presets require a character shader.");
        DrawPresets(current);
        ImGui.SameLine();
        DrawPickButton(current);
        ImGui.SameLine();
        if (Lu.GhostIconButton("##material-more", FontAwesomeIcon.EllipsisH, "More"))
            ImGui.OpenPopup(MenuPopup);
        TourMark(Tours.TourTargetIds.MatMenu);
        DrawMenu(current, doc);
        // A pick only reads, so it doesn't hold the other buttons back.
        if (Busy || pick.Running)
        {
            ImGui.SameLine();
            Lu.Spinner();
        }
    }

    private void DrawMenu(MaterialSession current, MaterialDocument doc)
    {
        using var popup = ImRaii.Popup(MenuPopup);
        if (!popup.Success)
            return;
        using (ImRaii.Disabled(!current.History.Dirty || Busy))
        {
            if (ImGui.MenuItem("Discard changes"))
            {
                previewDue = 0;
                _ = current.Revert();
            }
        }
        using (ImRaii.Disabled(Busy || !doc.Editable || ShaderPackages.Get(doc.ShaderPackage) == null))
        {
            if (ImGui.MenuItem("Clean up ignored settings"))
                StartCleanUp(current);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Removes settings this shader ignores, showing the list first.");
        var legacyShader = LegacyConversion.IsLegacyShader(doc.ShaderPackage);
        if (doc.Table is { Kind: ColorTableKind.Legacy } || legacyShader && doc.Table is { Kind: ColorTableKind.Dawntrail })
        {
            using (ImRaii.Disabled(Busy || !doc.Editable))
            {
                if (ImGui.MenuItem("Convert to Dawntrail"))
                    ConvertToDawntrail(current, doc);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(legacyShader ? "Switches the material to character.shpk while keeping its look."
                    : "Switches the material to character.shpk with 32 Dawntrail rows. Each old row fills both rows of its pair.");
        }
        DrawCopyMenuItem(current);
        DrawVariantMenuItem(current);
        // A save may have written the model with the material (its second UV map), so its backups count too;
        // only groups with the material's own backup do, not another tool's backups of the model alone.
        var own = current.Source.IsGameData ? null : current.Source.ToPreviewSource();
        IReadOnlyList<PreviewBackupGroup> backups = own == null ? [] : PreviewBackups.Holding(previewMods.Backups([own, .. models]), own);
        // Undoing again goes further back, past the backups the earlier undos took.
        var target = PreviewBackups.UndoTarget(backups);
        var otherUndo = historyUndo.OtherRunning;
        // The file is read again afterwards, which would drop newer edits.
        var newEdits = current.History.Dirty;
        using (ImRaii.Disabled(target == null || Busy || otherUndo || newEdits))
        {
            if (ImGui.MenuItem("Undo last save") && target != null && !UndoThroughHistory(current, target))
                UndoSave(current, target);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(target != null ? otherUndo ? HistoryButton.OtherRunningText : newEdits ? "Undo your new edits first."
                    : $"Restores the file from before {target.Created.ToLocalTime():d MMM, HH:mm}."
                : backups.Count > 0 ? "No older save to restore." : "No backup of this material yet.");
        ImGui.Separator();
        if (ImGui.MenuItem("Copy game path"))
            ImGui.SetClipboardText(current.Source.GamePath);
        if (!current.Source.IsGameData && ImGui.MenuItem("Open in Penumbra"))
        {
            try { penumbra.OpenModInPenumbra(current.Source.ModDirectory, current.Source.ModName); }
            catch (Exception e) { Say(FeedbackSeverity.Warning, $"Could not open the mod in Penumbra: {e.Message}"); }
        }
    }

    private void DrawMessage()
    {
        if (message.Length == 0)
            return;
        var (accent, _, icon) = Theme.Severity(messageSeverity);
        ImGui.TextColored(accent, icon);
        ImGui.SameLine(0, Theme.Gap);
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(Theme.Text, message);
    }

    private void DrawBanners(MaterialDocument doc)
    {
        if (customShader)
            Lu.Banner("##material-custom-shader", LinkUi.Severity.Warning, "A mod replaces this shader. Labels may not match.");
        if (ShaderPackages.Get(doc.ShaderPackage) == null)
            Lu.Banner("##material-unknown-shader", LinkUi.Severity.Info, $"{doc.ShaderPackage} is not a character shader. Settings are shown by ID.");
    }

    // ---- Save, switch, restore ----

    private void StartSave(MaterialSession current, bool afterwards)
    {
        openAfterSave = afterwards;
        if (current.Source.IsGameData)
        {
            newModName = newModOffered = UiText.Sanitize("Material Edit " + Path.GetFileNameWithoutExtension(current.Source.FileName));
            openNewModPopup = true;
            return;
        }
        Save(current, string.Empty);
    }

    private void Save(MaterialSession current, string modName)
    {
        previewDue = 0;
        // Taken here, on the thread that edits the session; the worker only writes it.
        MaterialSession.SaveJob job;
        try { job = current.PrepareSave(); }
        catch (Exception ex)
        {
            openAfterSave = false;
            Say(FeedbackSeverity.Error, ex.Message);
            return;
        }
        PreviewApplyResult? result = null;
        Action? finish = null;
        Run(async () =>
        {
            // The saved file is what the character loads next; the temporary preview of it comes down without a redraw of its own.
            await current.DiscardAsync(preview, redraw: false).ConfigureAwait(false);
            await ModWrites.WaitAsync(life.Token).ConfigureAwait(false);
            try { (result, finish) = await current.SaveAsync(job, previewMods, modName).ConfigureAwait(false); }
            catch
            {
                previewAfterFailure = true;
                throw;
            }
            finally { ModWrites.Release(); }
            return result.Warnings.Count == 0 ? null : string.Join(" ", result.Warnings);
        }, warning =>
        {
            finish?.Invoke();
            previews.Invalidate(current.Source.ActualPath);
            // New textures were shown from the preview's copies, which went with it: ask Penumbra for the saved files.
            ResolveTextures(current.Current);
            ForgetModels();
            loadedDoc = current.History.Saved;
            shownDoc = null;
            return warning ?? result?.Describe("Saved") ?? "Saved.";
        });
    }

    private void UndoSave(MaterialSession current, PreviewBackupGroup group)
    {
        previewDue = 0;
        var source = current.Source;
        Run(async () =>
        {
            await current.DiscardAsync(preview, redraw: false).ConfigureAwait(false);
            await ModWrites.WaitAsync(life.Token).ConfigureAwait(false);
            try
            {
                var warnings = await previewMods.RestoreAsync(group, source.ObjectIndex, Recheck).ConfigureAwait(false);
                return warnings.Count == 0 ? null : string.Join(" ", warnings);
            }
            finally { ModWrites.Release(); }
        }, warning =>
        {
            Reload(source);
            ForgetModels();
            return warning ?? $"Restored the material from before {group.Created.ToLocalTime():d MMM, HH:mm} and backed up the file it replaced.";
        });
    }

    /// <summary>
    /// Undo last save through the save history, when it lists a save of this material with every file of <paramref name="group"/> (true): its
    /// questions first, then the run; the window reads its file again once it ends (<see cref="HistoryUndoEnded"/>).
    /// </summary>
    private bool UndoThroughHistory(MaterialSession current, PreviewBackupGroup group)
    {
        var mod = current.Source.ModDirectory;
        // The history keeps mod-relative paths with forward slashes.
        var files = group.Files.Select(file => file.Source.RelativePath.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (historyUndo.Find(entries => Ui.HistoryViews.NewestPreview(entries, Services.History.HistorySource.Material, mod, files)) is not { } entry)
            return false;
        historyUndo.Start(entry, beforeRun: () =>
        {
            // Taken for the run as Undo last save takes it, never waited for on this thread: a save running in another window refuses the undo.
            if (!ModWrites.Wait(0))
                throw new InvalidOperationException(Services.History.AnimationUndoer.WaitForSave);
            Interlocked.Exchange(ref historyHoldsWrites, 1);
            previewDue = 0;
        });
        return true;
    }

    /// <summary>
    /// An undo through the save history ended. When it put files back, the preview of unsaved edits comes down and the window reads its file
    /// again, as Undo last save does after its own restore; otherwise it says why, a no to a question aside.
    /// </summary>
    private void HistoryUndoEnded(Services.History.HistoryEntry entry, Services.History.HistoryRunResult? result, string? refused)
    {
        // Each undo ends here once; the writes it took for its run go back, also for a window that closed meanwhile.
        if (Interlocked.Exchange(ref historyHoldsWrites, 0) == 1)
            ModWrites.Release();
        if (life.IsCancellationRequested)
            return;
        if (result is not { Undone: > 0 } undone)
        {
            if ((refused ?? result?.Stopped) is { } why && why != "Cancelled")
                Say(FeedbackSeverity.Error, why);
            return;
        }
        if (session is not { } current)
            return;
        var source = current.Source;
        var warnings = undone.Warnings.Count == 0 ? null : string.Join(" ", undone.Warnings);
        Run(async () =>
        {
            await current.DiscardAsync(preview).ConfigureAwait(false);
            return undone.Stopped ?? warnings;
        }, warning =>
        {
            Reload(source);
            ForgetModels();
            return warning ?? $"Restored the material from before {entry.At.ToLocalTime():d MMM, HH:mm}.";
        });
    }

    private void DrawSwitchPopup()
    {
        // Dismissed by a click beside it, or the save it asked for didn't start: that material no longer waits.
        if (!ImGui.IsPopupOpen(SwitchPopup) && !openSwitchPopup && !openAfterSave)
            pendingOpen = null;
        using var popup = ImRaii.Popup(SwitchPopup);
        if (!popup.Success)
            return;
        if (session is not { } current || pendingOpen is not { } next)
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.TextColored(Theme.Text, $"{current.Source.FileName} has unsaved changes.");
        ImGui.TextColored(Theme.Muted, switchFileChanged ? "Its file has changed since you opened it." : $"Open {Path.GetFileName(next.Row.GamePath)} anyway?");
        using (ImRaii.Disabled(Busy))
        {
            if (ImGui.Button(switchFileChanged ? "Save over it##material-switch-save" : "Save first##material-switch-save"))
            {
                ImGui.CloseCurrentPopup();
                if (switchFileChanged)
                    current.SaveOverFile();
                StartSave(current, afterwards: true);
            }
        }
        if (switchFileChanged)
            Tip("Replaces the newer file and backs it up.");
        ImGui.SameLine();
        if (ImGui.Button("Discard##material-switch-discard"))
        {
            ImGui.CloseCurrentPopup();
            pendingOpen = null;
            Load(next.Row, next.Actor, next.Copies, discard: true);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##material-switch-cancel"))
        {
            pendingOpen = null;
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawNewModPopup(MaterialSession current)
    {
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(640, 400));
        if (!ImGui.BeginPopupModal(NewModPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        newModPopupFrame = ImGui.GetFrameCount();
        Lu.SectionHeader("Save a game material");
        Lu.HintWrapped("Saves the material into a new mod with this name and enables it in the character's collection.");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var enter = ImGui.InputTextWithHint("##material-mod-name", "Mod name", ref newModName, 120, ImGuiInputTextFlags.EnterReturnsTrue);
        TourMark(Tours.TourTargetIds.MatNewModName);
        newModName = PathRules.PlainDashes(newModName);
        var name = newModName.Trim();
        var valid = ModPaths.IsSafeNewModName(name);
        if (name.Length > 0 && !valid)
            ImGui.TextColored(Theme.Warning, "Use a name without \\ / : * ? \" < > |.");
        ImGui.Spacing();
        using (ImRaii.Disabled(!valid || Busy))
        {
            if ((ImGui.Button("Save##material-new-mod-save") || enter) && valid && !Busy)
            {
                ImGui.CloseCurrentPopup();
                Save(current, name);
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##material-new-mod-cancel"))
        {
            openAfterSave = false;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void HandleShortcuts(MaterialSession current)
    {
        // The Make dyeable popup counts as the window's focus, and its parts are for the material as it was opened.
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) || working != null || dyeableFor != null)
            return;
        keys.Claim();
        if (keys.UndoRedo() is { } undo)
            _ = undo ? current.Undo() : current.Redo();
    }

    // ---- Shared helpers ----

    /// <summary>
    /// Call right after a control: grabbing it starts one undo step for the whole drag, a change is
    /// applied (and previewed), letting go ends the step.
    /// </summary>
    private static void Track(MaterialSession current, bool changed, Func<MaterialDocument, MaterialDocument> edit, string label)
    {
        if (ImGui.IsItemActivated())
            current.History.BeginGesture();
        if (changed)
            _ = current.Apply(edit, label);
        if (ImGui.IsItemDeactivated())
            current.History.EndGesture();
    }

    private static void Tip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        using var tooltip = ImRaii.Tooltip();
        using var wrap = ImRaii.TextWrapPos(Theme.Scaled(420));
        ImGui.TextUnformatted(text);
    }
}
