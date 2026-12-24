using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Services.TextureEditor;
using InstantEdit.Ui.Timeline;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.TextureEditing;

/// <summary>
/// The in-game Texture Editor: one texture at a time, opened from a texture row. An adjustment stack tunes
/// its channels on the canvas at once and on the character about a second after the last change, through a
/// GPU texture swap. Save bakes the stack into the texture's session and leaves it on the canvas; it opens
/// again with the texture while the file is as saved. The window draws on the framework
/// thread; full-size composes, reads and saves run on workers and are polled here, so nothing lands after
/// a close (each open and close bumps <see cref="generation"/>).
/// </summary>
internal sealed partial class TextureEditorWindow : LinkUi.ToolWindow, IDisposable
{
    private const string WindowId = "###InstantEditTextureEditor";
    private const string UnsavedPopup = "Unsaved changes##texture-editor-unsaved";
    private const string RevertPopup = "##texture-editor-revert";

    private readonly TextureEditService textures;
    private readonly ITextureProvider textureProvider;
    private readonly IFramework framework;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly ShortcutKeys keys;
    private readonly LiveTextureSwap swap;
    private readonly LiveUpdateSchedule schedule = new();

    private sealed record Opened(int Generation, EditorOpening Texture, TextureEditorDocument Document, string Subtitle, IReadOnlyCollection<string> Paths);
    // Bgra holds BGRA pixels, ready for the swap.
    private sealed record Composed(int Generation, int Revision, RgbaImage Bgra);
    // OriginalHash: what the original is kept under; null when the layers couldn't be kept for another opening.
    private sealed record Saved(int Generation, IReadOnlyList<TextureAdjustment> Stack, string? OriginalHash, string Note, string Subtitle,
        IReadOnlyCollection<string> Paths);

    private int generation;
    private Guid? session;
    private TextureEditRequest? request;
    private string fileName = string.Empty;
    private int objectIndex = -1;
    private IReadOnlyCollection<string> swapPaths = [];
    private string? variant;
    private TextureEditorDocument? document;
    // The file the document's original came from (EditorOpening.OriginalHash).
    private string originalHash = string.Empty;
    private Task<Opened>? opening;
    private Task<Composed>? composing;
    // The full-size buffer live composes write into, one at a time.
    private RgbaImage? fullBuffer;
    private Task<Saved>? saving;
    // The last live update failed: the character doesn't show the latest change until a push succeeds.
    private bool liveFailed;
    private (Guid Session, TextureEditRequest Request, ActorView Actor, ResourceView? Row)? pendingOpen;
    private bool openUnsaved;
    private bool closeAfterSave;
    private string message = string.Empty;
    private Vector4 messageColour;

    internal TextureEditorWindow(TextureEditService textures, ITextureProvider textureProvider, IObjectTable objects, IFramework framework, IDataManager data,
        ShortcutKeys keys, IPluginLog log)
        : base("Texture Editor" + WindowId)
    {
        this.textures = textures;
        this.textureProvider = textureProvider;
        this.framework = framework;
        this.data = data;
        this.keys = keys;
        this.log = log;
        swap = new LiveTextureSwap(objects, log);
        live = new PainterLiveReader(framework, objects);
        Size = new Vector2(1000, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(720, 420), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        ContentFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    /// <summary>
    /// Opens a session's texture; another texture with unsaved changes asks first. <paramref name="row"/> is the On Screen
    /// texture row, which gives the masks and UV lines their material and model. Framework thread.
    /// </summary>
    public void Open(Guid id, TextureEditRequest openRequest, ActorView actor, ResourceView? row = null)
    {
        IsOpen = true;
        BringToFront();
        // The same texture only focuses; another variant of its session opens anew.
        if (session == id && (document != null || opening != null) && SameTarget(id, openRequest))
        {
            // Opened again from another actor (GPose's): the swap follows that actor.
            if (actor.Entity is { } entity && entity.ObjectIndex != objectIndex)
            {
                objectIndex = entity.ObjectIndex;
                if (document is { } current)
                {
                    swap.Target(objectIndex, swapPaths);
                    if (current.Dirty)
                        schedule.Changed(Environment.TickCount64);
                }
            }
            Opens++;
            return;
        }
        if (saving != null)
        {
            Say(Theme.Warning, "Wait for the save to finish.");
            return;
        }
        if (TextureEditorStatus.OnClose(Dirty) == CloseAction.AskUnsaved)
        {
            pendingOpen = (id, openRequest, actor, row);
            openUnsaved = true;
            return;
        }
        CloseDocument();
        Begin(id, openRequest, actor, row);
    }

    // ---- What the tours read ----

    /// <summary> Textures begun opening, saves finished, and strokes and fills made, so far. </summary>
    internal int Opens { get; private set; }
    internal int Saves { get; private set; }
    internal int PaintSteps { get; private set; }

    internal bool HasDocument => document != null;
    // A stroke or fill under way isn't in the document's history yet.
    internal bool Dirty => document is { } doc && (doc.Dirty || stroke != null || filling != null);
    internal int StackCount => document?.Stack.Count ?? 0;
    internal bool Saving => saving != null;

    /// <summary> The session of the texture shown, once it's open. </summary>
    internal Guid? ShownSession => document != null ? session : null;

    /// <summary> That session has no mod yet: its first save writes a new mod. </summary>
    internal bool ShownSessionNeedsMod => ShownSession is { } id && textures.Sessions.FirstOrDefault(s => s.Id == id) is { NeedsMod: true };

    /// <summary> Opens the window again when it was closed; it shows no texture until one is opened. </summary>
    internal void Reopen()
    {
        if (IsOpen)
            return;
        IsOpen = true;
        BringToFront();
    }

    private void Begin(Guid id, TextureEditRequest openRequest, ActorView actor, ResourceView? row)
    {
        message = string.Empty;
        if (!textures.Claim(id))
        {
            Say(Theme.Error, "This texture edit is no longer available");
            return;
        }
        Opens++;
        session = id;
        request = openRequest;
        fileName = Path.GetFileName(openRequest.GamePath);
        objectIndex = actor.Entity is { } entity ? entity.ObjectIndex : -1;
        WindowName = $"Texture Editor: {fileName}{WindowId}";
        textureIsNormal = OverlayLayer.IsNormalPath(openRequest.GamePath);
        LoadMaskSources(MaskInputsFor(row, actor));
        var opened = generation;
        opening = Task.Run(async () =>
        {
            var texture = await textures.OpenInEditorAsync(id, openRequest).ConfigureAwait(false);
            var s = Session(id);
            return new Opened(opened, texture, new TextureEditorDocument(texture.Original, texture.Stack, texture.Painted), SubtitleFor(texture.Original, s),
                SwapPaths(openRequest, s, texture.Variant));
        });
    }

    /// <summary> Puts the character's texture back, lets go of the session and forgets the texture. Framework thread. </summary>
    private void CloseDocument()
    {
        generation++;
        schedule.Cancel();
        swap.Restore();
        if (session is { } id)
            textures.Release(id);
        session = null;
        request = null;
        variant = null;
        document = null;
        originalHash = string.Empty;
        opening = null;
        composing = null;
        fullBuffer = null;
        liveFailed = false;
        closeAfterSave = false;
        overlayReading = null;
        overlayPicked = null;
        paintTarget = null;
        textureIsNormal = false;
        mirrorLayout = MirrorLayoutKind.Unknown;
        DropEdits();
        DropMasks();
        DropCanvas();
        Subtitle = null;
        WindowName = "Texture Editor" + WindowId;
    }

    /// <summary> Closing with unsaved changes asks first; a save on its way finishes before the window can close. </summary>
    public override void PreOpenCheck()
    {
        if (IsOpen || document is null)
            return;
        if (saving != null)
        {
            IsOpen = true;
            return;
        }
        if (TextureEditorStatus.OnClose(Dirty) == CloseAction.AskUnsaved)
        {
            IsOpen = true;
            pendingOpen = null;
            openUnsaved = true;
        }
    }

    public override void OnClose()
    {
        if (saving != null)
        {
            IsOpen = true;
            return;
        }
        CloseDocument();
    }

    /// <summary> Puts the texture back on the framework thread (waiting briefly when called elsewhere) and lets go of the session. </summary>
    public void Dispose()
    {
        generation++;
        try
        {
            if (framework.IsInFrameworkUpdateThread)
                Shutdown();
            else
                framework.RunOnFrameworkThread(Shutdown).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not put the edited texture back while unloading.");
        }
    }

    private void Shutdown()
    {
        swap.Dispose();
        if (session is { } id)
            textures.Release(id);
        session = null;
        DropCanvas();
    }

    protected override void DrawContent()
    {
        PollOpening();
        PollSave();
        if (document is not { } doc)
        {
            if (opening != null)
                Lu.EmptyState(FontAwesomeIcon.Image, "Opening texture");
            else
                Lu.EmptyState(FontAwesomeIcon.Image, message.Length > 0 ? message : "No texture open", "Use the brush on a texture in On Screen.");
            DrawUnsavedPopup();
            return;
        }
        HandleShortcuts();
        PollFill();
        PumpOverlays(doc);
        PumpLive(doc);
        PumpMasks(doc);
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2 + (message.Length > 0 ? ImGui.GetTextLineHeightWithSpacing() : 0);
        var height = Math.Max(1, ImGui.GetContentRegionAvail().Y - footer);
        var panel = Theme.Scaled(300);
        DrawToolColumn(new Vector2(ToolColumnWidth, height));
        ImGui.SameLine(0, Theme.Gap);
        DrawCanvasColumn(doc, new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X - panel - Theme.Gap), height));
        ImGui.SameLine(0, Theme.Gap);
        DrawSidePanel(doc, new Vector2(panel, height));
        // The stroke ends when the mouse lets go, wherever it is.
        if (stroke != null && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            EndStroke();
        ImGui.Separator();
        DrawFooter(doc);
        DrawUnsavedPopup();
    }

    private void PollOpening()
    {
        if (opening is not { IsCompleted: true } done)
            return;
        opening = null;
        if (!done.IsCompletedSuccessfully)
        {
            var error = done.Exception?.GetBaseException();
            log.Warning(error!, "The Texture Editor could not open a texture.");
            CloseDocument();
            Say(Theme.Error, $"Could not open {fileName}: {error?.Message}");
            return;
        }
        var result = done.Result;
        if (result.Generation != generation)
            return;
        document = result.Document;
        originalHash = result.Texture.OriginalHash;
        variant = result.Texture.Variant;
        // Reopened overlays keep what was known of the texture until its material and model are read, which they may not be.
        if (document.Stack.OfType<OverlayAdjustment>().FirstOrDefault() is { } overlay)
        {
            textureIsNormal = overlay.NormalMap;
            mirrorLayout = overlay.MirrorShared ? MirrorLayoutKind.Shared : MirrorLayoutKind.Unknown;
        }
        Subtitle = result.Subtitle;
        swapPaths = result.Paths;
        swap.Target(objectIndex, swapPaths);
        ResetView();
        RecomposePreview();
        if (result.Texture.LayersLost)
            Say(Theme.Warning, "This texture's layers can't be reopened.");
    }

    // ---- Footer ----

    private void DrawFooter(TextureEditorDocument doc)
    {
        var state = objectIndex < 0 ? LiveSwapState.Lost : swap.State;
        ImGui.AlignTextToFramePadding();
        if (saving != null)
            ImGui.TextColored(Theme.Muted, "Saving");
        else
            ImGui.TextColored((state == LiveSwapState.Lost || liveFailed) && !schedule.Pending ? Theme.Warning : Theme.Muted,
                TextureEditorStatus.LiveText(schedule.Pending || composing != null, state, liveFailed));
        var style = ImGui.GetStyle();
        var buttons = ImGui.CalcTextSize("Revert").X + ImGui.CalcTextSize("Save").X + style.FramePadding.X * 4 + style.ItemSpacing.X
                      + ImGui.GetFrameHeight() * 2 + Theme.Scaled(4) + Theme.Gap;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - buttons));
        DrawUndoButtons();
        ImGui.SameLine(0, Theme.Gap);
        var idle = saving == null && opening == null && filling == null && stroke == null && overlayReading == null;
        using (ImRaii.Disabled(!idle || !doc.Dirty))
        {
            if (ImGui.Button("Revert"))
                ImGui.OpenPopup(RevertPopup);
            TourTargets.Mark(TourTargetIds.TexRevert);
            ImGui.SameLine();
            if (ImGui.Button("Save"))
                Save();
            TourTargets.Mark(TourTargetIds.TexSave);
        }
        DrawRevertPopup(doc, idle);
        if (message.Length > 0)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(messageColour, message);
        }
    }

    private void DrawRevertPopup(TextureEditorDocument doc, bool idle)
    {
        using var popup = ImRaii.Popup(RevertPopup);
        if (!popup.Success)
            return;
        ImGui.TextColored(Theme.Text, "Discard your unsaved changes?");
        using (ImRaii.Disabled(!idle || !doc.Dirty))
            if (ImGui.Button("Discard##texture-editor-revert-yes"))
            {
                Revert(doc);
                ImGui.CloseCurrentPopup();
            }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing##texture-editor-revert-no"))
            ImGui.CloseCurrentPopup();
    }

    private void Revert(TextureEditorDocument doc)
    {
        // Revert can't be undone: the history goes with it.
        DropEdits();
        doc.Revert();
        // The save's copies of the cards may be from before the texture's verdicts arrived.
        SyncOverlays(doc);
        schedule.Cancel();
        swap.Restore();
        liveFailed = false;
        message = string.Empty;
        RecomposePreview();
    }

    // ---- Save ----

    /// <summary>
    /// Bakes the stack from a snapshot on a worker, saves it through the session and keeps the layers for another opening. Our
    /// texture comes off the character first: a redraw keeps it, so only Restore undoes it. The document stays as it is.
    /// </summary>
    private void Save()
    {
        if (document is not { } doc || session is not { } id || request is not { } saveRequest || saving != null || filling != null || stroke != null
            || overlayReading != null)
            return;
        FlushStackStep(doc);
        var snapshot = doc.Snapshot();
        var hash = originalHash;
        var width = doc.Original.Width;
        var height = doc.Original.Height;
        var name = variant;
        var saved = generation;
        var live = composing;
        // The save makes its own full-size image; a live compose under way keeps its own reference to this one.
        fullBuffer = null;
        schedule.Cancel();
        swap.Restore();
        liveFailed = false;
        message = string.Empty;
        saving = Task.Run(async () =>
        {
            var image = new RgbaImage(width, height);
            doc.ComposeFullInto(snapshot, image);
            var save = await textures.SaveFromEditorAsync(id, image, name).ConfigureAwait(false);
            var kept = textures.KeepLayers(id, save, snapshot, doc.Original, doc.Painted, hash);
            var s = Session(id);
            // Painting goes on once the save is done: a live compose from before it must not read the texture then.
            if (live != null)
                try { await live.ConfigureAwait(false); }
                catch (Exception) { /* Logged where it is polled; its pixels are dropped. */ }
            return new Saved(saved, snapshot, kept, SaveNote(s, name), SubtitleFor(doc.Original, s), SwapPaths(saveRequest, s, name));
        });
    }

    private void PollSave()
    {
        if (saving is not { IsCompleted: true } done)
            return;
        saving = null;
        if (!done.IsCompletedSuccessfully)
        {
            var error = done.Exception?.GetBaseException();
            log.Warning(error!, "The Texture Editor could not save a texture.");
            closeAfterSave = false;
            pendingOpen = null;
            Say(Theme.Error, $"Could not save: {error?.Message}");
            // Our texture came off for the save; the edit goes back on the character.
            if (document != null)
                schedule.Changed(Environment.TickCount64);
            return;
        }
        var result = done.Result;
        if (result.Generation != generation || document is not { } doc)
            return;
        Saves++;
        composing = null;
        // The character shows the saved file: a live compose that failed during the save has nothing left to show.
        liveFailed = false;
        // The layers and the history stay, over the same original.
        doc.MarkSaved(result.Stack);
        fullBuffer = null;
        schedule.Cancel();
        swapPaths = result.Paths;
        swap.Target(objectIndex, swapPaths);
        Subtitle = result.Subtitle;
        // The overlays learned something about the texture while it saved.
        if (doc.Dirty)
            schedule.Changed(Environment.TickCount64);
        if (result.OriginalHash is { } kept)
            originalHash = kept;
        else
        {
            // The layers are only here now: the texture stays open.
            closeAfterSave = false;
            pendingOpen = null;
            Say(Theme.Warning, "Saved, but its layers can't be reopened later.");
            return;
        }
        if (result.Note.Length > 0)
            Say(Theme.Warning, result.Note);
        else
            Say(Theme.Success, "Saved");
        if (closeAfterSave)
        {
            CloseDocument();
            IsOpen = false;
        }
        else if (pendingOpen is { } next)
        {
            pendingOpen = null;
            CloseDocument();
            Begin(next.Session, next.Request, next.Actor, next.Row);
        }
    }

    // ---- Unsaved changes ----

    private void DrawUnsavedPopup()
    {
        if (openUnsaved)
        {
            openUnsaved = false;
            ImGui.OpenPopup(UnsavedPopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(640, 400));
        if (!ImGui.BeginPopupModal(UnsavedPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        Lu.HintWrapped($"{fileName} has unsaved changes.");
        ImGui.Spacing();
        // A fill or an overlay read still running would make Save do nothing.
        using (ImRaii.Disabled(filling != null || overlayReading != null))
            if (ImGui.Button("Save"))
            {
                closeAfterSave = pendingOpen is null;
                Save();
                ImGui.CloseCurrentPopup();
            }
        ImGui.SameLine();
        if (ImGui.Button("Discard"))
        {
            var next = pendingOpen;
            pendingOpen = null;
            CloseDocument();
            if (next is { } open)
                Begin(open.Session, open.Request, open.Actor, open.Row);
            else
                IsOpen = false;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing"))
        {
            pendingOpen = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    // ---- Helpers ----

    private void Say(Vector4 colour, string text)
    {
        messageColour = colour;
        message = text;
    }

    /// <summary> Whether <paramref name="next"/> opens the TGA the open request does (a variant's row opens the variant's TGA). </summary>
    private bool SameTarget(Guid id, TextureEditRequest next)
    {
        if (request is not { } open)
            return true;
        try
        {
            return string.Equals(textures.EditorTarget(id, next).File, textures.EditorTarget(id, open).File, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            // The session is gone; the open texture says so when it saves.
            return true;
        }
    }

    private TextureEditSession Session(Guid id)
        => textures.Sessions.FirstOrDefault(s => s.Id == id) ?? throw new IOException("The texture edit is no longer available.");

    /// <summary> Size, format and mod, under the title. </summary>
    private static string SubtitleFor(RgbaImage image, TextureEditSession s)
        => $"{image.Width} × {image.Height} · {TextureDecoder.FormatLabel(s.SavedFormat)} · {UiText.Safe(s.ModDirectory, s.NewModName)}";

    /// <summary> The mod file a save commits to: the variant's, or the session's. Empty while the session has no mod yet. </summary>
    private static string CommittedFile(TextureEditSession s, string? variantName)
    {
        if (s.NeedsMod)
            return string.Empty;
        if (variantName is null)
            return Path.IsPathRooted(s.TargetFile) ? s.TargetFile : string.Empty;
        return s.Variants.FirstOrDefault(v => v.Name == variantName) is { RelativePath.Length: > 0 } v ? s.VariantTargetFile(v) : string.Empty;
    }

    /// <summary>
    /// The paths the texture may be loaded under: the row's file (the game path for a game texture) and the session's mod file.
    /// A copy that was saved once is only its own file: the shared original's handle isn't this texture's any more.
    /// </summary>
    private static IReadOnlyCollection<string> SwapPaths(TextureEditRequest from, TextureEditSession s, string? variantName)
    {
        var paths = new List<string>();
        void Add(string path)
        {
            if (path.Length > 0 && !paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                paths.Add(path);
        }
        if (from.Copy is not null && s.PendingCopy is null)
        {
            Add(CommittedFile(s, variantName));
            return paths;
        }
        Add(from.ActualPath);
        if (string.IsNullOrEmpty(from.ModDirectory))
            Add(from.GamePath);
        Add(CommittedFile(s, variantName));
        return paths;
    }

    /// <summary> <see cref="TextureEditorStatus.SaveNote"/> of the texture that was saved. </summary>
    private static string SaveNote(TextureEditSession s, string? variantName)
        => TextureEditorStatus.SaveNote(variantName is null ? s.Status : s.Variants.FirstOrDefault(v => v.Name == variantName)?.Status ?? s.Status);
}
