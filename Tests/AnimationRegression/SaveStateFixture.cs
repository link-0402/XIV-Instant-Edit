using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Actors;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Timeline save states: the file and the check a load runs before it changes anything. Spawning, placing and restoring
/// the scene are checked in game.
/// </summary>
internal static class SaveStateFixture
{
    private static readonly Guid PartnerId = new("6c3e2f0a-91b4-4d7e-a5c8-2f1d93b7e461");
    private static readonly Guid StageCollection = new("b8a41d27-5e6f-4c90-8d13-7a2e64f05c9b");
    private static readonly Guid OwnCollection = new("0e7d5a93-c2b1-4f68-9a4e-31d8f6b20c75");
    private static readonly PartnerPreset Stage = new(PartnerId, "Stage Partner", new PartnerLink(StageCollection, "Stage"), null, null);

    public static async Task Run(Action<bool, string> check, Action<Action, string> reject)
    {
        FileRoundTrip(check, reject);
        OntoTimeline(check, reject);
        await Checks(check);
        Placement(check);
        Steps(check);
    }

    private static void Steps(Action<bool, string> check)
    {
        const string wait = "Wait for the scene to finish loading";
        check(SaveStateSteps.SaveBlocker(true, []) == wait && SaveStateSteps.SaveBlocker(false, [PartnerStage.Ready, PartnerStage.Drawn]) == wait &&
              SaveStateSteps.SaveBlocker(false, [PartnerStage.Ready]) == null, "SaveBlocked: a loading clip or a spawning Partner blocks a save");
        check(SaveStateSteps.SaveBlocker(false, [], editingFace: true) == "Leave Edit face first", "SaveBlocked: Edit face blocks a save");

        check(SaveStateSteps.RestoreWait(true, true, TimeSpan.FromSeconds(5), out var done) == null && !done, "RestoreWait: clips still loading");
        check(SaveStateSteps.RestoreWait(false, true, TimeSpan.FromSeconds(5), out done) == null && done, "RestoreWait: all clips loaded");
        check(SaveStateSteps.RestoreWait(true, false, TimeSpan.FromSeconds(5), out done) == "Left GPose" && !done, "RestoreWait: leaving GPose stops it");
        check(SaveStateSteps.RestoreWait(false, false, TimeSpan.Zero, out done) == "Left GPose" && !done,
            "RestoreWait: leaving GPose before the end is still an error");
        check(SaveStateSteps.RestoreWait(true, true, TimeSpan.FromSeconds(61), out done) == "The clips didn't load." && !done,
            "RestoreWait: gives up after 60 seconds");

        var other = new Guid("4f1b7c2e-8d3a-4e95-b06f-c2a9e85d17f3");
        var third = new Guid("a95e0d48-2c7b-4f13-8e6a-5d1f3b9c7024");
        var state = State(Self(null), Partner(null), new SaveStateActor(other, "Ring Partner", Vector3.Zero, 0, 0, null));
        var (despawn, spawn) = SaveStateSteps.Roster(state, [PartnerId, third]);
        check(despawn.SequenceEqual([third]) && spawn.SequenceEqual([other]), "Roster: Partners not in the file go, saved ones not present come");

        var one = State(Self(null), Partner(null));
        check(SaveStateSteps.SpawnWait(one, _ => PartnerStage.Ready, true, TimeSpan.Zero, out var ready) == null && ready,
            "SpawnWaitStates: all Ready");
        check(SaveStateSteps.SpawnWait(one, _ => PartnerStage.Waiting, true, TimeSpan.FromSeconds(10), out ready) == null && !ready,
            "SpawnWaitStates: still spawning");
        check(SaveStateSteps.SpawnWait(one, _ => PartnerStage.Waiting, true, TimeSpan.FromSeconds(31), out ready) == "Stage Partner did not spawn" &&
              !ready, "SpawnWaitStates: gives up after 30 seconds");
        check(SaveStateSteps.SpawnWait(one, _ => PartnerStage.Ready, false, TimeSpan.Zero, out ready) == "Left GPose" && !ready,
            "SpawnWaitStates: leaving GPose stops the load");
        check(SaveStateSteps.SpawnWait(one, _ => null, true, TimeSpan.Zero, out ready) == null && !ready,
            "SpawnWaitStates: a Partner not tracked yet is not ready");

        check(SaveStateSteps.SpawnedCheckWait(true, TimeSpan.FromSeconds(10)) == null &&
              SaveStateSteps.SpawnedCheckWait(true, TimeSpan.FromSeconds(31)) == "Timed out checking the Partners' clips" &&
              SaveStateSteps.SpawnedCheckWait(false, TimeSpan.Zero) == "Left GPose",
            "SpawnedCheckWait: the spawned Partners' clip check gives up after 30 seconds, or when GPose ends");

        var clip = Clip("Ring Mod", "Ring Mod", "AA");
        check(SaveStateSteps.Overlay(Partner(null)) == (7, 0) && SaveStateSteps.Overlay(Partner(clip)) == (0, 7) &&
              SaveStateSteps.Overlay(Self(clip)) == (0, 0) && SaveStateSteps.Overlay(Self(null)) == (0, 0),
            "Overlay: the emote over the base comes back right away without a clip, once the clip is back with one");
        Kept(check, clip, other, third);
    }

    /// <summary>Kept edits come back as a save state: the kept scene with each actor's kept clip.</summary>
    private static void Kept(Action<bool, string> check, TimelineAutosave clip, Guid other, Guid gone)
    {
        string? Names(Guid id) => id == PartnerId ? "Stage Partner" : id == other ? "Ring Partner" : null;
        var none = new Dictionary<Guid, TimelineAutosave>();
        check(SaveStateSteps.Kept(State(Self(null), Partner(null)), null, none, Names) == null && SaveStateSteps.Kept(null, null, none, Names) == null,
            "Kept: no kept clip, nothing to restore");

        var scene = State(Self(null) with { Timeline = 9 }, Partner(null), new SaveStateActor(gone, "Gone Partner", Vector3.One, 0, 3, null));
        var later = clip with { SavedUtc = scene.SavedUtc.AddMinutes(1) };
        var both = SaveStateSteps.Kept(scene, clip, new Dictionary<Guid, TimelineAutosave> { [PartnerId] = later, [gone] = clip }, Names)!;
        check(both.Actors.Length == 2 && both.Actors[0] is { Preset: null, Timeline: 9 } you && ReferenceEquals(you.Clip, clip) &&
              both.Actors[1] is { Preset: var p, Offset.X: 1, Yaw: .5f, Timeline: 42, Overlay: 7 } partner && p == PartnerId && ReferenceEquals(partner.Clip, later) &&
              both.PlayheadSeconds == 1.5f && both.SavedUtc == later.SavedUtc,
            "Kept: the scene's actors with their kept clips, its spots and playhead, dated by the newest clip; a gone preset left out");

        var added = SaveStateSteps.Kept(State(Self(null)), null, new Dictionary<Guid, TimelineAutosave> { [other] = clip }, Names)!;
        check(added.Actors.Length == 2 && added.Actors[0].Clip == null && added.Actors[1] is { Name: "Ring Partner", Offset: var at, Timeline: 0 } mate &&
              mate.Preset == other && at == Vector3.Zero && ReferenceEquals(mate.Clip, clip),
            "Kept: a Partner with kept edits the scene doesn't list comes back at your spot");
        var alone = SaveStateSteps.Kept(null, clip, none, Names)!;
        check(alone.Actors is [{ Preset: null, Name: "You" } only] && ReferenceEquals(only.Clip, clip) && alone.PlayheadSeconds == 0,
            "Kept: without a kept scene, you alone");
        check(KeptScene.Offers(both, null) && KeptScene.Offers(both, PartnerId) && !KeptScene.Offers(both, other) &&
              !KeptScene.Offers(added, null) && KeptScene.Offers(added, other) && !KeptScene.Offers(null, null),
            "Offers: until kept edits are answered, the actors they bring back keep none of this run's over them; the others do");

        var last = State(Self(null), Partner(null), new SaveStateActor(other, "Ring Partner", Vector3.One, 0, 3, null));
        var kept = SaveStateSteps.KeepScene(State(Self(null) with { Timeline = 9 }), last, id => id == PartnerId);
        check(kept.Actors.Length == 2 && kept.Actors[0].Timeline == 9 && kept.Actors[1] is { Offset.X: 1, Yaw: .5f, Timeline: 42 } carried &&
              carried.Preset == PartnerId && ReferenceEquals(SaveStateSteps.KeepScene(scene, null, _ => true), scene),
            "KeepScene: a Partner gone since (GPose ended, unload) stays where it was kept while its edits are unsaved; one without unsaved edits goes");
        var here = SaveStateSteps.KeepScene(State(Self(null), Partner(null) with { Offset = Vector3.UnitZ }), last, _ => true);
        check(here.Actors.Count(a => a.Preset == PartnerId) == 1 && here.Actors.Single(a => a.Preset == PartnerId).Offset == Vector3.UnitZ,
            "KeepScene: a Partner still there is kept where it is now");

        var without = SaveStateSteps.WithoutClips(State(Self(clip), Partner(clip)), [PartnerId]);
        check(without.Actors[0].Clip != null && without.Actors[1] is { Clip: null, Timeline: 42 } &&
              SaveStateSteps.WithoutClips(State(Self(clip), Partner(clip)), [null]).Actors[0].Clip == null,
            "WithoutClips: the actors named come back without their clip, the rest as they are");
    }

    private static void Placement(Action<bool, string> check)
    {
        static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-4f;
        var delta = new Vector3(1, .5f, -2);
        check(new[] { 0f, 1.2f, -2.9f }.All(yaw => Near(PartnerPlacement.ToWorld(PartnerPlacement.ToLocal(delta, yaw), yaw), delta)),
            "PlacementRoundTrip: an offset turned into your frame and back is the same");
        check(Near(PartnerPlacement.ToLocal(Vector3.UnitX, MathF.PI / 2), Vector3.UnitZ),
            "PlacementFollowsFacing: facing +X, a step along +X is a step forward");

        // Saved while a sitting clip holds your heels off, loaded before it does: you are drawn 0.12 higher at the load.
        var heels = new Vector3(0, .12f, 0);
        var partner = new Vector3(1, 0, 2);
        var saved = partner - PartnerPlacement.Grounded(Vector3.Zero, Vector3.Zero);
        check(Near(PartnerPlacement.Grounded(heels, heels) + saved, partner),
            "PlacementIgnoresHeels: a Partner saved beside you comes back at the same height while your heels lift you");
        check(Near(PartnerPlacement.Grounded(new Vector3(1, 2, 3), new Vector3(.4f, .5f, .6f)), new Vector3(1, 1.5f, 3)),
            "PlacementIgnoresHeels: only the draw offset's height comes off");
    }

    /// <summary>A clip whose source came from <paramref name="modDirectory"/> (null: the game's file) with <paramref name="hash"/>.</summary>
    private static TimelineAutosave Clip(string? modDirectory, string? modName, string hash, bool layer = false)
    {
        var source = BlenderMotionFixture.Source();
        var editor = new TimelineEditor(source.Document!);
        if (layer) editor.AddLayer(MotionLayerKind.Pose, 0, 10);
        var kept = TimelineAutosaver.Snapshot(source, editor.Document, []);
        var gamePath = kept.Capture.Clip.GamePath;
        return kept with
        {
            FileHash = hash,
            Capture = kept.Capture with { Sources = [new AnimationResource(gamePath, "dance.pap", hash, modDirectory, null, null, modName)] },
        };
    }

    private static SaveStateActor Self(TimelineAutosave? clip) => new(null, "You", Vector3.Zero, 0, 0, clip);
    private static SaveStateActor Partner(TimelineAutosave? clip) => new(PartnerId, "Stage Partner", new Vector3(1, 0, 2), .5f, 42, clip, 7);
    private static TimelineSaveState State(params SaveStateActor[] actors) =>
        new(TimelineSaveState.CurrentFormat, DateTime.UtcNow, 1.5f, [.. actors]);

    private static void FileRoundTrip(Action<bool, string> check, Action<Action, string> reject)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ie-savestate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "scene" + TimelineSaveStateFile.Extension);
            TimelineSaveStateFile.Write(path, State(Self(Clip("Ring Mod", "Ring Mod", "AA", layer: true)), Partner(null)));
            var read = TimelineSaveStateFile.Read(path);
            var partner = read.Actors.Single(a => a.Preset != null);
            var self = read.Actors.Single(a => a.Preset == null);
            check(read.Actors.Length == 2 && partner.Preset == PartnerId && partner.Offset == new Vector3(1, 0, 2) && partner.Yaw == .5f &&
                  partner.Timeline == 42 && partner.Clip == null && read.PlayheadSeconds == 1.5f, "RoundTrip: actors, placement and playhead");
            check(partner.Overlay == 7 && self.Overlay == 0, "RoundTrip: the emote played over the base");
            var older = Path.Combine(folder, "older" + TimelineSaveStateFile.Extension);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            foreach (var actor in json["Actors"]!.AsArray())
                actor!.AsObject().Remove("Overlay");
            File.WriteAllText(older, json.ToJsonString());
            check(!File.ReadAllText(older).Contains("Overlay") && TimelineSaveStateFile.Read(older).Actors.All(a => a.Overlay == 0),
                "RoundTrip: a file from before the emote over the base reads none");
            check(self.Clip is { FileHash: "AA" } clip && clip.Document.Motion.Length == 1, "RoundTrip: the clip and its unsaved layer");
            check(self.Clip is { Repair: null, RepairModel: null }, "RoundTrip: a clip on its own skeleton keeps no choice");
            var repaired = Path.Combine(folder, "repaired" + TimelineSaveStateFile.Extension);
            var source = BlenderMotionFixture.Source();
            var ivcs = new StandardSkeleton(SkeletonStandard.Ivcs, null!, "Skeleton Mod");
            TimelineSaveStateFile.Write(repaired, State(Self(TimelineAutosaver.Snapshot(source, source.Document!, [], new RaceRebuild("c0101", ivcs)))));
            check(TimelineSaveStateFile.Read(repaired).Actors.Single().Clip is { Repair: SkeletonStandard.Ivcs, RepairModel: "c0101" },
                "RoundTrip: the clip's skeleton choice (Repair onto IVCS)");
            MotionKeys(check, folder);

            void Rejects(string name, string text)
            {
                var file = Path.Combine(folder, name + TimelineSaveStateFile.Extension);
                File.WriteAllText(file, text);
                reject(() => TimelineSaveStateFile.Read(file), $"ReadRejectsForeignFiles: {name}");
            }
            Rejects("empty", "");
            Rejects("object", "{}");
            Rejects("autosave", JsonSerializer.Serialize(Clip(null, null, "AA"), new JsonSerializerOptions { IncludeFields = true }));
            Rejects("newer", File.ReadAllText(path).Replace("\"Format\":1", "\"Format\":2"));
            var noDocument = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            foreach (var actor in noDocument["Actors"]!.AsArray())
                if (actor!["Clip"] is System.Text.Json.Nodes.JsonObject withClip)
                    withClip["Document"] = null;
            File.WriteAllText(Path.Combine(folder, "nodoc" + TimelineSaveStateFile.Extension), noDocument.ToJsonString());
            reject(() => TimelineSaveStateFile.Read(Path.Combine(folder, "nodoc" + TimelineSaveStateFile.Extension)),
                "ReadRejectsForeignFiles: a clip without its document");
            check(File.ReadAllText(path).Contains("\"Format\":1"), "ReadRejectsForeignFiles: the format field the newer case edits");
            check(File.ReadAllText(path).Contains("\"Document\"") && !File.ReadAllText(path).Contains("\"Restored\""),
                "a save state stores each clip's document once");
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>A clip's Motion keys layer comes back from a save state with its detail, its key moves and its keys.</summary>
    private static void MotionKeys(Action<bool, string> check, string folder)
    {
        var source = BlenderMotionFixture.Source();
        var doc = MotionEdits.AddMotionKeys(source.Document!, out var key, out var error);
        var moves = ImmutableArray.Create(new MotionKeyMove(null, 10, 12, MotionKeyChange.Moved),
            new MotionKeyMove(MotionKeyMarkersFixture.B1, 15.5f, 16, MotionKeyChange.Added),
            new MotionKeyMove(MotionKeyMarkersFixture.B2, 20, 0, MotionKeyChange.Deleted),
            new MotionKeyMove(MotionKeyMarkersFixture.B1, 24, 25, MotionKeyChange.Pinned));
        var turn = new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .2f), Vector3.One);
        var layer = MotionEdits.Find(doc, key)! with
        {
            Timing = new MotionKeyTiming(MarkerDetail.More, moves),
            Keys = [new MotionKey(12, ImmutableDictionary<string, BoneTransform>.Empty.Add(MotionKeyMarkersFixture.B1, turn))],
        };
        MotionEvaluator.Validate(layer);
        var path = Path.Combine(folder, "keys" + TimelineSaveStateFile.Extension);
        TimelineSaveStateFile.Write(path, State(Self(TimelineAutosaver.Snapshot(source, MotionEdits.Replace(doc, layer), []))));
        var read = TimelineSaveStateFile.Read(path).Actors.Single().Clip!.Document;
        check(error == null && MotionEdits.MotionKeysLayer(read) is { } back && MotionEdits.Same(back, layer) &&
              back.Timing is { Detail: MarkerDetail.More } timing && timing.Moves.SequenceEqual(moves),
            "RoundTrip: the Motion keys layer keeps its detail, its key moves (pins too) and its keys");
    }

    private static async Task Checks(Action<bool, string> check)
    {
        var presets = new Func<Guid, PartnerPreset?>(id => id == PartnerId ? Stage : null);
        Func<Guid, string, Task<AnimationResource>> Same(TimelineAutosave clip) => (_, _) => Task.FromResult(clip.Capture.Sources[0]);
        Func<Guid, string, Task<AnimationResource>> Returns(string? modDirectory, string hash) =>
            (_, gamePath) => Task.FromResult(new AnimationResource(gamePath, "other.pap", hash, modDirectory));

        var ring = Clip("Ring Mod", "Ring Mod", "AA");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(ring)), presets, OwnCollection, Same(ring)) == null,
            "AllPresent: unchanged clips pass");

        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(null)), _ => null, OwnCollection, Same(ring)) ==
              "Partner preset Stage Partner is missing", "MissingPreset");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(null)), _ => null, OwnCollection, Returns(null, "BB")) ==
              "Partner preset Stage Partner is missing", "MissingPreset: wins over a mod problem");

        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring)), presets, OwnCollection, Returns("Other Mod", "BB")) ==
              "Missing mod: Ring Mod (You)", "ModMissing: another mod serves the path");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring)), presets, OwnCollection, Returns(null, "BB")) ==
              "Missing mod: Ring Mod (You)", "ModMissing: the game's file serves the path");
        check(await SaveStateCheck.FirstProblemAsync(State(Partner(ring)), presets, OwnCollection, Returns(null, "BB")) ==
              "Missing mod: Ring Mod (Stage Partner)", "ModMissing: names the Partner");

        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring)), presets, OwnCollection, Returns("Ring Mod", "BB")) ==
              "Ring Mod changed since this save", "ModChanged");

        var vanilla = Clip(null, null, "AA");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(vanilla)), presets, OwnCollection, Returns(null, "BB")) ==
              $"{vanilla.Capture.Clip.GamePath} changed since this save", "VanillaChanged");

        Func<Guid, string, Task<AnimationResource>> throws = (_, _) => throw new InvalidOperationException("read");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(null), Partner(null)), presets, OwnCollection, throws) == null,
            "NoClipNotChecked");

        var asked = new List<Guid>();
        Func<Guid, string, Task<AnimationResource>> records = (collection, _) => { asked.Add(collection); return Task.FromResult(ring.Capture.Sources[0]); };
        await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(ring)), presets, OwnCollection, records);
        var unlinked = Stage with { Collection = null };
        await SaveStateCheck.FirstProblemAsync(State(Partner(ring)), _ => unlinked, OwnCollection, records);
        check(asked.SequenceEqual([OwnCollection, StageCollection, ring.Capture.CollectionId]),
            "PartnerCollection: self reads its own collection, a Partner its preset's, an unlinked Partner the saved one");

        var folderOnly = Clip("Ring Mod Folder", null, "AA");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(folderOnly)), presets, OwnCollection, Returns(null, "BB")) ==
              "Missing mod: Ring Mod Folder (You)", "ModNameFallback");

        Func<Guid, string, Task<AnimationResource>> io = (_, _) => throw new IOException("gone");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring)), presets, OwnCollection, io) == "Missing mod: Ring Mod (You)",
            "ReadFailsAsMissing: a read that fails is a missing mod");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring)), presets, OwnCollection, throws) == "Could not check the save state",
            "ReadFailsAsMissing: any other failure");

        var gamePath = ring.Capture.Clip.GamePath;
        var two = ring with
        {
            Capture = ring.Capture with
            {
                Sources = [new AnimationResource(gamePath, "old.pap", "ZZ", "Old Mod", null, null, "Old Mod"), ring.Capture.Sources[0]],
            },
        };
        check(await SaveStateCheck.FirstProblemAsync(State(Self(two)), presets, OwnCollection, Returns("Ring Mod", "BB")) ==
              "Ring Mod changed since this save", "SourceByHash: the source whose hash is the clip's");

        // An expression: the clip's file is its TMB (ExpressionTimeline), and its face PAP is the capture's clip with FaceHash.
        var facePath = ring.Capture.Clip.GamePath;
        const string tmbPath = "chara/action/emote/smile_test.tmb";
        var expression = ring with
        {
            FileHash = "TT",
            FaceHash = "FF",
            Capture = ring.Capture with
            {
                ExpressionTimeline = new AnimationResource(tmbPath, "smile.tmb", "TT", "Smile Mod", null, null, "Smile Mod"),
                Sources = [new AnimationResource(facePath, "face.pap", "FF", "Face Mod", null, null, "Face Mod")],
            },
        };
        Func<Guid, string, Task<AnimationResource>> Files(string tmbHash, string faceHash) => (_, path) => Task.FromResult(path == tmbPath
            ? new AnimationResource(tmbPath, "smile.tmb", tmbHash, "Smile Mod")
            : new AnimationResource(path, "face.pap", faceHash, "Face Mod"));
        check(await SaveStateCheck.FirstProblemAsync(State(Self(expression)), presets, OwnCollection, Files("TT", "FF")) == null,
            "ExpressionClip: the TMB and the face file unchanged pass");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(expression)), presets, OwnCollection, Files("XX", "FF")) ==
              "Smile Mod changed since this save", "ExpressionClip: a changed TMB is refused");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(expression)), presets, OwnCollection, Files("TT", "XX")) ==
              "Face Mod changed since this save", "ExpressionClip: a changed face file is refused before anything changes");

        // A clip whose motion an import replaced needs no particular file under it.
        var imported = Replaced(ring);
        check(SaveStateCheck.MotionReplaced(imported) && !SaveStateCheck.MotionReplaced(ring), "MotionReplaced: a replacement, not a plain clip");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(imported), Partner(imported)), presets, OwnCollection, Returns(null, "BB")) == null &&
              await SaveStateCheck.FirstProblemAsync(State(Self(imported)), presets, OwnCollection, io) == null,
            "MotionReplaced: its mod gone or the file changed still loads");
        check(!SaveStateCheck.MotionReplaced(Replaced(expression)), "MotionReplaced: never an expression");

        var source = BlenderMotionFixture.Source();
        var other = TimelineAutosaver.Snapshot(source, source.Document!, []) with { FileHash = "ZZ" };
        check(!TimelineAutosaver.Fits(source, other) && !TimelineAutosaver.FitsSaveState(source, other) &&
              TimelineAutosaver.FitsSaveState(source, Replaced(other)) && !TimelineAutosaver.Fits(source, Replaced(other)),
            "FitsSaveState: a replaced motion comes back onto another file, only from a save state");
        check(TimelineAutosaver.SameFile(source, Replaced(TimelineAutosaver.Snapshot(source, source.Document!, []))) && !TimelineAutosaver.SameFile(source, Replaced(other)),
            "SameFile: by the file's hash, whatever motion replaced its own");

        // Penumbra resolves only through a collection some actor uses: the Partners a load spawns are checked after.
        asked.Clear();
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(ring)), presets, OwnCollection, records, a => a.Preset == null) == null &&
              asked.SequenceEqual([OwnCollection]), "ClipsPicked: only the picked actors' clips are read");
        check(await SaveStateCheck.FirstProblemAsync(State(Self(ring), Partner(null)), _ => null, OwnCollection, records, _ => false) ==
              "Partner preset Stage Partner is missing", "ClipsPicked: missing presets are still refused");

        // Kept edits leave out each actor whose clip changed, so every problem, not the first.
        Func<Guid, string, Task<AnimationResource>> partnerChanged = (collection, gamePath) =>
            Task.FromResult(collection == StageCollection ? new AnimationResource(gamePath, "other.pap", "BB", "Ring Mod") : ring.Capture.Sources[0]);
        var problems = await SaveStateCheck.ClipProblemsAsync(State(Self(ring), Partner(ring)), presets, OwnCollection, partnerChanged);
        check(problems is [{ Actor.Preset: var only, Problem: "Ring Mod changed since this save" }] && only == PartnerId,
            "ClipProblems: only the changed actor's clip");
        var all = await SaveStateCheck.ClipProblemsAsync(State(Self(ring), Partner(ring), Partner(imported)), presets, OwnCollection, Returns(null, "BB"));
        check(all.Count == 2 && all[0].Actor.Preset == null && all[1].Actor.Preset == PartnerId, "ClipProblems: every changed clip, a replaced motion never");
    }

    /// <summary>
    /// A replaced motion a save state brings back onto a file saved again since (another timeline length): it goes onto that file's own
    /// timeline, with the edit's motion, length and added events, so it saves.
    /// </summary>
    private static void OntoTimeline(Action<bool, string> check, Action<Action, string> reject)
    {
        var replacement = new MotionReplacement([], "FP", "RR", 360, "Blender Dance", "", null, ReplacementKind.Blender);
        static TimelineEvent Ev(string key, string magic, TimelineLane lane, int start, int duration, string? cloneOf = null) =>
            new(key, magic, lane, start, duration, true, "", TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty,
                CloneOf: cloneOf);

        // The file as it is now (saved at 360 frames) and an edit made on it when it was 70 frames long.
        var loaded = new TimelineDocument(360, 360, null,
            [Ev("t6", "C118", TimelineLane.Other, 0, 0), Ev("t7", "C009", TimelineLane.Motion, 0, 360), Ev("t8", "C010", TimelineLane.Expression, 100, 50)], 1)
            { HeaderLength = 360 };
        var kept = new TimelineDocument(360, 70, "emot/pack",
            [Ev("t6", "C118", TimelineLane.Other, 5, 0), Ev("t7", "C009", TimelineLane.Motion, 0, 360), Ev("n1", "C010", TimelineLane.Expression, 56, 20),
             Ev("n2", "C118", TimelineLane.Other, 10, 0, cloneOf: "t6"), Ev("n3", "C010", TimelineLane.Expression, 30, 10, cloneOf: "t9")], 4)
        {
            HeaderLength = 70, Replacement = replacement,
            SoundCuts = ImmutableDictionary<string, bool>.Empty.WithComparers(StringComparer.Ordinal).Add("n1", true).Add("t9", false),
        };
        var moved = TimelineEdits.OntoTimeline(kept, loaded, sameFile: false);
        check(moved is { SourceLength: 360, HeaderLength: 360, Length: 360, FacePack: "emot/pack", NextKey: 4 } && moved.Replacement == replacement &&
              moved.Events.Select(e => e.Key).SequenceEqual(["t6", "t7", "t8", "n1", "n2", "n3"]) && moved.Events[0].Start == 0 &&
              moved.Events[4].CloneOf == "t6" && moved.Events[5].CloneOf == null && moved.SoundCuts.Keys.SequenceEqual(["n1"]),
            "OntoTimeline: the file's own events and lengths, with the edit's motion, length and added events");

        var shorter = new TimelineDocument(70, 70, null,
            [Ev("t6", "C118", TimelineLane.Other, 0, 0), Ev("t7", "C009", TimelineLane.Motion, 0, 70), Ev("t8", "C010", TimelineLane.Expression, 35, 10)], 1)
            { HeaderLength = 70 };
        var onShorter = TimelineEdits.OntoTimeline(kept with { SourceLength = 360, HeaderLength = 360 }, shorter);
        check(onShorter is { SourceLength: 70, HeaderLength: 70, Length: 360 } && onShorter.Events[1].Duration == 360 &&
              onShorter.Events[2] is { Start: 180, Duration: 51 }, "OntoTimeline: the file's own events stretch to the edit's length");
        var onThis = kept with { SourceLength = 360, HeaderLength = 360 };
        var ownMotion = kept with { Replacement = null };
        check(ReferenceEquals(TimelineEdits.OntoTimeline(onThis, loaded), onThis) && ReferenceEquals(TimelineEdits.OntoTimeline(ownMotion, loaded, false), ownMotion) &&
              ReferenceEquals(TimelineEdits.OntoTimeline(kept, loaded, sameFile: true), kept),
            "OntoTimeline: an edit on this file, or without a replaced motion, stays as it is");

        // End to end: the save refuses the edit on the file saved since, and takes it once it is on that file's timeline.
        static byte[] Header(int length)
        {
            var file = TmbFile.Parse(CopyMotionFixture.Tmb("emote/j_pose01_loop"));
            file.SetLength(length);
            return file.ToArray(out _);
        }
        var now = Header(360);
        var edit = TimelineConvert.Read(TmbFile.Parse(Header(70)));
        edit = TimelineEdits.SetLength(edit, 360, true, edit) with { Replacement = replacement };
        reject(() => TimelineConvert.Apply(now, edit), "OntoTimeline: the edit as kept can't save onto the file saved since");
        var saved = TmbFile.Parse(TimelineConvert.Apply(now, TimelineEdits.OntoTimeline(edit, TimelineConvert.Read(TmbFile.Parse(now)))));
        check(saved.Length == 360, "OntoTimeline: moved onto the file's timeline, it saves");
        ResavedFile(check, reject);
    }

    /// <summary>
    /// A replaced motion a save state brings back onto its file saved again at the same lengths with other events of its own (which numbers
    /// every entry anew): the edit goes onto the file's own events as they are now, keeping the events it added, so the save takes it.
    /// </summary>
    private static void ResavedFile(Action<bool, string> check, Action<Action, string> reject)
    {
        var replacement = new MotionReplacement([], "FP", "RR", 100, "Dance", "Body", new BlenderMotionReport(4, 1, 0, false), ReplacementKind.Blender);
        var original = TmbFileFixture.Sample();
        var read = TimelineConvert.Read(TmbFile.Parse(original));
        byte[] Saved(params TimelineAddRequest[] adds) =>
            TimelineConvert.Apply(original, TimelineEdits.Add(read, [.. adds.SelectMany(add => TimelineTemplates.Create(add))], null, out _));
        // The file as the edit was made on it, with a sound at 20 and a face at 30, and as it is now, saved again at the same length with
        // that sound at 25, then an effect where the face was and a second sound.
        var then = TimelineConvert.Read(TmbFile.Parse(Saved(new(TimelineAddKind.Sound, 20, "sound/test/a.scd"), new(TimelineAddKind.Expression, 30, "cfxf_bow"))));
        var bytes = Saved(new(TimelineAddKind.Sound, 25, "sound/test/a.scd"), new(TimelineAddKind.Effect, 35, "vfx/test/eff/b.avfx"),
            new(TimelineAddKind.Sound, 60, "sound/test/c.scd"));
        var now = TimelineConvert.Read(TmbFile.Parse(bytes));
        var sound = then.Events.Single(ev => ev.Path == "sound/test/a.scd");
        var face = then.Events.Single(ev => ev.Path == "cfxf_bow");
        var locked = then.Events.First(ev => ev.Access == TimelineAccess.Locked);
        check(TimelineEdits.Find(now, face.Key)?.Magic != "C010" && now.Length == then.Length && now.HeaderLength == then.HeaderLength,
            "ResavedFile: the file saved again at the same lengths no longer has the face's key as a face");

        // The edit: the sound moved to 44, the locked event where an older file had it, a sound of its own at 70, the motion replaced.
        var changed = TimelineEdits.Add(TimelineEdits.Replace(then, sound with { Start = 44 }),
            TimelineTemplates.Create(new(TimelineAddKind.Sound, 70, "sound/test/d.scd")), null, out _);
        var edit = changed with
        {
            Events = [.. changed.Events.Select(ev => ev.Key == locked.Key ? ev with { Start = ev.Start + 7 } : ev)],
            Replacement = replacement,
        };
        reject(() => TimelineConvert.Apply(bytes, edit), "ResavedFile: the edit as kept can't save onto the file saved since");
        check(ReferenceEquals(TimelineEdits.OntoTimeline(edit, now, sameFile: true), edit) && ReferenceEquals(TimelineEdits.OntoTimeline(edit, now), edit),
            "ResavedFile: told it's the same file, or by its lengths alone, it stays as it is");

        var onto = TimelineEdits.FillFields(TimelineEdits.OntoTimeline(edit, now, sameFile: false), now, true);
        var own = onto.Events.Where(ev => ev.Key.StartsWith('t')).ToList();
        check(own.Count == now.Events.Length && now.Events.All(ev => TimelineEdits.Find(onto, ev.Key) is { } at && at.Magic == ev.Magic && at.Start == ev.Start) &&
              onto.Events.Count(ev => ev.Path == "sound/test/a.scd") == 1 && onto.Events.Count(ev => ev.Path == "sound/test/d.scd") == 1 &&
              onto.Events.All(ev => ev.Path != "cfxf_bow"),
            "ResavedFile: the file's own events as they are now, locked ones on the file's frames, nothing twice, and the edit's added sound");
        string outcome;
        try
        {
            var file = TimelineConvert.Read(TmbFile.Parse(TimelineConvert.Apply(bytes, onto)));
            outcome = file.Events.Any(ev => ev.Path == "sound/test/a.scd" && ev.Start == 25) && file.Events.Any(ev => ev.Path == "sound/test/d.scd" && ev.Start == 70) &&
                      file.Events.Any(ev => ev.Path == "sound/test/c.scd" && ev.Start == 60) && file.Events.Any(ev => ev.Path == "vfx/test/eff/b.avfx")
                ? "" : ": an event is missing from the saved file";
        }
        catch (Exception e)
        {
            outcome = $": {e.Message}";
        }
        check(outcome == "", $"ResavedFile: moved onto the file saved again, it saves{outcome}");
    }

    private static TimelineAutosave Replaced(TimelineAutosave clip) => clip with
    {
        Document = clip.Document with
        {
            Replacement = new InstantEdit.Services.Animations.Timeline.MotionReplacement([], "FP", "RR", 30, "Dance", "Body",
                new InstantEdit.Services.Animations.Motion.BlenderMotionReport(4, 1, 0, false), InstantEdit.Services.Animations.Timeline.ReplacementKind.Blender),
        },
    };
}
