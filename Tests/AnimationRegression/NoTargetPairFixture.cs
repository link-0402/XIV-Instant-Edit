using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// An emote's no-target pair (/dote alone plays its own file): which file pairs with which, when the saved motion fits it, the pair's
/// file as a save writes it, and its journal entries staged, written and undone on a temporary mod. The game side (durations, the
/// collection, Penumbra) is checked in game.
/// </summary>
internal static class NoTargetPairFixture
{
    private const string Edited = "chara/human/c0101/animation/a0001/bt_common/emote_sp/sp90.pap";
    private const string Pair = "chara/human/c0101/animation/a0001/bt_common/emote_sp/sp90_no_target.pap";
    private static readonly HashSet<string> Keys = ["emote_sp/sp90", "emote_sp/sp90_no_target", "emote/wave", "emote_sp/sp91"];

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Paths(check);
        Fits(check);
        Build(check, reject);
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditNoTargetPairRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            Journal(check);
            Guards(parent, check);
            Renamed(parent, check, reject);
            Added(parent, check);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static void Paths(Action<bool, string> check)
    {
        check(NoTargetPairs.PairPath(Edited, Keys.Contains) == Pair && NoTargetPairs.PairPath(Pair, Keys.Contains) == Edited,
            "a clip's pair is the file beside it whose key adds or drops _no_target");
        check(NoTargetPairs.PairPath("chara/human/c0101/animation/a0001/bt_common/emote/wave.pap", Keys.Contains) == null &&
              NoTargetPairs.PairPath("chara/human/c0101/animation/a0001/bt_common/emote_sp/sp91.pap", Keys.Contains) == null,
            "a clip has a pair only when the game has both keys");
        check(NoTargetPairs.PairPath("chara/human/c0101/animation/a0001/bt_emote/emote_sp/sp90.pap", Keys.Contains) == null &&
              NoTargetPairs.PairPath("chara/human/c0101/animation/f0001/nonresident/emote_sp/sp90.pap", Keys.Contains) == null &&
              NoTargetPairs.PairPath("chara/monster/m0001/animation/a0001/bt_common/emote_sp/sp90.pap", Keys.Contains) == null,
            "only a character's bt_common clips pair");
        string? Names(string key) => key == "emote_sp/sp90" ? "Fond Wave" : null;
        check(NoTargetPairs.Name("emote_sp/sp90_no_target", Names) == "Fond Wave (no target)" && NoTargetPairs.Name("emote_sp/sp90", Names) == "Fond Wave" &&
              NoTargetPairs.Name("emote_sp/sp90_no_target", _ => null) == NoTargetPairs.NoTargetName(AnimationLibrary.TimelineName("emote_sp/sp90")),
            "the pair is named after the emote it stands in for, else after its key");

        // The load table gives a c0801 actor borrowing c0101's sp90 its own no-target file, or c0101's when it has none.
        const string Own = "chara/human/c0801/animation/a0001/bt_common/emote_sp/sp90_no_target.pap";
        check(NoTargetPairs.PairPath(Edited, Keys.Contains, "c0801", path => path) == Own &&
              NoTargetPairs.PairPath(Edited, Keys.Contains, "c0801", path => path.Replace("c0801", "c0101")) == Pair,
            "the pair is the file the actor's race plays for the pair's key");
        check(NoTargetPairs.PairPath(Edited, Keys.Contains, null, path => path) == Pair && NoTargetPairs.PairPath(Edited, Keys.Contains, "c0801") == Pair &&
              NoTargetPairs.PairPath(Edited, Keys.Contains, "c0801", _ => "chara/human/c0801/animation/a0001/bt_common/emote/wave.pap") == null,
            "without the actor's race or a table the pair is beside the edited file; a table giving another key gives none");
    }

    private static void Fits(Action<bool, string> check)
    {
        var doc = new TimelineDocument(30, 30, null, [], 1);
        var repeat = new MotionLayer("r1", MotionLayerKind.Repeat, "Repeat 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth,
            Repeat: new MotionRepeat(0, 10, 2));
        check(!NoTargetPairs.TimingChanged(doc) && NoTargetPairs.TimingChanged(doc with { Length = 40 }) &&
              NoTargetPairs.TimingChanged(doc with { Cuts = new MotionCuts(30, [new MotionPart(0, 20)], []) }) &&
              NoTargetPairs.TimingChanged(doc with { Motion = [repeat] }) && !NoTargetPairs.TimingChanged(doc with { Motion = [repeat with { Enabled = false }] }) &&
              !NoTargetPairs.TimingChanged(doc with { Cuts = MotionCuts.WholeOf(30) }),
            "a new length, a cut, a stretch or a repeat changes the timing; whole cuts and a repeat turned off don't");
        var one = new AnimationPap(TmbFileFixture.BuildPap([("cbem_sp90_no_target", 0)], [TmbFileFixture.Sample()], false, []));
        var two = new AnimationPap(TmbFileFixture.BuildPap([("cbem_sp90_no_target", 0), ("cbem_sp90_start", 1)],
            [TmbFileFixture.Sample(), TmbFileFixture.Sample()], false, []));
        check(NoTargetPairs.Fits(one, 0, 30, 30, false), "a pair with one entry on the clip's binding and the saved motion's length fits");
        check(!NoTargetPairs.Fits(one, 0, 30, 31, false) && !NoTargetPairs.Fits(one, 0, null, 30, false) && !NoTargetPairs.Fits(one, 0, 30, null, false) &&
              !NoTargetPairs.Fits(one, 1, 30, 30, false) && !NoTargetPairs.Fits(two, 0, 30, 30, false) && !NoTargetPairs.Fits(one, 0, 30, 30, true),
            "another length, an unknown one, another binding, another entry beside it or a change of timing keeps the pair's own");
    }

    private static void Build(Action<bool, string> check, Action<Action, string> reject)
    {
        var pairTimeline = TmbFileFixture.Sample();
        var source = TmbFileFixture.BuildPap([("cbem_sp90_no_target", 0)], [pairTimeline], false, []);
        var plain = new AnimationPap(TmbFileFixture.BuildPap([("cbem_sp90", 0)], [TmbFileFixture.Sample("emot/other")], false, []));
        var savedBytes = new AnimationPap(plain.ReplaceHavok([0x57, 0xE0, 0xE0, 0x57, 9, 8, 7, 6, 5, 4, 3, 2])).WithModel(801, 0);
        var saved = new AnimationPap(savedBytes);
        var built = new AnimationPap(NoTargetPairs.Build(source, savedBytes));
        check(built.Havok.SequenceEqual(saved.Havok) && built.ModelId == 801 && built.ModelType == 0,
            "the pair takes the saved file's motion and header race");
        check(built.Entries.SequenceEqual(new AnimationPap(source).Entries) && built.TimelineBytes(0).SequenceEqual(pairTimeline),
            "the pair keeps its own entry and timeline, so its own events still play");
        reject(() => NoTargetPairs.Build(TmbFileFixture.BuildPap([("cbem_sp90_no_target", 0)], [[.. "TMLB"u8, 12, 0, 0, 0, 0, 0, 0, 0]], false, []),
            savedBytes), "a pair whose timeline can't be read");
        var plainBytes = TmbFileFixture.BuildPap([("cbem_sp90", 0)], [TmbFileFixture.Sample("emot/other")], false, []);
        var retimed = TmbFileFixture.BuildPap([("cbem_sp90", 0)], [TmbFileFixture.Sample()], false, []);
        check(!NoTargetPairs.MotionChanged(plainBytes, retimed) && !NoTargetPairs.MotionChanged(plainBytes, new AnimationPap(plainBytes).WithModel(801, 0)) &&
              NoTargetPairs.MotionChanged(plainBytes, savedBytes),
            "a save that kept the motion (only its timeline or header changed) leaves the pair alone; a new motion writes it");
    }

    /// <summary>
    /// The guards before an in-place save writes the pair over the edited option's own file: a file nothing else can give, that may be replaced.
    /// Each refusal keeps the pair's own file and the edit saves as usual.
    /// </summary>
    private static void Guards(string parent, Action<bool, string> check)
    {
        var mod = Path.Combine(parent, "Guards", "Mod");
        foreach (var folder in new[] { "role1", "role2", "shared" })
            Directory.CreateDirectory(Path.Combine(mod, folder));
        File.WriteAllBytes(Path.Combine(mod, "role1", "main.pap"), [1]);
        var sharedFile = Path.Combine(mod, "shared", "pair.pap");
        File.WriteAllBytes(sharedFile, [5, 5]);
        var edited = new AnimationResource(Edited, Path.Combine(mod, "role1", "main.pap"), AnimationPap.Hash([1]), "Mod", mod, "role1/main.pap");
        var current = new AnimationResource(Pair, sharedFile, AnimationPap.Hash([5, 5]), "Mod", mod, "shared/pair.pap");
        var metaPath = WriteMeta(mod, folder => new JsonObject { [Edited] = folder + "/main.pap", [Pair] = "shared/pair.pap" });
        check(AnimationEditService.CanRenamePair(current, edited, Pair), "a pair file only the edited role and its Single group's other roles give is renamed");

        void Add(Action<JsonObject> change)
        {
            var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            change(meta);
            File.WriteAllText(metaPath, meta.ToJsonString());
        }
        JsonObject Group(string type) => new()
        {
            ["Type"] = type, ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Extras",
            ["Options"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Extras", ["Files"] = new JsonObject { [Pair] = "shared/pair.pap" } }),
        };
        var before = File.ReadAllText(metaPath);
        Add(meta => meta["Groups"]!.AsArray().Add(Group("Multi")));
        var extras = AnimationEditService.CanRenamePair(current, edited, Pair);
        File.WriteAllText(metaPath, before);
        Add(meta => meta["Groups"]!.AsArray().Add(Group("Single")));
        var otherSingle = AnimationEditService.CanRenamePair(current, edited, Pair);
        File.WriteAllText(metaPath, before);
        Add(meta => meta["DefaultData"]!["Files"]![Pair] = "shared/pair.pap");
        var defaults = AnimationEditService.CanRenamePair(current, edited, Pair);
        File.WriteAllText(metaPath, before);
        check(!extras && !otherSingle && !defaults, "another group's option or the default data giving the same file keeps the pair's own");
        Add(meta => meta["Groups"]!.AsArray().Add(new JsonObject
        {
            ["Type"] = "Multi", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Extras",
            ["Options"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Extras", ["Files"] = new JsonObject { [Pair] = "role2/pair.pap" } }),
        }));
        check(AnimationEditService.CanRenamePair(current, edited, Pair), "another option giving its own file there doesn't stop the rename");
        File.WriteAllText(metaPath, before);

        File.SetAttributes(sharedFile, FileAttributes.ReadOnly);
        try { check(!AnimationEditService.CanRenamePair(current, edited, Pair), "a read-only pair file keeps its own"); }
        finally { File.SetAttributes(sharedFile, FileAttributes.Normal); }
        check(!AnimationEditService.CanRenamePair(current with { ResolvedPath = Path.Combine(parent, "Guards", "outside.pap") }, edited, Pair) &&
              !AnimationEditService.CanRenamePair(current with { RelativePath = "../outside.pap" }, edited, Pair),
            "a pair file outside the mod keeps its own");
    }

    private static AnimationBakeRequest Request(AnimationDestination destination, string? pair = Pair)
    {
        var clip = new AnimationClip(Edited, "cbem_sp90", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Fond Wave", clip, null, [Edited], [], DateTime.UtcNow, true);
        return new(Guid.NewGuid(), capture, destination, destination == AnimationDestination.NewMod ? "New" : "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null) { NoTargetPair = pair });
    }

    private static void Journal(Action<bool, string> check)
    {
        var request = Request(AnimationDestination.InPlace);
        check(AnimationCommitService.AddedGamePath(Pair, request) && AnimationCommitService.AddedGamePath(Pair.ToUpperInvariant(), request) &&
              !AnimationCommitService.AddedGamePath(Pair) && !AnimationCommitService.AddedGamePath(Pair, Request(AnimationDestination.InPlace, null)),
            "the pair a save names can be added; a PAP it doesn't name can't");
        check(AnimationCommitService.WritesBeside(request, Pair) && !AnimationCommitService.IsRaceCopy(request, Pair) && !AnimationCommitService.WritesBeside(request, Edited),
            "the pair goes beside the edited file as a race copy does, but is none");
        var one = AnimationCommitService.AddedRelative(request, Pair);
        check(one.StartsWith(AnimationCommitService.AddedFolder + "chara/", StringComparison.Ordinal) && one != AnimationCommitService.AddedRelative(request, Pair) &&
              !RaceCopies.IsCopy(one) && AnimationResources.SafeModRelativePath(one, Pair),
            "in place the pair is added under a fresh name each save, outside the race copies' folder");
        check(AnimationCommitService.AddedRelative(Request(AnimationDestination.NewMod), Pair) == "files/" + Pair &&
              AnimationCommitService.AddedRelative(Request(AnimationDestination.NewOption), Pair, "instant_edit/Partner/").StartsWith("instant_edit/Partner/chara/", StringComparison.Ordinal),
            "in a new mod or option it goes where the edited file does");
        var old = JsonSerializer.Deserialize<AnimationTimelineEdit>("""{"Startup":false,"EntryIndex":0,"DurationSeconds":null}""")!;
        check(old.NoTargetPair == null, "a journal from before pairs names none");
        var edit = new AnimationTimelineEdit(false, 0, null, [new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All,
            MotionInterpolation.Smooth)], "base") { NoTargetPair = Pair };
        var journal = new AnimationEditJournal
        {
            Request = Request(AnimationDestination.InPlace) with { Timeline = edit }, State = "Completed",
            Files = [new AnimationFileChange(Edited, "t1", "Mod", "r", "e.pap", "b", "after1", "", "s"), new AnimationFileChange(Pair, "t2", "Mod", "r", "p.pap", "b", "after2", "", "s")],
        };
        var timeline = TimelineToolsFixture.Source(new AnimationClip(Pair, "cbem_sp90_no_target", 0, 0, 42, "chara/test.sklb"),
            new TimelineDocument(30, 30, null, [], 1));
        check(AnimationEditService.EditAgainFileProblem(journal, timeline with { Resource = timeline.Resource with { GamePath = Pair, Hash = "after2" } }) != null &&
              AnimationEditService.EditAgainFileProblem(journal, timeline with { Resource = timeline.Resource with { GamePath = Edited, Hash = "after1" } }) == null,
            "the pair opened later doesn't take the edited clip's layers back");
    }

    /// <summary>
    /// Two roles map their own file at the edited path and share one file at the pair's. Saving Role 1 in place renames the pair inside Role 1
    /// only: Role 2 keeps the shared file. Undo leaves meta.json as it was.
    /// </summary>
    private static void Renamed(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var mod = Path.Combine(parent, "Renamed", "Mod");
        foreach (var folder in new[] { "role1", "role2", "shared" })
            Directory.CreateDirectory(Path.Combine(mod, folder));
        File.WriteAllBytes(Path.Combine(mod, "role1", "main.pap"), [1]);
        File.WriteAllBytes(Path.Combine(mod, "role2", "main.pap"), [2]);
        var sharedFile = Path.Combine(mod, "shared", "pair.pap");
        File.WriteAllBytes(sharedFile, [5, 5]);
        var metaPath = WriteMeta(mod, folder => new JsonObject { [Edited] = folder + "/main.pap", [Pair] = "shared/pair.pap" });
        var before = Unstamped(metaPath);

        var config = Path.Combine(parent, "Renamed", "Config");
        var backups = new ModelBackupStore(config);
        var store = new AnimationJournalStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        ImmutableArray<AnimationResource> resources =
        [
            new(Edited, Path.Combine(mod, "role1", "main.pap"), AnimationPap.Hash([1]), "Mod", mod, "role1/main.pap"),
            new(Pair, sharedFile, AnimationPap.Hash([5, 5]), "Mod", mod, "shared/pair.pap"),
        ];
        var manifest = new AnimationDependencyManifest(resources, ImmutableDictionary<string, byte[]>.Empty);
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(Edited, SilentTwinCommitFixture.Quiet(11)).Add(Pair, SilentTwinCommitFixture.Quiet(22));
        reject(() => commits.PrepareAsync(Request(AnimationDestination.InPlace), manifest, outputs, CancellationToken.None).GetAwaiter().GetResult(),
            "a pair renamed in place without the option it belongs to");
        var journal = commits.PrepareAsync(Request(AnimationDestination.InPlace), manifest, outputs, CancellationToken.None,
            raceOwners: new Dictionary<string, (string, string)> { [Pair] = (Edited, "role1/main.pap") }).GetAwaiter().GetResult();
        var edited = journal.Files.Single(f => f.GamePath == Edited);
        var pair = journal.Files.Single(f => f.GamePath == Pair);
        check(pair is { RenamedFor: Edited, RenamedForFile: "role1/main.pap", RenamedFromRelativePath: "shared/pair.pap", AddedFor: null, RaceCopy: true } &&
              pair.RelativePath.StartsWith("shared/pair.ie", StringComparison.Ordinal) && !RaceCopies.IsCopy(pair.RelativePath) && !edited.RaceCopy,
            "a pair the edited option gives is renamed where it is, for that option, and marked as checked by its own file");

        // Activation: a pair whose path still resolves to another file (an option the rename left) is checked by its file, never failing the save.
        var resolvedTo = new Dictionary<string, string> { [Edited] = edited.Target, [Pair] = sharedFile };
        var checkedFiles = new List<string>();
        AnimationCommitService.VerifyActivationAsync(journal.Files, path => Task.FromResult(resolvedTo[path]), file => checkedFiles.Add(file.GamePath),
            () => Task.CompletedTask).GetAwaiter().GetResult();
        check(checkedFiles.Contains(Pair) && checkedFiles.Contains(Edited), "a pair that doesn't win its path at activation leaves the save standing");
        reject(() => AnimationCommitService.VerifyActivationAsync(journal.Files,
                path => Task.FromResult(path == Edited ? sharedFile : resolvedTo[path]), _ => { }, () => Task.CompletedTask).GetAwaiter().GetResult(),
            "the edited file that doesn't win its path still fails activation");

        var written = new List<AnimationFileChange>();
        foreach (var file in journal.Files)
        {
            var old = Path.GetFullPath(Path.Combine(file.ModRoot, file.RenamedFromRelativePath!));
            var withBackup = file with { Backup = backups.Create(old, file.ModDirectory, file.RenamedFromRelativePath!) };
            AnimationJournalStore.WriteAtomic(withBackup.Target, File.ReadAllBytes(withBackup.Staged));
            AnimationCommitService.FinishRename(withBackup, journal.Files);
            written.Add(withBackup);
        }
        string? Mapped(int option, string path) => JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]![option]!["Files"]![path]?.GetValue<string>();
        check(Mapped(0, Edited) == edited.RelativePath && Mapped(0, Pair) == pair.RelativePath, "Role 1 plays the edit and its pair");
        check(Mapped(1, Edited) == "role2/main.pap" && Mapped(1, Pair) == "shared/pair.pap" && File.ReadAllBytes(sharedFile).SequenceEqual<byte>([5, 5]),
            "Role 2 still plays the shared pair file, which stays as it was");
        foreach (var file in Enumerable.Reverse(written))
            AnimationCommitService.UndoRename(file, () => backups.Resolve(backups.Describe(file.ModDirectory, file.RenamedFromRelativePath!).Id, Path.GetFileName(file.Backup)));
        check(Unstamped(metaPath) == before && File.ReadAllBytes(Path.Combine(mod, "role1", "main.pap")).SequenceEqual<byte>([1]) &&
              !File.Exists(pair.Target) && !File.Exists(edited.Target),
            "undo puts both roles' files back and leaves meta.json as it was");
    }

    /// <summary>
    /// Two roles map their own file at the edited path and nothing at the pair's (the game gives it). Saving Role 1 in place adds the pair
    /// beside Role 1's file only. Undo leaves meta.json as it was.
    /// </summary>
    private static void Added(string parent, Action<bool, string> check)
    {
        var mod = Path.Combine(parent, "Added", "Mod");
        foreach (var folder in new[] { "role1", "role2" })
            Directory.CreateDirectory(Path.Combine(mod, folder));
        File.WriteAllBytes(Path.Combine(mod, "role1", "main.pap"), [1]);
        File.WriteAllBytes(Path.Combine(mod, "role2", "main.pap"), [2]);
        var metaPath = WriteMeta(mod, folder => new JsonObject { [Edited] = folder + "/main.pap" });
        var before = Unstamped(metaPath);

        var config = Path.Combine(parent, "Added", "Config");
        var backups = new ModelBackupStore(config);
        var store = new AnimationJournalStore(config);
        var commits = new AnimationCommitService(null!, null!, backups, store);
        ImmutableArray<AnimationResource> resources = [new(Edited, Path.Combine(mod, "role1", "main.pap"), AnimationPap.Hash([1]), "Mod", mod, "role1/main.pap")];
        var manifest = new AnimationDependencyManifest(resources, ImmutableDictionary<string, byte[]>.Empty);
        var outputs = ImmutableDictionary<string, byte[]>.Empty.Add(Edited, SilentTwinCommitFixture.Quiet(11));
        IReadOnlyDictionary<string, byte[]> added = new Dictionary<string, byte[]> { [Pair] = SilentTwinCommitFixture.Quiet(22) };
        var request = Request(AnimationDestination.InPlace);
        var journal = commits.PrepareAsync(request, manifest, outputs, CancellationToken.None, (Edited, added, null, null, null)).GetAwaiter().GetResult();
        var edited = journal.Files.Single(f => f.GamePath == Edited);
        var pair = journal.Files.Single(f => f.GamePath == Pair);
        check(pair is { AddedFor: Edited, RaceCopy: true } && pair.AddedForFile == edited.RelativePath && !RaceCopies.IsCopy(pair.RelativePath),
            "a pair the edited option doesn't map is added beside the edited file as it will be after its rename");
        var reloaded = store.Load().Single(j => j.Id == journal.Id);
        var valid = reloaded.Request.Timeline!.NoTargetPair == Pair;
        foreach (var file in reloaded.Files)
            try { commits.ValidateTarget(reloaded, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid, "the pair survives the journal being read back, and recovery accepts its entries");

        var old = Path.GetFullPath(Path.Combine(edited.ModRoot, edited.RenamedFromRelativePath!));
        var renamed = edited with { Backup = backups.Create(old, edited.ModDirectory, edited.RenamedFromRelativePath!) };
        AnimationJournalStore.WriteAtomic(renamed.Target, File.ReadAllBytes(renamed.Staged));
        AnimationCommitService.FinishRename(renamed, journal.Files);
        AnimationCommitService.WriteAdded(pair, journal.Files, inPlace: true);
        string? Mapped(int option, string path) => JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]![option]!["Files"]![path]?.GetValue<string>();
        check(Mapped(0, Edited) == edited.RelativePath && Mapped(0, Pair) == pair.RelativePath && Mapped(1, Pair) == null &&
              File.ReadAllBytes(pair.Target).SequenceEqual(SilentTwinCommitFixture.Quiet(22)),
            "only the edited role plays the pair");
        AnimationCommitService.CheckAddedUndo(pair);
        AnimationCommitService.UndoAdded(pair, journal.Files);
        AnimationCommitService.UndoRename(renamed, () => backups.Resolve(backups.Describe(renamed.ModDirectory, renamed.RenamedFromRelativePath!).Id, Path.GetFileName(renamed.Backup)));
        check(Unstamped(metaPath) == before && !File.Exists(pair.Target) && File.ReadAllBytes(Path.Combine(mod, "role1", "main.pap")).SequenceEqual<byte>([1]),
            "undo takes the pair away and leaves meta.json as it was");
    }

    // A mod with a Role group of two options, each mapping what files gives for its folder.
    private static string WriteMeta(string mod, Func<string, JsonObject> files)
    {
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        JsonObject Role(string name, string folder) => new() { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name, ["Files"] = files(folder) };
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Role",
            ["Options"] = new JsonArray(Role("Role 1", "role1"), Role("Role 2", "role2")),
        });
        var path = Path.Combine(mod, "meta.json");
        File.WriteAllText(path, meta.ToJsonString());
        return path;
    }

    private static string Unstamped(string metaPath)
    {
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        meta.Remove("LastWrite");
        return meta.ToJsonString();
    }
}
