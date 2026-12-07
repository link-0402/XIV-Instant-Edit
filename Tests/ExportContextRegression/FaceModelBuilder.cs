using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InstantEdit.Services.NeckSeam;

internal readonly record struct FaceVertex(Vector3 Position, Vector2 Uv1, Vector2 Uv2, bool RightHanded);

internal sealed record FaceMeshSpec(string Material, IReadOnlyList<FaceVertex> Vertices, IReadOnlyList<int> Indices,
    IReadOnlyList<(ushort At, ushort Vertex)> Shape);

internal sealed record FaceLodSpec(IReadOnlyList<FaceMeshSpec> Meshes);

internal sealed record FaceModelSpec(IReadOnlyList<FaceLodSpec> Lods, bool FaceData);

/// <summary>
/// A synthetic V6 face model: several LODs of meshes laid out like game models (two vertex streams,
/// one vertex declaration per mesh, LOD-relative stream offsets and start indices), one bone, one
/// submesh per mesh, one shape key holding every mesh's shape values and, when asked, the face data
/// table. Same header, LOD and padding layout as <c>BodySeamScenarios.Model</c>.
/// </summary>
internal static class FaceModelBuilder
{
    private const int Stride0 = 20, Stride1 = 36;

    public static byte[] Build(FaceModelSpec spec)
    {
        var meshes = spec.Lods.SelectMany((lod, l) => lod.Meshes.Select(mesh => (Lod: l, Mesh: mesh))).ToList();
        var materials = new List<string>();
        foreach (var (_, mesh) in meshes)
            if (!materials.Contains(mesh.Material))
                materials.Add(mesh.Material);
        var declarationCount = meshes.Count;
        var stackSize = declarationCount * 136;

        // Per LOD: a vertex buffer of each mesh's two streams, an index buffer of each mesh's indices.
        var vertexBuffers = new List<byte[]>();
        var indexBuffers = new List<byte[]>();
        var streamOffsets = new List<(uint Stream0, uint Stream1, uint StartIndex)>();
        foreach (var lod in spec.Lods)
        {
            var vertices = new MemoryStream();
            var indices = new MemoryStream();
            foreach (var mesh in lod.Meshes)
            {
                var stream0 = new byte[mesh.Vertices.Count * Stride0];
                var stream1 = new byte[mesh.Vertices.Count * Stride1];
                for (var v = 0; v < mesh.Vertices.Count; v++)
                {
                    var vertex = mesh.Vertices[v];
                    var a = v * Stride0;
                    WriteFloats(stream0, a, vertex.Position.X, vertex.Position.Y, vertex.Position.Z);
                    stream0[a + 12] = 255;
                    var b = v * Stride1;
                    WriteFloats(stream1, b, 0, 0, 1);
                    stream1[b + 12] = 128;
                    stream1[b + 13] = 255;
                    stream1[b + 14] = 128;
                    stream1[b + 15] = (byte)(vertex.RightHanded ? 255 : 0);
                    stream1[b + 16] = 255;
                    stream1[b + 17] = 255;
                    stream1[b + 18] = 255;
                    stream1[b + 19] = 255;
                    WriteFloats(stream1, b + 20, vertex.Uv1.X, vertex.Uv1.Y, vertex.Uv2.X, vertex.Uv2.Y);
                }
                streamOffsets.Add(((uint)vertices.Length, (uint)(vertices.Length + stream0.Length), (uint)(indices.Length / 2)));
                vertices.Write(stream0);
                vertices.Write(stream1);
                foreach (var index in mesh.Indices)
                    indices.Write(BitConverter.GetBytes((ushort)index));
            }
            while (indices.Length % 16 != 0)
                indices.WriteByte(0);
            vertexBuffers.Add(vertices.ToArray());
            indexBuffers.Add(indices.ToArray());
        }

        var declaration = new byte[stackSize];
        byte[][] elements =
        [
            [0, 0, 2, 0, 0], [0, 12, 8, 1, 0], [0, 16, 5, 2, 0],
            [1, 0, 2, 3, 0], [1, 12, 8, 6, 0], [1, 16, 8, 7, 0], [1, 20, 3, 4, 0],
        ];
        for (var d = 0; d < declarationCount; d++)
        {
            for (var e = 0; e < elements.Length; e++)
                elements[e].CopyTo(declaration, d * 136 + e * 8);
            declaration[d * 136 + elements.Length * 8] = 0xFF;
        }

        var strings = new MemoryStream();
        int Name(string value)
        {
            var offset = (int)strings.Length;
            strings.Write(Encoding.UTF8.GetBytes(value + "\0"));
            return offset;
        }
        var boneOffset = Name("j_kao");
        var materialOffsets = materials.Select(Name).ToList();
        var shapeOffset = Name("shp_test");
        while (strings.Length % 4 != 0)
            strings.WriteByte(0);

        // Shape meshes in LOD order, one per mesh that has shape values.
        var shapeMeshes = meshes.Select((m, g) => (m.Lod, m.Mesh, Global: g)).Where(m => m.Mesh.Shape.Count > 0).ToList();
        var shapeValueCount = shapeMeshes.Sum(m => m.Mesh.Shape.Count);
        var vertexTotal = meshes.Sum(m => m.Mesh.Vertices.Count);

        var block = new MemoryStream();
        var w = new BinaryWriter(block);
        w.Write((ushort)(1 + materials.Count + 1));
        w.Write((ushort)0);
        w.Write((int)strings.Length);
        w.Write(strings.ToArray());
        // Mesh header.
        w.Write(0.1f);
        w.Write((ushort)meshes.Count); w.Write((ushort)0); w.Write((ushort)meshes.Count); w.Write((ushort)materials.Count); w.Write((ushort)1); w.Write((ushort)1);
        w.Write((ushort)1); w.Write((ushort)shapeMeshes.Count); w.Write((ushort)shapeValueCount);
        w.Write((byte)spec.Lods.Count); w.Write((byte)0); w.Write((ushort)0); w.Write((byte)0); w.Write((byte)0);
        w.Write(0f); w.Write(0f);
        w.Write((ushort)0); w.Write((ushort)0);
        w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)2); w.Write((ushort)0); w.Write(spec.FaceData ? (uint)vertexTotal : 0u); w.Write(0u);
        var lodPosition = (int)block.Position;
        w.Write(new byte[3 * 60]);
        // Meshes, one submesh each.
        for (var g = 0; g < meshes.Count; g++)
        {
            var mesh = meshes[g].Mesh;
            var (stream0, stream1, startIndex) = streamOffsets[g];
            w.Write((ushort)mesh.Vertices.Count); w.Write((ushort)0); w.Write((uint)mesh.Indices.Count);
            w.Write((ushort)materials.IndexOf(mesh.Material)); w.Write((ushort)g); w.Write((ushort)1); w.Write((ushort)0);
            w.Write(startIndex); w.Write(stream0); w.Write(stream1); w.Write(0u);
            w.Write((byte)Stride0); w.Write((byte)Stride1); w.Write((byte)0); w.Write((byte)2);
        }
        for (var g = 0; g < meshes.Count; g++)
        {
            w.Write(streamOffsets[g].StartIndex); w.Write((uint)meshes[g].Mesh.Indices.Count); w.Write(0u); w.Write((ushort)0); w.Write((ushort)1);
        }
        foreach (var offset in materialOffsets)
            w.Write((uint)offset);
        w.Write((uint)boneOffset);
        // One bone table: its index starts right after its header, padded to two entries.
        w.Write((ushort)1); w.Write((ushort)1);
        w.Write((ushort)0); w.Write((ushort)0);
        // The shape key: its shape meshes' first entry and count per LOD.
        w.Write((uint)shapeOffset);
        for (var l = 0; l < 3; l++)
            w.Write((ushort)Math.Max(0, shapeMeshes.FindIndex(m => m.Lod == l)));
        for (var l = 0; l < 3; l++)
            w.Write((ushort)shapeMeshes.Count(m => m.Lod == l));
        var valueOffset = 0;
        foreach (var (_, mesh, global) in shapeMeshes)
        {
            w.Write(streamOffsets[global].StartIndex); w.Write((uint)mesh.Shape.Count); w.Write((uint)valueOffset);
            valueOffset += mesh.Shape.Count;
        }
        foreach (var (_, mesh, _) in shapeMeshes)
            foreach (var (at, vertex) in mesh.Shape)
            {
                w.Write(at); w.Write(vertex);
            }
        // Submesh bone map (empty), no neck morphs, then the face data: every vertex of every LOD in order.
        w.Write(0u);
        if (spec.FaceData)
            foreach (var (_, mesh) in meshes)
                foreach (var vertex in mesh.Vertices)
                {
                    w.Write(vertex.Position.X); w.Write(vertex.Position.Y); w.Write(vertex.Position.Z); w.Write(0u);
                }
        var padding = (int)(8 - (68 + stackSize + block.Position + 1) % 8) % 8;
        w.Write((byte)padding);
        w.Write(new byte[padding]);
        w.Write(new byte[(4 + 1) * 32]);
        var runtime = (int)block.Position;
        var dataOffset = 68 + stackSize + runtime;

        var blockBytes = block.ToArray();
        var header = new byte[68];
        BinaryPrimitives.WriteUInt32LittleEndian(header, SkinModel.V6);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)stackSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)runtime);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)declarationCount);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)materials.Count);
        header[64] = (byte)spec.Lods.Count;
        var cursor = dataOffset;
        var firstMesh = 0;
        for (var l = 0; l < spec.Lods.Count; l++)
        {
            var vertexAt = cursor;
            var indexAt = cursor + vertexBuffers[l].Length;
            cursor = indexAt + indexBuffers[l].Length;
            var lod = new byte[60];
            BinaryPrimitives.WriteUInt16LittleEndian(lod, (ushort)firstMesh);
            BinaryPrimitives.WriteUInt16LittleEndian(lod.AsSpan(2), (ushort)spec.Lods[l].Meshes.Count);
            // No edge geometry; its offset points at the index data, which a split must keep.
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(32), (uint)indexAt);
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(36), (uint)spec.Lods[l].Meshes.Sum(m => m.Indices.Count / 3));
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(44), (uint)vertexBuffers[l].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(48), (uint)indexBuffers[l].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(52), (uint)vertexAt);
            BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(56), (uint)indexAt);
            lod.CopyTo(blockBytes, lodPosition + l * 60);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16 + l * 4), (uint)vertexAt);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28 + l * 4), (uint)indexAt);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40 + l * 4), (uint)vertexBuffers[l].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52 + l * 4), (uint)indexBuffers[l].Length);
            firstMesh += spec.Lods[l].Meshes.Count;
        }

        var result = new MemoryStream();
        result.Write(header);
        result.Write(declaration);
        result.Write(blockBytes);
        for (var l = 0; l < spec.Lods.Count; l++)
        {
            result.Write(vertexBuffers[l]);
            result.Write(indexBuffers[l]);
        }
        return result.ToArray();
    }

    private static void WriteFloats(byte[] bytes, int at, params float[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at + i * 4), values[i]);
    }
}
