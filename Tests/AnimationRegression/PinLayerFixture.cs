using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Pin layers: validation, journals, the chains a pin bends, the solver on one pose, planted
/// detection over a path, the evaluator over a clip and at one frame, and the document edits.
/// </summary>
internal static class PinLayerFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Journals(check);
        Chains(check, reject);
        Solver(check);
        Limits(check);
        SwungHips(check);
        Planting(check);
        Clips(check, reject);
        Edits(check);
        Views(check);
        Drags(check, reject);
        Saving(check);
        PartnerPins(check, reject);
    }

    private static readonly Guid PartnerId = new("5b0c2d7e-8a14-4f3b-9e61-2c7d0a9f4e13");

    private static MotionLookPartner Partner(Guid? workspace = null) => new(workspace ?? PartnerId, "chara/x.pap", 0);

    private static bool Passes(Action action)
    {
        try { action(); return true; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>Pins attached to a partner's bone: their checks, edits and copies.</summary>
    private static void PartnerPins(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        reject(() => MotionEvaluator.Validate(PinLayer([new("j_te_l", Partner: Partner())])), "partner pin: needs its partner's bone");
        reject(() => MotionEvaluator.Validate(PinLayer([new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner() with { Clip = "" })])),
            "partner pin: needs its partner's clip");
        reject(() => PinChains.Check(body, PinLayer([new("j_te_l", Partner: Partner())])), "partner pin: the chain check needs its partner's bone too");
        // j_sebo_c rides inside a chain up to j_sebo_a on this skeleton; the partner's j_sebo_c doesn't.
        var riding = new MotionPin("j_te_l", Top: "j_sebo_a", RelativeTo: "j_sebo_c", Partner: Partner());
        check(Passes(() => PinChains.Check(body, PinLayer([riding]))) && !Passes(() => PinChains.Check(body, PinLayer([riding with { Partner = null }]))) &&
              PinChains.TopChoices(body, "j_te_l", MotionPins.OwnRelativeTo(riding)).SequenceEqual(PinChains.TopChoices(body, "j_te_l")),
            "partner pin: rides no bone of this skeleton");
        check(Passes(() => MotionEvaluator.CheckBones([PinLayer([new("j_te_l", RelativeTo: "j_partner_only", Partner: Partner())])], body)),
            "partner pin: a bone this skeleton is missing is fine");

        var doc = MotionEdits.Add(new TimelineDocument(100, 100, null, [], 1), MotionLayerKind.Pin, 0, 100, out var key, out _);
        doc = MotionEdits.PinBones(doc, key, ["j_te_l"]);
        var attached = MotionEdits.SetKey(MotionEdits.SetPin(doc, key, new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner())), key, 5, "j_te_l", T(Vector3.One));
        var moved = MotionEdits.SetPin(attached, key, new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner(Guid.NewGuid())));
        check(MotionEdits.Find(attached, key)!.Keys.Length == 1 && MotionEdits.Find(moved, key)!.Keys.IsEmpty,
            "partner pin: changing the partner clears its keys");
        check(RaceCopies.LayersFor([PinLayer([new("j_te_l", RelativeTo: "j_partner_only", Partner: Partner())])], body).Single().Pins is [{ Partner: not null }],
            "partner pin: race copies keep it");
        check(MotionPins.FollowsPartner(PinLayer([new("j_te_l"), riding])) && !MotionPins.FollowsPartner(PinLayer([new("j_te_l")])) &&
              MotionPins.TrackKey("m1", "j_te_l") == "m1/j_te_l" &&
              MotionPins.AsLink(riding) == new MotionLink("j_te_l", PartnerId, "j_sebo_c", "chara/x.pap", 0) &&
              MotionPins.Followed(PinLayer([new("j_te_r"), riding])).SequenceEqual([("m1/j_te_l", MotionPins.AsLink(riding))]) &&
              !MotionPins.Followed(PinLayer([riding], amount: 0)).Any(),
            "partner pin: its layer follows one track per partner pin");
        var stripped = MotionPins.WithoutPartnerPins([PinLayer([new("j_te_r"), riding], [Key(0, ("j_te_r", T(Vector3.One)), ("j_te_l", T(Vector3.One))), Key(5, ("j_te_l", T(Vector3.One)))])]).Single();
        check(stripped.Pins is [{ Bone: "j_te_r" }] && stripped.Keys is [{ Frame: 0 } only] && only.Bones.Keys.SequenceEqual(["j_te_r"]),
            "partner pin: left out of a partner's own edits with its keys");
        PartnerSolve(check);
    }

    /// <summary>A partner's lower spine 5 cm in front of and below this hand at rest, rising 6 cm and turning 30° about up over <paramref name="duration"/> seconds.</summary>
    private static LinkTrack MovingSpine(float duration = 1, int samples = 31)
    {
        var start = Model()[HandL] with { Rotation = Quaternion.Identity };
        start = start with { Position = start.Position + new Vector3(0, -.05f, .05f) };
        var after = Enumerable.Range(0, samples).Select(i =>
        {
            var t = i / (float)(samples - 1);
            return new MotionTransform(start.Position + new Vector3(0, .06f * t, 0), Q(Vector3.UnitY, 30 * t), Vector3.One);
        }).ToImmutableArray();
        return new LinkTrack([.. Enumerable.Repeat(start, samples)], after, duration);
    }

    private static MotionLinkSet Tracks(params (string Key, LinkTrack Track)[] tracks) =>
        new(ImmutableDictionary.CreateRange(StringComparer.Ordinal, tracks.Select(t => KeyValuePair.Create(t.Key, t.Track))));

    /// <summary>The solve of a pin on a partner's bone: it holds the bone on the partner track, never on this skeleton's bone of the same name.</summary>
    private static void PartnerSolve(Action<bool, string> check)
    {
        var body = Body();
        var original = Idle();
        var track = MovingSpine();
        var links = Tracks(("m1/j_te_l", track));
        // The hand 8 cm in from where it is, so the arm reaches the spot as the spine moves.
        var key = MotionEvaluator.Relative(track.At(0).After, HandSpot(original, 0, -.08f));
        var pin = new MotionPin("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner());
        var layer = PinLayer([pin], [Key(0, ("j_te_l", key.ToBone()))]);
        var held = Idle();
        MotionEvaluator.Apply(held, [layer], links: links);
        Vector3 Hand(MotionClip clip, int i) => MotionEvaluator.ModelSpace(body, Row(clip, i))[HandL].Position;
        float Off(MotionClip clip, int i, LinkTrack on) => Vector3.Distance(Hand(clip, i), MotionEvaluator.Compose(on.At(held.Frame(i)).After, key).Position);
        check(new[] { 0, 15, 30 }.All(i => Off(held, i, track) < 1e-3f),
            $"partner pin: holds the hand on a moving partner bone ({Off(held, 15, track) * 1000:F2} mm off at 15)");
        var ownSpine = MotionEvaluator.ModelSpace(body, Row(original, 15))[SpineA];
        check(Vector3.Distance(ownSpine.Position, track.At(15).After.Position) > .1f &&
              Vector3.Distance(Hand(held, 15), MotionEvaluator.Compose(ownSpine, key).Position) > .1f,
            "partner pin: same bone name rides the partner, not this spine");

        var target = MotionEvaluator.ModelSpace(body, Row(original, 0))[FootL];
        target = target with { Position = target.Position + new Vector3(.03f, 0, .02f) };
        var mixed = PinLayer([pin, new(PinChains.FootL)], [Key(0, ("j_te_l", key.ToBone()), (PinChains.FootL, target.ToBone()))]);
        var alone = Idle();
        MotionEvaluator.Apply(alone, [mixed], links: MotionLinkSet.Empty);
        check(All(alone, i => Vector3.Distance(Foot(alone, i), target.Position) < 1e-4f &&
                              new[] { UpperArmL, ForearmL, HandL }.All(b => alone.Get(i, b) == original.Get(i, b))) &&
              MotionEvaluator.Active(mixed, MotionLinkSet.Empty) && !MotionEvaluator.Active(layer, MotionLinkSet.Empty) && !MotionEvaluator.Active(layer, null) &&
              MotionEvaluator.Active(layer, links) && !MotionEvaluator.Active(PinLayer([pin]), links),
            "partner pin: off without its track, other pins still apply");

        // Resting on the partner's spine for frames 0-19 wherever the chest sways it, then the spine jumps away.
        var rest = new MotionTransform(new Vector3(0, -.05f, .05f), Quaternion.Identity, Vector3.One);
        var under = Enumerable.Range(0, 31).Select(i => i < 20
            ? MotionEvaluator.Compose(MotionEvaluator.ModelSpace(body, Row(original, i))[HandL], rest)
            : new MotionTransform(new Vector3(0, 1.2f + .02f * i, .3f), Quaternion.Identity, Vector3.One)).ToImmutableArray();
        var resting = new LinkTrack(under, under, 1);
        var planted = PinLayer([new("j_te_l", RelativeTo: "j_sebo_a", Planted: true, Partner: Partner())]);
        var restLinks = Tracks(("m1/j_te_l", resting));
        var found = MotionEvaluator.Planted(original, planted, restLinks);
        var plantedClip = Idle();
        MotionEvaluator.Apply(plantedClip, [planted], links: restLinks);
        var gaps = Enumerable.Range(2, 14).Select(i => MotionEvaluator.Relative(under[i], MotionEvaluator.ModelSpace(body, Row(plantedClip, i))[HandL]).Position).ToArray();
        check(found.TryGetValue("j_te_l", out var path) && path.Stretches is [{ First: 0, Last: >= 15 }, ..] && gaps.All(gap => Vector3.Distance(gap, gaps[0]) < 1e-3f) &&
              MotionEvaluator.Planted(original, planted).Count == 0,
            "partner pin: planted holds where it rests on the partner bone");

        var shorter = MovingSpine(.5f, 16);
        var past = Idle();
        MotionEvaluator.Apply(past, [layer], links: Tracks(("m1/j_te_l", shorter)));
        check(Vector3.Distance(Hand(past, 25), MotionEvaluator.Compose(shorter.After[^1], key).Position) < 1e-3f,
            "partner pin: past a shorter partner the last sample holds");

        var at = MotionEvaluator.ApplyAt(body, Row(original, 12), [layer], 12, 0, 30, links: links);
        check(Enumerable.Range(0, at.Length).All(b => Degrees(at[b].Rotation, held.Get(12, b).Rotation) < .01f && Vector3.Distance(at[b].Position, held.Get(12, b).Position) < 1e-5f) &&
              MotionEvaluator.ApplyAt(body, Row(original, 12), [layer], 12, 0, 30).SequenceEqual(Row(original, 12)),
            "partner pin: live pose matches the bake");

        // A partner's layers: a pin layer with a pin on you and a keyed one of its own, and an offset.
        var offset = new MotionLayer("m2", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, ["j_sebo_a"],
            [Key(0, ("j_sebo_a", T(new Vector3(0, .02f, 0))))]);
        var theirs = new[] { mixed with { Pins = [pin with { Partner = new(null, "chara/y.pap", 0) }, new(PinChains.FootL)] }, offset };
        bool OwnOnly(IReadOnlyList<MotionLayer> own) =>
            own.Count == 2 && own[0].Pins is [{ Bone: PinChains.FootL, Partner: null }] && own[0].Keys.All(k => !k.Bones.ContainsKey("j_te_l")) && ReferenceEquals(own[1], offset);
        check(OwnOnly(MotionLinks.Own(theirs, null)), "own edits: a partner's pins on you don't feed your link");
        check(OwnOnly(MotionLooks.PartnerOwn(theirs)), "look own edits: partner pins left out");
        var withPin = MotionLinks.Track(Idle(), MotionLooks.PartnerOwn(theirs), "j_sebo_a", 1, CancellationToken.None);
        var withoutPin = MotionLinks.Track(Idle(), MotionLooks.PartnerOwn([theirs[0] with { Pins = [new(PinChains.FootL)], Keys = [Key(0, (PinChains.FootL, target.ToBone()))] }, offset]),
            "j_sebo_a", 1, CancellationToken.None);
        check(withPin.Print == withoutPin.Print, "pins both ways: each track ignores the other's pin");
        PartnerTracks(check);
    }

    private static LinkView View(WorkspaceKey key, TimelineDocument doc, MotionClip played, float? size) =>
        new(key, key.IsSelf ? "You" : "Partner One", "chara/x.pap", 0, played, doc, false, size);

    /// <summary>A partner pin's track: planned as a look's, one per pin, kept by its key, and in what a save remembers.</summary>
    private static void PartnerTracks(Action<bool, string> check)
    {
        var you = WorkspaceKey.Self;
        var partnerKey = new WorkspaceKey(PartnerId);
        var pin = new MotionPin("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner());
        var theirs = new TimelineDocument(30, 30, null, [], 1);
        var played = Idle();
        var me = View(you, theirs, played, 1);
        var partner = View(partnerKey, theirs, played, 1.25f);
        var (state, inputs) = PartnerLinks.Plan(you, MotionPins.AsLink(pin), LinkFollow.Pin, me, partner, true, true);
        check(state == LinkState.On && inputs is { Follow: LinkFollow.Pin, Ratio: 1.25f } && LinkInputs.SameJoin(inputs.Link, MotionPins.AsLink(pin)),
            "plan: a pin's track reads the partner's own edits as a look does");
        check(PartnerLinks.Plan(you, MotionPins.AsLink(pin), LinkFollow.Pin, me, null, true, true).State == LinkState.NotOpen &&
              PartnerLinks.Plan(you, MotionPins.AsLink(pin), LinkFollow.Pin, me, partner with { GamePath = "chara/other.pap" }, true, true).State == LinkState.OtherClip,
            "plan: pin NotOpen and OtherClip");
        check(!inputs!.Equals(inputs with { Follow = LinkFollow.Look }) && inputs.Equals(inputs with { }), "inputs: a pin and a look on the same bone don't share a build");

        var layer = PinLayer([pin, new(PinChains.FootL, RelativeTo: "j_sebo_a", Partner: Partner())], [Key(0, ("j_te_l", T(Vector3.Zero)))]);
        check(MotionLinks.TrackKeys(layer).SequenceEqual(["m1/j_te_l", "m1/j_asi_d_l"]) && MotionLinks.Tracked(layer) &&
              !MotionLinks.TrackKeys(PinLayer([new("j_te_l")])).Any(), "partner links: a pin layer's track keys, one per partner pin");
        var mine = new TimelineDocument(30, 30, null, [], 1) { Motion = [layer] };
        using var links = new PartnerLinks((_, _) => { });
        var mySession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        var theirSession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        LinkTarget[] targets =
        [
            new(you, new LinkCandidate(you, "You", "chara/x.pap", 0, mine, false, null), () => View(you, mine, played, 1), mySession),
            new(partnerKey, new LinkCandidate(partnerKey, "Partner One", "chara/x.pap", 0, theirs, false, null), () => View(partnerKey, theirs, played, 1), theirSession),
        ];
        links.UpdateViews(targets, true, _ => true);
        for (var until = Environment.TickCount64 + 10_000; mySession.LinksBuilding && Environment.TickCount64 < until;)
        {
            Thread.Sleep(5);
            links.UpdateViews(targets, true, _ => true);
        }
        check(mySession.Links.For("m1/j_te_l") is { } hand && mySession.Links.For("m1/j_asi_d_l") != null && mySession.Links.For("m1") == null &&
              mySession.LinkStates.GetValueOrDefault("m1/j_te_l") == LinkState.On && mySession.LinkStates.GetValueOrDefault("m1/j_asi_d_l") == LinkState.On &&
              hand.After.SequenceEqual(MotionLinks.Track(played, [], "j_sebo_a", 1, default).After),
            "partner links: two partner pins in one layer get two tracks");

        var set = mySession.Links;
        var prints = MotionLinks.Prints(mine.Motion, set);
        check(prints.Count == 1 && prints["m1/j_te_l"] == set.For("m1/j_te_l")!.Print, "prints: a partner pin's print is kept by its track key");
        check(MotionLinks.Unsaved(mine.Motion, set, MotionLinks.NoPrints) && !MotionLinks.Unsaved(mine.Motion, set, prints),
            "unsaved: a partner pin without a saved print is unsaved");
        PartnerTargets(check);
    }

    /// <summary>Keys, Pin here and the gizmo on a partner pin: its spot and turn in the partner bone's space at the frame.</summary>
    private static void PartnerTargets(Action<bool, string> check)
    {
        var body = Body();
        var index = MotionEvaluator.Index(body);
        var beforeModel = MotionEvaluator.ModelSpace(body, Row(Idle(), 15));
        var track = MovingSpine();
        var links = Tracks(("m1/j_te_l", track));
        var layer = PinLayer([new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner())]);
        var on = track.At(15).After;
        var spot = BonePosing.PinTargets(layer, 15, ["j_te_l"], index, beforeModel, 0, true, links);
        check(spot is [{ Bone: "j_te_l" } hand] && Vector3.Distance(hand.Value.Position, MotionEvaluator.Relative(on, beforeModel[HandL]).Position) < 1e-5f &&
              Degrees(hand.Value.Rotation, MotionEvaluator.Relative(on, beforeModel[HandL]).Rotation) < .01f,
            "pin targets: a partner pin's spot is in the partner bone's space");
        check(BonePosing.PinTargets(layer, 15, ["j_te_l"], index, beforeModel, 0, true).Count == 0 &&
              BonePosing.PinTargets(layer, 15, ["j_te_l"], index, beforeModel, 0, true, MotionLinkSet.Empty).Count == 0,
            "pin targets: a partner pin without its track has no target");
        check(spot.Count == 1 && Vector3.Distance(spot[0].Value.Position, MotionEvaluator.Relative(beforeModel[SpineA], beforeModel[HandL]).Position) > .1f,
            "pin targets: same-name own bone is not used");
        var frames = new BonePosing.BoneFrames(body, index, Row(Idle(), 15), beforeModel, Row(Idle(), 15), beforeModel, beforeModel, false, layer, false, links, 15);
        check(Degrees(frames.Space("j_te_l"), on.Rotation) < .01f && Degrees(frames.Space("j_te_l"), beforeModel[SpineA].Rotation) > 1,
            "pin targets: a partner pin's gizmo turns in the partner bone's space");
        PartnerAttach(check);
    }

    /// <summary>The Attach popup and the Actor row: the key it sets, where, the pin it makes, when it keys, and the texts.</summary>
    private static void PartnerAttach(Action<bool, string> check)
    {
        var spot = new MotionTransform(new Vector3(.1f, .2f, .3f), Q(Vector3.UnitY, 20), new Vector3(1.1f));
        check(PinPartners.AttachKey(spot, false) == spot && PinPartners.AttachKey(spot, true) == new MotionTransform(Vector3.Zero, spot.Rotation, Vector3.One),
            "attach: the gap kept keys the spot, snap puts the joint on the bone and keeps the turn");
        var layer = PinLayer([new("j_te_l", Planted: true, Floor: true)], start: 10, end: 40);
        check(PinPartners.AttachFrame(layer, 0) == 10 && PinPartners.AttachFrame(layer, 25) == 25 && PinPartners.AttachFrame(layer, 90) == 40,
            "attach: keys at the playhead, kept inside the layer");
        var view = View(new WorkspaceKey(PartnerId), new TimelineDocument(30, 30, null, [], 1), Idle(), 1);
        check(PinPartners.Attached(layer.Pins[0], view, "j_sebo_a") == new MotionPin("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner()),
            "attach: the pin follows the partner's bone, keyed, off the floor");
        // One step: the pin attached and keyed together, from a track read for the attach as the partner links will read it.
        var played = Idle();
        var sized = view with { Played = played, Size = 1.25f };
        var track = PinPartners.AttachTrack(sized, "j_sebo_a", 1, CancellationToken.None);
        check(track.Print == MotionLinks.Track(played, MotionLooks.PartnerOwn(sized.Document.Motion), "j_sebo_a", 1.25f, default).Print,
            "attach: its track is the one the pin will follow, at the partners' size ratio");
        var model = MotionEvaluator.ModelSpace(Body(), Row(Idle(), 12));
        var gap = PinPartners.AttachSpot(model, HandL, track, 12, false);
        check(gap == (MotionEvaluator.Relative(track.At(12).After, model[HandL]) with { Scale = Vector3.One }) &&
              PinPartners.AttachSpot(model, HandL, track, 12, true) == PinPartners.AttachKey(gap, true),
            "attach: the key is the bone's spot on the partner bone at the frame, or snapped onto it");
        var plainDoc = MotionEdits.PinBones(MotionEdits.Add(new TimelineDocument(100, 100, null, [], 1), MotionLayerKind.Pin, 0, 100, out var pinKey, out _), pinKey, ["j_te_l"]);
        var attachedDoc = PinPartners.Attach(plainDoc, pinKey, MotionEdits.Find(plainDoc, pinKey)!.Pins[0], view, "j_sebo_a", 12, gap);
        check(MotionEdits.Find(attachedDoc, pinKey) is { Pins: [{ Partner: not null, RelativeTo: "j_sebo_a", Planted: false }], Keys: [{ Frame: 12 } keyed] } &&
              keyed.Bones["j_te_l"] == gap.ToBone(), "attach: one change attaches the pin and keys it");
        var you = WorkspaceKey.Self;
        LinkCandidate Candidate(WorkspaceKey key, string name) => new(key, name, "chara/x.pap", 0, view.Document, false, null);
        check(PinPartners.Actors(you, "Aria", [Candidate(you, "You"), Candidate(view.Key, "Partner One")], you, null).SequenceEqual([(you, "You"), (view.Key, "Partner One")]) &&
              PinPartners.Actors(view.Key, "Partner One", [Candidate(you, "You"), Candidate(view.Key, "Partner One")], view.Key, null).SequenceEqual([(view.Key, "Partner One"), (you, "You")]),
            "actor row: this actor first, then each partner by name");
        check(PinPartners.Actors(you, "Aria", [], view.Key, "Male Char").SequenceEqual([(you, "You"), (view.Key, "Male Char")]) &&
              PinPartners.Actors(you, "Aria", [], view.Key, null).SequenceEqual([(you, "You"), (view.Key, "A partner")]),
            "actor row: the partner a pin rides stays listed while its clip is closed");
        check(new TimelineDocument(30, 30, null, [], 1) { Motion = [PinLayer([new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner())], [Key(0, ("j_te_l", T(Vector3.Zero)))])] }.MotionChanged,
            "save: a clip whose only edit is a partner pin still bakes");
        string? Names(Guid? preset) => preset == PartnerId ? "Male Char" : null;
        var link = MotionPins.AsLink(new MotionPin("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner()));
        check(TimelineWindowViews.PinStateText(LinkState.On, link, Names, "You") == "Follows Male Char's " + AnimationPresentation.BoneName("j_sebo_a") + "." &&
              TimelineWindowViews.PinStateText(LinkState.NotOpen, link, Names, "You") == "Open a clip on Male Char to use this pin." &&
              TimelineWindowViews.PinStateText(LinkState.Despawned, link, Names, "You") == TimelineWindowViews.LinkStateText(LinkState.Despawned, link, Names, "You") &&
              TimelineWindowViews.PinStateText(null, link, Names, "You") == null,
            "pin state: follows the partner's bone, or says to open their clip");

        // The save footer, Duplicate to and Sync with, and a bake's warnings.
        var pinLayer = PinLayer([new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner())], [Key(0, ("j_te_l", T(Vector3.Zero)))]);
        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [pinLayer] };
        var off = ImmutableDictionary<string, LinkState>.Empty.Add("m1/j_te_l", LinkState.NotOpen);
        check(TimelineWindowViews.LinkOffWarning(doc, off, Names) == TimelineWindowViews.PinOffNamed("Male Char") &&
              TimelineWindowViews.LinkOffWarning(doc, off, _ => null) == TimelineWindowViews.PinOffWarning &&
              TimelineWindowViews.LinkOffWarning(doc, off.SetItem("m1/j_te_l", LinkState.On), Names) == null &&
              TimelineWindowViews.LinkOffWarning(doc with { Motion = [pinLayer with { Keys = [] }] }, off, Names) == null,
            "views: an off partner pin warns by name");
        var linkLayer = new MotionLayer("m2", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Link: new MotionLink("j_te_r", PartnerId, "j_te_l", "chara/x.pap", 0));
        check(TimelineWindowViews.LinkOffWarning(doc with { Motion = [pinLayer, linkLayer] }, off.Add("m2", LinkState.NotOpen), Names) ==
              TimelineWindowViews.LinkOffNamed("Male Char"), "views: link warning before pin warning");
        check(LayerShare.PointsAt(pinLayer, new WorkspaceKey(PartnerId)) && !LayerShare.PointsAt(pinLayer, WorkspaceKey.Self) &&
              !LayerShare.PointsAt(PinLayer([new("j_te_l")]), new WorkspaceKey(PartnerId)),
            "sync: a pin layer pinned to that actor can't go to it");
        check(TimelineWindowViews.LinkBakeNames(doc, Names, []).SequenceEqual(["Male Char"]), "views: bake names include a partner pin");
    }

    /// <summary>
    /// What a save counts as a change a layer made. A pin holds a planted foot with hip turns of a tenth of a degree,
    /// 2.5 mm at the foot; a save that took those for none wrote the unpinned motion back and the foot jittered in game.
    /// </summary>
    private static void Saving(Action<bool, string> check)
    {
        var before = new MotionTransform(new Vector3(0.1f, 0.9f, 0), Quaternion.Normalize(new Quaternion(0.2f, -0.4f, 0.1f, 0.88f)), Vector3.One);
        Quaternion Turned(float degrees) => Quaternion.Normalize(before.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitX, degrees * MathF.PI / 180));
        check(!AnimationBakeRules.Changed(before, before) && !AnimationBakeRules.Changed(before, before with { Rotation = -before.Rotation }),
            "a save counts a bone the layers left alone, or only flipped to the other hemisphere, as unchanged");
        check(AnimationBakeRules.Changed(before, before with { Rotation = Turned(0.158f) }) &&
              AnimationBakeRules.Changed(before, before with { Rotation = Turned(0.01f) }),
            "a save keeps a pin's hip turns of a tenth of a degree and less");
        check(AnimationBakeRules.Changed(before, before with { Position = before.Position + new Vector3(0, 0, 1e-5f) }) &&
              AnimationBakeRules.Changed(before, before with { Scale = new Vector3(1.0001f) }),
            "a save keeps a layer's moves and scales of a hundredth of a millimetre");
    }

    /// <summary>The gizmo's IK drag: a solve on the pose the layers leave becomes an offset's or a pose's keys.</summary>
    private static void Drags(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        // The arm hangs a little and the elbow bends 60 degrees, so a hand moved 7 cm stays within the arm's reach.
        var before = Rest();
        before[UpperArmL] = before[UpperArmL] with { Rotation = Q(Vector3.UnitZ, -20) };
        before[ForearmL] = before[ForearmL] with { Rotation = Q(Vector3.UnitY, -60) };
        var hand = MotionEvaluator.ModelSpace(body, before)[HandL].Position;
        var near = hand + new Vector3(.05f, 0, -.05f);
        TimelineDocument Doc(MotionLayer layer) => new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };
        MotionLayer Keyed(TimelineDocument doc) => MotionEdits.Find(doc, "m1")!;
        Vector3 Landed(MotionLayer layer) => MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before, [layer], 0))[HandL].Position;

        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
            {
                var layer = BoneLayer(kind, amount);
                var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
                var keyed = Keyed(PoseEdits.Reach(Doc(layer), layer, 0, body, before, through, "j_te_l", near, MotionEvaluator.Weight(layer, 0)));
                var bones = keyed.Keys.Single().Bones;
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight";
                check(Vector3.Distance(Landed(keyed), near) < .001f, $"a drag in {name} lands the hand on the aim");
                check(!bones.ContainsKey("j_te_l") && bones.ContainsKey("j_ude_a_l") && bones.ContainsKey("j_ude_b_l") && bones.Count == 2,
                    $"a drag in {name} keys the upper arm and the forearm, not the hand");
                if (kind == MotionLayerKind.Pose && amount < 1)
                    check(Degrees(bones["j_ude_b_l"].Rotation, MotionEvaluator.ApplyAt(body, before, [keyed], 0)[ForearmL].Rotation) > 1,
                        "a pose at half weight keys past the solved turn, so its blend lands on it");
                if (kind == MotionLayerKind.Offset)
                    check(bones.Values.All(value => value.Position == Vector3.Zero && value.Scale == Vector3.One), $"a drag in {name} keys turns only");
            }

        // A pose key that sets the forearm's position keeps it, and its Moved mark, while its turn changes.
        var moved = new Vector3(.3f, .02f, 0);
        var held = BoneLayer(MotionLayerKind.Pose, 1, [Key(0, ("j_ude_b_l", T(moved, before[ForearmL].Rotation))) with { Moved = ["j_ude_b_l"] }]);
        var heldThrough = MotionEvaluator.ApplyAt(body, before, [held], 0);
        var heldAim = MotionEvaluator.ModelSpace(body, heldThrough)[HandL].Position + new Vector3(.05f, 0, .05f);
        var heldKey = Keyed(PoseEdits.Reach(Doc(held), held, 0, body, before, heldThrough, "j_te_l", heldAim, 1)).Keys.Single();
        check(Vector3.Distance(heldKey.Bones["j_ude_b_l"].Position, moved) < 1e-6f && heldKey.Moved.Contains("j_ude_b_l") &&
              Degrees(heldKey.Bones["j_ude_b_l"].Rotation, before[ForearmL].Rotation) > 1,
            "a drag keeps a pose key's position and Moved mark and changes its turn");

        // A layer at a tenth of its weight can't carry a turn past 18 degrees: its keys stop short of a half turn
        // (which would read back as the opposite way) and the hand still moves toward the aim.
        var chain = PinChains.Chain(body, new("j_te_l"));
        var wide = hand + new Vector3(-.15f, -.1f, .1f);
        var (solvedLocal, solvedModel) = (before.ToArray(), MotionEvaluator.ModelSpace(body, before));
        PinSolver.Reach(body, solvedLocal, solvedModel, chain, wide, PinSolver.Rest(body, chain));
        var faint = BoneLayer(MotionLayerKind.Pose, .1f);
        var faintKeyed = Keyed(PoseEdits.Reach(Doc(faint), faint, 0, body, before, before, "j_te_l", wide, MotionEvaluator.Weight(faint, 0)));
        var faintKeys = faintKeyed.Keys.Single().Bones;
        var faintGain = Vector3.Distance(hand, wide) - Vector3.Distance(Landed(faintKeyed), wide);
        check(chain.Bones.Any(b => Degrees(solvedLocal[b].Rotation, before[b].Rotation) > 18) &&
              faintKeys.All(pair => Quaternion.Dot(pair.Value.Rotation, before[MotionEvaluator.Index(body)[pair.Key]].Rotation) > 0 &&
                  float.IsFinite(pair.Value.Rotation.X) && float.IsFinite(pair.Value.Rotation.Y) && float.IsFinite(pair.Value.Rotation.Z) && float.IsFinite(pair.Value.Rotation.W)) &&
              faintGain > .01f,
            $"a faint layer's keys stop short of a half turn and the hand still moves toward the aim ({faintGain * 1000:0.0} mm nearer)");

        // Beyond reach: the soft reach applies, the keys stay finite.
        var model = MotionEvaluator.ModelSpace(body, before);
        var shoulder = model[UpperArmL].Position;
        var direction = Vector3.Normalize(new Vector3(1, -.5f, .3f));
        var reach = Vector3.Distance(model[ForearmL].Position, shoulder) + Vector3.Distance(hand, model[ForearmL].Position);
        var pose = BoneLayer(MotionLayerKind.Pose, 1);
        var far = Keyed(PoseEdits.Reach(Doc(pose), pose, 0, body, before, before, "j_te_l", shoulder + direction * 10, 1));
        var soft = shoulder + direction * PinSolver.SoftDistance(10, reach, reach - PinSolver.SoftReach(model, chain));
        check(far.Keys.Single().Bones.Values.All(value =>
                  float.IsFinite(value.Position.X) && float.IsFinite(value.Position.Y) && float.IsFinite(value.Position.Z) &&
                  float.IsFinite(value.Rotation.X) && float.IsFinite(value.Rotation.Y) && float.IsFinite(value.Rotation.Z) && float.IsFinite(value.Rotation.W) &&
                  float.IsFinite(value.Scale.X) && float.IsFinite(value.Scale.Y) && float.IsFinite(value.Scale.Z)) &&
              Vector3.Distance(Landed(far), soft) < .001f,
            "a drag beyond reach keys finite turns and the hand falls short on the line to the aim");

        // A long drag: the hand circles three times and the elbow only bends, the forearm never rolls about its own length.
        // Solved from where the drag began, the arm is back as it was once the hand is, its shoulder unrolled.
        var armLimb = PoseEdits.Limb(body, "j_te_l");
        foreach (var fromStart in new[] { false, true })
        {
            var circledDoc = Doc(BoneLayer(MotionLayerKind.Pose, 1));
            var straightRoll = true;
            MotionTransform[] circledPose = before;
            for (var step = 1; step <= 360; step++)
            {
                var angle = step * 3 * MathF.PI / 180;
                var aim = hand + new Vector3(.12f * (MathF.Cos(angle) - 1), .12f * MathF.Sin(angle), .06f * MathF.Sin(2 * angle));
                var layerNow = Keyed(circledDoc);
                // From its start as the gizmo drags: with the limb it found once.
                circledDoc = PoseEdits.Reach(circledDoc, layerNow, 0, body, before, MotionEvaluator.ApplyAt(body, before, [layerNow], 0), "j_te_l", aim, 1,
                    start: fromStart ? before : null, limb: fromStart ? armLimb : null);
                circledPose = MotionEvaluator.ApplyAt(body, before, [Keyed(circledDoc)], 0);
                straightRoll &= Vector3.Distance(MotionEvaluator.ModelSpace(body, circledPose)[HandL].Position, aim) < .001f &&
                                Math.Abs(Roll(Quaternion.Inverse(before[ForearmL].Rotation) * circledPose[ForearmL].Rotation, Vector3.UnitX)) < 1;
            }
            check(straightRoll, $"a long drag{(fromStart ? " from its start" : "")} lands the hand each frame and never rolls the forearm about its length");
            if (fromStart)
                check(Degrees(circledPose[UpperArmL].Rotation, before[UpperArmL].Rotation) < .1f && Degrees(circledPose[ForearmL].Rotation, before[ForearmL].Rotation) < .1f,
                    "a drag from its start that brings the hand back leaves the arm as it was");
        }

        // Nothing to key.
        var unchanged = Doc(pose);
        check(ReferenceEquals(PoseEdits.Reach(unchanged, pose, 0, body, before, before, "j_te_l", hand, 1), unchanged), "a drag that doesn't move the hand keys nothing");
        check(ReferenceEquals(PoseEdits.Reach(unchanged, pose, 0, body, before, before, "j_te_l", near, .01f), unchanged), "a drag in a layer that barely applies keys nothing");
        check(ReferenceEquals(PoseEdits.Reach(unchanged, pose, 0, body, before, before, "j_kosi", near, 1), unchanged), "a bone right under the body has nothing to bend");
        reject(() => PoseEdits.Reach(unchanged, pose, 0, body, before, before, "j_nothing", near, 1), "a drag on a bone the skeleton is missing is refused");

        // When the gizmo's Drag mode is available, and why not.
        var turnless = BoneLayer(MotionLayerKind.Offset, 1) with { Components = PoseComponents.Position };
        check(TimelineWindowViews.DragGizmo(PinLayer([new("j_te_l")]), "j_te_l", body) == "A pin already holds the bone and bends the limb." &&
              TimelineWindowViews.DragGizmo(turnless, "j_te_l", body) == "This layer doesn't turn bones." &&
              TimelineWindowViews.DragGizmo(BoneLayer(MotionLayerKind.Amplitude, 1), "j_te_l", body) == "This layer doesn't turn bones." &&
              TimelineWindowViews.DragGizmo(pose, null, body) == "Select a bone to drag." &&
              TimelineWindowViews.DragGizmo(pose, "j_te_l", body) == null && TimelineWindowViews.DragGizmo(BoneLayer(MotionLayerKind.Offset, 1), "j_te_l", body) == null &&
              TimelineWindowViews.DragGizmo(pose, "j_te_l", null) == null && TimelineWindowViews.DragGizmo(pose, "j_nothing", body) == null &&
              TimelineWindowViews.DragGizmo(pose, "j_kosi", body) == null && TimelineWindowViews.DragGizmo(pose, "j_kosi", body, MotionEvaluator.Index(body)) == null &&
              TimelineWindowViews.DragGizmo(pose, "j_te_l", body, MotionEvaluator.Index(body)) == null &&
              TimelineWindowViews.DragGizmo(pose, "j_nothing", body, MotionEvaluator.Index(body)) == null,
            "Drag needs an offset or pose layer that turns bones and a selected bone; a limb drags, and so do the hips");
    }

    private static MotionLayer BoneLayer(MotionLayerKind kind, float amount, ImmutableArray<MotionKey> keys = default) =>
        new("m1", kind, "Layer 1", 0, 30, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [], keys);

    private static void Views(Action<bool, string> check)
    {
        check(TimelineWindowViews.LayerKinds.Contains(MotionLayerKind.Pin) && TimelineUi.LayerIcon(MotionLayerKind.Pin) != TimelineUi.LayerIcon(MotionLayerKind.Symmetry) &&
              TimelineWindowViews.LayerColour(MotionLayerKind.Pin) == Theme.ModelKind &&
              TimelineWindowViews.LayerKindHint(MotionLayerKind.Pin) == "Hold a bone in place while the limb bends to reach it.",
            "Pin is a kind of its own in the menus, glyphs and colours");
        check(TimelineWindowViews.LayerContent(PinLayer([new(PinChains.FootL), new(PinChains.FootR, Planted: true)], [Key(0, (PinChains.FootL, T(Vector3.Zero)))])) == "2 pins · 1 planted · 1 key" &&
              TimelineWindowViews.LayerContent(PinLayer([new(PinChains.FootL, Planted: true)])) == "1 pin · planted" &&
              TimelineWindowViews.LayerContent(PinLayer([new(PinChains.FootL), new(PinChains.FootR)], [Key(0, (PinChains.FootL, T(Vector3.Zero)))])) == "2 pins · 1 key" &&
              TimelineWindowViews.LayerContent(PinLayer([new(PinChains.FootL)])) == "1 pin · no keys" && TimelineWindowViews.LayerContent(PinLayer([])) == "No pins",
            "a pin layer's content line");
        var sets = BonePosing.LayerBones(PinLayer([new(PinChains.FootL)]), Body());
        var (pinnedSet, changedSet) = sets;
        check(pinnedSet.SetEquals([PinChains.FootL]) && changedSet.IsSupersetOf(["j_asi_a_l", "j_asi_b_l"]) && !changedSet.Contains("j_asi_c_l") &&
              BonePosing.LayerBones(PinLayer([new("j_nothing")]), Body()) is { Pinned.Count: 0, Changed.Count: 0 },
            "pinned and bent bones for colouring; a pin the skeleton can't resolve colours nothing");
        var pinLayer = PinLayer([new(PinChains.FootL)]);
        check(BonePosing.StateOf(PinChains.FootL, pinLayer, 0, null, sets) == BoneState.Pinned &&
              BonePosing.StateOf("j_asi_b_l", pinLayer, 0, null, sets) == BoneState.Changed &&
              BonePosing.StateOf(PinChains.FootL, PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, T(Vector3.Zero)))]), 0, null, sets) == BoneState.Keyed &&
              BonePosing.StateText(BoneState.Pinned, pinLayer) == "Pinned by this layer." && BonePosing.StateText(BoneState.Changed, pinLayer) == "Bent to hold a pin.",
            "pinned bones and chain bones get their states, a key beats both");
        check(PoseEdits.Changes(pinLayer, "j_asi_b_l", changedSet) && !PoseEdits.Changes(pinLayer, "j_kosi", changedSet), "a pin layer changes its chains");
        var doc = new TimelineDocument(100, 100, null, [], 1) with { Motion = [PinLayer([new("j_te_l"), new("j_te_r")], [Key(0, ("j_te_l", T(Vector3.One)))])] };
        check(ReferenceEquals(PoseEdits.Mirror(doc, "m1", [("j_te_l", "j_te_r")], Body(), _ => Rest()), doc), "Mirror leaves pin keys alone: they hold spots, not turns");

        // Pin feet needs both feet.
        var footless = Body() with { Bones = [.. Body().Bones.Take(3)] };
        var refusing = new TimelineEditor(new TimelineDocument(100, 100, null, [], 1));
        check(TimelineWindowViews.CanPinFeet(Body()) && !TimelineWindowViews.CanPinFeet(footless) && !TimelineWindowViews.CanPinFeet(null) &&
              !refusing.AddPinFeet(footless) && refusing.Document.Motion.IsEmpty && refusing.LastError == "This skeleton has no feet to pin." &&
              refusing.AddPinFeet(Body()), "Pin feet needs a skeleton with both feet");
        check(TimelineWindowViews.PinFeetTip(Body()) == TimelineWindowViews.PinFeetHint && TimelineWindowViews.PinFeetTip(footless) == TimelineWindowViews.NoFeet &&
              TimelineWindowViews.PinFeetTip(null) == TimelineWindowViews.SkeletonUnknown, "Pin feet says why it waits while the skeleton is unknown");

        // The gizmo on a pin layer: only on a keyed pinned bone, which it moves.
        var gizmoLayer = PinLayer([new("j_te_l"), new("j_te_r", HoldTurn: false), new(PinChains.FootL, Planted: true)]);
        check(TimelineWindowViews.PinGizmo(gizmoLayer, "j_kubi") == "Pin the selected bone to move it with the gizmo." &&
              TimelineWindowViews.PinGizmo(gizmoLayer, PinChains.FootL) == "Planted pins hold the bone where the motion puts it down." &&
              TimelineWindowViews.PinGizmo(gizmoLayer, "j_te_l") == null && TimelineWindowViews.PinGizmo(gizmoLayer, "j_te_r") == null,
            "the gizmo moves keyed pins only");

        // The bones' frames for a pin layer turn in the pin's space; its targets are the pinned bones' keys, else where they are.
        var relative = PinLayer([new("j_te_l", RelativeTo: "j_sebo_c"), new(PinChains.FootL), new(PinChains.FootR, Planted: true)], [Key(5, (PinChains.FootL, T(Vector3.One)))]);
        var swayed = Rest();
        swayed[Chest] = swayed[Chest] with { Rotation = Q(Vector3.UnitY, 30) };
        var beforeModel = MotionEvaluator.ModelSpace(Body(), swayed);
        var index = MotionEvaluator.Index(Body());
        var frames = new BonePosing.BoneFrames(Body(), index, swayed, beforeModel, swayed, beforeModel, beforeModel, false, relative);
        check(Degrees(frames.Space("j_te_l"), beforeModel[Chest].Rotation) < .01f && frames.Space(PinChains.FootL) == Quaternion.Identity,
            "a pin's bone turns in its relative bone's space, else the character's");
        check(frames.ThroughPosition("j_te_l") == beforeModel[HandL].Position && frames.ThroughPosition("j_nothing") == null,
            "the frames give a bone's position through the layer, none for a bone they lack");
        var pinTargets = BonePosing.PinTargets(relative, 5, ["j_te_l", PinChains.FootL, PinChains.FootR, "j_kubi"], index, beforeModel, 0, false);
        var spots = BonePosing.PinTargets(relative, 5, ["j_te_l", PinChains.FootL], index, beforeModel, 0, true);
        var handSpot = MotionEvaluator.Relative(beforeModel[Chest], beforeModel[HandL]);
        check(pinTargets.Select(t => t.Bone).SequenceEqual(["j_te_l", PinChains.FootL]) && pinTargets[1].Value == MotionTransform.From(T(Vector3.One)) &&
              Vector3.Distance(pinTargets[0].Value.Position, handSpot.Position) < 1e-5f &&
              Vector3.Distance(spots[1].Value.Position, beforeModel[FootL].Position) < 1e-5f,
            "pin targets are keyed pinned bones, at their key or where they are; Pin here takes where they are");

        // The ball turns a pin's key when the pin holds its turn too (review 2026-11-19): the primary must, and only such pins turn.
        var ballTargets = BonePosing.PinTargets(gizmoLayer, 5, ["j_te_l", "j_te_r", PinChains.FootL], index, beforeModel, 0, false);
        var reversed = BonePosing.PinTargets(gizmoLayer, 5, ["j_te_r", "j_te_l"], index, beforeModel, 0, false);
        check(BonePosing.BallPins(gizmoLayer, "j_te_l", ballTargets).Select(t => t.Bone).SequenceEqual(["j_te_l"]) &&
              BonePosing.BallPins(gizmoLayer, "j_te_r", reversed).Count == 0 && BonePosing.BallPins(gizmoLayer, "j_kubi", ballTargets).Count == 0 &&
              BonePosing.BallPins(gizmoLayer, null, ballTargets).Count == 0,
            "the ball turns pins that hold their turn, and only when the selected bone is one");
        var ballFrames = new BonePosing.BoneFrames(Body(), index, swayed, beforeModel, swayed, beforeModel, beforeModel, false, gizmoLayer);
        var ballPin = BonePosing.BallPins(gizmoLayer, "j_te_l", ballTargets)[0];
        var ballTurn = Q(Vector3.UnitY, 30);
        var ballDoc = PoseEdits.Turn(new TimelineDocument(30, 30, null, [], 1) { Motion = [gizmoLayer] }, gizmoLayer.Key, 5, [ballPin], ballTurn, ballFrames.Space);
        var ballKey = MotionTransform.From(ballDoc.Motion[0].Keys.Single(key => key.Frame == 5).Bones["j_te_l"]);
        check(Vector3.Distance(ballKey.Position, ballPin.Value.Position) < 1e-6f &&
              Degrees(ballFrames.Space("j_te_l") * ballKey.Rotation, ballTurn * ballFrames.Space("j_te_l") * ballPin.Value.Rotation) < .01f,
            "the ball keys the pin's turn as the character sees it, the spot staying");

        // The clip animates every bone of the body; a custom tail hangs off the hips that no standard skeleton has.
        var game = Body();
        var made = game with { Bones = [.. game.Bones, new("j_custom_a", Kosi, 0, T(new Vector3(0, 0, -.1f))), new("j_custom_b", 24, 0, T(new Vector3(0, 0, -.1f))),
            new("j_custom_c", 25, 0, T(new Vector3(0, 0, -.1f)))] };
        var candidate = new SkeletonCandidate(new SkeletonSource(SkeletonSourceKind.Game, new AnimationResource("chara/a.pap", "a.pap", "hash")), made, 0, "");
        var clip = new AnimationClip("chara/a.pap", "loop", 0, 0, 1, "s.sklb",
            Resolution: new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate, TrackBones: [.. Enumerable.Range(0, game.Bones.Length).Select(b => (short)b)],
                Standards: [new StandardSkeleton(SkeletonStandard.Vanilla, game, "game")]));
        var tailPin = new TimelineDocument(100, 100, null, [], 1) with { Motion = [PinLayer([new("j_custom_c", Planted: true)])] };
        check(TimelineWindowViews.PinnedBones(tailPin.Motion[0], clip.Resolution?.Selected?.Skeleton).Order().SequenceEqual(new[] { "j_custom_a", "j_custom_b", "j_custom_c" }) &&
              TimelineWindowViews.LayerBonesWarning(tailPin, clip, clip.Resolution?.Selected?.Skeleton) is { } warning && warning.Contains("j_custom_b", StringComparison.Ordinal),
            "a pin bending bones outside the standard skeletons warns like a keyed layer");
        check(TimelineWindowViews.BonesProblem(tailPin with { ExcludedBones = ["j_custom_b"] }, clip with { Resolution = clip.Resolution! with { TrackBones = [.. Enumerable.Range(0, made.Bones.Length).Select(b => (short)b)] } }, clip.Resolution?.Selected?.Skeleton, null) is { } problem &&
              problem.Contains("j_custom_b", StringComparison.Ordinal), "a pin bending a bone left out of the save refuses to save");
    }

    private static void Edits(Action<bool, string> check)
    {
        var doc = new TimelineDocument(100, 100, null, [], 1);
        var plain = MotionEdits.Add(doc, MotionLayerKind.Pin, 0, 100, out var plainKey, out _);
        check(MotionEdits.Find(plain, plainKey) is { Name: "Pin 1", Components: PoseComponents.Rotation | PoseComponents.Position, Interpolation: MotionInterpolation.Smooth, Pins.IsEmpty: true },
            "a new pin layer is named Pin 1 and has no pins");
        var feet = MotionEdits.AddPinFeet(doc, out var key, out var error);
        var layer = MotionEdits.Find(feet, key)!;
        check(error == null && layer is { Kind: MotionLayerKind.Pin, Name: "Pin feet", Start: 0, End: 100, FadeIn: 0, FadeOut: 0 } &&
              layer.Pins.Select(p => p.Bone).SequenceEqual([PinChains.FootL, PinChains.FootR]) &&
              layer.Pins.All(p => p is { Planted: true, HoldTurn: true, Sensitivity: PinSensitivity.Normal }), "Pin feet plants both feet, turn held");
        var added = MotionEdits.PinBones(feet, key, ["j_te_l", "j_te_l", "", PinChains.FootL]);
        check(MotionEdits.Find(added, key)!.Pins.Select(p => p.Bone).SequenceEqual([PinChains.FootL, PinChains.FootR, "j_te_l"]) &&
              ReferenceEquals(MotionEdits.PinBones(added, key, [PinChains.FootL]), added) && MotionEdits.Find(added, key)!.Pins[2].Planted, "pinning adds new bones once, planted");
        added = MotionEdits.SetPin(added, key, new("j_te_l"));
        var keyed = MotionEdits.SetKey(added, key, 5, "j_te_l", T(Vector3.One));
        check(MotionEdits.Find(keyed, key)!.Keys.Single().Bones.ContainsKey("j_te_l") && ReferenceEquals(MotionEdits.SetKey(keyed, key, 5, PinChains.FootL, T(Vector3.One)), keyed) &&
              ReferenceEquals(MotionEdits.SetKey(keyed, key, 5, "j_kubi", T(Vector3.One)), keyed), "only keyed pins take keys");
        var plantedHand = MotionEdits.SetPin(keyed, key, new("j_te_l", Planted: true));
        check(MotionEdits.Find(plantedHand, key)!.Keys.IsEmpty && MotionEdits.Find(plantedHand, key)!.Pins[2].Planted, "switching a pin to planted drops its keys");
        var riding = MotionEdits.SetPin(keyed, key, new("j_te_l", RelativeTo: "j_sebo_c"));
        var holding = MotionEdits.SetPin(keyed, key, new("j_te_l", HoldTurn: false));
        check(MotionEdits.Find(riding, key)! is { Keys.IsEmpty: true } rides && rides.Pins[2].RelativeTo == "j_sebo_c" &&
              MotionEdits.Find(holding, key)!.Keys.Single().Bones.ContainsKey("j_te_l"),
            "a pin that rides with another bone drops its keys, whose spots meant somewhere else; other settings keep them");
        var bent = MotionEdits.SetPin(keyed, key, MotionEdits.Find(keyed, key)!.Pins[2] with { Bend = 30 });
        check(MotionEdits.Find(bent, key)! is { Keys: [_] } bentLayer && bentLayer.Pins[2].Bend == 30, "a pin's bend changes without dropping its keys");
        check(MotionEdits.Find(MotionEdits.RemovePin(keyed, key, "j_te_l"), key) is { Keys.IsEmpty: true } removed && removed.Pins.Length == 2,
            "removing a pin drops it and its keys");
        check(ReferenceEquals(MotionEdits.SetPin(keyed, key, new("j_nothing")), keyed) && ReferenceEquals(MotionEdits.SetPin(keyed, key, MotionEdits.Find(keyed, key)!.Pins[2]), keyed),
            "setting a pin that isn't there or hasn't changed changes nothing");
        // Based on `feet`, where `layer` is the stored record, so the pins are the only difference.
        var replaced = MotionEdits.Replace(feet, layer with { Pins = [new(PinChains.FootL, Planted: true, HoldTurn: false), layer.Pins[1]] });
        check(!ReferenceEquals(replaced, feet) && MotionEdits.Find(replaced, key)!.Pins[0].HoldTurn == false, "Replace commits a change to the pins alone");
        var spot = new MotionTransform(new Vector3(1, 2, 3), Quaternion.Identity, Vector3.One);
        check(PoseEdits.Value(layer, PinChains.FootL, 0, spot) == spot && PoseEdits.Value(MotionEdits.Find(keyed, key)!, "j_te_l", 5, spot) == MotionTransform.From(T(Vector3.One)),
            "a pin's value is its key, else the spot it is at");

        var editor = new TimelineEditor(doc);
        check(editor.AddPinFeet() && MotionEdits.Find(editor.Document, editor.SelectedLayer) is { Name: "Pin feet" }, "the editor adds Pin feet and selects it");
        var feetKey = editor.SelectedLayer;
        check(editor.PinSelected(["j_te_l"]) && editor.SelectedLayer == feetKey && MotionEdits.Find(editor.Document, feetKey)!.Pins.Length == 3,
            "Pin selected adds to the selected pin layer");
        var fresh = new TimelineEditor(doc);
        check(fresh.PinSelected(["j_te_r"]) && MotionEdits.Find(fresh.Document, fresh.SelectedLayer) is { Kind: MotionLayerKind.Pin } made &&
              made.Pins.Single().Bone == "j_te_r" && fresh.Document.Motion.Length == 1, "with no pin layer selected, Pin selected adds one");
        fresh.Undo();
        check(fresh.Document.Motion.IsEmpty, "adding a pin layer for the selection is one undo step");
        check(!new TimelineEditor(doc).PinSelected([]), "Pin selected needs a bone");
    }

    /// <summary>
    /// 31 samples over one second (frames 0 to 30) on <see cref="Body"/>: the chest sways 10° about Y, the
    /// left foot turns 3° either way about Y while the hips and the ankle stay put, the tail waves.
    /// </summary>
    private static MotionClip Idle(bool loops = false)
    {
        var poses = Enumerable.Range(0, 31).Select(i =>
        {
            var phase = 2 * MathF.PI * i / 30;
            var pose = Rest();
            pose[Chest] = pose[Chest] with { Rotation = Q(Vector3.UnitY, 10 * MathF.Sin(phase)) };
            pose[FootL] = pose[FootL] with { Rotation = Q(Vector3.UnitY, 3 * MathF.Sin(phase)) };
            pose[TailB] = pose[TailB] with { Rotation = Q(Vector3.UnitY, 15 * MathF.Sin(phase)) };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        var made = MotionClip.FromPoses(Body(), 1, poses);
        var clip = new MotionClip(Body(), 1, made.Samples) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    /// <summary>
    /// A straight left leg whose hips bob 6 mm up over samples 10-25 (3 s, 31 samples): the foot rises with
    /// them but stays down, so its held spot, an average, is out of the straight leg's reach while they're up.
    /// </summary>
    private static MotionClip StraightBob()
    {
        var poses = Enumerable.Range(0, 31).Select(i =>
        {
            var up = AnimationPoseRules.SmoothStep(Math.Clamp((i - 10) / 5f, 0, 1)) - AnimationPoseRules.SmoothStep(Math.Clamp((i - 20) / 5f, 0, 1));
            var pose = Rest();
            pose[Kosi] = pose[Kosi] with { Position = new Vector3(0, .006f * up, 0) };
            pose[KneeL] = pose[KneeL] with { Rotation = Quaternion.Identity };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        return MotionClip.FromPoses(Body(), 3, poses);
    }

    /// <summary>The whole body rising 30 cm over samples 10-20 of a second (31 samples), standing in the rest pose.</summary>
    private static MotionClip Rising()
    {
        var poses = Enumerable.Range(0, 31).Select(i =>
        {
            var pose = Rest();
            pose[Hara] = pose[Hara] with { Position = pose[Hara].Position + new Vector3(0, .3f * AnimationPoseRules.SmoothStep(Math.Clamp((i - 10) / 10f, 0, 1)), 0) };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        return MotionClip.FromPoses(Body(), 1, poses);
    }

    /// <summary>Standing still for a second (31 samples), the hips <paramref name="drop"/> lower and the left foot tipped <paramref name="tilt"/>° about X.</summary>
    private static MotionClip Sunk(float drop, float tilt)
    {
        var pose = Rest();
        pose[Hara] = pose[Hara] with { Position = pose[Hara].Position - new Vector3(0, drop, 0) };
        pose[FootL] = pose[FootL] with { Rotation = Q(Vector3.UnitX, tilt) };
        var bones = pose.Select(value => value.ToBone()).ToArray();
        return MotionClip.FromPoses(Body(), 1, [.. Enumerable.Repeat(bones, 31)]);
    }

    /// <summary>Standing for a second (31 samples), the hips <paramref name="drop"/> lower, the left foot turning 90° about Y over samples 10-20.</summary>
    private static MotionClip SunkTurning(float drop)
    {
        var poses = Enumerable.Range(0, 31).Select(i =>
        {
            var pose = Rest();
            pose[Hara] = pose[Hara] with { Position = pose[Hara].Position - new Vector3(0, drop, 0) };
            pose[FootL] = pose[FootL] with { Rotation = Q(Vector3.UnitY, 90 * Math.Clamp((i - 10) / 10f, 0, 1)) };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        return MotionClip.FromPoses(Body(), 1, poses);
    }

    /// <summary>
    /// Standing still for 3 s (31 samples) on a straight left leg, the hips <paramref name="lift"/> higher, the foot turned as the rest
    /// pose has it and then <paramref name="tilt"/>° toes down.
    /// </summary>
    private static MotionClip StraightAbove(float lift, float tilt = 0)
    {
        var pose = Rest();
        pose[Hara] = pose[Hara] with { Position = pose[Hara].Position + new Vector3(0, lift, 0) };
        pose[KneeL] = pose[KneeL] with { Rotation = Quaternion.Identity };
        pose[FootL] = pose[FootL] with { Rotation = Q(Vector3.UnitX, 20 + tilt) };
        var bones = pose.Select(value => value.ToBone()).ToArray();
        return MotionClip.FromPoses(Body(), 3, [.. Enumerable.Repeat(bones, 31)]);
    }

    private static MotionTransform[] Row(MotionClip clip, int sample) => [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))];

    private static bool All(MotionClip clip, Func<int, bool> sample) => Enumerable.Range(0, clip.Samples).All(sample);

    /// <summary>Whether every bone of samples <paramref name="first"/> to <paramref name="last"/> (-1: the end) is the same in both clips.</summary>
    private static bool SameRows(MotionClip a, MotionClip b, int first = 0, int last = -1) =>
        Enumerable.Range(first, (last < 0 ? a.Samples - 1 : last) - first + 1).All(i => Row(a, i).SequenceEqual(Row(b, i)));

    private static Vector3 Foot(MotionClip clip, int sample, int bone = FootL) => MotionEvaluator.ModelSpace(Body(), Row(clip, sample))[bone].Position;

    /// <summary>A point 15 cm along the foot, where a sole meets the floor.</summary>
    private static Vector3 SolePoint(MotionClip clip, int sample)
    {
        var foot = MotionEvaluator.ModelSpace(Body(), Row(clip, sample))[FootL];
        return foot.Position + Vector3.Transform(new Vector3(0, 0, .15f), foot.Rotation);
    }

    /// <summary>The left hand's spot at <paramref name="sample"/>, moved <paramref name="outward"/> along the line from the upper arm.</summary>
    private static MotionTransform HandSpot(MotionClip clip, int sample, float outward)
    {
        var model = MotionEvaluator.ModelSpace(Body(), Row(clip, sample));
        return model[HandL] with { Position = model[HandL].Position + Vector3.Normalize(model[HandL].Position - model[UpperArmL].Position) * outward };
    }

    private static MotionTransform RightSpot(MotionClip clip)
    {
        var foot = MotionEvaluator.ModelSpace(Body(), Row(clip, 0))[FootR];
        return foot with { Position = foot.Position + new Vector3(-.02f, 0, .01f) };
    }

    private static void Clips(Action<bool, string> check, Action<Action, string> reject)
    {
        var original = Idle();
        var body = Body();
        var spot = MotionEvaluator.ModelSpace(body, Row(original, 0))[FootL];
        var target = spot with { Position = spot.Position + new Vector3(.03f, 0, .02f) };
        var pinned = Idle();
        MotionEvaluator.Apply(pinned, [PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone()))])]);
        check(All(pinned, i => Vector3.Distance(MotionEvaluator.ModelSpace(body, Row(pinned, i))[FootL].Position, target.Position) < 1e-4f &&
                               Degrees(MotionEvaluator.ModelSpace(body, Row(pinned, i))[FootL].Rotation, target.Rotation) < .01f),
            "one key holds the foot's spot and turn all through");
        var none = Idle();
        MotionEvaluator.Apply(none, [PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone()))], amount: 0)]);
        check(SameRows(none, original), "pull 0 leaves the motion");
        var half = Idle();
        MotionEvaluator.Apply(half, [PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone()))], amount: .5f)]);
        check(Vector3.Distance(Foot(half, 0), Vector3.Lerp(Foot(original, 0), target.Position, .5f)) < 1e-4f, "a half pull puts the end halfway along the straight path");
        var position = Idle();
        MotionEvaluator.Apply(position, [PinLayer([new(PinChains.FootL, HoldTurn: false)], [Key(0, (PinChains.FootL, target.ToBone()))])]);
        check(Vector3.Distance(Foot(position, 10), target.Position) < 1e-4f &&
              Degrees(MotionEvaluator.ModelSpace(body, Row(position, 10))[FootL].Rotation, target.Rotation) > 1, "position only leaves the turn to the motion");
        var faded = Idle();
        MotionEvaluator.Apply(faded, [PinLayer([new(PinChains.FootL)], [Key(10, (PinChains.FootL, target.ToBone()))], start: 10, end: 25, fadeIn: 5, fadeOut: 5)]);
        // A smoothstep fade moves at most 1.5 times its average speed: 3.6 cm over 5 frames is about 1.1 cm a frame at its fastest.
        var fastest = 1.6f * Vector3.Distance(target.Position, spot.Position) / 5;
        check(SameRows(faded, original, 0, 9) && Enumerable.Range(10, 15).All(i => Vector3.Distance(Foot(faded, i), Foot(faded, i - 1)) < fastest),
            "a faded section moves the foot without a pop");
        // Review focus 4: a far pin through a fade moves the end on the straight path from the motion's spot, by the fade's weight.
        var lifted = spot with { Position = spot.Position + new Vector3(0, .1f, .05f) };
        var fadingLayer = PinLayer([new(PinChains.FootL)], [Key(10, (PinChains.FootL, lifted.ToBone()))], start: 10, end: 30, fadeIn: 8);
        var fading = Idle();
        MotionEvaluator.Apply(fading, [fadingLayer]);
        check(Enumerable.Range(10, 10).All(i => Vector3.Distance(Foot(fading, i),
                  Vector3.Lerp(Foot(original, i), lifted.Position, MotionEvaluator.Weight(fadingLayer, fading.Frame(i), 30))) < 1e-4f),
            "a fade slides the end along the straight path from the motion to the pin");
        var two = Idle();
        var far = target with { Position = target.Position + new Vector3(0, 0, .04f) };
        MotionEvaluator.Apply(two, [PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone())), Key(30, (PinChains.FootL, far.ToBone()))])]);
        check(Vector3.Distance(Foot(two, 15), Vector3.Lerp(target.Position, far.Position, .5f)) < 1e-3f, "two keys move the foot between spots the layer's way");
        var looping = Idle(loops: true);
        MotionEvaluator.Apply(looping, [PinLayer([new(PinChains.FootL)], [Key(5, (PinChains.FootL, target.ToBone())), Key(20, (PinChains.FootL, far.ToBone()))])]);
        check(Vector3.Distance(Foot(looping, 0), Foot(looping, 30)) < 1e-3f, "keys wrap round a loop the layer covers");

        // A planted foot's held spot comes in where the straight leg can't reach it, so the foot holds still all through.
        var bob = StraightBob();
        var plantedFoot = PinLayer([new(PinChains.FootL, Planted: true)], end: 90);
        var heldAt = MotionEvaluator.Planted(bob, plantedFoot)[PinChains.FootL];
        var bobbed = StraightBob();
        MotionEvaluator.Apply(bobbed, [plantedFoot]);
        var feet = Enumerable.Range(0, bobbed.Samples).Select(i => Foot(bobbed, i)).ToArray();
        check(heldAt.Stretches is [{ First: 0, Last: 30 }] && feet.All(foot => Vector3.Distance(foot, heldAt.Stretches[0].Held.Position) < 1e-4f),
            "a planted foot held where the straight leg can't reach comes in until it can, and holds still");
        // The straight leg has no soft zone, so the spot comes in exactly to where the foot is with the hips up.
        check(MathF.Abs(heldAt.Stretches[0].Held.Position.Y - Enumerable.Range(0, bob.Samples).Max(i => Foot(bob, i).Y)) < 1e-5f &&
              MathF.Abs(heldAt.Stretches[0].Held.Position.X - Foot(bob, 0).X) < 1e-5f && MathF.Abs(heldAt.Stretches[0].Held.Position.Z - Foot(bob, 0).Z) < 1e-5f,
            "the held spot comes in only as far as the motion's own feet went");

        // On the floor: a foot the hips sink 2 cm into it, tipped 10°, comes up flat on it as the rest pose stands it.
        var rest = Model()[FootL];
        float Tilt(MotionClip clip, int sample) =>
            MathF.Acos(Math.Clamp(Vector3.Transform(Vector3.Transform(Vector3.UnitY, Quaternion.Inverse(rest.Rotation)), MotionEvaluator.ModelSpace(body, Row(clip, sample))[FootL].Rotation).Y, -1, 1)) * 180 / MathF.PI;
        var floor = PinLayer([new(PinChains.FootL, Planted: true, Floor: true)]);
        var sunk = Sunk(.02f, 10);
        MotionEvaluator.Apply(sunk, [floor]);
        check(All(sunk, i => MathF.Abs(Foot(sunk, i).Y - rest.Position.Y) < 1e-4f && Tilt(sunk, i) < .1f) && MathF.Abs(Tilt(Sunk(.02f, 10), 0) - 10) < .01f,
            "a planted foot set on the floor comes up out of it and lies flat");
        var leftAlone = Sunk(.02f, 10);
        MotionEvaluator.Apply(leftAlone, [PinLayer([new(PinChains.FootL, Planted: true)])]);
        check(All(leftAlone, i => MathF.Abs(Foot(leftAlone, i).Y - (rest.Position.Y - .02f)) < 1e-4f && MathF.Abs(Tilt(leftAlone, i) - 10) < .1f),
            "without it the foot stays where the motion has it");
        // A straight leg whose flat foot the hips lift 2.6 cm over the floor can't reach it: the foot comes down as far as the leg reaches, and holds still.
        var high = StraightAbove(.05f);
        check(Foot(high, 0).Y - rest.Position.Y > .02f, "the straight leg's foot starts over the floor");
        var highHeld = MotionEvaluator.Planted(high, PinLayer([new(PinChains.FootL, Planted: true, Floor: true)], end: 90))[PinChains.FootL].Stretches[0].Held;
        MotionEvaluator.Apply(high, [PinLayer([new(PinChains.FootL, Planted: true, Floor: true)], end: 90)]);
        check(MathF.Abs(highHeld.Position.Y - Foot(StraightAbove(.05f), 0).Y) < 1e-5f && All(high, i => Vector3.Distance(Foot(high, i), highHeld.Position) < 1e-4f),
            "a floor out of the straight leg's reach leaves the foot as low as the leg reaches");
        // A straight leg's foot tipped 5° toes down with its ball on the floor (Idle 6's right foot, XIV Bridge 542): levelled, the
        // ball would lift and the leg couldn't lower the ankle after it, so the foot keeps the tilt that lets it touch.
        var sole = PinPlanting.Sole(body, FootL)!.Value;
        var tippedDown = Model()[FootL].Rotation * Q(Vector3.UnitX, 5);
        var touching = -Math.Min(Vector3.Transform(sole.Heel, tippedDown).Y, Vector3.Transform(sole.Ball, tippedDown).Y) - Foot(StraightAbove(0, 5), 0).Y;
        var toeDown = StraightAbove(touching, 5);
        MotionEvaluator.Apply(toeDown, [PinLayer([new(PinChains.FootL, Planted: true, Floor: true)], end: 90)]);
        float SoleGap(MotionClip clip, int sample)
        {
            var foot = MotionEvaluator.ModelSpace(body, Row(clip, sample))[FootL];
            return foot.Position.Y + Math.Min(Vector3.Transform(sole.Heel, foot.Rotation).Y, Vector3.Transform(sole.Ball, foot.Rotation).Y);
        }
        check(MathF.Abs(SoleGap(StraightAbove(touching, 5), 0)) < 1e-5f && All(toeDown, i => MathF.Abs(SoleGap(toeDown, i)) < 2e-4f && MathF.Abs(Tilt(toeDown, i) - 5) < .5f),
            "a straight leg's toe-down foot keeps the tilt that lets its ball touch the floor, rather than levelling and floating");
        // A foot the hips sink 2 cm into the floor that turns too fast to be down mid-clip: where the pin lets go it stays on the floor.
        var turning = SunkTurning(.02f);
        var turningLayer = PinLayer([new(PinChains.FootL, Planted: true, Floor: true)]);
        var turningHeld = MotionEvaluator.Planted(turning, turningLayer)[PinChains.FootL];
        MotionEvaluator.Apply(turning, [turningLayer]);
        var lowestSole = Enumerable.Range(0, turning.Samples).Min(i => SoleGap(turning, i));
        var kneeStep = Enumerable.Range(1, turning.Samples - 1).Max(i => Vector3.Distance(Foot(turning, i, KneeL), Foot(turning, i - 1, KneeL)));
        check(turningHeld.Hold(15) == 0 && turningHeld.Stretches.Length == 2 && lowestSole > -2e-4f,
            $"a floor pin keeps the foot on the floor where it lets go (hold {turningHeld.Hold(15):F2} at 15, {turningHeld.Stretches.Length} stretches, sole {lowestSole * 100:F2} cm at its lowest)");
        check(kneeStep < .01f, $"and the knee comes up with it smoothly ({kneeStep * 100:F2} cm a sample at most)");

        // Relative to the chest: the hand rides with the sway.
        var hand = MotionEvaluator.Relative(MotionEvaluator.ModelSpace(body, Row(original, 0))[Chest], MotionEvaluator.ModelSpace(body, Row(original, 0))[HandL]);
        var riding = Idle();
        MotionEvaluator.Apply(riding, [PinLayer([new("j_te_l", RelativeTo: "j_sebo_c")], [Key(0, ("j_te_l", hand.ToBone()))])]);
        check(All(riding, i =>
            {
                var m = MotionEvaluator.ModelSpace(body, Row(riding, i));
                return Vector3.Distance(m[HandL].Position, MotionEvaluator.Compose(m[Chest], hand).Position) < 1e-4f;
            }), "a hand pinned to the chest rides with it");
        // Above the limb only when needed.
        var near = Idle();
        MotionEvaluator.Apply(near, [PinLayer([new("j_te_l", Top: "j_sako_l")], [Key(0, ("j_te_l", HandSpot(original, 0, -.03f).ToBone()))])]);
        check(All(near, i => Degrees(near.Get(i, ClavicleL).Rotation, original.Get(i, ClavicleL).Rotation) < .01f), "within reach the bones above the limb stay");
        var beyond = Idle();
        MotionEvaluator.Apply(beyond, [PinLayer([new("j_te_l", Top: "j_sako_l")], [Key(0, ("j_te_l", HandSpot(original, 0, .9f).ToBone()))])]);
        check(Degrees(beyond.Get(0, ClavicleL).Rotation, original.Get(0, ClavicleL).Rotation) > .5f, "beyond reach the clavicle helps");
        // Two pins, list order.
        var both = Idle();
        MotionEvaluator.Apply(both, [PinLayer([new(PinChains.FootL), new(PinChains.FootR)],
            [Key(0, (PinChains.FootL, target.ToBone()), (PinChains.FootR, RightSpot(original).ToBone()))])]);
        check(Vector3.Distance(Foot(both, 10), target.Position) < 1e-4f && Vector3.Distance(Foot(both, 10, FootR), RightSpot(original).Position) < 1e-4f,
            "two pins in one layer both hold");
        // Review focus 5: a later pin relative to a bone an earlier pin moves sees where it moved.
        var chestSpot = MotionEvaluator.ModelSpace(body, Row(original, 0))[Chest];
        // Sideways and a little down, so the straight spine below the chest can reach it.
        var movedChest = chestSpot with { Position = chestSpot.Position + new Vector3(.02f, -.01f, 0) };
        var stacked = Idle();
        MotionEvaluator.Apply(stacked, [PinLayer([new("j_sebo_c"), new("j_te_l", RelativeTo: "j_sebo_c")],
            [Key(0, ("j_sebo_c", movedChest.ToBone()), ("j_te_l", hand.ToBone()))])]);
        var stackedModel = MotionEvaluator.ModelSpace(body, Row(stacked, 10));
        check(Vector3.Distance(stackedModel[Chest].Position, movedChest.Position) < 1e-4f &&
              Vector3.Distance(stackedModel[HandL].Position, MotionEvaluator.Compose(stackedModel[Chest], hand).Position) < 1e-4f,
            "a pin relative to a bone an earlier pin moved follows it there");

        // Bones window frame equals the bake.
        var layers = new[] { PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone()))]) };
        var at = MotionEvaluator.ApplyAt(body, Row(original, 12), layers, 12, 0, 30);
        check(Enumerable.Range(0, at.Length).All(b => Degrees(at[b].Rotation, pinned.Get(12, b).Rotation) < .01f && Vector3.Distance(at[b].Position, pinned.Get(12, b).Position) < 1e-5f),
            "ApplyAt matches Apply for a keyed pin");
        // Planted: the turning foot stands still; ApplyAt skips it.
        var planted = Idle();
        MotionEvaluator.Apply(planted, [PinLayer([new(PinChains.FootL, Planted: true)])]);
        var turns = Enumerable.Range(0, 31).Select(i => MotionEvaluator.ModelSpace(body, Row(planted, i))[FootL].Rotation).ToArray();
        check(turns.Max(q => Degrees(q, turns[0])) < .1f && Enumerable.Range(0, 31).All(i => Vector3.Distance(SolePoint(planted, i), SolePoint(planted, 0)) < 1e-3f),
            "a planted foot no longer turns or drifts");
        check(MotionEvaluator.ApplyAt(body, Row(original, 12), [PinLayer([new(PinChains.FootL, Planted: true)])], 12, 0, 30).SequenceEqual(Row(original, 12)),
            "ApplyAt leaves planted pins to the bake");
        // Review focus 3: a planted pin on a section looks only at the section and fades in with it.
        var section = Idle();
        MotionEvaluator.Apply(section, [PinLayer([new(PinChains.FootL, Planted: true)], start: 10, end: 25, fadeIn: 3, fadeOut: 3)]);
        // The hold eases in and out over 4 frames at the section's cut edges, inside its own fades.
        var held = Enumerable.Range(15, 6).Select(i => MotionEvaluator.ModelSpace(body, Row(section, i))[FootL].Rotation).ToArray();
        check(SameRows(section, original, 0, 10) && SameRows(section, original, 25) && held.Max(q => Degrees(q, held[0])) < .1f &&
              Degrees(MotionEvaluator.ModelSpace(body, Row(section, 11))[FootL].Rotation, MotionEvaluator.ModelSpace(body, Row(original, 11))[FootL].Rotation) < 1.5f,
            "a planted section holds inside its fades and leaves the rest");
        // Review focus 3: without fades, a stretch cut by the section's edges still eases in and out rather than snapping.
        var cut = Idle();
        MotionEvaluator.Apply(cut, [PinLayer([new(PinChains.FootL, Planted: true)], start: 10, end: 25)]);
        Quaternion FootTurn(MotionClip c, int i) => MotionEvaluator.ModelSpace(body, Row(c, i))[FootL].Rotation;
        // A snap would turn the foot from the motion's turn to the held one in one sample.
        var snap = Degrees(FootTurn(cut, 17), FootTurn(original, 10));
        check(Degrees(FootTurn(cut, 10), FootTurn(original, 10)) < .01f && Degrees(FootTurn(cut, 25), FootTurn(original, 25)) < .01f &&
              Enumerable.Range(11, 15).All(i => Degrees(FootTurn(cut, i), FootTurn(cut, i - 1)) < .6f * snap),
            "a planted stretch cut by an unfaded section eases at its edges");
        check(MotionEvaluator.Planted(Idle(), PinLayer([new(PinChains.FootL, Planted: true), new(PinChains.FootR)])) is { Count: 1 } found &&
              found[PinChains.FootL].Stretches is [{ First: 0, Last: 30 }], "the panel finds planted stretches as the bake does");
        // A hand resting on the chest while the body rises 30 cm (Clutch Head's hands on the head, 36-78 cm over their lowest):
        // relative to the chest it's down all through; in the character's space it moves, then stays up off its lowest.
        var rising = Rising();
        check(MotionEvaluator.Planted(rising, PinLayer([new("j_te_l", Planted: true, RelativeTo: "j_sebo_c")]))["j_te_l"].Stretches is [{ First: 0, Last: 30 }],
            "a planted pin relative to a bone holds wherever it is still against that bone, however high");
        check(MotionEvaluator.Planted(rising, PinLayer([new("j_te_l", Planted: true)]))["j_te_l"].Stretches is [{ First: 0, Last: < 10 }],
            "a planted pin in the character's space holds only near its lowest");
        var animated = MotionSymmetry.Animated(body, Tracked(), [PinLayer([new("n_sippo_d", Planted: true)])], 1);
        check(animated!.Contains(TailC) && animated.Contains(TailD), "a pin's chain counts as moving for a symmetry above it");
        check(!MotionSymmetry.Animated(body, Tracked(), [PinLayer([new("n_sippo_d"), new(PinChains.FootL, Planted: true)])], 1)!.Contains(TailC),
            "a keyed pin without keys doesn't count its chain as moving");
        var stale = Idle();
        MotionEvaluator.Apply(stale, [PinLayer([new(PinChains.FootL)], [Key(0, (PinChains.FootL, target.ToBone()))]) with { Bones = ["j_nothing"] }]);
        check(Vector3.Distance(Foot(stale, 5), target.Position) < 1e-4f, "a pin layer ignores a bone limit it doesn't use");
        reject(() => MotionEvaluator.Apply(Idle(), [PinLayer([new("j_te_l", Top: "j_sebo_a", RelativeTo: "j_sebo_c")], [Key(0, ("j_te_l", hand.ToBone()))])]),
            "a relative bone inside the chain is refused at apply");
    }

    /// <summary>A bone's path at 60 samples a second, 120 samples, from where it is at each sample.</summary>
    private static MotionTransform[] BonePath(Func<int, Vector3> position, Func<int, Quaternion>? rotation = null) =>
        [.. Enumerable.Range(0, 120).Select(i => new MotionTransform(position(i), rotation?.Invoke(i) ?? Quaternion.Identity, Vector3.One))];

    /// <summary>Still on the floor for samples 0-39; from sample 40 it lifts 5 cm and moves 20 cm; 60-68 jitter 2 cm on landing; still from 69.</summary>
    private static MotionTransform[] Step() => BonePath(i => i switch
    {
        < 40 => Vector3.Zero,
        < 60 => new Vector3(.2f * (i - 40) / 20, .05f * MathF.Sin(MathF.PI * (i - 40) / 20), 0),
        < 69 => new Vector3(.2f, i % 2 == 0 ? .02f : 0, 0),
        _ => new Vector3(.2f, 0, 0),
    });

    /// <summary>Still, but lifted 10 cm for <paramref name="samples"/> samples from sample 60.</summary>
    private static MotionTransform[] Gap(int samples) => BonePath(i => i >= 60 && i < 60 + samples ? new Vector3(0, .1f, 0) : Vector3.Zero);

    /// <summary>Moving at 1 m/s but for <paramref name="samples"/> still samples from sample 60.</summary>
    private static MotionTransform[] Blip(int samples) => BonePath(i => new Vector3(Math.Clamp(i, 0, 60) / 60f + Math.Max(0, i - 60 - samples) / 60f, 0, 0));

    /// <summary>Still at 90-119 and 0-29 of a loop, lifted 10 cm and out 20 cm and back in between.</summary>
    private static MotionTransform[] LoopStep() => BonePath(i => i is >= 30 and < 90
        ? new Vector3(.2f * MathF.Sin(MathF.PI * (i - 30) / 60), .1f * MathF.Sin(MathF.PI * (i - 30) / 60), 0) : Vector3.Zero);

    /// <summary>Gliding along the floor at <paramref name="speed"/> metres a second (at 60 samples a second).</summary>
    private static MotionTransform[] Drift(float speed) => BonePath(i => new Vector3(speed * i / 60, 0, 0));

    private static MotionTransform[] Still() => BonePath(_ => new Vector3(.1f, 0, .2f), _ => Q(Vector3.UnitY, 30));

    private static void Planting(Action<bool, string> check)
    {
        var step = PinPlanting.Find(Step(), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8);
        check(step.Stretches.Length == 2 && step.Stretches[0] is { First: 0, Last: 39 } && step.Stretches[1].First >= 60 && step.Stretches[1].Last == 119,
            "a step gives two stretches");
        check(Vector3.Distance(step.Stretches[1].Held.Position, Step()[100].Position) < 1e-4f && step.Stretches[1].Held.Scale == Vector3.One,
            "a stretch holds the average spot");
        var turned = Q(Vector3.UnitY, 30);
        var wide = new PlantedPath([new PlantedStretch(8, 1, new MotionTransform(new Vector3(0, -1.5f, 0), turned, Vector3.One)),
            new PlantedStretch(3, 5, new MotionTransform(new Vector3(0, -.5f, 0), turned, Vector3.One))], 10, true, 1);
        // Reach 1 round the origin, but sample 0 (past the seam in the stretch 8..1) reaches only 0.5 from a root 0.2 lower, and sample 4 only 0.4.
        Vector3[] roots = [new(0, -.2f, 0), .. Enumerable.Repeat(Vector3.Zero, 9)];
        float[] limits = [.5f, 1, 1, 1, .4f, 1, 1, 1, 1, 1];
        var near = PinPlanting.Reachable(wide, roots, limits);
        check(Vector3.Distance(near.Stretches[0].Held.Position, new Vector3(0, -.7f, 0)) < 1e-4f && near.Stretches[0].Held.Rotation == turned &&
              Vector3.Distance(near.Stretches[1].Held.Position, new Vector3(0, -.4f, 0)) < 1e-4f && near.Stretches[0].First == 8 && near.Stretches[0].Last == 1,
            "a held spot comes in to the nearest point every sample of its stretch reaches, round the seam too, its turn kept");
        check(PinPlanting.Reachable(wide, roots, [.. Enumerable.Repeat(2f, 10)]).Stretches.SequenceEqual(wide.Stretches), "a held spot within reach stays");
        check(step.Hold(20) == 1 && step.Hold(39 + 8) == 0 && step.Hold(39 + 4) is > .4f and < .6f && step.Hold(step.Stretches[1].First - 8) == 0,
            "the hold eases out over the ease samples");
        check(step.Target(20) == step.Stretches[0].Held && step.Target(50) == null && step.Target(41) == step.Stretches[0].Held,
            "the target is the held spot wherever the hold applies");
        check(PinPlanting.Find(Gap(3), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.Length == 1, "a short gap closes");
        check(PinPlanting.Find(Gap(12), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.Length == 2, "a longer gap splits");
        check(PinPlanting.Find(Blip(5), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty &&
              PinPlanting.Find(Blip(20), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.Length == 1, "a short stretch drops");
        // A joined stretch over the seam stores First > Last: it runs from First to the end and on from 0 to Last.
        var loop = PinPlanting.Find(LoopStep(), 60, 0, 119, true, PinSensitivity.Normal, 6, 8, 8);
        check(loop.Stretches.Length == 1 && loop.Stretches[0] is { First: 90, Last: 29 } && loop.Hold(10) == 1 && loop.Hold(119) == 1 && loop.Hold(60) == 0,
            "a stretch across the seam joins");
        check(PinPlanting.Find(LoopStep(), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.Length == 2, "without the wrap the seam splits it");
        // Down from the loop's last sample, which is its first one's moment, on to sample 40; lifted and moving between.
        var seamStart = PinPlanting.Find(BonePath(i => i is > 40 and < 119 ? new Vector3(.2f * MathF.Sin(MathF.PI * (i - 40) / 79), .1f * MathF.Sin(MathF.PI * (i - 40) / 79), 0) : Vector3.Zero),
            60, 0, 119, true, PinSensitivity.Normal, 6, 8, 8);
        check(seamStart.Stretches is [{ First: 0 }] && seamStart.Hold(80) == 0 && seamStart.Target(80) == null, "a stretch starting on the seam doesn't hold round the whole loop");
        // A loop whose ends don't match: down on the last sample but not on sample 0, stepping over 5-29, down 30-49.
        var openSeam = PinPlanting.Find(BonePath(i => i switch
        {
            0 => new Vector3(.1f, 0, 0),
            >= 5 and < 30 => new Vector3(.2f * MathF.Sin(MathF.PI * (i - 4) / 26), .1f * MathF.Sin(MathF.PI * (i - 4) / 26), 0),
            > 50 and < 119 => new Vector3(.2f * MathF.Sin(MathF.PI * (i - 50) / 69), .1f * MathF.Sin(MathF.PI * (i - 50) / 69), 0),
            _ => Vector3.Zero,
        }), 60, 0, 119, true, PinSensitivity.Normal, 6, 8, 8);
        check(openSeam.Stretches is [{ First: 30, Last: 49 }] && openSeam.Hold(15) == 0, "a foot down only on an open loop's last sample isn't held over the step before the first stretch");
        // An emote played as a loop whose hand ends 30 cm from where it starts (Blush's end 11-16 cm off its start): moving in from
        // the start, still from sample 90. Held round the seam, sample 0 would be pulled to the end's spot.
        var apart = PinPlanting.Find(BonePath(i => i < 90 ? new Vector3(.3f * (90 - i) / 90, 0, 0) : Vector3.Zero), 60, 0, 119, true, PinSensitivity.Normal, 6, 8, 8);
        check(apart.Stretches is [{ First: >= 85, Last: 119 }] && apart.Hold(0) == 0 && apart.Hold(4) == 0 && apart.Target(0) == null,
            "a loop that ends a bone elsewhere than it starts doesn't hold it round the seam");
        check(PinPlanting.Find(Step(), 60, 0, 0, false, PinSensitivity.Normal, 6, 8, 1).Stretches.IsEmpty &&
              PinPlanting.Find(Step(), 60, 50, 40, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty, "a one-sample or empty range finds nothing");
        check(PinPlanting.Find(Gap(3), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches[0].Held.Position.Y < 1e-6f,
            "a closed gap's lifted samples don't lift the held spot");
        var slow = Drift(.03f);
        check(PinPlanting.Find(slow, 60, 0, 119, false, PinSensitivity.Strict, 6, 8, 8).Stretches.IsEmpty &&
              !PinPlanting.Find(slow, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty &&
              !PinPlanting.Find(Drift(.06f), 60, 0, 119, false, PinSensitivity.Loose, 6, 8, 8).Stretches.IsEmpty &&
              PinPlanting.Find(Drift(.06f), 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty, "strict holds less than normal, loose more");
        // A dance's shuffle: 10 cm/s along the floor isn't down at any sensitivity.
        check(PinPlanting.Find(Drift(.10f), 60, 0, 119, false, PinSensitivity.Loose, 6, 8, 8).Stretches.IsEmpty, "a foot gliding at a dance's pace isn't held");
        // A custom threshold replaces the sensitivity: 12 cm/s holds that glide, 2 cm/s lets go of a foot Normal holds.
        check(PinPlanting.Find(Drift(.10f), 60, 0, 119, false, PinSensitivity.Strict, 6, 8, 8, threshold: .12f).Stretches is [{ First: 0, Last: 119 }] &&
              PinPlanting.Find(slow, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8, threshold: .02f).Stretches.IsEmpty &&
              PinPlanting.Limits(PinSensitivity.Strict, 0) == PinPlanting.Limits(PinSensitivity.Strict) &&
              PinPlanting.Limits(PinSensitivity.Loose, .08f) == PinPlanting.Limits(PinSensitivity.Loose), "a custom threshold holds as fast a drift as it says, in the presets' proportions");
        // A ported dance's foot (Cheer On: Blue) never stops: 3 cm in and out and 1.5 cm up with each bounce, up to 12 cm/s, but always in one spot.
        var wiggle = BonePath(i => new Vector3(.015f * MathF.Sin(2 * MathF.PI * i / 46), .0075f * (1 + MathF.Cos(2 * MathF.PI * i / 46)), 0));
        check(PinPlanting.Find(wiggle, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches is [{ First: 0, Last: 119 } held] &&
              Math.Abs(held.Held.Position.X) < .004f && PinPlanting.Find(wiggle, 60, 0, 119, false, PinSensitivity.Strict, 6, 8, 8).Stretches.IsEmpty,
            "a foot wiggling in one spot is held there, at its middle, unless strict");
        // Jitter that cancels over the window (2 cm every other sample) reads still there: the jolt check is what keeps it from being held.
        var shaking = BonePath(i => new Vector3(i % 2 == 0 ? .02f : 0, 0, 0));
        check(PinPlanting.Find(shaking, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty, "a foot shaking from sample to sample isn't held");
        // The window is two frames whatever the clip's rate: at 30 samples a second the same speeds give the same answers.
        check(!PinPlanting.Find(BonePath(i => new Vector3(.03f * i / 30, 0, 0)), 30, 0, 119, false, PinSensitivity.Normal, 3, 4, 4).Stretches.IsEmpty &&
              PinPlanting.Find(BonePath(i => new Vector3(.06f * i / 30, 0, 0)), 30, 0, 119, false, PinSensitivity.Normal, 3, 4, 4).Stretches.IsEmpty,
            "speeds read the same at 30 samples a second");
        // A lift that eases off the floor from sample 40: the hold ends within a few samples of it.
        var easedLift = BonePath(i => i < 40 ? Vector3.Zero : new Vector3(.1f * (1 - MathF.Cos(MathF.PI * Math.Min(i - 40, 40) / 40)), 0, 0));
        check(PinPlanting.Find(easedLift, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches is [{ First: 0, Last: >= 40 and <= 44 }, ..],
            "a hold ends where an eased lift gets going");
        var turning = BonePath(_ => Vector3.Zero, i => Q(Vector3.UnitY, i * .5f));
        check(PinPlanting.Find(turning, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches.IsEmpty &&
              !PinPlanting.Find(turning, 60, 0, 119, false, PinSensitivity.Loose, 6, 8, 8).Stretches.IsEmpty, "a turning bone isn't planted unless loose allows its turn");
        check(PinPlanting.Find(Step(), 60, 70, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches is [{ First: 70, Last: 119 }], "only the layer's samples count");
        // Still, but 10 cm higher from sample 60: off the floor it isn't down, unless the pin rides a bone (no floor test).
        var raised = BonePath(i => i < 60 ? Vector3.Zero : new Vector3(0, .1f, 0));
        check(PinPlanting.Find(raised, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8).Stretches is [{ First: 0, Last: < 60 }] &&
              PinPlanting.Find(raised, 60, 0, 119, false, PinSensitivity.Normal, 6, 8, 8, floor: false).Stretches is [{ First: 0, Last: 119 }],
            "a bone up off its lowest isn't down, unless the floor test is off");
        check(PinPlanting.SamplesOf(4, new MotionClip(Body(), 3.97f, 239)) == 8 && PinPlanting.SamplesOf(1, new MotionClip(Body(), 1, 31)) == 1,
            "frames convert at the clip's rate");
        // Facts are timeline frames: sample 90 of 120 over 2 s is frame 45.4, sample 29 is frame 14.6.
        check(PinPlanting.Facts(loop, new MotionClip(Body(), 2, 120) { Loops = true }) == "Held 45-60, 0-15", "a stretch over the seam reads as its two parts");
        check(PinPlanting.Facts(step, new MotionClip(Body(), 119 / 30f, 120)) == $"Held 0-39, {step.Stretches[1].First}-119", "stretches list as frame ranges");
        var whole = PinPlanting.Find(Still(), 30, 0, 119, true, PinSensitivity.Normal, 3, 4, 4);
        check(PinPlanting.Facts(whole, new MotionClip(Body(), 119 / 30f, 120) { Loops = true }) == "Held 0-119 (the whole loop)" &&
              whole.Hold(0) == 1 && whole.Hold(119) == 1 && Degrees(whole.Stretches[0].Held.Rotation, Q(Vector3.UnitY, 30)) < .01f &&
              PinPlanting.Facts(PinPlanting.Find(Drift(1), 30, 0, 119, false, PinSensitivity.Strict, 3, 4, 4), new MotionClip(Body(), 119 / 30f, 120)) == "Not held anywhere",
            "a whole-loop stretch and no stretch say so");
        // Two stretches whose eases overlap: the target slides between their spots rather than jumping.
        var close = PinPlanting.Find(BonePath(i => i < 50 ? Vector3.Zero : i < 56 ? new Vector3(.05f * (i - 49), .1f, 0) : new Vector3(.3f, 0, 0)),
            60, 0, 119, false, PinSensitivity.Normal, 2, 8, 8);
        var smooth = close.Stretches.Length == 2;
        for (var i = 1; i < 120 && smooth; i++)
            smooth = close.Target(i) is { } now && close.Target(i - 1) is { } before && Vector3.Distance(now.Position, before.Position) < .1f;
        check(smooth, "overlapping eases blend the held spots without a jump");

        // On the floor: a sole whose flat foot points up its own Y, heel 8 cm under the ankle, ball 12 cm ahead of it and 7 cm down.
        var sole = new FootSole(Vector3.UnitY, new Vector3(0, -.08f, 0), new Vector3(0, -.07f, .12f));
        PlantedPath Holding(Vector3 position, Quaternion rotation) =>
            new([new PlantedStretch(0, 9, new MotionTransform(position, rotation, Vector3.One)), new PlantedStretch(12, 19, new MotionTransform(new Vector3(.3f, .08f, 0), Quaternion.Identity, Vector3.One))], 20, false, 2);
        var heading = Q(Vector3.UnitY, 40);
        var tipped = Q(Vector3.UnitX, 10) * heading;
        var floated = PinPlanting.OnFloor(Holding(new Vector3(.1f, .11f, .2f), tipped), sole, true);
        var level = floated.Stretches[0].Held;
        check(Vector3.Distance(level.Position, new Vector3(.1f, .08f, .2f)) < 1e-5f && Vector3.Transform(Vector3.UnitY, level.Rotation).Y > MathF.Cos(.1f * MathF.PI / 180) &&
              Vector3.Distance(Vector3.Transform(Vector3.UnitZ, level.Rotation), Vector3.Transform(Vector3.UnitZ, heading)) < 1e-4f &&
              floated.Stretches[1] == Holding(Vector3.Zero, Quaternion.Identity).Stretches[1] && floated.Stretches[0] is { First: 0, Last: 9 },
            "a foot floating 3 cm and tipped 10° is levelled with its heading kept and set on the floor; one already flat on it stays");
        var sunk = PinPlanting.OnFloor(Holding(new Vector3(0, .05f, 0), Quaternion.Identity), sole, true).Stretches[0].Held;
        check(MathF.Abs(sunk.Position.Y - .08f) < 1e-5f && sunk.Rotation == Quaternion.Identity, "a foot sunk into the floor comes up onto it");
        // Toes down.
        var kneel = Q(Vector3.UnitX, 60);
        var knelt = PinPlanting.OnFloor(Holding(new Vector3(0, .2f, 0), kneel), sole, true).Stretches[0].Held;
        var ballY = knelt.Position.Y + Vector3.Transform(sole.Ball, knelt.Rotation).Y;
        check(Degrees(knelt.Rotation, kneel) < .01f && MathF.Abs(ballY) < 1e-5f && knelt.Position.Y + Vector3.Transform(sole.Heel, knelt.Rotation).Y > ballY,
            "a foot tipped 60°, as in a kneel, keeps its angle and lands on its ball");
        var positionOnly = PinPlanting.OnFloor(Holding(new Vector3(0, .11f, 0), tipped), sole, false).Stretches[0].Held;
        check(positionOnly.Rotation == tipped && MathF.Abs(positionOnly.Position.Y + Math.Min(Vector3.Transform(sole.Heel, tipped).Y, Vector3.Transform(sole.Ball, tipped).Y)) < 1e-5f,
            "a pin holding only its position keeps the motion's turn and only sets the height");
        check(PinPlanting.Sole(Body(), FootL) is { } bodySole && PinPlanting.Sole(Body(), HandL) == null &&
              Vector3.Distance(Vector3.Transform(bodySole.Up, Model()[FootL].Rotation), Vector3.UnitY) < 1e-5f &&
              MathF.Abs(Model()[FootL].Position.Y + Vector3.Transform(bodySole.Heel, Model()[FootL].Rotation).Y) < 1e-5f &&
              MathF.Abs(Model()[FootL].Position.Y + Vector3.Transform(bodySole.Ball, Model()[FootL].Rotation).Y) < 1e-5f,
            "a foot's sole is its rest pose's, flat on the floor under the ankle and the toe joint; a hand has none");
    }

    private static MotionTransform[] Rest(SkeletonDescription? skeleton = null) => [.. (skeleton ?? Body()).Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static MotionTransform[] Model(SkeletonDescription? skeleton = null) => MotionEvaluator.ModelSpace(skeleton ?? Body(), Rest(skeleton));

    /// <summary>The rest pose's local and model transforms, fresh arrays for the solver to change.</summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Pose(SkeletonDescription? skeleton = null) => (Rest(skeleton), Model(skeleton));

    /// <summary><see cref="Body"/> with the left calf link and ankle on the knee: the shin has no length.</summary>
    private static SkeletonDescription BodyWithZeroCalf()
    {
        var body = Body();
        return body with
        {
            Bones = body.Bones.SetItem(CalfL, body.Bones[CalfL] with { Reference = T(Vector3.Zero) })
                .SetItem(FootL, body.Bones[FootL] with { Reference = T(Vector3.Zero) }),
        };
    }

    private static Vector3 BendNormal(MotionTransform[] model, PinChain chain) => Vector3.Normalize(Vector3.Cross(
        model[chain.Mid].Position - model[chain.Root].Position, model[chain.End].Position - model[chain.Root].Position));

    /// <summary>The unit direction from the root-end line out to the mid joint.</summary>
    private static Vector3 KneeSide(MotionTransform[] model, PinChain chain)
    {
        var a = model[chain.Root].Position;
        var axis = Vector3.Normalize(model[chain.End].Position - a);
        var knee = model[chain.Mid].Position - a;
        return Vector3.Normalize(knee - Vector3.Dot(knee, axis) * axis);
    }

    private static bool Finite(MotionTransform[] pose) => pose.All(t =>
        float.IsFinite(t.Position.X) && float.IsFinite(t.Position.Y) && float.IsFinite(t.Position.Z) &&
        float.IsFinite(t.Rotation.X) && float.IsFinite(t.Rotation.Y) && float.IsFinite(t.Rotation.Z) && float.IsFinite(t.Rotation.W));

    private static void Solver(Action<bool, string> check)
    {
        var body = Body();
        var chain = PinChains.Chain(body, new(PinChains.FootL));
        var rest = PinSolver.Rest(body, chain);
        check(rest.Normal.Length() > .5f, "a bent rest limb gives a bend normal");
        var (local, model) = Pose();
        var l1 = Vector3.Distance(model[KneeL].Position, model[ThighL].Position);
        var l2 = Vector3.Distance(model[FootL].Position, model[KneeL].Position);
        var aim = model[FootL].Position + new Vector3(.02f, .03f, -.01f);
        PinSolver.Reach(body, local, model, chain, aim, rest);
        check(Vector3.Distance(model[FootL].Position, aim) < 1e-4f, "a target within reach is hit to 0.1 mm");
        check(Math.Abs(Vector3.Distance(model[KneeL].Position, model[ThighL].Position) - l1) < 1e-5f &&
              Math.Abs(Vector3.Distance(model[FootL].Position, model[KneeL].Position) - l2) < 1e-5f, "limb lengths never change");
        check(Vector3.Dot(BendNormal(model, chain), BendNormal(Model(), chain)) > 0, "the knee stays on the motion's side");
        check(local[CalfL] == Rest()[CalfL] && local[ToesL] == Rest()[ToesL], "the calf link and the toes keep their own local motion");
        check(MotionEvaluator.ModelSpace(body, local).Zip(model).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < 1e-5f &&
                  Degrees(pair.First.Rotation, pair.Second.Rotation) < .01f), "the solver keeps model space in step with the local pose");

        // Soft reach: the end falls short along the root-aim line, never further than reach, without a jump.
        var reach = l1 + l2;
        float? previous = null;
        var smooth = true;
        foreach (var d in new[] { reach - .05f, reach - .02f, reach - .01f, reach, reach + .05f, reach + .2f })
        {
            var (l, m) = Pose();
            var target = m[ThighL].Position + Vector3.Normalize(new Vector3(.3f, -1, .2f)) * d;
            PinSolver.Reach(body, l, m, chain, target, rest);
            var got = Vector3.Distance(m[FootL].Position, m[ThighL].Position);
            smooth &= got <= reach + 1e-5f && got <= d + 1e-5f && (previous == null || got >= previous - 1e-5f) &&
                      Vector3.Cross(m[FootL].Position - m[ThighL].Position, Vector3.Normalize(target - m[ThighL].Position)).Length() < 1e-4f;
            previous = got;
        }
        check(smooth, "beyond reach the limb straightens smoothly and the end falls short along the line to the target");
        check(Math.Abs(PinSolver.SoftDistance(.5f, 1) - .5f) < 1e-6f && PinSolver.SoftDistance(2, 1) <= 1 && PinSolver.SoftDistance(1.01f, 1) < 1 &&
              PinSolver.SoftDistance(1, 1) > .98f,
            "soft distance eases only past the soft zone");

        // Degenerate aims: no NaN, the limb left alone.
        var (dl, dm) = Pose();
        PinSolver.Reach(body, dl, dm, chain, dm[ThighL].Position, rest);
        check(Finite(dm) && Vector3.Distance(dm[FootL].Position, Model()[FootL].Position) < 1e-6f, "an aim at the root leaves the limb as it was");
        var flat = BodyWithZeroCalf();
        var (zl, zm) = Pose(flat);
        PinSolver.Reach(flat, zl, zm, PinChains.Chain(flat, new(PinChains.FootL)), zm[FootL].Position + new Vector3(.01f, 0, 0), rest);
        check(Finite(zm) && Finite(zl), "a zero-length segment doesn't break the solve");
        // A straight limb has no bend plane of its own: the rest pose's normal carried by the root decides.
        var (sl, sm) = Pose();
        sl[KneeL] = sl[KneeL] with { Rotation = Quaternion.Identity };
        sm = MotionEvaluator.ModelSpace(body, sl);
        PinSolver.Reach(body, sl, sm, chain, sm[FootL].Position + new Vector3(0, .1f, 0), rest);
        check(Finite(sm) && Vector3.Dot(BendNormal(sm, chain), BendNormal(Model(), chain)) > .99f, "a straight limb bends the rest pose's way");
        var unbent = PinSolver.Rest(body with { Bones = body.Bones.SetItem(KneeL, body.Bones[KneeL] with { Reference = T(new Vector3(0, -.4f, 0)) }) }, chain);
        check(unbent.Normal == Vector3.Zero, "a straight rest limb has no bend normal");

        // CCD on the tail.
        var tail = PinChains.Chain(body, new("n_sippo_d", Top: "n_sippo_a"));
        var (tl, tm) = Pose();
        // The straight tail reaches 0.3 from its top joint: the tip moves sideways and a little in, so it stays within reach.
        var tip = tm[TailD].Position + new Vector3(.01f, .005f, .002f);
        PinSolver.Reach(body, tl, tm, tail, tip, LimbRest.None);
        var turns = tail.Bones.Select(b => Degrees(tl[b].Rotation, Rest()[b].Rotation)).ToArray();
        check(Vector3.Distance(tm[TailD].Position, tip) < 1e-4f && turns.Max() < .6f * turns.Sum(), "a three-bone chain reaches and spreads the bend");
        var (ol, om) = Pose();
        var top = om[TailA].Position;
        var away = om[TailD].Position + new Vector3(.01f, .005f, 0);
        PinSolver.Reach(body, ol, om, tail, away, LimbRest.None);
        check(Finite(om) && Vector3.Distance(om[TailD].Position, top) <= .3f + 1e-5f && Vector3.Distance(om[TailD].Position, away) < 1e-3f &&
              Vector3.Cross(om[TailD].Position - top, Vector3.Normalize(away - top)).Length() < 1e-4f, "a chain aimed beyond reach falls short on the line to the aim");
        var (bl, _) = Pose();
        bl[TailB] = bl[TailB] with { Rotation = Q(Vector3.UnitX, 20) };
        bl[TailC] = bl[TailC] with { Rotation = Q(Vector3.UnitX, 20) };
        var bm = MotionEvaluator.ModelSpace(body, bl);
        var straighter = Model()[TailD].Position + new Vector3(0, .02f, .005f);
        PinSolver.Reach(body, bl, bm, tail, straighter, LimbRest.None);
        check(Vector3.Distance(bm[TailD].Position, straighter) < 1e-4f, "a bent chain straightens to reach an aim farther off");

        // Sample to sample: a straight tail pulled in 1 cm while its aim crosses the line sideways bulges to one side throughout.
        Vector3? lastBulge = null;
        var steady = true;
        for (var x = -3; x <= 3; x++)
        {
            var (cl, cm) = Pose();
            var crossing = cm[TailD].Position + new Vector3(x * .001f, 0, .01f);
            PinSolver.Reach(body, cl, cm, tail, crossing, LimbRest.None);
            var bulge = cm[TailC].Position;
            steady &= Vector3.Distance(cm[TailD].Position, crossing) < 1e-4f && (lastBulge == null || Vector3.Distance(bulge, lastBulge.Value) < .005f);
            lastBulge = bulge;
        }
        check(steady, "a straight chain pulled in keeps its bulge on one side as the aim crosses its line");

        // The knee: a leg the motion has nearly straight, or bent a little backwards, still bends forward when the foot is lifted.
        var restSide = KneeSide(Model(), chain);
        Vector3? lastKnee = null;
        var forward = true;
        foreach (var bend in new[] { 3f, 1, .2f, 0, -.2f, -1 })
        {
            var (kl, _) = Pose();
            kl[KneeL] = kl[KneeL] with { Rotation = Q(Vector3.UnitX, bend) };
            var km = MotionEvaluator.ModelSpace(body, kl);
            PinSolver.Reach(body, kl, km, chain, km[FootL].Position + new Vector3(0, .1f, 0), rest);
            forward &= Vector3.Dot(KneeSide(km, chain), restSide) > .9f && (lastKnee == null || Vector3.Distance(km[KneeL].Position, lastKnee.Value) < .01f);
            lastKnee = km[KneeL].Position;
        }
        check(forward, "a lifted foot bends the knee forward from a nearly straight or slightly backward motion, without jumping");
        // With no pull a pin leaves the motion's own knee as it is, even bent backwards.
        var (wl, _) = Pose();
        wl[KneeL] = wl[KneeL] with { Rotation = Q(Vector3.UnitX, -10) };
        var wm = MotionEvaluator.ModelSpace(body, wl);
        var backKnee = wm[KneeL].Position;
        PinSolver.Pin(body, wl, wm, chain, new MotionPin(PinChains.FootL), -1, wm[FootL], 0, rest);
        check(Vector3.Distance(wm[KneeL].Position, backKnee) < 1e-5f, "a pin with no pull leaves a backward knee where the motion has it");
        // At any pull above none, that knee pinned where it is bends forward by as much, the foot staying put.
        var turnedForward = true;
        var worstBend = 0f;
        for (var step = 1; step <= 20; step++)
        {
            var (gl, _) = Pose();
            gl[KneeL] = gl[KneeL] with { Rotation = Q(Vector3.UnitX, -10) };
            var gm = MotionEvaluator.ModelSpace(body, gl);
            var foot = gm[FootL];
            PinSolver.Pin(body, gl, gm, chain, new MotionPin(PinChains.FootL), -1, foot, step / 20f, rest);
            worstBend = Math.Max(worstBend, MathF.Abs(Bent(gm, chain) - 10));
            turnedForward &= Forward(gm, chain, rest.Normal) && Vector3.Distance(gm[FootL].Position, foot.Position) < 1e-4f;
        }
        check(turnedForward && worstBend < .01f, $"a backward knee is bent forward at any pull above none, by the same angle (off by up to {worstBend:0.000} deg)");
        // A leg the motion has nearly straight sits inside the soft zone; pinned where it is, it doesn't move.
        var (nl, _) = Pose();
        nl[KneeL] = nl[KneeL] with { Rotation = Q(Vector3.UnitX, 5) };
        var nm = MotionEvaluator.ModelSpace(body, nl);
        var standing = nm[FootL].Position;
        var standingKnee = nm[KneeL].Position;
        PinSolver.Reach(body, nl, nm, chain, standing, rest);
        check(Vector3.Distance(nm[FootL].Position, standing) < 1e-5f && Vector3.Distance(nm[KneeL].Position, standingKnee) < 1e-5f,
            "a nearly straight leg pinned where it stands doesn't move");
        // An elbow the motion bends about square across the rest pose's bend, a hair to the far side (a dance's hands on the head):
        // that is the motion's own way, not a backward one. A test at a dot of 0 called it backward, so the held arm was mirrored,
        // its elbow 40 cm off, and where the pull eased the upper arm rolled 120 degrees in one sample. Pinned where it is, at
        // any pull, the arm stays put.
        var arm = PinChains.Chain(body, new("j_te_l"));
        var armRest = PinSolver.Rest(body, arm);
        var across = Vector3.Normalize(new Vector3(0, .03f, 1));
        var steadyArm = true;
        var worstElbow = 0f;
        for (var step = 1; step <= 20; step++)
        {
            var (al, _) = Pose();
            al[ForearmL] = al[ForearmL] with { Rotation = Q(across, 120) };
            var am = MotionEvaluator.ModelSpace(body, al);
            var (elbow, held) = (am[ForearmL].Position, am[HandL]);
            PinSolver.Pin(body, al, am, arm, new MotionPin("j_te_l"), -1, held, step / 20f, armRest);
            worstElbow = Math.Max(worstElbow, Vector3.Distance(am[ForearmL].Position, elbow));
            steadyArm &= Vector3.Distance(am[HandL].Position, held.Position) < 1e-4f;
        }
        check(steadyArm && worstElbow < 1e-3f,
            $"an elbow bent across the rest pose's bend, pinned where it is, stays put at any pull (elbow moved up to {worstElbow * 100:0.0} cm)");

        // Hold turn.
        var (hl, hm) = Pose();
        var want = Quaternion.Normalize(Q(Vector3.UnitY, 25) * hm[FootL].Rotation);
        PinSolver.HoldTurn(body, hl, hm, FootL, want);
        check(Degrees(hm[FootL].Rotation, want) < .01f && Degrees(hm[ToesL].Rotation, Quaternion.Normalize(want * Rest()[ToesL].Rotation)) < .01f,
            "the held turn lands in model space and the toes follow");
    }

    /// <summary>Whether the limb's mid joint bends to the rest pose's side, in its upper bone's own space; a straight limb counts as forward.</summary>
    private static bool Forward(MotionTransform[] model, PinChain chain, Vector3 restNormal)
    {
        var upper = model[chain.Mid].Position - model[chain.Root].Position;
        var lower = model[chain.End].Position - model[chain.Mid].Position;
        var hinge = Vector3.Transform(Vector3.Cross(upper, lower), Quaternion.Inverse(Quaternion.Normalize(model[chain.Root].Rotation)));
        return hinge.Length() < .0175f * upper.Length() * lower.Length() || Vector3.Dot(hinge, restNormal) > 0;
    }

    /// <summary>The angle between the limb's upper and lower bones, in degrees: 0 straight.</summary>
    private static float Bent(MotionTransform[] model, PinChain chain)
    {
        var upper = Vector3.Normalize(model[chain.Mid].Position - model[chain.Root].Position);
        var lower = Vector3.Normalize(model[chain.End].Position - model[chain.Mid].Position);
        return MathF.Acos(Math.Clamp(Vector3.Dot(upper, lower), -1, 1)) * 180 / MathF.PI;
    }

    /// <summary>Knee and elbow limits, and the bend angle that turns a limb about the line from its root to its aim.</summary>
    private static void Limits(Action<bool, string> check)
    {
        var body = Body();
        // Aims all round the root, near and far: the knee and the elbow only ever bend forward, and the end still reaches. From the
        // rest pose's bend, and from a limb the motion has straight or nearly so, where the roll eases out and only the mirror helps.
        foreach (var (end, start) in new[] { (PinChains.FootL, 20f), (PinChains.FootL, 0), (PinChains.FootL, 2), ("j_te_l", 20), ("j_te_l", 0), ("j_te_l", 2) })
        {
            var chain = PinChains.Chain(body, new(end));
            (MotionTransform[], MotionTransform[]) Pose()
            {
                var l = Rest();
                if (start != 20)
                    l[chain.Mid] = l[chain.Mid] with { Rotation = Q(end == PinChains.FootL ? Vector3.UnitX : -Vector3.UnitY, start) };
                return (l, MotionEvaluator.ModelSpace(body, l));
            }
            var limbRest = PinSolver.Rest(body, chain);
            var rest = Model();
            var reach = Vector3.Distance(rest[chain.Mid].Position, rest[chain.Root].Position) + Vector3.Distance(rest[chain.End].Position, rest[chain.Mid].Position);
            var backwards = new List<string>();
            var reaches = true;
            for (var x = -1; x <= 1; x++)
                for (var y = -1; y <= 1; y++)
                    for (var z = -1; z <= 1; z++)
                    {
                        if (x == 0 && y == 0 && z == 0)
                            continue;
                        foreach (var share in new[] { .5f, .75f, .95f })
                        {
                            var (l, m) = Pose();
                            var aim = m[chain.Root].Position + Vector3.Normalize(new Vector3(x, y, z)) * share * reach;
                            PinSolver.Reach(body, l, m, chain, aim, limbRest);
                            if (!Forward(m, chain, limbRest.Normal))
                                backwards.Add($"({x},{y},{z})x{share}");
                            reaches &= Vector3.Distance(m[chain.End].Position, aim) < 1e-4f;
                        }
                    }
            check(backwards.Count == 0, $"{end} bent {start} bends forward for aims all round its root{(backwards.Count > 0 ? ": backward at " + string.Join(" ", backwards) : "")}");
            check(reaches, $"{end} bent {start} reaches aims all round its root");
        }

        var leg = PinChains.Chain(body, new(PinChains.FootL));
        var legRest = PinSolver.Rest(body, leg);
        // The foot raised sideways past the hip: the free solver bent the knee backwards here.
        var (sl, sm) = Pose();
        var side = sm[ThighL].Position + Vector3.Normalize(new Vector3(1, 1, 0)) * .6f;
        PinSolver.Reach(body, sl, sm, leg, side, legRest);
        check(Forward(sm, leg, legRest.Normal) && Vector3.Distance(sm[FootL].Position, side) < 1e-4f && Vector3.Dot(KneeSide(sm, leg), Vector3.UnitZ) > 0,
            "a foot raised sideways past the hip bends the knee forward and still reaches");

        // An aim pulled in toward the hip: the knee folds to MaxBend and no further, the foot falling short along the line, without a jump.
        var most = MathF.Sqrt(.4f * .4f * 2 - 2 * .4f * .4f * MathF.Cos((180 - PinSolver.MaxBend) * MathF.PI / 180));
        var line = Vector3.Normalize(Model()[FootL].Position - Model()[ThighL].Position);
        float? last = null;
        var limited = true;
        var deepest = 0f;
        for (var i = 0; i <= 20; i++)
        {
            var (l, m) = Pose();
            var d = .42f - i * .02f;
            var aim = m[ThighL].Position + line * d;
            PinSolver.Reach(body, l, m, leg, aim, legRest);
            var got = Vector3.Distance(m[FootL].Position, m[ThighL].Position);
            deepest = Math.Max(deepest, Bent(m, leg));
            limited &= Bent(m, leg) <= PinSolver.MaxBend + .01f && got >= most - 1e-4f && got >= d - 1e-5f &&
                       (last == null || got <= last + 1e-5f && last - got <= .02f + 1e-5f) && Forward(m, leg, legRest.Normal) &&
                       Vector3.Cross(m[FootL].Position - m[ThighL].Position, line).Length() < 1e-4f;
            last = got;
        }
        check(limited && deepest > PinSolver.MaxBend - .5f, "an aim at the hip folds the knee to 150 degrees and no further, the foot falling short smoothly");
        // A knee the motion folds past the limit isn't straightened by a pin where it is, and folds no further.
        var (dl, _) = Pose();
        dl[KneeL] = dl[KneeL] with { Rotation = Q(Vector3.UnitX, 160) };
        var dm = MotionEvaluator.ModelSpace(body, dl);
        var deepKnee = dm[KneeL].Position;
        var deepFoot = dm[FootL].Position;
        PinSolver.Reach(body, dl, dm, leg, deepFoot, legRest);
        check(Vector3.Distance(dm[KneeL].Position, deepKnee) < 1e-5f && Vector3.Distance(dm[FootL].Position, deepFoot) < 1e-5f,
            "a knee the motion folds past the limit, pinned where it is, doesn't move");
        var (fl, _) = Pose();
        fl[KneeL] = fl[KneeL] with { Rotation = Q(Vector3.UnitX, 160) };
        var fm = MotionEvaluator.ModelSpace(body, fl);
        PinSolver.Reach(body, fl, fm, leg, fm[ThighL].Position + (fm[FootL].Position - fm[ThighL].Position) * .3f, legRest);
        check(Bent(fm, leg) <= 160.01f, "a knee the motion folds past the limit folds no further");

        // Bend turns the bent limb about the line from its root to its aim; 0 is the solver's own pick.
        var lifted = Model()[FootL].Position + new Vector3(0, .15f, .1f);
        var (bl, bm) = Pose();
        PinSolver.Reach(body, bl, bm, leg, lifted, legRest);
        var (zl, zm) = Pose();
        PinSolver.Reach(body, zl, zm, leg, lifted, legRest, 1, 0);
        check(bl.SequenceEqual(zl), "a bend of 0 leaves the solve as it was");
        var axis = Vector3.Normalize(lifted - Model()[ThighL].Position);
        float Turned(MotionTransform[] from, MotionTransform[] to)
        {
            var a = KneeSide(from, leg);
            var b = KneeSide(to, leg);
            return MathF.Atan2(Vector3.Dot(Vector3.Cross(a, b), axis), Vector3.Dot(a, b)) * 180 / MathF.PI;
        }
        var (nl, nm) = Pose();
        PinSolver.Reach(body, nl, nm, leg, lifted, legRest, 1, 90);
        check(MathF.Abs(Turned(bm, nm) - 90) < .5f && Vector3.Distance(nm[FootL].Position, lifted) < 1e-4f && MathF.Abs(Bent(nm, leg) - Bent(bm, leg)) < .01f &&
              Forward(nm, leg, legRest.Normal), "a bend of 90 turns the knee a quarter turn about the line to the aim and keeps the limb's shape");
        var (hl, hm) = Pose();
        PinSolver.Reach(body, hl, hm, leg, lifted, legRest, .5f, 90);
        check(MathF.Abs(Turned(bm, hm) - 45) < .5f, "the bend comes in with the pull");
        var (ml, mm) = Pose();
        PinSolver.Reach(body, ml, mm, leg, lifted, legRest, 1, -90);
        check(MathF.Abs(Turned(bm, mm) + 90) < .5f && Vector3.Distance(mm[FootL].Position, lifted) < 1e-4f, "a negative bend turns the other way");
        // A pin carries its bend to the solver.
        var (pl, pm) = Pose();
        PinSolver.Pin(body, pl, pm, leg, new MotionPin(PinChains.FootL, HoldTurn: false, Bend: 90), -1, new MotionTransform(lifted, Quaternion.Identity, Vector3.One), 1, legRest);
        check(pl.SequenceEqual(nl), "a pin's bend turns its limb as the solver's does");

        // A foot dragged round the hip from in front, past the side, to behind, and a hand from in front, down past the elbow's hinge axis,
        // to behind the back, as the gizmo drags: every frame solved from the pose the drag began on, the limb found once. Where the aim
        // passed the hinge axis, a fresh pick of the bend side once swapped the whole leg over in one frame (XIV Bridge 526). The knee or
        // elbow moves with the aim, bends forward, the end reaches, each frame keys what a drag of one step straight to its aim keys, and
        // a bend stays the angle asked all the way round.
        var handChain = PinChains.Chain(body, new("j_te_l"));
        foreach (var (limb, limbRest, name, bone) in new[] { (leg, legRest, "foot", PinChains.FootL), (handChain, PinSolver.Rest(body, handChain), "hand", "j_te_l") })
            foreach (var offset in new[] { -.3f, -.05f, 0, .05f, .3f, .8f })
            {
                var dragLimb = PoseEdits.Limb(body, bone);
                var dragDoc = new TimelineDocument(100, 100, null, [], 1) with { Motion = [BoneLayer(MotionLayerKind.Pose, 1)] };
                Vector3? lastMid = null, lastAim = null;
                var (worst, apart, offBare, offAim) = (0f, 0f, 0f, 0f);
                var swept = true;
                var steady = true;
                for (var step = 0; step <= 180; step++)
                {
                    var angle = step * MathF.PI / 180;
                    var (wl, wm) = Pose();
                    var (tl, tm) = Pose();
                    var aim = wm[limb.Root].Position + (name == "foot"
                        ? Vector3.Normalize(new Vector3(MathF.Sin(angle), offset, MathF.Cos(angle))) * .6f
                        : Vector3.Normalize(new Vector3(offset, -MathF.Sin(angle), MathF.Cos(angle))) * .4f);
                    PinSolver.Reach(body, wl, wm, limb, aim, limbRest);
                    PinSolver.Reach(body, tl, tm, limb, aim, limbRest, 1, 60);
                    // The drag's keys after this frame against a fresh layer keyed in one step to the same aim.
                    var dragLayer = MotionEdits.Find(dragDoc, "m1")!;
                    dragDoc = PoseEdits.Reach(dragDoc, dragLayer, 0, body, Rest(), MotionEvaluator.ApplyAt(body, Rest(), [dragLayer], 0), bone, aim, 1,
                        start: Rest(), limb: dragLimb);
                    var fresh = BoneLayer(MotionLayerKind.Pose, 1);
                    var onceDoc = PoseEdits.Reach(new TimelineDocument(100, 100, null, [], 1) with { Motion = [fresh] }, fresh, 0, body, Rest(),
                        MotionEvaluator.ApplyAt(body, Rest(), [fresh], 0), bone, aim, 1, start: Rest(), limb: dragLimb);
                    MotionTransform[] Landed(TimelineDocument landedDoc) =>
                        MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, Rest(), [MotionEdits.Find(landedDoc, "m1")!], 0));
                    var landed = Landed(dragDoc);
                    apart = Math.Max(apart, Vector3.Distance(landed[limb.Mid].Position, Landed(onceDoc)[limb.Mid].Position));
                    offBare = Math.Max(offBare, Vector3.Distance(landed[limb.Mid].Position, wm[limb.Mid].Position));
                    offAim = Math.Max(offAim, Vector3.Distance(landed[limb.End].Position, aim));
                    swept &= Forward(wm, limb, limbRest.Normal) && Vector3.Distance(wm[limb.End].Position, aim) < 1e-4f &&
                             Forward(tm, limb, limbRest.Normal) && Vector3.Distance(tm[limb.End].Position, aim) < 1e-4f;
                    if (lastMid is { } mid && lastAim is { } was)
                        worst = Math.Max(worst, Vector3.Distance(wm[limb.Mid].Position, mid) / Vector3.Distance(aim, was));
                    (lastMid, lastAim) = (wm[limb.Mid].Position, aim);
                    var toAim = Vector3.Normalize(aim - wm[limb.Root].Position);
                    var (plainSide, bentSide) = (KneeSide(wm, limb), KneeSide(tm, limb));
                    steady &= MathF.Abs(MathF.Atan2(Vector3.Dot(Vector3.Cross(plainSide, bentSide), toAim), Vector3.Dot(plainSide, bentSide)) * 180 / MathF.PI - 60) < .5f;
                }
                check(swept && worst < 6,
                    $"a {name} dragged round at {offset} moves its knee or elbow with the aim (largest step {worst:0.00} mm a mm), bends it forward and reaches");
                check(apart < 1e-4f, $"a {name} dragged round at {offset} lands each frame as a drag of one step to its aim does (apart up to {apart * 1000:0.000} mm)");
                check(offBare < 1e-4f && offAim < 1e-4f,
                    $"a {name} dragged round at {offset} lands its knee or elbow where the bare solve puts it and its end on the aim (off by up to {offBare * 1000:0.000} mm and {offAim * 1000:0.000} mm)");
                check(steady, $"a {name} dragged round at {offset} with Bend 60 keeps the knee or elbow 60 degrees round from the plain drag's");
            }

        // A drag with a bend lands the hand and turns the elbow about the line to the aim.
        var before = Rest();
        before[UpperArmL] = before[UpperArmL] with { Rotation = Q(Vector3.UnitZ, -20) };
        before[ForearmL] = before[ForearmL] with { Rotation = Q(Vector3.UnitY, -60) };
        var hand = MotionEvaluator.ModelSpace(body, before)[HandL].Position;
        var near = hand + new Vector3(.05f, 0, -.05f);
        var layer = BoneLayer(MotionLayerKind.Offset, 1);
        var doc = new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };
        var arm = PinChains.Chain(body, new("j_te_l"));
        MotionTransform[] Dragged(float bend) => MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before,
            [MotionEdits.Find(PoseEdits.Reach(doc, layer, 0, body, before, before, "j_te_l", near, 1, bend: bend), "m1")!], 0));
        var straight = Dragged(0);
        var turned = Dragged(60);
        var elbowAxis = Vector3.Normalize(near - straight[UpperArmL].Position);
        var from = KneeSide(straight, arm);
        var to = KneeSide(turned, arm);
        check(Vector3.Distance(turned[HandL].Position, near) < .001f &&
              MathF.Abs(MathF.Atan2(Vector3.Dot(Vector3.Cross(from, to), elbowAxis), Vector3.Dot(from, to)) * 180 / MathF.PI - 60) < .5f,
            "a drag with a bend lands the hand and turns the elbow about the line to the aim");
    }

    /// <summary>
    /// Pin feet after a move of the hips (XIV Bridge 540): on a clip whose hips' move goes onto n_hara the feet land where they
    /// do on any other clip. Each foot holds the average of where the motion under the pin has it over a stretch, so the move, which
    /// carries the feet with the hips, moves that spot: with the move on and off the held feet differ by the spots' difference.
    /// </summary>
    private static void SwungHips(Action<bool, string> check)
    {
        var body = Body();
        MotionClip Still(bool onHara)
        {
            var made = MotionClip.FromPoses(body, 2, [.. Enumerable.Range(0, 61).Select(_ => body.Bones.Select(bone => bone.Reference).ToArray())]);
            var clip = new MotionClip(body, made.Duration, made.Samples) { HipsOnHara = onHara };
            clip.CopyFrom(made);
            return clip;
        }
        var swing = new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.Position, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(PinChains.Hips, new BoneTransform(new Vector3(.05f, 0, .02f), Quaternion.Identity, Vector3.One)))]);
        var feet = PinLayer([new(PinChains.FootL, Planted: true), new(PinChains.FootR, Planted: true)], end: 60, key: "m2");
        MotionClip Applied(bool onHara, params MotionLayer[] layers)
        {
            var clip = Still(onHara);
            MotionEvaluator.Apply(clip, layers);
            return clip;
        }
        var (plain, onHara) = (Applied(false, swing, feet), Applied(true, swing, feet));
        var same = All(plain, s => new[] { FootL, FootR, Kosi }.All(b =>
            Vector3.Distance(MotionEvaluator.ModelSpace(body, Row(plain, s))[b].Position, MotionEvaluator.ModelSpace(body, Row(onHara, s))[b].Position) < 1e-5f));
        check(same && onHara.Get(15, Kosi).Position == Vector3.Zero && plain.Get(15, Kosi).Position != Vector3.Zero,
            "Pin feet after a hip move holds the feet where it does when the move goes onto n_hara");

        var swungOnly = Applied(true, swing);
        var unswung = Applied(true, swing with { Enabled = false }, feet);
        var heldOn = MotionEvaluator.Planted(swungOnly, feet);
        var heldOff = MotionEvaluator.Planted(Still(true), feet);
        var explained = true;
        var (held, shift) = (0, 0f);
        foreach (var (bone, foot) in new[] { (PinChains.FootL, FootL), (PinChains.FootR, FootR) })
            for (var s = 0; s < plain.Samples; s++)
                if (heldOn[bone].Hold(s) == 1 && heldOff[bone].Hold(s) == 1 && heldOn[bone].Target(s) is { } on && heldOff[bone].Target(s) is { } off)
                {
                    held++;
                    shift = Math.Max(shift, Vector3.Distance(on.Position, off.Position));
                    explained &= MathF.Abs(Vector3.Distance(MotionEvaluator.ModelSpace(body, Row(onHara, s))[foot].Position,
                        MotionEvaluator.ModelSpace(body, Row(unswung, s))[foot].Position) - Vector3.Distance(on.Position, off.Position)) < 1e-3f;
                }
        check(explained && held > 0 && shift > .005f,
            $"with the move on and off the held feet differ by as much as the spots Pin feet finds on the motion under it ({held} held samples, up to {shift * 100:0.0} cm)");
    }

    // A small body: both legs from the hips, the spine up to the left arm, and a tail. Each leg's knee
    // is bent 20° at rest and so is the left elbow, so the rest pose has bend normals.
    private const int Root = 0, Hara = 1, Kosi = 2, ThighL = 3, KneeL = 4, CalfL = 5, FootL = 6, ToesL = 7,
        ThighR = 8, KneeR = 9, CalfR = 10, FootR = 11, ToesR = 12, SpineA = 13, SpineB = 14, Chest = 15,
        ClavicleL = 16, UpperArmL = 17, ForearmL = 18, HandL = 19, TailA = 20, TailB = 21, TailC = 22, TailD = 23;

    private static SkeletonDescription Body() => new("body", "body-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", Hara, 0, T(Vector3.Zero)),
        new("j_asi_a_l", Kosi, 0, T(new Vector3(.1f, -.1f, 0))),
        new("j_asi_b_l", ThighL, 0, T(new Vector3(0, -.4f, 0), Q(Vector3.UnitX, 20))),
        new("j_asi_c_l", KneeL, 0, T(new Vector3(0, -.2f, 0))),
        new("j_asi_d_l", CalfL, 0, T(new Vector3(0, -.2f, 0))),
        new("j_asi_e_l", FootL, 0, T(new Vector3(0, -.05f, .1f))),
        new("j_asi_a_r", Kosi, 0, T(new Vector3(-.1f, -.1f, 0))),
        new("j_asi_b_r", ThighR, 0, T(new Vector3(0, -.4f, 0), Q(Vector3.UnitX, 20))),
        new("j_asi_c_r", KneeR, 0, T(new Vector3(0, -.2f, 0))),
        new("j_asi_d_r", CalfR, 0, T(new Vector3(0, -.2f, 0))),
        new("j_asi_e_r", FootR, 0, T(new Vector3(0, -.05f, .1f))),
        new("j_sebo_a", Kosi, 0, T(new Vector3(0, .1f, 0))),
        new("j_sebo_b", SpineA, 0, T(new Vector3(0, .15f, 0))),
        new("j_sebo_c", SpineB, 0, T(new Vector3(0, .15f, 0))),
        new("j_sako_l", Chest, 0, T(new Vector3(.05f, .1f, 0))),
        new("j_ude_a_l", ClavicleL, 0, T(new Vector3(.1f, 0, 0))),
        new("j_ude_b_l", UpperArmL, 0, T(new Vector3(.25f, 0, 0), Q(Vector3.UnitY, -20))),
        new("j_te_l", ForearmL, 0, T(new Vector3(.25f, 0, 0))),
        new("n_sippo_a", Kosi, 0, T(new Vector3(0, 0, -.1f))),
        new("n_sippo_b", TailA, 0, T(new Vector3(0, 0, -.1f))),
        new("n_sippo_c", TailB, 0, T(new Vector3(0, 0, -.1f))),
        new("n_sippo_d", TailC, 0, T(new Vector3(0, 0, -.1f))),
    ], [], [], []);

    /// <summary>Every bone of <see cref="Body"/> but n_sippo_c has a track.</summary>
    private static ImmutableArray<short> Tracked() => [.. Enumerable.Range(0, Body().Bones.Length).Where(b => b != TailC).Select(b => (short)b)];

    private static string[] Names(IEnumerable<int> bones) => [.. bones.Select(b => Body().Bones[b].Name)];

    private static void Chains(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        var leg = PinChains.Chain(body, new(PinChains.FootL));
        check(leg.Shape == PinChainShape.Limb && Names(leg.Bones).SequenceEqual(["j_asi_a_l", "j_asi_b_l"]) && leg.Root == ThighL && leg.Mid == KneeL && leg.End == FootL,
            "a pinned foot bends the thigh and the knee, the calf link rigid");
        check(Names(PinChains.Chain(body, new("j_te_l", Top: "j_sako_l")).Bones).SequenceEqual(["j_sako_l", "j_ude_a_l", "j_ude_b_l"]), "a top above the limb adds the bones above");
        check(Names(PinChains.Chain(body, new(PinChains.FootL, Top: "j_kosi")).Bones).SequenceEqual(["j_kosi", "j_asi_a_l", "j_asi_b_l"]),
            "a top above the leg adds the hips and still leaves the calf link rigid");
        check(Names(PinChains.Chain(body, new("n_sippo_d")).Bones).SequenceEqual(["n_sippo_b", "n_sippo_c"]) && PinChains.DefaultTop(body, "n_sippo_d") == "n_sippo_b",
            "another bone bends two bones up");
        check(PinChains.DefaultTop(body, "j_te_l") == "j_ude_a_l" && PinChains.Chain(body, new("j_te_l")) is { Shape: PinChainShape.Limb, Root: UpperArmL, Mid: ForearmL },
            "a pinned hand bends the upper arm and the forearm by default");
        check(PinChains.Chain(body, new("j_te_l", Top: "j_ude_b_l")) is { Shape: PinChainShape.Chain, Root: -1, Mid: -1 } chain && Names(chain.Bones).SequenceEqual(["j_ude_b_l"]),
            "a top inside the limb bends only what it allows, as a chain");
        check(Names(PinChains.Chain(body, new("n_sippo_b")).Bones).SequenceEqual(["j_kosi", "n_sippo_a"]), "two up may reach the hips, which sit below the body");
        check(Names(PinChains.Chain(body, new("n_sippo_a")).Bones).SequenceEqual(["j_kosi"]), "fewer ancestors below the body use what there is");
        check(PinChains.Chain(body, new("j_kosi")) is { Shape: PinChainShape.None, Bones.IsEmpty: true } && PinChains.DefaultTop(body, "j_kosi") == null,
            "a bone under the body has nothing to bend");
        check(PinChains.TopChoices(body, "j_te_l").SequenceEqual(["j_ude_b_l", "j_ude_a_l", "j_sako_l", "j_sebo_c", "j_sebo_b", "j_sebo_a", "j_kosi"]), "top choices stop before the body");
        check(PinChains.TopChoices(body, "j_te_l", "j_sebo_b").SequenceEqual(["j_ude_b_l", "j_ude_a_l", "j_sako_l", "j_sebo_c"]) &&
              PinChains.TopChoices(body, "j_te_l", "j_asi_a_l").SequenceEqual(["j_ude_b_l", "j_ude_a_l", "j_sako_l", "j_sebo_c", "j_sebo_b", "j_sebo_a"]),
            "top choices leave out the bone the pin rides and every bone it hangs from");
        check(Names(PinChains.Changed(body, new(PinChains.FootL))).Order().SequenceEqual(new[] { "j_asi_a_l", "j_asi_b_l", "j_asi_d_l" }.Order()),
            "a pin changes its bone and the bones it bends, not the rigid link");
        reject(() => PinChains.Check(body, PinLayer([new("j_nothing")])), "a pinned bone the skeleton is missing is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, RelativeTo: "j_nothing")])), "a relative bone the skeleton is missing is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, Top: "j_sako_l")])), "a top that is not an ancestor is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, Top: "n_hara")])), "the body as top is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, Top: PinChains.FootL)])), "the pinned bone as its own top is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, RelativeTo: PinChains.FootL)])), "relative to itself is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, RelativeTo: "j_asi_e_l")])), "relative to a bone below the pin is refused");
        reject(() => PinChains.Check(body, PinLayer([new("j_te_l", Top: "j_sebo_a", RelativeTo: "j_sebo_c")])), "relative to a bone in the chain is refused");
        reject(() => PinChains.Check(body, PinLayer([new(PinChains.FootL, RelativeTo: "j_asi_c_l")])), "relative to a bone below the knee the pin bends is refused");
        reject(() => PinChains.Check(body, PinLayer([new("j_te_l", Top: "j_kosi", RelativeTo: "j_asi_a_l")])), "relative to a bone hanging from a chain bone is refused");
        check(!PinChains.Changed(body, new("j_kosi")).Any(), "a pin with nothing to bend changes no bone");
        PinChains.Check(body, PinLayer([new("j_te_l", RelativeTo: "j_sebo_c")]));
        check(PinChains.Untracked(body, PinLayer([new("n_sippo_d", Planted: true)]), Tracked()).SequenceEqual(["n_sippo_c"]) &&
              PinChains.Untracked(body, PinLayer([new("n_sippo_d", Planted: true)]), []).IsEmpty, "a chain bone without a track is named");
        check(PinChains.Untracked(body, PinLayer([new("n_sippo_d")]), Tracked()).IsEmpty &&
              PinChains.Untracked(body, PinLayer([new("n_sippo_d")], [Key(0, ("n_sippo_d", T(Vector3.Zero)))]), Tracked()).SequenceEqual(["n_sippo_c"]),
            "a keyed pin without keys bends nothing, so it names no bone");
        reject(() => MotionEvaluator.CheckBones([PinLayer([new(PinChains.FootL, Top: "j_sako_l")])], body), "CheckBones runs the pin rules");
    }

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    /// <summary>The twist of <paramref name="q"/> about the unit <paramref name="axis"/>, in degrees.</summary>
    private static float Roll(Quaternion q, Vector3 axis)
    {
        q = Quaternion.Normalize(q.W < 0 ? -q : q);
        var along = Vector3.Dot(new Vector3(q.X, q.Y, q.Z), axis);
        return 2 * MathF.Atan2(along, q.W) * 180 / MathF.PI;
    }

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static MotionLayer PinLayer(ImmutableArray<MotionPin> pins, ImmutableArray<MotionKey> keys = default, int start = 0, int end = 30,
        int fadeIn = 0, int fadeOut = 0, float amount = 1, MotionInterpolation ease = MotionInterpolation.Linear, string key = "m1") =>
        new(key, MotionLayerKind.Pin, "Pin 1", start, end, fadeIn, fadeOut, amount, PoseComponents.Rotation | PoseComponents.Position, ease, [], keys, Pins: pins);

    private static MotionKey Key(int frame, params (string Bone, BoneTransform Value)[] bones) =>
        new(frame, ImmutableDictionary.CreateRange(StringComparer.Ordinal, bones.Select(b => KeyValuePair.Create(b.Bone, b.Value))));

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        var foot = PinChains.FootL;
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot), new(foot)])), "a bone pinned twice is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new("")])), "a pin without a bone is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot)], [Key(0, ("j_te_l", T(Vector3.Zero)))])), "a key naming an unpinned bone is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Planted: true)], [Key(0, (foot, T(Vector3.Zero)))])), "a key naming a planted pin is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot)], amount: 1.5f)), "a pull above 1 is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Sensitivity: (PinSensitivity)7)])), "an unknown sensitivity is refused");
        reject(() => MotionEvaluator.Validate(new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All,
            MotionInterpolation.Linear, Pins: [new(foot)])), "pins on an offset layer are refused");
        MotionEvaluator.Validate(PinLayer([new(foot, Planted: true), new(PinChains.FootR)], [Key(0, (PinChains.FootR, T(Vector3.Zero)))]));
        check(!MotionEvaluator.Active(PinLayer([])) && MotionEvaluator.Active(PinLayer([new(foot, Planted: true)])) &&
              !MotionEvaluator.Active(PinLayer([new(foot)])) && MotionEvaluator.Active(PinLayer([new(foot)], [Key(0, (foot, T(Vector3.Zero)))])) &&
              !MotionEvaluator.Active(PinLayer([new(foot, Planted: true)], amount: 0)), "a pin layer is active with a planted pin or a keyed one, and a pull");
        check(MotionEvaluator.Weight(PinLayer([new(foot)], amount: 1.5f), 15, 30) == 1 && MotionEdits.MaxAmount(MotionLayerKind.Pin) == 1 &&
              MotionEdits.KindName(MotionLayerKind.Pin) == "Pin",
            "a pin's pull caps at 1 and the kind is named Pin");
        var a = PinLayer([new(foot)]);
        check(!MotionEdits.Same(a, a with { Pins = [new(foot, HoldTurn: false)] }) && MotionEdits.Same(a, a with { Pins = [new(foot)] }), "layers differ by their pins");
        check(!MotionEdits.Same(a, a with { Pins = [new(foot, Bend: 30)] }), "layers differ by a pin's bend");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Bend: float.NaN)])), "a bend that isn't a number is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Bend: 200)])), "a bend past a half turn is refused");
        MotionEvaluator.Validate(PinLayer([new(foot, Bend: 180), new(PinChains.FootR, Bend: -180)]));
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Planted: true, Threshold: float.NaN)])), "a threshold that isn't a number is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Planted: true, Threshold: .5f)])), "a threshold past the slider's range is refused");
        reject(() => MotionEvaluator.Validate(PinLayer([new(foot, Planted: true, Threshold: -.05f)])), "a negative threshold is refused");
        MotionEvaluator.Validate(PinLayer([new(foot, Planted: true, Threshold: PinPlanting.MinThreshold), new(PinChains.FootR, Planted: true, Threshold: PinPlanting.MaxThreshold)]));
        check(!MotionEdits.Same(a, a with { Pins = [new(foot, Threshold: .1f)] }), "layers differ by a pin's threshold");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-pin-layer-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_loop.pap", "pose06_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var foot = PinChains.FootL;
            var layer = PinLayer([new(foot, HoldTurn: false, RelativeTo: "j_sebo_c", Top: "j_sako_l", Bend: 45), new(PinChains.FootR, Planted: true, Sensitivity: PinSensitivity.Loose, Floor: true, Threshold: .12f),
                    new("j_te_l", RelativeTo: "j_sebo_a", Partner: Partner())],
                [Key(3, (foot, T(new Vector3(.1f, .2f, .3f), Q(Vector3.UnitY, 10))))]);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single();
            check(loaded.Kind == MotionLayerKind.Pin && loaded.Pins.SequenceEqual(layer.Pins) && MotionEdits.Same(loaded, layer),
                "a journal keeps a pin layer, its pins and their settings");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            // Journals written while pins had Soft follow: the leftover Soft is ignored.
            var leftover = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            leftover["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![2]!["Soft"] = true;
            File.WriteAllText(path, leftover.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single().Pins.SequenceEqual(layer.Pins),
                "a journal with a pin's old Soft loads the pin as saved");
            // Journals written before the bend angle have no Bend: their pins bend as the solver picks.
            var unbent = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(unbent["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![0]!.AsObject().Remove("Bend"), "a journal stores a pin's bend as Bend");
            // And before Floor: their feet stay where the motion has them.
            check(unbent["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![1]!.AsObject().Remove("Floor"), "a journal stores a pin's floor as Floor");
            // And before Threshold: their pins go by their sensitivity.
            check(unbent["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![1]!.AsObject().Remove("Threshold"), "a journal stores a pin's threshold as Threshold");
            // And before partner pins: their pins ride this character.
            check(unbent["Request"]!["Timeline"]!["Motion"]![0]!["Pins"]![2]!.AsObject().Remove("Partner"), "a journal stores a pin's partner as Partner");
            File.WriteAllText(path, unbent.ToJsonString());
            var plain = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single();
            check(plain.Pins[0] == layer.Pins[0] with { Bend = 0 } && plain.Pins[1] == layer.Pins[1] with { Floor = false, Threshold = 0 } &&
                  plain.Pins[2] == layer.Pins[2] with { Partner = null },
                "an older journal's pins load with no bend, the feet off the floor setting, no threshold and no partner");
            // Journals written before pin layers have no Pins.
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json["Request"]!["Timeline"]!["Motion"]![0]!.AsObject().Remove("Pins"), "a journal stores a layer's pins as Pins");
            File.WriteAllText(path, json.ToJsonString());
            var older = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single();
            check(older.Pins is { IsDefault: false, IsEmpty: true } && !MotionEvaluator.Active(older), "an older journal loads with no pins");
        }
        finally { Directory.Delete(temp, true); }
    }
}
