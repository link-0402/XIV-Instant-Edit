using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A bending prop's view: its layers shown as a document of their own, an editor on a lens onto its owner's history so every
/// edit is one step there, and the rows such a view lays out.
/// </summary>
internal static class PropViewFixture
{
    private const ushort Set = 1912;

    public static void Run(Action<bool, string> check)
    {
        try { Projection(check); }
        catch (Exception ex) { check(false, $"prop view projection: {ex.GetType().Name}: {ex.Message}"); }
        try { Lens(check); }
        catch (Exception ex) { check(false, $"prop view lens: {ex.GetType().Name}: {ex.Message}"); }
        try { Rows(check); }
        catch (Exception ex) { check(false, $"prop view rows: {ex.GetType().Name}: {ex.Message}"); }
        try { Guard(check); }
        catch (Exception ex) { check(false, $"prop view guard: {ex.GetType().Name}: {ex.Message}"); }
        try { Views(check); }
        catch (Exception ex) { check(false, $"prop view views: {ex.GetType().Name}: {ex.Message}"); }
        try { ActorRows(check); }
        catch (Exception ex) { check(false, $"prop view actor rows: {ex.GetType().Name}: {ex.Message}"); }
        try { Chrome(check); }
        catch (Exception ex) { check(false, $"prop view chrome: {ex.GetType().Name}: {ex.Message}"); }
        try { Layers(check); }
        catch (Exception ex) { check(false, $"prop view layers: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// What a prop's layers can be: the kinds a prop holds and its link to its character's bone, naming bones it has. The door every
    /// edit of the view goes through, the paste that brings only those, the link's add, the bones a layer works on and the link's texts.
    /// </summary>
    private static void Layers(Action<bool, string> check)
    {
        MotionLayer Of(MotionLayerKind kind, string key = "m9") => PropMotionFixture.Layer(key, kind);
        var ownerLink = Of(MotionLayerKind.Link) with { Bones = [], Link = new MotionLink("ring_a", null, "j_te_r", string.Empty, 0, Owner: true) };
        var partnerLink = Of(MotionLayerKind.Link) with
        {
            Bones = [], Link = new MotionLink("ring_a", Guid.Parse("5d0c7a3e-91b2-4f6e-a8d4-2c7f13e9b640"), "j_te_r", "chara/dance.pap", 0),
        };
        MotionLayerKind[] holds = [MotionLayerKind.Pose, MotionLayerKind.Offset, MotionLayerKind.Swing, MotionLayerKind.Noise, MotionLayerKind.Smooth];
        check(Enum.GetValues<MotionLayerKind>().Where(kind => kind != MotionLayerKind.Link).All(kind => PropMotions.Takes(Of(kind)) == holds.Contains(kind)) &&
              PropMotions.Takes(ownerLink) && !PropMotions.Takes(partnerLink) && PropMotions.Takes(Of(MotionLayerKind.Offset) with { Timing = new MotionKeyTiming() }),
            "a prop holds poses, offsets (Motion keys too), swings, noises, smooth motions and links to its character's bone");

        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var view = PropMotions.Project(doc, Set);
        check(ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [Of(MotionLayerKind.Pin)] }, null, null, null, out var kindRefused), doc) && kindRefused != null &&
              ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [partnerLink] }), doc) &&
              PropMotions.Of(PropMotions.Merge(doc, view with { Motion = [ownerLink] }), Set) is { Layers: [{ Link.Owner: true }] },
            "an edit of the view that adds a layer a prop can't hold merges as no edit, with why; a link to its character goes in");

        var bones = new Dictionary<string, int>(StringComparer.Ordinal) { ["n_root"] = 0, ["n_hara"] = 1, ["ring_a"] = 2, ["ring_b"] = 3 };
        var body = Of(MotionLayerKind.Pose) with { Bones = ["j_kosi"] };
        check(ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [body] }, bones, null, null, out var boneRefused), doc) &&
              boneRefused?.Contains(AnimationPresentation.BoneName("j_kosi"), StringComparison.Ordinal) == true &&
              ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [ownerLink with { Link = ownerLink.Link! with { Bone = "j_kosi" } }] }, bones, null, null, out _), doc) &&
              !ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [body] }), doc) &&
              !ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [Of(MotionLayerKind.Pose), ownerLink] }, bones, null, null, out var fine), doc) && fine == null,
            "a layer naming a bone the prop lacks is refused once the prop's bones are known, as its save would refuse it");

        var bad = PropMotions.With(doc, Set, new PropMotion(PropBase.Follows, [body]));
        var badView = PropMotions.Project(bad, Set);
        check(!ReferenceEquals(PropMotions.Merge(bad, badView with { Motion = [badView.Motion[0] with { Start = 5 }] }, bones, null, null, out var moved), bad) && moved == null &&
              PropMotions.Merge(bad, badView with { Motion = [] }, bones, null, null, out _).PropMotion.IsEmpty &&
              ReferenceEquals(PropMotions.Merge(bad, badView with { Motion = [badView.Motion[0] with { Bones = ["j_kosi", "j_sebo_a"] }] }, bones, null, null, out _), bad),
            "a layer that names a bone the prop lost can still be edited and deleted, but gains no other bone it lacks");

        var keyed = PropMotions.Project(doc with { NextMotionKey = 7 }, Set);
        var linked = MotionEdits.AddOwnerLink(keyed, "ring_a", "n_buki_l", out var linkKey, out var linkError);
        check(linkError == null && linkKey == "m7" && linked.NextMotionKey == 8 && MotionEdits.Find(linked, linkKey) is
              {
                  Kind: MotionLayerKind.Link, Start: 0, End: 60,
                  Link: { Owner: true, Partner: null, PartnerClip: "", Bone: "ring_a", PartnerBone: "n_buki_l", KeepOffset: true },
              },
            "a prop's Link layer covers the whole clip, its bone following the character's at a kept distance, keyed from the document's counter");
        check(ReferenceEquals(MotionEdits.AddOwnerLink(linked, "ring_a", "n_buki_l", out var again, out var twice), linked) && again.Length == 0 && twice != null,
            "the same link twice is refused with why");

        var owner = new TimelineEditor(doc);
        var session = Session(Source(doc), owner);
        var prop = new PropView(session, new MotionDecode(session));
        session.Prop = prop;
        prop.Show(Set);
        var lens = prop.Editor!;
        check(lens.AddLayer(MotionLayerKind.Pin, 0, 60) && PropMotions.Of(owner.Document, Set) == null && owner.History.UndoCount == 0 && lens.LastError != null,
            "a layer a prop can't hold, added in its view by any command, lands nowhere and says why");
        var addedLink = lens.AddOwnerLink("ring_a", "n_buki_l");
        var added = PropMotions.Of(owner.Document, Set)?.Layers.FirstOrDefault() ?? Of(MotionLayerKind.Pose);
        check(addedLink && added.Link is { Owner: true } && PropMotions.Of(owner.Document, Set)!.Layers.Length == 1 && lens.SelectedLayer == added.Key &&
              owner.History.UndoCount == 1 && lens.LastError == null,
            "the prop's Link layer goes in as one undo step and is selected");
        var toggled = MotionEdits.SetLink(lens.Document, added.Key, added.Link! with { KeepOffset = false });
        check(lens.Commit(toggled) && owner.History.UndoCount == 2 && PropMotions.Of(owner.Document, Set)!.Layers[0].Link!.KeepOffset == false &&
              ReferenceEquals(MotionEdits.SetLink(lens.Document, added.Key, lens.Document.Motion[0].Link!), lens.Document),
            "Keep offset is one undo step, and setting the same link changes nothing");

        var pasted = MotionEdits.Paste(view, [Of(MotionLayerKind.Pose, "m1"), Of(MotionLayerKind.Pin, "m2"), partnerLink, ownerLink, body], 60, out var created,
            out var pasteError, propBones: bones);
        check(pasteError == null && created.Length == 2 && pasted.Motion.Select(layer => layer.Kind).SequenceEqual([MotionLayerKind.Pose, MotionLayerKind.Link]) &&
              pasted.Motion[1].Link!.Owner,
            "a prop's view pastes only the layers a prop holds, on bones it has");
        check(ReferenceEquals(MotionEdits.Paste(view, [Of(MotionLayerKind.Pin)], 60, out _, out var none), view) && none != null,
            "and says so when it takes none of them");
        check(MotionEdits.Paste(doc, [Of(MotionLayerKind.Pose, "m1"), ownerLink], 60, out _, out var bodyError) is { Motion: [{ Kind: MotionLayerKind.Pose }] } &&
              bodyError == null,
            "a body clip takes a prop's layers but its link to the character");
        var copier = new TimelineEditor(doc with { Motion = [Of(MotionLayerKind.Pose, "m1"), body with { Key = "m2" }] });
        copier.CopyLayers();
        lens.BoneOrder = bones;
        check(lens.PasteLayers() && PropMotions.Of(owner.Document, Set)!.Layers.Count(layer => layer.Kind == MotionLayerKind.Pose) == 1,
            "pasting layers into a prop's view leaves out those on bones the prop lacks");

        var layout = GearPropMotionFixture.Layout(GearPropMotionFixture.BodySkeleton(), ("n_root", -1), ("n_hara", 0), ("n_drink", 0));
        check(PropRows.ListedBones(layout).SequenceEqual(["n_root", "n_hara", "ring_a", "ring_b", "ring_c"]) && PropRows.FirstItemBone(layout) == "ring_a" &&
              PropRows.ListedBones([]).IsEmpty && PropRows.FirstItemBone([]) == null,
            "a prop's layers work on n_root, n_hara and its item bones, not the slot's other bones");
        var listedIndex = PropRows.ListedIndex(layout);
        check(listedIndex.Count == 5 && !listedIndex.ContainsKey("n_drink") && listedIndex.All(pair => layout[pair.Value].Name == pair.Key) &&
              listedIndex["n_hara"] == 1 && listedIndex["ring_a"] == 3 && PropRows.ListedIndex([]).Count == 0,
            "the listed bones keep their places in the prop's skeleton, which a slot bone the saved clip never moves takes no part in");

        // The bone a prop's link follows is the character's.
        var character = new Dictionary<string, int>(StringComparer.Ordinal) { ["n_root"] = 0, ["j_te_r"] = 1, ["n_buki_l"] = 2 };
        var lost = ownerLink with { Link = ownerLink.Link! with { PartnerBone = "j_kosi" } };
        check(ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [lost] }, bones, character, null, out var yours), doc) && yours != null &&
              ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [lost] }, bones, character, "Partner", out var theirs), doc) &&
              theirs?.Contains("Partner", StringComparison.Ordinal) == true && yours != theirs &&
              !ReferenceEquals(PropMotions.Merge(doc, view with { Motion = [ownerLink] }, bones, character, null, out _), doc),
            "a link that comes to follow a bone the character lacks is refused, naming whose skeleton it is");
        var following = PropMotions.With(doc, Set, new PropMotion(PropBase.Follows, [lost]));
        var followingView = PropMotions.Project(following, Set);
        check(!ReferenceEquals(PropMotions.Merge(following, followingView with { Motion = [followingView.Motion[0] with { Start = 4 }] }, bones, character, null, out var still), following) &&
              still == null,
            "a link already following a bone the character lost can still be edited");
        MotionEdits.Paste(doc, [ownerLink], 60, out _, out var linkOnly);
        MotionEdits.Paste(doc, [Of(MotionLayerKind.ExpressionMix)], 60, out _, out var mixOnly);
        check(linkOnly != null && mixOnly != null && linkOnly != mixOnly, "a body clip refusing only a prop's link says so, not that it takes no expression mix");

        // The bone trees of a prop and its clip, asked for in turn every frame, are each made once.
        var treeSession = Session(Source(doc), new TimelineEditor(doc));
        var posing = new BonePosing(treeSession, new MotionDecode(treeSession));
        var bodyBones = GearPropMotionFixture.BodySkeleton();
        var propBones = GearPropMotionFixture.PropSkeleton();
        var bodyTree = posing.BoneTree(bodyBones).Index;
        var propTree = posing.BoneTree(propBones).Index;
        check(ReferenceEquals(posing.BoneTree(bodyBones).Index, bodyTree) && ReferenceEquals(posing.BoneTree(propBones).Index, propTree) &&
              ReferenceEquals(posing.BoneTree(bodyBones).Index, bodyTree) && propTree.ContainsKey("n_hara") && bodyTree.ContainsKey("j_te_l"),
            "a clip's bone tree and its prop's are kept side by side, so neither editor's bone order changes every frame");
        // The Curves "after" curve of a prop's view: a Link to the character's bone bakes in with the view's link tracks.
        var curveBody = GearPropMotionFixture.BodySkeleton();
        var curveLayout = GearPropMotionFixture.Layout(curveBody);
        var bodyClip = GearPropMotionFixture.BodyClip(curveBody, 30, loop: true);
        var stillBase = GearPropMotion.Base(bodyClip, GearPropMotionFixture.Prop(curveBody, curveLayout), curveLayout, GearPropMotionFixture.Attach, PropBase.Still, null);
        var landing = PropMotionFixture.Layer("m1", MotionLayerKind.Link) with
        {
            Bones = [], Components = PoseComponents.None, Link = new MotionLink("ring_a", null, "j_kao", string.Empty, 0, Owner: true, KeepOffset: false),
        };
        ImmutableArray<MotionLayer> curveLayers = [landing];
        var propLinks = GearPropMotion.Links(bodyClip, stillBase, GearPropMotionFixture.Attach, curveLayers);
        var curve = new CurveBake { Start = action => { action(); return Task.CompletedTask; } };
        check(ReferenceEquals(curve.After(stillBase, curveLayers, false, out _, out _), stillBase) &&
              curve.After(stillBase, curveLayers, false, out _, out var curveFailed, propLinks) is { } curved && !ReferenceEquals(curved, stillBase) && !curveFailed &&
              curved.Get(12, MotionEvaluator.Index(stillBase.Skeleton)["ring_a"]) != stillBase.Get(12, MotionEvaluator.Index(stillBase.Skeleton)["ring_a"]),
            "a prop's Link layer alone changes its after curve once given the view's link tracks, and nothing without them");

        // A Preview built before a prop edit no longer shows the document, with Live over it too: Live never shows a prop's motion.
        var previewed = PropMotions.SetBase(doc, Set, PropBase.Still);
        var propEdited = PropMotions.With(previewed, Set, new PropMotion(PropBase.Still, [Of(MotionLayerKind.Pose, "m1")]));
        check(PreviewContent.PreviewShows(previewed, previewed, false) && !PreviewContent.PreviewShows(propEdited, previewed, false) &&
              !PreviewContent.PreviewShows(propEdited, previewed, true),
            "a prop edit makes a running Preview stale, with or without Live over it");

        posing.Selection.Set(["j_te_l", "n_hara"], false);
        posing.KeepSelection(propBones);
        check(posing.Selection.Count == 1 && posing.Selection.Contains("n_hara"), "the selection keeps the bones the skeleton has");

        var content = TimelineWindowViews.LayerContent(ownerLink);
        check(content.Contains(AnimationPresentation.BoneName("ring_a"), StringComparison.Ordinal) && content.Contains(AnimationPresentation.BoneName("j_te_r"), StringComparison.Ordinal) &&
              LayerPanel.Summary(ownerLink) == content && TimelineWindowViews.LayerHint(ownerLink) == TimelineWindowViews.OwnerLinkHint &&
              TimelineWindowViews.LayerHint(partnerLink) != TimelineWindowViews.OwnerLinkHint,
            "a prop's link names its bone and the character's bone it follows, and says what it does");
        string[] texts = [content, TimelineWindowViews.OwnerLinkHint, TimelineWindowViews.OwnerLinkPullTip, TimelineWindowViews.KeepOffsetTip, kindRefused!, boneRefused!,
            twice!, none!];
        check(texts.All(text => text.Length > 0 && !text.Contains("...", StringComparison.Ordinal) && !text.Contains('…')), "a prop's link and refusals say something, without an ellipsis");
    }

    /// <summary>
    /// The view's Motion band: where it is hit, that it is the selection whenever no layer is (which the side panel shows), and
    /// that the view keeps its clip's length.
    /// </summary>
    private static void Chrome(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var layered = PropMotions.With(doc, Set, new PropMotion(PropBase.Still, [PropMotionFixture.Layer("m1")]));
        var owner = new TimelineEditor(layered);
        var view = new TimelineEditor(LensOn(owner));
        owner.SetWidth(440);
        view.SetWidth(440);
        var geometry = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9);
        Vector2 bar = new(100 + view.View.X(20), 24 + 10), name = new(40, 24 + 10);
        check(view.HitTest(geometry, bar) is { Part: TimelinePart.MotionBand, Row: 0 } && view.HitTest(geometry, name) is { Part: TimelinePart.MotionBand, Row: 0 },
            "the Motion band of a prop's view is hit on its bar and on its name");
        check(owner.HitTest(geometry, bar).Part != TimelinePart.MotionBand && owner.HitTest(geometry, name).Part != TimelinePart.MotionBand,
            "the clip's own timeline has no Motion band");
        check(view.HitTest(geometry, new Vector2(100 + view.View.X(20), view.Layout.RowTop(1, 20, 24) + 15)) is { Part: TimelinePart.LayerBody, Layer: "m1" },
            "the prop's layers have their rows under the band");

        check(view.BandSelected && !owner.BandSelected && SidePanel.ViewFor(view) == SideView.PropMotion && SidePanel.ViewFor(owner) == SideView.Clip,
            "with no layer selected a prop's view shows what its motion starts from; the clip's timeline shows the clip");
        view.SelectLayer("m1");
        check(!view.BandSelected && SidePanel.ViewFor(view) == SideView.Layer, "a selected layer shows in its place");
        var steps = owner.History.UndoCount;
        view.Press(view.HitTest(geometry, bar));
        check(view.SelectedLayer == null && view.BandSelected && view.Gesture == TimelineGesture.None && owner.History.UndoCount == steps,
            "a click on the band selects it: no layer stays selected, nothing is dragged and the clip gets no undo step");
        view.SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
        check(SidePanel.ViewFor(view) == SideView.PropMotion, "a prop's view never shows a cut's panel");

        var end = new Vector2(100 + view.View.X(60), 5);
        check(view.KeepsLength && !view.FixedLength && !owner.KeepsLength && view.HitTest(geometry, end).Part == TimelinePart.LengthHandle,
            "a prop's view keeps its clip's length, without being an expression's timeline");
        view.Press(view.HitTest(geometry, end));
        var scrubbing = view.Gesture == TimelineGesture.Scrub;
        view.Drag(30);
        view.Release();
        check(scrubbing && view.Playhead is > 20 and < 40 && owner.Document.Length == 60 && view.Document.Length == 60 && owner.History.UndoCount == steps,
            "the end of a prop's view only scrubs");

        // A looping clip's view loops too (its layers wrap), yet the clip's seam is never the view's to blend.
        view.Loops = true;
        view.ClearSelection();
        view.Key(TimelineKey.Blend);
        check(view.SelectedCut == null && owner.SelectedCut == null && owner.History.UndoCount == steps && owner.Document.Cuts == null,
            "the blend key does nothing in a prop's view");

        check(PropRows.Bases(false) is [PropBase.Follows, PropBase.Still] && PropRows.Bases(true) is [PropBase.Follows, PropBase.Still, PropBase.AsSaved],
            "the Motion panel offers Follows and Starts still, and As saved only when the mod holds the prop's clip");
    }

    /// <summary>Which props get a row under their actor, that every row's prop can be shown, and what the rows and the view say.</summary>
    private static void ActorRows(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var twice = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"), PropMotionFixture.Summon("n2"));
        check(PropRows.Of(doc) is [{ Set: Set, Name: "Ring Mod" }] && PropRows.Has(doc, Set) && !PropRows.Has(doc, 1906),
            "a bending prop gets a row under its actor, named after its mod");
        check(PropRows.Of(twice).Length == 1, "two summons on one slot are one prop and one row");

        var single = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1") with { Source = PropMotionFixture.Source() with { ItemBones = [] } });
        var placed = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1") with { Source = PropMotionFixture.Source() with { Slot = null } });
        TimelineDocument?[] none =
        [
            null, PropMotionFixture.Doc(60), PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1", source: false)), single, placed,
            doc with { Face = new TimelineFace(0, 1, 1) }, doc with { Expression = true }, PropMotions.Project(doc, Set),
        ];
        check(none.All(without => PropRows.Of(without).IsEmpty && !PropRows.Has(without, Set)),
            "no row without a document, a prop on a slot or bones to bend, nor for a face, an expression's timeline or a prop's own view");
        check(new[] { doc, twice, single, placed }.All(any => PropRows.Of(any).All(row => PropView.SourceOf(any, row.Set) != null) &&
                                                              PropRows.Has(any, Set) == PropRows.Of(any).Any(row => row.Set == Set)),
            "every row's prop is one its view can show");

        check(PropRows.Click(ready: true, shown: true, inGPose: false) == (true, false) && PropRows.Click(true, true, true) == (true, false),
            "a row of the shown actor answers in and out of GPose, so a prop's view can always be left, and the target stays");
        check(PropRows.Click(true, false, true) == (true, true) && PropRows.Click(true, false, false) == (false, false),
            "a row of another actor shows it by making it the GPose target, and does nothing out of GPose");
        check(PropRows.Click(false, true, true) == (false, false) && PropRows.Click(false, false, true) == (false, false),
            "an actor still spawning takes no click");

        const string partner = "Partner";
        var texts = new List<string>
        {
            PropRows.Tooltip("Ring Mod", false), PropRows.Tooltip("Ring Mod", true), PropRows.Header(null, "Dance"), PropRows.Header(partner, "Dance"),
            PropRows.SavedWith(null), PropRows.SavedWith(partner), PropPlaceEditor.AnimateLabel, PropRows.LayersAdd, PropRows.ShowsInPreview,
            PropRows.Reading, PropRows.PlaysWith(null), PropRows.PlaysWith(partner),
        };
        foreach (var kind in Enum.GetValues<PropBase>())
        {
            texts.AddRange([PropRows.BaseName(kind, null), PropRows.BaseName(kind, partner), PropRows.BaseHint(kind, null), PropRows.BaseHint(kind, partner)]);
            check((kind == PropBase.Follows) == PropRows.BaseName(kind, partner).Contains(partner, StringComparison.Ordinal) &&
                  (kind == PropBase.Follows) == PropRows.BaseHint(kind, partner).Contains(partner, StringComparison.Ordinal) &&
                  !PropRows.BaseName(kind, null).Contains(partner, StringComparison.Ordinal),
                $"{kind}: only Follows names the actor the prop copies");
        }
        check(texts.All(text => text.Length > 0 && !text.Contains("...", StringComparison.Ordinal) && !text.Contains('…')),
            "a prop's rows and view say something for each case, without an ellipsis");
        check(PropRows.Tooltip("Ring Mod", false) != PropRows.Tooltip("Ring Mod", true) && PropRows.Tooltip("Ring Mod", true).Contains("Ring Mod", StringComparison.Ordinal) &&
              PropRows.Header(partner, "Dance").Contains(partner, StringComparison.Ordinal) && PropRows.Header(null, "Dance").Contains("Dance", StringComparison.Ordinal) &&
              PropRows.SavedWith(partner).Contains(partner, StringComparison.Ordinal) && PropRows.SavedWith(null) != PropRows.SavedWith(partner) &&
              PropRows.PlaysWith(partner).Contains(partner, StringComparison.Ordinal) && PropRows.PlaysWith(null) != PropRows.PlaysWith(partner) &&
              Enum.GetValues<PropBase>().Select(kind => PropRows.BaseName(kind, null)).Distinct().Count() == 3,
            "the row's tooltip tells the shown prop apart, a partner's clip is named as theirs, and each base has its own name");
    }

    private static TimelineSession Session(AnimationTimelineSource? source, TimelineEditor? editor) =>
        new(null, null!, null!, null!, null, null!, null!, null!) { Source = source, Editor = editor };

    private static AnimationTimelineSource Source(TimelineDocument doc)
    {
        var capture = EditAgainFixture.Capture("a", 7, EditAgainFixture.Clip());
        return new(capture, false, capture.Clip, new AnimationResource(capture.Clip.GamePath, "dance.pap", "file"), [1, 2, 3], 0, [], doc, null);
    }

    /// <summary>A prop's view never leaves the view: what saves, keeps or cuts a document refuses it and takes the whole one.</summary>
    private static void Guard(Action<bool, string> check)
    {
        var still = PropMotions.SetBase(PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1")), Set, PropBase.Still);
        var view = PropMotions.Project(still, Set);
        var source = Source(still);
        check(Refused(() => AnimationEditService.TimelineRequest(source, view, AnimationDestination.InPlace, "")) &&
              AnimationEditService.TimelineRequest(source, still, AnimationDestination.InPlace, "").Timeline != null,
            "a save's request refuses a prop's view and takes the clip's document");
        check(Refused(() => TimelineAutosaver.Snapshot(source, view, [])) && ReferenceEquals(TimelineAutosaver.Snapshot(source, still, []).Document, still),
            "kept edits refuse a prop's view and take the clip's document");
        var owner = new TimelineEditor(still);
        var lens = new TimelineEditor(LensOn(owner));
        var decode = new MotionDecode(Session(source, owner));
        var clip = GearPropMotionFixture.AtRest(GearPropMotionFixture.PropSkeleton(), 61);
        check(Refused(() => decode.OutputMotion(lens, clip)) && ReferenceEquals(decode.OutputMotion(owner, clip), clip),
            "the clip's motion is cut by the clip's editor, never by a prop's view, which has no cuts");
    }

    /// <summary>The workspace's view of a prop: when it shows and leaves, what it shows the layers on, and that undo goes to the clip's editor.</summary>
    private static void Views(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var still = PropMotions.SetBase(doc, Set, PropBase.Still);
        check(PropView.SourceOf(still, Set) is { ItemBones.Length: 2 } && PropView.SourceOf(still, 1906) == null &&
              PropView.SourceOf(PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1", source: false)), Set) == null && PropView.SourceOf(null, Set) == null,
            "a prop can be shown while its summon rides the slot with a source that has bones to bend");

        var owner = new TimelineEditor(still);
        var session = Session(Source(still), owner);
        var view = new PropView(session, new MotionDecode(session));
        session.Prop = view;
        check(!session.PropShown && ReferenceEquals(session.ShownEditor, owner) && !view.Show(1906) && view.Editor == null && view.Set == null &&
              view.Name == null && view.Owner == null && view.ShownBase == PropBase.Follows,
            "with no prop shown the clip's own editor is the one on screen, and a set no prop rides can't be shown");
        owner.Playhead = 20;
        check(view.Show(Set) && view.Editor is { } lens && lens.Document.Prop == Set && ReferenceEquals(lens.Owner, owner) && lens.Playhead == 20 &&
              session.PropShown && ReferenceEquals(session.ShownEditor, lens) && ReferenceEquals(session.Editor, owner) && view.Set == Set,
            "showing a prop puts its view's editor on screen, at the clip's playhead, while the clip's editor stays the session's");
        var shown = view.Editor!;
        check(view.Show(Set) && ReferenceEquals(view.Editor, shown), "showing the same prop again keeps its view");
        check(view.Name == "Ring Mod" && ReferenceEquals(view.Owner, owner) && view.ShownBase == PropBase.Still,
            "the view is named after the prop's mod, and says what the prop's motion starts from");
        check(view.Base() == null && ReferenceEquals(view.Links(), MotionLinkSet.Empty) && view.Markers() == (null, null) && session.ShownSkeleton() == null &&
              view.Error == null && !view.AsSavedOffered,
            "until the prop's skeleton and motion are read the view has none to pose on, and says no error");

        shown.Playhead = 12;
        view.Poll();
        var followed = owner.Playhead == 12;
        owner.Playhead = 30;
        view.Poll();
        check(followed && shown.Playhead == 30, "the view and the clip share one playhead, whichever is moved");
        shown.SetWidth(400);
        view.Poll();
        var widened = owner.View == shown.View && owner.View.Width == 400;
        owner.View = owner.View with { First = owner.View.First + 3 };
        view.Poll();
        check(widened && shown.View == owner.View && shown.View.First == owner.View.First, "and one zoom and scroll");

        // The Motion panel's pick: a base committed on the clip's editor, one undo step there, the view staying open.
        var before = owner.History.UndoCount;
        var picked = view.Owner!.Commit(PropMotions.SetBase(view.Owner.Document, Set, PropBase.Follows));
        view.Poll();
        check(picked && view.ShownBase == PropBase.Follows && ReferenceEquals(view.Editor, shown) && owner.History.UndoCount == before + 1 &&
              owner.Document.PropMotion.IsEmpty,
            "a base picked for the prop is one undo step on the clip, and the view stays open on it");
        check(shown.Undo() && view.ShownBase == PropBase.Still && owner.History.UndoCount == before && ReferenceEquals(view.Editor, shown),
            "undo from the view brings the base back");

        check(shown.AddLayer(MotionLayerKind.Pose, 0, 60) && PropMotions.Of(owner.Document, Set) is { Layers.Length: 1 } && shown.Undo() &&
              PropMotions.Of(owner.Document, Set) is { Layers.IsEmpty: true } && shown.Redo() && PropMotions.Of(owner.Document, Set) is { Layers.Length: 1 },
            "undo and redo in the view go to the clip's editor");

        owner.Commit(owner.Document with { Events = [] });
        view.Poll();
        check(view.Editor == null && view.Set == null && !session.PropShown && ReferenceEquals(session.ShownEditor, owner),
            "a prop removed from the clip closes its view");
        owner.Undo();
        var again = view.Show(Set);
        session.Editor = new TimelineEditor(still);
        view.Poll();
        check(again && view.Editor == null, "another editor for the clip closes the view of the old one");
        check(view.Show(Set) && view.Editor != null, "and it opens again on the new editor");
        session.Source = null;
        view.Poll();
        check(view.Editor == null && !view.Show(Set), "no clip, no view");

        // The gate the rows, the view and the way in share: a clip that saves its own motion, and not a face.
        var own = Session(Source(still) with { EntryIndex = -1 }, new TimelineEditor(still));
        var ownView = new PropView(own, new MotionDecode(own));
        var face = Session(Source(still), new TimelineEditor(still with { Face = new TimelineFace(0, 1, 1) }));
        var faceView = new PropView(face, new MotionDecode(face));
        check(!ownView.Show(Set) && ownView.Rows().IsEmpty && !ownView.Offers(Set) && !faceView.Show(Set) && faceView.Rows().IsEmpty && !faceView.Offers(Set),
            "an expression's timeline file and a face have no prop to show, though the document names one");

        // A click asks; the workspace's next update shows it, so nothing drawn changes its editor half-way.
        var clipEditor = new TimelineEditor(still);
        var asked = Session(Source(still), clipEditor);
        var click = new PropView(asked, new MotionDecode(asked));
        asked.Prop = click;
        check(click.Rows() is [{ Set: Set }] && click.Rows() == click.Rows() && click.Offers(Set) && !click.Offers(1906),
            "the open clip's props are its rows, the same array while its document stays");
        click.Ask(Set);
        var waited = click.Editor == null && !asked.PropShown;
        click.Poll();
        check(waited && click.Editor != null && click.Set == Set && asked.PropShown, "a click's prop shows from the next update on, not within the draw");
        click.Ask(null);
        var stayed = click.Editor != null;
        click.Poll();
        check(stayed && click.Editor == null && click.Set == null, "and the clip's own timeline comes back the same way");
        click.Ask(1906);
        click.Poll();
        var lacked = click.Editor == null && click.Set == null;
        click.Ask(Set);
        click.Leave();
        click.Poll();
        check(lacked && click.Editor == null, "a prop the clip lacks isn't shown, and an ask left when the clip changes is dropped");
        clipEditor.Commit(clipEditor.Document with { Events = [] });
        check(click.Rows().IsEmpty && !click.Offers(Set), "the rows follow the clip's document");

        // What the layers are edited on: the base the prop's entry names, on the clip's motion.
        var body = GearPropMotionFixture.BodySkeleton();
        var layout = GearPropMotionFixture.Layout(body);
        var prop = GearPropMotionFixture.Prop(body, layout);
        var clip = GearPropMotionFixture.BodyClip(body, 30, loop: true);
        var data = new PropViewData(prop, layout, GearPropMotionFixture.Attach, null, false);
        bool Same(MotionClip a, MotionClip b) => a.Values.SequenceEqual(b.Values);
        MotionClip Made(PropBase kind, MotionClip? saved = null) => GearPropMotion.Base(clip, prop, layout, GearPropMotionFixture.Attach, kind, saved);
        check(Same(PropView.BaseOf(clip, data, null), Made(PropBase.Follows)) && Same(PropView.BaseOf(clip, data, new PropMotion(PropBase.Still)), Made(PropBase.Still)) &&
              Same(PropView.BaseOf(clip, data, new PropMotion(PropBase.AsSaved)), Made(PropBase.Follows)),
            "a prop without an entry follows, Starts still holds, and As saved without a saved clip follows");
        var saved = GearPropMotionFixture.AtRest(prop, 31, loop: true);
        saved.Set(3, 3, saved.Get(3, 3) with { Position = new System.Numerics.Vector3(0, .05f, 0) });
        var offered = data with { Saved = saved, AsSavedOffered = true };
        check(Same(PropView.BaseOf(clip, offered, new PropMotion(PropBase.AsSaved)), Made(PropBase.AsSaved, saved)) &&
              !Same(PropView.BaseOf(clip, offered, new PropMotion(PropBase.AsSaved)), Made(PropBase.Follows)) &&
              Same(PropView.BaseOf(clip, offered, null), Made(PropBase.Follows)),
            "As saved starts from the mod's clip once the view has one");
    }

    private static bool Refused(Action action)
    {
        try { action(); return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static TimelineHistory LensOn(TimelineEditor owner) =>
        new(owner.History, doc => PropMotions.Project(doc, Set), PropMotions.Merge);

    /// <summary>The view of a prop is its layers on its owner's length; merging it back changes only those layers.</summary>
    private static void Projection(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var still = PropMotions.SetBase(doc, Set, PropBase.Still);
        var layered = PropMotions.With(doc, Set, new PropMotion(PropBase.Follows, [PropMotionFixture.Layer("m1")])) with { NextMotionKey = 2 };

        var view = PropMotions.Project(still, Set);
        check(view is { Prop: Set, Length: 60, SourceLength: 60, Events.IsEmpty: true, Motion.IsEmpty: true, HasClip: false, Layered: true } &&
              view.NextMotionKey == still.NextMotionKey && doc.Prop == null && doc.HasClip,
            "a prop's view is a document of its owner's length with the prop's layers and no clip of its own");
        check(PropMotions.Project(layered, Set).Motion is [{ Key: "m1" }] && PropMotions.Project(layered, Set).NextMotionKey == 2 &&
              PropMotions.Project(doc, Set).Motion.IsEmpty,
            "the view's layers are the prop's, keyed from the owner's counter; a prop without motion of its own shows none");
        check(ReferenceEquals(PropMotions.Merge(still, view), still) && ReferenceEquals(PropMotions.Merge(layered, PropMotions.Project(layered, Set)), layered) &&
              ReferenceEquals(PropMotions.Merge(doc, PropMotions.Project(doc, Set)), doc),
            "an unchanged view merges back as no edit");

        var edited = view with { Motion = [PropMotionFixture.Layer("m5")], NextMotionKey = 6 };
        check(PropMotions.Merge(still, edited) is { NextMotionKey: 6 } merged && PropMotions.Of(merged, Set) is { Base: PropBase.Still, Layers: [{ Key: "m5" }] } &&
              merged.Events == still.Events && merged.Motion.IsEmpty,
            "a view's layers merge into the prop's entry, its base and the owner's own layers as they were");
        check(PropMotions.Of(PropMotions.Merge(doc, PropMotions.Project(doc, Set) with { Motion = [PropMotionFixture.Layer("m1")] }), Set) is
                  { Base: PropBase.Follows, Layers.Length: 1 } &&
              PropMotions.Merge(layered, PropMotions.Project(layered, Set) with { Motion = [] }).PropMotion.IsEmpty,
            "a first layer makes the prop's entry on Follows, and the last one gone takes it away");
        check(ReferenceEquals(PropMotions.Merge(still, edited with { Length = 80 }), still) &&
              ReferenceEquals(PropMotions.Merge(still, edited with { Cuts = new MotionCuts(60, [new(0, 40)], []) }), still),
            "a view given a new length or cut merges as no edit: only layer edits come over");
        check(Refused(() => PropMotions.Merge(still, doc)) && Refused(() => PropMotions.RequireWhole(view)) && ReferenceEquals(PropMotions.RequireWhole(still), still),
            "only a view merges, and a view is refused where a whole document is needed");
    }

    /// <summary>An editor on a lens edits its owner's document: one undo step there per edit, the same undo, gestures and saved mark.</summary>
    private static void Lens(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var still = PropMotions.SetBase(doc, Set, PropBase.Still);
        var owner = new TimelineEditor(still);
        var view = new TimelineEditor(LensOn(owner));

        var first = view.Document;
        check(ReferenceEquals(view.Document, first) && ReferenceEquals(view.History.Saved, first) && first.Prop == Set && !view.Dirty && !owner.Dirty &&
              !view.History.CanUndo,
            "a lens shows the same document for as long as its owner's stays, and is as unsaved as its owner");

        check(view.AddLayer(MotionLayerKind.Pose, 0, 60) && owner.History.UndoCount == 1 && view.History.UndoCount == 1 &&
              PropMotions.Of(owner.Document, Set) is { Base: PropBase.Still, Layers: [{ Key: "m1", Kind: MotionLayerKind.Pose }] } &&
              owner.Document.Motion.IsEmpty && owner.Document.NextMotionKey == 2,
            "a layer added in the view is one undo step on the owner, in the prop's entry, keyed from the owner's counter");
        check(!ReferenceEquals(view.Document, first) && view.Document.Motion is [{ Key: "m1" }] && owner.Dirty && view.Dirty && view.History.CanUndo,
            "the view then shows the layer and both are unsaved");
        check(owner.AddLayer(MotionLayerKind.Pose, 0, 60) && owner.Document.Motion is [{ Key: "m2" }] && view.Document.Motion is [{ Key: "m1" }] &&
              view.Document.NextMotionKey == 3,
            "a layer the owner adds afterwards takes the next key, so no two layers of an actor share one");
        check(view.Undo() && owner.Document.Motion.IsEmpty && view.Document.Motion.Length == 1 && owner.Undo() && view.Document.Motion.IsEmpty &&
              !view.Dirty && owner.History.UndoCount == 0,
            "undo from either editor undoes the owner's last step, whichever made it");
        check(view.Redo() && view.Document.Motion.Length == 1 && owner.History.UndoCount == 1, "redo from the view brings the prop's layer back");

        // A drag: many previews, one step; the gesture's start stays one instance while it runs.
        var began = view.Document;
        var steps = owner.History.UndoCount;
        view.History.Begin();
        var start = view.History.GestureStart;
        view.History.Preview(began with { Motion = [began.Motion[0] with { Start = 5 }] });
        view.History.Preview(began with { Motion = [began.Motion[0] with { Start = 10 }] });
        check(ReferenceEquals(start, began) && ReferenceEquals(view.History.GestureStart, began) && ReferenceEquals(view.History.Base, began) &&
              view.History.InGesture && owner.History.InGesture && view.Document.Motion[0].Start == 10 && owner.History.UndoCount == steps,
            "a drag in the view previews on the owner, from one start document throughout");
        view.History.End();
        check(owner.History.UndoCount == steps + 1 && PropMotions.Of(owner.Document, Set)!.Layers[0].Start == 10 && !view.History.InGesture,
            "the drag ends as one undo step on the owner");
        view.History.Amend(view.Document with { Motion = [view.Document.Motion[0] with { Start = 20 }] });
        check(owner.History.UndoCount == steps + 1 && PropMotions.Of(owner.Document, Set)!.Layers[0].Start == 20 && view.Document.Motion[0].Start == 20,
            "an amend through the view folds into the owner's last step");
        var held = owner.Document;
        view.History.Begin();
        view.History.Preview(view.Document with { Motion = [] });
        view.History.Cancel();
        check(ReferenceEquals(owner.Document, held) && owner.History.UndoCount == steps + 1 && view.Document.Motion.Length == 1, "a cancelled drag leaves the owner as it was");

        view.History.Commit(view.Document with { Length = 80 });
        check(ReferenceEquals(owner.Document, held) && owner.History.UndoCount == steps + 1, "a new length on the view is no step on the owner");

        // The owner's settings and steps are the owner's alone.
        Func<TimelineEvent, int> frames = _ => 7;
        owner.History.SoundFrames = frames;
        check(view.History.SoundFrames == frames && Refused(() => view.History.SoundFrames = null) && Refused(() => view.History.Normalize = null) &&
              Refused(() => view.History.Reset(still)) && Refused(() => view.Reset(still)) && view.Loads == 0 && owner.History.SoundFrames == frames &&
              view.History.IsLens && !owner.History.IsLens,
            "a lens reads its owner's settings and can't set them or start the history over");
        view.MarkSaved();
        check(!owner.Dirty && !view.Dirty && ReferenceEquals(view.History.Saved, view.Document), "saved through the lens is saved on the owner");

        // Listeners of a lens listen to its owner until they leave.
        var lens = LensOn(owner);
        var heard = 0;
        void Heard() => heard++;
        lens.Changed += Heard;
        owner.AddLayer(MotionLayerKind.Pose, 0, 60);
        lens.Changed -= Heard;
        owner.AddLayer(MotionLayerKind.Pose, 0, 60);
        view.Detach();
        check(heard == 1, "a listener of a lens hears the owner's changes, and none once it stops listening");

        // The prop taken out on the owner: its motion goes with it, and the view shows none.
        var open = new TimelineEditor(LensOn(owner));
        check(owner.Commit(owner.Document with { Events = [] }) && owner.Document.PropMotion.IsEmpty && open.Document.Motion.IsEmpty,
            "a prop removed on the owner leaves its view without layers");
        open.AddLayer(MotionLayerKind.Pose, 0, 60);
        check(owner.Document.PropMotion.IsEmpty && open.Document.Motion.IsEmpty, "a layer added to a prop that is gone lands nowhere");
        check(owner.Undo() && owner.Undo() && PropMotions.Of(owner.Document, Set) is { Layers.Length: 1 } && open.Document.Motion.Length == 1,
            "undoing the removal brings the prop's motion back, in the view too");
    }

    /// <summary>A view lays out no event lanes: the Motion band first, then the prop's layers and the row a layer is added from.</summary>
    private static void Rows(Action<bool, string> check)
    {
        var doc = PropMotionFixture.Doc(60, PropMotionFixture.Summon("n1"));
        var layered = PropMotions.With(doc, Set, new PropMotion(PropBase.Still, [PropMotionFixture.Layer("m1"), PropMotionFixture.Layer("m2")]));
        var layout = TimelineLayout.Build(PropMotions.Project(layered, Set));
        check(layout.Lanes.IsEmpty && layout.IsMotionBand(0) && !layout.IsMotionBand(1) && layout.MotionFirstRow == 1 && layout.RowCount == 4 &&
              layout.LayerCount == 2 && layout.LayerRow(0) == 1 && layout.LayerRow(1) == 2 && layout.LayerIndexAt(1) == 0 && layout.LayerIndexAt(0) == -1 &&
              layout.MotionRowAt(3) is { Layer: -1 } && layout.LaneAt(0) == null,
            "a prop's view lays out the Motion band, its layers and the Add row, and no event lane");
        check(layout.RowHeight(0, 10) == 10 * TimelineLayout.TallRow && layout.RowHeight(3, 10) == 10, "the Motion band is as tall as a layer's row");
        var whole = TimelineLayout.Build(layered);
        check(!whole.IsMotionBand(0) && !whole.Lanes.IsEmpty && whole.MotionFirstRow > 1, "the owner's own layout has its lanes and no Motion band");
        var owner = new TimelineEditor(layered);
        var view = new TimelineEditor(LensOn(owner));
        check(view.Layout.IsMotionBand(0) && view.Layout.LayerCount == 2 && ReferenceEquals(view.Layout, view.Layout), "the view's editor lays its document out once");
    }
}
