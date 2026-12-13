using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An option's own copy is marked as one when it is made (or read), not guessed from where it is: an original that lives
/// in an option stays the original beside its copies. Removing or joining options keeps each kind where it belongs: a copy
/// goes with its option, an original comes back with its item, and a copy joined into the item's own place replaces the
/// item's own part there, while one the item falls back onto gives way to it.
/// </summary>
internal static partial class OptionChangeScenarios
{
    private static void RunCopies()
    {
        AnOriginalInAnOptionStaysTheOriginal();
        CopyOfAnOptionsMaterialWritesItsTextures();
        CopyForAnotherItemLeavesTheChanges();
        SavedCopiesAreMarkedOnLoad();
        LastOriginalGoneLeavesNoCopy();
        RemovedOptionsCopiesGoOriginalsReturn();
        JoinIntoTheItemsOwnPlaceReplacesItsOwnPart();
        FallingBackKeepsTheOwnPart();
        RefusedModelChangeChangesNothing();
        RemovedViewLetsGo();
        VariantOpensAsItselfInItsOption();
        DefaultRowsOfAnItemInAnOptionShow();
        PartsMoveToDefaultIsRefusedWhereAMoveIs();
        OneCopyTakesTheOriginalsPlace();
        CopyTakesTheOptionsOwnFile();
        CopySharesSlotByItsOwnPlace();
        TakenChangeIsTheFileItself();
        PasteFindsTheChangeByType();
        PromotedCopyWritesWhatItRead();
        SlotOfACopiedMaterialIsChangedOnTheCopy();
        JoinReplacingAnOriginalLeavesNoSlotReadingIt();
    }

    /// <summary>A normal made from the diffuse, changed in option 3: option 3's copy takes the change's file as the normal itself.</summary>
    private static void TakenChangeIsTheFileItself()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        item.Materials[0].Option = two;
        var normal = Normal(item);
        normal.UseDiffuseNormal = normal.UseAlphaOverlay = normal.UseMadeMask = normal.UseHairDiffuseMask = true;
        normal.Changes.Add(new TextureChange { Place = three, SourcePath = @"C:\made\up\hair_n_three.png" });
        session.ChangeMaterialIn(item, 0, three);
        var taken = item.Materials.Single(m => m.Option == three).Textures[1];
        Require(taken is { SourcePath: @"C:\made\up\hair_n_three.png", UseDiffuseNormal: false, UseAlphaOverlay: false, UseMadeMask: false, UseHairDiffuseMask: false, Option: null },
            $"option copies: the taken change is the normal itself, made from nothing else ({taken.UseDiffuseNormal}, {taken.UseAlphaOverlay}, {taken.UseMadeMask}, {taken.UseHairDiffuseMask}, {taken.Option})");
    }

    /// <summary>
    /// Material copied, then a slot added in front of its normal: pasted into option 3, the copy's normal still takes option 3's
    /// change of the normal, found by its type, not its position.
    /// </summary>
    private static void PasteFindsTheChangeByType()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        item.Materials[0].Option = two;
        Normal(item).Changes.Add(new TextureChange { Place = three, SourcePath = @"C:\made\up\hair_n_three.png" });
        session.CopyMaterial(item, 0);
        item.Materials[0].Textures.Insert(0, new TextureSlot { Type = TextureType.Specular, Postfix = "s", SourcePath = @"C:\made\up\hair_s.png" });
        session.PasteMaterialInto(three);
        var copy = item.Materials.Single(m => m.Option == three);
        var normal = item.Materials[0].Textures.Single(t => t.Type == TextureType.Normal);
        Require(copy.Textures.Single(t => t.Type == TextureType.Normal).SourcePath == @"C:\made\up\hair_n_three.png" && normal.Changes.Count == 0
                && copy.Textures.Single(t => t.Type == TextureType.Diffuse).SourcePath == @"C:\made\up\old\hair_d.png",
            $"option copies: a paste takes the normal's change by its type ({string.Join(", ", copy.Textures.Select(t => $"{t.Type}={Path.GetFileName(t.SourcePath)}"))}; {normal.Changes.Count} change(s))");
    }

    /// <summary>
    /// The default files' material, copied into options 2 and 3 (reading its textures), removed: the promoted copy and the other
    /// one write those textures themselves, from the same files.
    /// </summary>
    private static void PromotedCopyWritesWhatItRead()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        session.ChangeMaterialIn(item, 0, two);
        session.ChangeMaterialIn(item, 0, three);
        Require(item.Materials.Where(m => m.IsOptionCopy).All(m => m.Textures[0].IsShared), "option copies: the copies read the original's textures at first");
        session.RemoveMaterial(item, 0);
        string Said() => string.Join("; ", item.Materials.Select(m => $"{m.Option}{(m.IsOptionCopy ? " copy" : "")}: {string.Join(", ", m.Textures.Select(t => t.IsShared ? "shared" : Path.GetFileName(t.SourcePath)))}"));
        Require(item.Materials.Count == 2 && item.Materials.Count(m => !m.IsOptionCopy) == 1
                && item.Materials.All(m => !m.Textures[0].IsShared && m.Textures[0].SourcePath == @"C:\made\up\old\hair_d.png"
                                          && !m.Textures[1].IsShared && m.Textures[1].SourcePath == @"C:\made\up\old\hair_n.png"),
            $"option copies: with the original gone, no slot reads what nothing writes ({Said()})");
    }

    /// <summary>
    /// A material put whole into option b, with copies in a and c reading its normal: a joining b replaces it with a's copy,
    /// and neither copy reads the normal nothing writes any more; each writes the file it kept.
    /// </summary>
    private static void JoinReplacingAnOriginalLeavesNoSlotReadingIt()
    {
        var ids = new PackIds([]);
        OptionRef a = new("#0", "#0"), b = new("#1", "#0"), c = new("#2", "#0"), bNow = new("#0", "#0"), cNow = new("#1", "#0");
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair.mdl", MaterialLinks = [0] });
        const string NormalPath = "chara/human/c1801/obj/hair/h0004/texture/hair_n.tex";
        MaterialSetup Made(OptionRef where, bool copy, string normal) => new()
        {
            Name = Hair, Option = ids.Place(where), IsOptionCopy = copy,
            Textures = { new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = normal } },
        };
        var whole = Made(b, false, @"C:\made\up\hair_n.png");
        var inA = Made(a, true, @"C:\made\up\hair_n_a.png");
        var inC = Made(c, true, @"C:\made\up\hair_n_c.png");
        foreach (var copy in new[] { inA, inC })
            (copy.Textures[0].SharedFrom, copy.Textures[0].SharedGamePath) = (whole.Id, NormalPath);
        item.Materials.AddRange([whole, inA, inC]);

        ModStore.FollowPlaces([item], [a], new Dictionary<OptionRef, OptionRef> { [b] = bNow, [c] = cNow }, new Dictionary<OptionRef, OptionRef> { [a] = bNow });
        string Said() => string.Join("; ", item.Materials.Select(m => $"{m.Option}{(m.IsOptionCopy ? " copy" : "")}: {(m.Textures[0].IsShared ? "shared" : Path.GetFileName(m.Textures[0].SourcePath))}"));
        Require(item.Materials.Count == 2 && !item.Materials.Contains(whole)
                && item.Materials.Single(m => m.Option == ids.Place(bNow)).Textures[0] is { IsShared: false, SourcePath: @"C:\made\up\hair_n_a.png" }
                && item.Materials.Single(m => m.Option == ids.Place(cNow)).Textures[0] is { IsShared: false, SourcePath: @"C:\made\up\hair_n_c.png" },
            $"mod window join: with the original replaced, no slot reads what nothing writes ({Said()})");
    }

    /// <summary>A slot of a material option 2 has its own copy of can't be changed in option 2: the copy's slot is changed there.</summary>
    private static void SlotOfACopiedMaterialIsChangedOnTheCopy()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        session.ChangeMaterialIn(item, 0, two);
        Require(session.WhyNoChangeIn(item, item.Materials[0], Normal(item), two) == $"Change it on this option's own {Hair}.",
            $"option copies: a change of the original's slot in option 2 is refused ({session.WhyNoChangeIn(item, item.Materials[0], Normal(item), two)})");
    }

    /// <summary>
    /// A material in option 2 whose normal option 3 already writes its own file for: "Change in this option" in option 3 (and a
    /// paste into it) gives the copy's normal that file, and the change goes, so two files aren't written at one path there.
    /// The copy says where it was copied from.
    /// </summary>
    private static void CopyTakesTheOptionsOwnFile()
    {
        foreach (var paste in new[] { false, true })
        {
            var session = Session();
            var (_, _, two, three) = Options(session);
            var item = Hair2(session);
            var material = item.Materials[0];
            material.Option = two;
            Normal(item).Changes.Add(new TextureChange { Place = three, SourcePath = @"C:\made\up\hair_n_three.png" });
            if (paste)
            {
                session.CopyMaterial(item, 0);
                session.PasteMaterialInto(three);
            }
            else
                session.ChangeMaterialIn(item, 0, three);
            var how = paste ? "pasted" : "changed";
            var copy = item.Materials.Single(m => m.Option == three);
            Require(copy.Textures[1] is { IsShared: false, SourcePath: @"C:\made\up\hair_n_three.png" } && Normal(item).Changes.Count == 0,
                $"option copies, {how}: the copy's normal takes option 3's own file, and the change goes ({copy.Textures[1].SourcePath}, {Normal(item).Changes.Count} change(s))");
            Require(copy.CopiedFrom == two, $"option copies, {how}: the copy was copied from option 2 ({copy.CopiedFrom})");
        }
    }

    /// <summary>
    /// Whether a copy's slot reads the original's texture goes by the slot's own place: one written in the default files is read,
    /// one written in an option is written again, whatever place the material itself has.
    /// </summary>
    private static void CopySharesSlotByItsOwnPlace()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        var material = item.Materials[0];
        material.Option = two;
        material.Textures[1].Option = PackPlace.Default;   // the normal is written in the default files
        session.ChangeMaterialIn(item, 0, three);
        var copy = item.Materials.Single(m => m.Option == three);
        Require(!copy.Textures[0].IsShared && copy.Textures[1].IsShared,
            $"option copies: the diffuse in option 2 is written again, the normal in the default files is read ({string.Join(", ", copy.Textures.Select(t => t.IsShared ? "shared" : "own"))})");

        var other = Hair2(Session());
        var inDefault = Session();
        var (_, _, otherTwo, otherThree) = Options(inDefault);
        inDefault.Items.Add(other);
        other.Materials[0].Textures[0].Option = otherTwo;   // the diffuse is written in option 2
        inDefault.ChangeMaterialIn(other, 0, otherThree);
        var second = other.Materials.Single(m => m.Option == otherThree);
        Require(!second.Textures[0].IsShared && second.Textures[1].IsShared,
            $"option copies: a material in the default files with its diffuse in option 2: that one is written again ({string.Join(", ", second.Textures.Select(t => t.IsShared ? "shared" : "own"))})");

        var third = Hair2(Session());
        var inThree = Session();
        var (_, _, threeTwo, threeThree) = Options(inThree);
        inThree.Items.Add(third);
        third.Materials[0].Option = threeTwo;
        third.Materials[0].Textures[0].Option = threeThree;   // the diffuse is written in option 3, where the copy goes
        inThree.ChangeMaterialIn(third, 0, threeThree);
        var intoThree = third.Materials.Single(m => m.Option == threeThree);
        Require(intoThree.Textures[0].IsShared && !intoThree.Textures[1].IsShared,
            $"option copies: a diffuse written in option 3 itself is read by option 3's copy, not written there twice ({string.Join(", ", intoThree.Textures.Select(t => t.IsShared ? "shared" : "own"))})");
    }

    /// <summary>
    /// Copies of the Miqo'te model and the material in options 2 and 3, and the originals removed: the first copy of each
    /// becomes the original, the other stays its copy. Removing option 2 and then option 3 leaves one Miqo'te model and one
    /// material, not two.
    /// </summary>
    private static void OneCopyTakesTheOriginalsPlace()
    {
        var session = Session();
        var (group, _, two, three) = Options(session);
        var item = TopWithRaceIn(session, PackPlace.Default);
        item.Models.Single(m => m.RaceGender == MiqoF).Option = null;
        item.Materials.Add(new MaterialSetup { Name = Top });
        int Miqo() => item.Models.FindIndex(m => m.RaceGender == MiqoF && !m.IsOptionCopy);
        session.ChangeModelIn(item, Miqo(), two, @"C:\made\up\top_miqo_two.mdl");
        session.ChangeModelIn(item, Miqo(), three, @"C:\made\up\top_miqo_three.mdl");
        session.ChangeMaterialIn(item, 0, two);
        session.ChangeMaterialIn(item, 0, three);
        session.RemoveModel(item, Miqo());
        session.RemoveMaterial(item, item.Materials.FindIndex(m => !m.IsOptionCopy));
        string Models() => string.Join(", ", item.Models.Where(m => m.RaceGender == MiqoF).Select(m => $"{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        string Materials() => string.Join(", ", item.Materials.Select(m => $"{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        Require(item.Models.Count(m => m.RaceGender == MiqoF && !m.IsOptionCopy) == 1 && item.Materials.Count(m => !m.IsOptionCopy) == 1,
            $"lone copies: with the originals removed, one copy of each becomes the original ({Models()}; {Materials()})");

        session.RemoveOption(group, group.Options.First(o => PackPlace.Of(group.Id, o.Id) == two));
        session.RemoveOption(group, group.Options.First(o => PackPlace.Of(group.Id, o.Id) == three));
        Require(item.Models.Count(m => m.RaceGender == MiqoF) == 1 && item.Materials.Count == 1,
            $"lone copies: removing both options leaves one Miqo'te model and one material ({Models()}; {Materials()})");
    }

    /// <summary>"Move item to Default files" of a Parts group leaves an item that can't go there, as a drop would; one that can goes.</summary>
    private static void PartsMoveToDefaultIsRefusedWhereAMoveIs()
    {
        var session = Session();
        var (_, one, _, _) = Options(session);
        var top = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 6101, Name = "Ring Mod Top", ModelId = 6100, Slot = EquipSlot.Body }));
        session.Items.Add(top);
        Require(session.SetPlace(top, one), "parts move: the top goes into option 1");
        top.Meta.InPlaces.Add(new PlaceMeta { Place = PackPlace.Default, EqpEntry = 5, OwnEqp = true });
        var view = new InstantEdit.Studio.Services.PartsGroupView(Guid.NewGuid(), EquipSlot.Body, 6100, [top.Key], "Ring Mod Top", "Parts", "Parts",
            [], false, InstantEdit.Studio.Services.PartsProblem.InOption, [], [top.Key]);
        Require(session.MoveToDefault(view).Count == 0 && session.PlaceOf(top) == one,
            $"parts move: with rows of its own in the default files the top stays in option 1 ({session.Label(session.PlaceOf(top))})");
        top.Meta.InPlaces.Clear();
        Require(session.MoveToDefault(view) is [var moved] && moved == top && session.PlaceOf(top) == PackPlace.Default,
            "parts move: without them it goes into the default files");
    }

    /// <summary>An item in an option with rows of its own in the default files: they count as changed there, and picked from there they are those rows.</summary>
    private static void DefaultRowsOfAnItemInAnOptionShow()
    {
        var session = Session();
        var (_, one, two, _) = Options(session);
        var item = Hair2(session);
        Require(session.SetPlace(item, one), "default rows: the item goes into option 1");
        item.Meta.InPlaces.Add(new PlaceMeta { Place = PackPlace.Default, EstByRace = { ["c0201"] = 3 } });
        var changed = InstantEdit.Studio.Services.Nodes.SetupSceneBuilder.ChangedIn(session, item, new Target(TargetKind.Meta, item.Key));
        Require(changed.Contains(PackPlace.Default), $"default rows: the default files count among the places with rows of their own ({string.Join(", ", changed)})");
        Require(session.AccessOf(new Target(TargetKind.Meta, item.Key), two, PackPlace.Default) is { ReadOnly: true, From: "" },
            $"default rows: picked from the default files, they are the default files' rows ({session.AccessOf(new Target(TargetKind.Meta, item.Key), two, PackPlace.Default)?.FromLabel})");
    }

    /// <summary>A part picked in an option's view is no longer seen from it once the option is removed: the inspector isn't stuck read only.</summary>
    private static void RemovedViewLetsGo()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var item = Hair2(session);
        session.SelectIn(new Target(TargetKind.Material, item.Key, 0), two);
        Require(session.SelectedIn == two && session.Access is { ReadOnly: true }, "option view: the default files' material is read only in option 2");
        session.RemoveOption(group, group.Options[1]);
        Require(session.SelectedIn == null && session.Access == null, $"option view: with option 2 removed it is no longer seen from it ({session.SelectedIn})");
    }

    /// <summary>A model or texture of variants picked in the view of one of its group's options opens as it does anywhere else: editable, with no "From" line.</summary>
    private static void VariantOpensAsItselfInItsOption()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var item = Hair2(session);
        item.Models[0].UseVariants = true;
        item.Models[0].VariantGroup = group.Id;
        Normal(item).UseVariants = true;
        Normal(item).VariantGroup = group.Id;
        Require(session.AccessOf(new Target(TargetKind.Model, item.Key, 0), two) == null && session.AccessOf(new Target(TargetKind.Texture, item.Key, 0, 1), two) == null,
            $"option view: variants open as themselves in their group's option ({session.AccessOf(new Target(TargetKind.Model, item.Key, 0), two)?.WhyNot})");
        var other = session.AddGroup("Other", multi: false);
        var elsewhere = PackPlace.Of(other.Id, session.AddOption(other, "A")!.Id);
        Require(session.AccessOf(new Target(TargetKind.Model, item.Key, 0), elsewhere) is { ReadOnly: true },
            "option view: in another group's option they are still read only");
    }

    /// <summary>A Midlander and Miqo'te top in the default files: the Midlander's model there, the Miqo'te's wholly in <paramref name="place"/>.</summary>
    private static PortItem TopWithRaceIn(PortSession session, string place)
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 6100, Name = "Ring Mod Top", ModelId = 6100, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\top_mid.mdl" });
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\top_miqo.mdl", Option = place });
        session.Items.Add(item);
        return item;
    }

    /// <summary>
    /// A race model and a material that live wholly in option 2, each changed in option 3: the copies are marked, and
    /// option 2 offers no "Use the one underneath" for its originals. Removing option 2 brings the originals back to the
    /// item and keeps option 3's copies.
    /// </summary>
    private static void AnOriginalInAnOptionStaysTheOriginal()
    {
        var session = Session();
        var (group, _, two, three) = Options(session);
        var item = TopWithRaceIn(session, two);
        var material = new MaterialSetup { Name = Top, Option = two };
        item.Materials.Add(material);
        int miqo = item.Models.FindIndex(m => m.RaceGender == MiqoF);
        var original = item.Models[miqo];

        session.ChangeModelIn(item, miqo, three, @"C:\made\up\top_miqo_three.mdl");
        session.ChangeMaterialIn(item, 0, three);
        var modelCopy = item.Models.Single(m => m.Option == three);
        var materialCopy = item.Materials.Single(m => m.Option == three);
        Require(session.IsCopy(item, modelCopy) && session.IsCopy(item, materialCopy) && !session.IsCopy(item, original) && !session.IsCopy(item, material),
            "option copies: the copies made in option 3 are copies, the originals in option 2 are not");
        var originalAt = new Target(TargetKind.Model, item.Key, item.Models.IndexOf(original));
        Require(!session.ChangesIn(originalAt, two) && !session.ChangesIn(new Target(TargetKind.Material, item.Key, 0), two),
            "option copies: option 2 changes nothing of its own originals, so it offers no Use the one underneath");
        Require(!session.UseUnderneath(originalAt, two) && item.Models.Contains(original) && !session.UseUnderneath(new Target(TargetKind.Material, item.Key, 0), two)
                && item.Materials.Contains(material),
            "option copies: and Use the one underneath there deletes no original");

        session.RemoveOption(group, group.Options[1]);
        Require(item.Models.Contains(original) && original.Option == null && item.Models.Contains(modelCopy) && modelCopy.Option == three,
            $"option copies: removing option 2 brings its model back to the item and keeps option 3's copy ({string.Join(", ", item.Models.Select(m => $"{m.RaceGender.RaceCode}@{m.Option}"))})");
        Require(item.Materials.Contains(material) && material.Option == null && item.Materials.Contains(materialCopy),
            $"option copies: and its material too ({string.Join(", ", item.Materials.Select(m => $"{m.Option}"))})");
    }

    /// <summary>
    /// "Change in this option" on a material that lives in option 2: the copy writes its own textures in option 3, since
    /// option 2's aren't there while only option 3 is on. A slot that reads another material's texture, or one of variants,
    /// still reads what is written for it. A material in the default files is copied reading its textures, as before.
    /// </summary>
    private static void CopyOfAnOptionsMaterialWritesItsTextures()
    {
        var session = Session();
        var (_, _, two, three) = Options(session);
        var item = Hair2(session);
        var material = item.Materials[0];
        material.Option = two;
        material.Textures[2] = new TextureSlot { Type = TextureType.Mask, Postfix = "m", SharedGamePath = "chara/human/c0801/obj/hair/h0004/texture/other_m.tex" };
        material.Textures.Add(new TextureSlot { Type = TextureType.Specular, Postfix = "s", UseVariants = true, VariantGroup = Guid.NewGuid() });

        session.ChangeMaterialIn(item, 0, three);
        var copy = item.Materials.Single(m => m.Option == three);
        Require(!copy.Textures[0].IsShared && copy.Textures[0].SourcePath == @"C:\made\up\old\hair_d.png"
                && !copy.Textures[1].IsShared && copy.Textures[1].SourcePath == @"C:\made\up\old\hair_n.png",
            $"option copies: a copy of option 2's material writes its own textures from the same files ({string.Join(", ", copy.Textures.Select(t => t.IsShared ? "shared" : t.SourcePath))})");
        Require(copy.Textures[2].SharedGamePath == "chara/human/c0801/obj/hair/h0004/texture/other_m.tex" && copy.Textures[3].IsShared && !copy.Textures[3].UseVariants,
            "option copies: a slot reading another material's texture still does, and a slot of variants reads what its group writes");

        var defaults = Hair2(Session());
        var inDefault = Session();
        var (_, _, otherTwo, _) = Options(inDefault);
        inDefault.Items.Add(defaults);
        inDefault.ChangeMaterialIn(defaults, 0, otherTwo);
        Require(defaults.Materials.Single(m => m.Option == otherTwo).Textures.Where(t => !t.UseWhiteDummy).All(t => t.IsShared),
            "option copies: a copy of a material in the default files reads its textures");
    }

    /// <summary>A material pasted onto another item leaves its texture changes behind; pasted on its own item it keeps them.</summary>
    private static void CopyForAnotherItemLeavesTheChanges()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = Hair2(session);
        session.ChangeTextureIn(item, 0, 1, two, @"C:\made\up\hair_n_long.png");
        var other = new FeatureSubject(SubjectKind.Hair, MidF, 4);
        var elsewhere = MaterialCopy.For(item.Materials[0], item.Subject, other, [], shareTextures: false);
        var here = MaterialCopy.For(item.Materials[0], item.Subject, item.Subject, [Hair], shareTextures: false);
        Require(elsewhere.Textures[1].Changes.Count == 0 && here.Textures[1].Changes.Count == 1,
            $"option copies: another item's copy has no texture changes, the same item's keeps them ({elsewhere.Textures[1].Changes.Count}, {here.Textures[1].Changes.Count})");
    }

    /// <summary>
    /// Set-ups saved before copies were marked: a race model or material in another place than its item, beside one of
    /// its race or name in the item's own place, is marked once on load. One with nothing in the item's place stays.
    /// </summary>
    private static void SavedCopiesAreMarkedOnLoad()
    {
        var settings = new StudioSettings();
        var group = new PackGroup { Name = "Model" };
        var one = new PackOption { Name = "1" };
        var two = new PackOption { Name = "2" };
        group.Options.AddRange([one, two]);
        settings.PackGroups.Add(group);
        string placeOne = PackPlace.Of(group.Id, one.Id), placeTwo = PackPlace.Of(group.Id, two.Id);
        const uint Key = 6100;
        settings.ModelsByItem[Key] =
        [
            new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\own.mdl" },
            new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\one.mdl", Option = placeOne },
            new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\mid_two.mdl", Option = placeTwo },
            new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\mid_one.mdl", Option = placeOne },
            new RaceModelEntry { Race = PlayerRace.Elezen, Gender = PlayerGender.Female, UseVariants = true },
            new RaceModelEntry { Race = PlayerRace.Elezen, Gender = PlayerGender.Female, SourcePath = @"C:\made\up\elezen_one.mdl", Option = placeOne },
        ];
        settings.MaterialsByItem[Key] =
        [
            new MaterialSetup { Name = Top }, new MaterialSetup { Name = Top, Option = placeOne }, new MaterialSetup { Name = "mt_b", Option = placeTwo },
            new MaterialSetup { Name = "mt_b", Option = placeOne },
        ];
        var draft = new DraftStore(settings, () => { });
        Require(draft.MarkOptionCopies() && settings.OptionCopyLayout == 1, "option copies: set-ups saved before copies were marked are converted once");
        var models = settings.ModelsByItem[Key];
        var materials = settings.MaterialsByItem[Key];
        Require(!models[0].IsOptionCopy && models[1].IsOptionCopy && !models[2].IsOptionCopy && !materials[0].IsOptionCopy && materials[1].IsOptionCopy && !materials[2].IsOptionCopy,
            "option copies: the copies beside their race's or name's own part are marked; the item's own and one alone in an option aren't");
        Require(models[3].IsOptionCopy && materials[3].IsOptionCopy,
            "option copies: with none of a race or name in the item's place, the first in the list is the original and a later one its copy");
        Require(!models[4].IsOptionCopy && !models[5].IsOptionCopy,
            "option copies: a race's model of variants is no original, so its model in an option isn't marked a copy of it");
        models[1].IsOptionCopy = false;
        Require(!draft.MarkOptionCopies() && !models[1].IsOptionCopy, "option copies: and never again");
    }

    /// <summary>Removing the item's own model or material leaves its options' copies as parts of their own, with nothing underneath.</summary>
    private static void LastOriginalGoneLeavesNoCopy()
    {
        var session = Session();
        var (_, _, two, _) = Options(session);
        var item = TopWithRaceIn(session, PackPlace.Default);
        item.Models[1].Option = null;
        item.Materials.Add(new MaterialSetup { Name = Top });
        session.ChangeModelIn(item, 1, two, @"C:\made\up\top_miqo_two.mdl");
        session.ChangeMaterialIn(item, 0, two);
        session.RemoveModel(item, item.Models.FindIndex(m => m.RaceGender == MiqoF && !m.IsOptionCopy));
        session.RemoveMaterial(item, 0);
        Require(item.Models.Single(m => m.RaceGender == MiqoF) is { IsOptionCopy: false } && item.Materials.Single() is { IsOptionCopy: false },
            "option copies: with the original gone, the copy is the option's own part and Use the one underneath can't delete it");
    }

    /// <summary>
    /// A mod window's item held as the user has it, when an option goes: its copies there go, and a model or material that
    /// lived wholly there comes back with the item, as removing it in the build window does.
    /// </summary>
    private static void RemovedOptionsCopiesGoOriginalsReturn()
    {
        var ids = new PackIds([]);
        OptionRef style = new("#0", "#0"), other = new("#0", "#1");
        string gone = ids.Place(style), stays = ids.Place(other);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair.mdl" });
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair_short.mdl", Option = gone, IsOptionCopy = true });
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = @"C:\made\up\hair_mid.mdl", Option = gone });
        item.Materials.Add(new MaterialSetup { Name = Hair });
        item.Materials.Add(new MaterialSetup { Name = Hair, Option = gone, IsOptionCopy = true });
        item.Materials.Add(new MaterialSetup { Name = "mt_c0801h0004_hir_b", Option = gone });
        item.Models[0].MaterialLinks = [0, 2];

        var reindexed = ModStore.FollowPlaces([item], [style], new Dictionary<OptionRef, OptionRef> { [other] = style });
        Require(item.Models.Count == 2 && item.Models.All(m => m.Option == null) && item.Models.Exists(m => m.RaceGender == MidF),
            $"mod window removal: the gone option's model copy goes and the model that lived there comes back ({string.Join(", ", item.Models.Select(m => $"{m.RaceGender.RaceCode}@{m.Option}"))})");
        Require(item.Materials.Count == 2 && item.Materials.All(m => m.Option == null) && item.Materials[1].Name == "mt_c0801h0004_hir_b"
                && item.Models[0].MaterialLinks.SequenceEqual([0, 1]) && reindexed.Contains(item),
            $"mod window removal: its material copy goes, the material that lived there comes back, and the meshes follow ({string.Join(", ", item.Models[0].MaterialLinks)})");
        Require(stays != gone, "mod window removal: the option moving up into the gone one's address is not taken for it");
    }

    /// <summary>
    /// An item in option B with its own model, material and normal, and a copy of each (a texture change for the normal) in
    /// option A: joining A into B lands the copies in the item's own place, where the item's own parts take their files.
    /// </summary>
    private static void JoinIntoTheItemsOwnPlaceReplacesItsOwnPart()
    {
        var ids = new PackIds([]);
        OptionRef a = new("#0", "#0"), b = new("#1", "#0"), bNow = new("#0", "#0");
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoF, 4));
        item.Meta.Option = ids.Place(b);
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair.mdl", MaterialLinks = [0] });
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair_a.mdl", MaterialLinks = [0], Option = ids.Place(a), IsOptionCopy = true });
        var own = new MaterialSetup { Name = Hair, ShaderType = ShaderType.Character };
        own.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = @"C:\made\up\hair_d.png" });
        own.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = @"C:\made\up\hair_n.png" });
        own.Textures[1].Changes.Add(new TextureChange { Place = ids.Place(a), SourcePath = @"C:\made\up\hair_n_a.png" });
        var copy = new MaterialSetup { Name = Hair, ShaderType = ShaderType.Hair, Translucent = true, Option = ids.Place(a), IsOptionCopy = true };
        copy.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = @"C:\made\up\hair_d_a.png" });
        copy.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SharedGamePath = "chara/human/c1801/obj/hair/h0004/texture/hair_n.tex" });
        item.Materials.AddRange([own, copy]);

        var moved = new Dictionary<OptionRef, OptionRef> { [b] = bNow };
        ModStore.FollowPlaces([item], [a], moved, new Dictionary<OptionRef, OptionRef> { [a] = bNow });
        Require(item.Meta.Option == ids.Place(bNow) && item.Models is [{ } model] && model.Option == null && model.SourcePath == @"C:\made\up\hair_a.mdl",
            $"mod window join: the model copy joined into the item's place replaces the item's own model's file ({string.Join(", ", item.Models.Select(m => $"{m.Option}={m.SourcePath}"))})");
        Require(item.Materials is [{ } kept] && kept == own && own.ShaderType == ShaderType.Hair && own.Translucent
                && own.Textures[0].SourcePath == @"C:\made\up\hair_d_a.png",
            $"mod window join: so does the material copy, its own textures taken and the ones it read kept ({item.Materials.Count})");
        Require(own.Textures[1].SourcePath == @"C:\made\up\hair_n_a.png" && own.Textures[1].Changes.Count == 0,
            $"mod window join: and the texture change ({own.Textures[1].SourcePath}, {own.Textures[1].Changes.Count})");
    }

    /// <summary>
    /// An item in option 2 with a copy of its model and material and a change of its normal in the default files: removing
    /// option 2 brings it back to the default files, where its own parts win, as keeping the option's files does on disk.
    /// </summary>
    private static void FallingBackKeepsTheOwnPart()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var item = Hair2(session);
        item.Meta.Option = two;
        item.Models.Add(new RaceModelEntry { Race = MiqoF.Race, Gender = MiqoF.Gender, SourcePath = @"C:\made\up\hair_default.mdl", Option = PackPlace.Default, IsOptionCopy = true });
        item.Materials.Add(new MaterialSetup { Name = Hair, Option = PackPlace.Default, IsOptionCopy = true });
        Normal(item).Changes.Add(new TextureChange { Place = PackPlace.Default, SourcePath = @"C:\made\up\hair_n_default.png" });

        session.RemoveOption(group, group.Options[1]);
        Require(item.Meta.Option == null && item.Models is [{ SourcePath: @"C:\made\up\old\hair.mdl" }] && item.Materials.Count == 1 && Normal(item).Changes.Count == 0,
            $"option copies: back in the default files the item's own model, material and normal win and the copies go ({item.Models.Count}, {item.Materials.Count}, {Places(Normal(item))})");
    }

    /// <summary>A model change into an option that is gone is refused and changes nothing, so nothing is fitted after it.</summary>
    private static void RefusedModelChangeChangesNothing()
    {
        var session = Session();
        var (group, _, two, _) = Options(session);
        var item = Hair2(session);
        session.RemoveOption(group, group.Options[1]);
        Require(!session.ChangeModelIn(item, 0, two, @"C:\made\up\hair_long.mdl") && item.Models.Count == 1,
            "option copies: changing a model in a removed option is refused and adds nothing");
        Require(session.ChangeModelIn(item, 0, group.Options.Select(o => PackPlace.Of(group.Id, o.Id)).First(), @"C:\made\up\hair_long.mdl"),
            "option copies: into an option that is there it is done");
    }
}
