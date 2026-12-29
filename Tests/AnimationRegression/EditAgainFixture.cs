using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Edit again: which saved edits can bring their bone layers back, the motion a save keeps for it, the
/// capture the clip opens with, that the file must still be the one the edit saved, and that journals keep
/// the kept motion's hash across a restart. Writing and reading the kept motion needs the game; it is
/// checked in game.
/// </summary>
internal static class EditAgainFixture
{
    private const string Pap = "chara/human/c0801/animation/a0001/bt_common/emote/dance.pap";
    private static readonly Guid Collection = Guid.NewGuid();

    public static void Run(Action<bool, string> check)
    {
        Rules(check);
        Captures(check);
        Files(check);
        Faces(check);
        Undos(check);
        Journals(check);
        BatchUndos(check);
        WindUpUndos(check);
        try { Props(check); }
        catch (Exception ex) { check(false, $"edit again props: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// A bending prop's own motion over a save: layers of a prop are kept, journaled and brought back as the character's are, while a
    /// prop that only starts from its saved motion (a reopened one, no layers) saves, reloads and reopens as a save does without it.
    /// </summary>
    private static void Props(Action<bool, string> check)
    {
        const ushort set = 1912;
        var capture = Capture("a", 7, Clip());
        var doc = PropMotionFixture.Doc(30, PropMotionFixture.Summon("n1"));
        var asSaved = PropMotions.SetBase(doc, set, PropBase.AsSaved);
        var layered = PropMotions.With(doc, set, new PropMotion(PropBase.AsSaved, [PropMotionFixture.Layer("m9")]));
        var follows = PropMotions.With(doc, set, new PropMotion(PropBase.Follows, [PropMotionFixture.Layer("m9")]));
        byte[] file = [1, 2, 3];
        PropBaseFile Held(string hash) => new([7], hash, ["n_root", "n_hara", "ring_a", "ring_b"], true);
        AnimationTimelineSource Source(TimelineDocument document, string hash, PropBaseFile? prop) =>
            new(capture, false, capture.Clip, new AnimationResource(Pap, "dance.pap", hash), file, 0, [], document, null)
            {
                PropBases = prop == null ? ImmutableDictionary<ushort, PropBaseFile>.Empty : ImmutableDictionary<ushort, PropBaseFile>.Empty.Add(set, prop),
            };
        AnimationBakeRequest Request(AnimationTimelineSource source, TimelineDocument document) =>
            AnimationEditService.TimelineRequest(source, document, AnimationDestination.InPlace, "");
        AnimationEditJournal Done(AnimationBakeRequest made, string? baseHash) => new()
        {
            Id = made.Id, Request = made with { Timeline = made.Timeline! with { MotionBaseHash = baseHash } }, State = "Completed",
            Files = [new AnimationFileChange(Pap, "target.pap", "Mod", "root", "files/dance.pap", "before", "after", "", "0.staged")],
        };

        // UntouchedAnimatedPropSavesAsToday
        var untouched = Source(asSaved, "file", Held("a"));
        check(!asSaved.PropsLayered && layered.PropsLayered && follows.PropsLayered && !doc.PropsLayered, "a prop is layered only once it has a layer, whatever its base");
        check(AnimationEditService.MotionBase(untouched, asSaved, file) == null && Request(untouched, asSaved).Timeline!.PropMotion == null &&
              !SaveFooter.CarriesOverSave(untouched, asSaved) && SaveFooter.HeldLayers("clip", asSaved) == null &&
              AnimationBakeRules.BakeInNote(asSaved with { ExcludedBones = ["j_kubi"] }, null) == null &&
              AnimationEditService.EditAgainProblem(Done(Request(untouched, asSaved), null)) != null,
            "a reopened animated prop nobody touched saves as today: no motion kept, nothing journaled or carried, no bake-in line, not reopenable");

        // A prop's layers are journaled and keep the motion from before them, as the character's do.
        var open = Source(layered, "file", Held("a"));
        var request = Request(open, layered);
        check(request.Timeline!.PropMotion is { } journaled && journaled[set] is { Base: PropBase.AsSaved, Layers: [{ Key: "m9" }] } &&
              request.Timeline.Motion.IsEmpty && AnimationEditService.MotionBase(open, layered, file) == file,
            "a save with only prop layers journals the prop's motion and keeps the clip's motion for Edit again");
        check(AnimationEditService.KeptPropBases(open, request.Timeline) is { Count: 1 } keptBases && keptBases[set].Hash == "a" &&
              AnimationEditService.KeptPropBases(Source(follows, "file", Held("a")), Request(open, follows).Timeline!).IsEmpty &&
              AnimationEditService.KeptPropBases(Source(layered, "file", null), request.Timeline).IsEmpty &&
              AnimationEditService.KeptPropBases(untouched, Request(untouched, asSaved).Timeline!).IsEmpty &&
              AnimationEditService.PropBaseName(set) == "prop-base-w1912.pap",
            "an As saved prop's saved motion goes with the journal; another base, a missing file or an edit without prop motion keeps none");
        check(AnimationEditService.EditAgainProblem(Done(request, "base")) == null &&
              AnimationEditService.EditAgainProblem(Done(request, null)) != null,
            "an edit with only prop layers can be opened again while it kept the motion");
        check(AnimationBakeRules.BakeInNote(layered with { ExcludedBones = ["j_kubi"] }, null) != null && AnimationBakeRules.BakeInNote(layered, null) == null,
            "bones left out bake a prop's layers in too, and the footer says so");

        // The journal keeps the prop's motion across a restart; one written before loads without.
        var temp = Path.Combine(Path.GetTempPath(), "ie-prop-motion-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var done = Done(request, "base");
            done.Request = done.Request with { Timeline = done.Request.Timeline! with { PropBaseHashes = ImmutableDictionary<ushort, string>.Empty.Add(set, "a") } };
            new AnimationJournalStore(temp).Save(new AnimationEditJournal
            {
                Id = done.Id, Request = AnimationCommitService.RecoveryRequest(done.Request), State = "Completed", Files = done.Files,
            });
            var reloaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!;
            check(reloaded.PropMotion is { } back && back[set] is { Base: PropBase.AsSaved, Layers: [{ Key: "m9" }] } &&
                  reloaded.PropBaseHashes is { } hashes && hashes[set] == "a",
                "a journal keeps a prop's motion and the hash of what it was baked onto across a restart");
            var path = Path.Combine(temp, "AnimationEdits", done.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            json["Request"]!["Timeline"]!.AsObject().Remove("PropMotion");
            json["Request"]!["Timeline"]!.AsObject().Remove("PropBaseHashes");
            File.WriteAllText(path, json.ToJsonString());
            var legacy = new AnimationJournalStore(temp).Load().Single().Request.Timeline!;
            check(legacy.PropMotion == null && legacy.PropBaseHashes == null, "a journal written before prop motion loads with none");

            // Kept edits name the saved prop motion they start from, and come back only onto the same one.
            var kept = TimelineAutosaver.Snapshot(open, layered, []);
            new AnimationJournalStore(temp).SaveAutosave(kept);
            check(kept.PropBaseHashes is { Count: 1 } named && named[set] == "a" &&
                  new AnimationJournalStore(temp).LoadAutosave()!.PropBaseHashes is { } read && read[set] == "a",
                "kept edits name the saved motion an As saved prop starts from, and keep it on disk");
            check(TimelineAutosaver.Fits(open, kept) && !TimelineAutosaver.Fits(Source(layered, "file", Held("b")), kept) &&
                  !TimelineAutosaver.Fits(Source(layered, "file", null), kept) && TimelineAutosaver.Fits(Source(layered, "file", Held("b")), kept with { PropBaseHashes = null }),
                "kept edits of an As saved prop come back only onto the same saved motion; older kept edits name none and fit");
            var keptFollows = TimelineAutosaver.Snapshot(Source(follows, "file", Held("a")), follows, []);
            check(keptFollows.PropBaseHashes == null && TimelineAutosaver.Fits(Source(follows, "file", Held("b")), keptFollows),
                "a prop on another base doesn't tie its kept edits to the saved motion");
        }
        finally { Directory.Delete(temp, true); }

        // Edit again: an edit with prop motion puts it back on the motion kept from before it; one without leaves the props as read.
        var saved = Source(asSaved, "saved", Held("b"));
        var withHashes = request.Timeline with { MotionBaseHash = "base" };
        var again = AnimationEditService.WithSavedEdit(saved, withHashes, [4], "print", ImmutableDictionary<ushort, PropBaseFile>.Empty.Add(set, Held("a")));
        check(again.Document!.PropMotion[set] is { Base: PropBase.AsSaved, Layers: [{ Key: "m9" }] } && again.PropBases[set].Hash == "a" && again.BaseMotion is [4],
            "edited again, a prop's layers apply to its saved motion from before the edit");
        check(AnimationEditService.WithSavedEdit(saved, withHashes, [4], "print").PropBases.IsEmpty &&
              AnimationEditService.WithSavedEdit(saved, Request(open, follows).Timeline!, [4], "print") is { PropBases.IsEmpty: true } followed &&
              followed.Document!.PropMotion[set] is { Base: PropBase.Follows, Layers: [{ Key: "m9" }] },
            "the file an edit wrote, with the layers baked in, is never the base its layers come back on");
        var bodyEdit = new AnimationTimelineEdit(false, 0, null, [Layer()], "base");
        var bodyAgain = AnimationEditService.WithSavedEdit(saved, bodyEdit, [4], "print");
        check(bodyAgain.Document!.PropMotion[set] is { Base: PropBase.AsSaved, Layers.IsEmpty: true } && bodyAgain.PropBases[set].Hash == "b" &&
              bodyAgain.Document.Motion.Length == 1,
            "an edit of the character alone, opened again, keeps a reopened prop on its saved motion");
        check(AnimationEditService.WithSavedEdit(Source(doc with { Events = [] }, "saved", Held("b")), withHashes, [4], "print").Document!.PropMotion.IsEmpty,
            "a prop that is gone from the file takes no motion back");
        var keptBody = TimelineAutosaver.Snapshot(bodyAgain, bodyAgain.Document, []);
        check(keptBody.PropBaseHashes is { } bodyHashes && bodyHashes[set] == "b" &&
              TimelineAutosaver.Fits(AnimationEditService.WithSavedEdit(saved, bodyEdit, [4], "print"), keptBody),
            "kept edits after a save of the character's layers still fit an untouched animated prop's file after a restart");

        // KeptEditsAfterPropOnlySave: a save of prop layers alone leaves the clip's own file as it was, so the mod's prop file says
        // which saved state it is in. The kept motion stays while that file is another than the kept one, so kept edits find the save
        // again after a restart, and goes once the mod is back at the kept state (the save undone).
        var keptMotion = SaveFooter.KeptMotion(open);
        var keptProps = SaveFooter.KeptProps(open, layered)!;
        ImmutableDictionary<ushort, string> Hashes(string hash) => ImmutableDictionary<ushort, string>.Empty.Add(set, hash);
        AnimationTimelineSource Read(string clipHash, string propHash) => Source(asSaved, clipHash, Held(propHash)) with { PropFileHashes = Hashes(propHash) };
        check(SaveFooter.WithKeptMotion(Read("file", "b"), keptMotion, keptProps) is { BaseHash: "file", BaseMotion: not null } &&
              SaveFooter.WithKeptMotion(Read("file", "a"), keptMotion, keptProps).BaseMotion == null &&
              SaveFooter.WithKeptMotion(Read("file", "b"), keptMotion).BaseMotion == null &&
              SaveFooter.WithKeptMotion(Read("file", "b"), keptMotion, ImmutableDictionary<ushort, PropBaseFile>.Empty).BaseMotion != null &&
              SaveFooter.WithKeptMotion(Read("after", "a"), keptMotion, keptProps).BaseMotion != null,
            "after a save of prop layers alone the kept motion stays, and goes once the mod's prop file is the kept one again");
        var wrote = Done(request, "base");
        wrote.Request = wrote.Request with { Timeline = wrote.Request.Timeline! with { PropFileHashes = Hashes("b") } };
        check(AnimationEditService.EditAgainFileProblem(wrote, Read("after", "b")) == null &&
              AnimationEditService.EditAgainFileProblem(wrote, Read("after", "c")) != null &&
              AnimationEditService.EditAgainFileProblem(wrote, Source(asSaved, "after", null)) != null &&
              AnimationEditService.EditAgainFileProblem(Done(request, "base"), Read("after", "c")) == null,
            "an edit of prop layers is still the saved one only while the mod's prop file is the one it wrote");

        // Over a save and an undo: the footer carries a prop's motion with the layers, and leaves untouched props as the file reads.
        var carry = SaveFooter.Carry("clip", layered, false);
        check(SaveFooter.CarriesOverSave(open, layered) && SaveFooter.HeldLayers("clip", layered) is { Props: not null, Motion.IsEmpty: true, Unsaved: false } &&
              carry.Props != null && SaveFooter.WithCarried(asSaved, carry) is { } carried &&
              carried.PropMotion[set] is { Base: PropBase.AsSaved, Layers: [{ Key: "m9" }] } && carried.Motion.IsEmpty,
            "a save with only prop layers carries them onto the clip read back, though the character has none");
        var bodyLayers = asSaved with { Motion = [Layer()], NextMotionKey = 4 };
        check(SaveFooter.Carry("clip", bodyLayers, false).Props == null &&
              SaveFooter.WithCarried(PropMotions.SetBase(doc, set, PropBase.Still), SaveFooter.Carry("clip", bodyLayers, false)) is { } stood &&
              stood.PropMotion[set].Base == PropBase.Still && stood.Motion.Length == 1 && stood.NextMotionKey == 4,
            "the character's layers carried alone leave each prop on the base the file read back gives it");
        check(SaveFooter.WithCarried(asSaved, SaveFooter.Carry("clip", asSaved, false)) == null, "nothing carried puts nothing back");
        check(SaveFooter.KeptProps(open, layered) is { } propsKept && propsKept[set].Hash == "a" && SaveFooter.KeptProps(open, asSaved) == null &&
              SaveFooter.KeptProps(open, bodyLayers) == null && !SaveFooter.CarriesOverSave(open, asSaved),
            "a save keeps the props' saved motion only while a prop has layers, and one after the layers are gone lets go of it");
        check(SaveFooter.WithCarried(doc with { Events = [] }, carry) is { PropMotion.IsEmpty: true }, "carried prop motion doesn't land on a clip without the prop");
        var cut = layered with { Cuts = new MotionCuts(30, [new(0, 20)], []), Length = 20 };
        check(SaveFooter.DropsLayers(cut, null) && !SaveFooter.DropsLayers(layered, null) && SaveFooter.DropsLayers(layered, SkeletonStandard.Ivcs),
            "a cut or a repair bakes a prop's layers in, as the character's: they aren't carried");
        var bakedIn = Request(open, layered) with { ExcludedBones = ["j_kubi"] };
        check(SaveFooter.BakedBack("clip", bakedIn, 5) is { Unsaved: true, Motion.IsEmpty: true, NextKey: 5, Props: { } broughtBack } && broughtBack[set].Layers.Length == 1 &&
              SaveFooter.BakedBack("clip", Request(untouched, bodyLayers) with { ExcludedBones = ["j_kubi"] }, 5) is { Props: null, Motion.Length: 1 } &&
              SaveFooter.BakedBack("clip", Request(open, layered), 5) == null &&
              AnimationBakeRules.PropsBackAfterUndo(Request(open, cut) with { ExcludedBones = ["j_kubi"] }) == null,
            "undoing a save that baked a prop's layers in brings them back from its journal; one without prop motion leaves the props as read");
    }

    /// <summary>
    /// A batch's undo reads again every workspace showing a clip one of its saves wrote, each with its own actor's save: two actors in one
    /// collection on one clip take back their own layers; a workspace with no save of its own takes the newest that wrote its clip.
    /// </summary>
    private static void BatchUndos(Action<bool, string> check)
    {
        var doc = new TimelineDocument(30, 30, null, [], 1);
        AnimationTimelineSource Showing(AnimationCapture capture) =>
            new(capture, false, capture.Clip, new AnimationResource(capture.Clip.GamePath, "dance.pap", "file"), [1], 0, [], doc, null);
        var you = Capture("you", 7, Clip(), index: 201);
        var partner = Capture("partner", 7, Clip(), index: 202);
        var yourSave = Journal(you);
        var partnersSave = Journal(partner);
        AnimationEditJournal[] newestFirst = [partnersSave, yourSave];
        check(RecentEditsPage.BatchJournalFor(newestFirst, Showing(you)) == yourSave && RecentEditsPage.BatchJournalFor(newestFirst, Showing(partner)) == partnersSave,
            "two actors in one collection on one clip each read back their own save of the batch");
        check(RecentEditsPage.BatchJournalFor(newestFirst, Showing(Capture("duo", 9, Clip(), index: 203))) == partnersSave,
            "a workspace with no save of its own in the batch takes the newest save that wrote its clip");
        var sit = Journal(Capture("you", 7, Clip(path: "chara/human/c0801/animation/a0001/bt_common/emote/sit.pap"), index: 201));
        check(RecentEditsPage.BatchJournalFor([sit, partnersSave], Showing(you)) == partnersSave,
            "its own actor's save of another clip doesn't count for the clip it shows");
        check(RecentEditsPage.BatchJournalFor(newestFirst, Showing(Capture("away", 7, Clip(), collection: Guid.NewGuid(), index: 201))) == null,
            "a clip in another collection isn't one the batch wrote");

        // Layers come back only with the footer's own save: one found by actor or as the newest may hold another actor's layers.
        check(RecentEditsPage.BatchUndoFor(newestFirst, Showing(you), yourSave.Id) == (yourSave, true) &&
              RecentEditsPage.BatchUndoFor(newestFirst, Showing(partner), partnersSave.Id) == (partnersSave, true),
            "a workspace whose own save is in the batch reads it back with its layers");
        check(RecentEditsPage.BatchUndoFor(newestFirst, Showing(you), null) == (yourSave, false) &&
              RecentEditsPage.BatchUndoFor(newestFirst, Showing(you), Guid.NewGuid()) == (yourSave, false),
            "a save found by its actor but not the footer's own is read back without layers");
        check(RecentEditsPage.BatchUndoFor(newestFirst, Showing(Capture("duo", 9, Clip(), index: 203)), null) == (partnersSave, false),
            "a workspace with no save of its own takes the newest without layers");
        check(RecentEditsPage.BatchUndoFor([sit, partnersSave], Showing(you), sit.Id) == (partnersSave, false),
            "its own save of another clip carries nothing onto the clip it shows");
        check(RecentEditsPage.BatchUndoFor(newestFirst, Showing(Capture("away", 7, Clip(), collection: Guid.NewGuid(), index: 201)), yourSave.Id) == null,
            "nothing for a clip no save of the batch wrote");
    }

    /// <summary>Undo last save takes back a wind-up made since the window's own save, for the loop it was made for and the startup it wrote.</summary>
    private static void WindUpUndos(Action<bool, string> check)
    {
        const string startupPath = "chara/human/c0801/animation/a0001/bt_common/emote/dance_start.pap";
        var doc = new TimelineDocument(30, 30, null, [], 1);
        var capture = Capture("you", 7, Clip(), Clip("start", path: startupPath));
        AnimationTimelineSource Showing(AnimationClip clip, AnimationCapture? of = null) =>
            new(of ?? capture, clip.GamePath == startupPath, clip, new AnimationResource(clip.GamePath, "dance.pap", "file"), [1], 0, [], doc, null);
        var older = Journal(capture, startup: true);
        var windUp = Journal(capture, startup: true);
        var save = Journal(capture);
        var start = DateTime.UtcNow;
        older.WindUp = windUp.WindUp = true;
        (older.CreatedUtc, windUp.CreatedUtc, save.CreatedUtc) = (start, start.AddMinutes(2), start.AddMinutes(1));
        AnimationEditJournal? Found(AnimationTimelineSource open, DateTime? last) =>
            RecentEditsPage.WindUpToUndo([older, windUp, save], open, last);
        check(Found(Showing(capture.Clip), null) == windUp && Found(Showing(capture.Startup!), null) == windUp,
            "Undo last save finds the newest wind-up from its loop and from its startup");
        check(Found(Showing(capture.Clip), save.CreatedUtc) == windUp && Found(Showing(capture.Clip), windUp.CreatedUtc.AddMinutes(1)) == null,
            "a wind-up goes before an older save of the window, never before a newer one");
        check(Found(Showing(Clip(path: "chara/human/c0801/animation/a0001/bt_common/emote/sit.pap")), null) == null &&
              Found(Showing(capture.Clip, Capture("away", 7, Clip(), collection: Guid.NewGuid())), null) == null,
            "a wind-up of another clip or collection isn't this clip's");
        windUp.State = "Undone";
        check(Found(Showing(capture.Clip), null) == null && Found(Showing(capture.Startup!), null) == older,
            "an undone wind-up leaves the save before it as the last: another save of the loop, the older wind-up for the startup");
    }

    internal static AnimationClip Clip(string name = "loop", int binding = 0, string path = Pap) =>
        new(path, name, binding, 0, 42, "chara/test.sklb");

    internal static AnimationCapture Capture(string id, ulong actor, AnimationClip clip, AnimationClip? startup = null, Guid? collection = null,
        AnimationResource? expression = null, ushort index = 0) =>
        new(id, actor, 1, collection ?? Collection, "Test", "Dance", clip, startup, [clip.GamePath],
            [new AnimationResource(clip.GamePath, "dance.pap", "hash")],
            DateTime.UtcNow, true, ExpressionTimeline: expression, ActorIndex: index);

    internal static MotionLayer Layer(bool enabled = true) => new("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1,
        PoseComponents.All, MotionInterpolation.Smooth, ["j_kubi"],
        [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kubi",
            new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .5f), Vector3.One)))], enabled);

    private static AnimationEditJournal Journal(AnimationCapture capture, bool startup = false, string state = "Completed",
        float? seconds = null, string? baseHash = "base", bool layers = true, AnimationOperation operation = AnimationOperation.EditTimeline,
        string afterHash = "after", MotionCuts? cuts = null, ImmutableArray<string> excluded = default)
    {
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false,
            operation,
            ExcludedBones: excluded.IsDefault ? [] : excluded,
            Timeline: operation == AnimationOperation.EditTimeline
                ? new AnimationTimelineEdit(startup, 0, seconds, layers ? [Layer()] : [], baseHash, cuts)
                : null);
        var clip = startup ? capture.Startup! : capture.Clip;
        return new AnimationEditJournal
        {
            Id = request.Id,
            Request = request,
            State = state,
            Files = [new AnimationFileChange(clip.GamePath, "target.pap", "Mod", "root", "files/dance.pap", "before", afterHash, "", "0.staged")],
        };
    }

    private static void Rules(Action<bool, string> check)
    {
        var capture = Capture("a", 7, Clip());
        check(AnimationEditService.EditAgainProblem(Journal(capture)) == null,
            "a finished timeline edit with bone layers and the motion from before it can be edited again");
        check(AnimationEditService.EditAgainProblem(Journal(capture, layers: false)) != null &&
              AnimationEditService.EditAgainProblem(Journal(capture, operation: AnimationOperation.BakeOffsets)) != null,
            "a timeline edit without bone layers can't, nor a LivePose bake");
        check(AnimationEditService.EditAgainProblem(Journal(capture, seconds: 2)) == null,
            "an edit that changed the length can too: the motion from before it was kept");
        var cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]);
        check(AnimationEditService.EditAgainProblem(Journal(capture, seconds: 80 / 30f, layers: false, cuts: cuts)) == null &&
              AnimationEditService.EditAgainProblem(Journal(capture, seconds: 80 / 30f, layers: false, cuts: cuts, baseHash: null)) != null &&
              AnimationEditService.EditAgainProblem(Journal(capture, layers: false)) != null &&
              AnimationEditService.EditAgainProblem(Journal(capture, excluded: ["j_kubi"])) != null,
            "cuts open again without layers, as long as the motion from before them was kept");
        // 286/287: a borrowed clip rebuilt for the character's race keeps the motion from before, rebuilt for that race.
        AnimationEditJournal Rebuilt(string? model, string? baseHash = "base")
        {
            var journal = Journal(capture, layers: false, seconds: 80 / 30f, cuts: cuts, baseHash: baseHash);
            journal.Request = journal.Request with { RepairTarget = SkeletonStandard.Vanilla, RepairModel = model };
            return journal;
        }
        check(AnimationEditService.EditAgainProblem(Rebuilt("c0801")) == null &&
              AnimationEditService.EditAgainProblem(Rebuilt(null)) != null &&
              AnimationEditService.EditAgainProblem(Rebuilt("c0801", null)) != null,
            "a rebuild for another race opens again on its rebuilt motion; a repair onto the clip's own race still can't");
        var rebuildRequest = Rebuilt("c0801").Request;
        var plainDocument = new TimelineDocument(100, 100, null, [], 1);
        var cutDocument = plainDocument with { Length = 80, Cuts = cuts };
        check(AnimationBakeRules.RebuildKeepsEdits(rebuildRequest, cutDocument) &&
              !AnimationBakeRules.RebuildKeepsEdits(rebuildRequest with { RepairModel = null }, cutDocument) &&
              !AnimationBakeRules.RebuildKeepsEdits(rebuildRequest with { ExcludedBones = ["j_kubi"] }, cutDocument) &&
              !AnimationBakeRules.RebuildKeepsEdits(rebuildRequest, plainDocument),
            "only a rebuild with its edits and no bones left out keeps the motion from before it");
        check(AnimationEditService.EditAgainProblem(Journal(capture, baseHash: null)) != null,
            "nor one that kept no motion from before it, as edits saved before Edit again");
        check(AnimationEditService.EditAgainProblem(Journal(capture, state: "Undone")) != null &&
              AnimationEditService.EditAgainProblem(Journal(capture, state: "FilesUndone")) != null &&
              AnimationEditService.EditAgainProblem(Journal(capture, state: "RecoveryRequired")) != null,
            "nor an edit that was undone, not saved (refused or rolled back) or did not finish");
        // 141: a new mod whose folder couldn't be made rolls back to "Not saved"; its Undo has no files to put back.
        AnimationEditJournal NewMod(string state, bool hashes = false)
        {
            var journal = Journal(capture, state: state);
            return new AnimationEditJournal
            {
                Id = journal.Id, Request = journal.Request with { Destination = AnimationDestination.NewMod }, State = state, Files = journal.Files,
                ModFileHashes = hashes ? new Dictionary<string, string> { ["meta.json"] = "hash" } : [],
            };
        }
        check(AnimationCommitService.NoFilesLeft(NewMod("FilesUndone"), false) && AnimationCommitService.NoFilesLeft(NewMod("FilesUndone"), true) &&
              AnimationCommitService.NoFilesLeft(Journal(capture, state: "FilesUndone"), false),
            "an Undo of a \"Not saved\" row puts no files back: its files were never written or are back already");
        check(AnimationCommitService.NoFilesLeft(NewMod("RecoveryRequired"), false) && AnimationCommitService.NoFilesLeft(NewMod("Committing"), false) &&
              !AnimationCommitService.NoFilesLeft(NewMod("RecoveryRequired"), true),
            "a new mod whose commit stopped before its metadata, with no folder, was never made");
        check(!AnimationCommitService.NoFilesLeft(NewMod("Completed", true), false) && !AnimationCommitService.NoFilesLeft(NewMod("Activated", true), false) &&
              !AnimationCommitService.NoFilesLeft(NewMod("RecoveryRequired", true), false) && !AnimationCommitService.NoFilesLeft(Journal(capture), false),
            "a finished new mod whose folder is gone was moved, and its Undo is still refused (143)");

        var doc = new TimelineDocument(30, 30, null, [], 1);
        var layered = doc with { Motion = [Layer()] };
        byte[] file = [1, 2, 3];
        var source = new AnimationTimelineSource(capture, false, capture.Clip, new AnimationResource(Pap, "dance.pap", "file"), file, 0, [], doc, null);
        check(AnimationEditService.MotionBase(source, layered, file) == file &&
              AnimationEditService.MotionBase(source with { BaseMotion = [9] }, layered, file) is [9],
            "a save with bone layers keeps the motion they apply to: the file as it is, or the base the window keeps");
        // An All races save's copies are its files too: its undo reads again a workspace showing one; an added sound is not one.
        const string copyPath = "chara/human/c1401/animation/a0001/bt_common/emote/dance.pap";
        var allRaces = Journal(capture);
        var edited = allRaces.Files[0];
        allRaces = new AnimationEditJournal
        {
            Id = allRaces.Id, Request = allRaces.Request, State = allRaces.State,
            Files = [edited, edited with { GamePath = copyPath, AddedFor = Pap, RaceCopy = true }, edited with { GamePath = "sound/test/added.scd", AddedFor = Pap }],
        };
        AnimationTimelineSource Showing(string path) => source with { Resource = new AnimationResource(path, "dance.pap", "file") };
        check(RecentEditsPage.EditsFile(allRaces, source) && RecentEditsPage.EditsFile(allRaces, Showing(copyPath)) &&
              !RecentEditsPage.EditsFile(allRaces, Showing("sound/test/added.scd")) && !RecentEditsPage.EditsFile(Journal(capture), Showing(copyPath)),
            "an All races save's undo counts the clip it edited and every race copy, not an added sound");
        // Undo waits for a save in a workspace showing the clip, not for one only past its clip's end in the play group.
        TimelineSession Open(TimelineEditor? editor = null, bool saving = false)
        {
            var shown = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!) { Source = source, Editor = editor ?? new TimelineEditor(doc) };
            shown.KeepReadOnlyWhile(() => saving);
            return shown;
        }
        var own = Open();
        var pastEnd = Open(new TimelineEditor(doc) { GroupFrame = 25 });
        var dirtyPartner = Open(new TimelineEditor(doc));
        dirtyPartner.Editor!.Commit(layered);
        var partner = Guid.NewGuid();
        string? Name(Guid? preset) => preset == partner ? "Partner One" : null;
        check(pastEnd.ReadOnly && !pastEnd.Busy && RecentEditsPage.UndoBlock(allRaces, [(own, null), (pastEnd, partner)], own, Name) == null,
            "undo isn't held by a workspace only past its clip's end in the play group");
        check(RecentEditsPage.UndoBlock(allRaces, [(own, null), (Open(saving: true), partner)], own, Name) != null &&
              RecentEditsPage.UndoBlock(allRaces, [(dirtyPartner, partner)], own, Name) != null &&
              RecentEditsPage.UndoBlock(Journal(capture, state: "Undone"), [], own, Name) != null,
            "undo waits for a save running and for unsaved changes, and isn't offered twice");
        check(AnimationEditService.MotionBase(source, doc, file) == null &&
              AnimationEditService.MotionBase(source, doc with { Motion = [Layer(false)] }, file) == null &&
              AnimationEditService.MotionBase(source with { EntryIndex = -1 }, layered, file) == null &&
              AnimationEditService.MotionBase(source, layered with { ExcludedBones = ["j_kubi"] }, file) == null,
            "a save without working layers, of an expression's timeline, or leaving out bones keeps none");
        check(AnimationEditService.MotionBase(source, doc with { Length = 40 }, file) == file &&
              AnimationEditService.MotionBase(source, doc with { Cuts = new MotionCuts(30, [new(0, 20)], []), Length = 20 }, file) == file,
            "a save with a new length or cuts keeps the motion from before them");
        check(AnimationEditService.SavedCuts(doc with { Length = 40 }) is { Source: 30, Whole: true } && AnimationEditService.SavedCuts(doc) == null,
            "a stretch records the length of the motion it stretched");
    }

    private static void Captures(Action<bool, string> check)
    {
        var clip = Clip();
        var journal = Journal(Capture("saved", 7, clip, index: 201));
        check(AnimationEditService.EditAgainCapture(journal, [], 201) is { Id: "saved", ActorIndex: 201 },
            "with nothing heard since, the clip opens with the capture the edit was made from");
        check(AnimationEditService.EditAgainCapture(journal, [Capture("other", 8, clip, index: 201)], 201).Id == "other",
            "a newer capture of the clip in the same collection on the same actor is used, another character's too");
        check(AnimationEditService.EditAgainCapture(journal, [Capture("other", 8, clip, index: 201), Capture("mine", 7, clip, index: 201)], 201).Id == "mine",
            "the same character's capture comes first");
        check(AnimationEditService.EditAgainCapture(journal, [Capture("partnerOne", 9, clip, index: 202), Capture("mine", 7, clip, index: 201)], 202).Id == "partnerOne",
            "a partner's workspace opens the clip on the partner's own capture");
        check(AnimationEditService.EditAgainCapture(journal, [Capture("partnerOne", 9, clip, index: 202), Capture("mine", 7, clip, index: 201)], 203)
                is { Id: "saved", ActorIndex: 203 },
            "with no capture on the workspace's actor, the saved capture is pointed at it, never another actor's");
        var smile = new AnimationResource("chara/action/facial/pose/smile.tmb", "smile.tmb", "x");
        check(AnimationEditService.EditAgainCapture(journal,
            [
                Capture("away", 7, clip, collection: Guid.NewGuid(), index: 201), Capture("entry", 7, Clip(binding: 1), index: 201),
                Capture("name", 7, Clip("other"), index: 201), Capture("face", 7, clip, expression: smile, index: 201),
            ], 201).Id == "saved",
            "captures in another collection, of another entry of the file or of an expression are not the clip");
        var start = Clip("start", path: "chara/human/c0801/animation/a0001/bt_common/emote/dance_start.pap");
        var startup = Journal(Capture("saved", 7, Clip(), start, index: 201), true);
        check(AnimationEditService.EditAgainCapture(startup, [Capture("loop only", 7, Clip(), index: 201), Capture("with start", 7, Clip(), start, index: 201)], 201).Id ==
              "with start",
            "a startup's edit opens with a capture that has the same startup");
    }

    /// <summary>
    /// A face's layers come back by the face's own binding, not the whole file: two faces saved one after the other into
    /// the shared resident face.pap each keep theirs. Back, they go into the face's frames on the timeline again.
    /// </summary>
    private static void Faces(Action<bool, string> check)
    {
        const string path = "chara/human/c0801/animation/f0002/resident/face.pap";
        var clip = new AnimationClip(path, "cfxf_smile", 2, 1, 0, "chara/test.sklb");
        var capture = Capture("face", 7, clip);
        var smile = Journal(capture, afterHash: "after-smile");
        smile.Request = smile.Request with
        {
            Timeline = smile.Request.Timeline! with { EntryIndex = 2, Face = new AnimationFaceEdit(path, 2, "cfxf_smile", 30, 1, 1, "smile-print") },
        };
        smile.Files = [smile.Files[0] with { GamePath = path }];
        var doc = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 30, 1, 150);
        AnimationTimelineSource Loaded(string hash, string fingerprint) =>
            new(capture, false, clip, new AnimationResource(path, "face.pap", hash), [1], 2, [], doc, null) { FileFingerprint = fingerprint };
        check(AnimationEditService.EditAgainFileProblem(smile, Loaded("after-angry", "smile-print")) == null,
            "a face's layers come back after another face was saved into the same file");
        check(AnimationEditService.EditAgainFileProblem(smile, Loaded("after-smile", "changed")) != null,
            "a face changed since doesn't take them back");
        var again = AnimationEditService.WithSavedEdit(Loaded("after-angry", "smile-print"), smile.Request.Timeline!, [4], "print");
        check(again.Document!.Motion.Single().Start == smile.Request.Timeline!.Motion.Single().Start + 30 && again.BaseMotion is [4] &&
              again.Document.Face == new TimelineFace(30, 1, 1), "back, a face's layers sit at its anchor on the timeline again");
        var expression = Loaded("after-angry", "smile-print") is var face
            ? new AnimationTimelineSource(capture, false, clip, new AnimationResource("chara/action/facial/pose/smile.tmb", "smile.tmb", "tmb"), [], -1, [],
                doc, null) { Face = face with { Document = new TimelineDocument(1, 1, null, [], 1) } }
            : null!;
        var expressionAgain = AnimationEditService.WithSavedEdit(expression, smile.Request.Timeline!, [4], "print");
        check(AnimationEditService.EditAgainFileProblem(smile, expression) == null && expressionAgain.Face!.BaseMotion is [4] && expressionAgain.BaseMotion == null,
            "an expression's face takes its layers back on the face it plays");
    }

    private static void Files(Action<bool, string> check)
    {
        var capture = Capture("a", 7, Clip());
        var journal = Journal(capture, afterHash: "saved");
        var doc = new TimelineDocument(30, 30, null, [], 1);
        AnimationTimelineSource Loaded(string hash, int entry = 0) =>
            new(capture, false, capture.Clip, new AnimationResource(Pap, "dance.pap", hash), [1], entry, [], doc, null);
        check(AnimationEditService.EditAgainFileProblem(journal, Loaded("saved")) == null,
            "the clip's file as the edit saved it takes the layers back");
        check(AnimationEditService.EditAgainFileProblem(journal, Loaded("newer")) != null &&
              AnimationEditService.EditAgainFileProblem(journal, Loaded("saved", 1)) != null,
            "a file changed since, or another entry of it, doesn't");
        var forRaces = Journal(capture, afterHash: "saved");
        forRaces.Request = forRaces.Request with { Timeline = forRaces.Request.Timeline! with { RaceCopies = [Pap] } };
        check(AnimationEditService.EditAgainFileProblem(forRaces, Loaded("saved")) != null,
            "a copy an All races save wrote for another race doesn't take the edited file's layers back");
        var edit = journal.Request.Timeline!;
        var again = AnimationEditService.WithSavedEdit(Loaded("saved"), edit, [4, 5], "print");
        check(again.Document!.Motion.SequenceEqual(edit.Motion) && again.Document.Events.IsEmpty && again.BaseMotion is [4, 5] &&
              again.BaseHash == "base" && again.MotionSource is [4, 5] && again.MotionClip.BindingFingerprint == "print" && again.Pap is [1],
            "edited again, the layers apply to the motion from before the edit, while the events and the file stay as saved");
        AnimationTimelineSource Saved(int length) =>
            new(capture, false, capture.Clip, new AnimationResource(Pap, "dance.pap", "saved"), [1], 0, [], new TimelineDocument(length, length, null, [], 1), null);
        var cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]);
        var cut = AnimationEditService.WithSavedEdit(Saved(80), new AnimationTimelineEdit(false, 0, 80 / 30f, [], "base", cuts), [4], "print").Document!;
        check(cut is { MotionLength: 100, KeptFrames: 80, Stretched: false, Cut: true }, "a cut edit opens again on the whole motion with its cuts");
        var slowCuts = new MotionCuts(100, [new(0, 40), new(40, 60, Stretch: 3), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]);
        var slowAgain = AnimationEditService.WithSavedEdit(Saved(140), new AnimationTimelineEdit(false, 0, 140 / 30f, [], "base", slowCuts), [4], "print").Document!;
        check(slowAgain is { Length: 140, MotionLength: 100, Cut: true } && slowAgain.Cuts!.Parts[1].Stretch == 3 &&
              AnimationEditService.RetimeSeconds(slowAgain) == 140 / 30f, "a slowed part opens again slowed, on the motion from before");
        // The save made the 106-frame motion 110 frames long; the window reads it again from the capture made before.
        var captured = capture.Clip with { Duration = 106 / 30f };
        check(AnimationEditService.FileLength(captured, 110 / 30f).Duration == 110 / 30f &&
              TimelineDocument.MotionFrames(AnimationEditService.FileLength(captured, 110 / 30f).Duration) == 110 &&
              ReferenceEquals(AnimationEditService.FileLength(captured, null), captured) &&
              ReferenceEquals(AnimationEditService.FileLength(captured, float.NaN), captured) && ReferenceEquals(AnimationEditService.FileLength(captured, 0), captured),
            "a clip read again after a save that changed its length takes the file's length, not the capture's");
        var stretch = AnimationEditService.WithSavedEdit(Saved(150), new AnimationTimelineEdit(false, 0, 5, [], "base", MotionCuts.WholeOf(100)), [4], "print").Document!;
        check(stretch is { Stretched: true, Cut: false } && AnimationEditService.RetimeSeconds(stretch) == 5,
            "a stretched edit opens again on the motion it stretched, still stretched");
        var song = new TimelineEvent("t2", "C063", TimelineLane.Sound, 0, 0, false, "sound/instant_edit/song_cut_ab.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var withSong = Saved(80) with { Document = new TimelineDocument(80, 80, null, [song], 3) };
        var sounds = ImmutableDictionary<string, string>.Empty.Add("sound/instant_edit/song_cut_ab.scd", "sound/test/song.scd");
        var reopened = AnimationEditService.WithSavedEdit(withSong, new AnimationTimelineEdit(false, 0, 80 / 30f, [], "base", cuts, sounds), [4], "print").Document!;
        check(InstantEdit.Ui.Timeline.TimelineEdits.Find(reopened, "t2")!.Path == "sound/test/song.scd" && reopened.SoundCuts["t2"],
            "a sound the edit cut opens again playing its whole file, chosen to be cut, so saving cuts it once");
        var unfit = new MotionCuts(100, [new(0, 50), new(40, 130)], [MotionJoin.ForCut]);
        var refused = false;
        try { AnimationEditService.WithSavedEdit(Saved(140), new AnimationTimelineEdit(false, 0, 140 / 30f, [], "base", unfit), [4], "print"); }
        catch (InvalidDataException) { refused = true; }
        check(refused, "a saved edit whose cuts don't fit its motion is unreadable, so it can't be opened again");
        // The save played the whole motion, then its first 40 frames again, and the voice's audio with it: the copy it wrote holds the repeat.
        var repeat = new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]);
        var voice = new TimelineEvent("t3", "C063", TimelineLane.Sound, 0, 0, false, "sound/instant_edit/voice_cut_cd.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var withVoice = Saved(140) with { Document = new TimelineDocument(140, 140, null, [voice], 4) };
        var voiceCut = ImmutableDictionary<string, string>.Empty.Add("sound/instant_edit/voice_cut_cd.scd", "sound/test/voice.scd");
        var repeated = AnimationEditService.WithSavedEdit(withVoice, new AnimationTimelineEdit(false, 0, 140 / 30f, [], "base", repeat, voiceCut), [4], "print").Document!;
        check(InstantEdit.Ui.Timeline.TimelineEdits.Find(repeated, "t3")!.Path == "sound/test/voice.scd" && repeated.SoundCuts["t3"] &&
              repeated.Cuts!.HasRepeats && TimelineSoundCuts.Spans(repeated, 0, 10) is [{ Seconds: < 0 }],
            "a sound cut across a repeat opens again playing its whole file, chosen to be cut, so saving again repeats its audio once");
    }

    // Undo last save: the edit whose layers the file holds again becomes the window's saved state.
    private static void Undos(Action<bool, string> check)
    {
        var capture = Capture("a", 7, Clip());
        var doc = new TimelineDocument(30, 30, null, [], 1);
        AnimationTimelineSource Loaded(string hash, AnimationCapture? from = null) =>
            new(from ?? capture, false, capture.Clip, new AnimationResource(Pap, "dance.pap", hash), [1], 0, [], doc, null);
        AnimationEditJournal With(AnimationEditJournal journal, string state) => new()
        {
            Id = journal.Id, Request = journal.Request, State = state, Files = journal.Files,
        };
        var a = Journal(capture, afterHash: "A1", baseHash: "B0");
        var a2 = Journal(capture, afterHash: "A2", baseHash: "B0");
        check(AnimationEditService.SavedLayersJournal([a2, a], Loaded("A2")) == a2,
            "after saving A2 over A, the file holds A2's layers");
        ImmutableArray<AnimationEditJournal> undone = [With(a2, "Undone"), a];
        check(AnimationEditService.SavedLayersJournal(undone, Loaded("A1")) == a,
            "undoing A2 brings back A, the edit whose saved file it is again, with its layers on its kept motion");
        var a3 = Journal(capture, afterHash: "A3", baseHash: "B0");
        check(AnimationEditService.SavedLayersJournal([a3, .. undone], Loaded("A3")) == a3 &&
              AnimationEditService.SavedLayersJournal([With(a3, "Undone"), .. undone], Loaded("A1")) == a,
            "A3 saved after that undo holds its own layers, and undoing it goes back to A again");
        var again = AnimationEditService.WithSavedEdit(Loaded("A1"), a.Request.Timeline!, [4], "print");
        check(again.Document!.Motion.SequenceEqual(a.Request.Timeline!.Motion) && again.BaseHash == "B0" && again.BaseMotion is [4],
            "the brought back state is A's layers on the motion from before A, as Edit again opens it");
        check(AnimationEditService.SavedLayersJournal(undone, Loaded("B0")) == null &&
              AnimationEditService.SavedLayersJournal([Journal(capture, afterHash: "E", layers: false), .. undone], Loaded("E")) == null &&
              AnimationEditService.SavedLayersJournal([Journal(capture, afterHash: "A1", baseHash: null)], Loaded("A1")) == null,
            "a file no layered edit saved, an events-only save or an edit that kept no motion brings nothing back");
        check(AnimationEditService.SavedLayersJournal(undone, Loaded("A1", Capture("b", 7, Clip(), collection: Guid.NewGuid()))) == null &&
              AnimationEditService.SavedLayersJournal(undone, Loaded("A1") with { EntryIndex = -1 }) == null &&
              AnimationEditService.SavedLayersJournal(undone, Loaded("A1") with { Document = null }) == null,
            "nor one in another collection, an expression's timeline or a clip that can't be edited");

        AnimationEditJournal Repaired(AnimationEditJournal journal, SkeletonStandard? target, string? model = null) => new()
        {
            Id = journal.Id, Request = journal.Request with { RepairTarget = target, RepairModel = model }, State = journal.State, Files = journal.Files,
        };
        var yas = Repaired(Journal(capture, afterHash: "R1", baseHash: "B0"), SkeletonStandard.IvcsYas);
        check(AnimationEditService.SavedRepair([yas, a], Loaded("R1")) == SkeletonStandard.IvcsYas,
            "a file a save repaired onto IVCS + YAS reopens on that standard");
        check(AnimationEditService.SavedRepair([yas], Loaded("A1")) == null && AnimationEditService.SavedRepair([With(yas, "Undone")], Loaded("R1")) == null &&
              AnimationEditService.SavedRepair([Repaired(Journal(capture, afterHash: "R1"), SkeletonStandard.Ivcs, "c0801")], Loaded("R1")) == null &&
              AnimationEditService.SavedRepair([a], Loaded("A1")) == null,
            "not another file, an undone save, a rebuild for another race or a save without a repair");

        // A list row has no timeline read: the file it plays now is its capture's source, by hash.
        var listed = capture with { Sources = [new AnimationResource(Pap, "dance.pap", "R1")] };
        check(AnimationEditService.SavedRepair([yas, a], listed, false) == SkeletonStandard.IvcsYas,
            "a listed clip whose file a save repaired onto IVCS + YAS says so");
        check(AnimationEditService.SavedRepair([yas], capture, false) == null && AnimationEditService.SavedRepair([yas], listed, true) == null &&
              AnimationEditService.SavedRepair([With(yas, "Undone")], listed, false) == null &&
              AnimationEditService.SavedRepair([Repaired(Journal(capture, afterHash: "R1"), SkeletonStandard.Ivcs, "c0801")], listed, false) == null,
            "nor for a listed clip playing another file, its missing startup, an undone save or a rebuild for another race");
        // A first wind-up adds its startup beside the loop rather than saving over one.
        var added = Repaired(Journal(capture, afterHash: "R1"), SkeletonStandard.Ivcs);
        added = new AnimationEditJournal { Id = added.Id, Request = added.Request, State = added.State, Files = [added.Files[0] with { AddedFor = Pap }] };
        check(AnimationEditService.SavedRepair([added], Loaded("R1")) == SkeletonStandard.Ivcs && AnimationEditService.SavedRepair([added], listed, false) == SkeletonStandard.Ivcs,
            "a file the save added beside another reopens on the standard too");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-edit-again-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var journal = Journal(Capture("a", 7, Clip()));
            var store = new AnimationJournalStore(temp);
            store.Save(new AnimationEditJournal
            {
                Id = journal.Id, Request = AnimationCommitService.RecoveryRequest(journal.Request), State = "Completed", Files = journal.Files,
            });
            var reloaded = new AnimationJournalStore(temp).Load().Single();
            check(reloaded.Request.Timeline!.MotionBaseHash == "base" && AnimationEditService.EditAgainProblem(reloaded) == null,
                "a journal keeps the hash of the motion from before its edit across a restart");

            // Journals written before Edit again have no MotionBaseHash.
            var path = Path.Combine(temp, "AnimationEdits", journal.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            json["Request"]!["Timeline"]!.AsObject().Remove("MotionBaseHash");
            File.WriteAllText(path, json.ToJsonString());
            var legacy = new AnimationJournalStore(temp).Load().Single();
            check(legacy.Request.Timeline!.MotionBaseHash == null && legacy.Request.Timeline.Motion.Length == 1 &&
                  AnimationEditService.EditAgainProblem(legacy) != null,
                "an older journal loads, and its edit can't be opened again");
        }
        finally { Directory.Delete(temp, true); }
    }
}
