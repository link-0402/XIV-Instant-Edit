using System.Text.Json.Nodes;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// Where a clip's silent twin goes in the mod's meta.json: a clip in the default files gets a Single "Sounds and effects"
/// group whose Off option maps the twin, a clip in an option gets a "(no sounds)" twin option at the end of its group.
/// </summary>
internal static class SilentTwinMetaFixture
{
    private const string Pose = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";
    private const string Intro = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_start.pap";
    private const string Twin = SilentTwinMeta.Folder + Pose;
    private const string IntroTwin = SilentTwinMeta.Folder + Intro;
    private const string Problem = "The mod changed after this save. Undo will not discard newer work.";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        DefaultGetsOnOff(check);
        NameClashMakesSecond(check);
        SecondClipJoinsOff(check);
        OptionGetsTwinAtEnd(check);
        SecondClipInOption(check);
        UserOptionNamedLikeTwinKept(check);
        EditedDescriptionStillOurs(check);
        NormalizedTwinStillOurs(check);
        TexToolsLookalikeKept(check);
        SwitchDescriptionRewritten(check);
        TwoTwinOptionsFirstWins(check);
        NoSoundsLookalikeKept(check);
        SourceGainsFileKeepsTwin(check);
        QueriesLeaveMetaAlone(check);
        TwinsOnlyInNoSounds(check);
        UnplaceTwoSources(check);
        TwinInDefaultAndOption(check);
        CombiningSkipped(check);
        UnplaceDropsGroup(check);
        ReverseRoundTrip(check);
        ReverseLeavesNoGroupsKey(check);
        ReverseRefusesWhenNotLast(check, reject);
        LookalikeDeletedOursFound(check);
        UndoOutOfOrder(check);
        UndoAfterHandEdits(check);
    }

    private static JsonObject Default(JsonObject meta, params string[] gamePaths)
    {
        foreach (var path in gamePaths)
            meta["DefaultData"]!["Files"]![path] = path;
        return meta;
    }

    private static JsonObject Group(JsonObject meta, string name)
        => meta["Groups"]!.AsArray().OfType<JsonObject>().Single(g => g["Name"]!.GetValue<string>() == name);

    private static JsonObject Option(JsonObject group, string name)
        => group["Options"]!.AsArray().OfType<JsonObject>().Single(o => o["Name"]!.GetValue<string>() == name);

    private static string[] Names(JsonObject group) => [.. group["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>())];

    private static string? Mapped(JsonObject option, string gamePath) => option["Files"]?[gamePath]?.GetValue<string>();

    /// <summary>A Single group "Pose" with options A, B and C, B mapping the clip, a texture, a swap and a manipulation.</summary>
    private static JsonObject OptionMod()
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B", "C"]));
        var b = Option(Group(meta, "Pose"), "B");
        b["Priority"] = 2;
        b["Files"] = new JsonObject { [Pose] = "b/" + Pose, ["chara/common/texture/test_d.tex"] = "b/test_d.tex" };
        b["FileSwaps"] = new JsonObject { ["chara/common/texture/a.tex"] = "chara/common/texture/b.tex" };
        b["Manipulations"] = new JsonArray(new JsonObject { ["Type"] = "Atch", ["Manipulation"] = new JsonObject { ["Race"] = "Midlander" } });
        return meta;
    }

    private static void DefaultGetsOnOff(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["None"])), Pose);
        var before = meta.ToJsonString();
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        var group = placed["Groups"]![1]!.AsObject();
        check(placed["Groups"]!.AsArray().Count == 2 && group["Name"]!.GetValue<string>() == "Sounds and effects" &&
              group["Type"]!.GetValue<string>() == "Single" && group["DefaultSettings"]!.GetValue<int>() == 0 &&
              group["Priority"]!.GetValue<int>() == 0 && Names(group).SequenceEqual(["On", "Off"]),
            "a clip in the default files gets a Single Sounds and effects group with On then Off, On picked");
        check(Option(group, "On")["Files"]!.AsObject().Count == 0 && Mapped(Option(group, "Off"), Pose) == Twin,
            "On maps nothing and Off maps the clip's game path to its twin");
        check(placed["DefaultData"]!["Files"]![Pose]!.GetValue<string>() == Pose && meta.ToJsonString() == before,
            "the default files keep the full clip and the meta given stays as it was");
        check(edits.Select(e => e.Kind).SequenceEqual(["group", "map"]), "the edits name the group made and the twin mapped");
        check(SilentTwinMeta.Twins(placed, Pose, Pose).SequenceEqual([Twin]) && SilentTwinMeta.Twins(meta, Pose, Pose).Count == 0,
            "the clip's twin is found through the meta");
        check(SilentTwinMeta.IsTwin(placed, Twin) && !SilentTwinMeta.IsTwin(placed, Pose) && !SilentTwinMeta.IsTwin(placed, "other.pap"),
            "only the path the Off option alone maps is a twin");
    }

    private static void ReverseLeavesNoGroupsKey(Action<bool, string> check)
    {
        // Penumbra 1.7 writes no Groups key for a mod without groups.
        var bare = new JsonObject { ["FileVersion"] = 4, ["Name"] = "Ring Mod", ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Pose] = Pose, [Intro] = Intro } } };
        var (placed, edits) = SilentTwinMeta.Place(bare, Pose, Pose, Twin);
        check(placed["Groups"]!.AsArray().Count == 1 && edits.Select(e => e.Kind).SequenceEqual(["groups", "group", "map"]),
            "a mod without a Groups key gets one for the switch, and the edits say so");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(placed, edits), bare), "undo takes the switch and the Groups key out again");

        var (second, secondEdits) = SilentTwinMeta.Place(placed, Intro, Intro, IntroTwin);
        var secondUndone = SilentTwinMeta.Reverse(second, secondEdits);
        check(JsonNode.DeepEquals(secondUndone, placed), "undoing a later save into the switch keeps the switch and the key");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(secondUndone, edits), bare), "then undoing the first save takes both out");

        var empty = new JsonObject { ["FileVersion"] = 4, ["Name"] = "Ring Mod", ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Pose] = Pose } }, ["Groups"] = new JsonArray() };
        var (fromEmpty, emptyEdits) = SilentTwinMeta.Place(empty, Pose, Pose, Twin);
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(fromEmpty, emptyEdits), empty), "an empty Groups array the mod had stays");
    }

    private static void NameClashMakesSecond(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Sounds and effects", "Multi", 0, ["Rain"])), Pose, Intro);
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        check(placed["Groups"]!.AsArray().Count == 2 && placed["Groups"]![1]!["Name"]!.GetValue<string>() == "Sounds and effects 2" &&
              Mapped(Option(Group(placed, "Sounds and effects 2"), "Off"), Pose) == Twin,
            "a group of that name that isn't the toggle makes the toggle Sounds and effects 2");
        var (again, edits) = SilentTwinMeta.Place(placed, Intro, Intro, IntroTwin);
        check(again["Groups"]!.AsArray().Count == 2 && Mapped(Option(Group(again, "Sounds and effects 2"), "Off"), Intro) == IntroTwin &&
              edits.All(e => e.Kind == "map") && SilentTwinMeta.Twins(again, Pose, Pose).SequenceEqual([Twin]),
            "a second clip finds Sounds and effects 2 past the clash");

        var lookalike = Default(AnimationOptionMetaFixture.ModWithGroups(("Sounds and effects", "Single", 3, ["On", "Off"])), Pose, Intro);
        var lookalikeBefore = Group(lookalike, "Sounds and effects").ToJsonString();
        var (apart, apartEdits) = SilentTwinMeta.Place(lookalike, Pose, Pose, Twin);
        check(apart["Groups"]!.AsArray().Count == 2 && Group(apart, "Sounds and effects").ToJsonString() == lookalikeBefore &&
              Mapped(Option(Group(apart, "Sounds and effects 2"), "Off"), Pose) == Twin && apartEdits.Select(e => e.Kind).SequenceEqual(["group", "map"]) &&
              Group(apart, "Sounds and effects 2")["Description"]!.GetValue<string>() == SilentTwinMeta.SwitchDescription,
            "a Single Sounds and effects group with On and Off but without the switch's Description is the mod's own: the switch is Sounds and effects 2");
        var (reused, reusedEdits) = SilentTwinMeta.Place(apart, Intro, Intro, IntroTwin);
        check(reused["Groups"]!.AsArray().Count == 2 && Mapped(Option(Group(reused, "Sounds and effects 2"), "Off"), Intro) == IntroTwin &&
              reusedEdits.Select(e => e.Kind).SequenceEqual(["map"]),
            "the group with the switch's Description is reused");
    }

    /// <summary>The mod's own look-alike group or option is taken out by hand: ours, numbered past it, is still found by its Description.</summary>
    private static void LookalikeDeletedOursFound(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Sounds and effects", "Single", 0, ["On", "Off"])), Pose, Intro);
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        placed["Groups"]!.AsArray().RemoveAt(0);
        var (joined, edits) = SilentTwinMeta.Place(placed, Intro, Intro, IntroTwin);
        check(SilentTwinMeta.Twins(placed, Pose, Pose).SequenceEqual([Twin]) && joined["Groups"]!.AsArray().Count == 1 &&
              Mapped(Option(Group(joined, "Sounds and effects 2"), "Off"), Intro) == IntroTwin && edits.Select(e => e.Kind).SequenceEqual(["map"]),
            "with the mod's own Sounds and effects gone, Sounds and effects 2 is still the switch and a later clip joins it");

        var options = OptionMod();
        options["Groups"]![0]!["Options"]!.AsArray().Add(new JsonObject { ["Name"] = "B (no sounds)", ["Files"] = new JsonObject() });
        var (twinned, _) = SilentTwinMeta.Place(options, Pose, "b/" + Pose, Twin);
        var list = Group(twinned, "Pose")["Options"]!.AsArray();
        list.Remove(list.OfType<JsonObject>().Single(o => o["Name"]!.GetValue<string>() == "B (no sounds)"));
        var (again, againEdits) = SilentTwinMeta.Place(twinned, Pose, "b/" + Pose, IntroTwin);
        check(SilentTwinMeta.Twins(twinned, Pose, "b/" + Pose).SequenceEqual([Twin]) &&
              Names(Group(again, "Pose")).SequenceEqual(["A", "B", "C", "B (no sounds) 2"]) && againEdits.Select(e => e.Kind).SequenceEqual(["map"]) &&
              Mapped(Option(Group(again, "Pose"), "B (no sounds) 2"), Pose) == IntroTwin,
            "with the user's B (no sounds) gone, B (no sounds) 2 is still B's twin option and takes the new twin");
    }

    /// <summary>
    /// Two saves of two clips into one switch, or one twin option: undoing the first leaves the group or option while the second's twin
    /// is in it, and undoing the second then takes it out, back to the meta before both.
    /// </summary>
    private static void UndoOutOfOrder(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (first, firstEdits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        var (second, secondEdits) = SilentTwinMeta.Place(first, Intro, Intro, IntroTwin);
        var firstUndone = SilentTwinMeta.Reverse(second, firstEdits);
        check(Mapped(Option(Group(firstUndone, "Sounds and effects"), "Off"), Intro) == IntroTwin &&
              Mapped(Option(Group(firstUndone, "Sounds and effects"), "Off"), Pose) == null,
            "undoing the save that made the switch first leaves it with the later save's twin");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(firstUndone, secondEdits), meta), "undoing the later save then takes the switch out");

        var options = OptionMod();
        Option(Group(options, "Pose"), "B")["Files"]![Intro] = "b/" + Intro;
        var (one, oneEdits) = SilentTwinMeta.Place(options, Pose, "b/" + Pose, Twin);
        var (two, twoEdits) = SilentTwinMeta.Place(one, Intro, "b/" + Intro, IntroTwin);
        var oneUndone = SilentTwinMeta.Reverse(two, oneEdits);
        check(Mapped(Option(Group(oneUndone, "Pose"), "B (no sounds)"), Intro) == IntroTwin &&
              Mapped(Option(Group(oneUndone, "Pose"), "B (no sounds)"), Pose) == "b/" + Pose,
            "undoing the save that made a twin option first leaves it with the later save's twin");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(oneUndone, twoEdits), options), "undoing the later save then takes the twin option out");
    }

    /// <summary>
    /// Undo after the user changed our switch or twin option in Penumbra: a piece of ours taken out or renamed counts as taken back; an
    /// edit to the twin option's option doesn't keep it; only a group or option added after ours still refuses.
    /// </summary>
    private static void UndoAfterHandEdits(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B"])), Pose);
        Option(Group(meta, "Pose"), "B")["Files"]![Pose] = Pose;
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        JsonObject Edited(Action<JsonObject> edit)
        {
            var copy = (JsonObject)placed.DeepClone();
            edit(copy);
            return copy;
        }

        var deleted = Edited(m => m["Groups"]!.AsArray().Remove(Group(m, "Sounds and effects")));
        check(SilentTwinMeta.ReverseProblem(deleted, edits) == null && JsonNode.DeepEquals(SilentTwinMeta.Reverse(deleted, edits), meta),
            "with the switch taken out by hand, undo takes out the rest");
        var renamed = Edited(m => Group(m, "Sounds and effects")["Name"] = "Quiet");
        check(SilentTwinMeta.ReverseProblem(renamed, edits) == null && SilentTwinMeta.Reverse(renamed, edits) is { } fromRenamed &&
              Names(Group(fromRenamed, "Pose")).SequenceEqual(["A", "B"]) && Names(Group(fromRenamed, "Quiet")).SequenceEqual(["On", "Off"]),
            "a renamed switch is the user's: undo leaves it and takes out the rest");
        var noOff = Edited(m => Group(m, "Sounds and effects")["Options"]!.AsArray().RemoveAt(1));
        check(SilentTwinMeta.ReverseProblem(noOff, edits) == null && JsonNode.DeepEquals(SilentTwinMeta.Reverse(noOff, edits), meta),
            "with only Off taken out, undo drops the switch left with our empty On");
        var noTwin = Edited(m => Group(m, "Pose")["Options"]!.AsArray().RemoveAt(2));
        check(SilentTwinMeta.ReverseProblem(noTwin, edits) == null && JsonNode.DeepEquals(SilentTwinMeta.Reverse(noTwin, edits), meta),
            "with the twin option taken out by hand, undo takes out the rest");
        var twinRenamed = Edited(m => Option(Group(m, "Pose"), "B (no sounds)")["Name"] = "B quiet");
        check(SilentTwinMeta.ReverseProblem(twinRenamed, edits) == null &&
              Names(Group(SilentTwinMeta.Reverse(twinRenamed, edits), "Pose")).SequenceEqual(["A", "B", "B quiet"]),
            "a renamed twin option is the user's: undo leaves it");
        var sourceEdited = Edited(m => Option(Group(m, "Pose"), "B")["Files"]!["chara/common/texture/new_d.tex"] = "b/new_d.tex");
        var expected = (JsonObject)meta.DeepClone();
        Option(Group(expected, "Pose"), "B")["Files"]!["chara/common/texture/new_d.tex"] = "b/new_d.tex";
        check(SilentTwinMeta.ReverseProblem(sourceEdited, edits) == null && JsonNode.DeepEquals(SilentTwinMeta.Reverse(sourceEdited, edits), expected),
            "an edit to the twin option's option in Penumbra doesn't keep the twin option");
        var after = Edited(m => Group(m, "Pose")["Options"]!.AsArray().Add(new JsonObject { ["Name"] = "D", ["Files"] = new JsonObject() }));
        check(SilentTwinMeta.ReverseProblem(after, edits) == Problem, "an option added after the twin option still refuses the undo");
    }

    private static void SecondClipJoinsOff(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (first, _) = SilentTwinMeta.Place(meta, Intro, Intro, IntroTwin);
        var (second, edits) = SilentTwinMeta.Place(first, Pose, Pose, Twin);
        var off = Option(Group(second, "Sounds and effects"), "Off");
        check(second["Groups"]!.AsArray().Count == 1 && Mapped(off, Intro) == IntroTwin && Mapped(off, Pose) == Twin &&
              edits.Select(e => e.Kind).SequenceEqual(["map"]),
            "a later clip of the same mod joins the existing Off option");
    }

    private static void OptionGetsTwinAtEnd(Action<bool, string> check)
    {
        var meta = OptionMod();
        var before = meta.ToJsonString();
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
        var group = Group(placed, "Pose");
        var source = Option(group, "B");
        var twin = Option(group, "B (no sounds)");
        check(placed["Groups"]!.AsArray().Count == 1 && Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)"]),
            "a clip in option B gets a twin option at the end of B's group");
        check(Mapped(twin, Pose) == Twin && Mapped(twin, "chara/common/texture/test_d.tex") == "b/test_d.tex" &&
              JsonNode.DeepEquals(twin["FileSwaps"], source["FileSwaps"]) && JsonNode.DeepEquals(twin["Manipulations"], source["Manipulations"]),
            "the twin option maps everything B does, its swaps and manipulations too, with the clip pointing at the twin");
        check(twin["Priority"]!.GetValue<int>() == 3 && Guid.TryParse(twin["Id"]!.GetValue<string>(), out _) && Mapped(source, Pose) == "b/" + Pose &&
              meta.ToJsonString() == before,
            "the twin option outranks the group's options and B keeps the full clip");
        check(edits.Select(e => (e.Kind, e.Option)).SequenceEqual([("option", "B (no sounds)"), ("map", "B (no sounds)")]),
            "the edits name the twin option made and its twin mapping");
        check(SilentTwinMeta.Twins(placed, Pose, "b/" + Pose).SequenceEqual([Twin]) && SilentTwinMeta.IsTwin(placed, Twin) &&
              !SilentTwinMeta.IsTwin(placed, "b/test_d.tex") && !SilentTwinMeta.IsTwin(placed, "b/" + Pose),
            "a file B maps too isn't a twin; the twin, mapped only from the twin option, is");
    }

    private static void SecondClipInOption(Action<bool, string> check)
    {
        var meta = OptionMod();
        Option(Group(meta, "Pose"), "B")["Files"]![Intro] = "b/" + Intro;
        var (first, _) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
        var (second, edits) = SilentTwinMeta.Place(first, Intro, "b/" + Intro, IntroTwin);
        var group = Group(second, "Pose");
        var twin = Option(group, "B (no sounds)");
        check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && edits.Select(e => e.Kind).SequenceEqual(["map"]),
            "a second clip of B joins B's twin option; the twin option is never a source of its own");
        check(Mapped(twin, Pose) == Twin && Mapped(twin, Intro) == IntroTwin,
            "the twin option keeps the first clip's twin and maps the second's");
    }

    private static void UserOptionNamedLikeTwinKept(Action<bool, string> check)
    {
        var meta = OptionMod();
        var group = Group(meta, "Pose");
        var user = new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "B (no sounds)",
            ["Files"] = new JsonObject { [Intro] = "quiet/" + Intro, ["chara/common/texture/test_d.tex"] = "quiet/test_d.tex" },
        };
        group["Options"]!.AsArray().Add(user);
        var userBefore = user.ToJsonString();
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
        var placedGroup = Group(placed, "Pose");
        check(Names(placedGroup).SequenceEqual(["A", "B", "C", "B (no sounds)", "B (no sounds) 2"]) &&
              Option(placedGroup, "B (no sounds)").ToJsonString() == userBefore && Mapped(Option(placedGroup, "B (no sounds) 2"), Pose) == Twin,
            "an option of the twin's name that isn't a twin is left alone; the twin becomes B (no sounds) 2");
        check(SilentTwinMeta.Twins(placed, Pose, "b/" + Pose).SequenceEqual([Twin]) && SilentTwinMeta.IsTwin(placed, Twin) &&
              !SilentTwinMeta.IsTwin(placed, "quiet/" + Intro),
            "B (no sounds) 2 is B's twin option; the user's option is an ordinary one");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(placed, edits), meta), "undo takes out only the twin option it made");

        var (own, ownEdits) = SilentTwinMeta.Place(placed, Intro, "quiet/" + Intro, IntroTwin);
        check(Mapped(Option(Group(own, "Pose"), "B (no sounds) (no sounds)"), Intro) == IntroTwin && Option(Group(own, "Pose"), "B (no sounds)").ToJsonString() == userBefore &&
              ownEdits.Select(e => e.Kind).SequenceEqual(["option", "map"]),
            "the user's option is a source for its own clips");

        var copied = OptionMod();
        var hand = (JsonObject)Option(Group(copied, "Pose"), "B").DeepClone();
        hand["Name"] = "B (no sounds)";
        Group(copied, "Pose")["Options"]!.AsArray().Add(hand);
        var handBefore = hand.ToJsonString();
        var notOurs = Group(SilentTwinMeta.Place(copied, Pose, "b/" + Pose, Twin).Meta, "Pose");
        check(Names(notOurs).Contains("B (no sounds) 2") && Option(notOurs, "B (no sounds)").ToJsonString() == handBefore,
            "an exact copy of B under the twin's name, without a twin's description, is still the user's");
        hand["Description"] = "Same as B, with sounds and effects off.";
        hand["Files"]!["chara/common/texture/test_d.tex"] = "user/test_d.tex";
        var (reused, reusedEdits) = SilentTwinMeta.Place(copied, Pose, "b/" + Pose, Twin);
        check(Names(Group(reused, "Pose")).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && reusedEdits.Select(e => e.Kind).SequenceEqual(["map"]) &&
              Mapped(Option(Group(reused, "Pose"), "B (no sounds)"), Pose) == Twin &&
              Mapped(Option(Group(reused, "Pose"), "B (no sounds)"), "chara/common/texture/test_d.tex") == "b/test_d.tex",
            "an option with a twin's description is B's twin option: reused and copied from B again");
    }

    /// <summary>
    /// The user rewrites our twin option's description in Penumbra: it still maps a twin, so it is still B's twin option. The next
    /// save finds its twin and maps the new one there, and no second twin option is made.
    /// </summary>
    private static void EditedDescriptionStillOurs(Action<bool, string> check)
    {
        var (placed, _) = SilentTwinMeta.Place(OptionMod(), Pose, "b/" + Pose, Twin);
        Option(Group(placed, "Pose"), "B (no sounds)")["Description"] = "Same as B, with the drum sounds off.";
        check(SilentTwinMeta.Twins(placed, Pose, "b/" + Pose).SequenceEqual([Twin]) && SilentTwinMeta.IsTwin(placed, Twin),
            "a twin option whose description the user rewrote still holds the clip's twin");
        var (again, edits) = SilentTwinMeta.Place(placed, Pose, "b/" + Pose, IntroTwin);
        var group = Group(again, "Pose");
        check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && edits.Select(e => e.Kind).SequenceEqual(["map"]) &&
              Mapped(Option(group, "B (no sounds)"), Pose) == IntroTwin &&
              Option(group, "B (no sounds)")["Description"]!.GetValue<string>() == "Same as B, with the drum sounds off.",
            "the next save maps its new twin into that option and keeps the user's description");
    }

    /// <summary>
    /// Penumbra's Normalize Mod moved every option's files to "{group}/{option}/{game path}", so no twin is in a no_sounds folder any
    /// more, and the user rewrote the twin option's description. It is still B's twin option: the next save maps its twin there, the
    /// other clip's twin stays, and the other files take B's again. Same for the Off option's "Sounds and effects/Off/" folder.
    /// </summary>
    private static void NormalizedTwinStillOurs(Action<bool, string> check)
    {
        var meta = OptionMod();
        Option(Group(meta, "Pose"), "B")["Files"]![Intro] = "b/" + Intro;
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
        (placed, _) = SilentTwinMeta.Place(placed, Intro, "b/" + Intro, IntroTwin);
        foreach (var option in Group(placed, "Pose")["Options"]!.AsArray().OfType<JsonObject>())
            foreach (var key in option["Files"]!.AsObject().Select(pair => pair.Key).ToList())
                option["Files"]![key] = $"Pose\\{option["Name"]!.GetValue<string>()}\\{key.Replace('/', '\\')}";
        var twin = Option(Group(placed, "Pose"), "B (no sounds)");
        twin["Description"] = "B, quiet.";
        const string Source = "Pose\\B\\" + "chara\\human\\c0801\\animation\\a0001\\bt_common\\emote\\pose04_loop.pap";
        check(SilentTwinMeta.Twins(placed, Pose, Source, Copies).SequenceEqual(["Pose/B (no sounds)/" + Pose]) && SilentTwinMeta.IsTwin(placed, Mapped(twin, Intro)!, Copies),
            "a normalized twin option whose description the user rewrote still holds the clips' twins");

        var (again, edits) = SilentTwinMeta.Place(placed, Pose, Source, SilentTwinMeta.Folder + "pose04_loop_2.pap", sameFile: Copies);
        var group = Group(again, "Pose");
        var after = Option(group, "B (no sounds)");
        check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && edits.Select(e => e.Kind).SequenceEqual(["map"]) &&
              Mapped(after, Pose) == SilentTwinMeta.Folder + "pose04_loop_2.pap" && Mapped(after, Intro) == "Pose\\B (no sounds)\\" + Intro.Replace('/', '\\') &&
              Mapped(after, "chara/common/texture/test_d.tex") == "Pose\\B\\chara\\common\\texture\\test_d.tex" && after["Description"]!.GetValue<string>() == "B, quiet.",
            "the next save maps its twin into that option, keeps the other clip's twin and the user's description, and takes B's other files");

        var (unplaced, _) = SilentTwinMeta.Unplace(again, Intro, "Pose\\B\\" + Intro.Replace('/', '\\'), Copies);
        (unplaced, _) = SilentTwinMeta.Unplace(unplaced, Pose, Source, Copies);
        check(Names(Group(unplaced, "Pose")).SequenceEqual(["A", "B", "C"]), "with both clips' sounds gone, the normalized twin option goes");

        var defaults = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (switched, _) = SilentTwinMeta.Place(defaults, Pose, Pose, Twin);
        Option(Group(switched, "Sounds and effects"), "Off")["Files"]![Pose] = "Sounds and effects\\Off\\" + Pose.Replace('/', '\\');
        check(SilentTwinMeta.Twins(switched, Pose, Pose).SequenceEqual(["Sounds and effects/Off/" + Pose]) && !SilentTwinMeta.IsTwinPath("Pose/B/" + Pose),
            "a normalized Off option's file is still the clip's twin; a file in the option's own folder is none");
        check(SilentTwinMeta.IsTwinPath("Actors\\B (no sounds) 2\\" + Pose.Replace('/', '\\')) && SilentTwinMeta.IsTwinPath("Sounds and effects 2/Off/" + Pose) &&
              !SilentTwinMeta.IsTwinPath("Actors/B (no sounds) 2.pap") && !SilentTwinMeta.IsTwinPath("Actors/B (no sounds)x/" + Pose),
            "a numbered twin option's or switch's folder counts too; a file or folder merely named like one doesn't");
    }

    /// <summary>
    /// The user rewrites the Sounds and effects switch's description in Penumbra: On empty and Off mapping only twins, it is still the
    /// switch, normalized too, and the next save joins it. A look-alike whose Off maps a file of its own, or whose On maps one, stays the mod's.
    /// </summary>
    private static void SwitchDescriptionRewritten(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        Group(placed, "Sounds and effects")["Description"] = "Off: no moans.";
        var (joined, edits) = SilentTwinMeta.Place(placed, Intro, Intro, IntroTwin);
        var group = Group(joined, "Sounds and effects");
        check(joined["Groups"]!.AsArray().Count == 1 && edits.Select(e => e.Kind).SequenceEqual(["map"]) && Mapped(Option(group, "Off"), Intro) == IntroTwin &&
              group["Description"]!.GetValue<string>() == "Off: no moans." && SilentTwinMeta.Twins(placed, Pose, Pose).SequenceEqual([Twin]),
            "a switch whose description the user rewrote still takes the next clip's twin, and no Sounds and effects 2 is made");

        Option(Group(placed, "Sounds and effects"), "Off")["Files"]![Pose] = "Sounds and effects\\Off\\" + Pose.Replace('/', '\\');
        var (normalized, normalizedEdits) = SilentTwinMeta.Place(placed, Intro, Intro, IntroTwin);
        check(normalized["Groups"]!.AsArray().Count == 1 && normalizedEdits.Select(e => e.Kind).SequenceEqual(["map"]),
            "a normalized switch with a rewritten description is still the switch");

        var own = (JsonObject)placed.DeepClone();
        Option(Group(own, "Sounds and effects"), "Off")["Files"]!["chara/common/texture/test_d.tex"] = "quiet/test_d.tex";
        var lit = (JsonObject)placed.DeepClone();
        Option(Group(lit, "Sounds and effects"), "On")["Files"]![Intro] = Intro;
        foreach (var (what, lookalike) in new[] { ("Off mapping a file of its own", own), ("On mapping a file", lit) })
        {
            var (apart, _) = SilentTwinMeta.Place(lookalike, Pose, Pose, SilentTwinMeta.Folder + "pose04_loop_2.pap");
            check(apart["Groups"]!.AsArray().Count == 2 && Mapped(Option(Group(apart, "Sounds and effects 2"), "Off"), Pose) == SilentTwinMeta.Folder + "pose04_loop_2.pap" &&
                  Group(apart, "Sounds and effects").ToJsonString() == Group(lookalike, "Sounds and effects").ToJsonString(),
                $"a Sounds and effects group without the switch's description and with {what} is the mod's own");
        }
    }

    /// <summary>Normalize Mod's copies: every pair of files compared holds the same bytes.</summary>
    private static bool Copies(string left, string right) => true;

    /// <summary>
    /// A mod imported from TexTools lays each option out in "{group}/{option}/", so its own "B (no sounds)" sits where a normalized
    /// twin option would. Its texture holds other bytes than B's: it stays the mod's, untouched, and B's twin option is "B (no sounds) 2".
    /// With the same bytes it would be a normalized twin option and is taken.
    /// </summary>
    private static void TexToolsLookalikeKept(Action<bool, string> check)
    {
        const string Texture = "chara/common/texture/test_d.tex";
        var meta = OptionMod();
        var b = Option(Group(meta, "Pose"), "B");
        b["Files"] = new JsonObject { [Pose] = "Pose\\B\\" + Pose.Replace('/', '\\'), [Texture] = "Pose\\B\\" + Texture.Replace('/', '\\') };
        var author = (JsonObject)b.DeepClone();
        author["Name"] = "B (no sounds)";
        author["Id"] = Guid.NewGuid().ToString("D");
        author["Description"] = "B without the voice.";
        author["Files"] = new JsonObject
        {
            [Pose] = "Pose\\B (no sounds)\\" + Pose.Replace('/', '\\'), [Texture] = "Pose\\B (no sounds)\\" + Texture.Replace('/', '\\'),
        };
        Group(meta, "Pose")["Options"]!.AsArray().Add(author);
        var before = author.ToJsonString();
        var source = b["Files"]![Pose]!.GetValue<string>();

        foreach (var (what, sameFile) in new (string, Func<string, string, bool>?)[] { ("other bytes", (_, _) => false), ("nothing to compare with", null) })
        {
            var (placed, edits) = SilentTwinMeta.Place(meta, Pose, source, Twin, sameFile: sameFile);
            var group = Group(placed, "Pose");
            check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)", "B (no sounds) 2"]) && Option(group, "B (no sounds)").ToJsonString() == before &&
                  Mapped(Option(group, "B (no sounds) 2"), Pose) == Twin && edits.Select(e => e.Kind).SequenceEqual(["option", "map"]) &&
                  SilentTwinMeta.Twins(meta, Pose, source, sameFile).Count == 0,
                $"a TexTools option named B (no sounds) whose texture has {what} stays the mod's: B's twin option is B (no sounds) 2");
        }
        var (taken, _) = SilentTwinMeta.Place(meta, Pose, source, Twin, sameFile: Copies);
        check(Names(Group(taken, "Pose")).SequenceEqual(["A", "B", "C", "B (no sounds)"]),
            "with the same bytes it counts as a normalized twin option and is taken");
    }

    /// <summary>
    /// A mod holding an older "B (no sounds)" (its description rewritten, still mapping an older twin) and a later "B (no sounds) 2"
    /// with a twin's description: the first in list order is B's twin option, and the later one is left as it is.
    /// </summary>
    private static void TwoTwinOptionsFirstWins(Action<bool, string> check)
    {
        var (placed, _) = SilentTwinMeta.Place(OptionMod(), Pose, "b/" + Pose, Twin);
        var group = Group(placed, "Pose");
        var old = Option(group, "B (no sounds)");
        old["Description"] = "Same as B, with the drum sounds off.";
        var second = (JsonObject)old.DeepClone();
        second["Name"] = "B (no sounds) 2";
        second["Id"] = Guid.NewGuid().ToString("D");
        second["Description"] = "Same as B, with sounds and effects off.";
        second["Files"]![Pose] = SilentTwinMeta.Folder + "pose04_loop_older.pap";
        group["Options"]!.AsArray().Add(second);
        var secondBefore = second.ToJsonString();
        check(SilentTwinMeta.Twins(placed, Pose, "b/" + Pose).SequenceEqual([Twin]) && SilentTwinMeta.IsTwin(placed, Twin),
            "of two twin options of B, the first in list order holds B's twin");

        var (again, edits) = SilentTwinMeta.Place(placed, Pose, "b/" + Pose, IntroTwin);
        var againGroup = Group(again, "Pose");
        check(Names(againGroup).SequenceEqual(["A", "B", "C", "B (no sounds)", "B (no sounds) 2"]) &&
              edits.Select(e => (e.Kind, e.Option)).SequenceEqual([("map", "B (no sounds)")]) && Mapped(Option(againGroup, "B (no sounds)"), Pose) == IntroTwin &&
              Option(againGroup, "B (no sounds) 2").ToJsonString() == secondBefore,
            "the next save maps its twin into the first one and leaves the later one as it is");
    }

    /// <summary>
    /// The user's own "B (no sounds)" that maps a file in a no_sounds folder but holds something B doesn't (its own swap, a file B
    /// doesn't map, or a file that differs and isn't a twin) stays the user's: never copied from B again or taken out. One that is B
    /// with only twins in place of its files is B's twin option.
    /// </summary>
    private static void NoSoundsLookalikeKept(Action<bool, string> check)
    {
        const string Quiet = "files/no_sounds/b_quiet.pap";
        JsonObject Lookalike(Action<JsonObject> change)
        {
            var meta = OptionMod();
            var hand = (JsonObject)Option(Group(meta, "Pose"), "B").DeepClone();
            hand["Name"] = "B (no sounds)";
            hand["Id"] = Guid.NewGuid().ToString("D");
            hand["Description"] = "B without the voice.";
            hand["Files"]![Pose] = Quiet;
            change(hand);
            Group(meta, "Pose")["Options"]!.AsArray().Add(hand);
            return meta;
        }

        foreach (var (what, change) in new (string, Action<JsonObject>)[]
                 {
                     ("its own swap", hand => hand["FileSwaps"]!["chara/common/texture/c.tex"] = "chara/common/texture/d.tex"),
                     ("a file B doesn't map", hand => hand["Files"]!["chara/common/texture/extra_d.tex"] = "user/extra_d.tex"),
                     ("a file that differs from B's", hand => hand["Files"]!["chara/common/texture/test_d.tex"] = "user/test_d.tex"),
                     ("no manipulations", hand => hand["Manipulations"] = new JsonArray()),
                 })
        {
            var meta = Lookalike(change);
            var handBefore = Option(Group(meta, "Pose"), "B (no sounds)").ToJsonString();
            var (placed, edits) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
            var group = Group(placed, "Pose");
            check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)", "B (no sounds) 2"]) && Option(group, "B (no sounds)").ToJsonString() == handBefore &&
                  Mapped(Option(group, "B (no sounds) 2"), Pose) == Twin && edits.Select(e => e.Kind).SequenceEqual(["option", "map"]),
                $"a B (no sounds) mapping a no_sounds file with {what} is the user's: B's twin option is B (no sounds) 2");
            check(!SilentTwinMeta.IsTwin(meta, Quiet) && SilentTwinMeta.Twins(meta, Pose, "b/" + Pose).Count == 0,
                $"the no_sounds file of a B (no sounds) with {what} is no twin of B's clip");
            var (unplaced, _) = SilentTwinMeta.Unplace(meta, Pose, "b/" + Pose);
            check(JsonNode.DeepEquals(unplaced, meta), $"a save that drops B's sounds leaves the B (no sounds) with {what} alone");
        }

        var tied = Lookalike(_ => { });
        var (reused, reusedEdits) = SilentTwinMeta.Place(tied, Pose, "b/" + Pose, Twin);
        check(SilentTwinMeta.Twins(tied, Pose, "b/" + Pose).SequenceEqual([Quiet]) &&
              Names(Group(reused, "Pose")).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && reusedEdits.Select(e => e.Kind).SequenceEqual(["map"]) &&
              Mapped(Option(Group(reused, "Pose"), "B (no sounds)"), Pose) == Twin,
            "a B (no sounds) that is B with a no_sounds file in place of the clip is B's twin option, whatever its description");
    }

    private static void SourceGainsFileKeepsTwin(Action<bool, string> check)
    {
        var meta = OptionMod();
        Option(Group(meta, "Pose"), "B")["Files"]![Intro] = "b/" + Intro;
        var (first, _) = SilentTwinMeta.Place(meta, Pose, "b/" + Pose, Twin);
        check(Option(Group(first, "Pose"), "B (no sounds)")["Description"]!.GetValue<string>() == "Same as B, with sounds and effects off.",
            "a twin option says what it is in its description");
        var source = Option(Group(first, "Pose"), "B");
        source["Files"]!["chara/common/texture/new_d.tex"] = "b/new_d.tex";
        source["Files"]!["chara/common/texture/test_d.tex"] = "b/test_d_2.tex";
        source["Manipulations"]!.AsArray().Add(new JsonObject { ["Type"] = "Atch", ["Manipulation"] = new JsonObject { ["Race"] = "Highlander" } });
        var (second, edits) = SilentTwinMeta.Place(first, Intro, "b/" + Intro, IntroTwin);
        var group = Group(second, "Pose");
        var twin = Option(group, "B (no sounds)");
        check(Names(group).SequenceEqual(["A", "B", "C", "B (no sounds)"]) && edits.Select(e => e.Kind).SequenceEqual(["map"]),
            "after B changes in Penumbra, a later save reuses B's twin option");
        check(Mapped(twin, "chara/common/texture/new_d.tex") == "b/new_d.tex" && Mapped(twin, "chara/common/texture/test_d.tex") == "b/test_d_2.tex" &&
              JsonNode.DeepEquals(twin["Manipulations"], source["Manipulations"]) && Mapped(twin, Pose) == Twin && Mapped(twin, Intro) == IntroTwin,
            "the twin option is copied from B again, keeping its twins");
    }

    private static void QueriesLeaveMetaAlone(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose);
        meta["Groups"]!.AsArray().Add(new JsonObject
        {
            ["Type"] = "Combining", ["Name"] = "Mix",
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "Left" }, new JsonObject { ["Name"] = "Right" }),
            ["Containers"] = new JsonArray(new JsonObject(), new JsonObject { ["Files"] = new JsonObject { [Intro] = Intro } }),
        });
        meta["Groups"]!.AsArray().Add(new JsonObject
        {
            ["Type"] = "Single", ["Name"] = "Pose",
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "A" }, new JsonObject { ["Name"] = "A (no sounds)" }),
        });
        var placed = SilentTwinMeta.Place(meta, Pose, Pose, Twin).Meta;
        var before = placed.DeepClone();
        _ = SilentTwinMeta.Twins(placed, Pose, Pose);
        _ = SilentTwinMeta.Twins(placed, Intro, Intro);
        _ = SilentTwinMeta.IsTwin(placed, Twin);
        _ = SilentTwinMeta.IsTwin(placed, Intro);
        check(JsonNode.DeepEquals(placed, before), "looking up twins leaves the meta as it was, options and containers without files too");
    }

    private static void TwinsOnlyInNoSounds(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        Option(Group(placed, "Sounds and effects"), "Off")["Files"]![Intro] = "old/" + Intro;
        check(SilentTwinMeta.Twins(placed, Intro, Intro).Count == 0 && SilentTwinMeta.Twins(placed, Pose, Pose).SequenceEqual([Twin]),
            "a mapping outside a no_sounds folder is no twin, so a rebake doesn't keep one in step");
    }

    private static void UnplaceTwoSources(Action<bool, string> check)
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B", "C"]));
        Option(Group(meta, "Pose"), "B")["Files"]![Pose] = Pose;
        Option(Group(meta, "Pose"), "C")["Files"]![Pose] = Pose;
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        check(Names(Group(placed, "Pose")).SequenceEqual(["A", "B", "C", "B (no sounds)", "C (no sounds)"]),
            "two options mapping the clip each get a twin option");
        var (unplaced, edits) = SilentTwinMeta.Unplace(placed, Pose, Pose);
        check(JsonNode.DeepEquals(unplaced, meta) &&
              edits.Select(e => (e.Kind, e.Option)).SequenceEqual([("unmap", "C (no sounds)"), ("option", "C (no sounds)"), ("unmap", "B (no sounds)"), ("option", "B (no sounds)")]),
            "taking the twin out drops both twin options, last first");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(unplaced, edits), placed), "undo brings both back in their order");
    }

    private static void TwinInDefaultAndOption(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B"])), Pose);
        Option(Group(meta, "Pose"), "B")["Files"]![Pose] = Pose;
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        check(Mapped(Option(Group(placed, "Sounds and effects"), "Off"), Pose) == Twin &&
              Mapped(Option(Group(placed, "Pose"), "B (no sounds)"), Pose) == Twin && edits.Count == 4,
            "a clip in the default files and in an option gets an Off mapping and a twin option");

        const string renamed = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop_2.pap";
        const string renamedTwin = SilentTwinMeta.Folder + renamed;
        placed["DefaultData"]!["Files"]![Pose] = renamed;
        Option(Group(placed, "Pose"), "B")["Files"]![Pose] = renamed;
        var (moved, movedEdits) = SilentTwinMeta.Place(placed, Pose, renamed, renamedTwin);
        check(Mapped(Option(Group(moved, "Sounds and effects"), "Off"), Pose) == renamedTwin &&
              Mapped(Option(Group(moved, "Pose"), "B (no sounds)"), Pose) == renamedTwin &&
              movedEdits.All(e => e.Kind == "map" && e.Previous == Twin && e.Relative == renamedTwin) && movedEdits.Count == 2,
            "a renamed clip moves both twin mappings to the new twin");
        check(SilentTwinMeta.Twins(moved, Pose, renamed).SequenceEqual([renamedTwin]), "both places name the same twin once");
    }

    private static void CombiningSkipped(Action<bool, string> check)
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Mix", "Combining", 0, ["Left", "Right"]));
        Group(meta, "Mix")["Containers"] = new JsonArray(new JsonObject { ["Files"] = new JsonObject { [Pose] = Pose } });
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        check(edits.Count == 0 && JsonNode.DeepEquals(placed, meta), "a clip in a Combining group gets no twin");
    }

    private static void UnplaceDropsGroup(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["None"])), Pose);
        var (placed, _) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        var (unplaced, edits) = SilentTwinMeta.Unplace(placed, Pose, Pose);
        check(JsonNode.DeepEquals(unplaced, meta) && edits.Select(e => e.Kind).SequenceEqual(["unmap", "group"]),
            "taking out the only twin drops the Sounds and effects group");

        var options = OptionMod();
        var (twinned, _) = SilentTwinMeta.Place(options, Pose, "b/" + Pose, Twin);
        var (untwinned, optionEdits) = SilentTwinMeta.Unplace(twinned, Pose, "b/" + Pose);
        check(JsonNode.DeepEquals(untwinned, options) && optionEdits.Select(e => e.Kind).SequenceEqual(["unmap", "option"]),
            "taking out an option's only twin drops its twin option");

        var both = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (two, _) = SilentTwinMeta.Place(SilentTwinMeta.Place(both, Pose, Pose, Twin).Meta, Intro, Intro, IntroTwin);
        var (one, _) = SilentTwinMeta.Unplace(two, Pose, Pose);
        check(Mapped(Option(Group(one, "Sounds and effects"), "Off"), Intro) == IntroTwin && Mapped(Option(Group(one, "Sounds and effects"), "Off"), Pose) == null,
            "the group stays while Off maps another clip's twin");

        var later = (JsonObject)placed.DeepClone();
        later["Groups"]!.AsArray().Add(new JsonObject { ["Type"] = "Multi", ["Name"] = "Extras", ["Options"] = new JsonArray() });
        var (kept, _) = SilentTwinMeta.Unplace(later, Pose, Pose);
        check(kept["Groups"]!.AsArray().Count == 3 && Option(Group(kept, "Sounds and effects"), "Off")["Files"]!.AsObject().Count == 0,
            "an emptied group with a group after it stays: Penumbra keeps settings by group position");
    }

    private static void ReverseRoundTrip(Action<bool, string> check)
    {
        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B"])), Pose);
        Option(Group(meta, "Pose"), "B")["Files"]![Pose] = Pose;
        var (placed, edits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        check(SilentTwinMeta.ReverseProblem(placed, edits) == null && JsonNode.DeepEquals(SilentTwinMeta.Reverse(placed, edits), meta),
            "undoing a placement gives back the meta from before");

        var rewritten = JsonNode.Parse(placed.ToJsonString().Replace("instant_edit/no_sounds/chara/human", "instant_edit\\\\no_sounds\\\\chara/human")
            .Replace("chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap\":", "Chara/Human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap\":"))!.AsObject();
        check(SilentTwinMeta.ReverseProblem(rewritten, edits) == null && SilentTwinMeta.Reverse(rewritten, edits)["Groups"]!.AsArray().Count == 1,
            "an undo still knows its edits after Penumbra writes the paths its own way");

        var (unplaced, unplaceEdits) = SilentTwinMeta.Unplace(placed, Pose, Pose);
        check(SilentTwinMeta.ReverseProblem(unplaced, unplaceEdits) == null &&
              JsonNode.DeepEquals(SilentTwinMeta.Reverse(unplaced, unplaceEdits), placed),
            "undoing a save that dropped the twin brings back its group, twin option and mappings");

        var (renamed, renameEdits) = SilentTwinMeta.Place(placed, Pose, Pose, SilentTwinMeta.Folder + "pose04_loop_2.pap");
        check(JsonNode.DeepEquals(SilentTwinMeta.Reverse(renamed, renameEdits), placed), "undoing a moved twin maps the old twin again");
    }

    private static void ReverseRefusesWhenNotLast(Action<bool, string> check, Action<Action, string> reject)
    {
        var (placed, edits) = SilentTwinMeta.Place(OptionMod(), Pose, "b/" + Pose, Twin);
        var later = (JsonObject)placed.DeepClone();
        Group(later, "Pose")["Options"]!.AsArray().Add(new JsonObject { ["Name"] = "D", ["Files"] = new JsonObject() });
        check(SilentTwinMeta.ReverseProblem(later, edits) == Problem, "a twin option no longer last in its group is not undone");
        reject(() => SilentTwinMeta.Reverse(later, edits), "reversing it anyway is refused");

        var meta = Default(AnimationOptionMetaFixture.ModWithGroups(), Pose, Intro);
        var (first, firstEdits) = SilentTwinMeta.Place(meta, Pose, Pose, Twin);
        var (second, _) = SilentTwinMeta.Place(first, Intro, Intro, IntroTwin);
        check(SilentTwinMeta.ReverseProblem(second, firstEdits) == null &&
              Mapped(Option(Group(SilentTwinMeta.Reverse(second, firstEdits), "Sounds and effects"), "Off"), Intro) == IntroTwin,
            "a group whose Off option maps a later clip's twin is not dropped; the undo takes only its own twin out");

        var moved = (JsonObject)first.DeepClone();
        Option(Group(moved, "Sounds and effects"), "Off")["Files"]![Pose] = "elsewhere.pap";
        check(SilentTwinMeta.ReverseProblem(moved, firstEdits) == Problem, "a twin mapping changed since is not undone");
        var appended = (JsonObject)first.DeepClone();
        appended["Groups"]!.AsArray().Add(new JsonObject { ["Type"] = "Multi", ["Name"] = "Extras", ["Options"] = new JsonArray() });
        check(SilentTwinMeta.ReverseProblem(appended, firstEdits) == Problem, "a group made by the save with a group after it stays");
    }
}
