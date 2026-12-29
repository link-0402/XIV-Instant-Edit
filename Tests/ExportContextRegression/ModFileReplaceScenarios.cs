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

        // The same once a set-up here stands in for the shared file: replacing it in place would change the other entry too.
        var overShared = new WriteLedger();
        overShared.Files.Add(new LedgerFile { GamePath = Index, RelPath = "instant_edit/index.tex", OriginalRelPath = "files/white.tex" });
        sharing.SetFile(OptionRef.Default, Index, "instant_edit/index.tex");
        Require(ModFileReplace.Target(sharing, overShared, null, OptionRef.Default, Index, Free) is null,
            "an entry whose set-up stands in for a file another entry shares stays with that set-up");
        overShared.Files.Add(new LedgerFile { GamePath = Mask, RelPath = "instant_edit/mask.tex", OriginalRelPath = "files/white.tex" });
        sharing.SetFile(OptionRef.Default, Mask, "instant_edit/mask.tex");
        Require(ModFileReplace.Target(sharing, overShared, null, OptionRef.Default, Index, Free) is null,
            "so does one whose original another set-up goes back to");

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
                && !ResourceKinds.NeedsRedraw(Texture) && !ResourceKinds.NeedsRedraw("chara/equipment/e0279/material/v0001/mt_c0201e0279_dwn_a.mtrl")
                && !ResourceKinds.NeedsRedraw(null),
            "a replaced face, hair, tail, body, mount or minion file redraws the character; gear textures and materials show without");
        Require(ResourceKinds.NeedsRedraw(Model) && ResourceKinds.NeedsRedraw("chara/equipment/e0279/model/c0201e0279_dwn.MDL"),
            "a gear model redraws the character: the game keeps the one it loaded when the file is rewritten in place");
        Require(ResourceKinds.NeedsRedraw("Chara/Human/C0201/Obj/Hair/H0178/Model/c0201h0178_hir.mdl"),
            "the redraw check ignores the path's case");

        SharedTexturesAreRefused();
        AnInPlaceCopyKeepsItsBackupAtOnce(mod.Path);
        ACancelledCopyWritesNothing(mod.Path);
        ClosedMeanwhile();
        AClearedSetUpRedraws();
        AnOptionGetsItsOwnCopy();
        SeveralOptionsTakeOneFile();
    }

    /// <summary>
    /// Replace on one node of a group's view that stands for a file in several options: one file for all of
    /// them. Written over the file they share when no other entry uses it, else into a new file they all get;
    /// an option with a set-up there, or with a file of its own, is named instead.
    /// </summary>
    private static void SeveralOptionsTakeOneFile()
    {
        const string Material = "chara/equipment/e0279/material/v0001/mt_c0201e0279_dwn_a.mtrl";
        using var mod = new TestModFolder();
        mod.File("files/dwn.mdl", "MDL"u8.ToArray())
           .File("shared/mt_a.mtrl", "MTRL"u8.ToArray())
           .File("shared/norm.tex", "TEX"u8.ToArray());
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Leg Mod",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { [Model] = "files/dwn.mdl", [Texture] = "shared/norm.tex" } },
            ["Groups"]      = new JArray(new JObject
            {
                ["Name"] = "Fit", ["Type"] = "Single",
                ["Options"] = new JArray(
                    new JObject { ["Name"] = "Loose", ["Files"] = new JObject { [Material] = "shared/mt_a.mtrl", [Texture] = "shared/norm.tex" } },
                    new JObject { ["Name"] = "Tight", ["Files"] = new JObject { [Material] = "shared/mt_a.mtrl", [Texture] = "shared/norm.tex" } },
                    new JObject { ["Name"] = "Wide", ["Files"] = new JObject { [Material] = "files/wide.mtrl" } }),
            }),
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        OptionRef Of(string name) => meta.Groups.Single().FileSets.Single(o => o.Name == name).Ref;
        var (loose, tight, wide) = (Of("Loose"), Of("Tight"), Of("Wide"));
        var none = new WriteLedger();
        ReplaceTarget? Shared(IReadOnlyList<OptionRef> options, string gamePath, out OptionRef? odd, WriteLedger? ledger = null,
            Func<OptionRef, ResourceReplacement?>? record = null, Func<string, bool>? taken = null)
            => ModFileReplace.SharedTarget(meta, ledger ?? none, record ?? (_ => null), options, gamePath, taken ?? (_ => false), out odd);

        Require(Shared([loose, tight], Material, out var odd) is { Adds: false, RelPath: "shared/mt_a.mtrl" } && odd == null,
            "several options: a file only they share is replaced where it is");
        var beside = Shared([loose, tight], Texture, out odd);
        Require(beside is { Adds: true } && odd == null && !PathNormalizer.SameRel(beside.RelPath, "shared/norm.tex"),
            "several options: a file another entry uses too is left to it, and they get one new file");
        Require(beside != null && Shared([loose, tight], Texture, out _, taken: rel => PathNormalizer.SameRel(rel, beside.RelPath)) is { Adds: true } free
                && !PathNormalizer.SameRel(free.RelPath, beside.RelPath),
            "several options: a taken name gets a free one beside it");

        Require(Shared([loose, tight, wide], Material, out odd) == null && odd == wide,
            "several options: one with a file of its own there is named instead");
        Require(Shared([loose, tight], Material, out odd,
                    record: option => option == tight ? new ResourceReplacement { Option = tight.Serialize(), GamePath = Material } : null) == null
                && odd == tight,
            "several options: one with a set-up there is named instead");
        var written = new WriteLedger();
        written.Files.Add(new LedgerFile { Option = loose.Serialize(), GamePath = Material, RelPath = "instant_edit/mt_a.mtrl", OriginalRelPath = "shared/mt_a.mtrl" });
        Require(Shared([loose, tight], Material, out odd, ledger: written) == null && odd == loose,
            "several options: so is one whose entry a save here wrote");

        // The Files view: the node is the file, so it is replaced where it is for every entry, whatever its game path.
        const string Second = "chara/equipment/e0279/material/v0002/mt_c0201e0279_dwn_a.mtrl";
        meta.SetFile(OptionRef.Default, Second, "shared/mt_a.mtrl");
        ReplaceTarget? Whole(string rel, out IReadOnlyList<(OptionRef Option, string GamePath)> entries, out OptionRef? named, WriteLedger? ledger = null,
            Func<string, OptionRef, ResourceReplacement?>? record = null)
            => ModFileReplace.FileTarget(meta, ledger ?? none, record ?? ((_, _) => null), rel, out entries, out named);

        Require(Whole("shared/mt_a.mtrl", out var uses, out odd) is { Adds: false, RelPath: "shared/mt_a.mtrl" } && odd == null
                && uses.ToHashSet().SetEquals([(loose, Material), (tight, Material), (OptionRef.Default, Second)]),
            "a whole file: replaced in place for every option and game path using it");
        Require(Whole("shared/mt_a.mtrl", out _, out odd,
                    record: (path, option) => option == tight ? new ResourceReplacement { Option = tight.Serialize(), GamePath = path } : null) == null
                && odd == tight,
            "a whole file: an option with a set-up there is named instead");
        var madeWide = new WriteLedger();
        madeWide.Files.Add(new LedgerFile { Option = wide.Serialize(), GamePath = Material, RelPath = "instant_edit/mt_a.mtrl", OriginalRelPath = "shared/mt_a.mtrl" });
        Require(Whole("shared/mt_a.mtrl", out _, out odd, ledger: madeWide) == null && odd == wide,
            "a whole file: so is one whose set-up goes back to it");
        Require(Whole("shared/gone.mtrl", out uses, out odd) == null && odd == null && uses.Count == 0, "a whole file no option uses takes nothing");
    }

    /// <summary>
    /// Make unique: an option gets a copy of its own of a file of the mod, always as a new file with an
    /// entry, byte for byte. Refused where the option has its own file there already, where a set-up
    /// here makes it, and for a file that is gone or a blank texture.
    /// </summary>
    private static void AnOptionGetsItsOwnCopy()
    {
        const string Material = "chara/equipment/e0279/material/v0001/mt_c0201e0279_dwn_a.mtrl";
        const string Blank    = "chara/common/texture/white.tex";
        using var mod = new TestModFolder();
        mod.File("files/dwn.mdl", "MDL"u8.ToArray())
           .File("shared/mt_a.mtrl", "MTRL"u8.ToArray())
           .File("shared/norm.tex", "not a texture at all"u8.ToArray())
           .File("shared/white.tex", "WHITE"u8.ToArray());
        mod.Meta(new JObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Leg Mod",
            ["DefaultData"] = new JObject { ["Files"] = new JObject { [Model] = "files/dwn.mdl", [Blank] = "shared/white.tex" } },
            ["Groups"]      = new JArray(new JObject
            {
                ["Name"] = "Fit", ["Type"] = "Single",
                ["Options"] = new JArray(
                    new JObject { ["Name"] = "Loose", ["Files"] = new JObject { [Material] = "shared/mt_a.mtrl", [Texture] = "shared/norm.tex" } },
                    new JObject { ["Name"] = "Tight", ["Files"] = new JObject { [Material] = "shared/mt_a.mtrl" } }),
            }),
        }.ToString());
        var meta = PenumbraModMeta.Load(mod.Path);
        var loose = meta.Groups.Single().FileSets.Single(o => o.Name == "Loose").Ref;
        var tight = meta.Groups.Single().FileSets.Single(o => o.Name == "Tight").Ref;
        var none = new WriteLedger();
        ReplaceTarget? Unique(OptionRef option, string gamePath, out string block, WriteLedger? ledger = null, ResourceReplacement? record = null,
            bool exists = true, Func<string, bool>? taken = null)
            => ModFileReplace.UniqueTarget(meta, ledger ?? none, record, option, gamePath, exists, taken ?? (_ => false), out block);

        var shared = Unique(loose, Material, out var why);
        Require(shared is { Adds: true } && why.Length == 0 && !PathNormalizer.SameRel(shared.RelPath, "shared/mt_a.mtrl"),
            "a file the option shares with another gets a new file of its own");
        Require(Unique(loose, Material, out _, taken: rel => PathNormalizer.SameRel(rel, shared!.RelPath)) is { Adds: true } beside
                && !PathNormalizer.SameRel(beside.RelPath, shared!.RelPath),
            "a taken name gets a free one beside it");
        var used = Unique(tight, Texture, out why);
        Require(used is { Adds: true } && why.Length == 0 && Unique(OptionRef.Default, Material, out _) is { Adds: true },
            "a file the option only uses is copied into it as a new file");

        Require(Unique(loose, Texture, out var hasOwn) == null && hasOwn.Length > 0 && Unique(OptionRef.Default, Model, out _) == null,
            "an option that has its own file there already is refused: a copy over itself splits nothing");
        Require(Unique(loose, Material, out var gone, exists: false) == null && gone.Contains(System.IO.Path.GetFileName(Material)),
            "a file gone from the mod folder is refused by name");
        Require(Unique(tight, Blank, out var blank) == null && blank.Length > 0, "a blank texture is refused, as for any replace");

        var written = new WriteLedger();
        written.Files.Add(new LedgerFile { Option = loose.Serialize(), GamePath = Material, RelPath = "instant_edit/mt_a.mtrl", OriginalRelPath = "shared/mt_a.mtrl" });
        Require(Unique(loose, Material, out var setUp, record: new ResourceReplacement { Option = loose.Serialize(), GamePath = Material }) == null
                && Unique(loose, Material, out var ledgered, ledger: written) == null && setUp.Length > 0 && setUp == ledgered && setUp != hasOwn,
            "a file a set-up here replaces stays with that set-up: no copy goes over the mod's original");
        Require(Unique(tight, Material, out _, ledger: written) is { Adds: true }, "the set-up of one option does not stop another");

        var source = System.IO.Path.Combine(mod.Path, "shared", "norm.tex");
        var metaBefore = mod.ReadMeta();
        bool refused = false;
        try { ModFileReplace.Make(source, Texture, null, default); }
        catch (InvalidDataException) { refused = true; }
        var done = ModFileReplace.CopyUnique(mod.Path, Texture, tight, source, used!, () => null);
        Require(refused && done is { Unique: true, GamePath: Texture, Backup: null } && done.Option == tight && done.Target == used
                && done.FullPath != source && System.IO.File.ReadAllBytes(done.FullPath).SequenceEqual(System.IO.File.ReadAllBytes(source)),
            "the copy is the mod's file byte for byte: nothing is converted or checked, where a file of the user's would be");
        Require(mod.ReadMeta() == metaBefore && System.IO.File.ReadAllText(source) == "not a texture at all",
            "the worker leaves meta.json and the copied file alone: the entry is set when the copy is finished");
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
        Require(Report(Face).NeedsRedraw && !Report(Texture).NeedsRedraw && !Report().NeedsRedraw,
            "a face entry removed redraws the character; a gear texture doesn't");
        var model = Report();
        model.Add(WriteOutcome.Ok, "Model", Model);
        Require(model.NeedsRedraw, "a gear model written redraws the character");
        var written = Report();
        written.Add(WriteOutcome.Ok, "Face", Face);
        var failed = Report();
        failed.Add(WriteOutcome.Failed, "Face", Face);
        Require(written.NeedsRedraw && !failed.NeedsRedraw, "a face file written redraws; one that failed doesn't");
    }
}
