using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Services;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Ui;
using PenumbraTextureType = Penumbra.Api.Enums.TextureType;
using TextureType = InstantEdit.Studio.Models.TextureType;

namespace InstantEdit.Studio.Services;

/// <summary>What Auto wrote a texture as: the .tex, its format, and why it stayed uncompressed (empty when it was compressed).</summary>
internal sealed record AutoCompressionResult(byte[] Tex, TextureCompression Format, string Kept);

/// <summary>
/// Picks a new texture's format the way Optimize textures does: Penumbra encodes the image (BC5 for
/// an index map, BC7 otherwise) and <see cref="CompressionCheck"/> compares what the texture's
/// shaders read against the uncompressed image. An encode that passes is used; one that would change
/// how the texture looks leaves it uncompressed. Dalamud-free; Penumbra comes in through <see cref="TexConvert"/>.
/// </summary>
internal static class AutoCompression
{
    /// <summary>How a material of <paramref name="shader"/> reads a slot's texture: from its template material when there is one.</summary>
    /// <param name="translucent">The material is written Translucent whatever its template says (see <see cref="MaterialSetup.Translucent"/>).</param>
    public static IReadOnlyList<TextureUse> UsesFor(TextureType type, ShaderType shader, MtrlInfo? material, bool translucent = false)
        => UsesFor(ReadingOf(type, shader, material, translucent));

    /// <summary>What a save keeps of <see cref="UsesFor(TextureType, ShaderType, MtrlInfo?, bool)"/>'s material, so its textures are judged as a build judges them.</summary>
    public static TextureReading ReadingOf(TextureType type, ShaderType shader, MtrlInfo? material, bool translucent)
    {
        var package = material is { ShaderPackageName.Length: > 0 } ? material.ShaderPackageName : ShaderInfo.ShaderPackName(shader);
        if (material is not { ShaderDataParsed: true })
            return new TextureReading { Type = type, ShaderPackage = package };
        var (threshold, flagged) = Transparency(material);
        return new TextureReading { Type = type, ShaderPackage = package, AlphaThreshold = threshold, Translucent = flagged || translucent };
    }

    /// <summary>The uses of a reading a save kept.</summary>
    public static IReadOnlyList<TextureUse> UsesFor(TextureReading reading)
        => reading.AlphaThreshold is { } threshold
            ? new[] { new TextureUse { Role = RoleOf(reading.Type), ShaderPackage = reading.ShaderPackage, AlphaThreshold = threshold, Translucent = reading.Translucent } }
            : TextureUse.Unknown(RoleOf(reading.Type), reading.ShaderPackage);

    /// <summary>A material's alpha cutoff (g_AlphaThreshold), 0 when it has none or isn't read.</summary>
    public static float AlphaThreshold(MtrlInfo? material) => material is { ShaderDataParsed: true } ? Transparency(material).Threshold : 0f;

    /// <summary>
    /// How an image replacing the texture at <paramref name="gamePath"/> is read, when its materials
    /// are not looked at: the role from its path, the shader its kind of model uses (<see cref="TextureUse.PackageFor"/>).
    /// </summary>
    public static IReadOnlyList<TextureUse> UsesFor(string gamePath, string sourcePath)
    {
        var path = PathNormalizer.GamePath(gamePath);
        var role = TextureRoleClassifier.Classify(InstantEdit.Ui.ResourceKinds.Texture, null, path, sourcePath);
        return TextureUse.Unknown(role, TextureUse.PackageFor(path));
    }

    /// <summary>What a set of uses is cached and planned under: a change to any of them, to the check or to how its mipmaps are made encodes the texture again.</summary>
    public static string KeyOf(IReadOnlyList<TextureUse> uses)
        => $"check{CompressionCheck.Version}:" + string.Join(";", uses.Select(u => $"{u.Role}/{u.ShaderPackage}/{u.AlphaThreshold:R}/{u.Translucent}")) + MipChain.KeyOf(uses);

    /// <summary>
    /// Has Penumbra convert the image to an uncompressed .tex with a mip chain (made here when the uses
    /// need more than plain averages, see <see cref="MipChain"/>), then encodes and checks that. Throws
    /// when Penumbra can't convert it; the caller decides what to write then.
    /// </summary>
    public static AutoCompressionResult Encode(string input, IReadOnlyList<TextureUse> uses, TexConvert convert, CancellationToken token)
    {
        var work = Path.Combine(Path.GetTempPath(), "InstantEdit", "auto-compression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Task? inFlight = null;
        // Each conversion stops waiting when the token does; Penumbra's own work runs on.
        var penumbra = convert;
        TexConvert watched = (source, output, type, mipMaps) =>
        {
            var task = penumbra(source, output, type, mipMaps);
            inFlight = task;
            return task.WaitAsync(token);
        };
        try
        {
            var plainPath = Path.Combine(work, "source.tex");
            watched(input, plainPath, PenumbraTextureType.RgbaTex, true).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            var plain = TextureFiles.NormalizeMipOffsets(File.ReadAllBytes(plainPath));
            if (MipChain.HasOwnFilter(uses) && !TextureSources.HasFullChain(input))
            {
                var (pixels, width, height) = TextureCost.TopLevelBgra(plain);
                plain = TextureFiles.BgraTexWithMips(pixels, width, height, uses);
            }
            var info = TextureCost.Read(plain) ?? throw new InvalidDataException("Penumbra wrote a texture this plugin can't read.");
            var result = VerifiedEncode.RunAsync(new VerifiedEncodeRequest(plain, info, uses, null, null, AllowSingleColor: false), watched, work, token)
                .GetAwaiter().GetResult();
            return result.Outcome switch
            {
                VerifiedEncodeOutcome.Encoded     => new(result.Encoded!, result.Target == TextureCost.Bc5 ? TextureCompression.Bc5 : TextureCompression.Bc7, string.Empty),
                VerifiedEncodeOutcome.FailedCheck => new(plain, TextureCompression.None, result.Check!.Problem),
                _                                 => new(plain, TextureCompression.None, NotCompressibleReason(info)),
            };
        }
        finally
        {
            // A conversion a stop left running still writes into the folder: delete it once that ends.
            if (inFlight is { IsCompleted: false } pending)
                pending.ContinueWith(_ => DeleteWork(work), TaskScheduler.Default);
            else
                DeleteWork(work);
        }
    }

    private static void DeleteWork(string work)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a temp folder that outlives us is harmless */ }
    }

    /// <summary>Why a texture Penumbra could not compress stayed uncompressed.</summary>
    private static string NotCompressibleReason(TexInfo info)
        => Math.Max(info.Width, info.Height) > TextureFiles.MaxDimension
            ? $"larger than {TextureFiles.MaxDimension} pixels"
            : "too small or an odd size to compress";

    /// <summary>
    /// Why a cached Auto texture of this header stayed uncompressed: what the first encode said, as
    /// far as the file tells it (a texture that could be compressed failed the check).
    /// </summary>
    public static string KeptReason(ReadOnlySpan<byte> head)
        => TextureCost.Read(head) is not { } info || FormatOf(head) != TextureCompression.None ? string.Empty
            : CompressionCapture.Compressible(info) ? "compression would change how it looks"
            : NotCompressibleReason(info);

    /// <summary>The format a .tex was written in, from its header: what a cached Auto texture came out as.</summary>
    public static TextureCompression FormatOf(ReadOnlySpan<byte> head)
        => TextureCost.Read(head)?.Format switch
        {
            TextureCost.Bc7 => TextureCompression.Bc7,
            TextureCost.Bc5 => TextureCompression.Bc5,
            _               => TextureCompression.None,
        };

    /// <summary>The report line for a texture Auto wrote.</summary>
    public static string Describe(string sourceName, TextureCompression format, string kept, string reused)
    {
        var how = format switch
        {
            TextureCompression.Bc7 => "BC7 (Auto)",
            TextureCompression.Bc5 => "BC5 (Auto)",
            _ when kept.Length > 0 => $"uncompressed (Auto: {kept})",
            _                      => "uncompressed (Auto)",
        };
        return $"{sourceName}, {how}{reused}";
    }

    private static (float Threshold, bool Translucent) Transparency(MtrlInfo material)
    {
        var threshold = 0f;
        if (material.Constants.FirstOrDefault(c => c.Id == TextureUse.AlphaThresholdConstant) is { Size: >= 4 } constant
            && constant.Offset + 4 <= material.ShaderValues.Length)
            threshold = BitConverter.ToSingle(material.ShaderValues, constant.Offset);
        return (threshold, (material.MaterialFlags1 & TextureUse.TranslucencyFlag) != 0);
    }

    private static TextureRole RoleOf(TextureType type) => type switch
    {
        TextureType.Diffuse => TextureRole.Base,
        TextureType.Normal  => TextureRole.Normal,
        TextureType.Mask    => TextureRole.Mask,
        TextureType.Index   => TextureRole.Index,
        _                   => TextureRole.Other,
    };
}
