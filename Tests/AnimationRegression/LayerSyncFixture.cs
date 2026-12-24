using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Layers synced across two actors' clips (<see cref="LayerSync"/>): a change on either side reaches the other as one undo step,
/// clips of different lengths keep a whole-clip layer whole, a busy side catches up later, twins that differ when first seen wait
/// for an edit (also after a clip is read again), frame cuts and retimes stay on their own clip, and in-clip copies never share the sync id.
/// </summary>
internal static class LayerSyncFixture
{
    public static void Run(Action<bool, string> check)
    {
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Sync: "s1");
        var longDoc = new TimelineDocument(100, 100, null, [], 1) { Motion = [layer], NextMotionKey = 2 };

        var duplicated = MotionEdits.Duplicate(longDoc, "m1", out var copyKey);
        var pasted = MotionEdits.Paste(longDoc, [layer], 100, out var pastedKeys, out _);
        check(MotionEdits.Find(duplicated, copyKey)?.Sync == null && MotionEdits.Find(pasted, pastedKeys[0])?.Sync == null,
            "a duplicated or pasted layer never shares the original's sync id");

        var shortDoc = MotionEdits.Paste(new TimelineDocument(60, 60, null, [], 1), [layer], 100, out var twinKeys, out _);
        shortDoc = MotionEdits.SetSync(shortDoc, twinKeys[0], "s1");
        var a = new TimelineEditor(longDoc);
        var b = new TimelineEditor(shortDoc);
        var you = new WorkspaceKey(null);
        var partner = new WorkspaceKey(Guid.Parse("6f1c2b7e-93d4-4a85-b0e2-5d7a91c3f048"));
        var sync = new LayerSync();
        void Update(bool bSettled = true) => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, bSettled)], you);
        MotionLayer A() => a.Document.Motion[0];
        MotionLayer B() => b.Document.Motion[0];

        Update();
        check(a.History.UndoCount == 0 && b.History.UndoCount == 0, "twins seen together the first time change nothing");

        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .5f }));
        Update();
        check(B().Amount == .5f && B().End == 60 && B().Key == twinKeys[0] && B().Sync == "s1" && b.History.UndoCount == 1,
            "a change on one clip reaches the twin as one undo step, its whole-clip span fitted to the shorter clip");
        Update();
        check(a.History.UndoCount == 1 && b.History.UndoCount == 1, "a synced change isn't sent back");

        b.Commit(MotionEdits.Replace(b.Document, B() with { Amount = .25f, Name = "Shared" }));
        Update();
        check(A().Amount == .25f && A().Name == "Shared" && A().End == 100, "a change on the shorter clip keeps the longer clip's layer whole");

        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .75f }));
        Update(bSettled: false);
        check(B().Amount == .25f, "a busy side isn't changed");
        Update();
        check(B().Amount == .75f, "a busy side catches up once it is settled");

        b.Undo();
        Update();
        check(B().Amount == .25f && A().Amount == .25f, "an undo on one side reaches the other");

        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .9f, Sync = null }));
        a.Commit(MotionEdits.SetSync(a.Document, "m1", "s1"));
        var fresh = new LayerSync();
        fresh.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        check(A().Amount == .9f && B().Amount == .25f, "twins that differ when first seen wait for an edit");

        // A save or an undone save reads the clip again into the same editor, maybe with its unsaved layers carried back as a step.
        var older = MotionEdits.Replace(b.Document, B() with { Amount = .1f });
        var undos = a.History.UndoCount;
        b.Reset(older);
        b.Commit(MotionEdits.Replace(b.Document, B() with { Amount = .15f }));
        fresh.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        check(A().Amount == .9f && B().Amount == .15f && a.History.UndoCount == undos, "a clip read again into its editor is seen for the first time again");
        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .6f }));
        fresh.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        check(B().Amount == .6f, "after a clip is read again the next edit syncs");

        Spans(check, you, partner);
        Weights(check, you, partner);
        Drag(check, you, partner);
        Bodies(check, you, partner);
        LoopPoses(check, you, partner);
        Cuts(check, you, partner);
        Follows(check, you, partner);
        Tips(check, you, partner);
        OneSide(check, you, partner);
        StrokeSounds(check, you, partner);
        Journal(check);
    }

    /// <summary>A stroke sound goes on the clip it was chosen for: a synced change of a penetration layer leaves each clip its own.</summary>
    private static void StrokeSounds(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var third = Guid.Parse("c4a1e6f2-7b35-4d98-8e0c-2f6d9b1a5370");
        MotionLayer Layer(string? sound) => new("m1", MotionLayerKind.Penetration, "Penetration: Partner", 0, 50, 0, 0, 1, PoseComponents.None,
            MotionInterpolation.Linear, Sync: "s12", Penetration: new MotionPenetration(PenetrationRole.Giving, PenetrationTarget.Vagina, third,
                "chara/test.pap", 0, Sound: sound != null ? new StrokeSound(sound) : null));
        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Layer("sound/test/ring.scd")], NextMotionKey = 2 });
        var b = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Layer(null)], NextMotionKey = 2 });
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        Update();
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .5f }));
        Update();
        check(b.Document.Motion[0] is { Amount: .5f, Penetration.Sound: null }, "a synced change of a penetration layer brings no stroke sound to the twin");
        b.Commit(MotionEdits.Replace(b.Document, b.Document.Motion[0] with { Amount = .3f }));
        Update();
        check(a.Document.Motion[0] is { Amount: .3f, Penetration.Sound.Path: "sound/test/ring.scd" }, "a change from the twin keeps this clip's stroke sound");
    }

    /// <summary>A synced layer whose twin's clip isn't open (closed, or another clip open there) keeps its sync through an edit, with no extra undo step.</summary>
    private static void OneSide(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Sync: "s11");
        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [layer], NextMotionKey = 2 });
        var sync = new LayerSync();
        sync.Update([new SyncSide(you, a, true)], you);
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .5f }));
        sync.Update([new SyncSide(you, a, true)], you);
        sync.Update([new SyncSide(you, a, true)], you);
        check(a.Document.Motion[0] is { Sync: "s11", Amount: .5f } && a.History.UndoCount == 1,
            "an edit on a synced layer whose twin's clip is closed keeps its sync, one undo step");

        // The partner's workspace has another clip open, without the twin.
        var other = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1));
        void Both() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, other, true)], you);
        Both();
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .25f }));
        Both();
        Both();
        check(a.Document.Motion[0] is { Sync: "s11", Amount: .25f } && a.History.UndoCount == 2 && other.History.UndoCount == 0,
            "an edit on a synced layer while the twin's workspace shows another clip keeps its sync, one undo step");
    }

    /// <summary>
    /// Frame cuts and retimes stay on their own clip: the twin doesn't move, the sync stays, and a later change reaches the twin with
    /// its own span and keys. Undo and redo of a cut leave the twin too.
    /// </summary>
    private static void Cuts(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        static MotionKey Key(int frame) =>
            new(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, .2f), Vector3.One)));
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Keys: [Key(10), Key(50), Key(80)], Sync: "s7");
        var inside = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 2", 10, 25, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, Sync: "s8");
        TimelineDocument Doc() => new(100, 100, null, [], 1) { Motion = [layer, inside], NextMotionKey = 3 };
        var a = new TimelineEditor(Doc());
        var b = new TimelineEditor(Doc());
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        MotionLayer A() => a.Document.Motion[0];
        MotionLayer B() => b.Document.Motion[0];
        static IEnumerable<int> Frames(MotionLayer layer) => layer.Keys.Select(key => key.Frame);
        bool Untouched() => b.History.UndoCount == 0 && ReferenceEquals(b.Document, b.History.Saved);
        Update();

        a.Commit(CutEdits.RemoveRange(a.Document, 0, 30, out _));
        Update();
        var cut = a.Document.Length == 70 && A() is { Start: 0, End: 70, Sync: "s7" } && Frames(A()).SequenceEqual([20, 50]) && a.Document.Motion.Length == 1;
        check(cut && Untouched() && b.Document.Motion.Length == 2 && b.Document.Motion[1].Sync == "s8",
            "a frame cut on one clip moves and deletes its own layers only; the twins stay, still synced");
        a.Undo();
        Update();
        var undone = a.Document.Length == 100 && Frames(A()).SequenceEqual([10, 50, 80]);
        a.Redo();
        Update();
        check(undone && a.Document.Length == 70 && Untouched(), "undo and redo of a cut leave the twin");

        a.Commit(CutEdits.StretchPart(a.Document, 0, 30, out _));
        Update();
        check(a.Document.Length == 100 && !Frames(A()).SequenceEqual([20, 50]) && Untouched(), "a retime on one clip leaves the twin");

        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .5f }));
        Update();
        check(B() is { Amount: .5f, Start: 0, End: 100, Sync: "s7" } && Frames(B()).SequenceEqual([10, 50, 80]) && b.History.UndoCount == 1,
            "a later change on the cut clip reaches the twin with its own span and keys");
    }

    /// <summary>A link or a look at an actor isn't copied or synced onto that actor's own clip, where it would follow itself.</summary>
    private static void Follows(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var other = new WorkspaceKey(Guid.Parse("b3e7d2a1-5c84-4f6e-9a20-7d1c4e8f6b35"));
        MotionLayer Link(Guid? to) => new("m1", MotionLayerKind.Link, "Link 1", 0, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Link: new MotionLink("j_te_r", to, "j_te_l", "chara/test.pap", 0));
        MotionLayer Look(MotionLookPartner? to) => new("m1", MotionLayerKind.LookAt, "Look at 1", 0, 50, 0, 0, 1, PoseComponents.Rotation,
            MotionInterpolation.Linear, Look: new MotionLook(to != null ? "j_kao" : null, Partner: to));
        check(LayerShare.PointsAt(Link(partner.Preset), partner) && !LayerShare.PointsAt(Link(partner.Preset), other) &&
              LayerShare.PointsAt(Link(null), you) && !LayerShare.PointsAt(Link(null), partner),
            "a link points at its partner, and a partner's link to you at you");
        check(LayerShare.PointsAt(Look(new MotionLookPartner(partner.Preset, "chara/test.pap", 0)), partner) &&
              LayerShare.PointsAt(Look(new MotionLookPartner(null, "chara/test.pap", 0)), you) &&
              !LayerShare.PointsAt(Look(null), you) && !LayerShare.PointsAt(Look(null), partner),
            "a look at a partner's bone points at that partner; a look at spots at no one");

        // Re-pointing a synced layer at the twin's own actor: the twin would follow itself, so the pair stops syncing and the twin keeps its own.
        TimelineEditor Holding(MotionLayer layer) => new(new TimelineDocument(50, 50, null, [], 1) { Motion = [layer with { Sync = "s10" }], NextMotionKey = 2 });
        void Repoint(MotionLayer was, MotionLayer to, string what)
        {
            var a = Holding(was);
            var b = Holding(was);
            var sync = new LayerSync();
            void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
            Update();
            a.Commit(MotionEdits.Replace(a.Document, to with { Sync = "s10" }));
            Update();
            Update();
            check(MotionEdits.Same(b.Document.Motion[0], was with { Sync = null }) && b.Document.Motion[0].Sync == null && a.Document.Motion[0] is { Sync: null } kept &&
                  MotionEdits.Same(kept, to with { Sync = null }), what);
        }
        Repoint(Link(other.Preset), Link(partner.Preset), "a synced link re-pointed at the twin's actor stops syncing; the twin keeps its own link");
        MotionLayer Pin(MotionLookPartner to) => new("m1", MotionLayerKind.Pin, "Pin 1", 0, 50, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position,
            MotionInterpolation.Linear, Pins: [new MotionPin("j_te_l", RelativeTo: "j_sebo_a", Partner: to)]);
        Repoint(Pin(new(other.Preset, "chara/test.pap", 0)), Pin(new(partner.Preset, "chara/test.pap", 0)),
            "a synced pin layer pinned to the twin's actor stops syncing; the twin keeps its own pin");
    }

    /// <summary>A hand shape's fingertip check is of its own actor's hands: a copy comes unchecked, and a synced change leaves the twin's.</summary>
    private static void Tips(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        MotionLayer Hand(bool tips) => new("m1", MotionLayerKind.Fix, "Hand shape", 0, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Fix: new MotionFix(MotionFixKind.HandShape, Hand: new MotionHand(MotionHandSide.Right, "fist", Tips: tips)), Sync: "s9");
        var sent = LayerShare.Paste(new TimelineDocument(50, 50, null, [], 1), Hand(true), 50, partner, out var keys, out _);
        check(MotionEdits.Find(sent, keys[0])?.Fix?.Hand is { Tips: false, Shape: "fist" }, "a hand shape sent to another actor comes with its fingertips unchecked");

        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Hand(true)], NextMotionKey = 2 });
        var b = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Hand(false)], NextMotionKey = 2 });
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        Update();
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .5f }));
        Update();
        check(b.Document.Motion[0] is { Amount: .5f, Fix.Hand.Tips: false }, "a synced change leaves the twin's fingertip check");
        b.Commit(MotionEdits.Replace(b.Document, b.Document.Motion[0] with { Amount = .3f }));
        Update();
        check(a.Document.Motion[0] is { Amount: .3f, Fix.Hand.Tips: true }, "a change from the twin keeps this clip's fingertip check");
    }

    /// <summary>
    /// A shorter twin's cut weight points and fades never reach the longer clip: a value change leaves them, and a point added on
    /// the shorter clip joins the longer clip's points past it.
    /// </summary>
    private static void Weights(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        ImmutableArray<MotionWeight> points = [new(20, 1), new(50, .5f), new(80, .2f), new(90, 0)];
        var part = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 20, 90, 10, 35, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Weights: points, Sync: "s5");
        var a = new TimelineEditor(new TimelineDocument(100, 100, null, [], 1) { Motion = [part], NextMotionKey = 2 });
        var b = new TimelineEditor(MotionEdits.SetSync(MotionEdits.Paste(new TimelineDocument(60, 60, null, [], 1), [part], 100, out var keys, out _), keys[0], "s5"));
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        MotionLayer A() => a.Document.Motion[0];
        MotionLayer B() => b.Document.Motion[0];
        Update();
        var cut = B() is { End: 60, FadeOut: < 35 } && B().Weights.Length == 2;
        b.Commit(MotionEdits.Replace(b.Document, B() with { Amount = .5f }));
        Update();
        check(cut && A() is { Amount: .5f, FadeIn: 10, FadeOut: 35 } && A().Weights.SequenceEqual(points),
            "a value change on the shorter clip keeps the longer clip's weight points and fades");
        b.Commit(MotionEdits.Replace(b.Document, B() with { Weights = [B().Weights[0], new(40, .7f), B().Weights[1]] }));
        Update();
        check(A().Weights.Select(point => point.Frame).SequenceEqual([20, 40, 50, 80, 90]),
            "a weight point added on the shorter clip joins the longer clip's points past it");
    }

    /// <summary>A Match startup to loop layer synced before these stopped syncing keeps each clip's own loop pose.</summary>
    private static void LoopPoses(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        static MotionFix Match(float x, int fade)
        {
            var pose = ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", new BoneTransform(new Vector3(x, 0, 0), Quaternion.Identity, Vector3.One));
            return new MotionFix(MotionFixKind.MatchLoop, pose, pose, fade);
        }
        MotionLayer Layer(MotionFix fix) => new("m1", MotionLayerKind.Fix, "Match startup to loop", 40, 50, 0, 0, 1, PoseComponents.Rotation,
            MotionInterpolation.Linear, Fix: fix, Sync: "s6");
        var (mine, theirs) = (Match(1, 5), Match(2, 7));
        check(!LayerShare.Shareable(Layer(mine)), "a Match startup to loop layer isn't offered to another actor's clip");

        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Layer(mine)], NextMotionKey = 2 });
        var b = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [Layer(theirs)], NextMotionKey = 2 });
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        MotionLayer A() => a.Document.Motion[0];
        MotionLayer B() => b.Document.Motion[0];
        Update();
        a.Commit(MotionEdits.Replace(a.Document, A() with { Amount = .5f }));
        Update();
        check(B().Amount == .5f && ReferenceEquals(B().Fix!.LoopFirst, theirs.LoopFirst) && B().Fix!.Fade == 7,
            "a synced change leaves the twin's loop pose");
        b.Commit(MotionEdits.SetLoopPose(b.Document, "m1", Match(3, 6)));
        Update();
        check(ReferenceEquals(A().Fix!.LoopFirst, mine.LoopFirst) && A().Fix!.Fade == 5 && a.History.UndoCount == 1,
            "reading the loop again on one clip leaves the other clip's loop pose");
    }

    /// <summary>A Fix clipping layer's measured body stays yours: a copy or a synced change reaches a partner's clip unmeasured.</summary>
    private static void Bodies(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var body = new ClipBody(ClipBody.CurrentVersion, [], null, Vector3.One, []);
        var layer = new MotionLayer("m1", MotionLayerKind.Fix, "Fix clipping", 0, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Fix: new MotionFix(MotionFixKind.Clipping, Clip: ClipChecks.All, Gap: .003f, Body: body), Sync: "s4");
        var empty = new TimelineDocument(50, 50, null, [], 1);
        var sent = LayerShare.Paste(empty, layer, 50, partner, out var keys, out _);
        var mine = LayerShare.Paste(empty, layer, 50, you, out var myKeys, out _);
        check(MotionEdits.Find(sent, keys[0])?.Fix is { Kind: MotionFixKind.Clipping, Body: null } &&
              ReferenceEquals(MotionEdits.Find(mine, myKeys[0])?.Fix?.Body, body),
            "a Fix clipping layer sent to a partner comes unmeasured, to you measured");

        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [layer], NextMotionKey = 2 });
        var b = new TimelineEditor(MotionEdits.SetSync(sent, keys[0], "s4"));
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        MotionLayer A() => a.Document.Motion[0];
        MotionLayer B() => b.Document.Motion[0];
        Update();
        b.Commit(MotionEdits.Replace(b.Document, B() with { Fix = B().Fix! with { Gap = .01f } }));
        Update();
        check(A().Fix is { Gap: .01f } && ReferenceEquals(A().Fix!.Body, body) && B().Fix!.Body == null,
            "a partner's synced change reaches you and keeps your measured body");
        a.Commit(MotionEdits.Replace(a.Document, A() with { Fix = A().Fix! with { Body = body with { } } }));
        Update();
        check(B().Fix!.Body == null && b.History.UndoCount == 1, "measuring again leaves the partner's twin unmeasured");
    }

    /// <summary>A layer over part of a longer clip keeps its span on both sides when only its values change.</summary>
    private static void Spans(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var part = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 20, 90, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Sync: "s2");
        var a = new TimelineEditor(new TimelineDocument(100, 100, null, [], 1) { Motion = [part], NextMotionKey = 2 });
        var b = new TimelineEditor(MotionEdits.SetSync(MotionEdits.Paste(new TimelineDocument(60, 60, null, [], 1), [part], 100, out var keys, out _), keys[0], "s2"));
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, true), new SyncSide(partner, b, true)], you);
        Update();
        b.Commit(MotionEdits.Replace(b.Document, b.Document.Motion[0] with { Amount = .5f }));
        Update();
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .3f }));
        Update();
        check(a.Document.Motion[0] is { Start: 20, End: 90, Amount: .3f } && b.Document.Motion[0] is { Start: 20, End: 60, Amount: .3f },
            "a change that leaves the span alone keeps each side's own span");
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Start = 10, End = 40 }));
        Update();
        check(b.Document.Motion[0] is { Start: 10, End: 40 }, "a span change reaches the twin");
    }

    /// <summary>A slider drag reaches the twin once, when it ends.</summary>
    private static void Drag(Action<bool, string> check, WorkspaceKey you, WorkspaceKey partner)
    {
        var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 50, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Sync: "s3");
        var a = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [layer], NextMotionKey = 2 });
        var b = new TimelineEditor(new TimelineDocument(50, 50, null, [], 1) { Motion = [layer], NextMotionKey = 2 });
        var sync = new LayerSync();
        void Update() => sync.Update([new SyncSide(you, a, !a.History.InGesture), new SyncSide(partner, b, true)], you);
        Update();
        a.BeginFieldEdit();
        foreach (var amount in new[] { .8f, .6f, .4f })
        {
            a.Change(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = amount }));
            Update();
        }
        var during = b.Document.Motion[0].Amount;
        a.EndFieldEdit();
        Update();
        check(during == 1 && b.Document.Motion[0].Amount == .4f && b.History.UndoCount == 1, "a slider drag reaches the twin once, as one undo step, when it ends");
    }

    /// <summary>The sync id is saved with the layer, so Edit again syncs again.</summary>
    private static void Journal(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-layer-sync-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_loop.pap", "pose06_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var layer = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 42, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
                Sync: "0f4d6c2a8b9e4f17a3c5d1e2b7f80a96");
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(true, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 1 && loaded[0].Sync == layer.Sync, "a journal keeps a layer's sync id");
        }
        finally { Directory.Delete(temp, true); }
    }
}
