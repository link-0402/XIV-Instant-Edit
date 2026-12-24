using InstantEdit.Services.History;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The edits of a mod's groups and options in its own window: each is one save history row that undoes it, several writes of one action
/// (<see cref="ModProject.OneChange"/>) are one row, and what Undo in the window takes back (<see cref="ModUndo"/>).
/// </summary>
internal static partial class ModWindowRemovalScenarios
{
    private static void RunSettings(string root)
    {
        EachEditIsUndone(root);
        DetailsAreUndone(root);
        OneActionIsOneRow(root);
        OnlyWhatShowsOnARedrawAsksForOne(root);
        EntriesFollowAChangeMadeInPenumbra(root);
        AGamePathMovesInEveryOptionSharingTheFile(root);
        AnEditGoesThroughWithoutABackup(root);
        UndoPicksTheNewestChange();
        AddressChangesAddUp();
    }

    private static void EachEditIsUndone(string root)
    {
        void Case(string which, Func<ModSession, bool> edit, Func<PenumbraModMeta, bool> check)
        {
            using var mod = SharedColours();
            var window = new Window(mod, root);
            Require(edit(window.Session) && check(PenumbraModMeta.Load(mod.Path)), $"{which}: it is in meta.json");
            Require(window.Rows.Count == 1 && window.Files == "meta.json", $"{which}: one save history row ({window.Rows.Count}, {window.Files})");
            window.Undo(which);
        }

        Case("renamed option", s => { s.RenameOption(Red, "Crimson"); return true; }, m => m.OptionName(Red) == "Crimson");
        Case("option description", s => { s.SetOptionDescription(Red, "Bright"); return true; }, m => m.OptionDescription(Red) == "Bright");
        Case("renamed group", s => { s.RenameGroup(Colours, "Dyes"); return true; }, m => m.Groups[0].Name == "Dyes");
        Case("group description", s => { s.SetGroupDescription(Colours, "Pick one"); return true; }, m => m.GroupDescription(Colours) == "Pick one");
        Case("group priority", s => { s.SetGroupPriority(Colours, 4); return true; }, m => m.GroupPriority(Colours) == 4);
        Case("group page", s => { s.SetGroupPage(Colours, 2); return true; }, m => m.GroupPage(Colours) == 2);
        Case("option priority", s => { s.SetOptionPriority(Blue, 3); return true; }, m => m.OptionPriority(Blue) == 3);
        Case("selection type", s => s.SetGroupType(Colours, ModGroupType.Multi), m => m.Groups[0].Type == ModGroupType.Multi);
        Case("default pick", s => s.SetOptionDefault(Colours, 1, true), m => m.IsOptionDefault(m.Groups[0], 1) && !m.IsOptionDefault(m.Groups[0], 0));
        Case("reordered option", s => s.MoveOption(Red, 1), m => m.Groups[0].Options.Select(o => o.Name).SequenceEqual(["Blue", "Red"]));
        Case("new group", s => s.AddGroup("Extras", ModGroupType.Multi) != null, m => m.Groups.Count == 2);
        Case("new options", s => s.MakeOptions(Colours, null, ["Green", "Black"])?.Count == 2, m => m.Groups[0].Options.Count == 4);
        Case("game path", s => s.ChangeGamePath(Red, Norm, Norm.Replace("e0001_top", "e0002_top"), @"Colours\Red\tex_n.tex"),
            m => m.FilesOf(Red).All(f => f.GamePath != Norm));

        var free = Norm.Replace("e0001_top", "e0003_top");
        Case("file swap", s => s.Entries(Red).SetSwap(null, free, Norm) == null && s.Entries(Red).Read().Single().Kind == PlaceEntryKind.Swap,
            m => m.SwapsOf(Red).Single().Target == Norm);
        Case("metadata entry", s =>
        {
            var eqp = MetaEntryForm.New(InstantEdit.Studio.Services.Check.MetaType.Eqp);
            MetaEntryForm.SetItem(eqp, 6000, 1);
            return s.Entries(Red).SetMetadata(null, eqp) == null && s.Entries(Red).SetMetadata(null, eqp) != null;
        }, m => m.Manipulations(Red).Count() == 1);

        using var taken = SharedColours();
        var refusing = new Window(taken, root);
        Require(refusing.Session.Entries(Red).SetSwap(null, Norm, free) != null && refusing.Rows.Count == 0, "a file swap where the option has a file is refused");

        using var same = SharedColours();
        var idle = new Window(same, root);
        idle.Session.RenameOption(Red, "Red");
        Require(!idle.Session.SetOptionDefault(Colours, 0, true) && !idle.Session.SetOptionDefault(Colours, 0, false) && idle.Rows.Count == 0,
            "an edit that changes nothing makes no row, and a pick-one group's default can't be turned off");
    }

    private static void DetailsAreUndone(string root)
    {
        using var mod = SharedColours();
        var window = new Window(mod, root);
        window.Session.EditMeta(m => m.Author = "Somebody", "Author");
        window.Session.Flush();
        Require(PenumbraModMeta.Load(mod.Path).Author == "Somebody" && window.Rows.Count == 1, $"mod details: saved as one row ({window.Rows.Count})");
        window.Undo("mod details");
    }

    /// <summary>Let win on a mod without ids moves a group and raises its priority: one row, whose undo moves the set-ups back too.</summary>
    private static void OneActionIsOneRow(string root)
    {
        using var mod = new TestModFolder()
            .Meta("""
            { "FileVersion": 4, "Name": "Order Mod",
              "Groups": [
                { "Name": "Colour", "Type": "Single", "Options": [ { "Name": "Red" }, { "Name": "Blue" } ] },
                { "Name": "Size",   "Type": "Single", "Options": [ { "Name": "Small" } ] },
                { "Name": "Extras", "Type": "Single", "Priority": 5, "Options": [ { "Name": "Shine" } ] }
              ] }
            """);
        var sidecar = new StudioProject();
        sidecar.AddedItems.Add(new AddedItem { Key = 9, Name = "Hat", Option = "#0/#1" });
        StudioProjectStore.Save(mod.Path, sidecar);

        var (host, store, cache) = HostWithBackups(root);
        var rows = new List<HistoryEntry>();
        store.Recorded += entry => rows.Add(HistoryEntries.ModBrowser(entry));
        var (_, project, session) = Open(mod, host);
        store.MoveInOpenMod = (_, back) => (true, session.FollowRestore(back));
        var before = mod.ReadMeta();

        Require(session.LetWin(new OptionRef("#0", "#1"), new OptionRef("#2", "#0"))
                && project.Meta.Groups.Select(g => g.Name).SequenceEqual(["Size", "Extras", "Colour"]) && project.Meta.GroupPriority("#2") == 5
                && project.Sidecar.AddedItems.Single().Option == "#2/#1",
            $"let win: the group goes last with the higher priority, its set-up along ({project.Sidecar.AddedItems.Single().Option})");
        Require(rows.Count == 1, $"let win: two moves and a priority are one row ({string.Join(", ", rows.Select(r => r.Label))})");
        new ModBrowserUndoer(store, () => cache, new FakeReloader(), _ => session.Flush(), _ => { })
            .UndoAsync(rows[0], null, overwrite: true, CancellationToken.None).GetAwaiter().GetResult();
        Require(mod.ReadMeta() == before && project.Sidecar.AddedItems.Single().Option == "#0/#1",
            $"let win: undone, the order, the priority and the set-up are as they were ({project.Sidecar.AddedItems.Single().Option})");
    }

    /// <summary>
    /// An edit of a model, a swap of one or a metadata entry redraws the character, and so does another option's model winning; a gear texture,
    /// a name or an option that is off doesn't.
    /// </summary>
    private static void OnlyWhatShowsOnARedrawAsksForOne(string root)
    {
        const string model = "chara/equipment/e0001/model/c0201e0001_top.mdl";
        const string other = "chara/equipment/e0002/model/c0201e0002_top.mdl";
        var extras = new OptionRef("3d0c9b52-71fe-4a86-8d15-c2e96b0f4b01", "3d0c9b52-71fe-4a86-8d15-c2e96b0f4b02");
        var plain = new OptionRef("3d0c9b52-71fe-4a86-8d15-c2e96b0f4c01", "3d0c9b52-71fe-4a86-8d15-c2e96b0f4c02");
        using var mod = new TestModFolder().Meta($$"""
            { "FileVersion": 4, "Name": "Colours Mod",
              "Groups": [
                { "Id": "{{Colours}}", "Name": "Colours", "Type": "Single", "Options": [
                  { "Id": "{{Red.Option}}",  "Name": "Red",  "Files": { "{{model}}": "red.mdl" } },
                  { "Id": "{{Blue.Option}}", "Name": "Blue", "Files": { "{{Tex}}": "blue.tex" } } ] },
                { "Id": "{{extras.Group}}", "Name": "Extras", "Type": "Single", "Options": [
                  { "Id": "{{extras.Option}}", "Name": "Shine", "Files": { "{{model}}": "shine.mdl" } } ] },
                { "Id": "{{plain.Group}}", "Name": "Plain", "Type": "Single", "Options": [ { "Id": "{{plain.Option}}", "Name": "None" } ] }
              ] }
            """);
        var window = new Window(mod, root);
        var (project, session) = (window.Project, window.Session);
        void Case(string which, bool redraws, Func<bool> edit)
        {
            var before = mod.ReadMeta();
            Require(edit() && mod.ReadMeta() != before, $"redraw: {which} is written");
            Require(project.TakeRedraw() == redraws, $"redraw: {which} {(redraws ? "asks for one" : "asks for none")}");
        }
        JObject Eqp(long value)
        {
            var eqp = MetaEntryForm.New(InstantEdit.Studio.Services.Check.MetaType.Eqp);
            MetaEntryForm.SetValue(eqp, value);
            return eqp;
        }

        Case("a new name", false, () => { session.RenameOption(Red, "Crimson"); return true; });
        Case("a description", false, () => { session.SetOptionDescription(Red, "Bright"); return true; });
        Case("a swap of a gear texture", false, () => session.Entries(Red).SetSwap(null, Norm, Tex) == null);
        Case("a swap of a model", true, () => session.Entries(Blue).SetSwap(null, model, other) == null);
        Case("that swap removed", true, () => { session.Entries(Blue).Remove(session.Entries(Blue).Read().Single()); return true; });
        Case("a metadata entry", true, () => session.Entries(Red).SetMetadata(null, Eqp(1)) == null);
        var key = PenumbraModMeta.IdentityOf(Eqp(1));
        Case("its value", true, () => session.Entries(Red).SetMetadata(key, Eqp(2)) == null);
        Case("a group without files moving", false, () => session.MoveGroup(plain.Group, -1));
        Case("options of a pick-one group moving", false, () => session.MoveOption(Red, 1));
        Case("another option's model winning", true, () => session.LetWin(Red, extras));

        project.IsOn = option => option.IsDefault || option == Red;
        Case("a model swap in an option that is off", false, () => session.Entries(Blue).SetSwap(null, model, other) == null);
        Case("a metadata entry in the option that is on", true, () => session.Entries(Red).SetMetadata(key, Eqp(3)) == null);
        project.IsOn = _ => false;
        Case("a metadata entry in a mod that is off", false, () => session.Entries(Red).SetMetadata(key, Eqp(4)) == null);
        project.IsOn = _ => null;
        Case("one where that isn't known", true, () => session.Entries(Red).SetMetadata(key, Eqp(5)) == null);

        project.EditStructure(meta => meta.SetFile(Red, model, "same.mdl"), looksSame: true);
        Require(!project.TakeRedraw(), "redraw: a clean-up that points at the same file elsewhere asks for none");
    }

    /// <summary>An entry added in Penumbra is in the list of a mod nothing was edited in yet.</summary>
    private static void EntriesFollowAChangeMadeInPenumbra(string root)
    {
        using var mod = SharedColours();
        var window = new Window(mod, root);
        var place = window.Session.Entries(Red);
        int read = place.Revision;
        var elsewhere = PenumbraModMeta.Load(mod.Path);
        elsewhere.SetSwap(Red, Norm.Replace("e0001_top", "e0003_top"), Norm);
        elsewhere.Save(mod.Path, backupFirst: false);
        Require(window.Project.RefreshFromDisk() && place.Revision != read && place.Read().Single().Kind == PlaceEntryKind.Swap,
            "entries: a swap added in Penumbra makes the list read again");
    }

    /// <summary>A file two options have at one game path moves in both as one row, or in neither.</summary>
    private static void AGamePathMovesInEveryOptionSharingTheFile(string root)
    {
        const string which = "shared game path";
        const string both = @"Colours\Both\tex_d.tex";
        var to = Tex.Replace("e0001_top", "e0002_top");
        using var mod = SharedColours();
        var window = new Window(mod, root);
        var sharing = NodeActions.OptionsWith(window.Project.Meta, Tex, "colours/both/tex_d.tex");
        Require(sharing.SequenceEqual([Red, Blue]) && NodeActions.OptionsWith(window.Project.Meta, Norm, @"Colours\Red\tex_n.tex").SequenceEqual([Red])
                && NodeActions.OptionsWith(window.Project.Meta, Tex, "other.tex").Count == 0,
            $"{which}: the options with the same file at the same path are found ({sharing.Count})");
        Require(window.Session.ChangeGamePath(sharing, Tex, to, both), $"{which}: it moves in both");
        var saved = PenumbraModMeta.Load(mod.Path);
        Require(sharing.All(o => saved.TryGetFile(o, to, out var rel) && PathNormalizer.SameRel(rel, both) && !saved.TryGetFile(o, Tex, out _)),
            $"{which}: each option has the same file at the new path");
        Require(window.Rows.Count == 1 && window.Files == "meta.json", $"{which}: one save history row ({window.Rows.Count}, {window.Files})");
        window.Undo(which);

        using var refused = SharedColours();
        var before = refused.ReadMeta();
        var blocked = new Window(refused, root);
        Require(!blocked.Session.ChangeGamePath([Blue, Red], Tex, Norm, both) && refused.ReadMeta() == before && blocked.Rows.Count == 0
                && blocked.Session.LiveStatus?.Severity == Severity.Warning,
            $"{which}: when Red has a file there already, Blue's path stays too");
    }

    private static void AnEditGoesThroughWithoutABackup(string root)
    {
        using var mod = SharedColours();
        var (store, _) = RemovalBackups(root);
        var (_, _, session) = Open(mod, HostWith(store, () => throw new IOException("made-up")));
        session.RenameOption(Red, "Crimson");
        Require(PenumbraModMeta.Load(mod.Path).OptionName(Red) == "Crimson" && store.All.Count == 0 && session.LiveStatus?.Severity == Severity.Warning,
            $"no cache folder: a rename still saves, and says it can't be undone ({session.LiveStatus?.Text})");
    }

    private static void UndoPicksTheNewestChange()
    {
        var opened = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        HistoryEntry Row(string label, int minutes, string mod = "Hat Mod", HistoryState state = HistoryState.Done, HistorySource source = HistorySource.ModBrowser,
            Guid? stable = null) => new()
        {
            Label = label, ModDirectory = mod, At = opened.AddMinutes(minutes), State = state, Source = source,
            Files = [new HistoryFile { ModDirectory = mod, RelativePath = "meta.json", ModStableId = stable }],
        };
        string? Newest(params HistoryEntry[] rows) => ModUndo.Newest(rows, "Hat Mod", id, opened)?.Label;

        Require(Newest(Row("a", 1), Row("b", 3), Row("c", 2)) == "b", "window undo: the newest change goes first");
        Require(Newest(Row("a", 1), Row("b", 3, state: HistoryState.Undone)) == "a", "window undo: after one is undone, the one before it");
        Require(Newest(Row("a", -1), Row("b", 3, mod: "Coat Mod"), Row("c", 4, source: HistorySource.TextureSession)) == null,
            "window undo: not one from before the window opened, of another mod, or made elsewhere");
        Require(Newest(Row("a", 1, mod: "Old Name", stable: id)) == "a", "window undo: a mod whose folder was renamed is known by its id");
    }

    private static void AddressChangesAddUp()
    {
        OptionRef At(int option) => new("#0", $"#{option}");
        var first = new Dictionary<OptionRef, OptionRef> { [At(0)] = At(1), [At(1)] = At(0) };
        var then = new Dictionary<OptionRef, OptionRef> { [At(1)] = At(2), [At(2)] = At(1) };
        var both = OptionMove.Then(first, then);
        Require(both.Count == 3 && both[At(0)] == At(2) && both[At(1)] == At(0) && both[At(2)] == At(1),
            $"address changes: two steps add up to where each option went ({string.Join(", ", both.Select(p => $"{p.Key}>{p.Value}"))})");
        Require(OptionMove.Then(first, first).Count == 0, "address changes: there and back is no change");
    }
}
