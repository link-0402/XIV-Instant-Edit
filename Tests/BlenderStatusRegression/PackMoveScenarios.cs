using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using Newtonsoft.Json;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Dragging options and groups in the modpack being built (<see cref="PortSession.Move"/>): a group of mask
/// variants merges into the group of normal variants, so each option sets both; a mask named unlike its
/// normal joins that option by name; clashes and cross-group variant drops are refused.
/// </summary>
internal static class PackMoveScenarios
{
    private const string Root = @"C:\made\up\Painter Export";

    public static void Run()
    {
        MergeMaskGroupIntoNormalGroup();
        HandPlacedOptionMoves();
        RowsAreReordered();
        AlsoKeysAreKept();
        AddedFileNamedLikeAnOption();
        RemovedFileLeavesTheOthersTheirOptions();
        VariantNamesAreSaved();
        RemovedHandMadeOptionStaysOut();
        EachFileIsInTheOptionItGoesInto();
        PickedFileGetsItsRemovedOptionBack();
        ReplacedFileKeepsItsOption();
        HandMadeOptionTakesAFile();
        VariantsKeepTheSlotsImage();
        FilesNamedAlikeGoByTheirFolders();
        SlotsOfTheSameLooksShareAGroup();
        RemovedGroupTakesWhatFilledIt();
        RemovedTextureTakesItsEmptyGroup();
    }

    private static TextureSlot TwoColours() => new()
    {
        Type = TextureType.Diffuse, UseVariants = true, VariantPaths = [Look("Colours", "red.png"), Look("Colours", "blue.png")],
    };

    /// <summary>A group taken out takes the textures and model files that filled it: one left would only make a new group.</summary>
    private static void RemovedGroupTakesWhatFilledIt()
    {
        var colours = TwoColours();
        var (textures, group) = WithSlot(colours);
        textures.RemoveGroup(group);
        textures.SyncVariantGroups();
        Require(textures.Groups.Count == 0 && !textures.Items[0].Materials[0].Textures.Contains(colours),
            $"pack options: a removed group takes its textures and stays gone ({Describe(textures)})");

        var (models, _, model, made) = WithModels();
        models.RemoveGroup(made);
        models.SyncVariantGroups();
        Require(models.Groups.Count == 0 && !model.UseVariants && model.VariantPaths.Count == 0,
            $"pack options: so do a model's files ({Describe(models)})");
    }

    /// <summary>A group goes with the last texture or material that filled it, unless something else is in it.</summary>
    private static void RemovedTextureTakesItsEmptyGroup()
    {
        var (session, _) = WithSlot(TwoColours());
        session.RemoveTexture(session.Items[0], 0, 0);
        Require(session.Groups.Count == 0, $"pack options: a group left empty by a removed texture goes ({Describe(session)})");

        var (materials, _) = WithSlot(TwoColours());
        materials.RemoveMaterial(materials.Items[0], 0);
        Require(materials.Groups.Count == 0, $"pack options: or by a removed material ({Describe(materials)})");

        var (kept, group) = WithSlot(TwoColours());
        var other = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 208));
        other.Meta.Option = PackPlace.Of(group.Id, group.Options[0].Id);
        kept.Items.Add(other);
        kept.RemoveTexture(kept.Items[0], 0, 0);
        Require(kept.Groups.Contains(group), $"pack options: a group with something else in it stays ({Describe(kept)})");
    }

    private static string Look(string folder, string file) => Path.Combine(Root, "Looks", folder, file);

    /// <summary>A slot switched to variants starts with the image it had; the files it listed before keep their options.</summary>
    private static void VariantsKeepTheSlotsImage()
    {
        var normal = new TextureSlot { Type = TextureType.Normal, SourcePath = Look("Suit", "br_norm.tex") };
        InstantEdit.Studio.Services.TextureSources.StartVariants(normal);
        InstantEdit.Studio.Services.TextureSources.StartVariants(normal);
        Require(normal.VariantPaths.SequenceEqual([Look("Suit", "br_norm.tex")]), "variants: a slot's image is its first variant, once");

        normal.UseVariants = true;
        var (session, group) = WithSlot(normal);
        Named(group, "br_norm").Name = "Mine";
        normal.SourcePath = Look("Worn", "br_norm.tex");
        InstantEdit.Studio.Services.TextureSources.StartVariants(normal);
        session.SyncVariantGroups();
        Require(normal.VariantPaths[0] == Look("Worn", "br_norm.tex") && Placed(session, group, normal).SequenceEqual(["Worn: Worn", "Suit: Mine"]),
            $"variants: another image goes first, and the one listed keeps its option ({string.Join(", ", Placed(session, group, normal))})");

        var empty = new TextureSlot { Type = TextureType.Normal };
        InstantEdit.Studio.Services.TextureSources.StartVariants(empty);
        Require(empty.VariantPaths.Count == 0, "variants: a slot without an image starts with none");
    }

    /// <summary>A fitted material's normals and index maps from the same folders make one group, a look an option; a mask from fewer has its own.</summary>
    private static void SlotsOfTheSameLooksShareAGroup()
    {
        TextureSlot Slot(TextureType type, string file, params string[] looks)
            => new() { Type = type, UseVariants = true, VariantPaths = looks.Select(l => Look(l, file)).ToList() };
        var (normal, mask, index) = (Slot(TextureType.Normal, "br_norm.tex", "Original", "Light Wear", "Medium Wear"),
            Slot(TextureType.Mask, "br_mask.tex", "Original", "Light Wear"), Slot(TextureType.Index, "br_id.tex", "Original", "Light Wear", "Medium Wear"));
        var (session, _) = WithSlot(new TextureSlot { Type = TextureType.Diffuse, UseVariants = true, VariantPaths = [Look("Colours", "red.png")] });
        var material = session.Items[0].Materials[0];
        material.Textures.AddRange([normal, mask, index]);
        session.ShareLooks(material);
        session.SyncVariantGroups();
        var group = session.VariantGroupOf(normal);
        Require(group != null && session.VariantGroupOf(index) == group && session.VariantGroupOf(mask) is { } own && own != group
                && group.Options.Select(o => o.Name).SequenceEqual(["Original", "Light Wear", "Medium Wear"])
                && Placed(session, group, index).SequenceEqual(["Original: Original", "Light Wear: Light Wear", "Medium Wear: Medium Wear"]),
            $"variants: normals and index maps of the same looks are picked together ({Describe(session)})");
    }

    /// <summary>
    /// Images of one name are called after their folders, the first too, whose option was made while it was alone; a name the user
    /// gave stays, and a mask from the same folders fills the same options.
    /// </summary>
    private static void FilesNamedAlikeGoByTheirFolders()
    {
        var normal = new TextureSlot { Type = TextureType.Normal, UseVariants = true, VariantPaths = [Look("Light Wear", "br_norm.tex")] };
        var (session, group) = WithSlot(normal);
        var first = group.Options.Single();
        Require(first.Name == "br_norm", $"variants: one file alone goes by its name ({Describe(session)})");
        session.AddVariants(normal, [Look("Medium Wear", "br_norm.tex"), Look("Original", "br_norm.tex")]);
        Require(group.Options[0] == first && Placed(session, group, normal).SequenceEqual(["Light Wear: Light Wear", "Medium Wear: Medium Wear", "Original: Original"]),
            $"variants: with more of its name each goes by its folder ({Describe(session)})");

        var mask = new TextureSlot
        {
            Type = TextureType.Mask, UseVariants = true, VariantGroup = group.Id,
            VariantPaths = [Look("Light Wear", "br_mask.tex"), Look("Medium Wear", "br_mask.tex"), Look("Original", "br_mask.tex")],
        };
        session.Items[0].Materials[0].Textures.Add(mask);
        session.SyncVariantGroups();
        Require(group.Options.Count == 3 && Placed(session, group, mask).SequenceEqual(["Light Wear: Light Wear", "Medium Wear: Medium Wear", "Original: Original"]),
            $"variants: masks from the same folders go into the same options ({Describe(session)})");

        var named = new TextureSlot { Type = TextureType.Normal, UseVariants = true, VariantPaths = [Look("Light Wear", "br_norm.tex")] };
        var (kept, options) = WithSlot(named);
        kept.Rename(options.Options.Single(), "Mine");
        kept.AddVariants(named, [Look("Medium Wear", "br_norm.tex")]);
        Require(options.Options.Select(o => o.Name).SequenceEqual(["Mine", "Medium Wear"]), $"variants: a name the user gave stays ({Describe(kept)})");

        // A draft from before: the first option is named after the file, and the names are kept.
        var old = new TextureSlot
        {
            Type = TextureType.Normal, UseVariants = true, VariantPaths = [Look("Light Wear", "br_norm.tex"), Look("Medium Wear", "br_norm.tex")],
            VariantNames = [new() { File = Look("Light Wear", "br_norm.tex"), Key = "br_norm" }, new() { File = Look("Medium Wear", "br_norm.tex"), Key = "Medium Wear" }],
        };
        var (draft, before) = WithSlot(old, s =>
        {
            var made = s.AddGroup("Normals", multi: false);
            made.Options.AddRange([new PackOption { Name = "br_norm", Key = "br_norm" }, new PackOption { Name = "Medium Wear", Key = "Medium Wear" }]);
            old.VariantGroup = made.Id;
        });
        Require(before.Options.Count == 2 && Placed(draft, before, old).SequenceEqual(["Light Wear: Light Wear", "Medium Wear: Medium Wear"])
                && draft.VariantOptionNames(old, old.VariantPaths).Values.SequenceEqual(["Light Wear", "Medium Wear"]),
            $"variants: a draft with the first named after its file is put right ({Describe(draft)})");

        var folders = PortSession.VariantFolders([Look(@"Dark Red\Main", "top.png"), Look(@"Light\Main", "top.png"), Look("Light", "other.png")]);
        Require(folders.Count == 2 && folders[Look(@"Dark Red\Main", "top.png")] == "Dark Red Main" && folders[Look(@"Light\Main", "top.png")] == "Light Main",
            $"variants: folders of one name are told apart by those above them ({string.Join(", ", folders.Values)})");
    }

    private static string Cape(string export, string file) => Path.Combine(Root, export, "Cape", file);

    /// <summary>A race model with three variants from one export folder, in their group.</summary>
    private static (PortSession Session, PortItem Item, RaceModelEntry Model, PackGroup Group) WithModels()
    {
        var session = Session();
        var model = new RaceModelEntry
        {
            Race = PlayerRace.Midlander, Gender = PlayerGender.Female, UseVariants = true,
            VariantPaths = [Cape("First", "lowered.mdl"), Cape("First", "only.mdl"), Cape("First", "raised.mdl")],
        };
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, model.RaceGender, 209));
        item.Models.Add(model);
        session.Items.Add(item);
        session.SyncVariantGroups();
        return (session, item, model, session.FindGroup(model.VariantGroup!.Value)!);
    }

    private static string? OptionOf(PortSession session, PackGroup group, object slot, string file)
        => session.VariantKeysOf(slot).TryGetValue(file, out var key) ? PortSession.OptionFor(group, key)?.Name : null;

    /// <summary>A file whose option was removed stays out by itself, and gets the option back when it is picked again, still listed or not.</summary>
    private static void PickedFileGetsItsRemovedOptionBack()
    {
        var (session, _, model, group) = WithModels();
        var second = Cape("Second", "lowered.mdl");
        session.AddVariants(model, [second]);
        var name = OptionOf(session, group, model, second);
        Require(group.Options.Count == 4 && name != null && name != "lowered", $"variants: an added model gets an option of its own ({Describe(session)})");

        session.RemoveOption(group, Named(group, name!));
        session.SyncVariantGroups();
        Require(group.Options.Count == 3 && session.IsLeftOut(model, second) && !session.IsLeftOut(model, model.VariantPaths[0]),
            $"variants: its option removed, the file is left out and says so ({Describe(session)})");
        Require(session.AddVariants(model, [second]) == 0 && OptionOf(session, group, model, second) == name && !session.IsLeftOut(model, second),
            $"variants: picked again while listed, it has its option again ({Describe(session)})");

        session.RemoveOption(group, Named(group, name!));
        model.RemoveVariant(3);
        session.SyncVariantGroups();
        session.AddVariants(model, [second]);
        Require(group.Options.Count == 4 && OptionOf(session, group, model, second) == name, $"variants: taken off the list and added again too ({Describe(session)})");

        session.RemoveOption(group, Named(group, name!));
        session.SyncVariantGroups();
        session.BringBack(model, second);
        Require(OptionOf(session, group, model, second) == name, "variants: Restore on its row does the same");

        var normal = new TextureSlot { Type = TextureType.Normal, UseVariants = true, VariantPaths = [Path.Combine(Root, "gold.tex"), Path.Combine(Root, "rose.tex")] };
        var (textures, colours) = WithSlot(normal);
        textures.RemoveOption(colours, Named(colours, "gold"));
        textures.AddVariants(normal, [Path.Combine(Root, "gold.tex")]);
        Require(OptionOf(textures, colours, normal, Path.Combine(Root, "gold.tex")) == "gold", $"variants: so does an image ({Describe(textures)})");
    }

    /// <summary>
    /// A replaced file's option stays, with its name and the mesh materials; the old file is a new one when it is added later. A file
    /// another option has is refused, a left out one is free.
    /// </summary>
    private static void ReplacedFileKeepsItsOption()
    {
        var (session, _, model, group) = WithModels();
        var ids = group.Options.Select(o => o.Id).ToList();
        string old = Cape("First", "lowered.mdl"), next = Cape("Second", "cape_down.mdl");
        model.SetLink(0, 0, ModelMaterialLinks.Keep);
        Named(group, "lowered").Name = "Down";
        Require(session.ReplaceVariant(model, old, next) && model.VariantPaths[0] == next && model.VariantPaths.Count == 3
                && group.Options.Select(o => o.Id).SequenceEqual(ids) && OptionOf(session, group, model, next) == "Down",
            $"variants: the new file goes into the replaced one's option ({Describe(session)})");
        Require(ModelMaterialLinks.Stored(model.LinksOf(0), 0) == ModelMaterialLinks.Keep, "variants: with its mesh materials");

        session.AddVariants(model, [old]);
        var own = OptionOf(session, group, model, old);
        Require(group.Options.Count == 4 && own != null && own != "Down" && OptionOf(session, group, model, next) == "Down",
            $"variants: the old file added again gets an option of its own ({own}; {Describe(session)})");
        model.RemoveVariant(0);
        session.SyncVariantGroups();
        Require(OptionOf(session, group, model, old) == own, $"variants: and keeps it when the other goes ({Describe(session)})");

        var (beside, _, listed, options) = WithModels();
        Require(beside.ReplaceVariant(listed, old, Cape("Second", "only.mdl")) && OptionOf(beside, options, listed, Cape("Second", "only.mdl")) == "lowered"
                && OptionOf(beside, options, listed, Cape("First", "only.mdl")) == "only" && options.Options.Count == 3,
            $"variants: a new file called like another variant leaves that one its option ({Describe(beside)})");

        Require(!session.ReplaceVariant(model, Cape("First", "only.mdl"), Cape("First", "raised.mdl")) && model.VariantPaths.Contains(Cape("First", "only.mdl")),
            "variants: a file another option has is refused");
        session.RemoveOption(group, Named(group, "raised"));
        session.SyncVariantGroups();
        Require(session.ReplaceVariant(model, Cape("First", "only.mdl"), Cape("First", "raised.mdl"))
                && model.VariantPaths.Count(p => p == Cape("First", "raised.mdl")) == 1 && OptionOf(session, group, model, Cape("First", "raised.mdl")) == "only",
            $"variants: one that was left out can replace another ({Describe(session)})");
    }

    /// <summary>An option made by hand in a group of variants takes a file as its variant, keeps it when renamed, and takes another; an option elsewhere is refused.</summary>
    private static void HandMadeOptionTakesAFile()
    {
        var (session, item, model, group) = WithModels();
        var option = session.AddOption(group, "Refined")!;
        var place = PackPlace.Of(group.Id, option.Id);
        string first = Cape("Second", "lowered.mdl"), other = Cape("Third", "lowered.mdl");
        Require(session.ChangeModelIn(item, 0, place, first) && item.Models.Count == 1 && session.VariantFileIn(model, place) == first && group.Options.Count == 4,
            $"variants: a hand-made option takes a model ({Describe(session)})");
        session.Rename(option, "Finer");
        session.SyncVariantGroups();
        Require(session.VariantFileIn(model, place) == first && group.Options.Count == 4, $"variants: renamed, it keeps it ({Describe(session)})");
        Require(session.ChangeModelIn(item, 0, place, other) && session.VariantFileIn(model, place) == other && model.VariantPaths.Count == 4 && group.Options.Count == 4,
            $"variants: and takes another in its place ({Describe(session)})");

        var elsewhere = session.AddGroup("Else", multi: false);
        var away = session.AddOption(elsewhere, "Away")!;
        Require(!session.ChangeModelIn(item, 0, PackPlace.Of(elsewhere.Id, away.Id), first) && model.VariantPaths.Count == 4,
            "variants: an option of another group takes none");
    }

    /// <summary>A session with one material whose only texture is <paramref name="slot"/>, its variants in their group.</summary>
    private static (PortSession Session, PackGroup Group) WithSlot(TextureSlot slot, Action<PortSession>? before = null)
    {
        var session = Session();
        var material = new MaterialSetup { Name = "mt_test_top" };
        material.Textures.Add(slot);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 207));
        item.Materials.Add(material);
        session.Items.Add(item);
        before?.Invoke(session);
        session.SyncVariantGroups();
        return (session, session.FindGroup(slot.VariantGroup!.Value)!);
    }

    /// <summary>The option each of a slot's files goes into, as "folder: option".</summary>
    private static List<string> Placed(PortSession session, PackGroup group, TextureSlot slot)
        => session.VariantFiles(slot).Select(f => $"{Path.GetFileName(Path.GetDirectoryName(f))}: {PortSession.OptionFor(group, session.VariantKeysOf(slot)[f])?.Name}").ToList();

    /// <summary>
    /// Of images that share a file name, taking the first one away leaves the others in their options; one added after that gets
    /// an option of its own, and the first one goes back into its own when it returns.
    /// </summary>
    private static void RemovedFileLeavesTheOthersTheirOptions()
    {
        var normal = Variants(TextureType.Normal, "bikini_norm.tex");
        var first = normal.VariantPaths[0];
        var (session, group) = WithSlot(normal);
        normal.VariantPaths.RemoveAt(0);
        session.SyncVariantGroups();
        Require(group.Options.Count == 3 && Placed(session, group, normal).SequenceEqual(["01 Gold: 01 Gold", "02 Rose: 02 Rose"]),
            $"pack options: the other images keep their options when the first goes ({string.Join(", ", Placed(session, group, normal))}; {Describe(session)})");
        Require(session.ContentsOf(PlaceOf(group, "Painter Export")).All(c => c.Kind != PlacedKind.Variant),
            "pack options: the first image's option is left empty");

        normal.VariantPaths.Add(Path.Combine(Root, "variants", "03 Blue", "bikini_norm.tex"));
        session.SyncVariantGroups();
        var blue = Placed(session, group, normal)[^1];
        Require(group.Options.Count == 4 && blue == "03 Blue: 03 Blue",
            $"pack options: an image added after that gets an option of its own ({blue}; {Describe(session)})");

        normal.VariantPaths.Add(first);
        session.SyncVariantGroups();
        Require(group.Options.Count == 4 && Placed(session, group, normal)[^1].EndsWith(": Painter Export"),
            $"pack options: the first image goes back into its option ({string.Join(", ", Placed(session, group, normal))})");

        var hair = new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Male, UseVariants = true, VariantPaths = Variants(TextureType.Normal, "hair.mdl").VariantPaths };
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, hair.RaceGender, 208));
        item.Models.Add(hair);
        session.Items.Add(item);
        session.SyncVariantGroups();
        hair.RemoveVariant(0);
        session.SyncVariantGroups();
        var models = session.FindGroup(hair.VariantGroup!.Value)!;
        Require(models.Options.Count == 3 && hair.VariantPaths.Select(f => PortSession.OptionFor(models, session.VariantKeysOf(hair)[f])?.Name)
                .SequenceEqual(["01 Gold", "02 Rose"]),
            $"pack options: so do a model's files ({Describe(session)})");
    }

    /// <summary>The names survive a copy and the saved settings; a draft saved before they were kept loads as it was.</summary>
    private static void VariantNamesAreSaved()
    {
        var normal = Variants(TextureType.Normal, "bikini_norm.tex");
        Require(!JsonConvert.SerializeObject(normal).Contains("VariantNames") && !JsonConvert.SerializeObject(new RaceModelEntry()).Contains("VariantNames"),
            "pack options: a slot without kept names is saved as before");
        var old = JsonConvert.DeserializeObject<TextureSlot>(JsonConvert.SerializeObject(normal))!;
        var (session, group) = WithSlot(old);
        Require(Placed(session, group, old).SequenceEqual(["Painter Export: Painter Export", "01 Gold: 01 Gold", "02 Rose: 02 Rose"]),
            $"pack options: a slot saved without names gives its files the options it did ({string.Join(", ", Placed(session, group, old))})");

        foreach (var kept in new[] { old.Clone(), JsonConvert.DeserializeObject<TextureSlot>(JsonConvert.SerializeObject(old))! })
        {
            kept.VariantPaths.RemoveAt(0);
            var keys = PortSession.VariantKeys(kept.VariantPaths, kept.VariantNames);
            Require(kept.VariantPaths.Select(f => keys[f]).SequenceEqual(["variants 01 Gold", "variants 02 Rose"]),
                $"pack options: the names survive a copy and the saved settings ({string.Join(", ", keys.Values)})");
        }
    }

    /// <summary>An option added by hand that takes an image by its name stays out once removed, and its image with it.</summary>
    private static void RemovedHandMadeOptionStaysOut()
    {
        var normal = new TextureSlot { Type = TextureType.Normal, UseVariants = true, VariantPaths = [Path.Combine(Root, "gold.tex"), Path.Combine(Root, "rose.tex")] };
        var (session, group) = WithSlot(normal, s =>
        {
            var colours = s.AddGroup("Colours", multi: false);
            s.AddOption(colours, "Gold");
            s.AddOption(colours, "Plain");
            normal.VariantGroup = colours.Id;
        });
        Require(Describe(session) == "Colours: Gold, Plain, rose", $"pack options: an image goes into the option named like it ({Describe(session)})");
        session.RemoveOption(group, Named(group, "Gold"));
        session.RemoveOption(group, Named(group, "Plain"));
        session.SyncVariantGroups();
        Require(Describe(session) == "Colours: rose" && group.IsLeftOut("gold") && group.LeftOut.Count == 1,
            $"pack options: removed, it isn't made again for its image ({Describe(session)}; {string.Join(", ", group.LeftOut)})");
    }

    /// <summary>What an option is listed with is what a build puts in it, however several options could take one image's name.</summary>
    private static void EachFileIsInTheOptionItGoesInto()
    {
        var normal = new TextureSlot
        {
            Type = TextureType.Normal, UseVariants = true,
            VariantPaths = [Path.Combine(Root, "gold.tex"), Path.Combine(Root, "rose.tex"), Path.Combine(Root, "blue.tex")],
        };
        var (session, group) = WithSlot(normal, s =>
        {
            var colours = s.AddGroup("Colours", multi: false);
            s.AddOption(colours, "GOLD");
            s.AddOption(colours, "Also", "x")!.AlsoKeys.AddRange(["gold", "rose"]);
            s.AddOption(colours, "Own", "Rose");
            s.AddOption(colours, "Blue");
            s.AddOption(colours, "blue");
            normal.VariantGroup = colours.Id;
        });
        foreach (var option in group.Options)
        {
            var place = PackPlace.Of(group.Id, option.Id);
            var listed = session.ContentsOf(place).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).ToList();
            var goes = normal.VariantPaths.Where(f => PortSession.OptionFor(group, PortSession.VariantKey(f)) == option).Select(f => Path.GetFileName(f)).ToList();
            Require(listed.SequenceEqual(goes) && session.HasContents(place) == goes.Count > 0,
                $"pack options: {option.Name} lists the images that go into it ({string.Join(", ", listed)} / {string.Join(", ", goes)})");
        }
    }

    /// <summary>
    /// An image added later whose name is an option's name (the user renamed that option) takes its folder's name for its own option,
    /// and that option still holds it: the file is found by its own key, and syncing again makes no more options.
    /// </summary>
    private static void AddedFileNamedLikeAnOption()
    {
        var session = Session();
        var normal = Variants(TextureType.Normal, "bikini_norm.tex");
        var material = new MaterialSetup { Name = "mt_test_top" };
        material.Textures.Add(normal);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 206));
        item.Materials.Add(material);
        session.Items.Add(item);
        session.SyncVariantGroups();
        var group = session.FindGroup(normal.VariantGroup!.Value)!;
        Named(group, "01 Gold").Name = "red";

        normal.VariantPaths.Add(Path.Combine(Root, "Downloads", "red.tex"));
        session.SyncVariantGroups();
        session.SyncVariantGroups();
        var files = group.Options.Any(o => o.Name == "Downloads")
            ? session.ContentsOf(PlaceOf(group, "Downloads")).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).ToList()
            : [];
        Require(group.Options.Count == 4 && files.SequenceEqual(["red.tex"]),
            $"pack move: an added image named like a renamed option gets an option named after its folder that holds it ({Describe(session)}; {string.Join(", ", files)})");
    }

    private static PortSession Session() => new(null!, new DraftStore(new StudioSettings(), () => { }));

    private static TextureSlot Variants(TextureType type, string file) => new()
    {
        Type = type,
        UseVariants = true,
        VariantPaths =
        [
            Path.Combine(Root, file),
            Path.Combine(Root, "variants", "01 Gold", file),
            Path.Combine(Root, "variants", "02 Rose", file),
        ],
    };

    private static PackOption Named(PackGroup group, string name) => group.Options.Single(o => o.Name == name);

    private static string PlaceOf(PackGroup group, string option) => PackPlace.Of(group.Id, Named(group, option).Id);

    private static void MergeMaskGroupIntoNormalGroup()
    {
        var session = Session();
        var normal = Variants(TextureType.Normal, "bikini_norm.tex");
        var mask = Variants(TextureType.Mask, "bikini_mask.tex");
        var material = new MaterialSetup { Name = "mt_test_top" };
        material.Textures.AddRange([normal, mask]);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 205));
        item.Materials.Add(material);
        session.Items.Add(item);
        session.SyncVariantGroups();

        Require(session.Groups.Count == 2 && session.Groups.All(g => g.Options.Count == 3),
            $"pack move: each slot of variants gets a group of three options ({Describe(session)})");
        var normals = session.FindGroup(normal.VariantGroup!.Value)!;
        var masks = session.FindGroup(mask.VariantGroup!.Value)!;
        Named(normals, "Painter Export").Name = "Base";
        Named(masks, "Painter Export").Name = "Odd mask";
        var gold = new PackEntry(masks.Id, Named(masks, "01 Gold").Id, "01 Gold");
        var maskGroup = new PackEntry(masks.Id, null, masks.Name);

        Require(session.WhyNotMove(maskGroup, new PackDrop(PlaceOf(normals, "01 Gold"), null)) != null,
            "pack move: a group dropped on an option is refused");
        Require(session.WhyNotMove(gold, new PackDrop(PlaceOf(normals, "01 Gold"), null)) is { } crossGroup && crossGroup.Contains(masks.Name),
            "pack move: one option of variants can't leave the group its slot fills");
        Require(session.WhyNotMove(gold, new PackDrop(PackPlace.Default, null)) != null,
            "pack move: an option of variants can't go into the default files");
        Require(session.WhyNotMove(maskGroup, new PackDrop(null, masks.Id)) != null,
            "pack move: a group dropped on itself is refused");

        Require(session.WhyNotMove(maskGroup, new PackDrop(null, normals.Id)) == null, "pack move: the mask group can merge into the normal group");
        session.Move(maskGroup, new PackDrop(null, normals.Id));
        Require(session.Groups.Count == 1 && session.Groups[0] == normals && mask.VariantGroup == normals.Id,
            $"pack move: the mask group goes and its slot fills the normal group ({Describe(session)})");
        Require(normals.Options.Select(o => o.Name).Order().SequenceEqual(["01 Gold", "02 Rose", "Base", "Odd mask"]),
            $"pack move: same-named options join, the odd one comes along ({Describe(session)})");
        var goldFiles = session.ContentsOf(PlaceOf(normals, "01 Gold")).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).Order().ToList();
        Require(goldFiles.SequenceEqual(["bikini_mask.tex", "bikini_norm.tex"]),
            $"pack move: the Gold option sets both the normal and the mask ({string.Join(", ", goldFiles)})");

        // Gold onto Rose would put two normals (and two masks) into one option.
        Require(session.WhyNotMove(new PackEntry(normals.Id, Named(normals, "01 Gold").Id, "Gold"), new PackDrop(PlaceOf(normals, "02 Rose"), null)) != null,
            "pack move: two files of one slot never end up in one option");

        var odd = new PackEntry(normals.Id, Named(normals, "Odd mask").Id, "Odd mask");
        Require(session.WhyNotMove(odd, new PackDrop(PlaceOf(normals, "Base"), null)) == null, "pack move: the odd mask can join the base normal's option");
        session.Move(odd, new PackDrop(PlaceOf(normals, "Base"), null));
        session.SyncVariantGroups();
        var baseFiles = session.ContentsOf(PlaceOf(normals, "Base")).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).Order().ToList();
        Require(normals.Options.Count == 3 && baseFiles.SequenceEqual(["bikini_mask.tex", "bikini_norm.tex"]),
            $"pack move: the base option sets both and the mask's option is not made again ({Describe(session)}; {string.Join(", ", baseFiles)})");

        session.RemoveOption(normals, Named(normals, "Base"));
        session.SyncVariantGroups();
        Require(normals.IsLeftOut("bikini_norm") && normals.IsLeftOut("bikini_mask") && normals.Options.Count == 2,
            $"pack move: taking the merged option out leaves both its files out ({string.Join(", ", normals.LeftOut)})");
    }

    private static void HandPlacedOptionMoves()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: false);
        var big = session.AddOption(hats, "Big")!;
        var small = session.AddOption(hats, "Small")!;
        var other = session.AddGroup("Other", multi: false);
        var red = session.AddOption(other, "Big")!;
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 101));
        var texture = new TextureSlot { Type = TextureType.Normal, Option = PackPlace.Of(other.Id, red.Id) };
        var material = new MaterialSetup { Name = "mt_test_hat" };
        material.Textures.Add(texture);
        item.Materials.Add(material);
        item.Meta.Option = PackPlace.Of(hats.Id, small.Id);
        session.Items.Add(item);

        session.Move(new PackEntry(hats.Id, small.Id, "Small"), new PackDrop(null, other.Id));
        Require(other.Find(small.Id) != null && item.Meta.Option == PackPlace.Of(other.Id, small.Id),
            $"pack move: an option dropped on a group without one of its name becomes an option of it, with its item ({item.Meta.Option})");
        session.Move(new PackEntry(other.Id, small.Id, "Small"), new PackDrop(null, hats.Id));
        session.Move(new PackEntry(other.Id, red.Id, "Big"), new PackDrop(null, hats.Id));
        Require(texture.Option == PackPlace.Of(hats.Id, big.Id) && session.FindGroup(other.Id) == null,
            $"pack move: an option dropped on a group joins its option of that name, and its emptied group goes ({texture.Option})");

        session.Selection = Target.ForPackOption(PackPlace.Of(hats.Id, small.Id));
        session.Move(new PackEntry(hats.Id, small.Id, "Small"), new PackDrop(PackPlace.Default, null));
        Require(item.Meta.Option == null && hats.Find(small.Id) == null && session.Selection == Target.ForPackOption(PackPlace.Default),
            $"pack move: an option moved into the default files takes its item along and goes ({item.Meta.Option}, {session.Selection})");

        // A slot of variants on a placeholder for now still follows its group into the merge.
        var colours = session.AddGroup("Colours", multi: false);
        session.AddOption(colours, "Big");
        var waiting = new TextureSlot { Type = TextureType.Mask, UseVariants = true, UseWhiteDummy = true, VariantGroup = colours.Id };
        material.Textures.Add(waiting);
        session.Move(new PackEntry(colours.Id, null, "Colours"), new PackDrop(null, hats.Id));
        Require(waiting.VariantGroup == hats.Id && session.FindGroup(colours.Id) == null,
            $"pack move: a merged group's slots on a placeholder follow it, and the group goes ({Describe(session)})");
    }

    /// <summary>A drop at a row's edge puts what is dragged before or after it, in its own group or another one; a merge is asked about first.</summary>
    private static void RowsAreReordered()
    {
        Require(DropPlaces.At(100, 140, 105) == DropAt.Before && DropPlaces.At(100, 140, 120) == DropAt.Into && DropPlaces.At(100, 140, 135) == DropAt.After,
            "pack move: a row's upper and lower edge mean before and after it, its middle into it");

        var session = Session();
        var hats = session.AddGroup("Hats", multi: false);
        var options = new[] { "A", "B", "C", "D" }.Select(n => session.AddOption(hats, n)!).ToList();
        var other = session.AddGroup("Other", multi: false);
        var red = session.AddOption(other, "Red")!;
        session.AddOption(other, "D");
        var last = session.AddGroup("Last", multi: true);
        PackEntry Entry(PackGroup group, PackOption option) => new(group.Id, option.Id, option.Name);
        PackDrop Beside(PackGroup group, PackOption option, DropAt at) => new(PackPlace.Of(group.Id, option.Id), null, at);

        session.Move(Entry(hats, options[0]), Beside(hats, options[2], DropAt.After));
        Require(Describe(session) == "Hats: B, C, A, D; Other: Red, D; Last: ", $"pack move: an option dropped below another goes after it ({Describe(session)})");
        session.Move(Entry(hats, options[3]), Beside(hats, options[1], DropAt.Before));
        Require(Describe(session) == "Hats: D, B, C, A; Other: Red, D; Last: ", $"pack move: dropped above one, it goes before it ({Describe(session)})");

        Require(session.WhyNotMove(Entry(hats, options[3]), Beside(other, red, DropAt.After)) is { Length: > 0 }
                && session.WhyNotMove(Entry(hats, options[0]), Beside(hats, options[0], DropAt.After)) is { Length: > 0 },
            "pack move: not beside itself, nor into a group that has an option of its name");
        session.Move([Entry(hats, options[1]), Entry(hats, options[2])], Beside(other, red, DropAt.Before));
        Require(Describe(session) == "Hats: D, A; Other: B, C, Red, D; Last: ",
            $"pack move: options dragged together go into another group at that place, in their order ({Describe(session)})");

        session.Move(new PackEntry(last.Id, null, "Last"), new PackDrop(null, hats.Id, DropAt.Before));
        Require(session.Groups.SequenceEqual([last, hats, other]), $"pack move: a group dropped above another goes before it ({Describe(session)})");

        Require(session.AskBeforeMove(new PackEntry(hats.Id, null, "Hats"), new PackDrop(null, other.Id)) != null
                && session.AskBeforeMove(new PackEntry(hats.Id, null, "Hats"), new PackDrop(null, other.Id, DropAt.After)) == null
                && session.AskBeforeMove(Entry(hats, options[3]), new PackDrop(null, other.Id)) != null
                && session.AskBeforeMove(Entry(hats, options[0]), new PackDrop(null, other.Id)) == null
                && session.AskBeforeMove(Entry(hats, options[0]), new PackDrop(PackPlace.Default, null)) != null,
            "pack move: a drop that empties an option or a group into another asks first, one that only moves it doesn't");
    }

    private static void AlsoKeysAreKept()
    {
        var option = new PackOption { Name = "Gold", Key = "gold_norm", AlsoKeys = ["gold_mask"] };
        var clone = option.Clone();
        var read = JsonConvert.DeserializeObject<PackOption>(JsonConvert.SerializeObject(option))!;
        Require(clone.AlsoKeys.SequenceEqual(["gold_mask"]) && !ReferenceEquals(clone.AlsoKeys, option.AlsoKeys) && read.Takes("GOLD_MASK"),
            "pack move: an option's moved-in names survive a copy and the saved settings");
    }

    private static string Describe(PortSession session)
        => string.Join("; ", session.Groups.Select(g => $"{g.Name}: {string.Join(", ", g.Options.Select(o => o.Name))}"));
}
