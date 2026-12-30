using System.Numerics;
using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

internal static partial class DyeableScenarios
{
    public static void Run()
    {
        Check(Near(DyeableColour.SrgbToLab(Vector3.One), new Vector3(100, 0, 0), 0.01f), "white in Lab");
        Check(Near(DyeableColour.SrgbToLab(Vector3.Zero), Vector3.Zero, 0.01f), "black in Lab");
        Check(Near(DyeableColour.LabToSrgb(DyeableColour.SrgbToLab(new(0.2f, 0.5f, 0.8f))), new(0.2f, 0.5f, 0.8f), 0.001f), "Lab round trip");
        Check(Math.Abs(DyeableColour.LinearLuminance(Vector3.One) - 1f) < 0.001f, "white luminance is 1");
        Check(Near(DyeableColour.SrgbToRow(new Vector3(128 / 255f, 200 / 255f, 2f)), new(0.25196f, 0.61515f, 1f), 0.0001f), "row value is the colour squared");

        // a texel at half its part's bright gray needs mask 0.5, since the game squares the mask
        var halfGray = new DecodedTexture([200, 200, 200, 255, 100, 100, 100, 255], 2, 1, 2, 1, 0, 1);
        var grayPart = new DyeablePart(0, new Vector3(150 / 255f), new Vector3(200 / 255f), 1f, null, 0);
        var grayFactor = DyeableTextures.ShadingFactor(halfGray, new DyeableAnalysis(2, 1, [0, 0], [grayPart], false, true));
        Check(Math.Abs(grayFactor[0] - 1f) < 0.001f && Math.Abs(grayFactor[1] - 0.5f) < 0.001f, "mask factor is the square root of the light ratio");
        // a pure red texel (BGRA) under a white part: a red and blue swap would read it as blue
        var redTexel = new DecodedTexture([0, 0, 255, 255, 255, 255, 255, 255], 2, 1, 2, 1, 0, 1);
        var whitePart = new DyeablePart(0, Vector3.One, Vector3.One, 1f, null, 0);
        var redFactor = DyeableTextures.ShadingFactor(redTexel, new DyeableAnalysis(2, 1, [0, 0], [whitePart], false, true));
        Check(Math.Abs(redFactor[0] - MathF.Sqrt(DyeableColour.LinearLuminance(new Vector3(1, 0, 0)))) < 0.001f && Math.Abs(redFactor[1] - 1f) < 0.001f,
            "mask factor reads the texel's channels in order");

        // one triangle covering the left half of an 8x8 texture
        var tri = (new[] { new Vector2(0, 0), new Vector2(0.5f, 0), new Vector2(0, 1) }, new[] { 0, 1, 2 });
        var dom = UvDomain.Build([tri], 8, 8);
        Check(dom[0] == 0 && dom[7] == -1, "a triangle covers its texels and nothing else");
        // the same triangle shifted by +1 in U lands on the same texels (wrap)
        var shifted = (tri.Item1.Select(uv => uv + new Vector2(1, 0)).ToArray(), tri.Item2);
        Check(UvDomain.Build([shifted], 8, 8).SequenceEqual(dom), "UVs outside 0 to 1 wrap");
        // two triangles far apart are two islands, two overlapping ones are one
        Check(dom.Where(i => i >= 0).Distinct().Count() == 1, "one triangle is one island");
        Check(UvDomain.Build([tri, (tri.Item1.Select(uv => uv * 0.25f + new Vector2(0.7f, 0.7f)).ToArray(), tri.Item2)], 16, 16).Where(i => i >= 0).Distinct().Count() == 2, "separate triangles are separate islands");
        Check(UvDomain.Build([tri, tri], 8, 8).Where(i => i >= 0).Distinct().Count() == 1, "stacked triangles share one island");
        Check(UvDomain.FromAlpha([0, 0, 0, 255, 0, 0, 0, 0], 2, 1).SequenceEqual([0, -1]), "alpha domain");

        // an island across the texture edge is one island, however its UVs are shifted
        var edge = (new[] { new Vector2(0.9f, 0.1f), new Vector2(1.1f, 0.1f), new Vector2(0.9f, 0.4f) }, new[] { 0, 1, 2 });
        var edgeDom = UvDomain.Build([edge], 16, 16);
        Check(edgeDom[2 * 16 + 14] >= 0 && edgeDom[2 * 16 + 15] >= 0 && edgeDom[2 * 16] >= 0, "the edge triangle covers texels on both edges");
        Check(edgeDom.Where(i => i >= 0).Distinct().Count() == 1, "an island across the texture edge is one island");
        var edgeBack = (edge.Item1.Select(uv => uv - new Vector2(1, 0)).ToArray(), edge.Item2);
        Check(UvDomain.Build([edgeBack], 16, 16).SequenceEqual(edgeDom), "a negative UV shift covers the same texels");

        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1) };
        ModelMeshPart Part(int material) => new(0, material, [new Vector3(), new Vector3(), new Vector3()], [], uvs,
            [new ModelSubmesh(0, [0, 1, 2], 0), new ModelSubmesh(1, [2, 1, 0], 0)]);
        var model = new ModelMesh([Part(0), Part(1)], ["/mt_c0101e0001_top_a.mtrl", "/mt_c0101e0001_top_b.mtrl"], []);
        var found = UvDomain.MeshesFor(model, "mt_c0101e0001_top_b.mtrl");
        Check(found.Count == 1 && found[0].Indices.Length == 6, "MeshesFor finds the part on the material and joins its submeshes");
        Check(UvDomain.MeshesFor(model, "mt_c0101e0001_top_c.mtrl").Count == 0, "MeshesFor finds nothing for another material");

        GroupingScenarios();
        ShadingScenarios();
        PartScenarios();
    }

    private static void ShadingScenarios()
    {
        const int w = 192, h = 128;
        var panel = new int[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var inset = 6 + Math.Abs(y - 64) * 0.45;
                panel[y * w + x] = y is <= 4 or >= 123 || x < inset || x >= w - inset ? -1 : 0;
            }
        static float Fold(int x, int y) => 0.52f + 0.44f * MathF.Cos((x + 8 * MathF.Sin(0.1f * y)) * MathF.PI / 38f);
        var fabric = Texture((x, y) => panel[y * w + x] < 0 ? Vector3.UnitX
            : new Vector3(0.41f, 0.65f, 0.94f) * (Fold(x, y) + 0.04f * MathF.Cos((x + y) * 1.5f)), w, h);
        var loose = DyeableParts.Tolerance(0);
        var normal = DyeableParts.Tolerance(DyeableParts.DefaultSlider);
        foreach (var tolerance in new[] { loose, normal })
        {
            var cloth = DyeableParts.Find(fabric, panel, tolerance);
            Check(cloth.Parts.Count == 1 && !cloth.Parts[0].Flat, "woven folds across a shaped UV panel share one shaded row pair");
            var shade = DyeableTextures.ShadingFactor(fabric, cloth);
            Check(shade[64 * w + 37] < 0.2f && shade[64 * w + 75] > 0.9f, "the mask carries both the deep fold and its highlight");
        }
        var coloured = DyeableParts.Find(Texture((x, y) => Vector3.Lerp(new Vector3(1f, 0.3f, 0.45f),
            new Vector3(0.1f, 0.6f, 1f), x / (float)w) * Fold(x, y), w, h), panel, loose);
        Check(coloured.PairOfTexel[64 * w + 30] != coloured.PairOfTexel[64 * w + 150], "a shared shadow cannot turn the shift from red to blue into shading");

        // The dark island looks like the deepest part of the fold. It must not acquire the folded panel's row.
        var islands = panel.Select((d, i) => d < 0 ? -1 : i % w < 94 ? 0 : i % w > 97 ? 1 : -1).ToArray();
        var adjacent = DyeableParts.Find(Texture((x, y) => new Vector3(x < 96 ? Fold(x, y) : 0.08f), w, h), islands, loose);
        Check(adjacent.Parts.Count == 2 && Enumerable.Range(0, islands.Length).All(i => islands[i] < 0
            || adjacent.PairOfTexel[i] == adjacent.PairOfTexel[64 * w + (islands[i] == 0 ? 44 : 144)]), "a separate dark UV island stays independent of the shadows");

        // An edge down the middle of a two-texel antialiased rim sees the same gray on both sides.
        var print = DyeableParts.Find(Texture((x, y) => new Vector3(x is >= 50 and < 120 && y is > 25 and < 100 ? 0.83f
            : x is >= 48 and < 122 && y is > 23 and < 102 ? 0.49f : 0.16f), w, h), panel, loose);
        Check(print.Parts.Count == 2 && print.PairOfTexel[64 * w + 80] != print.PairOfTexel[64 * w + 30], "a softened print edge still separates the print");
        var fade = Texture((x, y) => new Vector3(x is >= 50 and < 120 && y is > 25 and < 100 ? 0.83f
            : x is >= 38 and < 50 && y is > 45 and < 75 ? 0.16f + 0.67f * (x - 38) / 12f : 0.16f), w, h);
        var outlined = DyeableParts.Find(fade, panel, loose);
        Check(outlined.Parts.Count == 2 && outlined.PairOfTexel[64 * w + 80] != outlined.PairOfTexel[64 * w + 30],
            "a short fade along one side cannot bypass the rest of the sharp outline");
        var stripe = Texture((x, _) => (x > 95 ? new Vector3(196, 115, 180) : new Vector3(230, 176, 222)) / 255f, w, h);
        Check(DyeableParts.Find(stripe, panel, normal).Parts.Count == 2, "a hard two-tone cut on one island survives the cross-island shade rule");

        // Fine white ink on dark cloth. The colour changes along its textured edge are as large as those across
        // it, but a mask multiplied by the cloth's bright reference cannot reproduce the ink.
        var ink = Texture((x, y) =>
        {
            var edge = Math.Min(Math.Min(x - 70, 77 - x), Math.Min(y - 46, 79 - y));
            var grain = (13 * x + 7 * y) % 29;
            var value = edge >= 0 ? 255 - 80 * grain / 29 : edge >= -2 ? 15 + 80 * (28 - grain) / 29 : 15;
            return new Vector3(value / 255f);
        }, 160, 128);
        var printed = DyeableParts.Find(ink, null, loose);
        var inkPair = printed.PairOfTexel[60 * 160 + 73];
        Check(printed.Parts.Count == 2 && inkPair != printed.PairOfTexel[60 * 160 + 60] && printed.Parts[inkPair].BrightSrgb.X > 0.9f,
            "a fine light print too bright for the cloth's mask keeps its ink");

        // A stray UV texel only gets its own pair when explicitly masked.
        var stray = new int[32 * 32];
        stray[0] = 1;
        var fleck = Texture((x, y) => x + y == 0 ? Vector3.One : Vector3.Zero, 32);
        Check(DyeableParts.Find(fleck, stray, loose).Parts.Count == 1, "an isolated UV speck takes an existing row");
        var mask = new DyeablePartMask("dot", stray.Select(id => id == 1).ToArray(), DyeablePick.Dye2);
        Check(DyeableParts.Find(fleck, stray, loose, [mask]).Parts.Count == 2, "a small deliberate mask still gets its own pair");

        // Only the light level of the 95th-percentile texel (one orange stitch) should influence the blue row.
        var swatch = Texture((x, y) => y < 9 || x < 4 ? new Vector3(0.3f, 0.5f, 0.75f) : x == 4 ? new Vector3(1f, 0.5f, 0f) : Vector3.One, 10);
        var all = new DyeablePartMask("fabric", Enumerable.Repeat(true, 100).ToArray(), DyeablePick.Auto);
        var row = DyeableParts.Find(swatch, null, normal, [all]).Parts.Single().BrightSrgb;
        Check(row.Z > row.Y && row.Y > row.X, "a highlight cannot set the hue of a whole panel");
    }

    private static void PartScenarios()
    {
        // a "top": fabric island (shaded white with three black strokes) and a black rim island, unused texels around them
        const int size = 256;
        var domain = new int[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                domain[y * size + x] = y is < 8 or > 247 ? -1 : x is >= 8 and <= 167 ? 0 : x is >= 184 and <= 247 ? 1 : -1;
        static bool Letter(int x, int y) => y is >= 40 and <= 200 && x is >= 40 and <= 42 or >= 80 and <= 82 or >= 120 and <= 122;
        var top = Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (size - 1)), size);
        var result = DyeableParts.Find(top, domain, DyeableParts.Tolerance(DyeableParts.DefaultSlider));
        var parts = result.Parts;
        Check(parts.Count == 3, "three parts");
        Check(parts.Count == 3 && parts.Select(p => p.Pair).SequenceEqual([0, 1, 2]) && parts[0].MeanSrgb.X > 0.7f
            && result.PairOfTexel[100 * size + 60] == 0 && result.PairOfTexel[100 * size + 200] == 1 && result.PairOfTexel[100 * size + 81] == 2,
            "largest part first");
        Check(parts.Count == 3 && parts[2].InsidePair == 0 && parts[1].InsidePair == null, "letters are inside the fabric");
        Check(parts.Select(p => p.DyeChannel).SequenceEqual([0, 1, -1]), "dye channels");
        Check(result.PairOfTexel.Length == size * size && result.PairOfTexel.All(p => p is >= 0 and <= 2) && result.PairOfTexel[128 * size + 182] == 1,
            "every texel has a pair");
        TextureScenarios(top, result, size);
        ConversionScenarios(result, size);

        // an O: a 3-texel black ring around a 21x21 white hole, inside the fabric
        static bool O(int x, int y) => x is >= 135 and <= 161 && y is >= 210 and <= 236 && !(x is >= 138 and <= 158 && y is >= 213 and <= 233);
        var withO = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || O(x, y) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (size - 1)), size),
            domain, DyeableParts.Tolerance(DyeableParts.DefaultSlider));
        Check(withO.Parts.Count == 3 && withO.Parts[2].InsidePair == 0 && withO.PairOfTexel[223 * size + 148] == 0 && withO.PairOfTexel[211 * size + 148] == 2,
            "letter holes join the fabric");

        var tolerance = DyeableParts.Tolerance(DyeableParts.DefaultSlider);

        // one pink fabric whose two islands are baked lighter and darker (delta E 24, mostly lightness)
        var twoShades = Texture((x, _) => x >= 184 ? new Vector3(196, 115, 180) / 255f : new Vector3(230, 176, 222) / 255f, size);
        Check(DyeableParts.Find(twoShades, domain, tolerance).Parts.Count == 1, "a lighter and a darker island of one colour are one part");
        Check(DyeableParts.Find(twoShades, domain, DyeableParts.Tolerance(1f)).Parts.Count == 2, "strict still splits them");
        // a 41x41 print (about 4 % of the used texels) of the darker shade on the lighter fabric
        var darkPrint = DyeableParts.Find(Texture((x, y) => x >= 184 ? Vector3.Zero : x is >= 60 and <= 100 && y is >= 60 and <= 100
            ? new Vector3(196, 115, 180) / 255f : new Vector3(230, 176, 222) / 255f, size), domain, tolerance);
        Check(darkPrint.Parts.Count == 3 && darkPrint.PairOfTexel[80 * size + 80] != darkPrint.PairOfTexel[150 * size + 80],
            "a small darker print of the fabric's hue keeps its part");
        // four bands of one lightness and chroma, 35 degrees of hue apart, and a black rim: no chain of hue steps joins them
        static Vector3 Hue(float degrees) => DyeableColour.LabToSrgb(new Vector3(60, 40 * MathF.Cos(degrees * MathF.PI / 180), 40 * MathF.Sin(degrees * MathF.PI / 180)));
        var ramp = DyeableParts.Find(Texture((x, _) => x >= 184 ? Vector3.Zero : Hue(35 * Math.Min((x - 8) / 40, 3)), size), domain, tolerance);
        Check(ramp.Parts.Count == 5, "a hue ramp keeps its bands");
        var offWhite = DyeableParts.Find(Texture((x, _) => x >= 184 ? new Vector3(0.5f) : new Vector3(250, 245, 235) / 255f, size), domain, tolerance);
        Check(offWhite.Parts.Count == 2, "a tinted off-white and a gray stay apart");
        Vector3 Top(int x, int y) => new(1f - 0.25f * y / (size - 1));

        // a 44x44 O whose bottom side lies on the fabric island's edge
        static bool EdgeO(int x, int y) => x is >= 50 and <= 93 && y is >= 204 and <= 247 && !(x is >= 53 and <= 90 && y is >= 207 and <= 244);
        var edgeO = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || EdgeO(x, y) ? Vector3.Zero : Top(x, y), size), domain, tolerance);
        Check(edgeO.Parts.Count == 3 && edgeO.PairOfTexel[205 * size + 70] == 2 && edgeO.PairOfTexel[225 * size + 70] == 0,
            "an O on one island edge keeps its letter pair");

        // a glossy gray band, 2 texels wide, down the right side of the middle stroke: too thin to stay a region, it joins the
        // stroke (nearer in colour) rather than the fabric it borders as much
        var glossBand = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero
            : x is 83 or 84 && y is >= 40 and <= 200 ? new Vector3(0.33f) : Top(x, y), size), domain, tolerance);
        int Band(int x) => glossBand.PairOfTexel[100 * size + x];
        Check(Band(83) == Band(81) && Band(84) == Band(81) && Band(81) != Band(60), "a thin gloss band joins its stroke");
        // black under gray gloss: shaded from the gloss, the black would take no colour or dye; the part is flat instead
        var glossTexture = Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : x is 83 or 84 && y is >= 40 and <= 200 ? new Vector3(0.33f) : Top(x, y), size);
        var glossFactor = DyeableTextures.ShadingFactor(glossTexture, glossBand);
        Check(glossBand.Parts[Band(81)].Flat && glossBand.Parts[Band(81)].BrightSrgb.X < 0.1f && glossFactor[100 * size + 81] == 1f && glossFactor[100 * size + 83] == 1f,
            "a black part with gloss is flat: its black takes its row colour at full strength");
        Check(!glossBand.Parts[Band(60)].Flat && glossFactor[200 * size + 60] < glossFactor[20 * size + 60], "the shaded fabric keeps its shading");
        // a 10-texel stroke from an odd column on a texture wider than 1024 (found at half size): the border follows the texels
        var wide = DyeableParts.Find(Texture((x, y) => x is >= 101 and <= 110 && y is >= 8 and <= 55 ? Vector3.Zero : Vector3.One, 1040, 64), null, tolerance);
        Check(Enumerable.Range(98, 16).All(x => wide.PairOfTexel[30 * 1040 + x] == (x is >= 101 and <= 110 ? wide.PairOfTexel[30 * 1040 + 105] : wide.PairOfTexel[30 * 1040 + 50]))
            && wide.PairOfTexel[30 * 1040 + 105] != wide.PairOfTexel[30 * 1040 + 50], "part borders follow the full-size texels");

        // a red badge in the fabric with a black stroke of text in it
        static bool Badge(int x, int y) => x is >= 50 and <= 150 && y is >= 205 and <= 240;
        static bool BadgeText(int x, int y) => x is >= 70 and <= 130 && y is >= 221 and <= 223;
        var badge = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || BadgeText(x, y) ? Vector3.Zero : Badge(x, y) ? new Vector3(1, 0, 0) : Top(x, y), size),
            domain, tolerance);
        int badgePair = badge.PairOfTexel[210 * size + 60], textPair = badge.PairOfTexel[222 * size + 100];
        Check(badge.Parts.Count == 5 && textPair != badge.PairOfTexel[100 * size + 81] && textPair != badge.PairOfTexel[100 * size + 200]
            && badge.Parts[textPair].InsidePair == badgePair && badge.Parts[badgePair].InsidePair == badge.PairOfTexel[100 * size + 60],
            "badge text keeps its own part");
        (int X, int Y)[] badgeProbes = [(60, 210), (100, 222), (81, 100), (200, 100), (60, 100)];
        foreach (var gray in new[] { 0.3f, 0.45f })
        {
            var grayBadge = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || BadgeText(x, y) ? Vector3.Zero : Badge(x, y) ? new Vector3(gray) : Top(x, y), size),
                domain, tolerance);
            Check(grayBadge.Parts.Count == 5 && badgeProbes.Select(p => grayBadge.PairOfTexel[p.Y * size + p.X]).Distinct().Count() == 5,
                $"gray {gray} badge keeps its letters");
        }

        // a gray highlight stroke beside one letter (in the fabric, touching the letter) with a few black texels in it. The stroke joins the
        // letters (same surround); the black texels sit inside the stroke, so they join by containment
        static bool Highlight(int x, int y) => x is >= 43 and <= 49 && y is >= 60 and <= 100;
        static bool InHighlight(int x, int y) => x is >= 45 and <= 47 && y is >= 79 and <= 81;
        var gloss = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || InHighlight(x, y) ? Vector3.Zero : Highlight(x, y) ? new Vector3(0.3f) : Top(x, y), size),
            domain, tolerance);
        var letterPair = gloss.PairOfTexel[100 * size + 81];
        Check(gloss.Parts.Count == 3 && gloss.Parts[letterPair].InsidePair == 0 && gloss.PairOfTexel[70 * size + 44] == letterPair
            && gloss.PairOfTexel[80 * size + 46] == letterPair, "highlight in the letters joins them");

        // a small red logo (about 0.5 %) on the fabric, away from the letters
        static bool Logo(int x, int y) => x is >= 140 and <= 155 && y is >= 215 and <= 232;
        var logo = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : Logo(x, y) ? new Vector3(1, 0, 0) : Top(x, y), size), domain, tolerance);
        Check(logo.Parts.Count == 4 && logo.PairOfTexel[224 * size + 147] != logo.PairOfTexel[100 * size + 81], "small logo away from the letters stays apart");

        // a red and a blue square, 3 columns apart in the fabric
        var squares = DyeableParts.Find(Texture((x, y) => x >= 184 ? Vector3.Zero : y is >= 210 and <= 219 && x is >= 60 and <= 69 ? new Vector3(1, 0, 0)
            : y is >= 210 and <= 219 && x is >= 73 and <= 82 ? new Vector3(0, 0, 1) : Top(x, y), size), domain, tolerance);
        Check(squares.PairOfTexel[215 * size + 65] != squares.PairOfTexel[215 * size + 78], "two small squares of different hue stay apart");

        // a dark gray mark in the letters' box, 12 texels from the nearest stroke
        var mark = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : x is >= 55 and <= 64 && y is >= 100 and <= 109 ? new Vector3(0.3f) : Top(x, y), size),
            domain, tolerance);
        Check(mark.Parts.Count == 4 && mark.PairOfTexel[105 * size + 60] != mark.PairOfTexel[100 * size + 81],
            "a mark inside the letters' box but away from every stroke stays apart");

        // two-tone emblems with swapped colours on one island: a blue frame holds a red and a green dot, a green frame a blue and a yellow dot
        var oneIsland = new int[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                oneIsland[y * size + x] = x is >= 8 and <= 247 && y is >= 8 and <= 247 ? 0 : -1;
        Vector3 red = new(1, 0, 0), green = new(0, 1, 0), blue = new(0, 0, 1);
        DyeableAnalysis Emblems(bool edgeBand) => DyeableParts.Find(Texture((x, y) =>
        {
            if (edgeBand && x is >= 8 and <= 30 && y is >= 200 and <= 247)
                return new Vector3(1, 0.5f, 0);
            if (y is >= 50 and <= 73 && x is >= 40 and <= 85)
                return x is >= 42 and <= 61 && y is >= 52 and <= 71 ? red : x is >= 64 and <= 83 && y is >= 52 and <= 70 ? green : blue;
            if (y is >= 150 and <= 173 && x is >= 40 and <= 85)
                return x is >= 42 and <= 61 && y is >= 152 and <= 170 ? blue : x is >= 64 and <= 83 && y is >= 152 and <= 171 ? new Vector3(1, 1, 0) : green;
            return new Vector3(0.9f);
        }, size), oneIsland, tolerance);
        foreach (var edgeBand in new[] { false, true })
        {
            var emblems = Emblems(edgeBand);
            var fabricPair = emblems.PairOfTexel[120 * size + 120];
            Check(new[] { (50, 60), (70, 60), (50, 160), (70, 160) }.All(p => emblems.PairOfTexel[p.Item2 * size + p.Item1] != fabricPair),
                $"two-tone emblems keep their dots off the fabric (edge band {edgeBand})");
            if (edgeBand)
                continue;
            var again = Emblems(false);
            Check(again.Width == emblems.Width && again.Height == emblems.Height && again.Merged == emblems.Merged && again.WholeTexture == emblems.WholeTexture
                && again.PairOfTexel.Length == emblems.PairOfTexel.Length && Enumerable.Range(0, again.PairOfTexel.Length).All(i => again.PairOfTexel[i] == emblems.PairOfTexel[i])
                && again.Parts.Count == emblems.Parts.Count && again.Parts.Zip(emblems.Parts).All(p => p.First.Pair == p.Second.Pair && p.First.MeanSrgb == p.Second.MeanSrgb
                    && p.First.BrightSrgb == p.Second.BrightSrgb && p.First.Share == p.Second.Share && p.First.InsidePair == p.Second.InsidePair
                    && p.First.DyeChannel == p.Second.DyeChannel),
                "same input gives the same output");
        }

        // a blue patch holding a black mark and a dark gray mark beside it, a green ring round a yellow dot elsewhere, and far away a
        // dark gray ring (smaller than the gray mark) round a black dot: the dot sits in the ring, not in the patch, so it stays apart
        var patch = DyeableParts.Find(Texture((x, y) =>
        {
            if (x is >= 200 and <= 211 && y is >= 200 and <= 211)
                return x is >= 203 and <= 208 && y is >= 203 and <= 208 ? Vector3.Zero : new Vector3(0.3f);
            if (x is >= 30 and <= 43 && y is >= 20 and <= 33)
                return x is >= 32 and <= 41 && y is >= 22 and <= 31 ? new Vector3(1, 1, 0) : green;
            if (x is >= 100 and <= 159 && y is >= 100 and <= 139)
                return x is >= 110 and <= 121 && y is >= 110 and <= 122 ? Vector3.Zero : x is >= 124 and <= 135 && y is >= 110 and <= 121 ? new Vector3(0.3f) : blue;
            return new Vector3(0.9f);
        }, size), oneIsland, tolerance);
        var marksPair = patch.PairOfTexel[115 * size + 115];
        Check(patch.PairOfTexel[115 * size + 130] == marksPair && patch.Parts[marksPair].InsidePair == patch.PairOfTexel[105 * size + 105]
            && patch.PairOfTexel[26 * size + 36] != marksPair, "the merged marks sit inside their patch");
        Check(patch.PairOfTexel[205 * size + 205] != marksPair, "a far dot in a small ring of the gray mark's class stays apart");

        // the tie rule: two equal same-hue keys inside the fabric, so the lower key (index 1) is T and the other joins it
        var tieIndex = new Dictionary<(int Class, int Surround), int> { [(0, -1)] = 0, [(1, 0)] = 1, [(2, 0)] = 2 };
        var tieRegions = new[] { 0, 1, 2 };
        var tieReg = new int[size * size];
        var tieLab = new Vector3[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var i = y * size + x;
                (tieReg[i], tieLab[i]) = y is >= 10 and <= 19 && x is >= 10 and <= 19 ? (1, new Vector3(30, 0, 0))
                    : y is >= 10 and <= 19 && x is >= 22 and <= 31 ? (2, new Vector3(60, 0, 0)) : (0, new Vector3(90, 0, 0));
            }
        var tieKept = new bool[3];
        var tie = DyeableParts.JoinSmallInside(tieIndex, tieRegions, tieKept, tieReg, size, tieLab, [-1, 0, 0], tolerance);
        Check(tie.Count == 2 && tie.ContainsKey((1, 0)) && !tie.ContainsKey((2, 0)) && tieRegions[1] == tieRegions[2] && tieKept[1] && !tieKept[2],
            "equal same-hue inside keys join the lower key");

        // a black band along the fabric island's own left edge
        var band = DyeableParts.Find(Texture((x, y) => x >= 184 || Letter(x, y) || x is >= 8 and <= 10 && y is >= 50 and <= 150 ? Vector3.Zero : Top(x, y), size),
            domain, tolerance);
        Check(band.Parts.Count == 3 && band.PairOfTexel[100 * size + 9] == band.PairOfTexel[100 * size + 200], "edge band joins the rim");

        // 1101 px (worked at 550): a 2-texel white island at odd offsets on black opaque padding, beside a large fabric island
        const int big = 1101;
        var thinDomain = new int[big * big];
        for (var y = 0; y < big; y++)
            for (var x = 0; x < big; x++)
                thinDomain[y * big + x] = y is < 101 or > 1000 ? -1 : x is >= 101 and <= 600 ? 0 : x is 901 or 902 ? 1 : -1;
        var thin = DyeableParts.Find(Texture((x, y) => thinDomain[y * big + x] >= 0 ? new Vector3(1f - 0.25f * y / (big - 1)) : Vector3.Zero, big, big),
            thinDomain, tolerance);
        Check(thin.Parts.Count == 1 && thin.PairOfTexel[500 * big + 901] == 0 && thin.PairOfTexel[500 * big + 902] == 0, "thin island keeps its colour");

        var tiny = new[] { (4, 1), (1, 1) }.Select(s => DyeableParts.Find(Texture((_, _) => new Vector3(0.5f), s.Item1, s.Item2), null, tolerance)).ToArray();
        Check(tiny.All(t => t.Parts.Count == 1 && t.PairOfTexel.Length == t.Width * t.Height && t.PairOfTexel.All(p => p == 0)), "tiny texture does not crash");

        var flat = DyeableParts.Find(Texture((_, _) => new Vector3(0.5f), 64), null, 20);
        Check(flat.Parts.Count == 1 && flat.WholeTexture && !flat.Merged, "one flat colour");

        // 20 islands of 40x40 texels, each a different colour of the {0, 0.5, 1} grid (without the five that lie within delta E 20 of another)
        var grid = (from r in new[] { 0f, 0.5f, 1f } from g in new[] { 0f, 0.5f, 1f } from b in new[] { 0f, 0.5f, 1f } where !(r == 0.5f && (g == 1 || b == 1)) select new Vector3(r, g, b)).Take(20).ToArray();
        var islands = new int[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                islands[y * size + x] = x % 48 < 40 && y % 48 < 40 && x / 48 < 5 && y / 48 < 4 ? y / 48 * 5 + x / 48 : -1;
        var many = DyeableParts.Find(Texture((x, y) => islands[y * size + x] >= 0 ? grid[islands[y * size + x]] : Vector3.Zero, size), islands, 20);
        Check(many.Parts.Count == 16 && many.Merged, "cap at 16");
        CapAndAlphaScenarios(top, domain, size, tolerance);
        PopupScenarios(top, result, flat, many);

        Check(Math.Abs(DyeableParts.Tolerance(DyeableParts.DefaultSlider) - 20) < 0.01, "slider default");

        RunLocal();
    }

    /// <summary> Real-file checks that plug in from a gitignored <c>*.Local.cs</c> file. </summary>
    static partial void RunLocal();

    private static void CapAndAlphaScenarios(DecodedTexture top, int[] domain, int size, float tolerance)
    {
        static bool Letter(int x, int y) => y is >= 40 and <= 200 && x is >= 40 and <= 42 or >= 80 and <= 82 or >= 120 and <= 122;
        Vector3 Top(int x, int y) => new(1f - 0.25f * y / (size - 1));

        // the top plus 15 small islands in 15 other colours: 18 keys, so the cap merges. The letters (black inside white) and the rim
        // (black, no surround) have the same mean, but keys with another surround merge last
        const int capSize = 512;
        var colours = (from r in new[] { 0f, 0.5f, 1f } from g in new[] { 0f, 0.5f, 1f } from b in new[] { 0f, 0.5f, 1f }
                       where !(r == 0.5f && (g == 1 || b == 1)) && !(r == g && g == b) select new Vector3(r, g, b)).Take(15).ToArray();
        var capDomain = new int[capSize * capSize];
        for (var y = 0; y < capSize; y++)
            for (var x = 0; x < capSize; x++)
            {
                var d = y is < 8 or > 247 ? -1 : x is >= 8 and <= 167 ? 0 : x is >= 184 and <= 247 ? 1 : -1;
                if (x >= 270 && y < 500)
                {
                    int cx = (x - 270) / 48, cy = y / 48;
                    d = (x - 270) % 48 < 40 && y % 48 < 40 && cx < 5 && cy < 3 ? 2 + cy * 5 + cx : -1;
                }
                capDomain[y * capSize + x] = d;
            }
        var cap = DyeableParts.Find(Texture((x, y) =>
        {
            var d = capDomain[y * capSize + x];
            return d >= 2 ? colours[d - 2] : x is >= 184 and < 260 || Letter(x, y) ? Vector3.Zero : new Vector3(1f - 0.25f * y / (capSize - 1));
        }, capSize), capDomain, tolerance);
        Check(cap.Merged && cap.Parts.Count == 16 && cap.PairOfTexel[100 * capSize + 81] != cap.PairOfTexel[100 * capSize + 200],
            "the cap keeps the letters off the rim");

        // Ruling 45: 20 islands in 20 colours, the same black logo on 10 of them. The logos share one pair, the colours keep the rest
        var logoColours = (from r in new[] { 0f, 0.5f, 1f } from g in new[] { 0f, 0.5f, 1f } from b in new[] { 0f, 0.5f, 1f }
                           where !(r == g && g == b) select new Vector3(r, g, b)).Take(20).ToArray();
        var logoDomain = new int[capSize * capSize];
        for (var y = 0; y < capSize; y++)
            for (var x = 0; x < capSize; x++)
                logoDomain[y * capSize + x] = x / 96 < 5 && y / 96 < 4 && x % 96 < 80 && y % 96 < 80 ? y / 96 * 5 + x / 96 : -1;
        static bool CapLogo(int x, int y) => x % 96 is >= 34 and < 46 && y % 96 is >= 34 and < 46;
        var logos = DyeableParts.Find(Texture((x, y) =>
        {
            var d = logoDomain[y * capSize + x];
            return d < 0 ? Vector3.One : d < 10 && CapLogo(x, y) ? Vector3.Zero : logoColours[d];
        }, capSize), logoDomain, tolerance);
        var logoPairs = Enumerable.Range(0, 10).Select(d => logos.PairOfTexel[(d / 5 * 96 + 40) * capSize + d % 5 * 96 + 40]).Distinct().Count();
        var islandPairs = Enumerable.Range(0, 20).Select(d => logos.PairOfTexel[(d / 5 * 96 + 10) * capSize + d % 5 * 96 + 10]).Distinct().Count();
        Check(logos.Merged && logoPairs == 1 && islandPairs >= 14, $"the cap merges identical logos and keeps the colours apart ({logoPairs} logo pairs, {islandPairs} colour pairs)");

        // Ruling 36: no model and a fully transparent diffuse reads the whole texture; some opaque texels keep the alpha domain
        var clear = DyeableParts.Find(WithAlpha(Texture((_, _) => new Vector3(0.5f), 64), (_, _) => 0), null, tolerance);
        Check(clear.Parts.Count == 1 && clear.WholeTexture && clear.PairOfTexel.All(p => p == 0), "a fully transparent diffuse without a model is one part");
        var halfClear = DyeableParts.Find(WithAlpha(Texture((x, _) => x < 32 ? Vector3.One : Vector3.Zero, 64), (x, _) => x < 32 ? (byte)255 : (byte)0), null, tolerance);
        Check(halfClear.Parts.Count == 1 && halfClear.Parts[0].MeanSrgb.X > 0.9f, "without a model, only the opaque texels count");

        // a red logo with alpha 0 on the fabric: Compatibility draws it, so inside the mesh it is a colour like any other
        static bool Logo(int x, int y) => x is >= 60 and <= 100 && y is >= 210 and <= 240;
        var clearLogo = DyeableParts.Find(WithAlpha(Texture((x, y) => x >= 184 || Letter(x, y) ? Vector3.Zero : Logo(x, y) ? new Vector3(1, 0, 0) : Top(x, y), size),
            (x, y) => Logo(x, y) ? (byte)0 : (byte)255), domain, tolerance);
        Check(clearLogo.Parts.Count == 4 && clearLogo.PairOfTexel[225 * size + 80] != clearLogo.PairOfTexel[100 * size + 60], "an alpha 0 logo in the mesh keeps its part");

        // wide letters with a gray stroke inside the first one: the stroke's inside pair is the letters, not the rim
        static bool Wide(int x, int y) => y is >= 40 and <= 200 && x is >= 40 and <= 54 or >= 80 and <= 94 or >= 120 and <= 134;
        var stroke = DyeableParts.Find(Texture((x, y) => x >= 184 ? Vector3.Zero : x is >= 45 and <= 49 && y is >= 60 and <= 100 ? new Vector3(0.45f)
            : Wide(x, y) ? Vector3.Zero : Top(x, y), size), domain, tolerance);
        int strokePair = stroke.PairOfTexel[80 * size + 47], widePair = stroke.PairOfTexel[150 * size + 87];
        Check(strokePair != widePair && stroke.Parts[strokePair].InsidePair == widePair, "a stroke in a letter is inside the letters");

        // 1100 px (factor 2): a 1-texel white island at an even column on black padding, which no block centre reaches
        const int even = 1100;
        var evenDomain = new int[even * even];
        for (var y = 0; y < even; y++)
            for (var x = 0; x < even; x++)
                evenDomain[y * even + x] = y is < 100 or > 1000 ? -1 : x is >= 100 and <= 500 ? 0 : x is >= 600 and <= 700 ? 1 : x == 900 ? 2 : -1;
        var sliver = DyeableParts.Find(Texture((x, y) => evenDomain[y * even + x] is 0 or 2 ? Vector3.One : Vector3.Zero, even), evenDomain, tolerance);
        Check(sliver.PairOfTexel[500 * even + 900] == sliver.PairOfTexel[500 * even + 300] && sliver.PairOfTexel[500 * even + 900] != sliver.PairOfTexel[500 * even + 650],
            "a 1-texel island takes its own colour's part");

        var cancelled = false;
        try
        {
            DyeableParts.Find(top, domain, tolerance, new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Check(cancelled, "Find stops when cancelled");
    }

    private static DecodedTexture WithAlpha(DecodedTexture texture, Func<int, int, byte> alpha)
    {
        var bgra = (byte[])texture.Bgra.Clone();
        for (var y = 0; y < texture.Height; y++)
            for (var x = 0; x < texture.Width; x++)
                bgra[(y * texture.Width + x) * 4 + 3] = alpha(x, y);
        return texture with { Bgra = bgra };
    }

    private static void PopupScenarios(DecodedTexture diffuse, DyeableAnalysis analysis, DyeableAnalysis flat, DyeableAnalysis many)
    {
        var lines = DyeablePopupModel.Lines(analysis, keepShading: true);
        Check(lines[0].RowSrgb == analysis.Parts[0].BrightSrgb
            && DyeablePopupModel.Lines(analysis, keepShading: false)[0].RowSrgb == analysis.Parts[0].MeanSrgb, "part lines: row colour follows Keep shading");

        // characterlegacy without an Index slot: the normal map's alpha picks the old rows
        var normal = new DecodedTexture(Enumerable.Range(0, 8 * 8).SelectMany(t => new byte[] { 255, 128, 128, (byte)(t < 32 ? 0 : 136) }).ToArray(), 8, 8, 8, 8, 0, 1);
        var fromNormal = DyeablePopupModel.OldUsage(null, normal, ColorTableKind.Legacy);
        var direct = IndexUsageCalc.Compute(TextureDecoder.Decode(LegacyIndexTexture.FromNormal(normal), int.MaxValue), ColorTableKind.Legacy);
        Check(fromNormal != null && fromNormal.RowOfTexel.SequenceEqual(direct.RowOfTexel) && fromNormal.RowUsed.Any(u => u)
            && Kinds(DyeablePopupModel.Notes(true, fromNormal, true, analysis)).Contains(DyeableNoteKind.ReplacesRows), "old rows from the legacy normal map");
        var indexTex = TextureDecoder.Decode(DyeableTextures.IndexTexture(analysis), int.MaxValue);
        Check(DyeablePopupModel.OldUsage(indexTex, null, ColorTableKind.Dawntrail)!.RowOfTexel.SequenceEqual(IndexUsageCalc.Compute(indexTex, ColorTableKind.Dawntrail).RowOfTexel)
            && DyeablePopupModel.OldUsage(null, null, ColorTableKind.Legacy) == null && DyeablePopupModel.OldUsage(indexTex, normal, ColorTableKind.None) == null,
            "old rows from the index, none without a table");

        static DyeableNoteKind[] Kinds(IReadOnlyList<DyeableNote> notes) => notes.Select(n => n.Kind).ToArray();
        var used = new IndexUsage(new float[ColorTable.DtRowCount], Enumerable.Range(0, ColorTable.DtRowCount).Select(r => r == 3).ToArray(), 1, 1, [3]);
        var unused = new IndexUsage(new float[ColorTable.DtRowCount], new bool[ColorTable.DtRowCount], 1, 1, [0]);
        Check(Kinds(DyeablePopupModel.Notes(true, used, false, analysis)).SequenceEqual([DyeableNoteKind.ReplacesRows]), "note: rows replaced when the old index uses a row");
        Check(DyeablePopupModel.Notes(true, unused, false, analysis).Count == 0 && DyeablePopupModel.Notes(true, null, false, analysis).Count == 0
            && DyeablePopupModel.Notes(false, used, false, analysis).Count == 0, "note: no rows replaced without a table or a used row");
        Check(Kinds(DyeablePopupModel.Notes(false, null, true, null)).SequenceEqual([DyeableNoteKind.MovesShader]), "note: legacy shader");
        var flatNotes = DyeablePopupModel.Notes(false, null, false, flat);
        Check(Kinds(flatNotes).SequenceEqual([DyeableNoteKind.WholeTexture]), "note: whole texture");
        Check(Kinds(DyeablePopupModel.Notes(false, null, false, many)).SequenceEqual([DyeableNoteKind.Merged]), "note: merged");

        // Ruling 17: character.shpk writes a mask only with Keep shading; characterlegacy always writes one
        var factor = DyeableTextures.ShadingFactor(diffuse, analysis);
        int w = analysis.Width, h = analysis.Height;
        var oldMask = new DecodedTexture(Enumerable.Range(0, 32 * 32).SelectMany(_ => new byte[] { 200, 100, 50, 255 }).ToArray(), 32, 32, 32, 32, 0, 1);
        Check(DyeablePopupModel.NewMask(oldMask, false, LegacyMaskKind.Multi, false, factor, w, h) == null
            && DyeablePopupModel.NewMask(null, false, LegacyMaskKind.Multi, false, factor, w, h) == null, "no mask on character.shpk without Keep shading");
        Check(DyeablePopupModel.NewMask(oldMask, true, LegacyMaskKind.Multi, false, factor, w, h) is { } legacyMask
            && legacyMask.SequenceEqual(LegacyConversion.MaskTexture(LegacyMaskKind.Multi, oldMask)), "legacy without Keep shading: the converted mask");
        var shadedOld = TextureDecoder.Decode(DyeablePopupModel.NewMask(oldMask, false, LegacyMaskKind.Multi, true, factor, w, h)!, int.MaxValue);
        Check(shadedOld.Width == w && shadedOld.Height == h && shadedOld.Bgra[1] == 100 && shadedOld.Bgra[0] <= 200, "Keep shading enlarges a smaller old mask to the diffuse size");
        Check(Enumerable.Range(0, w * h).Any(i => shadedOld.Bgra[i * 4] == 200) && Enumerable.Range(0, w * h).Any(i => shadedOld.Bgra[i * 4] < 190),
            "a flat small mask carries the shading");
        Check(Enumerable.Range(0, w * h).All(i => shadedOld.Bgra[i * 4 + 2] == 50), "Keep shading leaves the mask's red");
        var bigMask = new DecodedTexture(Enumerable.Range(0, 2 * w * 2 * h).SelectMany(_ => new byte[] { 200, 100, 50, 255 }).ToArray(), 2 * w, 2 * h, 2 * w, 2 * h, 0, 1);
        Check(TextureDecoder.Decode(DyeablePopupModel.NewMask(bigMask, false, LegacyMaskKind.Multi, true, factor, w, h)!, int.MaxValue).Width == 2 * w,
            "a larger old mask keeps its size");
        var plain = TextureDecoder.Decode(DyeablePopupModel.NewMask(null, true, LegacyMaskKind.Multi, true, factor, w, h)!, int.MaxValue);
        Check(plain.Width == w && plain.Height == h && plain.Bgra[1] == 128 && plain.Bgra[3] == 255, "no mask: the plain mask at the diffuse size");
        var legacyShaded = TextureDecoder.Decode(DyeablePopupModel.NewMask(oldMask, true, LegacyMaskKind.Multi, true, factor, w, h)!, int.MaxValue);
        Check(legacyShaded.Width == w && legacyShaded.Bgra[1] == 128, "legacy with Keep shading: the converted mask, shaded");
    }

    private static void TextureScenarios(DecodedTexture diffuse, DyeableAnalysis analysis, int size)
    {
        var indexBytes = DyeableTextures.IndexTexture(analysis);
        var index = TextureDecoder.Decode(indexBytes, int.MaxValue);
        Check(index.Width == size && index.Height == size, "index size");
        (byte B, byte G, byte R, byte A) At(int x, int y) { var i = (y * index.Width + x) * 4; return (index.Bgra[i], index.Bgra[i + 1], index.Bgra[i + 2], index.Bgra[i + 3]); }
        Check(At(60, 100) == (0, 255, 0, 255) && At(81, 100) == (0, 255, 34, 255), "index encoding");

        static bool OnlyPairs(byte[] tex) => Enumerable.Range(0, (tex.Length - 80) / 4).All(i => tex[80 + i * 4 + 2] % 17 == 0);
        Check(index.Mips == TextureFiles.FullMipCount(size, size) && OnlyPairs(indexBytes) && !OnlyPairs(TextureFiles.BgraTexWithMips(index.Bgra, size, size)),
            "index has every mip level, none averaged");

        var factor = DyeableTextures.ShadingFactor(diffuse, analysis);
        var brightest = Enumerable.Range(0, size * size).Where(i => analysis.PairOfTexel[i] == 0)
            .MaxBy(i => DyeableColour.LinearLuminance(new Vector3(diffuse.Bgra[i * 4 + 2], diffuse.Bgra[i * 4 + 1], diffuse.Bgra[i * 4]) / 255f));
        Check(factor.Length == size * size && Math.Abs(factor[brightest] - 1f) < 0.01f && factor.All(f => f is >= 0f and <= 1f), "brightest texel keeps its mask");

        byte[] Flat(int s)
        {
            var px = new byte[s * s * 4];
            for (var i = 0; i < s * s; i++)
                (px[i * 4], px[i * 4 + 1], px[i * 4 + 2], px[i * 4 + 3]) = (200, 128, 200, 255);
            return px;
        }
        var maskTex = new DecodedTexture(Flat(64), 64, 64, 64, 64, 0, 1);
        var half = Enumerable.Repeat(0.5f, 256 * 256).ToArray();
        var shaded = TextureDecoder.Decode(DyeableTextures.ShadedMask(maskTex, half, 256, 256), int.MaxValue);
        Check(shaded.Width == 64 && shaded.Height == 64, "mask size kept");
        Check(shaded.Bgra[0] == 100 && shaded.Bgra[1] == 128 && shaded.Bgra[2] == 200 && shaded.Bgra[3] == 255
            && shaded.Bgra[(64 * 64 - 1) * 4] == 100, "mask multiply: blue only");
    }

    private static void ConversionScenarios(DyeableAnalysis analysis, int size)
    {
        const string diffusePath = "chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex";
        const string indexPath = "chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex";
        const string maskPath = "chara/equipment/e0001/texture/v01_c0101e0001_top_mask.tex";
        static string? SlotPath(MaterialDocument d, uint sampler) => d.Slots.FirstOrDefault(s => s.SamplerId == sampler)?.Path;

        var doc = MaterialEditorScenarios.PresetDocument(MaterialEditorScenarios.MaskPreset).WithKey(0xB616DC5A, 0x600EF9DF).WithAddedSlot(0x115306BE, diffusePath);
        var template = DyeableConversion.Template(doc.Table, DyeableConversion.DefaultTemplate);
        Check(template is >= 1100 and <= 1612, $"the default template is a Dawntrail id ({template})");
        var legacyIds = doc.Table!.Clone().WithDyeTable(true);
        for (var i = 0; i < legacyIds.Dye!.Length; i++)
            legacyIds.Dye[i] = i < 4 ? new DtDyeRow(0).WithFlags(0x1).WithTemplate(520) : new DtDyeRow(0);
        Check(DyeableConversion.Template(legacyIds, DyeableConversion.DefaultTemplate) == 1520, "an old legacy template id becomes its Dawntrail id");
        var table = DyeableConversion.Table(doc.Table, null, analysis, keepShading: true, template);
        var result = DyeableConversion.Apply(doc, table, indexPath, maskPath);
        Check(DyeableConversion.CanConvert(doc) && result.KeyValue(0xB616DC5A) == 0x5CC605B5 && result.Slots.All(s => s.SamplerId != 0x115306BE)
            && SlotPath(result, LegacyConversion.IndexSampler) == indexPath && SlotPath(result, LegacyConversion.MaskSampler) == maskPath, "converts");

        var parts = analysis.Parts;
        var dye = table.Dye;
        Check(parts.Count == 3 && dye != null && table.Rows[0].Diffuse == DyeableColour.SrgbToRow(parts[0].BrightSrgb) && table.Rows[1].Diffuse == table.Rows[0].Diffuse
            && table.Rows[4].Diffuse == DyeableColour.SrgbToRow(parts[2].BrightSrgb) && table.Rows[5].Diffuse == table.Rows[4].Diffuse
            && dye[0] == dye[1] && dye[0].Flags == 0x1 && dye[0].Channel == 0 && dye[0].Template == template
            && dye[2] == dye[3] && dye[2].Flags == 0x1 && dye[2].Channel == 1 && dye[2].Template == template
            && dye[4].Flags == 0 && dye[5].Flags == 0, "rows");
        var meanTable = DyeableConversion.Table(doc.Table, null, analysis, keepShading: false, template);
        Check(parts.Count == 3 && meanTable.Rows[0].Diffuse == DyeableColour.SrgbToRow(parts[0].MeanSrgb) && meanTable.Rows[4].Diffuse == DyeableColour.SrgbToRow(parts[2].MeanSrgb),
            "rows without Keep shading take the mean colour");

        // Ruling 39: a Multi Material material (or one without the key, so the default) with a leftover diffuse slot draws no diffuse
        var multi = MaterialEditorScenarios.PresetDocument(MaterialEditorScenarios.MaskPreset).WithAddedSlot(0x115306BE, diffusePath);
        Check(!DyeableConversion.CanConvert(multi.WithKey(0xB616DC5A, 0x5CC605B5)) && !DyeableConversion.CanConvert(multi.WithoutKey(0xB616DC5A)),
            "no conversion for a leftover diffuse slot");

        // the old table: row 6 rough, every other row smooth; the old index shows row 6 under the fabric and row 0 elsewhere
        var old = doc.Table!.Clone();
        for (var r = 0; r < ColorTable.DtRowCount; r++)
            old.Rows[r] = old.Rows[r] with { Roughness = r == 6 ? 0.9f : 0.1f, Diffuse = r == 6 ? new Vector3(0.5f) : Vector3.One };
        const int usageSize = 64;
        var rowOfTexel = new byte[usageSize * usageSize];
        for (var y = 0; y < usageSize; y++)
            for (var x = 0; x < usageSize; x++)
                rowOfTexel[y * usageSize + x] = (byte)(analysis.PairOfTexel[(y * size / usageSize + 2) * size + x * size / usageSize + 2] == 0 ? 6 : 0);
        var usage = new IndexUsage(new float[ColorTable.DtRowCount], new bool[ColorTable.DtRowCount], usageSize, usageSize, rowOfTexel);
        var copied = DyeableConversion.Table(old, usage, analysis, keepShading: true, template);
        Check(copied.Rows[0].Roughness == 0.9f && copied.Rows[1].Roughness == 0.9f && copied.Rows[2].Roughness == 0.1f, "copies old fields");
        Check(Near(copied.Rows[0].Diffuse, DyeableColour.SrgbToRow(parts[0].BrightSrgb) * 0.5f, 0.0001f)
            && Near(copied.Rows[2].Diffuse, DyeableColour.SrgbToRow(parts[1].BrightSrgb), 0.0001f), "keeps the old row's diffuse as a multiplier");

        // a 16-row table: legacy row 6 rough, the others glossy; a 16-row read of the old index shows legacy row 6 under the fabric
        var legacyRows = Enumerable.Range(0, ColorTable.LegacyRowCount).Select(r => new LegacyColorRow { Diffuse = new Vector3(0.5f), Gloss = r == 6 ? 5f : 30f }).ToArray();
        var sixteen = new ColorTable(legacyRows, null);
        var legacyUsage = new IndexUsage(new float[ColorTable.LegacyRowCount], new bool[ColorTable.LegacyRowCount], usageSize, usageSize, rowOfTexel);
        var fromSixteen = DyeableConversion.Table(sixteen, legacyUsage, analysis, keepShading: true, template);
        var rough = sixteen.ToDawntrail().Rows[12].Roughness;
        Check(rough != sixteen.ToDawntrail().Rows[6].Roughness && fromSixteen.Rows[0].Roughness == rough && fromSixteen.Rows[1].Roughness == rough,
            "legacy row numbers map to pairs");

        // padding: one 4x4 part whose top row is on the island (old row 6) and whose dilated padding shows old row 9
        var padded = new DyeableAnalysis(4, 4, new int[16], [new DyeablePart(0, new Vector3(0.5f), new Vector3(0.5f), 1f, null, 0)], false, false);
        var paddedDomain = Enumerable.Range(0, 16).Select(i => i < 4 ? 0 : -1).ToArray();
        var paddedUsage = new IndexUsage(new float[ColorTable.DtRowCount], new bool[ColorTable.DtRowCount], 4, 4, Enumerable.Range(0, 16).Select(i => (byte)(i < 4 ? 6 : 9)).ToArray());
        var padOld = doc.Table!.Clone();
        for (var r = 0; r < ColorTable.DtRowCount; r++)
            padOld.Rows[r] = padOld.Rows[r] with { Roughness = r == 6 ? 0.9f : r == 9 ? 0.5f : 0.1f };
        Check(DyeableConversion.Table(padOld, paddedUsage, padded, keepShading: true, template, paddedDomain).Rows[0].Roughness == 0.9f,
            "the old row comes from the island, not the padding");
        Check(DyeableConversion.Table(padOld, paddedUsage, padded, keepShading: true, template, Enumerable.Repeat(-1, 16).ToArray()).Rows[0].Roughness == 0.5f,
            "a part without island texels counts all its texels");

        var written = result.Write();
        Check(MaterialDocument.From(MtrlReader.Read(written)).Write().SequenceEqual(written), "writes back");

        var legacy = MaterialEditorScenarios.PresetDocument("characterlegacy/Default Equipment - Diffuse + Specular.mtrl");
        if (legacy.Slots.All(s => s.SamplerId != 0x115306BE))
            legacy = legacy.WithAddedSlot(0x115306BE, diffusePath);
        var legacySource = DyeableConversion.SourceTable(legacy);
        var legacyTable = DyeableConversion.Table(legacySource, null, analysis, keepShading: true, DyeableConversion.Template(legacySource, DyeableConversion.DefaultTemplate));
        var legacyResult = DyeableConversion.Apply(legacy, legacyTable, indexPath, maskPath);
        Check(DyeableConversion.CanConvert(legacy) && legacyResult.ShaderPackage == "character.shpk" && legacyResult.Table is { Kind: ColorTableKind.Dawntrail }
            && legacyResult.KeyValue(0xB616DC5A) == 0x5CC605B5 && legacyResult.Slots.All(s => s.SamplerId != 0x115306BE)
            && SlotPath(legacyResult, LegacyConversion.IndexSampler) == indexPath && SlotPath(legacyResult, LegacyConversion.MaskSampler) == maskPath, "legacy");
        // pair 3 (rows 6 and 7) has no part: it holds the rows character.shpk reads for the legacy rows
        Check(legacy.Table is { Kind: ColorTableKind.Dawntrail } legacyOld
            && Enumerable.Range(6, 2).All(r => legacyTable.Rows[r] == LegacyConversion.ToCharacter(LegacyLook.FromLegacyShader(legacyOld.Rows[r])))
            && legacyResult.Table!.Rows[6] == legacyTable.Rows[6], "legacy rows converted");

        Check(!DyeableConversion.CanConvert(MaterialEditorScenarios.PresetDocument(MaterialEditorScenarios.HairPreset)), "no conversion for hair");

        // a data set the editor can't lay out reads as an opaque table
        var opaqueInfo = doc.Source.Clone();
        opaqueInfo.DataSet = opaqueInfo.DataSet[..2112];
        var opaque = MaterialDocument.From(opaqueInfo).WithKey(0xB616DC5A, 0x600EF9DF).WithAddedSlot(0x115306BE, diffusePath);
        Check(opaque.Table is { Kind: ColorTableKind.Opaque } && !DyeableConversion.CanConvert(opaque), "no conversion for an opaque table");
    }

    private static DecodedTexture Texture(Func<int, int, Vector3> srgb, int size) => Texture(srgb, size, size);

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

    private static void GroupingScenarios()
    {
        const int size = 128;
        var solid = Enumerable.Repeat(true, size * size).ToArray();
        var domain = new int[size * size];
        (int[] Class, Vector3[] MeanLab) Group(Vector3[] lab, float tolerance) => DiffuseGrouping.Classes(lab, solid, domain, size, size, tolerance, out _);
        static int Count((int[] Class, Vector3[] MeanLab) r) => r.Class.Where(c => c >= 0).Distinct().Count();

        var shading = Lab((x, y) => x < size / 2 ? new Vector3(1f - 0.25f * y / (size - 1)) : Vector3.Zero, size);
        var first = Group(shading, 20);
        Check(Count(first) == 2 && first.MeanLab.Length == 2, "shading stays one class");

        // a 3-texel black bar with a gray (anti-aliased) column on each side
        var bar = Group(Lab((x, _) => x is >= 62 and <= 64 ? Vector3.Zero : x is 61 or 65 ? new Vector3(0.5f) : Vector3.One, size), 20);
        var grayOwn = Enumerable.Range(0, size).Any(y => bar.Class[y * size + 61] != bar.Class[y * size] && bar.Class[y * size + 61] != bar.Class[y * size + 63]
            || bar.Class[y * size + 65] != bar.Class[y * size] && bar.Class[y * size + 65] != bar.Class[y * size + 63]);
        Check(Count(bar) == 2 && !grayOwn, "anti-aliased edges are absorbed");

        (int X, int Y)[] specks = [(10, 10), (40, 90), (77, 23), (100, 100), (120, 5)];
        Check(Count(Group(Lab((x, y) => specks.Contains((x, y)) ? Vector3.Zero : Vector3.One, size), 20)) == 1, "specks are absorbed");

        var grays = Lab((x, _) => new Vector3(x < size / 2 ? 0.5f : 0.6f), size);
        Check(Count(Group(grays, 24)) == 1 && Count(Group(grays, 6)) == 2, "strict splits more");

        // two colours that fade into each other are two parts, however soft the border; so is a chain of fades between three
        static float Ramp(int x, int from, int to) => Math.Clamp((x - from) / (float)(to - from), 0f, 1f);
        Vector3 teal = new(0.10f, 0.50f, 0.50f), brown = new(0.45f, 0.28f, 0.15f), gray = new(0.45f);
        Check(Count(Group(Lab((x, _) => Vector3.Lerp(teal, brown, Ramp(x, 44, 84)), size), 20)) >= 2, "a soft border between two colours keeps them apart");
        var chain = Group(Lab((x, _) => Vector3.Lerp(Vector3.Lerp(teal, gray, Ramp(x, 30, 50)), brown, Ramp(x, 78, 98)), size), 20);
        Check(chain.Class[10] != chain.Class[64] && chain.Class[64] != chain.Class[120] && chain.Class[10] != chain.Class[120], "colours joined by fades stay apart");
        // one colour fading to half its light and back (the texture wraps) is one part
        var shaded = Lab((x, _) => teal * (1f - 0.3f * (Ramp(x, 14, 54) - Ramp(x, 74, 114))), size);
        Check(Count(Group(shaded, 11)) == 1, "one colour under less light stays one class");

        var again = Group(shading, 20);
        Check(again.Class.SequenceEqual(first.Class) && again.MeanLab.SequenceEqual(first.MeanLab), "same input, same output");
    }

    private static Vector3[] Lab(Func<int, int, Vector3> srgb, int size)
    {
        var lab = new Vector3[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                lab[y * size + x] = DyeableColour.SrgbToLab(srgb(x, y));
        return lab;
    }

    private static bool Near(Vector3 a, Vector3 b, float tol)
        => Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Z - b.Z) <= tol;
}
