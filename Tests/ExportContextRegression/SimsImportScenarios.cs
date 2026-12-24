using System.IO.Compression;
using System.Text;
using InstantEdit.Studio.Services.Sims;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Sims 4 importer against hostile .package input: forged sizes, oversized textures,
/// zero-stride meshes, RefPack header flags, bad face indices, names from the package,
/// re-extracting into the same folder, and cancelling. Every byte buffer here is built by hand.
/// </summary>
internal static class SimsImportScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "SimsImport");
        Directory.CreateDirectory(root);

        ForgedUnpackedSizesAreRefusedBeforeAllocating(root);   // sims-1
        ZlibOutputStopsAtTheCap();
        RefPackFlagsReadTheRightWayRound();                    // sims-5
        TruncatedRefPackIsAnError();
        TextureDimensionsAreCappedAndCheckedAgainstTheData();  // sims-2
        GeomLayoutIsCheckedBeforeAllocating();                 // sims-3
        BadFaceIndexDropsOnlyThatFace(root);                   // sims-7
        NamesFromThePackageStayInsideTheOutputFolder(root);    // sims-6
        ReExtractingReplacesOnlyItsOwnFiles(root);             // sims-4
        SimsWorkStopsWhenCancelled(root);                      // sims-8
        BodyTypeIsFoundByShape();
        HairKeepsTheFullMeshOfEachShader();
        HairKeepsTheLightestGreyDiffuse();
        HairIsCutToItsPartOfTheSheet();
        SwatchPackageTakesTheMeshPackagesCut();
    }

    /// <summary>
    /// A mesh package and its swatch package extracted together: the swatches get the mesh package's cut.
    /// Tested on the sharing step, since no test builds a hair CAS part to scan.
    /// </summary>
    private static void SwatchPackageTakesTheMeshPackagesCut()
    {
        var geom = new SimsResourceKey(SimsResourceType.Geom, 0, 0x1234);
        SimsScanResult Package(string name, bool withMesh, params SimsResourceKey[] meshKeys)
        {
            var scan = new SimsScanResult { PackagePath = $@"C:\cc\{name}.package" };
            scan.HairStyleMeshes[0] = meshKeys.ToHashSet();
            if (withMesh)
                scan.Assets.Add(new SimsAsset { Kind = SimsAssetKind.Mesh, HairStyle = 0, LodLevel = 0 });
            scan.Assets.Add(new SimsAsset { Kind = SimsAssetKind.Texture, Role = SimsTextureRole.Diffuse, HairStyle = 0 });
            return scan;
        }
        var cut = new UvRegion(0f, 0f, 0.5f, 0.25f);
        var other = new UvRegion(0.5f, 0f, 0.5f, 0.25f);
        Dictionary<int, UvRegion>[] Share(SimsScanResult[] scans, Dictionary<int, UvRegion>[] regions)
        {
            SimsPackageInspector.ShareHairRegions(scans, regions, scans.Select(_ => new StringBuilder()).ToList());
            return regions;
        }

        var shared = Share([Package("hair", true, geom), Package("swatches", false, geom)], [new() { [0] = cut }, new()]);
        Require(shared[1].TryGetValue(0, out var got) && got == cut,
            "a swatch package's hairstyle takes the cut of the package holding the meshes its parts list");

        var stranger = new SimsResourceKey(SimsResourceType.Geom, 0, 0x9999);
        shared = Share([Package("hair", true, geom), Package("swatches", false, stranger)], [new() { [0] = cut }, new()]);
        Require(shared[1].GetValueOrDefault(0) == cut, "with no mesh in common, the batch's only cut is used");
        shared = Share([Package("a", true, geom), Package("b", true, stranger), Package("swatches", false, new SimsResourceKey(SimsResourceType.Geom, 0, 7))],
            [new() { [0] = cut }, new() { [0] = other }, new()]);
        Require(shared[2].Count == 0, "with no mesh in common and two cuts in the batch, the swatches stay whole");
        shared = Share([Package("hair", true, geom), Package("hair2", true, geom)], [new() { [0] = cut }, new()]);
        Require(shared[1].Count == 0, "a hairstyle with meshes of its own keeps what they measured");
        shared = Share([Package("swatches", false, geom)], [new()]);
        Require(shared[0].Count == 0, "a package extracted alone is left as it was");
    }

    private static void HairIsCutToItsPartOfTheSheet()
    {
        static System.Numerics.Vector2 Px(float x, float y) => new(x / 1024f, y / 2048f);

        // A hair on the usual 1024×2048 sheet that reaches 497×500 pixels from the top left.
        var region = SimsHairDefaults.HairRegion([Px(3, 0), Px(497, 120), Px(250, 500)], 1024, 2048);
        Require(region is { } r && r.Pixels(1024, 2048) == (0, 0, 512, 512),
            "a hair in the top left of the sheet is cut to the 512×512 square holding it");
        Require(region!.Value.Map(Px(512, 512)) == new System.Numerics.Vector2(1, 1) && region.Value.Map(Px(256, 128)) == new System.Numerics.Vector2(0.5f, 0.25f),
            "its UVs are stretched over the whole cut-out");
        Require(region.Value.Pixels(512, 1024) == (0, 0, 256, 256), "a half-size normal of the same sheet is cut to the same part");

        Require(SimsHairDefaults.HairRegion([Px(520, 10), Px(700, 300)], 1024, 2048)?.Pixels(1024, 2048) == (512, 0, 512, 512),
            "a hair in another square of the grid is cut there");
        Require(SimsHairDefaults.HairRegion([Px(400, 10), Px(700, 300)], 1024, 2048)?.Pixels(1024, 2048) == (0, 0, 1024, 1024),
            "a hair across two squares takes the larger square holding both");
        Require(SimsHairDefaults.HairRegion([Px(0, 0), Px(1024, 2048)], 1024, 2048) == null, "a hair using the whole sheet is left as it is");
        Require(SimsHairDefaults.HairRegion([Px(0, 0), Px(1100, 10)], 1024, 2048) == null, "UVs off the sheet leave it as it is");
        Require(SimsHairDefaults.HairRegion([], 1024, 2048) == null, "without UVs nothing is cut");

        var rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
            rgba[i * 4] = (byte)i;
        var cut = new UvRegion(0.5f, 0.25f, 0.5f, 0.5f).Crop(rgba, 4, 4, out var w, out var h);
        Require(w == 2 && h == 2 && cut.Where((_, i) => i % 4 == 0).SequenceEqual(new byte[] { 6, 7, 10, 11 }),
            "cutting an image keeps exactly the region's pixels, row by row");
    }

    /// <summary>The CAS part's body type, after a run of version-gated fields, a tag list and three keys.</summary>
    private static byte[] CasMiddle(int gap, int tagSize, int tags, uint bodyType, uint ageGender, int afterTags)
    {
        var bytes = new List<byte>();
        bytes.AddRange(new byte[14 + gap]);                          // sort priority .. flags
        bytes.AddRange(BitConverter.GetBytes(tags));
        for (int i = 0; i < tags; i++)
        {
            bytes.AddRange(BitConverter.GetBytes((ushort)(0x44 + i % 3)));
            bytes.AddRange(tagSize == 6 ? BitConverter.GetBytes(0x54u + (uint)i) : BitConverter.GetBytes((ushort)(0x54 + i)));
        }
        bytes.AddRange(Enumerable.Repeat((byte)0x7A, afterTags));   // price, title and description keys
        bytes.AddRange(BitConverter.GetBytes(bodyType));
        bytes.AddRange(BitConverter.GetBytes(0u));                    // body sub-type
        bytes.AddRange(BitConverter.GetBytes(ageGender));
        bytes.AddRange(new byte[32]);
        return bytes.ToArray();
    }

    private static void BodyTypeIsFoundByShape()
    {
        Require(CasPartReader.LocateBodyType(CasMiddle(40, 6, 32, 2, 0x2078, 17), 0) == 2,
            "a current CAS part (6-byte tags, create-description key) reads as a hair");
        Require(CasPartReader.LocateBodyType(CasMiddle(18, 6, 25, 5, 0x2078, 13), 0) == 5,
            "a CAS part without the create-description key reads as a full body");
        Require(CasPartReader.LocateBodyType(CasMiddle(12, 4, 28, 5, 0x2078, 13), 0) == 5,
            "an old CAS part with 4-byte tags reads its body type");
        Require(CasPartReader.LocateBodyType(CasMiddle(40, 6, 32, 2, 0x12345678, 17), 0) == 0,
            "a body type without valid age and gender flags behind it is not taken");
        Require(CasPartReader.LocateBodyType(new byte[200], 0) == 0, "a CAS part without a tag list has no body type");
    }

    private static void HairKeepsTheFullMeshOfEachShader()
    {
        const uint glass = 0x5EDA9CDE, skin = 0x548394B9;
        // Buffy: hair cards and cap, each as the full mesh and two hat versions, whose tops are cut off.
        var hat = SimsHairDefaults.HatVersions(new[]
        {
            ("cards hat 1", glass, 16504, 1.817f), ("cards hat 2", glass, 16795, 1.848f), ("cards", glass, 21456, 1.893f),
            ("cap hat 1", skin, 1768, 1.818f), ("cap hat 2", skin, 1610, 1.836f), ("cap", skin, 2882, 1.877f),
        });
        Require(hat.SetEquals(new[] { "cards hat 1", "cards hat 2", "cap hat 1", "cap hat 2" }),
            "a hair keeps the mesh with the most vertices of each shader; the smaller ones cut below its top are hat versions");
        Require(SimsHairDefaults.HatVersions(new[] { ("a", glass, 100, 1.9f), ("b", skin, 50, 1.8f) }).Count == 0,
            "meshes of different shaders are never hat versions of each other");
        Require(SimsHairDefaults.HatVersions(new[] { ("back", glass, 9000, 1.89f), ("bangs", glass, 4000, 1.885f) }).Count == 0,
            "a smaller mesh of the shader that reaches the top is another part of the hair, not a hat version");
        Require(SimsHairDefaults.HatVersions(new[] { ("a", glass, 100, 1.9f), ("b", glass, 100, 1.8f) }).SetEquals(new[] { "b" }),
            "of two meshes with as many vertices the first is the full one");
    }

    private static void HairKeepsTheLightestGreyDiffuse()
    {
        Require(SimsHairDefaults.PickDiffuse(new (float, float)[] { (176, 35), (128, 2.5f), (209, 4.9f), (13, 2) }) == 2,
            "the lightest grey diffuse is kept");
        Require(SimsHairDefaults.PickDiffuse(new (float, float)[] { (176, 35), (128, 2.5f), (40, 1) }) == 1,
            "a lighter tinted swatch loses to a grey one");
        Require(SimsHairDefaults.PickDiffuse(new (float, float)[] { (150, 40), (176, 35) }) == 1,
            "without a grey swatch the lightest is kept");
        Require(SimsHairDefaults.PickDiffuse(new (float, float)[] { (-1, 0) }) == -1 && SimsHairDefaults.PickDiffuse([]) == -1,
            "a diffuse without opaque pixels is never picked");
        var rgba = new byte[4 * 70];
        for (int i = 0; i < 70; i++)
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = i % 2 == 0 ? ((byte)200, (byte)200, (byte)200, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0);
        var (lightness, saturation) = SimsHairDefaults.Measure(rgba);
        Require(Math.Abs(lightness - 200) < 0.01 && saturation == 0, "only opaque pixels count towards a diffuse's lightness");

        var map = SimsHairDefaults.AlphaMap(new byte[] { 90, 60, 30, 255, 200, 10, 10, 0, 5, 5, 5, 100 });
        Require(map.SequenceEqual(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255, 100, 100, 100, 255 }),
            "a hair diffuse's alpha map is its alpha as opaque grey: strands white, background black, soft edges grey");
    }

    private const long Megabyte = 1024 * 1024;

    private static void ForgedUnpackedSizesAreRefusedBeforeAllocating(string root)
    {
        var bomb = Zlib(new byte[1024 * 1024]);
        var noise = new byte[64 * 1024];
        new Random(7).NextBytes(noise);
        var packedNoise = Zlib(noise);
        var cutNoise = packedNoise[..(packedNoise.Length / 2)];
        var path = Path.Combine(root, "forged-sizes.package");
        WritePackage(path,
            new Res(SimsResourceType.Geom, 1, bomb, MemSize: 0x80000000, Compression: 0x5A42),
            new Res(SimsResourceType.Geom, 2, new byte[100], MemSize: 0x7FFFFFC0, Compression: 0x5A42),
            new Res(SimsResourceType.Geom, 3, new byte[100], MemSize: 200 * 1024 * 1024, Compression: 0x5A42),
            new Res(SimsResourceType.Geom, 4, new byte[100], MemSize: 0x7FFFFFC0, Compression: 0xFFFF),
            new Res(SimsResourceType.Geom, 5, bomb, MemSize: 1024 * 1024, Compression: 0x5A42),
            new Res(SimsResourceType.Geom, 6, cutNoise, MemSize: (uint)noise.Length, Compression: 0x5A42));

        using var package = new DbpfPackage(path);
        string[] names =
        {
            "a zlib entry whose size has bit 31 set",
            "a 100-byte zlib entry claiming 2 GB",
            "a 100-byte zlib entry claiming 200 MB (under the cap, past any ratio)",
            "a 100-byte RefPack entry claiming 2 GB",
        };
        for (int i = 0; i < names.Length; i++)
        {
            string error = string.Empty;
            byte[]? data = null;
            long allocated = Allocated(() => data = package.TryRead(package.Entries[i], out error));
            Require(data == null && error.Length > 0 && allocated < 16 * Megabyte,
                $"{names[i]} is refused without a big allocation ({allocated / Megabyte} MB, '{error}')");
        }

        var good = package.TryRead(package.Entries[4], out var goodError);
        Require(good != null && good.Length == 1024 * 1024, $"a zlib entry with a true size still reads ({goodError})");

        var shortRead = package.TryRead(package.Entries[5], out var shortError);
        Require(shortRead == null && shortError.Length > 0,
            $"a zlib entry cut off before its stated size is an error ('{shortError}')");
    }

    private static void ZlibOutputStopsAtTheCap()
    {
        var packed = Zlib(new byte[1024 * 1024]);
        Reject(() => DbpfPackage.Inflate(packed, 0, 64 * 1024), "zlib with no stated size stops at the cap");
        Require(DbpfPackage.Inflate(packed, 0, 4 * 1024 * 1024).Length == 1024 * 1024,
            "zlib with no stated size under the cap still inflates");
    }

    private static readonly byte[] RefPackBody = { 0xE0, (byte)'A', (byte)'B', (byte)'C', (byte)'D', 0x14, 0x03, 0xFC };

    private const string RefPackText = "ABCDABCDABCD";

    private static void RefPackFlagsReadTheRightWayRound()
    {
        (string Name, byte[] Header)[] headers =
        {
            ("10 FB, 3-byte size", new byte[] { 0x10, 0xFB, 0, 0, 12 }),
            ("80 FB, 4-byte size", new byte[] { 0x80, 0xFB, 0, 0, 0, 12 }),
            ("01 FB, 3-byte packed size then 3-byte size", new byte[] { 0x01, 0xFB, 0, 0, 13, 0, 0, 12 }),
            ("81 FB, 4-byte packed size then 4-byte size", new byte[] { 0x81, 0xFB, 0, 0, 0, 16, 0, 0, 0, 12 }),
        };

        foreach (var (name, header) in headers)
        {
            var stream = header.Concat(RefPackBody).ToArray();
            var fromHeader = Encoding.ASCII.GetString(RefPack.Decompress(stream, 0));
            var fromEntry  = Encoding.ASCII.GetString(RefPack.Decompress(stream, 12));
            Require(fromHeader == RefPackText && fromEntry == RefPackText,
                $"RefPack header {name} decodes (got '{fromHeader}' / '{fromEntry}')");
        }
    }

    private static void TruncatedRefPackIsAnError()
    {
        Reject(() => RefPack.Decompress(new byte[] { 0x10, 0xFB, 0, 0, 20 }.Concat(RefPackBody).ToArray(), 0),
            "a RefPack stream that stops short of its declared size is an error");
        Reject(() => RefPack.Decompress(new byte[] { 0x10, 0xFB, 0, 0, 12, 0xE0, (byte)'A' }, 0),
            "a RefPack stream whose literals run out is an error");
        Reject(() => RefPack.Decompress(new byte[] { 0x10, 0xFB, 0, 0, 12, 0xE0, (byte)'A', (byte)'B', (byte)'C', (byte)'D', 0x14 }, 0),
            "a RefPack command missing its operand byte is an error");
        Reject(() => RefPack.Decompress(new byte[] { 0x10, 0xFB, 0 }, 0), "a RefPack header cut short is an error");

        long allocated = Allocated(() => RefPack.Decompress(new byte[] { 0x80, 0xFB, 0x80, 0, 0, 0 }.Concat(RefPackBody).ToArray(), 0));
        Require(allocated < Megabyte, "a RefPack header size with bit 31 set is refused without allocating");
        Reject(() => RefPack.Decompress(new byte[] { 0x80, 0xFB, 0x80, 0, 0, 0 }.Concat(RefPackBody).ToArray(), 0),
            "a RefPack header size with bit 31 set is a clean error");

        allocated = Allocated(() => RefPack.Decompress(new byte[] { 0x80, 0xFB, 0x7F, 0xFF, 0xFF, 0xFF }.Concat(RefPackBody).ToArray(), 0));
        Require(allocated < Megabyte, "a 2 GB RefPack header size from 14 bytes is refused without allocating");
    }

    private static void TextureDimensionsAreCappedAndCheckedAgainstTheData()
    {
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.Rle2, Rle2(16384, 16384)),
            "a 36-byte RLE2 claiming 16384x16384");
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.Rle2, Rle2(8192, 8192)),
            "an RLE2 at the size cap with no command stream");
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.Rle2, Rle2(8, 8, 2 << 2)),
            "an RLE2 whose commands cover 2 of its 4 blocks");

        // One whole block whose last stream starts so far out that its end wraps past int.MaxValue.
        var farOut = Rle2(4, 4, 1 << 2 | 1).Concat(new byte[16]).ToArray();
        BitConverter.TryWriteBytes(farOut.AsSpan(32, 4), int.MaxValue - 1);
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.Rle2, farOut), "an RLE2 stream offset near int.MaxValue");

        var transparent = SimsTextureDecoder.Decode(SimsResourceType.Rle2, Rle2(8, 8, 4 << 2));
        Require(transparent.Width == 8 && transparent.Height == 8 && transparent.Rgba.Length == 256,
            "an RLE2 whose commands cover every block still decodes");

        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.ImgDds, UncompressedDds(4096, 4096, pixels: 0)),
            "a 128-byte uncompressed DDS claiming 4096x4096");
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.ImgDds, UncompressedDds(23170, 23170, pixels: 0)),
            "an uncompressed DDS claiming 23170x23170");
        RequireCheapRejection(() => SimsTextureDecoder.Decode(SimsResourceType.ImgDds, UncompressedDds(2, 2, pixels: 3)),
            "an uncompressed DDS one pixel short");

        var small = SimsTextureDecoder.Decode(SimsResourceType.ImgDds, UncompressedDds(2, 2, pixels: 4));
        Require(small.Width == 2 && small.Rgba[0] == 0x30 && small.Rgba[3] == 0x40, "a complete uncompressed DDS still decodes");
    }

    private static readonly (uint, uint, byte) Position = (1, 1, 12);

    private static readonly (uint, uint, byte) Normal   = (2, 1, 12);

    private static readonly (uint, uint, byte) Uv       = (3, 1, 8);

    private static void GeomLayoutIsCheckedBeforeAllocating()
    {
        var zeroUvs = Enumerable.Repeat(((uint)3, (uint)1, (byte)0), 64).ToArray();
        RequireCheapRejection(() => SimsGeom.Parse(Geom(4_000_000, zeroUvs, Array.Empty<byte>(), 2, Array.Empty<uint>())),
            "a GEOM of 4 M vertices with 64 zero-size UV elements");
        RequireCheapRejection(() => SimsGeom.Parse(Geom(1_000_000, new[] { Position }, new byte[12], 2, Array.Empty<uint>())),
            "a GEOM of 1 M vertices holding one vertex of data");
        RequireCheapRejection(() => SimsGeom.Parse(Geom(1, new[] { ((uint)1, (uint)1, (byte)4) }, new byte[12], 2, Array.Empty<uint>())),
            "a GEOM position element smaller than a position");
        RequireCheapRejection(() => SimsGeom.Parse(Geom(1, Enumerable.Repeat(Uv, 5).ToArray(), new byte[40], 2, Array.Empty<uint>())),
            "a GEOM with five UV channels");
        RequireCheapRejection(() => SimsGeom.Parse(Geom(3, new[] { Position }, new byte[36], 2, Array.Empty<uint>(), indexCount: 1_000_000)),
            "a GEOM claiming a million face points it does not hold");

        // Every byte of a 1-byte index becomes a 4-byte one: a forged resource of mostly zeros, which
        // compresses to a few hundred kilobytes, must not turn into gigabytes of face list.
        var forged = Geom(0, Array.Empty<(uint, uint, byte)>(), Array.Empty<byte>(), 1, new uint[7_000_000]);
        RequireCheapRejection(() => SimsGeom.Parse(forged), "a GEOM holding seven million face points");
        var plausible = Geom(0, Array.Empty<(uint, uint, byte)>(), Array.Empty<byte>(), 1, new uint[300_000]);
        Require(SimsGeom.Parse(plausible).Indices.Length == 300_000, "a GEOM with a large but real face list still parses");

        var mesh = SimsGeom.Parse(Geom(3, new[] { Position, Uv }, new byte[60], 2, new uint[] { 0, 1, 2 }));
        Require(mesh.VertexCount == 3 && mesh.FaceCount == 1 && mesh.UvChannels.Count == 1, "a well-formed GEOM still parses");
    }

    private static void BadFaceIndexDropsOnlyThatFace(string root)
    {
        var vertices = new byte[4 * 24];
        var positions = new[] { (0f, 0f, 0f), (1f, 0f, 0f), (0f, 1f, 0f), (1f, 1f, 0f) };
        for (int v = 0; v < 4; v++)
        {
            BitConverter.TryWriteBytes(vertices.AsSpan(v * 24, 4), positions[v].Item1);
            BitConverter.TryWriteBytes(vertices.AsSpan(v * 24 + 4, 4), positions[v].Item2);
            BitConverter.TryWriteBytes(vertices.AsSpan(v * 24 + 20, 4), 1f);   // normal +Z
        }

        var mesh = SimsGeom.Parse(Geom(4, new[] { Position, Normal }, vertices, 4,
            new uint[] { 0, 1, 2, 0x80000000, 1, 2, 1, 3, 2 }));
        Require(mesh.FaceCount == 3, "a GEOM with a 32-bit index past int.MaxValue still parses");

        var glb = Path.Combine(root, "bad-index.glb");
        int skipped = SimsMeshExporter.ExportGlb(mesh, glb, "bad-index");
        Require(skipped == 1 && File.Exists(glb), $"the export drops the one bad face and writes the rest (skipped {skipped})");

        var allBad = SimsGeom.Parse(Geom(4, new[] { Position, Normal }, vertices, 4, new uint[] { 0xFFFFFFFF, 1, 2 }));
        Reject(() => SimsMeshExporter.ExportGlb(allBad, Path.Combine(root, "all-bad.glb"), "all-bad"),
            "a mesh whose every face is bad fails cleanly");
    }

    private static void NamesFromThePackageStayInsideTheOutputFolder(string root)
    {
        Require(SimsPackageInspector.MakeSafeName("..") == "sims_part", "'..' is never used as a name");
        Require(SimsPackageInspector.MakeSafeName(".", "sims_package") == "sims_package", "'.' falls back too");
        Require(SimsPackageInspector.MakeSafeName("  .hidden. ") == "hidden", "leading and trailing dots and spaces go");
        Require(SimsPackageInspector.MakeSafeName("CON") == "_CON" && SimsPackageInspector.MakeSafeName("lpt1.txt") == "_lpt1.txt",
            "device names get a prefix");
        Require(SimsPackageInspector.MakeSafeName("a/b:c") == "a_b_c", "invalid characters become underscores");
        var longName = SimsPackageInspector.MakeSafeName(new string('x', 300));
        Require(longName.Length == SimsPackageInspector.MaxNameLength, $"a 300-character CAS name is capped (got {longName.Length})");

        var source = Path.Combine(root, "dots");
        Directory.CreateDirectory(source);
        var package = Path.Combine(source, "...package");
        WritePackage(package, new Res(SimsResourceType.ImgOverlay, 1, UncompressedDds(4, 4, pixels: 16)));
        var output = Path.Combine(root, "dots-out");
        var scan = SimsPackageInspector.Scan(package);
        var result = SimsPackageInspector.Extract(scan, output);
        Require(string.Equals(Path.GetDirectoryName(result.RootFolder), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(result.RootFolder) == "sims_package" && result.Extracted == 1,
            $"a package named '...package' extracts inside the output folder ({result.RootFolder})");
    }

    private static void ReExtractingReplacesOnlyItsOwnFiles(string root)
    {
        var sourceA = Path.Combine(root, "downloads-a");
        var sourceB = Path.Combine(root, "downloads-b");
        Directory.CreateDirectory(sourceA);
        Directory.CreateDirectory(sourceB);
        var packageA = Path.Combine(sourceA, "hair.package");
        var packageB = Path.Combine(sourceB, "hair.package");
        WritePackage(packageA,
            new Res(SimsResourceType.ImgOverlay, 1, UncompressedDds(4, 4, pixels: 16)),
            new Res(SimsResourceType.ImgOverlay, 2, UncompressedDds(4, 4, pixels: 16)),
            new Res(SimsResourceType.ImgOverlay, 3, UncompressedDds(4, 4, pixels: 16)));
        WritePackage(packageB, new Res(SimsResourceType.ImgOverlay, 9, UncompressedDds(4, 4, pixels: 16)));

        var output = Path.Combine(root, "extract-out");
        var scan = SimsPackageInspector.Scan(packageA);
        Require(scan.Textures.Count(t => t.Role == SimsTextureRole.Diffuse && t.Selected) == 3, "the fixture package scans as three diffuse swatches");

        var first = SimsPackageInspector.Extract(scan, output);
        Require(Directory.GetFiles(first.DiffuseFolder).Length == 3 && first.WrittenFiles.Count == 5 &&
                first.WrittenFiles.Any(f => Path.GetFileName(f) == "stash.json"),
            "the first extraction writes three swatches, its report and its stash.json");

        scan.Textures.Skip(1).ToList().ForEach(t => t.Selected = false);
        var second = SimsPackageInspector.Extract(scan, output);
        Require(second.RootFolder == first.RootFolder && Directory.GetFiles(second.DiffuseFolder).Length == 1 && second.DiffuseCount == 1,
            "re-extracting fewer swatches leaves only this run's swatch in the diffuse folder");

        var mine = Path.Combine(second.DiffuseFolder, "mine.png");
        File.WriteAllBytes(mine, new byte[] { 1, 2, 3 });
        var third = SimsPackageInspector.Extract(scan, output);
        Require(third.RootFolder == first.RootFolder + "_2" && File.Exists(mine) && Directory.GetFiles(second.DiffuseFolder).Length == 2
                && Directory.GetFiles(third.DiffuseFolder).Length == 1,
            "a file the importer didn't write is kept and the run moves to a fresh folder");

        var other = SimsPackageInspector.Extract(SimsPackageInspector.Scan(packageB), output);
        Require(other.RootFolder == first.RootFolder + "_3" && Directory.GetFiles(third.DiffuseFolder).Length == 1,
            "another package with the same file name never clears the first one's output");

        var legacyOut = Path.Combine(root, "legacy-out");
        var legacyFile = Path.Combine(legacyOut, "hair", "textures", "diffuse", "old.png");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
        File.WriteAllBytes(legacyFile, new byte[] { 1 });
        var legacy = SimsPackageInspector.Extract(scan, legacyOut);
        Require(File.Exists(legacyFile) && legacy.RootFolder.EndsWith("hair_2", StringComparison.Ordinal),
            "output from before manifests existed is left alone");
    }

    private static void SimsWorkStopsWhenCancelled(string root)
    {
        var source = Path.Combine(root, "sims");
        Directory.CreateDirectory(source);
        var package = Path.Combine(source, "swatches.package");
        WritePackage(package,
            new Res(SimsResourceType.ImgOverlay, 1, UncompressedDds(4, 4, pixels: 16)),
            new Res(SimsResourceType.ImgOverlay, 2, UncompressedDds(4, 4, pixels: 16)),
            new Res(SimsResourceType.ImgOverlay, 3, UncompressedDds(4, 4, pixels: 16)));

        using (var cts = new CancellationTokenSource())
        {
            Exception? error = null;
            try { SimsPackageInspector.Scan(package, line => { if (line.StartsWith("Decoding", StringComparison.Ordinal)) cts.Cancel(); }, cts.Token); }
            catch (Exception ex) { error = ex; }
            Require(error is OperationCanceledException, $"a scan stops when cancelled ({error?.GetType().Name})");
        }

        var scan = SimsPackageInspector.Scan(package);
        var output = Path.Combine(root, "sims-out");
        using (var cts = new CancellationTokenSource())
        {
            int calls = 0;
            Exception? error = null;
            try { SimsPackageInspector.Extract(scan, output, progress: _ => { if (++calls == 1) cts.Cancel(); }, cancel: cts.Token); }
            catch (Exception ex) { error = ex; }
            var diffuse = Directory.GetFiles(output, "*.png", SearchOption.AllDirectories);
            Require(error is OperationCanceledException && diffuse.Length < 3,
                $"an extraction stops between files when cancelled ({error?.GetType().Name}, {diffuse.Length} written)");
            Require(!Directory.Exists(Path.Combine(output, "swatches")), "a stopped first extraction leaves no half-written folder");
        }

        var kept = SimsPackageInspector.Extract(scan, output);
        var files = Directory.GetFiles(kept.RootFolder, "*", SearchOption.AllDirectories).Length;
        using (var cts = new CancellationTokenSource())
        {
            int calls = 0;
            try { SimsPackageInspector.Extract(scan, output, progress: _ => { if (++calls == 1) cts.Cancel(); }, cancel: cts.Token); }
            catch (OperationCanceledException) { }
            Require(Directory.GetFiles(kept.RootFolder, "*", SearchOption.AllDirectories).Length == files && Directory.GetDirectories(output).Length == 1,
                "stopping a re-extraction keeps the earlier one whole, with nothing left beside it");
        }
    }

    internal sealed record Res(uint Type, ulong Instance, byte[] Data, uint? MemSize = null, ushort Compression = 0);

    /// <summary>A DBPF 2.1 package with no constant key parts; entries with a compression type get the compressed flag.</summary>
    internal static void WritePackage(string path, params Res[] resources)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(new byte[96]);

        var offsets = new long[resources.Length];
        for (int i = 0; i < resources.Length; i++)
        {
            offsets[i] = ms.Position;
            bw.Write(resources[i].Data);
        }

        long indexOffset = ms.Position;
        bw.Write(0u);
        for (int i = 0; i < resources.Length; i++)
        {
            var r = resources[i];
            bw.Write(r.Type);
            bw.Write(0u);
            bw.Write((uint)(r.Instance >> 32));
            bw.Write((uint)r.Instance);
            bw.Write((uint)offsets[i]);
            bw.Write((uint)r.Data.Length | (r.Compression != 0 ? 0x80000000u : 0u));
            bw.Write(r.MemSize ?? (uint)r.Data.Length);
            bw.Write(r.Compression);
            bw.Write((ushort)1);
        }

        var bytes = ms.ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 0x46504244u);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), 2u);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 4), 1u);
        BitConverter.TryWriteBytes(bytes.AsSpan(36, 4), (uint)resources.Length);
        BitConverter.TryWriteBytes(bytes.AsSpan(64, 4), (uint)indexOffset);
        File.WriteAllBytes(path, bytes);
    }

    private static byte[] Zlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    /// <summary>An RLE2 header with one mip whose command stream follows it; each op is one ushort command.</summary>
    private static byte[] Rle2(ushort width, ushort height, params ushort[] ops)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x35545844u);          // DXT5
        bw.Write(0x32454C52u);          // RLE2
        bw.Write(width);
        bw.Write(height);
        bw.Write((ushort)1);
        bw.Write((ushort)0);
        int streams = 16 + 20;
        bw.Write(streams);              // command stream
        for (int i = 0; i < 4; i++)
            bw.Write(streams + ops.Length * 2);
        foreach (var op in ops)
            bw.Write(op);
        return ms.ToArray();
    }

    /// <summary>A 32-bit BGRA DDS of <paramref name="pixels"/> pixels, each 0x40302010 (B 10, G 20, R 30, A 40).</summary>
    internal static byte[] UncompressedDds(int width, int height, int pixels)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x20534444u);
        bw.Write(124);
        bw.Write(0x100Fu);
        bw.Write(height);
        bw.Write(width);
        bw.Write(width * 4);
        bw.Write(0);
        bw.Write(1);
        bw.Write(new byte[44]);
        bw.Write(32);
        bw.Write(0x41u);                // RGB | alpha pixels
        bw.Write(0u);
        bw.Write(32);
        bw.Write(0x00FF0000u);
        bw.Write(0x0000FF00u);
        bw.Write(0x000000FFu);
        bw.Write(0xFF000000u);
        bw.Write(0x1000u);
        bw.Write(new byte[16]);
        for (int i = 0; i < pixels; i++)
            bw.Write(0x40302010u);
        return ms.ToArray();
    }

    /// <summary>A bare GEOM chunk (version 0x0C) with one face block and an empty bone tail.</summary>
    private static byte[] Geom(int vertexCount, (uint Usage, uint SubType, byte Size)[] elements, byte[] vertexData,
        byte bytesPerIndex, uint[] indices, int? indexCount = null)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x4D4F4547u);          // GEOM
        bw.Write(0x0Cu);
        bw.Write(0u);                   // TGI offset
        bw.Write(0u);                   // TGI size
        bw.Write(0u);                   // no embedded material
        bw.Write(0u);                   // merge group
        bw.Write(0u);                   // sort order
        bw.Write(vertexCount);
        bw.Write(elements.Length);
        foreach (var (usage, subType, size) in elements)
        {
            bw.Write(usage);
            bw.Write(subType);
            bw.Write(size);
        }
        bw.Write(vertexData);
        bw.Write(1);                    // one face block
        bw.Write(bytesPerIndex);
        bw.Write(indexCount ?? indices.Length);
        foreach (var index in indices)
        {
            if (bytesPerIndex == 4) bw.Write(index);
            else if (bytesPerIndex == 1) bw.Write((byte)index);
            else bw.Write((ushort)index);
        }
        bw.Write(0);                    // tail block 1
        bw.Write(0);                    // tail block 2
        bw.Write(0);                    // bone count
        return ms.ToArray();
    }

    private static long Allocated(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        try { action(); }
        catch (Exception) { }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>The input is refused with InvalidDataException and the attempt allocates under 16 MB.</summary>
    private static void RequireCheapRejection(Action action, string name)
    {
        Exception? error = null;
        long allocated = Allocated(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        Require(error is InvalidDataException && allocated < 16 * Megabyte,
            $"{name} is refused cheaply ({allocated / Megabyte} MB, {error?.GetType().Name}: {error?.Message})");
    }
}
