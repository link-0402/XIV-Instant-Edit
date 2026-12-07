using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A save's copies of the library sounds and effects its events play as they are: which files, read from the library or the session's
/// import, at content-named paths in the animation's mod, and the events moved onto them.
/// </summary>
internal static class TimelineLibraryCopiesFixture
{
    private const string Ring = "sound/bells/ring.scd";
    private static readonly IReadOnlySet<TimelineAddKind> Both = new HashSet<TimelineAddKind> { TimelineAddKind.Sound, TimelineAddKind.Effect };
    private static readonly IReadOnlyDictionary<string, TimelineImport> NoImports = new Dictionary<string, TimelineImport>();
    private static readonly Func<string, bool> NoGame = _ => false;

    public static void Run(Action<bool, string> check)
    {
        Wanted_LibrarySound_Counts(check);
        Wanted_SkipsGameOwnImportsAndPending(check);
        Wanted_InLibraryImport_UsesImport(check);
        Wanted_OwnModLibrary_Skipped(check);
        Wanted_GamePath_DoesNotCount(check);
        Wanted_KindFilter(check);
        Wanted_PinnedEvent_NotAsIs(check);
        Read_Sound_ContentNamedPath(check);
        Read_OutsideRoot_Refused(check);
        Read_Effect_TakesMappedTextures(check);
        Read_Effect_MissingDependency_Refused(check);
        Read_Effect_UnaddableDependency_Refused(check);
        Read_Effect_TextureBesideItsOption(check);
        Read_Effect_UnreadableMetadata_Refused(check);
        Apply_RewritesOnlyPlayedPaths(check);
        OwnFiles_EveryFile(check);
        Copies_OverwrittenSound_TakesEditedBytes(check);
        Copies_SameFileTwice_OneAddedFile(check);
        WantedFrom_BothKindsOnce(check);
        Into_NothingWanted_AsItIs(check);
        Into_MovesEventsFilesAndLips(check);
        Into_ConflictingImport_Refused(check);
        Owned_EveryOwnerOptionMaps_Reuses(check);
        Owned_OtherOptionOnly_Writes(check);
        Given_Default_Unchanged(check);
        LaterEditUsesAdded_ByReusedMod(check);
        LipSounds_FollowRewrittenPath(check);
        Kinds_NoPick_Both(check);
        Kinds_LibraryPick_DropsKind(check);
        Kinds_PickIsOwnMod_Keeps(check);
        Kinds_LibraryDestination_Empty(check);
    }

    private static void Wanted_LibrarySound_Counts(Action<bool, string> check)
    {
        TimelineLibraryFiles[] libraries =
        [
            Library("bells_dir", "Bell Sounds", "C:/libs/bells", Ring),
            Library("chimes_dir", "Chime Sounds", "C:/libs/chimes", Ring, "sound/chimes/chime.scd"),
        ];
        var doc = Doc(Sound("s1", Ring), Sound("s2", "sound/chimes/chime.scd"), Sound("s3", Ring));
        var wanted = TimelineLibraryCopies.Wanted(doc, libraries, Both, "dance_dir", NoImports, NoGame);
        check(wanted is [{ GamePath: Ring, Kind: TimelineAddKind.Sound, Library: "bells_dir", Name: "Bell Sounds", Root: "C:/libs/bells", Import: null } ring,
                  { Library: "chimes_dir", Name: "Chime Sounds" }] &&
              ring.FullPath == "C:/libs/bells/" + Ring,
            "Wanted_LibrarySound_Counts: one source per path in first-event order, from the first library that maps it");
    }

    private static void Wanted_SkipsGameOwnImportsAndPending(Action<bool, string> check)
    {
        const string own = "sound/instant_edit/own_00000000.scd", pending = "sound/bells/new.scd";
        var library = Library("bells_dir", "Bell Sounds", "C:/libs/bells", own, pending);
        var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase)
        {
            [own] = Import(own, [1]),
            [pending] = Import(pending, [2]) with { Library = "bells_dir" },
        };
        var doc = Doc(Sound("s1", "sound/game/hit.scd"), Sound("s2", own), Sound("s3", pending));
        check(TimelineLibraryCopies.Wanted(doc, [library], Both, null, imports, NoGame).IsEmpty,
            "Wanted_SkipsGameOwnImportsAndPending: a path no library has, the animation's own import and a pending library import don't count");
    }

    private static void Wanted_InLibraryImport_UsesImport(Action<bool, string> check)
    {
        const string path = "sound/bells/new.scd";
        var import = Import(path, [3]) with { Library = "bells_dir", InLibrary = true };
        var imports = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [path] = import };
        var doc = Doc(Sound("s1", path));
        check(TimelineLibraryCopies.Wanted(doc, [], Both, "dance_dir", imports, NoGame)
                  is [{ GamePath: path, Kind: TimelineAddKind.Sound, Library: "bells_dir", Name: "bells_dir", FullPath: null } source] &&
              ReferenceEquals(source.Import, import),
            "Wanted_InLibraryImport_UsesImport: an import a save wrote into its library counts, read from the import, named by its folder when unlisted");
        check(TimelineLibraryCopies.Wanted(doc, [Library("bells_dir", "Bell Sounds", "C:/libs/bells")], Both, "dance_dir", imports, NoGame)
                  is [{ Name: "Bell Sounds", Root: null, FullPath: null }],
            "Wanted_InLibraryImport_UsesImport: named as its library is listed");
        check(TimelineLibraryCopies.Wanted(doc, [], Both, "BELLS_DIR", imports, NoGame).IsEmpty,
            "Wanted_InLibraryImport_UsesImport: not when its library is the animation's own mod");
        check(TimelineLibraryCopies.Wanted(doc, [Library("chimes_dir", "Chime Sounds", "C:/libs/chimes", path)], Both, "BELLS_DIR", imports, NoGame).IsEmpty,
            "Wanted_InLibraryImport_UsesImport: the own mod's import doesn't fall through to another library that maps the path");
    }

    private static void Wanted_OwnModLibrary_Skipped(Action<bool, string> check)
    {
        var bells = Library("bells_dir", "Bell Sounds", "C:/libs/bells", Ring);
        var doc = Doc(Sound("s1", Ring));
        check(TimelineLibraryCopies.Wanted(doc, [bells], Both, "Bells_Dir", NoImports, NoGame).IsEmpty,
            "Wanted_OwnModLibrary_Skipped: the animation's own mod is no library to copy from");
        var chimes = Library("chimes_dir", "Chime Sounds", "C:/libs/chimes", Ring);
        check(TimelineLibraryCopies.Wanted(doc, [bells, chimes], Both, "bells_dir", NoImports, NoGame).IsEmpty &&
              TimelineLibraryCopies.Wanted(doc, [chimes, bells], Both, "bells_dir", NoImports, NoGame).IsEmpty,
            "Wanted_OwnModLibrary_Skipped: a path the own mod maps doesn't count, whichever other library maps it too");
    }

    private static void Wanted_GamePath_DoesNotCount(Action<bool, string> check)
    {
        var bells = Library("bells_dir", "Bell Sounds", "C:/libs/bells", Ring, "sound/bells/chime.scd");
        var doc = Doc(Sound("s1", Ring), Sound("s2", "sound/bells/chime.scd"));
        check(TimelineLibraryCopies.Wanted(doc, [bells], Both, null, NoImports, path => path == Ring) is [{ GamePath: "sound/bells/chime.scd" }],
            "Wanted_GamePath_DoesNotCount: a path the game has stays as it is, even when a library maps it");
    }

    private static void Wanted_KindFilter(Action<bool, string> check)
    {
        var library = Library("spell_dir", "Spell Pack", "C:/libs/spell", Ring, "vfx/spell/burst.avfx");
        var doc = Doc(Sound("s1", Ring), Effect("e1", "vfx/spell/burst.avfx"));
        check(TimelineLibraryCopies.Wanted(doc, [library], new HashSet<TimelineAddKind> { TimelineAddKind.Effect }, null, NoImports, NoGame)
                  is [{ GamePath: "vfx/spell/burst.avfx", Kind: TimelineAddKind.Effect }],
            "Wanted_KindFilter: only the kinds asked for");
        check(TimelineLibraryCopies.Wanted(doc, [library], new HashSet<TimelineAddKind>(), null, NoImports, NoGame).IsEmpty, "Wanted_KindFilter: no kinds, nothing");
    }

    private static void Wanted_PinnedEvent_NotAsIs(Action<bool, string> check)
    {
        var library = Library("bells_dir", "Bell Sounds", "C:/libs/bells", Ring);
        check(TimelineLibraryCopies.Wanted(Doc(Sound("s1", Ring) with { Pin = "o0" }), [library], Both, null, NoImports, NoGame).IsEmpty,
            "Wanted_PinnedEvent_NotAsIs: a pinned event plays a copy of its own");
        check(TimelineLibraryCopies.Wanted(Doc(Sound("s1", Ring) with { Pin = "o0" }, Sound("s2", Ring)), [library], Both, null, NoImports, NoGame) is [{ GamePath: Ring }],
            "Wanted_PinnedEvent_NotAsIs: a later plain event on the path still counts");
    }

    private static void Read_Sound_ContentNamedPath(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            var bytes = ScdModelFixture.RandomSet(2);
            var file = Path.Combine(root, "sound", "bells", "ring.scd");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
            var copy = TimelineLibraryCopies.Read(new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", root, file, null), _ => false);
            var path = TimelineImports.SoundPath("ring.scd", bytes);
            check(copy.GamePath == path && copy.Files.Count == 1 && copy.Files[path].SequenceEqual(bytes) && copy is { Library: null, InLibrary: false } &&
                  copy.Seconds == ScdFile.TrySeconds(bytes) && copy.Seconds > 0,
                "Read_Sound_ContentNamedPath: the library's file at a content-named path in the mod, with its length");

            var import = Import("sound/bells/new.scd", bytes) with { Library = "bells_dir", InLibrary = true, Seconds = 9 };
            var fromImport = TimelineLibraryCopies.Read(new LibrarySource(import.GamePath, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null, import), _ => false);
            var importPath = TimelineImports.SoundPath("new.scd", bytes);
            check(fromImport.GamePath == importPath && fromImport.Files.Count == 1 && fromImport.Files[importPath].SequenceEqual(bytes) &&
                  fromImport.Library == null && fromImport.Seconds == ScdFile.TrySeconds(bytes),
                "Read_Sound_ContentNamedPath: an import a save wrote is copied from its own bytes");
            var unreadable = Import("sound/bells/odd.scd", [1, 2, 3]) with { Library = "bells_dir", InLibrary = true, Seconds = 2 };
            check(TimelineLibraryCopies.Read(new LibrarySource(unreadable.GamePath, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null, unreadable), _ => false).Seconds == 2,
                "Read_Sound_ContentNamedPath: a length the bytes don't give comes from the import");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_OutsideRoot_Refused(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            var library = Path.Combine(root, "library");
            var outside = Path.Combine(root, "outside", "ring.scd");
            Directory.CreateDirectory(library);
            Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
            File.WriteAllBytes(outside, ScdModelFixture.RandomSet(1));
            check(Message(() => TimelineLibraryCopies.Read(new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", library, outside, null), _ => false))
                      == "ring.scd could not be read from Bell Sounds.",
                "Read_OutsideRoot_Refused: a file outside the library's folder is refused");
            check(Message(() => TimelineLibraryCopies.Read(new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", library,
                      Path.Combine(library, "gone.scd"), null), _ => false))?.Contains("could not be read from") == true,
                "Read_OutsideRoot_Refused: a missing file is refused the same way");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_Effect_TakesMappedTextures(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            const string effect = "vfx/spell/burst.avfx", spark = "vfx/spell/texture/spark.atex", chime = "sound/spell/chime.scd";
            const string game = "vfx/common/texture/game.atex", missing = "vfx/spell/texture/missing.atex";
            var avfx = Avfx([spark, game, missing], [chime]);
            Directory.CreateDirectory(Path.Combine(root, "tex"));
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), avfx);
            File.WriteAllBytes(Path.Combine(root, "tex", "spark.atex"), [7, 7]);
            File.WriteAllBytes(Path.Combine(root, "chime.scd"), [8]);
            File.WriteAllBytes(Path.Combine(root, "game.atex"), [9]);
            File.WriteAllText(Path.Combine(root, "meta.json"), new System.Text.Json.Nodes.JsonObject
            {
                ["FileVersion"] = 4,
                ["DefaultData"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["Files"] = new System.Text.Json.Nodes.JsonObject
                    {
                        [effect] = "burst.avfx", [spark] = "tex\\spark.atex", [chime] = "chime.scd", [game] = "game.atex",
                    },
                },
            }.ToJsonString());
            var source = new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root, Path.Combine(root, "burst.avfx"), null);
            var copy = TimelineLibraryCopies.Read(source, path => path == game);
            var path = TimelineImports.EffectPath("burst.avfx", avfx);
            check(copy.GamePath == path && copy.Files[path].SequenceEqual(avfx) && copy.Seconds == 0 && copy.Library == null,
                "Read_Effect_TakesMappedTextures: the effect at a content-named path in the mod");
            check(copy.Files.Count == 3 && copy.Files[spark].SequenceEqual(new byte[] { 7, 7 }) && copy.Files[chime].SequenceEqual(new byte[] { 8 }),
                "Read_Effect_TakesMappedTextures: the texture and sound it names, from the library's mapping, at their own paths");
            check(!copy.Files.ContainsKey(game) && !copy.Files.ContainsKey(missing),
                "Read_Effect_TakesMappedTextures: not a file the game has, nor one the library doesn't map");

            var import = new TimelineImport(effect, ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add(effect, avfx).Add(spark, [5]), 0, Library: "spell_dir", InLibrary: true);
            var fromImport = TimelineLibraryCopies.Read(new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", null, null, import), path => path == game);
            check(fromImport.GamePath == path && fromImport.Files.Count == 2 && fromImport.Files[spark].SequenceEqual(new byte[] { 5 }),
                "Read_Effect_TakesMappedTextures: an import's own dependencies, nothing read from a library folder");

            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), [1, 2, 3, 4]);
            check(Message(() => TimelineLibraryCopies.Read(source, _ => false)) == "burst.avfx is not a readable effect file.",
                "Read_Effect_TakesMappedTextures: an unreadable effect is refused");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_Effect_MissingDependency_Refused(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            const string effect = "vfx/spell/burst.avfx", spark = "vfx/spell/texture/spark.atex";
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), Avfx([spark], []));
            WriteMeta(root, new System.Text.Json.Nodes.JsonObject { ["DefaultData"] = Files((effect, "burst.avfx"), (spark, "tex\\spark.atex")) });
            var source = new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root, Path.Combine(root, "burst.avfx"), null);
            check(Message(() => TimelineLibraryCopies.Read(source, NoGame)) == "spark.atex could not be read from Spell Pack.",
                "Read_Effect_MissingDependency_Refused: a texture the library maps but doesn't have is refused");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_Effect_UnaddableDependency_Refused(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            const string effect = "vfx/spell/burst.avfx", glow = "vfx/spell/texture/glow.dds", spaced = "vfx/my fx/glow.atex";
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), Avfx([glow], []));
            File.WriteAllBytes(Path.Combine(root, "glow.dds"), [1]);
            WriteMeta(root, new System.Text.Json.Nodes.JsonObject { ["DefaultData"] = Files((effect, "burst.avfx"), (glow, "glow.dds")) });
            var source = new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root, Path.Combine(root, "burst.avfx"), null);
            check(Message(() => TimelineLibraryCopies.Read(source, NoGame)) == $"burst.avfx references {glow}, which can't be added to a mod.",
                "Read_Effect_UnaddableDependency_Refused: a file type a mod can't hold is refused");
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), Avfx([spaced], []));
            check(Message(() => TimelineLibraryCopies.Read(source, _ => true)) == $"burst.avfx references {spaced}, which can't be added to a mod.",
                "Read_Effect_UnaddableDependency_Refused: a path the game can't load is refused, even one it says it has");
            const string vanilla = "vfx/common/texture/glow.tex";
            var withVanilla = Avfx([vanilla], []);
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), withVanilla);
            var copy = TimelineLibraryCopies.Read(source, path => path == vanilla);
            check(copy.Files.Count == 1 && copy.Files.ContainsKey(TimelineImports.EffectPath("burst.avfx", withVanilla)),
                "Read_Effect_UnaddableDependency_Refused: a vanilla file of a kind a mod can't hold is left as the game has it");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_Effect_TextureBesideItsOption(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            const string effect = "vfx/spell/burst.avfx", spark = "vfx/spell/texture/spark.atex";
            var avfx = Avfx([spark], []);
            Directory.CreateDirectory(Path.Combine(root, "blue"));
            Directory.CreateDirectory(Path.Combine(root, "red"));
            File.WriteAllBytes(Path.Combine(root, "blue", "burst.avfx"), avfx);
            File.WriteAllBytes(Path.Combine(root, "red", "burst.avfx"), avfx);
            File.WriteAllBytes(Path.Combine(root, "blue", "spark.atex"), [1]);
            File.WriteAllBytes(Path.Combine(root, "red", "spark.atex"), [2]);
            WriteMeta(root, new System.Text.Json.Nodes.JsonObject
            {
                ["DefaultData"] = Files(),
                ["Groups"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["Name"] = "Colour",
                    ["Options"] = new System.Text.Json.Nodes.JsonArray(
                        Option("Blue", Files((effect, "blue\\burst.avfx"), (spark, "blue\\spark.atex"))),
                        Option("Red", Files((effect, "red\\burst.avfx"), (spark, "red\\spark.atex")))),
                }),
            });
            var red = TimelineLibraryCopies.Read(new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root,
                Path.Combine(root, "red", "burst.avfx"), null), NoGame);
            check(red.Files[spark].SequenceEqual(new byte[] { 2 }), "Read_Effect_TextureBesideItsOption: the texture from the effect's own option");
            var blue = TimelineLibraryCopies.Read(new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root,
                Path.Combine(root, "blue", "burst.avfx"), null), NoGame);
            check(blue.Files[spark].SequenceEqual(new byte[] { 1 }), "Read_Effect_TextureBesideItsOption: the other option's effect takes its own");
        }
        finally
        {
            Delete(root);
        }
    }

    private static void Read_Effect_UnreadableMetadata_Refused(Action<bool, string> check)
    {
        var root = TempRoot();
        try
        {
            const string effect = "vfx/spell/burst.avfx", spark = "vfx/spell/texture/spark.atex";
            File.WriteAllBytes(Path.Combine(root, "burst.avfx"), Avfx([spark], []));
            File.WriteAllText(Path.Combine(root, "meta.json"), "{ not json");
            var source = new LibrarySource(effect, TimelineAddKind.Effect, "spell_dir", "Spell Pack", root, Path.Combine(root, "burst.avfx"), null);
            check(Message(() => TimelineLibraryCopies.Read(source, NoGame)) == "spark.atex could not be read from Spell Pack.",
                "Read_Effect_UnreadableMetadata_Refused: a library whose meta.json can't be read is refused, naming the file it was read for");
            check(TimelineLibraryCopies.Read(source, path => path == spark).Files.Count == 1,
                "Read_Effect_UnreadableMetadata_Refused: not when the game has every file the effect names");
        }
        finally
        {
            Delete(root);
        }
    }

    private static System.Text.Json.Nodes.JsonObject Files(params (string GamePath, string File)[] files)
    {
        var mapping = new System.Text.Json.Nodes.JsonObject();
        foreach (var (gamePath, file) in files)
            mapping[gamePath] = file;
        return new System.Text.Json.Nodes.JsonObject { ["Files"] = mapping };
    }

    private static System.Text.Json.Nodes.JsonObject Option(string name, System.Text.Json.Nodes.JsonObject files)
    {
        files["Name"] = name;
        return files;
    }

    private static void WriteMeta(string root, System.Text.Json.Nodes.JsonObject meta)
    {
        meta["FileVersion"] = 4;
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
    }

    private static void Apply_RewritesOnlyPlayedPaths(Action<bool, string> check)
    {
        byte[] bytes = [4, 5, 6];
        var copy = Import(TimelineImports.SoundPath("ring.scd", bytes), bytes);
        var doc = Doc(Sound("s1", Ring), Sound("s2", Ring) with { Pin = "o0" }, Sound("s3", "sound/other.scd"));
        var copies = new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [Ring] = copy };
        var applied = TimelineLibraryCopies.Apply(doc, copies);
        check(applied.Events[0].Path == copy.GamePath && applied.Events[1].Path == Ring && applied.Events[2].Path == "sound/other.scd",
            "Apply_RewritesOnlyPlayedPaths: the event playing it as it is moves to the copy, a pinned one and another path stay");
        check(doc.Events[0].Path == Ring && applied.Events[0] with { Path = Ring } == doc.Events[0],
            "Apply_RewritesOnlyPlayedPaths: the input document is unchanged and only the path moved");
        check(ReferenceEquals(TimelineLibraryCopies.Apply(doc, new Dictionary<string, TimelineImport>()), doc), "Apply_RewritesOnlyPlayedPaths: no copies, the same document");
    }

    private static void OwnFiles_EveryFile(Action<bool, string> check)
    {
        var effect = new TimelineImport("vfx/instant_edit/burst_00000000.avfx", ImmutableDictionary<string, byte[]>.Empty
            .Add("vfx/instant_edit/burst_00000000.avfx", [1]).Add("vfx/spell/texture/spark.atex", [2]).Add("sound/spell/chime.scd", [3]), 0);
        var sound = Import("sound/instant_edit/ring_00000000.scd", [4]);
        var own = TimelineLibraryCopies.OwnFiles([effect, sound]);
        check(own.Count == 4 && own.Contains("VFX/spell/texture/spark.atex") && own.Contains("sound/spell/chime.scd") &&
              own.Contains(effect.GamePath.ToUpperInvariant()) && own.Contains(sound.GamePath),
            "OwnFiles_EveryFile: every copy's own file and its dependencies, by any case");
    }

    private static void Copies_OverwrittenSound_TakesEditedBytes(Action<bool, string> check)
    {
        var disk = ScdModelFixture.RandomSet(1);
        var edited = ScdModelFixture.RandomSet(2);
        var import = Import(Ring, disk) with { Library = "bells_dir", InLibrary = true };
        var source = new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null, import);
        var overwritten = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["SOUND/bells/ring.scd"] = edited };
        var copies = TimelineLibraryCopies.Copies([source], overwritten, NoGame);
        var path = TimelineImports.SoundPath("ring.scd", edited);
        check(copies.Count == 1 && copies[Ring] is { } copy && copy.GamePath == path && copy.Files.Count == 1 && copy.Files[path].SequenceEqual(edited) &&
              copy.Seconds == ScdFile.TrySeconds(edited) && copy.Library == null,
            "Copies_OverwrittenSound_TakesEditedBytes: a sound the save writes over in its library is copied from the edited bytes, at their path");
        check(TimelineLibraryCopies.Copies([source], new Dictionary<string, byte[]>(), NoGame)[Ring].Files.Values.Single().SequenceEqual(disk),
            "Copies_OverwrittenSound_TakesEditedBytes: without an overwrite, the library's own bytes");
    }

    private static void Copies_SameFileTwice_OneAddedFile(Action<bool, string> check)
    {
        const string other = "sound/chimes/ring.scd";
        var bytes = ScdModelFixture.RandomSet(1);
        LibrarySource[] sources =
        [
            new(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null, Import(Ring, bytes) with { Library = "bells_dir", InLibrary = true }),
            new(other, TimelineAddKind.Sound, "chimes_dir", "Chime Sounds", null, null, Import(other, bytes) with { Library = "chimes_dir", InLibrary = true }),
        ];
        var copies = TimelineLibraryCopies.Copies(sources, new Dictionary<string, byte[]>(), NoGame);
        var saved = TimelineLibraryCopies.Apply(Doc(Sound("s1", Ring), Sound("s2", other)), copies);
        var added = InstantEdit.Ui.TimelineWindowViews.AddedFiles(saved, copies.Values);
        var path = TimelineImports.SoundPath("ring.scd", bytes);
        check(saved.Events.All(ev => ev.Path == path) && added.Count == 1 && added[path].SequenceEqual(bytes),
            "Copies_SameFileTwice_OneAddedFile: two library files with the same name and bytes become one file in the mod");
        LibrarySource[] differ = [sources[0], sources[1] with { Import = Import(other, ScdModelFixture.RandomSet(2)) with { Library = "chimes_dir", InLibrary = true } }];
        var apart = TimelineLibraryCopies.Copies(differ, new Dictionary<string, byte[]>(), NoGame);
        check(apart[Ring].GamePath != apart[other].GamePath, "Copies_SameFileTwice_OneAddedFile: different bytes get their own paths");
    }

    private static readonly AnimationResource Edited = new("chara/action/dance.pap", "C:/mods/anim/dance.pap", "dance", "anim_dir", "C:/mods/anim", "dance.pap");
    private const string Spark = "vfx/spell/texture/spark.atex";

    private static AnimationResource HeldBy(string mod, byte[] bytes) =>
        new(Spark, $"C:/mods/{mod}/spark.atex", AnimationPap.Hash(bytes), mod, $"C:/mods/{mod}", "spark.atex");

    private static void WantedFrom_BothKindsOnce(Action<bool, string> check)
    {
        var bells = Library("bells_dir", "Bell Sounds", "C:/libs/bells", Ring);
        var spell = Library("spell_dir", "Spell Pack", "C:/libs/spell", "vfx/spell/burst.avfx");
        var doc = Doc(Sound("s1", Ring), Effect("e1", "vfx/spell/burst.avfx"));
        // A library of both kinds is listed under each; it counts once.
        IReadOnlyList<TimelineLibraryFiles> Of(TimelineAddKind kind) => kind == TimelineAddKind.Sound ? [bells, spell] : [spell, bells];
        check(TimelineLibraryCopies.WantedFrom(doc, Of, Both, null, NoImports, NoGame) is [{ GamePath: Ring, Library: "bells_dir" }, { Library: "spell_dir" }],
            "WantedFrom_BothKindsOnce: the libraries of both kinds, each once, as the save and the popup read them");
        check(TimelineLibraryCopies.WantedFrom(doc, null, Both, null, NoImports, NoGame).IsEmpty, "WantedFrom_BothKindsOnce: none without libraries");
    }

    private static void Into_NothingWanted_AsItIs(Action<bool, string> check)
    {
        var doc = Doc(Sound("s1", Ring));
        var added = ImmutableDictionary<string, byte[]>.Empty.Add("sound/instant_edit/own_00000000.scd", [1]);
        var lips = ImmutableDictionary<string, byte[]>.Empty.Add(Ring, [2]);
        var copied = TimelineLibraryCopies.Into(doc, added, lips, [], new Dictionary<string, byte[]>(), NoGame);
        check(ReferenceEquals(copied.Document, doc) && copied.Added == added && copied.LipSounds == lips && copied.Owned == null,
            "Into_NothingWanted_AsItIs: without library files the save is as it was, and no file is the mod's own");
    }

    private static void Into_MovesEventsFilesAndLips(Action<bool, string> check)
    {
        var bytes = ScdModelFixture.RandomSet(1);
        var import = Import(Ring, bytes) with { Library = "bells_dir", InLibrary = true };
        var source = new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null, import);
        const string own = "sound/instant_edit/own_00000000.scd";
        var doc = Doc(Sound("s1", Ring), Sound("s2", own), MixedSetsFixture.Lip("l1", "cfxl_lip_ah") with { LipsOf = "s1" });
        var added = ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(own, [5]);
        var copied = TimelineLibraryCopies.Into(doc, added, ImmutableDictionary<string, byte[]>.Empty.Add(Ring, [9]), [source],
            new Dictionary<string, byte[]>(), NoGame);
        var path = TimelineImports.SoundPath("ring.scd", bytes);
        check(copied.Document.Events[0].Path == path && copied.Document.Events[1].Path == own && doc.Events[0].Path == Ring,
            "Into_MovesEventsFilesAndLips: the library event plays the copy, the others and the open document stay");
        check(copied.Added.Count == 2 && copied.Added[path].SequenceEqual(bytes) && copied.Added[own].SequenceEqual(new byte[] { 5 }),
            "Into_MovesEventsFilesAndLips: the copy is added beside the animation's own import");
        check(copied.LipSounds.Count == 1 && copied.LipSounds[path].SequenceEqual(bytes),
            "Into_MovesEventsFilesAndLips: the lips follow the copy's path and bytes");
        check(copied.Owned is { Count: 1 } owned && owned.Contains(path), "Into_MovesEventsFilesAndLips: the copy is a file the mod holds itself");
    }

    private static void Into_ConflictingImport_Refused(Action<bool, string> check)
    {
        var bytes = ScdModelFixture.RandomSet(1);
        var source = new LibrarySource(Ring, TimelineAddKind.Sound, "bells_dir", "Bell Sounds", null, null,
            Import(Ring, bytes) with { Library = "bells_dir", InLibrary = true });
        var path = TimelineImports.SoundPath("ring.scd", bytes);
        var added = ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(path, [7]);
        check(Message(() => TimelineLibraryCopies.Into(Doc(Sound("s1", Ring)), added, ImmutableDictionary<string, byte[]>.Empty, [source],
                  new Dictionary<string, byte[]>(), NoGame)) == $"Two imports need different files at {path}. Remove one of them.",
            "Into_ConflictingImport_Refused: an import needing other bytes at a copy's path stops the save");
        var same = added.SetItem(path, bytes);
        check(TimelineLibraryCopies.Into(Doc(Sound("s1", Ring)), same, ImmutableDictionary<string, byte[]>.Empty, [source],
                  new Dictionary<string, byte[]>(), NoGame).Added.Count == 1,
            "Into_ConflictingImport_Refused: the same bytes there are one file");
    }

    private static System.Text.Json.Nodes.JsonObject Meta(System.Text.Json.Nodes.JsonObject defaults, params System.Text.Json.Nodes.JsonObject[] options) => new()
    {
        ["FileVersion"] = 4,
        ["DefaultData"] = defaults,
        ["Groups"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
        {
            ["Name"] = "Emote", ["Type"] = "Single", ["Options"] = new System.Text.Json.Nodes.JsonArray(options),
        }),
    };

    private static void Owned_EveryOwnerOptionMaps_Reuses(Action<bool, string> check)
    {
        var reused = new List<(string GamePath, string Mod)>();
        var meta = Meta(Files((Edited.GamePath, "dance.pap"), (Spark, "instant_edit/spark.atex")));
        check(AnimationEditService.Owned(Spark, meta, Edited, reused) && reused.SequenceEqual([(Spark, "anim_dir")]),
            "Owned_EveryOwnerOptionMaps_Reuses: a path the mod maps where the animation is stays as it is, reused from this mod");
        var both = Meta(Files(), Option("A", Files((Edited.GamePath, "a/dance.pap"), (Spark, "a/spark.atex"))),
            Option("B", Files((Edited.GamePath, "b/dance.pap"), (Spark, "b/spark.atex"))));
        check(AnimationEditService.Owned(Spark, both, Edited, []), "Owned_EveryOwnerOptionMaps_Reuses: every option playing the animation maps it, to any file");
    }

    private static void Owned_OtherOptionOnly_Writes(Action<bool, string> check)
    {
        var reused = new List<(string GamePath, string Mod)>();
        // Another emote's option holds the copy: this emote's option doesn't, whatever the collection gives there.
        var other = Meta(Files(), Option("A", Files(("chara/action/wave.pap", "a/wave.pap"), (Spark, "instant_edit/spark.atex"))),
            Option("B", Files((Edited.GamePath, "b/dance.pap"))));
        check(!AnimationEditService.Owned(Spark, other, Edited, reused) && reused.Count == 0,
            "Owned_OtherOptionOnly_Writes: a copy only another option of the mod maps is written for this one");
        var some = Meta(Files(), Option("A", Files((Edited.GamePath, "a/dance.pap"), (Spark, "a/spark.atex"))),
            Option("B", Files((Edited.GamePath, "b/dance.pap"))));
        var partly = new List<(string GamePath, string Mod)>();
        check(!AnimationEditService.Owned(Spark, some, Edited, partly) && partly.SequenceEqual([(Spark, "anim_dir")]),
            "Owned_OtherOptionOnly_Writes: one option playing the animation without it is enough to write it, and the file the other plays counts as reused");
        check(!AnimationEditService.Owned(Spark, null, Edited, reused) && !AnimationEditService.Owned(Spark, Meta(Files((Spark, "spark.atex"))), Edited, reused) &&
              reused.Count == 0,
            "Owned_OtherOptionOnly_Writes: written when the meta can't be read or doesn't map the animation");
    }

    private static void Given_Default_Unchanged(Action<bool, string> check)
    {
        byte[] bytes = [1, 2, 3];
        var reused = new List<(string GamePath, string Mod)>();
        check(AnimationEditService.Given(Spark, bytes, HeldBy("bells_dir", bytes), Edited, reused) && reused.SequenceEqual([(Spark, "bells_dir")]),
            "Given_Default_Unchanged: another mod's same file is reused, from that mod");
        check(Refused(() => AnimationEditService.Given(Spark, [4], HeldBy("bells_dir", bytes), Edited, [])),
            "Given_Default_Unchanged: another mod's different file is still refused");
        check(Refused(() => AnimationEditService.Given(Spark, [4], HeldBy("anim_dir", bytes), Edited, [])),
            "Given_Default_Unchanged: the mod's own different file is still refused");
        var game = new List<(string GamePath, string Mod)>();
        check(AnimationEditService.Given(Spark, bytes, new AnimationResource(Spark, "game", AnimationPap.Hash(bytes)), Edited, game) && game.Count == 0,
            "Given_Default_Unchanged: the game's same file is left as it is, not reused from a mod");
    }

    private static void LaterEditUsesAdded_ByReusedMod(Action<bool, string> check)
    {
        var now = DateTime.UtcNow;
        AnimationEditJournal Added(string mod) => new()
        {
            Id = Guid.NewGuid(), State = "Activated", CreatedUtc = now,
            Files = [new AnimationFileChange(Spark, $"C:/mods/{mod}/instant_edit/spark.atex", mod, $"C:/mods/{mod}", "instant_edit/spark.atex", "", "after", "", "",
                AddedFor: Edited.GamePath, SharedDependency: true)],
        };
        AnimationEditJournal Later(string? from) => new()
        {
            Id = Guid.NewGuid(), State = "Activated", CreatedUtc = now.AddSeconds(5), ReusedFiles = [Spark.ToUpperInvariant()],
            ReusedFrom = from == null ? new Dictionary<string, string>() : new Dictionary<string, string> { [Spark] = from },
        };
        var first = Added("bells_a");
        check(!AnimationEditService.LaterEditUsesAdded(first, [first, Later("anim_dir")]),
            "LaterEditUsesAdded_ByReusedMod: another mod's later save reusing its own copy doesn't hold this mod's undo");
        check(AnimationEditService.LaterEditUsesAdded(first, [first, Later("BELLS_A")]),
            "LaterEditUsesAdded_ByReusedMod: a later save that found the file in this mod holds its undo");
        check(AnimationEditService.LaterEditUsesAdded(first, [first, Later(null)]),
            "LaterEditUsesAdded_ByReusedMod: a reuse with no mod (an older journal) holds it by path alone");
    }

    private static bool Refused(Action action)
    {
        try { action(); }
        catch (IOException) { return true; }
        return false;
    }

    private static void LipSounds_FollowRewrittenPath(Action<bool, string> check)
    {
        var bytes = ScdModelFixture.RandomSet(1);
        var copy = Import(TimelineImports.SoundPath("ring.scd", bytes), bytes);
        var doc = Doc(Sound("s1", Ring), MixedSetsFixture.Lip("l1", "cfxl_lip_ah") with { LipsOf = "s1" });
        var saved = TimelineLibraryCopies.Apply(doc, new Dictionary<string, TimelineImport>(StringComparer.OrdinalIgnoreCase) { [Ring] = copy });
        var old = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [Ring] = [9] };
        var lips = LipSyncLinks.LipSounds(saved, [copy], null, path => old.GetValueOrDefault(path));
        check(lips.Count == 1 && lips.TryGetValue(copy.GamePath, out var held) && held.SequenceEqual(bytes) && !lips.ContainsKey(Ring),
            "LipSounds_FollowRewrittenPath: lips follow the copy's path and bytes, not the library's");
    }

    private static void Kinds_NoPick_Both(Action<bool, string> check)
    {
        var kinds = TimelineLibraryCopies.Kinds(new Dictionary<TimelineAddKind, string?>(), "dance_dir", AnimationDestination.NewMod);
        check(kinds.SetEquals(Both), "Kinds_NoPick_Both: without a pick both kinds are copied");
        var intoMod = TimelineLibraryCopies.Kinds(new Dictionary<TimelineAddKind, string?> { [TimelineAddKind.Sound] = null }, "dance_dir", AnimationDestination.InPlace);
        check(intoMod.SetEquals(Both), "Kinds_NoPick_Both: a pick of this mod copies its kind too");
    }

    private static void Kinds_LibraryPick_DropsKind(Action<bool, string> check)
    {
        var kinds = TimelineLibraryCopies.Kinds(new Dictionary<TimelineAddKind, string?> { [TimelineAddKind.Sound] = "bells_dir" }, "dance_dir",
            AnimationDestination.NewOption);
        check(kinds.SetEquals([TimelineAddKind.Effect]), "Kinds_LibraryPick_DropsKind: a kind picked into a library leaves its library files there");
    }

    private static void Kinds_PickIsOwnMod_Keeps(Action<bool, string> check)
    {
        var kinds = TimelineLibraryCopies.Kinds(new Dictionary<TimelineAddKind, string?> { [TimelineAddKind.Effect] = "DANCE_DIR" }, "dance_dir",
            AnimationDestination.NewMod);
        check(kinds.SetEquals(Both), "Kinds_PickIsOwnMod_Keeps: a pick of the actor's own mod is this mod for it");
    }

    private static void Kinds_LibraryDestination_Empty(Action<bool, string> check)
    {
        check(TimelineLibraryCopies.Kinds(new Dictionary<TimelineAddKind, string?>(), "dance_dir", AnimationDestination.Library).Count == 0,
            "Kinds_LibraryDestination_Empty: a library save copies nothing");
    }

    private static TimelineLibraryFiles Library(string directory, string name, string root, params string[] paths) =>
        new(directory, name, root, paths.ToImmutableDictionary(path => path, path => $"{root}/{path}", StringComparer.OrdinalIgnoreCase));

    private static TimelineImport Import(string path, byte[] bytes) =>
        new(path, ImmutableDictionary<string, byte[]>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(path, bytes), 1);

    private static TimelineDocument Doc(params TimelineEvent[] events) => new(30, 30, null, [.. events], 1);

    private static TimelineEvent Sound(string key, string path) =>
        new(key, "C063", TimelineLane.Sound, 0, 0, false, path, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty);

    private static TimelineEvent Effect(string key, string path) =>
        new(key, "C012", TimelineLane.Effect, 0, 10, false, path, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty);

    private static string? Message(Action action)
    {
        try { action(); }
        catch (InvalidDataException e) { return e.Message; }
        return null;
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-library-copies-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Delete(string root)
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    /// <summary>An AVFX with texture chunks and one emitter naming the sounds, names stored as the game stores them.</summary>
    private static byte[] Avfx(string[] textures, string[] sounds)
    {
        static byte[] Chunk(string name, byte[] payload)
        {
            var result = new byte[8 + payload.Length + ((-payload.Length) & 3)];
            Encoding.ASCII.GetBytes(new string(name.Reverse().ToArray())).CopyTo(result, 0);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), payload.Length);
            payload.CopyTo(result, 8);
            return result;
        }
        static byte[] Text(string value) => Encoding.ASCII.GetBytes(value + "\0");
        var body = new List<byte>();
        body.AddRange(Chunk("Ver", [1, 0, 0, 0]));
        foreach (var texture in textures) body.AddRange(Chunk("Tex", Text(texture)));
        if (sounds.Length > 0) body.AddRange(Chunk("Emit", sounds.SelectMany(s => Chunk("SdNm", Text(s))).ToArray()));
        return Chunk("AVFX", [.. body]);
    }
}
