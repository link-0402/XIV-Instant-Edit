using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Services.Skeletons;
using InstantEdit.Ui.Pose;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The math behind picking a row on the character: the index texture read around the picked spot, the row
/// it shows most, the mouse ray, the triangle it hits and the hit's UV, and the posed mesh's skinning.
/// </summary>
internal static class LookScenarios
{
    public static void Run()
    {
        SampleAtStaysInsideThePairAndWrapsUv();
        DominantRowTakesTheTopRowOnATie();
        RayThroughTheCentreLooksForward();
        RayLandsOnTheMouseThroughAMovedCamera();
        RayKeepsItsDirectionFarFromTheOrigin();
        HitFindsTheNearestFrontTriangle();
        HitGivesBarycentricUv();
        HitRefusesCornersThatAreNotNumbers();
        SkinBlendsTwoBones();
        SkinTurnsAboutTheBoneJoint();
        SkinLeavesOutBonesTheTableLacks();
        BindPoseLeavesTheMeshInPlace();
        DeformerMatrixMovesLikeTheDeformer();
        JointsReshapeThenPoseThenPlace();
        BonesComeFromTheFirstSkeletonThatHasThem();
        MeshesWithoutWeightsMoveWithTheirDrawObject();
        TraceTakesTheNearestDrawnPart();
        TraceSkipsUnweightedVertices();
        TraceUsesTheEnabledShapes();
        SourceRulesFollowTheShader();
        ModelGamePathPrefersTheCharactersRace();
        SlotNamesFollowTheGearSlots();
    }

    private static DecodedTexture Solid(int w, int h, Func<int, int, (byte B, byte G, byte R, byte A)> texel)
    {
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var (b, g, r, a) = texel(x, y);
                var i = (y * w + x) * 4;
                (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (b, g, r, a);
            }
        return new DecodedTexture(bgra, w, h, w, h, 0, 1);
    }

    private static bool Near(float a, float b, float tolerance = 1e-4f) => MathF.Abs(a - b) <= tolerance;

    private static bool Near(Vector2 a, Vector2 b, float tolerance = 1e-4f) => Near(a.X, b.X, tolerance) && Near(a.Y, b.Y, tolerance);

    private static bool Near(Vector3 a, Vector3 b, float tolerance = 1e-4f) => Near(a.X, b.X, tolerance) && Near(a.Y, b.Y, tolerance) && Near(a.Z, b.Z, tolerance);

    private static void SampleAtStaysInsideThePairAndWrapsUv()
    {
        // 8x8: column 2 picks pair 5 at green 0, every other texel pair 3 at green 100 + 10 x.
        var index = Solid(8, 8, (x, _) => x == 2 ? ((byte)0, (byte)0, (byte)85, (byte)255) : ((byte)0, (byte)(100 + 10 * x), (byte)51, (byte)255));
        var near = LookMath.SampleAt(index, new Vector2(0.1f, 0.1f));
        var wrapped = LookMath.SampleAt(index, new Vector2(1.1f, 0.1f));
        Require(near.Pair == 3 && Near(near.TopWeight, 120f / 255f), "a sample averages the green of nearby texels of its own pair only");
        Require(wrapped.Pair == near.Pair && Near(wrapped.TopWeight, near.TopWeight), "UVs past 1 wrap");
        var other = LookMath.SampleAt(index, new Vector2(0.3f, 0.1f));
        Require(other.Pair == 5 && Near(other.TopWeight, 0f), "the pair is the one under the UV");
    }

    private static void DominantRowTakesTheTopRowOnATie()
    {
        Require(LookMath.DominantRow(3, 0.5f) == 6, "a tie gives the top row");
        Require(LookMath.DominantRow(3, 0.49f) == 7 && LookMath.DominantRow(0, 1f) == 0, "otherwise the row with the bigger share");
    }

    // A 1600x900 viewport placed at (100, 50) on the screen.
    private static readonly Vector2 ViewportOrigin = new(100, 50);
    private static readonly Vector2 ViewportSize = new(1600, 900);
    private static readonly Matrix4x4 Perspective = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 100f);

    private static void RayThroughTheCentreLooksForward()
    {
        var mouse = ViewportOrigin + ViewportSize / 2;
        var (origin, direction) = PickMath.Ray(Matrix4x4.Identity, Perspective, mouse, ViewportOrigin, ViewportSize);
        Require(Near(direction, new Vector3(0, 0, -1)) && Near(origin, Vector3.Zero), "the centre pixel's ray starts at the camera and looks forward");
        Require(PoseGizmo.Project(origin + direction * 10, Perspective, ViewportOrigin, ViewportSize, out var screen) && Near(screen, mouse, 1e-2f),
            "a point on the ray lands on the mouse");
    }

    private static void RayLandsOnTheMouseThroughAMovedCamera()
    {
        var camera = new Vector3(2, 1, 5);
        var view = Matrix4x4.CreateLookAt(camera, new Vector3(0, 1, 0), Vector3.UnitY);
        var mouse = new Vector2(300, 200);
        var (origin, direction) = PickMath.Ray(view, Perspective, mouse, ViewportOrigin, ViewportSize);
        Require(Near(origin, camera, 1e-3f) && Near(direction.Length(), 1f), "the ray starts at the camera, one unit long");
        Require(PoseGizmo.Project(origin + direction * 7, view * Perspective, ViewportOrigin, ViewportSize, out var screen) && Near(screen, mouse, 1e-2f),
            "through a moved and turned camera, a point on the ray lands on the mouse");
    }

    private static void HitFindsTheNearestFrontTriangle()
    {
        bool At(float z, out float distance) => PickMath.Hit(Vector3.Zero, new Vector3(0, 0, -1),
            new Vector3(-1, -1, z), new Vector3(1, -1, z), new Vector3(0, 1, z), out distance, out _);
        var near = At(-2, out var nearDistance);
        var far = At(-5, out var farDistance);
        Require(near && far && Near(nearDistance, 2f) && Near(farDistance, 5f) && nearDistance < farDistance, "the nearer of two triangles is hit first");
        Require(!At(1, out _), "a triangle behind the ray is ignored");
        Require(PickMath.Hit(Vector3.Zero, new Vector3(0, 0, -1), new Vector3(-1, -1, -3), new Vector3(0, 1, -3), new Vector3(1, -1, -3), out var back, out _) && Near(back, 3f),
            "a triangle facing away is hit too");
        Require(!PickMath.Hit(Vector3.Zero, new Vector3(0, 0, -1), new Vector3(2, 2, -2), new Vector3(3, 2, -2), new Vector3(2, 3, -2), out _, out _),
            "a triangle off the ray is missed");
    }

    private static void HitGivesBarycentricUv()
    {
        var (a, b, c) = (new Vector3(0, 0, -2), new Vector3(1, 0, -2), new Vector3(0, 1, -2));
        var hit = PickMath.Hit(Vector3.Zero, Vector3.Normalize(new Vector3(0.25f, 0.5f, -2)), a, b, c, out _, out var barycentric);
        Require(hit && Near(barycentric, new Vector2(0.25f, 0.5f)), "the hit's barycentric weights are those of the second and third corner");
        var uv = PickMath.Uv(new Vector2(0.1f, 0.1f), new Vector2(0.9f, 0.1f), new Vector2(0.1f, 0.9f), barycentric);
        Require(Near(uv, new Vector2(0.3f, 0.5f)), "the hit's UV mixes the corners' UVs by those weights");
    }

    private static void SkinBlendsTwoBones()
    {
        Matrix4x4[] palette = [Matrix4x4.CreateTranslation(1, 0, 0), Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, 4, 0)];
        var skinned = PickMath.Skin(new Vector3(1, 1, 1), [0, 2], [0.25f, 0.75f], palette);
        Require(Near(skinned, new Vector3(1.25f, 4f, 1f)), "a vertex on two bones takes each bone's move by its weight");
    }

    private static void RayKeepsItsDirectionFarFromTheOrigin()
    {
        // The same turn of the camera, at the world's origin and several hundred units away.
        var turn = Matrix4x4.CreateFromYawPitchRoll(0.7f, -0.3f, 0.1f);
        var far = new Vector3(700, 30, -900);
        var mouse = new Vector2(1500, 300);
        var (_, atOrigin) = PickMath.Ray(turn, Perspective, mouse, ViewportOrigin, ViewportSize);
        var (origin, away) = PickMath.Ray(Matrix4x4.CreateTranslation(-far) * turn, Perspective, mouse, ViewportOrigin, ViewportSize);
        Require(Near(origin, far, 1e-3f) && Near(away, atOrigin, 1e-5f), "far from the world's origin the ray under the mouse keeps its direction");
    }

    private static void HitRefusesCornersThatAreNotNumbers()
    {
        Require(!PickMath.Hit(Vector3.Zero, new Vector3(0, 0, -1), new Vector3(float.NaN, 0, -2), new Vector3(1, -1, -2), new Vector3(0, 1, -2), out _, out _),
            "a triangle with a corner that isn't a number is never hit");
    }

    // A bone at rest one unit up, posed turned a quarter about Z at its joint.
    private static void SkinTurnsAboutTheBoneJoint()
    {
        var bind = PickMath.Bind([new BoneTransform(new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One)], [-1]);
        var pose = Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 1, 0);
        var skinned = PickMath.Skin(new Vector3(1, 1, 0), [0], [1f], [PickMath.Joint(bind[0], pose)]);
        Require(Near(skinned, new Vector3(0, 2, 0)), "a vertex turns with its bone about the bone's joint");
    }

    private static void SkinLeavesOutBonesTheTableLacks()
    {
        Matrix4x4[] palette = [Matrix4x4.CreateTranslation(0, 2, 0)];
        var skinned = PickMath.Skin(Vector3.Zero, [0, -1], [0.5f, 0.5f], palette);
        Require(Near(skinned, new Vector3(0, 2, 0)), "a weight on a bone outside the table is left out and the rest count in full");
        var unweighted = PickMath.Skin(Vector3.Zero, [0, 0], [0f, 0f], palette);
        Require(float.IsNaN(unweighted.X), "a vertex without weight has no place");
    }

    private static void BindPoseLeavesTheMeshInPlace()
    {
        // A chain turned at its root: the second bone sits one unit along the root's turned Z.
        BoneTransform[] reference =
        [
            new(new Vector3(0, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), Vector3.One),
            new(new Vector3(0, 0, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.4f), Vector3.One),
        ];
        var bind = PickMath.Bind(reference, [-1, 0]);
        Require(Near(bind[1].Translation, new Vector3(1, 1, 0)), "a bone's bind place follows its parent's turn");
        var vertex = new Vector3(0.3f, 1.2f, -0.4f);
        var atRest = PickMath.Skin(vertex, [0, 1], [0.4f, 0.6f], [PickMath.Joint(bind[0], bind[0]), PickMath.Joint(bind[1], bind[1])]);
        Require(Near(atRest, vertex), "posed as at rest, a vertex stays where the model has it");
    }

    private static void DeformerMatrixMovesLikeTheDeformer()
    {
        var affine = new RacialDeformer.Affine(new Vector4(1, 0.1f, 0, 0.5f), new Vector4(0, 2, 0, -1), new Vector4(0.2f, 0, 1, 3));
        var point = new Vector3(1, 2, 3);
        Require(Near(Vector3.Transform(point, PickMath.Matrix(affine)), affine.Point(point)), "a racial deformer matrix moves a point as the deformer does");
    }

    private static BoneTransform At(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);

    private static void JointsReshapeThenPoseThenPlace()
    {
        // j_a rests one unit up and is posed turned a quarter about Z there; its deformer stretches X, j_b's lifts Z.
        var bones = LookTrace.Bones([new PickSkeleton(["j_a"], [-1], [At(new Vector3(0, 1, 0))],
            [At(new Vector3(0, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2))])]);
        RacialDeformer.Affine Reshape(string bone) => bone == "j_a"
            ? new RacialDeformer.Affine(new Vector4(2, 0, 0, 0), Vector4.UnitY, Vector4.UnitZ)
            : new RacialDeformer.Affine(Vector4.UnitX, Vector4.UnitY, new Vector4(0, 0, 1, 1));
        var joints = LookTrace.Joints(["j_a", "j_b"], bones, Matrix4x4.CreateTranslation(10, 0, 0), Reshape);
        Require(Near(Vector3.Transform(new Vector3(1, 1, 0), joints[0]), new Vector3(10, 3, 0)),
            "a bone's joint reshapes for the race first, then follows the pose, then the draw object");
        Require(Near(Vector3.Transform(new Vector3(1, 1, 0), joints[1]), new Vector3(11, 1, 1)),
            "a bone the skeleton is missing is only reshaped and placed");
    }

    private static void BonesComeFromTheFirstSkeletonThatHasThem()
    {
        var body = new PickSkeleton(["j_kao"], [-1], [At(new Vector3(0, 1.5f, 0))], [At(new Vector3(0, 1.6f, 0))]);
        var face = new PickSkeleton(["j_kao", "j_f_ago"], [-1, 0], [At(new Vector3(0, 1.4f, 0)), At(new Vector3(0, 0, 0.1f))],
            [At(new Vector3(5, 5, 5)), At(new Vector3(0, 1.6f, 0.1f))]);
        var bones = LookTrace.Bones([body, face]);
        Require(Near(bones["j_kao"].Pose.Translation, new Vector3(0, 1.6f, 0)) && Near(bones["j_kao"].Bind.Translation, new Vector3(0, 1.5f, 0)),
            "a bone two skeletons share comes from the first, the body");
        Require(Near(bones["j_f_ago"].Bind.Translation, new Vector3(0, 1.4f, 0.1f)), "a bone only a later skeleton has is placed on that skeleton's own parent");
    }

    private static void MeshesWithoutWeightsMoveWithTheirDrawObject()
    {
        var part = new ModelMeshPart(0, 0, [new Vector3(0, 0, 0)], [Vector3.UnitY], [Vector2.Zero], [new ModelSubmesh(0, [0, 0, 0], 0)]);
        var posed = LookTrace.Posed(part, [Matrix4x4.CreateTranslation(0, 9, 0)], Matrix4x4.CreateTranslation(1, 2, 3));
        Require(Near(posed[0], new Vector3(1, 2, 3)), "a mesh without skin weights moves with its draw object");
    }

    // One mesh of triangles across the forward ray, each on bone 0 with full weight unless given.
    private static ModelMesh Mesh(Vector3[] positions, ModelSubmesh[] submeshes, float[]? weights = null, IReadOnlyList<ModelShape>? shapes = null)
    {
        var uvs = positions.Select(p => new Vector2(p.X, p.Y)).ToArray();
        var part = new ModelMeshPart(0, 0, positions, new Vector3[positions.Length], uvs, submeshes)
        {
            Skin = new ModelSkin(1, new int[positions.Length], weights ?? positions.Select(_ => 1f).ToArray()),
        };
        return new ModelMesh([part], ["mt_ring_a.mtrl"], ["atr_a", "atr_b"]) { Bones = ["j_root"], Shapes = shapes ?? [] };
    }

    private static Vector3[] Across(params float[] depths)
        => depths.SelectMany(z => new[] { new Vector3(-1, -1, z), new Vector3(1, -1, z), new Vector3(0, 1, z) }).ToArray();

    private static PickHit? Trace(ModelMesh mesh, uint attributes = uint.MaxValue, uint shapes = 0)
        => LookTrace.Nearest([new PickTarget(mesh, [Matrix4x4.Identity], Matrix4x4.Identity, attributes, shapes)], Vector3.Zero, new Vector3(0, 0, -1));

    private static void TraceTakesTheNearestDrawnPart()
    {
        // The near triangle needs attribute 1 (atr_b); the far one needs none.
        var mesh = Mesh(Across(-2, -5), [new ModelSubmesh(0, [0, 1, 2], 0b10), new ModelSubmesh(1, [3, 4, 5], 0) { MeshIndexStart = 3 }]);
        Require(Trace(mesh) is { Distance: var near } && Near(near, 2f), "the nearest triangle takes the hit");
        Require(Trace(mesh, attributes: 0b01) is { Distance: var far } && Near(far, 5f), "a part whose attribute is off is not hit");
        Require(Trace(mesh) is { Uv: var uv } && Near(uv, Vector2.Zero), "the hit's UV comes from its corners");
    }

    private static void TraceSkipsUnweightedVertices()
    {
        var mesh = Mesh(Across(-2, -5), [new ModelSubmesh(0, [0, 1, 2, 3, 4, 5], 0)], weights: [0, 1, 1, 1, 1, 1]);
        Require(Trace(mesh) is { Distance: var distance } && Near(distance, 5f), "a triangle on a vertex without weight is never hit");
    }

    private static void TraceUsesTheEnabledShapes()
    {
        // The shape moves the triangle's first corner off to the side, so the ray passes it.
        var positions = Across(-5).Append(new Vector3(5, 5, -5)).ToArray();
        var mesh = Mesh(positions, [new ModelSubmesh(0, [0, 1, 2], 0)], shapes: [new ModelShape("shp_ring", [new ModelShapeMesh(0, [0], [3])])]);
        Require(Trace(mesh) != null && Trace(mesh, shapes: 1) == null, "an enabled shape draws its own vertices");
    }

    private static void SourceRulesFollowTheShader()
    {
        var table = ColorTable.NewDawntrail(dyeable: false);
        Require(LookTrace.Usable("character.shpk", true, table) == LookPickFailure.None, "a Dawntrail table on character.shpk can be picked");
        Require(LookTrace.Usable("characterlegacy.shpk", true, table) == LookPickFailure.LegacyShader, "characterlegacy.shpk is refused");
        Require(LookTrace.Usable("character.shpk", true, null) == LookPickFailure.NoColourTable
                && LookTrace.Usable("charactertattoo.shpk", true, table) == LookPickFailure.NoColourTable,
            "a material without a table, or on a shader that reads none, has no row to pick");
        Require(LookTrace.Usable("character.shpk", false, table) == LookPickFailure.Unreadable, "a material whose shader values can't be read is refused");
    }

    private static void ModelGamePathPrefersTheCharactersRace()
    {
        const string game = "chara/equipment/e6001/model/c0201e6001_top.mdl";
        Require(LookTrace.ModelGamePath(game, null, 801) == game, "a game file's name is its game path");
        var file = @"C:\Mods\Ring Mod\top.mdl";
        var resolved = new Dictionary<string, HashSet<string>>
        {
            [file] = ["chara/equipment/e6001/model/c0801e6001_top.mdl", game],
        };
        Require(LookTrace.ModelGamePath("|0_1|" + file, resolved, 801) == "chara/equipment/e6001/model/c0801e6001_top.mdl",
            "a mod file under several paths takes the character's own race");
        Require(LookTrace.ModelGamePath(file, resolved, 1401) == game, "otherwise the first path that names a race");
        Require(LookTrace.ModelGamePath(@"C:\Mods\Ring Mod\c0201e6001_top.mdl", resolved, 801) == "C:/Mods/Ring Mod/c0201e6001_top.mdl",
            "a file Penumbra doesn't list goes by its own name");
    }

    private static void SlotNamesFollowTheGearSlots()
    {
        Require(LookTrace.SlotName(DrawObjectKind.Character, 1, human: true) == "Body" && LookTrace.SlotName(DrawObjectKind.Character, 8, human: true) == "Right ring",
            "a person's models are named by gear slot");
        Require(LookTrace.SlotName(DrawObjectKind.OffHand, 0, human: false) == "Off hand", "a weapon is named by its hand");
        Require(LookTrace.SlotName(DrawObjectKind.Character, 14, human: true) == "Model 15", "other models by their number");
    }
}
