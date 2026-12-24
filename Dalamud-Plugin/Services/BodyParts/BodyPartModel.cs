using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.BodyParts;

/// <summary> A part to add: the triangles of these submeshes (all of the mesh when none are given), as one submesh. </summary>
/// <param name="Attribute">The attribute that switches the part, or null when it is always drawn.</param>
/// <param name="Moves">How far each source vertex moves; null copies the positions as they are.</param>
internal sealed record AddedPart(IReadOnlyList<int> Submeshes, string? Attribute, IReadOnlyDictionary<int, Vector3>? Moves);

/// <summary> Parts of one LOD 0 mesh of another model, which become one mesh. <paramref name="Mesh"/> is its number in the mesh table. </summary>
internal sealed record AddedMesh(BodyPartModel Source, int Mesh, IReadOnlyList<AddedPart> Parts);

/// <summary>
/// A Dawntrail model's tables, as far as copying meshes from one model into another needs them. The copy keeps the
/// vertices' own bytes (weights, normals, UVs), so the parts look and move as in the model they come from.
/// </summary>
internal sealed class BodyPartModel
{
    private const int FileHeaderSize = 68;
    private const int DeclarationSize = 17 * 8;
    private const int ModelHeaderSize = 56;
    private const int ElementIdSize = 32;
    private const int LodSize = 60;
    private const int ExtraLodSize = 40;
    private const int MeshSize = 36;
    private const int TerrainShadowMeshSize = 20;
    private const int SubmeshSize = 16;
    private const int TerrainShadowSubmeshSize = 12;
    private const int ShapeSize = 16;
    private const int BoxSize = 32;
    private const int GlobalBoxes = 4;
    private const int MaxAttributes = 32;
    private const byte UsagePosition = 0, UsageWeights = 1, UsageIndices = 2;
    private const byte TypeSingle3 = 2, TypeSingle4 = 3, TypeHalf4 = 14, TypeUShort4 = 17;

    private sealed record VertexElement(byte Stream, byte Offset, byte Type, byte Usage);

    private readonly byte[] _bytes;
    private readonly int _dataStart, _declarationCount, _stringHeader, _stringCount, _stringSize, _modelHeader, _elementIds, _elementIdCount;
    private readonly int _lodTable, _extraLods, _meshTable, _meshCount, _attributeTable, _terrainShadowMeshes, _submeshTable, _submeshCount;
    private readonly int _terrainShadowSubmeshes, _materialTable, _boneNameTable, _boneTables, _boneTableCount, _boneTableArrayCount;
    private readonly int _shapeTable, _shapeCount, _boneMap, _padding, _boxes;
    private readonly uint _vertexStart, _vertexSize, _indexStart, _indexSize;

    public IReadOnlyList<string> Attributes { get; }
    public IReadOnlyList<string> Materials { get; }
    public IReadOnlyList<string> Bones { get; }

    private int StringBlock => _stringHeader + 8;
    private int FirstMesh => U16(_bytes, _lodTable);
    private int EndMesh => FirstMesh + U16(_bytes, _lodTable + 2);

    public BodyPartModel(byte[] bytes)
    {
        _bytes = bytes;
        Require(bytes.Length >= FileHeaderSize, "file header");
        if (U32(bytes, 0) != ModelInfo.V6)
            throw new NotSupportedException("Only Dawntrail models can take new parts.");
        if (bytes[66] != 0)
            throw new NotSupportedException("The model uses edge geometry, which Instant Edit can't update.");
        _declarationCount = U16(bytes, 12);
        if (U32(bytes, 4) != _declarationCount * DeclarationSize)
            throw new InvalidDataException("The model's vertex declarations don't match its header.");
        var dataStart = checked(FileHeaderSize + (long)U32(bytes, 4) + U32(bytes, 8));
        Require(dataStart <= bytes.Length, "geometry");
        _dataStart = (int)dataStart;
        (_vertexStart, _indexStart, _vertexSize, _indexSize) = (U32(bytes, 16), U32(bytes, 28), U32(bytes, 40), U32(bytes, 52));
        Require(_vertexStart >= _dataStart && _vertexStart + (long)_vertexSize <= _indexStart && _indexStart + (long)_indexSize <= bytes.Length, "geometry");

        _stringHeader = FileHeaderSize + _declarationCount * DeclarationSize;
        _stringCount = U16(bytes, _stringHeader);
        _stringSize = (int)Math.Min(U32(bytes, _stringHeader + 4), int.MaxValue);
        Require(StringBlock + (long)_stringSize + ModelHeaderSize <= _dataStart, "string table");
        _modelHeader = StringBlock + _stringSize;
        _meshCount = U16(bytes, _modelHeader + 4);
        int attributeCount = U16(bytes, _modelHeader + 6);
        _submeshCount = U16(bytes, _modelHeader + 8);
        int materialCount = U16(bytes, _modelHeader + 10), boneCount = U16(bytes, _modelHeader + 12);
        _boneTableCount = U16(bytes, _modelHeader + 14);
        _shapeCount = U16(bytes, _modelHeader + 16);
        int shapeMeshCount = U16(bytes, _modelHeader + 18), shapeValueCount = U16(bytes, _modelHeader + 20);
        _elementIdCount = U16(bytes, _modelHeader + 24);
        _boneTableArrayCount = U16(bytes, _modelHeader + 44);
        if (bytes[_modelHeader + 43] > 0 || U32(bytes, _modelHeader + 48) > 0)
            throw new NotSupportedException("Face models can't take new parts.");
        if (_declarationCount != _meshCount)
            throw new NotSupportedException("The model's vertex declarations don't match its meshes.");

        _elementIds = _modelHeader + ModelHeaderSize;
        _lodTable = _elementIds + _elementIdCount * ElementIdSize;
        _extraLods = _lodTable + 3 * LodSize;
        _meshTable = _extraLods + (HasExtraLods ? 3 * ExtraLodSize : 0);
        _attributeTable = _meshTable + _meshCount * MeshSize;
        _terrainShadowMeshes = _attributeTable + attributeCount * 4;
        _submeshTable = _terrainShadowMeshes + bytes[_modelHeader + 26] * TerrainShadowMeshSize;
        _terrainShadowSubmeshes = _submeshTable + _submeshCount * SubmeshSize;
        _materialTable = _terrainShadowSubmeshes + U16(bytes, _modelHeader + 38) * TerrainShadowSubmeshSize;
        _boneNameTable = _materialTable + materialCount * 4;
        _boneTables = _boneNameTable + boneCount * 4;
        _shapeTable = _boneTables + _boneTableCount * 4 + _boneTableArrayCount * 2;
        _boneMap = _shapeTable + _shapeCount * ShapeSize + shapeMeshCount * 12 + shapeValueCount * 4;
        Require(_boneMap + 4L <= _dataStart, "model tables");
        var padding = _boneMap + 4L + U32(bytes, _boneMap);
        Require(padding < _dataStart, "submesh bone map");
        _padding = (int)padding;
        _boxes = _padding + 1 + bytes[_padding];
        Require(_boxes + (GlobalBoxes + (long)boneCount) * BoxSize <= _dataStart, "bounding boxes");

        Attributes = Names(_attributeTable, attributeCount);
        Materials = Names(_materialTable, materialCount);
        Bones = Names(_boneNameTable, boneCount);
        if (EndMesh > _meshCount)
            throw new InvalidDataException("LOD 0 references meshes outside the mesh table.");
    }

    private bool HasExtraLods => (_bytes[_modelHeader + 27] & 0x10) != 0;

    /// <summary> How many submeshes a mesh has. </summary>
    public int Submeshes(int mesh) => U16(_bytes, MeshAt(mesh) + 12);

    /// <summary> The mesh's triangles in these submeshes (all of them when none are given), three of its vertices each. </summary>
    public int[] Triangles(int mesh, IReadOnlyList<int> submeshes)
    {
        var at = MeshAt(mesh);
        int vertices = U16(_bytes, at), first = U16(_bytes, at + 10), count = U16(_bytes, at + 12);
        var ranges = submeshes.Count == 0
            ? [(Start: (long)U32(_bytes, at + 16), Count: (long)U32(_bytes, at + 4))]
            : submeshes.Select(submesh =>
            {
                if (submesh < 0 || submesh >= count || first + submesh >= _submeshCount)
                    throw new ArgumentOutOfRangeException(nameof(submeshes));
                var entry = _submeshTable + (first + submesh) * SubmeshSize;
                return (Start: (long)U32(_bytes, entry), Count: (long)U32(_bytes, entry + 4));
            }).ToArray();
        var result = new List<int>();
        foreach (var (start, length) in ranges)
        {
            if ((start + length) * 2 > _indexSize)
                throw new InvalidDataException("A mesh reads past the index buffer.");
            for (var i = start; i < start + length - length % 3; i++)
            {
                int vertex = U16(_bytes, (int)(_indexStart + i * 2));
                if (vertex >= vertices)
                    throw new InvalidDataException("A vertex index points outside its mesh.");
                result.Add(vertex);
            }
        }
        return [.. result];
    }

    /// <summary>
    /// <paramref name="target"/> with <paramref name="added"/> as new meshes after LOD 0's own. Everything it had stays as it was: its meshes,
    /// attributes, shapes and names keep their order, only their places in the file move. Refuses rather than writing more than the game takes.
    /// </summary>
    public static byte[] Append(byte[] target, IReadOnlyList<AddedMesh> added, int maxMaterials)
    {
        if (added.Count == 0 || added.Any(mesh => mesh.Parts.Count == 0))
            throw new ArgumentException("There is nothing to add.", nameof(added));
        var model = new BodyPartModel(target);
        var plan = new Plan(model, added, maxMaterials);
        var result = plan.Write();
        plan.Check(result);
        return result;
    }

    private int MeshAt(int mesh)
    {
        if (mesh < FirstMesh || mesh >= EndMesh)
            throw new ArgumentOutOfRangeException(nameof(mesh), "This is not a mesh of LOD 0.");
        return _meshTable + mesh * MeshSize;
    }

    private string[] Names(int table, int count)
    {
        var names = new string[count];
        for (var i = 0; i < count; i++)
        {
            var offset = U32(_bytes, table + i * 4);
            var end = offset < _stringSize ? Array.IndexOf(_bytes, (byte)0, StringBlock + (int)offset, _stringSize - (int)offset) : -1;
            if (end < 0)
                throw new InvalidDataException("A name points outside the model's string table.");
            names[i] = Encoding.UTF8.GetString(_bytes, StringBlock + (int)offset, end - StringBlock - (int)offset);
        }
        return names;
    }

    /// <summary> A mesh's bone table, as indices into <see cref="Bones"/>. </summary>
    private ushort[] BoneTable(int mesh)
    {
        int table = U16(_bytes, MeshAt(mesh) + 14);
        if (table >= _boneTableCount)
            throw new NotSupportedException("The part has no weights.");
        var header = _boneTables + table * 4;
        var start = header + U16(_bytes, header) * 4;
        var bones = new ushort[U16(_bytes, header + 2)];
        Require(start + bones.Length * 2 <= _shapeTable, "bone table");
        for (var i = 0; i < bones.Length; i++)
            if ((bones[i] = U16(_bytes, start + i * 2)) >= Bones.Count)
                throw new InvalidDataException("A bone table references a bone outside the bone list.");
        return bones;
    }

    /// <summary> One new mesh: its source's record, its vertices per stream, and each part's indices. </summary>
    private sealed class NewMesh
    {
        public required AddedMesh Added { get; init; }
        public required byte[] Declaration { get; init; }
        public required int Material { get; init; }
        /// <summary> The bone table, as indices into the target's bones. </summary>
        public required ushort[] Bones { get; init; }
        public required int VertexCount { get; init; }
        public required byte[][] Streams { get; init; }
        public required Vector3[] Positions { get; init; }
        public required List<(ushort[] Indices, uint Attributes, ushort[] Bones)> Parts { get; init; }
    }

    private sealed class Plan
    {
        private readonly BodyPartModel _model;
        private readonly List<string> _attributes, _materials, _bones;
        private readonly List<byte[]> _boneBoxes = [];
        private readonly List<NewMesh> _meshes = [];

        public Plan(BodyPartModel model, IReadOnlyList<AddedMesh> added, int maxMaterials)
        {
            _model = model;
            _attributes = [.. model.Attributes];
            _materials = [.. model.Materials];
            _bones = [.. model.Bones];
            if (model.FirstMesh == model.EndMesh)
                throw new NotSupportedException("The model has no meshes.");
            foreach (var mesh in added)
                _meshes.Add(Build(mesh));
            if (_materials.Count > maxMaterials)
                throw new InvalidOperationException($"The model already uses {model.Materials.Count} of {maxMaterials} materials, so these parts don't fit.");
            if (_attributes.Count > MaxAttributes)
                throw new InvalidOperationException($"The model already uses {model.Attributes.Count} of {MaxAttributes} attributes, so these parts can't get an on/off option.");
        }

        private NewMesh Build(AddedMesh added)
        {
            var source = added.Source;
            var bytes = source._bytes;
            var at = source.MeshAt(added.Mesh);
            var material = _materials.Index(source.Materials[U16(bytes, at + 8)]);
            // Blend indices point into the bone table, so a table with the same bones in the same order keeps them right.
            var table = source.BoneTable(added.Mesh);
            var bones = new ushort[table.Length];
            for (var i = 0; i < table.Length; i++)
            {
                var known = _bones.Count;
                bones[i] = checked((ushort)_bones.Index(source.Bones[table[i]]));
                if (_bones.Count > known)
                    _boneBoxes.Add(bytes.AsSpan(source._boxes + (GlobalBoxes + table[i]) * BoxSize, BoxSize).ToArray());
            }

            var declaration = bytes.AsSpan(FileHeaderSize + added.Mesh * DeclarationSize, DeclarationSize).ToArray();
            var elements = new List<VertexElement>();
            for (var e = 0; e < 17 && declaration[e * 8] != 0xFF; e++)
                elements.Add(new VertexElement(declaration[e * 8], declaration[e * 8 + 1], declaration[e * 8 + 2], declaration[e * 8 + 3]));
            if (elements.Count == 0 || elements.Any(element => element.Stream > 2))
                throw new InvalidDataException("A vertex element references an invalid stream.");
            var position = elements.Find(element => element.Usage == UsagePosition && element.Type is TypeSingle3 or TypeSingle4 or TypeHalf4)
                ?? throw new NotSupportedException("The part's positions can't be read.");
            var weights = elements.Find(element => element.Usage == UsageWeights);
            var indices = elements.Find(element => element.Usage == UsageIndices);

            // Each part keeps vertices of its own, as parts can move on their own.
            var vertices = new List<(int Vertex, Vector3 Move)>();
            var parts = new List<(ushort[], uint, ushort[])>();
            foreach (var part in added.Parts)
            {
                var triangles = source.Triangles(added.Mesh, part.Submeshes);
                if (triangles.Length == 0)
                    throw new InvalidDataException("The part has no triangles.");
                var place = new Dictionary<int, int>();
                foreach (var vertex in triangles.Distinct().Order())
                {
                    place[vertex] = vertices.Count;
                    vertices.Add((vertex, part.Moves?.GetValueOrDefault(vertex) ?? Vector3.Zero));
                }
                if (vertices.Count > ushort.MaxValue)
                    throw new InvalidOperationException("These parts have more vertices than one mesh can hold.");
                var used = new SortedSet<ushort>();
                if (indices is not null && weights is not null)
                    foreach (var vertex in place.Keys)
                        for (var i = 0; i < (indices.Type == TypeUShort4 ? 8 : 4); i++)
                            if (bytes[Element(vertex, weights) + i] > 0 && bytes[Element(vertex, indices) + i] is var bone && bone < bones.Length)
                                used.Add(bones[bone]);
                parts.Add(([.. triangles.Select(vertex => (ushort)place[vertex])],
                    part.Attribute is { } attribute ? 1u << Math.Min(_attributes.Index(attribute), 31) : 0, [.. used]));
            }

            var streams = new byte[elements.Max(element => element.Stream) + 1][];
            for (var s = 0; s < streams.Length; s++)
            {
                int stride = bytes[at + 32 + s];
                streams[s] = new byte[vertices.Count * stride];
                for (var v = 0; v < vertices.Count; v++)
                {
                    var from = StreamAt(s) + vertices[v].Vertex * (long)stride;
                    Require(from + stride <= source._vertexStart + (long)source._vertexSize, "vertex buffer");
                    bytes.AsSpan((int)from, stride).CopyTo(streams[s].AsSpan(v * stride));
                }
            }
            var positions = new Vector3[vertices.Count];
            for (var v = 0; v < vertices.Count; v++)
                positions[v] = Move(streams[position.Stream].AsSpan(v * bytes[at + 32 + position.Stream] + position.Offset), position.Type, vertices[v].Move);
            return new NewMesh
            {
                Added = added, Declaration = declaration, Material = material, Bones = bones, VertexCount = vertices.Count, Streams = streams,
                Positions = positions, Parts = parts,
            };

            long StreamAt(int stream) => source._vertexStart + (long)U32(bytes, at + 20 + stream * 4);
            int Element(int vertex, VertexElement element)
            {
                var place = StreamAt(element.Stream) + vertex * (long)bytes[at + 32 + element.Stream] + element.Offset;
                Require(place + 8 <= bytes.Length, "vertex buffer");
                return (int)place;
            }
        }

        /// <summary> Moves a stored position, leaving its bytes alone when it doesn't move, and returns it. </summary>
        private static Vector3 Move(Span<byte> at, byte type, Vector3 move)
        {
            var half = type == TypeHalf4;
            var value = half
                ? new Vector3((float)BinaryPrimitives.ReadHalfLittleEndian(at), (float)BinaryPrimitives.ReadHalfLittleEndian(at[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(at[4..]))
                : new Vector3(BinaryPrimitives.ReadSingleLittleEndian(at), BinaryPrimitives.ReadSingleLittleEndian(at[4..]), BinaryPrimitives.ReadSingleLittleEndian(at[8..]));
            if (move == Vector3.Zero)
                return value;
            value += move;
            for (var axis = 0; axis < 3; axis++)
                if (half)
                    BinaryPrimitives.WriteHalfLittleEndian(at[(axis * 2)..], (Half)value[axis]);
                else
                    BinaryPrimitives.WriteSingleLittleEndian(at[(axis * 4)..], value[axis]);
            return half ? new Vector3((float)(Half)value.X, (float)(Half)value.Y, (float)(Half)value.Z) : value;
        }

        public byte[] Write()
        {
            var bytes = _model._bytes;
            var insert = _model.EndMesh;

            // The new geometry: the vertices go after LOD 0's own, the indices after its own, each padded so what follows keeps its alignment.
            var vertexData = new MemoryStream();
            var indexData = new MemoryStream();
            Pad(vertexData, 4, _model._vertexSize);
            Pad(indexData, 16, _model._indexSize);
            var streamOffsets = new List<uint[]>();
            var startIndices = new List<uint>();
            foreach (var mesh in _meshes)
            {
                var offsets = new uint[3];
                for (var s = 0; s < mesh.Streams.Length; s++)
                {
                    offsets[s] = checked((uint)(_model._vertexSize + vertexData.Length));
                    vertexData.Write(mesh.Streams[s]);
                    Pad(vertexData, 4, _model._vertexSize);
                }
                streamOffsets.Add(offsets);
                startIndices.Add(checked((uint)((_model._indexSize + indexData.Length) / 2)));
                foreach (var (indices, _, _) in mesh.Parts)
                    foreach (var index in indices)
                        Write16(indexData, index);
                Pad(indexData, 16, _model._indexSize);
            }
            Pad(vertexData, 16, 0);
            Pad(indexData, 16, 0);
            if (_model._vertexSize + vertexData.Length > ModelGeometryReader.MaxVertexBufferBytes)
                throw new InvalidOperationException("The model would get more vertices than the game loads.");

            var output = new MemoryStream(bytes.Length + (int)vertexData.Length + (int)indexData.Length + 4096);
            void Copy(int from, int to) => output.Write(bytes, from, to - from);

            Copy(0, FileHeaderSize + insert * DeclarationSize);
            foreach (var mesh in _meshes)
                output.Write(mesh.Declaration);
            Copy(FileHeaderSize + insert * DeclarationSize, _model._stringHeader);
            var newNames = WriteStrings(output, out var nameAt);
            void CopyNames(int table, int count, IEnumerable<string> added)
            {
                for (var i = 0; i < count; i++)
                    Write32(output, nameAt(U32(bytes, table + i * 4)));
                foreach (var name in added)
                    Write32(output, newNames[name]);
            }

            var modelHeader = (int)output.Length;
            Copy(_model._modelHeader, _model._elementIds);
            for (var i = 0; i < _model._elementIdCount; i++)
            {
                var element = _model._elementIds + i * ElementIdSize;
                Copy(element, element + 4);
                Write32(output, nameAt(U32(bytes, element + 4)));
                Copy(element + 8, element + ElementIdSize);
            }
            var lodTable = (int)output.Length;
            Copy(_model._lodTable, _model._meshTable + insert * MeshSize);
            var submesh = _model._submeshCount;
            for (var m = 0; m < _meshes.Count; m++)
            {
                var mesh = _meshes[m];
                var record = mesh.Added.Source._bytes.AsSpan(mesh.Added.Source.MeshAt(mesh.Added.Mesh), MeshSize).ToArray();
                W16(record, 0, (ushort)mesh.VertexCount);
                W32(record, 4, (uint)mesh.Parts.Sum(part => part.Indices.Length));
                W16(record, 8, checked((ushort)mesh.Material));
                W16(record, 10, checked((ushort)submesh));
                W16(record, 12, checked((ushort)mesh.Parts.Count));
                W16(record, 14, checked((ushort)(_model._boneTableCount + m)));
                W32(record, 16, startIndices[m]);
                for (var s = 0; s < 3; s++)
                {
                    W32(record, 20 + s * 4, streamOffsets[m][s]);
                    if (s >= mesh.Streams.Length)
                        record[32 + s] = 0;
                }
                record[35] = (byte)mesh.Streams.Length;
                output.Write(record);
                submesh += mesh.Parts.Count;
            }
            Copy(_model._meshTable + insert * MeshSize, _model._attributeTable);
            CopyNames(_model._attributeTable, _model.Attributes.Count, _attributes.Skip(_model.Attributes.Count));
            Copy(_model._terrainShadowMeshes, _model._terrainShadowSubmeshes);
            var boneMapSize = (int)U32(bytes, _model._boneMap);
            var boneMapStart = boneMapSize / 2;
            for (var m = 0; m < _meshes.Count; m++)
            {
                var start = startIndices[m];
                foreach (var (indices, attributes, bones) in _meshes[m].Parts)
                {
                    Write32(output, start);
                    Write32(output, (uint)indices.Length);
                    Write32(output, attributes);
                    Write16(output, checked((ushort)boneMapStart));
                    Write16(output, (ushort)bones.Length);
                    start += (uint)indices.Length;
                    boneMapStart += bones.Length;
                }
            }
            Copy(_model._terrainShadowSubmeshes, _model._materialTable);
            CopyNames(_model._materialTable, _model.Materials.Count, _materials.Skip(_model.Materials.Count));
            CopyNames(_model._boneNameTable, _model.Bones.Count, _bones.Skip(_model.Bones.Count));
            var boneTableArray = WriteBoneTables(output, bytes);
            for (var i = 0; i < _model._shapeCount; i++)
            {
                var shape = _model._shapeTable + i * ShapeSize;
                Write32(output, nameAt(U32(bytes, shape)));
                Copy(shape + 4, shape + ShapeSize);
            }
            Copy(_model._shapeTable + _model._shapeCount * ShapeSize, _model._boneMap);
            Write32(output, (uint)(boneMapStart * 2));
            Copy(_model._boneMap + 4, _model._boneMap + 4 + boneMapSize);
            foreach (var bone in _meshes.SelectMany(mesh => mesh.Parts).SelectMany(part => part.Bones))
                Write16(output, bone);

            // The padding before the bounding boxes keeps them, and the geometry after them, on the 8 bytes they were on.
            var padding = (int)((_model._boxes - output.Length - 1) % 8 + 8) % 8;
            output.WriteByte((byte)padding);
            output.Write(new byte[padding]);
            var boxes = (int)output.Length;
            Copy(_model._boxes, _model._boxes + (GlobalBoxes + _model.Bones.Count) * BoxSize);
            foreach (var box in _boneBoxes)
                output.Write(box);
            Copy(_model._boxes + (GlobalBoxes + _model.Bones.Count) * BoxSize, _model._dataStart);
            var dataStart = (int)output.Length;

            var vertexEnd = (int)(_model._vertexStart + _model._vertexSize);
            var indexEnd = (int)(_model._indexStart + _model._indexSize);
            Copy(_model._dataStart, vertexEnd);
            vertexData.WriteTo(output);
            Copy(vertexEnd, indexEnd);
            indexData.WriteTo(output);
            Copy(indexEnd, bytes.Length);

            var result = output.ToArray();
            W32(result, 4, (uint)((_model._declarationCount + _meshes.Count) * DeclarationSize));
            W32(result, 8, (uint)(dataStart - FileHeaderSize - (_model._declarationCount + _meshes.Count) * DeclarationSize));
            W16(result, 12, checked((ushort)(_model._declarationCount + _meshes.Count)));
            W16(result, 14, checked((ushort)_materials.Count));
            W32(result, 40, (uint)(_model._vertexSize + vertexData.Length));
            W32(result, 52, (uint)(_model._indexSize + indexData.Length));
            W16(result, modelHeader + 4, checked((ushort)(_model._meshCount + _meshes.Count)));
            W16(result, modelHeader + 6, checked((ushort)_attributes.Count));
            W16(result, modelHeader + 8, checked((ushort)submesh));
            W16(result, modelHeader + 10, checked((ushort)_materials.Count));
            W16(result, modelHeader + 12, checked((ushort)_bones.Count));
            W16(result, modelHeader + 14, checked((ushort)(_model._boneTableCount + _meshes.Count)));
            W16(result, modelHeader + 44, checked((ushort)boneTableArray));
            MoveGeometry(result, lodTable, dataStart - _model._dataStart, (uint)vertexData.Length, (uint)indexData.Length);
            ShiftMeshes(result, lodTable, insert);
            W32(result, lodTable + 36, U32(result, lodTable + 36) + (uint)_meshes.Sum(mesh => mesh.Parts.Sum(part => part.Indices.Length / 3)));
            W32(result, lodTable + 44, U32(result, 40));
            W32(result, lodTable + 48, U32(result, 52));
            GrowBoxes(result, boxes);
            return result;
        }

        /// <summary>
        /// The string table with the new names after the last one of their kind: readers that go by the table's order (attributes, bones,
        /// materials) instead of the offsets keep working. <paramref name="nameAt"/> gives an old offset's new place.
        /// </summary>
        private Dictionary<string, uint> WriteStrings(MemoryStream output, out Func<uint, uint> nameAt)
        {
            var bytes = _model._bytes;
            var starts = new List<int>();
            for (int i = 0, at = 0; i < _model._stringCount; i++)
            {
                var end = at < _model._stringSize ? Array.IndexOf(bytes, (byte)0, _model.StringBlock + at, _model._stringSize - at) : -1;
                if (end < 0)
                    throw new InvalidDataException("A name in the model's string table is not terminated.");
                starts.Add(at);
                at = end - _model.StringBlock + 1;
            }
            starts.Add(starts.Count == 0 ? 0 : Array.IndexOf(bytes, (byte)0, _model.StringBlock + starts[^1]) - _model.StringBlock + 1);
            int Last(int table, int count, int none)
            {
                var last = none;
                for (var i = 0; i < count; i++)
                    last = Math.Max(last, starts.BinarySearch(0, starts.Count - 1, (int)U32(bytes, table + i * 4), null));
                return last;
            }
            var lastAttribute = Last(_model._attributeTable, _model.Attributes.Count, -1);
            var lastBone = Last(_model._boneNameTable, _model.Bones.Count, lastAttribute);
            var lastMaterial = Last(_model._materialTable, _model.Materials.Count, lastBone);

            var block = new MemoryStream();
            var added = new Dictionary<string, uint>(StringComparer.Ordinal);
            var moved = new Dictionary<uint, uint>();
            void Add(IEnumerable<string> names)
            {
                foreach (var name in names)
                {
                    added[name] = (uint)block.Length;
                    block.Write(Encoding.UTF8.GetBytes(name));
                    block.WriteByte(0);
                }
            }
            for (var s = -1; s < starts.Count - 1; s++)
            {
                if (s >= 0)
                {
                    moved[(uint)starts[s]] = (uint)block.Length;
                    block.Write(bytes, _model.StringBlock + starts[s], starts[s + 1] - starts[s]);
                }
                if (s == lastAttribute)
                    Add(_attributes.Skip(_model.Attributes.Count));
                if (s == lastBone)
                    Add(_bones.Skip(_model.Bones.Count));
                if (s == lastMaterial)
                    Add(_materials.Skip(_model.Materials.Count));
            }
            // The tables after the names stay on the 4 bytes they were on.
            Pad(block, 4, 4 - _model._stringSize % 4);
            Write16(output, checked((ushort)(_model._stringCount + added.Count)));
            output.Write(bytes, _model._stringHeader + 2, 2);
            Write32(output, (uint)block.Length);
            block.WriteTo(output);
            nameAt = offset => moved.TryGetValue(offset, out var place)
                ? place
                : throw new InvalidDataException("The model's string table is missing a name, so its names can't be rewritten.");
            return added;
        }

        /// <summary> The bone tables with one more per new mesh; returns the array count. Their arrays follow all the headers, so each old one moves. </summary>
        private int WriteBoneTables(MemoryStream output, byte[] bytes)
        {
            int count = _model._boneTableCount, all = count + _meshes.Count;
            for (var t = 0; t < count; t++)
            {
                var header = _model._boneTables + t * 4;
                int offset = U16(bytes, header), length = U16(bytes, header + 2);
                Write16(output, checked((ushort)(length == 0 ? offset : offset + _meshes.Count)));
                Write16(output, (ushort)length);
            }
            var array = _model._boneTableArrayCount + _model._boneTableArrayCount % 2;
            var arrays = new List<ushort>();
            for (var m = 0; m < _meshes.Count; m++)
            {
                Write16(output, checked((ushort)(all - (count + m) + (array + arrays.Count) / 2)));
                Write16(output, checked((ushort)_meshes[m].Bones.Length));
                arrays.AddRange(_meshes[m].Bones);
                if (arrays.Count % 2 != 0)
                    arrays.Add(0);
            }
            output.Write(bytes, _model._boneTables + count * 4, _model._boneTableArrayCount * 2);
            if (_model._boneTableArrayCount % 2 != 0)
                Write16(output, 0);
            foreach (var bone in arrays)
                Write16(output, bone);
            return array + arrays.Count;
        }

        /// <summary>
        /// Points the header and the LODs at their geometry again. A LOD's own offsets can be a few bytes off the header's, which are the ones
        /// that count, so they move as far as the header's do. 0 means none and stays.
        /// </summary>
        private void MoveGeometry(byte[] result, int lodTable, int shift, uint vertices, uint indices)
        {
            uint vertexEnd = _model._vertexStart + _model._vertexSize, indexEnd = _model._indexStart + _model._indexSize;
            uint By(uint value, bool firstVertices = false)
                => (uint)shift + (!firstVertices && value >= vertexEnd ? vertices : 0) + (value >= indexEnd ? indices : 0);
            for (var lod = 0; lod < 3; lod++)
            {
                var at = lodTable + lod * LodSize;
                Move(16 + lod * 4, at + 52, lod == 0);
                Move(28 + lod * 4, at + 56, false);
                if (U32(result, at + 32) is > 0 and var edge)
                    W32(result, at + 32, edge + By(edge));
            }

            void Move(int header, int own, bool firstVertices)
            {
                uint value = U32(result, header), ownValue = U32(result, own);
                if (ownValue != 0)
                    W32(result, own, ownValue + By(value != 0 ? value : ownValue, firstVertices));
                if (value != 0)
                    W32(result, header, value + By(value, firstVertices));
            }
        }

        /// <summary> The LODs' mesh ranges: LOD 0 has the new meshes at its end, and every range after them starts that much later. </summary>
        private void ShiftMeshes(byte[] result, int lodTable, int insert)
        {
            void Shift(int at)
            {
                if (U16(result, at) >= insert)
                    W16(result, at, checked((ushort)(U16(result, at) + _meshes.Count)));
            }
            for (var lod = 0; lod < 3; lod++)
                foreach (var range in new[] { 0, 12, 16, 24 })
                    Shift(lodTable + lod * LodSize + range);
            W16(result, lodTable + 2, checked((ushort)(U16(result, lodTable + 2) + _meshes.Count)));
            if (_model.HasExtraLods)
                for (var lod = 0; lod < 3; lod++)
                    foreach (var range in new[] { 0, 4, 8, 12 })
                        Shift(lodTable + 3 * LodSize + lod * ExtraLodSize + range);
        }

        /// <summary> Lets the model's two overall boxes reach the new vertices. </summary>
        private void GrowBoxes(byte[] result, int boxes)
        {
            for (var box = boxes; box < boxes + 2 * BoxSize; box += BoxSize)
                foreach (var position in _meshes.SelectMany(mesh => mesh.Positions))
                    for (var axis = 0; axis < 3; axis++)
                    {
                        var min = result.AsSpan(box + axis * 4);
                        var max = result.AsSpan(box + 16 + axis * 4);
                        if (position[axis] < BinaryPrimitives.ReadSingleLittleEndian(min))
                            BinaryPrimitives.WriteSingleLittleEndian(min, position[axis]);
                        if (position[axis] > BinaryPrimitives.ReadSingleLittleEndian(max))
                            BinaryPrimitives.WriteSingleLittleEndian(max, position[axis]);
                    }
        }

        /// <summary> Reads the written model again: the meshes it had must be the same, and the new ones the parts they were made from. </summary>
        public void Check(byte[] result)
        {
            _ = new BodyPartModel(result);
            var before = SkinModel.Read(_model._bytes);
            var after = SkinModel.Read(result);
            var same = after.Meshes.Count == before.Meshes.Count + _meshes.Count &&
                       after.Attributes.Take(before.Attributes.Count).SequenceEqual(before.Attributes) && after.Shapes.SequenceEqual(before.Shapes) &&
                       before.Meshes.Zip(after.Meshes).All(pair => Same(pair.First, pair.Second)) &&
                       _meshes.Zip(after.Meshes.Skip(before.Meshes.Count)).All(pair =>
                           pair.Second.Material == pair.First.Added.Source.Materials[U16(pair.First.Added.Source._bytes, pair.First.Added.Source.MeshAt(pair.First.Added.Mesh) + 8)] &&
                           pair.Second.Positions.AsSpan().SequenceEqual(pair.First.Positions) &&
                           pair.Second.Bones.SequenceEqual(pair.First.Added.Source.BoneTable(pair.First.Added.Mesh).Select(bone => pair.First.Added.Source.Bones[bone])) &&
                           pair.Second.Triangles.SequenceEqual(pair.First.Parts.SelectMany(part => part.Indices).Select(index => (int)index)));
            if (!same)
                throw new InvalidDataException("Adding the parts would have changed other parts of the model, so it was left alone.");
        }

        private static bool Same(SkinMesh first, SkinMesh second)
            => first.Material == second.Material && first.Positions.AsSpan().SequenceEqual(second.Positions) && first.Uv1.AsSpan().SequenceEqual(second.Uv1) &&
               first.Triangles.AsSpan().SequenceEqual(second.Triangles) && first.BlendIndices.AsSpan().SequenceEqual(second.BlendIndices) &&
               first.BlendWeights.AsSpan().SequenceEqual(second.BlendWeights) && first.Bones.SequenceEqual(second.Bones);

        /// <summary> Pads <paramref name="stream"/> until its length after <paramref name="before"/> bytes is a multiple of <paramref name="alignment"/>. </summary>
        private static void Pad(MemoryStream stream, int alignment, long before)
        {
            while ((before + stream.Length) % alignment != 0)
                stream.WriteByte(0);
        }

        private static void Write16(MemoryStream stream, ushort value)
        {
            stream.WriteByte((byte)value);
            stream.WriteByte((byte)(value >> 8));
        }

        private static void Write32(MemoryStream stream, uint value)
        {
            Write16(stream, (ushort)value);
            Write16(stream, (ushort)(value >> 16));
        }
    }

    private static ushort U16(byte[] bytes, int at)
    {
        Require(at >= 0 && at + 2L <= bytes.Length, "model data");
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at, 2));
    }

    private static uint U32(byte[] bytes, int at)
    {
        Require(at >= 0 && at + 4L <= bytes.Length, "model data");
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
    }

    private static void W16(byte[] bytes, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at, 2), value);
    private static void W32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at, 4), value);

    private static void Require(bool condition, string what)
    {
        if (!condition)
            throw new InvalidDataException($"The model's {what} is outside the file.");
    }
}

file static class NameList
{
    /// <summary> The name's place in the list, added at its end when the list lacks it. </summary>
    public static int Index(this List<string> names, string name)
    {
        var index = names.IndexOf(name);
        if (index >= 0)
            return index;
        names.Add(name);
        return names.Count - 1;
    }
}
