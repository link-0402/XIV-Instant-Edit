using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui;

/// <summary>
/// Saving a prop from another mod: its private copy (model, material, texture) is added beside the animation, and the
/// material's 255 other version folders are aliases that map to the one staged file. Undo takes every mapping out and
/// deletes each file once. Runs the commit service's staging and the steps its commit and undo take for added files on
/// temporary mod folders; the Penumbra side (activation, reloads) is checked in game.
/// </summary>
internal static class PropCopyCommitFixture
{
    private const string Body = "chara/weapon/w9001/obj/body/b9000/";
    private const string Model = Body + "model/w9001b9000.mdl";
    private const string Material = Body + "material/v0001/mt_w9001b9000_a.mtrl";
    private const string Texture = Body + "texture/w9001b9000_a_d.tex";
    private const string Pap = "chara/human/c0101/animation/a0001/bt_common/emote/laugh.pap";
    private const string OtherPap = "chara/human/c0101/animation/a0001/bt_common/emote/clap.pap";
    private const string SlotSklb = "chara/weapon/w1912/skeleton/base/b0001/skl_w1912b0001.sklb";
    private const string SlotPap = "chara/weapon/w1912/animation/a0001/wp_common/resident/weapon.pap";
    private const string SlotBody = "chara/weapon/w1912/obj/body/b0001/";
    private const string SlotModel = SlotBody + "model/w1912b0001.mdl";
    private const string SlotMaterial = SlotBody + "material/v0001/mt_w1912b0001_a.mtrl";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        AddedPaths(check);
        var root = Path.Combine(Path.GetTempPath(), "InstantEditPropCopyCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            BuiltCopy(root, check);
            NewMod(root, check);
            InPlace(root, check, reject);
            SharedDependency(root, check);
            OwnFilesBesideOwner(root, check, reject);
            OwnFilesPartlyHeld(root, check);
            SourceGone(root, check);
            SlotFiles(root, check, reject);
            SlotFilesFromNewMod(root, check);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AddedPaths(Action<bool, string> check)
    {
        check(AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b9000/model/w9001b9000.mdl") &&
              AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b9000/material/v0007/mt_x_a.mtrl") &&
              AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b9000/texture/x_d.tex"),
            "a private prop body's model, materials and textures can be added");
        check(!AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b0200/model/w9001b0200.mdl") &&
              !AnimationCommitService.AddedGamePath("chara/equipment/e0001/model/c0101e0001_top.mdl") &&
              !AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b9000/model/../../b0200/model/w9001b0200.mdl") &&
              !AnimationCommitService.AddedGamePath("chara/weapon/w9001/obj/body/b9000/w9001b9000.imc"),
            "a shipped body's model, gear models, escaping paths and other kinds of file are never added");
        check(AnimationCommitService.AddedGamePath(SlotSklb) && AnimationCommitService.AddedGamePath(SlotPap) &&
              AnimationCommitService.AddedGamePath(SlotModel) && AnimationCommitService.AddedGamePath(SlotMaterial) &&
              AnimationCommitService.AddedGamePath(SlotBody + "texture/w1912b0001_a_d.tex"),
            "a game prop slot's skeleton, weapon.pap, and its body's model, materials and textures can be added");
        check(!AnimationCommitService.AddedGamePath("chara/weapon/w1912/obj/body/b0002/model/w1912b0002.mdl") &&
              !AnimationCommitService.AddedGamePath(SlotBody + "b0001.imc") &&
              !AnimationCommitService.AddedGamePath("chara/weapon/w1913/skeleton/base/b0001/skl_w1913b0001.sklb") &&
              !AnimationCommitService.AddedGamePath("chara/weapon/w1912/animation/a0001/wp_common/resident/other.pap") &&
              !AnimationCommitService.AddedGamePath("chara/weapon/w1912/skeleton/base/b0002/skl_w1912b0002.sklb"),
            "another body of the slot's set, its IMC, another set and the set's other files are never added");
    }

    /// <summary>
    /// Every path a built copy holds can be saved: model, material, texture and its DX11 <c>--</c> twin, and the 255
    /// aliases, as <see cref="PropCopies.Build"/> names them.
    /// </summary>
    private static void BuiltCopy(string parent, Action<bool, string> check)
    {
        var dir = Path.Combine(parent, "Built");
        Directory.CreateDirectory(dir);
        const string stored = "chara/monster/m8044/obj/body/b0001/texture/v01_m8044b0001_d.tex";
        File.WriteAllBytes(Path.Combine(dir, "a.mdl"), [1]);
        File.WriteAllBytes(Path.Combine(dir, "a.mtrl"), PropModelSourcesFixture.Material((stored, true)));
        File.WriteAllBytes(Path.Combine(dir, "d.tex"), [2]);
        var texture = PropModelSources.PrivateTexturePath(Body, stored, ImmutableDictionary<string, string>.Empty);
        var source = new TimelinePropSource("phones", "Phones", "chara/monster/m8044/obj/body/b0001/model/m8044b0001.mdl", 9001, 9000,
            ImmutableDictionary<string, string>.Empty
                .Add(Model, "file:" + Path.Combine(dir, "a.mdl"))
                .Add(Material, "file:" + Path.Combine(dir, "a.mtrl"))
                .Add(texture, "file:" + Path.Combine(dir, "d.tex"))
                .Add(InstantEdit.Services.PathRules.Dx11TexturePath(texture, 0x8000), "file:" + Path.Combine(dir, "d.tex")),
            ImmutableDictionary<string, string>.Empty.Add(stored, texture));
        var copy = PropCopies.Build(source, _ => null);
        var refused = copy.Files.Keys.Concat(copy.Aliases.Keys).Where(path => !AnimationCommitService.AddedGamePath(path)).ToArray();
        check(copy.Files.Count == 4 && copy.Files.Keys.Any(path => path.Contains("/--", StringComparison.Ordinal)) && refused.Length == 0 &&
              AnimationEditService.KeptAliases(copy.Aliases, copy.Files, copy.Files).Count == 255,
            $"every file and alias of a built copy, the DX11 twin included, can be added (refused: {string.Join(", ", refused)})");
    }

    private static ImmutableDictionary<string, byte[]> Files() => ImmutableDictionary<string, byte[]>.Empty
        .Add(Model, [1, 2, 3]).Add(Material, [4, 5, 6]).Add(Texture, [7, 8, 9]);

    private static ImmutableDictionary<string, string> Aliases()
    {
        var aliases = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        for (var version = 0; version <= 255; ++version)
            if (version != 1)
                aliases[Material.Replace("/v0001/", $"/v{version:D4}/")] = Material;
        return aliases.ToImmutable();
    }

    private static string[] MaterialKeys(JsonNode files) =>
        [.. files.AsObject().Where(pair => pair.Key.EndsWith(".mtrl", StringComparison.Ordinal)).Select(pair => pair.Key)];

    /// <summary>A new mod: one material file, 256 default mappings to it.</summary>
    private static void NewMod(string parent, Action<bool, string> check)
    {
        var modRoot = Path.Combine(parent, "New Mod");
        var staging = Path.Combine(parent, "New Staging");
        Directory.CreateDirectory(staging);
        // As the commit service stages a new mod's added files.
        var staged = Files().Select((pair, i) =>
        {
            var file = Path.Combine(staging, i + ".staged");
            File.WriteAllBytes(file, pair.Value);
            return new AnimationFileChange(pair.Key, Path.GetFullPath(Path.Combine(modRoot, "files/" + pair.Key)), "New Mod", modRoot,
                "files/" + pair.Key, "", AnimationPap.Hash(pair.Value), "", file, AddedFor: Pap);
        }).ToList();
        var all = staged.Concat(AnimationCommitService.Aliased(staged, Aliases())).ToList();
        var material = staged.Single(f => f.GamePath == Material);
        check(all.Count == 3 + 255 && all.Where(f => f.AliasOf != null).All(f => f.AliasOf == Material &&
                  f.Target == material.Target && f.RelativePath == "files/" + Material && f.Staged == material.Staged),
            "each alias is journaled with its material's file, relative path and staged copy");
        check(!AnimationCommitService.SharesTarget(all), "aliases sharing their material's file are no two edits of one file");
        check(AnimationCommitService.SharesTarget([.. staged, material with { GamePath = Body + "material/v0001/mt_other.mtrl" }]),
            "two added files at one target still are");
        foreach (var file in all)
            AnimationCommitService.WriteAdded(file, all, inPlace: false);
        var written = Directory.EnumerateFiles(modRoot, "*", SearchOption.AllDirectories).ToArray();
        check(written.Length == 3 && written.Count(f => f.EndsWith(".mtrl", StringComparison.Ordinal)) == 1,
            $"a new mod gets one material file (wrote {written.Length} files)");
        var meta = AnimationCommitService.CreateNewModMetadata("New Mod", all, "[]");
        var defaults = meta["DefaultData"]!["Files"]!;
        var keys = MaterialKeys(defaults);
        check(keys.Length == 256 && keys.All(key => defaults[key]!.GetValue<string>() == "files/" + Material) &&
              defaults[Model]!.GetValue<string>() == "files/" + Model,
            $"the new mod maps all 256 material versions to that one file ({keys.Length} mapped)");
    }

    /// <summary>
    /// A file a library also gives (a copied library effect's texture), marked as a shared dependency: only that entry carries the mark,
    /// it survives the journal being read back, and undo checks and deletes it like any added file.
    /// </summary>
    private static void SharedDependency(string parent, Action<bool, string> check)
    {
        var mod = Path.Combine(parent, "Shared Mod");
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);
        File.WriteAllText(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata("Shared Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Pap] = "files/laugh.pap" }, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        }).ToJsonString());
        var store = new AnimationJournalStore(Path.Combine(parent, "Shared Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store);
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb"), null, [Pap],
            [new AnimationResource(Pap, Path.Combine(mod, "files", "laugh.pap"), "hash", "Shared Mod", mod, "files/laugh.pap")], DateTime.UtcNow, true);
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null));
        var journal = commits.PrepareAsync(request, new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty),
            ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None, (Pap, Files(), null, null, null),
            ownFiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Texture.ToUpperInvariant() }).GetAwaiter().GetResult();
        check(journal.Files.Single(f => f.GamePath == Texture) is { SharedDependency: true } marked && journal.Files.Count(f => f.SharedDependency) == 1 &&
              marked.RelativePath == "instant_edit/" + Texture,
            "only the added file a library also gives is marked as a shared dependency, in the added folder when nothing is there yet");
        journal.ReusedFrom[Model] = "Other Mod";
        store.Save(journal);
        var reloaded = store.Load().Single(j => j.Id == journal.Id);
        var texture = reloaded.Files.Single(f => f.GamePath == Texture);
        check(texture.SharedDependency && reloaded.Files.Count(f => f.SharedDependency) == 1 && reloaded.ReusedFrom.GetValueOrDefault(Model) == "Other Mod",
            "the mark and the mod a reused file came from survive the journal being read back");
        var valid = true;
        foreach (var file in reloaded.Files)
            try { commits.ValidateTarget(reloaded, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid, "recovery accepts the marked entry");
        foreach (var file in reloaded.Files)
            AnimationCommitService.WriteAdded(file, reloaded.Files, inPlace: true);
        var written = File.Exists(texture.Target);
        var refused = false;
        try { AnimationCommitService.CheckAddedUndo(texture with { AfterHash = "changed" }); }
        catch (IOException) { refused = true; }
        AnimationCommitService.CheckAddedUndo(texture);
        var deleted = reloaded.Files.Where(file => AnimationCommitService.UndoAdded(file, reloaded.Files)).Select(file => file.GamePath).ToList();
        check(written && refused && deleted.Contains(Texture) && !File.Exists(texture.Target),
            "undo checks the marked file's hash and deletes it like any added file");
    }

    /// <summary>
    /// In place, a library copy another emote's option of the mod holds already (single-select options, one emote each): the save writes
    /// its own under a fresh name and maps it only beside its animation, where the plain mapping would refuse; undo takes only its own away.
    /// </summary>
    private static void OwnFilesBesideOwner(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        const string bell = "sound/instant_edit/bell_0123abcd.scd";
        var mod = Path.Combine(parent, "Options Mod");
        var held = Path.Combine(mod, "instant_edit", "sound", "instant_edit", "bell_0123abcd.scd");
        Directory.CreateDirectory(Path.GetDirectoryName(held)!);
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(held, [3, 3]);
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);
        var meta = ModMetadata.CreateV4ModMetadata("Options Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Emote",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Clap", ["Files"] = new JsonObject { [OtherPap] = "files/clap.pap", [bell] = "instant_edit/" + bell } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Laugh", ["Files"] = new JsonObject { [Pap] = "files/laugh.pap" } }),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var laugh = new AnimationResource(Pap, Path.Combine(mod, "files", "laugh.pap"), "hash", "Options Mod", mod, "files/laugh.pap");
        check(!AnimationEditService.Owned(bell, ModMetadata.ReadV4ModMetadata(mod), laugh, []),
            "the laugh's option doesn't hold the copy the clap's option maps, so the save writes it");

        var store = new AnimationJournalStore(Path.Combine(parent, "Options Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store);
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb"), null, [Pap],
            [laugh], DateTime.UtcNow, true);
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null));
        var journal = commits.PrepareAsync(request, new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty),
            ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None, (Pap, ImmutableDictionary<string, byte[]>.Empty.Add(bell, [3, 3]), null, null, null),
            ownFiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { bell }).GetAwaiter().GetResult();
        var copy = journal.Files.Single(f => f.GamePath == bell);
        check(copy.SharedDependency && copy.RelativePath.StartsWith("instant_edit/sound/instant_edit/bell_0123abcd.ie", StringComparison.Ordinal) &&
              copy.RelativePath.EndsWith(".scd", StringComparison.Ordinal) && !InstantEdit.Services.PathRules.SamePhysicalPath(copy.Target, held),
            $"the copy another option holds gets a fresh name of this save's own ({copy.RelativePath})");
        var valid = true;
        try { commits.ValidateTarget(journal, copy); }
        catch (InvalidDataException) { valid = false; }
        check(valid, "recovery accepts the copy under its fresh name");
        reject(() => ModMetadata.AddAnimationResourceMappings(mod, Pap, [(bell, copy.RelativePath)]),
            "the plain mapping would refuse it, as another option maps the path");

        AnimationCommitService.WriteAdded(copy, journal.Files, inPlace: true);
        var saved = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var options = saved["Groups"]![0]!["Options"]!;
        check(options[1]!["Files"]![bell]?.GetValue<string>() == copy.RelativePath && options[0]!["Files"]![bell]?.GetValue<string>() == "instant_edit/" + bell &&
              saved["DefaultData"]!["Files"]![bell] == null && File.Exists(copy.Target) && File.ReadAllBytes(held).SequenceEqual(new byte[] { 3, 3 }),
            "the copy maps only in the laugh's option; the clap's option keeps its own file and mapping");

        AnimationCommitService.CheckAddedUndo(copy);
        var deleted = AnimationCommitService.UndoAdded(copy, journal.Files);
        var undone = JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]![0]!["Options"]!;
        check(deleted && !File.Exists(copy.Target) && File.Exists(held) && undone[1]!["Files"]![bell] == null &&
              undone[0]!["Files"]![bell]?.GetValue<string>() == "instant_edit/" + bell,
            "undo takes away only this save's file and mapping");
    }

    /// <summary>
    /// In place, a clip whose options are split: the default data maps clips X and Z, an option maps Z too. X is saved with a library bell,
    /// then Z with the same bell: Z writes its own copy for the option and still plays X's in the default data, so undoing X's save waits.
    /// </summary>
    private static void OwnFilesPartlyHeld(string parent, Action<bool, string> check)
    {
        const string bell = "sound/instant_edit/bell_4567cdef.scd";
        var mod = Path.Combine(parent, "Split Mod");
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(Path.Combine(mod, "files", "clap.pap"), [8]);
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh_alt.pap"), [10]);
        var meta = ModMetadata.CreateV4ModMetadata("Split Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [OtherPap] = "files/clap.pap", [Pap] = "files/laugh.pap" },
            ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Laugh",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Alternate", ["Files"] = new JsonObject { [Pap] = "files/laugh_alt.pap" } }),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var store = new AnimationJournalStore(Path.Combine(parent, "Split Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store);

        // A save of one clip as the edit service makes it: the copy is left out where every option of the clip maps it already.
        AnimationEditJournal Save(string clip, string relative, DateTime created)
        {
            var resource = new AnimationResource(clip, Path.Combine(mod, relative), "hash", "Split Mod", mod, relative);
            var reused = new List<(string GamePath, string Mod)>();
            var added = AnimationEditService.Owned(bell, ModMetadata.ReadV4ModMetadata(mod), resource, reused)
                ? ImmutableDictionary<string, byte[]>.Empty : ImmutableDictionary<string, byte[]>.Empty.Add(bell, [3, 3]);
            var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Clip", new AnimationClip(clip, "clip", 0, 0, 42, "chara/test.sklb"), null, [clip],
                [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null));
            var journal = commits.PrepareAsync(request, new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty),
                ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None, added.IsEmpty ? null : (clip, added, null, null, null),
                ownFiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { bell }).GetAwaiter().GetResult();
            foreach (var file in journal.Files)
                AnimationCommitService.WriteAdded(file, journal.Files, inPlace: true);
            journal.CreatedUtc = created;
            foreach (var (path, from) in reused)
            {
                journal.ReusedFiles.Add(path);
                journal.ReusedFrom.TryAdd(path, from);
            }
            return journal;
        }
        var now = DateTime.UtcNow;
        var first = Save(OtherPap, "files/clap.pap", now);
        var second = Save(Pap, "files/laugh.pap", now.AddSeconds(1));
        var saved = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var own = second.Files.Single(f => f.GamePath == bell);
        check(first.Files.Single(f => f.GamePath == bell).RelativePath == "instant_edit/" + bell &&
              saved["DefaultData"]!["Files"]![bell]?.GetValue<string>() == "instant_edit/" + bell &&
              saved["Groups"]![0]!["Options"]![0]!["Files"]![bell]?.GetValue<string>() == own.RelativePath && own.RelativePath != "instant_edit/" + bell,
            "the second clip writes its own copy for the option that lacked it, and plays the first clip's in the default data");
        check(second.ReusedFiles.SequenceEqual([bell]) && second.ReusedFrom.GetValueOrDefault(bell) == "Split Mod",
            "the copy the second clip still plays in the default data counts as reused from this mod");
        check(AnimationEditService.LaterEditUsesAdded(first, [first, second]),
            "undoing the first save waits for the second, which plays its copy in the default data");
    }

    /// <summary>In place: mapped where the animation is, saved again without a second copy, then undone.</summary>
    private static void InPlace(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var mod = Path.Combine(parent, "Mod");
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);
        var meta = ModMetadata.CreateV4ModMetadata("Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Pap] = "files/laugh.pap" },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Style",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Loud", ["Files"] = new JsonObject { [Pap] = "files/loud.pap" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Other", ["Files"] = new JsonObject { [OtherPap] = "files/clap.pap" } }),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var before = Unstamped(metaPath);

        var store = new AnimationJournalStore(Path.Combine(parent, "Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store);
        var clip = new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", clip, null, [Pap],
            [new AnimationResource(Pap, Path.Combine(mod, "files", "laugh.pap"), "hash", "Mod", mod, "files/laugh.pap")], DateTime.UtcNow, true);
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false,
            AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null));
        var manifest = new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty);
        var journal = commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty, CancellationToken.None,
            (Pap, Files(), null, null, Aliases())).GetAwaiter().GetResult();
        var target = journal.Files.Single(f => f.GamePath == Material);
        var aliases = journal.Files.Where(f => f.AliasOf != null).ToArray();
        check(journal.Files.Count == 258 && aliases.Length == 255 && aliases.All(f => f.AliasOf == Material && f.Target == target.Target &&
                  f.RelativePath == "instant_edit/" + Material && f.Staged == target.Staged && f.AddedFor == Pap) &&
              Directory.EnumerateFiles(store.DirectoryFor(journal.Id), "*.staged").Count() == 3,
            $"in place, the 255 aliases are journaled with the material's file and only 3 files are staged ({journal.Files.Count} entries)");
        var reloaded = store.Load().Single(j => j.Id == journal.Id);
        check(reloaded.Files.Count(f => f.AliasOf == Material) == 255, "the aliases survive the journal being read back after a restart");
        var valid = true;
        foreach (var file in reloaded.Files)
            try { commits.ValidateTarget(reloaded, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid, "recovery accepts every entry of the read-back journal, aliases included");
        reject(() => commits.ValidateTarget(reloaded, aliases[0] with { RelativePath = "instant_edit/" + Texture, Target = Path.Combine(mod, "instant_edit", Texture) }),
            "recovery refuses an alias that doesn't share its material's file");
        reject(() => AnimationCommitService.Aliased(journal.Files.Where(f => f.AliasOf == null).ToList(),
                ImmutableDictionary<string, string>.Empty.Add(Body + "material/v0000/mt_missing.mtrl", Body + "material/v0001/mt_missing.mtrl")),
            "an alias of a file the edit doesn't add is refused");

        foreach (var file in journal.Files)
            AnimationCommitService.WriteAdded(file, journal.Files, inPlace: true);
        var saved = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var defaults = saved["DefaultData"]!["Files"]!;
        var loud = saved["Groups"]![0]!["Options"]![0]!["Files"]!;
        check(MaterialKeys(defaults).Length == 256 && MaterialKeys(loud).Length == 256 &&
              MaterialKeys(defaults).All(key => defaults[key]!.GetValue<string>() == "instant_edit/" + Material) &&
              MaterialKeys(saved["Groups"]![0]!["Options"]![1]!["Files"]!).Length == 0,
            "in place, every option that maps the animation maps all 256 material versions to the one file, and no other option does");
        check(Directory.EnumerateFiles(Path.Combine(mod, "instant_edit"), "*.mtrl", SearchOption.AllDirectories).Count() == 1,
            "in place, one material file is written");

        // Activation resolves each written file and one alias of each, not all 255.
        var resolved = new List<string>();
        var validated = new List<string>();
        AnimationCommitService.VerifyActivationAsync(journal.Files, path =>
        {
            resolved.Add(path);
            var file = ModMetadata.AnimationMappedFiles(mod, path).FirstOrDefault();
            return Task.FromResult(file == null ? path : Path.GetFullPath(Path.Combine(mod, file)));
        }, file => validated.Add(file.GamePath), () => Task.CompletedTask).GetAwaiter().GetResult();
        check(resolved.Count == 4 && validated.Count == 3, $"activation resolves 4 paths and checks 3 files ({resolved.Count}, {validated.Count})");

        // A second save of the same prop finds the collection already giving its files.
        var edited = capture.Sources[0];
        var reused = new List<(string GamePath, string Mod)>();
        var packaged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in Files())
        {
            var file = ModMetadata.AnimationMappedFiles(mod, path).Single();
            var full = Path.Combine(mod, file);
            var current = new AnimationResource(path, full, AnimationPap.Hash(File.ReadAllBytes(full)), "Mod", mod, file);
            if (!AnimationEditService.Given(path, bytes, current, edited, reused))
                packaged[path] = bytes;
        }
        check(packaged.Count == 0 && reused.All(file => file.Mod == "Mod") &&
              reused.Select(file => file.GamePath).Order(StringComparer.Ordinal).SequenceEqual(Files().Keys.Order(StringComparer.Ordinal)) &&
              AnimationEditService.KeptAliases(Aliases(), Files(), packaged).IsEmpty,
            "saving in place again reuses the private files, lists them as reused and adds no alias");
        reject(() => AnimationEditService.Given(Material, [1], new AnimationResource(Material, "x", "other", "Mod", mod, "x"), edited, []),
            "a different file already at a private path is still refused");
        var mappings = new[] { (Material, "instant_edit/" + Material) }.Concat(Aliases().Keys.Select(a => (a, "instant_edit/" + Material))).ToArray();
        var mapped = File.ReadAllText(metaPath);
        ModMetadata.AddAnimationResourceMappings(mod, Pap, mappings);
        check(MaterialKeys(JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Files"]!).Length == 256,
            "mapping the same file at the same paths again is accepted and changes no mapping");
        reject(() => ModMetadata.AddAnimationResourceMapping(mod, Pap, Material, "instant_edit/other.mtrl"),
            "a private path the mod maps to another file is still refused");
        File.WriteAllText(metaPath, mapped);

        // Undo: no hash check on aliases, each file deleted once, after its aliases' mappings are gone.
        var changedAlias = aliases[0] with { AfterHash = "changed" };
        AnimationCommitService.CheckAddedUndo(changedAlias);
        reject(() => AnimationCommitService.CheckAddedUndo(target with { AfterHash = "changed" }), "undo still checks the material's own file");
        foreach (var file in journal.Files)
            AnimationCommitService.CheckAddedUndo(file);
        var deleted = journal.Files.Where(file => AnimationCommitService.UndoAdded(file, journal.Files)).Select(file => file.GamePath).ToArray();
        var undone = JsonNode.Parse(File.ReadAllText(metaPath))!;
        check(deleted.Order(StringComparer.Ordinal).SequenceEqual(Files().Keys.Order(StringComparer.Ordinal)) &&
              MaterialKeys(undone["DefaultData"]!["Files"]!).Length == 0 && MaterialKeys(undone["Groups"]![0]!["Options"]![0]!["Files"]!).Length == 0 &&
              !Directory.EnumerateFiles(mod, "*.mtrl", SearchOption.AllDirectories).Any(),
            $"undo removes all 256 mappings and deletes each of the 3 files once ({deleted.Length} deleted)");
        check(Unstamped(metaPath) == before, "undo leaves meta.json as it was before the save");
        var twice = journal.Files.Count(file => AnimationCommitService.UndoAdded(file, journal.Files));
        check(twice == 0 && Unstamped(metaPath) == before, "undoing again after a restart changes nothing");
    }

    /// <summary>meta.json without the time it was last written.</summary>
    private static string Unstamped(string metaPath)
    {
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        meta.Remove("LastWrite");
        return meta.ToJsonString();
    }

    /// <summary>A snapshot file deleted before Save: the save fails with the copy's message and never starts.</summary>
    private static void SourceGone(string parent, Action<bool, string> check)
    {
        var model = Path.Combine(parent, "phone.mdl");
        File.WriteAllBytes(model, [1, 2, 3]);
        var source = new TimelinePropSource("phones", "Phones", "chara/monster/m8044/obj/body/b0001/model/m8044b0001.mdl", 9001, 9000,
            ImmutableDictionary<string, string>.Empty.Add(Model, "file:" + model), ImmutableDictionary<string, string>.Empty);
        var doc = new TimelineDocument(30, 30, null, [new TimelineEvent("n1", "C198", TimelineLane.Prop, 0, 0, false, "", TimelineAccess.Editable,
            null, false, ImmutableDictionary<string, double>.Empty, Source: source)], 2);
        var present = TimelineWindowViews.PropAdded(doc, _ => null);
        check(present.Error == null && present.Files.ContainsKey(Model) && present.Aliases.IsEmpty, "a prop whose files are there is added");
        File.Delete(model);
        var gone = TimelineWindowViews.PropAdded(doc, _ => null);
        check(gone.Error == "The prop model from Phones is missing. Pick it again." && gone.Files.IsEmpty && gone.Aliases.IsEmpty,
            $"a snapshot file deleted before Save fails the save with the copy's message and adds nothing (got {gone.Error})");
        check(TimelineWindowViews.PropAdded(new TimelineDocument(30, 30, null, [], 1), _ => null) is { Error: null, Files.IsEmpty: true },
            "a timeline without a prop from a mod adds nothing");
    }

    /// <summary>
    /// The user's flow from a game clip: a New mod save with the bending prop puts the slot files at files/; reopened from that mod
    /// and saved in place, those are taken out for the new ones; saved once more without the prop, none and no IMC edit stay. The
    /// record read back after its folder moved finds its backups in its own folder again. Staging is the commit service's; the commit's
    /// writes for the slot files are replayed in its order, as CommitCoreAsync needs Penumbra (AnimationModService) to run at all.
    /// </summary>
    private static void SlotFilesFromNewMod(string parent, Action<bool, string> check)
    {
        var slot = GearPropSlots.All[0];
        var imc = GearPropSlots.ImcFor(slot);
        var modRoot = Path.Combine(parent, "Copy Mod");
        var store = new AnimationJournalStore(Path.Combine(parent, "Copy Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store, copyTarget: _ => Task.FromResult(("Copy Mod", modRoot)));
        var clip = new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb");
        AnimationCapture Capture(AnimationResource resource) =>
            new("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", clip, null, [Pap], [resource], DateTime.UtcNow, true);
        AnimationBakeRequest Request(AnimationCapture capture, AnimationDestination destination) => new(Guid.NewGuid(), capture, destination,
            destination == AnimationDestination.NewMod ? "Copy Mod" : "", false, AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(false, 0, null));

        // The New mod save, written as its commit writes a new mod: the files, then meta.json.
        var gameCapture = Capture(new AnimationResource(Pap, Pap, "hash"));
        var copy = commits.PrepareAsync(Request(gameCapture, AnimationDestination.NewMod),
            new AnimationDependencyManifest(gameCapture.Sources, ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [9])),
            ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [9, 9]), CancellationToken.None,
            (Pap, SlotFileSet(1), null, null, SlotAliases()), (Pap, []), imc: [imc]).GetAwaiter().GetResult();
        Directory.CreateDirectory(modRoot);
        foreach (var file in copy.Files.Where(f => f.AliasOf == null))
            if (file.AddedFor != null) AnimationCommitService.WriteAdded(file, copy.Files, inPlace: false);
            else { Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!); File.Copy(file.Staged, file.Target); }
        var metaPath = Path.Combine(modRoot, "meta.json");
        File.WriteAllText(metaPath, AnimationCommitService.NewModMetadata(copy, "[]", null).ToJsonString());
        string[] SlotMapped() => [.. JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Files"]!.AsObject()
            .Where(pair => pair.Key.StartsWith("chara/weapon/w1912/", StringComparison.Ordinal)).Select(pair => pair.Value!.GetValue<string>()).Distinct()];
        int Imcs() => JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Manipulations"]!.AsArray().Count(m => m!["Type"]!.GetValue<string>() == "Imc");
        check(SlotMapped().Length == 4 && SlotMapped().All(f => f.StartsWith("files/chara/weapon/w1912/", StringComparison.Ordinal)) && Imcs() == 1,
            "a New mod save puts the slot's files at files/ in its default data, with the IMC edit");

        // Reopened from that mod and saved in place, then saved once more without the prop.
        var modCapture = Capture(new AnimationResource(Pap, Path.Combine(modRoot, "files", Pap.Replace('/', Path.DirectorySeparatorChar)), "hash", "Copy Mod", modRoot, "files/" + Pap));
        var modManifest = new AnimationDependencyManifest(modCapture.Sources, ImmutableDictionary<string, byte[]>.Empty);
        AnimationEditJournal InPlace(ImmutableDictionary<string, byte[]> files, ImcManipulation edit)
        {
            var journal = commits.PrepareAsync(Request(modCapture, AnimationDestination.InPlace), modManifest,
                ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [9, 9, 9]), CancellationToken.None,
                files.IsEmpty ? null : (Pap, files, null, null, SlotAliases()), (Pap, []), imc: [edit], dropSlots: (Pap, [slot.Set])).GetAwaiter().GetResult();
            foreach (var file in journal.DroppedFiles)
                AnimationCommitService.ValidateDropped(journal, file, store.DirectoryFor(journal.Id));
            AnimationCommitService.DropSlotFiles(journal, file => AnimationCommitService.DroppedBackup(store.DirectoryFor(journal.Id), file), () => store.Save(journal));
            foreach (var file in journal.Files.Where(f => f.AddedFor != null))
                AnimationCommitService.WriteAdded(file, journal.Files, inPlace: true);
            var edits = journal.Manipulations!;
            ModMetadata.AddAnimationManipulations(edits.ModRoot, edits.For, edits.Added, changes => edits.Changes = [.. changes], edits.Removed);
            store.Save(journal);
            return journal;
        }
        var resaved = InPlace(SlotFileSet(2), imc);
        check(resaved.DroppedFiles.Count == 259 && resaved.DroppedFiles.All(f => f.RelativePath.StartsWith("files/", StringComparison.Ordinal)) &&
              SlotMapped().Length == 4 && SlotMapped().All(f => f.StartsWith("instant_edit/", StringComparison.Ordinal)) && Imcs() == 1 &&
              !Directory.EnumerateFiles(modRoot, "*", SearchOption.AllDirectories).Any(f => f.Replace('\\', '/').Contains("/files/chara/weapon/", StringComparison.Ordinal)),
            $"reopened from the new mod and saved in place, its files/ slot files are taken out for the new ones ({resaved.DroppedFiles.Count} taken out)");
        var removed = InPlace(ImmutableDictionary<string, byte[]>.Empty, imc with { Remove = true });
        check(SlotMapped().Length == 0 && Imcs() == 0 &&
              !Directory.EnumerateFiles(modRoot, "*", SearchOption.AllDirectories).Any(f => f.Replace('\\', '/').Contains("/chara/weapon/", StringComparison.Ordinal)),
            "saved once more without the prop, no slot file and no IMC edit stay in the mod");

        // The record's folder moved (the cache moved): read back, its backups are found in its own folder.
        var moved = store.Load().Single(j => j.Id == removed.Id);
        moved.DroppedFiles = [.. moved.DroppedFiles.Select(f => f with { Backup = Path.Combine(parent, "old cache", Path.GetFileName(f.Backup)) })];
        store.Save(moved);
        var folder = store.DirectoryFor(removed.Id);
        check(store.Load().Single(j => j.Id == removed.Id).DroppedFiles.All(f => f.Backup.Length > 0 && Path.GetDirectoryName(f.Backup) == folder && File.Exists(f.Backup)),
            "a record read back after its folder moved finds the taken-out files' backups in its own folder");
    }

    private static ImmutableDictionary<string, byte[]> SlotFileSet(byte salt) => ImmutableDictionary<string, byte[]>.Empty
        .Add(SlotSklb, [1, salt]).Add(SlotPap, [2, salt]).Add(SlotModel, [3, salt]).Add(SlotMaterial, [4, salt]);

    private static ImmutableDictionary<string, string> SlotAliases()
    {
        var aliases = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        for (var version = 0; version <= 255; ++version)
            if (version != 1)
                aliases[SlotMaterial.Replace("/v0001/", $"/v{version:D4}/")] = SlotMaterial;
        return aliases.ToImmutable();
    }

    /// <summary>
    /// A bending prop's slot files and IMC edit, in place: a save adds them beside the animation at fresh names (the weapon.pap
    /// gets no silent twin) and its undo takes them out; a save after the prop was removed takes the earlier save's files and IMC
    /// edit out of the mod, and its undo puts both back; a save that keeps the prop replaces the earlier save's files. Runs the
    /// staging and the steps the commit and undo take for them, in their order, on a temporary mod folder.
    /// </summary>
    private static void SlotFiles(string parent, Action<bool, string> check, Action<Action, string> reject)
    {
        var slot = GearPropSlots.All[0];
        var imc = GearPropSlots.ImcFor(slot);
        var mod = Path.Combine(parent, "Slot Mod");
        Directory.CreateDirectory(Path.Combine(mod, "files"));
        File.WriteAllBytes(Path.Combine(mod, "files", "laugh.pap"), [9]);
        var meta = ModMetadata.CreateV4ModMetadata("Slot Mod", "Author", "Description", "1.0", new JsonObject
        {
            ["Files"] = new JsonObject { [Pap] = "files/laugh.pap" },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        });
        meta["Groups"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Style",
            ["Options"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Loud", ["Files"] = new JsonObject { [Pap] = "files/loud.pap" } },
                new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Other", ["Files"] = new JsonObject { [OtherPap] = "files/clap.pap" } }),
        });
        var metaPath = Path.Combine(mod, "meta.json");
        File.WriteAllText(metaPath, meta.ToJsonString());
        var store = new AnimationJournalStore(Path.Combine(parent, "Slot Config"));
        var commits = new AnimationCommitService(null!, null!, null!, store);
        var clip = new AnimationClip(Pap, "laugh", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Laugh", clip, null, [Pap],
            [new AnimationResource(Pap, Path.Combine(mod, "files", "laugh.pap"), "hash", "Slot Mod", mod, "files/laugh.pap")], DateTime.UtcNow, true);
        var manifest = new AnimationDependencyManifest(capture.Sources, ImmutableDictionary<string, byte[]>.Empty);

        AnimationEditJournal Save(ImmutableDictionary<string, byte[]> files, ImcManipulation edit, bool drop)
        {
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false,
                AnimationOperation.EditTimeline, Timeline: new AnimationTimelineEdit(false, 0, null));
            return commits.PrepareAsync(request, manifest, ImmutableDictionary<string, byte[]>.Empty.Add(Pap, [9, 9]), CancellationToken.None,
                files.IsEmpty ? null : (Pap, files, null, null, SlotAliases()), (Pap, []), imc: [edit],
                dropSlots: drop ? (Pap, [slot.Set]) : null).GetAwaiter().GetResult();
        }
        // The in-place steps the commit takes for them, in its order: the earlier save's files out, the new ones mapped, the meta edits.
        void Commit(AnimationEditJournal journal)
        {
            foreach (var file in journal.DroppedFiles)
                AnimationCommitService.ValidateDropped(journal, file, store.DirectoryFor(journal.Id));
            AnimationCommitService.DropSlotFiles(journal, file => AnimationCommitService.DroppedBackup(store.DirectoryFor(journal.Id), file),
                () => store.Save(journal));
            foreach (var file in journal.Files.Where(f => f.AddedFor != null))
                AnimationCommitService.WriteAdded(file, journal.Files, inPlace: true);
            var edits = journal.Manipulations!;
            ModMetadata.AddAnimationManipulations(edits.ModRoot, edits.For, edits.Added, changes => edits.Changes = [.. changes], edits.Removed);
        }
        void Undo(AnimationEditJournal journal)
        {
            foreach (var file in journal.DroppedFiles)
                AnimationCommitService.ValidateDropped(journal, file, store.DirectoryFor(journal.Id));
            AnimationCommitService.CheckDroppedUndo(journal);
            AnimationCommitService.UndoInPlaceFiles(journal, file => file.Backup);
        }
        // Every slot mapping and IMC edit of each option, and the slot files on disk.
        string[] State()
        {
            var saved = JsonNode.Parse(File.ReadAllText(metaPath))!;
            var containers = new List<(string Name, JsonNode Node)> { ("Default", saved["DefaultData"]!) };
            containers.AddRange(saved["Groups"]![0]!["Options"]!.AsArray().Select(option => (option!["Name"]!.GetValue<string>(), option)));
            return [.. containers.SelectMany(c => (c.Node["Files"]?.AsObject() ?? new JsonObject())
                    .Where(pair => pair.Key.StartsWith("chara/weapon/w1912/", StringComparison.Ordinal))
                    .Select(pair => $"{c.Name}|{pair.Key}={pair.Value!.GetValue<string>()}")
                    .Concat((c.Node["Manipulations"]?.AsArray() ?? new JsonArray()).Where(m => m!["Type"]!.GetValue<string>() == "Imc")
                        .Select(m => $"{c.Name}|{ModMetadata.Canonical(m)}")))
                .Order(StringComparer.Ordinal)];
        }
        string[] Disk() => Directory.Exists(Path.Combine(mod, "instant_edit"))
            ? [.. Directory.EnumerateFiles(Path.Combine(mod, "instant_edit"), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(mod, f)).Order(StringComparer.Ordinal)]
            : [];
        int Count(string[] state, string option, string kind) => state.Count(line => line.StartsWith(option + "|", StringComparison.Ordinal) &&
            line.Contains(kind, StringComparison.Ordinal));

        // The first save.
        var first = Save(SlotFileSet(1), imc, false);
        var added = first.Files.Where(f => f.AddedFor != null).ToArray();
        check(added.Count(f => f.AliasOf == null) == 4 && added.Count(f => f.AliasOf != null) == 255 && added.All(f => f.AddedFor == Pap &&
                  f.RelativePath.StartsWith("instant_edit/chara/weapon/w1912/", StringComparison.Ordinal) &&
                  f.RelativePath != "instant_edit/" + f.GamePath && f.RelativePath.Contains(".ie", StringComparison.Ordinal)),
            "in place, the slot's files are added beside the animation, each at a fresh name in instant_edit");
        var slotPap = first.Files.Single(f => f.GamePath == SlotPap);
        check(!first.Files.Any(f => f.Twin) && !AnimationCommitService.TwinClip(slotPap) &&
              AnimationCommitService.TwinClip(first.Files.Single(f => f.AddedFor == null && f.GamePath == Pap)),
            "the slot's weapon.pap is no clip with sounds: it gets no silent twin");
        check(first.Manipulations is { Removed.Count: 0 } written && written.Added.SequenceEqual([imc.Json()]) && first.DroppedFiles.Count == 0,
            "the save adds the slot's IMC edit beside the attach overrides and drops nothing");
        var reloaded = store.Load().Single(j => j.Id == first.Id);
        var valid = true;
        foreach (var file in reloaded.Files)
            try { commits.ValidateTarget(reloaded, file); }
            catch (InvalidDataException) { valid = false; }
        check(valid && reloaded.Manipulations!.Added.SequenceEqual([imc.Json()]), "the journal read back keeps the IMC edit and recovery accepts every slot file");
        Commit(first);
        var state = State();
        check(Count(state, "Default", "chara/") == 259 && Count(state, "Loud", "chara/") == 259 && Count(state, "Other", "chara/") == 0 &&
              Count(state, "Default", "\"Imc\"") == 1 && Count(state, "Loud", "\"Imc\"") == 1 && Count(state, "Other", "\"Imc\"") == 0 && Disk().Length == 4,
            $"every option that maps the animation maps the slot's files and gets its IMC edit; 4 files are written ({state.Length} lines, {Disk().Length} files)");
        Undo(first);
        check(State().Length == 0 && Disk().Length == 0, "undo takes the slot's files and the IMC edit out");

        // Saved again, then the prop is removed and the clip saved once more.
        var saved = Save(SlotFileSet(1), imc, false);
        Commit(saved);
        var afterFirst = State();
        var diskFirst = Disk();
        var removal = Save(ImmutableDictionary<string, byte[]>.Empty, imc with { Remove = true }, true);
        check(removal.DroppedFiles.Count == 259 && removal.DroppedFiles.Select(f => f.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4 &&
              removal.DroppedFiles.All(f => f.AddedFor == Pap && f.BeforeHash.Length > 0 && f.Backup.Length == 0),
            $"a save without the prop lists the earlier save's 259 slot mappings, 4 files, to take out ({removal.DroppedFiles.Count})");
        check(removal.Manipulations is { Added.Count: 0 } taking && taking.Removed.SequenceEqual([imc.Json()]), "and takes the IMC edit out");
        Commit(removal);
        check(State().Length == 0 && Disk().Length == 0 && removal.DroppedFiles.All(f => f.Backup.Length > 0) &&
              store.Load().Single(j => j.Id == removal.Id).DroppedFiles.All(f => f.Backup.Length > 0),
            "removing the prop and saving leaves neither the slot files nor the IMC edit in the mod, each file backed up first");
        // By path, not index: the order follows meta.json's, which string hashing changes from run to run.
        var changed = removal.DroppedFiles.First(f => f.GamePath == SlotSklb);
        File.WriteAllBytes(changed.Target, [7]);
        reject(() => AnimationCommitService.CheckDroppedUndo(removal), "undo refuses to put a file back over one written since");
        File.Delete(changed.Target);
        var folderOf = store.DirectoryFor(removal.Id);
        check(removal.DroppedFiles.All(f => f.Backup.StartsWith(folderOf, StringComparison.OrdinalIgnoreCase)),
            "each taken-out slot file's backup is kept beside the save's journal");
        reject(() => AnimationCommitService.ValidateDropped(removal, changed with { RelativePath = "files/laugh.pap", Target = Path.Combine(mod, "files", "laugh.pap") }, folderOf),
            "recovery refuses a taken-out entry whose file isn't its slot path's kind");
        reject(() => AnimationCommitService.ValidateDropped(removal, changed with { RelativePath = "../outside.sklb", Target = Path.GetFullPath(Path.Combine(mod, "..", "outside.sklb")) }, folderOf),
            "recovery refuses a taken-out entry outside the mod");
        reject(() => AnimationCommitService.ValidateDropped(removal, changed with { Backup = Path.Combine(parent, "elsewhere.bak") }, folderOf),
            "recovery refuses a taken-out entry whose backup isn't beside its journal");
        Undo(removal);
        check(State().SequenceEqual(afterFirst) && Disk().SequenceEqual(diskFirst), "its undo puts the slot's files, their mappings and the IMC edit back");

        // Saved again with the prop: the earlier save's files are replaced.
        var replace = Save(SlotFileSet(2), imc, true);
        Commit(replace);
        var now = State();
        var fresh = replace.Files.Where(f => f.AddedFor != null).Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        check(Count(now, "Default", "chara/") == 259 && Count(now, "Loud", "chara/") == 259 &&
              now.Where(line => line.Contains("=", StringComparison.Ordinal)).All(line => fresh.Contains(line[(line.IndexOf('=') + 1)..])) &&
              Count(now, "Default", "\"Imc\"") == 1 && Disk().Length == 4 && !Disk().Intersect(diskFirst).Any(),
            "a save that keeps the prop maps its new files in place of the earlier save's, which leave the mod");
        Undo(replace);
        check(State().SequenceEqual(afterFirst) && Disk().SequenceEqual(diskFirst), "its undo brings the earlier save's files back");

        // Only files a save added are ever taken out: a mapping of the mod's own isn't.
        var own = JsonNode.Parse(File.ReadAllText(metaPath))!;
        own["Groups"]![0]!["Options"]![1]!["Files"]![SlotSklb] = "files/own.sklb";
        File.WriteAllText(metaPath, own.ToJsonString());
        var listed = AnimationCommitService.SlotFilesToDrop(mod, "Slot Mod", Pap, [slot.Set]);
        check(listed.Count == 259 && listed.All(f => f.RelativePath.StartsWith("instant_edit/", StringComparison.Ordinal)) &&
              AnimationCommitService.SlotFilesToDrop(mod, "Slot Mod", Pap, []).Count == 0,
            "a slot file of an option that doesn't map the animation is never taken out, nor any of a set not asked for");

        // A prop that bends is left to the save, which bakes its skeleton and clip.
        var model = Path.Combine(parent, "ring.mdl");
        File.WriteAllBytes(model, [1]);
        var ring = new TimelinePropSource("ring mod", "Ring Mod", "chara/accessory/a0131/model/c0101a0131_ril.mdl", 1912, 1,
            ImmutableDictionary<string, string>.Empty.Add(SlotModel, "file:" + model), ImmutableDictionary<string, string>.Empty, slot, ["j_te_l"]);
        var doc = new TimelineDocument(30, 30, null, [new TimelineEvent("n1", "C198", TimelineLane.Prop, 0, 0, false, "", TimelineAccess.Editable,
            null, false, ImmutableDictionary<string, double>.Empty, Source: ring)], 2);
        check(TimelineWindowViews.PropAdded(doc, _ => null) is { Error: null, Files.IsEmpty: true, Aliases.IsEmpty: true },
            "a prop on a game prop slot adds no private copy: the save writes its files");
    }
}
