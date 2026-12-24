using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace InstantEdit.Services.NeckSeam;

/// <summary> One LOD-0 mesh with the vertex data the neck seam analysis reads. </summary>
internal sealed class SkinMesh
{
    public required int MeshIndex { get; init; }
    public required string Material { get; init; }
    public required Vector3[] Positions { get; init; }
    public required Vector3[] Normals { get; init; }
    /// <summary> The stored binormal (the "tangent" usage) and its handedness sign (+1 or -1). </summary>
    public required Vector3[] Binormals { get; init; }
    public required float[] BinormalSigns { get; init; }
    /// <summary> UV set 1 (uv0.xy) and UV set 2 (uv0.zw); the second is zero when the mesh has none. </summary>
    public required Vector2[] Uv1 { get; init; }
    public required Vector2[] Uv2 { get; init; }
    public required bool HasUv2 { get; init; }
    /// <summary> Vertex colour 0 in 0..1, white when the mesh stores none. </summary>
    public required Vector4[] Colors { get; init; }
    /// <summary> <see cref="Influences"/> bone-table indices and weights (0..1) per vertex. </summary>
    public required byte[] BlendIndices { get; init; }
    public required float[] BlendWeights { get; init; }
    public required int Influences { get; init; }
    /// <summary> Bone names of the mesh's bone table, which the blend indices index. </summary>
    public required string[] Bones { get; init; }
    /// <summary>
    /// The triangles the game draws, three vertex indices each: the submeshes whose attributes are all
    /// enabled, with the enabled shape keys' replacement vertices. Every triangle when no masks are known.
    /// Seam connector submeshes are never among them (see <see cref="Connectors"/>).
    /// </summary>
    public required int[] Triangles { get; init; }
    /// <summary>
    /// The drawn triangles of the game's seam connectors, by what they join ("neck", "wrist", "waist",
    /// "ankle"): submeshes behind an atr_cn_ attribute, bands of skin that sit just inside the body
    /// under a seam so a gap there shows skin instead of a hole.
    /// </summary>
    public IReadOnlyDictionary<string, int[]> Connectors { get; init; } = new Dictionary<string, int[]>();
    /// <summary> Whether positions are stored as half floats, which round to about 1 mm a metre from the origin. </summary>
    public bool HalfPositions { get; init; }
    public int VertexCount => Positions.Length;
}

/// <summary> One neck morph (connection vertex) entry of a face model. </summary>
internal readonly record struct NeckMorph(Vector3 Position, Vector3 Normal, byte BoneA, byte BoneB);

/// <summary> New model-space data for one LOD 0 vertex; null leaves that element as it is. </summary>
internal readonly record struct SkinVertexChange(int Mesh, int Vertex, Vector3? Position, Vector3? Normal, Vector3? Binormal);

/// <summary>
/// The parts of a Dawntrail (V6) model the seam work needs: LOD-0 skin meshes with positions,
/// normals, binormals, both UV sets, vertex colour and weights, the triangles drawn for a character's
/// enabled attributes and shape keys, and the neck morph table. Layout follows the add-on's xivpy
/// reader (file.py, headers.py, lod.py, mesh.py, shapes.py).
/// </summary>
internal sealed partial class SkinModel
{
    public const uint V6 = 0x01000006;
    public const uint NeckMorphFlag = 0x00006699;
    private const int FileHeaderSize = 68;
    private const int DeclarationSize = 17 * 8;
    private const int MeshHeaderSize = 56;
    private const int ElementIdSize = 32;
    private const int LodSize = 60;
    private const int ExtraLodSize = 40;
    private const int MeshSize = 36;
    private const int NeckMorphSize = 32;

    private const byte UsagePosition = 0, UsageWeights = 1, UsageIndices = 2, UsageNormal = 3, UsageUv = 4, UsageBinormal = 6, UsageColor = 7;
    private const byte TypeSingle2 = 1, TypeSingle3 = 2, TypeSingle4 = 3, TypeUByte4 = 5, TypeNByte4 = 8, TypeHalf2 = 13, TypeHalf4 = 14, TypeUShort4 = 17;

    private readonly byte[] _bytes;
    private readonly int _meshHeader;
    private readonly int _lodTable;
    private readonly int _neckMorphTable;
    private readonly int _lodCount;
    private readonly int _meshTable;
    private readonly int _shapeTable;
    private readonly List<Element>[] _declarations;

    public IReadOnlyList<SkinMesh> Meshes { get; }
    public IReadOnlyList<string> Materials { get; }
    public IReadOnlyList<string> Bones { get; }
    /// <summary> Bone tables as indices into <see cref="Bones"/>. </summary>
    public IReadOnlyList<ushort[]> BoneTables { get; }
    public IReadOnlyList<NeckMorph> NeckMorphs { get; }
    /// <summary> Attribute names, in the order the enabled-attribute mask's bits follow. </summary>
    public IReadOnlyList<string> Attributes { get; }
    /// <summary> Shape key names, in the order the enabled-shape mask's bits follow. </summary>
    public IReadOnlyList<string> Shapes { get; }

    private SkinModel(byte[] bytes, int meshHeader, int lodTable, int neckMorphTable, int lodCount, int meshTable, int shapeTable, List<Element>[] declarations,
        IReadOnlyList<SkinMesh> meshes, IReadOnlyList<string> materials, IReadOnlyList<string> bones, IReadOnlyList<ushort[]> boneTables,
        IReadOnlyList<NeckMorph> neckMorphs, IReadOnlyList<string> attributes, IReadOnlyList<string> shapes)
    {
        _bytes = bytes;
        _meshHeader = meshHeader;
        _lodTable = lodTable;
        _neckMorphTable = neckMorphTable;
        _lodCount = lodCount;
        _meshTable = meshTable;
        _shapeTable = shapeTable;
        _declarations = declarations;
        Meshes = meshes;
        Materials = materials;
        Bones = bones;
        BoneTables = boneTables;
        NeckMorphs = neckMorphs;
        Attributes = attributes;
        Shapes = shapes;
    }

    private readonly record struct Element(byte Stream, byte Offset, byte Type, byte Usage, byte UsageIndex);

    /// <summary> A submesh's index range (relative to its mesh's first index) and the attributes it needs. </summary>
    private readonly record struct Submesh(long Start, long Count, uint Attributes);

    /// <summary> The attribute prefix of the game's seam connectors (atr_cn_neck, atr_cn_wrist, atr_cn_waist, atr_cn_ankle). </summary>
    public const string ConnectorPrefix = "atr_cn_";

    /// <param name="attributes">The character's enabled-attribute mask for this model; null draws every submesh.</param>
    /// <param name="shapes">The enabled shape-key mask; null applies none.</param>
    public static SkinModel Read(byte[] bytes, uint? attributes = null, uint? shapes = null)
    {
        Require(bytes.Length >= FileHeaderSize + 8, "file header");
        if (U32(bytes, 0) != V6)
            throw new NotSupportedException("Only Dawntrail (V6) models are supported.");
        var stackSize = U32(bytes, 4);
        var runtimeSize = U32(bytes, 8);
        int declarationCount = U16(bytes, 12);
        var vertexOffset = U32(bytes, 16);
        var indexOffset = U32(bytes, 28);
        var indexBufferSize = U32(bytes, 52);
        int lodCount = bytes[64];
        if (lodCount is < 1 or > 3)
            throw new InvalidDataException("The model has an invalid LOD count.");
        var dataOffset = checked(FileHeaderSize + (long)stackSize + runtimeSize);
        Require(dataOffset <= bytes.Length && indexOffset + (long)indexBufferSize <= bytes.Length, "geometry");

        var declarations = new List<Element>[declarationCount];
        for (var d = 0; d < declarationCount; d++)
        {
            declarations[d] = [];
            var at = FileHeaderSize + d * DeclarationSize;
            Require(at + DeclarationSize <= bytes.Length, "vertex declaration");
            for (var e = 0; e < 17; e++)
            {
                var element = at + e * 8;
                if (bytes[element] == 0xFF)
                    break;
                declarations[d].Add(new Element(bytes[element], bytes[element + 1], bytes[element + 2], bytes[element + 3], bytes[element + 4]));
            }
        }

        var stringHeader = FileHeaderSize + declarationCount * DeclarationSize;
        var stringSize = (int)U32(bytes, stringHeader + 4);
        var stringBlock = stringHeader + 8;
        Require(stringBlock + (long)stringSize <= bytes.Length, "string table");
        var meshHeader = stringBlock + stringSize;
        Require(meshHeader + MeshHeaderSize <= bytes.Length, "mesh header");
        int meshCount = U16(bytes, meshHeader + 4);
        int attributeCount = U16(bytes, meshHeader + 6);
        int submeshCount = U16(bytes, meshHeader + 8);
        int materialCount = U16(bytes, meshHeader + 10);
        int boneCount = U16(bytes, meshHeader + 12);
        int boneTableCount = U16(bytes, meshHeader + 14);
        int shapeCount = U16(bytes, meshHeader + 16);
        int shapeMeshCount = U16(bytes, meshHeader + 18);
        int shapeValueCount = U16(bytes, meshHeader + 20);
        int elementIdCount = U16(bytes, meshHeader + 24);
        int terrainShadowMeshCount = bytes[meshHeader + 26];
        var flags2 = bytes[meshHeader + 27];
        int terrainShadowSubmeshCount = U16(bytes, meshHeader + 38);
        int neckMorphCount = bytes[meshHeader + 43];
        int boneTableArrayCount = U16(bytes, meshHeader + 44);
        var faceDataCount = U32(bytes, meshHeader + 48);

        var cursor = meshHeader + MeshHeaderSize + elementIdCount * ElementIdSize;
        var lodTable = cursor;
        cursor += 3 * LodSize + ((flags2 & 0x10) != 0 ? 3 * ExtraLodSize : 0);
        var meshTable = cursor;
        cursor += meshCount * MeshSize;
        var attributeTable = cursor;
        cursor += attributeCount * 4;
        cursor += terrainShadowMeshCount * 20;
        var submeshTable = cursor;
        cursor += submeshCount * 16;
        cursor += terrainShadowSubmeshCount * 12;
        var materialTable = cursor;
        cursor += materialCount * 4;
        var boneNameTable = cursor;
        cursor += boneCount * 4;
        var boneTables = cursor;
        cursor += boneTableCount * 4 + boneTableArrayCount * 2;
        var shapeTable = cursor;
        var shapeMeshTable = shapeTable + shapeCount * 16;
        var shapeValueTable = shapeMeshTable + shapeMeshCount * 12;
        cursor += shapeCount * 16 + shapeMeshCount * 12 + shapeValueCount * 4;
        Require(cursor + 4 <= bytes.Length, "submesh bone map");
        cursor = checked(cursor + 4 + (int)U32(bytes, cursor));
        var neckMorphTable = cursor;
        cursor += neckMorphCount * NeckMorphSize;
        cursor = checked(cursor + (int)faceDataCount * 16);
        Require(cursor < bytes.Length, "padding");
        cursor += 1 + bytes[cursor];
        cursor += (4 + boneCount) * 32;
        if (cursor > dataOffset)
            throw new InvalidDataException("The model's tables overlap its geometry.");

        var materials = ReadNames(bytes, materialTable, materialCount, stringBlock, stringSize);
        var bones = ReadNames(bytes, boneNameTable, boneCount, stringBlock, stringSize);
        var attributeNames = ReadNames(bytes, attributeTable, attributeCount, stringBlock, stringSize);
        var connectorBits = new Dictionary<int, string>();
        for (var a = 0; a < Math.Min(attributeNames.Count, 32); a++)
            if (attributeNames[a].StartsWith(ConnectorPrefix, StringComparison.OrdinalIgnoreCase) && attributeNames[a].Length > ConnectorPrefix.Length)
                connectorBits[a] = attributeNames[a][ConnectorPrefix.Length..].ToLowerInvariant();
        var shapeNames = ReadNames(bytes, shapeTable, shapeCount, stringBlock, stringSize, stride: 16);
        var tables = new ushort[boneTableCount][];
        for (var t = 0; t < boneTableCount; t++)
        {
            var header = boneTables + t * 4;
            int offset = U16(bytes, header);
            int count = U16(bytes, header + 2);
            var start = header + offset * 4;
            Require(start + count * 2 <= bytes.Length, "bone table");
            tables[t] = new ushort[count];
            for (var i = 0; i < count; i++)
            {
                tables[t][i] = U16(bytes, start + i * 2);
                if (tables[t][i] >= boneCount)
                    throw new InvalidDataException("A bone table references a bone outside the bone list.");
            }
        }

        var morphs = new NeckMorph[neckMorphCount];
        for (var i = 0; i < neckMorphCount; i++)
        {
            var at = neckMorphTable + i * NeckMorphSize;
            morphs[i] = new NeckMorph(new Vector3(F32(bytes, at), F32(bytes, at + 4), F32(bytes, at + 8)),
                new Vector3(F32(bytes, at + 16), F32(bytes, at + 20), F32(bytes, at + 24)), bytes[at + 28], bytes[at + 29]);
        }

        // LOD 0 shape key edits of the enabled shapes: (mesh start index, index position in the mesh, replacing vertex).
        var shapeEdits = new List<(uint MeshStart, int At, int Vertex)>();
        if (shapes is { } enabledShapes && shapeCount > 0)
        {
            Require(shapeValueTable + (long)shapeValueCount * 4 <= bytes.Length, "shape key table");
            for (var s = 0; s < Math.Min(shapeCount, 32); s++)
            {
                if ((enabledShapes & (1u << s)) == 0)
                    continue;
                int first = U16(bytes, shapeTable + s * 16 + 4), count = U16(bytes, shapeTable + s * 16 + 10);
                for (var sm = first; sm < first + count; sm++)
                {
                    if (sm >= shapeMeshCount)
                        throw new InvalidDataException("A shape key references a mesh outside the shape table.");
                    var at = shapeMeshTable + sm * 12;
                    var meshStart = U32(bytes, at);
                    long valueCount = U32(bytes, at + 4), valueOffset = U32(bytes, at + 8);
                    if (valueOffset + valueCount > shapeValueCount)
                        throw new InvalidDataException("A shape mesh references values outside the shape table.");
                    for (var v = valueOffset; v < valueOffset + valueCount; v++)
                        shapeEdits.Add((meshStart, U16(bytes, (int)(shapeValueTable + v * 4)), U16(bytes, (int)(shapeValueTable + v * 4 + 2))));
                }
            }
        }

        int lod0Mesh = U16(bytes, lodTable);
        int lod0Count = U16(bytes, lodTable + 2);
        if (lod0Mesh + lod0Count > meshCount)
            throw new InvalidDataException("LOD 0 references meshes outside the mesh table.");
        var indexTotal = indexBufferSize / 2;
        var meshes = new List<SkinMesh>();
        for (var m = lod0Mesh; m < lod0Mesh + lod0Count; m++)
        {
            var mesh = meshTable + m * MeshSize;
            int vertexCount = U16(bytes, mesh);
            var indexCount = U32(bytes, mesh + 4);
            int materialIndex = U16(bytes, mesh + 8);
            int submeshIndex = U16(bytes, mesh + 10), meshSubmeshes = U16(bytes, mesh + 12);
            int boneTableIndex = U16(bytes, mesh + 14);
            var startIndex = U32(bytes, mesh + 16);
            if (vertexCount == 0 || indexCount < 3 || m >= declarationCount)
                continue;
            if (materialIndex >= materials.Count)
                throw new InvalidDataException("A mesh uses a material outside the material table.");
            if (startIndex + (long)indexCount > indexTotal)
                throw new InvalidDataException("A mesh reads past the index buffer.");
            if (submeshIndex + meshSubmeshes > submeshCount)
                throw new InvalidDataException("A mesh names submeshes outside the submesh table.");
            var submeshes = new Submesh[meshSubmeshes];
            for (var s = 0; s < meshSubmeshes; s++)
            {
                var at = submeshTable + (submeshIndex + s) * 16;
                submeshes[s] = new Submesh(U32(bytes, at) - (long)startIndex, U32(bytes, at + 4), U32(bytes, at + 8));
            }
            meshes.Add(ReadMesh(bytes, vertexOffset, indexOffset, mesh, m, vertexCount, indexCount, startIndex, declarations[m],
                materials[materialIndex], boneTableIndex < tables.Length ? tables[boneTableIndex].Select(b => bones[b]).ToArray() : [],
                submeshes, attributes, connectorBits, shapeEdits.Where(e => e.MeshStart == startIndex).Select(e => (e.At, e.Vertex))));
        }

        return new SkinModel(bytes, meshHeader, lodTable, neckMorphTable, lodCount, meshTable, shapeTable, declarations, meshes, materials, bones, tables, morphs,
            attributeNames, shapeNames);
    }

    private static SkinMesh ReadMesh(byte[] bytes, uint vertexOffset, uint indexOffset, int mesh, int meshIndex, int count, uint indexCount,
        uint startIndex, List<Element> elements, string material, string[] bones, Submesh[] submeshes, uint? attributes,
        IReadOnlyDictionary<int, string> connectorBits, IEnumerable<(int At, int Vertex)> shapeEdits)
    {
        var positions = new Vector3[count];
        var normals = new Vector3[count];
        var binormals = new Vector3[count];
        var signs = new float[count];
        var uv1 = new Vector2[count];
        var uv2 = new Vector2[count];
        var colors = new Vector4[count];
        Array.Fill(colors, Vector4.One);
        Array.Fill(signs, 1f);
        var influences = 4;
        foreach (var element in elements)
            if (element.Usage is UsageWeights or UsageIndices && element.Type == TypeUShort4)
                influences = 8;
        var indices = new byte[count * influences];
        var weights = new float[count * influences];
        bool hasPosition = false, hasUv2 = false, halfPositions = false;

        foreach (var element in elements)
        {
            switch (element.Usage)
            {
                case UsagePosition:
                    hasPosition = true;
                    halfPositions = element.Type == TypeHalf4;
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) => positions[v] = ReadVector3(bytes, at, element.Type));
                    break;
                case UsageNormal:
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) => normals[v] = SafeNormalize(ReadVector3(bytes, at, element.Type)));
                    break;
                case UsageBinormal when element.Type == TypeNByte4:
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) =>
                    {
                        binormals[v] = SafeNormalize(new Vector3(bytes[at] / 127.5f - 1f, bytes[at + 1] / 127.5f - 1f, bytes[at + 2] / 127.5f - 1f));
                        signs[v] = bytes[at + 3] >= 128 ? 1f : -1f;
                    });
                    break;
                case UsageUv when element.UsageIndex == 0:
                    var four = element.Type is TypeSingle4 or TypeHalf4;
                    hasUv2 = four;
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) =>
                    {
                        var uv = ReadVector4(bytes, at, element.Type);
                        uv1[v] = new Vector2(uv.X, uv.Y);
                        if (four)
                            uv2[v] = new Vector2(uv.Z, uv.W);
                    });
                    break;
                case UsageColor when element.UsageIndex == 0 && element.Type == TypeNByte4:
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) =>
                        colors[v] = new Vector4(bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]) / 255f);
                    break;
                case UsageWeights:
                case UsageIndices:
                    var width = element.Type == TypeUShort4 ? 8 : element.Type is TypeUByte4 or TypeNByte4 ? 4 : 0;
                    if (width == 0)
                        throw new NotSupportedException($"Unsupported skin weight layout (type {element.Type}).");
                    var isWeights = element.Usage == UsageWeights;
                    Decode(bytes, vertexOffset, mesh, element, count, (v, at) =>
                    {
                        for (var i = 0; i < width; i++)
                        {
                            if (isWeights) weights[v * influences + i] = bytes[at + i] / 255f;
                            else indices[v * influences + i] = bytes[at + i];
                        }
                    });
                    break;
            }
        }
        if (!hasPosition)
            throw new NotSupportedException("A mesh has no position data.");

        var indexList = new int[indexCount];
        for (var i = 0; i < indexList.Length; i++)
        {
            int vertex = U16(bytes, (int)(indexOffset + (startIndex + i) * 2));
            if (vertex >= count)
                throw new InvalidDataException("A vertex index points outside its mesh.");
            indexList[i] = vertex;
        }
        // A shape key swaps index entries for its replacement vertices, which follow the mesh's own.
        foreach (var (at, vertex) in shapeEdits)
            if (at < indexList.Length && vertex < count)
                indexList[at] = vertex;
        var connectorMask = 0u;
        foreach (var bit in connectorBits.Keys)
            connectorMask |= 1u << bit;
        int[] triangles;
        var connectors = new Dictionary<string, List<int>>();
        if (submeshes.Length == 0 || (attributes is null && !submeshes.Any(s => (s.Attributes & connectorMask) != 0)))
            triangles = indexList[..(indexList.Length - indexList.Length % 3)];
        else
        {
            var enabled = attributes ?? uint.MaxValue;
            var drawn = new List<int>(indexList.Length);
            foreach (var submesh in submeshes)
            {
                if ((submesh.Attributes & ~enabled) != 0)
                    continue;
                if (submesh.Start < 0 || submesh.Start + submesh.Count > indexList.Length)
                    throw new InvalidDataException("A submesh reads past its mesh's index list.");
                var target = drawn;
                if ((submesh.Attributes & connectorMask) != 0)
                {
                    var kind = connectorBits[System.Numerics.BitOperations.TrailingZeroCount(submesh.Attributes & connectorMask)];
                    if (!connectors.TryGetValue(kind, out target))
                        connectors[kind] = target = [];
                }
                for (var i = submesh.Start; i < submesh.Start + submesh.Count - submesh.Count % 3; i++)
                    target.Add(indexList[i]);
            }
            triangles = drawn.ToArray();
        }

        return new SkinMesh
        {
            MeshIndex = meshIndex, Material = material, Positions = positions, Normals = normals, Binormals = binormals, BinormalSigns = signs,
            Uv1 = uv1, Uv2 = uv2, HasUv2 = hasUv2, Colors = colors, BlendIndices = indices, BlendWeights = weights, Influences = influences,
            Bones = bones, Triangles = triangles, HalfPositions = halfPositions,
            Connectors = connectors.ToDictionary(p => p.Key, p => p.Value.ToArray()),
        };
    }

    /// <summary>
    /// A copy of this model with <paramref name="morphs"/> as its neck morph table. Only a model
    /// without one can take a table: the entries are inserted where the table belongs, LOD 0 is
    /// pointed at them (later LODs start after them with none, like vanilla faces), and every
    /// absolute offset past the insertion moves by the inserted size. Entries are 32 bytes, so the
    /// 8-byte alignment of the geometry is kept.
    /// </summary>
    public byte[] WithNeckMorphs(IReadOnlyList<NeckMorph> morphs)
    {
        if (NeckMorphs.Count != 0)
            throw new InvalidOperationException("The model already has a neck morph table.");
        if (morphs.Count is < 1 or > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(morphs), "A neck morph table holds 1 to 255 entries.");
        var inserted = morphs.Count * NeckMorphSize;
        var result = new byte[_bytes.Length + inserted];
        _bytes.AsSpan(0, _neckMorphTable).CopyTo(result);
        _bytes.AsSpan(_neckMorphTable).CopyTo(result.AsSpan(_neckMorphTable + inserted));
        for (var i = 0; i < morphs.Count; i++)
        {
            var at = _neckMorphTable + i * NeckMorphSize;
            var morph = morphs[i];
            WriteF32(result, at, morph.Position.X);
            WriteF32(result, at + 4, morph.Position.Y);
            WriteF32(result, at + 8, morph.Position.Z);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at + 12), NeckMorphFlag);
            WriteF32(result, at + 16, morph.Normal.X);
            WriteF32(result, at + 20, morph.Normal.Y);
            WriteF32(result, at + 24, morph.Normal.Z);
            result[at + 28] = morph.BoneA;
            result[at + 29] = morph.BoneB;
        }

        // Runtime size, then the offsets to the geometry.
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), checked(U32(result, 8) + (uint)inserted));
        MdlOffsets.Move(result, _lodTable, offset => checked(offset + (uint)inserted));
        // LOD layout (lod.py): neck morph offset and count at 40 and 41.
        result[_meshHeader + 43] = (byte)morphs.Count;
        for (var lod = 0; lod < _lodCount; lod++)
        {
            var at = _lodTable + lod * LodSize;
            result[at + 40] = (byte)(lod == 0 ? 0 : morphs.Count);
            result[at + 41] = (byte)(lod == 0 ? morphs.Count : 0);
        }
        return result;
    }

    /// <summary>
    /// A copy of this model with <paramref name="changes"/> written into LOD 0's vertex buffer, each
    /// in its element's own format (the binormal keeps its handedness byte, four-component elements
    /// their fourth). Everything else stays byte for byte, the bounding boxes included: seam fixes move
    /// vertices by millimetres.
    /// </summary>
    public byte[] WithVertexChanges(IEnumerable<SkinVertexChange> changes)
    {
        var result = (byte[])_bytes.Clone();
        var vertexOffset = U32(result, 16);
        foreach (var change in changes)
        {
            if (change.Mesh < 0 || change.Mesh >= _declarations.Length)
                throw new ArgumentOutOfRangeException(nameof(changes), "A vertex change names a mesh outside the model.");
            var mesh = _meshTable + change.Mesh * MeshSize;
            if (change.Vertex < 0 || change.Vertex >= U16(result, mesh))
                throw new ArgumentOutOfRangeException(nameof(changes), "A vertex change names a vertex outside its mesh.");
            foreach (var element in _declarations[change.Mesh])
            {
                var value = element.Usage switch
                {
                    UsagePosition => change.Position,
                    UsageNormal => change.Normal,
                    UsageBinormal when element.Type == TypeNByte4 => change.Binormal,
                    _ => null,
                };
                if (value is not { } v)
                    continue;
                var at = (int)(vertexOffset + U32(result, mesh + 20 + element.Stream * 4) + (long)change.Vertex * result[mesh + 32 + element.Stream] + element.Offset);
                switch (element.Type)
                {
                    case TypeSingle3 or TypeSingle4:
                        Require(at + 12 <= result.Length, "vertex buffer");
                        WriteF32(result, at, v.X);
                        WriteF32(result, at + 4, v.Y);
                        WriteF32(result, at + 8, v.Z);
                        break;
                    case TypeHalf4:
                        Require(at + 6 <= result.Length, "vertex buffer");
                        BinaryPrimitives.WriteHalfLittleEndian(result.AsSpan(at), (Half)v.X);
                        BinaryPrimitives.WriteHalfLittleEndian(result.AsSpan(at + 2), (Half)v.Y);
                        BinaryPrimitives.WriteHalfLittleEndian(result.AsSpan(at + 4), (Half)v.Z);
                        break;
                    case TypeNByte4:
                        Require(at + 3 <= result.Length, "vertex buffer");
                        result[at] = UNorm(v.X);
                        result[at + 1] = UNorm(v.Y);
                        result[at + 2] = UNorm(v.Z);
                        break;
                    default:
                        throw new NotSupportedException($"Vertex element type {element.Type} can't be written.");
                }
            }
        }
        return result;
    }

    /// <summary>
    /// A copy of this model whose meshes on <paramref name="material"/> have no muscle tone (vertex colour red 0) where their
    /// colour is plain white, which is what a model that lost its vertex colours holds; in every LOD. Null when none is white.
    /// </summary>
    public byte[]? WithoutLostMuscleTone(string material)
    {
        var result = (byte[])_bytes.Clone();
        var changed = false;
        for (var lod = 0; lod < _lodCount; lod++)
        {
            int first = U16(result, _lodTable + lod * LodSize), count = U16(result, _lodTable + lod * LodSize + 2);
            for (var m = first; m < Math.Min(first + count, _declarations.Length); m++)
            {
                var mesh = _meshTable + m * MeshSize;
                int materialIndex = U16(result, mesh + 8);
                if (materialIndex >= Materials.Count || Materials[materialIndex] != material)
                    continue;
                foreach (var element in _declarations[m].Where(e => e.Usage == UsageColor && e.UsageIndex == 0 && e.Type == TypeNByte4))
                    Decode(result, U32(result, 16 + lod * 4), mesh, element, U16(result, mesh), (_, at) =>
                    {
                        if (U32(result, at) != uint.MaxValue)
                            return;
                        result[at] = 0;
                        changed = true;
                    });
            }
        }
        return changed ? result : null;
    }

    /// <summary> A −1..1 component as the byte <see cref="ReadVector3"/> reads back (b / 127.5 − 1). </summary>
    private static byte UNorm(float value) => (byte)Math.Clamp((int)MathF.Round((value + 1f) * 127.5f), 0, 255);

    private static void Decode(byte[] bytes, uint vertexOffset, int mesh, Element element, int count, Action<int, int> read)
    {
        var size = element.Type switch
        {
            TypeSingle2 => 8, TypeSingle3 => 12, TypeSingle4 => 16, TypeUByte4 or TypeNByte4 => 4,
            TypeHalf2 => 4, TypeHalf4 => 8, TypeUShort4 => 8,
            _ => throw new NotSupportedException($"Unsupported vertex element type {element.Type}."),
        };
        if (element.Stream > 2)
            throw new InvalidDataException("A vertex element references an invalid stream.");
        var streamOffset = U32(bytes, mesh + 20 + element.Stream * 4);
        int stride = bytes[mesh + 32 + element.Stream];
        if (stride < size || element.Offset + size > stride)
            throw new InvalidDataException("A vertex stream stride is inconsistent.");
        var first = checked((long)vertexOffset + streamOffset);
        var end = checked(first + (long)(count - 1) * stride + element.Offset + size);
        if (end > bytes.Length)
            throw new InvalidDataException("The vertex buffer is truncated.");
        for (var v = 0; v < count; v++)
            read(v, (int)(first + (long)v * stride + element.Offset));
    }

    private static Vector3 ReadVector3(byte[] bytes, int at, byte type) => type switch
    {
        TypeSingle3 or TypeSingle4 => new Vector3(F32(bytes, at), F32(bytes, at + 4), F32(bytes, at + 8)),
        TypeHalf4 => new Vector3(F16(bytes, at), F16(bytes, at + 2), F16(bytes, at + 4)),
        TypeNByte4 => new Vector3(bytes[at] / 127.5f - 1f, bytes[at + 1] / 127.5f - 1f, bytes[at + 2] / 127.5f - 1f),
        _ => throw new NotSupportedException($"Unsupported vector layout (type {type})."),
    };

    private static Vector4 ReadVector4(byte[] bytes, int at, byte type) => type switch
    {
        TypeSingle2 => new Vector4(F32(bytes, at), F32(bytes, at + 4), 0, 0),
        TypeSingle3 => new Vector4(F32(bytes, at), F32(bytes, at + 4), F32(bytes, at + 8), 0),
        TypeSingle4 => new Vector4(F32(bytes, at), F32(bytes, at + 4), F32(bytes, at + 8), F32(bytes, at + 12)),
        TypeHalf2 => new Vector4(F16(bytes, at), F16(bytes, at + 2), 0, 0),
        TypeHalf4 => new Vector4(F16(bytes, at), F16(bytes, at + 2), F16(bytes, at + 4), F16(bytes, at + 6)),
        _ => throw new NotSupportedException($"Unsupported UV layout (type {type})."),
    };

    private static IReadOnlyList<string> ReadNames(byte[] bytes, int table, int count, int block, int blockSize, int stride = 4)
    {
        var names = new string[count];
        for (var i = 0; i < count; i++)
        {
            var offset = (int)U32(bytes, table + i * stride);
            if (offset >= blockSize)
                throw new InvalidDataException("A name points outside the string table.");
            var start = block + offset;
            var end = Array.IndexOf(bytes, (byte)0, start, blockSize - offset);
            if (end < 0)
                throw new InvalidDataException("A name in the string table is not terminated.");
            names[i] = Encoding.UTF8.GetString(bytes, start, end - start);
        }
        return names;
    }

    private static Vector3 SafeNormalize(Vector3 value)
    {
        var length = value.Length();
        return float.IsFinite(length) && length > 1e-6f ? value / length : Vector3.UnitY;
    }

    private static ushort U16(byte[] bytes, int at)
    {
        Require(at >= 0 && at + 2 <= bytes.Length, "model data");
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at, 2));
    }

    private static uint U32(byte[] bytes, int at)
    {
        Require(at >= 0 && at + 4 <= bytes.Length, "model data");
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
    }

    private static float F32(byte[] bytes, int at) => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at, 4));
    private static float F16(byte[] bytes, int at) => (float)BitConverter.Int16BitsToHalf(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(at, 2)));
    private static void WriteF32(byte[] bytes, int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at, 4), value);

    private static void Require(bool condition, string what)
    {
        if (!condition)
            throw new InvalidDataException($"The {what} is outside the file.");
    }
}
