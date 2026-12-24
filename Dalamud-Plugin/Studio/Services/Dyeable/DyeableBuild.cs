using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Stash;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace InstantEdit.Studio.Services;

/// <summary> A black-and-white image whose white texels become one dye part of a dyeable diffuse, and the dye it takes. </summary>
internal sealed record DyeableMaskSource(string Path, DyeablePick Dye);

/// <summary>
/// What a builder material's Make dyeable reads: its diffuse file, its settings, the models that draw it, its region
/// masks (null: none) and what was changed by hand in its parts (null: nothing).
/// </summary>
internal sealed record DyeableBuildSource(string DiffusePath, float Grouping, bool KeepShading, int MaterialIndex, IReadOnlyList<DyeableModelRef> Models,
    IReadOnlyList<DyeableMaskSource>? Masks = null, DyeableEdits? Edits = null)
{
    /// <summary> Every field as text, the models' links and written names included; compare sources by it, since the lists break record equality. </summary>
    public string Key() => $"{AnalysisKey()}|{KeepShading}";

    /// <summary> <see cref="Key"/> without Keep shading, which the analysis does not read. Masks and edits add to it only when there are any. </summary>
    internal string AnalysisKey()
        => string.Join("|", new[] { DyeableBuild.AnalysisVersion, DiffusePath, Grouping.ToString("R", CultureInfo.InvariantCulture), MaterialIndex.ToString(CultureInfo.InvariantCulture) }
            .Concat(Models.Select(m => $"{m.Path};{string.Join(",", m.Links)};{string.Join(",", m.Written)}"))
            .Concat((Masks ?? []).Select(m => $"mask;{m.Path};{m.Dye}"))
            .Concat(Edits is { } edits ? [$"edits;{edits.Key()}"] : []));
}

/// <summary> One diffuse's analysis: its parts, the mask factor per texel and its alpha per texel (null when every texel is opaque). </summary>
internal sealed record DyeableResult(DyeableAnalysis Analysis, float[] Shading, byte[]? Alpha);

/// <summary>
/// The builder's Make dyeable: a diffuse analysed once per version of its files, and what the build writes from it (the index,
/// the shaded mask, the material's table, the opacity for the normal).
/// </summary>
internal static class DyeableBuild
{
    /// <summary> A texture this size or smaller on either side is a placeholder. </summary>
    private const int PlaceholderSide = 16;

    /// <summary> Bumped when the way made normals are made changes, so old ones are not reused. </summary>
    private const string OpacityVersion = "1";

    /// <summary>
    /// Bumped when the analysis changes which texels go to which part (as 2bf25799 and aad98e7c did), so an index made
    /// before is never paired with a table made after.
    /// </summary>
    internal const string AnalysisVersion = "4";

    private static readonly object Gate = new();

    /// <summary> Whether each diffuse, by its stamp, is fully opaque, so a normal is not made for one without a cutout. </summary>
    private static readonly ConcurrentDictionary<string, bool> Opaque = new();

    /// <summary> The analyses kept, least recently used first, and the bytes they hold. </summary>
    private static readonly List<(string Key, DyeableResult Result)> Cache = [];
    private static long cachedBytes;

    /// <summary> How many bytes of analyses are kept before the least recently used go; tests lower it. </summary>
    internal static long Budget { get; set; } = 512L << 20;

    /// <summary>
    /// The diffuse's analysis, from the cache while the source and the write time and length of the diffuse, of every model
    /// file and of every mask file stay the same, so a model saved again with new UVs is analysed again. Null with why.
    /// </summary>
    public static DyeableResult? Analyze(DyeableBuildSource source, out string error)
    {
        error = string.Empty;
        var key = $"{source.AnalysisKey()}|{Stamps(source)}";
        lock (Gate)
        {
            if (Hit(key) is { } cached)
                return cached;
        }

        if (Read(source, out error) is not { } read)
            return null;
        var (diffuse, domain, masks) = read;
        var analysis = DyeableParts.Finish(DyeableParts.Split(diffuse, domain, DyeableParts.Tolerance(source.Grouping), masks), source.Edits);
        if (analysis.Parts.Count == 0)
        {
            error = NoParts;
            return null;
        }
        var result = new DyeableResult(analysis, DyeableTextures.ShadingFactor(diffuse, analysis), AlphaOf(diffuse));
        lock (Gate)
        {
            if (Hit(key) is { } made)
                return made; // made by another caller meanwhile
            Cache.Add((key, result));
            cachedBytes += SizeOf(result);
            while (cachedBytes > Budget && Cache.Count > 1)
            {
                cachedBytes -= SizeOf(Cache[0].Result);
                Cache.RemoveAt(0);
            }
        }
        return result;
    }

    /// <summary> Why a diffuse without any used texel has no analysis. </summary>
    internal const string NoParts = "the diffuse has no colour parts";

    /// <summary> What the parts are found from: the decoded diffuse, its UV islands (null: the whole texture) and its masks. Null with why. </summary>
    internal static (DecodedTexture Diffuse, int[]? Domain, IReadOnlyList<DyeablePartMask> Masks)? Read(DyeableBuildSource source, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(source.DiffusePath) || !File.Exists(source.DiffusePath))
        {
            error = $"diffuse not found ({source.DiffusePath})";
            return null;
        }
        DecodedTexture diffuse;
        try
        {
            diffuse = Decode(source.DiffusePath);
        }
        catch (Exception ex)
        {
            error = $"could not read the diffuse: {ex.Message}";
            return null;
        }

        var masks = new List<DyeablePartMask>();
        foreach (var mask in source.Masks ?? [])
        {
            if (MaskInside(mask.Path, diffuse.Width, diffuse.Height, out error) is not { } inside)
                return null;
            masks.Add(new DyeablePartMask(Path.GetFileNameWithoutExtension(mask.Path), inside, mask.Dye));
        }

        return (diffuse, DyeableDomain.Build(source.Models, source.MaterialIndex, diffuse.Width, diffuse.Height), masks);
    }

    /// <summary> Forgets every analysis. </summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Cache.Clear();
            cachedBytes = 0;
        }
        Opaque.Clear();
    }

    /// <summary>
    /// The source with the write time and length of its diffuse, of every model file and of every mask file: what the index, the mask and
    /// the material are made from, so a file saved again makes them again.
    /// </summary>
    public static string StampedKey(DyeableBuildSource source) => $"{source.Key()}|{Stamps(source)}";

    /// <summary> The report line of a material made dyeable. </summary>
    public static string Describe(DyeableResult result, string diffusePath)
        => $"made dyeable from {Path.GetFileName(diffusePath)}: {DyeablePopupModel.PartCount(result.Analysis.Parts.Count)}";

    /// <summary> The report line of a texture made from a dyeable diffuse: the index, the shaded mask or the normal with its opacity. </summary>
    public static string Note(TextureSlot tex, string diffusePath)
    {
        var diffuse = Path.GetFileName(diffusePath);
        return tex.Type switch
        {
            TextureType.Index => $"index made from {diffuse}",
            TextureType.Mask  => $"mask with shading from {diffuse}",
            _ => $"{(tex.UseWhiteDummy || string.IsNullOrWhiteSpace(tex.SourcePath) ? "flat normal" : Path.GetFileName(tex.SourcePath))} with opacity from {diffuse} in its blue channel",
        };
    }

    /// <summary>
    /// What a dyeable material's Mask slot writes: its own image (a placeholder or a folder of variants counts as none)
    /// with the diffuse's shading in its blue. Null with why.
    /// </summary>
    public static byte[]? MaskOf(TextureSlot mask, DyeableResult result, string? cacheDirectory, ShaderType shader, out string error)
    {
        error = string.Empty;
        DecodedTexture? own = null;
        bool madeMask = mask.UseMadeMask && mask.Type == TextureType.Mask;
        if (!mask.UseWhiteDummy && !mask.UseVariants && (madeMask || !string.IsNullOrWhiteSpace(mask.SourcePath)))
        {
            if (!madeMask && !File.Exists(mask.SourcePath))
            {
                error = $"file not found ({mask.SourcePath})";
                return null;
            }
            if (AlphaNormal.SourceOf(mask, cacheDirectory, out error, out _, shader) is not { } path)
                return null;
            try
            {
                own = Decode(path);
            }
            catch (Exception ex)
            {
                error = $"could not read the mask: {ex.Message}";
                return null;
            }
        }
        return MaskTex(result, own);
    }

    /// <summary>
    /// The image a dyeable material's normal converts from when its diffuse is not fully opaque: the slot's normal, its
    /// green flipped as the slot says (a flat normal for a placeholder), with the diffuse's alpha times
    /// <paramref name="opacityScale"/> in its blue (see <see cref="WithOpacity(DecodedTexture?, DyeableResult)"/>). Saved
    /// beside the other made normals and named after its sources, so it is made once and converted like any image.
    /// Null when the diffuse is fully opaque (the normal is taken as it is); null with why when it fails.
    /// </summary>
    public static string? OpacityNormal(TextureSlot normal, string diffusePath, string? cacheDirectory, float opacityScale, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(diffusePath) || !File.Exists(diffusePath))
        {
            error = $"diffuse not found ({diffusePath})";
            return null;
        }
        var diffuseKey = TextureCache.KeyFor(diffusePath);
        if (Opaque.TryGetValue(diffuseKey, out var opaque) && opaque)
            return null;

        string? normalPath = null;
        if (!normal.UseWhiteDummy && !string.IsNullOrWhiteSpace(normal.SourcePath))
        {
            if (!File.Exists(normal.SourcePath))
            {
                error = $"file not found ({normal.SourcePath})";
                return null;
            }
            if (NormalGreen.SourceOf(normal, cacheDirectory, out error) is not { } taken)
                return null;
            normalPath = taken;
        }

        // Not GameNormal.Solid's folder or path: that would make the blue solid again where the cutout is small.
        var folder = Path.Combine(string.IsNullOrWhiteSpace(cacheDirectory) ? Path.GetTempPath() : cacheDirectory, "alpha-normals");
        var made = Path.Combine(folder, $"{TextureCache.KeyForGenerated("dyeable", normalPath == null ? "flat" : TextureCache.KeyFor(normalPath), diffuseKey,
            opacityScale.ToString("R", CultureInfo.InvariantCulture), OpacityVersion)}.png");
        if (File.Exists(made))
            return AlphaNormal.Reused(made);
        try
        {
            var diffuse = Decode(diffusePath);
            var alpha = AlphaOf(diffuse);
            Opaque[diffuseKey] = alpha == null;
            if (alpha == null)
                return null;
            var texture = WithOpacity(normalPath == null ? null : Decode(normalPath), alpha, diffuse.Width, diffuse.Height);
            if (opacityScale != 1f)
                for (var i = 0; i < texture.Width * texture.Height; i++)
                    texture.Bgra[i * 4] = (byte)Math.Clamp((int)MathF.Round(texture.Bgra[i * 4] * opacityScale), 0, 255);

            Directory.CreateDirectory(folder);
            using var bgra = Image.LoadPixelData<Bgra32>(texture.Bgra, texture.Width, texture.Height);
            using var image = bgra.CloneAs<Rgba32>();
            image.Metadata.GetPngMetadata().ColorType = PngColorType.RgbWithAlpha;
            image.Metadata.GetPngMetadata().BitDepth  = PngBitDepth.Bit8;
            AlphaNormal.Save(image, made);
            AlphaNormal.Prune(folder);
            return made;
        }
        catch (Exception ex)
        {
            error = $"could not put the diffuse's alpha into the normal: {ex.Message}";
            return null;
        }
    }

    /// <summary> The bytes an analysis holds. </summary>
    internal static long SizeOf(DyeableResult result)
        => 4L * result.Analysis.PairOfTexel.Length + 4L * result.Shading.Length + (result.Alpha?.Length ?? 0);

    /// <summary> The index texture: one row pair per part. </summary>
    public static byte[] IndexTex(DyeableResult result) => DyeableTextures.IndexTexture(result.Analysis);

    /// <summary> The mask with the diffuse's shading in its blue: <paramref name="ownMask"/>, or the plain mask when there is none or a placeholder. </summary>
    public static byte[] MaskTex(DyeableResult result, DecodedTexture? ownMask)
        => DyeablePopupModel.NewMask(ownMask == null || IsPlaceholder(ownMask) ? null : ownMask, legacyShader: false, LegacyMaskKind.Multi,
            keepShading: true, result.Shading, result.Analysis.Width, result.Analysis.Height)!;

    /// <summary> The material with each part's row pair in its colour table, the two largest dyeable. </summary>
    public static byte[] Material(byte[] patchedMtrl, DyeableResult result, bool keepShading)
    {
        var doc = MaterialDocument.From(MtrlReader.Read(patchedMtrl));
        var table = DyeableConversion.Table(DyeableConversion.SourceTable(doc), null, result.Analysis, keepShading, DyeableConversion.DefaultTemplate);
        return doc.WithTable(table).Write();
    }

    /// <summary> Whether any texel of the diffuse is not fully opaque. </summary>
    public static bool HasCutout(DyeableResult result) => result.Alpha != null;

    /// <summary>
    /// The normal with blue set to the diffuse's alpha, both at the larger size of the two and sampled bilinearly, so thin cutouts
    /// survive a smaller normal. Without a normal, or with a placeholder, a flat normal at the diffuse's size.
    /// </summary>
    public static DecodedTexture WithOpacity(DecodedTexture? normal, DyeableResult result)
        => WithOpacity(normal, result.Alpha, result.Analysis.Width, result.Analysis.Height);

    private static DecodedTexture WithOpacity(DecodedTexture? normal, byte[]? diffuseAlpha, int diffuseWidth, int diffuseHeight)
    {
        var start = normal == null || IsPlaceholder(normal) ? FlatNormal(diffuseWidth, diffuseHeight) : normal;
        int width = Math.Max(start.Width, diffuseWidth), height = Math.Max(start.Height, diffuseHeight);
        var bgra = start.Width == width && start.Height == height ? (byte[])start.Bgra.Clone() : DyeableTextures.Enlarged(start, width, height).Bgra;
        if (diffuseAlpha is { } alpha)
        {
            // the alpha in a texture's alpha channel, so it is enlarged like the normal
            var alphaTexture = new DecodedTexture(new byte[alpha.Length * 4], diffuseWidth, diffuseHeight, diffuseWidth, diffuseHeight, 0, 1);
            for (var i = 0; i < alpha.Length; i++)
                alphaTexture.Bgra[i * 4 + 3] = alpha[i];
            var sized = diffuseWidth == width && diffuseHeight == height ? alphaTexture : DyeableTextures.Enlarged(alphaTexture, width, height);
            for (var i = 0; i < width * height; i++)
                bgra[i * 4] = sized.Bgra[i * 4 + 3];
        }
        else
        {
            for (var i = 0; i < width * height; i++)
                bgra[i * 4] = 255;
        }
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }

    /// <summary> The cached analysis under the key, moved to the most recently used end. Call under <see cref="Gate"/>. </summary>
    private static DyeableResult? Hit(string key)
    {
        var index = Cache.FindIndex(entry => entry.Key == key);
        if (index < 0)
            return null;
        var entry = Cache[index];
        Cache.RemoveAt(index);
        Cache.Add(entry);
        return entry.Result;
    }

    /// <summary> The alpha per texel, or null when every texel is opaque. </summary>
    private static byte[]? AlphaOf(DecodedTexture diffuse)
    {
        var alpha = new byte[diffuse.Width * diffuse.Height];
        var cutout = false;
        for (var i = 0; i < alpha.Length; i++)
        {
            alpha[i] = diffuse.Bgra[i * 4 + 3];
            cutout |= alpha[i] < 255;
        }
        return cutout ? alpha : null;
    }

    /// <summary> Any image a slot takes, as BGRA at full size. </summary>
    internal static DecodedTexture Decode(string path)
    {
        using var image = AlphaNormal.Load(path);
        var bgra = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(bgra);
        for (var i = 0; i < bgra.Length; i += 4)
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
        return new DecodedTexture(bgra, image.Width, image.Height, image.Width, image.Height, 0, 1);
    }

    /// <summary>
    /// Which texels of a black-and-white mask image are inside, at the diffuse's size (resized to it when it differs): luma times
    /// alpha / 255 at least 128, as an alpha map is read. Null with why when the file is missing or can't be read.
    /// </summary>
    internal static bool[]? MaskInside(string path, int width, int height, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"mask not found ({path})";
            return null;
        }
        DecodedTexture image;
        try
        {
            image = Decode(path);
        }
        catch (Exception ex)
        {
            error = $"could not read the mask {Path.GetFileName(path)}: {ex.Message}";
            return null;
        }
        return MaskInside(image, width, height);
    }

    /// <summary> <see cref="MaskInside(string, int, int, out string)"/> of a mask image already read. </summary>
    internal static bool[] MaskInside(DecodedTexture image, int width, int height)
    {
        if (image.Width != width || image.Height != height)
            image = DyeableTextures.Enlarged(image, width, height);
        var inside = new bool[width * height];
        for (var i = 0; i < inside.Length; i++)
        {
            var luma = 0.299f * image.Bgra[i * 4 + 2] + 0.587f * image.Bgra[i * 4 + 1] + 0.114f * image.Bgra[i * 4];
            inside[i] = luma * image.Bgra[i * 4 + 3] / 255f >= 128f;
        }
        return inside;
    }

    private static bool IsPlaceholder(DecodedTexture texture) => texture.Width <= PlaceholderSide || texture.Height <= PlaceholderSide;

    private static DecodedTexture FlatNormal(int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
            (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (255, 128, 128, 255);
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }

    private static string Stamps(DyeableBuildSource source)
        => string.Join("|", new[] { Stamp(source.DiffusePath) }.Concat(source.Models.Select(m => Stamp(m.Path))).Concat((source.Masks ?? []).Select(m => Stamp(m.Path))));

    private static string Stamp(string path) => ModelStamp.Of(path) is { } stamp
        ? $"{stamp.WrittenUtc.Ticks.ToString(CultureInfo.InvariantCulture)}:{stamp.Length.ToString(CultureInfo.InvariantCulture)}"
        : "none";
}
