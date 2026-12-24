using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's From diffuse source for gear normals: a normal made from a diffuse's shading,
/// green up, with the diffuse's alpha as the opacity in blue.
/// </summary>
internal static class DiffuseNormalScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "DiffuseNormals");
        Directory.CreateDirectory(root);
        var cache = Path.Combine(root, "cache");

        // A 256×256 diffuse: transparent on the left quarter, a flat grey island elsewhere with a
        // bright disk in it at (160,128).
        var diffusePath = Path.Combine(root, "diffuse.png");
        using (var diffuse = new Image<Rgba32>(256, 256))
        {
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                {
                    bool disk = (x - 160) * (x - 160) + (y - 128) * (y - 128) < 20 * 20;
                    diffuse[x, y] = x < 64 ? new Rgba32(255, 255, 255, 0)
                                  : disk   ? new Rgba32(230, 230, 230, 255)
                                  :          new Rgba32(60, 60, 60, 255);
                }
            diffuse.SaveAsPng(diffusePath);
        }

        var tex = new TextureSlot { Type = TextureType.Normal, SourcePath = diffusePath, UseDiffuseNormal = true };
        var made = AlphaNormal.SourceOf(tex, cache, out var error);
        Require(made != null && made != diffusePath && File.Exists(made), $"diffuse normal: the normal is made ({error})");
        using (var n = Image.Load<Rgba32>(made!))
        {
            Require(n.Width == 256 && n.Height == 256, "diffuse normal: the normal keeps the diffuse's size");
            // The first pixel outside a 20-pixel disk: fine detail is unblurred, so an edge leans there and not further out.
            Require(n[160, 108].G > 130, $"diffuse normal: the top edge of a bright bump points up, green over 128 ({n[160, 108].G})");
            Require(n[180, 128].R > 130, $"diffuse normal: the right edge of a bright bump points right, red over 128 ({n[180, 128].R})");
            Require(n[160, 148].G < 126 && n[140, 128].R < 126, $"diffuse normal: the bottom and left edges point the other way ({n[160, 148].G},{n[140, 128].R})");
            Require(n[20, 20].B == 0 && n[200, 20].B == 255, "diffuse normal: blue is the diffuse's alpha, the opacity");
            Require(n[20, 20].R == 128 && n[20, 20].G == 128, "diffuse normal: transparent pixels are flat");
            Require(Math.Abs(n[64, 40].R - 128) <= 3 && Math.Abs(n[64, 40].G - 128) <= 3,
                $"diffuse normal: a flat island stays flat at its edge ({n[64, 40].R},{n[64, 40].G})");
        }

        var stamp = File.GetLastWriteTimeUtc(made!);
        Require(AlphaNormal.SourceOf(tex, cache, out _) == made && File.GetLastWriteTimeUtc(made!) == stamp,
            "diffuse normal: the same diffuse and strength reuse the normal made before");

        // Reuse marks the normal as used by its access time, so pruning keeps it although 30 others
        // were written after it, and its write time (which builds key on) stays.
        var folder = Path.GetDirectoryName(made!)!;
        var longAgo = DateTime.UtcNow.AddDays(-2);
        for (int i = 0; i < 30; i++)
        {
            var other = Path.Combine(folder, $"other{i}.png");
            File.WriteAllBytes(other, new byte[] { 1 });
            File.SetLastAccessTimeUtc(other, longAgo);
        }
        File.SetLastAccessTimeUtc(made!, longAgo.AddDays(-1));
        Require(AlphaNormal.SourceOf(tex, cache, out _) == made && File.GetLastAccessTimeUtc(made!) > longAgo,
            "diffuse normal: a reused normal is marked as used");
        AlphaNormal.Prune(folder);
        Require(File.Exists(made!) && File.GetLastWriteTimeUtc(made!) == stamp && Directory.GetFiles(folder, "*.png").Length == 24,
            "diffuse normal: pruning keeps the normal in use, with its write time");
        Require(Directory.GetFiles(folder, "*.part").Length == 0, "diffuse normal: no temp files are left behind");

        tex.DiffuseNormalStrength = 2f;
        var stronger = AlphaNormal.SourceOf(tex, cache, out _);
        Require(stronger != null && stronger != made, "diffuse normal: another strength makes a new normal");
        using (var a = Image.Load<Rgba32>(made!))
        using (var b = Image.Load<Rgba32>(stronger!))
            Require(b[180, 128].R > a[180, 128].R, "diffuse normal: a higher strength makes deeper bumps");

        // Strength 0 with an opacity map: flat, the map in blue at its own size, times the cutoff of a Translucent material.
        var cutPath = Path.Combine(root, "cut.png");
        using (var map = new Image<Rgba32>(64, 64, new Rgba32(255, 255, 255, 255)))
        {
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 32; x++)
                    map[x, y] = new Rgba32(100, 100, 100, 255);
            map.SaveAsPng(cutPath);
        }
        var flatTex = new TextureSlot { Type = TextureType.Normal, SourcePath = diffusePath, UseDiffuseNormal = true, DiffuseNormalStrength = 0f, AlphaSourcePath = cutPath };
        var flat = AlphaNormal.SourceOf(flatTex, cache, out var flatError, out _, ShaderType.Character);
        var scaled = AlphaNormal.SourceOf(flatTex, cache, out _, out _, ShaderType.Character, 0.5f);
        Require(flat != null && scaled != null && flat != scaled, $"diffuse normal: a flat one is made per cutoff ({flatError})");
        using (var f = Image.Load<Rgba32>(flat!))
        using (var s = Image.Load<Rgba32>(scaled!))
            Require(f.Width == 64 && f[10, 10] == new Rgba32(128, 128, 100, 255) && f[50, 10] == new Rgba32(128, 128, 255, 255) && s[10, 10].B == 50,
                $"diffuse normal: at strength 0 only the opacity is left ({f[10, 10]}, {s[10, 10]})");
        flatTex.DiffuseNormalStrength = 1f;
        using (var bumpy = Image.Load<Rgba32>(AlphaNormal.SourceOf(flatTex, cache, out _, out _, ShaderType.Character, 0.5f)!))
            Require(bumpy.Width == 256 && bumpy[180, 128].R > 130 && Math.Abs(bumpy[20, 20].B - 50) <= 1,
                $"diffuse normal: with bumps, a gear normal's opacity is its alpha map's too ({bumpy[180, 128]}, {bumpy[20, 20]})");

        // A hair's normal: the same bumps, blue 0, the opacity in alpha (the slot's alpha map, else the diffuse's alpha).
        var hairTex = new TextureSlot { Type = TextureType.Normal, SourcePath = diffusePath, UseDiffuseNormal = true };
        var hairMade = AlphaNormal.SourceOf(hairTex, cache, out var hairError, out _, ShaderType.Hair);
        Require(hairMade != null && hairMade != made, $"diffuse normal: a hair's is made apart from gear's ({hairError})");
        using (var h = Image.Load<Rgba32>(hairMade!))
        {
            Require(h[180, 128].R > 130 && h[200, 20].B == 0 && h[20, 20].B == 0, $"diffuse normal: a hair's has the same bumps and blue 0 ({h[180, 128]})");
            Require(h[20, 20].A == 0 && h[200, 20].A == 255, "diffuse normal: a hair's opacity is in alpha, the diffuse's without an alpha map");
        }
        var alphaMap = Path.Combine(root, "hair_alpha.png");
        using (var map = new Image<Rgba32>(128, 128, new Rgba32(0, 0, 0, 255)))
        {
            for (int y = 0; y < 128; y++)
                for (int x = 64; x < 128; x++)
                    map[x, y] = new Rgba32(255, 255, 255, 255);
            map.SaveAsPng(alphaMap);
        }
        hairTex.AlphaSourcePath = alphaMap;
        var withMap = AlphaNormal.SourceOf(hairTex, cache, out _, out _, ShaderType.Hair);
        using (var h = Image.Load<Rgba32>(withMap!))
            Require(withMap != hairMade && h.Width == 256 && h[100, 20].A < 10 && h[200, 20].A > 245,
                $"diffuse normal: a hair's alpha map, brought to the diffuse's size, is its opacity ({h[100, 20].A}, {h[200, 20].A})");
        hairTex.AlphaSourcePath = Path.Combine(root, "missing_alpha.png");
        Require(AlphaNormal.SourceOf(hairTex, cache, out var missingAlpha, out _, ShaderType.Hair) == null && missingAlpha.Length > 0,
            $"diffuse normal: a missing alpha map fails with why ({missingAlpha})");

        // A hair with a base normal: the base's red, green and blue at the diffuse's size, the same opacity in alpha, no bumps.
        var baseNormal = Path.Combine(root, "hair_base_n.png");
        using (var b = new Image<Rgba32>(128, 128, new Rgba32(120, 140, 250, 255)))
            b.SaveAsPng(baseNormal);
        static bool Near(byte a, byte b) => Math.Abs(a - b) <= 1;
        hairTex.AlphaSourcePath  = string.Empty;
        hairTex.NormalSourcePath = baseNormal;
        var overBase = AlphaNormal.SourceOf(hairTex, cache, out var baseError, out _, ShaderType.Hair);
        Require(overBase != null && overBase != hairMade, $"diffuse normal: a hair's base normal makes another normal ({baseError})");
        using (var h = Image.Load<Rgba32>(overBase!))
            Require(h.Width == 256 && Near(h[180, 128].R, 120) && Near(h[180, 128].G, 140) && Near(h[180, 128].B, 250) && h[20, 20].A == 0 && h[200, 20].A == 255,
                $"diffuse normal: a hair's base normal keeps its colours at the diffuse's size, the diffuse's alpha over its own ({h[180, 128]}, {h[20, 20].A})");
        hairTex.AlphaSourcePath = alphaMap;
        var overBaseMap = AlphaNormal.SourceOf(hairTex, cache, out _, out _, ShaderType.Hair);
        using (var h = Image.Load<Rgba32>(overBaseMap!))
            Require(overBaseMap != overBase && Near(h[100, 20].G, 140) && h[100, 20].A < 10 && h[200, 20].A > 245,
                $"diffuse normal: with an alpha map, the map is the base normal's alpha ({h[100, 20]}, {h[200, 20].A})");
        hairTex.NormalSourcePath = Path.Combine(root, "missing_base_n.png");
        Require(AlphaNormal.SourceOf(hairTex, cache, out var missingBase, out _, ShaderType.Hair) == null && missingBase.Length > 0,
            $"diffuse normal: a missing base normal fails with why ({missingBase})");
        tex.NormalSourcePath = baseNormal;
        Require(AlphaNormal.SourceOf(tex, cache, out _) == stronger, "diffuse normal: a gear normal's own file kept aside is no base");
        tex.NormalSourcePath = string.Empty;

        // The same diffuse at 1024 and at 2048 makes the same bumps: the game reads a normal's directions, not its pixels.
        float Relief(int size)
        {
            var path = Path.Combine(root, $"waves{size}.png");
            using (var waves = new Image<Rgba32>(size, size))
            {
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        var v = (byte)(128 + 60 * Math.Sin(2 * Math.PI * 8 * x / size) * Math.Sin(2 * Math.PI * 8 * y / size));
                        waves[x, y] = new Rgba32(v, v, v, 255);
                    }
                waves.SaveAsPng(path);
            }
            using var normal = DiffuseNormal.Make(path, 1f);
            double sum = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    sum += Math.Abs(normal[x, y].R - 128) + Math.Abs(normal[x, y].G - 128);
            return (float)(sum / (size * size));
        }
        float small = Relief(1024), large = Relief(2048);
        Require(Math.Abs(small / large - 1) < 0.15f, $"diffuse normal: the relief doesn't change with the texture's size ({small:0.0} at 1024, {large:0.0} at 2048)");

        // A sheet with no alpha: black on the left, a pale island on the right with a rib knit 4 pixels apart at about 1%.
        var ribsPath = Path.Combine(root, "ribs.png");
        using (var ribs = new Image<Rgba32>(256, 256))
        {
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                {
                    var v = (byte)Math.Round(220 + 3 * Math.Sin(2 * Math.PI * x / 4));
                    ribs[x, y] = x < 128 ? new Rgba32(0, 0, 0, 255) : new Rgba32(v, (byte)(v * 0.8f), v, 255);
                }
            ribs.SaveAsPng(ribsPath);
        }
        using (var normal = DiffuseNormal.Make(ribsPath, 1f))
        {
            double relief = 0;
            for (int y = 64; y < 192; y++)
                for (int x = 160; x < 224; x++)
                    relief += Math.Abs(normal[x, y].R - 128);
            relief /= 128 * 64;
            Require(relief >= 2, $"diffuse normal: a fine rib knit keeps its bumps ({relief:0.00})");
            Require(normal[126, 128].R == 128 && normal[126, 128].G == 128,
                $"diffuse normal: the black space of a sheet with no alpha is flat, with no bevel at the island edge ({normal[126, 128].R})");
        }

        // A dark garment on a black sheet: its black crease stays a dent.
        var darkPath = Path.Combine(root, "dark.png");
        using (var dark = new Image<Rgba32>(256, 256))
        {
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                    dark[x, y] = x >= 128 && (x < 158 || x > 162) ? new Rgba32(20, 20, 20, 255) : new Rgba32(2, 2, 2, 255);
            dark.SaveAsPng(darkPath);
        }
        using (var normal = DiffuseNormal.Make(darkPath, 1f))
            Require(normal[157, 128].R > 136 && normal[163, 128].R < 120,
                $"diffuse normal: a dark garment on a black sheet keeps its black crease ({normal[157, 128].R},{normal[163, 128].R})");

        tex.SourcePath = Path.Combine(root, "missing.png");
        Require(AlphaNormal.SourceOf(tex, cache, out var missing) == null && missing.Length > 0,
            "diffuse normal: a missing diffuse fails with why");
    }
}
