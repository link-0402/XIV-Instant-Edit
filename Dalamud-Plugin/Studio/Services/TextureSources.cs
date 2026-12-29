using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Resources;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace InstantEdit.Studio.Services;

/// <summary>
/// The local files a texture can be made from, for builds and updates alike: images, which are
/// converted, and the game's own format (.tex, .atex), which is taken as it is unless its slot asks
/// for another format (see <see cref="Recompresses"/>).
/// </summary>
internal static class TextureSources
{
    /// <summary>Source files a texture slot, variant folder or replacement can be made from.</summary>
    public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".dds", ".tga", ".tex" };

    /// <summary>Whether a source is already in the game's texture format.</summary>
    public static bool IsTex(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".tex" or ".atex";
    }

    /// <summary>
    /// Whether a .tex is written at another format than it has: its slot asks for one (not Auto) that
    /// differs from the file's. Otherwise it is copied as it is.
    /// </summary>
    public static bool Recompresses(string texPath, TextureCompression compression)
        => compression != TextureCompression.Auto && TexHeader.TryRead(texPath, out var head) && CompressionOf(head.Format) != compression;

    /// <summary>The compression a .tex format is, as the slots name them; null for a format no slot writes.</summary>
    private static TextureCompression? CompressionOf(uint format) => format switch
    {
        0x1450 or 0x1451 => TextureCompression.None,
        0x3431           => TextureCompression.Bc3,
        0x6230           => TextureCompression.Bc5,
        0x6432           => TextureCompression.Bc7,
        _                => null,
    };

    /// <summary>
    /// Why a source can't become a texture at its size (<see cref="InstantEdit.Services.TextureFiles.SizeProblem"/>),
    /// or empty when it can. A size that can't be read is left to the conversion, which says why.
    /// </summary>
    public static string SizeProblem(ImageFacts facts)
        => facts.Ok ? InstantEdit.Services.TextureFiles.SizeProblem(facts.Width, facts.Height) : string.Empty;

    /// <summary>Whether neither converter reads the file itself, so it is decoded to a PNG first (see <see cref="DecodeToPng"/>).</summary>
    public static bool NeedsDecoding(string path)
        => Path.GetExtension(path).Equals(".tga", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an image brings a complete mip chain of its own, which Penumbra keeps when it has as many levels as Penumbra would make: only a DDS can.</summary>
    public static bool HasFullChain(string path)
    {
        if (!IsDds(path))
            return false;
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[32];   // height, width and mip count at 12, 16 and 28
        return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length
            && BitConverter.ToInt32(head[28..]) == InstantEdit.Services.TextureFiles.FullMipCount(BitConverter.ToInt32(head[16..]), BitConverter.ToInt32(head[12..]));
    }

    /// <summary>
    /// The image as an uncompressed temporary .tex with mipmaps made for how it is read (<see cref="MipChain"/>), for
    /// Penumbra to encode; null when its own do, and for a DDS, which can bring its own. Null too when the image can't be read or
    /// the file written: converting the image itself then says why. The caller deletes the file.
    /// </summary>
    public static string? WithOwnMipMaps(string imagePath, IReadOnlyList<TextureUse> uses)
    {
        if (!MipChain.HasOwnFilter(uses) || IsDds(imagePath))
            return null;
        var path = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.tex");
        try
        {
            using var image = Image.Load<Bgra32>(StudioImages.Decoder, imagePath);
            var bgra = new byte[image.Width * image.Height * 4];
            image.CopyPixelDataTo(bgra);
            File.WriteAllBytes(path, InstantEdit.Services.TextureFiles.BgraTexWithMips(bgra, image.Width, image.Height, uses));
            return path;
        }
        catch (Exception)
        {
            try { File.Delete(path); } catch (Exception) { /* harmless */ }
            return null;
        }
    }

    private static bool IsDds(string path) => Path.GetExtension(path).Equals(".dds", StringComparison.OrdinalIgnoreCase);

    /// <summary>The images in a variant folder, in name order.</summary>
    public static IEnumerable<string> EnumerateImages(string folder)
        => Directory.EnumerateFiles(folder)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The images a slot of variants is made from: its picked files, or, for a set-up from before
    /// files could be picked, the images of its folder. Empty when there are none or the folder can't be read.
    /// </summary>
    public static List<string> VariantImages(Models.TextureSlot tex)
    {
        if (tex.VariantPaths.Count > 0)
            return tex.VariantPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        try
        {
            return !string.IsNullOrWhiteSpace(tex.SourcePath) && Directory.Exists(tex.SourcePath)
                ? EnumerateImages(tex.SourcePath).ToList()
                : new List<string>();
        }
        catch (Exception)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Adds image files to a slot's variants, and the images of any folders among them, skipping
    /// files already there and files named like one in the same folder (each becomes an option, named
    /// after its folder when its file name is taken, see <see cref="Models.PortSession.VariantKeys"/>).
    /// A slot still reading a folder gets that folder's images as its list first. Returns how many were added.
    /// </summary>
    public static int AddVariantImages(Models.TextureSlot tex, IEnumerable<string> paths)
    {
        ListFolder(tex);

        int added = 0;
        foreach (var path in paths)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.Exists(path) ? EnumerateImages(path).ToList()
                      : ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? new[] { path }
                      : Array.Empty<string>();
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var folder = Path.GetDirectoryName(Path.GetFullPath(file));
                if (tex.VariantPaths.Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), name, StringComparison.OrdinalIgnoreCase)
                                              && string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), folder, StringComparison.OrdinalIgnoreCase)))
                    continue;
                tex.VariantPaths.Add(file);
                added++;
            }
        }
        return added;
    }

    /// <summary>
    /// Makes the image a slot had before it took variants the first of them, unless it is one already. The files listed
    /// from before keep their names, so each stays in its option.
    /// </summary>
    public static void StartVariants(Models.TextureSlot tex)
    {
        if (string.IsNullOrWhiteSpace(tex.SourcePath) || !ImageExtensions.Contains(Path.GetExtension(tex.SourcePath).ToLowerInvariant())
            || tex.VariantPaths.Contains(tex.SourcePath, StringComparer.OrdinalIgnoreCase))
            return;
        foreach (var (file, key) in Models.PortSession.VariantKeys(tex.VariantPaths, tex.VariantNames))
            if (!tex.VariantNames.Exists(n => string.Equals(n.File, file, StringComparison.OrdinalIgnoreCase)))
                tex.VariantNames.Add(new Models.VariantName { File = file, Key = key });
        tex.VariantPaths.Insert(0, tex.SourcePath);
    }

    /// <summary>Gives a slot of variants still reading a folder that folder's images as its list.</summary>
    public static void ListFolder(Models.TextureSlot tex)
    {
        if (tex.VariantPaths.Count > 0 || string.IsNullOrWhiteSpace(tex.SourcePath) || !Directory.Exists(tex.SourcePath))
            return;
        tex.VariantPaths.AddRange(VariantImages(tex));
        tex.SourcePath = string.Empty;   // a folder is no file for File mode either
    }

    /// <summary>Decodes an image ImageSharp reads (TGA) into a temporary PNG, or null with why. The caller deletes the file.</summary>
    public static string? DecodeToPng(string sourcePath, out string error)
    {
        try
        {
            using var image = Image.Load<Rgba32>(StudioImages.Decoder, sourcePath);
            var path = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.png");
            image.SaveAsPng(path);
            error = string.Empty;
            return path;
        }
        catch (Exception ex)
        {
            error = $"Could not load image: {ex.Message}";
            return null;
        }
    }

    /// <summary>Decodes a .tex at full size into a temporary PNG, to be converted to another format, or null with why. The caller deletes the file.</summary>
    public static string? DecodeTexToPng(string texPath, out string error)
    {
        var png = Path.Combine(Path.GetTempPath(), $"instant-edit-{Guid.NewGuid():N}.png");
        try
        {
            var bytes = File.ReadAllBytes(texPath);
            if (!TexHeader.TryRead(bytes, out var head))
            {
                error = "not a valid .tex file";
                return null;
            }
            var decoded = InstantEdit.Services.Previews.TextureDecoder.Decode(bytes, Math.Max(head.Width, head.Height));
            using (var image = Image.LoadPixelData<Bgra32>(decoded.Bgra, decoded.Width, decoded.Height))
                image.SaveAsPng(png);
            error = string.Empty;
            return png;
        }
        catch (Exception ex)
        {
            try { File.Delete(png); } catch (Exception) { /* harmless */ }
            error = $"could not decode texture to change format ({ex.Message})";
            return null;
        }
    }
}
