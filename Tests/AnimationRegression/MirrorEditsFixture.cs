using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Mirror animation in the Timeline: the swap and back as undo steps, whether a clip counts as mirrored over saves and undos, where a
/// held prop goes, where a partner stands, and what the header, the notes and kept edits say of it.
/// </summary>
internal static class MirrorEditsFixture
{
    private const string Clip = "chara/test.pap|0";
    private static readonly SkeletonDescription Body = Armed();
    private static readonly MotionFlip Flip = new(Body);
    private static readonly AtchEntry InRightHand = new("n_buki_r", 1, new Vector3(.02f, .01f, -.03f), new Vector3(.4f, -.7f, 1.1f));

    private static MotionReplacement Mirrored(string hash = "mirror-hash") => new([4, 5], "mirror-print", hash, 1, "", "", null, ReplacementKind.Mirrored);
    private static MotionReplacement Blender() => new([1, 2, 3], "blender-print", "blender-hash", 100, "Walk", "Body", new BlenderMotionReport(4, 1, 0, false), ReplacementKind.Blender);

    public static void Run(Action<bool, string> check)
    {
        Swap(check);
        State(check);
        Prop(check);
        Places(check);
        Shown(check);
        Kept(check);
    }

    private static TimelineDocument Doc()
    {
        var doc = CutEditsFixture.Doc(100);
        return doc with
        {
            Cuts = new MotionCuts(100, [new(0, 40), new(60, 100)], [MotionJoin.ForCut]), ExcludedBones = ["j_ude_a_l", "j_te_r"],
            Motion = [doc.Motion[0] with { Bones = ["j_te_l"], Sync = "abc" }],
        };
    }

    private static void Swap(Action<bool, string> check)
    {
        var editor = new TimelineEditor(Doc());
        var before = editor.Document;
        check(editor.Mirror(Mirrored(), Flip) && MirrorEdits.On(editor.Document) && editor.Document.Replacement is { Before: null, Frames: 100 }, "mirror: the mirrored motion plays in place of the clip's");
        var on = editor.Document;
        check(on.Motion[0].Bones.SequenceEqual(["j_te_r"]) && on.ExcludedBones.SequenceEqual(["j_te_l", "j_ude_a_r"]), "mirror: layers and left out bones change sides with it");
        check(on.Length == before.Length && Equals(on.Cuts, before.Cuts) && on.Events == before.Events && on.MotionLength == before.MotionLength && on.Stretched == before.Stretched,
            "mirror: length, cuts, sounds and effects stay");
        check(on.Motion[0].Sync is { } paused && paused != "abc" && Flip.Layer(on.Motion[0]).Sync == "abc", "mirror: a synced layer waits until both clips are mirrored or neither is");
        check(!editor.Mirror(Mirrored("again"), Flip), "mirror: a mirrored clip isn't mirrored again");

        editor.Undo();
        var undone = ReferenceEquals(editor.Document, before);
        editor.Redo();
        check(undone && ReferenceEquals(editor.Document, on), "mirror: is one undo step");
        check(editor.Unmirror(Flip) && editor.Document.Replacement == null && editor.Document.Motion[0].Bones.SequenceEqual(["j_te_l"]) &&
              editor.Document.ExcludedBones.Order().SequenceEqual(before.ExcludedBones.Order()) && editor.Document.Motion[0].Sync == "abc",
            "mirror: turned off, everything is back on its own side");

        // Over a motion from Blender.
        var replaced = new TimelineEditor(TimelineEdits.ReplaceMotion(CutEditsFixture.Doc(100), Blender() with { Frames = 150 }, false));
        replaced.Mirror(Mirrored(), Flip);
        check(replaced.Document is { MotionLength: 150, Stretched: false, Replacement: { Frames: 150, Before.Hash: "blender-hash" } }, "mirror: a motion from Blender is mirrored at its own length");
        check(replaced.Unmirror(Flip) && replaced.Document.Replacement?.Hash == "blender-hash", "mirror: turned off, the motion from Blender plays again");
        replaced.Mirror(Mirrored(), Flip);
        check(replaced.DropReplacement(Flip) && replaced.Document is { Replacement: null, Length: 100 }, "mirror: removing the motion from Blender plays the clip's own again");

        var face = new TimelineEditor(TimelineFace.Open(CutEditsFixture.Doc(100), 0, 60, 100));
        check(!face.Mirror(Mirrored(), Flip), "mirror: a face isn't mirrored");
    }

    private static void State(Action<bool, string> check)
    {
        var state = new MirrorState();
        var plain = Doc();
        var on = MirrorEdits.Mirror(plain, Mirrored(), Flip);
        check(!state.Of(Clip, plain, "file") && state.Of(Clip, on, "file"), "mirror state: on with Mirror animation");
        check(state.Of(Clip, plain, "saved"), "mirror state: a clip saved mirrored still plays mirrored");
        check(!state.Of(Clip, MirrorEdits.Mirror(plain, Mirrored("back"), Flip), "saved"), "mirror state: mirrored again after the save, it plays as it first did");
        check(state.Of(Clip, plain, "saved") && state.Of(Clip, plain, "saved twice"), "mirror state: another save keeps it");
        check(state.Of(Clip, plain, "saved") && !state.Of(Clip, plain, "file"), "mirror state: undoing the saves brings each file's own back");

        state = new MirrorState();
        _ = state.Of(Clip, plain, "file");
        _ = state.Of(Clip, on, "file");
        var blender = TimelineEdits.ReplaceMotion(on, Blender(), false);
        check(state.Of(Clip, blender, "file"), "mirror state: a motion made in Blender from the mirrored one is mirrored too");
        check(state.Of(Clip, on, "file") && !state.Of(Clip, plain, "file") && state.Of(Clip, blender, "file"), "mirror state: undo and redo go back and forth");
        check(!state.Of(Clip, MirrorEdits.Mirror(blender, Mirrored("of blender"), Flip), "file"), "mirror state: that motion mirrored plays the first way round");
        check(!state.Of("chara/other.pap|0", plain, "other"), "mirror state: another clip starts over");
        check(new MirrorState().Of(Clip, on, "file"), "mirror state: kept edits come back mirrored");
    }

    private static void Prop(Action<bool, string> check)
    {
        var summon = CutEditsFixture.Find(CutEditsFixture.Doc(100), "t2")! with
        {
            Key = "t9", Magic = "C198", Lane = TimelineLane.Prop, Group = "g1",
            Values = ImmutableDictionary<string, double>.Empty.Add("Model", 9001).Add("SummonId", 0),
        };
        var plain = Doc() with { Events = Doc().Events.Add(summon) };
        (AtchEntry, TimelinePropPlace)? Attach(TimelineEvent ev) => (InRightHand, ev.Place ?? new TimelinePropPlace(1, false, null, Vector3.Zero, Vector3.Zero, 1));

        check(MirrorEdits.Stayed(plain, Flip, Attach).Count == 0, "mirror prop: nothing to move while the clip isn't mirrored");
        var on = MirrorEdits.Mirror(plain, Mirrored(), Flip);
        var stayed = MirrorEdits.Stayed(on, Flip, Attach);
        check(stayed is [{ Bone: "n_buki_r", Mirrored.Bone: "n_buki_l" }], "mirror prop: a prop in the right hand stayed behind");
        check(MirrorEdits.Stayed(on, Flip, _ => null).Count == 0 && MirrorEdits.Stayed(on, Flip, _ => (InRightHand with { Bone = "j_kao" }, Attach(summon)!.Value.Item2)).Count == 0,
            "mirror prop: one with an unknown spot, or on the head, isn't named");

        // The prop as the mirrored clip shows it is the reflection of the prop as the clip showed it.
        var clip = FlipFixture.Moving(Body);
        var flipped = Flip.Clip(clip);
        var (right, left) = (Body.Bones.ToList().FindIndex(bone => bone.Name == "n_buki_r"), Body.Bones.ToList().FindIndex(bone => bone.Name == "n_buki_l"));
        foreach (var place in new[] { new TimelinePropPlace(1, false, null, Vector3.Zero, Vector3.Zero, 1), new TimelinePropPlace(1, true, null, new Vector3(.05f, 0, .1f), new Vector3(1, .5f, -2), 1.5f) })
        {
            var moved = MirrorEdits.Stayed(on, Flip, _ => (InRightHand, place))[0].Mirrored;
            var worst = 0f;
            for (var i = 0; i < clip.Samples; i += 10)
            {
                var (was, now) = (FlipFixture.Model(clip, i)[right], FlipFixture.Model(flipped, i)[left]);
                var (a, b) = (PropPlaceGizmo.Matrix(was.Position, was.Rotation, InRightHand, place), PropPlaceGizmo.Matrix(now.Position, now.Rotation, InRightHand, moved));
                // The prop's own sides aren't mirrored: its points on the plane between them land on their reflections.
                foreach (var point in new[] { Vector3.Zero, Vector3.UnitY, Vector3.UnitZ })
                    worst = MathF.Max(worst, Vector3.Distance(MotionMirror.Position(Vector3.Transform(point, a)), Vector3.Transform(point, b)));
            }
            check(worst < 1e-3f && moved.Size == place.Size && moved.OwnState == place.OwnState, $"mirror prop: in the left hand it is held as it was in the right ({worst * 1000:0.000} mm off)");
        }

        var editor = new TimelineEditor(on);
        check(editor.MirrorProps(stayed) && TimelineEdits.Find(editor.Document, "t9")!.Place?.Bone == "n_buki_l" && MirrorEdits.Stayed(editor.Document, Flip, Attach).Count == 0,
            "mirror prop: moved, it isn't named again");
        editor.Undo();
        check(ReferenceEquals(editor.Document, on), "mirror prop: moving it is one undo step");
        editor.Redo();
        check(editor.Unmirror(Flip) && TimelineEdits.Find(editor.Document, "t9")!.Place == null, "mirror prop: turning the mirror off puts it back");
    }

    private static void Places(Action<bool, string> check)
    {
        var (one, two) = (new Guid("7d0b3f52-6a1e-4c8b-9d47-2f5a1c0e8b63"), new Guid("c2a94e17-0f3d-4b56-8e21-7b6d5f3a9c08"));
        var at = new Dictionary<Guid, (Vector3 Offset, float Yaw)> { [one] = (new Vector3(.4f, 0, .6f), 1), [two] = (new Vector3(-1, 0, 0), -.5f) };
        var refused = false;
        var asked = 0;
        var places = new MirrorPlaces(preset => at.TryGetValue(preset, out var spot) ? spot : null, (preset, offset, yaw) =>
        {
            asked++;
            if (refused)
                return false;
            at[preset] = (offset, yaw);
            return true;
        });
        bool Across(Guid preset) => preset == one ? at[one].Offset.X < 0 && at[one].Yaw == -1 : at[two].Offset.X > 0;

        places.Update(false, [(one, false), (two, false)]);
        places.Update(true, [(one, null), (two, false)]);
        check(!Across(one) && !Across(two), "mirror places: with only you mirrored, everyone stays");
        places.Update(true, [(one, true), (two, false)]);
        check(Across(one) && !Across(two) && at[one].Offset.Z == .6f, "mirror places: a partner mirrored with you stands on your other side");
        places.Update(true, [(one, false), (two, false)]);
        places.Update(true, [(one, true), (two, false)]);
        check(Across(one), "mirror places: an undo and redo on one clip leaves the partner there");
        places.Update(false, [(one, true), (two, false)]);
        places.Update(false, [(one, false), (two, false)]);
        check(!Across(one) && at[one] == (new Vector3(.4f, 0, .6f), 1f), "mirror places: with neither mirrored the partner is back");

        // Kept edits or a scene that came back mirrored, with the partner where it was then.
        places.Forget(one);
        places.Update(true, [(one, true), (two, false)]);
        check(!Across(one), "mirror places: a partner first seen mirrored stands right already");
        places.Update(false, [(one, false), (two, false)]);
        check(Across(one), "mirror places: and goes to the other side once neither is mirrored");

        refused = true;
        asked = 0;
        for (var i = 0; i < 5; i++)
            places.Update(true, [(one, true), (two, true)]);
        check(asked == 2, "mirror places: a refused move isn't asked for every frame");

        check(MirrorEdits.Placed(Vector3.Zero, 0) == null && MirrorEdits.Placed(new Vector3(0, 0, 1), MathF.PI) == null && MirrorEdits.Placed(new Vector3(0, 0, 1), 1) is { Yaw: -1 },
            "mirror places: a partner right in front of you or on your spot stays there");
    }

    private static void Shown(Action<bool, string> check)
    {
        var doc = Doc();
        var own = MirrorEdits.Mirror(doc, Mirrored(), Flip);
        var still = new MotionReplacement([1], "p", "h", 100, AnimationEditService.StillPoseFrame(12), "", null, ReplacementKind.Still);
        var overStill = MirrorEdits.Mirror(doc with { Replacement = still }, Mirrored(), Flip);
        check(!TimelineWindowViews.ReplacementShown(own, false) && TimelineWindowViews.ReplacementShown(overStill, false),
            "mirror: the header box names only what the clip plays instead of its own motion");
        check(own.Replacement is { Still: false } && overStill.Replacement is { Still: true } && PoseKeyOptions.Grounds(overStill) && !PoseKeyOptions.Grounds(own), "mirror: a mirrored still pose is still one");
        check(AnimationBakeRules.NewMotion(own), "mirror: a mirrored clip saves as a new motion");
    }

    private static void Kept(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ie-mirror-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            var clip = new AnimationClip("chara/human/c0801/animation/a0001/bt_common/emote/wave.pap", "cbem_wave", 0, 1, 0, "chara/test.sklb");
            var capture = new AnimationCapture("wave", 1, 1, Guid.NewGuid(), "Test", "Wave", clip, null, [clip.GamePath], [], DateTime.UtcNow, true);
            var places = ImmutableDictionary<string, TimelinePropPlace?>.Empty.Add("t2", null).Add("t3", new TimelinePropPlace(1, false, "j_te_r", Vector3.UnitX, Vector3.Zero, 1));
            var doc = MirrorEdits.Mirror(Doc() with { Replacement = Blender() }, Mirrored(), Flip);
            doc = doc with { Replacement = doc.Replacement! with { Places = places } };
            store.SaveAutosave(new TimelineAutosave(capture, false, "file", null, doc, [], [], DateTime.UtcNow));
            check(store.LoadAutosave()?.Restored.Replacement is { Kind: ReplacementKind.Mirrored, Pap: [4, 5], Before: { Kind: ReplacementKind.Blender, Pap: [1, 2, 3], Report.FromBlender: 4 }, Places: { Count: 2 } back } &&
                  back["t2"] == null && back["t3"] == places["t3"], "mirror: kept edits come back with what they mirrored and where the props were");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>The mirror rig with the bones that hold a weapon or prop, each side turned its own way.</summary>
    private static SkeletonDescription Armed()
    {
        var body = FlipFixture.Rig();
        var bones = body.Bones.ToList();
        foreach (var (side, turn) in new[] { ("l", 20f), ("r", 160f) })
            bones.Add(new("n_buki_" + side, (short)bones.FindIndex(bone => bone.Name == "j_te_" + side), 0,
                new BoneTransform(new Vector3(.05f, -.02f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, turn * MathF.PI / 180), Vector3.One)));
        return body with { Fingerprint = "flip-armed", Bones = [.. bones] };
    }
}
