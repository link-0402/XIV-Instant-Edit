using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;

/// <summary>
/// Saving an edit for every race: which files the races load, what a save does with each, the standard
/// each copy is built on and the layers it keeps.
/// </summary>
internal static class RaceCopiesFixture
{
    private const string ModRoot = @"C:\mods\Test Mod";

    private static string Path(int race, string name = "emote/lent") => $"chara/human/c{race:D4}/animation/a0001/bt_common/{name}.pap";

    private static AnimationResource Resource(string gamePath, string relative, string mod = "Test Mod") =>
        new(gamePath, $@"C:\mods\{mod}\{relative.Replace('/', '\\')}", "hash", mod, $@"C:\mods\{mod}", relative);

    private static SkeletonDescription Rig(string fingerprint, params string[] names) => new("skeleton", fingerprint,
        [.. names.Select((name, i) => new SkeletonBone(name, (short)(i == 0 ? -1 : 0), 0, new(Vector3.Zero, Quaternion.Identity, Vector3.One)))], [], [], []);

    private static readonly BoneTransform Rest = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private static MotionLayer Layer(MotionLayerKind kind, ImmutableArray<string> bones = default, ImmutableArray<MotionKey> keys = default, ImmutableArray<MotionPin> pins = default) =>
        new("m1", kind, "Test", 0, 10, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, bones, keys, Pins: pins);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Files(check);
        Classification(check);
        OptionFiles(check);
        SharedRoleFile(check, reject);
        Plans(check, reject);
        Standards(check);
        Layers(check);
        Reasons(check);
        Requests(check);
    }

    private static void Requests(Action<bool, string> check)
    {
        var rig = Rig("target", "n_root", "n_hara", "j_kosi");
        var target = new StandardSkeleton(SkeletonStandard.Ivcs, rig, "ivcs");
        var clip = new AnimationClip(Path(101), "lent", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("a", 7, 1, Guid.NewGuid(), "Test", "Lent", clip, null, [Path(101)], [], DateTime.UtcNow, true);
        var layer = Layer(MotionLayerKind.Offset, ["j_kosi", "iv_a"], [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", Rest).Add("iv_a", Rest))]);
        var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline,
            RepairTarget: SkeletonStandard.Vanilla, Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));

        var other = RaceCopies.CopyRequest(request, new(Path(1101), 1101, [], RaceFileAction.Rebuild, target));
        check(other is { RepairTarget: SkeletonStandard.Ivcs, RepairModel: "c1101" } && other.RepairSkeleton == rig && AnimationBakeRules.Repairs(other),
            "a copy for another race repairs onto that race's standard and names its race");
        check(other.Timeline!.Motion.Single().Bones.SequenceEqual(["j_kosi"]), "a copy keeps only the layers' bones its skeleton has");
        check(request.Timeline!.Motion.Single().Bones.Length == 2, "the edited file's own layers stay as they are");
        var repair = RaceCopies.CopyRequest(request, new(Path(101), 101, [], RaceFileAction.Rebuild, target));
        check(repair is { RepairTarget: SkeletonStandard.Ivcs, RepairModel: "c0101" } && repair.RepairSkeleton == rig,
            "a repaired copy of the header's race still names its race, or its header would take the character's");
        var own = RaceCopies.CopyRequest(request, new(Path(801), 801, [], RaceFileAction.Rebuild));
        check(own is { RepairTarget: null, RepairModel: null, RepairSkeleton: null } && !AnimationBakeRules.Repairs(own) && own.Timeline!.Motion.Single().Bones.Length == 2,
            "a file staying on its own skeleton has nothing to rebuild and keeps every layer");

        check(RaceCopies.HeaderDiffers(Path(801), "c0101") && !RaceCopies.HeaderDiffers(Path(801), "c0801") && !RaceCopies.HeaderDiffers(Path(801), null),
            "a file's header differs from its path only when it names another human race");
        var editedRow = new RaceFile(Path(101), 101, [], RaceFileAction.Edited, target);
        check(RaceCopies.EditedRebuilds(new(Path(801), 801, [], RaceFileAction.Edited, target), null, "c0101", "c0801"), "a header naming another race rebuilds the edited file");
        check(RaceCopies.EditedRebuilds(editedRow, SkeletonStandard.Ivcs, "c0101", "c0801"), "a repair on another race's character rebuilds it for its path's race");
        check(!RaceCopies.EditedRebuilds(editedRow, SkeletonStandard.Ivcs, "c0101", "c0101"), "a repair on its own race's character stays as the Skeleton choice says");
        check(!RaceCopies.EditedRebuilds(editedRow with { Target = null }, null, "c0101", "c0801"), "a file with nothing to build on isn't rebuilt");
        check(!RaceCopies.EditedRebuilds(editedRow, null, null, "c0801"), "a header naming no human race isn't rebuilt");

        var offLayer = Layer(MotionLayerKind.Offset, ["iv_off"]) with { Enabled = false };
        var moved = RaceCopies.MovedBones(["j_kosi", "gone"], [layer, offLayer, Layer(MotionLayerKind.Pin, pins: [new MotionPin("j_te_r")]),
            Layer(MotionLayerKind.Link) with { Link = new MotionLink("j_te_l", null, "j_te_l", "clip", 0) }], ["gone"]);
        check(moved.SequenceEqual(["iv_a", "j_kosi", "j_te_l", "j_te_r"]),
            "a copy's standard has to hold the bones the turned-on layers name too, less the bones left out");
        var ivcsTarget = new StandardSkeleton(SkeletonStandard.Ivcs, Rig("i", "n_root", "j_kosi", "iv_a"), "ivcs");
        var vanillaTarget = new StandardSkeleton(SkeletonStandard.Vanilla, Rig("v", "n_root", "j_kosi"), "game");
        check(RaceCopies.PickStandard([vanillaTarget, ivcsTarget], RaceCopies.MovedBones(["j_kosi"], [layer], []), null) == (ivcsTarget, 0),
            "a layer on an IVCS bone picks the IVCS standard, though the clip itself moves only game bones");

        RaceFile File(int race, RaceFileAction action, bool inMod) => new(Path(race), (ushort)race, [], action, InEditedMod: inMod);
        var plan = new RaceCopyPlan([File(101, RaceFileAction.Edited, true), File(1101, RaceFileAction.Rebuild, true), File(801, RaceFileAction.Rebuild, false),
            File(901, RaceFileAction.Kept, true), File(1501, RaceFileAction.Kept, false), File(1701, RaceFileAction.Skipped, false)]);
        check(RaceCopies.CopyPaths(plan).SequenceEqual([Path(1101), Path(801)]), "the save lists only the files it writes a copy to");
        check(RaceCopies.ManifestPaths(plan, AnimationDestination.InPlace).SequenceEqual([Path(1101)]), "in place, only a copy taking over a path the mod maps is read and rechecked");
        check(RaceCopies.ManifestPaths(plan, AnimationDestination.NewMod).SequenceEqual([Path(901)]), "a new mod carries only the edited mod's own other files");

        var rows = new RaceCopyPlan([new(Path(101), 101, [101, 301, 501, 701, 801], RaceFileAction.Edited), new(Path(1101), 1101, [1101, 1201], RaceFileAction.Rebuild, target, 2),
            new(Path(801), 801, [801], RaceFileAction.Rebuild, target, 1), new(Path(901), 901, [901], RaceFileAction.Kept), new(Path(1701), 1701, [1701], RaceFileAction.Skipped)]);
        var lines = RaceCopies.TooltipLines(rows).ToArray();
        check(lines.Length == 6 && RaceCopies.TooltipLines(null).Count() == 1, "the tooltip has a line for what it does and one per file");
        check(lines[1].Contains("Midlander (Male)", StringComparison.Ordinal) && lines[1].Contains("1 more", StringComparison.Ordinal) && !lines[1].Contains("Midlander (Male).", StringComparison.Ordinal),
            "a file's line names its race, shortens a long list of others and doesn't repeat itself");
        check(lines[2].Contains("Lalafell (Female)", StringComparison.Ordinal) && lines[2].Contains('2') && lines[3].Contains('1') && !lines[3].Contains("bones", StringComparison.Ordinal),
            "a copy's line names who shares it and counts the bones left out");
        check(RaceCopies.PickLabel(rows.Files[0]) == "Midlander (Male) +4" && RaceCopies.PickLabel(rows.Files[2]) == "Miqo'te (Female)",
            "a picker row counts the other races that play its file");
        var pickTip = RaceCopies.PickTooltip(rows.Files[0], true).Split('\n');
        check(pickTip.Count(line => line.Contains(" (", StringComparison.Ordinal)) == 4 && !pickTip.Any(line => line.Contains("more", StringComparison.Ordinal)) &&
              RaceCopies.PickTooltip(rows.Files[2], false) == RaceCopies.SkippedLine(rows.Files[2]),
            "a picker row's tooltip names every other race that plays its file");
        check(lines.All(line => !line.Contains('…') && !line.Contains("...", StringComparison.Ordinal)), "no line has an ellipsis the game font can't draw");
        check(RaceCopies.CountLabel(rows) == "5 files" && RaceCopies.CountLabel(new([rows.Files[0]])) == "1 file", "the count beside the switch");
        var picked = RaceCopies.Without(rows, new HashSet<ushort> { 801, 101, 901 });
        check(picked.Files.Select(file => file.Race).SequenceEqual<ushort>([101, 1101, 901, 1701]) && ReferenceEquals(RaceCopies.Without(rows, null), rows) &&
              ReferenceEquals(RaceCopies.Without(rows, new HashSet<ushort>()), rows), "unticked races lose their copies; the edited file and the mod's own files stay");
        var oldCopy = rows.Files[1] with { InEditedMod = true, OldCopy = true };
        check(RaceCopies.KeepsOldCopy(oldCopy) && !RaceCopies.KeepsOldCopy(rows.Files[1]) && !RaceCopies.KeepsOldCopy(rows.Files[3] with { OldCopy = true }) &&
              RaceCopies.SkippedLine(oldCopy) != RaceCopies.SkippedLine(rows.Files[1]),
            "an unticked race that has a copy from an earlier save says the copy stays");
        var copied = new RaceCopyPlan([.. rows.Files.Select(file => file.Action == RaceFileAction.Rebuild ? file with { OldCopy = true } : file)]);
        var newRace = rows.Files.First(file => file.Action == RaceFileAction.Rebuild).Race;
        var oneNew = new RaceCopyPlan([.. copied.Files.Select(file => file.Race == newRace ? file with { OldCopy = false } : file)]);
        check(RaceCopies.AddsCopies(rows) && !RaceCopies.AddsCopies(copied) && RaceCopies.AddsCopies(oneNew) &&
              !RaceCopies.AddsCopies(RaceCopies.Without(oneNew, new HashSet<ushort> { newRace })) &&
              !RaceCopies.AddsCopies(new([.. rows.Files.Where(file => file.Action != RaceFileAction.Rebuild)])),
            "an unedited clip saves for every race only while a race has no copy yet");

        var link = Layer(MotionLayerKind.Link) with { Link = new MotionLink("n_root", null, "n_root", "clip", 0) };
        check(RaceCopies.LayersFor([link], rig).IsEmpty, "a layer whose bones all exist but which the skeleton can't hold goes");
    }

    /// <summary>c0801 plays c0101's file, c0201 plays c0801's; c1101 has its own.</summary>
    private static PapLoadTable Table()
    {
        PapLoadTableFixture.Remap Own(uint race) => new(race, 1, 0);
        return new(PapLoadTableFixture.Table(["bt_common"], [(0, "emote/lent"), (0, "emote/own"), (0, "emote/c"), (0, "emote/d")],
            [new(801, 1, 0, [0]), new(201, 1, 1, [0]), new(101, 1, 2, [])],
            [new(101, 1, 0), Own(801), Own(801), Own(801), new(801, 1, 0), Own(201), Own(201), Own(201)]));
    }

    private static void Files(Action<bool, string> check)
    {
        var table = Table();
        ushort[] races = [101, 201, 801, 1101];
        var files = table.Files(Path(101), races);
        check(files.Length == 3 && files[0].Path == Path(101) && files[0].PlayedBy.SequenceEqual<ushort>([101, 801]) &&
              files[1].Path == Path(801) && files[1].PlayedBy.SequenceEqual<ushort>([201]) &&
              files[2].Path == Path(1101) && files[2].PlayedBy.SequenceEqual<ushort>([1101]),
            "each race's file, once, with the races that load it");
        check(table.Files(Path(1101), races).Select(f => f.Path).SequenceEqual(files.Select(f => f.Path)),
            "the files are the same from any race's path");
        check(table.Files(Path(101, "emote/own"), races).Length == 4, "a race the table leaves alone loads its own path");
        check(table.Files("chara/monster/m0001/animation/a0001/bt_common/emote/lent.pap", races).IsEmpty, "a path outside the human layout has no files");
        check(RaceCopies.Races.Count == 16 && !RaceCopies.Races.Contains((ushort)1101) && !RaceCopies.Races.Contains((ushort)1201),
            "a save makes no copies for Lalafell");
    }

    private static void Classification(Action<bool, string> check)
    {
        var edited = Resource(Path(101), "files/edit.pap");
        RaceFileAction? At(AnimationResource? given, bool maps = false, bool gives = false) => RaceCopies.Classify(new(given, maps, gives));
        check(At(edited with { GamePath = Path(1101) }, true, true) == RaceFileAction.Rebuild, "the option's same file at another race's path is this edit");
        check(At(Resource(Path(1101), "instant_edit/races/chara/human/c1101/lent_x.pap"), true, true) == RaceFileAction.Rebuild, "an earlier copy is rebuilt");
        check(At(Resource(Path(1101), @"instant_edit\races\chara\human\c1101\lent_x.pap"), true, true) == RaceFileAction.Rebuild, "an earlier copy is found whichever separators the mod used");
        check(At(Resource(Path(1101), "files/lala.pap"), true, true) == RaceFileAction.Rebuild, "the option's own other file is rebuilt: every race of a role plays the edit");
        check(At(Resource(Path(1101), "instant_edit/sound.pap"), true, true) == RaceFileAction.Rebuild, "any file the option gives is rebuilt, copy or not");
        check(At(new(Path(1101), @"C:\game\lent.pap", "hash")) == RaceFileAction.Rebuild, "a path the game gives gets a copy");
        check(At(Resource(Path(1101), "files/other.pap", "Other Mod")) == RaceFileAction.Rebuild, "a path another mod gives gets a copy, and priority decides");
        check(At(Resource(Path(1101), "files/other.pap", "Other Mod"), true) == RaceFileAction.Kept, "a path another mod outranks this one at stays");
        check(At(new(Path(1101), @"C:\game\lent.pap", "hash"), true) == RaceFileAction.Kept, "a path the option maps stays, whatever gives it now");
        check(At(null) == null, "a path nothing gives is left out");
        check(At(null, true) == RaceFileAction.Kept, "a path only the option maps stays");
        check(At(Resource(Path(1101), "m/lala.pap")) == RaceFileAction.Rebuild, "another option's file, such as another role's, gets a copy in this option");
        check(At(Resource(Path(1101), "instant_edit/races/chara/human/c1101/lent_m.pap")) == RaceFileAction.Rebuild, "another option's earlier copy is no copy of this edit, and gets one");
        check(At(Resource(Path(1101), "m/lala.pap"), true) == RaceFileAction.Kept, "a path the option maps that another option outranks it at stays");
        check(At(new(Path(1101), @"C:\game\lent.pap", "hash")) == RaceFileAction.Rebuild, "a path only an option that's off maps gets a copy");
    }

    /// <summary>A mod with one option per role, both mapping the same race paths: each role's option sees only its own files.</summary>
    private static void OptionFiles(Action<bool, string> check)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ie-race-options-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            System.Text.Json.Nodes.JsonObject Option(string name, params string[] races) => new()
            {
                ["Name"] = name,
                ["Files"] = new System.Text.Json.Nodes.JsonObject(races.Select(race =>
                    KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(Path(int.Parse(race)), $@"{name}\c{race}.pap"))),
            };
            var meta = new System.Text.Json.Nodes.JsonObject
            {
                ["FileVersion"] = 4,
                ["DefaultData"] = new System.Text.Json.Nodes.JsonObject { ["Files"] = new System.Text.Json.Nodes.JsonObject { [Path(1601)] = "shared/c1601.pap" } },
                ["Groups"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["Type"] = "Multi",
                    ["Options"] = new System.Text.Json.Nodes.JsonArray(Option("Giving", "0101", "0901"), Option("Receiving", "0801", "1001", "0101")),
                }),
            };
            File.WriteAllText(System.IO.Path.Combine(root, "meta.json"), meta.ToJsonString());
            var receiving = InstantEdit.Services.PenumbraMods.ModMetadata.OptionMappedFiles;
            check(receiving(root, Path(801), "Receiving/c0801.pap", Path(1001)).SequenceEqual(["Receiving/c1001.pap"]) &&
                  receiving(root, Path(801), "Receiving/c0801.pap", Path(901)).Count == 0 &&
                  receiving(root, Path(801), "Receiving/c0801.pap", Path(101)).SequenceEqual(["Receiving/c0101.pap"]),
                "an option sees the race files it maps itself, not another role's");
            check(receiving(root, Path(101), "Giving/c0101.pap", Path(801)).Count == 0 && receiving(root, Path(101), "Giving/c0101.pap", Path(1601)).Count == 0,
                "a path only the other role's option or the mod's default files map isn't the option's own");

            // A meta.json that can't be read refuses the plan rather than reading as no files of the option's own.
            var edited = new AnimationResource(Path(801), System.IO.Path.Combine(root, "Receiving", "c0801.pap"), "hash", "Test Mod", root, "Receiving/c0801.pap");
            check(AnimationEditService.OptionMappedFiles(edited, Path(1001)).SequenceEqual(["Receiving/c1001.pap"]) &&
                  AnimationEditService.OptionMappedFiles(new AnimationResource(Path(801), "chara/lent.pap", "hash"), Path(1001)).Count == 0,
                "the plan reads the option's files from meta.json, and none for a file outside a mod");
            File.WriteAllText(System.IO.Path.Combine(root, "meta.json"), "{");
            string? refused = null;
            try { AnimationEditService.OptionMappedFiles(edited, Path(1001)); }
            catch (InvalidDataException e) { refused = e.Message; }
            check(refused == AnimationEditService.OptionFilesUnread, $"a meta.json that can't be read refuses the plan ({refused ?? "no refusal"})");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// A partner mod: each role (option) maps its own male file and both share one female file, which the default files map too. Role 1's
    /// copy for the female path is renamed in Role 1 only: Role 2 and the default files keep the shared file, so it isn't deleted.
    /// </summary>
    private static void SharedRoleFile(Action<bool, string> check, Action<Action, string> reject)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ie-race-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            System.Text.Json.Nodes.JsonObject Role(string name) => new()
            {
                ["Name"] = name,
                ["Files"] = new System.Text.Json.Nodes.JsonObject { [Path(101)] = $"{name}/male.pap", [Path(201)] = "shared/female.pap" },
            };
            System.Text.Json.Nodes.JsonObject Meta() => new()
            {
                ["FileVersion"] = 4,
                ["DefaultData"] = new System.Text.Json.Nodes.JsonObject { ["Files"] = new System.Text.Json.Nodes.JsonObject { [Path(201)] = "shared/female.pap" } },
                ["Groups"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["Type"] = "Single",
                    ["Options"] = new System.Text.Json.Nodes.JsonArray(Role("Role 1"), Role("Role 2")),
                }),
            };
            var metaPath = System.IO.Path.Combine(root, "meta.json");
            string? At(int option, int race)
            {
                var meta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(metaPath))!;
                var container = option < 0 ? meta["DefaultData"] : meta["Groups"]![0]!["Options"]![option];
                return container?["Files"]?[Path(race)]?.GetValue<string>();
            }
            bool rename(string modRoot, string gamePath, string from, string to, (string GamePath, IReadOnlyCollection<string> Files)? owner = null) =>
                InstantEdit.Services.PenumbraMods.ModMetadata.RenameAnimationFileMapping(modRoot, gamePath, from, to, owner);
            const string copy = RaceCopies.Folder + "chara/human/c0201/animation/a0001/bt_common/emote/lent.ie0011aabb.pap";

            File.WriteAllText(metaPath, Meta().ToJsonString());
            check(InstantEdit.Services.PenumbraMods.ModMetadata.OptionMappedFiles(root, Path(101), "Role 1/male.pap", Path(201)).SequenceEqual(["shared/female.pap"]),
                "the shared female file is Role 1's own, so its All races save rebuilds it");
            var kept = rename(root, Path(201), "shared/female.pap", copy, (Path(101), ["Role 1/male.pap"]));
            check(At(0, 201) == copy && At(1, 201) == "shared/female.pap" && At(-1, 201) == "shared/female.pap" && kept,
                "a copy renamed in its option goes only into that option: the other role and the default files keep the shared file, which stays");

            // The edited file may be renamed first: its option is found by its new name too.
            File.WriteAllText(metaPath, Meta().ToJsonString());
            rename(root, Path(101), "Role 1/male.pap", "Role 1/male.ie01.pap");
            rename(root, Path(201), "shared/female.pap", copy, (Path(101), ["Role 1/male.pap", "Role 1/male.ie01.pap"]));
            check(At(0, 201) == copy && At(1, 201) == "shared/female.pap" && At(1, 101) == "Role 2/male.pap",
                "after the edited file's own rename, its option still takes the copy alone");

            File.WriteAllText(metaPath, Meta().ToJsonString());
            reject(() => rename(root, Path(201), "shared/female.pap", copy, (Path(101), ["Role 3/male.pap"])),
                "a copy whose option maps the file nowhere is refused, not renamed in another option");
            var everywhere = rename(root, Path(201), "shared/female.pap", copy);
            check(At(0, 201) == copy && At(1, 201) == copy && At(-1, 201) == copy && !everywhere,
                "without an option every mapping of the file is renamed, as an edited file's is");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void Plans(Action<bool, string> check, Action<Action, string> reject)
    {
        var edited = Resource(Path(101), "files/edit.pap");
        var vanilla = new StandardSkeleton(SkeletonStandard.Vanilla, Rig("v", "n_root", "j_kosi"), "game");
        ImmutableArray<ushort> Who(params ushort[] races) => [.. races];
        (string, ImmutableArray<ushort>)[] files =
        [
            (Path(1101), Who(1101, 1201)), (Path(101), Who(101, 801)), (Path(801), Who(201)), (Path(901), Who(901)), (Path(1501), Who(1501)), (Path(1701), Who(1701)),
        ];
        RaceFileSource Source(string path) => path == Path(901) ? new(Resource(path, "files/own.pap"), true, true)
            : path == Path(1701) ? new(null) : new(new(path, @"C:\game\lent.pap", "hash"));
        ImmutableArray<StandardSkeleton> Standards(ushort race) => race == 1501 ? [] : [vanilla];
        var plan = RaceCopies.Plan(files, edited, "c0101", Source, Standards, ["j_kosi", "iv_ko_c_l"], null);

        check(plan.Files[0] is { Action: RaceFileAction.Edited, Race: 101, Target: null } first && first.PlayedBy.SequenceEqual<ushort>([101, 801]),
            "the edited file comes first and, of its header's race, stays on its own skeleton");
        var rows = plan.Files.ToDictionary(file => file.GamePath);
        check(rows[Path(1101)] is { Action: RaceFileAction.Rebuild, Race: 1101, BonesLeftOut: 1 } lala && lala.Target == vanilla && lala.PlayedBy.Length == 2,
            "a copy is built for the race in its path, counting the bones its standard lacks");
        check(rows[Path(801)] is { Action: RaceFileAction.Rebuild, Race: 801 } borrowed && borrowed.PlayedBy.SequenceEqual<ushort>([201]),
            "a file no player of which is its own race is still built for its path's race");
        check(rows[Path(901)] is { Action: RaceFileAction.Rebuild, InEditedMod: true, OldCopy: false } own && own.Target == vanilla,
            "the option's own file is rebuilt for its race in place, and isn't an earlier copy");
        check(RaceCopies.ManifestPaths(plan, AnimationDestination.InPlace).Contains(Path(901)) && !RaceCopies.ManifestPaths(plan, AnimationDestination.NewMod).Contains(Path(901)),
            "in place the option's own file goes through the rename route; a new mod gets a rebuilt copy instead of the old file");
        check(rows[Path(1501)].Action == RaceFileAction.Skipped, "a race with no skeleton is skipped");
        check(!rows.ContainsKey(Path(1701)), "a path nothing gives isn't in the plan");

        var other = RaceCopies.Plan(files, edited, "c0801", Source, Standards, ["j_kosi"], null);
        check(other.Files[0] is { Action: RaceFileAction.Edited, Target: not null, BonesLeftOut: 0 }, "an edited file whose header names another race than its path is built for its path's race");
        check(other.Files.Single(file => file.GamePath == Path(801)) is { Action: RaceFileAction.Rebuild, Target: null }, "a copy of the header's race stays on its own skeleton");
        var repaired = RaceCopies.Plan(files, edited, "c0101", Source, Standards, ["j_kosi"], SkeletonStandard.Vanilla);
        check(repaired.Files[0].Target == vanilla, "a repair applies to the edited file too");
        var noFile = RaceCopies.Plan([(Path(1101), Who(1101))], edited, "c0101", Source, Standards, [], null);
        check(noFile.Files[0] is { Action: RaceFileAction.Edited, PlayedBy.IsEmpty: true } && noFile.Files.Length == 2, "the edited file stays in the plan even when no race's request reaches it");
        var withCopy = RaceCopies.Plan(files, edited, "c0101",
            path => path == Path(1101) ? new RaceFileSource(Resource(path, RaceCopies.Folder + "c1101.pap"), true, true) : Source(path), Standards, ["j_kosi"], null);
        check(withCopy.Files.Single(file => file.GamePath == Path(1101)) is { Action: RaceFileAction.Rebuild, OldCopy: true, InEditedMod: true } &&
              !withCopy.Files.Single(file => file.GamePath == Path(801)).OldCopy, "a race whose path gives a copy from an earlier save is marked");
        var roles = RaceCopies.Plan(files, edited, "c0101", path => path == Path(901) ? new(Resource(path, "m/own.pap")) : Source(path), Standards, ["j_kosi"], null);
        check(roles.Files.Single(file => file.GamePath == Path(901)) is { Action: RaceFileAction.Rebuild, InEditedMod: false, OldCopy: false },
            "a path another option of the mod gives gets a copy added to this option, leaving that option's file as it is");
        check(RaceCopies.ManifestPaths(roles, AnimationDestination.NewOption).IsEmpty && !RaceCopies.ManifestPaths(roles, AnimationDestination.InPlace).Contains(Path(901)),
            "another option's file neither comes along to a new mod nor is renamed in place");
        reject(() => RaceCopies.Plan([], edited with { GamePath = "chara/test.pap" }, null, Source, Standards, [], null), "a file that names no race is refused");
    }

    private static void Standards(Action<bool, string> check)
    {
        var vanilla = new StandardSkeleton(SkeletonStandard.Vanilla, Rig("v", "n_root", "j_kosi"), "game");
        var ivcs = new StandardSkeleton(SkeletonStandard.Ivcs, Rig("i", "n_root", "j_kosi", "iv_a"), "ivcs");
        var yas = new StandardSkeleton(SkeletonStandard.IvcsYas, Rig("y", "n_root", "j_kosi", "iv_a", "ya_a"), "yas");
        ImmutableArray<StandardSkeleton> all = [yas, vanilla, ivcs];
        check(RaceCopies.PickStandard(all, ["j_kosi"], null) == (vanilla, 0), "keep: the smallest holding every bone");
        check(RaceCopies.PickStandard(all, ["iv_a"], null) == (ivcs, 0), "keep: a larger one when the smaller lacks a bone");
        check(RaceCopies.PickStandard(all, ["ya_a", "other", "another"], null) == (yas, 2), "keep: the largest there is when none holds them all, counting what it lacks");
        check(RaceCopies.PickStandard(all, ["iv_a"], SkeletonStandard.Vanilla) == (vanilla, 1), "repair: the chosen standard, even when it lacks bones");
        check(RaceCopies.PickStandard([vanilla, ivcs], [], SkeletonStandard.IvcsYas) == (ivcs, 0), "repair: the largest below it when the race hasn't got it");
        check(RaceCopies.PickStandard([], ["j_kosi"], null) == (null, 0), "no standard at all");
    }

    private static void Layers(Action<bool, string> check)
    {
        var rig = Rig("r", "n_root", "n_hara", "j_kosi");
        MotionKey Key(params string[] bones) => new(0, bones.ToImmutableDictionary(bone => bone, _ => Rest), [.. bones]);
        var plain = Layer(MotionLayerKind.Offset, ["j_kosi"], [Key("j_kosi")]);
        check(RaceCopies.LayersFor([plain], rig).Single() is { Key: "m1", Kind: MotionLayerKind.Offset } same && same.Bones.SequenceEqual(["j_kosi"]) &&
              same.Keys[0].Bones.ContainsKey("j_kosi"), "a layer on bones the skeleton has stays");
        var mixed = RaceCopies.LayersFor([Layer(MotionLayerKind.Offset, ["j_kosi", "iv_a"], [Key("j_kosi", "iv_a")])], rig).Single();
        check(mixed.Bones.SequenceEqual(["j_kosi"]) && mixed.Keys[0].Bones.Keys.SequenceEqual(["j_kosi"]) && mixed.Keys[0].Moved.SequenceEqual(["j_kosi"]),
            "a missing bone leaves the layer and its keys");
        check(RaceCopies.LayersFor([Layer(MotionLayerKind.Amplitude, ["iv_a"])], rig).IsEmpty, "a layer left with no bones goes, not onto every bone");
        check(RaceCopies.LayersFor([Layer(MotionLayerKind.Amplitude)], rig).Length == 1, "a layer on every bone stays");
        check(RaceCopies.LayersFor([Layer(MotionLayerKind.Offset, keys: [Key("iv_a")])], rig).IsEmpty, "a layer left with no keys goes");
        var keys = RaceCopies.LayersFor([Layer(MotionLayerKind.Offset, keys: [Key("iv_a"), Key("j_kosi")])], rig).Single();
        check(keys.Keys.Length == 1 && keys.Keys[0].Bones.ContainsKey("j_kosi"), "a key left with no bones goes");
        check(RaceCopies.LayersFor([Layer(MotionLayerKind.Pin, pins: [new MotionPin("iv_a")])], rig).IsEmpty, "a pin on a missing bone goes with its layer");
        check(RaceCopies.LayersFor([Layer(MotionLayerKind.Pin, pins: [new MotionPin("j_kosi", RelativeTo: "iv_a")])], rig).IsEmpty, "a pin relative to a missing bone goes");
    }

    private static void Reasons(Action<bool, string> check)
    {
        var table = Table();
        ushort[] races = [101, 201, 801, 1101];
        string? Why(string path, bool face = false, bool others = false, bool motion = false, PapLoadTable? with = null, ushort[]? who = null) =>
            RaceCopies.Unavailable(path, face, others, motion, with ?? table, who ?? races);
        check(Why(Path(101)) == null, "an emote many races load can be saved for every race");
        check(Why(Path(101), face: true) != null, "a face can't");
        check(Why("chara/human/c0101/animation/a0001/bt_2ax_emp/emote/lent.pap") != null, "a weapon folder's file can't");
        check(Why("chara/human/c0101/animation/f0002/nonresident/smile.pap") != null, "a face folder's file can't");
        check(Why("chara/monster/m0001/animation/a0001/bt_common/emote/lent.pap") != null, "a monster's file can't");
        check(Why(Path(101), others: true) != null, "a file holding other animations can't");
        check(Why(Path(101), motion: true) != null, "a motion from Blender can't");
        check(RaceCopies.Unavailable(Path(101), false, false, false, null, races) != null, "without the load table it can't");
        check(Why(Path(101), who: [101, 801]) != null, "a file every race plays can't");
        check(RaceCopies.InCommonFolder(Path(101, "resident/idle")) && RaceCopies.InCommonFolder(Path(101, "emote_sp/sp10_loop")), "idles and special emotes are in the common folder");
        check(RaceCopies.IsCopy("instant_edit/races/x.pap") && RaceCopies.IsCopy(@"Instant_Edit\Races\x.pap") && !RaceCopies.IsCopy("files/x.pap") && !RaceCopies.IsCopy(null), "copies are found by their folder");
    }
}
