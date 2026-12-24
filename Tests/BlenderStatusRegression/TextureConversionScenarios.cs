using System.Text.Json.Nodes;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;
using PenumbraType = Penumbra.Api.Enums.TextureType;

/// <summary>
/// One image, or .tex, made into a texture by a build and by a save, which must come out the same: the bytes, what is kept in the
/// cache and under which key, and that one failed. Stand-ins take the place of Penumbra's converter. Run by <see cref="ModWriterScenarios"/>,
/// which sets up the log both need.
/// </summary>
internal static class TextureConversionScenarios
{
    private const string GamePath = "chara/equipment/e6000/texture/v01_c0101e6000_top_d.tex";

    private static string _root = string.Empty;
    private static int _mods;

    public static async Task RunAsync(string root)
    {
        _root = Path.Combine(root, "Conversions");
        // A temp folder of its own, to see what is left behind in it.
        var temp = Path.Combine(_root, "Temp");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(Path.Combine(_root, "Mods"));
        var before = Environment.GetEnvironmentVariable("TMP");
        Environment.SetEnvironmentVariable("TMP", temp);
        try
        {
            Require(Path.GetTempPath().TrimEnd('\\') == temp, "conversions: temp files go into the test's own folder");
            var png = SaveImage("ring.png");
            var tga = SaveImage("ring.tga");
            Require(TextureConverter.Convert(png, TextureCompression.Bc3, out var bc3, out var problem), $"conversions: a BC3 .tex to start from ({problem})");
            var tex = Path.Combine(_root, "ring.tex");
            File.WriteAllBytes(tex, bc3);

            foreach (var build in new[] { true, false })
            {
                await Picked(build, png, tga);
                await Auto(build, png, tga);
                await FromTex(build, tex, bc3);
                await Failures(build, tex, png);
                await SavedDuringTheRun(build);
            }
            await OneCacheForBoth(png);
            await KeysAndIntents(png, tex);
            await UncheckedIsTriedAgain(png);
            await SaveReadsTheMaterialAsABuild();
            Require(!Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories).Any(),
                $"conversions: no temp file is left behind ({string.Join(", ", Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories).Select(Path.GetFileName))})");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMP", before);
        }
    }

    /// <summary> A picked format: Penumbra's bytes, then the cache's; the encoder here when Penumbra fails or isn't there. </summary>
    private static async Task Picked(bool build, string png, string tga)
    {
        var name = build ? "build" : "save";
        var cache = Cache();
        var calls = new List<string>();
        var first = await Make(build, png, TextureCompression.Bc7, cache, Native(calls));
        Require(first.Is(NativeBytes(png)) && calls.SequenceEqual([".png Bc7"]), $"conversions, {name}: an image at BC7 is Penumbra's ({first}; {string.Join(", ", calls)})");
        var second = await Make(build, png, TextureCompression.Bc7, cache, Native(calls));
        Require(second.Is(NativeBytes(png)) && calls.Count == 1, $"conversions, {name}: the next one takes it from the cache ({second})");

        cache = Cache();
        var refused = await Make(build, png, TextureCompression.Bc7, cache, (_, _, _, _) => "no answer");
        Require(refused.Is(OwnBytes(png, TextureCompression.Bc7)), $"conversions, {name}: when Penumbra can't, the encoder here does ({refused})");
        var alone = await Make(build, png, TextureCompression.Bc7, cache, null);
        Require(alone.Is(OwnBytes(png, TextureCompression.Bc7)) && Keys(cache).Length == 2,
            $"conversions, {name}: without Penumbra the encoder here does, cached apart from Penumbra's ({alone})");
        var plain = await Make(build, png, TextureCompression.None, cache, Native(calls));
        Require(plain.Is(OwnBytes(png, TextureCompression.None)) && calls.Count == 1, $"conversions, {name}: an uncompressed one never goes to Penumbra ({plain})");

        calls.Clear();
        var decoded = await Make(build, tga, TextureCompression.Bc7, cache, Native(calls));
        Require(decoded.Is(NativeBytes(png)) && calls.SequenceEqual([".png Bc7"]), $"conversions, {name}: a TGA reaches Penumbra as a PNG ({decoded})");
        var uncached = await Make(build, png, TextureCompression.Bc7, string.Empty, Native(calls));
        Require(uncached.Is(NativeBytes(png)) && calls.Count == 2, $"conversions, {name}: with no cache folder it is converted every time ({uncached})");
    }

    /// <summary> Auto: checked and compressed, or uncompressed. </summary>
    private static async Task Auto(bool build, string png, string tga)
    {
        var name = build ? "build" : "save";
        var cache = Cache();
        var calls = new List<string>();
        var plainBytes = OwnBytes(png, TextureCompression.None);

        var none = await Make(build, png, TextureCompression.Auto, cache, null);
        Require(none.Is(plainBytes), $"conversions, {name}: Auto without Penumbra writes it uncompressed ({none})");

        var first = await Make(build, png, TextureCompression.Auto, cache, null, Checked(calls));
        Require(first.Is(EncodedBytes(png)) && calls.Contains("Bc7Tex"), $"conversions, {name}: Auto takes the encode that passes its check ({first})");
        var made = calls.Count;
        var second = await Make(build, png, TextureCompression.Auto, cache, null, Checked(calls));
        Require(second.Is(EncodedBytes(png)) && calls.Count == made, $"conversions, {name}: the next one takes it from the cache ({second})");

        cache = Cache();
        var kept = await Make(build, png, TextureCompression.Auto, cache, null, Checked(calls, ruins: true));
        Require(kept.Is(PlainWithMipMaps(png)), $"conversions, {name}: an encode that fails its check leaves it uncompressed ({kept})");
        made = calls.Count;
        kept = await Make(build, png, TextureCompression.Auto, cache, null, Checked(calls, ruins: true));
        Require(kept.Is(PlainWithMipMaps(png)) && calls.Count == made, $"conversions, {name}: and the cache keeps that answer ({kept})");

        TexConvert throws = (_, _, _, _) => throw new InvalidOperationException("no answer");
        var failed = await Make(build, png, TextureCompression.Auto, Cache(), null, throws);
        Require(failed.Is(plainBytes), $"conversions, {name}: nor does one Penumbra can't encode ({failed})");

        var decoded = await Make(build, tga, TextureCompression.Auto, Cache(), null, Checked(calls));
        Require(decoded.Is(EncodedBytes(png)), $"conversions, {name}: Auto takes a TGA too ({decoded})");
        var uncached = await Make(build, png, TextureCompression.Auto, string.Empty, null, Checked(calls));
        Require(uncached.Is(EncodedBytes(png)), $"conversions, {name}: and works with no cache folder ({uncached})");
    }

    /// <summary> A .tex is taken as it is, or written at another format. </summary>
    private static async Task FromTex(bool build, string tex, byte[] bc3)
    {
        var name = build ? "build" : "save";
        var cache = Cache();
        var calls = new List<string>();
        foreach (var compression in new[] { TextureCompression.Auto, TextureCompression.Bc3 })
        {
            var copied = await Make(build, tex, compression, cache, Native(calls), Checked(calls));
            Require(copied.Is(bc3) && calls.Count == 0 && Keys(cache).Length == 0, $"conversions, {name}: a .tex at {compression} is copied ({copied})");
        }
        var first = await Make(build, tex, TextureCompression.Bc7, cache, Native(calls));
        Require(first.Bytes is { } bytes && BitConverter.ToUInt32(bytes, 4) == 0x6432 && calls.SequenceEqual([".png Bc7"]),
            $"conversions, {name}: a .tex at another format is decoded and compressed ({first}; {string.Join(", ", calls)})");
        var second = await Make(build, tex, TextureCompression.Bc7, cache, Native(calls));
        Require(second.Is(first.Bytes!) && calls.Count == 1, $"conversions, {name}: once ({second})");
    }

    /// <summary> What can't be made fails; a converter that throws, or was stopped, ends the whole run. </summary>
    private static async Task Failures(bool build, string tex, string png)
    {
        var name = build ? "build" : "save";
        string Broken(string file, byte[] bytes)
        {
            var path = Path.Combine(_root, file);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var notTex = Broken("not.tex", [1, 2, 3, 4]);
        var cut = Broken("cut.tex", File.ReadAllBytes(tex)[..100]);
        var notTga = Broken("not.tga", [1, 2, 3, 4]);
        var notPng = Broken("not.png", [1, 2, 3, 4]);
        var huge = File.ReadAllBytes(tex)[..80];
        BitConverter.TryWriteBytes(huge.AsSpan(8, 2), (ushort)12000);
        var tooBig = Broken("huge.tex", huge);

        foreach (var compression in new[] { TextureCompression.Auto, TextureCompression.Bc7 })
        {
            async Task Fails(string source)
            {
                var made = await Make(build, source, compression, Cache(), Native([]), Checked([]));
                Require(made is { Bytes: null, Fatal: null }, $"conversions, {name}: {Path.GetFileName(source)} at {compression} fails on its own ({made})");
            }
            await Fails(notTex);
            await Fails(notTga);
            await Fails(notPng);
            await Fails(tooBig);
            if (compression != TextureCompression.Auto)
                await Fails(cut);
        }

        TextureConversion full = (_, _, _, _) => throw new IOException("the drive is full");
        var ended = await Make(build, png, TextureCompression.Bc7, Cache(), full);
        Require(ended.Fatal is not null, $"conversions, {name}: a converter that throws over an image ends the run ({ended})");
        var recompress = await Make(build, tex, TextureCompression.Bc7, Cache(), full);
        Require(recompress is { Bytes: null, Fatal: null },
            $"conversions, {name}: over a .tex it fails that texture ({recompress})");
        TextureConversion stopped = (_, _, _, _) => throw new OperationCanceledException();
        foreach (var source in new[] { png, tex })
            Require((await Make(build, source, TextureCompression.Bc7, Cache(), stopped)).Cancelled, $"conversions, {name}: a conversion that was stopped stops the run ({Path.GetFileName(source)})");
        TexConvert stoppedCheck = (_, _, _, _) => throw new OperationCanceledException();
        Require((await Make(build, png, TextureCompression.Auto, Cache(), null, stoppedCheck)).Cancelled, $"conversions, {name}: Auto's too");
    }

    /// <summary> An image saved again while it is being decoded: the older pixels aren't kept as the newer file's. </summary>
    private static async Task SavedDuringTheRun(bool build)
    {
        TextureConversion plain = (input, _, output, _) =>
        {
            File.WriteAllBytes(output, OwnBytes(input, TextureCompression.None));
            return null;
        };
        foreach (var kind in new[] { ".tga", ".tex" })
        {
            string Version(int seed)
            {
                var pixels = new byte[1024 * 1024 * 4];
                new Random(seed).NextBytes(pixels);
                using var image = Image.LoadPixelData<Rgba32>(pixels, 1024, 1024);
                var path = Path.Combine(_root, $"during {seed}{kind}");
                if (kind == ".tga")
                {
                    image.SaveAsTga(path);
                    return path;
                }
                var png = Path.Combine(_root, "during.png");
                image.SaveAsPng(png);
                File.WriteAllBytes(path, OwnBytes(png, TextureCompression.None));
                return path;
            }
            var (source, newer) = (Version(1), Version(2));
            var cache = Cache();
            var saved = new TaskCompletionSource();
            using (var watcher = new FileSystemWatcher(Path.GetTempPath(), "*.png"))
            {
                // The PNG it is decoded into shows up once the source is read.
                watcher.Created += (_, _) =>
                {
                    try { File.Copy(newer, source, true); saved.TrySetResult(); }
                    catch (Exception e) { saved.TrySetException(e); }
                };
                watcher.EnableRaisingEvents = true;
                await Make(build, source, TextureCompression.Bc7, cache, plain);
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            var next = await Make(build, source, TextureCompression.Bc7, cache, plain);
            var expected = await Make(build, newer, TextureCompression.Bc7, Cache(), plain);
            Require(next.Bytes is { } bytes && bytes.AsSpan().SequenceEqual(expected.Bytes),
                $"conversions, {(build ? "build" : "save")}: a {kind} saved again while it was converted is converted again ({next})");
        }
    }

    /// <summary> What a build converted, a save takes from the cache, and the other way round. </summary>
    private static async Task OneCacheForBoth(string png)
    {
        foreach (var build in new[] { true, false })
        {
            var cache = Cache();
            var calls = new List<string>();
            await Make(build, png, TextureCompression.Bc7, cache, Native(calls));
            var other = await Make(!build, png, TextureCompression.Bc7, cache, Native(calls));
            Require(calls.Count == 1 && other.Bytes!.AsSpan().SequenceEqual(NativeBytes(png)),
                $"conversions: a {(build ? "build's" : "save's")} texture serves the other from the cache ({other})");
        }
    }

    /// <summary> The names of the cache's files and what the ledger says a file was asked for as: changing either would convert every texture again. </summary>
    private static async Task KeysAndIntents(string png, string tex)
    {
        var uses = AutoCompression.UsesFor(GamePath, png);
        var mips = MipChain.KeyOf(uses);
        object[] asked = mips.Length > 0 ? [TextureCompression.Bc7, mips] : [TextureCompression.Bc7];
        async Task Kept(string source, TextureCompression compression, TextureConversion? convert, TexConvert? check, string key, string intent, string name)
        {
            var cache = Cache();
            var made = await Make(false, source, compression, cache, convert, check);
            Require(Keys(cache).SequenceEqual([key]) && made.Intent == intent, $"conversions: the cache key and the intent of {name} ({string.Join(", ", Keys(cache))}; {made.Intent})");
        }
        await Kept(png, TextureCompression.Bc7, Native([]), null, TextureCache.KeyFor(png, TextureCompression.Bc7, "penumbra" + mips), $"tex:{TextureCache.KeyFor(png, asked)}", "Penumbra's BC7");
        await Kept(png, TextureCompression.Bc7, null, null, TextureCache.KeyFor(png, TextureCompression.Bc7, "managed"), $"tex:{TextureCache.KeyFor(png, asked)}", "a BC7 made here");
        await Kept(png, TextureCompression.None, Native([]), null, TextureCache.KeyFor(png, TextureCompression.None, "managed"), $"tex:{TextureCache.KeyFor(png, TextureCompression.None)}", "an uncompressed one");
        await Kept(png, TextureCompression.Auto, null, Checked([]), TextureCache.KeyFor(png, TextureCompression.Auto, AutoCompression.KeyOf(uses)),
            $"tex:{TextureCache.KeyFor(png, TextureCompression.Auto, AutoCompression.KeyOf(uses))}", "Auto");
        await Kept(png, TextureCompression.Auto, null, null, TextureCache.KeyFor(png, TextureCompression.None, "managed"),
            $"tex:{TextureCache.KeyFor(png, TextureCompression.Auto, AutoCompression.KeyOf(uses))}#unchecked", "Auto without Penumbra");
        await Kept(tex, TextureCompression.Bc7, Native([]), null, TextureCache.KeyFor(tex, TextureCompression.Bc7, "penumbra" + mips), $"retex:{TextureCache.KeyFor(tex, asked)}", "a .tex at BC7");

        // A placeholder, which has no source.
        var slot = new TextureSlot { Type = TextureType.Normal, UseWhiteDummy = true };
        foreach (var build in new[] { true, false })
        {
            var cache = Cache();
            var made = await Make(build, string.Empty, TextureCompression.Auto, cache, null, null, slot);
            var again = await Make(build, string.Empty, TextureCompression.Auto, cache, null, null, slot);
            Require(Keys(cache).SequenceEqual([BuildPaths.PlaceholderKey(slot)]) && again.Is(made.Bytes!)
                    && made.Intent == (build ? null : $"dummy:{BuildPaths.PlaceholderKey(slot)}"),
                $"conversions, {(build ? "build" : "save")}: a placeholder is kept under its own key ({made})");
        }
    }

    /// <summary> A save that wrote Auto's texture without a check makes it again once Penumbra is there, and only then. </summary>
    private static async Task UncheckedIsTriedAgain(string png)
    {
        var cache = Cache();
        var calls = new List<string>();
        var mod = NewMod();
        var replacement = new ResourceReplacement { GamePath = GamePath, SourcePath = png, IsNew = true, Compression = TextureCompression.Auto };
        TexConvert throws = (_, _, _, _) => throw new InvalidOperationException("no answer");
        var failed = await Save(mod, cache, null, throws, replacement);
        Require(failed.Intent?.EndsWith("#unchecked", StringComparison.Ordinal) == true, $"conversions: an Auto texture Penumbra failed on is noted as unchecked ({failed})");
        var made = await Save(mod, cache, null, Checked(calls), replacement);
        Require(made.Is(EncodedBytes(png)) && made.Intent?.Contains('#') == false && calls.Count > 0, $"conversions: the next save encodes it ({made})");
        var count = calls.Count;
        await Save(mod, Cache(), null, Checked(calls), replacement);
        Require(calls.Count == count, "conversions: the one after leaves it alone");
    }

    /// <summary>
    /// A normal with holes in its opacity, on materials that cut it out or blend it: a save judges it and makes its mipmaps by the material's
    /// preset, as a build does. The cache key says how it was read.
    /// </summary>
    private static async Task SaveReadsTheMaterialAsABuild()
    {
        var plugin = Path.Combine(AppContext.BaseDirectory, "Studio");
        var lace = Path.Combine(_root, "lace_n.png");
        using (var image = new Image<Rgba32>(128, 128))
        {
            for (var y = 0; y < 128; y++)
            for (var x = 0; x < 128; x++)
                image[x, y] = new Rgba32(128, 128, (byte)(x % 4 == 0 || y % 4 == 0 ? 255 : 0), 255);
            image.SaveAsPng(lace);
        }
        var laceTex = Path.Combine(_root, "lace_n.tex");
        File.WriteAllBytes(laceTex, OwnBytes(lace, TextureCompression.Bc3));
        var subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Ring Mod Top", ModelId = 6000, Slot = EquipSlot.Body });
        var hyur = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var group = new PackGroup { Name = "Lace", Options = { new PackOption { Name = "Holes", Key = "lace_n" } } };

        foreach (var (shader, translucent) in new[] { (ShaderType.Character, false), (ShaderType.Character, true), (ShaderType.CharacterLegacy, false), (ShaderType.Hair, false) })
        foreach (var (type, source, compression, variants) in new[]
                 {
                     (TextureType.Normal, lace, TextureCompression.Auto, false), (TextureType.Normal, lace, TextureCompression.Bc7, false),
                     (TextureType.Normal, laceTex, TextureCompression.Bc7, false), (TextureType.Normal, lace, TextureCompression.Auto, true),
                     (TextureType.Mask, lace, TextureCompression.Auto, false), (TextureType.Index, lace, TextureCompression.Bc7, false),
                 })
        {
            var what = $"{shader}{(translucent ? ", translucent" : string.Empty)}, {type}: {Path.GetFileName(source)} at {compression}{(variants ? " as a variant" : string.Empty)}";
            var material = new MaterialSetup { Name = "mt_c0101e6000_top_a", ShaderType = shader, Translucent = translucent, Option = PackPlace.Default };
            var slot = new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), Compression = compression, Option = PackPlace.Default };
            if (variants)
                (slot.UseVariants, slot.VariantGroup, slot.VariantPaths) = (true, group.Id, [source]);
            else
                slot.SourcePath = source;
            material.Textures.Add(slot);
            var item = new ItemBuildRequest
            {
                Subject = subject, Models = [], Materials = [material], ModelMaterialSlots = [new() { MaterialIndex = 0 }], NativeRaces = [hyur],
                MaterialRaces = [hyur], MaterialRaceByModel = new Dictionary<string, RaceGender> { [hyur.RaceCode] = hyur },
            };

            var (built, saved) = (Cache(), Cache());
            var build = await new BuildJob(new BuildRequest
            {
                ModRoot = Path.Combine(_root, "Mods"), ModName = $"Read {++_mods}", PluginDirectory = plugin, CacheDirectory = built, Meta = new ModMetaInfo(),
                ConvertTexture = Native([]), CheckTexture = Checked([]), Items = [item], Groups = [group],
            }).Task;
            Require(build.FatalError is null && build.Failed == 0, $"conversions, {what}: built ({build.FatalError})");

            var preset = MtrlReader.Read(File.ReadAllBytes(Path.Combine(plugin, MaterialPresetLibrary.FindPresetPath(material)!)));
            var recipes = LiveCompiler.Compile(item, new LiveCompileInputs
            {
                OptionOf = _ => OptionRef.Default, PresetPath = MaterialPresetLibrary.FindPresetPath, PresetTemplate = _ => preset,
                VariantOptions = new Dictionary<string, OptionRef>(StringComparer.OrdinalIgnoreCase) { [source] = OptionRef.Default },
            }).Files.Values.Where(r => r.Authored is null).ToList();
            var mod = NewMod();
            var save = await new WriteJob(new WriteRequest
            {
                ModPath = mod, ModFolderName = Path.GetFileName(mod), Meta = PenumbraModMeta.Load(mod), PreviousLedger = new WriteLedger(), Sidecar = new StudioProject(),
                CreatedHere = true, PluginDirectory = plugin, CacheDirectory = saved, ConvertTexture = Native([]), CheckTexture = Checked([]), Replacements = recipes,
            }).Task;
            Require(save.FatalError is null && recipes.Count == 1, $"conversions, {what}: saved ({save.FatalError}; {recipes.Count})");
            Require(Keys(built).Length > 0 && Keys(saved).SequenceEqual(Keys(built)),
                $"conversions, {what}: a save keeps the texture under the build's key ({string.Join(", ", Keys(saved))}; {string.Join(", ", Keys(built))})");
            byte[]? Texture(string folder) => PenumbraModMeta.Load(folder).AllFiles().Where(f => f.GamePath.EndsWith(".tex", StringComparison.Ordinal))
                .Select(f => File.ReadAllBytes(PathNormalizer.ToDiskPath(folder, f.RelPath))).FirstOrDefault();
            Require(Texture(mod) is { } ours && Texture(Path.Combine(_root, "Mods", $"Read {_mods - 1}")) is { } theirs && ours.AsSpan().SequenceEqual(theirs),
                $"conversions, {what}: and writes the same file");
        }
    }

    // ---- What makes them ------------------------------------------------------------------------------

    private sealed record Made(byte[]? Bytes, string Detail, string? Intent, string? Fatal, bool Cancelled)
    {
        public bool Is(byte[] bytes) => Bytes is not null && Bytes.AsSpan().SequenceEqual(bytes);
        public override string ToString() => $"{Bytes?.Length} bytes, \"{Detail}\"{(Fatal is null ? string.Empty : $", ended: {Fatal}")}{(Cancelled ? ", cancelled" : string.Empty)}";
    }

    /// <summary> One texture through a build of its own, or through a save into a mod of its own. </summary>
    private static async Task<Made> Make(bool build, string source, TextureCompression compression, string cache, TextureConversion? convert, TexConvert? check = null, TextureSlot? slot = null)
    {
        if (!build)
        {
            return await Save(NewMod(), cache, convert, check, new ResourceReplacement
            {
                GamePath = GamePath, SourcePath = source, IsNew = true, Compression = compression,
                Generated = slot is null ? null : new GeneratedFile { Kind = GeneratedKind.Texture, Slot = slot.Clone(), Shader = ShaderType.Character },
            });
        }

        var name = $"Build {++_mods}";
        var material = new MaterialSetup { Name = "mt_c0101e6000_top_a" };
        material.Textures.Add(slot?.Clone() ?? new TextureSlot { Type = TextureType.Diffuse, SourcePath = source, Compression = compression });
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot         = Path.Combine(_root, "Mods"),
            ModName         = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory  = cache,
            Meta            = new ModMetaInfo(),
            ConvertTexture  = convert,
            CheckTexture    = check,
            Items           =
            [
                new()
                {
                    Subject            = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Ring Mod Top", ModelId = 6000, Slot = EquipSlot.Body }),
                    Models             = [],
                    Materials          = [material],
                    ModelMaterialSlots = [],
                    NativeRaces        = [new(PlayerRace.Midlander, PlayerGender.Male)],
                },
            ],
        }).Task;
        var entry = report.Entries.FirstOrDefault(e => e.Category == BuildCategory.Texture);
        var mod = Path.Combine(_root, "Mods", name);
        var file = report.FatalError is null && !report.Cancelled ? PenumbraModMeta.Load(mod).AllFiles().FirstOrDefault(f => f.GamePath == entry?.GamePath) : null;
        return new Made(file is null ? null : File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, file.RelPath)), entry?.Detail ?? string.Empty, null, report.FatalError, report.Cancelled);
    }

    private static async Task<Made> Save(string mod, string cache, TextureConversion? convert, TexConvert? check, ResourceReplacement replacement)
    {
        var report = await new WriteJob(new WriteRequest
        {
            ModPath         = mod,
            ModFolderName   = Path.GetFileName(mod),
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory  = cache,
            ConvertTexture  = convert,
            CheckTexture    = check,
            Replacements    = [replacement.Clone()],
        }).Task;
        var detail = report.Entries.FirstOrDefault(e => e.GamePath == GamePath)?.Detail ?? string.Empty;
        var file = Path.Combine(mod, GamePath.Replace('/', Path.DirectorySeparatorChar));
        return new Made(File.Exists(file) ? File.ReadAllBytes(file) : null, detail, StudioProjectStore.LoadLedger(mod)?.Files.FirstOrDefault(f => f.GamePath == GamePath)?.Intent,
            report.FatalError, report.Cancelled);
    }

    /// <summary> Penumbra's converter for a picked format: the encoder's bytes with the last one turned, to tell them from this plugin's own. </summary>
    private static TextureConversion Native(List<string> calls) => (input, compression, output, _) =>
    {
        calls.Add($"{Path.GetExtension(input)} {compression}");
        if (!TextureConverter.Convert(input, compression, out var tex, out var problem))
            return problem;
        tex[^1] ^= 0xFF;
        File.WriteAllBytes(output, tex);
        return null;
    };

    /// <summary> Penumbra's converter for Auto, between images and .tex files. </summary>
    /// <param name="ruins"> Its compressed textures come out far from the image. </param>
    private static TexConvert Checked(List<string> calls, bool ruins = false) => (input, output, type, _) =>
    {
        calls.Add(type.ToString());
        var compression = type switch { PenumbraType.Bc7Tex => TextureCompression.Bc7, PenumbraType.Bc5Tex => TextureCompression.Bc5, _ => TextureCompression.None };
        string? decoded = null;
        if (TextureSources.IsTex(input))
            input = decoded = TextureSources.DecodeTexToPng(input, out var unread) ?? throw new InvalidDataException(unread);
        try
        {
            if (ruins && compression != TextureCompression.None)
            {
                using var black = new Image<Rgba32>(128, 128, new Rgba32(0, 0, 0, 255));
                black.SaveAsPng(input);
            }
            File.WriteAllBytes(output, compression == TextureCompression.None ? PlainWithMipMaps(input) : OwnBytes(input, compression));
        }
        finally
        {
            if (decoded is not null)
                File.Delete(decoded);
        }
        return Task.CompletedTask;
    };

    private static byte[] OwnBytes(string image, TextureCompression compression)
        => TextureConverter.Convert(image, compression, out var tex, out var problem) ? tex : throw new InvalidDataException(problem);

    /// <summary> What <see cref="Checked"/> makes of an image before it is encoded. </summary>
    private static byte[] PlainWithMipMaps(string path)
    {
        using var image = Image.Load<Bgra32>(path);
        var bgra = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(bgra);
        return InstantEdit.Services.TextureFiles.BgraTexWithMips(bgra, image.Width, image.Height);
    }

    private static byte[] NativeBytes(string image)
    {
        var tex = OwnBytes(image, TextureCompression.Bc7);
        tex[^1] ^= 0xFF;
        return tex;
    }

    /// <summary> What <see cref="Checked"/> encodes. </summary>
    private static byte[] EncodedBytes(string image) => OwnBytes(image, TextureCompression.Bc7);

    private static string SaveImage(string name)
    {
        var path = Path.Combine(_root, name);
        using var image = new Image<Rgba32>(128, 128);
        for (var y = 0; y < 128; y++)
        for (var x = 0; x < 128; x++)
            image[x, y] = new Rgba32((byte)(x * 2), (byte)(y * 2), 90, 255);
        image.Save(path);
        return path;
    }

    private static string Cache() => Path.Combine(_root, $"Cache {++_mods}");

    private static string[] Keys(string cache)
        => Directory.Exists(cache) ? Directory.EnumerateFiles(cache).Select(file => Path.GetFileNameWithoutExtension(file)).Order(StringComparer.Ordinal).ToArray() : [];

    private static string NewMod()
    {
        var mod = Path.Combine(_root, "Mods", $"Ring Mod {++_mods}");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = Guid.NewGuid(),
            ["Name"]        = Path.GetFileName(mod),
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject() },
            ["Groups"]      = new JsonArray(),
        }.ToJsonString());
        return mod;
    }
}
