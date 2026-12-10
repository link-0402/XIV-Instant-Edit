using System.Numerics;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Stash;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary> Region masks of a dyeable diffuse: each mask's texels become one dye part, the rest is split by colour. </summary>
internal static class DyeableMaskScenarios
{
    public static void Run(string testRoot)
    {
        NoMasksChangeNothing();
        AMaskSplitsOffItsRegion();
        AMaskLargerThanTheFabric();
        AMaskOnAFoundPartChangesNoDye();
        PicksTakeTheirChannels();
        MasksThatMakeNoPart();
        OverlapGoesToTheEarlierMask();
        AtMostFifteenMasks();
        MasksSurviveTheMerge();
        PaddingBesideAMask();
        AThinMaskOnALargeTexture();

        var root = Path.Combine(testRoot, "DyeableMasks");
        Directory.CreateDirectory(root);
        AnalyzeReadsMaskFiles(root);
        KeysFollowTheMasks(root);
        OldJsonKeepsItsKey();
        SlotsKeepTheirMasks();
        SourceForPassesTheMasks();
        ValidatorsNameMissingMasks(root);
        SidecarMapsMaskPaths();

        MasksAreBlackAndWhite();
        MasksAreNamedAsMasks();
        TheSetsMasksAreFound(root);
        UsedMasksFollowTheDomain(root);
        SlotMasksAndLines(root);
    }

    // ── The parts ────────────────────────────────────────────────────────────

    private const int Size = 256;

    /// <summary> The "top" of DyeableScenarios: a fabric island (x 8 to 167) and a black rim island (x 184 to 247), rows 8 to 247. </summary>
    private static int[] TopDomain()
    {
        var domain = new int[Size * Size];
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                domain[y * Size + x] = y is < 8 or > 247 ? -1 : x is >= 8 and <= 167 ? 0 : x is >= 184 and <= 247 ? 1 : -1;
        return domain;
    }

    private static bool Letter(int x, int y) => y is >= 40 and <= 200 && x is >= 40 and <= 42 or >= 80 and <= 82 or >= 120 and <= 122;

    /// <summary> Shaded white fabric with three black strokes, and the black rim. </summary>
    private static DecodedTexture Top() => Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (Size - 1)), Size, Size);

    private static float Tolerance => DyeableParts.Tolerance(DyeableParts.DefaultSlider);

    private static DyeablePartMask Mask(string name, Func<int, int, bool> inside, DyeablePick pick = DyeablePick.Auto, int width = Size, int height = Size)
    {
        var flags = new bool[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                flags[y * width + x] = inside(x, y);
        return new DyeablePartMask(name, flags, pick);
    }

    /// <summary> Fabric rows 210 to 230, below the letters: the fabric's own colour. </summary>
    private static DyeablePartMask Belt(DyeablePick pick = DyeablePick.Auto) => Mask("Belt", (x, y) => x is >= 8 and <= 167 && y is >= 210 and <= 230, pick);

    private static DyeableAnalysis Find(params DyeablePartMask[] masks) => DyeableParts.Find(Top(), TopDomain(), Tolerance, masks);

    private static DyeablePart PartAt(DyeableAnalysis a, int x, int y) => a.Parts[a.PairOfTexel[y * a.Width + x]];

    private static bool SameParts(DyeableAnalysis a, DyeableAnalysis b)
        => a.Width == b.Width && a.Height == b.Height && a.Merged == b.Merged && a.WholeTexture == b.WholeTexture
           && a.PairOfTexel.SequenceEqual(b.PairOfTexel) && a.Parts.Count == b.Parts.Count && a.Parts.Zip(b.Parts).All(p => p.First == p.Second);

    private static void NoMasksChangeNothing()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        Check(plain.Parts.Count == 3 && plain.Parts.Select(p => p.DyeChannel).SequenceEqual([0, 1, -1]) && plain.Parts.All(p => p.Mask == null),
            "masks: without masks the top keeps its three colour parts and dyes");
        Check(SameParts(plain, DyeableParts.Find(Top(), TopDomain(), Tolerance, null)) && SameParts(plain, DyeableParts.Find(Top(), TopDomain(), Tolerance, [])),
            "masks: no list and an empty list give the parts and texels of today");
    }

    private static void AMaskSplitsOffItsRegion()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        var belted = Find(Belt());
        var belt = PartAt(belted, 60, 220);
        Check(belted.Parts.Count == 4 && belt.Mask == "Belt" && belted.Parts.Count(p => p.Mask != null) == 1,
            $"masks: a belt of the fabric's colour becomes a part of its own ({belted.Parts.Count} parts)");
        Check(PartAt(belted, 60, 100).Mask == null && PartAt(belted, 60, 100) != belt && PartAt(belted, 81, 100) != PartAt(belted, 60, 100)
              && PartAt(belted, 200, 100) != PartAt(belted, 60, 100) && PartAt(belted, 81, 100).InsidePair == PartAt(belted, 60, 100).Pair,
            "masks: the rest keeps its split: fabric, letters inside it, rim");
        Check(belt.InsidePair == null && belted.Parts.Select(p => p.Pair).SequenceEqual(Enumerable.Range(0, belted.Parts.Count))
              && belted.Parts.Zip(belted.Parts.Skip(1)).All(p => p.First.Share >= p.Second.Share) && Math.Abs(belted.Parts.Sum(p => p.Share) - 1f) < 0.001f,
            "masks: parts are sorted by size with their pair as index, shares over every used texel");
        Check(Near(belt.MeanSrgb, plain.Parts[0].MeanSrgb, 0.1f) && belt.MeanSrgb.X > 0.7f && Enumerable.Range(210, 21).All(y => belted.PairOfTexel[y * Size + 100] == belt.Pair),
            "masks: the belt has the fabric's colour and covers its rows");
        Check(belted.Parts.Select(p => p.DyeChannel).SequenceEqual([0, 1, -1, -1]), "masks: an Auto belt third in size takes no dye");
    }

    /// <summary>
    /// A mask around the letters' block, larger than the fabric it leaves: the mask is the first pair, the fabric moves to another,
    /// and the letters' inside pair follows it there. The caller's domain is left as it was.
    /// </summary>
    private static void AMaskLargerThanTheFabric()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        var domain = TopDomain();
        var wide = DyeableParts.Find(Top(), domain, Tolerance,
            [Mask("Wide", (x, y) => x is >= 8 and <= 167 && y is >= 8 and <= 247 && !(x is >= 30 and <= 135 && y is >= 30 and <= 210))]);
        var fabric = PartAt(wide, 60, 100);
        Check(PartAt(wide, 20, 20) is { Mask: "Wide", Pair: 0 } && fabric.Mask == null && fabric.Pair != PartAt(plain, 60, 100).Pair,
            $"masks: a mask larger than the fabric left takes the first pair and moves the fabric ({fabric.Pair})");
        Check(PartAt(wide, 81, 100).InsidePair == fabric.Pair && PartAt(plain, 81, 100).InsidePair == PartAt(plain, 60, 100).Pair,
            "masks: the letters inside the fabric follow it to its new pair");
        Check(domain.SequenceEqual(TopDomain()), "masks: the domain passed in is left as it was");
    }

    private static void AMaskOnAFoundPartChangesNoDye()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        var rimMasked = Find(Mask("Rim", (x, y) => x is >= 184 and <= 247 && y is >= 8 and <= 247));
        (int X, int Y)[] probes = [(60, 100), (200, 100), (81, 100), (60, 220)];
        Check(rimMasked.Parts.Count == plain.Parts.Count && PartAt(rimMasked, 200, 100).Mask == "Rim",
            "masks: a mask on the rim the colours found already makes no extra part");
        Check(probes.All(p => PartAt(rimMasked, p.X, p.Y).DyeChannel == PartAt(plain, p.X, p.Y).DyeChannel && PartAt(rimMasked, p.X, p.Y).Pair == PartAt(plain, p.X, p.Y).Pair),
            "masks: and gives every part the same pair and dye");
        Check(rimMasked.PairOfTexel.SequenceEqual(plain.PairOfTexel), "masks: and the same pair on every texel");
    }

    private static void PicksTakeTheirChannels()
    {
        var dye2 = Find(Belt(DyeablePick.Dye2));
        Check(PartAt(dye2, 60, 220).DyeChannel == 1 && PartAt(dye2, 60, 100).DyeChannel == 0 && PartAt(dye2, 200, 100).DyeChannel == -1 && PartAt(dye2, 81, 100).DyeChannel == -1,
            "masks: a belt on Dye 2 leaves Dye 1 to the largest other part and no dye to the rest");
        var none = Find(Belt(DyeablePick.None));
        Check(PartAt(none, 60, 220).DyeChannel == -1 && PartAt(none, 60, 100).DyeChannel == 0 && PartAt(none, 200, 100).DyeChannel == 1,
            "masks: a belt on No dye leaves both dyes to the two largest other parts");
        var shared = Find(Belt(DyeablePick.Dye1), Mask("Yoke", (x, y) => x is >= 8 and <= 167 && y is >= 8 and <= 30, DyeablePick.Dye1));
        Check(shared.Parts.Count == 5 && PartAt(shared, 60, 220).DyeChannel == 0 && PartAt(shared, 60, 20).DyeChannel == 0 && PartAt(shared, 60, 20).Mask == "Yoke"
              && PartAt(shared, 60, 100).DyeChannel == 1 && PartAt(shared, 200, 100).DyeChannel == -1,
            "masks: two masks share Dye 1, and Dye 2 goes to the largest other part");
        var unpicked = Find(Belt(DyeablePick.Dye1));
        Check(PartAt(unpicked, 60, 220).DyeChannel == 0 && PartAt(unpicked, 60, 100).DyeChannel == 1 && PartAt(unpicked, 200, 100).DyeChannel == -1,
            "masks: a belt on Dye 1 moves the fabric to Dye 2");
    }

    private static void MasksThatMakeNoPart()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        var gap = Find(Mask("Gap", (x, y) => x is >= 170 and <= 180 && y is >= 50 and <= 60, DyeablePick.Dye1));
        Check(SameParts(plain, gap), "masks: a mask on no used texel makes no part, stamps nothing and takes no dye");
        var hidden = Find(Belt(), Mask("Inner", (x, y) => x is >= 50 and <= 70 && y is >= 215 and <= 225));
        Check(hidden.Parts.Count == 4 && hidden.Parts.All(p => p.Mask != "Inner"), "masks: a mask whose texels an earlier one has makes no part");
    }

    private static void OverlapGoesToTheEarlierMask()
    {
        var lower = Mask("Lower", (x, y) => x is >= 8 and <= 167 && y is >= 220 and <= 240);
        var first = Find(Belt(), lower);
        Check(first.Parts.Count == 5 && PartAt(first, 60, 225).Mask == "Belt" && PartAt(first, 60, 235).Mask == "Lower" && PartAt(first, 60, 215).Mask == "Belt",
            "masks: where masks overlap, the earlier one has the texels");
        var second = Find(lower, Belt());
        Check(second.Parts.Count == 5 && PartAt(second, 60, 225).Mask == "Lower" && PartAt(second, 60, 215).Mask == "Belt", "masks: in the other order, the other mask has them");
    }

    /// <summary> Mask <paramref name="k"/> of a row of 4x4 squares in the fabric below the letters. </summary>
    private static DyeablePartMask Square(int k) => Mask($"M{k + 1}", (x, y) => x >= 10 + 9 * k && x <= 13 + 9 * k && y is >= 210 and <= 213);

    private static void AtMostFifteenMasks()
    {
        var many = Find(Enumerable.Range(0, 17).Select(Square).ToArray());
        var named = many.Parts.Where(p => p.Mask != null).Select(p => p.Mask!).ToHashSet();
        Check(many.Parts.Count == DyeableParts.MaxParts && named.Count == 15 && named.SetEquals(Enumerable.Range(1, 15).Select(k => $"M{k}")),
            $"masks: at most 15 masks make parts, the first in the list ({many.Parts.Count} parts)");
        Check(PartAt(many, 10 + 9 * 16, 211).Mask == null && PartAt(many, 10 + 9 * 16, 211) == PartAt(many, 60, 100) && many.Merged,
            "masks: a mask past the fifteenth is split by colour with the rest, which merges to one part");
    }

    private static void MasksSurviveTheMerge()
    {
        var fourteen = Find(Enumerable.Range(0, 14).Select(Square).ToArray());
        Check(fourteen.Parts.Count == DyeableParts.MaxParts && fourteen.Merged && fourteen.Parts.Count(p => p.Mask != null) == 14
              && Enumerable.Range(0, 14).All(k => PartAt(fourteen, 11 + 9 * k, 211).Mask == $"M{k + 1}"),
            "masks: when the colours must merge, every mask keeps its part (16 in all)");
    }

    private static void PaddingBesideAMask()
    {
        var plain = DyeableParts.Find(Top(), TopDomain(), Tolerance);
        var edge = Find(Mask("Edge", (x, y) => x is >= 2 and <= 30 && y is >= 100 and <= 150));
        var edgePair = PartAt(edge, 20, 120).Pair;
        Check(PartAt(edge, 20, 120).Mask == "Edge" && edge.PairOfTexel[120 * Size + 4] == edgePair, "masks: an unused texel inside a mask takes its pair");
        Check(edge.PairOfTexel[120 * Size + 0] == edgePair && plain.PairOfTexel[120 * Size + 0] == PartAt(plain, 60, 120).Pair,
            "masks: padding beside a mask region takes the mask's pair");
        Check(edge.PairOfTexel[170 * Size + 0] == PartAt(edge, 60, 170).Pair, "masks: padding beside the fabric still takes the fabric's");
    }

    /// <summary> 1040 wide (worked at half size): a 1-texel red line at an even column, which no work texel's centre lies on. </summary>
    private static void AThinMaskOnALargeTexture()
    {
        const int w = 1040, h = 64;
        var wide = Texture((x, y) => x == 300 && y is >= 8 and <= 55 ? new Vector3(1, 0, 0)
            : x is >= 101 and <= 110 && y is >= 8 and <= 55 ? Vector3.Zero : Vector3.One, w, h);
        var line = DyeableParts.Find(wide, null, Tolerance, [Mask("Line", (x, y) => x == 300 && y is >= 8 and <= 55, width: w, height: h)]);
        var part = line.Parts.FirstOrDefault(p => p.Mask == "Line");
        Check(part != null && part.MeanSrgb.X > 0.9f && part.MeanSrgb.Y < 0.1f && line.PairOfTexel[30 * w + 300] == part.Pair && line.PairOfTexel[30 * w + 301] != part.Pair,
            "masks: a line too thin for the work size keeps its own colour and texels");
        Check(part != null && line.Parts.Count == 3 && Math.Abs(part.Share - 48f / (w * h)) < 1e-5f && Math.Abs(line.Parts.Sum(p => p.Share) - 1f) < 0.001f,
            "masks: above 1024, every part's share counts full-size texels");

        // a 41x31 block of the white beside the stroke, from an odd column and row, as well
        static bool Block(int x, int y) => x is >= 501 and <= 541 && y is >= 9 and <= 39;
        var both = DyeableParts.Find(wide, null, Tolerance, [Mask("Line", (x, y) => x == 300 && y is >= 8 and <= 55, width: w, height: h), Mask("Block", Block, width: w, height: h)]);
        var block = both.Parts.FirstOrDefault(p => p.Mask == "Block");
        Check(block != null && both.Parts.Count == 4 && block.MeanSrgb.X > 0.95f && Math.Abs(block.Share - 41f * 31f / (w * h)) < 1e-5f
              && Enumerable.Range(499, 46).All(x => both.PairOfTexel[20 * w + x] == (x is >= 501 and <= 541 ? block.Pair : both.PairOfTexel[20 * w + 50]))
              && both.Parts.Single(p => p.Mask == "Line").MeanSrgb.X > 0.9f,
            "masks: above 1024, a block mask keeps its own colour and exactly its texels");
    }

    // ── The build ────────────────────────────────────────────────────────────

    private const int FileSize = 64;

    /// <summary> A 64 by 64 diffuse: the left half #E8C8D8 shaded a quarter darker down its height, the right half a flat #2A2430. </summary>
    private static string Halves(string path)
    {
        using var image = new Image<Rgba32>(FileSize, FileSize);
        for (var y = 0; y < FileSize; y++)
            for (var x = 0; x < FileSize; x++)
            {
                var shade = 1f - 0.25f * y / (FileSize - 1);
                image[x, y] = x < FileSize / 2
                    ? new Rgba32((byte)MathF.Round(0xE8 * shade), (byte)MathF.Round(0xC8 * shade), (byte)MathF.Round(0xD8 * shade), 255)
                    : new Rgba32(0x2A, 0x24, 0x30, 255);
            }
        image.SaveAsPng(path);
        return path;
    }

    /// <summary> A black image <paramref name="side"/> square, white over the left half's rows 40 to 55 at 64 texels (scaled to its size). </summary>
    private static string BandMask(string path, int side, byte alpha = 255)
    {
        using var image = new Image<Rgba32>(side, side);
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                int fx = x * FileSize / side, fy = y * FileSize / side;
                image[x, y] = fx < FileSize / 2 && fy is >= 40 and <= 55 ? new Rgba32(255, 255, 255, alpha) : new Rgba32(0, 0, 0, 255);
            }
        image.SaveAsPng(path);
        return path;
    }

    private static DyeableBuildSource Source(string diffuse, params DyeableMaskSource[] masks)
        => new(diffuse, DyeableParts.DefaultSlider, true, 0, [], masks.Length > 0 ? masks : null);

    private static void AnalyzeReadsMaskFiles(string root)
    {
        DyeableBuild.Clear();
        var diffuse = Halves(Path.Combine(root, "mask_halves_d.png"));
        var plain = DyeableBuild.Analyze(Source(diffuse), out _);
        foreach (var side in new[] { 64, 32, 128 })
        {
            var mask = BandMask(Path.Combine(root, $"band_{side}.png"), side);
            var result = DyeableBuild.Analyze(Source(diffuse, new DyeableMaskSource(mask, DyeablePick.Auto)), out var error);
            var a = result?.Analysis;
            Check(a != null && plain != null && a.Parts.Count == plain.Analysis.Parts.Count + 1 && PartAt(a, 10, 47).Mask == $"band_{side}"
                  && PartAt(a, 10, 10).Mask == null && PartAt(a, 10, 60).Mask == null && PartAt(a, 50, 47).Mask == null,
                $"masks: a {side} texel mask file is read at the diffuse's size and makes its band a part ({error})");
        }
        var faint = BandMask(Path.Combine(root, "band_faint.png"), 64, alpha: 100);
        var faintResult = DyeableBuild.Analyze(Source(diffuse, new DyeableMaskSource(faint, DyeablePick.Auto)), out _);
        Check(faintResult != null && faintResult.Analysis.Parts.All(p => p.Mask == null), "masks: white at a low alpha is not inside");

        var missing = Path.Combine(root, "missing_band.png");
        Check(DyeableBuild.Analyze(Source(diffuse, new DyeableMaskSource(missing, DyeablePick.Auto)), out var missingError) == null
              && missingError.Contains("missing_band.png", StringComparison.Ordinal), $"masks: a missing mask file fails the analysis, naming it ({missingError})");
        var broken = Path.Combine(root, "broken_band.png");
        File.WriteAllText(broken, "not an image");
        Check(DyeableBuild.Analyze(Source(diffuse, new DyeableMaskSource(broken, DyeablePick.Auto)), out var brokenError) == null
              && brokenError.Contains("broken_band.png", StringComparison.Ordinal), $"masks: an unreadable mask file fails the analysis, naming it ({brokenError})");
    }

    private static void KeysFollowTheMasks(string root)
    {
        var diffuse = Halves(Path.Combine(root, "key_halves_d.png"));
        var maskPath = BandMask(Path.Combine(root, "key_band.png"), 64);
        var plain = Source(diffuse);
        var auto = Source(diffuse, new DyeableMaskSource(maskPath, DyeablePick.Auto));
        var dye2 = Source(diffuse, new DyeableMaskSource(maskPath, DyeablePick.Dye2));
        Check(auto.AnalysisKey() != plain.AnalysisKey() && auto.AnalysisKey().StartsWith(plain.AnalysisKey() + "|", StringComparison.Ordinal)
              && auto.AnalysisKey().Contains(maskPath, StringComparison.Ordinal) && dye2.AnalysisKey() != auto.AnalysisKey() && dye2.Key() != auto.Key(),
            "masks: the key adds each mask's path and pick after today's key");
        Check(DyeableBuild.StampedKey(auto).Split('|').Length == DyeableBuild.StampedKey(plain).Split('|').Length + 2
              && !DyeableBuild.StampedKey(auto).EndsWith("|none", StringComparison.Ordinal),
            "masks: the stamps add the mask file's");

        DyeableBuild.Clear();
        var first = DyeableBuild.Analyze(auto, out _);
        Check(first != null && ReferenceEquals(DyeableBuild.Analyze(auto, out _), first), "masks: the same source is analysed once");
        var picked = DyeableBuild.Analyze(dye2, out _);
        Check(picked != null && !ReferenceEquals(picked, first) && picked.Analysis.Parts.Single(p => p.Mask != null).DyeChannel == 1,
            "masks: another pick is analysed again");
        var stamped = DyeableBuild.StampedKey(auto);
        var written = File.GetLastWriteTimeUtc(maskPath);
        BandMask(maskPath, 32);
        File.SetLastWriteTimeUtc(maskPath, written.AddMinutes(1));
        Check(DyeableBuild.StampedKey(auto) != stamped && !ReferenceEquals(DyeableBuild.Analyze(auto, out _), first), "masks: a mask file written again is analysed again");
        DyeableBuild.Clear();
    }

    /// <summary> A source as the sidecar and the live recipe stored it before masks. </summary>
    private const string OldSourceJson = """{"DiffusePath":"C:\\made\\up\\top_d.png","Grouping":0.5,"KeepShading":true,"MaterialIndex":0,"Models":[{"Path":"C:\\made\\up\\top.mdl","Links":[],"Written":["/mt_c0101e6000_top_a.mtrl"]}]}""";

    private const string OldAnalysisKey = @"2|C:\made\up\top_d.png|0.5|0|C:\made\up\top.mdl;;/mt_c0101e6000_top_a.mtrl";

    private static void OldJsonKeepsItsKey()
    {
        var source = Newtonsoft.Json.JsonConvert.DeserializeObject<DyeableBuildSource>(OldSourceJson);
        Check(source != null && source.Masks == null && source.AnalysisKey() == OldAnalysisKey && source.Key() == OldAnalysisKey + "|True",
            $"masks: a source saved before masks loads with today's key ({source?.AnalysisKey()})");
        var fresh = new DyeableBuildSource(@"C:\made\up\top_d.png", 0.5f, true, 0, [new DyeableModelRef(@"C:\made\up\top.mdl", [], ["/mt_c0101e6000_top_a.mtrl"])]);
        Check(fresh.AnalysisKey() == OldAnalysisKey && (fresh with { Masks = [] }).AnalysisKey() == OldAnalysisKey, "masks: a source without masks keys as before");
        var recipe = Newtonsoft.Json.JsonConvert.DeserializeObject<ResourceReplacement>($$"""{"GamePath":"chara/x.mtrl","Dyeable":{{OldSourceJson}}}""");
        Check(recipe?.Dyeable?.AnalysisKey() == OldAnalysisKey, "masks: a recipe saved before masks keeps its dyeable key");
        var withMask = fresh with { Masks = [new DyeableMaskSource(@"C:\made\up\belt.png", DyeablePick.Dye2)] };
        var back = Newtonsoft.Json.JsonConvert.DeserializeObject<DyeableBuildSource>(Newtonsoft.Json.JsonConvert.SerializeObject(withMask));
        Check(back?.Key() == withMask.Key() && back.Masks is [{ Dye: DyeablePick.Dye2 }], "masks: a source with masks saved and read back keeps them");
    }

    private static void SlotsKeepTheirMasks()
    {
        var slot = new TextureSlot { UseDyeable = true, DyeableMasks = [new DyeableMask { Path = "belt.png", Dye = DyeablePick.Dye2 }] };
        var copy = slot.Clone();
        Check(copy.DyeableMasks is [{ Path: "belt.png", Dye: DyeablePick.Dye2 }] && !ReferenceEquals(copy.DyeableMasks, slot.DyeableMasks)
              && !ReferenceEquals(copy.DyeableMasks[0], slot.DyeableMasks[0]), "masks: a copied slot has its own copy of the masks");
        copy.DyeableMasks[0].Dye = DyeablePick.None;
        Check(slot.DyeableMasks[0].Dye == DyeablePick.Dye2, "masks: changing the copy's mask leaves the slot's");
        var old = Newtonsoft.Json.JsonConvert.DeserializeObject<TextureSlot>("""{"Type":0,"SourcePath":"top_d.png","UseDyeable":true}""");
        Check(old != null && old.DyeableMasks != null && old.DyeableMasks.Count == 0 && new TextureSlot().DyeableMasks.Count == 0,
            "masks: a slot saved before masks, and a new one, have none");
    }

    private static (PortItem Item, TextureSlot Diffuse) DyeableItem()
    {
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 205));
        var mat = MaterialSetup.FromPreset(MaterialPresets.All.Single(p => p.Name == "Gear with Diffuse"), "mt_c0101e0001_top_a");
        var diffuse = mat.Textures.Single(t => t.Type == TextureType.Diffuse);
        diffuse.SourcePath = "top_d.png";
        DyeableSetup.Enable(mat, diffuse);
        item.Materials.Add(mat);
        return (item, diffuse);
    }

    private static void SourceForPassesTheMasks()
    {
        var (item, diffuse) = DyeableItem();
        var plain = DyeableSetup.SourceFor(item, 0, race => race);
        Check(plain != null && plain.Masks == null, "masks: a diffuse without masks makes a source without masks");
        var plainRef = ItemFingerprint.MaterialRef(item, 0);
        diffuse.DyeableMasks.Add(new DyeableMask { Path = "belt.png", Dye = DyeablePick.Dye1 });
        var masked = DyeableSetup.SourceFor(item, 0, race => race);
        Check(masked?.Masks is [{ Path: "belt.png", Dye: DyeablePick.Dye1 }] && masked.Key() != plain?.Key(), "masks: the source carries the slot's masks");
        var maskedRef = ItemFingerprint.MaterialRef(item, 0);
        diffuse.DyeableMasks[0].Dye = DyeablePick.Dye2;
        Check(maskedRef != plainRef && ItemFingerprint.MaterialRef(item, 0) != maskedRef, "masks: a material's reference follows its masks and their picks");
    }

    private static void ValidatorsNameMissingMasks(string root)
    {
        var there = BandMask(Path.Combine(root, "valid_band.png"), 16);
        var slot = new TextureSlot
        {
            UseDyeable   = true,
            DyeableMasks = [new DyeableMask { Path = there }, new DyeableMask { Path = Path.Combine(root, "gone_band.png") }],
        };
        var issues = new List<PortIssue>();
        PortValidator.ValidateDyeableMasks(slot, new Target(TargetKind.Build), "Top / Diffuse", issues);
        Check(issues.Count == 1 && issues[0].Severity == Severity.Error && issues[0].Message.Contains("gone_band.png", StringComparison.Ordinal),
            "masks: the build names a missing mask file as an error");

        var recipe = new ResourceReplacement
        {
            GamePath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl",
            Authored = new MaterialSetup(),
            Dyeable  = Source("top_d.png", new DyeableMaskSource(there, DyeablePick.Auto), new DyeableMaskSource(Path.Combine(root, "gone_band.png"), DyeablePick.Dye1)),
        };
        var replacementIssues = new List<PortIssue>();
        ReplacementValidator.ValidateDyeableMasks(recipe, new Target(TargetKind.Build), "mt_c0101e0001_top_a.mtrl", replacementIssues);
        Check(replacementIssues.Count == 1 && replacementIssues[0].Severity == Severity.Error && replacementIssues[0].Message.Contains("gone_band.png", StringComparison.Ordinal),
            "masks: the mod editor names a missing mask file as an error");
    }

    private static void SidecarMapsMaskPaths()
    {
        const string modFolder = @"C:\Mods\Some Mod";
        var inMod = Path.Combine(modFolder, "masks", "belt.png");
        const string outside = @"C:\made\up\yoke.png";
        var material = new MaterialSetup();
        material.Textures.Add(new TextureSlot
        {
            Type         = TextureType.Diffuse,
            UseDyeable   = true,
            DyeableMasks = [new DyeableMask { Path = inMod }, new DyeableMask { Path = outside, Dye = DyeablePick.Dye2 }],
        });
        var source = Source(inMod.Replace("belt", "top_d"), new DyeableMaskSource(inMod, DyeablePick.Auto), new DyeableMaskSource(outside, DyeablePick.Dye2));
        var project = new StudioProject();
        project.Replacements.Add(new ResourceReplacement { GamePath = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl", Authored = material, Dyeable = source });
        project.Replacements.Add(new ResourceReplacement
        {
            GamePath  = "chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex",
            Generated = new GeneratedFile { Kind = GeneratedKind.Texture, Dyeable = source },
        });

        var keys = new List<string>();
        SourceLinks.Visit(project, (key, path) =>
        {
            keys.Add(key);
            return path;
        });
        Check(keys.Count == keys.Distinct().Count() && keys.Count(k => k.Contains("mask", StringComparison.Ordinal)) == 6,
            "masks: every mask path of a slot and of a stored source has a key of its own");

        Check(SourceLinks.LinksOutside(project.Replacements[0], modFolder), "masks: a mask outside the mod links the recipe outside it");
        var stored = StudioProjectStore.DeepClone(project);
        SourceLinks.ForSidecar(stored, modFolder);
        var slotMasks = stored.Replacements[0].Authored!.Textures[0].DyeableMasks;
        var sourceMasks = stored.Replacements[0].Dyeable!.Masks!;
        Check(slotMasks[0].Path.StartsWith("mod:", StringComparison.Ordinal) && slotMasks[1].Path == "yoke.png"
              && sourceMasks[0].Path == slotMasks[0].Path && sourceMasks[1].Path == "yoke.png" && sourceMasks[1].Dye == DyeablePick.Dye2
              && stored.Replacements[1].Generated!.Dyeable!.Masks![1].Path == "yoke.png",
            "masks: the sidecar keeps a mask in the mod relative to it and one outside by name only");
        var read = StudioProjectStore.DeepClone(stored);
        SourceLinks.FromSidecar(read, modFolder);
        Check(read.Replacements[0].Authored!.Textures[0].DyeableMasks[0].Path == inMod && read.Replacements[0].Dyeable!.Masks![0].Path == inMod,
            "masks: read back, a mask in the mod has its full path again");
        var noMasks = new ResourceReplacement { GamePath = "chara/x.mtrl", Dyeable = Source(inMod) };
        SourceLinks.Visit(noMasks, (_, path) => path);
        Check(noMasks.Dyeable!.Masks == null, "masks: a stored source without masks keeps none");
    }

    // ── Finding masks ────────────────────────────────────────────────────────

    /// <summary> An image whose texels are white where <paramref name="white"/> says, else black; <paramref name="grey"/> paints a grey level instead. </summary>
    private static DecodedTexture Bw(int width, int height, Func<int, int, bool> white, Func<int, int, bool>? grey = null)
        => Texture((x, y) => grey?.Invoke(x, y) == true ? new Vector3(0.5f) : white(x, y) ? Vector3.One : Vector3.Zero, width, height);

    private static void MasksAreBlackAndWhite()
    {
        Check(PartMasks.IsBlackAndWhite(Bw(64, 64, (x, _) => x < 20)), "finding masks: a black image with a white area is a mask");
        Check(!PartMasks.IsBlackAndWhite(Bw(64, 64, (_, _) => false, (_, _) => true)), "finding masks: a grey image is not");
        Check(!PartMasks.IsBlackAndWhite(Bw(64, 64, (_, _) => true)) && !PartMasks.IsBlackAndWhite(Bw(64, 64, (_, _) => false)),
            "finding masks: all white or all black is not");
        Check(!PartMasks.IsBlackAndWhite(Bw(100, 100, (x, y) => x == 0 && y < 9)) && PartMasks.IsBlackAndWhite(Bw(100, 100, (x, y) => x == 0 && y < 11)),
            "finding masks: white must cover at least 0.1% of it");
        Check(!PartMasks.IsBlackAndWhite(Bw(100, 100, (x, _) => x < 50, (x, _) => x is 50 or 51 or 52)) && PartMasks.IsBlackAndWhite(Bw(100, 100, (x, _) => x < 50, (x, _) => x == 50)),
            "finding masks: at most 2% of it may be grey");
        var faint = Bw(64, 64, (x, _) => x < 20);
        for (var i = 0; i < 64 * 64; i++)
            faint.Bgra[i * 4 + 3] = 0;
        Check(!PartMasks.IsBlackAndWhite(faint), "finding masks: white under no alpha is black");
        // 2000 wide, looked at 512 wide: point sampling keeps a sharp edge black or white.
        Check(PartMasks.IsBlackAndWhite(Bw(2000, 40, (x, _) => x % 7 < 3)), "finding masks: a large mask is sampled, its edges kept sharp");
    }

    private static void MasksAreNamedAsMasks()
    {
        Check(PartMasks.NamedAsMask("Masks/Mask_Belt.png") && PartMasks.NamedAsMask("belt mask 2.png") && PartMasks.NamedAsMask("MASK.png")
              && PartMasks.NamedAsMask("Belt_Masks.png"),
            "finding masks: a file named with the word mask or masks is a mask");
        Check(PartMasks.NamedAsMask("Coat_ButtonMask.png") && PartMasks.NamedAsMask("BeltMask.png") && PartMasks.NamedAsMask("ButtonMask.png")
              && PartMasks.NamedAsMask("Coat_ButtonMasks.png"), "finding masks: so is one whose word ends in mask or masks");
        Check(PartMasks.NamedAsMask("MaskBelt.png") && PartMasks.NamedAsMask("Masking_Tape.png"), "finding masks: and one whose word starts with mask");
        Check(PartMasks.NamedAsMask("Aoi_Mask.png"), "finding masks: a word that only starts like a map's is compared whole");
        Check(!PartMasks.NamedAsMask("Belt.png"), "finding masks: one without it is not");
        Check(!PartMasks.NamedAsMask("Mask_Metallic.png") && !PartMasks.NamedAsMask("Roughness_Mask.png") && !PartMasks.NamedAsMask("AO_Mask.png")
              && !PartMasks.NamedAsMask("Alpha_Mask.png") && !PartMasks.NamedAsMask("Opacity Mask.png"),
            "finding masks: a mask named as a metallic, roughness, occlusion or opacity map is not");
        Check(!PartMasks.NamedAsMask("MetallicMask.png") && !PartMasks.NamedAsMask("Coat_AOMask.png") && !PartMasks.NamedAsMask("AlphaMask.png"),
            "finding masks: nor is one whose word before mask names such a map");
        string[] effects = ["Outline_Mask", "ShadowMask", "Shade_Mask", "MatcapMask", "Rim Mask", "EmissionMask", "Emissive_Mask", "GlowMask",
                            "Dissolve_Mask", "Normal_Mask", "BumpMask", "Specular_Mask"];
        Check(effects.All(name => !PartMasks.NamedAsMask(name + ".png")), "finding masks: a shader effect's mask is not, by its word or the part before mask");
        string[] compounds = ["OutlineWidthMask", "ShadowStrengthMask", "ShadowBorderMask", "MatCapBlendMask", "AOMask", "MetallicMask", "AlphaMask", "CutoutMask",
                              "MaskMetallic", "Coat_MaskAO"];
        Check(compounds.All(name => !PartMasks.NamedAsMask(name + ".png")),
            "finding masks: nor is one whose word before a trailing mask, or after a leading one, starts with an effect or map word");
        Check(!PartMasks.NamedAsMask("Coat_Cutout_Mask.png") && !PartMasks.NamedAsMask("Coat_Transparent_Mask.png") && !PartMasks.NamedAsMask("MaskRimLight.png"),
            "finding masks: nor is a cutout's or a transparency's mask");
        Check(PartMasks.NamedAsMask("MaskTrim.png") && PartMasks.NamedAsMask("BrimMask.png") && PartMasks.NamedAsMask("Hair_Clip_Mask.png"),
            "finding masks: a word that only ends like an effect's is a mask");
    }

    /// <summary> Writes a stash texture and lists it with its purpose and groups. </summary>
    private static string StashImage(StashManifest manifest, string folder, string relative, TexturePurpose purpose,
        DecodedTexture image, params string[] groups)
    {
        manifest.Entries.Add(new StashEntry { Path = relative, Kind = StashKind.Texture, Purpose = purpose, Groups = groups.ToList() });
        var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var png = Image.LoadPixelData<Bgra32>(image.Bgra, image.Width, image.Height);
        png.SaveAsPng(path);
        return path;
    }

    private static StashMaterial MaterialOf(string name, string diffuse)
        => new() { Name = name, Textures = { [TexturePurpose.Diffuse] = diffuse } };

    /// <summary>
    /// A pack whose model names "Top" and whose stash names its colour variants "Top Default" and "Top Red": only the red one lists
    /// the masks. A metallic-named mask, another set's mask, a mask of another material in a prefab named "Top Default" and a mask
    /// file the set uses as its normal are left out; a grey image named as a mask is dropped where the masks are read; the
    /// default's Mask pick counts.
    /// </summary>
    private static void TheSetsMasksAreFound(string root)
    {
        var stash = Path.GetFullPath(Path.Combine(root, "mask-stash"));
        if (Directory.Exists(stash))
            Directory.Delete(stash, true);
        var outfit = Path.Combine(stash, "Outfit");
        var manifest = new StashManifest { Source = @"C:\made\up\Outfit.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };
        var diffuse = TexturePurpose.Diffuse;
        var maskPurpose = TexturePurpose.Mask;
        var flat = Texture((_, _) => new Vector3(0.7f, 0.4f, 0.5f), 32, 32);
        var defaultDiffuse = StashImage(manifest, outfit, "Textures/Top_Default.png", diffuse, flat, "Top Default");
        StashImage(manifest, outfit, "Textures/Top_Red.png", diffuse, flat, "Top Red");
        StashImage(manifest, outfit, "Textures/Skirt.png", diffuse, flat, "Skirt");
        StashImage(manifest, outfit, "Textures/Sleeve.png", diffuse, flat, "Sleeve");
        var belt = StashImage(manifest, outfit, "Masks/Mask_Belt.png", maskPurpose, Bw(32, 32, (_, y) => y > 24), "Top Red");
        var trim = StashImage(manifest, outfit, "Masks/Mask_Collar_Trim.png", maskPurpose, Bw(32, 32, (_, y) => y < 4), "Top Red");
        var cuff = StashImage(manifest, outfit, "Masks/Mask_Cuff.png", TexturePurpose.Other, Bw(32, 32, (x, _) => x < 4), "Top Red");
        var lace = StashImage(manifest, outfit, "Masks/Mask_Lace.png", TexturePurpose.Occlusion, Bw(32, 32, (x, y) => x > 28 && y > 28), "Top Red");
        var grey = StashImage(manifest, outfit, "Masks/Grey_Mask.png", maskPurpose, Texture((_, _) => new Vector3(0.5f), 32, 32), "Top Red");
        StashImage(manifest, outfit, "Masks/Mask_Metallic.png", maskPurpose, Bw(32, 32, (x, _) => x < 8), "Top Red");
        var skirtMask = StashImage(manifest, outfit, "Masks/Mask_Skirt.png", maskPurpose, Bw(32, 32, (x, _) => x > 16), "Skirt");
        // The prefab "Top Default" holds the sleeve too, so the sleeve's mask lists the prefab beside its own material.
        StashImage(manifest, outfit, "Masks/Mask_Sleeve.png", maskPurpose, Bw(32, 32, (x, _) => x > 20), "Sleeve", "Top Default");
        StashImage(manifest, outfit, "Textures/Top_Mask_N.png", TexturePurpose.Other, Bw(32, 32, (_, y) => y > 10), "Top Default");
        var topDefault = MaterialOf("Top Default", "Textures/Top_Default.png");
        topDefault.Textures[TexturePurpose.Mask] = "Masks/Mask_Belt.png";
        topDefault.Textures[TexturePurpose.Normal] = "Textures/Top_Mask_N.png";
        manifest.Materials.Add(topDefault);
        var topRed = MaterialOf("Top Red", "Textures/Top_Red.png");
        topRed.Textures[TexturePurpose.Occlusion] = "Masks/Mask_Lace.png";
        manifest.Materials.Add(topRed);
        manifest.Materials.Add(MaterialOf("Skirt", "Textures/Skirt.png"));
        manifest.Materials.Add(MaterialOf("Sleeve", "Textures/Sleeve.png"));
        manifest.Write(outfit);
        var model = Path.Combine(outfit, "Blender", "Outfit.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/Top.mtrl", "/Skirt.mtrl"]));

        var lookup = ModelTextureLookup.Open(model, [stash], []);
        var top = lookup.Find("/Top.mtrl");
        Check(top.PartMasks.SequenceEqual([grey, belt, cuff, lace, trim]),
            $"finding masks: the colour variants' masks are the set's, shortest name first, then by name, a Mask and an Occlusion pick among them, unread ({string.Join(", ", top.PartMasks.Select(Path.GetFileName))})");
        Check(lookup.Find("/Skirt.mtrl").PartMasks.SequenceEqual([skirtMask]), "finding masks: another set's mask is its own, not the top's");
        Check(DyeableDomain.UsedMasks(top.PartMasks, null, 32, 32).SequenceEqual([belt, cuff, lace, trim]), "finding masks: read, the grey one is dropped");

        // A material named exactly as the model names it lists none; its colour variant, in the same texture set, lists one.
        var coat = Path.Combine(stash, "Coat");
        var coatManifest = new StashManifest { Source = @"C:\made\up\Coat.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };
        StashImage(coatManifest, coat, "Textures/Coat.png", diffuse, flat, "Coat");
        StashImage(coatManifest, coat, "Textures/Coat_Red.png", diffuse, flat, "Coat Red");
        var hem = StashImage(coatManifest, coat, "Masks/Mask_Hem.png", maskPurpose, Bw(32, 32, (_, y) => y > 28), "Coat Red");
        coatManifest.Materials.Add(MaterialOf("Coat", "Textures/Coat.png"));
        coatManifest.Materials.Add(MaterialOf("Coat Red", "Textures/Coat_Red.png"));
        coatManifest.Write(coat);
        var coatModel = Path.Combine(coat, "Blender", "Coat.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(coatModel)!);
        File.WriteAllBytes(coatModel, ModCheckFixtures.Mdl(["/Coat.mtrl"]));
        var coatFound = ModelTextureLookup.Open(coatModel, [stash], []).Find("/Coat.mtrl");
        Check(coatFound.PartMasks.SequenceEqual([hem]),
            $"finding masks: a material whose diffuse is one of the found variants brings its masks ({string.Join(", ", coatFound.Diffuses.Select(Path.GetFileName))}; {string.Join(", ", coatFound.PartMasks.Select(Path.GetFileName))})");

        // Find masks on a slot holding only the default diffuse: the model's own name for the material finds them.
        var source = new DyeableBuildSource(defaultDiffuse, DyeableParts.DefaultSlider, true, 0,
            [new DyeableModelRef(model, [], ["/mt_c0101e0001_top_a.mtrl", "/mt_c0101e0001_top_b.mtrl"])]);
        Check(DyeableDomain.MaterialNameIn(source.Models[0], 0) == "/Top.mtrl" && DyeableDomain.MaterialNameIn(source.Models[0], 1) == "/Skirt.mtrl",
            "finding masks: a material's name in the model comes through the build's links");
        var forSlot = MaterialFitJobs.PartMasksFor(source, [stash], [], CancellationToken.None);
        Check(forSlot.SequenceEqual([belt, cuff, lace, trim]), $"finding masks: Find masks finds them for a slot holding only the default ({string.Join(", ", forSlot.Select(Path.GetFileName))})");
        Check(MaterialFitJobs.PartMasksFor(source with { Models = [] }, [stash], [], CancellationToken.None).Count == 0,
            "finding masks: without a model there is nothing to look in");

        // The fit itself: the candidate carries them and its diffuse slot remembers them.
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { SourcePath = model });
        var outcome = MaterialFitJobs.Run(new MaterialFitRequest(item.Key, model, [], item.Subject,
            RaceInfo.BaseFor(PlayerGender.Female), null), [stash], [], CancellationToken.None);
        var candidate = outcome.Fit?.Candidates.FirstOrDefault(c => c.Material == 0);
        Check(candidate != null && candidate.Masks.SequenceEqual([belt, cuff, lace, trim])
              && outcome.Fit!.Materials[0].Textures.Single(t => t.Type == TextureType.Diffuse).DyeableMasks.Select(m => m.Path).SequenceEqual([belt, cuff, lace, trim]),
            $"finding masks: the fit lists them on the candidate and its diffuse slot ({outcome.Problem}; {string.Join(", ", candidate?.Masks.Select(Path.GetFileName) ?? [])})");
    }

    private static void UsedMasksFollowTheDomain(string root)
    {
        var folder = Path.Combine(root, "used-masks");
        Directory.CreateDirectory(folder);
        string Save(string name, DecodedTexture image)
        {
            var path = Path.Combine(folder, name);
            using var png = Image.LoadPixelData<Bgra32>(image.Bgra, image.Width, image.Height);
            png.SaveAsPng(path);
            return path;
        }
        var left = Save("Mask_Left.png", Bw(16, 16, (x, _) => x < 4));
        var right = Save("Mask_Right.png", Bw(16, 16, (x, _) => x > 12));
        var broken = Path.Combine(folder, "Mask_Broken.png");
        File.WriteAllText(broken, "not an image");
        var grey = Save("Grey_Mask.png", Texture((x, _) => new Vector3(x < 4 ? 1f : 0.5f), 16, 16));
        // The meshes draw the left half of a 32 by 32 diffuse; the masks are read at that size.
        var domain = new int[32 * 32];
        for (var i = 0; i < domain.Length; i++)
            domain[i] = i % 32 < 16 ? 0 : -1;
        Check(DyeableDomain.UsedMasks([right, left, broken, grey], domain, 32, 32).SequenceEqual([left]),
            "finding masks: a mask whose white the meshes don't draw is dropped, and so are one that can't be read and one not black and white");
        Check(DyeableDomain.UsedMasks([right, left, broken, grey], null, 32, 32).SequenceEqual([right, left]),
            "finding masks: without meshes every black-and-white mask is kept, and only those");
        var diffuse = Save("used_d.png", Texture((_, _) => Vector3.One, 32, 32));
        Check(DyeableDomain.UsedMasks([right, grey, left], [new DyeableModelRef(Path.Combine(folder, "missing.mdl"), [], ["a"])], 0, diffuse).SequenceEqual([right, left]),
            "finding masks: a model that can't be read keeps every black-and-white one");
        Check(DyeableDomain.UsedMasks([right, grey, left], [], 0, Path.Combine(folder, "missing_d.png")).SequenceEqual([right, left]),
            "finding masks: so does a diffuse that can't be read");
        Check(DyeableDomain.UsedMasks([], [], 0, diffuse).Count == 0, "finding masks: no masks, none used");
    }

    private static void SlotMasksAndLines(string root)
    {
        var slot = new TextureSlot { Type = TextureType.Diffuse, DyeableMasks = [new DyeableMask { Path = @"C:\made\up\Mask_Belt.png", Dye = DyeablePick.Dye2 }] };
        Check(DyeableSetup.AddMasks(slot, [@"C:\made\up\mask_belt.png", @"C:\made\up\Mask_Hem.png", "", @"C:\made\up\Mask_Hem.png"]) == 1
              && slot.DyeableMasks is [{ Dye: DyeablePick.Dye2 }, { Path: @"C:\made\up\Mask_Hem.png", Dye: DyeablePick.Auto }],
            "slot masks: added masks go on Auto, once each, after the ones it has");

        var folder = Path.Combine(root, "variant-source");
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        string Png(string name)
        {
            var path = Path.Combine(folder, name);
            using var png = Image.LoadPixelData<Bgra32>(Texture((_, _) => Vector3.One, 4, 4).Bgra, 4, 4);
            png.SaveAsPng(path);
            return path;
        }
        string a = Png("a.png"), b = Png("b.png"), mine = Png("mine.png");
        var variants = new TextureSlot { Type = TextureType.Diffuse, UseVariants = true, SourcePath = @"C:\made\up\folder", VariantPaths = [a, b] };
        DyeableSetup.PickVariantSource(variants);
        Check(variants.SourcePath == a && variants.VariantPaths.Count == 2 && DyeableSetup.VariantIndexOf(variants) == 0,
            "slot masks: a slot of variants made dyeable takes its first variant, and keeps the list");
        variants.SourcePath = b.ToUpperInvariant();
        DyeableSetup.PickVariantSource(variants);
        Check(variants.SourcePath == b.ToUpperInvariant() && DyeableSetup.VariantIndexOf(variants) == 1, "slot masks: one that has a variant as its file keeps it");

        // A slot of variants set to File, another file browsed, then Dyeable: made from that file, which is none of the variants.
        var browsed = new TextureSlot { Type = TextureType.Diffuse, SourcePath = mine, VariantPaths = [a, b] };
        DyeableSetup.PickVariantSource(browsed);
        Check(browsed.SourcePath == mine && DyeableSetup.VariantIndexOf(browsed) == -1, "slot masks: a slot on File keeps a readable file of its own over old variants, at no variant");
        var unreadable = new TextureSlot { Type = TextureType.Diffuse, SourcePath = Path.Combine(folder, "gone.png"), VariantPaths = [a, b] };
        DyeableSetup.PickVariantSource(unreadable);
        Check(unreadable.SourcePath == a, "slot masks: one on File whose file is not there takes the first variant");
        var older = new TextureSlot { Type = TextureType.Diffuse, UseVariants = true, SourcePath = folder };
        DyeableSetup.PickVariantSource(older);
        Check(older.SourcePath == a && older.VariantPaths.SequenceEqual([a, b, mine]),
            "slot masks: an older slot whose variants are a folder takes its first image, and keeps the folder's images as its list");
        var olderOnFile = new TextureSlot { Type = TextureType.Diffuse, SourcePath = folder };
        DyeableSetup.PickVariantSource(olderOnFile);
        Check(olderOnFile.SourcePath == a, "slot masks: so does one whose folder was left on File");
        var none = new TextureSlot { Type = TextureType.Diffuse, UseVariants = true, SourcePath = Path.Combine(folder, "empty") };
        DyeableSetup.PickVariantSource(none);
        Check(none.SourcePath == Path.Combine(folder, "empty") && none.VariantPaths.Count == 0, "slot masks: without variants nothing changes");

        var rows = DyeablePopupModel.MaskRows([@"C:\made\up\Mask_Belt.png", @"C:\made\up\Mask_Hem.png"], path => path.EndsWith("Belt.png", StringComparison.Ordinal));
        Check(rows is [{ Name: "Mask_Belt.png", Found: true }, { Name: "Mask_Hem.png", Found: false }], "slot masks: a row per mask with its file name, a missing one marked");
        Check(DyeablePopupModel.PickLabels.Length == Enum.GetValues<DyeablePick>().Length
              && Enum.GetValues<DyeablePick>().Select(DyeablePopupModel.PickLabel).Distinct().Count() == DyeablePopupModel.PickLabels.Length,
            "slot masks: one dye label per pick");
        Check(DyeablePopupModel.PartsLine(3, 0, false) == DyeablePopupModel.PartCount(3) && DyeablePopupModel.PartsLine(4, 1, false).StartsWith(DyeablePopupModel.PartCount(4), StringComparison.Ordinal)
              && DyeablePopupModel.PartsLine(4, 1, false) != DyeablePopupModel.PartsLine(4, 0, false)
              && DyeablePopupModel.PartsLine(4, 1, true).StartsWith(DyeablePopupModel.PartsLine(4, 1, false), StringComparison.Ordinal)
              && DyeablePopupModel.PartsLine(4, 1, true) != DyeablePopupModel.PartsLine(4, 1, false),
            "slot masks: the parts line says how many parts come from masks only when any do, then shading kept");
        Check(DyeablePopupModel.MaskCount(1) != DyeablePopupModel.MaskCount(2) && DyeablePopupModel.MaskCount(2).StartsWith('2'), "slot masks: one mask and several are counted apart");

        var lines = DyeablePopupModel.Lines(Find(Belt()), keepShading: true);
        Check(lines.Count == 4 && lines.Single(l => l.Mask != null) is { Mask: "Belt", Name: "Belt" } && lines.Where(l => l.Mask == null).All(l => l.Name == l.Hex),
            "slot masks: a mask part's line shows its mask's name where a colour part shows its hex");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static DecodedTexture Texture(Func<int, int, Vector3> srgb, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var c = srgb(x, y);
                var i = (y * width + x) * 4;
                bgra[i] = (byte)Math.Round(c.Z * 255);
                bgra[i + 1] = (byte)Math.Round(c.Y * 255);
                bgra[i + 2] = (byte)Math.Round(c.X * 255);
                bgra[i + 3] = 255;
            }
        return new DecodedTexture(bgra, width, height, width, height, 0, 1);
    }

    private static bool Near(Vector3 a, Vector3 b, float tol)
        => Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Z - b.Z) <= tol;
}
