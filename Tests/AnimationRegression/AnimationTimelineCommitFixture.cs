using InstantEdit.Services.PenumbraMods;
﻿using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;

/// <summary>
/// A timeline edit can add files, such as an imported sound, next to the animation it edits.
/// In place, every option that maps the animation must map the added file too, or the sound
/// would play in one option and be missing in another; undo removes exactly those mappings.
/// </summary>
internal static class AnimationTimelineCommitFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        check(AnimationCommitService.AddedGamePath("sound/instant_edit/drama_b8124175.scd") &&
              AnimationCommitService.AddedGamePath("vfx/instant_edit/bow_0011aabb.avfx") &&
              AnimationCommitService.AddedGamePath("vfx/axie/texture/erp.atex"),
            "imported sounds, effects and their textures can be added");
        check(!AnimationCommitService.AddedGamePath("chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl") &&
              !AnimationCommitService.AddedGamePath("sound/../x.scd") && !AnimationCommitService.AddedGamePath("sound/x y.scd"),
            "models, escaping paths and unsafe names are never added");

        var root = Path.Combine(Path.GetTempPath(), "InstantEditTimelineCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string pap = "chara/human/c0101/animation/a0001/bt_common/emote/laugh.pap";
            const string other = "chara/human/c0101/animation/a0001/bt_common/emote/clap.pap";
            const string sound = "sound/instant_edit/drama_b8124175.scd";
            const string relative = "instant_edit/sound/instant_edit/drama_b8124175.scd";
            var metaPath = Path.Combine(root, "meta.json");
            var meta = ModMetadata.CreateV4ModMetadata("Timeline Test", "Author", "Description", "1.0", new JsonObject
            {
                ["Files"] = new JsonObject { [pap] = "files/laugh.pap" },
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray(),
            });
            meta["Groups"] = new JsonArray(new JsonObject
            {
                ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Style",
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Loud", ["Files"] = new JsonObject { [pap] = "files/loud.pap" } },
                    new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Other", ["Files"] = new JsonObject { [other] = "files/clap.pap" } }),
            }, new JsonObject
            {
                ["Type"] = "Multi", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Toggles",
                ["Options"] = new JsonArray(
                    new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Music", ["Files"] = new JsonObject { ["vfx/mod/bgm.avfx"] = "toggles/bgm.avfx" } }),
            });
            File.WriteAllText(metaPath, meta.ToJsonString());

            ModMetadata.AddAnimationResourceMapping(root, pap, sound, relative);
            var added = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            check(added["DefaultData"]!["Files"]![sound]!.GetValue<string>() == relative &&
                  added["Groups"]![0]!["Options"]![0]!["Files"]![sound]!.GetValue<string>() == relative,
                "an added sound is mapped in the default files and in the option that maps the animation");
            check(added["Groups"]![0]!["Options"]![1]!["Files"]![sound] is null,
                "an option that does not map the animation does not get the sound");
            reject(() => ModMetadata.AddAnimationResourceMapping(root, pap, sound, "instant_edit/other.scd"),
                "a game path the mod already maps is never mapped twice");
            reject(() => ModMetadata.AddAnimationResourceMapping(root, "chara/missing.pap", "sound/instant_edit/x_00000000.scd", "instant_edit/x.scd"),
                "a file can't be added for an animation the mod no longer maps");

            ModMetadata.RemoveAnimationResourceMapping(root, sound, relative);
            var removed = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            check(removed["DefaultData"]!["Files"]![sound] is null && removed["Groups"]![0]!["Options"]![0]!["Files"]![sound] is null &&
                  removed["DefaultData"]!["Files"]![pap]!.GetValue<string>() == "files/laugh.pap",
                "undo removes every mapping of the added file and keeps the animation's own");
            var before = File.ReadAllText(metaPath);
            ModMetadata.RemoveAnimationResourceMapping(root, sound, relative);
            check(File.ReadAllText(metaPath) == before, "removing a mapping that is already gone changes nothing");

            // A looping copy of an effect follows its original's toggle, not the animation's options.
            const string copy = "vfx/instant_edit/bgm_loop_0a1b2c3d.avfx";
            const string copyRelative = "instant_edit/vfx/instant_edit/bgm_loop_0a1b2c3d.avfx";
            check(ModMetadata.ModMapsGamePath(root, "VFX/Mod/BGM.avfx") && !ModMetadata.ModMapsGamePath(root, copy) &&
                  !ModMetadata.ModMapsGamePath(Path.Combine(root, "missing"), "vfx/mod/bgm.avfx"),
                "a mod maps a game path when any of its options does");
            ModMetadata.AddAnimationResourceMapping(root, "vfx/mod/bgm.avfx", copy, copyRelative);
            var beside = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            check(beside["Groups"]![1]!["Options"]![0]!["Files"]![copy]!.GetValue<string>() == copyRelative &&
                  beside["DefaultData"]!["Files"]![copy] is null && beside["Groups"]![0]!["Options"]![0]!["Files"]![copy] is null,
                "a copy is mapped only in the options that map its original");
            ModMetadata.RemoveAnimationResourceMapping(root, copy, copyRelative);
            check(JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![1]!["Options"]![0]!["Files"]!.AsObject().Count == 1,
                "undo removes the copy's mapping and keeps the original's");
            check(ModMetadata.AnimationMappedFiles(root, "vfx/mod/bgm.avfx").SequenceEqual(["toggles/bgm.avfx"]) &&
                  AnimationEditService.OwnCopies(root, "vfx/mod/bgm.avfx", Path.Combine(root, "toggles", "bgm.avfx"), Reverse, _ => { }) == null,
                "an original the mod maps to one file keeps one copy, mapped wherever it is, as before");

            PerFileCopies(root, check, reject);
            AttachOverrides(root, check, reject);
            RetimedTimelines(root, check, reject);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] Reverse(byte[] bytes) => [.. bytes.Reverse()];

    /// <summary>
    /// An expression's timeline retimed for a moving face saved in place: added only where the face's own file is mapped, not in an option
    /// holding another face file at that path; a mod that maps the timeline already, an off option too, would refuse the save's mapping, so
    /// the save keeps it; and the mod's own timeline is written over only when every option mapping it holds this face's file.
    /// </summary>
    private static void RetimedTimelines(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Path.Combine(parent, "Retimed");
        Directory.CreateDirectory(root);
        const string face = "chara/human/c0801/animation/f0002/nonresident/smile.pap";
        const string tmb = "chara/action/facial/pose/smile.tmb";
        const string added = "instant_edit/chara/action/facial/pose/smile.tmb";
        static JsonObject Option(string name, JsonObject files) => new() { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name, ["Files"] = files };
        var meta = ModMetadata.CreateV4ModMetadata("Face Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [face] = "faces/smile_a.pap" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Multi", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Faces",
            ["Options"] = new JsonArray(
                Option("Same face", new JsonObject { [face] = "faces/smile_a.pap" }),
                Option("Other face", new JsonObject { [face] = "faces/smile_b.pap" }),
                Option("Old timeline", new JsonObject { [tmb] = "old/smile.tmb" })),
        });
        var metaPath = Path.Combine(root, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());

        check(ModMetadata.MapsGamePath(meta, tmb) && !ModMetadata.MapsGamePath(meta, "chara/action/facial/pose/grin.tmb"),
            "retimed timeline: a timeline path an off option maps counts as mapped by the mod");
        reject(() => ModMetadata.AddAnimationResourceMapping(root, face, tmb, added),
            "retimed timeline: mapped wherever the face's game path is, an off option mapping the timeline refuses the save's mapping");
        ModMetadata.AddAnimationResourceMapping(root, face, tmb, added, "faces/smile_a.pap");
        var mapped = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        JsonNode? In(int option) => mapped["Groups"]![0]!["Options"]![option]!["Files"]![tmb];
        check(mapped["DefaultData"]!["Files"]![tmb]?.GetValue<string>() == added && In(0)?.GetValue<string>() == added && In(1) is null &&
              In(2)?.GetValue<string>() == "old/smile.tmb",
            "retimed timeline: mapped beside the face's own file only, not in an option holding another face file, other options as they were");
        check(ModMetadata.MappedOnlyBeside(mapped, tmb, added, face, "faces/smile_a.pap") &&
              !ModMetadata.MappedOnlyBeside(mapped, tmb, added, face, "faces/smile_b.pap") &&
              !ModMetadata.MappedOnlyBeside(mapped, tmb, "old/smile.tmb", face, "faces/smile_a.pap") &&
              !ModMetadata.MappedOnlyBeside(mapped, tmb, "missing.tmb", face, "faces/smile_a.pap"),
            "retimed timeline: the mod's own goes only with this face's file when every option mapping it maps that file too");
        mapped["Groups"]![0]!["Options"]![1]!["Files"]![tmb] = added;
        check(!ModMetadata.MappedOnlyBeside(mapped, tmb, added, face, "faces/smile_a.pap"),
            "retimed timeline: one an option for another face file shares isn't written over");
    }

    /// <summary>
    /// A placed prop's attach override goes into every option that maps the animation. An option that already
    /// held one for the same race, point and state has it replaced, and undo puts it back.
    /// </summary>
    private static void AttachOverrides(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Path.Combine(parent, "Attach");
        Directory.CreateDirectory(root);
        const string pap = "chara/human/c0801/animation/a0001/bt_common/emote/toast.pap";
        static string Atch(int index, float scale) => InstantEdit.Studio.Services.ModMetaWriter.AtchJson(
            new InstantEdit.Services.Animations.Timeline.AtchManipulation(801, "tsl", index,
                new InstantEdit.Services.Animations.Timeline.AtchEntry("n_buki_r", scale, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero)));
        var old = Atch(2, 1.5f);
        var other = Atch(0, 2f);
        var written = Atch(2, .85f);
        var meta = ModMetadata.CreateV4ModMetadata("Attach", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Mug",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "A", ["Files"] = new JsonObject { [pap] = "files/a.pap" },
                    ["Manipulations"] = new JsonArray(JsonNode.Parse(old), JsonNode.Parse(other)) },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "B", ["Files"] = new JsonObject { [pap] = "files/b.pap" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "C", ["Files"] = new JsonObject { ["chara/x.pap"] = "files/c.pap" } }),
        });
        var metaPath = Path.Combine(root, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        JsonNode Options() => JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]!;
        static string?[] Of(JsonNode option) => option["Manipulations"] is JsonArray list ? [.. list.Select(m => m?.ToJsonString())] : [];

        IReadOnlyList<AnimationManipulationChange>? recorded = null;
        var changes = ModMetadata.AddAnimationManipulations(root, pap, [written], c => recorded = c);
        var options = Options();
        check(Of(options[0]!).SequenceEqual([written, other]) && Of(options[1]!).SequenceEqual([written]) && Of(options[2]!).Length == 0 &&
              JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Manipulations"]!.AsArray().Count == 0,
            "an attach override goes into every option that maps the animation, replacing one at the same place");
        check(recorded == changes && changes.Count == 2 && changes.Count(c => c.Replaced == old) == 1 && changes.Count(c => c.Replaced == null) == 1 &&
              changes.All(c => c.Written == written),
            "the journal learns what each option held before the meta is written");
        var read = ModMetadata.AttachOverrides(root, pap, [801, 101]);
        check(read.Length == 2 && read.Single(m => m.State == 2) is { GenderRace: 801, Code: "tsl", Remove: false, Entry: { Bone: "n_buki_r", Scale: .85f } } &&
              read.Single(m => m.State == 0).Entry.Scale == 2f && ModMetadata.AttachOverrides(root, pap, [101]).IsEmpty &&
              ModMetadata.AttachOverrides(root, "chara/x.pap", [801]).IsEmpty,
            "the mod's attach overrides read back for the races and options that play the animation");

        ModMetadata.CheckAnimationManipulations(root, changes);
        ModMetadata.RemoveAnimationManipulations(root, changes);
        options = Options();
        check(Of(options[0]!).SequenceEqual([old, other]) && Of(options[1]!).Length == 0 && Of(options[2]!).Length == 0,
            "undo puts the replaced override back and removes the added one");
        var before = File.ReadAllText(metaPath);
        ModMetadata.CheckAnimationManipulations(root, changes);
        ModMetadata.RemoveAnimationManipulations(root, changes);
        check(File.ReadAllText(metaPath) == before, "undoing overrides already undone changes nothing");

        // Penumbra saving the mod again writes 0.0 where this writes 0, and indents.
        changes = ModMetadata.AddAnimationManipulations(root, pap, [written]);
        var penumbra = written.Replace(":0,", ":0.0,").Replace(":0}", ":0.0}");
        var resaved = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        foreach (var option in resaved["Groups"]![0]!["Options"]!.AsArray().Take(2))
            option!["Manipulations"]!.AsArray()[0] = JsonNode.Parse(penumbra);
        File.WriteAllText(metaPath, resaved.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        ModMetadata.CheckAnimationManipulations(root, changes);
        ModMetadata.RemoveAnimationManipulations(root, changes);
        options = Options();
        check(penumbra != written && Of(options[0]!).SequenceEqual([old, other]) && Of(options[1]!).Length == 0,
            "undo still knows its override after Penumbra saved the mod again");

        // A prop put back where the game has it takes the mod's override out, and undo brings it back.
        changes = ModMetadata.AddAnimationManipulations(root, pap, [], removed: [written]);
        options = Options();
        check(changes is [{ Written: null, Replaced: var taken }] && taken == old && Of(options[0]!).SequenceEqual([other]) && Of(options[1]!).Length == 0,
            "a removal takes the override at the same place out, and the journal keeps it");
        ModMetadata.CheckAnimationManipulations(root, changes);
        ModMetadata.RemoveAnimationManipulations(root, changes);
        check(Of(Options()[0]!).SequenceEqual([other, old]), "undo puts a removed override back");

        changes = ModMetadata.AddAnimationManipulations(root, pap, [written]);
        var edited = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        edited["Groups"]![0]!["Options"]![1]!["Manipulations"] = new JsonArray(JsonNode.Parse(Atch(2, 3f)));
        File.WriteAllText(metaPath, edited.ToJsonString());
        reject(() => ModMetadata.CheckAnimationManipulations(root, changes), "undo refuses an override changed after the save");
        reject(() => ModMetadata.AddAnimationManipulations(root, "chara/missing.pap", [written]), "an override can't be added for an animation the mod no longer maps");

        // A bending prop's IMC edit rides in the same journal as the attach overrides.
        var imcSlot = InstantEdit.Services.Animations.Timeline.GearPropSlots.ImcFor(new InstantEdit.Services.Animations.Timeline.GearPropSlot(1912, 1, "msg"));
        var beforeImc = File.ReadAllText(metaPath);
        var imcChanges = ModMetadata.AddAnimationManipulations(root, pap, [], imc: [imcSlot]);
        var imcOptions = Options();
        static string?[] Imcs(JsonNode option) => [.. Of(option).Where(m => JsonNode.Parse(m!)!["Type"]!.GetValue<string>() == "Imc")];
        var imcJson = JsonNode.Parse(Imcs(imcOptions[1]!).Single()!)!;
        check(imcChanges.Count == 2 && Imcs(imcOptions[0]!).Length == 1 && Imcs(imcOptions[2]!).Length == 0 &&
              imcJson["Type"]!.GetValue<string>() == "Imc" && imcJson["Manipulation"]!["ObjectType"]!.GetValue<string>() == "Weapon" &&
              imcJson["Manipulation"]!["PrimaryId"]!.GetValue<int>() == 1912 && imcJson["Manipulation"]!["SecondaryId"]!.GetValue<int>() == 1 &&
              imcJson["Manipulation"]!["Variant"]!.GetValue<int>() == 1 && imcJson["Manipulation"]!["EquipSlot"]!.GetValue<string>() == "Unknown" &&
              imcJson["Manipulation"]!["BodySlot"]!.GetValue<string>() == "Unknown" && imcJson["Manipulation"]!["Entry"]!["MaterialId"]!.GetValue<int>() == 1 &&
              imcJson["Manipulation"]!["Entry"]!["AttributeMask"]!.GetValue<int>() == 0x3FF && imcJson["Manipulation"]!["Entry"]!["SoundId"]!.GetValue<int>() == 0,
            "an IMC edit goes into every option that maps the animation, with Penumbra's field names");
        ModMetadata.CheckAnimationManipulations(root, imcChanges);
        ModMetadata.RemoveAnimationManipulations(root, imcChanges);
        var afterImc = Options();
        check(Imcs(afterImc[0]!).Length == 0 && Imcs(afterImc[1]!).Length == 0 &&
              JsonNode.Parse(beforeImc)!["Groups"]![0]!["Options"]!.AsArray().Select(o => Of(o!).Length).SequenceEqual(afterImc.AsArray().Select(o => Of(o!).Length)),
            "undo takes the IMC edit out again");

        var created = AnimationCommitService.CreateNewModMetadata("New", [], "[" + other + "]", added: [written]);
        check(created["DefaultData"]!["Manipulations"]!.AsArray().Select(m => m!.ToJsonString()).SequenceEqual([other, written]),
            "a new mod carries the override beside the collection's manipulations");
        created = AnimationCommitService.CreateNewModMetadata("New", [], "[" + other + "," + old + "]", added: [written]);
        check(created["DefaultData"]!["Manipulations"]!.AsArray().Select(m => m!.ToJsonString()).SequenceEqual([other, written]),
            "a new mod's override replaces the collection's for the same place");
    }

    /// <summary>
    /// An effect the mod maps to a different file in each option ("Gold", "Silver"): each option gets a copy
    /// made from its own file, at the copy's one game path, and an option without the effect gets none.
    /// </summary>
    private static void PerFileCopies(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Path.Combine(parent, "PerFile");
        Directory.CreateDirectory(Path.Combine(root, "fx"));
        const string effect = "vfx/mod/aura.avfx";
        const string copy = "vfx/instant_edit/aura_loop_0a1b2c3d.avfx";
        const string gold = "instant_edit/vfx/instant_edit/aura_loop_0a1b2c3d.avfx";
        const string silver = "instant_edit/vfx/instant_edit/aura_loop_0a1b2c3d_2.avfx";
        File.WriteAllBytes(Path.Combine(root, "fx", "gold.avfx"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(root, "fx", "silver.avfx"), [4, 5, 6]);
        var meta = ModMetadata.CreateV4ModMetadata("Per File", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Effect",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Gold", ["Files"] = new JsonObject { [effect] = "fx\\gold.avfx" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Silver", ["Files"] = new JsonObject { [effect] = "fx/silver.avfx" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "None", ["Files"] = new JsonObject() }),
        });
        var metaPath = Path.Combine(root, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());

        var skipped = new List<string>();
        var copies = AnimationEditService.OwnCopies(root, effect, Path.Combine(root, "fx", "gold.avfx"), Reverse, skipped.Add);
        check(ModMetadata.AnimationMappedFiles(root, effect).SequenceEqual(["fx/gold.avfx", "fx/silver.avfx"]) &&
              copies is { From: "fx/gold.avfx" } && copies.Others.Count == 1 &&
              copies.Others["fx/silver.avfx"].SequenceEqual(new byte[] { 6, 5, 4 }) && skipped.Count == 0,
            "a copy made from the gold file is the gold options' own; the silver file gets a copy made the same way");
        var none = AnimationEditService.OwnCopies(root, effect, Path.Combine(root, "fx", "gold.avfx"), null, skipped.Add);
        check(none is { From: "fx/gold.avfx", Others.Count: 0 } && skipped.Single().Contains("fx/silver.avfx"),
            "without a way to make it again, the silver options get no copy rather than the gold one");

        ModMetadata.AddAnimationResourceMapping(root, effect, copy, gold, "fx/gold.avfx");
        ModMetadata.AddAnimationResourceMapping(root, effect, copy, silver, "fx/silver.avfx");
        var options = JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]!;
        check(options[0]!["Files"]![copy]!.GetValue<string>() == gold && options[1]!["Files"]![copy]!.GetValue<string>() == silver &&
              options[2]!["Files"]![copy] is null,
            "each option maps the copy's one game path to the copy of its own file; an option without the effect gets none");
        reject(() => ModMetadata.AddAnimationResourceMapping(root, effect, copy, "instant_edit/other.avfx", "fx/gold.avfx"),
            "an option that maps the copy already is never mapped twice");
        reject(() => ModMetadata.AddAnimationResourceMapping(root, effect, "vfx/instant_edit/x_00000000.avfx", "instant_edit/x.avfx", "fx/bronze.avfx"),
            "a copy of a file no option maps any more is refused");
        ModMetadata.RemoveAnimationResourceMapping(root, copy, silver);
        options = JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]!;
        check(options[0]!["Files"]![copy]!.GetValue<string>() == gold && options[1]!["Files"]![copy] is null,
            "undo removes each option's copy by its own file");

        // Activation: the copy's game path resolves to the copy of the file in use; the others are only checked intact.
        AnimationFileChange Added(string relative, string from) => new(copy, Path.Combine(root, relative), "Per File", root, relative,
            "", "after", "", "staged", AddedFor: effect, AddedForFile: from);
        var validated = new List<string>();
        AnimationCommitService.VerifyActivationAsync([Added(gold, "fx/gold.avfx"), Added(silver, "fx/silver.avfx")],
            _ => Task.FromResult(Path.Combine(root, gold)), file => validated.Add(file.RelativePath), () => Task.CompletedTask).GetAwaiter().GetResult();
        check(validated.SequenceEqual([gold, silver]), "activation resolves the copy once, to the copy of the file in use, and checks every copy");
        reject(() => AnimationCommitService.VerifyActivationAsync([Added(gold, "fx/gold.avfx")],
                _ => Task.FromResult(Path.Combine(root, silver)), _ => { }, () => Task.CompletedTask).GetAwaiter().GetResult(),
            "activation still fails when the copy resolves to another option's copy");
    }
}
