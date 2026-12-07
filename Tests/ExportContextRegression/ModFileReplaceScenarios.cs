using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Replacing a mod's file with a local one in the mod window: copied once over the mod's own file
/// (meta.json untouched), a game path the mod only uses getting a new file at a free name, the mod's
/// original taken when the sync had pointed the entry elsewhere, and files a set-up here makes left
/// to that set-up.
/// </summary>
internal static class ModFileReplaceScenarios
{
    private const string Model   = "chara/equipment/e0279/model/c0201e0279_dwn.mdl";
    private const string Texture = "chara/equipment/e0279/texture/v01_c0201e0279_dwn_norm.tex";

    public static void Run()
    {
        using var mod = new TestModFolder();
        mod.File("files/dwn.mdl", "OLD"u8.ToArray());
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = "3b7e5c21-9a4d-4f80-b6e2-7c1d0f9a8e31",
            ["Name"]        = "Leg Mod",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { [Model] = "files/dwn.mdl" } },
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        var none = new WriteLedger();
        static bool Free(string _) => false;

        var own = ModFileReplace.Target(meta, none, null, OptionRef.Default, Model, Free);
        Require(own is { Adds: false, RelPath: "files/dwn.mdl" }, "a file the mod has is replaced where it is");

        var source = System.IO.Path.Combine(mod.Path, "mine.mdl");
        System.IO.File.WriteAllBytes(source, "NEW"u8.ToArray());
        var metaBefore = mod.ReadMeta();
        var content = ModFileReplace.Make(source, Model, null, default);
        ModFileReplace.Write(mod.Path, own!, content, null);
        Require(System.IO.File.ReadAllText(System.IO.Path.Combine(mod.Path, "files", "dwn.mdl")) == "NEW" && mod.ReadMeta() == metaBefore,
            "the local file goes over the mod's own, and meta.json stays as it was");

        var added = ModFileReplace.Target(meta, none, null, OptionRef.Default, Texture, Free);
        Require(added is { Adds: true } && added.RelPath.Replace('\\', '/') == Texture, "a game path the mod only uses gets a new file at its game path");
        var taken = ModFileReplace.Target(meta, none, null, OptionRef.Default, Texture, rel => rel.Replace('\\', '/') == Texture);
        Require(taken is { Adds: true } && taken.RelPath != added!.RelPath, "a taken name gets a free one beside it");

        const string Mask  = "chara/equipment/e0279/texture/v01_c0201e0279_dwn_mask.tex";
        const string Index = "chara/equipment/e0279/texture/v01_c0201e0279_dwn_id.tex";
        var sharing = PenumbraModMeta.Load(mod.Path);
        sharing.SetFile(OptionRef.Default, Mask, "files/white.tex");
        sharing.SetFile(OptionRef.Default, Index, "files/white.tex");
        var index = ModFileReplace.Target(sharing, none, null, OptionRef.Default, Index, rel => rel.Replace('\\', '/') is "files/white.tex" or Mask);
        Require(index is { Adds: true } && index.RelPath.Replace('\\', '/') == Index,
            "a file another entry shares (a white mask and index) is left to it: the replaced entry gets a new file");

        var repointed = new WriteLedger();
        repointed.Files.Add(new LedgerFile { GamePath = Model, RelPath = "instant_edit/dwn.mdl", OriginalRelPath = "files/dwn.mdl" });
        Require(ModFileReplace.Target(meta, repointed, null, OptionRef.Default, Model, Free) is { Adds: false, RelPath: "files/dwn.mdl" },
            "an entry the sync pointed elsewhere: the mod's original file is replaced");

        var addedHere = new WriteLedger();
        addedHere.Files.Add(new LedgerFile { GamePath = Texture, RelPath = Texture });
        Require(ModFileReplace.Target(meta, addedHere, null, OptionRef.Default, Texture, Free) == null
                && ModFileReplace.Target(meta, none, new ResourceReplacement { GamePath = Model, IsNew = true }, OptionRef.Default, Model, Free) == null
                && ModFileReplace.Target(meta, none, new ResourceReplacement { GamePath = Model, Authored = new MaterialSetup() }, OptionRef.Default, Model, Free) == null,
            "a file a set-up here adds or makes stays with that set-up");

        Require(ResourceKinds.NeedsRedraw("chara/human/c0201/obj/hair/h0178/model/c0201h0178_hir.mdl")
                && ResourceKinds.NeedsRedraw("chara/human/c0201/obj/face/f0001/model/c0201f0001_fac.mdl")
                && ResourceKinds.NeedsRedraw(@"chara\human\c1401\obj\tail\t0001\model\c1401t0001_til.mdl")
                && ResourceKinds.NeedsRedraw("chara/human/c0201/obj/body/b0001/model/c0201b0001_top.mdl")
                && ResourceKinds.NeedsRedraw("chara/monster/m0001/obj/body/b0001/model/m0001b0001.mdl")
                && ResourceKinds.NeedsRedraw("chara/demihuman/d1001/obj/equipment/e0001/model/d1001e0001_met.mdl")
                && !ResourceKinds.NeedsRedraw(Model) && !ResourceKinds.NeedsRedraw(null),
            "a replaced face, hair, tail, body, mount or minion file redraws the character; gear shows without");
        Require(ResourceKinds.NeedsRedraw("Chara/Human/C0201/Obj/Hair/H0178/Model/c0201h0178_hir.mdl"),
            "the redraw check ignores the path's case");

        SharedTexturesAreRefused();
        AnInPlaceCopyKeepsItsBackupAtOnce(mod.Path);
        ACancelledCopyWritesNothing(mod.Path);
        ClosedMeanwhile();
        AClearedSetUpRedraws();
    }

    /// <summary>A texture many materials share is refused when the game's own file shows there, or always when it is a blank one.</summary>
    private static void SharedTexturesAreRefused()
    {
        Require(ModFileReplace.Block("chara/common/texture/dummy.tex", vanilla: true).Length > 0,
            "a game texture in a shared folder is refused");
        Require(ModFileReplace.Block("chara/common/texture/dummy.tex", vanilla: false).Length == 0,
            "the mod's own file in a shared folder is replaced");
        Require(ModFileReplace.Block("chara/common/texture/white.tex", vanilla: false).Length > 0,
            "a blank texture is refused even as the mod's own");
        Require(ModFileReplace.Block(Texture, vanilla: true).Length == 0 && ModFileReplace.Block("chara/common/material/skin.mtrl", vanilla: true).Length == 0,
            "a gear texture, or a file that is no texture, is replaced");
    }

    /// <summary>
    /// A file written in place records its backup as soon as it is written, so an unload before the window
    /// finishes the copy still leaves the undo; an added file's backup (meta.json with it) waits for its entry.
    /// </summary>
    private static void AnInPlaceCopyKeepsItsBackupAtOnce(string modFolder)
    {
        var work = Path.Combine(Path.GetTempPath(), "InstantEditReplaceBackups", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModBackupStore(Path.Combine(work, "config"));
            var cache = Path.Combine(work, "cache");
            var inPlace = store.Begin(modFolder, Guid.Empty, "Replaced dwn.mdl", cache);
            ModFileReplace.Write(modFolder, new ReplaceTarget("files/dwn.mdl", Adds: false), "AGAIN"u8.ToArray(), inPlace);
            Require(store.For(modFolder).Count == 1 && store.For(modFolder)[0].Files.Single().ShaAfter != null,
                "a file written in place is in the backups at once");

            var adding = store.Begin(modFolder, Guid.Empty, "Replaced norm.tex", cache);
            var added = ModFileReplace.Write(modFolder, new ReplaceTarget("files/added.mdl", Adds: true), "ADDED"u8.ToArray(), adding);
            Require(File.Exists(added) && store.For(modFolder).Count == 1, "an added file's backup waits for its entry in meta.json");
            adding.Commit();
            Require(store.For(modFolder).Count == 2 && store.For(modFolder).Any(e => e.Files.Any(f => f.RelPath == PenumbraModMeta.FileName)),
                "and then keeps meta.json with it");
            File.Delete(added);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>357acfad: a copy the mod window let go of (the plugin unloading) writes nothing into the mod, in place or added, and records no backup.</summary>
    private static void ACancelledCopyWritesNothing(string modFolder)
    {
        var work = Path.Combine(Path.GetTempPath(), "InstantEditReplaceCancel", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModBackupStore(Path.Combine(work, "config"));
            var cache = Path.Combine(work, "cache");
            var existing = Path.Combine(modFolder, "files", "dwn.mdl");
            var before = File.ReadAllBytes(existing);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            bool Refused(ReplaceTarget target)
            {
                var backup = store.Begin(modFolder, Guid.Empty, "Replaced", cache);
                try { ModFileReplace.Write(modFolder, target, "LATE"u8.ToArray(), backup, cancelled.Token); }
                catch (OperationCanceledException) { return true; }
                return false;
            }
            Require(Refused(new ReplaceTarget("files/dwn.mdl", Adds: false)) && File.ReadAllBytes(existing).SequenceEqual(before)
                    && !File.Exists(existing + PenumbraModMeta.TempSuffix),
                "a cancelled copy in place leaves the mod's file as it was");
            var added = Path.Combine(modFolder, "files", "late.mdl");
            Require(Refused(new ReplaceTarget("files/late.mdl", Adds: true)) && !File.Exists(added) && !File.Exists(added + PenumbraModMeta.TempSuffix),
                "a cancelled added file is never written");
            Require(store.For(modFolder).Count == 0, "and neither records a backup");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A copy finished after its window closed: Penumbra reads the mod again for a file written in place, not for an added one (deleted again).</summary>
    private static void ClosedMeanwhile()
    {
        Require(ModFileReplace.ReloadsMod(applied: true, open: true, adds: true) && ModFileReplace.ReloadsMod(applied: true, open: true, adds: false),
            "a copy finished here reloads the mod");
        Require(ModFileReplace.ReloadsMod(applied: false, open: false, adds: false),
            "a file written in place after the window closed still reloads the mod");
        Require(!ModFileReplace.ReloadsMod(applied: false, open: false, adds: true) && !ModFileReplace.ReloadsMod(applied: false, open: true, adds: true)
                && !ModFileReplace.ReloadsMod(applied: false, open: true, adds: false),
            "an added file deleted again, or one meta.json couldn't take, changes nothing to reload");
    }

    /// <summary>A set-up cleared here is taken back out of meta.json with no entry of its own in the report; a face or hair one still redraws.</summary>
    private static void AClearedSetUpRedraws()
    {
        const string Face = "chara/human/c0201/obj/face/f0001/material/v0001/mt_c0201f0001_fac_a.mtrl";
        using var mod = new TestModFolder();
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = "c5d1f9e2-47a3-4b8e-9f06-2e8a7b3d41c9",
            ["Name"]        = "Face Mod",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { [Face] = "instant_edit/fac_a.mtrl", [Model] = "instant_edit/dwn.mdl" } },
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        var previous = new WriteLedger();
        previous.Files.Add(new LedgerFile { GamePath = Face, RelPath = "instant_edit/fac_a.mtrl", OriginalRelPath = "files/fac_a.mtrl" });
        var merge = ModMetaMerger.Apply(meta, new WriteOutput(), previous);
        Require(merge.Retracted == 1 && merge.RetractedPaths.SequenceEqual([Face]) && meta.TryGetFile(OptionRef.Default, Face, out var back) && PathNormalizer.SameRel(back, "files/fac_a.mtrl"),
            "a cleared set-up's entry goes back to the mod's own file, and its path is named");

        WriteReport Report(params string[] retracted)
        {
            var report = new WriteReport { ModName = "Face Mod", ModPath = mod.Path, FolderName = "Face Mod" };
            report.RetractedPaths.AddRange(retracted);
            return report;
        }
        Require(Report(Face).NeedsRedraw && !Report(Model).NeedsRedraw && !Report().NeedsRedraw,
            "a face entry removed redraws the character; a gear one doesn't");
        var written = Report();
        written.Add(WriteOutcome.Ok, "Face", Face);
        var failed = Report();
        failed.Add(WriteOutcome.Failed, "Face", Face);
        Require(written.NeedsRedraw && !failed.NeedsRedraw, "a face file written redraws; one that failed doesn't");
    }
}
