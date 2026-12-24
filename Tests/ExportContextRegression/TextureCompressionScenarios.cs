using System.Buffers.Binary;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Ui;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Automatic texture compression's pure parts on synthetic files: TEX headers and sizes, which of a
/// character's textures are considered and how their materials read them, the check that keeps a
/// texture when compression would change what its shaders read, finding and shrinking textures that
/// hold one color, and the backup store.
/// </summary>
internal static class TextureCompressionScenarios
{
    private const uint Bgra = TextureCost.Bgra8;
    private const uint Bc7 = TextureCost.Bc7;
    private const uint Bc5 = TextureCost.Bc5;
    private const uint Bc1 = TextureCost.Bc1;
    private const uint Type2D = 0x00800000;
    private const string Mods = @"C:\Penumbra\";

    public static void Run(string testRoot)
    {
        CheckTextureCost();
        CheckCompressible();
        CheckCapture();
        CheckCutouts();
        CheckOpacity();
        CheckUnknownMaterial();
        CheckThinCoverage();
        CheckIndexRows();
        CheckNormalsAndColors();
        CheckNormalPatches();
        CheckTileEdges();
        CheckMipChains();
        CheckSingleColor();
        CheckBackupStore(testRoot);
        CheckRestoreSelection();
        CheckBackupExpiry(testRoot);
        CheckHistoryAsync(testRoot).GetAwaiter().GetResult();
        CheckTrigger();
        CheckRunSummary();
        CheckViews();
    }

    /// <summary> A TEX file: the header, then as many bytes as its mip chain takes, filled with <paramref name="fill"/>. </summary>
    internal static byte[] Tex(uint format, int width, int height, int mips, byte fill = 0, uint attributes = Type2D, int arraySize = 0)
    {
        var data = TextureCost.Vram(format, width, height, mips) * Math.Max(1, arraySize) * ((attributes & 0x02000000) != 0 ? 6 : 1);
        var bytes = new byte[TextureCost.HeaderSize + data];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        bytes[14] = (byte)mips;
        bytes[15] = (byte)arraySize;
        long offset = TextureCost.HeaderSize;
        for (var mip = 0; mip < mips; mip++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + mip * 4), (uint)offset);
            offset += TextureCost.Vram(format, Math.Max(1, width >> mip), Math.Max(1, height >> mip), 1);
        }
        bytes.AsSpan(TextureCost.HeaderSize).Fill(fill);
        return bytes;
    }

    // ---- TEX headers ----------------------------------------------------------------------------------

    private static void CheckTextureCost()
    {
        // Real files measured on 2026-09-29: vanilla textures are exactly their header plus these mip chains.
        Require(TextureCost.Vram(Bc7, 2048, 2048, 12) == 5_592_432 && TextureCost.Vram(Bc1, 256, 512, 10) == 87_400 &&
                TextureCost.Vram(Bc5, 1024, 1024, 11) == 1_398_128 && TextureCost.Vram(Bgra, 1024, 1024, 1) == 4L * 1024 * 1024,
            "texture compression: a texture's size follows its format's bits per pixel and 4 × 4 blocks through the whole mip chain");
        Require(TextureCost.BitsPerPixel(0x1131) == 8 && TextureCost.BitsPerPixel(0x2460) == 64 && TextureCost.BitsPerPixel(Bc1) == 4 &&
                TextureCost.BitsPerPixel(0) is null && TextureCost.IsBlockCompressed(Bc5) && !TextureCost.IsBlockCompressed(Bgra),
            "texture compression: the format code carries its size, and unknown formats have none");
        var file = Tex(Bc7, 2048, 2048, 12);
        var info = TextureCost.Read(file)!.Value;
        Require(info is { Width: 2048, Height: 2048, Mips: 12, Format: Bc7, Is2D: true } && info.Vram == file.Length - TextureCost.HeaderSize,
            "texture compression: the header gives the size, and the file holds exactly the mip chain after it");
        var cube = TextureCost.Read(Tex(Bc1, 64, 64, 1, attributes: 0x02000000 | Type2D))!.Value;
        var array = TextureCost.Read(Tex(Bc1, 64, 64, 1, arraySize: 3, attributes: 0x10000000 | Type2D))!.Value;
        Require(!cube.Is2D && cube.Vram == 6 * 2048 && !array.Is2D && array.Vram == 3 * 2048 && TextureCost.Read(new byte[40]) is null,
            "texture compression: cube maps count six faces and arrays each layer; they are not ordinary textures");
        Require(TextureCost.FormatName(Bgra) == "BGRA32" && TextureCost.FormatName(Bc5) == "BC5" && TextureCost.FormatName(0x1234) == "0x1234",
            "texture compression: formats have short names");

        var decoded = Tex(Bgra, 4, 2, 3);
        for (var i = 0; i < 32; i++)
            decoded[80 + i] = (byte)i;
        var (pixels, width, height) = TextureCost.TopLevelBgra(decoded);
        Require(width == 4 && height == 2 && pixels.Count == 32 && pixels[0] == 0 && pixels[31] == 31 && pixels.Array == decoded,
            "texture compression: a decoded texture's top level is read in place, without its smaller mipmaps");
    }

    private static void CheckCompressible()
    {
        TexInfo Info(uint format, int width, int height, uint attributes = Type2D) => TextureCost.Read(Tex(format, width, height, 1, attributes: attributes))!.Value;
        Require(CompressionCapture.Compressible(Info(Bgra, 2048, 2048)) && CompressionCapture.Compressible(Info(TextureCost.Bgra4, 1024, 512)) &&
                CompressionCapture.Compressible(Info(Bgra, 128, 128)),
            "texture compression: uncompressed color textures of at least 128 × 128 pixels are compressed");
        Require(!CompressionCapture.Compressible(Info(Bc7, 2048, 2048)) && !CompressionCapture.Compressible(Info(Bc1, 1024, 1024)) &&
                !CompressionCapture.Compressible(Info(0x1131, 1024, 1024)),
            "texture compression: compressed and single-channel textures stay as they are");
        Require(!CompressionCapture.Compressible(Info(Bgra, 1022, 1024)) && !CompressionCapture.Compressible(Info(Bgra, 64, 64)) &&
                !CompressionCapture.Compressible(Info(Bgra, 512, 512, 0x02000000 | Type2D)),
            "texture compression: sizes block compression can't tile, tiny textures and cube maps are left alone");
    }

    // ---- The character's textures ---------------------------------------------------------------------

    private static ResourceNode Node(string gamePath, string actualPath, string mod, string name = "", ResourceSourceState state = ResourceSourceState.LoadedMod,
        IReadOnlyList<ResourceNode>? children = null) => new()
    {
        Type = "Resource", Icon = "", Name = name, GamePath = gamePath, ActualPath = actualPath, Children = children ?? [],
        SourceState = state, SourceLabel = mod, SourceModName = state == ResourceSourceState.LoadedMod ? mod : null,
        SourceModDirectory = state == ResourceSourceState.LoadedMod ? mod : null,
        SourceModRootPath = state == ResourceSourceState.LoadedMod ? Mods + mod : null,
        SourceRelativePath = state == ResourceSourceState.LoadedMod ? actualPath[(Mods + mod + @"\").Length..].Replace('\\', '/') : actualPath,
        SlotLabel = "Body", ResourceSection = ResourceSection.Gear, SortOrder = 0,
    };

    private static string ModFile(string mod, string relative) => Mods + mod + @"\" + relative.Replace('/', '\\');

    /// <summary> A material with the given shader package, textures (path and flags), samplers (id and texture index), constants and flags. </summary>
    internal static byte[] Mtrl(string shader, (string Path, ushort Flags)[] textures, (uint Id, int Texture)[] samplers, (uint Id, float[] Values)[] constants,
        uint flags)
    {
        var strings = new MemoryStream();
        var offsets = new List<ushort>();
        foreach (var (path, _) in textures)
        {
            offsets.Add((ushort)strings.Length);
            strings.Write(Encoding.UTF8.GetBytes(path + "\0"));
        }
        var shaderOffset = (ushort)strings.Length;
        strings.Write(Encoding.UTF8.GetBytes(shader + "\0"));
        while (strings.Length % 4 != 0)
            strings.WriteByte(0);
        var values = constants.SelectMany(c => c.Values.SelectMany(BitConverter.GetBytes)).ToArray();
        var output = new MemoryStream();
        var writer = new BinaryWriter(output);
        writer.Write(0x01030000u);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((ushort)strings.Length);
        writer.Write(shaderOffset);
        writer.Write((byte)textures.Length);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        for (var i = 0; i < textures.Length; i++)
        {
            writer.Write(offsets[i]);
            writer.Write(textures[i].Flags);
        }
        writer.Write(strings.ToArray());
        writer.Write((ushort)values.Length);
        writer.Write((ushort)0);
        writer.Write((ushort)constants.Length);
        writer.Write((ushort)samplers.Length);
        writer.Write(flags);
        var cursor = 0;
        foreach (var (id, constantValues) in constants)
        {
            writer.Write(id);
            writer.Write((ushort)cursor);
            writer.Write((ushort)(constantValues.Length * 4));
            cursor += constantValues.Length * 4;
        }
        foreach (var (id, texture) in samplers)
        {
            writer.Write(id);
            writer.Write(0x000F8340u);
            writer.Write((byte)texture);
            writer.Write(new byte[3]);
        }
        writer.Write(values);
        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)bytes.Length);
        return bytes;
    }

    private static void CheckCapture()
    {
        const string gear = "Gear Mod";
        const string preview = "Skin Seam Preview - A";
        const string top = "chara/equipment/e0001/texture/v01_c0201e0001_top_";
        var cutout = Mtrl("character.shpk", [(top + "norm.tex", 0), (top + "id.tex", 0), (top + "mask.tex", 0)],
            [(TextureUse.NormalSampler, 0), (TextureUse.IndexSampler, 1), (TextureUse.MaskSampler, 2)], [(TextureUse.AlphaThresholdConstant, [0.5f])], 0);
        // A blended material reading the same normal file under another path, whose texture table stores the DX9 name.
        var blended = Mtrl("character.shpk", [("chara/equipment/e0002/texture/v01_c0201e0002_dwn_norm.tex", 0x8000)], [(TextureUse.NormalSampler, 0)],
            [(TextureUse.AlphaThresholdConstant, [0.25f])], TextureUse.TranslucencyFlag);
        var hair = Mtrl("hair.shpk", [("chara/human/c0201/obj/hair/h0001/texture/c0201h0001_hir_norm.tex", 0)], [(TextureUse.NormalSampler, 0)],
            [(TextureUse.AlphaThresholdConstant, [0.5f])], 0);
        var materials = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [ModFile(gear, "top.mtrl")] = cutout, [ModFile(gear, "dwn.mtrl")] = blended, [ModFile(gear, "hair.mtrl")] = hair,
        };
        var normal = ModFile(gear, "tex/norm.tex");
        ResourceNode[] roots =
        [
            Node("chara/equipment/e0001/model/c0201e0001_top.mdl", ModFile(gear, "top.mdl"), gear, children:
            [
                Node("chara/equipment/e0001/material/v0001/mt_c0201e0001_top_a.mtrl", ModFile(gear, "top.mtrl"), gear, children:
                [
                    Node(top + "norm.tex", normal, gear, "g_SamplerNormal"),
                    Node(top + "id.tex", ModFile(gear, "tex/id.tex"), gear, "g_SamplerIndex"),
                    Node(top + "mask.tex", ModFile(gear, "tex/mask.tex"), gear, "g_SamplerMask"),
                ]),
                Node("chara/equipment/e0002/material/v0001/mt_c0201e0002_dwn_a.mtrl", ModFile(gear, "dwn.mtrl"), gear, children:
                [
                    // The game requests the DX11 name the material's flag asks for.
                    Node("chara/equipment/e0002/texture/--v01_c0201e0002_dwn_norm.tex", normal, gear, "g_SamplerNormal"),
                ]),
                Node("chara/human/c0201/obj/hair/h0001/material/v0001/mt_c0201h0001_hir_a.mtrl", ModFile(gear, "hair.mtrl"), gear, children:
                [
                    Node("chara/human/c0201/obj/hair/h0001/texture/c0201h0001_hir_norm.tex", ModFile(gear, "tex/hair_norm.tex"), gear, "g_SamplerNormal"),
                ]),
                // A material that can't be read: Penumbra's sampler name gives the role.
                Node("chara/equipment/e0003/material/v0001/mt_c0201e0003_glv_a.mtrl", ModFile(gear, "missing.mtrl"), gear, children:
                [
                    Node("chara/equipment/e0003/texture/v01_c0201e0003_glv_base.tex", ModFile(gear, "tex/glv_base.tex"), gear, "g_SamplerDiffuse"),
                    Node("chara/equipment/e0003/texture/v01_c0201e0003_glv_norm.tex", ModFile(gear, "tex/glv_norm.tex"), gear, "g_SamplerNormal"),
                ]),
                Node("chara/equipment/e0004/material/v0001/mt_c0201e0004_sho_a.mtrl", ModFile(preview, "Files/sho.mtrl"), preview, children:
                [
                    Node("chara/equipment/e0004/texture/v01_c0201e0004_sho_base.tex", ModFile(preview, "Files/sho_base.tex"), preview, "g_SamplerDiffuse"),
                ]),
                Node("chara/common/texture/skin_d.tex", "chara/common/texture/skin_d.tex", "Game data", state: ResourceSourceState.GameData),
            ]),
        ];
        var candidates = CompressionCapture.Collect(roots, node => materials.TryGetValue(node.ActualPath, out var bytes) ? SkinMaterial.Read(bytes) : null,
            mod => string.Equals(mod, preview, StringComparison.OrdinalIgnoreCase));
        CompressionCandidate File(string name) => candidates.Single(c => c.FileName == name);

        Require(candidates.Count == 7 && candidates.All(c => c.Source.IsModFile) && !candidates.Any(c => c.FileName == "skin_d.tex"),
            "texture compression: every mod texture the character renders is considered once; game files are not");
        var norm = File("norm.tex");
        Require(norm.GamePaths.Count == 2 && norm.Uses.Count == 2 && norm.Uses.All(u => u.Role == TextureRole.Normal && u.OpacityChannel == 2) &&
                norm.Uses.Count(u => u.CutsOut && u.AlphaThreshold == 0.5f) == 1 && norm.Uses.Count(u => u.Translucent && u.AlphaThreshold == 0.25f) == 1,
            "texture compression: a normal map two materials read knows both game paths, and which one cuts out with blue and which blends it");
        Require(File("id.tex").Uses.Single() is { Role: TextureRole.Index, SamplerId: TextureUse.IndexSampler, OpacityChannel: -1 } &&
                File("mask.tex").Uses.Single().Role == TextureRole.Mask,
            "texture compression: roles come from the material's samplers");
        Require(File("hair_norm.tex").Uses.Single() is { OpacityChannel: 3, CutsOut: true },
            "texture compression: hair normal maps carry opacity in alpha");
        Require(File("glv_base.tex").Uses is { Count: > 0 } unreadBase && unreadBase.All(u => u is { Role: TextureRole.Base, SamplerId: 0 }),
            "texture compression: when a material can't be read, Penumbra's sampler name still gives the role");
        var unreadNormal = File("glv_norm.tex").Uses;
        Require(unreadNormal.Count == 2 && unreadNormal.All(u => u is { Role: TextureRole.Normal, ShaderPackage: "character.shpk", OpacityChannel: 2, AlphaThreshold: 0.5f }) &&
                unreadNormal.Any(u => u.CutsOut) && unreadNormal.Any(u => u.Translucent),
            "texture compression: when a material can't be read, its opacity channel is checked both as a cut-out and as blended at half");
        Require(File("sho_base.tex").InPreview && !File("norm.tex").InPreview,
            "texture compression: files of other Quick Actions' preview mods are marked so they are left alone");
        var loaded = CompressionCapture.ModFiles(roots);
        Require(loaded.Count == 13 &&loaded.Contains(ModFile(gear, "top.mdl")) && loaded.Contains(ModFile(gear, "TOP.MTRL")) && loaded.Contains(normal) &&
                !loaded.Contains("chara/common/texture/skin_d.tex"),
            "texture optimization: what the character has loaded from mods is every model, material and texture of the tree, game files left out");
    }

    // ---- The check ------------------------------------------------------------------------------------

    /// <summary> A BGRA image filled with (b, g, r, a). </summary>
    private static byte[] Image(int width, int height, byte b, byte g, byte r, byte a)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = a;
        }
        return pixels;
    }

    private static TextureUse Use(TextureRole role, string shader, float threshold = 0, bool translucent = false)
        => new() { Role = role, ShaderPackage = shader, AlphaThreshold = threshold, Translucent = translucent };

    private static void CheckCutouts()
    {
        const int size = 256;
        var cut = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f) };
        // A flat normal map whose blue channel cuts out the right half.
        var original = Image(size, size, 255, 128, 128, 255);
        for (var y = 0; y < size; y++)
        for (var x = size / 2; x < size; x++)
            original[(y * size + x) * 4] = 0;
        var same = CompressionCheck.Compare(original, original, size, size, cut, false);
        Require(same.Passed && same.CutoutChange == 0 && same.LargeErrorShare == 0 && same.NormalAngleP99 == 0,
            "texture compression check: an unchanged texture passes");

        byte[] Flipped(int count, Func<int, (int X, int Y)> at)
        {
            var copy = (byte[])original.Clone();
            for (var k = 0; k < count; k++)
            {
                var (x, y) = at(k);
                copy[(y * size + x) * 4] = (byte)(original[(y * size + x) * 4] >= 128 ? 120 : 136);
            }
            return copy;
        }
        // 1 % of the drawn pixels spread over the left half: lace breaking up.
        var many = CompressionCheck.Compare(original, Flipped(328, k => (k % 128, k / 128 * 16)), size, size, cut, false);
        Require(!many.Passed && many.CutoutChange > 0.009,
            "texture compression check: a cut-out that loses 1 % of its drawn pixels is kept as it is");
        // A pixel here and there along the whole texture: 0.05 %.
        var few = CompressionCheck.Compare(original, Flipped(16, k => (k * 7 % 128, k * 16)), size, size, cut, false);
        Require(few.Passed && few.CutoutChange > 0 && few.CutoutChange < CompressionTolerances.Default.MaxCutoutChange,
            "texture compression check: a few scattered edge pixels don't keep a texture");

        // In a large texture, damage to one small area stands out in its tile even when the whole barely changes.
        const int large = 512;
        var wide = Image(large, large, 255, 128, 128, 255);
        var local = (byte[])wide.Clone();
        for (var k = 0; k < 120; k++)
            local[((k / 12) * large + k % 12) * 4] = 100;
        var tile = CompressionCheck.Compare(wide, local, large, large, cut, false);
        Require(!tile.Passed && tile.CutoutChange < CompressionTolerances.Default.MaxCutoutChange && tile.CutoutTileChange > CompressionTolerances.Default.MaxCutoutTileChange,
            "texture compression check: holes gathered in one tile keep the texture even when the share overall is tiny");

        // Hair reads opacity from alpha: blue can change freely, alpha can't.
        var hairUse = new[] { Use(TextureRole.Normal, "hair.shpk", 0.5f) };
        var hair = Image(64, 64, 200, 128, 128, 255);
        var blueOnly = Image(64, 64, 20, 128, 128, 255);
        var alphaCut = Image(64, 64, 200, 128, 128, 255);
        for (var i = 3; i < 64 * 16 * 4; i += 4)
            alphaCut[i] = 100;
        Require(CompressionCheck.Compare(hair, blueOnly, 64, 64, hairUse, false).CutoutChange == 0 &&
                !CompressionCheck.Compare(hair, alphaCut, 64, 64, hairUse, false).Passed,
            "texture compression check: hair normal maps are judged on their alpha, gear normal maps on their blue");
    }

    private static void CheckOpacity()
    {
        const int size = 128;
        var blend = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f, translucent: true) };
        // Blue 64 at a threshold of 0.5 draws at half opacity.
        var original = Image(size, size, 64, 128, 128, 255);
        var slight = Image(size, size, 70, 128, 128, 255);
        Require(CompressionCheck.Compare(original, slight, size, size, blend, false) is { Passed: true, OpacityChange: 0 },
            "texture compression check: blended opacity that moves by a few hundredths passes");
        var patchy = (byte[])original.Clone();
        for (var k = 0; k < size * size / 50; k++)
            patchy[k * 50 * 4] = 96;
        var result = CompressionCheck.Compare(original, patchy, size, size, blend, false);
        Require(!result.Passed && result.OpacityChange > CompressionTolerances.Default.MaxOpacityChange,
            "texture compression check: blended opacity that jumps by a quarter on 2 % of the pixels keeps the texture");
        var unthresholded = new[] { Use(TextureRole.Normal, "character.shpk", 0, translucent: true) };
        Require(CompressionCheck.Compare(original, Image(size, size, 94, 128, 128, 255), size, size, unthresholded, false).OpacityChange == 0,
            "texture compression check: a blended material without a threshold draws everything, so its blue isn't opacity");
    }

    private static void CheckUnknownMaterial()
    {
        const int size = 256;
        // A lace normal map: blue 160 on every fourth column, cut away elsewhere. Each strand drops under half by 40 levels.
        var lace = Image(size, size, 0, 128, 128, 255);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x += 4)
            lace[(y * size + x) * 4] = 160;
        var lost = (byte[])lace.Clone();
        for (var i = 0; i < lost.Length; i += 4)
            if (lost[i] == 160)
                lost[i] = 120;
        var unread = CompressionCapture.UsesIn(null, string.Empty, "chara/equipment/e0003/texture/v01_c0201e0003_glv_norm.tex", () => TextureRole.Normal).ToArray();
        Require(!CompressionCheck.Compare(lace, lost, size, size, unread, false).Passed,
            "texture compression check: a lace normal map whose material can't be read still keeps its strands");
        var hair = CompressionCapture.UsesIn(null, string.Empty, "chara/human/c0201/obj/hair/h0001/texture/c0201h0001_hir_norm.tex", () => TextureRole.Normal).ToArray();
        Require(hair.Length > 0 && hair.All(u => u is { ShaderPackage: "hair.shpk", OpacityChannel: 3 }),
            "texture compression: an unread hair material is checked as hair.shpk reads it, with opacity in alpha");
    }

    /// <summary> A fishnet normal map: blue 255 on lines every <paramref name="spacing"/> pixels, cut away between them. </summary>
    private static byte[] Fishnet(int size, int spacing)
    {
        var net = Image(size, size, 0, 128, 128, 255);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            if (x % spacing == 0 || y % spacing == 0)
                net[(y * size + x) * 4] = 255;
        return net;
    }

    private static void CheckThinCoverage()
    {
        const int size = 1024;
        var cut = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f) };
        var blend = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f, translucent: true) };
        // 19 % coverage: this tile holds 183 strand pixels. All of them gone is 0.091 % of the texture's.
        var net = Fishnet(size, 10);
        var hole = (byte[])net.Clone();
        for (var y = 352; y < 384; y++)
        for (var x = 352; x < 384; x++)
            hole[(y * size + x) * 4] = 0;
        var cutHole = CompressionCheck.Compare(net, hole, size, size, cut, false);
        Require(!cutHole.Passed && cutHole.CutoutChange < CompressionTolerances.Default.MaxCutoutChange,
            "texture compression check: a hole in a thin fishnet keeps the texture, though the tile holds few drawn pixels");
        var blendHole = CompressionCheck.Compare(net, hole, size, size, blend, false);
        Require(!blendHole.Passed && blendHole.OpacityChange < CompressionTolerances.Default.MaxOpacityChange,
            "texture compression check: the same hole in a blended fishnet keeps the texture");

        // 10 % coverage: 124 strand pixels in a tile. A few of them flipping is noise, a stretch of a strand is not.
        var thin = Fishnet(size, 20);
        byte[] Broken(int count)
        {
            var copy = (byte[])thin.Clone();
            for (var k = 0; k < count; k++)
                copy[((321 + k) * size + 320) * 4] = 0;
            return copy;
        }
        Require(CompressionCheck.Compare(thin, Broken(14), size, size, cut, false).Passed,
            "texture compression check: a few pixels of a thin strand flipping in a sparse tile pass");
        Require(!CompressionCheck.Compare(thin, Broken(24), size, size, cut, false).Passed,
            "texture compression check: a broken stretch of a thin strand keeps the texture");
    }

    private static void CheckIndexRows()
    {
        Require(CompressionCheck.Pair(0) == 0 && CompressionCheck.Pair(8) == 0 && CompressionCheck.Pair(9) == 1 && CompressionCheck.Pair(17) == 1 &&
                CompressionCheck.Pair(25) == 1 && CompressionCheck.Pair(26) == 2 && CompressionCheck.Pair(255) == 15,
            "texture compression check: index maps pick colorset row pairs 17 levels apart");
        const int size = 64;
        var index = new[] { Use(TextureRole.Index, "character.shpk") };
        // Pair 0 on the left, pair 2 on the right, a blended border column of pair 1; blue and alpha unused.
        var original = Image(size, size, 77, 128, 0, 200);
        for (var y = 0; y < size; y++)
        for (var x = size / 2; x < size; x++)
            original[(y * size + x) * 4 + 2] = (byte)(x == size / 2 ? 17 : 34);
        var shifted = (byte[])original.Clone();
        for (var y = 0; y < size; y++)
        {
            shifted[(y * size + size / 2) * 4 + 2] = 0;
            shifted[(y * size) * 4] = 0;
            shifted[(y * size) * 4 + 3] = 255;
        }
        var border = CompressionCheck.Compare(original, shifted, size, size, index, true);
        Require(border.Passed && border.RowChange == 0 && border.LargeErrorShare == 0,
            "texture compression check: an index map's border moving by a pixel, and changes to channels BC5 drops, pass");
        var stray = (byte[])original.Clone();
        for (var k = 0; k < 40; k++)
            stray[((k % 8 + 4) * size + k / 8 + 4) * 4 + 2] = 85;
        var strayResult = CompressionCheck.Compare(original, stray, size, size, index, true);
        Require(!strayResult.Passed && strayResult.RowChange > 0,
            "texture compression check: row pairs that appear from nowhere keep the index map as it is");
    }

    private static void CheckNormalsAndColors()
    {
        const int size = 64;
        var skin = new[] { Use(TextureRole.Normal, "skin.shpk") };
        var flat = Image(size, size, 255, 128, 128, 255);
        var tilted = (byte[])flat.Clone();
        for (var k = 0; k < size * size / 40; k++)
            tilted[k * 40 * 4 + 2] = 230;
        var normals = CompressionCheck.Compare(flat, tilted, size, size, skin, false);
        Require(!normals.Passed && normals.NormalAngleP99 > CompressionTolerances.Default.MaxNormalAngleP99,
            "texture compression check: normals that turn far on more than 1 % of the pixels keep the texture");

        var diffuse = new[] { Use(TextureRole.Base, "character.shpk") };
        var colors = Image(size, size, 40, 80, 120, 255);
        var blotched = (byte[])colors.Clone();
        for (var k = 0; k < size * size / 100; k++)
            blotched[k * 100 * 4 + 2] = 200;
        var shifted = Image(size, size, 70, 110, 150, 255);
        Require(!CompressionCheck.Compare(colors, blotched, size, size, diffuse, false).Passed &&
                CompressionCheck.Compare(colors, shifted, size, size, diffuse, false).Passed,
            "texture compression check: blotches of large errors keep a texture, an even shift under the limit does not");
    }

    private static void CheckNormalPatches()
    {
        const int size = 1024;
        var skin = new[] { Use(TextureRole.Normal, "skin.shpk") };
        var flat = Image(size, size, 255, 128, 128, 255);
        // Red 255 turns a flat normal by 90 degrees.
        byte[] Turned(int x0, int y0, int side)
        {
            var copy = (byte[])flat.Clone();
            for (var y = y0; y < y0 + side; y++)
            for (var x = x0; x < x0 + side; x++)
                copy[(y * size + x) * 4 + 2] = 255;
            return copy;
        }
        // Under 1 % of the pixels, so the 99th percentile doesn't see it.
        var patch = CompressionCheck.Compare(flat, Turned(300, 300, 100), size, size, skin, false);
        Require(!patch.Passed && patch.NormalAngleP99 <= CompressionTolerances.Default.MaxNormalAngleP99 &&
                patch.NormalTurnedShare > CompressionTolerances.Default.MaxNormalTurnedShare,
            "texture compression check: a patch of normals turned far keeps the texture, though it is under 1 % of the pixels");
        var tile = CompressionCheck.Compare(flat, Turned(320, 320, 32), size, size, skin, false);
        Require(!tile.Passed && tile.NormalTurnedShare < CompressionTolerances.Default.MaxNormalTurnedShare &&
                tile.NormalTileTurned > CompressionTolerances.Default.MaxNormalTileTurned,
            "texture compression check: normals turned across one tile keep the texture, though the share overall is tiny");
        var scattered = (byte[])flat.Clone();
        for (var k = 0; k < size * size; k += 1009)
            scattered[k * 4 + 2] = 255;
        Require(CompressionCheck.Compare(flat, scattered, size, size, skin, false).Passed,
            "texture compression check: a normal turned here and there across the texture passes");
    }

    /// <summary>
    /// Exact results at the edges of the tiles, at a size that cuts off the last column (4 wide) and the last row (11 high) of them: changes in
    /// the last pixel row of one tile row, in the first of the next and in the last row of all.
    /// </summary>
    private static void CheckTileEdges()
    {
        const int width = 100, height = 75;
        const double pixels = width * height;
        // 10 in the first tile, 20 in the one under it, 30 of the 352 pixels of one in the last row, and 4 in the corner tile, too small to judge alone.
        var changed = Enumerable.Range(0, 10).Select(x => (X: x, Y: 31)).Concat(Enumerable.Range(0, 20).Select(x => (X: x, Y: 32)))
            .Concat(Enumerable.Range(32, 30).Select(x => (X: x, Y: 64))).Concat(Enumerable.Range(96, 4).Select(x => (X: x, Y: 74))).ToArray();
        byte[] With(byte[] image, int channel, byte value, params (int X, int Y)[] at)
        {
            var copy = (byte[])image.Clone();
            foreach (var (x, y) in at)
                copy[(y * width + x) * 4 + channel] = value;
            return copy;
        }
        void Exactly(CompressionCheckResult actual, CompressionCheckResult expected, string name)
            => Require(actual == expected, $"texture compression check: exact at the tile edges for {name} ({actual})");
        const double share = 64 / pixels, tileShare = 30 / 352.0;

        var gear = Image(width, height, 255, 128, 128, 255);
        var cut = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f) };
        Exactly(CompressionCheck.Compare(gear, With(gear, 0, 100, changed), width, height, cut, false),
            new() { CutoutChange = share, CutoutTileChange = tileShare, LargeErrorShare = share, Problem = "compressing would change its transparent edges" }, "a cut-out");
        // Drawn in the first row of tiles and in the last pixel row only: 3200 + 100 pixels, 10 + 4 of them changed.
        var partly = Image(width, height, 0, 128, 128, 255);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            if (y is < 32 or 74)
                partly[(y * width + x) * 4] = 255;
        var drawn = changed.Where(p => p.Y is < 32 or 74).ToArray();
        Exactly(CompressionCheck.Compare(partly, With(partly, 0, 100, drawn), width, height, cut, false),
            new() { CutoutChange = 14 / 3300.0, CutoutTileChange = 10 / 1024.0, LargeErrorShare = 14 / 3300.0, Problem = "compressing would change its transparent edges" },
            "a cut-out drawn in part");

        var blended = Image(width, height, 64, 128, 128, 255);
        Exactly(CompressionCheck.Compare(blended, With(blended, 0, 128, changed), width, height, [Use(TextureRole.Normal, "character.shpk", 0.5f, translucent: true)], false),
            new() { OpacityChange = share, OpacityTileChange = tileShare, LargeErrorShare = share, Problem = "compressing would change how see-through it is" }, "a blended texture");

        // Two pixels take the row pair their neighbour across the edge of a tile has: large errors, but no stray dye colors.
        var index = With(Image(width, height, 77, 128, 0, 200), 2, 85, (50, 32), (60, 31));
        Exactly(CompressionCheck.Compare(index, With(With(index, 2, 85, changed), 2, 85, (50, 31), (60, 32)), width, height, [Use(TextureRole.Index, "character.shpk")], true),
            new() { RowChange = share, RowTileChange = tileShare, LargeErrorShare = 66 / pixels, Problem = "compressing would change its dye channels" }, "an index map");

        // Red 255 turns a flat normal by 89.77 degrees. 64 of them are under 1 % of the pixels, two full rows are over it.
        var skin = new[] { Use(TextureRole.Normal, "skin.shpk") };
        Exactly(CompressionCheck.Compare(gear, With(gear, 2, 255, changed), width, height, skin, false),
            new() { NormalTurnedShare = share, NormalTileTurned = tileShare, Problem = "compressing would change how light falls on it" }, "a normal map");
        var rows = Enumerable.Range(0, width).SelectMany(x => new[] { (x, 31), (x, 32) }).ToArray();
        Exactly(CompressionCheck.Compare(gear, With(gear, 2, 255, rows), width, height, skin, false),
            new() { NormalAngleP99 = 89.75, NormalTurnedShare = 200 / pixels, NormalTileTurned = 32 / 1024.0, Problem = "compressing would change how light falls on it" },
            "a normal map turned in two rows");

        var refused = false;
        try { CompressionCheck.Compare(gear, gear[..^4], width, height, skin, false); }
        catch (ArgumentException) { refused = true; }
        Require(refused, "texture compression check: an image shorter than the texture's size is refused");
    }

    // ---- Single colors --------------------------------------------------------------------------------

    /// <summary> The plain chain, written out the slow way: each pixel the rounded average of the 2 × 2 above it. </summary>
    private static byte[] PlainChain(byte[] top, int width, int height)
    {
        var all = new List<byte>(top);
        while (width > 1 || height > 1)
        {
            int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
            var next = new byte[w * h * 4];
            for (var i = 0; i < next.Length; i++)
            {
                int x = i / 4 % w * 2, y = i / 4 / w * 2, x1 = Math.Min(x + 1, width - 1), y1 = Math.Min(y + 1, height - 1), c = i % 4;
                next[i] = (byte)((top[(y * width + x) * 4 + c] + top[(y * width + x1) * 4 + c] + top[(y1 * width + x) * 4 + c] + top[(y1 * width + x1) * 4 + c] + 2) / 4);
            }
            all.AddRange(next);
            (top, width, height) = (next, w, h);
        }
        return all.ToArray();
    }

    private static void CheckMipChains()
    {
        var random = new Random(7);
        byte[] Noise(int width, int height)
        {
            var pixels = new byte[width * height * 4];
            random.NextBytes(pixels);
            return pixels;
        }
        static byte[] Chain(byte[] top, int width, int height, params TextureUse[] uses) => TextureFiles.BgraTexWithMips(top, width, height, uses);

        // Everything but index maps and known cut-outs: byte for byte the plain averages.
        var index = Use(TextureRole.Index, "character.shpk");
        var cut = Use(TextureRole.Normal, "character.shpk", 0.5f);
        var plainUses = new (string Name, IReadOnlyList<TextureUse> Uses)[]
        {
            ("unknown", []), ("base", [Use(TextureRole.Base, "character.shpk", 0.5f)]), ("mask", [Use(TextureRole.Mask, "character.shpk", 0.5f)]),
            ("opaque normal", [Use(TextureRole.Normal, "character.shpk")]), ("skin normal", [Use(TextureRole.Normal, "skin.shpk", 0.5f)]),
            ("blended normal", [Use(TextureRole.Normal, "character.shpk", 0.5f, translucent: true)]),
            ("blended hair", [Use(TextureRole.Normal, "hair.shpk", 0.75f, translucent: true)]), ("unread material", TextureUse.Unknown(TextureRole.Normal, "character.shpk")),
            ("index and mask", [index, Use(TextureRole.Mask, "character.shpk")]), ("two thresholds", [cut, cut with { AlphaThreshold = 0.25f }]),
            // Their materials can carry the threshold, but these shaders never read it.
            ("stockings normal", [Use(TextureRole.Normal, "characterstockings.shpk", 0.5f)]), ("glass normal", [Use(TextureRole.Normal, "characterglass.shpk", 0.5f)]),
            ("occlusion normal", [Use(TextureRole.Normal, "characterocclusion.shpk", 0.5f)]),
        };
        foreach (var (width, height) in new[] { (64, 64), (12, 20), (64, 4), (1, 8), (5, 3) })
        {
            var top = Noise(width, height);
            var expected = PlainChain(top, width, height);
            foreach (var (name, uses) in plainUses)
            {
                var tex = TextureFiles.BgraTexWithMips(top, width, height, uses);
                Require(!MipChain.HasOwnFilter(uses) && MipChain.KeyOf(uses).Length == 0 && tex.AsSpan(80).SequenceEqual(expected) &&
                        TextureFiles.ReadTex(tex).Mips == TextureFiles.FullMipCount(width, height),
                    $"mip chains: {name} at {width} × {height} is averaged as before");
            }
        }

        // An index map: 3 of 4 pixels on pair 2 with green 200, the 4th on pair 9.
        var small = Image(4, 4, 10, 200, 34, 250);
        for (var i = 0; i < 16; i++)
            if (i / 4 % 2 == 1 && i % 2 == 1)
                (small[i * 4 + 1], small[i * 4 + 2]) = (0, 153);
        var smallTex = Chain(small, 4, 4, index);
        Require(smallTex.AsSpan(80, 64).SequenceEqual(small) && Enumerable.Range(0, 5).All(i => smallTex.AsSpan(144 + i * 4, 4).SequenceEqual(new byte[] { 10, 200, 34, 250 })),
            "mip chains: an index map's smaller levels keep the most common row pair, and its own green");
        foreach (var (width, height) in new[] { (64, 64), (128, 32), (12, 20) })
        {
            // Pairs 0, 5 and 15 only: averages would fall on the ones between.
            var top = Noise(width, height);
            for (var i = 0; i < top.Length; i += 4)
                top[i + 2] = (top[i + 2] % 3) switch { 0 => 0, 1 => 85, _ => 255 };
            var tex = Chain(top, width, height, index, index with { ShaderPackage = "characterlegacy.shpk" });
            var plain = Chain(top, width, height);
            static bool OnlyPainted(byte[] tex) => Enumerable.Range(0, (tex.Length - 80) / 4).All(i => tex[80 + i * 4 + 2] is 0 or 85 or 255);
            Require(OnlyPainted(tex) && !OnlyPainted(plain), $"mip chains: no level of an index map at {width} × {height} picks a row pair nobody painted");
            Require(OnlyPainted(TextureFiles.BgraTex(MipChain.Halved(top, width, height, 2, [index]), width / 4, height / 4)), "mip chains: nor does one made smaller");
        }

        // The largest map the game reads, all on one pair with full green: the last level sums every pixel.
        const int largest = 4096;
        var levels = TextureFiles.FullMipCount(largest, largest);
        var full = new byte[MipChain.SizeOf(largest, largest, levels)];
        full.AsSpan(0, MipChain.SizeOf(largest, largest, 1)).Fill(255);
        MipChain.Fill(full, 0, largest, largest, levels, [index]);
        Require(full.AsSpan().IndexOfAnyExcept((byte)255) < 0, "mip chains: a whole 4096 index map adds up to its last level without overflowing");

        // A cut-out: a lace too fine for averages, and a coarse shape they hold.
        const int size = 256;
        double Drawn(byte[] tex, int level)
        {
            int at = 80 + (level == 0 ? 0 : MipChain.SizeOf(size, size, level)), texels = (size >> level) * (size >> level);
            return Enumerable.Range(0, texels).Count(i => tex[at + i * 4] >= 128) / (double)texels;
        }
        var lace = Noise(size, size);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            // Smooth-edged strands about 2 pixels wide, crossing every 7.3.
            double Strand(double at) => Math.Clamp(1.5 - Math.Abs(at % 7.3 - 3.65), 0, 1);
            lace[(y * size + x) * 4] = (byte)(255 * Math.Max(Strand(x + 0.3 * y), Strand(y + 0.4 * (size - x))));
        }
        var (laceTex, lacePlain) = (Chain(lace, size, size, cut), Chain(lace, size, size));
        var share = Drawn(laceTex, 0);
        Require(Enumerable.Range(1, 3).All(level => Math.Abs(Drawn(laceTex, level) - share) <= Math.Abs(Drawn(lacePlain, level) - share)) &&
                Math.Abs(Drawn(laceTex, 3) - share) < 0.05 * share && Drawn(lacePlain, 3) < 0.5 * share,
            $"mip chains: fine lace keeps the share it draws ({share:P0}; {string.Join(", ", Enumerable.Range(1, 3).Select(level => $"{Drawn(laceTex, level):P0} for {Drawn(lacePlain, level):P0}"))})");
        Require(Enumerable.Range(0, (laceTex.Length - 80) / 4).All(i => laceTex.AsSpan(81 + i * 4, 3).SequenceEqual(lacePlain.AsSpan(81 + i * 4, 3))),
            "mip chains: only the opacity of a cut-out moves");
        // On or off only, in strands no level can hold: too much drawn stays, nothing drawn comes back.
        var net = Fishnet(size, 5);
        var (netTex, netPlain) = (Chain(net, size, size, cut), Chain(net, size, size));
        Require(Drawn(netTex, 1) >= Drawn(netPlain, 0) && Drawn(netPlain, 3) == 0 && Drawn(netTex, 3) > 0,
            $"mip chains: a hard-edged net is never thinned below what it drew, and doesn't vanish ({Drawn(netTex, 0):P0}; {Drawn(netTex, 1):P0}, {Drawn(netTex, 3):P0})");
        var shape = Noise(size, size);
        for (var i = 0; i < size * size; i++)
            shape[i * 4] = (byte)(i % size < 100 ? 0 : 255);
        var held = 80 + MipChain.SizeOf(size, size, 6);
        Require(Chain(shape, size, size, cut).AsSpan(0, held).SequenceEqual(Chain(shape, size, size).AsSpan(0, held)), "mip chains: a coarse cut-out keeps its plain levels");

        Require(new[] { MipChain.KeyOf([index]), MipChain.KeyOf([cut]), MipChain.KeyOf([cut with { AlphaThreshold = 0.25f }]), string.Empty }.Distinct().Count() == 4,
            "mip chains: index maps and each cut-out threshold are cached apart from plain chains");
    }

    private static void CheckSingleColor()
    {
        TexInfo Info(uint format, int width, int height, uint attributes = Type2D) => TextureCost.Read(Tex(format, width, height, 1, attributes: attributes))!.Value;
        Require(SingleColor.Shrinkable(Info(Bgra, 4096, 4096)) && SingleColor.Shrinkable(Info(Bc7, 2048, 1024)) && SingleColor.Shrinkable(Info(Bc1, 64, 64)) &&
                SingleColor.Shrinkable(Info(Bc5, 1024, 1024)) && SingleColor.Shrinkable(Info(Bgra, 1022, 1024)),
            "single colors: uncompressed and BC1/3/5/7 textures larger than 16 × 16 can shrink, whatever their size");
        Require(!SingleColor.Shrinkable(Info(Bgra, 16, 16)) && !SingleColor.Shrinkable(Info(Bgra, 8, 32)) && !SingleColor.Shrinkable(Info(TextureCost.Bc4, 1024, 1024)) &&
                !SingleColor.Shrinkable(Info(0x1131, 1024, 1024)) && !SingleColor.Shrinkable(Info(Bgra, 512, 512, 0x02000000 | Type2D)),
            "single colors: textures no larger than the shrunk size, single-channel formats and cube maps stay as they are");

        bool May(byte[] tex) => SingleColor.MayHoldOneColor(new MemoryStream(tex, false), TextureCost.Read(tex)!.Value);
        // Every block of a BC7 texture the same: one color. One block different in the top level: not; in a smaller mipmap only: still, as only the top level is read.
        var blocks = Tex(Bc7, 256, 256, 9, 7);
        var patterned = (byte[])blocks.Clone();
        patterned[80 + 16 * 300 + 5] = 8;
        var lowerMip = (byte[])blocks.Clone();
        lowerMip[80 + 256 * 256 + 3] = 8;
        Require(May(blocks) && !May(patterned) && May(lowerMip),
            "single colors: a compressed texture may hold one color when its top level repeats one block exactly");
        // A large texture is read in chunks; a difference after the first one still counts.
        var late = Tex(Bc7, 2048, 2048, 1, 7);
        late[^1] = 8;
        Require(!May(late) && May(Tex(Bc7, 2048, 2048, 1, 7)),
            "single colors: the whole top level is compared, past the first chunk read");
        // Bogus mip offsets: the top level is read right after the header, as Penumbra does; a file too short for it doesn't count.
        var bogus = Tex(Bc1, 128, 128, 1, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bogus.AsSpan(28), 12);
        Require(May(bogus) && !May(bogus[..^8]),
            "single colors: the top level sits right after the header when the header points elsewhere, and must be all there");

        var noisy = Tex(Bgra, 64, 64, 1, 128);
        for (var i = 80; i < noisy.Length; i += 7)
            noisy[i] = (byte)(128 + i % 5);
        var spotted = (byte[])noisy.Clone();
        spotted[80 + 4 * 1000 + 2] = 140;
        Require(May(noisy) && !May(spotted),
            "single colors: uncompressed pixels may vary by a few levels, like a flat normal map with a level of noise, but no more");

        var flat = Image(64, 64, 255, 127, 127, 255);
        for (var i = 0; i < flat.Length; i += 4 * 3)
            flat[i + 1] = 128;
        Require(SingleColor.ColorOf(flat, 64, 64, false) == (255, 127, 127, 255) && SingleColor.ColorOf(Image(64, 64, 9, 8, 7, 6), 64, 64, false) == (9, 8, 7, 6),
            "single colors: the color is each channel's rounded average");
        var bumpy = (byte[])flat.Clone();
        bumpy[4 * 100 + 1] = 140;
        var index = Image(64, 64, 0, 255, 34, 255);
        for (var i = 0; i < index.Length; i += 8)
        {
            index[i] = 200;
            index[i + 3] = 0;
        }
        Require(SingleColor.ColorOf(bumpy, 64, 64, false) is null && SingleColor.ColorOf(index, 64, 64, false) is null &&
                SingleColor.ColorOf(index, 64, 64, true) is (_, 255, 34, _),
            "single colors: one pixel beyond the tolerance makes it more than one color, unless it is in blue or alpha, which BC5 drops");

        var small = SingleColor.Tex((1, 2, 3, 4));
        var header = InstantEdit.Services.TextureFiles.ReadTex(small);
        var (pixels, width, height) = TextureCost.TopLevelBgra(small);
        Require(header is { Format: Bgra, Width: SingleColor.Size, Height: SingleColor.Size, Mips: 1 } && width == 16 && height == 16 &&
                SingleColor.ColorOf(pixels, width, height, false) == (1, 2, 3, 4) && small.Length == 80 + 16 * 16 * 4,
            "single colors: the shrunk texture is a valid 16 × 16 BGRA32 TEX of the color, for Penumbra to encode");

        var quad = new byte[2 * 2 * 4];
        for (var p = 0; p < 4; p++)
            quad[p * 4] = (byte)(p + 1);
        var stretched = SingleColor.Stretch(quad, 2, 2, 4, 6);
        Require(stretched.Length == 4 * 6 * 4 && stretched[0] == 1 && stretched[(0 * 4 + 3) * 4] == 2 && stretched[(5 * 4 + 0) * 4] == 3 && stretched[(5 * 4 + 3) * 4] == 4 &&
                stretched[(2 * 4 + 1) * 4] == 1 && stretched[(3 * 4 + 2) * 4] == 4,
            "single colors: the decoded small texture is stretched over the original's size, each pixel taking the nearest");

        // The check compares the original with the shrunk color at every pixel: noise within the tolerance passes, a color that drifted doesn't.
        var diffuse = new[] { Use(TextureRole.Base, "character.shpk") };
        var drifted = Image(64, 64, 255, 127, 117, 255);
        Require(CompressionCheck.Compare(flat, Image(64, 64, 255, 127, 127, 255), 64, 64, diffuse, false, SingleColor.CheckTolerances).Passed &&
                !CompressionCheck.Compare(flat, drifted, 64, 64, diffuse, false, SingleColor.CheckTolerances).Passed &&
                CompressionCheck.Compare(flat, drifted, 64, 64, diffuse, false).Passed,
            "single colors: a shrunk texture may only move by the tolerance and the encoder's rounding, less than compression may");
        var cut = new[] { Use(TextureRole.Normal, "character.shpk", 0.5f) };
        var edge = Image(64, 64, 126, 128, 128, 255);
        for (var i = 0; i < edge.Length; i += 8)
            edge[i] = 129;
        Require(SingleColor.ColorOf(edge, 64, 64, false) is (128, _, _, _) &&
                !CompressionCheck.Compare(edge, Image(64, 64, 128, 128, 128, 255), 64, 64, cut, false, SingleColor.CheckTolerances).Passed,
            "single colors: a near-uniform opacity channel straddling the cut-out threshold keeps the texture as it is");
    }

    // ---- Backups --------------------------------------------------------------------------------------

    private static void CheckBackupStore(string testRoot)
    {
        var root = Path.Combine(testRoot, "TextureBackups");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var first = Tex(Bgra, 128, 128, 1, 7);
        var second = Tex(Bgra, 128, 128, 1, 9);
        string shaFirst = TextureBackupStore.Hash(first), shaSecond = TextureBackupStore.Hash(second);
        var backup = TextureBackupStore.StoreBackup(cache, first, shaFirst);
        Require(backup == Path.Combine(cache, TextureBackupStore.FolderName, shaFirst + ".tex") && File.ReadAllBytes(backup).SequenceEqual(first) &&
                TextureBackupStore.StoreBackup(cache, first, shaFirst) == backup,
            "texture backups: an original is copied into the cache folder under its hash, once");
        var invalid = false;
        try { TextureBackupStore.StoreBackup(cache, first, "../x"); }
        catch (ArgumentException) { invalid = true; }
        Require(invalid, "texture backups: only hashes name backup files");

        CompressedTexture Entry(string file, string sha, string path, long length) => new()
        {
            File = file, ModDirectory = "Gear Mod", ModName = "Gear Mod", RelativePath = Path.GetFileName(file), Backup = path, OriginalSha256 = sha,
            OriginalLength = length, OriginalFormat = Bgra, CompressedSha256 = "C0", CompressedLength = length / 4, CompressedFormat = Bc7, Width = 128, Height = 128,
            Compressed = DateTimeOffset.UtcNow,
        };
        var store = new TextureBackupStore(config);
        store.Load();
        var a = Entry(ModFile("Gear Mod", "a.tex"), shaFirst, backup, first.Length);
        var b = Entry(ModFile("Gear Mod", "b.tex"), shaFirst, backup, first.Length);
        store.Record(a);
        store.Record(b);
        Require(store.Compressed.Count == 2 && store.BackupTotals() == (1, first.Length),
            "texture backups: two files with the same original share one copy");
        store.Forget([a]);
        var sharedKept = File.Exists(backup);
        store.Forget([b]);
        Require(sharedKept && !File.Exists(backup) && store.Compressed.Count == 0,
            "texture backups: a shared copy is deleted when the last file that uses it is forgotten");

        var older = Entry(ModFile("Gear Mod", "a.tex"), shaFirst, TextureBackupStore.StoreBackup(cache, first, shaFirst), first.Length);
        store.Record(older);
        var newerBackup = TextureBackupStore.StoreBackup(cache, second, shaSecond);
        store.RecordKept(new KeptTexture { File = ModFile("Gear Mod", "a.tex"), Sha256 = shaSecond, Reason = "r", CheckVersion = 1 });
        Require(store.KeptFor(ModFile("Gear Mod", "A.TEX"), shaSecond.ToLowerInvariant(), 1) is not null && store.KeptFor(ModFile("Gear Mod", "a.tex"), shaSecond, 2) is null &&
                store.KeptFor(ModFile("Gear Mod", "a.tex"), shaFirst, 1) is null,
            "texture backups: a kept texture is remembered by file, content and check version");
        store.Record(Entry(ModFile("Gear Mod", "a.tex"), shaSecond, newerBackup, second.Length));
        Require(store.Compressed.Single().OriginalSha256 == shaSecond && !File.Exists(older.Backup) && File.Exists(newerBackup) && store.Kept.Count == 0,
            "texture backups: compressing a file again replaces its entry and its verdict, and the old original goes");

        var refused = false;
        try { store.Record(Entry(ModFile("Gear Mod", "a.tex"), "C0", older.Backup, first.Length)); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused && store.Compressed.Single().OriginalSha256 == shaSecond && File.Exists(newerBackup),
            "texture backups: a file still holding what was written over it isn't recorded again, so its original's copy stays");

        var outside = Path.Combine(root, "outside.tex");
        File.WriteAllBytes(outside, first);
        store.Record(Entry(ModFile("Gear Mod", "c.tex"), shaFirst, outside, first.Length));
        var reloaded = new TextureBackupStore(config);
        reloaded.Load();
        Require(reloaded.LoadError.Length == 0 && reloaded.Compressed.Count == 2 && reloaded.CompressedFor(ModFile("Gear Mod", "a.tex"))?.Backup == newerBackup,
            "texture backups: the list survives a reload");
        reloaded.Forget(reloaded.Compressed.ToList());
        Require(File.Exists(outside) && !File.Exists(newerBackup) && reloaded.Compressed.Count == 0,
            "texture backups: only copies inside the texture-backups folder are ever deleted");

        reloaded.MarkRestored([ModFile("Gear Mod", "a.tex"), ModFile("Gear Mod", "hair.mdl")]);
        var marked = new TextureBackupStore(config);
        marked.Load();
        Require(marked.IsRestored(ModFile("Gear Mod", "A.TEX")) && marked.IsRestored(ModFile("Gear Mod", "hair.mdl")) && !marked.IsRestored(ModFile("Gear Mod", "b.tex")),
            "texture backups: files whose originals were restored are remembered across a reload");
        Require(marked.ClearRestored([ModFile("Gear Mod", "a.tex"), ModFile("Gear Mod", "b.tex")]) == 1 && !marked.IsRestored(ModFile("Gear Mod", "a.tex")) &&
                marked.IsRestored(ModFile("Gear Mod", "hair.mdl")),
            "texture backups: Optimise now lets only the character's restored files be optimized again");

        var journal = Path.Combine(config, TextureBackupStore.JournalName);
        File.WriteAllText(journal, "{ not json");
        var broken = new TextureBackupStore(config);
        broken.Load();
        Require(broken.LoadError.Length > 0 && broken.Compressed.Count == 0 && !File.Exists(journal) &&
                Directory.EnumerateFiles(config, TextureBackupStore.JournalName + ".unreadable-*").Any(),
            "texture backups: an unreadable list is set aside, not overwritten, and the error is reported");
    }

    private static CompressedTexture Compressed(string file, string backup, DateTimeOffset when, string sha = "A0") => new()
    {
        File = file, ModDirectory = "Gear Mod", ModName = "Gear Mod", RelativePath = Path.GetFileName(file), Backup = backup, OriginalSha256 = sha,
        OriginalLength = 4, CompressedSha256 = "C0", CompressedLength = 1, Compressed = when,
    };

    private static RefitGroup Refit(DateTimeOffset when, params (string File, string Backup)[] files) => new()
    {
        ModDirectory = "Hair Mod", ModName = "Hair Mod", Refit = when,
        Files = files.Select(file => new RefitFile
        {
            File = file.File, RelativePath = Path.GetFileName(file.File), Backup = file.Backup, OriginalSha256 = "A1", OriginalLength = 4, NewSha256 = "B1", NewLength = 2,
        }).ToList(),
    };

    /// <summary> Its own scenario, so it runs even where an earlier check of this class cannot (it needs no Windows paths). </summary>
    public static void RunRefitRestore(string testRoot) => CheckRefitRestoreIsWholeAsync(testRoot).GetAwaiter().GetResult();

    private static async Task CheckRefitRestoreIsWholeAsync(string testRoot)
    {
        var folder = Path.Combine(testRoot, "RefitRestore");
        Directory.CreateDirectory(folder);
        byte[] originalModel = [1, 1, 1, 1], refitModel = [2, 2], originalTexture = [3, 3, 3, 3], refitTexture = [4, 4];
        string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        RefitGroup Group(string tag, byte[] currentTexture, bool backupOfTexture = true)
        {
            var model = Write($"{tag}-hair.mdl", refitModel);
            var texture = Write($"{tag}-hair_norm.tex", currentTexture);
            return new RefitGroup
            {
                ModDirectory = "Hair Mod", ModName = "Hair Mod", Refit = DateTimeOffset.UtcNow,
                Files =
                [
                    new RefitFile { File = model, RelativePath = "hair.mdl", Backup = Write($"{tag}-m.bak", originalModel),
                        OriginalSha256 = TextureBackupStore.Hash(originalModel), OriginalLength = 4, NewSha256 = TextureBackupStore.Hash(refitModel), NewLength = 2 },
                    new RefitFile { File = texture, RelativePath = "hair_norm.tex", Backup = backupOfTexture ? Write($"{tag}-t.bak", originalTexture) : Path.Combine(folder, "gone.bak"),
                        OriginalSha256 = TextureBackupStore.Hash(originalTexture), OriginalLength = 4, NewSha256 = TextureBackupStore.Hash(refitTexture), NewLength = 2 },
                ],
            };
        }

        var untouched = await TextureCompressionService.PlanRefitRestoreAsync(Group("ok", refitTexture));
        Require(!untouched.Blocked && untouched.Restorable.Count == 2 &&
                untouched.Restorable.All(item => TextureBackupStore.Hash(item.Original) == item.File.OriginalSha256),
            "refit restore: a group whose files all hold what the refit wrote is put back, with every original verified");

        var edited = await TextureCompressionService.PlanRefitRestoreAsync(Group("edited", [9, 9, 9]));
        Require(edited.Blocked && edited.Changed.Count == 1 && edited.Changed[0].EndsWith("hair_norm.tex", StringComparison.Ordinal),
            "refit restore: a texture edited since blocks the whole group, so the model is not put back to UVs the texture no longer has");

        var noBackup = await TextureCompressionService.PlanRefitRestoreAsync(Group("nobackup", refitTexture, backupOfTexture: false));
        Require(noBackup.Blocked && noBackup.Failed.Count == 1,
            "refit restore: a missing backup blocks the group too");

        var gone = Group("gone", refitTexture);
        File.Delete(gone.Files[1].File);
        Require((await TextureCompressionService.PlanRefitRestoreAsync(gone)).Blocked,
            "refit restore: and so does a file that is no longer there");

        var already = Group("already", originalTexture);
        File.WriteAllBytes(already.Files[0].File, originalModel);
        var done = await TextureCompressionService.PlanRefitRestoreAsync(already);
        Require(!done.Blocked && done.Restorable.Count == 0,
            "refit restore: files already holding their originals need nothing and block nothing");

        // The writes, through a stand-in for the mod file service.
        var calls = 0;
        var failOn = 0;
        Task Replace(InstantEdit.Services.PreviewMods.PreviewSource source, string expected, byte[] bytes)
        {
            if (++calls == failOn)
                throw new IOException("The file is in use.");
            File.WriteAllBytes(source.ActualPath, bytes);
            return Task.CompletedTask;
        }
        var blocked = await TextureCompressionService.RestoreRefitWholeAsync(Group("blocked", [9, 9, 9]), Replace, [], []);
        Require(blocked is null && calls == 0, "refit restore: a blocked group never writes a file");

        var whole = Group("whole", refitTexture);
        var restored = await TextureCompressionService.RestoreRefitWholeAsync(whole, Replace, [], []);
        Require(restored?.Count == 2 && File.ReadAllBytes(whole.Files[0].File).SequenceEqual(originalModel) &&
                File.ReadAllBytes(whole.Files[1].File).SequenceEqual(originalTexture),
            "refit restore: a group that can go back is written back whole");

        (calls, failOn) = (0, 2);
        var halfway = Group("halfway", refitTexture);
        var failed = new List<string>();
        var left = await TextureCompressionService.RestoreRefitWholeAsync(halfway, Replace, [], failed);
        Require(left is null && calls == 3 && File.ReadAllBytes(halfway.Files[0].File).SequenceEqual(refitModel) &&
                File.ReadAllBytes(halfway.Files[1].File).SequenceEqual(refitTexture) && failed.Count == 2,
            "refit restore: a write that fails part-way puts the refit back into the file already restored, so the group stays whole");
    }

    /// <summary> Its own scenario too: the save history's restores of one run, of an imported row's files and of one refit group. </summary>
    public static void RunHistoryRestores(string testRoot) => CheckHistoryRestoresAsync(testRoot).GetAwaiter().GetResult();

    private static async Task CheckHistoryRestoresAsync(string testRoot)
    {
        var root = Path.Combine(testRoot, "CompressionHistoryRestores");
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
        var mods = Path.Combine(root, "mods");
        var cache = Path.Combine(root, "cache");
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        var store = new TextureBackupStore(config);
        store.Load();
        static byte[] Bytes(byte fill, int length) => Enumerable.Repeat(fill, length).ToArray();
        CompressedTexture Texture(string relative, byte fill, Guid run)
        {
            var file = Path.Combine(mods, "Ring Mod", relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            byte[] original = Bytes(fill, 8), compressed = Bytes(fill, 4);
            File.WriteAllBytes(file, compressed);
            var sha = TextureBackupStore.Hash(original);
            var entry = new CompressedTexture
            {
                File = file, ModDirectory = "Ring Mod", ModName = "Ring Mod", RelativePath = relative, Backup = TextureBackupStore.StoreBackup(cache, original, sha),
                OriginalSha256 = sha, OriginalLength = 8, CompressedSha256 = TextureBackupStore.Hash(compressed), CompressedLength = 4, Run = run,
                Compressed = DateTimeOffset.UtcNow,
            };
            store.Record(entry);
            return entry;
        }
        bool Holds(string file, byte fill, int length) => File.ReadAllBytes(file).SequenceEqual(Bytes(fill, length));
        // The mod file service's write: refused when the file no longer holds what the caller expects.
        Task Replace(PreviewSource source, string expected, byte[] bytes)
        {
            if (!string.Equals(TextureBackupStore.Hash(File.ReadAllBytes(source.ActualPath)), expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{source.Label} changed since it was read.");
            File.WriteAllBytes(source.ActualPath, bytes);
            return Task.CompletedTask;
        }
        var reloaded = new List<string>();
        var io = new TextureCompressionService.RestoreIo(store, Replace, changed =>
        {
            reloaded.AddRange(changed);
            return Task.FromResult<IReadOnlyList<string>>([]);
        });

        Guid runA = Guid.Parse("5d9a2e7c-14b6-4c38-9f01-a7e3b5c2d846"), runB = Guid.Parse("b81f4c09-6e2d-47a5-8c3b-0d9e6a1f5b72");
        var a1 = Texture("a/one_d.tex", 1, runA);
        var a2 = Texture("a/two_d.tex", 2, runA);
        var b1 = Texture("b/three_d.tex", 3, runB);
        var first = await TextureCompressionService.RestoreEntriesAsync(io, TextureCompressionService.OfRun(store.Compressed, runA), [], false);
        Require(first is { Restored: 2, Failed.Count: 0, Changed.Count: 0 } && Holds(a1.File, 1, 8) && Holds(a2.File, 2, 8) && Holds(b1.File, 3, 4) &&
                store.Compressed.SequenceEqual([b1]) && store.IsRestored(a1.File) && store.IsRestored(a2.File) && !store.IsRestored(b1.File) &&
                reloaded.SequenceEqual(["Ring Mod"]),
            $"compression restore: one run's textures go back and are marked restored, another run's stay ({first.Restored}, {store.Compressed.Count})");
        Require(Throws(() => TextureCompressionService.OfRun(store.Compressed, runA)) is not null,
            "compression restore: a run with nothing left in the list refuses");

        File.WriteAllBytes(b1.File, Bytes(7, 4));
        var left = await TextureCompressionService.RestoreEntriesAsync(io, TextureCompressionService.OfRun(store.Compressed, runB), [], false);
        Require(left is { Restored: 0, Changed: [var changedLabel] } && changedLabel == b1.Label && Holds(b1.File, 7, 4) && store.Compressed.Count == 1,
            "compression restore: a texture changed since is left as it is without overwrite");
        var overwritten = await TextureCompressionService.RestoreEntriesAsync(io, TextureCompressionService.OfRun(store.Compressed, runB), [], true);
        Require(overwritten is { Restored: 1, Changed.Count: 0, Failed.Count: 0 } && Holds(b1.File, 3, 8) && store.Compressed.Count == 0,
            "compression restore: with overwrite a texture changed since gets its original back");

        // Records from before runs had ids: an imported row restores only its own files.
        var c1 = Texture("c/four_d.tex", 4, Guid.Empty);
        var c2 = Texture("c/five_d.tex", 5, Guid.Empty);
        var newer = Texture("c/six_d.tex", 6, runA);
        var imported = await TextureCompressionService.RestoreEntriesAsync(io,
            TextureCompressionService.OfFiles(store.Compressed, [c1.File.ToUpperInvariant(), newer.File]), [], false);
        Require(imported.Restored == 1 && Holds(c1.File, 4, 8) && Holds(c2.File, 5, 4) && Holds(newer.File, 6, 4) && store.Compressed.Count == 2,
            "compression restore: an imported row restores only its own files, and only those recorded without a run");

        // One refit group by its time, with overwrite over a file changed since.
        byte[] originalModel = [1, 1, 1, 1], refitModel = [2, 2], originalTexture = [3, 3, 3, 3], refitTexture = [4, 4];
        string Hair(string name, byte[] bytes)
        {
            var path = Path.Combine(mods, "Hair Mod", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        RefitFile RefitOf(string name, byte[] original, byte[] refit) => new()
        {
            File = Hair(name, refit), RelativePath = name, Backup = TextureBackupStore.StoreBackup(cache, original, TextureBackupStore.Hash(original), Path.GetExtension(name)),
            OriginalSha256 = TextureBackupStore.Hash(original), OriginalLength = original.Length, NewSha256 = TextureBackupStore.Hash(refit), NewLength = refit.Length,
        };
        var when = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero).AddTicks(1234);
        var group = new RefitGroup { ModDirectory = "Hair Mod", ModName = "Hair Mod", Refit = when, Files = [RefitOf("hair.mdl", originalModel, refitModel), RefitOf("hair_n.tex", originalTexture, refitTexture)] };
        store.RecordRefit(group);
        store.RecordRefit(new RefitGroup { ModDirectory = "Other Hair", ModName = "Other Hair", Refit = when.AddSeconds(1), Files = [] });
        File.WriteAllBytes(group.Files[1].File, [8, 8]);
        var blocked = await TextureCompressionService.RestoreEntriesAsync(io, [], TextureCompressionService.OfRefit(store.Refits, when), false);
        Require(blocked.Hairstyles == 0 && blocked.Changed.Count == 1 && File.ReadAllBytes(group.Files[0].File).SequenceEqual(refitModel),
            "compression restore: a refit group with a file changed since stays whole without overwrite");
        var refit = await TextureCompressionService.RestoreEntriesAsync(io, [], TextureCompressionService.OfRefit(store.Refits, when), true);
        Require(refit is { Hairstyles: 1, Failed.Count: 0 } && File.ReadAllBytes(group.Files[0].File).SequenceEqual(originalModel) &&
                File.ReadAllBytes(group.Files[1].File).SequenceEqual(originalTexture) && store.Refits.Count == 1 && store.Refits[0].ModDirectory == "Other Hair",
            "compression restore: with overwrite the refit group of that time goes back whole, and only it leaves the list");
        // Adding no history entry is structural: RestoreEntriesAsync has no route to the log (only a run's CompressionHistory does).

        // What the undo's check asks before the run: the list can be written and still holds what the restore picks.
        Require(TextureCompressionService.Refusal(store, () => TextureCompressionService.OfRun(store.Compressed, newer.Run)) is null,
            "compression restore: a run still listed passes the check");
        Require(TextureCompressionService.Refusal(store, () => TextureCompressionService.OfRun(store.Compressed, runB)) is not null,
            "compression restore: a run no longer listed fails the check");
        var readOnly = new TextureBackupStore(config, readOnly: true);
        readOnly.Load();
        Require(TextureCompressionService.Refusal(readOnly, () => TextureCompressionService.OfRun(readOnly.Compressed, newer.Run)) ==
                InstantEdit.Services.CacheFolderRules.UnavailableMessage,
            "compression restore: a list that can't be written fails the check");
    }

    private static string? Throws(Action call)
    {
        try
        {
            call();
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    // ---- Save history ---------------------------------------------------------------------------------

    private static async Task CheckHistoryAsync(string testRoot)
    {
        var root = Path.Combine(testRoot, "CompressionHistory");
        var mods = Path.Combine(root, "mods");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(config);
        var store = new TextureBackupStore(config);
        store.Load();
        var log = new HistoryLog(Path.Combine(root, "history"));
        var warnings = new List<Exception>();

        // A texture of a mod on disk, its original backed up, and what compression would write over it.
        (CompressedTexture Entry, byte[] Compressed) Texture(string mod, string relative, byte fill)
        {
            var file = Path.Combine(mods, mod, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var original = Tex(Bgra, 64, 64, 1, fill);
            var compressed = Tex(Bc7, 64, 64, 1, fill);
            File.WriteAllBytes(file, original);
            var sha = TextureBackupStore.Hash(original);
            return (new CompressedTexture
            {
                File = file, ModDirectory = mod, ModName = mod, RelativePath = relative, Backup = TextureBackupStore.StoreBackup(cache, original, sha),
                OriginalSha256 = sha, OriginalLength = original.Length, OriginalFormat = Bgra, CompressedSha256 = TextureBackupStore.Hash(compressed),
                CompressedLength = compressed.Length, CompressedFormat = Bc7, Width = 64, Height = 64, Compressed = DateTimeOffset.UtcNow,
            }, compressed);
        }
        Func<Task> Writes(CompressedTexture entry, byte[] bytes) => () => File.WriteAllBytesAsync(entry.File, bytes);
        static Func<Task> Fails() => () => throw new IOException("The file is in use.");

        var run = new CompressionHistory(log, warnings.Add);
        var (ring, ringBytes) = Texture("Ring Mod", "chara/a/ring_d.tex", 3);
        var (band, bandBytes) = Texture("Band Mod", "chara/b/band_d.tex", 5);
        var (stuck, _) = Texture("Ring Mod", "chara/a/stuck_d.tex", 7);
        await run.WriteAsync(store, ring, Writes(ring, ringBytes));
        var failed = false;
        try { await run.WriteAsync(store, stuck, Fails()); }
        catch (IOException) { failed = true; }
        await run.WriteAsync(store, band, Writes(band, bandBytes));
        Require(log.Entries.Count == 0, "compression history: nothing is added before the run is over");
        run.Finish(DateTimeOffset.UtcNow);
        var reloaded = new TextureBackupStore(config);
        reloaded.Load();
        var entries = log.Entries;
        Require(failed && entries.Count == 1 && entries[0] is { Source: HistorySource.Compression, Label: "Compressed textures", ModName: "Ring Mod and 1 more" } &&
                entries[0].Record == run.Run.ToString("N") && run.Run != Guid.Empty && entries[0].Files.Count == 2 &&
                string.Equals(entries[0].Files[0].FullPath, ring.File, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entries[0].Files[1].FullPath, band.File, StringComparison.OrdinalIgnoreCase) &&
                entries[0].Files[0].BeforeHash == ring.OriginalSha256 && entries[0].Files[0].AfterHash == ring.CompressedSha256 &&
                entries[0].Files[1].BackupPath == band.Backup && File.Exists(entries[0].Files[1].BackupPath) &&
                TextureBackupStore.Hash(File.ReadAllBytes(entries[0].Files[0].FullPath)) == entries[0].Files[0].AfterHash,
            "compression history: a run that compresses two textures adds one entry with both files, and none for a write that failed");
        Require(reloaded.Compressed.Count == 2 && reloaded.Compressed.All(entry => entry.Run == run.Run) && reloaded.CompressedFor(stuck.File) is null,
            "compression history: the run's id is stored on each texture it recorded");
        Require(warnings.Count == 0, "compression history: the entry is added without a warning");

        var idle = new CompressionHistory(log, warnings.Add);
        idle.Finish(DateTimeOffset.UtcNow);
        var (other, _) = Texture("Ring Mod", "chara/a/other_d.tex", 9);
        var onlyFailed = new CompressionHistory(log, warnings.Add);
        try { await onlyFailed.WriteAsync(store, other, Fails()); }
        catch (IOException) { }
        onlyFailed.Finish(DateTimeOffset.UtcNow);
        Require(log.Entries.Count == 1, "compression history: a run that writes nothing adds no entry");

        // Refits, through a stand-in for the mod file service.
        (RefitGroup Group, IReadOnlyList<(byte[] Original, byte[] Changed)> Bytes) Group(string mod, DateTimeOffset when)
        {
            var bytes = new List<(byte[], byte[])>();
            var files = new List<RefitFile>();
            foreach (var (relative, fill) in new[] { ("chara/hair.mdl", (byte)1), ("chara/hair_n.tex", (byte)2) })
            {
                var file = Path.Combine(mods, mod, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                byte[] original = [fill, fill, fill, fill], changed = [fill, 0];
                File.WriteAllBytes(file, original);
                var sha = TextureBackupStore.Hash(original);
                files.Add(new RefitFile
                {
                    File = file, RelativePath = relative, Backup = TextureBackupStore.StoreBackup(cache, original, sha, Path.GetExtension(file)), OriginalSha256 = sha,
                    OriginalLength = 4, NewSha256 = TextureBackupStore.Hash(changed), NewLength = 2,
                });
                bytes.Add((original, changed));
            }
            return (new RefitGroup { ModDirectory = mod, ModName = mod, Files = files, Refit = when }, bytes);
        }
        var calls = 0;
        var failOn = 0;
        Task Replace(InstantEdit.Services.PreviewMods.PreviewSource source, string expected, byte[] bytes, string recheck)
        {
            if (++calls == failOn)
                throw new IOException("The file is in use.");
            File.WriteAllBytes(source.ActualPath, bytes);
            return Task.CompletedTask;
        }
        var refits = new CompressionHistory(log, warnings.Add);
        var first = Group("Hair Mod", new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
        var second = Group("Other Hair", new DateTimeOffset(2026, 11, 21, 12, 0, 1, TimeSpan.Zero));
        await TextureCompressionService.WriteRefitAsync(store, first.Group, first.Bytes, Replace, refits);
        await TextureCompressionService.WriteRefitAsync(store, second.Group, second.Bytes, Replace, refits);
        var refitEntries = log.Entries.Where(entry => entry.Source == HistorySource.Refit).OrderBy(entry => entry.At).ToList();
        Require(refitEntries.Count == 2 && refitEntries[0] is { Label: "Refit", ModName: "Hair Mod" } && refitEntries[0].Record == first.Group.Refit.ToString("O") &&
                refitEntries[1].Record == second.Group.Refit.ToString("O") && refitEntries[0].Files.Count == 2 &&
                refitEntries[0].Files.Select(file => file.FullPath).SequenceEqual(first.Group.Files.Select(file => file.File), StringComparer.OrdinalIgnoreCase) &&
                refitEntries[0].Files.All(file => File.Exists(file.BackupPath)) &&
                TextureBackupStore.Hash(File.ReadAllBytes(refitEntries[0].Files[1].FullPath)) == refitEntries[0].Files[1].AfterHash,
            $"compression history: each refit group adds an entry of its own once its files are written ({refitEntries.Count} entries)");

        (calls, failOn) = (0, 2);
        var broken = Group("Broken Hair", new DateTimeOffset(2026, 11, 21, 12, 0, 2, TimeSpan.Zero));
        var refitFailed = false;
        try { await TextureCompressionService.WriteRefitAsync(store, broken.Group, broken.Bytes, Replace, refits); }
        catch (IOException) { refitFailed = true; }
        Require(refitFailed && log.Entries.Count(entry => entry.Source == HistorySource.Refit) == 2 &&
                !store.Refits.Any(group => group.ModDirectory == "Broken Hair") &&
                File.ReadAllBytes(broken.Group.Files[0].File).SequenceEqual(broken.Bytes[0].Original),
            "compression history: a refit whose writes fail is put back and adds no entry");

        // A list written before runs had ids still loads; its textures have none.
        var oldConfig = Path.Combine(root, "old");
        Directory.CreateDirectory(oldConfig);
        File.WriteAllText(Path.Combine(oldConfig, TextureBackupStore.JournalName),
            """{ "Version": 1, "Compressed": [ { "File": "C:\\Mods\\Ring Mod\\a.tex", "ModDirectory": "Ring Mod", "RelativePath": "a.tex", "Backup": "b", "OriginalSha256": "A0", "CompressedSha256": "C0" } ] }""");
        var old = new TextureBackupStore(oldConfig);
        old.Load();
        Require(old.LoadError.Length == 0 && old.Compressed.Count == 1 && old.Compressed[0].Run == Guid.Empty,
            "compression history: a list from before run ids loads, its textures with no run");
    }

    private static void CheckRestoreSelection()
    {
        var now = DateTimeOffset.UtcNow;
        var worn = Compressed(ModFile("Gear Mod", "top_norm.tex"), "b1", now);
        var other = Compressed(ModFile("Gear Mod", "dwn_norm.tex"), "b2", now);
        var cut = Compressed(ModFile("Hair Mod", "hair_opt2_norm.tex"), "b3", now);
        var hair = Refit(now, (ModFile("Hair Mod", "hair.mdl"), "m"), (ModFile("Hair Mod", "hair_norm.tex"), "t"));
        // A second material of the same model, refit after the first: restoring one must restore both.
        var sharing = Refit(now, (ModFile("Hair Mod", "hair.mdl"), "m2"), (ModFile("Hair Mod", "hair_opt2_norm.tex"), "t2"));
        var unrelated = Refit(now, (ModFile("Other Hair", "hair.mdl"), "m3"));
        var (entries, groups) = TextureBackupStore.Covering([worn, other, cut], [hair, sharing, unrelated],
            [ModFile("Gear Mod", "TOP_NORM.TEX"), ModFile("Hair Mod", "hair_norm.tex"), ModFile("Gear Mod", "never_optimized.tex")]);
        Require(entries.Count == 2 && entries.Contains(worn) && entries.Contains(cut) && !entries.Contains(other),
            "texture restore: only the optimized textures the character has loaded go back, with those of the hair restored with them");
        Require(groups.Count == 2 && ReferenceEquals(groups[0], hair) && ReferenceEquals(groups[1], sharing),
            "texture restore: refit hair goes back whole, with every refit sharing a file with it, oldest first");
        var (none, noGroups) = TextureBackupStore.Covering([worn], [hair], [ModFile("Gear Mod", "sho.tex")]);
        Require(none.Count == 0 && noGroups.Count == 0, "texture restore: nothing goes back for files the character hasn't loaded");
    }

    private static void CheckBackupExpiry(string testRoot)
    {
        var root = Path.Combine(testRoot, "TextureBackupExpiry");
        var config = Path.Combine(root, "config");
        var cache = Path.Combine(root, "cache");
        var folder = Path.Combine(cache, TextureBackupStore.FolderName);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(folder);
        string Copy(char fill, DateTime written)
        {
            var path = Path.Combine(folder, new string(fill, 64) + ".tex");
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(path, written);
            return path;
        }
        var now = DateTimeOffset.UtcNow;
        var old = now - TextureBackupStore.Retention - TimeSpan.FromHours(1);
        var recent = now - TimeSpan.FromDays(1);
        string oldCopy = Copy('A', old.UtcDateTime), recentCopy = Copy('B', recent.UtcDateTime), oldHair = Copy('C', old.UtcDateTime),
            oldStray = Copy('D', old.UtcDateTime), recentStray = Copy('E', recent.UtcDateTime);
        var foreign = Path.Combine(folder, "notes.txt");
        File.WriteAllText(foreign, "x");
        File.SetLastWriteTimeUtc(foreign, old.UtcDateTime);
        // A copy an old and a recent entry share stays for the recent one.
        var shared = Copy('F', old.UtcDateTime);

        var store = new TextureBackupStore(config);
        store.Load();
        store.Record(Compressed(ModFile("Gear Mod", "old.tex"), oldCopy, old));
        store.Record(Compressed(ModFile("Gear Mod", "recent.tex"), recentCopy, recent));
        store.Record(Compressed(ModFile("Gear Mod", "old_shared.tex"), shared, old));
        store.Record(Compressed(ModFile("Gear Mod", "recent_shared.tex"), shared, recent));
        store.RecordRefit(Refit(old, (ModFile("Hair Mod", "hair.mdl"), oldHair)));
        var (forgotten, strays) = store.Expire(cache, now - TextureBackupStore.Retention);
        Require(forgotten == 3 && strays == 1 && store.Refits.Count == 0 &&
                store.Compressed.Select(entry => Path.GetFileName(entry.File)).Order(StringComparer.Ordinal).SequenceEqual(["recent.tex", "recent_shared.tex"]),
            "texture backups: the automatic cleanup forgets what was optimized more than a week ago");
        Require(!File.Exists(oldCopy) && !File.Exists(oldHair) && !File.Exists(oldStray) && File.Exists(recentCopy) && File.Exists(shared) &&
                File.Exists(recentStray) && File.Exists(foreign),
            "texture backups: the cleanup deletes old originals and old copies no entry names, and nothing else");
        Require(store.Expire(cache, now - TextureBackupStore.Retention) == (0, 0),
            "texture backups: a second cleanup finds nothing left to do");
    }

    // ---- Runs -----------------------------------------------------------------------------------------

    private static void CheckTrigger()
    {
        // Penumbra reports the textures a material loads without their character, so a Glamourer
        // outfit change only arrives as the character's model and material loads.
        Require(CompressionTrigger.LoadsTextures("chara/equipment/e6001/material/v0001/mt_c0201e6001_top_a.mtrl") &&
                CompressionTrigger.LoadsTextures("chara/equipment/e6001/model/c0201e6001_top.mdl") &&
                CompressionTrigger.LoadsTextures("chara/common/texture/decal_face/_decal_5.tex") &&
                CompressionTrigger.LoadsTextures("CHARA/ACCESSORY/A0004/MATERIAL/V0001/MT_C0201A0004_WRS_A.MTRL"),
            "texture compression: the character's models and materials schedule a run, not only its textures");
        Require(new[]
            {
                "chara/human/c0201/animation/a0001/bt_common/emote/sit.pap", "chara/action/emote/sit.tmb", "vfx/common/eff/cmat_hand.avfx",
                "vfx/common/texture/cmat_hand.atex", "sound/foot/foot.scd", "chara/human/c0201/skeleton/base/b0001/skl_c0201b0001.sklb",
            }.All(path => !CompressionTrigger.LoadsTextures(path)),
            "texture compression: animations, effects, sounds and skeletons don't schedule a run");
    }

    private static void CheckRunSummary()
    {
        var compressed = new CompressionRun
        {
            Finished = DateTimeOffset.Now.AddMinutes(-1), Compressed = 2, BytesBefore = 8L << 20, BytesAfter = 2L << 20, Kept = ["a.tex: r"], Warnings = ["w"],
        };
        var idle = new CompressionRun { Finished = DateTimeOffset.Now, Kept = ["b.tex: r"] };
        var shown = CompressionRun.After(compressed, idle);
        Require(shown.Compressed == 2 && shown.Finished == compressed.Finished && shown.Warnings.SequenceEqual(["w"]) && shown.Kept.SequenceEqual(["b.tex: r"]),
            "texture compression: a run with nothing to report keeps the last compression and its problems, and updates the kept textures");
        Require(CompressionRun.After(compressed, new CompressionRun()).Kept.Count == 0,
            "texture compression: kept textures the character no longer wears leave the card");
        var failed = new CompressionRun { Failed = ["c.tex: e"] };
        Require(CompressionRun.After(compressed, new CompressionRun { InSession = ["a.tex"] }) is { InSession: ["a.tex"], Compressed: > 0 } &&
                CompressionRun.After(compressed with { InSession = ["a.tex"] }, new CompressionRun()) is { InSession: [] },
            "texture compression: the textures a session holds back are the last run's, whether it changed anything or not");
        var next = new CompressionRun { Compressed = 1 };
        Require(CompressionRun.After(null, idle) == idle && CompressionRun.After(compressed, failed) == failed &&
                CompressionRun.After(compressed, next) == next,
            "texture compression: the first run, and a run that compressed or ran into problems, replace what the card shows");
    }

    // ---- The card -------------------------------------------------------------------------------------

    private static void CheckViews()
    {
        var temp = Path.GetTempPath();
        Require(TextureCompressionViews.InTempFolder(Path.Combine(temp, "XIV Instant Edit"), temp) &&
                !TextureCompressionViews.InTempFolder(Path.GetPathRoot(temp) + "Games" + Path.DirectorySeparatorChar + "Cache", temp),
            "texture compression card: a cache folder inside the temp folder is recognised");
    }
}
