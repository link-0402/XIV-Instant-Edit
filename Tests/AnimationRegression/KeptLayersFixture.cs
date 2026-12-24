using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.History;

/// <summary>
/// The records past "Keep for" that stay so a saved clip's layers can be edited again: which ones stay and which are deleted, what is left of
/// one, that nothing offers to undo it, and that it opens as it did before. Everything is in temporary folders.
/// </summary>
internal static class KeptLayersFixture
{
    private const string Pap = "chara/human/c0801/animation/a0001/bt_common/emote/dance.pap";
    private const string StartupPap = "chara/human/c0801/animation/a0001/bt_common/emote/dance_start.pap";
    private const string FacePap = "chara/human/c0801/animation/f0001/nonresident/smile.pap";
    private const ushort Slot = 1912;

    public static void Run(Action<bool, string> check)
    {
        void Case(Action<Bed, Action<bool, string>> run)
        {
            using var bed = new Bed();
            try { run(bed, (ok, name) => check(ok, "kept layers: " + name)); }
            catch (Exception e) { check(false, $"kept layers: {run.Method.Name}: {e.GetType().Name}: {e.Message}"); }
        }
        Case(Stays);
        Case(Reopened);
        Case(FileGoesOrChanges);
        Case(NewerRecordCovers);
        Case(UndoBringsBack);
        Case(UndoBringsPropBack);
        Case(ModsUnreachable);
        Case(OthersExpire);
        Case(Bases);
        Case(OtherHalf);
        Case(CopiesAndAdded);
        Case(Faces);
        Case(Props);
        Case(LaterStarts);
        Case(CutOff);
        Case(CantTell);
        Case(Undos);
    }

    /// <summary>A store and a mods folder of its own, with another mod in it, and the saves a case puts there.</summary>
    private sealed class Bed : IDisposable
    {
        private readonly string home = Path.Combine(Path.GetTempPath(), "ie-kept-layers-" + Guid.NewGuid().ToString("N"));
        public readonly List<string> Warnings = [];
        public string Config => Path.Combine(home, "Config");
        public string Mods => Path.Combine(home, "Mods");
        public string Mod => Path.Combine(Mods, "Ring Poses");
        public Bed()
        {
            Directory.CreateDirectory(Path.Combine(Mods, "Band Poses"));
            Directory.CreateDirectory(Mod);
        }

        public string FolderOf(AnimationEditJournal record) => Path.Combine(Config, "AnimationEdits", record.Id.ToString("N"));
        public bool Has(AnimationEditJournal record) => File.Exists(Path.Combine(FolderOf(record), "journal.json"));
        public string[] FilesOf(AnimationEditJournal record) =>
            [.. Directory.EnumerateFiles(FolderOf(record)).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal)];

        public AnimationFileChange Put(string gamePath, string relative, byte[] bytes, string? addedFor = null, bool twin = false)
        {
            var target = Path.Combine(Mod, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
            return new(gamePath, target, "Ring Poses", Mod, relative, "before", AnimationPap.Hash(bytes), "", "0.staged", AddedFor: addedFor, Twin: twin);
        }

        /// <summary>A finished save with a layer, <paramref name="days"/> old, its file in the mod and its kept motion, staged copy and a backup beside it.</summary>
        public AnimationEditJournal Save(double days, string relative = "files/dance.pap", byte[]? bytes = null, Func<AnimationTimelineEdit, AnimationTimelineEdit>? edit = null,
            Action<AnimationEditJournal>? change = null, AnimationFileChange[]? files = null, AnimationCapture? capture = null, byte[]? motion = null)
        {
            motion ??= [7, 7, 7];
            capture ??= EditAgainFixture.Capture("a", 7, EditAgainFixture.Clip());
            var timeline = new AnimationTimelineEdit(false, 0, null, [EditAgainFixture.Layer()], AnimationPap.Hash(motion));
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
                Timeline: edit?.Invoke(timeline) ?? timeline);
            var record = new AnimationEditJournal
            {
                Id = request.Id, Request = request, State = "Completed", CreatedUtc = DateTime.UtcNow.AddDays(-days),
                Files = [.. files ?? [Put(Pap, relative, bytes ?? [1, 2, 3])]],
            };
            change?.Invoke(record);
            new AnimationJournalStore(Config).Save(record);
            File.WriteAllBytes(Path.Combine(FolderOf(record), AnimationEditService.MotionBaseName), motion);
            File.WriteAllBytes(Path.Combine(FolderOf(record), "0.staged"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(FolderOf(record), "dropped-0"), [4]);
            return record;
        }

        /// <summary>An in-place save over file <paramref name="at"/> of <paramref name="older"/>, as one lands: at a fresh path, the file before it deleted.</summary>
        public AnimationFileChange Over(AnimationEditJournal older, string relative, byte[] bytes, int at = 0)
        {
            var before = older.Files[at];
            File.Delete(before.Target);
            return Put(before.GamePath, relative, bytes) with { BeforeHash = before.AfterHash, RenamedFromRelativePath = before.RelativePath };
        }

        /// <summary>What an undo of <paramref name="record"/> leaves: the older file's bytes back at its path, its own gone, the record undone.</summary>
        public void Undo(AnimationEditJournal record, string relative, byte[] before)
        {
            File.Delete(record.Files[0].Target);
            File.WriteAllBytes(Path.Combine(Mod, relative.Replace('/', Path.DirectorySeparatorChar)), before);
            record.State = "Undone";
            new AnimationJournalStore(Config).Save(record);
        }

        /// <summary>A plugin start: the records its undo paths see, and those kept for their layers.</summary>
        public (IReadOnlyList<AnimationEditJournal> Current, IReadOnlyList<AnimationEditJournal> Kept) Start(int keepDays = 7, Action<AnimationEditJournal>? saved = null)
        {
            var store = new AnimationJournalStore(Config, Warnings.Add, () => TimeSpan.FromDays(keepDays));
            store.Saved += saved;
            var current = store.Load();
            return (current, store.LoadKept(() => current, CancellationToken.None));
        }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(home, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static AnimationTimelineSource Loaded(AnimationEditJournal record, byte[] file, string gamePath = Pap)
    {
        var capture = record.Request.Capture;
        return new(capture, false, capture.Clip, new AnimationResource(gamePath, "dance.pap", AnimationPap.Hash(file)), file, 0, [],
            new TimelineDocument(30, 30, null, [], 1), null);
    }

    private static void Stays(Bed bed, Action<bool, string> check)
    {
        var old = bed.Save(30);
        var young = bed.Save(1, "files/other.pap", [9]);
        var saves = 0;
        var store = new AnimationJournalStore(bed.Config, bed.Warnings.Add);
        check(store.Load().Select(record => record.Id).SequenceEqual([young.Id]) && bed.FilesOf(old).Length == 4,
            "a start reads only the records that aren't past \"Keep for\", and deletes none of the others before their files are looked at");
        var (current, kept) = bed.Start(saved: _ => saves++);
        check(kept.Count == 1 && kept[0].Id == old.Id && kept[0].LayersOnly && current is [{ LayersOnly: false }],
            "a layered save past \"Keep for\" stays while its file is as it wrote it, marked as kept for its layers");
        check(bed.FilesOf(old).SequenceEqual(["journal.json", AnimationEditService.MotionBaseName]) && bed.FilesOf(young).Length == 4,
            "it loses its staged copies and backups, and a younger save none");
        check(saves == 0, "nothing tells the save history about it");
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(bed.FolderOf(old), "journal.json")))!;
        check((bool)json["LayersOnly"]! && (int)json["Version"]! == 3 && json["Request"]!["Timeline"]!["Motion"]!.AsArray().Count == 1 && bed.Warnings.Count == 0,
            "the mark is in its file, whose version and layers are as saved");
        var before = JsonSerializer.SerializeToElement(old.Request, new JsonSerializerOptions { IncludeFields = true });
        check(JsonElement.DeepEquals(before, JsonSerializer.Deserialize<JsonElement>(json["Request"]!.ToJsonString())), "and the rest of the request too");
    }

    private static void Reopened(Bed bed, Action<bool, string> check)
    {
        byte[] file = [1, 2, 3], motion = [5, 6, 7, 8];
        var cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]);
        var record = bed.Save(6, edit: edit => edit with { Cuts = cuts, DurationSeconds = 80 / 30f, MotionBaseHash = AnimationPap.Hash(motion) }, motion: motion);
        (string Document, string Base, string? Hash) Open(AnimationEditJournal journal)
        {
            var loaded = Loaded(journal, file);
            var kept = File.ReadAllBytes(Path.Combine(bed.FolderOf(journal), AnimationEditService.MotionBaseName));
            var again = AnimationEditService.WithSavedEdit(loaded, journal.Request.Timeline!, kept, "print");
            var options = new JsonSerializerOptions { IncludeFields = true };
            return (JsonSerializer.Serialize(again.Document!.Motion, options) + JsonSerializer.Serialize(again.Document.Cuts, options) + again.Document.Length,
                AnimationPap.Hash(again.BaseMotion!), again.BaseHash);
        }
        var young = AnimationEditService.SavedLayersJournal(bed.Start().Current, Loaded(record, file))!;
        var before = Open(young);
        var kept = bed.Start(keepDays: 5).Kept;
        var found = AnimationEditService.SavedLayersJournal(kept, Loaded(record, file));
        check(found is { LayersOnly: true } && !File.Exists(Path.Combine(bed.FolderOf(record), "0.staged")), "the clip's file finds the trimmed record");
        check(Open(found!) == before && before.Base == found!.Request.Timeline!.MotionBaseHash,
            "edited again from it, the clip has the same layers and cuts on the same motion as before it was trimmed");
        check(AnimationEditService.SavedModLayers(kept, [Pap], AnimationPap.Hash(file)) is { Journal: var mod } && mod.Id == record.Id,
            "and Apply preset to a mod finds its layers too");
    }

    private static void FileGoesOrChanges(Bed bed, Action<bool, string> check)
    {
        var gone = bed.Save(30, "files/gone.pap");
        var changed = bed.Save(30, "files/changed.pap");
        var longer = bed.Save(30, "files/longer.pap");
        var renamed = bed.Save(30, "files/renamed.pap");
        File.Delete(gone.Files[0].Target);
        File.WriteAllBytes(changed.Files[0].Target, [3, 2, 1]);
        File.WriteAllBytes(longer.Files[0].Target, [1, 2, 3, 4]);
        File.Move(renamed.Files[0].Target, renamed.Files[0].Target + ".ie12345678.pap");
        var (_, kept) = bed.Start();
        check(kept.Count == 0 && new[] { gone, changed, longer, renamed }.All(record => !Directory.Exists(bed.FolderOf(record))),
            "a save whose file is gone, was changed or was renamed expires, folder and all");

        var mod = bed.Save(30);
        Directory.Move(bed.Mod, bed.Mod + " 2");
        check(bed.Start().Kept.Count == 0 && !bed.Has(mod), "and so does one whose mod was deleted or renamed, while the mods folder is there");
    }

    private static void NewerRecordCovers(Bed bed, Action<bool, string> check)
    {
        var oldest = bed.Save(40);
        var older = bed.Save(30);
        check(bed.Start().Kept.Select(record => record.Id).SequenceEqual([older.Id]) && !bed.Has(oldest), "of two old saves of one file, only the newer stays");
        var plain = bed.Save(2, edit: edit => edit with { Motion = [], MotionBaseHash = null });
        var noBase = bed.Save(1);
        File.Delete(Path.Combine(bed.FolderOf(noBase), AnimationEditService.MotionBaseName));
        check(bed.Start().Kept.Count == 1 && bed.Has(older), "a newer one without layers, or without its motion from before, doesn't take its place");
        var elsewhere = bed.Save(1, capture: EditAgainFixture.Capture("b", 7, EditAgainFixture.Clip(), collection: Guid.NewGuid()));
        check(bed.Start().Kept.Count == 1, "nor one saved in another collection, whose clip it isn't");
        var young = bed.Save(0.5);
        check(bed.Start() is { Kept.Count: 0, Current.Count: 4 } && !bed.Has(older) && new[] { plain, noBase, elsewhere, young }.All(bed.Has),
            "a newer save with its layers does, also while it is still young");
    }

    /// <summary>An in-place save deletes the file of the one before it, and its undo writes that file back: until then the older record can't go.</summary>
    private static void UndoBringsBack(Bed bed, Action<bool, string> check)
    {
        byte[] bytes = [1, 2, 3];
        var old = bed.Save(30, "files/a.pap", bytes);
        var young = bed.Save(1, files: [bed.Over(old, "files/a.ie11111111.pap", [4, 5])]);
        check(bed.Start() is { Kept: [{ LayersOnly: true } one], Current: [var other] } && one.Id == old.Id && other.Id == young.Id,
            "an old save stays while a younger one's undo can still write its file back");
        bed.Undo(young, "files/a.pap", bytes);
        var (current, kept) = bed.Start();
        check(AnimationEditService.SavedLayersJournal([.. current, .. kept], Loaded(old, bytes))?.Id == old.Id, "and once that is undone, the clip gets its layers back");
        File.Delete(old.Files[0].Target);
        check(bed.Start().Kept.Count == 0 && !bed.Has(old), "an undone save holds nothing any more: the old one goes with its file");

        old = bed.Save(30, "files/b.pap", bytes);
        var unfinished = bed.Save(1, files: [bed.Over(old, "files/b.ie11111111.pap", [4, 5])], change: record => record.State = "RecoveryRequired");
        check(bed.Start().Kept.Count == 1 && bed.Has(old) && bed.Has(unfinished), "one that didn't finish holds it too, as recovering it does the same");

        old = bed.Save(30, "files/c.pap", bytes);
        var expired = bed.Save(20, files: [bed.Over(old, "files/c.ie11111111.pap", [4, 5])]);
        check(bed.Start().Kept.Any(record => record.Id == expired.Id) && !bed.Has(old), "once the younger save is past \"Keep for\" too, the old one goes and the younger stays for its own file");

        old = bed.Save(30, "files/d.pap", bytes);
        var written = bed.Save(1, files: [bed.Put(Pap, "files/d.pap", [6, 6]) with { BeforeHash = old.Files[0].AfterHash }]);
        check(bed.Start().Kept.Any(record => record.Id == old.Id) && bed.Has(written), "so for a younger save written over the file at the same path");
        old = bed.Save(30, "files/e.pap", bytes);
        bed.Save(1, files: [bed.Put(Pap, "files/e.pap", bytes) with { BeforeHash = old.Files[0].AfterHash }]);
        check(bed.Start().Kept.Any(record => record.Id == old.Id), "and one that wrote the same bytes doesn't take its place while it can be undone");

        // A save made while the records are still being read: the list is asked again for each file.
        old = bed.Save(30, "files/f.pap", bytes);
        var store = new AnimationJournalStore(bed.Config);
        var saving = new AnimationEditJournal { Id = Guid.NewGuid(), State = "Committing", Files = [bed.Over(old, "files/f.ie11111111.pap", [4, 5])] };
        var asked = 0;
        check(store.LoadKept(() => asked++ == 0 ? [] : [saving], CancellationToken.None).Any(record => record.Id == old.Id), "nor does a save made meanwhile lose it");
    }

    private static void UndoBringsPropBack(Bed bed, Action<bool, string> check)
    {
        AnimationEditJournal Prop(string folder)
        {
            var slot = bed.Put(GearPropSlots.PapPath(Slot), folder + "/weapon.pap", [6, 6], addedFor: Pap);
            return bed.Save(30, files: [bed.Put(Pap, folder + "/dance.pap", [1, 2, 3]), slot], edit: edit => edit with
            {
                PropFileHashes = ImmutableDictionary<ushort, string>.Empty.Add(Slot, slot.AfterHash),
            });
        }
        var renamed = Prop("a");
        bed.Save(1, files: [bed.Over(renamed, "a/dance.ie11111111.pap", [4, 5]), bed.Over(renamed, "a/weapon.ie11111111.pap", [7, 7], at: 1)]);
        var dropped = Prop("b");
        bed.Save(1, files: [bed.Over(dropped, "b/dance.ie11111111.pap", [4, 5])],
            change: record => record.DroppedFiles = [dropped.Files[1] with { BeforeHash = dropped.Files[1].AfterHash, AfterHash = "" }]);
        File.Delete(dropped.Files[1].Target);
        check(bed.Start().Kept.Count == 2, "a prop's file a younger save replaced or took out holds the old save as the clip's does");
    }

    private static void ModsUnreachable(Bed bed, Action<bool, string> check)
    {
        var record = bed.Save(30);
        var away = bed.Mods + " away";
        Directory.Move(bed.Mods, away);
        var (_, kept) = bed.Start();
        check(kept is [{ LayersOnly: true, KeptFiles.Count: 0 }] && bed.Has(record), "a missing mods folder keeps the record: nothing says its file changed");
        check(bed.Start().Kept.Count == 1, "at every start");
        Directory.CreateDirectory(bed.Mods);
        check(bed.Start().Kept.Count == 1 && bed.Has(record), "so does an empty one, as a drive's mount point or a library that moved leaves");
        Directory.Delete(bed.Mods);
        Directory.Move(away, bed.Mods);
        check(bed.Start().Kept is [{ KeptFiles.Count: 1 }], "back again, its file is found unchanged");
        File.WriteAllBytes(record.Files[0].Target, [3, 2, 1]);
        check(bed.Start().Kept.Count == 0 && !bed.Has(record), "and once it is changed there, the record goes");
    }

    private static void OthersExpire(Bed bed, Action<bool, string> check)
    {
        AnimationEditJournal[] records =
        [
            bed.Save(30, "files/plain.pap", edit: edit => edit with { Motion = [] }),
            bed.Save(30, "files/undone.pap", change: record => record.State = "Undone"),
            bed.Save(30, "files/not-saved.pap", change: record => record.State = "FilesUndone"),
            bed.Save(30, "files/unfinished.pap", change: record => record.State = "Committing"),
            bed.Save(30, "files/recovery.pap", change: record => record.State = "RecoveryRequired"),
            bed.Save(30, "files/no-base.pap", edit: edit => edit with { MotionBaseHash = null }),
            bed.Save(30, "files/bones.pap", change: record => record.Request = record.Request with { ExcludedBones = ["j_kubi"] }),
            bed.Save(30, "files/repair.pap", change: record => record.Request = record.Request with { RepairTarget = SkeletonStandard.Ivcs }),
            bed.Save(30, "files/library.pap", change: record => record.Request = record.Request with { Operation = AnimationOperation.CopyFaces, Timeline = null }),
        ];
        check(bed.Start().Kept.Count == 0 && records.All(record => !Directory.Exists(bed.FolderOf(record))),
            "a save without layers, undone, unfinished, with bones left out or repaired, or of a library face expires as before");
        check(records.All(record => record.Files.All(file => File.Exists(file.Target))), "and no mod file is touched");
    }

    private static void Bases(Bed bed, Action<bool, string> check)
    {
        var missing = bed.Save(30, "files/missing.pap");
        File.Delete(Path.Combine(bed.FolderOf(missing), AnimationEditService.MotionBaseName));
        var damaged = bed.Save(30, "files/damaged.pap");
        File.WriteAllBytes(Path.Combine(bed.FolderOf(damaged), AnimationEditService.MotionBaseName), [0]);
        check(bed.Start().Kept.Count == 0 && !bed.Has(missing) && !bed.Has(damaged), "a save whose motion from before it is gone or damaged can't be opened again, so it expires");
    }

    private static void OtherHalf(Bed bed, Action<bool, string> check)
    {
        var capture = EditAgainFixture.Capture("a", 7, EditAgainFixture.Clip(), EditAgainFixture.Clip("start", path: StartupPap));
        AnimationFileChange[] Pair(string folder) => [bed.Put(Pap, folder + "/dance.pap", [1, 2, 3]), bed.Put(StartupPap, folder + "/dance_start.pap", [4, 5, 6])];
        var loop = bed.Save(30, files: Pair("a"), capture: capture);
        var startup = bed.Save(31, files: Pair("b"), capture: capture, edit: edit => edit with { Startup = true });
        check(bed.Start().Kept.Select(record => record.Id).SequenceEqual([loop.Id, startup.Id]), "a new mod's loop and its startup each keep the save that has their layers");
        File.Delete(loop.Files[0].Target);
        File.Delete(startup.Files[1].Target);
        check(bed.Start().Kept.Count == 0, "the other half alone, carried along as it was, keeps none");
    }

    private static void CopiesAndAdded(Bed bed, Action<bool, string> check)
    {
        const string race = "chara/human/c0101/animation/a0001/bt_common/emote/dance.pap", pair = "chara/human/c0801/animation/a0001/bt_common/emote/dance_no_target.pap";
        var record = bed.Save(30, files: [bed.Put(Pap, "files/dance.pap", [1, 2, 3]), bed.Put(race, "files/race.pap", [4]), bed.Put(pair, "files/pair.pap", [5]),
            bed.Put(Pap, "files/twin.pap", [6], twin: true), bed.Put("sound/ring.scd", "files/ring.scd", [8], addedFor: Pap)],
            edit: edit => edit with { RaceCopies = [race], NoTargetPair = pair });
        check(bed.Start().Kept.Count == 1, "an All races save stays for the file it edited");
        File.Delete(record.Files[0].Target);
        check(bed.Start().Kept.Count == 0 && !bed.Has(record), "its race copies, no-target pair, silent twin and added sounds alone don't keep it: none can be opened with its layers");
    }

    private static void Faces(Bed bed, Action<bool, string> check)
    {
        var record = bed.Save(30, files: [bed.Put("chara/action/facial/pose/smile.tmb", "files/smile.tmb", [1]), bed.Put(FacePap, "files/smile.pap", [2, 2])],
            edit: edit => edit with { Face = new AnimationFaceEdit(FacePap, 0, "smile", 0, 10, 10, "print") });
        File.WriteAllBytes(record.Files[0].Target, [9]);
        check(bed.Start().Kept.Count == 1, "a face's save stays for the face's file, whatever the timeline beside it");
        Directory.Move(bed.Mod, bed.Mod + " 2");
        check(bed.Start().Kept.Count == 0 && !bed.Has(record), "and goes with its mod's folder, while the mods folder is there");
        Directory.Move(bed.Mod + " 2", bed.Mod);

        // Many faces share one file, each save of one at a fresh path: a face is found in it by its own binding (EditAgainFileProblem).
        AnimationEditJournal Face(double days, AnimationFileChange file, int entry) =>
            bed.Save(days, files: [file], edit: edit => edit with { EntryIndex = entry, Face = new AnimationFaceEdit(FacePap, entry, "face", 0, 10, 10, "print " + file.AfterHash) });
        var smile = Face(40, bed.Put(FacePap, "files/face.pap", [2, 2]), 0);
        var wink = Face(30, bed.Over(smile, "files/face.ie11111111.pap", [3, 3]), 1);
        check(bed.Start().Kept.Select(kept => kept.Id).SequenceEqual([wink.Id, smile.Id]) && bed.Start().Kept.Count == 2,
            "another face saved into the same file leaves the first one's layers");
        var again = Face(20, bed.Over(wink, "files/face.ie22222222.pap", [4, 4]), 0);
        check(bed.Start().Kept.Select(kept => kept.Id).SequenceEqual([again.Id, wink.Id]) && !bed.Has(smile), "the same face saved again takes the older one's place");
        var young = Face(1, bed.Over(again, "files/face.ie33333333.pap", [5, 5]), 1);
        check(bed.Start().Kept.Count == 2 && bed.Has(wink), "but not while it can be undone, which brings the face before it back");
        check(bed.Start(keepDays: 0) is { Current.Count: 0, Kept.Count: 2 } && bed.Has(young) && !bed.Has(wink), "only once it is past \"Keep for\"");
        Directory.Delete(bed.Mod, true);
        check(bed.Start().Kept.Count == 0, "all go with the mod's folder");
    }

    private static void Props(Bed bed, Action<bool, string> check)
    {
        var motion = ImmutableDictionary<ushort, PropMotion>.Empty.Add(Slot, new PropMotion(PropBase.AsSaved, [PropMotionFixture.Layer("m9")]));
        AnimationEditJournal Prop(string folder, bool withBase = true)
        {
            var slot = bed.Put(GearPropSlots.PapPath(Slot), folder + "/weapon.pap", [6, 6], addedFor: Pap);
            var record = bed.Save(30, files: [bed.Put(Pap, folder + "/dance.pap", [1, 2, 3]), slot], edit: edit => edit with
            {
                Motion = [], PropMotion = motion, PropBaseHashes = ImmutableDictionary<ushort, string>.Empty.Add(Slot, AnimationPap.Hash([8])),
                PropFileHashes = ImmutableDictionary<ushort, string>.Empty.Add(Slot, slot.AfterHash),
            });
            if (withBase) File.WriteAllBytes(Path.Combine(bed.FolderOf(record), AnimationEditService.PropBaseName(Slot)), [8]);
            return record;
        }
        var kept = Prop("a");
        var noBase = Prop("b", withBase: false);
        check(bed.Start().Kept.Select(record => record.Id).SequenceEqual([kept.Id]) && !bed.Has(noBase),
            "a save of a prop's layers stays with the prop's motion from before it, and goes without");
        check(bed.FilesOf(kept).SequenceEqual(["journal.json", AnimationEditService.MotionBaseName, AnimationEditService.PropBaseName(Slot)]), "which trimming leaves there");
        File.WriteAllBytes(kept.Files[1].Target, [7, 7]);
        check(bed.Start().Kept.Count == 0, "it goes once the prop's file changed, though the clip's didn't");
    }

    private static void LaterStarts(Bed bed, Action<bool, string> check)
    {
        var record = bed.Save(30);
        var target = record.Files[0].Target;
        var path = Path.Combine(bed.FolderOf(record), "journal.json");
        bed.Start();
        var written = File.GetLastWriteTimeUtc(path);
        var date = File.GetLastWriteTimeUtc(target);
        check(bed.Start().Kept.Count == 1 && File.GetLastWriteTimeUtc(path) == written, "a later start finds it unchanged and writes nothing");
        File.WriteAllBytes(target, [3, 2, 1]);
        File.SetLastWriteTimeUtc(target, date);
        check(bed.Start().Kept.Count == 1, "a file of the same length and date isn't read again");
        File.WriteAllBytes(target, [1, 2, 3]);
        File.SetLastWriteTimeUtc(target, date.AddHours(1));
        check(bed.Start().Kept is [{ KeptFiles: [{ } stamp] }] && stamp.WrittenUtc == date.AddHours(1), "one of another date is, and stays while it holds the same");
        var (current, kept) = bed.Start(keepDays: 365);
        check(current.Count == 0 && kept is [{ LayersOnly: true }], "raising \"Keep for\" doesn't bring its undo back: its backups are gone");
        File.WriteAllBytes(target, [1, 2, 3, 4]);
        check(bed.Start(keepDays: 365).Kept.Count == 0, "and it still goes with its file");
    }

    private static void CutOff(Bed bed, Action<bool, string> check)
    {
        // Marked, then stopped before its files were deleted.
        var record = bed.Save(30);
        bed.Start();
        File.WriteAllBytes(Path.Combine(bed.FolderOf(record), "0.staged"), [1]);
        var store = new AnimationJournalStore(bed.Config, retention: () => TimeSpan.FromDays(365));
        check(store.Load().Count == 0, "a record marked but not trimmed is no record to undo, whatever \"Keep for\" says");
        check(bed.Start().Kept.Count == 1 && bed.FilesOf(record).SequenceEqual(["journal.json", AnimationEditService.MotionBaseName]), "and the next start finishes the trim");

        // The mark can't be written: nothing is deleted, and it still can't be undone.
        var locked = bed.Save(30, "files/locked.pap");
        using (new FileStream(Path.Combine(bed.FolderOf(locked), "journal.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            check(bed.Start().Kept.Any(kept => kept.Id == locked.Id && kept.LayersOnly) && bed.FilesOf(locked).Length == 4 && bed.Warnings.Count == 1,
                "a record whose mark can't be written keeps all its files, and is kept for its layers alone");

        // A deletion that stops part-way: a file in the folder is open.
        File.Delete(locked.Files[0].Target);
        using (new FileStream(Path.Combine(bed.FolderOf(locked), "0.staged"), FileMode.Open, FileAccess.Read, FileShare.Read))
            bed.Start();
        check(Directory.Exists(bed.FolderOf(locked)) && !bed.Has(locked), "a deletion cut off part-way leaves no record, only a folder the clean-up takes later");

        var stopped = bed.Save(30, "files/stopped.pap");
        var stopping = new AnimationJournalStore(bed.Config);
        try
        {
            stopping.LoadKept(() => [], new CancellationToken(true));
            check(false, "a stopped read ends");
        }
        catch (OperationCanceledException) { check(bed.FilesOf(stopped).Length == 4, "the plugin unloading stops it before the next record"); }
    }

    private static void CantTell(Bed bed, Action<bool, string> check)
    {
        var newer = bed.Save(30, "files/newer.pap");
        var path = Path.Combine(bed.FolderOf(newer), "journal.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"Version\":3", "\"Version\":99"));
        var broken = bed.Save(30, "files/broken.pap");
        File.WriteAllText(Path.Combine(bed.FolderOf(broken), "journal.json"), "{ \"CreatedUtc\": \"2026-01-01T00:00:00Z\", \"Files\": 3 }");
        check(bed.Start().Kept.Count == 0 && bed.Has(newer) && bed.Has(broken) && bed.Warnings.Count == 2, "a record a newer build wrote, or that can't be read, is left alone");
        var open = bed.Save(30, "files/open.pap");
        using (new FileStream(open.Files[0].Target, FileMode.Open, FileAccess.Read, FileShare.None))
            check(bed.Start().Kept.Any(record => record.Id == open.Id), "one whose file can't be opened just now stays");
    }

    private static void Undos(Bed bed, Action<bool, string> check)
    {
        var batch = Guid.NewGuid();
        void InBatch(AnimationEditJournal record) => record.Request = record.Request with { Batch = batch };
        var old = bed.Save(30, change: InBatch);
        var young = bed.Save(1, "files/other.pap", [9], change: InBatch);
        var (current, kept) = bed.Start();
        AnimationEditJournal[] all = [.. current, .. kept];
        var file = File.ReadAllBytes(old.Files[0].Target);
        string? refused = null;
        try
        {
            new AnimationCommitService(null!, null!, new ModelBackupStore(bed.Config), new AnimationJournalStore(bed.Config)).UndoFilesAsync(kept[0]).GetAwaiter().GetResult();
        }
        catch (IOException e) { refused = e.Message; }
        check(refused != null && kept[0].State == "Completed" && File.ReadAllBytes(old.Files[0].Target).SequenceEqual(file),
            "undoing a record kept for its layers is refused as expired, and changes nothing");
        check(all.Length == 2 && AnimationEditService.BatchJournals(all, batch).Select(record => record.Id).SequenceEqual([young.Id]), "its batch's undo leaves it out");
        var undone = current[0];
        undone.State = "Undone";
        check(AnimationHistory.Change(undone, all, false, DateTimeOffset.UtcNow) != null, "and the batch's row is undone without it");
    }
}
