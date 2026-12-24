using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Animation;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The way through the build window: what counts as set up, a free name for the mod,
/// and where the game's item browser puts what is added from it.
/// </summary>
internal static class BuildFlowScenarios
{
    public static void Run()
    {
        MetadataAloneIsWork();
        FreeNamesCountOn();
        BrowserAddsAndStays();
        BrowserAddsIntoTheOption();
        AddingOutsideTheBrowserOpensTheItem();
        DroppedGearMoves();
        StartingOverForgetsRemovedItems();
        AnimationPacksAreNamed();
        NewMaterialsTakeAFreeName();
        ReportRowsOpenWhatTheyName();
    }

    /// <summary>A material added after one was removed takes a name no other has, whichever race's code that is under.</summary>
    private static void NewMaterialsTakeAFreeName()
    {
        var top = Gear();
        string Default(int n, RaceGender race) => top.Subject.DefaultMaterialName(n, race);
        void Named(params string[] names)
        {
            top.Materials.Clear();
            top.Materials.AddRange(names.Select(n => new MaterialSetup { Name = n }));
        }

        Named();
        Require(PortSession.NewMaterialName(top, MidF) == Default(1, MidF), "build flow: the first material takes the first name");
        Named(Default(1, MidF), Default(2, MidF));
        Require(PortSession.NewMaterialName(top, MidF) == Default(3, MidF), "build flow: the next one counts on");
        Named(Default(2, MidF).ToUpperInvariant());
        Require(PortSession.NewMaterialName(top, MidF) == Default(1, MidF), "build flow: with the first one removed, a new one takes its name");
        Named(Default(2, MidF), Default(3, MidF));
        Require(PortSession.NewMaterialName(top, MidF) == Default(1, MidF), "build flow: and never one another material has");
        var midM = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        Named(Default(1, midM));
        Require(PortSession.NewMaterialName(top, MidF) == Default(2, MidF), "build flow: a name under the other base race's code is taken too");
    }

    /// <summary>
    /// A row of a build's report opens the part it names while the item's parts are where they were as the build started, else the
    /// item; a removed item's row opens nothing.
    /// </summary>
    private static void ReportRowsOpenWhatTheyName()
    {
        var session = Session();
        var top = Gear();
        top.Materials.AddRange([new MaterialSetup { Name = "mt_a" }, new MaterialSetup { Name = "mt_b" }]);
        top.Materials[1].Textures.Add(new TextureSlot { Type = TextureType.Normal });
        session.Items.Add(top);
        var layouts = session.Items.ToDictionary(i => i.Key, BuildAdvice.Layout);
        BuildEntry Row(Target? source, uint key) => new(BuildOutcome.Failed, BuildCategory.Texture, "Top normal", null, null, source, key, "Top");
        var normal = new Target(TargetKind.Texture, top.Key, 1, 0);
        var item = new Target(TargetKind.Item, top.Key);
        Target? Opens(Target? source) => BuildAdvice.TargetOf(Row(source, top.Key), session, layouts);

        Require(Opens(normal) == normal && Opens(null) == item && Opens(item) == item, "build flow: a report row opens what it names, else its item");
        top.Materials[1].Textures[0].SourcePath = @"C:\made\up\n.png";
        Require(Opens(normal) == normal, "build flow: a fixed file leaves the rows as they were");
        top.Materials.RemoveAt(0);
        Require(Opens(normal) == item && Opens(new Target(TargetKind.Meta, top.Key)) == new Target(TargetKind.Meta, top.Key),
            "build flow: with a material removed, a texture's row opens the item and not another texture");
        session.Items.Clear();
        Require(Opens(normal) == null && Opens(null) == null, "build flow: a removed item's row opens nothing");
        var option = Target.ForPackOption("made-up");
        Require(BuildAdvice.TargetOf(Row(option, 0), session, layouts) == option, "build flow: an option's row opens the option");
    }

    private static readonly RaceGender MidF  = new(PlayerRace.Midlander, PlayerGender.Female);
    private static readonly RaceGender MiqoF = new(PlayerRace.Miqote, PlayerGender.Female);

    private static PortItem Gear() => new(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));

    private static AnimationSubject Dance(uint id, string name) => new(new AnimationTarget(AnimationSubject.EmoteTag | id, name, 0, "/dance",
        [new AnimationTimelineRef(1, $"emote/dance_{id}", "Loop", true, null)]));

    private static FeatureSubject Hair(ushort id) => new(SubjectKind.Hair, MidF, id);

    private static PortSession Session(StudioSettings? settings = null)
    {
        var session = new PortSession(null!, new DraftStore(settings ?? new StudioSettings(), () => { }));
        session.LoadedForRegression();
        return session;
    }

    private static void MetadataAloneIsWork()
    {
        var top = Gear();
        Require(!top.HasWork, "build flow: an item starts with nothing to build");
        top.Meta.EqpEntry = 5;
        top.Meta.EqpIsDefault = true;
        Require(!top.HasWork, "build flow: the Show-all a new item starts with is no work");
        top.Meta.EqpIsDefault = false;
        Require(top.HasWork && !top.ReplacesFiles, "build flow: an EQP entry the user set is");

        var off = Gear();
        off.Meta.VanillaModelsOff.Add(MiqoF.RaceCode);
        Require(off.HasWork, "build flow: so is a race's own model switched off");
        off.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender });
        Require(!off.HasWork, "build flow: but not for a race the item has a model row for, as nothing is written for it");

        var hair = new PortItem(Hair(5));
        hair.Meta.EstByRace[MidF.RaceCode] = 101;
        Require(!hair.HasWork, "build flow: a skeleton for a race without a row writes nothing");
        hair.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender });
        Require(hair.HasWork, "build flow: with its row it does");
        hair.Meta.EstByRace.Clear();
        hair.Meta.InPlaces.Add(new PlaceMeta { Place = "group/option", EstByRace = { [MidF.RaceCode] = 101 } });
        Require(hair.HasWork, "build flow: and so does one set in an option only");

        var parts = Gear();
        parts.Meta.Parts = new PartToggleSetup { Name = "Layers" };
        Require(!parts.HasWork, "build flow: a Parts set-up without a model builds nothing");

        var settings = new StudioSettings();
        settings.MetaByItem[1] = off.Meta.Clone();
        Require(settings.HasWork(1), "build flow: a saved set-up counts its metadata too");
    }

    private static void FreeNamesCountOn()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ring Mod", "Ring Mod 2", "Set 2050", "Set 1" };
        Require(BuildAdvice.FreeName("Ring Mod", taken.Contains) == "Ring Mod 3", "build flow: the free name counts past the taken ones");
        Require(BuildAdvice.FreeName(" Ring Mod 2 ", taken.Contains) == "Ring Mod 3", "build flow: a counted name counts on");
        Require(BuildAdvice.FreeName("Ring Mod 9", taken.Contains) == "Ring Mod 10", "build flow: past nine too");
        Require(BuildAdvice.FreeName("Set 2050", taken.Contains) == "Set 2050 2", "build flow: a year isn't a count");
        Require(BuildAdvice.FreeName("Set 1", taken.Contains) == "Set 1 2" && BuildAdvice.FreeName("7", taken.Contains) == "7 2", "build flow: nor is a one, or a name that is only a number");
    }

    private static void BrowserAddsAndStays()
    {
        var session = Session();
        session.GoToStage(StageId.Browse);
        var item = session.AddItem(Hair(5));
        Require(session.ActiveStage == StageId.Browse && session.IsInModpack(item.Key), "build flow: adding from the browser stays there");
        Require(session.Selection == new Target(TargetKind.Item, item.Key) && session.PendingReveal == session.Selection, "build flow: with the added item selected and shown on the left");
        Require(session.AddInto == PackPlace.Default && session.PlaceOf(item) == PackPlace.Default,
            "build flow: without a picked option it goes into the default files");

        var second = session.AddItem(Hair(6));
        Require(session.ActiveStage == StageId.Browse && session.Items.Count == 2 && session.PlaceOf(second) == PackPlace.Default, "build flow: the next one is added the same way");

        session.AddItem(Hair(5));
        Require(session.ActiveStage != StageId.Browse && session.Items.Count == 2, "build flow: an item already there is opened instead");
    }

    private static void BrowserAddsIntoTheOption()
    {
        var session = Session();
        var group = session.AddGroup("Colour", multi: false);
        var red  = PackPlace.Of(group.Id, session.AddOption(group, "Red")!.Id);
        var blue = PackPlace.Of(group.Id, session.AddOption(group, "Blue")!.Id);

        session.Focus(Target.ForPackOption(red));
        session.GoToStage(StageId.Browse);
        Require(session.AddInto == red, "build flow: the browser adds into the picked option");
        var first = session.AddItem(Hair(5));
        var second = session.AddItem(Hair(6));
        Require(session.PlaceOf(first) == red && session.PlaceOf(second) == red, "build flow: one item after the other");
        Require(session.ActiveStage == StageId.Browse && session.Selection == Target.ForPackOption(red), "build flow: with the option still picked");

        session.RemoveOption(group, group.Options[0]);
        Require(session.AddInto == PackPlace.Default, "build flow: once that option is gone, the browser adds to the default files");

        session.GoToStage(StageId.ModInfo);
        session.SelectIn(new Target(TargetKind.Item, second.Key), blue);
        session.GoToStage(StageId.Browse);
        Require(session.AddInto == blue, "build flow: an item picked in an option's view counts as that option");
    }

    private static void AddingOutsideTheBrowserOpensTheItem()
    {
        var session = Session();
        session.GoToStage(StageId.ModInfo);
        var item = session.AddItem(Hair(5));
        Require(session.ActiveStage == new Target(TargetKind.Item, item.Key).Stage && session.Selection == new Target(TargetKind.Item, item.Key),
            "build flow: an item added anywhere else is opened, as before");
    }

    private static void DroppedGearMoves()
    {
        var session = Session();
        var group = session.AddGroup("Colour", multi: false);
        var red = PackPlace.Of(group.Id, session.AddOption(group, "Red")!.Id);
        session.GoToStage(StageId.Browse);

        session.PutInto(Hair(5), red);
        var item = session.Items.Single();
        Require(session.PlaceOf(item) == red,
            "build flow: a new item dropped on an option is added to it");

        session.PutInto(Hair(5), PackPlace.Default);
        Require(session.Items.Count == 1 && session.PlaceOf(item) == PackPlace.Default,
            "build flow: one already there is moved");
        Require(session.ActiveStage == StageId.Browse, "build flow: a drop from the browser stays in it");
    }

    private static void StartingOverForgetsRemovedItems()
    {
        var settings = new StudioSettings();
        var session = Session(settings);
        var hair = session.AddItem(Hair(5));
        hair.Materials.Add(new MaterialSetup { Name = "mt_c0201h0005_hir_a" });
        session.Flush();
        session.RemoveItem(hair.Key);
        session.Flush();
        Require(session.AddItem(Hair(5)).Materials.Count == 1, "build flow: an item removed and added back in one modpack keeps its set-up");

        session.RemoveItem(hair.Key);
        session.ResetModpack();
        Require(!settings.MaterialsByItem.ContainsKey(hair.Key) && session.AddItem(Hair(5)).Materials.Count == 0,
            "build flow: in a new modpack it starts from scratch, though it had been removed from the old one");
    }

    private static void AnimationPacksAreNamed()
    {
        var one = Session();
        one.Items.Add(new PortItem(Dance(901, "Test Dance")));
        var other = Session();
        other.Items.Add(new PortItem(Dance(902, "Test Wave")));
        Require(one.DefaultModName().Contains("Test Dance") && one.DefaultModName() != other.DefaultModName(), $"build flow: an animation names its pack ({one.DefaultModName()})");

        var name = one.DefaultModName();
        one.Items.Add(new PortItem(Dance(902, "Test Wave")));
        other.Items.Add(new PortItem(Dance(901, "Test Dance")));
        Require(one.DefaultModName() != name && one.DefaultModName() != other.DefaultModName() && one.DefaultModName().Contains("Test Dance"),
            $"build flow: a pack of several is named after its first one ({one.DefaultModName()})");
    }
}
