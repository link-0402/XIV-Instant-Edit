using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Physics;
using InstantEdit.Services.Skeletons;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Custom hair physics: the rig's chains made into simulators by kind, nodes and cones from the
/// vanilla presets, and collision shapes copied from the race's h0182 physics.
/// </summary>
internal static class HairPhysicsScenarios
{
    public static void Run()
    {
        PathsAndPresets();
        GroupsAndOrder();
        NodesFollowTheRig();
        LongChainsBendLess();
        CollisionsPerKind();
        MissingDonor();
        NoChains();
        BytesRoundTrip();
        TunedChainsAreKept();
        MovedBoneKeepsTuning();
        NodesReachAsFarAsTheirHair();
        SizesSetByHandAreKept();
        GrownSideNodesKeepTheirAnchors();
        NewRefsGetFreshCollisionFlags();
        KindChangeTakesPreset();
        ShapesKeepTuning();
        ShouldersMirrorTheLeft();
        YokeSitsBehindTheBack();
        NoUpperBackNoYoke();
        YokeOnBackAndPonytail();
        NoSkinNoYoke();
        CoincidentBonesGetAnAxis();
        BackChainsAnchorToTheBack();
        SingleBoneBackChainAnchors();
        PonytailHasNoAnchor();
        NeighbouringChainsAreTied();
        BunStandsAlone();
        BunKindChanges();
        BackPresetValues();
        SidePresetValues();
        BunPresetValues();
        OldTuningTakesNewPresets();
        ChestFitFollowsTheSkin();
        ChestShapesReachPastTheSkin();
        SideSimulatorsGetChestShapes();
        SideLocksAnchorToTheBack();
        BackGetsButtShapes();
        PlaneBitClearedOnlyBehindThePlane();
        NoBreastSkinNoChestShape();
        LalafellAndChildrenGetNoBodyShapes();
        ShapesAreRebuilt();
        NoBodyChangesOnlyPresets();
        ExportBytesUnchanged();
        HairFitScenarios();
    }

    // j_kao turned 90 degrees about Y, so parent-space axes differ from model space.
    private static readonly Quaternion KaoRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);

    private static readonly SkeletonBone Kao = new("j_kao", -1, 0,
        new BoneTransform(new(0, 1.5f, 0), KaoRotation, Vector3.One));

    private static readonly string[] Named =
    [
        "backhair_nplane", "hair_capsule_sako_l", "hair_capsule_sako_r",
        "sidehair_nplane", "hair_sphere_kao_l", "sidehair_capsule_sako_l",
        "hair_sphere_kao_r", "sidehair_capsule_sako_r",
    ];

    private static float[] Model(Vector3 position, Quaternion rotation)
        => [position.X, position.Y, position.Z, rotation.X, rotation.Y, rotation.Z, rotation.W, 1, 1, 1];

    /// <summary>A chain of <paramref name="count"/> bones named j_ex_hair_NN_a onwards, from <paramref name="start"/> in steps of <paramref name="step"/>.</summary>
    private static (List<HairSkeletonBoneRequest> Bones, HairSkeletonChainRequest Chain) Chain(
        int number, string kind, Vector3 start, Vector3 step, int count, float tipLength)
    {
        var bones = new List<HairSkeletonBoneRequest>();
        var names = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var name = $"j_ex_hair_{number:D2}_{(char)('a' + i)}";
            var rotation = Quaternion.CreateFromYawPitchRoll(0.3f * (i + 1), -0.4f + i * 0.5f, 0.2f);
            bones.Add(new() { Name = name, Parent = i == 0 ? "j_kao" : names[^1], Model = Model(start + step * i, rotation) });
            names.Add(name);
        }
        var tip = start + step * (count - 1) + Vector3.Normalize(step) * tipLength;
        return (bones, new() { Kind = kind, Bones = names, Tip = [tip.X, tip.Y, tip.Z] });
    }

    private static HairSkeletonRequest Rig(params (List<HairSkeletonBoneRequest> Bones, HairSkeletonChainRequest Chain)[] chains) => new()
    {
        Race = "c0801",
        Bones = chains.SelectMany(chain => chain.Bones).ToList(),
        Chains = chains.Select(chain => chain.Chain).ToList(),
    };

    private static readonly Vector3 Down = new(0, -0.06f, 0);

    /// <summary>Bangs, a side chain at X = +0.06, one at X = -0.06 and a back chain, two bones each.</summary>
    private static HairSkeletonRequest FourKinds() => Rig(
        Chain(1, "bangs", new(0, 1.62f, 0.08f), Down, 2, 0.06f),
        Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f),
        Chain(3, "side", new(-0.06f, 1.6f, 0), Down, 2, 0.06f),
        Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f));

    /// <summary>Every named shape and one the hair doesn't use, each with its own values.</summary>
    private static PhybFile Donor(params string[] without)
    {
        var donor = new PhybFile();
        var radius = 0.01f;
        foreach (var name in Named.Append("kubi_extra").Where(name => !without.Contains(name)))
        {
            radius += 0.01f;
            if (name.Contains("nplane"))
                donor.Collision.NormalPlanes.Add(new() { Name = PhybName.From(name), Bone = PhybName.From("j_kao"), Normal = Vector3.UnitZ, Thickness = radius });
            else if (name.Contains("capsule"))
                donor.Collision.Capsules.Add(new()
                {
                    Name = PhybName.From(name), StartBone = PhybName.From("j_sebo_c"), EndBone = PhybName.From("j_kubi"),
                    EndOffset = Vector3.UnitY, Radius = radius,
                });
            else
                donor.Collision.Spheres.Add(new() { Name = PhybName.From(name), Bone = PhybName.From("j_kao"), Thickness = radius });
        }
        return donor;
    }

    private static PhybFile Build(HairSkeletonRequest rig, PhybFile? donor, List<string>? notes = null, PhybFile? previous = null,
        IReadOnlyDictionary<string, string>? kinds = null, HairBody? body = null, int? version = HairPhysicsPresets.Version)
        => HairPhysicsBuilder.Build(rig, HairSkeletonLayout.Bones(rig, Kao), donor, previous, version, notes ?? [], kinds, body);

    /// <summary>The file as the next export reads it from the mod.</summary>
    private static PhybFile Reread(PhybFile file) => PhybFile.Parse(file.ToBytes());

    private static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-5f;

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-5f;

    private static float Radians(float degrees) => degrees * MathF.PI / 180f;

    private static void PathsAndPresets()
    {
        Require(HairPhysicsBuilder.PhysicsPath(801, 4321) == "chara/human/c0801/skeleton/hair/h4321/phy_c0801h4321.phyb" &&
                HairPhysicsPresets.DonorPath(1401) == "chara/human/c1401/skeleton/hair/h0182/phy_c1401h0182.phyb",
            "Hair physics: the file and donor paths");
        Require(HairPhysicsPresets.For("ponytail") is { Dampening: 0.05f, Friction: 0.5f, ReferenceLength: 0.40f, Root.Radius: 0.02f, Middle.GravityScale: 0.25f, Tip.GravityScale: 0.2f },
            "Hair physics: the ponytail preset is the table's");
        Require(HairPhysicsPresets.Group("bangs", true) == 3 && HairPhysicsPresets.Group("ponytail", false) == 23 &&
                HairPhysicsPresets.Group("side", true) == 24 && HairPhysicsPresets.Group("side", false) == 25,
            "Hair physics: groups by kind and side");
        Require(HairPhysicsPresets.Shapes("bangs", true).Count == 0 &&
                HairPhysicsPresets.Shapes("side", false).SequenceEqual(["sidehair_nplane", "hair_sphere_kao_r", "sidehair_capsule_sako_r"]),
            "Hair physics: shapes by kind and side");
        Reject(() => HairPhysicsPresets.For("tail"), "Hair physics: an unknown kind has no preset");
    }

    private static void GroupsAndOrder()
    {
        var file = Build(FourKinds(), Donor());
        Require(file.Simulators.Select(s => (int)s.Group).SequenceEqual([3, 23, 24, 25]) &&
                file.Simulators.All(s => s.Chains.Count == 1),
            "Hair physics: bangs, back, left and right side simulators in that order, one chain each");
        Require(file.Simulators[2].Chains[0].Nodes[0].Bone.Text == "j_ex_hair_02_a" &&
                file.Simulators[3].Chains[0].Nodes[0].Bone.Text == "j_ex_hair_03_a",
            "Hair physics: the side chain at +X is left, the one at -X right");
        var defaults = new PhybSimulator();
        Require(file.Simulators.All(s => s.Gravity == defaults.Gravity && s.Flags == defaults.Flags &&
                                         s.ConstraintLoop == defaults.ConstraintLoop && s.CollisionLoop == defaults.CollisionLoop),
            "Hair physics: simulators keep the vanilla scalars");
    }

    private static void NodesFollowTheRig()
    {
        var rig = Rig(Chain(1, "back", new(0, 1.6f, -0.08f), Down, 3, 0.06f));
        var bones = HairSkeletonLayout.Bones(rig, Kao);
        var model = HairSkeletonLayout.ModelSpace(bones);
        var chain = HairPhysicsBuilder.Build(rig, bones, Donor(), null, null, new List<string>()).Simulators.Single().Chains.Single();
        Require(chain.Nodes.Select(n => n.Bone.Text).SequenceEqual(["j_ex_hair_01_a", "j_ex_hair_01_b", "j_ex_hair_01_c", ""]),
            "Hair physics: one node per bone, then an unnamed tip");
        Require(Near(chain.Nodes[0].ConeAxisOffset, Vector3.Transform(-Vector3.UnitY, Quaternion.Conjugate(KaoRotation))),
            "Hair physics: the root's axis points to the next bone in j_kao's space");
        Require(Near(chain.Nodes[1].ConeAxisOffset, Vector3.Transform(-Vector3.UnitY, Quaternion.Conjugate(model[1].Rotation))),
            "Hair physics: a middle node's axis points to the next bone in its parent's space");
        Require(Near(chain.Nodes[2].ConeAxisOffset, Vector3.Transform(-Vector3.UnitY, Quaternion.Conjugate(model[2].Rotation))),
            "Hair physics: the last bone's axis points to the tip");
        Require(Near(chain.LastBoneOffset.Length(), 0.06f) &&
                Near(chain.LastBoneOffset, Vector3.Transform(Down, Quaternion.Conjugate(model[3].Rotation))),
            "Hair physics: the tip is 6 cm off the last bone, in its space");
        Require(chain.Nodes[3].ConeAxisOffset == Vector3.UnitX && chain.Nodes[3].ConeMaxAngle == MathF.PI,
            "Hair physics: the tip's axis is +X with a 180 degree cone");
        Require(chain.Dampening == 0.05f && Near(chain.Nodes[0].ConeMaxAngle, Radians(40)) && chain.Nodes[1].Radius == 0.005f &&
                chain.MaxSpeed == 4 && chain.Friction == 0 && chain.CollisionDampening == 0 && chain.RepulsionStrength == 1 && chain.Type == 0,
            "Hair physics: the back preset's values");
    }

    private static void LongChainsBendLess()
    {
        var steep = Build(Rig(Chain(1, "back", new(0, 1.6f, -0.08f), new(0, -0.2f, 0), 2, 0.4f)), Donor());
        var nodes = steep.Simulators[0].Chains[0].Nodes;
        Require(Near(nodes[0].ConeMaxAngle, Radians(20)) && Near(nodes[1].ConeMaxAngle, Radians(20)) && nodes[2].ConeMaxAngle == MathF.PI,
            "Hair physics: a 0.6 m back chain has half the cones (20 degrees)");
        var shortChain = Build(Rig(Chain(1, "back", new(0, 1.6f, -0.08f), new(0, -0.1f, 0), 2, 0.1f)), Donor());
        Require(Near(shortChain.Simulators[0].Chains[0].Nodes[0].ConeMaxAngle, Radians(40)),
            "Hair physics: a 0.2 m back chain keeps 40 degrees");
        var tail = Build(Rig(Chain(1, "ponytail", new(0, 1.6f, -0.08f), new(0, -0.2f, 0), 3, 0.4f)), Donor()).Simulators[0].Chains[0];
        Require(tail.Nodes.SkipLast(1).All(n => Near(n.ConeMaxAngle, Radians(90))) && tail.Nodes[^1].ConeMaxAngle == MathF.PI &&
                tail.Dampening == 0.05f && tail.Friction == 0.5f,
            "Hair physics: a long ponytail's bones keep 90 degrees, with its dampening and friction");
    }

    private static void CollisionsPerKind()
    {
        var donor = Donor();
        var file = Build(FourKinds(), donor);
        var left = file.Simulators[2];
        Require(left.Collisions.Select(c => c.Name.Text).SequenceEqual(["sidehair_nplane", "hair_sphere_kao_l", "sidehair_capsule_sako_l"]) &&
                left.Collisions.All(c => c.Type == PhybCollisionType.Outside),
            "Hair physics: the left side collides with its own three shapes, from outside");
        Require(left.Chains[0].Nodes.All(n => n.CollisionFlags == 7 && n.ContinuousCollisionFlags == 0),
            "Hair physics: every left side node collides with all three");
        Require(file.Simulators[0].Collisions.Count == 0 && file.Simulators[0].Chains[0].Nodes.All(n => n.CollisionFlags == 0),
            "Hair physics: bangs collide with nothing");
        var names = file.Collision.Names.Select(n => n.Text).ToList();
        Require(names.Count == Named.Length && names.ToHashSet().SetEquals(Named) && !names.Contains("kubi_extra"),
            "Hair physics: the file holds each named shape once and nothing else");
        Require(file.Collision.Capsules.All(c => donor.Collision.Capsules.Any(d => d.Name.Equals(c.Name) && d.Radius == c.Radius && !ReferenceEquals(d, c))),
            "Hair physics: shapes are copies with the donor's values");
        Require(file.DataType == 3 && file.Version == PhybFile.CurrentVersion && file.Extension is null,
            "Hair physics: a file with shapes has data type 3");
    }

    private static void MissingDonor()
    {
        var notes = new List<string>();
        var file = Build(FourKinds(), null, notes);
        Require(file.Simulators.All(s => s.Collisions.Count == 0 && s.Chains.All(c => c.Nodes.All(n => n.CollisionFlags == 0))) &&
                file.Collision.IsEmpty && file.DataType == 2 && notes.Count == 0,
            "Hair physics: without a donor nothing collides, data type 2, no note");
        file = Build(FourKinds(), Donor("hair_sphere_kao_l"), notes);
        var left = file.Simulators[2];
        Require(left.Collisions.Select(c => c.Name.Text).SequenceEqual(["sidehair_nplane", "sidehair_capsule_sako_l"]) &&
                left.Chains[0].Nodes.All(n => n.CollisionFlags == 3),
            "Hair physics: a shape the donor lacks is left out with its ref");
        Require(notes is [var note] && note.Contains("hair_sphere_kao_l", StringComparison.Ordinal),
            "Hair physics: the missing shape is noted once");
    }

    private static void NoChains()
    {
        var rig = Rig(Chain(1, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f));
        rig.Chains = null;
        var none = Build(rig, Donor());
        rig.Chains = [];
        var empty = Build(rig, Donor());
        Require(none is { Version: 0, DataType: 0, Simulators.Count: 0 } && empty is { Version: 0, DataType: 0 },
            "Hair physics: a rig without chains turns physics off");
    }

    private static void BytesRoundTrip()
    {
        var file = Build(FourKinds(), Donor());
        var parsed = PhybFile.Parse(file.ToBytes());
        static IEnumerable<string> Names(PhybFile f) => f.Simulators.SelectMany(s => s.Chains).SelectMany(c => c.Nodes).Select(n => n.Bone.Text);
        static IEnumerable<uint> Flags(PhybFile f) => f.Simulators.SelectMany(s => s.Chains).SelectMany(c => c.Nodes).Select(n => n.CollisionFlags);
        Require(parsed.Simulators.Count == 4 && parsed.Simulators.Select(s => s.Group).SequenceEqual(file.Simulators.Select(s => s.Group)) &&
                Names(parsed).SequenceEqual(Names(file)) && Flags(parsed).SequenceEqual(Flags(file)) && parsed.DataType == 3,
            "Hair physics: the file reads back with its simulators, nodes and flags");
    }

    private static void TunedChainsAreKept()
    {
        var back = Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f);
        var first = Build(Rig(back), Donor());
        var tuned = first.Simulators.Single();
        tuned.Chains[0].Dampening = 0.3f;
        tuned.Chains[0].Nodes[^1].Radius = 0.05f;
        tuned.Gravity = new(0, -5, 0);
        tuned.Chains[0].Nodes[0].CollisionFlags = 5;
        var notes = new List<string>();
        var file = Build(Rig(back, Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f)), Donor(), notes, Reread(first));
        var kept = file.Simulators[0];
        Require(kept.Group == 23 && kept.Chains[0].Dampening == 0.3f && kept.Chains[0].Nodes[^1].Radius == 0.05f &&
                kept.Gravity == new Vector3(0, -5, 0),
            "Hair physics: a re-export keeps the back chain's dampening, tip radius and gravity");
        Require(kept.Chains[0].Nodes[0].CollisionFlags == 5,
            "Hair physics: collision bits are kept when the shapes are the same");
        var added = file.Simulators[1];
        Require(added.Group == 24 && added.Chains[0].Dampening == 0.1f && added.Chains[0].Nodes[0].Radius == 0.01f &&
                added.Gravity == new PhybSimulator().Gravity,
            "Hair physics: a new side chain gets its preset");
        Require(notes is ["Kept your physics settings for 1 of 2 chains."],
            "Hair physics: the re-export notes how many chains kept their settings");
    }

    private static void MovedBoneKeepsTuning()
    {
        var back = Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f);
        var first = Build(Rig(back), Donor());
        first.Simulators[0].Chains[0].Dampening = 0.3f;
        var oldAxis = first.Simulators[0].Chains[0].Nodes[0].ConeAxisOffset;
        back.Bones[1].Model![0] += 0.02f;
        var chain = Build(Rig(back), Donor(), null, Reread(first)).Simulators[0].Chains[0];
        Require(chain.Dampening == 0.3f && Vector3.Dot(chain.Nodes[0].ConeAxisOffset, oldAxis) < 0.9999f,
            "Hair physics: a moved bone keeps the chain's tuning but gets a new axis");
        var fresh = Build(Rig(back), Donor()).Simulators[0].Chains[0];
        Require(Near(chain.LastBoneOffset, fresh.LastBoneOffset),
            "Hair physics: a moved bone gets the rig's tip offset");
    }

    /// <summary>
    /// A back chain of three bones 4.5 cm off the donor's back plane, whose hair reaches <paramref name="reach"/> past it. The plane sits on
    /// j_kao, 2 cm thick, so the chain has 2.5 cm of room.
    /// </summary>
    private static HairSkeletonRequest Reaching(params float[]? reach)
    {
        var back = Chain(4, "back", new(0.045f, 1.6f, 0), Down, 3, 0.06f);
        back.Chain.Reach = reach;
        return Rig(back);
    }

    private static PhybFile PlaneDonor() => Donor("hair_capsule_sako_l", "hair_capsule_sako_r");

    private static float[] NodeRadii(PhybFile file) => [.. file.Simulators.Single().Chains.Single().Nodes.Select(node => node.Radius)];

    private static bool Same(float[] a, params float[] b) => a.Length == b.Length && a.Zip(b).All(pair => Near(pair.First, pair.Second));

    private static void NodesReachAsFarAsTheirHair()
    {
        var body = new HairBody(Rest(), [], []);
        Require(HairSkeletonRequest.Validate(Reaching(0.02f, 0.012f, 0.05f, 0.001f)) is null &&
                HairSkeletonRequest.Validate(Reaching(0.02f, 0.012f, 0.05f)) == ResultCode.InvalidHairSkeleton &&
                HairSkeletonRequest.Validate(Reaching(0.02f, float.NaN, 0.05f, 0.001f)) == ResultCode.InvalidHairSkeleton,
            "Hair reach: a chain sends one per bone and one for its tip, all of them numbers");
        Require(Same(NodeRadii(Build(Reaching(0.02f, 0.012f, 0.05f, 0.001f), PlaneDonor(), body: body)), 0.01f, 0.012f, 0.025f, 0.005f),
            "Hair reach: a node is as big as its hair reaches, no bigger than its room at rest, no smaller than its preset, and the root keeps its own");
        Require(Same(NodeRadii(Build(Reaching(null), PlaneDonor(), body: body)), 0.01f, 0.005f, 0.005f, 0.005f) &&
                Same(NodeRadii(Build(Reaching(0.02f, 0.012f, 0.05f, 0.001f), PlaneDonor())), 0.01f, 0.005f, 0.005f, 0.005f),
            "Hair reach: without a reach, or without a body to tell the room, nodes keep their presets");
        // The donor's shoulders are on bones this body lacks: no telling how near they are.
        Require(Same(NodeRadii(Build(Reaching(0.02f, 0.012f, 0.05f, 0.001f), Donor(), body: body)), 0.01f, 0.005f, 0.005f, 0.005f),
            "Hair reach: a node beside a shape that can't be placed keeps its preset");
        // The room beside each kind of shape, from a point 10 cm in front of the bone.
        var rest = new Dictionary<string, PhysicsFrame>(StringComparer.Ordinal) { ["j_kao"] = PhysicsFrame.Rest(new(0, 1.5f, 0), Quaternion.Identity) };
        var kao = PhybName.From("j_kao");
        var shapes = new PhybCollision();
        shapes.Spheres.Add(new() { Name = PhybName.From("ball"), Bone = kao, Thickness = 0.03f });
        shapes.Capsules.Add(new() { Name = PhybName.From("capsule"), StartBone = kao, EndBone = kao, StartOffset = new(-0.1f, 0, 0.05f), EndOffset = new(0.1f, 0, 0.05f), Radius = 0.02f });
        shapes.NormalPlanes.Add(new() { Name = PhybName.From("plane"), Bone = kao, Offset = new(0, 0, 0.12f), Normal = new(0, 0, 10) });
        shapes.Ellipsoids.Add(new() { Name = PhybName.From("egg"), Bone = kao, Radius = 0.08f, Offset1 = new(1, 0, 0), Offset2 = new(0, 1, 0), Offset3 = new(0, 0, 0.5f) });
        float Room(string name)
        {
            var simulator = new PhybSimulator();
            simulator.Collisions.Add(new() { Name = PhybName.From("another") });
            simulator.Collisions.Add(new() { Name = PhybName.From(name) });
            return HairBodyShapes.Room(shapes, simulator, new PhybNode { CollisionFlags = 2 }, new(0, 1.5f, 0.1f), rest);
        }
        Require(Near(Room("ball"), 0.07f) && Near(Room("capsule"), 0.03f) && Near(Room("plane"), -0.02f) && Near(Room("egg"), 0.06f) && Room("none") == 0,
            "Hair reach: the room beside a ball, a capsule, a plane it rests behind and an ellipsoid, counting only the shapes it collides with");
    }

    private static void SizesSetByHandAreKept()
    {
        var body = new HairBody(Rest(), [], []);
        var radii = new Dictionary<string, float[]>();
        PhybFile Export(HairSkeletonRequest rig, PhybFile? previous, IReadOnlyDictionary<string, float[]>? recorded)
        {
            radii = [];
            return HairPhysicsBuilder.Build(rig, HairSkeletonLayout.Bones(rig, Kao), PlaneDonor(), previous, HairPhysicsPresets.Version, [], null, body, recorded, radii);
        }
        var first = Export(Reaching(0, 0.012f, 0.02f, 0.015f), null, null);
        var recorded = radii;
        Require(recorded.Keys.SequenceEqual(["j_ex_hair_04_a"]) && Same(recorded["j_ex_hair_04_a"], NodeRadii(first)), "Hair reach: the sizes are handed over for the record");
        first.Simulators[0].Chains[0].Nodes[2].Radius = 0.017f;
        first.Simulators[0].Chains[0].Nodes[3].Radius = 0.005f;
        var second = Export(Reaching(0, 0.02f, 0.01f, 0.01f), Reread(first), recorded);
        Require(Same(NodeRadii(second), 0.01f, 0.02f, 0.017f, 0.005f),
            "Hair reach: a re-export measures its own sizes again and keeps those set by hand, also one set back to the preset");
        Require(Same(NodeRadii(Export(Reaching(0, 0.02f, 0.01f, 0.01f), Reread(second), radii)), 0.01f, 0.02f, 0.017f, 0.005f),
            "Hair reach: and so does the export after it");
        // A file from before sizes were recorded had the presets'.
        var older = Export(Reaching(null), null, null);
        older.Simulators[0].Chains[0].Nodes[1].Radius = 0.008f;
        Require(Same(NodeRadii(Export(Reaching(0, 0.02f, 0.02f, 0.01f), Reread(older), null)), 0.01f, 0.008f, 0.02f, 0.01f),
            "Hair reach: without a record, a size other than the preset's counts as set by hand");
    }

    private static void GrownSideNodesKeepTheirAnchors()
    {
        // The middle node rests straight in front of the left chest shape's centre, about 3.1 cm off it.
        var left = Chain(2, "side", new(0.142f, 1.399f, 0.158f), Down, 2, 0.06f);
        left.Chain.Reach = [0.05f, 0.05f, 0.05f];
        var side = Build(Rig(left), Donor("sidehair_capsule_sako_l"), body: Chest()).Simulators.Single();
        var nodes = side.Chains.Single().Nodes;
        Require(nodes[1].Radius is > 0.025f and < 0.027f && nodes[2].Radius == HairPhysicsPresets.MaxRadius,
            $"Hair reach: a side node beside the chest leaves its anchor's clearance free ({nodes[1].Radius}, {nodes[2].Radius})");
        var tip = left.Chain.Tip!;
        Require(Vector3.Distance(Anchored(side.Attracts[0]), new(0.142f, 1.339f, 0.158f)) < 1e-5f &&
                Vector3.Distance(Anchored(side.Attracts[1]), new(tip[0], tip[1], tip[2])) < 1e-5f,
            "Hair reach: a grown side node's anchor stays at its rest place");
    }

    private static void NewRefsGetFreshCollisionFlags()
    {
        var rig = Rig(Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f));
        var first = Build(rig, null);
        first.Simulators[0].Chains[0].Dampening = 0.3f;
        var chain = Build(rig, Donor(), null, Reread(first)).Simulators[0].Chains[0];
        Require(chain.Dampening == 0.3f && chain.Nodes.All(n => n.CollisionFlags == 7 && n.ContinuousCollisionFlags == 0),
            "Hair physics: a re-export with new shapes keeps the tuning but collides with all three");
    }

    private static void KindChangeTakesPreset()
    {
        var hair = Chain(1, "bangs", new(0.06f, 1.6f, 0), Down, 2, 0.06f);
        var first = Build(Rig(hair), Donor());
        first.Simulators[0].Chains[0].Dampening = 0.3f;
        hair.Chain.Kind = "side";
        var notes = new List<string>();
        var file = Build(Rig(hair), Donor(), notes, Reread(first));
        Require(file.Simulators.Single() is { Group: 24 } side && side.Chains[0].Dampening == 0.1f && notes.Count == 0,
            "Hair physics: bangs made side hair get the side preset, without a note");

        // Back and ponytail share group 23, so only the recorded kinds tell them apart.
        var back = Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f);
        var tuned = Build(Rig(back), Donor());
        tuned.Simulators[0].Chains[0].Dampening = 0.3f;
        var kinds = new Dictionary<string, string> { ["j_ex_hair_04_a"] = "back" };
        back.Chain.Kind = "ponytail";
        notes.Clear();
        var ponytail = Build(Rig(back), Donor(), notes, Reread(tuned), kinds).Simulators.Single();
        Require(ponytail.Group == 23 && ponytail.Chains[0].Dampening == 0.05f && notes.Count == 0,
            "Hair physics: a back chain made a ponytail gets the ponytail preset, without a note");
        Require(Build(Rig(back), Donor(), null, Reread(tuned)).Simulators[0].Chains[0].Dampening == 0.3f,
            "Hair physics: without recorded kinds a chain in the same group keeps its tuning");
        back.Chain.Kind = "back";
        Require(Build(Rig(back), Donor(), null, Reread(tuned), kinds).Simulators[0].Chains[0].Dampening == 0.3f,
            "Hair physics: a back chain recorded as back keeps its tuning");
    }

    private static void ShapesKeepTuning()
    {
        var rig = Rig(Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f), Chain(3, "side", new(-0.06f, 1.6f, 0), Down, 2, 0.06f));
        var first = Build(rig, Donor());
        first.Collision.Capsules.Single(c => c.Name.Text == "sidehair_capsule_sako_l").Radius = 0.2f;
        var right = first.Collision.Capsules.Single(c => c.Name.Text == "sidehair_capsule_sako_r");
        first.Collision.Capsules.Remove(right);
        first.Collision.Spheres.Add(new() { Name = right.Name, Bone = PhybName.From("j_kao"), Thickness = 0.3f });
        var file = Build(rig, Donor(), null, Reread(first));
        Require(file.Collision.Capsules.Single(c => c.Name.Text == "sidehair_capsule_sako_l").Radius == 0.2f,
            "Hair physics: a re-export keeps a tuned shape");
        Require(file.Collision.Capsules.Single(c => c.Name.Text == "sidehair_capsule_sako_r").Radius == right.Radius &&
                file.Collision.Spheres.All(s => s.Name.Text != right.Name.Text),
            "Hair physics: a previous shape of another type doesn't replace the donor's");
        var back = Rig(Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f));
        var tuned = Build(back, Donor());
        tuned.Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_l").Radius = 0.2f;
        var again = Build(back, Donor(), null, Reread(tuned));
        Require(again.Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_l").Radius ==
                Donor().Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_l").Radius,
            "Hair physics: a re-export takes the back shoulders from the game's file, not the previous one");
    }

    /// <summary>
    /// <see cref="Rest"/> with the shoulders, upper arms and upper back. <c>j_sako_r</c> and <c>j_ude_a_r</c> are turned half round
    /// Y against their left twins, as the game's are, so the same local offsets don't mirror.
    /// </summary>
    private static Dictionary<string, PhysicsFrame> ShoulderRest()
    {
        var rest = Rest();
        var round = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        rest["j_sebo_c"] = PhysicsFrame.Rest(new(0, 1.24f, -0.02f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f));
        rest["j_sako_l"] = PhysicsFrame.Rest(new(0.06f, 1.26f, -0.01f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f));
        rest["j_sako_r"] = PhysicsFrame.Rest(new(-0.06f, 1.26f, -0.01f), round * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.3f));
        rest["j_ude_a_l"] = PhysicsFrame.Rest(new(0.16f, 1.25f, -0.02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.2f));
        rest["j_ude_a_r"] = PhysicsFrame.Rest(new(-0.16f, 1.25f, -0.02f), round * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.2f));
        return rest;
    }

    /// <summary><see cref="Donor"/> with h0182's c0801 back shoulder capsules, on the shoulder and upper arm bones.</summary>
    private static PhybFile ShoulderDonor()
    {
        var donor = Donor();
        foreach (var capsule in donor.Collision.Capsules.Where(c => c.Name.Text.StartsWith("hair_capsule_sako_", StringComparison.Ordinal)))
        {
            var side = capsule.Name.Text[^1];
            capsule.StartBone = PhybName.From($"j_sako_{side}");
            capsule.EndBone = PhybName.From($"j_ude_a_{side}");
            capsule.StartOffset = side == 'l' ? new(0.03f, 0.02f, 0.02f) : new(0, 0.02f, 0.02f);
            capsule.EndOffset = side == 'l' ? new(-0.01f, -0.02f, 0) : new(0, -0.02f, 0);
            capsule.Radius = 0.07f;
        }
        return donor;
    }

    private static void ShouldersMirrorTheLeft()
    {
        var rig = Rig(Chain(4, "back", new(0, 1.6f, -0.08f), Down, 3, 0.06f));
        var rest = ShoulderRest();
        var yoke = new PhybCapsule
        {
            Name = PhybName.From("hair_yoke"), StartBone = PhybName.From("j_sebo_c"), EndBone = PhybName.From("j_sebo_c"),
            StartOffset = new(-0.14f, 0, -0.03f), EndOffset = new(0.14f, 0, -0.03f), Radius = 0.048f,
        };
        var file = Build(rig, ShoulderDonor(), body: new HairBody(rest, [], [], yoke));
        var left = file.Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_l");
        var right = file.Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_r");
        static Vector3 Mirror(Vector3 v) => new(-v.X, v.Y, v.Z);
        Require(right.StartBone.Text == "j_sako_r" && right.EndBone.Text == "j_ude_a_r" && right.Radius == left.Radius &&
                Near(rest["j_sako_r"].Place(right.StartOffset), Mirror(rest["j_sako_l"].Place(left.StartOffset))) &&
                Near(rest["j_ude_a_r"].Place(right.EndOffset), Mirror(rest["j_ude_a_l"].Place(left.EndOffset))),
            "Hair physics: the right back shoulder is the left one mirrored");
        var plain = Build(rig, ShoulderDonor());
        Require(plain.Collision.Capsules.Single(c => c.Name.Text == "hair_capsule_sako_r").StartOffset == new Vector3(0, 0.02f, 0.02f),
            "Hair physics: without a body the donor's right shoulder is copied");
        // Mirrored shoulders with nothing between them let the back hair slide into a seam (seen in game, 2026-11-13).
        Require(Build(rig, ShoulderDonor(), body: new HairBody(rest, [], [])).Collision.Capsules
                .Single(c => c.Name.Text == "hair_capsule_sako_r").StartOffset == new Vector3(0, 0.02f, 0.02f),
            "Hair physics: without a back yoke the donor's right shoulder is copied");
        var noBone = ShoulderRest();
        noBone.Remove("j_ude_a_r");
        Require(Build(rig, ShoulderDonor(), body: new HairBody(noBone, [], [], yoke)).Collision.Capsules
                .Single(c => c.Name.Text == "hair_capsule_sako_r").StartOffset == new Vector3(0, 0.02f, 0.02f),
            "Hair physics: a body without the right arm bones keeps the donor's right shoulder");
    }

    private static void YokeSitsBehindTheBack()
    {
        var rest = ShoulderRest();
        // The upper back: a 10 cm ball of skin 9 cm behind the spine at shoulder height.
        var body = SkinBody(rest, ("j_sebo_c", ["j_sebo_c"], rest["j_sebo_c"].ToLocal(new(0, 1.26f, -0.09f)), 0.1f, 2000));
        var notes = new List<string>();
        var yoke = HairBodyFit.Yoke(body, rest, notes)!;
        var height = (rest["j_sako_l"].Position.Y + rest["j_sako_r"].Position.Y) / 2;
        var back = body.Points.Where(p => MathF.Abs(p.X) <= 0.14f && MathF.Abs(p.Y - height) <= 0.02f).Min(p => p.Z);
        var start = rest["j_sebo_c"].Place(yoke.StartOffset);
        var end = rest["j_sebo_c"].Place(yoke.EndOffset);
        Require(yoke.Name.Text == "hair_yoke" && yoke.StartBone.Text == "j_sebo_c" && yoke.EndBone.Text == "j_sebo_c" && Near(yoke.Radius, 0.048f) &&
                Near(start, new(-0.14f, height, back + 0.033f)) && Near(end, new(0.14f, height, back + 0.033f)) && notes.Count == 0,
            "Hair physics: the yoke lies across the shoulders, its back 1.5 cm behind the back skin");
    }

    private static void NoUpperBackNoYoke()
    {
        var rest = ShoulderRest();
        var body = SkinBody(rest, ("j_kosi", ["j_kosi"], Vector3.Zero, 0.1f, 200));
        var notes = new List<string>();
        Require(HairBodyFit.Yoke(body, rest, notes) is null &&
                notes.SequenceEqual(["No upper back found on your character, so back hair won't collide with it."]),
            "Hair physics: a body without upper back skin gets no yoke and a note");
        var noSebo = ShoulderRest();
        noSebo.Remove("j_sebo_c");
        notes.Clear();
        Require(HairBodyFit.Yoke(body, noSebo, notes) is null && notes.Count == 0, "Hair physics: without j_sebo_c there's no yoke");
    }

    private static void YokeOnBackAndPonytail()
    {
        var rig = Rig(Chain(4, "back", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f), Chain(5, "ponytail", new(0, 1.65f, -0.1f), Down, 3, 0.06f),
            Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f), Chain(1, "bangs", new(0, 1.62f, 0.08f), Down, 2, 0.06f));
        var yoke = new PhybCapsule
        {
            Name = PhybName.From("hair_yoke"), StartBone = PhybName.From("j_sebo_c"), EndBone = PhybName.From("j_sebo_c"),
            StartOffset = new(-0.14f, 0, -0.03f), EndOffset = new(0.14f, 0, -0.03f), Radius = 0.048f,
        };
        var file = Reread(Build(rig, Donor(), body: new HairBody(ShoulderRest(), Chest().Chest, Butt(), yoke)));
        var back = file.Simulators.Single(s => s.Group == 23 && s.Attracts.Count > 0);
        var tail = file.Simulators.Single(s => s.Group == 23 && s.Attracts.Count == 0);
        Require(back.Collisions.Select(c => c.Name.Text).SequenceEqual(["backhair_nplane", "hair_capsule_sako_l", "hair_capsule_sako_r", "hair_shiri_l", "hair_shiri_r", "hair_yoke"]) &&
                tail.Collisions.Select(c => c.Name.Text).SequenceEqual(["backhair_nplane", "hair_capsule_sako_l", "hair_capsule_sako_r", "hair_yoke"]),
            "Hair physics: back hair and ponytails collide with the yoke after their other shapes");
        Require(Bits(back).SequenceEqual([7u, 63u, 63u, 63u]) && Bits(tail).SequenceEqual([7u, 15u, 15u, 15u]),
            "Hair physics: every node but the root collides with the yoke");
        Require(file.Collision.Capsules.Count(c => c.Name.Text == "hair_yoke") == 1 &&
                file.Simulators.Where(s => s.Group is 3 or 24 or 25).All(s => s.Collisions.All(c => c.Name.Text != "hair_yoke")),
            "Hair physics: the file holds the yoke once, and side hair and bangs don't use it");
    }

    private static void NoSkinNoYoke()
    {
        var file = Build(FourKinds(), Donor(), body: new HairBody(ShoulderRest(), [], []));
        Require(file.Collision.Capsules.All(c => c.Name.Text != "hair_yoke"), "Hair physics: a race without a measured body gets no yoke");
    }

    private static void CoincidentBonesGetAnAxis()
    {
        // Validation refuses these rigs; the builder still never writes a NaN or arbitrary axis.
        // On j_kao's own position the two bones' model positions are exactly equal; 0.1 µm apart they are not.
        foreach (var (offset, label) in new[] { (0f, "on"), (1e-7f, "0.1 µm from") })
        {
            var start = Kao.Reference.Position;
            var rig = Rig(Chain(4, "back", start, Down, 2, 0.06f));
            rig.Bones![1].Model = Model(start + new Vector3(0, offset, 0), Quaternion.Identity);
            var nodes = Build(rig, Donor()).Simulators[0].Chains[0].Nodes;
            Require(nodes[0].ConeAxisOffset == Vector3.UnitX && nodes.All(n => float.IsFinite(n.ConeAxisOffset.Length())),
                $"Hair physics: a bone {label} the one before gets the +X axis");
        }
    }

    /// <summary>Body rest frames in the hair's model space: j_kao as <see cref="Kao"/>, a turned j_sebo_b, and the shape bones.</summary>
    private static Dictionary<string, PhysicsFrame> Rest() => new(StringComparer.Ordinal)
    {
        ["j_kao"] = PhysicsFrame.Rest(Kao.Reference.Position, KaoRotation),
        ["j_sebo_b"] = PhysicsFrame.Rest(new(0, 1.25f, -0.03f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.35f)),
        ["j_kosi"] = PhysicsFrame.Rest(new(0, 1.0f, 0), Quaternion.Identity),
        ["j_mune_l"] = PhysicsFrame.Rest(new(0.05f, 1.3f, 0.06f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f)),
        ["j_mune_r"] = PhysicsFrame.Rest(new(-0.05f, 1.3f, 0.06f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.4f)),
    };

    private static PhybEllipsoid Ellipsoid(string name, string bone, float radius = 0.07f) => new()
    {
        Name = PhybName.From(name), Bone = PhybName.From(bone), Radius = radius,
        Offset1 = new(1, 0, 0), Offset2 = new(0, 0.8f, 0), Offset3 = new(0, 0, 0.9f), Offset4 = new(0.1f, 0, 0),
    };

    private static HairBody Chest() => new(Rest(), [Ellipsoid("hair_mune_l", "j_mune_l"), Ellipsoid("hair_mune_r", "j_mune_r")], []);

    /// <summary>
    /// A measured body of round blobs of skin: each blob's points lie on a sphere of <c>Radius</c> around <c>Centre</c> in
    /// <c>Frame</c>'s bone space before its scale, so the scale stretches them; weighted evenly to <c>Skin</c>.
    /// </summary>
    private static PhysicsBody SkinBody(IReadOnlyDictionary<string, PhysicsFrame> pose,
        params (string Frame, string[] Skin, Vector3 Centre, float Radius, int Count)[] blobs)
    {
        var bones = new List<string>();
        var points = new List<Vector3>();
        var pointBones = new List<int>();
        var weights = new List<float>();
        foreach (var (frame, skin, centre, radius, count) in blobs)
        {
            foreach (var bone in skin.Where(bone => !bones.Contains(bone)))
                bones.Add(bone);
            var ids = skin.Select(bone => bones.IndexOf(bone)).ToArray();
            for (var k = 0; k < count; k++)
            {
                // Evenly spread over the sphere (a Fibonacci spiral).
                var y = 1 - 2 * (k + 0.5f) / count;
                var ring = MathF.Sqrt(1 - y * y);
                var turn = k * MathF.PI * (3 - MathF.Sqrt(5));
                var local = centre + radius * new Vector3(ring * MathF.Cos(turn), y, ring * MathF.Sin(turn));
                points.Add(pose[frame].ToModel(local));
                for (var i = 0; i < PhysicsBody.Influences; i++)
                {
                    pointBones.Add(i < ids.Length ? ids[i] : -1);
                    weights.Add(i < ids.Length ? 1f / ids.Length : 0);
                }
            }
        }
        return PhysicsBody.Of(bones, [.. points], [.. pointBones], [.. weights], [.. points.Select(_ => 1f)], pose);
    }

    /// <summary>The measuring pose: the rest frames with the shape bones scaled as the bust slider and Customize+ do.</summary>
    private static Dictionary<string, PhysicsFrame> MeasuringPose()
    {
        var pose = Rest();
        pose["j_mune_l"] = pose["j_mune_l"] with { Scale = new(1.08f, 1.58f, 1.57f) };
        pose["j_mune_r"] = pose["j_mune_r"] with { Scale = new(1.08f, 1.58f, 1.57f) };
        pose["j_kosi"] = pose["j_kosi"] with { Scale = new(1.1f, 1.2f, 1.3f) };
        return pose;
    }

    private static PhysicsSkeleton Skeleton(IReadOnlyDictionary<string, PhysicsFrame> rest)
        => new(rest.Select(pair => new PhysicsBone(pair.Key, "", pair.Value.Position, pair.Value.Rotation)).ToList());

    /// <summary>Where an attract's offset from j_sebo_b lands in its rest frame.</summary>
    private static Vector3 Anchored(PhybAttract attract) => Rest()["j_sebo_b"].Place(attract.Offset);

    private static void BackChainsAnchorToTheBack()
    {
        var first = Chain(4, "back", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f);
        var second = Chain(5, "back", new(-0.02f, 1.6f, -0.09f), Down, 3, 0.05f);
        var rig = Rig(first, second);
        var model = HairSkeletonLayout.ModelSpace(HairSkeletonLayout.Bones(rig, Kao));
        var back = Build(rig, Donor(), body: new HairBody(Rest(), [], [])).Simulators.Single();
        Require(back.Attracts.Count == 4 && back.Attracts.All(a => a.Bone.Text == "j_sebo_b" && a.Stiffness == 0.01f) &&
                back.Attracts.Select(a => (a.Chain, a.Node)).SequenceEqual([((short)0, (short)2), ((short)0, (short)3), ((short)1, (short)2), ((short)1, (short)3)]),
            "Hair physics: each back chain's last bone and tip are pulled toward j_sebo_b");
        Vector3 Tip(HairSkeletonChainRequest chain) => new(chain.Tip![0], chain.Tip[1], chain.Tip[2]);
        Require(Vector3.Distance(Anchored(back.Attracts[0]), model[3].Position) < 1e-5f &&
                Vector3.Distance(Anchored(back.Attracts[1]), Tip(first.Chain)) < 1e-5f &&
                Vector3.Distance(Anchored(back.Attracts[2]), model[6].Position) < 1e-5f &&
                Vector3.Distance(Anchored(back.Attracts[3]), Tip(second.Chain)) < 1e-5f,
            "Hair physics: each back anchor sits at its node's rest place");
        var noBack = Rest();
        noBack.Remove("j_sebo_b");
        Require(Build(rig, Donor(), body: new HairBody(noBack, [], [])).Simulators[0].Attracts.Count == 0,
            "Hair physics: without j_sebo_b no anchors");
    }

    private static void SingleBoneBackChainAnchors()
    {
        var chain = Chain(4, "back", new(0, 1.6f, -0.08f), Down, 1, 0.06f);
        var back = Build(Rig(chain), Donor(), body: new HairBody(Rest(), [], [])).Simulators.Single();
        Require(back.Attracts.Select(a => (a.Chain, a.Node)).SequenceEqual([((short)0, (short)0), ((short)0, (short)1)]) &&
                Vector3.Distance(Anchored(back.Attracts[1]), new(chain.Chain.Tip![0], chain.Chain.Tip[1], chain.Chain.Tip[2])) < 1e-5f,
            "Hair physics: a one-bone back chain anchors its bone and its tip");
    }

    private static void PonytailHasNoAnchor()
    {
        var body = new HairBody(Rest(), [], [Ellipsoid("hair_shiri_l", "j_kosi"), Ellipsoid("hair_shiri_r", "j_kosi")]);
        var ponytail = Build(Rig(Chain(4, "ponytail", new(0, 1.6f, -0.08f), Down, 3, 0.06f)), Donor(), body: body).Simulators.Single();
        Require(ponytail.Group == 23 && ponytail.Attracts.Count == 0 && ponytail.Collisions.Count == 3,
            "Hair physics: a ponytail swings free, with no back anchor and no butt shapes");
        Require(ponytail.Springs.Count == 0, "Hair physics: a lone ponytail chain has no springs");
    }

    private static void NeighbouringChainsAreTied()
    {
        // Two chains 3 cm apart, the second starting one step lower, and a third 20 cm off as a second tail.
        var rig = Rig(
            Chain(4, "ponytail", new(0, 1.6f, -0.08f), Down, 3, 0.06f),
            Chain(5, "ponytail", new(0.03f, 1.54f, -0.08f), Down, 2, 0.06f),
            Chain(6, "ponytail", new(0.2f, 1.6f, -0.08f), Down, 3, 0.06f));
        var ponytail = Reread(Build(rig, Donor())).Simulators.Single();
        var links = ponytail.Springs.Select(s => (s.Chain1, s.Node1, s.Chain2, s.Node2)).ToList();
        Require(links.All(l => l.Chain1 == 0 && l.Chain2 == 1 && l.Node1 > 0 && l.Node2 > 0) &&
                ponytail.Springs.All(s => s.StretchStiffness == HairPhysicsBuilder.LinkStiffness && s.CompressStiffness == HairPhysicsBuilder.LinkStiffness),
            "Hair physics: neighbouring ponytail chains are tied by springs on their moving nodes, a far tail isn't");
        Require(Enumerable.Range(1, 3).All(n => links.Any(l => l.Node1 == n)) && Enumerable.Range(1, 2).All(n => links.Any(l => l.Node2 == n)) &&
                links.Contains((0, 2, 1, 1)) && links.Contains((0, 3, 1, 2)) && links.Distinct().Count() == links.Count,
            "Hair physics: ponytail springs pair nodes by place, each moving node at least once");
        var back = Build(Rig(Chain(4, "back", new(0, 1.6f, -0.08f), Down, 3, 0.06f), Chain(5, "back", new(0.03f, 1.6f, -0.08f), Down, 3, 0.06f)),
            Donor()).Simulators.Single();
        Require(back.Springs.Count == 0, "Hair physics: back chains aren't tied to each other");

        // A wide tail: nearest neighbours alone would tie 0-1 and 2-3 and leave the 3 cm gap in the middle free.
        var wide = Build(Rig(
            Chain(4, "ponytail", new(0, 1.6f, -0.08f), Down, 3, 0.06f),
            Chain(5, "ponytail", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f),
            Chain(6, "ponytail", new(0.05f, 1.6f, -0.08f), Down, 3, 0.06f),
            Chain(7, "ponytail", new(0.07f, 1.6f, -0.08f), Down, 3, 0.06f)), Donor());
        var tied = wide.Simulators.Single().Springs.Select(s => (s.Chain1, s.Chain2)).Distinct().ToList();
        Require(tied.Count == 3 && tied.Contains((0, 1)) && tied.Contains((1, 2)) && tied.Contains((2, 3)),
            "Hair physics: every chain of a wide ponytail is tied into one group");
        Require(!PhysicsValidation.Check(wide, null).Any(issue => issue.Level == PhysicsIssueLevel.Error),
            "Hair physics: a file with tied chains checks clean");

        // Two side locks on the left, one on the right: each side's locks are tied among themselves.
        var sides = Build(Rig(
            Chain(2, "side", new(0.06f, 1.6f, 0), Down, 3, 0.06f),
            Chain(3, "side", new(0.09f, 1.6f, 0), Down, 3, 0.06f),
            Chain(8, "side", new(-0.06f, 1.6f, 0), Down, 3, 0.06f)), Donor()).Simulators;
        Require(sides[0].Group == 24 && sides[0].Springs.Count > 0 && sides[0].Springs.All(s => s.Chain1 == 0 && s.Chain2 == 1) &&
                sides[1].Springs.Count == 0,
            "Hair physics: neighbouring side locks are tied on each side, never across");
    }

    private static readonly Vector3 Up = new(0, 0.04f, 0);

    /// <summary>A back chain, a ponytail and two buns 3 cm apart, each standing 8 cm up off the crown.</summary>
    private static HairSkeletonRequest Buns() => Rig(
        Chain(4, "back", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f),
        Chain(5, "ponytail", new(0, 1.65f, -0.1f), Down, 3, 0.06f),
        Chain(6, "bun", new(0.015f, 1.7f, -0.04f), Up, 2, 0.04f),
        Chain(7, "bun", new(-0.015f, 1.7f, -0.04f), Up, 2, 0.04f));

    private static void BunStandsAlone()
    {
        var yoke = new PhybCapsule
        {
            Name = PhybName.From("hair_yoke"), StartBone = PhybName.From("j_sebo_c"), EndBone = PhybName.From("j_sebo_c"),
            StartOffset = new(-0.14f, 0, -0.03f), EndOffset = new(0.14f, 0, -0.03f), Radius = 0.048f,
        };
        var file = Reread(Build(Buns(), Donor(), body: new HairBody(ShoulderRest(), Chest().Chest, Butt(), yoke)));
        Require(file.Simulators.Select(s => (int)s.Group).SequenceEqual([23, 23, 23]) &&
                file.Simulators[2].Chains.Select(c => c.Nodes[0].Bone.Text).SequenceEqual(["j_ex_hair_06_a", "j_ex_hair_07_a"]),
            "Hair physics: buns get their own group 23 simulator after the ponytail");
        var bun = file.Simulators[2];
        Require(bun.Collisions.Count == 0 && bun.Attracts.Count == 0 && bun.Springs.Count == 0 && Bits(bun).All(bits => bits == 0),
            "Hair physics: buns collide with nothing and get no back anchor, yoke or springs, even with a body and a bun beside them");
        var chain = bun.Chains[0];
        var nodes = chain.Nodes;
        Require(chain.Dampening == 0.15f && chain.Friction == HairPhysicsPresets.Friction && nodes.Count == 3 &&
                nodes.All(n => n.Radius == 0.02f && n.WindScale == 0.002f && n.GravityScale == 0) &&
                nodes.Select(n => n.AttractByAnimation).SequenceEqual([0f, 0.05f, 0.025f]),
            "Hair physics: a bun's nodes are weightless and pulled back to the animated pose");
        Require(Near(nodes[0].ConeMaxAngle, Radians(10)) && Near(nodes[1].ConeMaxAngle, Radians(10)) && nodes[2].ConeMaxAngle == MathF.PI,
            "Hair physics: an 8 cm bun keeps its 10 degree cones, and its tip swings free");
        static byte[] Alone(PhybSimulator simulator) => new PhybFile { Simulators = [simulator.Clone()] }.ToBytes();
        var before = Alone(file.Simulators[2]);
        HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt(0.09f)), WithHair(Buns()));
        Require(Alone(file.Simulators[2]).SequenceEqual(before), "Hair fit: buns stay byte for byte as they were");
    }

    private static void BunKindChanges()
    {
        var bun = Chain(6, "bun", new(0, 1.7f, -0.04f), Up, 2, 0.04f);
        var first = Build(Rig(bun), Donor());
        first.Simulators[0].Chains[0].Dampening = 0.3f;
        var kinds = new Dictionary<string, string> { ["j_ex_hair_06_a"] = "bun" };
        var notes = new List<string>();
        Require(Build(Rig(bun), Donor(), notes, Reread(first), kinds).Simulators.Single() is { Group: 23 } kept &&
                kept.Chains[0].Dampening == 0.3f && notes is ["Kept your physics settings for 1 of 1 chains."],
            "Hair physics: a bun rebuilt over its previous file keeps its tuning");
        bun.Chain.Kind = "ponytail";
        Require(Build(Rig(bun), Donor(), null, Reread(first), kinds).Simulators.Single().Chains[0].Dampening == 0.05f,
            "Hair physics: a bun made a ponytail gets the ponytail preset");
        var back = Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f);
        var tuned = Build(Rig(back), Donor());
        tuned.Simulators[0].Chains[0].Dampening = 0.3f;
        back.Chain.Kind = "bun";
        Require(Build(Rig(back), Donor(), null, Reread(tuned), new Dictionary<string, string> { ["j_ex_hair_04_a"] = "back" })
                .Simulators.Single().Chains[0].Dampening == 0.15f,
            "Hair physics: a back chain made a bun gets the bun preset");
    }

    private static void BackPresetValues()
    {
        var back = HairPhysicsPresets.For("back");
        Require(back.Root == new HairNodePreset(0.01f, 0, 0.01f, 1, 40) && back.Middle == new HairNodePreset(0.005f, 0, 0.005f, 0.5f, 40) &&
                back.Tip == new HairNodePreset(0.005f, 0, 0.005f, 0.5f, 180),
            "Hair physics: the back preset's thin nodes don't follow the head");
        Require(HairPhysicsPresets.Version == 2, "Hair physics: the presets are version 2");
    }

    private static void SidePresetValues()
    {
        var side = HairPhysicsPresets.For("side");
        Require(side.Root == new HairNodePreset(0.01f, 0, 0.01f, 1, 30) && side.Middle == new HairNodePreset(0.02f, 0, 0.005f, 1, 180) &&
                side.Tip == new HairNodePreset(0.02f, 0.005f, 0.005f, 0.825f, 180),
            "Hair physics: the side preset's nodes are 2 cm, the middle ones don't follow the head");
    }

    private static void BunPresetValues()
    {
        var bun = HairPhysicsPresets.For("bun");
        Require(bun is { Dampening: 0.15f, ReferenceLength: 0.05f, Friction: HairPhysicsPresets.Friction } &&
                bun.Root == new HairNodePreset(0.02f, 0, 0.002f, 0, 10, Narrows: false) &&
                bun.Middle == new HairNodePreset(0.02f, 0.05f, 0.002f, 0, 10, Narrows: false) &&
                bun.Tip == new HairNodePreset(0.02f, 0.025f, 0.002f, 0, 180),
            "Hair physics: the bun preset is weightless and pulled to the animated pose, with 10 degree cones");
        Require(HairPhysicsPresets.Group("bun", true) == 23 && HairPhysicsPresets.Shapes("bun", true).Count == 0,
            "Hair physics: buns use the back hair row and collide with nothing");
    }

    private static void OldTuningTakesNewPresets()
    {
        var rig = Rig(Chain(4, "back", new(0, 1.6f, -0.08f), Down, 2, 0.06f));
        var first = Build(rig, Donor());
        first.Simulators[0].Chains[0].Nodes[1].Radius = 0.02f;
        first.Simulators[0].Gravity = new(0, -5, 0);
        var notes = new List<string>();
        var old = Build(rig, Donor(), notes, Reread(first), version: null).Simulators[0];
        Require(old.Chains[0].Nodes[1].Radius == 0.005f && old.Gravity == new PhybSimulator().Gravity && notes.Count == 0,
            "Hair physics: tuning from before the presets' version gets the new presets, without a note");
        var kept = Build(rig, Donor(), null, Reread(first), version: HairPhysicsPresets.Version).Simulators[0];
        Require(kept.Chains[0].Nodes[1].Radius == 0.02f && kept.Gravity == new Vector3(0, -5, 0),
            "Hair physics: tuning of the presets' version is kept");
    }

    private static void ChestFitFollowsTheSkin()
    {
        var pose = MeasuringPose();
        var centre = new Vector3(0.07f, 0.01f, -0.005f);
        // The breast is on iv_c_mune_l mostly, with some spine; the far blob is only spine and must be left out.
        var body = SkinBody(pose,
            ("j_mune_l", ["j_mune_l", "iv_c_mune_l", "j_sebo_c"], centre, 0.05f, 400),
            ("j_mune_l", ["j_sebo_c"], new(-0.2f, 0, 0), 0.1f, 400));
        var fit = HairBodyFit.Fit(body, "hair_mune_l", "j_mune_l", ["j_mune_l", "iv_c_mune_l"]);
        var scale = pose["j_mune_l"].Scale;
        var half = fit is null ? Vector3.Zero : fit.Radius * new Vector3(fit.Offset1.X, fit.Offset2.Y, fit.Offset3.Z);
        Require(fit is { Name.Text: "hair_mune_l", Bone.Text: "j_mune_l" } && Vector3.Distance(fit.Offset4, centre * scale) < 0.005f &&
                Vector3.Distance(half, 0.05f * scale) < 0.005f && Near(fit.Radius, MathF.Max(half.X, MathF.Max(half.Y, half.Z))) &&
                fit.Offset1.Y == 0 && fit.Offset1.Z == 0 && fit.Offset2.X == 0 && fit.Offset3.X == 0,
            "Hair physics: the chest shape follows the breast's skin, stretched by the bone's scale");
        Require(HairBodyFit.Fit(SkinBody(pose, ("j_mune_l", ["iv_c_mune_l"], centre, 0.05f, 40)), "hair_mune_l", "j_mune_l", ["j_mune_l", "iv_c_mune_l"]) is null,
            "Hair physics: fewer than 50 skin points fit no shape");
        Require(HairBodyFit.Fit(SkinBody(pose, ("j_mune_l", ["iv_c_mune_l"], centre, 0, 100)), "hair_mune_l", "j_mune_l", ["j_mune_l", "iv_c_mune_l"]) is null,
            "Hair physics: skin in one point fits no shape");
    }

    private static void ChestShapesReachPastTheSkin()
    {
        var pose = MeasuringPose();
        var body = SkinBody(pose,
            ("j_mune_l", ["iv_c_mune_l"], new(0.07f, 0.01f, 0), 0.05f, 300),
            ("j_kosi", ["iv_shiri_l"], new(0.08f, -0.05f, -0.07f), 0.1f, 300));
        static Vector3 Half(PhybEllipsoid e) => e.Radius * new Vector3(e.Offset1.X, e.Offset2.Y, e.Offset3.Z);
        var hair = HairBodyFit.Measured(801, body, Skeleton(Rest()), null, []);
        var skin = HairBodyFit.Fit(body, "hair_mune_l", "j_mune_l", ["j_mune_l", "iv_c_mune_l"])!;
        var butt = HairBodyFit.Fit(body, "hair_shiri_l", "j_kosi", ["iv_shiri_l"])!;
        Require(Near(Half(hair.Chest.Single()), Half(skin) + new Vector3(HairBodyFit.ChestMargin)) && Near(hair.Chest[0].Offset4, skin.Offset4) &&
                HairBodyFit.ChestMargin == 0.005f,
            "Hair physics: the chest shape reaches 0.5 cm past the breast's skin on each half-axis, around the same centre");
        Require(Near(Half(hair.Butt.Single()), Half(butt)),
            "Hair physics: the butt shape stays on the skin");
    }

    /// <summary>Where a node's spring to j_sebo_b pulls, in the chest bone's space less the shape's centre, over the shape's half-axes: 1 on its surface.</summary>
    private static float ChestReach(PhybAttract attract, string bone)
    {
        var local = Rest()[bone].ToLocal(Anchored(attract)) - new Vector3(0.1f, 0, 0);
        return new Vector3(local.X / 0.07f, local.Y / 0.056f, local.Z / 0.063f).Length();
    }

    private static void SideLocksAnchorToTheBack()
    {
        // The left lock hangs through the left chest shape (its centre about (0.14, 1.34, 0.06)); the right one is well clear of its own.
        var left = Chain(2, "side", new(0.12f, 1.42f, 0.06f), Down, 2, 0.06f);
        var right = Chain(3, "side", new(-0.06f, 1.6f, 0), Down, 2, 0.06f);
        var rig = Rig(left, right);
        var file = Build(rig, Donor(), body: Chest());
        var sides = file.Simulators.Where(s => s.Group is 24 or 25).ToList();
        Require(sides.Count == 2 && sides.All(s => s.Attracts.Select(a => (a.Chain, a.Node)).SequenceEqual([((short)0, (short)1), ((short)0, (short)2)]) &&
                                                  s.Attracts.All(a => a.Bone.Text == "j_sebo_b" && a.Stiffness == 0.04f)),
            "Hair physics: every side node but the root is pulled toward j_sebo_b");
        static Vector3 Tip(HairSkeletonChainRequest chain) => new(chain.Tip![0], chain.Tip[1], chain.Tip[2]);
        var clear = sides.Single(s => s.Group == 25).Attracts;
        Require(Vector3.Distance(Anchored(clear[0]), new(-0.06f, 1.54f, 0)) < 1e-5f && Vector3.Distance(Anchored(clear[1]), Tip(right.Chain)) < 1e-5f,
            "Hair physics: a side anchor clear of the chest sits at its node's rest place");
        var inside = sides.Single(s => s.Group == 24).Attracts;
        // Moved out to the node's 2 cm radius plus 0.5 cm, counted along the shortest half-axis (5.6 cm), straight out from the centre.
        var needed = 1 + 0.025f / 0.056f;
        var mune = Rest()["j_mune_l"];
        Vector3 Out(Vector3 point) => Vector3.Normalize(mune.ToLocal(point) - new Vector3(0.1f, 0, 0));
        Require(inside.All(a => MathF.Abs(ChestReach(a, "j_mune_l") - needed) < 1e-3f) &&
                Near(Out(Anchored(inside[0])), Out(new(0.12f, 1.36f, 0.06f))) && Near(Out(Anchored(inside[1])), Out(Tip(left.Chain))),
            "Hair physics: a side anchor resting inside the chest moves straight out of it, past the node's radius");
        Require(Build(rig, Donor(), body: new HairBody(Rest(), [], [])).Simulators.Where(s => s.Group is 24 or 25).All(s => s.Attracts.Count == 0),
            "Hair physics: side hair without a chest shape gets no anchors");
        var noBack = Rest();
        noBack.Remove("j_sebo_b");
        Require(Build(rig, Donor(), body: new HairBody(noBack, Chest().Chest, [])).Simulators.All(s => s.Attracts.Count == 0),
            "Hair physics: without j_sebo_b side hair gets no anchors");
    }

    private static void SideSimulatorsGetChestShapes()
    {
        var file = Build(FourKinds(), Donor(), body: Chest());
        foreach (var side in file.Simulators.Where(s => s.Group is 24 or 25))
        {
            var own = side.Group == 24 ? "hair_mune_l" : "hair_mune_r";
            Require(side.Collisions.Skip(3).Select(c => (c.Name.Text, c.Type)).SequenceEqual([(own, PhybCollisionType.Outside)]),
                "Hair physics: each side simulator collides with its own side's chest shape, after its own three");
            Require(side.Chains.All(c => (c.Nodes[0].CollisionFlags & 8) == 0 && c.Nodes.Skip(1).All(n => (n.CollisionFlags & 8) == 8)),
                "Hair physics: every side node but the root collides with the chest");
        }
        Require(file.Collision.Ellipsoids.Select(e => e.Name.Text).SequenceEqual(["hair_mune_l", "hair_mune_r"]) &&
                file.Simulators.Where(s => s.Group is 3 or 23).All(s => s.Collisions.Count <= 3),
            "Hair physics: the chest shapes are in the file once, and only side hair uses them");
    }

    private static void BackGetsButtShapes()
    {
        var pose = MeasuringPose();
        var body = SkinBody(pose,
            ("j_kosi", ["iv_shiri_l", "ya_shiri_phys_l"], new(0.08f, -0.05f, -0.07f), 0.1f, 200),
            ("j_kosi", ["iv_shiri_r", "ya_shiri_phys_r"], new(-0.08f, -0.05f, -0.07f), 0.1f, 200),
            ("j_mune_l", ["iv_c_mune_l"], new(0.07f, 0, 0), 0.05f, 200),
            ("j_mune_r", ["iv_c_mune_r"], new(0.07f, 0, 0), 0.05f, 200));
        var notes = new List<string>();
        var hair = HairBodyFit.Measured(801, body, Skeleton(Rest()), null, notes);
        Require(hair.Butt.Select(e => (e.Name.Text, e.Bone.Text)).SequenceEqual([("hair_shiri_l", "j_kosi"), ("hair_shiri_r", "j_kosi")]) &&
                hair.Chest.Select(e => (e.Name.Text, e.Bone.Text)).SequenceEqual([("hair_mune_l", "j_mune_l"), ("hair_mune_r", "j_mune_r")]) &&
                notes.Count == 0 && hair.Rest.ContainsKey("j_sebo_b"),
            "Hair physics: the measured body gives both butt and both chest shapes, with its rest frames");
        Require(Vector3.Distance(hair.Butt[0].Offset4, new Vector3(0.08f, -0.05f, -0.07f) * pose["j_kosi"].Scale) < 0.005f,
            "Hair physics: the butt shape sits on the butt's skin");
        var back = Build(FourKinds(), Donor(), body: hair).Simulators.Single(s => s.Group == 23);
        Require(back.Collisions.Skip(3).Select(c => c.Name.Text).SequenceEqual(["hair_shiri_l", "hair_shiri_r"]) &&
                back.Chains.All(c => (c.Nodes[0].CollisionFlags & 24) == 0 && c.Nodes.Skip(1).All(n => n.CollisionFlags == 31)),
            "Hair physics: back hair collides with the butt on every node but the root");
    }

    private static void PlaneBitClearedOnlyBehindThePlane()
    {
        // The donor's sidehair_nplane is on j_kao through its origin; j_kao's turn makes it face +X. The lock crosses it.
        var rig = Rig(Chain(2, "side", new(0.01f, 1.6f, 0), new(-0.008f, -0.06f, 0), 3, 0.06f));
        var flags = Build(rig, Donor(), body: Chest()).Simulators.Single().Chains[0].Nodes.Select(n => n.CollisionFlags).ToList();
        Require(flags.SequenceEqual([7u, 15u, 14u, 14u]),
            "Hair physics: nodes resting behind the side plane stop colliding with it, the others keep it");
        Require(Build(rig, Donor(), body: new HairBody(Rest(), [], [])).Simulators[0].Chains[0].Nodes.All(n => n.CollisionFlags == 7) &&
                Build(rig, Donor()).Simulators[0].Chains[0].Nodes.All(n => n.CollisionFlags == 7),
            "Hair physics: without chest shapes every node keeps the plane");
        var first = Build(rig, Donor(), body: Chest());
        first.Simulators[0].Chains[0].Nodes[2].CollisionFlags = 31;
        Require(Build(rig, Donor(), null, Reread(first), body: Chest()).Simulators[0].Chains[0].Nodes[2].CollisionFlags == 31,
            "Hair physics: bits the user set on the same shapes are kept");
    }

    private static void NoBreastSkinNoChestShape()
    {
        var pose = MeasuringPose();
        var body = SkinBody(pose,
            ("j_kosi", ["iv_shiri_l"], new(0.08f, -0.05f, -0.07f), 0.1f, 200),
            ("j_kosi", ["iv_shiri_r"], new(-0.08f, -0.05f, -0.07f), 0.1f, 200),
            ("j_kosi", ["j_sebo_c"], new(0, 0.3f, 0), 0.1f, 200));
        var notes = new List<string>();
        var hair = HairBodyFit.Measured(801, body, Skeleton(Rest()), null, notes);
        Require(hair.Chest.Count == 0 && hair.Butt.Count == 2 &&
                notes is ["No chest found on your character, so side hair won't collide with it."],
            "Hair physics: a body without breast skin gets no chest shape, with a note");
        var file = Build(FourKinds(), Donor(), body: hair);
        Require(file.Simulators.Where(s => s.Group is 24 or 25).All(s => s.Collisions.Count == 3 && s.Chains.All(c => c.Nodes.All(n => n.CollisionFlags == 7))),
            "Hair physics: side hair without chest shapes keeps its three shapes and bits");
        notes.Clear();
        HairBodyFit.Measured(801, SkinBody(pose, ("j_mune_l", ["iv_c_mune_l"], new(0.07f, 0, 0), 0.05f, 200)), Skeleton(Rest()), null, notes);
        Require(notes is ["No butt found on your character, so back hair won't collide with it."],
            "Hair physics: a body without a butt is noted");
    }

    private static void LalafellAndChildrenGetNoBodyShapes()
    {
        var body = SkinBody(MeasuringPose(),
            ("j_kosi", ["iv_shiri_l"], new(0.08f, -0.05f, -0.07f), 0.1f, 200),
            ("j_mune_l", ["iv_c_mune_l"], new(0.07f, 0, 0), 0.05f, 200));
        foreach (var race in new[] { 1101, 1201, 104, 204, 804, 1104 })
        {
            var notes = new List<string>();
            var hair = HairBodyFit.Measured(race, body, Skeleton(Rest()), null, notes);
            Require(hair.Chest.Count == 0 && hair.Butt.Count == 0 && hair.Rest.ContainsKey("j_sebo_b") &&
                    notes is ["Chest and butt are never measured on Lalafell or children, so hair won't collide with them."],
                $"Hair physics: c{race:D4} gets no chest or butt shape, whatever its skin, with a note");
        }
        Require(new[] { 101, 201, 801, 1001, 1301, 1801 }.All(race => HairBodyFit.Measured(race, body, Skeleton(Rest()), null, []) is { Chest.Count: 1, Butt.Count: 1 }),
            "Hair physics: every adult race gets the shapes its skin gives");
    }

    /// <summary>The game's Hyur woman: each bone, its parent and its rest place in model space (mm). The right side mirrors the left.</summary>
    private const string GameBones =
        "n_root - 0 0 0;n_hara n_root 0 1037 0;j_kosi n_hara 0 1037 0;j_sebo_a n_hara 0 1037 0;j_sebo_b j_sebo_a 0 1158 -12;j_sebo_c j_sebo_b 0 1284 -15;" +
        "j_kubi j_sebo_c 0 1399 -10;j_kao j_kubi 0 1494 40;j_mune_l j_sebo_b 35 1220 -9;j_sako_l j_sebo_c 25 1314 -20;j_ude_a_l j_sako_l 128 1345 -14;" +
        "n_hkata_l j_ude_a_l 128 1345 -14;j_ude_b_l j_ude_a_l 309 1163 -40;n_hhiji_l j_ude_b_l 309 1163 -40;n_hte_l j_ude_b_l 470 1003 -14;j_te_l j_ude_b_l 470 1003 -14;" +
        "j_asi_a_l j_kosi 86 922 17;j_asi_b_l j_asi_a_l 86 555 28;j_asi_c_l j_asi_b_l 86 495 27;j_asi_d_l j_asi_c_l 86 87 -13;j_asi_e_l j_asi_d_l 86 14 88;" +
        "j_sk_b_a_l j_kosi 74 1038 -106;j_sk_b_b_l j_sk_b_a_l 74 862 -128;j_sk_b_c_l j_sk_b_b_l 74 573 -163;j_sk_f_a_l j_kosi 74 1038 106;j_sk_f_b_l j_sk_f_a_l 74 646 155;" +
        "j_sk_f_c_l j_sk_f_b_l 74 532 169;j_sk_s_a_l j_kosi 148 1038 11;j_sk_s_b_l j_sk_s_a_l 174 831 11;j_sk_s_c_l j_sk_s_b_l 205 573 11";

    private static PhysicsSkeleton GameSkeleton()
    {
        var places = new Dictionary<string, Vector3>(StringComparer.Ordinal) { ["-"] = Vector3.Zero };
        var bones = new List<PhysicsBone>();
        foreach (var bone in GameBones.Split(';'))
        {
            var words = bone.Split(' ');
            void Add(string name, string parent, float side)
            {
                places[name] = new Vector3(side * int.Parse(words[2]), int.Parse(words[3]), int.Parse(words[4])) / 1000;
                bones.Add(new PhysicsBone(name, parent == "-" ? "" : parent, places[name] - places[parent], Quaternion.Identity));
            }
            Add(words[0], words[1], 1);
            if (words[0].EndsWith("_l", StringComparison.Ordinal))
                Add(words[0][..^1] + "r", words[1].EndsWith("_l", StringComparison.Ordinal) ? words[1][..^1] + "r" : words[1], -1);
        }
        return new PhysicsSkeleton(bones);
    }

    /// <summary>The game's own underwear and tops on its Hyur woman: what the skin gives stays as it is, and only what it leaves out is filled.</summary>
    public static void CheckGameBody(Lumina.GameData game)
    {
        PhysicsBodyModel? Model(string file) => game.GetFile($"chara/equipment/{file[5..10]}/model/{file}")?.Data is { } bytes
            ? new PhysicsBodyModel(file, bytes, null, null, 0, GamePath: $"chara/equipment/{file[5..10]}/model/{file}") : null;
        var legs = Model("c0201e0000_dwn.mdl");
        // Underwear, a camise, a robe (without the part its wearer turns off) and a tabard; the last two have too few points on the breast for a fit.
        var tops = new[] { "c0201e0000_top.mdl", "c0201e0001_top.mdl", "c0201e0007_top.mdl", "c0201e0011_top.mdl" }.Select(Model)
            .Select(model => model is { Name: "c0201e0007_top.mdl" } ? model with { EnabledAttributes = ~8u } : model).ToList();
        if (legs is null || tops.Contains(null))
        {
            Console.WriteLine("[SKIP] Hair physics: the game's underwear and tops aren't readable");
            return;
        }
        var skeleton = GameSkeleton();
        var rest = PhysicsBody.RestPose(skeleton);
        // Without a bust or Customize+, and with both.
        var plain = PhysicsPose.Reference(skeleton, null, Vector3.One);
        var shaped = PhysicsPose.Reference(skeleton, null, new Vector3(1.08f, 1.2f, 1.2f));
        shaped["j_kosi"] = shaped["j_kosi"] with { Scale = new(1.1f) };
        static byte[] Bytes(IEnumerable<PhybEllipsoid> shapes)
        {
            var file = Donor();
            file.Collision.Ellipsoids.AddRange(shapes);
            return file.ToBytes();
        }
        var fits = new List<int>();
        foreach (var top in tops)
            foreach (var pose in new[] { plain, shaped })
            {
                PhysicsBodyModel[] worn = [top!, legs];
                var body = PhysicsBody.Measure(worn, rest, pose).Symmetric(rest, out _);
                var shape = PhysicsBodyShape.Measure(worn, skeleton, 201, null, body.Pose);
                var skin = new[] { "l", "r" }.Select(side => HairBodyFit.Fit(body, $"hair_mune_{side}", $"j_mune_{side}", [$"j_mune_{side}", $"iv_c_mune_{side}"],
                    HairBodyFit.ChestMargin)).OfType<PhybEllipsoid>().ToList();
                var notes = new List<string>();
                var hair = HairBodyFit.Measured(201, body, skeleton, shape, notes);
                Require(hair.Chest.Count == 2 && hair.Butt.Count == 2 && notes.Count == 0, $"Hair physics: {top!.Name} has both chest and both butt shapes");
                fits.Add(skin.Count);
                if (skin.Count > 0)
                    Require(Bytes(hair.Chest).AsSpan().SequenceEqual(Bytes(skin)), $"Hair physics: {top.Name}'s chest shapes are the ones its skin gives, byte for byte");
                else
                {
                    var (centre, radius) = shape.Breast(true)!.Value;
                    var left = hair.Chest[0];
                    Require(left is { Name.Text: "hair_mune_l", Bone.Text: "j_mune_l" } && Near(left.Radius, radius + HairBodyFit.ChestMargin) &&
                            Vector3.Distance(body.Pose["j_mune_l"].Place(left.Offset4), centre) < 1e-5f && radius is > 0.04f and < 0.12f && centre is { X: > 0.02f, Y: > 1.1f and < 1.3f, Z: > 0 },
                        $"Hair physics: {top.Name}'s breasts, too few points for a fit, get the library's balls and the margin (radius {radius * 1000:F0} mm)");
                }
                var (cheek, wide) = shape.Cheek(true)!.Value;
                Require(hair.Butt.Select(e => (e.Name.Text, e.Bone.Text)).SequenceEqual([("hair_shiri_l", "j_kosi"), ("hair_shiri_r", "j_kosi")]) &&
                        Near(hair.Butt[0].Radius, wide) && Vector3.Distance(body.Pose["j_kosi"].Place(hair.Butt[0].Offset4), cheek) < 1e-5f &&
                        wide is > 0.05f and < 0.15f && cheek is { X: > 0.02f, Y: > 0.8f and < 1.05f },
                    $"Hair physics: {top.Name}, on a body without butt bones, gets a ball on each cheek, without a margin (radius {wide * 1000:F0} mm)");
                var round = SkinBody(MeasuringPose(),
                    ("j_kosi", ["iv_shiri_l"], new(0.08f, -0.05f, -0.07f), 0.1f, 200), ("j_kosi", ["iv_shiri_r"], new(-0.08f, -0.05f, -0.07f), 0.1f, 200),
                    ("j_mune_l", ["iv_c_mune_l"], new(0.07f, 0, 0), 0.05f, 200), ("j_mune_r", ["iv_c_mune_r"], new(0.07f, 0, 0), 0.05f, 200));
                var (found, without) = (HairBodyFit.Measured(201, round, Skeleton(Rest()), shape, []), HairBodyFit.Measured(201, round, Skeleton(Rest()), null, []));
                Require(Bytes(found.Chest.Concat(found.Butt)).AsSpan().SequenceEqual(Bytes(without.Chest.Concat(without.Butt))),
                    $"Hair physics: a body with skin on its breast and butt bones takes nothing from {top.Name}'s balls");
            }
        Require(fits.SequenceEqual([2, 2, 2, 2, 0, 0, 0, 0]), $"Hair physics: the underwear and camise fit a chest, the robe and tabard don't (got {string.Join(", ", fits)})");
        // The library itself refuses them too.
        var small = new[] { 1201, 204 }.Select(race => PhysicsBodyShape.Measure([tops[0]! with { GamePath = "" }, legs with { GamePath = "" }], skeleton, (ushort)race, null, plain));
        Require(small.All(shape => shape.Breast(true) is null && shape.Breast(false) is null && shape.Cheek(true) is null && shape.Cheek(false) is null),
            "Hair physics: a Lalafell or child has no measured breast or cheek");
    }

    private static void ShapesAreRebuilt()
    {
        var first = Build(FourKinds(), Donor(), body: Chest());
        first.Collision.Ellipsoids[0].Radius = 0.2f;
        var again = Build(FourKinds(), Donor(), null, Reread(first), body: Chest());
        Require(again.Collision.Ellipsoids.Count == 2 && again.Collision.Ellipsoids.All(e => e.Radius == 0.07f),
            "Hair physics: a re-export writes the chest shapes measured now");
        var none = Build(FourKinds(), Donor(), null, Reread(first));
        Require(none.Collision.Ellipsoids.Count == 0 && none.Simulators.All(s => s.Collisions.Count <= 3),
            "Hair physics: a re-export without a body keeps no chest shape");
    }

    private static void NoBodyChangesOnlyPresets()
    {
        var file = Build(FourKinds(), Donor());
        Require(file.Simulators.All(s => s.Attracts.Count == 0 && s.Chains.All(c => c.Nodes.All(n => n.CollisionFlags == (s.Group == 3 ? 0u : 7u)))) &&
                file.Collision.Ellipsoids.Count == 0 && file.Simulators[1].Chains[0].Nodes[1].Radius == 0.005f &&
                file.Simulators[2].Chains[0].Nodes[1].Radius == 0.02f,
            "Hair physics: without a body only the presets change");
    }

    /// <summary>SHA-256 of the file <see cref="ExportBytesUnchanged"/> builds, taken when side hair gained its anchors (2026-11-12).</summary>
    private const string ExportHash = "627a0a0e023c984e5c801d3bf9833adb6d927387171e8c196d3f4eecc73208a1";

    private static void ExportBytesUnchanged()
    {
        // Chest and butt shapes, back anchors, the side plane and kept tuning all in one export.
        var body = new HairBody(Rest(), Chest().Chest, [Ellipsoid("hair_shiri_l", "j_kosi"), Ellipsoid("hair_shiri_r", "j_kosi", 0.08f)]);
        var first = Build(FourKinds(), Donor(), body: body);
        first.Simulators[1].Chains[0].Dampening = 0.3f;
        first.Simulators[2].Chains[0].Nodes[1].Radius = 0.03f;
        var file = Build(FourKinds(), Donor(), [], Reread(first), body: body);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file.ToBytes()));
        Require(hash == ExportHash, $"Hair physics: an export with a body and a previous file writes the same bytes{(hash == ExportHash ? "" : $" (got {hash})")}");
    }

    // ---- Fit to my body on a loaded hair file ----

    private static void HairFitScenarios()
    {
        HairFitReplacesShapesInPlace();
        HairFitAddsChestToSides();
        HairFitAnchorsSideLocks();
        HairFitLeavesPonytails();
        HairFitMovesAnchorsToRest();
        HairFitKeepsTuning();
        HairFitRenumbersChainRefs();
        HairFitRespectsLifts();
        HairFitHeadSpringIsNoBackHold();
        HairFitSkipsTurnedOffAreas();
    }

    private static PhybEllipsoid[] Butt(float radius = 0.07f) => [Ellipsoid("hair_shiri_l", "j_kosi", radius), Ellipsoid("hair_shiri_r", "j_kosi", radius)];

    /// <summary>The body's skeleton with the rig's bones as the hair skeleton's, each under its parent, as the live character has them.</summary>
    private static PhysicsSkeleton WithHair(HairSkeletonRequest rig)
    {
        var bones = HairSkeletonLayout.Bones(rig, Kao);
        return new(Skeleton(Rest()).Body,
            others: bones.Skip(1).Select(bone => new PhysicsBone(bone.Name, bones[bone.Parent].Name, bone.Reference.Position, bone.Reference.Rotation)));
    }

    private static string Refs(PhybFile file) => string.Join("|", file.Simulators.Select(s => string.Join(",", s.Collisions.Select(c => c.Name.Text))));

    private static List<uint> Bits(PhybSimulator simulator) => simulator.Chains.SelectMany(c => c.Nodes).Select(n => n.CollisionFlags).ToList();

    private static void HairFitReplacesShapesInPlace()
    {
        var rig = FourKinds();
        var file = Reread(Build(rig, Donor(), body: new HairBody(Rest(), Chest().Chest, Butt(0.05f))));
        var refs = Refs(file);
        var bits = file.Simulators.SelectMany(Bits).ToList();
        var order = file.Collision.Ellipsoids.Select(e => e.Name.Text).ToList();
        var notes = HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt(0.09f)), WithHair(rig));
        Require(file.Collision.Ellipsoids.Select(e => e.Name.Text).SequenceEqual(order) &&
                file.Collision.Ellipsoids.Where(e => e.Name.Text.StartsWith("hair_shiri", StringComparison.Ordinal)).All(e => e.Radius == 0.09f) &&
                order.Count(name => name.StartsWith("hair_shiri", StringComparison.Ordinal)) == 2 && notes.Count == 0,
            "Hair fit: the file's butt shapes take the body's values in place");
        Require(Refs(file) == refs && file.Simulators.SelectMany(Bits).SequenceEqual(bits),
            "Hair fit: shapes replaced in place keep their refs and bits");
    }

    private static void HairFitAddsChestToSides()
    {
        var rig = FourKinds();
        var file = Reread(Build(rig, Donor()));
        var notes = HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        var left = file.Simulators.Single(s => s.Group == 24);
        Require(left.Collisions.Skip(3).Select(c => (c.Name.Text, c.Type)).SequenceEqual([("hair_mune_l", PhybCollisionType.Outside)]),
            "Hair fit: left side hair gains the left chest shape, not the right one");
        Require(left.Chains.All(c => (c.Nodes[0].CollisionFlags & 8) == 0 && c.Nodes.Skip(1).All(n => (n.CollisionFlags & 8) == 8)),
            "Hair fit: every left side node but the root collides with the chest");
        var exported = Build(rig, Donor(), body: Chest());
        Require(file.Simulators.Where(s => s.Group is 24 or 25).Select(Bits).SelectMany(b => b)
                    .SequenceEqual(exported.Simulators.Where(s => s.Group is 24 or 25).SelectMany(Bits)),
            "Hair fit: side hair gets the bits an export with the body gives, the side plane's included");
        Require(file.Simulators.Single(s => s.Group == 23).Collisions.Count == 3 &&
                file.Collision.Ellipsoids.Select(e => e.Name.Text).SequenceEqual(["hair_mune_l", "hair_mune_r"]) && notes.Count == 0,
            "Hair fit: back hair without a body anchor gains no butt shapes, and only shapes in use join the file");
        var lost = Reread(Build(rig, Donor()));
        notes = HairFit.Apply(lost, new HairBody(Rest(), Chest().Chest, Butt()), Skeleton(Rest()));
        Require(lost.Simulators.Where(s => s.Group is 24 or 25).All(s => s.Collisions.Count == 4 &&
                    s.Chains.All(c => c.Nodes[0].CollisionFlags == 7 && c.Nodes.Skip(1).All(n => n.CollisionFlags == 15))) &&
                notes is ["Some hair points have no rest position, so their collision was left unchanged.",
                          "Some hair points have no rest position, so their springs were left unchanged."] &&
                lost.Simulators.All(s => s.Attracts.Count == 0),
            "Hair fit: side hair without rest places collides with the chest, keeps its plane bits and gains no anchors, with a note for each");
        notes = HairFit.Apply(lost, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        Require(lost.Simulators.Where(s => s.Group is 24 or 25).SelectMany(Bits)
                    .SequenceEqual(exported.Simulators.Where(s => s.Group is 24 or 25).SelectMany(Bits)) &&
                Refs(lost) == Refs(file) && notes.Count == 0,
            "Hair fit: fitting again once the rest places are known gives the bits of one fit with them");
    }

    private static void HairFitAnchorsSideLocks()
    {
        // The left lock hangs through the left chest shape, so its anchors move out of it.
        var rig = Rig(Chain(2, "side", new(0.12f, 1.42f, 0.06f), Down, 2, 0.06f), Chain(3, "side", new(-0.06f, 1.6f, 0), Down, 2, 0.06f));
        var exported = Build(rig, Donor(), body: Chest());
        static bool Same(PhybFile a, PhybFile b) => a.Simulators.Zip(b.Simulators).All(pair =>
            pair.First.Attracts.Count == pair.Second.Attracts.Count && pair.First.Attracts.Zip(pair.Second.Attracts).All(x =>
                x.First.Bone.Equals(x.Second.Bone) && x.First.Chain == x.Second.Chain && x.First.Node == x.Second.Node &&
                x.First.Stiffness == x.Second.Stiffness && Vector3.Distance(x.First.Offset, x.Second.Offset) < 1e-5f));
        var file = Reread(Build(rig, Donor()));
        var notes = HairFit.Apply(file, Chest(), WithHair(rig));
        Require(Same(file, exported) && notes.Count == 0,
            "Hair fit: side hair gains the anchors an export with the body gives, moved out of the chest");
        var moved = Reread(exported);
        foreach (var attract in moved.Simulators.SelectMany(s => s.Attracts))
            attract.Offset = new(0.1f, 0, 0);
        HairFit.Apply(moved, Chest(), WithHair(rig));
        Require(Same(moved, exported) && moved.Simulators.Sum(s => s.Attracts.Count) == 4,
            "Hair fit: side anchors move back to where the export puts them, without doubling");
    }

    private static void HairFitRenumbersChainRefs()
    {
        var rig = FourKinds();
        var file = Reread(Build(rig, Donor()));
        var left = file.Simulators.Single(s => s.Group == 24);
        var chain = left.Chains[0];
        chain.Collisions.Add(new() { Name = PhybName.From("hair_sphere_kao_r"), Type = PhybCollisionType.Outside });
        foreach (var node in chain.Nodes)
            node.CollisionFlags |= 8;
        chain.Nodes[1].ContinuousCollisionFlags = 1 | 8;
        HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        Require(left.Collisions.Count == 4 && chain.Nodes.All(n => (n.CollisionFlags & 16) == 16) &&
                (chain.Nodes[0].CollisionFlags & 8) == 0 && chain.Nodes.Skip(1).All(n => (n.CollisionFlags & 8) == 8),
            "Hair fit: a chain's own shape moves up to bit 4 on every node, and the chest takes bit 3 on all but the root");
        Require(chain.Nodes[1].ContinuousCollisionFlags == (1 | 8 | 16) && chain.Nodes[2].ContinuousCollisionFlags == 0,
            "Hair fit: continuous bits move and gain the chest where a node had them, and stay off where it didn't");
    }

    private static void HairFitRespectsLifts()
    {
        var rig = Rig(Chain(4, "back", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f));
        var exported = Build(rig, Donor(), body: new HairBody(Rest(), [], []));
        var file = Reread(exported);
        var back = file.Simulators.Single();
        back.Attracts[0].Offset = new(0.1f, 0, 0);
        back.Attracts[0].Stiffness = -0.01f;
        back.Attracts[1].Offset = new(0.1f, 0, 0);
        HairFit.Apply(file, new HairBody(Rest(), [], []), WithHair(rig));
        Require(back.Attracts[0].Offset == new Vector3(0.1f, 0, 0) && Near(back.Attracts[1].Offset, exported.Simulators[0].Attracts[1].Offset),
            "Hair fit: a spring with negative stiffness keeps its offset, the others move to rest");
    }

    private static void HairFitHeadSpringIsNoBackHold()
    {
        var rig = Rig(Chain(4, "ponytail", new(0, 1.6f, -0.08f), Down, 3, 0.06f));
        var file = Reread(Build(rig, Donor()));
        var ponytail = file.Simulators.Single();
        // A spring to j_kao already at its node's rest place, so moving it to rest changes nothing.
        var kao = Rest()["j_kao"];
        var rest = HairFit.RestPoint(ponytail.Chains[0], 2, WithHair(rig), Rest())!.Value;
        ponytail.Attracts.Add(new()
        {
            Bone = PhybName.From("j_kao"), Offset = Vector3.Transform(rest - kao.Position, Quaternion.Conjugate(kao.Rotation)),
            Chain = 0, Node = 2, Stiffness = 0.01f,
        });
        file = Reread(file);
        var before = file.ToBytes();
        var notes = HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        Require(file.ToBytes().SequenceEqual(before) && notes.Count == 0,
            "Hair fit: back hair whose only body spring is on j_kao isn't held by the back and stays byte for byte as it was");
    }

    private static void HairFitSkipsTurnedOffAreas()
    {
        var rig = Rig(Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f));
        var on = Reread(Build(rig, Donor()));
        HairFit.Apply(on, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        var file = Reread(Build(rig, Donor()));
        var side = file.Simulators.Single(s => s.Group == 24);
        side.Excluded = true;
        var before = new PhybFile { Simulators = [side.Clone()] }.ToBytes();
        var notes = HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        Require(on.Collision.Ellipsoids.Any(e => e.Name.Text == "hair_mune_l") &&
                new PhybFile { Simulators = [side.Clone()] }.ToBytes().SequenceEqual(before) && file.Collision.Ellipsoids.Count == 0 && notes.Count == 0,
            "Hair fit: a turned-off side area stays byte for byte as it was, and the file gains no chest shape for it");
    }

    private static void HairFitLeavesPonytails()
    {
        var rig = Rig(Chain(4, "ponytail", new(0, 1.6f, -0.08f), Down, 3, 0.06f), Chain(2, "side", new(0.06f, 1.6f, 0), Down, 2, 0.06f));
        var file = Reread(Build(rig, Donor(), body: new HairBody(Rest(), Chest().Chest, Butt())));
        static byte[] Alone(PhybFile file) => new PhybFile { Simulators = [file.Simulators.Single(s => s.Group == 23).Clone()] }.ToBytes();
        var before = Alone(file);
        HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt(0.09f)), WithHair(rig));
        Require(Alone(file).SequenceEqual(before) && !file.Collision.Ellipsoids.Any(e => e.Name.Text.StartsWith("hair_shiri", StringComparison.Ordinal)),
            "Hair fit: a ponytail without a body anchor or butt shapes stays byte for byte as it was");
    }

    private static void HairFitMovesAnchorsToRest()
    {
        var rig = Rig(Chain(4, "back", new(0.02f, 1.6f, -0.08f), Down, 3, 0.06f));
        var exported = Build(rig, Donor(), body: new HairBody(Rest(), [], []));
        var file = Reread(exported);
        var back = file.Simulators.Single();
        back.Attracts[0].Offset = new(0.1f, 0, 0);
        back.Attracts[0].Stiffness = 0.02f;
        var notes = HairFit.Apply(file, new HairBody(Rest(), [], []), WithHair(rig));
        Require(back.Attracts.Count == 2 && back.Attracts.Zip(exported.Simulators[0].Attracts).All(pair => Near(pair.First.Offset, pair.Second.Offset)) &&
                notes.Count == 0,
            "Hair fit: springs to j_sebo_b pull toward their nodes' rest places, the bone's and the tip's, as the export places them");
        Require(back.Attracts[0].Stiffness == 0.02f && back.Attracts[1].Stiffness == 0.01f,
            "Hair fit: a spring keeps its stiffness");
        var lost = Reread(exported);
        lost.Simulators[0].Attracts[0].Offset = new(0.1f, 0, 0);
        notes = HairFit.Apply(lost, new HairBody(Rest(), [], []), Skeleton(Rest()));
        Require(lost.Simulators[0].Attracts[0].Offset == new Vector3(0.1f, 0, 0) &&
                notes is ["Some hair points have no rest position, so their springs were left unchanged."],
            "Hair fit: a spring whose node has no rest place keeps its offset, with one note");
    }

    private static void HairFitKeepsTuning()
    {
        var rig = FourKinds();
        var file = Reread(Build(rig, Donor(), body: new HairBody(Rest(), [], [])));
        file.Simulators[1].Chains[0].Dampening = 0.3f;
        file.Simulators[1].Chains[0].Nodes[1].Radius = 0.04f;
        file.Simulators[2].Chains[0].Nodes[2].ConeMaxAngle = 0.5f;
        file.Simulators[3].Chains[0].Nodes[1].GravityScale = 0.2f;
        static List<(float, float, float, float)> Tuning(PhybFile file) => file.Simulators.SelectMany(s => s.Chains)
            .SelectMany(c => c.Nodes.Select(n => (n.Radius, n.ConeMaxAngle, n.GravityScale, c.Dampening))).ToList();
        var before = Tuning(file);
        HairFit.Apply(file, new HairBody(Rest(), Chest().Chest, Butt()), WithHair(rig));
        Require(Tuning(file).SequenceEqual(before) && file.Simulators[1].Collisions.Count == 5 && file.Simulators[2].Collisions.Count == 4,
            "Hair fit: radius, swing cone, gravity scale and dampening stay on every node while the shapes are added");
    }
}
