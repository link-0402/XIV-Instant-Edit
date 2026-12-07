using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.Skeletons;

namespace InstantEdit.Services.Materials;

/// <summary>
/// The math of picking a spot on the character: the mouse's ray into the world, the triangle it hits,
/// the hit's UV, and a vertex moved by the live pose.
/// </summary>
public static class PickMath
{
    /// <summary>
    /// The world ray under <paramref name="mouse"/>, from the camera, one unit long: the inverse of
    /// <c>PoseGizmo.Project</c> through <paramref name="view"/> times <paramref name="projection"/>, screen Y down.
    /// </summary>
    public static (Vector3 Origin, Vector3 Direction) Ray(Matrix4x4 view, Matrix4x4 projection, Vector2 mouse, Vector2 viewportOrigin, Vector2 viewportSize)
    {
        var at = (mouse - viewportOrigin) / viewportSize;
        var ndc = new Vector2(at.X * 2 - 1, 1 - at.Y * 2);
        Matrix4x4.Invert(view, out var camera);
        Matrix4x4.Invert(projection, out var toView);
        // Depth 0.5 is in front of the camera with either depth range (-1 to 1, or the game's reversed 0 to 1). Through the
        // projection alone the camera sits at the origin, so the point is the direction, which the camera's turn takes into
        // the world: inverting the view and projection together loses float precision far from the world's origin.
        var point = Vector4.Transform(new Vector4(ndc, 0.5f, 1), toView);
        var direction = Vector3.TransformNormal(new Vector3(point.X, point.Y, point.Z) / point.W, camera);
        return (camera.Translation, Vector3.Normalize(direction));
    }

    /// <summary>
    /// Whether the ray hits the triangle, from either side (Möller-Trumbore), and only ahead of
    /// <paramref name="origin"/>. <paramref name="barycentric"/> holds the weights of <paramref name="b"/> and <paramref name="c"/>.
    /// </summary>
    public static bool Hit(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float distance, out Vector2 barycentric)
    {
        distance = 0;
        barycentric = default;
        var (ab, ac) = (b - a, c - a);
        var p = Vector3.Cross(direction, ac);
        var det = Vector3.Dot(ab, p);
        if (MathF.Abs(det) < 1e-12f)
            return false;
        var s = origin - a;
        var u = Vector3.Dot(s, p) / det;
        if (u is < 0 or > 1)
            return false;
        var q = Vector3.Cross(s, ab);
        var v = Vector3.Dot(direction, q) / det;
        if (v < 0 || u + v > 1)
            return false;
        var t = Vector3.Dot(ac, q) / det;
        // Also false for NaN: a corner or ray that isn't a number never hits.
        if (!(t > 0))
            return false;
        (distance, barycentric) = (t, new Vector2(u, v));
        return true;
    }

    /// <summary>
    /// A vertex where the pose puts it: the weighted mean of its place under each of its bones, indexed into
    /// <paramref name="palette"/> (see <see cref="Joint"/>). A bone of -1, or outside the palette, is left out
    /// and the other weights count in full; a vertex without weight gets NaN, which <see cref="Hit"/> never hits.
    /// </summary>
    public static Vector3 Skin(Vector3 position, ReadOnlySpan<int> bones, ReadOnlySpan<float> weights, ReadOnlySpan<Matrix4x4> palette)
    {
        var skinned = Vector3.Zero;
        var total = 0f;
        for (var i = 0; i < Math.Min(bones.Length, weights.Length); i++)
            if (weights[i] > 0 && bones[i] >= 0 && bones[i] < palette.Length)
            {
                skinned += Vector3.Transform(position, palette[bones[i]]) * weights[i];
                total += weights[i];
            }
        return total > 0 ? skinned / total : new Vector3(float.NaN);
    }

    /// <summary>Each bone's place at rest in its skeleton's model space, from its reference transform (relative to its parent) and its parent's place.</summary>
    internal static Matrix4x4[] Bind(IReadOnlyList<BoneTransform> reference, IReadOnlyList<short> parents)
    {
        var bind = new Matrix4x4[reference.Count];
        for (var i = 0; i < bind.Length; i++)
        {
            var local = CharacterWeaponPlacer.Matrix(reference[i], rigid: false);
            var parent = i < parents.Count ? parents[i] : -1;
            bind[i] = parent >= 0 && parent < i ? local * bind[parent] : local;
        }
        return bind;
    }

    /// <summary>
    /// What moves a vertex from where the model has it to where the bone's pose puts it: back from the bone's
    /// bind place, then through its pose. System.Numerics uses row vectors, so the inverse bind comes first.
    /// </summary>
    public static Matrix4x4 Joint(Matrix4x4 bind, Matrix4x4 pose)
        => Matrix4x4.Invert(bind, out var inverse) ? inverse * pose : pose;

    /// <summary>A racial deformer matrix for row vectors: the deformer's rows act on column vectors, so this is their transpose.</summary>
    internal static Matrix4x4 Matrix(RacialDeformer.Affine affine) => new(
        affine.X.X, affine.Y.X, affine.Z.X, 0,
        affine.X.Y, affine.Y.Y, affine.Z.Y, 0,
        affine.X.Z, affine.Y.Z, affine.Z.Z, 0,
        affine.X.W, affine.Y.W, affine.Z.W, 1);

    /// <summary>The UV at a hit, from the corners' UVs and <see cref="Hit"/>'s barycentric weights.</summary>
    public static Vector2 Uv(Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 barycentric)
        => uvA * (1 - barycentric.X - barycentric.Y) + uvB * barycentric.X + uvC * barycentric.Y;
}
