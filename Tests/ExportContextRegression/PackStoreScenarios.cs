using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Unified mod builder, step 2: the builder's draft modpack is kept through <see cref="DraftStore"/> in the
/// plugin's settings, the same way it was kept before the builder session went through a store.
/// </summary>
internal static class PackStoreScenarios
{
    public static void Run()
    {
        SaveWritesItems();
        SaveCopies();
        RestoreRoundTrip();
        EffectSavedWithTheDraft();
        PartsSavedWithTheDraft();
        SnapshotsNameNoTypes();
        ResetClears();
        ModIdStable();
        HasSavedWork();
    }

    private static PortItem Top()
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { SourcePath = "top.mdl" });
        item.Materials.Add(new MaterialSetup { Name = "mt_c0101e6000_top_a" });
        return item;
    }

    private static void SaveWritesItems()
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        store.Save([Top()], "Ring Mod", "Text");
        Require(settings.ModelsByItem[1].Count == 1
                && settings.MaterialsByItem[1][0].Name == "mt_c0101e6000_top_a"
                && !settings.MetaByItem.ContainsKey(1)
                && settings.ModName == "Ring Mod" && settings.ModDescription == "Text",
            "draft store: saving writes the items' models, materials, name and description, and no empty metadata");
    }

    private static void SaveCopies()
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        var item = Top();
        store.Save([item], "Ring Mod", string.Empty);
        item.Models[0].SourcePath = "changed.mdl";
        Require(settings.ModelsByItem[1][0].SourcePath == "top.mdl",
            "draft store: what was saved is a copy, so later edits are kept only by the next save");
    }

    private static void RestoreRoundTrip()
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        var item = Top();
        store.Save([item], "Ring Mod", string.Empty);
        var back = store.Restore(item.Subject, out var unused);
        Require(back.Models.Count == 1 && back.Models[0].SourcePath == "top.mdl"
                && back.Materials.Count == 1 && back.Materials[0].Name == "mt_c0101e6000_top_a" && unused.Count == 0,
            "draft store: an item read back has the models and materials it was saved with");
    }

    /// <summary>An item's effect is part of its set-up: saved as a copy, and back from the settings as the plugin's configuration is saved and loaded.</summary>
    private static void EffectSavedWithTheDraft()
    {
        const string texture = "vfx/test/texture/glow_t.atex";
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        var top = new PortItem(Top().Subject);   // an effect alone: no model, no material
        var library = new ItemEffectSetup { File = @"C:\made\up\glow.avfx", Label = "Glow" };
        library.Files[texture] = @"C:\made\up\glow_t.atex";
        top.Meta.Effect = library;
        var ring = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 9, Name = "Ring", ModelId = 6100, Slot = EquipSlot.RingRight }));
        ring.Meta.Effect = new ItemEffectSetup { GamePath = "vfx/test/eff/glow.avfx" };
        store.Save([top, ring], "Ring Mod", string.Empty);
        Require(settings.MetaByItem.GetValueOrDefault(1u)?.Effect is { } kept && !ReferenceEquals(kept, library) && store.HasSavedWork(1) && store.HasSavedSetup(9),
            "draft store: an item's effect is saved with its set-up, as a copy, and counts as saved work");

        var how = new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects, TypeNameAssemblyFormatHandling = Newtonsoft.Json.TypeNameAssemblyFormatHandling.Simple,
        };
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(settings, how), how)!;
        var back = new DraftStore(loaded, () => { });
        var effect = back.Restore(top.Subject, out _).Meta.Effect;
        Require(effect is { File: @"C:\made\up\glow.avfx", GamePath: "", Label: "Glow", Number: 0 } && effect.Files.Count == 1
                && effect.Files.GetValueOrDefault(texture) == @"C:\made\up\glow_t.atex",
            $"draft store: an effect file comes back from the saved settings with its name and the files it needs ({effect?.File}, {effect?.Files.Count})");
        Require(back.Restore(ring.Subject, out _).Meta.Effect is { GamePath: "vfx/test/eff/glow.avfx", File: "", Files.Count: 0 },
            "draft store: and a game effect with its game path");
    }

    /// <summary>An item whose only set-up is its Parts group's keeps it through a save and a reload of the settings.</summary>
    private static void PartsSavedWithTheDraft()
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        var top = new PortItem(Top().Subject);
        var setup = new PartToggleSetup { Name = "Layers", Parts = { ["c"] = new PartSetup { Name = "Jacket", Off = true } } };
        top.Meta.Parts = setup;
        store.Save([top], "Ring Mod", string.Empty);
        Require(!top.Meta.IsEmpty && settings.MetaByItem.GetValueOrDefault(1u)?.Parts is { } kept && !ReferenceEquals(kept, setup) && store.HasSavedSetup(1),
            "draft store: an item's Parts set-up alone is a set-up, saved as a copy");

        var how = new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects, TypeNameAssemblyFormatHandling = Newtonsoft.Json.TypeNameAssemblyFormatHandling.Simple,
        };
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(settings, how), how)!;
        var parts = new DraftStore(loaded, () => { }).Restore(top.Subject, out _).Meta.Parts;
        Require(parts is { LeftOut: false, Name: "Layers", Parts.Count: 1 } && parts.Parts.GetValueOrDefault("c") is { Name: "Jacket", Off: true },
            $"draft store: the Parts set-up comes back from the saved settings ({parts?.Name}, {parts?.Parts.Count})");

        top.Meta.Parts = new PartToggleSetup { LeftOut = true };
        store.Save([top], "Ring Mod", string.Empty);
        Require(settings.MetaByItem.GetValueOrDefault(1u)?.Parts is { LeftOut: true }, "draft store: and so does a group left out");
    }

    /// <summary>
    /// A snapshot names no .NET types: after the plugin is reloaded in a running game they can resolve to its unloaded copy, and
    /// then Undo, Redo and opening a saved modpack threw.
    /// </summary>
    private static void SnapshotsNameNoTypes()
    {
        var store = new DraftStore(new StudioSettings(), () => { });
        store.Add(1);
        store.Groups.Add(new PackGroup { Name = "Colour", Options = { new PackOption { Name = "Red" } } });
        var taken = store.Snapshot([Top()], "Ring Mod", "Text");
        var opened = store.FromFile(store.SnapshotForFile([Top()], "Ring Mod", "Text"));
        Require(!taken.Contains("$type", StringComparison.Ordinal) && !opened.Contains("$type", StringComparison.Ordinal),
            "draft store: neither an undo snapshot nor an opened modpack names .NET types");
        store.Reset();
        store.Apply(taken);
        Require(store.Keys is [1] && store.Groups is [{ Name: "Colour", Options: [{ Name: "Red" }] }] && store.Restore(Top().Subject, out _).Models is [{ SourcePath: "top.mdl" }],
            "draft store: and it puts the items, groups and set-ups back");
    }

    private static void ResetClears()
    {
        var settings = new StudioSettings();
        int forgotten = 0;
        var store = new DraftStore(settings, () => forgotten++);
        store.Add(1);
        store.Save([Top()], "Ring Mod", "Text");
        store.Groups.Add(new PackGroup());
        store.GetOrCreateModId();
        settings.MaterialsByItem[2] = [new MaterialSetup { Name = "mt_c0101e6001_top_a" }];
        settings.MetaByItem[3] = new ItemMeta { EqpEntry = 5 };
        store.Reset();
        Require(settings.MaterialsByItem.Count == 0 && settings.MetaByItem.Count == 0, "draft store: starting over clears the set-ups kept of removed items too");
        Require(store.Keys.Count == 0
                && !settings.ModelsByItem.ContainsKey(1) && !settings.MaterialsByItem.ContainsKey(1)
                && store.Groups.Count == 0 && settings.ModName.Length == 0 && settings.ModDescription.Length == 0
                && settings.ModId == null && forgotten == 1,
            "draft store: starting over clears the items, their set-ups, the groups, the name and the mod id, and forgets the last build");
    }

    private static void ModIdStable()
    {
        var store = new DraftStore(new StudioSettings(), () => { });
        var first = store.GetOrCreateModId();
        var again = store.GetOrCreateModId();
        store.Reset();
        var next = store.GetOrCreateModId();
        Require(first == again && next != first,
            "draft store: the mod id stays the same until the modpack starts over");
    }

    private static void HasSavedWork()
    {
        var store = new DraftStore(new StudioSettings(), () => { });
        bool before = store.HasSavedWork(1);
        store.Save([Top()], "Ring Mod", string.Empty);
        Require(!before && store.HasSavedWork(1),
            "draft store: an item has saved work once a set-up with a model file was saved");
    }
}
