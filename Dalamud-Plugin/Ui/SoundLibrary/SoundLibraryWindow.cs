using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.History;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.SoundLibrary;

/// <summary>
/// The Sound library window, opened from Settings > Libraries: one registered library's sound files, grouped by folder, new sounds
/// added by button or by dropping files, and each sound edited with the Timeline's own Sound file controls (<see cref="SoundFilePanel"/>).
/// Changes wait in <see cref="SoundLibraryEdits"/>, with their own undo, until one Save writes them all and adds a Save history entry.
/// The window draws on the framework thread; reads, conversions and the save run on workers and are polled here, and input waits while
/// a save runs. Every read, a Revert and a library switch bump <see cref="generation"/>, so nothing older lands after them.
/// </summary>
internal sealed class SoundLibraryWindow : LinkUi.ToolWindow, IDisposable
{
    private const string WindowId = "###InstantEditSoundLibrary";
    private const string QuestionPopup = "Save to library##sound-library-question";
    private const string DiscardPopup = "Discard changes##sound-library-discard";

    private readonly Configuration config;
    private readonly AnimationEditService? animations;
    private readonly IDataManager data;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ShortcutKeys keys;
    private readonly HistoryLog history;
    private readonly ModBackupStore backups;
    private readonly Func<string> cacheRoot;
    private readonly Func<string, string?> reload;
    private readonly SoundLibraryImport import;
    private readonly SoundFilePanel panel;
    private readonly SoundLibraryShown shownSounds = new();
    private readonly LibraryHost host;
    private readonly SoundLinkPopup linkPopup = new();

    // The library: its folder in Penumbra's mods, its files and pending changes, and each file's facts for the list, read on a worker.
    private sealed record Loaded(int Generation, SoundLibraryContents Contents, ImmutableDictionary<string, SoundFileFacts?> Facts);
    private string? directory;
    private SoundLibraryEdits? edits;
    private ImmutableDictionary<string, SoundFileFacts?> facts = ImmutableDictionary<string, SoundFileFacts?>.Empty;
    private int generation;
    private Task<Loaded>? reading;
    private string? readError;
    // Set on Penumbra's thread when a mod was added, deleted or moved, or after a History undo of the library shown: the library is read
    // again once nothing is pending.
    private volatile bool modsChanged;
    // Each listed file's bytes, read on a worker by game path; a new sound's facts by its bytes.
    private readonly Dictionary<string, Task<byte[]>> originals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<byte[], SoundFileFacts?> addedFacts = new(ReferenceEqualityComparer.Instance);
    private (SoundLibraryEdits Edits, int Revision, int Shown, string Filter, ImmutableDictionary<string, SoundFileFacts?> Facts, ImmutableArray<SoundLibraryGroup> Groups)? listed;

    private string filter = string.Empty;
    private string? selected;
    private int selectedSound;
    private string pathText = string.Empty;
    private string? pathFor;
    private string? pathError;

    // New sounds converting, by the path StartAdd gave them; files picked to go into a sound's set, each pick converted one file at a time
    // and placed in the order picked.
    private readonly List<(int Generation, string GamePath, Task<TimelineImport> Task)> adds = [];
    private readonly List<SoundPlaceBatch> placing = [];
    private CancellationTokenSource cancel = new();

    // A sound from a link for a sound's set: where it goes, the running import, its cancel and phase (written on the import's task).
    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
    private (TimelineSoundKey Key, string? ReplaceId, int Generation)? linkTarget;
    private Task<TimelineImport>? linkTask;
    private CancellationTokenSource? linkCancel;
    private volatile string? linkPhase;
    private volatile string? linkFileName;

    // The save: its plan on a worker, the question before it writes over or removes files, the write, and the read after it.
    private Task<SoundLibraryPlan>? planning;
    private SoundLibraryPlan? asking;
    private bool openQuestion;
    private Task<(SoundLibraryResult Result, string? Reloaded)>? writing;
    private ImmutableArray<string> saveRefusals = [];
    private int refusalsRevision = -1;
    private string message = string.Empty;
    private Vector4 messageColour;

    // A control's changes until no control is active make one undo step.
    private bool grouping;
    // What a "Discard changes" answer does next.
    private Action? afterDiscard;
    private bool openDiscard;

    internal SoundLibraryWindow(Configuration config, AnimationEditService? animations, IDataManager data, IFramework framework, IKeyState keyState,
        IPluginLog log, GameSoundPlayer? player, MediaTools? tools, HistoryLog history, ModBackupStore backups, Func<string> cacheRoot,
        Func<string, string?> reload)
        : base("Sound library" + WindowId)
    {
        this.config = config;
        this.animations = animations;
        this.data = data;
        this.framework = framework;
        this.log = log;
        this.history = history;
        this.backups = backups;
        this.cacheRoot = cacheRoot;
        this.reload = reload;
        keys = new ShortcutKeys(keyState, framework);
        import = new SoundLibraryImport(data, log, tools);
        panel = new SoundFilePanel(player);
        host = new LibraryHost(this);
        Size = new Vector2(860, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(620, 360), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    /// <summary>A save, its question or the read after it is running: input waits.</summary>
    private bool Busy => planning != null || asking != null || writing != null;

    /// <summary>Input waits for a save or a read, whose result replaces the pending changes.</summary>
    private bool Holding => Busy || reading != null;

    /// <summary>The name of a sound still being added to a sound's set (from a file or a link) for the library shown; null when none is.</summary>
    private string? PlacingName
    {
        get
        {
            if (placing.FirstOrDefault(next => next.Generation == generation && next.Name != null) is { Name: { } file })
                return Path.GetFileNameWithoutExtension(file);
            if (linkTask != null && linkTarget is { } target && target.Generation == generation)
                return linkFileName is { } name ? Path.GetFileNameWithoutExtension(name) : "the sound";
            return null;
        }
    }

    /// <summary>Something a close or a library switch would lose: a pending change, or a sound still being added to a set.</summary>
    private bool Unsaved => edits is { Dirty: true } || PlacingName != null;

    /// <summary>Opens the window on the library in <paramref name="modDirectory"/>; another one with pending changes asks first.</summary>
    public void Open(string modDirectory)
    {
        IsOpen = true;
        BringToFront();
        if (string.Equals(directory, modDirectory, StringComparison.OrdinalIgnoreCase))
        {
            if (edits == null && reading == null)
                StartRead();
            return;
        }
        Ask(() => Switch(modDirectory));
    }

    /// <summary>Penumbra added, deleted or moved a mod (on its thread): the library is read again once nothing is pending.</summary>
    internal void ModsChanged() => modsChanged = true;

    /// <summary>A History undo of the library in <paramref name="modDirectory"/> ended (on any thread): the library shown is read again once nothing is pending.</summary>
    internal void HistoryUndone(string modDirectory)
    {
        if (string.Equals(directory, modDirectory, StringComparison.OrdinalIgnoreCase))
            modsChanged = true;
    }

    /// <summary>
    /// Why a History undo of the library in <paramref name="modDirectory"/> must wait: the window saves it (a plan or write still running,
    /// or its question open; one that ended counts as done before the window, maybe collapsed, polls it). Null when it doesn't. Framework thread.
    /// </summary>
    internal string? HistoryUndoBlock(string modDirectory) =>
        (planning is { IsCompleted: false } || asking != null || writing is { IsCompleted: false }) &&
        string.Equals(directory, modDirectory, StringComparison.OrdinalIgnoreCase) ? SoundLibraryViews.SavingBlock : null;

    public void DrawFileDialog() => import.DrawFileDialog();

    /// <summary>Closing with pending changes asks first; a save on its way finishes before the window can close.</summary>
    public override void PreOpenCheck()
    {
        if (IsOpen)
            return;
        if (Busy)
        {
            IsOpen = true;
            Say(Theme.Warning, "Wait for the save to finish.");
            return;
        }
        if (Unsaved)
        {
            IsOpen = true;
            Ask(() =>
            {
                Reset();
                IsOpen = false;
            });
        }
    }

    public override void OnClose()
    {
        if (!Busy)
            Reset();
    }

    public void Dispose()
    {
        cancel.Cancel();
        linkCancel?.Cancel();
        keys.Dispose();
    }

    /// <summary>Runs <paramref name="next"/> now, or after "Discard changes" when something is pending; refused while a save runs.</summary>
    private void Ask(Action next)
    {
        if (Busy)
        {
            Say(Theme.Warning, "Wait for the save to finish.");
            return;
        }
        if (Unsaved)
        {
            afterDiscard = next;
            openDiscard = true;
            return;
        }
        next();
    }

    private void Switch(string modDirectory)
    {
        Reset();
        directory = modDirectory;
        StartRead();
    }

    /// <summary>Forgets the library shown: its changes, reads, conversions and selection.</summary>
    private void Reset()
    {
        generation++;
        CloseGroup();
        edits = null;
        reading = null;
        readError = null;
        facts = ImmutableDictionary<string, SoundFileFacts?>.Empty;
        originals.Clear();
        addedFacts.Clear();
        listed = null;
        shownSounds.Forget();
        panel.Forget();
        selected = null;
        selectedSound = 0;
        pathFor = null;
        pathError = null;
        adds.Clear();
        placing.Clear();
        DropLink();
        cancel.Cancel();
        cancel.Dispose();
        cancel = new CancellationTokenSource();
        saveRefusals = [];
        message = string.Empty;
    }

    /// <summary>Reads the library on a worker: its mod folder from Penumbra, its files, and what each file holds.</summary>
    private void StartRead()
    {
        if (directory is not { } dir)
            return;
        generation++;
        adds.Clear();
        placing.Clear();
        DropLink();
        readError = null;
        var gen = generation;
        var stored = config.SoundEffectLibraries.FirstOrDefault(setting => string.Equals(setting.ModDirectory, dir, StringComparison.OrdinalIgnoreCase))?.Name;
        if (animations is not { } service)
        {
            reading = Task.FromResult(new Loaded(gen, new SoundLibraryContents(dir, TimelineLibraries.DisplayName(null, stored, dir), string.Empty, [],
                "Animation editing is unavailable."), ImmutableDictionary<string, SoundFileFacts?>.Empty));
            return;
        }
        var asked = service.InstalledModsAsync();
        reading = Task.Run(async () =>
        {
            var mods = await asked.ConfigureAwait(false);
            var mod = mods.FirstOrDefault(found => string.Equals(found.Directory, dir, StringComparison.OrdinalIgnoreCase));
            var contents = SoundLibraryRead.Read(dir, TimelineLibraries.DisplayName(mod.Name, stored, dir), mod.Root ?? string.Empty);
            var known = ImmutableDictionary.CreateBuilder<string, SoundFileFacts?>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in contents.Files)
            {
                try { known[file.GamePath] = SoundLibraryViews.Facts(ScdModel.Read(File.ReadAllBytes(file.FullPath))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    known[file.GamePath] = null;
                }
            }
            return new Loaded(gen, contents, known.ToImmutable());
        });
    }

    private void PollRead()
    {
        if (reading is not { IsCompleted: true } done)
            return;
        reading = null;
        if (!done.IsCompletedSuccessfully)
        {
            readError = $"Couldn't read the library. {TimelineSession.ErrorText(done.Exception)}";
            return;
        }
        var loaded = done.Result;
        if (loaded.Generation != generation)
            return;
        facts = loaded.Facts;
        originals.Clear();
        addedFacts.Clear();
        shownSounds.Forget();
        listed = null;
        pathFor = null;
        if (edits == null)
            edits = new SoundLibraryEdits(loaded.Contents, GameHas, ReadBytes);
        else
            edits.Revert(loaded.Contents);
        WindowName = $"Sound library: {loaded.Contents.Name}{WindowId}";
    }

    /// <summary>A file's bytes as the window read them on a worker, for the pending changes; null while they are read.</summary>
    private byte[]? ReadBytes(SoundLibraryFile file) =>
        originals.TryGetValue(file.GamePath, out var read) && read.IsCompletedSuccessfully ? read.Result : null;

    private bool GameHas(string gamePath)
    {
        try { return data.FileExists(gamePath); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    protected override void DrawContent()
    {
        FileDrop.BeginExternalSource();
        PollRead();
        PollPlan();
        PollWrite();
        if (!Holding)
        {
            PollAdds();
            PollPlacing();
            PollLink();
        }
        // A read would drop a sound still being added to a set: it waits for that too.
        if (modsChanged && !Holding && !Unsaved)
        {
            modsChanged = false;
            if (edits != null)
                StartRead();
        }
        if (grouping && !ImGui.IsAnyItemActive())
            CloseGroup();

        DrawTopBar();
        if (edits is not { } pending)
        {
            if (readError != null)
                Lu.Banner("##sound-library-read", LinkUi.Severity.Error, readError);
            else if (directory == null)
                Lu.EmptyState(FontAwesomeIcon.Music, "No library open", "Open one from Settings > Cache > Libraries.");
            else
                Lu.EmptyState(FontAwesomeIcon.Music, "Loading library");
            DrawPopups();
            return;
        }
        var banners = SoundLibraryViews.Banners(pending, refusalsRevision == pending.Revision ? saveRefusals : []);
        foreach (var (banner, index) in banners.Select((banner, index) => (banner, index)))
            Lu.Banner($"##sound-library-banner{index}", LinkUi.Severity.Warning, banner);
        if (readError != null)
            Lu.Banner("##sound-library-read", LinkUi.Severity.Error, readError);

        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2 + (message.Length > 0 ? ImGui.GetTextLineHeightWithSpacing() : 0);
        var height = Math.Max(1, ImGui.GetContentRegionAvail().Y - footer - ImGui.GetTextLineHeightWithSpacing());
        using (ImRaii.Disabled(Holding))
        {
            DrawList(pending, new Vector2(Theme.Scaled(280), height));
            ImGui.SameLine(0, Theme.Gap);
            using (var editor = ImRaii.Child("##sound-library-editor", new Vector2(0, height + ImGui.GetTextLineHeightWithSpacing()), false))
            {
                if (editor.Success)
                    DrawEditor(pending);
            }
        }
        ImGui.Separator();
        DrawFooter(pending, banners);
        Shortcuts(pending);
        DrawPopups();
    }

    private void DrawTopBar()
    {
        var rows = config.SoundEffectLibraries.Where(setting => setting.Sounds).ToList();
        var current = rows.FirstOrDefault(setting => string.Equals(setting.ModDirectory, directory, StringComparison.OrdinalIgnoreCase));
        var label = edits?.Contents.Name ?? (directory == null ? "Choose a library" : TimelineLibraries.DisplayName(null, current?.Name, directory));
        ImGui.SetNextItemWidth(Theme.Scaled(240));
        using (var combo = ImRaii.Combo("##sound-library-pick", label))
        {
            if (combo.Success)
            {
                foreach (var row in rows)
                {
                    var same = string.Equals(row.ModDirectory, directory, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(TimelineLibraries.DisplayName(null, row.Name, row.ModDirectory), same) && !same)
                    {
                        var next = row.ModDirectory;
                        Ask(() => Switch(next));
                    }
                }
            }
            else if (LinkUi.ComboWheel.Scroll(rows.Select(row => row.ModDirectory).ToList(), current?.ModDirectory ?? string.Empty, out var picked) &&
                     !string.Equals(picked, directory, StringComparison.OrdinalIgnoreCase))
                Ask(() => Switch(picked));
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Libraries with Sounds ticked in Settings.");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(180));
        ImGui.InputTextWithHint("##sound-library-filter", "Filter", ref filter, 128);
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(edits == null || Holding))
        {
            if (ImGui.Button("Add sounds"))
                import.Choose(true, StartAdds);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Adds audio or video files as new sounds.");
    }

    // ---- The list ----

    private void DrawList(SoundLibraryEdits pending, Vector2 size)
    {
        using (ImRaii.Group())
        {
            using (var child = ImRaii.Child("##sound-library-list", size, true))
            {
                if (child.Success)
                {
                    var groups = Groups(pending);
                    foreach (var group in groups)
                    {
                        using var id = ImRaii.PushId(group.Folder);
                        if (group.Folder.Length > 0)
                            ImGui.TextColored(Theme.Muted, group.Folder);
                        foreach (var row in group.Rows)
                            DrawRow(pending, row);
                        ImGui.Spacing();
                    }
                    if (groups.IsEmpty)
                        Lu.Hint(filter.Trim().Length > 0 ? "No sounds match." : "No sounds yet.");
                }
            }
            if (FileDrop.Target(SoundLibraryImport.RejectDrop, out var dropped) && !Holding)
                StartAdds(dropped.Files);
            Lu.Hint(SoundLibraryViews.DropHint);
        }
    }

    private ImmutableArray<SoundLibraryGroup> Groups(SoundLibraryEdits pending)
    {
        // The editor makes its sound after the list is drawn: a sound made again is listed the next frame.
        if (listed is { } kept && ReferenceEquals(kept.Edits, pending) && kept.Revision == pending.Revision && kept.Shown == shownSounds.Version &&
            kept.Filter == filter && ReferenceEquals(kept.Facts, facts))
            return kept.Groups;
        var groups = SoundLibraryViews.Groups(pending, FactsOf, filter);
        listed = (pending, pending.Revision, shownSounds.Version, filter, facts, groups);
        return groups;
    }

    /// <summary>A file's facts for the list: as its edit leaves it when the window made that, else as read; a new sound's from its bytes.</summary>
    private SoundFileFacts? FactsOf(string gamePath)
    {
        if (edits is not { } pending)
            return null;
        foreach (var key in pending.Edits.Keys.Where(key => string.Equals(key.Path, gamePath, StringComparison.OrdinalIgnoreCase)).OrderBy(key => key.Sound))
            if (shownSounds.Last(key) is { Model: { } model, Error: null })
                return SoundLibraryViews.Facts(model);
        if (facts.TryGetValue(gamePath, out var known))
            return known;
        if (pending.Added.FirstOrDefault(added => string.Equals(added.GamePath, gamePath, StringComparison.OrdinalIgnoreCase))?.Bytes is not { } bytes)
            return null;
        if (!addedFacts.TryGetValue(bytes, out var made))
        {
            try { made = SoundLibraryViews.Facts(ScdModel.Read(bytes)); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException) { made = null; }
            addedFacts[bytes] = made;
        }
        return made;
    }

    private void DrawRow(SoundLibraryEdits pending, SoundLibraryRow row)
    {
        using var id = ImRaii.PushId(row.GamePath);
        var x = ImGui.GetCursorPosX();
        var picked = string.Equals(selected, row.GamePath, StringComparison.OrdinalIgnoreCase);
        if (ImGui.Selectable("##row", picked, ImGuiSelectableFlags.AllowItemOverlap, new Vector2(0, ImGui.GetTextLineHeight())))
            Select(row.GamePath);
        if (row.Failed != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(row.Failed);
        using (var menu = ImRaii.ContextPopupItem("##row-menu"))
        {
            if (menu.Success)
            {
                if (row.Removed)
                {
                    if (ImGui.MenuItem("Keep"))
                    {
                        CloseGroup();
                        pending.Keep(row.GamePath);
                    }
                }
                else if (ImGui.MenuItem("Remove", "", false, SoundLibraryViews.CanRemove(row)))
                {
                    CloseGroup();
                    pending.Remove(row.GamePath);
                }
            }
        }
        ImGui.SameLine(x);
        if (row.Warning)
        {
            Lu.Icon(FontAwesomeIcon.ExclamationTriangle, Theme.Warning);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(TimelineWindowViews.NeverPlaysTip);
            ImGui.SameLine(0, Theme.Gap);
        }
        if (row.Removed)
        {
            ImGui.TextColored(Theme.Muted, row.Name);
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var middle = MathF.Round((min.Y + max.Y) / 2);
            ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, middle), new Vector2(max.X, middle), ImGui.GetColorU32(Theme.Muted));
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Warning, "remove");
        }
        else
            ImGui.TextUnformatted(row.Name);
        if (row.Edited)
        {
            ImGui.SameLine(0, Theme.Gap);
            // A dot drawn, not typed: the game font has no bullet.
            var line = ImGui.GetTextLineHeight();
            var at = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(line * .5f, line));
            ImGui.GetWindowDrawList().AddCircleFilled(at + new Vector2(line * .25f, line * .5f), line * .18f, ImGui.GetColorU32(Theme.Accent));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Changed");
        }
        if (row.New)
        {
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Accent, "new");
        }
        ImGui.SameLine(0, Theme.Gap);
        if (row.Converting)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
        }
        ImGui.TextColored(row.Failed != null ? Theme.Error : Theme.Muted, row.Count);
    }

    private void Select(string gamePath)
    {
        if (string.Equals(selected, gamePath, StringComparison.OrdinalIgnoreCase))
            return;
        CloseGroup();
        selected = gamePath;
        selectedSound = 0;
        pathFor = null;
        pathError = null;
    }

    // ---- The editor ----

    private void DrawEditor(SoundLibraryEdits pending)
    {
        var file = selected == null ? null : pending.Contents.Files.FirstOrDefault(found => string.Equals(found.GamePath, selected, StringComparison.OrdinalIgnoreCase));
        var added = file != null || selected == null ? null : pending.Added.FirstOrDefault(found => string.Equals(found.GamePath, selected, StringComparison.OrdinalIgnoreCase));
        if (file == null && added == null)
        {
            Lu.Hint("Select a sound on the left.");
            return;
        }
        var library = pending.Contents.Name;
        if (added != null)
            DrawPathField(pending, added, library);
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(file!.GamePath);
            if (SoundLibraryViews.Blocked(file, library) is { } blocked)
                Lu.Banner("##sound-library-blocked", LinkUi.Severity.Warning, blocked);
            if (pending.Removed.Contains(file.GamePath))
                Lu.HintWrapped("Removed from the library when you save.");
        }
        if (added is { Bytes: null, Error: null })
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Converting");
            return;
        }
        if (added is { Error: { } failed })
        {
            Wrapped(Theme.Error, failed);
            return;
        }

        var gamePath = file?.GamePath ?? added!.GamePath;
        var (original, error) = Original(pending, gamePath);
        var count = 1;
        if (original != null)
        {
            try { count = Math.Max(1, shownSounds.OriginalModel(gamePath, original).Sounds.Count); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException) { count = 1; }
        }
        selectedSound = Math.Clamp(selectedSound, 0, count - 1);
        if (count > 1)
            DrawSoundEntry(count);
        var key = new TimelineSoundKey(gamePath, selectedSound);
        var shown = original == null ? null : shownSounds.Shown(key, original, pending.Edits.GetValueOrDefault(key), Import);
        var kind = shown?.Model is { } model && key.Sound < model.Sounds.Count ? model.Sounds[key.Sound].Type : (int?)null;
        if (kind is { } type && !SoundLibraryViews.Editable(type))
            Lu.HintWrapped(SoundLibraryViews.CantEdit);
        ImGui.Spacing();
        host.Set(key, shown, error, original, !Holding && kind is { } editable && SoundLibraryViews.Editable(editable) &&
            (file == null || file.Block == SoundLibraryBlock.None && !pending.Removed.Contains(file.GamePath)));
        panel.Draw(host, key, $"{gamePath}|{key.Sound.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>A new sound's Path field, taken once it is let go, and where it goes.</summary>
    private void DrawPathField(SoundLibraryEdits pending, SoundLibraryAdded added, string library)
    {
        if (!string.Equals(pathFor, added.GamePath, StringComparison.Ordinal))
        {
            pathFor = added.GamePath;
            pathText = added.GamePath;
            pathError = null;
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Path");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##sound-library-path", ref pathText, 260);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Where the game finds the sound.");
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            CloseGroup();
            var at = pending.Added.ToList().FindIndex(found => string.Equals(found.GamePath, added.GamePath, StringComparison.OrdinalIgnoreCase));
            pathError = pending.Rename(added.GamePath, pathText);
            if (pathError == null && at >= 0 && at < pending.Added.Count)
            {
                selected = pending.Added[at].GamePath;
                pathFor = null;
            }
        }
        if (pathError != null)
            Wrapped(Theme.Warning, pathError);
        Lu.HintWrapped(SoundLibraryViews.GoesInto(library));
    }

    private void DrawSoundEntry(int count)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Sound entry");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        using (var combo = ImRaii.Combo("##sound-library-entry", selectedSound.ToString(CultureInfo.InvariantCulture)))
        {
            if (combo.Success)
            {
                for (var index = 0; index < count; index++)
                    if (ImGui.Selectable(index.ToString(CultureInfo.InvariantCulture), index == selectedSound) && index != selectedSound)
                        PickSound(index);
            }
            else
            {
                var index = selectedSound;
                if (LinkUi.ComboWheel.Scroll(ref index, count))
                    PickSound(index);
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"The file has {count} sounds, numbered from 0.");
    }

    private void PickSound(int index)
    {
        CloseGroup();
        selectedSound = index;
    }

    /// <summary>A file's bytes as read, or a new sound's; null with why while it is read or when it can't be.</summary>
    private (byte[]? Bytes, string? Error) Original(SoundLibraryEdits pending, string gamePath)
    {
        if (pending.Added.FirstOrDefault(added => string.Equals(added.GamePath, gamePath, StringComparison.OrdinalIgnoreCase)) is { } found)
            return (found.Bytes, found.Error);
        if (pending.Contents.Files.FirstOrDefault(file => string.Equals(file.GamePath, gamePath, StringComparison.OrdinalIgnoreCase)) is not { } listedFile)
            return (null, "The file isn't in the library.");
        if (!originals.TryGetValue(gamePath, out var read))
        {
            var full = listedFile.FullPath;
            originals[gamePath] = read = Task.Run(() => File.ReadAllBytes(full));
        }
        if (!read.IsCompleted)
            return (null, null);
        return read.IsCompletedSuccessfully ? (read.Result, null) : (null, TimelineSession.ErrorText(read.Exception));
    }

    private byte[]? Import(string importPath) => edits?.Imports.GetValueOrDefault(importPath);

    /// <summary>A change from the panel to the sound shown: one undo step until no control is active.</summary>
    private void SetEdit(TimelineSoundKey key, TimelineSoundEdit edit)
    {
        if (edits is not { } pending || Holding)
            return;
        if (!grouping)
        {
            pending.BeginGroup();
            grouping = true;
        }
        pending.SetEdit(key, edit);
    }

    private void CloseGroup()
    {
        if (!grouping)
            return;
        grouping = false;
        edits?.EndGroup();
    }

    /// <summary>
    /// The panel's host for the sound the editor shows: its changes go into the pending changes, its imports through this window's file
    /// dialog and link popup.
    /// </summary>
    private sealed class LibraryHost(SoundLibraryWindow window) : ISoundFileHost
    {
        private TimelineSoundKey key;
        private byte[]? original;

        public void Set(TimelineSoundKey sound, SoundFiles.SoundShown? shown, string? error, byte[]? bytes, bool editable)
        {
            key = sound;
            Shown = shown;
            ReadError = error;
            original = bytes;
            Editable = editable;
        }

        public SoundFiles.SoundShown? Shown { get; private set; }
        public string? ReadError { get; private set; }
        public ScdModel OriginalModel => window.shownSounds.OriginalModel(key.Path, original ?? Shown!.Original);
        public bool Editable { get; private set; }
        public string Origin => "the library's";
        public string? Hint => null;
        public bool LinksAvailable => window.import.LinksAvailable;
        public void SetEdit(TimelineSoundEdit edit) => window.SetEdit(key, edit);
        public void AddSound(string? replaceId) => window.ChoosePlacing(key, replaceId);
        public void AddFromLink(string? replaceId) => window.OpenLink(key, replaceId);
    }

    // ---- Adding sounds ----

    /// <summary>Each file as a new sound in the library, converted on a worker; the first is selected.</summary>
    private void StartAdds(IReadOnlyList<string> files)
    {
        if (edits is not { } pending || Holding)
            return;
        CloseGroup();
        string? first = null;
        foreach (var file in files.Where(file => AudioImport.Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)))
        {
            var path = pending.StartAdd(Path.GetFileName(file));
            adds.Add((generation, path, import.Convert(file, cancel.Token)));
            first ??= path;
        }
        if (first != null)
            Select(first);
    }

    private void PollAdds()
    {
        for (var index = adds.Count - 1; index >= 0; index--)
        {
            var (gen, path, task) = adds[index];
            if (!task.IsCompleted)
                continue;
            adds.RemoveAt(index);
            if (gen != generation || edits is not { } pending || task.IsCanceled)
                continue;
            if (task.IsCompletedSuccessfully)
                pending.FinishAdd(path, task.Result.Files[task.Result.GamePath]);
            else
                pending.FailAdd(path, TimelineSession.ErrorText(task.Exception));
        }
    }

    /// <summary>The file dialog for sounds to add to <paramref name="key"/>'s set, or one to put in place of its sound <paramref name="replaceId"/>.</summary>
    private void ChoosePlacing(TimelineSoundKey key, string? replaceId)
    {
        var gen = generation;
        import.Choose(replaceId == null, files =>
        {
            if (gen != generation || Holding || files.Count == 0)
                return;
            var batch = new SoundPlaceBatch(gen, key, replaceId, files);
            placing.Add(batch);
            if (placing.Count == 1)
                ConvertNext(batch);
        });
    }

    /// <summary>Starts converting the batch's next file; false when none is left.</summary>
    private bool ConvertNext(SoundPlaceBatch batch)
    {
        if (batch.Next() is not { } file)
            return false;
        batch.Converting = (Path.GetFileName(file), import.Convert(file, cancel.Token));
        return true;
    }

    /// <summary>
    /// Converted files placed into their sound's set, one after another in the order they were picked; each file converts once the one
    /// before it is placed, so none is converted once the set is full. Several files end with one line for them all.
    /// </summary>
    private void PollPlacing()
    {
        while (placing.Count > 0)
        {
            var batch = placing[0];
            if (batch.Generation == generation)
            {
                if (batch.Converting is { } running)
                {
                    if (!running.Task.IsCompleted)
                        return;
                    batch.Converting = null;
                    var result = Place(batch.Key, batch.ReplaceId, running.Name, running.Task);
                    batch.Placed(running.Name, result.Placed, result.Error);
                    if (batch.Total == 1)
                        SayPlaced(running.Name, batch.ReplaceId, result);
                }
                if (ConvertNext(batch))
                    return;
                if (batch.Note() is { } note)
                    Say(note.Error ? Theme.Error : Theme.Success, note.Text);
            }
            placing.RemoveAt(0);
        }
    }

    /// <summary>
    /// An imported file placed into <paramref name="key"/>'s set as the Timeline places one (<see cref="TimelineWindowViews.PlaceImport"/>):
    /// whether it was, else why not (null when there is nothing to say: cancelled, or the library is gone).
    /// </summary>
    private (bool Placed, string? Error) Place(TimelineSoundKey key, string? replaceId, string name, Task<TimelineImport> task)
    {
        if (task.IsCanceled || edits is not { } pending)
            return (false, null);
        if (!task.IsCompletedSuccessfully)
            return (false, $"{name} could not be imported. {TimelineSession.ErrorText(task.Exception)}");
        var imported = task.Result;
        if (Original(pending, key.Path).Bytes is not { } original ||
            shownSounds.Shown(key, original, pending.Edits.GetValueOrDefault(key), Import) is not { Model: { } model } shown ||
            SoundFiles.EditOf(shown) is not { } edit)
            return (false, $"{name} was imported, but its sound file couldn't be read.");
        var scd = imported.Files[imported.GamePath];
        int clips;
        try { clips = ScdEdits.Clips(scd).Length; }
        catch (InvalidDataException e)
        {
            return (false, $"{name} can't be used. {e.Message}");
        }
        var (placed, error) = TimelineWindowViews.PlaceImport(edit, model, key.Sound, replaceId, imported.GamePath, clips, name);
        if (placed == null)
            return (false, error ?? $"{name} can't be added.");
        CloseGroup();
        pending.AddImport(imported.GamePath, scd);
        pending.SetEdit(key, placed);
        return (true, null);
    }

    /// <summary>The line for one file placed (<see cref="Place"/>): added, put in a sound's place, or why not.</summary>
    private void SayPlaced(string name, string? replaceId, (bool Placed, string? Error) result)
    {
        if (result.Error != null)
            Say(Theme.Error, result.Error);
        else if (result.Placed)
            Say(Theme.Success, replaceId == null ? $"{name} was added." : $"Replaced the sound with {name}.");
    }

    private void OpenLink(TimelineSoundKey key, string? replaceId)
    {
        if (import.Tools == null)
            return;
        linkTarget = (key, replaceId, generation);
        linkPopup.OpenForLink();
    }

    private void DrawLinkPopup()
    {
        if (import.Tools is not { } tools)
            return;
        linkPopup.Phase = linkTask != null ? linkPhase ?? "Downloading tools" : null;
        switch (linkPopup.Draw(tools.Status.Installed, out var request))
        {
            case SoundLinkChoice.Import when request != null:
                StartLink(tools, request);
                break;
            case SoundLinkChoice.Cancel:
                linkCancel?.Cancel();
                break;
        }
    }

    /// <summary>Downloads the link's part of the audio (the tools first when missing) and turns it into a sound on a task.</summary>
    private void StartLink(MediaTools tools, LinkRequest request)
    {
        if (linkTask != null)
        {
            linkPopup.Error = "Another file is still importing.";
            return;
        }
        linkCancel?.Dispose();
        linkCancel = new CancellationTokenSource();
        var token = linkCancel.Token;
        linkPhase = "Downloading tools";
        linkFileName = null;
        linkTask = Task.Run(async () =>
        {
            if (!tools.Installed)
                await tools.InstallAsync(new Reporter<MediaToolsProgress>(progress => linkPhase = progress.Fraction is { } done
                    ? string.Create(CultureInfo.InvariantCulture, $"Downloading tools {done * 100:0}%") : "Downloading tools"), token).ConfigureAwait(false);
            return await LinkAudioImport.RunAsync(tools, request, path =>
            {
                linkFileName = Path.GetFileName(path);
                return import.Sound(path, token);
            }, new Reporter<LinkImportProgress>(progress => linkPhase = progress.Text), token, text => log.Debug(text)).ConfigureAwait(false);
        }, token);
    }

    // The link import has nowhere to go any more: it stops, so another can start.
    private void DropLink()
    {
        linkTarget = null;
        linkCancel?.Cancel();
    }

    /// <summary>A link import that ended: cancelled leaves nothing, failed says why in the popup, done is placed as a file is.</summary>
    private void PollLink()
    {
        if (linkTask is not { IsCompleted: true } task)
            return;
        linkTask = null;
        if (task.IsCanceled)
        {
            linkPopup.Close();
            return;
        }
        if (!task.IsCompletedSuccessfully)
        {
            linkPopup.Error = TimelineSession.ErrorText(task.Exception);
            return;
        }
        linkPopup.Close();
        if (linkTarget is { } target && target.Generation == generation)
        {
            var name = linkFileName ?? "The sound";
            SayPlaced(name, target.ReplaceId, Place(target.Key, target.ReplaceId, name, task));
        }
        linkTarget = null;
    }

    // ---- Footer, save and undo ----

    private void DrawFooter(SoundLibraryEdits pending, ImmutableArray<string> banners)
    {
        ImGui.AlignTextToFramePadding();
        if (Busy && asking == null)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Saving");
        }
        else
            ImGui.TextColored(Theme.Muted, pending.Footer());
        var style = ImGui.GetStyle();
        var buttons = ImGui.CalcTextSize("Revert").X + ImGui.CalcTextSize("Save").X + style.FramePadding.X * 4 + style.ItemSpacing.X;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - buttons));
        using (ImRaii.Disabled(Holding))
        {
            if (ImGui.Button("Revert"))
                Ask(Revert);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Discards unsaved changes and reloads the library.");
        ImGui.SameLine();
        var placingName = PlacingName;
        using (ImRaii.Disabled(!SoundLibraryViews.CanSave(pending, Holding, banners, placingName != null)))
        {
            if (ImGui.Button("Save"))
                Save(pending);
        }
        if (placingName != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(SoundLibraryViews.Waiting(placingName));
        if (message.Length > 0)
            Wrapped(messageColour, message);
    }

    private void Revert()
    {
        if (Holding)
            return;
        CloseGroup();
        message = string.Empty;
        saveRefusals = [];
        StartRead();
    }

    /// <summary>Plans the save on a worker; input waits until it is written or refused.</summary>
    private void Save(SoundLibraryEdits pending)
    {
        if (Holding)
            return;
        if (PlacingName is { } placingName)
        {
            Say(Theme.Warning, SoundLibraryViews.Waiting(placingName));
            return;
        }
        CloseGroup();
        message = string.Empty;
        planning = Task.Run(() => SoundLibraryPlanner.Build(pending, File.ReadAllBytes));
    }

    private void PollPlan()
    {
        if (planning is not { IsCompleted: true } done)
            return;
        planning = null;
        if (edits is not { } pending)
            return;
        if (!done.IsCompletedSuccessfully)
        {
            Say(Theme.Error, $"{pending.Contents.Name} couldn't be saved. {TimelineSession.ErrorText(done.Exception)}");
            return;
        }
        var plan = done.Result;
        if (plan.Refusals.Length > 0)
        {
            Refuse(pending, plan.Refusals);
            return;
        }
        if (plan.Writes.Length == 0)
        {
            Say(Theme.Muted, "No changes.");
            return;
        }
        if (plan.Question.Length > 0)
        {
            asking = plan;
            openQuestion = true;
            return;
        }
        Write(pending, plan);
    }

    private void Refuse(SoundLibraryEdits pending, ImmutableArray<string> refusals)
    {
        saveRefusals = refusals;
        refusalsRevision = pending.Revision;
    }

    /// <summary>
    /// Writes the save on a worker, which then adds its history entry and has Penumbra reload the library on the framework thread, so
    /// both happen even while the window isn't drawn; the reload's problem, if any, comes back with the result.
    /// </summary>
    private void Write(SoundLibraryEdits pending, SoundLibraryPlan plan)
    {
        var contents = pending.Contents;
        writing = Task.Run(async () =>
        {
            var (result, entry) = SoundLibraryWriter.Save(contents, plan, backups, cacheRoot(), DateTimeOffset.UtcNow);
            if (result.Error != null)
                return (result, (string?)null);
            if (entry != null)
            {
                try { history.Add(entry); }
                catch (Exception e) { log.Warning(e, "A Sound library save couldn't be added to the save history."); }
            }
            string? problem = null;
            if (result.Files.Length > 0)
            {
                try { problem = await framework.RunOnFrameworkThread(() => reload(contents.ModDirectory)).ConfigureAwait(false); }
                catch (Exception e)
                {
                    log.Warning(e, "Penumbra couldn't reload a Sound library after its save.");
                    problem = e.Message;
                }
            }
            return (result, problem);
        });
    }

    /// <summary>A save that ended: refused or failed shows why; written says whether the reload went well and reads the library again.</summary>
    private void PollWrite()
    {
        if (writing is not { IsCompleted: true } done)
            return;
        writing = null;
        if (edits is not { } pending)
            return;
        if (!done.IsCompletedSuccessfully)
        {
            Say(Theme.Error, $"{pending.Contents.Name} couldn't be saved. {TimelineSession.ErrorText(done.Exception)}");
            return;
        }
        var (result, problem) = done.Result;
        if (result.Error is { } error)
        {
            // A failure on the way was put back: Save stays for a retry. A refusal stands until the library is read again.
            if (SoundLibraryViews.Retryable(error, pending.Contents.Name))
                Say(Theme.Error, error);
            else
                Refuse(pending, [error]);
            return;
        }
        if (problem != null)
            Say(Theme.Warning, problem);
        else
            Say(Theme.Success, "Saved");
        StartRead();
    }

    private void Shortcuts(SoundLibraryEdits pending)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        keys.Claim();
        if (Holding || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        if (keys.Ctrl && keys.Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
            UndoStep(pending, keys.Shift ? pending.Redo : pending.Undo);
        else if (keys.Ctrl && keys.Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true))
            UndoStep(pending, pending.Redo);
    }

    /// <summary>An undo or redo; a new sound selected that it renamed stays selected at its other path, one it took away is let go.</summary>
    private void UndoStep(SoundLibraryEdits pending, Action step)
    {
        CloseGroup();
        var at = selected == null ? -1 : pending.Added.ToList().FindIndex(found => string.Equals(found.GamePath, selected, StringComparison.OrdinalIgnoreCase));
        var count = pending.Added.Count;
        step();
        if (selected == null || Listed(pending, selected))
            return;
        var next = at >= 0 && pending.Added.Count == count ? pending.Added[at].GamePath : null;
        selected = null;
        if (next != null)
            Select(next);
        else
        {
            selectedSound = 0;
            pathFor = null;
            pathError = null;
        }
    }

    private static bool Listed(SoundLibraryEdits pending, string gamePath) =>
        pending.Contents.Files.Any(file => string.Equals(file.GamePath, gamePath, StringComparison.OrdinalIgnoreCase)) ||
        pending.Added.Any(added => string.Equals(added.GamePath, gamePath, StringComparison.OrdinalIgnoreCase));

    // ---- Questions ----

    private void DrawPopups()
    {
        DrawQuestion();
        DrawDiscard();
        DrawLinkPopup();
    }

    /// <summary>Before a save writes over or removes the library's own files: which ones, with Save and Cancel.</summary>
    private void DrawQuestion()
    {
        if (openQuestion)
        {
            openQuestion = false;
            ImGui.OpenPopup(QuestionPopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(640, 520));
        if (!ImGui.BeginPopupModal(QuestionPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        if (asking is not { } plan || edits is not { } pending)
        {
            asking = null;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        Wrapped(Theme.Text, SoundLibraryPlanner.Asks(pending.Contents.Name));
        foreach (var line in plan.Question)
        {
            ImGui.Bullet();
            ImGui.TextUnformatted(line);
        }
        ImGui.Spacing();
        if (ImGui.Button("Save"))
        {
            asking = null;
            Write(pending, plan);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
        {
            asking = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    /// <summary>Before switching library, reverting or closing with pending changes.</summary>
    private void DrawDiscard()
    {
        if (openDiscard)
        {
            openDiscard = false;
            ImGui.OpenPopup(DiscardPopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(320, 0), Theme.Scaled(640, 400));
        if (!ImGui.BeginPopupModal(DiscardPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        Wrapped(Theme.Text, SoundLibraryViews.DiscardQuestion(edits?.Contents.Name ?? "the library"));
        ImGui.Spacing();
        if (ImGui.Button("Discard"))
        {
            var next = afterDiscard;
            afterDiscard = null;
            ImGui.CloseCurrentPopup();
            next?.Invoke();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing"))
        {
            afterDiscard = null;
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

    private static void Wrapped(Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0);
        ImGui.TextColored(colour, text);
    }
}
