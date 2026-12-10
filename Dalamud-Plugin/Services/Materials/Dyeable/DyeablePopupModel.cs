using System.Globalization;
using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary>
/// One line of the Make dyeable popup's part list. <see cref="Inside"/> and <see cref="Dye"/> are null when they don't apply, and
/// <see cref="Mask"/> is the name of the mask a part comes from.
/// </summary>
internal sealed record DyeablePartLine(int Pair, Vector3 FalseColour, Vector3 RowSrgb, string PairLabel, string Hex, string Share, string? Inside, string? Dye,
    string? Mask = null)
{
    /// <summary> What the line shows after its row colour: the mask's name for a mask part, else the colour's hex. </summary>
    public string Name => Mask ?? Hex;
}

/// <summary> One row of a dyeable diffuse's Part masks: the mask's file name, and whether the file is there. </summary>
internal sealed record DyeableMaskRow(string Name, bool Found);

internal enum DyeableNoteKind { ReplacesRows, MovesShader, WholeTexture, Merged }

/// <summary> A note under the popup's options; <see cref="Warning"/> false draws it as a hint. </summary>
internal sealed record DyeableNote(DyeableNoteKind Kind, string Text, bool Warning);

/// <summary> What the Make dyeable popup shows and the mask its apply step writes, without ImGui. </summary>
internal static class DyeablePopupModel
{
    /// <summary> One false colour per pair (sRGB, 0 to 1), for the Parts view and the list swatches. </summary>
    private static readonly Vector3[] FalseColours =
    [
        new(0.90f, 0.30f, 0.30f), new(0.30f, 0.60f, 0.95f), new(0.95f, 0.78f, 0.20f), new(0.35f, 0.80f, 0.45f),
        new(0.70f, 0.40f, 0.90f), new(0.95f, 0.55f, 0.20f), new(0.30f, 0.85f, 0.85f), new(0.95f, 0.45f, 0.70f),
        new(0.60f, 0.45f, 0.30f), new(0.65f, 0.85f, 0.30f), new(0.40f, 0.40f, 0.85f), new(0.85f, 0.85f, 0.85f),
        new(0.20f, 0.55f, 0.50f), new(0.80f, 0.60f, 0.55f), new(0.50f, 0.50f, 0.50f), new(0.95f, 0.90f, 0.55f),
    ];

    public static Vector3 FalseColour(int pair) => FalseColours[Math.Clamp(pair, 0, FalseColours.Length - 1)];

    /// <summary> The colour a part's rows get: its bright end with Keep shading, else its mean. </summary>
    public static Vector3 RowSrgb(DyeablePart part, bool keepShading) => keepShading ? part.BrightSrgb : part.MeanSrgb;

    public static IReadOnlyList<DyeablePartLine> Lines(DyeableAnalysis analysis, bool keepShading)
        => analysis.Parts.Select(part =>
        {
            var colour = RowSrgb(part, keepShading);
            return new DyeablePartLine(part.Pair, FalseColour(part.Pair), colour, $"Pair {part.Pair + 1}", Hex(colour), Share(part.Share),
                part.InsidePair is { } inside ? $"inside pair {inside + 1}" : null,
                part.DyeChannel >= 0 ? $"Dye {part.DyeChannel + 1}" : null, part.Mask);
        }).ToList();

    /// <summary> "1 part" or "N parts". </summary>
    public static string PartCount(int count) => count == 1 ? "1 part" : $"{count} parts";

    /// <summary> "1 mask" or "N masks". </summary>
    public static string MaskCount(int count) => count == 1 ? "1 mask" : $"{count} masks";

    /// <summary> A dyeable diffuse's Parts line: the part count, how many come from masks when any, and "shading kept" with Keep shading. </summary>
    public static string PartsLine(int parts, int fromMasks, bool keepShading)
        => PartCount(parts) + (fromMasks > 0 ? $" · {fromMasks} from masks" : string.Empty) + (keepShading ? " · shading kept" : string.Empty);

    /// <summary> The dye picks of a part mask, in <see cref="DyeablePick"/> order. </summary>
    public static readonly string[] PickLabels = ["Auto", "Dye 1", "Dye 2", "No dye"];

    public static string PickLabel(DyeablePick pick) => PickLabels[Math.Clamp((int)pick, 0, PickLabels.Length - 1)];

    /// <summary> The Part masks rows of a diffuse's mask files, in their order. </summary>
    public static IReadOnlyList<DyeableMaskRow> MaskRows(IEnumerable<string> paths, Func<string, bool> exists)
        => paths.Select(path => new DyeableMaskRow(Path.GetFileName(path), exists(path))).ToList();

    /// <summary>
    /// Which rows the old material shows where: from its index texture, or for characterlegacy without an Index slot from the
    /// normal map's alpha (<see cref="LegacyIndexTexture.FromNormal"/>), as that shader picks its rows. Null without a table that has rows.
    /// </summary>
    public static IndexUsage? OldUsage(DecodedTexture? index, DecodedTexture? legacyNormal, ColorTableKind kind)
    {
        if (kind is not (ColorTableKind.Dawntrail or ColorTableKind.Legacy))
            return null;
        if (index != null)
            return IndexUsageCalc.Compute(index, kind);
        return legacyNormal == null ? null : IndexUsageCalc.Compute(TextureDecoder.Decode(LegacyIndexTexture.FromNormal(legacyNormal), int.MaxValue), kind);
    }

    /// <summary> #RRGGBB of an sRGB colour with channels 0 to 1. </summary>
    public static string Hex(Vector3 srgb)
    {
        static int Byte(float c) => (int)MathF.Round(Math.Clamp(c, 0f, 1f) * 255f);
        return $"#{Byte(srgb.X):X2}{Byte(srgb.Y):X2}{Byte(srgb.Z):X2}";
    }

    /// <summary> A share from 0 to 1 as a percentage: whole numbers from 10 %, one decimal below. </summary>
    public static string Share(float share)
    {
        var percent = Math.Clamp(share, 0f, 1f) * 100f;
        return (percent >= 9.95f ? percent.ToString("0", CultureInfo.InvariantCulture) : percent.ToString("0.#", CultureInfo.InvariantCulture)) + "%";
    }

    /// <summary> The notes that apply, in the popup's order. </summary>
    public static IReadOnlyList<DyeableNote> Notes(bool hasTable, IndexUsage? oldUsage, bool legacyShader, DyeableAnalysis? analysis)
    {
        var notes = new List<DyeableNote>();
        if (hasTable && oldUsage != null && oldUsage.RowUsed.Any(used => used))
            notes.Add(new(DyeableNoteKind.ReplacesRows, "Replaces the colour rows.", true));
        if (legacyShader)
            notes.Add(new(DyeableNoteKind.MovesShader, "Switches the material to character.shpk.", true));
        if (analysis is { WholeTexture: true })
            notes.Add(new(DyeableNoteKind.WholeTexture, "No model on screen uses this material, so the whole texture is read.", false));
        if (analysis is { Merged: true })
            notes.Add(new(DyeableNoteKind.Merged, "Merged to 16 parts.", true));
        return notes;
    }

    /// <summary> The Parts view at the analysis's size: each texel in its pair's false colour. </summary>
    public static byte[] PartsImage(DyeableAnalysis analysis)
    {
        var bgra = new byte[analysis.Width * analysis.Height * 4];
        for (var i = 0; i < analysis.PairOfTexel.Length; i++)
            Store(bgra, i, FalseColour(analysis.PairOfTexel[i]));
        return bgra;
    }

    /// <summary> The Shading view: the mask factor as gray. </summary>
    public static byte[] ShadingImage(float[] factor)
    {
        var bgra = new byte[factor.Length * 4];
        for (var i = 0; i < factor.Length; i++)
            Store(bgra, i, new Vector3(factor[i]));
        return bgra;
    }

    /// <summary> The mask a material without one starts from: red and blue 255, green 128. </summary>
    public static DecodedTexture PlainMask(int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
            (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (255, 128, 255, 255);
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }

    /// <summary>
    /// The new mask file, or null when none is written (character.shpk without Keep shading). characterlegacy always gets one:
    /// its old mask converted (<see cref="LegacyConversion.MaskTexture"/>), then shaded with Keep shading (blue only,
    /// <see cref="DyeableTextures.ShadedMask"/>). A missing mask starts
    /// from <see cref="PlainMask"/> at the factor's size when it is shaded. A shaded mask smaller than the factor is enlarged to it
    /// first, so a small placeholder mask still carries the shading.
    /// </summary>
    public static byte[]? NewMask(DecodedTexture? oldMask, bool legacyShader, LegacyMaskKind kind, bool keepShading, float[] factor, int width, int height)
    {
        if (!keepShading)
            return legacyShader ? LegacyConversion.MaskTexture(kind, oldMask) : null;
        var start = oldMask == null ? PlainMask(width, height)
            : legacyShader ? TextureDecoder.Decode(LegacyConversion.MaskTexture(kind, oldMask), int.MaxValue)
            : oldMask;
        if (start.Width < width || start.Height < height)
            start = DyeableTextures.Enlarged(start, Math.Max(start.Width, width), Math.Max(start.Height, height));
        return DyeableTextures.ShadedMask(start, factor, width, height);
    }

    private static void Store(byte[] bgra, int texel, Vector3 srgb)
    {
        static byte Byte(float c) => (byte)MathF.Round(Math.Clamp(c, 0f, 1f) * 255f);
        bgra[texel * 4] = Byte(srgb.Z);
        bgra[texel * 4 + 1] = Byte(srgb.Y);
        bgra[texel * 4 + 2] = Byte(srgb.X);
        bgra[texel * 4 + 3] = 255;
    }
}
