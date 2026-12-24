using System.Numerics;

namespace InstantEdit.Services.NeckSeam;

/// <summary>
/// Puts a face model's neck connection table back after an export from Blender, which writes none: without it the game doesn't join
/// the body's edge to the face, and a crack opens at the neck. Dalamud-free.
/// </summary>
internal static class NeckMorphKeeper
{
    /// <summary> How far an entry may be from the exported vertex it belongs to, in metres. </summary>
    private const float Tolerance = 0.0001f;

    /// <summary>
    /// <paramref name="exported"/> with the neck table of <paramref name="original"/>, the model it was made from, its bones looked up by
    /// name. Null, for an export to be left as it is: it has a table, the original has none, a bone is missing from the exported model's
    /// first bone table, or an entry has no drawn LOD 0 vertex at its place any more (the neck edge was edited or the model rescaled).
    /// </summary>
    public static byte[]? Restore(byte[] exported, byte[] original)
    {
        var source = SkinModel.Read(original);
        if (source.NeckMorphs.Count == 0 || source.BoneTables.Count == 0)
            return null;
        var target = SkinModel.Read(exported);
        if (target.NeckMorphs.Count > 0 || target.BoneTables.Count == 0)
            return null;

        // Entries hold slots of the model's first bone table, which LOD 0 uses.
        int Slot(byte bone)
        {
            var table = source.BoneTables[0];
            if (bone >= table.Length)
                return -1;
            var name = source.Bones[table[bone]];
            return Array.FindIndex(target.BoneTables[0], index => string.Equals(target.Bones[index], name, StringComparison.Ordinal));
        }

        var drawn = target.Meshes.SelectMany(mesh => mesh.Triangles.Distinct().Select(vertex => mesh.Positions[vertex])).ToArray();
        var morphs = new List<NeckMorph>(source.NeckMorphs.Count);
        foreach (var morph in source.NeckMorphs)
        {
            int a = Slot(morph.BoneA), b = Slot(morph.BoneB);
            if (a is < 0 or > byte.MaxValue || b is < 0 or > byte.MaxValue ||
                !drawn.Any(position => Vector3.DistanceSquared(position, morph.Position) <= Tolerance * Tolerance))
                return null;
            morphs.Add(morph with { BoneA = (byte)a, BoneB = (byte)b });
        }
        var result = target.WithNeckMorphs(morphs);
        // Reads the tables again, so a file this got wrong is never exported.
        return SkinModel.Read(result).NeckMorphs.Count == morphs.Count ? result : null;
    }

    /// <summary> <see cref="Restore"/> on an exported file, which is replaced whole or not at all. Whether it was. </summary>
    public static bool RestoreFile(string exportedFile, byte[] original)
    {
        if (Restore(File.ReadAllBytes(exportedFile), original) is not { } restored)
            return false;
        var temporary = exportedFile + ".neck";
        File.WriteAllBytes(temporary, restored);
        File.Move(temporary, exportedFile, overwrite: true);
        return true;
    }
}
