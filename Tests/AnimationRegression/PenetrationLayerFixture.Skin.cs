using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>The skin opening: a point skinned across bones, measured from the drawn body, that every reader of the opening reads.</summary>
internal static partial class PenetrationLayerFixture
{
    private static void Skin(Action<bool, string> check)
    {
        SkinPoints(check);
        Measured(check);
        Shaped(check);
        OpeningTracks(check);
        GivingToSkin(check);
        ShaftToSkin(check);
        SkinPrints(check);
        SkinPlans(check);
        Measures(check);
    }

    /// <summary>SkinPoint.From and At.</summary>
    private static void SkinPoints(Action<bool, string> check)
    {
        var p = new Vector3(.01f, .02f, .03f);
        var q = new Vector3(-.02f, 0, .01f);
        var halves = SkinPoint.From([new("j_kosi", 2, p), new("iv_omanko", 2, q)])!;
        check(halves is { Parts.Length: 2 } && halves.Parts[0].Bone == "iv_omanko" && halves.Parts[1].Bone == "j_kosi" &&
              halves.Parts.All(part => MathF.Abs(part.Weight - .5f) < 1e-6f),
            "skin point: From makes the weights add up to 1, the parts by bone name");
        var twice = SkinPoint.From([new("j_kosi", 1, p), new("j_kosi", 3, q), new("iv_omanko", 4, q)]);
        check(twice is { Parts.Length: 2 } && twice.Parts[1] is { Bone: "j_kosi" } kosi && MathF.Abs(kosi.Weight - .5f) < 1e-6f &&
              Vector3.Distance(kosi.Point, (p + 3 * q) / 4) < 1e-7f,
            "skin point: a bone named twice merges, its weights adding and its point their weighted mean");
        var dropped = SkinPoint.From([new("a", 0, p), new("b", -1, p), new("c", float.NaN, p), new("d", float.PositiveInfinity, p),
            new("e", 1, new Vector3(float.NaN, 0, 0)), new("f", 3, p)]);
        check(dropped is { Parts.Length: 1 } && dropped.Parts[0] is { Bone: "f", Weight: 1 },
            "skin point: a weight that isn't finite or above 0, or a point that isn't finite, is left out");
        check(SkinPoint.From([]) == null && SkinPoint.From([new("a", 0, p), new("b", 1, new Vector3(0, float.PositiveInfinity, 0))]) == null,
            "skin point: nothing left gives none");

        var index = new Dictionary<string, int>(StringComparer.Ordinal) { ["j_kosi"] = 0, ["iv_omanko"] = 1 };
        MotionTransform[] model =
        [
            new(new Vector3(0, 1, 0), Q(Vector3.UnitY, 90), Vector3.One),
            new(new Vector3(0, .9f, .1f), Q(Vector3.UnitX, 30), new Vector3(2)),
        ];
        var kosiAt = model[0].Position + Vector3.Transform(p, model[0].Rotation);
        var openingAt = model[1].Position + Vector3.Transform(q * 2, model[1].Rotation);
        check(halves.At(model, index) is { } at && Vector3.Distance(at, (kosiAt + openingAt) / 2) < 1e-6f,
            "skin point: At places each part by its bone, moved, turned and scaled, weighed by its share");
        var scaled = SkinPoint.From([new("iv_omanko", 1, q)])!;
        check(scaled.At(model, index) is { } big && Vector3.Distance(big, openingAt) < 1e-6f && Vector3.Distance(big, model[1].Position) > 1.9f * q.Length(),
            "skin point: a scaled bone scales its point");
        var kosiOnly = new Dictionary<string, int>(StringComparer.Ordinal) { ["j_kosi"] = 0 };
        check(halves.At(model, kosiOnly) is { } only && Vector3.Distance(only, kosiAt) < 1e-6f,
            "skin point: a bone the skeleton is missing is left out and the rest renormalize");
        check(halves.At(model, new Dictionary<string, int>(StringComparer.Ordinal) { ["n_root"] = 0 }) == null,
            "skin point: a skeleton with none of the bones gives none");

        var again = SkinPoint.From([new("iv_omanko", 1, q), new("j_kosi", 1, p)]);
        check(again != null && !ReferenceEquals(again, halves) && again.Equals(halves) && Equals(again, halves) && again.GetHashCode() == halves.GetHashCode() &&
              again.Print == halves.Print && halves.Print.Length == 16 && halves.Print.All(Uri.IsHexDigit),
            "skin point: two points of the same content compare equal and print alike, 16 hex digits");
        var nudged = SkinPoint.From([new("j_kosi", 2, p), new("iv_omanko", 2, q + new Vector3(1e-6f, 0, 0))]);
        var renamed = SkinPoint.From([new("j_kosh", 2, p), new("iv_omanko", 2, q)]);
        check(!halves.Equals(twice) && halves.Print != twice!.Print && !halves.Equals(nudged) && halves.Print != nudged!.Print &&
              !halves.Equals(renamed) && halves.Print != renamed!.Print && !halves.Equals(null),
            "skin point: other weights, points or bones compare and print differently");
    }

    // A body for the measure: the hips 1 m up, the left thigh turned on Z, the opening below and in front of the hips.
    private static SkeletonDescription SkinBody() => new("skin", "skin-fingerprint",
    [
        new("n_root", -1, 0, T(Vector3.Zero)),
        new("j_kosi", 0, 0, T(new Vector3(0, 1, 0))),
        new("j_asi_a_l", 1, 0, T(new Vector3(.1f, -.1f, 0), Q(Vector3.UnitZ, 90))),
        new("iv_omanko", 1, 0, T(new Vector3(0, -.1f, .05f), Q(Vector3.UnitY, 20))),
    ], [], [], []);

    /// <summary>
    /// A mesh about the opening: four drawn vertices the opening weighs from 75% of its highest (v5 names it twice), one under that,
    /// and one it weighs most that no triangle draws. One vertex is weighted to a bone the skeleton lacks too.
    /// </summary>
    private static SkinnedMesh SkinMesh(Vector3? undrawnAt = null) => new(
        [
            new(.01f, .9f, .06f), new(-.01f, .9f, .06f), new(0, .91f, .05f), new(0, .88f, .05f), undrawnAt ?? new Vector3(0, .9f, .07f), new(0, .89f, .06f),
        ],
        ["iv_omanko", "j_asi_a_l", "j_kosi", "x_unknown"],
        [0, 1, 0, 0, 0, 2, 0, 0, 0, 1, 3, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0],
        [.8f, .2f, 0, 0, .7f, .3f, 0, 0, .65f, .2f, .15f, 0, .5f, .5f, 0, 0, .9f, 0, 0, 0, .4f, .4f, .2f, 0],
        4, [0, 1, 2, 3, 5, 0]);

    // The patch of SkinMesh: v0, v1, v2 and v5, with each one's weights to the bones the skeleton has.
    private static readonly (int Vertex, (string Bone, float Weight)[] Weights)[] SkinPatch =
    [
        (0, [("iv_omanko", .8f), ("j_asi_a_l", .2f)]),
        (1, [("iv_omanko", .7f), ("j_kosi", .3f)]),
        (2, [("iv_omanko", .65f), ("j_asi_a_l", .2f)]),
        (5, [("iv_omanko", .8f), ("j_kosi", .2f)]),
    ];

    /// <summary>The patch skinned by hand on <paramref name="model"/>, each vertex by its bones' moves from rest (<paramref name="shaped"/> for a bone that has one), weighed by its known weight.</summary>
    private static Vector3 SkinnedPatch(SkinnedMesh mesh, SkeletonDescription skeleton, MotionTransform[] model,
        IReadOnlyDictionary<string, MotionTransform>? shaped = null)
    {
        var index = MotionEvaluator.Index(skeleton);
        var rest = RestModel(skeleton);
        var sum = Vector3.Zero;
        var known = 0f;
        foreach (var (vertex, weights) in SkinPatch)
            foreach (var (bone, weight) in weights)
            {
                var b = index[bone];
                var local = Into(rest[b], mesh.Positions[vertex]);
                // A Customize+ change that doesn't carry: the clip's bone, then that change in the bone's own space.
                if (shaped != null && shaped.TryGetValue(bone, out var place))
                    local = Into(rest[b], Place(place, local));
                sum += weight * Place(model[b], local);
                known += weight;
            }
        return sum / known;
    }

    /// <summary>OpeningSkin.Measure on a small made-up mesh.</summary>
    private static void Measured(Action<bool, string> check)
    {
        var skeleton = SkinBody();
        var index = MotionEvaluator.Index(skeleton);
        var rest = RestModel(skeleton);
        var mesh = SkinMesh();
        var point = OpeningSkin.Measure([mesh], "iv_omanko", skeleton);
        // The weights over the four patch vertices, the unknown bone's .15 left out: .7375, .1 and .125 of .9625.
        (string Bone, float Weight)[] expected = [("iv_omanko", .7375f / .9625f), ("j_asi_a_l", .1f / .9625f), ("j_kosi", .125f / .9625f)];
        check(point is { Parts.Length: 3 } && point.Parts.Select(part => part.Bone).SequenceEqual(expected.Select(e => e.Bone)) &&
              point.Parts.Zip(expected).All(pair => MathF.Abs(pair.First.Weight - pair.Second.Weight) < 1e-5f),
            "opening skin: each bone that weighs the patch carries its mean weight there; the vertex under 75% of the highest, the undrawn one and a bone the skeleton is missing don't count");
        Vector3 Mean(string bone)
        {
            var (sum, weights) = (Vector3.Zero, 0f);
            foreach (var (vertex, pairs) in SkinPatch)
                foreach (var (name, weight) in pairs)
                    if (name == bone)
                    {
                        sum += weight * Into(rest[index[bone]], mesh.Positions[vertex]);
                        weights += weight;
                    }
            return sum / weights;
        }
        check(point != null && point.Parts.All(part => Vector3.Distance(part.Point, Mean(part.Bone)) < 1e-6f),
            "opening skin: each part's point is the weighted mean of the patch's places in its bone's rest space");
        var centroid = SkinnedPatch(mesh, skeleton, rest);
        check(point?.At(rest, index) is { } atRest && Vector3.Distance(atRest, centroid) < 1e-6f,
            $"opening skin: on the rest pose the point is the patch's centroid ({Vector3.Distance(point?.At(rest, index) ?? Vector3.Zero, centroid) * 1000:F4} mm off)");
        check(OpeningSkin.Measure([SkinMesh(new Vector3(5, -3, 2))], "iv_omanko", skeleton) is { } moved && moved.Equals(point),
            "opening skin: a vertex no triangle draws changes nothing");

        // A thigh turned and the hips moved: the point moves as the skinned vertices' centroid does.
        var local = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        local[index["j_asi_a_l"]] = local[index["j_asi_a_l"]] with { Rotation = Quaternion.Normalize(local[index["j_asi_a_l"]].Rotation * Q(Vector3.UnitX, 40)) };
        local[index["j_kosi"]] = local[index["j_kosi"]] with { Position = local[index["j_kosi"]].Position + new Vector3(0, -.02f, .01f), Rotation = Q(Vector3.UnitY, 15) };
        var posed = MotionEvaluator.ModelSpace(skeleton, local);
        var skinned = SkinnedPatch(mesh, skeleton, posed);
        check(point?.At(posed, index) is { } atPose && Vector3.Distance(atPose, skinned) < 1e-6f && Vector3.Distance(atPose, centroid) > .005f,
            $"opening skin: with a thigh turned the point moves as the skinned patch's centroid ({Vector3.Distance(point?.At(posed, index) ?? Vector3.Zero, skinned) * 1000:F4} mm off)");

        // Too little: a bone under the least weight, or a patch under three vertices.
        SkinnedMesh Weighted(float weight, int drawn) => new([new(0, .9f, 0), new(.01f, .9f, 0), new(0, .91f, 0), new(.01f, .91f, 0)], ["iv_koumon", "j_kosi"],
            [0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0],
            [weight, 1 - weight, 0, 0, weight, 1 - weight, 0, 0, weight, 1 - weight, 0, 0, drawn > 2 ? weight : weight / 2, 1 - weight, 0, 0],
            4, drawn > 2 ? [0, 1, 2, 1, 2, 3] : [0, 1, 3]);
        var withAnus = skeleton with { Bones = [.. skeleton.Bones, new SkeletonBone("iv_koumon", 1, 0, T(new Vector3(0, -.1f, -.05f)))] };
        check(OpeningSkin.Measure([Weighted(.09f, 4)], "iv_koumon", withAnus) == null && OpeningSkin.Measure([Weighted(.1f, 4)], "iv_koumon", withAnus) != null,
            "opening skin: a bone that weighs no drawn vertex 10% opens no skin");
        check(OpeningSkin.Measure([Weighted(.5f, 2)], "iv_koumon", withAnus) == null && OpeningSkin.Measure([Weighted(.5f, 4)], "iv_koumon", withAnus) != null,
            "opening skin: a patch of fewer than three vertices opens no skin");
        check(OpeningSkin.Measure([mesh], "x_none", skeleton) == null && OpeningSkin.Measure([], "iv_omanko", skeleton) == null,
            "opening skin: a bone no vertex weighs, or no mesh, opens no skin");
        var both = OpeningSkin.Measure([mesh, Weighted(.5f, 4)], withAnus);
        check(both.Vagina != null && both.Vagina.Equals(OpeningSkin.Measure([mesh, Weighted(.5f, 4)], "iv_omanko", withAnus)) && both.Anus != null &&
              both.Anus.Equals(OpeningSkin.Measure([mesh, Weighted(.5f, 4)], "iv_koumon", withAnus)) &&
              ReferenceEquals(both.For(PenetrationTarget.Vagina), both.Vagina) && ReferenceEquals(both.For(PenetrationTarget.Anus), both.Anus),
            "opening skin: a body's openings are iv_omanko's and iv_koumon's, each for its target");
    }

    /// <summary>A Customize+ change that doesn't carry to children, baked into the point.</summary>
    private static void Shaped(Action<bool, string> check)
    {
        var skeleton = SkinBody();
        var index = MotionEvaluator.Index(skeleton);
        var rest = RestModel(skeleton);
        var mesh = SkinMesh();
        var plain = OpeningSkin.Measure([mesh], "iv_omanko", skeleton)!;
        var opening = rest[index["iv_omanko"]];
        var thigh = rest[index["j_asi_a_l"]];
        var shaped = new Dictionary<string, MotionTransform>(StringComparer.Ordinal)
        {
            ["iv_omanko"] = opening with { Scale = new Vector3(1.2f, 1.1f, 1.3f) },
            ["j_asi_a_l"] = thigh with { Position = thigh.Position + new Vector3(.01f, .02f, 0) },
        };
        var point = OpeningSkin.Measure([mesh], "iv_omanko", skeleton, shaped);
        var expected = SkinnedPatch(mesh, skeleton, rest, shaped);
        check(point?.At(rest, index) is { } at && Vector3.Distance(at, expected) < 1e-6f && Vector3.Distance(at, plain.At(rest, index)!.Value) > 5e-4f,
            $"opening skin: a bone scaled or moved by Customize+ gives the point the shaped bone skins ({Vector3.Distance(point?.At(rest, index) ?? Vector3.Zero, expected) * 1000:F4} mm off)");
        check(point != null && point.Parts.Single(part => part.Bone == "j_kosi").Point == plain.Parts.Single(part => part.Bone == "j_kosi").Point &&
              point.Parts.Select(part => part.Weight).SequenceEqual(plain.Parts.Select(part => part.Weight)),
            "opening skin: a bone Customize+ leaves keeps its point, and the shares stay");
        var local = skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray();
        local[index["j_asi_a_l"]] = local[index["j_asi_a_l"]] with { Rotation = Quaternion.Normalize(local[index["j_asi_a_l"]].Rotation * Q(Vector3.UnitX, 40)) };
        var posed = MotionEvaluator.ModelSpace(skeleton, local);
        check(point?.At(posed, index) is { } atPose && Vector3.Distance(atPose, SkinnedPatch(mesh, skeleton, posed, shaped)) < 1e-6f,
            "opening skin: on a pose the shaped point moves as the shaped bones skin it");
    }

    /// <summary>MotionPenetrations.OpeningTrack.</summary>
    private static void OpeningTracks(Action<bool, string> check)
    {
        var herSkeleton = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        var her = HerClip(herSkeleton);
        var index = MotionEvaluator.Index(herSkeleton);
        var skin = SkinAt(her, Model(her, 0)[HerOpening].Position + new Vector3(0, -.02f, .03f));
        // Her own edit turns a thigh the skin rides on, not the opening bone.
        ImmutableArray<MotionLayer> own = [Offset("m5", "j_asi_a_l", Vector3.Zero, Q(Vector3.UnitX, 20))];
        var joint = MotionLinks.Track(her, own, "iv_omanko", 1.25f, CancellationToken.None);
        check(MotionPenetrations.OpeningTrack(her, own, PenetrationTarget.Vagina, null, 1.25f, CancellationToken.None).Print == joint.Print &&
              MotionPenetrations.OpeningTrack(her, own, PenetrationTarget.Anus, null, 1.25f, CancellationToken.None).Print ==
              MotionLinks.Track(her, own, "iv_koumon", 1.25f, CancellationToken.None).Print,
            "opening track: without a skin it is the opening bone's link track, print for print");

        var track = MotionPenetrations.OpeningTrack(her, own, PenetrationTarget.Vagina, skin, .8f, CancellationToken.None);
        var edited = Applied(her, own);
        var placed = track is { Width: 1, Opening: -1, Skin: null } && track.Samples == her.Samples && All(her, i =>
        {
            var (before, after) = (track.Before[i], track.After[i]);
            var (played, changed) = (Model(her, i), Model(edited, i));
            return Vector3.Distance(before.Position, skin.At(played, index)!.Value * .8f) < 1e-6f &&
                   Vector3.Distance(after.Position, skin.At(changed, index)!.Value * .8f) < 1e-6f &&
                   before.Rotation == played[HerOpening].Rotation && after.Rotation == changed[HerOpening].Rotation &&
                   before.Scale == played[HerOpening].Scale;
        });
        check(placed, "opening track: each sample's position is the skin opening there times the ratio, its turn the opening bone's");
        check(track.Carries && !joint.Carries && All(her, i => Vector3.Distance(track.Before[i].Position, skin.At(Model(her, i), index)!.Value * .8f) < 1e-6f),
            "opening track: her own edits move the skin opening on the after side only");
        var missing = "";
        try { MotionPenetrations.OpeningTrack(HisClip(), [], PenetrationTarget.Vagina, skin, 1, CancellationToken.None); }
        catch (InvalidDataException error) { missing = error.Message; }
        check(missing == MotionEvaluator.Missing("iv_omanko").Message, "opening track: a skeleton without the opening bone has none, with a skin too");
        var lacking = SkinPoint.From([new("x_none", 1, Vector3.One)])!;
        check(MotionPenetrations.OpeningTrack(her, own, PenetrationTarget.Vagina, lacking, 1.25f, CancellationToken.None) is var bare &&
              bare.Before.SequenceEqual(joint.Before) && bare.After.SequenceEqual(joint.After),
            "opening track: a skin on none of the skeleton's bones leaves the joint");
    }

    /// <summary>A giving layer through MotionEvaluator.Apply follows a skin opening: its shaft goes through it, and Follow reaches for it.</summary>
    private static void GivingToSkin(Action<bool, string> check)
    {
        var his = HisClip();
        var top = Model(his, 0)[HisShaft].Position;
        var her = HerClip(Her(top + new Vector3(0, .03f, .09f), new Vector3(0, -.2f, 1)));
        var index = MotionEvaluator.Index(her.Skeleton);
        var skin = SkinAt(her, top + new Vector3(0, .015f, .11f));
        var track = MotionPenetrations.OpeningTrack(her, [], PenetrationTarget.Vagina, skin, 1, CancellationToken.None);
        var baked = Applied(his, [Layer(Giving())], Set(("m1", track)));
        var toSkin = Enumerable.Range(0, his.Samples).Select(i => Miss(ShaftPoints(baked, i), skin.At(Model(her, i), index)!.Value)).ToArray();
        var toJoint = Enumerable.Range(0, his.Samples).Select(i => Miss(ShaftPoints(baked, i), Model(her, i)[HerOpening].Position)).ToArray();
        check(toSkin.All(miss => miss < 1e-3f) && toJoint.All(miss => miss > .01f),
            $"penetration skin: the shaft goes through the skin opening ({toSkin.Max() * 1000:F3} mm off), not the joint ({toJoint.Min() * 1000:F1} mm off at least)");

        // The joint within the shaft's 15 cm, the skin 20 cm out: Follow moves the hips for the skin, not for the joint.
        var far = HerClip(Her(top + new Vector3(0, .01f, .1f), new Vector3(0, -.2f, 1)));
        var farSkin = SkinAt(far, top + new Vector3(0, .01f, .2f));
        var follow = Layer(Giving() with { Mode = PenetrationMode.Follow });
        float Moved(LinkTrack opening)
        {
            var followed = Applied(his, [follow], Set(("m1", opening)));
            return Enumerable.Range(0, his.Samples).Min(i => Vector3.Distance(Model(followed, i)[HisHips].Position, Model(his, i)[HisHips].Position));
        }
        float MovedMost(LinkTrack opening)
        {
            var followed = Applied(his, [follow], Set(("m1", opening)));
            return Enumerable.Range(0, his.Samples).Max(i => Vector3.Distance(Model(followed, i)[HisHips].Position, Model(his, i)[HisHips].Position));
        }
        var toFarSkin = MotionPenetrations.OpeningTrack(far, [], PenetrationTarget.Vagina, farSkin, 1, CancellationToken.None);
        var toFarJoint = MotionPenetrations.OpeningTrack(far, [], PenetrationTarget.Vagina, null, 1, CancellationToken.None);
        check(Moved(toFarSkin) > .03f && MovedMost(toFarJoint) < 1e-6f,
            $"penetration skin: Follow reads its reach against the skin opening (the hips move {Moved(toFarSkin) * 100:F2} cm at least, none for the joint)");
    }

    /// <summary>ShaftTrack with her skin opening, and a receiving layer reading its depth there.</summary>
    private static void ShaftToSkin(Action<bool, string> check)
    {
        var his = HisClip();
        var spot = Model(his, 0)[HisShaft].Position + new Vector3(0, .03f, .09f);
        ImmutableArray<MotionLayer> herLayers = [Offset("m5", "j_kosi", new Vector3(0, 0, .005f)), Layer(Receiving() with { Partner = null }, "m6")];
        var giving = Layer(Giving());
        foreach (var ratio in new[] { 1f, 1.25f })
        {
            var her = HerClip(Her(spot * ratio, new Vector3(0, -.2f, 1)));
            var index = MotionEvaluator.Index(her.Skeleton);
            var skin = SkinAt(her, (spot + new Vector3(0, -.015f, .02f)) * ratio);
            var track = MotionPenetrations.ShaftTrack(his, [giving], her, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None, herSkin: skin);
            var plain = MotionPenetrations.ShaftTrack(his, [giving], her, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None);
            var edited = Applied(her, MotionLooks.PartnerOwn(herLayers));
            var worst = 0f;
            var riding = track is { Width: 8, Opening: 7 } && ReferenceEquals(track.Skin, skin) && All(her, i =>
            {
                var at = skin.At(Model(edited, i), index)!.Value;
                var aimed = track.After[i * track.Width + track.Opening];
                worst = Math.Max(worst, Miss(Part(track.After, track.Width, i)[..7], at));
                return Vector3.Distance(aimed.Position, at) < 1e-5f * ratio && Math.Abs(Quaternion.Dot(aimed.Rotation, Model(edited, i)[HerOpening].Rotation)) > 1 - 1e-6f;
            });
            check(riding && worst <= 1e-3f * ratio && plain.Skin == null && plain.Print != track.Print,
                $"penetration skin: at ratio {ratio} his shaft goes through her skin opening ({worst * 1000:F3} mm off), which rides along and the track carries");
            var alone = MotionPenetrations.ShaftTrack(his, [], her, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None, herSkin: skin);
            var bare = MotionPenetrations.ShaftTrack(his, [], her, herLayers, Partner, PenetrationTarget.Vagina, Clip, 1, ratio, CancellationToken.None);
            check(alone is { Width: 7, Opening: -1 } && ReferenceEquals(alone.Skin, skin) && alone.Before.SequenceEqual(bare.Before) && alone.After.SequenceEqual(bare.After) &&
                  alone.Print != bare.Print,
                $"penetration skin: at ratio {ratio} without his giving layer the track still carries her skin opening, and prints it");
        }

        // Her receiving layer, his shaft straight down her canal through a skin opening 4 cm across it from the joint, 3 cm in.
        var skeleton = Her(new Vector3(0, .9f, .1f), new Vector3(0, .3f, 1));
        var clip = HerClip(skeleton);
        var herIndex = MotionEvaluator.Index(skeleton);
        var opening = SkinAt(clip, Model(clip, 0)[HerOpening].Position + new Vector3(.04f, 0, 0), ("iv_omanko", .6f), ("j_kosi", .4f));
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples * 7);
        for (var i = 0; i < clip.Samples; i++)
        {
            var model = Model(clip, i);
            var at = opening.At(model, herIndex)!.Value;
            var inward = PenetrationSolver.Inward(model[HerOpening]);
            for (var k = 0; k < 7; k++)
                samples.Add(new MotionTransform(at + inward * (.03f - .15f + .025f * k), Quaternion.Identity, Vector3.One));
        }
        var points = samples.MoveToImmutable();
        var layer = Layer(Receiving());
        float Apart(MotionClip c, int i) => Vector3.Distance(Model(c, i)[HerLeft].Position, Model(c, i)[HerRight].Position);
        var skinned = Applied(clip, [layer], Set(("m1", new LinkTrack(points, points, clip.Duration, 7, -1, opening))));
        var wider = Enumerable.Range(0, clip.Samples).Select(i => Apart(skinned, i) - Apart(clip, i)).ToArray();
        var pulled = Enumerable.Range(0, clip.Samples).Select(i => Vector3.Distance(Model(skinned, i)[HerOpening].Position, Model(clip, i)[HerOpening].Position)).ToArray();
        check(wider.All(d => MathF.Abs(d - .03f) < 1e-5f) && pulled.All(d => MathF.Abs(d - .01125f) < 1e-5f),
            $"penetration skin: without his giving layer her depth is read in her own skin opening, the sides and the pull as before ({wider.Min() * 100:F4} to {wider.Max() * 100:F4} cm)");
        check(SameRows(Applied(clip, [layer], Set(("m1", new LinkTrack(points, points, clip.Duration, 7)))), clip),
            "penetration skin: with neither her skin nor his aim the depth is read at the joint, 4 cm off the shaft, and nothing opens");
        // The opening he aimed at comes first: one far off opens nothing, her skin opening or not.
        var far = new MotionTransform(new Vector3(1, 0, 0), Quaternion.Identity, Vector3.One);
        ImmutableArray<MotionTransform> aimedFar = [.. Enumerable.Range(0, clip.Samples).SelectMany(i => points.Skip(i * 7).Take(7).Append(far))];
        check(SameRows(Applied(clip, [layer], Set(("m1", new LinkTrack(aimedFar, aimedFar, clip.Duration, 8, 7, opening)))), clip),
            "penetration skin: the opening his shaft aimed at comes before her skin opening");
    }

    /// <summary>LinkTrack.Print with a skin.</summary>
    private static void SkinPrints(Action<bool, string> check)
    {
        ImmutableArray<MotionTransform> samples =
            [.. Enumerable.Range(0, 9).Select(i => new MotionTransform(new Vector3(i * .1f, 1, 0), Q(Vector3.UnitY, i * 5), Vector3.One))];
        ImmutableArray<MotionTransform> before = [.. samples.Take(3)], after = [.. samples.Skip(3).Take(3)];
        var one = SkinPoint.From([new("iv_omanko", 1, new Vector3(.01f, 0, 0))]);
        var other = SkinPoint.From([new("iv_omanko", 1, new Vector3(.02f, 0, 0))]);
        var same = SkinPoint.From([new("iv_omanko", 2, new Vector3(.01f, 0, 0))]);
        check(new LinkTrack(before, after, 2 / 30f, skin: null).Print == "5dc399b598452833" &&
              new LinkTrack(samples, samples, 2 / 30f, 3, 2, null).Print == new LinkTrack(samples, samples, 2 / 30f, 3, 2).Print,
            "penetration skin: a track without a skin prints as before");
        var skinned = new LinkTrack(before, after, 2 / 30f, skin: one);
        check(skinned.Print != "5dc399b598452833" && skinned.Print != new LinkTrack(before, after, 2 / 30f, skin: other).Print &&
              skinned.Print == new LinkTrack(before, after, 2 / 30f, skin: same).Print && ReferenceEquals(skinned.Skin, one),
            "penetration skin: a skin changes the print, two skins print apart, the same content alike");
    }

    /// <summary>PartnerLinks.Plan and the planner with skin openings.</summary>
    private static void SkinPlans(Action<bool, string> check)
    {
        var you = WorkspaceKey.Self;
        var partnerKey = new WorkspaceKey(Partner);
        var hisPlayed = HisClip();
        var spot = Model(hisPlayed, 0)[HisShaft].Position + new Vector3(0, .03f, .09f);
        var herPlayed = HerClip(Her(spot * 1.25f, new Vector3(0, -.2f, 1)));
        var vagina = SkinAt(herPlayed, (spot + new Vector3(0, -.015f, .02f)) * 1.25f);
        var anus = SkinAt(herPlayed, Model(herPlayed, 0)[HerBack].Position + new Vector3(0, -.01f, 0), ("iv_koumon", .7f), ("j_kosi", .3f));
        var herOpenings = new BodyOpenings(vagina, anus);
        var hisOpenings = new BodyOpenings(SkinAt(herPlayed, spot), null);
        var giving = Layer(Giving());
        var receiving = Layer(Receiving() with { Partner = null });
        var his = new TimelineDocument(30, 30, null, [], 1) { Motion = [giving] };
        var hers = new TimelineDocument(30, 30, null, [], 1) { Motion = [receiving] };
        LinkView View(WorkspaceKey key, TimelineDocument doc, MotionClip played, float size, BodyOpenings? openings) =>
            new(key, key.IsSelf ? "You" : "Partner One", Clip, 1, played, doc, false, size, openings);
        var hisView = View(you, his, hisPlayed, 1.25f, hisOpenings);
        var herView = View(partnerKey, hers, herPlayed, 1, herOpenings);

        var (_, givingInputs) = PartnerLinks.Plan(you, giving, hisView, herView, true, true);
        var (_, anusInputs) = PartnerLinks.Plan(you, Layer(Giving() with { Target = PenetrationTarget.Anus }), hisView, herView, true, true);
        var (_, receivingInputs) = PartnerLinks.Plan(partnerKey, receiving, herView, hisView, true, true);
        check(givingInputs is { Follow: LinkFollow.Giving, Target: PenetrationTarget.Vagina } && ReferenceEquals(givingInputs.Skin, vagina) &&
              anusInputs is { Target: PenetrationTarget.Anus } && ReferenceEquals(anusInputs.Skin, anus),
            "penetration skin planner: a giving side's inputs carry the partner's skin opening for its target");
        check(receivingInputs is { Follow: LinkFollow.Receiving, Target: PenetrationTarget.Vagina } && ReferenceEquals(receivingInputs.Skin, vagina),
            "penetration skin planner: a receiving side's inputs carry its own skin opening");
        var unread = PartnerLinks.Plan(you, giving, hisView, herView with { Openings = null }, true, true).Inputs;
        var reread = PartnerLinks.Plan(you, giving, hisView, herView with { Openings = new BodyOpenings(SkinAt(herPlayed, (spot + new Vector3(0, -.015f, .02f)) * 1.25f), anus) },
            true, true).Inputs;
        check(unread is { Skin: null } && !unread.Equals(givingInputs) && reread != null && !ReferenceEquals(reread.Skin, vagina) && reread.Equals(givingInputs) &&
              reread.GetHashCode() == givingInputs!.GetHashCode() &&
              !receivingInputs!.Equals(PartnerLinks.Plan(partnerKey, receiving, herView with { Openings = null }, hisView, true, true).Inputs),
            "penetration skin planner: inputs with and without a skin differ, two of equal skins are equal");

        // The tracks the planner builds: his opening track and the one riding in her shaft track are the same skin opening.
        using var links = new PartnerLinks((_, _) => { }, () => 0);
        var hisSession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        var herSession = new TimelineSession(null, null!, null!, null!, null, null!, null!, null!);
        LinkTarget[] targets =
        [
            new(you, new LinkCandidate(you, "You", Clip, 1, his, false, null), () => hisView, hisSession),
            new(partnerKey, new LinkCandidate(partnerKey, "Partner One", Clip, 1, hers, false, null), () => herView, herSession),
        ];
        links.UpdateViews(targets, true, _ => true);
        for (var until = Environment.TickCount64 + 10_000; (hisSession.LinksBuilding || herSession.LinksBuilding) && Environment.TickCount64 < until;)
        {
            Thread.Sleep(5);
            links.UpdateViews(targets, true, _ => true);
        }
        var aimed = MotionPenetrations.OpeningTrack(herPlayed, MotionLooks.PartnerOwn(hers.Motion), PenetrationTarget.Vagina, vagina, 1 / 1.25f, CancellationToken.None);
        var shaft = MotionPenetrations.ShaftTrack(hisPlayed, his.Motion, herPlayed, hers.Motion, Partner, PenetrationTarget.Vagina, Clip, 1, 1.25f, CancellationToken.None,
            herSkin: vagina);
        var inner = MotionPenetrations.OpeningTrack(herPlayed, MotionLooks.PartnerOwn(hers.Motion), PenetrationTarget.Vagina, vagina, 1 / 1.25f, CancellationToken.None);
        check(hisSession.Links.For("m1") is { } mine && mine.Print == aimed.Print && mine.Print != MotionLinks.Track(herPlayed, MotionLooks.PartnerOwn(hers.Motion), "iv_omanko",
                  1 / 1.25f, CancellationToken.None).Print && mine.Print == inner.Print,
            "penetration skin planner: his giving layer gets the track of her skin opening, as her shaft track runs it");
        check(herSession.Links.For("m1") is { Width: 8, Opening: 7 } theirs && theirs.Print == shaft.Print && ReferenceEquals(theirs.Skin, vagina),
            "penetration skin planner: her receiving layer gets his shaft aimed at her skin opening, carrying it");
        check(!hisSession.LinksBuilding && !herSession.LinksBuilding && !hisSession.LinksAwaitOpenings && !herSession.LinksAwaitOpenings,
            "penetration skin planner: with both tracks built on her skin opening nothing waits");

        // Her body read again (a redraw): both sides count as building until it lands, and neither clip reads as changed meanwhile.
        LinkTarget[] Targets(LinkView mine, LinkView theirs) =>
        [
            new(you, new LinkCandidate(you, "You", Clip, 1, his, false, null), () => mine, hisSession),
            new(partnerKey, new LinkCandidate(partnerKey, "Partner One", Clip, 1, hers, false, null), () => theirs, herSession),
        ];
        void Settle(LinkTarget[] settled)
        {
            links.UpdateViews(settled, true, _ => true);
            for (var until = Environment.TickCount64 + 10_000; (hisSession.LinksBuilding || herSession.LinksBuilding) && Environment.TickCount64 < until;)
            {
                Thread.Sleep(5);
                links.UpdateViews(settled, true, _ => true);
            }
        }
        var aimedTrack = hisSession.Links.For("m1");
        var openedTrack = herSession.Links.For("m1");
        var reading = Targets(hisView, herView with { OpeningsPending = true });
        links.UpdateViews(reading, true, _ => true);
        Thread.Sleep(50);
        links.UpdateViews(reading, true, _ => true);
        check(hisSession.LinksBuilding && herSession.LinksBuilding && hisSession.LinksAwaitOpenings && herSession.LinksAwaitOpenings &&
              ReferenceEquals(hisSession.Links.For("m1"), aimedTrack) && ReferenceEquals(herSession.Links.For("m1"), openedTrack),
            "penetration skin planner: her body being read holds his giving side and her receiving side as building, their tracks standing");
        links.UpdateViews(Targets(hisView with { OpeningsPending = true }, herView), true, _ => true);
        check(!hisSession.LinksBuilding && !herSession.LinksBuilding && !hisSession.LinksAwaitOpenings && !herSession.LinksAwaitOpenings,
            "penetration skin planner: his own body being read holds neither, since neither track reads it");
        for (var update = 0; update < 20; update++)
        {
            Thread.Sleep(5);
            links.UpdateViews(reading, true, _ => true);
        }
        check(hisSession.LinksBuilding && herSession.LinksBuilding, "penetration skin planner: a read that doesn't land keeps them building");
        Settle(Targets(hisView, herView));
        check(!hisSession.LinksBuilding && !herSession.LinksBuilding && !hisSession.LinksAwaitOpenings && !herSession.LinksAwaitOpenings,
            "penetration skin planner: once her body's read lands nothing builds");
        // Her actor hidden in GPose never shows after a redraw: no read starts (the workspace's gate, which only the game runs), so her
        // view keeps her last openings with nothing pending. Such a view holds neither side as building however many updates pass.
        var hidden = Targets(hisView, herView with { Openings = new BodyOpenings(vagina, anus), OpeningsPending = false });
        var held = false;
        for (var update = 0; update < 20; update++)
        {
            Thread.Sleep(2);
            links.UpdateViews(hidden, true, _ => true);
            held |= hisSession.LinksBuilding || herSession.LinksBuilding || hisSession.LinksAwaitOpenings || herSession.LinksAwaitOpenings;
        }
        check(!held && hisSession.Links.For("m1")?.Print == aimed.Print,
            "penetration skin planner: a view with openings and no read pending holds no layer as building, its last openings standing");

        // Tracks built before her body was read wait for the skin: the clip doesn't read as changed until they are built on it.
        Settle(Targets(hisView, herView with { Openings = null }));
        var joint = hisSession.Links.For("m1");
        check(joint != null && joint.Print != aimed.Print && !hisSession.LinksAwaitOpenings, "penetration skin planner: without her body read his track aims at the joint");
        links.UpdateViews(Targets(hisView, herView), true, _ => true);
        var waited = hisSession.LinksAwaitOpenings && herSession.LinksAwaitOpenings;
        Settle(Targets(hisView, herView));
        check(waited && !hisSession.LinksAwaitOpenings && !herSession.LinksAwaitOpenings && hisSession.Links.For("m1")?.Print == aimed.Print,
            "penetration skin planner: a track built without the skin its inputs now carry waits for it, until rebuilt on it");
        // Her layer gone: her body's read holds nothing on her side, while his giving layer still waits for it.
        var bare = hers with { Motion = [] };
        links.UpdateViews(
        [
            new(you, new LinkCandidate(you, "You", Clip, 1, his, false, null), () => hisView, hisSession),
            new(partnerKey, new LinkCandidate(partnerKey, "Partner One", Clip, 1, bare, false, null), () => herView with { Document = bare, OpeningsPending = true },
                herSession),
        ], true, _ => true);
        check(!herSession.LinksBuilding && !herSession.LinksAwaitOpenings && hisSession.LinksBuilding,
            "penetration skin planner: without her layer her body's read holds nothing on her side, and still holds his");
    }

    /// <summary>OpeningMeasure: one read per key, the newest key wins, a failure warns once.</summary>
    private static void Measures(Action<bool, string> check)
    {
        var measure = new OpeningMeasure { Run = read => read() };
        var reads = new List<(OpeningKey Key, TaskCompletionSource<BodyOpenings> Done, CancellationToken Token)>();
        var warned = new List<Exception>();
        Func<CancellationToken, Task<BodyOpenings>> Reader(OpeningKey key) => token =>
        {
            var done = new TaskCompletionSource<BodyOpenings>();
            reads.Add((key, done, token));
            return done.Task;
        };
        var first = new OpeningKey(201, 0x1000, "her-fingerprint");
        measure.Want(first, Reader(first));
        measure.Want(first, Reader(first));
        measure.Poll(warned.Add);
        check(reads.Count == 1 && measure.Current == null && measure.Pending, "opening measure: a key reads once, pending, and nothing shows while it reads");
        var openings = new BodyOpenings(SkinPoint.From([new("iv_omanko", 1, Vector3.Zero)]), null);
        reads[0].Done.SetResult(openings);
        measure.Poll(warned.Add);
        measure.Want(first, Reader(first));
        check(ReferenceEquals(measure.Current, openings) && reads.Count == 1, "opening measure: a finished read shows, and the same key never reads twice");
        check(!measure.Pending, "opening measure: nothing is pending once the read landed");

        // A redraw: the same actor and skeleton, another draw object and redraw count. Until the actor shows the workspace asks for
        // nothing (its gate, which only the game runs); with no new ask nothing is pending however long that takes, and the last openings stand.
        for (var update = 0; update < 5; update++)
            measure.Poll(warned.Add);
        check(reads.Count == 1 && !measure.Pending && ReferenceEquals(measure.Current, openings),
            "opening measure: without a new ask nothing reads, nothing is pending, and the last openings stand");
        var redrawn = first with { Drawn = 0x2000, Redraws = 1 };
        measure.Want(redrawn, Reader(redrawn));
        check(reads.Count == 2 && reads[1].Key == redrawn && measure.Pending && ReferenceEquals(measure.Current, openings),
            "opening measure: once it shows the redraw's read runs, pending, the last openings still standing");
        var reread = new BodyOpenings(SkinPoint.From([new("iv_omanko", 1, new Vector3(.001f, 0, 0))]), null);
        reads[1].Done.SetResult(reread);
        measure.Poll(warned.Add);
        check(ReferenceEquals(measure.Current, reread) && !measure.Pending, "opening measure: the redraw's read replaces them when it lands");

        var again = redrawn with { Redraws = 2 };
        measure.Want(again, Reader(again));
        reads[2].Done.SetException(new IOException("Partner One can't be read."));
        measure.Poll(warned.Add);
        measure.Poll(warned.Add);
        measure.Want(again, Reader(again));
        measure.Poll(warned.Add);
        check(warned.Count == 1 && warned[0].Message == "Partner One can't be read." && reads.Count == 3 && ReferenceEquals(measure.Current, reread) &&
              !measure.Pending,
            "opening measure: a failed re-read warns once, isn't read again for its key, and leaves the last openings");

        // Another actor or skeleton: what showed is another body's.
        var partner = first with { Actor = 202 };
        measure.Want(partner, Reader(partner));
        check(reads.Count == 4 && measure.Current == null && measure.Pending, "opening measure: another actor clears what showed and reads for it");
        var other = partner with { Skeleton = "other-fingerprint" };
        measure.Want(other, Reader(other));
        reads[3].Done.SetResult(openings);
        measure.Poll(warned.Add);
        check(reads.Count == 5 && reads[3].Token.IsCancellationRequested && !reads[4].Token.IsCancellationRequested && measure.Current == null && warned.Count == 1,
            "opening measure: a new key cancels the read running, which never shows");
        reads[4].Done.SetResult(openings);
        measure.Poll(warned.Add);
        var third = other with { Skeleton = "third-fingerprint" };
        measure.Want(third, Reader(third));
        check(measure.Current == null && measure.Pending && reads.Count == 6, "opening measure: another skeleton clears what showed and reads for it");
        reads.Clear();
        measure.Want(other, Reader(other));
        reads[0].Done.SetException(new IOException("Partner One can't be read."));
        measure.Poll(warned.Add);
        check(measure.Current == null && warned.Count == 2 && !measure.Pending, "opening measure: a failed read of a new body shows nothing and warns once");

        // The redraws in the key are the actor's own: another object's leave it, and your posed copy's count your own character's too.
        const int posed = 4601, mine = 4600, stranger = 4602;
        int Key(int? player) => TimelineSession.RedrawsOf(posed, player);
        var (alone, withMine) = (Key(null), Key(mine));
        TimelineSession.Redrawn(stranger);
        var strangerKept = Key(null) == alone && Key(mine) == withMine;
        TimelineSession.Redrawn(posed);
        var ownChanged = Key(null) == alone + 1 && Key(mine) == withMine + 1;
        TimelineSession.Redrawn(mine);
        check(strangerKept && ownChanged && Key(null) == alone + 1 && Key(mine) == withMine + 2 && TimelineSession.RedrawsOf(posed, posed) == Key(null),
            "opening measure: another object's redraw leaves the key, the actor's own changes it, and for your posed copy your own character's does too");

        measure.Drop();
        check(measure.Current == null && !measure.Pending, "opening measure: Drop forgets");
        measure.Want(other, Reader(other));
        check(reads.Count == 2, "opening measure: after Drop a key reads again");
        measure.Drop();
        reads[1].Done.SetResult(openings);
        measure.Poll(warned.Add);
        check(reads[1].Token.IsCancellationRequested && measure.Current == null && warned.Count == 2 && !measure.Pending, "opening measure: Drop cancels the read running");
    }

    /// <summary>A skin point that sits at <paramref name="spot"/> on <paramref name="clip"/>'s first sample, across the opening and both thighs by default.</summary>
    private static SkinPoint SkinAt(MotionClip clip, Vector3 spot, params (string Bone, float Weight)[] bones)
    {
        if (bones.Length == 0)
            bones = [("iv_omanko", .5f), ("j_asi_a_l", .25f), ("j_asi_a_r", .25f)];
        var model = Model(clip, 0);
        var index = MotionEvaluator.Index(clip.Skeleton);
        return SkinPoint.From(bones.Select(bone => new SkinPart(bone.Bone, bone.Weight, Into(model[index[bone.Bone]], spot))))!;
    }

    private static MotionTransform[] RestModel(SkeletonDescription skeleton) =>
        MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);

    /// <summary>A model-space point in the space of a bone at <paramref name="place"/>, scale included.</summary>
    private static Vector3 Into(MotionTransform place, Vector3 point) =>
        Vector3.Transform(point - place.Position, Quaternion.Inverse(Quaternion.Normalize(place.Rotation))) / place.Scale;

    /// <summary>A point in the space of a bone at <paramref name="place"/>, in model space.</summary>
    private static Vector3 Place(MotionTransform place, Vector3 local) => place.Position + Vector3.Transform(local * place.Scale, Quaternion.Normalize(place.Rotation));
}
