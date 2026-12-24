using System.Numerics;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Physics;

/// <summary> A bone's place in model space, in Havok's order: scaled, then turned, then moved. </summary>
internal readonly record struct PhysicsFrame(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static PhysicsFrame Rest(Vector3 position, Quaternion rotation) => new(position, rotation, Vector3.One);

    /// <summary> A point in the bone's space, its scale included, in model space. </summary>
    public Vector3 ToModel(Vector3 local) => Position + Vector3.Transform(local * Scale, Rotation);

    /// <summary> A model-space point in the bone's space, its scale included. </summary>
    public Vector3 ToLocal(Vector3 model)
    {
        var turned = Vector3.Transform(model - Position, Quaternion.Conjugate(Rotation));
        return new Vector3(Divide(turned.X, Scale.X), Divide(turned.Y, Scale.Y), Divide(turned.Z, Scale.Z));
    }

    /// <summary>
    /// Where an offset a physics file gives from this bone is in model space. Physics runs before
    /// Customize+ and the bust slider scale bones, so offsets turn and move with the bone but never scale.
    /// </summary>
    public Vector3 Place(Vector3 offset) => Position + Vector3.Transform(offset, Rotation);

    /// <summary> The offset <see cref="Place"/> puts at a model-space point: without scale, unlike <see cref="ToLocal"/>. </summary>
    public Vector3 OffsetTo(Vector3 model) => Vector3.Transform(model - Position, Quaternion.Conjugate(Rotation));

    /// <summary> A direction in the bone's space, in model space, without scale. </summary>
    public Vector3 Turn(Vector3 direction) => Vector3.Transform(direction, Rotation);

    private static float Divide(float value, float by) => MathF.Abs(by) > 1e-6f ? value / by : value;
}

/// <summary>
/// A model the character draws, to measure: its file, the racial deformer that reshapes it for the
/// character (null for the character's own race), and the parts and shapes it turns on (null parts
/// counts every part). <paramref name="Accessory"/> names its slot when it's an accessory's (5 to 9), and
/// <paramref name="GamePath"/> is the path it is loaded as, whose race says what it was made for.
/// </summary>
internal sealed record PhysicsBodyModel(string Name, byte[] Bytes, RacialDeformer? Deformer, uint? EnabledAttributes, uint EnabledShapes,
    string? Accessory = null, string GamePath = "");

/// <summary>
/// The body as the game draws it this frame: every drawn part of the body models (skin, and the
/// underwear of the game's own smallclothes), posed through the live skeleton the way the game's
/// vertex shader poses it (racial deformer, rest pose, live pose), so Customize+, the bust slider and
/// the animation are all in. Each point keeps its heaviest bones and their weights, which tell the arm
/// from the chest it rests against, and the breast flesh that a body mod's spine bone partly carries
/// from the rest of the chest. Pure data, testable without the game.
/// </summary>
internal sealed class PhysicsBody
{
    /// <summary> How many bones each point keeps, heaviest first. </summary>
    public const int Influences = 4;

    private readonly Dictionary<string, int> boneIndex;

    private PhysicsBody(string[] bones, Vector3[] points, Vector3[] normals, int[] pointBones, float[] pointWeights, float[] areas,
        string?[] pointAccessory, IReadOnlyDictionary<string, PhysicsFrame> pose, IReadOnlyList<string> models, int missingBones, int[]? triangles = null)
    {
        Bones = bones;
        Points = points;
        Normals = normals;
        PointBones = pointBones;
        PointWeights = pointWeights;
        Areas = areas;
        PointAccessory = pointAccessory;
        Pose = pose;
        Models = models;
        MissingBones = missingBones;
        Triangles = triangles ?? [];
        boneIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < bones.Length; i++)
            boneIndex.TryAdd(bones[i], i);
    }

    /// <summary> The bones that move some point, which <see cref="PointBones"/> index. </summary>
    public IReadOnlyList<string> Bones { get; }

    /// <summary> The drawn skin's points in model space. </summary>
    public Vector3[] Points { get; }

    /// <summary> Which way the skin faces at each point, outward, as posed; zero where no drawn triangle says. </summary>
    public Vector3[] Normals { get; }

    /// <summary> Point p's bones from p × <see cref="Influences"/> on, heaviest first: indices into <see cref="Bones"/>, or -1. </summary>
    public int[] PointBones { get; }

    /// <summary> The weights of <see cref="PointBones"/>, adding up to 1 for each point. </summary>
    public float[] PointWeights { get; }

    /// <summary> How much skin each point stands for: a third of its drawn triangles' area. </summary>
    public float[] Areas { get; }

    /// <summary> The accessory slot each point's model is on ("right ring"), or null for the body, hands, legs and feet. </summary>
    public string?[] PointAccessory { get; }

    /// <summary> The live skeleton, by bone name, as the game drew it. </summary>
    public IReadOnlyDictionary<string, PhysicsFrame> Pose { get; }

    /// <summary> The models measured, by name. </summary>
    public IReadOnlyList<string> Models { get; }

    /// <summary> How many model bones the skeleton lacks: their points stay where the model has them. </summary>
    public int MissingBones { get; }

    /// <summary>
    /// The drawn triangles, three indices into <see cref="Points"/> each, wound counter-clockwise seen from outside; empty for a
    /// body not measured from models, and past <see cref="Symmetric"/>.
    /// </summary>
    public int[] Triangles { get; }

    public int BoneIndex(string bone) => boneIndex.GetValueOrDefault(bone, -1);

    /// <summary> A body from points already posed, such as a measurement kept from before or a test's. </summary>
    internal static PhysicsBody Of(IReadOnlyList<string> bones, Vector3[] points, int[] pointBones, float[] pointWeights, float[] areas,
        IReadOnlyDictionary<string, PhysicsFrame> pose, Vector3[]? normals = null, string?[]? accessory = null, int[]? triangles = null)
    {
        if (pointBones.Length != points.Length * Influences || pointWeights.Length != pointBones.Length || areas.Length != points.Length ||
            normals is { } given && given.Length != points.Length || accessory is { } slots && slots.Length != points.Length)
            throw new ArgumentException("Each point needs its bones, weights and area.");
        return new PhysicsBody(bones.ToArray(), points, normals ?? new Vector3[points.Length], pointBones, pointWeights, areas,
            accessory ?? new string?[points.Length], pose, [], 0, triangles);
    }

    /// <summary> The bone that moves point <paramref name="point"/> most. </summary>
    public int Owner(int point) => PointBones[point * Influences];

    /// <summary>
    /// How much of point <paramref name="point"/> these bones move, from 0 to 1. A point of an accessory's model counts only
    /// with <paramref name="accessories"/>, where an area measures its own part: a ring moves with the hand, but isn't its thickness.
    /// </summary>
    public float WeightOn(int point, IReadOnlySet<int> bones, bool accessories = false)
    {
        if (!accessories && PointAccessory[point] != null)
            return 0;
        var total = 0f;
        for (var i = 0; i < Influences; i++)
        {
            var bone = PointBones[point * Influences + i];
            if (bone >= 0 && bones.Contains(bone))
                total += PointWeights[point * Influences + i];
        }
        return total;
    }

    /// <summary>
    /// Poses the drawn skin of <paramref name="models"/>: each point moves with each of its bones by the
    /// bone's racial deformer, then from the bone's <paramref name="rest"/> place to its <paramref name="pose"/>
    /// place, blended by weight. Throws <see cref="InvalidDataException"/> when nothing is drawn.
    /// </summary>
    public static PhysicsBody Measure(IEnumerable<PhysicsBodyModel> models, IReadOnlyDictionary<string, PhysicsFrame> rest,
        IReadOnlyDictionary<string, PhysicsFrame> pose)
    {
        var bones = new List<string>();
        var boneIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var points = new List<Vector3>();
        var normals = new List<Vector3>();
        var pointBones = new List<int>();
        var pointWeights = new List<float>();
        var areas = new List<float>();
        var accessory = new List<string?>();
        var names = new List<string>();
        var drawn = new List<int>();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var heaviest = new int[Influences];
        var heaviestWeights = new float[Influences];
        foreach (var model in models)
        {
            ModelMesh mesh;
            try { mesh = ModelMeshReader.Read(model.Bytes, shapes: model.EnabledShapes != 0, skin: true); }
            // An accessory the reader can't read, like an old earring, only leaves out the bit of an area it may carry.
            catch (Exception e) when (model.Accessory != null && e is InvalidDataException or NotSupportedException)
            {
                continue;
            }
            if (mesh.Bones.Count == 0)
                continue;
            names.Add(model.Name);
            // Per model bone: its racial deformer, and its rest and live places (null when the skeleton lacks it).
            var deformers = mesh.Bones.Select(bone => model.Deformer?.For(bone) ?? RacialDeformer.Affine.Identity).ToArray();
            var places = mesh.Bones.Select(bone => rest.TryGetValue(bone, out var from) && pose.TryGetValue(bone, out var to)
                ? ((PhysicsFrame From, PhysicsFrame To)?)(from, to)
                : null).ToArray();
            var ids = new int[mesh.Bones.Count];
            for (var b = 0; b < ids.Length; b++)
            {
                if (places[b] is null)
                    missing.Add(mesh.Bones[b]);
                if (!boneIds.TryGetValue(mesh.Bones[b], out ids[b]))
                {
                    ids[b] = boneIds[mesh.Bones[b]] = bones.Count;
                    bones.Add(mesh.Bones[b]);
                }
            }

            var swaps = ShapeSwaps(mesh, model.EnabledShapes);
            foreach (var part in mesh.Meshes)
            {
                if (part.Skin is not { } skin)
                    continue;
                swaps.TryGetValue(part.MeshIndex, out var swap);
                // The drawn triangles, through the shapes the model turns on.
                var triangles = new List<int>();
                foreach (var submesh in part.Submeshes)
                {
                    // The game draws a part only while all of its attributes are enabled.
                    if (model.EnabledAttributes is { } enabled && (submesh.AttributeMask & ~enabled) != 0)
                        continue;
                    for (var i = 0; i < submesh.Indices.Length; i++)
                        triangles.Add(swap is not null && swap.TryGetValue(submesh.MeshIndexStart + i, out var swapped) ? swapped : submesh.Indices[i]);
                }
                var pointOf = new Dictionary<int, int>();
                foreach (var vertex in triangles)
                {
                    if (pointOf.ContainsKey(vertex))
                        continue;
                    if (Skinned(part.Positions[vertex], skin, vertex, deformers, places, heaviest, heaviestWeights) is not { } posed)
                    {
                        pointOf[vertex] = -1;
                        continue;
                    }
                    pointOf[vertex] = points.Count;
                    points.Add(posed);
                    normals.Add(Vector3.Zero);
                    areas.Add(0);
                    accessory.Add(model.Accessory);
                    for (var i = 0; i < Influences; i++)
                    {
                        pointBones.Add(heaviest[i] >= 0 ? ids[heaviest[i]] : -1);
                        pointWeights.Add(heaviestWeights[i]);
                    }
                }
                // Each point stands for a third of the skin of its triangles, so dense and sparse meshes count alike.
                for (var t = 0; t + 2 < triangles.Count; t += 3)
                {
                    int a = pointOf[triangles[t]], b = pointOf[triangles[t + 1]], c = pointOf[triangles[t + 2]];
                    if (a < 0 || b < 0 || c < 0)
                        continue;
                    var face = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
                    var third = face.Length() / 6;
                    if (!float.IsFinite(third))
                        continue;
                    areas[a] += third;
                    areas[b] += third;
                    areas[c] += third;
                    // Faces point out the way the model's own normals do, whichever way its triangles wind.
                    var outward = Outward(part, triangles[t], triangles[t + 1], triangles[t + 2]);
                    drawn.AddRange(outward < 0 ? [a, c, b] : [a, b, c]);
                    face *= outward;
                    normals[a] += face;
                    normals[b] += face;
                    normals[c] += face;
                }
            }
        }
        if (points.Count == 0)
            throw new InvalidDataException("None of your body's skin is visible, so there is nothing to measure.");
        for (var i = 0; i < normals.Count; i++)
            normals[i] = normals[i].LengthSquared() > 1e-20f ? Vector3.Normalize(normals[i]) : Vector3.Zero;
        return new PhysicsBody(bones.ToArray(), points.ToArray(), normals.ToArray(), pointBones.ToArray(), pointWeights.ToArray(), areas.ToArray(),
            accessory.ToArray(), pose, names, missing.Count, drawn.ToArray());
    }

    /// <summary> 1 when a triangle of the unposed model winds the way its vertex normals face, -1 when the other way. </summary>
    private static float Outward(ModelMeshPart part, int a, int b, int c)
    {
        if (part.Normals.Length <= Math.Max(a, Math.Max(b, c)) || part.Positions.Length <= Math.Max(a, Math.Max(b, c)))
            return 1;
        var face = Vector3.Cross(part.Positions[b] - part.Positions[a], part.Positions[c] - part.Positions[a]);
        return Vector3.Dot(face, part.Normals[a] + part.Normals[b] + part.Normals[c]) < 0 ? -1 : 1;
    }

    /// <summary>
    /// A vertex posed by its skin; <paramref name="heaviest"/> gets its heaviest model bones (-1 for none),
    /// heaviest first, and <paramref name="heaviestWeights"/> their share of its weight. Null without any weight.
    /// </summary>
    private static Vector3? Skinned(Vector3 vertex, ModelSkin skin, int index, RacialDeformer.Affine[] deformers,
        (PhysicsFrame From, PhysicsFrame To)?[] places, int[] heaviest, float[] heaviestWeights)
    {
        Array.Fill(heaviest, -1);
        Array.Clear(heaviestWeights);
        var sum = Vector3.Zero;
        var total = 0f;
        for (var i = 0; i < skin.Influences; i++)
        {
            var slot = index * skin.Influences + i;
            var bone = skin.Bones[slot];
            var weight = skin.Weights[slot];
            if (bone < 0 || bone >= deformers.Length || weight <= 0)
                continue;
            var point = deformers[bone].Point(vertex);
            if (places[bone] is { } place)
                point = place.To.ToModel(place.From.ToLocal(point));
            sum += weight * point;
            total += weight;
            Keep(bone, weight, heaviest, heaviestWeights);
        }
        if (total <= 1e-6f)
            return null;
        for (var i = 0; i < heaviestWeights.Length; i++)
            heaviestWeights[i] /= total;
        var posed = sum / total;
        return float.IsFinite(posed.X) && float.IsFinite(posed.Y) && float.IsFinite(posed.Z) ? posed : null;
    }

    // Keeps the heaviest bones, heaviest first; a bone named twice adds up.
    private static void Keep(int bone, float weight, int[] bones, float[] weights)
    {
        var at = Array.IndexOf(bones, bone);
        if (at >= 0)
        {
            weight += weights[at];
            for (var j = at; j < bones.Length - 1; j++)
            {
                bones[j] = bones[j + 1];
                weights[j] = weights[j + 1];
            }
            bones[^1] = -1;
            weights[^1] = 0;
        }
        for (var i = 0; i < bones.Length; i++)
        {
            if (bones[i] >= 0 && weights[i] >= weight)
                continue;
            for (var j = bones.Length - 1; j > i; j--)
            {
                bones[j] = bones[j - 1];
                weights[j] = weights[j - 1];
            }
            bones[i] = bone;
            weights[i] = weight;
            return;
        }
    }

    // Shapes swap some of a mesh's indices for their own vertices; later shapes win, as the game applies them in order.
    private static Dictionary<int, Dictionary<int, int>> ShapeSwaps(ModelMesh mesh, uint enabledShapes)
    {
        var swaps = new Dictionary<int, Dictionary<int, int>>();
        for (var s = 0; s < mesh.Shapes.Count && s < 32; s++)
        {
            if ((enabledShapes & (1u << s)) == 0)
                continue;
            foreach (var shapeMesh in mesh.Shapes[s].Meshes)
            {
                if (!swaps.TryGetValue(shapeMesh.MeshIndex, out var swap))
                    swaps[shapeMesh.MeshIndex] = swap = [];
                for (var i = 0; i < shapeMesh.Indices.Length; i++)
                    swap[shapeMesh.Indices[i]] = shapeMesh.Vertices[i];
            }
        }
        return swaps;
    }

    /// <summary> How close a bone and its other side's must be, mirrored, to count as shaped alike: a millimetre, a degree and half a percent of scale. </summary>
    private const float EvenDistance = 0.001f, EvenDegrees = 1f, EvenScale = 0.005f;

    /// <summary>
    /// The body with its sides averaged where they are shaped alike, so a body mod whose weights or vertices differ a little
    /// between the sides measures the same on both. A point whose bones all sit as mirror images of their other side's (each
    /// bone's move from its <paramref name="rest"/> place, within <see cref="EvenDistance"/>, <see cref="EvenDegrees"/> and
    /// <see cref="EvenScale"/>) gets a mirrored twin on the other side, each counting half; those bones become exact mirrors.
    /// A centre bone is its own other side. Bones the pose shapes differently, such as a Customize+ profile with other values
    /// per side, keep their own skin; <paramref name="uneven"/> names them once (the left one), when their rest places are mirrors.
    /// </summary>
    public PhysicsBody Symmetric(IReadOnlyDictionary<string, PhysicsFrame> rest, out IReadOnlyList<string> uneven)
    {
        static Vector3 Flip(Vector3 value) => value with { X = -value.X };
        // A model-space turn seen in a mirror: about the mirrored axis, the other way round.
        static Quaternion FlipTurn(Quaternion turn) => new(turn.X, -turn.Y, -turn.Z, turn.W);
        static Quaternion Moved(PhysicsFrame frame, PhysicsFrame from) => Quaternion.Normalize(frame.Rotation * Quaternion.Conjugate(from.Rotation));
        static float Degrees(Quaternion a, Quaternion b) => 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a, b)), 0, 1)) * 180 / MathF.PI;

        bool RestEven(string bone, string other)
            => rest.TryGetValue(bone, out var a) && rest.TryGetValue(other, out var b) && Vector3.Distance(a.Position, Flip(b.Position)) <= EvenDistance;
        bool Even(string bone, string other)
            => RestEven(bone, other) && Pose.TryGetValue(bone, out var a) && Pose.TryGetValue(other, out var b) &&
               Vector3.Distance(a.Position, Flip(b.Position)) <= EvenDistance && Vector3.Distance(a.Scale, b.Scale) <= EvenScale &&
               Degrees(Moved(a, rest[bone]), FlipTurn(Moved(b, rest[other]))) <= EvenDegrees;

        var pose = new Dictionary<string, PhysicsFrame>(Pose, StringComparer.Ordinal);
        foreach (var bone in Pose.Keys)
        {
            var other = PhysicsAreas.Mirror(bone) ?? bone;
            // Each pair once, from its left bone.
            if (bone.EndsWith("_r", StringComparison.Ordinal) && Pose.ContainsKey(other) || !Even(bone, other))
                continue;
            PhysicsFrame a = Pose[bone], b = Pose[other];
            var position = (a.Position + Flip(b.Position)) / 2;
            Quaternion moved = Moved(a, rest[bone]), mirrored = FlipTurn(Moved(b, rest[other]));
            var turn = Quaternion.Normalize(moved + (Quaternion.Dot(moved, mirrored) < 0 ? -mirrored : mirrored));
            var scale = (a.Scale + b.Scale) / 2;
            pose[bone] = new PhysicsFrame(position, Quaternion.Normalize(turn * rest[bone].Rotation), scale);
            pose[other] = new PhysicsFrame(Flip(position), Quaternion.Normalize(FlipTurn(turn) * rest[other].Rotation), scale);
        }

        var bones = Bones.ToList();
        var twin = new int[bones.Count];
        var even = new bool[bones.Count];
        var unevenNames = new List<string>();
        for (var i = 0; i < twin.Length; i++)
        {
            var other = PhysicsAreas.Mirror(bones[i]) ?? bones[i];
            even[i] = Even(bones[i], other);
            if (!even[i])
            {
                twin[i] = -1;
                var left = bones[i].EndsWith("_r", StringComparison.Ordinal) ? other : bones[i];
                if (RestEven(bones[i], other) && Pose.ContainsKey(bones[i]) && Pose.ContainsKey(other) && !unevenNames.Contains(left))
                    unevenNames.Add(left);
                continue;
            }
            if (BoneIndex(other) is var index and >= 0)
                twin[i] = index;
            else
            {
                twin[i] = bones.Count;
                bones.Add(other);
            }
        }
        uneven = unevenNames;

        var points = Points.ToList();
        var normals = Normals.ToList();
        var pointBones = PointBones.ToList();
        var pointWeights = PointWeights.ToList();
        var areas = Areas.ToList();
        var accessory = PointAccessory.ToList();
        for (var p = 0; p < Points.Length; p++)
        {
            var mirrors = true;
            for (var i = 0; i < Influences && mirrors; i++)
                if (PointBones[p * Influences + i] is var bone and >= 0 && PointWeights[p * Influences + i] > 0 && !even[bone])
                    mirrors = false;
            if (!mirrors)
                continue;
            areas[p] = Areas[p] / 2;
            points.Add(Flip(Points[p]));
            normals.Add(Flip(Normals[p]));
            areas.Add(Areas[p] / 2);
            accessory.Add(PointAccessory[p]);
            for (var i = 0; i < Influences; i++)
            {
                var bone = PointBones[p * Influences + i];
                pointBones.Add(bone >= 0 && PointWeights[p * Influences + i] > 0 ? twin[bone] : -1);
                pointWeights.Add(bone >= 0 ? PointWeights[p * Influences + i] : 0);
            }
        }
        return new PhysicsBody(bones.ToArray(), points.ToArray(), normals.ToArray(), pointBones.ToArray(), pointWeights.ToArray(), areas.ToArray(),
            accessory.ToArray(), pose, Models, MissingBones);
    }

    /// <summary> The skeleton's rest places in model space, from each bone's rest place relative to its parent. </summary>
    public static Dictionary<string, PhysicsFrame> RestPose(PhysicsSkeleton skeleton)
    {
        var frames = new Dictionary<string, PhysicsFrame>(StringComparer.Ordinal);
        foreach (var bone in skeleton.Body)
            Resolve(bone, 0);
        return frames;

        PhysicsFrame Resolve(PhysicsBone bone, int depth)
        {
            if (frames.TryGetValue(bone.Name, out var known))
                return known;
            var rotation = Quaternion.Normalize(bone.Rotation);
            // Havok's composition: the parent turns and moves the child; rest poses have no scale.
            var frame = depth < 512 && skeleton.Get(bone.Parent) is { } parent && parent.Name != bone.Name
                ? Resolve(parent, depth + 1) is var up
                    ? PhysicsFrame.Rest(up.Position + Vector3.Transform(bone.Position, up.Rotation), Quaternion.Normalize(up.Rotation * rotation))
                    : default
                : PhysicsFrame.Rest(bone.Position, rotation);
            frames[bone.Name] = frame;
            return frame;
        }
    }
}
