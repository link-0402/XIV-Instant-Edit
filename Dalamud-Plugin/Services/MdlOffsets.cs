using System.Buffers.Binary;

namespace InstantEdit.Services;

/// <summary> The absolute offsets to a model file's geometry, for writers that move it. Dalamud-free. </summary>
internal static class MdlOffsets
{
    private const int LodSize = 60;

    /// <summary>
    /// Puts each of the 15 offsets through <paramref name="map"/>: the vertex and index offsets of the three LODs in the file header, and their edge
    /// geometry, vertex and index data offsets in the LOD table at <paramref name="lodTable"/>. 0 means none and stays. Both always hold
    /// three LODs, and a model with fewer can still hold non-zero offsets for the rest (the end of LOD 0's index data), which must keep pointing there.
    /// </summary>
    public static void Move(byte[] model, int lodTable, Func<uint, uint> map)
    {
        for (var lod = 0; lod < 3; lod++)
        {
            Move(16 + lod * 4);
            Move(28 + lod * 4);
            var at = lodTable + lod * LodSize;
            Move(at + 32);
            Move(at + 52);
            Move(at + 56);
        }

        void Move(int at)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(at));
            if (value != 0)
                BinaryPrimitives.WriteUInt32LittleEndian(model.AsSpan(at), map(value));
        }
    }
}
