using System.Globalization;
using System.Numerics;

namespace InstantEdit.Services.Physics;

/// <summary> What a drawn element of the overlay stands for; each has a colour, and a hovered control lights its part. </summary>
internal enum PhysicsOverlayPart
{
    /// <summary> A chain's bones and the lines between its points. </summary>
    Chain,
    /// <summary> The balls on the moving points that bump into shapes. </summary>
    Tip,
    /// <summary> The cone the bone may swing in. </summary>
    Cone,
    /// <summary> The point a chain's spring pulls its tip toward. </summary>
    Spring,
    /// <summary> A tie or connector between two points, or a pin from a point to its bone. </summary>
    Link,
    /// <summary> A collision shape the chains bump into, or any shape in the shapes view. </summary>
    Shape,
    /// <summary> A collision shape the chains don't bump into, drawn dim. </summary>
    OtherShape,
    /// <summary> A chain of one of the file's other areas, drawn faint so a click can pick the area. </summary>
    OtherArea,
}

/// <summary> Which parts the overlay draws; a hovered part shows whatever this says. </summary>
[Flags]
internal enum PhysicsOverlayShown
{
    None = 0,
    Chain = 1,
    Tip = 2,
    Cone = 4,
    Spring = 8,
    Shapes = 16,
    OtherShapes = 32,
    OtherAreas = 64,
    Links = 128,
    /// <summary> The area and what it bumps into; the file's other shapes and areas stay out of the way. </summary>
    Default = Chain | Tip | Cone | Spring | Shapes | Links,
    All = Default | OtherShapes | OtherAreas,
}

/// <summary>
/// What the mouse is over: a control's part, and the shape's name for a shape row (none on the Collision
/// with header, which lights every shape the chains bump into). A part on the character also names its
/// chain, so only that chain's part lights, or for another area the whole area. A row of the element
/// panel also names its point (<paramref name="Node"/>) or link, so only that one lights.
/// </summary>
internal readonly record struct PhysicsOverlayHover(PhysicsOverlayPart? Part, string? Shape = null, (int Simulator, int Chain)? Chain = null, int Node = -1,
    PhysicsLink? Link = null)
{
    public static readonly PhysicsOverlayHover None = new(null);
}

/// <summary>
/// A line; a chain's own parts say whose they are, and which point (<paramref name="Node"/>) or link, so the overlay can tell
/// which one is under the mouse.
/// </summary>
internal sealed record PhysicsOverlaySegment(Vector3 From, Vector3 To, PhysicsOverlayPart Part, bool Lit, bool Dashed = false, int Simulator = -1, int Chain = -1,
    int Node = -1, PhysicsLink? Link = null);

/// <summary> A circle in model space: around <paramref name="Normal"/>, or facing the camera when it has none. </summary>
internal sealed record PhysicsOverlayCircle(Vector3 Center, Vector3? Normal, float Radius, PhysicsOverlayPart Part, bool Lit, int Simulator = -1, int Chain = -1,
    int Node = -1);

/// <summary> A dot, with a label shown while its part is lit. </summary>
internal sealed record PhysicsOverlayMark(Vector3 At, PhysicsOverlayPart Part, bool Lit, string? Label = null, int Simulator = -1, int Chain = -1, int Node = -1,
    PhysicsLink? Link = null);

internal sealed record PhysicsOverlayCapsule(string Name, Vector3 A, Vector3 B, float Radius, PhysicsOverlayPart Part, bool Lit);

internal sealed record PhysicsOverlaySphere(string Name, Vector3 Center, float Radius, PhysicsOverlayPart Part, bool Lit);

/// <summary>
/// The line between two points of a capsule chain, which bumps into shapes as thick as the second point's ball
/// (measured in game on a two-point chain: the tip's size counts along the line, the root's doesn't).
/// </summary>
internal sealed record PhysicsOverlayChainCapsule(Vector3 A, Vector3 B, float Radius, PhysicsOverlayPart Part, bool Lit, int Simulator, int Chain, int Node = -1);

/// <summary> Everything the overlay draws for one frame, in the character's model space. </summary>
internal sealed class PhysicsOverlayShapes
{
    public List<PhysicsOverlaySegment> Segments { get; } = [];
    public List<PhysicsOverlayCircle> Circles { get; } = [];
    public List<PhysicsOverlayMark> Marks { get; } = [];
    public List<PhysicsOverlayCapsule> Capsules { get; } = [];
    public List<PhysicsOverlaySphere> Spheres { get; } = [];
    public List<PhysicsOverlayChainCapsule> ChainCapsules { get; } = [];

    public bool IsEmpty => Segments.Count + Circles.Count + Marks.Count + Capsules.Count + Spheres.Count + ChainCapsules.Count == 0;
}

/// <summary>
/// What the builder shows on the character for the chains being edited: each chain's bones and tip,
/// the balls on its moving points, the swing cone of its bone, where its spring pulls, and the file's
/// collision shapes, lit when the chains bump into them. Built from the live pose (physics runs
/// before Customize+ scales bones, so offsets turn and move with a bone but never scale). Pure data,
/// testable without the game; anything a bone or frame is missing for is left out.
/// </summary>
internal static class PhysicsOverlayModel
{
    /// <summary> Lines drawn from the cone's point to its rim. </summary>
    public const int ConeLines = 4;

    /// <summary>
    /// The overlay for <paramref name="targets"/>. With <paramref name="allShapes"/> (the shapes view)
    /// every shape counts as used; otherwise the ones the chains bump into are lit shapes and the rest
    /// dim. The hovered control's part is lit, a hovered shape by name, and shows even when
    /// <paramref name="shown"/> leaves its part out. <paramref name="others"/> are other areas' chains,
    /// drawn as faint bones only. Ties and connectors draw between two drawn chains' points, pins from a
    /// drawn point to their bone; <paramref name="picked"/> gets a ring.
    /// </summary>
    public static PhysicsOverlayShapes Build(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> targets, bool allShapes,
        PhysicsOverlayHover hover, PhysicsSkeleton skeleton, Func<string, PhysicsFrame?> frame, PhysicsOverlayShown shown = PhysicsOverlayShown.All,
        IReadOnlyList<(int Simulator, int Chain)>? others = null, PhysicsPoint? picked = null,
        IReadOnlyList<PhysicsPoint>? selectedPoints = null, string? selectedShape = null)
    {
        var shapes = new PhysicsOverlayShapes();
        // Chains of areas turned off aren't in the file the game gets, so they draw nothing and bump into nothing.
        bool Active((int Simulator, int Chain) target) => target.Simulator >= 0 && target.Simulator < file.Simulators.Count && !file.Simulators[target.Simulator].Excluded &&
                                                          target.Chain >= 0 && target.Chain < file.Simulators[target.Simulator].Chains.Count;
        var active = targets.Where(Active).ToList();
        foreach (var (s, c) in active)
            Chain(file.Simulators[s], s, c, hover, skeleton, frame, shapes);
        Links(file, active, hover, frame, shapes);
        var ringPoints = new List<PhysicsPoint>();
        if (picked is { } single)
            ringPoints.Add(single);
        if (selectedPoints is not null)
            foreach (var p in selectedPoints)
                if (!ringPoints.Contains(p))
                    ringPoints.Add(p);
        foreach (var point in ringPoints)
            if (active.Contains((point.Simulator, point.Chain)) && PhysicsLinks.Exists(file, point) &&
                Places(file.Simulators[point.Simulator].Chains[point.Chain], frame)[point.Node] is { } at)
                shapes.Circles.Add(new PhysicsOverlayCircle(at, null, Math.Max(file.Simulators[point.Simulator].Chains[point.Chain].Nodes[point.Node].Radius + 0.005f, 0.01f),
                    PhysicsOverlayPart.Chain, true, point.Simulator, point.Chain, point.Node));
        foreach (var (s, c) in (others ?? []).Where(other => Active(other) && !active.Contains(other)))
            OtherChain(file.Simulators[s].Chains[c], s, c, hover, frame, shapes);
        Collision(file, active, allShapes, hover, frame, shapes, selectedShape);
        if (shown != PhysicsOverlayShown.All)
        {
            shapes.Segments.RemoveAll(segment => !Shows(shown, segment.Part, segment.Lit));
            shapes.Circles.RemoveAll(circle => !Shows(shown, circle.Part, circle.Lit));
            shapes.Marks.RemoveAll(mark => !Shows(shown, mark.Part, mark.Lit));
            shapes.Capsules.RemoveAll(capsule => !Shows(shown, capsule.Part, capsule.Lit));
            shapes.Spheres.RemoveAll(sphere => !Shows(shown, sphere.Part, sphere.Lit));
            shapes.ChainCapsules.RemoveAll(capsule => !Shows(shown, capsule.Part, capsule.Lit));
        }
        return shapes;
    }

    /// <summary> Whether an element draws: its part is ticked, or it's lit by the hovered control. </summary>
    private static bool Shows(PhysicsOverlayShown shown, PhysicsOverlayPart part, bool lit)
        => lit || shown.HasFlag(part switch
        {
            PhysicsOverlayPart.Chain => PhysicsOverlayShown.Chain,
            PhysicsOverlayPart.Tip => PhysicsOverlayShown.Tip,
            PhysicsOverlayPart.Cone => PhysicsOverlayShown.Cone,
            PhysicsOverlayPart.Spring => PhysicsOverlayShown.Spring,
            PhysicsOverlayPart.Link => PhysicsOverlayShown.Links,
            PhysicsOverlayPart.Shape => PhysicsOverlayShown.Shapes,
            PhysicsOverlayPart.OtherArea => PhysicsOverlayShown.OtherAreas,
            _ => PhysicsOverlayShown.OtherShapes,
        });

    private static void Chain(PhybSimulator simulator, int s, int index, PhysicsOverlayHover hover, PhysicsSkeleton skeleton, Func<string, PhysicsFrame?> frame,
        PhysicsOverlayShapes shapes)
    {
        var chain = simulator.Chains[index];
        var places = Places(chain, frame);
        var tipIndex = PhysicsKnobs.TipIndex(chain);
        // A control lights its part on every chain it edits; a part on the character only on its own chain; a panel row only its point.
        bool Lit(PhysicsOverlayPart part, int node) => hover.Part == part && hover.Link is null && (hover.Chain is not { } only || only == (s, index)) &&
                                                       (hover.Node < 0 || hover.Node == node);
        for (var n = 0; n < places.Count; n++)
        {
            if (places[n] is not { } at)
                continue;
            var chainLit = Lit(PhysicsOverlayPart.Chain, n);
            var tipLit = Lit(PhysicsOverlayPart.Tip, n);
            if (n > 0 && places[n - 1] is { } before)
                shapes.Segments.Add(new PhysicsOverlaySegment(before, at, PhysicsOverlayPart.Chain, chainLit, Simulator: s, Chain: index, Node: n));
            var tip = n == tipIndex;
            shapes.Marks.Add(new PhysicsOverlayMark(at, PhysicsOverlayPart.Chain, chainLit,
                tip && n > 0 ? Centimetres(Vector3.Distance(places[n - 1] ?? at, at)) : null, s, index, n));
            if (n > 0 && chain.Nodes[n].Radius > 1e-5f)
            {
                // On a capsule chain the point's ball is the round end of the capsule leading to it.
                if (chain.Type == 1 && places[n - 1] is { } from)
                    shapes.ChainCapsules.Add(new PhysicsOverlayChainCapsule(from, at, chain.Nodes[n].Radius, PhysicsOverlayPart.Tip, tipLit, s, index, n));
                else
                    shapes.Circles.Add(new PhysicsOverlayCircle(at, null, chain.Nodes[n].Radius, PhysicsOverlayPart.Tip, tipLit, s, index, n));
                if (tip)
                    shapes.Marks.Add(new PhysicsOverlayMark(at, PhysicsOverlayPart.Tip, tipLit, Centimetres(chain.Nodes[n].Radius), s, index, n));
            }
        }
        if (places.Count >= 2 && places[0] is { } apex && places[1] is { } next)
            Cone(chain, s, index, apex, next, Lit(PhysicsOverlayPart.Cone, 0), skeleton, frame, shapes);
        var main = PhysicsKnobs.MainSpring(simulator, index);
        for (var i = 0; i < simulator.Attracts.Count; i++)
        {
            var spring = simulator.Attracts[i];
            if (spring.Chain != index || spring.Node < 0 || spring.Node >= places.Count || places[spring.Node] is not { } pulled ||
                frame(spring.Bone.Text)?.Place(spring.Offset) is not { } anchor)
                continue;
            var link = new PhysicsLink(PhysicsLinkKind.Spring, s, i);
            // The spring slider lights the main spring; a panel row its own spring or the springs on its point.
            var lit = hover.Part == PhysicsOverlayPart.Spring && (hover.Chain is not { } only || only == (s, index)) &&
                      (hover.Link is { } row ? row == link : hover.Node >= 0 ? hover.Node == spring.Node : ReferenceEquals(spring, main));
            shapes.Segments.Add(new PhysicsOverlaySegment(pulled, anchor, PhysicsOverlayPart.Spring, lit, Dashed: true, Simulator: s, Chain: index, Node: spring.Node, Link: link));
            shapes.Marks.Add(new PhysicsOverlayMark(anchor, PhysicsOverlayPart.Spring, lit, PhysicsKnobs.SpringName(simulator, spring, skeleton), s, index, spring.Node, link));
        }
    }

    /// <summary> Ties and connectors between points of drawn chains, and pins from a drawn point to their bone; broken ones are skipped. </summary>
    private static void Links(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> active, PhysicsOverlayHover hover, Func<string, PhysicsFrame?> frame,
        PhysicsOverlayShapes shapes)
    {
        var places = new Dictionary<(int, int), List<Vector3?>>();
        Vector3? Place(PhysicsPoint point)
        {
            if (!active.Contains((point.Simulator, point.Chain)))
                return null;
            if (!places.TryGetValue((point.Simulator, point.Chain), out var chain))
                places[(point.Simulator, point.Chain)] = chain = Places(file.Simulators[point.Simulator].Chains[point.Chain], frame);
            return chain[point.Node];
        }
        bool Lit(PhysicsLink link, IReadOnlyList<PhysicsPoint> ends)
            => hover.Part == PhysicsOverlayPart.Link && (hover.Link is not { } row || row == link) &&
               (hover.Node < 0 || ends.Any(end => end.Node == hover.Node && hover.Chain == (end.Simulator, end.Chain)));
        foreach (var s in active.Select(target => target.Simulator).Distinct())
        {
            var simulator = file.Simulators[s];
            foreach (var (kind, count) in new[] { (PhysicsLinkKind.Tie, simulator.Springs.Count), (PhysicsLinkKind.Connector, simulator.Connectors.Count) })
                for (var i = 0; i < count; i++)
                {
                    var link = new PhysicsLink(kind, s, i);
                    var ends = PhysicsLinks.Ends(file, link);
                    if (ends.Count == 2 && Place(ends[0]) is { } a && Place(ends[1]) is { } b)
                        shapes.Segments.Add(new PhysicsOverlaySegment(a, b, PhysicsOverlayPart.Link, Lit(link, ends), kind == PhysicsLinkKind.Connector, s, ends[0].Chain,
                            ends[0].Node, link));
                }
            for (var i = 0; i < simulator.Pins.Count; i++)
            {
                var link = new PhysicsLink(PhysicsLinkKind.Pin, s, i);
                var ends = PhysicsLinks.Ends(file, link);
                if (ends.Count == 1 && Place(ends[0]) is { } at && frame(simulator.Pins[i].Bone.Text)?.Place(simulator.Pins[i].Offset) is { } anchor)
                {
                    var lit = Lit(link, ends);
                    shapes.Segments.Add(new PhysicsOverlaySegment(at, anchor, PhysicsOverlayPart.Link, lit, false, s, ends[0].Chain, ends[0].Node, link));
                    shapes.Marks.Add(new PhysicsOverlayMark(anchor, PhysicsOverlayPart.Link, lit, null, s, ends[0].Chain, ends[0].Node, link));
                }
            }
        }
    }

    /// <summary> Another area's chain: its bones and points only, all of the area lit while one of its chains is under the mouse. </summary>
    private static void OtherChain(PhybChain chain, int s, int index, PhysicsOverlayHover hover, Func<string, PhysicsFrame?> frame, PhysicsOverlayShapes shapes)
    {
        var places = Places(chain, frame);
        var lit = hover.Part == PhysicsOverlayPart.OtherArea && hover.Chain?.Simulator == s;
        for (var n = 0; n < places.Count; n++)
        {
            if (places[n] is not { } at)
                continue;
            // Each says its point, so a click opens it in the element panel.
            if (n > 0 && places[n - 1] is { } before)
                shapes.Segments.Add(new PhysicsOverlaySegment(before, at, PhysicsOverlayPart.OtherArea, lit, Simulator: s, Chain: index, Node: n));
            shapes.Marks.Add(new PhysicsOverlayMark(at, PhysicsOverlayPart.OtherArea, lit, null, s, index, n));
        }
    }

    /// <summary>
    /// Where each of a chain's points is: its bone's place, or for the empty tip the chain's offset from the bone before it.
    /// Points after the tip sit on their bones.
    /// </summary>
    private static List<Vector3?> Places(PhybChain chain, Func<string, PhysicsFrame?> frame)
    {
        var places = new List<Vector3?>(chain.Nodes.Count);
        var tip = PhysicsKnobs.TipIndex(chain);
        for (var n = 0; n < chain.Nodes.Count; n++)
        {
            var node = chain.Nodes[n];
            if (!node.Bone.IsEmpty)
                places.Add(frame(node.Bone.Text)?.Position);
            else if (n == tip && n > 0 && !chain.Nodes[n - 1].Bone.IsEmpty)
                places.Add(frame(chain.Nodes[n - 1].Bone.Text)?.Place(chain.LastBoneOffset));
            else
                places.Add(null);
        }
        return places;
    }

    /// <summary>
    /// The bone's swing cone: its point on the bone, its axis the cone offset turned by the bone's
    /// parent, as long as the bone's first segment, open as far as the swing limit. The rim is a ring
    /// about the axis, joined to the point by a few lines.
    /// </summary>
    private static void Cone(PhybChain chain, int s, int index, Vector3 apex, Vector3 next, bool lit, PhysicsSkeleton skeleton, Func<string, PhysicsFrame?> frame,
        PhysicsOverlayShapes shapes)
    {
        var bone = chain.Nodes[0];
        // Face, hair and gear bones too: a body physics file may swing those (earring bones on the face skeleton).
        if (bone.Bone.IsEmpty || skeleton.ParentOf(bone.Bone.Text) is not { Length: > 0 } parentName || frame(parentName) is not { } parent)
            return;
        var axis = parent.Turn(bone.ConeAxisOffset);
        var length = Vector3.Distance(apex, next);
        if (axis.LengthSquared() < 1e-10f || length < 1e-5f)
            return;
        axis = Vector3.Normalize(axis);
        var angle = Math.Clamp(bone.ConeMaxAngle, 0, MathF.PI);
        var center = apex + axis * length * MathF.Cos(angle);
        var radius = length * MathF.Sin(angle);
        // The cone is the root's: node 0.
        shapes.Circles.Add(new PhysicsOverlayCircle(center, axis, radius, PhysicsOverlayPart.Cone, lit, s, index, 0));
        var (u, v) = Basis(axis);
        for (var i = 0; i < ConeLines; i++)
        {
            var t = i * MathF.PI * 2 / ConeLines;
            var rim = center + (u * MathF.Cos(t) + v * MathF.Sin(t)) * radius;
            shapes.Segments.Add(new PhysicsOverlaySegment(apex, rim, PhysicsOverlayPart.Cone, lit, Simulator: s, Chain: index, Node: 0));
            if (i == 0)
                shapes.Marks.Add(new PhysicsOverlayMark(rim, PhysicsOverlayPart.Cone, lit, PhysicsTemplates.Degrees(angle).ToString("0", CultureInfo.InvariantCulture) + "°", s, index, 0));
        }
    }

    private static void Collision(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> targets, bool allShapes, PhysicsOverlayHover hover,
        Func<string, PhysicsFrame?> frame, PhysicsOverlayShapes shapes, string? selectedShape)
    {
        foreach (var capsule in file.Collision.Capsules)
        {
            if (frame(capsule.StartBone.Text)?.Place(capsule.StartOffset) is not { } a || frame(capsule.EndBone.Text)?.Place(capsule.EndOffset) is not { } b)
                continue;
            var (part, lit) = ShapeState(file, targets, allShapes, hover, capsule.Name.Text, selectedShape);
            shapes.Capsules.Add(new PhysicsOverlayCapsule(capsule.Name.Text, a, b, capsule.Radius, part, lit));
        }
        foreach (var sphere in file.Collision.Spheres)
        {
            if (frame(sphere.Bone.Text)?.Place(sphere.Offset) is not { } center)
                continue;
            var (part, lit) = ShapeState(file, targets, allShapes, hover, sphere.Name.Text, selectedShape);
            shapes.Spheres.Add(new PhysicsOverlaySphere(sphere.Name.Text, center, sphere.Thickness, part, lit));
        }
    }

    /// <summary>
    /// A shape the chains bump into (or any, in the shapes view) is a shape, the rest dim; a hovered one is lit, so an
    /// unticked shape lights grey, not green. A shape hover without a name lights every shape the chains bump into.
    /// The currently selected shape always renders lit as a shape so it stands out on the character.
    /// </summary>
    private static (PhysicsOverlayPart Part, bool Lit) ShapeState(PhybFile file, IReadOnlyList<(int Simulator, int Chain)> targets, bool allShapes,
        PhysicsOverlayHover hover, string name, string? selectedShape)
    {
        if (selectedShape != null && string.Equals(selectedShape, name, StringComparison.Ordinal))
            return (PhysicsOverlayPart.Shape, true);
        var used = allShapes || PhysicsCollisions.State(file, targets, name) != PhysicsBumps.None;
        var lit = hover.Part == PhysicsOverlayPart.Shape && (hover.Shape == name || hover.Shape == null && used);
        return (used ? PhysicsOverlayPart.Shape : PhysicsOverlayPart.OtherShape, lit);
    }

    /// <summary> A length in metres as the sliders show it, whatever the system's language: "14.0 cm". </summary>
    private static string Centimetres(float metres) => (metres * 100).ToString("0.0", CultureInfo.InvariantCulture) + " cm";

    /// <summary> Two unit directions at right angles to <paramref name="axis"/> and each other. </summary>
    public static (Vector3 U, Vector3 V) Basis(Vector3 axis)
    {
        var other = MathF.Abs(axis.X) < MathF.Abs(axis.Y) && MathF.Abs(axis.X) < MathF.Abs(axis.Z) ? Vector3.UnitX
            : MathF.Abs(axis.Y) < MathF.Abs(axis.Z) ? Vector3.UnitY : Vector3.UnitZ;
        var u = Vector3.Normalize(Vector3.Cross(axis, other));
        return (u, Vector3.Normalize(Vector3.Cross(axis, u)));
    }
}
