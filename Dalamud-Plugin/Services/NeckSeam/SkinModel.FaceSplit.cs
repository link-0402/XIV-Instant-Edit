using System.Buffers.Binary;
using System.Numerics;
using InstantEdit.Services.FaceAsymmetry;

namespace InstantEdit.Services.NeckSeam;

/// <summary>
/// One mesh of any LOD with what the face split reads: positions, UV set 1, binormal handedness, the
/// whole index list (relative to the mesh's own vertices, every submesh) and every shape key's values
/// for the mesh (<c>At</c> = index position in the mesh, <c>Vertex</c> = the replacing vertex).
/// </summary>
internal sealed record FaceMesh(int Lod, int MeshIndex, Vector3[] Positions, Vector2[] Uv1, bool[] RightHanded, int[] Indices,
    (int At, int Vertex)[] ShapeValues);

internal sealed partial class SkinModel
{
    /// <summary>
    /// Every LOD's meshes that use <paramref name="material"/> (ordinal, ignoring case). LOD k's vertex
    /// and index buffers start at file header offsets 16 + 4k and 28 + 4k; a mesh's stream offsets are
    /// relative to its LOD's vertex buffer and its start index to its LOD's index buffer.
    /// </summary>
    public IReadOnlyList<FaceMesh> MeshesOf(string material)
    {
        var bytes = _bytes;
        int meshCount = U16(bytes, _meshHeader + 4);
        int shapeCount = U16(bytes, _meshHeader + 16);
        int shapeMeshCount = U16(bytes, _meshHeader + 18);
        int shapeValueCount = U16(bytes, _meshHeader + 20);
        var shapeMeshTable = _shapeTable + shapeCount * 16;
        var shapeValueTable = shapeMeshTable + shapeMeshCount * 12;
        Require(shapeValueTable + (long)shapeValueCount * 4 <= bytes.Length, "shape key table");

        var result = new List<FaceMesh>();
        for (var lod = 0; lod < _lodCount; lod++)
        {
            var vertexOffset = U32(bytes, 16 + lod * 4);
            var indexOffset = U32(bytes, 28 + lod * 4);
            var indexTotal = U32(bytes, 52 + lod * 4) / 2;
            Require(indexOffset + (long)indexTotal * 2 <= bytes.Length, "geometry");
            var lodAt = _lodTable + lod * LodSize;
            int firstMesh = U16(bytes, lodAt), lodMeshes = U16(bytes, lodAt + 2);
            if (firstMesh + lodMeshes > meshCount)
                throw new InvalidDataException($"LOD {lod} references meshes outside the mesh table.");

            for (var m = firstMesh; m < firstMesh + lodMeshes; m++)
            {
                var mesh = _meshTable + m * MeshSize;
                int vertexCount = U16(bytes, mesh);
                var indexCount = U32(bytes, mesh + 4);
                int materialIndex = U16(bytes, mesh + 8);
                var startIndex = U32(bytes, mesh + 16);
                if (vertexCount == 0 || indexCount < 3 || m >= _declarations.Length)
                    continue;
                if (materialIndex >= Materials.Count)
                    throw new InvalidDataException("A mesh uses a material outside the material table.");
                if (!string.Equals(Materials[materialIndex], material, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (startIndex + (long)indexCount > indexTotal)
                    throw new InvalidDataException("A mesh reads past the index buffer.");

                var positions = new Vector3[vertexCount];
                var uv1 = new Vector2[vertexCount];
                var rightHanded = new bool[vertexCount];
                Array.Fill(rightHanded, true);
                var hasPosition = false;
                foreach (var element in _declarations[m])
                {
                    switch (element.Usage)
                    {
                        case UsagePosition:
                            hasPosition = true;
                            Decode(bytes, vertexOffset, mesh, element, vertexCount, (v, at) => positions[v] = ReadVector3(bytes, at, element.Type));
                            break;
                        case UsageBinormal when element.Type == TypeNByte4:
                            Decode(bytes, vertexOffset, mesh, element, vertexCount, (v, at) => rightHanded[v] = bytes[at + 3] >= 128);
                            break;
                        case UsageUv when element.UsageIndex == 0:
                            Decode(bytes, vertexOffset, mesh, element, vertexCount, (v, at) =>
                            {
                                var uv = ReadVector4(bytes, at, element.Type);
                                uv1[v] = new Vector2(uv.X, uv.Y);
                            });
                            break;
                    }
                }
                if (!hasPosition)
                    throw new NotSupportedException("A mesh has no position data.");

                var indices = new int[indexCount];
                for (var i = 0; i < indices.Length; i++)
                {
                    int vertex = U16(bytes, (int)(indexOffset + (startIndex + i) * 2));
                    if (vertex >= vertexCount)
                        throw new InvalidDataException("A vertex index points outside its mesh.");
                    indices[i] = vertex;
                }

                // Each shape key lists its shape meshes per LOD; a shape mesh names its mesh by the
                // mesh's start index, which only identifies it within that LOD.
                var shapeValues = new List<(int At, int Vertex)>();
                for (var s = 0; s < shapeCount; s++)
                {
                    int first = U16(bytes, _shapeTable + s * 16 + 4 + lod * 2), count = U16(bytes, _shapeTable + s * 16 + 10 + lod * 2);
                    for (var sm = first; sm < first + count; sm++)
                    {
                        if (sm >= shapeMeshCount)
                            throw new InvalidDataException("A shape key references a mesh outside the shape table.");
                        var at = shapeMeshTable + sm * 12;
                        if (U32(bytes, at) != startIndex)
                            continue;
                        long valueCount = U32(bytes, at + 4), valueOffset = U32(bytes, at + 8);
                        if (valueOffset + valueCount > shapeValueCount)
                            throw new InvalidDataException("A shape mesh references values outside the shape table.");
                        for (var v = valueOffset; v < valueOffset + valueCount; v++)
                        {
                            int position = U16(bytes, (int)(shapeValueTable + v * 4)), replacement = U16(bytes, (int)(shapeValueTable + v * 4 + 2));
                            if (position >= indexCount || replacement >= vertexCount)
                                throw new InvalidDataException("A shape value points outside its mesh.");
                            shapeValues.Add((position, replacement));
                        }
                    }
                }

                result.Add(new FaceMesh(lod, m, positions, uv1, rightHanded, indices, shapeValues.ToArray()));
            }
        }
        return result;
    }

    private const int FaceDataSize = 16;
    public const string TooManyVerticesMessage = "The face would have more than 65535 vertices in one part.";
    public const string UnknownPartsMessage = "The face model has parts this tool can't move.";

    /// <summary>
    /// A copy of this model with <paramref name="edits"/> applied: each edited mesh's duplicates appended
    /// at the end of each of its vertex streams (copies of their sources, padded to 8 bytes), new UV set 1
    /// xy for every vertex, the binormal handedness byte flipped where asked, index entries and shape values
    /// re-pointed (in place: a shape value names one index position, so no table grows) and,
    /// when the model has a face data table, a copy of the source's entry inserted at each new vertex's
    /// global index. Every offset past an insertion moves by the inserted size; everything else stays
    /// byte for byte.
    /// </summary>
    public byte[] WithFaceSplit(IReadOnlyList<FaceMeshEdit> edits)
    {
        var bytes = _bytes;
        int meshCount = U16(bytes, _meshHeader + 4);
        var lodOf = new int[meshCount];
        Array.Fill(lodOf, -1);
        for (var lod = 0; lod < _lodCount; lod++)
        {
            int first = U16(bytes, _lodTable + lod * LodSize), count = U16(bytes, _lodTable + lod * LodSize + 2);
            for (var m = first; m < Math.Min(first + count, meshCount); m++)
                lodOf[m] = lod;
        }
        // Global vertex index of each mesh's first vertex: the vertices of every earlier mesh, LOD 0 first.
        var meshStart = new long[meshCount + 1];
        for (var m = 0; m < meshCount; m++)
            meshStart[m + 1] = meshStart[m] + U16(bytes, _meshTable + m * MeshSize);
        var faceDataCount = U32(bytes, _meshHeader + 48);
        var faceData = _neckMorphTable + NeckMorphs.Count * NeckMorphSize;
        if (faceDataCount != 0 && faceDataCount != meshStart[meshCount])
            throw new NotSupportedException("The face data table doesn't match the model's vertices.");
        Require(faceData + (long)faceDataCount * FaceDataSize <= bytes.Length, "face data table");
        int shapeCount = U16(bytes, _meshHeader + 16), shapeMeshCount = U16(bytes, _meshHeader + 18), shapeValueCount = U16(bytes, _meshHeader + 20);
        var shapeMeshTable = _shapeTable + shapeCount * 16;
        var shapeValueTable = shapeMeshTable + shapeMeshCount * 12;
        Require(shapeValueTable + (long)shapeValueCount * 4 <= bytes.Length, "shape key table");

        // Validate every edit and collect the insertions, as (position in this file, bytes).
        var seen = new HashSet<int>();
        var insertions = new List<(int At, byte[] Data)>();
        var vertexGrowth = new int[3];
        var faceDataGrowth = 0;
        foreach (var edit in edits)
        {
            var m = edit.MeshIndex;
            if (m < 0 || m >= meshCount || m >= _declarations.Length || lodOf[m] < 0)
                throw new ArgumentOutOfRangeException(nameof(edits), "An edit names a mesh outside the model's LODs.");
            if (!seen.Add(m))
                throw new ArgumentException("Two edits name the same mesh.", nameof(edits));
            var mesh = _meshTable + m * MeshSize;
            int vertexCount = U16(bytes, mesh);
            var total = vertexCount + edit.DuplicateOf.Length;
            if (total > ushort.MaxValue)
                throw new NotSupportedException(TooManyVerticesMessage);
            if (edit.Uv1.Length != total || edit.Flip.Length != total)
                throw new ArgumentException("An edit's UVs and flips must cover the mesh's vertices and its duplicates.", nameof(edits));
            if (edit.DuplicateOf.Any(v => v < 0 || v >= vertexCount))
                throw new ArgumentOutOfRangeException(nameof(edits), "A duplicate names a vertex outside its mesh.");
            var indexCount = U32(bytes, mesh + 4);
            foreach (var (at, vertex) in edit.Repoint)
                if (at < 0 || at >= indexCount || vertex < 0 || vertex >= total)
                    throw new ArgumentOutOfRangeException(nameof(edits), "A re-pointed index lies outside its mesh.");
            foreach (var (_, vertex) in edit.ShapeRepoint)
                if (vertex < 0 || vertex >= total)
                    throw new ArgumentOutOfRangeException(nameof(edits), "A re-pointed shape value lies outside its mesh.");
            var uv = FindElement(m, UsageUv, 0)
                ?? throw new NotSupportedException("A face mesh has no UV map to update.");
            if (uv.Type is not (TypeSingle2 or TypeSingle3 or TypeSingle4 or TypeHalf2 or TypeHalf4))
                throw new NotSupportedException($"Unsupported UV data format ({uv.Type}).");
            if (edit.Flip.Any(f => f) && FindElement(m, UsageBinormal, null) is not { Type: TypeNByte4 })
                throw new NotSupportedException("A face mesh's binormal handedness can't be flipped.");
            if (edit.DuplicateOf.Length == 0)
                continue;

            var lod = lodOf[m];
            var vertexOffset = U32(bytes, 16 + lod * 4);
            for (var stream = 0; stream < Math.Min((int)bytes[mesh + 35], 3); stream++)
            {
                int stride = bytes[mesh + 32 + stream];
                if (stride == 0)
                    continue;
                var first = checked((long)vertexOffset + U32(bytes, mesh + 20 + stream * 4));
                Require(first + (long)vertexCount * stride <= bytes.Length, "vertex buffer");
                var data = new byte[(edit.DuplicateOf.Length * stride + 7) / 8 * 8];
                for (var i = 0; i < edit.DuplicateOf.Length; i++)
                    bytes.AsSpan((int)(first + (long)edit.DuplicateOf[i] * stride), stride).CopyTo(data.AsSpan(i * stride));
                insertions.Add(((int)(first + (long)vertexCount * stride), data));
                vertexGrowth[lod] += data.Length;
            }
            if (faceDataCount > 0)
            {
                var data = new byte[edit.DuplicateOf.Length * FaceDataSize];
                for (var i = 0; i < edit.DuplicateOf.Length; i++)
                    bytes.AsSpan((int)(faceData + (meshStart[m] + edit.DuplicateOf[i]) * FaceDataSize), FaceDataSize).CopyTo(data.AsSpan(i * FaceDataSize));
                insertions.Add(((int)(faceData + (meshStart[m] + vertexCount) * FaceDataSize), data));
                faceDataGrowth += edit.DuplicateOf.Length;
            }
        }

        // Inserted bytes move what follows them; only the LODs' main meshes and their buffers are known to move with them.
        if (insertions.Count > 0)
        {
            var unknown = Enumerable.Range(0, meshCount).Any(m => lodOf[m] < 0);
            for (var lod = 0; lod < _lodCount && !unknown; lod++)
                unknown = new[] { 14, 18, 22, 26 }.Any(at => U16(bytes, _lodTable + lod * LodSize + at) != 0);
            if (unknown)
                throw new NotSupportedException(UnknownPartsMessage);
        }

        var ordered = insertions.OrderBy(i => i.At).ToList();
        var result = new byte[bytes.Length + ordered.Sum(i => i.Data.Length)];
        int read = 0, write = 0;
        foreach (var (at, data) in ordered)
        {
            bytes.AsSpan(read, at - read).CopyTo(result.AsSpan(write));
            write += at - read;
            data.CopyTo(result, write);
            write += data.Length;
            read = at;
        }
        bytes.AsSpan(read).CopyTo(result.AsSpan(write));

        // Every table lies before the face data, so field positions are the same in both files. A
        // position at an insertion point (the next stream, the index buffer) moves with it.
        long Map(long position) => position + ordered.Where(i => i.At <= position).Sum(i => (long)i.Data.Length);
        void Remap(int at)
        {
            var value = U32(bytes, at);
            if (value != 0)
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), checked((uint)Map(value)));
        }
        void Grow(int at, int delta) => BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), checked(U32(bytes, at) + (uint)delta));

        Grow(8, faceDataGrowth * FaceDataSize);
        if (faceDataCount > 0)
            Grow(_meshHeader + 48, faceDataGrowth);
        for (var m = 0; m < meshCount; m++)
        {
            if (lodOf[m] < 0)
                continue;
            var mesh = _meshTable + m * MeshSize;
            long lodStart = U32(bytes, 16 + lodOf[m] * 4);
            for (var stream = 0; stream < Math.Min((int)bytes[mesh + 35], 3); stream++)
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(mesh + 20 + stream * 4),
                    checked((uint)(Map(lodStart + U32(bytes, mesh + 20 + stream * 4)) - Map(lodStart))));
        }
        // The header's vertex and index offsets of all three LODs: a model with fewer LODs can still hold
        // non-zero ones for the rest (the end of LOD 0's index data), which must keep pointing there.
        for (var lod = 0; lod < 3; lod++)
        {
            Remap(16 + lod * 4);
            Remap(28 + lod * 4);
        }
        // LOD layout (lod.py): edge geometry offset at 32, vertex buffer size at 44, vertex and index data offsets at 52 and 56.
        for (var lod = 0; lod < _lodCount; lod++)
        {
            Grow(40 + lod * 4, vertexGrowth[lod]);
            var at = _lodTable + lod * LodSize;
            Remap(at + 32);
            Grow(at + 44, vertexGrowth[lod]);
            Remap(at + 52);
            Remap(at + 56);
        }
        // The LOD table always holds three: an unused one's non-zero offsets keep pointing where they did, as the header's do.
        for (var lod = _lodCount; lod < 3; lod++)
        {
            var at = _lodTable + lod * LodSize;
            Remap(at + 32);
            Remap(at + 52);
            Remap(at + 56);
        }

        foreach (var edit in edits)
        {
            var mesh = _meshTable + edit.MeshIndex * MeshSize;
            var lod = lodOf[edit.MeshIndex];
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(mesh), (ushort)edit.Uv1.Length);
            var uv = FindElement(edit.MeshIndex, UsageUv, 0)!.Value;
            var half = uv.Type is TypeHalf2 or TypeHalf4;
            var uvAt = VertexElementStart(result, lod, mesh, uv, edit.Uv1.Length, half ? 4 : 8, out var uvStride);
            for (var v = 0; v < edit.Uv1.Length; v++)
            {
                var at = (int)(uvAt + (long)v * uvStride);
                if (half)
                {
                    BinaryPrimitives.WriteHalfLittleEndian(result.AsSpan(at), (Half)edit.Uv1[v].X);
                    BinaryPrimitives.WriteHalfLittleEndian(result.AsSpan(at + 2), (Half)edit.Uv1[v].Y);
                }
                else
                {
                    WriteF32(result, at, edit.Uv1[v].X);
                    WriteF32(result, at + 4, edit.Uv1[v].Y);
                }
            }
            if (edit.Flip.Any(f => f))
            {
                var binormal = FindElement(edit.MeshIndex, UsageBinormal, null)!.Value;
                var binormalAt = VertexElementStart(result, lod, mesh, binormal, edit.Flip.Length, 4, out var binormalStride);
                for (var v = 0; v < edit.Flip.Length; v++)
                {
                    var at = (int)(binormalAt + (long)v * binormalStride) + 3;
                    if (edit.Flip[v])
                        result[at] = (byte)(result[at] >= 128 ? 0 : 255);
                }
            }

            var indexOffset = U32(result, 28 + lod * 4);
            var startIndex = U32(result, mesh + 16);
            foreach (var (at, vertex) in edit.Repoint)
            {
                var position = (int)(indexOffset + (startIndex + (long)at) * 2);
                Require(position + 2 <= result.Length, "index buffer");
                BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(position), (ushort)vertex);
            }

            // Shape values of this mesh: every shape key's shape meshes in this LOD that name its start index.
            // The shape tables lie before every insertion, so they sit at the same place in both files.
            if (edit.ShapeRepoint.Count == 0)
                continue;
            var matched = new HashSet<(int At, int Vertex)>();
            for (var s = 0; s < shapeCount; s++)
            {
                int first = U16(bytes, _shapeTable + s * 16 + 4 + lod * 2), count = U16(bytes, _shapeTable + s * 16 + 10 + lod * 2);
                for (var sm = first; sm < first + count; sm++)
                {
                    if (sm >= shapeMeshCount)
                        throw new InvalidDataException("A shape key references a mesh outside the shape table.");
                    var at = shapeMeshTable + sm * 12;
                    if (U32(bytes, at) != startIndex)
                        continue;
                    long valueCount = U32(bytes, at + 4), valueOffset = U32(bytes, at + 8);
                    if (valueOffset + valueCount > shapeValueCount)
                        throw new InvalidDataException("A shape mesh references values outside the shape table.");
                    for (var v = valueOffset; v < valueOffset + valueCount; v++)
                    {
                        var entry = (int)(shapeValueTable + v * 4);
                        var key = ((int)U16(bytes, entry), (int)U16(bytes, entry + 2));
                        if (!edit.ShapeRepoint.TryGetValue(key, out var vertex))
                            continue;
                        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(entry + 2), (ushort)vertex);
                        matched.Add(key);
                    }
                }
            }
            if (matched.Count != edit.ShapeRepoint.Count)
                throw new ArgumentException("A re-pointed shape value names no shape value of its mesh.", nameof(edits));
        }
        return result;
    }

    /// <summary> Where <paramref name="element"/> of a mesh's first vertex lies in <paramref name="bytes"/>, checked for <paramref name="count"/> vertices. </summary>
    private static long VertexElementStart(byte[] bytes, int lod, int mesh, Element element, int count, int size, out int stride)
    {
        if (element.Stream > 2)
            throw new InvalidDataException("A vertex element references an invalid stream.");
        stride = bytes[mesh + 32 + element.Stream];
        if (stride < size || element.Offset + size > stride)
            throw new InvalidDataException("A vertex stream stride is inconsistent.");
        var first = (long)U32(bytes, 16 + lod * 4) + U32(bytes, mesh + 20 + element.Stream * 4) + element.Offset;
        Require(first + (long)(count - 1) * stride + size <= bytes.Length, "vertex buffer");
        return first;
    }

    /// <summary> The mesh's first element of <paramref name="usage"/> (and usage index, when given). </summary>
    private Element? FindElement(int mesh, byte usage, byte? usageIndex)
    {
        foreach (var element in _declarations[mesh])
            if (element.Usage == usage && (usageIndex is not { } index || element.UsageIndex == index))
                return element;
        return null;
    }
}
