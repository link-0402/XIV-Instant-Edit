using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A save stages each clip's silent twin beside it: a timeline save of a clip with sounds or effects makes a new one where the
/// mod can switch it in, any save of a clip that has one renames it in place, and nothing else does. Runs the commit service's
/// staging on temporary mods; the meta edits and the Penumbra side are checked elsewhere.
/// </summary>
internal static class SilentTwinCommitFixture
{
    private const string Clip = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";
    private const string RaceCopy = "chara/human/c0101/animation/a0001/bt_common/emote/pose04_loop.pap";
    private const string ClipFile = "files/pose.pap";
    private const string OldTwin = SilentTwinMeta.Folder + "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.ie5c3e9a17.pap";
    private const string ModName = "Quiet Poses";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditSilentTwinCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            TimelineSaveStagesNewTwin(Path.Combine(parent, "New"), check);
            TimelineSaveNoEventsNoTwin(Path.Combine(parent, "Quiet"), check);
            RebakeRenamesExistingTwin(Path.Combine(parent, "Rebake"), check);
            RebakeNoTwinNoTwin(Path.Combine(parent, "RebakeNone"), check);
            LastEventRemovedStagesNothing(Path.Combine(parent, "LastEvent"), check);
            CombiningNoTwin(Path.Combine(parent, "Combining"), check);
            UnreadableRefused(Path.Combine(parent, "Unreadable"), check, reject);
            MissingTwinStagedNew(Path.Combine(parent, "Missing"), check);
            ReadOnlyTwinRefused(Path.Combine(parent, "ReadOnly"), check, reject);
            RaceCopyTwin(Path.Combine(parent, "Races"), check);
            TwinsSkipMappedFiles(Path.Combine(parent, "Copies"), check);
            ActivationChecksTwinFile(check, reject);
            InPlaceCommitPlacesTwin(Path.Combine(parent, "Commit"), check);
            TwinUndoAfterRewrite(Path.Combine(parent, "Rewrite"), check);
            NewModHasToggle(Path.Combine(parent, "NewMod"), check);
            OptionTwinUndoOrder(Path.Combine(parent, "Order"), check);
            RollbackRemovesTwin(Path.Combine(parent, "Rollback"), check);
            RemovedLastEventUnplaces(Path.Combine(parent, "Unplace"), check);
            SecondClipIntoTwinOption(Path.Combine(parent, "Second"), check);
            ReprobeDropsUnplacedTwin(Path.Combine(parent, "Reprobe"), check);
            AddedSoundSkipsOff(Path.Combine(parent, "Added"), check);
            MissingTwinRepointed(Path.Combine(parent, "Repoint"), check);
            AttachSkipsSwitch(Path.Combine(parent, "Attach"), check);
            QuietClipAddsToTwinOption(Path.Combine(parent, "QuietClip"), check);
            NormalizedTwinOptionReused(Path.Combine(parent, "Normalized"), check);
            RebakeMakesNoNewPlace(Path.Combine(parent, "RebakePlace"), check);
            TwoMissingTwinsOnePlaced(Path.Combine(parent, "TwoMissing"), check);
            BatchChecksSwitchUpFront(Path.Combine(parent, "Batch"), check);
            CopiesEachGetTheirTwin(Path.Combine(parent, "Copies2"), check);
            UndoAfterSwitchDeleted(Path.Combine(parent, "Deleted"), check);
            LookalikeGetsAddedFiles(Path.Combine(parent, "Lookalike"), check);
            UndoFirstSaveFirst(Path.Combine(parent, "FirstFirst"), check);
            TimelineOnTwinRefused(Path.Combine(parent, "OffTimeline"), check);
            RebakeOnTwinRefused(Path.Combine(parent, "OffRebake"), check);
            UnwantedTwinStagesNone(Path.Combine(parent, "NoOption"), check);
            FooterNotesSwitch(check);
            ModFileTakesEveryPlace(Path.Combine(parent, "ModFile"), check);
            ModFileMakesNoTwin(Path.Combine(parent, "ModFileTwin"), check, reject);
            ModFileUndoWaitsForLaterPlace(Path.Combine(parent, "ModFileLater"), check);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>A PAP whose one timeline plays a body motion of <paramref name="frames"/> frames and a face, no sound or effect.</summary>
    internal static byte[] Quiet(int frames) => TmbFileFixture.BuildPap([("cbem_a", 0)],
        [new TmbFileFixture.Tmb().Head(frames, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, frames).Face(6, 0, frames, 1, frames, "cfxf_test").Build()],
        false, []);

    /// <summary>A PAP whose timeline plays a sound and an effect besides its motion; <paramref name="pack"/> makes another one.</summary>
    private static byte[] Loud(string? pack = "emot/laugh") => TmbFileFixture.BuildPap([("cbem_a", 0)], [TmbFileFixture.Sample(pack)], false, []);

    private static AnimationBakeRequest Request(AnimationDestination destination, AnimationOperation operation, string? option = null,
        params string[] raceCopies) =>
        new(Guid.NewGuid(), new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Pose",
                new AnimationClip(Clip, "pose", 0, 0, 42, "chara/test.sklb"), null, [Clip], [], DateTime.UtcNow, true),
            destination, destination == AnimationDestination.NewMod ? ModName : "", false, operation,
            Timeline: operation == AnimationOperation.EditTimeline ? new AnimationTimelineEdit(false, 0, null) { RaceCopies = [.. raceCopies] } : null)
        {
            Option = option == null ? null : new AnimationOptionTarget(ModName, AnimationOptionMeta.ActorsGroup, option),
        };

    private sealed record Mod(AnimationCommitService Commits, AnimationJournalStore Store, string Root, AnimationDependencyManifest Manifest,
        ModelBackupStore Backups);

    /// <summary>
    /// A mod in <paramref name="home"/> with the clip at files/pose.pap holding <paramref name="before"/>, its meta.json made by
    /// <paramref name="map"/> (default files mapping the clip unless it says otherwise), and the clip's resource as an In place save reads it.
    /// </summary>
    private static Mod InPlace(string home, byte[] before, Func<JsonObject, JsonObject>? map = null)
    {
        var root = Path.Combine(home, "Mod");
        Directory.CreateDirectory(Path.Combine(root, "files"));
        var clipPath = Path.Combine(root, "files", "pose.pap");
        File.WriteAllBytes(clipPath, before);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Clip] = ClipFile },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] ??= new JsonArray();
        File.WriteAllText(Path.Combine(root, "meta.json"), (map?.Invoke(meta) ?? meta).ToJsonString());
        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, clipPath, AnimationPap.Hash(before), "Mod", root, ClipFile)],
            ImmutableDictionary<string, byte[]>.Empty);
        return new Mod(commits, store, root, manifest, backups);
    }

    /// <summary>A meta whose Sounds and effects switch already maps the clip's twin, and that twin on disk.</summary>
    private static JsonObject WithTwin(JsonObject meta, string root, byte[] twin)
    {
        var path = Path.Combine(root, OldTwin);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, twin);
        return SilentTwinMeta.Place(meta, Clip, ClipFile, OldTwin).Meta;
    }

    private static AnimationEditJournal Prepare(Mod mod, AnimationBakeRequest request, byte[] output,
        IReadOnlyDictionary<string, byte[]>? added = null, AtchManipulation? atch = null) =>
        mod.Commits.PrepareAsync(request, mod.Manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Clip, output), CancellationToken.None,
            added == null ? null : (Clip, added, null, null, null), atch == null ? null : (Clip, [atch])).GetAwaiter().GetResult();

    /// <summary>Whether <paramref name="relative"/> is <paramref name="gamePath"/>'s file in <paramref name="folder"/>, under a fresh name.</summary>
    private static bool Fresh(string relative, string folder, string gamePath) =>
        relative.StartsWith(folder + gamePath[..(gamePath.LastIndexOf('/') + 1)], StringComparison.Ordinal) &&
        relative != folder + gamePath && Path.GetExtension(relative) == Path.GetExtension(gamePath);

    private static string MetaText(string root) => File.ReadAllText(Path.Combine(root, "meta.json"));

    /// <summary>Whether recovery accepts every entry of <paramref name="journal"/>.</summary>
    private static bool Valid(AnimationCommitService commits, AnimationEditJournal journal)
    {
        foreach (var file in journal.Files)
            try { commits.ValidateTarget(journal, file); }
            catch (InvalidDataException) { return false; }
        return true;
    }

    private static void TimelineSaveStagesNewTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var before = MetaText(mod.Root);
        var output = Loud();
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), output);
        var twins = journal.Files.Where(f => f.Twin).ToArray();
        check(twins is [{ GamePath: Clip, BeforeHash: "", RenamedFromRelativePath: null, AddedFor: null }],
            "a timeline save of a clip with sounds or effects stages one new twin at the clip's game path");
        if (twins is not [var twin]) return;
        var stripped = SilentTwin.Strip(output)!;
        check(File.ReadAllBytes(twin.Staged).SequenceEqual(stripped) && twin.AfterHash == AnimationPap.Hash(stripped),
            "the twin's staged bytes are the saved clip with its sounds and effects stripped");
        check(Fresh(twin.RelativePath, SilentTwinMeta.Folder, Clip) &&
              twin.Target == Path.GetFullPath(Path.Combine(mod.Root, twin.RelativePath)) && twin.ModRoot == mod.Root && twin.ModDirectory == "Mod",
            "a new twin goes in the mod's no_sounds folder under a fresh name");
        var clip = journal.Files.Single(f => !f.Twin);
        check(File.ReadAllBytes(clip.Staged).SequenceEqual(output) && clip.RenamedFromRelativePath == ClipFile,
            "the clip itself is staged as before, with its sounds and effects");
        check(!File.Exists(twin.Target) && MetaText(mod.Root) == before, "staging writes nothing into the mod, meta.json included");
        var reloaded = mod.Store.Load().Single(j => j.Id == journal.Id);
        check(reloaded.Files.Count(f => f.Twin) == 1 && reloaded.TwinEdits.Count == 0 && Valid(mod.Commits, reloaded),
            "the twin survives the journal being read back, and recovery accepts it");
    }

    private static void TimelineSaveNoEventsNoTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(40));
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin), "a timeline save of a clip without sounds or effects stages no twin");
    }

    private static void RebakeRenamesExistingTwin(string home, Action<bool, string> check)
    {
        var oldTwin = SilentTwin.Strip(Loud(null))!;
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, Path.Combine(home, "Mod"), oldTwin));
        var output = Loud();
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), output);
        var twins = journal.Files.Where(f => f.Twin).ToArray();
        check(twins is [{ GamePath: Clip, RenamedFromRelativePath: OldTwin }] && twins[0].BeforeHash == AnimationPap.Hash(oldTwin),
            "a bone exclusion of a clip with a twin renames that twin in place, its hash on disk kept to back it up");
        if (twins is not [var twin]) return;
        check(Fresh(twin.RelativePath, SilentTwinMeta.Folder, Clip) && twin.RelativePath != OldTwin &&
              File.ReadAllBytes(twin.Staged).SequenceEqual(SilentTwin.Strip(output)!),
            "the renamed twin is the new output stripped, under a fresh name in its folder");
        check(Valid(mod.Commits, mod.Store.Load().Single(j => j.Id == journal.Id)), "recovery accepts a renamed twin");

        // The commit's file steps for a rename: the new file from its staged copy, then the mapping moved to it.
        foreach (var file in journal.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            AnimationCommitService.FinishRename(file);
        }
        var meta = JsonNode.Parse(MetaText(mod.Root))!;
        var off = meta["Groups"]!.AsArray().Single(g => g!["Name"]!.GetValue<string>() == SilentTwinMeta.Group)!["Options"]![1]!;
        check(meta["DefaultData"]!["Files"]![Clip]!.GetValue<string>() == journal.Files.Single(f => !f.Twin).RelativePath &&
              off["Files"]![Clip]!.GetValue<string>() == twin.RelativePath && !File.Exists(Path.Combine(mod.Root, OldTwin)),
            "the rename steps move the Off mapping to the new twin and drop the old one");

        var again = InPlace(Path.Combine(home, "Timeline"), Loud(null), meta => WithTwin(meta, Path.Combine(home, "Timeline", "Mod"), oldTwin));
        var edited = Prepare(again, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), output);
        check(edited.Files.Where(f => f.Twin).ToArray() is [{ RenamedFromRelativePath: OldTwin }],
            "a timeline save of a clip with a twin renames that twin rather than making a second one");
    }

    private static void RebakeNoTwinNoTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Loud(null));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), Loud());
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin), "a bone exclusion of a clip without a twin makes none");
        var repair = InPlace(Path.Combine(home, "Repair"), Loud(null));
        var repaired = Prepare(repair, Request(AnimationDestination.InPlace, AnimationOperation.RepairSkeleton), [1, 2, 3]);
        check(repaired.Files.Count == 1, "a rebake of a clip without a twin never reads its timelines");
    }

    private static void LastEventRemovedStagesNothing(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, Path.Combine(home, "Mod"), SilentTwin.Strip(Loud(null))!));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(30));
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin) && File.Exists(Path.Combine(mod.Root, OldTwin)),
            "a timeline save that takes out the clip's last sound and effect stages nothing for its twin");
    }

    private static void CombiningNoTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30), meta =>
        {
            meta["DefaultData"]!["Files"] = new JsonObject();
            meta["Groups"]!.AsArray().Add(new JsonObject
            {
                ["Type"] = "Combining", ["Name"] = "Mix",
                ["Options"] = new JsonArray(new JsonObject { ["Name"] = "Left" }),
                ["Containers"] = new JsonArray(new JsonObject(), new JsonObject { ["Files"] = new JsonObject { [Clip] = ClipFile } }),
            });
            return meta;
        });
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin), "a clip in a Combining group gets no twin");
    }

    private static void UnreadableRefused(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), [1, 2, 3]);
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin),
            "a timeline save whose output can't be read for a twin goes ahead without one when the clip has none");
        var withTwin = InPlace(Path.Combine(home, "Twin"), Loud(null), meta => WithTwin(meta, Path.Combine(home, "Twin", "Mod"), [5, 5]));
        var before = MetaText(withTwin.Root);
        reject(() => Prepare(withTwin, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), [1, 2, 3]),
            "a rebake of a clip with a twin whose output can't be read is refused");
        reject(() => Prepare(withTwin, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), [1, 2, 3]),
            "so is a timeline save of it");
        check(!withTwin.Store.Load().Any() &&MetaText(withTwin.Root) == before &&
              File.ReadAllBytes(Path.Combine(withTwin.Root, OldTwin)).SequenceEqual<byte>([5, 5]),
            "the refused saves leave no journal, and the mod's meta.json and twin as they were");
    }

    private static void MissingTwinStagedNew(string home, Action<bool, string> check)
    {
        foreach (var operation in new[] { AnimationOperation.EditTimeline, AnimationOperation.ExcludeBones })
        {
            var root = Path.Combine(home, operation.ToString(), "Mod");
            var mod = InPlace(Path.Combine(home, operation.ToString()), Loud(null), meta => WithTwin(meta, root, [5, 5]));
            File.Delete(Path.Combine(root, OldTwin));
            var output = Loud();
            var journal = Prepare(mod, Request(AnimationDestination.InPlace, operation), output);
            check(journal.Files.Where(f => f.Twin).ToArray() is [{ BeforeHash: "", RenamedFromRelativePath: null } twin] &&
                  Fresh(twin.RelativePath, SilentTwinMeta.Folder, Clip) && twin.RelativePath != OldTwin &&
                  File.ReadAllBytes(twin.Staged).SequenceEqual(SilentTwin.Strip(output)!) && Valid(mod.Commits, journal),
                $"a {operation} save of a clip whose mapped twin file is gone stages a new twin in its folder");
            var quiet = Prepare(mod, Request(AnimationDestination.InPlace, operation), Quiet(30));
            check(!quiet.Files.Any(f => f.Twin), $"and a {operation} save without sounds or effects stages none");
        }
    }

    private static void ReadOnlyTwinRefused(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Path.Combine(home, "Mod");
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, root, [5, 5]));
        var old = Path.Combine(root, OldTwin);
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            string? message = null;
            try { Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), Loud()); }
            catch (IOException e) { message = e.Message; }
            check(message?.Contains(Path.GetFullPath(old), StringComparison.Ordinal) == true, "a read-only twin is refused before anything is written, as a read-only clip is");
        }
        finally
        {
            File.SetAttributes(old, FileAttributes.Normal);
        }
    }

    private static void RaceCopyTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline, raceCopies: RaceCopy), Loud(),
            new Dictionary<string, byte[]> { [RaceCopy] = Loud(null) });
        var twins = journal.Files.Where(f => f.Twin).ToArray();
        check(twins.Length == 2 && twins.Any(t => t.GamePath == Clip && Fresh(t.RelativePath, SilentTwinMeta.Folder, Clip)) &&
              twins.SingleOrDefault(t => t.GamePath == RaceCopy) is { AddedFor: null, RaceCopy: true, BeforeHash: "" } copy &&
              Fresh(copy.RelativePath, RaceCopies.Folder + "no_sounds/", RaceCopy) &&
              File.ReadAllBytes(copy.Staged).SequenceEqual(SilentTwin.Strip(Loud(null))!),
            "an All races copy with sounds gets its own twin in the copies' no_sounds folder");
        check(Valid(mod.Commits, journal), "recovery accepts both twins");
    }

    private static void TwinsSkipMappedFiles(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "Mods", ModName);
        var config = Path.Combine(home, "Config");
        var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), new AnimationJournalStore(config),
            copyTarget: _ => Task.FromResult((ModName, root)));
        var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", AnimationPap.Hash([9]))],
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]), "[]");
        AnimationEditJournal Save(string? option, AnimationDestination destination = AnimationDestination.NewMod) => commits.PrepareAsync(
            Request(destination, AnimationOperation.EditTimeline, option), manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Clip, Loud()),
            CancellationToken.None).GetAwaiter().GetResult();

        var you = Save("You");
        var youTwin = you.Files.SingleOrDefault(f => f.Twin);
        check(youTwin != null && Fresh(youTwin.RelativePath, "You/no_sounds/", Clip), "a New mod save's twin goes in its option's no_sounds folder");
        var mapped = AnimationCommitService.MappedFiles(you.Files);
        check(mapped.Count == 1 && mapped[Clip]!.GetValue<string>() == you.Files.Single(f => !f.Twin).RelativePath,
            "a copy's Files map the clip's file, never its twin's");
        var meta = AnimationCommitService.NewModMetadata(you, manifest.ManipulationsJson, "Test");
        check(!meta.ToJsonString().Contains("no_sounds", StringComparison.Ordinal), "the new mod's own meta.json leaves the twin to the switch");

        var old = Save(null);
        check(old.Files.SingleOrDefault(f => f.Twin) is { } oldTwin && Fresh(oldTwin.RelativePath, "files/no_sounds/", Clip),
            "a New mod save without an option puts its twin in the files folder's no_sounds folder");

        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "meta.json"), ModMetadata.CreateV4ModMetadata(ModName, "Test", "", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        }).ToJsonString());
        var partner = Save("Partner", AnimationDestination.NewOption);
        check(partner.Files.SingleOrDefault(f => f.Twin) is { } partnerTwin && partner.OptionFolder is { } folder &&
              Fresh(partnerTwin.RelativePath, folder + "no_sounds/", Clip),
            "a New option save's twin goes in its option's no_sounds folder");
        check(Valid(commits, you) && Valid(commits, old) && Valid(commits, partner), "recovery accepts a copy's twins");
    }

    private static void ActivationChecksTwinFile(Action<bool, string> check, Action<Action, string> reject)
    {
        var clip = new AnimationFileChange(Clip, @"D:\Mods\Mod\files\pose.ie01234567.pap", "Mod", @"D:\Mods\Mod", "files/pose.ie01234567.pap",
            "", "a", "", "s1");
        var twin = clip with { Target = @"D:\Mods\Mod\instant_edit\no_sounds\pose.pap", RelativePath = "instant_edit/no_sounds/pose.pap", AfterHash = "b", Twin = true };
        var validated = new List<AnimationFileChange>();
        AnimationCommitService.VerifyActivationAsync([clip, twin], _ => Task.FromResult(clip.Target), validated.Add, () => Task.CompletedTask)
            .GetAwaiter().GetResult();
        check(validated.SequenceEqual([clip, twin]), "activation checks a twin's file, not what its game path resolves to (the clip)");
        reject(() => AnimationCommitService.VerifyActivationAsync([clip], _ => Task.FromResult(twin.Target), validated.Add, () => Task.CompletedTask)
            .GetAwaiter().GetResult(), "the clip itself still has to be what its game path resolves to");

        // Sounds and effects already Off, or a twin option picked: the clip's game path resolves to the twin this save wrote for it.
        validated.Clear();
        AnimationCommitService.VerifyActivationAsync([clip, twin], _ => Task.FromResult(twin.Target), validated.Add, () => Task.CompletedTask)
            .GetAwaiter().GetResult();
        check(validated.SequenceEqual([clip, twin]), "a clip resolving to the twin its save wrote passes activation, both files still checked");
        var other = twin with { GamePath = "chara/human/c0801/animation/a0001/bt_common/emote/pose05_loop.pap", Target = @"D:\Mods\Mod\instant_edit\no_sounds\other.pap" };
        reject(() => AnimationCommitService.VerifyActivationAsync([clip, other], _ => Task.FromResult(other.Target), _ => { }, () => Task.CompletedTask)
            .GetAwaiter().GetResult(), "a twin the save wrote for another game path doesn't stand in for the clip");
        reject(() => AnimationCommitService.VerifyActivationAsync([clip, twin], _ => Task.FromResult(@"D:\Mods\Mod\instant_edit\no_sounds\stale.pap"), _ => { },
            () => Task.CompletedTask).GetAwaiter().GetResult(), "nor does another twin file at the clip's game path");
    }

    private const string Changed = "The mod changed after this save. Undo will not discard newer work.";
    private const string Later = "A later save added an option after this one. Undo that one first.";

    private static string? Message(Action action)
    {
        try { action(); return null; }
        catch (Exception e) { return e.Message; }
    }

    private static JsonObject Meta(string root) => JsonNode.Parse(MetaText(root))!.AsObject();

    /// <summary>The mod's meta.json by meaning, its LastWrite left out: keys in any order, numbers by value.</summary>
    private static string Unstamped(string root)
    {
        var meta = Meta(root);
        meta.Remove("LastWrite");
        return ModMetadata.Canonical(meta);
    }

    private static JsonObject? Group(JsonObject meta, string name) =>
        meta["Groups"]?.AsArray().OfType<JsonObject>().FirstOrDefault(group => group["Name"]?.GetValue<string>() == name);

    private static string[] Names(JsonObject? group) =>
        [.. group?["Options"]?.AsArray().OfType<JsonObject>().Select(option => option["Name"]!.GetValue<string>()) ?? []];

    private static string? Mapped(JsonNode? container, string gamePath) => container?["Files"]?[gamePath]?.GetValue<string>();

    /// <summary>A file's backup, found as the commit service finds it.</summary>
    private static Func<AnimationFileChange, string> Backup(Mod mod) => file =>
        mod.Backups.Resolve(mod.Backups.Describe(file.ModDirectory, file.RenamedFromRelativePath ?? file.RelativePath).Id, Path.GetFileName(file.Backup));

    /// <summary>
    /// An In place commit's steps, as the commit service runs them: each file from its staged copy, backed up and renamed, the added
    /// ones mapped beside their clip, the attach overrides, then (unless <paramref name="twins"/> is false: a stop before it) the Sounds
    /// and effects switch.
    /// </summary>
    private static void Commit(Mod mod, AnimationEditJournal journal, bool twins = true)
    {
        for (var i = 0; i < journal.Files.Count; i++)
        {
            var file = journal.Files[i];
            if (file.AddedFor != null)
            {
                AnimationCommitService.WriteAdded(file, journal.Files, inPlace: true);
                continue;
            }
            var renamed = file.RenamedFromRelativePath != null;
            if (file.BeforeHash.Length > 0)
            {
                var old = renamed ? Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!)) : file.Target;
                journal.Files[i] = file = file with { Backup = mod.Backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath ?? file.RelativePath) };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            if (renamed) AnimationCommitService.FinishRename(file);
        }
        if (journal.Manipulations is { } atch && atch.Added.Count + atch.Removed.Count > 0)
            ModMetadata.AddAnimationManipulations(atch.ModRoot, atch.For, atch.Added, changes => atch.Changes = [.. changes], atch.Removed);
        if (twins) mod.Commits.WriteTwinMetadata(journal);
        journal.State = "Activated";
    }

    /// <summary>An In place undo's steps for one save (or its rollback, by its State), as the commit service runs them: its checks, then its writes.</summary>
    private static void Undo(Mod mod, AnimationEditJournal journal)
    {
        AnimationCommitService.CheckBatchUndo([journal], Backup(mod));
        journal.State = "Undoing";
        AnimationCommitService.UndoInPlaceFiles(journal, Backup(mod));
    }

    private static AnimationEditJournal PrepareModFile(Mod mod, AnimationBakeRequest request, byte[] output) =>
        mod.Commits.PrepareAsync(request, mod.Manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Clip, output), CancellationToken.None, everyMapping: true)
            .GetAwaiter().GetResult();

    /// <summary>
    /// A mod's file saved as that file (Apply preset to a mod): every place the mod maps it follows, at any game path and in any option, its twin
    /// too; an option's other file doesn't, and undo puts it all back.
    /// </summary>
    private static void ModFileTakesEveryPlace(string home, Action<bool, string> check)
    {
        const string other = "files/other.pap";
        var mod = InPlace(home, Loud(), meta =>
        {
            meta["DefaultData"]!["Files"]![RaceCopy] = ClipFile;
            meta["Groups"] = new JsonArray(new JsonObject
            {
                ["Name"] = "Style", ["Type"] = "Single",
                ["Options"] = new JsonArray(new JsonObject { ["Name"] = "Slow", ["Files"] = new JsonObject { [Clip] = @"files\pose.pap" } },
                    new JsonObject { ["Name"] = "Fast", ["Files"] = new JsonObject { [Clip] = other } }),
            });
            return WithTwin(meta, Path.Combine(home, "Mod"), Quiet(30));
        });
        File.WriteAllBytes(Path.Combine(mod.Root, "files", "other.pap"), Quiet(20));
        var before = Unstamped(mod.Root);
        var twinPlaces = ModMetadata.GamePathsOf(Meta(mod.Root), OldTwin);
        var journal = PrepareModFile(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud("emot/dance"));
        var clip = journal.Files.Single(f => !f.Twin);
        check(clip.EveryMapping && journal.Files.Where(f => f.Twin).ToArray() is [{ EveryMapping: true, RenamedFromRelativePath: OldTwin }],
            "a mod's file saved as itself is marked so, and renames the twin it has");
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        var twin = journal.Files.Single(f => f.Twin);
        check(ModMetadata.GamePathsOf(meta, ClipFile).Count == 0 && ModMetadata.GamePathsOf(meta, clip.RelativePath).Order().SequenceEqual(new[] { Clip, RaceCopy }.Order()) &&
              Mapped(Group(meta, "Style")!["Options"]![0], Clip) == clip.RelativePath.Replace('/', '\\'),
            "each race's path and each option that mapped the file maps the saved one, in the mod's own separators");
        check(Mapped(Group(meta, "Style")!["Options"]!.AsArray().First(option => option!["Name"]!.GetValue<string>() == "Fast"), Clip) == other,
            "an option with a file of its own at the same path keeps it");
        check(twinPlaces.Count > 0 && ModMetadata.GamePathsOf(meta, OldTwin).Count == 0 && ModMetadata.GamePathsOf(meta, twin.RelativePath).SequenceEqual(twinPlaces),
            "the twin is renamed wherever it was mapped");
        check(mod.Store.Load().Single(j => j.Id == journal.Id).Files.Single(f => !f.Twin).EveryMapping, "the journal keeps the mark for its undo");
        AnimationCommitService.VerifyActivationAsync([clip], _ => Task.FromResult(@"D:\Mods\Else\pose.pap"), _ => { }, () => Task.CompletedTask).GetAwaiter().GetResult();
        check(true, "a mod's file saved as itself needn't be what the collection plays");

        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(Loud()) && !File.Exists(clip.Target) && !File.Exists(twin.Target),
            "undo maps every place back to the file from before");
    }

    /// <summary>
    /// A file two races share, saved as itself, then saved again for one race: the file stays for the other race, so only the journals tell that
    /// the first save's undo has to wait.
    /// </summary>
    private static void ModFileUndoWaitsForLaterPlace(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30), meta =>
        {
            meta["DefaultData"]!["Files"]![RaceCopy] = ClipFile;
            return meta;
        });
        var before = Unstamped(mod.Root);
        var wide = PrepareModFile(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(31));
        Commit(mod, wide);
        var clip = wide.Files.Single();
        var reread = mod with
        {
            Manifest = new AnimationDependencyManifest([new AnimationResource(RaceCopy, clip.Target, clip.AfterHash, "Mod", mod.Root, clip.RelativePath)],
                ImmutableDictionary<string, byte[]>.Empty),
        };
        var later = SaveClip(reread, RaceCopy, Quiet(32));
        Commit(reread, later);
        var files = Meta(mod.Root)["DefaultData"];
        check(File.Exists(clip.Target) && Mapped(files, Clip) == clip.RelativePath && Mapped(files, RaceCopy) == later.Files.Single().RelativePath,
            "a later save for one race leaves the shared file to the other race");
        check(AnimationEditService.LaterEditTookPlace(wide, [wide, later]) && !AnimationEditService.LaterEditTookPlace(later, [wide, later]),
            "undoing the shared file's save waits for that later save, which undoes on its own");
        Undo(reread, later);
        later.State = "Undone";
        check(!AnimationEditService.LaterEditTookPlace(wide, [wide, later]), "and goes ahead once the later save is undone");
        Undo(mod, wide);
        check(Unstamped(mod.Root) == before && !File.Exists(clip.Target) && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(Quiet(30)),
            "leaving both races on the file from before");
    }

    /// <summary>A mod's file saved as itself gets no twin it didn't have, and only a timeline save in place can be one.</summary>
    private static void ModFileMakesNoTwin(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var mod = InPlace(home, Quiet(30));
        check(PrepareModFile(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud()).Files is [{ Twin: false, EveryMapping: true }],
            "a mod's file saved as itself makes no new twin, with sounds in it too");
        reject(() => PrepareModFile(mod, Request(AnimationDestination.NewMod, AnimationOperation.EditTimeline), Loud()), "a new mod can't take every mapping");
    }

    private static void InPlaceCommitPlacesTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal);
        var twin = journal.Files.Single(f => f.Twin);
        var clip = journal.Files.Single(f => !f.Twin);
        var meta = Meta(mod.Root);
        var toggle = Group(meta, SilentTwinMeta.Group);
        check(toggle?["Type"]?.GetValue<string>() == "Single" && Names(toggle) is [SilentTwinMeta.On, SilentTwinMeta.Off] &&
              Mapped(toggle!["Options"]![1], Clip) == twin.RelativePath && Mapped(toggle["Options"]![0], Clip) == null &&
              Mapped(meta["DefaultData"], Clip) == clip.RelativePath,
            "an In place commit maps the clip's twin in the Off option of a new Sounds and effects switch, the clip in the default files");
        check(File.ReadAllBytes(twin.Target).SequenceEqual(File.ReadAllBytes(twin.Staged)), "the twin's file holds its staged bytes");
        check(journal.TwinEdits.Count > 0 && mod.Store.Load().Single(j => j.Id == journal.Id).TwinEdits.SequenceEqual(journal.TwinEdits),
            "the journal keeps what the save changed in the switch");

        Undo(mod, journal);
        check(Unstamped(mod.Root) == before, "undo takes the switch out, leaving meta.json as it was before the save");
        check(!File.Exists(twin.Target) && !File.Exists(clip.Target) && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(Quiet(30)),
            "undo takes the twin's file away and puts the clip back");
        AnimationCommitService.UndoInPlaceFiles(journal, Backup(mod));
        check(Unstamped(mod.Root) == before, "undoing again after a stop changes nothing");
    }

    /// <summary>Penumbra saving the mod again before the undo: keys in another order, indented, paths with backslashes.</summary>
    private static void TwinUndoAfterRewrite(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal);
        static JsonNode? Rewritten(JsonNode? node) => node switch
        {
            JsonObject item => new JsonObject(item.Reverse().Select(pair => KeyValuePair.Create(pair.Key, Rewritten(pair.Value)))),
            JsonArray list => new JsonArray([.. list.Select(Rewritten)]),
            _ => node?.DeepClone(),
        };
        var meta = (JsonObject)Rewritten(Meta(mod.Root))!;
        foreach (var files in new[] { meta["DefaultData"] }.Concat(meta["Groups"]!.AsArray().SelectMany(g => g!["Options"]!.AsArray())).Select(c => c!["Files"]!.AsObject()))
            foreach (var key in files.Select(pair => pair.Key).ToArray())
                files[key] = files[key]!.GetValue<string>().Replace('/', '\\');
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        var twin = journal.Files.Single(f => f.Twin);
        check(Message(() => Undo(mod, journal)) == null, "undo still knows its switch after Penumbra wrote meta.json again");
        var after = Meta(mod.Root);
        check(Group(after, SilentTwinMeta.Group) == null && Mapped(after["DefaultData"], Clip)?.Replace('\\', '/') == ClipFile && !File.Exists(twin.Target),
            "and takes it out, with the twin's file");
    }

    private static void NewModHasToggle(string home, Action<bool, string> check)
    {
        foreach (var option in new[] { null, "You" })
        {
            var root = Path.Combine(home, option ?? "Default", ModName);
            var config = Path.Combine(home, option ?? "Default", "Config");
            var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), new AnimationJournalStore(config),
                copyTarget: _ => Task.FromResult((ModName, root)));
            var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", AnimationPap.Hash([9]))],
                ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]), "[]");
            var journal = commits.PrepareAsync(Request(AnimationDestination.NewMod, AnimationOperation.EditTimeline, option), manifest,
                ImmutableDictionary<string, byte[]>.Empty.Add(Clip, Loud()), CancellationToken.None).GetAwaiter().GetResult();
            // The commit's steps for a new mod: its folder and marker, every file, its meta.json, the switch, then the mod's hashes.
            Directory.CreateDirectory(root);
            AnimationJournalStore.WriteAtomic(Path.Combine(root, ".instant-edit-animation.json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { journal.Id }));
            foreach (var file in journal.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            }
            AnimationJournalStore.WriteAtomic(Path.Combine(root, "meta.json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(AnimationCommitService.NewModMetadata(journal, manifest.ManipulationsJson, "Test")));
            commits.WriteTwinMetadata(journal);
            journal.ModFileHashes = AnimationCommitService.ModHashes(root);
            journal.State = "Completed";
            var meta = Meta(root);
            var twin = journal.Files.Single(f => f.Twin);
            if (option == null)
            {
                var toggle = Group(meta, SilentTwinMeta.Group);
                check(Names(toggle) is [SilentTwinMeta.On, SilentTwinMeta.Off] && Mapped(toggle!["Options"]![1], Clip) == twin.RelativePath &&
                      Mapped(meta["DefaultData"], Clip) == journal.Files.Single(f => !f.Twin).RelativePath,
                    "a New mod save without an option gets the Sounds and effects switch, Off mapping the twin");
            }
            else
            {
                var actors = Group(meta, AnimationOptionMeta.ActorsGroup);
                check(Names(actors) is ["You", "You (no sounds)"] && Mapped(actors!["Options"]![1], Clip) == twin.RelativePath &&
                      Mapped(actors["Options"]![0], Clip) == journal.Files.Single(f => !f.Twin).RelativePath && Group(meta, SilentTwinMeta.Group) == null,
                    "a New mod save with an option gets its twin option after it, mapping the twin");
            }
            check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null,
                $"the new mod's undo accepts its own switch ({(option == null ? "default files" : "option")})");
        }
    }

    /// <summary>Save as option twice into one group: A, then B. B's undo goes first and leaves A's twin option; A's alone is refused till then.</summary>
    private static void OptionTwinUndoOrder(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "Mods", ModName);
        var config = Path.Combine(home, "Config");
        var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), new AnimationJournalStore(config),
            copyTarget: _ => Task.FromResult((ModName, root)));
        var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", AnimationPap.Hash([9]))],
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]), "[]");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "meta.json"), ModMetadata.CreateV4ModMetadata(ModName, "Test", "", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        }).ToJsonString());
        var before = Unstamped(root);
        AnimationEditJournal Save(string option)
        {
            var journal = commits.PrepareAsync(Request(AnimationDestination.NewOption, AnimationOperation.EditTimeline, option), manifest,
                ImmutableDictionary<string, byte[]>.Empty.Add(Clip, Loud()), CancellationToken.None).GetAwaiter().GetResult();
            foreach (var file in journal.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            }
            commits.WriteOptionMetadata(journal, manifest.ManipulationsJson);
            commits.WriteTwinMetadata(journal);
            journal.State = "Completed";
            return journal;
        }
        var a = Save("A");
        var b = Save("B");
        var actors = Group(Meta(root), AnimationOptionMeta.ActorsGroup);
        check(Names(actors) is ["A", "A (no sounds)", "B", "B (no sounds)"], "two saves into one group end A, A (no sounds), B, B (no sounds)");
        check(Message(() => AnimationCommitService.CheckOptionUndo(a)) == Later, "A's undo while B is there is refused, as for any later option");
        check(Message(() => AnimationCommitService.CheckOptionUndo(b)) == null, "B's undo counts its own twin option as its own");
        check(Message(() => AnimationCommitService.CheckBatchUndo([b, a], _ => "")) == null, "undone together, newest first, both pass the batch's check");

        b.State = "Undoing";
        AnimationCommitService.UndoOption(b);
        var meta = Meta(root);
        actors = Group(meta, AnimationOptionMeta.ActorsGroup);
        check(Names(actors) is ["A", "A (no sounds)"] && Mapped(actors!["Options"]![1], Clip) == a.Files.Single(f => f.Twin).RelativePath &&
              b.Files.All(f => !File.Exists(f.Target)) && a.Files.All(f => File.Exists(f.Target)),
            "undoing B takes B and its twin option out, and leaves A's twin option and files");
        AnimationCommitService.UndoOption(b);
        check(Names(Group(Meta(root), AnimationOptionMeta.ActorsGroup)) is ["A", "A (no sounds)"], "undoing B again after a stop changes nothing");

        check(Message(() => AnimationCommitService.CheckOptionUndo(a)) == null, "then A's undo passes");
        a.State = "Undoing";
        AnimationCommitService.UndoOption(a);
        check(Unstamped(root) == before, "and leaves meta.json as it was before both saves");
    }

    private static void RollbackRemovesTwin(string home, Action<bool, string> check)
    {
        // Stopped after the switch was written (activation failed).
        var mod = InPlace(Path.Combine(home, "After"), Quiet(30));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal);
        journal.State = "RecoveryRequired";
        Undo(mod, journal);
        var twin = journal.Files.Single(f => f.Twin);
        check(Unstamped(mod.Root) == before && !File.Exists(twin.Target) && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(Quiet(30)),
            "a rollback after the switch was written takes it, the twin and the clip back");

        // Stopped after the twin's file and before the switch.
        mod = InPlace(Path.Combine(home, "Between"), Quiet(30));
        before = Unstamped(mod.Root);
        journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal, twins: false);
        journal.State = "RecoveryRequired";
        twin = journal.Files.Single(f => f.Twin);
        check(File.Exists(twin.Target), "the twin's file is written before the switch");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && !File.Exists(twin.Target), "a rollback before the switch takes the twin's file away");

        // Stopped after the journal kept the switch's edits and before meta.json took them.
        mod = InPlace(Path.Combine(home, "Journaled"), Quiet(30));
        before = Unstamped(mod.Root);
        journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal, twins: false);
        var unwritten = File.ReadAllBytes(Path.Combine(mod.Root, "meta.json"));
        mod.Commits.WriteTwinMetadata(journal);
        File.WriteAllBytes(Path.Combine(mod.Root, "meta.json"), unwritten);
        twin = journal.Files.Single(f => f.Twin);
        check(journal.TwinEdits.Count > 0 && Message(() => AnimationCommitService.CheckBatchUndo([journal], Backup(mod))) == null,
            "a finished save whose switch is gone from meta.json is undone as one whose switch was taken back already");
        journal.State = "RecoveryRequired";
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && !File.Exists(twin.Target), "a rollback whose switch never reached meta.json still takes everything back");
    }

    private static void RemovedLastEventUnplaces(string home, Action<bool, string> check)
    {
        var oldTwin = SilentTwin.Strip(Loud(null))!;
        var root = Path.Combine(home, "Mod");
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, root, oldTwin));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(30));
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        check(Group(meta, SilentTwinMeta.Group) == null && Mapped(meta["DefaultData"], Clip) == journal.Files.Single().RelativePath,
            "a timeline save that takes out the clip's last sound and effect takes its twin and the switch out");
        check(!File.Exists(Path.Combine(root, OldTwin)) && journal.DroppedTwins is [{ RelativePath: OldTwin, Twin: true } dropped] &&
              dropped.BeforeHash == AnimationPap.Hash(oldTwin) && mod.Store.Load().Single(j => j.Id == journal.Id).DroppedTwins.Count == 1,
            "the old twin's file goes, backed up first");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && File.ReadAllBytes(Path.Combine(root, OldTwin)).SequenceEqual(oldTwin) &&
              File.ReadAllBytes(Path.Combine(root, ClipFile)).SequenceEqual(Loud(null)),
            "undo brings the switch, the old twin and the clip back");

        var missingRoot = Path.Combine(home, "Missing", "Mod");
        var missing = InPlace(Path.Combine(home, "Missing"), Loud(null), meta => WithTwin(meta, missingRoot, oldTwin));
        File.Delete(Path.Combine(missingRoot, OldTwin));
        before = Unstamped(missing.Root);
        journal = Prepare(missing, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(30));
        Commit(missing, journal);
        check(Group(Meta(missing.Root), SilentTwinMeta.Group) == null && journal.DroppedTwins.Count == 0,
            "a twin whose file is gone comes out of the switch with nothing to back up");
        Undo(missing, journal);
        check(Unstamped(missing.Root) == before, "and its undo puts the switch back as it was");

        var lockedRoot = Path.Combine(home, "Locked", "Mod");
        var locked = InPlace(Path.Combine(home, "Locked"), Loud(null), meta => WithTwin(meta, lockedRoot, oldTwin));
        var path = Path.Combine(lockedRoot, OldTwin);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            check(Message(() => Prepare(locked, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(30)))
                  ?.Contains(Path.GetFullPath(path), StringComparison.Ordinal) == true, "a read-only twin the save would take out is refused before anything is written");
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    private const string Second = "chara/human/c0801/animation/a0001/bt_common/emote/pose05_loop.pap";
    private const string SecondFile = "files/pose2.pap";
    private const string SecondCopy = "chara/human/c0101/animation/a0001/bt_common/emote/pose05_loop.pap";
    private const string PropModel = "chara/weapon/w9001/obj/body/b9001/model/w9001b9001.mdl";

    /// <summary>A mod whose single-select group Poses has an option Sit mapping the clip and a second clip, then an empty Stand.</summary>
    private static Mod PosesMod(string home)
    {
        var root = Path.Combine(home, "Mod");
        Directory.CreateDirectory(Path.Combine(root, "files"));
        File.WriteAllBytes(Path.Combine(root, ClipFile), Quiet(30));
        File.WriteAllBytes(Path.Combine(root, SecondFile), Quiet(40));
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0",
            new JsonObject { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() });
        var poses = AnimationOptionMeta.NewGroup("Poses", "Single", 0);
        poses["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("Sit", 0, new JsonObject { [Clip] = ClipFile, [Second] = SecondFile }, new JsonArray()));
        poses["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("Stand", 1, new JsonObject(), new JsonArray()));
        meta["Groups"]!.AsArray().Add(poses);
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var manifest = new AnimationDependencyManifest([
                new AnimationResource(Clip, Path.Combine(root, ClipFile), AnimationPap.Hash(Quiet(30)), "Mod", root, ClipFile),
                new AnimationResource(Second, Path.Combine(root, SecondFile), AnimationPap.Hash(Quiet(40)), "Mod", root, SecondFile)],
            ImmutableDictionary<string, byte[]>.Empty);
        return new Mod(new AnimationCommitService(null!, null!, backups, store), store, root, manifest, backups);
    }

    /// <summary>An In place save of <paramref name="gamePath"/> alone, a timeline save unless <paramref name="request"/> says otherwise.</summary>
    private static AnimationEditJournal SaveClip(Mod mod, string gamePath, byte[] output, AnimationBakeRequest? request = null,
        IReadOnlyDictionary<string, byte[]>? added = null) =>
        mod.Commits.PrepareAsync(request ?? Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), mod.Manifest,
            ImmutableDictionary<string, byte[]>.Empty.Add(gamePath, output), CancellationToken.None,
            added == null ? null : (gamePath, added, null, null, null)).GetAwaiter().GetResult();

    /// <summary><paramref name="mod"/> as a save after <paramref name="journal"/> reads it: the clip where that save left it.</summary>
    private static Mod After(Mod mod, AnimationEditJournal journal)
    {
        var clip = journal.Files.Single(f => !f.Twin && f.GamePath == Clip);
        return mod with
        {
            Manifest = new AnimationDependencyManifest([new AnimationResource(Clip, clip.Target, clip.AfterHash, "Mod", mod.Root, clip.RelativePath)],
                ImmutableDictionary<string, byte[]>.Empty),
        };
    }

    /// <summary>An In place save of a second clip of an option that has its twin option already: it joins that twin option.</summary>
    private static void SecondClipIntoTwinOption(string home, Action<bool, string> check)
    {
        var mod = PosesMod(home);
        var root = mod.Root;
        var initial = Unstamped(root);

        var first = SaveClip(mod, Clip, Loud());
        Commit(mod, first);
        var afterFirst = Unstamped(root);
        var second = SaveClip(mod, Second, Loud());
        Commit(mod, second);
        var options = Group(Meta(root), "Poses")!["Options"]!.AsArray();
        check(Names(Group(Meta(root), "Poses")) is ["Sit", "Stand", "Sit (no sounds)"] &&
              Mapped(options[2], Clip) == first.Files.Single(f => f.Twin).RelativePath && Mapped(options[2], Second) == second.Files.Single(f => f.Twin).RelativePath &&
              Mapped(options[0], Second) == second.Files.Single(f => !f.Twin).RelativePath,
            "a second clip of the option joins its twin option, which keeps the first clip's twin");
        Undo(mod, second);
        check(Unstamped(root) == afterFirst && !File.Exists(second.Files.Single(f => f.Twin).Target), "undoing the second save leaves the twin option as the first left it");
        Undo(mod, first);
        check(Unstamped(root) == initial, "undoing the first takes the twin option out");
    }

    /// <summary>The mod changed between prepare and commit so the switch can't take the twin: the commit leaves no twin behind.</summary>
    private static void ReprobeDropsUnplacedTwin(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        var twin = journal.Files.Single(f => f.Twin);
        var meta = Meta(mod.Root);
        meta["DefaultData"]!["Files"] = new JsonObject();
        meta["Groups"]!.AsArray().Add(new JsonObject
        {
            ["Type"] = "Combining", ["Name"] = "Mix",
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "Left" }),
            ["Containers"] = new JsonArray(new JsonObject(), new JsonObject { ["Files"] = new JsonObject { [Clip] = ClipFile } }),
        });
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString());
        Commit(mod, journal);
        check(!journal.Files.Any(f => f.Twin) && !File.Exists(twin.Target) && Group(Meta(mod.Root), SilentTwinMeta.Group) == null &&
              !mod.Store.Load().Single(j => j.Id == journal.Id).Files.Any(f => f.Twin),
            "a twin the switch can no longer take at commit is deleted and dropped from the journal");
    }

    /// <summary>A sound added beside a clip that has a twin goes where the clip is, never into the Off option.</summary>
    private static void AddedSoundSkipsOff(string home, Action<bool, string> check)
    {
        const string Sound = "sound/instant_edit/pose_0011aabb.scd";
        var root = Path.Combine(home, "Mod");
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, root, SilentTwin.Strip(Loud(null))!));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud(),
            new Dictionary<string, byte[]> { [Sound] = [2] });
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        var off = Group(meta, SilentTwinMeta.Group)!["Options"]![1];
        check(Mapped(meta["DefaultData"], Sound) == journal.Files.Single(f => f.GamePath == Sound).RelativePath && Mapped(off, Sound) == null &&
              Mapped(off, Clip) == journal.Files.Single(f => f.Twin).RelativePath,
            "an added sound is mapped beside the clip and not in the Off option, which maps the clip's new twin");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before, "undo leaves meta.json as it was");
    }

    /// <summary>The switch maps a twin whose file is gone: the save's new twin takes its place, and undo points the switch back at the old path.</summary>
    private static void MissingTwinRepointed(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "Mod");
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, root, [5, 5]));
        File.Delete(Path.Combine(root, OldTwin));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal);
        var twin = journal.Files.Single(f => f.Twin);
        check(journal.TwinEdits is [{ Kind: "map", Previous: OldTwin } edit] && edit.Relative == twin.RelativePath &&
              Mapped(Group(Meta(mod.Root), SilentTwinMeta.Group)!["Options"]![1], Clip) == twin.RelativePath,
            "a missing twin's mapping is pointed at the new twin, the old path kept to undo it");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && !File.Exists(twin.Target), "undo points the Off option back at the old path and takes the new twin away");
    }

    /// <summary>A prop's attach override saved beside a clip with a switch: it stays out of the Off option, so a later quiet save can take the switch out.</summary>
    private static void AttachSkipsSwitch(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "Mod");
        var mod = InPlace(home, Loud(null), meta => WithTwin(meta, root, SilentTwin.Strip(Loud(null))!));
        var before = Unstamped(root);
        var atch = new AtchManipulation(801, "tsl", 2, new AtchEntry("n_buki_r", 1.5f, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero));
        var prop = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud(), atch: atch);
        Commit(mod, prop);
        var meta = Meta(root);
        var off = Group(meta, SilentTwinMeta.Group)!["Options"]![1]!;
        check(((off["Manipulations"] as JsonArray)?.Count ?? 0) == 0 && meta["DefaultData"]!["Manipulations"]!.AsArray().Count == 1,
            "an attach override saved beside a clip with a switch goes where the clip is, never into the Off option");
        var quiet = Prepare(After(mod, prop), Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Quiet(30));
        Commit(mod, quiet);
        check(Group(Meta(root), SilentTwinMeta.Group) == null, "a later save without sounds or effects then takes the switch out");
        Undo(mod, quiet);
        Undo(mod, prop);
        check(Unstamped(root) == before, "undoing both, newest first, leaves meta.json as it was");
    }

    /// <summary>
    /// A prop and an All races copy saved beside a clip without sounds, in an option whose twin option another clip's twin made: both the
    /// option and its twin option map them, and undo takes them out of both.
    /// </summary>
    private static void QuietClipAddsToTwinOption(string home, Action<bool, string> check)
    {
        var mod = PosesMod(home);
        var initial = Unstamped(mod.Root);
        var first = SaveClip(mod, Clip, Loud());
        Commit(mod, first);
        var afterFirst = Unstamped(mod.Root);
        var second = SaveClip(mod, Second, Quiet(41), Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline, raceCopies: SecondCopy),
            new Dictionary<string, byte[]> { [PropModel] = [1, 2], [SecondCopy] = Quiet(50) });
        Commit(mod, second);
        var options = Group(Meta(mod.Root), "Poses")!["Options"]!.AsArray();
        var prop = second.Files.Single(f => f.GamePath == PropModel).RelativePath;
        var copy = second.Files.Single(f => f.GamePath == SecondCopy).RelativePath;
        check(Names(Group(Meta(mod.Root), "Poses")) is ["Sit", "Stand", "Sit (no sounds)"] && !second.Files.Any(f => f.Twin) &&
              Mapped(options[0], PropModel) == prop && Mapped(options[2], PropModel) == prop &&
              Mapped(options[0], SecondCopy) == copy && Mapped(options[2], SecondCopy) == copy &&
              Mapped(options[2], Second) == second.Files.Single(f => f.GamePath == Second).RelativePath &&
              Mapped(options[2], Clip) == first.Files.Single(f => f.Twin).RelativePath,
            "a quiet clip's prop and race copy go into its option and that option's twin option alike");
        Undo(mod, second);
        check(Unstamped(mod.Root) == afterFirst, "undo takes them out of both, leaving the twin option as the first save left it");
        Undo(mod, first);
        check(Unstamped(mod.Root) == initial, "and undoing the first save takes the twin option out");
    }

    /// <summary>
    /// Between two saves with sounds, Penumbra's Normalize Mod copies each option's files to "Poses/{option}/{game path}" and the user
    /// rewrites the twin option's description: the second save still finds that twin option, renames its twin in place, and makes no
    /// second one.
    /// </summary>
    private static void NormalizedTwinOptionReused(string home, Action<bool, string> check)
    {
        var mod = PosesMod(home);
        var first = SaveClip(mod, Clip, Loud(), added: new Dictionary<string, byte[]> { ["sound/instant_edit/pose_0011aabb.scd"] = [2] });
        Commit(mod, first);
        var meta = Meta(mod.Root);
        foreach (var option in Group(meta, "Poses")!["Options"]!.AsArray().OfType<JsonObject>())
            foreach (var (key, value) in option["Files"]!.AsObject().Select(pair => (pair.Key, pair.Value!.GetValue<string>())).ToList())
            {
                var moved = $"Poses\\{option["Name"]!.GetValue<string>()}\\{key.Replace('/', '\\')}";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(mod.Root, moved))!);
                File.Copy(Path.Combine(mod.Root, value), Path.Combine(mod.Root, moved), true);
                option["Files"]![key] = moved;
            }
        Group(meta, "Poses")!["Options"]![2]!["Description"] = "Sit, quiet.";
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString());
        var clipRelative = "Poses/Sit/" + Clip;
        var clipPath = Path.Combine(mod.Root, clipRelative);
        var normalized = mod with
        {
            Manifest = new AnimationDependencyManifest([new AnimationResource(Clip, clipPath, AnimationPap.Hash(File.ReadAllBytes(clipPath)), "Mod", mod.Root, clipRelative)],
                ImmutableDictionary<string, byte[]>.Empty),
        };

        var second = SaveClip(normalized, Clip, Loud("emot/cry"), added: new Dictionary<string, byte[]> { ["sound/instant_edit/pose_0022ccdd.scd"] = [3] });
        Commit(mod, second);
        var twin = second.Files.Single(f => f.Twin);
        var options = Group(Meta(mod.Root), "Poses")!["Options"]!.AsArray();
        check(Names(Group(Meta(mod.Root), "Poses")) is ["Sit", "Stand", "Sit (no sounds)"] && Mapped(options[2], Clip)?.Replace('\\', '/') == twin.RelativePath &&
              twin.RenamedFromRelativePath == "Poses/Sit (no sounds)/" + Clip && options[2]!["Description"]!.GetValue<string>() == "Sit, quiet.",
            "a normalized twin option whose description the user rewrote takes the next save's twin, renamed in its folder, and no second twin option is made");
    }

    /// <summary>A rebake only keeps twins in step: it makes no switch or twin option for a place that took the clip since.</summary>
    private static void RebakeMakesNoNewPlace(string home, Action<bool, string> check)
    {
        var stripped = SilentTwin.Strip(Loud(null))!;
        static JsonObject Poses() => AnimationOptionMeta.NewGroup("Poses", "Single", 0);
        static JsonObject Sit() => AnimationOptionMeta.NewOption("Sit", 0, new JsonObject { [Clip] = ClipFile }, new JsonArray());

        // The default files' clip has a twin; an option took the clip since.
        var defaultRoot = Path.Combine(home, "Default", "Mod");
        var inDefault = InPlace(Path.Combine(home, "Default"), Loud(null), meta =>
        {
            var placed = WithTwin(meta, defaultRoot, stripped);
            var poses = Poses();
            poses["Options"]!.AsArray().Add(Sit());
            placed["Groups"]!.AsArray().Add(poses);
            return placed;
        });
        var before = Unstamped(defaultRoot);
        var journal = Prepare(inDefault, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), Loud());
        Commit(inDefault, journal);
        var meta = Meta(defaultRoot);
        check(Names(Group(meta, "Poses")) is ["Sit"] && !journal.TwinEdits.Any(edit => edit.Kind is "group" or "option") &&
              Mapped(Group(meta, SilentTwinMeta.Group)!["Options"]![1], Clip) == journal.Files.Single(f => f.Twin).RelativePath,
            "a rebake moves the Off option to the new twin and makes no twin option for an option that took the clip since");
        Undo(inDefault, journal);
        check(Unstamped(defaultRoot) == before, "and its undo leaves meta.json as it was");

        // An option's clip has a twin option; the default files took the clip since.
        var optionRoot = Path.Combine(home, "Option", "Mod");
        var inOption = InPlace(Path.Combine(home, "Option"), Loud(null), meta =>
        {
            meta["DefaultData"]!["Files"] = new JsonObject();
            var poses = Poses();
            poses["Options"]!.AsArray().Add(Sit());
            meta["Groups"]!.AsArray().Add(poses);
            var placed = SilentTwinMeta.Place(meta, Clip, ClipFile, OldTwin).Meta;
            placed["DefaultData"]!["Files"]![Clip] = ClipFile;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(optionRoot, OldTwin))!);
            File.WriteAllBytes(Path.Combine(optionRoot, OldTwin), stripped);
            return placed;
        });
        before = Unstamped(optionRoot);
        journal = Prepare(inOption, Request(AnimationDestination.InPlace, AnimationOperation.ExcludeBones), Loud());
        Commit(inOption, journal);
        meta = Meta(optionRoot);
        check(Group(meta, SilentTwinMeta.Group) == null && !journal.TwinEdits.Any(edit => edit.Kind is "group" or "option") &&
              Names(Group(meta, "Poses")) is ["Sit", "Sit (no sounds)"] &&
              Mapped(Group(meta, "Poses")!["Options"]![1], Clip) == journal.Files.Single(f => f.Twin).RelativePath,
            "a rebake moves the twin option to the new twin and makes no switch for default files that took the clip since");
        Undo(inOption, journal);
        check(Unstamped(optionRoot) == before, "and its undo leaves meta.json as it was");
    }

    /// <summary>The Off option and a twin option map two different twins of one clip, both files gone: the save places one new twin in both.</summary>
    private static void TwoMissingTwinsOnePlaced(string home, Action<bool, string> check)
    {
        const string OtherTwin = SilentTwinMeta.Folder + "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.ie0a1b2c3d.pap";
        var mod = InPlace(home, Loud(null), meta =>
        {
            var poses = AnimationOptionMeta.NewGroup("Poses", "Single", 0);
            poses["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("Sit", 0, new JsonObject { [Clip] = ClipFile }, new JsonArray()));
            meta["Groups"]!.AsArray().Add(poses);
            var placed = SilentTwinMeta.Place(meta, Clip, ClipFile, OldTwin).Meta;
            Group(placed, "Poses")!["Options"]![1]!["Files"]![Clip] = OtherTwin;
            return placed;
        });
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        var staged = journal.Files.Where(f => f.Twin).ToArray();
        check(staged.Length == 2 && staged.All(f => f.RenamedFromRelativePath == null), "a new twin is staged for each missing twin path");
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        var twins = journal.Files.Where(f => f.Twin).ToArray();
        check(twins.Length == 1 && Mapped(Group(meta, SilentTwinMeta.Group)!["Options"]![1], Clip) == twins[0].RelativePath &&
              Mapped(Group(meta, "Poses")!["Options"]![1], Clip) == twins[0].RelativePath && staged.Count(f => File.Exists(f.Target)) == 1 &&
              mod.Store.Load().Single(j => j.Id == journal.Id).Files.Count(f => f.Twin) == 1,
            "the commit places one of them in both, and deletes and drops the other");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && staged.All(f => !File.Exists(f.Target)), "undo points both back at the missing twins and takes the new one away");
    }

    /// <summary>
    /// A timeline save with the option without sounds off stages no twin; an In place one also takes out the twin the mod maps for the clip,
    /// when its commit runs, as a clip that lost its sounds does.
    /// </summary>
    private static void UnwantedTwinStagesNone(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline) with { SilentTwin = false }, Loud());
        check(journal.Files.Count == 1 && !journal.Files.Any(f => f.Twin), "a timeline save with the option without sounds off stages no twin");
        var withTwin = InPlace(Path.Combine(home, "Old"), Quiet(30), meta => WithTwin(meta, Path.Combine(home, "Old", "Mod"), Quiet(30)));
        var old = Path.Combine(withTwin.Root, OldTwin);
        var saved = Prepare(withTwin, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline) with { SilentTwin = false }, Loud());
        check(saved.Files.Count == 1 && !saved.Files.Any(f => f.Twin) && File.Exists(old),
            "an In place save with the option off stages no twin and leaves the mod's twin for its commit to take out");
        Commit(withTwin, saved);
        check(!File.Exists(old), "the commit takes the mod's twin out once nothing maps it");
    }

    /// <summary>A batch undo checks an older save's switch up front unless a newer save of the batch changes that mod's switch first.</summary>
    private static void BatchChecksSwitchUpFront(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var older = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, older);
        // A group added by hand after the switch the older save made: its undo can't take the switch out.
        var meta = Meta(mod.Root);
        meta["Groups"]!.AsArray().Add(new JsonObject { ["Type"] = "Multi", ["Name"] = "Extras", ["Options"] = new JsonArray() });
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString());
        AnimationEditJournal Newer(bool twin) => new()
        {
            Id = Guid.NewGuid(), State = "FilesUndone",
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline),
            Files = { new AnimationFileChange(Clip, Path.Combine(mod.Root, "files", "other.pap"), "Mod", mod.Root, "files/other.pap", "", "a", "", "s", Twin: twin) },
        };
        check(Message(() => AnimationCommitService.CheckBatchUndo([Newer(false), older], Backup(mod))) == Changed,
            "a newer save of the batch in the same mod that leaves the switch alone doesn't put off the older save's switch check");
        check(Message(() => AnimationCommitService.CheckBatchUndo([Newer(true), older], Backup(mod))) == null,
            "a newer one that writes a twin there does: the older save's switch is checked at its own undo");
    }

    /// <summary>
    /// An instant startup added beside its loop, whose mod maps the loop to a file of its own in options A and B: the copies made from each
    /// share the startup's game path, both with sounds, and each gets its own twin in its own option's twin option.
    /// </summary>
    private static void CopiesEachGetTheirTwin(string home, Action<bool, string> check)
    {
        const string Startup = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_start.pap";
        var root = Path.Combine(home, "Mod");
        Directory.CreateDirectory(Path.Combine(root, "files"));
        File.WriteAllBytes(Path.Combine(root, "files", "a.pap"), Quiet(30));
        File.WriteAllBytes(Path.Combine(root, "files", "b.pap"), Quiet(31));
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0",
            new JsonObject { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() });
        var poses = AnimationOptionMeta.NewGroup("Poses", "Single", 0);
        poses["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("A", 0, new JsonObject { [Clip] = "files/a.pap" }, new JsonArray()));
        poses["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption("B", 1, new JsonObject { [Clip] = "files/b.pap" }, new JsonArray()));
        meta["Groups"]!.AsArray().Add(poses);
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var manifest = new AnimationDependencyManifest(
            [new AnimationResource(Clip, Path.Combine(root, "files", "a.pap"), AnimationPap.Hash(Quiet(30)), "Mod", root, "files/a.pap")],
            ImmutableDictionary<string, byte[]>.Empty);
        var mod = new Mod(new AnimationCommitService(null!, null!, backups, store), store, root, manifest, backups);
        var request = Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline);
        request = request with
        {
            Capture = request.Capture with { Startup = new AnimationClip(Startup, "start", 0, 0, 41, "chara/test.sklb") },
            Timeline = new AnimationTimelineEdit(true, 0, null),
        };
        var before = Unstamped(root);
        var journal = mod.Commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            (Clip, new Dictionary<string, byte[]> { [Startup] = Loud() }, null,
                new Dictionary<string, AnimationCommitService.AddedCopies>
                {
                    [Startup] = new("files/a.pap", new Dictionary<string, byte[]> { ["files/b.pap"] = Loud(null) }),
                }, null)).GetAwaiter().GetResult();
        var copies = journal.Files.Where(f => f.GamePath == Startup && !f.Twin).ToArray();
        var twins = journal.Files.Where(f => f.Twin).ToArray();
        check(copies.Length == 2 && twins.Length == 2 && twins.All(t => copies.Count(c => c.RelativePath == t.TwinOf) == 1) &&
              twins.Select(t => t.TwinOf).Distinct().Count() == 2,
            "two copies sharing one game path each get a twin tied to their own file");
        Commit(mod, journal);
        var options = Group(Meta(root), "Poses")!["Options"]!.AsArray();
        string TwinOf(string copyFile) => journal.Files.Single(f => f.Twin && f.TwinOf == copies.Single(c => c.AddedForFile == copyFile).RelativePath).RelativePath;
        check(Names(Group(Meta(root), "Poses")) is ["A", "B", "A (no sounds)", "B (no sounds)"] &&
              Mapped(options[2], Startup) == TwinOf("files/a.pap") && Mapped(options[3], Startup) == TwinOf("files/b.pap") &&
              journal.Files.Count(f => f.Twin) == 2 && twins.All(t => File.Exists(t.Target)),
            "each copy's twin goes in its own option's twin option");
        Undo(mod, journal);
        check(Unstamped(root) == before && twins.All(t => !File.Exists(t.Target)) && copies.All(c => !File.Exists(c.Target)),
            "undo takes both twins, both copies and both twin options out");
    }

    /// <summary>
    /// The mod's own Single group named Sounds and effects, with On and Off, without the switch's Description: an ordinary group. The switch
    /// is made as Sounds and effects 2, and the mod's own On, which maps the clip, takes the sound added beside it.
    /// </summary>
    private static void LookalikeGetsAddedFiles(string home, Action<bool, string> check)
    {
        const string Sound = "sound/instant_edit/pose_0011aabb.scd";
        var mod = InPlace(home, Quiet(30), meta =>
        {
            var own = AnimationOptionMeta.NewGroup(SilentTwinMeta.Group, "Single", 0);
            own["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption(SilentTwinMeta.On, 0, new JsonObject { [Clip] = ClipFile }, new JsonArray()));
            own["Options"]!.AsArray().Add(AnimationOptionMeta.NewOption(SilentTwinMeta.Off, 1, new JsonObject(), new JsonArray()));
            meta["Groups"]!.AsArray().Add(own);
            return meta;
        });
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud(), new Dictionary<string, byte[]> { [Sound] = [2] });
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        var own = Group(meta, SilentTwinMeta.Group)!;
        var ours = Group(meta, SilentTwinMeta.Group + " 2");
        var sound = journal.Files.Single(f => f.GamePath == Sound).RelativePath;
        check(own["Description"]!.GetValue<string>() == "" && ours?["Description"]?.GetValue<string>() == SilentTwinMeta.SwitchDescription &&
              Mapped(ours!["Options"]![1], Clip) == journal.Files.Single(f => f.Twin).RelativePath && Mapped(ours["Options"]![1], Sound) == null,
            "a look-alike Sounds and effects group without the switch's Description is the mod's own; the switch is Sounds and effects 2");
        check(Mapped(own["Options"]![0], Sound) == sound && Mapped(meta["DefaultData"], Sound) == sound,
            "the mod's own On option, which maps the clip, takes the sound added beside it");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before, "undo leaves meta.json as it was");
    }

    /// <summary>
    /// Two saves of two clips of one option, S1 making its twin option and S2 joining it: S1's undo goes first, leaving the twin option
    /// with S2's twin, and S2's undo then takes it out, back to the meta before both.
    /// </summary>
    private static void UndoFirstSaveFirst(string home, Action<bool, string> check)
    {
        var mod = PosesMod(home);
        var initial = Unstamped(mod.Root);
        var first = SaveClip(mod, Clip, Loud());
        Commit(mod, first);
        var second = SaveClip(mod, Second, Loud());
        Commit(mod, second);
        check(Message(() => Undo(mod, first)) == null, "the first save's undo goes ahead while the second save's twin is in its twin option");
        var options = Group(Meta(mod.Root), "Poses")!["Options"]!.AsArray();
        check(Names(Group(Meta(mod.Root), "Poses")) is ["Sit", "Stand", "Sit (no sounds)"] && Mapped(options[2], Clip) == ClipFile &&
              Mapped(options[2], Second) == second.Files.Single(f => f.Twin).RelativePath && !File.Exists(first.Files.Single(f => f.Twin).Target),
            "the twin option stays with the second save's twin, the first clip back in it and its twin gone");
        Undo(mod, second);
        check(Unstamped(mod.Root) == initial, "the second save's undo then takes the twin option out, back to the meta before both");
    }

    /// <summary>The user deleted the switch in Penumbra after a finished save: its undo goes ahead and puts the clip back.</summary>
    private static void UndoAfterSwitchDeleted(string home, Action<bool, string> check)
    {
        var mod = InPlace(home, Quiet(30));
        var journal = Prepare(mod, Request(AnimationDestination.InPlace, AnimationOperation.EditTimeline), Loud());
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        meta["Groups"]!.AsArray().Remove(Group(meta, SilentTwinMeta.Group));
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString());
        check(journal.State == "Activated" && Message(() => Undo(mod, journal)) == null, "a finished save's undo goes ahead after the switch was deleted by hand");
        check(Group(Meta(mod.Root), SilentTwinMeta.Group) == null && Mapped(Meta(mod.Root)["DefaultData"], Clip) == ClipFile &&
              !File.Exists(journal.Files.Single(f => f.Twin).Target) && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(Quiet(30)),
            "and puts the clip back, taking the unmapped twin away");
    }

    /// <summary>The clip's file as the collection gives it, at <paramref name="relative"/> in the mod at <paramref name="root"/>.</summary>
    private static AnimationResource Resolved(string root, string relative, string gamePath = Clip) =>
        new(gamePath, Path.GetFullPath(Path.Combine(root, relative)), "h", "Mod", root, relative);

    /// <summary>Off picked for a clip in the default files: the collection plays its twin, and a timeline save of it is refused.</summary>
    private static void TimelineOnTwinRefused(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "Mod");
        InPlace(home, Loud(null), meta => WithTwin(meta, root, SilentTwin.Strip(Loud(null))!));
        check(SilentTwinMeta.SilentTwinProblem([Resolved(root, OldTwin)]) != null,
            "a timeline save of a clip whose Off option is picked is refused");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(root, ClipFile)]) == null, "the full clip saves");
        check(SilentTwinMeta.SilentTwinProblem([new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", "h")]) == null, "so does a game file");
        var metas = new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        check(SilentTwinMeta.SilentTwinProblem([Resolved(root, ClipFile), Resolved(root, OldTwin, RaceCopy)], metas) != null && metas.Count == 1,
            "a save's files are checked together, the twin among them refusing it, with the mod's meta.json read once");
        File.Delete(Path.Combine(root, "meta.json"));
        check(SilentTwinMeta.SilentTwinProblem([Resolved(root, OldTwin)], metas) != null,
            "a later check of the same save reads the meta.json it read before");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(root, OldTwin)]) == null, "a mod without meta.json maps nothing, so nothing is refused");
    }

    /// <summary>A twin option picked for a clip in an option: the collection plays its twin, and a rebake of it is refused.</summary>
    private static void RebakeOnTwinRefused(string home, Action<bool, string> check)
    {
        var mod = PosesMod(home);
        var placed = SilentTwinMeta.Place(Meta(mod.Root), Clip, ClipFile, OldTwin).Meta;
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), placed.ToJsonString());
        check(Names(Group(placed, "Poses")) is ["Sit", "Stand", "Sit (no sounds)"], "the option has its twin option");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(mod.Root, OldTwin)]) != null,
            "a rebake of a clip whose twin option is picked in a single-select group is refused");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(mod.Root, ClipFile)]) == null, "the full clip rebakes");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(mod.Root, SecondFile, Second)]) == null,
            "a clip the twin option only copies from its option rebakes too");

        var multi = PosesMod(Path.Combine(home, "Multi"));
        var meta = Meta(multi.Root);
        Group(meta, "Poses")!["Type"] = "Multi";
        placed = SilentTwinMeta.Place(meta, Clip, ClipFile, OldTwin).Meta;
        File.WriteAllText(Path.Combine(multi.Root, "meta.json"), placed.ToJsonString());
        check(SilentTwinMeta.SilentTwinProblem([Resolved(multi.Root, OldTwin)]) != null,
            "so is one ticked in a multi-select group");
        check(SilentTwinMeta.SilentTwinProblem([Resolved(multi.Root, ClipFile)]) == null, "and the full clip there rebakes");
    }

    /// <summary>The save row says the save adds the switch for a clip's timeline with a sound or effect saved into a mod, and only then.</summary>
    private static void FooterNotesSwitch(Action<bool, string> check)
    {
        static TimelineDocument With(string magic, TimelineLane lane) => new(30, 30, null,
            [new TimelineEvent("t1", magic, lane, 0, 10, true, "", TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty)], 2);
        AnimationDestination[] mods = [AnimationDestination.NewMod, AnimationDestination.InPlace, AnimationDestination.NewOption];
        check(new[] { With("C063", TimelineLane.Sound), With("C012", TimelineLane.Effect), With("C173", TimelineLane.Effect) }
                .All(doc => mods.All(place => SaveFooter.AddsSwitch(doc, false, place))),
            "a sound, an effect or an async effect saved into a mod (New mod, In place, New option) adds the switch");
        check(!SaveFooter.AddsSwitch(With("C063", TimelineLane.Sound), false, AnimationDestination.Library), "a save into a library adds none");
        check(!SaveFooter.AddsSwitch(With("C063", TimelineLane.Sound), true, AnimationDestination.InPlace), "nor does an expression's own timeline");
        check(!mods.Any(place => SaveFooter.AddsSwitch(With("C009", TimelineLane.Motion), false, place)), "nor a timeline without sounds or effects");
    }
}
