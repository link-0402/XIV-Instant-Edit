using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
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
        }
        finally
        {
            File.SetAttributes(meta, FileAttributes.Normal);
        }
    }
}
