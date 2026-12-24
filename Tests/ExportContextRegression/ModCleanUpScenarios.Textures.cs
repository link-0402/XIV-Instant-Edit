using System.Buffers.Binary;
using InstantEdit.Services;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Ui;
using Penumbra.Api.Enums;
using static InstantEdit.TestSupport.Assertions;
using StudioModels = InstantEdit.Studio.Models;

/// <summary>Resizing and compressing a mod's textures: what is offered, what is ticked, and that nothing the check rejects is written.</summary>
internal static partial class ModCleanUpScenarios
{
    public static void RunTextures(string testRoot)
    {
        RestrictionUsesRepeatedHalving();
        HeadersSayWhatCanBeEncoded();
        ScanTicksOnlyLargeOrdinaryTextures();
        ScanChecksTexturesWithoutAMaterialAsUnknown();
        AutoPicksBc5ForIndexMapsAndBc7Otherwise(testRoot);
        AManualBc5PickIsComparedOnAllFourChannels(testRoot);
        AnEncodeTheCheckRejectsIsNotWritten(testRoot);
        ResizingHalvesAndChecksAgainstTheHalvedOriginal(testRoot);
        ACancelledCleanUpKeepsWhatItFinished(testRoot);
        ATextureInUseLeavesTheRestDoneAndBackedUp(testRoot);
        TextureCleanUpStopsWhenTheBackupCantBeStored(testRoot);
        ATextureChangedSinceTheListIsLeftAlone(testRoot);
        ATextureSavedAgainAtTheSameSizeIsLeftAlone(testRoot);
        KeepFormatIsRefusedForFormatsThatCantBeWritten();
        AutoCompressionKeepsWhatTheCheckRejectsUncompressed(testRoot);
        AnIndexMapsMipmapsKeepItsRowPairs(testRoot);
        AutoCompressionReadsUsesFromTheMaterial();
        ATextureLeftAsItIsIsReported(testRoot);
        UnreadableTexturesStayListed();
        AFailedReloadAfterATextureRunIsSaid(testRoot);
        TicksGoBackToTheSuggestedOnes();
        OneSizeForAllTickedKeepsCompressedFormats();
        TotalsEstimateTheResult();
        AStoppedScanIsNoResultAndNoError();
    }

    /// <summary>A cut-off texture and one another program holds are listed with different reasons and can't be picked; a file that is gone isn't listed.</summary>
    private static void UnreadableTexturesStayListed()
    {
        using var mod = TextureMod("t/good.tex", "t/broken.tex", "t/held.tex");
        mod.File("t/broken.tex", [1, 2, 3]);
        var meta = PenumbraModMeta.Load(mod.Path);
        var graph = ResourceGraphBuilder.Build(new GraphInput { Folder = mod.Path, Files = meta.AllFiles().ToList(), Swaps = meta.AllSwaps().ToList() },
            new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);
        IReadOnlyList<TextureCandidate> listed;
        using (new FileStream(Path.Combine(mod.Path, "t", "held.tex"), FileMode.Open, FileAccess.Read, FileShare.None))
            listed = TextureCleanUp.Scan(graph, _ => null);
        TextureCandidate? Of(string rel) => listed.SingleOrDefault(c => c.RelPath == rel);
        Require(Of("t/good.tex") is { Selectable: true, Unreadable: null } good && good.Length == new FileInfo(good.DiskPath).Length,
            "a readable texture is listed with its file size");
        Require(Of("t/broken.tex") is { Selectable: false, Preselected: false, Unreadable.Length: > 0, Note.Length: > 0, Length: 3 },
            "a broken texture stays in the list with the reason, and can't be ticked");
        Require(Of("t/held.tex") is { Selectable: false, Unreadable.Length: > 0, Note.Length: > 0 } held && held.Note != Of("t/broken.tex")?.Note && held.Unreadable != Of("t/broken.tex")?.Unreadable,
            "so does one another program holds, with another reason");
        File.Delete(Path.Combine(mod.Path, "t", "broken.tex"));
        Require(TextureCleanUp.Scan(graph, _ => null).Count == 2, "a file that is gone isn't listed");

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var ended = false;
        try { TextureCleanUp.Scan(graph, _ => null, stopped.Token); }
        catch (OperationCanceledException) { ended = true; }
        Require(ended, "a stopped texture scan ends");
    }

    private static void AFailedReloadAfterATextureRunIsSaid(string testRoot)
    {
        CleanUpResult Run(bool reloads)
        {
            using var mod = TextureMod("t/base.tex");
            var (store, cache) = TextureBackups(testRoot);
            return TextureCleanUp.ApplyAsync(ModProject.Load(mod.Path), [new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)],
                new FakeConverter().Convert, store, cache, new FakeReloader { ReloadSucceeds = reloads }, new StudioSettings(), null, CancellationToken.None).GetAwaiter().GetResult();
        }
        Require(Run(false) is { Changed: 1, NotReloaded: true } && Run(true) is { Changed: 1, NotReloaded: false },
            "a texture run Penumbra didn't reload the mod after keeps its textures and says so");
    }

    private static void TicksGoBackToTheSuggestedOnes()
    {
        var suggested = Listed("a.tex", TextureCost.Bgra8, 4096, BaseUse, preselected: true);
        var other = Listed("b.tex", TextureCost.Bgra8, 1024, BaseUse);
        var choices = new TextureChoices([suggested, other]);
        choices[suggested] = choices[suggested] with { MaxSide = 2048 };
        choices.UntickAll();
        Require(choices.Totals is { Ticked: 0, WhyNot.Length: > 0, MaxSide: null, Format: null }, "untick all leaves nothing ticked");
        choices[other] = choices[other] with { Ticked = true };
        choices.TickSuggested();
        Require(choices[suggested] is { Ticked: true, MaxSide: 2048 } && !choices[other].Ticked && choices.Totals.Ticked == 1,
            "tick suggested ticks what the scan ticked and nothing else, and keeps the sizes picked");
    }

    private static void OneSizeForAllTickedKeepsCompressedFormats()
    {
        var plain = Listed("plain.tex", TextureCost.Bgra8, 4096, BaseUse, preselected: true);
        var bc5 = Listed("bc5.tex", TextureCost.Bc5, 2048, IndexUse, preselected: true);
        var bc2 = Listed("bc2.tex", TextureCost.Bc2, 2048, BaseUse, preselected: true);
        var fits = Listed("fits.tex", TextureCost.Bc1, 512, BaseUse, preselected: true);
        var picked = Listed("picked.tex", TextureCost.Bc3, 2048, BaseUse, preselected: true);
        var unticked = Listed("unticked.tex", TextureCost.Bc7, 4096, BaseUse);
        var choices = new TextureChoices([plain, bc5, bc2, fits, picked, unticked]);
        choices[picked] = choices[picked] with { Format = TextureFormatChoice.Bc7 };
        choices.SetSize(1024);

        Require(choices[plain] is { Format: TextureFormatChoice.Auto, MaxSide: 1024 } && choices[bc5].Format == TextureFormatChoice.Keep
                && choices[picked] is { Format: TextureFormatChoice.Bc7, MaxSide: 1024 } && choices[unticked] is { MaxSide: 0, Format: TextureFormatChoice.Auto },
            "a size for all ticked textures keeps a compressed one's format, a format already picked, and what isn't ticked");
        Require(choices[bc2].Format == TextureFormatChoice.Auto && choices.Totals.WhyNot is null, "a compressed format that can't be written stays on Auto, so it doesn't stop the run");
        Require(choices.Totals.Ticked == 5 && choices.Totals.Jobs.Select(j => j.Candidate.RelPath).SequenceEqual(["plain.tex", "bc5.tex", "bc2.tex", "picked.tex"]),
            $"one that fits already is no job ({string.Join(", ", choices.Totals.Jobs.Select(j => j.Candidate.RelPath))})");
        Require(choices.Totals is { MaxSide: 1024, Format: null }, "the ticked textures share a size, not a format");

        choices.SetFormat(TextureFormatChoice.Bc7);
        Require(choices.Totals is { Format: TextureFormatChoice.Bc7, Jobs.Count: 5 } && choices[unticked].Format == TextureFormatChoice.Auto, "a format goes to every ticked texture");
        choices.SetSize(0);
        choices.SetFormat(TextureFormatChoice.Keep);
        Require(choices.Totals is { Jobs.Count: 0, WhyNot.Length: > 0 }, "keeping every size and format leaves nothing to do");
    }

    private static void TotalsEstimateTheResult()
    {
        var plain = Listed("plain.tex", TextureCost.Bgra8, 1024, BaseUse, preselected: true);
        var other = Listed("other.tex", TextureCost.Bc7, 512, BaseUse);
        var choices = new TextureChoices([plain, other]);
        Require(choices.Totals is { Bytes: 80 + 1024 * 1024 * 4 + 80 + 512 * 512, TickedBytes: 80 + 1024 * 1024 * 4, TickedAfter: 80 + 1024 * 1024 },
            $"an uncompressed texture is estimated at BC7's size ({choices.Totals})");
        choices.SetSize(512);
        Require(TextureCleanUp.PlannedSize(choices.JobOf(plain)) == (512, 512) && TextureCleanUp.PlannedSize(choices.JobOf(other)) == (512, 512)
                && choices.Totals.TickedAfter == 80 + 512 * 512, "and halved with its size");
        choices[plain] = choices[plain] with { Ticked = false };
        choices[other] = choices[other] with { Ticked = true };
        Require(choices.Totals.TickedAfter == choices.Totals.TickedBytes && TextureCleanUp.EstimatedBytes(choices.JobOf(other)) == other.Length,
            "one Auto leaves as it is keeps its file size");
    }

    private static void AStoppedScanIsNoResultAndNoError()
    {
        var scan = new ListScan<string>();
        void Finish()
        {
            for (var i = 0; i < 500 && scan.Running; i++)
            {
                scan.Update();
                Thread.Sleep(10);
            }
        }
        scan.Start(_ => "first");
        Finish();
        Require(scan is { Running: false, Result: "first", Error: null }, "a finished scan has its list");
        scan.Start(token =>
        {
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return "second";
        });
        scan.Stop();
        Finish();
        Require(scan is { Running: false, Result: "first", Error: null }, "a stopped one changes nothing and is no failure");

        using (var go = new ManualResetEventSlim())
        {
            CancellationToken given = default;
            using var started = new ManualResetEventSlim();
            scan.Start(token =>
            {
                given = token;
                started.Set();
                go.Wait(TimeSpan.FromSeconds(30));
                return "of the files before";
            });
            started.Wait(TimeSpan.FromSeconds(30));
            scan.Clear();
            Require(scan is { Running: false, Result: null } && given.IsCancellationRequested, "clearing the list also stops the scan that runs");
            go.Set();
            scan.Start(_ => "now");
            Finish();
            Require(scan.Result == "now", $"and what that one still finds is dropped (got {scan.Result})");
        }
        scan.Start(_ => throw new IOException("no such folder"));
        Finish();
        Require(scan is { Running: false, Result: null } && scan.Error?.Contains("no such folder", StringComparison.Ordinal) == true, "a failed one says why");
    }

    /// <summary>A compressed texture on Auto and a row that keeps its format and size: each is named, and the rest is done.</summary>
    private static void ATextureLeftAsItIsIsReported(string testRoot)
    {
        using var mod = TextureMod("t/done.tex", "t/same.tex", "t/base.tex");
        var compressed = Pattern(256, 256);
        BinaryPrimitives.WriteUInt32LittleEndian(compressed.AsSpan(4), TextureCost.Bc7);
        File.WriteAllBytes(Path.Combine(mod.Path, "t", "done.tex"), compressed);
        var done = new TextureJob(Candidate(mod, "t/done.tex", [BaseUse]), TextureFormatChoice.Auto, 4096);
        var same = new TextureJob(Candidate(mod, "t/same.tex", [BaseUse]), TextureFormatChoice.Keep, 4096);

        var alone = Clean(mod, [done], new FakeConverter(), testRoot);
        Require(alone is { Changed: 0, Problems.Count: 1 } && alone.Problems[0].Contains("done.tex", StringComparison.Ordinal),
            $"a texture Auto can't compress further is reported ({string.Join("; ", alone.Problems)})");

        var mixed = Clean(mod, [same, new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Auto, 4096)], new FakeConverter(), testRoot);
        Require(mixed is { Changed: 1, Problems.Count: 1 } && mixed.Problems[0].Contains("same.tex", StringComparison.Ordinal)
                && FormatOf(mod, "t/base.tex") == TextureCost.Bc7 && FormatOf(mod, "t/done.tex") == TextureCost.Bc7,
            $"so is one that keeps its format and size, and the other is compressed ({string.Join("; ", mixed.Problems)})");
        Require(TextureCleanUp.ChangesNothing(same) && !TextureCleanUp.ChangesNothing(done) && !TextureCleanUp.ChangesNothing(same with { MaxSide = 128 }),
            "only keeping both the format and the size changes nothing");
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    /// <summary>A BGRA32 texture with a pattern no compressor shrinks to one colour.</summary>
    private static byte[] Pattern(int width, int height, int seed = 0)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            pixels[i] = (byte)(x * 3 + seed);
            pixels[i + 1] = (byte)(y * 5 + seed);
            pixels[i + 2] = (byte)((x ^ y) + seed);
            pixels[i + 3] = 255;
        }
        return TextureFiles.BgraTex(pixels, width, height);
    }

    private static byte[] Header(uint format, int width, int height)
    {
        var bytes = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        bytes[14] = 1;
        bytes[15] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 80);
        return bytes;
    }

    /// <summary>
    /// Penumbra's conversion, offline: "compressed" files carry the right header and size, with their
    /// pixels kept aside so decoding them gives back what went in (BC5 without blue and alpha, or,
    /// corrupted, something else).
    /// </summary>
    private sealed class FakeConverter
    {
        private readonly Dictionary<string, byte[]> _pixels = new(StringComparer.OrdinalIgnoreCase);
        public bool Corrupt { get; init; }
        public List<TextureType> Requested { get; } = [];
        /// <summary>The last file handed over to be compressed.</summary>
        public byte[] Encoded { get; private set; } = [];
        public Func<int, CancellationToken, Task>? BeforeEncode { get; init; }
        private int _encodes;

        public async Task Convert(string input, string output, TextureType type, bool mipMaps)
        {
            var source = File.ReadAllBytes(input);
            var width = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(8));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(10));
            var pixels = _pixels.TryGetValue(input, out var kept) ? kept : source[80..(80 + width * height * 4)];
            if (type == TextureType.RgbaTex)
            {
                File.WriteAllBytes(output, mipMaps ? TextureFiles.BgraTexWithMips(pixels, width, height) : TextureFiles.BgraTex(pixels, width, height));
                return;
            }
            if (BeforeEncode is { } before)
                await before(_encodes, CancellationToken.None);
            _encodes++;
            Requested.Add(type);
            Encoded = source;
            var format = type switch
            {
                TextureType.Bc1Tex => TextureCost.Bc1, TextureType.Bc3Tex => TextureCost.Bc3, TextureType.Bc4Tex => TextureCost.Bc4,
                TextureType.Bc5Tex => TextureCost.Bc5, _ => TextureCost.Bc7,
            };
            File.WriteAllBytes(output, TextureCompressionScenarios.Tex(format, width, height, mipMaps ? TextureFiles.FullMipCount(width, height) : 1));
            var stored = pixels.ToArray();
            // BC5 keeps red and green only: it decodes with blue 0 and alpha full, as Penumbra's does.
            if (format == TextureCost.Bc5)
                for (var i = 0; i < stored.Length; i += 4)
                {
                    stored[i] = 0;
                    stored[i + 3] = 255;
                }
            if (Corrupt)
                for (var i = 0; i < stored.Length; i += 4)
                    stored[i] = (byte)(255 - stored[i]);
            _pixels[output] = stored;
        }
    }

    private static TextureCandidate Candidate(TestModFolder mod, string relPath, IReadOnlyList<TextureUse> uses)
    {
        var info = TextureCost.Read(File.ReadAllBytes(Path.Combine(mod.Path, relPath)))!.Value;
        var file = new FileInfo(Path.Combine(mod.Path, relPath));
        return new TextureCandidate(relPath, file.FullName, info, file.Length, file.LastWriteTimeUtc, uses, Selectable: true, Preselected: true, Note: null, GamePaths: []);
    }

    /// <summary>A listed texture without a file, for what only looks at the list.</summary>
    private static TextureCandidate Listed(string relPath, uint format, int side, TextureUse use, bool preselected = false)
    {
        var info = TextureCost.Read(Header(format, side, side))!.Value;
        return new TextureCandidate(relPath, relPath, info, 80 + TextureCost.Vram(format, side, side, 1), default, [use], TextureCleanUp.WhyNotSelectable(info) is null, preselected, null, []);
    }

    private static readonly TextureUse BaseUse = new() { Role = TextureRole.Base, SamplerId = TextureUse.DiffuseSampler, ShaderPackage = "character.shpk" };
    private static readonly TextureUse IndexUse = new() { Role = TextureRole.Index, SamplerId = TextureUse.IndexSampler, ShaderPackage = "character.shpk" };

    private static (ModBackupStore Store, string Cache) TextureBackups(string testRoot)
    {
        var config = Path.Combine(testRoot, "TexConfig", Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(testRoot, "TexCache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var store = new ModBackupStore(config);
        store.Load();
        return (store, cache);
    }

    private static CleanUpResult Clean(TestModFolder mod, IReadOnlyList<TextureJob> jobs, FakeConverter convert, string testRoot,
        ModBackupStore? store = null, string? cache = null, CancellationToken token = default)
    {
        if (store is null)
            (store, cache) = TextureBackups(testRoot);
        return TextureCleanUp.ApplyAsync(ModProject.Load(mod.Path), jobs, convert.Convert, store, cache!, new FakeReloader(), new StudioSettings(), null, token)
            .GetAwaiter().GetResult();
    }

    private static uint FormatOf(TestModFolder mod, string relPath) => BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(Path.Combine(mod.Path, relPath)).AsSpan(4));

    private static TestModFolder TextureMod(params string[] relPaths)
    {
        var mod = new TestModFolder();
        var files = new Newtonsoft.Json.Linq.JObject();
        for (var i = 0; i < relPaths.Length; i++)
        {
            mod.File(relPaths[i], Pattern(256, 256, i * 17));
            files[$"chara/equipment/e0005/texture/t{i}.tex"] = relPaths[i];
        }
        mod.Meta(new Newtonsoft.Json.Linq.JObject { ["FileVersion"] = 4, ["Name"] = "Textures", ["DefaultData"] = new Newtonsoft.Json.Linq.JObject { ["Files"] = files } }.ToString());
        return mod;
    }

    // ── Scenarios ────────────────────────────────────────────────────────────

    private static void RestrictionUsesRepeatedHalving()
        => Require(VerifiedEncode.Restricted(4096, 2048, 2048) == (2048, 1024) && VerifiedEncode.Restricted(3000, 1000, 2048) == (1500, 500) &&
                   VerifiedEncode.Restricted(32, 16, 16) == (16, 8),
            "a size cap halves both sides until the larger fits");

    private static void HeadersSayWhatCanBeEncoded()
    {
        var bc7 = TextureCost.Read(Header(TextureCost.Bc7, 4096, 2048))!.Value;
        var bc6 = TextureCost.Read(Header(TextureCost.Bc6H, 1024, 1024))!.Value;
        Require(bc7.Is2D && bc7.IsBlockCompressed && TextureCost.FormatName(bc7.Format) == "BC7" && TextureCleanUp.WhyNotSelectable(bc7) is null,
            "a BC7 texture can be resized and encoded again");
        Require(TextureCost.FormatName(bc6.Format) == "BC6H" && TextureCleanUp.WhyNotSelectable(bc6) is { Length: > 0 },
            "an HDR BC6H texture can't be picked");
    }

    private static void ScanTicksOnlyLargeOrdinaryTextures()
    {
        const string normal = "chara/equipment/e0005/texture/mt_c0201e0005_top_a_norm.tex";
        const string compressed = "chara/equipment/e0005/texture/mt_c0201e0005_top_a_mask.tex";
        using var mod = new TestModFolder()
            .File("files/model.mdl", ModCheckFixtures.Mdl(["/mt_c0201e0005_top_a.mtrl"]))
            .File("files/material.mtrl", ModCheckFixtures.Mtrl([normal, compressed, "chara/equipment/e0005/texture/hdr.tex", "chara/equipment/e0005/texture/base.tex"]))
            .File("files/normal.tex", Pattern(4096, 16))
            .File("files/mask.tex", Header(TextureCost.Bc7, 4096, 16).Concat(new byte[4096 * 16]).ToArray())
            .File("files/hdr.tex", Header(TextureCost.Bc6H, 4096, 16).Concat(new byte[4096 * 16]).ToArray())
            .File("files/base.tex", Pattern(4096, 16, 3));
        mod.Meta(new Newtonsoft.Json.Linq.JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Scan",
            ["DefaultData"] = new Newtonsoft.Json.Linq.JObject
            {
                ["Files"] = new Newtonsoft.Json.Linq.JObject
                {
                    ["chara/equipment/e0005/model/c0201e0005_top.mdl"] = "files/model.mdl",
                    ["chara/equipment/e0005/material/v0001/mt_c0201e0005_top_a.mtrl"] = "files/material.mtrl",
                    [normal] = "files/normal.tex",
                    [compressed] = "files/mask.tex",
                    ["chara/equipment/e0005/texture/hdr.tex"] = "files/hdr.tex",
                    ["chara/equipment/e0005/texture/base.tex"] = "files/base.tex",
                },
            },
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        var game = new FakeVanillaFiles().Add("chara/equipment/e0005/e0005.imc", ModCheckFixtures.Imc([[(1, 0x3FF)], [(1, 0x3FF)]]));
        var graph = ResourceGraphBuilder.Build(new GraphInput { Folder = mod.Path, Files = meta.AllFiles().ToList(), Swaps = meta.AllSwaps().ToList() },
            new ModFileFactsCache(), game, CancellationToken.None);

        var candidates = TextureCleanUp.Scan(graph, node => File.Exists(node.DiskPath) ? File.ReadAllBytes(node.DiskPath) : null);
        TextureCandidate Of(string rel) => candidates.Single(c => c.RelPath == rel);
        Require(candidates.Count == 4 && Of("files/base.tex") is { Preselected: true, Selectable: true } &&
                Of("files/base.tex").Uses.Any(u => u.Role == TextureRole.Base),
            "a large uncompressed base texture is ticked, with the use its material gives it");
        Require(Of("files/normal.tex") is { Preselected: false, Selectable: true, Note.Length: > 0 } && Of("files/normal.tex").Uses.Any(u => u.Role == TextureRole.Normal),
            "a normal map is offered but left unticked, with a note");
        Require(Of("files/mask.tex") is { Preselected: false, Selectable: true } && Of("files/hdr.tex") is { Selectable: false },
            "an already-compressed texture is left unticked, an HDR one can't be picked");
    }

    private static void ScanChecksTexturesWithoutAMaterialAsUnknown()
    {
        const string gear = "chara/equipment/e0005/texture/v01_c0201e0005_top_norm.tex";
        const string hair = "chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_norm.tex";
        using var mod = new TestModFolder()
            .File("files/top_norm.tex", Pattern(256, 256))
            .File("files/hir_norm.tex", Pattern(256, 256, 5));
        mod.Meta(new Newtonsoft.Json.Linq.JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Loose",
            ["DefaultData"] = new Newtonsoft.Json.Linq.JObject
            {
                ["Files"] = new Newtonsoft.Json.Linq.JObject { [gear] = "files/top_norm.tex", [hair] = "files/hir_norm.tex" },
            },
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        var graph = ResourceGraphBuilder.Build(new GraphInput { Folder = mod.Path, Files = meta.AllFiles().ToList(), Swaps = meta.AllSwaps().ToList() },
            new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);
        var candidates = TextureCleanUp.Scan(graph, node => File.Exists(node.DiskPath) ? File.ReadAllBytes(node.DiskPath) : null);
        var top = candidates.Single(c => c.RelPath == "files/top_norm.tex").Uses;
        var hir = candidates.Single(c => c.RelPath == "files/hir_norm.tex").Uses;
        Require(top.Count == 2 && top.All(u => u is { Role: TextureRole.Normal, ShaderPackage: "character.shpk", OpacityChannel: 2, AlphaThreshold: 0.5f }) &&
                top.Any(u => u.CutsOut) && top.Any(u => u.Translucent),
            "a texture no material of the mod reads is checked with its opacity both cut out and blended at half");
        Require(hir.Count == 2 && hir.All(u => u is { ShaderPackage: "hair.shpk", OpacityChannel: 3 }),
            "a loose hair normal map is checked as hair.shpk reads it");
    }

    private static void AutoPicksBc5ForIndexMapsAndBc7Otherwise(string testRoot)
    {
        using var mod = TextureMod("t/base.tex", "t/id.tex");
        var convert = new FakeConverter();
        var result = Clean(mod,
        [
            new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Auto, 4096),
            new TextureJob(Candidate(mod, "t/id.tex", [IndexUse]), TextureFormatChoice.Auto, 4096),
        ], convert, testRoot);
        Require(result.Changed == 2 && FormatOf(mod, "t/base.tex") == TextureCost.Bc7 && FormatOf(mod, "t/id.tex") == TextureCost.Bc5,
            "Auto compresses an index map to BC5 and other textures to BC7");
    }

    private static void AManualBc5PickIsComparedOnAllFourChannels(string testRoot)
    {
        using var mod = TextureMod("t/norm.tex", "t/base.tex", "t/id.tex");
        var normalUse = new TextureUse { Role = TextureRole.Normal, SamplerId = TextureUse.NormalSampler, ShaderPackage = "character.shpk", AlphaThreshold = 0.5f };
        var before = File.ReadAllBytes(Path.Combine(mod.Path, "t", "norm.tex"));
        var result = Clean(mod,
        [
            new TextureJob(Candidate(mod, "t/norm.tex", [normalUse]), TextureFormatChoice.Bc5, 4096),
            new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc5, 4096),
            new TextureJob(Candidate(mod, "t/id.tex", [IndexUse]), TextureFormatChoice.Bc5, 4096),
        ], new FakeConverter(), testRoot);
        Require(result.Changed == 1 && result.Kept == 2 && FormatOf(mod, "t/id.tex") == TextureCost.Bc5 &&
                File.ReadAllBytes(Path.Combine(mod.Path, "t", "norm.tex")).SequenceEqual(before) && FormatOf(mod, "t/base.tex") == TextureCost.Bgra8,
            "BC5 picked by hand passes only for an index map: on a normal map it would drop the blue cut-out");
    }

    private static void AnEncodeTheCheckRejectsIsNotWritten(string testRoot)
    {
        using var mod = TextureMod("t/base.tex");
        var before = File.ReadAllBytes(Path.Combine(mod.Path, "t", "base.tex"));
        var result = Clean(mod, [new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)], new FakeConverter { Corrupt = true }, testRoot);
        Require(result.Changed == 0 && result.Kept == 1 && result.Problems.Count == 1 &&
                File.ReadAllBytes(Path.Combine(mod.Path, "t", "base.tex")).SequenceEqual(before),
            "a texture whose encode the check rejects stays byte for byte as it was");
    }

    private static void ResizingHalvesAndChecksAgainstTheHalvedOriginal(string testRoot)
    {
        using var mod = TextureMod("t/base.tex");
        var result = Clean(mod, [new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc7, 128)], new FakeConverter(), testRoot);
        var header = TextureCost.Read(File.ReadAllBytes(Path.Combine(mod.Path, "t", "base.tex")))!.Value;
        Require(result.Changed == 1 && header.Width == 128 && header.Height == 128 && header.Format == TextureCost.Bc7,
            "a 256 texture capped at 128 is halved and encoded");
    }

    private static void ACancelledCleanUpKeepsWhatItFinished(string testRoot)
    {
        using var mod = TextureMod("t/0.tex", "t/1.tex", "t/2.tex", "t/3.tex");
        var originals = Enumerable.Range(0, 4).Select(i => File.ReadAllBytes(Path.Combine(mod.Path, "t", $"{i}.tex"))).ToArray();
        var cts = new CancellationTokenSource();
        var convert = new FakeConverter { BeforeEncode = (n, _) => { if (n == 2) cts.Cancel(); return Task.CompletedTask; } };
        var (store, cache) = TextureBackups(testRoot);
        var jobs = Enumerable.Range(0, 4).Select(i => new TextureJob(Candidate(mod, $"t/{i}.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)).ToList();

        CleanUpResult? result = null;
        try { result = Clean(mod, jobs, convert, testRoot, store, cache, cts.Token); }
        catch (OperationCanceledException) { }

        bool Unchanged(int i) => File.ReadAllBytes(Path.Combine(mod.Path, "t", $"{i}.tex")).SequenceEqual(originals[i]);
        Require(!Unchanged(0) && !Unchanged(1) && Unchanged(2) && Unchanged(3) &&
                store.For(mod.Path).Single().Files.Count == 2 && !Directory.EnumerateFiles(mod.Path, "*.instant-edit-tmp", SearchOption.AllDirectories).Any(),
            "a cancelled clean-up keeps what it finished, journaled, and leaves the rest and no half-written file");
        Require(result is { Changed: 2, Cancelled: true, BytesSaved: > 0 }, $"and says how much it did ({result?.Changed.ToString() ?? "nothing said"})");
    }

    /// <summary>Another program saved the texture again at the same size and format: its header says nothing of it, its write time does.</summary>
    private static void ATextureSavedAgainAtTheSameSizeIsLeftAlone(string testRoot)
    {
        using var mod = TextureMod("t/base.tex", "t/other.tex");
        TextureJob[] jobs = [new(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096), new(Candidate(mod, "t/other.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)];
        var path = Path.Combine(mod.Path, "t", "base.tex");
        var written = File.GetLastWriteTimeUtc(path);
        mod.File("t/base.tex", Pattern(256, 256, 99));
        File.SetLastWriteTimeUtc(path, written.AddSeconds(5));
        var result = Clean(mod, jobs, new FakeConverter(), testRoot);
        Require(result is { Changed: 1, Problems.Count: 1 } && FormatOf(mod, "t/base.tex") == TextureCost.Bgra8 && FormatOf(mod, "t/other.tex") == TextureCost.Bc7,
            $"a texture saved again since the list was made is left alone, and the other is changed ({result.Changed})");
    }

    /// <summary>One texture opened by another program before it is written, and one right after: the others are done, and all that changed can be restored.</summary>
    private static void ATextureInUseLeavesTheRestDoneAndBackedUp(string testRoot)
    {
        using var mod = TextureMod("t/0.tex", "t/1.tex", "t/2.tex");
        string At(int i) => Path.Combine(mod.Path, "t", $"{i}.tex");
        var originals = Enumerable.Range(0, 3).Select(i => File.ReadAllBytes(At(i))).ToArray();
        var held = new List<FileStream>();
        var convert = new FakeConverter
        {
            BeforeEncode = (n, _) =>
            {
                if (n == 1)
                    held.Add(new FileStream(At(1), FileMode.Open, FileAccess.Read, FileShare.None));
                if (n == 2)
                    held.Add(new FileStream(At(0), FileMode.Open, FileAccess.Read, FileShare.None));
                return Task.CompletedTask;
            },
        };
        var (store, cache) = TextureBackups(testRoot);
        var jobs = Enumerable.Range(0, 3).Select(i => new TextureJob(Candidate(mod, $"t/{i}.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)).ToList();

        CleanUpResult? result = null;
        Exception? error = null;
        try { result = Clean(mod, jobs, convert, testRoot, store, cache); }
        catch (Exception ex) { error = ex; }
        held.ForEach(stream => stream.Dispose());

        Require(result is { Changed: 2, Problems.Count: 1 } && result.Problems[0].StartsWith("1.tex", StringComparison.Ordinal) && File.ReadAllBytes(At(1)).SequenceEqual(originals[1])
                && !Directory.EnumerateFiles(mod.Path, "*.instant-edit-tmp", SearchOption.AllDirectories).Any(),
            $"a texture another program holds is left as it was and named, and the others are still changed ({result?.Changed} changed, {error?.GetType().Name})");
        var entry = store.For(mod.Path).SingleOrDefault();
        Require(entry != null && entry.Files.Select(f => f.RelPath).SequenceEqual(["t/0.tex", "t/2.tex"]), "the changed ones are in the backup list, one held while it is recorded too");
        var restored = store.Restore(entry!.Id, mod.Path, cache, new FakeReloader());
        Require(restored.Restored == 2 && restored.Skipped.Count == 0 && File.ReadAllBytes(At(0)).SequenceEqual(originals[0]) && File.ReadAllBytes(At(2)).SequenceEqual(originals[2]),
            "and a restore puts both back");
    }

    private static void TextureCleanUpStopsWhenTheBackupCantBeStored(string testRoot)
    {
        using var mod = TextureMod("t/base.tex");
        var before = File.ReadAllBytes(Path.Combine(mod.Path, "t", "base.tex"));
        var (store, _) = TextureBackups(testRoot);
        var blocked = Path.Combine(testRoot, $"tex-cache-is-a-file-{Guid.NewGuid():N}");
        File.WriteAllText(blocked, "not a folder");

        var result = Clean(mod, [new TextureJob(Candidate(mod, "t/base.tex", [BaseUse]), TextureFormatChoice.Bc7, 4096)], new FakeConverter(), testRoot, store, blocked);
        Require(result.Changed == 0 && result.Problems.Count == 1 && File.ReadAllBytes(Path.Combine(mod.Path, "t", "base.tex")).SequenceEqual(before),
            "a texture whose original can't be backed up is not touched");
    }

    private static void ATextureChangedSinceTheListIsLeftAlone(string testRoot)
    {
        using var mod = TextureMod("t/base.tex");
        var candidate = Candidate(mod, "t/base.tex", [BaseUse]);
        mod.File("t/base.tex", Pattern(128, 128, 5));
        var result = Clean(mod, [new TextureJob(candidate, TextureFormatChoice.Bc7, 4096)], new FakeConverter(), testRoot);
        Require(result.Changed == 0 && result.Problems.Count == 1 && FormatOf(mod, "t/base.tex") == TextureCost.Bgra8,
            "a texture that changed since the list was made is left alone");
    }

    private static void KeepFormatIsRefusedForFormatsThatCantBeWritten()
    {
        var bc2 = TextureCost.Read(Header(TextureCost.Bc2, 256, 256))!.Value;
        var bc7 = TextureCost.Read(Header(TextureCost.Bc7, 256, 256))!.Value;
        Require(TextureCleanUp.WhyNotFormat(bc2, TextureFormatChoice.Keep) is { Length: > 0 }, "a format the encoder can't write can't be kept");
        Require(TextureCleanUp.WhyNotFormat(bc2, TextureFormatChoice.Bc7) is null && TextureCleanUp.WhyNotFormat(bc7, TextureFormatChoice.Keep) is null,
            "it can be encoded into another format, and a writable format can be kept");
    }

    private static void AutoCompressionKeepsWhatTheCheckRejectsUncompressed(string testRoot)
    {
        var folder = Path.Combine(testRoot, "AutoCompression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string Image(string name, int size)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, Pattern(size, size, name.Length));
            return path;
        }

        var image = Image("base.tex", 256);
        var good = AutoCompression.Encode(image, [BaseUse], new FakeConverter().Convert, CancellationToken.None);
        var index = AutoCompression.Encode(image, [IndexUse], new FakeConverter().Convert, CancellationToken.None);
        Require(good is { Format: StudioModels.TextureCompression.Bc7, Kept.Length: 0 } && TextureCost.Read(good.Tex)!.Value.Format == TextureCost.Bc7 &&
                index.Format == StudioModels.TextureCompression.Bc5 && AutoCompression.FormatOf(index.Tex) == StudioModels.TextureCompression.Bc5,
            "Auto writes BC7, or BC5 for an index map, when the check passes");

        var bad = AutoCompression.Encode(image, [BaseUse], new FakeConverter { Corrupt = true }.Convert, CancellationToken.None);
        Require(bad is { Format: StudioModels.TextureCompression.None, Kept.Length: > 0 } && TextureCost.Read(bad.Tex)!.Value.Format == TextureCost.Bgra8,
            "an encode the check rejects leaves the texture uncompressed, with the reason");

        var small = AutoCompression.Encode(Image("small.tex", 64), [BaseUse], new FakeConverter().Convert, CancellationToken.None);
        Require(small is { Format: StudioModels.TextureCompression.None, Kept.Length: > 0 }, "a texture too small to compress stays uncompressed");
    }

    private static void AnIndexMapsMipmapsKeepItsRowPairs(string testRoot)
    {
        // Pairs 0 and 15 in a fine pattern: averaged, every smaller level would land between them.
        const int size = 256;
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
            (pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = (128, (byte)(i % size % 3 == 0 ? 255 : 0), 255);
        static bool KeepsPairs(byte[] tex) => Enumerable.Range(0, (tex.Length - 80) / 4).All(i => tex[80 + i * 4 + 2] is 0 or 255);
        static int Mips(byte[] tex) => TextureFiles.ReadTex(tex).Mips;

        var folder = Path.Combine(testRoot, "IndexMipmaps", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var image = Path.Combine(folder, "id.tex");
        File.WriteAllBytes(image, TextureFiles.BgraTex(pixels, size, size));
        var auto = new FakeConverter();
        var made = AutoCompression.Encode(image, [IndexUse], auto.Convert, CancellationToken.None);
        Require(Mips(made.Tex) == 9 && Mips(auto.Encoded) == 9 && KeepsPairs(auto.Encoded), "Auto hands Penumbra an index map with mipmaps that keep its row pairs");
        AutoCompression.Encode(image, [BaseUse], auto.Convert, CancellationToken.None);
        Require(auto.Encoded.AsSpan().SequenceEqual(TextureFiles.BgraTexWithMips(pixels, size, size)), "and any other image with the plain ones Penumbra made");

        // A mod's own texture: complete mipmaps stay, missing ones stay missing, cut-off ones and a new size are made again.
        var full = TextureFiles.BgraTexWithMips(pixels, size, size);
        var cut = full[..(80 + MipChain.SizeOf(size, size, 3))];
        cut[14] = 3;
        cut.AsSpan(28 + 3 * 4, 10 * 4).Clear();
        byte[] Encoded(byte[] source, int? maxSide)
        {
            var convert = new FakeConverter();
            var work = Path.Combine(folder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var result = VerifiedEncode.RunAsync(new VerifiedEncodeRequest(source, TextureCost.Read(source)!.Value, [IndexUse], null, maxSide, AllowSingleColor: false),
                convert.Convert, work, CancellationToken.None).GetAwaiter().GetResult();
            Require(result.Outcome == VerifiedEncodeOutcome.Encoded && Mips(result.Encoded!) == (Mips(source) == 1 ? 1 : maxSide is null ? 9 : 8),
                $"an index map with {Mips(source)} mipmaps is encoded{(maxSide is null ? "" : " smaller")}, with a whole chain or none");
            return convert.Encoded;
        }
        Require(Encoded(full, null).AsSpan().SequenceEqual(full) && Mips(Encoded(TextureFiles.BgraTex(pixels, size, size), null)) == 1,
            "a complete chain is encoded as its author made it, and a texture without mipmaps gets none");
        Require(Encoded(cut, null) is var whole && Mips(whole) == 9 && KeepsPairs(whole) && Encoded(full, 128) is var smaller && Mips(smaller) == 8 && KeepsPairs(smaller) &&
                Encoded(TextureFiles.BgraTex(pixels, size, size), 128) is var single && Mips(single) == 1 && KeepsPairs(single),
            "a chain that is cut off, or whose texture gets smaller, is made with the index map's own row pairs");
    }

    private static void AutoCompressionReadsUsesFromTheMaterial()
    {
        var material = new MtrlInfo
        {
            ShaderPackageName = "character.shpk",
            ShaderDataParsed = true,
            MaterialFlags1 = (ushort)TextureUse.TranslucencyFlag,
            Constants = { new MtrlConstant { Id = TextureUse.AlphaThresholdConstant, Offset = 4, Size = 4 } },
            ShaderValues = new byte[4].Concat(BitConverter.GetBytes(0.3f)).ToArray(),
        };
        var normal = AutoCompression.UsesFor(StudioModels.TextureType.Normal, StudioModels.ShaderType.Character, material).Single();
        Require(normal is { Role: TextureRole.Normal, ShaderPackage: "character.shpk", AlphaThreshold: 0.3f, Translucent: true, OpacityChannel: 2 },
            "a slot's use takes the shader, threshold and translucency of its material");

        var unknown = AutoCompression.UsesFor(StudioModels.TextureType.Normal, StudioModels.ShaderType.Hair, null);
        Require(unknown.Count == 2 && unknown.All(use => use is { ShaderPackage: "hair.shpk", OpacityChannel: 3, AlphaThreshold: 0.5f })
                && unknown.Any(use => use.CutsOut) && unknown.Any(use => use.Translucent),
            "with no material yet, an opacity channel is checked both as a cut-out and as blended");
        Require(AutoCompression.UsesFor(StudioModels.TextureType.Index, StudioModels.ShaderType.Character, null).All(use => use.Role == TextureRole.Index),
            "an index slot is checked as an index map");

        var hair = AutoCompression.UsesFor("chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_norm.tex", "hair.png")[0];
        var gear = AutoCompression.UsesFor("chara/equipment/e0005/texture/v01_c0201e0005_top_id.tex", "id.png")[0];
        Require(hair is { Role: TextureRole.Normal, ShaderPackage: "hair.shpk" } && gear is { Role: TextureRole.Index, ShaderPackage: "character.shpk" },
            "a replaced texture is checked as its path and kind of model say");
        var lashes = AutoCompression.UsesFor("chara/human/c0101/obj/face/f0001/texture/c0101f0001_etc_norm.tex", "etc.png")[0];
        var face = AutoCompression.UsesFor("chara/human/c0101/obj/face/f0001/texture/c0101f0001_fac_norm.tex", "fac.png")[0];
        Require(lashes.ShaderPackage == "hair.shpk" && face.ShaderPackage == "skin.shpk",
            "a face's _etc_ textures are checked as hair.shpk reads them, the rest as skin");
        Require(AutoCompression.KeyOf([BaseUse]) != AutoCompression.KeyOf([IndexUse]), "different uses are cached apart");
    }
}
