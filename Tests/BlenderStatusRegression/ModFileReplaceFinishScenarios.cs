using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A local file copied into the mod from the mod window, finished on the render thread
/// (<see cref="ModSession.ApplyReplace"/>): an added file gets its entry in meta.json and its backup, a copy
/// that finishes after the window closed is deleted again (added) or keeps its backup (in place), and a
/// set-up still at that path is made again from the new file.
/// </summary>
internal static class ModFileReplaceFinishScenarios
{
    private const string Model = "chara/equipment/e0279/model/c0201e0279_top.mdl";
    private const string Added = "chara/equipment/e0279/model/c0201e0279_dwn.mdl";
    private const string Material = "chara/equipment/e0279/material/v0001/mt_c0201e0279_top_a.mtrl";
    private const string Normal   = "chara/equipment/e0279/texture/v01_c0201e0279_top_n.tex";

    public static void Run()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-replace-finish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AnAddedFileGetsItsEntry(root);
            ClosedMeanwhile(root);
            ASetUpAtThatPathIsMadeAgain(root);
            MetaThatCantBeWrittenTakesTheFileOut(root);
            AnOptionGetsItsOwnCopy(root);
            SeveralOptionsGetTheEntry(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A mod with one model, and a backup store of its own.</summary>
    private static (string Mod, ModBackupStore Store, string Cache) NewMod(string root, string name)
    {
        var mod = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(Path.Combine(mod, "files", "top.mdl"), [1, 1, 1, 1]);
        File.WriteAllText(Path.Combine(mod, PenumbraModMeta.FileName),
            """{"FileVersion":4,"Identifier":"8e41b7c2-5d39-4a06-b1f8-3c72e9d05a64","Name":"Top Mod","DefaultData":{"Files":{""" + $"\"{Model}\"" + """:"files/top.mdl"}}}""");
        return (mod, new ModBackupStore(Path.Combine(root, name + " Config")), Path.Combine(root, name + " Cache"));
    }

    /// <summary>What the worker hands over: the file written, with its backup taken.</summary>
    private static ReplaceDone Copied(string mod, ModBackupStore store, string cache, string gamePath, ReplaceTarget target)
    {
        var backup = store.Begin(mod, Guid.Empty, $"Replaced {Path.GetFileName(gamePath)}", cache);
        var full = ModFileReplace.Write(mod, target, [2, 2, 2, 2], backup);
        return new ReplaceDone(gamePath, OptionRef.Default, Path.Combine(mod, "mine.mdl"), target, full, backup);
    }

    private static void AnAddedFileGetsItsEntry(string root)
    {
        var (mod, store, cache) = NewMod(root, "Added");
        var (project, session) = AdoptionScenarios.Open(mod);
        var done = Copied(mod, store, cache, Added, new ReplaceTarget("files/dwn.mdl", Adds: true));
        Require(store.For(mod).Count == 0, "an added file's backup waits for its entry");
        Require(session.ApplyReplace(done) && PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, Added, out var rel) && PathNormalizer.SameRel(rel, "files/dwn.mdl"),
            "an added file gets its entry in meta.json");
        Require(project.Meta.TryGetFile(OptionRef.Default, Added, out _) && store.For(mod).Single().Files.Any(f => f.RelPath == PenumbraModMeta.FileName),
            "the open mod has it, and the backup keeps meta.json as it was");
    }

    private static void ClosedMeanwhile(string root)
    {
        var (mod, store, cache) = NewMod(root, "Closed");
        var metaBefore = File.ReadAllText(Path.Combine(mod, PenumbraModMeta.FileName));
        var (_, session) = AdoptionScenarios.Open(mod);
        var added = Copied(mod, store, cache, Added, new ReplaceTarget("files/dwn.mdl", Adds: true));
        var inPlace = Copied(mod, store, cache, Model, new ReplaceTarget("files/top.mdl", Adds: false));
        Require(store.For(mod).Count == 1, "the file written in place is in the backups before the window finishes it");
        session.Detach(flush: false);

        Require(!session.ApplyReplace(added) && !File.Exists(added.FullPath) && File.ReadAllText(Path.Combine(mod, PenumbraModMeta.FileName)) == metaBefore,
            "a file added after the window closed is deleted again, and meta.json is left alone");
        Require(!session.ApplyReplace(inPlace) && File.ReadAllBytes(inPlace.FullPath).SequenceEqual(new byte[] { 2, 2, 2, 2 }) && store.For(mod).Count == 1,
            "a file written in place stays, with its one backup");
        Require(OpenOperation.Files(cache).Count == 0, "neither leaves an operation running");
        Require(!ModFileReplace.ReloadsMod(applied: false, session.Project != null, added.Target.Adds)
                && ModFileReplace.ReloadsMod(applied: false, session.Project != null, inPlace.Target.Adds),
            "and only the file written in place has Penumbra read the mod again");
    }

    /// <summary>2082f1de: a link to a local file set up before goes; materials reassigned stay and are made again from the new file.</summary>
    private static void ASetUpAtThatPathIsMadeAgain(string root)
    {
        var (mod, store, cache) = NewMod(root, "Set-up");
        var (project, session) = AdoptionScenarios.Open(mod);

        project.Sidecar.Replacements.Add(new ResourceReplacement { GamePath = Model, SourcePath = Path.Combine(root, "outside.mdl") });
        session.ApplyReplace(Copied(mod, store, cache, Model, new ReplaceTarget("files/top.mdl", Adds: false)));
        Require(session.FindReplacement(Model, OptionRef.Default) == null, "a link to a local file at that path goes");

        var both = new ResourceReplacement { GamePath = Model, SourcePath = Path.Combine(root, "outside.mdl"), MaterialNames = ["/mt_c0201e0279_top_b.mtrl"] };
        project.Sidecar.Replacements.Add(both);
        session.ApplyReplace(Copied(mod, store, cache, Model, new ReplaceTarget("files/top.mdl", Adds: false)));
        Require(session.FindReplacement(Model, OptionRef.Default) == both && string.IsNullOrWhiteSpace(both.SourcePath) && both.ReassignsMaterials,
            "a model with its materials reassigned keeps them and loses only the link");

        var revision = session.SetUpRevision;
        session.ApplyReplace(Copied(mod, store, cache, Model, new ReplaceTarget("files/top.mdl", Adds: false)));
        Require(session.FindReplacement(Model, OptionRef.Default) == both && session.SetUpRevision > revision,
            "reassigned materials alone are touched, so the sync makes them again from the new file");

        revision = session.SetUpRevision;
        project.Sidecar.Replacements.Clear();
        session.ApplyReplace(Copied(mod, store, cache, Model, new ReplaceTarget("files/top.mdl", Adds: false)));
        Require(session.SetUpRevision == revision, "with no set-up at that path, nothing is touched");
    }

    private static void MetaThatCantBeWrittenTakesTheFileOut(string root)
    {
        var (mod, store, cache) = NewMod(root, "Read-only");
        var (_, session) = AdoptionScenarios.Open(mod);
        var done = Copied(mod, store, cache, Added, new ReplaceTarget("files/dwn.mdl", Adds: true));
        var meta = Path.Combine(mod, PenumbraModMeta.FileName);
        File.SetAttributes(meta, FileAttributes.ReadOnly);
        try
        {
            Require(!session.ApplyReplace(done) && !File.Exists(done.FullPath) && store.For(mod).Count == 0,
                "an added file meta.json can't take is deleted again, with no backup recorded");
            Require(OpenOperation.Files(cache).Count == 0, "and its operation has ended");
        }
        finally
        {
            File.SetAttributes(meta, FileAttributes.Normal);
        }
    }

    /// <summary>
    /// One file replaced for several options (one node of a group's view): each option's entry points at the
    /// added file in one write of meta.json with one backup, and an entry outside them keeps the old file.
    /// </summary>
    private static void SeveralOptionsGetTheEntry(string root)
    {
        var mod = Path.Combine(root, "Several");
        Directory.CreateDirectory(Path.Combine(mod, "shared"));
        File.WriteAllBytes(Path.Combine(mod, "shared", "top.mdl"), [1, 1, 1, 1]);
        File.WriteAllText(Path.Combine(mod, PenumbraModMeta.FileName), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Top Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Model] = "shared/top.mdl" } },
            ["Groups"]      = new JsonArray(new JsonObject
            {
                ["Type"]    = "Single",
                ["Name"]    = "Fit",
                ["Options"] = new JsonArray(
                    new JsonObject { ["Name"] = "Loose", ["Files"] = new JsonObject { [Model] = "shared/top.mdl" } },
                    new JsonObject { ["Name"] = "Tight", ["Files"] = new JsonObject { [Model] = "shared/top.mdl" } }),
            }),
        }.ToJsonString());
        var store = new ModBackupStore(Path.Combine(root, "Several Config"));
        var cache = Path.Combine(root, "Several Cache");
        var (project, session) = AdoptionScenarios.Open(mod);
        var loose = project.Meta.Groups.Single().FileSets.Single(o => o.Name == "Loose").Ref;
        var tight = project.Meta.Groups.Single().FileSets.Single(o => o.Name == "Tight").Ref;

        Require(ModFileReplace.SharedTarget(project.Meta, project.Sidecar.Ledger, option => session.FindReplacement(Model, option), [loose, tight], Model,
                    rel => File.Exists(PathNormalizer.ToDiskPath(mod, rel)), out _) is { Adds: true } planned
                && !PathNormalizer.SameRel(planned.RelPath, "shared/top.mdl"),
            "several options: the default files use the file too, so the options get a new one");

        var target = new ReplaceTarget("files/top.mdl", Adds: true);
        var done = Copied(mod, store, cache, Model, target) with { Option = loose, Options = [loose, tight] };
        Require(session.ApplyReplace(done), "several options: the copy is finished");
        var read = PenumbraModMeta.Load(mod);
        Require(read.TryGetFile(loose, Model, out var first) && read.TryGetFile(tight, Model, out var second)
                && PathNormalizer.SameRel(first, target.RelPath) && PathNormalizer.SameRel(second, target.RelPath),
            "several options: each option's entry points at the one new file");
        Require(read.TryGetFile(OptionRef.Default, Model, out var kept) && PathNormalizer.SameRel(kept, "shared/top.mdl")
                && File.ReadAllBytes(Path.Combine(mod, "shared", "top.mdl")).SequenceEqual(new byte[] { 1, 1, 1, 1 }),
            "several options: the default files keep their entry and their file");
        Require(store.For(mod).Single() is { } row && row.Label == ModFileReplace.BackupLabel(Model) && row.Files.Any(f => f.RelPath == PenumbraModMeta.FileName),
            "several options: the save history has one row for it, keeping meta.json as it was");
    }

    /// <summary>
    /// Make unique, by the steps the mod window runs (<see cref="ModEditor.MakeUnique"/>): what the node offers,
    /// where the copy goes, the copy, its entry. A material two options share becomes one option's own file
    /// with the same bytes, the other option keeps its file, and the save history has a row; a file the option
    /// only uses is copied into it the same way.
    /// </summary>
    private static void AnOptionGetsItsOwnCopy(string root)
    {
        var mod = Path.Combine(root, "Unique");
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        Directory.CreateDirectory(Path.Combine(mod, "shared"));
        File.WriteAllBytes(Path.Combine(mod, "files", "top.mdl"), ModCheckFixtures.Mdl(["/mt_c0201e0279_top_a.mtrl"]));
        File.WriteAllBytes(Path.Combine(mod, "files", "top_n.tex"), ModCheckFixtures.Tex());
        var shared = Path.Combine(mod, "shared", "mt_a.mtrl");
        File.WriteAllBytes(shared, ModCheckFixtures.Mtrl([Normal]));
        File.WriteAllText(Path.Combine(mod, PenumbraModMeta.FileName), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Name"]        = "Top Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Model] = "files/top.mdl", [Normal] = "files/top_n.tex" } },
            ["Groups"]      = new JsonArray(new JsonObject
            {
                ["Type"]    = "Single",
                ["Name"]    = "Fit",
                ["Options"] = new JsonArray(
                    new JsonObject { ["Name"] = "Loose", ["Files"] = new JsonObject { [Material] = "shared/mt_a.mtrl" } },
                    new JsonObject { ["Name"] = "Tight", ["Files"] = new JsonObject { [Material] = "shared/mt_a.mtrl" } }),
            }),
        }.ToJsonString());
        var store = new ModBackupStore(Path.Combine(root, "Unique Config"));
        var cache = Path.Combine(root, "Unique Cache");
        var (project, session) = AdoptionScenarios.Open(mod);
        var loose = project.Meta.Groups.Single().FileSets.Single(o => o.Name == "Loose").Ref;
        var tight = project.Meta.Groups.Single().FileSets.Single(o => o.Name == "Tight").Ref;
        var bytes = File.ReadAllBytes(shared);

        // The option's nodes, from the open mod as it is now (a structure edit gives it a new meta.json object).
        NodeScene Scene(OptionRef option)
        {
            var meta = project.Meta;
            var graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, meta, [], [], null, 1), new ModFileFactsCache(), new FakeVanillaFiles(), CancellationToken.None);
            return FileSceneBuilder.ForOption(option, new FileSceneSource(graph, meta, OptionPrecedence.For(meta, string.Empty, null)));
        }
        static NodeCard At(NodeScene scene, string gamePath) => scene.Cards.Single(card => card.Tag is ResourceNode node && node.GamePath == gamePath);

        bool MakeUnique(NodeScene scene, NodeCard card)
        {
            if (UniqueCopies.For(card, scene) is not { } copy)
                return false;
            var target = ModFileReplace.UniqueTarget(project.Meta, project.Sidecar.Ledger, session.FindReplacement(copy.GamePath, copy.Option), copy.Option, copy.GamePath,
                File.Exists(copy.Source), rel => File.Exists(PathNormalizer.ToDiskPath(mod, rel)), out _);
            if (target == null)
                return false;
            var done = ModFileReplace.CopyUnique(mod, copy.GamePath, copy.Option, copy.Source, target,
                () => store.Begin(mod, Guid.Empty, ModFileReplace.BackupLabel(copy.GamePath), cache));
            return session.ApplyReplace(done);
        }

        var before = Scene(loose);
        var both = At(before, Material);
        Require(NodeRules.Shared(both, before) && NodeRules.Mode(both, both.Sockets[0], before) == NodeSocketMode.Locked,
            "make unique: a material two options share starts no wire");
        Require(MakeUnique(before, both), "make unique: the option takes a copy of the shared material");

        Require(PenumbraModMeta.Load(mod).TryGetFile(loose, Material, out var own) && !PathNormalizer.SameRel(own, "shared/mt_a.mtrl")
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, own)).SequenceEqual(bytes),
            $"make unique: the option's entry points at a new file with the same bytes ({own})");
        Require(PenumbraModMeta.Load(mod).TryGetFile(tight, Material, out var kept) && PathNormalizer.SameRel(kept, "shared/mt_a.mtrl")
                && File.ReadAllBytes(shared).SequenceEqual(bytes),
            "make unique: the other option keeps its entry and its file");
        Require(store.For(mod).Single() is { } row && row.Label == ModFileReplace.BackupLabel(Material) && row.Files.Any(f => f.RelPath == PenumbraModMeta.FileName),
            "make unique: the save history has one row for it, keeping meta.json as it was");

        var after = Scene(loose);
        var mine = At(after, Material);
        Require(mine.Origin == NodeOrigin.Here && !NodeRules.Shared(mine, after) && NodeRules.Mode(mine, mine.Sockets[0], after) == NodeSocketMode.Drag,
            "make unique: read again, the material is the option's alone and starts wires");
        Require(UniqueCopies.For(mine, after) == null && !MakeUnique(after, mine) && store.For(mod).Count == 1, "make unique: it offers no further copy");
        var other = Scene(tight);
        Require(!NodeRules.Shared(At(other, Material), other), "make unique: the other option's file is its alone too");

        // A file the option only uses: the default files' normal, seen from Loose.
        var used = At(after, Normal);
        Require(used.Origin == NodeOrigin.Elsewhere && !project.Meta.TryGetFile(loose, Normal, out _) && MakeUnique(after, used),
            "make unique: a file from elsewhere is copied into the option looked at");
        var saved = PenumbraModMeta.Load(mod);
        Require(saved.TryGetFile(loose, Normal, out var copied) && saved.TryGetFile(OptionRef.Default, Normal, out var theirs)
                && PathNormalizer.SameRel(theirs, "files/top_n.tex") && !PathNormalizer.SameRel(copied, theirs)
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, copied)).SequenceEqual(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, theirs)))
                && store.For(mod).Count == 2,
            "make unique: the option gets an entry and a file of its own, the default files keep theirs, and the history a second row");
        var last = Scene(loose);
        Require(last.Cards.Any(card => card.Origin == NodeOrigin.Here && card.Tag is ResourceNode { GamePath: Normal } node && node.Option == loose),
            "make unique: read again, the copy is the option's own file");
    }
}
