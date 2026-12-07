using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;

/// <summary>
/// Copied faces and lip sync in the saved mod: a Single "Expressions and lip sync" group at the end whose On option maps the
/// mod's face pack, the pack a save uses, and a new pack's name.
/// </summary>
internal static class ModFacePackMetaFixture
{
    private const string PackPath = "chara/human/c0801/animation/f0002/nonresident/ie_0000abcd.pap";
    private const string OtherFolder = "chara/human/c0801/animation/f0003/nonresident/ie_0000abcd.pap";
    private const string PackRelative = ModFacePackMeta.Folder + PackPath;
    private const string Problem = "The mod changed after this save. Undo will not discard newer work.";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        PlaceMakesGroupAtEnd(check);
        PlaceTwiceNoEdits(check);
        PlaceReplacesMapping(check);
        LookalikeGetsSecond(check);
        ReverseRoundTrip(check);
        ReverseRefusesWhenNotLast(check, reject);
        PackOfFindsPack(check);
        PackOfNoneWithoutGroup(check);
        ChooseCases(check);
        ChooseReusesGroupPack(check);
        NewPackSkipsRefused(check, reject);
    }

    private static JsonObject Group(JsonObject meta, string name)
        => meta["Groups"]!.AsArray().OfType<JsonObject>().Single(g => g["Name"]!.GetValue<string>() == name);

    private static JsonObject Option(JsonObject group, string name)
        => group["Options"]!.AsArray().OfType<JsonObject>().Single(o => o["Name"]!.GetValue<string>() == name);

    private static string[] Names(JsonObject group) => [.. group["Options"]!.AsArray().Select(o => o!["Name"]!.GetValue<string>())];

    private static string? Mapped(JsonObject option, string gamePath) => option["Files"]?[gamePath]?.GetValue<string>();

    /// <summary>A mod with a Single group "Pose" whose option B maps a clip.</summary>
    private static JsonObject PoseMod()
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B"]));
        Option(Group(meta, "Pose"), "B")["Files"] = new JsonObject
        {
            ["chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap"] = "b/pose04_loop.pap",
        };
        return meta;
    }

    private static void PlaceMakesGroupAtEnd(Action<bool, string> check)
    {
        var meta = PoseMod();
        var before = meta.ToJsonString();
        var (placed, edits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative)]);
        var groups = placed["Groups"]!.AsArray();
        var group = groups[^1]!.AsObject();
        check(groups.Count == 2 && group["Name"]!.GetValue<string>() == "Expressions and lip sync" && group["Type"]!.GetValue<string>() == "Single" &&
              group["DefaultSettings"]!.GetValue<int>() == 0 && Names(group).SequenceEqual(["On", "Off"]),
            "a face pack gets a Single Expressions and lip sync group at the end, On then Off, On picked");
        check(Option(group, "On")["Priority"]!.GetValue<int>() == 0 && Option(group, "Off")["Priority"]!.GetValue<int>() == 1 &&
              Mapped(Option(group, "On"), PackPath) == PackRelative && Option(group, "Off")["Files"]!.AsObject().Count == 0,
            "On maps the pack and Off maps nothing");
        check(group["Description"]!.GetValue<string>() ==
              "Added by Instant Edit. Off plays these animations without the expressions and lip sync it copied.",
            "the group is made with the spec's Description");
        check(edits.Select(e => e.Kind).SequenceEqual(["group", "map"]) && meta.ToJsonString() == before,
            "the edits name the group made and the pack mapped, and the meta given stays as it was");

        var (two, twoEdits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative), (OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        check(Mapped(Option(Group(two, "Expressions and lip sync"), "On"), OtherFolder) == ModFacePackMeta.Folder + OtherFolder &&
              twoEdits.Count(e => e.Kind == "map") == 2,
            "every face folder's pack file is mapped in the same On option");
    }

    private static void PlaceTwiceNoEdits(Action<bool, string> check)
    {
        var (placed, _) = ModFacePackMeta.Place(PoseMod(), [(PackPath, PackRelative)]);
        var (again, edits) = ModFacePackMeta.Place(placed, [(PackPath, PackRelative)]);
        check(edits.Count == 0 && JsonNode.DeepEquals(again, placed), "placing the same pack again changes nothing");

        // Penumbra writes the paths its own way when it saves the mod.
        var rewritten = JsonNode.Parse(placed.ToJsonString().Replace("instant_edit/faces/chara", "instant_edit\\\\faces\\\\chara")
            .Replace(PackPath + "\":", PackPath.Replace("chara/human", "Chara/Human") + "\":"))!.AsObject();
        check(ModFacePackMeta.Place(rewritten, [(PackPath, PackRelative)]).Edits.Count == 0,
            "a pack Penumbra rewrote with other slashes and case is still the one mapped");
    }

    private static void PlaceReplacesMapping(Action<bool, string> check)
    {
        var (placed, _) = ModFacePackMeta.Place(PoseMod(), [(PackPath, PackRelative)]);
        const string moved = ModFacePackMeta.Folder + "f0002/ie_0000abcd_2.pap";
        var (again, edits) = ModFacePackMeta.Place(placed, [(PackPath, moved)]);
        check(edits.Count == 1 && edits[0] is { Kind: "map", Option: "On", Relative: moved, Previous: PackRelative } &&
              Mapped(Option(Group(again, "Expressions and lip sync"), "On"), PackPath) == moved,
            "a new relative for the pack is one map edit whose Previous is the old one");
        check(JsonNode.DeepEquals(ModFacePackMeta.Reverse(again, edits), placed), "undoing it maps the old file again");
    }

    private static void LookalikeGetsSecond(Action<bool, string> check)
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Expressions and lip sync", "Single", 0, ["On", "Off"]));
        var lookalikeBefore = Group(meta, "Expressions and lip sync").ToJsonString();
        var (placed, edits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative)]);
        check(placed["Groups"]!.AsArray().Count == 2 && Group(placed, "Expressions and lip sync").ToJsonString() == lookalikeBefore &&
              Mapped(Option(Group(placed, "Expressions and lip sync 2"), "On"), PackPath) == PackRelative &&
              edits.Select(e => (e.Kind, e.Group)).SequenceEqual([("group", "Expressions and lip sync 2"), ("map", "Expressions and lip sync 2")]),
            "the mod's own Expressions and lip sync group stays untouched: ours is Expressions and lip sync 2");
        check(ModFacePackMeta.PackOf(meta) == null && ModFacePackMeta.PackOf(placed) == "ie_0000abcd",
            "only our group's pack counts");
        var (reused, reusedEdits) = ModFacePackMeta.Place(placed, [(OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        check(reused["Groups"]!.AsArray().Count == 2 && reusedEdits.Select(e => e.Kind).SequenceEqual(["map"]),
            "a later save finds Expressions and lip sync 2 past the look-alike");
    }

    private static void ReverseRoundTrip(Action<bool, string> check)
    {
        var meta = PoseMod();
        var (placed, edits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative), (OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        check(ModFacePackMeta.ReverseProblem(placed, edits) == null && JsonNode.DeepEquals(ModFacePackMeta.Reverse(placed, edits), meta),
            "undoing a placement gives back the meta from before");

        var rewritten = JsonNode.Parse(placed.ToJsonString().Replace("instant_edit/faces/chara", "instant_edit\\\\faces\\\\chara"))!.AsObject();
        check(ModFacePackMeta.ReverseProblem(rewritten, edits) == null && ModFacePackMeta.Reverse(rewritten, edits)["Groups"]!.AsArray().Count == 1,
            "an undo still knows its edits after Penumbra writes the paths its own way");

        // Penumbra 1.7 writes no Groups key for a mod without groups.
        var bare = new JsonObject
        {
            ["FileVersion"] = 4, ["Name"] = "Dance Pack",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { ["chara/human/c0801/animation/a0001/bt_common/emote/dance.pap"] = "dance.pap" } },
        };
        var (fromBare, bareEdits) = ModFacePackMeta.Place(bare, [(PackPath, PackRelative)]);
        check(bareEdits.Select(e => e.Kind).SequenceEqual(["groups", "group", "map"]) &&
              JsonNode.DeepEquals(ModFacePackMeta.Reverse(fromBare, bareEdits), bare),
            "a mod without a Groups key gets one, and undo takes the group and the key out again");

        var (later, laterEdits) = ModFacePackMeta.Place(fromBare, [(OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        var laterUndone = ModFacePackMeta.Reverse(later, laterEdits);
        check(JsonNode.DeepEquals(laterUndone, fromBare) && JsonNode.DeepEquals(ModFacePackMeta.Reverse(laterUndone, bareEdits), bare),
            "undoing a later save keeps the group and the key; undoing the first then takes both out");

        var (first, firstEdits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative)]);
        var (second, secondEdits) = ModFacePackMeta.Place(first, [(OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        var firstUndone = ModFacePackMeta.Reverse(second, firstEdits);
        check(Mapped(Option(Group(firstUndone, "Expressions and lip sync"), "On"), OtherFolder) == ModFacePackMeta.Folder + OtherFolder &&
              Mapped(Option(Group(firstUndone, "Expressions and lip sync"), "On"), PackPath) == null,
            "undoing the save that made the group first leaves it with the later save's pack");
        check(JsonNode.DeepEquals(ModFacePackMeta.Reverse(firstUndone, secondEdits), meta), "undoing the later save then takes the group out");
    }

    private static void ReverseRefusesWhenNotLast(Action<bool, string> check, Action<Action, string> reject)
    {
        var meta = PoseMod();
        var (placed, edits) = ModFacePackMeta.Place(meta, [(PackPath, PackRelative)]);
        var later = (JsonObject)placed.DeepClone();
        later["Groups"]!.AsArray().Add(new JsonObject { ["Type"] = "Multi", ["Name"] = "Extras", ["Options"] = new JsonArray() });
        var laterBefore = later.ToJsonString();
        check(ModFacePackMeta.ReverseProblem(later, edits) == Problem && later.ToJsonString() == laterBefore,
            "a group added after ours refuses the undo and leaves the meta as it was");
        reject(() => ModFacePackMeta.Reverse(later, edits), "reversing it anyway is refused");

        var moved = (JsonObject)placed.DeepClone();
        Option(Group(moved, "Expressions and lip sync"), "On")["Files"]![PackPath] = "elsewhere.pap";
        check(ModFacePackMeta.ReverseProblem(moved, edits) == Problem, "a pack mapping changed since is not undone");

        var deleted = (JsonObject)placed.DeepClone();
        deleted["Groups"]!.AsArray().RemoveAt(1);
        check(ModFacePackMeta.ReverseProblem(deleted, edits) == null && JsonNode.DeepEquals(ModFacePackMeta.Reverse(deleted, edits), meta),
            "with our group taken out by hand, undo has nothing left to take out");
    }

    private static void PackOfFindsPack(Action<bool, string> check)
    {
        var (placed, _) = ModFacePackMeta.Place(PoseMod(), [(PackPath, PackRelative), (OtherFolder, ModFacePackMeta.Folder + OtherFolder)]);
        check(ModFacePackMeta.PackOf(placed) == "ie_0000abcd", "the pack is read from the On option's nonresident PAP");
        var files = ModFacePackMeta.PackFiles(placed);
        check(files.Count == 2 && files[PackPath] == PackRelative && files[OtherFolder.ToUpperInvariant()] == ModFacePackMeta.Folder + OtherFolder,
            "the pack's files are listed by game path");
        var upper = JsonNode.Parse(placed.ToJsonString().Replace(PackPath + "\":", PackPath.Replace("/", "\\\\").Replace("chara", "Chara") + "\":"))!.AsObject();
        check(ModFacePackMeta.PackOf(upper) == "ie_0000abcd", "a pack path Penumbra rewrote is still read");
    }

    private static void PackOfNoneWithoutGroup(Action<bool, string> check)
    {
        check(ModFacePackMeta.PackOf(PoseMod()) == null && ModFacePackMeta.PackFiles(PoseMod()).Count == 0,
            "a mod without our group has no pack");
        var other = PoseMod();
        Option(Group(other, "Pose"), "B")["Files"]![PackPath] = "b/face.pap";
        check(ModFacePackMeta.PackOf(other) == null, "a face pack the mod maps outside our group is not ours");
    }

    private static void ChooseCases(Action<bool, string> check)
    {
        var drawn = 0;
        string Fresh() { drawn++; return "ie_00000fff"; }
        var (placed, _) = ModFacePackMeta.Place(PoseMod(), [(PackPath, PackRelative)]);

        check(ModFacePackMeta.Choose(AnimationDestination.InPlace, placed, "own_pack", true, Fresh) == ("own_pack", true) && drawn == 0,
            "in place, the mod's own pack is written over");
        check(ModFacePackMeta.Choose(AnimationDestination.InPlace, placed, "own_pack", false, Fresh) == ("ie_0000abcd", false) &&
              ModFacePackMeta.Choose(AnimationDestination.InPlace, PoseMod(), "own_pack", false, Fresh) == ("ie_00000fff", false) && drawn == 1,
            "in place without the mod's own pack, our group's pack, else a new one");
        check(ModFacePackMeta.Choose(AnimationDestination.InPlace, placed, null, true, Fresh) == ("ie_0000abcd", false) && drawn == 1,
            "a timeline without a pack never counts as the mod's own");
        check(ModFacePackMeta.Choose(AnimationDestination.NewOption, placed, "own_pack", true, Fresh) == ("ie_0000abcd", false) &&
              ModFacePackMeta.Choose(AnimationDestination.NewOption, PoseMod(), "own_pack", true, Fresh) == ("ie_00000fff", false) && drawn == 2,
            "a new option never uses the mod's own pack: our group's pack, else a new one");
        check(ModFacePackMeta.Choose(AnimationDestination.NewMod, null, "own_pack", true, Fresh) == ("ie_00000fff", false) && drawn == 3,
            "a new mod gets a new pack");
        check(ModFacePackMeta.Choose(AnimationDestination.NewMod, placed, null, false, Fresh) == ("ie_0000abcd", false) && drawn == 3,
            "a later row of the same new mod reuses its group's pack");
    }

    private static void ChooseReusesGroupPack(Action<bool, string> check)
    {
        var (placed, _) = ModFacePackMeta.Place(PoseMod(), [(PackPath, PackRelative)]);
        check(ModFacePackMeta.Choose(AnimationDestination.NewOption, placed, null, false, () => throw new InvalidOperationException()) == ("ie_0000abcd", false),
            "a mod with our group reuses its pack without drawing a new one");
    }

    private static void NewPackSkipsRefused(Action<bool, string> check, Action<Action, string> reject)
    {
        uint next = 0;
        check(ModFacePackMeta.NewPack(pack => pack == "ie_00000001", () => ++next) == "ie_00000002" && next == 2,
            "a refused pack name is drawn again");
        check(ModFacePackMeta.NewPack(_ => false, () => 0xABCDEF12) == "ie_abcdef12", "a pack name is ie_ and 8 lowercase hex");
        var draws = 0;
        reject(() => ModFacePackMeta.NewPack(_ => true, () => (uint)++draws), "a name refused every time is given up on");
        check(draws == 32, "it is given up on after 32 draws");
    }
}
