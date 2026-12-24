using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Services.ModelParts;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary> Model parts: the option groups and files each save makes in a mod folder, and that an undo gives the same bytes back. </summary>
internal static partial class ModelPartsScenarios
{
    private const string OtherRace = "chara/equipment/e0123/model/c0101e0123_top.mdl";
    private const string HairPath = "chara/human/c0201/obj/hair/h0101/model/c0201h0101_hir.mdl";

    private static void CheckSaves(string root)
    {
        CheckSaveOver(Path.Combine(root, "over"));
        CheckOwnGroup(Path.Combine(root, "own"));
        CheckGoneToggles(Path.Combine(root, "gone"));
        CheckOtherSizes(Path.Combine(root, "sizes"));
        CheckVariant(Path.Combine(root, "variant"));
        CheckVariantBeside(Path.Combine(root, "beside"));
        CheckVariantPlaces(Path.Combine(root, "places"));
        CheckFailedSave(Path.Combine(root, "failed"));
        CheckUnusualFiles(Path.Combine(root, "unusual"));
        CheckNewMod(Path.Combine(root, "new"));
        CheckOtherModels(Path.Combine(root, "others"));
    }

    private static void CheckSaveOver(string root)
    {
        var mod = new Fixture(root, Default((GamePath, "Files/top.mdl")), []);
        mod.Model("Files/top.mdl", Coat());
        var (draft, state) = mod.Open(GamePath, "Files/top.mdl");
        Require(state is { RegularPrefix: "atr_tv_", RegularProblem: null, Supported: true, LiveMask: 1023 } && draft.Toggles.Single() is { Tag: "atr_tv_a", On: true, Ours: false },
            "model parts saves: a regular toggle no option has follows the item's settings");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Belt", null, on: false);
        draft.AddToggle("Collar", 'b', on: false);
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        var before = mod.Snapshot();
        var id = mod.SaveOver(draft, state, "Files/top.mdl");
        var written = new ModelPartsFile(File.ReadAllBytes(mod.At("Files/top.mdl")));
        Require(written.Parts.Count == 2 && written.Parts[0].Attributes.SequenceEqual(["atr_tv_b", "atrx_belt"]), "model parts saves: Save writes over the model's own file");
        var custom = mod.Group("Multi");
        Require(Options(custom).SequenceEqual(["Belt"]) && Bits(custom) == 0 && mod.Defaults().SequenceEqual(["atrx_belt=False"]),
            "model parts saves: a custom toggle gets an option with its name, off by default when it was made so");
        var imc = mod.Group("Imc");
        Require(Options(imc).SequenceEqual(["A", "Collar"]) && Bits(imc) == 0b01 && imc["Options"]!.AsArray().Select(option => (int)option!["AttributeMask"]!).SequenceEqual([1, 2]) &&
                (bool)imc["OnlyAttributes"]!,
            $"model parts saves: the first regular toggle's group takes over the letter the model had, still on ({string.Join(", ", Options(imc))}; {Bits(imc)})");
        Require(AttributeGroupService.PartOptions(mod.Folder, GamePath).Select(option => (option.Option, option.On)).Order()
                .SequenceEqual([("A", true), ("Belt", false), ("Collar", false)]) && AttributeGroupService.PartOptions(mod.Folder, HairPath).Count == 0,
            "model parts saves: the item's toggle options are listed with their defaults");
        var (again, now) = mod.Open(GamePath, "Files/top.mdl");
        Require(now.RegularProblem is null && again.Toggles.Select(toggle => (toggle.Tag, toggle.Name, toggle.On, toggle.Ours))
                .SequenceEqual([("atr_tv_a", "A", true, true), ("atr_tv_b", "Collar", false, true), ("atrx_belt", "Belt", false, true)]),
            "model parts saves: opened again, the window knows the toggles by their options");
        mod.Undo(id);
        Require(mod.Same(before), "model parts saves: undoing gives the mod back byte for byte");

        // An option's default, changed after the toggle was made.
        id = mod.SaveOver(draft, state, "Files/top.mdl");
        (again, now) = mod.Open(GamePath, "Files/top.mdl");
        again.SetOn(again.Toggles.Single(toggle => toggle.Name == "Belt"), true);
        Require(again.Changed, "model parts saves: a toggle's default is something to save");
        mod.SaveOver(again, now, "Files/top.mdl");
        Require(Bits(mod.Group("Multi")) == 1 && Bits(mod.Group("Imc")) == 0b01, "model parts saves: On by default changes the option's default");
        // Removing a part alone touches no option, so an undo doesn't care about later changes of them.
        (again, now) = mod.Open(GamePath, "Files/top.mdl");
        again.Select([again.Parts.ElementAt(1)]);
        again.Split();
        again.Select([again.Parts.ElementAt(1)]);
        again.Remove();
        mod.SaveOver(again, now, "Files/top.mdl");
        Require(!mod.LastBackup.Files.Any(file => file.RelPath == "meta.json"), "model parts saves: removing a part leaves meta.json alone");
    }

    private static void CheckOwnGroup(string root)
    {
        var own = Imc("Parts", 0b01, ("Sleeves", 1), ("Scarf", 4));
        var mod = new Fixture(root, Default((GamePath, "Files/top.mdl")), [own]);
        mod.Model("Files/top.mdl", Coat());
        var (draft, state) = mod.Open(GamePath, "Files/top.mdl");
        Require(state.RegularProblem is not null && draft.Toggles.Single() is { Name: "Sleeves", On: true, Ours: false } && state.Taken.Contains("atr_tv_c"),
            "model parts saves: a mod's own toggles are named after its options and stay its own");
        draft.Select([draft.Parts.First()]);
        draft.UseToggle(draft.Toggles[0]);
        draft.AddToggle("Belt", null, on: true);
        var group = mod.Group("Imc").ToJsonString();
        mod.SaveOver(draft, state, "Files/top.mdl");
        Require(mod.Group("Imc").ToJsonString() == group && Options(mod.Group("Multi")).SequenceEqual(["Belt"]) && Bits(mod.Group("Multi")) == 1,
            "model parts saves: custom toggles go beside a mod's own group, which stays as it is");
    }

    private static void CheckGoneToggles(string root)
    {
        // Two races' files: one toggle both have, one only the edited one has.
        var mod = new Fixture(root, Default((GamePath, "Files/f.mdl"), (OtherRace, "Files/m.mdl")), []);
        mod.Model("Files/f.mdl", Coat());
        mod.Model("Files/m.mdl", Coat());
        var (draft, state) = mod.Open(GamePath, "Files/f.mdl");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Belt", null, on: true);
        draft.Select([draft.Parts.Last()]);
        draft.AddToggle("Metal", null, on: true);
        mod.SaveOver(draft, state, "Files/f.mdl", all: true);
        Require(new ModelPartsFile(File.ReadAllBytes(mod.At("Files/m.mdl"))).Parts[2].Attributes.SequenceEqual(["atrx_metal"]) && Options(mod.Group("Multi")).SequenceEqual(["Belt", "Metal"]),
            "model parts saves: the other race's file gets the same toggles");
        (draft, state) = mod.Open(GamePath, "Files/f.mdl");
        draft.DeleteToggle(draft.Toggles.Single(toggle => toggle.Name == "Metal"));
        mod.SaveOver(draft, state, "Files/f.mdl");
        Require(Options(mod.Group("Multi")).SequenceEqual(["Belt", "Metal"]), "model parts saves: an option another race still needs stays");
        (draft, state) = mod.Open(OtherRace, "Files/m.mdl");
        draft.DeleteToggle(draft.Toggles.Single(toggle => toggle.Name == "Metal"));
        draft.DeleteToggle(draft.Toggles.Single(toggle => toggle.Name == "Belt"));
        mod.SaveOver(draft, state, "Files/m.mdl", all: true);
        Require(!mod.Has("Multi") && mod.Defaults().Count == 0, "model parts saves: the group goes with the last toggle");
    }

    private static void CheckOtherSizes(string root)
    {
        var mod = new Fixture(root, Default(), [Sizes(("Small", "Files/small.mdl"), ("Large", "Files/large.mdl"), ("Other", "Files/other.mdl"))]);
        mod.Model("Files/small.mdl", Coat());
        mod.Model("Files/large.mdl", Coat(size: 1.2f));
        mod.Model("Files/other.mdl", BodyPartScenarios.Build([Blocks(Cloth, [new Vector3(0, 0, 0)])]));
        var (draft, state) = mod.Open(GamePath, "Files/small.mdl");
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        var others = mod.Others(draft, "Files/small.mdl");
        Require(others.Count == 2 && ModelPartsMod.Matches(draft.File, draft.Writes(), others, default) == 1, "model parts saves: only the sizes that have the removed part count");
        var other = File.ReadAllBytes(mod.At("Files/other.mdl"));
        mod.SaveOver(draft, state, "Files/small.mdl", all: true);
        Require(new ModelPartsFile(File.ReadAllBytes(mod.At("Files/large.mdl"))).Parts.Count == 2 && File.ReadAllBytes(mod.At("Files/other.mdl")).AsSpan().SequenceEqual(other),
            "model parts saves: the sizes that have it lose it too, another stays as it is");
        var meta = PenumbraModMeta.Load(mod.Folder);
        var large = ModelPartsMod.ItemFiles(meta, GamePath)[1];
        Require(ModelPartsMod.OptionOf(meta, large, new Dictionary<string, List<string>> { ["Size"] = ["Large"] }) is var option && meta.OptionName(option) == "Large" &&
                Refuses(() => ModelPartsMod.OptionOf(meta, large with { RelPath = "Files/none.mdl" }, null)),
            "model parts saves: a file's option is found, and a file no option has isn't");
    }

    private static void CheckVariant(string root)
    {
        // Default files with a material beside the model, for two races.
        var mod = new Fixture(root, Default((GamePath, "Files/f.mdl"), (OtherRace, "Files/m.mdl"), ("chara/equipment/e0123/material/v0001/mt_c0201e0123_top_a.mtrl", "Files/a.mtrl")), []);
        mod.Model("Files/f.mdl", Coat());
        mod.Model("Files/m.mdl", Coat());
        mod.Model("Files/a.mtrl", [1, 2, 3]);
        var (draft, state) = mod.Open(GamePath, "Files/f.mdl");
        draft.Select([draft.Parts.ElementAt(1)]);
        draft.Remove();
        var before = mod.Snapshot();
        var (id, variant) = mod.SaveVariant(draft, state, "Files/f.mdl", new VariantPlace(null, "Coat variants", "No belt"));
        var group = mod.Group("Single");
        Require((string?)group["Name"] == "Coat variants" && Options(group).SequenceEqual(["Original", "No belt"]) && Bits(group) == 0 && variant is { Options: 1, Group: "Coat variants" },
            "model parts saves: a variant gets a group with Original first, which stays the default");
        var files = group["Options"]![1]!["Files"]!.AsObject();
        Require(files.Count == 1 && files.ContainsKey(GamePath) && mod.Unchanged(before, "Files/f.mdl", "Files/m.mdl") &&
                new ModelPartsFile(File.ReadAllBytes(mod.At(variant.File.RelPath))).Parts.Count == 3,
            "model parts saves: the variant is a file of its own, and the model stays as it was");
        mod.Undo(id);
        Require(mod.Same(before), "model parts saves: undoing takes the variant's files and group out again");
        (_, variant) = mod.SaveVariant(draft, state, "Files/f.mdl", new VariantPlace(null, "Coat variants", "No belt"), all: true);
        files = mod.Group("Single")["Options"]![1]!["Files"]!.AsObject();
        Require(files.Select(file => file.Key).Order().SequenceEqual([OtherRace, GamePath]) && files.Select(file => (string)file.Value!).Distinct().Count() == 2 && variant.Options == 1,
            "model parts saves: with the other race edited too, one option holds both files");

        // A second variant with a toggle, in the group just made: the first one's file and Original know nothing of it.
        (draft, state) = mod.Open(GamePath, "Files/f.mdl");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Collar", 'b', on: true);
        draft.AddToggle("Lace", null, on: true);
        var place = mod.Groups(GamePath).Single();
        (_, variant) = mod.SaveVariant(draft, state, "Files/f.mdl", new VariantPlace(place.Id, "", "With collar"));
        Require(Options(mod.Group("Single")).SequenceEqual(["Original", "No belt", "With collar"]) && Options(mod.Group("Imc")).SequenceEqual(["A", "Collar"]) &&
                Bits(mod.Group("Imc")) == 0b11 && Options(mod.Group("Multi")).SequenceEqual(["Lace"]),
            "model parts saves: a variant's toggles get options, and the letter the other files use comes along");
        (draft, state) = mod.Open(GamePath, "Files/f.mdl");
        Require(draft.Toggles.Single().Tag == "atr_tv_a" && state.Taken.Contains("atrx_lace"), "model parts saves: the original has no toggle of the variant's");
        (draft, state) = mod.Open(GamePath, variant.File.RelPath);
        draft.DeleteToggle(draft.Toggles.Single(toggle => toggle.Name == "Lace"));
        mod.SaveOver(draft, state, variant.File.RelPath);
        Require(!mod.Has("Multi") && Options(mod.Group("Imc")).SequenceEqual(["A", "Collar"]), "model parts saves: a toggle taken off the variant goes from the options");
    }

    private static void CheckVariantBeside(string root)
    {
        // The model comes from an option of a size group whose options hold more than the model.
        var sizes = Sizes(("Small", "Files/small.mdl"), ("Large", "Files/large.mdl"));
        var small = sizes["Options"]![0]!.AsObject();
        small["Files"]!["chara/equipment/e0123/texture/v01_c0201e0123_top_base.tex"] = "Files/small.tex";
        small["Manipulations"] = new JsonArray(new JsonObject { ["Type"] = "Eqp", ["Manipulation"] = new JsonObject { ["Entry"] = 1, ["SetId"] = 123, ["Slot"] = "Body" } });
        small["Description"] = "The small size.";
        var mod = new Fixture(root, Default(), [sizes]);
        mod.Model("Files/small.mdl", Coat());
        mod.Model("Files/large.mdl", Coat(size: 1.2f));
        mod.Model("Files/small.tex", [4, 5]);
        var (draft, state) = mod.Open(GamePath, "Files/small.mdl");
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        var place = mod.Groups(GamePath).Single();
        Require(place.Name == "Size" && place.Options.SequenceEqual(["Small", "Large"]), "model parts saves: a variant can join the group the model is from");
        var before = mod.Snapshot();
        var (id, variant) = mod.SaveVariant(draft, state, "Files/small.mdl", new VariantPlace(place.Id, "", "Small, no metal"));
        var added = mod.Group("Single")["Options"]![2]!.AsObject();
        Require((string?)added["Name"] == "Small, no metal" && added["Files"]!.AsObject().Count == 2 && added["Manipulations"]!.AsArray().Count == 1 && !added.ContainsKey("Description") &&
                (string?)added["Files"]!["chara/equipment/e0123/texture/v01_c0201e0123_top_base.tex"] == "Files/small.tex" && PathNormalizer.SameRel((string)added["Files"]![GamePath]!, variant.File.RelPath),
            "model parts saves: beside its own option, the variant keeps that option's other files and edits");
        mod.Undo(id);
        Require(mod.Same(before), "model parts saves: undoing a variant in a group of the mod gives the same bytes back");
        // All sizes: each keeps to its own option, so the size a character wears can still be picked.
        (_, variant) = mod.SaveVariant(draft, state, "Files/small.mdl", new VariantPlace(null, "Metal", "None"), all: true);
        var group = mod.Groups(GamePath).Single(item => item.Name == "Metal");
        Require(variant.Options == 2 && group.Options.SequenceEqual(["Original", "None", "None (Large)"]), $"model parts saves: each other size gets a variant of its own ({string.Join(", ", group.Options)})");
    }

    private static void CheckVariantPlaces(string root)
    {
        var low = Sizes(("Small", "Files/small.mdl"));
        var other = new JsonObject { ["Id"] = Guid.NewGuid(), ["Type"] = "Single", ["Name"] = "Colour", ["Priority"] = 0, ["Options"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Red" }) };
        low["Priority"] = 5;
        var mod = new Fixture(root, Default(), [low, other]);
        mod.Model("Files/small.mdl", Coat());
        var groups = mod.Groups(GamePath);
        Require(groups.Select(group => group.Name).SequenceEqual(["Size"]), "model parts saves: a group a stronger one hides isn't offered");
        string? Problem(VariantPlace place) => ModelPartsMod.Problem(groups, ["Size", "Colour"], place);
        Require(Problem(new VariantPlace(null, " ", "A")) is not null && Problem(new VariantPlace(null, "B", "")) is not null && Problem(new VariantPlace(null, "size", "A")) is not null &&
                Problem(new VariantPlace(groups[0].Id, "", "small")) is not null && Problem(new VariantPlace(null, "B", "original")) is not null &&
                Problem(new VariantPlace(null, "B", "A")) is null && Problem(new VariantPlace(groups[0].Id, "", "A")) is null,
            "model parts saves: a variant needs names nothing there has");
    }

    private static void CheckFailedSave(string root)
    {
        // The regular toggle's group can't be made, which shows only once the model file is written.
        var mod = new Fixture(root, Default((GamePath, "Files/top.mdl")), []);
        mod.Model("Files/top.mdl", Coat());
        var (draft, state) = mod.Open(GamePath, "Files/top.mdl");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Collar", 'b', on: true);
        var before = mod.Snapshot();
        Require(Refuses(() => mod.SaveOver(draft, state with { ImcEntry = null }, "Files/top.mdl")) && mod.Same(before), "model parts saves: a save that fails gives the model's file back");
        Require(Refuses(() => mod.SaveVariant(draft, state with { ImcEntry = null }, "Files/top.mdl", new VariantPlace(null, "Collars", "B"))) && mod.Same(before),
            "model parts saves: a variant that fails leaves no file and no group");

        // meta.json can be read but not written, neither for the save nor on the way back.
        Require(Blocked(path => path.EndsWith("meta.json", StringComparison.Ordinal), () => mod.SaveOver(draft, state, "Files/top.mdl")) is IOException && mod.Same(before) && !mod.HasBackups,
            "model parts saves: a meta.json that can't be written doesn't keep the model from going back");
        // The model can't go back either: the save history has to know what stayed.
        var writes = 0;
        var error = Blocked(path => path.EndsWith("meta.json", StringComparison.Ordinal) || path.EndsWith("top.mdl", StringComparison.Ordinal) && ++writes > 2, () => mod.SaveOver(draft, state, "Files/top.mdl"));
        Require(error is IOException { InnerException: not null } && !mod.Same(before) && mod.HasBackups, "model parts saves: a save that stays half done is in the save history");
        mod.Undo(mod.LastBackup.Id);
        Require(mod.Same(before), "model parts saves: and undoing it there gives the mod back");
    }

    /// <summary> What the save throws while files can't be written. </summary>
    private static Exception? Blocked(Func<string, bool> file, Action save)
    {
        InstantEdit.Services.ModFileWrite.StepForRegression = (_, path) =>
        {
            if (file(path))
                throw new IOException("Simulated failure");
        };
        try { save(); }
        catch (Exception e) { return e; }
        finally { InstantEdit.Services.ModFileWrite.StepForRegression = null; }
        return null;
    }

    private static void CheckUnusualFiles(string root)
    {
        // Another size that is nothing but the removed piece, and one in a format nobody reads.
        var mod = new Fixture(Path.Combine(root, "sizes"), Default(), [Sizes(("Small", "Files/small.mdl"), ("Metal", "Files/metal.mdl"), ("Old", "Files/old.mdl"))]);
        mod.Model("Files/small.mdl", Coat());
        mod.Model("Files/metal.mdl", BodyPartScenarios.Build([Blocks(Metal, [new Vector3(0, 1, 0)])]));
        mod.Model("Files/old.mdl", [1, 2, 3]);
        var (draft, state) = mod.Open(GamePath, "Files/small.mdl");
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        var others = mod.Others(draft, "Files/small.mdl");
        var plan = mod.Plan(draft, state, "Files/small.mdl", all: true);
        Require(others.Single(other => other.File.RelPath == "Files/old.mdl").Tags is null && ModelPartsMod.Matches(draft.File, draft.Writes(), others, default) == 0 && plan.Changes.Count == 1 && plan.Others.Count == 2,
            "model parts saves: a size the edit would leave nothing of stays as it is, and doesn't stop the save");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Collar", 'b', on: false);
        mod.SaveOver(draft, state, "Files/small.mdl");
        Require(Options(mod.Group("Imc")).Count == 10 && Bits(mod.Group("Imc")) == (1023 & ~2), "model parts saves: a size that can't be read keeps every regular toggle that was on");

        // One file for two sets.
        mod = new Fixture(Path.Combine(root, "sets"), Default((GamePath, "Files/top.mdl"), (OtherRace, "Files/top.mdl"), (GamePath.Replace("0123", "0456"), "Files/top.mdl")), []);
        Require(ModelPartsMod.OtherItems(PenumbraModMeta.Load(mod.Folder), GamePath) == 1, "model parts saves: another set with the same file is another item, another race isn't");

        // Variants that show different parts.
        List<JsonObject> entries = [ImcOf(1, 1023), ImcOf(1, 0b01), ImcOf(1, 0b10)];
        Require(AttributeGroupService.ReadPartToggles(null, GamePath, [], entries, 2) is { LiveMask: 0b10, RegularProblem: null } worn && worn.LiveTags.SequenceEqual(["atr_tv_b"]) &&
                AttributeGroupService.ReadPartToggles(null, GamePath, [], entries).LiveMask == 0b01, "model parts saves: the parts the worn variant shows are the ones that are on");
    }

    private static void CheckNewMod(string root)
    {
        var mod = new Fixture(Path.Combine(root, "source"), Default((GamePath, "Files/top.mdl")), [Imc("Parts", 0b01, ("Sleeves", 1), ("Scarf", 4))]);
        mod.Model("Files/top.mdl", Coat());
        var (draft, state) = mod.Open(GamePath, "Files/top.mdl");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Belt", null, on: false);
        draft.Select([draft.Parts.Last()]);
        draft.Remove();
        const string material = "chara/equipment/e0123/material/v0001/mt_c0201e0123_top_a.mtrl";
        var folder = Path.Combine(root, "made");
        Directory.CreateDirectory(folder);
        var edits = new JsonArray(new JsonObject { ["Type"] = "Eqp", ["Manipulation"] = new JsonObject { ["Entry"] = 1, ["SetId"] = 123, ["Slot"] = "Body" } },
            Atr("atrx_old", true));
        ModelPartsMod.CreateMod(folder, "Coat, no metal", "Author", mod.Plan(draft, state, "Files/top.mdl"), new Dictionary<string, byte[]> { [material] = [1, 2] }, edits, mod.Folder);
        var made = new Fixture(folder);
        var files = made.Meta()["DefaultData"]!["Files"]!.AsObject();
        Require((string?)made.Meta()["Name"] == "Coat, no metal" && files.Count == 2 && File.ReadAllBytes(made.At((string)files[material]!)).Length == 2 &&
                new ModelPartsFile(File.ReadAllBytes(made.At((string)files[GamePath]!))).Parts.Count == 2,
            "model parts saves: a new mod holds the edited model and what it brings along");
        Require(Options(made.Group("Imc")).SequenceEqual(["Sleeves", "Scarf"]) && Options(made.Group("Multi")).SequenceEqual(["Belt"]) && Bits(made.Group("Multi")) == 0 &&
                made.Meta()["DefaultData"]!["Manipulations"]!.AsArray().Count == 2 && made.Defaults().SequenceEqual(["atrx_belt=False"]),
            $"model parts saves: it keeps the mod's regular toggles and edits, and gets the custom ones ({string.Join(", ", made.Defaults())})");

        // From a game item, with the first toggles of both kinds.
        var game = new ModelPartsFile(Coat());
        var fresh = AttributeGroupService.ReadPartToggles(null, GamePath, [], GameImc());
        draft = new ModelPartsDraft(game, fresh.Toggles, fresh.RegularPrefix, fresh.RegularProblem, fresh.Taken);
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Collar", 'b', on: true);
        draft.AddToggle("Belt", null, on: true);
        folder = Path.Combine(root, "game");
        Directory.CreateDirectory(folder);
        ModelPartsMod.CreateMod(folder, "Coat", "Author", ModelPartsMod.Plan(new ItemModelFile(GamePath, ""), draft, fresh, [], false), new Dictionary<string, byte[]>(), null, null);
        made = new Fixture(folder);
        Require(Options(made.Group("Imc")).SequenceEqual(["A", "Collar"]) && Bits(made.Group("Imc")) == 0b11 && Options(made.Group("Multi")).SequenceEqual(["Belt"]) &&
                made.Meta()["DefaultData"]!["Files"]!.AsObject().Count == 1,
            "model parts saves: a game item becomes a mod with its toggles");
    }

    private static void CheckOtherModels(string root)
    {
        var hair = AttributeGroupService.ReadPartToggles(null, HairPath, null, null);
        Require(hair is { Supported: true, RegularPrefix: null }, "model parts saves: hair has custom toggles only");
        var mod = new Fixture(root, Default((HairPath, "Files/hair.mdl")), []);
        mod.Model("Files/hair.mdl", Coat());
        var (draft, state) = mod.Open(HairPath, "Files/hair.mdl");
        draft.Select([draft.Parts.First()]);
        draft.AddToggle("Bow", null, on: true);
        mod.SaveOver(draft, state, "Files/hair.mdl");
        Require(Options(mod.Group("Multi")).SequenceEqual(["Bow"]) && !mod.Has("Imc") && (string?)mod.Group("Multi")["Options"]![0]!["Manipulations"]![0]!["Manipulation"]!["Slot"] == "Hair",
            "model parts saves: a hair's toggle gets an option");
        var weapon = AttributeGroupService.ReadPartToggles(null, "chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl", [], null);
        Require(!weapon.Supported && new ModelPartsDraft(new ModelPartsFile(Coat()), weapon.Toggles, weapon.RegularPrefix, weapon.RegularProblem, weapon.Taken, weapon.Supported).ToggleProblem is not null,
            "model parts saves: a weapon has no toggles");
        var mixed = AttributeGroupService.ReadPartToggles(null, GamePath, new JsonArray(ImcEdit(1, 1), ImcEdit(2, 7)), GameImc(3));
        Require(mixed.RegularProblem is not null && AttributeGroupService.ReadPartToggles(null, GamePath, null, GameImc(3)).RegularProblem is not null &&
                AttributeGroupService.ReadPartToggles(null, GamePath, [], null).RegularProblem is not null,
            "model parts saves: a regular toggle that would undo the item's settings isn't offered");
    }

    // ── The mod folder ───────────────────────────────────────────────────────

    /// <summary> A mod folder with its cache and backups, saved into the way the window does. </summary>
    private sealed class Fixture
    {
        private readonly string _cache;
        private readonly ModBackupStore? _backups;

        public string Folder { get; }

        public Fixture(string folder)
        {
            Folder = folder;
            _cache = string.Empty;
        }

        public Fixture(string root, JsonObject defaults, JsonObject[] groups)
        {
            Folder = Path.Combine(root, "mod");
            _cache = Path.Combine(root, "cache");
            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(_cache);
            Directory.CreateDirectory(Path.Combine(root, "config"));
            _backups = new ModBackupStore(Path.Combine(root, "config"));
            var meta = ModMetadata.CreateV4ModMetadata("Ring Mod", "Author", "", "1.0", defaults);
            meta["Groups"] = new JsonArray([.. groups]);
            File.WriteAllText(At("meta.json"), meta.ToJsonString());
        }

        public bool HasBackups => _backups!.All.Any();

        public BackupEntry LastBackup => _backups!.All.OrderByDescending(entry => entry.At).First();

        public string At(string relative) => Path.Combine(Folder, relative.Replace('\\', '/'));

        public void Model(string relative, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
            File.WriteAllBytes(At(relative), bytes);
        }

        public (ModelPartsDraft Draft, PartToggleState State) Open(string gamePath, string relative)
        {
            var state = AttributeGroupService.ReadPartToggles(Folder, gamePath, [], gamePath == HairPath ? null : GameImc());
            return (new ModelPartsDraft(new ModelPartsFile(File.ReadAllBytes(At(relative))), state.Toggles, state.RegularPrefix, state.RegularProblem, state.Taken, state.Supported), state);
        }

        private ItemModelFile FileOf(string relative)
            => ModelPartsMod.ItemFiles(PenumbraModMeta.Load(Folder), GamePath).Concat(ModelPartsMod.ItemFiles(PenumbraModMeta.Load(Folder), HairPath)).First(file => PathNormalizer.SameRel(file.RelPath, relative));

        public IReadOnlyList<ItemModel> Others(ModelPartsDraft draft, string relative)
            => [.. ModelPartsMod.ItemFiles(PenumbraModMeta.Load(Folder), FileOf(relative).GamePath).Where(file => !PathNormalizer.SameRel(file.RelPath, relative))
                .Select(file => (file, Model: Read(file.RelPath))).Select(item => new ItemModel(item.file, () => item.Model, item.Model is { } model ? draft.TogglesOf(model) : null))];

        private ModelPartsFile? Read(string relative)
        {
            try { return new ModelPartsFile(File.ReadAllBytes(At(relative))); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException) { return null; }
        }

        public ModelPartsSave Plan(ModelPartsDraft draft, PartToggleState state, string relative, bool all = false)
            => ModelPartsMod.Plan(FileOf(relative), draft, state, Others(draft, relative), all);

        public Guid SaveOver(ModelPartsDraft draft, PartToggleState state, string relative, bool all = false)
        {
            using var backup = _backups!.Begin(Folder, ModBackupStore.IdOf(Folder), "Model parts", _cache);
            ModelPartsMod.SaveOver(Folder, backup, Plan(draft, state, relative, all));
            Require(backup.CommitDone() is null, "model parts saves: the backup is recorded");
            return backup.Entry.Id;
        }

        public (Guid Id, WrittenVariant Variant) SaveVariant(ModelPartsDraft draft, PartToggleState state, string relative, VariantPlace place, bool all = false)
        {
            using var backup = _backups!.Begin(Folder, ModBackupStore.IdOf(Folder), "Model parts", _cache);
            var source = ModelPartsMod.OptionOf(PenumbraModMeta.Load(Folder), FileOf(relative), null);
            var variant = ModelPartsMod.SaveVariant(Folder, backup, Plan(draft, state, relative, all), source, place);
            Require(backup.CommitDone() is null, "model parts saves: the backup is recorded");
            return (backup.Entry.Id, variant);
        }

        public void Undo(Guid id)
            => Require(_backups!.Restore(id, Folder, _cache, new FakeReloader()).Skipped.Count == 0, "model parts saves: an undo skips no file");

        public IReadOnlyList<VariantGroup> Groups(string gamePath) => ModelPartsMod.Groups(PenumbraModMeta.Load(Folder), gamePath);

        public Dictionary<string, byte[]> Snapshot()
            => Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(Folder, file).Replace('\\', '/'), File.ReadAllBytes);

        public bool Same(Dictionary<string, byte[]> before)
        {
            var now = Snapshot();
            return now.Count == before.Count && Unchanged(before, [.. before.Keys]);
        }

        public bool Unchanged(Dictionary<string, byte[]> before, params string[] files) => files.All(file => File.Exists(At(file)) && File.ReadAllBytes(At(file)).AsSpan().SequenceEqual(before[file]));

        public JsonNode Meta() => JsonNode.Parse(File.ReadAllText(At("meta.json")))!;

        public bool Has(string type) => Meta()["Groups"]!.AsArray().Any(group => (string?)group!["Type"] == type);

        public JsonNode Group(string type) => Meta()["Groups"]!.AsArray().Last(group => (string?)group!["Type"] == type)!;

        public List<string> Defaults()
            => [.. (Meta()["DefaultData"]?["Manipulations"]?.AsArray() ?? []).Where(item => (string?)item!["Type"] == "Atr")
                .Select(item => $"{item!["Manipulation"]!["Attribute"]}={item["Manipulation"]!["Entry"]!.GetValue<bool>()}")];
    }

    private static List<string> Options(JsonNode group) => [.. group["Options"]!.AsArray().Select(option => (string)option!["Name"]!)];

    private static int Bits(JsonNode group) => group["DefaultSettings"]?.GetValue<int>() ?? 0;

    private static JsonObject Default(params (string GamePath, string File)[] files)
        => new() { ["Files"] = new JsonObject(files.Select(file => KeyValuePair.Create(file.GamePath, (JsonNode?)file.File))), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() };

    private static JsonObject Sizes(params (string Name, string File)[] options) => new()
    {
        ["Id"] = Guid.NewGuid(), ["Type"] = "Single", ["Name"] = "Size", ["Priority"] = 0, ["DefaultSettings"] = 0,
        ["Options"] = new JsonArray([.. options.Select(option => new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = option.Name, ["Files"] = new JsonObject { [GamePath] = option.File } })]),
    };

    private static JsonObject ImcOf(int material, int mask) => AttributeGroupService.ImcEntry(material, 0, 0, 0, mask, 0);

    private static JsonObject Imc(string name, int defaults, params (string Name, int Mask)[] options) => new()
    {
        ["Id"] = Guid.NewGuid(), ["Type"] = "Imc", ["Name"] = name, ["Description"] = "Made by hand.", ["Priority"] = 1, ["DefaultSettings"] = defaults, ["AllVariants"] = true, ["OnlyAttributes"] = true,
        ["Identifier"] = new JsonObject { ["PrimaryId"] = 123, ["SecondaryId"] = 0, ["Variant"] = 1, ["ObjectType"] = "Equipment", ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown" },
        ["DefaultEntry"] = ImcOf(1, 0),
        ["Options"] = new JsonArray([.. options.Select(option => new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = option.Name, ["AttributeMask"] = option.Mask })]),
    };

    private static JsonObject ImcEdit(int variant, int material) => new()
    {
        ["Type"] = "Imc",
        ["Manipulation"] = new JsonObject
        {
            ["Entry"] = ImcOf(material, 1023), ["ObjectType"] = "Equipment", ["PrimaryId"] = 123, ["SecondaryId"] = 0, ["Variant"] = variant, ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown",
        },
    };

    private static JsonObject Atr(string tag, bool on) => new()
    {
        ["Type"] = "Atr", ["Manipulation"] = new JsonObject { ["Entry"] = on, ["Attribute"] = tag, ["Slot"] = "Body", ["Id"] = 123, ["GenderRaceCondition"] = 0 },
    };

    /// <summary> The item's settings in the game: a default and its variants, with every regular toggle on. </summary>
    private static List<JsonObject> GameImc(int count = 2) => [.. Enumerable.Range(0, count).Select(_ => ImcOf(1, 1023))];
}
