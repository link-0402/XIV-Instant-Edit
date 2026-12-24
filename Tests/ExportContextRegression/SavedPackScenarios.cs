using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Modpacks saved under a name and opened again, and what was copied in a mod window pasted into the build window's modpack.</summary>
internal static class SavedPackScenarios
{
    private const string TopTex  = "chara/equipment/e6000/texture/v01_c0201e6000_top_d.tex";
    private const string LegsTex = "chara/equipment/e6000/texture/v01_c0201e6000_dwn_d.tex";
    private const string GameTex = "chara/equipment/e0100/texture/v01_c0201e0100_top_d.tex";

    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "instant-edit-saved-packs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            SavedAndOpened(Path.Combine(folder, "packs"));
            PastedFromAMod(folder);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    private static PortSession Session(StudioSettings settings)
    {
        var session = new PortSession(null!, new DraftStore(settings, () => { }));
        session.LoadedForRegression();
        session.KeepUndo();
        session.SettleUndo();
        return session;
    }

    private static void SavedAndOpened(string folder)
    {
        var saved = new SavedPacks(folder);
        Require(saved.List(out _).Count == 0 && !saved.Has("First Mod"), "saved modpacks: none before the first");

        var settings = new StudioSettings { ModVersion = "2.1", ModWebsite = "example.test", ModId = Guid.NewGuid() };
        var session = Session(settings);
        Require(!session.IsUnsaved([]), "saved modpacks: an empty modpack has nothing to lose");
        session.ModName = "First Mod";
        session.AddGroup("Colours", true);
        var option = session.AddOption(session.Groups[0], "Red")!;
        var place = PackPlace.Of(session.Groups[0].Id, option.Id);
        Require(session.Entries(place).SetSwap(null, TopTex, GameTex) == null, "saved modpacks: the first is set up");
        session.TickUndo(0);
        Require(session.IsUnsaved(saved.List(out _)), "saved modpacks: a new modpack isn't saved");
        saved.Save(session.SaveAs("First Mod"));
        var list = saved.List(out int unreadable);
        Require(list is [{ Name: "First Mod", Version: "2.1" }] && unreadable == 0 && saved.Has("first mod") && !session.IsUnsaved(list), "saved modpacks: it is listed, and is saved now");
        Require(!list[0].Draft.Contains(settings.ModId.ToString()!) && !list[0].Draft.Contains("$type"), "saved modpacks: neither the built mod's id nor type names are in the file");

        session.ResetModpack();
        session.TickUndo(0);
        session.ModName = "Second Mod";
        session.MarkDirty();
        session.TickUndo(0);
        settings.ModVersion = "1.0";
        settings.ModId = Guid.NewGuid();
        Require(session.IsUnsaved(list), "saved modpacks: another modpack isn't the saved one");
        Require(session.Open(list[0]) && session.ModName == "First Mod" && session.Groups is [{ Name: "Colours", Multi: true, Options: [{ Name: "Red" }] }]
                && session.ExtrasOf(place).Swaps is [{ GamePath: TopTex, Target: GameTex }] && settings.ModVersion == "2.1" && settings.ModId == null,
            "saved modpacks: opening one brings its options, entries and version, for a mod of its own");
        Require(!session.IsUnsaved(list), "saved modpacks: opened, it is the saved one");
        session.TickUndo(0);
        Require(session.Undo() && session.ModName == "Second Mod" && session.Groups.Count == 0, "saved modpacks: Undo brings back the modpack that was there");

        saved.Save(session.SaveAs("Second: Mod?"));
        session.ModDescription = "Changed";
        saved.Save(session.SaveAs("Second: Mod?"));
        Require(saved.List(out _) is [{ Name: "Second: Mod?" }, _], "saved modpacks: one of the same name is replaced, and any name can be saved");
        File.WriteAllText(Path.Combine(folder, "broken.json"), "{");
        File.WriteAllText(Path.Combine(folder, "newer.json"), """{ "Format": 99, "Name": "Newer", "Draft": "{}" }""");
        Require(saved.List(out unreadable).Count == 2 && unreadable == 2, "saved modpacks: files that can't be read are counted, not opened");
        Require(!session.Open(new SavedPack { Name = "Bad", Draft = "[" }) && session.ModName == "Second Mod", "saved modpacks: a broken one changes nothing");
        saved.Delete("Second: Mod?");
        Require(saved.List(out _) is [{ Name: "First Mod" }], "saved modpacks: one is deleted");
    }

    private static void PastedFromAMod(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "mod"));
        File.WriteAllBytes(Path.Combine(folder, "mod", "red.tex"), [1]);
        File.WriteAllBytes(Path.Combine(folder, "mod", "blue.tex"), [2]);
        var mod = Path.Combine(folder, "mod");
        var meta = PenumbraModMeta.Parse($$"""
            { "FileVersion": 4, "Name": "Source Mod", "Groups": [
              { "Type": "Multi", "Id": "7a0d3c52-41c5-4c0e-9d0b-6a2f3b8f1c11", "Name": "Colours", "Description": "Pick some", "Priority": 3, "DefaultSettings": 2, "Options": [
                { "Id": "7a0d3c52-41c5-4c0e-9d0b-6a2f3b8f1c12", "Name": "Red", "Files": { "{{TopTex}}": "red.tex", "{{LegsTex}}": "gone.tex" } },
                { "Id": "7a0d3c52-41c5-4c0e-9d0b-6a2f3b8f1c13", "Name": "Blue", "Priority": 1, "Files": { "{{TopTex}}": "blue.tex" }, "FileSwaps": { "{{LegsTex}}": "{{GameTex}}" } } ] },
              { "Type": "Imc", "Id": "7a0d3c52-41c5-4c0e-9d0b-6a2f3b8f1c14", "Name": "Parts", "Options": [] } ] }
            """);
        var groups = meta.Groups;
        var session = Session(new StudioSettings());

        session.ModCopy = ModPaste.CopyGroup(meta, mod, "Source Mod", groups[1].Id);
        Require(session.CopyIsGroup && session.WhyNotPaste(PackPaste.NewGroup) != null, "paste from a mod: a group without files is refused");
        session.ModCopy = ModPaste.CopyGroup(meta, mod, "Source Mod", groups[0].Id);
        Require(session.WhyNotPaste(PackPaste.NewGroup) == null && session.WhyNotPaste(PackPaste.IntoPlace(PackPlace.Default)) != null, "paste from a mod: a group goes beside the groups");
        session.Paste(PackPaste.NewGroup);
        var group = session.Groups.Single();
        Require(group is { Name: "Colours", Description: "Pick some", Multi: true, Priority: 3, Options: [{ Name: "Red", OnByDefault: false }, { Name: "Blue", OnByDefault: true, Priority: 1 }] },
            "paste from a mod: the group comes with its options and settings");
        Require(group.Options[0].Extras.Files is [{ GamePath: TopTex } red] && red.Source == Path.Combine(mod, "red.tex") && group.Options[1].Extras.Swaps.Count == 1,
            "paste from a mod: its files point into that mod, a missing one is left out");
        session.TickUndo(0);
        Require(session.Undo() && session.Groups.Count == 0 && session.Redo() && session.Groups.Count == 1, "paste from a mod: it is one Undo step");

        group = session.Groups.Single();
        session.ModCopy = ModPaste.CopyOption(meta, mod, "Source Mod", groups[0].Options[1].Ref);
        Require(session.PasteAfter(group, group.Options[0]) && group.Options.Select(o => o.Name).SequenceEqual(["Red", "Blue (copy)", "Blue"]),
            $"paste from a mod: an option goes after the one picked ({string.Join(", ", group.Options.Select(o => o.Name))})");
        session.Paste(PackPaste.IntoPlace(PackPlace.Of(group.Id, group.Options[0].Id)));
        Require(group.Options[0].Extras.Files is [{ GamePath: TopTex } blue] && blue.Source == Path.Combine(mod, "blue.tex") && group.Options[0].Extras.Swaps.Count == 1,
            "paste from a mod: pasted into an option it replaces what is at the same paths");

        session.ModCopy = ModPaste.CopyFiles(meta, mod, "Source Mod", groups[0].Options[0].Ref, [(TopTex, "red.tex")]);
        Require(session.WhyNotPaste(PackPaste.Into(group.Id)) != null && session.WhyNotPaste(PackPaste.IntoPlace(PackPlace.Default)) == null, "paste from a mod: files go into an option");
        session.Paste(PackPaste.IntoPlace(PackPlace.Default));
        Require(session.ExtrasOf(PackPlace.Default).Files.Count == 1, "paste from a mod: the default files take them");

        session.CopyOption(group, group.Options[0]);
        Require(session.ModCopy == null && session.Clip is { Option: not null } && !session.CopyIsGroup, "paste from a mod: a copy made here takes the clipboard");
    }
}
