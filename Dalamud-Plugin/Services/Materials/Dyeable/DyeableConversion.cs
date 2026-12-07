namespace InstantEdit.Services.Materials;

/// <summary>
/// Turns a character material in Compatibility mode (it reads a diffuse texture) into a native Dawntrail one:
/// a row pair per colour part of the diffuse, the two largest parts dyeable, an index (and mask) slot instead of the diffuse.
/// </summary>
internal static class DyeableConversion
{
    public const uint TextureModeKey = 0xB616DC5A;
    public const uint Compatibility = 0x600EF9DF;
    public const uint MultiMaterial = 0x5CC605B5;
    public const uint DiffuseSampler = 0x115306BE;

    /// <summary>The dye template for new dye rows when the old table has none: the stainingtemplate_gud.stm id vanilla Dawntrail
    /// gear uses most. character.shpk dyes only with these ids (1100 to 1612; measured in game, a legacy 200 dyes nothing).</summary>
    internal const int DefaultTemplate = 1200;

    public static bool CanConvert(MaterialDocument doc)
        => doc.Editable
           && doc.Table is not { Kind: ColorTableKind.Opaque }
           && doc.Slots.Any(s => s.SamplerId == DiffuseSampler && s.Path.Length > 0)
           && (LegacyConversion.IsLegacyShader(doc.ShaderPackage) || DrawsDiffuse(doc));

    /// <summary>Whether the package draws the diffuse: it declares the sampler and the material is in Compatibility mode (a missing key
    /// counts as the package's default).</summary>
    private static bool DrawsDiffuse(MaterialDocument doc)
        => ShaderPackages.Get(doc.ShaderPackage) is { SamplesColorTable: true } facts && facts.DeclaresSampler(DiffuseSampler)
           && (doc.KeyValue(TextureModeKey) ?? facts.Key(TextureModeKey)?.Default) == Compatibility;

    /// <summary>
    /// The material's table as <see cref="Table"/> should read it: a 32-row table on characterlegacy.shpk converted to
    /// character.shpk's meanings (a 16-row one is converted by <see cref="ColorTable.ToDawntrail(bool)"/>), else the table as it is.
    /// </summary>
    internal static ColorTable? SourceTable(MaterialDocument doc)
        => LegacyConversion.IsLegacyShader(doc.ShaderPackage) && doc.Table is { Kind: ColorTableKind.Dawntrail } table
            ? LegacyConversion.TableToCharacter(table)
            : doc.Table;

    /// <summary>The most common template among the old dye rows that dye the diffuse, else <paramref name="fallback"/>. A legacy id
    /// t becomes t + 1000, as <see cref="LegacyConversion.DyeToCharacter"/> maps it.</summary>
    public static int Template(ColorTable? old, int fallback)
    {
        var dye = old?.Kind switch
        {
            ColorTableKind.Dawntrail => old.Dye,
            ColorTableKind.Legacy => old.ToDawntrail().Dye,
            _ => null,
        };
        var template = dye?.Where(row => (row.Flags & 0x1) != 0).GroupBy(row => row.Template)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key)
            .Select(group => (int?)group.Key).FirstOrDefault() ?? fallback;
        return template is > 0 and < 1000 ? template + 1000 : template;
    }

    /// <summary>
    /// The new table: each part's pair holds the old row its texels showed most (from <paramref name="oldUsage"/>, else the
    /// default row) with the part's colour times that row's diffuse as diffuse, since Compatibility mode multiplies the texture
    /// by it (measured, plan Task 1). Pairs without a part keep their rows. <paramref name="domain"/> (the UV island per texel at the
    /// analysis's size, -1: unused) keeps the padding out of the old row's count; null counts every texel.
    /// </summary>
    public static ColorTable Table(ColorTable? old, IndexUsage? oldUsage, DyeableAnalysis analysis, bool keepShading, int template, int[]? domain = null)
    {
        var start = old is { Kind: ColorTableKind.Dawntrail or ColorTableKind.Legacy } ? old.ToDawntrail() : ColorTable.NewDawntrail(true);
        var table = start.WithDyeTable(true);
        var source = table.Rows.ToArray();
        var dye = table.Dye!;
        // a 16-row read numbers legacy rows, and ToDawntrail puts legacy row p into rows 2p and 2p + 1
        var rowScale = oldUsage?.RowShare.Length == ColorTable.LegacyRowCount ? 2 : 1;
        foreach (var part in analysis.Parts)
        {
            var sourceRow = old != null && oldUsage != null ? MostShownRow(oldUsage, analysis, part.Pair, domain) * rowScale : null;
            var baseRow = sourceRow is { } r && r < source.Length ? source[r] : DtColorRow.Default;
            var row = baseRow with { Diffuse = DyeableColour.SrgbToRow(keepShading ? part.BrightSrgb : part.MeanSrgb) * baseRow.Diffuse };
            var dyeRow = part.DyeChannel < 0 ? new DtDyeRow(0) : new DtDyeRow(0).WithFlags(0x1).WithTemplate(template).WithChannel(part.DyeChannel);
            for (var i = 2 * part.Pair; i <= 2 * part.Pair + 1; i++)
            {
                table.Rows[i] = row;
                dye[i] = dyeRow;
            }
        }
        return table;
    }

    /// <summary>The row the old index shows most under the texels of <paramref name="pair"/> inside the domain (all of them when the
    /// pair has none there), positions scaled between the two sizes.</summary>
    private static int? MostShownRow(IndexUsage usage, DyeableAnalysis analysis, int pair, int[]? domain)
    {
        if (usage.Width <= 0 || usage.Height <= 0 || usage.RowOfTexel.Length != usage.Width * usage.Height)
            return null;
        if (domain != null && domain.Length != analysis.PairOfTexel.Length)
            domain = null;
        var inDomain = new int[ColorTable.DtRowCount];
        var all = new int[ColorTable.DtRowCount];
        for (var y = 0; y < analysis.Height; y++)
        {
            var uy = (int)((long)y * usage.Height / analysis.Height);
            for (var x = 0; x < analysis.Width; x++)
            {
                var i = y * analysis.Width + x;
                if (analysis.PairOfTexel[i] != pair)
                    continue;
                var row = usage.RowOfTexel[uy * usage.Width + (int)((long)x * usage.Width / analysis.Width)];
                if (row >= all.Length)
                    continue;
                all[row]++;
                if (domain == null || domain[i] >= 0)
                    inDomain[row]++;
            }
        }
        var counts = inDomain.Any(c => c > 0) ? inDomain : all;
        var best = 0;
        for (var r = 1; r < counts.Length; r++)
            if (counts[r] > counts[best])
                best = r;
        return counts[best] > 0 ? best : null;
    }

    /// <summary>The material with the new table on character.shpk in Multi Material mode, the diffuse slot gone and the index (and mask) set.</summary>
    public static MaterialDocument Apply(MaterialDocument doc, ColorTable table, string indexPath, string? maskPath)
    {
        if (LegacyConversion.IsLegacyShader(doc.ShaderPackage))
            doc = LegacyConversion.ToCharacter(doc, maskPath, indexPath).Doc;
        doc = doc.WithTable(table).WithKey(TextureModeKey, MultiMaterial);
        for (var slot = FindSlot(doc, DiffuseSampler); slot >= 0; slot = FindSlot(doc, DiffuseSampler))
            doc = doc.WithoutSlot(slot);
        doc = WithSlotPath(doc, LegacyConversion.IndexSampler, indexPath);
        if (maskPath != null)
            doc = WithSlotPath(doc, LegacyConversion.MaskSampler, maskPath);
        return doc;
    }

    private static int FindSlot(MaterialDocument doc, uint sampler) => doc.Slots.ToList().FindIndex(s => s.SamplerId == sampler);

    private static MaterialDocument WithSlotPath(MaterialDocument doc, uint sampler, string path)
    {
        var slot = FindSlot(doc, sampler);
        return slot < 0 ? doc.WithAddedSlot(sampler, path) : doc.WithSlot(slot, doc.Slots[slot] with { Path = path });
    }
}
