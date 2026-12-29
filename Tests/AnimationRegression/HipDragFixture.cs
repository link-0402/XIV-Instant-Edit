using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>The hip drag: the bones a drag holds, the solve that bends the body around the moved hips, and the keys it becomes.</summary>
internal static class HipDragFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Anchors(check);
        Solving(check);
        Keys(check, reject);
        Turning(check, reject);
        Views(check);
        ElbowKeys(check);
    }

    /// <summary>A hip turn: the hips turn about their joint with the back they carry, the held bones stay put, and the keys it becomes.</summary>
    private static void Turning(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        var index = MotionEvaluator.Index(body);
        var anchors = HipSolver.Anchors(body, HipSolver.Defaults);
        // Both elbows bent 80 degrees: the hands sit well within the arms' reach.
        var before = Rest();
        before[ForearmL] = before[ForearmL] with { Rotation = Q(Vector3.UnitY, -80) };
        before[ForearmR] = before[ForearmR] with { Rotation = Q(Vector3.UnitY, 80) };
        var beforeModel = MotionEvaluator.ModelSpace(body, before);
        var turn = Quaternion.Normalize(Q(Vector3.UnitY, 20) * Q(Vector3.UnitX, 10));
        bool Held(MotionTransform[] pose, int bone) =>
            Vector3.Distance(pose[bone].Position, beforeModel[bone].Position) < .001f && Degrees(pose[bone].Rotation, beforeModel[bone].Rotation) < .1f;
        bool Swung(MotionTransform[] pose, Quaternion by) =>
            Vector3.Distance(pose[SpineA].Position, beforeModel[Kosi].Position + Vector3.Transform(beforeModel[SpineA].Position - beforeModel[Kosi].Position, by)) < .001f &&
            Degrees(pose[SpineA].Rotation, by * beforeModel[SpineA].Rotation) < .1f;
        bool HipsTurned(MotionTransform[] pose, Quaternion by) =>
            Degrees(pose[Kosi].Rotation, by * beforeModel[Kosi].Rotation) < .1f && Vector3.Distance(pose[Kosi].Position, beforeModel[Kosi].Position) < .001f;
        (MotionTransform[] Local, MotionTransform[] Model) Solved(ImmutableArray<HipAnchor> held)
        {
            var (local, model) = (before.ToArray(), beforeModel.ToArray());
            HipSolver.Turn(body, local, model, Kosi, turn, held.AsSpan(), beforeModel);
            return (local, model);
        }

        var (tl, tm) = Solved(anchors);
        check(HipsTurned(tm, turn), "a hip turn turns the hips about their own joint");
        check(anchors.All(a => Held(tm, a.Bone)), "a hip turn holds both feet and both hands where they were");
        check(Swung(tm, turn), "a hip turn swings the back's base round the hips' joint and turns it as much");
        check(Degrees(tm[Chest].Rotation, turn * beforeModel[Chest].Rotation) < .01f, "hands within reach leave the back turning with the hips, unbent");
        check(MotionEvaluator.ModelSpace(body, tl).Zip(tm).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < 1e-5f &&
                  Degrees(pair.First.Rotation, pair.Second.Rotation) < .01f), "a hip turn keeps model space in step with the local pose");
        var (nl, nm) = Solved([]);
        check(Swung(nm, turn) && Degrees(nm[HandL].Rotation, turn * beforeModel[HandL].Rotation) < .01f && Degrees(nm[FootL].Rotation, turn * beforeModel[FootL].Rotation) < .01f &&
              Enumerable.Range(0, nl.Length).Where(b => b != Kosi && b != SpineA).All(b => nl[b] == before[b]),
            "with nothing held the whole body turns with the hips, and only the hips and the back's base change");

        TimelineDocument Doc(MotionLayer layer) => new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };
        MotionLayer Keyed(TimelineDocument doc) => MotionEdits.Find(doc, "m1")!;
        MotionTransform[] Landed(TimelineDocument doc) => MotionEvaluator.ApplyAt(body, before, [Keyed(doc)], 0);
        // As BoneFrames.Space gives it for an offset or pose layer: the parent's model rotation, times the bone's own for an offset.
        Func<string, Quaternion> Space(bool offset) => bone =>
        {
            var at = index[bone];
            var parent = body.Bones[at].Parent;
            var above = parent >= 0 ? beforeModel[parent].Rotation : Quaternion.Identity;
            return Quaternion.Normalize(offset ? above * before[at].Rotation : above);
        };
        TimelineDocument Turned(TimelineDocument doc, Quaternion by, ImmutableArray<HipAnchor> held, TurnIkState state)
        {
            var layer = Keyed(doc);
            var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
            return PoseEdits.TurnHips(doc, layer, 0, body, before, through, before, by, held.AsSpan(), MotionEvaluator.Weight(layer, 0), 0, state,
                Space(layer.Kind == MotionLayerKind.Offset));
        }

        var allowed = Names(HipSolver.Turned(anchors.AsSpan())).Append(PinChains.Hips).Append(HipSolver.BackBase).ToHashSet(StringComparer.Ordinal);
        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
            {
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight";
                var doc = Turned(Doc(BoneLayer(kind, amount)), turn, anchors, new TurnIkState());
                var landed = MotionEvaluator.ModelSpace(body, Landed(doc));
                var bones = Keyed(doc).Keys.Single().Bones;
                check(HipsTurned(landed, turn) && Swung(landed, turn), $"a hip turn in {name} turns the hips and swings the back's base with them");
                check(anchors.All(a => Held(landed, a.Bone)), $"a hip turn in {name} holds both feet and both hands where they were");
                check(bones.Keys.All(allowed.Contains) && bones.ContainsKey(PinChains.Hips) && bones.ContainsKey(HipSolver.BackBase) && bones.ContainsKey("j_asi_b_l"),
                    $"a hip turn in {name} keys the hips, the back's base and the bones its solve may turn, and nothing else");

                var alone = Turned(Doc(BoneLayer(kind, amount)), turn, [], new TurnIkState());
                var aloneLanded = MotionEvaluator.ModelSpace(body, Landed(alone));
                check(Keyed(alone).Keys.Single().Bones.Keys.Order().SequenceEqual(new[] { PinChains.Hips, HipSolver.BackBase }.Order()) &&
                      HipsTurned(aloneLanded, turn) && Swung(aloneLanded, turn),
                    $"with nothing held a hip turn in {name} keys only the hips and the back's base");

                // There and back: 10 turns out to 30 degrees, 10 back, each solved from where the turn began.
                var trip = Doc(BoneLayer(kind, amount));
                var state = new TurnIkState();
                for (var step = 1; step <= 20; step++)
                    trip = Turned(trip, Q(Vector3.UnitY, 3 * (step <= 10 ? step : 20 - step)), anchors, state);
                var returned = Landed(trip);
                check(returned.Zip(before).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < .001f && Degrees(pair.First.Rotation, pair.Second.Rotation) < .1f),
                    $"hip turns in {name} out to 30 degrees and back leave every bone as it was");
                check(Vector3.Distance(Keyed(trip).Keys.Single().Bones[HipSolver.BackBase].Position, kind == MotionLayerKind.Offset ? Vector3.Zero : before[SpineA].Position) < .001f,
                    $"hip turns in {name} out and back add up to no move of the back base's key");

                // Two turns at two frames, each a fresh turn from where the layers have the pose there: the second keeps the first's swing.
                var two = Doc(BoneLayer(kind, amount));
                foreach (var (at, by) in new[] { (10, 10f), (20, 5f) })
                {
                    var layer = Keyed(two);
                    var through = MotionEvaluator.ApplyAt(body, before, [layer], at);
                    two = PoseEdits.TurnHips(two, layer, at, body, before, through, through, Q(Vector3.UnitX, by), anchors.AsSpan(), MotionEvaluator.Weight(layer, at), 0,
                        new TurnIkState(), Space(kind == MotionLayerKind.Offset));
                }
                var second = MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before, [Keyed(two)], 20));
                check(HipsTurned(second, Q(Vector3.UnitX, 15)) && Swung(second, Q(Vector3.UnitX, 15)) && anchors.All(a => Held(second, a.Bone)),
                    $"a second hip turn in {name} at another frame keeps the first turn's swing of the back's base and the holds");
            }

        var faintDoc = Doc(BoneLayer(MotionLayerKind.Pose, .01f));
        check(ReferenceEquals(Turned(faintDoc, turn, anchors, new TurnIkState()), faintDoc), "a hip turn in a layer that barely applies keys nothing");
        var hipless = body with { Bones = body.Bones.SetItem(Kosi, body.Bones[Kosi] with { Name = "j_kosi_x" }) };
        var still = BoneLayer(MotionLayerKind.Pose, 1);
        reject(() => PoseEdits.TurnHips(Doc(still), still, 0, hipless, before, before, before, turn, anchors.AsSpan(), 1, 0, new TurnIkState(), Space(false)),
            "a hip turn on a skeleton without the hips is refused");
    }

    private static void Anchors(Action<bool, string> check)
    {
        var body = Body();
        int[] Held(SkeletonDescription skeleton, string[] selected) => [.. HipSolver.Anchors(skeleton, selected).Select(a => a.Bone)];
        int[] defaults = [FootL, FootR, HandL, HandR];

        foreach (var selected in new[] { [.. HipSolver.Defaults], new[] { "j_kosi", "j_te_r", "j_asi_d_l", "j_te_l", "j_asi_d_r" } })
        {
            var name = selected.Length == 4 ? "the defaults" : "the hips and the defaults in another order";
            var anchors = HipSolver.Anchors(body, selected);
            check(anchors.Select(a => a.Bone).SequenceEqual(defaults), $"with {name} a drag holds both feet, then both hands");
            check(anchors[0].Chain.Shape == PinChainShape.Limb && Names(anchors[0].Chain.Bones).SequenceEqual(["j_asi_a_l", "j_asi_b_l"]) &&
                  anchors[1].Chain.Shape == PinChainShape.Limb && Names(anchors[1].Chain.Bones).SequenceEqual(["j_asi_a_r", "j_asi_b_r"]),
                $"with {name} a foot bends the thigh and the knee");
            check(anchors[2].Chain.Shape == PinChainShape.Limb &&
                  Names(anchors[2].Chain.Bones).SequenceEqual(["j_sebo_a", "j_sebo_b", "j_sebo_c", "j_sako_l", "j_ude_a_l", "j_ude_b_l"]) &&
                  anchors[3].Chain.Shape == PinChainShape.Limb &&
                  Names(anchors[3].Chain.Bones).SequenceEqual(["j_sebo_a", "j_sebo_b", "j_sebo_c", "j_sako_r", "j_ude_a_r", "j_ude_b_r"]),
                $"with {name} a hand bends the arm, the clavicle and the back");
            check(anchors.All(a => a.Rest == PinSolver.Rest(body, a.Chain)), $"with {name} each anchor carries its chain's rest");
            check(HipSolver.Shared(anchors.AsSpan()).Select(a => a.Bone).SequenceEqual([HandL, HandR]), $"with {name} the two hands share the back and are solved twice");
            check(HipSolver.Turned(anchors.AsSpan()).SequenceEqual([ThighL, KneeL, FootL, ThighR, KneeR, FootR, SpineA, SpineB, Chest,
                      ClavicleL, UpperArmL, ForearmL, HandL, ClavicleR, UpperArmR, ForearmR, HandR]),
                $"with {name} a solve may turn the 17 chain bones and anchors, each once, ascending");
        }

        check(Held(body, ["j_kosi", "n_hara", "n_root"]).Length == 0 && HipSolver.Candidates(body, ["j_kosi", "n_hara", "n_root"]).Count == 0,
            "the hips and the bones above them are no candidates, and the defaults don't hold in their place");
        check(Held(body, []).Length == 0, "nothing to hold holds nothing");
        check(Held(body, ["j_asi_d_l", "j_kosi"]).SequenceEqual([FootL]), "a foot alone holds alone");
        check(Held(body, ["j_kosi", "j_te_l", "j_ude_b_l"]).SequenceEqual([HandL]), "of a hand and its forearm only the lower, the hand, holds");
        check(Held(body, ["j_kosi", "j_sebo_a"]).Length == 0 && HipSolver.Candidates(body, ["j_kosi", "j_sebo_a"]).SequenceEqual([SpineA]),
            "a bone right under the hips has nothing to bend and holds nothing");
        check(Held(body, ["j_kosi", "j_asi_a_l"]).Length == 0 && HipSolver.Candidates(body, ["j_kosi", "j_asi_a_l"]).SequenceEqual([ThighL]),
            "a thigh has nothing to bend and holds nothing");
        check(HipSolver.Anchors(body, ["j_kosi", "n_sippo_b"]) is [{ Bone: TailB, Chain.Shape: PinChainShape.Chain } tail] &&
              Names(tail.Chain.Bones).SequenceEqual(["n_sippo_a"]),
            "another bone bends the chain from below the hips down to it");
        check(Held(body, ["j_kosi", "j_nothing"]).Length == 0, "a bone the skeleton is missing is no candidate");

        SkeletonDescription spine = new("spine", "spine-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
            new("j_kosi", Hara, 0, T(Vector3.Zero)),
            new("j_sebo_a", Hara, 0, T(new Vector3(0, .1f, 0))),
        ], [], [], []);
        check(HipSolver.Anchors(spine, HipSolver.Defaults).IsEmpty, "a skeleton without the default bones has no anchors");
        var hipless = body with { Bones = body.Bones.SetItem(Kosi, body.Bones[Kosi] with { Name = "j_kosi_x" }) };
        check(HipSolver.Anchors(hipless, HipSolver.Defaults).IsEmpty && HipSolver.Anchors(hipless, ["j_te_l"]).IsEmpty, "a skeleton without the hips has no anchors");
    }

    private static void Solving(Action<bool, string> check)
    {
        var body = Body();
        var anchors = HipSolver.Anchors(body, HipSolver.Defaults);
        var legs = new[] { anchors[0].Chain, anchors[1].Chain };
        int[] back = [SpineA, SpineB, Chest];
        // Both elbows bent 80 degrees: the hands sit well within the arms' reach, so the back needn't lean to hold them.
        var start = Rest();
        start[ForearmL] = start[ForearmL] with { Rotation = Q(Vector3.UnitY, -80) };
        start[ForearmR] = start[ForearmR] with { Rotation = Q(Vector3.UnitY, 80) };
        var startModel = MotionEvaluator.ModelSpace(body, start);
        bool Held(MotionTransform[] pose, MotionTransform[] from, int bone) =>
            Vector3.Distance(pose[bone].Position, from[bone].Position) < .001f && Degrees(pose[bone].Rotation, from[bone].Rotation) < .1f;
        bool BackTurned(MotionTransform[] local, MotionTransform[] from, float degrees) => back.Any(b => Degrees(local[b].Rotation, from[b].Rotation) > degrees);

        // Down 10 cm.
        var down = startModel[Kosi].Position + new Vector3(0, -.1f, 0);
        var (dl, dm) = Solve(body, start, down, anchors);
        check(Vector3.Distance(dm[Kosi].Position, down) < 1e-5f, "the hips land on the aim");
        check(anchors.All(a => Held(dm, startModel, a.Bone)), "both feet and both hands hold their spot and turn");
        check(legs.All(leg => Vector3.Dot(BendNormal(dm, leg), BendNormal(startModel, leg)) > 0), "the knees bend on the motion's side");
        check(!BackTurned(dl, start, .01f), "hands within reach leave the back alone");
        check(new[] { (ClavicleL, HandL), (ClavicleR, HandR) }.All(arm =>
            {
                // The line from the clavicle to the hand, in the chest's frame, before and after.
                Vector3 Line(MotionTransform[] model) => Vector3.Transform(startModel[arm.Item2].Position - model[arm.Item1].Position,
                    Quaternion.Inverse(model[Chest].Rotation));
                var swing = Degrees(PinSolver.Between(Line(startModel), Line(dm)), Quaternion.Identity);
                return swing > 1 && Math.Abs(Degrees(dl[arm.Item1].Rotation, start[arm.Item1].Rotation) - swing * HipSolver.ClavicleShare) < .01f;
            }),
            "each clavicle turns by its share of its arm's swing");
        check(dl[Kosi].Rotation == start[Kosi].Rotation, "the hips never turn");
        check(MotionEvaluator.ModelSpace(body, dl).Zip(dm).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < 1e-5f &&
                  Degrees(pair.First.Rotation, pair.Second.Rotation) < .01f), "the solve keeps model space in step with the local pose");

        // A straight arm behind the back: the hips forward 5 cm put the hand out of the arm's reach, so the back leans.
        var forward = startModel[Kosi].Position + new Vector3(0, 0, .05f);
        var behind = start.ToArray();
        behind[UpperArmL] = behind[UpperArmL] with { Rotation = Q(Vector3.UnitY, 90) };
        behind[ForearmL] = behind[ForearmL] with { Rotation = Quaternion.Identity };
        var behindModel = MotionEvaluator.ModelSpace(body, behind);
        var (bl, bm) = Solve(body, behind, forward, anchors);
        check(Vector3.Distance(bm[HandL].Position, behindModel[HandL].Position) < .001f && BackTurned(bl, behind, .5f),
            "a hand out of the arm's reach leans the back to hold it");
        var bentBehind = behind.ToArray();
        bentBehind[ForearmL] = bentBehind[ForearmL] with { Rotation = Q(Vector3.UnitY, -80) };
        var bentModel = MotionEvaluator.ModelSpace(body, bentBehind);
        var (el, em) = Solve(body, bentBehind, forward, anchors);
        check(Vector3.Distance(em[HandL].Position, bentModel[HandL].Position) < .001f && !BackTurned(el, bentBehind, .01f),
            "a bent elbow takes the move alone and the back stays");
        var bothBehind = behind.ToArray();
        bothBehind[UpperArmR] = bothBehind[UpperArmR] with { Rotation = Q(Vector3.UnitY, -90) };
        bothBehind[ForearmR] = bothBehind[ForearmR] with { Rotation = Quaternion.Identity };
        var bothModel = MotionEvaluator.ModelSpace(body, bothBehind);
        var (wl, wm) = Solve(body, bothBehind, forward, anchors);
        check(Vector3.Distance(wm[HandL].Position, bothModel[HandL].Position) < .001f && Vector3.Distance(wm[HandR].Position, bothModel[HandR].Position) < .001f &&
              BackTurned(wl, bothBehind, .5f),
            "two hands out of reach both hold through one leaning back");

        // Up 1 m: the legs ease short of their feet on the line from the thigh, as far as the soft reach puts them.
        var up = startModel[Kosi].Position + new Vector3(0, 1, 0);
        var (ul, um) = Solve(body, start, up, anchors);
        var soft = Finite(ul) && Finite(um);
        foreach (var leg in legs)
        {
            var reach = Vector3.Distance(startModel[leg.Mid].Position, startModel[leg.Root].Position) +
                        Vector3.Distance(startModel[leg.End].Position, startModel[leg.Mid].Position);
            var thigh = um[leg.Root].Position;
            var spot = startModel[leg.End].Position;
            var want = PinSolver.SoftDistance(Vector3.Distance(thigh, spot), reach, reach - PinSolver.SoftReach(startModel, leg));
            soft &= Math.Abs(Vector3.Distance(um[leg.End].Position, thigh) - want) < 1e-4f &&
                    Vector3.Cross(um[leg.End].Position - thigh, Vector3.Normalize(spot - thigh)).Length() < 1e-4f;
        }
        check(soft, "feet out of reach fall short on the line from the thigh, by the soft reach");
        var (_, hm) = Solve(body, start, up + new Vector3(0, .001f, 0), anchors);
        check(legs.All(leg => Vector3.Distance(hm[leg.End].Position, um[leg.End].Position) < .002f), "out of reach, a millimetre more moves the feet less than two");

        // The hips' own spot, the same aim twice, and no anchors.
        var (sl, _) = Solve(body, start, startModel[Kosi].Position, anchors);
        check(sl.Zip(start).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < 1e-5f && Degrees(pair.First.Rotation, pair.Second.Rotation) < .01f),
            "an aim at the hips' own spot leaves the pose as it was");
        check(Solve(body, start, down, anchors).Local.SequenceEqual(dl), "the same aim from the same start gives the same pose");
        var (nl, nm) = (start.ToArray(), startModel.ToArray());
        HipSolver.Solve(body, nl, nm, Kosi, down, ReadOnlySpan<HipAnchor>.Empty, startModel);
        check(Vector3.Distance(nm[Kosi].Position, down) < 1e-5f && Vector3.Distance(nm[SpineA].Position, startModel[SpineA].Position + down - startModel[Kosi].Position) < 1e-5f &&
              Enumerable.Range(0, nl.Length).Where(b => b != Kosi && b != SpineA).All(b => nl[b] == start[b]),
            "with no anchors the hips move, and the back's base with them, and nothing turns");
    }

    /// <summary>The solve becomes an offset's or a pose's keys, beside the hips' position key that Move makes.</summary>
    private static void Keys(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        var index = MotionEvaluator.Index(body);
        var anchors = HipSolver.Anchors(body, HipSolver.Defaults);
        // Both elbows bent 80 degrees, as Solving starts: the hands stay within the arms' reach.
        var before = Rest();
        before[ForearmL] = before[ForearmL] with { Rotation = Q(Vector3.UnitY, -80) };
        before[ForearmR] = before[ForearmR] with { Rotation = Q(Vector3.UnitY, 80) };
        var beforeModel = MotionEvaluator.ModelSpace(body, before);
        var down = new Vector3(0, -.1f, 0);
        TimelineDocument Doc(MotionLayer layer) => new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };
        MotionLayer Keyed(TimelineDocument doc) => MotionEdits.Find(doc, "m1")!;
        MotionTransform[] Landed(TimelineDocument doc) => MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before, [Keyed(doc)], 0));
        // As BoneFrames.Space gives it for an offset or pose layer: the parent's model rotation, times the bone's own for an offset.
        Quaternion Space(string bone, bool offset)
        {
            var at = index[bone];
            var parent = body.Bones[at].Parent;
            var above = parent >= 0 ? beforeModel[parent].Rotation : Quaternion.Identity;
            return Quaternion.Normalize(offset ? above * before[at].Rotation : above);
        }
        // The hips' position key as the overlay composes it with the drag, read from the layer as the document holds it now.
        TimelineDocument MoveHips(TimelineDocument doc, Vector3 move, float weight)
        {
            var layer = Keyed(doc);
            var offset = layer.Kind == MotionLayerKind.Offset;
            var hips = new PoseTarget(PinChains.Hips, PoseEdits.Value(layer, PinChains.Hips, 0, offset ? null : before[Kosi])!.Value,
                PoseEdits.Moved(layer, PinChains.Hips, 0));
            // The back's base goes with the hips, from its key as the document holds it now.
            var back = Keyed(doc);
            var base_ = new PoseTarget(HipSolver.BackBase, PoseEdits.Value(back, HipSolver.BackBase, 0, offset ? null : before[SpineA])!.Value,
                PoseEdits.Moved(back, HipSolver.BackBase, 0));
            return PoseEdits.Move(doc, "m1", 0, [hips, base_], move / weight, bone => Space(bone, offset), offset, name => before[index[name]].Position);
        }
        // A drag of the hips by move in a fresh layer, as the overlay makes it.
        (TimelineDocument Doc, float Weight) Dragged(MotionLayerKind kind, float amount, Vector3 move, ImmutableArray<MotionKey> keys = default)
        {
            var layer = BoneLayer(kind, amount, keys);
            var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
            var aim = MotionEvaluator.ModelSpace(body, through)[Kosi].Position + move;
            var weight = MotionEvaluator.Weight(layer, 0);
            var doc = PoseEdits.DragHips(Doc(layer), layer, 0, body, before, through, through, aim, anchors.AsSpan(), weight);
            return (MoveHips(doc, move, weight), weight);
        }

        string[] named = ["j_kosi", "j_asi_a_l", "j_asi_b_l", "j_asi_d_l", "j_asi_a_r", "j_asi_b_r", "j_asi_d_r",
            "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_sako_r", "j_ude_a_r", "j_ude_b_r"];
        var allowed = Names(HipSolver.Turned(anchors.AsSpan())).Append(PinChains.Hips).ToHashSet(StringComparer.Ordinal);
        string[] back = Names([SpineB, Chest]);
        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
            {
                var (doc, _) = Dragged(kind, amount, down);
                var bones = Keyed(doc).Keys.Single().Bones;
                var landed = Landed(doc);
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight";
                check(Vector3.Distance(landed[Kosi].Position, beforeModel[Kosi].Position + down) < .001f, $"a hip drag in {name} lands the hips on the aim");
                check(anchors.All(a => Vector3.Distance(landed[a.Bone].Position, beforeModel[a.Bone].Position) < .001f &&
                          Degrees(landed[a.Bone].Rotation, beforeModel[a.Bone].Rotation) < .1f),
                    $"a hip drag in {name} holds both feet and both hands where they were");
                check(named.All(bones.ContainsKey), $"a hip drag in {name} keys the hips, the thighs, knees and feet and the clavicles, upper arms and forearms");
                check(bones.Keys.All(allowed.Contains), $"a hip drag in {name} keys only the hips and the bones its solve may turn");
                check(!back.Any(bones.ContainsKey) && bones.ContainsKey(HipSolver.BackBase), $"a hip drag in {name} with the hands within reach keys the back's base, which goes with the hips, and no other back bone");
                if (kind == MotionLayerKind.Offset)
                    check(bones.All(pair => pair.Key == PinChains.Hips || pair.Key == HipSolver.BackBase || pair.Value.Position == Vector3.Zero), $"a hip drag in {name} moves only the hips and the back's base");
                if (kind == MotionLayerKind.Offset && amount < 1)
                    check(Vector3.Distance(bones[PinChains.Hips].Position, down * 2) < 1e-5f, "an offset at half weight keys the hips twice the move");
                if (kind == MotionLayerKind.Pose && amount < 1)
                    check(Degrees(bones["j_asi_b_l"].Rotation, MotionEvaluator.ApplyAt(body, before, [Keyed(doc)], 0)[KneeL].Rotation) > 1,
                        "a pose at half weight keys the knee past the solved turn, so its blend lands on it");
            }

        // A pose key that sets the hips' and the knee's positions: the hips' adds the move, the knee's stays, both keep their Moved marks.
        var p = before[Kosi].Position + new Vector3(0, .02f, .01f);
        var q = before[KneeL].Position + new Vector3(0, .01f, 0);
        var set = Key(0, (PinChains.Hips, T(p, before[Kosi].Rotation)), ("j_asi_b_l", T(q, before[KneeL].Rotation))) with { Moved = [PinChains.Hips, "j_asi_b_l"] };
        var (setDoc, setWeight) = Dragged(MotionLayerKind.Pose, 1, down, [set]);
        var setKey = Keyed(setDoc).Keys.Single();
        check(Vector3.Distance(setKey.Bones[PinChains.Hips].Position, p + Vector3.Transform(down / setWeight, Quaternion.Inverse(Space(PinChains.Hips, false)))) < 1e-5f &&
              setKey.Moved.Contains(PinChains.Hips) && setKey.Moved.Contains("j_asi_b_l") &&
              Vector3.Distance(setKey.Bones["j_asi_b_l"].Position, q) < 1e-6f && Degrees(setKey.Bones["j_asi_b_l"].Rotation, before[KneeL].Rotation) > 1,
            "a hip drag adds the move to a pose key's hips position, keeps the knee's position and both Moved marks, and turns the knee");

        // There and back: 20 drags up 5 cm each to a metre, 20 back down, each solved from where the drag began.
        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
            {
                var tripDoc = Doc(BoneLayer(kind, amount));
                var weight = MotionEvaluator.Weight(Keyed(tripDoc), 0);
                var last = beforeModel[Kosi].Position;
                for (var step = 1; step <= 40; step++)
                {
                    var aim = beforeModel[Kosi].Position + new Vector3(0, .05f * (step <= 20 ? step : 40 - step), 0);
                    var layer = Keyed(tripDoc);
                    var through = MotionEvaluator.ApplyAt(body, before, [layer], 0);
                    tripDoc = PoseEdits.DragHips(tripDoc, layer, 0, body, before, through, before, aim, anchors.AsSpan(), weight);
                    tripDoc = MoveHips(tripDoc, aim - last, weight);
                    last = aim;
                }
                var returned = MotionEvaluator.ApplyAt(body, before, [Keyed(tripDoc)], 0);
                var hipsKey = Keyed(tripDoc).Keys.Single().Bones[PinChains.Hips].Position;
                var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight";
                check(returned.Zip(before).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position) < .001f && Degrees(pair.First.Rotation, pair.Second.Rotation) < .1f),
                    $"hip drags in {name} up a metre and back leave every bone as it was");
                check(Vector3.Distance(hipsKey, kind == MotionLayerKind.Offset ? Vector3.Zero : before[Kosi].Position) < .001f,
                    $"hip drags in {name} up a metre and back add up to no move of the hips' key");
            }

        // Nothing to key.
        var still = BoneLayer(MotionLayerKind.Pose, 1);
        var stillDoc = Doc(still);
        var lowered = beforeModel[Kosi].Position + down;
        check(ReferenceEquals(PoseEdits.DragHips(stillDoc, still, 0, body, before, before, before, beforeModel[Kosi].Position, anchors.AsSpan(), 1), stillDoc),
            "a hip drag that doesn't move the hips keys nothing");
        var faint = BoneLayer(MotionLayerKind.Pose, .01f);
        var faintDoc = Doc(faint);
        check(ReferenceEquals(PoseEdits.DragHips(faintDoc, faint, 0, body, before, before, before, lowered, anchors.AsSpan(), MotionEvaluator.Weight(faint, 0)), faintDoc),
            "a hip drag in a layer that barely applies keys nothing");
        var alone = PoseEdits.DragHips(stillDoc, still, 0, body, before, before, before, lowered, ReadOnlySpan<HipAnchor>.Empty, 1);
        check(ReferenceEquals(alone, stillDoc) && Keyed(MoveHips(alone, down, 1)).Keys.Single().Bones.Keys.OrderBy(k => k).SequenceEqual(new[] { PinChains.Hips, HipSolver.BackBase }.OrderBy(k => k)),
            "with nothing to hold a hip drag turns no bone, so only the hips' and the back base's moves are keyed");
        var hipless = body with { Bones = body.Bones.SetItem(Kosi, body.Bones[Kosi] with { Name = "j_kosi_x" }) };
        reject(() => PoseEdits.DragHips(stillDoc, still, 0, hipless, before, before, before, lowered, anchors.AsSpan(), 1),
            "a hip drag on a skeleton without the hips is refused");
    }

    /// <summary>A hip drag from <paramref name="start"/> to <paramref name="aim"/> on fresh copies, as each drag frame solves.</summary>
    private static (MotionTransform[] Local, MotionTransform[] Model) Solve(SkeletonDescription skeleton, MotionTransform[] start, Vector3 aim,
        ImmutableArray<HipAnchor> anchors)
    {
        var startModel = MotionEvaluator.ModelSpace(skeleton, start);
        var (local, model) = (start.ToArray(), startModel.ToArray());
        HipSolver.Solve(skeleton, local, model, MotionEvaluator.Index(skeleton)[PinChains.Hips], aim, anchors.AsSpan(), startModel);
        return (local, model);
    }

    private static void Views(Action<bool, string> check)
    {
        var body = Body();
        var pose = BoneLayer(MotionLayerKind.Pose, 1);
        check(TimelineWindowViews.DragGizmo(pose, PinChains.Hips, body) == null && TimelineWindowViews.DragGizmo(pose, PinChains.Hips, body, MotionEvaluator.Index(body)) == null &&
              TimelineWindowViews.DragGizmo(BoneLayer(MotionLayerKind.Offset, 1), PinChains.Hips, body) == null,
            "Drag is available on the hips in an offset or pose layer");
        check(TimelineWindowViews.DragGizmo(pose with { Components = PoseComponents.Rotation }, PinChains.Hips, body) != null,
            "the hips need a layer that moves bones to drag them");
        check(TimelineWindowViews.DragGizmo(pose, PinChains.Body, body) != null && TimelineWindowViews.DragGizmo(pose, "n_root", body) != null,
            "the body and the root, which move the whole character, don't drag");
        var turnless = BoneLayer(MotionLayerKind.Offset, 1) with { Components = PoseComponents.Position };
        check(TimelineWindowViews.DragGizmo(pose, "j_te_l", body) == null &&
              TimelineWindowViews.DragGizmo(BoneLayer(MotionLayerKind.Pin, 1), PinChains.Hips, body) != null &&
              TimelineWindowViews.DragGizmo(turnless, PinChains.Hips, body) != null && TimelineWindowViews.DragGizmo(pose, null, body) != null,
            "other bones drag as before; a pin layer, a layer that turns nothing and no bone don't");
        // The Hold boxes: the feet and hands always, ticked; other selected bones that can hold after them, ticked until unticked.
        var holds = new DragHolds();
        int[] Holding(params string[] selected) => [.. holds.Anchors(body, false, selected).Select(a => a.Bone)];
        check(holds.Bones(body, false, [PinChains.Hips]).SequenceEqual(["j_asi_d_l", "j_asi_d_r", "j_te_l", "j_te_r"]) &&
              Holding(PinChains.Hips).SequenceEqual([FootL, FootR, HandL, HandR]),
            "the hips alone offer both feet and both hands, all ticked");
        var boxes = holds.Bones(body, false, ["j_te_r", PinChains.Hips, "n_sippo_b", "j_sebo_a", "j_asi_a_l", PinChains.Body]);
        check(boxes.SequenceEqual(["j_asi_d_l", "j_asi_d_r", "j_te_l", "j_te_r", "n_sippo_b"]),
            $"a selected tail adds a box after the ends; a bone right under the hips, a thigh and the body add none, and an end shows once (got {string.Join(", ", boxes)})");
        var tailHeld = Holding(PinChains.Hips, "n_sippo_b");
        check(tailHeld.SequenceEqual([FootL, FootR, HandL, TailB, HandR]), $"the tail's box is ticked and the tail holds with the ends (got {string.Join(", ", tailHeld)})");
        holds.Hold(false, "j_te_l", false);
        holds.Hold(false, "n_sippo_b", false);
        check(!holds.Holds(false, "j_te_l") && Holding(PinChains.Hips, "n_sippo_b").SequenceEqual([FootL, FootR, HandR]) && holds.Holds(true, PinChains.FootL),
            "unticked bones stop holding, whether selected or not, and the head drag's boxes are its own");
        check(holds.Bones(body, false, [PinChains.Hips]).SequenceEqual(["j_asi_d_l", "j_asi_d_r", "j_te_l", "j_te_r"]) && !holds.Holds(false, "n_sippo_b"),
            "a bone no longer selected leaves the boxes and keeps its tick for next time");
        foreach (var end in new[] { "j_asi_d_l", "j_asi_d_r", "j_te_r" })
            holds.Hold(false, end, false);
        check(holds.Anchors(body, false, [PinChains.Hips]).IsEmpty, "with every box unticked nothing holds, not the defaults");
        holds.Hold(false, "j_te_l", true);
        check(Holding(PinChains.Hips).SequenceEqual([HandL]), "ticking a box again holds it");

        // The hips and a spine, and a bone right under the body: no feet or hands to hold.
        SkeletonDescription spine = new("spine", "spine-fingerprint",
        [
            new("n_root", -1, 0, T(Vector3.Zero)),
            new("n_hara", Root, 0, T(new Vector3(0, 1, 0))),
            new("j_kosi", Hara, 0, T(Vector3.Zero)),
            new("j_sebo_a", Hara, 0, T(new Vector3(0, .1f, 0))),
            new("n_throw", Hara, 0, T(new Vector3(0, .1f, .1f))),
        ], [], [], []);
        check(TimelineWindowViews.DragGizmo(pose, "n_throw", spine) != null && TimelineWindowViews.DragGizmo(pose, "n_throw", spine, MotionEvaluator.Index(spine)) != null,
            "a bone right under the body has nothing to bend to drag it");
        check(new DragHolds().Bones(spine, false, [PinChains.Hips]).IsEmpty, "without the feet and hands on the skeleton there are no boxes");
    }

    /// <summary>A drag on a forearm: the elbow swings, the hand keeps its place and turn, and the layer's keys carry it at any weight.</summary>
    private static void ElbowKeys(Action<bool, string> check)
    {
        var body = Body();
        var before = Rest();
        before[UpperArmL] = before[UpperArmL] with { Rotation = Q(Vector3.UnitZ, -40) };
        before[ForearmL] = before[ForearmL] with { Rotation = Q(Vector3.UnitY, -60) };
        var start = MotionEvaluator.ModelSpace(body, before);
        var arm = ArmBones.AtForearm(body, "j_ude_b_l")!;
        TimelineDocument Doc(MotionLayer layer) => new TimelineDocument(100, 100, null, [], 1) with { Motion = [layer] };
        MotionLayer Keyed(TimelineDocument doc) => MotionEdits.Find(doc, "m1")!;
        // The way round the line from the shoulder to the hand, 4 cm along it.
        var elbow = start[ForearmL].Position;
        var round = Vector3.Normalize(Vector3.Cross(start[HandL].Position - start[UpperArmL].Position, elbow - start[UpperArmL].Position));
        var swung = 0;
        foreach (var kind in new[] { MotionLayerKind.Pose, MotionLayerKind.Offset })
            foreach (var amount in new[] { 1f, .5f })
                foreach (var way in new[] { 1, -1 })
                {
                    var name = $"{(kind == MotionLayerKind.Pose ? "a pose" : "an offset")} layer at {(amount < 1 ? "half" : "full")} weight, {(way > 0 ? "one way" : "the other")}";
                    var doc = Doc(BoneLayer(kind, amount));
                    var state = new ElbowDragState();
                    MotionTransform[] model = start;
                    void Drag(float by)
                    {
                        var layer = Keyed(doc);
                        doc = PoseEdits.DragElbow(doc, layer, 0, body, before, MotionEvaluator.ApplyAt(body, before, [layer], 0), before, arm, elbow + round * by * way,
                            MotionEvaluator.Weight(layer, 0), 0, state);
                        model = MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before, [Keyed(doc)], 0));
                    }
                    for (var step = 1; step <= 20; step++)
                        Drag(step * .002f);
                    var moved = Vector3.Distance(model[ForearmL].Position, elbow);
                    swung += moved > .02f ? 1 : 0;
                    check(Vector3.Distance(model[HandL].Position, start[HandL].Position) < .001f &&
                          Degrees(model[HandL].Rotation, start[HandL].Rotation) < .1f, $"a forearm's drag in {name} swings the elbow {moved * 100:0.0} cm and the hand stays");
                    var bones = Keyed(doc).Keys.SingleOrDefault()?.Bones.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];
                    check(bones.All(bone => bone is "j_ude_a_l" or "j_te_l"), $"it keys the upper arm and the hand in {name}, not the forearm ({string.Join(", ", bones)})");
                    Drag(0);
                    check(Vector3.Distance(model[ForearmL].Position, elbow) < 1e-4f && Degrees(model[HandL].Rotation, start[HandL].Rotation) < .05f,
                        $"back at its start a drag in {name} leaves the arm as it was");
                }
        check(swung >= 4, $"the elbow swings over 2 cm in at least one way in every layer ({swung} of 8)");

        // A key at .2 turns a bone 35.8 degrees at most: an upper arm the layer has turned 30 already has little left for the swing.
        foreach (var way in new[] { 1, -1 })
        {
            var turned = Q(Vector3.UnitX, way * 30 / .2f);
            var doc = Doc(BoneLayer(MotionLayerKind.Offset, .2f, [Key(0, ("j_ude_a_l", T(Vector3.Zero, turned)))]));
            var from = MotionEvaluator.ApplyAt(body, before, [Keyed(doc)], 0);
            var fromModel = MotionEvaluator.ModelSpace(body, from);
            var at = fromModel[ForearmL].Position;
            var over = Vector3.Normalize(Vector3.Cross(fromModel[HandL].Position - fromModel[UpperArmL].Position, at - fromModel[UpperArmL].Position));
            foreach (var to in new[] { 1, -1 })
            {
                var (keyed, state) = (doc, new ElbowDragState());
                for (var step = 1; step <= 40; step++)
                    keyed = PoseEdits.DragElbow(keyed, Keyed(keyed), 0, body, before, MotionEvaluator.ApplyAt(body, before, [Keyed(keyed)], 0), from, arm,
                        at + over * step * .003f * to, .2f, 0, state);
                var now = MotionEvaluator.ModelSpace(body, MotionEvaluator.ApplyAt(body, before, [Keyed(keyed)], 0));
                check(Vector3.Distance(now[HandL].Position, fromModel[HandL].Position) < .002f && Degrees(now[HandL].Rotation, fromModel[HandL].Rotation) < .2f,
                    $"in a layer at .2 whose key has the upper arm turned already, the hand stays ({state.Swing:0} degrees asked, the elbow {Vector3.Distance(now[ForearmL].Position, at) * 100:0.0} cm on)");
            }
        }
        var pose = BoneLayer(MotionLayerKind.Pose, 1);
        var unchanged = Doc(pose);
        check(ReferenceEquals(PoseEdits.DragElbow(unchanged, pose, 0, body, before, before, before, arm, elbow, 1, 0, new()), unchanged) &&
              ReferenceEquals(PoseEdits.DragElbow(unchanged, pose, 0, body, before, before, before, arm, elbow + round * .04f, .01f, 0, new()), unchanged),
            "a drag that doesn't move the elbow, or in a layer that barely applies, keys nothing");
        check(TimelineWindowViews.Gizmo(pose, "j_ude_b_l", body, true) is { Drags: true, Ik: true } && !TimelineWindowViews.Gizmo(pose, "j_ude_b_l", body, false).Drags,
            "a forearm drags with IK only");
    }

    // PinLayerFixture's small body with a mirrored right clavicle and arm: both legs from the hips, the spine
    // up to both arms, and a tail. Each knee and elbow is bent 20° at rest, so the rest pose has bend normals.
    private const int Root = 0, Hara = 1, Kosi = 2, ThighL = 3, KneeL = 4, CalfL = 5, FootL = 6, ToesL = 7,
        ThighR = 8, KneeR = 9, CalfR = 10, FootR = 11, ToesR = 12, SpineA = 13, SpineB = 14, Chest = 15,
        ClavicleL = 16, UpperArmL = 17, ForearmL = 18, HandL = 19, TailA = 20, TailB = 21, TailC = 22, TailD = 23,
        ClavicleR = 24, UpperArmR = 25, ForearmR = 26, HandR = 27;

    internal static SkeletonDescription Body() => new("body", "body-fingerprint",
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
        new("j_sebo_a", Hara, 0, T(new Vector3(0, .1f, 0))),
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
        new("j_sako_r", Chest, 0, T(new Vector3(-.05f, .1f, 0))),
        new("j_ude_a_r", ClavicleR, 0, T(new Vector3(-.1f, 0, 0))),
        new("j_ude_b_r", UpperArmR, 0, T(new Vector3(-.25f, 0, 0), Q(Vector3.UnitY, 20))),
        new("j_te_r", ForearmR, 0, T(new Vector3(-.25f, 0, 0))),
    ], [], [], []);

    private static string[] Names(IEnumerable<int> bones) => [.. bones.Select(b => Body().Bones[b].Name)];

    private static MotionTransform[] Rest(SkeletonDescription? skeleton = null) => [.. (skeleton ?? Body()).Bones.Select(bone => MotionTransform.From(bone.Reference))];

    private static Vector3 BendNormal(MotionTransform[] model, PinChain chain) => Vector3.Normalize(Vector3.Cross(
        model[chain.Mid].Position - model[chain.Root].Position, model[chain.End].Position - model[chain.Root].Position));

    private static bool Finite(MotionTransform[] pose) => pose.All(t =>
        float.IsFinite(t.Position.X) && float.IsFinite(t.Position.Y) && float.IsFinite(t.Position.Z) &&
        float.IsFinite(t.Rotation.X) && float.IsFinite(t.Rotation.Y) && float.IsFinite(t.Rotation.Z) && float.IsFinite(t.Rotation.W));

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static MotionLayer BoneLayer(MotionLayerKind kind, float amount, ImmutableArray<MotionKey> keys = default) =>
        new("m1", kind, "Layer 1", 0, 30, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Linear, [], keys);

    private static MotionKey Key(int frame, params (string Bone, BoneTransform Value)[] bones) =>
        new(frame, ImmutableDictionary.CreateRange(StringComparer.Ordinal, bones.Select(b => KeyValuePair.Create(b.Bone, b.Value))));
}
