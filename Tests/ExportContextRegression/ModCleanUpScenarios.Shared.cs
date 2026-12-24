using InstantEdit.Studio;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.CleanUp;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Moving what every option of a pick-one group shares into the default files, removing repeated copies, and putting
/// the files where Penumbra keeps them, one copy per content. Every case is checked against <see cref="Oracle"/>, which
/// resolves the mod the way Penumbra does and shares no code with the planner.
/// </summary>
internal static partial class ModCleanUpScenarios
{
    public static void RunShared(string testRoot)
    {
        BasePlusOverridesKeepTheirOwn();
        ATieGoesToTheEarliestOption();
        AGroupBelowWithAnotherValueBlocks();
        AGroupAboveDoesNotBlock();
        TheDefaultFilesEntryIsReplaced();
        ASwapIsNotAFile();
        OnlySingleGroupsAreSources();
        AnImcGroupBelowBlocksAnImcEntry();
        OptionsWithConditionsAreSkipped();
        EntriesSetUpHereAreSkipped();
        OptionsAreNeverDeleted();
        RepeatedCopiesInAMultiGroupGoOnlyWhenTheRestAgree();
        RandomModsResolveTheSame();
        TheVariantExampleMovesToTheDefaultFiles(testRoot);
        ByteIdenticalCopiesHoistAndDuplicatesMerge(testRoot);
        AFileTwoOptionsShareEndsUpOnceAtTheFirstOptionsPlace(testRoot);
        TheSidecarOfTheModGuardsItsEntries(testRoot);
        TheSidecarsOwnFilesStayWhereTheyAre(testRoot);
        OneBackupPutsEverythingBack(testRoot);
        AFailedReloadPutsEverythingBack(testRoot);
        AHeldFileStaysWhereItIs(testRoot);
        ALockedOldFileWaitsForPendingCleanup(testRoot);
        AMetaChangedSinceThePlanIsRefused(testRoot);
        ManipulationsAreReadAsPenumbraReadsThem();
        AVariantGroupKeepsItsOwnFile();
        APlaceAnOldFileHoldsIsFilledOnceItMovesOut(testRoot);
        APlaceAStrayFileHoldsLeavesThatFileWhereItIs(testRoot);
        RandomModsOnDiskResolveTheSame(testRoot);
        ACancelledApplyLeavesTheModAsItWas(testRoot);
        AFileChangedSinceTheScanIsRefused(testRoot);
        AnOldFileChangedAfterItsBackupStays(testRoot);
        ABackupHeldAtFirstIsTakenOnceFree(testRoot);
        ANewCopyHeldDuringRollbackIsDeletedLater(testRoot);
        ARunAgainMovesWhatAHeldFileLeft(testRoot);
        ARunAgainSweepsAnOldFileLeftBehind(testRoot);
        AMappingMadeSinceOntoAPlaceToFillIsRefused(testRoot);
        AFailedPutBackAfterPenumbraRefusesKeepsTheBackup(testRoot);
        AFailedPutBackOnCancelSaysSo(testRoot);
        RunSharedLocal(testRoot);
    }

    /// <summary>Checks against real mods that plug in from a gitignored <c>*.Local.cs</c> file.</summary>
    static partial void RunSharedLocal(string testRoot);

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private static JObject SharedOption(string name, JObject? files = null, JObject? swaps = null, JArray? manipulations = null, int? priority = null,
        string? id = null)
    {
        var option = new JObject { ["Name"] = name };
        if (id is not null) option.AddFirst(new JProperty("Id", id));
        if (priority is { } p) option["Priority"] = p;
        if (files is not null) option["Files"] = files;
        if (swaps is not null) option["FileSwaps"] = swaps;
        if (manipulations is not null) option["Manipulations"] = manipulations;
        return option;
    }

    private static JObject SharedGroup(string name, string type, int priority, params JObject[] options)
        => new() { ["Name"] = name, ["Type"] = type, ["Priority"] = priority, ["Options"] = new JArray(options) };

    private static PenumbraModMeta SharedMeta(JObject? defaults, params JObject[] groups)
    {
        var root = new JObject { ["FileVersion"] = 4, ["Name"] = "Shared" };
        if (defaults is not null) root["DefaultData"] = defaults;
        root["Groups"] = new JArray(groups);
        return PenumbraModMeta.Parse(root.ToString());
    }

    private static JObject Files(params (string GamePath, string Rel)[] files)
    {
        var result = new JObject();
        foreach (var (gamePath, rel) in files) result[gamePath] = rel;
        return result;
    }

    private static JObject Eqdp(string race, int entry, int setId = 100)
        => new() { ["Type"] = "Eqdp", ["Manipulation"] = new JObject { ["Entry"] = entry, ["Gender"] = "Male", ["Race"] = race, ["SetId"] = setId, ["Slot"] = "Body" } };

    private static JObject ImcEntry(int setId, int variant, int mask)
        => new()
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JObject
            {
                ["ObjectType"] = "Equipment", ["PrimaryId"] = setId, ["SecondaryId"] = 0, ["Variant"] = variant, ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown",
                ["Entry"] = new JObject { ["MaterialId"] = 1, ["DecalId"] = 0, ["AttributeMask"] = mask, ["SoundId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0 },
            },
        };

    private static JObject ImcGroup(string name, int priority, int setId, int variant)
        => new()
        {
            ["Name"] = name, ["Type"] = "Imc", ["Priority"] = priority, ["DefaultSettings"] = 0,
            ["Identifier"] = new JObject { ["ObjectType"] = "Equipment", ["PrimaryId"] = setId, ["SecondaryId"] = 0, ["Variant"] = variant, ["EquipSlot"] = "Body", ["BodySlot"] = "Unknown" },
            ["DefaultEntry"] = new JObject { ["MaterialId"] = 1, ["DecalId"] = 0, ["AttributeMask"] = 0, ["SoundId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0 },
            ["Options"] = new JArray(new JObject { ["Name"] = "Part A", ["AttributeMask"] = 1 }, new JObject { ["Name"] = "Part B", ["AttributeMask"] = 2 }),
        };

    private static readonly string NoFolder = Path.Combine(Path.GetTempPath(), "InstantEditSharedNoFolder");

    /// <summary>Plans on a copy, the content of a file being its path (or what <paramref name="content"/> says), and checks the oracle.</summary>
    private static (SharedEdits Edits, PenumbraModMeta After) PlanShared(PenumbraModMeta meta, SidecarGuard? guard = null, Func<string, string>? content = null,
        IReadOnlySet<string>? ledger = null)
    {
        content ??= rel => PathNormalizer.RelKey(rel);
        var after = meta.Clone();
        var edits = SharedEntries.Run(after, NoFolder, content, guard ?? SidecarGuard.None, ledger ?? new HashSet<string>());
        var before = Oracle.ResolveAll(meta.Root, content);
        var now = Oracle.ResolveAll(after.Root, content);
        Require(before.SequenceEqual(now), $"Penumbra resolves the same for every pick of options ({Oracle.FirstDifference(before, now)})");
        return (edits, after);
    }

    private static JObject? DefaultFiles(PenumbraModMeta meta) => meta.Root["DefaultData"]?["Files"] as JObject;

    private static JObject? OptionFiles(PenumbraModMeta meta, int group, int option) => meta.Root["Groups"]![group]!["Options"]![option]!["Files"] as JObject;

    // ── Planning ─────────────────────────────────────────────────────────────

    private static void BasePlusOverridesKeepTheirOwn()
    {
        var meta = SharedMeta(null, SharedGroup("Size", "Single", 0,
            SharedOption("Small", Files(("chara/a.mdl", "files/base.mdl"))),
            SharedOption("Medium", Files(("chara/a.mdl", "files/base.mdl"))),
            SharedOption("Large", Files(("chara/a.mdl", "files/base.mdl"))),
            SharedOption("Huge", Files(("chara/a.mdl", "files/huge.mdl")))));
        var (edits, after) = PlanShared(meta);
        var hoist = edits.Hoists.Single();
        Require(hoist is { Shared: 3, Options: 4, KeepOwn: 1, Group: "Size" } && DefaultFiles(after)?["chara/a.mdl"]?.Value<string>() == "files/base.mdl",
            "the file three of four options share goes to the default files");
        Require(OptionFiles(after, 0, 0)!.Count == 0 && OptionFiles(after, 0, 3)!["chara/a.mdl"]!.Value<string>() == "files/huge.mdl",
            "the options that shared it lose their entry, the one with its own file keeps it");
    }

    private static void ATieGoesToTheEarliestOption()
    {
        var meta = SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/b.mdl"))),
            SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl"))),
            SharedOption("Three", Files(("chara/a.mdl", "files/a.mdl"))),
            SharedOption("Four", Files(("chara/a.mdl", "files/b.mdl")))));
        var (_, after) = PlanShared(meta);
        Require(DefaultFiles(after)?["chara/a.mdl"]?.Value<string>() == "files/b.mdl", "two files used twice each: the earliest option's goes down");
    }

    private static void AGroupBelowWithAnotherValueBlocks()
    {
        var meta = SharedMeta(null,
            SharedGroup("Lower", "Single", 0, SharedOption("Off"), SharedOption("Own", Files(("chara/a.mdl", "files/other.mdl")))),
            SharedGroup("Upper", "Single", 1, SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        var (edits, after) = PlanShared(meta);
        Require(edits.Empty && edits.Stay == 2 && DefaultFiles(after) is null,
            "a group ranked below with another file there would show through: the entries stay, and are counted");

        var tie = SharedMeta(null,
            SharedGroup("Upper", "Single", 0, SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))),
            SharedGroup("Later", "Multi", 0, SharedOption("Own", Files(("chara/a.mdl", "files/other.mdl")))));
        Require(PlanShared(tie).Edits.Hoists.Count == 1, "on equal priority the later group ranks above, so it doesn't block");
    }

    private static void AGroupAboveDoesNotBlock()
    {
        var meta = SharedMeta(null,
            SharedGroup("Upper", "Multi", 2, SharedOption("Own", Files(("chara/a.mdl", "files/other.mdl")))),
            SharedGroup("Look", "Single", 0, SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        var (edits, after) = PlanShared(meta);
        Require(edits.Hoists.Count == 1 && OptionFiles(after, 0, 0)!["chara/a.mdl"] is not null, "a group ranked above wins either way, so it doesn't matter");
    }

    private static void TheDefaultFilesEntryIsReplaced()
    {
        var meta = SharedMeta(new JObject { ["Files"] = Files(("chara/a.mdl", "files/never.mdl")), ["FileSwaps"] = Files(("chara/a.mdl", "chara/b.mdl")) },
            SharedGroup("Look", "Single", 0, SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        var (_, after) = PlanShared(meta);
        Require(DefaultFiles(after)!["chara/a.mdl"]!.Value<string>() == "files/a.mdl" && after.Root["DefaultData"]!["FileSwaps"]!["chara/a.mdl"] is null,
            "what the default files had there never applied, so the shared file replaces it, a swap at that path too");
    }

    private static void ASwapIsNotAFile()
    {
        var mixed = SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))),
            SharedOption("Two", swaps: Files(("chara/a.mdl", "files/a.mdl")))));
        Require(PlanShared(mixed).Edits.Empty, "a file and a swap at one path never count as the same");

        var swaps = SharedMeta(new JObject { ["Files"] = Files(("chara/a.mdl", "files/old.mdl")) }, SharedGroup("Look", "Single", 0,
            SharedOption("One", swaps: Files(("chara/a.mdl", "chara/b.mdl"))),
            SharedOption("Two", swaps: Files(("Chara/A.mdl", "chara/b.mdl")))));
        var (edits, after) = PlanShared(swaps);
        Require(edits.Hoists.Count == 1 && after.Root["DefaultData"]!["FileSwaps"]!["chara/a.mdl"]!.Value<string>() == "chara/b.mdl"
                && DefaultFiles(after)!.Count == 0,
            "a swap every option has moves down in place of the default files' file, whatever the spelling of its path");

        var both = SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl")), Files(("chara/a.mdl", "chara/b.mdl"))),
            SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")), Files(("chara/a.mdl", "chara/b.mdl")))));
        Require(PlanShared(both).Edits.Empty, "an option with a file and a swap at one path is left alone");
    }

    private static void OnlySingleGroupsAreSources()
    {
        var multi = SharedMeta(null, SharedGroup("Extras", "Multi", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        Require(PlanShared(multi).Edits.Empty, "a Multi group's options can all be off, so nothing leaves them");

        var combining = SharedMeta(null, new JObject
        {
            ["Name"] = "Mix", ["Type"] = "Combining", ["Priority"] = 0,
            ["Options"] = new JArray(new JObject { ["Name"] = "One" }),
            ["Containers"] = new JArray(new JObject { ["Files"] = Files(("chara/a.mdl", "files/a.mdl")) }, new JObject { ["Files"] = Files(("chara/a.mdl", "files/a.mdl")) }),
        });
        Require(PlanShared(combining).Edits.Empty, "a Combining group is never a source");

        var attributes = SharedMeta(null, SharedGroup("Parts", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        ((JObject)attributes.Root["Groups"]![0]!["Options"]![0]!)["Manipulations"] = new JArray(new JObject
        {
            ["Type"] = "Atr", ["Manipulation"] = new JObject { ["Entry"] = true, ["Attribute"] = "atrx_tst", ["Slot"] = "Body" },
        });
        PlanShared(attributes);   // only checked for equivalence: whether it counts as an attribute group is OptionMove's rule
    }

    private static void AnImcGroupBelowBlocksAnImcEntry()
    {
        var below = SharedMeta(null, ImcGroup("Attributes", 0, 100, 1), SharedGroup("Look", "Single", 1,
            SharedOption("One", manipulations: new JArray(ImcEntry(100, 1, 3))), SharedOption("Two", manipulations: new JArray(ImcEntry(100, 1, 3)))));
        Require(PlanShared(below).Edits.Empty, "an IMC group ranked below sets the same entry: the shared one stays");

        var above = SharedMeta(null, ImcGroup("Attributes", 2, 100, 1), SharedGroup("Look", "Single", 1,
            SharedOption("One", manipulations: new JArray(ImcEntry(100, 1, 3))), SharedOption("Two", manipulations: new JArray(ImcEntry(100, 1, 3)))));
        Require(PlanShared(above).Edits.Hoists.Count == 1, "one ranked above wins either way");
    }

    private static void OptionsWithConditionsAreSkipped()
    {
        var meta = SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        ((JObject)meta.Root["Groups"]![0]!["Options"]![1]!)["Condition"] = new JObject { ["Group"] = "x" };
        var after = meta.Clone();
        Require(SharedEntries.Run(after, NoFolder, rel => rel, SidecarGuard.None, new HashSet<string>()).Empty, "a group with a conditional option is never a source");
    }

    private static void EntriesSetUpHereAreSkipped()
    {
        PenumbraModMeta Look() => SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl")), manipulations: new JArray(Eqdp("Midlander", 3))),
            SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")), manipulations: new JArray(Eqdp("Midlander", 3)))));
        var option = new OptionRef("#0", "#1");
        var identity = PenumbraModMeta.IdentityOf(Eqdp("Midlander", 3));
        var guarded = PlanShared(Look(), SidecarGuard.For(new[] { (option, SharedEntries.FileKey("chara/a.mdl")), (option, "m:" + identity) })).Edits;
        Require(guarded.Empty, "a file or metadata edit set up in an option stays there");

        var atDefault = PlanShared(Look(), SidecarGuard.For(new[] { (OptionRef.Default, SharedEntries.FileKey("chara/a.mdl")) })).Edits;
        Require(atDefault.Hoists.Count == 1 && atDefault.Stay == 2, "a file set up in the default files at that path blocks the move there, and is counted");

        var ledger = PlanShared(Look(), ledger: new HashSet<string> { "files/a.mdl" }).Edits;
        Require(ledger.Hoists.Count == 1 && ledger.Hoists[0].Key.StartsWith("m:", StringComparison.Ordinal), "a file this plugin wrote is never moved");
    }

    private static void OptionsAreNeverDeleted()
    {
        var meta = SharedMeta(null, SharedGroup("Look", "Single", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl")))));
        var (edits, after) = PlanShared(meta);
        Require(edits.Hoists.Count == 1 && after.Groups.Single().Options.Count == 2, "options left empty stay in their group");
    }

    private static void RepeatedCopiesInAMultiGroupGoOnlyWhenTheRestAgree()
    {
        var agree = SharedMeta(new JObject { ["Files"] = Files(("chara/a.mdl", "files/a.mdl")) }, SharedGroup("Extras", "Multi", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"))), SharedOption("Two")));
        var (edits, _) = PlanShared(agree);
        Require(edits.Removals.Single() is { Group: "Extras", Option: "One" }, "a Multi option repeating the default files loses the copy");

        var differ = SharedMeta(new JObject { ["Files"] = Files(("chara/a.mdl", "files/a.mdl")) }, SharedGroup("Extras", "Multi", 0,
            SharedOption("One", Files(("chara/a.mdl", "files/a.mdl")), priority: 1), SharedOption("Two", Files(("chara/a.mdl", "files/b.mdl")))));
        Require(PlanShared(differ).Edits.Empty, "not when another option of the group would take over with another file");
    }

    // ── The property test ────────────────────────────────────────────────────

    private static void RandomModsResolveTheSame()
    {
        var random = new Random(20261212);
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 8; i++)
            contents[$"files/f{i}.bin"] = $"content {i % 5}";   // f5..f7 repeat the bytes of f0..f2
        string Content(string rel) => contents.TryGetValue(PathNormalizer.RelKey(rel), out var text) ? text : "missing " + rel;
        string[] paths = ["chara/p0.mdl", "chara/p1.mtrl", "chara/p2.tex", "Chara/P0.mdl"];

        // Now and then the same entry spelled another way Penumbra's loader reads alike, or one it drops.
        JObject Spelled(JObject manipulation)
        {
            if (random.NextDouble() >= 0.25)
                return manipulation;
            var body = (JObject)manipulation["Manipulation"]!;
            var imc = (string?)manipulation["Type"] == "Imc";
            switch (random.Next(5))
            {
                case 0 when imc: body.Remove("SecondaryId"); body.Remove("BodySlot"); break;
                case 0:          body["Gender"] = "male"; break;
                case 1:          body[imc ? "PrimaryId" : "SetId"] = body[imc ? "PrimaryId" : "SetId"]!.ToString(); break;
                case 2:          body[imc ? "EquipSlot" : "Slot"] = "BODY"; break;
                case 3:          manipulation["Type"] = ((string)manipulation["Type"]!).ToLowerInvariant(); break;
                default:         body[imc ? "EquipSlot" : "Gender"] = imc ? 4 : 1; break;   // dropped: an enum as its number
            }
            return manipulation;
        }

        JObject Carrier(bool rich)
        {
            var carrier = new JObject();
            var files = new JObject();
            var swaps = new JObject();
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths.Take(3))
            {
                if (random.NextDouble() > (rich ? 0.75 : 0.4))
                    continue;
                var spelled = path == paths[0] && random.NextDouble() < 0.1 ? paths[3] : path;
                if (random.NextDouble() < 0.12)
                    swaps[spelled] = $"chara/t{random.Next(2)}.mdl";
                else
                    files[spelled] = $"files/f{random.Next(contents.Count)}.bin";
                if (random.NextDouble() < 0.04)
                    swaps[path] = "chara/t0.mdl";   // a file and a swap at one path
                used.Add(path);
            }
            var manipulations = new JArray();
            for (var set = 0; set < 3; set++)
                if (random.NextDouble() < (rich ? 0.6 : 0.3))
                    manipulations.Add(Spelled(set == 2 ? ImcEntry(200, 1, random.Next(2) + 1) : Eqdp(set == 0 ? "Midlander" : "Elezen", random.Next(2) + 1)));
            if (files.Count > 0) carrier["Files"] = files;
            if (swaps.Count > 0) carrier["FileSwaps"] = swaps;
            if (manipulations.Count > 0) carrier["Manipulations"] = manipulations;
            return carrier;
        }

        int hoisted = 0, blocked = 0, removed = 0;
        for (var round = 0; round < 300; round++)
        {
            var groups = new List<JObject>();
            var count = random.Next(2, 5);
            for (var g = 0; g < count; g++)
            {
                var roll = random.NextDouble();
                var priority = random.Next(3);
                if (roll < 0.6)
                {
                    var options = Enumerable.Range(0, random.Next(2, 4)).Select(o => Carrier(rich: true).With("Name", $"Option {o}")).ToArray();
                    // Options often copy their first sibling, as variant options do.
                    foreach (var option in options.Skip(1).Where(_ => random.NextDouble() < 0.4))
                        foreach (var key in new[] { "Files", "FileSwaps", "Manipulations" })
                            if (options[0][key] is { } copied) option[key] = copied.DeepClone();
                    groups.Add(SharedGroup($"Group {g}", "Single", priority, options));
                }
                else if (roll < 0.85)
                    groups.Add(SharedGroup($"Group {g}", "Multi", priority,
                        Enumerable.Range(0, random.Next(1, 4)).Select(o => Carrier(rich: false).With("Name", $"Option {o}").With("Priority", random.Next(2))).ToArray()));
                else if (roll < 0.93)
                    groups.Add(new JObject
                    {
                        ["Name"] = $"Group {g}", ["Type"] = "Combining", ["Priority"] = priority,
                        ["Options"] = new JArray(new JObject { ["Name"] = "One" }),
                        ["Containers"] = new JArray(Carrier(rich: false), Carrier(rich: false)),
                    });
                else
                    groups.Add(ImcGroup($"Group {g}", priority, 200, 1));
            }
            var meta = SharedMeta(random.NextDouble() < 0.6 ? Carrier(rich: false) : null, groups.ToArray());
            var after = meta.Clone();
            var edits = SharedEntries.Run(after, NoFolder, Content, SidecarGuard.None, new HashSet<string>());
            var before = Oracle.ResolveAll(meta.Root, Content);
            var now = Oracle.ResolveAll(after.Root, Content);
            if (!before.SequenceEqual(now))
            {
                Require(false, $"random mod {round} resolves the same before and after ({Oracle.FirstDifference(before, now)})\n{meta.Root}");
                return;
            }
            hoisted += edits.Hoists.Count > 0 ? 1 : 0;
            blocked += edits.Stay > 0 ? 1 : 0;
            removed += edits.Removals.Count > 0 ? 1 : 0;
        }
        Require(hoisted >= 60 && blocked >= 15 && removed >= 15,
            $"the random mods exercise moves ({hoisted}), entries that stay ({blocked}) and repeated copies ({removed})");
    }

    // ── Applying ─────────────────────────────────────────────────────────────

    private static TestModFolder SharedMod(JObject meta, params (string Rel, string Text)[] files)
    {
        var mod = new TestModFolder();
        foreach (var (rel, text) in files)
            mod.File(rel, System.Text.Encoding.UTF8.GetBytes(text));
        mod.Meta(meta.ToString());
        return mod;
    }

    /// <summary>Scans as the Clean up tab does: the guard and the files to leave alone from the sidecar.</summary>
    private static SharedPlan ScanShared(TestModFolder mod, ModProject? project = null)
    {
        project ??= ModProject.Load(mod.Path);
        var (guard, ledger) = SidecarGuard.Capture(project).Read();
        return SharedEntries.Scan(project.Meta.Clone(), mod.Path, ledger, guard, CancellationToken.None);
    }

    private static SharedResult ApplyShared(TestModFolder mod, SharedPlan plan, string testRoot, FakeReloader? reloader = null, StudioSettings? settings = null,
        ModBackupStore? store = null, string? cache = null, List<string>? log = null, Func<Action, Task>? onOwner = null, LockBudget? budget = null,
        Action<string>? onLog = null, CancellationToken token = default, ModProject? project = null)
    {
        if (store is null)
            (store, cache) = TextureBackups(testRoot);
        void Log(string line)
        {
            log?.Add(line);
            onLog?.Invoke(line);
        }
        return SharedEntries.ApplyAsync(project ?? ModProject.Load(mod.Path), plan, store, cache!, reloader ?? new FakeReloader(), settings ?? new StudioSettings(),
            token, onOwner, budget ?? new LockBudget(TimeSpan.FromMilliseconds(400)), Log, TimeSpan.FromMilliseconds(400)).GetAwaiter().GetResult();
    }

    /// <summary>Every file of the mod with its bytes, to tell a mod left exactly as it was (but for the copy a meta.json save sets aside).</summary>
    private static string Snapshot(TestModFolder mod)
        => string.Join("\n", Directory.EnumerateFiles(mod.Path, "*", SearchOption.AllDirectories)
            .Select(path => (Rel: Path.GetRelativePath(mod.Path, path).Replace('\\', '/'), Path: path))
            .Where(f => !f.Rel.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase) && !f.Rel.EndsWith(PenumbraModMeta.BackupSuffix, StringComparison.Ordinal))
            .OrderBy(f => f.Rel, StringComparer.Ordinal)
            .Select(f => $"{f.Rel}={Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f.Path)))}"));

    /// <summary>Every folder of the mod, to tell a run that left none it made.</summary>
    private static string Folders(TestModFolder mod)
        => string.Join("\n", Directory.EnumerateDirectories(mod.Path, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(mod.Path, path).Replace('\\', '/')).Where(rel => !rel.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel, StringComparer.Ordinal));

    /// <summary>What the mod on disk resolves for every pick, by content.</summary>
    private static List<string> ResolveOnDisk(TestModFolder mod)
    {
        // Each file is hashed once: every pick of options asks for the same few.
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        return Oracle.ResolveAll(JObject.Parse(mod.ReadMeta()), rel =>
        {
            if (read.TryGetValue(rel, out var known))
                return known;
            var path = Path.Combine(mod.Path, rel.Replace('\\', '/').TrimStart('/'));
            return read[rel] = File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : "missing " + rel;
        });
    }

    private const string ModelPath = "chara/equipment/e0100/model/c0101e0100_top.mdl";
    private const string IdPath = "chara/equipment/e0100/texture/v01_c0101e0100_top_id.tex";
    private const string MaskPath = "chara/equipment/e0100/texture/v01_c0101e0100_top_m.tex";
    private const string MaterialPath = "chara/equipment/e0100/material/v0001/mt_c0101e0100_top_a.mtrl";
    private const string NormalPath = "chara/equipment/e0100/texture/v01_c0101e0100_top_n.tex";

    /// <summary>A two-option variant group whose options share the model, the id and mask textures and four EQDP entries, and a feet group above it.</summary>
    private static TestModFolder VariantMod()
    {
        JArray Eqdps() => new(Eqdp("Midlander", 3), Eqdp("Highlander", 3), Eqdp("Elezen", 3), Eqdp("Miqote", 3));
        var meta = new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Variant Example", ["Author"] = "Test Author",
            ["DefaultData"] = new JObject { ["Files"] = new JObject(), ["FileSwaps"] = new JObject(), ["Manipulations"] = new JArray() },
            ["Groups"] = new JArray(
                new JObject
                {
                    ["Version"] = 0, ["Name"] = "Variant", ["Id"] = "5d0c3a41-8e27-4b6f-9a1d-2c7e4f8b6a93", ["Type"] = "Single", ["Priority"] = 0, ["DefaultSettings"] = 0,
                    ["Options"] = new JArray(
                        SharedOption("Normal", Files((ModelPath, @"Variant\Normal\" + ModelPath.Replace('/', '\\')), (IdPath, "Variant/Normal/" + IdPath),
                            (MaskPath, "Variant/Normal/" + MaskPath), (MaterialPath, "Variant/Normal/" + MaterialPath), (NormalPath, "Variant/Normal/" + NormalPath)),
                            manipulations: Eqdps(), id: "9b2e6f14-3c85-4d7a-b0e9-71a4c5d3e28f"),
                        SharedOption("Cut-out", Files((ModelPath, @"Variant\Normal\" + ModelPath.Replace('/', '\\')), (IdPath, "Variant/Normal/" + IdPath),
                            (MaskPath, "Variant/Normal/" + MaskPath), (MaterialPath, "Variant/Cut-out/" + MaterialPath), (NormalPath, "Variant/Cut-out/" + NormalPath)),
                            manipulations: Eqdps(), id: "e47a1c92-6b30-4f58-8d2e-0c9f3b7a5d16")),
                },
                new JObject
                {
                    ["Version"] = 0, ["Name"] = "Feet", ["Id"] = "2f8d4b67-a1c3-4e95-b726-d0e85c1f4a39", ["Type"] = "Single", ["Priority"] = 1, ["DefaultSettings"] = 0,
                    ["Options"] = new JArray(
                        SharedOption("None", id: "c61e9a05-7d24-4b83-9f1a-3e5b8c2d7f40"),
                        SharedOption("Bare", Files((ModelPath, "Feet/Bare/" + ModelPath), (MaterialPath, "Variant/Cut-out/" + MaterialPath),
                            (NormalPath, "Variant/Cut-out/" + NormalPath), (IdPath, "Variant/Normal/" + IdPath), (MaskPath, "Variant/Normal/" + MaskPath)),
                            manipulations: Eqdps(), id: "7a3f0e82-5c19-4d6b-a8e4-b2d917c6f035")),
                }),
        };
        return SharedMod(meta,
            ("Variant/Normal/" + ModelPath, "model"), ("Variant/Normal/" + IdPath, "id"), ("Variant/Normal/" + MaskPath, "mask"),
            ("Variant/Normal/" + MaterialPath, "material normal"), ("Variant/Normal/" + NormalPath, "normal map normal"),
            ("Variant/Cut-out/" + MaterialPath, "material cut-out"), ("Variant/Cut-out/" + NormalPath, "normal map cut-out"),
            ("Feet/Bare/" + ModelPath, "model bare"));
    }

    private static HashSet<string> FileKeys(JToken? carrier)
        => (carrier?["Files"] as JObject)?.Properties().Select(p => PathNormalizer.GamePath(p.Name)).ToHashSet() ?? [];

    private static void TheVariantExampleMovesToTheDefaultFiles(string testRoot)
    {
        using var mod = VariantMod();
        var before = ResolveOnDisk(mod);
        var plan = ScanShared(mod);
        Require(plan.Edits.Hoists.Count == 7 && plan.Edits.Removals.Count == 6 && plan.Edits.Stay == 0,
            $"the model, both textures and four EQDP entries move down, and Bare loses its six copies ({plan.Edits.Hoists.Count}, {plan.Edits.Removals.Count})");
        Require(plan.Edits.Hoists.All(h => h is { Group: "Variant", Shared: 2, Options: 2, KeepOwn: 0 }), "each row says the group and 2 of 2 options");

        var result = ApplyShared(mod, plan, testRoot);
        Require(result is { Problem: null, Hoisted: 7, Removed: 6, Locked: 0 }, $"the move goes through ({result.Problem})");
        var meta = JObject.Parse(mod.ReadMeta());
        var groups = (JArray)meta["Groups"]!;
        Require(FileKeys(meta["DefaultData"]).SetEquals([ModelPath, IdPath, MaskPath]) && ((JArray)meta["DefaultData"]!["Manipulations"]!).Count == 4,
            "the default files have the model, the id and mask textures and the four EQDP entries");
        Require(FileKeys(groups[0]["Options"]![0]).SetEquals([MaterialPath, NormalPath]) && FileKeys(groups[0]["Options"]![1]).SetEquals([MaterialPath, NormalPath])
                && groups[0]["Options"]!.All(o => o["Manipulations"] is not JArray { Count: > 0 }),
            "Normal and Cut-out keep their own material and normal map");
        Require(FileKeys(groups[1]["Options"]![1]).SetEquals([ModelPath, MaterialPath, NormalPath]) && groups[1]["Options"]![1]!["Manipulations"] is not JArray { Count: > 0 },
            "Bare keeps its model and the cut-out material and normal map");
        Require(mod.Exists(ModelPath) && mod.Exists(IdPath) && mod.Exists(MaskPath) && !mod.Exists("Variant/Normal/" + ModelPath) && !mod.Exists("Variant/Normal/" + IdPath)
                && mod.Exists("Variant/Cut-out/" + MaterialPath) && mod.Exists("Feet/Bare/" + ModelPath),
            "the default files sit at their game paths, the shared cut-out files once in the cut-out option's folder");
        Require(PathNormalizer.SameRel(groups[1]["Options"]![1]!["Files"]![MaterialPath]!.Value<string>()!, "Variant/Cut-out/" + MaterialPath),
            "Bare points at the cut-out option's material, kept once");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "Penumbra shows the same files and entries for every pick of options");
    }

    private static void ByteIdenticalCopiesHoistAndDuplicatesMerge(string testRoot)
    {
        // As Penumbra's own normalizer leaves a mod: each option its own copy of the same bytes.
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Normalized",
            ["DefaultData"] = new JObject { ["Files"] = Files(("chara/d.tex", "misc/a.tex")) },
            ["Groups"] = new JArray(
                SharedGroup("Look", "Single", 0,
                    SharedOption("One", Files(("chara/p1.mdl", "Look/One/chara/p1.mdl"))),
                    SharedOption("Two", Files(("chara/p1.mdl", "Look/Two/chara/p1.mdl")))),
                SharedGroup("Extras", "Multi", 0, SharedOption("Glow", Files(("chara/g.tex", "misc/b.tex"))))),
        }, ("Look/One/chara/p1.mdl", "same model"), ("Look/Two/chara/p1.mdl", "same model"), ("misc/a.tex", "same texture"), ("misc/b.tex", "same texture"));
        var before = ResolveOnDisk(mod);
        var plan = ScanShared(mod);
        Require(plan.Edits.Hoists.Count == 1 && plan.Merges >= 1, $"byte-identical copies count as one file: they move down, and other copies merge ({plan.Merges})");
        var result = ApplyShared(mod, plan, testRoot);
        var meta = JObject.Parse(mod.ReadMeta());
        Require(result.Problem is null && result.Merged >= 1 && mod.Exists("chara/p1.mdl") && !mod.Exists("Look/One/chara/p1.mdl") && !mod.Exists("Look/Two/chara/p1.mdl"),
            $"the model is kept once at its game path ({result.Problem})");
        Require(result.Freed == "same model".Length + "same texture".Length, $"what is freed is the duplicates, not the files moved ({result.Freed})");
        Require(mod.Exists("chara/d.tex") && !mod.Exists("misc/a.tex") && !mod.Exists("misc/b.tex")
                && PathNormalizer.SameRel(meta["Groups"]![1]!["Options"]![0]!["Files"]!["chara/g.tex"]!.Value<string>()!, "chara/d.tex"),
            "two equal textures elsewhere in the mod become one, at the default files' place");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "and every pick resolves the same bytes");
    }

    private static void AFileTwoOptionsShareEndsUpOnceAtTheFirstOptionsPlace(string testRoot)
    {
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Shared by two",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("One", Files(("chara/p1.mdl", "old/base.mdl"), ("chara/p3.tex", "old/s.tex"))),
                SharedOption("Two", Files(("chara/p1.mdl", "old/base.mdl"), ("chara/p3.tex", "old/s.tex"))),
                SharedOption("Three", Files(("chara/p1.mdl", "old/base.mdl"))))),
        }, ("old/base.mdl", "base"), ("old/s.tex", "shared by two"));
        var before = ResolveOnDisk(mod);
        var result = ApplyShared(mod, ScanShared(mod), testRoot);
        var options = JObject.Parse(mod.ReadMeta())["Groups"]![0]!["Options"]!;
        Require(result.Problem is null && mod.Exists("Look/One/chara/p3.tex") && !mod.Exists("Look/Two/chara/p3.tex") && !mod.Exists("old/s.tex")
                && PathNormalizer.SameRel(options[1]!["Files"]!["chara/p3.tex"]!.Value<string>()!, "Look/One/chara/p3.tex"),
            "a file two of the options share is kept once, where the first of them keeps it");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "and every pick resolves the same bytes");
    }

    private static void TheSidecarOfTheModGuardsItsEntries(string testRoot)
    {
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Set up",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("One", Files(("chara/p1.mdl", "old/base.mdl"))), SharedOption("Two", Files(("chara/p1.mdl", "old/base.mdl"))))),
        }, ("old/base.mdl", "base"));
        var project = ModProject.Load(mod.Path);
        project.Sidecar.Replacements.Add(new ResourceReplacement { GamePath = "chara/p1.mdl", Option = new OptionRef("#0", "#1").Serialize(), SourcePath = "old/base.mdl" });
        var plan = SharedEntries.Scan(project.Meta.Clone(), mod.Path, FileLocations.LedgerKeys(project), SidecarGuard.Of(project), CancellationToken.None);
        Require(plan.Edits.Empty, "a replacement set up here keeps its entry where it is");
    }

    private static void TheSidecarsOwnFilesStayWhereTheyAre(string testRoot)
    {
        // Files only: the options differ, and their files are where Penumbra wouldn't keep them.
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Sources",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("One", Files(("chara/p1.mdl", "old/one.mdl"), ("chara/p3.mdl", "old/adopted.mdl"))),
                SharedOption("Two", Files(("chara/p1.mdl", "old/two.mdl"))))),
        }, ("old/one.mdl", "one"), ("old/two.mdl", "two"), ("old/adopted.mdl", "adopted"), ("src/look.png", "image"));
        var project = ModProject.Load(mod.Path);
        var one = new OptionRef("#0", "#0").Serialize();
        project.Sidecar.Replacements.Add(new ResourceReplacement { GamePath = "chara/p9.tex", Option = one, SourcePath = Path.Combine(mod.Path, "src", "look.png") });
        project.Sidecar.AdoptedCopies.Add(new AdoptedCopy { GamePath = "chara/p3.mdl", Option = one, RelPath = "old/adopted.mdl" });
        var plan = ScanShared(mod, project);
        Require(plan.Edits.Empty && plan.FilesToMove > 0 && plan.Files.Moves.All(m => !PathNormalizer.SameRel(m.FromRel, "old/adopted.mdl"))
                && !plan.Files.Obsolete.Any(o => PathNormalizer.SameRel(o, "src/look.png")),
            $"a files-only run plans to move neither a replacement's source in the mod nor an adopted copy ({plan.FilesToMove}, {string.Join(", ", plan.Files.Obsolete)})");
        var result = ApplyShared(mod, plan, testRoot, project: project);
        Require(result.Problem is null && mod.Exists("src/look.png") && mod.Text("src/look.png") == "image" && mod.Exists("old/adopted.mdl")
                && mod.Text("old/adopted.mdl") == "adopted" && !mod.Exists("old/one.mdl"),
            $"and leaves both where they are while the rest moves ({result.Problem})");
    }

    private static TestModFolder LockMod()
        => SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Locks",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("One", Files(("chara/p1.mdl", "old/shared.mdl"), ("chara/p2.tex", "old/one.tex"))),
                SharedOption("Two", Files(("chara/p1.mdl", "old/shared.mdl"))))),
        }, ("old/shared.mdl", "shared"), ("old/one.tex", "only one"), ("old/stray.bin", "unused"));

    private static void OneBackupPutsEverythingBack(string testRoot)
    {
        using var mod = LockMod();
        var before = mod.ReadMeta();
        var (store, cache) = TextureBackups(testRoot);
        var plan = ScanShared(mod);
        var result = ApplyShared(mod, plan, testRoot, store: store, cache: cache);
        Require(result.Problem is null && mod.Exists("chara/p1.mdl") && !mod.Exists("old/shared.mdl") && !mod.Exists("old/stray.bin"), "the move went through");
        Require(plan.Unused == 1 && result.Unused == 1, $"the unused file is listed and removed ({plan.Unused}, {result.Unused})");
        var entries = store.For(mod.Path);
        Require(entries.Count == 1, "the whole click is one operation in the backups");
        var restored = store.Restore(entries[0].Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && mod.ReadMeta() == before && mod.Exists("old/shared.mdl") && mod.Exists("old/one.tex") && mod.Exists("old/stray.bin")
                && !mod.Exists("chara/p1.mdl") && !mod.Exists("Look/One/chara/p2.tex"),
            "restoring it brings meta.json and every old file back and takes the new ones out");
    }

    private static void AFailedReloadPutsEverythingBack(string testRoot)
    {
        using var mod = LockMod();
        var before = mod.ReadMeta();
        var reloader = new FakeReloader { ReloadSucceeds = false };
        var result = ApplyShared(mod, ScanShared(mod), testRoot, reloader);
        Require(result.Problem is not null && mod.ReadMeta() == before && mod.Exists("old/shared.mdl") && mod.Exists("old/stray.bin") && !mod.Exists("chara/p1.mdl")
                && reloader.ReloadCalls >= 2,
            "when Penumbra won't take the change, meta.json and the files are as they were");
    }

    private static void AHeldFileStaysWhereItIs(string testRoot)
    {
        using var mod = LockMod();
        var before = ResolveOnDisk(mod);
        var plan = ScanShared(mod);
        var log = new List<string>();
        SharedResult result;
        using (new FileStream(Path.Combine(mod.Path, "old", "one.tex"), FileMode.Open, FileAccess.Read, FileShare.None))
            result = ApplyShared(mod, plan, testRoot, log: log);
        var files = JObject.Parse(mod.ReadMeta())["Groups"]![0]!["Options"]![0]!["Files"]!;
        Require(result is { Problem: null, Hoisted: 1, Locked: 1, Blocked: 0 } && result.Holder == FileLockers.Game && mod.Exists("chara/p1.mdl") && mod.Exists("old/one.tex")
                && !mod.Exists("Look/One/chara/p2.tex") && files["chara/p2.tex"]!.Value<string>() == "old/one.tex",
            $"a file another program holds stays where it is with its mapping, the rest goes ahead ({result.Problem}, {result.Locked}, {result.Holder})");
        Require(log.Any(line => line.Contains("old/one.tex", StringComparison.Ordinal)), "the held file and who holds it are logged");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "every pick still resolves the same bytes");
    }

    private static void ALockedOldFileWaitsForPendingCleanup(string testRoot)
    {
        using var mod = LockMod();
        var settings = new StudioSettings();
        SharedResult result;
        using (new FileStream(Path.Combine(mod.Path, "old", "shared.mdl"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = ApplyShared(mod, ScanShared(mod), testRoot, settings: settings);
        Require(result is { Problem: null, Pending: 1 } && settings.PendingCleanup.Count == 1 && mod.Exists("chara/p1.mdl"),
            "an old file still open once its mappings moved is deleted later");
        PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(!mod.Exists("old/shared.mdl") && settings.PendingCleanup.Count == 0, "and goes once it is free");
    }

    private static void AMetaChangedSinceThePlanIsRefused(string testRoot)
    {
        using var mod = LockMod();
        var plan = ScanShared(mod);
        var changed = JObject.Parse(mod.ReadMeta());
        changed["Groups"]![0]!["Options"]![1]!["Files"]!["chara/p1.mdl"] = "old/stray.bin";
        mod.Meta(changed.ToString());
        var before = mod.ReadMeta();
        var result = ApplyShared(mod, plan, testRoot);
        Require(result.Problem == SharedEntries.ChangedMessage && mod.ReadMeta() == before && !mod.Exists("chara/p1.mdl") && mod.Exists("old/shared.mdl"),
            $"an option changed since the list was made: nothing is changed ({result.Problem})");
    }

    // ── Review cases ─────────────────────────────────────────────────────────

    private static void ManipulationsAreReadAsPenumbraReadsThem()
    {
        JObject Spelled(string field, JToken value, int entry = 3)
        {
            var manipulation = Eqdp("Midlander", entry);
            manipulation["Manipulation"]![field] = value;
            return manipulation;
        }
        JObject Changed(JObject manipulation, Action<JObject> change)
        {
            change((JObject)manipulation["Manipulation"]!);
            return manipulation;
        }
        PenumbraModMeta Shared(JObject manipulation, JObject? defaults = null) => SharedMeta(defaults, SharedGroup("Look", "Single", 1,
            SharedOption("One", manipulations: new JArray(manipulation.DeepClone())), SharedOption("Two", manipulations: new JArray(manipulation.DeepClone()))));
        JArray? DefaultManipulations(PenumbraModMeta meta) => meta.Root["DefaultData"]?["Manipulations"] as JArray;
        JObject Shp(JObject fields) => new() { ["Type"] = "Shp", ["Manipulation"] = new JObject { ["Entry"] = true, ["Slot"] = "Body", ["Shape"] = "shpx_tst" }.Merged(fields) };

        // Penumbra's mod loader reads an enum's name in any case of its letters, and a number written as digits.
        var lowerType = Eqdp("Midlander", 3);
        lowerType["Type"] = "eqdp";
        foreach (var (spelled, what) in new[] { (Spelled("SetId", "100"), "digits for a number"), (Spelled("Gender", "male"), "a name in lower case"),
                     (lowerType, "its type in lower case") })
            Require(PlanShared(Shared(spelled)).Edits.Hoists.Count == 1, $"an entry written with {what} is read as Penumbra reads it, and moves");
        foreach (var (spelled, what) in new[] { (Spelled("Gender", 1), "a number for a name"), (Spelled("Gender", " Male"), "a name with a space") })
            Require(PlanShared(Shared(spelled)).Edits.Empty, $"one written with {what}, which Penumbra's loader drops, never moves");

        // When the loader drops every option's entry, the default files' one is what applies: it stays, and nothing moves over it.
        var numberType = Eqdp("Midlander", 1);
        numberType["Type"] = 2;
        JObject Weapon(int mask) => new()
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JObject
            {
                ["ObjectType"] = "Weapon", ["PrimaryId"] = 201, ["SecondaryId"] = 1, ["Variant"] = 1, ["BodySlot"] = "Body",
                ["Entry"] = new JObject { ["MaterialId"] = 1, ["DecalId"] = 0, ["AttributeMask"] = mask, ["SoundId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0 },
            },
        };
        JObject Atch(JObject entry) => new()
            { ["Type"] = "Atch", ["Manipulation"] = new JObject { ["Gender"] = "Male", ["Race"] = "Midlander", ["Type"] = "ab", ["Index"] = 0, ["Entry"] = entry } };
        foreach (var (kept, dropped, what) in new (JObject, JObject, string)[]
                 {
                     (Eqdp("Midlander", 3), Spelled("Gender", 1, entry: 1), "its gender as a number"),
                     (Eqdp("Midlander", 3), numberType, "its type as a number"),
                     (Shp(new JObject { ["GenderRaceCondition"] = 101 }), Shp(new JObject { ["GenderRaceCondition"] = "MidlanderMale", ["Entry"] = false }),
                         "a race condition by name"),
                     (Shp(new JObject { ["Entry"] = false }), Changed(Shp(new JObject()), m => m.Remove("Entry")), "no entry"),
                     (ImcEntry(100, 1, 1), Changed(ImcEntry(100, 1, 3), m => m["SecondaryId"] = 5), "a secondary id on gear"),
                     (Weapon(1), Changed(Weapon(3), m => m["EquipSlot"] = "MainHand"), "a slot on a weapon"),
                     (ImcEntry(100, 1, 1), Changed(ImcEntry(100, 1, 3), m => m["Entry"]!["MaterialId"] = 300), "a material past 255"),
                     (Atch(new JObject { ["Bone"] = "j_kosi", ["Scale"] = 1 }), Atch(new JObject { ["Scale"] = 2 }), "no bone"),
                 })
        {
            var defaults = new JObject { ["Manipulations"] = new JArray(kept) };
            var (edits, after) = PlanShared(Shared(dropped, defaults));
            Require(edits.Empty && JToken.DeepEquals(DefaultManipulations(after), defaults["Manipulations"]),
                $"an entry every option writes with {what}, which Penumbra's loader drops, never moves over the default files' one");
        }
        foreach (var (kept, what) in new[] { (Weapon(1), "a weapon's IMC entry"), (Atch(new JObject { ["Bone"] = "j_kosi", ["Scale"] = 1 }), "an attachment"),
                     (Shp(new JObject { ["GenderRaceCondition"] = 101 }), "a shape entry with a race condition") })
            Require(PlanShared(Shared(kept)).Edits.Hoists.Count == 1, $"{what} written as Penumbra writes it moves");

        foreach (var (odd, what) in new[] { (Spelled("Gender", 1), "a number"), (Spelled("Gender", "male"), "another spelling") })
        {
            var below = SharedMeta(null,
                SharedGroup("Lower", "Multi", 0, SharedOption("Odd", manipulations: new JArray(odd))),
                SharedGroup("Look", "Single", 1,
                    SharedOption("One", manipulations: new JArray(Eqdp("Midlander", 3))), SharedOption("Two", manipulations: new JArray(Eqdp("Midlander", 3)))));
            var edits = PlanShared(below).Edits;
            Require(edits.Empty && edits.Stay == 2, $"the same entry written with {what} in a group below blocks the one written the usual way ({edits.Stay})");
        }

        // The default files' copy spelled another way the loader reads alike is the same entry: it goes, or it would win over the moved one.
        JObject Rsp(JToken attribute, double entry)
            => new() { ["Type"] = "Rsp", ["Manipulation"] = new JObject { ["Entry"] = entry, ["SubRace"] = "Midlander", ["Attribute"] = attribute } };
        var (rsp, rspAfter) = PlanShared(Shared(Rsp("MaleMinSize", 1.5), new JObject { ["Manipulations"] = new JArray(Rsp("maleminsize", 1.0)) }));
        Require(rsp.Hoists.Count == 1 && DefaultManipulations(rspAfter) is [JObject only] && (string?)only["Manipulation"]!["Attribute"] == "MaleMinSize",
            "a racial scaling entry whose attribute the default files spell in lower case is replaced there");
        // The loader reads an attribute only by name: one the default files write as its number is dropped, and it blocks.
        var (rspNumber, rspNumberAfter) = PlanShared(Shared(Rsp("MaleMinSize", 1.5), new JObject { ["Manipulations"] = new JArray(Rsp(0, 1.0)) }));
        Require(rspNumber.Empty && rspNumber.Stay == 2 && DefaultManipulations(rspNumberAfter) is [JObject zero] && (int?)zero["Manipulation"]!["Attribute"] == 0,
            $"a racial scaling entry whose attribute the default files write as a number stays, and so does theirs ({rspNumber.Stay})");

        var (shp, shpAfter) = PlanShared(Shared(Shp(new JObject()), new JObject { ["Manipulations"] = new JArray(Shp(new JObject { ["ConnectorCondition"] = "None", ["Entry"] = false })) }));
        Require(shp.Hoists.Count == 1 && DefaultManipulations(shpAfter) is [JObject { } shape] && shape["Manipulation"]!["ConnectorCondition"] is null,
            "a shape entry the default files write with its default condition spelled out is the same entry, and is replaced");

        var (id0, id0After) = PlanShared(Shared(Shp(new JObject()), new JObject { ["Manipulations"] = new JArray(Shp(new JObject { ["Id"] = 0, ["Entry"] = false })) }));
        Require(id0.Empty && id0.Stay == 2 && DefaultManipulations(id0After)!.Count == 1,
            "one for set 0 in the default files is another entry written with the same identity here: nothing moves over it");

        // Penumbra drops one whose entry it can't read, so the default files' entry for the same thing is the one that applies.
        foreach (var (entry, what) in new[] { ((JToken?)null, "no entry"), (5, "an entry that isn't an object") })
        {
            var dropped = ImcEntry(100, 1, 3);
            if (entry is null)
                ((JObject)dropped["Manipulation"]!).Remove("Entry");
            else
                dropped["Manipulation"]!["Entry"] = entry;
            var (edits, after) = PlanShared(Shared(dropped, new JObject { ["Manipulations"] = new JArray(ImcEntry(100, 1, 1)) }));
            Require(edits.Empty && DefaultManipulations(after) is [JObject kept] && (int?)kept["Manipulation"]!["Entry"]!["AttributeMask"] == 1,
                $"an IMC entry every option writes with {what} never moves over the default files' one");
        }

        // An attribute group never gives entries away, but one below is read: Penumbra writes an attribute's id as digits.
        var atr = new JObject { ["Type"] = "Atr", ["Manipulation"] = new JObject { ["Entry"] = true, ["Slot"] = "Body", ["Id"] = "5", ["Attribute"] = "atrx_tst" } };
        var underAttributes = SharedMeta(null,
            SharedGroup("Parts", "Multi", 0, SharedOption("Part", manipulations: new JArray(atr))),
            SharedGroup("Look", "Single", 1,
                SharedOption("One", manipulations: new JArray(Eqdp("Midlander", 3))), SharedOption("Two", manipulations: new JArray(Eqdp("Midlander", 3)))));
        Require(PlanShared(underAttributes).Edits.Hoists.Count == 1, "an attribute entry below with its id as digits, as Penumbra writes it, doesn't block");
        var plain = SharedMeta(null, SharedGroup("Lower", "Multi", 0, SharedOption("Other", manipulations: new JArray(Eqdp("Elezen", 3)))),
            SharedGroup("Look", "Single", 1,
                SharedOption("One", manipulations: new JArray(Eqdp("Midlander", 3))), SharedOption("Two", manipulations: new JArray(Eqdp("Midlander", 3)))));
        Require(PlanShared(plain).Edits.Hoists.Count == 1, "an entry about something else below doesn't block");
    }

    private static void AVariantGroupKeepsItsOwnFile()
    {
        var meta = SharedMeta(new JObject { ["Files"] = Files(("chara/a.mdl", "files/a.mdl")) }, new JObject
        {
            ["Name"] = "Variants", ["Type"] = "Single", ["Priority"] = 0,
            ["Description"] = InstantEdit.Services.PenumbraMods.ModOptionGroups.VariantGroupDescriptionPrefix + "Variants -> chara/a.mdl",
            ["Options"] = new JArray(
                SharedOption("One", Files(("chara/a.mdl", "files/a.mdl"), ("chara/b.tex", "files/b.tex"))),
                SharedOption("Two", Files(("chara/a.mdl", "files/a.mdl"), ("chara/b.tex", "files/b.tex")))),
        });
        var (edits, after) = PlanShared(meta);
        Require(edits.Hoists.Single().Key == SharedEntries.FileKey("chara/b.tex") && OptionFiles(after, 0, 0)!["chara/a.mdl"] is not null
                && OptionFiles(after, 0, 1)!["chara/a.mdl"] is not null,
            "a variant group this plugin made keeps its own file in every option, even one the default files repeat; its other shared entries move");
        Require(edits.Removals.Count == 0, "its own file is never taken out as a repeated copy");
    }

    /// <summary>Two options share a model, a third keeps its own where the default files' copy goes.</summary>
    private static TestModFolder OccupiedMod(bool stray)
        => SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Occupied",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("A", Files(("chara/x/p.mdl", "alt/p.mdl"))),
                SharedOption("B", Files(("chara/x/p.mdl", "alt/p.mdl"))),
                SharedOption("C", Files(("chara/x/p.mdl", stray ? "own/c.mdl" : "chara/x/p.mdl"))))),
        }, stray
            ? [("alt/p.mdl", "shared model"), ("own/c.mdl", "own model"), ("chara/x/p.mdl", "a stray file")]
            : [("alt/p.mdl", "shared model"), ("chara/x/p.mdl", "own model")]);

    private static void APlaceAnOldFileHoldsIsFilledOnceItMovesOut(string testRoot)
    {
        using var mod = OccupiedMod(stray: false);
        var before = ResolveOnDisk(mod);
        var files = Snapshot(mod);
        var plan = ScanShared(mod);
        Require(plan is { FilesToMove: 2, Merges: 0, FilesStaying: 0 } && plan.Edits.Hoists.Count == 1,
            $"the scan counts the place the third option's file leaves as a file moved ({plan.FilesToMove}, {plan.Merges}, {plan.FilesStaying})");
        var (store, cache) = TextureBackups(testRoot);
        var result = ApplyShared(mod, plan, testRoot, store: store, cache: cache);
        var meta = JObject.Parse(mod.ReadMeta());
        Require(result is { Problem: null, FilesMoved: 2, Blocked: 0, Locked: 0 } && mod.Text("chara/x/p.mdl") == "shared model"
                && mod.Text("Look/C/chara/x/p.mdl") == "own model" && !mod.Exists("alt/p.mdl")
                && PathNormalizer.SameRel(meta["DefaultData"]!["Files"]!["chara/x/p.mdl"]!.Value<string>()!, "chara/x/p.mdl"),
            $"the old file's bytes move out first, then the shared model takes its place ({result.Problem})");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "every pick resolves the same bytes");
        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && Snapshot(mod) == files, "restoring the backup puts the old file back in its place");

        using var refused = OccupiedMod(stray: false);
        var untouched = Snapshot(refused);
        var rejected = ApplyShared(refused, ScanShared(refused), testRoot, new FakeReloader { ReloadSucceeds = false });
        Require(rejected.Problem is not null && Snapshot(refused) == untouched, "when Penumbra rejects it, the old file gets its own bytes back");
    }

    private static void APlaceAStrayFileHoldsLeavesThatFileWhereItIs(string testRoot)
    {
        using var mod = OccupiedMod(stray: true);
        var before = ResolveOnDisk(mod);
        var plan = ScanShared(mod);
        Require(plan is { FilesStaying: 1 } && plan.Edits.Hoists.Count == 1 && plan.Files.Moves.All(m => !PathNormalizer.SameRel(m.FromRel, "alt/p.mdl")),
            $"a place a file nothing maps holds can't be filled: the scan says so ({plan.FilesStaying})");
        var result = ApplyShared(mod, plan, testRoot);
        var meta = JObject.Parse(mod.ReadMeta());
        Require(result is { Problem: null, Hoisted: 1, Blocked: 1 } && mod.Text("chara/x/p.mdl") == "a stray file" && mod.Text("alt/p.mdl") == "shared model"
                && mod.Exists("Look/C/chara/x/p.mdl") && !mod.Exists("own/c.mdl")
                && meta["DefaultData"]!["Files"]!["chara/x/p.mdl"]!.Value<string>() == "alt/p.mdl",
            $"the shared model stays where it is, the rest goes ahead ({result.Problem}, {result.Blocked})");
        Require(before.SequenceEqual(ResolveOnDisk(mod)), "every pick resolves the same bytes");
    }

    private static void RandomModsOnDiskResolveTheSame(string testRoot)
    {
        var random = new Random(20261213);
        string[] gamePaths = ["chara/q/p0.mdl", "chara/q/p1.mdl", "chara/q/p2.tex"];
        string[] rels = ["files/a.bin", "files/b.bin", "files/c.bin", "chara/q/p0.mdl", "chara/q/p1.mdl", "G0/O0/chara/q/p2.tex", "G1/O1/chara/q/p0.mdl", "misc/d.bin"];
        JObject Carrier(double odds)
        {
            var carrier = new JObject();
            var files = new JObject();
            foreach (var gamePath in gamePaths)
                if (random.NextDouble() < odds)
                    files[gamePath] = rels[random.Next(rels.Length)];
            if (files.Count > 0) carrier["Files"] = files;
            if (random.NextDouble() < 0.3) carrier["Manipulations"] = new JArray(Eqdp("Midlander", random.Next(2) + 1));
            return carrier;
        }

        int applied = 0, moving = 0, staying = 0, replacing = 0;
        for (var round = 0; round < 30; round++)
        {
            var groups = new List<JObject>();
            var groupCount = random.Next(1, 4);
            for (var g = 0; g < groupCount; g++)
            {
                var single = random.NextDouble() < 0.7;
                var options = Enumerable.Range(0, random.Next(2, 4)).Select(o => Carrier(single ? 0.7 : 0.4).With("Name", $"O{o}")).ToArray();
                foreach (var option in options.Skip(1).Where(_ => random.NextDouble() < 0.4))
                    if (options[0]["Files"] is { } copied) option["Files"] = copied.DeepClone();
                groups.Add(SharedGroup($"G{g}", single ? "Single" : "Multi", random.Next(2), options));
            }
            var meta = new JObject { ["FileVersion"] = 4, ["Name"] = $"Random {round}", ["Groups"] = new JArray(groups) };
            if (random.NextDouble() < 0.5) meta["DefaultData"] = Carrier(0.4);
            using var mod = SharedMod(meta, rels.Select(rel => (rel, $"bytes {random.Next(3)}")).ToArray());
            var before = ResolveOnDisk(mod);
            var plan = ScanShared(mod);
            if (plan.Empty)
                continue;
            var files = Snapshot(mod);
            replacing += plan.Files.Moves.Any(m => mod.Exists(m.ToRel) && mod.Text(m.ToRel) != mod.Text(m.FromRel)) ? 1 : 0;
            var (store, cache) = TextureBackups(testRoot);
            var result = ApplyShared(mod, plan, testRoot, store: store, cache: cache);
            var leftovers = Directory.EnumerateFiles(mod.Path, "*" + PenumbraModMeta.TempSuffix, SearchOption.AllDirectories).Count();
            var after = ResolveOnDisk(mod);
            if (result.Problem is not null || leftovers > 0 || !before.SequenceEqual(after))
            {
                Require(false, $"random mod {round} on disk resolves the same after the click ({result.Problem}, {leftovers} temp files, "
                               + $"{Oracle.FirstDifference(before, after)})\n{meta}");
                return;
            }
            var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
            if (restored.Skipped.Count > 0 || Snapshot(mod) != files)
            {
                Require(false, $"random mod {round}: its backup puts every file back ({string.Join(", ", restored.Skipped)})\n{meta}");
                return;
            }
            applied++;
            moving += result.FilesMoved > 0 ? 1 : 0;
            staying += plan.FilesStaying > 0 ? 1 : 0;
        }
        Require(applied >= 10 && moving >= 5 && replacing >= 1,
            $"random mods on disk resolve the same after the click and their backups put them back ({applied} applied, {moving} moved files, "
            + $"{replacing} filled a place an old file held, {staying} kept a file in place)");
    }

    private static void ACancelledApplyLeavesTheModAsItWas(string testRoot)
    {
        using var mod = LockMod();
        var before = Snapshot(mod);
        var folders = Folders(mod);
        var plan = ScanShared(mod);
        using var stop = new CancellationTokenSource();
        var cancelled = false;
        try
        {
            ApplyShared(mod, plan, testRoot, onOwner: action =>
            {
                stop.Cancel();   // once the files are copied
                action();
                return Task.CompletedTask;
            }, token: stop.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Require(cancelled && Snapshot(mod) == before, "a stop after the copies leaves meta.json and every file as they were, no copy left");
        Require(Folders(mod) == folders, "and no folder made for the copies");
    }

    private static void AMappingMadeSinceOntoAPlaceToFillIsRefused(string testRoot)
    {
        // As OccupiedMod, with another group the user maps a model in after the scan: onto the old file whose place is filled.
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Occupied later",
            ["Groups"] = new JArray(
                SharedGroup("Look", "Single", 0,
                    SharedOption("A", Files(("chara/x/p.mdl", "alt/p.mdl"))), SharedOption("B", Files(("chara/x/p.mdl", "alt/p.mdl"))),
                    SharedOption("C", Files(("chara/x/p.mdl", "chara/x/p.mdl")))),
                SharedGroup("Extras", "Multi", 0, SharedOption("Q"))),
        }, ("alt/p.mdl", "shared model"), ("chara/x/p.mdl", "own model"));
        var plan = ScanShared(mod);
        var changed = JObject.Parse(mod.ReadMeta());
        changed["Groups"]![1]!["Options"]![0]!["Files"] = Files(("chara/y/q.mdl", "chara/x/p.mdl"));
        mod.Meta(changed.ToString());
        var files = Snapshot(mod);
        var folders = Folders(mod);
        var result = ApplyShared(mod, plan, testRoot);
        Require(plan.Edits.Hoists.Count == 1 && result.Problem == SharedEntries.ChangedMessage && Snapshot(mod) == files && Folders(mod) == folders,
            $"a mapping of the old file made after the scan refuses the click: the mod, its files and folders are exactly as before ({result.Problem})");
    }

    /// <summary>OccupiedMod's old file held while it should be put back: first held from the first owner-thread call on.</summary>
    private static FileStream HoldPlace(TestModFolder mod) => new(Path.Combine(mod.Path, "chara", "x", "p.mdl"), FileMode.Open, FileAccess.Read, FileShare.None);

    private static void AFailedPutBackAfterPenumbraRefusesKeepsTheBackup(string testRoot)
    {
        using var mod = OccupiedMod(stray: false);
        var files = Snapshot(mod);
        var (store, cache) = TextureBackups(testRoot);
        FileStream? held = null;
        var calls = 0;
        SharedResult result;
        try
        {
            // Held from the refresh after Penumbra's refusal, and still held once the change is recorded.
            result = ApplyShared(mod, ScanShared(mod), testRoot, new FakeReloader { ReloadSucceeds = false }, store: store, cache: cache, onOwner: action =>
            {
                if (++calls == 3)
                    held = HoldPlace(mod);
                action();
                return Task.CompletedTask;
            });
        }
        finally
        {
            held?.Dispose();
        }
        Require(result.Problem == SharedEntries.PartWay && mod.Text("chara/x/p.mdl") == "shared model" && mod.Text("Look/C/chara/x/p.mdl") == "own model",
            $"an old file that can't be put back is named, and the copy holding its bytes stays ({result.Problem})");
        var entries = store.For(mod.Path);
        Require(entries.Count == 1, "the change is in the backups, though the file was still held when it was recorded");
        var plain = store.Restore(entries[0].Id, mod.Path, cache, new FakeReloader());
        Require(plain.Skipped.Count == 0 && Snapshot(mod) == files,
            $"the file held then is recorded as holding what the run wrote there, so a restore once it is free gives back the exact files ({string.Join(", ", plain.Skipped)})");
    }

    private static void AFailedPutBackOnCancelSaysSo(string testRoot)
    {
        using var mod = OccupiedMod(stray: false);
        var files = Snapshot(mod);
        var (store, cache) = TextureBackups(testRoot);
        using var stop = new CancellationTokenSource();
        FileStream? held = null;
        SharedResult? result = null;
        var threw = false;
        try
        {
            result = ApplyShared(mod, ScanShared(mod), testRoot, store: store, cache: cache, token: stop.Token, onOwner: action =>
            {
                if (!stop.IsCancellationRequested)
                {
                    stop.Cancel();
                    held = HoldPlace(mod);
                }
                action();
                return Task.CompletedTask;
            }, onLog: line =>
            {
                if (line.Contains("could not be put back", StringComparison.Ordinal))
                {
                    held?.Dispose();   // let go once given up on, so the backup can read it
                    held = null;
                }
            });
        }
        catch (OperationCanceledException)
        {
            threw = true;
        }
        finally
        {
            held?.Dispose();
        }
        Require(!threw && result?.Problem == SharedEntries.PartWay && mod.Text("Look/C/chara/x/p.mdl") == "own model",
            $"a stop that leaves an old file changed says so rather than stopping quietly, and keeps its bytes' copy ({result?.Problem})");
        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && Snapshot(mod) == files, "its backup puts the mod back exactly");
    }

    private static void AFileChangedSinceTheScanIsRefused(string testRoot)
    {
        using var mod = SharedMod(new JObject
        {
            ["FileVersion"] = 4, ["Name"] = "Changed",
            ["Groups"] = new JArray(SharedGroup("Look", "Single", 0,
                SharedOption("One", Files(("chara/p1.mdl", "Look/One/chara/p1.mdl"))),
                SharedOption("Two", Files(("chara/p1.mdl", "Look/Two/chara/p1.mdl"))))),
        }, ("Look/One/chara/p1.mdl", "same model"), ("Look/Two/chara/p1.mdl", "same model"));
        var plan = ScanShared(mod);
        mod.File("Look/Two/chara/p1.mdl", "a model changed since"u8.ToArray());
        var before = Snapshot(mod);
        var result = ApplyShared(mod, plan, testRoot);
        Require(plan.Edits.Hoists.Count == 1 && result.Problem == SharedEntries.ChangedMessage && Snapshot(mod) == before,
            $"a copy that changed after the scan no longer counts as the same file: nothing is changed ({result.Problem})");
    }

    private static void AnOldFileChangedAfterItsBackupStays(string testRoot)
    {
        using var mod = LockMod();
        var once = false;
        var result = ApplyShared(mod, ScanShared(mod), testRoot, onOwner: action =>
        {
            if (!once)
                File.WriteAllText(Path.Combine(mod.Path, "old", "stray.bin"), "written again after the backup");
            once = true;
            action();
            return Task.CompletedTask;
        });
        Require(result is { Problem: null, Unused: 0 } && mod.Text("old/stray.bin") == "written again after the backup" && !mod.Exists("old/shared.mdl"),
            $"an unused file changed after it was backed up stays ({result.Problem}, {result.Unused})");
    }

    private static void ABackupHeldAtFirstIsTakenOnceFree(string testRoot)
    {
        using var mod = LockMod();
        var files = Snapshot(mod);
        var plan = ScanShared(mod);
        var (store, cache) = TextureBackups(testRoot);
        FileStream? held = new(Path.Combine(mod.Path, "old", "shared.mdl"), FileMode.Open, FileAccess.Read, FileShare.None);
        SharedResult result;
        try
        {
            // No wait at all: the backup fails at once, and the file is let go as soon as that is noted.
            result = ApplyShared(mod, plan, testRoot, store: store, cache: cache, budget: new LockBudget(TimeSpan.Zero), onLog: line =>
            {
                if (line.Contains("old/shared.mdl", StringComparison.Ordinal))
                {
                    held?.Dispose();
                    held = null;
                }
            });
        }
        finally
        {
            held?.Dispose();
        }
        Require(result is { Problem: null, Locked: 0, Blocked: 0 } && mod.Exists("chara/p1.mdl") && !mod.Exists("old/shared.mdl"),
            $"a file held when it was first backed up is backed up once free and then removed ({result.Problem}, {result.Locked})");
        var restored = store.Restore(store.For(mod.Path).Single().Id, mod.Path, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && Snapshot(mod) == files, "and its backup puts it back");
    }

    private static void ANewCopyHeldDuringRollbackIsDeletedLater(string testRoot)
    {
        using var mod = LockMod();
        var before = Snapshot(mod);
        var settings = new StudioSettings();
        FileStream? held = null;
        SharedResult result;
        try
        {
            result = ApplyShared(mod, ScanShared(mod), testRoot, new FakeReloader { ReloadSucceeds = false }, settings, onOwner: action =>
            {
                held ??= new FileStream(Path.Combine(mod.Path, "chara", "p1.mdl"), FileMode.Open, FileAccess.Read, FileShare.None);
                action();
                return Task.CompletedTask;
            });
        }
        finally
        {
            held?.Dispose();
        }
        Require(result.Problem is not null && settings.PendingCleanup.Any(p => p.RelPath == "chara/p1.mdl") && mod.Exists("old/shared.mdl"),
            $"a new copy held when Penumbra's refusal is undone waits for clean-up ({result.Problem})");
        PendingCleanup.RetryAsync(settings, _ => false, CancellationToken.None).GetAwaiter().GetResult();
        Require(Snapshot(mod) == before, "and once free the mod is exactly as it was");
    }

    private static void ARunAgainMovesWhatAHeldFileLeft(string testRoot)
    {
        using var mod = LockMod();
        var before = ResolveOnDisk(mod);
        SharedResult first;
        using (new FileStream(Path.Combine(mod.Path, "old", "one.tex"), FileMode.Open, FileAccess.Read, FileShare.None))
            first = ApplyShared(mod, ScanShared(mod), testRoot);
        var again = ScanShared(mod);
        Require(first.Locked == 1 && !again.Empty && again.Edits.Empty && again is { FilesToMove: 1, Merges: 0 },
            $"once the held file is free the next scan offers to move it, with no entry left to move ({again.FilesToMove}, {again.Merges}, {again.Unused})");
        var second = ApplyShared(mod, again, testRoot);
        var used = PendingCleanup.ReferencedBy(mod.Path)!;
        var unmapped = Directory.EnumerateFiles(mod.Path, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(mod.Path, path).Replace('\\', '/'))
            .Where(rel => rel.Contains('/') && !rel.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase) && !used.Contains(rel)).ToList();
        Require(second is { Problem: null, FilesMoved: 1, Hoisted: 0, Locked: 0 } && mod.Exists("Look/One/chara/p2.tex") && !mod.Exists("old/one.tex")
                && unmapped.Count == 0 && before.SequenceEqual(ResolveOnDisk(mod)),
            $"the second run moves it, every pick resolves the same and no file is left unmapped ({second.Problem}, {string.Join(", ", unmapped)})");
        Require(ScanShared(mod).Empty, "a third scan finds nothing at all");
    }

    private static void ARunAgainSweepsAnOldFileLeftBehind(string testRoot)
    {
        // What a run leaves when an old file's backup never succeeds though its mappings moved: the file, unmapped.
        using var mod = LockMod();
        ApplyShared(mod, ScanShared(mod), testRoot);
        mod.File("old/shared.mdl", "shared"u8.ToArray());
        var again = ScanShared(mod);
        Require(again is { Unused: 1, FilesToMove: 0 } && !again.Empty, $"the next scan counts the file left behind as unused ({again.Unused})");
        var result = ApplyShared(mod, again, testRoot);
        Require(result is { Problem: null, Unused: 1 } && !mod.Exists("old/shared.mdl"), $"and the next run removes it ({result.Problem}, {result.Unused})");
    }

    // ── The oracle ───────────────────────────────────────────────────────────

    /// <summary>
    /// Penumbra's resolution of one mod, written out on its own: groups by descending priority, the later group first on a
    /// tie; in a Multi group options by descending priority, the earlier first on a tie; one option of a Single group, one
    /// container of a Combining group; the default files last. In each the files, then the swaps, then the manipulations,
    /// the first writer of a game path or a manipulation's subject winning.
    /// </summary>
    private static class Oracle
    {
        public static List<string> ResolveAll(JObject meta, Func<string, string> content)
        {
            var groups = (meta["Groups"] as JArray)?.OfType<JObject>().ToList() ?? [];
            var picks = new List<List<int[]>> { new() };
            foreach (var group in groups)
            {
                var choices = Choices(group);
                picks = picks.SelectMany(pick => choices.Select(choice => new List<int[]>(pick) { choice })).ToList();
            }
            return picks.Select(pick => Resolve(meta, groups, pick, content)).ToList();
        }

        public static string FirstDifference(List<string> before, List<string> after)
        {
            for (var i = 0; i < Math.Min(before.Count, after.Count); i++)
                if (before[i] != after[i])
                    return $"pick {i}: before {before[i]} / after {after[i]}";
            return before.Count == after.Count ? "none" : "a different number of picks";
        }

        private static List<int[]> Choices(JObject group)
        {
            var type = ((string?)group["Type"])?.ToLowerInvariant();
            var options = (group["Options"] as JArray)?.Count ?? 0;
            var containers = (group["Containers"] as JArray)?.Count ?? 0;
            return type switch
            {
                "single" when options > 0     => Enumerable.Range(0, options).Select(i => new[] { i }).ToList(),
                "combining" when containers > 0 => Enumerable.Range(0, containers).Select(i => new[] { i }).ToList(),
                "single" or "combining"       => new List<int[]> { Array.Empty<int>() },
                _                             => Enumerable.Range(0, 1 << options).Select(mask => Enumerable.Range(0, options).Where(i => (mask & 1 << i) != 0).ToArray()).ToList(),
            };
        }

        private static string Resolve(JObject meta, List<JObject> groups, List<int[]> pick, Func<string, string> content)
        {
            var resolved = new SortedDictionary<string, string>(StringComparer.Ordinal);
            void Add(JToken? carrier)
            {
                if (carrier is not JObject c)
                    return;
                if (c["Files"] is JObject files)
                    foreach (var p in files.Properties())
                        resolved.TryAdd("path " + Normal(p.Name), "file " + content((string)p.Value!));
                if (c["FileSwaps"] is JObject swaps)
                    foreach (var p in swaps.Properties())
                        resolved.TryAdd("path " + Normal(p.Name), "swap " + Normal((string)p.Value!));
                if (c["Manipulations"] is JArray manipulations)
                    foreach (var m in manipulations.OfType<JObject>())
                        if (Subject(m["Type"], m["Manipulation"] as JObject) is { } subject)
                            resolved.TryAdd("meta " + subject, m.ToString(Formatting.None));
            }

            var order = Enumerable.Range(0, groups.Count)
                .OrderByDescending(i => (int?)groups[i]["Priority"] ?? 0).ThenByDescending(i => i);
            foreach (var index in order)
            {
                var group = groups[index];
                var options = group["Options"] as JArray ?? [];
                switch (((string?)group["Type"])?.ToLowerInvariant())
                {
                    case "single":
                        foreach (var i in pick[index]) Add(options[i]);
                        break;
                    case "multi":
                        foreach (var i in pick[index].OrderByDescending(o => (int?)options[o]["Priority"] ?? 0).ThenBy(o => o)) Add(options[i]);
                        break;
                    case "combining":
                        foreach (var i in pick[index]) Add(group["Containers"]![i]);
                        break;
                    case "imc":
                        var mask = (int?)group["DefaultEntry"]?["AttributeMask"] ?? 0;
                        foreach (var i in pick[index]) mask ^= (int?)options[i]["AttributeMask"] ?? 0;
                        if (Subject("Imc", group["Identifier"] as JObject, withEntry: false) is { } identifier)
                            resolved.TryAdd("meta " + identifier, "imc mask " + mask);
                        break;
                }
            }
            Add(meta["DefaultData"]);
            return string.Join("; ", resolved.Select(r => $"{r.Key} = {r.Value}"));
        }

        private static string Normal(string gamePath) => gamePath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

        /// <summary>
        /// What Penumbra's mod loader takes a manipulation to be about, worked out here on its own, or null for one it drops
        /// whole: per type the fields its identifier keeps (one left out at its default), an enum only by its name in any case
        /// of the letters, a number as a JSON number or text it parses, an entry it can read, and the checks it makes. A field
        /// or a name this doesn't know throws, so a case it can't judge fails rather than passes.
        /// </summary>
        private static string? Subject(JToken? type, JObject? body, bool withEntry = true)
        {
            if (type is not JValue { Type: JTokenType.String } || body is null)
                return null;   // skipped: no type as text, or nothing to read
            var kind = ((string)type!).ToLowerInvariant();
            if (kind == "globaleqp")
                throw new InvalidOperationException("the oracle can't read a global EQP manipulation");
            if (kind is not ("imc" or "eqdp" or "eqp" or "est" or "gmp" or "rsp" or "atch" or "shp" or "atr"))
                return null;   // no type of Penumbra's
            if (withEntry && !EntryRead(kind, body["Entry"]))
                return null;
            string? objectType = null;
            if (kind == "imc")
            {
                objectType = Value(kind, "ObjectType", body["ObjectType"] ?? throw new InvalidOperationException("the oracle can't read an IMC manipulation without its type"));
                if (objectType is null)
                    return null;
            }
            (string[] Kept, string[] Ignored) fields = kind switch
            {
                "eqdp" or "est" => (["Gender", "Race", "SetId", "Slot"], []),
                "eqp"           => (["SetId", "Slot"], []),
                "gmp"           => (["SetId"], []),
                "rsp"           => (["SubRace", "Attribute"], []),
                "atch"          => (["Gender", "Race", "Type", "Index"], []),
                "shp"           => (["Slot", "Id", "Shape", "ConnectorCondition", "GenderRaceCondition"], []),
                "atr"           => (["Slot", "Id", "Attribute", "GenderRaceCondition"], []),
                _ when objectType is "equipment" or "accessory" => (["ObjectType", "PrimaryId", "Variant", "EquipSlot"], ["SecondaryId", "BodySlot"]),
                _ when objectType is "demihuman"                => (["ObjectType", "PrimaryId", "Variant", "SecondaryId", "EquipSlot"], ["BodySlot"]),
                _                                               => (["ObjectType", "PrimaryId", "Variant", "SecondaryId"], ["EquipSlot", "BodySlot"]),
            };
            foreach (var p in body.Properties())
                if (p.Name != "Entry" && !fields.Kept.Contains(p.Name) && !fields.Ignored.Contains(p.Name))
                    throw new InvalidOperationException($"the oracle doesn't know the field {p.Name} of a {type} manipulation");
            var values = new Dictionary<string, string>();
            foreach (var field in fields.Kept)
            {
                var value = body[field] is { } token ? Value(kind, field, token) : Defaults.GetValueOrDefault(kind + "." + field, "0");
                if (value is null)
                    return null;   // one field it can't read drops the whole entry
                values[field] = value;
            }
            return Valid(kind, objectType, body, values) ? kind + "|" + string.Join("|", fields.Kept.Select(f => f + "=" + values[f])) : null;
        }

        /// <summary>The checks Penumbra makes of what it read; an NPC's race throws (not judged here).</summary>
        private static bool Valid(string kind, string? objectType, JObject body, Dictionary<string, string> values)
        {
            string[] gear = ["3", "4", "5", "7", "8", "9", "10", "11", "12", "14"];
            bool Player() => values["Gender"] is "1" or "2" ? values["Race"] != "0"
                : values["Gender"] == "0" ? false : throw new InvalidOperationException("the oracle can't judge an NPC's race");
            bool Condition()
            {
                var genderRace = int.Parse(values["GenderRaceCondition"]);
                return genderRace == 0 || genderRace % 100 == 1 && genderRace / 100 is >= 1 and <= 18;
            }
            bool Text(string field, string prefix) => values[field].StartsWith(prefix, StringComparison.Ordinal) && System.Text.Encoding.UTF8.GetByteCount(values[field]) is >= 6 and <= 30;
            switch (kind)
            {
                case "eqdp": return Player() && gear.Contains(values["Slot"]);
                case "est":  return Player();
                case "eqp":  return values["Slot"] is "3" or "4" or "5" or "7" or "8";
                case "rsp":  return values["SubRace"] != "0" && values["Attribute"] != "14";
                case "atch": return Player() && values["Type"].Length is >= 1 and <= 4 && values["Index"] != "65535";
                case "atr":  return Text("Attribute", "atrx_") && (values["Slot"] != "unknown" || values["Id"] == "none") && Condition();
                case "shp":
                    var fits = values["ConnectorCondition"] switch
                    {
                        "1" => values["Slot"] is "1" or "2" or "unknown",
                        "2" => values["Slot"] is "1" or "3" or "unknown",
                        "3" => values["Slot"] is "3" or "4" or "unknown",
                        _   => true,
                    };
                    return Text("Shape", "shpx_") && (values["Slot"] != "unknown" || values["Id"] == "none") && Condition() && fits;
                case "imc":
                    if (int.Parse(values["Variant"]) > 255)
                        return false;
                    if (objectType is "equipment" or "accessory")
                        return gear.Contains(values["EquipSlot"]) && (body["SecondaryId"] is not { } secondary || Value(kind, "SecondaryId", secondary) == "0");
                    if (objectType is "demihuman")
                        return gear.Contains(values["EquipSlot"]);
                    var id = int.Parse(values["PrimaryId"]);
                    return (body["EquipSlot"] is not { } slot || Value(kind, "EquipSlot", slot) == "0") && !(id / 100 is 3 or 16 or 18 or 26 or 30 or 31 && id % 100 > 50);
                default:
                    return true;
            }
        }

        /// <summary>Whether the loader reads a manipulation's entry: a number in range, a true or false, an object whose numbers fit, an attachment's bone.</summary>
        private static bool EntryRead(string kind, JToken? entry)
        {
            static bool Number(JToken? token, ulong max)
                => token is JValue { Type: JTokenType.Integer or JTokenType.String } value
                   && ulong.TryParse(Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Integer,
                       System.Globalization.CultureInfo.InvariantCulture, out var number) && number <= max;
            return kind switch
            {
                "eqdp" or "est" => Number(entry, ushort.MaxValue),
                "eqp"           => Number(entry, ulong.MaxValue),
                "rsp"           => entry is JValue { Type: JTokenType.Integer or JTokenType.Float }
                                   || entry is JValue { Type: JTokenType.String } text
                                   && double.TryParse((string)text!, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _),
                "shp" or "atr"  => entry is JValue { Type: JTokenType.Boolean } || entry is JValue { Type: JTokenType.String } flag && (string)flag! is "true" or "True" or "false" or "False",
                "imc"           => entry is JObject imc && new[] { "MaterialId", "DecalId", "VfxId", "MaterialAnimationId", "SoundId" }.All(f => imc[f] is null || Number(imc[f], byte.MaxValue))
                                   && (imc["AttributeMask"] is null || Number(imc["AttributeMask"], ushort.MaxValue)),
                "gmp"           => entry is JObject,
                "atch"          => entry is JObject atch && atch["Bone"] is JValue { Type: JTokenType.String } bone && ((string)bone!).Length is > 0 and <= 34,
                _               => true,
            };
        }

        /// <summary>What a field left out counts as, where it isn't 0.</summary>
        private static readonly Dictionary<string, string> Defaults = new()
        {
            ["rsp.Attribute"] = "14", ["shp.Slot"] = "unknown", ["atr.Slot"] = "unknown", ["shp.Id"] = "none", ["atr.Id"] = "none",
        };

        private static readonly Dictionary<string, string> EquipSlotNumbers = new()
        {
            ["Unknown"] = "0", ["MainHand"] = "1", ["OffHand"] = "2", ["Head"] = "3", ["Body"] = "4", ["Hands"] = "5", ["Legs"] = "7", ["Feet"] = "8",
            ["Ears"] = "9", ["Neck"] = "10", ["Wrists"] = "11", ["RFinger"] = "12", ["LFinger"] = "14",
        };

        private static readonly Dictionary<string, string> HumanSlotNumbers = new()
            { ["Unknown"] = "unknown", ["Head"] = "0", ["Body"] = "1", ["Hands"] = "2", ["Legs"] = "3", ["Feet"] = "4" };

        /// <summary>Penumbra's names for the enum fields the cases use, at their numbers, by field (or type and field).</summary>
        private static readonly Dictionary<string, Dictionary<string, string>> Named = new()
        {
            ["Gender"] = new() { ["Unknown"] = "0", ["Male"] = "1", ["Female"] = "2", ["MaleNpc"] = "3", ["FemaleNpc"] = "4" },
            ["Race"] = new()
            {
                ["Unknown"] = "0", ["Midlander"] = "1", ["Highlander"] = "2", ["Elezen"] = "3", ["Lalafell"] = "4", ["Miqote"] = "5", ["Roegadyn"] = "6",
                ["AuRa"] = "7", ["Hrothgar"] = "8", ["Viera"] = "9",
            },
            ["Slot"] = EquipSlotNumbers,
            ["EquipSlot"] = EquipSlotNumbers,
            ["est.Slot"] = new() { ["Hair"] = "hair", ["Face"] = "face", ["Body"] = "body", ["Head"] = "head" },
            ["shp.Slot"] = HumanSlotNumbers,
            ["atr.Slot"] = HumanSlotNumbers,
            ["SubRace"] = new() { ["Unknown"] = "0", ["Midlander"] = "1", ["Highlander"] = "2", ["Raen"] = "11", ["Xaela"] = "12" },
            ["rsp.Attribute"] = new() { ["MaleMinSize"] = "0", ["MaleMaxSize"] = "1", ["FemaleMinSize"] = "4", ["FemaleMaxSize"] = "5", ["NumAttributes"] = "14" },
            ["ConnectorCondition"] = new() { ["None"] = "0", ["Wrists"] = "1", ["Waist"] = "2", ["Ankles"] = "3" },
            ["ObjectType"] = new() { ["Equipment"] = "equipment", ["Accessory"] = "accessory", ["DemiHuman"] = "demihuman", ["Monster"] = "monster", ["Weapon"] = "weapon" },
        };

        /// <summary>A field as the loader reads it, or null when it can't: an enum by its name only, a number as a JSON number or text.</summary>
        private static string? Value(string kind, string field, JToken token)
        {
            if (field is "Shape" or "Attribute" && kind is "shp" or "atr" || field == "Type" && kind == "atch")
                return token.Type == JTokenType.String ? (string)token! : null;   // read as written
            if (Named.TryGetValue($"{kind}.{field}", out var names) || Named.TryGetValue(field, out names))
            {
                if (token.Type != JTokenType.String)
                    return null;
                var text = (string)token!;
                foreach (var (name, number) in names)
                    if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
                        return number;
                if (text.All(char.IsAsciiDigit) || names.Keys.Any(name => string.Equals(name, text.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return null;   // its number as text, or a name with spaces: no name of the enum
                throw new InvalidOperationException($"the oracle doesn't know the {field} {text}");
            }
            var digits = token is JValue { Type: JTokenType.Integer or JTokenType.String } value
                ? Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            return ulong.TryParse(digits, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed <= ushort.MaxValue
                ? parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        }
    }
}

internal static class SharedJson
{
    /// <summary>Sets a property and returns the object, for fixtures written inline.</summary>
    public static JObject With(this JObject obj, string key, JToken value)
    {
        obj[key] = value;
        return obj;
    }

    /// <summary>The object with another's properties set on it, for fixtures written inline.</summary>
    public static JObject Merged(this JObject obj, JObject other)
    {
        foreach (var p in other.Properties())
            obj[p.Name] = p.Value.DeepClone();
        return obj;
    }

    /// <summary>A mod file's text.</summary>
    public static string Text(this TestModFolder mod, string relPath) => File.ReadAllText(Path.Combine(mod.Path, relPath));
}
