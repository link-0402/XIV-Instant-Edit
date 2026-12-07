using System.Text.Json.Nodes;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Ui;
using InstantEdit.Ui.SoundLibrary;

/// <summary>The Sound library window's core: reading a library's sounds, pending changes with undo, the save planner, the writer and its undo.</summary>
internal static class SoundLibraryFixture
{
    private const string Library = "Spell Pack";
    private const string A = "sound/spellpack/a.scd", B = "sound/spellpack/b.scd", C = "sound/spellpack/c.scd", D = "sound/spellpack/d.scd";
    private const string Rain = "sound/spellpack/rain.scd", Thunder = "sound/spellpack/thunder_set.scd", Old = "sound/spellpack/old_rain.scd";
    private const string Fresh = "sound/spellpack/fresh/new_sound.scd";
    private static string _base = "";
    private static int _made;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        _base = Path.Combine(Path.GetTempPath(), "ie-sound-library-" + Guid.NewGuid().ToString("N"));
        try
        {
            Reads(check);
            Edits(check);
            Plans(check);
            Writes(check);
            Undoes(check);
        }
        finally
        {
            try { Directory.Delete(_base, true); } catch (IOException) { }
        }
    }

    private static void Reads(Action<bool, string> check)
    {
        var a = ScdModelFixture.RandomSet(3);
        var root = MakeLibrary(Map(A, "vfx/x.avfx", "sound/spellpack/gone.scd", "sound/spellpack/0first.scd"),
            new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel("vfx/x.avfx")] = [1, 2], [Rel("sound/spellpack/0first.scd")] = [3] });
        var read = Read(root);
        check(read is { Problem: null, Files: [{ GamePath: "sound/spellpack/0first.scd" }, { GamePath: A, Block: SoundLibraryBlock.None } file] } &&
              file.Hash == AnimationPap.Hash(a) && file.RelativePath == Rel(A) && file.FullPath == Path.Combine(root, "sound", "spellpack", "a.scd"),
            "ReadListsDefaultSounds: the .scd files mapped to a file on disk, sorted by path, with their hashes; effects and missing files left out");

        var options = new JsonArray(Group("Variant", new JsonObject { [B] = "opt\\b.scd", [A] = Rel(A) }));
        root = MakeLibrary(Map(A, C), new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(C)] = [4], ["opt\\b.scd"] = [5] }, options);
        read = Read(root);
        check(read.Files.FirstOrDefault(f => f.GamePath == B) is { Block: SoundLibraryBlock.InOptions, RelativePath: "opt\\b.scd" } &&
              read.Files.FirstOrDefault(f => f.GamePath == A) is { Block: SoundLibraryBlock.InOptions } &&
              read.Files.FirstOrDefault(f => f.GamePath == C) is { Block: SoundLibraryBlock.None },
            "ReadMarksOptions: a sound only in an option, or in an option too, can't be changed; one only in the default files can");

        root = MakeLibrary(new JsonObject { [C] = Rel(C), [D] = Rel(C) }, new Dictionary<string, byte[]> { [Rel(C)] = a });
        check(Read(root).Files is [{ GamePath: C, Block: SoundLibraryBlock.Shared }, { GamePath: D, Block: SoundLibraryBlock.Shared }],
            "ReadMarksShared: two paths mapping one file are both shared");
        root = MakeLibrary(new JsonObject { [C] = Rel(C), ["sound/spellpack/c.bak"] = Rel(C) }, new Dictionary<string, byte[]> { [Rel(C)] = a });
        check(Read(root).Files is [{ GamePath: C, Block: SoundLibraryBlock.Shared }],
            "ReadMarksShared: a file another path maps too is shared, even when that path isn't listed");

        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = a });
        var metaPath = Path.Combine(root, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        meta["FileVersion"] = 3;
        File.WriteAllText(metaPath, meta.ToJsonString());
        check(Read(root) is { Problem: "Open Spell Pack in Penumbra once to update it.", Files.IsEmpty: true }, "ReadRefusesVersion3");
        check(Read(Path.Combine(_base, "missing", Library)) is { Problem: "Spell Pack isn't installed.", Files.IsEmpty: true }, "ReadMissingRoot");
    }

    private static void Edits(Action<bool, string> check)
    {
        var a = ScdModelFixture.RandomSet(3);
        var rain = ScdModelFixture.RandomSet(2);
        var root = MakeLibrary(Map(A, Rain), new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(Rain)] = rain });
        var key = new TimelineSoundKey(A, 0);
        var initial = TimelineSoundEdits.Initial(ScdModel.Read(a), 0);

        var edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.SetEdit(key, initial);
        check(!edits.CanUndo && !edits.Dirty && edits.Footer() == "No changes.", "EditsSameEditNoStep: the file's own edit on a clean model adds no step");

        var louder = initial with { Volume = 0.5f };
        var quieter = initial with { Volume = 0.25f };
        var revision = edits.Revision;
        edits.SetEdit(key, louder);
        edits.SetEdit(key, louder with { });
        edits.SetEdit(key, quieter);
        edits.Undo();
        var first = edits.Edits.GetValueOrDefault(key)?.Equals(louder) == true;
        edits.Redo();
        var second = edits.Edits.GetValueOrDefault(key)?.Equals(quieter) == true;
        edits.Undo();
        edits.Undo();
        check(first && second && !edits.CanUndo && edits.CanRedo && edits.Edits.Count == 0 && !edits.Dirty && edits.Revision > revision,
            "EditsUndoRedo: undo gives the first edit, redo the second, the same edit again adds no step, two undos reach the start");

        var grouped = new SoundLibraryEdits(Read(root), _ => false);
        grouped.BeginGroup();
        foreach (var volume in new[] { 0.5f, 0.4f, 0.3f })
            grouped.SetEdit(key, initial with { Volume = volume });
        grouped.EndGroup();
        var oneStep = grouped.CanUndo && grouped.Edits[key].Volume == 0.3f;
        grouped.Undo();
        check(oneStep && !grouped.Edits.ContainsKey(key) && !grouped.CanUndo, "EditsGroupIsOneStep: a drag of three changes is one undo step");
        grouped.BeginGroup();
        grouped.SetEdit(key, louder);
        grouped.SetEdit(key, initial);
        grouped.EndGroup();
        check(!grouped.CanUndo && !grouped.Dirty, "EditsGroupIsOneStep: a drag that comes back where it started leaves no step");

        var plain = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = a });
        var adding = new SoundLibraryEdits(Read(plain), path => path == "sound/spellpack/storm.scd");
        var rain1 = adding.StartAdd("Rain.wav");
        var rain2 = adding.StartAdd("Rain.wav");
        check(rain1 == Rain && rain2 == "sound/spellpack/rain_2.scd" && adding.StartAdd("Storm.ogg") == "sound/spellpack/storm_2.scd",
            "AddsTakeFreePaths: two drops of one name get _2, a game file's path is taken too");
        var template = AudioFixture.Template();
        adding.FinishAdd(rain1, template);
        adding.FailAdd(rain2, "Rain.wav could not be imported.");
        adding.FinishAdd(rain2, template);
        adding.Remove("sound/spellpack/storm_2.scd");
        check(adding.Added is [{ GamePath: Rain, SourceName: "Rain.wav", Error: null } done, { Bytes: null, Error: "Rain.wav could not be imported." }] &&
              ReferenceEquals(done.Bytes, template) && adding.Footer() == "1 new sound.",
            "AddsTakeFreePaths: a finished add has its sound, a failed one its reason and no late sound, and a failed one isn't counted");
        var failedOnly = new SoundLibraryEdits(Read(plain), _ => false);
        failedOnly.FailAdd(failedOnly.StartAdd("bad.wav"), "bad.wav could not be imported.");
        check(!failedOnly.Dirty && failedOnly.Footer() == "No changes.", "EditsFailedAddNotDirty: only a failed add leaves nothing to save or discard");

        var kept = new SoundLibraryEdits(Read(plain), _ => false);
        var converting = kept.StartAdd("Wind.wav");
        kept.SetEdit(key, louder);
        kept.FinishAdd(converting, template);
        kept.Undo();
        var afterEditUndone = kept.Added is [{ Bytes: not null }];
        kept.Undo();
        var gone = kept.Added.Count == 0;
        kept.Redo();
        check(afterEditUndone && gone && kept.Added is [{ Bytes: not null }], "EditsUndoKeepsConverted: undo and redo keep a finished conversion");

        var removing = new SoundLibraryEdits(Read(root), _ => false);
        removing.Remove(Rain);
        check(removing.StartAdd("rain.ogg") == "sound/spellpack/rain_2.scd" && removing.Removed.Contains(Rain), "RemovedPathStaysTaken: a file marked for removal keeps its path");
        removing.Keep(Rain);
        check(removing.Removed.Count == 0 && removing.CanUndo, "RemovedPathStaysTaken: Keep it takes the mark back");

        var renaming = new SoundLibraryEdits(Read(plain), _ => false);
        var added = renaming.StartAdd("x.wav");
        renaming.FinishAdd(added, template);
        var addedInitial = TimelineSoundEdits.Initial(ScdModel.Read(template), 0);
        renaming.SetEdit(new TimelineSoundKey(added, 0), addedInitial with { Volume = 0.5f });
        check(renaming.Rename(added, A) == "sound/spellpack/a.scd is already in use." &&
              renaming.Rename(added, "sound/spellpack/bad name.scd") == "The file name cannot be used in a game path." &&
              renaming.Rename(added, "sound/spellpack/x.ogg") == "The file name cannot be used in a game path.",
            "RenameRefusesTaken: a taken path, an unsafe one and one that isn't an .scd are refused");
        var moved = renaming.Rename(added, " Sound\\SpellPack\\Fresh.scd ");
        check(moved == null && renaming.Added is [{ GamePath: "sound/spellpack/fresh.scd", Bytes: not null }] &&
              renaming.Edits.ContainsKey(new TimelineSoundKey("sound/spellpack/fresh.scd", 0)) && !renaming.Edits.ContainsKey(new TimelineSoundKey(added, 0)),
            "RenameRefusesTaken: a free path moves the new sound and its edits");
        renaming.Undo();
        check(renaming.Added is [{ GamePath: var back }] && back == added, "RenameRefusesTaken: undo moves it back");

        // The window's own copy of the file, not the file on disk, tells what changes nothing; while it isn't read, it is asked again.
        var elsewhere = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = ScdModelFixture.RandomSet(4) });
        var given = new SoundLibraryEdits(Read(elsewhere), _ => false, _ => a);
        given.SetEdit(key, initial);
        byte[]? notYet = null;
        var waiting = new SoundLibraryEdits(Read(elsewhere), _ => false, _ => notYet);
        waiting.SetEdit(key, initial);
        var stepped = waiting.Dirty;
        notYet = a;
        waiting.SetEdit(key, louder);
        waiting.SetEdit(key, initial);
        check(!given.CanUndo && !given.Dirty && stepped && !waiting.Dirty,
            "EditsTakeWindowBytes: the window's bytes tell the file's own edit, and bytes not read yet are asked for again");

        var footer = new SoundLibraryEdits(Read(root), _ => false);
        footer.SetEdit(key, louder);
        footer.FinishAdd(footer.StartAdd("new.wav"), template);
        footer.Remove(Rain);
        check(footer.Footer() == "1 file changed, 1 new sound, 1 to remove.", $"FooterCounts: changed, new, to remove ({footer.Footer()})");
        footer.SetEdit(new TimelineSoundKey(Rain, 0), TimelineSoundEdits.Initial(ScdModel.Read(rain), 0) with { Volume = 0.5f });
        footer.Keep(Rain);
        footer.Remove("sound/spellpack/new.scd");
        footer.Remove(A);
        check(footer.Footer() == "1 file changed, 1 to remove.", $"FooterCounts: a removed file's edits don't count ({footer.Footer()})");
        footer.Revert(Read(root));
        check(!footer.Dirty && !footer.CanUndo && !footer.CanRedo && footer.Footer() == "No changes." && footer.Added.Count == 0, "Revert drops everything");
    }

    private static void Plans(Action<bool, string> check)
    {
        // The user's example: a random set of 17, its 17th removed and Even chances, saved and read back.
        var set = Seventeen();
        var root = MakeLibrary(Map(Thunder), new Dictionary<string, byte[]> { [Rel(Thunder)] = set });
        var contents = Read(root);
        var edits = new SoundLibraryEdits(contents, _ => false);
        var initial = TimelineSoundEdits.Initial(ScdModel.Read(set), 0);
        var even = TimelineWindowViews.EvenShares(16);
        edits.SetEdit(new TimelineSoundKey(Thunder, 0), initial with { Alternatives = [.. initial.Alternatives.Take(16).Select((alternative, i) => alternative with { Share = even[i] })] });
        var plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        var model = plan.Writes is [{ Kind: SoundLibraryWriteKind.Overwrite, Bytes: { } bytes }] ? ScdModel.Read(bytes) : null;
        check(initial.Alternatives.Length == 17 && model is not null && model.Sounds[0].Entries.Count == 16 && ScdEdits.Shares(model.Sounds[0]) is { Nothing: 0 } shares &&
              shares.Shares.Sum() == 100 && plan.Question.SequenceEqual(["thunder_set: changed"]) && plan.Refusals.IsEmpty && plan.Writes[0].BeforeHash == AnimationPap.Hash(set),
            "PlanUserExample: 17 sounds less the 17th with even chances is one overwrite of 16 adding up to 100%, and the question names it");
        var saved = SoundLibraryWriter.Write(contents, plan, relative => Copy(root, relative));
        check(saved.Error == null && Read(root).Files is [{ } back] && ScdModel.Read(File.ReadAllBytes(back.FullPath)).Sounds[0].Entries.Count == 16,
            $"PlanUserExample: written into the library and read back with 16 sounds ({saved.Error})");

        var two = ScdModelFixture.TwoSoundsSharingAudio().Write();
        var twoModel = ScdModel.Read(two);
        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = two });
        edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.SetEdit(new TimelineSoundKey(A, 1), TimelineSoundEdits.Initial(twoModel, 1) with { Volume = 0.25f });
        edits.SetEdit(new TimelineSoundKey(A, 0), TimelineSoundEdits.Initial(twoModel, 0) with { Volume = 0.5f });
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Overwrite, Bytes: { } chained }] && ScdModel.Read(chained).Sounds is [{ Volume: 0.5f }, { Volume: 0.25f }],
            "TwoEntriesChain: a file with both sounds edited writes both edits");

        var a = ScdModelFixture.RandomSet(3);
        var template = AudioFixture.Template();
        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = a });
        edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.FinishAdd(edits.StartAdd("rain.wav"), template);
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Add, GamePath: Rain, RelativePath: "sound\\spellpack\\rain.scd", BeforeHash: "", Bytes: var addedBytes }] &&
              ReferenceEquals(addedBytes, template) && plan.Question.IsEmpty && plan.Refusals.IsEmpty,
            "PlanOnlyAddsNoQuestion: a new sound is one add at its game path, and asks nothing");
        edits.StartAdd("wind.wav");
        edits.FailAdd(edits.StartAdd("hail.wav"), "hail.wav could not be imported.");
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        check(plan.Refusals.SequenceEqual(["Wait for wind to finish converting."]) && plan.Writes.Length == 1, "PlanConvertingRefused: an add still converting refuses, a failed one is left out");

        root = MakeLibrary(new JsonObject { [A] = Rel(A), [C] = Rel(C), [D] = Rel(C) }, new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(C)] = a });
        edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.Remove(C);
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Unmap, GamePath: C, Bytes: null }] && plan.Question.SequenceEqual(["c: removed"]) && plan.Refusals.IsEmpty,
            "PlanSharedRemoveUnmaps: removing a shared file takes out only its path");
        edits.SetEdit(new TimelineSoundKey(D, 0), TimelineSoundEdits.Initial(ScdModel.Read(a), 0) with { Volume = 0.5f });
        check(SoundLibraryPlanner.Build(edits, File.ReadAllBytes).Refusals.SequenceEqual(["d is shared with other paths in Spell Pack, so it can't be changed here."]),
            "PlanSharedRemoveUnmaps: editing a shared file is refused");

        root = MakeLibrary(new JsonObject { [A] = Rel(A), [C] = Rel(C), [D] = Rel(C) }, new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(C)] = a });
        var both = Read(root);
        edits = new SoundLibraryEdits(both, _ => false);
        edits.Remove(C);
        edits.Remove(D);
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        var bothWritten = SoundLibraryWriter.Write(both, plan, relative => Copy(root, relative));
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Unmap, GamePath: C }, { Kind: SoundLibraryWriteKind.Remove, GamePath: D }] &&
              plan.Question.SequenceEqual(["c: removed", "d: removed"]) && bothWritten.Error == null && !File.Exists(Path.Combine(root, Rel(C))) &&
              ModMetadata.DefaultFileMapping(root, C) == null && ModMetadata.DefaultFileMapping(root, D) == null && File.Exists(Path.Combine(root, Rel(A))),
            $"PlanSharedAllRemoved: every path of a shared file removed deletes the file with the last one ({bothWritten.Error})");
        var bothEntry = HistoryEntries.SoundLibrary(Library, Library, bothWritten.Files, "record", DateTimeOffset.UtcNow);
        var bothPlan = HistoryPlanner.Plan([bothEntry], bothEntry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath));
        new SoundLibraryUndoer(_ => root, _ => { }).UndoAsync(bothEntry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        check(bothPlan.Verdict == HistoryVerdict.Ready && File.Exists(Path.Combine(root, Rel(C))) && File.ReadAllBytes(Path.Combine(root, Rel(C))).SequenceEqual(a) &&
              ModMetadata.DefaultFileMapping(root, C) == Rel(C) && ModMetadata.DefaultFileMapping(root, D) == Rel(C) &&
              HistoryPlanner.Plan([bothEntry], bothEntry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath)).Verdict == HistoryVerdict.AlreadyUndone,
            $"PlanSharedAllRemoved: its history row undoes, the file back and both paths mapped, then reads as undone ({bothPlan.Verdict})");

        root = MakeLibrary(new JsonObject { [C] = Rel(C), ["sound/spellpack/c.bak"] = Rel(C) }, new Dictionary<string, byte[]> { [Rel(C)] = a });
        var unlisted = Read(root);
        edits = new SoundLibraryEdits(unlisted, _ => false);
        edits.Remove(C);
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        var unlistedWritten = SoundLibraryWriter.Write(unlisted, plan, relative => Copy(root, relative));
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Unmap, GamePath: C }] && unlistedWritten.Error == null && File.Exists(Path.Combine(root, Rel(C))) &&
              ModMetadata.DefaultFileMapping(root, C) == null && ModMetadata.DefaultFileMapping(root, "sound/spellpack/c.bak") == Rel(C),
            $"PlanSharedAllRemoved: a file a path that isn't listed maps too only loses the removed path ({unlistedWritten.Error})");

        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = a, ["opt\\b.scd"] = a }, new JsonArray(Group("Variant", new JsonObject { [B] = "opt\\b.scd" })));
        edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.SetEdit(new TimelineSoundKey(B, 0), TimelineSoundEdits.Initial(ScdModel.Read(a), 0) with { Volume = 0.5f });
        var refusedEdit = SoundLibraryPlanner.Build(edits, File.ReadAllBytes).Refusals;
        edits.Remove(B);
        check(refusedEdit.SequenceEqual(["b is inside Spell Pack's options, so it can't be changed here."]) &&
              SoundLibraryPlanner.Build(edits, File.ReadAllBytes).Refusals.SequenceEqual(["b is inside Spell Pack's options, so it can't be changed here."]),
            "PlanOptionsRefused: a sound in options can't be edited or removed");

        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = a });
        edits = new SoundLibraryEdits(Read(root), _ => false);
        edits.SetEdit(new TimelineSoundKey(A, 0), TimelineSoundEdits.Initial(ScdModel.Read(a), 0) with { Volume = 0.5f });
        File.WriteAllBytes(Path.Combine(root, Rel(A)), ScdModelFixture.RandomSet(4));
        plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        check(plan.Writes.IsEmpty && plan.Refusals.SequenceEqual(["a changed in Spell Pack. Revert to reload it."]),
            "PlanChangedSinceRead: a file changed since the window read it is refused, not edited as it is now");
    }

    private static void Writes(Action<bool, string> check)
    {
        var saved = Saved();
        var files = saved.Result.Files;
        HistoryFile? Of(string path) => files.FirstOrDefault(file => file.GamePath == path);
        var root = saved.Root;
        var written = File.ReadAllBytes(Path.Combine(root, Rel(Thunder)));
        check(saved.Result.Error == null && files.Length == 5 && ScdModel.Read(written).Sounds[0].Volume == 0.5f &&
              File.ReadAllBytes(Path.Combine(root, Rel(Fresh))).SequenceEqual(saved.Added) &&
              ModMetadata.DefaultFileMapping(root, Fresh) == Rel(Fresh) && ModMetadata.DefaultFileMapping(root, Old) == null &&
              ModMetadata.DefaultFileMapping(root, C) == null && ModMetadata.DefaultFileMapping(root, D) == Rel(C) &&
              !File.Exists(Path.Combine(root, Rel(Old))) && File.Exists(Path.Combine(root, Rel(C))),
            $"WriteAllKinds: the files written, the new sound mapped, the removed and unmapped paths gone, the removed file deleted and the shared one kept ({saved.Result.Error})");
        check(Of(Thunder) is { } over && over.BeforeHash == AnimationPap.Hash(saved.Thunder) && over.AfterHash == AnimationPap.Hash(written) &&
              File.ReadAllBytes(over.BackupPath).SequenceEqual(saved.Thunder) && Path.GetFullPath(over.FullPath) == Path.Combine(root, Rel(Thunder)) &&
              Of(Fresh) is { BeforeHash: "", BackupPath: "" } add && add.AfterHash == AnimationPap.Hash(saved.Added) &&
              Of(Old) is { AfterHash: "" } removed && removed.BeforeHash == AnimationPap.Hash(saved.Old) && File.ReadAllBytes(removed.BackupPath).SequenceEqual(saved.Old) &&
              Of(C) is { BackupPath: "" } unmapped && unmapped.BeforeHash == unmapped.AfterHash && unmapped.BeforeHash == AnimationPap.Hash(saved.Shared) &&
              files.All(file => file is { ModDirectory: Library, ModName: Library } && file.ModRoot == Path.GetDirectoryName(root)) &&
              saved.BackedUp.Order().SequenceEqual(new[] { Rel(A), Rel(Old), Rel(Thunder) }.Order()),
            "WriteAllKinds: one history file per write, with the hash rules, and backups of what was written over or removed");

        var ready = Prepare();
        File.WriteAllBytes(Path.Combine(ready.Root, Rel(Thunder)), ScdModelFixture.RandomSet(4));
        var before = Snapshot(ready.Root, withMeta: true);
        var backedUp = new List<string>();
        var refused = SoundLibraryWriter.Write(ready.Contents, ready.Plan, relative => Copy(ready.Root, relative, backedUp));
        check(refused.Error == "thunder_set changed in Spell Pack. Revert to reload it." && refused.Files.IsEmpty && backedUp.Count == 0 &&
              Snapshot(ready.Root, withMeta: true) == before,
            $"ChangedOnDiskRefuses: nothing written, nothing backed up ({refused.Error})");
        check(!SoundLibraryViews.Retryable(refused.Error!, Library), "ChangedOnDiskRefuses: the refusal stays a banner until the library is read again");

        // A write failing partway: an overwrite, writing meta.json, deleting a removed file.
        foreach (var (held, step) in new[] { (Rel(Thunder), "the second overwrite"), ("meta.json", "meta.json"), (Rel(Old), "the delete") })
        {
            ready = Prepare();
            before = Snapshot(ready.Root, withMeta: false);
            var mappings = Mappings(ready.Root);
            backedUp = [];
            SoundLibraryResult failed;
            using (new FileStream(Path.Combine(ready.Root, held), FileMode.Open, FileAccess.Read, FileShare.Read))
                failed = SoundLibraryWriter.Write(ready.Contents, ready.Plan, relative => Copy(ready.Root, relative, backedUp));
            check(failed.Error?.StartsWith("Spell Pack couldn't be saved.", StringComparison.Ordinal) == true && failed.Files.IsEmpty && backedUp.Count == 3 &&
                  Snapshot(ready.Root, withMeta: false) == before && Mappings(ready.Root) == mappings && !failed.Error.Contains("couldn't be put back", StringComparison.Ordinal),
                $"FailedWriteRollsBack: {step} failing leaves the files, folders and mappings as they were ({failed.Error})");
            check(failed.Error != null && SoundLibraryViews.Retryable(failed.Error, Library),
                $"FailedWriteRollsBack: {step} failing is a message, so Save stays for a retry");
        }

        // The delete failing, and a's backup gone before it could be put back.
        ready = Prepare();
        SoundLibraryResult stuck;
        using (new FileStream(Path.Combine(ready.Root, Rel(Old)), FileMode.Open, FileAccess.Read, FileShare.Read))
            stuck = SoundLibraryWriter.Write(ready.Contents, ready.Plan, relative =>
            {
                var copy = Copy(ready.Root, relative);
                if (relative == Rel(A))
                    File.Delete(copy);
                return copy;
            });
        check(stuck.Error?.StartsWith("Spell Pack couldn't be saved.", StringComparison.Ordinal) == true &&
              stuck.Error.EndsWith(" Some changes couldn't be reverted: a.", StringComparison.Ordinal) && stuck.Files.IsEmpty &&
              SoundLibraryViews.Retryable(stuck.Error, Library),
            $"FailedRollbackNamed: a change that couldn't be put back is named, as a message ({stuck.Error})");

        // Another path mapped to a file to delete after the window read the library.
        var a = ScdModelFixture.RandomSet(2);
        var root2 = MakeLibrary(Map(A, C), new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(C)] = a });
        var contents = Read(root2);
        var edits = new SoundLibraryEdits(contents, _ => false);
        edits.Remove(C);
        var plan = SoundLibraryPlanner.Build(edits, File.ReadAllBytes);
        ModMetadata.AddDefaultFileMapping(root2, "sound/spellpack/c.bak", Rel(C));
        var sharedSince = SoundLibraryWriter.Write(contents, plan, relative => Copy(root2, relative));
        check(plan.Writes is [{ Kind: SoundLibraryWriteKind.Remove }] && sharedSince.Error == "c is shared with other paths in Spell Pack, so it can't be changed here." &&
              File.Exists(Path.Combine(root2, Rel(C))) && ModMetadata.DefaultFileMapping(root2, C) == Rel(C),
            $"WriteRefusesSharedRemove: a file another path maps by now isn't deleted ({sharedSince.Error})");
    }

    private static void Undoes(Action<bool, string> check)
    {
        var at = DateTimeOffset.UtcNow;
        var saved = Saved();
        var root = saved.Root;
        var entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        var reloads = new List<string>();
        var undoer = new SoundLibraryUndoer(directory => directory == Library ? root : null, reloads.Add);
        check(entry is { Source: HistorySource.SoundLibrary, Label: "Spell Pack: 2 sounds changed, 1 added, 2 removed", Record: "record", ModName: Library, Files.Count: 4 } &&
              entry.Files.All(file => file.GamePath != Fresh) && HistoryEntry.KindOf(entry.Source, ".scd") == HistoryKind.Animations,
            $"UndoAllKinds: the entry names what the save did and doesn't list the added sound ({entry.Label})");
        var plan = HistoryPlanner.Plan([entry], entry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath));
        undoer.CheckAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        undoer.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        check(plan.Verdict == HistoryVerdict.Ready && Restored(root, saved) && reloads.SequenceEqual([Library]),
            "UndoAllKinds: overwritten bytes back, the removed file back and mapped, the unmapped path mapped, the added sound kept, one reload");
        check(HistoryPlanner.Plan([entry], entry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath)).Verdict == HistoryVerdict.AlreadyUndone,
            "UndoAllKinds: once undone the history sees it undone");

        saved = Saved();
        root = saved.Root;
        entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        var metaPath = Path.Combine(root, "meta.json");
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        var defaults = meta["DefaultData"]!.AsObject();
        var reordered = new JsonObject(defaults["Files"]!.AsObject().Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        reordered["sound/other/extra.scd"] = "extra.scd";
        defaults["Files"] = reordered;
        File.WriteAllText(metaPath, new JsonObject(meta.Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))).ToJsonString());
        new SoundLibraryUndoer(_ => root, _ => { }).UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        check(Restored(root, saved) && ModMetadata.DefaultFileMapping(root, "sound/other/extra.scd") == "extra.scd",
            "UndoAfterPenumbraRewrite: undo by meaning after meta.json was rewritten keeps the mapping added since");

        saved = Saved();
        entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        File.WriteAllBytes(Path.Combine(saved.Root, Rel(Fresh)), [9, 9]);
        plan = HistoryPlanner.Plan([entry], entry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath));
        var edited = new SoundLibraryUndoer(_ => saved.Root, _ => { });
        edited.UndoAsync(entry, null, false, CancellationToken.None).GetAwaiter().GetResult();
        check(plan.Verdict == HistoryVerdict.Ready && plan.Changed.Count == 0 && File.ReadAllBytes(Path.Combine(saved.Root, Rel(Fresh))).SequenceEqual(new byte[] { 9, 9 }),
            $"UndoKeepsAddedEvenWhenEdited: an added sound edited since doesn't stop the undo, which leaves it ({plan.Verdict})");

        saved = Saved();
        entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        File.WriteAllBytes(Path.Combine(saved.Root, Rel(Thunder)), [7]);
        var changed = HistoryPlanner.Plan([entry], entry.Id, null, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath)).Verdict;
        var careful = new SoundLibraryUndoer(_ => saved.Root, _ => { });
        var refusal = Refusal(() => careful.CheckAsync(entry, null, false, CancellationToken.None));
        careful.UndoAsync(entry, null, true, CancellationToken.None).GetAwaiter().GetResult();
        check(changed == HistoryVerdict.ChangedOutside && refusal == "thunder_set has changed since." &&
              File.ReadAllBytes(Path.Combine(saved.Root, Rel(Thunder))).SequenceEqual(saved.Thunder),
            $"UndoChangedSince: a sound written since reads as changed outside, is refused without overwrite and put back with it ({refusal})");

        // The path a removed sound had, mapped again to another file since.
        var thunder = ScdModelFixture.RandomSet(3);
        root = MakeLibrary(Map(Thunder, A), new Dictionary<string, byte[]> { [Rel(Thunder)] = thunder, [Rel(A)] = thunder });
        var contents = Read(root);
        var edits = new SoundLibraryEdits(contents, _ => false);
        edits.Remove(Thunder);
        var result = SoundLibraryWriter.Write(contents, SoundLibraryPlanner.Build(edits, File.ReadAllBytes), relative => Copy(root, relative));
        ModMetadata.AddDefaultFileMapping(root, Thunder, Rel(A));
        entry = HistoryEntries.SoundLibrary(Library, Library, result.Files, "record", at);
        check(result.Error == null && Refusal(() => new SoundLibraryUndoer(_ => root, _ => { }).CheckAsync(entry, null, true, CancellationToken.None)) ==
              "The path for thunder_set is already used in Spell Pack.", "UndoPathTakenRefuses: a removed sound's path mapped to another file since is reported, not overwritten");

        check(Refusal(() => new SoundLibraryUndoer(_ => null, _ => { }).CheckAsync(entry, null, false, CancellationToken.None)) == "Spell Pack isn't installed.",
            "UndoNotInstalled: a library no longer installed refuses");

        // The shared file a path was unmapped from, deleted outside Instant Edit since: the path isn't mapped to a missing file.
        saved = Saved();
        entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        File.Delete(Path.Combine(saved.Root, Rel(C)));
        var goneReloads = new List<string>();
        var goneUndoer = new SoundLibraryUndoer(_ => saved.Root, goneReloads.Add);
        var gone = Refusal(() => goneUndoer.CheckAsync(entry, null, false, CancellationToken.None));
        var goneOverwrite = Refusal(() => goneUndoer.UndoAsync(entry, null, true, CancellationToken.None));
        check(gone == "c is missing." && goneOverwrite == gone && ModMetadata.DefaultFileMapping(saved.Root, C) == null &&
              !File.ReadAllBytes(Path.Combine(saved.Root, Rel(Thunder))).SequenceEqual(saved.Thunder) && !File.Exists(Path.Combine(saved.Root, Rel(Old))) &&
              goneReloads.Count == 0,
            $"UndoUnmappedFileGone: a path unmapped from a shared file that is gone is refused, overwrite or not, and nothing is put back ({gone}; {goneOverwrite})");

        // The Sound library window saving the library: the History tab's undo waits, for that library only.
        saved = Saved();
        entry = HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at);
        var busyReloads = new List<string>();
        var held = new SoundLibraryUndoer(_ => saved.Root, busyReloads.Add, null, directory => directory == Library ? SoundLibraryViews.SavingBlock : null);
        var waitCheck = Refusal(() => held.CheckAsync(entry, null, false, CancellationToken.None));
        var waitUndo = Refusal(() => held.UndoAsync(entry, null, true, CancellationToken.None));
        var otherLibrary = Refusal(() => new SoundLibraryUndoer(_ => saved.Root, _ => { }, null, directory => directory == "Music Library" ? SoundLibraryViews.SavingBlock : null)
            .CheckAsync(entry, null, false, CancellationToken.None));
        check(waitCheck == SoundLibraryViews.SavingBlock && waitUndo == waitCheck && otherLibrary == null && busyReloads.Count == 0 &&
              !File.ReadAllBytes(Path.Combine(saved.Root, Rel(Thunder))).SequenceEqual(saved.Thunder),
            $"UndoWaitsForWindowSave: refused at the check and at the undo while the window saves that library, nothing written ({waitCheck}; {waitUndo}; {otherLibrary})");

        // A removed sound's path given a new sound since: that one stays, overwrite or not.
        var rain = ScdModelFixture.RandomSet(2);
        root = MakeLibrary(Map(Rain, A), new Dictionary<string, byte[]> { [Rel(Rain)] = rain, [Rel(A)] = thunder });
        contents = Read(root);
        edits = new SoundLibraryEdits(contents, _ => false);
        edits.Remove(Rain);
        result = SoundLibraryWriter.Write(contents, SoundLibraryPlanner.Build(edits, File.ReadAllBytes), relative => Copy(root, relative));
        var newRain = AudioFixture.Template();
        File.WriteAllBytes(Path.Combine(root, Rel(Rain)), newRain);
        ModMetadata.AddDefaultFileMapping(root, Rain, Rel(Rain));
        entry = HistoryEntries.SoundLibrary(Library, Library, result.Files, "record", at);
        var retaken = new SoundLibraryUndoer(_ => root, _ => { });
        var takenKept = Refusal(() => retaken.CheckAsync(entry, null, false, CancellationToken.None));
        var takenOverwrite = Refusal(() => retaken.UndoAsync(entry, null, true, CancellationToken.None));
        check(result.Error == null && takenKept == "The path for rain is already used in Spell Pack." && takenOverwrite == takenKept &&
              File.ReadAllBytes(Path.Combine(root, Rel(Rain))).SequenceEqual(newRain),
            $"UndoReaddedPathRefuses: a removed sound's path holding a sound added since is reported, not overwritten ({takenKept}; {takenOverwrite})");

        // A save of only new sounds: they stay on undo, so no history row.
        root = MakeLibrary(Map(A), new Dictionary<string, byte[]> { [Rel(A)] = thunder });
        contents = Read(root);
        edits = new SoundLibraryEdits(contents, _ => false);
        edits.FinishAdd(edits.StartAdd("rain.wav"), AudioFixture.Template());
        var addsStore = new ModBackupStore(Path.Combine(_base, "config-" + ++_made));
        addsStore.Load();
        var (addsResult, addsEntry) = SoundLibraryWriter.Save(contents, SoundLibraryPlanner.Build(edits, File.ReadAllBytes), addsStore,
            Path.Combine(_base, "cache-" + _made), at);
        check(addsResult is { Error: null, Files.Length: 1 } && addsEntry is null && File.Exists(Path.Combine(root, Rel(Rain))) &&
              ModMetadata.DefaultFileMapping(root, Rain) == Rel(Rain),
            $"UndoAddsOnly: a save that only adds sounds writes them and adds no history row ({addsResult.Error})");

        // The window's save: backups in the Mod Browser's store without a Mod Browser record, and one history entry.
        var ready = Prepare();
        var config = Path.Combine(_base, "config-" + ++_made);
        var cache = Path.Combine(_base, "cache-" + _made);
        var store = new ModBackupStore(config);
        store.Load();
        var recorded = 0;
        store.Recorded += _ => recorded++;
        var (saveResult, saveEntry) = SoundLibraryWriter.Save(ready.Contents, ready.Plan, store, cache, at);
        var copies = Path.Combine(cache, ModBackupStore.FolderName);
        check(saveResult.Error == null && saveEntry is { Source: HistorySource.SoundLibrary, Record.Length: 32 } && recorded == 0 && store.All.Count == 0 &&
              saveEntry.Files.Count(file => file.BackupPath.Length > 0) == 3 &&
              saveEntry.Files.Where(file => file.BackupPath.Length > 0).All(file => File.Exists(file.BackupPath) && file.BackupPath.StartsWith(copies, StringComparison.OrdinalIgnoreCase)),
            $"SaveHelper: backups go into the Mod Browser's store with no Mod Browser row, and the save gets one history entry ({saveResult.Error})");
        // The cache folder moved since (its copies with it): found by hash in the cache as it is now.
        var movedCache = Path.Combine(_base, "cache-moved-" + _made);
        Directory.CreateDirectory(movedCache);
        Directory.Move(copies, Path.Combine(movedCache, ModBackupStore.FolderName));
        var lost = Refusal(() => new SoundLibraryUndoer(_ => ready.Root, _ => { }).CheckAsync(saveEntry!, null, false, CancellationToken.None));
        new SoundLibraryUndoer(_ => ready.Root, _ => { }, () => Path.Combine(movedCache, ModBackupStore.FolderName))
            .UndoAsync(saveEntry!, null, false, CancellationToken.None).GetAwaiter().GetResult();
        check(lost != null && File.ReadAllBytes(Path.Combine(ready.Root, Rel(Thunder))).SequenceEqual(ready.Thunder) && File.Exists(Path.Combine(ready.Root, Rel(Old))),
            $"SaveHelper: its entry undoes from the store's copies after the cache folder moved ({lost})");
        var nothing = new SoundLibraryEdits(ready.Contents, _ => false);
        nothing.FailAdd(nothing.StartAdd("bad.wav"), "bad.wav could not be imported.");
        var (emptyResult, emptyEntry) = SoundLibraryWriter.Save(ready.Contents, SoundLibraryPlanner.Build(nothing, File.ReadAllBytes), store, cache, at);
        check(emptyResult is { Error: null, Files.IsEmpty: true } && emptyEntry is null, "SaveHelper: a save that writes nothing adds no history entry");

        // Through the save history itself: the log keeps the entry across a restart, and the runner undoes it; one with only added sounds stops.
        saved = Saved();
        var logFolder = Path.Combine(_base, "history-" + ++_made);
        Directory.CreateDirectory(logFolder);
        var log = new HistoryLog(logFolder);
        var logged = log.Add(HistoryEntries.SoundLibrary(Library, Library, saved.Result.Files, "record", at));
        var onlyAdded = log.Add(HistoryEntries.SoundLibrary(Library, Library, [saved.Result.Files.Single(file => file.GamePath == Fresh)], "record2", at.AddSeconds(1)));
        log = new HistoryLog(logFolder);
        var runReloads = new List<string>();
        var runner = new HistoryUndo(log, new Dictionary<HistorySource, IHistoryUndoer>
        {
            [HistorySource.SoundLibrary] = new SoundLibraryUndoer(directory => directory == Library ? saved.Root : null, runReloads.Add),
        }, HistoryImport.HashFile, (_, file) => File.Exists(file.BackupPath));
        var run = runner.RunAsync(runner.Plan(logged.Id), false, false, CancellationToken.None).GetAwaiter().GetResult();
        var stopped = runner.RunAsync(runner.Plan(onlyAdded.Id), false, false, CancellationToken.None).GetAwaiter().GetResult();
        check(run is { Undone: 1, Stopped: null } && Restored(saved.Root, saved) && runReloads.SequenceEqual([Library]) &&
              log.Entries.Single(row => row.Id == logged.Id) is { State: HistoryState.Undone, Source: HistorySource.SoundLibrary, Files.Count: 4 } &&
              stopped.Stopped == "Spell Pack: 1 sound added: Nothing to undo." && log.Entries.Count == 2,
            $"UndoThroughHistory: the logged entry reads back after a restart and undoes, one with only added sounds says there is nothing to undo ({run.Stopped}; {stopped.Stopped})");
    }

    /// <summary>The library as it was before <see cref="Saved"/>'s save, but for the new sound, which stays.</summary>
    private static bool Restored(string root, Prepared saved) =>
        File.ReadAllBytes(Path.Combine(root, Rel(Thunder))).SequenceEqual(saved.Thunder) &&
        File.ReadAllBytes(Path.Combine(root, Rel(A))).SequenceEqual(saved.A) &&
        File.Exists(Path.Combine(root, Rel(Old))) && File.ReadAllBytes(Path.Combine(root, Rel(Old))).SequenceEqual(saved.Old) &&
        ModMetadata.DefaultFileMapping(root, Old) == Rel(Old) && ModMetadata.DefaultFileMapping(root, C) == Rel(C) &&
        File.Exists(Path.Combine(root, Rel(Fresh))) && ModMetadata.DefaultFileMapping(root, Fresh) == Rel(Fresh);

    private sealed record Prepared(string Root, SoundLibraryContents Contents, SoundLibraryPlan Plan, byte[] A, byte[] Thunder, byte[] Old, byte[] Shared, byte[] Added)
    {
        public SoundLibraryResult Result { get; init; } = new([], null);
        public List<string> BackedUp { get; init; } = [];
    }

    /// <summary>
    /// A library with every kind of write planned: two sounds edited (a, thunder_set), one removed (old_rain), one path unmapped from the
    /// file it shares (c, with d), and a new sound moved into a new folder.
    /// </summary>
    private static Prepared Prepare()
    {
        var a = ScdModelFixture.RandomSet(2);
        var thunder = ScdModelFixture.RandomSet(3);
        var old = ScdModelFixture.RandomSet(4);
        var shared = ScdModelFixture.RandomSet(5);
        var added = AudioFixture.Template();
        var root = MakeLibrary(new JsonObject { [A] = Rel(A), [Thunder] = Rel(Thunder), [Old] = Rel(Old), [C] = Rel(C), [D] = Rel(C) },
            new Dictionary<string, byte[]> { [Rel(A)] = a, [Rel(Thunder)] = thunder, [Rel(Old)] = old, [Rel(C)] = shared });
        var contents = Read(root);
        var edits = new SoundLibraryEdits(contents, _ => false);
        edits.SetEdit(new TimelineSoundKey(A, 0), TimelineSoundEdits.Initial(ScdModel.Read(a), 0) with { Volume = 0.25f });
        edits.SetEdit(new TimelineSoundKey(Thunder, 0), TimelineSoundEdits.Initial(ScdModel.Read(thunder), 0) with { Volume = 0.5f });
        edits.Remove(Old);
        edits.Remove(C);
        var path = edits.StartAdd("New Sound.wav");
        edits.FinishAdd(path, added);
        edits.Rename(path, Fresh);
        return new Prepared(root, contents, SoundLibraryPlanner.Build(edits, File.ReadAllBytes), a, thunder, old, shared, added);
    }

    /// <summary><see cref="Prepare"/>, written, its backups copied beside the library.</summary>
    private static Prepared Saved()
    {
        var ready = Prepare();
        var backedUp = new List<string>();
        return ready with { Result = SoundLibraryWriter.Write(ready.Contents, ready.Plan, relative => Copy(ready.Root, relative, backedUp)), BackedUp = backedUp };
    }

    /// <summary>A backup the way the window's store takes one: a copy of the library's file, by its relative path.</summary>
    private static string Copy(string root, string relative, List<string>? taken = null)
    {
        var folder = Path.Combine(_base, "backups");
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        File.Copy(Path.Combine(root, relative), copy);
        taken?.Add(relative);
        return copy;
    }

    /// <summary>A FileVersion 4 library named Spell Pack in a new folder, mapping <paramref name="files"/> in its default files, with <paramref name="payload"/> on disk.</summary>
    private static string MakeLibrary(JsonObject files, IReadOnlyDictionary<string, byte[]> payload, JsonArray? groups = null)
    {
        var root = Path.Combine(_base, (++_made).ToString(System.Globalization.CultureInfo.InvariantCulture), Library);
        Directory.CreateDirectory(root);
        foreach (var (relative, bytes) in payload)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        File.WriteAllText(Path.Combine(root, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = Guid.NewGuid().ToString("D"),
            ["Name"] = Library,
            ["Author"] = "Test",
            ["DefaultData"] = new JsonObject { ["Files"] = files, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() },
            ["Groups"] = groups ?? [],
        }.ToJsonString());
        return root;
    }

    private static JsonObject Group(string name, JsonObject files) => new()
    {
        ["Name"] = name,
        ["Type"] = "Single",
        ["Id"] = Guid.NewGuid().ToString("D"),
        ["Options"] = new JsonArray(new JsonObject { ["Name"] = "On", ["Id"] = Guid.NewGuid().ToString("D"), ["Files"] = files }),
    };

    private static JsonObject Map(params string[] gamePaths)
    {
        var files = new JsonObject();
        foreach (var path in gamePaths)
            files[path] = Rel(path);
        return files;
    }

    private static string Rel(string gamePath) => gamePath.Replace('/', '\\');

    private static SoundLibraryContents Read(string root) => SoundLibraryRead.Read(Library, Library, root);

    /// <summary>A random set of 17 sounds, one more than the game plays.</summary>
    private static byte[] Seventeen()
    {
        var model = ScdModel.Read(ScdModelFixture.RandomSet(16));
        ScdEdits.Add(model, 0, ScdEdits.Clips(AudioFixture.Template())[0], maxSounds: 17);
        return model.Write();
    }

    /// <summary>Every folder and file under the library with its hash, meta.json too when <paramref name="withMeta"/>.</summary>
    private static string Snapshot(string root, bool withMeta) =>
        string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => (Relative: Path.GetRelativePath(root, path), Path: path))
            .Where(entry => withMeta || !entry.Relative.Equals("meta.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Relative, StringComparer.OrdinalIgnoreCase)
            .Select(entry => File.Exists(entry.Path) ? $"{entry.Relative}={AnimationPap.Hash(File.ReadAllBytes(entry.Path))}" : entry.Relative + "/"));

    /// <summary>Every file meta.json maps, with its game paths and options, by meaning.</summary>
    private static string Mappings(string root)
    {
        var mappings = ModMetadata.ReadModMappings(root);
        static string Line(KeyValuePair<string, IReadOnlyList<string>> pair) => $"{pair.Key.ToLowerInvariant()}={string.Join(",", pair.Value.Select(v => v.ToLowerInvariant()))}";
        return string.Join("|", mappings.AllGamePaths.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(Line)) + "#" +
               string.Join("|", mappings.OptionMemberships.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(Line));
    }

    /// <summary>The message a call throws (synchronously or from its task), or null when it doesn't.</summary>
    private static string? Refusal(Func<Task> call)
    {
        try
        {
            call().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }
}
