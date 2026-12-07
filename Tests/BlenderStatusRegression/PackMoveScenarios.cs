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
        AlsoKeysAreKept();
        AddedFileNamedLikeAnOption();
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

        Require(session.WhyNotMove(new PackEntry(hats.Id, small.Id, "Small"), new PackDrop(null, other.Id)) is { } noMatch && noMatch.Contains("Small"),
            "pack move: an option dropped on a group without one of its name is refused");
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
