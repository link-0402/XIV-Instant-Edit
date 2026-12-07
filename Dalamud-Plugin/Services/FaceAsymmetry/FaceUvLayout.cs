using System.Numerics;
using InstantEdit.Services.NeckSeam;

namespace InstantEdit.Services.FaceAsymmetry;

internal enum FaceLayoutKind { Mirrored, Asymmetric, Unsupported }

/// <summary>
/// The split of one face mesh. <see cref="Uv1"/> and <see cref="Flip"/> hold every vertex, then the
/// appended duplicates; <c>DuplicateOf[i]</c> is the source of vertex <c>vertexCount + i</c> and
/// <see cref="Repoint"/> maps an index position of the mesh to the vertex it now points at.
/// <see cref="ShapeRepoint"/> maps a shape value (as <see cref="FaceMesh.ShapeValues"/> lists it) to the
/// replacement vertex it now names.
/// </summary>
internal sealed record FaceMeshEdit(int MeshIndex, Vector2[] Uv1, bool[] Flip, int[] DuplicateOf, IReadOnlyDictionary<int, int> Repoint,
    IReadOnlyDictionary<(int At, int Vertex), int> ShapeRepoint);

internal sealed record FaceLayout(FaceLayoutKind Kind, float Extent, string Reason, IReadOnlyList<FaceMeshEdit> Edits)
{
    public int Duplicated => Edits.Sum(e => e.DuplicateOf.Length);
}

/// <summary>
/// Decides whether a face's UV set 1 is mirrored at X = 0 and, when it is, gives each side its own
/// half of a widened texture: +X maps to U 0.5..1, -X to U 0.5..0 (left to right like a photo).
/// </summary>
internal static class FaceUvLayout
{
    private const float PairTolerance = 0.0001f;
    private const float SideTolerance = 0.0005f;
    private const float SameU = 0.002f;
    private const float UvSlack = 1e-3f;
    private const float MaxOverlap = 0.1f;

    public const string NotMirroredReason = "The face's UV map isn't mirrored at the centre, so it can't be split.";
    public const string OutsideReason = "The face's UVs reach outside the texture.";
    public const string NoMeshReason = "The face model has no face mesh.";

    /// <param name="extent">The extent to split with (0.5 or 1) instead of the meshes' own, for meshes that share a
    /// texture with others reaching further across it.</param>
    public static FaceLayout Analyze(IReadOnlyList<FaceMesh> meshes, float? extent = null)
    {
        var lod0 = meshes.Where(m => m.Lod == 0).ToList();
        if (lod0.Count == 0)
            return Refuse(1, NoMeshReason);

        var maxU = 0f;
        foreach (var mesh in meshes)
            foreach (var v in UsedVertices(mesh))
            {
                var u = mesh.Uv1[v].X;
                if (u < -UvSlack || u > 1 + UvSlack)
                    return Refuse(1, OutsideReason);
                maxU = Math.Max(maxU, u);
            }
        var used = extent ?? (maxU <= 0.5f + UvSlack ? 0.5f : 1f);

        var kinds = lod0.Select(Classify).Distinct().ToList();
        var kind = kinds.Count == 1 ? kinds[0] : FaceLayoutKind.Unsupported;
        if (kind == FaceLayoutKind.Asymmetric)
            return new FaceLayout(kind, used, "", []);
        if (kind == FaceLayoutKind.Unsupported)
            return Refuse(used, NotMirroredReason);

        return new FaceLayout(FaceLayoutKind.Mirrored, used, "", meshes.Select(m => Split(m, used)).ToList());
    }

    private static FaceLayout Refuse(float extent, string reason) => new(FaceLayoutKind.Unsupported, extent, reason, []);

    /// <summary>
    /// Whether an already split face uses this tool's layout, so mirrored one-side textures fit it: on every LOD 0
    /// mesh the +X side sits in U 0.5 to 1 and the -X side in U 0 to 0.5, and nearly every +X vertex has a -X vertex
    /// at its UV mirrored about U = 0.5 (which a sculpt that moved vertices keeps).
    /// </summary>
    public static bool MirrorsAtCentre(IReadOnlyList<FaceMesh> meshes)
    {
        var lod0 = meshes.Where(m => m.Lod == 0).ToList();
        if (lod0.Count == 0)
            return false;
        foreach (var mesh in lod0)
        {
            var used = mesh.Indices.Distinct().ToArray();
            var plus = used.Where(v => mesh.Positions[v].X > SideTolerance).ToArray();
            var minus = used.Where(v => mesh.Positions[v].X < -SideTolerance).ToArray();
            if (plus.Length == 0 || minus.Length == 0 ||
                plus.Any(v => mesh.Uv1[v].X < 0.5f - UvSlack) || minus.Any(v => mesh.Uv1[v].X > 0.5f + UvSlack))
                return false;
            var cells = new Dictionary<(int, int), List<Vector2>>();
            foreach (var v in minus)
            {
                var key = UvCell(mesh.Uv1[v]);
                if (!cells.TryGetValue(key, out var list))
                    cells[key] = list = [];
                list.Add(mesh.Uv1[v]);
            }
            var paired = 0;
            foreach (var v in plus)
            {
                var mirrored = mesh.Uv1[v] with { X = 1 - mesh.Uv1[v].X };
                var (cu, cv) = UvCell(mirrored);
                var found = false;
                for (var du = -1; du <= 1 && !found; du++)
                    for (var dv = -1; dv <= 1 && !found; dv++)
                        found = cells.TryGetValue((cu + du, cv + dv), out var list) && list.Any(uv => Vector2.Distance(uv, mirrored) <= UvSlack);
                if (found)
                    paired++;
            }
            if (paired < plus.Length * 0.9)
                return false;
        }
        return true;
    }

    private static (int, int) UvCell(Vector2 uv) => ((int)MathF.Floor(uv.X / UvSlack), (int)MathF.Floor(uv.Y / UvSlack));

    /// <summary> Vertices a triangle or a shape value uses. </summary>
    private static IEnumerable<int> UsedVertices(FaceMesh mesh)
        => mesh.Indices.Concat(mesh.ShapeValues.Select(s => s.Vertex)).Distinct();

    private static FaceLayoutKind Classify(FaceMesh mesh)
    {
        var used = mesh.Indices.Distinct().ToArray();

        // Pair each +X vertex with the vertex at its mirrored position.
        var cells = new Dictionary<(int, int, int), List<int>>();
        foreach (var v in used)
        {
            var key = Cell(mesh.Positions[v]);
            if (!cells.TryGetValue(key, out var list))
                cells[key] = list = [];
            list.Add(v);
        }
        int pairs = 0, same = 0;
        foreach (var v in used)
        {
            var p = mesh.Positions[v];
            if (p.X <= SideTolerance)
                continue;
            var mirror = p with { X = -p.X };
            var (cx, cy, cz) = Cell(mirror);
            var best = float.MaxValue;
            for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                    for (var dz = -1; dz <= 1; dz++)
                        if (cells.TryGetValue((cx + dx, cy + dy, cz + dz), out var list))
                            foreach (var other in list)
                                if (Vector3.Distance(mesh.Positions[other], mirror) <= PairTolerance)
                                    best = Math.Min(best, Math.Abs(mesh.Uv1[other].X - mesh.Uv1[v].X));
            if (best == float.MaxValue)
                continue;
            pairs++;
            if (best < SameU)
                same++;
        }

        var u = used.Select(v => (double)mesh.Uv1[v].X).ToArray();
        var x = used.Select(v => (double)mesh.Positions[v].X).ToArray();
        if (pairs > 0 && same * 2 >= pairs && Math.Abs(Correlation(u, x.Select(Math.Abs).ToArray())) > Math.Abs(Correlation(u, x)))
            return FaceLayoutKind.Mirrored;

        // Already asymmetric: the two sides' U ranges barely overlap (relative to the shorter range).
        var plus = used.Where(v => mesh.Positions[v].X > SideTolerance).Select(v => mesh.Uv1[v].X).ToList();
        var minus = used.Where(v => mesh.Positions[v].X < -SideTolerance).Select(v => mesh.Uv1[v].X).ToList();
        if (plus.Count == 0 || minus.Count == 0)
            return FaceLayoutKind.Unsupported;
        var overlap = Math.Max(0f, Math.Min(plus.Max(), minus.Max()) - Math.Max(plus.Min(), minus.Min()));
        var shorter = Math.Max(Math.Min(plus.Max() - plus.Min(), minus.Max() - minus.Min()), 1e-6f);
        return overlap / shorter < MaxOverlap ? FaceLayoutKind.Asymmetric : FaceLayoutKind.Unsupported;
    }

    private static (int, int, int) Cell(Vector3 p)
        => ((int)MathF.Floor(p.X / PairTolerance), (int)MathF.Floor(p.Y / PairTolerance), (int)MathF.Floor(p.Z / PairTolerance));

    private static double Correlation(double[] a, double[] b)
    {
        if (a.Length < 2)
            return 0;
        double ma = a.Average(), mb = b.Average(), ab = 0, aa = 0, bb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            ab += (a[i] - ma) * (b[i] - mb);
            aa += (a[i] - ma) * (a[i] - ma);
            bb += (b[i] - mb) * (b[i] - mb);
        }
        return aa <= 0 || bb <= 0 ? 0 : ab / Math.Sqrt(aa * bb);
    }

    /// <summary> Sides and new UVs of one mesh. </summary>
    private static FaceMeshEdit Split(FaceMesh mesh, float extent)
    {
        var triangles = mesh.Indices.Length / 3;
        var side = new int[triangles];
        for (var t = 0; t < triangles; t++)
        {
            var x = (mesh.Positions[mesh.Indices[t * 3]].X + mesh.Positions[mesh.Indices[t * 3 + 1]].X + mesh.Positions[mesh.Indices[t * 3 + 2]].X) / 3;
            side[t] = x > SideTolerance ? 1 : x < -SideTolerance ? -1 : 0;
        }

        // Each vertex's side from the triangles off the centre plane: +1, -1, or 0 for none or both.
        var vertexCount = mesh.Positions.Length;
        var plusUse = new bool[vertexCount];
        var minusUse = new bool[vertexCount];
        for (var i = 0; i < triangles * 3; i++)
        {
            if (side[i / 3] > 0)
                plusUse[mesh.Indices[i]] = true;
            else if (side[i / 3] < 0)
                minusUse[mesh.Indices[i]] = true;
        }
        var centre = Enumerable.Range(0, triangles).Where(t => side[t] == 0).ToList();
        var resolved = new List<(int Triangle, int Side)>();
        foreach (var t in centre)
        {
            var vote = 0;
            for (var k = 0; k < 3; k++)
            {
                var v = mesh.Indices[t * 3 + k];
                vote += plusUse[v] == minusUse[v] ? 0 : plusUse[v] ? 1 : -1;
            }
            if (vote != 0)
                resolved.Add((t, Math.Sign(vote)));
        }
        foreach (var (t, s) in resolved)
            side[t] = s;

        // Then edge neighbours, which may themselves be centre-plane triangles; the rest take +X.
        var unresolved = centre.Where(t => side[t] == 0).ToList();
        if (unresolved.Count > 0)
        {
            var edges = new Dictionary<(int, int), List<int>>();
            for (var t = 0; t < triangles; t++)
                for (var k = 0; k < 3; k++)
                {
                    var key = Edge(mesh.Indices[t * 3 + k], mesh.Indices[t * 3 + (k + 1) % 3]);
                    if (!edges.TryGetValue(key, out var list))
                        edges[key] = list = [];
                    list.Add(t);
                }
            for (var changed = true; changed && unresolved.Count > 0;)
            {
                changed = false;
                foreach (var t in unresolved)
                {
                    var vote = 0;
                    for (var k = 0; k < 3; k++)
                        foreach (var n in edges[Edge(mesh.Indices[t * 3 + k], mesh.Indices[t * 3 + (k + 1) % 3])])
                            if (n != t)
                                vote += side[n];
                    if (vote == 0)
                        continue;
                    side[t] = Math.Sign(vote);
                    changed = true;
                }
                unresolved.RemoveAll(t => side[t] != 0);
            }
            foreach (var t in unresolved)
                side[t] = 1;
        }

        Array.Clear(plusUse);
        Array.Clear(minusUse);
        for (var i = 0; i < triangles * 3; i++)
        {
            if (side[i / 3] > 0)
                plusUse[mesh.Indices[i]] = true;
            else
                minusUse[mesh.Indices[i]] = true;
        }

        // Shape replacement vertices take the side of the index positions they replace.
        var shapePlus = new bool[vertexCount];
        var shapeMinus = new bool[vertexCount];
        foreach (var (at, vertex) in mesh.ShapeValues)
        {
            if (at / 3 >= triangles)
                continue;
            if (side[at / 3] > 0)
                shapePlus[vertex] = true;
            else
                shapeMinus[vertex] = true;
        }

        // A vertex used on both sides, by triangles or shape values, keeps +X and gets a -X duplicate.
        var duplicates = new List<int>();
        var vertexSide = new int[vertexCount];
        for (var v = 0; v < vertexCount; v++)
        {
            bool plus = plusUse[v] || shapePlus[v], minus = minusUse[v] || shapeMinus[v];
            vertexSide[v] = plus ? 1 : minus ? -1 : 0;
            if (plus && minus)
                duplicates.Add(v);
        }

        var repoint = new Dictionary<int, int>();
        var shapeRepoint = new Dictionary<(int At, int Vertex), int>();
        if (duplicates.Count > 0)
        {
            var duplicateAt = new Dictionary<int, int>();
            for (var i = 0; i < duplicates.Count; i++)
                duplicateAt[duplicates[i]] = vertexCount + i;
            for (var i = 0; i < triangles * 3; i++)
                if (side[i / 3] < 0 && duplicateAt.TryGetValue(mesh.Indices[i], out var duplicate))
                    repoint[i] = duplicate;
            foreach (var value in mesh.ShapeValues)
                if (value.At / 3 < triangles && side[value.At / 3] < 0 && duplicateAt.TryGetValue(value.Vertex, out var duplicate))
                    shapeRepoint[value] = duplicate;
        }

        // A duplicate copies its source's handedness byte, so it flips only when that differs from the
        // handedness most +X vertices have (ties count as right-handed): the converted face's.
        int plusCount = 0, plusRight = 0;
        for (var v = 0; v < vertexCount; v++)
            if (vertexSide[v] > 0)
            {
                plusCount++;
                if (mesh.RightHanded[v])
                    plusRight++;
            }
        var plusMajority = plusRight * 2 >= plusCount;

        var uv = new Vector2[vertexCount + duplicates.Count];
        var flip = new bool[uv.Length];
        for (var v = 0; v < uv.Length; v++)
        {
            var source = v < vertexCount ? v : duplicates[v - vertexCount];
            var s = v < vertexCount ? vertexSide[v] : -1;
            var old = mesh.Uv1[source];
            uv[v] = s == 0 ? old : new Vector2(0.5f + s * old.X / (2 * extent), old.Y);
            flip[v] = v < vertexCount ? s < 0 : mesh.RightHanded[source] != plusMajority;
        }
        return new FaceMeshEdit(mesh.MeshIndex, uv, flip, duplicates.ToArray(), repoint, shapeRepoint);
    }

    private static (int, int) Edge(int a, int b) => a < b ? (a, b) : (b, a);
}
