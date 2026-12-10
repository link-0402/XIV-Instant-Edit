using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's Generated source for hair masks: the hair's diffuse, levels lifted, in the alpha; highlight
/// bands in red and green and a flat blue, or a base mask's (the slot's own file, kept aside) red, green and blue.
/// </summary>
internal static class HairMaskScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "HairMasks");
        Directory.CreateDirectory(root);
        var cache = Path.Combine(root, "cache");

        // A 512×512 hair swatch: transparent black on the left, a soft edge, then strands whose
        // brightness runs in waves across x.
        string Swatch(string name, Func<int, Rgba32> strand)
        {
            var path = Path.Combine(root, name);
            using var image = new Image<Rgba32>(512, 512);
            for (int y = 0; y < 512; y++)
                for (int x = 0; x < 512; x++)
                    image[x, y] = x < 128 ? new Rgba32(0, 0, 0, 0)
                                : x < 136 ? new Rgba32(0, 0, 0, (byte)((x - 128) * 28))
                                :           strand(x);
            image.SaveAsPng(path);
            return path;
        }
        static byte Wave(int x) => (byte)(100 + 60 * Math.Sin(2 * Math.PI * x / 32));
        var grey = Swatch("grey.png", x => new Rgba32(Wave(x), Wave(x), Wave(x), 255));

        // Mean and spread of one channel over a block of the mask.
        static (double Mean, double Spread) Level(Image<Rgba32> m, Func<Rgba32, byte> channel, int x0, int x1, int y0 = 0, int y1 = 512)
        {
            double sum = 0, squares = 0;
            int count = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double v = channel(m[x, y]);
                    sum += v;
                    squares += v * v;
                    count++;
                }
            double mean = sum / count;
            return (mean, Math.Sqrt(Math.Max(0, squares / count - mean * mean)));
        }

        var tex = new TextureSlot { Type = TextureType.Mask, SourcePath = grey, UseHairDiffuseMask = true };
        var made = AlphaNormal.SourceOf(tex, cache, out var error);
        Require(made != null && made != grey && File.Exists(made), $"hair mask: the mask is made ({error})");
        using (var m = Image.Load<Rgba32>(made!))
        {
            Require(m.Width == 512 && m.Height == 512, "hair mask: the mask keeps the diffuse's size");

            // The alpha: the diffuse's brightness, its levels lifted from black to Floor, so lighter and softer.
            static double Lifted(double shade) => HairMask.Floor + shade * (255 - HairMask.Floor) / 255;
            bool follows = true;
            for (int x = 136; x < 512; x += 7)
                follows &= Math.Abs(m[x, 200].A - Lifted(Wave(x))) <= 1;
            Require(follows, $"hair mask: the alpha is the diffuse's brightness, lifted ({m[160, 200].A} for {Wave(160)}, {m[176, 200].A} for {Wave(176)})");
            var top = Level(m, p => p.A, 136, 512);
            int lowest = 255;
            for (int y = 0; y < 512; y++)
                for (int x = 0; x < 512; x++)
                    lowest = Math.Min(lowest, m[x, y].A);
            Require(lowest >= HairMask.Floor && top.Spread < 60 / Math.Sqrt(2) * 0.7,
                $"hair mask: the alpha is lighter and less contrasted than the diffuse (lowest {lowest}, {top.Mean:0.0} ± {top.Spread:0.0})");
            var clear = Level(m, p => p.A, 0, 128);
            Require(Math.Abs(clear.Mean - top.Mean) < 15,
                $"hair mask: the see-through part takes the strands' brightness ({clear.Mean:0.0} against {top.Mean:0.0})");

            // Red and green: six bands down a square sheet (one per 85 rows here), green the reverse of red; blue flat.
            double redLow = 255, redHigh = 0, product = 0, redSquares = 0, greenSquares = 0;
            var redAll = Level(m, p => p.R, 0, 512);
            var greenAll = Level(m, p => p.G, 0, 512);
            for (int y = 0; y < 512; y++)
            {
                double red = Level(m, p => p.R, 0, 512, y, y + 1).Mean, green = Level(m, p => p.G, 0, 512, y, y + 1).Mean;
                redLow = Math.Min(redLow, red);
                redHigh = Math.Max(redHigh, red);
                product += (red - redAll.Mean) * (green - greenAll.Mean);
                redSquares += (red - redAll.Mean) * (red - redAll.Mean);
                greenSquares += (green - greenAll.Mean) * (green - greenAll.Mean);
            }
            Require(Math.Abs(redAll.Mean - HairMask.Red) < 8 && Math.Abs(greenAll.Mean - HairMask.Green) < 8,
                $"hair mask: without a base, red and green run around the kit's levels ({redAll.Mean:0.0}, {greenAll.Mean:0.0})");
            Require(redHigh - redLow > 50, $"hair mask: without a base, red has highlight bands across the sheet (rows from {redLow:0.0} to {redHigh:0.0})");
            Require(product / Math.Sqrt(redSquares * greenSquares) < -0.9,
                $"hair mask: green's bands are the reverse of red's ({product / Math.Sqrt(redSquares * greenSquares):0.00})");
            int crossings = 0;
            for (int y = 1; y < 512; y++)
                if (Level(m, p => p.R, 0, 512, y - 1, y).Mean < redAll.Mean != Level(m, p => p.R, 0, 512, y, y + 1).Mean < redAll.Mean)
                    crossings++;
            Require(crossings is >= 10 and <= 14, $"hair mask: six bands down a square sheet ({crossings} crossings of the mean)");
            Require(Level(m, p => p.B, 0, 512) is { Mean: HairMask.Blue, Spread: 0 }, "hair mask: without a base, blue is flat");
        }

        // A base mask with a flat alpha: its red, green and blue are taken as they are (brought to the diffuse's size), the alpha is the diffuse.
        var basePath = Path.Combine(root, "base.png");
        using (var b = new Image<Rgba32>(128, 128, new Rgba32(200, 30, 77, 255)))
            b.SaveAsPng(basePath);
        tex.NormalSourcePath = basePath;
        var withBase = AlphaNormal.SourceOf(tex, cache, out error);
        Require(withBase != null && withBase != made, $"hair mask: a base mask makes its own mask ({error})");
        using (var m = Image.Load<Rgba32>(withBase!))
        using (var plain = Image.Load<Rgba32>(made!))
            Require(m.Width == 512 && m[300, 100] is { R: 200, G: 30, B: 77 } && m[300, 100].A == plain[300, 100].A && m[40, 400].A == plain[40, 400].A,
                $"hair mask: red, green and blue are the base mask's, the alpha the same diffuse ({m[300, 100]})");

        // A base mask with strands of its own in the alpha: the diffuse replaces them.
        var fullBase = Path.Combine(root, "full_base.png");
        using (var b = new Image<Rgba32>(512, 512))
        {
            for (int y = 0; y < 512; y++)
                for (int x = 0; x < 512; x++)
                    b[x, y] = new Rgba32(200, 30, 77, (byte)(150 + x % 64));
            b.SaveAsPng(fullBase);
        }
        tex.NormalSourcePath = fullBase;
        var withFull = AlphaNormal.SourceOf(tex, cache, out error);
        Require(withFull != null && withFull != withBase, $"hair mask: a base mask with an alpha makes its own mask ({error})");
        using (var m = Image.Load<Rgba32>(withFull!))
        using (var plain = Image.Load<Rgba32>(made!))
            Require(m[300, 100] is { R: 200, G: 30, B: 77 } && m[300, 100].A == plain[300, 100].A && m[40, 400].A == plain[40, 400].A,
                $"hair mask: a base mask's own alpha is replaced by the diffuse ({m[300, 100]})");

        tex.NormalSourcePath = Path.Combine(root, "missing_base.png");
        Require(AlphaNormal.SourceOf(tex, cache, out var noBase) == null && noBase.Contains("base mask not found"),
            $"hair mask: a missing base mask fails with why ({noBase})");
        tex.NormalSourcePath = string.Empty;

        var stamp = File.GetLastWriteTimeUtc(made!);
        Require(AlphaNormal.SourceOf(tex, cache, out _) == made && File.GetLastWriteTimeUtc(made!) == stamp,
            "hair mask: the same diffuse reuses the mask made before");

        Require(tex.Clone().UseHairDiffuseMask, "hair mask: a copied slot keeps Generated");

        // A sheet twice as tall has the same bands at the same size, twice as many of them.
        var tall = Path.Combine(root, "tall.png");
        using (var t = new Image<Rgba32>(256, 512, new Rgba32(120, 120, 120, 255)))
            t.SaveAsPng(tall);
        var tallMask = AlphaNormal.SourceOf(new TextureSlot { Type = TextureType.Mask, SourcePath = tall, UseHairDiffuseMask = true }, cache, out error);
        Require(tallMask != null, $"hair mask: a tall sheet gets a mask ({error})");
        using (var m = Image.Load<Rgba32>(tallMask!))
        {
            double mean = 0;
            var rowMeans = new double[512];
            for (int y = 0; y < 512; y++)
            {
                for (int x = 0; x < 256; x++)
                    rowMeans[y] += m[x, y].R / 256.0;
                mean += rowMeans[y] / 512;
            }
            int crossings = 0;
            for (int y = 1; y < 512; y++)
                if (rowMeans[y - 1] < mean != rowMeans[y] < mean)
                    crossings++;
            Require(m.Width == 256 && m.Height == 512 && crossings is >= 22 and <= 26,
                $"hair mask: a sheet twice as tall as wide has twelve bands ({crossings} crossings of the mean)");
        }

        tex.SourcePath = Path.Combine(root, "missing.png");
        Require(AlphaNormal.SourceOf(tex, cache, out var missing) == null && missing.Contains("diffuse not found"),
            "hair mask: a missing diffuse fails with why");
    }
}
