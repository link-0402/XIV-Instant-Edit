using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Studio.Services;

/// <summary>
/// A texture as a build or an update writes it: its bytes, or the file holding them (in the cache, or a .tex taken as it is),
/// and its report line. <see cref="Unchecked"/>: Auto wrote it uncompressed without checking whether it could be compressed.
/// </summary>
internal sealed record ConvertedTexture(byte[]? Bytes, string? File, string Detail, bool Unchecked = false);

/// <summary>
/// Converts images to the game's texture format for builds and updates, reusing an earlier conversion where the file and the
/// settings are unchanged. Compressing is the slowest thing either does (BC7 on a 4096×4096 image runs the better part of a
/// minute across every core), so the progress line carries a percentage while it works, and the cache means only new or
/// edited images pay for it again.
///
/// A .tex (or .atex) is already in the game's format and is taken as it is, unless another format is asked for: then it is
/// decoded to a PNG first, as a TGA is, since neither converter reads those.
///
/// Made for one run and used from its worker only.
/// </summary>
/// <param name="convert">Penumbra's converter for a picked format; null uses the encoder bundled here.</param>
/// <param name="check">Penumbra's converter for Auto; null leaves Auto textures uncompressed.</param>
/// <param name="keepInMemory">Hands textures back as bytes. Otherwise as the cache's file where there is one, so a large texture isn't held in memory until it is written.</param>
/// <param name="reusedNote">What the report says after a texture taken from the cache.</param>
/// <param name="progress">Shows what is being done to which texture.</param>
/// <param name="token">Stops waiting on Penumbra.</param>
internal sealed class CachedTextureConverter(TextureCache cache, TextureConversion? convert, TexConvert? check, bool keepInMemory, string reusedNote,
    Action<string> progress, CancellationToken token)
{
    /// <summary>One image or .tex at the format asked for, which Auto picks first. Null with why when it can't be made.</summary>
    public ConvertedTexture? Convert(string source, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label, out string error)
    {
        if (TextureSources.SizeProblem(ImageFileCache.ReadHeader(source)) is { Length: > 0 } size)
        {
            error = size;
            return null;
        }
        if (TextureSources.IsTex(source))
            return FromTex(source, compression, uses, label, out error);
        return compression == TextureCompression.Auto
            ? Auto(source, uses, label, out error)
            : FromImage(source, compression, uses, label, Describe(source, compression), out error);
    }

    /// <summary>A slot's placeholder: a generated square of one colour (see <see cref="DummyTextureLibrary"/>). Null with why when it can't be made.</summary>
    public ConvertedTexture? Placeholder(TextureSlot slot, out string error)
    {
        error = string.Empty;
        var option = DummyTextureLibrary.Resolve(slot.Type, slot.DummyPreset);
        var key = BuildPaths.PlaceholderKey(slot);
        var bytes = cache.Get(key);
        if (bytes == null && TextureConverter.CreateDummy(option, TextureCompressionInfo.ForPlaceholder(slot.Compression), out bytes, out error))
            cache.Store(key, bytes);
        return bytes == null ? null
            : new ConvertedTexture(bytes, null, $"{option.Label.ToLowerInvariant()} {DummyTextureLibrary.Size}x{DummyTextureLibrary.Size} dummy");
    }

    /// <summary>
    /// Auto: Penumbra encodes the image and the check Optimize textures uses decides whether the
    /// compressed texture is written, or the uncompressed one (see <see cref="AutoCompression"/>).
    /// Cached like any conversion, under how the texture is read as well. Without Penumbra, or when it
    /// can't convert the image, the texture is written uncompressed, which loses nothing.
    /// </summary>
    private ConvertedTexture? Auto(string source, IReadOnlyList<TextureUse> uses, string label, out string error)
    {
        var name = Path.GetFileName(source);
        if (check == null)
            return Uncompressed("Penumbra isn't available to check compression", out error);

        var key = TextureCache.KeyFor(source, TextureCompression.Auto, AutoCompression.KeyOf(uses));
        if (Cached(key, string.Empty) is { } hit)
        {
            error = string.Empty;
            var head = hit.Bytes ?? ReadHead(hit.File!);
            return hit with { Detail = AutoCompression.Describe(name, AutoCompression.FormatOf(head), AutoCompression.KeptReason(head), reusedNote) };
        }

        string? decoded = null;
        try
        {
            error = string.Empty;
            if (TextureSources.NeedsDecoding(source) && (decoded = TextureSources.DecodeToPng(source, out error)) == null)
                return null;

            progress($"{label} — compressing and checking");
            var result = AutoCompression.Encode(decoded ?? source, uses, check, token);
            return Keep(key, result.Tex, AutoCompression.Describe(name, result.Format, result.Kept, string.Empty));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StudioServices.Log.Information("[Studio] Penumbra did not encode {0} for Auto ({1}); writing it uncompressed", source, ex.Message);
            return Uncompressed($"Penumbra couldn't encode it: {ex.Message}", out error);
        }
        finally
        {
            Delete(decoded);
        }

        ConvertedTexture? Uncompressed(string why, out string failure)
            => FromImage(source, TextureCompression.None, uses, label, $"{name}, uncompressed (Auto: {why})", out failure) is { } plain ? plain with { Unchecked = true } : null;
    }

    private ConvertedTexture? FromTex(string source, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label, out string error)
    {
        if (!TexHeader.TryRead(source, out _))
        {
            error = "not a valid .tex file";
            return null;
        }
        error = string.Empty;
        if (!TextureSources.Recompresses(source, compression))
        {
            var copied = $"{Path.GetFileName(source)}, copied unchanged";
            return keepInMemory ? new ConvertedTexture(File.ReadAllBytes(source), null, copied) : new ConvertedTexture(null, source, copied);
        }

        // Decoded to an image and converted like one, cached under the .tex itself.
        var detail = Describe(source, compression);
        var key = KeyOf(source, compression, uses);
        if (Cached(key, $"{detail} (reused from cache)") is { } hit)
            return hit;

        string? png = null;
        try
        {
            png = TextureSources.DecodeTexToPng(source, out error);
            return png == null ? null : Encode(png, source, key, compression, uses, label, detail, out error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"could not decode texture to change format ({ex.Message})";
            return null;
        }
        finally
        {
            Delete(png);
        }
    }

    /// <param name="detail">Its report line when it is converted now.</param>
    private ConvertedTexture? FromImage(string source, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label, string detail, out string error)
    {
        error = string.Empty;
        var key = KeyOf(source, compression, uses);
        if (Cached(key, detail + reusedNote) is { } hit)
            return hit;

        string? decoded = null;
        try
        {
            if (TextureSources.NeedsDecoding(source) && (decoded = TextureSources.DecodeToPng(source, out error)) == null)
                return null;
            return Encode(decoded ?? source, source, key, compression, uses, label, detail, out error);
        }
        finally
        {
            Delete(decoded);
        }
    }

    /// <summary>
    /// Converts an image either converter reads, decoded from <paramref name="source"/> or that file itself, and keeps it under <paramref name="key"/>.
    /// The key is worked out before the source is read: were it saved again meanwhile, its older pixels would be kept as the newer file's.
    /// </summary>
    private ConvertedTexture? Encode(string image, string source, string key, TextureCompression compression, IReadOnlyList<TextureUse> uses, string label, string detail, out string error)
    {
        if (convert != null && compression != TextureCompression.None)
        {
            progress($"{label} — compressing");
            var scratch = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.tex");
            string? withMipMaps = null;
            try
            {
                withMipMaps = TextureSources.WithOwnMipMaps(image, uses);
                // An update isn't cut short here when a newer change comes along: the conversion is kept,
                // and the next update most likely needs it too.
                var failure = convert(withMipMaps ?? image, compression, scratch, token);
                if (failure == null)
                {
                    error = string.Empty;
                    return KeepFile(key, scratch, detail);
                }

                // Not fatal: the encoder bundled here can do the same job, only slower.
                StudioServices.Log.Information("[Studio] Penumbra did not convert {0} ({1}); compressing it here instead", source, failure);
            }
            finally
            {
                Delete(scratch);
                Delete(withMipMaps);
            }
        }

        var percent = new Progress<float>(fraction => progress($"{label} — compressing {fraction:P0}"));
        return TextureConverter.Convert(image, compression, out var bytes, out error, compression == TextureCompression.None ? null : percent)
            ? Keep(key, bytes, detail)
            : null;
    }

    /// <summary>
    /// What a conversion is cached under. Penumbra and this plugin's own encoder do not produce the
    /// same bytes, so which one made an entry is part of what identifies it, and so are mipmaps made here.
    /// </summary>
    private string KeyOf(string source, TextureCompression compression, IReadOnlyList<TextureUse> uses)
        => TextureCache.KeyFor(source, compression, convert != null && compression != TextureCompression.None ? "penumbra" + MipChain.KeyOf(uses) : "managed");

    private ConvertedTexture? Cached(string key, string detail)
    {
        if (keepInMemory)
            return cache.Get(key) is { } bytes ? new ConvertedTexture(bytes, null, detail) : null;
        return cache.PathOf(key) is { } file ? new ConvertedTexture(null, file, detail) : null;
    }

    /// <summary>Puts a conversion into the cache.</summary>
    private ConvertedTexture Keep(string key, byte[] bytes, string detail)
        => cache.Store(key, bytes) is { } file && !keepInMemory ? new ConvertedTexture(null, file, detail) : new ConvertedTexture(bytes, null, detail);

    /// <summary>Puts a converted file into the cache: moved there, unless its bytes are wanted.</summary>
    private ConvertedTexture KeepFile(string key, string scratch, string detail)
    {
        if (keepInMemory)
            return Keep(key, File.ReadAllBytes(scratch), detail);
        return cache.Adopt(key, scratch) is { } file ? new ConvertedTexture(null, file, detail) : new ConvertedTexture(File.ReadAllBytes(scratch), null, detail);
    }

    /// <summary>The report line for a texture at a picked format: where it came from, how it was written.</summary>
    private static string Describe(string source, TextureCompression compression) => Path.GetFileName(source) + compression switch
    {
        TextureCompression.Bc7 => ", BC7",
        TextureCompression.Bc3 => ", BC3",
        TextureCompression.Bc5 => ", BC5",
        _                      => string.Empty,
    };

    /// <summary>The first bytes of a .tex, enough for its header.</summary>
    private static byte[] ReadHead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[TextureCost.HeaderSize];
            return stream.Read(head, 0, head.Length) == head.Length ? head : Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<byte>();
        }
    }

    private static void Delete(string? tempFile)
    {
        if (tempFile == null)
            return;
        try { File.Delete(tempFile); } catch (Exception) { /* a temp file that outlives us is harmless */ }
    }
}
