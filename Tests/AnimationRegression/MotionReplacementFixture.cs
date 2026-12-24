using System.Collections.Immutable;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>A motion from Blender in the timeline document: the swap, its length, undo, and what saving does with it.</summary>
internal static class MotionReplacementFixture
{
    private static MotionReplacement Replacement(int frames) =>
        new([1, 2, 3], "blender-print", "blender-hash", frames, "Walk", "Body", new BlenderMotionReport(4, 1, 0, false), ReplacementKind.Blender);


    private static MotionReplacement Appended(int frames) => new([7, 8, 9], "append-print", "append-hash", frames, "Walk + Wave", "", null, ReplacementKind.Appended);

    private static TimelineEvent Find(TimelineDocument doc, string key) => doc.Events.First(ev => ev.Key == key);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        // A 100-frame clip with its whole-length motion entry, sounds at 10, 45 and 70, a bone layer and cuts.
        var loaded = CutEditsFixture.Doc(100);
        var doc = loaded with { Cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]) };

        var kept = TimelineEdits.ReplaceMotion(doc, Replacement(150), false, loaded);
        check(kept.Length == 150 && kept.MotionLength == 150 && !kept.Stretched && !kept.Cut && kept.Cuts == null && kept.Motion.IsEmpty &&
              kept.Replacement?.Hash == "blender-hash" && Find(kept, "t3").Start == 45 && Find(kept, "t1").Duration == 150,
            "bringing a longer motion in clears layers and cuts and keeps events in place");

        var scaled = TimelineEdits.ReplaceMotion(doc, Replacement(150), true, loaded);
        check(Find(scaled, "t5").Start == 105 && Find(scaled, "t1").Duration == 150, "with Scale events on, events move with the new length");

        var editor = new TimelineEditor(doc);
        var before = editor.Document;
        var replaced = editor.ReplaceMotion(Replacement(150));
        var after = editor.Document;
        editor.Undo();
        var undone = editor.Document;
        editor.Redo();
        check(replaced && ReferenceEquals(undone, before) && !undone.Motion.IsEmpty && undone.Cuts != null &&
              ReferenceEquals(editor.Document, after) && editor.Document.Replacement != null,
            "the swap is one undo step");

        check(editor.DropReplacement() && editor.Document.Replacement == null && editor.Document.Length == 100 &&
              editor.Document.MotionLength == 100 && !editor.Document.Stretched,
            "Use the clip's motion goes back to the file's");

        // Live over a built preview shows a motion brought in at the clip's length itself; a new length still needs Preview.
        var same = TimelineEdits.ReplaceMotion(loaded, Replacement(100), false, loaded);
        check(PreviewContent.PreviewShows(same, loaded, live: true) && !PreviewContent.PreviewShows(same, loaded, live: false) &&
              !PreviewContent.PreviewShows(TimelineEdits.ReplaceMotion(loaded, Replacement(150), false, loaded), loaded, live: true),
            "with Live over the preview, a motion from Blender doesn't make the preview stale unless its length changed");

        var longer = TimelineEdits.SetLength(kept, 200, false);
        check(Find(longer, "t1").Duration == 200 && longer.Stretched && longer.Replacement != null,
            "a later length change still stretches the replaced motion");

        check(AnimationBakeRules.NewMotion(kept) && !AnimationBakeRules.ChangesMotion(kept) && !AnimationBakeRules.NewMotion(loaded with { Motion = [] }),
            "a replacement alone is saved without baking again");

        var face = new TimelineEditor(new TimelineDocument(150, 150, null, [], 1) { Expression = true });
        check(!face.ReplaceMotion(Replacement(150)) && !face.AppendMotion(Appended(150)) && face.Document.Replacement == null, "an expression's timeline takes no motion");

        // Blender moved no bone and kept the length: nothing to build while the timeline plays the clip's motion as it is.
        var plain = new TimelineDocument(100, 100, null, [], 1);
        BlenderMotionReport Moved(int changed) => new(4, changed, 0, false);
        check(BlenderMotion.ChangesNothing(Moved(0), 1, 1 + 5e-7f, plain) &&
              !BlenderMotion.ChangesNothing(Moved(1), 1, 1, plain) &&
              !BlenderMotion.ChangesNothing(Moved(0), 1.5f, 1, plain) &&
              !BlenderMotion.ChangesNothing(Moved(0), 1, 1, loaded) &&
              !BlenderMotion.ChangesNothing(Moved(0), 1, 1, plain with { Cuts = doc.Cuts }) &&
              !BlenderMotion.ChangesNothing(Moved(0), 1, 1, TimelineEdits.SetLength(plain, 120, false)),
            "a motion from Blender that changes nothing builds nothing, unless layers, cuts or a stretch go with it");

        // An appended animation keeps every event on its frame, Scale events or not, and is one undo step.
        var appending = new TimelineEditor(doc) { ScaleEvents = true };
        var appended = appending.AppendMotion(Appended(150));
        var grown = appending.Document;
        appending.Undo();
        check(appended && grown.Length == 150 && grown.Motion.IsEmpty && grown.Cuts == null && grown.Replacement?.Hash == "append-hash" &&
              Find(grown, "t5").Start == Find(doc, "t5").Start && Find(grown, "t3").Start == 45 && Find(grown, "t1").Duration == 150 &&
              appending.Document.Replacement == null && !appending.Document.Motion.IsEmpty,
            "an appended animation grows the clip and keeps its events in place");

        // A layer that follows a partner can't go into the motion: it stays live on the part that was there, on its own frames.
        var link = new MotionLayer("m9", MotionLayerKind.Link, "Link 1", 0, 100, 0, 0, 1, InstantEdit.Models.PoseComponents.Rotation, MotionInterpolation.Linear,
            Link: new MotionLink("j_te_r", Guid.Parse("8d2f6a41-3b7e-4c95-a0d8-51e9c3f7b264"), "j_te_l", "chara/test.pap", 0));
        var linked = TimelineEdits.AppendMotion(doc with { Motion = [.. doc.Motion, link] }, Appended(150), loaded);
        check(linked.Motion is [{ Key: "m9", Start: 0, End: 100, Kind: MotionLayerKind.Link }] && linked.Length == 150,
            "an append keeps a link layer live on the part that was there and bakes the others");

        // Unedited: a read that finishes meanwhile and amends the timeline is no edit; an edit or a load is.
        var waiting = new TimelineEditor(doc);
        var built = waiting.Document;
        var amended = waiting.Amend(built with { NextKey = built.NextKey + 1 }) && waiting.Unedited(built) && !ReferenceEquals(waiting.Document, built);
        var edited = waiting.Commit(TimelineEdits.Move(waiting.Document, ["t2"], 3)) && !waiting.Unedited(built) && waiting.Unedited(waiting.Document);
        waiting.Reset(loaded);
        check(amended && edited && !waiting.Unedited(built) && waiting.Unedited(loaded),
            "an amend from a read leaves the timeline unedited; an edit or a load doesn't");

        Kinds(check, doc);
        Session(check);
    }

    /// <summary>The kinds of motion: only a still pose grounds pose keys.</summary>
    private static void Kinds(Action<bool, string> check, TimelineDocument doc)
    {

        var still = new MotionReplacement([1], "p", "h", 90, AnimationEditService.StillPoseFrame(0), "", null, ReplacementKind.Still);
        check(PoseKeyOptions.Grounds(doc with { Replacement = still }) &&
              !PoseKeyOptions.Grounds(doc with { Replacement = Replacement(90) }) && !PoseKeyOptions.Grounds(doc),
            "only a still pose grounds pose keys");
    }

    /// <summary>The window keeps the clip's skeleton match every frame; the motion from Blender must stay the document's alone.</summary>
    private static void Session(Action<bool, string> check)
    {
        var session = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!) { Source = BlenderMotionFixture.Source() };
        session.Editor = new TimelineEditor(session.Source.Document!);
        session.Editor.ReplaceMotion(Replacement(45));
        // What the window does every frame.
        session.KeepMatch();
        var replaced = session.Fresh(session.Source);
        session.Editor.Undo();
        var undone = session.Fresh(session.Source);
        check(replaced.BaseHash == "blender-hash" && undone.BaseMotion == null && undone.BaseHash == null,
            "undoing the motion from Blender brings the clip's own motion back");

        // A looping 1 s clip given a 45-frame motion from Blender: layers wrap their keys at the new motion's end.
        var looping = BlenderMotionFixture.Source() is var source ? source with { Clip = source.Clip with { Duration = 1, IsLoop = true } } : null!;
        var longer = TimelineEdits.ReplaceMotion(looping.Document!, Replacement(45), false);
        check(BonePosing.MotionEnd(looping, longer) == 45 && BonePosing.LoopFrames(looping, longer) == 45 &&
              BonePosing.MotionEnd(looping, looping.Document!) == 30,
            "bone layers wrap at the end of the motion from Blender");

        Live(check);
        FileMatch(check);
    }

    /// <summary>
    /// After a save the file loaded isn't the one captured: its own skeleton match, which names the bones the saved file
    /// tracks, stays the clip's every frame and goes into the capture too.
    /// </summary>
    private static void FileMatch(Action<bool, string> check)
    {
        var captured = new InstantEdit.Models.SkeletonResolution(InstantEdit.Models.SkeletonResolutionState.Searching, [], Reason: "captured");
        var saved = new InstantEdit.Models.SkeletonResolution(InstantEdit.Models.SkeletonResolutionState.Searching, [], Reason: "saved");
        var source = BlenderMotionFixture.Source();
        var capture = source.Capture with { Clip = source.Capture.Clip with { Resolution = captured } };
        var session = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!)
        {
            Source = source with { Capture = capture, Clip = source.Clip with { Resolution = saved }, FileMatched = true },
        };
        session.KeepMatch();
        var kept = session.Source!;
        session.KeepMatch();
        check(ReferenceEquals(kept.Clip.Resolution, saved) && ReferenceEquals(kept.Capture.Clip.Resolution, saved) &&
              ReferenceEquals(session.Source, kept) && ReferenceEquals(session.Fresh(kept), kept),
            "a saved file's own skeleton match stays the clip's and goes into its capture, without churn every frame");
    }

    /// <summary>The layer rows' saved marks: only after a save with layers, a layer as saved is in the file, one changed or added since isn't.</summary>
    private static void SavedMarks(Action<bool, string> check, TimelineDocument doc)
    {
        var editor = new TimelineEditor(doc);
        var layer = doc.Motion[0];
        check(MotionEdits.InSavedFile(layer, editor.History.Saved, layersSaved: false) == null &&
              MotionEdits.InSavedFile(layer, editor.History.Saved, layersSaved: true) == true,
            "no marks without a save with layers; a layer as saved is in the file");
        editor.Commit(doc with { Motion = [layer with { Enabled = false }] });
        var changed = editor.Document.Motion[0];
        check(MotionEdits.InSavedFile(changed, editor.History.Saved, true) == false, "a layer turned off since the save isn't in the file");
        editor.Undo();
        check(MotionEdits.InSavedFile(editor.Document.Motion[0], editor.History.Saved, true) == true, "undoing the change marks it saved again");
        var added = layer with { Key = "m2", Name = "Offset 2" };
        editor.Commit(editor.Document with { Motion = editor.Document.Motion.Add(added) });
        check(MotionEdits.InSavedFile(added, editor.History.Saved, true) == false, "a layer added since the save isn't in the file");
        editor.MarkSaved();
        check(MotionEdits.InSavedFile(added, editor.History.Saved, true) == true && MotionEdits.InSavedFile(changed, editor.History.Saved, true) == false,
            "saving again puts the added layer in the file, and the undone change stays out");
    }

    /// <summary>Live in GPose: the game still plays the clip's own file, so a motion from Blender is always swapped in.</summary>
    private static void Live(Action<bool, string> check)
    {
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.Copies([], [], null, 0, baseDiffers: true) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.Copies([], [], null, 0, baseDiffers: false),
            "Live shows a motion from Blender even without layers or cuts");
        var layered = CutEditsFixture.Doc(100);
        var off = layered.Motion[0] with { Enabled = false };
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.Copies([off], [], null, 0, baseDiffers: true) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.Copies([off], [], null, 0, baseDiffers: false),
            "after a save with layers, Live shows the motion from before with every layer turned off");
        SavedMarks(check, layered);
        short[] original = [0, 3, 5];
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit(original, [0, 3, 5, 7]) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 5, 7, 9], [0, 3, 5]) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 5, 3], [0, 3, 5, 7]),
            "Live takes the playing clip whose tracks begin the motion from Blender's, or the other way round");
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 5, 9], [0, 3, 5]) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([5, 0, 3, 9], [5, 0, 3]) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 9, 5], [0, 3, 5]) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([5, 3, 0], [5, 0, 3]),
            "Live takes a save that left out a track (unticked, or still at the reference) and added its own after, in the clip's order");
        // Saves write their tracks in bone order (since 2026-12-05): Edit again decodes the file from before, which may not be.
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 5, 7], [5, 0, 7, 3]) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 4, 7], [5, 0, 7, 3]) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 4, 5], [0, 3, 5]) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit(original, [0, 5, 3, 7]),
            "Live takes a save in bone order: of a clip out of order, with a bone added among the clip's, or one left out");
        check(!InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 4, 5], [0, 3, 5], partitioned: true) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit([0, 3, 5, 9], [0, 3, 5], partitioned: true) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksMatch([0, 3, 4, 5], [0, 3, 5], [0, 3, 5], partitioned: true) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksMatch([0, 3, 4, 5], [0, 3, 5], []),
            "a partitioned binding keeps its order in a save, so only the clip's order fits it");
        // A motion put in the clip's place leaves a bone the clip tracks at rest, so its bake has no track for it, mid-list.
        short[] own = [3, 1, 7, 0, 4];
        short[] placed = [3, 1, 0, 4, 9];
        check(!InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksFit(own, placed) &&
              InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksMatch(own, placed, own) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksMatch(own, placed, []) &&
              !InstantEdit.Services.Animations.Preview.MotionLiveDisplay.TracksMatch([3, 7, 1], placed, own),
            "Live takes the clip's own file under a motion put in its place that left out one of its tracks");
        check(InstantEdit.Services.Animations.Preview.MotionLiveDisplay.WeightSources(placed, own).SequenceEqual([0, 1, 3, 4, -1]),
            "a copy's tracks take the playing binding's weights by bone");
    }
}
