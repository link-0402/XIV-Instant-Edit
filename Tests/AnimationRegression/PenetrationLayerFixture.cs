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

/// <summary>Penetration layers: a shaft aimed at a partner's opening, or an opening that opens for a partner. Their record, checks, journals and edits.</summary>
internal static partial class PenetrationLayerFixture
{
    private static readonly Guid Partner = new("3c9e5a71-2b4d-4f08-9a6e-71d2c8b45e19");
    private const string Clip = "chara/human/c0101/animation/a0001/bt_common/emote/pose01_loop.pap";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Validation(check, reject);
        Journals(check);
        Wiring(check);
        Edits(check);
        Bones(check, reject);
        Partners(check, reject);
        Views(check);
        Tracks(check, reject);
        Giving(check);
        Receiving(check);
        Planner(check);
        Picker(check);
        Skin(check);
    }

    /// <summary>The picker's and the panel's rules: what the menu, a role, Add and Link back refuse, where the picker starts, and the edits they commit.</summary>
    private static void Picker(Action<bool, string> check)
    {
        var shafted = Skeleton(Line(MotionPenetrations.ShaftBones));
        var vagina = Skeleton([.. Line([]), ("iv_omanko", "j_kosi"), ("iv_inshin_l", "iv_omanko"), ("iv_inshin_r", "iv_omanko")]);
        var anus = Skeleton([.. Line([]), ("iv_koumon", "j_kosi"), ("iv_koumon_l", "iv_koumon"), ("iv_koumon_r", "iv_koumon")]);
        var bare = Skeleton(Line([]));
        var both = Skeleton([.. Line(MotionPenetrations.ShaftBones), ("iv_omanko", "j_kosi"), ("iv_inshin_l", "iv_omanko"), ("iv_inshin_r", "iv_omanko")]);

        // The menu item: no partner first, then no skeleton, then none of either role's bones.
        check(PenetrationPicker.MenuRefused(null, false) == TimelineWindowViews.LinkNoPartner && PenetrationPicker.MenuRefused(shafted, false) == TimelineWindowViews.LinkNoPartner &&
              PenetrationPicker.MenuRefused(null, true) == TimelineWindowViews.SkeletonUnknown && PenetrationPicker.MenuRefused(bare, true) == TimelineWindowViews.PenetrationNoBones,
            "penetration picker: the menu item says there is no partner, no skeleton yet, or no IVCS bones, in that order");
        check(PenetrationPicker.MenuRefused(shafted, true) == null && PenetrationPicker.MenuRefused(vagina, true) == null && PenetrationPicker.MenuRefused(anus, true) == null,
            "penetration picker: a skeleton with either role's bones may open the picker");

        // A role: giving needs the shaft's top, receiving the opening and its sides.
        static bool Refused(SkeletonDescription skeleton, PenetrationRole role, PenetrationTarget target) =>
            PenetrationPicker.RoleRefused(skeleton, role, target) == TimelineWindowViews.PenetrationNoBones;
        check(!Refused(shafted, PenetrationRole.Giving, PenetrationTarget.Vagina) && !Refused(shafted, PenetrationRole.Giving, PenetrationTarget.Anus) &&
              Refused(shafted, PenetrationRole.Receiving, PenetrationTarget.Vagina) && Refused(shafted, PenetrationRole.Receiving, PenetrationTarget.Anus),
            "penetration picker: a skeleton with a shaft may give into either opening, not receive");
        check(!Refused(vagina, PenetrationRole.Receiving, PenetrationTarget.Vagina) && Refused(vagina, PenetrationRole.Receiving, PenetrationTarget.Anus) &&
              Refused(vagina, PenetrationRole.Giving, PenetrationTarget.Vagina) && !Refused(anus, PenetrationRole.Receiving, PenetrationTarget.Anus) &&
              Refused(anus, PenetrationRole.Receiving, PenetrationTarget.Vagina) && Refused(bare, PenetrationRole.Giving, PenetrationTarget.Vagina),
            "penetration picker: a skeleton receives only into the openings it has");

        // Where the picker starts: giving when the skeleton can, else receiving into an opening it has.
        check(PenetrationPicker.Start(shafted) == (PenetrationRole.Giving, PenetrationTarget.Vagina) && PenetrationPicker.Start(both) == (PenetrationRole.Giving, PenetrationTarget.Vagina) &&
              PenetrationPicker.Start(vagina) == (PenetrationRole.Receiving, PenetrationTarget.Vagina) && PenetrationPicker.Start(anus) == (PenetrationRole.Receiving, PenetrationTarget.Anus) &&
              PenetrationPicker.Start(bare) == null,
            "penetration picker: it starts on Giving when the skeleton can give, else on Receiving into an opening it has");

        // Add: refused while this skeleton lacks the role's bones, or the clip already has the layer.
        var mine = Giving();
        ImmutableArray<MotionLayer> motion = [Layer(mine) with { Enabled = false }];
        check(PenetrationPicker.AddRefused([], shafted, mine) == null && PenetrationPicker.AddRefused(motion, shafted, mine) == TimelineWindowViews.PenetrationAlreadyThere &&
              PenetrationPicker.AddRefused(motion, shafted, mine with { Target = PenetrationTarget.Anus }) == null &&
              PenetrationPicker.AddRefused([], vagina, mine) == TimelineWindowViews.PenetrationNoBones &&
              PenetrationPicker.AddRefused([], vagina, Receiving() with { Target = PenetrationTarget.Anus }) == TimelineWindowViews.PenetrationNoBones,
            "penetration picker: Add is refused while the skeleton is missing the role's bones or the clip already has that layer");

        // Link back: refused while the partner's clip is read-only, it already has the other side, or its skeleton lacks those bones.
        var partnerKey = new WorkspaceKey(Partner);
        var empty = new TimelineDocument(30, 30, null, [], 1);
        LinkView View(WorkspaceKey key, SkeletonDescription skeleton, TimelineDocument doc, bool readOnly = false) =>
            new(key, key.IsSelf ? "You" : "Partner One", Clip, 1, new MotionClip(skeleton, 1 / 30f, 2), doc, readOnly, 1);
        string? Back(LinkView view, MotionPenetration penetration) => PenetrationPicker.BackRefused(view, penetration, null, "chara/self.pap", 2);
        var hers = View(partnerKey, vagina, empty);
        var answered = hers with { Document = empty with { Motion = [Layer(Receiving() with { Partner = null }) with { Enabled = false }] } };
        check(Back(hers, mine) == null && Back(View(partnerKey, shafted, empty), Receiving()) == null,
            "penetration picker: a partner with the other side's bones may take the link back");
        check(Back(answered, mine) == TimelineWindowViews.PenetrationAlreadyBack("Partner One") &&
              Back(hers with { Document = empty with { Motion = [Layer(Receiving() with { Partner = null, Target = PenetrationTarget.Anus })] } }, mine) == null &&
              Back(hers with { Document = empty with { Motion = [Layer(Receiving())] } }, mine) == null,
            "penetration picker: a partner already playing the other side here, on or off, can't take it again; one for another opening or actor can");
        check(Back(hers with { ReadOnly = true }, mine) == TimelineWindowViews.LinkReadOnly("Partner One") &&
              Back(answered with { ReadOnly = true }, mine) == TimelineWindowViews.LinkReadOnly("Partner One"),
            "penetration picker: a read-only partner can't take the link back, first");
        check(Back(View(partnerKey, shafted, empty), mine) == TimelineWindowViews.PenetrationNoBonesFor("Partner One") &&
              Back(hers, Receiving()) == TimelineWindowViews.PenetrationNoBonesFor("Partner One") &&
              Back(hers, mine with { Target = PenetrationTarget.Anus }) == TimelineWindowViews.PenetrationNoBonesFor("Partner One"),
            "penetration picker: a partner whose skeleton is missing the other side's bones can't take the link back");
        var you = View(WorkspaceKey.Self, vagina, answered.Document);
        check(Back(you, mine) == TimelineWindowViews.PenetrationAlreadyBack("You") && TimelineWindowViews.PenetrationAlreadyBack("You") != TimelineWindowViews.PenetrationAlreadyBack("Partner One") &&
              TimelineWindowViews.PenetrationNoBonesFor("You") != TimelineWindowViews.PenetrationNoBonesFor("Partner One") &&
              !TimelineWindowViews.PenetrationNoBonesFor("You").Contains("You's") &&
              TimelineWindowViews.PenetrationBackMissing("You") != TimelineWindowViews.PenetrationBackMissing("Partner One") &&
              TimelineWindowViews.PenetrationBackMissing("Partner One").Contains("Partner One") && !TimelineWindowViews.PenetrationBackMissing("You").Contains("You has"),
            "penetration picker: Link back's lines say you for your own clip");

        // Its hover: why it is refused, else the layer it adds there.
        check(PenetrationPicker.BackHover(hers, mine, "why") == "why" && PenetrationPicker.BackHover(hers, mine, null) == TimelineWindowViews.PenetrationBackAdds("Partner One", PenetrationRole.Receiving) &&
              PenetrationPicker.BackHover(hers, Receiving(), null) == TimelineWindowViews.PenetrationBackAdds("Partner One", PenetrationRole.Giving) &&
              TimelineWindowViews.PenetrationBackAdds("Partner One", PenetrationRole.Receiving).Contains("Receiving") &&
              TimelineWindowViews.PenetrationBackAdds("Partner One", PenetrationRole.Giving).Contains("Giving") &&
              PenetrationPicker.BackHover(you, mine, null).Contains("you") && !PenetrationPicker.BackHover(you, mine, null).Contains("You"),
            "penetration picker: Link back's hover says which layer it adds, and on whom");

        // The panel: a Target the layer's skeleton lacks for its role is greyed as the picker refuses it.
        check(PenetrationPicker.TargetRefused(vagina, PenetrationRole.Receiving, PenetrationTarget.Vagina) == null &&
              PenetrationPicker.TargetRefused(vagina, PenetrationRole.Receiving, PenetrationTarget.Anus) == TimelineWindowViews.PenetrationNoBones &&
              PenetrationPicker.TargetRefused(shafted, PenetrationRole.Giving, PenetrationTarget.Vagina) == null &&
              PenetrationPicker.TargetRefused(shafted, PenetrationRole.Giving, PenetrationTarget.Anus) == null,
            "penetration panel: a target the layer's skeleton is missing for its role is greyed");
        // Its Partner combo: picking the partner the layer names re-points it while that partner has another clip open.
        var named = hers with { GamePath = Clip, Binding = 1 };
        check(!PenetrationPicker.Repoints(mine, named) && !PenetrationPicker.Repoints(mine, named with { GamePath = Clip.ToUpperInvariant() }) &&
              PenetrationPicker.Repoints(mine, named with { GamePath = "chara/human/c0101/animation/a0001/bt_common/emote/pose02_loop.pap" }) &&
              PenetrationPicker.Repoints(mine, named with { Binding = 2 }) && PenetrationPicker.Repoints(mine, you),
            "penetration panel: picking the same partner re-points the layer only when another clip of theirs is open");
        // Selecting a layer starts on a bone it moves: the shaft's top, or the opening's left side.
        check(LayerPanel.PenetrationBone(mine) == "iv_ochinko_a" && LayerPanel.PenetrationBone(Receiving()) == "iv_inshin_l" &&
              LayerPanel.PenetrationBone(Receiving() with { Target = PenetrationTarget.Anus }) == "iv_koumon_l",
            "penetration panel: a giving layer selects the shaft's top, a receiving one its opening's left side");

        // The panel's edits: Follow starts with both feet, each time it is picked; unticking them stays.
        var doc = MotionEdits.AddPenetration(empty, mine, "Penetration: Partner One", out var key);
        ImmutableArray<string> Holds(TimelineDocument d) => MotionEdits.Find(d, key)!.Penetration!.Holds;
        var follow = MotionEdits.SetPenetration(doc, key, mine with { Mode = PenetrationMode.Follow });
        var oneFoot = MotionEdits.SetPenetration(follow, key, mine with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootR] });
        var noFeet = MotionEdits.SetPenetration(oneFoot, key, mine with { Mode = PenetrationMode.Follow });
        var angle = MotionEdits.SetPenetration(noFeet, key, mine with { Mode = PenetrationMode.AngleOnly, Holds = [PinChains.FootL] });
        var again = MotionEdits.SetPenetration(angle, key, mine with { Mode = PenetrationMode.Follow });
        check(Holds(follow).SequenceEqual([PinChains.FootL, PinChains.FootR]) && Holds(again).SequenceEqual([PinChains.FootL, PinChains.FootR]) && Holds(angle).IsEmpty,
            "penetration picker: switching a giving layer to Follow holds both feet, again after Angle only");
        check(Holds(oneFoot).SequenceEqual([PinChains.FootR]) && Holds(noFeet).IsEmpty,
            "penetration picker: unticking the feet of a follow keeps them unticked");
        var receiving = MotionEdits.AddPenetration(empty, Receiving(), "x", out var receivingKey);
        check(MotionEdits.Find(MotionEdits.SetPenetration(receiving, receivingKey, Receiving() with { Mode = PenetrationMode.Follow }), receivingKey)!.Penetration!.Holds.IsEmpty,
            "penetration picker: a receiving layer never holds the feet");

        // No edit commits holds Validate refuses: only the feet, each once.
        var junk = mine with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootR, "j_te_l", PinChains.FootR, PinChains.FootL, PinChains.Hips] };
        var set = MotionEdits.SetPenetration(follow, key, junk);
        var replaced = MotionEdits.Replace(follow, MotionEdits.Find(follow, key)! with { Penetration = junk });
        var addedJunk = MotionEdits.AddPenetration(empty, junk, "x", out var junkKey);
        var only = MotionEdits.SetPenetration(follow, key, mine with { Mode = PenetrationMode.Follow, Holds = ["j_te_r"] });
        bool Valid(TimelineDocument d, string k)
        {
            try
            {
                MotionEvaluator.Validate(MotionEdits.Find(d, k)!);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
        check(Holds(set).SequenceEqual([PinChains.FootL, PinChains.FootR]) && Holds(replaced).SequenceEqual([PinChains.FootL, PinChains.FootR]) &&
              MotionEdits.Find(addedJunk, junkKey)!.Penetration!.Holds.SequenceEqual([PinChains.FootL, PinChains.FootR]) && Holds(only).IsEmpty &&
              Valid(set, key) && Valid(replaced, key) && Valid(addedJunk, junkKey) && Valid(only, key),
            "penetration picker: an edit keeps only the feet in the holds, each once, so the layer stays valid");
    }

    private static void Validation(Action<bool, string> check, Action<Action, string> reject)
    {
        MotionEvaluator.Validate(Layer(Giving()));
        MotionEvaluator.Validate(Layer(Receiving(), "m2"));
        MotionEvaluator.Validate(Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL, PinChains.FootR] }));
        MotionEvaluator.Validate(Layer(Receiving() with { Spread = 0 }));
        MotionEvaluator.Validate(Layer(Receiving() with { Spread = MotionPenetrations.MaxSpread, Target = PenetrationTarget.Anus, Partner = null }));

        void Refused(MotionLayer layer, string what) => reject(() => MotionEvaluator.Validate(layer), what);
        Refused(Layer(null), "penetration: a layer without its record is refused");
        Refused(Layer(Giving() with { Role = (PenetrationRole)7 }), "penetration: a role that isn't one is refused");
        Refused(Layer(Giving() with { Target = (PenetrationTarget)9 }), "penetration: a target that isn't one is refused");
        Refused(Layer(Giving() with { Mode = (PenetrationMode)5 }), "penetration: a mode that isn't one is refused");
        Refused(Layer(Giving() with { PartnerClip = "" }), "penetration: a partner clip without a path is refused");
        Refused(Layer(Receiving() with { Spread = float.NaN }), "penetration: a spread that isn't a number is refused");
        Refused(Layer(Receiving() with { Spread = -.001f }), "penetration: a spread below 0 is refused");
        Refused(Layer(Receiving() with { Spread = .051f }), "penetration: a spread past 5 cm is refused");
        Refused(Layer(Giving() with { Holds = ["j_te_l"] }), "penetration: holding a bone other than the feet is refused");
        Refused(Layer(Giving() with { Holds = [PinChains.FootL, PinChains.FootL] }), "penetration: holding a foot twice is refused");
        Refused(Layer(Receiving() with { Holds = [PinChains.FootL] }), "penetration: holds on the receiving side are refused");
        Refused(Layer(Giving()) with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("iv_ochinko_a", T(Vector3.Zero)))] },
            "penetration: a layer with keys is refused");
        Refused(Layer(Giving()) with { Pins = [new MotionPin("iv_ochinko_a")] }, "penetration: a layer with pins is refused");
        Refused(Layer(Giving()) with { Bones = ["iv_ochinko_a"] }, "penetration: a layer listing bones is refused");
        Refused(Layer(Giving(), amount: 1.5f), "penetration: the amount stops at 100%");
        Refused(new MotionLayer("m1", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
                Link: new MotionLink("j_te_r", Partner, "j_te_l", Clip, 1), Penetration: Giving()),
            "penetration: a link layer with a penetration record is refused");
        Refused(new MotionLayer("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Penetration: Giving()),
            "penetration: an offset layer with a penetration record is refused");

        // Active only with its partner's track, as a link.
        var layer = Layer(Giving());
        var set = Set(("m1", Still()));
        check(!MotionEvaluator.Active(layer) && !MotionEvaluator.Active(layer, MotionLinkSet.Empty) && !MotionEvaluator.Active(layer, Set(("m9", Still()))),
            "penetration: a layer without its partner's track does nothing");
        check(MotionEvaluator.Active(layer, set) && MotionEvaluator.Active(Layer(Receiving()), set), "penetration: a layer with its partner's track is active");
        check(!MotionEvaluator.Active(Layer(Receiving() with { Spread = 0 }), set) && MotionEvaluator.Active(Layer(Giving() with { Spread = 0 }), set),
            "penetration: a receiving layer at spread 0 does nothing, a giving one still aims");
        check(!MotionEvaluator.Active(layer with { Amount = 0 }, set) && !MotionEvaluator.Active(layer with { Enabled = false }, set) &&
              !MotionEvaluator.Active(layer with { Penetration = null }, set),
            "penetration: a layer at 0%, off or without its record does nothing");
        check(MotionEvaluator.BlendsAtMostFully(MotionLayerKind.Penetration) && MotionEvaluator.Weight(layer, 15, 30) == 1 &&
              MotionEdits.MaxAmount(MotionLayerKind.Penetration) == 1, "penetration: the amount blends at most fully");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-penetration-layer-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource(Clip, "pose01_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var giving = Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL], Spread = .03f }) with { FadeIn = 3 };
            var receiving = Layer(Receiving() with { Target = PenetrationTarget.Anus, Partner = null, Spread = .02f }, "m2") with { Name = "Penetration 2" };
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false,
                AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [giving, receiving]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            check(loaded.Length == 2 && MotionEdits.Same(loaded[0], giving) && MotionEdits.Same(loaded[1], receiving) &&
                  loaded[0].Penetration!.Holds.SequenceEqual([PinChains.FootL]) && loaded[1].Penetration!.Partner == null,
                "penetration: a journal keeps both layers and their records");

            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var saved = File.ReadAllText(path);
            JsonNode Layers(JsonObject json) => json["Request"]!["Timeline"]!["Motion"]!;
            MotionLayer LoadEdited(Action<JsonObject> edit)
            {
                var json = JsonNode.Parse(saved)!.AsObject();
                edit(json);
                File.WriteAllText(path, json.ToJsonString());
                return new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion[0];
            }

            var stored = Layers(JsonNode.Parse(saved)!.AsObject());
            int Number(int layer, string field) => stored[layer]!["Penetration"]![field]!.GetValue<int>();
            check(stored[0]!["Kind"]!.GetValue<int>() == 18 && stored[1]!["Kind"]!.GetValue<int>() == 18,
                "penetration: a journal stores the kind as 18");
            check(Number(0, "Role") == 0 && Number(0, "Target") == 0 && Number(0, "Mode") == 1 &&
                  Number(1, "Role") == 1 && Number(1, "Target") == 1 && Number(1, "Mode") == 0,
                "penetration: a journal stores the role, target and mode as numbers");

            var removed = false;
            var unrecorded = LoadEdited(json => removed = Layers(json)[0]!.AsObject().Remove("Penetration"));
            var refused = false;
            try { MotionEvaluator.Validate(unrecorded); }
            catch (InvalidDataException) { refused = true; }
            check(removed && unrecorded.Kind == MotionLayerKind.Penetration && unrecorded.Penetration == null && refused,
                "penetration: a layer without its record loads with none and is refused");

            var stripped = 0;
            var older = LoadEdited(json =>
            {
                var fields = Layers(json)[0]!["Penetration"]!.AsObject();
                foreach (var field in new[] { "Holds", "Mode", "Spread" })
                    stripped += fields.Remove(field) ? 1 : 0;
            });
            check(stripped == 3 && older.Penetration is { Holds: { IsDefault: false, IsEmpty: true }, Mode: PenetrationMode.AngleOnly } kept &&
                  kept.Spread == .015f && kept.Spread == MotionPenetrations.DefaultSpread,
                "penetration: a record without holds, mode and spread loads holding nothing, angle only, at the default spread");
        }
        finally { Directory.Delete(temp, true); }
    }

    /// <summary>Partner tracks and the document's changed state.</summary>
    private static void Wiring(Action<bool, string> check)
    {
        var giving = Layer(Giving());
        var receiving = Layer(Receiving(), "m2");
        var offset = new MotionLayer("m3", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", T(new Vector3(.01f, 0, 0))))]);
        ImmutableArray<MotionLayer> partnerLayers = [giving, receiving, offset];
        check(MotionLinks.Own(partnerLayers, null).Select(layer => layer.Key).SequenceEqual(["m3"]) &&
              MotionLooks.PartnerOwn(partnerLayers).Select(layer => layer.Key).SequenceEqual(["m3"]),
            "penetration: a partner track never carries a penetration layer");
        check(MotionLinks.Tracked(giving) && MotionLinks.Tracked(receiving) && MotionLinks.TrackKeys(giving).SequenceEqual(["m1"]) &&
              MotionLinks.TrackKeys(receiving).SequenceEqual(["m2"]) && !MotionLinks.Tracked(Layer(null)),
            "penetration: a layer follows one partner track, under its own key");
        check(MotionPenetrations.FollowsPartner(giving) && !MotionPenetrations.FollowsPartner(Layer(null)) && !MotionPenetrations.FollowsPartner(offset),
            "penetration: a layer with its record follows a partner");
        check(MotionPenetrations.MayChange(giving) && MotionPenetrations.MayChange(receiving) &&
              !MotionPenetrations.MayChange(Layer(Receiving() with { Spread = 0 })) && MotionPenetrations.MayChange(Layer(Giving() with { Spread = 0 })) &&
              !MotionPenetrations.MayChange(giving with { Enabled = false }) && !MotionPenetrations.MayChange(giving with { Amount = 0 }) &&
              !MotionPenetrations.MayChange(giving with { Weights = [new MotionWeight(0, 0), new MotionWeight(30, 0)] }) &&
              !MotionPenetrations.MayChange(Layer(null)),
            "penetration: a layer may change the motion when on, weighted, with an amount, and aiming or spreading");
        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [giving] };
        check(doc.MotionChanged && !(doc with { Motion = [giving with { Enabled = false }] }).MotionChanged &&
              !(doc with { Motion = [Layer(Receiving() with { Spread = 0 })] }).MotionChanged,
            "penetration: MotionChanged_OnlyPenetration: a document whose only layer is a giving layer changes the motion");

        // The bones the layer moves count for later layers, race copies and what they hold.
        var his = His();
        var hisIndex = MotionEvaluator.Index(his);
        var tracked = new short[] { 0, 1, 2 };
        check(MotionSymmetry.Animated(his, tracked, [giving], 1) is { } animated && MotionPenetrations.ShaftBones.All(bone => animated.Contains(hisIndex[bone])) &&
              !MotionSymmetry.Animated(his, tracked, [giving with { Enabled = false }], 1)!.Contains(hisIndex["iv_ochinko_a"]),
            "penetration wiring: a giving layer's shaft counts as animated for the layers after it");
        var follow = Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL] });
        check(RaceCopies.MovedBones([], [giving], []).SequenceEqual(MotionPenetrations.ShaftBones) &&
              RaceCopies.MovedBones(["j_kosi"], [receiving], []).SequenceEqual(["iv_inshin_l", "iv_inshin_r", "j_kosi"]) &&
              RaceCopies.MovedBones([], [follow], ["iv_ochinko_f"]).SequenceEqual([.. MotionPenetrations.ShaftBones.SkipLast(1), PinChains.FootL]) &&
              RaceCopies.MovedBones([], [giving with { Enabled = false }], []).IsEmpty,
            "penetration wiring: a race copy holds the shaft, the sides and the held feet");
        var herRig = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        // A body with feet and a shaft, as Holds needs.
        var legged = HipDragFixture.Body();
        var leggedKosi = MotionEvaluator.Index(legged)[PinChains.Hips];
        var leggedBones = legged.Bones.ToBuilder();
        foreach (var bone in MotionPenetrations.ShaftBones)
            leggedBones.Add(new SkeletonBone(bone, (short)(bone == "iv_ochinko_a" ? leggedKosi : leggedBones.Count - 1), 0, T(new Vector3(0, -.03f, .04f))));
        legged = legged with { Bones = leggedBones.ToImmutable() };
        var followKept = RaceCopies.KeptBones([follow], legged);
        check(RaceCopies.KeptBones([giving], his).SequenceEqual(MotionPenetrations.ShaftBones) &&
              RaceCopies.KeptBones([receiving, offset], herRig).SequenceEqual(["iv_inshin_l", "iv_inshin_r", "iv_omanko"]) &&
              RaceCopies.KeptBones([giving with { Enabled = false }, Layer(Receiving() with { Spread = 0 }), offset], his).IsEmpty &&
              RaceCopies.KeptBones([giving], herRig).IsEmpty,
            "race copy keeps solve: KeptBones_PenetrationBones: a copy takes the shaft, or the opening and its sides, from the edited file");
        check(MotionPenetrations.ShaftBones.All(followKept.Contains) && followKept.Contains(PinChains.Hips) &&
              followKept.Contains(PinChains.FootL) && followKept.SequenceEqual(MotionPenetrations.Moved(legged, follow).Select(b => legged.Bones[b].Name).Order(StringComparer.Ordinal)),
            "race copy keeps solve: KeptBones_FollowHips: with Follow a copy also takes the hips and the held leg from the edited file");
        check(RaceCopies.UnkeptNote([]) == "" && RaceCopies.UnkeptNote(["c0801", "c0801", "c0901"]) is { Length: > 0 } note &&
              note.StartsWith(' ') && note.Contains(AnimationBones.RaceName("c0801")) && note.Contains(AnimationBones.RaceName("c0901")) &&
              note.Split(AnimationBones.RaceName("c0801")).Length == 2,
            "race copy keeps solve: UnkeptNote: the save's message names each race whose copy solved its penetration again, once; nothing for none");
        // The kept clip has its own grid: each copy sample takes it at the same frame, the samples around blended.
        var shaftTop = hisIndex["iv_ochinko_a"];
        var bent = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .6f);
        var solved = new MotionClip(his, 2 / 30f, 2);
        solved.Set(0, shaftTop, MotionTransform.Identity);
        solved.Set(1, shaftTop, MotionTransform.Identity with { Rotation = bent, Scale = new Vector3(.5f) });
        var copyClip = new MotionClip(his, 2 / 30f, 3);
        for (var f = 0; f < 3; f++)
            for (var b = 0; b < his.Bones.Length; b++)
                copyClip.Set(f, b, MotionTransform.Identity with { Position = new Vector3(b, f, 1) });
        var untouched = copyClip.Get(1, 0);
        RaceCopies.Keep(copyClip, new KeptMotion(solved, ["iv_ochinko_a", "not_on_this_body"]));
        var half = MotionEvaluator.Lerp(MotionTransform.Identity, MotionTransform.Identity with { Rotation = bent, Scale = new Vector3(.5f) }, .5f);
        check(copyClip.Get(0, shaftTop) == MotionTransform.Identity &&
              Math.Abs(Quaternion.Dot(copyClip.Get(1, shaftTop).Rotation, half.Rotation)) > .99999f && Vector3.Distance(copyClip.Get(1, shaftTop).Scale, half.Scale) < 1e-5f &&
              Math.Abs(Quaternion.Dot(copyClip.Get(2, shaftTop).Rotation, bent)) > .99999f && copyClip.Get(1, 0) == untouched,
            "race copy keeps solve: Keep_SamplesAtFrame: kept bones take the edited result at each sample's frame, other bones stay");
        var herSkeleton = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        check(RaceCopies.LayersFor([giving], herSkeleton).IsEmpty && RaceCopies.LayersFor([giving], his).Single().Penetration == giving.Penetration &&
              RaceCopies.LayersFor([receiving], his).IsEmpty && RaceCopies.LayersFor([receiving], herSkeleton).Single().Penetration == receiving.Penetration,
            "penetration wiring: a race copy drops a layer whose bones its skeleton lacks");
        var toYou = Layer(Receiving() with { Partner = null });
        check(LayerShare.PointsAt(giving, new WorkspaceKey(Partner)) && !LayerShare.PointsAt(giving, WorkspaceKey.Self) &&
              LayerShare.PointsAt(toYou, WorkspaceKey.Self) && !LayerShare.PointsAt(toYou, new WorkspaceKey(Partner)),
            "penetration wiring: a layer points at its partner's workspace, so it isn't copied or synced there");

        // A save remembers the layer's track as a link's.
        var track = Still();
        var set = Set(("m1", track));
        var prints = MotionLinks.Prints([giving], set);
        check(prints.Count == 1 && prints["m1"] == track.Print && MotionLinks.Unsaved([giving], set, MotionLinks.NoPrints) && !MotionLinks.Unsaved([giving], set, prints),
            "penetration wiring: a save keeps the layer's print, and one saved without it is unsaved");
    }

    /// <summary>The edits: added from its own menu only, one per role, partner and target, kept valid.</summary>
    private static void Edits(Action<bool, string> check)
    {
        var doc = new TimelineDocument(30, 30, null, [], 1);
        var added = MotionEdits.AddPenetration(doc, Giving(), "Penetration: Partner One", out var key);
        check(key == "m1" && MotionEdits.Find(added, key) is
              {
                  Kind: MotionLayerKind.Penetration, Name: "Penetration: Partner One", Start: 0, Amount: 1, Components: PoseComponents.None,
                  Penetration: { Role: PenetrationRole.Giving, Holds.IsEmpty: true },
              } layer && layer.End == Math.Max(TimelineDocument.MinLength, doc.Length),
            "penetration: AddPenetration adds a named layer over the whole clip at full amount");
        check(ReferenceEquals(MotionEdits.AddPenetration(added, Giving() with { Mode = PenetrationMode.Follow, Spread = .02f }, "Penetration: Partner One", out var twice), added) &&
              twice == "",
            "penetration: AddPenetration refuses a second layer of the same role, partner and target");
        check(MotionEdits.AddPenetration(added, Receiving(), "Penetration: Partner One", out var other).Motion.Length == 2 && other == "m2" &&
              MotionEdits.AddPenetration(added, Giving() with { Target = PenetrationTarget.Anus }, "x", out _).Motion.Length == 2 &&
              MotionEdits.AddPenetration(added, Giving() with { Partner = null }, "x", out _).Motion.Length == 2,
            "penetration: AddPenetration adds another role, target or partner");
        var follow = MotionEdits.AddPenetration(doc, Giving() with { Mode = PenetrationMode.Follow }, "x", out var followKey);
        check(MotionEdits.Find(follow, followKey)?.Penetration?.Holds.SequenceEqual([PinChains.FootL, PinChains.FootR]) == true,
            "penetration: AddPenetration gives a follow both feet");
        var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 1, 150);
        var full = doc with { Motion = [.. Enumerable.Range(0, MotionEvaluator.MaxLayers).Select(i => Layer(Receiving() with { Partner = Guid.NewGuid() }, "m" + i))] };
        check(ReferenceEquals(MotionEdits.AddPenetration(face, Giving(), "x", out var faceKey), face) && faceKey == "" &&
              ReferenceEquals(MotionEdits.AddPenetration(full, Giving(), "x", out var fullKey), full) && fullKey == "",
            "penetration: AddPenetration refuses on a face and past the most layers");
        check(ReferenceEquals(MotionEdits.Add(doc, MotionLayerKind.Penetration, 0, 30, out var plainKey, out var refused), doc) && plainKey == "" &&
              refused == "Add this layer from the Penetration layer menu.",
            "penetration: Add refuses the kind, which needs its partner");

        MotionPenetration? Changed(MotionPenetration penetration) => MotionEdits.Find(MotionEdits.SetPenetration(added, key, penetration), key)?.Penetration;
        check(ReferenceEquals(MotionEdits.SetPenetration(added, key, Giving()), added) && ReferenceEquals(MotionEdits.SetPenetration(added, "m9", Receiving()), added),
            "penetration: SetPenetration leaves an equal record, or a missing layer, as it was");
        check(Changed(Receiving() with { Spread = 1 })?.Spread == MotionPenetrations.MaxSpread && Changed(Receiving() with { Spread = -1 })?.Spread == 0 &&
              Changed(Receiving() with { Spread = float.NaN })?.Spread == MotionPenetrations.DefaultSpread,
            "penetration: SetPenetration keeps the spread in range");
        check(Changed(Giving() with { Holds = [PinChains.FootL] })?.Holds.IsEmpty == true &&
              Changed(Receiving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL] })?.Holds.IsEmpty == true &&
              Changed(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootR] })?.Holds.SequenceEqual([PinChains.FootR]) == true,
            "penetration: SetPenetration keeps holds only on a giving follow");
        var offsetDoc = MotionEdits.Add(doc, MotionLayerKind.Offset, 0, 30, out var offsetKey, out _);
        check(ReferenceEquals(MotionEdits.SetPenetration(offsetDoc, offsetKey, Giving()), offsetDoc), "penetration: SetPenetration leaves another kind alone");
        check(ReferenceEquals(MotionEdits.SetKey(added, key, 5, "iv_ochinko_a", T(Vector3.UnitX)), added) &&
              ReferenceEquals(MotionEdits.SetBones(added, key, ["iv_ochinko_a"]), added),
            "penetration: a layer takes no keys and no bones");
        var held = Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL] });
        check(MotionEdits.Same(held, Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [.. new[] { PinChains.FootL }] })) &&
              !MotionEdits.Same(held, Layer(Giving() with { Mode = PenetrationMode.Follow })) && !MotionEdits.Same(Layer(Giving()), Layer(Giving() with { Spread = .02f })) &&
              !MotionEdits.Same(Layer(Giving()), Layer(null)) && !MotionEdits.Same(Layer(Giving()), Layer(Receiving())),
            "penetration: Same compares records by their fields and holds");
    }

    /// <summary>The bones each role needs and moves.</summary>
    private static void Bones(Action<bool, string> check, Action<Action, string> reject)
    {
        check(MotionPenetrations.ShaftBones.SequenceEqual(["iv_ochinko_a", "iv_ochinko_b", "iv_ochinko_c", "iv_ochinko_d", "iv_ochinko_e", "iv_ochinko_f"]) &&
              MotionPenetrations.Opening(PenetrationTarget.Vagina) == "iv_omanko" && MotionPenetrations.Opening(PenetrationTarget.Anus) == "iv_koumon" &&
              MotionPenetrations.Sides(PenetrationTarget.Vagina) == ("iv_inshin_l", "iv_inshin_r") &&
              MotionPenetrations.Sides(PenetrationTarget.Anus) == ("iv_koumon_l", "iv_koumon_r"),
            "penetration: the shaft, openings and sides are the IVCS bones");

        var shafted = Skeleton(Line(MotionPenetrations.ShaftBones));
        var index = MotionEvaluator.Index(shafted);
        var shaft = MotionPenetrations.Shaft(shafted, index);
        check(shaft.Length == 6 && shaft.Select(b => shafted.Bones[b].Name).SequenceEqual(MotionPenetrations.ShaftBones),
            "penetration: Shaft finds the six shaft bones in a line");
        var short3 = Skeleton(Line(MotionPenetrations.ShaftBones.Where(bone => bone != "iv_ochinko_d")));
        check(MotionPenetrations.Shaft(short3, MotionEvaluator.Index(short3)).Length == 3, "penetration: Shaft stops at a missing bone");
        var branched = Skeleton([.. Line(MotionPenetrations.ShaftBones.Take(3)), ("iv_ochinko_d", "j_kosi"), ("iv_ochinko_e", "iv_ochinko_d")]);
        check(MotionPenetrations.Shaft(branched, MotionEvaluator.Index(branched)).Length == 3, "penetration: Shaft stops at a bone that isn't the child of the one before");
        var bare = Skeleton(Line([]));
        check(MotionPenetrations.Shaft(bare, MotionEvaluator.Index(bare)).IsEmpty, "penetration: Shaft is empty without iv_ochinko_a");

        var vagina = Skeleton([.. Line([]), ("iv_omanko", "j_kosi"), ("iv_inshin_l", "iv_omanko"), ("iv_inshin_r", "iv_omanko")]);
        var anus = Skeleton([.. Line([]), ("iv_koumon", "j_kosi"), ("iv_koumon_l", "iv_koumon"), ("iv_koumon_r", "iv_koumon")]);
        check(MotionPenetrations.Has(shafted, PenetrationRole.Giving, PenetrationTarget.Vagina) && MotionPenetrations.Has(shafted, PenetrationRole.Giving, PenetrationTarget.Anus) &&
              !MotionPenetrations.Has(bare, PenetrationRole.Giving, PenetrationTarget.Vagina) && !MotionPenetrations.Has(shafted, PenetrationRole.Receiving, PenetrationTarget.Vagina) &&
              MotionPenetrations.Has(vagina, PenetrationRole.Receiving, PenetrationTarget.Vagina) && !MotionPenetrations.Has(vagina, PenetrationRole.Receiving, PenetrationTarget.Anus) &&
              MotionPenetrations.Has(anus, PenetrationRole.Receiving, PenetrationTarget.Anus) && !MotionPenetrations.Has(anus, PenetrationRole.Giving, PenetrationTarget.Anus),
            "penetration: Has asks the shaft's top for giving, the opening and both sides for receiving");

        bool Throws(SkeletonDescription skeleton, MotionLayer layer, string bone)
        {
            try
            {
                MotionPenetrations.Check(skeleton, MotionEvaluator.Index(skeleton), layer);
                return false;
            }
            catch (InvalidDataException error)
            {
                return error.Message == MotionEvaluator.Missing(bone).Message;
            }
        }
        MotionPenetrations.Check(shafted, index, Layer(Giving()));
        MotionPenetrations.Check(vagina, MotionEvaluator.Index(vagina), Layer(Receiving()));
        MotionPenetrations.Check(anus, MotionEvaluator.Index(anus), Layer(Receiving() with { Target = PenetrationTarget.Anus }));
        var leftOnly = Skeleton([.. Line([]), ("iv_omanko", "j_kosi"), ("iv_inshin_l", "iv_omanko")]);
        var openingOnly = Skeleton([.. Line([]), ("iv_omanko", "j_kosi")]);
        check(Throws(bare, Layer(Giving()), "iv_ochinko_a") && Throws(shafted, Layer(Receiving()), "iv_omanko") &&
              Throws(openingOnly, Layer(Receiving()), "iv_inshin_l") && Throws(leftOnly, Layer(Receiving()), "iv_inshin_r") &&
              Throws(vagina, Layer(Receiving() with { Target = PenetrationTarget.Anus }), "iv_koumon"),
            "penetration: Check names each bone a role lacks");
        reject(() => MotionEvaluator.CheckBones([Layer(Giving())], bare), "penetration: CheckBones refuses a giving layer without a shaft");
        MotionEvaluator.CheckBones([Layer(Giving()), Layer(Receiving(), "m2")], Skeleton([.. Line(MotionPenetrations.ShaftBones),
            ("iv_omanko", "j_kosi"), ("iv_inshin_l", "iv_omanko"), ("iv_inshin_r", "iv_omanko")]));

        // Holds as a hips link's: on a body with feet and a shaft.
        var body = HipDragFixture.Body();
        var kosi = MotionEvaluator.Index(body)[PinChains.Hips];
        var built = body.Bones.ToBuilder();
        foreach (var bone in MotionPenetrations.ShaftBones)
            built.Add(new SkeletonBone(bone, (short)(bone == "iv_ochinko_a" ? kosi : built.Count - 1), 0, T(new Vector3(0, -.03f, .04f))));
        var full = body with { Bones = built.ToImmutable() };
        var fullIndex = MotionEvaluator.Index(full);
        var follow = Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL, PinChains.FootR] });
        MotionPenetrations.Check(full, fullIndex, follow);
        check(Throws(shafted, follow, PinChains.FootL), "penetration: Check names a held foot the skeleton lacks");
        reject(() => MotionPenetrations.Check(full, fullIndex, Layer(Giving() with { Mode = PenetrationMode.Follow, Holds = [PinChains.Hips] })),
            "penetration: Check refuses a hold that doesn't hang below the hips");

        // What each role moves.
        check(MotionPenetrations.Moved(shafted, Layer(Giving())).SequenceEqual(shaft), "penetration: a giving layer moves the shaft");
        var vaginaIndex = MotionEvaluator.Index(vagina);
        check(MotionPenetrations.Moved(vagina, Layer(Receiving())).SequenceEqual(
                new[] { vaginaIndex["iv_omanko"], vaginaIndex["iv_inshin_l"], vaginaIndex["iv_inshin_r"] }.Order()),
            "penetration: a receiving layer moves the opening and its two sides");
        var hipsLink = new MotionLayer("m1", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Link: new MotionLink(PinChains.Hips, Partner, PinChains.Hips, Clip, 1, Holds: [PinChains.FootL, PinChains.FootR]));
        var expected = new SortedSet<int>(MotionLinks.Moved(full, hipsLink));
        expected.UnionWith(MotionPenetrations.Shaft(full, fullIndex));
        check(MotionPenetrations.Moved(full, follow).SequenceEqual(expected) && MotionPenetrations.Moved(full, follow).Contains(kosi),
            "penetration: a giving follow moves the shaft and what a hips link holding the same feet moves");
        check(MotionPenetrations.Moved(shafted, hipsLink with { Link = null }).IsEmpty, "penetration: Moved gives nothing for other kinds");
    }

    /// <summary>The partner's side: its layer pointing back at this workspace, and the links each role's track is built as.</summary>
    private static void Partners(Action<bool, string> check, Action<Action, string> reject)
    {
        var mine = Giving();
        var giving = Giving() with { Partner = null };
        // The partner's layers, pointing at this workspace (You).
        ImmutableArray<MotionLayer> partnerLayers =
        [
            new MotionLayer("m0", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear),
            Layer(giving, "m1") with { Enabled = false },
            Layer(giving with { Target = PenetrationTarget.Anus }, "m2"),
            Layer(giving, "m3"),
            Layer(Receiving() with { Partner = null }, "m4"),
        ];
        check(MotionPenetrations.Giving(partnerLayers, null, PenetrationTarget.Vagina, Clip, 1)?.Key == "m3" &&
              MotionPenetrations.Giving(partnerLayers, null, PenetrationTarget.Anus, Clip, 1)?.Key == "m2" &&
              MotionPenetrations.Giving(partnerLayers, Guid.NewGuid(), PenetrationTarget.Vagina, Clip, 1) == null,
            "penetration: Giving finds the partner's first giving layer that may change, at this workspace and target");
        check(MotionPenetrations.Giving(partnerLayers, null, PenetrationTarget.Vagina, "chara/self.pap", 1) == null &&
              MotionPenetrations.Giving(partnerLayers, null, PenetrationTarget.Vagina, Clip, 2) == null &&
              MotionPenetrations.Giving(partnerLayers, null, PenetrationTarget.Vagina, Clip.ToUpperInvariant(), 1)?.Key == "m3",
            "penetration: Giving finds only a layer for this clip and binding, the path in any case");
        check(MotionPenetrations.Counterpart(partnerLayers, Receiving(), null)?.Key == "m1" && MotionPenetrations.Counterpart(partnerLayers, mine, null)?.Key == "m4" &&
              MotionPenetrations.Counterpart(partnerLayers, Receiving() with { Target = PenetrationTarget.Anus }, null)?.Key == "m2" &&
              MotionPenetrations.Counterpart(partnerLayers, mine with { Target = PenetrationTarget.Anus }, null) == null &&
              MotionPenetrations.Counterpart(partnerLayers, mine, Partner) == null,
            "penetration: Counterpart finds the partner's other role at this workspace and target, on or off");
        var back = MotionPenetrations.Back(mine with { Mode = PenetrationMode.Follow, Holds = [PinChains.FootL], Spread = .03f }, null, "chara/self.pap", 2);
        check(back is { Role: PenetrationRole.Receiving, Target: PenetrationTarget.Vagina, Partner: null, PartnerClip: "chara/self.pap", PartnerBinding: 2,
                  Mode: PenetrationMode.AngleOnly, Holds.IsEmpty: true } && back.Spread == MotionPenetrations.DefaultSpread &&
              MotionPenetrations.Back(Receiving() with { Target = PenetrationTarget.Anus }, Partner, Clip, 0) is { Role: PenetrationRole.Giving, Target: PenetrationTarget.Anus } other &&
              other.Partner == Partner,
            "penetration: Back gives the other role for the partner's clip, pointing here, with defaults");
        MotionEvaluator.Validate(Layer(back));

        ImmutableArray<MotionLayer> motion = [Layer(mine) with { Enabled = false }];
        check(MotionPenetrations.Has(motion, mine with { Mode = PenetrationMode.Follow, PartnerClip = "chara/other.pap", Spread = .02f }) &&
              !MotionPenetrations.Has(motion, Receiving()) && !MotionPenetrations.Has(motion, mine with { Partner = null }) &&
              !MotionPenetrations.Has(motion, mine with { Target = PenetrationTarget.Anus }) && !MotionPenetrations.Has([], mine),
            "penetration: Has finds a layer of the same role, partner and target, on or off, whatever its settings");

        var aimed = MotionPenetrations.AsLink(Layer(mine));
        var opened = MotionPenetrations.AsLink(Layer(Receiving() with { Target = PenetrationTarget.Anus }));
        check(aimed is { Bone: "iv_ochinko_a", PartnerBone: "iv_omanko", PartnerClip: Clip, PartnerBinding: 1 } && aimed.Partner == Partner &&
              opened is { Bone: "iv_koumon", PartnerBone: "iv_ochinko_a" } && opened.Partner == Partner,
            "penetration: a giving track follows the partner's opening, a receiving one the partner's shaft top");
        reject(() => MotionPenetrations.AsLink(Layer(null)), "penetration: AsLink refuses a layer without a record");
    }

    private static void Views(Action<bool, string> check)
    {
        check(MotionEdits.KindName(MotionLayerKind.Penetration) == "Penetration" &&
              TimelineWindowViews.LayerKindHint(MotionLayerKind.Penetration) is { Length: > 0 } hint && hint != TimelineWindowViews.LayerKindHint(MotionLayerKind.Pose),
            "penetration: the kind is named Penetration and says what it does");
        check(Enum.GetValues<MotionLayerKind>().Where(kind => kind != MotionLayerKind.Penetration).All(kind =>
                  TimelineUi.LayerIcon(kind) != TimelineUi.LayerIcon(MotionLayerKind.Penetration) &&
                  TimelineWindowViews.LayerColour(kind) != TimelineWindowViews.LayerColour(MotionLayerKind.Penetration)) &&
              TimelineUi.LayerIcons.Length == (int)Enum.GetValues<MotionLayerKind>().Max() + 1,
            "penetration: the kind has an icon and a colour no other kind uses");
        var kinds = TimelineWindowViews.LayerKinds;
        check(kinds.IndexOf(MotionLayerKind.Penetration) == kinds.IndexOf(MotionLayerKind.Link) + 1 && kinds.IndexOf(MotionLayerKind.Link) >= 0 &&
              !TimelineWindowViews.FaceLayerKinds.Contains(MotionLayerKind.Penetration) && !TimelineFace.Allows(MotionLayerKind.Penetration, null) &&
              LayerMenu.KindOf(LayerMenuItem.Penetration) == MotionLayerKind.Penetration,
            "penetration views: the layer menu offers the kind right after Link, and a face's doesn't");

        // The texts, for a partner and for You.
        static string? Names(Guid? id) => id == null ? "You" : id == Partner ? "Partner One" : null;
        var giving = Layer(Giving());
        var toYou = Layer(Receiving() with { Partner = null }, "m2");
        var opening = AnimationPresentation.BoneName("iv_omanko");
        check(TimelineWindowViews.PenetrationName("Partner One") == "Penetration: Partner One" && TimelineWindowViews.PenetrationName("You") == "Penetration: You",
            "penetration views: a new layer is named after its partner");
        string? State(LinkState? state, MotionLayer layer, string own = "You") => TimelineWindowViews.PenetrationStateText(state, layer, Names, own);
        string? AsLink(LinkState state, MotionLayer layer) => TimelineWindowViews.LinkStateText(state, MotionPenetrations.AsLink(layer), Names, "You");
        check(State(LinkState.On, giving) is { } aims && aims.Contains("Partner One") && aims.Contains(opening) &&
              State(LinkState.On, Layer(Receiving())) is { } opens && opens.Contains("Partner One") && opens != aims &&
              State(LinkState.On, toYou) is { } forYou && forYou.Contains("you") && !forYou.Contains("You"),
            "penetration views: an on layer says whose opening it follows, or whom it opens for");
        check(State(LinkState.NotOpen, giving) == AsLink(LinkState.NotOpen, giving) && State(LinkState.NotOpen, toYou) == AsLink(LinkState.NotOpen, toYou) &&
              State(LinkState.NoBone, giving) == AsLink(LinkState.NoBone, giving) && State(LinkState.NoBone, giving)!.Contains("iv_omanko") &&
              State(LinkState.NoBone, toYou) == AsLink(LinkState.NoBone, toYou) && State(LinkState.NoBone, toYou)!.Contains("iv_ochinko_a") &&
              State(LinkState.On, Layer(Giving() with { Partner = Guid.NewGuid() })) == AsLink(LinkState.On, Layer(Giving() with { Partner = Guid.NewGuid() })) &&
              State(null, giving) == null && State(LinkState.On, Layer(null)) == null,
            "penetration views: every other state says what a link's does, a partner that is gone too");
        var shaftPhysics = ImmutableHashSet.Create(StringComparer.Ordinal, "j_sk_f_a_l", "iv_ochinko_c");
        check(TimelineWindowViews.PenetrationPhysicsText(giving, shaftPhysics) is { Length: > 0 } &&
              TimelineWindowViews.PenetrationPhysicsText(giving, ImmutableHashSet.Create(StringComparer.Ordinal, "j_sk_f_a_l", "iv_kougan_l")) == null &&
              TimelineWindowViews.PenetrationPhysicsText(giving, null) == null && TimelineWindowViews.PenetrationPhysicsText(toYou, shaftPhysics) == null &&
              TimelineWindowViews.PenetrationPhysicsText(Layer(null), shaftPhysics) == null,
            "penetration views: a giving layer says when the game's physics moves the penis; not for other physics, unknown physics or a receiving layer");
        check(TimelineWindowViews.LayerContent(giving, Names) is { } content && content.Contains("Partner One") && content.Contains(opening) &&
              TimelineWindowViews.LayerContent(toYou, Names).Contains("you") && LayerPanel.Summary(giving, Names) == content &&
              LayerPanel.Summary(toYou, Names) == TimelineWindowViews.LayerContent(toYou, Names),
            "penetration views: the tooltip and the panel's line say whose opening it follows, or whom it opens for");

        // The save footer names a partner whose layer is off; baking the layers in ends it.
        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [giving] };
        IReadOnlyDictionary<string, LinkState> States(string key, LinkState state) => ImmutableDictionary<string, LinkState>.Empty.Add(key, state);
        check(TimelineWindowViews.LinkOffWarning(doc, States("m1", LinkState.NotOpen), Names) is { } off && off.Contains("Partner One") &&
              TimelineWindowViews.LinkOffWarning(doc with { Motion = [toYou] }, States("m2", LinkState.Despawned), Names) is { } offYou &&
              offYou.Contains("you", StringComparison.OrdinalIgnoreCase),
            "penetration views: the footer names the partner of a layer that is off");
        check(TimelineWindowViews.LinkOffWarning(doc, States("m1", LinkState.On), Names) == null &&
              TimelineWindowViews.LinkOffWarning(doc with { Motion = [giving with { Enabled = false }] }, States("m1", LinkState.NotOpen), Names) == null,
            "penetration views: the footer says nothing while the layer is on or off itself");
        check(TimelineWindowViews.LinkBakeNames(doc, Names, []).SequenceEqual(["Partner One"]) &&
              TimelineWindowViews.LinkBakeNames(doc with { Motion = [giving with { Enabled = false }] }, Names, []).Count == 0,
            "penetration views: baking the layers in names the partner, unless the layer is off itself");

        // The Bones window: the shaft, and the opening with its sides, are changed by it, never keyed; no bone rows, no path keys.
        var his = His();
        var her = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        var shaft = BonePosing.LayerBones(giving, his);
        var sides = BonePosing.LayerBones(toYou, her);
        check(shaft.Changed.SetEquals(MotionPenetrations.ShaftBones) && shaft.Pinned.Count == 0 &&
              sides.Changed.SetEquals(["iv_omanko", "iv_inshin_l", "iv_inshin_r"]) &&
              sides.Pinned.Count == 0 && BonePosing.LayerBones(giving, her).Changed.Count == 0,
            "penetration views: the Bones window marks the shaft, or the opening and its sides, as changed, nothing on a skeleton without them");
        check(BonePosing.StateOf("iv_ochinko_c", giving, 0, null, shaft) == BoneState.Changed && BonePosing.StateOf("iv_inshin_l", toYou, 0, null, sides) == BoneState.Changed &&
              BonePosing.StateOf("iv_omanko", toYou, 0, null, sides) == BoneState.Changed &&
              BonePosing.StateOf("iv_koumon", toYou, 0, null, sides) == BoneState.Animated && PoseEdits.Changes(giving, "iv_ochinko_a", shaft.Changed) &&
              !PoseEdits.Changes(giving, "iv_ochinko_a"),
            "penetration views: a shaft bone, a side bone and the opening show as changed by the layer, the other opening as the animation's");
        var bent = BonePosing.StateText(BoneState.Changed, giving);
        var parted = BonePosing.StateText(BoneState.Changed, toYou);
        var plain = BonePosing.StateText(BoneState.Changed, Offset("m3", "j_kosi", Vector3.Zero));
        check(bent.Length > 0 && parted.Length > 0 && bent != parted && bent != plain && parted != plain,
            "penetration views: a shaft bone and a side bone each say why the layer moves them");
        check(!TimelineLayout.Unfolds(giving) && MotionPaths.KeyFrames(giving, "iv_ochinko_a", 0).Count == 0 && MotionPaths.KeyFrames(toYou, "iv_inshin_l", 30).Count == 0,
            "penetration views: the layer has no bone rows and marks no path keys");

        // Bones left out of the save that the layer moves refuse it.
        var candidate = new SkeletonCandidate(new SkeletonSource(SkeletonSourceKind.Game, new AnimationResource("chara/a.pap", "a.pap", "hash")), his, 0, "");
        var clip = new AnimationClip("chara/a.pap", "loop", 0, 0, 1, "s.sklb",
            Resolution: new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate, TrackBones: [.. Enumerable.Range(0, his.Bones.Length).Select(b => (short)b)],
                Standards: [new StandardSkeleton(SkeletonStandard.Vanilla, his, "game")]));
        var leftOut = doc with { ExcludedBones = ["iv_ochinko_c"] };
        check(TimelineWindowViews.BonesProblem(leftOut, clip, his, null) is { } problem && problem.Contains(AnimationPresentation.BoneName("iv_ochinko_c")) &&
              TimelineWindowViews.BonesProblem(leftOut with { Motion = [giving with { Enabled = false }] }, clip, his, null) == null,
            "penetration views: a shaft bone left out of the save refuses to save");
    }

    /// <summary>Partner tracks several transforms wide, and the track of his shaft her receiving layer follows.</summary>
    private static void Tracks(Action<bool, string> check, Action<Action, string> reject)
    {
        ImmutableArray<MotionTransform> wideSamples =
            [.. Enumerable.Range(0, 9).Select(i => new MotionTransform(new Vector3(i * .1f, 1, 0), Q(Vector3.UnitY, i * 5), Vector3.One))];
        var wide = new LinkTrack(wideSamples, wideSamples, 2 / 30f, 3);
        var half = MotionEvaluator.Lerp(wideSamples[2], wideSamples[5], .5f);
        check(wide.Width == 3 && wide.Samples == 3 && Near(wide.At(.5f, 2).Before, half) && Near(wide.At(.5f, 2).After, half) &&
              Near(wide.At(2, 1).After, wideSamples[7]) && Near(wide.At(40, 2).After, wideSamples[8]),
            "penetration tracks: a wide track's part goes between its own transforms");
        check(wide.At(.5f) == wide.At(.5f, 0) && wide.At(1.25f) == wide.At(1.25f, 0) && Near(wide.At(1).After, wideSamples[3]),
            "penetration tracks: At(frame) is the first part");
        var third = new LinkTrack(wideSamples, [.. wideSamples.Select((t, i) => i == 2 ? t with { Position = t.Position + new Vector3(0, 1e-4f, 0) } : t)], 2 / 30f, 3);
        check(!wide.Carries && third.Carries && third.Print != wide.Print && new LinkTrack(wideSamples, wideSamples, 2 / 30f).Print != wide.Print,
            "penetration tracks: a sample's third transform counts for Print and Carries, and the width for Print");
        reject(() => _ = new LinkTrack([.. wideSamples.Take(8)], [.. wideSamples.Take(8)], 2 / 30f, 3),
            "penetration tracks: a length that isn't a multiple of the width is refused");
        reject(() => _ = new LinkTrack(wideSamples, wideSamples, 2 / 30f, 0), "penetration tracks: a width below 1 is refused");
        reject(() => _ = wide.At(1, 3), "penetration tracks: a part past the width is refused");
        // Saved journals hold the prints of one-wide tracks: they never change.
        var narrow = new LinkTrack([.. wideSamples.Take(3)], [.. wideSamples.Skip(3).Take(3)], 2 / 30f);
        check(narrow.Width == 1 && narrow.Samples == 3 && narrow.Print == "5dc399b598452833", $"penetration tracks: a one-wide track prints as it always has ({narrow.Print})");
        // The opening a shaft track may carry: none by default, printed only when there is one.
        check(narrow.Opening == -1 && wide.Opening == -1 && new LinkTrack(wideSamples, wideSamples, 2 / 30f, 3, -1).Print == wide.Print &&
              new LinkTrack(wideSamples, wideSamples, 2 / 30f, 3, 2) is { Opening: 2 } marked && marked.Print != wide.Print,
            "penetration tracks: a track marks no opening by default, and one that marks it prints differently");
        reject(() => _ = new LinkTrack(wideSamples, wideSamples, 2 / 30f, 3, 3), "penetration tracks: an opening past the width is refused");

        // His shaft through her opening, his size over hers 1 and 1.25: her opening's track reaches him at 1 / ratio, his shaft her at ratio.
        var his = HisClip();
        var spot = Model(his, 0)[HisShaft].Position + new Vector3(0, .03f, .09f);
        ImmutableArray<MotionLayer> herLayers = [Offset("m5", "j_kosi", new Vector3(0, 0, .005f)), Layer(Receiving() with { Partner = null }, "m6")];
        var giving = Layer(Giving());
        foreach (var ratio in new[] { 1f, 1.25f })
        {
            var her = HerClip(Her(spot * ratio, new Vector3(0, -.2f, 1)));
            var track = MotionPenetrations.ShaftTrack(his, [giving], her, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None);
            var edited = Applied(her, MotionLooks.PartnerOwn(herLayers));
            // Her opening as he aimed at it rides along last, in her space.
            var carried = track.Width == 8 && track.Opening == 7 && Enumerable.Range(0, track.Samples).All(i =>
                track.After[i * track.Width + track.Opening] is var aimedAt && Model(edited, i)[HerOpening] is var at &&
                Vector3.Distance(aimedAt.Position, at.Position) < 1e-5f && Math.Abs(Quaternion.Dot(aimedAt.Rotation, at.Rotation)) > 1 - 1e-6f);
            check(carried && new LinkTrack(track.Before, track.After, track.Duration, track.Width).Print != track.Print,
                $"penetration tracks: at ratio {ratio} his track carries her opening as he aimed at it, last, and prints it");
            var worst = 0f;
            var past = 0;
            var deep = true;
            for (var i = 0; i < track.Samples; i++)
            {
                var opening = Model(edited, i)[HerOpening];
                var inward = PenetrationSolver.Inward(opening);
                // His shaft's joints and tip: the seven parts before her opening.
                var points = Part(track.After, track.Width, i)[..7];
                worst = Math.Max(worst, Miss(points, opening.Position));
                if (Vector3.Dot(Part(track.Before, track.Width, i)[6] - opening.Position, inward) <= 0)
                    continue;
                past++;
                deep &= PenetrationSolver.Depth(points, opening.Position, inward) > 0;
            }
            check(track.Width == 8 && track.Samples == his.Samples && worst <= 1e-3f * ratio && past == track.Samples && deep,
                $"penetration tracks: at ratio {ratio} his giving layer takes his shaft through her opening ({worst * 1000:F3} mm off) and into it");
        }

        // Without a giving layer that may change, his own edits' shaft.
        var bend = Offset("m7", "iv_ochinko_b", Vector3.Zero, Q(Vector3.UnitX, 10));
        var own = Applied(his, [bend]);
        var still = HerClip(Her(spot, new Vector3(0, -.2f, 1)));
        foreach (var ratio in new[] { 1f, 1.25f })
            foreach (var (name, extra) in new (string, MotionLayer[])[]
                     {
                         ("no giving layer", []), ("a muted one", [giving with { Enabled = false }]),
                         ("one for the other target", [Layer(Giving() with { Target = PenetrationTarget.Anus })]),
                         ("one for another partner", [Layer(Giving() with { Partner = new Guid("9d4f2e61-7a3b-4c85-b1e0-5f6a8c2d3e47") })]),
                         ("one for another clip of hers", [Layer(Giving() with { PartnerClip = "chara/human/c0101/animation/a0001/bt_common/emote/pose02_loop.pap" })]),
                         ("one for another binding of her clip", [Layer(Giving() with { PartnerBinding = 2 })]),
                     })
            {
                var track = MotionPenetrations.ShaftTrack(his, [bend, .. extra], still, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None);
                check(track.Width == 7 && track.Opening == -1 && SameShaft(track.After, own, ratio) && SameShaft(track.Before, his, ratio),
                    $"penetration tracks: with {name}, at ratio {ratio}, the track is his own edits' shaft");
            }

        // Her Receiving layer, then an Offset moving her hips 3.5 cm sideways: his shaft goes through the moved opening, and her reading
        // of how deep it is goes by the opening he aimed at, so the sides part fully.
        var aside = Offset("m5", "j_kosi", new Vector3(.035f, 0, 0));
        var herAside = HerClip(Her(Model(his, 0)[HisShaft].Position + new Vector3(0, .03f, .09f), new Vector3(0, -.2f, 1)));
        ImmutableArray<MotionLayer> asideLayers = [Layer(Receiving() with { Partner = null }), aside];
        var asideTrack = MotionPenetrations.ShaftTrack(his, [giving], herAside, asideLayers, Partner, PenetrationTarget.Vagina, Clip, 1, 1, CancellationToken.None);
        var asideOpened = Applied(herAside, asideLayers, Set(("m1", asideTrack)));
        var asidePlain = Applied(herAside, [aside]);
        var asideWider = Enumerable.Range(0, herAside.Samples).Select(i =>
            Vector3.Distance(Model(asideOpened, i)[HerLeft].Position, Model(asideOpened, i)[HerRight].Position) -
            Vector3.Distance(Model(asidePlain, i)[HerLeft].Position, Model(asidePlain, i)[HerRight].Position)).ToArray();
        // How deep his shaft is in the opening he aimed at: at least the 2 cm that spread fully.
        var asideDepths = Enumerable.Range(0, asideTrack.Samples).Select(i =>
        {
            if (asideTrack.Opening < 0)
                return 0f;
            var into = asideTrack.After[i * asideTrack.Width + asideTrack.Opening];
            return PenetrationSolver.Depth(Part(asideTrack.After, asideTrack.Width, i)[..7], into.Position, PenetrationSolver.Inward(into));
        }).ToArray();
        check(asideDepths.All(d => d >= PenetrationSolver.OpenDepth) && asideWider.All(d => MathF.Abs(d - .03f) < 1e-4f),
            $"penetration tracks: a Receiving layer before an Offset moving her hips 3.5 cm aside still spreads fully for his shaft {asideDepths.Min() * 100:F2} to {asideDepths.Max() * 100:F2} cm in ({asideWider.Min() * 100:F4} to {asideWider.Max() * 100:F4} cm)");

        // Nothing that follows a partner reaches the track.
        var link = new MotionLayer("m8", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Link: new MotionLink("iv_ochinko_c", Partner, "iv_omanko", Clip, 1));
        var look = new MotionLayer("m9", MotionLayerKind.LookAt, "Look 1", 0, 30, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Bones: [MotionLooks.KeyBone], Look: new MotionLook("iv_omanko", 80, new MotionLookPartner(Partner, Clip, 1)));
        var receiving = Layer(Receiving(), "m10");
        var pins = new MotionLayer("m11", MotionLayerKind.Pin, "Pin 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Pins: [new MotionPin("iv_ochinko_f", RelativeTo: "iv_omanko", Planted: true, Partner: new MotionLookPartner(Partner, Clip, 1))]);
        string Printed(params MotionLayer[] layers) =>
            MotionPenetrations.ShaftTrack(his, [bend, .. layers, giving], still, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, 1, CancellationToken.None).Print;
        var alone = Printed();
        check(new[] { link, look, receiving, pins }.All(layer => Printed(layer) == alone) && Printed(link, look, receiving, pins) == alone,
            "penetration tracks: his links, looks at a partner, receiving layers and partner pins never reach his shaft's track");

        var missing = "";
        try { MotionPenetrations.ShaftTrack(still, [giving], still, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, 1, CancellationToken.None); }
        catch (InvalidDataException error) { missing = error.Message; }
        check(missing == MotionEvaluator.Missing(MotionPenetrations.ShaftBones[0]).Message, "penetration tracks: a skeleton without a shaft has no shaft track");
    }

    /// <summary>A giving layer over his clip and on one pose: the shaft goes through the opening its track carries.</summary>
    private static void Giving(Action<bool, string> check)
    {
        var clip = HisClip();
        var top = Model(clip, 0)[HisShaft].Position;
        // The opening 3 cm above the shaft's line, sliding from 6 to 12 cm along it over the clip, its canal along the shaft.
        var track = Openings(31, 1, i => top + new Vector3(0, .03f, .06f + .06f * i / 30));
        var layer = Layer(Giving()) with { Start = 5, End = 25, FadeIn = 5, FadeOut = 5 };
        var set = Set(("m1", track));
        var baked = Applied(clip, [layer], set);
        var misses = Enumerable.Range(10, 11).Select(i => Miss(ShaftPoints(baked, i), track.At(clip.Frame(i)).After.Position)).ToArray();
        check(misses.All(miss => miss < 1e-3f), $"penetration giving: the shaft passes through the opening from frame 10 to 20 (at most {misses.Max() * 1000:F3} mm off)");
        check(Enumerable.Range(0, 5).Concat(Enumerable.Range(26, 5)).All(i => Row(baked, i).SequenceEqual(Row(clip, i))),
            "penetration giving: where the layer has no weight every bone is as it was");
        check(All(clip, i => Enumerable.Range(0, HisShaft).All(b => baked.Get(i, b) == clip.Get(i, b))) &&
              Degrees(baked.Get(15, HisShaft).Rotation, clip.Get(15, HisShaft).Rotation) > 1,
            "penetration giving: only the shaft turns, the hips and the rest stay bit for bit");

        var fine = HisClip(61);
        var fineBaked = Applied(fine, [layer], set);
        check(Live(fine, fineBaked, [layer], set) && Degrees(fineBaked.Pose(12.5f)[HisShaft].Rotation, fine.Pose(12.5f)[HisShaft].Rotation) > 1,
            "penetration giving: one pose is what the bake has there");

        // A wide track left under the layer's key (a receiving layer's, before a role switch is caught up) moves nothing, Follow neither.
        ImmutableArray<MotionTransform> repeated = [.. track.After.SelectMany(t => Enumerable.Repeat(t, 7))];
        var stale = Set(("m1", new LinkTrack(repeated, repeated, track.Duration, 7)));
        var staleFollow = layer with { Penetration = layer.Penetration! with { Mode = PenetrationMode.Follow } };
        check(SameRows(Applied(clip, [layer], stale), clip) && SameRows(Applied(clip, [staleFollow], stale), clip) && Live(clip, clip, [layer], stale),
            "penetration giving: a track wider than one transform leaves the shaft and the hips as they were");

        // A partner clip half as long: its opening holds where it ended.
        var longer = HisClip(61, 2);
        var last = track.After[^1].Position;
        MotionClip? held = null;
        try { held = Applied(longer, [Layer(Giving()) with { End = 60 }], set); }
        catch (Exception) { }
        var late = held == null ? [float.MaxValue]
            : Enumerable.Range(0, longer.Samples).Where(i => longer.Frame(i) >= 30 - 1e-3f).Select(i => Miss(ShaftPoints(held, i), last)).ToArray();
        check(held != null && late.Length == 31 && late.All(miss => miss < 1e-3f),
            $"penetration giving: past a shorter partner's end the shaft aims at its last opening (at most {late.Max() * 1000:F3} mm off)");
    }

    /// <summary>A receiving layer over her clip and on one pose: the side bones part while his shaft is in.</summary>
    private static void Receiving(Action<bool, string> check)
    {
        var skeleton = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        var clip = HerClip(skeleton);
        // His shaft straight along her canal, its tip 2 cm short of the opening before frame 10 and 3 cm in from frame 10.
        var track = Entering(clip, HerOpening, i => i < 10 ? -.02f : .03f);
        var layer = Layer(Receiving());
        var set = Set(("m1", track));
        var baked = Applied(clip, [layer], set);
        float Apart(MotionClip c, int i)
        {
            var model = Model(c, i);
            return Vector3.Distance(model[HerLeft].Position, model[HerRight].Position);
        }
        var wider = Enumerable.Range(10, 21).Select(i => Apart(baked, i) - Apart(clip, i)).ToArray();
        check(wider.All(d => MathF.Abs(d - .03f) < 1e-5f),
            $"penetration receiving: from frame 10 the sides are 2 x 1.5 cm farther apart ({wider.Min() * 100:F4} to {wider.Max() * 100:F4} cm)");
        check(Enumerable.Range(0, 10).All(i => Row(baked, i).SequenceEqual(Row(clip, i))), "penetration receiving: the sides stay while the tip is outside");
        // The front opening goes back along the skin as the pose has it, 0.75 of each side's move.
        var backward = Enumerable.Range(10, 21).Select(i =>
        {
            var before = Model(clip, i);
            return Vector3.Distance(Model(baked, i)[HerOpening].Position - before[HerOpening].Position, PenetrationSolver.Backward(before[HerOpening]) * .01125f);
        }).ToArray();
        check(backward.All(d => d < 1e-5f),
            $"penetration receiving: from frame 10 the opening is 0.75 x 1.5 cm back along the skin (at most {backward.Max() * 1000:F4} mm off)");
        check(All(clip, i => Enumerable.Range(0, clip.Bones).Where(b => b is not (HerOpening or HerLeft or HerRight)).All(b => baked.Get(i, b) == clip.Get(i, b))),
            "penetration receiving: only the opening and its two sides move");
        ImmutableArray<MotionTransform> tips = [.. Enumerable.Range(0, track.Samples).Select(i => track.After[i * track.Width + track.Width - 1])];
        check(SameRows(Applied(clip, [layer], Set(("m1", new LinkTrack(tips, tips, track.Duration)))), clip),
            "penetration receiving: a track narrower than two transforms opens nothing");

        var fine = HerClip(skeleton, 61);
        var fineBaked = Applied(fine, [layer], set);
        check(Live(fine, fineBaked, [layer], set) &&
              Vector3.Distance(Model(fineBaked, 25)[HerLeft].Position, Model(fine, 25)[HerLeft].Position) > .01f,
            "penetration receiving: one pose is what the bake has there");
        var faded = layer with { Start = 5, End = 25, FadeIn = 5, FadeOut = 5 };
        var fadedBaked = Applied(fine, [faded], set);
        // Frame 22.5, sample 45, is halfway through the fade out.
        check(Live(fine, fadedBaked, [faded], set) && Vector3.Distance(Model(fadedBaked, 45)[HerLeft].Position, Model(fine, 45)[HerLeft].Position) is > 1e-3f and < .012f,
            "penetration receiving: one pose of a faded layer is what the bake has there");

        // The back opening's side bones lie on its axis, so they part along the body's left, here with her hips turned 90°.
        var turned = HerClip(skeleton, turn: Q(Vector3.UnitY, 90));
        var back = Entering(turned, HerBack, _ => .03f);
        var backed = Applied(turned, [Layer(Receiving() with { Target = PenetrationTarget.Anus })], Set(("m1", back)));
        var index = MotionEvaluator.Index(skeleton);
        var off = 0f;
        var parted = true;
        for (var i = 0; i < turned.Samples; i++)
        {
            var local = Row(turned, i);
            var model = Model(turned, i);
            var before = model[HerBackLeft].Position;
            Vector3[] points = [.. Enumerable.Range(0, back.Width).Select(k => back.At(turned.Frame(i), k).After.Position)];
            PenetrationSolver.Receive(skeleton, local, model, HerBack, HerBackLeft, HerBackRight, PenetrationSolver.Left(skeleton, index, model), points,
                MotionPenetrations.DefaultSpread, 1);
            var row = Row(backed, i);
            off = Math.Max(off, Enumerable.Range(0, row.Length).Max(b => Vector3.Distance(row[b].Position, local[b].Position)));
            parted &= MathF.Abs(Vector3.Distance(Model(backed, i)[HerBackLeft].Position, before) - .015f) < 1e-5f;
        }
        check(off < 1e-6f && parted, $"penetration receiving: side bones on the axis part along the body's left as it turns ({off:E1} m off the solver)");
        Closing(check, skeleton, Apart);
    }

    /// <summary>
    /// Once his shaft is out the opening eases shut over <see cref="MotionPenetrations.CloseTime"/> rather than snapping, never faster
    /// than its ease allows; on a loop it carries on from the loop's end into its start.
    /// </summary>
    private static void Closing(Action<bool, string> check, SkeletonDescription skeleton, Func<MotionClip, int, float> apart)
    {
        // Two samples a frame; his tip 3 cm in up to frame 9.5, then 2 cm short of the opening from frame 10.
        var clip = HerClip(skeleton, 61);
        var layer = Layer(Receiving());
        var baked = Applied(clip, [layer], Set(("m1", Entering(clip, HerOpening, i => i < 20 ? .03f : -.02f))));
        var wider = Enumerable.Range(0, clip.Samples).Select(i => apart(baked, i) - apart(clip, i)).ToArray();
        var shutAt = 9.5f + MotionPenetrations.CloseTime * TimelineDocument.Fps;
        // The ease's steepest is 1.5 times its mean: 3 cm over 15 frames, half a frame a sample.
        var steepest = .03f * 1.5f / (MotionPenetrations.CloseTime * TimelineDocument.Fps) * .5f;
        var steps = Enumerable.Range(20, clip.Samples - 20).Select(i => wider[i - 1] - wider[i]).ToArray();
        check(wider.Take(20).All(d => MathF.Abs(d - .03f) < 1e-5f) && wider[30] is > .005f and < .025f && steps.All(s => s >= -1e-6f && s <= steepest + 1e-5f) &&
              Enumerable.Range(0, clip.Samples).Where(i => clip.Frame(i) >= shutAt).All(i => MathF.Abs(wider[i]) < 1e-6f),
            $"penetration receiving: once he is out the opening eases shut by frame {shutAt}, at most {steepest * 1000:F2} mm a sample ({wider[30] * 100:F3} cm apart at frame 15, steepest {steps.Max() * 1000:F2} mm)");
        check(BonePosing.TakesWholeClip([layer], Set(("m1", Entering(clip, HerOpening, _ => .03f)))),
            "penetration receiving: the Bones window reads the bake, which has the opening easing shut");

        // On a loop his tip is in only from frame 26 on: the loop's start is the end's opening easing shut.
        var made = HerClip(skeleton, 61);
        var loop = new MotionClip(skeleton, made.Duration, made.Samples) { Loops = true };
        loop.CopyFrom(made);
        var entering = Entering(loop, HerOpening, i => i >= 52 ? .03f : -.02f);
        var looped = Applied(loop, [layer], Set(("m1", entering)));
        var once = Applied(made, [layer], Set(("m1", entering)));
        var start = apart(looped, 0) - apart(loop, 0);
        var early = apart(looped, 6) - apart(loop, 6);
        check(MathF.Abs(start - .03f) < 1e-5f && early is > .005f and < .03f && apart(once, 6) - apart(made, 6) is > -1e-6f and < 1e-6f,
            $"penetration receiving: on a loop the opening at the start eases shut from the end ({start * 100:F3} cm, then {early * 100:F3} cm at frame 3; shut on a clip that plays once)");
    }

    /// <summary>The session's partner tracks: his giving layer follows her opening, her receiving layer his shaft, and why one is off.</summary>
    private static void Planner(Action<bool, string> check)
    {
        var you = WorkspaceKey.Self;
        var partnerKey = new WorkspaceKey(Partner);
        // He is You at size 1.25, she the partner at 1: her opening, 1.25 times his spot in her space, is on his spot in his.
        var hisPlayed = HisClip();
        var spot = Model(hisPlayed, 0)[HisShaft].Position + new Vector3(0, .03f, .09f);
        var herPlayed = HerClip(Her(spot * 1.25f, new Vector3(0, -.2f, 1)));
        var giving = Layer(Giving());
        var receiving = Layer(Receiving() with { Partner = null });
        // Hers also links back to his shaft's top, with an Offset after it: a look's partner layers and a link's differ here.
        var herLink = new MotionLayer("m7", MotionLayerKind.Link, "Link 1", 0, 30, 0, 0, 1, PoseComponents.None, MotionInterpolation.Linear,
            Link: new MotionLink("iv_omanko", null, "iv_ochinko_a", Clip, 1));
        var herOffset = Offset("m8", "j_kosi", new Vector3(0, 0, .004f));
        var his = new TimelineDocument(30, 30, null, [], 1) { Motion = [giving] };
        var hers = new TimelineDocument(30, 30, null, [], 1) { Motion = [receiving, herLink, herOffset] };
        LinkView View(WorkspaceKey key, TimelineDocument doc, MotionClip played, float? size, string path = Clip) =>
            new(key, key.IsSelf ? "You" : "Partner One", path, 1, played, doc, false, size);
        var hisView = View(you, his, hisPlayed, 1.25f);
        var herView = View(partnerKey, hers, herPlayed, 1);

        // The plan: a giving layer's inputs as a look's, a receiving layer's with this side's own layers, played clip and opening.
        var (givingState, givingInputs) = PartnerLinks.Plan(you, giving, hisView, herView, true, true);
        check(givingState == LinkState.On && givingInputs is { Follow: LinkFollow.Giving, OwnPlayed: null, OwnMotion.IsDefault: true, Self: null } &&
              ReferenceEquals(givingInputs.PartnerDocument, hers) && givingInputs.Ratio == 1 / 1.25f && givingInputs.Link == MotionPenetrations.AsLink(giving),
            "penetration planner: a giving layer plans as a track of the partner's opening");
        var (receivingState, receivingInputs) = PartnerLinks.Plan(partnerKey, receiving, herView, hisView, true, true);
        check(receivingState == LinkState.On && receivingInputs is { Follow: LinkFollow.Receiving, Target: PenetrationTarget.Vagina, Self: { } self, OwnClip: Clip, OwnBinding: 1 } &&
              self == Partner && ReferenceEquals(receivingInputs.PartnerDocument, his) && ReferenceEquals(receivingInputs.OwnPlayed, herPlayed) &&
              receivingInputs.OwnMotion == hers.Motion && receivingInputs.Ratio == 1.25f,
            "penetration planner: a receiving layer plans with its own layers, its played clip, its clip and its opening");
        // Her Spread changed, her link and offset kept as they are.
        var spread = hers with { Motion = hers.Motion.SetItem(0, receiving with { Penetration = receiving.Penetration! with { Spread = .03f } }) };
        var nudged = hers with { Motion = [receiving, Offset("m2", "j_kosi", new Vector3(0, 0, .005f))] };
        LinkInputs? Planned(LinkView view, MotionLayer? layer = null) => PartnerLinks.Plan(partnerKey, layer ?? receiving, view, hisView, true, true).Inputs;
        check(Planned(herView with { Document = spread }) is { } same && same.Equals(receivingInputs) && same.GetHashCode() == receivingInputs!.GetHashCode() &&
              !receivingInputs.Equals(Planned(herView with { Document = nudged })) && !receivingInputs.Equals(Planned(herView with { Played = herPlayed.Clone() })) &&
              !receivingInputs.Equals(Planned(herView, Layer(Receiving() with { Partner = null, Target = PenetrationTarget.Anus }))) &&
              !receivingInputs.Equals(Planned(herView with { GamePath = "chara/human/c0101/animation/a0001/bt_common/emote/pose02_loop.pap" })) &&
              !receivingInputs.Equals(Planned(herView with { Binding = 2 })) &&
              !receivingInputs.Equals(givingInputs) && givingInputs!.Equals(givingInputs with { }),
            "penetration planner: her own penetration layers don't count for her inputs; her other layers, played clip, clip and opening do");

        var warned = new List<string>();
        using var links = new PartnerLinks((_, message) => warned.Add(message), () => 0);
        var hisSession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        var herSession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        LinkTarget Target(WorkspaceKey key, TimelineDocument doc, MotionClip played, float size, TimelineSession session, string path) =>
            new(key, new LinkCandidate(key, key.IsSelf ? "You" : "Partner One", path, 1, doc, false, null), () => View(key, doc, played, size, path), session);
        LinkTarget[] Targets(TimelineDocument theirs, MotionClip? theirPlayed = null, string theirPath = Clip, TimelineDocument? mine = null) =>
            [Target(you, mine ?? his, hisPlayed, 1.25f, hisSession, Clip), Target(partnerKey, theirs, theirPlayed ?? herPlayed, 1, herSession, theirPath)];
        void Settle(LinkTarget[] targets, bool gposing = true)
        {
            links.UpdateViews(targets, gposing, _ => true);
            for (var until = Environment.TickCount64 + 10_000; (hisSession.LinksBuilding || herSession.LinksBuilding) && Environment.TickCount64 < until;)
            {
                Thread.Sleep(5);
                links.UpdateViews(targets, gposing, _ => true);
            }
        }

        Settle(Targets(hers));
        var opening = MotionLinks.Track(herPlayed, MotionLooks.PartnerOwn(hers.Motion), "iv_omanko", 1 / 1.25f, default);
        var linked = MotionLinks.Track(herPlayed, MotionLinks.Own(hers.Motion, MotionLinks.LinkBack(hers.Motion, MotionPenetrations.AsLink(giving), null)), "iv_omanko",
            1 / 1.25f, default);
        var aimed = hisSession.Links.For("m1");
        check(hisSession.LinkStates.GetValueOrDefault("m1") == LinkState.On && aimed != null && aimed.Width == 1 && aimed.Print == opening.Print &&
              linked.Print != opening.Print,
            "penetration planner: his giving layer gets the track of her opening, as her shaft track runs it");
        var shaft = MotionPenetrations.ShaftTrack(hisPlayed, his.Motion, herPlayed, hers.Motion, Partner, PenetrationTarget.Vagina, Clip, 1, 1.25f, default);
        var opened = herSession.Links.For("m1");
        check(herSession.LinkStates.GetValueOrDefault("m1") == LinkState.On && opened is { Width: 8, Opening: 7 } && opened.Print == shaft.Print && warned.Count == 0,
            "penetration planner: her receiving layer gets the track of his shaft after his giving layer, with the opening he aimed at last");

        // Her Spread drag builds nothing on her side; his track rebuilds from her new document to the same content.
        links.UpdateViews(Targets(spread), true, _ => true);
        check(!herSession.LinksBuilding && ReferenceEquals(herSession.Links.For("m1"), opened) && herSession.LinkStates.GetValueOrDefault("m1") == LinkState.On,
            "penetration planner: a new spread on her receiving layer builds nothing for it");
        Settle(Targets(spread));
        check(ReferenceEquals(hisSession.Links.For("m1"), aimed) && ReferenceEquals(herSession.Links.For("m1"), opened),
            "penetration planner: his rebuild to the same opening keeps his track");
        var nudgedSpread = spread with { Motion = [.. spread.Motion, nudged.Motion[1]] };
        links.UpdateViews(Targets(nudgedSpread), true, _ => true);
        check(herSession.LinksBuilding, "penetration planner: another layer of hers builds her shaft track again");
        Settle(Targets(nudgedSpread));
        check(herSession.Links.For("m1") is { } moved && !ReferenceEquals(moved, opened) && moved.Print != opened!.Print &&
              moved.Print == MotionPenetrations.ShaftTrack(hisPlayed, his.Motion, herPlayed, nudgedSpread.Motion, Partner, PenetrationTarget.Vagina, Clip, 1, 1.25f, default).Print,
            "penetration planner: her moved opening gives a new shaft track");

        // Why a layer is off.
        Settle(Targets(new TimelineDocument(30, 30, null, [], 1), HisClip()));
        check(hisSession.LinkStates.GetValueOrDefault("m1") == LinkState.NoBone && hisSession.Links.For("m1") == null && warned.Count == 0,
            "penetration planner: a partner skeleton without the opening leaves the giving layer off, unlogged");
        Settle(Targets(hers, theirPath: "chara/human/c0101/animation/a0001/bt_common/emote/pose02_loop.pap"));
        check(hisSession.LinkStates.GetValueOrDefault("m1") == LinkState.OtherClip && hisSession.Links.For("m1") == null,
            "penetration planner: a partner on another clip leaves the giving layer off");
        Settle(Targets(hers), gposing: false);
        check(hisSession.LinkStates.GetValueOrDefault("m1") == LinkState.OutOfGPose && herSession.LinkStates.GetValueOrDefault("m1") == LinkState.OutOfGPose &&
              hisSession.Links.For("m1") == null && herSession.Links.For("m1") == null,
            "penetration planner: out of GPose both layers are off");

        // Her receiving layer off: her own skeleton without the opening, unlogged; his clip that can't be read (two layers share a key), logged.
        warned.Clear();
        Settle(Targets(hers, HisClip()));
        check(herSession.LinkStates.GetValueOrDefault("m1") == LinkState.NoBone && herSession.Links.For("m1") == null && warned.Count == 0,
            "penetration planner: her skeleton without the opening leaves her receiving layer off for the bone, unlogged");
        var unreadable = his with { Motion = [Offset("m2", "j_kosi", Vector3.Zero), Offset("m2", "j_kosi", Vector3.Zero), giving] };
        // Her document without the link here, which would read his clip too.
        warned.Clear();
        Settle(Targets(nudged, mine: unreadable));
        check(herSession.LinkStates.GetValueOrDefault("m1") == LinkState.Unreadable && herSession.Links.For("m1") == null && warned.Count == 1,
            "penetration planner: his clip that can't be read leaves her receiving layer off, logged once");
    }

    private static MotionPenetration Giving() => new(PenetrationRole.Giving, PenetrationTarget.Vagina, Partner, Clip, 1);

    private static MotionPenetration Receiving() => new(PenetrationRole.Receiving, PenetrationTarget.Vagina, Partner, Clip, 1);

    private static MotionLayer Layer(MotionPenetration? penetration, string key = "m1", float amount = 1) =>
        new(key, MotionLayerKind.Penetration, "Penetration 1", 0, 30, 0, 0, amount, PoseComponents.None, MotionInterpolation.Linear, Penetration: penetration);

    /// <summary>The root, the body and the hips, then <paramref name="bones"/> each under the one before, the first under the hips.</summary>
    private static (string Name, string? Parent)[] Line(IEnumerable<string> bones)
    {
        var list = new List<(string, string?)> { ("n_root", null), (PinChains.Body, "n_root"), (PinChains.Hips, PinChains.Body) };
        foreach (var bone in bones)
            list.Add((bone, list[^1].Item1));
        return [.. list];
    }

    private static SkeletonDescription Skeleton((string Name, string? Parent)[] bones)
    {
        var at = new Dictionary<string, short>(StringComparer.Ordinal);
        var built = ImmutableArray.CreateBuilder<SkeletonBone>();
        foreach (var (name, parent) in bones)
        {
            at[name] = (short)built.Count;
            built.Add(new SkeletonBone(name, parent == null ? (short)-1 : at[parent], 0, T(new Vector3(0, .05f, 0))));
        }
        return new SkeletonDescription("penetration", "penetration-fingerprint", built.ToImmutable(), [], [], []);
    }

    private static MotionLinkSet Set(params (string Key, LinkTrack Track)[] tracks) =>
        new(ImmutableDictionary.CreateRange(StringComparer.Ordinal, tracks.Select(t => KeyValuePair.Create(t.Key, t.Track))));

    /// <summary>A one-sample partner track that doesn't move.</summary>
    private static LinkTrack Still()
    {
        ImmutableArray<MotionTransform> samples = [new MotionTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One)];
        return new LinkTrack(samples, samples, 1 / 30f);
    }

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    // His body: the hips 1 m up, a leg to either side, and a shaft of six bones 2.5 cm apart along +Z, its top 5 cm below and in front of the hips.
    private const int HisHips = 2, HisShaft = 5;

    private static SkeletonDescription His() => new("his", "his-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("n_hara", 0, 0, T(new Vector3(0, 1, 0))),
        new("j_kosi", 1, 0, T(Vector3.Zero)),
        new("j_asi_a_l", HisHips, 0, T(new Vector3(.1f, -.1f, 0))),
        new("j_asi_a_r", HisHips, 0, T(new Vector3(-.1f, -.1f, 0))),
        new("iv_ochinko_a", HisHips, 0, T(new Vector3(0, -.05f, .05f))),
        new("iv_ochinko_b", HisShaft, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_c", HisShaft + 1, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_d", HisShaft + 2, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_e", HisShaft + 3, 0, T(new Vector3(0, 0, .025f))),
        new("iv_ochinko_f", HisShaft + 4, 0, T(new Vector3(0, 0, .025f))),
    ], [], [], []);

    /// <summary>His body over <paramref name="duration"/> seconds in <paramref name="samples"/> samples, the hips tilting 3° either way.</summary>
    private static MotionClip HisClip(int samples = 31, float duration = 1)
    {
        var skeleton = His();
        var poses = Enumerable.Range(0, samples).Select(i =>
        {
            var pose = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
            pose[HisHips] = pose[HisHips] with { Rotation = Q(Vector3.UnitX, 3 * MathF.Sin(2 * MathF.PI * i / (samples - 1))) };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        return MotionClip.FromPoses(skeleton, duration, poses);
    }

    // Her body: the front opening at a spot in model space with its canal along a given way and a side bone 1 cm to either side of it
    // across the canal; the back one 10 cm behind it, its canal up and back, both its side bones on its own spot.
    private const int HerHips = 2, HerOpening = 5, HerLeft = 6, HerRight = 7, HerBack = 8, HerBackLeft = 9, HerBackRight = 10;

    private static SkeletonDescription Her(Vector3 opening, Vector3 canal)
    {
        var front = PinSolver.Between(-Vector3.UnitX, Vector3.Normalize(canal));
        var side = Vector3.Transform(new Vector3(.01f, 0, 0), Quaternion.Inverse(front));
        var below = new Vector3(0, -.1f, .05f);
        return new("her", "her-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", 0, 0, T(opening - below)),
            new("j_kosi", 1, 0, T(Vector3.Zero)),
            new("j_asi_a_l", HerHips, 0, T(new Vector3(.1f, -.1f, 0))),
            new("j_asi_a_r", HerHips, 0, T(new Vector3(-.1f, -.1f, 0))),
            new("iv_omanko", HerHips, 0, T(below, front)),
            new("iv_inshin_l", HerOpening, 0, T(side)),
            new("iv_inshin_r", HerOpening, 0, T(-side)),
            new("iv_koumon", HerHips, 0, T(below - new Vector3(0, 0, .1f), PinSolver.Between(-Vector3.UnitX, Vector3.Normalize(new Vector3(0, .6f, -.8f))))),
            new("iv_koumon_l", HerBack, 0, T(Vector3.Zero)),
            new("iv_koumon_r", HerBack, 0, T(Vector3.Zero)),
        ], [], [], []);
    }

    /// <summary><paramref name="skeleton"/> over a second, her hips swaying 1 cm forward and back (and turned by <paramref name="turn"/>).</summary>
    private static MotionClip HerClip(SkeletonDescription skeleton, int samples = 31, Quaternion? turn = null)
    {
        var poses = Enumerable.Range(0, samples).Select(i =>
        {
            var pose = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
            pose[HerHips] = pose[HerHips] with
            {
                Position = new Vector3(0, 0, .01f * MathF.Sin(2 * MathF.PI * i / (samples - 1))), Rotation = turn ?? Quaternion.Identity,
            };
            return pose.Select(value => value.ToBone()).ToArray();
        }).ToArray();
        return MotionClip.FromPoses(skeleton, 1, poses);
    }

    /// <summary>A track of an opening at <paramref name="at"/> per sample, its canal along +Z, the same before and after the partner's edits.</summary>
    private static LinkTrack Openings(int samples, float duration, Func<int, Vector3> at)
    {
        ImmutableArray<MotionTransform> openings =
            [.. Enumerable.Range(0, samples).Select(i => new MotionTransform(at(i), PinSolver.Between(-Vector3.UnitX, Vector3.UnitZ), Vector3.One))];
        return new LinkTrack(openings, openings, duration);
    }

    /// <summary>A shaft track of seven points straight along <paramref name="clip"/>'s canal at <paramref name="opening"/>, the tip <paramref name="depth"/> past it.</summary>
    private static LinkTrack Entering(MotionClip clip, int opening, Func<int, float> depth)
    {
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples * 7);
        for (var i = 0; i < clip.Samples; i++)
        {
            var at = Model(clip, i)[opening];
            var inward = PenetrationSolver.Inward(at);
            for (var k = 0; k < 7; k++)
                samples.Add(new MotionTransform(at.Position + inward * (depth(i) - .15f + .025f * k), Quaternion.Identity, Vector3.One));
        }
        var built = samples.MoveToImmutable();
        return new LinkTrack(built, built, clip.Duration, 7);
    }

    /// <summary>The shaft's joints and tip at a sample of <paramref name="clip"/>, in model space.</summary>
    private static Vector3[] ShaftPoints(MotionClip clip, int sample)
    {
        var local = Row(clip, sample);
        var shaft = MotionPenetrations.Shaft(clip.Skeleton, MotionEvaluator.Index(clip.Skeleton));
        var points = new Vector3[shaft.Length + 1];
        PenetrationSolver.Points(clip.Skeleton, local, MotionEvaluator.ModelSpace(clip.Skeleton, local), shaft.AsSpan(), points);
        return points;
    }

    /// <summary>The positions of a track's sample <paramref name="sample"/>, <paramref name="width"/> of them.</summary>
    private static Vector3[] Part(ImmutableArray<MotionTransform> samples, int width, int sample) =>
        [.. Enumerable.Range(0, width).Select(k => samples[sample * width + k].Position)];

    /// <summary>Whether a shaft track's samples are <paramref name="clip"/>'s shaft joints and tip times <paramref name="ratio"/>, each with its bone's turn, the tip the last bone's.</summary>
    private static bool SameShaft(ImmutableArray<MotionTransform> samples, MotionClip clip, float ratio)
    {
        var shaft = MotionPenetrations.Shaft(clip.Skeleton, MotionEvaluator.Index(clip.Skeleton));
        var width = shaft.Length + 1;
        return samples.Length == clip.Samples * width && All(clip, i =>
        {
            var model = Model(clip, i);
            var points = ShaftPoints(clip, i);
            return Enumerable.Range(0, width).All(k => Vector3.Distance(samples[i * width + k].Position, points[k] * ratio) < 1e-6f &&
                                                     Math.Abs(Quaternion.Dot(samples[i * width + k].Rotation, model[shaft[Math.Min(k, shaft.Length - 1)]].Rotation)) > 1 - 1e-6f);
        });
    }

    /// <summary>How far <paramref name="spot"/> is from the line through <paramref name="points"/>.</summary>
    private static float Miss(Vector3[] points, Vector3 spot)
    {
        var miss = float.MaxValue;
        for (var k = 0; k + 1 < points.Length; k++)
        {
            var line = points[k + 1] - points[k];
            var t = Math.Clamp(Vector3.Dot(spot - points[k], line) / line.LengthSquared(), 0, 1);
            miss = Math.Min(miss, Vector3.Distance(points[k] + line * t, spot));
        }
        return miss;
    }

    /// <summary>Whether one pose at frames 0, 7, 12.5, 22.5 and 30 is what the bake has there, within 1e-5 a component (rotations up to sign), with the clip's end as the bake has it.</summary>
    private static bool Live(MotionClip clip, MotionClip baked, ImmutableArray<MotionLayer> layers, MotionLinkSet links) =>
        new[] { 0, 7, 12.5f, 22.5f, 30 }.All(frame => Close(MotionEvaluator.ApplyAt(clip.Skeleton, clip.Pose(frame), layers, frame, end: clip.Frame(clip.Samples - 1), links: links),
            baked.Pose(frame)));

    private static bool Close(MotionTransform[] a, MotionTransform[] b) => a.Length == b.Length && a.Zip(b).All(pair =>
    {
        var (x, y) = pair;
        var turn = MotionEvaluator.Align(y.Rotation, x.Rotation);
        static bool Within(float d) => MathF.Abs(d) <= 1e-5f;
        return Within(x.Position.X - y.Position.X) && Within(x.Position.Y - y.Position.Y) && Within(x.Position.Z - y.Position.Z) &&
               Within(x.Rotation.X - turn.X) && Within(x.Rotation.Y - turn.Y) && Within(x.Rotation.Z - turn.Z) && Within(x.Rotation.W - turn.W) &&
               Within(x.Scale.X - y.Scale.X) && Within(x.Scale.Y - y.Scale.Y) && Within(x.Scale.Z - y.Scale.Z);
    });

    private static MotionLayer Offset(string key, string bone, Vector3 move, Quaternion? turn = null) =>
        new(key, MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, T(move, turn)))]);

    private static MotionClip Applied(MotionClip clip, ImmutableArray<MotionLayer> layers, MotionLinkSet? links = null)
    {
        var copy = clip.Clone();
        MotionEvaluator.Apply(copy, layers, links: links);
        return copy;
    }

    private static MotionTransform[] Row(MotionClip clip, int sample) => [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))];

    private static MotionTransform[] Model(MotionClip clip, int sample) => MotionEvaluator.ModelSpace(clip.Skeleton, Row(clip, sample));

    private static bool All(MotionClip clip, Func<int, bool> sample) => Enumerable.Range(0, clip.Samples).All(sample);

    private static bool SameRows(MotionClip a, MotionClip b) => a.Samples == b.Samples && All(a, i => Row(a, i).SequenceEqual(Row(b, i)));

    private static bool Near(MotionTransform a, MotionTransform b) =>
        Vector3.Distance(a.Position, b.Position) < 1e-5f && Math.Abs(Quaternion.Dot(Quaternion.Normalize(a.Rotation), Quaternion.Normalize(b.Rotation))) > 1 - 1e-6f &&
        Vector3.Distance(a.Scale, b.Scale) < 1e-5f;

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))))) * 180 / MathF.PI;

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);
}
