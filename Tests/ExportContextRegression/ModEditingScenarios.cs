using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Mod Browser's Edit mode: deleting a removed option's files keeps what the ledger still needs,
/// removed options' ledger entries go, a meta.json that can't be written changes nothing, typed game
/// paths, no local file kept by the mod editor (files copied in are let go of, older sidecars adopted
/// on open), Combining defaults, option ids with '/', and removing only the file the user confirmed.
/// </summary>
internal static class ModEditingScenarios
{
    private const string Tex = "chara/equipment/e0001/texture/v01_c0201e0001_top_d.tex";
    private const string GroupId = "5b1e7d0a-6a43-4c6e-9f39-0c7f4f9e0a01";
    private const string ComboId = "5b1e7d0a-6a43-4c6e-9f39-0c7f4f9e0a02";
    private const string RedId   = "5b1e7d0a-6a43-4c6e-9f39-0c7f4f9e0a03";
    private const string BlueId  = "5b1e7d0a-6a43-4c6e-9f39-0c7f4f9e0a04";
    private const string Texture = "chara/equipment/e0001/texture/v01_c0101e0001_top_d.tex";

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ModEditing");
        Directory.CreateDirectory(root);
        RemovingAnOptionKeepsAFileTheLedgerGoesBackTo();        // resui-1
        RemovingOneEntryKeepsAFileTheLedgerGoesBackTo();
        RemovingAnOptionDropsItsLedgerEntries();                // resui-2
        AMetaJsonThatCantBeWrittenChangesNothing();             // models-2, resui-4
        AnEditThatThrowsChangesNothing();
        AnOlderCopyIsNeverSavedOverANewerMetaJson();
        TypedGamePathsRejectDotFoldersAndBadCharacters();       // resui-6
        TheModEditorKeepsNoLocalFiles(testRoot);                // models-5
        CombiningGroupsDefaultToTheFirstContainer(root);        // glue-5
        GroupIdsWithSlashesRoundTrip();                         // resources-8
        RemoveTakesOnlyTheConfirmedFile(root);                  // resui-5
        AFileMovesToAnotherGamePath(root);
        ACopyKeepsTmpFilesTheModUses();
        AnExportIsTheModsFolderZipped(root);
        IntoFollowsTheOptionThatMovedUp();
        RemovingAnItemMovesTheSetUpsAfterItsGroup(root);
    }

    /// <summary>A mod without ids: an item's part toggle group, then a group of colours with everything set up here in it.</summary>
    private static TestModFolder PartTogglesThenColours()
    {
        var mod = new TestModFolder()
            .File("Colours/Red/tex_d.tex", [1])
            .File("Colours/Blue/tex_d.tex", [2])
            .Meta($$"""
            { "FileVersion": 4, "Name": "Parts",
              "Groups": [
                { "Name": "Parts", "Type": "Imc", "Options": [ { "Name": "Part 1", "AttributeMask": 1 } ] },
                { "Name": "Colours", "Type": "Single", "Options": [
                  { "Name": "Red",  "Files": { "{{Tex}}": "Colours\\Red\\tex_d.tex" } },
                  { "Name": "Blue", "Files": { "{{Tex}}": "Colours\\Blue\\tex_d.tex" } }
                ] }
              ] }
            """);
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { Option = "#1/#1", GamePath = Tex, Removes = true });
        sidecar.Manipulations.Add(new ManipulationEdit { Option = "#1/#0", Identity = "made-up", Json = "{}" });
        sidecar.AddedItems.Add(new AddedItem { Key = 9, Name = "Hat", Option = "#1/#1" });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = "#1/#1", GamePath = Tex, RelPath = @"Colours\Blue\tex_d.tex", OriginalRelPath = @"Colours\Red\tex_d.tex" });
        sidecar.Ledger.Manipulations.Add(new LedgerManipulation { Option = "#1/#0", Identity = "made-up", Written = "{}" });
        StudioProjectStore.Save(mod.Path, sidecar);
        return mod;
    }

    private static (ModBackupStore Store, string Cache) RemovalBackups(string root)
    {
        var config = Path.Combine(root, "RemovalConfig", Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(root, "RemovalCache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        return (new ModBackupStore(config), cache);
    }

    /// <summary>The part toggle group has no files of its own, but the group after it moves up, and what is set up there goes with it.</summary>
    private static void RemovingAnItemMovesTheSetUpsAfterItsGroup(string root)
    {
        using var mod = PartTogglesThenColours();
        var (store, cache) = RemovalBackups(root);
        var project = ModProject.Load(mod.Path);
        var result = ItemRemoval.Apply(project, store, cache, "Top", [], [], ["#0"], null);
        var sidecar = project.Sidecar;
        Require(result.Groups == 1 && result.Moved.Count == 2 && project.Meta.FindGroupView("#0")?.Name == "Colours", "removing the item takes its part toggle group out");
        Require(sidecar.Replacements.Single().Option == "#0/#1" && sidecar.AddedItems.Single().Option == "#0/#1" && sidecar.Manipulations.Single().Option == "#0/#0",
            $"what is set up in the group after it follows it up ({sidecar.Replacements.Single().Option}, {sidecar.AddedItems.Single().Option}, {sidecar.Manipulations.Single().Option})");
        var written = StudioProjectStore.LoadLedger(mod.Path);
        Require(written?.Files.Single().Option == "#0/#1" && written.Manipulations.Single().Option == "#0/#0",
            $"and so does what was written there, on disk at once ({written?.Files.Single().Option}, {written?.Manipulations.Single().Option})");
    }

    private static void IntoFollowsTheOptionThatMovedUp()
    {
        const string Meta = """
            { "FileVersion": 3, "Name": "Shift",
              "Groups": [
                { "Name": "A", "Type": "Single", "Options": [ { "Name": "A1" } ] },
                { "Name": "B", "Type": "Single", "Options": [ { "Name": "B1" }, { "Name": "B2" } ] },
                { "Name": "C", "Type": "Single", "Options": [ { "Name": "C1" } ] }
              ] }
            """;
        var b2 = new OptionRef("#1", "#1");
        using (var mod = new TestModFolder().Meta(Meta))
        {
            var project = ModProject.Load(mod.Path);
            var moved = new Dictionary<OptionRef, OptionRef>();
            project.EditStructure(meta => meta.RemoveGroup("#0", out moved));
            var into = ModSession.AfterRemoval(b2, [new OptionRef("#0", "#0")], moved);
            Require(into == new OptionRef("#0", "#1") && project.Meta.OptionLabel(into).Contains("B2"),
                "after removing an earlier group, Into still names its option at the new position");
        }
        using (var mod = new TestModFolder().Meta(Meta))
        {
            var project = ModProject.Load(mod.Path);
            var b1 = new OptionRef("#1", "#0");
            var moved = new Dictionary<OptionRef, OptionRef>();
            project.EditStructure(meta => meta.RemoveOption(b1, out moved));
            Require(ModSession.AfterRemoval(b2, [b1], moved) == b1 && ModSession.AfterRemoval(b1, [b1], moved).IsDefault
                    && ModSession.AfterRemoval(new OptionRef("#2", "#0"), [b1], moved) == new OptionRef("#2", "#0"),
                "after removing an option, Into follows the one that moved up, goes to the default files when its own went, else stays");
        }
    }

    private static void ACopyKeepsTmpFilesTheModUses()
    {
        using var mod = new TestModFolder()
            .File("files/real.tmp", [1])
            .File("files/junk.tmp", [2])
            .File("files/half.tex.instant-edit-tmp", [3])
            .Meta($$"""{ "FileVersion": 3, "Name": "Temps", "DefaultData": { "Files": { "{{Tex}}": "files\\real.tmp" } } }""");
        var target = mod.Path + " (copy)";
        try
        {
            ModEditor.CopyMod(mod.Path, target);
            Require(File.Exists(Path.Combine(target, "files", "real.tmp")) && !File.Exists(Path.Combine(target, "files", "junk.tmp"))
                    && !File.Exists(Path.Combine(target, "files", "half.tex.instant-edit-tmp")),
                "a copy keeps a .tmp file the mod's meta.json points at and leaves out half-written ones");

            Directory.Delete(target, recursive: true);
            bool cancelled = false;
            try { ModEditor.CopyMod(mod.Path, target, new CancellationToken(canceled: true)); }
            catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled && !Directory.Exists(target) && mod.Exists("files/real.tmp"), "a cancelled copy leaves no folder behind");
        }
        finally
        {
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
        }
    }

    /// <summary>A mod exported as a .pmp: its folder zipped without leftovers, over an earlier package only once the new one is whole.</summary>
    private static void AnExportIsTheModsFolderZipped(string root)
    {
        using var mod = new TestModFolder()
            .File("files/real.tmp", [1])
            .File("files/kept.bak", [2])
            .File("files/junk.tmp", [3])
            .File("files/old.bak", [4])
            .File("files/half.tex.instant-edit-tmp", [5])
            .File("meta.json" + PenumbraModMeta.BackupSuffix, [6])
            .File("group_unused.json", [7])
            .Meta($$"""{ "FileVersion": 3, "Name": "Ring Mod", "DefaultData": { "Files": { "{{Tex}}": "files\\real.tmp", "{{Texture}}": "files\\kept.bak" } } }""");
        var folder = Path.Combine(root, "Export");
        Directory.CreateDirectory(folder);
        var pmp = Path.Combine(folder, "Ring Mod.pmp");
        File.WriteAllText(pmp, "the earlier one");

        using (var held = new FileStream(Path.Combine(mod.Path, "files", "real.tmp"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            bool failed = false;
            try { PackExport.Write(mod.Path, pmp); }
            catch (IOException) { failed = true; }
            Require(failed && File.ReadAllText(pmp) == "the earlier one" && Directory.GetFiles(folder).Length == 1,
                "an export that fails leaves the package that was there, and nothing beside it");
        }

        bool cancelled = false;
        try { PackExport.Write(mod.Path, pmp, new CancellationToken(canceled: true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled && File.ReadAllText(pmp) == "the earlier one" && Directory.GetFiles(folder).Length == 1, "so does one that is cancelled");

        var (files, bytes) = PackExport.Write(mod.Path, pmp);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(pmp))
            Require(files == 4 && bytes == new FileInfo(pmp).Length
                    && zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).SequenceEqual(["files/kept.bak", "files/real.tmp", "group_unused.json", "meta.json"]),
                $"an export holds the mod's files with meta.json at the root, without leftovers the mod doesn't use ({string.Join(", ", zip.Entries.Select(e => e.FullName))})");

        Require(PackExport.Problem(mod.Path, Path.Combine(mod.Path, "Ring Mod.pmp")) != null && PackExport.Problem(folder, pmp) != null
                && PackExport.Problem(mod.Path, "Ring Mod.pmp") != null && PackExport.Problem(mod.Path, pmp) == null,
            "a package isn't saved inside the mod, from a folder that is no mod, or to half a path");
        Require(PackExport.FileName("Ring: Gold/Silver.", "ring") == "Ring_ Gold_Silver" && PackExport.FileName("  ", "ring") == "ring",
            "the suggested file name is the mod's, without what a file name can't have");
    }

    /// <summary>Red was repointed here at its own copy (its original is textures\shared_d.tex); Blue still uses that original.</summary>
    private static TestModFolder SharedOriginalMod()
    {
        var mod = new TestModFolder()
            .File("textures/shared_d.tex", [1])
            .File("Looks/Red/tex_d.tex", [2])
            .Meta($$"""
            {
              "FileVersion": 3,
              "Name": "Looks",
              "Groups": [
                { "Name": "Looks", "Type": "Single", "Options": [
                  { "Name": "Red",  "Files": { "{{Tex}}": "Looks\\Red\\tex_d.tex" } },
                  { "Name": "Blue", "Files": { "{{Tex}}": "textures\\shared_d.tex" } }
                ] }
              ]
            }
            """);
        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = "#0/#0", GamePath = Tex, RelPath = @"Looks\Red\tex_d.tex", OriginalRelPath = @"textures\shared_d.tex" });
        StudioProjectStore.Save(mod.Path, sidecar);
        return mod;
    }

    private static void RemovingAnOptionKeepsAFileTheLedgerGoesBackTo()
    {
        using var mod = SharedOriginalMod();
        var project = ModProject.Load(mod.Path);
        var blue = new OptionRef("#0", "#1");
        var files = new List<string>();
        var moved = new Dictionary<OptionRef, OptionRef>();
        project.EditStructure(meta =>
        {
            files = meta.FilesOf(blue).Select(f => f.RelPath).ToList();
            meta.RemoveOption(blue, out moved);
        });
        var result = project.ForgetOptions(new[] { blue }, moved, files);
        Require(mod.Exists("textures/shared_d.tex") && result.Deleted == 0,
            "removing an option with its files keeps a file the ledger points an entry back at (resui-1)");
    }

    private static void RemovingOneEntryKeepsAFileTheLedgerGoesBackTo()
    {
        using var mod = SharedOriginalMod();
        var project = ModProject.Load(mod.Path);
        var blue = new OptionRef("#0", "#1");
        Require(project.RelKeysInUse(blue, Tex).Contains(PathNormalizer.RelKey(@"textures\shared_d.tex")),
            "the remove dialog counts a file the ledger goes back to as used by something else");

        project.EditStructure(meta => meta.RemoveFile(blue, Tex));
        Require(project.DeleteUnused(new[] { @"textures\shared_d.tex" }) == 0 && mod.Exists("textures/shared_d.tex"),
            "taking out one entry with its file keeps a file the ledger goes back to");

        mod.File("unused/loose.tex", [3]);
        Require(project.DeleteUnused(new[] { @"unused\loose.tex" }) == 1 && !mod.Exists("unused/loose.tex"),
            "a file nothing needs is still deleted");
    }

    private static void RemovingAnOptionDropsItsLedgerEntries()
    {
        using var mod = new TestModFolder()
            .File("textures/g_orig.tex", [1])
            .File("textures/h_orig.tex", [2])
            .File("Looks/G/tex_d.tex", [3])
            .File("Looks/H/tex_d.tex", [4])
            .Meta($$"""
            {
              "FileVersion": 3,
              "Name": "Looks",
              "Groups": [
                { "Name": "Looks", "Type": "Single", "Options": [
                  { "Name": "A" },
                  { "Name": "G", "Files": { "{{Tex}}": "Looks\\G\\tex_d.tex" } },
                  { "Name": "H", "Files": { "{{Tex}}": "Looks\\H\\tex_d.tex" } }
                ] }
              ]
            }
            """);
        var sidecar = new StudioProject();
        // H's replacement came first, G's later: G's entry follows H's in the ledger.
        sidecar.Ledger.Files.Add(new LedgerFile { Option = "#0/#2", GamePath = Tex, RelPath = @"Looks\H\tex_d.tex", OriginalRelPath = @"textures\h_orig.tex" });
        sidecar.Ledger.Files.Add(new LedgerFile { Option = "#0/#1", GamePath = Tex, RelPath = @"Looks\G\tex_d.tex", OriginalRelPath = @"textures\g_orig.tex" });
        StudioProjectStore.Save(mod.Path, sidecar);

        var project = ModProject.Load(mod.Path);
        var g = new OptionRef("#0", "#1");
        var files = new List<string>();
        var moved = new Dictionary<OptionRef, OptionRef>();
        project.EditStructure(meta =>
        {
            files = meta.FilesOf(g).Select(f => f.RelPath).ToList();
            meta.RemoveOption(g, out moved);
        });
        var result = project.ForgetOptions(new[] { g }, moved, files);

        static bool OnlyH(WriteLedger? ledger)
            => ledger != null && ledger.Files.Count == 1 && ledger.Files[0].Option == "#0/#1" && ledger.Files[0].OriginalRelPath == @"textures\h_orig.tex";
        Require(OnlyH(project.Sidecar.Ledger), "the removed option's ledger entry goes, and the moved option keeps its own original (resui-2)");
        Require(OnlyH(StudioProjectStore.LoadLedger(mod.Path)) && result.SaveError == null, "and the ledger on disk says so at once");
        Require(!mod.Exists("Looks/G/tex_d.tex") && mod.Exists("Looks/H/tex_d.tex") && mod.Exists("textures/h_orig.tex"),
            "the removed option's written file is deleted, the moved option's files stay");
    }

    private static void AMetaJsonThatCantBeWrittenChangesNothing()
    {
        using var mod = SharedOriginalMod();
        var project = ModProject.Load(mod.Path);
        var red = new OptionRef("#0", "#0");
        var metaPath = Path.Combine(mod.Path, PenumbraModMeta.FileName);
        var before = mod.ReadMeta();
        int revision = project.Revision;

        Exception? error = null;
        using (new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read))   // held the way Penumbra or a scanner holds it
        {
            try
            {
                project.EditStructure(meta => meta.RenameOption(red, "Crimson"));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }
        Require(error is IOException or UnauthorizedAccessException, "a meta.json that can't be written is reported to the caller (models-2)");
        Require(project.Meta.OptionName(red) == "Red" && project.Revision == revision, "the open mod keeps meta.json as it was, not the unsaved edit");
        Require(mod.ReadMeta() == before && !File.Exists(metaPath + PenumbraModMeta.TempSuffix), "and no half-written copy is left in the mod folder");

        project.EditStructure(meta => meta.RenameOption(red, "Crimson"));
        Require(project.Meta.OptionName(red) == "Crimson" && PenumbraModMeta.Load(mod.Path).OptionName(red) == "Crimson",
            "once it can be written, the same edit goes through");
    }

    private static void AnOlderCopyIsNeverSavedOverANewerMetaJson()
    {
        var red = new OptionRef("#0", "#0");
        static bool Refused(Action write)
        {
            try { write(); return false; }
            catch (IOException) { return true; }
        }

        // Changed outside into something that can't be read: the open copy is older than the file.
        using (var mod = SharedOriginalMod())
        {
            var project = ModProject.Load(mod.Path);
            var metaPath = Path.Combine(mod.Path, PenumbraModMeta.FileName);
            File.WriteAllText(metaPath, mod.ReadMeta().TrimEnd().TrimEnd('}'));
            var newer = mod.ReadMeta();
            Require(Refused(() => project.EditStructure(meta => meta.RenameOption(red, "Crimson"))) && mod.ReadMeta() == newer
                    && project.Meta.OptionName(red) == "Red",
                "a structural edit is refused while the changed meta.json can't be read, and the file stays");
            project.EditMeta(meta => meta.SetTopLevel("Description", "typed here"), "Description");
            Require(Refused(project.Flush) && mod.ReadMeta() == newer && project.MetaDirty,
                "a field edit isn't written over it either, and stays pending");

            File.WriteAllText(metaPath, newer + "}");
            project.Flush();
            Require((string?)PenumbraModMeta.Load(mod.Path).GetTopLevel("Description") == "typed here" && !project.MetaDirty,
                "once the file can be read again, the pending edit goes onto it");
        }

        // Deleted with its folder while open: nothing brings a stub of the mod back.
        using (var mod = SharedOriginalMod())
        {
            var project = ModProject.Load(mod.Path);
            Directory.Delete(mod.Path, recursive: true);
            project.EditMeta(meta => meta.SetTopLevel("Description", "typed here"), "Description");
            Require(Refused(() => project.EditStructure(meta => meta.RenameOption(red, "Crimson"))) && Refused(project.Flush)
                    && !File.Exists(Path.Combine(mod.Path, PenumbraModMeta.FileName)) && project.Meta.OptionName(red) == "Red",
                "a mod whose meta.json is gone isn't written again from the open copy");
            project.MarkSidecarDirty();
            Require(Refused(project.Flush) && !Directory.Exists(mod.Path) && project.SidecarDirty,
                "nor do its set-ups make the folder again");
        }

        // A folder opened before it has a meta.json still gets its first write.
        using (var mod = new TestModFolder())
        {
            var project = ModProject.Load(mod.Path);
            project.EditStructure(meta => meta.SetTopLevel("Name", "Made Here"));
            Require((string?)PenumbraModMeta.Load(mod.Path).GetTopLevel("Name") == "Made Here", "a mod without a meta.json yet still gets its first write");
        }
    }

    private static void AnEditThatThrowsChangesNothing()
    {
        using var mod = SharedOriginalMod();
        var project = ModProject.Load(mod.Path);
        var red = new OptionRef("#0", "#0");
        try
        {
            project.EditStructure(meta =>
            {
                meta.RenameOption(red, "Crimson");
                throw new InvalidOperationException("stale");
            });
        }
        catch (InvalidOperationException) { }
        Require(project.Meta.OptionName(red) == "Red", "an edit that fails halfway leaves the open mod's meta.json as it was");
    }

    private static void TypedGamePathsRejectDotFoldersAndBadCharacters()
    {
        Require(PathNormalizer.HasStorableSegments(Tex), "an ordinary game path can be stored");
        Require(!PathNormalizer.HasStorableSegments("chara/equipment/../texture/x.tex")
             && !PathNormalizer.HasStorableSegments("chara/./texture/x.tex")
             && !PathNormalizer.HasStorableSegments("../x.tex"),
            "a game path with \".\" or \"..\" folders is refused (resui-6)");
        Require(!PathNormalizer.HasStorableSegments("chara/texture/a<b.tex")
             && !PathNormalizer.HasStorableSegments("chara/te|xture/x.tex")
             && !PathNormalizer.HasStorableSegments("chara/texture/what?.tex"),
            "a game path with characters Windows can't store is refused");
    }

    private const string RedSource = @"C:\Users\SomeoneElse\Desktop\My mods\red_d.png";

    private const string NormSource = @"C:\Users\SomeoneElse\Desktop\My mods\norm.png";

    private const string Mtrl = "chara/equipment/e0001/material/v0001/mt_c0201e0001_top_a.mtrl";

    private const string OwnNormal = "chara/equipment/e0001/texture/v01_c0201e0001_top_n.tex";

    /// <summary>Made up: the id an older version gave a sidecar for its file of local paths.</summary>
    private static readonly Guid OldId = Guid.Parse("3f6a0c2e-91b4-4d57-8e1a-5c7d2b9e4f10");

    private static void TheModEditorKeepsNoLocalFiles(string testRoot)
    {
        var root = Path.Combine(testRoot, "OldLocalSources", Guid.NewGuid().ToString("N"));
        var previous = OldLocalSources.Root;
        OldLocalSources.Root = root;
        try
        {
            APickWaitingForItsWriteIsSavedByName();
            WhatAWriteCopiedInIsLetGoOf();
            AnOldSidecarWithPathsIsAdoptedOnOpen();
            AnOldSidecarWithKeptPathsIsAdoptedOnOpen(root);
        }
        finally
        {
            OldLocalSources.Root = previous;
        }
    }

    /// <summary>Tex is a file the mod has (files\own_d.tex), with the mod's own normal beside it.</summary>
    private static TestModFolder PlainMod() => new TestModFolder()
        .File("files/own_d.tex", [1])
        .File("files/own_n.tex", [2])
        .Meta($$"""{ "FileVersion": 3, "Name": "Plain", "DefaultData": { "Files": { "{{Tex}}": "files\\own_d.tex", "{{OwnNormal}}": "files\\own_n.tex" } } }""");

    private static string SidecarText(TestModFolder mod) => File.ReadAllText(StudioProjectStore.PathIn(mod.Path));

    /// <summary>Writes a sidecar the way an older version did: whatever paths it holds, as they are.</summary>
    private static void WriteOldSidecar(TestModFolder mod, StudioProject old)
        => File.WriteAllText(StudioProjectStore.PathIn(mod.Path), Newtonsoft.Json.JsonConvert.SerializeObject(old, new Newtonsoft.Json.JsonSerializerSettings { NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore }));

    /// <summary>Whether any file a replacement of the sidecar is made from is outside the mod.</summary>
    private static bool LinksOutside(ModProject project)
        => project.Sidecar.Replacements.Any(r => SourceLinks.LinksOutside(r, project.FolderPath));

    private static void APickWaitingForItsWriteIsSavedByName()
    {
        using var mod = PlainMod();
        var project = ModProject.Load(mod.Path);
        var own = Path.Combine(mod.Path, "files", "own_n.tex");
        project.Sidecar.Replacements.Add(new ResourceReplacement { GamePath = Tex, SourcePath = RedSource });
        project.Sidecar.Replacements.Add(new ResourceReplacement { GamePath = OwnNormal, SourcePath = own, Compression = TextureCompression.Bc5 });
        project.MarkSidecarDirty();
        project.Flush();

        var text = SidecarText(mod);
        Require(!text.Contains("SomeoneElse") && !text.Contains(Path.GetFileName(mod.Path)) && text.Contains("red_d.png") && text.Contains(@"files\\own_n.tex"),
            "the sidecar holds no path of this PC: a pick waiting for its write by name, the mod's own file relative to the mod (models-5)");
        Require(project.Sidecar.Replacements[0].SourcePath == RedSource && project.Sidecar.Replacements[1].SourcePath == own,
            "the open mod still has the full paths, for the write");
        Require(SourceLinks.LinksOutside(project.Sidecar.Replacements[0], mod.Path) && !SourceLinks.LinksOutside(project.Sidecar.Replacements[1], mod.Path),
            "a file of the user's own is outside the mod, the mod's own file is not");
        Require(!SourceLinks.IsInMod(Path.Combine(mod.Path + " (copy)", "files", "own_n.tex"), mod.Path),
            "a file in a folder beside the mod whose name starts the same is outside it");

        // A material made here whose only file of the user's own is a map its mask is made from.
        var material = new MaterialSetup();
        material.Textures.Add(new TextureSlot { Type = TextureType.Mask, Postfix = "m", UseMadeMask = true, MetallicSourcePath = NormSource.Replace("norm", "metal") });
        var masked = new ResourceReplacement { GamePath = Mtrl, Authored = material, IsNew = true };
        project.Sidecar.Replacements.Add(masked);
        project.MarkSidecarDirty();
        project.Flush();
        Require(SourceLinks.LinksOutside(masked, mod.Path) && !SidecarText(mod).Contains("SomeoneElse") && SidecarText(mod).Contains("metal.png"),
            "a mask made from a map of the user's own links outside the mod, and the sidecar names the map without its folder");

        // A write that finished after its window closed: what the sidecar on disk still has as written is
        // let go of; a pick taken back before the window closed keeps its line, to be taken back out.
        var written = project.Sidecar.Replacements.Select(r => r.Clone()).ToList();
        project.Sidecar.Replacements.RemoveAt(0);
        project.Sidecar.Ledger.Files.Add(new LedgerFile { GamePath = Tex, RelPath = @"instant_edit\red_d.tex", Sha256 = "AB" });
        project.Sidecar.Ledger.Files.Add(new LedgerFile { GamePath = Mtrl, RelPath = @"instant_edit\mt.mtrl", Sha256 = "AB" });
        project.MarkLedgerDirty();
        project.Flush();
        SourceLinks.AdoptOnDisk(mod.Path, written);
        var onDisk = StudioProjectStore.Load(mod.Path);
        Require(onDisk != null && onDisk.Ledger.Files.Select(f => f.GamePath).SequenceEqual([Tex])
                && onDisk.Replacements.All(r => !SourceLinks.LinksOutside(r, mod.Path)) && onDisk.Replacements.Count == 1,
            $"after a closed window's write, the material still set up is let go of with its line; the pick taken back keeps its line ({string.Join(", ", onDisk?.Ledger.Files.Select(f => f.GamePath) ?? [])} | {string.Join(", ", onDisk?.Replacements.Select(r => r.GamePath + ":" + SourceLinks.LinksOutside(r, mod.Path)) ?? [])})");

        // A bare file name in the sidecar is never taken for a file of the mod, even when the mod has one of that name.
        mod.File("metal.png", [4]);
        var bare = new StudioProject();
        bare.Replacements.Add(new ResourceReplacement { GamePath = Tex, SourcePath = "metal.png" });
        WriteOldSidecar(mod, bare);
        Require(SourceLinks.LinksOutside(StudioProjectStore.Load(mod.Path)!.Replacements[0], mod.Path),
            "a bare file name stays a file outside the mod, though the mod folder has one of that name");
    }

    private static void WhatAWriteCopiedInIsLetGoOf()
    {
        using var mod = PlainMod();
        var sidecar = new StudioProject();
        var material = new MaterialSetup();
        material.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = NormSource });
        material.Textures.Add(new TextureSlot { Type = TextureType.Mask, SharedGamePath = OwnNormal });
        var picked = new ResourceReplacement { GamePath = Tex, SourcePath = RedSource };
        var made   = new ResourceReplacement { GamePath = Mtrl, Authored = material, IsNew = true };
        var own    = new ResourceReplacement { GamePath = OwnNormal, SourcePath = Path.Combine(mod.Path, "files", "own_n.tex"), Compression = TextureCompression.Bc5 };
        var gone   = new ResourceReplacement { GamePath = "chara/equipment/e0001/model/c0201e0001_top.mdl", Removes = true };
        sidecar.Replacements.AddRange([picked, made, own, gone]);
        var normal = ResourceNaming.SlotTexturePath(Mtrl, material.Textures[0]);
        foreach (var path in new[] { Tex, Mtrl, normal, OwnNormal })
            sidecar.Ledger.Files.Add(new LedgerFile { GamePath = path, RelPath = $@"instant_edit\{Path.GetFileName(path)}", Sha256 = "AB" });
        sidecar.Ledger.Files.Add(new LedgerFile { GamePath = gone.GamePath, Removed = true, OriginalRelPath = @"files\top.mdl" });
        var written = sidecar.Replacements.Select(r => r.Clone()).ToList();

        // The pick was made again while the write ran: that one is written (and let go of) next time.
        sidecar.Replacements[0] = new ResourceReplacement { GamePath = Tex, SourcePath = RedSource.Replace("red_d", "blue_d") };
        var keys = SourceLinks.AdoptWritten(sidecar, mod.Path, written);
        Require(sidecar.Replacements.Count == 3 && sidecar.Replacements[0].SourcePath.Contains("blue_d") && !sidecar.Replacements.Contains(made),
            "a written material made from a file of the user's own is let go of; a pick changed during the write stays, for the next one");
        Require(keys.ToHashSet().SetEquals([WriteConflict.KeyFor(OptionRef.Default, Mtrl), WriteConflict.KeyFor(OptionRef.Default, normal)])
                && sidecar.Ledger.Files.Select(f => f.GamePath).ToHashSet().SetEquals([Tex, OwnNormal, gone.GamePath]),
            "with the lines of its material and its texture, so no update takes them back out; the changed pick keeps its line");
        Require(sidecar.Replacements.Contains(own) && sidecar.Replacements.Contains(gone),
            "a set-up made from the mod's own file, and a removal, stay as they are");

        var again = SourceLinks.AdoptWritten(sidecar, mod.Path, [sidecar.Replacements[0].Clone()]);
        Require(again.Count == 1 && sidecar.Replacements.All(r => !SourceLinks.LinksOutside(r, mod.Path)) && sidecar.Ledger.Files.All(f => f.GamePath != Tex),
            "once the new pick is written, no replacement links outside the mod");

        var cleared = new StudioProject();
        cleared.Ledger.Files.Add(new LedgerFile { GamePath = Tex, RelPath = @"instant_edit\red_d.tex", Sha256 = "AB" });
        SourceLinks.AdoptWritten(cleared, mod.Path, [picked.Clone()]);
        Require(cleared.Ledger.Files.Count == 1, "a pick taken back during its write keeps its line, so the next update takes it back out");
    }

    private static void AnOldSidecarWithPathsIsAdoptedOnOpen()
    {
        using var mod = PlainMod().File("instant_edit/tex_d.tex", [3]);
        mod.Meta($$"""{ "FileVersion": 3, "Name": "Plain", "DefaultData": { "Files": { "{{Tex}}": "instant_edit\\tex_d.tex" } } }""");
        var old = new StudioProject();
        old.Replacements.Add(new ResourceReplacement { GamePath = Tex, SourcePath = RedSource });
        var material = new MaterialSetup();
        material.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = NormSource });
        old.Replacements.Add(new ResourceReplacement { GamePath = Mtrl, Authored = material, IsNew = true });
        old.Ledger.Files.Add(new LedgerFile { GamePath = Tex, RelPath = @"instant_edit\tex_d.tex", OriginalRelPath = @"files\own_d.tex", Sha256 = "AB" });
        WriteOldSidecar(mod, old);
        Require(SidecarText(mod).Contains("SomeoneElse"), "an older sidecar holds local paths");
        var meta = mod.ReadMeta();

        var project = ModProject.Load(mod.Path);
        Require(project.Sidecar.Replacements.Count == 0 && project.Sidecar.Ledger.Files.Count == 0 && !LinksOutside(project),
            "opened, its written file of the user's own is let go of with its line, and the material never written goes");
        Require(project.NotCopied.SequenceEqual(["norm.png"]), $"the file never copied in is named, to be picked again ({string.Join(", ", project.NotCopied)})");
        Require(mod.ReadMeta() == meta && mod.Exists("instant_edit/tex_d.tex") && mod.Exists("files/own_d.tex"),
            "the mod keeps what was written: meta.json and the files as they were");
        Require(project.Sidecar.AdoptedCopies.SingleOrDefault() is { RelPath: @"instant_edit\tex_d.tex" } && !SidecarText(mod).Contains("SomeoneElse"),
            "the sidecar only keeps the copy in the mod, so the next file put there is written over it");

        // Once nothing points at the copy any more, the sidecar holds nothing and goes: a plain Penumbra mod again.
        mod.Meta("""{ "FileVersion": 3, "Name": "Plain" }""");
        var plain = ModProject.Load(mod.Path);
        Require(plain.Sidecar.IsEmpty && !File.Exists(StudioProjectStore.PathIn(mod.Path)) && !plain.SidecarOnDisk,
            "a copy no option points at is forgotten, and the empty sidecar removed");

        // A file written whose entry meta.json never got (the merge failed): kept, so the next update points it.
        using var unpointed = PlainMod().File("instant_edit/tex_d.tex", [3]);
        var held = new StudioProject();
        held.Replacements.Add(new ResourceReplacement { GamePath = Tex, SourcePath = RedSource });
        held.Ledger.Files.Add(new LedgerFile { GamePath = Tex, RelPath = @"instant_edit\tex_d.tex", Sha256 = "AB", EntryNotPointed = true });
        WriteOldSidecar(unpointed, held);
        var waiting = ModProject.Load(unpointed.Path);
        Require(waiting.Sidecar.Replacements.Count == 1 && waiting.Sidecar.Ledger.Files.Single().EntryNotPointed && waiting.NotCopied.Count == 0,
            "a file copied in that meta.json was never pointed at keeps its set-up and line, for the next update to point it");
    }

    private static void AnOldSidecarWithKeptPathsIsAdoptedOnOpen(string root)
    {
        using var mod = PlainMod();
        var own = Path.Combine(mod.Path, "files", "own_n.tex");
        var old = new StudioProject { LocalId = OldId };
        old.Replacements.Add(new ResourceReplacement { GamePath = Tex, SourcePath = "red_d.png" });
        old.Replacements.Add(new ResourceReplacement { GamePath = OwnNormal, SourcePath = "own_n.tex", Compression = TextureCompression.Bc5 });
        old.Ledger.Files.Add(new LedgerFile { GamePath = Tex, RelPath = @"instant_edit\tex_d.tex", OriginalRelPath = @"files\own_d.tex", Sha256 = "AB" });
        WriteOldSidecar(mod, old);
        Directory.CreateDirectory(root);
        var kept = OldLocalSources.FileFor(root, OldId);
        File.WriteAllText(kept, new JObject
        {
            ["Folder"]  = "Plain",
            ["Sources"] = new JObject { [$"|{Tex}"] = RedSource, [$"|{OwnNormal}"] = own },
        }.ToString());

        var project = ModProject.Load(mod.Path);
        Require(project.Sidecar.Replacements.Count == 1 && project.Sidecar.Replacements[0].GamePath == OwnNormal
                && project.Sidecar.Replacements[0].SourcePath == own && project.Sidecar.Ledger.Files.Count == 0,
            "opened, the written file of the user's own is let go of; the mod's own file the older sidecar kept by name only is told apart and stays");
        Require(project.Sidecar.LocalId == null && !File.Exists(kept), "the file of local paths in the config folder is deleted");

        var text = SidecarText(mod);
        Require(!text.Contains("LocalId") && !text.Contains("red_d") && !text.Contains(Path.GetFileName(mod.Path)) && text.Contains(@"files\\own_n.tex"),
            "the sidecar is written again at once, with the mod's own file relative to the mod");
        var reopened = ModProject.Load(mod.Path);
        Require(reopened.Sidecar.Replacements.Single().SourcePath == own && !LinksOutside(reopened),
            "opening the mod again reads it back as the mod's own file");
    }

    private static void CombiningGroupsDefaultToTheFirstContainer(string root)
    {
        var mod = WriteMod(Path.Combine(root, "combining"));
        var meta = PenumbraModMeta.Load(mod);
        var none = ActiveSettings.Map(meta, new Dictionary<string, List<string>>());
        Require(none.Contains(new OptionRef(ComboId, "c#0")) && !none.Any(o => o.Group == GroupId),
            "a Combining group missing from the settings applies its first container; a Single group with nothing picked applies nothing");
        var empty = ActiveSettings.Map(meta, new Dictionary<string, List<string>> { ["Combo"] = new() });
        Require(empty.Contains(new OptionRef(ComboId, "c#0")), "a Combining group with nothing picked applies its first container");
        var picked = ActiveSettings.Map(meta, new Dictionary<string, List<string>> { ["Combo"] = new() { "B" }, ["Look"] = new() { "Blue" } });
        Require(picked.Contains(new OptionRef(ComboId, "c#2")) && !picked.Contains(new OptionRef(ComboId, "c#0")) && picked.Contains(new OptionRef(GroupId, BlueId)),
            "picked options still map to their container and option");
    }

    private static void GroupIdsWithSlashesRoundTrip()
    {
        var slashed = new OptionRef("Top/Bottom", "Red");
        var parsed = OptionRef.Parse(slashed.Serialize());
        Require(parsed.Group == "Top/Bottom" && parsed.Option == "Red", $"a group id with '/' reads back as written ({slashed.Serialize()})");
        var other = new OptionRef("Top", "Bottom/Red");
        Require(slashed.Serialize() != other.Serialize() && OptionRef.Parse(other.Serialize()) == other,
            "it no longer collides with another group's option");
        var percent = new OptionRef("50%2F", "x");
        Require(OptionRef.Parse(percent.Serialize()).Group == "50%2F", "a '%' in a group id survives too");

        Require(OptionRef.Parse($"{GroupId}/{RedId}") == new OptionRef(GroupId, RedId) && OptionRef.Parse("#2/#0") == new OptionRef("#2", "#0")
                && OptionRef.Parse("#1/c#3") == new OptionRef("#1", "c#3"),
            "refs saved before (GUIDs, positions, containers) read back the same");
        Require(new OptionRef(GroupId, RedId).Serialize() == $"{GroupId}/{RedId}", "and are written the same as before");
    }

    private static void RemoveTakesOnlyTheConfirmedFile(string root)
    {
        var mod = WriteMod(Path.Combine(root, "remove"));
        var meta = PenumbraModMeta.Load(mod);
        var red = new OptionRef(GroupId, RedId);
        Require(meta.TryGetFile(red, Texture, out var current), "the fixture's option has the texture");

        var gone = ModSession.RemoveFileIfStill(meta, red, Texture, @"textures\elsewhere.tex", out bool changed);
        Require(gone == null && changed && meta.TryGetFile(red, Texture, out _),
            "an entry that points at another file than the one confirmed is left in place");

        var removed = ModSession.RemoveFileIfStill(meta, red, Texture, current.Replace('\\', '/'), out changed);
        Require(removed == current && !changed && !meta.TryGetFile(red, Texture, out _), "the confirmed file is taken out");
    }

    private static void AFileMovesToAnotherGamePath(string root)
    {
        var mod = WriteMod(Path.Combine(root, "repath"));
        var meta = PenumbraModMeta.Load(mod);
        var red = new OptionRef(GroupId, RedId);
        Require(meta.TryGetFile(red, Texture, out var current), "the fixture's option has the texture");
        const string Typo = "chara/equipment/e0001/texture/mt_c0101e0001_top_a_mask.tex";
        const string Fixed = "chara/equipment/e0001/texture/mt_c0201e0001_top_a_mask.tex";

        Require(ModSession.MoveFileEntry(meta, red, Texture, Typo, @"textures\elsewhere.tex") != null && meta.TryGetFile(red, Texture, out _)
                && !meta.TryGetFile(red, Typo, out _),
            "an entry that points at another file than the one shown stays where it is");
        Require(ModSession.MoveFileEntry(meta, red, Texture, Typo, current) == null && !meta.TryGetFile(red, Texture, out _)
                && meta.TryGetFile(red, Typo, out var moved) && moved == current,
            "a file's entry moves to the typed game path and keeps its file");
        Require(ModSession.MoveFileEntry(meta, red, Typo, Fixed, current) == null && meta.TryGetFile(red, Fixed, out _) && !meta.TryGetFile(red, Typo, out _),
            "and can be moved again afterwards");

        meta.SetFile(red, Typo, @"textures\other.tex");
        Require(ModSession.MoveFileEntry(meta, red, Fixed, Typo, current) != null && meta.TryGetFile(red, Fixed, out var kept) && kept == current
                && meta.TryGetFile(red, Typo, out var other) && other == @"textures\other.tex",
            "a path the option already has a file at is refused, and neither entry changes");
    }

    /// <summary>A v4 mod: a Single group "Look" (Red, Blue) and a Combining group "Combo" (A, B).</summary>
    private static string WriteMod(string mod)
    {
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JObject
        {
            ["FileVersion"] = 4,
            ["Name"] = "Lows",
            ["DefaultData"] = new JObject { ["Files"] = new JObject() },
            ["Groups"] = new JArray
            {
                new JObject
                {
                    ["Id"] = GroupId, ["Name"] = "Look", ["Type"] = "Single", ["DefaultSettings"] = 0,
                    ["Options"] = new JArray
                    {
                        new JObject { ["Id"] = RedId, ["Name"] = "Red", ["Files"] = new JObject { [Texture] = @"Look\Red\top_d.tex" } },
                        new JObject { ["Id"] = BlueId, ["Name"] = "Blue", ["Files"] = new JObject { [Texture] = @"Look\Blue\top_d.tex" } },
                    },
                },
                new JObject
                {
                    ["Id"] = ComboId, ["Name"] = "Combo", ["Type"] = "Combining", ["DefaultSettings"] = 0,
                    ["Options"] = new JArray { new JObject { ["Name"] = "A" }, new JObject { ["Name"] = "B" } },
                    ["Containers"] = new JArray
                    {
                        new JObject { ["Files"] = new JObject { [Texture] = @"Combo\none.tex" } },
                        new JObject { ["Files"] = new JObject() },
                        new JObject { ["Files"] = new JObject() },
                        new JObject { ["Files"] = new JObject() },
                    },
                },
            },
        }.ToString());
        return mod;
    }
}
