using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace InstantEdit.Services.Skeletons;

/// <summary>
/// The per-bone matrices that move a model made for one race (a shared body such as c0201) onto
/// another race's skeleton, read from <c>chara/xls/boneDeformer/human.pbd</c>. Each race's entry
/// moves its parent race's shape onto its own, so a chain applies the oldest ancestor's first: a
/// c0101 model on c0801 goes through c0201's matrices, then c0801's (checked against the game's
/// base skeletons: 4 mm mean bone error that way round, 8 mm the other). Only the bones the
/// skeleton race's entry lists move, as in Penumbra's <c>PbdFile.GetRacialDeformer</c>.
/// </summary>
internal sealed class RacialDeformer
{
    public const string GamePath = "chara/xls/boneDeformer/human.pbd";

    /// <summary> A 3×4 row-major affine transform: rows X, Y, Z with the translation in W. </summary>
    internal readonly record struct Affine(Vector4 X, Vector4 Y, Vector4 Z)
    {
        public static readonly Affine Identity = new(Vector4.UnitX, Vector4.UnitY, Vector4.UnitZ);

        public Vector3 Point(Vector3 p) => new(Vector4.Dot(X, new Vector4(p, 1)), Vector4.Dot(Y, new Vector4(p, 1)), Vector4.Dot(Z, new Vector4(p, 1)));
        public Vector3 Direction(Vector3 d) => new(Vector4.Dot(X, new Vector4(d, 0)), Vector4.Dot(Y, new Vector4(d, 0)), Vector4.Dot(Z, new Vector4(d, 0)));

        /// <summary> <paramref name="after"/> applied after this transform (Penumbra's Append). </summary>
        public Affine Then(Affine after)
            => new(Row(after.X, this), Row(after.Y, this), Row(after.Z, this));

        /// <summary> The transform that undoes this one; identity when it can't be undone (a flattened bone). </summary>
        public Affine Inverse()
        {
            var m = new Matrix4x4(X.X, X.Y, X.Z, X.W, Y.X, Y.Y, Y.Z, Y.W, Z.X, Z.Y, Z.Z, Z.W, 0, 0, 0, 1);
            if (!Matrix4x4.Invert(m, out var i))
                return Identity;
            return new(new Vector4(i.M11, i.M12, i.M13, i.M14), new Vector4(i.M21, i.M22, i.M23, i.M24), new Vector4(i.M31, i.M32, i.M33, i.M34));
        }

        private static Vector4 Row(Vector4 row, Affine m) => new(
            row.X * m.X.X + row.Y * m.Y.X + row.Z * m.Z.X,
            row.X * m.X.Y + row.Y * m.Y.Y + row.Z * m.Z.Y,
            row.X * m.X.Z + row.Y * m.Y.Z + row.Z * m.Z.Z,
            row.X * m.X.W + row.Y * m.Y.W + row.Z * m.Z.W + row.W);
    }

    private readonly IReadOnlyDictionary<string, Affine> _matrices;

    private RacialDeformer(IReadOnlyDictionary<string, Affine> matrices) => _matrices = matrices;

    public static readonly RacialDeformer None = new(new Dictionary<string, Affine>());

    public int BoneCount => _matrices.Count;

    /// <summary> Each bone that moves, with its matrix. </summary>
    public IReadOnlyDictionary<string, Affine> Matrices => _matrices;

    public Affine For(string bone) => _matrices.TryGetValue(bone, out var matrix) ? matrix : Affine.Identity;

    /// <summary>
    /// The deformer for a model of race <paramref name="modelRace"/> worn by <paramref name="skeletonRace"/> (codes like 801).
    /// The game only reshapes a model for races below its own in the tree; with <paramref name="throughCommonAncestor"/>
    /// any other race works too, as in TexTools' race conversion: the model's chain is undone back to the
    /// nearest race both descend from, then the skeleton race's chain applies (c1801 to c0801 through c0201).
    /// </summary>
    public static RacialDeformer Create(byte[] pbd, int skeletonRace, int modelRace, bool throughCommonAncestor = false)
    {
        if (skeletonRace == modelRace)
            return None;
        if (pbd.Length < 4)
            throw new InvalidDataException("The racial deformer file is truncated.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(pbd);
        if (count is < 1 or > 4096 || 4 + count * 20L > pbd.Length)
            throw new InvalidDataException("The racial deformer file has an invalid entry count.");
        var entries = new (int Race, int Tree, int Offset)[count];
        for (var i = 0; i < count; i++)
        {
            var at = 4 + i * 12;
            entries[i] = (BinaryPrimitives.ReadUInt16LittleEndian(pbd.AsSpan(at)), BinaryPrimitives.ReadInt16LittleEndian(pbd.AsSpan(at + 2)),
                BinaryPrimitives.ReadInt32LittleEndian(pbd.AsSpan(at + 4)));
        }
        var tree = new (short Parent, short Deformer)[count];
        for (var i = 0; i < count; i++)
        {
            var at = 4 + count * 12 + i * 8;
            tree[i] = (BinaryPrimitives.ReadInt16LittleEndian(pbd.AsSpan(at)), BinaryPrimitives.ReadInt16LittleEndian(pbd.AsSpan(at + 6)));
        }

        int Index(int race)
        {
            for (var i = 0; i < entries.Length; i++)
                if (entries[i].Race == race)
                    return i;
            throw new InvalidDataException($"The racial deformer file has no entry for race {race:D4}.");
        }

        int? Parent(int entry)
        {
            var node = entries[entry].Tree;
            if (node < 0 || node >= tree.Length || tree[node].Parent < 0 || tree[node].Parent >= tree.Length)
                return null;
            var deformer = tree[tree[node].Parent].Deformer;
            return deformer >= 0 && deformer < entries.Length ? deformer : null;
        }

        // An entry and each race above it, nearest first.
        List<int> Line(int entry)
        {
            var line = new List<int> { entry };
            while (Parent(line[^1]) is { } parent)
            {
                if (line.Count > count)
                    throw new InvalidDataException("The racial deformer tree contains a loop.");
                line.Add(parent);
            }
            return line;
        }

        // The matrices that move a model of the ancestor's race onto the entry's race.
        Dictionary<string, Affine> Chain(int entry, int ancestor)
        {
            if (entry == ancestor)
                return new Dictionary<string, Affine>(StringComparer.Ordinal);
            var result = Read(pbd, entries[entry].Offset);
            for (var current = Parent(entry); current is { } parent && parent != ancestor; current = Parent(parent))
            {
                // The parent's matrices bring the model to the parent race first; the matrices so far follow.
                foreach (var (bone, matrix) in Read(pbd, entries[parent].Offset))
                    if (result.TryGetValue(bone, out var existing))
                        result[bone] = matrix.Then(existing);
            }
            return result;
        }

        var skeleton = Index(skeletonRace);
        var skeletonLine = Line(skeleton);
        if (skeletonLine.FindIndex(entry => entries[entry].Race == modelRace) is var ancestor and > 0)
            return new RacialDeformer(Chain(skeleton, skeletonLine[ancestor]));
        var notAncestor = new InvalidDataException($"Race {modelRace:D4} is not an ancestor of {skeletonRace:D4} in the racial deformer file.");
        if (!throughCommonAncestor)
            throw notAncestor;

        var model = Index(modelRace);
        var common = Line(model).FirstOrDefault(skeletonLine.Contains, -1);
        if (common < 0)
            throw notAncestor;
        var down = Chain(skeleton, common);
        var up = Chain(model, common);
        var combined = new Dictionary<string, Affine>(StringComparer.Ordinal);
        foreach (var bone in up.Keys.Union(down.Keys))
        {
            var back = up.TryGetValue(bone, out var undo) ? undo.Inverse() : Affine.Identity;
            combined[bone] = back.Then(down.TryGetValue(bone, out var matrix) ? matrix : Affine.Identity);
        }
        return new RacialDeformer(combined);
    }

    private static Dictionary<string, Affine> Read(byte[] pbd, int offset)
    {
        var result = new Dictionary<string, Affine>(StringComparer.Ordinal);
        if (offset == 0)
            return result;
        if (offset < 0 || offset > pbd.Length - 4)
            throw new InvalidDataException("A racial deformer entry is outside the file.");
        var bones = BinaryPrimitives.ReadInt32LittleEndian(pbd.AsSpan(offset));
        var matrices = offset + 4 + bones * 2 + ((bones & 1) != 0 ? 2 : 0);
        if (bones is < 0 or > 4096 || matrices + bones * 48L > pbd.Length)
            throw new InvalidDataException("A racial deformer entry is truncated.");
        for (var i = 0; i < bones; i++)
        {
            var nameOffset = offset + BinaryPrimitives.ReadUInt16LittleEndian(pbd.AsSpan(offset + 4 + i * 2));
            var end = nameOffset < pbd.Length ? Array.IndexOf(pbd, (byte)0, nameOffset) : -1;
            if (end < 0)
                throw new InvalidDataException("A racial deformer bone name is invalid.");
            var name = Encoding.UTF8.GetString(pbd, nameOffset, end - nameOffset);
            var at = matrices + i * 48;
            Vector4 Row(int row) => new(
                BinaryPrimitives.ReadSingleLittleEndian(pbd.AsSpan(at + row * 16)), BinaryPrimitives.ReadSingleLittleEndian(pbd.AsSpan(at + row * 16 + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(pbd.AsSpan(at + row * 16 + 8)), BinaryPrimitives.ReadSingleLittleEndian(pbd.AsSpan(at + row * 16 + 12)));
            result[name] = new Affine(Row(0), Row(1), Row(2));
        }
        return result;
    }

    /// <summary>
    /// The matrices of one vertex's bones blended by its skin weights, as the game's vertex shader
    /// blends its joint matrices: <paramref name="table"/> holds the matrix of each bone the blend
    /// indices name. Identity for a vertex without weight.
    /// </summary>
    public static Affine Blend(IReadOnlyList<Affine> table, ReadOnlySpan<byte> indices, ReadOnlySpan<float> weights)
    {
        Vector4 x = Vector4.Zero, y = Vector4.Zero, z = Vector4.Zero;
        var total = 0f;
        for (var i = 0; i < weights.Length; i++)
        {
            var weight = weights[i];
            if (weight <= 0)
                continue;
            var matrix = indices[i] < table.Count ? table[indices[i]] : Affine.Identity;
            x += weight * matrix.X;
            y += weight * matrix.Y;
            z += weight * matrix.Z;
            total += weight;
        }
        return total > 1e-6f ? new Affine(x / total, y / total, z / total) : Affine.Identity;
    }
}
