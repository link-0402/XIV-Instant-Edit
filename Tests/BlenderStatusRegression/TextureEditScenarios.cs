using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.TextureEditor;
using InstantEdit.TestSupport;
using Lumina.Data.Files;
using Penumbra.Api.Enums;

internal static partial class TextureEditScenarios
{
    private static void Check(bool condition, string message) => Assertions.Require(condition, "texture: " + message);
    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { Check(true, message); return; }
        catch (Exception e) { Assertions.Fail($"Expected rejection: texture: {message} (threw {e.GetType().Name}: {e.Message})"); return; }
        Assertions.Fail("Expected rejection: texture: " + message);
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-textures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var (format, target) in new[]
            {
                (TexFile.TextureFormat.BC1, TextureType.Bc1Tex), (TexFile.TextureFormat.BC3, TextureType.Bc3Tex),
                (TexFile.TextureFormat.BC4, TextureType.Bc4Tex), (TexFile.TextureFormat.BC5, TextureType.Bc5Tex),
                (TexFile.TextureFormat.BC7, TextureType.Bc7Tex), (TexFile.TextureFormat.B8G8R8A8, TextureType.RgbaTex),
            })
            {
                var bytes = Tex((uint)format, 8, 8, 4, 42);
                Check(TextureFiles.ReadTex(bytes).Mips == 4 && TextureFiles.OutputType((uint)format) == target, $"{format} maps to an explicit encoder");
                Reject(() => TextureFiles.ReadTex(bytes[..^1]), $"truncated {format} mip chain rejected");
                // Only the encode depends on the format, so a compressed and an uncompressed one stand for the rest of the round trip.
                if (format is TexFile.TextureFormat.BC7 or TexFile.TextureFormat.B8G8R8A8)
                    await RoundTripAsync(Path.Combine(root, format.ToString()), (uint)format, target);
                else
                    await SaveKeepsFormatAsync(Path.Combine(root, format.ToString()), (uint)format, target);
            }
            Reject(() => TextureFiles.ReadTex(Tex((uint)TexFile.TextureFormat.BC2, 8, 8, 1, 0)), "BC2 is rejected instead of changing compression");
            var invalid = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 1, 0);
            invalid[3] = 0x02;
            Reject(() => TextureFiles.ReadTex(invalid), "cube/volume layouts rejected");
            var tga = Tga(8, 8, 24);
            TextureFiles.ValidateTga(tga, 8, 8);
            var rle = new byte[23];
            tga.AsSpan(0, 18).CopyTo(rle);
            rle[2] = 10; rle[18] = 0xbf;
            TextureFiles.ValidateTga(rle, 8, 8);
            Reject(() => TextureFiles.ValidateTga(rle[..^1], 8, 8), "truncated RLE rejected");
            rle[18] = 0xff;
            Reject(() => TextureFiles.ValidateTga(rle, 8, 8), "RLE overrun rejected");
            tga[17] = 0x20;
            Reject(() => TextureFiles.ValidateTga(tga, 8, 8), "missing alpha descriptor rejected");
            tga[17] = 0x28; tga[16] = 24;
            Reject(() => TextureFiles.ValidateTga(tga, 8, 8), "24-bit TGA rejected");
            Reject(() => TextureFiles.ValidateTga(Tga(4, 8, 1), 8, 8), "initial conversion must match the captured size");
            Check(TextureFiles.ValidateTga(Tga(4, 12, 1)) == (4, 12), "resized TGA saves report their dimensions");
            Reject(() => TextureFiles.ValidateTga(Tga(0, 8, 1)), "zero-width TGA rejected");
            Check(TextureFiles.SizeProblem(4, 8192) == "" && TextureFiles.SizeProblem(1024, 16) == "" &&
                  TextureFiles.SizeProblem(4, 12) == "" && TextureFiles.SizeProblem(3840, 2160) == "" &&
                  TextureFiles.SizeProblem(6, 8).Length > 0 && TextureFiles.SizeProblem(5, 12).Length > 0 && TextureFiles.SizeProblem(2, 2).Length > 0 &&
                  TextureFiles.SizeProblem(8196, 16).Length > 0 && TextureFiles.SizeProblem(16384, 16).Length > 0,
                "new textures must have sides that are a multiple of 4, up to 8192");
            var rgba = Tex((uint)TexFile.TextureFormat.B8G8R8A8, 8, 8, 1, 0);
            var hash = TextureFiles.PixelHash(rgba);
            rgba[80] = 123; // RGB under alpha zero must participate in no-op detection.
            Check(hash != TextureFiles.PixelHash(rgba), "hidden RGB participates in pixel hashing");
            Check(TextureFiles.PixelHash(Tex((uint)TexFile.TextureFormat.B8G8R8A8, 4, 16, 1, 0)) != hash,
                "same-area resizes with identical bytes still count as changed pixels");
            var namedSession = new TextureEditSession
            {
                CacheRoot = root,
                GamePath = "chara/equipment/e0001/texture/c0101e0001_top_d.tex",
            };
            Check(Path.GetFileName(namedSession.WorkingFile) == "c0101e0001_top_d.tga",
                "working TGA keeps the original texture filename");
            await SessionFailuresAsync(Path.Combine(root, "failures"));
            await ResizeAndEncodingAsync(Path.Combine(root, "resize"));
            WithoutMipmaps();
            await KeepsUntouchedBlocksAsync(Path.Combine(root, "keeps-blocks"));
            await EditorKeepsUntouchedBlocksAsync(Path.Combine(root, "editor-keeps-blocks"));
            MissingActorWarning();
            await IndexMipmapsAsync(Path.Combine(root, "index-mipmaps"));
            await VersionsAsync(Path.Combine(root, "versions"));
            await HistoryAsync(Path.Combine(root, "history"));
            WriteChains(Path.Combine(root, "write-chains"));
            await OwnWritesAsync(Path.Combine(root, "own-writes"));
            await IncompleteSessionAsync(Path.Combine(root, "incomplete"));
            await VanillaAsync(Path.Combine(root, "vanilla"));
            await VariantsAsync(Path.Combine(root, "variants"));
            await VanillaVariantAsync(Path.Combine(root, "vanilla-variant"));
            await OwnOptionVariantAsync(Path.Combine(root, "own-option-variant"));
            await MultiPathOwnOptionVariantAsync(Path.Combine(root, "multi-path-own-option-variant"));
            await WatcherAsync(Path.Combine(root, "watcher"));
            await UnchangedFilesAsync(Path.Combine(root, "unchanged"));
            await RestartAsync(Path.Combine(root, "restart"));
            await UnloadableEntryAsync(Path.Combine(root, "unloadable-entry"));
            await MetadataRewritesAsync(Path.Combine(root, "metadata"));
            await WaitingAsync(Path.Combine(root, "waiting"));
            await WaitingRetriesAsync(Path.Combine(root, "waiting-retries"));
            await UnlistedModPauseAsync(Path.Combine(root, "unlisted-mod"));
            await CacheCleanupAsync(Path.Combine(root, "cache-cleanup"));
            await DiscardAllAsync(Path.Combine(root, "discard-all"));
            await SharedTexturesAsync(Path.Combine(root, "shared"));
            AtomicReplacement(Path.Combine(root, "atomic"));
            await PainterBatchAsync(Path.Combine(root, "painter"));
            PainterJobMod(Path.Combine(root, "painter-mod"));
            await PainterDiscardWaitsAsync(Path.Combine(root, "painter-discard"));
            await PainterSendKeepsUnsavedEditsOutAsync(Path.Combine(root, "painter-unsaved"));
            await PainterRefusedSendAsync(Path.Combine(root, "painter-refused"));
            await PainterUnpaintedTextureAsync(Path.Combine(root, "painter-unpainted"));
            await PainterResizedTextureAsync(Path.Combine(root, "painter-resized"));
            await PainterSmallTextureAsync(Path.Combine(root, "painter-small"));
            await PainterSavedUvsAsync(Path.Combine(root, "painter-uvs"));
            await StuckConversionAsync(Path.Combine(root, "stuck-conversion"));
            await MisplacedMipsAsync(Path.Combine(root, "misplaced-mips"));
            await RestoredImageAgainAsync(Path.Combine(root, "restored-again"));
            await RestoredEditorSaveAsync(Path.Combine(root, "restored-editor"));
            await DroppedImageAsync(Path.Combine(root, "dropped"));
            await DroppedVanillaImageAsync(Path.Combine(root, "dropped-vanilla"));
            await CopiedTextureAsync(Path.Combine(root, "copied"));
            await ResizedAndDummyTextureAsync(Path.Combine(root, "resized"));
            await DuplicateIntoModAsync(Path.Combine(root, "duplicate"));
            await ClaimIsExclusiveAndInMemoryAsync(Path.Combine(root, "claim"));
            await ClaimedSessionIgnoresWatcherAsync(Path.Combine(root, "claim-watcher"));
            await EditorSaveCommitsOnceAsync(Path.Combine(root, "editor-save"));
            await EditorFailedSaveNotRetriedAsync(Path.Combine(root, "editor-failed-save"));
            await EditorSaveVariantAsync(Path.Combine(root, "editor-variant"));
            await ClaimedRefusesSessionActionsAsync(Path.Combine(root, "claim-refuses"));
            await ClaimedRefusesStartWithEditorAsync(Path.Combine(root, "claim-start"));
            await DiscardAllKeepsClaimedAsync(Path.Combine(root, "claim-discard-all"));
            await CleanupKeepsClaimedAsync(Path.Combine(root, "claim-cleanup"));
            await LayersReopenAsync(Path.Combine(root, "layers"));
            await LayersOfAnotherFileAsync(Path.Combine(root, "layers-other-file"));
            await LayersDamagedAsync(Path.Combine(root, "layers-damaged"));
            await LayersNotKeptAsync(Path.Combine(root, "layers-not-kept"));
            await LayersOutsideEditAsync(Path.Combine(root, "layers-outside-edit"));
            await LayersOwnWriteAsync(Path.Combine(root, "layers-own-write"));
            await LayersVariantAsync(Path.Combine(root, "layers-variant"));
            await LayersVanillaAsync(Path.Combine(root, "layers-vanilla"));
            await LayersConvertedAsync(Path.Combine(root, "layers-converted"));
            await LayersOffFrameworkThreadAsync(Path.Combine(root, "layers-framework-thread"));
            await LayersOverPutBackFileAsync(Path.Combine(root, "layers-put-back"));
            await LayersWithoutChangeAsync(Path.Combine(root, "layers-without-change"));
            await LayersLosslessAsync(Path.Combine(root, "layers-lossless"));
            await LayersOfCapturedFileAsync(Path.Combine(root, "layers-captured"));
            ProjectRoundTrip(Path.Combine(root, "project-round-trip"));
            ProjectLifetime(Path.Combine(root, "project-lifetime"));
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid test root.");
            Directory.Delete(root, true);
        }
    }

    private static void AtomicReplacement(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var target = f.Backend.Target;
        var original = f.Backend.Original;
        var candidate = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 22);
        var external = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 33);
        var calls = 0;
        Reject(() => TextureFiles.Replace(target, f.Backend.ModRoot, "Files/chara/test.tex", "Mod", candidate,
            TextureFiles.Hash(original), f.Backups, () =>
            {
                if (++calls == 2) File.WriteAllBytes(target, external);
                return true;
            }, CancellationToken.None), "external edit during final save checks is protected");
        Check(File.ReadAllBytes(target).SequenceEqual(external), "failed atomic commit leaves external file intact");
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.tmp").Any(), "failed commits remove staged temporary files");
        File.WriteAllBytes(target, original);
        using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Reject(() => TextureFiles.Replace(target, f.Backend.ModRoot, "Files/chara/test.tex", "Mod", candidate,
                TextureFiles.Hash(original), f.Backups, () => true, CancellationToken.None), "locked destination rejects atomic replacement");
        }
        Check(File.ReadAllBytes(target).SequenceEqual(original), "replacement failure retains original bytes");
        using (var briefly = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _ = Task.Delay(400).ContinueWith(_ => briefly.Dispose());
            TextureFiles.Replace(target, f.Backend.ModRoot, "Files/chara/test.tex", "Mod", candidate,
                TextureFiles.Hash(original), f.Backups, () => true, CancellationToken.None);
        }
        Check(File.ReadAllBytes(target).SequenceEqual(candidate), "a destination that is only briefly open is replaced once it is free");
        File.WriteAllBytes(target, original);
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var bgra = (uint)TexFile.TextureFormat.B8G8R8A8;
        Reject(() => TextureFiles.ValidateOutput(Tex(bc7, 8, 8, 1, 1), bc7, 8, 8, true), "missing generated mipmaps rejected");
        Reject(() => TextureFiles.ValidateOutput(Tex(bgra, 8, 8, 4, 1), bc7, 8, 8, true), "converted output must use the requested encoding");
        Reject(() => TextureFiles.ValidateOutput(Tex(bc7, 8, 8, 4, 1), bc7, 16, 8, true), "converted output must match the saved size");
        TextureFiles.ValidateOutput(Tex(bc7, 8, 8, 1, 1), bc7, 8, 8, false);
        Check(true, "non-mipmapped originals retain a single surface");
        var s = new TextureEditSession { Format = bc7, Width = 8, Height = 8, MipMaps = true };
        TextureFiles.ValidateCommit(Tex(bgra, 16, 4, 1, 1), s);
        Check(true, "an uncompressed save of any supported size can replace a compressed original");
        Reject(() => TextureFiles.ValidateCommit(Tex((uint)TexFile.TextureFormat.BC1, 8, 8, 4, 1), s), "commits cannot switch to another compressed format");
    }

    private static async Task IndexMipmapsAsync(string root)
    {
        // Red 50 rounds to row pair 3: the smaller levels hold that pair's own red, 51, and an ordinary texture's the average.
        foreach (var (path, red) in new[] { ("chara/test_id.tex", 51), ("chara/test_m.tex", 50) })
        {
            using var f = new Fixture(Path.Combine(root, red.ToString()), TextureFiles.Uncompressed);
            await f.Service.StartAsync(f.Request with { GamePath = path }, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 50));
            await f.Service.ProcessPendingAsync(true);
            var saved = File.ReadAllBytes(s.TargetFile);
            Check(TextureFiles.ReadTex(saved).Mips == 4 && saved.AsSpan(80, 256).IndexOfAnyExcept((byte)50) < 0 && saved[80 + 256 + 2] == red && saved[80 + 256] == 50,
                $"a saved {Path.GetFileName(path)} gets mipmaps made for how it is read");
        }
    }

    private static async Task ResizeAndEncodingAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var bgra = (uint)TexFile.TextureFormat.B8G8R8A8;
        using var f = new Fixture(root, bc7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        Check(s.SavedFormat == bc7, "new sessions record the captured format as saved");

        File.WriteAllBytes(s.WorkingFile, Tga(16, 4, 50));
        await f.Service.ProcessPendingAsync(true);
        var header = TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile));
        var resized = TextureFiles.Hash(File.ReadAllBytes(s.TargetFile));
        Check(f.Backend.Commits == 1 && header is { Width: 16, Height: 4 } && header.Format == bc7 &&
              header.Mips == TextureFiles.FullMipCount(16, 4) && f.Service.Sessions.Single() is { Width: 16, Height: 4 },
            "a resized save commits at its new resolution with a regenerated mip chain");

        File.WriteAllBytes(s.WorkingFile, Tga(6, 4, 51));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && TextureFiles.Hash(File.ReadAllBytes(s.TargetFile)) == resized &&
              f.Service.Sessions.Single() is { Width: 16, Height: 4 },
            "a save whose side isn't a multiple of 4 is refused");
        File.WriteAllBytes(s.WorkingFile, Tga(12, 16, 51));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 12, Height: 16 } next && next.Format == bc7,
            "the next save at multiples of 4 commits, compressed");

        await f.Service.RestoreAsync(id);
        Check(TextureFiles.Hash(File.ReadAllBytes(s.TargetFile)) == resized &&
              f.Service.Sessions.Single() is { Paused: true, Width: 16, Height: 4 } restored && restored.SavedFormat == bc7,
            "restoring a backup with a different size and encoding updates the session");
        Check(await f.Service.StartAsync(f.Request, false) == id && !f.Service.Sessions.Single().Paused,
            "opening a paused texture again resumes its session");

        f.Backend.Lossy = true;
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 52));
        await f.Service.ProcessPendingAsync(true);
        header = TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile));
        // Commits: two saves, the restore, then this one.
        Check(f.Backend.Commits == 4 && header.Format == bgra && header.Mips == TextureFiles.FullMipCount(8, 8) &&
              f.Service.Sessions.Single() is { SavedFormat: var kept } && kept == bgra,
            "a save the compression check fails is written uncompressed with its mip chain");
        f.Backend.Lossy = false;
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 53));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 5 && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Format == bc7 &&
              f.Service.Sessions.Single() is { SavedFormat: var passed } && passed == bc7,
            "a save the compression check passes goes back to the captured format");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 53).Concat(new byte[] { 4, 5, 6 }).ToArray());
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 5, "unchanged pixels skip the encode");
        Check(!Directory.Exists(Path.Combine(s.Directory, "compression-work")), "the compression check's work folder is removed after a save");
    }

    private static async Task KeepsUntouchedBlocksAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        using var f = new Fixture(root, bc7);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        // One edited pixel in the last block, and an encoder whose blocks differ a little from the captured ones.
        f.Backend.Convert = (output, write) =>
        {
            write(output);
            var bytes = File.ReadAllBytes(output);
            var name = Path.GetFileName(output);
            if (name is "pixels.tex" or "saved.tex") bytes[80 + 63 * 4] = 14;
            if (name == "compressed.tex") bytes.AsSpan(80).Fill(13);
            File.WriteAllBytes(output, bytes);
            return Task.CompletedTask;
        };
        var tga = Tga(8, 8, 12);
        tga[^4] = 14;
        File.WriteAllBytes(s.WorkingFile, tga);
        await f.Service.ProcessPendingAsync(true);
        var saved = File.ReadAllBytes(s.TargetFile);
        Check(f.Backend.Commits == 1 && TextureFiles.ReadTex(saved) is { Mips: 4 } header && header.Format == bc7 &&
              saved.AsSpan(80, 48).IndexOfAnyExcept((byte)12) < 0,
            "a small edit keeps the captured texture's own blocks where it didn't reach");
        Check(saved.AsSpan(80 + 48, 16).IndexOfAnyExcept((byte)13) < 0 && saved.AsSpan(80 + 64).IndexOfAnyExcept((byte)13) < 0,
            "and compresses the edited block and the smaller sizes that show it again");
        Check(Directory.GetFiles(s.Directory, "*.tex").All(file => Path.GetFileName(file) is "original.tex" or "pixels.tex"),
            "the copy without mipmaps that Penumbra converted is gone");

        // Penumbra's converter throws plain exceptions: keeping the blocks is extra, so the save still goes through.
        var writes = f.Backend.Convert;
        f.Backend.Convert = (output, write) => Path.GetFileName(output) == "captured.tex" ? Task.FromException(new Exception("Simulated Penumbra failure")) : writes(output, write);
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 40));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).AsSpan(80).IndexOfAnyExcept((byte)13) < 0,
            "a save goes through when the captured texture can't be decoded");
    }

    private static void WithoutMipmaps()
    {
        foreach (var format in new[] { TexFile.TextureFormat.BC1, TexFile.TextureFormat.BC5, TexFile.TextureFormat.BC7, TexFile.TextureFormat.B8G8R8A8 })
        {
            var full = Tex((uint)format, 16, 8, 5, 7);
            var single = TextureFiles.WithoutMips(full)!;
            var header = TextureFiles.ReadTex(single);
            Check(header.Mips == 1 && header.Width == 16 && header.Height == 8 && header.Format == (uint)format &&
                  single.Length == Tex((uint)format, 16, 8, 1, 7).Length && single.AsSpan(80).SequenceEqual(full.AsSpan(80, single.Length - 80)),
                $"a {format} texture without its mipmaps keeps its first level");
        }
        Check(TextureFiles.WithoutMips(Tex((uint)TexFile.TextureFormat.BC7, 16, 8, 1, 7)) is null && TextureFiles.WithoutMips(Tga(8, 8, 1)) is null,
            "one that has none, or no TEX, is taken as it is");
        // Penumbra counts the offsets, not what the header says.
        var claimsOne = Tex((uint)TexFile.TextureFormat.BC7, 16, 8, 5, 7);
        claimsOne[14] = 1;
        Check(TextureFiles.WithoutMips(claimsOne) is { } alone && alone.AsSpan(32, 48).IndexOfAnyExcept((byte)0) < 0 && TextureFiles.ReadTex(alone).Mips == 1,
            "a header that says one level, with offsets for more, loses those offsets");
    }

    /// <summary> The Texture Editor's decoder rounds BC1 and BC3 colours otherwise than Penumbra's: that isn't an edit either. </summary>
    private static async Task EditorKeepsUntouchedBlocksAsync(string root)
    {
        foreach (var format in new[] { (uint)TexFile.TextureFormat.BC1, (uint)TexFile.TextureFormat.BC3 })
        {
            var original = Tex(format, 8, 8, 4, 0);
            new Random(9).NextBytes(original.AsSpan(80));
            using var f = new Fixture(Path.Combine(root, format.ToString("X")), format, original: original);
            var id = await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
            // A converter that keeps pixels, decodes the captured file one step off the editor's colours, and encodes to other blocks.
            f.Backend.Convert = (output, write) =>
            {
                write(output);
                byte[] Saved() => File.ReadAllBytes(Path.Combine(s.Directory, "snapshot.tga"))[18..];
                var bytes = File.ReadAllBytes(output);
                switch (Path.GetFileName(output))
                {
                    case "pixels.tex": bytes = TextureFiles.BgraTex(Saved(), 8, 8); break;
                    case "saved.tex" or "check.tex": bytes = TextureFiles.BgraTexWithMips(Saved(), 8, 8); break;
                    case "compressed.tex": bytes.AsSpan(80).Fill(13); break;
                    case "captured.tex":
                        var pixels = (byte[])TextureProjectStore.Decode(original).Pixels.Clone();
                        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2]) = (pixels[i + 2], (byte)(pixels[i + 1] ^ 1), pixels[i]);
                        bytes = TextureFiles.BgraTex(pixels, 8, 8);
                        break;
                }
                File.WriteAllBytes(output, bytes);
                return Task.CompletedTask;
            };
            editor.Paint(7, 7, 200);
            await editor.SaveAsync();
            editor.Close();
            var saved = File.ReadAllBytes(s.TargetFile);
            var block = format == (uint)TexFile.TextureFormat.BC1 ? 8 : 16;
            Check(f.Backend.Commits == 1 && TextureFiles.ReadTex(saved).Format == format && saved.AsSpan(80, block * 3).SequenceEqual(original.AsSpan(80, block * 3)) &&
                  saved.AsSpan(80 + block * 3, block).IndexOfAnyExcept((byte)13) < 0,
                $"a dot in the Texture Editor compresses only the {(block == 8 ? "BC1" : "BC3")} blocks it reached");
        }
    }

    /// <summary> A save warns about a missing actor only when that isn't your character, which every save redraws. </summary>
    private static void MissingActorWarning()
    {
        static TextureEditSession Of(string actor, int? index = 0) => new() { ObjectIndex = index, ActorName = actor, ActorAddress = 1234 };
        Check(!TextureModBackend.WarnsMissingActor(Of("You"), "Firstname Lastname") && !TextureModBackend.WarnsMissingActor(Of("You", 201), null) &&
              !TextureModBackend.WarnsMissingActor(Of("Firstname Lastname"), "Firstname Lastname"),
            "a session of your character from an earlier game start or GPose saves without a missing character warning");
        Check(TextureModBackend.WarnsMissingActor(Of("Partner One"), "Firstname Lastname") && !TextureModBackend.WarnsMissingActor(Of("", null), "Firstname Lastname"),
            "another character that is gone is still warned about, and a session without one never is");
    }

    private static async Task VersionsAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        static string Pixels(byte[] tex) => TextureFiles.Hash(TextureFiles.NormalizeMipOffsets(tex));
        var saves = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, (byte)(60 + i)));
            await f.Service.ProcessPendingAsync(true);
            saves.Add(Pixels(File.ReadAllBytes(s.TargetFile)));
        }
        var versions = f.Service.Sessions.Single().Versions;
        Check(f.Backend.Commits == 6 && versions.Count == TextureEditService.KeptVersions && versions.All(v => v.Saved is not null),
            "the history keeps the last four earlier saves, without the file the first save replaced");
        Check(versions.Select(v => Pixels(File.ReadAllBytes(v.Backup))).SequenceEqual([saves[4], saves[3], saves[2], saves[1]]),
            "the history lists earlier saves newest first");

        await f.Service.RestoreVersionAsync(id, versions[2]);
        var after = f.Service.Sessions.Single();
        Check(Pixels(File.ReadAllBytes(s.TargetFile)) == saves[2] && after.Paused, "restoring a version writes that save and pauses");
        Check(after.Versions.Count == TextureEditService.KeptVersions && Pixels(File.ReadAllBytes(after.Versions[0].Backup)) == saves[5],
            "a restore keeps the save it replaced as the newest version");

        await f.Service.RestoreVersionAsync(id, null);
        Check(Pixels(File.ReadAllBytes(s.TargetFile)) == Pixels(f.Backend.Original), "restoring the original writes the captured texture");

        f.Service.Dispose();
        await f.Service.Completion;
        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        Check(restarted.Sessions.Single().Versions.Select(v => v.Backup).SequenceEqual(f.Service.Sessions.Single().Versions.Select(v => v.Backup)),
            "the history survives a restart");
    }

    /// <summary> Saves and drops add to the session's one history row; undoing the drop and restoring add nothing. </summary>
    private static async Task HistoryAsync(string root)
    {
        var history = new HistoryLog(null);
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, history: history);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var hashes = new List<string> { TextureFiles.Hash(f.Backend.Original) };
        foreach (var value in new byte[] { 70, 71 })
        {
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, value));
            await f.Service.ProcessPendingAsync(true);
            hashes.Add(TextureFiles.Hash(File.ReadAllBytes(s.TargetFile)));
        }
        var images = Path.Combine(root, "images");
        Directory.CreateDirectory(images);
        await f.Service.ReplaceAsync(f.Request, Png(Path.Combine(images, "Blue Top.png"), 8, 8, 72));
        hashes.Add(TextureFiles.Hash(File.ReadAllBytes(s.TargetFile)));
        HistoryEntry Row() => history.Entries.Single();
        var row = Row();
        var target = f.Backups.Describe("Mod", s.RelativePath).Id;
        Check(f.Backend.Commits == 3 && row is { Source: HistorySource.TextureSession, Files.Count: 1, Saves.Count: 3 } &&
              row.Record == id.ToString("N") && row.Files[0].BeforeHash == hashes[0] && row.Files[0].AfterHash == hashes[3] &&
              string.Equals(row.Files[0].FullPath, s.TargetFile, StringComparison.OrdinalIgnoreCase) && row.Files[0].BackupTargetId == target &&
              File.ReadAllBytes(f.Backups.Resolve(target, row.Files[0].BackupName)).SequenceEqual(f.Backend.Original) &&
              row.Saves.Select(save => save.BeforeHash).SequenceEqual(hashes.Take(3)) && row.Saves.Select(save => save.AfterHash).SequenceEqual(hashes.Skip(1)) &&
              row.Saves.Select(save => save.Replaced).SequenceEqual([false, false, true]),
            "two saves and a drop are one history row with three saves, the first backup holding the original");

        await f.Service.UndoReplaceAsync(id);
        await f.Service.RestoreAsync(id);
        Check(f.Backend.Commits == 5 && history.Entries.Count == 1 && Row().Saves.Count == 3 && Row().Files[0].AfterHash == hashes[3],
            "undoing a drop and restoring a backup add nothing to the history");
    }

    private const string TestRelative = "Files/chara/test.tex";

    /// <summary>A history entry for one of the plugin's own writes to a file of the fixture's mod; <paramref name="modRoot"/> "" leaves Penumbra's folder out.</summary>
    private static HistoryEntry OwnWrite(HistorySource source, Fixture f, string relativePath, string before, string after,
        HistoryState state = HistoryState.Done, string? modRoot = null) => new()
    {
        Source = source, Label = "Own write", ModDirectory = "Mod", ModName = "Mod", At = DateTimeOffset.UtcNow, LastAt = DateTimeOffset.UtcNow, State = state,
        Files = [new HistoryFile
        {
            ModDirectory = "Mod", ModName = "Mod", ModRoot = modRoot ?? Path.GetDirectoryName(f.Backend.ModRoot)!, RelativePath = relativePath,
            BeforeHash = before, AfterHash = after,
        }],
    };

    /// <summary>Which history entries are writes to a session's file, and which chains of them lead from one hash to another.</summary>
    private static void WriteChains(string root)
    {
        var modRoot = Path.Combine(root, "Penumbra");
        var file = Path.Combine(modRoot, "Mod", "Files", "chara", "test.tex");
        Check(TextureWriteChain.IsFile(new HistoryFile { ModRoot = modRoot.ToUpperInvariant(), ModDirectory = "Mod", RelativePath = "files/chara/TEST.tex" },
                file, "Elsewhere", "Files/other.tex"),
            "write chains: a history file with Penumbra's folder matches by full path, ignoring case");
        Check(TextureWriteChain.IsFile(new HistoryFile { ModDirectory = "mod", RelativePath = "./Files\\Chara\\TEST.tex" }, file, "Mod", "Files/chara/test.tex") &&
              TextureWriteChain.IsFile(new HistoryFile { ModDirectory = "Mod", RelativePath = "/Files/chara/test.tex" }, "", "Mod", "Files\\chara\\test.tex"),
            "write chains: without it, the mod and the path inside it match with either slash and any case");
        Check(!TextureWriteChain.IsFile(new HistoryFile { ModDirectory = "Other", RelativePath = TestRelative }, file, "Mod", TestRelative) &&
              !TextureWriteChain.IsFile(new HistoryFile { ModRoot = modRoot, ModDirectory = "Mod", RelativePath = "Files/chara/other.tex" }, file, "Mod", TestRelative),
            "write chains: another mod's file or another file in the mod doesn't match");

        HistoryEntry Entry(HistorySource source, string before, string after, HistoryState state = HistoryState.Done, string relative = TestRelative) => new()
        {
            Source = source, State = state,
            Files = [new HistoryFile { ModRoot = modRoot, ModDirectory = "Mod", RelativePath = relative, BeforeHash = before, AfterHash = after }],
        };
        var session = Entry(HistorySource.TextureSession, "", "");
        session.Saves = [new HistorySave { BeforeHash = "DD", AfterHash = "EE" }];
        HistoryEntry[] entries =
        [
            Entry(HistorySource.NeckSeam, "AA", "BB"),
            Entry(HistorySource.SkinSeam, "BB", "CC"),
            Entry(HistorySource.Material, "CC", "DD", HistoryState.Undone),
            Entry(HistorySource.NeckSeam, "CC", "ZZ", relative: "Files/chara/other.tex"),
            Entry(HistorySource.Compression, "XX", "AA"),
            Entry(HistorySource.Refit, "CC", "RR"),
            Entry(HistorySource.Refit, "SS", "CC", HistoryState.Undone),
            session,
        ];
        bool Reaches(string from, string to) => TextureWriteChain.Reaches(entries, file, "Mod", TestRelative, from, to);
        Check(Reaches("AA", "CC") && Reaches("aa", "cc") && !Reaches("CC", "AA"),
            "write chains: two writes one after the other lead on, and a done write doesn't lead back");
        Check(Reaches("AA", "DD") && Reaches("DD", "CC"), "write chains: an undone write leads both ways");
        Check(Reaches("AA", "XX") && Reaches("XX", "AA"), "write chains: a compression leads back too, as Restore originals writes the original outside the history");
        Check(Reaches("AA", "EE"), "write chains: a texture row's saves are writes too");
        Check(!Reaches("CC", "RR") && !Reaches("RR", "CC") && !Reaches("CC", "SS") && !Reaches("SS", "CC") &&
              !TextureWriteChain.StartsFrom(entries, file, "Mod", TestRelative, "RR"),
            "write chains: a refit, done or undone, leads nowhere");
        Check(!Reaches("CC", "ZZ") && !Reaches("", "CC") && !Reaches("AA", "") && !Reaches("AA", "QQ"),
            "write chains: another file's write, an empty hash or a hash no write left lead nowhere");
        Check(TextureWriteChain.StartsFrom(entries, file, "Mod", TestRelative, "cc") && !TextureWriteChain.StartsFrom(entries, file, "Mod", TestRelative, "ZZ") &&
              !TextureWriteChain.StartsFrom(entries, file, "Mod", TestRelative, ""),
            "write chains: a chain can start only where a write to the file found it");
    }

    /// <summary>
    /// The plugin's own features rewriting a session's file (Optimize textures, fixes, undos) don't stop the session:
    /// the history shows the change, and the session takes the file as its last save.
    /// </summary>
    private static async Task OwnWritesAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "adopted"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 80));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var compressed = Tex(bc7, 8, 8, 4, 81);
            File.WriteAllBytes(f.Backend.Target, compressed);
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, committed, TextureFiles.Hash(compressed)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false, Paused: false } adopted && adopted.LastCommittedHash == TextureFiles.Hash(compressed) &&
                  f.Backend.Commits == 1,
                "own writes: a session takes the plugin's own write over its file as its last save");
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 82));
            await f.Service.ProcessPendingAsync(true);
            var saved = f.Service.Sessions.Single();
            Check(f.Backend.Commits == 2 && !saved.Conflict && File.ReadAllBytes(f.Backend.Target)[80] == 82 &&
                  File.ReadAllBytes(saved.LastBackup).SequenceEqual(compressed) && saved.Versions[0].Saved is null,
                "own writes: the next save goes over the adopted file and keeps it as a version, as after Reconnect");

            // A skin seam fix, recorded without Penumbra's folder and with the path written another way.
            var seamFixed = Tex(bc7, 8, 8, 4, 83);
            File.WriteAllBytes(f.Backend.Target, seamFixed);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, "files\\Chara\\test.tex", saved.LastCommittedHash, TextureFiles.Hash(seamFixed), modRoot: ""));
            var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(saved.Id, Tga(8, 8, 82))], CancellationToken.None);
            Check(results.Single().Outcome == ExternalTextureOutcome.Unchanged && File.ReadAllBytes(f.Backend.Target).SequenceEqual(seamFixed) &&
                  f.Backend.Commits == 2 && f.Service.Sessions.Single() is { Conflict: false } kept && kept.LastCommittedHash == TextureFiles.Hash(seamFixed),
                "own writes: an unchanged Painter export after an own write keeps the written file");
        }

        // Not the plugin's own write: no entry, or one that didn't start from the session's save.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "not-own"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 84));
            await f.Service.ProcessPendingAsync(true);
            File.WriteAllBytes(f.Backend.Target, Tex(bc7, 8, 8, 4, 85));
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 86));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Conflict: true, Paused: true },
                "own writes: a change the history doesn't show still conflicts");
        }
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "other-start"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 84));
            await f.Service.ProcessPendingAsync(true);
            var other = Tex(bc7, 8, 8, 4, 87);
            File.WriteAllBytes(f.Backend.Target, other);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, TextureFiles.Hash(f.Backend.Original), TextureFiles.Hash(other)));
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 86));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Conflict: true } && File.ReadAllBytes(f.Backend.Target).SequenceEqual(other),
                "own writes: an own write that found another file than the session's save still conflicts");
        }

        // Two writes one after the other, then one undone.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "chain"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 88));
            await f.Service.ProcessPendingAsync(true);
            var h0 = f.Service.Sessions.Single().LastCommittedHash;
            byte[] a = Tex(bc7, 8, 8, 4, 89), b = Tex(bc7, 8, 8, 4, 90), c = Tex(bc7, 8, 8, 4, 91);
            File.WriteAllBytes(f.Backend.Target, a);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, h0, TextureFiles.Hash(a)));
            File.WriteAllBytes(f.Backend.Target, b);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, TextureFiles.Hash(a), TextureFiles.Hash(b)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false } two && two.LastCommittedHash == TextureFiles.Hash(b),
                "own writes: two own writes one after the other are taken as one");
            File.WriteAllBytes(f.Backend.Target, c);
            var seam = history.Add(OwnWrite(HistorySource.NeckSeam, f, TestRelative, TextureFiles.Hash(b), TextureFiles.Hash(c)));
            await f.Service.ProcessPendingAsync(true);
            File.WriteAllBytes(f.Backend.Target, b);
            history.MarkUndone(seam.Id, DateTimeOffset.UtcNow);
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false } undone && undone.LastCommittedHash == TextureFiles.Hash(b),
                "own writes: an undo of an own write is taken too");
            File.WriteAllBytes(f.Backend.Target, a);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 92));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Conflict: true },
                "own writes: the file put back to an earlier own write that wasn't undone conflicts");
        }

        // The own write lands, the session's save conflicts, and only then the writer adds its entry; the first rebase has to wait,
        // and the owed rebase is kept across a restart.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "race"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 93));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var compressed = Tex(bc7, 8, 8, 4, 94);
            File.WriteAllBytes(f.Backend.Target, compressed);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 95));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Conflict: true, Paused: true }, "own writes: a save before the entry conflicts");
            f.Backend.Wait = "Penumbra isn't available right now.";
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, committed, TextureFiles.Hash(compressed)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: true, OwnWriteRebaseOwed: true } waiting && waiting.LastCommittedHash == TextureFiles.Hash(compressed),
                "own writes: the write is taken while the conflict waits for Penumbra, and the check is owed");
            f.Backend.Wait = null;
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: true, OwnWriteRebaseOwed: true } && f.Backend.Commits == 1,
                "own writes: the owed check isn't tried again before its retry time");
            f.Service.Dispose();
            await f.Service.Completion;
            using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false, history: history);
            await restarted.ProcessPendingAsync(true);
            Check(restarted.Sessions.Single() is { Conflict: false, Paused: false, OwnWriteRebaseOwed: false } && f.Backend.Commits == 2 &&
                  File.ReadAllBytes(f.Backend.Target)[80] == 95,
                "own writes: after a restart the owed check ends the conflict, and the held save goes through");
        }
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "retry"), bc7, history: history))
        {
            f.Service.OwnWriteRebaseRetry = TimeSpan.Zero;
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 93));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var seamFixed = Tex(bc7, 8, 8, 4, 94);
            File.WriteAllBytes(f.Backend.Target, seamFixed);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 95));
            await f.Service.ProcessPendingAsync(true);
            f.Backend.Wait = "Penumbra isn't available right now.";
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, committed, TextureFiles.Hash(seamFixed)));
            await f.Service.ProcessPendingAsync(true);
            f.Backend.Wait = null;
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false, Paused: false, OwnWriteRebaseOwed: false } && f.Backend.Commits == 2,
                "own writes: once its retry time passed, the owed check ends the conflict without a history change");
        }

        // The rebase that ends the conflict finds the mod mapping the file differently, or a variant's file changed outside.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "mapping"), bc7, withMeta: true, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 113));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var own = Tex(bc7, 8, 8, 4, 114);
            File.WriteAllBytes(f.Backend.Target, own);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 115));
            await f.Service.ProcessPendingAsync(true);
            var metaPath = Path.Combine(f.Backend.ModRoot, "meta.json");
            var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            meta["DefaultData"]!["Files"]!["chara/extra.tex"] = TestRelative;
            File.WriteAllText(metaPath, meta.ToJsonString());
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, committed, TextureFiles.Hash(own)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: true } mapped && mapped.LastCommittedHash == TextureFiles.Hash(own) && f.Backend.Commits == 1,
                "own writes: a conflict whose mod now maps the file differently stays, though the write is taken");
        }
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "variant-changed"), bc7, withMeta: true, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 116));
            await f.Service.ProcessPendingAsync(true);
            var red = f.Service.Sessions.Single().Variants.Single();
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var own = Tex(bc7, 8, 8, 4, 117);
            File.WriteAllBytes(f.Backend.Target, own);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 118));
            await f.Service.ProcessPendingAsync(true);
            File.WriteAllBytes(s.VariantTargetFile(red), Tex(bc7, 8, 8, 4, 119));
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, committed, TextureFiles.Hash(own)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: true } changed && changed.LastCommittedHash == TextureFiles.Hash(own) && f.Backend.Commits == 0,
                "own writes: a conflict stays while a variant's file holds something else than the session's save");
        }

        // A file already read and unchanged since is taken from the pass's cache; a file written since is read again.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "cache"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 120));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            // A write from the committed file that never landed, so passes read the file.
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, committed, TextureFiles.Hash(Tex(bc7, 8, 8, 4, 121))));
            File.SetLastWriteTimeUtc(f.Backend.Target, DateTime.UtcNow.AddMinutes(-1));
            await f.Service.ProcessPendingAsync(true);
            var written = Tex(bc7, 8, 8, 4, 122);
            File.WriteAllBytes(f.Backend.Target, written);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, committed, TextureFiles.Hash(written)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false } miss && miss.LastCommittedHash == TextureFiles.Hash(written),
                "own writes: a file written after it was read is read again and taken");
            var later = Tex(bc7, 8, 8, 4, 123);
            File.WriteAllBytes(f.Backend.Target, later);
            File.SetLastWriteTimeUtc(f.Backend.Target, DateTime.UtcNow.AddMinutes(-1));
            history.Add(OwnWrite(HistorySource.NeckSeam, f, TestRelative, TextureFiles.Hash(written), TextureFiles.Hash(Tex(bc7, 8, 8, 4, 124))));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single().LastCommittedHash == TextureFiles.Hash(written), "own writes: a file no write left isn't taken");
            history.Add(OwnWrite(HistorySource.NeckSeam, f, TestRelative, TextureFiles.Hash(written), TextureFiles.Hash(later)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false } hit && hit.LastCommittedHash == TextureFiles.Hash(later),
                "own writes: an unchanged file known from an earlier pass is taken once the history shows the write");
        }

        // Refits and face asymmetry are never taken: they move the texture's layout.
        async Task StillConflictsAsync(string name, string message, byte[]? captured, Func<Fixture, string, (byte[] File, HistoryEntry[] Entries)> setUp)
        {
            var log = new HistoryLog(null);
            using var f = new Fixture(Path.Combine(root, name), bc7, original: captured, history: log);
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            var (file, entries) = setUp(f, s.LastCommittedHash);
            File.WriteAllBytes(f.Backend.Target, file);
            foreach (var entry in entries) log.Add(entry);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 107));
            await f.Service.ProcessPendingAsync(true);
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.Commits == 0 && f.Service.Sessions.Single() is { Conflict: true } && File.ReadAllBytes(f.Backend.Target).SequenceEqual(file),
                "own writes: " + message);
        }
        await StillConflictsAsync("refit", "a refit over the session's file conflicts", null, (f, committed) =>
        {
            var refit = Tex(bc7, 8, 8, 4, 108);
            return (refit, [OwnWrite(HistorySource.Refit, f, TestRelative, committed, TextureFiles.Hash(refit))]);
        });
        await StillConflictsAsync("face-asymmetry", "a face asymmetry write over the session's file conflicts", null, (f, committed) =>
        {
            var split = Tex(bc7, 8, 8, 4, 125);
            return (split, [OwnWrite(HistorySource.FaceAsymmetry, f, TestRelative, committed, TextureFiles.Hash(split))]);
        });
        await StillConflictsAsync("refit-undone", "an undone refit putting back an earlier file conflicts", null, (f, committed) =>
        {
            var before = Tex(bc7, 8, 8, 4, 109);
            return (before, [OwnWrite(HistorySource.Refit, f, TestRelative, TextureFiles.Hash(before), committed, HistoryState.Undone)]);
        });
        var compressedRefit = Tex(bc7, 8, 8, 4, 110);
        await StillConflictsAsync("refit-chain", "Restore originals back past a refit conflicts", compressedRefit, (f, committed) =>
        {
            byte[] unrefitted = Tex(bc7, 8, 8, 4, 111), refitted = Tex(bc7, 8, 8, 4, 112);
            return (unrefitted,
            [
                OwnWrite(HistorySource.Refit, f, TestRelative, TextureFiles.Hash(unrefitted), TextureFiles.Hash(refitted)),
                OwnWrite(HistorySource.Compression, f, TestRelative, TextureFiles.Hash(refitted), committed),
            ]);
        });

        // Opening the texture again, and Restore, on a session conflicting over an own write whose entry came after the save.
        async Task<(Fixture Fixture, Guid Id)> ConflictedAsync(string name)
        {
            var log = new HistoryLog(null);
            var f = new Fixture(Path.Combine(root, name), bc7, history: log);
            var id = await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 104));
            await f.Service.ProcessPendingAsync(true);
            var committed = f.Service.Sessions.Single().LastCommittedHash;
            var own = Tex(bc7, 8, 8, 4, 105);
            File.WriteAllBytes(f.Backend.Target, own);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 106));
            await f.Service.ProcessPendingAsync(true);
            log.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, committed, TextureFiles.Hash(own)));
            return (f, id);
        }
        var (reopened, reopenedId) = await ConflictedAsync("reopen");
        using (reopened)
        {
            Check(await reopened.Service.StartAsync(reopened.Request, false) == reopenedId &&
                  reopened.Service.Sessions.Single() is { Conflict: false, Paused: false },
                "own writes: opening the texture again takes the write and reuses the session");
        }
        var (restoring, restoringId) = await ConflictedAsync("restore");
        using (restoring)
        {
            await restoring.Service.RestoreAsync(restoringId);
            await restoring.Service.ProcessPendingAsync(true);
            Check(restoring.Service.Sessions.Single() is { Conflict: false, Paused: true } && restoring.Backend.Commits == 2 &&
                  File.ReadAllBytes(restoring.Backend.Target).SequenceEqual(restoring.Backend.Original),
                "own writes: Restore takes the write, restores, and leaves the session paused with its TGA unsaved");
        }

        // A variant's own file.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "variant"), bc7, withMeta: true, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            var tga = Path.Combine(s.Directory, "Red.tga");
            File.WriteAllBytes(tga, Tga(8, 8, 70));
            await f.Service.ProcessPendingAsync(true);
            var red = f.Service.Sessions.Single().Variants.Single();
            var redTarget = s.VariantTargetFile(red);
            var own = Tex(bc7, 8, 8, 4, 96);
            File.WriteAllBytes(redTarget, own);
            history.Add(OwnWrite(HistorySource.Compression, f, red.RelativePath, red.LastCommittedHash, TextureFiles.Hash(own)));
            File.WriteAllBytes(tga, Tga(8, 8, 71));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Backend.VariantCommits == 2 && f.Service.Sessions.Single() is { Conflict: false } v && File.ReadAllBytes(redTarget)[80] == 71 &&
                  v.Variants.Single().LastCommittedHash == TextureFiles.Hash(File.ReadAllBytes(redTarget)),
                "own writes: a variant's next save goes over the plugin's own write to its file");
        }

        // An own write in a format the session's saves don't write.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "format"), bc7, history: history))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 97));
            await f.Service.ProcessPendingAsync(true);
            var bc1 = Tex((uint)TexFile.TextureFormat.BC1, 8, 8, 4, 98);
            File.WriteAllBytes(f.Backend.Target, bc1);
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, f.Service.Sessions.Single().LastCommittedHash, TextureFiles.Hash(bc1)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Conflict: false } adopted && adopted.LastCommittedHash == TextureFiles.Hash(bc1) && adopted.SavedFormat == bc7,
                "own writes: a file in a format saves don't write is taken, keeping the saved format");
            f.Service.Dispose();
            await f.Service.Completion;
            using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false, history: history);
            Check(restarted.StartupError.Length == 0 && restarted.Sessions.Single().LastCommittedHash == TextureFiles.Hash(bc1),
                "own writes: the session list still loads after it");
        }

        // A paused session takes the write and stays paused.
        history = new HistoryLog(null);
        using (var f = new Fixture(Path.Combine(root, "paused"), bc7, history: history))
        {
            var id = await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 99));
            await f.Service.ProcessPendingAsync(true);
            await f.Service.SetPausedAsync(id, true);
            var own = Tex(bc7, 8, 8, 4, 100);
            File.WriteAllBytes(f.Backend.Target, own);
            history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, f.Service.Sessions.Single().LastCommittedHash, TextureFiles.Hash(own)));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single() is { Paused: true, Conflict: false } paused && paused.LastCommittedHash == TextureFiles.Hash(own),
                "own writes: a paused session takes the write and stays paused");
        }

        // Optimize textures' Restore originals puts the file the compression found back without a history change.
        history = new HistoryLog(null);
        var uncompressed = Tex(bc7, 8, 8, 4, 101);
        var optimized = Tex(bc7, 8, 8, 4, 102);
        using (var f = new Fixture(Path.Combine(root, "restore-originals"), bc7, original: optimized, history: history))
        {
            history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, TextureFiles.Hash(uncompressed), TextureFiles.Hash(optimized)));
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.ProcessPendingAsync(true);
            File.WriteAllBytes(f.Backend.Target, uncompressed);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 103));
            await f.Service.ProcessPendingAsync(true);
            Check(f.Service.Sessions.Single().Conflict, "own writes: the first save after Restore originals conflicts, as nothing announced it");
            await f.Service.ProcessPendingAsync(true);
            var restored = f.Service.Sessions.Single();
            Check(restored is { Conflict: false, Paused: false } && f.Backend.Commits == 1 && File.ReadAllBytes(f.Backend.Target)[80] == 103 &&
                  File.ReadAllBytes(restored.LastBackup).SequenceEqual(uncompressed),
                "own writes: the next pass takes the restored original, and the held save goes over it");
        }
    }

    private static async Task IncompleteSessionAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        f.Backend.FailConversion = true;
        try { await f.Service.StartAsync(f.Request, false); }
        catch (IOException) { }
        f.Backend.FailConversion = false;
        var broken = f.Service.Sessions.Single().Id;
        var id = await f.Service.StartAsync(f.Request, false);
        Check(id != broken && !f.Service.Sessions.Single(item => item.Id == id).Paused,
            "a session that failed to open is not reused when the texture is opened again");
    }

    private static async Task RoundTripAsync(string root, uint format, TextureType target)
    {
        using var fixture = new Fixture(root, format);
        var id = await fixture.Service.StartAsync(fixture.Request, false);
        var s = fixture.Service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 77));
        await fixture.Service.ProcessPendingAsync(true);
        Check(fixture.Backend.Commits == 1 && fixture.Backend.LastFormat == target, $"{target} session preserves encoding after an uncompressed TGA save");
        Check(TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Format == format, "committed format equals captured source format");
        Check(File.Exists(fixture.Service.Sessions.Single().LastBackup), "replacement creates a TEX backup");
        // Metadata-only save: valid TGA footer bytes change, pixel content does not.
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 77).Concat(new byte[] { 1, 2, 3 }).ToArray());
        await fixture.Service.ProcessPendingAsync(true);
        Check(fixture.Backend.Commits == 1, "metadata-only save skips recompression and redraw");
        Check(await fixture.Service.StartAsync(fixture.Request, false) == id, "reopening uses the existing working file");
        await fixture.Service.RestoreAsync(id);
        Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(fixture.Backend.Original), "restore retains the backup bytes exactly");
        Check(fixture.Service.Sessions.Single().Paused && File.ReadAllBytes(s.WorkingFile)[18] == 77, "restore pauses and retains working pixels");
        fixture.Service.Dispose();
        await fixture.Service.Completion;
        using var restored = new TextureEditService(fixture.Backend, fixture.Config, fixture.ConfigDir, fixture.Backups, (_, _) => { }, false);
        Check(restored.Sessions.Single().Paused && restored.Sessions.Single().WorkingFile == s.WorkingFile, "a session paused by its restore stays paused after a restart");
        Check(await restored.StartAsync(fixture.Request, false) == id && !restored.Sessions.Single().Paused,
            "reopening a texture after restart resumes its session");
        await restored.DiscardAsync(id);
        Check(!Directory.Exists(s.Directory) && File.Exists(s.TargetFile), "discard removes only working files");
    }

    private static async Task SaveKeepsFormatAsync(string root, uint format, TextureType target)
    {
        using var f = new Fixture(root, format);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 77));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && f.Backend.LastFormat == target && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Format == format,
            $"{target} session preserves encoding after an uncompressed TGA save");
    }

    private static async Task SessionFailuresAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var original = File.ReadAllBytes(s.TargetFile);
        File.WriteAllBytes(s.WorkingFile, [1, 2, 3]);
        await f.Service.ProcessPendingAsync(true);
        Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(original), "partial saves do not touch destination");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 31));
        using (var locked = new FileStream(s.WorkingFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0, "locked save is retried without committing");
        f.Backend.FailConversion = true;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0 && File.ReadAllBytes(s.TargetFile).SequenceEqual(original), "conversion failure retains original");
        f.Backend.FailConversion = false;
        f.Backend.OnEncode = () => File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 32));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0, "new save during conversion supersedes old result");
        f.Backend.OnEncode = null;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1, "latest stable save eventually commits");
        f.Backend.OnEncode = () => { _ = f.Service.SetPausedAsync(id, true); };
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 33));
        await f.Service.ProcessPendingAsync(true);
        await f.Service.SetPausedAsync(id, true);
        Check(f.Backend.Commits == 1, "pause cancels an in-flight conversion");
        f.Backend.OnEncode = null;
        await f.Service.SetPausedAsync(id, false);
        f.Backend.RefreshWarning = true;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && f.Service.Sessions.Single() is { Conflict: false, Paused: false }, "a failed redraw doesn't undo or stop a successful commit");
        // A destination change outside the session must not be overwritten.
        File.WriteAllBytes(s.TargetFile, Tex(s.Format, 8, 8, 4, 99));
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 34));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && f.Service.Sessions.Single().Conflict && f.Service.Sessions.Single().Paused, "external edits pause with a conflict");
        var cache2 = Path.Combine(root, "cache2");
        MakeCache(cache2);
        f.Config.TextureCacheDirectory = cache2;
        Check(f.Service.EnsureConfiguredCache() == Path.Combine(cache2, TextureFiles.CacheFolder) &&
              f.Service.Sessions.Single().CacheRoot != Path.Combine(cache2, TextureFiles.CacheFolder),
            "cache changes leave existing sessions in place");
        Check(f.Config.TextureCacheDirectory == cache2, "the plugin retains its central cache location while Blender is offline");
    }

    private static async Task VanillaAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, vanilla: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        Check(!Directory.Exists(s.ModRoot), "vanilla session does not create a mod before the first save");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 41));
        await f.Service.ProcessPendingAsync(true);
        var saved = f.Service.Sessions.Single();
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(saved.ModRoot, "meta.json")));
        var rootMetadata = metadata.RootElement;
        Check(!saved.NeedsMod && rootMetadata.GetProperty("FileVersion").GetInt32() == 4 &&
              rootMetadata.GetProperty("Identifier").TryGetGuid(out _) &&
              rootMetadata.GetProperty("LastWrite").TryGetDateTimeOffset(out _) &&
              rootMetadata.GetProperty("DefaultData").GetProperty("Files").GetProperty(s.GamePath).GetString() == s.RelativePath &&
              rootMetadata.GetProperty("Groups").GetArrayLength() == 0 &&
              !File.Exists(Path.Combine(saved.ModRoot, "default_mod.json")) &&
              Directory.GetFiles(saved.ModRoot, "group_*.json").Length == 0,
            "first vanilla save creates one v4 meta.json with the captured texture mapping");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 42));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2, "subsequent vanilla saves reuse the same mod");
        var v4Fingerprint = TextureModBackend.TextureMappingFingerprint(saved.ModRoot, saved.RelativePath);
        File.WriteAllText(Path.Combine(saved.ModRoot, "default_mod.json"), "{\"ignored\":true}");
        Check(TextureModBackend.TextureMappingFingerprint(saved.ModRoot, saved.RelativePath) == v4Fingerprint,
            "texture mapping fingerprints ignore stray legacy JSON files");
        Check(await f.Service.StartAsync(f.Request, false) == id, "vanilla reopening reuses the session");
    }

    private static async Task VariantsAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        using var f = new Fixture(root, bc7, withMeta: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        Check(TextureEditService.IsVariantFileName(s, "Red.tga") && !TextureEditService.IsVariantFileName(s, "test.tga") &&
              !TextureEditService.IsVariantFileName(s, "snapshot.tga") && !TextureEditService.IsVariantFileName(s, "Red.png"),
            "only differently named TGAs beside the working image are variants");

        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 70));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        var red = s.Variants.Single();
        var redTarget = s.VariantTargetFile(red);
        Check(red is { Name: "Red", RelativePath: "Files/chara/test_Red.tex" } && File.Exists(redTarget) &&
              TextureFiles.ReadTex(File.ReadAllBytes(redTarget)).Format == bc7 &&
              File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original),
            "a variant TGA is encoded to its own TEX beside the original, which stays untouched");
        var group = VariantGroup(s);
        var options = group.GetProperty("Options");
        Check(group.GetProperty("Type").GetString() == "Single" && group.GetProperty("Name").GetString() == "test variants" &&
              group.GetProperty("DefaultSettings").GetInt32() == 0 && options.GetArrayLength() == 2 &&
              options[0].GetProperty("Name").GetString() == "Original" && !options[0].TryGetProperty("Files", out _) &&
              options[1].GetProperty("Name").GetString() == "Red" &&
              options[1].GetProperty("Files").GetProperty("chara/test.tex").GetString() == red.RelativePath,
            "the variant becomes an option mapping the original game path, beside an empty Original option");
        Check(f.Backend.LastShown == red.OptionId && s.OriginalOptionId is not null,
            "saving a variant selects its option");

        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 71));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        Check(f.Backend.VariantCommits == 2 && s.Variants.Single().RelativePath == red.RelativePath &&
              VariantGroup(s).GetProperty("Options").GetArrayLength() == 2 && File.ReadAllBytes(redTarget)[80] == 71,
            "saving a variant again replaces its TEX without adding options");

        File.WriteAllBytes(Path.Combine(s.Directory, "Blue.tga"), Tga(8, 8, 72));
        File.WriteAllBytes(Path.Combine(s.Directory, "Original.tga"), Tga(8, 8, 73));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        using (var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.ModRoot, "meta.json"))))
            Check(metadata.RootElement.GetProperty("Groups").GetArrayLength() == 1 &&
                  VariantGroup(s).GetProperty("Options").GetArrayLength() == 3 &&
                  s.Variants.Select(v => v.Name).Order().SequenceEqual(["Blue", "Red"]),
                "further variants join the same group; the reserved Original name is refused");

        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 74));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        Check(f.Backend.Commits == 1 && !s.Conflict && f.Backend.LastShown == s.OriginalOptionId,
            "the main image still saves after its variant group changed meta.json, and shows Original");
        Check(TextureEditService.IsReusableFor(s, f.Request with { ActualPath = redTarget }),
            "a texture showing a variant reopens its session");

        f.Service.Dispose();
        await f.Service.Completion;
        using var restored = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        Check(restored.Sessions.Single().Variants.Count == 2 && restored.Sessions.Single().VariantGroupId == s.VariantGroupId,
            "variants survive a restart");
        await restored.DiscardAsync(id);
        Check(File.Exists(redTarget), "discard keeps committed variant files");
    }

    private static async Task VanillaVariantAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, vanilla: true);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 80));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        Check(!s.NeedsMod && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original) &&
              s.Variants.Single().RelativePath == "Files/chara/test_Red.tex" && VariantGroup(s).GetProperty("Options").GetArrayLength() == 2,
            "a variant of a vanilla texture creates the mod with the unchanged original, then adds the variant");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 81));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(f.Service.Sessions.Single().TargetFile)[80] == 81,
            "the vanilla session's main image then saves into that mod");
    }

    /// <summary>A texture that already has an option of its own gets its variants in that option's group.</summary>
    private static async Task OwnOptionVariantAsync(string root)
    {
        const string Other = "Files/chara/other.tex";
        Guid groupId = Guid.NewGuid(), splitId = Guid.NewGuid();
        // The texture alone in Own, or with another file beside it.
        static void UseGroups(string modRoot, Guid groupId, Guid splitId, bool alone)
        {
            var path = Path.Combine(modRoot, "meta.json");
            var meta = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            meta["DefaultData"]!["Files"] = new JsonObject();
            var split = new JsonObject { ["chara/test.tex"] = "Files/chara/test.tex" };
            if (!alone) split["chara/other.tex"] = Other;
            meta["Groups"] = new JsonArray
            {
                new JsonObject
                {
                    ["Type"] = "Single", ["Id"] = groupId.ToString("D"), ["Name"] = "Style", ["Priority"] = 0, ["DefaultSettings"] = 0,
                    ["Options"] = new JsonArray
                    {
                        new JsonObject { ["Id"] = splitId.ToString("D"), ["Name"] = "Own", ["Files"] = split },
                        new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Other",
                            ["Files"] = new JsonObject { ["chara/test.tex"] = Other } },
                    },
                },
            };
            File.WriteAllText(path, meta.ToJsonString());
        }

        using (var f = new Fixture(Path.Combine(root, "alone"), (uint)TexFile.TextureFormat.BC7, withMeta: true))
        {
            UseGroups(f.Backend.ModRoot, groupId, splitId, alone: true);
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 90));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            var options = VariantGroup(s).GetProperty("Options");
            using (var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.ModRoot, "meta.json"))))
                Check(metadata.RootElement.GetProperty("Groups").GetArrayLength() == 1 && s.VariantGroupId == groupId &&
                      s.OriginalOptionId == splitId && options.GetArrayLength() == 3 &&
                      options[2].GetProperty("Name").GetString() == "Alt" &&
                      options[2].GetProperty("Files").GetProperty("chara/test.tex").GetString() == "Files/chara/test_Alt.tex" &&
                      f.Backend.LastShown == s.Variants.Single().OptionId,
                    "a variant of a texture alone in its option joins that option's group, beside it");

            File.WriteAllBytes(Path.Combine(s.Directory, "Other.tga"), Tga(8, 8, 91));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            options = VariantGroup(s).GetProperty("Options");
            Check(options.GetArrayLength() == 3 &&
                  options[1].GetProperty("Files").GetProperty("chara/test.tex").GetString() == "Files/chara/test_Other.tex" &&
                  s.Variants.Single(v => v.Name == "Other").OptionId == options[1].GetProperty("Id").GetGuid(),
                "a variant named like the group's other option saves into that option");
        }

        using (var f = new Fixture(Path.Combine(root, "shared"), (uint)TexFile.TextureFormat.BC7, withMeta: true))
        {
            UseGroups(f.Backend.ModRoot, groupId, splitId, alone: false);
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 92));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(s.VariantGroupId != groupId && VariantGroup(s).GetProperty("Name").GetString() == "test variants",
                "an option holding more than the texture keeps it, and the variant gets its own group");
        }
    }

    /// <summary>
    /// A texture whose own option maps its one file at several game paths (one face texture for every face) gets its variants in
    /// that option's group too, each mapping every one of those paths.
    /// </summary>
    private static async Task MultiPathOwnOptionVariantAsync(string root)
    {
        const string OwnFile = "Files/chara/test.tex", Other = "Files/chara/other.tex", Unrelated = "Files/chara/unrelated.tex";
        // The session's game path, chara/test.tex, is the second of the eight.
        string[] paths = ["chara/face1/test.tex", "chara/test.tex", "chara/face2/test.tex", "chara/face3/test.tex",
            "chara/face4/test.tex", "chara/face5/test.tex", "chara/face6/test.tex", "chara/face7/test.tex"];
        static JsonObject Map(IEnumerable<string> gamePaths, string file)
        {
            var files = new JsonObject();
            foreach (var path in gamePaths) files[path] = file;
            return files;
        }
        static JsonObject Option(Guid id, string name, JsonObject files) => new() { ["Id"] = id.ToString("D"), ["Name"] = name, ["Files"] = files };
        static JsonObject Group(Guid id, string name, params JsonObject[] options) => new()
        {
            ["Type"] = "Single", ["Id"] = id.ToString("D"), ["Name"] = name, ["Priority"] = 0, ["DefaultSettings"] = 0,
            ["Options"] = new JsonArray(options.Select(option => (JsonNode)option).ToArray()),
        };
        static void UseGroups(string modRoot, params JsonObject[] groups)
        {
            var path = Path.Combine(modRoot, "meta.json");
            var meta = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            meta["DefaultData"]!["Files"] = new JsonObject();
            meta["Groups"] = new JsonArray(groups.Select(group => (JsonNode)group).ToArray());
            File.WriteAllText(path, meta.ToJsonString());
        }
        static JsonObject OptionNamed(TextureEditSession s, string name)
            => ((JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(s.ModRoot, "meta.json")))!["Groups"]!).OfType<JsonObject>()
                .SelectMany(group => ((JsonArray)group["Options"]!).OfType<JsonObject>())
                .Single(option => (string?)option["Name"] == name);
        static bool MapsExactly(JsonObject option, IEnumerable<string> gamePaths, string file)
            => option["Files"] is JsonObject files && files.Count == gamePaths.Count() &&
               gamePaths.All(path => (string?)files[path] == file);
        static int GroupCount(TextureEditSession s)
            => ((JsonArray)JsonNode.Parse(File.ReadAllText(Path.Combine(s.ModRoot, "meta.json")))!["Groups"]!).Count;

        Guid groupId = Guid.NewGuid(), plainId = Guid.NewGuid(), ownId = Guid.NewGuid(), takenId = Guid.NewGuid();
        using (var f = new Fixture(Path.Combine(root, "own"), (uint)TexFile.TextureFormat.BC7, withMeta: true))
        {
            var taken = Map(["chara/test.tex"], Other);
            taken["chara/unrelated.tex"] = Unrelated;
            UseGroups(f.Backend.ModRoot, Group(groupId, "Style",
                Option(plainId, "Plain", Map(["chara/test.tex"], Other)),
                Option(ownId, "Own", Map(paths, OwnFile)),
                Option(takenId, "Taken", taken)));
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            // The first variant is named like an option of the group already.
            File.WriteAllBytes(Path.Combine(s.Directory, "Taken.tga"), Tga(8, 8, 93));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            var files = (JsonObject)OptionNamed(s, "Taken")["Files"]!;
            Check(GroupCount(s) == 1 && s.VariantGroupId == groupId && s.OriginalOptionId == ownId &&
                  VariantGroup(s).GetProperty("Options").GetArrayLength() == 3 && s.Variants.Single().OptionId == takenId &&
                  paths.All(path => (string?)files[path] == "Files/chara/test_Taken.tex") &&
                  (string?)files["chara/unrelated.tex"] == Unrelated && files.Count == paths.Length + 1,
                "a variant named like an option of the texture's own group saves into it at every game path the own option maps, keeping its other files");
            Check(MapsExactly(OptionNamed(s, "Own"), paths, OwnFile) && MapsExactly(OptionNamed(s, "Plain"), ["chara/test.tex"], Other),
                "the texture's own option and the group's other options keep their files");

            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 94));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            var options = VariantGroup(s).GetProperty("Options");
            Check(GroupCount(s) == 1 && s.VariantGroupId == groupId && s.OriginalOptionId == ownId && options.GetArrayLength() == 4 &&
                  options[3].GetProperty("Name").GetString() == "Alt" &&
                  s.Variants.Single(v => v.Name == "Alt").OptionId == options[3].GetProperty("Id").GetGuid() &&
                  MapsExactly(OptionNamed(s, "Alt"), paths, "Files/chara/test_Alt.tex") && MapsExactly(OptionNamed(s, "Own"), paths, OwnFile),
                "a further variant of a texture its own option maps at several game paths joins that option's group, mapping every one of them");

            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 95));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(GroupCount(s) == 1 && VariantGroup(s).GetProperty("Options").GetArrayLength() == 4 &&
                  MapsExactly(OptionNamed(s, "Alt"), paths, "Files/chara/test_Alt.tex"),
                "saving that variant again keeps every game path mapped to it");
        }

        using (var f = new Fixture(Path.Combine(root, "own-and-other"), (uint)TexFile.TextureFormat.BC7, withMeta: true))
        {
            var mixed = Map(paths, OwnFile);
            mixed["chara/unrelated.tex"] = Unrelated;
            UseGroups(f.Backend.ModRoot, Group(groupId, "Style", Option(ownId, "Own", mixed)));
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 96));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(GroupCount(s) == 2 && s.VariantGroupId != groupId && VariantGroup(s).GetProperty("Name").GetString() == "test variants" &&
                  MapsExactly(OptionNamed(s, "Alt"), ["chara/test.tex"], "Files/chara/test_Alt.tex"),
                "an option holding the texture and another file isn't its own: the variant gets its own group at the session's game path");
        }

        using (var f = new Fixture(Path.Combine(root, "two-own"), (uint)TexFile.TextureFormat.BC7, withMeta: true))
        {
            UseGroups(f.Backend.ModRoot,
                Group(groupId, "Style", Option(ownId, "Own", Map(paths, OwnFile))),
                Group(Guid.NewGuid(), "Extra", Option(Guid.NewGuid(), "Same", Map(["chara/test.tex", "chara/face1/test.tex"], OwnFile))));
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Alt.tga"), Tga(8, 8, 97));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(GroupCount(s) == 3 && s.VariantGroupId != groupId && VariantGroup(s).GetProperty("Name").GetString() == "test variants" &&
                  MapsExactly(OptionNamed(s, "Alt"), ["chara/test.tex"], "Files/chara/test_Alt.tex"),
                "with two options of the texture's own, the variant gets its own group as before");
        }
    }

    private static JsonElement VariantGroup(TextureEditSession s)
    {
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.ModRoot, "meta.json")));
        return metadata.RootElement.GetProperty("Groups").EnumerateArray()
            .Single(group => group.GetProperty("Id").GetGuid() == s.VariantGroupId).Clone();
    }

    private static async Task WatcherAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, watch: true);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var temp = Path.Combine(s.Directory, "editor-save.tmp");
        File.WriteAllBytes(temp, Tga(8, 8, 61));
        File.Move(temp, s.WorkingFile, true);
        for (var i = 0; i < 60 && f.Backend.Commits == 0; i++) await Task.Delay(100);
        Check(f.Backend.Commits == 1, "directory watcher catches rename-based editor saves");
        f.Service.Dispose();
        await f.Service.Completion;
    }

    /// <summary>
    /// A scan reads a working or variant TGA only when its size or write time changed, so idle sessions
    /// cost nothing. Saves the watcher missed still change them, and a resumed session reads again.
    /// </summary>
    private static async Task UnchangedFilesAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var red = Path.Combine(s.Directory, "Red.tga");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 56));
        File.WriteAllBytes(red, Tga(8, 8, 75));
        await f.Service.ProcessPendingAsync(true);
        // Keeps the size and write time, so only reading the file notices the change.
        void Rewrite(string path, byte value)
        {
            var written = File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(path, Tga(8, 8, value));
            File.SetLastWriteTimeUtc(path, written);
        }
        Rewrite(s.WorkingFile, 57);
        Rewrite(red, 76);
        AgeScans(f.Service);
        await f.Service.ProcessPendingAsync();
        Check(f.Backend.Commits == 1 && f.Backend.VariantCommits == 1,
            "a scan doesn't read a working or variant TGA whose size and write time haven't changed");
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && f.Backend.VariantCommits == 2 && File.ReadAllBytes(f.Backend.Target)[80] == 57,
            "a forced scan reads them anyway");

        // This fixture has no watcher, as if it missed these saves.
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 58));
        File.WriteAllBytes(red, Tga(8, 8, 77));
        AgeScans(f.Service);
        await f.Service.ProcessPendingAsync();
        Check(f.Backend.Commits == 3 && f.Backend.VariantCommits == 3 && File.ReadAllBytes(f.Backend.Target)[80] == 58,
            "saves the watcher missed go through, since they change the write time");

        // With the catalog locked, the failed save can't be stored either, which pauses the session.
        f.Backend.FailConversion = true;
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 59));
        using (new FileStream(Path.Combine(f.ConfigDir, "TextureSessions.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            await f.Service.ProcessPendingAsync(true);
        f.Backend.FailConversion = false;
        Check(f.Service.Sessions.Single().Paused, "a save that fails while session storage fails too pauses the session");
        await f.Service.StartAsync(f.Request, false);
        AgeScans(f.Service);
        await f.Service.ProcessPendingAsync();
        Check(f.Backend.Commits == 4 && File.ReadAllBytes(f.Backend.Target)[80] == 59 && !f.Service.Sessions.Single().Paused,
            "a resumed session reads its working TGA again, so a save that failed before the pause goes through");
    }

    /// <summary> Each session is scanned at most every 2 seconds: moves its times back as if that long had passed. </summary>
    private static void AgeScans(TextureEditService service)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var sessions = (System.Collections.IDictionary)typeof(TextureEditService).GetField("_sessions", Any)!.GetValue(service)!;
        foreach (object runtime in sessions.Values)
            foreach (var name in new[] { "LastScan", "ChangedAt", "RetryAt" })
            {
                var time = runtime.GetType().GetField(name, Any)!;
                time.SetValue(runtime, (long)time.GetValue(runtime)! - 2100);
            }
    }

    /// <summary>
    /// Sessions carry on across plugin reloads and game restarts: a watching session keeps watching, a
    /// paused one stays paused, and one left alone for a day is paused so cache cleanup can remove it.
    /// </summary>
    private static async Task RestartAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        TextureEditRequest Other(string name) => f.Request with
        {
            GamePath = $"chara/{name}.tex", ActualPath = Path.Combine(f.Backend.ModRoot, "Files", "chara", name + ".tex"), RelativePath = $"Files/chara/{name}.tex",
        };
        var watching = await f.Service.StartAsync(f.Request, false);
        var paused = await f.Service.StartAsync(Other("paused"), false);
        var idle = await f.Service.StartAsync(Other("idle"), false);
        await f.Service.SetPausedAsync(paused, true);
        SetStale(f.Service.Sessions.Single(s => s.Id == idle).Directory);
        // Saving any session rewrites every session.json; that doesn't make the idle one active.
        await f.Service.SetPausedAsync(watching, false);
        f.Service.Dispose();
        await f.Service.Completion;

        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        TextureEditSession Find(Guid id) => restarted.Sessions.Single(s => s.Id == id);
        Check(!Find(watching).Paused && Find(paused).Paused && Find(idle).Paused,
            "after a restart a watching session keeps watching, a paused one stays paused, and one idle for a day is paused");
        File.WriteAllBytes(Find(watching).WorkingFile, Tga(8, 8, 55));
        await restarted.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && File.ReadAllBytes(f.Backend.Target)[80] == 55, "a save after a restart goes through without resuming the session");
    }

    /// <summary> An entry of the session list that can't be loaded is skipped and stays in the list; the others and new sessions work. </summary>
    private static async Task UnloadableEntryAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        TextureEditRequest Other(string name) => f.Request with
        {
            GamePath = $"chara/{name}.tex", ActualPath = Path.Combine(f.Backend.ModRoot, "Files", "chara", name + ".tex"), RelativePath = $"Files/chara/{name}.tex",
        };
        var good = await f.Service.StartAsync(f.Request, false);
        var bad = await f.Service.StartAsync(Other("bad"), false);
        f.Service.Dispose();
        await f.Service.Completion;
        var catalog = Path.Combine(f.ConfigDir, "TextureSessions.json");
        var list = JsonNode.Parse(File.ReadAllText(catalog))!.AsArray();
        var entry = list.Single(item => item!["Id"]!.GetValue<Guid>() == bad)!;
        entry["RelativePath"] = "../outside.tex";
        entry["FromANewerVersion"] = 7;
        list.Insert(0, "not a session");
        File.WriteAllText(catalog, list.ToJsonString());

        var log = new List<string>();
        using (var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, message) => log.Add(message), false))
        {
            Check(restarted.StartupError.Length == 0 && restarted.Sessions.Select(s => s.Id).SequenceEqual([good]),
                "a session list entry that can't be loaded leaves the other sessions working");
            Check(log.Count == 2 && log.Count(message => message.Contains(bad.ToString(), StringComparison.Ordinal)) == 1, "each skipped entry is logged");
            Guid added = default;
            try { added = await restarted.StartAsync(Other("new"), false); }
            catch (IOException error) { Check(false, "a new session opens beside a skipped entry (" + error.Message + ")"); }
            var saved = JsonNode.Parse(File.ReadAllText(catalog))!.AsArray();
            Check(saved.Count == 4 && saved.Count(item => item is JsonValue) == 1 &&
                  saved.OfType<JsonObject>().Select(item => item["Id"]!.GetValue<Guid>()).ToHashSet().SetEquals([good, bad, added]) &&
                  saved.OfType<JsonObject>().Single(item => item["Id"]!.GetValue<Guid>() == bad)["FromANewerVersion"]?.GetValue<int>() == 7,
                "saving the list keeps the skipped entries as they were");
        }

        File.WriteAllText(catalog, "[{");
        using var unreadable = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        Check(unreadable.StartupError.Length > 0 && unreadable.Sessions.Count == 0, "a session list that can't be read at all still stops texture sessions");
        await RejectAsync(() => unreadable.StartAsync(f.Request, false), "and no session opens over it");
        Check(File.ReadAllText(catalog) == "[{", "which keeps the file");
    }

    /// <summary>
    /// Penumbra, Blender exports and other sessions rewrite meta.json all the time. A session only stops
    /// when the game paths mapped to its own file change, and reconnecting takes it back.
    /// </summary>
    private static async Task MetadataRewritesAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var metaPath = Path.Combine(f.Backend.ModRoot, "meta.json");
        void EditMeta(Action<JsonObject> edit)
        {
            var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            edit(meta);
            File.WriteAllText(metaPath, meta.ToJsonString());
        }

        // As Penumbra saves it, after a Blender export added an attribute group.
        EditMeta(meta =>
        {
            meta["LastWrite"] = DateTime.UtcNow.AddMinutes(5).ToString("O");
            meta["Description"] = "Edited in Penumbra";
            meta["DefaultData"]!["Files"]!["chara/test.tex"] = "files\\chara\\test.tex";
            meta["Groups"]!.AsArray().Add(new JsonObject
            {
                ["Type"] = "Imc", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "XIV Instant Edit test Parts (IMC)",
                ["Options"] = new JsonArray { new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "A" } },
            });
        });
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 60));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && !f.Service.Sessions.Single().Conflict,
            "rewrites of meta.json that keep the texture's mapping, with paths as Penumbra writes them, don't stop a save");

        var secondTarget = Path.Combine(f.Backend.ModRoot, "Files", "chara", "second.tex");
        TextureModBackend.AddGameTextureToMod(f.Backend.ModRoot, "chara/second.tex", f.Backend.Original);
        var second = await f.Service.StartAsync(f.Request with { GamePath = "chara/second.tex", ActualPath = secondTarget, RelativePath = "Files/chara/second.tex" }, false);
        File.WriteAllBytes(Path.Combine(f.Service.Sessions.Single(x => x.Id == second).Directory, "Red.tga"), Tga(8, 8, 61));
        await f.Service.ProcessPendingAsync(true);
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 62));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.VariantCommits == 1 && f.Backend.Commits == 2 && f.Service.Sessions.All(x => !x.Conflict),
            "another session's variant group in the same mod doesn't stop this session");

        var encodes = f.Backend.Encodes;
        EditMeta(meta => meta["DefaultData"]!["Files"]!["chara/test.tex"] = "Files/chara/elsewhere.tex");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 63));
        await f.Service.ProcessPendingAsync(true);
        var conflicted = f.Service.Sessions.Single(x => x.Id == id);
        Check(f.Backend.Commits == 2 && f.Backend.Encodes == encodes && conflicted is { Conflict: true, Paused: true },
            "once the mod maps the texture to another file, a save stops with a conflict before encoding");
        await RejectAsync(() => f.Service.ReconnectAsync(id), "reconnecting is refused while the mod doesn't use the file");
        EditMeta(meta => meta["DefaultData"]!["Files"]!["chara/test.tex"] = "Files/chara/test.tex");
        await f.Service.ReconnectAsync(id);
        Check(f.Service.Sessions.Single(x => x.Id == id) is { Conflict: false, Paused: false }, "reconnecting takes the session back");
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 3 && File.ReadAllBytes(f.Backend.Target)[80] == 63, "the save the conflict stopped goes through after reconnecting");

        var external = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 99);
        File.WriteAllBytes(f.Backend.Target, external);
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 64));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Service.Sessions.Single(x => x.Id == id).Conflict && File.ReadAllBytes(f.Backend.Target).SequenceEqual(external),
            "a texture file another program changed stops the save with a conflict");
        await f.Service.ReconnectAsync(id);
        await f.Service.ProcessPendingAsync(true);
        var reconnected = f.Service.Sessions.Single(x => x.Id == id);
        Check(!reconnected.Conflict && File.ReadAllBytes(f.Backend.Target)[80] == 64 && File.ReadAllBytes(reconnected.LastBackup).SequenceEqual(external),
            "after reconnecting, the save goes over the other program's file and backs it up first");

        // Earlier versions kept a hash of all of meta.json.
        f.Service.Dispose();
        await f.Service.Completion;
        var catalogPath = Path.Combine(f.ConfigDir, "TextureSessions.json");
        var catalog = JsonNode.Parse(File.ReadAllText(catalogPath))!.AsArray();
        foreach (var entry in catalog)
            entry!["MappingFingerprint"] = TextureFiles.Hash(File.ReadAllBytes(metaPath));
        File.WriteAllText(catalogPath, catalog.ToJsonString());
        EditMeta(meta => meta["LastWrite"] = DateTime.UtcNow.AddMinutes(10).ToString("O"));
        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        File.WriteAllBytes(restarted.Sessions.Single(x => x.Id == id).WorkingFile, Tga(8, 8, 65));
        await restarted.ProcessPendingAsync(true);
        var legacy = restarted.Sessions.Single(x => x.Id == id);
        Check(!legacy.Conflict && File.ReadAllBytes(f.Backend.Target)[80] == 65 && legacy.MappingFingerprint.StartsWith("paths:", StringComparison.Ordinal),
            "a session from an earlier version still saves after meta.json changed, and takes the new fingerprint");
    }

    /// <summary>
    /// A save that can't go through right now, while Penumbra loads or doesn't list the mod,
    /// waits without encoding and goes through later. It never turns into a conflict.
    /// </summary>
    private static async Task WaitingAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        f.Backend.Wait = "Penumbra isn't available right now.";
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 66));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0 && f.Backend.Encodes == 0 && f.Service.Sessions.Single() is { Waiting: true, Conflict: false, Paused: false },
            "a save that has to wait encodes nothing, without a conflict");
        f.Backend.Wait = null;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Waiting: false, Conflict: false }, "the waiting save goes through once it can");

        // Painter sends aren't tried again: the send says why, and the session carries on.
        f.Backend.Wait = "Penumbra doesn't list the texture's mod right now.";
        var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 67))], CancellationToken.None);
        Check(results.Single() is { Outcome: ExternalTextureOutcome.Failed } r && r.Message == f.Backend.Wait &&
              f.Service.Sessions.Single() is { Waiting: false, Conflict: false, Paused: false },
            "a Substance Painter texture that can't be applied now fails that send without stopping the session");
        f.Backend.Wait = null;
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 67))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Applied && f.Backend.Commits == 2, "sending it again applies it");

        File.WriteAllBytes(f.Backend.Target, Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 98));
        await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 68))], CancellationToken.None);
        var status = f.Service.Sessions.Single().Status;
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 68))], CancellationToken.None);
        Check(f.Service.Sessions.Single() is { Conflict: true } c && c.Status == status && results.Single().Message == status,
            "sending to a conflicted session again reports the conflict as it was");
        await f.Service.ReconnectAsync(id);
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 68))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Applied && File.ReadAllBytes(f.Backend.Target)[80] == 68,
            "after reconnecting, Painter's texture is applied");
    }

    /// <summary>
    /// A waiting save is checked again on each retry, but its TGA is only read and converted again once
    /// the save can go through. The same goes for a variant.
    /// </summary>
    private static async Task WaitingRetriesAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true);
        await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var red = Path.Combine(s.Directory, "Red.tga");
        f.Backend.Wait = "Penumbra isn't available right now.";
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 66));
        File.WriteAllBytes(red, Tga(8, 8, 79));
        await f.Service.ProcessPendingAsync(true);
        var conversions = f.Backend.Conversions;
        var checks = f.Backend.Checks;
        // Reading either file would fail while it's locked.
        using (new FileStream(s.WorkingFile, FileMode.Open, FileAccess.Read, FileShare.None))
        using (new FileStream(red, FileMode.Open, FileAccess.Read, FileShare.None))
            await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Checks == checks + 2 && f.Backend.Conversions == conversions && f.Service.Sessions.Single().Waiting,
            "retrying a waiting save checks again without reading or converting the working or variant TGA");
        f.Backend.Wait = null;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && f.Backend.VariantCommits == 1 && !f.Service.Sessions.Single().Waiting,
            "once the check passes, both waiting saves go through");
    }

    /// <summary>
    /// Saves waiting for Penumbra to list the session's mod again pause the session after a while, so it
    /// doesn't try again forever. Waiting for Penumbra itself never pauses it.
    /// </summary>
    private static async Task UnlistedModPauseAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        f.Service.UnlistedModPause = TimeSpan.Zero;
        f.Backend.Wait = "Penumbra isn't available right now.";
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 66));
        await f.Service.ProcessPendingAsync(true);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Service.Sessions.Single() is { Waiting: true, Paused: false }, "waiting for Penumbra itself never pauses the session");

        f.Service.UnlistedModPause = TimeSpan.FromMinutes(5);
        f.Backend.Wait = "Penumbra doesn't list the texture's mod right now.";
        f.Backend.ModUnlisted = true;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Service.Sessions.Single() is { Waiting: true, Paused: false }, "a session whose mod Penumbra doesn't list waits at first");
        f.Service.UnlistedModPause = TimeSpan.Zero;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0 && f.Service.Sessions.Single() is { Paused: true, Waiting: false, Conflict: false },
            "after a while of that, the session pauses");
        var checks = f.Backend.Checks;
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Checks == checks, "a paused session isn't tried again");

        f.Backend.Wait = null;
        f.Backend.ModUnlisted = false;
        await f.Service.SetPausedAsync(id, false);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1 && f.Service.Sessions.Single() is { Paused: false, Waiting: false },
            "Resume saves once Penumbra lists the mod again");
    }

    private static async Task CacheCleanupAsync(string root)
    {
        Check(new Configuration().CacheRetention == TimeSpan.FromDays(7) &&
              new Configuration { CacheCleanupDays = 3 }.CacheRetentionDays == Configuration.MinCacheCleanupDays &&
              new Configuration { CacheCleanupDays = 30 }.CacheRetentionDays == 30 &&
              new Configuration { CacheCleanupDays = 365 }.CacheRetention == TimeSpan.FromDays(Configuration.MaxCacheCleanupDays),
            "cache cleanup keeps files 7 days by default, settable from 7 to 90");

        using (var f = new Fixture(Path.Combine(root, "stale"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory),
                "automatic cleanup removes stale paused texture sessions");
        }

        using (var f = new Fixture(Path.Combine(root, "unsaved"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 99));
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 0 && Directory.Exists(s.Directory),
                "automatic cleanup retains stale sessions with unsaved TGA changes");
            await f.Service.DiscardAsync(s.Id);
        }

        using (var f = new Fixture(Path.Combine(root, "artist-source"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            File.WriteAllBytes(Path.Combine(s.Directory, "artist-source.psd"), [1, 2, 3]);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 0 && File.Exists(Path.Combine(s.Directory, "artist-source.psd")),
                "automatic cleanup retains stale sessions with artist source documents");
            await f.Service.DiscardAsync(s.Id);
        }

        using (var f = new Fixture(Path.Combine(root, "disabled"), (uint)TexFile.TextureFormat.BC7))
        {
            f.Config.AutomaticCacheCleanup = false;
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 0 && Directory.Exists(s.Directory),
                "disabled automatic cleanup retains stale texture sessions");
            await f.Service.DiscardAsync(s.Id);
        }

        using (var f = new Fixture(Path.Combine(root, "background"), (uint)TexFile.TextureFormat.BC7,
            watch: true, cleanupInterval: TimeSpan.FromMilliseconds(100)))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            SetStale(s.Directory);
            for (var i = 0; i < 20 && Directory.Exists(s.Directory); i++) await Task.Delay(100);
            Check(!Directory.Exists(s.Directory), "background cleanup removes stale paused texture sessions");
        }
    }

    /// <summary> Clean up all sessions removes every working folder; a session whose files are in use stays listed. </summary>
    private static async Task DiscardAllAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var firstId = await f.Service.StartAsync(f.Request, false);
        var secondTarget = Path.Combine(f.Backend.ModRoot, "Files", "chara", "second.tex");
        var secondId = await f.Service.StartAsync(new TextureEditRequest("chara/second.tex", secondTarget, "Mod", f.Backend.ModRoot,
            "Files/chara/second.tex", null, 0), false);
        await f.Service.SetPausedAsync(secondId, true);
        var first = f.Service.Sessions.Single(s => s.Id == firstId);
        var second = f.Service.Sessions.Single(s => s.Id == secondId);
        File.WriteAllBytes(Path.Combine(second.Directory, "artist-source.psd"), [1, 2, 3]);

        var locked = Path.Combine(first.Directory, "open-in-editor.psd");
        IReadOnlyList<string> kept;
        using (new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            kept = await f.Service.DiscardAllAsync();
        Check(kept.Count == 1 && f.Service.Sessions.Select(s => s.Id).SequenceEqual([firstId]),
            "clean up all reports a session whose files are in use and keeps it listed");
        Check(!Directory.Exists(second.Directory), "clean up all deletes the other working folders, artist documents included");
        using (var restored = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false))
            Check(restored.Sessions.Select(s => s.Id).SequenceEqual([firstId]), "the catalog keeps only the session that stayed");

        kept = await f.Service.DiscardAllAsync();
        Check(kept.Count == 0 && f.Service.Sessions.Count == 0 && !Directory.Exists(first.Directory),
            "cleaning up again once the files are closed removes the rest");
        Check(File.Exists(f.Backend.Target) && File.Exists(secondTarget), "clean up all leaves the mod files alone");
    }

    /// <summary> Textures Substance Painter sends back are applied as one batch through their sessions. </summary>
    private static async Task PainterBatchAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var job = Guid.NewGuid();
        var firstId = await f.Service.StartAsync(f.Request with { JobId = job }, false);
        var secondTarget = Path.Combine(f.Backend.ModRoot, "Files", "chara", "second.tex");
        var secondId = await f.Service.StartAsync(new TextureEditRequest("chara/second.tex", secondTarget, "Mod", f.Backend.ModRoot,
            "Files/chara/second.tex", null, 0, JobId: job), false);
        Check(firstId != secondId && f.Service.Sessions.Count == 2, "a Painter project opens one session per texture");

        var red = Tga(8, 8, 77);
        var blue = Tga(8, 8, 88);
        var refreshes = f.Backend.Refreshes;
        var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(firstId, red), new ExternalTextureSave(secondId, blue)], CancellationToken.None);
        Check(results.All(r => r.Outcome == ExternalTextureOutcome.Applied) && f.Backend.Commits == 2, "both exported textures are committed");
        Check(f.Backend.Refreshes == refreshes + 1 && f.Backend.RefreshedMods[^1] == 1, "the batch reloads its mod once and redraws once");
        Check(File.ReadAllBytes(f.Backend.Target)[80] == 77 && File.ReadAllBytes(secondTarget)[80] == 88, "each session wrote its own file");
        var first = f.Service.Sessions.Single(s => s.Id == firstId);
        Check(File.ReadAllBytes(first.WorkingFile).SequenceEqual(red) && first.WorkingHash == TextureFiles.Hash(red),
            "the applied image replaces the working TGA");

        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(firstId, red), new ExternalTextureSave(secondId, blue)], CancellationToken.None);
        Check(results.All(r => r.Outcome == ExternalTextureOutcome.Unchanged) && f.Backend.Commits == 2 && f.Backend.Refreshes == refreshes + 1,
            "sending the same pixels again commits and redraws nothing");

        await f.Service.ProcessPendingAsync(force: true);
        Check(f.Backend.Commits == 2, "the watcher treats the mirrored working TGA as already saved");

        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(firstId, null)], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Restored && File.ReadAllBytes(f.Backend.Target).SequenceEqual(f.Backend.Original),
            "matching Painter's untouched export restores the captured original exactly");
        Check(File.ReadAllBytes(secondTarget)[80] == 88, "a restore leaves the project's other textures alone");
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(firstId, null)], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Unchanged, "restoring an untouched texture does nothing");

        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(Guid.NewGuid(), red)], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Failed, "a missing session is reported, not thrown");
        var secondBefore = File.ReadAllBytes(secondTarget);
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(secondId, Tga(6, 8, 1))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Failed && File.ReadAllBytes(secondTarget).SequenceEqual(secondBefore),
            "an image whose side isn't a multiple of 4 is refused");

        // A Painter project keeps its sessions even when they look stale.
        f.Service.KeepSession = id => id == firstId;
        await f.Service.SetPausedAsync(firstId, true);
        await f.Service.SetPausedAsync(secondId, true);
        SetStale(first.Directory);
        SetStale(f.Service.Sessions.Single(s => s.Id == secondId).Directory);
        await f.Service.CleanupStaleSessionsAsync();
        Check(f.Service.Sessions.Any(s => s.Id == firstId), "cleanup keeps sessions a Painter project links");
        Check(TextureEditService.IsReusableFor(first with { PixelHash = "x", NewModName = "M", CollectionId = Guid.NewGuid(), ObjectIndex = null }, f.Request with { ModDirectory = "", JobId = job }) &&
              !TextureEditService.IsReusableFor(first with { PixelHash = "x", NewModName = "M", CollectionId = Guid.NewGuid(), ObjectIndex = null }, f.Request with { ModDirectory = "" }),
            "a vanilla session is only reused inside its own Painter project");
        // Game Files edits vanilla textures without an actor: the session keeps none, only the collection.
        var gameFilesSession = first with { PixelHash = "x", NewModName = "M", CollectionId = Guid.NewGuid(), ObjectIndex = null, ActorAddress = 0, JobId = null };
        var gameFilesRequest = f.Request with { ModDirectory = "", ObjectIndex = null, ActorAddress = 0, JobId = null, CollectionObjectIndex = 0 };
        Check(TextureEditService.IsReusableFor(gameFilesSession, gameFilesRequest) &&
              !TextureEditService.IsReusableFor(gameFilesSession, gameFilesRequest with { ObjectIndex = 0, ActorAddress = 1234 }) &&
              !TextureEditService.IsReusableFor(gameFilesSession with { CollectionId = null }, gameFilesRequest),
            "a vanilla texture opened from Game Files reuses its actor-less session, not an On Screen one");
    }

    /// <summary> A conversion that hangs fails its own action; the queue goes on, and what it writes later is never taken and doesn't stay. </summary>
    private static async Task StuckConversionAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var stuck = new TaskCompletionSource();
        var started = "";
        f.Backend.Convert = (output, _) => TextureModBackend.ConvertWithinAsync(output, file => { started = file; return stuck.Task; }, TimeSpan.FromMilliseconds(50));
        var opening = f.Service.StartAsync(f.Request, false);
        await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(30)));
        Check(opening.Exception?.InnerException is TimeoutException, "opening a texture whose conversion hangs fails instead of waiting for it");
        var failed = f.Service.Sessions.Single();
        Check(Path.GetDirectoryName(started) == failed.Directory && !TextureEditService.IsVariantFileName(failed, Path.GetFileName(started)),
            "the conversion writes beside its output, under a name that is no variant");

        // Every other conversion works, through the same step, and the queue is free.
        f.Backend.Convert = (output, write) => TextureModBackend.ConvertWithinAsync(output, file => { write(file); return Task.CompletedTask; }, TimeSpan.FromMinutes(1));
        var id = await f.Service.StartAsync(f.Request, false).WaitAsync(TimeSpan.FromSeconds(30));
        var s = f.Service.Sessions.Single(item => item.Id == id);
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 61));
        await f.Service.ProcessPendingAsync(true).WaitAsync(TimeSpan.FromSeconds(30));
        Check(f.Backend.Commits == 1 && File.ReadAllBytes(f.Backend.Target)[80] == 61, "another texture opens and saves meanwhile");
        Check(!Directory.EnumerateFiles(s.Directory, "*" + TextureModBackend.ConvertingExtension, SearchOption.AllDirectories).Any(), "a finished conversion leaves only its output");

        File.WriteAllBytes(started, Tga(8, 8, 99));
        stuck.SetResult();
        for (var i = 0; i < 100 && File.Exists(started); i++) await Task.Delay(50);
        Check(!File.Exists(started) && !File.Exists(failed.WorkingFile), "what an abandoned conversion writes in the end is deleted, not taken for its output");

        var output = Path.Combine(root, "failed.tex");
        await RejectAsync(() => TextureModBackend.ConvertWithinAsync(output, file => { File.WriteAllText(file, "half"); return Task.FromException(new IOException("stopped")); },
            TimeSpan.FromMinutes(1)), "a conversion that fails keeps its own error");
        Check(!File.Exists(output) && !Directory.EnumerateFiles(root).Any(), "and leaves no half-written file");

        // The game closing during a conversion can leave its file.
        await f.Service.SetPausedAsync(id, true);
        File.WriteAllBytes(Path.Combine(s.Directory, Guid.NewGuid().ToString("N") + TextureModBackend.ConvertingExtension), [1]);
        SetStale(s.Directory);
        await f.Service.CleanupStaleSessionsAsync();
        Check(!Directory.Exists(s.Directory), "a leftover conversion file doesn't keep a stale session from automatic cleanup");
    }

    /// <param name="modelRead"> Runs when a send reads its model, before it gets it. </param>
    private static PainterJobService PainterService(Fixture f, PainterJobStore store, Func<Task>? modelRead = null)
    {
        async Task<byte[]?> ReadModel(string path, CancellationToken token)
        {
            if (modelRead is not null) await modelRead();
            return PreviewScenarios.SyntheticModel(out _);
        }
        return new PainterJobService(f.Config, f.Service, new PainterProjectBuilder(null!, ReadModel, (_, _) => { }), new PainterClient(), store, ReadModel, (_, _) => { });
    }

    /// <summary> A saved Painter project over these sessions, with files in its cache folder; its textures are t0, t1 and so on. </summary>
    private static PainterJob PainterProject(Fixture f, PainterJobStore store, params (Guid Session, bool Reused)[] sessions)
    {
        var job = new PainterJob
        {
            Id = Guid.NewGuid(), Capability = PainterJobStore.NewCapability(), DisplayName = "Ring",
            Targets = sessions.Select((session, i) => new PainterTarget
            {
                Key = "t" + i, GamePath = $"chara/t{i}.tex", SessionId = session.Session, SessionReused = session.Reused, Width = 8, Height = 8, Protect = true,
                Coverage = [new PainterCoverageModel("chara/ring.mdl", true, [0])],
            }).ToList(),
        };
        store.Save(job);
        Directory.CreateDirectory(PainterFolder(f, job));
        File.WriteAllText(Path.Combine(PainterFolder(f, job), "job.json"), "{}");
        return job;
    }

    private static string PainterFolder(Fixture f, PainterJob job)
        => PainterJobService.JobDirectory(TextureFiles.CacheRootFor(f.Config.TextureCacheDirectory), job.Id);

    /// <summary> Exports one texture as Painter does and sends it; <paramref name="key"/> is what the request calls it. </summary>
    private static (int Status, string Folder) PainterSend(Fixture f, PainterJobService painter, PainterJob job, string sendId, byte value, string key = "t0",
        int width = 8)
    {
        var folder = Path.Combine(PainterFolder(f, job), "export", sendId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "t0.tga");
        File.WriteAllBytes(path, Tga(width, 8, value));
        return (painter.Handle("/painter/send", JsonSerializer.SerializeToUtf8Bytes(new
        {
            jobId = job.Id.ToString("N"), capability = job.Capability, sendId, files = new[] { new { key, path } },
        })).Status, folder);
    }

    /// <summary> The finished send's result for its one texture. </summary>
    private static async Task<(string Outcome, string Message)> PainterResultAsync(PainterJobService painter, PainterJob job, string sendId)
    {
        for (var i = 0; i < 600; i++)
        {
            var body = JsonNode.Parse(painter.Handle("/painter/send/status", JsonSerializer.SerializeToUtf8Bytes(new
            {
                jobId = job.Id.ToString("N"), capability = job.Capability, sendId,
            })).Body)!;
            if (body["state"]?.GetValue<string>() is not "pending")
                return body["results"]?.AsArray() is [{ } only] ? (only["outcome"]!.GetValue<string>(), only["message"]!.GetValue<string>()) : ("", body.ToJsonString());
            await Task.Delay(50);
        }
        return ("", "still pending");
    }

    /// <summary> Discarding a Painter project waits for the Texture Editor to close the project's own session, and changes nothing until then. </summary>
    private static async Task PainterDiscardWaitsAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        async Task<Guid> Open(string name) => await f.Service.StartAsync(f.Request with
        {
            GamePath = $"chara/{name}.tex", ActualPath = Path.Combine(f.Backend.ModRoot, "Files", "chara", name + ".tex"), RelativePath = $"Files/chara/{name}.tex",
        }, false);
        Guid first = await Open("first"), second = await Open("second"), reused = await Open("reused");
        var store = new PainterJobStore(f.ConfigDir);
        using var painter = PainterService(f, store);
        var job = PainterProject(f, store, (first, false), (second, false), (reused, true));

        Check(f.Service.Claim(second), "the Texture Editor holds one of the project's sessions");
        await RefusedWhileClaimedAsync(() => painter.DiscardAsync(job.Id), "discarding a Painter project waits for the Texture Editor");
        Check(store.Find(job.Id) is not null && f.Service.Sessions.Count == 3 && Directory.Exists(PainterFolder(f, job)),
            "a refused discard keeps the project, its sessions and its cache folder");
        if (store.Find(job.Id) is null) return;

        PainterProject(f, store, (second, true));
        Check(f.Service.Claim(reused), "the Texture Editor holds a session the project only reused, and one another project reuses");
        await painter.DiscardAsync(job.Id);
        Check(store.Find(job.Id) is null && f.Service.Sessions.Select(s => s.Id).ToHashSet().SetEquals([second, reused]) && !Directory.Exists(PainterFolder(f, job)),
            "which don't hold up the discard, as those sessions stay");
    }

    /// <summary>
    /// A Painter send fills in the texels outside the project's UV islands from the working TGA, so it is refused while a paused
    /// session's TGA holds edits that were never saved; a TGA as it was saved, or as a Restore kept it, is fine.
    /// </summary>
    private static async Task PainterSendKeepsUnsavedEditsOutAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var store = new PainterJobStore(f.ConfigDir);
        using var painter = PainterService(f, store);
        var job = PainterProject(f, store, (id, false));
        async Task<(string Outcome, string Message)> Send(byte value)
        {
            var sendId = Guid.NewGuid().ToString("N");
            Check(PainterSend(f, painter, job, sendId, value).Status == 202, "the send is taken");
            return await PainterResultAsync(painter, job, sendId);
        }

        var s = f.Service.Sessions.Single();
        await f.Service.SetPausedAsync(id, true);
        var edited = Tga(8, 8, 55);
        File.WriteAllBytes(s.WorkingFile, edited);
        var (outcome, message) = await Send(77);
        Check(outcome == "failed", $"a Painter send over a paused session's unsaved TGA edits is refused ({outcome}: {message})");
        Check(f.Backend.Commits == 0 && File.ReadAllBytes(f.Backend.Target).SequenceEqual(f.Backend.Original) &&
              File.ReadAllBytes(s.WorkingFile).SequenceEqual(edited) && f.Service.Sessions.Single().Paused,
            "the refused send leaves the mod, the TGA and the pause alone");

        await f.Service.SetPausedAsync(id, false);
        await f.Service.ProcessPendingAsync(true);
        await f.Service.SetPausedAsync(id, true);
        Check((await Send(77)).Outcome == "applied" && File.ReadAllBytes(f.Backend.Target)[80] == 77,
            "once the edits are saved, a send to the paused session goes through");
        await f.Service.RestoreAsync(id);
        Check((await Send(88)).Outcome == "applied" && File.ReadAllBytes(f.Backend.Target)[80] == 88, "a send after a Restore still goes over the restored file");
    }

    /// <summary> A send refused before it starts takes its exported TGAs with it, but never those of another send with its id. </summary>
    private static async Task PainterRefusedSendAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var store = new PainterJobStore(f.ConfigDir);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously), modelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var painter = PainterService(f, store, () => { reading.TrySetResult(); return modelReady.Task; });
        var job = PainterProject(f, store, (id, false));

        var (status, folder) = PainterSend(f, painter, job, Guid.NewGuid().ToString("N"), 77, "unknown");
        Check(status == 400 && !Directory.Exists(folder) && File.Exists(Path.Combine(PainterFolder(f, job), "job.json")),
            "a refused send's exported TGAs are deleted, and nothing else of the project");

        var sendId = "ab" + Guid.NewGuid().ToString("N")[2..];
        (status, folder) = PainterSend(f, painter, job, sendId, 77);
        Check(status == 202, "a good send starts");
        // It has read its TGAs by then, so the requests below can write theirs over them.
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(PainterSend(f, painter, job, sendId, 77, "unknown").Status >= 400 &&
              PainterSend(f, painter, job, sendId.ToUpperInvariant(), 77, "unknown").Status >= 400 && File.Exists(Path.Combine(folder, "t0.tga")),
            "a refused request with a running send's id, in either case, leaves that send's files");
        modelReady.SetResult();
        Check((await PainterResultAsync(painter, job, sendId)).Outcome == "applied" && !Directory.Exists(folder), "the running send is applied and removes its files");
        Check(PainterSend(f, painter, job, sendId, 77, "unknown").Status == 409 && File.Exists(Path.Combine(folder, "t0.tga")),
            "a request with a finished send's id is refused without deleting anything");
    }

    /// <summary> Every send exports all textures: one the project never changed keeps what another feature wrote since, and undoing all paint still restores. </summary>
    private static async Task PainterUnpaintedTextureAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        foreach (var reused in new[] { false, true })
        {
            var history = new HistoryLog(null);
            using var f = new Fixture(Path.Combine(root, reused ? "reused" : "own"), bc7, history: history);
            var id = await f.Service.StartAsync(f.Request, false);
            var store = new PainterJobStore(f.ConfigDir);
            using var painter = PainterService(f, store);
            var job = PainterProject(f, store, (id, reused));
            const byte untouched = 40;
            store.Update(() =>
            {
                job.Targets[0].BaselineHash = TgaImage.Read(Tga(8, 8, untouched)).PixelHash();
                job.Targets[0].Sent = false;
            });
            async Task<string> Send(byte value)
            {
                var sendId = Guid.NewGuid().ToString("N");
                Check(PainterSend(f, painter, job, sendId, value).Status == 202, "the send is taken");
                return (await PainterResultAsync(painter, job, sendId)).Outcome;
            }
            byte[] SeamFix(byte value)
            {
                var before = TextureFiles.Hash(File.ReadAllBytes(f.Backend.Target));
                var bytes = Tex(bc7, 8, 8, 4, value);
                File.WriteAllBytes(f.Backend.Target, bytes);
                history.Add(OwnWrite(HistorySource.SkinSeam, f, TestRelative, before, TextureFiles.Hash(bytes)));
                return bytes;
            }

            var what = reused ? "a reused session's texture" : "a texture";
            var seamFixed = SeamFix(83);
            Check(await Send(untouched) == "unchanged" && await Send(untouched) == "unchanged" && File.ReadAllBytes(f.Backend.Target).SequenceEqual(seamFixed) &&
                  f.Backend.Commits == 0, $"painter unpainted: {what} never painted keeps a skin seam fix made since");

            Check(await Send(77) == "applied" && new PainterJobStore(f.ConfigDir) is var reopened && Loaded(reopened).Targets[0].Sent == true,
                $"painter unpainted: {what} painted since is sent, which is remembered");
            Check(await Send(untouched) == (reused ? "applied" : "restored") &&
                  File.ReadAllBytes(f.Backend.Target)[80] == (reused ? untouched : f.Backend.Original[80]),
                $"painter unpainted: undoing all paint puts {what} back");
            seamFixed = SeamFix(84);
            Check(await Send(untouched) == "unchanged" && File.ReadAllBytes(f.Backend.Target).SequenceEqual(seamFixed),
                $"painter unpainted: once back, {what} keeps later fixes again");

            // A project from before this was kept: a send it made may have painted the texture.
            if (reused) continue;
            store.Update(() => job.Targets[0].Sent = null);
            Check(await Send(untouched) == "restored", "painter unpainted: an older project that sent before still puts a texture back");

            PainterJob Loaded(PainterJobStore from)
            {
                from.Load();
                return from.Find(job.Id)!;
            }
        }
    }

    /// <summary> Painter works in powers of two: a texture of another size is sent back larger, and any other size difference is refused. </summary>
    private static async Task PainterResizedTextureAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(12, 8, 50));
        await f.Service.ProcessPendingAsync(true);
        var store = new PainterJobStore(f.ConfigDir);
        using var painter = PainterService(f, store);
        var job = PainterProject(f, store, (id, true));
        job = job with { Targets = [job.Targets[0] with { Width = 16, ExportWidth = 16, ExportHeight = 8 }] };
        store.Save(job);
        async Task<(string Outcome, string Message)> Send(byte value)
        {
            var sendId = Guid.NewGuid().ToString("N");
            Check(PainterSend(f, painter, job, sendId, value, width: 16).Status == 202, "the send is taken");
            return await PainterResultAsync(painter, job, sendId);
        }

        var (outcome, message) = await Send(77);
        var pixels = TgaImage.Read(File.ReadAllBytes(s.WorkingFile));
        Check(outcome == "applied" && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 16, Height: 8 } && pixels.Width == 16 &&
              pixels.Pixels.Contains((byte)77) && pixels.Pixels.All(value => value is 77 or 50),
            $"painter size: a 12 × 8 texture takes Painter's 16 × 8 and keeps its texels outside the islands ({outcome}: {message})");
        Check((await Send(78)).Outcome == "applied", "painter size: and the next send goes through too");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 51));
        await f.Service.ProcessPendingAsync(true);
        Check((await Send(79)).Outcome == "failed" && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 8, Height: 8 },
            "painter size: a texture resized since is still refused");
    }

    /// <summary> A texture too small to paint on takes its set's size with the first send, also after its small original came back. </summary>
    private static async Task PainterSmallTextureAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, original: Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 1, 12));
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var store = new PainterJobStore(f.ConfigDir);
        using var painter = PainterService(f, store);
        var job = PainterProject(f, store, (id, true));
        job = job with { Targets = [job.Targets[0] with { Width = 16, ExportWidth = 16, ExportHeight = 8, SourceWidth = 8, SourceHeight = 8 }] };
        store.Save(job);
        async Task<(string Outcome, string Message)> Send(byte value)
        {
            var sendId = Guid.NewGuid().ToString("N");
            Check(PainterSend(f, painter, job, sendId, value, width: 16).Status == 202, "the send is taken");
            return await PainterResultAsync(painter, job, sendId);
        }

        var (outcome, message) = await Send(77);
        var pixels = TgaImage.Read(File.ReadAllBytes(s.WorkingFile));
        Check(outcome == "applied" && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 16, Height: 8 } && pixels.Width == 16 &&
              pixels.Pixels.Contains((byte)77) && pixels.Pixels.All(value => value is 77 or 12),
            $"painter small: an 8 × 8 texture takes its set's 16 × 8 and keeps its texels outside the islands ({outcome}: {message})");
        Check(TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Mips > 1, "painter small: once larger it has mipmaps, which it came without");
        Check((await Send(78)).Outcome == "applied", "painter small: the next send goes over the larger texture");
        Check(TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Mips > 1, "painter small: and keeps its mipmaps");
        // As a send with all paint undone does.
        await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, null)], CancellationToken.None);
        Check(TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 8, Height: 8 } && (await Send(79)).Outcome == "applied" &&
              TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 16, Height: 8 }, "painter small: a send after the original came back grows it again");
        File.WriteAllBytes(s.WorkingFile, Tga(4, 8, 51));
        await f.Service.ProcessPendingAsync(true);
        Check((await Send(80)).Outcome == "failed" && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 4, Height: 8 },
            "painter small: a texture resized since to another size is refused");
    }

    /// <summary> A project's sends cover the UVs it was made with, whatever became of its model. </summary>
    private static async Task PainterSavedUvsAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var store = new PainterJobStore(f.ConfigDir);
        var reads = 0;
        using var painter = PainterService(f, store, () => { reads++; return Task.CompletedTask; });
        var job = PainterProject(f, store, (id, false));
        async Task<(string Outcome, string Message)> Send(byte value)
        {
            var sendId = Guid.NewGuid().ToString("N");
            Check(PainterSend(f, painter, job, sendId, value).Status == 202, "the send is taken");
            return await PainterResultAsync(painter, job, sendId);
        }
        // The texture's first and last texel: the model the service reads covers the first corner only, the project's own UVs both.
        (byte First, byte Last) Corners()
        {
            var pixels = TgaImage.Read(File.ReadAllBytes(f.Service.Sessions.Single().WorkingFile)).Pixels;
            return (pixels[0], pixels[^4]);
        }

        store.Save(job, new Dictionary<string, System.Numerics.Vector2[]>
        {
            [""] = [new(0, 0), new(0.1f, 0), new(0.1f, 0.1f), new(0.8f, 0.8f), new(0.95f, 0.8f), new(0.95f, 0.95f)],
        });
        var (outcome, message) = await Send(77);
        Check(outcome == "applied" && reads == 0 && Corners() == (77, 77), $"painter UVs: a send covers the UVs saved with the project, not its model's now ({outcome}: {message})");
        var file = Directory.EnumerateFiles(f.ConfigDir, job.Id.ToString("N") + ".bin", SearchOption.AllDirectories).Single();
        File.Delete(file);
        Check((await Send(78)).Outcome == "applied" && reads == 1 && Corners() == (78, 77), "painter UVs: a project from before they were saved still reads its model");
        File.WriteAllBytes(file, [1]);
        Check((await Send(79)).Outcome != "applied" && Corners() == (78, 77), "painter UVs: damaged saved UVs stop the send");
    }

    /// <summary>
    /// Materials point at blank game textures such as white.tex without shipping them. None opens
    /// for editing, and a session opened before that rule never writes one.
    /// </summary>
    private static async Task SharedTexturesAsync(string root)
    {
        Check(SharedTextures.IsBlank("chara/common/texture/white.tex") && SharedTextures.IsBlank("--chara/common/texture/White.tex") &&
              SharedTextures.IsBlank("common/graphics/texture/dummy.tex") && SharedTextures.IsBlank("bgcommon/texture/dummy_n.tex") &&
              !SharedTextures.IsBlank("chara/human/c0801/obj/face/f0002/common/texture/white.tex"),
            "the game's blank textures are recognized by game path, also with a leading --");
        Check(SharedTextures.EditBlock("chara/common/texture/white.tex", vanilla: false).Length > 0 &&
              SharedTextures.EditBlock("chara/common/texture/eye/eye01_base.tex", vanilla: true).Length > 0 &&
              SharedTextures.EditBlock("chara/common/texture/eye/eye01_base.tex", vanilla: false).Length == 0 &&
              SharedTextures.EditBlock("chara/equipment/e0001/texture/v01_c0101e0001_top_base.tex", vanilla: true).Length == 0,
            "blank textures are never editable, other shared game textures only when a mod ships its own file");

        using (var f = new Fixture(Path.Combine(root, "open"), (uint)TexFile.TextureFormat.BC1))
        {
            var white = f.Request with { GamePath = "chara/common/texture/white.tex", RelativePath = "Files/chara/common/texture/white.tex" };
            await RejectAsync(() => f.Service.StartAsync(white, false), "a mod's copy of white.tex doesn't open for editing");
            await RejectAsync(() => f.Service.StartAsync(white with { ModDirectory = "", NewModName = "White" }, false),
                "the game's white.tex doesn't open into a new mod");
            await RejectAsync(() => f.Service.StartAsync(f.Request with { GamePath = "chara/common/texture/eye/eye01_base.tex", ModDirectory = "", NewModName = "Eye" }, false),
                "a shared game texture doesn't open into a new mod");
            Check(f.Service.Sessions.Count == 0 && f.Backend.Commits == 0, "a refused texture leaves no session behind");
            await f.Service.StartAsync(f.Request with { GamePath = "chara/common/texture/eye/eye01_base.tex", RelativePath = "Files/chara/common/texture/eye/eye01_base.tex" }, false);
            Check(f.Service.Sessions.Count == 1, "an eye mod's own texture under chara/common still opens");
        }

        using var old = new Fixture(Path.Combine(root, "old"), (uint)TexFile.TextureFormat.BC1);
        var painted = await old.Service.StartAsync(old.Request, false);
        TextureEditRequest Other(string name) => old.Request with
        {
            GamePath = $"chara/{name}.tex", ActualPath = Path.Combine(old.Backend.ModRoot, "Files", "chara", name + ".tex"), RelativePath = $"Files/chara/{name}.tex",
        };
        var saved = await old.Service.StartAsync(Other("second"), false);
        var variant = await old.Service.StartAsync(Other("third"), false);
        old.Service.Dispose();
        await old.Service.Completion;
        // As if these sessions were opened on blank textures by an earlier version.
        var catalogPath = Path.Combine(old.ConfigDir, "TextureSessions.json");
        var catalog = JsonNode.Parse(File.ReadAllText(catalogPath))!.AsArray();
        var blanks = new Dictionary<Guid, string>
        {
            [painted] = "chara/common/texture/white.tex", [saved] = "chara/common/texture/null_normal.tex", [variant] = "bgcommon/texture/dummy_d.tex",
        };
        var targets = new Dictionary<Guid, (string File, byte[] Bytes)>();
        foreach (var entry in catalog)
        {
            var id = entry!["Id"]!.GetValue<Guid>();
            var before = JsonSerializer.Deserialize<TextureEditSession>(entry.ToJsonString())!;
            entry["GamePath"] = blanks[id];
            var after = JsonSerializer.Deserialize<TextureEditSession>(entry.ToJsonString())!;
            // The working TGA is named after the game path; a leftover one would count as a variant.
            File.Move(before.WorkingFile, after.WorkingFile);
            targets[id] = (after.TargetFile, File.ReadAllBytes(after.TargetFile));
        }
        File.WriteAllText(catalogPath, catalog.ToJsonString());
        using var service = new TextureEditService(old.Backend, old.Config, old.ConfigDir, old.Backups, (_, _) => { }, false);
        Check(service.StartupError.Length == 0 && service.Sessions.Count == 3, "sessions on blank textures still load, so their files can be discarded");

        var results = await service.ApplyExternalAsync([new ExternalTextureSave(painted, Tga(8, 8, 71))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Failed && service.Sessions.Single(s => s.Id == painted).Conflict,
            "a Painter send never writes white.tex; its session conflicts");

        await service.SetPausedAsync(saved, false);
        await service.SetPausedAsync(variant, false);
        var savedSession = service.Sessions.Single(s => s.Id == saved);
        File.WriteAllBytes(savedSession.WorkingFile, Tga(8, 8, 72));
        File.WriteAllBytes(Path.Combine(service.Sessions.Single(s => s.Id == variant).Directory, "Red.tga"), Tga(8, 8, 73));
        await service.ProcessPendingAsync(true);
        Check(service.Sessions.Single(s => s.Id == saved).Conflict && service.Sessions.Single(s => s.Id == variant) is { Conflict: true, Variants.Count: 0 },
            "an editor save or a variant of a blank texture conflicts");
        Check(old.Backend.Commits == 0 && old.Backend.VariantCommits == 0 && targets.Values.All(t => File.ReadAllBytes(t.File).SequenceEqual(t.Bytes)),
            "no blank texture's file is written");
    }

    private static async Task RejectAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (IOException) { Check(true, message); return; }
        Check(false, message);
    }

    /// <summary> A Painter project's vanilla textures share one mod, found again by its identifier. </summary>
    private static void PainterJobMod(string root)
    {
        var job = Guid.NewGuid();
        var modRoot = Path.Combine(root, "Painter Top");
        Directory.CreateDirectory(modRoot);
        var first = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 5);
        TextureModBackend.StageGameTextureMod(modRoot, "Painter Top", "chara/equipment/e0001/texture/a_base.tex", first, job);
        Check(ModMetadata.ReadModStableIdentifierForRegression(modRoot) == job, "the project's mod carries the job id as its identifier");
        const string baseFile = "Files/chara/equipment/e0001/texture/a_base.tex", normFile = "Files/chara/equipment/e0001/texture/a_norm.tex";
        var before = TextureModBackend.TextureMappingFingerprint(modRoot, baseFile);
        var unmapped = TextureModBackend.TextureMappingFingerprint(modRoot, normFile);
        TextureModBackend.AddGameTextureToMod(modRoot, "chara/equipment/e0001/texture/a_norm.tex", Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 6));
        var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(modRoot, "meta.json"))).RootElement;
        var files = meta.GetProperty("DefaultData").GetProperty("Files");
        Check(files.GetProperty("chara/equipment/e0001/texture/a_base.tex").GetString() == "Files/chara/equipment/e0001/texture/a_base.tex" &&
              files.GetProperty("chara/equipment/e0001/texture/a_norm.tex").GetString() == "Files/chara/equipment/e0001/texture/a_norm.tex",
            "a later vanilla texture joins the mod's default option");
        Check(File.Exists(Path.Combine(modRoot, "Files", "chara", "equipment", "e0001", "texture", "a_norm.tex")) &&
              TextureModBackend.TextureMappingFingerprint(modRoot, normFile) != unmapped &&
              TextureModBackend.TextureMappingFingerprint(modRoot, baseFile) == before,
            "the file is written; the new file's mapping fingerprint changes and the first texture's stays");
        Check(ModMetadata.ReadModStableIdentifierForRegression(modRoot) == job, "adding a file keeps the identifier");
        PainterJobModRetries(modRoot);
    }

    /// <summary> A save that fails leaves the project's mod as it was, and a file an older failed save left doesn't stop the next one. </summary>
    private static void PainterJobModRetries(string modRoot)
    {
        const string gamePath = "chara/monster/m0001/obj/body/b0001/texture/later.tex";
        var target = Path.Combine(modRoot, "Files", gamePath.Replace('/', Path.DirectorySeparatorChar));
        var metaFile = Path.Combine(modRoot, "meta.json");
        var metaBefore = File.ReadAllBytes(metaFile);
        byte[] Later(byte value) => Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, value);
        Exception? Add(byte value)
        {
            try { TextureModBackend.AddGameTextureToMod(modRoot, gamePath, Later(value)); return null; }
            catch (Exception e) { return e; }
        }
        // A read-only meta.json can't be replaced, so the save fails after its texture was written.
        File.SetAttributes(metaFile, FileAttributes.ReadOnly);
        Exception? failure;
        try { failure = Add(7); }
        finally { File.SetAttributes(metaFile, FileAttributes.Normal); }
        Check(failure is UnauthorizedAccessException && File.ReadAllBytes(metaFile).SequenceEqual(metaBefore) &&
              !Directory.Exists(Path.Combine(modRoot, "Files", "chara", "monster")) && Directory.Exists(Path.Combine(modRoot, "Files", "chara", "equipment")),
            $"a texture whose mapping can't be written leaves no file or folder behind (got {failure?.GetType().Name ?? "no failure"})");

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, [1, 2, 3]);
        failure = Add(8);
        Check(failure is null && File.ReadAllBytes(target).SequenceEqual(Later(8)) &&
              TextureModBackend.TextureGamePaths(modRoot, "Files/" + gamePath).SetEquals([gamePath]),
            $"a file no option maps is written over and mapped (got {failure?.Message ?? "no failure"})");

        // Mapped as another tool may write it: still the mod's own file.
        File.WriteAllBytes(target, Later(8));
        var meta = JsonNode.Parse(File.ReadAllText(metaFile))!;
        meta["DefaultData"]!["Files"]![gamePath] = ".\\Files\\" + gamePath.Replace('/', '\\').ToUpperInvariant();
        File.WriteAllText(metaFile, meta.ToJsonString());
        metaBefore = File.ReadAllBytes(metaFile);
        failure = Add(9);
        Check(failure is IOException && File.ReadAllBytes(target).SequenceEqual(Later(8)) && File.ReadAllBytes(metaFile).SequenceEqual(metaBefore) &&
              !Directory.EnumerateFiles(modRoot, "*.tmp", SearchOption.AllDirectories).Any(),
            $"a file the mod maps already is refused and keeps its bytes (got {failure?.GetType().Name ?? "no failure"})");
    }

    /// <summary>
    /// Old mods ship textures whose mip offsets were written for uncompressed data (Bibo+'s
    /// bibo_viera_base.tex). Sessions open them, and every write of such an original, from a
    /// restore or a Painter send, carries a header that describes its data.
    /// </summary>
    private static async Task MisplacedMipsAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var intact = Tex(bc7, 8, 8, 3, 12);
        var broken = UncompressedOffsets(intact);
        Reject(() => TextureFiles.ReadTex(broken), "the strict TEX check refuses BC7 mip offsets written for uncompressed data");
        using (var f = new Fixture(Path.Combine(root, "mod"), bc7, original: broken))
        {
            var id = await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            Check(!s.Paused && s.Format == bc7 && s.MipMaps && File.ReadAllBytes(Path.Combine(s.Directory, "original.tex")).SequenceEqual(intact) &&
                  f.Backend.TargaInputs.Single().SequenceEqual(intact) && File.ReadAllBytes(s.TargetFile).SequenceEqual(broken),
                "a session opens such a texture and keeps and converts it with offsets that describe its data; the mod file stays");

            var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, null)], CancellationToken.None);
            Check(results.Single().Outcome == ExternalTextureOutcome.Unchanged && f.Backend.Commits == 0 &&
                  File.ReadAllBytes(s.TargetFile).SequenceEqual(broken),
                "an untouched Substance Painter texture leaves the mod file with its own offsets alone");

            File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 90));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(f.Backend.Commits == 1 && !s.Conflict && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Mips == 4 &&
                  File.ReadAllBytes(s.LastBackup).SequenceEqual(broken),
                "the first save replaces the mod file it captured and backs it up unchanged");

            await f.Service.RestoreAsync(id);
            Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(intact) && f.Service.Sessions.Single() is { Paused: true, Width: 8, Height: 8 },
                "restoring that backup writes the texture back with offsets that describe its data");

            results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, null)], CancellationToken.None);
            Check(results.Single().Outcome == ExternalTextureOutcome.Unchanged && f.Backend.Commits == 2,
                "the restored texture counts as the captured original");
            results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 91))], CancellationToken.None);
            var applied = results.Single().Outcome;
            results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, null)], CancellationToken.None);
            Check(applied == ExternalTextureOutcome.Applied && results.Single().Outcome == ExternalTextureOutcome.Restored &&
                  f.Backend.Commits == 4 && File.ReadAllBytes(s.TargetFile).SequenceEqual(intact),
                "a Painter send back to the untouched image restores the original with offsets that describe its data");
        }

        using (var f = new Fixture(Path.Combine(root, "vanilla"), bc7, vanilla: true, original: broken))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 92));
            await f.Service.ProcessPendingAsync(true);
            s = f.Service.Sessions.Single();
            Check(!s.NeedsMod && s.Variants.Single().RelativePath.Length > 0 && File.ReadAllBytes(s.TargetFile).SequenceEqual(intact),
                "a variant of such a texture creates its mod with the original's offsets normalized");
        }
    }

    /// <summary>
    /// A Restore keeps the working TGA, and the image it replaced counts as a change again: a Painter send of it, or the
    /// working TGA saved again unedited, goes over the restored file. Resuming alone saves nothing, also after a restart.
    /// </summary>
    private static async Task RestoredImageAgainAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 80))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Applied && f.Backend.Commits == 1, "a Painter send first");
        await f.Service.RestoreAsync(id);
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original), "the restore puts the original back");
        await f.Service.SetPausedAsync(id, false);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original),
            "resuming alone doesn't save the kept TGA over the restore");

        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 80))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Applied && f.Backend.Commits == 3 && File.ReadAllBytes(s.TargetFile)[80] == 80,
            "sending the image the restore replaced applies it again");
        results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 80))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Unchanged && f.Backend.Commits == 3, "sending it once more changes nothing");

        await f.Service.RestoreAsync(id);
        await f.Service.SetPausedAsync(id, false);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 4 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original), "a second restore, then resume, saves nothing");
        File.WriteAllBytes(s.WorkingFile, File.ReadAllBytes(s.WorkingFile));
        File.SetLastWriteTimeUtc(s.WorkingFile, DateTime.UtcNow.AddMinutes(1));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 5 && File.ReadAllBytes(s.TargetFile)[80] == 80, "the working TGA saved again unedited goes over the restore");
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 5, "and only once");

        await f.Service.RestoreAsync(id);
        f.Service.Dispose();
        await f.Service.Completion;
        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        await restarted.SetPausedAsync(id, false);
        await restarted.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 6 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original), "after a restart, resuming still saves nothing");
        results = await restarted.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 80))], CancellationToken.None);
        Check(results.Single().Outcome == ExternalTextureOutcome.Applied && f.Backend.Commits == 7, "after a restart, the replaced image applies again");
    }

    /// <summary>
    /// After a Restore, the Texture Editor saving the image it replaced commits it; a failed editor save, of that image or
    /// another, leaves the restored file, and the watcher doesn't commit the put-back TGA afterwards.
    /// </summary>
    private static async Task RestoredEditorSaveAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var dismissed = EditorImage(80);
        await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, InstantEdit.Services.Painter.TgaImage.WriteBgra32(dismissed))], CancellationToken.None);
        await f.Service.RestoreAsync(id);
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original), "a send, then a restore");

        Check(f.Service.Claim(id), "the session is claimed");
        f.Backend.FailCommit = true;
        var failures = 0;
        foreach (var image in new[] { dismissed, EditorImage(67) })
        {
            try { await f.Service.SaveFromEditorAsync(id, image, null); }
            catch (IOException) { failures++; }
        }
        f.Backend.FailCommit = false;
        f.Service.Release(id);
        await f.Service.ProcessPendingAsync(true);
        Check(failures == 2 && f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original),
            "failed editor saves after a restore leave the restored file, and the watcher commits nothing after them");

        Check(f.Service.Claim(id), "the session is claimed again");
        await f.Service.SaveFromEditorAsync(id, dismissed, null);
        f.Service.Release(id);
        Check(f.Backend.Commits == 3 && File.ReadAllBytes(s.TargetFile)[80] == 80, "the editor saving the replaced image commits it");
    }

    /// <summary>
    /// An image dropped on a texture in On Screen replaces it through the texture's session, and Undo
    /// puts back what it replaced while the texture still holds the drop.
    /// </summary>
    private static async Task DroppedImageAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var images = Path.Combine(root, "images");
        Directory.CreateDirectory(images);
        var png = Png(Path.Combine(images, "Red Top.png"), 8, 8, 30);

        var result = await f.Service.ReplaceAsync(f.Request, png);
        var s = f.Service.Sessions.Single();
        Check(result.Outcome == ExternalTextureOutcome.Applied && f.Backend.Commits == 1 && File.ReadAllBytes(s.TargetFile)[80] == 30 &&
              TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)).Format == (uint)TexFile.TextureFormat.BC7,
            "a dropped PNG is decoded and committed in the texture's own compression");
        Check(s is { Paused: false, Replacement: { File: "Red Top.png" } drop } && drop.Hash == s.LastCommittedHash &&
              File.ReadAllBytes(drop.Backup).SequenceEqual(f.Backend.Original) && File.ReadAllBytes(s.WorkingFile)[18] == 30,
            "the session records the drop with the backup of what it replaced, and the working TGA takes the image");
        Check(TextureEditService.CanUndoReplace(s) && f.Service.FindUndoableReplace(f.Request)?.Id == s.Id &&
              f.Service.FindUndoableReplace(f.Request with { ActualPath = Path.Combine(root, "other.tex") }) is null,
            "the drop is found again from the texture's row, and only from it");

        f.Service.Dispose();
        await f.Service.Completion;
        using var service = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        Check(service.FindUndoableReplace(f.Request)?.Replacement?.File == "Red Top.png", "a drop can still be undone after a restart");

        await service.UndoReplaceAsync(s.Id);
        s = service.Sessions.Single();
        Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original) && f.Backend.Commits == 2 &&
              s is { Replacement: null, Paused: false } && !TextureEditService.CanUndoReplace(s) && service.FindUndoableReplace(f.Request) is null,
            "undo puts back exactly the texture the drop replaced and ends the drop");
        Check(File.ReadAllBytes(s.WorkingFile)[18] == 12 && f.Backend.TargaInputs[^1].SequenceEqual(f.Backend.Original),
            "the working TGA follows the texture that was put back");
        await RejectAsync(() => service.UndoReplaceAsync(s.Id), "a drop is undone only once");

        var tex = Path.Combine(images, "Same.tex");
        File.WriteAllBytes(tex, UncompressedOffsets(Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 3, 12)));
        result = await service.ReplaceAsync(f.Request, tex);
        Check(f.Backend.TargaInputs[^1].SequenceEqual(Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 3, 12)),
            "a dropped TEX goes through the converter with its mip offsets normalized");
        Check(result.Outcome == ExternalTextureOutcome.Unchanged && f.Backend.Commits == 2 && service.FindUndoableReplace(f.Request) is null,
            "an image the same as the texture commits nothing and leaves nothing to undo");

        await service.ReplaceAsync(f.Request, png);
        s = service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 40));
        await service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 4 && File.ReadAllBytes(s.TargetFile)[80] == 40 && service.FindUndoableReplace(f.Request) is null,
            "a later editor save ends the drop's undo");
        await RejectAsync(() => service.UndoReplaceAsync(s.Id), "undo refuses once the texture changed after the drop");

        await RejectAsync(() => service.ReplaceAsync(f.Request, Path.Combine(images, "notes.txt")), "a file that isn't an image is refused");
        var beforeOdd = File.ReadAllBytes(s.TargetFile);
        result = await service.ReplaceAsync(f.Request, Png(Path.Combine(images, "Odd.png"), 6, 8, 50));
        Check(result.Outcome == ExternalTextureOutcome.Failed && f.Backend.Commits == 4 && File.ReadAllBytes(s.TargetFile).SequenceEqual(beforeOdd),
            "an image whose side isn't a multiple of 4 is refused, and the file stays");

        // Its pixel data is broken too, so naming the size means the header was enough to refuse it.
        var huge = Png(Path.Combine(images, "Huge.png"), 8, 8, 50);
        File.WriteAllBytes(huge, OversizedPng(File.ReadAllBytes(huge), 16384));
        var refusal = "";
        try { await service.ReplaceAsync(f.Request, huge); }
        catch (Exception e) { refusal = e.Message; }
        Check(refusal.Contains("16384") && f.Backend.Commits == 4, $"an image larger than the game allows is refused before its pixels are decoded ({refusal})");
    }

    /// <summary>
    /// Another row's texture copied onto this one in On Screen: the caller reads its bytes (from its mod or the
    /// game's data) and the copy then goes through the texture's session as a dropped image does.
    /// </summary>
    private static async Task CopiedTextureAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var copied = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 3, 12);
        var result = await f.Service.ReplaceAsync(f.Request, "c0101b0001_d.tex", _ => Task.FromResult(UncompressedOffsets(copied)));
        Check(f.Backend.TargaInputs[^1].SequenceEqual(copied) && result.Outcome == ExternalTextureOutcome.Unchanged && f.Backend.Commits == 0,
            "a copied TEX goes through the converter with its mip offsets normalized, and one the same as the texture commits nothing");

        var png = File.ReadAllBytes(Png(Path.Combine(root, "images", "Green.png"), 8, 8, 70));
        result = await f.Service.ReplaceAsync(f.Request, "Green.png", _ => Task.FromResult(png));
        var s = f.Service.Sessions.Single();
        Check(result.Outcome == ExternalTextureOutcome.Applied && File.ReadAllBytes(s.TargetFile)[80] == 70 &&
              s.Replacement is { File: "Green.png" } && f.Service.FindUndoableReplace(f.Request)?.Id == s.Id,
            "a copy is committed and can be undone like a dropped image");

        await RejectAsync(() => f.Service.ReplaceAsync(f.Request, "Empty.tex", _ => Task.FromResult(Array.Empty<byte>())),
            "a copy that read nothing is refused");
        var read = false;
        await RejectAsync(() => f.Service.ReplaceAsync(f.Request, "notes.txt", _ => { read = true; return Task.FromResult(png); }),
            "a copy whose name isn't an image is refused");
        Check(!read && f.Backend.Commits == 1 && File.ReadAllBytes(s.TargetFile)[80] == 70,
            "a refused copy reads nothing and leaves the texture alone");
    }

    /// <summary>
    /// Resize texture and Replace with dummy texture from a texture's menu in On Screen: the image is made in
    /// memory and goes through the texture's session as a dropped image does, Undo included.
    /// </summary>
    private static async Task ResizedAndDummyTextureAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var png = File.ReadAllBytes(Png(Path.Combine(root, "images", "Blue.png"), 8, 8, 40));
        var result = await f.Service.ResizeAsync(f.Request, "test.png", _ => Task.FromResult(png), 4, 4, index: false);
        var s = f.Service.Sessions.Single();
        var header = TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile));
        Check(result.Outcome == ExternalTextureOutcome.Applied && header is { Width: 4, Height: 4 } && File.ReadAllBytes(s.TargetFile)[80] == 40 &&
              s.Replacement is not null && f.Service.FindUndoableReplace(f.Request)?.Id == s.Id,
            "a resize commits the texture's own pixels at the new size and can be undone");

        var before = File.ReadAllBytes(s.TargetFile);
        result = await f.Service.ResizeAsync(f.Request, "test.png", _ => Task.FromResult(png), 6, 6, index: false);
        Check(result.Outcome == ExternalTextureOutcome.Failed && File.ReadAllBytes(s.TargetFile).SequenceEqual(before),
            "a resize to a side that isn't a multiple of 4 is refused and the file stays");

        var flat = new InstantEdit.Services.Painter.RgbaImage(16, 16);
        for (var i = 0; i < flat.Pixels.Length; i += 4) { flat.Pixels[i] = 128; flat.Pixels[i + 1] = 128; flat.Pixels[i + 2] = 255; flat.Pixels[i + 3] = 255; }
        result = await f.Service.ReplaceWithImageAsync(f.Request, "a flat (no bump) dummy", _ => Task.FromResult(flat));
        s = f.Service.Sessions.Single();
        Check(result.Outcome == ExternalTextureOutcome.Applied && TextureFiles.ReadTex(File.ReadAllBytes(s.TargetFile)) is { Width: 16, Height: 16 } &&
              File.ReadAllBytes(s.TargetFile)[80] == 255 && s.Replacement is { File: "a flat (no bump) dummy" },
            "a dummy is committed at its own size and recorded for Undo");
        await f.Service.UndoReplaceAsync(s.Id);
        Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(before) && f.Service.Sessions.Single().Replacement is null,
            "undo puts back the texture from before the dummy");
    }

    /// <summary>
    /// Duplicate into source mod: a texture from another mod is captured as a copy for its material and committed
    /// unchanged at once, then refreshed. No session, working image or conversion is left behind.
    /// </summary>
    private static async Task DuplicateIntoModAsync(string root)
    {
        var bc7 = (uint)TexFile.TextureFormat.BC7;
        var intact = Tex(bc7, 8, 8, 3, 12);
        using var f = new Fixture(root, bc7, original: UncompressedOffsets(intact));
        var request = f.Request with { Copy = new TextureCopyMaterial("chara/test.mtrl", "Top Mod", Path.Combine(root, "Top Mod"), "chara/test.mtrl") };
        await f.Service.DuplicateIntoModAsync(request);
        Check(f.Backend.Commits == 1 && f.Backend.Refreshes == 1 && f.Backend.LastShown is null,
            "a duplicate commits the texture once and refreshes its mod");
        Check(File.ReadAllBytes(f.Backend.Target).SequenceEqual(intact), "the duplicate is written with its mip offsets normalized");
        Check(f.Service.Sessions.Count == 0 && f.Backend.Conversions == 0, "a duplicate opens no session and converts nothing");
    }

    /// <summary> An image dropped on a vanilla texture creates its mod; undo puts the game's texture back in that mod. </summary>
    private static async Task DroppedVanillaImageAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, vanilla: true);
        var png = Png(Path.Combine(root, "Blue.png"), 8, 8, 60);
        var result = await f.Service.ReplaceAsync(f.Request, png);
        var s = f.Service.Sessions.Single();
        Check(result.Outcome == ExternalTextureOutcome.Applied && !s.NeedsMod && File.ReadAllBytes(s.TargetFile)[80] == 60 &&
              s.Replacement is { Backup: "" } && f.Service.FindUndoableReplace(f.Request)?.Id == s.Id,
            "a drop on a vanilla texture creates its mod and can be undone");
        await f.Service.UndoReplaceAsync(s.Id);
        Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original) && f.Service.Sessions.Single().Replacement is null,
            "undo writes the captured game texture back into the new mod");
    }

    /// <summary> An 8 × 8 image of one colour; the fake converter keeps its blue channel, which a commit writes at byte 80. </summary>
    private static InstantEdit.Services.Painter.RgbaImage EditorImage(byte blue)
    {
        var image = new InstantEdit.Services.Painter.RgbaImage(8, 8);
        for (var i = 0; i < image.Pixels.Length; i += 4) { image.Pixels[i] = 200; image.Pixels[i + 1] = 100; image.Pixels[i + 2] = blue; image.Pixels[i + 3] = 255; }
        return image;
    }

    private static async Task RefusedWhileClaimedAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException e) when (e.Message == TextureEditService.ClaimedMessage) { Check(true, message); return; }
        catch (Exception e) { Assertions.Fail($"Expected the claim to refuse: texture: {message} (threw {e.GetType().Name}: {e.Message})"); return; }
        Check(false, message);
    }

    /// <summary> claim_is_exclusive_and_in_memory: the Texture Editor's claim is one at a time and never stored. </summary>
    private static async Task ClaimIsExclusiveAndInMemoryAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var paused = f.Service.Sessions.Single().Paused;
        Check(f.Service.Claim(id) && !f.Service.Claim(id) && f.Service.IsClaimed(id), "a session is claimed once at a time");
        Check(!f.Service.Claim(Guid.NewGuid()) && !f.Service.IsClaimed(Guid.NewGuid()), "an unknown session can't be claimed");
        Check(f.Service.Sessions.Single().Paused == paused, "claiming leaves the session's pause alone");
        f.Service.Dispose();
        await f.Service.Completion;
        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        Check(!restarted.IsClaimed(id) && restarted.Sessions.Single().Paused == paused, "a claim doesn't survive a restart");
    }

    /// <summary> claimed_session_ignores_watcher: while the Texture Editor owns a session, its working TGA isn't saved. </summary>
    private static async Task ClaimedSessionIgnoresWatcherAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, watch: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        Check(f.Service.Claim(id), "the session is claimed");
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 62));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0, "the watcher leaves a claimed session's working TGA alone");
        f.Service.Release(id);
        for (var i = 0; i < 60 && f.Backend.Commits == 0; i++) await Task.Delay(100);
        Check(f.Backend.Commits == 1, "after the release the watcher saves the working TGA again");
        f.Service.Dispose();
        await f.Service.Completion;
    }

    /// <summary> editor_save_commits_once: the editor's save goes through backup, encode and commit once. </summary>
    private static async Task EditorSaveCommitsOnceAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 63));
        await f.Service.ProcessPendingAsync(true);
        var versions = f.Service.Sessions.Single().Versions.Count;
        Check(f.Backend.Commits == 1, "an ordinary save first");

        Check(f.Service.Claim(id), "the session is claimed");
        await f.Service.SaveFromEditorAsync(id, EditorImage(64), null);
        s = f.Service.Sessions.Single();
        Check(f.Backend.Commits == 2 && File.ReadAllBytes(s.TargetFile).AsSpan(80).IndexOfAnyExcept((byte)64) < 0,
            "the editor's save commits its pixels once");
        Check(s.LastBackup.Length > 0 && File.Exists(s.LastBackup) && s.Versions.Count == versions + 1 && File.Exists(s.Versions[0].Backup),
            "the editor's save keeps a backup and a new version");
        Check(TextureFiles.Hash(File.ReadAllBytes(s.WorkingFile)) == s.WorkingHash, "the working TGA holds what was saved");
        f.Service.Release(id);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 2, "after the release the watcher sees nothing new to save");
    }

    /// <summary> editor_failed_save_not_retried: a failed editor save puts the working TGA back, so the watcher never commits the discarded image. </summary>
    private static async Task EditorFailedSaveNotRetriedAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, watch: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var before = File.ReadAllBytes(s.WorkingFile);
        Check(f.Service.Claim(id), "the session is claimed");
        f.Backend.FailCommit = true;
        var failed = false;
        try { await f.Service.SaveFromEditorAsync(id, EditorImage(67), null); }
        catch (IOException) { failed = true; }
        Check(failed && f.Backend.Commits == 0, "a failed commit fails the editor's save");
        Check(File.ReadAllBytes(s.WorkingFile).SequenceEqual(before), "the failed save puts the working TGA back");
        // A retry would go through now, so only the restored TGA keeps the discarded image from being committed.
        f.Backend.FailCommit = false;
        f.Service.Release(id);
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 0 && TextureFiles.Hash(File.ReadAllBytes(s.WorkingFile)) == f.Service.Sessions.Single().WorkingHash,
            "after the editor lets go, the watcher commits nothing");
        f.Service.Dispose();
        await f.Service.Completion;
    }

    /// <summary> editor_save_variant: a texture showing a variant saves through the variant's TGA and TEX. </summary>
    private static async Task EditorSaveVariantAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 70));
        await f.Service.ProcessPendingAsync(true);
        s = f.Service.Sessions.Single();
        var redTarget = s.VariantTargetFile(s.Variants.Single());
        Check(f.Backend.VariantCommits == 1 && f.Backend.Commits == 0, "a variant saved first");
        Check(f.Service.EditorTarget(id, f.Request) == (s.WorkingFile, null), "the texture itself opens the working TGA");
        var request = f.Request with { ActualPath = redTarget };
        Check(f.Service.EditorTarget(id, request) == (Path.Combine(s.Directory, "Red.tga"), "Red"),
            "a texture showing a variant opens the variant's TGA");

        Check(f.Service.Claim(id), "the session is claimed");
        await f.Service.SaveFromEditorAsync(id, EditorImage(75), "Red");
        Check(f.Backend.VariantCommits == 2 && f.Backend.Commits == 0 && File.ReadAllBytes(redTarget)[80] == 75,
            "the editor's save of a variant commits through the variant");
        f.Service.Release(id);
    }

    /// <summary> claimed_refuses_session_actions: restore, discard, undo and the external editor wait for the Texture Editor to close. </summary>
    private static async Task ClaimedRefusesSessionActionsAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 65));
        await f.Service.ProcessPendingAsync(true);
        Check(f.Backend.Commits == 1, "an ordinary save first");

        Check(f.Service.Claim(id), "the session is claimed");
        await RefusedWhileClaimedAsync(() => f.Service.RestoreAsync(id), "restore waits for the Texture Editor");
        await RefusedWhileClaimedAsync(() => f.Service.RestoreVersionAsync(id, null), "version restore waits for the Texture Editor");
        await RefusedWhileClaimedAsync(() => f.Service.DiscardAsync(id), "discard waits for the Texture Editor");
        await RefusedWhileClaimedAsync(() => f.Service.UndoReplaceAsync(id), "undo replace waits for the Texture Editor");
        await RefusedWhileClaimedAsync(() => f.Service.OpenEditorAsync(id), "the external editor waits for the Texture Editor");
        var results = await f.Service.ApplyExternalAsync([new ExternalTextureSave(id, Tga(8, 8, 66))], CancellationToken.None);
        Check(results.Single() is { Outcome: ExternalTextureOutcome.Failed, Message: TextureEditService.ClaimedMessage },
            "a Painter save waits for the Texture Editor");
        Check(f.Backend.Commits == 1 && f.Service.Sessions.SingleOrDefault() is { Paused: false } && f.Service.IsClaimed(id),
            "refused actions leave the session as it was");

        f.Service.Release(id);
        await f.Service.RestoreAsync(id);
        Check(f.Backend.Commits == 2 && f.Service.Sessions.Single().Paused, "after the release restore works");
    }

    /// <summary> claimed_refuses_start_with_editor: opening a claimed texture in the external editor waits; the Texture Editor's own open doesn't. </summary>
    private static async Task ClaimedRefusesStartWithEditorAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        Check(f.Service.Claim(id), "the session is claimed");
        await RefusedWhileClaimedAsync(() => f.Service.StartAsync(f.Request), "opening a claimed texture in the external editor waits for the Texture Editor");
        Check(await f.Service.StartAsync(f.Request, launchEditor: false) == id && f.Service.IsClaimed(id),
            "opening it without the external editor reuses the claimed session");
    }

    /// <summary> cleanup_keeps_claimed: automatic cache cleanup leaves the Texture Editor's session, however stale. </summary>
    private static async Task CleanupKeepsClaimedAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        await f.Service.SetPausedAsync(id, true);
        SetStale(s.Directory);
        Check(f.Service.Claim(id), "the session is claimed");
        Check(await f.Service.CleanupStaleSessionsAsync() == 0 && Directory.Exists(s.Directory) && f.Service.IsClaimed(id),
            "automatic cleanup keeps a stale session the Texture Editor has open");
        f.Service.Release(id);
        Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory), "once released, it is cleaned up");
    }

    /// <summary> discard_all_keeps_claimed: clean up all leaves the Texture Editor's session and says why. </summary>
    private static async Task DiscardAllKeepsClaimedAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7);
        var claimedId = await f.Service.StartAsync(f.Request, false);
        var otherTarget = Path.Combine(f.Backend.ModRoot, "Files", "chara", "other.tex");
        var otherId = await f.Service.StartAsync(new TextureEditRequest("chara/other.tex", otherTarget, "Mod", f.Backend.ModRoot,
            "Files/chara/other.tex", null, 0), false);
        var claimed = f.Service.Sessions.Single(s => s.Id == claimedId);
        var other = f.Service.Sessions.Single(s => s.Id == otherId);
        Check(f.Service.Claim(claimedId), "the session is claimed");
        var kept = await f.Service.DiscardAllAsync();
        Check(kept.SequenceEqual([$"test.tex: {TextureEditService.ClaimedMessage}"]) &&
              f.Service.Sessions.Select(s => s.Id).SequenceEqual([claimedId]) && Directory.Exists(claimed.Directory) && !Directory.Exists(other.Directory),
            "clean up all removes only the unclaimed session and reports the claimed one");
    }

    // ---- The Texture Editor's layers after a save ----

    /// <summary> A texture open as the Texture Editor has it, without its window. </summary>
    private sealed class EditorTexture(TextureEditService service, Guid id, EditorOpening opened)
    {
        public readonly TextureEditorDocument Document = new(opened.Original, opened.Stack, opened.Painted);
        public string OriginalHash = opened.OriginalHash;
        public bool Clean => opened.Stack.Count == 0 && opened.Painted is null;
        public bool LayersLost => opened.LayersLost;
        /// <summary> The thread the last save kept its layers on. </summary>
        public Thread? KeptOn;

        public static async Task<EditorTexture> OpenAsync(TextureEditService service, Guid id, TextureEditRequest request)
        {
            if (!service.Claim(id)) throw new IOException("The session is claimed already.");
            return new EditorTexture(service, id, await service.OpenInEditorAsync(id, request));
        }

        /// <summary> Saves and keeps the layers, as the window does; whether they were kept. </summary>
        public async Task<bool> SaveAsync()
        {
            var stack = Document.Snapshot();
            var image = new RgbaImage(Document.Original.Width, Document.Original.Height);
            Document.ComposeFullInto(stack, image);
            var save = await service.SaveFromEditorAsync(id, image, opened.Variant);
            KeptOn = Thread.CurrentThread;
            var kept = service.KeepLayers(id, save, stack, Document.Original, Document.Painted, OriginalHash);
            Document.MarkSaved(stack);
            if (kept is null) return false;
            OriginalHash = kept;
            return true;
        }

        public void Close() => service.Release(id);

        /// <summary> Paints one texel of the texture. </summary>
        public void Paint(int x, int y, byte value) => new PaintStroke(Document.BeginPaint(), Document.Original,
            new BrushSettings { Size = 1, Hardness = 1, Colour = (value, value, value, value), Channels = ChannelMask.All }, PaintTool.Brush).MoveTo(x + .5f, y + .5f);

        public byte[] Shown() => TextureCompose.Compose(Document.Base, Document.Snapshot()).Pixels;
    }

    private static byte[] RandomPixels(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 4];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    private static string ProjectsFolder(Fixture f) => Path.Combine(TextureFiles.CacheRootFor(f.Config.TextureCacheDirectory), TextureProjectStore.FolderName);

    private static string[] ProjectFiles(string projects, string pattern)
        => Directory.Exists(projects) ? Directory.GetFiles(projects, pattern, SearchOption.AllDirectories) : [];

    /// <summary> The saved projects' own files, named after the hash of what they belong to. </summary>
    private static string[] ProjectRecords(string projects)
        => ProjectFiles(projects, "*.json").Where(file => Path.GetFileNameWithoutExtension(file).Length == 64).ToArray();

    /// <summary> layers_reopen: a saved texture opens again with its layers, after a restart too, and every save starts from the same original. </summary>
    private static async Task LayersReopenAsync(string root)
    {
        // Random texels in the texture's own size; its first blue is what the fake encoder keeps.
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8, original: TextureFiles.BgraTexWithMips(RandomPixels(8, 8, 5), 8, 8));
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        var original = (byte[])editor.Document.Original.Pixels.Clone();
        Check(editor.Clean && !editor.LayersLost && editor.OriginalHash == TextureFiles.Hash(f.Backend.Original), "layers: a texture never saved opens as its file");
        var fill = new FillAdjustment { Target = ChannelTarget.B, Value = 20 / 255f };
        editor.Document.Stack.Add(fill);
        editor.Paint(1, 1, 77);
        Check(await editor.SaveAsync(), "layers: a save keeps its layers");
        var firstSave = TgaImage.Read(File.ReadAllBytes(s.WorkingFile)).Pixels;
        var shown = editor.Shown();
        editor.Close();

        f.Service.Dispose();
        await f.Service.Completion;
        using var restarted = new TextureEditService(f.Backend, f.Config, f.ConfigDir, f.Backups, (_, _) => { }, false);
        for (var i = 0; i < 4; i++)
        {
            editor = await EditorTexture.OpenAsync(restarted, id, f.Request);
            Check(!editor.LayersLost && editor.Document.Stack is [FillAdjustment { Target: ChannelTarget.B }] && editor.Document.Painted != null &&
                  !editor.Document.Dirty && editor.Document.Original.Pixels.SequenceEqual(original) && editor.Shown().SequenceEqual(shown),
                $"layers: reopened after save {i + 1}, the layers are there to change over the untouched original");
            ((FillAdjustment)editor.Document.Stack[0]).Value = (21 + i) / 255f;
            Check(editor.Document.Dirty && await editor.SaveAsync(), $"layers: a change to a reopened layer saves ({i + 1})");
            shown = editor.Shown();
            editor.Close();
        }
        var lastSave = TgaImage.Read(File.ReadAllBytes(s.WorkingFile)).Pixels;
        // Blue is what changed; the rest is as the first save had it.
        Check(File.ReadAllBytes(s.TargetFile)[80] == 24 &&
              Enumerable.Range(0, lastSave.Length).All(i => i % 4 == 2 || lastSave[i] == firstSave[i]),
            "layers: five saves with a small change each leave the rest as a single save does");
        var projects = ProjectsFolder(f);
        Check(ProjectRecords(projects).Length == 5 && ProjectFiles(projects, "*.tex").Length == 1 && ProjectFiles(projects, "*.tiles").Length == 1,
            "layers: the saves of one file share its original and its paint");
        Check(File.ReadAllBytes(ProjectFiles(projects, "*.tex").Single()).SequenceEqual(f.Backend.Original), "layers: the original is kept as the file it was");

        // An older save put back brings its layers with it; the captured original has none.
        await restarted.RestoreVersionAsync(id, restarted.Sessions.Single().Versions[0]);
        editor = await EditorTexture.OpenAsync(restarted, id, f.Request);
        Check(File.ReadAllBytes(s.TargetFile)[80] == 23 && editor.Document.Stack is [FillAdjustment { Value: var back }] && MathF.Round(back * 255) == 23,
            "layers: a restored version opens with the layers it was saved with");
        editor.Close();
        await restarted.RestoreVersionAsync(id, null);
        editor = await EditorTexture.OpenAsync(restarted, id, f.Request);
        Check(editor.Clean && !editor.LayersLost && editor.Document.Original.Pixels.SequenceEqual(original), "layers: after Restore original the texture opens clean");
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 90 / 255f });
        Check(await editor.SaveAsync() && File.ReadAllBytes(s.TargetFile)[80] == 90, "layers: a save after Restore original goes through");
        editor.Close();
    }

    /// <summary> layers_of_another_file: only the saved file itself opens its layers; another in its place opens as it is and leaves them alone. </summary>
    private static async Task LayersOfAnotherFileAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 30 / 255f });
        Check(await editor.SaveAsync(), "layers of another file: a save first");
        editor.Close();
        var target = f.Service.Sessions.Single().TargetFile;
        var saved = File.ReadAllBytes(target);
        var record = ProjectRecords(ProjectsFolder(f)).Single();
        var before = File.ReadAllBytes(record);
        var other = Tex((uint)TexFile.TextureFormat.B8G8R8A8, 8, 8, 4, 31);
        File.WriteAllBytes(target, other);
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Clean && !editor.LayersLost && editor.Document.Original.Pixels.All(b => b == 31) && editor.OriginalHash == TextureFiles.Hash(other),
            "layers of another file: a changed file opens as it is, without the layers");
        Check(File.ReadAllBytes(record).SequenceEqual(before), "layers of another file: the layers stay on disk");
        editor.Close();
        File.WriteAllBytes(target, saved);
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack is [FillAdjustment], "layers of another file: the saved file put back opens with its layers again");
        editor.Close();
    }

    /// <summary> layers_damaged: a project that can't be read, or is from a newer version, opens the file as it is and says so. </summary>
    private static async Task LayersDamagedAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        var fill = new FillAdjustment { Target = ChannelTarget.B, Value = 40 / 255f };
        editor.Document.Stack.Add(fill);
        editor.Paint(5, 5, 9);
        Check(await editor.SaveAsync(), "layers damaged: a save first");
        editor.Close();
        var projects = ProjectsFolder(f);
        var record = ProjectRecords(projects).Single();
        foreach (var file in new[] { record, ProjectFiles(projects, "*.tex").Single(), ProjectFiles(projects, "*.tiles").Single() })
        {
            var bytes = File.ReadAllBytes(file);
            var name = file == record ? "record" : Path.GetExtension(file);
            foreach (var (damaged, how) in new[] { ((byte[]?)bytes[..(bytes.Length / 2)], "cut off"), (Array.Empty<byte>(), "empty"), (null, "missing") })
            {
                if (file == record && damaged is null) continue;
                if (damaged is null) File.Delete(file);
                else File.WriteAllBytes(file, damaged);
                editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
                Check(editor.Clean && editor.LayersLost && editor.Document.Original.Pixels[2] == 40, $"layers damaged: {name} {how}: the file opens as it is, and that is said");
                editor.Close();
            }
            File.WriteAllBytes(file, bytes);
        }
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(!editor.Clean && !editor.LayersLost, "layers damaged: put back whole, the layers open");

        // A project of a version this plugin doesn't know.
        var newer = JsonNode.Parse(File.ReadAllText(record))!;
        newer["Version"] = 99;
        File.WriteAllText(record, newer.ToJsonString());
        var kept = File.ReadAllBytes(record);
        ((FillAdjustment)editor.Document.Stack[0]).Value = 40 / 255f;
        editor.Paint(6, 6, 9);
        Check(!await editor.SaveAsync() && File.ReadAllBytes(record).SequenceEqual(kept), "layers damaged: a newer version's project isn't written over");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Clean && editor.LayersLost && File.ReadAllBytes(record).SequenceEqual(kept), "layers damaged: a newer version's project opens the file as it is and stays on disk");
        f.Config.CacheCleanupDays = 1;
        f.Service.CleanUpProjects(DateTimeOffset.UtcNow.AddDays(400));
        f.Service.CleanUpProjects(DateTimeOffset.UtcNow.AddDays(800));
        Check(File.Exists(record) && ProjectFiles(projects, "*.tiles").Length > 0, "layers damaged: clean-up leaves a newer version's project alone");
        editor.Close();
    }

    /// <summary> layers_not_kept: a project that can't be written doesn't stop the save, and the layers stay in the editor. </summary>
    private static async Task LayersNotKeptAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        // A file where the projects' folder goes.
        File.WriteAllText(ProjectsFolder(f), "in the way");
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 50 / 255f });
        Check(!await editor.SaveAsync() && File.ReadAllBytes(f.Service.Sessions.Single().TargetFile)[80] == 50 && f.Backend.Commits == 1 &&
              editor.Document.Stack.Count == 1 && !editor.Document.Dirty,
            "layers not kept: the save goes through and the layers stay in the editor");
        File.Delete(ProjectsFolder(f));
        ((FillAdjustment)editor.Document.Stack[0]).Value = 51 / 255f;
        Check(await editor.SaveAsync(), "layers not kept: the next save keeps them once it can");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack is [FillAdjustment] && editor.Document.Original.Pixels[2] == 12, "layers not kept: with the first original, from its backup");
        editor.Close();
    }

    /// <summary> layers_outside_edit: a working TGA another program changed and hasn't saved yet opens as it is, as before. </summary>
    private static async Task LayersOutsideEditAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 60 / 255f });
        await editor.SaveAsync();
        File.WriteAllBytes(s.WorkingFile, Tga(8, 8, 61));
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Clean && editor.OriginalHash == "" && editor.Document.Original.Pixels.All(b => b == 61), "layers outside edit: unsaved work of another program is what opens");
        // Its pixels are nowhere as a texture file: the project keeps them itself.
        editor.Document.Stack.Add(new InvertAdjustment { Target = ChannelTarget.G });
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 62 / 255f });
        Check(await editor.SaveAsync(), "layers outside edit: it saves");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack.Count == 2 && editor.Document.Original.Pixels.All(b => b == 61), "layers outside edit: and opens again over those pixels");
        editor.Close();
    }

    /// <summary> layers_own_write: after the plugin's own tools put another file in place, the same layers saved again are written. </summary>
    private static async Task LayersOwnWriteAsync(string root)
    {
        var history = new HistoryLog(null);
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, history: history);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 70 / 255f });
        Check(await editor.SaveAsync(), "layers own write: a save first");
        var committed = f.Service.Sessions.Single().LastCommittedHash;
        // Undone from the history: the file from before the save is back.
        File.WriteAllBytes(f.Backend.Target, f.Backend.Original);
        history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, committed, TextureFiles.Hash(f.Backend.Original)));
        Check(await editor.SaveAsync() && File.ReadAllBytes(f.Backend.Target)[80] == 70 && f.Backend.Commits == 2,
            "layers own write: the same layers saved over the file it put back are written, not taken as unchanged");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack is [FillAdjustment], "layers own write: and open again");
        editor.Close();
    }

    /// <summary> layers_variant: a variant's file has layers of its own. </summary>
    private static async Task LayersVariantAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 70));
        await f.Service.ProcessPendingAsync(true);
        var red = f.Request with { ActualPath = s.VariantTargetFile(f.Service.Sessions.Single().Variants.Single()) };
        foreach (var (request, value) in new[] { (f.Request, 80), (red, 90) })
        {
            var editor = await EditorTexture.OpenAsync(f.Service, id, request);
            editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = value / 255f });
            Check(editor.Document.Stack.Count == 1 && await editor.SaveAsync(), $"layers variant: a save of {value}");
            editor.Close();
        }
        foreach (var (request, value) in new[] { (f.Request, 80), (red, 90) })
        {
            var editor = await EditorTexture.OpenAsync(f.Service, id, request);
            Check(editor.Document.Stack is [FillAdjustment { Value: var own }] && MathF.Round(own * 255) == value, $"layers variant: each file opens with its own layers ({value})");
            editor.Close();
        }
        Check(f.Backend.Commits == 1 && f.Backend.VariantCommits == 2, "layers variant: each save wrote its own file");
    }

    /// <summary> layers_vanilla: a game texture's first save makes its mod, and its layers open from there. </summary>
    private static async Task LayersVanillaAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, vanilla: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        var original = (byte[])editor.Document.Original.Pixels.Clone();
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 33 / 255f });
        Check(await editor.SaveAsync(), "layers vanilla: the first save keeps its layers");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack.Count == 1 && editor.Document.Original.Pixels.SequenceEqual(original) && editor.OriginalHash == TextureFiles.Hash(f.Backend.Original),
            "layers vanilla: they open from the new mod's file over the game's texture");
        editor.Close();
    }

    /// <summary> layers_converted: a format only Penumbra's converter reads (BC4) opens from its file too, and its layers again. </summary>
    private static async Task LayersConvertedAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC4);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 34 / 255f });
        Check(editor.OriginalHash == "" && await editor.SaveAsync(), "layers converted: a save keeps its layers");
        editor.Close();
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.Document.Stack.Count == 1 && editor.Document.Original.Pixels.All(b => b == 12), "layers converted: they open over the original's pixels");
        editor.Close();
        await f.Service.RestoreVersionAsync(id, null);
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        // The working TGA still holds the save that was restored over.
        Check(editor.Clean && editor.Document.Original.Pixels.All(b => b == 12) && ProjectFiles(f.Service.Sessions.Single().Directory, "overlay-*").Length == 0,
            "layers converted: after Restore original it opens clean");
        editor.Close();
    }

    /// <summary> layers_framework_thread: a save's refresh ends on the game thread; the layers aren't written there. </summary>
    private static async Task LayersOffFrameworkThreadAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        var id = await f.Service.StartAsync(f.Request, false);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 25 / 255f });
        f.Backend.RefreshOnFramework = true;
        Check(await editor.SaveAsync() && f.Backend.Framework != null && editor.KeptOn != f.Backend.Framework, "layers framework thread: a save leaves the game thread before its layers are written");
        editor.Close();
    }

    /// <summary> layers_put_back: the same edit over a file something outside put back is a save, which stops at the usual conflict. </summary>
    private static async Task LayersOverPutBackFileAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8, withMeta: true);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), Tga(8, 8, 70));
        await f.Service.ProcessPendingAsync(true);
        var red = f.Request with { ActualPath = s.VariantTargetFile(f.Service.Sessions.Single().Variants.Single()) };
        foreach (var (request, what) in new[] { (f.Request, "the texture"), (red, "a variant") })
        {
            async Task<EditorTexture> EditAsync()
            {
                var opened = await EditorTexture.OpenAsync(f.Service, id, request);
                opened.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 91 / 255f });
                return opened;
            }
            var before = File.ReadAllBytes(request.ActualPath);
            var editor = await EditAsync();
            Check(await editor.SaveAsync(), $"layers put back: {what} is saved first");
            editor.Close();
            File.WriteAllBytes(request.ActualPath, before);
            editor = await EditAsync();
            await RejectAsync(editor.SaveAsync, $"layers put back: {what} with the same edit isn't taken as saved already");
            Check(f.Service.Sessions.Single().Conflict && File.ReadAllBytes(request.ActualPath).SequenceEqual(before), $"layers put back: the session of {what} conflicts and the file stays");
            await f.Service.ReconnectAsync(id);
            Check(await editor.SaveAsync() && File.ReadAllBytes(request.ActualPath)[80] == 91, $"layers put back: once reconnected, {what} is written");
            editor.Close();
        }
    }

    /// <summary> layers_without_change: a first save whose layers change no pixel still makes the texture's file, which its layers belong to. </summary>
    private static async Task LayersWithoutChangeAsync(string root)
    {
        foreach (var (vanilla, what) in new[] { (true, "a game texture"), (false, "a copy") })
        {
            using var f = new Fixture(Path.Combine(root, vanilla ? "vanilla" : "copy"), (uint)TexFile.TextureFormat.B8G8R8A8, vanilla);
            var request = vanilla ? f.Request : f.Request with { GamePath = "chara/copy.tex", Copy = new TextureCopyMaterial("chara/ring.mtrl", "Mod", f.Backend.ModRoot, "Files/chara/ring.mtrl") };
            var id = await f.Service.StartAsync(request, false);
            var editor = await EditorTexture.OpenAsync(f.Service, id, request);
            editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 12 / 255f });
            Check(await editor.SaveAsync() && f.Backend.Commits == 1 && File.Exists(f.Service.Sessions.Single().TargetFile), $"layers without change: the first save of {what} writes its file");
            editor.Close();
            editor = await EditorTexture.OpenAsync(f.Service, id, request);
            Check(editor.Document.Stack is [FillAdjustment], $"layers without change: and {what} opens with its layers");
            editor.Close();
        }
    }

    /// <summary> layers_lossless: a texture last saved from another program opens from its working TGA, not from the file its compression changed. </summary>
    private static async Task LayersLosslessAsync(string root)
    {
        var history = new HistoryLog(null);
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.BC7, withMeta: true, history: history);
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var painted = new RgbaImage(8, 8, RandomPixels(8, 8, 21));
        File.WriteAllBytes(s.WorkingFile, TgaImage.WriteBgra32(painted));
        File.WriteAllBytes(Path.Combine(s.Directory, "Red.tga"), TgaImage.WriteBgra32(painted));
        await f.Service.ProcessPendingAsync(true);
        var red = f.Request with { ActualPath = s.VariantTargetFile(f.Service.Sessions.Single().Variants.Single()) };
        foreach (var (request, what) in new[] { (f.Request, "the texture"), (red, "a variant") })
        {
            var opened = await EditorTexture.OpenAsync(f.Service, id, request);
            Check(opened.Clean && !opened.LayersLost && opened.OriginalHash == "" && opened.Document.Original.Pixels.SequenceEqual(painted.Pixels), $"layers lossless: {what} opens as the program saved it");
            opened.Close();
        }

        // Files that save didn't write.
        var bytes = File.ReadAllBytes(s.TargetFile);
        var other = Tex((uint)TexFile.TextureFormat.BC7, 8, 8, 4, 35);
        File.WriteAllBytes(s.TargetFile, other);
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.OriginalHash == TextureFiles.Hash(other), "layers lossless: a file put there from outside opens itself");
        editor.Close();
        history.Add(OwnWrite(HistorySource.Compression, f, TestRelative, TextureFiles.Hash(bytes), TextureFiles.Hash(other)));
        await f.Service.ProcessPendingAsync();
        Check(f.Service.Sessions.Single() is { ExternalBaseline: true } adopted && adopted.LastCommittedHash == TextureFiles.Hash(other), "layers lossless: the session took an own write");
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.OriginalHash == TextureFiles.Hash(other), "layers lossless: so does one the plugin's own tools wrote");
        editor.Close();
        await f.Service.RestoreVersionAsync(id, null);
        editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        Check(editor.OriginalHash == TextureFiles.Hash(f.Backend.Original), "layers lossless: and one a restore put back");
        editor.Close();
    }

    /// <summary> layers_captured: a session's captured original can be restored at any age, so layers saved with it stay. </summary>
    private static async Task LayersOfCapturedFileAsync(string root)
    {
        using var f = new Fixture(root, (uint)TexFile.TextureFormat.B8G8R8A8);
        f.Config.CacheCleanupDays = 1;
        var id = await f.Service.StartAsync(f.Request, false);
        var s = f.Service.Sessions.Single();
        var editor = await EditorTexture.OpenAsync(f.Service, id, f.Request);
        editor.Document.Stack.Add(new FillAdjustment { Target = ChannelTarget.B, Value = 45 / 255f });
        Check(await editor.SaveAsync(), "layers captured: a save first");
        editor.Close();
        // As a later session has it, opened on the saved texture.
        var captured = Path.Combine(s.Directory, "original.tex");
        File.WriteAllBytes(captured, File.ReadAllBytes(s.TargetFile));
        File.WriteAllBytes(s.TargetFile, Tex((uint)TexFile.TextureFormat.B8G8R8A8, 8, 8, 4, 46));
        bool Kept(int days)
        {
            f.Service.CleanUpProjects(DateTimeOffset.UtcNow.AddDays(days));
            return ProjectRecords(ProjectsFolder(f)).Length == 1;
        }
        Check(Kept(0) && Kept(10), "layers captured: the layers stay while Restore original can bring their file back");
        using (new FileStream(captured, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(Kept(20), "layers captured: and while the captured original can't be read");
        File.WriteAllBytes(captured, f.Backend.Original);
        Check(!Kept(30), "layers captured: they go once it is another file");
    }

    private static readonly EditorSave RingSave =new("", "", "Ring Mod", "Files/chara/ring.tex", "");

    /// <summary> project_round_trip: every kind of card, paint and overlays come back as they were, texel for texel. </summary>
    private static void ProjectRoundTrip(string root)
    {
        var cache = MakeCache(root);
        var errors = new List<string>();
        var store = new TextureProjectStore(() => cache, (error, _) => errors.Add(error.Message));
        // Sides that don't end on a tile.
        const int width = 200, height = 132;
        var tex = TextureFiles.BgraTex(RandomPixels(width, height, 11), width, height);
        var original = TextureProjectStore.Decode(tex);
        var source = Path.Combine(root, "original.tex");
        File.WriteAllBytes(source, tex);
        var painted = new RgbaImage(width, height, (byte[])original.Pixels.Clone());
        var stroke = new PaintStroke(painted, original, new BrushSettings { Size = 30, Hardness = .4f, Opacity = .7f, Colour = (200, 30, 90, 255) }, PaintTool.Brush,
            Enumerable.Range(0, width * height).Select(i => (byte)(i % 3 * 100)).ToArray());
        stroke.MoveTo(20, 20);
        stroke.MoveTo(190, 128);
        RgbaImage Layer(int seed, int rows)
        {
            var image = new RgbaImage(width, height);
            RandomPixels(width, rows, seed).CopyTo(image.Pixels, 0);
            return image;
        }
        var shared = new OverlayLayer("Ring overlay.png", Layer(12, 70), faceSide: true);
        TextureAdjustment[] stack =
        [
            new LevelsAdjustment { Target = ChannelTarget.G, Black = .1f, White = .87f, Gamma = 1.3f },
            new OverlayAdjustment(shared) { Opacity = .61f, Blend = OverlayBlend.Multiply, Mirror = OverlayMirror.Both, NormalMap = true },
            new ThresholdAdjustment { Target = ChannelTarget.A, Cut = .62f },
            new CopyChannelAdjustment { Target = Channel.B, Source = Channel.A, Enabled = false },
            new InvertAdjustment { Target = ChannelTarget.R },
            new OverlayAdjustment(new OverlayLayer("Band overlay.png", Layer(13, height))) { Blend = OverlayBlend.Screen, Mirror = OverlayMirror.Other,
                Paints = ChannelMask.R | ChannelMask.A, MirrorShared = true },
            // The first overlay's image on a second card.
            new OverlayAdjustment(shared) { Opacity = .3f, Mirror = OverlayMirror.Other, Paints = ChannelMask.All },
            new FillAdjustment { Target = ChannelTarget.Rgb, Value = .5f, Enabled = false },
            new HueSaturationAdjustment { Hue = 33.3f, Saturation = 1.2f, Brightness = .9f },
        ];
        var save = RingSave with { Target = Path.Combine(root, "Mods", "Ring Mod", "Files", "chara", "ring.tex"), ModRoot = Path.Combine(root, "Mods", "Ring Mod"), Hash = TextureFiles.Hash("saved"u8) };
        var hash = store.Keep(save, stack, original, painted, TextureFiles.Hash(tex), [Path.Combine(root, "missing.tex"), source]);
        var (project, lost) = store.Load(save.Target, save.Hash);
        Check(hash == TextureFiles.Hash(tex) && project != null && !lost && errors.Count == 0 && project.OriginalHash == hash, "project: written and read" + string.Concat(errors.Select(e => ": " + e)));
        if (project is null) return;
        Check(project.Original.Pixels.SequenceEqual(original.Pixels) && project.Painted!.Pixels.SequenceEqual(painted.Pixels) &&
              project.Stack.Count == stack.Length && project.Stack.OfType<OverlayAdjustment>().Select(card => (card.Layer.FileName, card.Layer.FaceSide)).SequenceEqual(
                  stack.OfType<OverlayAdjustment>().Select(card => (card.Layer.FileName, card.Layer.FaceSide))),
            "project: the original, the paint and the cards come back");
        Check(TextureCompose.Compose(project.Painted!, project.Stack.ToList()).Pixels.SequenceEqual(TextureCompose.Compose(painted, stack).Pixels),
            "project: what it shows is the same texel for texel");
        Check(ReferenceEquals(((OverlayAdjustment)project.Stack[1]).Layer, ((OverlayAdjustment)project.Stack[6]).Layer), "project: two cards of one overlay share its layer again");
        Check(!new TextureEditorDocument(project.Original, project.Stack, project.Painted).Dirty, "project: a reopened texture has nothing to save");

        // Without paint, over pixels no file holds.
        var plain = store.Keep(save with { Hash = TextureFiles.Hash("plain"u8) }, [], original, null, "", []);
        (project, _) = store.Load(save.Target, TextureFiles.Hash("plain"u8));
        Check(project is { Painted: null, Stack.Count: 0 } && project.Original.Pixels.SequenceEqual(original.Pixels) && project.OriginalHash == plain,
            "project: an original without a file is kept from its pixels");
        Check(store.Load(save.Target, TextureFiles.Hash("other"u8)) is (null, false) && store.Load(Path.Combine(root, "Mods", "Ring Mod", "other.tex"), save.Hash) is (null, false),
            "project: another hash or another file has no layers");
    }

    /// <summary> project_lifetime: layers stay while their file is as saved, or can still come back, and go after "Keep for" otherwise. </summary>
    private static void ProjectLifetime(string root)
    {
        var cache = MakeCache(root);
        var store = new TextureProjectStore(() => cache, (_, _) => { });
        var projects = Path.Combine(cache, TextureProjectStore.FolderName);
        var mods = Path.Combine(root, "Mods");
        var mod = Path.Combine(mods, "Ring Mod");
        var target = Path.Combine(mod, "ring.tex");
        Directory.CreateDirectory(mod);
        Directory.CreateDirectory(Path.Combine(mods, "Band Mod"));
        var week = TimeSpan.FromDays(7);
        var start = DateTimeOffset.UtcNow;
        var original = new RgbaImage(8, 8, RandomPixels(8, 8, 3));
        var painted = new RgbaImage(8, 8, RandomPixels(8, 8, 4));
        byte[] Save(string name, RgbaImage paint)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(name);
            File.WriteAllBytes(target, bytes);
            store.Keep(RingSave with { Target = target, ModRoot = mod, Hash = TextureFiles.Hash(bytes) }, [], original, paint, "", []);
            return bytes;
        }
        bool Has(byte[] saved) => store.Load(target, TextureFiles.Hash(saved)).Project != null;
        void Sweep(double days, params byte[][] backups)
            => store.CleanUp(week, start.AddDays(days), record => backups.Any(backup => TextureFiles.Hash(backup) == record.SavedHash));

        var first = Save("first", painted);
        Sweep(0);
        Sweep(100);
        Sweep(400);
        Check(Has(first), "lifetime: layers stay while the file is as saved, past Keep for");

        var second = Save("second save", painted);
        Sweep(401);
        Check(Has(first) && Has(second), "lifetime: a save over it leaves the older layers for an undo");
        Sweep(407);
        Check(Has(first), "lifetime: the time runs from when the file was found changed");
        Sweep(409, first);
        Check(Has(first), "lifetime: a backup that can bring the older file back keeps its layers past Keep for");
        // The undo itself: the older file is back, the younger one's layers wait in their turn.
        File.WriteAllBytes(target, first);
        Sweep(410);
        Sweep(416);
        Check(Has(first) && Has(second), "lifetime: after an undo both saves' layers are there");
        Sweep(418);
        Check(Has(first) && !Has(second), "lifetime: the undone save's layers go after Keep for");
        Check(ProjectFiles(projects, "*.tiles").Length == 1 && ProjectFiles(projects, "*.tex").Length == 1, "lifetime: what the kept layers share with them stays");

        // The mods folder can't be reached: a missing drive, a library that moved.
        Directory.Move(mods, mods + " away");
        Sweep(430);
        Sweep(460);
        Directory.CreateDirectory(mods);
        Sweep(490);
        Check(Has(first), "lifetime: nothing goes while the mods folder can't be reached");
        Directory.Delete(mods);
        Directory.Move(mods + " away", mods);
        Sweep(491);
        Check(Has(first), "lifetime: nor once it's back");

        // The mod is gone, its folder reachable.
        Directory.Delete(mod, true);
        Sweep(500);
        Sweep(506);
        var waits = Has(first);
        Sweep(508);
        Check(waits && !Has(first) && !Directory.EnumerateFileSystemEntries(projects).Any(), "lifetime: a deleted mod's layers go after Keep for, with everything of theirs");
    }

    /// <summary> An 8-bit RGBA PNG of one colour whose blue channel is <paramref name="blue"/>; the fake converter keeps a TGA's first byte (blue). </summary>
    private static string Png(string path, int width, int height, byte blue)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(width, height,
            new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 100, blue, 255));
        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);
        return path;
    }

    /// <summary> The PNG with a header that claims a square of <paramref name="side"/> pixels, and image data that doesn't decompress. </summary>
    private static byte[] OversizedPng(byte[] png, int side)
    {
        // A chunk: the length of its data, its name, the data, and the checksum of name and data. IHDR comes first, after 8 bytes.
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), side);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), side);
        Seal(12);
        var data = png.AsSpan().IndexOf("IDAT"u8);
        png[data + 4] = 0;
        Seal(data);
        return png;

        void Seal(int name)
        {
            var length = 4 + BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(name - 4));
            var crc = uint.MaxValue;
            foreach (var value in png.AsSpan(name, length))
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
            }
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(name + length), ~crc);
        }
    }

    private static void SetStale(string directory)
    {
        var stale = DateTime.UtcNow - TimeSpan.FromDays(2);
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(path, stale);
        Directory.SetLastWriteTimeUtc(directory, stale);
    }

    private static string MakeCache(string root)
    {
        Directory.CreateDirectory(root);
        return TextureFiles.EnsureCacheRoot(root);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly TextureEditService Service;
        public readonly FakeBackend Backend;
        public readonly Configuration Config;
        public readonly ModelBackupStore Backups;
        public readonly string ConfigDir;
        public readonly TextureEditRequest Request;
        public Fixture(string root, uint format, bool vanilla = false, bool watch = false, TimeSpan? cleanupInterval = null, bool withMeta = false,
            byte[]? original = null, HistoryLog? history = null)
        {
            ConfigDir = Path.Combine(root, "config"); Directory.CreateDirectory(ConfigDir);
            var cacheDirectory = Path.Combine(root, "cache");
            MakeCache(cacheDirectory);
            Config = new Configuration { TextureCacheDirectory = cacheDirectory };
            Backups = new ModelBackupStore(ConfigDir);
            Backend = new FakeBackend(root, format, Backups, vanilla, withMeta, original);
            Request = new TextureEditRequest("chara/test.tex", vanilla ? "chara/test.tex" : Backend.Target,
                vanilla ? "" : "Mod", Backend.ModRoot, "Files/chara/test.tex", null, 0, vanilla ? "Mod" : "");
            Service = new TextureEditService(Backend, Config, ConfigDir, Backups, (_, _) => { }, watch, cleanupInterval, history);
            // Only a watched file can still be changing.
            if (!watch)
                Service.SaveSettle = TimeSpan.Zero;
        }
        public void Dispose() => Service.Dispose();
    }

    // This fixture tests orchestration and validation, not the real Penumbra/Photoshop codecs.
    private sealed class FakeBackend : ITextureEditBackend
    {
        public readonly string ModRoot;
        public readonly string Target;
        public readonly byte[] Original;
        private readonly ModelBackupStore _backups;
        private readonly bool _vanilla;
        public int Commits, VariantCommits, Encodes, Conversions, Checks;
        public Guid? LastShown;
        public TextureType LastFormat;
        public bool FailConversion, FailCommit, RefreshWarning;
        /// <summary>Block-compressed encodes decode with other colours, so the compression check fails.</summary>
        public bool Lossy;
        public Action? OnEncode;
        /// <summary>Set to make saves wait, as when Penumbra is unavailable or doesn't list the mod.</summary>
        public string? Wait;
        /// <summary>The wait is for Penumbra to list the mod again.</summary>
        public bool ModUnlisted;
        private string Meta => Path.Combine(ModRoot, "meta.json");
        /// <summary>The TEX files converted to TGA, as the converter received them.</summary>
        public readonly List<byte[]> TargaInputs = [];
        public FakeBackend(string root, uint format, ModelBackupStore backups, bool vanilla, bool withMeta = false, byte[]? original = null)
        {
            _backups = backups; _vanilla = vanilla;
            ModRoot = Path.Combine(root, "Mod"); Target = Path.Combine(ModRoot, "Files", "chara", "test.tex");
            Original = original ?? Tex(format, 8, 8, 4, 12);
            if (vanilla) return;
            if (withMeta)
            {
                // A registered v4 mod, which variant groups need.
                Directory.CreateDirectory(ModRoot);
                TextureModBackend.StageGameTextureMod(ModRoot, "Mod", "chara/test.tex", Original);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllBytes(Target, Original);
        }
        public Task<TextureSource> CaptureAsync(TextureEditRequest request, CancellationToken token)
        {
            // As TextureModBackend captures: the header of the normalized file, the bytes and hash as stored.
            var h = TextureFiles.ReadOriginal(Original).Header;
            // Each game path gets its own file in the mod, so a batch can hold several textures.
            var relative = "Files/" + request.GamePath;
            var target = Path.Combine(ModRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!_vanilla && request.Copy is null && !File.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, Original);
            }
            return Task.FromResult(new TextureSource(Original, new TextureEditSession
            {
                GamePath = request.GamePath, ModDirectory = "Mod", ModRoot = ModRoot, RelativePath = relative, JobId = request.JobId,
                NewModName = request.NewModName, NeedsMod = _vanilla, CollectionId = Guid.NewGuid(),
                Format = h.Format, Width = 8, Height = 8, MipMaps = h.Mips > 1,
                LastCommittedHash = _vanilla || request.Copy is not null ? "" : TextureFiles.Hash(Original), PendingCopy = request.Copy is null ? null : new TextureCopyPlan(),
                MappingFingerprint = File.Exists(Meta) ? TextureModBackend.TextureMappingFingerprint(ModRoot, relative) : "",
            }));
        }
        // As TextureModBackend checks before encoding, minus Penumbra and the live actor.
        public Task CheckAsync(TextureEditSession s, CancellationToken token)
        {
            Checks++;
            if (Wait is { } wait) throw new TextureWaitException(wait, ModUnlisted);
            if (!s.NeedsMod && File.Exists(Meta)) TextureModBackend.EnsureTextureMappingForRegression(s);
            return Task.CompletedTask;
        }
        public Task<TextureRebase> RebaseAsync(TextureEditSession s, CancellationToken token)
        {
            if (Wait is { } wait) throw new TextureWaitException(wait);
            if (File.Exists(Meta) && TextureModBackend.TextureGamePaths(ModRoot, s.RelativePath).Count == 0)
                throw new IOException("The mod no longer uses this texture's file.");
            var bytes = File.ReadAllBytes(s.TargetFile);
            var h = TextureFiles.ReadOriginal(bytes).Header;
            var variants = s.Variants.Where(v => v.RelativePath.Length > 0 && File.Exists(s.VariantTargetFile(v)))
                .ToDictionary(v => v.Name, v => TextureFiles.Hash(File.ReadAllBytes(s.VariantTargetFile(v))), StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(new TextureRebase(TextureFiles.Hash(bytes),
                File.Exists(Meta) ? TextureModBackend.TextureMappingFingerprint(ModRoot, s.RelativePath) : "", h.Format, h.Width, h.Height, variants));
        }
        /// <summary>Set to run each conversion itself: gets the output, and what writes the converted file to a path.</summary>
        public Func<string, Action<string>, Task>? Convert;
        public Task ConvertAsync(string input, string output, TextureType format, bool mipMaps)
            => TextureModBackend.ConvertableAsync(input, output, format, mipMaps, source =>
                Convert is { } convert ? convert(output, file => ConvertNow(source, file, format, mipMaps)) : ConvertNow(source, output, format, mipMaps));
        private Task ConvertNow(string input, string output, TextureType format, bool mipMaps)
        {
            Conversions++;
            if (FailConversion) throw new IOException("Simulated converter failure");
            if (format == TextureType.Targa)
            {
                TargaInputs.Add(File.ReadAllBytes(input));
                File.WriteAllBytes(output, Tga(8, 8, 12));
            }
            else
            {
                var source = File.ReadAllBytes(input);
                var code = format switch
                {
                    TextureType.Bc1Tex => TexFile.TextureFormat.BC1, TextureType.Bc3Tex => TexFile.TextureFormat.BC3,
                    TextureType.Bc4Tex => TexFile.TextureFormat.BC4, TextureType.Bc5Tex => TexFile.TextureFormat.BC5,
                    TextureType.Bc7Tex => TexFile.TextureFormat.BC7, _ => TexFile.TextureFormat.B8G8R8A8,
                };
                // The compression check converts TEX files; their first data byte stands for every pixel, as a TGA's does.
                var tex = BinaryPrimitives.ReadUInt32LittleEndian(source) == 0x00800000;
                // As Penumbra: it can't make a TEX without mipmaps from one that has some.
                if (tex && !mipMaps && (source[14] & 0x7F) > 1) throw new Exception("Could not create the requested 1 mip maps");
                var (width, height) = tex
                    ? (BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(8)), BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(10)))
                    : TextureFiles.ValidateTga(source);
                var value = source[tex ? 80 : 18];
                if (Lossy && tex && format == TextureType.RgbaTex && TextureFiles.IsBlockCompressed(BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(4))))
                    value += 60;
                File.WriteAllBytes(output, Tex((uint)code, width, height, mipMaps ? TextureFiles.FullMipCount(width, height) : 1, value));
                // Decoding the check's encode isn't a save's encode.
                if (mipMaps && !(tex && format == TextureType.RgbaTex)) { LastFormat = format; Encodes++; OnEncode?.Invoke(); }
            }
            return Task.CompletedTask;
        }
        public Task<TextureCommit> CommitAsync(TextureEditSession s, byte[] tex, Func<bool> current, CancellationToken token)
        {
            if (FailCommit) throw new IOException("Simulated commit failure");
            var h = TextureFiles.ReadTex(tex);
            if (!TextureFiles.IsSessionFormat(h.Format, s)) throw new IOException("Incorrect format");
            if (!current()) throw new OperationCanceledException();
            string backup = "";
            if (s.PendingCopy is not null)
            {
                File.WriteAllBytes(s.TargetFile, tex);
                s.PendingCopy = null;
            }
            else if (s.NeedsMod)
            {
                Directory.CreateDirectory(ModRoot);
                TextureModBackend.StageGameTextureMod(ModRoot, "Mod", s.GamePath, tex);
                s.NeedsMod = false;
                s.MappingFingerprint = TextureModBackend.TextureMappingFingerprint(ModRoot, s.RelativePath);
            }
            else
            {
                if (File.Exists(Meta)) TextureModBackend.EnsureTextureMappingForRegression(s);
                if (TextureFiles.Hash(File.ReadAllBytes(s.TargetFile)) != s.LastCommittedHash) throw new TextureConflictException("Destination changed");
                backup = TextureFiles.Replace(s.TargetFile, ModRoot, s.RelativePath, "Mod", tex, s.LastCommittedHash, _backups, current, token);
            }
            Interlocked.Increment(ref Commits);
            return Task.FromResult(new TextureCommit(TextureFiles.Hash(tex), backup, "Saved"));
        }
        public Task<TextureVariantCommit> CommitVariantAsync(TextureEditSession s, TextureVariant variant, byte[] tex, Func<bool> current, CancellationToken token)
        {
            var result = TextureModBackend.CommitTextureVariantFiles(s, variant, tex, _backups, current, token);
            Interlocked.Increment(ref VariantCommits);
            return Task.FromResult(result);
        }
        public Task<string> RefreshAsync(IReadOnlyList<TextureRefresh> items, CancellationToken token)
        {
            LastShown = items[^1].ShowOption;
            Interlocked.Increment(ref Refreshes);
            RefreshedMods.Add(items.Select(item => item.Session.ModDirectory).Distinct().Count());
            var status = RefreshWarning ? "Texture saved; refresh needs attention" : "Saved and redrawn";
            if (!RefreshOnFramework) return Task.FromResult(status);
            // As Dalamud's framework: what awaits this goes on inline on the thread that ran it.
            var done = new TaskCompletionSource<string>();
            Framework = new Thread(() => { Thread.Sleep(200); done.SetResult(status); }) { IsBackground = true };
            Framework.Start();
            return done.Task;
        }
        public bool RefreshOnFramework;
        public Thread? Framework;
        public int Refreshes;
        public readonly List<int> RefreshedMods = [];
    }

    private static byte[] Tga(int width, int height, byte value)
    {
        var bytes = new byte[18 + width * height * 4];
        bytes[2] = 2; bytes[16] = 32; bytes[17] = 0x28;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), (ushort)height);
        bytes.AsSpan(18).Fill(value);
        return bytes;
    }
    internal static byte[] Tex(uint format, int width, int height, int mips, byte value)
    {
        var sizes = Enumerable.Range(0, mips).Select(m => format == (uint)TexFile.TextureFormat.B8G8R8A8
            ? Math.Max(1, width >> m) * Math.Max(1, height >> m) * 4
            : ((Math.Max(1, width >> m) + 3) / 4) * ((Math.Max(1, height >> m) + 3) / 4) *
              (format == (uint)TexFile.TextureFormat.BC1 || format == (uint)TexFile.TextureFormat.BC4 ? 8 : 16)).ToArray();
        var bytes = new byte[80 + sizes.Sum()];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        bytes[12] = 1; bytes[14] = (byte)mips;
        var offset = 80;
        for (var m = 0; m < mips; m++) { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + m * 4), (uint)offset); offset += sizes[m]; }
        bytes.AsSpan(80).Fill(value);
        return bytes;
    }

    /// <summary> The texture as old mod tools wrote it: offsets for uncompressed mips, and one more mip claimed than stored. </summary>
    private static byte[] UncompressedOffsets(byte[] tex)
    {
        var bytes = (byte[])tex.Clone();
        int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8)), height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10));
        var mips = ++bytes[14];
        var offset = 80;
        for (var m = 0; m < mips; m++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + m * 4), (uint)offset);
            offset += Math.Max(1, width >> m) * Math.Max(1, height >> m) * 4;
        }
        return bytes;
    }

    // Drops over a session (bridge-1, bridge-2): scratch files and cleanup, and unsaved working images.
    public static async Task RunDropsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-texture-drops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await DropCleanupAsync(Path.Combine(root, "drop-cleanup"));
            await DropKeepsUnsavedWorkingImageAsync(Path.Combine(root, "drop-unsaved"));
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid test root.");
            Directory.Delete(root, true);
        }
    }

    /// <summary> bridge-1: a session a DDS drop or an Undo replace used is removed by automatic cleanup again. </summary>
    private static async Task DropCleanupAsync(string root)
    {
        var images = Path.Combine(root, "images");
        Directory.CreateDirectory(images);
        using (var f = new Fixture(Path.Combine(root, "dds"), (uint)TexFile.TextureFormat.BC7))
        {
            var dds = Path.Combine(images, "Painted.dds");
            File.WriteAllBytes(dds, [1, 2, 3, 4]);
            await f.Service.ReplaceAsync(f.Request, dds);
            var s = f.Service.Sessions.Single();
            var work = Path.Combine(s.Directory, "drop-work");
            Check(!Directory.Exists(work) || !Directory.EnumerateFiles(work).Any(), "drop: a dropped DDS leaves no scratch files once converted");
            await f.Service.SetPausedAsync(s.Id, true);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory),
                "drop: automatic cleanup removes a stale session a DDS drop used");
        }

        using (var f = new Fixture(Path.Combine(root, "undo"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.ReplaceAsync(f.Request, Png(Path.Combine(images, "Red.png"), 8, 8, 30));
            var s = f.Service.Sessions.Single();
            await f.Service.UndoReplaceAsync(s.Id);
            var work = Path.Combine(s.Directory, "drop-work");
            Check(!Directory.Exists(work) || !Directory.EnumerateFiles(work).Any(), "drop: an Undo replace leaves no scratch files");
            await f.Service.SetPausedAsync(s.Id, true);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory),
                "drop: automatic cleanup removes a stale session after an Undo replace");
        }

        using (var f = new Fixture(Path.Combine(root, "leftover"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            // A drop that stopped halfway, as when the game closed during its conversion.
            var work = Path.Combine(s.Directory, "drop-work");
            Directory.CreateDirectory(work);
            foreach (var name in new[] { "dropped.dds", "dropped.tex", "dropped.tga", "restored.tex" })
                File.WriteAllBytes(Path.Combine(work, name), [1]);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory),
                "drop: drop scratch files left behind count as the service's own files");
        }

        // The same for a save that was compressing, and for an overlay the Texture Editor was reading.
        foreach (var (folder, name) in new[] { ("compression-work", "captured.tex"), ("drop-work", "overlay-" + Guid.NewGuid().ToString("N") + ".dds") })
        {
            using var f = new Fixture(Path.Combine(root, "leftover-" + folder), (uint)TexFile.TextureFormat.BC7);
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            Directory.CreateDirectory(Path.Combine(s.Directory, folder));
            var own = Path.Combine(s.Directory, "overlay-source.psd");
            File.WriteAllBytes(own, [1]);
            File.WriteAllBytes(Path.Combine(s.Directory, folder, name), [1]);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 0 && File.Exists(own), "drop: an artist's own file beside the TGA is kept, whatever it is called");
            File.Delete(own);
            SetStale(s.Directory);
            Check(await f.Service.CleanupStaleSessionsAsync() == 1 && !Directory.Exists(s.Directory),
                $"drop: a stopped save's or overlay's leftover in {folder} counts as the service's own file");
        }
    }

    /// <summary>
    /// bridge-2: a drop over a working TGA holding edits the game doesn't have yet still reaches the game,
    /// but the TGA is kept and the session pauses, so the edits neither vanish nor go over the drop.
    /// </summary>
    private static async Task DropKeepsUnsavedWorkingImageAsync(string root)
    {
        var images = Path.Combine(root, "images");
        Directory.CreateDirectory(images);
        var png = Png(Path.Combine(images, "Red.png"), 8, 8, 30);

        // A paused session whose TGA was edited.
        using (var f = new Fixture(Path.Combine(root, "paused"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            await f.Service.SetPausedAsync(s.Id, true);
            var edited = Tga(8, 8, 55);
            File.WriteAllBytes(s.WorkingFile, edited);

            var result = await f.Service.ReplaceAsync(f.Request, png);
            s = f.Service.Sessions.Single();
            Check(result.Outcome == ExternalTextureOutcome.Applied && File.ReadAllBytes(s.TargetFile)[80] == 30,
                "drop: a drop over an edited, paused working TGA still reaches the game");
            Check(File.ReadAllBytes(s.WorkingFile).SequenceEqual(edited) && s.Paused,
                "drop: the edited working TGA is kept and the session stays paused");
            await f.Service.ProcessPendingAsync(true);
            Check(File.ReadAllBytes(s.TargetFile)[80] == 30 && f.Backend.Commits == 1, "drop: the kept edits don't go over the drop on their own");

            await f.Service.UndoReplaceAsync(s.Id);
            s = f.Service.Sessions.Single();
            Check(File.ReadAllBytes(s.TargetFile).SequenceEqual(f.Backend.Original) && File.ReadAllBytes(s.WorkingFile).SequenceEqual(edited) && s.Paused,
                "drop: its Undo puts the texture back and keeps the edited working TGA too");

            await f.Service.SetPausedAsync(s.Id, false);
            await f.Service.ProcessPendingAsync(true);
            Check(File.ReadAllBytes(s.TargetFile)[80] == 55, "drop: Resume saves the kept edits");
        }

        // An editor save the watcher hasn't taken yet (inside its settle time, or waiting).
        using (var f = new Fixture(Path.Combine(root, "settling"), (uint)TexFile.TextureFormat.BC7))
        {
            await f.Service.StartAsync(f.Request, false);
            var s = f.Service.Sessions.Single();
            var edited = Tga(8, 8, 66);
            File.WriteAllBytes(s.WorkingFile, edited);
            var result = await f.Service.ReplaceAsync(f.Request, png);
            s = f.Service.Sessions.Single();
            Check(result.Outcome == ExternalTextureOutcome.Applied && File.ReadAllBytes(s.TargetFile)[80] == 30 &&
                  File.ReadAllBytes(s.WorkingFile).SequenceEqual(edited) && s.Paused,
                "drop: a drop during an editor save applies the drop and keeps the save's TGA");
            await f.Service.ProcessPendingAsync(true);
            Check(File.ReadAllBytes(s.TargetFile)[80] == 30, "drop: the pending editor save waits for Resume");
        }
    }
}
