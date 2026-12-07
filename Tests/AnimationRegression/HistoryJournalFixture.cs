using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.History;

/// <summary>
/// Animation saves in the save history, through the journal store's Saved event as the edit service wires it: a completed save adds
/// one entry, the saves of one Save every actor share a row, and an undo marks its entry undone without adding one.
/// </summary>
internal static class HistoryJournalFixture
{
    private const string Clip = "chara/human/c0101/animation/a0001/bt_common/emote/pose_ring.pap";
    private const string ModName = "Ring Poses";

    public static void Run(Action<bool, string> check)
    {
        var home = Path.Combine(Path.GetTempPath(), "InstantEditHistoryJournalRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            NewModSave(Path.Combine(home, "NewMod"), check);
            InPlaceAndUndo(Path.Combine(home, "InPlace"), check);
            Batch(Path.Combine(home, "Batch"), check);
            Labels(Path.Combine(home, "Labels"), check);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    /// <summary>A journal store wired to a history log as the edit service wires it, over the journals in <paramref name="journals"/>.</summary>
    private static (AnimationJournalStore Store, HistoryLog History) Wired(string home, List<AnimationEditJournal> journals, List<Exception>? errors = null)
    {
        var store = new AnimationJournalStore(Path.Combine(home, "Config"));
        var history = new HistoryLog(Path.Combine(home, "History"));
        store.Saved += journal => AnimationHistory.Saved(history, journal, journals, false, error => errors?.Add(error));
        return (store, history);
    }

    /// <summary>A New mod save through the commit service's staging (as OptionCommitFixture sets it up), written and completed.</summary>
    private static void NewModSave(string home, Action<bool, string> check)
    {
        var journals = new List<AnimationEditJournal>();
        var (store, history) = Wired(home, journals);
        var root = Path.Combine(home, "Mods", ModName);
        var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(Path.Combine(home, "Config")), store,
            copyTarget: _ => Task.FromResult((ModName, root)));
        var request = new AnimationBakeRequest(Guid.NewGuid(), new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Ring Pose",
                new AnimationClip(Clip, "pose", 0, 0, 42, "chara/test.sklb"), null, [Clip], [], DateTime.UtcNow, true),
            AnimationDestination.NewMod, ModName, false, AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(false, 0, null));
        var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, @"D:\Game\pose_ring.pap", AnimationPap.Hash([9]))],
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]));
        var journal = commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Clip, SilentTwinCommitFixture.Quiet(11)),
            CancellationToken.None).GetAwaiter().GetResult();
        journals.Add(journal);
        check(history.Entries.Count == 0, "history: a prepared animation save adds no entry");
        foreach (var file in journal.Files.Where(f => f.AliasOf == null))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        }
        journal.State = "Completed";
        store.Save(journal);
        var written = journal.Files.Single(f => f.GamePath == Clip);
        check(history.Entries is [{ Source: HistorySource.Animation, Label: "Timeline save", State: HistoryState.Done } entry] &&
              entry.Record == journal.Id.ToString("N") && entry.ModName == ModName &&
              entry.Files.Single(f => f.GamePath == Clip) is { BeforeHash: "" } listed && listed.AfterHash == written.AfterHash &&
              string.Equals(Path.GetFullPath(listed.FullPath), Path.GetFullPath(written.Target), StringComparison.OrdinalIgnoreCase),
            "history: a completed New mod save adds one Animation entry, its file at the path the save wrote, new (no before hash)");
    }

    /// <summary>An In place save written by hand: the edit's file, renamed when <paramref name="renamedFrom"/> is set, and the backup of the one before.</summary>
    private static AnimationEditJournal InPlace(string mods, string mod, string relative, byte[] before, byte[] after, Guid? batch = null,
        string? renamedFrom = null, AnimationOperation operation = AnimationOperation.EditTimeline)
    {
        var root = Path.Combine(mods, mod);
        var target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, after);
        var backup = Path.Combine(mods, "..", "Backups", Guid.NewGuid().ToString("N"), "20261121T120000-pose.pap");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllBytes(backup, before);
        var file = new AnimationFileChange(Clip, target, mod, root, relative, AnimationPap.Hash(before), AnimationPap.Hash(after), backup, "", renamedFrom);
        return new AnimationEditJournal
        {
            Id = Guid.NewGuid(), State = "Prepared", ModDirectory = mod, ModRoot = root, Files = { file },
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, operation) { Batch = batch },
        };
    }

    private static void InPlaceAndUndo(string home, Action<bool, string> check)
    {
        var journals = new List<AnimationEditJournal>();
        var (store, history) = Wired(home, journals);
        var mods = Path.Combine(home, "Mods");
        var journal = InPlace(mods, ModName, "pose/ring_b.pap", [1], [2], renamedFrom: "pose/ring.pap");
        journals.Add(journal);
        store.Save(journal);
        journal.State = "Committing";
        store.Save(journal);
        check(history.Entries.Count == 0, "history: an animation save still committing adds no entry");
        journal.State = "Completed";
        store.Save(journal);
        var change = journal.Files[0];
        check(history.Entries is [{ Source: HistorySource.Animation, Label: "Timeline save" } entry] && entry.Files is [var file] &&
              file.BeforeHash == AnimationPap.Hash([1]) && file.AfterHash == AnimationPap.Hash([2]) &&
              file is { RelativePath: "pose/ring_b.pap", PreviousRelativePath: "pose/ring.pap", GamePath: Clip, ModDirectory: ModName } &&
              file.BackupTargetId == Path.GetFileName(Path.GetDirectoryName(change.Backup)) && file.BackupName == "20261121T120000-pose.pap" &&
              string.Equals(Path.GetFullPath(file.FullPath), Path.GetFullPath(change.Target), StringComparison.OrdinalIgnoreCase),
            "history: a completed In place save adds one entry with the file's before and after hashes, its backup, its old path and its own path");
        store.Save(journal);
        check(history.Entries.Count == 1, "history: a completed save saved again keeps its one entry");

        // Undo as the edit service runs it: the commit service's undo leaves FilesUndone, then the service marks it Undone.
        journal.State = "FilesUndone";
        store.Save(journal);
        journal.State = "Undone";
        store.Save(journal);
        check(history.Entries is [{ State: HistoryState.Undone, UndoneAt: not null }], "history: undoing an animation save marks its entry undone and adds none");

        var cancelled = InPlace(mods, "Band Poses", "pose/band.pap", [3], [4]);
        journals.Add(cancelled);
        cancelled.State = "FilesUndone";
        store.Save(cancelled);
        check(history.Entries.Count == 1, "history: a save cancelled before it wrote anything adds no entry");

        // The edit service reads a save's change on the saving thread and applies it later: the journal changing in between doesn't reach it.
        var late = InPlace(mods, "Late Poses", "pose/late.pap", [7], [8]);
        late.State = "Completed";
        var at = new DateTimeOffset(2026, 11, 21, 9, 30, 0, TimeSpan.Zero);
        var pending = AnimationHistory.Change(late, journals, false, at);
        late.State = "Undone";
        late.Files.Clear();
        AnimationHistory.Apply(history, pending!, _ => { });
        check(history.Entries.FirstOrDefault(e => e.Record == late.Id.ToString("N")) is { State: HistoryState.Done, Files.Count: 1 } added && added.LastAt == at,
            "history: a save's change is read from its journal when it is saved, not when it is applied, and keeps that time");
        check(AnimationHistory.Change(InPlace(mods, "Late Poses", "pose/late.pap", [7], [8]), journals, false, at) == null,
            "history: a save that hasn't completed or been undone changes nothing");
    }

    private static void Batch(string home, Action<bool, string> check)
    {
        var journals = new List<AnimationEditJournal>();
        var (store, history) = Wired(home, journals);
        var mods = Path.Combine(home, "Mods");
        var batch = Guid.NewGuid();
        var you = InPlace(mods, ModName, "pose/you.pap", [1], [2], batch);
        var partner = InPlace(mods, "Band Poses", "pose/partner.pap", [3], [4], batch);
        var failed = InPlace(mods, "Band Poses", "pose/third.pap", [5], [6], batch);
        journals.AddRange([you, partner, failed]);
        foreach (var save in new[] { you, partner })
        {
            save.State = "Completed";
            store.Save(save);
            if (save == you)
                check(history.Entries is [{ Source: HistorySource.AnimationBatch, Label: "Saved 1 animation" }],
                    "history: a Save every actor batch of one reads Saved 1 animation");
        }
        check(history.Entries is [{ Source: HistorySource.AnimationBatch, Label: "Saved 2 animations", ModName: "Ring Poses and 1 more" } row] &&
              row.Record == batch.ToString("N") && row.Files.Count == 2 &&
              row.Files.Select(f => Path.GetFullPath(f.FullPath)).SequenceEqual([Path.GetFullPath(you.Files[0].Target), Path.GetFullPath(partner.Files[0].Target)],
                  StringComparer.OrdinalIgnoreCase),
            "history: a Save every actor batch of two adds one AnimationBatch row, Saved 2 animations, with both saves' files");
        store.Save(partner);
        check(history.Entries is [{ Label: "Saved 2 animations", Files.Count: 2 }], "history: a batch save saved again isn't counted twice");

        failed.State = "FilesUndone";
        store.Save(failed);
        check(history.Entries is [{ State: HistoryState.Done }], "history: a batch save that rolled back leaves the row of the saves that went through");
        foreach (var save in new[] { partner, you })
        {
            save.State = "FilesUndone";
            store.Save(save);
            save.State = "Undone";
            store.Save(save);
            check(history.Entries is [{ State: var state }] && state == (save == you ? HistoryState.Undone : HistoryState.Done),
                save == you ? "history: the batch row is marked undone once all its saves are" : "history: the batch row stays while a save of it isn't undone");
        }
        check(history.Entries.Count == 1, "history: undoing a batch adds no entry");

        // Two saves of one batch over the same file: the row keeps one file, from the first save's before to the last save's after.
        var again = Guid.NewGuid();
        var first = InPlace(mods, "Twin Poses", "pose/same.pap", [7], [8], again);
        var second = InPlace(mods, "Twin Poses", "pose/same.pap", [8], [9], again);
        journals.AddRange([first, second]);
        foreach (var save in new[] { first, second })
        {
            save.State = "Completed";
            store.Save(save);
        }
        check(history.Entries.Single(e => e.Record == again.ToString("N")) is { Label: "Saved 2 animations", Files: [var same] } &&
              same.BeforeHash == AnimationPap.Hash([7]) && same.AfterHash == AnimationPap.Hash([9]) && same.BackupName == "20261121T120000-pose.pap",
            "history: two batch saves of one file keep one file in the row, the first save's before and backup and the last save's after");
    }

    private static void Labels(string home, Action<bool, string> check)
    {
        var mods = Path.Combine(home, "Mods");
        string? Label(AnimationEditJournal journal, bool instant = false)
        {
            journal.State = "Completed";
            return HistoryEntries.Animation(null, journal, ModName, instant)?.Label;
        }
        check(Label(InPlace(mods, ModName, "a.pap", [1], [2], operation: AnimationOperation.RepairSkeleton)) == "Repair skeleton" &&
              Label(InPlace(mods, ModName, "b.pap", [1], [2], operation: AnimationOperation.ExcludeBones)) == "Exclude bones" &&
              Label(InPlace(mods, ModName, "c.pap", [1], [2]), instant: true) == "Instant startup",
            "history: repairs, bone exclusions and instant startups are named for what they did");
        var prepared = InPlace(mods, ModName, "d.pap", [1], [2]);
        check(HistoryEntries.Animation(null, prepared, ModName) == null, "history: a save that didn't complete makes no entry");
        var empty = InPlace(mods, ModName, "e.pap", [1], [2]);
        empty.Files.Clear();
        check(Label(empty) == null, "history: a save that wrote no file makes no entry");

        // A face saved into an expression library: its one file is the library's, not one of the journal's files.
        var libraryRoot = Path.Combine(mods, "Face Set");
        var libraryFile = Path.Combine(libraryRoot, "faces", "face_0011aabb.pap");
        Directory.CreateDirectory(Path.GetDirectoryName(libraryFile)!);
        File.WriteAllBytes(libraryFile, [5]);
        var face = new AnimationEditJournal
        {
            Id = Guid.NewGuid(), State = "Completed",
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.Library, "Face Set", false, AnimationOperation.CopyFaces),
            Library = new AnimationLibraryEdit
            {
                ModDirectory = "Face Set", ModRoot = libraryRoot, Name = "Face Set",
                File = new AnimationFileChange("chara/human/c0101/animation/f0001/resident/face.pap", libraryFile, "Face Set", libraryRoot,
                    "faces/face_0011aabb.pap", "", AnimationPap.Hash([5]), "", ""),
            },
        };
        check(HistoryEntries.Animation(null, face, "Face Set") is { Label: "Face library save", Files: [var faceFile] } &&
              faceFile is { BackupTargetId: "", BackupName: "", BeforeHash: "" } &&
              string.Equals(Path.GetFullPath(faceFile.FullPath), Path.GetFullPath(libraryFile), StringComparison.OrdinalIgnoreCase),
            "history: a face library save lists the library's file at the path it wrote");

        // A re-save that deleted an earlier save's slot files lists them as deleted; one still on disk wasn't deleted and isn't listed.
        var resave = InPlace(mods, "Ring Mod", "pose/ring.pap", [1], [2]);
        var folder = resave.Files[0].ModRoot;
        AnimationFileChange Dropped(string relative, bool kept)
        {
            var target = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
            if (kept)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, [3]);
            }
            return new AnimationFileChange("chara/weapon/w1912/obj/body/b0001/model/w1912b0001.mdl", target, resave.Files[0].ModDirectory, folder,
                relative, AnimationPap.Hash([3]), "", Path.Combine(home, "dropped-1.mdl"), "", AddedFor: resave.Files[0].GamePath);
        }
        resave.DroppedFiles = [Dropped("instant_edit/slot_a.mdl", false), Dropped("instant_edit/slot_a.mdl", false), Dropped("instant_edit/slot_b.mdl", true)];
        resave.State = "Completed";
        check(HistoryEntries.Animation(null, resave, "Ring Mod") is { Files: [_, var gone] } &&
              gone is { BeforeHash: var before, AfterHash: "", BackupName: "", BackupTargetId: "" } && before == AnimationPap.Hash([3]) &&
              gone.RelativePath == "instant_edit/slot_a.mdl",
            "history: a re-save lists the slot files it deleted once each, with no backup; one still on disk is left out");

        // A save whose Sounds and effects switch took a silent twin out lists it as deleted, with its store backup.
        var switched = InPlace(mods, "Ring Mod", "pose/twin.pap", [1], [2]);
        var twinTarget = Path.Combine(switched.Files[0].ModRoot, "pose", "twin_silent.pap");
        switched.DroppedTwins = [new AnimationFileChange(switched.Files[0].GamePath, twinTarget, switched.Files[0].ModDirectory, switched.Files[0].ModRoot,
            "pose/twin_silent.pap", AnimationPap.Hash([4]), "", Path.Combine(home, "store", "20261121T120000-twin_silent.pap"), "", Twin: true)];
        switched.State = "Completed";
        check(HistoryEntries.Animation(null, switched, "Ring Mod") is { Files: [_, var twinGone] } &&
              twinGone is { AfterHash: "", BackupName: "20261121T120000-twin_silent.pap", BackupTargetId: "store" } && twinGone.BeforeHash == AnimationPap.Hash([4]),
            "history: a save that took a silent twin out lists it as deleted, with its backup");

        // A save whose new face pack replaced the group's old one lists the old one as deleted; its backup sits beside the journal.
        var replaced = InPlace(mods, "Ring Mod", "pose/faces.pap", [1], [2]);
        var packTarget = Path.Combine(replaced.Files[0].ModRoot, "instant_edit", "faces", "old_pack.pap");
        replaced.DroppedFacePacks = [new AnimationFileChange("chara/human/c0101/animation/f0001/nonresident/ie_5b7e2c91.pap", packTarget,
            replaced.Files[0].ModDirectory, replaced.Files[0].ModRoot, "instant_edit/faces/old_pack.pap", AnimationPap.Hash([6]), "",
            Path.Combine(home, "dropped-2.pap"), "", FacePack: true)];
        replaced.State = "Completed";
        check(HistoryEntries.Animation(null, replaced, "Ring Mod") is { Files: [_, var packGone] } &&
              packGone is { AfterHash: "", BackupName: "", BackupTargetId: "", RelativePath: "instant_edit/faces/old_pack.pap" } &&
              packGone.BeforeHash == AnimationPap.Hash([6]),
            "history: a save that replaced a face pack lists the old one as deleted, with no backup");
    }
}
