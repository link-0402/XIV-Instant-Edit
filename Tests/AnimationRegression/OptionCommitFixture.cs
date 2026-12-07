using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// Saves into options of one mod: a New mod save with You's option, then a New option save with Partner's into it, staged,
/// written and undone on a temporary mod. Runs the commit service's staging (its Penumbra mod folder lookup faked), its
/// metadata steps and its undo checks; the Penumbra side (reloading, enabling, resolving) is checked in game.
/// </summary>
internal static class OptionCommitFixture
{
    private const string Clip = "chara/human/c0101/animation/a0001/bt_common/emote/pose_duo.pap";
    private const string RaceCopy = "chara/human/c0801/animation/a0001/bt_common/emote/pose_duo.pap";
    private const string Sound = "sound/instant_edit/duo_0011aabb.scd";
    private const string ModName = "Couple Poses";
    private const string ModChanged = "The mod changed after it was created. Undo will not disable newer work.";
    private const string OptionChanged = "The mod changed after this save. Undo will not discard newer work.";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var parent = Path.Combine(Path.GetTempPath(), "InstantEditOptionCommitRegression", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            Paths(parent, check);
            UndoPartnerFirst(Path.Combine(parent, "PartnerFirst"), check, reject);
            UndoYouFirst(Path.Combine(parent, "YouFirst"), check);
            PenumbraRewrite(Path.Combine(parent, "Rewrite"), check);
            ChangedMod(Path.Combine(parent, "Changed"), check, reject);
            LaterOption(Path.Combine(parent, "Later"), check);
            CollectionOnce(Path.Combine(parent, "Collection"), check);
            Rollback(Path.Combine(parent, "Rollback"), check);
            GroupRefused(Path.Combine(parent, "Group"), check, reject);
            OldNewMod(Path.Combine(parent, "Old"), check);
            BatchUndo(Path.Combine(parent, "Batch"), check);
            BatchInPlace(Path.Combine(parent, "InPlace"), check);
            BatchAtch(Path.Combine(parent, "Atch"), check);
            BatchPreflight(Path.Combine(parent, "Preflight"), check);
            IntoExisting(Path.Combine(parent, "Existing"), check, reject);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static string Atch(int index, float scale) => InstantEdit.Studio.Services.ModMetaWriter.AtchJson(
        new AtchManipulation(801, "tsl", index, new AtchEntry("n_buki_r", scale, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero)));

    private static readonly string Collection = Atch(3, 1f);

    // Each save's clips, readable and without sounds or effects (so no silent twin): You's, Partner's and its race copy.
    private static readonly byte[] YouClip = SilentTwinCommitFixture.Quiet(11), PartnerClip = SilentTwinCommitFixture.Quiet(33),
        CopyClip = SilentTwinCommitFixture.Quiet(66);

    private static AnimationBakeRequest Request(AnimationDestination destination, string? option, string group = AnimationOptionMeta.ActorsGroup,
        params string[] raceCopies) =>
        new(Guid.NewGuid(), new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Duo Pose",
                new AnimationClip(Clip, "pose", 0, 0, 42, "chara/test.sklb"), null, [Clip], [], DateTime.UtcNow, true),
            destination, destination == AnimationDestination.NewMod ? ModName : "", false, AnimationOperation.EditTimeline,
            Timeline: new AnimationTimelineEdit(false, 0, null) { RaceCopies = [.. raceCopies] })
        {
            Option = option == null ? null : new AnimationOptionTarget(ModName, group, option),
        };

    private static AnimationDependencyManifest Manifest() => new([new AnimationResource(Clip, @"D:\Game\pose_duo.pap", AnimationPap.Hash([9]))],
        ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [9]), "[" + Collection + "]");

    private static AnimationCommitService Commits(string home, out AnimationJournalStore store)
    {
        var root = Path.Combine(home, "Mods", ModName);
        var config = Path.Combine(home, "Config");
        store = new AnimationJournalStore(config);
        return new AnimationCommitService(null!, null!, new ModelBackupStore(config), store, copyTarget: _ => Task.FromResult((ModName, root)));
    }

    private sealed record Saved(AnimationCommitService Commits, AnimationJournalStore Store, string Root, AnimationEditJournal You,
        AnimationEditJournal Partner, byte[] AfterYou);

    /// <summary>
    /// A New mod save with You's option, then a New option save with Partner's into it: same clip, each with a sound and an attach
    /// override, Partner's also with an All races copy.
    /// </summary>
    private static Saved Save(string home, bool writePartnerMeta = true)
    {
        var commits = Commits(home, out var store);
        var root = Path.Combine(home, "Mods", ModName);
        var manifest = Manifest();

        var you = Prepare(commits, Request(AnimationDestination.NewMod, "You"), YouClip, [2]);
        Directory.CreateDirectory(root);
        AnimationJournalStore.WriteAtomic(Path.Combine(root, ".instant-edit-animation.json"), JsonSerializer.SerializeToUtf8Bytes(new { you.Id }));
        WriteFiles(you);
        AnimationJournalStore.WriteAtomic(Path.Combine(root, "meta.json"),
            JsonSerializer.SerializeToUtf8Bytes(AnimationCommitService.NewModMetadata(you, manifest.ManipulationsJson, "Test")));
        you.ModFileHashes = AnimationCommitService.ModHashes(root);
        you.State = "Completed";
        var afterYou = File.ReadAllBytes(Path.Combine(root, "meta.json"));

        var partner = SavePartner(commits, writePartnerMeta);
        return new Saved(commits, store, root, you, partner, afterYou);
    }

    private static AnimationEditJournal SavePartner(AnimationCommitService commits, bool writeMeta = true, string name = "Partner")
    {
        var partner = Prepare(commits, Request(AnimationDestination.NewOption, name, raceCopies: RaceCopy), PartnerClip, [4], RaceCopy);
        WriteFiles(partner);
        if (!writeMeta)
        {
            partner.State = "RecoveryRequired";
            return partner;
        }
        commits.WriteOptionMetadata(partner, Manifest().ManipulationsJson);
        partner.State = "Completed";
        return partner;
    }

    private static AnimationEditJournal Prepare(AnimationCommitService commits, AnimationBakeRequest request, byte[] clip, byte[] sound,
        string? raceCopy = null)
    {
        var added = new Dictionary<string, byte[]> { [Sound] = sound };
        if (raceCopy != null) added[raceCopy] = CopyClip;
        var atch = new AtchManipulation(801, "tsl", 2, new AtchEntry("n_buki_r", 1.5f, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero));
        return commits.PrepareAsync(request, Manifest(), ImmutableDictionary<string, byte[]>.Empty.Add(Clip, clip), CancellationToken.None,
            (Clip, added, null, null, null), (Clip, [atch])).GetAwaiter().GetResult();
    }

    /// <summary>The commit's file steps for a copy: every file from its staged copy.</summary>
    private static void WriteFiles(AnimationEditJournal journal)
    {
        foreach (var file in journal.Files.Where(f => f.AliasOf == null))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            AnimationJournalStore.WriteAtomic(file.Target, File.ReadAllBytes(file.Staged));
        }
    }

    /// <summary>Whether <paramref name="relative"/> is <paramref name="gamePath"/>'s file in <paramref name="folder"/>, under a fresh name.</summary>
    private static bool Fresh(string relative, string folder, string gamePath) =>
        relative.StartsWith(folder + gamePath[..(gamePath.LastIndexOf('/') + 1)], StringComparison.Ordinal) &&
        relative != folder + gamePath && Path.GetExtension(relative) == Path.GetExtension(gamePath);

    private static string? Message(Action action)
    {
        try { action(); return null; }
        catch (Exception e) { return e.Message; }
    }

    private static JsonObject Meta(string root) => JsonNode.Parse(File.ReadAllText(Path.Combine(root, "meta.json")))!.AsObject();

    private static void Paths(string parent, Action<bool, string> check)
    {
        var withOption = Request(AnimationDestination.NewOption, "Partner", raceCopies: RaceCopy);
        check(Fresh(AnimationCommitService.AddedRelative(withOption, Sound, "instant_edit/Partner/"), "instant_edit/Partner/", Sound),
            "an added file of a save into an option goes in the option's folder, under a fresh name");
        check(RaceCopies.IsCopy(AnimationCommitService.AddedRelative(withOption, RaceCopy, "instant_edit/Partner/")),
            "a race copy of a save into an option stays in the copies' folder");
        check(AnimationCommitService.AddedRelative(Request(AnimationDestination.NewMod, null), Sound) == "files/" + Sound &&
              AnimationCommitService.AddedRelative(Request(AnimationDestination.InPlace, null), Sound) == "instant_edit/" + Sound,
            "without an option an added file goes where it went before");
        var root = Path.Combine(parent, "Devices");
        Directory.CreateDirectory(root);
        check(AnimationOptionMeta.OptionFolder(root, "instant_edit/", "Con") == "instant_edit/Con_2/" &&
              AnimationOptionMeta.OptionFolder(root, "", "nul") == "nul_2/" && AnimationOptionMeta.OptionFolder(root, "", "Com1") == "Com1_2/" &&
              AnimationOptionMeta.OptionFolder(root, "", "Console") == "Console/",
            "an option named like a Windows device gets a numbered folder");
    }

    /// <summary>
    /// A save into the existing option You's New mod save made: its files in a folder of their own, mapped over You's at the same game paths,
    /// no option added; undo maps You's files again and takes the save's away, and refuses once the option changed since.
    /// </summary>
    private static void IntoExisting(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var (commits, _, root, you, partner, _) = Save(home);
        var youClip = you.Files.Single(f => f.GamePath == Clip);
        var youSound = you.Files.Single(f => f.GamePath == Sound);
        AnimationBakeRequest Into(string option) => Request(AnimationDestination.NewOption, option) with
        {
            Option = new AnimationOptionTarget(ModName, AnimationOptionMeta.ActorsGroup, option, Existing: true),
        };
        reject(() => commits.PrepareAsync(Into("Gone"), Manifest(), ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [5]), CancellationToken.None)
            .GetAwaiter().GetResult(), "an option the mod doesn't have is refused before anything is staged");

        var into = Prepare(commits, Into("you"), SilentTwinCommitFixture.Quiet(77), [6]);
        var intoClip = into.Files.Single(f => f.GamePath == Clip);
        check(!into.OptionSingle && into.OptionFolder == "instant_edit/you/" && Fresh(intoClip.RelativePath, "instant_edit/you/", Clip),
            "a save into an existing option writes its files in a folder of their own");
        WriteFiles(into);
        commits.WriteOptionMetadata(into, Manifest().ManipulationsJson);
        into.State = "Completed";
        var options = Meta(root)["Groups"]![0]!["Options"]!.AsArray();
        check(options.Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["You", "Partner"]), "no option is added");
        check(options[0]!["Files"]![Clip]!.GetValue<string>() == intoClip.RelativePath &&
              options[0]!["Files"]![Sound]!.GetValue<string>() == into.Files.Single(f => f.GamePath == Sound).RelativePath,
            "the option maps the save's files at their game paths");
        check(into.OptionReplaced is { } replaced && replaced[Clip] == youClip.RelativePath && replaced[Sound] == youSound.RelativePath &&
              into.OptionManipulations is [] && options[0]!["Manipulations"]!.AsArray().Count == 2,
            "the journal keeps what the option mapped before, and no manipulation the option already held is added again");
        check(Message(() => AnimationCommitService.CheckNewModUndo(you, [partner])) == ModChanged, "You's own undo sees the mod changed");

        var edited = Meta(root);
        edited["Groups"]![0]!["Options"]![0]!["Files"]![Clip] = "elsewhere/" + Clip;
        File.WriteAllText(Path.Combine(root, "meta.json"), edited.ToJsonString());
        check(Message(() => AnimationCommitService.CheckOptionUndo(into)) == OptionChanged, "an option changed since refuses the undo");
        edited["Groups"]![0]!["Options"]![0]!["Files"]![Clip] = intoClip.RelativePath;
        File.WriteAllText(Path.Combine(root, "meta.json"), edited.ToJsonString());

        AnimationCommitService.CheckOptionUndo(into);
        into.State = "Undoing";
        AnimationCommitService.UndoOption(into);
        options = Meta(root)["Groups"]![0]!["Options"]!.AsArray();
        check(options[0]!["Files"]![Clip]!.GetValue<string>() == youClip.RelativePath && options[0]!["Files"]![Sound]!.GetValue<string>() == youSound.RelativePath &&
              options.Count == 2, "undo maps the option's own files again");
        check(!Directory.Exists(Path.Combine(root, "instant_edit", "you")) && File.Exists(youClip.Target) && File.Exists(youSound.Target),
            "undo takes the save's files away and leaves the option's own");
        check(Message(() => AnimationCommitService.CheckNewModUndo(you, [partner])) == null, "then You's undo finds the mod as it was made");
        AnimationCommitService.CheckOptionUndo(into);
        AnimationCommitService.UndoOption(into);
        check(Meta(root)["Groups"]![0]!["Options"]![0]!["Files"]![Clip]!.GetValue<string>() == youClip.RelativePath, "undoing again after a stop changes nothing");
    }

    private static void UndoPartnerFirst(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var (commits, store, root, you, partner, afterYou) = Save(home);
        var youClip = you.Files.Single(f => f.GamePath == Clip);
        var partnerClip = partner.Files.Single(f => f.GamePath == Clip);
        var partnerCopy = partner.Files.Single(f => f.GamePath == RaceCopy);
        check(you.OptionFolder == "You/" && Fresh(youClip.RelativePath, "You/", Clip) &&
              Fresh(you.Files.Single(f => f.GamePath == Sound).RelativePath, "You/", Sound),
            "the New mod save's files go in its option's folder under fresh names");
        check(partner.ModDirectory == ModName && partner.ModRoot == root && partner.OptionFolder == "instant_edit/Partner/" &&
              Fresh(partnerClip.RelativePath, "instant_edit/Partner/", Clip) && Fresh(partner.Files.Single(f => f.GamePath == Sound).RelativePath, "instant_edit/Partner/", Sound),
            "the New option save's files go in its option's folder under instant_edit");
        check(RaceCopies.IsCopy(partnerCopy.RelativePath) && partnerCopy.RaceCopy, "its race copy goes in the copies' folder");
        check(File.ReadAllBytes(youClip.Target).SequenceEqual(YouClip) && File.ReadAllBytes(partnerClip.Target).SequenceEqual(PartnerClip),
            "both actors' clips are in the mod, each in a file of its own");

        var meta = Meta(root);
        check(meta["DefaultData"]!["Files"]!.AsObject().Count == 0 && meta["DefaultData"]!["Manipulations"]!.AsArray().Count == 0,
            "nothing goes in the mod's default data");
        var groups = meta["Groups"]!.AsArray();
        var options = groups[0]!["Options"]!.AsArray();
        check(groups.Count == 1 && groups[0]!["Name"]!.GetValue<string>() == AnimationOptionMeta.ActorsGroup && groups[0]!["Type"]!.GetValue<string>() == "Multi" &&
              options.Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["You", "Partner"]),
            "one multi-select group holds both actors' options");
        check(options[0]!["Files"]![Clip]!.GetValue<string>() == youClip.RelativePath && options[1]!["Files"]![Clip]!.GetValue<string>() == partnerClip.RelativePath &&
              options[1]!["Files"]![RaceCopy]!.GetValue<string>() == partnerCopy.RelativePath && options[0]!["Files"]![RaceCopy] == null,
            "each option maps the clip's game path to its own file, and the race copy only in Partner's");
        var written = Atch(2, 1.5f);
        check(options.All(o => o!["Manipulations"]!.AsArray().Select(m => m!.ToJsonString()).SequenceEqual([Collection, written])),
            "each option carries the collection's manipulations and its attach override");

        var reloaded = store.Load().Single(j => j.Id == partner.Id);
        check(reloaded.OptionFolder == partner.OptionFolder && !reloaded.OptionGroupCreated &&
              reloaded.OptionManipulations is { } kept && kept.SequenceEqual([Collection, written]),
            "the journal keeps the option's folder and what it wrote into the option");

        reject(() => commits.PrepareAsync(Request(AnimationDestination.NewOption, "partner"), Manifest(), ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [5]),
            CancellationToken.None).GetAwaiter().GetResult(), "an option name the group has is refused before anything is staged");
        reject(() => commits.PrepareAsync(Request(AnimationDestination.NewOption, null), Manifest(), ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [5]),
            CancellationToken.None).GetAwaiter().GetResult(), "a New option save without its option is refused");

        AnimationCommitService.CheckOptionUndo(partner);
        partner.State = "Undoing";
        AnimationCommitService.UndoOption(partner);
        meta = Meta(root);
        check(meta["Groups"]!.AsArray() is [{ } actors] && actors["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["You"]),
            "undoing Partner takes its option out and leaves You's group as it was");
        check(!Directory.Exists(Path.Combine(root, "instant_edit")) && File.Exists(youClip.Target), "undoing Partner takes its folders away and leaves You's files");
        check(Message(() => AnimationCommitService.CheckNewModUndo(you)) == null, "then You's undo finds the mod as it was made");
        AnimationCommitService.CheckOptionUndo(partner);
        AnimationCommitService.UndoOption(partner);
        check(Meta(root)["Groups"]![0]!["Options"]!.AsArray().Count == 1 && File.Exists(youClip.Target), "undoing Partner again after a stop changes nothing");

        var again = SavePartner(commits);
        var againClip = again.Files.Single(f => f.GamePath == Clip);
        check(again.OptionFolder == partner.OptionFolder && againClip.RelativePath != partnerClip.RelativePath &&
              again.Files.Single(f => f.GamePath == Sound).RelativePath != partner.Files.Single(f => f.GamePath == Sound).RelativePath,
            "saving Partner again under the same name after the undo writes to new file paths");
    }

    private static void UndoYouFirst(string home, Action<bool, string> check)
    {
        var saved = Save(home);
        check(Message(() => AnimationCommitService.CheckNewModUndo(saved.You)) == ModChanged,
            "You's undo while Partner's option is in the mod is refused");
        foreach (var file in saved.Partner.Files.Where(f => f.AliasOf == null)) File.Delete(file.Target);
        check(Message(() => AnimationCommitService.CheckNewModUndo(saved.You)) == ModChanged,
            "and still refused while only its option is left in meta.json");
    }

    /// <summary>Penumbra saving the mod again: paths lower case with backslashes, numbers as 0.0, indented, a .bak beside it.</summary>
    private static void PenumbraRewrite(string home, Action<bool, string> check)
    {
        var (_, _, root, you, partner, _) = Save(home);
        var metaPath = Path.Combine(root, "meta.json");
        File.Copy(metaPath, metaPath + ".bak");
        var meta = Meta(root);
        foreach (var option in meta["Groups"]![0]!["Options"]!.AsArray())
        {
            var files = option!["Files"]!.AsObject();
            foreach (var key in files.Select(p => p.Key).ToArray())
                files[key] = files[key]!.GetValue<string>().Replace('/', '\\').ToLowerInvariant();
        }
        meta["LastWrite"] = DateTime.UtcNow.AddMinutes(5).ToString("O");
        var penumbra = meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace(": 0,", ": 0.0,");
        File.WriteAllText(metaPath, penumbra);
        check(penumbra.Contains(": 0.0,", StringComparison.Ordinal), "the rewrite writes numbers as Penumbra does");
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == null, "Partner's undo still knows its option after Penumbra saved the mod");
        AnimationCommitService.UndoOption(partner);
        check(Meta(root)["Groups"]![0]!["Options"]!.AsArray().Count == 1, "and takes it out");
        check(Message(() => AnimationCommitService.CheckNewModUndo(you)) == null, "then You's undo passes though meta.json and its .bak changed");
    }

    private static void ChangedMod(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var (_, _, root, _, partner, _) = Save(home);
        var metaPath = Path.Combine(root, "meta.json");
        var meta = Meta(root);
        meta["Description"] = "Edited in Penumbra.";
        File.WriteAllText(metaPath, meta.ToJsonString());
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == null, "an edit elsewhere in meta.json doesn't stop Partner's undo");

        meta["Groups"]![0]!["Options"]![1]!["Files"]!["chara/extra.pap"] = "instant_edit/Partner/extra.pap";
        File.WriteAllText(metaPath, meta.ToJsonString());
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == OptionChanged, "Partner's undo is refused once its option maps something else");

        meta["Groups"]![0]!["Options"]!.AsArray().RemoveAt(1);
        File.WriteAllText(metaPath, meta.ToJsonString());
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == OptionChanged, "Partner's undo is refused once its option was taken out");
        check(partner.Files.All(f => File.Exists(f.Target)), "the refused undos delete nothing");

        var other = Save(Path.Combine(home, "File"));
        File.WriteAllBytes(other.Partner.Files.Single(f => f.GamePath == Sound).Target, [8]);
        reject(() => AnimationCommitService.CheckOptionUndo(other.Partner), "Partner's undo is refused once one of its files changed");
    }

    /// <summary>
    /// Partner's option, then Second partner's after it in the same group: Partner's can't go first (Penumbra keeps each option's setting by
    /// its position, so Second partner's would move to Partner's); undone newest first, both go.
    /// </summary>
    private static void LaterOption(string home, Action<bool, string> check)
    {
        const string later = "A later save added an option after this one. Undo that one first.";
        var (commits, _, root, you, partner, _) = Save(home);
        var second = SavePartner(commits, name: "Second partner");
        var metaPath = Path.Combine(root, "meta.json");
        var before = File.ReadAllBytes(metaPath);
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == later, "Partner's undo is refused while Second partner's option comes after its own");
        check(Message(() => AnimationCommitService.UndoOption(partner)) == later, "and the undo step itself refuses it too");
        check(File.ReadAllBytes(metaPath).SequenceEqual(before) && partner.Files.Concat(second.Files).All(f => File.Exists(f.Target)),
            "the refused undo changes nothing on disk");

        // The undo step checks again under the gate: an option changed since the check keeps its files.
        var meta = Meta(root);
        meta["Groups"]![0]!["Options"]![2]!["Files"]!["chara/extra.pap"] = "instant_edit/Second partner/extra.pap";
        File.WriteAllText(metaPath, meta.ToJsonString());
        check(Message(() => AnimationCommitService.UndoOption(second)) == OptionChanged && second.Files.All(f => File.Exists(f.Target)),
            "an option changed after the undo's check keeps its files");
        File.WriteAllBytes(metaPath, before);

        AnimationCommitService.CheckOptionUndo(second);
        AnimationCommitService.UndoOption(second);
        AnimationCommitService.CheckOptionUndo(partner);
        AnimationCommitService.UndoOption(partner);
        check(Meta(root)["Groups"]![0]!["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["You"]) &&
              Message(() => AnimationCommitService.CheckNewModUndo(you)) == null,
            "undone newest first, Second partner's and then Partner's option go, and You's undo passes");
    }

    /// <summary>
    /// Partner's undo while the Mod Browser adds an option after it: the collection's settings went back before the option's step refused,
    /// and the journal says so, so the retry (after a restart, the option taken out again) takes the option out without setting them again.
    /// </summary>
    private static void CollectionOnce(string home, Action<bool, string> check)
    {
        const string later = "A later save added an option after this one. Undo that one first.";
        var (commits, store, root, _, partner, _) = Save(home);
        partner.Collection = new CollectionBefore(Guid.NewGuid(), false, 3, ["You"], false);
        partner.CollectionSet = new CollectionChange(true, null, ["Partner"]);
        var metaPath = Path.Combine(root, "meta.json");
        var before = File.ReadAllBytes(metaPath);
        var restored = new List<IReadOnlyCollection<string>>();
        Task Restore(IReadOnlyCollection<string> inGroup)
        {
            restored.Add(inGroup);
            if (restored.Count == 1)
            {
                var (meta, _) = AnimationOptionMeta.AddOption(Meta(root), new AnimationOptionTarget(ModName, AnimationOptionMeta.ActorsGroup, "Browser"),
                    new JsonObject(), new JsonArray());
                File.WriteAllText(metaPath, meta.ToJsonString());
            }
            return Task.CompletedTask;
        }
        AnimationCommitService.CheckOptionUndo(partner);
        partner.State = "Undoing";
        store.Save(partner);
        var refused = Message(() => commits.UndoOptionStepsAsync(partner, Restore, () => Task.CompletedTask).GetAwaiter().GetResult());
        check(refused == later && restored is [{ } names] && names.SequenceEqual(["You", "Partner"]) && partner.Files.All(f => File.Exists(f.Target)),
            "the collection goes back with the group's options, then the option's step refuses once another option came after it");
        var reloaded = store.Load().Single(j => j.Id == partner.Id);
        check(reloaded is { State: "Undoing", CollectionSet: null, Collection: not null }, "the journal records the collection as put back");

        File.WriteAllBytes(metaPath, before);
        AnimationCommitService.CheckOptionUndo(reloaded);
        commits.UndoOptionStepsAsync(reloaded, Restore, () => Task.CompletedTask).GetAwaiter().GetResult();
        check(restored.Count == 1 && Meta(root)["Groups"]![0]!["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["You"]),
            "the retry takes the option out without setting the collection again");
    }

    /// <summary>
    /// Save every actor's three saves: You's new mod, then Partner's and Second partner's options in it. The batch's check, newest first, passes on
    /// all three while the later options are still there, and refuses before anything changes once any of them changed or a save
    /// outside the batch came after it.
    /// </summary>
    private static void BatchUndo(string home, Action<bool, string> check)
    {
        const string later = "A later save added an option after this one. Undo that one first.";
        var (commits, _, root, you, partner, _) = Save(home);
        var second = SavePartner(commits, name: "Second partner");
        AnimationEditJournal[] batch = [second, partner, you];
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == null,
            "the batch's check passes on every save while the later options are still in the mod");
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == later && Message(() => AnimationCommitService.CheckNewModUndo(you)) == ModChanged,
            "each save's own check alone would refuse the older ones");

        var metaPath = Path.Combine(root, "meta.json");
        var before = File.ReadAllBytes(metaPath);
        var youClip = you.Files.Single(f => f.GamePath == Clip).Target;
        File.WriteAllBytes(youClip, [7]);
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == ModChanged, "a changed file of the oldest save refuses the batch's undo");
        File.WriteAllBytes(youClip, YouClip);
        var partnerSound = partner.Files.Single(f => f.GamePath == Sound).Target;
        File.WriteAllBytes(partnerSound, [8]);
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == OptionChanged, "so does a changed file of an option in the middle");
        File.WriteAllBytes(partnerSound, [4]);
        check(File.ReadAllBytes(metaPath).SequenceEqual(before) && batch.SelectMany(j => j.Files).All(f => File.Exists(f.Target)),
            "the refused checks change nothing on disk");

        var third = SavePartner(commits, name: "Third partner");
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == later, "an option saved after the batch, outside it, refuses its undo");
        AnimationCommitService.CheckOptionUndo(third);
        AnimationCommitService.UndoOption(third);

        check(Message(() => AnimationCommitService.CheckBatchUndo([partner, you], Backup)) == later,
            "a batch's check without its newest save refuses, as that option comes after the others");
        AnimationCommitService.CheckBatchUndo(batch, Backup);
        foreach (var option in batch.Take(2))
        {
            AnimationCommitService.CheckOptionUndo(option);
            AnimationCommitService.UndoOption(option);
        }
        check(Message(() => AnimationCommitService.CheckNewModUndo(you)) == null, "undone newest first, the new mod's own check passes at its turn");
    }

    /// <summary>A file's backup, as these journals keep it: the path itself.</summary>
    private static string Backup(AnimationFileChange file) => file.Backup;

    /// <summary>An In place save of the batch, its file written by hand: the edit's file and the backup of the one before.</summary>
    private static AnimationEditJournal InPlace(string root, string relative, byte[] before, byte[] after, DateTime created, string? renamedFrom = null)
    {
        var backup = Path.Combine(root, "..", "Backups", Guid.NewGuid().ToString("N") + ".pap");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllBytes(backup, before);
        var file = new AnimationFileChange(Clip, Path.Combine(root, relative), "duo_pose", root, relative, AnimationPap.Hash(before), AnimationPap.Hash(after),
            backup, "", renamedFrom);
        return new AnimationEditJournal
        {
            Id = Guid.NewGuid(), State = "Completed", CreatedUtc = created, Files = { file },
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline),
        };
    }

    /// <summary>
    /// A batch with In place saves beside option saves: two actors' saves of one file in place, renamed each time (You's output renamed
    /// again by Partner's) or written over (Duo's file twice), and Partner's and Second partner's options of the new mod. The check, run as the batch's undo
    /// runs it, passes before any is undone; without the newer save of a file, or with that file changed, it refuses.
    /// </summary>
    private static void BatchInPlace(string home, Action<bool, string> check)
    {
        var (commits, _, _, you, partner, _) = Save(home);
        var second = SavePartner(commits, name: "Second partner");
        var root = Path.Combine(home, "Mods", "Duo Pose");
        Directory.CreateDirectory(root);
        var now = DateTime.UtcNow;
        // Renamed: You's save made b.pap from a.pap, Partner's c.pap from b.pap; only c.pap is left.
        var youInPlace = InPlace(root, "b.pap", [1], [2], now.AddMinutes(1), "a.pap");
        var partnerInPlace = InPlace(root, "c.pap", [2], [3], now.AddMinutes(2), "b.pap");
        File.WriteAllBytes(Path.Combine(root, "c.pap"), [3]);
        // Written over: Duo's file twice, the newer save's bytes on disk.
        var duoFirst = InPlace(root, "duo.pap", [4], [5], now.AddMinutes(3));
        var duoSecond = InPlace(root, "duo.pap", [5], [6], now.AddMinutes(4));
        File.WriteAllBytes(Path.Combine(root, "duo.pap"), [6]);
        AnimationEditJournal[] batch = [duoSecond, duoFirst, second, partnerInPlace, partner, youInPlace, you];

        var undone = new List<AnimationEditJournal>();
        Task Undo(AnimationEditJournal journal) { undone.Add(journal); return Task.CompletedTask; }
        string? Turns(IReadOnlyList<AnimationEditJournal> saves)
        {
            undone.Clear();
            try
            {
                AnimationEditService.UndoInTurnAsync(saves, all => { AnimationCommitService.CheckBatchUndo(all, Backup); return Task.CompletedTask; }, Undo)
                    .GetAwaiter().GetResult();
                return null;
            }
            catch (IOException e) { return e.Message; }
        }
        check(Turns(batch) == null && undone.SequenceEqual(batch),
            "the batch's check passes on In place and option saves together, then each is undone newest first");
        check(Turns([duoFirst, second, partnerInPlace, partner, youInPlace, you]) is { } overwritten && overwritten.Contains("was changed after this save") && undone.Count == 0,
            "without the newer save that wrote a file again, the older one's check refuses before anything is undone");
        check(Turns([duoSecond, duoFirst, second, partner, youInPlace, you]) is { } gone && gone.Contains("is missing") && undone.Count == 0,
            "so does a renamed output that only a newer save's undo brings back");
        // A newer save renamed You's output again: You's own checks of its backup and its old path still run before anything is undone.
        var youBackup = youInPlace.Files[0].Backup;
        File.WriteAllBytes(youBackup, [9]);
        check(Turns(batch) != null && undone.Count == 0, "a changed backup of an output renamed again refuses the batch's undo before anything is undone");
        File.Delete(youBackup);
        check(Turns(batch) != null && undone.Count == 0, "so does a missing one");
        File.WriteAllBytes(youBackup, [1]);
        var oldPath = Path.Combine(root, "a.pap");
        File.WriteAllBytes(oldPath, [8]);
        check(Turns(batch) != null && undone.Count == 0, "and a file at its old path changed since");
        File.Delete(oldPath);
        check(Turns(batch) == null, "with the backup back, the batch's check passes again");
        File.WriteAllBytes(Path.Combine(root, "duo.pap"), [7]);
        check(Turns(batch) is { } changed && changed.Contains("changed after this save") && undone.Count == 0, "a file changed after the batch refuses it");
    }

    /// <summary>
    /// Two In place saves of the batch on one mod's attach overrides, the newer writing again one the older wrote: the older's check expects it
    /// back as the newer's undo leaves it, and still checks the one only the older wrote.
    /// </summary>
    private static void BatchAtch(string home, Action<bool, string> check)
    {
        const string changed = "A meta manipulation written by this edit has changed, so Undo left it unchanged.";
        var root = Path.Combine(home, "Mods", "Duo Pose");
        Directory.CreateDirectory(root);
        void WriteMeta(params string[] manipulations) => File.WriteAllText(Path.Combine(root, "meta.json"), ModMetadata.CreateV4ModMetadata("Duo Pose", "Test", "", "1.0",
            new JsonObject
            {
                ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray([.. manipulations.Select(m => JsonNode.Parse(m))]),
            }).ToJsonString());
        var now = DateTime.UtcNow;
        AnimationEditJournal Saved(int minutes, params AnimationManipulationChange[] changes) => new()
        {
            Id = Guid.NewGuid(), State = "Completed", CreatedUtc = now.AddMinutes(minutes),
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline),
            Manipulations = new AnimationManipulationEdit { ModDirectory = "duo_pose", ModRoot = root, Changes = [.. changes] },
        };
        var shared = Atch(2, 1.5f);
        var older = Saved(0, new AnimationManipulationChange("DefaultData", shared, null), new AnimationManipulationChange("DefaultData", Atch(4, 1f), null));
        var newer = Saved(1, new AnimationManipulationChange("DefaultData", Atch(2, 2f), shared));
        AnimationEditJournal[] batch = [newer, older];
        WriteMeta(Atch(2, 2f), Atch(4, 1f));
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == null &&
              Message(() => ModMetadata.CheckAnimationManipulations(root, older.Manipulations!.Changes)) == changed,
            "an override a newer save of the batch wrote again is expected back as its undo leaves it, which the older's check alone would refuse");
        WriteMeta(Atch(2, 2f), Atch(4, 3f));
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == changed,
            "an override only the older save wrote, changed since, refuses the batch's undo");
        WriteMeta(Atch(2, 3f), Atch(4, 1f));
        check(Message(() => AnimationCommitService.CheckBatchUndo(batch, Backup)) == changed,
            "so does the shared one changed after the newer save");
    }

    /// <summary>
    /// The batch undo's preflight on a New mod save, the one kind it checks without Penumbra (New option, In place and library saves check
    /// their mod folders through it): it passes on the mod the save made, and refuses once the mod's ownership marker names another save or is gone.
    /// </summary>
    private static void BatchPreflight(string home, Action<bool, string> check)
    {
        var (commits, _, root, you, partner, _) = Save(home);
        AnimationCommitService.CheckOptionUndo(partner);
        AnimationCommitService.UndoOption(partner);
        string? Preflight() => Message(() => commits.PreflightBatchUndoAsync([you], _ => false).GetAwaiter().GetResult());
        check(Preflight() == null, "a New mod save's preflight passes on the mod it made");
        var marker = Path.Combine(root, ".instant-edit-animation.json");
        File.WriteAllBytes(marker, JsonSerializer.SerializeToUtf8Bytes(new { Id = Guid.NewGuid() }));
        check(Preflight() == "The mod belongs to a different animation save.", "a marker naming another save refuses the batch's undo");
        File.Delete(marker);
        check(Preflight() == "The created mod's ownership marker is missing.", "so does a missing marker");
    }

    /// <summary>A commit stopped after Partner's files and before its meta.json: the rollback takes the files and leaves meta.json alone.</summary>
    private static void Rollback(string home, Action<bool, string> check)
    {
        var (_, _, root, you, partner, afterYou) = Save(home, writePartnerMeta: false);
        check(partner.OptionManipulations == null, "nothing of the option is journaled before the save writes it");
        check(Message(() => AnimationCommitService.CheckOptionUndo(partner)) == null, "a rollback before the option was written goes ahead");
        AnimationCommitService.UndoOption(partner);
        check(File.ReadAllBytes(Path.Combine(root, "meta.json")).SequenceEqual(afterYou) && !Directory.Exists(Path.Combine(root, "instant_edit")),
            "the rollback takes Partner's files and leaves meta.json as it was");
        check(Message(() => AnimationCommitService.CheckNewModUndo(you)) == null, "and You's undo still passes");
    }

    /// <summary>A mod whose Instant Edit group is neither single- nor multi-select can't take an option: refused at prepare.</summary>
    private static void GroupRefused(string home, Action<bool, string> check, Action<Action, string> reject)
    {
        var commits = Commits(home, out _);
        var root = Path.Combine(home, "Mods", ModName);
        Directory.CreateDirectory(root);
        var meta = ModMetadata.CreateV4ModMetadata(ModName, "Test", "", "1.0",
            new JsonObject { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() });
        meta["Groups"]!.AsArray().Add(new JsonObject { ["Type"] = "Combining", ["Name"] = AnimationOptionMeta.EditGroup, ["Options"] = new JsonArray() });
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        reject(() => commits.PrepareAsync(Request(AnimationDestination.NewOption, "Partner", AnimationOptionMeta.EditGroup), Manifest(),
            ImmutableDictionary<string, byte[]>.Empty.Add(Clip, [5]), CancellationToken.None).GetAwaiter().GetResult(),
            "a group that can't take the option is refused before anything is staged");

        // The clip's own single-select group takes a new option, picked on its own there.
        meta["Groups"]![0]!["Type"] = "Single";
        meta["Groups"]![0]!["Name"] = "Variants";
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        var variant = Prepare(commits, Request(AnimationDestination.NewOption, "150%", "Variants"), SilentTwinCommitFixture.Quiet(55), [4]);
        var multi = Prepare(commits, Request(AnimationDestination.NewOption, "200%", AnimationOptionMeta.EditGroup), SilentTwinCommitFixture.Quiet(56), [4]);
        check(variant.OptionSingle && !multi.OptionSingle, "a new option in a single-select group is picked alone; one in a new Instant Edit group is not");
    }

    /// <summary>A New mod save without an option (journals from before options) keeps the files folder and the default data.</summary>
    private static void OldNewMod(string home, Action<bool, string> check)
    {
        var commits = Commits(home, out _);
        var root = Path.Combine(home, "Mods", ModName);
        var journal = commits.PrepareAsync(Request(AnimationDestination.NewMod, null), Manifest(), ImmutableDictionary<string, byte[]>.Empty.Add(Clip, YouClip),
            CancellationToken.None).GetAwaiter().GetResult();
        check(journal.OptionFolder == null && journal.Files.Single().RelativePath == "files/" + Clip, "an old New mod save writes to the files folder");
        var meta = AnimationCommitService.NewModMetadata(journal, Manifest().ManipulationsJson, "Test");
        check(meta["DefaultData"]!["Files"]![Clip]!.GetValue<string>() == "files/" + Clip && meta["Groups"]!.AsArray().Count == 0,
            "and maps it in the default data, with no groups");
        Directory.CreateDirectory(root);
        WriteFiles(journal);
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        journal.ModFileHashes = AnimationCommitService.ModHashes(root);
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == null, "its undo finds the mod as it was made");
        meta["DefaultData"]!["Files"]!["chara/extra.pap"] = "files/" + Clip;
        File.WriteAllText(Path.Combine(root, "meta.json"), meta.ToJsonString());
        check(Message(() => AnimationCommitService.CheckNewModUndo(journal)) == ModChanged, "and refuses once it maps another default file");
    }
}
