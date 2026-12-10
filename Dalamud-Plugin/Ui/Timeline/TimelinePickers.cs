using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What can be placed: one picker popup per kind listing the catalog (thousands of rows, so a
/// filter and a list clipper), imports of sound and effect files on a task, and typed game paths.
/// A picker either adds at a frame or chooses a new path or model for an existing event. Sound
/// events take as long as their file plays, so the lengths read for them lay the lanes out again.
/// </summary>
internal sealed class TimelinePickers(TimelineSession session, SoundFiles soundFiles, MediaTools? tools = null)
{
    private const string PickerPopup = "##timeline-picker";
    private const int WeaponAsListed = -1;
    private const int WeaponNone = -2;

    private sealed record ImportedItem(TimelineAddKind Kind, TimelineCatalogItem Item);
    // Generation is the document load the import began on, TargetPath the target's path then: a reload
    // renumbers loaded entries' keys, and an undo can give an added one's key to another event.
    // Sound is set for a file the Sound file section adds to a set or puts in place of one of its sounds.
    // Library is the mod directory of the library the import goes into, Folder the folder in it; null for the animation's mod.
    // Stroke is the penetration layer whose stroke sound the import becomes; null for any other.
    private sealed record ImportJob(TimelineAddKind Kind, int Frame, string? Target, string Name, string? Clip,
        int Generation, string? TargetPath, TimelineSoundTarget? Sound = null, string? Library = null, string? Folder = null, string? Stroke = null);

    private TimelineAddKind pickerKind;
    private int pickerFrame;
    private string? pickerTarget;
    // The penetration layer the sound picker chooses a stroke sound for; null when it adds or replaces an event.
    private string? pickerStroke;
    private bool pickerOpenRequested;
    private bool pickerClose;
    private string pickerFilter = string.Empty;
    // The face and lip pickers' mod filter: null lists every row, GameRows the game's own, else one mod's by name.
    private const string GameRows = "";
    private string? pickerFrom;
    private string? pickerError;
    private int pickerWeapon = WeaponAsListed;
    private float importVolume = 100;

    /// <summary>The sound and effect libraries ticked in the settings; null until the settings are attached.</summary>
    public Func<IReadOnlyList<TimelineLibrarySetting>>? Libraries { get; set; }
    private TimelineLibraryReader? libraryReaderMade;
    private TimelineLibraryReader LibraryReader => libraryReaderMade ??= new TimelineLibraryReader(session);

    /// <summary>The installed library in <paramref name="directory"/> the last read found; null when none has been read or it isn't installed.</summary>
    public TimelineLibraryFiles? LibraryFiles(string directory)
    {
        LibraryReader.Poll();
        return LibraryReader.Libraries.FirstOrDefault(found => string.Equals(found.ModDirectory, directory, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A library's name as the picker shows it.</summary>
    public string LibraryName(string directory) => LibraryFiles(directory)?.Name ?? TimelineLibraries.DisplayName(null, StoredName(directory), directory);

    private string? StoredName(string directory) =>
        Libraries?.Invoke().FirstOrDefault(setting => string.Equals(setting.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>A pending import moved to <paramref name="to"/>: its row in the list follows it.</summary>
    public void ImportRenamed(string from, string to)
    {
        for (var index = 0; index < importedItems.Count; index++)
            if (string.Equals(importedItems[index].Item.Path, from, StringComparison.OrdinalIgnoreCase))
                importedItems[index] = importedItems[index] with { Item = importedItems[index].Item with { Path = to } };
        importsVersion++;
    }
    // Save to: the library imports of each kind go into (its mod directory), kept for the session; and each library's folder.
    private readonly Dictionary<TimelineAddKind, string?> saveTo = [];
    private readonly Dictionary<(TimelineAddKind Kind, string Directory), string> saveFolders = [];
    // The animation's mod's name in the From filter, from the catalog list it was read from.
    private (ImmutableArray<TimelineCatalogItem> List, string[] Names) modNamesOf = ([], []);

    // Props from a mod: the mod list, asked again each time the picker opens; the chosen mod's models under its
    // current settings, read on a task; the pick, resolved into a snapshot on a task and placed when it is polled.
    private sealed record ModModels(string Directory, ImmutableArray<PropModelSources.PropCandidate> Models);
    // Bends: the pick looks for a game prop slot (GearPropSlots) instead of a private body.
    private sealed record PropPick(string Label, int Frame, int Summon, string? Clip, int Generation, bool Bends = false);
    // A resolved pick: its snapshot and what the search for a free body found outside the timeline (null when its
    // material name is refused, so nothing was searched, or when it rides a slot). Refused says why a pick that bends
    // found no slot; Source is null then.
    private sealed record PropPicked(TimelinePropSource? Source, PropModelSources.PropBodies? Bodies, string? Refused = null);
    private const string FindingSlot = "Finding a game prop slot";
    private const string NoSlot = "All game prop slots are in use by other mods.";
    private bool pickerFromMod;
    private int pickerSummon;
    private (string Directory, string Name, string Root)? pickerMod;
    private string modFilter = string.Empty;
    private ImmutableArray<(string Directory, string Name, string Root)> mods = [];
    private Task<ImmutableArray<(string Directory, string Name, string Root)>>? modsTask;
    private bool modsAsked;
    private string? modsError;
    private ModModels? modModels;
    private Task<ModModels>? modModelsTask;
    private string? modModelsFor;
    private string? modModelsError;
    private Task<PropPicked>? propTask;
    private PropPick? propPick;
    private int pickerShownFrame = -1;
    private string gamePathText = string.Empty;

    // The filtered rows, rebuilt when the list, the filter or the imports change.
    private readonly List<TimelineCatalogItem> pickerRows = [];
    private ImmutableArray<TimelineCatalogItem> pickerRowsSource;
    private TimelineAddKind pickerRowsKind;
    private string pickerRowsFilter = string.Empty;
    private int pickerRowsImports = -1;
    private int pickerRowsInstalled = -1;
    private string? pickerRowsFrom;
    private int pickerRowsLibraries = -1;

    // Faces from the expression libraries that mods on in the collection add, asked each time a face
    // picker opens and again when the list of them is rebuilt.
    private Task<ImmutableArray<FaceLibrary>>? installedTask;
    private (Guid Collection, string Race, string Face, int Revision)? installedKey;
    private ImmutableArray<TimelineCatalogItem> installedFaces = [];
    private ImmutableArray<TimelineCatalogItem> installedLips = [];
    private ImmutableArray<FaceLibrary> installedActive = [];
    // The face lengths the rows were made with (TimelineSession.PackFramesVersion).
    private int installedFrames = -1;
    private int installedVersion;

    private readonly List<ImportedItem> importedItems = [];
    private int importsVersion;
    // Counts document loads (see ImportJob).
    private int loadGeneration;
    private Task<TimelineImport>? importTask;
    private ImportJob? importing;
    private string? importError;
    private string? importMessage;
    private string? lastImportFolder;

    // Several files picked for Add sound: imported one after another, as when added one by one.
    private sealed class SoundBatch(int total)
    {
        public int Total { get; } = total;
        public int Added { get; set; }
        public List<(string Name, string Error)> Failed { get; } = [];
        // Files not added because the set already held the 16 sounds the game plays; once one is, the rest aren't imported.
        public List<string> Full { get; } = [];
    }
    private readonly Queue<(ImportJob Job, string File)> soundQueue = new();
    private SoundBatch? soundBatch;

    // Sounds from a link, and picked files that wait for the sound tools: the popup, the job it places, and the
    // running import's cancel and phase. The phase and the file name are written on the import's task.
    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
    private readonly SoundLinkPopup linkPopup = new();
    private ImportJob? linkJob;
    private float linkVolume = 1f;
    private string? pendingFile;
    // Stops the running sound import's download or ffmpeg run (any sound import, not only a link's).
    private CancellationTokenSource? importCancel;
    private bool linkActive;
    private volatile string? linkPhase;
    private volatile string? linkFileName;

    /// <summary> Whether sounds can come from links (the plugin has its sound tools folder). </summary>
    public bool LinksAvailable => tools != null;

    // Sounds draw as long as their file plays; lengths arrive in the background.
    private readonly HashSet<string> pendingLengths = new(StringComparer.OrdinalIgnoreCase);
    // Sounds whose first write runs on a task (a kept dB or cut), so the clip's length waits for it (PollLengths).
    private readonly HashSet<TimelineSoundKey> reworking = [];

    /// <summary> A document was read: imports for the one before can't be placed into it, and its sound lengths start over. </summary>
    public void ClipLoaded()
    {
        loadGeneration++;
        pendingLengths.Clear();
    }

    /// <summary> The status line's note for an import running, failed or done. </summary>
    public IEnumerable<StatusNote> Notes()
    {
        if (importTask != null && importing is { } work)
            return [new StatusNote("import", StatusKind.Working, $"Importing {(work.Name.Length > 0 ? work.Name : "the sound from the link")}" +
                (soundBatch is { } batch ? $" ({batch.Total - soundQueue.Count} of {batch.Total})" : ""))];
        if (importError != null)
            return [new StatusNote("import", StatusKind.Error, importError)];
        if (importMessage != null)
            return [new StatusNote("import", StatusKind.Notice, importMessage)];
        return [];
    }

    /// <summary>
    /// Opens the picker on the next draw at the window's own level, so a menu can ask for it.
    /// <paramref name="target"/> is the event whose path or model it replaces; null adds at <paramref name="frame"/>. With
    /// <paramref name="stroke"/> the sound picked is that penetration layer's stroke sound instead.
    /// </summary>
    public void Request(TimelineAddKind kind, int frame, string? target, string? stroke = null)
    {
        if (kind != pickerKind)
        {
            pickerFilter = string.Empty;
            pickerFrom = null;
        }
        pickerKind = kind;
        pickerFrame = Math.Max(0, frame);
        pickerTarget = target;
        pickerStroke = kind == TimelineAddKind.Sound ? stroke : null;
        pickerError = null;
        pickerWeapon = WeaponAsListed;
        pickerSummon = 0;
        pickerOpenRequested = true;
        // The mods and their settings may have changed since the last look.
        modsAsked = false;
        modModels = null;
        modModelsError = null;
        // The collection may have changed since the last look.
        if (kind is TimelineAddKind.Expression or TimelineAddKind.LipSync)
            installedKey = null;
        // The libraries' files and the collection's settings may have changed too.
        if (kind is TimelineAddKind.Sound or TimelineAddKind.Effect && Libraries?.Invoke() is { } libraries)
            LibraryReader.Start(libraries, session.Source?.Capture.CollectionId ?? Guid.Empty);
    }

    /// <summary>
    /// Keeps the installed expression libraries' faces for the open clip's race up to date: asks again
    /// when the clip, the collection or the list of libraries changed, and takes the answer once it is in.
    /// The rows get their faces' lengths as each library is read.
    /// </summary>
    private void PollInstalled()
    {
        if (installedTask is { IsCompleted: true } done)
        {
            installedActive = done.IsCompletedSuccessfully ? done.Result : [];
            if (done.Exception is { } error)
                session.Log.Debug(error, "Could not tell which expression sets the collection plays.");
            installedFrames = -1;
            installedTask = null;
        }
        if (installedFrames != session.PackFramesVersion)
        {
            var resident = session.Catalog.Data.ResidentMotions;
            installedFaces = FaceLibraryIndex.Items(installedActive, false, resident, session.PackFrames);
            installedLips = FaceLibraryIndex.Items(installedActive, true, resident, session.PackFrames);
            installedFrames = session.PackFramesVersion;
            installedVersion++;
        }
        if (installedTask != null || session.Animations is not { } service || session.Source is not { } source || session.CatalogKey is not { } key)
            return;
        service.StartFaceLibraries();
        var wanted = (source.Capture.CollectionId, key.RaceCode, key.Face, service.FaceLibraries.Revision);
        if (installedKey == wanted || service.FaceLibraries.Status.State is not FaceLibraryState.Ready)
            return;
        installedKey = wanted;
        installedTask = Task.Run(() => service.ActiveFaceLibrariesAsync(wanted.CollectionId, wanted.RaceCode, wanted.Face, CancellationToken.None));
    }

    public void Draw(TimelineEditor current)
    {
        if (pickerOpenRequested)
        {
            ImGui.OpenPopup(PickerPopup);
            pickerOpenRequested = false;
        }
        using var popup = ImRaii.Popup(PickerPopup);
        if (!popup.Success)
        {
            DrawLinkPopup();
            return;
        }
        // Over the picker while it is open, so From link keeps it behind the link popup.
        DrawLinkPopup();
        pickerShownFrame = ImGui.GetFrameCount();
        var width = Theme.Scaled(500);
        using var wrap = ImRaii.TextWrapPos(width);
        var name = TimelineWindowViews.AddKindName(pickerKind).ToLowerInvariant();
        ImGui.TextColored(Theme.Label, pickerStroke != null ? StrokeTitle(session.Editor?.Document, pickerStroke)
            : pickerTarget != null ? $"Choose another {name}"
            : pickerKind == TimelineAddKind.Prop ? "Add prop for the whole animation" : $"Add {name} at {TimelineText.Seconds(pickerFrame)}");
        ImGui.Separator();
        DrawCatalogState();
        if (pickerKind is TimelineAddKind.Expression or TimelineAddKind.LipSync)
        {
            PollInstalled();
            DrawInstalledState();
        }
        switch (pickerKind)
        {
            case TimelineAddKind.Sound or TimelineAddKind.Effect:
                LibraryReader.Poll();
                DrawImportRow(current);
                break;
            case TimelineAddKind.Prop when pickerTarget == null:
                DrawPropSource();
                if (pickerFromMod)
                    DrawModChoice();
                else
                    DrawWeaponChoice();
                break;
        }

        var fromMod = pickerKind == TimelineAddKind.Prop && pickerTarget == null && pickerFromMod;
        Lu.SearchBox("##timeline-picker-search", ref pickerFilter, fromMod ? "Search by file name or path" : "Search by name, emote or path");
        if (pickerKind is TimelineAddKind.Expression or TimelineAddKind.LipSync or TimelineAddKind.Sound or TimelineAddKind.Effect)
            DrawModFilter();
        if (pickerKind is TimelineAddKind.Sound or TimelineAddKind.Effect && pickerFrom is { Length: > 0 } source &&
            LibraryReader.Of(pickerKind).FirstOrDefault(library => library.Name == source) is { } off && LibraryReader.Disabled.Contains(off.ModDirectory))
            ImGui.TextColored(Theme.Warning, $"{source} is off in this collection.");
        var picked = false;
        if (fromMod)
        {
            var models = ModRows();
            ImGui.TextColored(Theme.Muted, models.Count == 1 ? "1 item" : models.Count.ToString("N0", CultureInfo.InvariantCulture) + " items");
            using var list = ImRaii.Child("##timeline-picker-mod-list", new Vector2(width, Theme.Scaled(300)), true);
            if (list.Success)
                DrawModRows(current, models);
        }
        else
        {
            var rows = PickerRows();
            ImGui.TextColored(Theme.Muted, rows.Count == 1 ? "1 item" : rows.Count.ToString("N0", CultureInfo.InvariantCulture) + " items");
            using var list = ImRaii.Child("##timeline-picker-list", new Vector2(width, Theme.Scaled(300)), true);
            if (list.Success)
                picked = DrawPickerList(current, rows);
        }
        if (fromMod && propTask != null && propPick is { } reading)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, reading.Bends ? FindingSlot : $"Reading {reading.Label}");
        }
        if (pickerError != null)
            ImGui.TextColored(Theme.Warning, pickerError);
        if (picked || pickerClose)
        {
            pickerClose = false;
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary> Whether the lists are ready, why they failed (with Retry) and the catalog's notes. </summary>
    private void DrawCatalogState()
    {
        if (session.CatalogKey == null)
        {
            Lu.HintWrapped("This animation isn't for a player race. Only imported files and typed game paths can be placed.");
            return;
        }
        switch (session.Catalog.State)
        {
            case TimelineCatalogState.Ready:
                break;
            case TimelineCatalogState.Failed:
                ImGui.TextColored(Theme.Warning, session.Catalog.Status.Length > 0 ? session.Catalog.Status : "The lists could not be built.");
                if (ImGui.SmallButton("Retry"))
                    session.Catalog.Rebuild();
                break;
            default:
                Lu.Spinner();
                ImGui.SameLine(0, Theme.Gap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Muted, session.Catalog.Status.Length > 0 ? session.Catalog.Status : "Loading available items");
                break;
        }
        foreach (var note in session.Catalog.Data.Notes)
            ImGui.TextColored(Theme.Hint, note);
    }

    /// <summary> While the list of the mods' expression sets is built, or why it failed. </summary>
    private void DrawInstalledState()
    {
        if (session.Animations is not { } service || session.CatalogKey == null)
            return;
        var status = service.FaceLibraries.Status;
        if (TimelineWindowViews.FaceLibraryNote(status) is { } note)
        {
            if (status.State is FaceLibraryState.Loading or FaceLibraryState.Building)
            {
                Lu.Spinner();
                ImGui.SameLine(0, Theme.Gap);
                ImGui.AlignTextToFramePadding();
            }
            ImGui.TextColored(status.State == FaceLibraryState.Failed ? Theme.Warning : Theme.Muted, note);
        }
    }

    /// <summary> Import a file from disk (a sound with its volume), or type a game path the game or a mod has. </summary>
    private void DrawImportRow(TimelineEditor current)
    {
        var sound = pickerKind == TimelineAddKind.Sound;
        var readOnly = session.ReadOnly;
        var folderError = DrawSaveTo();
        var into = ChosenLibrary(pickerKind)?.Name;
        using (ImRaii.Disabled(importTask != null || readOnly || folderError != null))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.FileImport, "Import file", null, null, null, null))
                OpenImportDialog(pickerKind);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(importTask != null ? "Another file is still importing."
                : folderError ?? (into != null
                    ? sound ? $"Import an audio or video file into {into}." : $"Import an .avfx file into {into}. Its textures and sounds are included."
                    : sound ? "Import an audio or video file. It is saved with the mod."
                    : "Import an .avfx file. Its textures and sounds are found next to it and saved with the mod."));
        if (sound && LinksAvailable)
        {
            ImGui.SameLine(0, Theme.Gap);
            using (ImRaii.Disabled(importTask != null || readOnly || folderError != null))
            {
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Link, "From link", null, null, null, null))
                    OpenLink(PickerJob(TimelineAddKind.Sound), importVolume / 100f);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(importTask != null ? "Another file is still importing." : folderError ??
                    (into != null ? $"Import the audio from a YouTube link into {into}." : "Import the audio from a YouTube link. It is saved with the mod."));
        }
        if (sound)
        {
            ImGui.SameLine(0, Theme.Scaled(12));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Volume");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.SetNextItemWidth(Theme.Scaled(130));
            ImGui.SliderFloat("##timeline-import-volume", ref importVolume, 0, 100, "%.0f%%");
            importVolume = Math.Clamp(importVolume, 0, 100);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("An .scd file keeps its own volume.");
        }

        ImGui.SetNextItemWidth(Theme.Scaled(400));
        ImGui.InputTextWithHint("##timeline-game-path", sound ? "Game path, such as sound/folder/name.scd" : "Game path, such as vfx/folder/name.avfx",
            ref gamePathText, 256);
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly))
        {
            if (ImGui.Button("Use"))
            {
                var path = TimelineWindowViews.GamePath(gamePathText, pickerKind, out var error);
                if (path == null)
                    pickerError = error;
                else if (Place(current, pickerKind, pickerFrame, pickerTarget, path, [], null, stroke: pickerStroke))
                    pickerClose = true;
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Use an existing file from the game or one of your mods at this path.");
    }

    /// <summary> Save to: the animation's mod or a library of the picker's kind, with the library's folder; returns why the folder can't be used. </summary>
    private string? DrawSaveTo()
    {
        var libraries = SaveToChoices(pickerKind).ToArray();
        if (libraries.Length == 0)
            return null;
        var chosen = ChosenLibrary(pickerKind);
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        using (var combo = ImRaii.Combo("Save to##timeline-import-library", chosen?.Name ?? "This animation's mod"))
        {
            if (!combo.Success)
            {
                if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                {
                    string?[] choices = [null, .. libraries.Select(library => library.ModDirectory)];
                    saveTo[pickerKind] = LinkUi.ComboWheel.Pick(choices, chosen?.ModDirectory, steps);
                }
            }
            else
            {
                if (ImGui.Selectable("This animation's mod", chosen == null))
                    saveTo[pickerKind] = null;
                for (var index = 0; index < libraries.Length; index++)
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(libraries[index].Name, chosen?.ModDirectory == libraries[index].ModDirectory))
                        saveTo[pickerKind] = libraries[index].ModDirectory;
                }
            }
        }
        chosen = ChosenLibrary(pickerKind);
        if (chosen == null)
            return null;
        var key = (pickerKind, chosen.ModDirectory);
        if (!saveFolders.TryGetValue(key, out var text))
            saveFolders[key] = text = TimelineLibraries.DefaultFolder(chosen.Files.Keys, pickerKind, chosen.ModDirectory);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Folder");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(200));
        if (ImGui.InputText("##timeline-import-folder", ref text, 256))
            saveFolders[key] = text;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Where new files go in the library.");
        TimelineWindowViews.LibraryFolder(text, pickerKind, out var error);
        return error;
    }

    /// <summary> The library of <paramref name="kind"/> Save to names, when the last read found it. </summary>
    private TimelineLibraryFiles? ChosenLibrary(TimelineAddKind kind) =>
        saveTo.TryGetValue(kind, out var directory) && directory != null
            ? SaveToChoices(kind).FirstOrDefault(library => string.Equals(library.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary> The libraries of <paramref name="kind"/> Save to offers: not the animation's own mod (a save already changes it). </summary>
    private IEnumerable<TimelineLibraryFiles> SaveToChoices(TimelineAddKind kind) =>
        TimelineLibraries.SaveToChoices(LibraryReader.Of(kind), session.Source?.Resource.ModDirectory);

    /// <summary>The save popup opened: the libraries' files are read again, as when a sound or effect picker opens.</summary>
    public void ReadLibraries()
    {
        if (Libraries?.Invoke() is { } libraries)
            LibraryReader.Start(libraries, session.Source?.Capture.CollectionId ?? Guid.Empty);
    }

    /// <summary>Whether the libraries' files are being read (<see cref="ReadLibraries"/>).</summary>
    public bool LibrariesReading
    {
        get
        {
            LibraryReader.Poll();
            return LibraryReader.Busy;
        }
    }

    /// <summary>The libraries of <paramref name="kind"/> Save to offers, for the save popup's Sounds to and Effects to.</summary>
    public IReadOnlyList<TimelineLibraryFiles> SaveToLibraries(TimelineAddKind kind)
    {
        LibraryReader.Poll();
        return [.. SaveToChoices(kind)];
    }

    /// <summary>The libraries of <paramref name="kind"/> the last read found, the animation's own mod too, for the copies a save makes of their files.</summary>
    public IReadOnlyList<TimelineLibraryFiles> LibrariesOf(TimelineAddKind kind)
    {
        LibraryReader.Poll();
        return [.. LibraryReader.Of(kind)];
    }

    /// <summary>
    /// The save popup's Sounds to and Effects to picks, by kind (a library's mod directory, null for the animation's mod): every new file of
    /// that kind the next save writes (<see cref="TimelineLibraries.Unsaved"/>) moves there with every event that plays it, as one undo
    /// step, and Save to follows the pick. A pick of this actor's own mod (a partner's, picked in your popup) is this mod. Saving to
    /// <paramref name="d"/>: In place leaves out what an earlier In place save wrote there. Why nothing moved: a library that isn't
    /// installed, or a path it can't take.
    /// </summary>
    public string? MoveImports(IReadOnlyDictionary<TimelineAddKind, string?> picks, AnimationDestination d)
    {
        if (session.Editor is not { } current)
            return null;
        LibraryReader.Poll();
        var doc = current.Document;
        var ownMod = session.Source?.Resource.ModDirectory;
        var savedIn = d == AnimationDestination.InPlace ? ownMod : null;
        var moves = new List<(TimelineImport From, TimelineImport To, TimelineLibraryFiles? Library)>();
        foreach (var (kind, picked) in picks)
        {
            var directory = TimelineLibraries.PickFor(picked, ownMod);
            // Into a library like an import: its own file at a clean, free path in the library's folder; already there, it stays.
            var moving = TimelineLibraries.Unsaved(doc, session.Imports.Values, kind, savedIn)
                .Where(import => !string.Equals(import.Library, directory, StringComparison.OrdinalIgnoreCase)).ToList();
            if (moving.Count == 0)
                continue;
            TimelineLibraryFiles? library = null;
            if (directory != null &&
                (library = LibraryReader.Libraries.FirstOrDefault(found => string.Equals(found.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))) == null)
                return $"{TimelineLibraries.DisplayName(null, StoredName(directory), directory)} isn't installed.";
            foreach (var import in moving)
            {
                if (library == null)
                {
                    moves.Add((import, TimelineLibraries.IntoOwnMod(import, kind), null));
                    continue;
                }
                var label = TimelineLibraries.FileName(import);
                try
                {
                    var taken = TimelineLibraries.Taken(library, session.Imports.Keys.Concat(moves.Select(move => move.To.GamePath)), session.GameFileExists);
                    var folder = TimelineLibraries.DefaultFolder(library.Files.Keys, kind, library.ModDirectory);
                    moves.Add((import, TimelineLibraries.Retarget(import, TimelineLibraries.FreePath(folder, label, kind, taken), library.ModDirectory), library));
                }
                catch (InvalidDataException e)
                {
                    return $"{label} could not be moved. {e.Message}";
                }
            }
        }
        foreach (var (kind, picked) in picks)
            saveTo[kind] = TimelineLibraries.PickFor(picked, ownMod);
        if (moves.Count == 0)
            return null;
        // The old imports stay, for undo; the new ones are in before the edit, which may read their lengths.
        foreach (var (from, to, _) in moves)
        {
            session.Imports[to.GamePath] = to;
            if (to.Seconds > 0)
                session.Catalog.RememberSeconds(to.GamePath, to.Seconds);
            doc = TimelineWindowViews.Renamed(doc, from.GamePath, to.GamePath);
        }
        // One step: looks, pins and sound edits move with the paths.
        if (current.Change(doc))
            foreach (var (from, to, library) in moves)
                ImportMoved(from.GamePath, to.GamePath, library);
        return null;
    }

    /// <summary>A pending import moved into <paramref name="library"/> (null: the animation's mod): its row in the list follows it and says where it is.</summary>
    private void ImportMoved(string from, string to, TimelineLibraryFiles? library)
    {
        for (var index = 0; index < importedItems.Count; index++)
            if (string.Equals(importedItems[index].Item.Path, from, StringComparison.OrdinalIgnoreCase))
                importedItems[index] = importedItems[index] with
                {
                    Item = importedItems[index].Item with
                    {
                        Path = to,
                        Origin = library != null ? TimelineCatalogOrigin.Library : TimelineCatalogOrigin.Mod,
                        Detail = library?.Name ?? ImportedDetail,
                    },
                };
        importsVersion++;
    }

    /// <summary> For props: the animation the prop plays, as the emote that uses it does, none, or another one. </summary>
    private void DrawWeaponChoice()
    {
        var timelines = session.Catalog.Data.WeaponTimelines;
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        using var combo = ImRaii.Combo("Prop animation", WeaponLabel(timelines));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("What the prop plays after it appears.");
        if (!combo.Success)
        {
            if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                pickerWeapon = LinkUi.ComboWheel.Pick([WeaponAsListed, WeaponNone, .. timelines.Select(timeline => timeline.Id)], pickerWeapon, steps);
            return;
        }
        if (ImGui.Selectable("Same as its emote", pickerWeapon == WeaponAsListed))
            pickerWeapon = WeaponAsListed;
        if (ImGui.Selectable("None (prop stays still)", pickerWeapon == WeaponNone))
            pickerWeapon = WeaponNone;
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(timelines.Length, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var timeline = timelines[index];
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(timeline.Key, pickerWeapon == timeline.Id))
                        pickerWeapon = timeline.Id;
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextColored(Theme.Muted, timeline.Id.ToString(CultureInfo.InvariantCulture));
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    private string WeaponLabel(ImmutableArray<TimelineWeaponTimeline> timelines)
    {
        switch (pickerWeapon)
        {
            case WeaponAsListed: return "Same as its emote";
            case WeaponNone: return "None (prop stays still)";
        }
        foreach (var timeline in timelines)
            if (timeline.Id == pickerWeapon)
                return timeline.Key;
        return "Animation " + pickerWeapon.ToString(CultureInfo.InvariantCulture);
    }

    private ushort? WeaponChoice(TimelinePropModel prop) => pickerWeapon switch
    {
        WeaponAsListed => prop.WeaponTimeline,
        WeaponNone => null,
        var id => (ushort)id,
    };

    /// <summary> For props: the game's props, or a model from one of the user's mods. </summary>
    private void DrawPropSource()
    {
        if (ImGui.RadioButton("Game props", !pickerFromMod))
            pickerFromMod = false;
        ImGui.SameLine(0, Theme.Scaled(12));
        if (ImGui.RadioButton("From a mod", pickerFromMod))
            pickerFromMod = true;
    }

    /// <summary> From a mod: the mod (Penumbra's list, with a search) and the summon slot the prop goes on. </summary>
    private void DrawModChoice()
    {
        PollMods();
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        using (var combo = ImRaii.Combo("Mod", pickerMod?.Name ?? (modsTask != null ? "Reading the mod list" : "Choose a mod")))
        {
            if (combo.Success)
            {
                if (ImGui.IsWindowAppearing())
                    ImGui.SetKeyboardFocusHere();
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##prop-mod-filter", "Search mods", ref modFilter, 128);
                var filter = modFilter.Trim();
                var shown = filter.Length == 0 ? mods : [.. mods.Where(mod => mod.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                                                            mod.Directory.Contains(filter, StringComparison.OrdinalIgnoreCase))];
                var clipper = ImGui.ImGuiListClipper();
                try
                {
                    clipper.Begin(shown.Length, -1);
                    while (clipper.Step())
                        for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                        {
                            var mod = shown[index];
                            using var id = ImRaii.PushId(index);
                            if (ImGui.Selectable(mod.Name, pickerMod?.Directory == mod.Directory) && pickerMod?.Directory != mod.Directory)
                            {
                                pickerMod = mod;
                                modModels = null;
                                modModelsError = null;
                            }
                        }
                    clipper.End();
                }
                finally
                {
                    clipper.Destroy();
                }
            }
        }
        if (modsError != null)
            ImGui.TextColored(Theme.Warning, modsError);
    }

    /// <summary> Asks Penumbra for its mods once each time the picker opens in From a mod, and takes the answer once it is in. </summary>
    private void PollMods()
    {
        if (modsTask is { IsCompleted: true } done)
        {
            modsTask = null;
            if (done.IsCompletedSuccessfully)
            {
                mods = done.Result;
                modsError = null;
                // A mod gone from the list can't be picked from.
                if (pickerMod is { } chosen && !mods.Any(mod => mod.Directory == chosen.Directory))
                    pickerMod = null;
            }
            else
                modsError = $"The mod list could not be read. {TimelineSession.ErrorText(done.Exception)}";
        }
        if (modsAsked || modsTask != null || session.Animations is not { } service)
            return;
        modsAsked = true;
        modsTask = service.InstalledModsAsync();
    }

    /// <summary>
    /// The chosen mod's models that can be props, read on a task under its current settings in the clip's collection
    /// (<see cref="ModOptionGroups.Selection"/>: its defaults when the collection has none); filtered by the search.
    /// </summary>
    private List<PropModelSources.PropCandidate> ModRows()
    {
        if (modModelsTask is { IsCompleted: true } done)
        {
            modModelsTask = null;
            if (done.IsCompletedSuccessfully)
                modModels = done.Result;
            // Another mod may have been chosen while this one was read.
            else if (modModelsFor == pickerMod?.Directory)
                modModelsError = $"The mod's files could not be read. {TimelineSession.ErrorText(done.Exception)}";
        }
        if (pickerMod is not { } mod)
            return [];
        if (modModels is { } models && models.Directory == mod.Directory)
        {
            var filter = pickerFilter.Trim();
            return [.. models.Models.Where(model => filter.Length == 0 || model.GamePath.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        }
        if (modModelsTask == null && modModelsError == null && session.Animations is { } service && session.Source is { } source)
        {
            var collection = source.Capture.CollectionId;
            modModelsFor = mod.Directory;
            // The character's bones, read here on the framework thread: a model that bends with only these can be a prop.
            var bones = ActorBones();
            modModelsTask = Task.Run(async () =>
            {
                var settings = await service.ModSettingsAsync(collection, mod.Directory).ConfigureAwait(false);
                // The settings may come back on the framework thread: the mod's files are read off it.
                return await Task.Run(() => new ModModels(mod.Directory, PropModelSources.ModModels(mod.Root, settings, bones))).ConfigureAwait(false);
            });
        }
        return [];
    }

    /// <summary> The drawn character's bone names, any case; none when no character is drawn. Framework thread only. </summary>
    private IReadOnlySet<string> ActorBones()
    {
        string[]? names;
        try { names = session.Playback.ActorBoneNames(); }
        catch (InvalidOperationException) { names = null; }
        return new HashSet<string>(names ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The chosen mod's models: a click resolves one into a prop. One that bends with the character's bones is tagged and
    /// rides a game prop slot; one that uses bones the character lacks is shown but can't be picked.
    /// </summary>
    private void DrawModRows(TimelineEditor current, List<PropModelSources.PropCandidate> models)
    {
        if (pickerMod is not { } mod)
        {
            ImGui.TextColored(Theme.Hint, "Choose a mod.");
            return;
        }
        if (modModelsError != null)
        {
            ImGui.TextColored(Theme.Warning, modModelsError);
            if (ImGui.SmallButton("Retry"))
                modModelsError = null;
            return;
        }
        if (modModelsTask != null || modModels?.Directory != mod.Directory)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Reading mod files");
            return;
        }
        if (models.Count == 0)
        {
            ImGui.TextColored(Theme.Hint, "No models in this mod can be used as props.");
            return;
        }
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(models.Count, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var model = models[index];
                    using var id = ImRaii.PushId(index);
                    bool clicked;
                    var usable = model.Kind != PropModelKind.Unusable;
                    using (ImRaii.Disabled(!usable || propTask != null || session.ReadOnly))
                        clicked = ImGui.Selectable(model.Label);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(model.Kind switch
                        {
                            PropModelKind.Bends => model.GamePath + "\nUses a game prop slot.",
                            PropModelKind.Unusable => model.GamePath + "\nUses bones this character doesn't have.",
                            _ => model.GamePath,
                        });
                    if (model.Kind == PropModelKind.Bends)
                    {
                        ImGui.SameLine(0, Theme.Gap);
                        ImGui.TextColored(Theme.Muted, "bends");
                    }
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextColored(Theme.Muted, mod.Name);
                    if (clicked)
                        StartPropPick(current, mod, model);
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    /// <summary>
    /// Picks <paramref name="model"/> of <paramref name="mod"/>: its private set and a body to resolve it under now, so a
    /// full timeline says so at once, then on a task the mod's current files, the snapshot and the search for a body
    /// free outside the timeline too (<see cref="PropModelSources.FindBody"/>: the bodies the animation's own mod maps
    /// when it can be saved in place, and Penumbra's answer for each model path in the clip's collection);
    /// <see cref="PollPropPick"/> chooses its body and places it.
    /// </summary>
    private void StartPropPick(TimelineEditor current, (string Directory, string Name, string Root) mod, PropModelSources.PropCandidate model)
    {
        pickerError = null;
        if (propTask != null || session.Animations is not { } service || session.Source is not { } source)
            return;
        if (session.ReadOnly)
        {
            pickerError = "Wait for the save to finish.";
            return;
        }
        if (model.Kind == PropModelKind.Bends)
        {
            StartSlotPick(current, service, source, mod, model);
            return;
        }
        var set = PropModelSources.TargetSet(model.GamePath);
        if (PropModelSources.BodyFor(current.Document, mod.Directory, model.GamePath, set, session.GameFileExists) is not { } body)
        {
            pickerError = "No free model number left for this prop.";
            return;
        }
        var collection = source.Capture.CollectionId;
        var taken = PropModelSources.Taken(current.Document);
        // The animation's own mod, when a save can write into it: the bodies it maps are taken even with their option off.
        var inPlace = AnimationResources.CanReplace(source.Resource) ? source.Resource.ModRoot : null;
        propPick = new PropPick(model.Label, pickerFrame, pickerSummon, TimelineSession.ClipKey(source), loadGeneration);
        Func<string, byte[]?> game = path => session.Data.GetFile(path)?.Data;
        propTask = Task.Run(async () =>
        {
            var settings = await service.ModSettingsAsync(collection, mod.Directory).ConfigureAwait(false);
            // The settings may come back on the framework thread: the mod's files are read off it.
            var (resolved, mapped) = await Task.Run(() => (
                PropModelSources.Resolve(mod.Directory, mod.Name, model.GamePath, set, body, PropModelSources.ModFiles(mod.Root, settings), game, session.GameFileExists),
                inPlace is null ? new HashSet<(ushort, ushort)>() : PropModelSources.ModBodies(inPlace))).ConfigureAwait(false);
            if (PropModelSources.PickProblem(resolved, session.GameFileExists) != null)
                return new PropPicked(resolved, null);
            // Each model path is resolved on the framework thread (the service hops there), one body at a time.
            var bodies = await PropModelSources.FindBody(resolved, taken, mapped, session.GameFileExists,
                path => service.ResolvePathAsync(collection, path)).ConfigureAwait(false);
            return new PropPicked(resolved, bodies);
        });
    }

    /// <summary>
    /// Picks <paramref name="model"/>, which bends, onto a game prop slot (<see cref="GearPropSlots.Find"/>, on a task, for
    /// the timeline as it is now): Penumbra resolves each slot's skeleton path in the clip's collection, the animation's own
    /// mod counts when it can be saved in place, and the game skeleton's bones are read on the framework thread (Havok).
    /// </summary>
    private void StartSlotPick(TimelineEditor current, AnimationEditService service, AnimationTimelineSource source,
        (string Directory, string Name, string Root) mod, PropModelSources.PropCandidate model)
    {
        var collection = source.Capture.CollectionId;
        var doc = current.Document;
        var inPlace = AnimationResources.CanReplace(source.Resource) ? source.Resource.ModRoot : null;
        propPick = new PropPick(model.Label, pickerFrame, pickerSummon, TimelineSession.ClipKey(source), loadGeneration, Bends: true);
        Func<string, byte[]?> game = path => session.Data.GetFile(path)?.Data;
        propTask = Task.Run(async () =>
        {
            var settings = await service.ModSettingsAsync(collection, mod.Directory).ConfigureAwait(false);
            // The settings may come back on the framework thread: the mod's files are read off it.
            var (effective, bones) = await Task.Run(() =>
            {
                var files = PropModelSources.ModFiles(mod.Root, settings);
                var mdl = files.TryGetValue(model.GamePath, out var file) ? File.ReadAllBytes(file) : game(model.GamePath);
                return (files, mdl is null ? [] : PropModelSources.ItemBones(mdl));
            }).ConfigureAwait(false);
            // The service hops to the framework thread for each path; the sklb is read off it, its bones parsed on it.
            var slot = await GearPropSlots.Find(doc, mod.Directory, model.GamePath, bones, inPlace,
                path => service.ResolvePathAsync(collection, path), SlotBones).ConfigureAwait(false);
            if (slot is null)
                return new PropPicked(null, null, NoSlot);
            // The framework thread may have answered last: the copy's files are read off it.
            return await Task.Run(() => new PropPicked(
                PropModelSources.ResolveOnSlot(mod.Directory, mod.Name, model.GamePath, slot, bones, effective, game, session.GameFileExists), null)).ConfigureAwait(false);
        });

        async Task<IReadOnlyList<string>?> SlotBones(GearPropSlot slot)
        {
            var sklb = await Task.Run(() => game(GearPropSlots.SkeletonPath(slot.Set))).ConfigureAwait(false);
            if (sklb is null)
                return null;
            try { return await session.Framework.RunOnFrameworkThread(() => AnimationSkeleton.Inspect(sklb).Bones.Select(bone => bone.Name).ToArray()).ConfigureAwait(false); }
            catch (InvalidDataException) { return null; }
        }
    }

    /// <summary>
    /// Places a resolved prop from a mod once its task is done, into the clip it was picked for, on the body
    /// <see cref="PropModelSources.BodyFor(TimelineDocument, TimelinePropSource, Func{string, bool}, ushort, Func{ushort, bool})"/>
    /// gives it then from the pick's search. Closes the picker when it is still open.
    /// </summary>
    private void PollPropPick()
    {
        if (propTask is not { IsCompleted: true } task)
            return;
        propTask = null;
        var pick = propPick;
        propPick = null;
        var open = pickerShownFrame >= ImGui.GetFrameCount() - 1;
        void Fail(string message)
        {
            if (open)
                pickerError = message;
            else
                importError = message;
        }
        if (pick == null)
            return;
        if (!task.IsCompletedSuccessfully)
        {
            Fail($"{pick.Label} could not be read. {TimelineSession.ErrorText(task.Exception)}");
            return;
        }
        var (picked, bodies, refused) = task.Result;
        if (refused != null || picked is not { } source)
        {
            Fail(refused ?? NoSlot);
            return;
        }
        if (session.Editor is not { } editor || session.Source is not { } loaded || TimelineSession.ClipKey(loaded) != pick.Clip || pick.Generation != loadGeneration)
        {
            Fail("The timeline changed. Pick the prop again.");
            return;
        }
        if (source.Slot is { } slot)
        {
            if (PropModelSources.PickProblem(source, session.GameFileExists) is { } problem)
            {
                Fail(problem);
                return;
            }
            // Another bending item may have taken the slot's set in the timeline meanwhile.
            if (GearPropSlots.Held(editor.Document, source.ModDirectory, source.SourceModel).Contains(slot.Set))
            {
                Fail("The timeline changed. Pick the prop again.");
                return;
            }
            // It plays its clip for the race of the file being edited (its path's, as the race copies go by; the catalog's
            // follows the character's face); the game loads a prop from a mod only on Summon 0 (TimelineEdits.ModPropSlots).
            var race = TimelineWindowViews.RaceOf(loaded.Resource.GamePath);
            if (Place(editor, TimelineAddKind.Prop, pick.Frame, null, "", [], GearPropRows.PropModel(source, race), summon: 0))
            {
                if (open)
                    pickerClose = true;
            }
            else if (!open)
                importError = pickerError;
            return;
        }
        if (bodies is null)
        {
            Fail(PropModelSources.PickProblem(source, session.GameFileExists) ?? PropModelSources.UnsavableMaterial);
            return;
        }
        // The body is chosen now, from the snapshot and the timeline as they are: the same files share a prop's body,
        // other files (the mod's options changed) get their own, the one the search found free outside the timeline.
        if (PropModelSources.BodyFor(editor.Document, source, session.GameFileExists, bodies.Start, bodies.Outside) is not { } body)
        {
            // None free, or the timeline took the free one meanwhile (the search didn't ask about the others).
            Fail(bodies.Free is null ? "No free model number left for this prop." : "The timeline changed. Pick the prop again.");
            return;
        }
        source = PropModelSources.Rebodied(source, body);
        // The game loads a prop from a mod only on Summon 0 (TimelineEdits.ModPropSlots).
        if (Place(editor, TimelineAddKind.Prop, pick.Frame, null, "", [], new TimelinePropModel(source.Set, source.Body, 1, null, source), summon: 0))
        {
            if (open)
                pickerClose = true;
        }
        else if (!open)
            importError = pickerError;
    }

    /// <summary> The picker's rows: this kind's imports first, then the catalog's list, then the faces of the mods' expression sets, filtered. </summary>
    private List<TimelineCatalogItem> PickerRows()
    {
        var data = session.Catalog.Data;
        var list = pickerKind switch
        {
            TimelineAddKind.Expression => data.Expressions,
            TimelineAddKind.LipSync => data.LipShapes,
            TimelineAddKind.Sound => data.Sounds,
            TimelineAddKind.Effect => data.Effects,
            _ => data.Props,
        };
        if (list.IsDefault)
            list = [];
        var from = pickerKind == TimelineAddKind.Prop ? null : pickerFrom;
        if (list == pickerRowsSource && pickerKind == pickerRowsKind && importsVersion == pickerRowsImports &&
            installedVersion == pickerRowsInstalled && string.Equals(pickerFilter, pickerRowsFilter, StringComparison.Ordinal) &&
            from == pickerRowsFrom && LibraryReader.Revision == pickerRowsLibraries)
            return pickerRows;
        pickerRows.Clear();
        var filter = pickerFilter.Trim();
        // The animation's mod's own imports are listed under its From choice too.
        foreach (var imported in importedItems)
            if (imported.Kind == pickerKind && Matches(imported.Item, filter) &&
                (From(imported.Item, from) || imported.Item is { Origin: TimelineCatalogOrigin.Mod, Detail: ImportedDetail } && OwnMod(from)))
                pickerRows.Add(imported.Item);
        // A file of the animation's mod that is also a library's is listed once, as the library's.
        var inLibraries = LibraryReader.Rows(pickerKind).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
            if (!(item.Origin == TimelineCatalogOrigin.Mod && inLibraries.Contains(item.Path)) && Matches(item, filter) && From(item, from))
                pickerRows.Add(item);
        // A library file imported here and saved since is listed once, as the import.
        var listed = importedItems.Where(imported => imported.Kind == pickerKind).Select(imported => imported.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LibraryReader.Rows(pickerKind))
            if (!listed.Contains(item.Path) && Matches(item, filter) && From(item, from))
                pickerRows.Add(item);
        // The game's sets as the collection loads them, read now: a mod may make one's faces move, and a face placed from it
        // takes that length (TimelineEdits.PlacedFrames).
        if (pickerKind is TimelineAddKind.Expression or TimelineAddKind.LipSync)
            foreach (var pack in list.SelectMany(item => item.Packs).Distinct(StringComparer.OrdinalIgnoreCase))
                session.PackFrames(pack);
        foreach (var item in Installed())
            if (Matches(item, filter) && From(item, from))
                pickerRows.Add(item);
        pickerRowsSource = list;
        pickerRowsKind = pickerKind;
        pickerRowsImports = importsVersion;
        pickerRowsInstalled = installedVersion;
        pickerRowsFilter = pickerFilter;
        pickerRowsFrom = from;
        pickerRowsLibraries = LibraryReader.Revision;
        return pickerRows;
    }

    /// <summary> The faces or lip shapes the mods' expression sets add, for the open picker's kind. </summary>
    private ImmutableArray<TimelineCatalogItem> Installed() => pickerKind switch
    {
        TimelineAddKind.Expression => installedFaces,
        TimelineAddKind.LipSync => installedLips,
        _ => [],
    };

    /// <summary>
    /// Whether a row comes from <paramref name="from"/>: any (null), the game (<see cref="GameRows"/>) or the mod or library of that name.
    /// </summary>
    private static bool From(TimelineCatalogItem item, string? from) =>
        from == null ||
        (from == GameRows
            ? item.Origin is TimelineCatalogOrigin.Resident or TimelineCatalogOrigin.Expression or TimelineCatalogOrigin.Emote or TimelineCatalogOrigin.Common
            : item.Origin is TimelineCatalogOrigin.Installed or TimelineCatalogOrigin.Mod or TimelineCatalogOrigin.Library &&
              string.Equals(item.Detail, from, StringComparison.Ordinal));

    /// <summary>
    /// The pickers' source filter: every row, the game's own, or one mod's: for faces an expression set's mod, for sounds
    /// and effects the animation's mod or a library ticked for the kind.
    /// </summary>
    private void DrawModFilter()
    {
        var files = pickerKind is TimelineAddKind.Sound or TimelineAddKind.Effect;
        string[] mods = files ? SourceNames()
            : [.. Installed().Select(item => item.Detail).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase)];
        if (pickerFrom is { Length: > 0 } gone && !mods.Contains(gone, StringComparer.Ordinal))
            pickerFrom = null;
        string?[] choices = [null, GameRows, .. mods];
        static string Label(string? from) => from == null ? "All mods and the game" : from == GameRows ? "The game" : from;
        ImGui.SetNextItemWidth(Theme.Scaled(320));
        using var combo = ImRaii.Combo("From##timeline-picker-from", Label(pickerFrom));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(files ? "Show only one source." : "Show only faces from one mod or the game.");
        if (!combo.Success)
        {
            if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                pickerFrom = LinkUi.ComboWheel.Pick(choices, pickerFrom, steps);
            return;
        }
        for (var index = 0; index < choices.Length; index++)
        {
            using var id = ImRaii.PushId(index);
            if (ImGui.Selectable(Label(choices[index]), choices[index] == pickerFrom))
                pickerFrom = choices[index];
        }
    }

    /// <summary> For sounds and effects: the animation's mod (the catalog's rows from it), then the libraries ticked for the kind in the settings. </summary>
    private string[] SourceNames()
    {
        var data = session.Catalog.Data;
        var list = pickerKind == TimelineAddKind.Sound ? data.Sounds : data.Effects;
        if (list.IsDefault)
            list = [];
        if (list != modNamesOf.List)
            modNamesOf = (list, [.. list.Where(item => item.Origin == TimelineCatalogOrigin.Mod && item.Detail.Length > 0).Select(item => item.Detail)
                .Distinct(StringComparer.Ordinal)]);
        // The animation's mod is a choice while it has imports of the kind, even with no files of the kind yet.
        string[] own = importedItems.Any(imported => imported.Kind == pickerKind && imported.Item is { Origin: TimelineCatalogOrigin.Mod, Detail: ImportedDetail }) &&
                  OwnModName is { } name ? [name] : Array.Empty<string>();
        // The libraries by the names their rows carry (TimelineLibraries.DisplayName), as the last read found them.
        return [.. modNamesOf.Names.Concat(own).Concat(LibraryReader.Of(pickerKind).Select(library => library.Name)).Distinct(StringComparer.Ordinal)];
    }

    // An import into the animation's mod, as its row says.
    private const string ImportedDetail = "Imported";

    // The animation's mod by the name its catalog rows carry: its folder (TimelineCatalogBuilder).
    private string? OwnModName => session.Source?.Resource.ModDirectory is { Length: > 0 } directory ? directory : null;

    /// <summary>Whether <paramref name="from"/> is the animation's mod's choice.</summary>
    private bool OwnMod(string? from) =>
        from is { Length: > 0 } && (string.Equals(from, OwnModName, StringComparison.Ordinal) || modNamesOf.Names.Contains(from, StringComparer.Ordinal));

    private static bool Matches(TimelineCatalogItem item, string filter) =>
        filter.Length == 0 ||
        item.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        item.Sources.Any(source => source.Contains(filter, StringComparison.OrdinalIgnoreCase)) ||
        item.Path.Contains(filter, StringComparison.OrdinalIgnoreCase);

    /// <summary> The rows in view only; returns true when one was picked and placed. </summary>
    private bool DrawPickerList(TimelineEditor current, List<TimelineCatalogItem> rows)
    {
        if (rows.Count == 0)
        {
            ImGui.TextColored(Theme.Hint, session.Catalog.State == TimelineCatalogState.Ready || session.CatalogKey == null ? "Nothing to show." : "The lists are still being built.");
            return false;
        }
        var picked = false;
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(rows.Count, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var item = rows[index];
                    using var id = ImRaii.PushId(index);
                    bool clicked;
                    // A library file off in the collection can still be placed.
                    using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, item.Off))
                        clicked = ImGui.Selectable(item.Label);
                    if (ImGui.IsItemHovered() && item.Path.Length > 0)
                        ImGui.SetTooltip(TimelineWindowViews.PackTip(item.Path, item.Packs, current.Document.FacePack, current.ChoosePack(item.Packs, pickerTarget),
                                             session.CopiedFacesPlace()) +
                                         (item.Off ? "\nOff in this collection." : ""));
                    if (item.Detail.Length > 0)
                    {
                        ImGui.SameLine(0, Theme.Gap);
                        ImGui.TextColored(Theme.Muted, item.Detail);
                    }
                    if (clicked && !picked)
                        picked = Place(current, pickerKind, pickerFrame, pickerTarget, item.Path, item.Packs, item.Prop, item.Frames ?? 0, stroke: pickerStroke);
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
        return picked;
    }

    /// <summary>
    /// Adds an event of <paramref name="kind"/> at <paramref name="frame"/>, or gives the event
    /// <paramref name="target"/> a new path or prop model. Sets <see cref="pickerError"/> when refused.
    /// A face comes from one of the expression libraries that hold it (<paramref name="packs"/>), switching
    /// the timeline's when another holds all its faces, else keeping a set of its own (<see cref="TimelineEditor.ChoosePack"/>).
    /// Lip sync plays at its own speed, so it gets the motion's own <paramref name="frames"/> when known; so does a moving face, up to
    /// the clip's end. A prop ignores
    /// <paramref name="frame"/>: it lasts from <see cref="TimelineTemplates.PropStart"/> to the clip's end. It goes on
    /// summon slot <paramref name="summon"/>, or without one the first slot free over the span it lands on
    /// (<see cref="TimelineEdits.LandedSummon"/>); one from a mod stays still and takes Summon 0, moving a vanilla one there to
    /// Summon 1 (<see cref="TimelineEdits.ModPropSlots"/>).
    /// </summary>
    private bool Place(TimelineEditor current, TimelineAddKind kind, int frame, string? target, string path, ImmutableArray<string> packs,
        TimelinePropModel? prop, int frames = 0, int? summon = null, string? stroke = null)
    {
        pickerError = null;
        if (session.ReadOnly)
        {
            pickerError = "Wait for the save to finish.";
            return false;
        }
        if (stroke != null)
            return ChooseStroke(current, stroke, path);
        var choice = current.ChoosePack(packs, target);
        var pack = choice.Pack;
        if (kind is TimelineAddKind.Expression or TimelineAddKind.LipSync)
            frames = TimelineEdits.PlacedFrames(path, pack, session.PackFrames, frames);
        if (target != null)
            return Replace(current, kind, target, path, choice, prop);
        if (kind == TimelineAddKind.Prop && prop is { Source: null })
            prop = prop with { WeaponTimeline = WeaponChoice(prop) };
        // A moving face plays whole over its length, so it starts at its own, short of the clip's end: an idle replays its
        // events each time its timeline reaches the last one's end.
        var room = current.Document.Length - frame;
        var length = kind == TimelineAddKind.LipSync ? frames
            : kind == TimelineAddKind.Expression && frames > TimelineDocument.PoseFrames && room > 0 ? Math.Min(frames, room) : 0;
        if (kind == TimelineAddKind.Prop)
        {
            // A prop shows for the whole clip, so it stays when the clip loops.
            frame = Math.Min(TimelineTemplates.PropStart, Math.Max(0, current.Document.Length - 1));
            length = Math.Max(1, current.Document.Length - frame);
        }
        ImmutableArray<TimelineEvent> events;
        try
        {
            var request = new TimelineAddRequest(kind, frame, path, length, pack, prop,
                current.Document.Length, kind == TimelineAddKind.Prop ? summon ?? 0 : 0);
            events = TimelineTemplates.Create(request);
            // The Add moves a prop that would run past the end back to fit, so its slot is the one free where it lands.
            if (kind == TimelineAddKind.Prop && summon == null && TimelineEdits.LandedSummon(current.Document, events) is var free and not 0)
                events = TimelineTemplates.Create(request with { Summon = free });
        }
        catch (InvalidDataException e)
        {
            pickerError = e.Message;
            return false;
        }
        if (current.Add(events, pack, choice.Switches))
        {
            current.Reveal(frame);
            return true;
        }
        pickerError = current.LastError ?? "Could not add this item.";
        return false;
    }

    /// <summary>
    /// Makes <paramref name="path"/> penetration or impact layer <paramref name="layerKey"/>'s hit sound, its first sound playing any
    /// alternative, the timing kept, as one undo step; its hits come once its strokes or hits are found. Sets <see cref="pickerError"/> when refused.
    /// </summary>
    private bool ChooseStroke(TimelineEditor current, string layerKey, string path)
    {
        if (MotionEdits.Find(current.Document, layerKey) is not { } layer || !StrokeHits.Takes(layer))
        {
            pickerError = "That layer no longer exists.";
            return false;
        }
        var was = layer.Penetration?.Sound ?? layer.Impact?.Sound;
        var sound = was != null ? was with { Path = path, Entry = 0, Pin = null } : new StrokeSound(path);
        return Applied(current, current.Commit(StrokeHits.WithSound(current.Document, layerKey, sound)));
    }

    /// <summary>The sound picker's title for layer <paramref name="layerKey"/>'s hit sound: per stroke, or per hit for an impact layer.</summary>
    private static string StrokeTitle(TimelineDocument? doc, string layerKey) =>
        doc != null && MotionEdits.Find(doc, layerKey) is { Kind: MotionLayerKind.Impact } ? "Choose the sound for each hit" : "Choose the sound for each stroke";

    /// <summary> The name the picker lists a face or lip motion by, else the motion's own. </summary>
    private string FaceLabel(string motion)
    {
        var data = session.Catalog.Data;
        return data.Expressions.Concat(data.LipShapes).Concat(installedFaces).Concat(installedLips)
            .FirstOrDefault(item => string.Equals(item.Path, motion, StringComparison.Ordinal))?.Label ?? motion;
    }

    private bool Replace(TimelineEditor current, TimelineAddKind kind, string key, string path, TimelinePackChoice choice, TimelinePropModel? prop)
    {
        var doc = current.Document;
        if (TimelineEdits.Find(doc, key) is not { } ev)
        {
            pickerError = "That event no longer exists.";
            return false;
        }
        if (kind == TimelineAddKind.Prop)
        {
            if (prop == null)
            {
                pickerError = "Pick a prop model.";
                return false;
            }
            var values = (ev.Values ?? ImmutableDictionary<string, double>.Empty)
                .SetItem("Model", prop.Model).SetItem("Body", prop.Body).SetItem("Variant", prop.Variant);
            return Applied(current, current.Replace(ev with { Values = values }));
        }
        // A face from a library the timeline does not load yet brings the library with it, as one step.
        return Applied(current, current.ReplaceFace(ev with { Path = path }, choice));
    }

    /// <summary>
    /// Whether a change of the event went in. The editor refuses one while a drag runs; one that
    /// changed nothing (the event already had it) counts as done.
    /// </summary>
    private bool Applied(TimelineEditor current, bool changed)
    {
        if (changed || current.Gesture == TimelineGesture.None)
            return true;
        pickerError = "Finish the drag first.";
        return false;
    }

    /// <summary> An import placed where the picker adds, or in place of the event it chooses for. </summary>
    private ImportJob PickerJob(TimelineAddKind kind)
    {
        var target = session.Editor != null ? TimelineEdits.Find(session.Editor.Document, pickerTarget) : null;
        string? library = null, folder = null;
        if (ChosenLibrary(kind) is { } chosen && saveFolders.TryGetValue((kind, chosen.ModDirectory), out var text) && TimelineWindowViews.LibraryFolder(text, kind, out _) is { } valid)
            (library, folder) = (chosen.ModDirectory, valid);
        return new ImportJob(kind, pickerFrame, pickerTarget, string.Empty, session.Source is { } current ? TimelineSession.ClipKey(current) : null,
            loadGeneration, target?.Path, Library: library, Folder: folder, Stroke: pickerStroke);
    }

    private void OpenImportDialog(TimelineAddKind kind)
    {
        var job = PickerJob(kind);
        var volume = importVolume / 100f;
        var sound = kind == TimelineAddKind.Sound;
        session.FileDialog.OpenFileDialog(sound ? "Choose a sound" : "Choose an effect", sound ? TimelineWindowViews.SoundFilter : TimelineWindowViews.EffectFilter,
            (success, files) =>
            {
                if (success && files.Count > 0)
                    StartFileImport(job with { Name = Path.GetFileName(files[0]) }, files[0], volume);
            }, 1, lastImportFolder, false);
    }

    /// <summary> A picked file: one that needs ffmpeg asks for the sound tools first while they are missing. </summary>
    private void StartFileImport(ImportJob job, string file, float volume)
    {
        if (job.Kind == TimelineAddKind.Sound && tools is { Installed: false } && AudioImport.NeedsConverter(Path.GetExtension(file)))
        {
            linkJob = job;
            linkVolume = volume;
            pendingFile = file;
            linkPopup.OpenForFile();
            return;
        }
        StartImport(job, file, volume);
    }

    /// <summary> Converts and checks the file on a task; the result is placed when the task is polled. </summary>
    private void StartImport(ImportJob job, string file, float volume)
    {
        if (importTask != null)
        {
            importError = "Another file is still importing.";
            return;
        }
        importError = null;
        importMessage = null;
        importing = job;
        lastImportFolder = Path.GetDirectoryName(file);
        if (job.Kind != TimelineAddKind.Sound)
        {
            importTask = Task.Run(() => TimelineImports.Effect(file, session.GameFileExists));
            return;
        }
        importCancel?.Dispose();
        importCancel = new CancellationTokenSource();
        var token = importCancel.Token;
        importTask = Task.Run(() => SoundImport(file, volume, token), token);
    }

    /// <summary> A sound file as a timeline import; types other than .wav, .ogg and .scd go through ffmpeg, which <paramref name="token"/> stops. </summary>
    private TimelineImport SoundImport(string file, float volume, CancellationToken token) =>
        TimelineImports.Sound(file, volume, (path, level) => AudioImport.FromFile(path, session.ScdTemplate(), level, tools?.FfmpegPath, token),
            bytes => ScdFile.TrySeconds(bytes), bytes =>
            {
                // Throws for tables that don't parse.
                if (ScdFile.Info(bytes).SoundCount == 0)
                    throw new InvalidDataException("This SCD file has no sounds.");
            });

    /// <summary> Opens the link popup for a sound placed as <paramref name="job"/> says. </summary>
    private void OpenLink(ImportJob job, float volume)
    {
        if (tools == null)
            return;
        linkJob = job;
        linkVolume = volume;
        pendingFile = null;
        linkPopup.OpenForLink();
    }

    /// <summary> Opens the link popup for a sound to add to <paramref name="target"/>'s set, or to put in place of one of its sounds. </summary>
    public void OpenSoundLink(TimelineSoundTarget target) =>
        OpenLink(new ImportJob(TimelineAddKind.Sound, 0, null, string.Empty, session.Source is { } current ? TimelineSession.ClipKey(current) : null,
            loadGeneration, null, target), 1f);

    /// <summary> Stops a running link import or tools download and its processes (the window closed or the plugin unloads). </summary>
    public void CancelLink() => importCancel?.Cancel();

    private void DrawLinkPopup()
    {
        if (tools == null)
            return;
        linkPopup.Phase = linkActive && importTask != null ? linkPhase ?? "Downloading tools" : null;
        switch (linkPopup.Draw(tools.Status.Installed, out var request))
        {
            case SoundLinkChoice.Import when request != null:
                StartLinkImport(request);
                break;
            case SoundLinkChoice.DownloadForFile:
                StartToolsThenFile();
                break;
            case SoundLinkChoice.Cancel:
                if (linkActive)
                    CancelLink();
                else if (soundBatch is { } batch)
                {
                    // The sound tools were declined for a file of a batch: the rest isn't imported either.
                    soundQueue.Clear();
                    FinishBatch(batch);
                }
                pendingFile = null;
                break;
        }
    }

    private bool BeginLink(ImportJob job)
    {
        if (importTask != null)
        {
            linkPopup.Error = "Another file is still importing.";
            return false;
        }
        importError = null;
        importMessage = null;
        importing = job;
        linkActive = true;
        linkPhase = "Downloading tools";
        linkFileName = null;
        importCancel?.Dispose();
        importCancel = new CancellationTokenSource();
        return true;
    }

    private void InstallProgress(MediaToolsProgress progress) =>
        linkPhase = progress.Fraction is { } done ? string.Create(CultureInfo.InvariantCulture, $"Downloading tools {done * 100:0}%") : "Downloading tools";

    /// <summary> Downloads the link's part of the audio (the tools first when missing) and turns it into a sound on a task. </summary>
    private void StartLinkImport(LinkRequest request)
    {
        if (tools is not { } media || linkJob is not { } job || !BeginLink(job with { Name = string.Empty }))
            return;
        var volume = linkVolume;
        var token = importCancel!.Token;
        importTask = Task.Run(async () =>
        {
            if (!media.Installed)
                await media.InstallAsync(new Reporter<MediaToolsProgress>(InstallProgress), token).ConfigureAwait(false);
            return await LinkAudioImport.RunAsync(media, request, path =>
            {
                linkFileName = Path.GetFileName(path);
                return SoundImport(path, volume, token);
            }, new Reporter<LinkImportProgress>(progress => linkPhase = progress.Text), token, message => session.Log.Debug(message)).ConfigureAwait(false);
        }, token);
    }

    /// <summary> Downloads the sound tools, then imports the picked file that needed them. </summary>
    private void StartToolsThenFile()
    {
        if (tools is not { } media || linkJob is not { } job || pendingFile is not { } file || !BeginLink(job))
            return;
        var volume = linkVolume;
        var token = importCancel!.Token;
        lastImportFolder = Path.GetDirectoryName(file);
        importTask = Task.Run(async () =>
        {
            await media.InstallAsync(new Reporter<MediaToolsProgress>(InstallProgress), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            linkPhase = "Converting";
            return SoundImport(file, volume, token);
        }, token);
    }

    /// <summary>
    /// A link import or tools download that ended: cancelled leaves nothing, failed shows why in the popup
    /// (and the status line, in case the popup closed with the picker), done closes it and is placed as a file is.
    /// Returns the job to place, or null when there is nothing to place.
    /// </summary>
    private ImportJob? EndLink(Task<TimelineImport> task, ImportJob? job, bool cancelled)
    {
        linkActive = false;
        if (cancelled)
        {
            pendingFile = null;
            linkPopup.Close();
            return null;
        }
        if (task.IsFaulted)
        {
            linkPopup.Error = TimelineSession.ErrorText(task.Exception);
            importError = $"{(job is { Name.Length: > 0 } named ? named.Name : "The sound from the link")} could not be imported. {linkPopup.Error}";
            return null;
        }
        pendingFile = null;
        linkPopup.Close();
        return job is { Name.Length: 0 } && linkFileName is { } file ? job with { Name = file } : job;
    }

    public void PollImport()
    {
        PollPropPick();
        if (importTask is not { IsCompleted: true } task)
            return;
        var job = importing;
        // Each file of a batch says its own outcome, which the batch counts.
        if (soundBatch != null)
            (importError, importMessage) = (null, null);
        var finished = FinishImport(task);
        if (soundBatch is { } batch)
            ContinueBatch(batch, job, finished);
    }

    /// <summary> Places a finished import; false when it was cancelled. </summary>
    private bool FinishImport(Task<TimelineImport> task)
    {
        importTask = null;
        var job = importing;
        importing = null;
        var cancelled = importCancel?.IsCancellationRequested == true || task.IsCanceled || task.Exception?.InnerException is OperationCanceledException;
        importCancel?.Dispose();
        importCancel = null;
        if (linkActive && (job = EndLink(task, job, cancelled)) == null)
            return !cancelled;
        // A sound import stopped with its window (or clip) leaves nothing to say.
        if (cancelled)
            return false;
        if (task.IsFaulted || task.IsCanceled)
        {
            importError = $"{job?.Name ?? "The file"} could not be imported. {TimelineSession.ErrorText(task.Exception)}";
            return true;
        }
        var import = task.Result;
        // Into a library: its own file at a clean, free path in the chosen folder.
        TimelineLibraryFiles? library = null;
        if (job is { Library: { } directory, Folder: { } folder })
        {
            LibraryReader.Poll();
            var label = job.Name.Length > 0 ? job.Name : Path.GetFileName(import.GamePath);
            library = LibraryReader.Libraries.FirstOrDefault(found => string.Equals(found.ModDirectory, directory, StringComparison.OrdinalIgnoreCase));
            if (library == null)
            {
                importError = $"{TimelineLibraries.DisplayName(null, StoredName(directory), directory)} isn't installed.";
                return true;
            }
            try
            {
                var taken = TimelineLibraries.Taken(library, session.Imports.Keys, session.GameFileExists);
                import = TimelineLibraries.Retarget(import, TimelineLibraries.FreePath(folder, label, job.Kind, taken), library.ModDirectory);
            }
            catch (InvalidDataException e)
            {
                importError = $"{label} could not be imported. {e.Message}";
                return true;
            }
        }
        // The game path holds the content's hash, so the same path is the same file.
        var known = session.Imports.ContainsKey(import.GamePath);
        session.Imports[import.GamePath] = import;
        if (!known && job != null)
        {
            importedItems.Insert(0, new ImportedItem(job.Kind, library != null
                ? new TimelineCatalogItem(Path.GetFileNameWithoutExtension(job.Name), import.GamePath, TimelineCatalogOrigin.Library, library.Name)
                : new TimelineCatalogItem(Path.GetFileNameWithoutExtension(job.Name), import.GamePath, TimelineCatalogOrigin.Mod, ImportedDetail)));
            importsVersion++;
        }
        if (import.Seconds > 0)
            session.Catalog.RememberSeconds(import.GamePath, import.Seconds);
        var name = job?.Name ?? import.GamePath;
        if (job?.Sound is { } sound)
        {
            if (SoundJobStale(job) || session.Editor == null)
                importMessage = $"{name} was imported, but the timeline changed. Add it again.";
            else
                PlaceSound(session.Editor, sound, import, name);
            return true;
        }
        if (job == null || session.Editor == null || session.Source == null || job.Clip != TimelineSession.ClipKey(session.Source) || session.ReadOnly ||
            job.Target != null && (job.Generation != loadGeneration || TimelineEdits.Find(session.Editor.Document, job.Target) is not { } target ||
                                   TimelineWindowViews.PickerFor(target) != job.Kind || target.Path != job.TargetPath) ||
            job.Stroke != null && (job.Generation != loadGeneration || !StrokeHits.Takes(MotionEdits.Find(session.Editor.Document, job.Stroke))))
        {
            importMessage = $"{name} was imported. Pick it from the list to place it.";
            return true;
        }
        if (Place(session.Editor, job.Kind, job.Frame, job.Target, import.GamePath, [], null, stroke: job.Stroke))
            importMessage = $"{name} was imported.";
        else
            importError = $"{name} was imported but could not be placed. {pickerError}";
        return true;
    }

    /// <summary> Whether the clip a Sound file section import began on was closed, reloaded or made read-only meanwhile. </summary>
    private bool SoundJobStale(ImportJob job) =>
        session.Editor == null || session.Source == null || job.Clip != TimelineSession.ClipKey(session.Source) || session.ReadOnly || job.Generation != loadGeneration;

    /// <summary> After each file of a batch: counts it, then starts the next one, or says how the batch went. </summary>
    private void ContinueBatch(SoundBatch batch, ImportJob? job, bool finished)
    {
        if (finished && job != null && SoundJobStale(job))
        {
            batch.Failed.Add((job.Name, "The timeline changed."));
            soundQueue.Clear();
        }
        else if (importError != null)
            batch.Failed.Add((job?.Name ?? "A file", importError));
        else if (finished && batch.Full.Count == 0)
            batch.Added++;
        // Stopped with its window: the rest isn't imported, and nothing is said.
        if (!finished)
        {
            soundQueue.Clear();
            soundBatch = null;
            (importError, importMessage) = (null, null);
            return;
        }
        if (soundQueue.TryDequeue(out var next))
        {
            StartFileImport(next.Job, next.File, 1f);
            return;
        }
        FinishBatch(batch);
    }

    /// <summary> Ends a batch with one line for all of its files; nothing when none was added or failed. </summary>
    private void FinishBatch(SoundBatch batch)
    {
        soundBatch = null;
        (importError, importMessage) = (null, null);
        if (batch.Added == 0 && batch.Failed.Count == 0 && batch.Full.Count == 0)
            return;
        var (text, error) = TimelineWindowViews.SoundBatchNote(batch.Total, batch.Added, batch.Failed, batch.Full);
        if (error)
            importError = text;
        else
            importMessage = text;
    }

    /// <summary>
    /// How many frames a sound event visibly takes: once its file is read, as its changes leave it (its
    /// longest alternative, or the one it is pinned to, <see cref="TimelineWindowViews.SoundSpan"/>);
    /// until then the catalog's length of the file.
    /// </summary>
    public int VisibleFrames(TimelineEvent ev)
    {
        // Lips made from a sound show as long as the sound they follow plays.
        if (ev.LipsOf is { } soundKey)
            return session.Editor?.Document is { } doc && TimelineEdits.Find(doc, soundKey) is { } sound ? LipFrames(sound) : 0;
        if (ev.Magic != "C063" || ev.Path.Length == 0)
            return 0;
        if (session.Editor != null && session.Source is { } loaded && SoundSpanOf(session.Editor.Document, ev, loaded) is { Total: > 0 } span)
            return span.Total;
        var seconds = session.Catalog.Seconds(ev.Path);
        if (seconds == null)
            pendingLengths.Add(ev.Path);
        return TimelineWindowViews.SoundFrames(seconds);
    }

    /// <summary>
    /// How many frames the lips of <paramref name="sound"/> last (<see cref="LipSyncLinks"/>): its pinned alternative's length, else its
    /// first's, once its file is read; until then as long as it shows (<see cref="VisibleFrames"/>).
    /// </summary>
    public int LipFrames(TimelineEvent sound)
    {
        if (sound.Magic != "C063" || sound.Path.Length == 0)
            return 0;
        // While an edit settles, the sound as that edit leaves it (a cut changes its length), not as the document before it.
        if ((session.Editor?.History.Settling ?? session.Editor?.Document) is { } doc && TimelineSoundKey.Of(sound) is { } key &&
            soundFiles.ShownIfRead(doc, key) is { Seconds.IsEmpty: false } shown)
            return TimelineWindowViews.SoundSpan(shown.Seconds, sound.Pin is { } pin && shown.Ids.IndexOf(pin) is >= 0 and var index ? index : 0).Total;
        return VisibleFrames(sound);
    }

    /// <summary>
    /// The frames a sound event's clip is solid for and lasts (see <see cref="TimelineWindowViews.SoundSpan"/>);
    /// null before its file is read, which this starts. The path waits in pendingLengths until then.
    /// </summary>
    private (int Solid, int Total)? SoundSpanOf(TimelineDocument doc, TimelineEvent ev, AnimationTimelineSource loaded)
    {
        if (TimelineSoundKey.Of(ev) is not { } key || !key.Path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) ||
            !AnimationDependencies.SafeGamePath(key.Path))
            return null;
        var read = soundFiles.SoundFor(key.Path, loaded);
        if (read.Bytes == null)
        {
            if (read.Error == null)
                pendingLengths.Add(ev.Path);
            return null;
        }
        var written = soundFiles.ShownSound(doc, key, loaded);
        // Its first write (a kept dB or cut) runs on a task: lay out again once it ends, or the clip keeps the catalog's length.
        if (written == null)
            reworking.Add(key);
        if (written is not { Seconds.IsEmpty: false } shown)
            return null;
        return TimelineWindowViews.SoundSpan(shown.Seconds, ev.Pin is { } pin && shown.Ids.IndexOf(pin) is >= 0 and var index ? index : null);
    }

    // Counts PollLengths' calls, so it looks every 15th update; it runs outside the ImGui frame, so not by ImGui's frame count.
    private int lengthPolls;

    /// <summary> Lays the lanes out again once sound lengths that were being read, or first written, are known. </summary>
    public void PollLengths()
    {
        if (session.Editor is not { } editor || pendingLengths.Count == 0 && reworking.Count == 0 || ++lengthPolls % 15 != 0)
            return;
        var known = pendingLengths.RemoveWhere(path => session.Catalog.Seconds(path) != null || SoundReadEnded(path)) +
            reworking.RemoveWhere(key => session.Source is not { } loaded || soundFiles.ShownSound(editor.Document, key, loaded) != null);
        if (known == 0)
            return;
        // A different delegate drops the editor's cached layout.
        session.Editor.VisibleLength = null;
        session.Editor.VisibleLength = VisibleFrames;
    }

    /// <summary> Whether the inspector's read of the sound at <paramref name="path"/> has ended, so its clip can take its length. </summary>
    private bool SoundReadEnded(string path) =>
        session.Source is { } loaded && soundFiles.Started(path) && soundFiles.SoundFor(path, loaded) is { } read && (read.Bytes != null || read.Error != null);

    /// <summary>
    /// Opens the file dialog for sounds to add to <paramref name="target"/>'s set, or for a sound to put in place of one of
    /// its sounds. Several files are added one after another, each as a single one is.
    /// </summary>
    public void OpenSoundImport(TimelineSoundTarget target)
    {
        var job = new ImportJob(TimelineAddKind.Sound, 0, null, string.Empty, session.Source is { } current ? TimelineSession.ClipKey(current) : null, loadGeneration, null, target);
        session.FileDialog.OpenFileDialog(target.ReplaceId == null ? "Choose sounds to add" : "Choose a sound to put in its place", TimelineWindowViews.SoundFilter,
            (success, files) =>
            {
                if (!success || files.Count == 0)
                    return;
                if (files.Count > 1)
                {
                    if (importTask != null || soundBatch != null)
                    {
                        importError = "Another file is still importing.";
                        return;
                    }
                    soundBatch = new SoundBatch(files.Count);
                    foreach (var file in files.Skip(1))
                        soundQueue.Enqueue((job with { Name = Path.GetFileName(file) }, file));
                }
                StartFileImport(job with { Name = Path.GetFileName(files[0]) }, files[0], 1f);
            }, target.ReplaceId == null ? 0 : 1, lastImportFolder, false);
    }

    /// <summary> An imported file for the Sound file section, placed into its set (see <see cref="TimelineWindowViews.Placed"/>). </summary>
    private void PlaceSound(TimelineEditor current, TimelineSoundTarget target, TimelineImport import, string name)
    {
        if (session.Source is not { } loaded || soundFiles.ShownSound(current.Document, target.Key, loaded) is not { Model: { } model } shown || SoundFiles.EditOf(shown) is not { } edit)
        {
            importError = $"{name} was imported, but its sound file couldn't be read.";
            return;
        }
        int clips;
        try { clips = ScdEdits.Clips(import.Files[import.GamePath]).Length; }
        catch (InvalidDataException e)
        {
            importError = $"{name} can't be used. {e.Message}";
            return;
        }
        var (placed, error) = TimelineWindowViews.PlaceImport(edit, model, target.Key.Sound, target.ReplaceId, import.GamePath, clips, name);
        if (placed == null)
        {
            // In a batch, the files after this one aren't converted: the set is full for them too.
            if (error == TimelineWindowViews.SetFullError(name) && soundBatch is { } batch)
            {
                batch.Full.Add(name);
                batch.Full.AddRange(soundQueue.Select(q => q.Job.Name));
                soundQueue.Clear();
            }
            else
                importError = error;
            return;
        }
        if (ReferenceEquals(TimelineEdits.SetSound(current.Document, target.Key, placed), current.Document))
            importMessage = $"{name} is already in place.";
        else if (current.SetSound(target.Key, placed))
            importMessage = target.ReplaceId == null ? $"{name} was added." : $"Replaced the sound with {name}.";
        else
            importError = $"{name} was imported but could not be placed. Finish the drag first.";
    }
}
