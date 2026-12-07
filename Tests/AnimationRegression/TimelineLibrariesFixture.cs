using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>The rules for sound and effect libraries: default folders, new paths, rows and what a save adds.</summary>
internal static class TimelineLibrariesFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        check(TimelineLibraries.DefaultFolder(["sound/foot/se/a.scd", "sound/foot/se/b.scd", "sound/foot/c.scd", "vfx/x/y.avfx"],
            TimelineAddKind.Sound, "Footstep Sounds") == "sound/foot/se", "most common folder of the kind");
        check(TimelineLibraries.DefaultFolder(["sound/a/b/x.scd", "sound/c/y.scd"], TimelineAddKind.Sound, "Lib") == "sound/c", "tie: shorter");
        check(TimelineLibraries.DefaultFolder([], TimelineAddKind.Effect, "Sparkle Effects") == "vfx/sparkle_effects", "none: kind root plus slug");
        check(TimelineLibraries.FreePath("sound/foot/se", "Step Gravel.wav", TimelineAddKind.Sound, _ => false) == "sound/foot/se/step_gravel.scd", "slug, no hash");
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sound/foot/se/step_gravel.scd", "sound/foot/se/step_gravel_2.scd" };
        check(TimelineLibraries.FreePath("sound/foot/se", "step_gravel.ogg", TimelineAddKind.Sound, taken.Contains) == "sound/foot/se/step_gravel_3.scd", "_2, _3");

        var effect = new TimelineImport("vfx/instant_edit/burst_1a2b3c4d.avfx",
            ImmutableDictionary<string, byte[]>.Empty.Add("vfx/instant_edit/burst_1a2b3c4d.avfx", [1]).Add("vfx/burst/tex.atex", [2]), 0);
        var moved = TimelineLibraries.Retarget(effect, "vfx/sparkles/burst.avfx", "Sparkle Effects");
        check(moved.GamePath == "vfx/sparkles/burst.avfx" && moved.Library == "Sparkle Effects" && moved.Files.Count == 2 &&
              moved.Files.ContainsKey("vfx/sparkles/burst.avfx") && moved.Files.ContainsKey("vfx/burst/tex.atex"), "main file re-keyed, dependency kept");

        var files = new TimelineLibraryFiles("Footstep Sounds", "Footstep Sounds", "C:/x",
            ImmutableDictionary<string, string>.Empty.Add("sound/foot/a.scd", "C:/x/a.scd").Add("sound/foot/b.scd", "C:/x/b.scd").Add("vfx/f.avfx", "C:/x/f.avfx"));
        var rows = TimelineLibraries.Rows(files, TimelineAddKind.Sound, true, new HashSet<string> { "sound/foot/a.scd" });
        check(rows.Length == 2 && !rows[0].Off && rows[1].Off && rows[0].Origin == TimelineCatalogOrigin.Library && rows[0].Detail == "Footstep Sounds", "served vs off");
        check(TimelineLibraries.Rows(files, TimelineAddKind.Sound, false, null).All(r => r.Off), "disabled library: all off");

        var library = new TimelineImport("sound/foot/se/step.scd", ImmutableDictionary<string, byte[]>.Empty.Add("sound/foot/se/step.scd", [3]), 1, Library: "Footstep Sounds");
        var own = new TimelineImport("sound/instant_edit/x_00000000.scd", ImmutableDictionary<string, byte[]>.Empty.Add("sound/instant_edit/x_00000000.scd", [4]), 1);
        var save = TimelineLibraries.SaveFiles([library, own], _ => "Footstep Sounds");
        check(save.Length == 1 && save[0].GamePath == "sound/foot/se/step.scd" && save[0].Name == "Footstep Sounds" && save[0].Main, "only library imports");
        check(TimelineLibraries.SaveNote(save) == "Also saves 1 sound into Footstep Sounds.", "note");
        check(TimelineLibraries.SaveNote([]) == null, "no note");

        var burst = new TimelineImport("vfx/sparkles/burst.avfx", ImmutableDictionary<string, byte[]>.Empty
            .Add("vfx/sparkles/burst.avfx", [5]).Add("sound/sparkles/chime.scd", [6]).Add("vfx/burst/tex.atex", [7]), 0, Library: "Sparkle Effects");
        var effectSave = TimelineLibraries.SaveFiles([burst], _ => "Sparkle Effects");
        check(effectSave.Length == 3 && effectSave.Count(f => f.Main) == 1, "effect: three files, one main");
        check(TimelineLibraries.SaveNote(effectSave) == "Also saves 1 effect into Sparkle Effects.", "dependencies not counted");

        var step2 = new TimelineImport("sound/foot/se/step2.scd", ImmutableDictionary<string, byte[]>.Empty.Add("sound/foot/se/step2.scd", [8]), 1, Library: "Footstep Sounds");
        var spell = new TimelineImport("vfx/spell/a.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/spell/a.avfx", [9]), 0, Library: "Spell Pack");
        var spell2 = new TimelineImport("vfx/spell/b.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/spell/b.avfx", [10]), 0, Library: "Spell Pack");
        var chime = new TimelineImport("sound/spell/c.scd", ImmutableDictionary<string, byte[]>.Empty.Add("sound/spell/c.scd", [11]), 1, Library: "Spell Pack");
        check(TimelineLibraries.SaveNote(TimelineLibraries.SaveFiles([library, step2, spell, spell2, chime], d => d)) ==
              "Also saves 2 sounds into Footstep Sounds; 1 sound and 2 effects into Spell Pack.", "two libraries, plurals");

        RegisteringLibraries(check);
        ExpressionLibraryRows(check);
        MissingLibraryRefused(check, save);
        PreviewStillServesLibraryImports(check, library);
        SavedLibraryImports(check, library, own);
        EditedLibrarySound(check);
        KeptEditsKeepLibrary(check, library);
        TakenIncludesDiskAndGame(check);
        LibraryFolders(check);
        NamesAndSaveTo(check);
        RenameMovesEveryUse(check);
        AlreadyInLibrary(check, library, burst);
        IntoOwnModRekeys(check);
        RetargetThenOwnRoundTrip(check);
        UnsavedFiles(check, library, own);
        SavedInPlaceNotNew(check, library, own);
        PartnerOwnModPick(check);
    }

    /// <summary>
    /// An In place save wrote the animation's own sound into its mod: a later In place save there doesn't count it as new, another mod's
    /// save (or a copy) still does, a library import is never marked, and Undo last save makes it new again. New bytes make a new import.
    /// </summary>
    private static void SavedInPlaceNotNew(Action<bool, string> check, TimelineImport library, TimelineImport own)
    {
        var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [library.GamePath] = library, [own.GamePath] = own };
        var doc = new TimelineDocument(30, 30, null, [Sound("s1", library.GamePath), Sound("s2", own.GamePath)], 1);
        var first = TimelineLibraries.MarkInMod(imports, [library.GamePath, own.GamePath.ToUpperInvariant(), "sound/none.scd"], "Dance Pack");
        check(imports[own.GamePath].InMod == "Dance Pack" && imports[library.GamePath].InMod == null && first.SequenceEqual([own.GamePath]),
            "SavedInPlaceNotNew: the own import is marked in the mod, the library import isn't");
        check(TimelineLibraries.Unsaved(doc, imports.Values, TimelineAddKind.Sound, "dance pack") is [var left] && left.GamePath == library.GamePath,
            "SavedInPlaceNotNew: an In place save into that mod leaves it out");
        check(TimelineLibraries.Unsaved(doc, imports.Values, TimelineAddKind.Sound).Length == 2 &&
              TimelineLibraries.Unsaved(doc, imports.Values, TimelineAddKind.Sound, "Other Mod").Length == 2,
            "SavedInPlaceNotNew: a copy or another mod's save still counts it as new");
        byte[] louder = [44];
        var path = TimelineImports.SoundPath("x.wav", louder);
        var edited = new TimelineImport(path, ImmutableDictionary<string, byte[]>.Empty.Add(path, louder), 1);
        imports[path] = edited;
        check(TimelineLibraries.Unsaved(doc with { Events = [.. doc.Events, Sound("s3", path)] }, imports.Values, TimelineAddKind.Sound, "Dance Pack")
                  .Any(import => import.GamePath == path),
            "SavedInPlaceNotNew: other bytes are a new import at their own path, new again");
        // A resave in place marks nothing new: its undo leaves the file the first save wrote, and the mark with it.
        var resave = TimelineLibraries.MarkInMod(imports, [own.GamePath, path], "Dance Pack");
        check(resave.SequenceEqual([path]), "SavedInPlaceNotNew: a later save marks only the files it wrote first");
        TimelineLibraries.ClearInMod(imports, "Dance Pack", resave);
        check(imports[own.GamePath].InMod == "Dance Pack" && imports[path].InMod == null,
            "SavedInPlaceNotNew: undoing the later save leaves the first save's file marked");
        TimelineLibraries.ClearInMod(imports, "Other Mod", first);
        check(imports[own.GamePath].InMod == "Dance Pack", "SavedInPlaceNotNew: a clear for another mod changes nothing");
        TimelineLibraries.ClearInMod(imports, "dance pack", first);
        check(imports.Values.All(import => import.InMod == null) && TimelineLibraries.Unsaved(doc, imports.Values, TimelineAddKind.Sound, "Dance Pack").Length == 2,
            "SavedInPlaceNotNew: after Undo last save of the save that wrote it, it counts as new again");
    }

    /// <summary>A partner's Sounds to pick, taken from your popup, that names the partner's own mod is that partner's This mod.</summary>
    private static void PartnerOwnModPick(Action<bool, string> check)
    {
        check(TimelineLibraries.PickFor("Voice Lines", "voice lines") == null && TimelineLibraries.PickFor("Voice Lines", "Dance Pack") == "Voice Lines" &&
              TimelineLibraries.PickFor("Voice Lines", null) == "Voice Lines" && TimelineLibraries.PickFor(null, "Dance Pack") == null,
            "PartnerOwnModPick: a pick of the actor's own mod is this mod; any other library stays");
    }

    /// <summary>A library import moved into the animation's own mod: its own file at a content-named path, no library, its dependencies where they were.</summary>
    private static void IntoOwnModRekeys(Action<bool, string> check)
    {
        byte[] bytes = [21, 22, 23];
        var hey = new TimelineImport("sound/voice/hey.scd", ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            .Add("sound/voice/hey.scd", bytes).Add("sound/voice/echo.scd", [24]), 2, Library: "Voice Lines");
        var own = TimelineLibraries.IntoOwnMod(hey, TimelineAddKind.Sound);
        check(own.GamePath == $"sound/instant_edit/hey_{TimelineImports.Hash8(bytes)}.scd" && own.Library == null && !own.InLibrary && own.Seconds == 2,
            "IntoOwnModRekeys: content-named path in the mod, no library");
        check(own.Files.Count == 2 && own.Files[own.GamePath] == bytes && own.Files.ContainsKey("sound/voice/echo.scd") && !own.Files.ContainsKey(hey.GamePath),
            "IntoOwnModRekeys: main file re-keyed, dependency kept");
        var burst = new TimelineImport("vfx/spell/burst.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/spell/burst.avfx", [25]).Add("vfx/spell/tex.atex", [26]), 0,
            Library: "Spell Pack");
        check(TimelineLibraries.IntoOwnMod(burst, TimelineAddKind.Effect) is { GamePath: var effectPath } moved &&
              effectPath == $"vfx/instant_edit/burst_{TimelineImports.Hash8([25])}.avfx" && moved.Files.ContainsKey("vfx/spell/tex.atex"),
            "IntoOwnModRekeys: an effect under vfx/instant_edit");
    }

    /// <summary>The animation's own import into a library and back: the same file at the same path, its name kept without the content hash in the library.</summary>
    private static void RetargetThenOwnRoundTrip(Action<bool, string> check)
    {
        byte[] bytes = [31, 32, 33, 34];
        var path = TimelineImports.SoundPath("Hey There.wav", bytes);
        var own = new TimelineImport(path, ImmutableDictionary<string, byte[]>.Empty.Add(path, bytes), 1.5f);
        check(TimelineLibraries.FileName(own) == "hey_there", "RetargetThenOwnRoundTrip: the name without its content hash");
        var renamed = own with { GamePath = "sound/instant_edit/hey_there_00000000.scd", Files = ImmutableDictionary<string, byte[]>.Empty.Add("sound/instant_edit/hey_there_00000000.scd", bytes) };
        check(TimelineLibraries.FileName(renamed) == "hey_there_00000000", "RetargetThenOwnRoundTrip: another hash stays in the name");
        var inLibrary = TimelineLibraries.Retarget(own, TimelineLibraries.FreePath("sound/voice", TimelineLibraries.FileName(own), TimelineAddKind.Sound, _ => false), "Voice Lines");
        check(inLibrary.GamePath == "sound/voice/hey_there.scd" && inLibrary.Library == "Voice Lines", "RetargetThenOwnRoundTrip: into the library by its name");
        var back = TimelineLibraries.IntoOwnMod(inLibrary, TimelineAddKind.Sound);
        check(back.GamePath == path && back.Library == null && back.Files.Count == 1 && back.Files[path].SequenceEqual(bytes) && back.Seconds == 1.5f,
            "RetargetThenOwnRoundTrip: back at its own path with the same bytes");
    }

    /// <summary>
    /// The new files of a kind a save writes: the animation's own imports and the pending library imports an event plays as they are; not
    /// those written already, unplayed, played only as a copy (a pin), copies mapped beside their original, nor the other kind.
    /// </summary>
    private static void UnsavedFiles(Action<bool, string> check, TimelineImport library, TimelineImport own)
    {
        var written = library with { GamePath = "sound/foot/se/old.scd", Files = ImmutableDictionary<string, byte[]>.Empty.Add("sound/foot/se/old.scd", [41]), InLibrary = true };
        var pinned = own with { GamePath = "sound/instant_edit/pin_00000000.scd" };
        var unplayed = own with { GamePath = "sound/instant_edit/none_00000000.scd" };
        var copy = own with { GamePath = "sound/instant_edit/loop_00000000.scd", Beside = ImmutableDictionary<string, string>.Empty.Add("sound/instant_edit/loop_00000000.scd", "sound/foot/a.scd") };
        var effect = new TimelineImport("vfx/spell/a.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/spell/a.avfx", [9]).Add("sound/spell/chime.scd", [42]), 0);
        var effectEvent = new TimelineEvent("e1", "C173", TimelineLane.Effect, 0, 10, false, effect.GamePath, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var doc = new TimelineDocument(30, 30, null,
            [Sound("s1", library.GamePath), Sound("s2", own.GamePath), Sound("s3", written.GamePath), Sound("s4", pinned.GamePath) with { Pin = "o0" },
             Sound("s5", copy.GamePath), effectEvent], 1);
        TimelineImport[] imports = [library, own, written, pinned, unplayed, copy, effect];
        var sounds = TimelineLibraries.Unsaved(doc, imports, TimelineAddKind.Sound);
        check(sounds.Length == 2 && sounds.Contains(library) && sounds.Contains(own), "UnsavedFiles: own and pending library sounds the clip plays as they are");
        check(TimelineLibraries.Unsaved(doc, imports, TimelineAddKind.Effect) is [var only] && only == effect, "UnsavedFiles: effects by their own file's kind");
        var rows = SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.NewMod,
            [.. sounds.Select(import => new PendingFile(TimelineLibraries.FileName(import), import.Library))], null, false);
        check(rows is { Value: "Several places", Count: "2 sounds" }, "UnsavedFiles: a library and this mod show as several places");
    }

    /// <summary>
    /// An import a save may have written (its result unknown, or kept edits from before it) counts as written when its library maps
    /// every file of it to the same bytes; not with other bytes, a file only on disk, a dependency missing, or the library not installed.
    /// </summary>
    private static void AlreadyInLibrary(Action<bool, string> check, TimelineImport library, TimelineImport burst)
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-library-held-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sound", "foot", "se"));
            Directory.CreateDirectory(Path.Combine(root, "sound", "foot", "loose"));
            File.WriteAllBytes(Path.Combine(root, "sound", "foot", "se", "step.scd"), [3]);
            File.WriteAllBytes(Path.Combine(root, "sound", "foot", "se", "other.scd"), [99]);
            File.WriteAllBytes(Path.Combine(root, "sound", "foot", "loose", "loose.scd"), [12]);
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), [5]);
            File.WriteAllBytes(Path.Combine(root, "chime.scd"), [6]);
            File.WriteAllText(Path.Combine(root, "meta.json"), new System.Text.Json.Nodes.JsonObject
            {
                ["FileVersion"] = 4,
                ["DefaultData"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["Files"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["sound/foot/se/step.scd"] = "sound\\foot\\se\\step.scd", ["sound/foot/se/changed.scd"] = "sound\\foot\\se\\other.scd",
                        ["vfx/sparkles/burst.avfx"] = "burst.avfx", ["sound/sparkles/chime.scd"] = "chime.scd",
                    },
                },
            }.ToJsonString());
            TimelineImport Import(string path, byte[] bytes) =>
                new(path, ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(path, bytes), 1, Library: "Footstep Sounds");
            var changed = Import("sound/foot/se/changed.scd", [3]);
            var loose = Import("sound/foot/loose/loose.scd", [12]);
            var effect = burst with { Library = "Footstep Sounds" };
            var written = library with { InLibrary = true };
            (string, string, string)[] installed = [("Other", "Other", "C:/nowhere"), ("footstep sounds", "Footstep Sounds", root)];
            var held = TimelineLibraries.Held([library, changed, loose, effect, written], installed);
            check(held is [var only] && ReferenceEquals(only, library),
                "AlreadyInLibrary: same bytes mapped counts as written; other bytes, a file only on disk, a dependency missing or one written already don't");
            check(TimelineLibraries.Held([library], [("Other", "Other", root)]).IsEmpty, "AlreadyInLibrary: a library not installed holds nothing");

            var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [library.GamePath] = library, [changed.GamePath] = changed };
            var replaced = library with { Files = library.Files.SetItem(library.GamePath, [4]) };
            var marks = TimelineLibraries.MarkHeld(imports, held);
            check(marks && imports[library.GamePath] is { InLibrary: true } && imports[changed.GamePath] is { InLibrary: false },
                "AlreadyInLibrary: the import found is marked written");
            imports[library.GamePath] = replaced;
            check(!TimelineLibraries.MarkHeld(imports, held) && !imports[library.GamePath].InLibrary,
                "AlreadyInLibrary: an import replaced at its path since the check isn't marked");

            // Kept edits whose copy predates the save: this window's own written copy with the same files makes it written, without reading.
            var mine = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [library.GamePath] = written };
            check(TimelineLibraries.Restored(library, mine).InLibrary && !TimelineLibraries.Restored(replaced, mine).InLibrary &&
                  !TimelineLibraries.Restored(library, new Dictionary<string, TimelineImport>()).InLibrary,
                "AlreadyInLibrary: kept edits take this window's written state for the same files only");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>Renaming a pending import's path moves every event that plays it, and only those, with their looks, pins and sound edits.</summary>
    private static void RenameMovesEveryUse(Action<bool, string> check)
    {
        const string Old = "sound/foot/se/step.scd", New = "sound/foot/se/gravel.scd";
        var edit = new TimelineSoundEdit([new TimelineSoundAlternative("o0", 0, null, 50, 0, 0, .5f, null), new TimelineSoundAlternative("a1", 0, "SOUND/foot/se/step.scd", 50, 0, 0, null, null)], false);
        var otherEdit = new TimelineSoundEdit([new TimelineSoundAlternative("o0", 0, null, 100, 0, 0, .2f, null)], false);
        var doc = new TimelineDocument(30, 30, null,
            [Sound("t1", Old) with { Pin = "o0" }, Sound("t2", "SOUND/foot/se/step.scd"), Sound("t3", "sound/foot/other.scd")], 1)
        {
            SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty
                .Add(new TimelineSoundKey(Old, 0), edit).Add(new TimelineSoundKey("sound/foot/other.scd", 0), otherEdit),
            SoundCuts = ImmutableDictionary<string, bool>.Empty.Add("t1", true),
        };
        var renamed = TimelineWindowViews.Renamed(doc, Old, New);
        var events = renamed.Events;
        check(events[0].Path == New && events[1].Path == New && events[2].Path == "sound/foot/other.scd",
            "RenameMovesEveryUse: both uses on the new path, the other event left as it was");
        check(events[0].Pin == "o0", "RenameMovesEveryUse: the pin stays");
        check(!renamed.SoundEdits.ContainsKey(new TimelineSoundKey(Old, 0)) && renamed.SoundEdits.TryGetValue(new TimelineSoundKey(New, 0), out var moved) &&
              moved.Alternatives[0].Volume == .5f && moved.Alternatives[1].Import == New && renamed.SoundEdits[new TimelineSoundKey("sound/foot/other.scd", 0)] == otherEdit,
            "RenameMovesEveryUse: the sound edit moves to the new path, its alternative playing the import follows, the other file's edit stays");
        check(renamed.SoundCuts.GetValueOrDefault("t1") && TimelineSoundEdits.Rewrites(renamed, events[0]), "RenameMovesEveryUse: the cut choice and the edit still apply");
        var looked = new TimelineEvent("n1", "C173", TimelineLane.Effect, 0, 10, false, "vfx/spell/a.avfx", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty, Look: new TimelineEffectEdit { Glow = 2 });
        var effect = TimelineWindowViews.Renamed(new TimelineDocument(30, 30, null, [looked], 1), "vfx/spell/a.avfx", "vfx/spell/b.avfx").Events[0];
        check(effect.Path == "vfx/spell/b.avfx" && effect.Look is { Glow: 2 }, "RenameMovesEveryUse: an effect keeps its look");
        var read = new TimelineLibraryFiles("Lib", "Lib", Path.Combine(Path.GetTempPath(), "ie-no-such-" + Guid.NewGuid().ToString("N")),
            ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add("sound/foot/mapped.scd", "C:/x/mapped.scd"));
        string[] pending = ["sound/foot/se/step.scd", "sound/foot/other.scd"];
        Func<string, bool> game = path => path == "sound/foot/game.scd";
        check(TimelineWindowViews.RenamesImport(read, pending, game, "sound/foot/se/gravel.scd"), "RenamesImport: library read, free: rename");
        check(!TimelineWindowViews.RenamesImport(read, pending, game, "sound/foot/mapped.scd"), "RenamesImport: library read, mapped: repoint");
        check(TimelineWindowViews.RenamesImport(null, pending, game, "sound/foot/se/gravel.scd"), "RenamesImport: library unread, free: rename");
        check(!TimelineWindowViews.RenamesImport(null, pending, game, "SOUND/foot/other.scd"), "RenamesImport: library unread, pending clash: repoint");
        check(!TimelineWindowViews.RenamesImport(null, pending, game, "sound/foot/game.scd"), "RenamesImport: library unread, game file: repoint");
    }

    /// <summary>One name rule for rows, From and the off line; Save to leaves out the animation's own mod.</summary>
    private static void NamesAndSaveTo(Action<bool, string> check)
    {
        check(TimelineLibraries.DisplayName("Footstep Sounds", "Steps", "footsteps") == "Footstep Sounds", "DisplayName: Penumbra's live name first");
        check(TimelineLibraries.DisplayName("", "Steps", "footsteps") == "Steps", "DisplayName: then the settings name");
        check(TimelineLibraries.DisplayName(null, null, "footsteps") == "footsteps", "DisplayName: then the folder");
        var empty = ImmutableDictionary<string, string>.Empty;
        TimelineLibraryFiles[] libraries = [new("Dance Mod", "Dance Mod", "C:/a", empty), new("Footstep Sounds", "Footstep Sounds", "C:/b", empty)];
        check(TimelineLibraries.SaveToChoices(libraries, "dance mod").Select(l => l.ModDirectory).SequenceEqual(["Footstep Sounds"]), "SaveToChoices: own mod left out");
        check(TimelineLibraries.SaveToChoices(libraries, null).Count() == 2, "SaveToChoices: no own mod, all listed");
    }

    /// <summary>The Folder box: trimmed and lowercased to a game path folder; empty or unloadable folders give a reason.</summary>
    private static void LibraryFolders(Action<bool, string> check)
    {
        check(TimelineWindowViews.LibraryFolder(" Sound\\Foot/SE/ ", TimelineAddKind.Sound, out var error) == "sound/foot/se" && error == null,
            "LibraryFolder: backslashes, case and slashes");
        check(TimelineWindowViews.LibraryFolder("vfx/sparkles", TimelineAddKind.Effect, out _) == "vfx/sparkles", "LibraryFolder: effect folder");
        check(TimelineWindowViews.LibraryFolder(" / ", TimelineAddKind.Sound, out error) == null && error != null, "LibraryFolder: empty refused");
        check(TimelineWindowViews.LibraryFolder("sound/f oo", TimelineAddKind.Sound, out error) == null && error != null, "LibraryFolder: unloadable refused");
    }

    /// <summary>A new library path is taken when the library maps it, a file is on disk there, the game has it or a pending import uses it.</summary>
    private static void TakenIncludesDiskAndGame(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-taken-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sound", "foot"));
            File.WriteAllBytes(Path.Combine(root, "sound", "foot", "loose.scd"), [1]);
            var library = new TimelineLibraryFiles("Footstep Sounds", "Footstep Sounds", root,
                ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
                    .Add("sound/foot/mapped.scd", Path.Combine(root, "sound", "foot", "mapped.scd")));
            var taken = TimelineLibraries.Taken(library, ["sound/foot/pending.scd"], path => path == "sound/foot/game.scd");
            check(taken("sound/foot/mapped.scd"), "TakenIncludesDiskAndGame: mapped");
            check(taken("sound/foot/loose.scd"), "TakenIncludesDiskAndGame: only on disk");
            check(taken("sound/foot/game.scd"), "TakenIncludesDiskAndGame: the game has it");
            check(taken("sound/foot/PENDING.scd"), "TakenIncludesDiskAndGame: pending import");
            check(!taken("sound/foot/free.scd"), "TakenIncludesDiskAndGame: unrelated path free");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>A mod added in Settings starts with the kinds it maps; the count shows only the ticked kinds.</summary>
    private static void RegisteringLibraries(Action<bool, string> check)
    {
        var sounds = ImmutableDictionary<string, string>.Empty.Add("sound/a.scd", "C:/x/a.scd").Add("sound/b.scd", "C:/x/b.scd");
        var both = sounds.Add("vfx/f.avfx", "C:/x/f.avfx");
        var effects = ImmutableDictionary<string, string>.Empty.Add("vfx/f.avfx", "C:/x/f.avfx");
        var soundsOnly = TimelineLibraries.Added([], "Footstep Sounds", "Footstep Sounds", sounds)[0];
        check(soundsOnly is { Sounds: true, Effects: false, ModDirectory: "Footstep Sounds" }, "AddedTicksByContent: sounds only");
        var effectsOnly = TimelineLibraries.Added([], "Sparkle Effects", "Sparkles", effects)[0];
        check(effectsOnly is { Sounds: false, Effects: true, Name: "Sparkles" }, "AddedTicksByContent: effects only");
        check(TimelineLibraries.Added([], "Pack", "Pack", both)[0] is { Sounds: true, Effects: true }, "AddedTicksByContent: both");
        check(TimelineLibraries.Added([], "Empty", "Empty", ImmutableDictionary<string, string>.Empty)[0] is { Sounds: true, Effects: true }, "AddedTicksByContent: neither ticks both");

        var list = TimelineLibraries.Added([soundsOnly], "Pack", "Pack", both);
        check(list.Count == 2 && list[0] == soundsOnly, "Added keeps the current entries first");
        var again = new List<TimelineLibrarySetting> { soundsOnly };
        check(ReferenceEquals(TimelineLibraries.Added(again, "footstep sounds", "Other", effects), again), "AddedTwiceKeepsList");

        check(TimelineLibraries.CountText(new TimelineLibrarySetting { Sounds = true, Effects = true }, sounds) == "2 sounds", "count: effects none, shows sounds");
        check(TimelineLibraries.CountText(new TimelineLibrarySetting { Sounds = true, Effects = true }, both) == "2 sounds, 1 effect", "count: both kinds");
        check(TimelineLibraries.CountText(new TimelineLibrarySetting { Sounds = true }, both) == "2 sounds", "CountTextOnlyTicked: sounds only");
        check(TimelineLibraries.CountText(new TimelineLibrarySetting { Effects = true }, both) == "1 effect", "CountTextOnlyTicked: effects only");
        check(TimelineLibraries.CountText(new TimelineLibrarySetting { Sounds = true, Effects = true }, ImmutableDictionary<string, string>.Empty) == "No sounds or effects", "count: empty");
        check(TimelineLibraries.CountText(new TimelineLibrarySetting(), both) == "No sounds or effects", "count: nothing ticked");
    }

    /// <summary>
    /// Settings' one library list: the chosen expression library is a row, Expressions is ticked on it (or on the automatic one by
    /// default), and removing or unticking it falls back to the default; a new library not made yet leaves with the choice.
    /// </summary>
    private static void ExpressionLibraryRows(Action<bool, string> check)
    {
        var empty = ImmutableDictionary<string, string>.Empty;
        var steps = new TimelineLibrarySetting { ModDirectory = "Footstep Sounds", Name = "Footstep Sounds", Sounds = true };
        IReadOnlyList<TimelineLibrarySetting> list = [steps];
        var chosen = new ExpressionLibrarySetting { ModDirectory = "Face Pack", Name = "Face Pack" };

        check(ReferenceEquals(TimelineLibraries.WithExpressionLibrary(list, new ExpressionLibrarySetting()), list), "ExpressionRows: default adds no row");
        var rows = TimelineLibraries.WithExpressionLibrary(list, chosen);
        check(rows.Count == 2 && rows[1] is { ModDirectory: "Face Pack", Name: "Face Pack", Sounds: false, Effects: false }, "ExpressionRows: chosen library is a row");
        check(ReferenceEquals(TimelineLibraries.WithExpressionLibrary(rows, new ExpressionLibrarySetting { ModDirectory = "face pack" }), rows),
            "ExpressionRows: already a row, not twice");

        check(TimelineLibraries.ExpressionTicked(chosen, "FACE PACK", "Auto"), "ExpressionTicked: the chosen row");
        check(!TimelineLibraries.ExpressionTicked(chosen, "Auto", "Auto"), "ExpressionTicked: not the automatic one while another is chosen");
        check(TimelineLibraries.ExpressionTicked(new ExpressionLibrarySetting(), "Auto", "Auto"), "ExpressionTicked: the automatic one by default");
        check(!TimelineLibraries.ExpressionTicked(new ExpressionLibrarySetting(), "Auto", null), "ExpressionTicked: no automatic library, none ticked");

        check(TimelineLibraries.WithoutExpressionRow(chosen, "face pack").ModDirectory.Length == 0, "WithoutExpressionRow: the chosen row falls back to the default");
        check(ReferenceEquals(TimelineLibraries.WithoutExpressionRow(chosen, "Footstep Sounds"), chosen), "WithoutExpressionRow: another row keeps the choice");
        check(TimelineLibraries.ExpressionChosen("Auto", "Instant Edit Expressions", true).ModDirectory.Length == 0, "ExpressionChosen: the automatic one is the default");
        check(TimelineLibraries.ExpressionChosen("Face Pack", "Face Pack", false) is { ModDirectory: "Face Pack", Name: "Face Pack", New: false },
            "ExpressionChosen: another is stored by folder");

        check(TimelineLibraries.Added(list, "Face Pack", "Face Pack", empty, true)[1] is { Sounds: false, Effects: false },
            "Added: an expression library with no sounds or effects ticks neither");
        check(TimelineLibraries.Added(list, "Face Pack", "Face Pack", empty.Add("sound/a.scd", "C:/x/a.scd"), true)[1] is { Sounds: true, Effects: false },
            "Added: an expression library ticks the kinds it maps");

        var waiting = new ExpressionLibrarySetting { ModDirectory = "New Faces", Name = "New Faces", New = true };
        IReadOnlyList<TimelineLibrarySetting> withNew = [steps, new TimelineLibrarySetting { ModDirectory = "New Faces", Name = "New Faces" }];
        check(TimelineLibraries.ExpressionMoved(withNew, waiting, new ExpressionLibrarySetting(), _ => false).Select(row => row.ModDirectory).SequenceEqual(["Footstep Sounds"]),
            "ExpressionMoved: a library not made yet leaves with the choice");
        check(ReferenceEquals(TimelineLibraries.ExpressionMoved(withNew, waiting, new ExpressionLibrarySetting(), _ => true), withNew),
            "ExpressionMoved: a library a save made stays");
        check(ReferenceEquals(TimelineLibraries.ExpressionMoved(withNew, waiting, waiting, _ => false), withNew), "ExpressionMoved: same choice keeps it");
        check(ReferenceEquals(TimelineLibraries.ExpressionMoved(rows, chosen, new ExpressionLibrarySetting(), _ => false), rows),
            "ExpressionMoved: an installed choice's row stays");
    }

    /// <summary>A save whose library isn't installed is refused by the library's name; an installed one gives its folder.</summary>
    private static void MissingLibraryRefused(Action<bool, string> check, ImmutableArray<TimelineLibraryFile> save)
    {
        string? message = null;
        try { AnimationEditService.LibraryRoots(save, []); }
        catch (InvalidDataException e) { message = e.Message; }
        check(message == "Footstep Sounds isn't installed.", "missing library refused by name");
        var roots = AnimationEditService.LibraryRoots(save, [("Other", "Other", "C:/other"), ("footstep sounds", "Footstep Sounds", "C:/mods/Footstep Sounds")]);
        check(roots.Count == 1 && roots[0].ModRoot == "C:/mods/Footstep Sounds" && roots[0].File == save[0], "installed library: its root");
    }

    /// <summary>A preview packages a library's import like any other (TimelinePreview stays on all imports).</summary>
    private static void PreviewStillServesLibraryImports(Action<bool, string> check, TimelineImport library)
    {
        var doc = new TimelineDocument(30, 30, null, [Sound("t1", library.GamePath)], 1);
        check(TimelineWindowViews.AddedFiles(doc, [library]).ContainsKey(library.GamePath), "preview packages a library import");
    }

    /// <summary>
    /// A volume change to a sound from a library no save has written yet goes into the library's file: the event keeps its path, the
    /// save writes the edited bytes there and nothing goes with the animation. A pin still plays a copy cut from the edited file.
    /// </summary>
    private static void EditedLibrarySound(Action<bool, string> check)
    {
        const string path = "sound/foot/se/ring.scd";
        var scd = ScdModelFixture.RandomSet(3);
        var import = new TimelineImport(path, ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(path, scd), 1,
            Library: "Footstep Sounds");
        var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [path] = import };
        var key = new TimelineSoundKey(path, 0);
        TimelineEvent Ring(string name, string? pin = null) => new(name, "C063", TimelineLane.Sound, 0, 0, false, path, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 0).Add("Loop", 1), Pin: pin);
        var doc = new TimelineDocument(30, 30, null, [Ring("t1"), Ring("t2", "o1")], 1)
        {
            SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty.Add(key, TimelineSoundEdits.Initial(ScdModel.Read(scd), 0) with { Volume = 0.5f }),
        };
        var route = TimelineLibraries.SoundRoute(_ => TimelineSoundRoute.Copy, imports);
        check(route(key) == TimelineSoundRoute.InPlace && route(new TimelineSoundKey("sound/other.scd", 0)) == TimelineSoundRoute.Copy,
            "edited library sound: written into the import, others as before");
        var baked = TimelineSoundEdits.Bake(doc, p => imports.TryGetValue(p, out var i) ? i.Files[p] : null, _ => null, route);
        var (rest, edited) = TimelineLibraries.IntoImports(baked.InPlace, imports);
        check(rest.IsEmpty && edited.TryGetValue(path, out var now) && now.Library == "Footstep Sounds" && !now.InLibrary &&
              ScdModel.Read(now.Files[path]).Sounds[0].Volume == 0.5f && import.Files[path] == scd,
            "edited library sound: the edited bytes are the import's, the session's import untouched");
        check(TimelineEdits.Find(baked.Document, "t1")!.Path == path && baked.Copies is [{ Beside: null } pin] && pin.GamePath.StartsWith("sound/instant_edit/") &&
              ScdModel.Read(pin.Files[pin.GamePath]).Sounds[0].Volume == 0.5f,
            "edited library sound: the event keeps its path, the pin plays a copy of the edited file with the animation");
        var used = TimelineLibraries.WithEdited([import], edited);
        var into = TimelineLibraries.Saved(baked.Document, used);
        var files = TimelineLibraries.SaveFiles(into, _ => "Footstep Sounds");
        check(files is [{ GamePath: path, Main: true } file] && ScdModel.Read(file.Bytes).Sounds[0].Volume == 0.5f,
            "edited library sound: the save writes the edited file into the library");
        TimelineLibraries.MarkWritten(imports, [path], edited);
        check(imports[path] is { InLibrary: true } written && ScdModel.Read(written.Files[path]).Sounds[0].Volume == 0.5f,
            "edited library sound: once saved, the import holds what the library got");

        // Edited again after that save, answered Everywhere: the library's file is written over, not copied.
        var quieter = doc with { SoundEdits = doc.SoundEdits.SetItem(key, doc.SoundEdits[key] with { Volume = 0.25f }) };
        var again = TimelineSoundEdits.Bake(quieter, p => imports.TryGetValue(p, out var i) ? i.Files[p] : null, _ => null,
            TimelineLibraries.SoundRoute(_ => TimelineSoundRoute.InPlace, imports));
        var targets = new Dictionary<string, TimelineLibraryTarget>(StringComparer.OrdinalIgnoreCase) { [path] = new("Footstep Sounds", "Footstep Sounds", null) };
        var (left, over) = TimelineLibraries.Overwrites(TimelineLibraries.IntoImports(again.InPlace, imports).InPlace, targets, _ => "Footstep Sounds");
        check(left.IsEmpty && over.Length == 1, "library sound written over: one library file");
        if (over.Length != 1)
            return;
        var file2 = over[0];
        check(file2 is { GamePath: path, Main: true } && file2.Replaces == AnimationPap.Hash(imports[path].Files[path]) &&
              ScdModel.Read(file2.Bytes).Sounds[0].Volume == 0.25f,
            "library sound written over: a library file replacing the bytes the edit was made on");
        var (kept, none) = TimelineLibraries.Overwrites(again.InPlace, new Dictionary<string, TimelineLibraryTarget>(), _ => "x");
        check(kept.Count == 1 && none.IsEmpty, "library sound not answered Everywhere: stays where it was");
        var held = imports[path];
        TimelineLibraries.MarkOverwritten(imports, over);
        check(imports[path] is { InLibrary: true } now2 && now2.Files[path] == file2.Bytes && !ReferenceEquals(now2, held),
            "library sound written over: once saved, the import holds the library's new bytes");
        TimelineLibraries.MarkOverwritten(imports, [file2 with { ModDirectory = "Other" }, file2 with { Replaces = null }]);
        check(imports[path].Files[path] == file2.Bytes, "another library or a new file leaves the import alone");
    }

    /// <summary>A library import goes into its library while one event plays it; sound edits go into it too, pins, cuts and looks bake into copies.</summary>
    private static void SavedLibraryImports(Action<bool, string> check, TimelineImport library, TimelineImport own)
    {
        var plain = Sound("t1", library.GamePath);
        check(TimelineLibraries.Saved(new TimelineDocument(30, 30, null, [plain, Sound("t2", own.GamePath)], 1), [library, own]) is [var only] && only == library,
            "played: saved, own import left out");
        check(TimelineLibraries.Saved(new TimelineDocument(30, 30, null, [Sound("t2", own.GamePath)], 1), [library, own]).IsEmpty, "unplayed: not saved");
        var pinned = new TimelineDocument(30, 30, null, [plain with { Pin = "o0" }], 1);
        check(TimelineLibraries.Saved(pinned, [library]).IsEmpty, "pinned: baked into a copy");
        var edited = new TimelineDocument(30, 30, null, [plain], 1)
        {
            SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty.Add(new TimelineSoundKey(library.GamePath, 0),
                new TimelineSoundEdit([new TimelineSoundAlternative("o0", 0, null, 100, 0, 0, .5f, null)], false)),
        };
        check(TimelineLibraries.Saved(edited, [library]) is [var kept] && kept == library, "sound edit: written into the library's file");
        var cut = new TimelineDocument(30, 30, null, [plain], 1) { SoundCuts = ImmutableDictionary<string, bool>.Empty.Add("t1", true) };
        check(TimelineLibraries.Saved(cut, [library]).IsEmpty, "cut chosen: baked into a copy");
        check(TimelineLibraries.Saved(cut with { SoundCuts = cut.SoundCuts.SetItem("t1", false) }, [library]).Length == 1, "let it play on: saved");
        var effect = new TimelineImport("vfx/spell/a.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/spell/a.avfx", [9]), 0, Library: "Spell Pack");
        var looked = new TimelineEvent("n1", "C173", TimelineLane.Effect, 0, 10, false, effect.GamePath, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty, Look: new TimelineEffectEdit { Glow = 2 });
        check(TimelineLibraries.Saved(new TimelineDocument(30, 30, null, [looked], 1), [effect]).IsEmpty, "effect look: baked into a copy");
        check(TimelineLibraries.Saved(new TimelineDocument(30, 30, null, [looked, looked with { Key = "n2", Look = null }], 1), [effect]).Length == 1,
            "one plain event of several: saved");

        // The "Saved into" hint follows the same rule, per event.
        var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [library.GamePath] = library, [own.GamePath] = own };
        var plainDoc = new TimelineDocument(30, 30, null, [plain], 1);
        check(TimelineLibraries.SavesInto(plainDoc, plain, imports) == "Footstep Sounds", "hint: a plain event says its library");
        check(TimelineLibraries.SavesInto(pinned, pinned.Events[0], imports) == null, "hint: not for a pinned event");
        check(TimelineLibraries.SavesInto(edited, plain, imports) == "Footstep Sounds", "hint: an edited sound says its library");
        check(TimelineLibraries.SavesInto(cut, plain, imports) == null, "hint: not for a cut sound");
        check(TimelineLibraries.SavesInto(new TimelineDocument(30, 30, null, [looked], 1), looked,
            new Dictionary<string, TimelineImport> { [effect.GamePath] = effect }) == null, "hint: not for an effect with a look");
        var ownEvent = Sound("t2", own.GamePath);
        check(TimelineLibraries.SavesInto(new TimelineDocument(30, 30, null, [ownEvent], 1), ownEvent, imports) == null, "hint: not for the animation's own import");

        // Once a save wrote it, the file is the library's: no note, no hint, not written again.
        TimelineLibraries.MarkWritten(imports, [library.GamePath.ToUpperInvariant(), own.GamePath, "sound/none.scd"]);
        check(imports[library.GamePath] is { InLibrary: true, Library: "Footstep Sounds" } && imports[own.GamePath] is { InLibrary: false, Library: null },
            "MarkWritten: marks the library import only");
        check(TimelineLibraries.Saved(plainDoc, imports.Values).IsEmpty && TimelineLibraries.SavesInto(plainDoc, plain, imports) == null &&
              !TimelineLibraries.Pending(imports[library.GamePath]), "written: not saved again, no hint");
    }

    /// <summary>A library import comes back from kept edits with its library and whether a save wrote it.</summary>
    private static void KeptEditsKeepLibrary(Action<bool, string> check, TimelineImport library)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-library-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var clip = new AnimationClip("chara/human/c0101/animation/a0001/bt_common/emote/laugh.pap", "laugh", 0, 1, 0, "chara/test.sklb");
            var capture = new AnimationCapture("laugh", 1, 1, Guid.NewGuid(), "Test", "Laugh", clip, null, [clip.GamePath], [], DateTime.UtcNow, true);
            var written = library with { GamePath = "sound/foot/se/written.scd", Files = ImmutableDictionary<string, byte[]>.Empty.Add("sound/foot/se/written.scd", [5]), InLibrary = true };
            store.SaveAutosave(new TimelineAutosave(capture, false, "file", null, new TimelineDocument(30, 30, null, [Sound("t1", library.GamePath)], 1), [],
                [library, written], DateTime.UtcNow));
            var back = store.LoadAutosave()?.Imports ?? [];
            check(back.Length == 2 && back[0] is { Library: "Footstep Sounds", InLibrary: false } && back[1] is { Library: "Footstep Sounds", InLibrary: true } &&
                  back[0].Files[library.GamePath].SequenceEqual(library.Files[library.GamePath]), "kept edits keep a library import's library and written state");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static TimelineEvent Sound(string key, string path) =>
        new(key, "C063", TimelineLane.Sound, 0, 0, false, path, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty);
}
