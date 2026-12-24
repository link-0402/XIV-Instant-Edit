using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// A save that writes sound and effect files into a library mod the user registered: staged and journaled beside the
/// save's files, written and mapped in the library's default data, removed only by a failed commit's rollback and kept
/// by Undo last save. Runs the commit service's staging and library steps on temporary mod folders; the Penumbra side
/// (checking the mod's folder, reloading) is checked in game.
/// </summary>
internal static class TimelineLibraryCommitFixture
{
    private const string Pap = "chara/human/c0101/animation/a0001/bt_common/emote/laugh.pap";
    private const string Wood = "sound/foot/se/step_wood.scd";
    private const string Step = "sound/foot/se/step_gravel.scd";
    private const string Tex = "vfx/sparkles/tex.atex";
    private const string Name = "Footstep Sounds";
    private static readonly byte[] StepBytes = [1, 2, 3, 4];
    private static readonly byte[] TexBytes = [4, 4, 4];

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditTimelineLibraryCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            var config = Path.Combine(parent, "Config");
            var store = new AnimationJournalStore(config);
            var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), store);
            var mod = Path.Combine(parent, "Mod");
            Directory.CreateDirectory(Path.Combine(mod, "files"));
            File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);

            StagesAndWrites(commits, store, mod, parent, check);
            RefusesOldFormat(commits, mod, parent, check);
            RefusesPathMappedSince(commits, mod, parent, check);
            SkipsIdenticalDependency(commits, mod, parent, check);
            RefusesDifferentDependency(commits, mod, parent, check);
            RollbackRemovesLibraryFiles(commits, mod, parent, check);
            UndoKeepsLibraryFiles(commits, store, mod, parent, check);
            RollbackLeavesEditedFile(commits, mod, parent, check);
            KeptOnlyOnceActivated(commits, mod, parent, check);
            RollbackLeavesFileItDidNotWrite(commits, mod, parent, check);
            RejectsUnsafeEntry(commits, mod, parent, check);
            CommitNamesLibrary(commits, store, mod, parent, check);
            LibrarySaveRefusesFiles(commits, mod, parent, check);
            OverwritesLibrarySound(commits, store, mod, parent, check);
            SavedModAsLibrary(store, config, commits, mod, parent, check);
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

    private static AnimationEditJournal Prepare(AnimationCommitService commits, string mod, params (TimelineLibraryFile File, string ModRoot)[] files)
    {
        var (request, manifest) = Save(mod);
        // A readable clip without sounds or effects: once the mod has a meta.json, the save looks for its silent twin.
        return commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Pap, SilentTwinCommitFixture.Quiet(30)), CancellationToken.None,
            libraryFiles: files).GetAwaiter().GetResult();
    }

    /// <summary>A library mod in <paramref name="parent"/> whose default data maps the wooden step to step_wood.scd.</summary>
    private static string Library(string parent, string folder, int fileVersion = 4)
    {
        var root = Path.Combine(parent, folder);
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "step_wood.scd"), [7, 7]);
        var meta = ModMetadata.CreateV4ModMetadata(Name, "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Wood] = "step_wood.scd" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["FileVersion"] = fileVersion;
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        return root;
    }

    private static (TimelineLibraryFile, string) In(string root, string gamePath, byte[] bytes, bool main = true) =>
        (new TimelineLibraryFile(Path.GetFileName(root), Name, gamePath, bytes, main), root);

    private static string? Refusal(Action action)
    {
        try { action(); return null; }
        catch (Exception e) when (e is IOException or InvalidDataException) { return e.Message; }
    }

    /// <summary>Every file under <paramref name="root"/> with its bytes, to show nothing changed.</summary>
    private static string Snapshot(string root) => string.Join("|", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(path => path, StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(root, path) + "=" + Convert.ToHexString(File.ReadAllBytes(path))));

    private static bool Untouched(string root) => ModMetadata.AnimationMappedFiles(root, Wood).SequenceEqual(["step_wood.scd"]) &&
        File.ReadAllBytes(Path.Combine(root, "step_wood.scd")).SequenceEqual(new byte[] { 7, 7 });

    private static void StagesAndWrites(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Footstep Sounds");
        var journal = Prepare(commits, mod, In(root, Step, StepBytes));
        var target = Path.GetFullPath(Path.Combine(root, Step));
        var file = journal.LibraryFiles.SingleOrDefault();
        check(journal.LibraryFiles.Count == 1 && journal.Files.Count == 1 && file is { RelativePath: Step, ModDirectory: "Footstep Sounds", BeforeHash: "" } &&
              string.Equals(file.Target, target, StringComparison.OrdinalIgnoreCase) && File.Exists(file.Staged) && !File.Exists(target),
            "a library file is staged for its game path inside the library, beside the save's own files");
        check(store.Load().Single(j => j.Id == journal.Id) is { LibraryFiles.Count: 1, LibraryFilesKept: false },
            "the journal reads its library files back");
        // A record whose folder moved with the cache still names the folder it was written in (Backup: the copy of a sound written over).
        var old = Path.Combine(parent, "Old cache");
        journal.LibraryFiles[0] = file! with { Staged = Path.Combine(old, Path.GetFileName(file.Staged)), Backup = Path.Combine(old, "library-0.before") };
        store.Save(journal);
        check(store.Load().Single(j => j.Id == journal.Id).LibraryFiles is [{ } moved] && moved.Staged == file.Staged &&
              moved.Backup == Path.Combine(store.DirectoryFor(journal.Id), "library-0.before"),
            "a record moved with the cache finds its library files' copies in its own folder");
        journal.LibraryFiles[0] = file;
        store.Save(journal);

        commits.WriteLibraryFiles(journal);
        check(File.ReadAllBytes(target).SequenceEqual(StepBytes) && ModMetadata.ModMapsGamePath(root, Step) &&
              ModMetadata.AnimationMappedFiles(root, Step).SequenceEqual([Step]) && Untouched(root),
            "commit writes the library file and maps it in the library's default data, leaving its other files as they were");
    }

    private static void RefusesOldFormat(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Old Footsteps", fileVersion: 3);
        var before = Snapshot(root);
        var message = Refusal(() => Prepare(commits, mod, In(root, Step, StepBytes)));
        check(message != null && Snapshot(root) == before,
            $"a library in an older meta.json format is refused and left as it is ({message})");
    }

    private static void RefusesPathMappedSince(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Mapped Footsteps");
        File.WriteAllBytes(Path.Combine(root, "other.scd"), [8]);
        ModMetadata.AddDefaultFileMapping(root, Step, "other.scd");
        var before = Snapshot(root);
        var message = Refusal(() => Prepare(commits, mod, In(root, Step, StepBytes)));
        check(message != null && Snapshot(root) == before, $"a game path the library maps to another file is refused ({message})");

        var unmapped = Library(parent, "Loose Footsteps");
        Directory.CreateDirectory(Path.Combine(unmapped, "sound", "foot", "se"));
        File.WriteAllBytes(Path.Combine(unmapped, Step), [8]);
        before = Snapshot(unmapped);
        message = Refusal(() => Prepare(commits, mod, In(unmapped, Step, StepBytes)));
        check(message != null && Snapshot(unmapped) == before, $"a file already at the target, even unmapped, is refused ({message})");

        var later = Library(parent, "Later Footsteps");
        var journal = Prepare(commits, mod, In(later, Step, StepBytes));
        File.WriteAllBytes(Path.Combine(later, "other.scd"), [8]);
        ModMetadata.AddDefaultFileMapping(later, Step, "other.scd");
        before = Snapshot(later);
        message = Refusal(() => commits.WriteLibraryFiles(journal));
        check(message != null && Snapshot(later) == before && journal.LibraryFilesWritten == 0,
            $"a game path the library mapped since prepare refuses the commit before anything is written ({message})");
    }

    private static void SkipsIdenticalDependency(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Shared Footsteps");
        Directory.CreateDirectory(Path.Combine(root, "vfx", "sparkles"));
        File.WriteAllBytes(Path.Combine(root, "shared.atex"), TexBytes);
        ModMetadata.AddDefaultFileMapping(root, Tex, "shared.atex");
        var journal = Prepare(commits, mod, In(root, Step, StepBytes), In(root, Tex, TexBytes, main: false));
        check(journal.LibraryFiles.Count == 1 && journal.LibraryFiles[0].GamePath == Step,
            "a dependency the library already has with the same bytes isn't staged again");
        commits.WriteLibraryFiles(journal);
        check(ModMetadata.AnimationMappedFiles(root, Tex).SequenceEqual(["shared.atex"]) && !File.Exists(Path.Combine(root, Tex)),
            "and the library keeps its own mapping for it");

        var twice = Library(parent, "Twice Footsteps");
        journal = Prepare(commits, mod, In(twice, Tex, TexBytes, main: false), In(twice, Tex, TexBytes, main: false));
        check(journal.LibraryFiles.Count == 1, "a dependency two effects share is staged once");
    }

    private static void RefusesDifferentDependency(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Other Footsteps");
        File.WriteAllBytes(Path.Combine(root, "shared.atex"), [5]);
        ModMetadata.AddDefaultFileMapping(root, Tex, "shared.atex");
        var before = Snapshot(root);
        var message = Refusal(() => Prepare(commits, mod, In(root, Tex, TexBytes, main: false)));
        check(message != null && Snapshot(root) == before, $"a dependency the library has with other bytes is refused ({message})");

        var escaping = Library(parent, "Escaping Footsteps");
        ModMetadata.AddDefaultFileMapping(escaping, Tex, "../Mod/files/laugh.pap");
        before = Snapshot(escaping);
        message = Refusal(() => Prepare(commits, mod, In(escaping, Tex, [9], main: false)));
        check(message != null && Snapshot(escaping) == before, $"a mapping that leaves the library is never read as the same file ({message})");

        var twice = Library(parent, "Clashing Footsteps");
        before = Snapshot(twice);
        message = Refusal(() => Prepare(commits, mod, In(twice, Tex, TexBytes, main: false), In(twice, Tex, [5], main: false)));
        check(message != null && Snapshot(twice) == before, $"two different files for one dependency are refused ({message})");

        // A loose file at a dependency's path, at prepare or since, is never written over.
        var loose = Library(parent, "Loose Dependency Footsteps");
        Directory.CreateDirectory(Path.Combine(loose, "vfx", "sparkles"));
        File.WriteAllBytes(Path.Combine(loose, Tex), [5]);
        before = Snapshot(loose);
        message = Refusal(() => Prepare(commits, mod, In(loose, Tex, TexBytes, main: false)));
        check(message != null && Snapshot(loose) == before, $"a loose file at a dependency's path is refused ({message})");
        var later = Library(parent, "Later Dependency Footsteps");
        var journal = Prepare(commits, mod, In(later, Step, StepBytes), In(later, Tex, TexBytes, main: false));
        Directory.CreateDirectory(Path.Combine(later, "vfx", "sparkles"));
        File.WriteAllBytes(Path.Combine(later, Tex), [5]);
        before = Snapshot(later);
        message = Refusal(() => commits.WriteLibraryFiles(journal));
        check(message != null && Snapshot(later) == before && journal.LibraryFilesWritten == 0, $"a dependency's path taken since prepare is refused at commit ({message})");
    }

    private static AnimationEditJournal Written(AnimationCommitService commits, string mod, string root)
    {
        var journal = Prepare(commits, mod, In(root, Step, StepBytes));
        commits.WriteLibraryFiles(journal);
        return journal;
    }

    private static void RollbackRemovesLibraryFiles(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Rolled Footsteps");
        var journal = Written(commits, mod, root);
        commits.RollbackLibraryFiles(journal);
        check(!File.Exists(Path.Combine(root, Step)) && !ModMetadata.ModMapsGamePath(root, Step) && Untouched(root),
            "a failed commit's rollback removes the library file and its mapping, and nothing else");
        check(!Directory.Exists(Path.Combine(root, "sound")) && Directory.Exists(root), "and the folders the commit made for it, never the library's own");
        commits.RollbackLibraryFiles(journal);
        check(Untouched(root), "rolling back again changes nothing");

        // A folder the library had before stays, also when the rollback leaves it empty.
        var had = Library(parent, "Foldered Footsteps");
        Directory.CreateDirectory(Path.Combine(had, "sound", "foot"));
        journal = Written(commits, mod, had);
        commits.RollbackLibraryFiles(journal);
        check(Directory.Exists(Path.Combine(had, "sound", "foot")) && !Directory.Exists(Path.Combine(had, "sound", "foot", "se")),
            "a rollback removes only the folders the commit made");

        // A folder the commit made that holds something else since stays.
        var shared = Library(parent, "Shared Folder Footsteps");
        journal = Written(commits, mod, shared);
        File.WriteAllBytes(Path.Combine(shared, "sound", "foot", "se", "later.scd"), [2]);
        commits.RollbackLibraryFiles(journal);
        check(File.Exists(Path.Combine(shared, "sound", "foot", "se", "later.scd")), "a folder that holds a file put there since stays");

        var tampered = Written(commits, mod, Library(parent, "Tampered Footsteps"));
        tampered.LibraryFolders.Add(parent);
        check(Refusal(() => commits.RollbackLibraryFiles(tampered)) != null && Directory.Exists(parent) &&
              File.Exists(tampered.LibraryFiles[0].Target), "a recorded folder outside a library is refused before anything is removed");

        // An entry the commit never got to vouches for no folder: its root was never checked against Penumbra.
        var faked = Written(commits, mod, Library(parent, "Faked Footsteps"));
        var fakeRoot = Path.Combine(parent, "Fake Root");
        var empty = Path.Combine(fakeRoot, "empty");
        Directory.CreateDirectory(empty);
        faked.LibraryFiles.Add(faked.LibraryFiles[0] with { ModDirectory = "Fake Root", ModRoot = fakeRoot, Target = Path.Combine(fakeRoot, Step) });
        faked.LibraryFolders.Add(empty);
        var refusal = Refusal(() => commits.RollbackLibraryFiles(faked));
        check(refusal != null && Directory.Exists(empty) && File.Exists(faked.LibraryFiles[0].Target),
            $"a folder under the root of an unwritten entry is kept, and nothing is removed ({refusal})");
    }

    /// <summary>A refusal at commit names the library as prepare does; a journal from before names its folder.</summary>
    private static void CommitNamesLibrary(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Named Footsteps");
        var journal = Prepare(commits, mod, In(root, Step, StepBytes));
        File.WriteAllBytes(Path.Combine(root, "other.scd"), [8]);
        ModMetadata.AddDefaultFileMapping(root, Step, "other.scd");
        var read = store.Load().Single(j => j.Id == journal.Id);
        var message = Refusal(() => commits.WriteLibraryFiles(read));
        check(message?.Contains(Name, StringComparison.Ordinal) == true, $"a commit's refusal names the library, also after a restart ({message})");
        read.LibraryNames.Clear();
        message = Refusal(() => commits.WriteLibraryFiles(read));
        check(message?.Contains("Named Footsteps", StringComparison.Ordinal) == true, $"a journal without names names the library's folder ({message})");
    }

    /// <summary>
    /// A new mod or new option save rewrites its mod's meta.json, so that mod can't take library files in the same save;
    /// an in-place save into a library mod can. Runs last: it gives the saved mod a meta.json.
    /// </summary>
    private static void SavedModAsLibrary(AnimationJournalStore store, string config, AnimationCommitService commits, string mod, string parent,
        Action<bool, string> check)
    {
        var root = Library(parent, "Copy Footsteps");
        var copies = new AnimationCommitService(null!, null!, new ModelBackupStore(config), store,
            copyTarget: _ => Task.FromResult(("COPY FOOTSTEPS", root)));
        var (save, manifest) = Save(mod);
        var request = save with { Destination = AnimationDestination.NewMod, ModName = "COPY FOOTSTEPS" };
        var before = Snapshot(root);
        var message = Refusal(() => copies.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            libraryFiles: [In(root, Step, StepBytes)]).GetAwaiter().GetResult());
        check(message != null && Snapshot(root) == before,
            $"a library that is the mod a new mod or new option save writes is refused, whatever the folder name's case ({message})");
        var beside = Library(parent, "Beside Footsteps");
        check(copies.PrepareAsync(request with { Id = Guid.NewGuid() }, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            libraryFiles: [In(beside, Step, StepBytes)]).GetAwaiter().GetResult().LibraryFiles.Count == 1, "another library takes that save's file");

        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Pap] = "files/laugh.pap" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        File.WriteAllText(Path.Combine(mod, "meta.json"), meta.ToJsonString());
        var journal = Prepare(commits, mod, In(mod, Step, StepBytes));
        check(journal.LibraryFiles is [{ ModDirectory: "Mod" }], "an in-place save may add library files to the mod it edits");
    }

    /// <summary>
    /// A sound edited on a library's file, answered Everywhere: written over at the file the library maps, its mapping as it was;
    /// a failed commit puts the old bytes back, Undo last save keeps the new ones. A file changed since the edit is refused.
    /// </summary>
    private static void OverwritesLibrarySound(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        byte[] louder = [5, 5, 5];
        var old = AnimationPap.Hash([7, 7]);
        (TimelineLibraryFile, string) Over(string root, string? replaces = null) =>
            (new TimelineLibraryFile(Path.GetFileName(root), Name, Wood, louder, true, replaces ?? old), root);
        string Wooden(string root) => Path.Combine(root, "step_wood.scd");

        var root = Library(parent, "Louder Footsteps");
        var journal = Prepare(commits, mod, Over(root));
        var entry = journal.LibraryFiles.SingleOrDefault();
        check(entry is { RelativePath: "step_wood.scd" } && entry.BeforeHash == old && File.Exists(entry.Backup) &&
              File.ReadAllBytes(entry.Backup).SequenceEqual(new byte[] { 7, 7 }) && Untouched(root),
            "overwrite: staged at the file the library maps, its old bytes kept beside the journal, the library untouched");
        var read = store.Load().Single(j => j.Id == journal.Id);
        commits.WriteLibraryFiles(read);
        check(File.ReadAllBytes(Wooden(root)).SequenceEqual(louder) && ModMetadata.AnimationMappedFiles(root, Wood).SequenceEqual(["step_wood.scd"]) &&
              !File.Exists(Path.Combine(root, Wood)) && !Directory.Exists(Path.Combine(root, "sound")),
            "overwrite: commit writes the new bytes over the file, also after a restart, and maps nothing new");
        commits.RollbackLibraryFiles(read);
        check(Untouched(root), "overwrite: a failed commit's rollback puts the old bytes back");

        var kept = Library(parent, "Kept Louder Footsteps");
        journal = Prepare(commits, mod, Over(kept));
        commits.WriteLibraryFiles(journal);
        journal.LibraryFilesKept = true;
        commits.RollbackLibraryFiles(journal);
        check(File.ReadAllBytes(Wooden(kept)).SequenceEqual(louder), "overwrite: once activated, Undo last save keeps the new sound");

        var stale = Library(parent, "Stale Footsteps");
        var before = Snapshot(stale);
        var message = Refusal(() => Prepare(commits, mod, Over(stale, AnimationPap.Hash([1]))));
        check(message != null && Snapshot(stale) == before, $"overwrite: a file other than the one the edit was made on is refused ({message})");

        var later = Library(parent, "Later Louder Footsteps");
        journal = Prepare(commits, mod, Over(later));
        File.WriteAllBytes(Wooden(later), [8]);
        message = Refusal(() => commits.WriteLibraryFiles(journal));
        check(message != null && File.ReadAllBytes(Wooden(later)).SequenceEqual(new byte[] { 8 }) && journal.LibraryFilesWritten == 0,
            $"overwrite: a file changed since prepare refuses the commit before anything is written ({message})");

        var remapped = Library(parent, "Remapped Footsteps");
        journal = Prepare(commits, mod, Over(remapped));
        File.WriteAllBytes(Path.Combine(remapped, "other.scd"), [7, 7]);
        var meta = ModMetadata.CreateV4ModMetadata(Name, "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Wood] = "other.scd" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        File.WriteAllText(Path.Combine(remapped, "meta.json"), meta.ToJsonString());
        message = Refusal(() => commits.WriteLibraryFiles(journal));
        check(message != null && File.ReadAllBytes(Wooden(remapped)).SequenceEqual(new byte[] { 7, 7 }),
            $"overwrite: a game path the library maps elsewhere since prepare is refused ({message})");

        var edited = Library(parent, "Edited Louder Footsteps");
        journal = Prepare(commits, mod, Over(edited));
        commits.WriteLibraryFiles(journal);
        File.WriteAllBytes(Wooden(edited), [6]);
        commits.RollbackLibraryFiles(journal);
        check(File.ReadAllBytes(Wooden(edited)).SequenceEqual(new byte[] { 6 }), "overwrite: a rollback leaves a file changed since the write");

        var tampered = Library(parent, "Tampered Louder Footsteps");
        journal = Prepare(commits, mod, Over(tampered));
        commits.WriteLibraryFiles(journal);
        var outside = Path.Combine(parent, "outside-before.scd");
        File.WriteAllBytes(outside, [7, 7]);
        journal.LibraryFiles[0] = journal.LibraryFiles[0] with { Backup = outside };
        message = Refusal(() => commits.RollbackLibraryFiles(journal));
        check(message != null && File.ReadAllBytes(Wooden(tampered)).SequenceEqual(louder),
            $"overwrite: a kept copy outside the job's folder is refused and nothing is written ({message})");
    }

    /// <summary>A face library save writes nothing else, so it takes no sound or effect library files.</summary>
    private static void LibrarySaveRefusesFiles(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Face Save Footsteps");
        var (save, manifest) = Save(mod);
        var request = save with { Destination = AnimationDestination.Library, Operation = AnimationOperation.CopyFaces, Timeline = null };
        var faces = new AnimationCommitService.LibraryFile("chara/human/c0101/animation/f0001/nonresident/test_faces.pap", [6], "Test Faces",
            Path.Combine(parent, "Test Faces"), new FaceLibraryMarker(FaceLibraryMod.Version, "Test Faces", "test_faces"), true, null);
        var message = Refusal(() => commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            library: faces, libraryFiles: [In(root, Step, StepBytes)]).GetAwaiter().GetResult());
        check(message != null && !Directory.Exists(Path.Combine(root, "sound")) &&
              Refusal(() => commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None, library: faces).GetAwaiter().GetResult()) == null,
            $"a face library save is refused with sound library files, and only with them ({message})");
    }

    private static void UndoKeepsLibraryFiles(AnimationCommitService commits, AnimationJournalStore store, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Kept Footsteps");
        var journal = Written(commits, mod, root);
        journal.State = "Activated";
        journal.LibraryFilesKept = true;
        store.Save(journal);
        // As after a restart: the undo works on the journal read back from disk.
        commits.RollbackLibraryFiles(store.Load().Single(j => j.Id == journal.Id));
        check(File.ReadAllBytes(Path.Combine(root, Step)).SequenceEqual(StepBytes) && ModMetadata.ModMapsGamePath(root, Step),
            "once the save is activated its library files stay, also on Undo last save");
    }

    private static void RollbackLeavesEditedFile(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Edited Footsteps");
        var journal = Written(commits, mod, root);
        File.WriteAllBytes(Path.Combine(root, Step), [6, 6]);
        commits.RollbackLibraryFiles(journal);
        check(File.ReadAllBytes(Path.Combine(root, Step)).SequenceEqual(new byte[] { 6, 6 }) && ModMetadata.ModMapsGamePath(root, Step),
            "a library file changed since the write stays, with its mapping");
    }

    private static void KeptOnlyOnceActivated(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Committed Footsteps");
        var journal = Written(commits, mod, root);
        journal.State = "Committed";
        commits.RollbackLibraryFiles(journal);
        check(!journal.LibraryFilesKept && !File.Exists(Path.Combine(root, Step)) && !ModMetadata.ModMapsGamePath(root, Step),
            "a commit whose activation failed still removes its library files");
    }

    private static void RollbackLeavesFileItDidNotWrite(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Raced Footsteps");
        var journal = Prepare(commits, mod, In(root, Step, StepBytes));
        // Another operation adds the same bytes at the same path after prepare.
        Directory.CreateDirectory(Path.Combine(root, "sound", "foot", "se"));
        File.WriteAllBytes(Path.Combine(root, Step), StepBytes);
        ModMetadata.AddDefaultFileMapping(root, Step, Step);
        var refused = Refusal(() => commits.WriteLibraryFiles(journal)) != null;
        commits.RollbackLibraryFiles(journal);
        check(refused && File.Exists(Path.Combine(root, Step)) && ModMetadata.ModMapsGamePath(root, Step),
            "a rollback never removes a library file the save didn't write");
    }

    private static void RejectsUnsafeEntry(AnimationCommitService commits, string mod, string parent, Action<bool, string> check)
    {
        var root = Library(parent, "Unsafe Footsteps");
        foreach (var (file, why) in new[]
                 {
                     (In(root, "../x.scd", StepBytes), "a game path leaving the library"),
                     (In(root, "sound/x.exe", StepBytes), "a file kind a library doesn't take"),
                     (In(root, "chara/weapon/w0001/obj/body/b9001/model/w0001b9001.mdl", StepBytes), "a prop model"),
                     ((new TimelineLibraryFile("a/b", Name, Step, StepBytes, true), root), "an unsafe mod folder name"),
                 })
        {
            var before = Snapshot(root);
            var message = Refusal(() => Prepare(commits, mod, file));
            check(message != null && Snapshot(root) == before, $"prepare refuses {why} ({message})");
        }

        var second = "sound/foot/se/step_sand.scd";
        var journal = Prepare(commits, mod, In(root, Step, StepBytes), In(root, second, [3]));
        commits.WriteLibraryFiles(journal);
        var outside = Path.Combine(parent, "outside.scd");
        File.WriteAllBytes(outside, [3]);
        foreach (var (entry, why) in new[]
                 {
                     (journal.LibraryFiles[1] with { Target = outside }, "a target outside its library"),
                     (journal.LibraryFiles[1] with { RelativePath = "../outside.scd", Target = outside }, "a relative path leaving its library"),
                     (journal.LibraryFiles[1] with { RelativePath = "sound/foot/se/other.scd", Target = Path.GetFullPath(Path.Combine(root, "sound/foot/se/other.scd")) },
                         "a relative path that isn't its game path"),
                 })
        {
            var tampered = journal.LibraryFiles.ToList();
            tampered[1] = entry;
            var copy = new AnimationEditJournal { Id = journal.Id, Request = journal.Request, State = "RecoveryRequired", LibraryFiles = tampered,
                LibraryFilesWritten = journal.LibraryFilesWritten };
            var message = Refusal(() => commits.RollbackLibraryFiles(copy));
            check(message != null && File.Exists(outside) && File.Exists(Path.Combine(root, Step)) && File.Exists(Path.Combine(root, second)) &&
                  ModMetadata.ModMapsGamePath(root, Step), $"rollback refuses {why} and deletes nothing ({message})");
        }
    }
}
