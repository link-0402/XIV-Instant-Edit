using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.Skeletons;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The neck seam fix's pure parts on synthetic data: a face and a body built as two open tubes that
/// meet in a ten-vertex neck ring, skin.shpk materials and small uncompressed textures. Covers the
/// model reader and neck morph insertion, the material constant writer, the racial deformer chain,
/// capturing inputs from a resource tree, the analysis and the texture blend.
/// </summary>
internal static class NeckSeamScenarios
{
    private const string FaceModelPath = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
    private const string FaceMaterialPath = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
    private const string BodyModelPath = "chara/equipment/e0000/model/c0801e0000_top.mdl";
    private const string BodyMaterialPath = "chara/human/c0801/obj/body/b0001/material/v0001/mt_c0801b0001_a.mtrl";
    private const int RingSize = 10;
    private const float Radius = 0.035f;

    public static void Run(string testRoot)
    {
        CheckMaterial();
        var face = Tube("/mt_c0801f0002_fac_a.mtrl", [1.40f, 1.425f, 1.45f], vStart: 0.2f, vEnd: 0.8f);
        var body = Tube("/mt_c0801b0001_a.mtrl", [1.35f, 1.375f, 1.40f], vStart: 0.2f, vEnd: 0.8f);
        CheckModel(face);
        CheckKeptMorphs(testRoot);
        CheckKeptMorphsOnGameFaces();
        CheckDeformer();
        CheckAnalysis(testRoot, face, body);
        CheckMuscleTone(face, body);
        CheckUnevenRing(testRoot, Tube("/mt_c0801f0002_fac_a.mtrl", [1.40f, 1.425f, 1.45f], vStart: 0.2f, vEnd: 0.8f, split: true),
            Tube("/mt_c0801b0001_a.mtrl", [1.35f, 1.375f, 1.40f], vStart: 0.2f, vEnd: 0.8f, split: true));
        CheckNames(testRoot);
    }

    // ---- Materials ------------------------------------------------------------------------------------

    internal static byte[] Material(string[] textures, (uint Key, uint Value)[] keys, (uint Id, float[] Values)[] constants)
    {
        var strings = new MemoryStream();
        strings.Write(Encoding.UTF8.GetBytes("skin.shpk\0"));
        var offsets = new List<ushort>();
        foreach (var texture in textures)
        {
            offsets.Add((ushort)strings.Length);
            strings.Write(Encoding.UTF8.GetBytes(texture + "\0"));
        }
        while (strings.Length % 4 != 0)
            strings.WriteByte(0);
        var values = constants.SelectMany(c => c.Values.SelectMany(BitConverter.GetBytes)).ToArray();
        var output = new MemoryStream();
        var writer = new BinaryWriter(output);
        writer.Write(0x01030000u);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((ushort)strings.Length);
        writer.Write((ushort)0);
        writer.Write((byte)textures.Length);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        foreach (var offset in offsets)
        {
            writer.Write(offset);
            writer.Write((ushort)0);
        }
        writer.Write(strings.ToArray());
        writer.Write((ushort)values.Length);
        writer.Write((ushort)keys.Length);
        writer.Write((ushort)constants.Length);
        writer.Write((ushort)textures.Length);
        writer.Write(0xDu);
        foreach (var (key, value) in keys)
        {
            writer.Write(key);
            writer.Write(value);
        }
        var cursor = 0;
        foreach (var (id, constantValues) in constants)
        {
            writer.Write(id);
            writer.Write((ushort)cursor);
            writer.Write((ushort)(constantValues.Length * 4));
            cursor += constantValues.Length * 4;
        }
        uint[] samplers = [SkinMaterial.DiffuseSampler, SkinMaterial.NormalSampler, SkinMaterial.MaskSampler];
        for (var i = 0; i < textures.Length; i++)
        {
            writer.Write(samplers[i]);
            writer.Write(0x000F8340u);
            writer.Write((byte)i);
            writer.Write(new byte[3]);
        }
        writer.Write(values);
        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)bytes.Length);
        return bytes;
    }

    private static readonly string[] FaceTextures =
    [
        "chara/human/c0801/obj/face/f0001/texture/c0801f0001_fac_base.tex",
        "chara/human/c0801/obj/face/f0001/texture/c0801f0001_fac_norm.tex",
        "chara/human/c0801/obj/face/f0001/texture/c0801f0001_fac_mask.tex",
    ];

    private static readonly string[] BodyTextures = ["chara/body_base.tex", "chara/body_norm.tex", "chara/body_mask.tex"];

    private static byte[] FaceMaterial()
        => Material(FaceTextures, [], [(SkinMaterial.TileScale, [80, 80]), (SkinMaterial.TileAlpha, [0.4f]), (SkinMaterial.TileIndex, [60])]);

    private static byte[] BodyMaterial()
        => Material(BodyTextures, [(SkinMaterial.SkinTypeKey, SkinMaterial.SkinTypeBody)],
            [(SkinMaterial.TileScale, [150, 150]), (SkinMaterial.TileAlpha, [0.6f]), (SkinMaterial.TileIndex, [60])]);

    private static void CheckMaterial()
    {
        var face = SkinMaterial.Read(FaceMaterial());
        Require(face.IsSkin && face.IsFaceSkin && !face.IsBodySkin && face.TextureFor(SkinMaterial.NormalSampler) == FaceTextures[1],
            "neck seam: a skin.shpk material without a skin type key is a face, and its samplers name its textures");
        Require(SkinMaterial.Read(BodyMaterial()).IsBodySkin, "neck seam: the Body skin type key marks a body skin material");
        Require(face.Constant(SkinMaterial.NormalScale).SequenceEqual([1f]) && face.Constant(SkinMaterial.TileScale).SequenceEqual([80f, 80f]),
            "neck seam: constants the material leaves out read as skin.shpk's defaults");

        var changed = SkinMaterial.Read(FaceMaterial()).WithConstants(new Dictionary<uint, float[]>
        {
            [SkinMaterial.TileScale] = [25.5f, 25.5f],
            [SkinMaterial.NormalScale] = [0.75f],
        });
        var reread = SkinMaterial.Read(changed);
        Require(reread.Constant(SkinMaterial.TileScale).SequenceEqual([25.5f, 25.5f]) && reread.Constant(SkinMaterial.NormalScale).SequenceEqual([0.75f]) &&
                reread.Constant(SkinMaterial.TileAlpha).SequenceEqual([0.4f]) && reread.HasConstant(SkinMaterial.NormalScale),
            "neck seam: constants are overwritten in place or appended, and the others keep their values");
        Require(BinaryPrimitives.ReadUInt16LittleEndian(changed.AsSpan(4)) == changed.Length && reread.Textures.SequenceEqual(FaceTextures),
            "neck seam: the material's size field and texture table stay consistent after a constant change");
        var rewritten = MashupPlanning.RewriteMaterialTexturePaths(changed,
            new Dictionary<string, string> { [FaceTextures[2]] = NeckSeamService.PreviewTexturePath(FaceTextures[2], "1a2b3c4d") });
        Require(SkinMaterial.Read(rewritten).TextureFor(SkinMaterial.MaskSampler) == "chara/human/c0801/obj/face/f0001/texture/c0801f0001_fac_mask_ns1a2b3c4d.tex" &&
                SkinMaterial.Read(rewritten).Constant(SkinMaterial.TileScale).SequenceEqual([25.5f, 25.5f]),
            "neck seam: a preview's texture path rewrite keeps the changed constants");
    }

    // ---- Models ---------------------------------------------------------------------------------------

    /// <summary> An open tube of ten-vertex rings at <paramref name="heights"/>, weighted to j_kubi/j_sebo_c. </summary>
    /// <param name="split">Gives each ring an eleventh vertex on its first, with the UVs' far end: a UV seam, so the last quad doesn't run back across the texture.</param>
    /// <param name="mirrored">Both sides of the tube read the same half of the texture, as a mirrored face does.</param>
    internal static byte[] Tube(string material, float[] heights, float vStart, float vEnd, bool split = false, bool mirrored = false)
    {
        const int stride = 56;
        var columns = split ? RingSize + 1 : RingSize;
        var vertices = heights.Length * columns;
        var vertexBuffer = new byte[vertices * stride];
        for (var ring = 0; ring < heights.Length; ring++)
            for (var i = 0; i < columns; i++)
            {
                var angle = i % RingSize * MathF.Tau / RingSize;
                var at = (ring * columns + i) * stride;
                var normal = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle));
                var position = normal * Radius + new Vector3(0, heights[ring], 0);
                WriteFloats(vertexBuffer, at, position.X, position.Y, position.Z);
                vertexBuffer[at + 12] = 153;
                vertexBuffer[at + 13] = 102;
                vertexBuffer[at + 16] = 0;
                vertexBuffer[at + 17] = 1;
                WriteFloats(vertexBuffer, at + 20, normal.X, normal.Y, normal.Z);
                vertexBuffer[at + 32] = 128;
                vertexBuffer[at + 33] = 255;
                vertexBuffer[at + 34] = 128;
                vertexBuffer[at + 35] = 255;
                vertexBuffer[at + 36] = 0;
                vertexBuffer[at + 37] = 255;
                vertexBuffer[at + 38] = 255;
                vertexBuffer[at + 39] = 255;
                var u = mirrored ? 0.1f + 0.8f * Math.Min(i, RingSize - i) / RingSize * 2 : 0.1f + 0.8f * i / RingSize;
                var v = vStart + (vEnd - vStart) * ring / (heights.Length - 1);
                WriteFloats(vertexBuffer, at + 40, u, v, u, v);
            }
        var indices = new List<ushort>();
        for (var ring = 0; ring + 1 < heights.Length; ring++)
            for (var i = 0; i < RingSize; i++)
            {
                ushort a = (ushort)(ring * columns + i), b = (ushort)(ring * columns + (i + 1) % columns);
                ushort c = (ushort)(a + columns), d = (ushort)(b + columns);
                indices.AddRange([a, b, c, b, d, c]);
            }
        var indexBuffer = indices.SelectMany(BitConverter.GetBytes).ToArray();

        var declaration = new byte[136];
        byte[][] elements = [[0, 0, 2, 0, 0], [0, 12, 8, 1, 0], [0, 16, 5, 2, 0], [0, 20, 2, 3, 0], [0, 32, 8, 6, 0], [0, 36, 8, 7, 0], [0, 40, 3, 4, 0]];
        for (var e = 0; e < elements.Length; e++)
            elements[e].CopyTo(declaration, e * 8);
        declaration[elements.Length * 8] = 0xFF;

        var strings = Encoding.UTF8.GetBytes("j_kubi\0j_sebo_c\0" + material + "\0");
        var paddedStrings = new byte[(strings.Length + 3) / 4 * 4];
        strings.CopyTo(paddedStrings, 0);

        var block = new MemoryStream();
        var w = new BinaryWriter(block);
        w.Write((ushort)3);
        w.Write((ushort)0);
        w.Write(paddedStrings.Length);
        w.Write(paddedStrings);
        // Mesh header.
        w.Write(0.1f);
        w.Write((ushort)1); w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)1); w.Write((ushort)2); w.Write((ushort)1);
        w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
        w.Write((byte)1); w.Write((byte)0); w.Write((ushort)0); w.Write((byte)0); w.Write((byte)0);
        w.Write(0f); w.Write(0f);
        w.Write((ushort)0); w.Write((ushort)0);
        w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)2); w.Write((ushort)0); w.Write(0u); w.Write(0u);
        var lodPosition = (int)block.Position;
        w.Write(new byte[3 * 60]);
        // Mesh.
        w.Write((ushort)vertices); w.Write((ushort)0); w.Write((uint)indices.Count);
        w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)0);
        w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u);
        w.Write((byte)stride); w.Write((byte)0); w.Write((byte)0); w.Write((byte)1);
        // Submesh.
        w.Write(0u); w.Write((uint)indices.Count); w.Write(0u); w.Write((ushort)0); w.Write((ushort)2);
        // Material and bone name offsets.
        w.Write(16u);
        w.Write(0u); w.Write(7u);
        // One bone table: its indices start right after its header.
        w.Write((ushort)1); w.Write((ushort)2);
        w.Write((ushort)0); w.Write((ushort)1);
        // Submesh bone map (empty), no neck morphs, no face data.
        w.Write(0u);
        var padding = (int)(8 - (68 + 136 + block.Position + 1) % 8) % 8;
        w.Write((byte)padding);
        w.Write(new byte[padding]);
        w.Write(new byte[(4 + 2) * 32]);
        var runtime = (int)block.Position;
        var dataOffset = 68 + 136 + runtime;

        var lod = new byte[60];
        BinaryPrimitives.WriteUInt16LittleEndian(lod, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(lod.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(44), (uint)vertexBuffer.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(48), (uint)indexBuffer.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(52), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(lod.AsSpan(56), (uint)(dataOffset + vertexBuffer.Length));
        var blockBytes = block.ToArray();
        lod.CopyTo(blockBytes, lodPosition);

        var header = new byte[68];
        BinaryPrimitives.WriteUInt32LittleEndian(header, SkinModel.V6);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 136);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)runtime);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), (uint)(dataOffset + vertexBuffer.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)vertexBuffer.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52), (uint)indexBuffer.Length);
        header[64] = 1;
        return [.. header, .. declaration, .. blockBytes, .. vertexBuffer, .. indexBuffer];
    }

    private static void WriteFloats(byte[] bytes, int at, params float[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at + i * 4), values[i]);
    }

    private static void CheckModel(byte[] bytes)
    {
        var model = SkinModel.Read(bytes);
        var mesh = model.Meshes.Single();
        Require(mesh.VertexCount == 30 && mesh.Triangles.Length == 2 * 2 * RingSize * 3 && mesh.Material == "/mt_c0801f0002_fac_a.mtrl" &&
                mesh.Bones.SequenceEqual(["j_kubi", "j_sebo_c"]) && mesh.HasUv2 && mesh.Influences == 4,
            "neck seam: the model reader returns the LOD 0 mesh with its material, bone table and both UV sets");
        Require(MathF.Abs(mesh.BlendWeights[0] - 0.6f) < 0.01f && MathF.Abs(mesh.Binormals[0].Y - 1f) < 0.01f && mesh.BinormalSigns[0] > 0 &&
                MathF.Abs(mesh.Normals[0].Z - 1f) < 1e-4f && mesh.Colors[0].X == 0,
            "neck seam: weights, binormals with their sign, normals and vertex colour decode");

        NeckMorph[] morphs = [new(new Vector3(0, 1.4f, 0.035f), Vector3.UnitZ, 0, 1), new(new Vector3(0.035f, 1.4f, 0), Vector3.UnitX, 0, 1)];
        var withMorphs = model.WithNeckMorphs(morphs);
        var reread = SkinModel.Read(withMorphs);
        Require(withMorphs.Length == bytes.Length + 64 && reread.NeckMorphs.SequenceEqual(morphs) &&
                reread.Meshes.Single().Positions.SequenceEqual(mesh.Positions) && reread.Meshes.Single().Triangles.SequenceEqual(mesh.Triangles),
            "neck seam: neck morphs are inserted where the table belongs and the geometry still reads the same");
        var meshHeader = 68 + 136 + 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(68 + 136 + 4));
        var lod = meshHeader + 56;
        Require(withMorphs[meshHeader + 43] == 2 && withMorphs[lod + 40] == 0 && withMorphs[lod + 41] == 2 &&
                BinaryPrimitives.ReadUInt32LittleEndian(withMorphs.AsSpan(8)) == BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) + 64 &&
                BinaryPrimitives.ReadUInt32LittleEndian(withMorphs.AsSpan(lod + 52)) == BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(lod + 52)) + 64,
            "neck seam: the mesh header and LOD 0 count the morphs, and the geometry offsets move past them");
        // Like many mod faces: one LOD, with the header's LOD 1 and 2 vertex and index offsets at the end of LOD 0's index data.
        var padded = (byte[])bytes.Clone();
        // The header's slots, then the unused LOD table entries' edge, vertex and index data offsets.
        int[] unused = [16 + 4, 16 + 8, 28 + 4, 28 + 8, lod + 60 + 32, lod + 60 + 52, lod + 60 + 56, lod + 120 + 52, lod + 120 + 56];
        foreach (var at in unused)
            BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(at), (uint)padded.Length);
        var paddedMorphs = SkinModel.Read(padded).WithNeckMorphs(morphs);
        Require(unused.All(at => BinaryPrimitives.ReadUInt32LittleEndian(paddedMorphs.AsSpan(at)) == paddedMorphs.Length),
            "neck seam: a single-LOD face's unused LOD offsets in the header and LOD table move past the morphs");
        // The other six of the 15: the used LOD's own offsets move too, and an edge geometry offset of 0 is none.
        Require(new[] { 16, 28, lod + 52, lod + 56 }.All(at => BinaryPrimitives.ReadUInt32LittleEndian(paddedMorphs.AsSpan(at)) ==
                                                               BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(at)) + 64) &&
                new[] { lod + 32, lod + 120 + 32 }.All(at => BinaryPrimitives.ReadUInt32LittleEndian(paddedMorphs.AsSpan(at)) == 0),
            "neck seam: the used LOD's offsets move past the morphs, and an edge geometry offset of 0 stays 0");
        BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(lod + 120 + 56), uint.MaxValue - 63);
        var overflowed = false;
        try { SkinModel.Read(padded).WithNeckMorphs(morphs); }
        catch (OverflowException) { overflowed = true; }
        Require(overflowed, "neck seam: an offset the morphs would push past 32 bits is refused");
        var threw = false;
        try { reread.WithNeckMorphs(morphs); }
        catch (InvalidOperationException) { threw = true; }
        Require(threw, "neck seam: a model that has a neck morph table keeps it");
    }

    // ---- The neck table kept through an export --------------------------------------------------------

    /// <summary> A one-LOD face without a neck table, as Blender exports it; its lowest ring is the neck edge. </summary>
    private static byte[] ExportedFace(bool split = false)
        => Tube("/mt_c0801f0002_fac_a.mtrl", [1.40f, 1.425f, 1.45f], vStart: 0.2f, vEnd: 0.8f, split: split);

    /// <summary> The same model with its vertices stored in reverse order and its indices pointing at them. </summary>
    private static byte[] Reordered(byte[] model)
    {
        const int stride = 56;
        var result = (byte[])model.Clone();
        int vertexAt = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(16)), indexAt = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(28));
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(40)) / stride;
        for (var v = 0; v < count; v++)
            model.AsSpan(vertexAt + v * stride, stride).CopyTo(result.AsSpan(vertexAt + (count - 1 - v) * stride));
        for (var at = indexAt; at < model.Length; at += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(at), (ushort)(count - 1 - BinaryPrimitives.ReadUInt16LittleEndian(model.AsSpan(at))));
        return result;
    }

    /// <summary> The model with one vertex moved up by <paramref name="metres"/>. </summary>
    private static byte[] Moved(byte[] model, int vertex, float metres)
    {
        var result = (byte[])model.Clone();
        var at = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(16)) + vertex * 56 + 4;
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(at), BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(at)) + metres);
        return result;
    }

    /// <summary> Every triangle's corner positions, in drawing order, whatever order the vertices are stored in. </summary>
    private static Vector3[] Corners(SkinMesh mesh) => mesh.Triangles.Select(vertex => mesh.Positions[vertex]).ToArray();

    private static void CheckKeptMorphs(string testRoot)
    {
        var exported = ExportedFace();
        var plain = SkinModel.Read(exported).Meshes.Single();
        var morphs = Enumerable.Range(0, RingSize).Select(v => new NeckMorph(plain.Positions[v], plain.Normals[v], 0, 1)).ToArray();
        var original = SkinModel.Read(exported).WithNeckMorphs(morphs);

        Require(NeckMorphKeeper.Restore(exported, original) is { } same && same.SequenceEqual(original),
            "neck kept: an export of the same model gets its neck table back, every other byte as the original has it");

        var reordered = Reordered(exported);
        var kept = NeckMorphKeeper.Restore(reordered, original);
        var reread = kept is null ? null : SkinModel.Read(kept);
        var before = SkinModel.Read(reordered);
        Require(reread is not null && reread.NeckMorphs.SequenceEqual(morphs), "neck kept: the table is restored when the vertices are stored in another order");
        Require(reread is not null && reread.Materials.SequenceEqual(before.Materials) && reread.Bones.SequenceEqual(before.Bones) &&
                reread.BoneTables.Count == 1 && reread.BoneTables[0].SequenceEqual(before.BoneTables[0]) && reread.Meshes.Count == 1 &&
                reread.Meshes[0].Positions.SequenceEqual(before.Meshes[0].Positions) && reread.Meshes[0].Normals.SequenceEqual(before.Meshes[0].Normals) &&
                reread.Meshes[0].Uv1.SequenceEqual(before.Meshes[0].Uv1) && reread.Meshes[0].Uv2.SequenceEqual(before.Meshes[0].Uv2) &&
                reread.Meshes[0].BlendIndices.SequenceEqual(before.Meshes[0].BlendIndices) && reread.Meshes[0].BlendWeights.SequenceEqual(before.Meshes[0].BlendWeights) &&
                reread.Meshes[0].Triangles.SequenceEqual(before.Meshes[0].Triangles) && Corners(reread.Meshes[0]).SequenceEqual(Corners(plain)),
            "neck kept: the rest of the model reads as it was exported");

        var split = NeckMorphKeeper.Restore(ExportedFace(split: true), original);
        Require(split is not null && SkinModel.Read(split).NeckMorphs.SequenceEqual(morphs), "neck kept: vertices split at a UV seam still match");

        // The other order of the bone table: the entries' slots follow the names.
        var swapped = (byte[])exported.Clone();
        var bones = 68 + 136 + 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(exported.AsSpan(68 + 136 + 4)) + 56 + 3 * 60 + 36 + 16 + 4 + 2 * 4 + 4;
        swapped[bones] = 1;
        swapped[bones + 2] = 0;
        var mapped = NeckMorphKeeper.Restore(swapped, original);
        Require(mapped is not null && SkinModel.Read(mapped).NeckMorphs.SequenceEqual(morphs.Select(morph => morph with { BoneA = 1, BoneB = 0 })),
            "neck kept: bones are looked up by name in the exported model's own table");

        Require(NeckMorphKeeper.Restore(Moved(exported, 3, 0.00005f), original) is not null && NeckMorphKeeper.Restore(Moved(exported, 3, 0.001f), original) is null,
            "neck kept: nothing is written once a neck vertex moved, a rounding aside");
        Require(NeckMorphKeeper.Restore(Moved(exported, 25, 0.001f), original) is not null, "neck kept: an edit elsewhere on the face doesn't matter");
        // Every vertex a little lower: a racially scaled face.
        var scaled = Enumerable.Range(0, 3 * RingSize).Aggregate(exported, (model, vertex) => Moved(model, vertex, -0.02f));
        Require(NeckMorphKeeper.Restore(scaled, original) is null, "neck kept: a face of another scale is left as it is");

        var renamed = (byte[])exported.Clone();
        renamed[renamed.AsSpan().IndexOf("j_sebo_c"u8) + 7] = (byte)'x';
        Require(NeckMorphKeeper.Restore(renamed, original) is null, "neck kept: nothing is written when a bone is missing from the exported model");
        var other = SkinModel.Read(exported).WithNeckMorphs(morphs[..4]);
        Require(NeckMorphKeeper.Restore(other, original) is null && NeckMorphKeeper.Restore(exported, exported) is null,
            "neck kept: a table that is there stays, and an original without one gives none");

        var folder = Path.Combine(testRoot, "NeckKept");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "model.mdl");
        File.WriteAllBytes(file, exported);
        Reject(() => NeckMorphKeeper.RestoreFile(file, original[..300]), "neck kept: an unreadable original is an error for the caller");
        Require(File.ReadAllBytes(file).SequenceEqual(exported) && !NeckMorphKeeper.RestoreFile(file, exported) && File.ReadAllBytes(file).SequenceEqual(exported),
            "neck kept: the exported file is left as it is when nothing is restored");
        Require(NeckMorphKeeper.RestoreFile(file, original) && File.ReadAllBytes(file).SequenceEqual(original) && Directory.GetFiles(folder).Length == 1,
            "neck kept: the exported file is replaced whole, with nothing left beside it");
    }

    /// <summary> The game's own faces without their neck table, as a face exported unchanged from Blender lacks it, get the same table back. </summary>
    private static void CheckKeptMorphsOnGameFaces()
    {
        var sqpack = PhysicsScenarios.GameSqpack();
        if (sqpack is null)
        {
            Console.WriteLine("[SKIP] neck kept: the game isn't installed where XIVLauncher says, so its faces aren't checked");
            return;
        }
        using var game = new Lumina.GameData(sqpack, new Lumina.LuminaOptions { PanicOnSheetChecksumMismatch = false });
        int faces = 0, restored = 0;
        var failed = new List<string>();
        CheckMuscleToneOnGameFaces(game);
        foreach (var race in InstantEdit.Services.GameFiles.GameRaces.All)
        {
            var path = $"chara/human/c{race.Code:D4}/obj/face/f0001/model/c{race.Code:D4}f0001_fac.mdl";
            if (game.GetFile(path)?.Data is not { } bytes || SkinModel.Read(bytes).NeckMorphs.Count == 0)
                continue;
            faces++;
            if (NeckMorphKeeper.Restore(WithoutMorphs(bytes), bytes) is { } kept && SkinModel.Read(kept).NeckMorphs.SequenceEqual(SkinModel.Read(bytes).NeckMorphs))
                restored++;
            else
                failed.Add(path);
        }
        Require(faces > 0 && restored == faces, $"neck kept: the game's faces get their own table back ({restored} of {faces}; {string.Join(", ", failed)})");
    }

    /// <summary> Some game faces have plain white parts away from the neck: in every LOD, only their red bytes change. </summary>
    private static void CheckMuscleToneOnGameFaces(Lumina.GameData game)
    {
        int faces = 0, laterLods = 0;
        var wrong = new List<string>();
        foreach (var (race, face) in new[] { (101, 3), (601, 1), (601, 2), (801, 101), (1001, 2) })
        {
            var path = $"chara/human/c{race:D4}/obj/face/f{face:D4}/model/c{race:D4}f{face:D4}_fac.mdl";
            if (game.GetFile(path)?.Data is not { } bytes)
                continue;
            var model = SkinModel.Read(bytes);
            var material = model.Materials.First(m => m.EndsWith("_fac_a.mtrl", StringComparison.Ordinal));
            if (model.WithoutLostMuscleTone(material) is not { } cleared)
                continue;
            faces++;
            var changed = Enumerable.Range(0, bytes.Length).Where(at => bytes[at] != cleared[at]).ToList();
            var secondLod = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20));
            if (secondLod > 0 && changed.Any(at => at >= secondLod))
                laterLods++;
            if (cleared.Length != bytes.Length || !changed.All(at => cleared[at] == 0 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)) == uint.MaxValue) ||
                SkinModel.Read(cleared).WithoutLostMuscleTone(material) is not null ||
                SkinModel.Read(cleared).Meshes.Where(m => m.Material == material).Any(m => m.Colors.Contains(Vector4.One)))
                wrong.Add(path);
        }
        Require(faces > 0 && laterLods > 0 && wrong.Count == 0,
            $"neck seam: clearing lost muscle tone on the game's faces reaches every LOD and only white colours ({faces} faces, {laterLods} with later LODs; {string.Join(", ", wrong)})");
    }

    /// <summary> <see cref="SkinModel.WithNeckMorphs"/> the other way: the table cut out and the offsets past it moved back. </summary>
    private static byte[] WithoutMorphs(byte[] model)
    {
        var flag = BitConverter.GetBytes(SkinModel.NeckMorphFlag);
        var count = SkinModel.Read(model).NeckMorphs.Count;
        var first = SkinModel.Read(model).NeckMorphs[0].Position;
        byte[] entry = [.. BitConverter.GetBytes(first.X), .. BitConverter.GetBytes(first.Y), .. BitConverter.GetBytes(first.Z), .. flag];
        var table = model.AsSpan().IndexOf(entry);
        var size = count * 32;
        byte[] result = [.. model[..table], .. model[(table + size)..]];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(8)) - (uint)size);
        int declarations = BinaryPrimitives.ReadUInt16LittleEndian(model.AsSpan(12));
        var strings = 68 + declarations * 136;
        var header = strings + 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(strings + 4));
        result[header + 43] = 0;
        var lods = header + 56 + BinaryPrimitives.ReadUInt16LittleEndian(model.AsSpan(header + 24)) * 32;
        MdlOffsets.Move(result, lods, offset => offset - (uint)size);
        for (var lod = 0; lod < 3; lod++)
            result[lods + lod * 60 + 40] = result[lods + lod * 60 + 41] = 0;
        return result;
    }

    // ---- Racial deformer ------------------------------------------------------------------------------

    private static void CheckDeformer()
    {
        // Two entries: 0201 (root) and 0801 (its child) with a deformer moving j_kubi up by 1 cm.
        var pbd = new MemoryStream();
        var w = new BinaryWriter(pbd);
        w.Write(2);
        var deformerOffset = 4 + 2 * 12 + 2 * 8;
        w.Write((ushort)201); w.Write((short)0); w.Write(0); w.Write(1f);
        w.Write((ushort)801); w.Write((short)1); w.Write(deformerOffset); w.Write(1f);
        w.Write((short)-1); w.Write((short)1); w.Write((short)-1); w.Write((short)0);
        w.Write((short)0); w.Write((short)-1); w.Write((short)-1); w.Write((short)1);
        w.Write(1);
        w.Write((ushort)(4 + 2 + 2 + 48));
        w.Write((ushort)0);
        w.Write(1f); w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0f); w.Write(1f); w.Write(0f); w.Write(0.01f);
        w.Write(0f); w.Write(0f); w.Write(1f); w.Write(0f);
        w.Write(Encoding.UTF8.GetBytes("j_kubi\0"));
        var deformer = RacialDeformer.Create(pbd.ToArray(), 801, 201);
        Require(deformer.BoneCount == 1 && MathF.Abs(deformer.For("j_kubi").Point(Vector3.Zero).Y - 0.01f) < 1e-6f &&
                deformer.For("j_sebo_c").Point(Vector3.One) == Vector3.One,
            "neck seam: the racial deformer reads the skeleton race's bone matrices");
        var mesh = SkinModel.Read(Tube("/mt.mtrl", [1.40f, 1.45f], 0, 1)).Meshes.Single();
        var (positions, _, _) = deformer.Deform(mesh);
        Require(MathF.Abs(positions[0].Y - (mesh.Positions[0].Y + 0.006f)) < 1e-4f,
            "neck seam: deforming blends the bone matrices by the skin weights (60% j_kubi)");
    }

    // ---- Analysis and fix ----------------------------------------------------------------------------

    internal static byte[] Texture(byte r, byte g, byte b, byte a, int size = 32)
    {
        var bytes = new byte[80 + size * size * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0x1450);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)size);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)size);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        bytes[14] = 1;
        bytes[15] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 80);
        for (var i = 80; i < bytes.Length; i += 4)
        {
            bytes[i] = b;
            bytes[i + 1] = g;
            bytes[i + 2] = r;
            bytes[i + 3] = a;
        }
        return bytes;
    }

    internal static ResourceNode Node(string gamePath, string actualPath, string mod, IReadOnlyList<ResourceNode>? children = null) => new()
    {
        Type = "Resource", Icon = "", Name = Path.GetFileName(gamePath), GamePath = gamePath, ActualPath = actualPath,
        Children = children ?? [], SourceState = ResourceSourceState.LoadedMod, SourceLabel = mod, SourceModName = mod,
        SourceModDirectory = mod, SourceModRootPath = Path.GetDirectoryName(actualPath) ?? "", SourceRelativePath = Path.GetFileName(actualPath),
        SlotLabel = "", ResourceSection = ResourceSection.CharacterFeatures, SortOrder = 0,
    };

    private static void CheckAnalysis(string testRoot, byte[] faceModel, byte[] bodyModel)
    {
        var folder = Path.Combine(testRoot, "NeckSeam");
        Directory.CreateDirectory(folder);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(folder, "face.mdl")] = faceModel,
            [Path.Combine(folder, "face.mtrl")] = FaceMaterial(),
            [Path.Combine(folder, "face_base.tex")] = Texture(170, 140, 120, 255),
            [Path.Combine(folder, "face_norm.tex")] = Texture(128, 128, 255, 0),
            [Path.Combine(folder, "face_mask.tex")] = Texture(160, 130, 150, 255),
            [Path.Combine(folder, "body.mdl")] = bodyModel,
            [Path.Combine(folder, "body.mtrl")] = BodyMaterial(),
            [Path.Combine(folder, "body_base.tex")] = Texture(180, 150, 130, 255),
            [Path.Combine(folder, "body_norm.tex")] = Texture(128, 128, 255, 255),
            [Path.Combine(folder, "body_mask.tex")] = Texture(160, 116, 150, 255),
        };
        string F(string name) => Path.Combine(folder, name);
        ResourceNode[] roots =
        [
            Node(FaceModelPath, F("face.mdl"), "Face Mod",
                [Node(FaceMaterialPath, F("face.mtrl"), "Skin Mod",
                [
                    Node(FaceTextures[0], F("face_base.tex"), "Makeup Mod"), Node(FaceTextures[1], F("face_norm.tex"), "Makeup Mod"),
                    Node(FaceTextures[2], F("face_mask.tex"), "Makeup Mod"),
                ])]),
            Node(BodyModelPath, F("body.mdl"), "Body Mod",
                [Node(BodyMaterialPath, F("body.mtrl"), "Skin Mod",
                [
                    Node(BodyTextures[0], F("body_base.tex"), "Skin Mod"), Node(BodyTextures[1], F("body_norm.tex"), "Skin Mod"),
                    Node(BodyTextures[2], F("body_mask.tex"), "Skin Mod"),
                ])]),
        ];
        var captured = NeckSeamCapture.Capture(roots, path => files.GetValueOrDefault(path), null);
        Require(captured.Input.Bodies.Count == 1 && captured.Source(FaceMaterialPath)?.ModName == "Skin Mod" &&
                captured.Source(FaceTextures[2])?.Sha256 == NeckSeamCapture.Hash(files[F("face_mask.tex")]) &&
                captured.Source(FaceModelPath)?.IsModFile == true && captured.Source(BodyMaterialPath)?.ModName == "Skin Mod" &&
                captured.Source(BodyTextures[0])?.ModName == "Skin Mod" && captured.Source(BodyModelPath)?.ModName == "Body Mod",
            "neck seam: capture finds the face and the body skin model and records their models, materials and textures with their mods and hashes");

        var report = NeckSeamAnalyzer.Analyze(captured.Input);
        NeckSeamFinding Finding(string title) => report.Findings.Single(f => f.Title == title);
        var proxy = captured.Input.Bodies[0] with { GamePath = "chara/human/c0801/obj/body/b0003/model/c0801b0003_top.mdl" };
        Require(NeckSeamAnalyzer.Analyze(captured.Input with { Bodies = [proxy, .. captured.Input.Bodies] }).BodyModelPath == BodyModelPath,
            "neck seam: a human body model (a seam connector, the low-poly body) is never the neck's body, even listed first with its ring on the face's");
        Require(report.RingVertices == RingSize && report.BodyModelPath == BodyModelPath && Finding("Neck ring fit").Severity == NeckSeamSeverity.Ok,
            "neck seam: the face's lowest open edge is the neck ring and the body's top edge lies on it");
        Require(Finding("Neck connection data").Fix == NeckSeamFixKind.NeckMorph && report.NeckMorphs.Count == RingSize &&
                report.NeckMorphs.All(m => m.BoneA == 0 && m.BoneB == 1),
            "neck seam: a face without neck morphs gets one connection vertex per ring vertex, bound to j_kubi and j_sebo_c");
        Require(Finding("Roughness").Severity == NeckSeamSeverity.Problem && Finding("Skin colour at the seam").Severity == NeckSeamSeverity.Problem &&
                Finding("Specular strength").Severity == NeckSeamSeverity.Ok && Finding("Surface normal at the seam").Severity == NeckSeamSeverity.Ok,
            "neck seam: texture channels that differ at the seam are problems, matching ones are fine");
        Require(report.TexturesToBlend.SetEquals([SkinMaterial.DiffuseSampler, SkinMaterial.MaskSampler]),
            "neck seam: only the textures that differ are marked for blending");
        var nearMatch = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase) { [F("body_base.tex")] = Texture(172, 142, 122, 255) };
        var faint = NeckSeamAnalyzer.Analyze(NeckSeamCapture.Capture(roots, path => nearMatch.GetValueOrDefault(path), null).Input);
        Require(faint.TexturesToBlend.Contains(SkinMaterial.DiffuseSampler) &&
                faint.Findings.Single(f => f.Title == "Skin colour at the seam").Severity == NeckSeamSeverity.Problem,
            "neck seam: a colour step of 2 of 255 at the seam is blended, since steps that small show on smooth skin");
        var match = report.Material;
        Require(match.TileScaleOff && match.TileAlphaOff && !match.TileIndexOff && match.Other.Count == 0 && MathF.Abs(match.BodyNormalAlpha - 1) < 0.01f,
            "neck seam: the tile size and strength differ between the materials, the pattern doesn't");
        float Tiles(float[] scale, float density) => scale.Average() * density;
        var (faceOnly, bodyKept) = match.Plan(1f);
        Require(bodyKept.Count == 0 && faceOnly[SkinMaterial.TileAlpha].SequenceEqual([0.6f]) &&
                MathF.Abs(Tiles(faceOnly[SkinMaterial.TileScale], match.FaceDensity) / match.BodyTiles - 1) < 0.01f,
            "neck seam: meeting at the body's side changes only the face, to the body's tiles per metre and strength");
        var (faceKept, bodyOnly) = match.Plan(0f);
        Require(faceKept.Count == 0 && bodyOnly[SkinMaterial.TileAlpha].SequenceEqual([0.4f]) &&
                MathF.Abs(Tiles(bodyOnly[SkinMaterial.TileScale], match.BodyDensity) / match.FaceTiles - 1) < 0.01f,
            "neck seam: meeting at the face's side changes only the body, to the face's tiles per metre and strength");
        var (faceHalf, bodyHalf) = match.Plan(0.5f);
        var middle = MathF.Sqrt(match.FaceTiles * match.BodyTiles);
        Require(MathF.Abs(Tiles(faceHalf[SkinMaterial.TileScale], match.FaceDensity) / middle - 1) < 0.01f &&
                MathF.Abs(Tiles(bodyHalf[SkinMaterial.TileScale], match.BodyDensity) / middle - 1) < 0.01f &&
                faceHalf[SkinMaterial.TileAlpha].SequenceEqual([0.5f]) && bodyHalf[SkinMaterial.TileAlpha].SequenceEqual([0.5f]),
            "neck seam: in the middle both move, to the geometric mean of their tile sizes and the average strength");

        var fix = NeckSeamFixer.Build(report, new NeckSeamFixOptions(true, true, true, Meet: 1f));
        Require(fix.Model is not null && SkinModel.Read(fix.Model).NeckMorphs.Count == RingSize,
            "neck seam: the fixed face model carries the connection vertices");
        var material = SkinMaterial.Read(fix.Material!);
        Require(material.Constant(SkinMaterial.TileScale).SequenceEqual(faceOnly[SkinMaterial.TileScale]) &&
                material.Textures.SequenceEqual(FaceTextures) && fix.BodyMaterial is null,
            "neck seam: the fixed face material has the new constants and keeps its texture paths, and the body material is left alone");
        var both = NeckSeamFixer.Build(report, new NeckSeamFixOptions(false, true, false, Meet: 0.5f));
        Require(both.Model is null && both.Textures.Count == 0 && both.BodyMaterial is not null &&
                SkinMaterial.Read(both.BodyMaterial).Constant(SkinMaterial.TileScale).SequenceEqual(bodyHalf[SkinMaterial.TileScale]) &&
                SkinMaterial.Read(both.Material!).Constant(SkinMaterial.TileScale).SequenceEqual(faceHalf[SkinMaterial.TileScale]),
            "neck seam: meeting in the middle writes both materials");
        var mask = fix.Textures.Single(t => t.Sampler == SkinMaterial.MaskSampler).Image;
        // The 32-texel mask grew to 1024: the seam is at v = 0.2 (row 205), the top of the face at v = 0.8.
        var nearSeam = mask.Texel(272, 240).Y * 255;
        var farAway = mask.Texel(272, 784).Y * 255;
        Require(MathF.Abs(nearSeam - 116) < 3 && MathF.Abs(farAway - 130) < 0.5f && fix.Textures.All(t => t.Sampler != SkinMaterial.NormalSampler),
            "neck seam: the blend takes the face's roughness to the body's at the seam and leaves it alone higher up");
        Require(fix.After.Roughness is { } after && MathF.Abs(after.Face - after.Body) < 0.01f,
            "neck seam: measured again, the roughness matches");
    }

    /// <summary> The tube with each vertex's colour set from its index. </summary>
    private static byte[] Coloured(byte[] model, Func<int, uint> colour)
    {
        var result = (byte[])model.Clone();
        var vertices = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(16));
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(40)) / 56;
        for (var v = 0; v < count; v++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(vertices + v * 56 + 36), colour(v));
        return result;
    }

    /// <summary> A face or body whose vertex red (muscle tone) differs at the neck, which shows once the muscle slider isn't at 100. </summary>
    private static void CheckMuscleTone(byte[] faceModel, byte[] bodyModel)
    {
        const uint white = 0xFFFFFFFF, none = 0xFFFFFF00, half = 0xFFFFFF80;
        NeckSeamReport Measure(byte[] face, byte[] body)
        {
            NeckSeamModelInput Input(string path, byte[] model, string materialPath, byte[] material)
                => new(path, model, [new NeckSeamMaterialInput(materialPath, material, new Dictionary<string, byte[]>())]);
            return NeckSeamAnalyzer.Analyze(new NeckSeamInput(Input(FaceModelPath, face, FaceMaterialPath, FaceMaterial()),
                [Input(BodyModelPath, body, BodyMaterialPath, BodyMaterial())], null));
        }
        NeckSeamFinding? Finding(NeckSeamReport report) => report.Findings.SingleOrDefault(f => f.Title == "Muscle tone");

        var same = Measure(faceModel, bodyModel);
        Require(Finding(same) is null && !same.MuscleToneLost, "neck seam: a face and body without muscle tone at the neck list nothing");

        var lost = Coloured(faceModel, _ => white);
        var report = Measure(lost, bodyModel);
        Require(Finding(report) is { Severity: NeckSeamSeverity.Warning, Fix: NeckSeamFixKind.MuscleTone } && report is { MuscleToneLost: true, AnyFix: true },
            "neck seam: a face that lost its vertex colours is found and can be fixed");
        var fix = NeckSeamFixer.Build(report, new NeckSeamFixOptions(false, false, false, MuscleTone: true));
        Require(fix.Model is not null && fix.Model.SequenceEqual(Coloured(faceModel, _ => none)) && Finding(Measure(fix.Model, bodyModel)) is null,
            "neck seam: the fix clears the face's red, changes no other byte and leaves nothing to find");
        var withMorphs = NeckSeamFixer.Build(report, new NeckSeamFixOptions(true, false, false, MuscleTone: true));
        Require(SkinModel.Read(withMorphs.Model!) is { NeckMorphs.Count: RingSize } both && both.Meshes.Single().Colors.All(c => c.X == 0),
            "neck seam: the connection vertices and the muscle tone go into one face model");
        Require(NeckSeamFixer.Build(report, new NeckSeamFixOptions(true, false, false)).Model is { } unticked &&
                SkinModel.Read(unticked).Meshes.Single().Colors.All(c => c.X == 1), "neck seam: unticked, the muscle tone stays");

        // The top ring, away from the neck, has a muscle tone of its own.
        var partly = Measure(Coloured(faceModel, v => v < 2 * RingSize ? white : half), bodyModel);
        var kept = SkinModel.Read(NeckSeamFixer.Build(partly, new NeckSeamFixOptions(false, false, false, MuscleTone: true)).Model!).Meshes.Single().Colors;
        Require(kept.Take(2 * RingSize).All(c => c.X == 0) && kept.Skip(2 * RingSize).All(c => c.X is > 0.4f and < 0.6f),
            "neck seam: only plain white vertices lose their red");

        var authored = Measure(Coloured(faceModel, _ => half), bodyModel);
        Require(Finding(authored) is { Fix: NeckSeamFixKind.None } && !authored.MuscleToneLost, "neck seam: a face's own muscle tone at the neck is listed, not fixed");
        var body = Measure(faceModel, Coloured(bodyModel, _ => white));
        Require(Finding(body) is { Fix: NeckSeamFixKind.None } && !body.MuscleToneLost, "neck seam: a body that lost its vertex colours is listed, not fixed");
    }

    /// <summary> A texture whose colour depends on the texel column only, so it changes around the neck. </summary>
    private static byte[] Texture(int size, Func<int, (byte R, byte G, byte B, byte A)> column)
    {
        var bytes = Texture(0, 0, 0, 0, size);
        for (var i = 80; i < bytes.Length; i += 4)
        {
            var (r, g, b, a) = column((i - 80) / 4 % size);
            bytes[i] = b;
            bytes[i + 1] = g;
            bytes[i + 2] = r;
            bytes[i + 3] = a;
        }
        return bytes;
    }

    /// <summary> Textures that differ on part of the neck only: what a ring-wide average, one smoothing pass or an added offset leaves at the sides and back. </summary>
    private static void CheckUnevenRing(string testRoot, byte[] faceModel, byte[] bodyModel)
    {
        var folder = Path.Combine(testRoot, "NeckSeamUneven");
        string F(string name) => Path.Combine(folder, name);
        ResourceNode[] roots =
        [
            Node(FaceModelPath, F("face.mdl"), "Face Mod",
                [Node(FaceMaterialPath, F("face.mtrl"), "Face Mod",
                [
                    Node(FaceTextures[0], F("face_base.tex"), "Face Mod"), Node(FaceTextures[1], F("face_norm.tex"), "Face Mod"),
                    Node(FaceTextures[2], F("face_mask.tex"), "Face Mod"),
                ])]),
            Node(BodyModelPath, F("body.mdl"), "Body Mod",
                [Node(BodyMaterialPath, F("body.mtrl"), "Body Mod",
                [
                    Node(BodyTextures[0], F("body_base.tex"), "Body Mod"), Node(BodyTextures[1], F("body_norm.tex"), "Body Mod"),
                    Node(BodyTextures[2], F("body_mask.tex"), "Body Mod"),
                ])]),
        ];
        (NeckSeamReport Report, NeckSeamFix Fix) Fixed(string texture, byte[] bytes, byte[]? face = null)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                [F("face.mdl")] = face ?? faceModel, [F("face.mtrl")] = FaceMaterial(), [F("body.mdl")] = bodyModel, [F("body.mtrl")] = BodyMaterial(),
                [F("face_base.tex")] = Texture(170, 140, 120, 255), [F("body_base.tex")] = Texture(170, 140, 120, 255),
                [F("face_norm.tex")] = Texture(128, 128, 255, 0), [F("body_norm.tex")] = Texture(128, 128, 255, 255),
                [F("face_mask.tex")] = Texture(160, 130, 150, 255), [F("body_mask.tex")] = Texture(160, 130, 150, 255),
                [F(texture)] = bytes,
            };
            var report = NeckSeamAnalyzer.Analyze(NeckSeamCapture.Capture(roots, path => files.GetValueOrDefault(path), null).Input);
            return (report, NeckSeamFixer.Build(report, new NeckSeamFixOptions(false, false, true)));
        }

        // The body's skin tone influence is lower on a quarter of the ring; averaged over the ring it is within 0.03 of the face's.
        var (local, localFix) = Fixed("body_norm.tex", Texture(32, x => (128, 128, (byte)(x is >= 10 and < 16 ? 235 : 255), 255)));
        var influenceLeft = local.TexturesToBlend.Contains(SkinMaterial.NormalSampler) ? localFix.After.SkinInfluence!.Value.MaxDifference : 1f;
        Require(influenceLeft < 0.01f,
            $"neck seam: a skin tone influence difference on one side of the neck is blended, though the ring's average hides it ({influenceLeft:0.000} left)");

        // The face is painted another colour around half of the neck, with a sharp edge.
        var (_, painted) = Fixed("face_base.tex", Texture(128, x => ((byte)(x < 64 ? 170 : 100), 140, 120, 255)));
        var colourLeft = painted.After.Diffuse!.Value.MaxDifference * 255;
        Require(colourLeft < 2f, $"neck seam: where the face's colour changes along the neck, the blend still meets the body ({colourLeft:0.0} of 255 left)");

        // A face with its colour baked in: uneven, low skin tone influence, which an added offset would push past white.
        var (_, baked) = Fixed("face_norm.tex", Texture(32, x => (128, 128, (byte)(x % 2 == 0 ? 0 : 100), 0)));
        Require(baked.After.SkinInfluence is { } influence && MathF.Abs(influence.Face - influence.Body) < 0.01f,
            $"neck seam: uneven skin tone influence reaches the body's at the seam ({baked.After.SkinInfluence?.Face:0.000} against {baked.After.SkinInfluence?.Body:0.000})");

        // One colour shrunk so far that a texel is as wide as the blend, as 16 × 16 is on a whole face: no texel lies near the seam.
        var (_, tiny) = Fixed("face_mask.tex", Texture(160, 90, 150, 255, 4));
        var roughnessLeft = tiny.After.Roughness!.Value.MaxDifference;
        Require(tiny.Textures.Single() is { Sampler: SkinMaterial.MaskSampler, Image: { Width: 1024, Height: 1024 } } && roughnessLeft < 0.01f,
            $"neck seam: a small texture grows before it is blended, and only the one that needs it ({roughnessLeft:0.000} left)");

        // The body's left and right have different colours; a mirrored face has one set of texels for both.
        var mirroredFace = Tube("/mt_c0801f0002_fac_a.mtrl", [1.40f, 1.425f, 1.45f], vStart: 0.2f, vEnd: 0.8f, split: true, mirrored: true);
        var twoSided = Texture(32, x => ((byte)(x < 16 ? 200 : 170), 140, 120, 255));
        Require(Fixed("body_base.tex", twoSided, mirroredFace).Report.MirroredSidesDiffer && !Fixed("body_base.tex", twoSided).Report.MirroredSidesDiffer &&
                Fixed("body_base.tex", Texture(200, 140, 120, 255), mirroredFace).Report is { MirroredSidesDiffer: false, TexturesDiffer: true },
            "neck seam: a mirrored face that needs another colour on each side says so; one with its own sides, or an even body, doesn't");
    }

    // ---- Names, store and backups ---------------------------------------------------------------------

    private static void CheckNames(string testRoot)
    {
        Require(PreviewModWriter.UniqueModName("Neck Seam Preview - Luci Xiv", name => name == "Neck Seam Preview - Luci Xiv") == "Neck Seam Preview - Luci Xiv (2)" &&
                PreviewModWriter.UniqueModName("a/b:c", _ => false) == "abc",
            "neck seam: mod names are made unique and stripped of characters a folder can't hold");
        Require(NeckSeamService.PreviewTexturePath("chara/x/--y.tex", "0011aabb") == "chara/x/--y_ns0011aabb.tex",
            "neck seam: preview textures sit next to the original with the preview's tag");

        var store = new NeckSeamPreviewStore(Path.Combine(testRoot, "NeckSeamStore"));
        var preview = new NeckSeamPreview
        {
            Id = Guid.NewGuid(), ModDirectory = "Neck Seam Preview - A", ModIdentifier = Guid.NewGuid(), CollectionId = Guid.NewGuid(),
            CollectionName = "Default", ActorName = "A", ObjectIndex = 0, Created = DateTimeOffset.UtcNow,
            Files =
            [
                new NeckSeamPreviewFile
                {
                    Kind = "material", GamePath = FaceMaterialPath, PreviewGamePath = FaceMaterialPath, PreviewRelativePath = "Files/" + FaceMaterialPath,
                    PreviewSha256 = "00", TextureRewrites = new(StringComparer.OrdinalIgnoreCase) { ["a_ns1.tex"] = "a.tex" },
                    Source = new NeckSeamSource
                    {
                        GamePath = FaceMaterialPath, ActualPath = @"C:\Mods\Skin\x.mtrl", State = ResourceSourceState.LoadedMod, ModName = "Skin",
                        ModDirectory = "Skin", RelativePath = "x.mtrl", Sha256 = "AB",
                    },
                },
            ],
        };
        store.Add(preview);
        var reloaded = new NeckSeamPreviewStore(Path.Combine(testRoot, "NeckSeamStore"));
        reloaded.Load();
        var file = reloaded.Previews.Single().Files.Single();
        Require(reloaded.LoadError.Length == 0 && file.Source.State == ResourceSourceState.LoadedMod && file.Source.IsModFile &&
                file.TextureRewrites["a_ns1.tex"] == "a.tex",
            "neck seam: previews survive a reload with their sources and texture path rewrites");
        reloaded.Remove(preview.Id);
        Require(reloaded.Previews.Count == 0, "neck seam: an applied or discarded preview is forgotten");

        var modFolder = Path.Combine(testRoot, "NeckSeamMod");
        Directory.CreateDirectory(modFolder);
        var target = Path.Combine(modFolder, "face.mtrl");
        File.WriteAllBytes(target, [1, 2, 3]);
        var backup = new ModelBackupStore(Path.Combine(testRoot, "NeckSeamBackups")).Create(target, "Skin Mod", "material/face.mtrl");
        Require(File.Exists(backup) && backup.EndsWith(".bak", StringComparison.Ordinal), "neck seam: materials can be backed up before they are overwritten");
    }
}
