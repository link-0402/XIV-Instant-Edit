using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// A save that writes a face library file into an expression library mod other than its own: staged and journaled
/// beside the save's files, written at a fresh path the library maps, and put back on undo, or a library the save made
/// disabled. Runs the commit service's staging and its library steps on temporary mod folders; the Penumbra side
/// (resolving, adding, enabling, reloading) is checked in game.
/// </summary>
internal static class FaceLibraryCommitFixture
{
    private const string Pap = "chara/human/c0101/animation/a0001/bt_common/emote/laugh.pap";
    private const string LibraryPath = "chara/human/c0101/animation/f0001/nonresident/test_faces.pap";
    private static readonly FaceLibraryMarker Marker = new(FaceLibraryMod.Version, "Test Faces", "test_faces");
    private static readonly byte[] OldBytes = [5, 5, 5];
    private static readonly byte[] NewBytes = [6, 6, 6, 6];

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditFaceLibraryCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            var config = Path.Combine(parent, "Config");
            var store = new AnimationJournalStore(config);
            var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), store);
            var mod = Path.Combine(parent, "Mod");
            Directory.CreateDirectory(Path.Combine(mod, "files"));
            File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);

            OldJournal(commits, store, mod, parent, check);
            Existing(commits, store, mod, parent, check);
            NoFileYet(commits, mod, parent, check);
            Created(commits, mod, parent, check);
            LaterChange(commits, mod, parent, check, reject);
            LaterUse(commits, mod, parent, check, reject);
            Refused(commits, mod, parent, check, reject);
            LibraryOnly(commits, store, mod, parent, check, reject);
            RaceFilesCommitAndUndo(commits, store, mod, parent, check, reject);
            RaceFilesRollBack(commits, mod, parent, check, reject);
            RaceFileChangedRefusesUndo(commits, mod, parent, check, reject);
            RaceFilesStopBeforeMapping(commits, store, mod, parent, check, reject);
            RaceFilesSharingOneFile(commits, mod, parent, check, reject);
            RaceFilesWithSameBytesShareOneFile(commits, store, mod, parent, check, reject);
            CreatedLibraryWithRaceFilesDisablesOnUndo(commits, mod, parent, check, reject);
            RaceFilesRefused(commits, mod, parent, reject);
            ManyRaceFilesStageQuickly(commits, mod, parent, check);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>An in-place timeline save of the laugh in <paramref name="mod"/>.</summary>
    private static (AnimationBakeRequest Request, AnimationDependencyManifest Manifest) Save(string mod)
    {
        var clip = new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb");
        var path = Path.Combine(mod, "files", "laugh.pap");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", clip, null, [Pap],
            [new AnimationResource(Pap, path, AnimationPap.Hash(File.ReadAllBytes(path)), "Mod", mod, "files/laugh.pap")], DateTime.UtcNow, true);
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false,
            AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(false, 0, null));
        return (request, new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty));
    }

    private static AnimationEditJournal Prepare(AnimationCommitService commits, string mod, AnimationCommitService.LibraryFile? library,
        IReadOnlyList<AnimationCommitService.LibraryFile>? races = null, bool share = false)
    {
        var (request, manifest) = Save(mod);
        return commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [1, 2, 3]), CancellationToken.None,
            library: library, raceLibraries: races, shareSameRaceFiles: share).GetAwaiter().GetResult();
    }

    /// <summary>The library's file for another race and face folder.</summary>
    private static string RacePath(string race, string face) => $"chara/human/{race}/animation/{face}/nonresident/test_faces.pap";

    /// <summary>A race file of the library at <paramref name="root"/>: over the file it maps at <paramref name="gamePath"/> now, if any.</summary>
    private static AnimationCommitService.LibraryFile RaceFile(string root, string gamePath, byte[] bytes)
    {
        var mapped = ModMetadata.AnimationMappedFiles(root, gamePath);
        var current = mapped.Count == 0 ? null : new AnimationResource(gamePath, Path.Combine(root, mapped[0]),
            AnimationPap.Hash(File.ReadAllBytes(Path.Combine(root, mapped[0]))), Path.GetFileName(root), root, mapped[0]);
        return new(gamePath, bytes, Path.GetFileName(root), root, Marker, false, current);
    }

    /// <summary>A file the library maps at <paramref name="gamePath"/> in its default data, as an earlier save leaves it.</summary>
    private static void MapFile(string root, string gamePath, string relative, byte[] bytes)
    {
        File.WriteAllBytes(Path.Combine(root, relative), bytes);
        ModMetadata.AddDefaultFileMapping(root, gamePath, relative);
    }

    /// <summary>A library mod in <paramref name="parent"/>: its marker, and with <paramref name="withFile"/> its PAP for the face folder.</summary>
    private static string Library(string parent, string name, bool withFile)
    {
        var root = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(root, "files"));
        var files = new JsonObject();
        if (withFile)
        {
            File.WriteAllBytes(Path.Combine(root, "files", "faces.pap"), OldBytes);
            files[LibraryPath] = "files/faces.pap";
        }
        var meta = ModMetadata.CreateV4ModMetadata(name, "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = files, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        File.WriteAllText(Path.Combine(root, FaceLibraryMod.MarkerFile), FaceLibraryMod.Serialize(Marker));
        return root;
    }

    private static AnimationCommitService.LibraryFile Existing(string root, string gamePath = LibraryPath, bool mixed = false)
    {
        var current = Path.Combine(root, "files", "faces.pap");
        return new(gamePath, NewBytes, Path.GetFileName(root), root, Marker, false,
            File.Exists(current) ? new AnimationResource(LibraryPath, current, AnimationPap.Hash(File.ReadAllBytes(current)), Path.GetFileName(root), root, "files/faces.pap") : null,
            mixed);
    }

    private static IReadOnlyList<string> Mapped(string root) => ModMetadata.AnimationMappedFiles(root, LibraryPath);

    private static (int Disabled, int Reloaded) Undo(AnimationCommitService commits, AnimationEditJournal journal, AnimationCommitService.LibraryUndo step,
        IReadOnlyList<AnimationCommitService.LibraryUndo>? races = null)
    {
        var (disabled, reloaded) = (0, 0);
        commits.UndoLibraryAsync(journal, step, () => { disabled++; return Task.CompletedTask; }, () => { reloaded++; return Task.CompletedTask; }, races)
            .GetAwaiter().GetResult();
        return (disabled, reloaded);
    }

    /// <summary>A journal from before libraries reads with none; one with a library reads it back.</summary>
    private static void OldJournal(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Old Journal Faces", withFile: true);
        var journal = Prepare(commits, mod, Existing(root));
        var path = Path.Combine(store.DirectoryFor(journal.Id), "journal.json");
        var read = store.Load().Single(j => j.Id == journal.Id);
        var valid = true;
        try { commits.ValidateLibrary(read, read.Library!); }
        catch (InvalidDataException) { valid = false; }
        check(read.Library is { Created: false, Pack: "test_faces", File.RenamedFromRelativePath: "files/faces.pap" } && valid,
            "a journal with a library file reads it back and recovery accepts it");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json.Remove("Library");
        File.WriteAllText(path, json.ToJsonString());
        check(store.Load().Single(j => j.Id == journal.Id) is { Library: null, Files.Count: 1 }, "a journal written before libraries loads with none");

        // OldJournalWithoutRaceLibraries: a save written before race files loads with none and undoes as before.
        var olderRoot = Library(parent, "Older Faces", withFile: true);
        var older = Prepare(commits, mod, Existing(olderRoot));
        commits.WriteLibrary(older, null);
        var olderPath = Path.Combine(store.DirectoryFor(older.Id), "journal.json");
        var olderJson = JsonNode.Parse(File.ReadAllText(olderPath))!.AsObject();
        var hadRaces = olderJson.Remove("RaceLibraries") && olderJson.Remove("RaceLibrariesWritten");
        File.WriteAllText(olderPath, olderJson.ToJsonString());
        var loaded = store.Load().Single(j => j.Id == older.Id);
        loaded.State = "Activated";
        var step = commits.CheckLibraryUndo(loaded, out var races);
        var (disabled, reloaded) = Undo(commits, loaded, step);
        check(hadRaces && loaded.RaceLibraries.Count == 0 && loaded.RaceLibrariesWritten == 0 && races.Length == 0 &&
              step == AnimationCommitService.LibraryUndo.Restore && disabled == 0 && reloaded == 1 &&
              File.ReadAllBytes(Path.Combine(olderRoot, "files", "faces.pap")).SequenceEqual(OldBytes) && Mapped(olderRoot).SequenceEqual(["files/faces.pap"]),
            "a journal written before race files loads with none and its undo puts the library's file back as before");
    }

    /// <summary>An existing library's file: backed up, written at a fresh path the library maps, then put back.</summary>
    private static void Existing(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Existing Faces", withFile: true);
        var mainMeta = File.Exists(Path.Combine(mod, "meta.json"));
        var journal = Prepare(commits, mod, Existing(root));
        var library = journal.Library!;
        check(journal.Files.Count == 1 && journal.Files.All(f => f.ModDirectory == "Mod") &&
              library.File.RelativePath.StartsWith("files/faces.ie", StringComparison.Ordinal) && library.File.RenamedFromRelativePath == "files/faces.pap" &&
              File.Exists(library.File.Staged) && !File.Exists(library.File.Target),
            $"the library file is staged at a fresh path beside the save's own files, not among them ({library.File.RelativePath})");

        commits.WriteLibrary(journal, null);
        library = journal.Library!;
        check(File.ReadAllBytes(library.File.Target).SequenceEqual(NewBytes) && Mapped(root).SequenceEqual([library.File.RelativePath]) &&
              !File.Exists(Path.Combine(root, "files", "faces.pap")) && library.File.Backup.Length > 0 &&
              store.Load().Single(j => j.Id == journal.Id).Library!.File.Backup == library.File.Backup,
            "commit writes the new file, maps the library's game path to it, and journals the old file's backup");
        check(File.Exists(Path.Combine(mod, "meta.json")) == mainMeta, "the save's own mod is not touched by the library step");

        journal.State = "Activated";
        var step = commits.CheckLibraryUndo(journal);
        var (disabled, reloaded) = Undo(commits, journal, step);
        check(step == AnimationCommitService.LibraryUndo.Restore && disabled == 0 && reloaded == 1 &&
              File.ReadAllBytes(Path.Combine(root, "files", "faces.pap")).SequenceEqual(OldBytes) && Mapped(root).SequenceEqual(["files/faces.pap"]) &&
              !File.Exists(library.File.Target),
            "undo puts the old file and mapping back and removes the new file");
        check(commits.CheckLibraryUndo(journal) == AnimationCommitService.LibraryUndo.Nothing, "undoing again after a restart finds nothing left");
    }

    /// <summary>An existing library with no file for this face folder yet: mapped in its default data, taken out on undo.</summary>
    private static void NoFileYet(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Growing Faces", withFile: false);
        var journal = Prepare(commits, mod, Existing(root));
        commits.WriteLibrary(journal, null);
        var file = journal.Library!.File;
        check(file.RenamedFromRelativePath == null && file.BeforeHash == "" && Mapped(root).SequenceEqual([file.RelativePath]) && File.Exists(file.Target),
            "a library without a file for the face folder gets one mapped in its default data");
        var step = commits.CheckLibraryUndo(journal);
        Undo(commits, journal, step);
        check(step == AnimationCommitService.LibraryUndo.Restore && Mapped(root).Count == 0 && !File.Exists(file.Target),
            "undo takes that mapping and file out again");
    }

    /// <summary>A library the save makes: its folder, files and markers; undo disables it and deletes nothing.</summary>
    private static void Created(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Path.Combine(parent, "New Faces");
        var journal = Prepare(commits, mod, new(LibraryPath, NewBytes, "New Faces", root, Marker, true, null));
        check(!Directory.Exists(root) && journal.Library is { Created: true }, "prepare stages a new library without making its folder");
        commits.WriteLibrary(journal, "Tester");
        var file = journal.Library!.File;
        var meta = ModMetadata.LoadV4ModMetadata(root);
        var owner = JsonNode.Parse(File.ReadAllText(Path.Combine(root, ".instant-edit-animation.json")))!;
        check(FaceLibraryMod.TryRead(root, out var marker) && marker == Marker && Mapped(root).SequenceEqual([file.RelativePath]) &&
              File.ReadAllBytes(file.Target).SequenceEqual(NewBytes) && meta["Name"]!.GetValue<string>() == "Test Faces" &&
              meta["Author"]!.GetValue<string>() == "Tester" && owner["Id"]!.GetValue<Guid>() == journal.Id,
            "a new library gets its PAP, meta.json, library marker and the job's ownership marker");
        var step = commits.CheckLibraryUndo(journal);
        var (disabled, reloaded) = Undo(commits, journal, step);
        check(step == AnimationCommitService.LibraryUndo.Disable && disabled == 1 && reloaded == 0 && File.Exists(file.Target) &&
              Mapped(root).SequenceEqual([file.RelativePath]),
            "undo of a library the save made disables it and deletes nothing");
        check(journal.Library!.Disabled && Undo(commits, journal, commits.CheckLibraryUndo(journal)).Disabled == 0,
            "a retry after a stop doesn't turn the library off again");
        var other = Prepare(commits, mod, new(LibraryPath, NewBytes, "Half Faces", Path.Combine(parent, "Half Faces"), Marker, true, null));
        Directory.CreateDirectory(other.Library!.ModRoot);
        File.WriteAllText(Path.Combine(other.Library.ModRoot, ".instant-edit-animation.json"), $"{{\"Id\":\"{other.Id}\"}}");
        check(commits.CheckLibraryUndo(other) == AnimationCommitService.LibraryUndo.Disable && !FaceLibraryMod.TryRead(other.Library.ModRoot, out _),
            "a library stopped before its meta.json is never listed, and its undo only disables");
    }

    /// <summary>A save whose only file is the library's (faces copied in): nothing of a mod of its own, and it reads back so.</summary>
    private static void LibraryOnly(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent,
        Action<bool, string> check, Action<Action, string> reject)
    {
        var (save, manifest) = Save(mod);
        var request = save with { Id = Guid.NewGuid(), Destination = AnimationDestination.Library, Operation = AnimationOperation.CopyFaces, Timeline = null };
        AnimationEditJournal Prepare(AnimationBakeRequest bake, ImmutableDictionary<string, byte[]> outputs, AnimationCommitService.LibraryFile? library) =>
            commits.PrepareAsync(bake, manifest, outputs, CancellationToken.None, library: library).GetAwaiter().GetResult();

        var root = Library(parent, "Copied Faces", withFile: true);
        var journal = Prepare(request, ImmutableDictionary<string, byte[]>.Empty, Existing(root));
        check(journal.Files.Count == 0 && journal.ModDirectory == "" && journal.Library is { Created: false, File.RenamedFromRelativePath: "files/faces.pap" } &&
              !AnimationCommitService.NoFilesLeft(journal, false),
            "a library save journals the library's file alone");
        check(store.Load().Single(j => j.Id == journal.Id) is { Request: { Destination: AnimationDestination.Library, Operation: AnimationOperation.CopyFaces }, Files.Count: 0 },
            "a library save's journal reads back with its destination and operation");
        commits.WriteLibrary(journal, null);
        var step = commits.CheckLibraryUndo(journal);
        Undo(commits, journal, step);
        check(step == AnimationCommitService.LibraryUndo.Restore && File.ReadAllBytes(Path.Combine(root, "files", "faces.pap")).SequenceEqual(OldBytes) &&
              Mapped(root).SequenceEqual(["files/faces.pap"]),
            "a library save's undo puts the library's old file back");

        reject(() => Prepare(request with { Id = Guid.NewGuid() }, ImmutableDictionary<string, byte[]>.Empty, null),
            "a library save without a library file is refused");
        reject(() => Prepare(request with { Id = Guid.NewGuid() }, ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [1]), Existing(Library(parent, "Other Faces", withFile: true))),
            "a library save that writes another file is refused");
    }

    /// <summary>A later save changed the library since: the undo is refused and the library stays as it is.</summary>
    private static void LaterChange(AnimationCommitService commits, string mod, string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        foreach (var mixed in new[] { false, true })
        {
            var root = Library(parent, mixed ? "Mixed Faces" : "Saved Faces", withFile: true);
            var journal = Prepare(commits, mod, Existing(root, mixed: mixed));
            check(journal.Library is { } staged && staged.Mixed == mixed, "the journal remembers whether a mixed timeline copied the faces");
            commits.WriteLibrary(journal, null);
            journal.State = "Activated";
            // As a later save does: its own fresh path, mapped in place of this one, and this one's file gone.
            var file = journal.Library!.File;
            var later = AnimationFileRename.NextRelativePath(file.RelativePath);
            File.WriteAllBytes(Path.Combine(root, later), [7]);
            ModMetadata.RenameAnimationFileMapping(root, LibraryPath, file.RelativePath, later);
            File.Delete(file.Target);
            if (mixed)
            {
                var step = commits.CheckLibraryUndo(journal);
                var (disabled, reloaded) = Undo(commits, journal, step);
                check(step == AnimationCommitService.LibraryUndo.Leave && disabled + reloaded == 0 && Mapped(root).SequenceEqual([later]) &&
                      journal.Message.EndsWith(AnimationCommitService.LibraryLeftMessage, StringComparison.Ordinal) &&
                      AnimationEditService.UndoneMessage(journal.Message) == "Files recovered. " + AnimationCommitService.LibraryLeftMessage &&
                      AnimationEditService.UndoneMessage("Timeline saved.") == "Files recovered.",
                    "undo of a mixed timeline's copied faces leaves a library a later save changed, and the undo's message says so");
            }
            else
            {
                reject(() => commits.CheckLibraryUndo(journal), "undo of a save into a library a later save changed is refused");
                check(Mapped(root).SequenceEqual([later]), "a refused library undo leaves the later save's file mapped");
            }
        }
    }

    /// <summary>
    /// A later save relies on the library without changing this save's file: it added another face folder to the library
    /// this save made, or plays its faces from this save's file. A mixed save's undo leaves the library, any other is refused.
    /// </summary>
    private static void LaterUse(AnimationCommitService commits, string mod, string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        const string OtherFace = "chara/human/c0101/animation/f0002/nonresident/test_faces.pap";
        foreach (var mixed in new[] { false, true })
        {
            var root = Path.Combine(parent, mixed ? "Grown Mixed Faces" : "Grown Faces");
            var journal = Prepare(commits, mod, new(LibraryPath, NewBytes, Path.GetFileName(root), root, Marker, true, null, mixed));
            commits.WriteLibrary(journal, null);
            journal.State = "Activated";
            check(commits.CheckLibraryUndo(journal) == AnimationCommitService.LibraryUndo.Disable, "a library this save made and nothing else added to is disabled on undo");
            ModMetadata.AddDefaultFileMapping(root, OtherFace, "files/other.pap");
            if (mixed)
                check(commits.CheckLibraryUndo(journal) == AnimationCommitService.LibraryUndo.Leave,
                    "undo of a mixed save leaves on the library it made once a later save added another face folder");
            else
                reject(() => commits.CheckLibraryUndo(journal), "undo of a save whose library a later save added another face folder to is refused");
        }

        foreach (var mixed in new[] { false, true })
        {
            var root = Library(parent, mixed ? "Played Mixed Faces" : "Played Faces", withFile: true);
            var journal = Prepare(commits, mod, Existing(root, mixed: mixed));
            commits.WriteLibrary(journal, null);
            journal.State = "Activated";
            AnimationEditJournal Later(string state, int seconds) =>
                new() { Id = Guid.NewGuid(), State = state, CreatedUtc = journal.CreatedUtc.AddSeconds(seconds), ReusedFiles = [LibraryPath.ToUpperInvariant()] };
            check(AnimationEditService.LibraryInUse(journal, [journal, Later("Activated", 5)]) &&
                  !AnimationEditService.LibraryInUse(journal, [journal, Later("Undone", 5)]) &&
                  !AnimationEditService.LibraryInUse(journal, [journal, Later("Activated", -5)]),
                "a later save that isn't undone and plays its faces from the library file uses it");
            if (mixed)
                check(commits.CheckLibraryUndo(journal, inUse: true) == AnimationCommitService.LibraryUndo.Leave,
                    "undo of a mixed save leaves the library file a later save plays its faces from");
            else
                reject(() => commits.CheckLibraryUndo(journal, inUse: true), "undo of a library file a later save plays its faces from is refused");
            check(commits.CheckLibraryUndo(journal) == AnimationCommitService.LibraryUndo.Restore, "with no later save using it, the library file goes back");
        }
    }

    private static void Refused(AnimationCommitService commits, string mod, string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Library(parent, "Checked Faces", withFile: true);
        reject(() => Prepare(commits, mod, Existing(root, gamePath: "chara/human/c0101/animation/f0001/nonresident/other_faces.pap")),
            "a library game path whose pack isn't the library's is refused at prepare");
        reject(() => Prepare(commits, mod, Existing(root, gamePath: "chara/human/c0101/animation/f0001/resident/face.pap")),
            "a game path that isn't a library file is refused at prepare");
        reject(() => Prepare(commits, mod, new(LibraryPath, NewBytes, "Mod", mod, Marker, false, null)),
            "the save's own mod can't take its library file");
        reject(() => Prepare(commits, mod, new(LibraryPath, NewBytes, "Checked Faces", root, Marker, true, null)),
            "a new library over an existing folder is refused");

        var journal = Prepare(commits, mod, Existing(root));
        var meta = File.ReadAllText(Path.Combine(root, "meta.json"));
        File.WriteAllBytes(Path.Combine(root, "files", "faces.pap"), [8, 8]);
        reject(() => commits.WriteLibrary(journal, null), "a library file changed since the save was built refuses the commit");
        check(!File.Exists(journal.Library!.File.Target) && File.ReadAllText(Path.Combine(root, "meta.json")) == meta &&
              journal.Library.File.Backup == "" && File.ReadAllBytes(Path.Combine(root, "files", "faces.pap")).SequenceEqual(new byte[] { 8, 8 }),
            "and writes nothing before refusing");
    }

    /// <summary>An existing library and three race files: staged apart, written after the library's own file, all put back on undo.</summary>
    private static void RaceFilesCommitAndUndo(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent,
        Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Library(parent, "Race Faces", withFile: true);
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0801", "f0101"), RacePath("c1401", "f0001")];
        // The first race already has a file in the library, from an earlier save.
        MapFile(root, races[0], "files/elezen.pap", OldBytes);
        byte[][] bytes = [[1, 1], [2, 2], [3, 3]];
        var journal = Prepare(commits, mod, Existing(root), [.. races.Select((path, i) => RaceFile(root, path, bytes[i]))]);
        check(journal.RaceLibraries.Count == 3 &&
              journal.RaceLibraries.All(race => !race.Created && race.ModDirectory == "Race Faces" && File.Exists(race.File.Staged) && !File.Exists(race.File.Target)) &&
              journal.RaceLibraries.Select(race => race.File.Staged).Append(journal.Library!.File.Staged).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4 &&
              journal.RaceLibraries[0].File.RenamedFromRelativePath == "files/elezen.pap" && journal.RaceLibraries[1].File.RenamedFromRelativePath == null,
            "prepare stages each race file of the library beside its own file, each in a staged file of its own");
        check(store.Load().Single(j => j.Id == journal.Id).RaceLibraries.Select(race => race.File.GamePath).SequenceEqual(races),
            "the journal reads its race files back in their order");

        commits.WriteLibrary(journal, null);
        journal.State = "Activated";
        check(journal.RaceLibrariesWritten == 3 && Mapped(root).SequenceEqual([journal.Library!.File.RelativePath]) &&
              races.Select((path, i) => (path, i)).All(race => ModMetadata.AnimationMappedFiles(root, race.path) is [var only] &&
                  only == journal.RaceLibraries[race.i].File.RelativePath && File.ReadAllBytes(journal.RaceLibraries[race.i].File.Target).SequenceEqual(bytes[race.i])) &&
              !File.Exists(Path.Combine(root, "files", "elezen.pap")),
            "commit maps every race file with its bytes, after the library's own file");
        check(HistoryEntries.AnimationSaveOf(journal, "Mod", false, DateTimeOffset.UtcNow) is { Files.Count: 5 } save &&
              save.Files.Skip(2).Select(file => file.GamePath).SequenceEqual(races) && save.Files.Skip(1).All(file => file.ModName == "Test Faces"),
            "the save history lists the race files beside the library's own file");

        AnimationEditJournal Later(string reused) =>
            new() { Id = Guid.NewGuid(), State = "Activated", CreatedUtc = journal.CreatedUtc.AddSeconds(5), ReusedFiles = [reused] };
        check(AnimationEditService.LibraryInUse(journal, [journal, Later(races[2].ToUpperInvariant())]) &&
              !AnimationEditService.LibraryInUse(journal, [journal, Later(RacePath("c0301", "f0001"))]),
            "a later save that plays its faces from a race file uses the library");
        reject(() => commits.CheckLibraryUndo(journal, inUse: true), "undo of a race file a later save plays its faces from is refused");

        var step = commits.CheckLibraryUndo(journal, out var steps);
        var (disabled, reloaded) = Undo(commits, journal, step, steps);
        check(step == AnimationCommitService.LibraryUndo.Restore && steps.All(s => s == AnimationCommitService.LibraryUndo.Restore) &&
              disabled == 0 && reloaded == 1 && journal.RaceLibraries.All(race => !File.Exists(race.File.Target)) &&
              ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual(["files/elezen.pap"]) &&
              File.ReadAllBytes(Path.Combine(root, "files", "elezen.pap")).SequenceEqual(OldBytes) &&
              ModMetadata.AnimationMappedFiles(root, races[1]).Count == 0 && ModMetadata.AnimationMappedFiles(root, races[2]).Count == 0 &&
              Mapped(root).SequenceEqual(["files/faces.pap"]),
            "undo takes every race file out, puts the old mappings back, and reloads the library once");
        check(commits.CheckLibraryUndo(journal, out var again) == AnimationCommitService.LibraryUndo.Nothing &&
              again.All(s => s == AnimationCommitService.LibraryUndo.Nothing),
            "undoing again after a restart finds none of the files left");
    }

    /// <summary>The second race file's path is mapped since the save was built: the commit stops there and the rollback leaves nothing of it.</summary>
    private static void RaceFilesRollBack(AnimationCommitService commits, string mod, string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Library(parent, "Rolled Faces", withFile: true);
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0301", "f0001"), RacePath("c0401", "f0001")];
        var journal = Prepare(commits, mod, Existing(root), [.. races.Select(path => RaceFile(root, path, NewBytes))]);
        MapFile(root, races[1], "files/taken.pap", [4]);
        reject(() => commits.WriteLibrary(journal, null), "a race file whose game path the library maps since refuses the commit");
        check(journal.RaceLibrariesWritten == 0 && journal.RaceLibraries.All(race => !File.Exists(race.File.Target)) &&
              ModMetadata.AnimationMappedFiles(root, races[0]).Count == 0,
            "every race file is checked before any is written: a refusal leaves them all unwritten, and the count says so");

        journal.State = "RecoveryRequired";
        var step = commits.CheckLibraryUndo(journal, out var steps);
        Undo(commits, journal, step, steps);
        check(step == AnimationCommitService.LibraryUndo.Restore &&
              steps.All(s => s == AnimationCommitService.LibraryUndo.Nothing) &&
              Mapped(root).SequenceEqual(["files/faces.pap"]) && File.ReadAllBytes(Path.Combine(root, "files", "faces.pap")).SequenceEqual(OldBytes) &&
              !File.Exists(journal.Library!.File.Target) && journal.RaceLibraries.All(race => !File.Exists(race.File.Target)) &&
              ModMetadata.AnimationMappedFiles(root, races[0]).Count == 0 && ModMetadata.AnimationMappedFiles(root, races[2]).Count == 0 &&
              ModMetadata.AnimationMappedFiles(root, races[1]).SequenceEqual(["files/taken.pap"]),
            "the rollback leaves nothing of the save, and the path mapped since stays as it is");
    }

    /// <summary>
    /// A library that maps one file at several game paths: the library's own file and the first race file over one, the other two race
    /// files over another. Each gets a file of its own, every path maps its own bytes, and undo maps them all back to the shared files.
    /// </summary>
    private static void RaceFilesSharingOneFile(AnimationCommitService commits, string mod, string parent, Action<bool, string> check,
        Action<Action, string> reject)
    {
        var root = Library(parent, "Shared Faces", withFile: true);
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0301", "f0001"), RacePath("c0401", "f0001")];
        byte[] shared = [9, 9];
        ModMetadata.AddDefaultFileMapping(root, races[0], "files/faces.pap");
        MapFile(root, races[1], "files/shared.pap", shared);
        ModMetadata.AddDefaultFileMapping(root, races[2], "files/shared.pap");
        byte[][] bytes = [[1, 1], [2, 2], [3, 3]];
        var journal = Prepare(commits, mod, Existing(root), [.. races.Select((path, i) => RaceFile(root, path, bytes[i]))]);
        var files = journal.RaceLibraries.Select(race => race.File).Prepend(journal.Library!.File).ToList();
        check(files.Select(file => file.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4 &&
              journal.RaceLibraries[0].File.RenamedFromRelativePath == "files/faces.pap" &&
              journal.RaceLibraries[1].File.RenamedFromRelativePath == "files/shared.pap" && journal.RaceLibraries[2].File.RenamedFromRelativePath == "files/shared.pap",
            "race files over one mod file, or over the library file's own, each get a fresh file of their own");

        var twice = Prepare(commits, mod, Existing(root), [.. races.Take(2).Select(path => RaceFile(root, path, NewBytes))]);
        twice.RaceLibraries[1].File = twice.RaceLibraries[1].File with
        {
            Target = twice.RaceLibraries[0].File.Target, RelativePath = twice.RaceLibraries[0].File.RelativePath,
            RenamedFromRelativePath = "files/faces.pap", BeforeHash = twice.RaceLibraries[0].File.BeforeHash,
        };
        reject(() => commits.WriteLibrary(twice, null), "a journal with two library files at one target is refused before anything is written");

        commits.WriteLibrary(journal, null);
        journal.State = "Activated";
        check(Mapped(root).SequenceEqual([journal.Library.File.RelativePath]) && File.ReadAllBytes(journal.Library.File.Target).SequenceEqual(NewBytes) &&
              races.Select((path, i) => (path, i)).All(race => ModMetadata.AnimationMappedFiles(root, race.path) is [var only] &&
                  only == journal.RaceLibraries[race.i].File.RelativePath && File.ReadAllBytes(journal.RaceLibraries[race.i].File.Target).SequenceEqual(bytes[race.i])) &&
              !File.Exists(Path.Combine(root, "files", "faces.pap")) && !File.Exists(Path.Combine(root, "files", "shared.pap")),
            "every path maps its own bytes, and the shared files go once nothing maps them");

        var step = commits.CheckLibraryUndo(journal, out var steps);
        var (_, reloaded) = Undo(commits, journal, step, steps);
        check(step == AnimationCommitService.LibraryUndo.Restore && steps.All(s => s == AnimationCommitService.LibraryUndo.Restore) && reloaded == 1 &&
              Mapped(root).SequenceEqual(["files/faces.pap"]) && ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual(["files/faces.pap"]) &&
              ModMetadata.AnimationMappedFiles(root, races[1]).SequenceEqual(["files/shared.pap"]) &&
              ModMetadata.AnimationMappedFiles(root, races[2]).SequenceEqual(["files/shared.pap"]) &&
              File.ReadAllBytes(Path.Combine(root, "files", "faces.pap")).SequenceEqual(OldBytes) &&
              File.ReadAllBytes(Path.Combine(root, "files", "shared.pap")).SequenceEqual(shared) && files.All(file => !File.Exists(file.Target)),
            "undo maps every path back to the file it shared, with its bytes, and the save's files go");
    }

    /// <summary>
    /// An All races library save's race files with the same bytes: one file written and mapped at each of their game paths, the others a
    /// file of their own; undo puts every path back and takes the shared file out once nothing maps it, keeping it while another path does.
    /// </summary>
    private static void RaceFilesWithSameBytesShareOneFile(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent,
        Action<bool, string> check, Action<Action, string> reject)
    {
        check(AnimationCommitService.SameBytesWriters([[1, 1], [2, 2], [1, 1], [2, 2], [3]]).SequenceEqual([0, 1, 0, 1, 4]) &&
              AnimationCommitService.SameBytesWriters([[1], [1, 0], [1, 0, 0]]).SequenceEqual([0, 1, 2]) && AnimationCommitService.SameBytesWriters([]).Length == 0,
            "race files with the same bytes group under the first of them; different bytes stay apart");
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0301", "f0001"), RacePath("c0401", "f0001")];
        byte[][] bytes = [[1, 1], [1, 1], [2, 2]];
        foreach (var otherPath in new[] { false, true })
        {
            var root = Library(parent, otherPath ? "Same Kept Faces" : "Same Faces", withFile: true);
            // The second race had a file of its own from an earlier save.
            MapFile(root, races[1], "files/roe.pap", OldBytes);
            var journal = Prepare(commits, mod, Existing(root), [.. races.Select((path, i) => RaceFile(root, path, bytes[i]))], share: true);
            var written = journal.RaceLibraries;
            check(!written[0].SharedFile && written[1].SharedFile && !written[2].SharedFile && written[1].File.Target == written[0].File.Target &&
                  written[1].File.Staged == written[0].File.Staged && written[1].File.RenamedFromRelativePath == "files/roe.pap" &&
                  written[2].File.Target != written[0].File.Target && store.Load().Single(j => j.Id == journal.Id).RaceLibraries[1].SharedFile,
                "prepare: race files with the same bytes map one staged file, others stage their own, and the journal reads it back");
            if (!otherPath)
            {
                var unshared = Prepare(commits, mod, Existing(root), [.. races.Select((path, i) => RaceFile(root, path, bytes[i]))]);
                check(unshared.RaceLibraries.All(race => !race.SharedFile) &&
                      unshared.RaceLibraries.Select(race => race.File.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3,
                    "without sharing (lip sync on every race) each race file keeps a file of its own");
                var forged = Prepare(commits, mod, Existing(root), [.. races.Select((path, i) => RaceFile(root, path, bytes[i]))], share: true);
                forged.RaceLibraries[2].SharedFile = true;
                reject(() => commits.WriteLibrary(forged, null), "a shared race file that names no earlier race file's file is refused before anything is written");
            }

            commits.WriteLibrary(journal, null);
            journal.State = "Activated";
            check(ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual([written[0].File.RelativePath]) &&
                  ModMetadata.AnimationMappedFiles(root, races[1]).SequenceEqual([written[0].File.RelativePath]) &&
                  ModMetadata.AnimationMappedFiles(root, races[2]).SequenceEqual([written[2].File.RelativePath]) &&
                  File.ReadAllBytes(written[0].File.Target).SequenceEqual(bytes[0]) && File.ReadAllBytes(written[2].File.Target).SequenceEqual(bytes[2]) &&
                  !File.Exists(Path.Combine(root, "files", "roe.pap")) && Directory.GetFiles(root, "*.pap", SearchOption.AllDirectories).Length == 3,
                "commit writes one file for the same bytes, maps both game paths to it, and the old file nothing maps goes");
            check(HistoryEntries.AnimationSaveOf(journal, "Mod", false, DateTimeOffset.UtcNow) is { Files.Count: 5 } save &&
                  save.Files.Skip(2).Select(file => file.GamePath).SequenceEqual(races) && save.Files.Skip(1).All(file => file.ModName == "Test Faces"),
                "the save history lists every race path, the two sharing one file too");

            // Another game path of the library maps the shared file since: it stays when the save is undone.
            var other = RacePath("c0501", "f0001");
            if (otherPath)
                ModMetadata.AddDefaultFileMapping(root, other, written[0].File.RelativePath);
            var step = commits.CheckLibraryUndo(journal, out var steps);
            Undo(commits, journal, step, steps);
            check(step == AnimationCommitService.LibraryUndo.Restore && steps.All(s => s == AnimationCommitService.LibraryUndo.Restore) &&
                  ModMetadata.AnimationMappedFiles(root, races[0]).Count == 0 && ModMetadata.AnimationMappedFiles(root, races[1]).SequenceEqual(["files/roe.pap"]) &&
                  ModMetadata.AnimationMappedFiles(root, races[2]).Count == 0 && File.ReadAllBytes(Path.Combine(root, "files", "roe.pap")).SequenceEqual(OldBytes) &&
                  !File.Exists(written[2].File.Target) && Mapped(root).SequenceEqual(["files/faces.pap"]) &&
                  File.Exists(written[0].File.Target) == otherPath &&
                  (!otherPath || ModMetadata.AnimationMappedFiles(root, other).SequenceEqual([written[0].File.RelativePath])),
                otherPath ? "undo puts every path back and keeps the shared file another game path still maps"
                    : "undo puts every path back and takes the shared file out once");
        }
    }

    /// <summary>
    /// A stop part way through writing the race files, before the library maps them: the journal as saved then (all counted, each old
    /// file's backup) undoes it, taking the files written away and leaving the library's mappings and old files as they were.
    /// </summary>
    private static void RaceFilesStopBeforeMapping(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent,
        Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Library(parent, "Stopped Faces", withFile: true);
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0301", "f0001"), RacePath("c0401", "f0001")];
        MapFile(root, races[0], "files/midlander.pap", OldBytes);
        var journal = Prepare(commits, mod, Existing(root), [.. races.Select(path => RaceFile(root, path, NewBytes))]);
        // Something in the second file's way, which no check sees: its write fails after the first one's.
        var blocked = journal.RaceLibraries[1].File.Target;
        Directory.CreateDirectory(blocked);
        reject(() => commits.WriteLibrary(journal, null), "a race file that can't be written stops the commit before the library maps any");
        Directory.Delete(blocked);
        check(File.Exists(journal.RaceLibraries[0].File.Target) && ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual(["files/midlander.pap"]) &&
              ModMetadata.AnimationMappedFiles(root, races[2]).Count == 0,
            "the stop leaves the first race file written and nothing of the race files mapped");

        var saved = store.Load().Single(j => j.Id == journal.Id);
        saved.State = "RecoveryRequired";
        var step = commits.CheckLibraryUndo(saved, out var steps);
        Undo(commits, saved, step, steps);
        check(saved.RaceLibrariesWritten == 3 && saved.RaceLibraries[0].File.Backup.Length > 0 &&
              steps is [AnimationCommitService.LibraryUndo.Restore, AnimationCommitService.LibraryUndo.Nothing, AnimationCommitService.LibraryUndo.Nothing] &&
              journal.RaceLibraries.All(race => !File.Exists(race.File.Target)) &&
              ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual(["files/midlander.pap"]) &&
              File.ReadAllBytes(Path.Combine(root, "files", "midlander.pap")).SequenceEqual(OldBytes) &&
              ModMetadata.AnimationMappedFiles(root, races[1]).Count == 0 && ModMetadata.AnimationMappedFiles(root, races[2]).Count == 0 &&
              Mapped(root).SequenceEqual(["files/faces.pap"]),
            "the journal as saved before the stop undoes it: the written file goes, the old files and mappings stay as they were");
    }

    /// <summary>
    /// A library the save makes, with two race files: undo disables it, as the race files are the save's own and no later save's growth.
    /// A later change to a race file leaves a mixed save's library on and refuses any other save's undo.
    /// </summary>
    private static void CreatedLibraryWithRaceFilesDisablesOnUndo(AnimationCommitService commits, string mod, string parent,
        Action<bool, string> check, Action<Action, string> reject)
    {
        foreach (var mixed in new[] { false, true })
        {
            var root = Path.Combine(parent, mixed ? "Made Mixed Race Faces" : "Made Race Faces");
            var name = Path.GetFileName(root);
            string[] races = [RacePath("c0201", "f0001"), RacePath("c1801", "f0101")];
            var journal = Prepare(commits, mod, new(LibraryPath, NewBytes, name, root, Marker, true, null, mixed),
                [.. races.Select(path => new AnimationCommitService.LibraryFile(path, [7], name, root, Marker, true, null, mixed))]);
            check(!Directory.Exists(root) && journal.Library is { Created: true } && journal.RaceLibraries.Count == 2 &&
                  journal.RaceLibraries.All(race => !race.Created && race.Mixed == mixed),
                "a library the save makes stages its race files as files of that library, without making its folder");
            commits.WriteLibrary(journal, null);
            journal.State = "Activated";
            check(FaceLibraryMod.TryRead(root, out _) && journal.RaceLibraries.All(race =>
                      ModMetadata.AnimationMappedFiles(root, race.File.GamePath).SequenceEqual([race.File.RelativePath]) && File.Exists(race.File.Target)),
                "the race files go into the library the save made, after its own file");

            var step = commits.CheckLibraryUndo(journal, out var steps);
            var (disabled, reloaded) = Undo(commits, journal, step, steps);
            check(step == AnimationCommitService.LibraryUndo.Disable && disabled == 1 && reloaded == 0 &&
                  journal.RaceLibraries.All(race => File.Exists(race.File.Target)),
                $"undo of a library the save made with race files disables it, not {(mixed ? "Leave" : "a refusal")}, and deletes nothing");

            // As a later save does: its own file for the first race, mapped in place of this one's.
            var first = journal.RaceLibraries[0].File;
            var later = AnimationFileRename.NextRelativePath(first.RelativePath);
            File.WriteAllBytes(Path.Combine(root, later), [8]);
            ModMetadata.RenameAnimationFileMapping(root, first.GamePath, first.RelativePath, later);
            File.Delete(first.Target);
            if (mixed)
                check(commits.CheckLibraryUndo(journal) == AnimationCommitService.LibraryUndo.Leave,
                    "undo of a mixed save leaves on the library it made once a later save changed one of its race files");
            else
                reject(() => commits.CheckLibraryUndo(journal), "undo of a save whose library a later save changed a race file of is refused");
        }
    }

    private static void RaceFilesRefused(AnimationCommitService commits, string mod, string parent, Action<Action, string> reject)
    {
        var root = Library(parent, "Refused Race Faces", withFile: true);
        var other = Library(parent, "Other Race Faces", withFile: true);
        var race = RacePath("c0201", "f0001");
        reject(() => Prepare(commits, mod, null, [RaceFile(root, race, NewBytes)]), "race files without the library's own file are refused");
        reject(() => Prepare(commits, mod, Existing(root), [RaceFile(other, race, NewBytes)]), "a race file in another library is refused");
        reject(() => Prepare(commits, mod, Existing(root), [RaceFile(root, LibraryPath, NewBytes)]), "a race file at the library file's own path is refused");
        reject(() => Prepare(commits, mod, Existing(root), [RaceFile(root, race, NewBytes), RaceFile(root, race.ToUpperInvariant(), NewBytes)]),
            "two race files at one game path are refused");
    }

    /// <summary>Gate 5: one save can add a few hundred library mappings; staging, writing and undoing 150 stay quick.</summary>
    private static void ManyRaceFilesStageQuickly(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Many Faces", withFile: true);
        var files = Enumerable.Range(0, 150).Select(i => RaceFile(root, RacePath($"c{i % 15 + 1:D2}01", $"f{i / 15 + 101:D4}"), NewBytes)).ToArray();
        var watch = Stopwatch.StartNew();
        var journal = Prepare(commits, mod, Existing(root), files);
        watch.Stop();
        check(journal.RaceLibraries.Count == 150 && journal.RaceLibraries.All(race => File.Exists(race.File.Staged)) && watch.Elapsed < TimeSpan.FromSeconds(45),
            $"staging 150 race files takes under 45 s ({watch.ElapsedMilliseconds} ms)");

        watch.Restart();
        commits.WriteLibrary(journal, null);
        journal.State = "Activated";
        var step = commits.CheckLibraryUndo(journal, out var steps);
        Undo(commits, journal, step, steps);
        watch.Stop();
        // Bound by the disk's flushes, so timed but not gated.
        check(step == AnimationCommitService.LibraryUndo.Restore && steps.Length == 150 && Mapped(root).SequenceEqual(["files/faces.pap"]) &&
              files.All(file => ModMetadata.AnimationMappedFiles(root, file.GamePath).Count == 0),
            $"150 race files are written and undone ({watch.ElapsedMilliseconds} ms)");
    }

    /// <summary>A later save changed one race file of an existing library: the whole undo is refused, and nothing of the save moves.</summary>
    private static void RaceFileChangedRefusesUndo(AnimationCommitService commits, string mod, string parent, Action<bool, string> check,
        Action<Action, string> reject)
    {
        var root = Library(parent, "Changed Race Faces", withFile: true);
        string[] races = [RacePath("c0201", "f0001"), RacePath("c0301", "f0001")];
        var journal = Prepare(commits, mod, Existing(root), [.. races.Select(path => RaceFile(root, path, NewBytes))]);
        commits.WriteLibrary(journal, null);
        journal.State = "Activated";
        // As a later save does: its own file for the second race, mapped in place of this one's.
        var second = journal.RaceLibraries[1].File;
        var later = AnimationFileRename.NextRelativePath(second.RelativePath);
        File.WriteAllBytes(Path.Combine(root, later), [8]);
        ModMetadata.RenameAnimationFileMapping(root, second.GamePath, second.RelativePath, later);
        File.Delete(second.Target);
        reject(() => commits.CheckLibraryUndo(journal, out _), "undo of a save whose race file a later save changed is refused as a whole");
        check(Mapped(root).SequenceEqual([journal.Library!.File.RelativePath]) && File.Exists(journal.Library.File.Target) &&
              ModMetadata.AnimationMappedFiles(root, races[0]).SequenceEqual([journal.RaceLibraries[0].File.RelativePath]) &&
              File.Exists(journal.RaceLibraries[0].File.Target) && ModMetadata.AnimationMappedFiles(root, races[1]).SequenceEqual([later]),
            "a refused undo leaves the library's own file, the other race files and the later save's file as they are");
    }
}
