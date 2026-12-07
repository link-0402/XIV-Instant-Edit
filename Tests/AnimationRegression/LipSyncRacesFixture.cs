using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

/// <summary>
/// Lip sync on every race and face: a lip clip's name comes from its audio alone, so the library's clip by that name is
/// used only when its fingerprint matches the one this face bakes.
/// </summary>
internal static class LipSyncRacesFixture
{
    private const string Lip = "cfxl_ring_aaaa";

    public static void Run(Action<bool, string> check)
    {
        HeldLipKeptWhenPrintSame(check);
        UnchangedLipNotBakedAgain(check);
        HeldLipReplacedWhenPrintDiffers(check);
        NewLipAppended(check);
        GroupsFromPlan(check);
        SkippedRacesHaveNoFolders(check);
        NonResidentAcrossFolders(check);
        RenameMismatchRefused(check);
        FolderWithoutLipsStillGetsFile(check);
        UnreadHeldLipReplaced(check);
        LipNameOnlyPlannedReplaced(check);
        MergeDropsOldLip(check);
        FaceOnlySomeFoldersCopy(check);
        FacesPerRace(check);
        OneRenameForEveryFolder(check);
        EarlierRenameReused(check);
        ResidentLipStandsIn(check);
        OnlyPlayerFaces(check);
    }

    private static void OnlyPlayerFaces(Action<bool, string> check)
    {
        // Unknown faces: no folder counts (a face number is no folder), so no NPC face gets lips; the saving character's own folder still does.
        var folders = FaceFolders.Where(face => LipSyncRaces.PlayerFace(null, face)).ToList();
        check(folders.Count == 0, $"without the sheets no face folder counts as a player's ({string.Join(",", folders)})");
        // With them, the folders the race's character-creation faces use: face models map to face skeletons (the EST table),
        // as a Viera woman's eight faces all use f0002 and a Highlander's faces 101-104 use f0002 and f0003.
        var names = new InstantEdit.Services.GameFiles.GameFileNames(
            new Dictionary<(InstantEdit.Services.GameFiles.GameFileCategory, ushort, ushort, string), System.Collections.Immutable.ImmutableArray<string>>(),
            new Dictionary<ushort, System.Collections.Immutable.ImmutableHashSet<ushort>>(), new Dictionary<ushort, string>(),
            new Dictionary<ushort, System.Collections.Immutable.ImmutableHashSet<ushort>> { [801] = [1, 2, 3, 4, 101, 102, 103, 104], [301] = [101, 102, 103, 104] });
        var viera = LipSyncRaces.PlayerFolders(names.PlayerFaces(801), _ => 2);
        var highlander = LipSyncRaces.PlayerFolders(names.PlayerFaces(301), face => (ushort)(face % 2 == 1 ? 2 : 3));
        var unmapped = LipSyncRaces.PlayerFolders(names.PlayerFaces(301), _ => 0);
        check(FaceFolders.Where(face => LipSyncRaces.PlayerFace(viera, face)).SequenceEqual(["f0002"]) &&
              FaceFolders.Where(face => LipSyncRaces.PlayerFace(highlander, face)).SequenceEqual(["f0002", "f0003"]) &&
              FaceFolders.Where(face => LipSyncRaces.PlayerFace(unmapped, face)).SequenceEqual(["f0101", "f0102", "f0103", "f0104"]) &&
              names.PlayerFaces(1101) is { Count: 0 } && InstantEdit.Services.GameFiles.GameFileNames.Empty.PlayerFaces(801) == null &&
              !LipSyncRaces.PlayerFace(viera, "f0202") && !LipSyncRaces.PlayerFace(viera, "bad"),
            "with the sheets only the folders the race's character-creation faces use get lips, through their face skeletons");
        check(LipSyncRaces.PlayerFolders(names.PlayerFaces(301), _ => null) == null && LipSyncRaces.PlayerFolders(null, _ => 2) == null &&
              !FaceFolders.Any(face => LipSyncRaces.PlayerFace(LipSyncRaces.PlayerFolders(names.PlayerFaces(301), _ => null), face)),
            "with the EST table unreadable the folders are unknown: a face number doesn't stand in for its folder");
    }

    private static readonly (string Motion, string Set) Grin = ("cfxf_grin", "set/a");

    /// <summary>A folder whose library holds <paramref name="held"/> and whose set gives the grin with <paramref name="print"/>.</summary>
    private static LipFolderFaces Folder(string print, params FaceCopyEntry[] held) =>
        new(held, new Dictionary<(string Motion, string Set), FaceCopyEntry> { [Grin] = new("cfxf_grin", 0, print, [2]) });

    private static void OneRenameForEveryFolder(Action<bool, string> check)
    {
        // The saving character's library holds cfxf_grin for another motion; the other folders hold nothing.
        var (names, plans) = LipSyncRaces.PlanShared([Grin], [Folder("own", new FaceCopyEntry("cfxf_grin", 0, "other", [1])), Folder("a"), Folder("b")]);
        check(names[Grin] == "cfxf_grin_2" && plans.All(plan => plan.Names.SequenceEqual(["cfxf_grin_2"])),
            "a name one folder holds for another motion is taken in every folder of the file");
        check(plans.All(plan => plan.Added.SequenceEqual(["cfxf_grin_2"])) && plans[0].Build!.Select(b => b.Name).SequenceEqual(["cfxf_grin", "cfxf_grin_2"]) &&
              plans[1].Build!.Select(b => b.Name).SequenceEqual(["cfxf_grin_2"]),
            "every folder copies the face in under the shared name, after what it holds");
    }

    private static void EarlierRenameReused(Action<bool, string> check)
    {
        // An earlier save left cfxf_grin_2 with this motion in the saving character's library, beside cfxf_grin for another motion.
        var (names, plans) = LipSyncRaces.PlanShared([Grin],
            [Folder("own", new FaceCopyEntry("cfxf_grin", 0, "other", [1]), new FaceCopyEntry("cfxf_grin_2", 1, "own", [1])), Folder("a")]);
        check(names[Grin] == "cfxf_grin_2" && plans[0].Build == null && plans[0].Already.SequenceEqual(["cfxf_grin_2"]) &&
              plans[1].Added.SequenceEqual(["cfxf_grin_2"]),
            "an earlier rename in the saving character's library is the name every folder takes");
        var (free, _) = LipSyncRaces.PlanShared([Grin], [Folder("own", new FaceCopyEntry("cfxf_grin", 0, "own", [1])), Folder("a")]);
        check(free[Grin] == "cfxf_grin", "a face held with its own motion keeps its name");
    }

    private static void ResidentLipStandsIn(Action<bool, string> check)
    {
        var tmb = new TmbFileFixture.Tmb().Head(40, null, 2).Actor(2, 3).Track(3, 9).Motion(9, 40).Build();
        var resident = FacePapLayout.Build(701, 0, [new("cfxf_ring_smile", 17, 1, tmb), new("cfxl_lip_nor1", 19, 1, tmb)], new byte[8]);
        var lips = LipSyncRaces.ResidentLips(resident, new Dictionary<int, string> { [1] = "nor1" }, [Lip, "cfxl_ring_bbbb"]);
        check(lips.Select(l => (l.EntryIndex, l.Name, l.Print)).SequenceEqual([(1, Lip, "nor1"), (1, "cfxl_ring_bbbb", "nor1")]) &&
              lips.All(l => ReferenceEquals(l.Pap, resident)),
            "a folder whose lips can't be baked plays its resident nor1 lip under every lip's name");
        var none = FacePapLayout.Build(701, 0, [new("cfxf_ring_smile", 17, 1, tmb)], new byte[8]);
        check(LipSyncRaces.ResidentLips(none, new Dictionary<int, string>(), [Lip]).Count == 0, "a folder without a nor1 lip has none to stand in");
    }

    private static readonly string[] FaceFolders =
        [.. new[] { 0, 100, 200 }.SelectMany(start => Enumerable.Range(start + 1, 10).Select(n => $"f{n:D4}"))];

    private static string Path(int race) => $"chara/human/c{race:D4}/animation/a0001/bt_common/emote/lent.pap";

    private static RaceCopyPlan Plan() => new([
        new(Path(101), 101, [101, 201], RaceFileAction.Edited),
        new(Path(701), 701, [701], RaceFileAction.Rebuild),
        new(Path(801), 801, [801], RaceFileAction.Kept),
    ]);

    private static void GroupsFromPlan(Action<bool, string> check)
    {
        var groups = LipSyncRaces.Groups(Plan(), (_, face) => face is "f0001" or "f0002", FaceFolders);
        check(FaceFolders.Length == 30, "the fixture passes every candidate face folder");
        check(groups.Length == 2 && groups[0] is { Edited: true } edited && edited.GamePath == Path(101) &&
              edited.Folders.SequenceEqual(new (ushort, string)[] { (101, "f0001"), (101, "f0002"), (201, "f0001"), (201, "f0002") }),
            "the edited file's lips go into every face of every race that plays it");
        check(groups.Length == 2 && groups[1] is { Edited: false } copy && copy.GamePath == Path(701) &&
              copy.Folders.SequenceEqual(new (ushort, string)[] { (701, "f0001"), (701, "f0002") }),
            "a rebuilt copy gets the faces of the races that play it");
        check(groups.All(group => group.GamePath != Path(801) && group.Folders.All(folder => folder.Race != 801)), "a kept file gets no lips");
    }

    private static void SkippedRacesHaveNoFolders(Action<bool, string> check)
    {
        var plan = new RaceCopyPlan([.. Plan().Files, new(Path(1401), 1401, [1401], RaceFileAction.Rebuild)]);
        check(LipSyncRaces.Groups(plan, (_, _) => true, FaceFolders).Any(group => group.Folders.Any(folder => folder.Race == 1401)),
            "a race that isn't skipped has its faces");
        var groups = LipSyncRaces.Groups(RaceCopies.Without(plan, new HashSet<ushort> { 1401 }), (_, _) => true, FaceFolders);
        check(groups.Length == 2 && groups.All(group => group.Folders.All(folder => folder.Race != 1401)), "a skipped race gets no face folders");
    }

    private static void NonResidentAcrossFolders(Action<bool, string> check)
    {
        IReadOnlySet<string>[] residents = [new HashSet<string> { "cfxf_grin", "cfxf_smile" }, new HashSet<string> { "cfxf_smile" }];
        var non = LipSyncRaces.NonResident(residents, ["cfxf_grin", "cfxf_smile", "cfxf_frown"]);
        check(non.Contains("cfxf_grin"), "a face one folder lacks is copied in");
        check(!non.Contains("cfxf_smile"), "a face every folder holds stays resident");
        check(non.Contains("cfxf_frown") && non.Count == 2, "a face no folder holds is copied in");
    }

    private static void RenameMismatchRefused(Action<bool, string> check)
    {
        var first = new Dictionary<(string Motion, string Set), string> { [("cfxf_grin", "set/a")] = "cfxf_grin" };
        var second = new Dictionary<(string Motion, string Set), string> { [("cfxf_grin", "set/a")] = "cfxf_grin_1" };
        try
        {
            LipSyncRaces.SameNames([first, second]);
            check(false, "folders naming a face differently are refused");
        }
        catch (InvalidDataException e)
        {
            check(e.Message == "The expression library uses different names for the same face across face folders. Choose another expression library in Settings.",
                "folders naming a face differently are refused, saying what to do");
        }
        var agreed = LipSyncRaces.SameNames([first, new Dictionary<(string Motion, string Set), string>(first)]);
        check(agreed.Count == 1 && agreed[("cfxf_grin", "set/a")] == "cfxf_grin", "folders that agree share one name map");
    }

    private static void FolderWithoutLipsStillGetsFile(Action<bool, string> check)
    {
        check(LipSyncRaces.Note(0, 0) == "", "a save with lips on every face adds no note");
        check(LipSyncRaces.Note(1, 0).Length > 0 && LipSyncRaces.Note(0, 1).Length > 0, "a face left without lips is noted");
        check(!LipSyncRaces.Note(2, 3).Contains("...") && !LipSyncRaces.Note(2, 3).Contains('…'), "the note has no ellipsis");
    }

    private static List<FaceCopyEntry> Held() =>
        [new("cfxf_ring_smile", 0, "f1", [1]), new(Lip, 1, "p1", [1]), new("cfxb_ring_wink", 2, "b1", [1])];

    private static void HeldLipKeptWhenPrintSame(Action<bool, string> check)
    {
        check(LipLibraryMerge.Build(null, Held(), [([9], 0, Lip, "p1")]) == null, "a held lip with the same print is used from the library");
        check(LipLibraryMerge.Build(null, Held(), [([9], 0, Lip, "")]) != null, "a lip whose print couldn't be read is never the held one");
    }

    private static void UnchangedLipNotBakedAgain(Action<bool, string> check)
    {
        string[] files = ["chara/human/c0101/animation/f0001/resident/face.pap=AA", "skeletons=1"];
        var face = LipBakeReuse.FaceKey("c0101", "f0001", files);
        check(face == LipBakeReuse.FaceKey("c0101", "f0001", [.. files]), "the same face files give the same key");
        check(face != LipBakeReuse.FaceKey("c0101", "f0001", [files[0].Replace("=AA", "=AB"), files[1]]), "a face file changed by a mod changes the key");
        check(face != LipBakeReuse.FaceKey("c0101", "f0001", [files[0], "skeletons=2"]), "a rebuilt skeleton library changes the key");
        check(face != LipBakeReuse.FaceKey("c0201", "f0001", files) && face != LipBakeReuse.FaceKey("c0101", "f0002", files), "another face folder has its own key");
        check(LipBakeReuse.Key(face, [1, 2]) != LipBakeReuse.Key(face, [1, 3]), "another sound, Mouth open or weight is another bake");

        var key = LipBakeReuse.Key(face, [1, 2]);
        var baked = new Dictionary<string, string> { [key] = "p1" };
        check(LipBakeReuse.Held(baked, key, Held(), Lip) is { Name: Lip, EntryIndex: 1 }, "a lip the library holds as baked is kept without a bake");
        check(LipBakeReuse.Held(new Dictionary<string, string> { [key] = "p2" }, key, Held(), Lip) == null,
            "a library entry another bake replaced is baked again");
        check(LipBakeReuse.Held(baked, LipBakeReuse.Key(face, [1, 3]), Held(), Lip) == null, "a lip never baked from these files is baked");
        check(LipBakeReuse.Held(baked, key, Held(), "cfxl_ring_bbbb") == null, "a lip the library doesn't hold is baked");
        check(LipBakeReuse.Held(baked, key, [new(Lip, 1, "unread:1", [1])], Lip) == null, "a held lip whose print couldn't be read is baked");
        check(LipBakeReuse.Held(baked, key, Held(), Lip) is { } kept && LipLibraryMerge.Build(null, Held(), [(kept.Pap, kept.EntryIndex, kept.Name, kept.Fingerprint)]) == null,
            "a library holding every kept lip isn't written again");
    }

    private static void HeldLipReplacedWhenPrintDiffers(Action<bool, string> check)
    {
        var held = Held();
        byte[] pap = [9];
        var build = LipLibraryMerge.Build(null, held, [(pap, 5, Lip, "p2")]);
        check(build != null && build.Count(b => b.Name == Lip) == 1 && build.FindIndex(b => b.Name == Lip) == 1 &&
              ReferenceEquals(build[1].Pap, pap) && build[1].EntryIndex == 5,
            "a held lip with another print is replaced in place by the one this face bakes");
        check(build != null && build.Select(b => b.Name).SequenceEqual(held.Select(h => h.Name)) &&
              ReferenceEquals(build[0].Pap, held[0].Pap) && build[2].EntryIndex == 2, "the library's other entries stay as they were");
    }

    private static void NewLipAppended(Action<bool, string> check)
    {
        var held = Held();
        var build = LipLibraryMerge.Build(null, held, [([9], 0, "cfxl_ring_bbbb", "p3")]);
        check(build != null && build.Select(b => b.Name).SequenceEqual([.. held.Select(h => h.Name), "cfxl_ring_bbbb"]),
            "a new lip goes in last, after the library's own entries in their order");

        // With faces copied too, the lips go into that plan.
        List<(byte[] Pap, int EntryIndex, string Name)> planned = [.. held.Select(h => (h.Pap, h.EntryIndex, h.Name)), ([7], 3, "cfxf_ring_frown")];
        check(LipLibraryMerge.Build(planned, held, [([9], 0, Lip, "p1")]) is { } same && same.Select(b => b.Name).SequenceEqual(planned.Select(p => p.Name)),
            "a planned copy is written even when the lips are all held");
        byte[] pap = [9];
        check(LipLibraryMerge.Build(planned, held, [(pap, 0, Lip, "p2"), ([8], 0, "cfxl_ring_bbbb", "p3")]) is { } mixed &&
              mixed.Select(b => b.Name).SequenceEqual([.. planned.Select(p => p.Name), "cfxl_ring_bbbb"]) && ReferenceEquals(mixed[1].Pap, pap),
            "lips replace and add into the planned copy");
    }

    private static void UnreadHeldLipReplaced(Action<bool, string> check)
    {
        // A held entry whose binding couldn't be read is printed "unread:{entry}" (HeldEntries): no bake matches it.
        List<FaceCopyEntry> held = [new("cfxf_ring_smile", 0, "f1", [1]), new(Lip, 1, "unread:1", [1])];
        byte[] pap = [9];
        var build = LipLibraryMerge.Build(null, held, [(pap, 4, Lip, "p1")]);
        check(build != null && build.Select(b => b.Name).SequenceEqual(held.Select(h => h.Name)) && ReferenceEquals(build[1].Pap, pap) && build[1].EntryIndex == 4,
            "a held lip whose print couldn't be read is replaced in place");
    }

    private static void LipNameOnlyPlannedReplaced(Action<bool, string> check)
    {
        // The library doesn't hold the lip's name, but a planned copy takes it: the copy's motion isn't this face's bake.
        var held = Held().Where(h => h.Name != Lip).ToList();
        List<(byte[] Pap, int EntryIndex, string Name)> planned = [.. held.Select(h => (h.Pap, h.EntryIndex, h.Name)), ([7], 3, Lip)];
        byte[] pap = [9];
        var build = LipLibraryMerge.Build(planned, held, [(pap, 0, Lip, "p1")]);
        check(build != null && build.Select(b => b.Name).SequenceEqual(planned.Select(p => p.Name)) && ReferenceEquals(build[^1].Pap, pap),
            "a lip name only a planned copy has is replaced by the bake");
    }

    private static void MergeDropsOldLip(Action<bool, string> check)
    {
        // A save in place leaves out the lips this timeline no longer plays.
        List<FaceCopyEntry> held = [new("cfxf_ring_smile", 0, "f1", [1]), new("cfxl_old", 1, "p1", [1])];
        var build = LipLibraryMerge.Build(null, held, [([9], 0, "cfxl_new", "p2")], new HashSet<string> { "cfxl_old" });
        check(build != null && build.Select(b => b.Name).SequenceEqual(["cfxf_ring_smile", "cfxl_new"]), "a dropped lip is left out of the pack");
        var kept = LipLibraryMerge.Build(null, held, [([9], 0, "cfxl_old", "p1")], new HashSet<string> { "cfxl_old" });
        check(kept == null, "a dropped name the save still plays is kept");
        check(LipLibraryMerge.Build(null, held, [], new HashSet<string> { "cfxl_old" }) is { } dropped &&
              dropped.Select(b => b.Name).SequenceEqual(["cfxf_ring_smile"]),
            "leaving a lip out is a change even with no lips to add");
        List<(byte[] Pap, int EntryIndex, string Name)> planned = [.. held.Select(h => (h.Pap, h.EntryIndex, h.Name)), ([7], 2, "cfxf_ring_frown")];
        check(LipLibraryMerge.Build(planned, held, [], new HashSet<string> { "cfxl_old" }) is { } fromPlan &&
              fromPlan.Select(b => b.Name).SequenceEqual(["cfxf_ring_smile", "cfxf_ring_frown"]),
            "a dropped lip is left out of a planned copy too");
    }

    private static void FaceOnlySomeFoldersCopy(Action<bool, string> check)
    {
        var grin = ("cfxf_grin", "set/a");
        var frown = ("cfxf_frown", "set/b");
        var names = LipSyncRaces.SameNames([
            new Dictionary<(string Motion, string Set), string> { [grin] = "cfxf_grin" },
            new Dictionary<(string Motion, string Set), string> { [grin] = "cfxf_grin", [frown] = "cfxf_frown_2" },
            new Dictionary<(string Motion, string Set), string>(),
        ]);
        check(names.Count == 2 && names[grin] == "cfxf_grin" && names[frown] == "cfxf_frown_2",
            "a face only some folders copy keeps the name those give it");
    }

    private static void FacesPerRace(Action<bool, string> check)
    {
        // Each race has its own face folders: c0101 only f0001 here, c0201 f0001 and f0101.
        var groups = LipSyncRaces.Groups(Plan(), (race, face) => race == 101 ? face == "f0001" : face is "f0001" or "f0101", FaceFolders);
        check(groups.Length == 2 && groups[0].Folders.SequenceEqual(new (ushort, string)[] { (101, "f0001"), (201, "f0001"), (201, "f0101") }),
            "each race gets only the face folders it has");
    }
}
