using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An option's view of what it could change (<see cref="SetupSceneBuilder.ForOptionView"/>): its own copies, what applies
/// underneath from the places that can be on with it, which group wins, the menus that offer it, what a click
/// selects and how the inspector draws it, and an option's skeleton entry of 0.
/// </summary>
internal static partial class NodeSetupSceneScenarios
{
    private const uint HatKey = 3;
    private const string GlvMat = "/mt_c0201e6001_glv_a.mtrl";

    private static void RunOptionView(string root)
    {
        InstantEdit.TestSupport.Scenarios.Run(() => OptionShowsWhatItCouldAffect(root));
        InstantEdit.TestSupport.Scenarios.Run(() => PickOneSiblingsStayOut(root));
        InstantEdit.TestSupport.Scenarios.Run(() => PickAnySiblingsShow(root));
        InstantEdit.TestSupport.Scenarios.Run(() => OwnCopyReplacesWhatIsBeneath(root));
        InstantEdit.TestSupport.Scenarios.Run(() => BeneathShowsWhatWouldApply(root));
        InstantEdit.TestSupport.Scenarios.Run(() => LaterGroupWinsSaysSo(root));
        InstantEdit.TestSupport.Scenarios.Run(() => DefaultFilesNameTheOptionsThatChangeIt(root));
        InstantEdit.TestSupport.Scenarios.Run(() => MenusOfferChangeInThisOption(root));
        InstantEdit.TestSupport.Scenarios.Run(() => BeneathSelectsReadOnly(root));
        InstantEdit.TestSupport.Scenarios.Run(() => PickFromAnotherOptionShowsItsFile(root));
        InstantEdit.TestSupport.Scenarios.Run(() => WholeChainHidesBeneathWithANote(root));
        InstantEdit.TestSupport.Scenarios.Run(() => CopyWithoutTogetherPartIsJustAPart(root));
        InstantEdit.TestSupport.Scenarios.Run(() => PlaceScenesShowAnOptionsOwnChanges(root));
        InstantEdit.TestSupport.Scenarios.Run(PlaceZeroTakesTheSkeletonAway);
        InstantEdit.TestSupport.Scenarios.Run(() => DropsInAnOptionView(root));
        InstantEdit.TestSupport.Scenarios.Run(() => VariantsTakeAnotherFile(root));
        InstantEdit.TestSupport.Scenarios.Run(() => MaterialFilesPerOption(root));
        InstantEdit.TestSupport.Scenarios.Run(() => MenusAndChipsMakeTheirCalls(root));
        InstantEdit.TestSupport.Scenarios.Run(() => PickedInStaysInTheView(root));
        InstantEdit.TestSupport.Scenarios.Run(() => CopySlotsPairByKind(root));
        InstantEdit.TestSupport.Scenarios.Run(() => BareItemIsTheOptionsOwn(root));
    }

    private sealed record View(PortSession Session, PortItem Top, PortItem Gloves, PortItem Hat, PackGroup Colour, PackGroup Extras,
        string Red, string Blue, string Shine, string Gloss, string Loose, string Tight, SetupSource Source, string Root)
    {
        public PlacePrecedence Precedence => PlacePrecedence.ForDraft(Session.Groups);

        public NodeScene Of(string place, IEnumerable<string>? picks = null)
            => SetupSceneBuilder.ForOptionView(place, Session, Source, Precedence, picks ?? Precedence.DraftPicks());
    }

    /// <summary>
    /// Colour (pick one: Red, Blue), Extras (pick any: Shine, Gloss), Fit (pick one: Loose, Tight). A top in the default
    /// files (one material, its diffuse, a Midlander female model): Shine has its own copy of the material, Red its own
    /// diffuse, Blue its own metadata. Gloves in Gloss. A hat whose Midlander male model is in Loose and female in Tight.
    /// </summary>
    private static View BuildView(string root)
    {
        string P(params string[] parts) => Path.Combine([root, "OptionView", .. parts]);
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var colour = session.AddGroup("Colour", multi: false);
        session.AddOption(colour, "Red");
        session.AddOption(colour, "Blue");
        var extras = session.AddGroup("Extras", multi: true);
        session.AddOption(extras, "Shine");
        session.AddOption(extras, "Gloss");
        var fit = session.AddGroup("Fit", multi: false);
        session.AddOption(fit, "Loose");
        session.AddOption(fit, "Tight");

        var top = new PortItem(Gear(TopKey, "Top", 6000, EquipSlot.Body));
        top.Materials.Add(new MaterialSetup
        {
            Name = "mt_c0201e6000_top_a",
            Textures = { new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = P("top_a_d.png"), GamePath = DiffusePath } },
        });
        top.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("top_f.mdl") });

        var gloves = new PortItem(Gear(GlovesKey, "Gloves", 6001, EquipSlot.Hands));
        gloves.Materials.Add(new MaterialSetup
        {
            Name = "mt_c0201e6001_glv_a",
            Textures = { new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = P("glv_d.png") } },
        });
        gloves.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("glv_f.mdl") });

        var hat = new PortItem(Gear(HatKey, "Hat", 6002, EquipSlot.Head));
        hat.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Male, SourcePath = P("hat_m.mdl") });
        hat.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = P("hat_f.mdl") });

        session.Items.AddRange([top, gloves, hat]);
        string At(PackGroup group, int option) => PackPlace.Of(group.Id, group.Options[option].Id);
        string red = At(colour, 0), blue = At(colour, 1), shine = At(extras, 0), gloss = At(extras, 1), loose = At(fit, 0), tight = At(fit, 1);
        session.SetPlace(gloves, gloss);
        session.SetPlace(hat.Models[0], loose);
        session.SetPlace(hat.Models[1], tight);

        session.ChangeMaterialIn(top, 0, shine);
        session.ChangeTextureIn(top, 0, 0, red, P("red_d.png"));
        session.ChangeMetaIn(top, blue);
        Require(top.Materials.Count == 2 && top.Materials[0].Textures[0].Changes.Count == 1 && top.Meta.In(blue) != null,
            "option view fixture: Shine's material copy, Red's diffuse and Blue's metadata are set");

        var facts = new Dictionary<string, ModelFileFacts>(StringComparer.OrdinalIgnoreCase)
        {
            [P("top_f.mdl")] = new() { Materials = [A] },
            [P("glv_f.mdl")] = new() { Materials = [GlvMat] },
            [P("hat_m.mdl")] = new() { Materials = [] },
            [P("hat_f.mdl")] = new() { Materials = [] },
        };
        var source = new SetupSource
        {
            ModelFacts   = path => facts.TryGetValue(path, out var found) ? found : ModelFileFacts.Failed("no file set"),
            MaterialRace = (subject, race) => subject is GearSubject ? RaceInfo.BaseFor(race.Gender) : race,
        };
        return new View(session, top, gloves, hat, colour, extras, red, blue, shine, gloss, loose, tight, source, root);
    }

    private static string Changed(uint item, string id, string place) => SetupSceneBuilder.InPack(item, SetupSceneBuilder.ChangeId(id, place));

    private static void OptionShowsWhatItCouldAffect(string root)
    {
        var v = BuildView(root);
        var scene = v.Of(v.Red);
        Require(scene.Viewed == v.Red && scene.Note == null, "option view: Red's view knows its place and has something of its own");

        var model = Card(scene, "1|model0");
        Require(model.Origin == NodeOrigin.Beneath && model.From?.Short == "Default files", $"option view: the top's model applies from the default files ({model.Origin}, {model.From?.Short})");
        var material = Card(scene, "1|mat0");
        Require(material.Origin == NodeOrigin.Beneath, "option view: so does its material, Shine being off");
        var own = Card(scene, Changed(TopKey, "tex0.0", v.Red));
        Require(own.Origin == NodeOrigin.Here, "option view: Red's own diffuse is its own node");
        Require(material.Sockets[0].To.SequenceEqual([own.Id]), $"option view: the material's diffuse points at Red's own file ({string.Join(", ", material.Sockets[0].To)})");
        Require(model.Sockets.Any(socket => socket.To.Contains("1|mat0")), "option view: the model points at the material that applies");

        var gloves = Card(scene, "2|model0");
        Require(gloves.Origin == NodeOrigin.Beneath && gloves.From?.Short == "Gloss", "option view: the gloves in Gloss could be on with Red, so they show");
    }

    private static void PickOneSiblingsStayOut(string root)
    {
        var v = BuildView(root);
        var red = v.Of(v.Red);
        Require(red.Find(Changed(TopKey, "meta", v.Blue)) == null && red.Cards.All(card => card.From?.Short != "Blue"),
            "pick-one siblings: Blue's metadata never shows in Red");
        Require(Card(red, "1|meta").Origin == NodeOrigin.Beneath, "pick-one siblings: Red shows the metadata of the default files");

        var blue = v.Of(v.Blue);
        Require(blue.Find(Changed(TopKey, "tex0.0", v.Red)) == null, "pick-one siblings: Red's diffuse never shows in Blue");
        Require(Card(blue, "1|tex0.0").Origin == NodeOrigin.Beneath && Card(blue, Changed(TopKey, "meta", v.Blue)).Origin == NodeOrigin.Here,
            "pick-one siblings: Blue shows the default diffuse and its own metadata");

        Require(v.Of(v.Loose).Find("3|model1") == null, "pick-one siblings: the hat's Tight model never shows in Loose");
    }

    private static void PickAnySiblingsShow(string root)
    {
        var v = BuildView(root);
        var gloss = v.Of(v.Gloss);
        var material = Card(gloss, "1|mat0");
        Require(material.Origin == NodeOrigin.Beneath && material.CopiesKey is { } key && gloss.CopiesOf(key).Count == 2,
            "pick-any siblings: Gloss shows the material, with Shine's copy behind it");
        Require(material.ChangedBy.Select(place => place.Short).SequenceEqual(["Shine"]), "pick-any siblings: and names Shine as changing it");
        Require(Card(gloss, "2|model0").Origin == NodeOrigin.Here, "pick-any siblings: the gloves are Gloss's own");

        var shine = v.Of(v.Shine);
        Require(Card(shine, "2|model0") is { Origin: NodeOrigin.Beneath, From.Short: "Gloss" }, "pick-any siblings: Shine shows the gloves of Gloss");
    }

    private static void OwnCopyReplacesWhatIsBeneath(string root)
    {
        var v = BuildView(root);
        var scene = v.Of(v.Shine);
        var copy = Card(scene, "1|mat1");
        Require(copy.Origin == NodeOrigin.Here && copy.OnlyIn?.Short == "Shine", "own copy: Shine's material is its own, only in Shine");
        Require(scene.Find("1|mat0") == null, "own copy: the material it replaces does not show");
        var model = Card(scene, "1|model0");
        Require(model.Sockets.Any(socket => socket.To.Contains("1|mat1")) && !model.Sockets.Any(socket => socket.To.Contains("1|mat0")),
            "own copy: the model points at Shine's copy");
    }

    private static void BeneathShowsWhatWouldApply(string root)
    {
        var v = BuildView(root);
        var draft = v.Of(v.Red);
        Require(Card(draft, "1|mat0") is { Wins: true, From.Short: "Default files" }, "beneath: with Shine off, the default files' material applies");

        var picks = v.Precedence.DraftPicks();
        picks.Add(v.Shine);
        var on = v.Of(v.Red, picks);
        var copy = Card(on, "1|mat1");
        Require(copy is { Origin: NodeOrigin.Beneath, Wins: true, From.Short: "Shine", From.On: true }, $"beneath: with Shine on, its copy applies ({copy.Origin}, {copy.From?.Short})");
        Require(Card(on, "1|mat0") is { Wins: false } under && under.CopiesKey == copy.CopiesKey, "beneath: the default files' one waits behind it");

        Require(Card(draft, "2|model0").From is { Short: "Gloss", On: false }, "beneath: a part only in an option that is off shows anyway, naming it");
    }

    /// <summary>Shine's copy of the material writes a diffuse of its own (a change of the original's diffuse in Shine is refused, the copy being there).</summary>
    private static void ShineOwnDiffuse(View v)
    {
        var diffuse = v.Top.Materials.Single(m => m.Option == v.Shine).Textures[0];
        diffuse.SharedFrom     = null;
        diffuse.SharedGamePath = string.Empty;
        diffuse.SourcePath     = Path.Combine(v.Root, "OptionView", "shine_d.png");
        v.Session.MarkDirty();
    }

    private static void LaterGroupWinsSaysSo(string root)
    {
        var v = BuildView(root);
        // Shine's material copy, which read the original's diffuse, gets a diffuse of its own.
        ShineOwnDiffuse(v);
        var scene = v.Of(v.Red);
        var own = Card(scene, Changed(TopKey, "tex0.0", v.Red));
        Require(own.OutrankedBy is { Group: "Extras", Winner.Short: "Shine" } outranked && outranked.With.Select(place => place.Short).SequenceEqual(["Shine"]),
            "later group: Shine's diffuse wins over Red's, Extras being the later group");
        var menu = SetupActions.For(own, scene, v.Session);
        Require(menu.Any(entry => entry.Action == SetupAction.LetWin), "later group: the menu offers Let Red win");

        v.Session.LetWin(v.Red, v.Shine);
        Require(v.Session.Groups.IndexOf(v.Colour) > v.Session.Groups.IndexOf(v.Extras), "later group: Let Red win moves Colour after Extras");
        var after = Card(v.Of(v.Red), Changed(TopKey, "tex0.0", v.Red));
        Require(after.OutrankedBy == null && after.OnlyIn?.Short == "Red", "later group: then Red's own wins, still only in Red");
    }

    private static void DefaultFilesNameTheOptionsThatChangeIt(string root)
    {
        var v = BuildView(root);
        var place = SetupSceneBuilder.ForPlace(PackPlace.Default, v.Session, v.Source);
        string Names(NodeCard card) => string.Join(", ", card.ChangedBy.Select(p => p.Short));
        Require(Names(Card(place, "1|mat0")) == "Shine" && Names(Card(place, "1|tex0.0")) == "Red" && Names(Card(place, "1|meta")) == "Blue"
                && Card(place, "1|model0").ChangedBy.Count == 0,
            $"default files: each part names the option that changes it ({Names(Card(place, "1|mat0"))}; {Names(Card(place, "1|tex0.0"))}; {Names(Card(place, "1|meta"))})");

        var item = SetupSceneBuilder.ForItem(v.Top, v.Session, v.Source);
        Require(Names(Card(item, "mat0")) == "Shine" && Names(Card(item, "tex0.0")) == "Red" && Names(Card(item, "meta")) == "Blue" && Card(item, "mat1").ChangedBy.Count == 0,
            "item set-up: the same parts name the same options; Shine's copy names none");
    }

    private static void MenusOfferChangeInThisOption(string root)
    {
        var v = BuildView(root);
        var scene = v.Of(v.Red);
        var material = Card(scene, "1|mat0");
        Require(SetupActions.For(Card(scene, "1|model0"), scene, v.Session).Any(entry => entry is { Action: SetupAction.ChangeInThisOption, Enabled: true }),
            "menus: the model from underneath can be changed in this option");
        Require(SetupActions.For(Card(scene, Changed(TopKey, "tex0.0", v.Red)), scene, v.Session).Any(entry => entry.Action == SetupAction.UseUnderneath),
            "menus: Red's own diffuse offers Use the one underneath");

        Require(NodeRules.Mode(material, material.Sockets[0], scene) == NodeSocketMode.Locked,
            "menus: its sockets are locked");
        Require(NodeRules.Popup(material, scene) is { MakeUnique: false }, "menus: and offers no copy of its own there");

        Require(v.Session.ChangeIn(new Target(TargetKind.Meta, TopKey), v.Red) && v.Top.Meta.In(v.Red) != null, "menus: Change in this option gives Red its own metadata");
        Require(v.Session.ChangeIn(new Target(TargetKind.Material, TopKey, 0), v.Red) && v.Top.Materials.Count == 3, "menus: and its own material");
        Require(!v.Session.ChangeIn(new Target(TargetKind.Model, TopKey, 0), v.Red), "menus: a model needs a file first");
    }

    private static void BeneathSelectsReadOnly(string root)
    {
        var v = BuildView(root);
        var session = v.Session;
        var scene = v.Of(v.Red);

        var pick = SetupSceneBuilder.PickIn(scene, Card(scene, "1|mat0"), -1, session);
        Require(pick is { } picked && picked.Target == new Target(TargetKind.Material, TopKey, 0) && picked.Place == v.Red, "read only: a part from underneath selects its part with Red");
        session.SelectIn(pick!.Value.Target, pick.Value.Place);
        Require(session.Access is { ReadOnly: true, FromLabel: "Default files", WhyNot: null }, "read only: the inspector shows it from the default files, changeable here");

        var own = SetupSceneBuilder.PickIn(scene, Card(scene, Changed(TopKey, "tex0.0", v.Red)), -1, session)!.Value;
        session.SelectIn(own.Target, own.Place);
        Require(own.Target == new Target(TargetKind.Texture, TopKey, 0, 0) && session.Access is { ReadOnly: false, OwnFile: { } file } && file.EndsWith("red_d.png"),
            "read only: Red's own diffuse is its own file, the slot's settings the ones underneath");
        Require(session.AccessOf(new Target(TargetKind.Texture, TopKey, 0, 0), PackPlace.Of(v.Extras.Id, v.Extras.Options[1].Id)) is { ReadOnly: true, OwnFile: null },
            "read only: in Gloss the diffuse is read only, with no file of its own");

        Require(session.AccessOf(new Target(TargetKind.Meta, TopKey), v.Red) is { ReadOnly: true }
                && session.AccessOf(new Target(TargetKind.Meta, TopKey), v.Blue) is { ReadOnly: false },
            "read only: the metadata is read only in Red, Blue's own in Blue");
        Require(session.AccessOf(new Target(TargetKind.Material, TopKey, 0), v.Shine) is { ReadOnly: true }
                && session.AccessOf(new Target(TargetKind.Material, TopKey, 1), v.Shine) is { ReadOnly: false },
            "read only: in Shine the default material is read only, its copy its own");

        session.Selection = new Target(TargetKind.Item, TopKey);
        Require(session.Access == null, "read only: another selection is not seen from an option");
        Require(SetupSceneBuilder.PickIn(SetupSceneBuilder.ForPlace(PackPlace.Default, session, v.Source), Card(scene, "1|mat0"), -1, session) == null,
            "read only: outside an option's view nothing is picked this way");
    }

    /// <summary>
    /// In Gloss's view, the diffuse comes from Red's own file: picked there, the inspector says it is from Red and shows Red's
    /// file, not the slot's own one from the default files. Blue's own metadata rows seen from Gloss are Blue's.
    /// </summary>
    private static void PickFromAnotherOptionShowsItsFile(string root)
    {
        var v = BuildView(root);
        var session = v.Session;
        var gloss = PackPlace.Of(v.Extras.Id, v.Extras.Options[1].Id);
        var scene = v.Of(gloss);
        var red = scene.Find(Changed(TopKey, "tex0.0", v.Red));
        Require(red != null, "from another option: Gloss shows Red's diffuse from underneath");
        var pick = SetupSceneBuilder.PickIn(scene, red!, -1, session);
        Require(pick is { } picked && picked.Target == new Target(TargetKind.Texture, TopKey, 0, 0) && picked.Place == gloss && picked.From == v.Red,
            $"from another option: picking it carries the place it comes from ({pick?.From})");
        session.SelectIn(pick!.Value.Target, pick.Value.Place, pick.Value.From);
        Require(session.Access is { ReadOnly: true, From: var from, FromFile: { } file } && from == v.Red && file.EndsWith("red_d.png", StringComparison.Ordinal),
            $"from another option: the inspector shows it from Red with Red's file ({session.Access?.FromLabel}, {session.Access?.FromFile})");
        Require(session.AccessOf(new Target(TargetKind.Meta, TopKey), gloss, v.Blue) is { ReadOnly: true, From: var rows } && rows == v.Blue,
            $"from another option: Blue's own metadata rows seen from Gloss are Blue's ({session.AccessOf(new Target(TargetKind.Meta, TopKey), gloss, v.Blue)?.FromLabel})");
        Require(session.AccessOf(new Target(TargetKind.Texture, TopKey, 0, 0), gloss) is { From: var under, FromFile: null } && under == PackPlace.Default,
            "from another option: picked without a place it comes from, the slot is the default files' as before");
    }

    private static void WholeChainHidesBeneathWithANote(string root)
    {
        var v = BuildView(root);
        var spare = v.Session.AddGroup("Spare", multi: false);
        var one = v.Session.AddOption(spare, "One")!;
        var empty = v.Of(PackPlace.Of(spare.Id, one.Id));
        Require(empty.Note == SetupSceneBuilder.NothingChanged && empty.Cards.Count > 0, "whole chain: an option with nothing of its own says so, and shows what is underneath");
        var off = new NodeViewState { WholeChain = false };
        Require(empty.Cards.All(card => NodeLayout.IsHidden(empty, off, card)), "whole chain: unticked, everything underneath is hidden");
        Require(empty.Cards.All(card => !NodeLayout.IsHidden(empty, new NodeViewState(), card) || card.CopiesKey != null), "whole chain: ticked, it shows");

        var red = v.Of(v.Red);
        Require(!NodeLayout.IsHidden(red, off, Card(red, Changed(TopKey, "tex0.0", v.Red))) && NodeLayout.IsHidden(red, off, Card(red, "1|model0")),
            "whole chain: unticked, Red keeps its own diffuse and hides the model underneath");
    }

    private static void CopyWithoutTogetherPartIsJustAPart(string root)
    {
        var v = BuildView(root);
        var scene = v.Of(v.Loose);
        var hat = Card(scene, "3|model0");
        Require(hat is { Origin: NodeOrigin.Here, OnlyIn: null, OutrankedBy: null } && scene.Find("3|model1") == null,
            "just a part: Loose's male hat is its own part, not a copy over the female one in Tight");
    }

    /// <summary>What Build puts into an option or a group (the scenes the build window draws today) shows an option's own file and metadata.</summary>
    private static void PlaceScenesShowAnOptionsOwnChanges(string root)
    {
        var v = BuildView(root);
        var blue = SetupSceneBuilder.ForPlace(v.Blue, v.Session, v.Source);
        Require(blue.Note == null && Card(blue, Changed(TopKey, "meta", v.Blue)).Origin == NodeOrigin.Here && Card(blue, "1|model0").Origin == NodeOrigin.Elsewhere,
            "place scenes: an option with only its own metadata shows it, under the model it belongs to");

        var red = SetupSceneBuilder.ForPlace(v.Red, v.Session, v.Source);
        var own = Card(red, Changed(TopKey, "tex0.0", v.Red));
        Require(own is { Origin: NodeOrigin.Here, Wins: true, CopiesKey: { } key } && red.CopiesOf(key).Count == 2 && Card(red, "1|tex0.0") is { Wins: false },
            "place scenes: Red's own diffuse is its node, the default one behind it");

        var colour = SetupSceneBuilder.ForGroup(v.Colour, v.Session, v.Source);
        Require(colour.Find(Changed(TopKey, "tex0.0", v.Red)) is { Origin: NodeOrigin.Here } && colour.Find(Changed(TopKey, "meta", v.Blue)) is { Origin: NodeOrigin.Here },
            "place scenes: the group shows both options' own");
    }

    /// <summary>
    /// Penumbra accepts an EST entry of 0, takes an option's row over the default files' (groups are added before them, the
    /// first row of a key stays) and a 0 removes the skeleton row: so an option's 0 is written and takes the skeleton away.
    /// </summary>
    private static void PlaceZeroTakesTheSkeletonAway()
    {
        var hair = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5));
        hair.Meta.EstByRace[MidF.RaceCode] = 55;
        const string option = "7c1e0b52-93d4-4a6f-8e21-5b0d9a3f6c11/2f8a6d40-1c7e-4b93-a5d2-e0f4c81b7a36";
        hair.Meta.InPlaces.Add(new PlaceMeta { Place = option, EstByRace = { [MidF.RaceCode] = 0 } });

        ushort? Skeleton(RaceGender race, string place) => PortSession.EffectiveHairSkeleton(hair, race, place, PackPlace.Default, (_, _) => 77, (_, _) => true);
        Require(Skeleton(MidF, option) == null, "EST 0: the option's 0 is final, not the item's 55 or the game's 77");
        var builds = PortSession.MetaInPlaces(hair, hair.Meta.InPlaces, [MidF], Skeleton, null);
        Require(builds is [{ Est: [{ SkeletonId: 0 }] }] && builds[0].Place == option, $"EST 0: the option writes its 0 ({builds.Count})");
    }

    /// <summary>
    /// A file dropped in an option's view (<see cref="OptionViewCalls.Drop"/>): one .mdl on a model from underneath, one image
    /// on a slot from underneath or on the option's own file for one; more than one file, the wrong kind, a part that takes no
    /// file, and one the option can't change are refused, the last saying why first.
    /// </summary>
    private static void DropsInAnOptionView(string root)
    {
        var v = BuildView(root);
        var red = v.Of(v.Red);
        OptionDrop Drop(NodeScene scene, string id, string place, int folders, params string[] files)
            => OptionViewCalls.Drop((Target)Card(scene, id).Tag!, files, folders, v.Session, place);

        Require(Drop(red, "1|model0", v.Red, 0, "long.mdl") is { Kind: OptionDropKind.Model, File: "long.mdl", Why: null },
            "drops: one .mdl on the model from underneath becomes Red's own");
        Require(Drop(red, "1|model0", v.Red, 0, "a.mdl", "b.mdl").Why == OptionViewCalls.DropOneFile && Drop(red, "1|model0", v.Red, 1).Why == OptionViewCalls.DropOneFile,
            "drops: two files, or a folder, are refused");
        Require(Drop(red, "1|model0", v.Red, 0, "long.png").Why == OptionViewCalls.DropModel, "drops: an image on a model is refused");

        var blue = v.Of(v.Blue);
        Require(Drop(blue, "1|tex0.0", v.Blue, 0, "blue.png") is { Kind: OptionDropKind.Texture, File: "blue.png" }
                && Drop(blue, "1|tex0.0", v.Blue, 0, "blue.mdl").Why == OptionViewCalls.DropImage,
            "drops: one image on the diffuse from underneath becomes Blue's own file; a model there is refused");
        Require(Drop(red, Changed(TopKey, "tex0.0", v.Red), v.Red, 0, "red_again.png") is { Kind: OptionDropKind.Texture },
            "drops: Red's own file for the diffuse takes another image");
        Require(Drop(red, "1|mat0", v.Red, 0, "new.mtrl") is { Kind: OptionDropKind.Material, File: "new.mtrl", Why: null }
                && Drop(red, "1|mat0", v.Red, 0, "a.png").Why == OptionViewCalls.DropMaterial,
            "drops: one .mtrl on the material from underneath becomes Red's own; an image there is refused");

        v.Top.Models[0].UseVariants = true;
        var why = v.Session.WhyNoChangeIn(new Target(TargetKind.Model, TopKey, 0), v.Red);
        Require(why != null && Drop(red, "1|model0", v.Red, 0, "long.mdl") is { Kind: OptionDropKind.Refused } refused && refused.Why == why,
            $"drops: a model the option can't change says why first ({why})");
    }

    /// <summary>In the view of an option variants fill, the option's variant takes another file, dropped or from its menu; an option of another group doesn't change it.</summary>
    private static void VariantsTakeAnotherFile(string root)
    {
        var pack = Build(root);
        var session = pack.Session;
        NodeScene Of(PackGroup group, string option, out string place)
        {
            place = PackPlace.Of(group.Id, group.Options.Single(o => o.Name == option).Id);
            var precedence = PlacePrecedence.ForDraft(session.Groups);
            return SetupSceneBuilder.ForOptionView(place, session, pack.Source, precedence, precedence.DraftPicks());
        }
        OptionCallKind? Call(NodeScene scene, NodeCard card, SetupAction action)
            => SetupActions.For(card, scene, session).Where(entry => entry.Action == action).Select(entry => OptionViewCalls.For(entry, card, scene, session)?.Kind).FirstOrDefault();

        var tight = Of(pack.Fit, "Tight", out var tightPlace);
        var model = tight.Cards.Single(card => card.Origin == NodeOrigin.Here && SetupSceneBuilder.VariantFileOf(card, session) != null);
        Require(Call(tight, model, SetupAction.ChooseModelFile) == OptionCallKind.PickModelFile
                && OptionViewCalls.Drop((Target)model.Tag!, ["tighter.mdl"], 0, session, tightPlace).Kind == OptionDropKind.Model,
            "variants in a view: the option's model takes another file from its menu and as a drop");
        Require(session.ChangeModelIn(pack.Top, 3, tightPlace, "tighter.mdl") && pack.Top.Models[3].VariantPaths[1] == "tighter.mdl" && pack.Fit.Options.Count == 2,
            "variants in a view: which replaces the variant in its option");

        var red = Of(pack.Colour, "Red", out var redPlace);
        var image = red.Cards.Single(card => card.Origin == NodeOrigin.Here && SetupSceneBuilder.VariantFileOf(card, session) != null);
        Require(Call(red, image, SetupAction.ChooseSourceImage) == OptionCallKind.PickTextureFile
                && OptionViewCalls.Drop((Target)image.Tag!, ["ruby.png"], 0, session, redPlace).Kind == OptionDropKind.Texture,
            "variants in a view: so does its image");
        Require(session.ChangeTextureIn(pack.Top, 1, 0, redPlace, "ruby.png") && pack.Top.Materials[1].Textures[0].VariantPaths[1] == "ruby.png",
            "variants in a view: in the place of the old one");
        Require(session.WhyNoChangeIn((Target)model.Tag!, redPlace) != null, "variants in a view: an option of another group can't change them");
    }

    /// <summary>
    /// A .mtrl file set for a material in one option (<see cref="PortSession.ChangeMaterialIn(PortItem, int, string, string)"/>) gives the option
    /// its own copy with it and leaves the item's alone; a file that isn't there makes no copy; the copy takes another file.
    /// A preset or an emptied box takes the file away again, with what the material had from it.
    /// </summary>
    private static void MaterialFilesPerOption(string root)
    {
        var v = BuildView(root);
        var file = Path.Combine(AppContext.BaseDirectory, "Studio", MaterialPresetLibrary.FindPresetPath(ShaderType.CharacterLegacy, [TextureType.Diffuse])!);
        int count = v.Top.Materials.Count;
        Require(!v.Session.ChangeMaterialIn(v.Top, 0, v.Red, file + ".gone") && v.Top.Materials.Count == count, "material file: one that isn't there makes no copy");

        Require(v.Session.ChangeMaterialIn(v.Top, 0, v.Red, file) && v.Top.Materials.Count == count + 1, "material file: Red gets its own copy");
        var copy = v.Top.Materials[^1];
        Require(copy.SourcePath == file && copy.ShaderType == ShaderType.CharacterLegacy && v.Session.PlaceOf(v.Top, copy) == v.Red && v.Top.Materials[0].SourcePath.Length == 0,
            "material file: with the file and its shader; the item's material stays");
        Require(copy.Textures.Single(t => t.Type == TextureType.Diffuse).SharedFrom == v.Top.Materials[0].Id, "material file: it still reads the original's diffuse");
        Require(copy.Clone().SourcePath == file, "material file: a clone keeps it");

        var at = new Target(TargetKind.Material, TopKey, v.Top.Materials.Count - 1);
        Require(OptionViewCalls.Drop(at, ["other.mtrl"], 0, v.Session, v.Red).Kind == OptionDropKind.Material
                && v.Session.ChangeMaterialIn(v.Top, at.Index, v.Red, file) && v.Top.Materials.Count == count + 1,
            "material file: Red's own copy takes another file, without a second copy");

        int fromFile = MaterialFile.SlotsOf(copy).Count;
        Require(fromFile > 0 && copy.Textures.Count > fromFile, $"material file: the roles without a texture of their own read the file's ({fromFile})");
        var cleared = copy.Clone();
        MaterialFile.Clear(cleared);
        Require(cleared.SourcePath.Length == 0 && cleared.Textures.Count(t => !t.IsShared) == fromFile, "material file: cleared, those slots are empty");
        PortSession.ApplyPresetTo(copy, MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"));
        Require(copy.SourcePath.Length == 0 && copy.Textures.Count(t => t.IsShared) == 1, "material file: a preset takes the file and its textures away");
    }

    /// <summary>
    /// The menu entries and the Let win chip of an option's view call what they name (<see cref="OptionViewCalls.For"/>):
    /// Change in this option copies a material now and picks a file for a model or a texture; Show in goes where the part
    /// comes from; the option's own file is picked again or taken out; Let win, from the menu and the chip alike, moves the
    /// option's group after the winner's. Outside an option's view none of them is an option call.
    /// </summary>
    private static void MenusAndChipsMakeTheirCalls(string root)
    {
        var v = BuildView(root);
        ShineOwnDiffuse(v);
        OptionCall? Call(NodeScene scene, string id, SetupAction action)
        {
            var card = Card(scene, id);
            return SetupActions.For(card, scene, v.Session).Where(entry => entry.Action == action)
                .Select(entry => OptionViewCalls.For(entry, card, scene, v.Session)).FirstOrDefault();
        }

        var red = v.Of(v.Red);
        Require(Call(red, "1|mat0", SetupAction.ChangeInThisOption) is { Kind: OptionCallKind.ChangeNow } material
                && material.Part == new Target(TargetKind.Material, TopKey, 0) && material.Place == v.Red,
            "calls: Change in this option copies the material into Red now");
        Require(Call(red, "1|model0", SetupAction.ChangeInThisOption) is { Kind: OptionCallKind.PickModelFile, Part.Kind: TargetKind.Model },
            "calls: on the model it picks a file");
        Require(Call(v.Of(v.Blue), "1|tex0.0", SetupAction.ChangeInThisOption) is { Kind: OptionCallKind.PickTextureFile } texture && texture.Place == v.Blue,
            "calls: on the diffuse it picks an image for Blue");
        Require(Call(red, "1|mat0", SetupAction.ShowIn) is { Kind: OptionCallKind.ShowIn, To.Short: "Default files" },
            "calls: Show in goes to the default files");

        var own = Changed(TopKey, "tex0.0", v.Red);
        Require(Call(red, own, SetupAction.ChooseSourceImage) is { Kind: OptionCallKind.PickTextureFile } pick && pick.Place == v.Red,
            "calls: Red's own file is picked again for Red");
        Require(Call(red, own, SetupAction.UseUnderneath) is { Kind: OptionCallKind.UseUnderneath } under && under.Place == v.Red,
            "calls: and taken out of Red");

        var menu = Call(red, own, SetupAction.LetWin);
        var card = Card(red, own);
        var chip = SetupChips.For(card, red, v.Session, v.Source).First(c => c.Action == NodeChipAction.LetWin);
        var clicked = OptionViewCalls.ForChip(chip, card, red);
        Require(menu is { Kind: OptionCallKind.LetWin } entry && entry.Place == v.Red && entry.Over == v.Shine && clicked == menu,
            $"calls: Let Red win, from the menu and the chip alike, lets Red win over Shine ({menu?.Place}, {menu?.Over}; {clicked?.Place}, {clicked?.Over})");
        v.Session.LetWin(menu!.Value.Place, menu.Value.Over!);
        Require(v.Session.Groups.IndexOf(v.Colour) > v.Session.Groups.IndexOf(v.Extras), "calls: and moves Colour after Extras");

        var place = SetupSceneBuilder.ForPlace(PackPlace.Default, v.Session, v.Source);
        Require(SetupActions.For(Card(place, "1|mat0"), place, v.Session).All(entry => OptionViewCalls.For(entry, Card(place, "1|mat0"), place, v.Session) == null),
            "calls: in the default files no entry is an option call");
    }

    /// <summary>
    /// A part picked in an option's view stays seen from it (<see cref="PortSession.SelectedIn"/>) through what is changed there:
    /// the copy a change makes is picked in the view, and taking it out leaves the option picked. The same part selected any
    /// other way is not seen from the option, and a change made outside the view selects as it always did.
    /// </summary>
    private static void PickedInStaysInTheView(string root)
    {
        var v = BuildView(root);
        var s = v.Session;
        var model = new Target(TargetKind.Model, TopKey, 0);
        s.SelectIn(model, v.Red);
        s.Selection = model;
        Require(s.SelectedIn == null && s.Access == null, "picked in: the same part selected another way is not seen from the option");

        s.SelectIn(model, v.Red);
        s.ChangeModelIn(v.Top, 0, v.Red, Path.Combine(v.Root, "OptionView", "top_red.mdl"));
        Require(s.SelectedIn == v.Red && s.Selection is { Kind: TargetKind.Model } copy && s.PlaceOf(v.Top, v.Top.Models[copy.Index]) == v.Red
                && s.Access is { ReadOnly: false },
            "picked in: the copy a model's change makes is picked in Red's view, as Red's own");
        Require(s.UseUnderneath(s.Selection!.Value, v.Red) && s.Selection == Target.ForPackOption(v.Red) && v.Top.Models.Count == 1,
            "picked in: taking it out again leaves Red picked");

        s.SelectIn(new Target(TargetKind.Material, TopKey, 0), v.Gloss);
        Require(s.ChangeIn(new Target(TargetKind.Material, TopKey, 0), v.Gloss) && s.SelectedIn == v.Gloss && s.Selection is { Kind: TargetKind.Material },
            "picked in: so is the material copy Change in this option makes");

        s.Selection = new Target(TargetKind.Item, TopKey);
        s.ChangeMetaIn(v.Top, v.Gloss);
        Require(s.SelectedIn == null && s.Selection == new Target(TargetKind.Meta, TopKey), "picked in: a change made outside the view selects as before");
    }

    /// <summary>
    /// A material copy's slots pair with the original's by their kind, not their place in the list; two slots of one kind
    /// pair in their order and stay apart from each other.
    /// </summary>
    private static void CopySlotsPairByKind(string root)
    {
        var v = BuildView(root);
        string P(string name) => Path.Combine(v.Root, "OptionView", name);
        var original = v.Top.Materials[0];
        original.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = P("top_n.png") });
        original.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n2", SourcePath = P("top_n2.png") });
        var copy = v.Top.Materials[1];   // Shine's
        copy.Textures.Clear();
        copy.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = P("shine_n.png") });
        copy.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = P("shine_d.png") });
        copy.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n2", SourcePath = P("shine_n2.png") });

        var gloss = v.Of(v.Gloss);
        string? Key(string id) => Card(gloss, id).CopiesKey;
        Require(Key("1|tex0.0") is { } diffuse && Key("1|tex1.1") == diffuse && Key("1|tex1.0") != diffuse,
            $"slot keys: the original's diffuse pairs with the copy's, its second slot ({Key("1|tex0.0")}, {Key("1|tex1.1")}, {Key("1|tex1.0")})");
        Require(Key("1|tex0.1") is { } normal && Key("1|tex1.0") == normal && Key("1|tex0.2") is { } second && Key("1|tex1.2") == second && second != normal,
            $"slot keys: the two normals pair in their order and stay apart ({Key("1|tex0.1")}, {Key("1|tex1.0")}, {Key("1|tex0.2")}, {Key("1|tex1.2")})");
    }

    /// <summary>
    /// What goes into an option and has no copies anywhere (an item with nothing set up yet, as an animation is one node too)
    /// is the option's own in its view, every node of it that what Build puts into the option shows; a click on it leaves the
    /// option picked.
    /// </summary>
    private static void BareItemIsTheOptionsOwn(string root)
    {
        var v = BuildView(root);
        var spare = v.Session.AddGroup("Spare", multi: false);
        var one = PackPlace.Of(spare.Id, v.Session.AddOption(spare, "One")!.Id);
        var cape = new PortItem(Gear(4, "Cape", 6003, EquipSlot.Body));
        v.Session.Items.Add(cape);
        v.Session.SetPlace(cape, one);

        var view = v.Of(one);
        var heres = SetupSceneBuilder.ForPlace(one, v.Session, v.Source).Cards.Where(card => card.Origin == NodeOrigin.Here).Select(card => card.Id).ToList();
        Require(heres.Count > 0 && heres.All(id => view.Find(id) is { Origin: NodeOrigin.Here }) && view.Note == null,
            $"bare item: the cape is One's own in its view, with no note ({string.Join(", ", heres)}; {view.Note})");
        Require(SetupSceneBuilder.PickIn(view, view.Find(heres[0])!, -1, v.Session) == null, "bare item: a click on it leaves One picked");
    }
}
