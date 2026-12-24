using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Animation;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Animation items of the Build window: where an emote's files go for each race (through the game's
/// PAP load table), what is kept in the settings, and the timelines an emote offers.
/// </summary>
internal static class AnimationPackScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "AnimationPack");
        Directory.CreateDirectory(root);

        PapAndTmbPaths();
        EveryTickedRaceGetsItsPath();
        BorrowedRacesShareOneFile();
        EmptyRacesMeansAll();
        TimelineRacesOverrideItemRaces();
        TmbIsWrittenOnce();
        NoFilesNoPlans();
        OldSettingsHaveNoAnimations();
        AnimationSubjectKeys();
        TimelineRefsSayWhatCanBeReplaced();
        AnimationFileCheckReadsMagic(root);
        AnimationItemIsCopiedToEveryPath(root);
        UnsafeKeysPlanNothing();
        PathsTheGameLacksAreFound();
        UntickedRacesSharingAFileAreNamed();
        AnimationKeysWaitForTheEmoteList();
        OptionsPlanTheirOwnFiles();
        SeveralFilesMakeOptions();
        FilesSharingAnOptionNameKeepTheirOwn();
        AnEmoteMovedIntoAnOptionTakesItsFiles();
    }

    private static (PortSession Session, PortItem Item) WaveSession()
    {
        var target = new AnimationTarget(AnimationSubject.EmoteTag | 903, "Wave", 0, "/wave", [new AnimationTimelineRef(2, "emote/wave_loop", "Loop", true, null)]);
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.LoadedForRegression();
        var item = new PortItem(new AnimationSubject(target)) { Animation = AnimationSetup.For(target) };
        session.Items.Add(item);
        return (session, item);
    }

    private static void FilesSharingAnOptionNameKeepTheirOwn()
    {
        var (session, item) = WaveSession();
        var row = item.Animation!.Timelines[0];
        var group = session.SpreadAnimations(item, row, [@"C:\a\Wave.pap", @"C:\a\Wave_loop.pap", @"C:\a\Slow_loop.pap"]);
        Require(row.Changes.Count == 3 && group.Options.Select(o => o.Name).SequenceEqual(["Wave", "Wave_loop", "Slow"]),
            $"two files that would share an option each get one ({string.Join(", ", group.Options.Select(o => o.Name))})");
    }

    private static void AnEmoteMovedIntoAnOptionTakesItsFiles()
    {
        foreach (bool merged in new[] { false, true })
        {
            var (session, item) = WaveSession();
            var row = item.Animation!.Timelines[0];
            var group = session.SpreadAnimations(item, row, [@"C:\a\Big.pap", @"C:\a\Small.pap"]);
            row.Changes[0].Races = ["0201"];
            string big = PackPlace.Of(group.Id, group.Options[0].Id), small = PackPlace.Of(group.Id, group.Options[1].Id);
            if (merged)
            {
                var into = session.AddOption(group, "Into")!;
                Require(session.SetPlace(item, PackPlace.Of(group.Id, into.Id)), "the emote goes into an option without files");
                session.Move([new PackEntry(group.Id, group.Options[0].Id, "Big")], new PackDrop(PackPlace.Of(group.Id, into.Id), null, DropAt.Into));
            }
            else
                Require(session.SetPlace(item, big), "an emote without its own file goes into an option that has one");
            Require(row.PapSource == @"C:\a\Big.pap" && row.Races is ["0201"] && row.Changes.Count == 1 && row.Changes[0].Place == small
                    && row.Changes[0].Races?.Count == PortSession.AllRaceCodes.Count,
                $"the option's file is the emote's own there, and the other option keeps its races ({merged}; {row.PapSource}; {row.Changes.Count})");
        }

        var (other, emote) = WaveSession();
        var line = emote.Animation!.Timelines[0];
        var options = other.SpreadAnimations(emote, line, [@"C:\a\Big.pap", @"C:\a\Small.pap"]);
        other.SetPlace(emote, PackPlace.Of(options.Id, options.Options[0].Id));
        line.Changes.Add(new AnimationChange { Place = PackPlace.Default, PapSource = @"C:\a\Plain.pap" });
        other.RemoveOption(options, options.Options[0]);
        Require(line.PapSource == @"C:\a\Big.pap" && line.Changes.Count == 1, "back in the default files, its own file wins over the one there");
    }

    private static void OptionsPlanTheirOwnFiles()
    {
        var setup = Setup("emote/joy", @"C:\a\x.pap", "", "0101", "0201");
        setup.Timelines[0].Changes.Add(new AnimationChange { Place = "red", PapSource = @"C:\a\red.pap", TmbSource = @"C:\a\red.tmb" });
        setup.Timelines[0].Changes.Add(new AnimationChange { Place = "blue", PapSource = @"C:\a\blue.pap", Races = ["0201"] });
        setup.Timelines[0].Changes.Add(new AnimationChange { Place = "green" });
        var plans = AnimationPathPlanner.Plan(setup, new[] { "0101", "0201" }, Identity);
        string At(string? place) => string.Join(",", plans.Where(p => p.Place == place).Select(p => $"{Path.GetFileName(p.Source)}:{string.Join("+", p.Races)}"));
        Require(At(null) == "x.pap:0101,x.pap:0201" && At("red") == "red.tmb:0101+0201,red.pap:0101,red.pap:0201" && At("blue") == "blue.pap:0201" && At("green") == "",
            $"an option's own files are planned at the timeline's paths, for its races unless it has some of its own ({At(null)}; {At("red")}; {At("blue")})");
        Require(setup.FileCount == 4, "they count as the item's files");
        var copy = setup.Clone();
        copy.Timelines[0].Changes[0].PapSource = "";
        Require(setup.Timelines[0].Changes[0].PapSource.Length > 0, "a copied set-up has its own");
    }

    private static void SeveralFilesMakeOptions()
    {
        var target = new AnimationTarget(AnimationSubject.EmoteTag | 902, "Wave", 0, "/wave",
            [new AnimationTimelineRef(1, "emote/wave_start", "Start", true, null), new AnimationTimelineRef(2, "emote/wave_loop", "Loop", true, null)]);
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.LoadedForRegression();
        var item = new PortItem(new AnimationSubject(target)) { Animation = AnimationSetup.For(target) };
        session.Items.Add(item);
        var (start, loop) = (item.Animation!.Timelines[0], item.Animation.Timelines[1]);

        var group = session.SpreadAnimations(item, start, [@"C:\a\Big_start.pap", @"C:\a\Small_start.pap"]);
        Require(session.Groups.Single() == group && group is { Name: "Wave", Multi: false } && group.Options.Select(o => o.Name).SequenceEqual(["Big", "Small"]) && start.Changes.Count == 2,
            $"several files make a group with an option for each ({string.Join(", ", group.Options.Select(o => o.Name))})");
        session.SpreadAnimations(item, loop, [@"C:\a\Small_loop.pap", @"C:\a\Big_loop.pap", @"C:\a\Slow.pap"]);
        string Of(string option) => PackPlace.Of(group.Id, group.Options.Single(o => o.Name == option).Id);
        Require(session.Groups.Count == 1 && group.Options.Count == 3 && loop.Changes.Single(c => c.Place == Of("Big")).PapSource.EndsWith("Big_loop.pap", StringComparison.Ordinal),
            "another timeline's files go into the same options, by name");
        session.SpreadAnimations(item, loop, [@"C:\b\Big_loop.pap", @"C:\b\Small_loop.pap"]);
        Require(loop.Changes.Count == 3 && loop.Changes.Single(c => c.Place == Of("Big")).PapSource.StartsWith(@"C:\b", StringComparison.Ordinal), "dropped again they replace the ones there");
        Require(session.HasContents(Of("Slow")) && session.ContentsOf(Of("Big")).Count == 2, "an option lists the animations it changes");

        Require(session.WhyNoChangeIn(item, loop, Of("Big")) != null && session.WhyNoChangeIn(item, start, Of("Slow")) == null && session.WhyNoChangeIn(item, start, PackPlace.Default) != null,
            "an option has files for a timeline once, and none where the item goes");
        session.ChangeAnimationIn(item, start, Of("Slow"));
        Require(session.ContentsOf(Of("Slow")).Count == 1, "an option without a file yet changes nothing");

        var big = group.Options.Single(o => o.Name == "Big");
        Require(session.WhyNotMove(new PackEntry(group.Id, big.Id, "Big"), new PackDrop(Of("Small"), null, DropAt.Into)) != null, "two options with files for one timeline can't be merged");
        session.CopyOption(group, big);
        session.Paste(PackPaste.Into(group.Id));
        Require(loop.Changes.Count == 4 && start.Changes.Count == 4, "a pasted option has the animations too");
        var other = session.AddGroup("Other", multi: false);
        session.Move([new PackEntry(group.Id, big.Id, "Big")], new PackDrop(null, other.Id, DropAt.Into));
        Require(loop.Changes.Exists(c => c.Place == PackPlace.Of(other.Id, big.Id)), "an option dragged to another group keeps them");
        session.RemoveOption(other, big);
        Require(loop.Changes.Count == 3 && !loop.Changes.Exists(c => c.Place == PackPlace.Of(other.Id, big.Id)), "and one removed takes them along");
    }

    private static void AnimationKeysWaitForTheEmoteList()
    {
        uint gear = 4321, emote = 0x2000_0005, timeline = 0x2100_0007, feature = 0x8000_1234;
        Require(ModpackLoading.IsAnimationKey(emote) && ModpackLoading.IsAnimationKey(timeline) && !ModpackLoading.IsAnimationKey(gear)
                && !ModpackLoading.IsAnimationKey(feature), "emote and timeline keys are animation keys, gear and feature keys are not");
        Require(!ModpackLoading.CanResolve(new[] { gear, emote }, AnimationScanState.Pending),
            "a pack holding an animation item waits while the emote list is still being read, rather than blocking for it");
        Require(ModpackLoading.CanResolve(new[] { gear, feature }, AnimationScanState.Pending), "a pack without animation items never waits for it");
        Require(ModpackLoading.CanResolve(new[] { emote }, AnimationScanState.Ready) && ModpackLoading.CanResolve(new[] { emote }, AnimationScanState.Failed),
            "once the emote list is read, or failed to read, the pack loads");
        Require(!ModpackLoading.IsGone(emote, AnimationScanState.Failed),
            "an animation item is kept in the pack when the emote list could not be read");
        Require(ModpackLoading.IsGone(emote, AnimationScanState.Ready), "an animation the read emote list doesn't have is gone");
        Require(ModpackLoading.IsGone(gear, AnimationScanState.Failed), "a gear item that resolves to nothing is gone whatever the emote list did");
    }

    private static void UnsafeKeysPlanNothing()
    {
        Require(AnimationPathPlanner.Plan(Setup("../../evil", @"C:\a\x.pap", @"C:\a\x.tmb"), new[] { "0101" }, Identity).Count == 0,
            "a timeline key that is no safe game path plans nothing");
    }

    private static void PathsTheGameLacksAreFound()
    {
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap", @"C:\a\x.tmb", "0101", "0201"), new[] { "0101", "0201" }, Identity);
        var missing = AnimationPathPlanner.MissingFromGame(plans, path => path.Contains("/c0101/", StringComparison.Ordinal));
        Require(missing.Select(p => p.GamePath).SequenceEqual(new[] { "chara/human/c0201/animation/a0001/bt_common/emote/joy.pap" }),
            "a PAP path the game has no file at is found; TMBs and existing paths are not");
    }

    private static void UntickedRacesSharingAFileAreNamed()
    {
        string Resolve(string path) => path.Replace("/c0801/", "/c0101/", StringComparison.Ordinal);
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap", "", "0801"), new[] { "0101", "0201", "0801" }, Resolve);
        Require(plans.Single() is { GamePath: "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap" } plan &&
                plan.Races.SequenceEqual(new[] { "0801" }) && plan.AlsoServes.SequenceEqual(new[] { "0101" }),
            "a file written for a ticked race that borrows another's copy names the unticked races that play it too");
        var all = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap"), new[] { "0101", "0801" }, Resolve);
        Require(all.Single().AlsoServes.Count == 0, "with every race ticked no other race is affected");
    }

    private static void AnimationFileCheckReadsMagic(string root)
    {
        var pap = Path.Combine(root, "good.pap");
        var tmb = Path.Combine(root, "good.tmb");
        var junk = Path.Combine(root, "junk.pap");
        File.WriteAllBytes(pap, "pap \u0001\u0002"u8.ToArray());
        File.WriteAllBytes(tmb, "TMLB\u0001\u0002"u8.ToArray());
        File.WriteAllBytes(junk, "RIFF\u0001\u0002"u8.ToArray());
        Require(AnimationFileCheck.Problem(pap, tmb: false) == null, "a file starting with \"pap \" is a PAP");
        Require(AnimationFileCheck.Problem(tmb, tmb: true) == null, "a file starting with TMLB is a TMB");
        Require(AnimationFileCheck.Problem(junk, tmb: false) is not null, "anything else is not a PAP");
        Require(AnimationFileCheck.Problem(pap, tmb: true) is not null, "a PAP is not a TMB");
        Require(AnimationFileCheck.Problem(Path.Combine(root, "missing.pap"), tmb: false) is not null, "a missing file is a problem");
    }

    private static void AnimationItemIsCopiedToEveryPath(string root)
    {
        var source = Path.Combine(root, "joy.pap");
        var bytes = "pap \u0001\u0002\u0003"u8.ToArray();
        File.WriteAllBytes(source, bytes);
        var modRoot = Path.Combine(root, "mods");
        Directory.CreateDirectory(modRoot);

        var target = new AnimationTarget(0x2000_0010, "Joy", 0, "/joy", new[] { new AnimationTimelineRef(3, "emote/joy", "joy", true, null) });
        var plans = new[]
        {
            new AnimationFilePlan(source, "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap", new[] { "0101" }),
            new AnimationFilePlan(source, "chara/human/c0201/animation/a0001/bt_common/emote/joy.pap", new[] { "0201" }),
        };
        var mod = Path.Combine(modRoot, "Joy Mod");
        var report = new InstantEdit.Studio.Services.BuildReport { ModName = "Joy Mod", ModPath = mod, ItemsSummary = target.Name };
        var withMissing = plans.Append(new AnimationFilePlan(Path.Combine(root, "gone.pap"), "chara/human/c0301/animation/a0001/bt_common/emote/joy.pap", new[] { "0301" })).ToList();
        var steps = 0;
        var written = AnimationFileWriter.Write(withMissing, mod, plan => $"Option/{plan.GamePath}", report,
            new Target(TargetKind.Item, target.Key), _ => steps++, CancellationToken.None);

        foreach (var plan in plans)
        {
            var file = Path.Combine(mod, "Option", plan.GamePath.Replace('/', Path.DirectorySeparatorChar));
            Require(File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(bytes), $"{plan.GamePath} holds the dropped file, in the item's place");
        }
        Require(written.Select(w => w.Plan.GamePath).SequenceEqual(plans.Select(p => p.GamePath)) && written.All(w => w.Rel.StartsWith("Option/", StringComparison.Ordinal)),
            "every copied file is returned with its path in the mod, for meta.json");
        Require(report.Failed == 1 && report.Entries.Count(e => e.Outcome == InstantEdit.Studio.Services.BuildOutcome.Failed) == 1 && steps == 3,
            "a source that is gone is reported as failed, and every plan is a progress step");
    }

    private static void TimelineRefsSayWhatCanBeReplaced()
    {
        var body = EmoteCatalog.Ref(1, "emote/joy", 0);
        Require(body.Editable, "a body timeline under bt_common can be replaced");
        Require(EmoteCatalog.Ref(4, "emote/x_ground", 2).Editable, "load type 2 timelines read bt_common too");
        Require(!EmoteCatalog.Ref(2, "facial/pose/smile", 0).Editable, "an expression's face is not replaceable here");
        Require(!EmoteCatalog.Ref(3, "emote/x", 1).Editable, "a weapon-stance timeline is not replaceable here");
        Require(EmoteCatalog.Ref(5, "", 0) is { Editable: false }, "a timeline without a key can't be replaced");
    }

    private static readonly Func<string, string> Identity = p => p;

    private static AnimationSetup Setup(string key, string pap, string tmb = "", params string[] races)
    {
        var setup = new AnimationSetup();
        setup.Races.AddRange(races);
        setup.Timelines.Add(new AnimationTimelineSetup { Key = key, Label = "Loop", PapSource = pap, TmbSource = tmb });
        return setup;
    }

    private static void PapAndTmbPaths()
    {
        Require(AnimationPathPlanner.PapPath("0101", "emote/joy") == "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap",
            "a body emote's PAP sits in the race's bt_common folder");
        Require(AnimationPathPlanner.TmbPath("emote/joy") == "chara/action/emote/joy.tmb", "an emote's TMB sits under chara/action");
    }

    private static void EveryTickedRaceGetsItsPath()
    {
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap", "", "0101", "0201"), new[] { "0101", "0201", "0801" }, Identity);
        Require(plans.Select(p => p.GamePath).SequenceEqual(new[]
            {
                "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap",
                "chara/human/c0201/animation/a0001/bt_common/emote/joy.pap",
            }), "each ticked race gets the file at its own path, in path order");
        Require(plans.All(p => p.Source == @"C:\a\x.pap"), "every path gets the dropped file");
    }

    private static void BorrowedRacesShareOneFile()
    {
        string Resolve(string path) => path.Replace("/c0801/", "/c0101/", StringComparison.Ordinal);
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap", "", "0101", "0801"), new[] { "0101", "0801" }, Resolve);
        Require(plans.Count == 1 && plans[0].GamePath == "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap",
            "a race the game sends to another race's copy is served by that one file, written once");
        Require(plans[0].Races.SequenceEqual(new[] { "0101", "0801" }), "the plan lists every ticked race it serves");
    }

    private static void EmptyRacesMeansAll()
    {
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap"), new[] { "0101", "0201", "0301" }, Identity);
        Require(plans.Count == 3, "no races ticked by hand means every race");
    }

    private static void TimelineRacesOverrideItemRaces()
    {
        var setup = Setup("emote/joy", @"C:\a\x.pap", "", "0101", "0201");
        setup.Timelines[0].Races = new List<string> { "0301" };
        var plans = AnimationPathPlanner.Plan(setup, new[] { "0101", "0201", "0301" }, Identity);
        Require(plans.Single().GamePath.Contains("/c0301/", StringComparison.Ordinal), "a timeline with races of its own uses those");
    }

    private static void TmbIsWrittenOnce()
    {
        var plans = AnimationPathPlanner.Plan(Setup("emote/joy", @"C:\a\x.pap", @"C:\a\x.tmb", "0101", "0201"), new[] { "0101", "0201" }, Identity);
        var tmb = plans.Where(p => p.GamePath.EndsWith(".tmb", StringComparison.Ordinal)).ToList();
        Require(tmb.Count == 1 && tmb[0].GamePath == "chara/action/emote/joy.tmb" && tmb[0].Source == @"C:\a\x.tmb",
            "the TMB is one file for every race");
        Require(AnimationPathPlanner.Plan(Setup("emote/joy", "", @"C:\a\x.tmb"), new[] { "0101" }, Identity).Single().GamePath == "chara/action/emote/joy.tmb",
            "a TMB alone is planned without a PAP");
    }

    private static void NoFilesNoPlans()
    {
        Require(AnimationPathPlanner.Plan(Setup("emote/joy", ""), new[] { "0101" }, Identity).Count == 0, "a timeline without files plans nothing");
    }

    private static void OldSettingsHaveNoAnimations()
    {
        var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>("{\"ModpackItems\":[5],\"ModName\":\"Old\"}")!;
        Require(settings.AnimationsByItem.Count == 0 && settings.ModName == "Old", "settings from before animation items load with none");
        Require(!settings.HasWork(5), "an item without a set-up has no work");
        settings.AnimationsByItem[0x2000_0005] = Setup("emote/joy", @"C:\a\x.pap");
        Require(settings.HasWork(0x2000_0005), "an animation item with a file has work");
    }

    private static void AnimationSubjectKeys()
    {
        var target = new AnimationTarget(0x2000_0010, "Joy", 64001, "/joy",
            new[] { new AnimationTimelineRef(3, "emote/joy", "joy", true, null) });
        var subject = new AnimationSubject(target);
        Require(subject is { Kind: SubjectKind.Animation, Key: 0x2000_0010u, HasRaces: false, UsesEqdp: false, UsesImc: false },
            "an animation subject is keyed by its target and has no races, EQDP or IMC of its own");
        Require(PortSubject.KeyTag(subject.Key) == KeyTagKind.Emote, "an emote key carries the emote tag");
        var fresh = AnimationSetup.For(target);
        Require(fresh.Timelines.Count == 1 && fresh.Timelines[0].Key == "emote/joy" && fresh.Races.Count == 0,
            "a new animation set-up has one row per editable timeline and every race");
    }
}
