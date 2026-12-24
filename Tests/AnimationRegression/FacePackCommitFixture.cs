using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// A save that puts copied faces and lip sync into its own mod: the commit service stages each face pack at a fresh path in the
/// mod's faces folder, maps it in the On option of the mod's Expressions and lip sync group, and its undo and rollback take that
/// back by meaning, the pack a later save replaced included. Runs the commit service's steps on temporary mods.
/// </summary>
internal static class FacePackCommitFixture
{
    private const string Clip = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";
    private const string Second = "chara/human/c0801/animation/a0001/bt_common/emote/pose05_loop.pap";
    private const string ClipFile = "files/pose.pap";
    private const string SecondFile = "files/other.pap";
    private const string Pack = "chara/human/c0801/animation/f0001/nonresident/ie_0c4f7a12.pap";
    private const string OtherPack = "chara/human/c0801/animation/f0002/nonresident/ie_0c4f7a12.pap";
    private const string ModName = "Smiling Poses";
    private const string Changed = "The mod changed after this save. Undo will not discard newer work.";

    private static readonly byte[] Faces = [0x50, 0x41, 0x50, 1, 2, 3];
    private static readonly byte[] MoreFaces = [0x50, 0x41, 0x50, 4, 5, 6];

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditFacePackCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            InPlaceAddsPackAndGroup(Path.Combine(parent, "Adds"), check);
            UndoRemovesGroupAndFile(Path.Combine(parent, "Undo"), check);
            SecondSaveJoinsGroup(Path.Combine(parent, "Joins"), check);
            ReplaceThenUndoRestores(Path.Combine(parent, "Replace"), check);
            ResaveUnchangedWritesNothing(Path.Combine(parent, "Unchanged"), check);
            UndoAfterRewrite(Path.Combine(parent, "Rewrite"), check);
            UndoOutOfOrderRefused(Path.Combine(parent, "OutOfOrder"), check);
            NewModHasGroup(Path.Combine(parent, "NewMod"), check);
            NewModLipRecordsUndo(Path.Combine(parent, "NewModLips"), check);
            PacksWriteBeforeGroup(Path.Combine(parent, "PacksFirst"), check);
            DropOnlyFromFacesFolder(Path.Combine(parent, "DropFolder"), check);
            BatchRowReplacesPack(Path.Combine(parent, "Batch"), check);
            RollbackRemovesPack(Path.Combine(parent, "Rollback"), check);
            BothGroupsUndo(Path.Combine(parent, "Both"), check);
            NewOptionGroupsUndo(Path.Combine(parent, "OptionBoth"), check);
            WriteReuseReplaceUndoesInTurn(Path.Combine(parent, "InTurn"), check);
            TwoModsPackInClipMod(Path.Combine(parent, "TwoMods"), check);
            OnRemovedRefused(Path.Combine(parent, "OnRemoved"), check);
            OwnPackTwinKept(check);
            OwnPackReuseHoldsUndo(check);
            NestedPackStages(Path.Combine(parent, "Nested"), check);
            OlderJournalLoads(Path.Combine(parent, "Older"), check);
            ActivationChecksPackFile(check);
            PackPathsRefused(Path.Combine(parent, "Refused"), reject);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>A PAP whose timeline plays a sound and an effect besides its motion: a timeline save of it makes a silent twin.</summary>
    private static byte[] Loud() => TmbFileFixture.BuildPap([("cbem_a", 0)], [TmbFileFixture.Sample()], false, []);

    private static AnimationBakeRequest Request(AnimationDestination destination, string? option = null) =>
        new(Guid.NewGuid(), new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Pose",
                new AnimationClip(Clip, "pose", 0, 0, 42, "chara/test.sklb"), null, [Clip], [], DateTime.UtcNow, true),
            destination, destination == AnimationDestination.NewMod ? ModName : "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null))
        {
            Option = option == null ? null : new AnimationOptionTarget(ModName, AnimationOptionMeta.ActorsGroup, option),
        };

    private sealed record Mod(AnimationCommitService Commits, AnimationJournalStore Store, string Root, AnimationDependencyManifest Manifest,
        ModelBackupStore Backups);

    /// <summary>A mod in <paramref name="home"/> whose default files map two clips, files/pose.pap and files/other.pap, each read as an In place save reads it.</summary>
    private static Mod InPlace(string home)
    {
        var root = Path.Combine(home, "Mod");
        Directory.CreateDirectory(Path.Combine(root, "files"));
        var quiet = SilentTwinCommitFixture.Quiet(30);
        File.WriteAllBytes(Path.Combine(root, ClipFile), quiet);
        File.WriteAllBytes(Path.Combine(root, SecondFile), quiet);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Clip] = ClipFile, [Second] = SecondFile },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] ??= new JsonArray();
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        var config = Path.Combine(home, "Config");
        var store = new AnimationJournalStore(config);
        var backups = new ModelBackupStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        var manifest = new AnimationDependencyManifest(
        [
            new AnimationResource(Clip, Path.Combine(root, ClipFile), AnimationPap.Hash(quiet), "Mod", root, ClipFile),
            new AnimationResource(Second, Path.Combine(root, SecondFile), AnimationPap.Hash(quiet), "Mod", root, SecondFile),
        ], ImmutableDictionary<string, byte[]>.Empty);
        return new Mod(commits, store, root, manifest, backups);
    }

    /// <summary>An In place timeline save of the clip at <paramref name="gamePath"/>, with <paramref name="packs"/> for the mod's own face packs.</summary>
    private static AnimationEditJournal Prepare(Mod mod, string gamePath, byte[] output, params (string GamePath, byte[] Bytes)[] packs) =>
        mod.Commits.PrepareAsync(Request(AnimationDestination.InPlace), mod.Manifest, ImmutableDictionary<string, byte[]>.Empty.Add(gamePath, output),
            CancellationToken.None, facePacks: packs).GetAwaiter().GetResult();

    /// <summary>Whether <paramref name="relative"/> is <paramref name="gamePath"/>'s file in <paramref name="folder"/>, under a fresh name.</summary>
    private static bool Fresh(string relative, string folder, string gamePath) =>
        relative.StartsWith(folder + gamePath[..(gamePath.LastIndexOf('/') + 1)], StringComparison.Ordinal) &&
        relative != folder + gamePath && Path.GetExtension(relative) == Path.GetExtension(gamePath);

    private static string MetaText(string root) => File.ReadAllText(Path.Combine(root, "meta.json"));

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

    private static string[] GroupNames(JsonObject meta) =>
        [.. meta["Groups"]?.AsArray().OfType<JsonObject>().Select(group => group["Name"]!.GetValue<string>()) ?? []];

    private static string[] Names(JsonObject? group) =>
        [.. group?["Options"]?.AsArray().OfType<JsonObject>().Select(option => option["Name"]!.GetValue<string>()) ?? []];

    private static string? Mapped(JsonNode? container, string gamePath) => container?["Files"]?[gamePath]?.GetValue<string>();

    /// <summary>What the mod's Expressions and lip sync group maps in its On option at <paramref name="gamePath"/>, slashes forward.</summary>
    private static string? OnMaps(string root, string gamePath) =>
        Mapped(Group(Meta(root), ModFacePackMeta.Group)?["Options"]?[0], gamePath)?.Replace('\\', '/');

    private static string? Message(Action action)
    {
        try { action(); return null; }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>Whether recovery accepts every entry of <paramref name="journal"/>.</summary>
    private static bool Valid(AnimationCommitService commits, AnimationEditJournal journal)
    {
        foreach (var file in journal.Files)
            try { commits.ValidateTarget(journal, file); }
            catch (InvalidDataException) { return false; }
        return true;
    }

    /// <summary>A file's backup, found as the commit service finds it.</summary>
    private static Func<AnimationFileChange, string> Backup(Mod mod) => file =>
        mod.Backups.Resolve(mod.Backups.Describe(file.ModDirectory, file.RenamedFromRelativePath ?? file.RelativePath).Id, Path.GetFileName(file.Backup));

    /// <summary>
    /// An In place commit's steps, as the commit service runs them: each file from its staged copy, backed up and renamed, the Sounds
    /// and effects switch, then (unless <paramref name="faces"/> is false: a stop before it) the Expressions and lip sync group.
    /// </summary>
    private static void Commit(Mod mod, AnimationEditJournal journal, bool faces = true)
    {
        WriteFiles(journal, mod.Backups);
        mod.Commits.WriteTwinMetadata(journal);
        if (faces) mod.Commits.WriteFacePackMetadata(journal);
        journal.State = "Activated";
    }

    /// <summary>The commit's file loop: every file from its staged copy, the face packs too unless <paramref name="packs"/> is false (they go with their group).</summary>
    private static void WriteFiles(AnimationEditJournal journal, ModelBackupStore backups, bool packs = true)
    {
        for (var i = 0; i < journal.Files.Count; i++)
        {
            var file = journal.Files[i];
            if (file.FacePack && !packs) continue;
            var renamed = file.RenamedFromRelativePath != null;
            if (file.BeforeHash.Length > 0)
            {
                var old = renamed ? Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!)) : file.Target;
                journal.Files[i] = file = file with { Backup = backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath ?? file.RelativePath) };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
            if (renamed) AnimationCommitService.FinishRename(file);
        }
    }

    /// <summary>An In place undo's steps for one save (or its rollback, by its State), as the commit service runs them: its checks, then its writes.</summary>
    private static void Undo(Mod mod, AnimationEditJournal journal)
    {
        AnimationCommitService.CheckBatchUndo([journal], Backup(mod));
        journal.State = "Undoing";
        AnimationCommitService.UndoInPlaceFiles(journal, Backup(mod));
    }

    private static void InPlaceAddsPackAndGroup(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = MetaText(mod.Root);
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        var packs = journal.Files.Where(f => f.FacePack).ToArray();
        check(packs is [{ GamePath: Pack, BeforeHash: "", AddedFor: null, Twin: false, RenamedFromRelativePath: null, ModDirectory: "Mod" }] &&
              Fresh(packs[0].RelativePath, ModFacePackMeta.Folder, Pack) && packs[0].ModRoot == mod.Root &&
              packs[0].Target == Path.GetFullPath(Path.Combine(mod.Root, packs[0].RelativePath)),
            "an In place save stages its face pack under a fresh name in the mod's faces folder");
        if (packs is not [var pack]) return;
        check(File.ReadAllBytes(pack.Staged).SequenceEqual(Faces) && pack.AfterHash == AnimationPap.Hash(Faces) && !File.Exists(pack.Target) &&
              MetaText(mod.Root) == before, "the pack is staged with its bytes, and staging writes nothing into the mod");
        check(Valid(mod.Commits, mod.Store.Load().Single(j => j.Id == journal.Id)), "recovery accepts the staged pack read back");

        Commit(mod, journal);
        var meta = Meta(mod.Root);
        var group = Group(meta, ModFacePackMeta.Group);
        check(group?["Type"]?.GetValue<string>() == "Single" && group["Description"]?.GetValue<string>() == ModFacePackMeta.Description &&
              Names(group) is [ModFacePackMeta.On, ModFacePackMeta.Off] && Mapped(group["Options"]![0], Pack) == pack.RelativePath &&
              Mapped(group["Options"]![1], Pack) == null && GroupNames(meta) is [.., ModFacePackMeta.Group] && Mapped(meta["DefaultData"], Pack) == null,
            "the commit makes the Expressions and lip sync group last, its On option mapping the pack and nothing else mapping it");
        check(File.ReadAllBytes(pack.Target).SequenceEqual(Faces), "the pack's file holds its staged bytes");
        check(journal.FacePackEdits.Count > 0 && journal.TwinEdits.Count == 0 &&
              mod.Store.Load().Single(j => j.Id == journal.Id).FacePackEdits.SequenceEqual(journal.FacePackEdits),
            "the journal keeps the group's edits apart from the switch's");
    }

    private static void UndoRemovesGroupAndFile(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal);
        var pack = journal.Files.Single(f => f.FacePack);
        check(Message(() => Undo(mod, journal)) == null, "the save's undo goes ahead");
        check(Unstamped(mod.Root) == before && !File.Exists(pack.Target), "undo takes the group out and the pack's file away, meta.json as before");
        AnimationCommitService.UndoInPlaceFiles(journal, Backup(mod));
        check(Unstamped(mod.Root) == before, "undoing again after a stop changes nothing");
    }

    private static void SecondSaveJoinsGroup(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var first = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, first);
        var second = Prepare(mod, Second, SilentTwinCommitFixture.Quiet(50), (OtherPack, MoreFaces));
        Commit(mod, second);
        var meta = Meta(mod.Root);
        check(GroupNames(meta).Count(name => name.StartsWith(ModFacePackMeta.Group, StringComparison.Ordinal)) == 1 &&
              OnMaps(mod.Root, Pack) == first.Files.Single(f => f.FacePack).RelativePath &&
              OnMaps(mod.Root, OtherPack) == second.Files.Single(f => f.FacePack).RelativePath,
            "a second save for another face folder joins the group: still one group, On mapping both packs");
        Undo(mod, second);
        check(OnMaps(mod.Root, Pack) == first.Files.Single(f => f.FacePack).RelativePath && OnMaps(mod.Root, OtherPack) == null &&
              !File.Exists(second.Files.Single(f => f.FacePack).Target) && File.Exists(first.Files.Single(f => f.FacePack).Target),
            "the second save's undo leaves the group with the first save's pack");
        Undo(mod, first);
        check(Unstamped(mod.Root) == before, "and the first save's undo then takes the group out");
    }

    private static void ReplaceThenUndoRestores(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var first = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, first);
        var old = first.Files.Single(f => f.FacePack);
        var second = Prepare(mod, Second, SilentTwinCommitFixture.Quiet(50), (Pack, MoreFaces));
        Commit(mod, second);
        var replaced = second.Files.Single(f => f.FacePack);
        check(replaced.RelativePath != old.RelativePath && OnMaps(mod.Root, Pack) == replaced.RelativePath &&
              File.ReadAllBytes(replaced.Target).SequenceEqual(MoreFaces) && !File.Exists(old.Target),
            "a second save for the same game path maps its new pack in On, and the old pack's file goes");
        var dropped = second.DroppedFacePacks.FirstOrDefault();
        check(second.DroppedFacePacks.Count == 1 && dropped is { FacePack: true } && dropped.Target == old.Target && dropped.BeforeHash == AnimationPap.Hash(Faces) &&
              PathRules.IsPathWithin(dropped.Backup, mod.Store.DirectoryFor(second.Id)) && File.ReadAllBytes(dropped.Backup).SequenceEqual(Faces),
            "the old pack is journaled as taken out, its backup beside the journal");
        var reloaded = mod.Store.Load().Single(j => j.Id == second.Id);
        check(reloaded.DroppedFacePacks is [{ } back] && back.Backup == dropped?.Backup, "the taken-out pack and its backup survive the journal being read back");

        check(Message(() => Undo(mod, second)) == null, "the second save's undo goes ahead");
        check(OnMaps(mod.Root, Pack) == old.RelativePath && File.ReadAllBytes(old.Target).SequenceEqual(Faces) && !File.Exists(replaced.Target),
            "undoing it maps the old pack again and puts its file back, its own pack gone");
        Undo(mod, first);
        check(Unstamped(mod.Root) == before && !File.Exists(old.Target), "the first save's undo then leaves meta.json as before both");
    }

    /// <summary>
    /// A later save whose pack is the file the group maps already writes nothing for it, and records that it plays it: the earlier save's
    /// undo waits for that one (<see cref="AnimationEditService.LaterEditUsesAdded"/>).
    /// </summary>
    private static void ResaveUnchangedWritesNothing(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var first = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, first);
        // The second save renames its own clip, so only the group is compared.
        var after = ModMetadata.Canonical(Group(Meta(mod.Root), ModFacePackMeta.Group));
        var second = Prepare(mod, Second, SilentTwinCommitFixture.Quiet(50), (Pack, Faces));
        check(!second.Files.Any(f => f.FacePack) && second.ReusedFiles.SequenceEqual([Pack]),
            "a save whose pack bytes are the file the group maps stages nothing for it and notes the pack as reused");
        Commit(mod, second);
        check(ModMetadata.Canonical(Group(Meta(mod.Root), ModFacePackMeta.Group)) == after && second.FacePackEdits.Count == 0 && second.DroppedFacePacks.Count == 0 &&
              File.ReadAllBytes(first.Files.Single(f => f.FacePack).Target).SequenceEqual(Faces),
            "its commit leaves the group and the pack as the first save wrote them");
        check(AnimationEditService.LaterEditUsesAdded(first, [first, second]),
            "the first save's undo waits while the later save plays its pack");
        second.State = "Undone";
        check(!AnimationEditService.LaterEditUsesAdded(first, [first, second]), "and goes ahead once the later save is undone");
    }

    /// <summary>Penumbra saving the mod again before the undo: keys in another order, indented, paths with backslashes.</summary>
    private static void UndoAfterRewrite(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal);
        static JsonNode? Rewritten(JsonNode? node) => node switch
        {
            JsonObject item => new JsonObject(item.Reverse().Select(pair => KeyValuePair.Create(pair.Key, Rewritten(pair.Value)))),
            JsonArray list => new JsonArray([.. list.Select(Rewritten)]),
            _ => node?.DeepClone(),
        };
        var meta = (JsonObject)Rewritten(Meta(mod.Root))!;
        foreach (var files in new[] { meta["DefaultData"] }.Concat(meta["Groups"]!.AsArray().SelectMany(g => g!["Options"]!.AsArray()))
                     .Select(c => c!["Files"]!.AsObject()))
            foreach (var key in files.Select(pair => pair.Key).ToArray())
                files[key] = files[key]!.GetValue<string>().Replace('/', '\\');
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), meta.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        var pack = journal.Files.Single(f => f.FacePack);
        check(Message(() => Undo(mod, journal)) == null, "undo still knows its group after Penumbra wrote meta.json again");
        var undone = Meta(mod.Root);
        check(Group(undone, ModFacePackMeta.Group) == null && Mapped(undone["DefaultData"], Clip)?.Replace('\\', '/') == ClipFile && !File.Exists(pack.Target),
            "and takes it out, with the pack's file");
    }

    /// <summary>Save A, then save B replacing A's pack: A's undo alone is refused, and changes nothing.</summary>
    private static void UndoOutOfOrderRefused(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var first = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, first);
        var second = Prepare(mod, Second, SilentTwinCommitFixture.Quiet(50), (Pack, MoreFaces));
        Commit(mod, second);
        var meta = MetaText(mod.Root);
        var pack = second.Files.Single(f => f.FacePack);
        check(Message(() => Undo(mod, first)) == Changed, "the first save's undo while the second replaced its pack is refused: the mod changed");
        check(MetaText(mod.Root) == meta && File.ReadAllBytes(pack.Target).SequenceEqual(MoreFaces) && !File.Exists(first.Files.Single(f => f.FacePack).Target) &&
              File.Exists(Path.Combine(mod.Root, first.Files.Single(f => f.FacePack is false).RelativePath)),
            "the refusal leaves meta.json and every file as they were");
    }

    private static (AnimationCommitService Commits, string Root, AnimationDependencyManifest Manifest) Copy(string home)
    {
        var root = Path.Combine(home, "Mods", ModName);
        var config = Path.Combine(home, "Config");
        var commits = new AnimationCommitService(null!, null!, new ModelBackupStore(config), new AnimationJournalStore(config),
            copyTarget: _ => Task.FromResult((ModName, root)));
        var manifest = new AnimationDependencyManifest([new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", AnimationPap.Hash([9]))],
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]), "[]");
        return (commits, root, manifest);
    }

    /// <summary>A New mod save's commit steps: its folder and marker, every file, its meta.json, the switch, the group, then the mod's hashes.</summary>
    private static AnimationEditJournal NewMod(AnimationCommitService commits, string root, AnimationDependencyManifest manifest, string? option, byte[] faces)
    {
        var journal = commits.PrepareAsync(Request(AnimationDestination.NewMod, option), manifest,
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, SilentTwinCommitFixture.Quiet(40)), CancellationToken.None,
            facePacks: [(Pack, faces)]).GetAwaiter().GetResult();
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
        commits.WriteFacePackMetadata(journal);
        journal.ModFileHashes = AnimationCommitService.ModHashes(root);
        journal.State = "Completed";
        return journal;
    }

    private static void NewModHasGroup(string home, Action<bool, string> check)
    {
        foreach (var option in new[] { null, "You" })
        {
            var (commits, root, manifest) = Copy(Path.Combine(home, option ?? "Default"));
            var journal = NewMod(commits, root, manifest, option, Faces);
            var pack = journal.Files.Single(f => f.FacePack);
            var meta = Meta(root);
            var group = Group(meta, ModFacePackMeta.Group);
            check(Fresh(pack.RelativePath, ModFacePackMeta.Folder, Pack) && Names(group) is [ModFacePackMeta.On, ModFacePackMeta.Off] &&
                  Mapped(group!["Options"]![0], Pack) == pack.RelativePath && GroupNames(meta) is [.., ModFacePackMeta.Group] &&
                  File.ReadAllBytes(pack.Target).SequenceEqual(Faces),
                $"a New mod save ({option ?? "default files"}) puts its pack in the faces folder, mapped by the group's On option");
            if (option == null)
                check(Mapped(meta["DefaultData"], Pack) == null && Mapped(meta["DefaultData"], Clip) == journal.Files.Single(f => !f.FacePack).RelativePath,
                    "the new mod's default files map the clip, never the pack");
            else
                check(Names(Group(meta, AnimationOptionMeta.ActorsGroup)) is ["You"] &&
                      Mapped(Group(meta, AnimationOptionMeta.ActorsGroup)!["Options"]![0], Pack) == null && Mapped(meta["DefaultData"], Pack) == null,
                    "the new mod has its Actors option, which maps the clip, never the pack");
            check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null,
                $"the new mod's undo accepts its own group ({option ?? "default files"})");
        }
    }

    /// <summary>
    /// A New mod save with lips writes the mod's lip records after its commit hashed the mod: its undo (it only turns the mod off) and a
    /// batch's undo whose first row it is don't count that file, nor a later save's records there. Any other file still counts.
    /// </summary>
    private static void NewModLipRecordsUndo(string home, Action<bool, string> check)
    {
        const string ModChanged = "The mod changed after it was created. Undo will not disable newer work.";
        var (commits, root, manifest) = Copy(home);
        var journal = NewMod(commits, root, manifest, "You", Faces);
        var records = Path.Combine(root, InstantEdit.Services.Animations.Timeline.ModLipRecords.FileName);
        File.WriteAllText(records, "[]");
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null &&
              Message(() => AnimationCommitService.CheckBatchUndo([journal], _ => "")) == null,
            "a new mod's undo passes with the lip records written after its commit");
        File.WriteAllText(records, "[{}]");
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null, "and once a later save rewrote them");
        var nested = Path.Combine(root, "files", InstantEdit.Services.Animations.Timeline.ModLipRecords.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.WriteAllText(nested, "[]");
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == ModChanged, "a file of that name outside the mod root still counts");
        File.Delete(nested);
        // What a Mod Browser edit of the mod's details leaves beside meta.json, in the root alone.
        const string Backup = "meta.json.instant-edit-backup";
        foreach (var name in new[] { Backup, "meta.json.instant-edit-tmp", ".instant-edit-project.json" })
        {
            File.WriteAllText(Path.Combine(root, name), "{}");
            check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null, $"the Mod Browser's own {name} doesn't count");
        }
        var inside = Path.Combine(root, "files", Backup);
        File.WriteAllText(inside, "{}");
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == ModChanged, "but does outside the mod root");
        File.Delete(inside);
        File.WriteAllText(Path.Combine(root, "stray.json"), "{}");
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == ModChanged, "and so does any other new file in the root");
    }

    /// <summary>The commit writes the face packs with their group, after the file loop and the switch: each pack's file, then On maps it.</summary>
    private static void PacksWriteBeforeGroup(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Clip, Loud(), (Pack, Faces), (OtherPack, MoreFaces));
        WriteFiles(journal, mod.Backups, packs: false);
        mod.Commits.WriteTwinMetadata(journal);
        var packs = journal.Files.Where(f => f.FacePack).ToArray();
        check(packs.Length == 2 && packs.All(pack => !File.Exists(pack.Target)), "the file loop leaves the face packs to their group");
        mod.Commits.WriteFacePacks(journal);
        journal.State = "Activated";
        check(packs.All(pack => File.Exists(pack.Target) && OnMaps(mod.Root, pack.GamePath) == pack.RelativePath) &&
              File.ReadAllBytes(packs[0].Target).SequenceEqual(Faces) && GroupNames(Meta(mod.Root)) is [.., SilentTwinMeta.Group, ModFacePackMeta.Group],
            "then each pack is written and mapped in On, the group after the switch");
        check(Message(() => Undo(mod, journal)) == null && Unstamped(mod.Root) == before && packs.All(pack => !File.Exists(pack.Target)),
            "and its undo puts the mod back as before");
    }

    /// <summary>
    /// A new pack replacing one the group maps from outside the faces folder (a mod edited by hand) leaves that file alone: only a pack in
    /// the folder is taken out, as recovery takes one back. Undo maps the old file again.
    /// </summary>
    private static void DropOnlyFromFacesFolder(string home, Action<bool, string> check)
    {
        const string Elsewhere = "extra/instant_edit/faces/old.pap";
        var mod = InPlace(home);
        var old = Path.Combine(mod.Root, "extra", "instant_edit", "faces", "old.pap");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllBytes(old, MoreFaces);
        var (placed, _) = ModFacePackMeta.Place(Meta(mod.Root), [(Pack, Elsewhere)]);
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), placed.ToJsonString());
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal);
        var pack = journal.Files.Single(f => f.FacePack);
        check(journal.DroppedFacePacks.Count == 0 && File.ReadAllBytes(old).SequenceEqual(MoreFaces) && OnMaps(mod.Root, Pack) == pack.RelativePath,
            "a pack the group maps from outside the faces folder isn't taken out when a new one replaces it");
        check(Message(() => Undo(mod, journal)) == null && OnMaps(mod.Root, Pack) == Elsewhere && File.Exists(old) && !File.Exists(pack.Target),
            "undo maps it again and takes the new pack away");
    }

    /// <summary>
    /// Save every actor into a new mod: row 1 makes the mod and the group, row 2 a New option whose pack replaces row 1's. Undone together,
    /// newest first, both pass the batch's check; row 2's undo puts row 1's pack back, and row 1's undo then finds its mod as it made it.
    /// </summary>
    private static void BatchRowReplacesPack(string home, Action<bool, string> check)
    {
        var (commits, root, manifest) = Copy(home);
        var first = NewMod(commits, root, manifest, "You", Faces);
        var old = first.Files.Single(f => f.FacePack);
        var second = commits.PrepareAsync(Request(AnimationDestination.NewOption, "Partner"), manifest,
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, SilentTwinCommitFixture.Quiet(50)), CancellationToken.None,
            facePacks: [(Pack, MoreFaces)]).GetAwaiter().GetResult();
        foreach (var file in second.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        }
        commits.WriteOptionMetadata(second, manifest.ManipulationsJson);
        commits.WriteTwinMetadata(second);
        commits.WriteFacePackMetadata(second);
        second.State = "Completed";
        var pack = second.Files.Single(f => f.FacePack);
        check(Fresh(pack.RelativePath, ModFacePackMeta.Folder, Pack) && OnMaps(root, Pack) == pack.RelativePath && !File.Exists(old.Target) &&
              second.DroppedFacePacks is [{ } dropped] && dropped.Target == old.Target &&
              Mapped(Group(Meta(root), AnimationOptionMeta.ActorsGroup)!["Options"]![1], Pack) == null,
            "a New option row's pack goes in the faces folder, not its option's, and replaces the first row's in the group");
        check(Message(() => AnimationCommitService.CheckBatchUndo([second, first], _ => "")) == null, "undone together, newest first, both pass the batch's check");
        check(Message(() => AnimationCommitService.CheckOptionUndo(second)) == null, "the New option row's undo passes its own check");
        second.State = "Undoing";
        AnimationCommitService.UndoOption(second);
        check(OnMaps(root, Pack) == old.RelativePath && File.ReadAllBytes(old.Target).SequenceEqual(Faces) && !File.Exists(pack.Target) &&
              Names(Group(Meta(root), AnimationOptionMeta.ActorsGroup)) is ["You"],
            "its undo takes its option out and maps the first row's pack again, its file back");
        check(Message(() => AnimationCommitService.CheckNewModUndo(first)) == null, "and the first row's undo then finds the mod as it made it");
    }

    private static void RollbackRemovesPack(string home, Action<bool, string> check)
    {
        // Stopped after the group was written (activation failed).
        var mod = InPlace(Path.Combine(home, "After"));
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal);
        journal.State = "RecoveryRequired";
        Undo(mod, journal);
        var pack = journal.Files.Single(f => f.FacePack);
        check(Unstamped(mod.Root) == before && !File.Exists(pack.Target), "a rollback after the group was written takes it and the pack back");

        // Stopped after the pack's file and before the group.
        mod = InPlace(Path.Combine(home, "Between"));
        before = Unstamped(mod.Root);
        journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal, faces: false);
        journal.State = "RecoveryRequired";
        pack = journal.Files.Single(f => f.FacePack);
        check(File.Exists(pack.Target), "the pack's file is written before the group");
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && !File.Exists(pack.Target), "a rollback before the group takes the pack's file away");

        // Stopped after the journal kept the group's edits and before meta.json took them.
        mod = InPlace(Path.Combine(home, "Journaled"));
        before = Unstamped(mod.Root);
        journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, journal, faces: false);
        var unwritten = File.ReadAllBytes(Path.Combine(mod.Root, "meta.json"));
        mod.Commits.WriteFacePackMetadata(journal);
        File.WriteAllBytes(Path.Combine(mod.Root, "meta.json"), unwritten);
        pack = journal.Files.Single(f => f.FacePack);
        check(journal.FacePackEdits.Count > 0 && Message(() => AnimationCommitService.CheckBatchUndo([journal], Backup(mod))) == null,
            "a finished save whose group is gone from meta.json is undone as one whose group was taken back already");
        journal.State = "RecoveryRequired";
        Undo(mod, journal);
        check(Unstamped(mod.Root) == before && !File.Exists(pack.Target), "a rollback whose group never reached meta.json still takes everything back");
    }

    /// <summary>
    /// One save makes both groups: the Sounds and effects switch, then Expressions and lip sync after it. Its undo takes the face pack
    /// group out first, then the switch, leaving meta.json exactly as before.
    /// </summary>
    private static void BothGroupsUndo(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var journal = Prepare(mod, Clip, Loud(), (Pack, Faces));
        Commit(mod, journal);
        var meta = Meta(mod.Root);
        check(GroupNames(meta) is [.., SilentTwinMeta.Group, ModFacePackMeta.Group] && journal.TwinEdits.Count > 0 && journal.FacePackEdits.Count > 0,
            "a save with a twin and a face pack ends the groups Sounds and effects, Expressions and lip sync");
        check(SilentTwinMeta.ReverseProblem(meta, journal.TwinEdits) != null,
            "the switch's edits alone can't come out while the face pack group is after it");
        var twin = journal.Files.Single(f => f.Twin);
        var pack = journal.Files.Single(f => f.FacePack);
        check(Message(() => Undo(mod, journal)) == null, "the save's undo goes ahead");
        check(Unstamped(mod.Root) == before && !File.Exists(twin.Target) && !File.Exists(pack.Target),
            "and takes both groups out, the twin and the pack with them, meta.json exactly as before");
    }

    /// <summary>
    /// A New option save into a mod without groups makes its option's group, a twin option in it and the Expressions and lip sync group
    /// after it. Its undo takes them all out in one write, leaving meta.json exactly as before.
    /// </summary>
    private static void NewOptionGroupsUndo(string home, Action<bool, string> check)
    {
        var (commits, root, manifest) = Copy(home);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "meta.json"), ModMetadata.CreateV4ModMetadata(ModName, "Test", "", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        }).ToJsonString());
        var before = Unstamped(root);
        var journal = commits.PrepareAsync(Request(AnimationDestination.NewOption, "Partner"), manifest,
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, Loud()), CancellationToken.None, facePacks: [(Pack, Faces)]).GetAwaiter().GetResult();
        foreach (var file in journal.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        }
        commits.WriteOptionMetadata(journal, manifest.ManipulationsJson);
        commits.WriteTwinMetadata(journal);
        commits.WriteFacePackMetadata(journal);
        journal.State = "Completed";
        var meta = Meta(root);
        check(GroupNames(meta) is [AnimationOptionMeta.ActorsGroup, ModFacePackMeta.Group] &&
              Names(Group(meta, AnimationOptionMeta.ActorsGroup)) is ["Partner", "Partner (no sounds)"] &&
              OnMaps(root, Pack) == journal.Files.Single(f => f.FacePack).RelativePath,
            "a New option save into a mod without groups ends Actors (its option and twin option), then Expressions and lip sync");
        check(Message(() => AnimationCommitService.CheckOptionUndo(journal)) == null, "its undo passes its check");
        journal.State = "Undoing";
        AnimationCommitService.UndoOption(journal);
        check(Unstamped(root) == before && journal.Files.All(f => !File.Exists(f.Target)),
            "and takes the face pack group, the twin option and its option's group out, meta.json exactly as before");
    }

    /// <summary><paramref name="mod"/> with its clips read again as the mod maps them now, as the next In place save reads them.</summary>
    private static Mod Reread(Mod mod)
    {
        var files = Meta(mod.Root)["DefaultData"]!["Files"]!;
        AnimationResource Read(string gamePath)
        {
            var relative = files[gamePath]!.GetValue<string>().Replace('\\', '/');
            var path = Path.GetFullPath(Path.Combine(mod.Root, relative));
            return new AnimationResource(gamePath, path, AnimationPap.Hash(File.ReadAllBytes(path)), "Mod", mod.Root, relative);
        }
        return mod with { Manifest = new AnimationDependencyManifest([Read(Clip), Read(Second)], ImmutableDictionary<string, byte[]>.Empty) };
    }

    /// <summary>
    /// Three In place saves of one timeline: A writes the pack, B plays it unchanged (reused), C replaces it. Undone newest first, each
    /// goes ahead: an older save that reused the pack never holds a newer one's undo, and the meta ends as before all three.
    /// </summary>
    private static void WriteReuseReplaceUndoesInTurn(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var before = Unstamped(mod.Root);
        var a = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces));
        Commit(mod, a);
        mod = Reread(mod);
        var b = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(45), (Pack, Faces));
        b.CreatedUtc = a.CreatedUtc.AddSeconds(1);
        Commit(mod, b);
        mod = Reread(mod);
        var c = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(50), (Pack, MoreFaces));
        c.CreatedUtc = a.CreatedUtc.AddSeconds(2);
        Commit(mod, c);
        AnimationEditJournal[] all = [a, b, c];
        check(b.ReusedFiles.SequenceEqual([Pack]) && !b.Files.Any(f => f.FacePack) && c.DroppedFacePacks.Count == 1 &&
              AnimationEditService.LaterEditUsesAdded(a, all),
            "write, reuse, replace: B reuses A's pack, C replaces it, and A's undo waits for both");
        check(!AnimationEditService.LaterEditUsesAdded(c, all) && Message(() => Undo(mod, c)) == null,
            "C's undo goes ahead: the older B that reused the pack doesn't hold it");
        c.State = "Undone";
        check(OnMaps(mod.Root, Pack) == a.Files.Single(f => f.FacePack).RelativePath && File.ReadAllBytes(a.Files.Single(f => f.FacePack).Target).SequenceEqual(Faces),
            "C's undo puts A's pack back where B plays it");
        check(!AnimationEditService.LaterEditUsesAdded(b, all) && Message(() => Undo(mod, b)) == null, "then B's undo goes ahead");
        b.State = "Undone";
        check(!AnimationEditService.LaterEditUsesAdded(a, all) && Message(() => Undo(mod, a)) == null, "then A's");
        check(Unstamped(mod.Root) == before && File.ReadAllBytes(Path.Combine(mod.Root, ClipFile)).SequenceEqual(SilentTwinCommitFixture.Quiet(30)) &&
              all.SelectMany(j => j.Files).Where(f => f.FacePack).All(f => !File.Exists(f.Target)),
            "and the mod ends as before all three saves");
    }

    /// <summary>
    /// An In place save whose outputs span two mods (the other mod's first): the pack and the group go only into the mod of the file the save
    /// edits, the captured clip's, or the startup's when the edit is the startup's.
    /// </summary>
    private static void TwoModsPackInClipMod(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var otherRoot = Path.Combine(home, "Other");
        Directory.CreateDirectory(Path.Combine(otherRoot, "files"));
        var quiet = SilentTwinCommitFixture.Quiet(30);
        File.WriteAllBytes(Path.Combine(otherRoot, SecondFile), quiet);
        var otherMeta = ModMetadata.CreateV4ModMetadata("Other", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Second] = SecondFile }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        otherMeta["Groups"] ??= new JsonArray();
        File.WriteAllText(Path.Combine(otherRoot, "meta.json"), otherMeta.ToJsonString());
        mod = mod with
        {
            Manifest = new AnimationDependencyManifest(
            [
                new AnimationResource(Second, Path.Combine(otherRoot, SecondFile), AnimationPap.Hash(quiet), "Other", otherRoot, SecondFile),
                mod.Manifest.Resources.Single(r => r.GamePath == Clip),
            ], ImmutableDictionary<string, byte[]>.Empty),
        };
        var (beforeMod, beforeOther) = (Unstamped(mod.Root), Unstamped(otherRoot));
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(Second, SilentTwinCommitFixture.Quiet(50)).Add(Clip, SilentTwinCommitFixture.Quiet(40));

        // A startup edit: the file the save edits is the startup, in the other mod, while the captured clip is the loop.
        var startup = mod.Commits.PrepareAsync(Request(AnimationDestination.InPlace), mod.Manifest, outputs, CancellationToken.None,
            facePacks: [(Pack, Faces)], facePacksFor: Second).GetAwaiter().GetResult();
        check(startup.Files.SingleOrDefault(f => f.FacePack) is { ModDirectory: "Other" } startupPack && startupPack.ModRoot == otherRoot,
            "a startup edit's pack goes into the startup's own mod, not the captured clip's");

        var journal = mod.Commits.PrepareAsync(Request(AnimationDestination.InPlace), mod.Manifest, outputs,
            CancellationToken.None, facePacks: [(Pack, Faces)], facePacksFor: Clip).GetAwaiter().GetResult();
        var pack = journal.Files.SingleOrDefault(f => f.FacePack);
        check(journal.Files.Select(f => f.ModRoot).Distinct().Count() == 2 && pack is { ModDirectory: "Mod" } && pack.ModRoot == mod.Root,
            "an In place save writing two mods is not refused: its pack goes into the edited clip's own mod");
        Commit(mod, journal);
        check(OnMaps(mod.Root, Pack) == pack?.RelativePath && Group(Meta(otherRoot), ModFacePackMeta.Group) == null &&
              !Directory.Exists(Path.Combine(otherRoot, "instant_edit")),
            "the group is made in the clip's mod only, the other mod gets no group and no pack");
        check(Message(() => Undo(mod, journal)) == null && Unstamped(mod.Root) == beforeMod && Unstamped(otherRoot) == beforeOther &&
              File.ReadAllBytes(Path.Combine(otherRoot, SecondFile)).SequenceEqual(quiet) && pack is not null && !File.Exists(pack.Target),
            "undo puts both mods back as they were");

        // The captured clip is no mod's: there is no mod for its faces.
        var game = mod with
        {
            Manifest = new AnimationDependencyManifest(
            [
                new AnimationResource(Clip, @"D:\Game\pose04_loop.pap", AnimationPap.Hash([9])),
                mod.Manifest.Resources.Single(r => r.GamePath == Second),
            ], ImmutableDictionary<string, byte[]>.Empty),
        };
        check(Message(() => game.Commits.PrepareAsync(Request(AnimationDestination.InPlace), game.Manifest,
                ImmutableDictionary<string, byte[]>.Empty.Add(Second, SilentTwinCommitFixture.Quiet(50)), CancellationToken.None,
                facePacks: [(Pack, Faces)]).GetAwaiter().GetResult()) != null,
            "a save whose captured clip isn't from a mod is refused for its faces");
    }

    /// <summary>The mod's group lost its On option: a pack staged for it would be mapped nowhere, so the save is refused before staging.</summary>
    private static void OnRemovedRefused(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var (placed, _) = ModFacePackMeta.Place(Meta(mod.Root), [(Pack, ModFacePackMeta.Folder + "old.pap")]);
        var group = Group(placed, ModFacePackMeta.Group)!;
        var options = group["Options"]!.AsArray();
        options.Remove(options.OfType<JsonObject>().Single(option => option["Name"]!.GetValue<string>() == ModFacePackMeta.On));
        File.WriteAllText(Path.Combine(mod.Root, "meta.json"), placed.ToJsonString());
        var before = MetaText(mod.Root);
        check(Message(() => Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces))) == ModFacePackMeta.RefuseOff &&
              MetaText(mod.Root) == before && !Directory.Exists(Path.Combine(mod.Root, "instant_edit")),
            "a save whose mod's group has no On option is refused before staging its pack");
    }

    /// <summary>
    /// A face pack written over where the mod maps it (an In place save of the mod's own pack, or a face session's save of a face in it) is a
    /// clip for its twin: a twin it has is kept in step, so with Sounds and effects Off the new faces play. Only the group's packs are not.
    /// </summary>
    private static void OwnPackTwinKept(Action<bool, string> check)
    {
        var own = new AnimationFileChange(Pack.Replace("ie_0c4f7a12", "smile_set"), @"D:\Mods\Mod\faces\smile.ie01234567.pap", "Mod", @"D:\Mods\Mod",
            "faces/smile.ie01234567.pap", "a", "b", "", "s1", "faces/smile.pap");
        var clip = new AnimationFileChange(Clip, @"D:\Mods\Mod\files\pose.ie01234567.pap", "Mod", @"D:\Mods\Mod", "files/pose.ie01234567.pap", "a", "b", "", "s2");
        check(AnimationCommitService.TwinClip(own) && AnimationCommitService.TwinClip(clip) && !AnimationCommitService.TwinClip(own with { FacePack = true }),
            "a mod's own face pack in a save's outputs keeps its twin in step like a clip; the group's pack never has one");
    }

    /// <summary>
    /// Save A writes the mod's own pack in place (a face copied into it), a later save B of another timeline plays that pack unchanged
    /// (reused): A's undo waits for B's, which would otherwise name a face the pack no longer has. An older save that reused it holds nothing.
    /// </summary>
    private static void OwnPackReuseHoldsUndo(Action<bool, string> check)
    {
        var path = Pack.Replace("ie_0c4f7a12", "smile_set");
        var now = DateTime.UtcNow;
        var a = new AnimationEditJournal { Id = Guid.NewGuid(), CreatedUtc = now, State = "Completed" };
        a.Files.Add(new AnimationFileChange(path, @"D:\Mods\Mod\faces\smile.ie01234567.pap", "Mod", @"D:\Mods\Mod", "faces/smile.ie01234567.pap", "a", "b", "", "s1",
            "faces/smile.pap"));
        var b = new AnimationEditJournal { Id = Guid.NewGuid(), CreatedUtc = now.AddSeconds(1), State = "Completed", ReusedFiles = [path] };
        var older = new AnimationEditJournal { Id = Guid.NewGuid(), CreatedUtc = now.AddSeconds(-1), State = "Completed", ReusedFiles = [path] };
        check(AnimationEditService.LaterEditUsesAdded(a, [a, b]) && !AnimationEditService.LaterEditUsesAdded(a, [a, older]),
            "a later save reusing the mod's own pack, written in place by an earlier one, holds that save's undo; an older one doesn't");
        b.State = "Undone";
        check(!AnimationEditService.LaterEditUsesAdded(a, [a, b]), "once the later save is undone, the earlier one's undo goes ahead");
    }

    /// <summary>A pack whose name has folder levels (a mod's own TMPP name an All races save puts in the group) stages like any other.</summary>
    private static void NestedPackStages(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var nested = Pack.Replace("ie_0c4f7a12", "emot/laugh");
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (nested, Faces));
        check(journal.Files.SingleOrDefault(f => f.FacePack) is { } pack && pack.GamePath == nested && Fresh(pack.RelativePath, ModFacePackMeta.Folder, nested) &&
              Valid(mod.Commits, journal),
            "a pack named with folder levels stages in the faces folder and passes recovery's checks");
    }

    private static void OlderJournalLoads(string home, Action<bool, string> check)
    {
        var mod = InPlace(home);
        var journal = Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40));
        var path = Path.Combine(mod.Store.DirectoryFor(journal.Id), "journal.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json.Remove(nameof(AnimationEditJournal.FacePackEdits));
        json.Remove(nameof(AnimationEditJournal.DroppedFacePacks));
        foreach (var file in json["Files"]!.AsArray().OfType<JsonObject>())
            file.Remove(nameof(AnimationFileChange.FacePack));
        File.WriteAllText(path, json.ToJsonString());
        var loaded = mod.Store.Load().SingleOrDefault(j => j.Id == journal.Id);
        check(loaded is { FacePackEdits.Count: 0, DroppedFacePacks.Count: 0 } && loaded.Files.Count > 0 && loaded.Files.All(f => !f.FacePack),
            "a journal written before face packs loads with none");
    }

    private static void ActivationChecksPackFile(Action<bool, string> check)
    {
        var clip = new AnimationFileChange(Clip, @"D:\Mods\Mod\files\pose.ie01234567.pap", "Mod", @"D:\Mods\Mod", "files/pose.ie01234567.pap", "", "a", "", "s1");
        var pack = new AnimationFileChange(Pack, @"D:\Mods\Mod\instant_edit\faces\ie_0c4f7a12.ie01234567.pap", "Mod", @"D:\Mods\Mod",
            "instant_edit/faces/ie_0c4f7a12.ie01234567.pap", "", "b", "", "s2", FacePack: true);
        var validated = new List<AnimationFileChange>();
        AnimationCommitService.VerifyActivationAsync([clip, pack], _ => Task.FromResult(clip.Target), validated.Add, () => Task.CompletedTask)
            .GetAwaiter().GetResult();
        check(validated.SequenceEqual([clip, pack]),
            "activation checks a face pack's file, not what its game path resolves to (the group may be Off where the actor plays)");
    }

    private static void PackPathsRefused(string home, Action<Action, string> reject)
    {
        var mod = InPlace(home);
        reject(() => Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Clip.Replace("pose04", "pose06"), Faces)),
            "a face pack must be a face folder's nonresident PAP");
        reject(() => Prepare(mod, Clip, SilentTwinCommitFixture.Quiet(40), (Pack, Faces), (Pack.ToUpperInvariant(), MoreFaces)),
            "two face packs at one game path are refused");
    }
}
