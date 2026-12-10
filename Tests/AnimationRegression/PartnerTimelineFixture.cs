using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The Timeline's workspace per actor: which workspace the GPose target shows and which actor yours acts on. Drawing,
/// playing and previewing on the actors are checked in game. Playback's own cases (a clip played again after a redraw, a look
/// update's redraw under Live, the Live display ending itself) are rows of the rules now, in PlaybackRulesFixture's Start, Body and
/// End doors.
/// </summary>
internal static class PartnerTimelineFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Choice(check);
        SameFile(check);
        Histories(check);
        Retarget(check);
        Questions(check);
        PastEndKeepsRunning(check);
    }

    /// <summary>
    /// Past a shorter clip's end in the play group its edits wait, but nothing stops: Live, the autosave and a finished read
    /// go on, or the clip would leave the group every time the longer one runs past it.
    /// </summary>
    private static void PastEndKeepsRunning(Action<bool, string> check)
    {
        var source = BlenderMotionFixture.Source();
        var editor = new TimelineEditor(source.Document!) { GroupEnd = source.Document!.Length + 100 };
        var session = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!) { Source = source, Editor = editor };
        check(!session.ReadOnly && !session.Busy, "past end: inside the clip nothing waits");
        editor.MoveTo(source.Document.Length + 50);
        check(session.ReadOnly && !session.Busy, "past end: edits wait, but the session isn't busy, so Live and the autosave go on");
        session.KeepReadOnlyWhile(() => true);
        check(session.Busy, "past end: a save running still makes it busy");
    }

    /// <summary>The inline questions that cover a partner's workspace: deleting its preset and closing the window.</summary>
    private static void Questions(Action<bool, string> check)
    {
        check(TimelineWindowViews.DeleteQuestion("Partner One", true) == "Delete Partner One? Unsaved edits will be lost." &&
              TimelineWindowViews.DeleteQuestion("Partner One", false) == "Delete Partner One?",
            "delete: a preset whose workspace has unsaved edits says they go too");
        check(TimelineWindowViews.CloseQuestion(["You"]) == "This timeline has unsaved changes. Close without saving?" &&
              TimelineWindowViews.CloseQuestion(["Partner One"]) == "This timeline has unsaved changes. Close without saving?",
            "close: one workspace with unsaved changes asks as today");
        check(TimelineWindowViews.CloseQuestion(["You", "Partner One"]) == "You and Partner One have unsaved changes. Close without saving?",
            "close: two workspaces are named in one question");
        check(TimelineWindowViews.CloseQuestion(["You", "Partner One", "Partner Three"]) == "You, Partner One and Partner Three have unsaved changes. Close without saving?",
            "close: three are listed with commas");
        check(TimelineWindowViews.Spawning("Partner One") == "Partner One is still spawning.", "spawning: a partner not ready yet says so");
    }

    /// <summary>A respawned partner is a new actor: the open clip's capture is pointed at it, so the save checks the actor there now.</summary>
    private static void Retarget(Action<bool, string> check)
    {
        var heard = Heard("partnerOne", 0x2000000CA, 202) with { CollectionId = Guid.NewGuid(), ActorAddress = 0x1000 };
        var moved = TimelineSession.Retargeted(heard, 203, 0x2000000CB, 0x2000);
        check(moved is { ActorIndex: 203, ActorId: 0x2000000CB, ActorAddress: 0x2000 } && moved.Id == heard.Id && moved.Clip == heard.Clip,
            "respawn: the capture names the new actor and stays the same clip");
        check(moved.CollectionId == heard.CollectionId,
            "respawn: the collection stays the one heard, so a preset whose collection changed is still refused when saving");
    }

    private static AnimationCapture Heard(string id, ulong actor, ushort index)
    {
        var clip = new AnimationClip("chara/human/c0801/animation/a0001/bt_common/emote/dance.pap", "dance", 0, 1, 0, "chara/test.sklb");
        return new AnimationCapture(id, actor, 1, Guid.Empty, "Test", "Dance", clip, null, [clip.GamePath], [], DateTime.UtcNow, true, ActorIndex: index);
    }

    /// <summary>The listener keeps each actor's recent clips while it follows another, so a target switch loses none of them.</summary>
    private static void Histories(Action<bool, string> check)
    {
        var histories = new CaptureHistories();
        histories.Set(1, Enumerable.Range(0, 60).Select(i => Heard($"you {i}", 1, 201)).ToImmutableArray());
        check(histories.Of(1).Length == CaptureHistories.PerActor && histories.Of(1)[0].Id == "you 0", "histories: 50 clips per actor, newest kept");
        histories.Set(2, [Heard("partnerOne", 2, 202)]);
        check(histories.Of(1).Length == 50 && histories.Of(2).Single().Id == "partnerOne", "histories: another actor's list leaves the first one's alone");
        check(histories.At(202).Single().Id == "partnerOne" && histories.At(201).Length == 50 && histories.At(203).IsEmpty,
            "histories: found by the object index of their newest clip");
        for (ulong actor = 3; actor <= 9; actor++)
            histories.Set(actor, [Heard($"actor {actor}", actor, 210)]);
        check(histories.Of(1).IsEmpty && !histories.Of(2).IsEmpty && !histories.Of(9).IsEmpty,
            "histories: past 8 actors the one set longest ago goes");
        histories.Map(list => [.. list.Select(capture => capture with { DisplayName = "saved" })]);
        check(histories.Of(2).Single().DisplayName == "saved" && histories.Of(9).Single().DisplayName == "saved",
            "histories: a save that ends after a switch updates the captures of the actor it was for too");
    }

    /// <summary>Two actors on one collection can't both preview edits of one file: Penumbra gives a collection one file per game path.</summary>
    private static void SameFile(Action<bool, string> check)
    {
        var shared = Guid.NewGuid();
        var other = Guid.NewGuid();
        var partnerOne = new WorkspaceKey(Guid.NewGuid()).Id;
        var self = WorkspaceKey.Self.Id;
        var files = new PreviewFiles();
        files.Set(partnerOne, "Partner One", shared, ["chara/human/c0801/animation/a0001/bt_common/emote/dance.pap"]);
        check(files.Holder(shared, ["CHARA/human/c0801/animation/a0001/bt_common/emote/DANCE.pap"], self) == "Partner One",
            "same file: another workspace showing it on the collection holds it, whatever the case");
        check(files.Holder(shared, ["chara/human/c0801/animation/a0001/bt_common/emote/dance.pap"], partnerOne) == null,
            "same file: a workspace's own preview doesn't hold it against itself");
        check(files.Holder(other, ["chara/human/c0801/animation/a0001/bt_common/emote/dance.pap"], self) == null,
            "same file: another collection has its own copy");
        check(files.Holder(shared, ["chara/human/c0801/animation/a0001/bt_common/emote/sit.pap"], self) == null,
            "same file: another file on the collection is free");
        files.Clear(partnerOne);
        check(files.Holder(shared, ["chara/human/c0801/animation/a0001/bt_common/emote/dance.pap"], self) == null,
            "same file: a preview that ended holds nothing");
        check(PreviewFiles.Refusal("You") == "You're already previewing this file in the same collection. Use Live." &&
              PreviewFiles.Refusal("Partner One") == "Partner One is already previewing this file in the same collection. Use Live.",
            "same file: the refusal names who previews it");
    }

    private static void Choice(Action<bool, string> check)
    {
        var partnerOne = Guid.NewGuid();
        Func<ushort, Guid?> partnerAt202 = index => index == 202 ? partnerOne : null;
        check(WorkspaceChoice.Shown(true, 202, partnerAt202) == new WorkspaceKey(partnerOne), "workspace: a targeted partner shows its own workspace");
        check(WorkspaceChoice.Shown(true, 203, partnerAt202) == WorkspaceKey.Self, "workspace: a Brio or Ktisis actor shows yours");
        check(WorkspaceChoice.Shown(true, null, partnerAt202) == WorkspaceKey.Self, "workspace: no target shows yours");
        check(WorkspaceChoice.Shown(false, 202, partnerAt202) == WorkspaceKey.Self, "workspace: out of GPose only yours shows");

        check(WorkspaceChoice.SelfIndex(true, 202, partnerAt202, true) == 201, "your actor: a targeted partner leaves your posed character");
        check(WorkspaceChoice.SelfIndex(true, 203, partnerAt202, true) == 203, "your actor: a targeted Brio actor is yours to act on");
        check(WorkspaceChoice.SelfIndex(true, 150, partnerAt202, true) == 201, "your actor: a target below the GPose actors leaves your posed character");
        check(WorkspaceChoice.SelfIndex(true, null, partnerAt202, false) == null, "your actor: none without a posed character");
        check(WorkspaceChoice.SelfIndex(false, 203, partnerAt202, true) == null, "your actor: none out of GPose");

        var partner = new WorkspaceKey(partnerOne);
        var other = new WorkspaceKey(Guid.Parse("e4a7c1d9-2b6f-4e83-9c05-7f3d8a1b6e52"));
        HashSet<WorkspaceKey> none = [], selfOnly = [WorkspaceKey.Self], partnerOnly = [partner], both = [WorkspaceKey.Self, partner];
        WorkspaceChoice.LiveActor Actor(WorkspaceKey key, bool live, bool failed = false, bool comesBack = false, bool resumes = false, bool relives = false,
            bool keptBySave = false, bool held = false) =>
            new(key, live, failed, comesBack, resumes, relives, keptBySave, held);
        var ended = WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, true), Actor(partner, false)]);
        check(!ended.EndAll && ended.Join.SetEquals([partner]),
            "live scene: an actor whose Live a save or reload ended comes on again while another's is on");
        check(WorkspaceChoice.LiveScene(selfOnly, [Actor(WorkspaceKey.Self, true), Actor(partner, false), Actor(other, false)]).Join.SetEquals([partner, other]),
            "live scene: actors new on the play bar or not on yet join");
        var failed = WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, true), Actor(partner, false, failed: true)]);
        check(failed.EndAll && failed.Join.Count == 0, "live scene: an actor whose Live ended with an error ends it for every actor");
        check(WorkspaceChoice.LiveScene(selfOnly, [Actor(WorkspaceKey.Self, true), Actor(partner, false, failed: true)]) is { EndAll: false } stale &&
              stale.Join.SetEquals([partner]),
            "live scene: an error from before Live came on doesn't end it; that actor joins (turning Live on clears it)");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, true), Actor(partner, false, comesBack: true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: an actor building a preview waits, as Live comes back over the build by itself");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false), Actor(partner, false)]) is { EndAll: false, Join.Count: 0 },
            "live scene: nothing while Live is on for no actor (turned off for every actor)");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false), Actor(partner, false, failed: true)]) is { EndAll: true, Join.Count: 0 },
            "live scene: every actor ending together, one with an error, ends it for all, so no save's Live comes back");
        check(WorkspaceChoice.LiveScene(partnerOnly, [Actor(WorkspaceKey.Self, false), Actor(partner, false, failed: true)]) is { EndAll: true, Join.Count: 0 },
            "live scene: the last live actor's error ends Live for all while another actor saves, so its save's Live doesn't come back");
        check(WorkspaceChoice.LiveScene(partnerOnly, [Actor(WorkspaceKey.Self, false, resumes: true), Actor(partner, false, failed: true)]) is { EndAll: true, Join.Count: 0 },
            "live scene: an error ending Live for all wins over a save that ended the same frame");
        check(WorkspaceChoice.LiveScene(none, [Actor(WorkspaceKey.Self, false), Actor(partner, false, failed: true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: an error from an earlier update doesn't end Live again");

        check(WorkspaceChoice.LiveScene(none, [Actor(WorkspaceKey.Self, true), Actor(partner, true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: nothing to do while every actor is live");
        check(WorkspaceChoice.LiveScene(selfOnly, [Actor(WorkspaceKey.Self, false, resumes: true)]).Join.SetEquals([WorkspaceKey.Self]),
            "live scene: a lone actor whose Live a save ended comes on again once the save ends");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false, resumes: true), Actor(partner, false, resumes: true)]).Join.SetEquals([WorkspaceKey.Self, partner]),
            "live scene: after Save every actor, every actor whose Live the saves ended comes on again");
        check(WorkspaceChoice.LiveScene(none, [Actor(WorkspaceKey.Self, false), Actor(partner, false, resumes: true)]).Join.SetEquals([partner]),
            "live scene: with Live on for no actor, only an actor a save ended Live on comes back");
        check(WorkspaceChoice.LiveScene(selfOnly, [Actor(WorkspaceKey.Self, false, comesBack: true, resumes: true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: an actor a save ended Live on waits while its preview builds");

        // An outside play (the walk, the loader's play) ends your Live with no error: left so, the partner's Live would bring it back at the next
        // update; so it ends Live on every actor, after which nothing joins.
        var afterWalk = new[] { Actor(WorkspaceKey.Self, false), Actor(partner, true) };
        check(WorkspaceChoice.LiveScene(both, afterWalk).Join.SetEquals([WorkspaceKey.Self]) && WorkspaceChoice.OutsidePlayEndsLive(true, afterWalk),
            "live scene: an outside play that ended one actor's Live ends it on every actor, else the others' Live would join it again [cell 23, user 2026-11-26]");
        check(!WorkspaceChoice.OutsidePlayEndsLive(false, afterWalk),
            "live scene: an outside play that ended no Live, with nothing coming back by itself, turns nothing off [cell 23, user 2026-11-26]");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false), Actor(partner, false)]) is { EndAll: false, Join.Count: 0 },
            "live scene: once an outside play turned Live off for every actor, nothing joins at the next update [cell 23, user 2026-11-26]");
        // Review R-F2: an outside play that ended a Live while an actor's Live is off but comes back by itself (Live over a preview being built, a
        // save that turned it off and ended) would bring Live back after it, and the next join take the playback from that play: it ends too.
        check(!WorkspaceChoice.OutsidePlayEndsLive(true, [Actor(WorkspaceKey.Self, false), Actor(partner, false)]),
            "live scene: an outside play that ended a Live, with none on or coming back after it, has nothing more to end [R-F2]");
        check(WorkspaceChoice.OutsidePlayEndsLive(true, [Actor(WorkspaceKey.Self, false), Actor(partner, false, comesBack: true, relives: true)]),
            "live scene: you and the partner Live, the partner presses Preview, you walk: the partner's Live coming back over its build ends too [R-F2]");
        check(WorkspaceChoice.OutsidePlayEndsLive(true, [Actor(WorkspaceKey.Self, false), Actor(partner, false, resumes: true)]),
            "live scene: an outside play that ended a Live while a save's Live is about to come back ends that Live too [R-F2]");
        check(!WorkspaceChoice.OutsidePlayEndsLive(false, [Actor(WorkspaceKey.Self, false), Actor(partner, false, comesBack: true, relives: true)]) &&
              !WorkspaceChoice.OutsidePlayEndsLive(false, [Actor(WorkspaceKey.Self, false), Actor(partner, false, resumes: true)]),
            "live scene: an outside play that ended no Live turns nothing off, also with a Live coming back [R-F2]");
        // A loader pick waiting for its clip (ComesBack, Instant Edit 8300c1b7) while the partner is Live: the pick joins Live once its clip opens,
        // so a loader play that ended no Live leaves the partner's Live on.
        check(!WorkspaceChoice.OutsidePlayEndsLive(false, [Actor(WorkspaceKey.Self, false, comesBack: true), Actor(partner, true)]) &&
              WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false, comesBack: true), Actor(partner, true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: a loader play that ended no Live, its pick waiting, leaves the partner's Live on and isn't joined meanwhile [R-F2; 8300c1b7]");
        // Review LM1: a walk on you while the partner's save runs, which turned its Live off and brings it back once it ends: that Live ends too
        // (the window forgets the save's Live then), else the partner comes back alone and the join takes the playback from the walk. The join
        // itself reads no save's kept Live: its Live waits for the save (SetLive refuses while the clip is held).
        var partnerSaving = new[] { Actor(WorkspaceKey.Self, false), Actor(partner, false, keptBySave: true) };
        check(WorkspaceChoice.OutsidePlayEndsLive(true, partnerSaving),
            "live scene: an outside play that ended a Live while another actor's running save keeps its Live ends that Live too [review LM1]");
        check(!WorkspaceChoice.OutsidePlayEndsLive(false, partnerSaving),
            "live scene: an outside play that ended no Live leaves a running save's Live be [review LM1]");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, true), Actor(partner, false, keptBySave: true)]).Join.SetEquals([partner]) &&
              WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, false), Actor(partner, false, keptBySave: true)]) is { EndAll: false, Join.Count: 0 },
            "live scene: the join reads no running save's kept Live [review LM1]");
        // Review M1: Live turned off on the play bar, or ended for every actor by an error, while the partner builds over Live (its Live down for
        // the build, coming back over it): that return is forgotten too, else Live comes back on every actor a build's length later.
        var partnerBuilds = new[] { Actor(WorkspaceKey.Self, true), Actor(partner, false, comesBack: true, relives: true) };
        check(WorkspaceChoice.ReliveForgotten(true, partnerBuilds),
            "live scene: Live turned off on the play bar while the partner builds over Live forgets its Live coming back over the build [review M1]");
        var errorWhileBuilding = new[] { Actor(WorkspaceKey.Self, false, failed: true), Actor(partner, false, comesBack: true, relives: true) };
        check(WorkspaceChoice.LiveScene(selfOnly, errorWhileBuilding) is { EndAll: true } endedAll && WorkspaceChoice.ReliveForgotten(endedAll.EndAll, errorWhileBuilding),
            "live scene: an error ending Live for all while the partner builds over Live forgets its Live coming back over the build [review M1]");
        check(WorkspaceChoice.ReliveForgotten(true, [Actor(WorkspaceKey.Self, true), Actor(partner, false, comesBack: true)]),
            "live scene: Live turned off while a face on its own waits to build with Live over it forgets that Live too [review M1]");
        check(!WorkspaceChoice.ReliveForgotten(false, partnerBuilds) &&
              !WorkspaceChoice.ReliveForgotten(false, [Actor(WorkspaceKey.Self, false), Actor(partner, false, comesBack: true, relives: true)]),
            "live scene: Live turned on forgets no Live coming back over a build [review M1]");
        // Review LM3: a face opened on its own has Live only over a build. The join turned it on and the build failed or was refused: the join
        // doesn't press it again every update while another actor is Live, until its clip or document changes or the user presses Live.
        check(WorkspaceChoice.JoinHeld(pressed: true, built: true, sameClip: true, liveOn: false, comesBack: false) == (true, true),
            "join: a face on its own whose Live build the join pressed failed isn't pressed again [review LM3]");
        check(WorkspaceChoice.JoinHeld(pressed: true, built: true, sameClip: true, liveOn: false, comesBack: true) == (false, true),
            "join: while that build runs it waits as before, the mark kept for its end [review LM3]");
        check(WorkspaceChoice.JoinHeld(pressed: true, built: true, sameClip: true, liveOn: true, comesBack: false) == (false, false),
            "join: Live came on over the build: the mark goes [review LM3]");
        check(WorkspaceChoice.JoinHeld(pressed: true, built: true, sameClip: false, liveOn: false, comesBack: false) == (false, false),
            "join: another clip or an edit since the failed build: it is pressed again [review LM3]");
        check(WorkspaceChoice.JoinHeld(pressed: true, built: false, sameClip: true, liveOn: false, comesBack: false) == (false, true),
            "join: a press whose build never ran (its sounds still read, or another edit in the way) is pressed again, so Live comes on once that clears [review LM3]");
        check(WorkspaceChoice.JoinHeld(pressed: false, built: true, sameClip: true, liveOn: false, comesBack: false) == (false, false),
            "join: an actor the join didn't press isn't held [review LM3]");
        check(WorkspaceChoice.LiveScene(both, [Actor(WorkspaceKey.Self, true), Actor(partner, false, held: true), Actor(other, false)]).Join.SetEquals([other]) &&
              WorkspaceChoice.LiveScene(none, [Actor(WorkspaceKey.Self, false), Actor(partner, false, resumes: true, held: true)]) is { EndAll: false, Join.Count: 0 },
            "join: an actor the join holds is left out, the others join [review LM3]");
        // A save's "Live after save" (SaveFooter.LiveAfterSave): a clip read with the same key (the save's own re-read) keeps it, another clip
        // forgets it; the window right after the save, the save's task and its re-read ended and the character back with its skeleton
        // matched, passed with Live still off forgets it, and inside the window the refusals don't count.
        check(WorkspaceChoice.SaveLiveAfterRead("clip|False|a.pap", "clip|False|a.pap") == "clip|False|a.pap" &&
              WorkspaceChoice.SaveLiveAfterRead(null, "clip|False|a.pap") == null,
            "save's Live: the save's own re-read keeps it [Live after save]");
        check(WorkspaceChoice.SaveLiveAfterRead("clip|False|a.pap", "other|False|b.pap") == null,
            "save's Live: another clip opened forgets it [Live after save]");
        check(WorkspaceChoice.SaveLiveAfterRead("face|False|f.pap", "clip|False|a.pap", back: true) == "clip|False|a.pap" &&
              WorkspaceChoice.SaveLiveAfterRead(null, "clip|False|a.pap", back: true) == null,
            "save's Live: a library save's own Back takes it to the timeline it went back to; without one there is none [Live after save]");
        check(WorkspaceChoice.SaveLiveLapsed(saving: false, held: false, back: true, matching: false, liveOn: false),
            "save's Live: once the save and its re-read ended and the character is back, Live still off, it is forgotten [Live after save]");
        check(!WorkspaceChoice.SaveLiveLapsed(saving: true, held: false, back: true, matching: false, liveOn: false) &&
              !WorkspaceChoice.SaveLiveLapsed(saving: false, held: true, back: true, matching: false, liveOn: false) &&
              !WorkspaceChoice.SaveLiveLapsed(saving: false, held: false, back: false, matching: false, liveOn: false) &&
              !WorkspaceChoice.SaveLiveLapsed(saving: false, held: false, back: true, matching: true, liveOn: false),
            "save's Live: inside the window (the save, its re-read, the character away, the skeleton matched again) it is kept [Live after save]");
        check(!WorkspaceChoice.SaveLiveLapsed(saving: false, held: false, back: true, matching: false, liveOn: true),
            "save's Live: Live on, or coming back, is no lapse [Live after save]");
        // Review F2: a walk on a workspace whose Live is off but comes back by itself ends a Live there too, so it ends on every actor.
        check(WorkspaceChoice.EndedByOutsidePlay(liveOn: false, relives: true, resumes: false, keptBySave: false) &&
              WorkspaceChoice.EndedByOutsidePlay(liveOn: false, relives: false, resumes: true, keptBySave: false) &&
              WorkspaceChoice.EndedByOutsidePlay(liveOn: false, relives: false, resumes: false, keptBySave: true) &&
              WorkspaceChoice.EndedByOutsidePlay(liveOn: true, relives: false, resumes: false, keptBySave: false),
            "live scene: a walk on a target whose Live is on, or comes back over a build, after a save or once its running save ends, ended a Live [R-F2]");
        check(!WorkspaceChoice.EndedByOutsidePlay(liveOn: false, relives: false, resumes: false, keptBySave: false),
            "live scene: a walk on a target with no Live on or coming back ended none [R-F2]");
        // A save waiting for its stop's redraw holds the other workspaces' builds and saves as its edit would (cell 14, Review Focus 4).
        check(WorkspaceChoice.SaveHolds(WorkspaceKey.Self, [(WorkspaceKey.Self, false), (partner, true)]) &&
              !WorkspaceChoice.SaveHolds(partner, [(WorkspaceKey.Self, false), (partner, true)]) &&
              !WorkspaceChoice.SaveHolds(WorkspaceKey.Self, [(WorkspaceKey.Self, false), (partner, false)]),
            "save's wait: another workspace's save waiting for its stop's redraw holds this one's builds and saves; its own doesn't [cell 14; Review Focus 4]");
    }
}
