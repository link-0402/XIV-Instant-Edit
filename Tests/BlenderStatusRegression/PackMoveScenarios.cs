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
        Require(group.Options.Count == 3 && Placed(session, group, normal).SequenceEqual(["01 Gold: variants 01 Gold", "02 Rose: variants 02 Rose"]),
            $"pack options: the other images keep their options when the first goes ({string.Join(", ", Placed(session, group, normal))}; {Describe(session)})");
        Require(session.ContentsOf(PlaceOf(group, "bikini_norm")).All(c => c.Kind != PlacedKind.Variant),
            "pack options: the first image's option is left empty");

        normal.VariantPaths.Add(Path.Combine(Root, "variants", "03 Blue", "bikini_norm.tex"));
        session.SyncVariantGroups();
        var blue = Placed(session, group, normal)[^1];
        Require(group.Options.Count == 4 && blue.StartsWith("03 Blue: ") && !blue.EndsWith("bikini_norm"),
            $"pack options: an image added after that gets an option of its own ({blue}; {Describe(session)})");

        normal.VariantPaths.Add(first);
        session.SyncVariantGroups();
        Require(group.Options.Count == 4 && Placed(session, group, normal)[^1].EndsWith(": bikini_norm"),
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
                .SequenceEqual(["variants 01 Gold", "variants 02 Rose"]),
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
        Require(Placed(session, group, old).SequenceEqual(["Painter Export: bikini_norm", "01 Gold: variants 01 Gold", "02 Rose: variants 02 Rose"]),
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
        Named(group, "variants 01 Gold").Name = "red";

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
        var gold = new PackEntry(masks.Id, Named(masks, "variants 01 Gold").Id, "variants 01 Gold");
        var maskGroup = new PackEntry(masks.Id, null, masks.Name);

        Require(session.WhyNotMove(maskGroup, new PackDrop(PlaceOf(normals, "variants 01 Gold"), null)) != null,
            "pack move: a group dropped on an option is refused");
        Require(session.WhyNotMove(gold, new PackDrop(PlaceOf(normals, "variants 01 Gold"), null)) is { } crossGroup && crossGroup.Contains(masks.Name),
            "pack move: one option of variants can't leave the group its slot fills");
        Require(session.WhyNotMove(gold, new PackDrop(PackPlace.Default, null)) != null,
            "pack move: an option of variants can't go into the default files");
        Require(session.WhyNotMove(maskGroup, new PackDrop(null, masks.Id)) != null,
            "pack move: a group dropped on itself is refused");

        Require(session.WhyNotMove(maskGroup, new PackDrop(null, normals.Id)) == null, "pack move: the mask group can merge into the normal group");
        session.Move(maskGroup, new PackDrop(null, normals.Id));
        Require(session.Groups.Count == 1 && session.Groups[0] == normals && mask.VariantGroup == normals.Id,
            $"pack move: the mask group goes and its slot fills the normal group ({Describe(session)})");
        Require(normals.Options.Select(o => o.Name).Order().SequenceEqual(["bikini_mask", "bikini_norm", "variants 01 Gold", "variants 02 Rose"]),
            $"pack move: same-named options join, the odd one comes along ({Describe(session)})");
        var goldFiles = session.ContentsOf(PlaceOf(normals, "variants 01 Gold")).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).Order().ToList();
        Require(goldFiles.SequenceEqual(["bikini_mask.tex", "bikini_norm.tex"]),
            $"pack move: the Gold option sets both the normal and the mask ({string.Join(", ", goldFiles)})");

        // Gold onto Rose would put two normals (and two masks) into one option.
        Require(session.WhyNotMove(new PackEntry(normals.Id, Named(normals, "variants 01 Gold").Id, "Gold"), new PackDrop(PlaceOf(normals, "variants 02 Rose"), null)) != null,
            "pack move: two files of one slot never end up in one option");

        var odd = new PackEntry(normals.Id, Named(normals, "bikini_mask").Id, "bikini_mask");
        Require(session.WhyNotMove(odd, new PackDrop(PlaceOf(normals, "bikini_norm"), null)) == null, "pack move: the odd mask can join the base normal's option");
        session.Move(odd, new PackDrop(PlaceOf(normals, "bikini_norm"), null));
        session.SyncVariantGroups();
        var baseFiles = session.ContentsOf(PlaceOf(normals, "bikini_norm")).Where(c => c.Kind == PlacedKind.Variant).Select(c => c.Detail).Order().ToList();
        Require(normals.Options.Count == 3 && baseFiles.SequenceEqual(["bikini_mask.tex", "bikini_norm.tex"]),
            $"pack move: the base option sets both and the mask's option is not made again ({Describe(session)}; {string.Join(", ", baseFiles)})");

        session.RemoveOption(normals, Named(normals, "bikini_norm"));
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
