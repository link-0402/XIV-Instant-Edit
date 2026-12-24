using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Painter;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Services;
using InstantEdit.Ui.Tours;
using DroppedPaths = InstantEdit.Studio.Windows.UI.DroppedPaths;
using FileDrop = InstantEdit.Studio.Windows.UI.FileDrop;
using HeldDrop = InstantEdit.Studio.Windows.UI.HeldDrop;

namespace InstantEdit.Ui.Main;

/// <summary>
/// Texture editing: the Sessions tab with its session cards, the brush of a texture row, an image
/// dropped on a texture row, and the dialogs they open. One texture change runs at a time (<see cref="Busy"/>).
/// </summary>
internal sealed class TextureSessionsTab
{
    private const string CleanUpTexturesDialog = "Clean up texture sessions";
    private const string ResizeTextureDialog = "Resize texture";
    private const string RestorePopup = "##restore-versions";

    /// <summary> The longest side the resize dialog offers; the other side keeps the texture's shape. </summary>
    private static readonly int[] ResizeSides = [4096, 2048, 1024, 512, 256, 128];

    /// <summary> How long a dragged image has to rest on a texture row before it can be dropped there. </summary>
    private static readonly TimeSpan TextureDropHold = TimeSpan.FromSeconds(1);

    private readonly Configuration _config;
    private readonly TextureEditService _textures;
    private readonly PreviewService _previews;
    private readonly PainterPanel _painter;
    private readonly StatusFeed _feed;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly CancellationToken _lifetime;
    private TextureEditRequest? _newTexture;
    /// <summary> The image dropped on a vanilla texture while its new mod is named, or null for an edit. </summary>
    private TextureImage? _newTextureImage;
    /// <summary> The actor a vanilla texture's in-game edit opens for while its new mod is named; null for the image editor. </summary>
    private (ActorView Actor, ResourceView Row)? _newTextureInGame;
    private Action<Guid, TextureEditRequest, ActorView, ResourceView?>? _openTextureEditor;
    private string _textureModName = "";
    private Guid? _discardTexture;
    private bool _cleanUpTextures;
    private ResizeDialog? _resize;
    /// <summary> The session whose restore picker is open, with the choices taken when it opened. </summary>
    private (Guid Session, List<RestoreChoice> Choices)? _restoreChoices;
    private readonly Dictionary<Guid, float> _sessionCardHeights = new();
    private HistoryList? _history;
    // Undo replace through the save history: the button, the drop it undoes (texture, dropped file, session) and whether it holds Busy.
    private HistoryButton? _replaceUndo;
    private (string Texture, string? File, Guid Session)? _replaceAsked;
    private volatile bool _replaceHeld;
    private string _sessionsTabLabel = "History";
    private int _sessionsTabCount = -1;

    public TextureSessionsTab(Configuration config, TextureEditService textures, PreviewService previews, PainterPanel painter,
        StatusFeed feed, IDataManager data, IPluginLog log, CancellationToken lifetime)
    {
        _config = config;
        _textures = textures;
        _previews = previews;
        _painter = painter;
        _feed = feed;
        _data = data;
        _log = log;
        _lifetime = lifetime;
    }

    /// <summary> Set while a texture session action, replace or undo runs. </summary>
    public BusyFlag Busy { get; } = new();

    public static bool IsTextureRow(ResourceView resource)
        => resource.GamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);

    public static bool TextureEditAvailable(ResourceView resource)
        => resource.SourceState is ResourceSourceState.GameData or ResourceSourceState.LoadedMod && TextureEditBlock(resource).Length == 0;

    /// <summary> Why a shared game texture such as white.tex can't be edited; empty for every other texture. </summary>
    public static string TextureEditBlock(ResourceView resource)
        => SharedTextures.EditBlock(resource.GamePath, resource.SourceState == ResourceSourceState.GameData);

    /// <summary> Draws the History section below the open sessions. </summary>
    public void AttachHistory(HistoryList history) => _history = history;

    /// <summary> The History section lists a save that can be undone. </summary>
    public bool HistoryHasRows => _history?.HasRows == true;

    /// <summary> The tab's label, with the open sessions, Painter jobs and unfinished animation edits. </summary>
    public string SessionsTabLabel(int unfinished)
    {
        var count = _textures.Sessions.Count + (_painter.Service?.Jobs.Count ?? 0) + unfinished;
        if (count != _sessionsTabCount)
        {
            _sessionsTabCount = count;
            _sessionsTabLabel = HistoryViews.TabLabel(count, 0);
        }
        return _sessionsTabLabel;
    }

    /// <summary> The texture session request for the row's texture, as the actor shows it. </summary>
    private static TextureEditRequest TextureRequest(ResourceView resource, ActorView actor)
        // Game Files rows have no actor; their new mod goes to the import object's collection.
        => new(resource.GamePath, resource.ActualPath,
            resource.SourceState == ResourceSourceState.GameData ? "" : resource.SourceModDirectory,
            resource.SourceModRootPath, resource.SourceRelativePath,
            actor.Entity?.ObjectIndex, actor.Entity?.Address.ToInt64() ?? 0,
            CollectionObjectIndex: actor.Entity is null && resource.SourceState == ResourceSourceState.GameData ? actor.ImportObjectIndex : null);

    /// <summary> Opens (or resumes) a texture edit session for the row's texture. </summary>
    public void StartTextureEdit(ResourceView resource, ActorView actor)
    {
        if (!IsTextureRow(resource) || !TextureEditAvailable(resource) || Busy.IsBusy)
            return;
        var request = TextureRequest(resource, actor);
        if (resource.SourceState == ResourceSourceState.GameData)
        {
            // Reopen existing vanilla work without asking for a second destination.
            var existing = _textures.FindReusable(request);
            if (existing is not null) TextureAction(() => _textures.OpenEditorAsync(existing.Id), fromRow: true);
            else
            {
                _newTexture = request;
                _newTextureInGame = null;
                _textureModName = UiText.Sanitize("Texture Edit " + Path.GetFileNameWithoutExtension(resource.GamePath));
            }
        }
        else TextureAction(async () => { await _textures.StartAsync(request).ConfigureAwait(false); }, fromRow: true);
    }

    /// <summary> The Texture Editor's open, which the brush, Edit here and Edit as a separate copy call once the session is ready. </summary>
    public void AttachTextureEditor(Action<Guid, TextureEditRequest, ActorView, ResourceView?> open) => _openTextureEditor = open;

    /// <summary> Opens (or resumes) the row's texture session in the Texture Editor, without the image editor. </summary>
    public void StartInGameEdit(ResourceView resource, ActorView actor)
    {
        if (!IsTextureRow(resource) || !TextureEditAvailable(resource) || Busy.IsBusy || _openTextureEditor is null)
            return;
        var request = TextureRequest(resource, actor);
        // Reopen existing vanilla work without asking for a second destination.
        if (resource.SourceState == ResourceSourceState.GameData && _textures.FindReusable(request) is null)
        {
            _newTexture = request;
            _newTextureImage = null;
            _newTextureInGame = (actor, resource);
            _textureModName = _textureModOffered = UiText.Sanitize("Texture Edit " + Path.GetFileNameWithoutExtension(resource.GamePath));
            return;
        }
        StartInGame(request, actor, resource);
    }

    // The name the in-game edit's "New texture mod" offered, which a tour may replace with its own.
    private string _textureModOffered = "";

    /// <summary> Edit here on a game texture waits in "New texture mod" for its new mod's name. </summary>
    public bool NamingInGameMod => _newTexture is not null && _newTextureInGame is not null;

    /// <summary> A tour's name for that new mod, put in while the field is empty or still holds the name offered. </summary>
    public void PrefillTourModName(string name)
    {
        if (NamingInGameMod)
            _textureModName = TourCatalog.Prefill(_textureModName, _textureModOffered, name);
    }

    /// <summary> Starts the session and opens it in the Texture Editor; the row gives the editor its material and model for the masks. </summary>
    private void StartInGame(TextureEditRequest request, ActorView actor, ResourceView row)
    {
        var open = _openTextureEditor;
        if (open is null)
            return;
        TextureAction(async () =>
        {
            var id = await _textures.StartAsync(request, launchEditor: false).ConfigureAwait(false);
            open(id, request, actor, row);
        }, fromRow: true);
    }

    /// <summary> Whether the Texture Editor has the row's texture session open, which keeps the session's own actions off. </summary>
    public bool InGameEditorOwns(ResourceView resource, ActorView actor)
        => IsTextureRow(resource) && _textures.FindReusable(TextureRequest(resource, actor)) is { } session && _textures.IsClaimed(session.Id);

    public bool InGameEditorOwns(TextureEditSession session) => _textures.IsClaimed(session.Id);

    /// <summary> Why the texture can't be edited as a copy for <paramref name="material"/>; null when it can. </summary>
    public static string? TextureCopyBlock(ResourceView texture, ResourceView? material)
    {
        if (texture.SourceState is not (ResourceSourceState.GameData or ResourceSourceState.LoadedMod))
            return "This texture has no known source.";
        if (material is null)
            return "No material is listed above this texture.";
        if (material.SourceState != ResourceSourceState.LoadedMod || material.SourceModDirectory.Length == 0 ||
            !material.SourceRelativePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            return "Its material comes from the game. Save the material into a mod first.";
        return null;
    }

    /// <summary>
    /// Opens (or resumes) a session for a copy of the texture that only <paramref name="material"/> uses; its first
    /// save writes the copy into the material's mod and points the material at it.
    /// </summary>
    public void StartTextureCopyEdit(ResourceView texture, ResourceView material, ActorView actor)
    {
        if (!IsTextureRow(texture) || TextureCopyBlock(texture, material) is not null || Busy.IsBusy)
            return;
        var request = TextureRequest(texture, actor) with
        {
            Copy = new TextureCopyMaterial(material.GamePath, material.SourceModDirectory, material.SourceModRootPath, material.SourceRelativePath),
        };
        // The copy opens in the Texture Editor, so a shared texture reaches it through a copy.
        if (_openTextureEditor is not null)
            StartInGame(request, actor, texture);
        else
            TextureAction(async () => { await _textures.StartAsync(request).ConfigureAwait(false); }, fromRow: true);
    }

    /// <summary> Whether the texture comes from another mod than its material, such as a MatCap library. </summary>
    public static bool FromOtherMod(ResourceView texture, ResourceView? material)
        => texture.SourceState == ResourceSourceState.LoadedMod && texture.SourceModDirectory.Length > 0 &&
           material is { SourceState: ResourceSourceState.LoadedMod, SourceModDirectory.Length: > 0 } &&
           !string.Equals(texture.SourceModDirectory, material.SourceModDirectory, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Copies a texture another mod provides into its material's mod and points the material at the copy,
    /// so that mod no longer needs the other one.
    /// </summary>
    public void DuplicateIntoSourceMod(ResourceView texture, ResourceView material, ActorView actor)
    {
        if (!FromOtherMod(texture, material))
            return;
        var name = Path.GetFileName(texture.GamePath);
        var mod = UiText.Safe(material.SourceLabel, material.SourceModDirectory);
        CopyForMaterial(texture, material, actor, $"{name} copied into {mod}.", $"Could not copy {name} into {mod}");
    }

    /// <summary>
    /// Gives <paramref name="material"/> its own copy of the texture, unchanged, in the material's mod; every other
    /// material that names the texture keeps the original.
    /// </summary>
    public void MakeUnique(ResourceView texture, ResourceView material, ActorView actor)
    {
        var name = Path.GetFileName(texture.GamePath);
        CopyForMaterial(texture, material, actor, $"{name} is now unique to {Path.GetFileName(material.GamePath)}.", $"Could not make {name} unique");
    }

    /// <summary> Writes the texture's copy for the material without opening a session, and reports it in the feed. </summary>
    private void CopyForMaterial(ResourceView texture, ResourceView material, ActorView actor, string done, string failed)
    {
        if (!IsTextureRow(texture) || TextureCopyBlock(texture, material) is not null || !Busy.TryEnter())
            return;
        var request = TextureRequest(texture, actor) with
        {
            Copy = new TextureCopyMaterial(material.GamePath, material.SourceModDirectory, material.SourceModRootPath, material.SourceRelativePath),
        };
        _ = Task.Run(async () =>
        {
            try
            {
                var refresh = await _textures.DuplicateIntoModAsync(request).ConfigureAwait(false);
                var attention = refresh.Contains("attention", StringComparison.Ordinal);
                _feed.SetStatus(attention ? $"{done} {refresh}" : done, attention ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not copy a texture for its material.");
                _feed.SetStatus($"{failed}: {error.Message}", FeedbackSeverity.Error);
            }
            finally { Busy.Exit(); }
        });
    }

    private static Vector4 SessionColour(SessionState state)
        => state switch
        {
            SessionState.Conflict => Theme.Conflict,
            SessionState.Paused or SessionState.Waiting => Theme.Paused,
            SessionState.NeedsMod => Theme.Info,
            _ => Theme.Watching,
        };

    private static string SessionLabel(SessionState state)
        => state switch
        {
            SessionState.Conflict => "Conflict",
            SessionState.Paused => "Paused",
            SessionState.Waiting => "Waiting",
            SessionState.NeedsMod => "Needs mod",
            _ => "Watching",
        };

    public void Draw()
    {
        ImGui.Spacing();
        Lu.HintWrapped("Save the TGA to update the texture in game. Save a copy with another name in the same folder to add it as a new option.");
        if (_textures.StartupError.Length > 0)
        {
            ImGui.Spacing();
            Lu.Banner("##texture-startup-error", LinkUi.Severity.Error, _textures.StartupError);
        }
        var sessions = _textures.Sessions;
        if (sessions.Count > 0 || _painter.Service?.Jobs.Count > 0)
        {
            ImGui.Spacing();
            using (ImRaii.Disabled(Busy.IsBusy || _painter.Busy.IsBusy))
                if (ImGui.Button("Clean up all sessions"))
                    _cleanUpTextures = true;
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Discard every texture session and Substance Painter project, deleting their working files. Mods and backups are kept.");
        }
        ImGui.Spacing();
        _painter.DrawJobs();

        if (sessions.Count == 0 && _history is null)
        {
            Lu.EmptyState(FontAwesomeIcon.Images, "No texture sessions",
                "Use the brush on a texture in On Screen or the Mod Browser. Set your editor in Settings first.");
            return;
        }

        var busy = Busy.IsBusy;
        using var scroll = ImRaii.Child("##texture-sessions", new Vector2(0, 0), false);
        if (!scroll.Success)
            return;
        if (sessions.Count > 0)
        {
            var top = ImGui.GetCursorScreenPos();
            var width = ImGui.GetContentRegionAvail().X;
            Lu.SectionHeader("Open sessions", sessions.Count == 1 ? "1 session" : $"{sessions.Count} sessions");
            foreach (var (group, members) in SessionViews.Group(sessions))
            {
                ImGui.TextColored(Theme.Hint, group);
                foreach (var session in members)
                    DrawSessionCard(session, busy);
                ImGui.Spacing();
            }
            // The tours point at the sessions together.
            TourTargets.MarkVisibleRect(TourTargetIds.HistorySessions, top, new Vector2(top.X + width, ImGui.GetCursorScreenPos().Y));
        }
        _history?.Draw();
    }

    private void DrawSessionCard(TextureEditSession s, bool busy)
    {
        using var id = ImRaii.PushId(s.Id.ToString("N"));
        var style = ImGui.GetStyle();
        // The estimate covers a row appearing this frame; the height measured last frame covers
        // fonts (mono paths, icon buttons) that run taller than the estimate assumes.
        var height = Math.Max(EstimateSessionCardHeight(s), _sessionCardHeights.GetValueOrDefault(s.Id));
        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, Theme.RowAlt);
        using var card = ImRaii.Child("##session-card", new Vector2(0, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!card.Success)
            return;

        var state = SessionViews.StateOf(s);
        DrawSessionThumbnail(s);
        ImGui.SameLine(0, Theme.Gap);
        using var details = ImRaii.Group();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Text, Path.GetFileName(s.GamePath));
        ImGui.SameLine(0, Theme.Gap);
        Lu.Badge(SessionLabel(state), SessionColour(state));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(s.Status);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, SessionViews.Caption(s));

        ImGui.TextColored(SessionColour(state), StatusStrip.FirstLine(s.Status));
        if (ImGui.IsItemHovered() && s.Status.Length > 0)
            ImGui.SetTooltip(s.Status);
        if (s.NeedsMod)
            ImGui.TextColored(Theme.Info, SessionViews.DestinationLine(s));
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Hint, "Destination");
            ImGui.SameLine(0, Theme.Gap);
            LocalWidgets.PathText(s.TargetFile, s.TargetFile);
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, "Working file");
        ImGui.SameLine(0, Theme.Gap);
        LocalWidgets.PathText(s.WorkingFile, s.WorkingFile);
        foreach (var variant in s.Variants)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Hint, "Variant");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Text, variant.Name);
            if (ImGui.IsItemHovered() && variant.Status.Length > 0)
                ImGui.SetTooltip(variant.Status);
            ImGui.SameLine(0, Theme.Gap);
            LocalWidgets.PathText(Path.GetFileName(variant.RelativePath), s.VariantTargetFile(variant));
        }
        if (s.LastSaved is { } saved)
            ImGui.TextColored(Theme.Muted, $"Last saved {saved.ToLocalTime():g}");

        // The Texture Editor owns the session while it is open there.
        var claimed = _textures.IsClaimed(s.Id);
        using (ImRaii.Disabled(busy))
        {
            if (Lu.IconButton("##open-editor", FontAwesomeIcon.Edit, claimed ? TextureEditService.ClaimedMessage : "Open the TGA in your editor", !claimed))
                TextureAction(() => _textures.OpenEditorAsync(s.Id));
            ImGui.SameLine();
            if (Lu.IconButton("##open-folder", FontAwesomeIcon.FolderOpen, "Open the session's working folder"))
                TextureAction(() => { _textures.OpenFolder(s.Id); return Task.CompletedTask; });
            ImGui.SameLine();
            var canPause = !s.Conflict && !string.IsNullOrEmpty(s.PixelHash);
            if (Lu.IconButton("##pause", s.Paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                    s.Paused ? "Resume watching for saves" : "Pause: saves are ignored until resumed", canPause))
                TextureAction(() => _textures.SetPausedAsync(s.Id, !s.Paused));
            ImGui.SameLine();
            // A conflict stops the session for good, unless it takes the mod's file as it is now.
            if (s.Conflict)
            {
                if (Lu.IconButton("##reconnect", FontAwesomeIcon.Link,
                        "Reconnect: keep this session and the mod's current file. Your next save overwrites it.",
                        !s.NeedsMod && !string.IsNullOrEmpty(s.PixelHash)))
                    TextureAction(() => _textures.ReconnectAsync(s.Id));
            }
            else if (Lu.IconButton("##retry", FontAwesomeIcon.Redo, "Retry the last save: resume, reload the mod and redraw", canPause))
                TextureAction(() => _textures.RetryAsync(s.Id));
            ImGui.SameLine();
            if (Lu.IconButton("##restore", FontAwesomeIcon.History,
                    claimed ? TextureEditService.ClaimedMessage : "Restore the original or a previous save, then pause. The working TGA is kept.",
                    !s.NeedsMod && !s.Conflict && !claimed))
            {
                _restoreChoices = (s.Id, RestoreChoices(s));
                ImGui.OpenPopup(RestorePopup);
            }
            ImGui.SameLine(0, Theme.Scaled(12));
            if (Lu.IconButton("##discard", FontAwesomeIcon.Trash, claimed ? TextureEditService.ClaimedMessage : "Discard the session's working files", !claimed))
                _discardTexture = s.Id;
        }
        DrawRestorePopup(s, busy);
        var contentBottom = Math.Max(ImGui.GetCursorPosY() - style.ItemSpacing.Y, style.WindowPadding.Y + Theme.ThumbSize);
        _sessionCardHeights[s.Id] = contentBottom + style.WindowPadding.Y;
    }

    /// <summary> What the restore picker offers: a label, the TEX file to preview, and the version (null for the original). </summary>
    private sealed record RestoreChoice(string Label, string File, TextureVersion? Version);

    /// <summary> The captured original, then the session's earlier saves whose backups are still kept, newest first. </summary>
    private static List<RestoreChoice> RestoreChoices(TextureEditSession s)
    {
        var choices = new List<RestoreChoice> { new("Original", Path.Combine(s.Directory, "original.tex"), null) };
        foreach (var version in s.Versions)
            if (File.Exists(version.Backup))
                choices.Add(new RestoreChoice(version.Saved is { } saved
                    ? $"Saved {saved.ToLocalTime():g}"
                    : $"Mod file before {version.Replaced.ToLocalTime():g}", version.Backup, version));
        return choices;
    }

    /// <summary> The restore button's picker; each choice shows its texture, larger on hover. </summary>
    private void DrawRestorePopup(TextureEditSession s, bool busy)
    {
        if (_restoreChoices is not { } open || open.Session != s.Id)
            return;
        using var popup = ImRaii.Popup(RestorePopup);
        if (!popup.Success)
        {
            _restoreChoices = null;
            return;
        }
        var choices = open.Choices;
        ImGui.TextColored(Theme.Muted, "Restore which version?");
        ImGui.Spacing();
        var thumb = new Vector2(Theme.Scaled(40));
        using var disabled = ImRaii.Disabled(busy);
        for (var i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            using var id = ImRaii.PushId(i);
            var entry = _previews.GetTexture(_previews.KeyFor(choice.File, false));
            LocalWidgets.PreviewImage(entry, thumb);
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.Selectable(choice.Label, false, ImGuiSelectableFlags.None, new Vector2(Theme.Scaled(220), thumb.Y)))
            {
                var version = choice.Version;
                _restoreChoices = null;
                ImGui.CloseCurrentPopup();
                TextureAction(() => _textures.RestoreVersionAsync(s.Id, version));
            }
            if (!ImGui.IsItemHovered())
                continue;
            using var tooltip = ImRaii.Tooltip();
            LocalWidgets.PreviewImage(entry, new Vector2(Theme.Scaled(256)));
            LocalWidgets.PreviewCaption(entry);
        }
    }

    /// <summary> Header, path rows and buttons sit at frame height; the status and last-saved lines are plain text. </summary>
    private static float EstimateSessionCardHeight(TextureEditSession s)
    {
        var framedRows = (s.NeedsMod ? 2 : 3) + s.Variants.Count;
        var textRows = (s.NeedsMod ? 2 : 1) + (s.LastSaved is null ? 0 : 1);
        var content = framedRows * ImGui.GetFrameHeightWithSpacing() + textRows * ImGui.GetTextLineHeightWithSpacing() + ImGui.GetFrameHeight();
        return Math.Max(Theme.ThumbSize, content) + ImGui.GetStyle().WindowPadding.Y * 2;
    }

    /// <summary> A session's committed texture (or the vanilla source before its first save). </summary>
    private void DrawSessionThumbnail(TextureEditSession session)
    {
        PreviewKey key;
        if (!session.NeedsMod && session.TargetFile.Length > 0 && Path.IsPathRooted(session.TargetFile))
            key = _previews.KeyFor(session.TargetFile, false);
        else
            key = _previews.KeyFor(UiText.Safe(session.ResolvedGamePath, session.GamePath), true);
        var entry = _previews.GetTexture(key);
        LocalWidgets.PreviewImage(entry, new Vector2(Theme.ThumbSize));
        if (!ImGui.IsItemHovered())
            return;
        using var tooltip = ImRaii.Tooltip();
        LocalWidgets.PreviewImage(entry, new Vector2(Theme.Scaled(256)));
        LocalWidgets.PreviewCaption(entry);
    }

    public void DrawDialogs()
    {
        if (_newTexture is not null && !ImGui.IsPopupOpen("New texture mod")) ImGui.OpenPopup("New texture mod");
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(640, 400));
        if (ImGui.BeginPopupModal("New texture mod", ImGuiWindowFlags.AlwaysAutoResize))
        {
            // A dropped image goes into the new mod straight away; an edit with its first save.
            var image = _newTextureImage;
            Lu.SectionHeader(image is null ? "Edit a vanilla texture" : "Replace a vanilla texture");
            Lu.HintWrapped(image is null
                ? "Your first save creates a new mod with this name and enables it in the actor's collection."
                : $"{Capitalized(image.Label)} goes into a new mod with this name, enabled in the actor's collection.");
            ImGui.Spacing();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##texture-mod-name", "Mod name", ref _textureModName, 120))
                _textureModName = PathRules.PlainDashes(_textureModName);
            TourTargets.Mark(TourTargetIds.TexNewModName);
            ImGui.Spacing();
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_textureModName)))
            {
                if (ImGui.Button(image is null ? "Open texture" : "Replace texture"))
                {
                    var request = _newTexture! with { NewModName = _textureModName.Trim() };
                    var inGame = _newTextureInGame;
                    _newTexture = null;
                    _newTextureImage = null;
                    _newTextureInGame = null;
                    ImGui.CloseCurrentPopup();
                    if (image is null && inGame is { } target)
                        StartInGame(request, target.Actor, target.Row);
                    else if (image is null)
                        TextureAction(async () => { await _textures.StartAsync(request).ConfigureAwait(false); }, fromRow: true);
                    else
                        RunTextureReplace(request, image);
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) { _newTexture = null; _newTextureImage = null; _newTextureInGame = null; ImGui.CloseCurrentPopup(); }
            ImGui.EndPopup();
        }
        if (_discardTexture.HasValue && !ImGui.IsPopupOpen("Discard texture session")) ImGui.OpenPopup("Discard texture session");
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(640, 400));
        if (ImGui.BeginPopupModal("Discard texture session", ImGuiWindowFlags.AlwaysAutoResize))
        {
            Lu.SectionHeader("Discard working files?");
            Lu.HintWrapped("Deletes the session's folder, including its TGA and any files you saved there. The mod and backups stay.");
            if (_discardTexture is { } linked && _painter.Service?.Jobs.FirstOrDefault(job => job.Targets.Any(target => target.SessionId == linked)) is { } project)
            {
                using var wrap = ImRaii.TextWrapPos(0f);
                ImGui.TextColored(Theme.Paused, $"Used by Substance Painter project {project.DisplayName}. It won't be able to send this texture afterwards.");
            }
            ImGui.Spacing();
            if (ImGui.Button("Delete working files"))
            {
                var id = _discardTexture!.Value;
                _discardTexture = null;
                ImGui.CloseCurrentPopup();
                TextureAction(() => _textures.DiscardAsync(id));
            }
            ImGui.SameLine();
            if (ImGui.Button("Keep session")) { _discardTexture = null; ImGui.CloseCurrentPopup(); }
            ImGui.EndPopup();
        }
        DrawCleanUpTexturesDialog();
        DrawResizeDialog();
    }

    /// <summary>
    /// The texture the resize dialog is open for, and its size once read off the file's header
    /// (<see cref="Width"/> is set last, so a non-zero one means both are there).
    /// </summary>
    private sealed class ResizeDialog(ResourceView node, ActorView actor, TextureImage source)
    {
        public ResourceView Node { get; } = node;
        public ActorView Actor { get; } = actor;
        public TextureImage Source { get; } = source;
        public volatile int Width;
        public volatile int Height;
        public volatile string Error = "";
        public int Side;
    }

    /// <summary> Why the row's texture can't be resized, or null when it can. </summary>
    public string? ResizeBlock(ResourceView node)
    {
        if (!TextureEditAvailable(node))
            return TextureEditBlock(node) is { Length: > 0 } blocked ? blocked : "This texture doesn't come from a writable mod.";
        return CopySource(node) is null ? "This texture has no file to read." : null;
    }

    /// <summary> Opens the resize dialog for the row's texture and reads its size in the background. </summary>
    public void OpenResize(ResourceView node, ActorView actor)
    {
        if (ResizeBlock(node) is not null || CopySource(node) is not { } source)
            return;
        var dialog = new ResizeDialog(node, actor, source);
        _resize = dialog;
        _ = Task.Run(() =>
        {
            try
            {
                var header = source.FromGame
                    ? _data.GetFile(source.Path)?.Data ?? throw new IOException($"Could not read {source.Name} from game data.")
                    : ReadHeader(source.Path);
                if (header.Length < 16) throw new InvalidDataException($"{source.Name} is not a texture.");
                dialog.Height = BitConverter.ToUInt16(header, 10);
                dialog.Width = BitConverter.ToUInt16(header, 8);
            }
            catch (Exception error)
            {
                _log.Warning(error, "Could not read a texture's size for resizing.");
                dialog.Error = $"Could not read {source.Name}: {error.Message}";
            }
        });

        static byte[] ReadHeader(string path)
        {
            using var file = File.OpenRead(path);
            var header = new byte[16];
            file.ReadExactly(header);
            return header;
        }
    }

    /// <summary> The size a preset gives the texture, keeping its shape; null when its sides don't divide evenly. </summary>
    private static (int Width, int Height)? ResizedTo(int width, int height, int side)
    {
        var longest = Math.Max(width, height);
        if ((long)width * side % longest != 0 || (long)height * side % longest != 0)
            return null;
        return ((int)((long)width * side / longest), (int)((long)height * side / longest));
    }

    private void DrawResizeDialog()
    {
        if (_resize is not null && !ImGui.IsPopupOpen(ResizeTextureDialog)) ImGui.OpenPopup(ResizeTextureDialog);
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(640, 500));
        if (!ImGui.BeginPopupModal(ResizeTextureDialog, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var dialog = _resize;
        if (dialog is null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        var name = Path.GetFileName(dialog.Node.GamePath);
        Lu.SectionHeader($"Resize {name}");
        int width = dialog.Width, height = dialog.Height;
        if (dialog.Error.Length > 0)
            Lu.HintWrapped(dialog.Error);
        else if (width == 0)
            Lu.HintWrapped("Reading texture size");
        else
        {
            Lu.HintWrapped($"Current size: {width} × {height}. You can undo this from the row's menu.");
            ImGui.Spacing();
            foreach (var side in ResizeSides)
            {
                var size = ResizedTo(width, height, side);
                var current = size == (width, height);
                var problem = size is { } s ? TextureFiles.SizeProblem(s.Width, s.Height) : "This size doesn't keep the texture's proportions.";
                using (ImRaii.Disabled(current || problem.Length > 0))
                    if (ImGui.RadioButton(size is { } shown ? current ? $"{shown.Width} × {shown.Height} (current)" : $"{shown.Width} × {shown.Height}" : $"{side}",
                            dialog.Side == side))
                        dialog.Side = side;
                if (problem.Length > 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(problem);
            }
        }
        ImGui.Spacing();
        var target = width > 0 && dialog.Side > 0 ? ResizedTo(width, height, dialog.Side) : null;
        using (ImRaii.Disabled(target is null || target == (width, height) || Busy.IsBusy))
        {
            if (ImGui.Button("Resize") && target is { } to)
            {
                _resize = null;
                ImGui.CloseCurrentPopup();
                var source = dialog.Source;
                var index = dialog.Node.TextureRole == TextureRole.Index;
                ReplaceTexture(dialog.Node, dialog.Actor, new TextureImage("", false, source.Name, $"a {to.Width} × {to.Height} version",
                    Apply: request => _textures.ResizeAsync(request, source.Name, ReadSource(source), to.Width, to.Height, index)));
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) { _resize = null; ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    /// <summary> The placeholder textures the row's slot can take, as the mod builder offers them. </summary>
    public static IReadOnlyList<DummyTextureLibrary.DummyOption> DummyOptions(ResourceView node)
        => DummyTextureLibrary.OptionsFor(node.TextureRole switch
        {
            TextureRole.Normal => Studio.Models.TextureType.Normal,
            TextureRole.Mask => Studio.Models.TextureType.Mask,
            TextureRole.Index => Studio.Models.TextureType.Index,
            _ => Studio.Models.TextureType.Diffuse,
        });

    /// <summary> Replaces the row's texture with a small square of the placeholder's colour. </summary>
    public void ReplaceWithDummy(ResourceView node, ActorView actor, DummyTextureLibrary.DummyOption option)
    {
        if (!IsTextureRow(node) || !TextureEditAvailable(node) || Busy.IsBusy)
            return;
        var label = $"a {option.Label.ToLowerInvariant()} dummy";
        ReplaceTexture(node, actor, new TextureImage("", false, label, label,
            Apply: request => _textures.ReplaceWithImageAsync(request, label, _ => Task.FromResult(Solid(option)))));
    }

    private static RgbaImage Solid(DummyTextureLibrary.DummyOption option)
    {
        var image = new RgbaImage(DummyTextureLibrary.Size, DummyTextureLibrary.Size);
        for (var i = 0; i < image.Pixels.Length; i += 4)
        {
            image.Pixels[i] = option.R;
            image.Pixels[i + 1] = option.G;
            image.Pixels[i + 2] = option.B;
            image.Pixels[i + 3] = option.A;
        }
        return image;
    }

    private static string Capitalized(string text)
        => text.Length > 0 && char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    private void DrawCleanUpTexturesDialog()
    {
        if (_cleanUpTextures && !ImGui.IsPopupOpen(CleanUpTexturesDialog)) ImGui.OpenPopup(CleanUpTexturesDialog);
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(640, 400));
        if (!ImGui.BeginPopupModal(CleanUpTexturesDialog, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var sessions = _textures.Sessions.Count;
        var projects = _painter.Service?.Jobs.Count ?? 0;
        Lu.SectionHeader("Discard all texture sessions?");
        var sessionText = sessions switch
        {
            0 => "",
            1 => "This discards the texture session and deletes its folder, including the TGA and any files saved there. ",
            _ => $"This discards all {sessions} texture sessions and deletes their folders, including the TGAs and any files saved there. ",
        };
        var projectText = projects switch
        {
            0 => "",
            1 => "The Substance Painter project is discarded too, so Painter can no longer send its textures. The saved Painter file stays. ",
            _ => $"The {projects} Substance Painter projects are discarded too, so Painter can no longer send their textures. The saved Painter files stay. ",
        };
        Lu.HintWrapped(sessionText + projectText + "The mods and their backups are kept.");
        ImGui.Spacing();
        if (ImGui.Button("Delete all working files"))
        {
            _cleanUpTextures = false;
            ImGui.CloseCurrentPopup();
            CleanUpTextureSessions();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep sessions")) { _cleanUpTextures = false; ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    /// <summary> Discards every Painter project, then every texture session left, and reports any that stay. </summary>
    private void CleanUpTextureSessions()
    {
        if (!Busy.TryEnter()) return;
        // A Painter project being created would link sessions this is about to remove.
        if (!_painter.Busy.TryEnter())
        {
            Busy.Exit();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var before = _textures.Sessions.Select(s => s.Id).ToList();
                var projects = 0;
                if (_painter.Service is { } painter)
                    foreach (var job in painter.Jobs.ToList())
                    {
                        try
                        {
                            await painter.DiscardAsync(job.Id).ConfigureAwait(false);
                            projects++;
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            _log.Warning(error, "Could not discard a Painter project while cleaning up texture sessions.");
                        }
                    }
                var kept = await _textures.DiscardAllAsync().ConfigureAwait(false);
                var discarded = before.Count(id => _textures.Sessions.All(s => s.Id != id));
                var parts = new List<string>();
                if (discarded > 0 || projects == 0)
                    parts.Add(discarded == 1 ? "1 texture session" : $"{discarded} texture sessions");
                if (projects > 0)
                    parts.Add(projects == 1 ? "1 Substance Painter project" : $"{projects} Substance Painter projects");
                var text = $"Discarded {string.Join(" and ", parts)}.";
                if (kept.Count == 0)
                    _feed.SetTextureStatus(text, FeedbackSeverity.Success);
                else
                    _feed.SetTextureStatus($"{text} {kept.Count} could not be removed; close their files and try again. {string.Join(" ", kept.Take(3))}",
                        FeedbackSeverity.Warning);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error) { _log.Warning(error, "Could not clean up texture sessions."); _feed.SetTextureStatus(error.Message, FeedbackSeverity.Error); }
            finally
            {
                _painter.Busy.Exit();
                Busy.Exit();
            }
        });
    }

    /// <summary>
    /// What replaces a texture: an image file dropped from Explorer, or the texture of another row copied
    /// onto it. <paramref name="Path"/> is a file on disk, or a game path when <paramref name="FromGame"/>.
    /// <paramref name="Name"/> is its file name and <paramref name="Label"/> how the status names it.
    /// <paramref name="Row"/> is the row it was dragged from, if any. <paramref name="Apply"/> makes the image
    /// itself instead of reading a file: a resize or a dummy from the row's menu.
    /// </summary>
    private sealed record TextureImage(string Path, bool FromGame, string Name, string Label, ResourceView? Row = null,
        Func<TextureEditRequest, Task<ExternalTextureResult>>? Apply = null)
    {
        public static TextureImage File(string path)
            => new(path, false, System.IO.Path.GetFileName(path), System.IO.Path.GetFileName(path));
    }

    /// <summary> The row's texture as something to copy onto another row, or null when it has no file to read. </summary>
    private static TextureImage? CopySource(ResourceView node)
    {
        if (!IsTextureRow(node))
            return null;
        var path = node.ActualPath.Length > 0 ? node.ActualPath : node.GamePath;
        var name = Path.GetFileName(path);
        if (node.SourceState == ResourceSourceState.GameData && !Path.IsPathRooted(path))
            return new TextureImage(path, true, name, $"the game's {name}", node);
        if (node.SourceState is ResourceSourceState.LoadedMod or ResourceSourceState.ExternalResolvedFile && Path.IsPathRooted(path))
            return new TextureImage(path, false, name, node.SourceModName.Length > 0 ? $"{name} from {node.SourceModName}" : name, node);
        return null;
    }

    /// <summary>
    /// Lets the row's texture be dragged onto another texture row, which takes a copy of it. Called right
    /// after the row's selectable, which the drag starts from.
    /// </summary>
    public void DrawTextureSource(ResourceView node)
    {
        // Built only while the row is held, so idle frames allocate nothing.
        if (!ImGui.IsItemActive() || CopySource(node) is not { } source)
            return;
        FileDrop.Source(DroppedPaths.Empty with { Origin = source }, source.Label, "Hold over another texture row to copy it there.");
    }

    /// <summary>
    /// Makes the row a drop target for an image, or another row's texture, that replaces its texture. The
    /// drag has to rest on the row for <see cref="TextureDropHold"/> first, so an image carried across the
    /// list can't land on the wrong texture. Called in the actions cell before its buttons; the cursor is
    /// left where it was.
    /// </summary>
    public void DrawTextureDrop(ActorView actor, ResourceView node, float rowLeft)
    {
        if (FileDrop.Dragged is not { } dragging)
            return;
        // The row a texture is dragged from isn't a target for it.
        if (dragging.Origin is TextureImage { Row: { } from } && ReferenceEquals(from, node))
            return;
        var start = ImGui.GetCursorScreenPos();
        // The row from its first cell to this one, within the visible part of the list. The cells'
        // padding stays out, so the target never makes the row taller.
        var windowMin = ImGui.GetWindowPos();
        var min = Vector2.Max(new Vector2(rowLeft, start.Y), windowMin);
        var max = Vector2.Min(new Vector2(start.X + ImGui.GetContentRegionAvail().X, start.Y + ImGui.GetFrameHeight()), windowMin + ImGui.GetWindowSize());
        if (max.X <= min.X || max.Y <= min.Y)
            return;
        // The table clips each cell to its column; the target spans them all.
        ImGui.PushClipRect(min, max, false);
        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(max - min);
        var name = Path.GetFileName(node.GamePath);
        var outcome = FileDrop.HeldTarget("##texture-drop", TextureDropHold, paths => TextureDropBlock(node, paths),
            (paths, ready) => (paths.Origin as TextureImage)?.Label is { } copy
                ? ready ? $"Let go to copy {copy} onto {name}" : $"Hold here to copy {copy} onto {name}"
                : ready ? $"Let go to replace {name} with {paths.Describe()}" : $"Hold here to replace {name}", out var dropped);
        ImGui.PopClipRect();
        ImGui.SetCursorScreenPos(start);
        if (outcome == HeldDrop.Dropped)
            ReplaceTexture(node, actor, dropped.Origin as TextureImage ?? TextureImage.File(dropped.Files[0]));
        else if (outcome == HeldDrop.TooSoon)
            _feed.SetStatus(dragging.Origin is TextureImage
                ? "Hold the texture on the other row until it lights up, then let go."
                : "Hold the image on the texture until its row lights up, then let go.", FeedbackSeverity.Warning);
    }

    /// <summary> Why the dragged files, or the dragged row's texture, can't replace the row's texture, or null when they can. </summary>
    private string? TextureDropBlock(ResourceView node, DroppedPaths paths)
    {
        if (paths.Origin is TextureImage copy)
        {
            if (string.Equals(copy.Path, node.ActualPath.Length > 0 ? node.ActualPath : node.GamePath, StringComparison.OrdinalIgnoreCase))
                return $"This row already uses {copy.Name}.";
        }
        else if (paths.Files.Count != 1 || paths.Folders.Count != 0)
            return "Drop a single image file.";
        else if (!FileDrop.IsImage(paths.Files[0]))
            return $"{Path.GetFileName(paths.Files[0])} is not a PNG, JPEG, TGA, DDS or .tex image.";
        if (!TextureEditAvailable(node))
            return TextureEditBlock(node) is { Length: > 0 } blocked ? blocked : "This texture doesn't come from a writable mod.";
        return Busy.IsBusy ? "Another texture change is still running." : null;
    }

    /// <summary>
    /// Replaces the row's texture with a dropped image or another row's texture. A vanilla texture first
    /// asks for the new mod's name, as editing it does.
    /// </summary>
    private void ReplaceTexture(ResourceView resource, ActorView actor, TextureImage image)
    {
        var request = TextureRequest(resource, actor);
        if (resource.SourceState == ResourceSourceState.GameData && _textures.FindReusable(request) is null)
        {
            _newTexture = request;
            _newTextureImage = image;
            _newTextureInGame = null;
            _textureModName = UiText.Sanitize("Texture Edit " + Path.GetFileNameWithoutExtension(resource.GamePath));
            return;
        }
        RunTextureReplace(request, image);
    }

    private void RunTextureReplace(TextureEditRequest request, TextureImage image)
    {
        if (!Busy.TryEnter()) return;
        var texture = Path.GetFileName(request.GamePath);
        var file = image.Label;
        _feed.SetStatus($"Replacing {texture} with {file}", FeedbackSeverity.Info);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = image.Apply is { } apply ? await apply(request).ConfigureAwait(false)
                    : image.FromGame ? await _textures.ReplaceAsync(request, image.Name, ReadSource(image)).ConfigureAwait(false)
                    : await _textures.ReplaceAsync(request, image.Path).ConfigureAwait(false);
                // The session's status after the drop says whether the reload and redraw went through.
                var refresh = _textures.Sessions.FirstOrDefault(s => s.Id == result.SessionId)?.Status ?? "";
                if (result.Outcome == ExternalTextureOutcome.Applied && refresh.Contains("attention", StringComparison.Ordinal))
                    _feed.SetStatus($"Replaced {texture} with {file}, but {refresh}", FeedbackSeverity.Warning);
                else if (result.Outcome == ExternalTextureOutcome.Applied)
                    _feed.SetStatus($"Replaced {texture} with {file}. You can undo this from the row's menu.", FeedbackSeverity.Success);
                else if (result.Outcome == ExternalTextureOutcome.Unchanged)
                    _feed.SetStatus($"{Capitalized(file)} is the same as {texture}, so nothing changed.", FeedbackSeverity.Info);
                else
                    _feed.SetStatus($"Could not replace {texture}: {result.Message}", FeedbackSeverity.Error);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not replace a texture with a dropped image.");
                _feed.SetStatus($"Could not replace {texture}: {error.Message}", FeedbackSeverity.Error);
            }
            finally { Busy.Exit(); }
        });
    }

    /// <summary> Reads a copied texture's bytes: from the game's data, or its file on disk. </summary>
    private Func<CancellationToken, Task<byte[]>> ReadSource(TextureImage image)
        => image.FromGame
            ? _ => Task.Run(() => _data.GetFile(image.Path)?.Data ?? throw new IOException($"Could not read {image.Name} from game data."))
            : token => File.ReadAllBytesAsync(image.Path, token);

    /// <summary> The session holding an image dropped on the row's texture, while the drop can still be undone. </summary>
    public TextureEditSession? UndoableReplace(ResourceView resource, ActorView actor)
        => IsTextureRow(resource) ? _textures.FindUndoableReplace(TextureRequest(resource, actor)) : null;

    /// <summary> The window that draws Undo replace's questions when it goes through the save history. </summary>
    public const string ReplacePromptId = "texture-replace-undo";

    /// <summary> Undo replace goes through the save history when <paramref name="log"/> lists the session's drop. </summary>
    public void AttachReplaceHistory(Services.History.HistoryLog log, Services.History.HistoryUndoFlow flow)
        => _replaceUndo = new HistoryButton(log, () => flow, ReplacePromptId, ReplaceUndoEnded);

    /// <summary> Every frame, after the main window drew the undo's questions. </summary>
    public void PollHistory() => _replaceUndo?.Poll();

    /// <summary> Another undo of the save history is running, so Undo replace is greyed out. </summary>
    public bool OtherUndoRunning => _replaceUndo?.OtherRunning == true;

    /// <summary>
    /// Undo replace through the save history, when it lists the session with a drop as its last save (true): its questions first, then the
    /// row back to before that save, the tab busy while it runs as for its own undo.
    /// </summary>
    private bool UndoReplaceThroughHistory(TextureEditSession session)
    {
        if (_replaceUndo is not { } history ||
            history.Find(entries => HistoryViews.ForSession(entries, session.Id) is { State: Services.History.HistoryState.Done } row ? row : null) is not { } entry)
            return false;
        // Only a drop that is still the row's last save: anything else is the session's own undo.
        var save = entry.Saves.Count - 1;
        if (save < 0 || !entry.Saves[save].Replaced)
            return false;
        // Busy: nothing, as the own undo does then.
        if (Busy.IsBusy)
            return true;
        _replaceAsked = (Path.GetFileName(session.GamePath), session.Replacement?.File, session.Id);
        history.Start(entry, save, () =>
        {
            if (!Busy.TryEnter())
                throw new InvalidOperationException("Another texture change is running.");
            _replaceHeld = true;
        });
        return true;
    }

    private void ReplaceUndoEnded(Services.History.HistoryEntry entry, Services.History.HistoryRunResult? result, string? refused)
    {
        if (_replaceHeld)
        {
            _replaceHeld = false;
            Busy.Exit();
        }
        if (_replaceAsked is not { } asked)
            return;
        _replaceAsked = null;
        var why = refused ?? (result?.Stopped is { } stopped && stopped != "Cancelled" ? stopped : null);
        if (result is { Stopped: null })
        {
            var status = _textures.Sessions.FirstOrDefault(s => s.Id == asked.Session)?.Status ?? "";
            var attention = status.Contains("attention", StringComparison.Ordinal);
            _feed.SetStatus(attention ? $"Restored {asked.Texture}, but {status}" : $"Restored {asked.Texture} to before it was replaced with {asked.File}.",
                attention ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
        }
        else if (why is not null)
            _feed.SetStatus($"Could not undo replacing {asked.Texture}: {why}", FeedbackSeverity.Error);
    }

    /// <summary> Puts back the texture an image was dropped on. </summary>
    public void UndoTextureReplace(TextureEditSession session)
    {
        if (_textures.IsClaimed(session.Id) || UndoReplaceThroughHistory(session) || !Busy.TryEnter()) return;
        var texture = Path.GetFileName(session.GamePath);
        _ = Task.Run(async () =>
        {
            try
            {
                await _textures.UndoReplaceAsync(session.Id).ConfigureAwait(false);
                var status = _textures.Sessions.FirstOrDefault(s => s.Id == session.Id)?.Status ?? "";
                _feed.SetStatus(status.Contains("attention", StringComparison.Ordinal)
                    ? $"Restored {texture}, but {status}"
                    : $"Restored {texture} to before it was replaced with {session.Replacement?.File}.",
                    status.Contains("attention", StringComparison.Ordinal) ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Warning(error, "Could not undo a texture replacement.");
                _feed.SetStatus($"Could not undo replacing {texture}: {error.Message}", FeedbackSeverity.Error);
            }
            finally { Busy.Exit(); }
        });
    }

    /// <param name="fromRow">Started from a row outside this tab, whose tab shows the other status line.</param>
    private void TextureAction(Func<Task> action, bool fromRow = false)
    {
        if (!Busy.TryEnter()) return;
        Action<string, FeedbackSeverity> report = fromRow ? _feed.SetStatus : _feed.SetTextureStatus;
        _ = Task.Run(async () =>
        {
            try { await action().ConfigureAwait(false); report("Texture session updated.", FeedbackSeverity.Success); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error) { _log.Warning(error, "Texture session action failed."); report(error.Message, FeedbackSeverity.Error); }
            finally { Busy.Exit(); }
        });
    }
}
