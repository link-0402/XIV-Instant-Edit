using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Options holding their own copy of a race model or a material (an entry of the item put into another place):
/// the model list keeps copies after their race's own model, a weapon keeps its copies on load, a copy can always
/// be removed, and nothing puts two models of one race or two materials of one name into one place.
/// </summary>
internal static partial class OptionChangeScenarios
{
    private const string Hair = "mt_c0801h0004_hir_a";
    private const string Top  = "mt_c0201e6100_top_a";

    private static readonly RaceGender MiqoF = new(PlayerRace.Miqote, PlayerGender.Female);
    private static readonly RaceGender MidF  = new(PlayerRace.Midlander, PlayerGender.Female);

    public static void Run()
    {
        SortKeepsCopiesApart();
        WeaponCopySurvivesLoad();
        BaseRaceCopyCanBeRemoved();
        MergeRefusesTwoModelsOfOneRace();
        MoveToDefaultRefusesTwoMaterialsOfOneName();
        GoesIntoRefusesAPlaceWithACopy();
        ItemDroppedOnItsCopysOptionIsRefused();
        ChangeModelInOption();
        ChangeMaterialInOption();
        ChangeTextureInOption();
        UseUnderneathTakesItAway();
        RemovingAnOptionDropsItsChanges();
        MovingAnOptionTakesItsChanges();
        MoveRefusesTwoChangesOfOneTexture();
        CopiedOptionKeepsItsChanges();
        RefusalsSaySo();
        DraftSaveKeepsChanges();
        ChangeMetaInOption();
        ValidatorChecksTheCopysOwnSkeleton();
        MetaRowsFollowMovesAndRemoval();
        DraftSaveKeepsMetaRows();
        OptionEqpIsAlwaysWritten();
        RowsWithoutEqpGetTheirOwn();
        EqpUnderneathKeepsTheOtherRows();
        ChangeWithMissingFileIsAnError();
        ChangedSlotWritesTheFileItself();
        OwnMetaOrChangeIsNotEmpty();
        UnusedChangeWarns();
        DefaultRowsAreReadLast();
        DefaultRowsStayTheItemsOwn();
        RunCopies();
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private static PortSession Session() => new(null!, new DraftStore(new StudioSettings(), () => { }));

    /// <summary>A group "Model" with options 1, 2 and 3, and the place of each.</summary>
    private static (PackGroup Group, string One, string Two, string Three) Options(PortSession session)
    {
        var group = session.AddGroup("Model", multi: false);
        var places = new[] { "1", "2", "3" }.Select(n => PackPlace.Of(group.Id, session.AddOption(group, n)!.Id)).ToList();
        return (group, places[0], places[1], places[2]);
    }

    /// <summary>A Miqo'te hair in the default files: its own model, a copy of it in <paramref name="copyIn"/>, and its material.</summary>
    private static (PortItem Item, RaceModelEntry Own, RaceModelEntry Copy) HairWithCopy(PortSession session, string copyIn)
    {
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        var own = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair.mdl" };
        var copy = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair_long.mdl", Option = copyIn, IsOptionCopy = true };
        item.Models.AddRange([own, copy]);
        item.Materials.Add(new MaterialSetup { Name = Hair });
        session.Items.Add(item);
        return (item, own, copy);
    }

    private static string Two(string what, string place) => $"This would put two {what} in {place}.";

    /// <summary>
    /// A Miqo'te hair in the default files with one model (its two meshes on material a) and material a: a diffuse,
    /// a normal and a placeholder mask.
    /// </summary>
    private static PortItem Hair2(PortSession session)
    {
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\old\hair.mdl", MaterialLinks = [0, 0] });
        item.Materials.Add(new MaterialSetup
        {
            Name = Hair,
            Textures =
            {
                new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = @"C:\made\up\old\hair_d.png" },
                new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = @"C:\made\up\old\hair_n.png" },
                new TextureSlot { Type = TextureType.Mask, Postfix = "m", UseWhiteDummy = true },
            },
        });
        session.Items.Add(item);
        return item;
    }

    private static TextureSlot Normal(PortItem item) => item.Materials[0].Textures[1];

    private static string Places(TextureSlot slot) => string.Join(", ", slot.Changes.Select(c => $"{c.Place}={Path.GetFileName(c.SourcePath)}"));

    // ── Changes in an option ─────────────────────────────────────────────────

    /// <summary>A model changed in an option is a copy of its entry there with the new file, and a second change replaces it.</summary>
    private static void ChangeModelInOption()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var own = item.Models[0];

        Require(session.WhyNoChangeIn(item, own, two) == null, "option changes: a model file can be changed in an option");
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        var copy = item.Models.Find(m => m.Option == two);
        Require(item.Models.Count == 2 && item.Models[0] == own && copy is { SourcePath: @"C:\made\up\hair_long.mdl", UseVariants: false, UseDummy: false }
                && copy.RaceGender == MiqoF && copy.MaterialLinks.SequenceEqual([0, 0]) && session.IsCopy(item, copy),
            $"option changes: the option gets its own copy of the model, with the new file and the same mesh links ({string.Join(", ", item.Models.Select(m => $"{m.Option}:{m.SourcePath}"))})");

        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long2.mdl");
        Require(item.Models.Count == 2 && item.Models.Single(m => m.Option == two).SourcePath == @"C:\made\up\hair_long2.mdl" && own.SourcePath == @"C:\made\up\old\hair.mdl",
            "option changes: changing it again replaces the option's copy and leaves the item's own model");
    }

    /// <summary>A material changed in an option is that option's own copy, which reads the original's textures.</summary>
    private static void ChangeMaterialInOption()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var material = item.Materials[0];

        session.ChangeMaterialIn(item, 0, two);
        var copy = item.Materials.Count == 2 ? item.Materials[1] : null;
        Require(copy is { Name: Hair } && copy.Option == two && copy.Id != material.Id && copy.Textures.All(t => t.IsShared) && session.IsCopy(item, copy),
            $"option changes: the option gets its own copy of the material, reading the original's textures ({item.Materials.Count})");
        Require(session.WhyNoChangeIn(item, material, two) == "This option already has this material.",
            $"option changes: a second copy into the same option is refused ({session.WhyNoChangeIn(item, material, two)})");
        session.ChangeMaterialIn(item, 0, two);
        Require(item.Materials.Count == 2, "option changes: and adds nothing");
    }

    /// <summary>A texture changed in an option is a change on its slot, one per place, listed in that option and in the item's fingerprint.</summary>
    private static void ChangeTextureInOption()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        var normal = Normal(item);
        var before = InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null);

        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long2.png");
        session.ChangeTextureIn(item, 0, 1, three, @"C:\made\up\hair_n_short.png");
        Require(normal.Changes.Count == 2 && normal.Changes.Single(c => c.Place == two).SourcePath == @"C:\made\up\hair_n_long2.png"
                && normal.Changes.Single(c => c.Place == three).SourcePath == @"C:\made\up\hair_n_short.png" && normal.SourcePath == @"C:\made\up\old\hair_n.png",
            $"option changes: one change per option, a second one replacing the first, and the slot keeps its own file ({Places(normal)})");

        var listed = session.ContentsOf(two).Where(c => c.Kind == PlacedKind.Texture).ToList();
        Require(listed.Count == 1 && listed[0].Target == new Target(TargetKind.Texture, item.Key, 0, 1) && listed[0].File == @"C:\made\up\hair_n_long2.png",
            $"option changes: the option lists the changed texture ({listed.Count})");
        Require(InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null) != before, "option changes: the item's fingerprint sees the change");

        var clone = normal.Clone();
        Require(clone.Changes.Count == 2 && !ReferenceEquals(clone.Changes[0], normal.Changes[0]), "option changes: a slot's copy carries its changes, copied");
    }

    /// <summary>Use the one underneath takes the option's copy of a model or material, or its texture change, away; mesh links stay on their materials.</summary>
    private static void UseUnderneathTakesItAway()
    {
        var session = Session();
        var (_, one, two, three) = Options(session);
        var item = Hair2(session);
        item.Materials.Add(new MaterialSetup { Name = "mt_c0801h0004_hir_b" });
        item.Models[0].MaterialLinks = [0, 1];
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        session.ChangeMaterialIn(item, 0, one);   // in option 1: a texture of a material an option has a copy of is changed on the copy there
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");
        session.ChangeTextureIn(item, 0, 1, three, @"C:\made\up\hair_n_short.png");

        Require(session.UseUnderneath(new Target(TargetKind.Model, item.Key, 0), two) && item.Models.Count == 1 && item.Models[0].Option == null,
            "option changes: the model's copy in the option goes");
        Require(session.UseUnderneath(new Target(TargetKind.Material, item.Key, 0), one) && item.Materials.Count == 2
                && item.Materials.All(m => m.Option == null) && item.Models[0].MaterialLinks.SequenceEqual([0, 1]),
            $"option changes: the material's copy goes and the meshes keep their materials ({string.Join(", ", item.Models[0].MaterialLinks)})");
        Require(session.UseUnderneath(new Target(TargetKind.Texture, item.Key, 0, 1), two) && Normal(item).Changes.Single().Place == three,
            $"option changes: the texture's change in that option goes, the other option's stays ({Places(Normal(item))})");
        Require(!session.UseUnderneath(new Target(TargetKind.Model, item.Key, 0), two), "option changes: with nothing changed there it does nothing");
    }

    /// <summary>Removing an option removes its copies and changes; a part put into it whole goes back with its item, as before.</summary>
    private static void RemovingAnOptionDropsItsChanges()
    {
        var session = Session();
        var (group, _, two, three) = Options(session);
        var item = Hair2(session);
        var whole = new MaterialSetup { Name = "mt_c0801h0004_hir_b", Option = two };
        item.Materials.Add(whole);
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        session.ChangeMaterialIn(item, 0, two);
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");
        session.ChangeTextureIn(item, 0, 1, three, @"C:\made\up\hair_n_short.png");

        session.RemoveOption(group, group.Options[1]);
        Require(item.Models.Count == 1 && item.Models[0].Option == null, $"option changes: the removed option's model copy goes ({item.Models.Count})");
        Require(item.Materials.Count(m => m.Name == Hair) == 1 && item.Materials.Count == 2 && whole.Option == null,
            $"option changes: its material copy goes rather than landing beside the original, and a material put there whole comes back ({string.Join(", ", item.Materials.Select(m => m.Name))})");
        Require(Normal(item).Changes.Single().Place == three, $"option changes: its texture change goes and the other option's stays ({Places(Normal(item))})");
    }

    /// <summary>Moving an option takes its copies and texture changes along.</summary>
    private static void MovingAnOptionTakesItsChanges()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var other = session.AddGroup("Other", multi: false);
        var x = session.AddOption(other, "X")!;
        var item = Hair2(session);
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");

        var into = PackPlace.Of(other.Id, x.Id);
        session.Move(new PackEntry(group.Id, group.Options[1].Id, "2"), new PackDrop(into, null));
        Require(Normal(item).Changes.Single().Place == into && item.Models.Single(m => m.Option != null).Option == into,
            $"option changes: the texture change and the model copy follow their option into Other › X ({Places(Normal(item))})");
    }

    /// <summary>Two changes of one texture, or a change and its slot, never end up in one place: a move, and Goes into of the slot, refuse it.</summary>
    private static void MoveRefusesTwoChangesOfOneTexture()
    {
        var session = Session();
        var (group, _, two, three) = Options(session);
        var item = Hair2(session);
        var normal = Normal(item);
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");
        session.ChangeTextureIn(item, 0, 1, three, @"C:\made\up\hair_n_short.png");
        var entry = new PackEntry(group.Id, group.Options[1].Id, "2");
        var label = $"{Hair} · Normal textures";

        Require(session.WhyNotMove(entry, new PackDrop(three, null)) == Two(label, "Model › 3"),
            $"option changes: merging 2 into 3 would put two changes of the normal in 3 ({session.WhyNotMove(entry, new PackDrop(three, null))})");
        Require(session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null)) == Two(label, "Default files"),
            $"option changes: moving 2 into the default files would put its change where the slot goes ({session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null))})");
        Require(session.WhyNotPlace(normal, two) == Two(label, "Model › 2"), $"option changes: the slot can't go into an option with its own change ({session.WhyNotPlace(normal, two)})");
        session.SetPlace(normal, two);
        Require(normal.Option == null && session.Status?.Text == Two(label, "Model › 2"), "option changes: a refused slot stays where it was and says why");
    }

    /// <summary>A copied option pasted as a new one carries clones of its copies and changes, not what was put into it whole.</summary>
    private static void CopiedOptionKeepsItsChanges()
    {
        var session = Session();
        var (group, one, two, _) = Options(session);
        var item = Hair2(session);
        item.Materials.Add(new MaterialSetup { Name = "mt_c0801h0004_hir_b", Option = two });
        // The texture change is on a material 2 has no copy of (one there would take the change itself).
        var other = new MaterialSetup { Name = "mt_c0801h0004_hir_c", Textures = { new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = @"C:\made\up\hair_n_c.png" } } };
        item.Materials.Add(other);
        var second = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5)) { Meta = { Option = two } };
        session.Items.Add(second);
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        session.ChangeMaterialIn(item, 0, two);
        session.ChangeTextureIn(item, 2, 0, two, @"C:\made\up\hair_n_long.png");

        session.CopyOption(group, group.Options[1]);
        session.Paste(PackPaste.Into(group.Id));
        var made = PackPlace.Of(group.Id, group.Options[^1].Id);
        Require(group.Options.Count == 4 && item.Models.Count(m => m.Option == made && m.SourcePath == @"C:\made\up\hair_long.mdl") == 1,
            $"option changes: the pasted option has its own copy of the model ({string.Join(", ", item.Models.Select(m => m.Option))})");
        Require(item.Materials.Count(m => m.Option == made && m.Name == Hair) == 1 && item.Materials.Count(m => m.Option == made) == 1
                && item.Materials.Select(m => m.Id).Distinct().Count() == item.Materials.Count,
            "option changes: and of the material, with an id of its own, but not the material put into 2 whole");
        Require(other.Textures[0].Changes.Count(c => c.Place == made && c.SourcePath == @"C:\made\up\hair_n_long.png") == 1 && other.Textures[0].Changes.Count == 2,
            $"option changes: and the texture change ({Places(other.Textures[0])})");
        Require(second.Meta.Option == two, "option changes: an item put into 2 stays only there");
        Require(session.WhyNotPaste(PackPaste.IntoPlace(one)) == "Paste a copy onto a group. Cut an option to move what is in it.",
            $"option changes: pasting a copy onto an option says where it goes ({session.WhyNotPaste(PackPaste.IntoPlace(one))})");
    }

    /// <summary>What can't be changed in an option says why, and changes nothing.</summary>
    private static void RefusalsSaySo()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var own = item.Models[0];
        var material = item.Materials[0];
        var (diffuse, normal, mask) = (material.Textures[0], material.Textures[1], material.Textures[2]);
        var gone = PackPlace.Of(Guid.Parse("5b1e7c2a-93d4-4f60-8a1e-2c7d9f0b4e31"), Guid.Parse("c84f2e19-0a6b-47d3-b5e2-91f3a7d06c58"));

        Require(session.WhyNoChangeIn(item, own, gone) == "That option is no longer in the modpack.", "option changes: a removed option is refused");
        Require(session.WhyNoChangeIn(item, own, PackPlace.Default) == "It already goes into Default files.", "option changes: the place the model already goes into is refused");
        Require(session.WhyNoChangeIn(item, new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, UseVariants = true }, two) == "Variants can't be changed in one option."
                && session.WhyNoChangeIn(item, new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, UseDummy = true }, two) == "A dummy can't be changed in one option.",
            "option changes: a model of variants or a dummy is refused");
        Require(session.WhyNoChangeIn(item, material, mask, two) == "A placeholder can't be changed in one option.", "option changes: a placeholder texture is refused");
        Require(session.WhyNoChangeIn(item, material, new TextureSlot { Type = TextureType.Normal, UseVariants = true }, two) == "Variants can't be changed in one option.",
            "option changes: a texture of variants is refused");
        diffuse.UseDyeable = true;
        Require(session.WhyNoChangeIn(item, material, diffuse, two) == "A dyeable diffuse can't be changed in one option.", "option changes: a made-dyeable diffuse is refused");
        diffuse.UseDyeable = false;

        session.ChangeMaterialIn(item, 0, two);
        var copy = item.Materials[1];
        Require(session.WhyNoChangeIn(item, copy, copy.Textures[1], two) == $"Change it on {Hair}.",
            $"option changes: a shared texture names the material that writes it ({session.WhyNoChangeIn(item, copy, copy.Textures[1], two)})");

        session.ChangeTextureIn(item, 0, 2, two, @"C:\made\up\mask.png");
        Require(mask.Changes.Count == 0 && session.Status is { Severity: Severity.Warning, Text: "A placeholder can't be changed in one option." },
            "option changes: a refused change adds nothing and says why");
        session.ChangeModelIn(item, 0, PackPlace.Default, @"C:\made\up\other.mdl");
        Require(item.Models.Count == 1 && own.SourcePath == @"C:\made\up\old\hair.mdl", "option changes: a refused model change adds nothing");
        Require(normal.Changes.Count == 0, "option changes: nothing else changed");
    }

    /// <summary>The draft modpack keeps copies and texture changes through a save and a load, and a moved folder moves a change's file too.</summary>
    private static void DraftSaveKeepsChanges()
    {
        var settings = new StudioSettings();
        var session = new PortSession(null!, new DraftStore(settings, () => { }));
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        session.ChangeModelIn(item, 0, two, @"C:\made\up\old\hair_long.mdl");
        session.ChangeMaterialIn(item, 0, two);
        session.ChangeTextureIn(item, 0, 1, three, @"C:\made\up\old\hair_n_long.png");

        var store = new DraftStore(settings, () => { });
        store.Save([item], "Ring Mod", string.Empty);
        var how = new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects, TypeNameAssemblyFormatHandling = Newtonsoft.Json.TypeNameAssemblyFormatHandling.Simple,
        };
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(settings, how), how)!;
        var back = new DraftStore(loaded, () => { }).Restore(item.Subject, out _);
        Require(back.Models.Count == 2 && back.Models[1].Option == two && back.Materials.Count == 2 && back.Materials[1].Option == two
                && back.Materials[0].Textures[1].Changes is [{ SourcePath: @"C:\made\up\old\hair_n_long.png" } change] && change.Place == three,
            $"option changes: a saved draft keeps the model and material copies and the texture change ({Places(back.Materials[0].Textures[1])})");

        var moved = loaded.WithPathsMoved(p => p.Replace(@"C:\made\up\old\", @"C:\made\up\new\"));
        var after = moved == null ? null : new DraftStore(moved, () => { }).Restore(item.Subject, out _);
        Require(after?.Materials[0].Textures[1].Changes.SingleOrDefault()?.SourcePath == @"C:\made\up\new\hair_n_long.png",
            "option changes: moving the source folder moves a change's file too");
    }

    // ── Metadata in an option ────────────────────────────────────────────────

    private static readonly Func<RaceGender, ushort, ushort?> NoGameSkeleton = (_, _) => null;
    private static readonly Func<RaceGender, ushort, bool> AnySkeleton = (_, _) => true;

    private static string MetaPlaces(PortItem item) => string.Join(", ", item.Meta.InPlaces.Select(p => $"{p.Place}={string.Join("/", p.EstByRace.Values)}"));

    /// <summary>An option's own metadata starts as the item's rows and is read first there; the item's own place is refused, and Use the one underneath takes it away.</summary>
    private static void ChangeMetaInOption()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        item.Meta.EstByRace[MiqoF.RaceCode] = 101;
        var before = InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null);
        var gone = PackPlace.Of(Guid.Parse("6d2f0a4e-1b7c-4e95-a3d8-5f9c2e7b1a04"), Guid.Parse("e93b1c57-2d4a-4f8e-b6c0-7a1d5e3f9b28"));

        Require(session.WhyNoChangeIn(item, PackPlace.Default) == "It already goes into Default files.",
            $"option meta: the item's own place is refused ({session.WhyNoChangeIn(item, PackPlace.Default)})");
        Require(session.WhyNoChangeIn(item, gone) == "That option is no longer in the modpack.", "option meta: a removed option is refused");
        Require(session.WhyNoChangeIn(item, two) == null, "option meta: an option can have metadata of its own");

        session.ChangeMetaIn(item, two);
        var rows = item.Meta.In(two);
        Require(item.Meta.InPlaces.Count == 1 && rows != null && rows.EstByRace.GetValueOrDefault(MiqoF.RaceCode) == 101,
            $"option meta: the option starts with a copy of the item's rows ({MetaPlaces(item)})");
        if (rows != null)
            rows.EstByRace[MiqoF.RaceCode] = 202;
        Require(item.Meta.EstByRace[MiqoF.RaceCode] == 101, "option meta: editing the option's rows leaves the item's");
        Require(session.WhyNoChangeIn(item, two) == "Model › 2 already has its own metadata.",
            $"option meta: a second copy is refused ({session.WhyNoChangeIn(item, two)})");
        Require(PortSession.EffectiveHairSkeleton(item, MiqoF, two, PackPlace.Default, NoGameSkeleton, AnySkeleton) == 202
                && PortSession.EffectiveHairSkeleton(item, MiqoF, three, PackPlace.Default, NoGameSkeleton, AnySkeleton) == 101
                && PortSession.EffectiveHairSkeleton(item, MiqoF, null, PackPlace.Default, NoGameSkeleton, AnySkeleton) == 101,
            "option meta: the option's own entry is read there, the item's everywhere else");
        Require(InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null) != before, "option meta: the item's fingerprint sees it");
        Require(!item.Meta.IsEmpty && item.Meta.Clone().In(two) is { } cloned && !ReferenceEquals(cloned, rows) && cloned.EstByRace.GetValueOrDefault(MiqoF.RaceCode) == 202,
            "option meta: the item's metadata copy carries the option's rows, copied");

        session.ChangeMetaIn(item, three);
        var fingerprint = InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null);
        item.Meta.InPlaces.Reverse();
        Require(InstantEdit.Studio.Services.Live.ItemFingerprint.Of(item, [], _ => null) == fingerprint, "option meta: the fingerprint doesn't depend on the order of the places");

        Require(session.UseUnderneath(new Target(TargetKind.Meta, item.Key), two) && item.Meta.In(two) == null && item.Meta.In(three) != null,
            $"option meta: Use the one underneath takes the option's rows away and leaves the other option's ({MetaPlaces(item)})");
        Require(!session.UseUnderneath(new Target(TargetKind.Meta, item.Key), two), "option meta: with no rows there it does nothing");
    }

    /// <summary>
    /// The validator checks each model against the skeleton of its own place: the option's own entry for a copy there, and
    /// a copy loading what its race's model loads repeats nothing.
    /// </summary>
    private static void ValidatorChecksTheCopysOwnSkeleton()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        item.Meta.EstByRace[MiqoF.RaceCode] = 101;
        session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl");
        session.ChangeModelIn(item, 0, three, @"C:\made\up\hair_short.mdl");
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
            rows.EstByRace[MiqoF.RaceCode] = 909;

        var issues = new List<PortIssue>();
        PortValidator.ValidateMeta(session, item, NoGameSkeleton, (_, id) => id == 101, issues);
        int own = item.Models.FindIndex(m => m.Option == null), inTwo = item.Models.FindIndex(m => m.Option == two), inThree = item.Models.FindIndex(m => m.Option == three);
        var said = string.Join(" | ", issues.Select(i => $"{i.Severity} {i.Target.Index}: {i.Message}"));
        Require(issues.Count(i => i.Target.Index == inTwo && i.Severity == Severity.Warning && i.Message.Contains("h0909") && i.Message.Contains("Model › 2")) == 1,
            $"option meta: the copy in 2 is checked against 2's own entry, which names the option ({said})");
        Require(issues.Count(i => i.Target.Index == own && i.Message.Contains("h0101")) == 1 && !issues.Any(i => i.Target.Index == inThree),
            $"option meta: the item's model gets its line, and the copy in 3, loading the same skeleton, none ({said})");
    }

    /// <summary>An option's own metadata follows its option when it moves, is copied with it, goes when it is removed, and never meets other rows in one place.</summary>
    private static void MetaRowsFollowMovesAndRemoval()
    {
        var session = Session();
        var (group, one, two, three) = Options(session);
        var other = session.AddGroup("Other", multi: false);
        var x = session.AddOption(other, "X")!;
        var into = PackPlace.Of(other.Id, x.Id);
        var item = Hair2(session);
        session.ChangeMetaIn(item, two);
        session.ChangeMetaIn(item, three);
        var optionThree = group.Options.First(o => o.Name == "3");

        session.Move(new PackEntry(group.Id, group.Options.First(o => o.Name == "2").Id, "2"), new PackDrop(into, null));
        Require(item.Meta.In(into) != null && item.Meta.In(two) == null && item.Meta.In(three) != null && item.Meta.InPlaces.Count == 2,
            $"option meta: the rows follow their option into Other › X ({MetaPlaces(item)})");

        var entry = new PackEntry(group.Id, optionThree.Id, "3");
        const string Label = "skeleton entries";
        Require(session.WhyNotMove(entry, new PackDrop(into, null)) == Two(Label, "Other › X"),
            $"option meta: merging 3 into X would put two options' rows in one place ({session.WhyNotMove(entry, new PackDrop(into, null))})");
        Require(session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null)) == Two(Label, "Default files"),
            $"option meta: moving 3 into the default files would put its rows where the item's apply ({session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null))})");
        Require(session.WhyNotPlace(item, three) == Two(Label, "Model › 3"),
            $"option meta: the item can't go into an option with rows of its own ({session.WhyNotPlace(item, three)})");

        session.CopyOption(group, optionThree);
        session.Paste(PackPaste.Into(group.Id));
        var made = PackPlace.Of(group.Id, group.Options[^1].Id);
        Require(item.Meta.In(made) is { } pasted && !ReferenceEquals(pasted, item.Meta.In(three)) && item.Meta.InPlaces.Count == 3,
            $"option meta: a pasted copy of 3 has rows of its own ({MetaPlaces(item)})");

        session.RemoveOption(group, optionThree);
        Require(item.Meta.In(three) == null && item.Meta.InPlaces.Count == 2, $"option meta: removing 3 removes its rows ({MetaPlaces(item)})");

        // An item whose option goes lands in the default files, where rows it had for them would shadow its own.
        Require(session.SetPlace(item, one), "option meta: the item goes into 1");
        session.ChangeMetaIn(item, PackPlace.Default);
        Require(item.Meta.In(PackPlace.Default) != null, "option meta: an item in an option can have rows of its own in the default files");
        session.RemoveOption(group, group.Options.First(o => o.Name == "1"));
        Require(item.Meta.Option == null && item.Meta.In(PackPlace.Default) == null,
            $"option meta: once its option is removed the item's own rows apply in the default files ({MetaPlaces(item)})");
    }

    /// <summary>
    /// The default files' own rows for an item in an option are read last: a race neither the item nor its option sets takes
    /// them, so the validator has no "no skeleton entry" line for it.
    /// </summary>
    private static void DefaultRowsAreReadLast()
    {
        var session = Session();
        var (_, one, _, _) = Options(session);
        var item = Hair2(session);
        Require(session.SetPlace(item, one), "default rows: the item goes into 1");
        item.Meta.EstByRace[MidF.RaceCode] = 101;
        session.ChangeMetaIn(item, PackPlace.Default);
        if (item.Meta.In(PackPlace.Default) is { } rows)
            rows.EstByRace[MiqoF.RaceCode] = 707;

        var issues = new List<PortIssue>();
        PortValidator.ValidateMeta(session, item, NoGameSkeleton, (_, id) => id == 707, issues);
        var said = string.Join(" | ", issues.Select(i => $"{i.Severity}: {i.Message}"));
        Require(!issues.Any(i => i.Message.Contains("no skeleton entry")) && issues.Count(i => i.Message.Contains("h0707")) == 1,
            $"default rows: the Miqo'te model reads the default files' entry, with no false line ({said})");
        Require(PortSession.EffectiveHairSkeleton(item, MiqoF, null, one, NoGameSkeleton, AnySkeleton) == 707
                && PortSession.EffectiveHairSkeleton(item, MidF, null, one, NoGameSkeleton, AnySkeleton) == 101,
            "default rows: the item's own row first, the default files' last");
    }

    /// <summary>
    /// Removing the option of an item with rows in the default files never loses them: they become its own, under the ones it
    /// had; and an item whose only rows are the default files' can't be moved onto them.
    /// </summary>
    private static void DefaultRowsStayTheItemsOwn()
    {
        var session = Session();
        var (group, one, two, _) = Options(session);
        var item = Hair2(session);
        Require(session.SetPlace(item, one), "default rows: the item goes into 1");
        session.ChangeMetaIn(item, PackPlace.Default);
        if (item.Meta.In(PackPlace.Default) is { } only)
            only.EstByRace[MiqoF.RaceCode] = 707;
        Require(session.WhyNotPlace(item, PackPlace.Default) != null && item.Meta.In(PackPlace.Default) != null,
            $"default rows: moving the item onto the default files' rows is refused and keeps them ({session.WhyNotPlace(item, PackPlace.Default)})");
        session.RemoveOption(group, group.Options.First(o => o.Name == "1"));
        Require(item.Meta.Option == null && item.Meta.EstByRace.GetValueOrDefault(MiqoF.RaceCode) == 707 && item.Meta.InPlaces.Count == 0,
            $"default rows: the item's only rows become its own once its option goes ({string.Join(", ", item.Meta.EstByRace)}; {MetaPlaces(item)})");

        var other = Hair2(session);
        Require(session.SetPlace(other, two), "default rows: the second item goes into 2");
        other.Meta.EstByRace[MiqoF.RaceCode] = 101;
        session.ChangeMetaIn(other, PackPlace.Default);
        if (other.Meta.In(PackPlace.Default) is { } under)
        {
            under.EstByRace[MiqoF.RaceCode] = 707;
            under.EstByRace[MidF.RaceCode] = 808;
        }
        session.RemoveOption(group, group.Options.First(o => o.Name == "2"));
        Require(other.Meta.EstByRace.GetValueOrDefault(MiqoF.RaceCode) == 101 && other.Meta.EstByRace.GetValueOrDefault(MidF.RaceCode) == 808
                && other.Meta.InPlaces.Count == 0,
            $"default rows: the item's own rows stay, the default files' fill in the races it had none for ({string.Join(", ", other.Meta.EstByRace)})");
    }

    /// <summary>The draft modpack keeps an option's own metadata through a save and a load.</summary>
    private static void DraftSaveKeepsMetaRows()
    {
        var settings = new StudioSettings();
        var session = new PortSession(null!, new DraftStore(settings, () => { }));
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
        {
            rows.EstByRace[MiqoF.RaceCode] = 303;
            rows.EqpEntry = 0x1234;
        }

        new DraftStore(settings, () => { }).Save([item], "Ring Mod", string.Empty);
        var how = new Newtonsoft.Json.JsonSerializerSettings
        {
            TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects, TypeNameAssemblyFormatHandling = Newtonsoft.Json.TypeNameAssemblyFormatHandling.Simple,
        };
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(settings, how), how)!;
        var back = new DraftStore(loaded, () => { }).Restore(item.Subject, out _);
        Require(back.Meta.In(two) is { EqpEntry: 0x1234 } restored && restored.EstByRace.GetValueOrDefault(MiqoF.RaceCode) == 303 && back.Meta.InPlaces.Count == 1,
            $"option meta: a saved draft keeps the option's own rows ({MetaPlaces(back)})");
    }

    /// <summary>
    /// A gear option's own EQP entry is always written there, as its skeleton rows are: its own value, the item's when it is the
    /// same (so a lower option's can't win over it), and the game's value when it sets none over the item's.
    /// </summary>
    private static void OptionEqpIsAlwaysWritten()
    {
        var session = Session();
        var (_, one, two, three) = Options(session);
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6100, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\top.mdl" });
        session.Items.Add(item);
        item.Meta.SetEqp(0xAAAA);
        session.ChangeMetaIn(item, one);
        session.ChangeMetaIn(item, two);
        session.ChangeMetaIn(item, three);
        if (item.Meta.In(one) is { } own)
            own.EqpEntry = 0xBBBB;
        if (item.Meta.In(three) is { } reset)
            reset.EqpEntry = null;

        const ulong Vanilla = 0x1111;
        var built = PortSession.MetaInPlaces(item, session.MetaPlacesOf(item), [], (_, _) => null, Vanilla);
        string Said() => string.Join(", ", built.Select(b => $"{b.Place}={b.Eqp?.Entry:X}"));
        Require(built.Count == 3 && built.Exists(b => b.Place == one && b.Eqp is { Entry: 0xBBBB, SetId: 6100, Slot: EquipSlot.Body } && b.Est.Count == 0),
            $"option meta: an option's own EQP entry is written there ({Said()})");
        Require(built.Exists(b => b.Place == two && b.Eqp?.Entry == 0xAAAA), $"option meta: one the same as the item's is written too ({Said()})");
        Require(built.Exists(b => b.Place == three && b.Eqp?.Entry == Vanilla),
            $"option meta: one set back to the game's own writes the game's value over the item's ({Said()})");

        // Rows read with skeleton entries only: no EQP of their own, so the item's applies there, whatever it is changed to.
        var rowsOnly = new PlaceMeta { Place = one, EstByRace = { [MiqoF.RaceCode] = 3 } };
        item.Meta.InPlaces.Clear();
        item.Meta.InPlaces.Add(rowsOnly);
        item.Meta.SetEqp(0xCCCC);
        var noEqp = PortSession.MetaInPlaces(item, session.MetaPlacesOf(item), [], (_, _) => null, Vanilla);
        Require(noEqp.Count == 0, $"option meta: an option with no EQP of its own gets none when the item's changes ({string.Join(", ", noEqp.Select(b => $"{b.Place}={b.Eqp?.Entry:X}"))})");
    }

    private static PortItem GearTop(PortSession session)
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6100, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\top.mdl" });
        session.Items.Add(item);
        return item;
    }

    /// <summary>Rows an option has with no EQP of their own get one, the item's as it is now, and it is written there.</summary>
    private static void RowsWithoutEqpGetTheirOwn()
    {
        var session = Session();
        var (_, one, two, _) = Options(session);
        var item = GearTop(session);
        item.Meta.SetEqp(0xAAAA);
        var rows = new PlaceMeta { Place = one, EstByRace = { [MidF.RaceCode] = 3 } };
        item.Meta.InPlaces.Add(rows);

        Require(session.ChangeEqpIn(item, one) && rows is { OwnEqp: true, EqpEntry: 0xAAAA } && rows.EstByRace.Count == 1,
            $"option meta: Change in this option gives the rows the item's EQP as their own, the skeleton rows kept ({rows.OwnEqp}, {rows.EqpEntry:X})");
        var built = PortSession.MetaInPlaces(item, session.MetaPlacesOf(item), [], (_, _) => null, 0x1111);
        Require(built is [{ Eqp.Entry: 0xAAAA } b] && b.Place == one, $"option meta: and it is written there ({string.Join(", ", built.Select(p => $"{p.Place}={p.Eqp?.Entry:X}"))})");
        Require(!session.ChangeEqpIn(item, one) && !session.ChangeEqpIn(item, two), "option meta: rows with their own EQP, or no rows, take no second one");
    }

    /// <summary>Use the one underneath on an option's own EQP takes only it away: the skeleton rows stay, rows left with nothing go.</summary>
    private static void EqpUnderneathKeepsTheOtherRows()
    {
        var session = Session();
        var (_, one, two, _) = Options(session);
        var item = GearTop(session);
        item.Meta.SetEqp(0xAAAA);
        var rows = new PlaceMeta { Place = one, EqpEntry = 0xBBBB, OwnEqp = true, EstByRace = { [MidF.RaceCode] = 3 } };
        var eqpOnly = new PlaceMeta { Place = two, EqpEntry = 0xCCCC, OwnEqp = true };
        item.Meta.InPlaces.AddRange([rows, eqpOnly]);

        Require(session.UseEqpUnderneath(item, one) && item.Meta.In(one) is { OwnEqp: false, EqpEntry: null } kept && kept.EstByRace.Count == 1,
            $"option meta: Use the one underneath takes the option's EQP away and keeps its skeleton rows ({item.Meta.In(one)?.EqpEntry:X})");
        var built = PortSession.MetaInPlaces(item, [rows], [], (_, _) => null, 0x1111);
        Require(built.Count == 0, "option meta: then it writes no EQP there");
        Require(session.UseEqpUnderneath(item, two) && item.Meta.In(two) == null && !session.UseEqpUnderneath(item, one),
            "option meta: rows left with nothing go; without an EQP of its own there is nothing to take");
    }

    /// <summary>
    /// A change's file is written as the texture itself, whatever the slot makes its own from (a normal made from the diffuse,
    /// an alpha overlay, a made mask); a slot the dyeable diffuse makes can't be changed.
    /// </summary>
    private static void ChangedSlotWritesTheFileItself()
    {
        var slot = new TextureSlot
        {
            Type = TextureType.Normal, Postfix = "n", SourcePath = @"C:\made\up\hair_d.png", NormalSourcePath = @"C:\made\up\base_n.png",
            UseDiffuseNormal = true, UseAlphaOverlay = true, AlphaSourcePath = @"C:\made\up\alpha.png", UseMadeMask = true, UseHairDiffuseMask = true,
            Compression = TextureCompression.Bc7, Changes = { new TextureChange { Place = "a/b", SourcePath = @"C:\made\up\other.png" } },
        };
        var changed = slot.WithChange(new TextureChange { Place = "g/o", SourcePath = @"C:\made\up\long_n.png" });
        Require(changed is { SourcePath: @"C:\made\up\long_n.png", Option: "g/o", UseDiffuseNormal: false, UseAlphaOverlay: false, UseMadeMask: false,
                    UseHairDiffuseMask: false, UseVariants: false, UseWhiteDummy: false, Compression: TextureCompression.Bc7 } && changed.Changes.Count == 0
                && slot.UseDiffuseNormal && slot.Changes.Count == 1,
            "option changes: a change writes its own file as the texture, with the slot's compression, and leaves the slot as it is");

        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var material = item.Materials[0];
        material.Textures[0].UseDyeable = true;
        var index = new TextureSlot { Type = TextureType.Index, Postfix = "id", SourcePath = @"C:\made\up\id.png" };
        material.Textures.Add(index);
        material.Textures[0].DyeableKeepShading = true;
        material.Textures[2].UseWhiteDummy = false;
        material.Textures[2].SourcePath = @"C:\made\up\hair_m.png";
        Require(session.WhyNoChangeIn(item, material, index, two) == "This is made from the dyeable diffuse."
                && session.WhyNoChangeIn(item, material, material.Textures[2], two) == "This is made from the dyeable diffuse.",
            $"option changes: the index and shaded mask a dyeable diffuse makes are refused ({session.WhyNoChangeIn(item, material, index, two)})");
    }

    /// <summary>An option holding only its own metadata, or only a texture change, is not "nothing is assigned".</summary>
    private static void OwnMetaOrChangeIsNotEmpty()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var other = session.AddGroup("Other", multi: false);
        var x = PackPlace.Of(other.Id, session.AddOption(other, "X")!.Id);
        var empty = session.AddGroup("Empty", multi: false);
        session.AddOption(empty, "E");
        var item = Hair2(session);
        session.ChangeMetaIn(item, two);
        session.ChangeTextureIn(item, 0, 1, x, @"C:\made\up\hair_n_long.png");

        var issues = new List<PortIssue>();
        PortValidator.ValidatePlaces(session, issues);
        var said = string.Join(" | ", issues.Select(i => i.Message));
        Require(issues.Count(i => i.Message.Contains("nothing is assigned")) == 1 && issues.Exists(i => i.Message.StartsWith("Group Empty:"))
                && session.HasContents(two) && session.HasContents(x) && !session.HasContents(PackPlace.Of(empty.Id, empty.Options[0].Id)),
            $"option changes: only the group with nothing in it is left out; own metadata or a texture change counts ({said})");
        Require(session.HasOwnMeta(two) && !session.HasOwnMeta(x) && group.Options.Count == 3, "option meta: the option with its own rows says so");
    }

    /// <summary>A change on a slot that no longer writes a file of its own (shared, the dyeable diffuse, or made from it) is warned about.</summary>
    private static void UnusedChangeWarns()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var real = Path.Combine(Path.GetTempPath(), $"ie-option-change-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(real, [1]);
        try
        {
            session.ChangeTextureIn(item, 0, 0, two, real);
            session.ChangeTextureIn(item, 0, 1, two, real);
            var issues = new List<PortIssue>();
            PortValidator.ValidateTextureChanges(session, item, issues);
            Require(issues.Count == 0, $"option changes: changes of slots that write their own file are fine ({string.Join(" | ", issues.Select(i => i.Message))})");

            Normal(item).SharedGamePath = "chara/human/c0801/obj/hair/h0004/texture/other_n.tex";
            item.Materials[0].Textures[0].UseDyeable = true;
            PortValidator.ValidateTextureChanges(session, item, issues);
            var said = string.Join(" | ", issues.Select(i => $"{i.Severity} {i.Target.SubIndex}: {i.Message}"));
            Require(issues.Count == 2 && issues.All(i => i.Severity == Severity.Warning && i.Message.Contains("Model › 2's own file for this texture isn't used."))
                    && issues.Exists(i => i.Target.SubIndex == 0) && issues.Exists(i => i.Target.SubIndex == 1),
                $"option changes: a change on a shared slot or the dyeable diffuse is warned about, not skipped silently ({said})");

            // Each warning offers a Fix that takes the unused change away; checked again, nothing is left to warn about.
            Require(issues.All(i => i.Fix != null), "option changes: the unused change's warning offers a fix");
            foreach (var issue in issues)
                issue.Fix?.Apply();
            var after = new List<PortIssue>();
            PortValidator.ValidateTextureChanges(session, item, after);
            Require(after.Count == 0 && item.Materials[0].Textures.All(t => t.Changes.Count == 0),
                $"option changes: the fix removes the option's file for the slot ({string.Join(" | ", after.Select(i => i.Message))})");

            // A slot switched to variants keeps its change, unused: warned about with the same Fix.
            Normal(item).SharedGamePath = string.Empty;
            session.ChangeTextureIn(item, 0, 1, two, real);
            Normal(item).UseVariants = true;
            var variants = new List<PortIssue>();
            PortValidator.ValidateTextureChanges(session, item, variants);
            Require(variants is [{ Severity: Severity.Warning, Fix: not null }] && variants[0].Target.SubIndex == 1,
                $"option changes: a change on a slot switched to variants is warned about ({string.Join(" | ", variants.Select(i => i.Message))})");
        }
        finally
        {
            File.Delete(real);
        }
    }

    /// <summary>A texture change whose file is missing is an error on its texture, naming the option.</summary>
    private static void ChangeWithMissingFileIsAnError()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        var real = Path.Combine(Path.GetTempPath(), $"ie-option-change-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(real, [1]);
        try
        {
            session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\missing_n.png");
            session.ChangeTextureIn(item, 0, 0, two, real);
            var issues = new List<PortIssue>();
            PortValidator.ValidateTextureChanges(session, item, issues);
            var said = string.Join(" | ", issues.Select(i => $"{i.Severity} {i.Target}: {i.Message}"));
            Require(issues.Count == 1 && issues[0].Severity == Severity.Error && issues[0].Target == new Target(TargetKind.Texture, item.Key, 0, 1)
                    && issues[0].Message.Contains("Model › 2"),
                $"option changes: a change with a missing file is an error on its texture, naming the option; one whose file is there is fine ({said})");
        }
        finally
        {
            File.Delete(real);
        }
    }

    // ── Scenarios ────────────────────────────────────────────────────────────

    /// <summary>Sorting by race keeps each race's own model ahead of the copies options have of it, and copies in the order they had.</summary>
    private static void SortKeepsCopiesApart()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        var inThree = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, Option = three, SourcePath = "three.mdl" };
        var own     = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = "own.mdl" };
        var inTwo   = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, Option = two, SourcePath = "two.mdl" };
        var mid     = new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = "mid.mdl" };
        item.Models.AddRange([inThree, own, inTwo, mid]);
        session.Items.Add(item);

        session.SortModels(item);
        Require(item.Models.SequenceEqual([mid, own, inThree, inTwo]),
            $"option changes: sorting puts the race code first, then the item's own model, then copies as they were ({string.Join(", ", item.Models.Select(m => m.SourcePath))})");
        session.SortModels(item);
        Require(item.Models.SequenceEqual([mid, own, inThree, inTwo]), "option changes: sorting again changes nothing");
    }

    /// <summary>A weapon keeps one model in its own place and its copy in an option when it loads, both under the weapon race.</summary>
    private static void WeaponCopySurvivesLoad()
    {
        var session = Session();
        var blade = session.AddGroup("Blade", multi: false);
        var longer = PackPlace.Of(blade.Id, session.AddOption(blade, "Long")!.Id);
        var item = new PortItem(new WeaponSubject(new WeaponModel(9101, "Test Sword", 0, "Sword", 201, 1, 1, false)));
        var own = new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = "sword.mdl" };
        var twin = new RaceModelEntry { SourcePath = "twin.mdl" };
        var copy = new RaceModelEntry { SourcePath = "sword_long.mdl", Option = longer };
        item.Models.AddRange([own, twin, copy]);
        session.Items.Add(item);

        session.EnsureFixedModel(item);
        var weapon = GameDataService.WeaponRace;
        Require(item.Models.SequenceEqual([own, copy]) && item.Models.All(m => m.RaceGender == weapon) && copy.Option == longer,
            $"option changes: a weapon keeps its own model and the Long option's copy, and drops a second model in its own place ({string.Join(", ", item.Models.Select(m => $"{m.SourcePath} {m.RaceGender.DisplayName}"))})");

        var empty = new PortItem(new WeaponSubject(new WeaponModel(9102, "Test Shield", 0, "Shield", 202, 1, 1, true)));
        session.EnsureFixedModel(empty);
        Require(empty.Models.Count == 1 && empty.Models[0].RaceGender == weapon, "option changes: a weapon without a model still gets one");

        var face = new PortItem(new FeatureSubject(SubjectKind.Face, MiqoF, 1));
        var faceOwn = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = "face.mdl" };
        var faceCopy = new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = "face_long.mdl", Option = longer };
        face.Models.AddRange([faceOwn, faceCopy]);
        session.EnsureFixedModel(face);
        Require(face.Models.SequenceEqual([faceOwn, faceCopy]), "option changes: a face keeps its own model and its copy in an option");
    }

    /// <summary>A copy in an option can be removed, also of the base race and of a weapon; the item's own model stays.</summary>
    private static void BaseRaceCopyCanBeRemoved()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var (item, own, copy) = HairWithCopy(session, two);

        session.RemoveModel(item, item.Models.IndexOf(own));
        Require(item.Models.Contains(own), "option changes: the base race's own model still can't be removed");
        session.RemoveModel(item, item.Models.IndexOf(copy));
        Require(item.Models.SequenceEqual([own]), "option changes: the base race's copy in an option can be removed");

        own.Option = two;
        session.RemoveModel(item, 0);
        Require(item.Models.SequenceEqual([own]), "option changes: the only model of the base race, put into an option, is no copy and stays");

        var blade = session.AddGroup("Blade", multi: false);
        var longer = PackPlace.Of(blade.Id, session.AddOption(blade, "Long")!.Id);
        var sword = new PortItem(new WeaponSubject(new WeaponModel(9103, "Test Sword", 0, "Sword", 203, 1, 1, false)));
        var swordOwn = new RaceModelEntry { SourcePath = "sword.mdl" };
        var swordCopy = new RaceModelEntry { SourcePath = "sword_long.mdl", Option = longer, IsOptionCopy = true };
        sword.Models.AddRange([swordOwn, swordCopy]);
        session.Items.Add(sword);
        session.RemoveModel(sword, 0);
        session.RemoveModel(sword, sword.Models.IndexOf(swordCopy));
        Require(sword.Models.SequenceEqual([swordOwn]), "option changes: a weapon's copy can be removed and its own model stays");
    }

    /// <summary>Merging a group, or dropping an option, that brings a copy into the option holding the item's own model is refused.</summary>
    private static void MergeRefusesTwoModelsOfOneRace()
    {
        var session = Session();
        var (model, one, two, _) = Options(session);
        var other = session.AddGroup("Other", multi: false);
        var otherOne = session.AddOption(other, "1")!;
        var (item, own, copy) = HairWithCopy(session, PackPlace.Of(other.Id, otherOne.Id));
        item.Meta.Option = one;
        var expected = Two("Miqo'te (Female) models", "Model › 1");

        var group = new PackEntry(other.Id, null, "Other");
        var option = new PackEntry(other.Id, otherOne.Id, "1");
        Require(session.WhyNotMove(group, new PackDrop(null, model.Id)) == expected,
            $"option changes: merging Other into Model would put two models of one race into Model › 1 ({session.WhyNotMove(group, new PackDrop(null, model.Id))})");
        Require(session.WhyNotMove(option, new PackDrop(one, null)) == expected && session.MoveHint(option, new PackDrop(one, null)).Length == 0,
            $"option changes: dropping Other › 1 onto Model › 1 is refused and offers no hint ({session.WhyNotMove(option, new PackDrop(one, null))})");

        session.Move(group, new PackDrop(null, model.Id));
        Require(session.FindGroup(other.Id) != null && copy.Option == PackPlace.Of(other.Id, otherOne.Id) && session.Status?.Text == expected,
            "option changes: a refused merge leaves the groups and the copy as they were, and says why");

        Require(session.WhyNotMove(option, new PackDrop(two, null)) == null, "option changes: Other › 1 can still join Model › 2");
        session.Move(option, new PackDrop(two, null));
        Require(copy.Option == two && own.Option == null && item.Meta.Option == one, $"option changes: the copy follows its option into Model › 2 ({copy.Option})");
    }

    /// <summary>Moving an option holding a material's copy into the default files, where the material itself is, is refused; by drag and by cut and paste.</summary>
    private static void MoveToDefaultRefusesTwoMaterialsOfOneName()
    {
        var session = Session();
        var colour = session.AddGroup("Colour", multi: false);
        var red = session.AddOption(colour, "Red")!;
        var blue = session.AddOption(colour, "Blue")!;
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 9104, Name = "Test Top", ModelId = 6100, Slot = EquipSlot.Body }));
        var material = new MaterialSetup { Name = Top };
        item.Materials.Add(material);
        var copy = MaterialCopy.IntoPlace(material, item.Subject, PackPlace.Of(colour.Id, red.Id));
        item.Materials.Add(copy);
        session.Items.Add(item);
        var expected = Two($"{Top} materials", "Default files");

        var entry = new PackEntry(colour.Id, red.Id, "Red");
        Require(session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null)) == expected,
            $"option changes: moving Red into the default files would put two {Top} there ({session.WhyNotMove(entry, new PackDrop(PackPlace.Default, null))})");
        session.Move(entry, new PackDrop(PackPlace.Default, null));
        Require(colour.Find(red.Id) != null && copy.Option == PackPlace.Of(colour.Id, red.Id), "option changes: the refused move leaves Red and its copy");

        session.CutOption(colour, red);
        Require(session.WhyNotPaste(PackPaste.IntoPlace(PackPlace.Default)) == expected, "option changes: pasting the cut Red into the default files is refused too");
        session.Paste(PackPaste.IntoPlace(PackPlace.Default));
        Require(colour.Find(red.Id) != null && copy.Option == PackPlace.Of(colour.Id, red.Id) && session.Status?.Text == expected,
            "option changes: the refused paste leaves Red and its copy, and says why");

        Require(session.WhyNotMove(new PackEntry(colour.Id, blue.Id, "Blue"), new PackDrop(PackPlace.Default, null)) == null,
            "option changes: an option without copies still moves into the default files");
    }

    /// <summary>The inspector's Goes into refuses a place that already holds a copy of the model or material, and going back with the item when the item's place does.</summary>
    private static void GoesIntoRefusesAPlaceWithACopy()
    {
        var session = Session();
        var (_, one, two, three) = Options(session);
        var (item, own, copy) = HairWithCopy(session, two);
        var material = item.Materials[0];
        var materialCopy = MaterialCopy.IntoPlace(material, item.Subject, three);
        item.Materials.Add(materialCopy);

        var models = Two("Miqo'te (Female) models", "Model › 2");
        Require(session.WhyNotPlace(own, two) == models, $"option changes: the own model can't go into the option with its copy ({session.WhyNotPlace(own, two)})");
        Require(session.WhyNotPlace(copy, null) == Two("Miqo'te (Female) models", "Default files"),
            $"option changes: the copy can't go back with the item ({session.WhyNotPlace(copy, null)})");
        Require(session.WhyNotPlace(copy, PackPlace.Default) != null, "option changes: the copy can't go into the default files either");
        Require(session.WhyNotPlace(copy, two) == null && session.WhyNotPlace(copy, three) == null && session.WhyNotPlace(own, one) == null,
            "option changes: a place without the race's other model is fine");

        session.SetPlace(own, two);
        Require(own.Option == null && session.Status is { Severity: Severity.Warning } status && status.Text == models,
            "option changes: a refused Goes into leaves the model where it was and says why");
        session.SetPlace(copy, three);
        Require(copy.Option == three, "option changes: the copy can move to another option");

        var materials = Two($"{Hair} materials", "Default files");
        Require(session.WhyNotPlace(materialCopy, null) == materials && session.WhyNotPlace(materialCopy, PackPlace.Default) == materials,
            $"option changes: the material's copy can't go where the material is ({session.WhyNotPlace(materialCopy, null)})");
        Require(session.WhyNotPlace(material, three) == Two($"{Hair} materials", "Model › 3"), "option changes: the material can't go into the option with its copy");
        session.SetPlace(materialCopy, PackPlace.Default);
        Require(materialCopy.Option == three, "option changes: a refused material stays in its option");
        session.SetPlace(materialCopy, one);
        Require(materialCopy.Option == one, "option changes: the material's copy can move to another option");
    }

    /// <summary>An item put into the option that holds its copy of a model or a material is refused.</summary>
    private static void ItemDroppedOnItsCopysOptionIsRefused()
    {
        var session = Session();
        var (_, one, two, three) = Options(session);
        var (item, _, _) = HairWithCopy(session, two);
        item.Materials.Add(MaterialCopy.IntoPlace(item.Materials[0], item.Subject, three));

        var models = Two("Miqo'te (Female) models", "Model › 2");
        Require(session.WhyNotPlace(item, two) == models, $"option changes: the hair can't go into the option with its model's copy ({session.WhyNotPlace(item, two)})");
        Require(!session.SetPlace(item, two) && item.Meta.Option == null && session.Status?.Text == models,
            "option changes: a refused item stays in the default files and says why");
        Require(session.WhyNotPlace(item, three) == Two($"{Hair} materials", "Model › 3"),
            "option changes: the hair can't go into the option with its material's copy");
        Require(session.SetPlace(item, one) && item.Meta.Option == one, "option changes: the hair can still go into an option without its copies");
        Require(session.WhyNotPlace(item, two) == models, "option changes: from there, the option with its copy is still refused");
    }
}
