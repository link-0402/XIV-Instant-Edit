using System.Numerics;
using InstantEdit.Services.Skeletons;
using Ape;

namespace InstantEdit.Services.Physics;

/// <summary>
/// The breasts and butt cheeks APE's body reader finds on the triangles of the measured models, standing in the measuring
/// pose. It finds them where <see cref="PhysicsBody"/>'s points don't say: under a shirt of few points, or on a body without
/// butt bones. Never on a Lalafell or child.
/// </summary>
internal sealed class PhysicsBodyShape
{
    private readonly BodyShape shape;
    private readonly Matrix4x4[] model;

    private PhysicsBodyShape(BodyShape shape, Matrix4x4[] model) => (this.shape, this.model) = (shape, model);

    /// <summary>
    /// Measures the body, hands, legs and feet among <paramref name="models"/> on a character of <paramref name="race"/>, posed
    /// by <paramref name="pose"/>. <paramref name="deformers"/> is the <c>human.pbd</c> the character is drawn with; models of
    /// other races stay as they are without it. A model that can't be read is left out.
    /// </summary>
    public static PhysicsBodyShape Measure(IEnumerable<PhysicsBodyModel> models, PhysicsSkeleton skeleton, ushort race, byte[]? deformers,
        IReadOnlyDictionary<string, PhysicsFrame> pose)
    {
        // The files are read already, so each goes by its place in the list.
        var worn = models.Where(model => model.Accessory is null).ToList();
        var reader = new BodyReader(file => file == RacialDeformer.GamePath ? deformers : worn[int.Parse(file)].Bytes);
        var body = reader.Read(new CharacterInput(race, [Skeleton(skeleton)],
            [.. worn.Select((model, i) => new ModelInput(i.ToString(), model.GamePath, model.EnabledAttributes ?? uint.MaxValue, model.EnabledShapes))],
            RacialDeformer.GamePath));
        return new PhysicsBodyShape(body.Shape(), Array.ConvertAll(body.Bones, bone => pose.TryGetValue(bone.Name, out var frame)
            ? new BoneTransform(frame.Position, frame.Rotation, frame.Scale).Matrix
            : bone.Reference));
    }

    /// <summary> The ball that follows a breast's skin, or the cloth on it, in model space; null without one. </summary>
    public (Vector3 Centre, float Radius)? Breast(bool left) => shape.Breast(left)?.At(model);

    /// <summary> The ball that follows a butt cheek, found by its place on a body without butt bones; null without one. </summary>
    public (Vector3 Centre, float Radius)? Cheek(bool left) => shape.Butt(left)?.At(model);

    /// <summary> Every bone of the character with a rest place, the body's first, parents before their children. </summary>
    private static SkeletonInput Skeleton(PhysicsSkeleton skeleton)
    {
        var names = new List<string>();
        var parents = new List<int>();
        var places = new List<BoneTransform>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in skeleton.Body.Select(bone => bone.Name).Concat(skeleton.Names))
            Add(name);
        return new SkeletonInput([.. names], [.. parents], [.. places]);

        int Add(string name)
        {
            if (index.TryGetValue(name, out var known))
                return known;
            if (skeleton.Rest(name) is not { } bone)
                return -1;
            // Until it has its own place, so a skeleton whose parents run in a ring ends.
            index[name] = -1;
            var parent = bone.Parent.Length > 0 ? Add(bone.Parent) : -1;
            index[name] = names.Count;
            names.Add(name);
            parents.Add(parent);
            places.Add(new BoneTransform(bone.Position, bone.Rotation, Vector3.One));
            return index[name];
        }
    }
}
