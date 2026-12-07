using System.Numerics;
using InstantEdit.Services.Physics;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// What the builder draws on the character: a chain's bones and tip, the balls on its moving points,
/// the bone's swing cone, where its spring pulls, and the collision shapes lit when the chain bumps
/// into them, each lit by the control under the mouse.
/// </summary>
internal static class PhysicsOverlayScenarios
{
    public static void Run()
    {
        CheckChain();
        CheckBonelessTip();
        CheckCapsuleChain();
        CheckShapes();
        CheckMissing();
        CheckFaceBones();
        CheckOnCharacter();
        CheckPicker();
        CheckTooltips();
        CheckDrag();
        CheckPoints();
        CheckLinks();
    }

    /// <summary> Each drawn element says which point it belongs to, a hovered point lights only itself, and the picked point gets a ring. </summary>
    private static void CheckPoints()
    {
        var (skeleton, file, frames) = Chest();
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        var tip = frames["j_mune_l"].Place(new Vector3(0.14f, 0, 0));
        Require(shapes.Marks.Where(mark => mark.Part == PhysicsOverlayPart.Chain).Select(mark => mark.Node).SequenceEqual([0, 1]) &&
                shapes.Segments.Single(segment => segment.Part == PhysicsOverlayPart.Chain).Node == 1 &&
                shapes.Circles.Single(circle => circle.Part == PhysicsOverlayPart.Tip).Node == 1 &&
                shapes.Marks.Single(mark => mark.Part == PhysicsOverlayPart.Tip).Node == 1 &&
                shapes.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Cone).All(circle => circle.Node == 0) &&
                shapes.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Cone).All(segment => segment.Node == 0) &&
                shapes.Marks.Where(mark => mark.Part == PhysicsOverlayPart.Spring).All(mark => mark.Node == 1 && mark.Link == new PhysicsLink(PhysicsLinkKind.Spring, 0, 0)),
            "physics overlay: every dot, ball and bone line says which point it is");

        var picked = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame, picked: new PhysicsPoint(0, 0, 1));
        Require(picked.Circles.SingleOrDefault(circle => circle.Part == PhysicsOverlayPart.Chain) is { Lit: true, Node: 1 } ring &&
                Vector3.Distance(ring.Center, tip) < 1e-5f && ring.Radius > 0.04f,
            "physics overlay: the picked point gets a ring");

        var selectedShape = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame, PhysicsOverlayShown.Chain,
            selectedShape: "hand_r");
        Require(selectedShape.Spheres.SingleOrDefault() is { Name: "hand_r", Part: PhysicsOverlayPart.Shape, Lit: true } &&
                selectedShape.Capsules.Count == 0,
            "physics overlay: a selected collision shape always draws lit even when shapes are unticked");

        var (chest, longer, _) = Chest();
        var withAfter = new PhysicsSkeleton([.. chest.Body, new PhysicsBone("iv_c_mune_l", "j_mune_l", Vector3.Zero, Quaternion.Identity)]);
        var afterFrames = PhysicsBody.RestPose(withAfter);
        longer.Simulators[0].Chains[0].Nodes.Add(new PhybNode { Bone = PhybName.From("iv_c_mune_l"), Radius = 0.03f, ConeMaxAngle = MathF.PI });
        var point = PhysicsOverlayModel.Build(longer, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Tip, null, (0, 0), 2), withAfter,
            bone => afterFrames.TryGetValue(bone, out var frame) ? frame : null);
        var balls = point.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Tip).ToList();
        Require(balls.Count == 2 && balls.Single(ball => ball.Node == 2).Lit && !balls.Single(ball => ball.Node == 1).Lit,
            "physics overlay: a hovered point lights only itself");

        var (twoSkeleton, two, twoFrame) = TwoChainsTwoAreas();
        var faint = PhysicsOverlayModel.Build(two, [(0, 0)], false, PhysicsOverlayHover.None, twoSkeleton, twoFrame, PhysicsOverlayShown.All, [(1, 0)]);
        var otherMark = faint.Marks.Last(mark => mark.Part == PhysicsOverlayPart.OtherArea);
        Require(faint.Segments.Where(segment => segment.Part == PhysicsOverlayPart.OtherArea).All(segment => segment.Node == 1) &&
                faint.Marks.Where(mark => mark.Part == PhysicsOverlayPart.OtherArea).Select(mark => mark.Node).SequenceEqual([0, 1]) &&
                PhysicsSelections.FromHit(two, new PhysicsOverlayTarget(otherMark.Part, otherMark.Simulator, otherMark.Chain, Node: otherMark.Node))?.Point ==
                new PhysicsPoint(1, 0, 1),
            "physics overlay: another area's dots and lines say which point they are, so a click opens it");
    }

    /// <summary> Ties, connectors and every spring draw between their points; broken ones don't. </summary>
    private static void CheckLinks()
    {
        var (skeleton, file, frame) = TwoChainsTwoAreas();
        var chest = file.Simulators[0];
        chest.Springs.Add(new PhybSpring { Chain1 = 0, Node1 = 1, Chain2 = 1, Node2 = 1, StretchStiffness = 0.1f, CompressStiffness = 0.1f });
        chest.Springs.Add(new PhybSpring { Chain1 = 5, Node1 = 1, Chain2 = 0, Node2 = 1 });
        chest.Connectors.Add(new PhybConnector { Chain1 = 0, Node1 = 1, Chain2 = 1, Node2 = 1 });
        chest.Attracts.Add(new PhybAttract { Bone = PhybName.From("j_sebo_b"), Chain = 1, Node = 1, Stiffness = 0.03f });
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0), (0, 1)], false, PhysicsOverlayHover.None, skeleton, frame);
        var links = shapes.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Link).ToList();
        Require(links.Count == 2 && links.Count(segment => segment.Dashed) == 1 &&
                links.Any(segment => segment.Link == new PhysicsLink(PhysicsLinkKind.Tie, 0, 0)) &&
                links.Any(segment => segment.Link == new PhysicsLink(PhysicsLinkKind.Connector, 0, 0)),
            "physics overlay: ties and connectors draw between their points, broken ones don't");
        Require(shapes.Marks.Count(mark => mark.Part == PhysicsOverlayPart.Spring) == 2, "physics overlay: every spring draws, not only the main one");
        var hovered = PhysicsOverlayModel.Build(file, [(0, 0), (0, 1)], false,
            new PhysicsOverlayHover(PhysicsOverlayPart.Link, Link: new PhysicsLink(PhysicsLinkKind.Tie, 0, 0)), skeleton, frame);
        var lit = hovered.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Link).ToList();
        Require(lit.Single(segment => segment.Link!.Value.Kind == PhysicsLinkKind.Tie).Lit && !lit.Single(segment => segment.Link!.Value.Kind == PhysicsLinkKind.Connector).Lit,
            "physics overlay: a hovered link lights only itself");
        var unticked = PhysicsOverlayModel.Build(file, [(0, 0), (0, 1)], false, PhysicsOverlayHover.None, skeleton, frame, PhysicsOverlayShown.Default & ~PhysicsOverlayShown.Links);
        Require(!unticked.Segments.Any(segment => segment.Part == PhysicsOverlayPart.Link) && PhysicsOverlayShown.Default.HasFlag(PhysicsOverlayShown.Links),
            "physics overlay: Links unticked hides ties, and they show by default");

        var tie = new PhysicsOverlayTarget(PhysicsOverlayPart.Link, 0, 0, Link: new PhysicsLink(PhysicsLinkKind.Tie, 0, 0));
        var tipBall = new PhysicsOverlayTarget(PhysicsOverlayPart.Tip, 0, 0, Node: 1);
        var bones = new PhysicsOverlayTarget(PhysicsOverlayPart.Chain, 0, 0, Node: 1);
        PhysicsOverlayTarget? Pick(Vector2 mouse)
        {
            var picker = new PhysicsOverlayPicker(mouse, 8);
            picker.Disc(Vector2.Zero, 10, tipBall);
            picker.Segment(new Vector2(-50, 5), new Vector2(50, 5), tie);
            picker.Segment(new Vector2(-50, 6), new Vector2(50, 6), bones);
            return picker.Hit;
        }
        Require(Pick(new Vector2(30, 6)) == tie && Pick(new Vector2(0, 5)) == tipBall,
            "physics overlay pick: a tie line wins over the bones, the tip over the tie");
        var (oneSkeleton, one, _) = Chest();
        Require(PhysicsOverlayText.Describe(one, tipBall, oneSkeleton, false).StartsWith("Tip, ", StringComparison.Ordinal) &&
                PhysicsOverlayText.Describe(file, tie, skeleton, false).StartsWith("Tie", StringComparison.Ordinal),
            "physics overlay: the tooltip names the point or link first");
    }

    /// <summary> Dragging the spring's dot: the dot moves with the mouse in the camera's plane, whichever way the camera looks. </summary>
    private static void CheckDrag()
    {
        // Seen from the front: 100 pixels per metre, screen y down.
        Vector2? Front(Vector3 point) => new Vector2(point.X * 100, -point.Y * 100);
        var front = PhysicsOverlayDrag.Move(new Vector3(0.1f, 1.2f, 0.05f), new Vector2(10, -20), Front, Vector3.UnitX, Vector3.UnitY);
        // From the side, closer: 400 pixels per metre, the camera's right is the character's forward.
        Vector2? Side(Vector3 point) => new Vector2(point.Z * 400, -point.Y * 400);
        var side = PhysicsOverlayDrag.Move(new Vector3(0.1f, 1.2f, 0.05f), new Vector2(20, 0), Side, Vector3.UnitZ, Vector3.UnitY);
        Require(front is { } a && Vector3.Distance(a, new Vector3(0.1f, 0.2f, 0)) < 1e-5f && side is { } b && Vector3.Distance(b, new Vector3(0, 0, 0.05f)) < 1e-5f,
            $"physics overlay: a dragged dot follows the mouse in the camera's plane ({front}, {side})");
        Require(PhysicsOverlayDrag.Move(Vector3.Zero, new Vector2(5, 5), _ => null, Vector3.UnitX, Vector3.UnitY) is null &&
                PhysicsOverlayDrag.Move(Vector3.Zero, new Vector2(5, 5), Front, Vector3.UnitZ, Vector3.UnitY) is null,
            "physics overlay: a dot behind the camera or dragged edge on doesn't move");
    }

    /// <summary> The chest file with a second chest chain (chain 1) and a second area of one chain (area 1). </summary>
    private static (PhysicsSkeleton Skeleton, PhybFile File, Func<string, PhysicsFrame?> Frame) TwoChainsTwoAreas()
    {
        var (skeleton, file, frames) = Chest();
        var chest = file.Simulators[0];
        var twin = chest.Chains[0];
        chest.Chains.Add(new PhybChain { LastBoneOffset = twin.LastBoneOffset, Nodes = [.. twin.Nodes.Select(node => new PhybNode { Bone = node.Bone, Radius = node.Radius, ConeMaxAngle = node.ConeMaxAngle, ConeAxisOffset = node.ConeAxisOffset })] });
        file.Simulators.Add(new PhybSimulator { Chains = [new PhybChain { LastBoneOffset = new Vector3(0, -0.1f, 0), Nodes = [new PhybNode { Bone = PhybName.From("j_asi_a_l") }, new PhybNode()] }] });
        return (skeleton, file, bone => frames.TryGetValue(bone, out var frame) ? frame : null);
    }

    /// <summary> A part under the mouse on the character lights on its own chain; other areas draw faint; the Collision with header lights the used shapes. </summary>
    private static void CheckOnCharacter()
    {
        var (skeleton, file, frame) = TwoChainsTwoAreas();
        var cone = PhysicsOverlayModel.Build(file, [(0, 0), (0, 1)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Cone, null, (0, 1)), skeleton, frame);
        var cones = cone.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Cone).ToList();
        Require(cones.Count == 2 && cones.Single(circle => circle.Chain == 1).Lit && !cones.Single(circle => circle.Chain == 0).Lit &&
                cone.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Cone).All(segment => segment.Lit == (segment.Chain == 1)),
            "physics overlay: a cone under the mouse on the character lights on its own chain only");
        var slider = PhysicsOverlayModel.Build(file, [(0, 0), (0, 1)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Cone), skeleton, frame);
        Require(slider.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Cone).All(circle => circle.Lit),
            "physics overlay: the Swing limit slider still lights the cones of every chain it edits");
        Require(cone.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Chain).All(segment => segment.Simulator == 0 && segment.Chain is 0 or 1) &&
                cone.Marks.All(mark => mark.Simulator == 0),
            "physics overlay: each chain's lines and dots say which chain they belong to");

        var others = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, frame, PhysicsOverlayShown.All, [(1, 0), (0, 0)]);
        var faint = others.Segments.Where(segment => segment.Part == PhysicsOverlayPart.OtherArea).ToList();
        Require(faint.Count == 1 && faint[0] is { Simulator: 1, Chain: 0, Lit: false } && !others.Circles.Any(circle => circle.Simulator == 1),
            "physics overlay: another area draws its bones only, and the edited chain isn't drawn twice");
        var otherLit = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.OtherArea, null, (1, 0)), skeleton, frame,
            PhysicsOverlayShown.All, [(1, 0)]);
        Require(otherLit.Segments.Single(segment => segment.Part == PhysicsOverlayPart.OtherArea).Lit,
            "physics overlay: another area under the mouse lights");
        var unticked = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, frame, PhysicsOverlayShown.Default, [(1, 0)]);
        Require(!unticked.Segments.Any(segment => segment.Part == PhysicsOverlayPart.OtherArea),
            "physics overlay: other areas stay hidden while Other areas is unticked");

        var header = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Shape), skeleton, frame);
        Require(header.Capsules.Single() is { Part: PhysicsOverlayPart.Shape, Lit: true } && header.Spheres.Single() is { Part: PhysicsOverlayPart.OtherShape, Lit: false },
            "physics overlay: hovering the Collision with header lights the shapes the chains bump into, not the others");
        Require(new PhysicsOverlayTarget(PhysicsOverlayPart.OtherShape, Shape: "hand_r").Hover == new PhysicsOverlayHover(PhysicsOverlayPart.Shape, "hand_r") &&
                new PhysicsOverlayTarget(PhysicsOverlayPart.Tip, 0, 1).Hover == new PhysicsOverlayHover(PhysicsOverlayPart.Tip, null, (0, 1)),
            "physics overlay: a shape under the mouse lights by name, a chain's part on its chain");
    }

    /// <summary> In screen pixels: small parts win over big ones within reach, shapes count along their outline only. </summary>
    private static void CheckPicker()
    {
        var tip = new PhysicsOverlayTarget(PhysicsOverlayPart.Tip, 0, 0);
        var bones = new PhysicsOverlayTarget(PhysicsOverlayPart.Chain, 0, 0);
        var arm = new PhysicsOverlayTarget(PhysicsOverlayPart.Shape, Shape: "arm_l");
        var spring = new PhysicsOverlayTarget(PhysicsOverlayPart.Spring, 0, 0);
        PhysicsOverlayTarget? Pick(Vector2 mouse)
        {
            var picker = new PhysicsOverlayPicker(mouse, 8);
            picker.Ring(new Vector2(100, 100), 60, arm);
            picker.Segment(new Vector2(100, 40), new Vector2(100, 160), bones);
            picker.Disc(new Vector2(100, 150), 10, tip);
            // The spring's dashed line starts at the tip, as the overlay draws it.
            picker.Segment(new Vector2(100, 150), new Vector2(140, 190), spring);
            picker.Point(new Vector2(140, 190), spring);
            return picker.Hit;
        }
        Require(Pick(new Vector2(100, 152)) == tip && Pick(new Vector2(104, 154)) == tip,
            "physics overlay pick: inside the tip ball, the tip wins over the bones and the spring line starting there");
        Require(Pick(new Vector2(130, 180)) == spring && Pick(new Vector2(141, 191)) == spring, "physics overlay pick: the spring along its line and on its dot");
        Require(Pick(new Vector2(104, 80)) == bones, "physics overlay pick: near the bones' line, the bones");
        // Seen from the front, the spring's dot sits inside the tip ball: the dot can still be grabbed, the line can't.
        var handle = spring with { Handle = true };
        var front = new PhysicsOverlayPicker(Vector2.Zero, 8);
        front.Disc(Vector2.Zero, 30, tip);
        front.Point(new Vector2(3, 0), handle);
        var line = new PhysicsOverlayPicker(Vector2.Zero, 8);
        line.Disc(Vector2.Zero, 30, tip);
        line.Segment(new Vector2(3, 0), new Vector2(20, 0), spring);
        Require(front.Hit == handle && line.Hit == tip,
            "physics overlay pick: the spring's dot wins inside the tip ball, so it can be dragged, while the spring's line there leaves the tip");
        Require(Pick(new Vector2(161, 100)) == arm && Pick(new Vector2(130, 100)) == null,
            "physics overlay pick: a shape on its outline, not inside it, where the game keeps the mouse");
        Require(Pick(new Vector2(300, 300)) == null, "physics overlay pick: nothing out of reach");
        var near = new PhysicsOverlayPicker(new Vector2(0, 0), 8);
        near.Point(new Vector2(6, 0), new PhysicsOverlayTarget(PhysicsOverlayPart.Chain, 0, 0));
        near.Point(new Vector2(2, 0), new PhysicsOverlayTarget(PhysicsOverlayPart.Chain, 0, 1));
        Require(near.Hit is { Chain: 1 }, "physics overlay pick: the nearest of two of a kind");
        Require(MathF.Abs(PhysicsOverlayPicker.ToSegment(new Vector2(5, 5), Vector2.Zero, new Vector2(10, 0)) - 5) < 1e-5f &&
                MathF.Abs(PhysicsOverlayPicker.ToSegment(new Vector2(-3, 4), Vector2.Zero, new Vector2(10, 0)) - 5) < 1e-5f,
            "physics overlay pick: distance to a segment, past its end to the end");
    }

    /// <summary> The tooltip names the setting with its value as its slider shows it, then the chain; shapes say whether they collide. </summary>
    private static void CheckTooltips()
    {
        var (skeleton, file, _) = Chest();
        string Say(PhysicsOverlayPart part, string? shape = null, bool shapesView = false)
            => PhysicsOverlayText.Describe(file, new PhysicsOverlayTarget(part, 0, 0, shape), skeleton, shapesView);
        Require(Say(PhysicsOverlayPart.Cone) == "Swing limit 30°\nChain j_mune_l" && Say(PhysicsOverlayPart.Tip) == "Tip size 4.0 cm\nChain j_mune_l" &&
                Say(PhysicsOverlayPart.Chain) == "Tip length 14.0 cm\nChain j_mune_l",
            $"physics overlay tooltip: the cone, tip and bones say their setting and value ({Say(PhysicsOverlayPart.Cone)} | {Say(PhysicsOverlayPart.Tip)} | {Say(PhysicsOverlayPart.Chain)})");
        Require(Say(PhysicsOverlayPart.Spring) == "Firmness 0.0500\nChain j_mune_l",
            $"physics overlay tooltip: the spring says its own name and strength ({Say(PhysicsOverlayPart.Spring)})");
        Require(Say(PhysicsOverlayPart.Shape, "thigh_l").EndsWith("\nCollides", StringComparison.Ordinal) &&
                Say(PhysicsOverlayPart.OtherShape, "hand_r").EndsWith("\nDoesn't collide", StringComparison.Ordinal) &&
                !Say(PhysicsOverlayPart.Shape, "thigh_l", shapesView: true).Contains('\n'),
            "physics overlay tooltip: a shape says whether the area collides with it, in the shapes view only its name");
        Require(Say(PhysicsOverlayPart.OtherArea) == PhysicsAreas.Labels(file)[0] && PhysicsOverlayText.Describe(file, new PhysicsOverlayTarget(PhysicsOverlayPart.Cone, 5, 0), skeleton, false) == "",
            "physics overlay tooltip: another area says its name; a chain that isn't there says nothing");
    }

    /// <summary> A body physics chain on face bones (earrings on j_kao): drawn from the face skeleton's frames and parents. </summary>
    private static void CheckFaceBones()
    {
        var parents = new Dictionary<string, string> { ["j_kao"] = "", ["j_ex_earring_a_r"] = "j_kao", ["j_ex_earring_b_r"] = "j_ex_earring_a_r" };
        var skeleton = new PhysicsSkeleton([new PhysicsBone("n_root", "", Vector3.Zero, Quaternion.Identity), new PhysicsBone("j_kao", "n_root", new Vector3(0, 1.5f, 0), Quaternion.Identity)],
            otherParents: parents);
        var frames = new Dictionary<string, PhysicsFrame>
        {
            ["j_kao"] = new(new Vector3(0, 1.5f, 0), Quaternion.Identity, Vector3.One),
            ["j_ex_earring_a_r"] = new(new Vector3(0, 1.49f, -0.06f), Quaternion.Identity, Vector3.One),
            ["j_ex_earring_b_r"] = new(new Vector3(0, 1.48f, -0.06f), Quaternion.Identity, Vector3.One),
        };
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var chain = new PhybChain
        {
            LastBoneOffset = new Vector3(0.01f, 0, 0),
            Nodes =
            [
                new PhybNode { Bone = PhybName.From("j_ex_earring_a_r"), ConeMaxAngle = PhysicsTemplates.Radians(50), ConeAxisOffset = new Vector3(0, -1, 0) },
                new PhybNode { Bone = PhybName.From("j_ex_earring_b_r"), Radius = 0.005f, ConeMaxAngle = PhysicsTemplates.Radians(30), ConeAxisOffset = Vector3.UnitX },
                new PhybNode { Radius = 0.005f, ConeMaxAngle = MathF.PI, ConeAxisOffset = Vector3.UnitX },
            ],
        };
        var file = new PhybFile { Simulators = [new PhybSimulator { Chains = [chain] }] };
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        Require(skeleton.Has("j_ex_earring_b_r") && skeleton.ParentOf("j_ex_earring_a_r") == "j_kao" && skeleton.ParentOf("j_kao") == "n_root" &&
                skeleton.Get("j_ex_earring_a_r") is null && skeleton.ParentOf("j_missing") == "",
            "physics skeleton: other skeletons' bones have parents, the body's win, and they stay out of the body");
        Require(shapes.Segments.Count(segment => segment.Part == PhysicsOverlayPart.Chain) == 2 &&
                shapes.Circles.SingleOrDefault(circle => circle.Part == PhysicsOverlayPart.Cone) is { Normal: { } axis } && Vector3.Distance(axis, -Vector3.UnitY) < 1e-5f,
            "physics overlay: a chain on face bones draws its bones, tip and swing cone, the cone turned by the face bone's parent");
    }

    /// <summary> A chest bone 10 cm up a spine bone, pointing along +X, with a 14 cm tip and a spring on the spine. </summary>
    private static (PhysicsSkeleton Skeleton, PhybFile File, Dictionary<string, PhysicsFrame> Frames) Chest()
    {
        var skeleton = new PhysicsSkeleton(
        [
            new PhysicsBone("n_root", "", Vector3.Zero, Quaternion.Identity),
            new PhysicsBone("j_sebo_b", "n_root", new Vector3(0, 1, 0), Quaternion.Identity),
            new PhysicsBone("j_mune_l", "j_sebo_b", new Vector3(0.05f, 0.1f, 0), Quaternion.Identity),
            new PhysicsBone("j_asi_a_l", "n_root", new Vector3(0.1f, 0.8f, 0), Quaternion.Identity),
            new PhysicsBone("j_asi_b_l", "j_asi_a_l", new Vector3(0, -0.4f, 0), Quaternion.Identity),
        ]);
        var chain = new PhybChain
        {
            LastBoneOffset = new Vector3(0.14f, 0, 0),
            Nodes =
            [
                new PhybNode { Bone = PhybName.From("j_mune_l"), ConeMaxAngle = PhysicsTemplates.Radians(30), ConeAxisOffset = new Vector3(0.1f, 0, 0) },
                new PhybNode { Radius = 0.04f, ConeMaxAngle = MathF.PI, CollisionFlags = 1 },
            ],
        };
        var simulator = new PhybSimulator { Chains = [chain] };
        simulator.Attracts.Add(new PhybAttract { Bone = PhybName.From("j_sebo_b"), Offset = new Vector3(0.05f + 0.14f * 1.34f, 0.1f, 0), Chain = 0, Node = 1, Stiffness = 0.05f });
        simulator.Collisions.Add(new PhybCollisionRef { Name = PhybName.From("thigh_l"), Type = PhybCollisionType.Outside });
        var file = new PhybFile { Simulators = [simulator] };
        file.Collision.Capsules.Add(new PhybCapsule { Name = PhybName.From("thigh_l"), StartBone = PhybName.From("j_asi_a_l"), EndBone = PhybName.From("j_asi_b_l"), Radius = 0.06f });
        file.Collision.Spheres.Add(new PhybSphere { Name = PhybName.From("hand_r"), Bone = PhybName.From("n_root"), Offset = new Vector3(0.3f, 0.9f, 0), Thickness = 0.03f });
        return (skeleton, file, PhysicsBody.RestPose(skeleton));
    }

    private static void CheckChain()
    {
        var (skeleton, file, frames) = Chest();
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        var bone = frames["j_mune_l"].Position;
        var tip = bone + new Vector3(0.14f, 0, 0);

        var chain = shapes.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Chain).ToList();
        Require(chain.Count == 1 && Vector3.Distance(chain[0].From, bone) < 1e-5f && Vector3.Distance(chain[0].To, tip) < 1e-5f &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Chain && Vector3.Distance(mark.At, tip) < 1e-5f && mark.Label == "14.0 cm"),
            "physics overlay: a chain runs from its bone to the tip at the chain's offset, labelled with its length");
        var ball = shapes.Circles.SingleOrDefault(circle => circle.Part == PhysicsOverlayPart.Tip);
        Require(ball is { Normal: null } && Vector3.Distance(ball.Center, tip) < 1e-5f && MathF.Abs(ball.Radius - 0.04f) < 1e-6f &&
                !shapes.Circles.Any(circle => circle.Part == PhysicsOverlayPart.Tip && Vector3.Distance(circle.Center, bone) < 1e-5f),
            "physics overlay: the tip's ball faces the camera at the tip's radius, and the bone itself has none");

        var rim = shapes.Circles.SingleOrDefault(circle => circle.Part == PhysicsOverlayPart.Cone);
        var angle = PhysicsTemplates.Radians(30);
        Require(rim is { Normal: not null } && Vector3.Distance(rim.Normal.Value, Vector3.UnitX) < 1e-5f &&
                Vector3.Distance(rim.Center, bone + new Vector3(0.14f * MathF.Cos(angle), 0, 0)) < 1e-5f && MathF.Abs(rim.Radius - 0.14f * MathF.Sin(angle)) < 1e-6f,
            "physics overlay: the swing cone's rim sits on the cone's axis as far as the tip, as wide as the swing limit");
        var lines = shapes.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Cone).ToList();
        Require(lines.Count == PhysicsOverlayModel.ConeLines && lines.All(line => Vector3.Distance(line.From, bone) < 1e-5f &&
                    MathF.Abs(Vector3.Distance(line.To, rim!.Center) - rim.Radius) < 1e-5f) &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Cone && mark.Label == "30°"),
            "physics overlay: lines run from the bone to the rim, and the rim says the angle");

        var anchor = frames["j_sebo_b"].Place(file.Simulators[0].Attracts[0].Offset);
        var spring = shapes.Segments.SingleOrDefault(segment => segment.Part == PhysicsOverlayPart.Spring);
        Require(spring is { Dashed: true } && Vector3.Distance(spring.From, tip) < 1e-5f && Vector3.Distance(spring.To, anchor) < 1e-5f &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Spring && Vector3.Distance(mark.At, anchor) < 1e-5f && mark.Label == "Firmness"),
            "physics overlay: a dashed line runs from the tip to where its spring pulls, named for what the spring does");

        Require(shapes.Segments.All(segment => !segment.Lit) && shapes.Circles.All(circle => !circle.Lit) && shapes.Marks.All(mark => !mark.Lit),
            "physics overlay: nothing is lit while no control is hovered");
        var cone = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Cone), skeleton, Frame);
        Require(cone.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Cone).All(circle => circle.Lit) &&
                cone.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Cone).All(segment => segment.Lit) &&
                cone.Segments.Where(segment => segment.Part != PhysicsOverlayPart.Cone).All(segment => !segment.Lit) &&
                cone.Circles.Where(circle => circle.Part != PhysicsOverlayPart.Cone).All(circle => !circle.Lit) && cone.Capsules.All(capsule => !capsule.Lit),
            "physics overlay: hovering the swing limit lights the cone and nothing else");
        var tipLit = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Tip), skeleton, Frame);
        Require(tipLit.Circles.Single(circle => circle.Part == PhysicsOverlayPart.Tip).Lit && tipLit.Marks.Any(mark => mark is { Part: PhysicsOverlayPart.Tip, Lit: true, Label: "4.0 cm" }),
            "physics overlay: hovering the tip size lights the ball and says its size");
    }

    /// <summary> A chest chain: the bone, a tip without a bone at the chain's offset, then iv_c_mune_l resting on the bone. </summary>
    private static void CheckBonelessTip()
    {
        var (chest, file, _) = Chest();
        var skeleton = new PhysicsSkeleton([..chest.Body, new PhysicsBone("iv_c_mune_l", "j_mune_l", Vector3.Zero, Quaternion.Identity)]);
        var frames = PhysicsBody.RestPose(skeleton);
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var chain = file.Simulators[0].Chains[0];
        chain.LastBoneOffset = new Vector3(0.12f, 0, 0);
        chain.Nodes[1].Radius = 0.05f;
        chain.Nodes.Add(new PhybNode { Bone = PhybName.From("iv_c_mune_l"), Radius = 0.03f, ConeMaxAngle = MathF.PI });
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        var bone = frames["j_mune_l"].Position;
        var tip = frames["j_mune_l"].Place(new Vector3(0.12f, 0, 0));
        var after = frames["iv_c_mune_l"].Position;

        var lines = shapes.Segments.Where(segment => segment.Part == PhysicsOverlayPart.Chain).ToList();
        Require(lines.Count == 2 && Vector3.Distance(lines[0].From, bone) < 1e-5f && Vector3.Distance(lines[0].To, tip) < 1e-5f &&
                Vector3.Distance(lines[1].From, tip) < 1e-5f && Vector3.Distance(lines[1].To, after) < 1e-5f &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Chain && Vector3.Distance(mark.At, tip) < 1e-5f && mark.Label == "12.0 cm"),
            "physics overlay: a tip without a bone sits at the chain's offset from the bone, and the chain runs on to the points after it");
        var balls = shapes.Circles.Where(circle => circle.Part == PhysicsOverlayPart.Tip).ToList();
        Require(balls.Count == 2 && balls.Count(ball => Vector3.Distance(ball.Center, tip) < 1e-5f && MathF.Abs(ball.Radius - 0.05f) < 1e-6f) == 1 &&
                balls.Count(ball => Vector3.Distance(ball.Center, after) < 1e-5f) == 1 &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Tip && Vector3.Distance(mark.At, tip) < 1e-5f && mark.Label == "5.0 cm"),
            "physics overlay: the boneless tip has its ball and size, and the point after it a ball of its own");
        Require(shapes.Segments.SingleOrDefault(segment => segment.Part == PhysicsOverlayPart.Spring) is { } spring && Vector3.Distance(spring.From, tip) < 1e-5f &&
                shapes.Circles.Any(circle => circle.Part == PhysicsOverlayPart.Cone),
            "physics overlay: a spring on the boneless tip starts at the tip, and the bone's swing cone draws");
    }

    /// <summary> A capsule chain bumps along the line from the bone to the tip as thick as the tip's ball; the bone's own size doesn't count. </summary>
    private static void CheckCapsuleChain()
    {
        var (skeleton, file, frames) = Chest();
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var bone = frames["j_mune_l"].Position;
        var tip = bone + new Vector3(0.14f, 0, 0);
        Require(PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame).ChainCapsules.Count == 0,
            "physics overlay: a chain of balls draws no line between its points");
        var chain = file.Simulators[0].Chains[0];
        chain.Type = 1;
        chain.Nodes[0].Radius = 0.08f;
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        Require(shapes.ChainCapsules.SingleOrDefault() is { Part: PhysicsOverlayPart.Tip, Lit: false, Simulator: 0, Chain: 0 } line &&
                Vector3.Distance(line.A, bone) < 1e-5f && Vector3.Distance(line.B, tip) < 1e-5f && MathF.Abs(line.Radius - 0.04f) < 1e-6f &&
                !shapes.Circles.Any(circle => circle.Part == PhysicsOverlayPart.Tip) &&
                shapes.Marks.Any(mark => mark.Part == PhysicsOverlayPart.Tip && Vector3.Distance(mark.At, tip) < 1e-5f && mark.Label == "4.0 cm"),
            "physics overlay: a capsule chain draws one capsule from the bone to the tip as thick as the tip, no separate balls, and the tip still says its size");
        Require(PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Tip), skeleton, Frame).ChainCapsules.Single().Lit &&
                PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame, PhysicsOverlayShown.Chain).ChainCapsules.Count == 0,
            "physics overlay: the capsule lights with the tip size and hides with the tip balls");
        chain.Nodes[1].Radius = 0;
        Require(PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame).ChainCapsules.Count == 0,
            "physics overlay: a capsule chain whose tip has no size draws no capsule");
    }

    private static void CheckShapes()
    {
        var (skeleton, file, frames) = Chest();
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        var shapes = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        var thigh = shapes.Capsules.Single();
        var hand = shapes.Spheres.Single();
        Require(thigh is { Name: "thigh_l", Part: PhysicsOverlayPart.Shape, Lit: false } && Vector3.Distance(thigh.A, frames["j_asi_a_l"].Position) < 1e-5f &&
                Vector3.Distance(thigh.B, frames["j_asi_b_l"].Position) < 1e-5f && MathF.Abs(thigh.Radius - 0.06f) < 1e-6f,
            "physics overlay: a capsule the chain bumps into runs between its bones and counts as a shape");
        Require(hand is { Name: "hand_r", Part: PhysicsOverlayPart.OtherShape, Lit: false } && Vector3.Distance(hand.Center, new Vector3(0.3f, 0.9f, 0)) < 1e-5f &&
                MathF.Abs(hand.Radius - 0.03f) < 1e-6f,
            "physics overlay: a sphere the chain doesn't bump into is drawn dim at its bone's offset");

        var hovered = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Shape, "hand_r"), skeleton, Frame);
        Require(hovered.Spheres.Single() is { Part: PhysicsOverlayPart.OtherShape, Lit: true } && hovered.Capsules.Single() is { Part: PhysicsOverlayPart.Shape, Lit: false },
            "physics overlay: hovering a shape's row lights that shape, one the chain doesn't bump into in grey");
        var hoveredUsed = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Shape, "thigh_l"), skeleton, Frame);
        Require(hoveredUsed.Capsules.Single() is { Part: PhysicsOverlayPart.Shape, Lit: true },
            "physics overlay: hovering a shape the chain bumps into lights it as a shape");
        var view = PhysicsOverlayModel.Build(file, [(0, 0)], true, new PhysicsOverlayHover(PhysicsOverlayPart.Shape, "thigh_l"), skeleton, Frame);
        Require(view.Spheres.Single() is { Part: PhysicsOverlayPart.Shape, Lit: false } && view.Capsules.Single() is { Part: PhysicsOverlayPart.Shape, Lit: true },
            "physics overlay: the shapes view shows every shape as a shape, the hovered one lit");

        var byDefault = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame, PhysicsOverlayShown.Default);
        Require(byDefault.Spheres.Count == 0 && byDefault.Capsules.Count == 1 && byDefault.Circles.Count == 2 && byDefault.Segments.Count > 0,
            "physics overlay: by default the file's other shapes stay hidden, and the area, its balls, cone, spring and used shapes show");
        var onlyCone = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame, PhysicsOverlayShown.Cone);
        Require(onlyCone.Capsules.Count == 0 && onlyCone.Circles.All(circle => circle.Part == PhysicsOverlayPart.Cone) &&
                onlyCone.Segments.All(segment => segment.Part == PhysicsOverlayPart.Cone) && onlyCone.Marks.All(mark => mark.Part == PhysicsOverlayPart.Cone),
            "physics overlay: unticked parts stay out");
        var hoveredHidden = PhysicsOverlayModel.Build(file, [(0, 0)], false, new PhysicsOverlayHover(PhysicsOverlayPart.Shape, "hand_r"), skeleton, Frame,
            PhysicsOverlayShown.Chain);
        Require(hoveredHidden.Spheres.Single() is { Lit: true } && hoveredHidden.Capsules.Count == 0,
            "physics overlay: a hovered shape shows even while shapes are unticked");
    }

    private static void CheckMissing()
    {
        var (skeleton, file, frames) = Chest();
        PhysicsFrame? Frame(string bone) => frames.TryGetValue(bone, out var frame) ? frame : null;
        file.Simulators[0].Chains[0].Nodes[0].Bone = PhybName.From("j_missing");
        var missing = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        Require(!missing.Segments.Any(segment => segment.Part is PhysicsOverlayPart.Chain or PhysicsOverlayPart.Cone or PhysicsOverlayPart.Spring) &&
                !missing.Circles.Any() && missing.Capsules.Count == 1,
            "physics overlay: a chain on a bone the character lacks draws neither chain, cone nor spring, and the shapes still draw");
        file.Simulators[0].Chains[0].Nodes[0].Bone = PhybName.From("j_mune_l");
        file.Simulators[0].Excluded = true;
        var excluded = PhysicsOverlayModel.Build(file, [(0, 0)], false, PhysicsOverlayHover.None, skeleton, Frame);
        Require(excluded.Segments.Count == 0 && excluded.Circles.Count == 0 && excluded.Marks.Count == 0 &&
                excluded.Capsules.Single().Part == PhysicsOverlayPart.OtherShape,
            "physics overlay: an area turned off draws nothing, and its shapes go dim");
        Require(PhysicsOverlayModel.Build(file, [(3, 0), (0, 9)], false, PhysicsOverlayHover.None, skeleton, Frame).Segments.Count == 0,
            "physics overlay: chains that aren't there are skipped");
        var (u, v) = PhysicsOverlayModel.Basis(Vector3.UnitY);
        Require(MathF.Abs(Vector3.Dot(u, Vector3.UnitY)) < 1e-6f && MathF.Abs(Vector3.Dot(v, Vector3.UnitY)) < 1e-6f && MathF.Abs(Vector3.Dot(u, v)) < 1e-6f &&
                MathF.Abs(u.Length() - 1) < 1e-6f && MathF.Abs(v.Length() - 1) < 1e-6f,
            "physics overlay: a ring's basis is two unit directions at right angles to its axis and each other");
    }
}
