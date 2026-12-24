using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// Save every actor writes each actor's clip into an option of one mod: a new mod's "Actors" group, or an
/// "Instant Edit" group added to the mod the clip came from. Both are multi-select groups Penumbra 1.7 reads.
/// </summary>
internal static class AnimationOptionMetaFixture
{
    private const string Pose = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        NewMod(check);
        AddToMod(check, reject);
        Names(check);
        Folders(check);
        Removing(check);
        Existing(check, reject);
        Outranked(check);
        SourceGroups(check);
    }

    /// <summary>
    /// Which existing options another option of the mod plays over once a save turned them on: a picked option of a higher group (a later
    /// one on a tie), or of its own multi-select group a higher one (an earlier one on a tie) that stays picked where the mod plays; never
    /// its own single-select group's pick, which switches, nor Instant Edit's switches or a twin option.
    /// </summary>
    private static void Outranked(Action<bool, string> check)
    {
        const string Sit = "chara/human/c0801/animation/a0001/bt_common/emote/sit_loop.pap";
        var meta = ModWithGroups(("Style", "Single", 1, ["Default", "Alt sway"]), ("Over", "Multi", 1, ["Over"]), ("Under", "Multi", 0, ["Under"]),
            ("Extras", "Multi", 5, ["Tie", "Mine", "Low", "High", "Late"]), ("Sounds and effects", "Single", 9, ["On", "Off"]));
        meta["Groups"]![4]!["Description"] = SilentTwinMeta.SwitchDescription;
        meta["Groups"]![1]!["DefaultSettings"] = 1;
        JsonObject Option(int group, int option) => meta["Groups"]![group]!["Options"]![option]!.AsObject();
        Option(0, 0)["Files"]![Pose] = "style/default.pap";
        Option(1, 0)["FileSwaps"] = new JsonObject { [Pose.ToUpperInvariant()] = "chara/other.pap" };
        Option(2, 0)["Files"]![Pose] = "under.pap";
        Option(4, 1)["Files"]![Pose] = "instant_edit/no_sounds/pose.pap";
        int[] priorities = [1, 1, 0, 2, 1];
        for (var i = 0; i < priorities.Length; i++)
        {
            Option(3, i)["Priority"] = priorities[i];
            Option(3, i)["Files"]![Pose] = $"extras/{i}.pap";
        }
        var paths = new HashSet<string>(StringComparer.Ordinal) { Pose };
        var alt = new AnimationOptionMeta.ExistingOption("Style", "Alt sway", true);
        var mine = new AnimationOptionMeta.ExistingOption("Extras", "Mine", false);
        Dictionary<string, IReadOnlyList<string>> Picks(params (string Group, string[] Options)[] picks) =>
            picks.ToDictionary(pick => pick.Group, pick => (IReadOnlyList<string>)pick.Options);
        bool Beaten(AnimationOptionMeta.ExistingOption option, Dictionary<string, IReadOnlyList<string>>? picks, bool played = true, IReadOnlySet<string>? at = null) =>
            AnimationOptionMeta.Outranked(meta, option, picks, played, at ?? paths);

        check(!Beaten(alt, Picks(("Style", ["Default"]), ("Over", []), ("Under", ["Under"]), ("Sounds and effects", ["Off"]))),
            "its own single-select group's pick switches, a lower group loses, and the Sounds and effects switch doesn't count");
        check(Beaten(alt, Picks(("Style", ["Default"]), ("Over", ["over"]))), "a group of the same priority later in the mod plays over it, a swap too");
        check(!Beaten(alt, Picks(("Over", ["Over"])), at: new HashSet<string>(StringComparer.Ordinal) { Sit }), "only the save's game paths count");
        check(Beaten(alt, null), "without settings each group's default is picked");
        check(Beaten(alt, Picks(("Over", []), ("Extras", ["Low"]))) &&
              Beaten(new AnimationOptionMeta.ExistingOption("Under", "Under", false), Picks(("Style", ["Default"]), ("Over", []))),
            "a picked option of a higher group plays over it");
        check(Beaten(mine, Picks(("Extras", ["High"]))) && Beaten(mine, Picks(("Extras", ["Tie"]))),
            "in its own multi-select group a higher option, or an earlier one of the same priority, that stays picked plays over it");
        check(!Beaten(mine, Picks(("Extras", ["Low", "Late", "Mine"]))), "a lower option or a later one of the same priority doesn't");
        check(!Beaten(mine, Picks(("Extras", ["High"])), played: false), "where the mod doesn't play, the save picks only its option in the group");
        meta["Groups"]![3]!["Options"]!.AsArray().Add(new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "High (no sounds)", ["Description"] = "Same as High, with sounds and effects off.",
            ["Priority"] = 3, ["Files"] = new JsonObject { [Pose] = "instant_edit/no_sounds/high.pap" },
        });
        check(!Beaten(mine, Picks(("Extras", ["High (no sounds)"]))), "a twin option doesn't count");

        var full = ModWithGroups(("Style", "Single", 0, ["Alt sway"]), ("Full", "Multi", 1, [.. Enumerable.Range(1, 32).Select(i => $"Option {i}")]));
        full["Groups"]![1]!["DefaultSettings"] = 1u << 31;
        full["Groups"]![1]!["Options"]![31]!["Files"]![Pose] = "full/last.pap";
        check(AnimationOptionMeta.Outranked(JsonNode.Parse(full.ToJsonString())!.AsObject(), alt, null, true, paths),
            "the 32nd option of a full group counts when it is on by default");
    }

    /// <summary>
    /// A save into an option the mod has: which options are offered, then its files mapped over what the option mapped at those game paths,
    /// its other files kept, only new manipulations added, and the undo putting the option back as it was.
    /// </summary>
    private static void Existing(Action<bool, string> check, Action<Action, string> reject)
    {
        const string Sit = "chara/human/c0801/animation/a0001/bt_common/emote/sit_loop.pap";
        const string Other = "chara/common/texture/other.tex";
        var meta = ModWithGroups(("Style", "Single", 0, ["Default", "Alt sway"]), ("Extras", "Multi", 1, ["Props"]), ("Blend", "Combining", 2, ["A"]),
            ("Sounds and effects", "Single", 3, ["On", "Off"]), ("Expressions and lip sync", "Single", 4, ["On", "Off"]));
        meta["Groups"]![3]!["Description"] = SilentTwinMeta.SwitchDescription;
        meta["Groups"]![4]!["Description"] = ModFacePackMeta.Description;
        var style = meta["Groups"]![0]!["Options"]!.AsArray();
        style.Add(new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Alt sway (no sounds)", ["Description"] = "Same as Alt sway, with sounds and effects off.",
            ["Files"] = new JsonObject(),
        });
        var kept = JsonNode.Parse("""{"Type":"Rsp","Manipulation":{"Entry":1.0,"SubRace":"Midlander","Attribute":"MaleMinSize"}}""")!;
        style[1]!["Files"] = new JsonObject { [Pose] = "style/alt/pose04_loop.pap", [Other] = "style/alt/other.tex" };
        style[1]!["Manipulations"] = new JsonArray(kept.DeepClone());

        var offered = AnimationOptionMeta.ExistingOptions(meta);
        check(offered.Select(o => $"{o.Group}/{o.Option}/{o.Single}").SequenceEqual(["Style/Default/True", "Style/Alt sway/True", "Extras/Props/False"]),
            "the options of single- and multi-select groups are offered, not a combining group's, Instant Edit's switches or a twin option");
        check(AnimationOptionMeta.ExistingOptions(null).Count == 0, "a mod without a meta.json offers none");

        var target = new AnimationOptionTarget("Couple Poses", "style", " alt sway ", Existing: true);
        check(AnimationOptionMeta.FindExisting(meta, target) is { Group: "Style", Option: "Alt sway", Single: true },
            "an existing option is found ignoring case and spaces");
        var before = meta.ToJsonString();
        var files = new JsonObject { [Pose.ToUpperInvariant()] = "instant_edit/Alt sway/" + Pose, [Sit] = "instant_edit/Alt sway/" + Sit };
        var added = JsonNode.Parse("""{"Type":"Rsp","Manipulation":{"Entry":2.0,"SubRace":"Midlander","Attribute":"MaleMaxSize"}}""")!;
        var (merged, replaced, written) = AnimationOptionMeta.MergeIntoOption(meta, target, files, new JsonArray(kept.DeepClone(), added.DeepClone()));
        var option = merged["Groups"]![0]!["Options"]![1]!.AsObject();
        var mapped = option["Files"]!.AsObject();
        check(meta.ToJsonString() == before, "the meta given stays as it was");
        check(mapped.Count == 3 && mapped.Single(p => ModPaths.SameGamePath(p.Key, Pose)).Value!.GetValue<string>() == "instant_edit/Alt sway/" + Pose &&
              mapped[Sit]!.GetValue<string>() == "instant_edit/Alt sway/" + Sit && mapped[Other]!.GetValue<string>() == "style/alt/other.tex",
            "the save's files map over the option's at their game paths, and its other files stay");
        check(replaced.Count == 2 && replaced[Pose.ToUpperInvariant()] == "style/alt/pose04_loop.pap" && replaced[Sit] == null,
            "what each game path mapped before is kept for undo, nothing where it mapped nothing");
        check(option["Manipulations"]!.AsArray().Count == 2 && written.Count == 1 &&
              ModMetadata.Canonical(JsonNode.Parse(written[0])) == ModMetadata.Canonical(added),
            "only manipulations the option didn't hold are added and kept for undo");
        check(merged["Groups"]![0]!["Options"]!.AsArray().Count == 3 && merged["Groups"]!.AsArray().Count == 5, "no option or group is added");
        check(AnimationOptionMeta.HoldsMerged(merged, target, files) && !AnimationOptionMeta.HoldsNoneMerged(merged, target, files) &&
              AnimationOptionMeta.HoldsNoneMerged(meta, target, files) && !AnimationOptionMeta.HoldsMerged(meta, target, files),
            "the option holds the save's files after it, none before");
        var rewritten = (JsonObject)merged.DeepClone();
        var rewrittenOption = rewritten["Groups"]![0]!["Options"]![1]!.AsObject();
        rewrittenOption["Manipulations"] = new JsonArray(kept.DeepClone());
        rewrittenOption["Files"]![Sit] = ("instant_edit\\Alt sway\\" + Sit).Replace('/', '\\');
        check(AnimationOptionMeta.HoldsMerged(rewritten, target, files) && AnimationOptionMeta.Unmerge(rewritten, target, replaced, written) &&
              rewrittenOption["Manipulations"]!.AsArray().Count == 1 && rewrittenOption["Files"]![Sit] == null,
            "Penumbra's rewrite (backslashes, a manipulation dropped) still counts as the save's, and undo takes back what is left of it");

        var undone = (JsonObject)merged.DeepClone();
        check(AnimationOptionMeta.Unmerge(undone, target, replaced, written), "the undo finds the option");
        var back = undone["Groups"]![0]!["Options"]![1]!.AsObject();
        check(back["Files"]!.AsObject().Count == 2 && back["Files"]![Pose.ToUpperInvariant()]!.GetValue<string>() == "style/alt/pose04_loop.pap" &&
              back["Files"]![Sit] == null && back["Files"]![Other]!.GetValue<string>() == "style/alt/other.tex" &&
              back["Manipulations"]!.AsArray().Select(ModMetadata.Canonical).SequenceEqual([ModMetadata.Canonical(kept)]),
            "undo maps what the option mapped before and takes out only the manipulations the save added");
        check(!AnimationOptionMeta.Unmerge(undone, target with { Option = "Gone" }, replaced, written), "an option gone has nothing to undo");

        reject(() => AnimationOptionMeta.MergeIntoOption(meta, target with { Option = "Gone" }, files, new JsonArray()), "an option gone from the mod is refused");
        reject(() => AnimationOptionMeta.MergeIntoOption(meta, new AnimationOptionTarget("Couple Poses", "Sounds and effects", "Off", true), files, new JsonArray()),
            "Instant Edit's own switch is no option to save into");
    }

    private static void Removing(Action<bool, string> check)
    {
        static AnimationOptionTarget Option(string name) => new("Couple Poses", AnimationOptionMeta.EditGroup, name);
        var last = ModWithGroups(("Pose", "Single", 0, ["None"]), ("Instant Edit", "Multi", 1, ["You"]));
        check(AnimationOptionMeta.RemoveOption(last, Option("You"), true) && last["Groups"]!.AsArray().Count == 1,
            "a group the save made goes with its last option while it is the mod's last group");
        var earlier = ModWithGroups(("Instant Edit", "Multi", 1, ["You"]), ("Extras", "Multi", 2, ["Props"]));
        check(AnimationOptionMeta.RemoveOption(earlier, Option("You"), true) && earlier["Groups"]!.AsArray().Count == 2 &&
              earlier["Groups"]![0]!["Name"]!.GetValue<string>() == "Instant Edit" && earlier["Groups"]![0]!["Options"]!.AsArray().Count == 0,
            "a group the save made stays, empty, with a group after it: Penumbra keeps settings by group position");
        var shared = ModWithGroups(("Instant Edit", "Multi", 1, ["You", "Partner"]));
        check(AnimationOptionMeta.RemoveOption(shared, Option("Partner"), true) && shared["Groups"]![0]!["Options"]!.AsArray().Count == 1,
            "a group with another option stays");
        var theirs = ModWithGroups(("Instant Edit", "Multi", 1, ["You"]));
        check(AnimationOptionMeta.RemoveOption(theirs, Option("You"), false) && theirs["Groups"]!.AsArray().Count == 1,
            "a group the save didn't make stays");
        check(!AnimationOptionMeta.RemoveOption(theirs, Option("You"), true), "an option no longer there is nothing to remove");
    }

    private static JsonObject Files(string folder) => new() { [Pose] = folder + Pose };

    private static void NewMod(Action<bool, string> check)
    {
        var meta = AnimationOptionMeta.NewModWithOption("Couple Poses", null, "Duo Pose made by XIV Instant Edit.",
            new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.ActorsGroup, "You"), Files("You/"), new JsonArray());
        var group = meta["Groups"]![0]!.AsObject();
        var option = group["Options"]![0]!.AsObject();
        check(meta["FileVersion"]!.GetValue<int>() == 4 && meta["Name"]!.GetValue<string>() == "Couple Poses" &&
              meta["DefaultData"]!["Files"]!.AsObject().Count == 0 && meta["DefaultData"]!["FileSwaps"]!.AsObject().Count == 0 &&
              meta["DefaultData"]!["Manipulations"]!.AsArray().Count == 0,
            "a new mod's default data maps nothing");
        check(meta["Groups"]!.AsArray().Count == 1 && group["Name"]!.GetValue<string>() == "Actors" &&
              group["Type"]!.GetValue<string>() == "Multi" && group["Priority"]!.GetValue<int>() == 0 &&
              group["DefaultSettings"]!.GetValue<int>() == 0 && Guid.TryParse(group["Id"]!.GetValue<string>(), out _),
            "a new mod has one multi-select Actors group at priority 0, nothing on by default");
        check(group["Options"]!.AsArray().Count == 1 && option["Name"]!.GetValue<string>() == "You" &&
              option["Files"]![Pose]!.GetValue<string>() == "You/" + Pose && option["FileSwaps"] is JsonObject &&
              option["Manipulations"] is JsonArray && Guid.TryParse(option["Id"]!.GetValue<string>(), out _) &&
              option["Priority"]!.GetValue<int>() == 0,
            "the actor's option maps the clip to its own folder");
        var alone = AnimationOptionMeta.NewModWithOption("Couple Poses", null, "", new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.ActorsGroup, "You", Single: true),
            Files("You/"), new JsonArray());
        check(alone["Groups"]![0]!["Type"]!.GetValue<string>() == "Single" && alone["Groups"]![0]!["DefaultSettings"]!.GetValue<int>() == 0,
            "one actor's new mod makes a single-select group, its option picked by default");
    }

    /// <summary>
    /// The group New option adds a clip's option to: the group of the option that maps the clip's file, not Instant Edit's switches; the
    /// Instant Edit group for a clip from the mod's default files or no option of it.
    /// </summary>
    private static void SourceGroups(Action<bool, string> check)
    {
        var meta = ModWithGroups(("Actors", "Multi", 0, ["100% Intensity"]), ("Sounds and effects", "Single", 3, ["On", "Off"]));
        meta["Groups"]![1]!["Description"] = SilentTwinMeta.SwitchDescription;
        meta["Groups"]![0]!["Options"]![0]!["Files"]![Pose] = "100_ intensity\\" + Pose.Replace('/', '\\');
        meta["Groups"]![1]!["Options"]![1]!["Files"]![Pose] = "instant_edit/no_sounds/" + Pose;
        meta["DefaultData"]!["Files"]![Pose] = "default/" + Pose;
        check(AnimationOptionMeta.SourceGroup(meta, Pose.ToUpperInvariant(), "100_ Intensity/" + Pose) == "Actors",
            "the clip's own option's group, its file compared as Penumbra rewrites it");
        check(AnimationOptionMeta.SourceGroup(meta, Pose, "instant_edit/no_sounds/" + Pose) == AnimationOptionMeta.EditGroup &&
              AnimationOptionMeta.SourceGroup(meta, Pose, "default/" + Pose) == AnimationOptionMeta.EditGroup &&
              AnimationOptionMeta.SourceGroup(meta, Pose, null) == AnimationOptionMeta.EditGroup &&
              AnimationOptionMeta.SourceGroup(null, Pose, "100_ Intensity/" + Pose) == AnimationOptionMeta.EditGroup,
            "a clip from the Sounds and effects switch, the default files, no file or no meta.json goes into the Instant Edit group");
    }

    internal static JsonObject ModWithGroups(params (string Name, string Type, int Priority, string[] Options)[] groups)
    {
        var meta = ModMetadata.CreateV4ModMetadata("Couple Poses", "Author", "", "1.0",
            new JsonObject { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() });
        foreach (var (name, type, priority, options) in groups)
        {
            var list = new JsonArray();
            foreach (var option in options)
                list.Add(new JsonObject { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = option, ["Files"] = new JsonObject() });
            meta["Groups"]!.AsArray().Add(new JsonObject
            {
                ["Type"] = type, ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name, ["Priority"] = priority,
                ["DefaultSettings"] = 0, ["Options"] = list,
            });
        }
        return meta;
    }

    private static void AddToMod(Action<bool, string> check, Action<Action, string> reject)
    {
        var meta = ModWithGroups(("Pose", "Single", 0, ["None", "Duo Pose"]), ("Extras", "Multi", 5, ["Props"]));
        var before = meta.ToJsonString();
        var (added, created) = AnimationOptionMeta.AddOption(meta,
            new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, "You"), Files("instant_edit/You/"), new JsonArray());
        var group = added["Groups"]![2]!.AsObject();
        check(created && added["Groups"]!.AsArray().Count == 3 && group["Name"]!.GetValue<string>() == "Instant Edit" &&
              group["Type"]!.GetValue<string>() == "Multi" && group["Priority"]!.GetValue<int>() == 6 &&
              group["DefaultSettings"]!.GetValue<int>() == 0,
            "a mod without the Instant Edit group gets one above its highest priority group");
        check(group["Options"]!.AsArray().Count == 1 && group["Options"]![0]!["Name"]!.GetValue<string>() == "You" &&
              group["Options"]![0]!["Files"]![Pose]!.GetValue<string>() == "instant_edit/You/" + Pose,
            "the new group holds the actor's option");
        check(meta.ToJsonString() == before, "adding an option leaves the meta it was given as it was");

        var (again, createdAgain) = AnimationOptionMeta.AddOption(added,
            new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, "Partner"), Files("instant_edit/Partner/"), new JsonArray());
        var options = again["Groups"]![2]!["Options"]!.AsArray();
        check(!createdAgain && again["Groups"]!.AsArray().Count == 3 && again["Groups"]![2]!["Priority"]!.GetValue<int>() == 6 &&
              options.Count == 2 && options[0]!["Name"]!.GetValue<string>() == "You" && options[1]!["Name"]!.GetValue<string>() == "Partner",
            "a second save appends its option last in the same group, priority unchanged");
        check(options[0]!["Priority"]!.GetValue<int>() == 0 && options[1]!["Priority"]!.GetValue<int>() == 1,
            "each new option outranks the group's older ones, so the newest save of a clip plays");
        var raised = (JsonObject)again.DeepClone();
        raised["Groups"]![2]!["Options"]![0]!["Priority"] = 4;
        var (topped, _) = AnimationOptionMeta.AddOption(raised,
            new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, "Duo"), Files("instant_edit/Duo/"), new JsonArray());
        check(topped["Groups"]![2]!["Options"]![2]!["Priority"]!.GetValue<int>() == 5,
            "a new option goes above the group's highest option priority");

        reject(() => AnimationOptionMeta.AddOption(again,
                new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, " partner "), Files("instant_edit/partner_2/"), new JsonArray()),
            "a taken option name is refused");
        var single = ModWithGroups(("Actors", "Single", 0, ["100% Intensity"]));
        var intoSingle = AnimationOptionMeta.AddOption(single,
            new AnimationOptionTarget("Couple Poses", "actors", "150% Intensity"), Files("instant_edit/150_ Intensity/"), new JsonArray());
        check(!intoSingle.GroupCreated && intoSingle.Meta["Groups"]!.AsArray().Count == 1 && intoSingle.Meta["Groups"]![0]!["Type"]!.GetValue<string>() == "Single" &&
              intoSingle.Meta["Groups"]![0]!["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>()).SequenceEqual(["100% Intensity", "150% Intensity"]),
            "a single-select group takes a new option last, and stays single-select");
        check(AnimationOptionMeta.IsSingleGroup(single, " ACTORS ") && !AnimationOptionMeta.IsSingleGroup(meta, "Extras") &&
              !AnimationOptionMeta.IsSingleGroup(meta, "Instant Edit") && !AnimationOptionMeta.IsSingleGroup(null, "Actors"),
            "a group is single-select only when the mod has it so");
        var combining = ModWithGroups(("Blend", "Combining", 0, ["A"]));
        reject(() => AnimationOptionMeta.AddOption(combining,
                new AnimationOptionTarget("Couple Poses", "Blend", "You"), Files("instant_edit/You/"), new JsonArray()),
            "a combining group is refused");
        check(AnimationOptionMeta.GroupProblem(combining, "blend") != null &&
              AnimationOptionMeta.GroupProblem(single, "Actors") == null &&
              AnimationOptionMeta.GroupProblem(meta, "Instant Edit") == null && AnimationOptionMeta.GroupProblem(null, "Actors") == null &&
              AnimationOptionMeta.GroupProblem(again, "Instant Edit") == null,
            "only a group of that name that is neither single- nor multi-select, or is full, is a problem");

        var names = Enumerable.Range(1, AnimationOptionMeta.MaxOptions).Select(i => "Pose " + i).ToArray();
        var full = ModWithGroups(("Instant Edit", "Multi", 0, names));
        var roomy = ModWithGroups(("Instant Edit", "Multi", 0, names[1..]));
        check(AnimationOptionMeta.GroupProblem(full, "Instant Edit") != null &&
              AnimationOptionMeta.GroupProblem(roomy, "Instant Edit") == null,
            "a multi-select group with 32 options is full, one with 31 is not");
        reject(() => AnimationOptionMeta.AddOption(full,
                new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, "You"), Files("instant_edit/You/"), new JsonArray()),
            "a full group is refused");
        check(AnimationOptionMeta.AddOption(roomy,
                new AnimationOptionTarget("Couple Poses", AnimationOptionMeta.EditGroup, "You"), Files("instant_edit/You/"), new JsonArray())
              .Meta["Groups"]![0]!["Options"]!.AsArray().Count == 32,
            "the 32nd option still fits");
    }

    private static void Names(Action<bool, string> check)
    {
        var meta = ModWithGroups(("Instant Edit", "Multi", 0, ["You"]));
        check(AnimationOptionMeta.OptionNameProblem(meta, "Instant Edit", " you ", []) != null,
            "a name an option of the group has is taken, ignoring case and spaces");
        check(AnimationOptionMeta.OptionNameProblem(meta, "Instant Edit", "Partner", []) == null &&
              AnimationOptionMeta.OptionNameProblem(meta, "Actors", "You", []) == null,
            "a name no option of that group has is fine");
        check(AnimationOptionMeta.OptionNameProblem(null, "Actors", "Partner", ["partner"]) != null,
            "a name another actor of the same save takes is taken");
        check(AnimationOptionMeta.OptionNameProblem(null, "Actors", "  ", []) != null &&
              AnimationOptionMeta.OptionNameProblem(meta, "Instant Edit", "", []) != null,
            "a blank name is refused");
    }

    private static void Folders(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-option-meta-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            check(AnimationOptionMeta.OptionFolder(root, AnimationCommitService.AddedFolder, "a/b..") == "instant_edit/a_b/" &&
                  AnimationOptionMeta.OptionFolder(root, "", "Partner") == "Partner/",
                "an option's folder is its name made safe, under the prefix");
            check(AnimationOptionMeta.OptionFolder(root, AnimationCommitService.AddedFolder, "Races") == "instant_edit/Races_2/" &&
                  AnimationOptionMeta.OptionFolder(root, "", "races") == "races/",
                "an option never takes All races' copies folder");
            Directory.CreateDirectory(Path.Combine(root, "instant_edit", "a_b"));
            check(AnimationOptionMeta.OptionFolder(root, AnimationCommitService.AddedFolder, "a/b..") == "instant_edit/a_b_2/",
                "a folder already there gets a number");
            Directory.CreateDirectory(Path.Combine(root, "instant_edit", "a_b_2"));
            check(AnimationOptionMeta.OptionFolder(root, AnimationCommitService.AddedFolder, "a/b..") == "instant_edit/a_b_3/",
                "the number counts up past every folder already there");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
