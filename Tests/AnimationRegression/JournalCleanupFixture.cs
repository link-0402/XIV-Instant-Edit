using InstantEdit.Services.Animations;

/// <summary>
/// A job folder is made as soon as an edit starts; its record is written at the end. A job that fails or is
/// cancelled in between leaves staged files and no record.
/// </summary>
internal static class JournalCleanupFixture
{
    public static void Run(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-journal-cleanup-" + Guid.NewGuid().ToString("N"));
        var edits = Path.Combine(temp, "AnimationEdits");
        Directory.CreateDirectory(edits);
        try
        {
            string Job(TimeSpan age)
            {
                var folder = Path.Combine(edits, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder, "staged.wav"), new byte[64]);
                Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);
                return folder;
            }
            var stale = Job(TimeSpan.FromDays(30));
            var recent = Job(TimeSpan.FromMinutes(5));
            var notAJob = Path.Combine(edits, "keep-me");
            Directory.CreateDirectory(notAJob);
            Directory.SetLastWriteTimeUtc(notAJob, DateTime.UtcNow - TimeSpan.FromDays(30));

            _ = new AnimationJournalStore(temp);   // clean-up runs when the store opens
            check(!Directory.Exists(stale), "a job folder that never got its record is removed once it is older than the retention");
            check(Directory.Exists(recent), "and one that may still be running is left alone");
            check(Directory.Exists(notAJob), "folders that are not job folders are never touched");

            // Records in one folder, the Timeline's autosaves in another.
            var records = Path.Combine(temp, "A");
            var autosaves = Path.Combine(temp, "B");
            var split = new AnimationJournalStore(records, autosaveDirectory: autosaves);
            var id = Guid.NewGuid();
            split.Save(new InstantEdit.Models.AnimationEditJournal { Id = id });
            var clip = new InstantEdit.Models.AnimationClip("chara/human/c0801/animation/a0001/bt_common/emote/dance.pap", "dance", 0, 1, 0, "chara/test.sklb");
            var capture = new InstantEdit.Models.AnimationCapture("dance", 1, 1, Guid.NewGuid(), "Test", "Dance", clip, null, [clip.GamePath], [], DateTime.UtcNow, true);
            split.SaveAutosave(new InstantEdit.Models.TimelineAutosave(capture, false, "file", null,
                new InstantEdit.Services.Animations.Timeline.TimelineDocument(60, 60, null, [], 1), [], [], DateTime.UtcNow));
            check(File.Exists(Path.Combine(records, "AnimationEdits", id.ToString("N"), "journal.json"))
                  && File.Exists(Path.Combine(autosaves, "AnimationEdits", "timeline-autosave.json"))
                  && !File.Exists(Path.Combine(records, "AnimationEdits", "timeline-autosave.json")),
                "a store with an autosave folder keeps records in its folder and the Timeline's autosaves in the other");
            check(split.LoadAutosave() != null, "and reads the autosave back from its folder");

            // A long copied motion's tracks are kept in the record: it can pass 16 MiB and must still be there to undo.
            var big = Guid.NewGuid();
            split.Save(new InstantEdit.Models.AnimationEditJournal
            {
                Id = big, Message = new string('x', 17 * 1024 * 1024),
                Request = new(big, capture, InstantEdit.Models.AnimationDestination.InPlace, "", false, InstantEdit.Models.AnimationOperation.EditTimeline),
            });
            check(split.Load().Any(record => record.Id == big), "a record over 16 MiB is read back");
            PathsAndUnreadable(Path.Combine(temp, "C"), capture, check);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>Every kept file a record names is looked for in the record's own folder, and a record that can't be read is skipped alone.</summary>
    private static void PathsAndUnreadable(string root, InstantEdit.Models.AnimationCapture capture, Action<bool, string> check)
    {
        var warnings = new List<string>();
        var store = new AnimationJournalStore(root, warnings.Add);
        const string game = "chara/human/c0801/animation/a0001/bt_common/emote/ring.pap";
        InstantEdit.Models.AnimationFileChange Change(string staged, string backup = "") =>
            new(game, "ring.pap", "Ring Mod", "root", "Files/ring.pap", "before", "after",
                backup.Length == 0 ? "" : @"Q:\moved\" + backup, staged.Length == 0 ? "" : @"Q:\moved\" + staged);
        InstantEdit.Models.AnimationEditJournal Whole()
        {
            var id = Guid.NewGuid();
            return new()
            {
                Id = id,
                Request = new(id, capture, InstantEdit.Models.AnimationDestination.InPlace, "", false, InstantEdit.Models.AnimationOperation.EditTimeline),
            };
        }
        var full = Whole();
        full.Files.Add(Change("0.staged"));
        full.DroppedFiles.Add(Change("", "1.dropped"));
        full.DroppedFacePacks.Add(Change("", "2.dropped"));
        full.Library = new() { File = Change("3.staged") };
        full.RaceLibraries.Add(new() { File = Change("4.staged") });
        full.LibraryFiles.Add(Change("5.staged", "5.backup"));
        store.Save(full);
        var marked = Whole();
        store.Save(marked);
        var markedPath = Path.Combine(store.DirectoryFor(marked.Id), "journal.json");
        File.WriteAllBytes(markedPath, [0xEF, 0xBB, 0xBF, .. File.ReadAllBytes(markedPath)]);
        var broken = Whole();
        store.Save(broken);
        File.WriteAllText(Path.Combine(store.DirectoryFor(broken.Id), "journal.json"), "{ \"Version\": 3, ");

        var read = store.Load();
        var folder = store.DirectoryFor(full.Id);
        check(read.SingleOrDefault(record => record.Id == full.Id) is { } back && back.Files[0].Staged == Path.Combine(folder, "0.staged") &&
              back.DroppedFiles[0].Backup == Path.Combine(folder, "1.dropped") && back.DroppedFacePacks[0].Backup == Path.Combine(folder, "2.dropped") &&
              back.Library!.File.Staged == Path.Combine(folder, "3.staged") && back.RaceLibraries[0].File.Staged == Path.Combine(folder, "4.staged") &&
              back.LibraryFiles[0].Staged == Path.Combine(folder, "5.staged") && back.LibraryFiles[0].Backup == Path.Combine(folder, "5.backup"),
            "every staged file and backup a record names is looked for in the record's own folder");
        check(read.Any(record => record.Id == marked.Id), "a record saved with a byte order mark is read");
        check(read.Count == 2 && warnings.Count == 1 && warnings[0].Contains(broken.Id.ToString("N"), StringComparison.Ordinal),
            "an unreadable record is skipped with a warning, and the others load");
    }
}
