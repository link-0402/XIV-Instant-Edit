using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A build of textures whose source is a .tex, with a stand-in for Penumbra's converter: a format picked for the
/// slot is honoured, and Auto, the format the file has, or none ever picked copies it. Run by <see cref="ModWriterScenarios"/>,
/// which sets up the log the builder needs.
/// </summary>
internal static class BuildTexFormatScenarios
{
    private const uint Bc5 = 0x6230, Bc7 = 0x6432;

    private static readonly RaceGender HyurM = new(PlayerRace.Midlander, PlayerGender.Male);
    private static readonly Guid Colour = new("5b1d7c02-94e6-4f0b-a3c8-60de2f7a1101");
    private static readonly Guid Red    = new("5b1d7c02-94e6-4f0b-a3c8-60de2f7a1102");

    public static async Task RunAsync(string root)
    {
        root = Path.Combine(root, "Tex Formats");
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        var image = Path.Combine(root, "ring.png");
        using (var pixels = new Image<Rgba32>(64, 32))
        {
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 64; x++)
                    pixels[x, y] = new Rgba32((byte)(x * 4), (byte)(y * 8), 90, 255);
            pixels.SaveAsPng(image);
        }
        Require(TextureConverter.Convert(image, TextureCompression.Bc3, out var bc3, out var error), $"tex formats: a BC3 .tex to build from ({error})");
        var source = Path.Combine(root, "ring.tex");
        File.WriteAllBytes(source, bc3);

        // Every slot from the one file: copied on Auto, at its own format and with none picked; two other formats beside them.
        var slots = new List<TextureSlot>
        {
            new() { Type = TextureType.Diffuse, Postfix = "auto", SourcePath = source, Compression = TextureCompression.Auto },
            new() { Type = TextureType.Mask, Postfix = "same", SourcePath = source, Compression = TextureCompression.Bc3 },
            new() { Type = TextureType.Reflection, Postfix = "old", SourcePath = source },
            new() { Type = TextureType.Normal, Postfix = "seven", SourcePath = source, Compression = TextureCompression.Bc7 },
            new() { Type = TextureType.Index, Postfix = "five", SourcePath = source, Compression = TextureCompression.Bc5 },
        };
        var first = await Build(root, "First", slots);
        foreach (var name in new[] { "auto", "same", "old" })
            Require(first.Files[name].AsSpan().SequenceEqual(bc3), $"tex formats: the \"{name}\" slot's .tex is copied byte for byte");
        Require(Is(first.Files["seven"], Bc7) && Is(first.Files["five"], Bc5) && first.Converted.SequenceEqual([TextureCompression.Bc7, TextureCompression.Bc5]),
            $"tex formats: one source at two formats in one build is written at each, at its size ({string.Join(", ", first.Converted)})");
        Require(first.WithMipMaps is [_, var given] && TexHeader.TryRead(given, out var head) && head is { Format: 0x1450, Width: 64, Height: 32, MipCount: 7 } &&
                Enumerable.Range(64 * 32, (given.Length - 80) / 4 - 64 * 32).All(i => given[80 + i * 4 + 2] % 17 == 0),
            $"tex formats: the cut-out normal and the index slot are handed over with mipmaps made here, the index on whole row pairs ({first.WithMipMaps.Count})");

        var again = await Build(root, "Again", slots);
        Require(again.Converted.Count == 0 && first.Files.All(f => again.Files[f.Key].AsSpan().SequenceEqual(f.Value)),
            $"tex formats: a second build takes both formats from the cache, unmixed ({again.Converted.Count} converted)");

        var variants = await Build(root, "Variants",
        [
            new() { Type = TextureType.Diffuse, Postfix = "colours", UseVariants = true, VariantGroup = Colour, VariantPaths = [source], Compression = TextureCompression.Bc7 },
        ], variantKey: "ring");
        var variant = Directory.EnumerateFiles(Path.Combine(variants.Mod, "variants"), "*.tex").Single();
        Require(Is(File.ReadAllBytes(variant), Bc7), "tex formats: a .tex among a slot's variants is written at the slot's format too");

        // One the decoder can't take fails on its own, as a save's does, and is still copied on Auto.
        var cut = Path.Combine(root, "cut.tex");
        File.WriteAllBytes(cut, bc3[..100]);
        var unreadable = Path.Combine(root, "unreadable.png");
        File.WriteAllText(unreadable, "not an image");
        var broken = await Build(root, "Broken",
        [
            new() { Type = TextureType.Normal, Postfix = "cut", SourcePath = cut, Compression = TextureCompression.Bc7 },
            new() { Type = TextureType.Diffuse, Postfix = "kept", SourcePath = cut, Compression = TextureCompression.Auto },
            // An index map gets its mipmaps here, before Penumbra: an image that can't be read must not end the build.
            new() { Type = TextureType.Index, Postfix = "unreadable", SourcePath = unreadable, Compression = TextureCompression.Bc5 },
        ], failures: 2);

        // Penumbra keeps a chain only when its level count is the one it would make, at most 13.
        bool Full(int side, int levels)
        {
            var head = new byte[128];
            BitConverter.TryWriteBytes(head.AsSpan(12), side);
            BitConverter.TryWriteBytes(head.AsSpan(16), side);
            BitConverter.TryWriteBytes(head.AsSpan(28), levels);
            var dds = Path.Combine(root, "chain.dds");
            File.WriteAllBytes(dds, head);
            return TextureSources.HasFullChain(dds);
        }
        Require(Full(64, 7) && !Full(64, 6) && Full(8192, 13) && !Full(8192, 14), "tex formats: a .dds counts as bringing its mipmaps only when Penumbra keeps them");
        Require(!broken.Files.ContainsKey("cut") && broken.Files["kept"].Length == 100, "tex formats: a .tex that can't be decoded isn't written, and is still copied on Auto");
    }

    private static bool Is(byte[] tex, uint format) => TexHeader.TryRead(tex, out var head) && head.Format == format && head is { Width: 64, Height: 32 };

    /// <summary>What a build made: each slot's file by its postfix, and what the stand-in converter was asked for.</summary>
    private sealed record Built(string Mod, Dictionary<string, byte[]> Files, List<TextureCompression> Converted, List<byte[]> WithMipMaps);

    private static async Task<Built> Build(string root, string name, List<TextureSlot> slots, string? variantKey = null, int failures = 0)
    {
        var converted = new List<TextureCompression>();
        var withMipMaps = new List<byte[]>();
        var material = new MaterialSetup { Name = "mt_c0101e6000_top_a" };
        material.Textures.AddRange(slots.Select(s => s.Clone()));
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot         = Path.Combine(root, "Mods"),
            ModName         = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory  = Path.Combine(root, "Cache"),
            Meta            = new ModMetaInfo(),
            ConvertTexture  = (input, compression, output, _) =>
            {
                converted.Add(compression);
                // Penumbra reads a .tex too, and keeps its mipmaps.
                if (TextureSources.IsTex(input))
                {
                    withMipMaps.Add(File.ReadAllBytes(input));
                    input = TextureSources.DecodeTexToPng(input, out var unread) ?? throw new InvalidDataException(unread);
                }
                if (!TextureConverter.Convert(input, compression, out var tex, out var problem))
                    return problem;
                File.WriteAllBytes(output, tex);
                return null;
            },
            Items           =
            [
                new()
                {
                    Subject            = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Ring Mod Top", ModelId = 6000, Slot = EquipSlot.Body }),
                    Models             = [],
                    Materials          = [material],
                    ModelMaterialSlots = [],
                    NativeRaces        = [HyurM],
                },
            ],
            Groups          = variantKey == null ? [] : [new() { Id = Colour, Name = "Colour", Options = [new() { Id = Red, Name = "Red", Key = variantKey }] }],
        }).Task;
        Require(report.FatalError == null && report.Failed == failures,
            $"tex formats: the build {name} runs ({report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");

        var mod = Path.Combine(root, "Mods", name);
        var files = new Dictionary<string, byte[]>();
        foreach (var file in PenumbraModMeta.Load(mod).AllFiles().Where(f => f.Option == OptionRef.Default))
            files[Path.GetFileNameWithoutExtension(file.GamePath).Split('_')[^1]] = File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, file.RelPath));
        return new Built(mod, files, converted, withMipMaps);
    }
}
