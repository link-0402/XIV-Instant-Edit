using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Studio.Models;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Load as different race: which file another race plays for a clip, when it can't stand in, when the actor's file is read as saved, and that
/// its motion is rebuilt for the actor's race and saved under the actor's header, never its own.
/// </summary>
internal static class RaceLoadFixture
{
    private static readonly Guid Collection = Guid.NewGuid();

    private static string Path(int race, string name) => $"chara/human/c{race:D4}/animation/a0001/bt_common/{name}.pap";

    public static void Run(Action<bool, string> check)
    {
        Plans(check);
        Donors(check);
        SavedFiles(check);
        Saves(check);
    }

    private static void Plans(Action<bool, string> check)
    {
        // c0801 and c0201 each have their own emote_sp/sp04 (/dote), as in game; c0201 borrows c0801's clap.
        var table = new PapLoadTable(PapLoadTableFixture.Table(["bt_common"], [(0, "emote_sp/sp04"), (0, "emote/clap")],
            [new(801, 1, 0, []), new(201, 1, 0, [0]), new(101, 1, 0, [])],
            [new(201, 1, 0), new(801, 1, 0), new(201, 1, 0), new(201, 1, 0)]));
        var dote = Path(801, "emote_sp/sp04");
        check(RaceLoads.Plan(dote, "c0801", 201, false, false, table) == new RaceLoadPlan(Path(201, "emote_sp/sp04"), null),
            "a Miqo'te (Female) actor loading /dote as Midlander (Female) reads Midlander (Female)'s own file");
        check(RaceLoads.Plan(Path(801, "emote/clap"), "c0801", 201, false, false, table) == new RaceLoadPlan(null, RaceLoads.SameFile(201)),
            "a race that plays the actor's own file loads it as it is, with a note");
        check(RaceLoads.Plan(Path(801, "emote/clap"), "c0201", 101, false, false, table).DonorPath == Path(101, "emote/clap"),
            "the file an actor borrows is asked for again as the chosen race, through the load table");
        check(RaceLoads.Plan(dote, "c0801", 801, false, false, table) == default, "the actor's own race loads as it is, without a note");
        RaceLoadPlan[] refused =
        [
            RaceLoads.Plan(dote, "c0801", 201, true, false, table),
            RaceLoads.Plan(dote, null, 201, false, false, table),
            RaceLoads.Plan(dote, "c0801", 1101, false, false, table),
            RaceLoads.Plan("chara/human/c0801/animation/a0001/bt_2ax_emp/emote_sp/sp04.pap", "c0801", 201, false, false, table),
            RaceLoads.Plan(dote, "c0801", 201, false, true, table),
            RaceLoads.Plan(dote, "c0801", 201, false, false, null),
        ];
        check(refused.All(plan => plan.DonorPath == null && plan.Note != null) && refused.Select(plan => plan.Note).Distinct().Count() == refused.Length,
            "a face, an unknown actor race, a race across the Lalafell line, a weapon folder, a file holding other animations and no load table each load the actor's own file and say why");
        check(RaceLoads.Choices(801).Count() == RaceInfo.PlayableCodes.Count - 3 && !RaceLoads.Choices(801).Contains((ushort)801) &&
              !RaceLoads.Choices(801).Any(race => race is 1101 or 1201) && RaceLoads.Choices(1101).SequenceEqual([(ushort)1201]) &&
              RaceLoads.Choices(null).SequenceEqual(RaceInfo.PlayableCodes),
            "an actor can load as every other race on its side of the Lalafell line, as the game's load table lends");
    }

    private static void Donors(Action<bool, string> check)
    {
        AnimationPap Pap(ushort model, byte type = 0, int bindings = 1) => new(TimelineToolsFixture.Pap(model, type, bindings));
        check(RaceLoads.DonorEntry(Pap(201), "loop", 0) == 0, "the other race's entry of the clip's name and binding stands in");
        check(RaceLoads.DonorEntry(Pap(201), "other", 0) == null && RaceLoads.DonorEntry(Pap(201), "loop", 1) == null &&
              RaceLoads.DonorEntry(Pap(201, bindings: 2), "loop", 0) == null && RaceLoads.DonorEntry(Pap(201, type: 1), "loop", 0) == null &&
              RaceLoads.DonorEntry(Pap(9001), "loop", 0) == null,
            "a file without the clip, holding other animations, or naming no playable race can't stand in");
    }

    private static void SavedFiles(Action<bool, string> check)
    {
        var clip = new AnimationClip(Path(801, "emote_sp/sp04"), "loop", 0, 0, 42, AnimationSkeletonIndex.BaseSkeletonPath(801));
        AnimationEditJournal Journal(string? asRace, string after = "saved", string state = "Completed", bool startup = false, Guid? collection = null)
        {
            var capture = new AnimationCapture("a", 7, 1, collection ?? Collection, "Test", "Dote", clip, null, [clip.GamePath],
                [new AnimationResource(clip.GamePath, "dote.pap", "hash")], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(startup, 0, null) { AsRace = asRace });
            return new AnimationEditJournal
            {
                Id = request.Id, Request = request, State = state,
                Files = [new AnimationFileChange(clip.GamePath, "target.pap", "Mod", "root", "files/dote.pap", "before", after, "", "0.staged")],
            };
        }
        bool Saved(AnimationEditJournal[] recovery, string race = "c0201", string hash = "saved") =>
            RaceLoads.SavedAs(recovery, Collection, false, clip.GamePath, hash, race);
        check(Saved([Journal("c0201")]) && !Saved([Journal("c0201")], "c0101") && !Saved([Journal("c0201")], hash: "other"),
            "the actor's file a save wrote Midlander (Female)'s motion into is read as saved while that race is chosen");
        check(!Saved([Journal(null), Journal("c0201")]) && Saved([Journal("c0201"), Journal(null)]),
            "only the newest save that wrote the file counts");
        check(!Saved([Journal("c0201", state: "Undone")]) && !Saved([Journal("c0201", startup: true)]) && !Saved([Journal("c0201", collection: Guid.NewGuid())]),
            "an undone save, the other half and another collection's save don't count");

        // The race goes with the journal across a restart; one written before loads without.
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ie-race-load-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var done = Journal("c0201");
            new AnimationJournalStore(temp).Save(new AnimationEditJournal
            {
                Id = done.Id, Request = AnimationCommitService.RecoveryRequest(done.Request), State = "Completed", Files = done.Files,
            });
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.AsRace == "c0201", "a journal keeps the race its motion came from");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void Saves(Action<bool, string> check)
    {
        var donorSkeleton = AnimationSkeletonIndex.BaseSkeletonPath(201);
        var candidate = new SkeletonCandidate(new(SkeletonSourceKind.Game, new AnimationResource(donorSkeleton, donorSkeleton, "hash")),
            AnimationBonesFixture.Rigs.Game, 0, "");
        var actorVanilla = new StandardSkeleton(SkeletonStandard.Vanilla, AnimationBonesFixture.Rigs.Game, "c0801 game");
        // Matched as Midlander (Female), the race the file's header names, on a Miqo'te (Female) actor.
        var clip = new AnimationClip(Path(801, "emote_sp/sp04"), "loop", 0, 0, 42, AnimationSkeletonIndex.BaseSkeletonPath(801),
            Resolution: new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate, TrackBones: [1, 2],
                Standards: [new(SkeletonStandard.Vanilla, AnimationBonesFixture.Rigs.Game, "c0201 game")],
                ActorModel: "c0801", ActorStandards: [actorVanilla]));
        var doc = new TimelineDocument(30, 30, null, [], 1);
        var own = TimelineToolsFixture.Pap(801);
        var donor = TimelineToolsFixture.Pap(201);
        var source = TimelineToolsFixture.Source(clip, doc) with
        {
            Pap = own, BaseMotion = donor, BaseFingerprint = "donor", BaseHash = "donor-hash", FileModel = "c0201", FileMatched = true,
            LoadedAs = new("c0201", "c0801", Path(201, "emote_sp/sp04")),
        };
        var rebuild = AnimationBones.AutomaticRebuild(clip, source.FileModel, []);
        check(rebuild == new RaceRebuild("c0801", actorVanilla), "another race's motion is rebuilt for the actor's race once matched");

        var request = AnimationEditService.TimelineRequest(source with { Rebuild = rebuild }, doc, AnimationDestination.InPlace, "Mod");
        check(request is { RepairModel: "c0801", RepairTarget: SkeletonStandard.Vanilla, Timeline.AsRace: "c0201" } &&
              AnimationBakeRules.ConvertsRace(request, clip) && AnimationBakeRules.ChangesMotion(doc, request.RepairTarget),
            "its save bakes the motion converted for the actor's race, even with nothing else changed, and records the race it came from");
        // The bake reads the clip's match from the source (MotionClip), never from the capture, which keeps the actor's own.
        var ownCapture = source with { Rebuild = rebuild, Capture = source.Capture with { Clip = source.Capture.Clip with { Resolution = null } } };
        check(AnimationBakeRules.ConvertsRace(AnimationEditService.TimelineRequest(ownCapture, doc, AnimationDestination.InPlace, "Mod"), ownCapture.MotionClip),
            "the conversion follows the other race's match even when the actor's capture holds none");
        check(AnimationBakeRules.RepairedModel(request, clip, new AnimationPap(donor)) == 801,
            "the saved file's header names the actor's race, not the other race's, so the game doesn't convert it twice");
        check(RaceLoads.SaveProblem(source, null) == RaceLoads.NeedsRebuild && RaceLoads.SaveProblem(source, "c0101") == RaceLoads.NeedsRebuild &&
              RaceLoads.SaveProblem(source, "c0801") == null,
            "another race's motion saves only rebuilt for the actor's race");
        check(RaceLoads.SaveProblem(source with { LoadedAs = source.LoadedAs! with { DonorPath = null } }, null) == null &&
              RaceLoads.SaveProblem(source with { FileModel = "c0801" }, null) == null && RaceLoads.SaveProblem(source with { LoadedAs = null }, null) == null,
            "a file read as saved, a motion already built for the actor's race and the actor's own motion save as before");

        // Review fixes: a skeleton chosen on it stays on it, its kept edits remember the race, and only the rebuild is offered.
        var other = candidate with { Rank = 1, Rationale = "other" };
        var twoWays = clip with { Resolution = clip.Resolution! with { Candidates = [candidate, other], State = SkeletonResolutionState.Ambiguous, Selected = null } };
        check(RaceLoads.Chosen(twoWays, other) is { Resolution: { State: SkeletonResolutionState.Matched, Selected: var picked, ActorModel: "c0801" } } &&
              ReferenceEquals(picked, other),
            "a skeleton chosen on another race's motion matches it on the open clip, keeping the actor's race for its rebuild");
        string? Refused(Func<AnimationClip> choose)
        {
            try { choose(); return null; }
            catch (InvalidOperationException e) { return e.Message; }
        }
        check(Refused(() => RaceLoads.Chosen(clip with { Resolution = null }, candidate)) != null &&
              Refused(() => RaceLoads.Chosen(twoWays, candidate with { Rationale = "gone" })) != null &&
              Refused(() => RaceLoads.Chosen(twoWays with { Resolution = twoWays.Resolution! with { State = SkeletonResolutionState.Incompatible } }, other)) != null,
            "a choice the match no longer offers, or on an incompatible match, is refused as the listener refuses it");
        var kept = TimelineAutosaver.Snapshot(source, doc, [], rebuild);
        check(kept.AsRace == "c0201" && TimelineAutosaver.Snapshot(source with { LoadedAs = null }, doc, []).AsRace == null,
            "kept edits and save states remember the race their clip was loaded as");
        check(TimelineAutosaver.Fits(source, kept) && !TimelineAutosaver.Fits(source with { BaseMotion = null, BaseFingerprint = null, BaseHash = null }, kept),
            "they come back onto that race's motion, not onto the actor's own");
        check(RaceLoads.RestoredRace(null, kept.AsRace, true) == 201 && RaceLoads.RestoredRace(201, null, true) == null &&
              RaceLoads.RestoredRace(201, null, false) == 201 && RaceLoads.RestoredRace(null, "c0201", false) == null,
            "a body clip's kept edits read it as their race again, older ones as the actor's own; a face's leave the choice alone");
        var store = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ie-race-load-autosave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(store);
        try
        {
            new AnimationJournalStore(store).SaveAutosave(kept);
            var path = System.IO.Path.Combine(store, "AnimationEdits", AnimationJournalStore.AutosaveName(null));
            var roundTrip = new AnimationJournalStore(store).LoadAutosave();
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            json.Remove("AsRace");
            File.WriteAllText(path, json.ToJsonString());
            check(roundTrip?.AsRace == "c0201" && new AnimationJournalStore(store).LoadAutosave() is { AsRace: null },
                "the race goes with the kept edits file; one kept before it loads as the actor's own");
        }
        finally
        {
            try { Directory.Delete(store, true); } catch (IOException) { }
        }
        check(!RaceLoads.OffersOwnSkeleton(source) && RaceLoads.OffersOwnSkeleton(source with { LoadedAs = null }) &&
              RaceLoads.OffersOwnSkeleton(source with { LoadedAs = source.LoadedAs! with { DonorPath = null } }),
            "another race's motion offers only the rebuild for the actor's race, never Keep its own or a repair onto that race's skeleton");
        check(RaceLoads.NeedsPreview(source) && !RaceLoads.NeedsPreview(source with { LoadedAs = null }) &&
              !RaceLoads.NeedsPreview(source with { LoadedAs = source.LoadedAs! with { DonorPath = null } }),
            "another race's motion read from its file shows only through a preview; the actor's file, saved or its own, plays without one");

        check(AnimationEditService.KeepsBaseHeader(source, doc) && !AnimationEditService.KeepsBaseHeader(source with { LoadedAs = null }, doc) &&
              ReferenceEquals(AnimationBakeRules.BaseWithHeader(donor, own, AnimationEditService.KeepsBaseHeader(source, doc)), donor),
            "the other race's motion keeps its own header into the bake, which renames it for the rebuild");
        // The actor's file holds a startup the other race's file doesn't: the output takes the other race's entries.
        var withStartup = TimelineToolsFixture.Pap(801, bindings: 2);
        var output = new AnimationPap(donor).WithModel(801, 0);
        string? Refusal(byte[] against)
        {
            try { AnimationEditService.CheckTimelineOutput(against, output, 0, [], false, 801); return null; }
            catch (InvalidDataException e) { return e.Message; }
        }
        check(ReferenceEquals(AnimationEditService.OutputCheckedAgainst(source with { Pap = withStartup }, withStartup), donor) &&
              ReferenceEquals(AnimationEditService.OutputCheckedAgainst(source with { LoadedAs = null }, withStartup), withStartup) &&
              Refusal(withStartup) is { } mismatch && mismatch.Contains("entries") && Refusal(donor)?.Contains("entries") != true,
            "the save's output is checked against the other race's file it was built from, not the actor's");
    }
}
