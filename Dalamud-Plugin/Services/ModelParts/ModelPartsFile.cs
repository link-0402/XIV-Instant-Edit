using System.Buffers.Binary;
using System.Text;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.ModelParts;

/// <summary> A part of a model: one submesh of its LOD 0. </summary>
/// <param name="Mesh">The mesh's place in LOD 0.</param>
/// <param name="Number">The submesh's place in its mesh.</param>
/// <param name="Corners">Its triangles, three of the mesh's vertices each.</param>
internal sealed record ModelPart(int Mesh, int Number, string Material, IReadOnlyList<string> Attributes, int[] Corners)
{
    public int Triangles => Corners.Length / 3;
}

/// <summary> A part as it is written: a submesh, or some of its triangles, with the attributes that switch it. </summary>
/// <param name="Triangles">The triangles' places in the submesh, in order; null for all of them.</param>
internal sealed record ModelPartWrite(int Mesh, int Number, IReadOnlyList<int>? Triangles, IReadOnlyList<string> Attributes);

/// <summary>
/// A Dawntrail model read for its parts, and written again with parts retagged, split or left out. Vertices keep their own bytes, so
/// what stays looks and moves as before. The written model has LOD 0 only, as Blender exports do: the lower ones would bring removed
/// parts back at a distance.
/// </summary>
internal sealed class ModelPartsFile
{
    private const int FileHeaderSize = 68, DeclarationSize = 17 * 8, StringHeaderSize = 8, ModelHeaderSize = 56, ElementIdSize = 32, LodSize = 60,
        ExtraLodSize = 40, MeshSize = 36, SubmeshSize = 16, ShapeSize = 16, ShapeMeshSize = 12, BoxSize = 32, GlobalBoxes = 4;
    /// <summary> A submesh's attributes are bits of 32. </summary>
    public const int MaxAttributes = 32;
    private const string OnlyBlender = "This model has parts only Blender can edit.";

    private readonly byte[] _bytes;
    private readonly int _dataStart, _stringBlock, _stringSize, _modelHeader, _elementIds, _elementIdCount, _lods, _extraLods, _meshes, _firstMesh, _meshCount;
    private readonly int _submeshes, _boneTables, _shapes, _boneMap, _padding, _boxes;
    private readonly uint _vertexStart, _vertexSize, _indexStart;
    private readonly string[] _attributes, _materials, _bones, _shapeNames;
    private readonly Dictionary<int, ModelMeshPart> _geometry;

    /// <summary> The geometry of LOD 0, with shapes and skin weights. </summary>
    public ModelMesh Mesh { get; }

    /// <summary> Every submesh of LOD 0, the ones without triangles too, in the model's order. </summary>
    public IReadOnlyList<ModelPart> Parts { get; }

    public IReadOnlyList<string> Attributes => _attributes;

    /// <exception cref="NotSupportedException">The model can't be edited here; the message is for the user.</exception>
    public ModelPartsFile(byte[] bytes)
    {
        _bytes = bytes;
        Require(bytes.Length >= FileHeaderSize);
        if (U32(bytes, 0) != ModelInfo.V6)
            throw new NotSupportedException("This model uses the old format.");
        if (bytes[66] != 0)
            throw new NotSupportedException(OnlyBlender);
        int declarations = U16(bytes, 12);
        var stringHeader = FileHeaderSize + declarations * DeclarationSize;
        var dataStart = FileHeaderSize + (long)U32(bytes, 4) + U32(bytes, 8);
        Require(U32(bytes, 4) == declarations * DeclarationSize && dataStart <= bytes.Length && stringHeader + StringHeaderSize <= dataStart);
        _dataStart = (int)dataStart;
        (_vertexStart, _indexStart, _vertexSize) = (U32(bytes, 16), U32(bytes, 28), U32(bytes, 40));
        _stringBlock = stringHeader + StringHeaderSize;
        var stringSize = U32(bytes, stringHeader + 4);
        Require(_stringBlock + (long)stringSize + ModelHeaderSize <= dataStart);
        _stringSize = (int)stringSize;
        _modelHeader = _stringBlock + _stringSize;

        var cursor = _modelHeader + ModelHeaderSize;
        int Table(long count, int size)
        {
            var at = cursor;
            Require(at + count * size <= _dataStart);
            cursor += (int)(count * size);
            return at;
        }
        int Count(int at) => U16(bytes, _modelHeader + at);
        if (bytes[_modelHeader + 43] > 0 || U32(bytes, _modelHeader + 48) > 0)
            throw new NotSupportedException("Face models can't be edited here.");
        if (declarations != Count(4) || bytes[_modelHeader + 26] > 0 || Count(38) > 0)
            throw new NotSupportedException(OnlyBlender);
        _elementIds = Table(_elementIdCount = Count(24), ElementIdSize);
        _lods = Table(3, LodSize);
        _extraLods = Table(HasExtraLods ? 3 : 0, ExtraLodSize);
        _meshes = Table(Count(4), MeshSize);
        var attributes = Table(Count(6), 4);
        _submeshes = Table(Count(8), SubmeshSize);
        var materials = Table(Count(10), 4);
        var bones = Table(Count(12), 4);
        _boneTables = Table(Count(14) * 2L + Count(44), 2);
        _shapes = Table(Count(16), ShapeSize);
        _ = Table(Count(18), ShapeMeshSize);
        _ = Table(Count(20), 4);
        _boneMap = Table(1, 4);
        _ = Table(U32(bytes, _boneMap), 1);
        _padding = Table(1, 1);
        _ = Table(bytes[_padding], 1);
        _boxes = Table(GlobalBoxes + Count(12), BoxSize);

        _attributes = Names(attributes, Count(6), 4);
        _materials = Names(materials, Count(10), 4);
        _bones = Names(bones, Count(12), 4);
        _shapeNames = Names(_shapes, Count(16), ShapeSize);
        (_firstMesh, _meshCount) = (U16(bytes, _lods), U16(bytes, _lods + 2));
        Require(_firstMesh + _meshCount <= Count(4));
        // Water, shadow, terrain shadow and fog meshes, and the extra LODs' light shafts, glass, dye and crest meshes: none on gear so far.
        if (new[] { 14, 18, 22, 26 }.Any(at => U16(bytes, _lods + at) > 0) ||
            HasExtraLods && new[] { 2, 6, 10, 14 }.Any(at => U16(bytes, _extraLods + at) > 0))
            throw new NotSupportedException(OnlyBlender);

        Mesh = ModelMeshReader.Read(bytes, shapes: true, skin: true);
        _geometry = Mesh.Meshes.ToDictionary(mesh => mesh.MeshIndex - _firstMesh);
        var parts = new List<ModelPart>();
        for (var mesh = 0; mesh < _meshCount; mesh++)
        {
            var at = MeshAt(mesh);
            int first = U16(bytes, at + 10), count = U16(bytes, at + 12);
            if (count == 0 && U32(bytes, at + 4) > 0)
                throw new NotSupportedException(OnlyBlender);
            Require(first + count <= Count(8) && U16(bytes, at + 8) < _materials.Length);
            for (var number = 0; number < count; number++)
            {
                var corners = _geometry.GetValueOrDefault(mesh)?.Submeshes.FirstOrDefault(submesh => submesh.SubmeshIndex == first + number)?.Indices ?? [];
                parts.Add(new ModelPart(mesh, number, _materials[U16(bytes, at + 8)], Named(U32(bytes, SubmeshAt(mesh, number) + 8)), corners));
            }
        }
        Parts = parts;
    }

    private bool HasExtraLods => (_bytes[_modelHeader + 27] & 0x10) != 0;

    /// <summary> Whether an attribute switches parts. The others (a heels offset, a skin suffix) say something about the model and stay without a part. </summary>
    public static bool Switches(string attribute) => attribute.StartsWith("atr", StringComparison.Ordinal);

    public ModelMeshPart Geometry(int mesh) => _geometry[mesh];

    private int MeshAt(int mesh) => _meshes + (_firstMesh + mesh) * MeshSize;
    private int SubmeshAt(int mesh, int number) => _submeshes + (U16(_bytes, MeshAt(mesh) + 10) + number) * SubmeshSize;
    private string[] Named(uint mask) => [.. _attributes.Where((_, bit) => bit < MaxAttributes && (mask & (1u << bit)) != 0)];

    private string[] Names(int table, int count, int step) => [.. Enumerable.Range(0, count).Select(i => NameAt(U32(_bytes, table + i * step)))];

    private string NameAt(uint offset)
    {
        var end = offset < _stringSize ? Array.IndexOf(_bytes, (byte)0, _stringBlock + (int)offset, _stringSize - (int)offset) : -1;
        Require(end >= 0);
        return Encoding.UTF8.GetString(_bytes, _stringBlock + (int)offset, end - _stringBlock - (int)offset);
    }

    /// <summary> A mesh as it is written. </summary>
    /// <param name="Indices">The new index list, in the source mesh's vertices.</param>
    /// <param name="From">Where each index was in the source mesh.</param>
    /// <param name="Vertices">The source vertices that stay, in order.</param>
    /// <param name="Shapes">Per shape, the new indices it changes and the source vertices it draws there.</param>
    private sealed record NewMesh(int Source, IReadOnlyList<(ModelPartWrite Part, int Count)> Parts, List<int> Indices, List<int> From, int[] Vertices,
        Dictionary<int, List<(int Index, int Vertex)>> Shapes);

    /// <summary>
    /// The model with these parts and nothing else. Meshes and materials no part uses go, and so do the attributes only removed parts had.
    /// </summary>
    /// <param name="parts">The parts of a mesh in the order they are written.</param>
    public byte[] Write(IReadOnlyList<ModelPartWrite> parts)
    {
        var meshes = parts.GroupBy(part => part.Mesh).OrderBy(group => group.Key).Select(group => Plan(group.Key, [.. group])).Where(mesh => mesh.Indices.Count > 0).ToList();
        if (meshes.Count == 0)
            throw new InvalidOperationException("A model needs at least one part.");
        var used = meshes.SelectMany(mesh => mesh.Parts).SelectMany(part => part.Part.Attributes).ToHashSet(StringComparer.Ordinal);
        var attributes = _attributes.Where(name => !Switches(name) || used.Contains(name)).Concat(used.Order(StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        if (attributes.Count > MaxAttributes)
            throw new InvalidOperationException($"A model can't have more than {MaxAttributes} attributes.");
        var materials = Enumerable.Range(0, _materials.Length).Where(m => meshes.Any(mesh => U16(_bytes, MeshAt(mesh.Source) + 8) == m)).ToList();

        MemoryStream vertexData = new(), indexData = new();
        var places = new List<(uint[] Streams, uint Start)>();
        foreach (var mesh in meshes)
            places.Add((WriteVertices(vertexData, mesh), WriteIndices(indexData, mesh)));
        Pad(vertexData, 16);

        var output = new MemoryStream(_bytes.Length);
        void Copy(int from, int size) => output.Write(_bytes, from, size);
        Copy(0, FileHeaderSize);
        foreach (var mesh in meshes)
            Copy(FileHeaderSize + (_firstMesh + mesh.Source) * DeclarationSize, DeclarationSize);
        var names = WriteStrings(output, attributes, materials);
        var modelHeader = (int)output.Length;
        Copy(_modelHeader, ModelHeaderSize);
        for (var i = 0; i < _elementIdCount; i++)
        {
            var element = _elementIds + i * ElementIdSize;
            Copy(element, 4);
            Write32(output, names[NameAt(U32(_bytes, element + 4))]);
            Copy(element + 8, ElementIdSize - 8);
        }
        var lods = (int)output.Length;
        Copy(_lods, LodSize);
        output.Write(new byte[2 * LodSize]);
        if (HasExtraLods)
            output.Write(new byte[3 * ExtraLodSize]);
        var submesh = 0;
        for (var m = 0; m < meshes.Count; m++)
        {
            var record = _bytes.AsSpan(MeshAt(meshes[m].Source), MeshSize).ToArray();
            W16(record, 0, meshes[m].Vertices.Length);
            W32(record, 4, (uint)meshes[m].Indices.Count);
            W16(record, 8, materials.IndexOf(U16(record, 8)));
            W16(record, 10, submesh);
            W16(record, 12, meshes[m].Parts.Count);
            W32(record, 16, places[m].Start);
            for (var s = 0; s < 3; s++)
                W32(record, 20 + s * 4, places[m].Streams[s]);
            output.Write(record);
            submesh += meshes[m].Parts.Count;
        }
        foreach (var name in attributes)
            Write32(output, names[name]);
        for (var m = 0; m < meshes.Count; m++)
        {
            var start = places[m].Start;
            foreach (var (part, count) in meshes[m].Parts)
            {
                Write32(output, start);
                Write32(output, (uint)count);
                Write32(output, part.Attributes.Aggregate(0u, (mask, name) => mask | 1u << attributes.IndexOf(name)));
                // The bones that move the part; the pieces of a split one list all of its.
                Copy(SubmeshAt(part.Mesh, part.Number) + 12, 4);
                start += (uint)count;
            }
        }
        foreach (var material in materials)
            Write32(output, names[_materials[material]]);
        foreach (var bone in _bones)
            Write32(output, names[bone]);
        Copy(_boneTables, _shapes - _boneTables);
        var (shapeMeshes, shapeValues) = WriteShapes(output, names, meshes, places);
        Copy(_boneMap, _padding - _boneMap);
        // The padding keeps the bounding boxes, and the geometry after them, on the 8 bytes they were on.
        var padding = (int)(((_boxes - output.Length - 1) % 8 + 8) % 8);
        output.WriteByte((byte)padding);
        output.Write(new byte[padding]);
        Copy(_boxes, _dataStart - _boxes);
        var dataStart = (int)output.Length;
        vertexData.WriteTo(output);
        indexData.WriteTo(output);

        var result = output.ToArray();
        W32(result, 4, (uint)(meshes.Count * DeclarationSize));
        W32(result, 8, (uint)(dataStart - FileHeaderSize - meshes.Count * DeclarationSize));
        W16(result, 12, meshes.Count);
        W16(result, 14, materials.Count);
        result.AsSpan(16, 48).Clear();
        result[64] = 1;
        W16(result, modelHeader + 4, meshes.Count);
        W16(result, modelHeader + 6, attributes.Count);
        W16(result, modelHeader + 8, submesh);
        W16(result, modelHeader + 10, materials.Count);
        W16(result, modelHeader + 18, shapeMeshes);
        W16(result, modelHeader + 20, shapeValues);
        result[modelHeader + 22] = 1;
        uint vertices = (uint)dataStart, vertexSize = (uint)vertexData.Length, indices = vertices + vertexSize, indexSize = (uint)indexData.Length;
        foreach (var (at, value) in new[] { (16, vertices), (28, indices), (40, vertexSize), (52, indexSize) })
            W32(result, at, value);
        // LOD 0 is the last one, so it has no distance at which it ends. The other mesh ranges are empty and start after its meshes.
        W16(result, lods, 0);
        W16(result, lods + 2, meshes.Count);
        W32(result, lods + 4, 0);
        W32(result, lods + 8, 0);
        foreach (var range in new[] { 12, 16, 24 })
            W16(result, lods + range, meshes.Count);
        foreach (var (at, value) in new[] { (28, 0u), (32, indices), (36, (uint)meshes.Sum(mesh => mesh.Indices.Count / 3)), (44, vertexSize), (48, indexSize), (52, vertices), (56, indices) })
            W32(result, lods + at, value);
        Check(result, meshes);
        return result;
    }

    private NewMesh Plan(int mesh, IReadOnlyList<ModelPartWrite> parts)
    {
        var at = MeshAt(mesh);
        List<int> indices = [], from = [];
        var written = new List<(ModelPartWrite, int)>();
        foreach (var part in parts)
        {
            var corners = Parts.First(other => other.Mesh == mesh && other.Number == part.Number).Corners;
            var start = (int)(U32(_bytes, SubmeshAt(mesh, part.Number)) - U32(_bytes, at + 16));
            foreach (var triangle in part.Triangles ?? Enumerable.Range(0, corners.Length / 3))
                for (var corner = triangle * 3; corner < triangle * 3 + 3; corner++)
                {
                    indices.Add(corners[corner]);
                    from.Add(start + corner);
                }
            written.Add((part, (part.Triangles?.Count ?? corners.Length / 3) * 3));
        }

        var shapes = new Dictionary<int, List<(int Index, int Vertex)>>();
        for (var shape = 0; shape < Mesh.Shapes.Count; shape++)
        {
            var changes = new Dictionary<int, int>();
            foreach (var change in Mesh.Shapes[shape].Meshes.Where(change => change.MeshIndex == _firstMesh + mesh))
                for (var i = 0; i < change.Indices.Length; i++)
                    changes[change.Indices[i]] = change.Vertices[i];
            if (changes.Count == 0)
                continue;
            var kept = Enumerable.Range(0, from.Count).Where(i => changes.ContainsKey(from[i])).Select(i => (Index: i, Vertex: changes[from[i]])).ToList();
            if (kept.Count == 0)
                continue;
            // Shape values count indices in 16 bits.
            if (kept[^1].Index > ushort.MaxValue)
                throw new InvalidOperationException("This mesh is too large to split here.");
            shapes[shape] = kept;
        }

        // A mesh that keeps every triangle keeps every vertex too; otherwise the vertices only removed parts used go.
        var all = Parts.Where(part => part.Mesh == mesh).Sum(part => part.Corners.Length);
        int[] vertices = indices.Count == all
            ? [.. Enumerable.Range(0, U16(_bytes, at))]
            : [.. indices.Concat(shapes.Values.SelectMany(values => values.Select(value => value.Vertex))).Distinct().Order()];
        return new NewMesh(mesh, written, indices, from, vertices, shapes);
    }

    private uint[] WriteVertices(MemoryStream data, NewMesh mesh)
    {
        var at = MeshAt(mesh.Source);
        var offsets = new uint[3];
        for (var stream = 0; stream < Math.Min((int)_bytes[at + 35], 3); stream++)
        {
            offsets[stream] = (uint)data.Length;
            int stride = _bytes[at + 32 + stream];
            var from = _vertexStart + (long)U32(_bytes, at + 20 + stream * 4);
            Require(from + mesh.Vertices[^1] * (long)stride + stride <= _vertexStart + (long)_vertexSize);
            foreach (var vertex in mesh.Vertices)
                data.Write(_bytes, (int)from + vertex * stride, stride);
            Pad(data, 4);
        }
        return offsets;
    }

    private static uint WriteIndices(MemoryStream data, NewMesh mesh)
    {
        var start = (uint)(data.Length / 2);
        var place = Places(mesh);
        foreach (var vertex in mesh.Indices)
            Write16(data, place[vertex]);
        Pad(data, 16);
        return start;
    }

    private static Dictionary<int, int> Places(NewMesh mesh) => mesh.Vertices.Select((vertex, place) => (vertex, place)).ToDictionary(pair => pair.vertex, pair => pair.place);

    /// <summary> The string table in the order readers expect: attributes, bones, materials, shapes. </summary>
    private Dictionary<string, uint> WriteStrings(MemoryStream output, IReadOnlyList<string> attributes, IReadOnlyList<int> materials)
    {
        var names = new Dictionary<string, uint>(StringComparer.Ordinal);
        var block = new MemoryStream();
        foreach (var name in attributes.Concat(_bones).Concat(materials.Select(material => _materials[material])).Concat(_shapeNames)
                     .Concat(Enumerable.Range(0, _elementIdCount).Select(i => NameAt(U32(_bytes, _elementIds + i * ElementIdSize + 4)))))
            if (names.TryAdd(name, (uint)block.Length))
                block.Write(Encoding.UTF8.GetBytes(name + "\0"));
        Pad(block, 4);
        Write16(output, names.Count);
        output.Write(_bytes, _stringBlock - StringHeaderSize + 2, 2);
        Write32(output, (uint)block.Length);
        block.WriteTo(output);
        return names;
    }

    /// <summary> The shapes, all of them, with what is left of their LOD 0 meshes. </summary>
    private (int Meshes, int Values) WriteShapes(MemoryStream output, Dictionary<string, uint> names, List<NewMesh> meshes, List<(uint[] Streams, uint Start)> places)
    {
        MemoryStream records = new(), values = new();
        for (var shape = 0; shape < _shapeNames.Length; shape++)
        {
            var first = (int)records.Length / ShapeMeshSize;
            for (var m = 0; m < meshes.Count; m++)
            {
                if (!meshes[m].Shapes.TryGetValue(shape, out var kept))
                    continue;
                Write32(records, places[m].Start);
                Write32(records, (uint)kept.Count);
                Write32(records, (uint)(values.Length / 4));
                var place = Places(meshes[m]);
                foreach (var (index, vertex) in kept)
                {
                    Write16(values, index);
                    Write16(values, place[vertex]);
                }
            }
            Write32(output, names[_shapeNames[shape]]);
            foreach (var value in new[] { first, 0, 0, (int)records.Length / ShapeMeshSize - first, 0, 0 })
                Write16(output, value);
        }
        records.WriteTo(output);
        values.WriteTo(output);
        return ((int)records.Length / ShapeMeshSize, (int)values.Length / 4);
    }

    /// <summary> Reads the written model again: every part must draw the same corners as before, with its attributes and shapes. </summary>
    private void Check(byte[] result, IReadOnlyList<NewMesh> meshes)
    {
        var after = new ModelPartsFile(result);
        var same = after._meshCount == meshes.Count && after._shapeNames.SequenceEqual(_shapeNames);
        for (var m = 0; same && m < meshes.Count; m++)
        {
            var mesh = meshes[m];
            var written = after.Parts.Where(part => part.Mesh == m).ToList();
            same = written.Count == mesh.Parts.Count &&
                   written.Zip(mesh.Parts).All(pair => pair.First.Triangles * 3 == pair.Second.Count && pair.First.Attributes.ToHashSet().SetEquals(pair.Second.Part.Attributes)) &&
                   written.All(part => part.Material == _materials[U16(_bytes, MeshAt(mesh.Source) + 8)]) &&
                   Same(_geometry[mesh.Source], mesh.Indices, after._geometry[m], [.. written.SelectMany(part => part.Corners)]);
            for (var shape = 0; same && shape < _shapeNames.Length; shape++)
            {
                var kept = mesh.Shapes.GetValueOrDefault(shape) ?? [];
                var changes = after.Mesh.Shapes[shape].Meshes.Where(change => change.MeshIndex == m).ToList();
                same = changes.SelectMany(change => change.Indices).SequenceEqual(kept.Select(value => value.Index)) &&
                       Same(_geometry[mesh.Source], [.. kept.Select(value => value.Vertex)], after._geometry[m], [.. changes.SelectMany(change => change.Vertices)]);
            }
        }
        if (!same)
            throw new InvalidDataException("Saving would have changed other parts of the model, so it was left alone.");
    }

    private static bool Same(ModelMeshPart first, IReadOnlyList<int> firstCorners, ModelMeshPart second, IReadOnlyList<int> secondCorners)
    {
        if (firstCorners.Count != secondCorners.Count || first.Skin?.Influences != second.Skin?.Influences)
            return false;
        for (var i = 0; i < firstCorners.Count; i++)
        {
            int a = firstCorners[i], b = secondCorners[i];
            if (first.Positions[a] != second.Positions[b] || first.Normals[a] != second.Normals[b] || first.Uvs[a] != second.Uvs[b])
                return false;
            if (first.Skin is { } skin && second.Skin is { Influences: var n } other &&
                !(skin.Bones.AsSpan(a * n, n).SequenceEqual(other.Bones.AsSpan(b * n, n)) && skin.Weights.AsSpan(a * n, n).SequenceEqual(other.Weights.AsSpan(b * n, n))))
                return false;
        }
        return true;
    }

    private static void Pad(MemoryStream stream, int alignment)
    {
        while (stream.Length % alignment != 0)
            stream.WriteByte(0);
    }

    private static void Write16(MemoryStream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, Short(value));
        stream.Write(bytes);
    }

    private static void Write32(MemoryStream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static ushort Short(int value) => value is >= 0 and <= ushort.MaxValue ? (ushort)value : throw new InvalidOperationException("The model would get too large.");
    private static ushort U16(byte[] bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at, 2));
    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
    private static void W16(byte[] bytes, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at, 2), Short(value));
    private static void W32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at, 4), value);

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidDataException("The model file is damaged.");
    }
}
