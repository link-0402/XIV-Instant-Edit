using System.Reflection;
using System.Runtime.CompilerServices;
using InstantEdit.Services.History;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Remove from mod in a mod's own window (<see cref="ModSession.RemoveItemFiles"/>, <see cref="PortSession.RemoveItem"/>): what is
/// open follows the options that move up, and the removed item isn't saved into the mod again. Removing an option, a group or a
/// file mapping is one save history row, whose undo brings back meta.json and the files deleted with it, and moves what is set up
/// for the options after it back to their addresses.
/// </summary>
internal static partial class ModWindowRemovalScenarios
{
    private const string Tex = "chara/equipment/e0001/texture/v01_c0201e0001_top_d.tex";

    public static void Run()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-mod-window-removal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RemovingAnItemFromAModWindow(root);
            RemovingAnOptionIsUndone(root);
            SeveralOptionsGoTogether(root);
            RemovingAGroupIsUndone(root);
            RemovingAFileMappingIsUndone(root);
            AFileTheNextUpdateDeletesIsUndone(root);
            NothingIsRemovedWithoutABackup(root);
            OnlyWhatWentIsInTheBackup(root);
            ACopyHoldsTheModUntilItIsCancelled(root);
            SetUpsFollowAnUndo(root).GetAwaiter().GetResult();
            RunSettings(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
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

    private static void Set(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static string Backing(string property) => $"<{property}>k__BackingField";

    /// <summary>A host as far as a removal needs one: a backup store and a cache folder of its own under <paramref name="root"/>.</summary>
    internal static (StudioHost Host, ModBackupStore Store, string Cache) HostWithBackups(string root)
    {
        var (backups, cache) = RemovalBackups(root);
        return (HostWith(backups, () => cache), backups, cache);
    }

    private static StudioHost HostWith(ModBackupStore backups, Func<string> cache)
    {
        var host = (StudioHost)RuntimeHelpers.GetUninitializedObject(typeof(StudioHost));
        Set(host, Backing(nameof(StudioHost.Backups)), backups);
        Set(host, "_cacheRoot", cache);
        return host;
    }

    private static (ModEditor Editor, ModProject Project, ModSession Session) Open(TestModFolder mod, StudioHost host)
    {
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        Set(editor, Backing(nameof(ModEditor.Host)), host);
        var project = ModProject.Load(mod.Path);
        var session = new ModSession(editor);
        Set(editor, Backing(nameof(ModEditor.Project)), project);
        Set(editor, Backing(nameof(ModEditor.Session)), session);
        session.Attach(project);
        return (editor, project, session);
    }

    private const string Norm = "chara/equipment/e0001/texture/v01_c0201e0001_top_n.tex";
    private const string Colours = "3d0c9b52-71fe-4a86-8d15-c2e96b0f4a01";
    private static readonly OptionRef Red = new(Colours, "3d0c9b52-71fe-4a86-8d15-c2e96b0f4a02");
    private static readonly OptionRef Blue = new(Colours, "3d0c9b52-71fe-4a86-8d15-c2e96b0f4a03");

    /// <summary>A group of colours: Red and Blue use one texture together, Red has a second one of its own.</summary>
    private static TestModFolder SharedColours() => new TestModFolder()
        .File("Colours/Both/tex_d.tex", [1, 2, 3])
        .File("Colours/Red/tex_n.tex", [4, 5])
        .Meta($$"""
        { "FileVersion": 4, "Name": "Colours Mod",
          "Groups": [
            { "Id": "{{Colours}}", "Name": "Colours", "Type": "Single", "Options": [
              { "Id": "{{Red.Option}}",  "Name": "Red",  "Files": { "{{Tex}}": "Colours\\Both\\tex_d.tex", "{{Norm}}": "Colours\\Red\\tex_n.tex" } },
              { "Id": "{{Blue.Option}}", "Name": "Blue", "Files": { "{{Tex}}": "Colours\\Both\\tex_d.tex" } }
            ] }
          ] }
        """);

    /// <summary>The colours mod open in its window, with the save history rows its removals make.</summary>
    private sealed class Window
    {
        private readonly TestModFolder _mod;
        private readonly ModBackupStore _store;
        private readonly string _cache;
        private readonly string _meta;

        public ModProject Project { get; }
        public ModSession Session { get; }
        public List<HistoryEntry> Rows { get; } = [];

        public Window(TestModFolder mod, string root)
        {
            _mod = mod;
            (var host, _store, _cache) = HostWithBackups(root);
            _store.Recorded += entry => Rows.Add(HistoryEntries.ModBrowser(entry));
            (_, Project, Session) = Open(mod, host);
            _meta = mod.ReadMeta();
        }

        public string Files => string.Join(", ", Rows.SelectMany(row => row.Files).Select(file => file.RelativePath).Order(StringComparer.Ordinal));

        /// <summary>Undoes the only row as the save history does: meta.json, the files and the open mod are as they were.</summary>
        public void Undo(string which)
        {
            var reloader = new FakeReloader();
            var undoer = new ModBrowserUndoer(_store, () => _cache, reloader, _ => Session.Flush(), _ => { });
            undoer.UndoAsync(Rows.Single(), null, overwrite: true, CancellationToken.None).GetAwaiter().GetResult();
            Require(_mod.ReadMeta() == _meta && reloader.ReloadCalls == 1, $"{which}: undone, meta.json is as it was and Penumbra reads the mod again");
            Require(File.ReadAllBytes(Path.Combine(_mod.Path, "Colours", "Both", "tex_d.tex")).SequenceEqual(new byte[] { 1, 2, 3 })
                    && File.ReadAllBytes(Path.Combine(_mod.Path, "Colours", "Red", "tex_n.tex")).SequenceEqual(new byte[] { 4, 5 }),
                $"{which}: undone, every file is back with its contents");
            Require(Project.RefreshFromDisk() && Project.Meta.OptionName(Red) == "Red" && Project.Meta.OptionName(Blue) == "Blue"
                    && Project.Meta.FilesOf(Red).Count() == 2 && Project.Meta.FilesOf(Blue).Count() == 1,
                $"{which}: undone, the open mod reads its options and their files again");
        }
    }

    /// <summary>Options marked together go in one write and one row of the save history; on a mod without ids the first one going doesn't make the next one's address name another.</summary>
    private static void SeveralOptionsGoTogether(string root)
    {
        const string which = "removed options";
        using var mod = SharedColours();
        var window = new Window(mod, root);
        window.Session.RemoveOptions([Red, Blue], deleteFiles: true);
        Require(window.Project.Meta.Groups.Single().Options.Count == 0 && !mod.Exists("Colours/Red/tex_n.tex") && !mod.Exists("Colours/Both/tex_d.tex"),
            $"{which}: both go with their files, the one they share too");
        Require(window.Rows.Count == 1, $"{which}: as one row ({string.Join(", ", window.Rows.Select(row => row.Label))})");
        window.Undo(which);

        using var unnamed = new TestModFolder().Meta("""
            { "FileVersion": 4, "Name": "Parts", "Groups": [ { "Name": "Colours", "Type": "Single", "Options": [
              { "Name": "Red" }, { "Name": "Blue" }, { "Name": "Green" }, { "Name": "White" } ] } ] }
            """);
        var sidecar = new StudioProject();
        sidecar.AddedItems.Add(new AddedItem { Key = 9, Name = "Hat", Option = "#0/#3" });
        StudioProjectStore.Save(unnamed.Path, sidecar);
        var (_, project, session) = Open(unnamed, HostWithBackups(root).Host);
        session.RemoveOptions([new("#0", "#0"), new("#0", "#2")], deleteFiles: false);
        Require(project.Meta.Groups.Single().Options.Select(o => o.Name).SequenceEqual(["Blue", "White"]) && project.Sidecar.AddedItems.Single().Option == "#0/#1",
            $"{which}: the ones picked go, and what is set up for a later option follows it ({string.Join(", ", project.Meta.Groups.Single().Options.Select(o => o.Name))}; {project.Sidecar.AddedItems.Single().Option})");
    }

    private static void RemovingAnOptionIsUndone(string root)
    {
        const string which = "removed option";
        using var mod = SharedColours();
        var window = new Window(mod, root);
        window.Session.RemoveOption(Red, deleteFiles: true);
        Require(!window.Project.Meta.OptionExists(Red) && !mod.Exists("Colours/Red/tex_n.tex") && mod.Exists("Colours/Both/tex_d.tex"),
            $"{which}: it goes with its own file, and the one Blue uses stays");
        Require(window.Rows.Count == 1 && window.Files == "Colours/Red/tex_n.tex, meta.json", $"{which}: one row has meta.json and the deleted file, not the shared one ({window.Files})");
        window.Undo(which);

        using var kept = SharedColours();
        var keeping = new Window(kept, root);
        keeping.Session.RemoveOption(Red, deleteFiles: false);
        Require(kept.Exists("Colours/Red/tex_n.tex") && keeping.Rows.Count == 1 && keeping.Files == "meta.json", $"{which}, files kept: the row has meta.json alone ({keeping.Files})");
        keeping.Undo($"{which}, files kept");
    }

    private static void RemovingAGroupIsUndone(string root)
    {
        const string which = "removed group";
        using var mod = SharedColours();
        var window = new Window(mod, root);
        window.Session.RemoveGroup(Colours, deleteFiles: true);
        Require(window.Project.Meta.Groups.Count == 0 && !mod.Exists("Colours/Red/tex_n.tex") && !mod.Exists("Colours/Both/tex_d.tex"),
            $"{which}: it goes with the files of all its options");
        Require(window.Rows.Count == 1 && window.Files == "Colours/Both/tex_d.tex, Colours/Red/tex_n.tex, meta.json", $"{which}: one row has them all ({window.Files})");
        window.Undo(which);
    }

    private static void RemovingAFileMappingIsUndone(string root)
    {
        const string rel = @"Colours\Both\tex_d.tex";
        using var mod = SharedColours();
        var window = new Window(mod, root);
        var done = window.Session.RemoveModFile(Tex, [Red, Blue], deleteFile: true, rel);
        Require(done.SequenceEqual([Red, Blue]) && !mod.Exists("Colours/Both/tex_d.tex") && !window.Project.Meta.FilesOf(Blue).Any(),
            $"removed file: it goes from both options, and from the folder ({done.Count})");
        Require(window.Rows.Count == 1 && window.Files == "Colours/Both/tex_d.tex, meta.json", $"removed file: two options are one row ({window.Rows.Count} rows, {window.Files})");
        window.Undo("removed file");

        using var shared = SharedColours();
        var one = new Window(shared, root);
        Require(one.Session.RemoveModFile(Tex, Red, deleteFile: true, rel) && shared.Exists("Colours/Both/tex_d.tex") && one.Files == "meta.json",
            $"removed from one option: the file Blue still uses stays, out of the row ({one.Files})");
        one.Undo("removed from one option");

        using var other = SharedColours();
        var changed = new Window(other, root);
        Require(changed.Session.RemoveModFile(Tex, [Red, Blue], deleteFile: true, @"Colours\Old\tex_d.tex").Count == 0 && changed.Rows.Count == 0,
            "an entry that points elsewhere by now stays, and makes no row");

        // What the character wears of the face, hair or a model stays drawn until a redraw; a gear texture doesn't.
        const string hair = "chara/human/c0101/obj/hair/h9946/model/c0101h9946_hir.mdl";
        using var worn = SharedColours();
        var drawn = new Window(worn, root);
        drawn.Session.RemoveModFile(Tex, [Red, Blue], deleteFile: false, rel);
        Require(!drawn.Project.TakeRedraw(), "removed file: a gear texture needs no redraw");
        drawn.Project.EditStructure(meta => meta.SetFile(Red, hair, @"Colours\Red\hair.mdl"));
        Require(drawn.Session.RemoveModFile(hair, Red, deleteFile: false, @"Colours\Red\hair.mdl") && drawn.Project.TakeRedraw() && !drawn.Project.TakeRedraw(),
            "removed file: a hair model does, once");
        drawn.Project.EditStructure(meta => meta.SetFile(Red, hair, @"Colours\Red\hair.mdl"));
        drawn.Session.RemoveGroup(Colours, deleteFiles: false);
        Require(drawn.Project.TakeRedraw(), "removed group: so does one with a hair model in it");
    }

    /// <summary>A file an update wrote goes with the next one once no entry has it, ticked or not: the row has it from the start.</summary>
    private static void AFileTheNextUpdateDeletesIsUndone(string root)
    {
        const string which = "file written by an update";
        using var mod = SharedColours();
        var sidecar = new StudioProject();
        sidecar.Ledger.Files.Add(new LedgerFile { Option = Red.Serialize(), GamePath = Norm, RelPath = @"Colours\Red\tex_n.tex", Sha256 = "made-up" });
        StudioProjectStore.Save(mod.Path, sidecar);
        var window = new Window(mod, root);
        Require(window.Session.RemoveModFile(Norm, Red, deleteFile: false, @"Colours\Red\tex_n.tex") && mod.Exists("Colours/Red/tex_n.tex")
                && window.Files == "Colours/Red/tex_n.tex, meta.json" && window.Rows[0].Files.Single(f => f.RelativePath != "meta.json").AfterHash.Length == 0,
            $"{which}: it stays for the next update, and the row has it as deleted ({window.Files})");
        File.Delete(Path.Combine(mod.Path, "Colours", "Red", "tex_n.tex"));
        window.Undo(which);
    }

    private static void NothingIsRemovedWithoutABackup(string root)
    {
        static bool Untouched(TestModFolder mod, string meta)
            => mod.ReadMeta() == meta && mod.Exists("Colours/Red/tex_n.tex") && mod.Exists("Colours/Both/tex_d.tex");
        static void TryAll(string which, TestModFolder mod, StudioHost host)
        {
            var meta = mod.ReadMeta();
            var (_, project, session) = Open(mod, host);
            session.RemoveOption(Red, deleteFiles: true);
            Require(Untouched(mod, meta) && project.Meta.OptionExists(Red) && session.LiveStatus?.Severity == Severity.Error, $"{which}: the option stays with its files ({session.LiveStatus?.Text})");
            session.RemoveGroup(Colours, deleteFiles: true);
            Require(Untouched(mod, meta) && project.Meta.Groups.Count == 1, $"{which}: the group stays with its files");
            Require(session.RemoveModFile(Tex, [Red, Blue], deleteFile: true, @"Colours\Both\tex_d.tex").Count == 0 && Untouched(mod, meta), $"{which}: the file stays in both options");
        }

        using var mod = SharedColours();
        var (store, cache) = RemovalBackups(root);
        TryAll("no cache folder", mod, HostWith(store, () => throw new IOException("made-up")));
        File.WriteAllBytes(Path.Combine(cache, ModBackupStore.FolderName), [0]);   // a file where the copies' folder goes
        TryAll("copies that can't be stored", mod, HostWith(store, () => cache));
        var (_, readOnlyCache) = RemovalBackups(root);
        TryAll("read-only backups", mod, HostWith(new ModBackupStore(root, readOnly: true), () => readOnlyCache));
        Require(store.All.Count == 0, "and no removal is recorded");

        // The copies are taken, but the operation can't be recorded: the file comes back.
        var noFolder = Path.Combine(root, "not a folder");
        File.WriteAllBytes(noFolder, [0]);
        var (_, spare) = RemovalBackups(root);
        var (_, project, session) = Open(mod, HostWith(new ModBackupStore(noFolder), () => spare));
        session.RemoveOption(Red, deleteFiles: true);
        Require(!project.Meta.OptionExists(Red) && session.LiveStatus?.Severity == Severity.Warning
                && File.ReadAllBytes(Path.Combine(mod.Path, "Colours", "Red", "tex_n.tex")).SequenceEqual(new byte[] { 4, 5 }),
            $"a backup that can't be recorded deletes no file ({session.LiveStatus?.Text})");
    }

    /// <summary>
    /// While the mod is copied or exported, its entries stay as they are and the job's line stays up; cancelled, the job says so
    /// and the mod can be changed again.
    /// </summary>
    private static void ACopyHoldsTheModUntilItIsCancelled(string root)
    {
        using var mod = SharedColours();
        var host = HostWithBackups(root).Host;
        var windows = typeof(StudioHost).GetField("_open", BindingFlags.Instance | BindingFlags.NonPublic)!;
        windows.SetValue(host, Activator.CreateInstance(windows.FieldType));
        var jobs = new ModJobs(host);
        Set(host, Backing(nameof(StudioHost.Jobs)), jobs);
        var (editor, project, session) = Open(mod, host);
        var before = mod.ReadMeta();
        Require(session.EntriesBlock is null && !editor.IsCopied && jobs is { Status: null, CanCancel: false }, "without a job nothing holds the mod");

        jobs.Start(mod.Path, "Copying.", "Failed", "Stopped.", token =>
        {
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return () => { };
        });
        Set(jobs, "_status", null!);   // aged out
        jobs.Update();
        Require(jobs.Status?.Text == "Copying." && jobs.LineOf(mod.Path) == "Copying." && jobs.LineOf(root) is null && jobs.CanCancel, "the job's line stays up while it runs");
        Require(session.EntriesBlock == ModJobs.BusyReason, $"the mod's entries wait for it ({session.EntriesBlock})");
        session.RenameOption(Red, "Crimson");
        session.RemoveOption(Red, deleteFiles: true);
        Require(mod.ReadMeta() == before && project.Meta.OptionExists(Red) && session.LiveStatus is { Severity: Severity.Warning },
            $"renaming and removing are refused meanwhile ({session.LiveStatus?.Text})");

        jobs.Cancel();
        Require(!jobs.CanCancel && SpinWait.SpinUntil(() => { jobs.Update(); return !jobs.RunsOn(mod.Path); }, TimeSpan.FromSeconds(30)) && jobs.Status?.Text == "Stopped.",
            $"cancelled, the job ends and says so ({jobs.Status?.Text})");
        session.RenameOption(Red, "Crimson");
        Require(session.EntriesBlock is null && mod.ReadMeta() != before, "and the mod can be changed again");
    }

    private static void OnlyWhatWentIsInTheBackup(string root)
    {
        using var mod = SharedColours();
        var window = new Window(mod, root);
        using (new FileStream(Path.Combine(mod.Path, PenumbraModMeta.FileName), FileMode.Open, FileAccess.Read, FileShare.Read))
            window.Session.RemoveGroup(Colours, deleteFiles: true);
        Require(window.Rows.Count == 0 && window.Session.StructureFailed && mod.Exists("Colours/Red/tex_n.tex") && mod.Exists("Colours/Both/tex_d.tex"),
            "a meta.json that can't be written removes nothing and makes no row");

        using (new FileStream(Path.Combine(mod.Path, "Colours", "Red", "tex_n.tex"), FileMode.Open, FileAccess.Read, FileShare.Read))
            window.Session.RemoveGroup(Colours, deleteFiles: true);
        Require(window.Rows.Count == 1 && mod.Exists("Colours/Red/tex_n.tex") && !mod.Exists("Colours/Both/tex_d.tex")
                && window.Files == "Colours/Both/tex_d.tex, meta.json",
            $"a file another program holds stays, and is not in the row ({window.Files})");
        window.Undo("held file");
    }

    private const string Late = "chara/equipment/e0001/texture/v01_c0201e0001_top_m.tex";

    /// <summary>A mod with a first group and the colours Red, Blue and Green after it; blue.tex, green.tex and late.tex are made here for Blue and Green.</summary>
    private static TestModFolder ThreeColours(bool ids)
    {
        string Id(int n) => ids ? $"\"Id\": \"7ae41c08-35b9-4f6d-92c7-1b80e5d36f{n:00}\", " : string.Empty;
        string Colour(int n, string name) => $$"""{ {{Id(n)}}"Name": "{{name}}", "Files": { "{{Tex}}": "Colours\\{{name}}\\tex_d.tex" } }""";
        return new TestModFolder()
            .File("Colours/Red/tex_d.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 1))
            .File("Colours/Blue/tex_d.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 2))
            .File("Colours/Green/tex_d.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 3))
            .File("Made/blue.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 4))
            .File("Made/green.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 5))
            .File("Made/late.tex", TextureEditScenarios.Tex(0x1450, 4, 4, 1, 6))
            .Meta($$"""
            { "FileVersion": 4, "Name": "Three Colours",
              "Groups": [
                { {{Id(1)}}"Name": "Fit", "Type": "Single", "Options": [ { {{Id(2)}}"Name": "Loose" }, { {{Id(3)}}"Name": "Tight" } ] },
                { {{Id(4)}}"Name": "Colours", "Type": "Single", "Options": [ {{Colour(5, "Red")}}, {{Colour(6, "Blue")}}, {{Colour(7, "Green")}} ] }
              ] }
            """);
    }

    private static OptionRef Colour(PenumbraModMeta meta, string name) => meta.Groups.Single(g => g.Name == "Colours").Options.Single(o => o.Name == name).Ref;

    /// <summary>One update of the mod, as the sync writes it.</summary>
    private static async Task Update(ModProject project, string which)
    {
        project.RefreshFromDisk();
        var request = new WriteRequest
        {
            ModPath         = project.FolderPath,
            ModFolderName   = project.FolderName,
            Meta            = project.Meta.Clone(),
            PreviousLedger  = project.Sidecar.Ledger.Clone(),
            Sidecar         = StudioProjectStore.DeepClone(project.Sidecar),
            CreatedHere     = true,
            Vanilla         = new FakeVanillaFiles(),
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
        };
        request.Replacements.AddRange(project.Sidecar.Replacements.Select(r => r.Clone()));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Failed == 0 && report.Conflicts.Count == 0, $"{which}: the update is written ({report.FatalError}, {report.Failed} failed, {report.Conflicts.Count} conflicts)");
        project.AdoptLedger(report.NewLedger!);
        project.RefreshFromDisk(force: true);
    }

    /// <summary>
    /// On a mod without option ids: something before Blue and Green goes, a set-up for Blue is made after it, and the removal is undone
    /// with the mod open or closed. Every set-up is Blue's and Green's again, and the next update writes into those options, not Red.
    /// </summary>
    private static async Task SetUpsFollowAnUndo(string root)
    {
        (string Name, Action<ModSession> Remove)[] removals =
        [
            ("option", s => s.RemoveOption(Colour(s.Project!.Meta, "Red"), deleteFiles: true)),
            ("group", s => s.RemoveGroup(s.Project!.Meta.Groups[0].Id, deleteFiles: true)),
            ("item", s => s.RemoveItemFiles("Top", [], [], [s.Project!.Meta.Groups[0].Id], null)),
        ];
        foreach (var (name, remove) in removals)
        {
            await UndoWithSetUps(root, $"{name} undone, open", remove, ids: false, open: true);
            await UndoWithSetUps(root, $"{name} undone, closed", remove, ids: false, open: false);
        }
        await UndoWithSetUps(root, "option undone, open, ids", removals[0].Remove, ids: true, open: true);
        await UndoWithSetUps(root, "option undone, closed, ids", removals[0].Remove, ids: true, open: false);
        await UndoWithSetUps(root, "option undone, open, sidecar held", removals[0].Remove, ids: false, open: true, held: true);
        await UndoWithSetUps(root, "option undone, closed, sidecar held", removals[0].Remove, ids: false, open: false, held: true);
        AnOldEntryRestoresAsBefore(root);
    }

    private static async Task UndoWithSetUps(string root, string which, Action<ModSession> remove, bool ids, bool open, bool held = false)
    {
        using var mod = ThreeColours(ids);
        var config = Path.Combine(root, "SetUpsConfig", Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(root, "SetUpsCache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cache);
        var store = new ModBackupStore(config);
        var (_, project, session) = Open(mod, HostWith(store, () => cache));
        void SetUp(string option, string gamePath, string file) => session.SetReplacement(gamePath, Colour(project.Meta, option), Path.Combine(mod.Path, "Made", file), isNew: gamePath == Late);
        SetUp("Blue", Tex, "blue.tex");
        SetUp("Green", Tex, "green.tex");
        project.Sidecar.Manipulations.Add(new ManipulationEdit { Option = Colour(project.Meta, "Green").Serialize(), Identity = "made-up", Json = "{}" });
        session.Flush();
        await Update(project, $"{which}, before");
        var (redWas, blueWas) = (Colour(project.Meta, "Red"), Colour(project.Meta, "Blue"));
        var red = Rel(project.Meta, "Red", Tex);

        remove(session);
        SetUp("Blue", Late, "late.tex");
        session.AddInto = Colour(project.Meta, "Blue");
        session.Flush();
        Require(ids == (Colour(project.Meta, "Blue") == blueWas) && store.All.Single().MovedOptions is null == ids,
            $"{which}: Blue moves up only without ids, and only then does the operation say so");
        Require(File.ReadAllText(Path.Combine(config, ModBackupStore.JournalName)).Contains(nameof(BackupEntry.MovedOptions), StringComparison.Ordinal) != ids,
            $"{which}: the journal has the field only when options moved");

        // As the next start reads the journal.
        var later = new ModBackupStore(config);
        later.Load();
        if (open)
            later.MoveInOpenMod = (_, back) => (true, session.FollowRestore(back));
        var row = HistoryEntries.ModBrowser(later.All.Single());
        var undoer = new ModBrowserUndoer(later, () => cache, new FakeReloader(), _ => { if (open) session.Flush(); }, _ => { });
        void Undo() => undoer.UndoAsync(row, null, overwrite: true, CancellationToken.None).GetAwaiter().GetResult();
        if (held)
        {
            bool refused = false;
            using (new FileStream(StudioProjectStore.PathIn(mod.Path), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Undo(); }
                catch (IOException) { refused = true; }
            }
            Require(refused, $"{which}: set-ups that can't be saved fail the undo");
            Require(!open || project.SidecarDirty && project.Sidecar.Replacements.All(r => OptionRef.Parse(r.Option) != redWas), $"{which}: an open mod has them moved, still to be saved");
            later = new ModBackupStore(config);
            later.Load();
            Require(later.All.Single().SetUpsOwed != open, $"{which}: a closed mod's are owed to the next try, also after a restart");
            if (open)
                later.MoveInOpenMod = (_, back) => (true, session.FollowRestore(back));
            undoer = new ModBrowserUndoer(later, () => cache, new FakeReloader(), _ => { if (open) session.Flush(); }, _ => { });
        }
        Undo();
        if (held)
            Undo();   // once more moves nothing twice

        if (open)
        {
            session.Flush();
            Require(session.AddInto == Colour(project.Meta, "Blue"), $"{which}: the option items are added into is still Blue ({session.AddInto})");
        }
        var after = open ? project : ModProject.Load(mod.Path);
        foreach (var (where, sidecar) in new[] { ("here", after.Sidecar), ("on disk", StudioProjectStore.Load(mod.Path)!) })
        {
            string At(string file) => string.Join(", ", sidecar.Replacements.Where(r => Path.GetFileName(r.SourcePath) == file).Select(r => after.Meta.OptionName(OptionRef.Parse(r.Option))));
            Require(At("blue.tex") == "Blue" && At("green.tex") == "Green" && At("late.tex") == "Blue"
                    && after.Meta.OptionName(OptionRef.Parse(sidecar.Manipulations.Single().Option)) == "Green",
                $"{which}: {where}, each set-up is for its own option again, one made since too ({At("blue.tex")}; {At("green.tex")}; {At("late.tex")})");
            Require(sidecar.Ledger.Files.Select(f => after.Meta.OptionName(OptionRef.Parse(f.Option))).Order().SequenceEqual(["Blue", "Green"]),
                $"{which}: {where}, and so is what was written ({string.Join(", ", sidecar.Ledger.Files.Select(f => f.Option))})");
        }

        await Update(after, which);
        byte[] Bytes(string option, string gamePath) => File.ReadAllBytes(PathNormalizer.ToDiskPath(mod.Path, Rel(after.Meta, option, gamePath)!));
        byte[] Made(string file) => File.ReadAllBytes(Path.Combine(mod.Path, "Made", file));
        Require(Bytes("Blue", Tex).SequenceEqual(Made("blue.tex")) && Bytes("Green", Tex).SequenceEqual(Made("green.tex")) && Bytes("Blue", Late).SequenceEqual(Made("late.tex")),
            $"{which}: the next update writes Blue's and Green's files into them");
        Require(Rel(after.Meta, "Red", Tex) == red && Rel(after.Meta, "Red", Late) == null && Rel(after.Meta, "Green", Late) == null
                && Bytes("Red", Tex).SequenceEqual(TextureEditScenarios.Tex(0x1450, 4, 4, 1, 1)),
            $"{which}: and nothing into Red ({Rel(after.Meta, "Red", Tex)})");
    }

    private static string? Rel(PenumbraModMeta meta, string option, string gamePath)
        => meta.TryGetFile(Colour(meta, option), gamePath, out var rel) ? rel : null;

    /// <summary>An operation recorded before the journal said which options moved: meta.json comes back, and set-ups stay where they are.</summary>
    private static void AnOldEntryRestoresAsBefore(string root)
    {
        using var mod = ThreeColours(ids: false);
        var before = mod.ReadMeta();
        var (host, store, cache) = HostWithBackups(root);
        var (_, project, session) = Open(mod, host);
        session.SetReplacement(Tex, Colour(project.Meta, "Blue"), Path.Combine(mod.Path, "Made", "blue.tex"), isNew: false);
        session.RemoveOption(Colour(project.Meta, "Red"), deleteFiles: true);
        session.Flush();
        var entry = store.All.Single();
        entry.MovedOptions = null;
        var setUp = StudioProjectStore.Load(mod.Path)!.Replacements.Single().Option;
        var result = store.Restore(entry.Id, mod.Path, cache, new FakeReloader());
        Require(result is { Restored: 2, Skipped.Count: 0, SetUpsError: null } && mod.ReadMeta() == before && mod.Exists("Colours/Red/tex_d.tex")
                && StudioProjectStore.Load(mod.Path)!.Replacements.Single().Option == setUp,
            $"an operation without the field restores its files and leaves the set-ups ({result.Restored} restored)");
    }

    /// <summary>
    /// The mod window's Remove from mod: the session tells what follows the options that moved up and that the group went, and the
    /// item leaves the window's list without another save of it.
    /// </summary>
    private static void RemovingAnItemFromAModWindow(string root)
    {
        using var mod = PartTogglesThenColours();
        var (editor, _, session) = Open(mod, HostWithBackups(root).Host);

        var blue = new OptionRef("#1", "#1");
        var blueNow = new OptionRef("#0", "#1");
        var moves = new List<IReadOnlyDictionary<OptionRef, OptionRef>>();
        var groups = new List<string>();
        session.Readdressed += (_, moved, _) => moves.Add(moved);
        session.GroupsRemoved += groups.AddRange;
        session.AddInto = blue;
        session.Selection = Target.ForRoot(ResourceGraph.OptionRootId(blue));
        Require(session.RemoveItemFiles("Top", [], [], ["#0"], null), $"the item is removed from the open mod ({session.LiveStatus?.Text})");
        Require(moves.Count == 1 && moves[0].GetValueOrDefault(blue) == blueNow && groups.SequenceEqual(["#0"]) && session.AddInto == blueNow,
            $"removing an item says which options moved up and which group went ({moves.Count} moves, {groups.Count} groups)");
        Require(session.Selection == new Target(TargetKind.Project), $"an option open at an address another took is let go of ({session.Selection})");

        var saved = new List<uint>();
        var store = new ModStore(editor, null!) { Issues = () => [], Requests = item => { saved.Add(item.Key); return null; } };
        var pack = new PortSession(null!, store);
        var top = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        pack.Items.Add(top);
        pack.Selection = new Target(TargetKind.Item, top.Key);
        pack.MarkDirty();
        pack.RemoveItem(top.Key, tell: false);
        Require(pack.Items.Count == 0 && pack.Selection == null && saved.Count == 0, $"the item leaves the mod window's list and is not saved into the mod again ({saved.Count} saves)");
        pack.Flush();
        Require(saved.Count == 0, "also by the next save");
    }
}
