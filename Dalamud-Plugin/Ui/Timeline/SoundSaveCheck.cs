using Dalamud.Bindings.ImGui;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Sound changes in a save: which mod files a save in place writes over, and the question when other
/// animations of the mod play one of them too. The answer holds for that save.
/// </summary>
internal sealed class SoundSaveCheck(TimelineSession session, SoundFiles soundFiles)
{
    private const string SoundAskPopup = "Change the sound everywhere?###timeline-sound-ask";

    /// <summary>
    /// A sound file a save would write over in place, how many other animations of the mod name it,
    /// whether the mod maps it to several files, and whether it replaces a game sound (the game's own
    /// animations play it then).
    /// </summary>
    private sealed record SharedSound(string Path, int Users, bool Several, bool Game, string? Library = null);

    // Save checks the mod for other animations that play the sounds it would write over in place,
    // for this document; the timeline is read-only meanwhile.
    private Task<List<SharedSound>>? soundCheck;
    private TimelineDocument? soundCheckDocument;
    // The sounds the question asks about, and the sound files the coming save writes over in place.
    private List<SharedSound>? soundAsk;
    private HashSet<string>? soundInPlace;
    // The sounds of your libraries the coming save writes over, by game path; every one is asked about.
    private Dictionary<string, TimelineLibraryTarget>? libraryInPlace;
    // The save Begin was given, started once the check or the answer lets it.
    private Action? startSave;

    /// <summary>Your sound and effect libraries, as Settings lists them.</summary>
    public Func<IReadOnlyList<TimelineLibrarySetting>>? Libraries { get; set; }

    /// <summary>The library sounds the coming save writes over (see <see cref="TimelineLibraries.Overwrites"/>), by game path.</summary>
    public IReadOnlyDictionary<string, TimelineLibraryTarget> LibraryTargets =>
        libraryInPlace ?? (IReadOnlyDictionary<string, TimelineLibraryTarget>)new Dictionary<string, TimelineLibraryTarget>();

    /// <summary>The mod is being checked for other animations playing the sounds.</summary>
    public bool Checking => soundCheck != null;

    /// <summary>The question about the sounds waits for an answer.</summary>
    public bool Asking => soundAsk != null;

    /// <summary> Forgets a check or a question, which belongs to the clip it was for. </summary>
    public void Forget()
    {
        soundCheck = null;
        soundCheckDocument = null;
        soundAsk = null;
        soundInPlace = null;
        libraryInPlace = null;
        startSave = null;
    }

    /// <summary> Starts the save <see cref="Begin"/> was given, once. </summary>
    private void Start()
    {
        var start = startSave;
        startSave = null;
        start?.Invoke();
    }

    /// <summary> The save started: the sound files it writes over in place are its own now. </summary>
    public void SaveStarted()
    {
        soundInPlace = null;
        libraryInPlace = null;
    }

    /// <summary>
    /// Save: in place, edited sounds of the clip's own mod are written over unless other animations of
    /// the mod (or of the game, for a game sound the mod replaces) play them too, which asks first. An
    /// edited sound of one of your libraries is written over in the library, for any save, and always asks
    /// first. Everything else saves at once (<paramref name="startSave"/>).
    /// </summary>
    public void Begin(TimelineEditor current, AnimationTimelineSource loaded, AnimationDestination destination, Action startSave)
    {
        soundAsk = null;
        this.startSave = startSave;
        var root = loaded.Resource.ModRoot;
        List<string> candidates = destination == AnimationDestination.InPlace && root != null ? InPlaceSounds(current.Document, loaded) : [];
        soundInPlace = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
        var libraries = LibrarySounds(current.Document, loaded);
        libraryInPlace = libraries;
        if (candidates.Count == 0 && libraries.Count == 0)
        {
            Start();
            return;
        }
        var exclude = loaded.Resource.ResolvedPath;
        var entry = loaded.EntryIndex;
        soundCheckDocument = current.Document;
        var data = session.Data;
        var inLibraries = libraries.ToList();
        // The clip's own PAP counts with its other entries; a game sound the mod replaces is played by the game's own animations too.
        // A library sound mapped to several files saves a copy, as one file can't stand for all of them.
        soundCheck = Task.Run(() => candidates.Select(path => new SharedSound(path,
                TimelineSoundUsage.OtherUsers(root!, path, exclude, entry).Count, ModMetadata.AnimationMappedFiles(root!, path).Count > 1,
                data.FileExists(path)))
            .Concat(inLibraries.Where(library => library.Value.ModRoot is not { } libraryRoot || ModMetadata.AnimationMappedFiles(libraryRoot, library.Key).Count == 1)
                .Select(library => new SharedSound(library.Key, 0, false, false, library.Value.Name)))
            .ToList());
    }

    /// <summary>
    /// The library sounds a save would write over: edited files some event plays that one of your libraries serves (a row of it,
    /// read from the collection) or that an earlier save wrote into one. A sound no save has written yet goes in with the save
    /// (<see cref="TimelineLibraries.SoundRoute"/>); the clip's own mod is <see cref="InPlaceSounds"/>'.
    /// </summary>
    private Dictionary<string, TimelineLibraryTarget> LibrarySounds(TimelineDocument document, AnimationTimelineSource loaded)
    {
        var found = new Dictionary<string, TimelineLibraryTarget>(StringComparer.OrdinalIgnoreCase);
        var events = document.Events.IsDefault ? [] : document.Events;
        var registered = Libraries?.Invoke() ?? [];
        string Name(string directory) => TimelineLibraries.DisplayName(null,
            registered.FirstOrDefault(s => string.Equals(s.ModDirectory, directory, StringComparison.OrdinalIgnoreCase))?.Name, directory);
        foreach (var key in document.SoundEdits.Keys)
        {
            if (found.ContainsKey(key.Path) || !events.Any(ev => TimelineSoundKey.Of(ev) == key) ||
                soundFiles.ShownSound(document, key, loaded) is not { } shown || ReferenceEquals(shown.Bytes, shown.Original))
                continue;
            if (session.Imports.TryGetValue(key.Path, out var import))
            {
                if (import is { Library: { } written, InLibrary: true })
                    found[key.Path] = new TimelineLibraryTarget(written, Name(written), null);
                continue;
            }
            if (soundFiles.Resource(key.Path) is { ModDirectory: { } mod, ModRoot: { } modRoot } resource &&
                !string.Equals(mod, loaded.Resource.ModDirectory, StringComparison.OrdinalIgnoreCase) && AnimationResources.CanReplace(resource) &&
                registered.Any(s => string.Equals(s.ModDirectory, mod, StringComparison.OrdinalIgnoreCase)))
                found[key.Path] = new TimelineLibraryTarget(mod, Name(mod), modRoot);
        }
        return found;
    }

    /// <summary>
    /// The sound files a save in place would write over: edited files of the clip's own mod that some
    /// event plays. Game paths the mod maps to one file go into copies, as one file can't be written over twice.
    /// </summary>
    private List<string> InPlaceSounds(TimelineDocument document, AnimationTimelineSource loaded)
    {
        var paths = new List<(string GamePath, string Resolved)>();
        var events = document.Events.IsDefault ? [] : document.Events;
        foreach (var key in document.SoundEdits.Keys)
        {
            if (paths.Any(p => string.Equals(p.GamePath, key.Path, StringComparison.OrdinalIgnoreCase)) || !events.Any(ev => TimelineSoundKey.Of(ev) == key) ||
                soundFiles.Resource(key.Path) is not { ModDirectory: { } mod } resource ||
                mod != loaded.Resource.ModDirectory || !AnimationResources.CanReplace(resource) ||
                soundFiles.ShownSound(document, key, loaded) is not { } shown || ReferenceEquals(shown.Bytes, shown.Original))
                continue;
            paths.Add((key.Path, resource.ResolvedPath));
        }
        var shared = TimelineSoundUsage.SharedFiles(paths);
        return [.. paths.Where(p => !shared.Contains(p.GamePath)).Select(p => p.GamePath)];
    }

    /// <summary> Where a save puts each edited sound: over the mod's or the library's file when <see cref="Begin"/> found it can, else a copy. </summary>
    public Func<TimelineSoundKey, TimelineSoundRoute> Route(AnimationDestination place)
    {
        var inPlace = place == AnimationDestination.InPlace && soundInPlace is { } paths
            ? new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase)
            : [];
        if (libraryInPlace is { } libraries)
            inPlace.UnionWith(libraries.Keys);
        return key => inPlace.Contains(key.Path) ? TimelineSoundRoute.InPlace : TimelineSoundRoute.Copy;
    }

    /// <summary>
    /// Every frame, also while another workspace shows: after Save's check of the mod, saves when no other animation plays the
    /// sounds, else leaves the question for <see cref="Draw"/>. <paramref name="fail"/> says why the save can't go on.
    /// </summary>
    public void Poll(Action<string> fail)
    {
        if (soundCheck is not { IsCompleted: true } task)
            return;
        soundCheck = null;
        var checkedDocument = soundCheckDocument;
        soundCheckDocument = null;
        if (!task.IsCompletedSuccessfully)
        {
            fail("Couldn't check the mod for other animations using its sounds. " + TimelineSession.ErrorText(task.Exception));
            soundInPlace = null;
            libraryInPlace = null;
            startSave = null;
            return;
        }
        if (session.Editor is not { } current || !ReferenceEquals(checkedDocument, current.Document))
        {
            fail("The timeline changed while checking the mod. Save again.");
            soundInPlace = null;
            libraryInPlace = null;
            startSave = null;
            return;
        }
        // A library sound the check left out saves a copy.
        if (libraryInPlace is { } libraries)
            foreach (var path in libraries.Keys.Where(path => !task.Result.Any(s => s.Library != null && string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase))).ToList())
                libraries.Remove(path);
        var shared = task.Result.Where(s => s.Users > 0 || s.Game || s.Library != null).ToList();
        if (shared.Count == 0)
            Start();
        else
            soundAsk = shared;
    }

    /// <summary>
    /// The question after Save's check of the mod, when other animations play the sounds: change each one everywhere (the
    /// mod's file) or only here (a copy). It waits for the save row, so while another workspace shows it waits for this one.
    /// </summary>
    public void Draw()
    {
        if (soundAsk is not { } asking)
            return;
        if (!ImGui.IsPopupOpen(SoundAskPopup))
            ImGui.OpenPopup(SoundAskPopup);
        if (!ImGui.BeginPopupModal(SoundAskPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            foreach (var sound in asking)
                ImGui.TextUnformatted(Line(sound));
            ImGui.Spacing();
            if (ImGui.Button("Everywhere"))
            {
                soundAsk = null;
                ImGui.CloseCurrentPopup();
                Start();
            }
            TimelineUi.Tip(EverywhereTip(asking));
            ImGui.SameLine();
            if (ImGui.Button("Only here"))
            {
                OnlyHere(asking);
                ImGui.CloseCurrentPopup();
                Start();
            }
            TimelineUi.Tip("Save a copy that only this animation plays.");
            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                soundAsk = null;
                soundInPlace = null;
                libraryInPlace = null;
                startSave = null;
                ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    /// <summary>
    /// The same question as <see cref="Draw"/>, as buttons under the actor's row of Save every actor's popup, not a modal of its own.
    /// True once Skip was pressed: this actor's clip isn't saved, and the batch goes on.
    /// </summary>
    public bool DrawInline()
    {
        if (soundAsk is not { } asking)
            return false;
        foreach (var sound in asking)
            ImGui.TextUnformatted(Line(sound));
        if (ImGui.SmallButton("Everywhere"))
        {
            soundAsk = null;
            Start();
            return false;
        }
        TimelineUi.Tip(EverywhereTip(asking));
        ImGui.SameLine();
        if (ImGui.SmallButton("Only here"))
        {
            OnlyHere(asking);
            Start();
            return false;
        }
        TimelineUi.Tip("Save a copy that only this animation plays.");
        ImGui.SameLine();
        var skip = ImGui.SmallButton("Skip");
        TimelineUi.Tip("Leave this actor's clip unsaved.");
        if (!skip)
            return false;
        soundAsk = null;
        soundInPlace = null;
        libraryInPlace = null;
        startSave = null;
        return true;
    }

    private static string Line(SharedSound sound) => sound.Library is { } library
        ? TimelineWindowViews.LibrarySoundAsk(Path.GetFileName(sound.Path), library)
        : TimelineWindowViews.SoundAsk(Path.GetFileName(sound.Path), sound.Users, sound.Several, sound.Game);

    private static string EverywhereTip(List<SharedSound> asking) => asking.All(sound => sound.Library != null)
        ? "Change the library's file for every animation that plays it."
        : asking.Any(sound => sound.Library != null)
            ? "Change the original files for every animation that plays them."
            : "Change the mod's file for every animation that plays it.";

    /// <summary>Only here: the sounds asked about save copies.</summary>
    private void OnlyHere(List<SharedSound> asking)
    {
        foreach (var sound in asking)
        {
            soundInPlace?.Remove(sound.Path);
            libraryInPlace?.Remove(sound.Path);
        }
        soundAsk = null;
    }
}
