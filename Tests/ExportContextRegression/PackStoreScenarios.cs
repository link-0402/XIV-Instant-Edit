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

    private static void ResetClears()
    {
        var settings = new StudioSettings();
        int forgotten = 0;
        var store = new DraftStore(settings, () => forgotten++);
        store.Add(1);
        store.Save([Top()], "Ring Mod", "Text");
        store.Groups.Add(new PackGroup());
        store.GetOrCreateModId();
        store.Reset([1]);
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
        store.Reset([]);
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
