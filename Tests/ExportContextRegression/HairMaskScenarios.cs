using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's Generated source for hair masks: the hair's diffuse, brought to hair mods' level, in the alpha; its
/// broad shading in red and green and a flat blue, or a base mask's (the slot's own file, kept aside) red, green and blue.
/// </summary>
internal static class HairMaskScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "HairMasks");
        Directory.CreateDirectory(root);
        var cache = Path.Combine(root, "cache");

        // A 512×512 hair swatch: see-through on the left, a soft edge (its alpha from 0 to 252 over 32 texels), then solid
        // strands whose brightness runs in waves across x.
        const int edge = 128, solid = 160;
        string Swatch(string name, Func<int, byte> strand, bool matted = false)
        {
            var path = Path.Combine(root, name);
            using var image = new Image<Rgba32>(512, 512);
            for (int x = 0; x < 512; x++)
            {
                int alpha = x < edge ? 0 : x < solid ? (x - edge) * 8 : 255;
                byte v = (byte)(x < edge ? 0 : matted ? strand(x) * alpha / 255 : strand(x));
                for (int y = 0; y < 512; y++)
                    image[x, y] = new Rgba32(v, v, v, (byte)alpha);
            }
            image.SaveAsPng(path);
            return path;
        }
        static byte Wave(int x) => (byte)(100 + 30 * Math.Sin(2 * Math.PI * x / 32));
        var grey = Swatch("grey.png", Wave);
        Image<Rgba32> Made(string path)
        {
            var file = AlphaNormal.SourceOf(new TextureSlot { Type = TextureType.Mask, SourcePath = path, UseHairDiffuseMask = true }, cache, out var why);
            Require(file != null, $"hair mask: {Path.GetFileName(path)} gets a mask ({why})");
            return Image.Load<Rgba32>(file!);
        }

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

            var strands = Level(m, p => p.A, solid, 512);
            Require(Math.Abs(strands.Mean - HairMask.Alpha) < 5 && strands.Spread is > 15 and <= 30,
                $"hair mask: the alpha runs around hair mods' level ({strands.Mean:0.0} ± {strands.Spread:0.0})");
            double off = Enumerable.Range(solid, 352).Max(x => Math.Abs(m[x, 200].A - HairMask.Alpha - (Wave(x) - 100) * strands.Spread / (30 / Math.Sqrt(2))));
            Require(off < 8, $"hair mask: the alpha follows the diffuse's shading (at most {off:0.0} off)");
            double soft = Enumerable.Range(edge + 8, 24).Max(x => Math.Abs(m[x, 200].A - m[x + 32, 200].A));
            Require(soft <= 4, $"hair mask: strands with soft edges keep their own shading (at most {soft:0} off)");
            int step = Enumerable.Range(1, edge).Max(x => Math.Abs(m[x, 200].A - m[x - 1, 200].A));
            Require(step <= 8 && Math.Abs(Level(m, p => p.A, 0, edge).Mean - strands.Mean) < 25,
                $"hair mask: the see-through part runs on from the strands without steps (steps up to {step})");

            var red = Level(m, p => p.R, solid, 512);
            var green = Level(m, p => p.G, solid, 512);
            Require(Math.Abs(red.Mean - HairMask.Red) < 6 && Math.Abs(green.Mean - HairMask.Green) < 6 && red.Spread < strands.Spread,
                $"hair mask: without a base, red and green run around hair mods' levels, softer than the alpha ({red.Mean:0.0} ± {red.Spread:0.0}, {green.Mean:0.0})");
            Require(m[168, 200].R > m[184, 200].R && m[168, 200].G < m[184, 200].G, "hair mask: red is higher on light strands, green lower");
            Require(Level(m, p => p.B, 0, 512) is { Mean: HairMask.Blue, Spread: 0 }, "hair mask: without a base, blue is flat");
        }

        // A darker swatch of the same hair gives the same mask, however the diffuse's soft edges are stored.
        using (var light = Made(grey))
        using (var dark = Made(Swatch("dark.png", x => (byte)(Wave(x) * 0.6))))
        using (var matted = Made(Swatch("matted.png", Wave, matted: true)))
        {
            int Off(Image<Rgba32> other, int from) => Enumerable.Range(from, 512 - from).Max(x => Math.Abs(light[x, 200].A - other[x, 200].A));
            Require(Off(dark, edge + 8) <= 6, $"hair mask: a darker swatch gives the same alpha (at most {Off(dark, edge + 8)} off)");
            int lowest = Enumerable.Range(0, solid).Min(x => matted[x, 200].A);
            Require(Off(matted, solid) <= 6 && lowest > 130, $"hair mask: soft edges blended into black don't darken the strands' edges (lowest {lowest})");
        }

        // Contrast is never added: a flat swatch stays flat, a harsh one is held to hair mods' spread, a near-black one isn't raised to it.
        using (var flat = Made(Swatch("flat.png", x => (byte)(100 + x % 2))))
        using (var harsh = Made(Swatch("harsh.png", x => (byte)(x / 16 % 2 == 0 ? 40 : 220))))
        using (var nearBlack = Made(Swatch("near_black.png", x => (byte)(4 + x % 2))))
        {
            Require(Level(flat, p => p.A, solid, 512).Spread < 2, "hair mask: a flat swatch stays flat");
            Require(Level(harsh, p => p.A, solid, 512).Spread < 50, $"hair mask: a harsh swatch is softened ({Level(harsh, p => p.A, solid, 512).Spread:0.0})");
            Require(Level(nearBlack, p => p.A, solid, 512).Spread < 4, "hair mask: a near-black swatch's noise isn't raised");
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
        Require(AlphaNormal.SourceOf(tex, cache, out var noBase) == null && noBase.Length > 0,
            $"hair mask: a missing base mask fails with why ({noBase})");
        tex.NormalSourcePath = string.Empty;

        var stamp = File.GetLastWriteTimeUtc(made!);
        Require(AlphaNormal.SourceOf(tex, cache, out _) == made && File.GetLastWriteTimeUtc(made!) == stamp,
            "hair mask: the same diffuse reuses the mask made before");

        Require(tex.Clone().UseHairDiffuseMask, "hair mask: a copied slot keeps Generated");

        // An opaque sheet with black between its cards: the black is no strand. Its sides are odd and unequal.
        var opaque = Path.Combine(root, "opaque.png");
        using (var t = new Image<Rgba32>(255, 509))
        {
            for (int y = 0; y < 509; y++)
                for (int x = 0; x < 255; x++)
                    t[x, y] = x < 150 ? new Rgba32(0, 0, 0, 255) : new Rgba32(120, 120, 120, 255);
            t.SaveAsPng(opaque);
        }
        using (var m = Made(opaque))
            Require(m.Width == 255 && m.Height == 509 && Math.Abs(m[200, 300].A - HairMask.Alpha) <= 1 && Math.Abs(m[20, 300].A - HairMask.Alpha) <= 1,
                $"hair mask: the black between an opaque sheet's cards doesn't count ({m[200, 300].A}, {m[20, 300].A})");

        tex.SourcePath = Path.Combine(root, "missing.png");
        Require(AlphaNormal.SourceOf(tex, cache, out var missing) == null && missing.Length > 0,
            "hair mask: a missing diffuse fails with why");
    }
}
