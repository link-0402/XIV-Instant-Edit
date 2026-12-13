using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Parts groups as the build window and the mod windows show them (<see cref="PartsGroupViews"/>): one per gear model
/// with its slot's tags, worked out as a build makes them; the user's edits, written normalised to every item of the
/// model; and the set-up an item builds with (<see cref="PortSession.PartsSetup"/>).
/// </summary>
internal static class PartsGroupScenarios
{
    private static readonly RaceGender HyurM = new(PlayerRace.Midlander, PlayerGender.Male);

    private static readonly GearSubject Top     = Gear(1, "Top", 6000, EquipSlot.Body);
    private static readonly GearSubject DyedTop = Gear(7, "Dyed Top", 6000, EquipSlot.Body);
    private static readonly GearSubject Coat    = Gear(8, "Top", 6001, EquipSlot.Body);
    private static readonly GearSubject Ring    = Gear(9, "Ring", 6100, EquipSlot.RingRight);

    private static readonly string[] TopTags = ["atr_tv_c", "atr_tv_a", "atr_nv_b", "atr_top"];

    public static void Run()
    {
        ViewsOfTheModels();
        RefusedAndLeftOut();
        EditsReachEveryItem();
        NameRefusals();
        TheSetupAnItemBuildsWith();
        UpsertCarriesDefaultsById();
        OneNameForEveryItem();
        RefusedSave();
    }

    private static GearSubject Gear(uint key, string name, ushort model, EquipSlot slot)
        => new(new GameDataService.GameItem { RowId = key, Name = name, ModelId = model, Slot = slot });

    private static PortItem Item(GearSubject subject)
    {
        var item = new PortItem(subject);
        item.Models.Add(new RaceModelEntry { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = $@"C:\made\up\{subject.Key}.mdl" });
        return item;
    }

    /// <summary>A gear item's request as <c>PortSession.ItemRequest</c> makes it, as far as its Parts group goes.</summary>
    private static ItemBuildRequest Request(PortItem item, IReadOnlyCollection<string> tags, bool materials = false, string place = PackPlace.Default,
        PartToggleSetup? parts = null) => new()
    {
        Option             = place,
        Subject            = item.Subject,
        Models             = item.Models.Select(m => m.Clone()).ToList(),
        Materials          = materials ? [new MaterialSetup { Name = "mt_c0101e6000_top_a" }] : [],
        ModelMaterialSlots = [],
        NativeRaces        = [HyurM],
        ImcOverrides       = [Variant(1), Variant(2)],
        PartAttributes     = tags,
        Parts              = parts ?? item.Meta.Parts,
    };

    private static ModImcOverride Variant(byte variant) => new()
    {
        Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
    };

    private static string Json(PartToggleSetup? setup) => Newtonsoft.Json.JsonConvert.SerializeObject(setup);

    /// <summary>
    /// A session item's request as <c>PortSession.ItemRequest</c> makes it for a save: its place, the set-up it builds with and the
    /// item its model's group is named after; the top's tags on a model of its own.
    /// </summary>
    private static ItemBuildRequest SessionRequest(PortSession session, PortItem item, bool materials = false)
    {
        var tags = item.Models.Any(m => !m.UseDummy) ? TopTags : Array.Empty<string>();
        var request = Request(item, tags, materials, item.Meta.Option ?? PackPlace.Default, session.PartsSetup(item));
        request.PartsItemName = session.PartsNamedAfter(item);
        return request;
    }

    /// <summary>What a save compiles, with the default files and one option the mod has.</summary>
    private static LiveCompileInputs Inputs(IReadOnlyDictionary<uint, string>? own = null) => new()
    {
        OptionOf    = place => place == PackPlace.Default ? OptionRef.Default : place == null ? null : new OptionRef("#0", "#0"),
        PresetPath  = _ => null,
        PartToggles = own ?? new Dictionary<uint, string>(),
    };

    private static void ViewsOfTheModels()
    {
        var top = Item(Top);
        var dyed = Item(DyedTop);
        var coat = Item(Coat);
        var ring = Item(Ring);
        var noModel = new PortItem(Gear(10, "Bare Top", 6002, EquipSlot.Body));
        var requests = new[]
        {
            Request(top, TopTags), Request(ring, ["atr_tv_a"]), Request(dyed, ["atr_tv_a"]), Request(coat, ["atr_tv_b"]), Request(noModel, ["atr_tv_a"]),
        };
        var views = PartsGroupViews.Build(requests, ["Mesh"], _ => false);
        Require(views.Count == 2 && views[0].Items.SequenceEqual([1u, 7u]) && views[1].Items.SequenceEqual([8u]),
            $"parts views: two items of one model share one view, in item order; a model without its slot's tags or without a model has none ({views.Count})");

        var view = views[0];
        Require(view is { Slot: EquipSlot.Body, SetId: 6000, ItemName: "Top", Name: "Top Parts", DefaultName: "Top Parts", LeftOut: false, Problem: PartsProblem.None }
                && view.Id == PartToggleGroups.IdFor(EquipSlot.Body, 6000) && view.OtherSlotTags.SequenceEqual(["atr_nv_b"]) && view.ItemsInOption.Count == 0,
            "parts views: the view names the group, its id and the other slot's tags");
        Require(view.Parts.SequenceEqual([new PartView('a', "atr_tv_a", "A", true), new PartView('c', "atr_tv_c", "C", true)]),
            $"parts views: one part per letter of the model's items, named after it and on ({string.Join(", ", view.Parts)})");
        Require(views[1] is { Name: "Top Parts (2)", DefaultName: "Top Parts (2)" },
            $"parts views: a second model of the same name is numbered, as a build names it ({views[1].Name})");

        var taken = PartsGroupViews.Build(requests, ["top parts"], _ => false);
        Require(taken[0] is { Name: "Top Parts (2)", DefaultName: "Top Parts (2)" } && taken[1].Name == "Top Parts (3)",
            "parts views: a name another group of the mod has is numbered");

        var tags = PartsGroupViews.TagsOf(requests[0]);
        var ringTags = PartsGroupViews.TagsOf(requests[1]);
        Require(tags.Letters.SequenceEqual(['a', 'c']) && tags.OtherSlot.SequenceEqual([("atr_nv_b", "atr_tv_b")])
                && ringTags.Letters.Count == 0 && ringTags.OtherSlot.SequenceEqual([("atr_tv_a", "atr_rv_a")]),
            "parts views: an item's tags, and another slot's with the name each needs on this one");
    }

    private static void RefusedAndLeftOut()
    {
        var top = Item(Top);
        var dyed = Item(DyedTop);
        var inOption = PartsGroupViews.Build([Request(top, TopTags), Request(dyed, ["atr_tv_a"], materials: true, place: "g/o")], [], r => r.Option != PackPlace.Default);
        Require(inOption.SingleOrDefault() is { Problem: PartsProblem.InOption, LeftOut: false, Parts.Count: 2 } view && view.ItemsInOption.SequenceEqual([7u]),
            "parts views: a group held back by an item in an option names that item, and still lists its parts");

        var leftOut = PartsGroupViews.Build([Request(top, TopTags, parts: new PartToggleSetup { LeftOut = true }), Request(dyed, ["atr_tv_a"], materials: true, place: "g/o")],
            [], r => r.Option != PackPlace.Default);
        Require(leftOut.SingleOrDefault() is { LeftOut: true, Problem: PartsProblem.None, Parts.Count: 2, ItemsInOption.Count: 0 },
            "parts views: a group left out has no problem, and still lists its parts");
    }

    private static void EditsReachEveryItem()
    {
        var top = Item(Top);
        var dyed = Item(DyedTop);
        PortItem[] items = [top, dyed];
        PartsGroupView View() => PartsGroupViews.Build([Request(top, TopTags), Request(dyed, ["atr_tv_a"])], [], _ => false)[0];

        PartsGroupViews.SetPartOn(items, View(), 'c', false);
        Require(top.Meta.Parts is { Name: "", LeftOut: false } setup && setup.Parts.Count == 1 && setup.Parts["c"] is { Off: true, Name: "" }
                && dyed.Meta.Parts != null && !ReferenceEquals(dyed.Meta.Parts, top.Meta.Parts) && Json(dyed.Meta.Parts) == Json(top.Meta.Parts),
            "parts edits: a part switched off is written to every item of the model, each its own copy");
        Require(View().Parts.Select(p => p.On).SequenceEqual([true, false]), "parts edits: the view shows it off");

        Require(PartsGroupViews.SetPartName(items, View(), 'a', " Jacket "), "parts edits: a part is named");
        Require(View().Parts.Select(p => p.Name).SequenceEqual(["Jacket", "C"]) && dyed.Meta.Parts?.Parts["a"].Name == "Jacket",
            "parts edits: trimmed, on every item");

        var before = Json(top.Meta.Parts);
        Require(!PartsGroupViews.SetPartName(items, View(), 'c', "jacket") && !PartsGroupViews.SetPartName(items, View(), 'a', "c")
                && Json(top.Meta.Parts) == before && Json(dyed.Meta.Parts) == before,
            "parts edits: a name another part shows, its letter included, is refused and nothing changes");

        Require(PartsGroupViews.SetName(items, View(), " Layers ", [], [View()]) && top.Meta.Parts?.Name == "Layers" && dyed.Meta.Parts?.Name == "Layers"
                && View().Name == "Layers",
            "parts edits: the group is named, on every item");
        Require(PartsGroupViews.SetName(items, View(), "Layers", [], [View()]), "parts edits: its own name is no clash");
        PartsGroupViews.SetName(items, View(), "Top Parts", [], [View()]);
        Require(top.Meta.Parts?.Name == "" && View().Name == "Top Parts", "parts edits: the default name is kept as none");

        // Back to every default: no set-up left.
        PartsGroupViews.SetPartOn(items, View(), 'c', true);
        PartsGroupViews.SetPartName(items, View(), 'a', "");
        Require(top.Meta.Parts == null && dyed.Meta.Parts == null, "parts edits: a set-up back at its defaults is none");

        PartsGroupViews.SetLeftOut(items, View(), true);
        Require(top.Meta.Parts is { LeftOut: true, Name: "", Parts.Count: 0 } && dyed.Meta.Parts is { LeftOut: true } && View().LeftOut,
            "parts edits: a group left out, on every item");
        PartsGroupViews.SetLeftOut(items, View(), false);
        Require(top.Meta.Parts == null && dyed.Meta.Parts == null, "parts edits: made again, nothing is left");
    }

    private static void NameRefusals()
    {
        var top = Item(Top);
        var coat = Item(Coat);
        List<PartsGroupView> Views() => PartsGroupViews.Build([Request(top, TopTags), Request(coat, ["atr_tv_b"])], ["Mesh"], _ => false);
        var views = Views();
        Require(!PartsGroupViews.SetName([top], views[0], "mesh", ["Mesh"], views) && top.Meta.Parts == null,
            "parts edits: a name another group of the mod has is refused");
        Require(!PartsGroupViews.SetName([top], views[0], "TOP PARTS (2)", ["Mesh"], views) && top.Meta.Parts == null,
            "parts edits: so is another Parts group's");
        Require(PartsGroupViews.SetName([coat], views[1], "Coat", ["Mesh"], views) && Views()[1].Name == "Coat",
            "parts edits: another name is taken");
    }

    private static void TheSetupAnItemBuildsWith()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var top = Item(Top);
        var dyed = Item(DyedTop);
        var coat = Item(Coat);
        var setup = new PartToggleSetup { Name = "Layers" };
        top.Meta.Parts = setup;
        session.Items.AddRange([top, dyed, coat]);
        Require(ReferenceEquals(session.PartsSetup(dyed), setup) && ReferenceEquals(session.PartsSetup(top), setup) && session.PartsSetup(coat) == null,
            "parts set-up: an item without one of its own builds with another item of its model's");
        Require(session.PartsSetup(Item(DyedTop)) == null, "parts set-up: what the mod has of an item, as read, stands on its own");
        var own = new PartToggleSetup { LeftOut = true };
        dyed.Meta.Parts = own;
        Require(ReferenceEquals(session.PartsSetup(dyed), own), "parts set-up: an item's own wins");
    }

    /// <summary>
    /// Every item of one model names the Parts group after one item: the first of the model with a model of its own. The view, the
    /// edits and the save of each item give the group that name, also for an item of the model added later.
    /// </summary>
    private static void OneNameForEveryItem()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.PartsRequestForRegression = item => SessionRequest(session, item);
        var bare = new PortItem(Gear(12, "Bare Top", 6000, EquipSlot.Body));
        bare.Models.Add(new RaceModelEntry { Race = HyurM.Race, Gender = HyurM.Gender, UseDummy = true });
        var top = Item(Top);
        var dyed = Item(DyedTop);
        session.Items.AddRange([bare, top, dyed]);
        Require(PartToggleGroups.NamingItem(session.Items, EquipSlot.Body, 6000) == top && session.PartsNamedAfter(dyed) == "Top"
                && session.PartsNamedAfter(bare) == "Top" && session.PartsNamedAfter(Item(Coat)) == "Top"
                && PartToggleGroups.NamingItem([bare], EquipSlot.Body, 6000) == bare && PartToggleGroups.NamingItem([bare], EquipSlot.Legs, 6000) == null,
            "parts naming: a model's group is named after its first item with a model of its own, else its first item");

        var view = session.PartsGroups().Single();
        PartsGroupViews.SetPartOn(session.PartsItems(view), view, 'c', false);
        Require(view is { ItemName: "Top", Name: "Top Parts" } && Json(top.Meta.Parts) == Json(dyed.Meta.Parts) && top.Meta.Parts is { Name: "" },
            $"parts naming: a part switched off leaves every item at the default name ({Json(dyed.Meta.Parts)})");

        ModGroupOut? Saved(PortItem item) => LiveCompiler.Compile(SessionRequest(session, item), Inputs()).Groups.SingleOrDefault();
        var plain = Item(Gear(13, "Plain Top", 6000, EquipSlot.Body));
        session.Items.Add(plain);
        var groups = new[] { top, dyed, plain }.Select(Saved).ToList();
        Require(groups.All(g => g is { Name: "Top Parts", DefaultSettings: 0b01 }),
            $"parts naming: the save of each item, one added later too, names the group alike ({string.Join(", ", groups.Select(g => $"{g?.Name}/{g?.DefaultSettings}"))})");
        Require(Saved(bare) == null, "parts naming: an item with a dummy only makes no group");
    }

    /// <summary>A save of an item whose set-up asks for its Parts group says when the group can't be made, and only then.</summary>
    private static void RefusedSave()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var top = Item(Top);
        session.Items.Add(top);
        top.Meta.Option = "g/o";
        LiveCompile Saved(IReadOnlyDictionary<uint, string>? own = null) => LiveCompiler.Compile(SessionRequest(session, top, materials: true), Inputs(own));
        Require(Saved() is { PartsRefused: true, Groups.Count: 0 }, "parts refused: an item in an option with materials asks for a group that can't be made");
        Require(Saved(new Dictionary<uint, string> { [1u] = "3e7a9c51-0d2b-4f84-b6a3-95c1e8d07f42" }) is { PartsRefused: false, Groups.Count: 0 },
            "parts refused: not with a toggle group of the mod's own");
        top.Meta.Parts = new PartToggleSetup { LeftOut = true };
        Require(Saved() is { PartsRefused: false, Groups.Count: 0 }, "parts refused: not when left out");
        top.Meta.Parts = null;
        top.Meta.Option = null;
        Require(Saved() is { PartsRefused: false, Groups.Count: 1 }, "parts refused: not in the default files, where the group is made");
    }

    /// <summary>
    /// A Parts group written again keeps which options the mod has on by default, by option id: a tag added between two
    /// others takes the new group's bit, and the parts after it keep theirs. A multi-select group keeps the number, as before.
    /// </summary>
    private static void UpsertCarriesDefaultsById()
    {
        static JObject Group(string type, long defaults, params string[] ids) => new()
        {
            ["Id"] = "5d8a1c3e-2b47-4f96-9e05-c71a3d6b4f28", ["Name"] = "Top Parts", ["Type"] = type, ["DefaultSettings"] = defaults,
            ["Options"] = new JArray(ids.Select(id => new JObject { ["Id"] = id, ["Name"] = id.ToUpperInvariant() })),
        };
        long? Written(string type, long before, long after, string[] was, string[] now)
        {
            var meta = PenumbraModMeta.Parse(new JObject { ["FileVersion"] = 3, ["Name"] = "Test Mod", ["Groups"] = new JArray(Group(type, before, was)) }.ToString());
            meta.UpsertGroup(Group(type, after, now));
            return (long?)meta.CopyGroup("5d8a1c3e-2b47-4f96-9e05-c71a3d6b4f28")?["DefaultSettings"];
        }

        // a on, c off in the mod; the new group has a, b and c all on.
        Require(Written("Imc", 0b01, 0b111, ["a", "c"], ["a", "b", "c"]) == 0b011,
            $"parts upsert: a tag added between two others takes the new bit, and c keeps the mod's ({Written("Imc", 0b01, 0b111, ["a", "c"], ["a", "b", "c"])})");
        Require(Written("Imc", 0b10, 0b11, ["a", "b", "c"], ["a", "c"]) == 0b00,
            $"parts upsert: a tag taken out takes its bit along ({Written("Imc", 0b10, 0b11, ["a", "b", "c"], ["a", "c"])})");
        Require(Written("Multi", 0b01, 0b111, ["a", "c"], ["a", "b", "c"]) == 0b01, "parts upsert: a multi-select group keeps the mod's number");
    }
}
