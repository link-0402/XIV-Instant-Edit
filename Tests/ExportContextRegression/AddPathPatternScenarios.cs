using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Studio.Services.Stash;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Files added to an option of a group go where the group's other options keep theirs: matched by name
/// (the same file name, the same texture role, the only path of its kind), and textures the names leave
/// open by which of the group's files they look like.
/// </summary>
internal static class AddPathPatternScenarios
{
    private const string NormalPath = "chara/equipment/e0001/texture/mt_c0201e0001_top_a_normal.tex";
    private const string MaskPath   = "chara/equipment/e0001/texture/mt_c0201e0001_top_a_mask.tex";
    private const string ModelPath  = "chara/equipment/e0001/model/c0201e0001_top.mdl";
    private const int Size = 256;

    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "AddPathPattern");
        Directory.CreateDirectory(root);
        ThePatternIsWhatTheOptionsCarry();
        NamesGiveThePath();
        NamesThatSayNothingLeaveItOpen();
        LooksFillWhatNamesLeaveOpen();
        LooksAreReadFromTheModsFiles(root);
        AnAddedFileIsWaitedForInItsOption(root);
        AnEmptyGroupStillOffersTheModsPaths();
        TheModsPathsFillWhatThePatternLeavesOpen();
        ARaceCodedFileTakesItsTwinsPath();
        TwoFilesForOneOptionShareNoModPath();
        AFileNamedLikeAModFileKeepsItsGuess();
        FoldersOnDiskGiveTheGamePath();
        ADroppedFolderAddsItsFiles(root);
        ATypedPathTheGameLacksGetsANote();
    }

    private static void FoldersOnDiskGiveTheGamePath()
    {
        (string Path, bool Sure)? Of(string file, params string[] game) => DroppedGamePaths.Of(file, game.Contains);

        Require(Of(@"D:\Export\chara\equipment\e0001\model\C0201e0001_top.mdl") == (ModelPath, true),
            "a file under chara/ goes where its folders say, in lower case");
        Require(Of(@"D:\Export\chara\equipment\e0001\texture\mt_c0201e0001_top_a_mask.png") == (MaskPath, true), "an image there becomes a .tex");
        Require(Of(@"D:\vfx\Export\chara\weapon\w0101\obj\body\b0001\vfx\eff\vw0001.avfx") == ("chara/weapon/w0101/obj/body/b0001/vfx/eff/vw0001.avfx", true),
            "the vfx folder inside chara/, or one of the user's own before it, starts no path");
        const string Effect = "chara/weapon/w0101/obj/body/b0001/vfx/texture/glow.atex";
        Require(Of(@"D:\Export\chara\weapon\w0101\obj\body\b0001\vfx\texture\glow.png", Effect) == (Effect, true), "an image of a VFX texture goes to the game's .atex");
        Require(Of(@"D:\My mods\chara\new\top.mdl") == null && Of(@"D:\Export\top.mdl") == null && Of(@"D:\sound\top.mdl") == null,
            "a folder that only has the name of one of the game's gives none");
        Require(Of(@"D:\UI\sound\vfx\ability\se_a.scd", "sound/vfx/ability/se_a.scd") == ("sound/vfx/ability/se_a.scd", true), "sound/vfx/ is the game's own");
        Require(Of(@"D:\Export\ui\icon\000000\000001.tex", "ui/icon/000000/000001.tex") == ("ui/icon/000000/000001.tex", true)
                && Of(@"D:\Export\bgcommon\hou\indoor\a.mdl", "bgcommon/hou/indoor/a.mdl") == ("bgcommon/hou/indoor/a.mdl", true), "ui/ and bgcommon/ give theirs");
        Require(Of(@"D:\Work\vfx\red\glow.avfx") == ("vfx/red/glow.avfx", false), "a path only the folder's name speaks for is a guess");
    }

    private static void ADroppedFolderAddsItsFiles(string root)
    {
        var folder = Path.Combine(root, "Dropped");
        Directory.CreateDirectory(Path.Combine(folder, "chara", "inner"));
        foreach (var name in new[] { "b.png", "a.mdl", "notes.txt", "list.json", Path.Combine("chara", "inner", "c.scd") })
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var files = DroppedGamePaths.FilesIn([folder], out bool more);
        Require(!more && files.Select(Path.GetFileName).SequenceEqual(["a.mdl", "b.png", "c.scd"]),
            $"a dropped folder adds the files a mod can use, those in folders under it too ({string.Join(", ", files.Select(Path.GetFileName))})");
        Require(DroppedGamePaths.FilesIn([folder], out more, max: 3).Count == 3 && !more, "as many as fit leaves none out");
        Require(DroppedGamePaths.FilesIn([folder, folder], out more, max: 2).Count == 2 && more, "past the most, it says some were left out");
        Require(DroppedGamePaths.FilesIn([Path.Combine(root, "gone")], out more).Count == 0 && !more, "a folder that is gone adds nothing");
    }

    private static void ATypedPathTheGameLacksGetsANote()
    {
        string? Note(string typed) => DroppedGamePaths.Note(typed, path => path == NormalPath, path => path == ModelPath);
        Require(Note(MaskPath) != null, "a path the game has no file at gets a note");
        Require(Note(ModelPath.ToUpperInvariant()) == null && Note(NormalPath) == null, "one the game has, or the mod uses, gets none");
        Require(Note("") == null && Note("chara/equipment") == null && Note("chara/../a.tex") == null, "nor does one that isn't a path yet");
    }

    private static void AFileNamedLikeAModFileKeepsItsGuess()
    {
        const string TopMask = "chara/equipment/e0001/texture/mt_c0201e0001_top_a_m.tex";
        const string GlovesGuess = "chara/equipment/e0002/texture/mask.tex";
        var mod = ModWith((TopMask, "Top/mask.tex"));
        const string SameSetGuess = "chara/equipment/e0001/texture/mask.tex";
        Require(AddPathPattern.FromMod([@"C:\new\mask.png"], [GlovesGuess], mod, [], true) is [GlovesGuess]
                && AddPathPattern.FromMod([@"C:\new\mask.png"], [SameSetGuess], mod, [], true) is [SameSetGuess],
            "an image named as a mod file keeps the guess it has, in another set or the same: that file may be another item's");
        var models = ModWith((MalePath, "top.mdl"), (ModelPath, "female.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\female.mdl"], ["chara/equipment/e0002/model/female.mdl"], models, [], true)
                is ["chara/equipment/e0002/model/female.mdl"],
            "a model named as a mod file of another set keeps its guess");
        Require(AddPathPattern.FromMod([@"C:\new\mask.png"], [""], mod, [], true) is [TopMask],
            "without a guess it goes where that file is");
        Require(AddPathPattern.FromMod([@"C:\new\mt_c0201e0001_top_a_m.png"], [GlovesGuess], mod, [], true) is [TopMask],
            "a file named as the game path goes there from any set");
    }

    private const string MalePath    = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string DiffusePath = "chara/equipment/e0001/texture/mt_c0201e0001_top_a_d.tex";

    /// <summary>The paths of a mod with these files in its default files, and a group whose one option is empty.</summary>
    private static List<PatternPath> ModWith(params (string GamePath, string RelPath)[] files)
    {
        var entries = string.Join(", ", files.Select(f => $"\"{f.GamePath}\": \"{f.RelPath}\""));
        var meta = PenumbraModMeta.Parse($$"""
            { "FileVersion": 4, "Name": "Top",
              "DefaultData": { "Files": { {{entries}} } },
              "Groups": [ { "Name": "Fit", "Type": "Single", "Options": [ { "Name": "Loose" } ] } ] }
            """);
        return AddPathPattern.OfMod(meta);
    }

    private static void TheModsPathsFillWhatThePatternLeavesOpen()
    {
        var model = ModWith((MalePath, "top.mdl"));
        Require(model is [{ GamePath: MalePath, Options: 1 }], "the mod's paths are those its default files and options carry files at");
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], [""], model, [], distinct: true) is [MalePath],
            "a model named for nothing, dropped on an empty option, goes to the mod's only model path");
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], ["chara/equipment/e0001/model/export.mdl"], model, [], true) is [MalePath],
            "whatever its guess");

        var twoRaces = ModWith((MalePath, "top.mdl"), (ModelPath, "female.mdl"));
        const string Guess = "chara/equipment/e0001/model/export.mdl";
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], [Guess], twoRaces, [], true) is [Guess]
                && AddPathPattern.FromMod([@"C:\new\export.mdl"], [""], twoRaces, [], true) is [""],
            "with two model paths a model named for nothing keeps its guess");
        Require(AddPathPattern.FromMod([@"C:\new\female.mdl"], [Guess], twoRaces, [], true) is [ModelPath],
            "a file named as one of the mod's files goes where that one is");

        var textures = ModWith((DiffusePath, "d.tex"), (NormalPath, "n.tex"));
        const string TextureGuess = "chara/equipment/e0001/texture/top_diffuse.tex";
        Require(AddPathPattern.FromMod([@"C:\new\top_diffuse.png"], [""], textures, [], true) is [DiffusePath],
            "a diffuse with nowhere to go takes the mod's only diffuse path");
        Require(AddPathPattern.FromMod([@"C:\new\top_diffuse.png"], [TextureGuess], textures, [], true) is [TextureGuess],
            "a texture with a guess keeps it");
        const string Weapon = "chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl";
        const string WeaponGuess = "chara/weapon/w0101/obj/body/b0001/model/w0201b0001.mdl";
        var weapon = ModWith((Weapon, "sword.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\w0201b0001.mdl"], [""], weapon, [], true) is [""]
                && AddPathPattern.FromMod([@"C:\new\w0201b0001.mdl"], [WeaponGuess], weapon, [], true) is [WeaponGuess]
                && AddPathPattern.FromMod([@"C:\new\m0002b0001.mdl"], [""], ModWith(("chara/monster/m0001/obj/body/b0001/model/m0001b0001.mdl", "m.mdl")), [], true) is [""],
            "a model named as another game file of the same kind (another weapon or monster) never takes the mod's model path");
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], [""], weapon, [], true) is [Weapon],
            "a model named for nothing still does");

        const string WeaponMaterial = "chara/weapon/w0101/obj/body/b0001/material/v0001/mt_w0101b0001_a.mtrl";
        const string MaterialGuess = "chara/weapon/w0101/obj/body/b0001/material/v0001/mt_w0101b0001_b.mtrl";
        var material = ModWith((WeaponMaterial, "a.mtrl"));
        Require(AddPathPattern.FromMod([@"C:\new\mt_w0101b0001_b.mtrl"], [MaterialGuess], material, [], true) is [MaterialGuess]
                && AddPathPattern.FromMod([@"C:\new\mt_w0101b0001_b.mtrl"], [""], material, [], true) is [""],
            "a material named as another game file never takes the place of the mod's one material");
        const string Demi = "chara/demihuman/d0001/obj/equipment/e0001/model/d0001e0001_top.mdl";
        const string DemiGuess = "chara/demihuman/d0001/obj/equipment/e0001/model/d0001e0001_dwn.mdl";
        var demi = ModWith((Demi, "top.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\d0001e0001_dwn.mdl"], [DemiGuess], demi, [], true) is [DemiGuess]
                && AddPathPattern.FromMod([@"C:\new\d0001e0001_dwn.mdl"], [""], demi, [], true) is [""],
            "nor a model named for another slot");
        Require(AddPathPattern.FromMod([@"C:\new\top_final.mtrl"], [MaterialGuess], material, [], true) is [WeaponMaterial],
            "a material named for no game file takes the mod's one material path");
        Require(AddPathPattern.FromMod([@"C:\new\stripes.png"], [TextureGuess], textures, [], true) is [TextureGuess]
                && AddPathPattern.FromMod([@"C:\new\c0201e0002_top.mdl"], [Guess], model, [], true) is [Guess],
            "a guess is never taken away");
    }

    private static void ARaceCodedFileTakesItsTwinsPath()
    {
        var male = ModWith((MalePath, "top.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\c0201e0001_top.mdl"], [""], male, [], true) is [ModelPath],
            "a model named for another race of the mod's model goes to that model's path with its own race code");
        Require(AddPathPattern.FromMod([@"C:\new\C0201E0001_TOP.mdl"], [ModelPath], male, [], true) is [ModelPath],
            "and so with the guess composed from the entry it was dropped on, never the other race's path");
        Require(AddPathPattern.FromMod([@"C:\new\c0201e0002_top.mdl"], [""], male, [], true) is [""],
            "a model named for another set stays open: its name says it is no model the mod has");

        var twins = ModWith((MalePath, "top.mdl"), ("chara/equipment/e0001/model/c0401e0001_top.mdl", "top4.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\c0201e0001_top.mdl"], [""], twins, [], true) is [ModelPath],
            "two twins that give it the same path give it that path");

        const string Hair = "chara/human/c0101/obj/hair/h0005/model/c0101h0005_hir.mdl";
        var hair = ModWith((Hair, "hair.mdl"));
        Require(AddPathPattern.FromMod([@"C:\new\c0201h0005_hir.mdl"], ["chara/human/c0101/obj/hair/h0005/model/c0201h0005_hir.mdl"], hair, [], true)
                is ["chara/human/c0201/obj/hair/h0005/model/c0201h0005_hir.mdl"],
            "a hair's race folder takes the file's race code too");
    }

    private static void TwoFilesForOneOptionShareNoModPath()
    {
        var model = ModWith((MalePath, "top.mdl"));
        string[] two = [@"C:\new\export.mdl", @"C:\new\other.mdl"];
        Require(AddPathPattern.FromMod(two, ["", ""], model, [], distinct: true) is ["", ""],
            "two models for one option share no path: both keep their guess");
        Require(AddPathPattern.FromMod(two, ["", ""], model, [], distinct: false) is [MalePath, MalePath],
            "two models that each become an option both go there");
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], [""], model, [MalePath], distinct: true) is [""],
            "a path the group's pattern gave another file of the option is not given again");
        Require(AddPathPattern.FromMod([@"C:\new\export.mdl"], [""], model, [MalePath], distinct: false) is [MalePath],
            "unless each file becomes an option");
    }

    private static void AnEmptyGroupStillOffersTheModsPaths()
    {
        var meta = PenumbraModMeta.Parse($$"""
            { "FileVersion": 4, "Name": "Top",
              "DefaultData": { "Files": { "{{ModelPath}}": "top.mdl", "{{MaskPath}}": "m.tex", "{{NormalPath}}": "n.tex" } },
              "Groups": [ { "Name": "Colour", "Type": "Single", "Options": [ { "Name": "Plain" }, { "Name": "Shiny" } ] } ] }
            """);
        var own = meta.FileCarriers().SelectMany(o => meta.FilesOf(o)).Select(f => f.GamePath);
        const string Shared = "chara/common/texture/dummy.tex";
        bool Texture(string path) => ResourceKinds.Accepts(path, @"C:\new\top_shiny_mask.png");

        var empty = AddPathPattern.Of(meta, meta.Groups[0]).Select(p => (Path: p.GamePath, p.Options));
        Require(AddPathPattern.MenuPaths(empty, own, [Shared, MaskPath], Texture, 40) is [(MaskPath, 0), (NormalPath, 0), (Shared, 0)],
            "a group with no files yet offers the mod's own texture paths, then those its files use, each once and no model");
        Require(AddPathPattern.MenuPaths([(NormalPath, 2)], own, [], Texture, 40) is [(NormalPath, 2), (MaskPath, 0)],
            "the group's own paths come first");
        Require(AddPathPattern.MenuPaths(empty, own, [Shared], Texture, 1) is [(MaskPath, 0)], "the menu stops at its length");
    }

    private static void AnAddedFileIsWaitedForInItsOption(string root)
    {
        var mod = Path.Combine(root, "wait-mod");
        Directory.CreateDirectory(mod);
        var meta = PenumbraModMeta.Parse($$"""
            { "FileVersion": 3, "Name": "Top",
              "Groups": [ { "Name": "Top A", "Type": "Single", "Options": [
                { "Name": "Plain", "Files": { "{{NormalPath}}": "Top A\\Plain\\n.tex" } },
                { "Name": "Stripes" }
              ] } ] }
            """);
        var plain = meta.Groups[0].Options[0].Ref;
        var stripes = meta.Groups[0].Options[1].Ref;
        ResourceGraph Graph(params ResourceReplacement[] replacements)
            => ResourceGraphBuilder.Build(GraphInput.ForMod(mod, meta, [], replacements, null, 1), new ModFileFactsCache(), new NoGameFiles(), CancellationToken.None);

        var before = Graph();
        Require(before.Find(NormalPath, plain) is { } theirs && before.FindOrElsewhere(NormalPath, stripes, expected: false) == theirs,
            "a path asked for in an option that lacks it is shown where the mod has it");
        Require(before.FindOrElsewhere(NormalPath, stripes, expected: true) == null,
            "a file just added to an option is waited for there, not shown as another option's file at the same path");

        var after = Graph(new ResourceReplacement { GamePath = NormalPath, Option = stripes.Serialize(), SourcePath = Path.Combine(root, "stripes_n.png"), IsNew = true });
        Require(after.FindOrElsewhere(NormalPath, stripes, expected: true) is { IsModContent: true } own && own.Option == stripes,
            "and it is found in its own option once the graph lists it");
    }

    private sealed class NoGameFiles : IVanillaFiles
    {
        public bool Exists(string gamePath) => false;
        public byte[]? TryReadBytes(string gamePath) => null;
    }

    private static PatternPath At(string gamePath, params string[] files) => new(gamePath, Math.Max(1, files.Length), files);

    private static void ThePatternIsWhatTheOptionsCarry()
    {
        var meta = PenumbraModMeta.Parse($$"""
            { "FileVersion": 3, "Name": "Top",
              "Groups": [ { "Name": "Top A", "Type": "Single", "Options": [
                { "Name": "Plain", "Files": { "{{NormalPath}}": "Top A\\Plain\\n.tex", "{{MaskPath}}": "Top A\\Plain\\m.tex" } },
                { "Name": "Dots",  "Files": { "{{NormalPath}}": "Top A\\Dots\\n.tex" } },
                { "Name": "Stripes" }
              ] } ] }
            """);
        var paths = AddPathPattern.Of(meta, meta.Groups[0]);
        Require(paths.Count == 2 && paths[0].GamePath == NormalPath && paths[0].Options == 2 && paths[0].RelPaths.Count == 2
                && paths[1].GamePath == MaskPath && paths[1].Options == 1,
            "a group's pattern is the game paths its options carry files at, the most used first, with their files");

        var picked = AddPathPattern.ByName([@"C:\new\ring_mask.tex", @"C:\new\ring_norm.tex"], paths, distinct: true);
        Require(picked is [1, 0], "a mask and a normal dropped on an empty option go to the paths the other options keep theirs at");
    }

    private static void NamesGiveThePath()
    {
        PatternPath[] paths = [At(NormalPath, @"Top A\Plain\plain_bump.tex"), At(MaskPath, @"Top A\Plain\plain_shine.tex"), At(ModelPath, @"Top A\Plain\top.mdl")];
        Require(AddPathPattern.ByName([@"C:\new\plain_shine.png"], paths, true) is [1],
            "a file named as one the options already have goes where that one is");
        Require(AddPathPattern.ByName([@"C:\new\Stripes Normal.png", @"C:\new\stripes_m.png"], paths, true) is [0, 1],
            "a texture named for its role goes to the path of that role, however the tool spelled it");
        Require(AddPathPattern.ByName([@"C:\new\stripes.png"], [At(NormalPath), paths[2]], true) is [0], "a texture goes to the only path of its kind");
        Require(AddPathPattern.ByName([@"C:\new\c0401e0001_top.mdl", @"C:\new\mt_c0201e0001_top_b.mtrl"],
                    [paths[2], At("chara/equipment/e0001/material/v0001/mt_c0201e0001_top_a.mtrl")], true) is [-1, -1],
            "a model or material named as another game file never takes the place of the one that is there");
        Require(AddPathPattern.ByName([@"C:\new\top.mdl", @"C:\new\C0201E0001_TOP.mdl"], paths, distinct: false) is [2, 2],
            "a model goes where a file of its name is, or where the game path is named so");
        Require(!AddPathPattern.Fits(@"C:\new\stripes_mask.png", paths[0]) && AddPathPattern.Fits(@"C:\new\stripes_mask.png", paths[1])
                && !AddPathPattern.Fits(@"C:\new\other.mdl", paths[0]) && AddPathPattern.Fits(@"C:\new\stripes.png", paths[0]),
            "a file fits a path of its kind unless its name says another texture role");
    }

    private static void NamesThatSayNothingLeaveItOpen()
    {
        PatternPath[] paths = [At(NormalPath), At(MaskPath)];
        Require(AddPathPattern.ByName([@"C:\new\stripes.png"], paths, true) is [-1], "a texture with no role in its name, and two paths it could go to, stays open");
        Require(AddPathPattern.ByName([@"C:\new\a_norm.png", @"C:\new\b_norm.png"], paths, distinct: true) is [-1, -1],
            "two normals for one option share no path");
        Require(AddPathPattern.ByName([@"C:\new\a_norm.png", @"C:\new\b_norm.png"], paths, distinct: false) is [0, 0],
            "two normals that each become an option both go to the normal's path");
        Require(AddPathPattern.ByName([@"C:\new\stripes_id.png"], paths, true) is [-1], "a texture of a role the group has no path for goes nowhere");
        Require(AddPathPattern.ByName([@"C:\new\stripes.png"], [], true) is [-1], "a group without files gives no path");
    }

    private static void LooksFillWhatNamesLeaveOpen()
    {
        // Paths whose names say no role, so only the looks tell them apart.
        PatternPath[] paths = [At("chara/equipment/e0001/texture/top_a_one.tex"), At("chara/equipment/e0001/texture/top_a_two.tex")];
        var normal = TextureLook.FromPixels(Normal(128, 150));
        var mask = TextureLook.FromPixels(Mask(230, 120));
        TextureLook[][] pathLooks = [[normal], [mask]];
        var likeNormal = TextureLook.FromPixels(Normal(126, 160));
        var likeMask = TextureLook.FromPixels(Mask(222, 130));
        string[] two = [@"C:\new\a.png", @"C:\new\b.png"];

        Require(likeNormal.Distance(normal) < 0.2 && likeNormal.Distance(mask) > 1 && normal.Distance(normal) == 0,
            "a texture is close to one that looks like it and far from another kind");
        Require(AddPathPattern.ByLook([-1, -1], two, paths, true, [likeMask, likeNormal], pathLooks) is [1, 0],
            "textures the names leave open go to the path whose files they look like");
        Require(AddPathPattern.ByLook([-1, 1], two, paths, true, [likeNormal, likeMask], pathLooks) is [0, 1],
            "a path a name already gave stays as it was");
        Require(AddPathPattern.ByLook([-1, -1], two, paths, distinct: true, [likeNormal, likeNormal], pathLooks) is [0, -1],
            "of two look-alikes for one option only the first takes the path");
        Require(AddPathPattern.ByLook([-1, -1], two, paths, distinct: false, [likeNormal, likeNormal], pathLooks) is [0, 0],
            "two look-alikes that each become an option both take it");
        Require(AddPathPattern.ByLook([-1, -1], two, paths, true, [null, TextureLook.FromPixels(Flat(new Rgba32(0, 0, 0, 0)))], pathLooks) is [-1, -1],
            "a file that can't be read, or one that looks like nothing there, stays open");
        Require(AddPathPattern.ByLook([-1], [@"C:\new\a.png"], paths, true, [likeNormal], [[normal], [normal]]) is [-1],
            "a texture as close to two paths goes to neither");
        Require(AddPathPattern.ByLook([-1], [@"C:\new\a_mask.png"], [At(NormalPath), At("chara/equipment/e0001/texture/top_a_two.tex")], true, [likeNormal], pathLooks) is [-1],
            "a look never sends a file named as a mask to the normal's path");
    }

    private static void LooksAreReadFromTheModsFiles(string root)
    {
        using var mod = new TestModFolder()
            .File("Top A/Plain/one.png", Png(Normal(128, 150)))
            .File("Top A/Plain/two.png", Png(Mask(230, 120)))
            .File("Top A/Dots/one.png", Png(Normal(130, 140)))
            .File("Top A/Dots/broken.png", [1, 2, 3])
            .Meta("""
                { "FileVersion": 3, "Name": "Top",
                  "Groups": [ { "Name": "Top A", "Type": "Single", "Options": [
                    { "Name": "Plain", "Files": { "chara/equipment/e0001/texture/top_a_one.tex": "Top A\\Plain\\one.png",
                                                   "chara/equipment/e0001/texture/top_a_two.tex": "Top A\\Plain\\two.png",
                                                   "chara/equipment/e0001/model/c0201e0001_top.mdl": "Top A\\Plain\\top.mdl" } },
                    { "Name": "Dots",  "Files": { "chara/equipment/e0001/texture/top_a_one.tex": "Top A\\Dots\\one.png",
                                                   "chara/equipment/e0001/texture/top_a_two.tex": "Top A\\Dots\\broken.png" } },
                    { "Name": "Away",  "Files": { "chara/equipment/e0001/texture/top_a_two.tex": "..\\outside.png" } },
                    { "Name": "Stripes" }
                  ] } ] }
                """);
        var meta = PenumbraModMeta.Load(mod.Path);
        var paths = AddPathPattern.Of(meta, meta.Groups[0]);
        var looks = AddPathPattern.LooksOf(paths, mod.Path, default);
        int one = paths.FindIndex(p => p.GamePath.EndsWith("one.tex")), two = paths.FindIndex(p => p.GamePath.EndsWith("two.tex")),
            model = paths.FindIndex(p => p.GamePath.EndsWith(".mdl"));
        Require(looks.Count == 3 && looks[one].Count == 2 && looks[two].Count == 1 && looks[model].Count == 0,
            "each texture path's looks come from the options' files: none for a broken one, one outside the mod, or a model");

        var first = Path.Combine(root, "first.png");
        var second = Path.Combine(root, "second.png");
        File.WriteAllBytes(first, Png(Mask(222, 130)));
        File.WriteAllBytes(second, Png(Normal(126, 160)));
        string[] sources = [first, second];
        var byName = AddPathPattern.ByName(sources, paths, distinct: true);
        var byLook = AddPathPattern.ByLook(byName, sources, paths, true, sources.Select(s => TextureLook.Of(s, default)).ToList(), looks);
        Require(byName is [-1, -1] && byLook[0] == two && byLook[1] == one,
            "two textures named for nothing, dropped on an empty option, go by their look to the paths the other options use");
    }

    // ── Images ───────────────────────────────────────────────────────────────

    /// <summary>A flat image with a checker of <paramref name="detail"/> over its left half.</summary>
    private static Rgba32[] Painted(Rgba32 flat, Rgba32 detail)
    {
        var pixels = new Rgba32[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                pixels[y * Size + x] = x < Size / 2 && (x / 4 + y / 4) % 2 == 0 ? detail : flat;
        return pixels;
    }

    private static Rgba32[] Flat(Rgba32 colour) => Painted(colour, colour);

    /// <summary>A normal map: lilac, its bumps a little off it.</summary>
    private static Rgba32[] Normal(byte flat, byte bump) => Painted(new Rgba32(flat, flat, 255), new Rgba32(bump, (byte)(255 - bump), 255));

    /// <summary>A mask: orange, its detail greener.</summary>
    private static Rgba32[] Mask(byte flat, byte detail) => Painted(new Rgba32(flat, 100, 40), new Rgba32(detail, 180, 90));

    private static byte[] Png(Rgba32[] pixels)
    {
        using var image = Image.LoadPixelData<Rgba32>(pixels, Size, Size);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }
}
