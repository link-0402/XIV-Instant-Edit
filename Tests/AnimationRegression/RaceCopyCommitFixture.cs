using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// An All races save's files: staged, journaled, written and undone on a temporary mod. Runs the commit service's staging and
/// its rename and added-file steps; the Penumbra side (resolving, reloading) is checked in game.
/// </summary>
internal static class RaceCopyCommitFixture
{
    private const string Edited = "chara/human/c0101/animation/a0001/bt_common/emote/wave.pap";
    private const string Shared = "chara/human/c1101/animation/a0001/bt_common/emote/wave.pap";
    private const string Added = "chara/human/c0801/animation/a0001/bt_common/emote/wave.pap";
    private const string Earlier = "chara/human/c0901/animation/a0001/bt_common/emote/wave.pap";
    private static readonly byte[] SharedBytes = [5, 5, 5];
    // The save's outputs, readable and without sounds or effects (so no silent twin): the edited file, the shared path's copy,
    // the earlier copy and the new one.
    private static readonly byte[] EditedBytes = SilentTwinCommitFixture.Quiet(11), SharedCopy = SilentTwinCommitFixture.Quiet(22),
        EarlierCopy = SilentTwinCommitFixture.Quiet(44), AddedCopy = SilentTwinCommitFixture.Quiet(33);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditRaceCopyCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            Paths(check);
            OldJournals(check);
            RoundTrip(parent, reversed: false, check, reject);
            RoundTrip(parent, reversed: true, check, reject);
            RolesShareFile(parent, reversed: false, check);
            RolesShareFile(parent, reversed: true, check);
            TwinOptionFollows(parent, reversed: false, check);
            TwinOptionFollows(parent, reversed: true, check);
            NewMod(check);
            FaceInAnotherMod(parent, check);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static AnimationBakeRequest Request(AnimationDestination destination, params string[] copies)
    {
        var clip = new AnimationClip(Edited, "wave", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Wave", clip, null, [Edited], [], DateTime.UtcNow, true);
        return new(Guid.NewGuid(), capture, destination, destination == AnimationDestination.NewMod ? "New" : "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null) { RaceCopies = [.. copies] });
    }

    /// <summary>
    /// An expression saved in place for every race, its timeline in one mod and its face file in another: the face's copy goes beside the
    /// face, in the face's mod, and an added sound beside the timeline, in the timeline's.
    /// </summary>
    private static void FaceInAnotherMod(string parent, Action<bool, string> check)
    {
        const string timeline = "chara/action/facial/joy.tmb", face = "chara/human/c0101/animation/f0001/nonresident/joy.pap";
        const string faceCopy = "chara/human/c0801/animation/f0001/nonresident/joy.pap", sound = "sound/voice/joy.scd";
        var home = Path.Combine(parent, "TwoMods");
        AnimationResource Mod(string name, string gamePath, string relative, byte[] bytes)
        {
            var root = Path.Combine(home, name);
            Directory.CreateDirectory(Path.Combine(root, "files"));
            var path = Path.GetFullPath(Path.Combine(root, relative));
            File.WriteAllBytes(path, bytes);
            File.WriteAllText(Path.Combine(root, "meta.json"), ModMetadata.CreateV4ModMetadata(name, "Author", "Description", "1.0", new JsonObject
            {
                ["Files"] = new JsonObject { [gamePath] = relative }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
            }).ToJsonString());
            return new(gamePath, path, AnimationPap.Hash(bytes), name, root, relative);
        }
        var timelineFile = Mod("Timeline Mod", timeline, "files/joy.tmb", TmbFileFixture.Sample());
        var faceFile = Mod("Face Mod", face, "files/joy.pap", SharedBytes);
        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), store);
        AnimationEditJournal? journal = null;
        var refused = "";
        try
        {
            journal = commits.PrepareAsync(Request(AnimationDestination.InPlace, faceCopy),
                new AnimationDependencyManifest([timelineFile, faceFile], ImmutableDictionary<string, byte[]>.Empty),
                ImmutableDictionary<string, byte[]>.Empty.Add(timeline, TmbFileFixture.Sample()).Add(face, EditedBytes), CancellationToken.None,
                (timeline, new Dictionary<string, byte[]> { [sound] = [1, 2], [faceCopy] = AddedCopy },
                    new Dictionary<string, string> { [faceCopy] = face }, null, null)).GetAwaiter().GetResult();
        }
        catch (InvalidDataException e) { refused = e.Message; }
        var copy = journal?.Files.Single(f => f.GamePath == faceCopy);
        var added = journal?.Files.Single(f => f.GamePath == sound);
        var renamed = journal?.Files.Single(f => f.GamePath == face);
        check(copy is { ModDirectory: "Face Mod", RaceCopy: true, AddedFor: face } && copy.AddedForFile == renamed!.RelativePath,
            $"a face's copy for another race goes beside the face, in the face's mod{refused}");
        check(added is { ModDirectory: "Timeline Mod", AddedFor: timeline, AddedForFile: null }, "a sound added with it goes beside the timeline, in the timeline's mod");
        if (journal == null)
            return;
        var valid = true;
        foreach (var file in store.Load().Single(j => j.Id == journal.Id).Files)
            try { commits.ValidateTarget(journal, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid, "recovery accepts the files of both mods");
        foreach (var file in journal.Files.Where(f => f.AddedFor == null))
        {
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            AnimationCommitService.FinishRename(file, journal.Files);
        }
        AnimationCommitService.WriteAdded(copy!, journal.Files, inPlace: true);
        AnimationCommitService.WriteAdded(added!, journal.Files, inPlace: true);
        check(ModMetadata.AnimationMappedFiles(faceFile.ModRoot!, faceCopy).SequenceEqual([copy!.RelativePath]) && !ModMetadata.ModMapsGamePath(faceFile.ModRoot!, sound) &&
              ModMetadata.AnimationMappedFiles(timelineFile.ModRoot!, sound).SequenceEqual([added!.RelativePath]) && !ModMetadata.ModMapsGamePath(timelineFile.ModRoot!, faceCopy),
            "each mod maps its own added file");
    }

    private static void Paths(Action<bool, string> check)
    {
        var request = Request(AnimationDestination.InPlace, Shared, Added);
        check(AnimationCommitService.AddedGamePath(Added, request) && AnimationCommitService.AddedGamePath(Added.ToUpperInvariant(), request),
            "a listed copy can be added, however its path is cased");
        check(!AnimationCommitService.AddedGamePath(Earlier, request) && !AnimationCommitService.AddedGamePath(Added), "a PAP the save doesn't list can't");
        check(!AnimationCommitService.AddedGamePath("chara/human/c0801/animation/a0001/bt_common/emote/wave.tex",
                Request(AnimationDestination.InPlace, "chara/human/c0801/animation/a0001/bt_common/emote/wave.tex")),
            "only PAPs can be listed");
        var one = AnimationCommitService.RaceCopyRelative(Added);
        var two = AnimationCommitService.RaceCopyRelative(Added);
        check(RaceCopies.IsCopy(one) && one != two && one.EndsWith(".pap", StringComparison.Ordinal) && one.Contains("/c0801/", StringComparison.Ordinal),
            "a copy lands in the copies' folder, under a fresh name each save");
        check(AnimationResources.SafeModRelativePath(one, Added), "a copy's file passes the mod-file rules");
        check(RaceCopies.IsCopy(AnimationCommitService.AddedRelative(request, Added)) &&
              AnimationCommitService.AddedRelative(Request(AnimationDestination.NewMod, Added), Added).StartsWith(RaceCopies.Folder, StringComparison.Ordinal),
            "a copy goes in the copies' folder in place and in a new mod");
        check(AnimationCommitService.AddedRelative(request, "chara/sound.scd") == "instant_edit/chara/sound.scd" &&
              AnimationCommitService.AddedRelative(Request(AnimationDestination.NewMod), "chara/sound.scd") == "files/chara/sound.scd",
            "any other added file stays where it went");
        // A face for every race: two face folders of one race, resident and not, each listed, each in a file of its own.
        const string faceOne = "chara/human/c0801/animation/f0001/resident/face.pap", faceTwo = "chara/human/c0801/animation/f0002/resident/face.pap";
        const string packOne = "chara/human/c0801/animation/f0001/nonresident/emot/joy.pap";
        var faces = Request(AnimationDestination.NewMod, faceOne, faceTwo, packOne);
        string[] relatives = [.. new[] { faceOne, faceTwo, packOne }.Select(path => AnimationCommitService.AddedRelative(faces, path))];
        check(new[] { faceOne, faceTwo, packOne }.All(path => AnimationCommitService.AddedGamePath(path, faces)) &&
              relatives.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 && relatives[0].Contains("/f0001/resident/", StringComparison.Ordinal) &&
              relatives[1].Contains("/f0002/resident/", StringComparison.Ordinal) && relatives.Zip([faceOne, faceTwo, packOne]).All(p => AnimationResources.SafeModRelativePath(p.First, p.Second)),
            "a face's copies for one race's face folders are each added, in files of their own");
        check(AnimationCommitService.RaceCopyRelative(faceOne) != AnimationCommitService.RaceCopyRelative(faceTwo) &&
              AnimationCommitService.RaceCopyRelative(faceTwo).Contains("/f0002/", StringComparison.Ordinal),
            "a face's copy written over in place lands in its own face folder's file");
    }

    private static void OldJournals(Action<bool, string> check)
    {
        var old = JsonSerializer.Deserialize<AnimationTimelineEdit>("""{"Startup":false,"EntryIndex":0,"DurationSeconds":null}""")!;
        check(old.RaceCopies.IsEmpty, "a journal from before All races lists no copies");
        var change = JsonSerializer.Deserialize<AnimationFileChange>(
            """{"GamePath":"a","Target":"b","ModDirectory":"c","ModRoot":"d","RelativePath":"e","BeforeHash":"","AfterHash":"f","Backup":"","Staged":"g"}""")!;
        check(!change.RaceCopy, "a journal entry from before All races is no race copy");
        check(change is { RenamedFor: null, RenamedForFile: null } && AnimationCommitService.RenameOwner(change, []) == null,
            "a journal entry from before a copy named its option renames every mapping of its file, as it was written");
    }

    /// <summary>
    /// A mod mapping one file at the edited path and at a second race's, an option holding another file for the edited path, a race the mod
    /// doesn't cover, and an earlier copy. Saved and undone with the file steps in the journal's order, or reversed.
    /// </summary>
    private static void RoundTrip(string parent, bool reversed, Action<bool, string> check, Action<Action, string> reject)
    {
        var note = reversed ? " (reversed)" : "";
        var home = Path.Combine(parent, reversed ? "Reversed" : "Forward");
        var mod = Path.Combine(home, "Mod");
        const string earlierFile = RaceCopies.Folder + "chara/human/c0901/animation/a0001/bt_common/emote/wave.ie00112233.pap";
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(mod, earlierFile))!);
        File.WriteAllBytes(Path.Combine(mod, "files", "shared.pap"), SharedBytes);
        File.WriteAllBytes(Path.Combine(mod, "files", "other.pap"), [8]);
        File.WriteAllBytes(Path.Combine(mod, earlierFile), [7, 7]);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Edited] = "files/shared.pap", [Shared] = "files/shared.pap", [Earlier] = earlierFile },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Style",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Same", ["Files"] = new JsonObject { [Edited] = "files/shared.pap" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Other", ["Files"] = new JsonObject { [Edited] = "files/other.pap" } }),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var before = Unstamped(metaPath);

        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        var hash = AnimationPap.Hash(SharedBytes);
        var sharedFile = Path.Combine(mod, "files", "shared.pap");
        var request = Request(AnimationDestination.InPlace, Shared, Added, Earlier);
        ImmutableArray<AnimationResource> resources =
        [
            new(Edited, sharedFile, hash, "Mod", mod, "files/shared.pap"),
            new(Shared, sharedFile, hash, "Mod", mod, "files/shared.pap"),
            new(Earlier, Path.Combine(mod, earlierFile), AnimationPap.Hash([7, 7]), "Mod", mod, earlierFile),
        ];
        var manifest = new AnimationDependencyManifest(resources, ImmutableDictionary<string, byte[]>.Empty);
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(Edited, EditedBytes).Add(Shared, SharedCopy).Add(Earlier, EarlierCopy);
        IReadOnlyDictionary<string, byte[]> added = new Dictionary<string, byte[]> { [Added] = AddedCopy };
        var owners = new Dictionary<string, (string, string)> { [Shared] = (Edited, "files/shared.pap"), [Earlier] = (Edited, "files/shared.pap") };
        reject(() => commits.PrepareAsync(request with { Id = Guid.NewGuid() }, manifest, outputs, CancellationToken.None, (Edited, added, null, null, null))
            .GetAwaiter().GetResult(), "a copy renamed in place without the option it belongs to is refused" + note);
        var journal = commits.PrepareAsync(request, manifest, outputs, CancellationToken.None, (Edited, added, null, null, null), raceOwners: owners)
            .GetAwaiter().GetResult();

        var edited = journal.Files.Single(f => f.GamePath == Edited);
        var shared = journal.Files.Single(f => f.GamePath == Shared);
        var earlier = journal.Files.Single(f => f.GamePath == Earlier);
        var copy = journal.Files.Single(f => f.GamePath == Added);
        check(edited.RelativePath.StartsWith("files/shared.ie", StringComparison.Ordinal) && !edited.RaceCopy, "the edited file renames where it is" + note);
        check(RaceCopies.IsCopy(shared.RelativePath) && shared.RenamedFromRelativePath == "files/shared.pap" && shared.AddedFor == null,
            "a shared file's other path moves to a copy of its own, through the rename route" + note);
        check(RaceCopies.IsCopy(earlier.RelativePath) && earlier.RelativePath != earlierFile && earlier.RenamedFromRelativePath == earlierFile,
            "an earlier copy gets a fresh name in the copies' folder" + note);
        check(RaceCopies.IsCopy(copy.RelativePath) && copy.RaceCopy && copy.AddedFor == Edited && copy.AddedForFile == edited.RelativePath,
            "a new copy is added beside the edited file as it will be after its rename" + note);
        check(!AnimationCommitService.SharesTarget(journal.Files), "no two entries write one file" + note);

        var reloaded = store.Load().Single(j => j.Id == journal.Id);
        check(reloaded.Request.Timeline!.RaceCopies.SequenceEqual([Shared, Added, Earlier]) && reloaded.Files.Single(f => f.GamePath == Added).RaceCopy,
            "the copies survive the journal being read back" + note);
        var valid = true;
        foreach (var file in reloaded.Files)
            try { commits.ValidateTarget(reloaded, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid, "recovery accepts every entry of the read-back journal" + note);

        // The commit's file steps: outputs before added files, as the journal holds them; backups taken as the commit takes them.
        var renames = journal.Files.Where(f => f.AddedFor == null).ToArray();
        if (reversed) Array.Reverse(renames);
        var written = new List<AnimationFileChange>();
        foreach (var file in renames)
        {
            var old = Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!));
            var withBackup = file with { Backup = backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath!) };
            Directory.CreateDirectory(Path.GetDirectoryName(withBackup.Target)!);
            AnimationJournalStore.WriteAtomic(withBackup.Target, File.ReadAllBytes(withBackup.Staged));
            AnimationCommitService.FinishRename(withBackup, journal.Files);
            written.Add(withBackup);
        }
        AnimationCommitService.WriteAdded(copy, journal.Files, inPlace: true);

        string? Mapped(JsonNode? container, string path) => container?["Files"]?[path]?.GetValue<string>();
        var saved = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var defaults = saved["DefaultData"];
        var same = saved["Groups"]![0]!["Options"]![0];
        var other = saved["Groups"]![0]!["Options"]![1];
        check(Mapped(defaults, Edited) == edited.RelativePath && Mapped(defaults, Shared) == shared.RelativePath && Mapped(defaults, Earlier) == earlier.RelativePath,
            "each path maps its own new file" + note);
        check(Mapped(defaults, Added) == copy.RelativePath && Mapped(same, Added) == copy.RelativePath, "a new copy maps wherever the edited file does" + note);
        check(Mapped(other, Edited) == "files/other.pap" && Mapped(other, Added) == null && Mapped(other, Shared) == null,
            "an option holding another file for the edited path gets nothing" + note);
        check(!File.Exists(sharedFile), "the shared file goes once nothing maps it" + note);
        check(!File.Exists(Path.Combine(mod, earlierFile)), "the earlier copy goes" + note);
        check(File.ReadAllBytes(shared.Target).SequenceEqual(SharedCopy) && File.ReadAllBytes(copy.Target).SequenceEqual(AddedCopy), "each copy holds its own bytes" + note);

        // Undo, as the service runs it: in the journal's order, or reversed.
        AnimationCommitService.CheckAddedUndo(copy);
        var undoing = written.ToArray();
        if (reversed) Array.Reverse(undoing);
        AnimationCommitService.UndoAdded(copy, journal.Files);
        foreach (var file in undoing)
            AnimationCommitService.UndoRename(file, () => backups.Resolve(backups.Describe(file.ModDirectory, file.RenamedFromRelativePath!).Id, Path.GetFileName(file.Backup)));
        check(Unstamped(metaPath) == before, "undo leaves meta.json as it was before the save" + note);
        check(File.ReadAllBytes(sharedFile).SequenceEqual(SharedBytes), "undo brings the shared file back byte for byte" + note);
        check(File.ReadAllBytes(Path.Combine(mod, earlierFile)).SequenceEqual<byte>([7, 7]), "undo brings the earlier copy back byte for byte" + note);
        check(File.ReadAllBytes(Path.Combine(mod, "files", "other.pap")).SequenceEqual<byte>([8]), "the option's other file was never touched" + note);
        check(journal.Files.All(f => f.RenamedFromRelativePath is not null && f.GamePath != Added || !File.Exists(f.Target)) && !File.Exists(copy.Target) &&
              !File.Exists(edited.Target) && !File.Exists(shared.Target) && !File.Exists(earlier.Target), "undo takes every new file away" + note);
        foreach (var file in undoing)
            AnimationCommitService.UndoRename(file, () => throw new InvalidOperationException("Nothing to restore."));
        check(Unstamped(metaPath) == before && File.ReadAllBytes(sharedFile).SequenceEqual(SharedBytes), "undoing again after a restart changes nothing" + note);

        // A copy can't be added beside an edited file the save doesn't write.
        reject(() => commits.PrepareAsync(request with { Id = Guid.NewGuid() }, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            (Edited, added, null, null, null)).GetAwaiter().GetResult(), "a copy beside an edited file the save doesn't write is refused" + note);
        var unlisted = Request(AnimationDestination.InPlace);
        reject(() => commits.PrepareAsync(unlisted, manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Edited, [1, 1]), CancellationToken.None,
            (Edited, added, null, null, null)).GetAwaiter().GetResult(), "a PAP the save doesn't list can't be added" + note);
    }

    /// <summary>
    /// A partner mod: each role (option) maps its own male file at the edited path, and both map one female file at another race's path.
    /// An All races save of Role 1 rebuilds the female file inside Role 1 only: Role 2 still plays the shared file, which stays; undo
    /// leaves meta.json as it was. Run with the file steps in the journal's order, or reversed.
    /// </summary>
    private static void RolesShareFile(string parent, bool reversed, Action<bool, string> check)
    {
        const string female = "chara/human/c0201/animation/a0001/bt_common/emote/wave.pap";
        var note = reversed ? " (reversed)" : "";
        var home = Path.Combine(parent, reversed ? "RolesReversed" : "Roles");
        var mod = Path.Combine(home, "Mod");
        foreach (var folder in new[] { "role1", "role2", "shared" })
            Directory.CreateDirectory(Path.Combine(mod, folder));
        File.WriteAllBytes(Path.Combine(mod, "role1", "male.pap"), [1]);
        File.WriteAllBytes(Path.Combine(mod, "role2", "male.pap"), [2]);
        var sharedFile = Path.Combine(mod, "shared", "female.pap");
        File.WriteAllBytes(sharedFile, SharedBytes);
        JsonObject Role(string name, string folder) => new()
        {
            ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name,
            ["Files"] = new JsonObject { [Edited] = folder + "/male.pap", [female] = "shared/female.pap" },
        };
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Role",
            ["Options"] = new JsonArray(Role("Role 1", "role1"), Role("Role 2", "role2")),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var before = Unstamped(metaPath);

        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        ImmutableArray<AnimationResource> resources =
        [
            new(Edited, Path.Combine(mod, "role1", "male.pap"), AnimationPap.Hash([1]), "Mod", mod, "role1/male.pap"),
            new(female, sharedFile, AnimationPap.Hash(SharedBytes), "Mod", mod, "shared/female.pap"),
        ];
        var manifest = new AnimationDependencyManifest(resources, ImmutableDictionary<string, byte[]>.Empty);
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(Edited, EditedBytes).Add(female, SharedCopy);
        var journal = commits.PrepareAsync(Request(AnimationDestination.InPlace, female), manifest, outputs, CancellationToken.None,
            raceOwners: new Dictionary<string, (string, string)> { [female] = (Edited, "role1/male.pap") }).GetAwaiter().GetResult();
        var edited = journal.Files.Single(f => f.GamePath == Edited);
        var copy = journal.Files.Single(f => f.GamePath == female);
        check(copy is { RenamedFor: Edited, RenamedForFile: "role1/male.pap", RenamedFromRelativePath: "shared/female.pap" } && RaceCopies.IsCopy(copy.RelativePath) &&
              store.Load().Single(j => j.Id == journal.Id).Files.Single(f => f.GamePath == female).RenamedForFile == "role1/male.pap",
            "the copy names the file whose option it is renamed in, also once the journal is read back" + note);

        var renames = journal.Files.ToArray();
        if (reversed) Array.Reverse(renames);
        var written = new List<AnimationFileChange>();
        foreach (var file in renames)
        {
            var old = Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!));
            var withBackup = file with { Backup = backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath!) };
            Directory.CreateDirectory(Path.GetDirectoryName(withBackup.Target)!);
            AnimationJournalStore.WriteAtomic(withBackup.Target, File.ReadAllBytes(withBackup.Staged));
            AnimationCommitService.FinishRename(withBackup, journal.Files);
            written.Add(withBackup);
        }
        string? Mapped(int option, string path) => JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]![option]!["Files"]![path]?.GetValue<string>();
        check(Mapped(0, Edited) == edited.RelativePath && Mapped(0, female) == copy.RelativePath,
            "Role 1 plays the edit and its copy for the female path" + note);
        check(Mapped(1, Edited) == "role2/male.pap" && Mapped(1, female) == "shared/female.pap" && File.ReadAllBytes(sharedFile).SequenceEqual(SharedBytes),
            "Role 2 still maps the shared female file, which stays as it was" + note);
        check(!File.Exists(Path.Combine(mod, "role1", "male.pap")) && File.Exists(Path.Combine(mod, "role2", "male.pap")),
            "only the edited role's own old male file goes" + note);

        var undoing = written.ToArray();
        if (reversed) Array.Reverse(undoing);
        foreach (var file in undoing)
            AnimationCommitService.UndoRename(file, () => backups.Resolve(backups.Describe(file.ModDirectory, file.RenamedFromRelativePath!).Id, Path.GetFileName(file.Backup)));
        check(Unstamped(metaPath) == before && File.ReadAllBytes(sharedFile).SequenceEqual(SharedBytes) &&
              File.ReadAllBytes(Path.Combine(mod, "role1", "male.pap")).SequenceEqual<byte>([1]) && !File.Exists(copy.Target) && !File.Exists(edited.Target),
            "undo gives both roles their files back and leaves meta.json as it was" + note);
    }

    /// <summary>
    /// One role with its "(no sounds)" twin option, which maps the edited path to the clip's twin and copies the role's female file. An All
    /// races save renames the female copy in the role and in its twin option alike, so the old female file goes; undo brings it all back.
    /// </summary>
    private static void TwinOptionFollows(string parent, bool reversed, Action<bool, string> check)
    {
        const string female = "chara/human/c0201/animation/a0001/bt_common/emote/wave.pap";
        const string twinFile = SilentTwinMeta.Folder + "role1/male.pap";
        var note = reversed ? " (reversed)" : "";
        var home = Path.Combine(parent, reversed ? "TwinReversed" : "Twin");
        var mod = Path.Combine(home, "Mod");
        Directory.CreateDirectory(Path.Combine(mod, "role1"));
        Directory.CreateDirectory(Path.Combine(mod, "shared"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(mod, twinFile))!);
        var loud = TmbFileFixture.BuildPap([("cbem_a", 0)], [TmbFileFixture.Sample()], false, []);
        var stripped = InstantEdit.Services.Animations.Timeline.SilentTwin.Strip(loud)!;
        File.WriteAllBytes(Path.Combine(mod, "role1", "male.pap"), loud);
        File.WriteAllBytes(Path.Combine(mod, twinFile), stripped);
        var sharedFile = Path.Combine(mod, "shared", "female.pap");
        File.WriteAllBytes(sharedFile, SharedBytes);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0",
            new JsonObject { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() });
        var roles = AnimationOptionMeta.NewGroup("Role", "Single", 0);
        roles["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("Role 1", 0,
            new JsonObject { [Edited] = "role1/male.pap", [female] = "shared/female.pap" }, new JsonArray()));
        meta["Groups"]!.AsArray().Add(roles);
        meta = SilentTwinMeta.Place(meta, Edited, "role1/male.pap", twinFile).Meta;
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        string Canonical()
        {
            var now = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            now.Remove("LastWrite");
            return ModMetadata.Canonical(now);
        }
        var before = Canonical();

        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        ImmutableArray<AnimationResource> resources =
        [
            new(Edited, Path.Combine(mod, "role1", "male.pap"), AnimationPap.Hash(loud), "Mod", mod, "role1/male.pap"),
            new(female, sharedFile, AnimationPap.Hash(SharedBytes), "Mod", mod, "shared/female.pap"),
        ];
        var manifest = new AnimationDependencyManifest(resources, ImmutableDictionary<string, byte[]>.Empty);
        var outputs = ImmutableDictionary<string, byte[]>.Empty
            .Add(Edited, TmbFileFixture.BuildPap([("cbem_a", 0)], [TmbFileFixture.Sample("emot/other")], false, [])).Add(female, SharedCopy);
        var journal = commits.PrepareAsync(Request(AnimationDestination.InPlace, female), manifest, outputs, CancellationToken.None,
            raceOwners: new Dictionary<string, (string, string)> { [female] = (Edited, "role1/male.pap") }).GetAwaiter().GetResult();
        check(journal.Files.Single(f => f.Twin) is { GamePath: Edited, RenamedFromRelativePath: twinFile }, "the edited clip's twin is renamed with it" + note);

        // The commit's file steps, as the commit service runs them, then the Sounds and effects switch.
        var order = Enumerable.Range(0, journal.Files.Count).ToArray();
        if (reversed) Array.Reverse(order);
        foreach (var i in order)
        {
            var file = journal.Files[i];
            var old = Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!));
            journal.Files[i] = file = file with { Backup = backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath!) };
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            AnimationCommitService.FinishRename(file, journal.Files);
        }
        commits.WriteTwinMetadata(journal);
        var options = JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]!;
        string? Mapped(int option, string path) => options[option]!["Files"]![path]?.GetValue<string>();
        var copy = journal.Files.Single(f => f.GamePath == female);
        check(options.AsArray().Count == 2 && Mapped(0, female) == copy.RelativePath && Mapped(1, female) == copy.RelativePath &&
              Mapped(1, Edited) == journal.Files.Single(f => f.Twin).RelativePath,
            "the role and its twin option both play the female copy, and the twin option the edit's twin" + note);
        check(!File.Exists(sharedFile), "the old female file goes once neither maps it" + note);

        AnimationCommitService.UndoInPlaceFiles(journal, file =>
            backups.Resolve(backups.Describe(file.ModDirectory, file.RenamedFromRelativePath ?? file.RelativePath).Id, Path.GetFileName(file.Backup)));
        check(Canonical() == before && File.ReadAllBytes(sharedFile).SequenceEqual(SharedBytes) &&
              File.ReadAllBytes(Path.Combine(mod, twinFile)).SequenceEqual(stripped) && !File.Exists(copy.Target),
            "undo gives the role and its twin option their files back" + note);
    }

    private static void NewMod(Action<bool, string> check)
    {
        const string root = @"D:\Mods\New";
        var copy = AnimationCommitService.RaceCopyRelative(Added);
        var metadata = AnimationCommitService.CreateNewModMetadata("New", [
            new AnimationFileChange(Edited, root + @"\files\" + Edited, "New", root, "files/" + Edited, "", "a", "", "s1"),
            new AnimationFileChange(Added, root + "\\" + copy, "New", root, copy, "", "b", "", "s2", AddedFor: Edited, RaceCopy: true),
        ], "[]", "Test");
        var files = metadata["DefaultData"]!["Files"]!;
        check(files[Edited]!.GetValue<string>() == "files/" + Edited && files[Added]!.GetValue<string>() == copy, "a new mod's metadata maps the edited file and every copy");
    }

    private static string Unstamped(string metaPath)
    {
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        meta.Remove("LastWrite");
        return meta.ToJsonString();
    }
}
