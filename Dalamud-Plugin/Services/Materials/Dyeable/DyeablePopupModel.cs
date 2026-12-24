using System.Globalization;
using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary>
/// One line of the Make dyeable popup's part list. <see cref="Inside"/> and <see cref="Dye"/> are null when they don't apply, and
/// <see cref="Mask"/> is the name of the mask a part comes from.
/// </summary>
internal sealed record DyeablePartLine(int Pair, Vector3 FalseColour, Vector3 RowSrgb, string PairLabel, string Hex, string Share, string? Inside, string? Dye,
    string? Mask = null, bool Edited = false)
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
                part.DyeChannel >= 0 ? $"Dye {part.DyeChannel + 1}" : null, part.Mask, part.Edited);
        }).ToList();

    /// <summary> "1 part" or "N parts". </summary>
    public static string PartCount(int count) => count == 1 ? "1 part" : $"{count} parts";

    /// <summary> "1 mask" or "N masks". </summary>
    public static string MaskCount(int count) => count == 1 ? "1 mask" : $"{count} masks";

    /// <summary> A dyeable diffuse's Parts line: the part count, how many come from masks when any, "edited" once changed by hand,
    /// and "shading kept" with Keep shading. </summary>
    public static string PartsLine(int parts, int fromMasks, bool keepShading, bool edited = false)
        => PartCount(parts) + (fromMasks > 0 ? $" · {fromMasks} from masks" : string.Empty) + (edited ? " · edited" : string.Empty) + (keepShading ? " · shading kept" : string.Empty);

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

    /// <summary> What the Parts view shows where nothing is used. </summary>
    private static readonly Vector3 Unused = new(0.07f, 0.075f, 0.09f);

    /// <summary> The Parts view at the analysis's size: each texel in its pair's false colour, with a preview's unused texels dark. </summary>
    public static byte[] PartsImage(DyeableAnalysis analysis)
    {
        var bgra = new byte[analysis.Width * analysis.Height * 4];
        for (var i = 0; i < analysis.PairOfTexel.Length; i++)
            Store(bgra, i, analysis.Map is { } map && map.IdOf[i] < 0 ? Unused : FalseColour(analysis.PairOfTexel[i]));
        return bgra;
    }

    /// <summary> What the selection line says: the whole part or how many areas, and their share. </summary>
    public static string SelectionLine(DyeableSelection selection)
        => !selection.Any ? "Nothing selected"
            : $"{(selection.Whole is { } pair ? $"Pair {pair + 1}" : selection.Areas == 1 ? "1 area" : $"{selection.Areas} areas")} · {Share(selection.Share)}";

    /// <summary>
    /// The overlay over a picture drawn <paramref name="width"/> by <paramref name="height"/> pixels that shows the texture from
    /// (<paramref name="u0"/>, <paramref name="v0"/>) over <paramref name="span"/> of its sides: a white line with a dark one outside it
    /// around the selection, and every part but <paramref name="lit"/>'s darkened (null: none). BGRA.
    /// </summary>
    public static byte[] Overlay(DyeableEditing editing, int? lit, int width, int height, float u0, float v0, float span)
    {
        var bgra = new byte[width * height * 4];
        if (editing.View is not { } view)
            return bgra;
        var map = view.Map;
        var litId = lit is { } pair ? map.IdOfPair[pair] : -1;
        var column = new int[width];
        for (var x = 0; x < width; x++)
            column[x] = Math.Clamp((int)((u0 + (x + 0.5f) / width * span) * map.Width), 0, map.Width - 1);
        var texelOf = new int[width * height];
        var picked = new bool[width * height];
        for (var y = 0; y < height; y++)
        {
            var row = Math.Clamp((int)((v0 + (y + 0.5f) / height * span) * map.Height), 0, map.Height - 1) * map.Width;
            for (var x = 0; x < width; x++)
            {
                texelOf[y * width + x] = row + column[x];
                picked[y * width + x] = editing.IsPicked(row + column[x]);
            }
        }
        // the line: within two pixels of an unselected one; its dark edge: one pixel outside the selection
        var any = editing.Selection.Any;
        var line = any ? Near(picked, false, 2, width, height) : picked;
        var rim = any ? Near(picked, true, 1, width, height) : picked;
        for (var i = 0; i < texelOf.Length; i++)
        {
            if (any && (picked[i] ? line[i] : rim[i]))
            {
                var white = picked[i] ? (byte)255 : (byte)0;
                (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (white, white, white, 255);
            }
            else if (litId >= 0 && map.IdOf[texelOf[i]] != litId)
                (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (16, 13, 12, 184);
        }
        return bgra;
    }

    /// <summary> The pixels with one that is <paramref name="value"/> within <paramref name="reach"/> pixels, across and down. </summary>
    private static bool[] Near(bool[] flags, bool value, int reach, int width, int height)
    {
        var across = new bool[flags.Length];
        var near = new bool[flags.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (flags[y * width + x] == value)
                    for (var to = Math.Max(0, x - reach); to <= Math.Min(width - 1, x + reach); to++)
                        across[y * width + to] = true;
        for (var y = 0; y < height; y++)
            for (var from = Math.Max(0, y - reach); from <= Math.Min(height - 1, y + reach); from++)
                for (var x = 0; x < width; x++)
                    near[y * width + x] |= across[from * width + x];
        return near;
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
