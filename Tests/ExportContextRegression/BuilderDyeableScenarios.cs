using System.Numerics;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The builder's Make dyeable: which materials offer it, and what turning it on and off does to the slots. </summary>
internal static class BuilderDyeableScenarios
{
    public static void Run(string testRoot)
    {
        EnableAddsAPlaceholderIndex();
        OnlyCharacterIsOffered();
        DyeableShowsWhereItIsBuilt();
        TakingTheIndexEndsDyeable();
        CloneKeepsTheFields();
        MaskAndIndexFollowTheDiffuse();
        PresetSwitchEndsDyeable();
        AutoLinksPickByName();
        HandLinksWin();
        AnEmptyMeshKeepsItsSlot();
        ModelsOfFollowTheBuild();
        NoModelReadsTheWholeTexture();

        var root = Path.Combine(testRoot, "BuilderDyeable");
        Directory.CreateDirectory(root);
        var result = TwoPartsAndAnIndex(root);
        if (result != null)
        {
            PlaceholderMaskGrows(result);
            TableGoesIntoTheMaterial(result);
        }
        DeepGradientGoesIntoTheMask(root);
        CutoutsReachTheNormal(root);
        OpacityNormalKeepsAPinhole(root);
        RewrittenDiffuseMissesTheCache(root);
        AHitKeepsItsAnalysis(root);
        AClearDiffuseIsOnePart(root);
    }

    private const int Size = 64;

    /// <summary>
    /// A 64 by 64 diffuse: one half #E8C8D8 shaded a quarter darker down its height, the other half a flat #2A2430, and
    /// alpha 0 where <paramref name="cut"/> says.
    /// </summary>
    private static string Halves(string path, bool lightOnLeft = true, Func<int, int, bool>? cut = null)
    {
        using var image = new Image<Rgba32>(Size, Size);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var shade = 1f - 0.25f * y / (Size - 1);
                var alpha = (byte)(cut?.Invoke(x, y) == true ? 0 : 255);
                image[x, y] = x < Size / 2 == lightOnLeft
                    ? new Rgba32((byte)MathF.Round(0xE8 * shade), (byte)MathF.Round(0xC8 * shade), (byte)MathF.Round(0xD8 * shade), alpha)
                    : new Rgba32(0x2A, 0x24, 0x30, alpha);
            }
        image.SaveAsPng(path);
        return path;
    }

    private static DyeableBuildSource Source(string path) => new(path, DyeableParts.DefaultSlider, true, 0, []);

    private static DecodedTexture Flat(int size, byte b, byte g, byte r)
    {
        var bgra = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
            (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (b, g, r, 255);
        return new DecodedTexture(bgra, size, size, size, size, 0, 1);
    }

    private static DyeableResult? TwoPartsAndAnIndex(string root)
    {
        var result = DyeableBuild.Analyze(Source(Halves(Path.Combine(root, "halves_d.png"))), out var error);
        Require(result != null, $"a two-colour diffuse is analysed ({error})");
        if (result == null)
            return null;
        Check(result.Analysis.Parts.Count == 2, $"a two-colour diffuse has two parts ({result.Analysis.Parts.Count})");
        Check(result.Analysis.WholeTexture, "a diffuse without a model reads the whole texture");
        var index = TextureDecoder.Decode(DyeableBuild.IndexTex(result), int.MaxValue);
        Check(index.Width == Size && index.Height == Size && index.Mips == TextureFiles.FullMipCount(Size, Size), "the index is at the diffuse's size with every mip level");
        Check(Enumerable.Range(0, Size * Size).All(i => index.Bgra[i * 4 + 2] == (i % Size < Size / 2 ? 0 : 17) && index.Bgra[i * 4 + 1] == 255),
            "the index has red 0 on the left half, 17 on the right and green 255");
        return result;
    }

    private static void PlaceholderMaskGrows(DyeableResult result)
    {
        var mask = TextureDecoder.Decode(DyeableBuild.MaskTex(result, Flat(16, 255, 255, 255)), int.MaxValue);
        Check(mask.Width == Size && mask.Height == Size, "a placeholder mask grows to the diffuse's size");
        int At(int x, int y, int c) => mask.Bgra[(y * Size + x) * 4 + c];
        Check(At(8, 8, 2) == 255 && At(8, 8, 1) == 128 && At(48, 40, 2) == 255 && At(48, 40, 1) == 128,
            "a placeholder mask starts from the plain mask");
        var column = Enumerable.Range(8, Size - 8).Select(y => At(8, y, 0)).ToArray();
        Check(column.Zip(column.Skip(1)).All(p => p.First >= p.Second) && column[^1] < column[0] - 20,
            "the mask's blue on the left half follows the ramp");
        Check(Enumerable.Range(0, Size).All(y => At(48, y, 0) == 255), "the mask's blue on the flat half stays full");
    }

    private static void DeepGradientGoesIntoTheMask(string root)
    {
        var path = Path.Combine(root, "gradient_d.png");
        using var image = new Image<Rgba32>(Size, Size);
        for (var x = 0; x < Size; x++)
        {
            var level = (byte)MathF.Round(255 * (0.1f + 0.9f * MathF.Pow(x / (Size - 1f), 3)));
            for (var y = 0; y < Size; y++)
                image[x, y] = new Rgba32(level, level, level, 255);
        }
        image.SaveAsPng(path);
        var result = DyeableBuild.Analyze(Source(path), out var error);
        Require(result != null, $"a shaded diffuse is analysed ({error})");
        if (result == null)
            return;
        var index = TextureDecoder.Decode(DyeableBuild.IndexTex(result), int.MaxValue);
        var mask = TextureDecoder.Decode(DyeableBuild.MaskTex(result, null), int.MaxValue);
        Check(result.Analysis.Parts.Count == 1 && Enumerable.Range(0, Size * Size).All(i => index.Bgra[i * 4 + 2] == 0),
            "a smooth gradient uses one row even without a model");
        var bright = result.Analysis.Parts[0].BrightSrgb.X;
        Check(Enumerable.Range(0, Size - 4).All(x => Math.Abs(mask.Bgra[x * 4] * bright - image[x, 0].R) < 1f)
              && mask.Bgra[(Size - 1) * 4] == 255, "the row and mask reconstruct the dark ramp up to the highlight clamp");
    }

    private static void TableGoesIntoTheMaterial(DyeableResult result)
    {
        var preset = File.ReadAllBytes(MaterialEditorScenarios.PresetPath(MaterialEditorScenarios.MaskPreset));
        var table = MaterialDocument.From(MtrlReader.Read(DyeableBuild.Material(preset, result, keepShading: true))).Table;
        var parts = result.Analysis.Parts;
        static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 0.002f;
        Check(table?.Dye != null && parts.Count == 2
              && Near(table.Rows[0].Diffuse, DyeableColour.SrgbToRow(parts[0].BrightSrgb)) && Near(table.Rows[1].Diffuse, DyeableColour.SrgbToRow(parts[0].BrightSrgb))
              && Near(table.Rows[2].Diffuse, DyeableColour.SrgbToRow(parts[1].BrightSrgb)) && Near(table.Rows[3].Diffuse, DyeableColour.SrgbToRow(parts[1].BrightSrgb)),
            "the material's rows hold each part's colour");
        Check(table?.Dye is { } dye && dye[0].Flags == 0x1 && dye[0].Channel == 0 && dye[1] == dye[0]
              && dye[2].Flags == 0x1 && dye[2].Channel == 1 && dye[3] == dye[2] && dye[0].Template == DyeableConversion.DefaultTemplate,
            "the material dyes the two parts on channels 1 and 2");
    }

    private static void CutoutsReachTheNormal(string root)
    {
        var cut = DyeableBuild.Analyze(Source(Halves(Path.Combine(root, "cutout_d.png"), cut: (x, y) => x < 16 && y < 16)), out var error);
        Require(cut != null, $"a diffuse with a cutout is analysed ({error})");
        if (cut == null)
            return;
        Check(DyeableBuild.HasCutout(cut), "a diffuse with alpha 0 in a corner has a cutout");
        var whole = DyeableBuild.Analyze(Source(Halves(Path.Combine(root, "solid_d.png"))), out _);
        Check(whole != null && !DyeableBuild.HasCutout(whole) && whole.Alpha == null, "an opaque diffuse has no cutout and keeps no alpha");
        Check(whole != null && DyeableBuild.WithOpacity(Flat(32, 200, 100, 50), whole) is { Width: Size } solid
              && Enumerable.Range(0, Size * Size).All(i => solid.Bgra[i * 4] == 255), "an opaque diffuse makes the normal's blue full");

        static int Blue(DecodedTexture t, int x, int y) => t.Bgra[(y * t.Width + x) * 4];
        var large = DyeableBuild.WithOpacity(Flat(128, 200, 100, 50), cut);
        Check(large.Width == 128 && large.Height == 128, "a larger normal keeps its size");
        Check(Blue(large, 0, 0) == 0 && Blue(large, 29, 29) == 0 && Blue(large, 34, 34) == 255 && Blue(large, 127, 127) == 255,
            "the normal's blue is 0 in the cutout and 255 elsewhere");
        Check(large.Bgra[1] == 100 && large.Bgra[2] == 50, "the normal keeps its red and green");

        var line = DyeableBuild.Analyze(Source(Halves(Path.Combine(root, "line_d.png"), cut: (x, _) => x == 20)), out _);
        Check(line != null && DyeableBuild.WithOpacity(Flat(32, 200, 100, 50), line) is { Width: Size, Height: Size } small
              && Enumerable.Range(0, Size).All(y => Blue(small, 20, y) == 0 && Blue(small, 19, y) == 255 && Blue(small, 21, y) == 255)
              && small.Bgra[1] == 100 && small.Bgra[2] == 50,
            "a smaller normal grows to the diffuse's size, so a 1-texel cutout line survives");

        var placeholder = DyeableBuild.WithOpacity(Flat(16, 255, 255, 255), cut);
        Check(placeholder.Width == Size && placeholder.Height == Size && placeholder.Bgra[1] == 128 && placeholder.Bgra[2] == 128
              && Blue(placeholder, 0, 0) == 0 && Blue(placeholder, Size - 1, Size - 1) == 255, "a placeholder normal becomes a flat normal at the diffuse's size");
        Check(DyeableBuild.WithOpacity(null, cut) is { Width: Size, Height: Size }, "no normal becomes a flat normal at the diffuse's size");
    }

    /// <summary> The made normal file keeps a cutout too small for <see cref="GameNormal.CarriesOpacity(string)"/> to count as one. </summary>
    private static void OpacityNormalKeepsAPinhole(string root)
    {
        var cache = Path.Combine(root, "cache");
        var normalPath = Path.Combine(root, "pinhole_n.png");
        using (var image = new Image<Rgba32>(Size, Size, new Rgba32(100, 150, 255, 255)))
            image.SaveAsPng(normalPath);
        var normal = new TextureSlot { Type = TextureType.Normal, SourcePath = normalPath, GreenDirection = NormalGreenMode.OpenGl };
        var pinhole = Halves(Path.Combine(root, "pinhole_d.png"), cut: (x, y) => x == 40 && y == 40);

        var made = DyeableBuild.OpacityNormal(normal, pinhole, cache, 1f, out var error);
        Require(made != null && File.Exists(made), $"a diffuse with a one-texel cutout makes a normal with its opacity ({error})");
        if (made == null)
            return;
        using (var image = Image.Load<Rgba32>(made))
            Check(image[40, 40].B == 0 && image[39, 40].B == 255 && image[10, 10] is { R: 100, G: 150, B: 255 },
                "the made normal keeps the one-texel cutout in its blue and its own red and green");
        Check(DyeableBuild.OpacityNormal(normal, pinhole, cache, 1f, out _) == made, "the made normal is made once");

        var halved = DyeableBuild.OpacityNormal(normal, pinhole, cache, 0.5f, out _);
        using (var image = Image.Load<Rgba32>(halved!))
            Check(image[10, 10].B == 128 && image[40, 40].B == 0, "the opacity is scaled for a Translucent material");

        var flat = DyeableBuild.OpacityNormal(new TextureSlot { Type = TextureType.Normal, UseWhiteDummy = true }, pinhole, cache, 1f, out _);
        using (var image = Image.Load<Rgba32>(flat!))
            Check(image.Width == Size && image[40, 40].B == 0 && image[10, 10] is { R: 128, G: 128, B: 255 }, "a placeholder normal becomes a flat normal with the cutout");

        Check(DyeableBuild.OpacityNormal(normal, Halves(Path.Combine(root, "opaque_d.png")), cache, 1f, out error) == null && error.Length == 0,
            "a fully opaque diffuse leaves the normal as it is");
        Check(DyeableBuild.OpacityNormal(normal, Path.Combine(root, "missing_d.png"), cache, 1f, out error) == null && error.Length > 0,
            "a missing diffuse fails the normal");
    }

    private static void AHitKeepsItsAnalysis(string root)
    {
        var budget = DyeableBuild.Budget;
        try
        {
            DyeableBuild.Clear();
            var pathA = Halves(Path.Combine(root, "lru_a_d.png"));
            var pathB = Halves(Path.Combine(root, "lru_b_d.png"));
            var pathC = Halves(Path.Combine(root, "lru_c_d.png"));
            var a = DyeableBuild.Analyze(Source(pathA), out _);
            Require(a != null, "the first diffuse is analysed");
            if (a == null)
                return;
            var shadeless = Source(pathA) with { KeepShading = false };
            Check(ReferenceEquals(DyeableBuild.Analyze(shadeless, out _), a) && shadeless.Key() != Source(pathA).Key(),
                "Keep shading on and off share one analysis, but not one key");
            Check(Source(pathA).AnalysisKey().StartsWith(DyeableBuild.AnalysisVersion + "|", StringComparison.Ordinal)
                    && DyeableBuild.StampedKey(Source(pathA)).StartsWith(DyeableBuild.AnalysisVersion + "|", StringComparison.Ordinal),
                "the analysis key, and the key the index, mask and table are made under, carry the analysis version");

            DyeableBuild.Budget = 2 * DyeableBuild.SizeOf(a) + DyeableBuild.SizeOf(a) / 2;
            var b = DyeableBuild.Analyze(Source(pathB), out _);
            Check(ReferenceEquals(DyeableBuild.Analyze(Source(pathA), out _), a), "a hit returns the kept analysis");
            DyeableBuild.Analyze(Source(pathC), out _);
            Check(ReferenceEquals(DyeableBuild.Analyze(Source(pathA), out _), a), "a hit moves its analysis to the newest end");
            Check(b != null && !ReferenceEquals(DyeableBuild.Analyze(Source(pathB), out _), b), "over the budget, the least recently used goes");

            DyeableBuild.Budget = 1;
            var only = DyeableBuild.Analyze(Source(pathC), out _);
            Check(only != null && ReferenceEquals(DyeableBuild.Analyze(Source(pathC), out _), only), "the analysis just made is kept, even over the budget");

            DyeableBuild.Clear();
            Check(!ReferenceEquals(DyeableBuild.Analyze(Source(pathC), out _), only), "Clear forgets every analysis");
        }
        finally
        {
            DyeableBuild.Budget = budget;
            DyeableBuild.Clear();
        }
    }

    private static void AClearDiffuseIsOnePart(string root)
    {
        var path = Path.Combine(root, "clear_d.png");
        using (var image = new Image<Rgba32>(Size, Size, new Rgba32(128, 128, 128, 0)))
            image.SaveAsPng(path);
        var clear = DyeableBuild.Analyze(Source(path), out var error);
        Check(clear != null && clear.Analysis.Parts.Count == 1 && clear.Analysis.WholeTexture && DyeableBuild.HasCutout(clear),
            $"a fully transparent diffuse without a model is one part of the whole texture ({error})");
    }

    private static void RewrittenDiffuseMissesTheCache(string root)
    {
        var path = Halves(Path.Combine(root, "rewritten_d.png"));
        var first = DyeableBuild.Analyze(Source(path), out _);
        Check(first != null && ReferenceEquals(DyeableBuild.Analyze(Source(path), out _), first), "the same diffuse is analysed once");
        var written = File.GetLastWriteTimeUtc(path);
        Halves(path, lightOnLeft: false);
        File.SetLastWriteTimeUtc(path, written.AddMinutes(1));
        var second = DyeableBuild.Analyze(Source(path), out _);
        static float Lightness(DyeableResult r) => r.Analysis.Parts[r.Analysis.PairOfTexel[10 * Size + 8]].MeanSrgb.X;
        Check(second != null && !ReferenceEquals(second, first), "a diffuse written again is analysed again");
        Check(first != null && second != null && Lightness(first) > 0.6f && Lightness(second) < 0.3f, "the new analysis has the halves swapped");
    }

    private static MaterialPreset Preset(string name) => MaterialPresets.All.Single(p => p.Name == name);

    /// <summary> A "Gear with Diffuse" material with a diffuse file and its Index slot removed. </summary>
    private static (MaterialSetup Mat, TextureSlot Diffuse) GearWithoutIndex()
    {
        var mat = MaterialSetup.FromPreset(Preset("Gear with Diffuse"), "mt_c0101e0001_top_a");
        mat.Textures.RemoveAll(t => t.Type == TextureType.Index);
        var diffuse = mat.Textures.Single(t => t.Type == TextureType.Diffuse);
        diffuse.SourcePath = "top_d.png";
        return (mat, diffuse);
    }

    private static void EnableAddsAPlaceholderIndex()
    {
        var (mat, diffuse) = GearWithoutIndex();
        DyeableSetup.Enable(mat, diffuse);
        var index = mat.Textures.Where(t => t.Type == TextureType.Index).ToList();
        Check(index.Count == 1 && index[0].UseWhiteDummy, "Make dyeable adds one Index slot on its placeholder");
        Check(index.Count == 1 && index[0].Postfix == MaterialNaming.DefaultPostfix(TextureType.Index), "the added Index slot has the default postfix");
        Check(ReferenceEquals(DyeableSetup.DiffuseOf(mat), diffuse), "the dyeable diffuse is the material's diffuse slot");
    }

    private static void OnlyCharacterIsOffered()
    {
        var hair = MaterialSetup.FromPreset(Preset("Hair"), "mt_c0101h0001_hir_a");
        hair.Textures.Add(new TextureSlot { Type = TextureType.Diffuse });
        Check(DyeableSetup.OfferOf(hair, hair.Textures.Last(), builds: true) == DyeableOffer.Hidden, "a hair material is not offered Make dyeable");

        var fromMod = GearWithoutIndex();
        fromMod.Mat.FromMod = "chara/equipment/e0001/material/v0001/mt_c0101e0001_top_a.mtrl";
        Check(DyeableSetup.OfferOf(fromMod.Mat, fromMod.Diffuse, builds: true) == DyeableOffer.Hidden, "a material read from a mod is not offered Make dyeable");

        var legacy = GearWithoutIndex();
        DyeableSetup.Enable(legacy.Mat, legacy.Diffuse);
        legacy.Mat.ShaderType = ShaderType.CharacterLegacy;
        Check(DyeableSetup.DiffuseOf(legacy.Mat) == null, "a dyeable diffuse on the legacy shader is not used");
    }

    /// <summary>
    /// The slot editor shows Dyeable only where the writers build it: never for Edit mode's own materials, on a diffuse of
    /// variants too, and kept on a slot that is dyeable.
    /// </summary>
    private static void DyeableShowsWhereItIsBuilt()
    {
        var (mat, diffuse) = GearWithoutIndex();
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: true) == DyeableOffer.Offered, "a builder gear diffuse offers Dyeable");
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: false) == DyeableOffer.Hidden, "a material made in Edit mode does not");
        diffuse.UseVariants = true;
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: true) == DyeableOffer.Offered, "a diffuse of variants offers it too");
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: false) == DyeableOffer.Hidden, "but not in Edit mode");
        diffuse.UseVariants = false;
        Check(DyeableSetup.OfferOf(mat, mat.Textures.Single(t => t.Type == TextureType.Normal), builds: true) == DyeableOffer.Hidden,
            "a normal slot does not show it");
        Check(DyeableSetup.OfferOf(null, diffuse, builds: true) == DyeableOffer.Hidden, "nor a slot without a material");

        DyeableSetup.Enable(mat, diffuse);
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: false) == DyeableOffer.Hidden, "a dyeable slot does not show it in Edit mode");
        DyeableSetup.FollowShader(mat);
        Check(diffuse.UseDyeable, "a material kept on character.shpk stays dyeable");
        mat.ShaderType = ShaderType.Skin;
        DyeableSetup.FollowShader(mat);
        Check(!diffuse.UseDyeable && DyeableSetup.DiffuseOf(mat) == null, "a switch to a shader without a colour table sets the diffuse back to File");
        Check(DyeableSetup.OfferOf(mat, diffuse, builds: true) == DyeableOffer.Hidden, "and Dyeable is no longer shown on it");
    }

    /// <summary>The Index slot a dyeable diffuse makes, removed, given another role or a source of its own, ends Make dyeable.</summary>
    private static void TakingTheIndexEndsDyeable()
    {
        var (mat, diffuse) = GearWithoutIndex();
        DyeableSetup.Enable(mat, diffuse);
        var index = mat.Textures.Single(t => t.Type == TextureType.Index);
        DyeableSetup.ReleaseIndex(mat, mat.Textures.Single(t => t.Type == TextureType.Mask));
        Check(DyeableSetup.DiffuseOf(mat) == diffuse, "another slot taken leaves the material dyeable");
        DyeableSetup.ReleaseIndex(mat, index);
        Check(!diffuse.UseDyeable && DyeableSetup.DiffuseOf(mat) == null, "the made index taken ends Make dyeable, so the diffuse is written again");
        DyeableSetup.ReleaseIndex(mat, index);
        Check(!diffuse.UseDyeable, "an index not made from the diffuse changes nothing");
    }

    private static void CloneKeepsTheFields()
    {
        var slot = new TextureSlot { UseDyeable = true, DyeableGrouping = 0.5f, DyeableKeepShading = false };
        var copy = slot.Clone();
        Check(copy.UseDyeable && copy.DyeableGrouping == 0.5f && !copy.DyeableKeepShading, "a copied slot keeps its Make dyeable settings");
    }

    private static void MaskAndIndexFollowTheDiffuse()
    {
        var (mat, diffuse) = GearWithoutIndex();
        DyeableSetup.Enable(mat, diffuse);
        var mask  = mat.Textures.Single(t => t.Type == TextureType.Mask);
        var index = mat.Textures.Single(t => t.Type == TextureType.Index);
        Check(DyeableSetup.MakesIndex(mat, index) && DyeableSetup.ShadesMask(mat, mask), "a dyeable diffuse makes the index and shades the mask");
        Check(!DyeableSetup.MakesIndex(mat, mask) && !DyeableSetup.ShadesMask(mat, index), "only the Index slot is made and only the Mask slot shaded");
        diffuse.DyeableKeepShading = false;
        Check(DyeableSetup.MakesIndex(mat, index) && !DyeableSetup.ShadesMask(mat, mask), "Keep shading off leaves the mask alone");
        diffuse.DyeableKeepShading = true;
        DyeableSetup.Disable(diffuse);
        Check(!DyeableSetup.MakesIndex(mat, index) && !DyeableSetup.ShadesMask(mat, mask), "turning Make dyeable off frees the index and mask");
    }

    private static void PresetSwitchEndsDyeable()
    {
        var gear = GearWithoutIndex();
        DyeableSetup.Enable(gear.Mat, gear.Diffuse);
        PortSession.ApplyPresetTo(gear.Mat, Preset("Gear"));
        Check(DyeableSetup.DiffuseOf(gear.Mat) == null, "switching to a preset without a diffuse ends Make dyeable");
        Check(gear.Mat.Textures.Single(t => t.Type == TextureType.Index).UseWhiteDummy, "the Index slot stays on its placeholder");

        var legacy = GearWithoutIndex();
        DyeableSetup.Enable(legacy.Mat, legacy.Diffuse);
        PortSession.ApplyPresetTo(legacy.Mat, Preset("Gear Legacy (Diffuse + Mask)"));
        Check(!legacy.Mat.Textures.Single(t => t.Type == TextureType.Diffuse).UseDyeable, "switching to the legacy shader turns Make dyeable off");

        var switched = GearWithoutIndex().Mat;
        var mask = switched.Textures.Single(t => t.Type == TextureType.Mask);
        mask.Compression = TextureCompression.Bc3;
        PortSession.ApplyPresetTo(switched, Preset("Gear"));
        Check(switched.Textures.Single(t => t.Type == TextureType.Index).CompressionMode == TextureCompression.Auto, "a slot a preset adds starts on Auto");
        Check(switched.Textures.Contains(mask) && mask.Compression == TextureCompression.Bc3, "a slot the preset keeps retains its format");
    }

    /// <summary> The material name of each LOD-0 mesh of the fixtures, as the build reads it. </summary>
    private static readonly string[] Referenced = ["/a.mtrl", "/b.mtrl"];

    /// <summary> A mesh on material <paramref name="material"/> with its own UVs and two submeshes. </summary>
    private static ModelMeshPart Part(int mesh, int material) => new(mesh, material, [new Vector3(), new Vector3(), new Vector3()], [],
        [new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1)],
        [new ModelSubmesh(0, [0, 1, 2], 0), new ModelSubmesh(1, [2, 1, 0], 0)]);

    /// <summary> Two meshes on "/a.mtrl" and "/b.mtrl". </summary>
    private static ModelMesh TwoMeshes() => new([Part(0, 0), Part(1, 1)], Referenced, []);

    private static void AutoLinksPickByName()
    {
        var model = TwoMeshes();
        var reference = new DyeableModelRef("top.mdl", [], ["a", "b"]);
        var first  = DyeableDomain.Meshes(model, Referenced, reference, 0);
        var second = DyeableDomain.Meshes(model, Referenced, reference, 1);
        Check(first.Count == 1 && ReferenceEquals(first[0].Uvs, model.Meshes[0].Uvs), "an automatic link puts mesh 0 on material 0 by name");
        Check(second.Count == 1 && ReferenceEquals(second[0].Uvs, model.Meshes[1].Uvs), "an automatic link puts mesh 1 on material 1 by name");
        Check(first.Count == 1 && first[0].Indices.Length == 6, "a mesh's submeshes are joined");
    }

    private static void HandLinksWin()
    {
        var model = TwoMeshes();
        var reference = new DyeableModelRef("top.mdl", [1, 1], ["a", "b"]);
        Check(DyeableDomain.Meshes(model, Referenced, reference, 1).Count == 2, "both meshes linked by hand to material 1 are its meshes");
        Check(DyeableDomain.Meshes(model, Referenced, reference, 0).Count == 0, "a material no mesh is linked to has no meshes");
    }

    /// <summary> LOD 0 starts at mesh 2 and its first mesh is empty, so the reader keeps only mesh 3: LOD 0's second mesh. </summary>
    private static void AnEmptyMeshKeepsItsSlot()
    {
        var model = new ModelMesh([Part(3, 1)], Referenced, []) { Lod0MeshIndex = 2 };
        var byHand = new DyeableModelRef("top.mdl", [0, 1], ["a", "b"]);
        Check(DyeableDomain.Meshes(model, Referenced, byHand, 0).Count == 0
              && DyeableDomain.Meshes(model, Referenced, byHand, 1).Count == 1,
            "a mesh after an empty one takes its own slot's hand link");
        var byPosition = new DyeableModelRef("top.mdl", [], ["x", "y"]);
        Check(DyeableDomain.Meshes(model, Referenced, byPosition, 1).Count == 1
              && DyeableDomain.Meshes(model, Referenced, byPosition, 0).Count == 0,
            "an automatic link counts the empty mesh's material in its position");
    }

    private static void ModelsOfFollowTheBuild()
    {
        var male = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, male, 205));
        item.Materials.Add(MaterialSetup.FromPreset(Preset("Hair"), "mt_c0101h0205_hir_a"));
        item.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, UseDummy = true, SourcePath = "dummy_hair.mdl" });
        item.Models.Add(new RaceModelEntry
        {
            Race                 = PlayerRace.Elezen,
            UseVariants          = true,
            SourcePath           = "unused_hair.mdl",
            VariantPaths         = ["", "hair_b.mdl"],
            VariantMaterialLinks = [[], [0]],
        });
        var mapped = new RaceGender(PlayerRace.Miqote, PlayerGender.Male);
        var models = DyeableDomain.ModelsOf(item, _ => mapped);
        Check(models.Count == 1, "a dummy model has no file to read");
        Check(models.Count == 1 && models[0].Path == "hair_b.mdl" && models[0].Links.SequenceEqual([0]),
            "a model of variants reads its first set file with that file's links");
        var expected = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, mapped);
        Check(models.Count == 1 && models[0].Written.SequenceEqual(expected)
              && !expected.SequenceEqual(ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, new RaceGender(PlayerRace.Elezen, PlayerGender.Male))),
            "written names follow the material race the build uses");
    }

    private static void NoModelReadsTheWholeTexture()
    {
        Check(DyeableDomain.Build([], 0, 4, 4) == null, "no model leaves the domain to the diffuse");
        Check(DyeableDomain.Build([new DyeableModelRef("missing_top.mdl", [], ["a"])], 0, 4, 4) == null,
            "a model file that cannot be read leaves the domain to the diffuse");
    }
}
