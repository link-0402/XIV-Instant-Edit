using System.Buffers.Binary;
using InstantEdit.Services;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Studio.Services.Stash;
using InstantEdit.Studio.Services.Unity;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Hardening from the testing-branch review: a file Instant Edit wrote is never the copy kept for a
/// user's own mapping (S08-1), absolute and network paths in a meta.json are outside the mod and never
/// touched (S08-2), groups of an unknown type keep their files (S08-3), a Unity package cannot fill
/// memory or the drive (S09-2), a folder scan stops at its cap (S09-7), our own leftover temporary files
/// are swept and nothing else (S13-6), and a damaged game model is refused before its sizes are used (UP2).
/// </summary>
internal static class ReviewHardeningScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ReviewHardening");
        Directory.CreateDirectory(root);

        ALedgerFileIsNeverKeptForTheUsersMapping();
        CopiesTheUserMadeAreStillMergedAroundALedgerFile();

        OutsidePathsMapToNoFile();
        ClimbingAndDrivePathsMapToNoFile(root);
        TheGraphDoesNotReadAFileOutsideTheMod(root);
        APasteDoesNotReadAFileOutsideTheSourceMod(root);

        FilesOfAnUnknownGroupTypeAreNotUnused();
        FilesOfAnUnknownGroupsContainersAreNotUnused();
        AnUnknownGroupsContainersCarryFilesForEveryone();

        TheScanStopsKeepingPreviewsPastItsBudget(root);
        TheScanCountsPathnamesInItsBudget(root);
        TheScanCountsTextAtTheMemoryItTakes(root);
        TextLetGoOfIsTakenOffTheBudget(root);
        ExtractionRefusesAnOversizedEntry(root);
        ExtractionStopsPastTheExpansionLimit(root);
        ExtractionChecksTheWholeRunFitsTheDrive(root);
        ExtractionStopsInsideAnEntryWhenCancelled(root);

        AFolderScanStopsAtItsCap(root);
        OnlyOurOldTemporaryFilesAreSwept(root);
        ADamagedModelsSizesAreRefused();
    }

    // ── S09-7 ────────────────────────────────────────────────────────────────

    private static void AFolderScanStopsAtItsCap(string root)
    {
        var folder = Path.Combine(root, "scan-cap");
        Directory.CreateDirectory(folder);
        foreach (var i in Enumerable.Range(0, 10))
            File.WriteAllBytes(Path.Combine(folder, $"{i}.png"), [1]);
        var whole = StashManifest.Scan(folder, 10);
        var cut = StashManifest.Scan(folder, 9);
        Require(!whole.Truncated && whole.Entries.Count == 10 && cut.Truncated && cut.Entries.Count == 9, "a folder scan stops at its cap and says so");

        var metas = Path.Combine(root, "scan-metas");
        Directory.CreateDirectory(metas);
        foreach (var i in Enumerable.Range(0, 9))
            File.WriteAllText(Path.Combine(metas, $"{i}.png.meta"), "guid: 0");
        Require(!StashManifest.Scan(metas, 3).Truncated && StashManifest.Scan(metas, 2).Truncated, "files a folder scan doesn't list count against a wider cap");
    }

    // ── S13-6 ────────────────────────────────────────────────────────────────

    private static void OnlyOurOldTemporaryFilesAreSwept(string root)
    {
        var folder = Path.Combine(root, "sweep");
        Directory.CreateDirectory(folder);
        var now = DateTime.UtcNow;
        const string id = "0123456789abcdef0123456789abcdef";
        void Aged(string name, bool directory, double created, double written)
        {
            var path = Path.Combine(folder, name);
            FileSystemInfo entry = directory ? Directory.CreateDirectory(path) : new FileInfo(path);
            File.WriteAllText(directory ? Path.Combine(path, "meta.json") : path, "{}");
            entry.CreationTimeUtc = now.AddDays(-created);
            entry.LastWriteTimeUtc = now.AddDays(-written);
        }
        string[] gone = [$".instant-edit-{id}.tmp", $"ring.mdl.instant-edit-{id}.tmp", $".instant-edit-write-{id}.tmp", $".instant-edit-physics-{id}.tmp"];
        foreach (var name in gone)
            Aged(name, name.Contains("physics", StringComparison.Ordinal), 2, 2);
        Aged($".instant-edit-cleanup-{id}.tmp", true, 20, 20);          // may be a mod's only intact copy
        Aged($".instant-edit-new-{id}.tmp", false, 0.5, 20);            // a copy made today of an old file
        Aged($".instant-edit-busy-{id}.tmp", true, 20, 0.5);            // written to today
        Aged($"Ring Mod.instant-edit-{id}.tmp", true, 20, 20);          // a texture mod's staging
        Aged(".instant-edit-notes.tmp", false, 20, 20);
        Aged($"ring.instant-edit-{id}.tmp.bak", false, 20, 20);
        Aged($"{id}.tmp", false, 20, 20);
        Aged("ring.mdl", false, 20, 20);
        List<string> Names() => [.. Directory.GetFileSystemEntries(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
        var kept = Names().Except(gone).ToList();
        LeftoverTemps.Sweep(folder, now);
        var left = Names();
        Require(kept.Count == 8 && left.SequenceEqual(kept), $"only our own temporary files over a day old are swept (left: {string.Join(", ", left)})");
        LeftoverTemps.Sweep(Path.Combine(folder, "gone"), now);
        LeftoverTemps.SweepOnce(null);
    }

    // ── UP2 ──────────────────────────────────────────────────────────────────

    private static void ADamagedModelsSizesAreRefused()
    {
        var model = InstantEdit.TestSupport.TestModels.TwoMeshModel();
        Require(VanillaModelReader.Read(model).BoneNames.Length == 1, "a sound model is read");
        var strings = 68 + 2 * 136;
        var header = strings + 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(model.AsSpan(strings + 4));
        var boneTables = header + 56 + 3 * 60 + 2 * 36 + 2 * 16 + 4 + 4;
        (string What, int At, byte[] Value)[] damages =
        [
            ("vertex declarations' size", 4, [0xF0, 0xFF, 0xFF, 0xFF]),
            ("data size", 8, [0xF0, 0xFF, 0xFF, 0xFF]),
            ("name table's size", strings + 4, [0xF0, 0xFF, 0xFF, 0x7F]),
            ("mesh count", header + 4, [0xFF, 0xFF]),
            ("bone count", header + 12, [0xFF, 0xFF]),
            ("bone table's size", boneTables + 2, [0xFF, 0xFF]),
        ];
        foreach (var (what, at, value) in damages)
        {
            var damaged = (byte[])model.Clone();
            value.CopyTo(damaged, at);
            var before = GC.GetAllocatedBytesForCurrentThread();
            Exception? error = null;
            try { VanillaModelReader.Read(damaged); }
            catch (Exception ex) { error = ex; }
            Require(error is InvalidDataException && GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20,
                $"a model whose {what} is damaged is refused before it is used ({error?.GetType().Name ?? "read"})");
        }
    }

    // ── S08-1 ────────────────────────────────────────────────────────────────

    private static TestModFolder SameBytesMod(JObject files, params string[] rels)
    {
        var mod = new TestModFolder();
        foreach (var rel in rels)
            mod.File(rel, System.Text.Encoding.UTF8.GetBytes("same bytes"));
        mod.Meta(new JObject { ["FileVersion"] = 4, ["Name"] = "Ring Mod", ["DefaultData"] = new JObject { ["Files"] = files } }.ToString());
        return mod;
    }

    private static void ALedgerFileIsNeverKeptForTheUsersMapping()
    {
        using var mod = SameBytesMod(new JObject { ["chara/a.bin"] = "instant_edit/a.bin", ["chara/b.bin"] = "alt/b.bin" }, "instant_edit/a.bin", "alt/b.bin");
        var sets = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string> { "instant_edit/a.bin" }, CancellationToken.None);
        Require(sets.Count == 0, "a user's file equal to one Instant Edit wrote is not re-pointed at it, since the next update rewrites that file in place");
    }

    private static void CopiesTheUserMadeAreStillMergedAroundALedgerFile()
    {
        using var mod = SameBytesMod(new JObject { ["chara/a.bin"] = "instant_edit/a.bin", ["chara/b.bin"] = "alt/bb.bin", ["chara/c.bin"] = "alt/c.bin" },
            "instant_edit/a.bin", "alt/bb.bin", "alt/c.bin");
        var set = DuplicateFiles.Scan(PenumbraModMeta.Load(mod.Path), mod.Path, new HashSet<string> { "instant_edit/a.bin" }, CancellationToken.None).Single();
        Require(set.Keeper == "alt/c.bin" && set.Others.SequenceEqual(["alt/bb.bin"]),
            "the user's own copies are merged among themselves, and the file Instant Edit wrote is neither kept for them nor deleted");
    }

    // ── S08-2 ────────────────────────────────────────────────────────────────

    private const string UncPath = @"\\198.51.100.7\share\x.tex";

    private static void OutsidePathsMapToNoFile()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ie-mod-folder");
        var absolute = Path.Combine(Path.GetTempPath(), "notes.txt");
        foreach (var value in new[] { UncPath, absolute })
        {
            var disk = PathNormalizer.ToDiskPath(folder, value);
            Require(disk.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !disk.Contains("198.51.100.7") && !File.Exists(disk),
                $"an absolute or network meta.json value maps to no file outside the mod folder ({value.Length} chars)");
        }
        Require(PathNormalizer.ToDiskPath(folder, @"files\a.bin") == Path.Combine(folder, "files", "a.bin"), "a relative value still maps under the mod folder");
    }

    private static void ClimbingAndDrivePathsMapToNoFile(string root)
    {
        var folder = Path.Combine(root, "climb-mod");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(root, "climb-outside.tex"), new byte[10]);
        var standIn = Path.Combine(folder, PathNormalizer.OutsideModName);
        var drive = Path.GetPathRoot(root)!.TrimEnd('\\');
        foreach (var value in new[] { @"..\climb-outside.tex", "../climb-outside.tex", @"files\..\..\climb-outside.tex", $"{drive}climb-outside.tex", $@"\{drive}\climb-outside.tex" })
            Require(PathNormalizer.ToDiskPath(folder, value) == standIn,
                $"a meta.json value that climbs out of the mod or names a drive maps to no file ({value} -> {PathNormalizer.ToDiskPath(folder, value)})");
    }

    private sealed class NoGameFiles : IVanillaFiles
    {
        public bool Exists(string gamePath) => false;
        public byte[]? TryReadBytes(string gamePath) => null;
    }

    private static void TheGraphDoesNotReadAFileOutsideTheMod(string root)
    {
        var mod = Path.Combine(root, "graph-mod");
        Directory.CreateDirectory(mod);
        var outside = Path.Combine(root, "outside.tex");
        File.WriteAllBytes(outside, new byte[200]);
        const string gamePath = "chara/accessory/a0053/texture/c0201a0053_rir_base.tex";
        var graph = ResourceGraphBuilder.Build(new GraphInput
        {
            Folder = mod, Files = [new ModFileEntry(gamePath, outside, OptionRef.Default, true)], Swaps = [], Replacements = [],
        }, new ModFileFactsCache(), new NoGameFiles(), CancellationToken.None);
        var node = graph.Nodes.Values.Single(n => n.GamePath == gamePath);
        Require(node.Error is { Length: > 0 } && node.Size == -1,
            "a file the meta.json names by an absolute path is shown with an error and was not read");
    }

    private static void APasteDoesNotReadAFileOutsideTheSourceMod(string root)
    {
        var outside = Path.Combine(root, "outside-paste.bin");
        File.WriteAllBytes(outside, new byte[10]);
        using var source = SameBytesMod(new JObject { ["chara/a.bin"] = outside, ["chara/u.bin"] = UncPath });
        using var target = SameBytesMod(new JObject());
        var clip = ModPaste.CopyFiles(PenumbraModMeta.Load(source.Path), source.Path, "Ring Mod", OptionRef.Default,
            [("chara/a.bin", outside), ("chara/u.bin", UncPath)]);
        var plan = ModPaste.Plan(clip, PasteTarget.Into(OptionRef.Default), "Pasted", null, PenumbraModMeta.Load(target.Path), target.Path,
            new HashSet<string>(), _ => false, (_, _) => false);
        Require(plan.Missing.Count == 2, "an absolute or network source path is treated as missing, so a local file outside the mod is never copied into it");
    }

    // ── S08-3 ────────────────────────────────────────────────────────────────

    private static TestModFolder UnknownGroupMod(JObject group)
    {
        var mod = new TestModFolder();
        mod.File("files/a.bin", [1]);
        mod.File("files/g.bin", [2]);
        mod.File("old/unused.bin", [3]);
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Ring Mod",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { ["chara/a.bin"] = "files/a.bin" } },
            ["Groups"] = new JArray(group),
        }.ToString());
        return mod;
    }

    private static void AssertGroupFilesAreKept(TestModFolder mod, string what)
    {
        var meta = PenumbraModMeta.Load(mod.Path);
        var model = CheckModel.Build(meta, mod.Path);
        var plan = FileLocations.Plan(meta, mod.Path, new HashSet<string>());
        Require(model.Mappings.Any(m => m.RelPath == "files/g.bin"), $"{what}: the file is one of the mod's redirections");
        Require(plan.Moves.Any(m => m.FromRel == "files/g.bin") && plan.Obsolete.Contains("old/unused.bin"),
            $"{what}: File locations moves the file with its option (it is not swept as unused), and still sweeps a file nothing uses");
    }

    private static void FilesOfAnUnknownGroupTypeAreNotUnused()
    {
        using var mod = UnknownGroupMod(new JObject
        {
            ["Name"] = "Newer", ["Type"] = "Sliding",
            ["Options"] = new JArray(new JObject { ["Name"] = "x", ["Files"] = new JObject { ["chara/g.bin"] = "files/g.bin" } }),
        });
        AssertGroupFilesAreKept(mod, "an unknown group type");
    }

    private static void FilesOfAnUnknownGroupsContainersAreNotUnused()
    {
        using var mod = UnknownGroupMod(new JObject
        {
            ["Name"] = "Newer", ["Type"] = "Sliding",
            ["Containers"] = new JArray(new JObject { ["Files"] = new JObject { ["chara/g.bin"] = "files/g.bin" } }),
        });
        AssertGroupFilesAreKept(mod, "an unknown group type with containers");
    }

    private static void AnUnknownGroupsContainersCarryFilesForEveryone()
    {
        using var mod = UnknownGroupMod(new JObject
        {
            ["Name"] = "Newer", ["Type"] = "Sliding",
            ["Options"] = new JArray(new JObject { ["Name"] = "x", ["Files"] = new JObject { ["chara/o.bin"] = "files/a.bin" } }),
            ["Containers"] = new JArray(new JObject { ["Files"] = new JObject { ["chara/g.bin"] = "files/g.bin" } }),
        });
        var meta = PenumbraModMeta.Load(mod.Path);
        var files = meta.AllFiles().ToList();
        Require(meta.ReferencedRelKeys().Contains("files/g.bin") && files.Any(f => f.GamePath == "chara/g.bin" && f.Option.Option == "c#0"),
            "a container of an unknown group type is one of the mod's file sets, so its files count as used everywhere");
        Require(files.Any(f => f.GamePath == "chara/o.bin" && !f.Option.IsDefault), "and the group's options still carry their files");
    }

    // ── S09-2 ────────────────────────────────────────────────────────────────

    private static void WritePackage(string path, params (string Guid, string Pathname, byte[] Asset, byte[]? Preview)[] entries)
    {
        var tar = new List<(string, byte[])>();
        foreach (var (guid, pathname, asset, preview) in entries)
        {
            tar.Add(($"{guid}/asset", asset));
            tar.Add(($"{guid}/pathname", Utf8(pathname + "\n00")));
            if (preview != null) tar.Add(($"{guid}/preview.png", preview));
        }
        WriteEntries(path, tar.ToArray());
    }

    /// <summary>A package of these tar entries, in this order.</summary>
    private static void WriteEntries(string path, params (string Name, byte[] Data)[] entries)
    {
        using var file = File.Create(path);
        using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest);
        using var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Ustar);
        foreach (var (name, data) in entries)
            tar.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
    }

    private static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    private static string Guid(int n) => $"0a1b2c3d4e5f60718293a4b5c6d7{n:x4}";

    /// <summary>Runs a scan with the scan's budget set to <paramref name="budget"/>.</summary>
    private static UnityScanResult ScanWithBudget(string package, long budget)
    {
        var before = UnityPackageReader.MaxKeptBytes;
        try
        {
            UnityPackageReader.MaxKeptBytes = budget;
            return UnityPackageReader.Scan(package, _ => { }, CancellationToken.None);
        }
        finally { UnityPackageReader.MaxKeptBytes = before; }
    }

    private static bool Empty(string folder) => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();

    private static void TheScanStopsKeepingPreviewsPastItsBudget(string root)
    {
        var package = Path.Combine(root, "previews.unitypackage");
        WritePackage(package, Enumerable.Range(1, 6).Select(n => (Guid(n), $"Assets/T/t{n}.png", new byte[] { 1, 2, 3 }, (byte[]?)new byte[10_000])).ToArray());
        var before = UnityPackageReader.MaxKeptBytes;
        try
        {
            UnityPackageReader.MaxKeptBytes = 25_000;
            var scan = UnityPackageReader.Scan(package, _ => { }, CancellationToken.None);
            Require(scan.Assets.Count == 6 && scan.Assets.Count(a => a.PreviewPng != null) == 2,
                $"thumbnails past the scan's budget are not kept ({scan.Assets.Count(a => a.PreviewPng != null)} kept)");
            Require(scan.Warnings.Count == 1, "the user is told once that later thumbnails were skipped");
        }
        finally { UnityPackageReader.MaxKeptBytes = before; }
    }

    private static void TheScanCountsPathnamesInItsBudget(string root)
    {
        // Each path is about 4,000 characters, 8 KB as held: three fit a 25 KB budget.
        var package = Path.Combine(root, "pathnames.unitypackage");
        var name = new string('p', 4000);
        WritePackage(package, Enumerable.Range(1, 6).Select(n => (Guid(n), $"Assets/T/{name}{n}.png", new byte[] { 1, 2, 3 }, (byte[]?)null)).ToArray());
        var scan = ScanWithBudget(package, 25_000);
        Require(scan.Assets.Count == 3 && scan.Warnings.Count == 1,
            $"the asset paths a scan keeps count toward its budget ({scan.Assets.Count} assets, {scan.Warnings.Count} warning(s))");
    }

    private static void TheScanCountsTextAtTheMemoryItTakes(string root)
    {
        // 10,000 bytes of material text are 20,000 bytes as a string: over a 15,000 byte budget.
        var package = Path.Combine(root, "text-size.unitypackage");
        WritePackage(package, (Guid(1), "Assets/M/skin.mat", Utf8("%YAML 1.1\n" + new string('m', 9990)), null));
        var scan = ScanWithBudget(package, 15_000);
        Require(scan.BufferedAssetBytes == 0 && scan.Warnings.Count == 1,
            $"material text counts toward the budget at the memory it takes ({scan.BufferedAssetBytes} bytes kept)");
    }

    private static void TextLetGoOfIsTakenOffTheBudget(string root)
    {
        // Three animation clips come before their paths, so each is read, then let go of; the preview after them still fits.
        var package = Path.Combine(root, "let-go.unitypackage");
        var clip = Utf8("%YAML 1.1\n" + new string('a', 4990));
        WritePackage(package,
            (Guid(1), "Assets/A/w1.anim", clip, null),
            (Guid(2), "Assets/A/w2.anim", clip, null),
            (Guid(3), "Assets/A/w3.anim", clip, null),
            (Guid(4), "Assets/T/t.png", new byte[] { 1, 2, 3 }, new byte[10_000]));
        var scan = ScanWithBudget(package, 12_000);
        Require(scan.Assets.SingleOrDefault(a => a.PackagePath == "Assets/T/t.png")?.PreviewPng != null && scan.Warnings.Count == 0,
            $"text read and let go of no longer counts toward the budget ({scan.Warnings.Count} warning(s))");
    }

    private static void ExtractionRefusesAnOversizedEntry(string root)
    {
        var package = Path.Combine(root, "oversized.unitypackage");
        WritePackage(package, (Guid(1), "Assets/T/big.png", new byte[1000], null), (Guid(2), "Assets/T/small.png", new byte[50], null));
        var before = UnityPackageReader.MaxEntryBytes;
        try
        {
            UnityPackageReader.MaxEntryBytes = 100;
            var extraction = UnityPackageReader.Extract(UnityPackageReader.Scan(package, _ => { }, CancellationToken.None), Path.Combine(root, "oversized-out"), _ => { }, CancellationToken.None);
            Require(extraction.Failed == 1 && extraction.WrittenFiles.Count == 1 && extraction.WrittenFiles[0].EndsWith("small.png", StringComparison.Ordinal)
                    && !File.Exists(Path.Combine(extraction.RootFolder, "T", "big.png")),
                "an entry whose declared size is over the cap is not written, the others are");
        }
        finally { UnityPackageReader.MaxEntryBytes = before; }
    }

    private static void ExtractionStopsPastTheExpansionLimit(string root)
    {
        var package = Path.Combine(root, "expands.unitypackage");
        WritePackage(package, (Guid(1), "Assets/T/a.png", new byte[100], null), (Guid(2), "Assets/T/b.png", new byte[100], null));
        var before = UnityPackageReader.MaxExtractedBytes;
        var output = Path.Combine(root, "expands-out");
        try
        {
            UnityPackageReader.MaxExtractedBytes = 150;
            var scan = UnityPackageReader.Scan(package, _ => { }, CancellationToken.None);
            Exception? error = null;
            try { UnityPackageReader.Extract(scan, output, _ => { }, CancellationToken.None); }
            catch (Exception ex) { error = ex; }
            Require(error is InvalidDataException && !Directory.Exists(Path.Combine(output, "expands")),
                $"an extraction that writes more than the limit stops and leaves nothing behind ({error?.GetType().Name})");
        }
        finally { UnityPackageReader.MaxExtractedBytes = before; }
    }

    private static void ExtractionChecksTheWholeRunFitsTheDrive(string root)
    {
        // Each file fits the 150 bytes "free", both together don't.
        var package = Path.Combine(root, "fits.unitypackage");
        WritePackage(package, (Guid(1), "Assets/T/a.png", new byte[100], null), (Guid(2), "Assets/T/b.png", new byte[100], null));
        var output = Path.Combine(root, "fits-out");
        var before = UnityPackageReader.FreeSpaceOf;
        try
        {
            UnityPackageReader.FreeSpaceOf = _ => 150;
            var scan = UnityPackageReader.Scan(package, _ => { }, CancellationToken.None);
            Exception? error = null;
            try { UnityPackageReader.Extract(scan, output, _ => { }, CancellationToken.None); }
            catch (Exception ex) { error = ex; }
            Require(error is IOException && Empty(output),
                $"an extraction whose ticked files need more than the drive has free writes nothing ({error?.GetType().Name})");
        }
        finally { UnityPackageReader.FreeSpaceOf = before; }
    }

    private static void ExtractionStopsInsideAnEntryWhenCancelled(string root)
    {
        // The asset is the package's last entry, so only a check inside its copy can see the stop.
        var package = Path.Combine(root, "stop-inside.unitypackage");
        WriteEntries(package, ($"{Guid(1)}/pathname", Utf8("Assets/T/a.png\n00")), ($"{Guid(1)}/asset", new byte[300_000]));
        var output = Path.Combine(root, "stop-inside-out");
        var scan = UnityPackageReader.Scan(package, _ => { }, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        Exception? error = null;
        try { UnityPackageReader.Extract(scan, output, _ => stop.Cancel(), stop.Token); }
        catch (Exception ex) { error = ex; }
        Require(error is OperationCanceledException && Empty(output),
            $"a stop while one file is copied ends the extraction and leaves nothing behind ({error?.GetType().Name ?? "no stop"})");
    }
}
