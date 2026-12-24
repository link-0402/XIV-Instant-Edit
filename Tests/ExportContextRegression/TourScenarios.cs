using System.Numerics;
using InstantEdit.Services.Physics;
using InstantEdit.Ui;
using InstantEdit.Ui.Tours;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The guided tours: the runner, the target store, what every tour must guard, and when the card shows. </summary>
internal static class TourScenarios
{
    public static void RunRunner()
    {
        var completed = new List<string>();
        var saves = 0;
        var runner = new TourRunner(() => completed, () => saves++);
        var events = 0;
        var arms = 0;
        var gateOpen = false;
        var prepared = 0;
        var tour = new TourDefinition("test", "Test", TourIcon.Eye, 1, TourNeeds.None,
        [
            new("a", "A", "First.") { Prepare = () => prepared++ },
            new("b", "B", "Do it.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Do it",
                Arm = () =>
                {
                    arms++;
                    var start = events;
                    return () => events > start;
                },
            },
            new("c", "C", "Wait.", TourStepKind.Gate) { Arm = () => () => gateOpen, Waiting = "Waiting", Met = "Ready" },
            new("d", "D", "Last."),
        ]);

        runner.Start(tour);
        Require(runner.Running && runner.Index == 0 && runner.Number == 1 && runner.Count == 4 && prepared == 1,
            "tour runner: Start enters the first step and runs its Prepare");
        Require(!runner.CanBack, "tour runner: the first step has nothing to go back to");
        runner.Next();
        Require(runner.Index == 1 && arms == 1, "tour runner: Next enters the next step and arms it");
        runner.Next();
        Require(runner.Index == 1, "tour runner: Next does nothing on a Your turn step");
        runner.Tick(_ => true);
        Require(runner.Index == 1, "tour runner: a Your turn step waits for its check");
        events++;
        runner.Tick(_ => true);
        Require(runner.Index == 2, "tour runner: a Your turn step goes on once its check passes");

        runner.Tick(_ => true);
        Require(runner.Index == 2 && !runner.GateMet, "tour runner: a gate waits while closed");
        gateOpen = true;
        runner.Tick(_ => true);
        Require(runner.Index == 2 && runner.GateMet, "tour runner: an opened gate shows that it's met before going on");
        for (var i = 0; i < TourRunner.GateHoldFrames; i++)
            runner.Tick(_ => true);
        Require(runner.Index == 3, "tour runner: a met gate goes on by itself");

        Require(runner.CanBack, "tour runner: the last step can go back");
        runner.Back();
        Require(runner.Index == 0 && prepared == 2, "tour runner: Back goes to the last Next step, over the user's steps and gates, and prepares it again");
        events = 5;
        runner.Next();
        Require(runner.Index == 1 && arms == 2, "tour runner: going forward again arms a Your turn step anew");
        runner.Tick(_ => true);
        Require(runner.Index == 1, "tour runner: a check true at entry still waits for a change from the baseline taken then");
        runner.Skip();
        Require(runner.Index == 2, "tour runner: Skip passes a Your turn step");
        runner.Skip();
        runner.Next();
        Require(!runner.Running && completed.SequenceEqual(["test"]) && saves == 1, "tour runner: Next on the last step finishes the tour and saves it as done");

        runner.Start(tour);
        runner.Skip();
        runner.Skip();
        runner.Skip();
        runner.Next();
        Require(completed.Count == 1 && saves == 1, "tour runner: finishing again writes the finished tours only once");

        runner.Start(tour);
        runner.End();
        Require(!runner.Running && runner.Step is null && saves == 1, "tour runner: End stops without finishing");

        // Gates open on entry, steps skipped, and a target that never draws.
        var skip = false;
        var lostPrepared = 0;
        var lostShown = 0;
        var other = new TourDefinition("other", "Other", TourIcon.Eye, 1, TourNeeds.None,
        [
            new("g", "Gate", "Open.", TourStepKind.Gate) { Extra = true, Arm = () => () => true },
            new("x", "Skipped", "Never.") { SkipIf = () => true },
            new("y", "Shown", "Here.")
            {
                Prepare = () => lostPrepared++,
                Lost = () => new TourLost("Look elsewhere.", "w", () => lostShown++),
            },
            new("z", "Maybe", "Until skipped.") { SkipIf = () => skip },
            new(null, "End", "Done."),
        ]);
        runner.Start(tour);
        runner.Start(other);
        Require(runner.Tour == other && completed.Count == 1, "tour runner: starting a tour ends the one running");
        Require(runner.Count == 4 && runner.Number == 1, "tour runner: extra steps aren't counted in n of N");
        runner.Tick(_ => true);
        Require(runner.Index == 2 && runner.Number == 2, "tour runner: a gate open at entry and a step skipped on entry are passed by, the skipped one counted");
        for (var i = 0; i < TourRunner.MissingTargetFrames - 1; i++)
            runner.Tick(_ => false);
        Require(!runner.ShowFallback && lostPrepared == 1 && lostShown == 0, "tour runner: a missing target waits before its fallback");
        runner.Tick(_ => false);
        Require(runner.ShowFallback, "tour runner: the fallback shows once the target has been missing 30 frames");
        Require(lostPrepared == 2 && lostShown == 1, "tour runner: a target gone missing prepares its step again and shows its lost entry's control");
        for (var i = 0; i < TourRunner.MissingTargetFrames * 2; i++)
            runner.Tick(_ => false);
        Require(lostPrepared == 2 && lostShown == 1, "tour runner: only once while it stays missing");
        runner.Tick(_ => true);
        Require(!runner.ShowFallback, "tour runner: the fallback goes once the target draws");
        for (var i = 0; i < TourRunner.MissingTargetFrames; i++)
            runner.Tick(_ => false);
        Require(lostPrepared == 3 && lostShown == 2, "tour runner: going missing again recovers again");
        runner.Tick(_ => true);
        runner.Next();
        Require(runner.Index == 3, "tour runner: a step not skipped yet shows");
        skip = true;
        runner.Tick(_ => true);
        Require(runner.Index == 4, "tour runner: a step skipped while it shows is passed by");
        Require(runner.IsLast, "tour runner: the last step is last");
        runner.Back();
        skip = false;
        runner.Next();
        Require(runner.Index == 3 && !runner.IsLast, "tour runner: a step with one still to show isn't last");
        skip = true;
        runner.Tick(_ => true);
        runner.Back();
        Require(runner.Index == 2, "tour runner: Back passes over the steps skipped now");

        var needed = new TourDefinition("needed", "Needed", TourIcon.Eye, 1, TourNeeds.None,
        [
            new("n", "Open it", "The next step needs it.", TourStepKind.YourTurn) { YourTurnLabel = "Open it", NoSkip = true, Arm = () => () => false },
            new("m", "In it", "Inside."),
        ]);
        runner.Start(needed);
        runner.Skip();
        Require(runner.Index == 0, "tour runner: Skip doesn't pass a Your turn step the later ones need");
        runner.End();

        // A step never leaves before it could be read: not mid-drag, not when it was done already, not when its result is worth a look.
        var done = true;
        TourStep Turn(string target, bool linger = false) => new(target, target, "Do it.", TourStepKind.YourTurn) { YourTurnLabel = "Do it", Linger = linger, Arm = () => () => done };
        runner.Start(new TourDefinition("read", "Read", TourIcon.Eye, 1, TourNeeds.None, [Turn("1"), Turn("2"), Turn("3", linger: true), Turn("4") with { InPopup = true }, Turn("5")]));
        runner.Tick(_ => true);
        runner.Tick(_ => true);
        Require(runner.Index == 0 && runner.Passed, "tour runner: a step done before the user did anything waits for Next");
        runner.Next();
        Require(runner.Index == 1 && !runner.Passed, "tour runner: and Next goes on from it");
        done = false;
        runner.Tick(_ => true);
        done = true;
        runner.Tick(_ => true, held: true);
        Require(runner.Index == 1, "tour runner: a drag that still runs doesn't pass its step");
        done = false;
        runner.Tick(_ => true);
        done = true;
        runner.Tick(_ => true);
        Require(runner.Index == 2, "tour runner: let go, it passes");
        done = false;
        runner.Tick(_ => true);
        done = true;
        runner.Tick(_ => true);
        Require(runner.Index == 2 && runner.Passed, "tour runner: a step whose result is worth a look waits for Next");
        runner.Next();
        runner.Tick(_ => true);
        Require(runner.Index == 4, "tour runner: over a menu, where there is no Next, a done step goes on");
        runner.End();
    }

    public static void RunTargetStore()
    {
        var store = new TourTargetStore();
        var first = (Min: new Vector2(1, 2), Max: new Vector2(3, 4));
        store.Mark("row", first.Min, first.Max, 7, 10);
        store.Mark("row", new Vector2(50, 50), new Vector2(60, 60), 7, 10);
        Require(store.TryGet("row", 10, TourTargets.MaxAge, out var mark) && mark.Min == first.Min && mark.Max == first.Max && mark.Viewport == 7,
            "tour targets: the first mark of a frame wins");
        store.Mark("row", new Vector2(50, 50), new Vector2(60, 60), 9, 11);
        Require(store.TryGet("row", 11, TourTargets.MaxAge, out mark) && mark.Min == new Vector2(50, 50) && mark.Viewport == 9,
            "tour targets: a later frame's mark replaces it");
        Require(store.TryGet("row", 13, TourTargets.MaxAge, out _), "tour targets: a mark two frames old still counts (a menu that drew after the overlay)");
        Require(!store.TryGet("row", 14, TourTargets.MaxAge, out _), "tour targets: an older mark has gone stale");
        Require(!store.TryGet("missing", 11, TourTargets.MaxAge, out _), "tour targets: an id never drawn isn't found");
        store.Mark("other", Vector2.Zero, Vector2.One, 1, 13);
        Require(store.Recent(13, 0).Select(pair => pair.Id).SequenceEqual(["other"]), "tour targets: Recent lists only what drew lately");

        // A control its window scrolled away: found, but not pointed at, and scrolled to when the tour wants it.
        store.Mark("hidden", new Vector2(0, 900), new Vector2(10, 920), 1, 13, shown: false);
        Require(store.TryGet("hidden", 13, TourTargets.MaxAge, out _) && !store.TryGetShown("hidden", 13, TourTargets.MaxAge, out _)
                && store.TryGetShown("other", 13, TourTargets.MaxAge, out _),
            "tour targets: a mark scrolled out of its window is found but not shown");
        Require(TourTargetStore.ShowsIn(100, 120, 0, 500) && !TourTargetStore.ShowsIn(490, 520, 0, 500) && !TourTargetStore.ShowsIn(600, 620, 0, 500)
                && TourTargetStore.ShowsIn(-100, 900, 0, 500) && !TourTargetStore.ShowsIn(300, 900, 0, 500),
            "tour targets: a control shows when all of it is in view, or it fills the view");
        store.Want("hidden", "lost");
        Require(store.Wants("hidden") && store.Wants("lost") && !store.Wants("other"), "tour targets: the tour wants its target and its lost target");
        Require(store.MayScroll("hidden", 20, 500, 10_000) && !store.MayScroll("hidden", 600, 500, 10_000) && !store.MayScroll("other", 20, 500, 10_000),
            "tour targets: a wanted control is scrolled to, unless it can't fit");
        store.Wheel(10_000);
        Require(!store.MayScroll("hidden", 20, 500, 10_000 + TourTargetStore.WheelQuietMs - 1) && store.MayScroll("hidden", 20, 500, 10_000 + TourTargetStore.WheelQuietMs),
            "tour targets: nothing is scrolled while the user scrolls");
        store.Want(null, null);
        Require(!store.Wants("hidden"), "tour targets: with no tour nothing is wanted");
    }

    public static void RunCatalog()
    {
        var seams = new FakePlugin().Seams();
        var tours = TourCatalog.Build(seams);
        Require(tours.Select(tour => tour.Key).Distinct().Count() == tours.Count, "tour catalog: every tour has its own key");
        string[] timelineTours = [TourCatalog.AnimationKey, TourCatalog.CutsKey, TourCatalog.BonesKey, TourCatalog.PoseKey, TourCatalog.EventsKey, TourCatalog.LoopsKey,
            TourCatalog.PartnersKey];
        string[] savingPhysics = [TourCatalog.PhysicsSimpleKey, TourCatalog.PhysicsKey];
        string[] physicsTours = [TourCatalog.PhysicsSimpleKey, TourCatalog.PhysicsKey, TourCatalog.PhysicsFitKey, TourCatalog.PhysicsPointsKey];
        // Whatever a tour saves is named after it, so its name must be known as a tour's.
        Require(tours.Where(tour => timelineTours.Contains(tour.Key) || savingPhysics.Contains(tour.Key))
                .All(tour => TourCatalog.IsTourName(TourCatalog.NewModName(tour.Title, new DateTime(2026, 1, 2, 3, 4, 5)))),
            "tour catalog: a saving tour's new mod counts as a tour's");
        Require(typeof(TourTargetIds).GetFields().Count(field => field.IsLiteral && field.FieldType == typeof(string)) == TourTargetIds.All.Count,
            "tour catalog: every target id names one control");
        Require(tours.SelectMany(tour => tour.Steps).All(step => step.Target is null || TourTargetIds.All.Contains(step.Target)),
            "tour catalog: every target is a known id");
        var steps = tours.SelectMany(tour => tour.Steps).ToList();
        Require(steps.Where(step => step.Kind is TourStepKind.YourTurn or TourStepKind.Gate).All(step => step.Arm is not null),
            "tour catalog: every Your turn step and gate checks what it waits for");
        Require(steps.Where(step => step.InPopup).All(step => step.Kind != TourStepKind.Next && step.Arm is not null),
            "tour catalog: a step over a menu goes on by itself, as it shows no buttons");
        // A step whose target goes missing points at the control that brings it back; the build tour's gate says itself what to press.
        var lostEntries = steps.Where(step => step.Lost is not null).Select(step => (Step: step, Lost: step.Lost!())).ToList();
        Require(lostEntries.All(entry => entry.Lost is { } lost ? lost.Target is { } target && TourTargetIds.All.Contains(target) : entry.Step.Target == TourTargetIds.BuildStartOver),
            "tour catalog: every lost entry points at a known control");
        Require(steps.Where(step => step is { InPopup: true, Kind: TourStepKind.YourTurn })
                .All(step => step.Lost?.Invoke()?.Target is not null),
            "tour catalog: a step in a menu that closed points back at what opens it");
        // Controls that write a user's files or drop edits: the tours only point at them, and never wait for a press.
        string[] pointingOnly = [TourTargetIds.TexUndo, TourTargetIds.TexRevert, TourTargetIds.MatMenu, TourTargetIds.FooterUndo, TourTargetIds.BonesSavePose,
            TourTargetIds.ActorState];
        Require(steps.Where(step => step.Target is { } target && pointingOnly.Contains(target)).All(step => step.Kind is TourStepKind.Next or TourStepKind.Pointer),
            "tour catalog: no step asks for a press on a control that writes files");
        // The physics editor's Save is pressed only by the Simple and the Advanced tour, which keep it in a new mod.
        Require(tours.All(tour => tour.Steps.Where(step => step is { Target: TourTargetIds.PhysicsSave, Kind: not TourStepKind.Next })
                    .All(step => savingPhysics.Contains(tour.Key) && step.SkipIf is not null)),
            "tour catalog: only the Simple and the Advanced physics tour ask for a save, and only of the body's physics");
        // History's Undo is pressed only by the material tour, on the save it just made into the material's mod.
        Require(tours.All(tour => tour.Steps.Where(step => step is { Target: TourTargetIds.HistoryRowUndo, Kind: TourStepKind.YourTurn })
                    .All(step => tour.Key == TourCatalog.MaterialKey && step.SkipIf?.Invoke() == true)),
            "tour catalog: only the material tour asks for History's Undo, and only after its own save into a mod");
        // A save, and the new mod's name before it, shows only while it writes a new mod.
        string[] saves = [TourTargetIds.TexSave, TourTargetIds.TexNewModName, TourTargetIds.MatSave, TourTargetIds.MatNewModName];
        Require(steps.Where(step => step.Target is { } target && saves.Contains(target)).All(step => step.SkipIf is not null),
            "tour catalog: every save step has its guard");
        // Build mod writes only a new mod's folder; its step still passes by when it can't run, and the gate before the build window can't be skipped.
        var build = TourCatalog.Find(tours, TourCatalog.BuildKey)!;
        Require(build.Steps.Where(step => step.Target == TourTargetIds.BuildButton).All(step => step.SkipIf is not null)
                && build.Steps.Any(step => step is { Kind: TourStepKind.Gate, NoSkip: true, Target: TourTargetIds.BuildStartOver })
                && build.Steps.SkipWhile(step => step.Target != TourTargetIds.BuildLeft).All(step => step.Target is null || step.Window is not null)
                && build.ResumeAt is not null,
            "tour catalog: the build tour's Build mod has its guard, its gate can't be skipped and its steps in the build window name it");
        // A gate waits for what the rest of its tour needs, and a step that opens what the later steps point into can't be skipped:
        // skipping it left every later step pointing back at it.
        Require(steps.Where(step => step.Kind == TourStepKind.Gate).All(step => step.NoSkip), "tour catalog: no gate can be skipped");
        (string Tour, TourStepKind Kind, string? Target)[] needed =
        [
            (TourCatalog.BasicsKey, TourStepKind.YourTurn, TourTargetIds.OnScreenVanilla),
            (TourCatalog.TextureKey, TourStepKind.YourTurn, TourTargetIds.OnScreenVanilla),
            (TourCatalog.TextureKey, TourStepKind.YourTurn, TourTargetIds.OnScreenRowMorePick),
            (TourCatalog.TextureKey, TourStepKind.YourTurn, TourTargetIds.OnScreenEditHere),
            (TourCatalog.TextureKey, TourStepKind.YourTurn, TourTargetIds.TexNewModName),
            (TourCatalog.BlenderKey, TourStepKind.YourTurn, TourTargetIds.OnScreenVanilla),
            (TourCatalog.BlenderKey, TourStepKind.YourTurn, TourTargetIds.OnScreenRowPencilPick),
            (TourCatalog.BlenderKey, TourStepKind.Pointer, null),
            (TourCatalog.MaterialKey, TourStepKind.YourTurn, TourTargetIds.OnScreenVanilla),
            (TourCatalog.MaterialKey, TourStepKind.YourTurn, TourTargetIds.OnScreenRowPalettePick),
            (TourCatalog.MaterialKey, TourStepKind.YourTurn, TourTargetIds.MatFirstValue),
            (TourCatalog.MaterialKey, TourStepKind.YourTurn, TourTargetIds.MatRowBaseColour),
            (TourCatalog.AnimationKey, TourStepKind.YourTurn, TourTargetIds.Loader),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.Loader),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.HeaderLive),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.LaneAddLayer),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.MenuLayerAmplitude),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.MenuLayerLookAt),
            (TourCatalog.PoseKey, TourStepKind.YourTurn, TourTargetIds.LayerPanelLookYou),
            (TourCatalog.BuildKey, TourStepKind.YourTurn, TourTargetIds.BuildAddFromGame),
            (TourCatalog.BuildKey, TourStepKind.YourTurn, TourTargetIds.BuildBrowseTile),
            .. timelineTours.Select(key => (key, TourStepKind.YourTurn, (string?)TourTargetIds.Loader)),
            (TourCatalog.CutsKey, TourStepKind.YourTurn, TourTargetIds.BandClip),
            (TourCatalog.CutsKey, TourStepKind.YourTurn, TourTargetIds.MenuCutHere),
            (TourCatalog.CutsKey, TourStepKind.YourTurn, TourTargetIds.BandPart),
            (TourCatalog.CutsKey, TourStepKind.YourTurn, TourTargetIds.BandJoin),
            (TourCatalog.EventsKey, TourStepKind.YourTurn, TourTargetIds.LaneSounds),
            (TourCatalog.EventsKey, TourStepKind.YourTurn, TourTargetIds.PickerList),
            (TourCatalog.BonesKey, TourStepKind.YourTurn, TourTargetIds.LaneAddLayer),
            (TourCatalog.BonesKey, TourStepKind.YourTurn, TourTargetIds.LayerPanelPoseInBones),
            (TourCatalog.BonesKey, TourStepKind.YourTurn, TourTargetIds.BonesMap),
            (TourCatalog.LoopsKey, TourStepKind.YourTurn, TourTargetIds.LaneAddLayer),
            (TourCatalog.LoopsKey, TourStepKind.YourTurn, TourTargetIds.MenuFixJitter),
            .. physicsTours.Select(key => (key, TourStepKind.YourTurn, (string?)TourTargetIds.MainPhysics)),
            .. physicsTours.Select(key => (key, TourStepKind.YourTurn, (string?)TourTargetIds.PhysicsFileBody)),
            (TourCatalog.PhysicsFitKey, TourStepKind.YourTurn, TourTargetIds.PhysicsTabCollisions),
            (TourCatalog.PhysicsFitKey, TourStepKind.YourTurn, TourTargetIds.PhysicsShape),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsExpand),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsChain),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsTabPoints),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsPointRow),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsTabPointLinks),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsBreadcrumb),
            (TourCatalog.PhysicsPointsKey, TourStepKind.YourTurn, TourTargetIds.PhysicsTabArea),
        ];
        var missing = needed.Where(entry => TourCatalog.Find(tours, entry.Tour)!.Steps.Where(step => step.Kind == entry.Kind && step.Target == entry.Target).ToList()
            is not { Count: > 0 } found || !found.All(step => step.NoSkip)).ToList();
        Require(missing.Count == 0, "tour catalog: the steps the later ones need can't be skipped"
                                    + string.Concat(missing.Select(entry => $" [{entry.Tour} {entry.Kind} {entry.Target ?? "middle"}]")));
        // A Timeline save is kept in a new mod by the step itself, and says so when Save to is anything else (the fake's isn't New mod).
        string[] timelineSaves = [TourTargetIds.FooterSave, TourTargetIds.SaveDestination];
        Require(steps.Where(step => step.Target is { } target && timelineSaves.Contains(target)).All(step => step.Warning?.Invoke() is not null),
            "tour catalog: every Timeline save step has its guard");
        foreach (var key in timelineTours)
        {
            var timeline = TourCatalog.Find(tours, key)!;
            Require(timeline is { Needs: TourNeeds.GPose, ResumeAt: not null } && timeline.Steps[0] is { Kind: TourStepKind.Gate, Extra: true }
                                                                                  && timeline.Steps.Skip(2).All(step => step.Window is not null),
                $"tour catalog: the {key} tour needs GPose, gates on it and has each step past the Timeline's opening in its window");
        }
        // The first Timeline tour alone explains these; a later one that asked again only repeated it (user ruling 2026-12-24).
        string[] onceOnly = [TourTargetIds.Ruler, TourTargetIds.FooterUndo];
        Require(timelineTours.Skip(1).Select(key => TourCatalog.Find(tours, key)!).All(tour => tour.Steps.All(step => !onceOnly.Contains(step.Target)
                    && (step.Target != TourTargetIds.HeaderPreview || step.Kind == TourStepKind.Next)
                    && (step.Target != TourTargetIds.FooterSave || tour.Key == TourCatalog.PartnersKey))),
            "tour catalog: the later Timeline tours don't repeat picking a frame, Preview, Save or Undo last save");
        Require(timelineTours.Skip(1).Where(key => key != TourCatalog.PartnersKey).All(key => TourCatalog.Find(tours, key)!.Steps[^1].Kind == TourStepKind.Next),
            "tour catalog: a later Timeline tour ends on a step with Done");
        // A save popup's steps point into a popup only their Save step opens: with Save skipped they're passed by too.
        string[] savePopups = [TourTargetIds.SaveDestination, TourTargetIds.SaveAllRaces, TourTargetIds.PhysicsSaveName];
        Require(steps.Where(step => step.Target is { } target && savePopups.Contains(target)).All(step => step.SkipIf?.Invoke() == true),
            "tour catalog: a save popup's steps are passed by until Save opened it");
        // What the layers tour says of the add-layer menu covers every entry a body clip's menu draws, and the loops tour's Fix layer's list.
        var menu = InstantEdit.Ui.Timeline.LayerMenu.Items(face: false).Select(InstantEdit.Ui.Timeline.LayerMenu.TourTarget).OfType<string>().ToList();
        Require(TourCatalog.LayerKinds.Select(kind => kind.Target).SequenceEqual(TourTargetIds.LayerMenu) && menu.SequenceEqual(TourTargetIds.LayerMenu)
                && InstantEdit.Ui.Timeline.LayerMenu.Items(face: false).Count(item => item is not (InstantEdit.Ui.Timeline.LayerMenuItem.Separator or InstantEdit.Ui.Timeline.LayerMenuItem.AddMotionKey)) == menu.Count,
            "tour catalog: the layers tour reads every entry of a body clip's add-layer menu, in its order");
        Require(TourCatalog.FixKinds.Select(kind => kind.Target).SequenceEqual(TourTargetIds.FixMenu),
            "tour catalog: the loops tour reads every fix, in the menu's order");
        var editing = new[] { TourCatalog.TextureKey, TourCatalog.BlenderKey, TourCatalog.MaterialKey }.Select(key => TourCatalog.Find(tours, key)!).ToList();
        string[] pickedRows = [TourTargetIds.OnScreenRowMorePick, TourTargetIds.OnScreenRowPencilPick, TourTargetIds.OnScreenRowPalettePick];
        Require(editing.All(tour => tour.Steps.Any(step => pickedRows.Contains(step.Target) && step.Kind == TourStepKind.YourTurn)
                                    && tour.Steps.All(step => step.Target != TourTargetIds.OnScreenRowMore)
                                    && tour.Steps.TakeWhile(step => !pickedRows.Contains(step.Target)).All(step => step.Extra)),
            "tour catalog: the tours that edit start from the row they picked, with only a gate or Include vanilla before it");
        // An Include vanilla step shows only while no row of yours is picked.
        Require(editing.All(tour => tour.Steps.Where(step => step.Target == TourTargetIds.OnScreenVanilla).All(step => step.SkipIf?.Invoke() == true)),
            "tour catalog: Include vanilla is passed by while the tour's row shows");
        Require(!TourCatalog.NeedMet(TourNeeds.Blender, seams) && !TourCatalog.NeedMet(TourNeeds.GPose, seams),
            "tour catalog: needs read the seams");

        // The row the tours that edit point at: the best slot with a row that opens, then that row's rank; never a weapon.
        static (string, IEnumerable<string>) Item(string slot, params string[] rows) => (slot, rows);
        static int Rank(string row) => row.StartsWith('x') ? -1 : row.StartsWith("base") ? 0 : 1;
        Require(TourPicks.Row([Item("Head", "base head"), Item("Weapon", "base sword"), Item("Legs", "normal legs", "base legs"), Item("Body", "x body")], Rank) == "base legs",
            "tour picks: Body first, but a slot whose rows don't open passes to Legs, where the base colour wins");
        Require(TourPicks.Row([Item("Weapon", "base sword"), Item("Earrings", "base ring")], Rank) is null,
            "tour picks: never a weapon or an accessory");
        Require(TourPicks.Row([Item("Feet", "normal a", "normal b"), Item("Head", "base head")], Rank) == "normal a",
            "tour picks: a better slot beats a better rank, and the first of equals wins");
    }

    public static void RunPause()
    {
        var completed = new List<string>();
        long now = 0;
        var pauses = 0;
        var open = false;
        var prepared = 0;
        var runner = new TourRunner(() => completed, () => { }, () => now, () => pauses++);
        var tour = new TourDefinition("window", "Window", TourIcon.Eye, 1, TourNeeds.None,
        [
            new("a", "Open", "Open the window.", TourStepKind.YourTurn) { YourTurnLabel = "Open it", Arm = () => () => open },
            new("b", "In it", "Inside the window.") { Window = () => open, Prepare = () => prepared++ },
            new("c", "Last", "Still inside.") { Window = () => open },
        ]);
        runner.Start(tour);
        for (now = 0; now <= 5000; now += 500)
            runner.Tick(_ => true);
        Require(runner.Running && runner.Index == 0, "tour pause: the step that waits for its window to open never pauses");
        open = true;
        runner.Tick(_ => true);
        Require(runner.Index == 1 && prepared == 1, "tour pause: the window opening goes on into it");

        open = false;
        now = 10_000;
        runner.Tick(_ => true);
        now = 10_000 + TourRunner.PauseAfterMs - 1;
        runner.Tick(_ => true);
        Require(runner.Running && runner.Paused is null, "tour pause: a window closed for less than 2 s keeps the tour going");
        open = true;
        runner.Tick(_ => true);
        open = false;
        now = 12_500;
        runner.Tick(_ => true);
        now = 14_000;
        runner.Tick(_ => true);
        Require(runner.Running, "tour pause: a window opened again starts the wait anew");
        now = 12_500 + TourRunner.PauseAfterMs;
        runner.Tick(_ => true);
        Require(!runner.Running && runner.Paused == ("window", 1) && pauses == 1 && completed.Count == 0,
            "tour pause: a window closed 2 s stops the tour, keeps its step and doesn't finish it");

        open = true;
        runner.Resume(tour);
        Require(runner.Running && runner.Index == 1 && prepared == 2 && runner.Paused is null, "tour pause: Go on goes on from that step and prepares it again");
        open = false;
        runner.Tick(_ => true);
        now += TourRunner.PauseAfterMs;
        runner.Tick(_ => true);
        Require(runner.Paused == ("window", 1), "tour pause: it pauses again when the window stays closed");
        var other = new TourDefinition("other", "Other", TourIcon.Eye, 1, TourNeeds.None, [new("x", "X", "Only.")]);
        runner.Start(other);
        Require(runner.Paused is null, "tour pause: starting another tour forgets the paused one");
        runner.End();
        runner.Resume(tour);
        Require(runner.Index == 0, "tour pause: Go on for a tour that isn't paused starts it from the top");

        // A tour's own resume step and its start hook.
        var starts = 0;
        var hooked = tour with { Started = () => starts++, ResumeAt = index => index - 1 };
        runner.Start(hooked);
        Require(starts == 1, "tour pause: a Start runs the tour's start hook");
        runner.Tick(_ => true);
        open = true;
        runner.Tick(_ => true);
        runner.Next();
        Require(runner.Index == 2, "tour pause: reaches the last window step");
        open = false;
        runner.Tick(_ => true);
        now += TourRunner.PauseAfterMs;
        runner.Tick(_ => true);
        open = true;
        runner.Resume(hooked);
        Require(runner.Index == 1 && starts == 1, "tour pause: Go on takes the tour's resume step and doesn't run the start hook");
        runner.End();
        runner.Resume(hooked);
        Require(runner.Index == 0 && starts == 2, "tour pause: Go on for a tour that isn't paused runs the start hook");
    }

    public static void RunNames()
    {
        Require(InstantEdit.Services.PenumbraMods.ModPaths.IsSafeNewModName(TourCatalog.NewModName("Change a texture in game", new DateTime(2026, 1, 2, 23, 59, 0))),
            "tour names: the name is a safe mod name");
        Require(TourCatalog.Prefill("", "Texture Edit a", "Tour") == "Tour" && TourCatalog.Prefill("  ", "Texture Edit a", "Tour") == "Tour",
            "tour names: an empty field takes the tour's name");
        Require(TourCatalog.Prefill("Texture Edit a", "Texture Edit a", "Tour") == "Tour", "tour names: the name offered gives way to the tour's");
        Require(TourCatalog.Prefill("My mod", "Texture Edit a", "Tour") == "My mod", "tour names: a name the user typed stays");
        Require(TourCatalog.Prefill("Your first animation edit 2026-12-19 14-05-42", "Sit idle Edit", "Pose your character 2026-12-19 14-06-10") == "Pose your character 2026-12-19 14-06-10"
                && TourCatalog.Prefill("Tweak a material 2026-12-19 14-05", "", "Tweak a material 2026-12-19 14-05-50") == "Tweak a material 2026-12-19 14-05-50",
            "tour names: a name an earlier tour run made (its mod is there now) gives way, the minute-only ones too");
        Require(TourCatalog.Prefill("Your first animation edit 2", "", "Tour") == "Your first animation edit 2"
                && TourCatalog.Prefill("My Pose your character 2026-12-19 14-05-42", "", "Tour") == "My Pose your character 2026-12-19 14-05-42"
                && TourCatalog.Prefill("Find what you're wearing 2026-12-19 14-05-42", "", "Tour") == "Find what you're wearing 2026-12-19 14-05-42",
            "tour names: a name that only looks like one stays");
        Require(TourCatalog.IsNewModCode(InstantEdit.Models.ResultCode.VanillaModCreated) && TourCatalog.IsNewModCode(InstantEdit.Models.ResultCode.VanillaModCreatedWithWarnings)
                && !TourCatalog.IsNewModCode(InstantEdit.Models.ResultCode.ExportApplied) && !TourCatalog.IsNewModCode(InstantEdit.Models.ResultCode.VanillaModCreateFailed),
            "tour names: only a game model's first export counts as a new mod");
    }

    public static void RunTextureTour()
    {
        var completed = new List<string>();
        var runner = new TourRunner(() => completed, () => { });

        // A texture with earlier work opens without a new mod: Save isn't asked for, Revert is only pointed at.
        var world = new FakePlugin { PickedTextureMenu = true };
        var tour = TourCatalog.Find(TourCatalog.Build(world.Seams()), TourCatalog.TextureKey)!;
        runner.Start(tour);
        runner.Tick(_ => true);
        runner.Next();
        world.Opens++;
        world.EditorOpen = true;
        world.HasDocument = true;
        world.Session = Guid.NewGuid();
        world.NeedsMod = true;
        runner.Tick(_ => true);
        runner.Next();
        runner.Next();
        runner.Tick(_ => true);
        world.Strokes++;
        runner.Tick(_ => true);
        runner.Next();
        runner.Next();
        runner.Tick(_ => true);
        world.Stack++;
        runner.Tick(_ => true);
        runner.Next();
        world.Dirty = true;
        runner.Next();
        Require(runner.Step is { Target: TourTargetIds.TexRevert, Kind: TourStepKind.Next } && runner.IsLast,
            "texture tour: a session the tour didn't open as a new mod skips Save and points at Revert, last");
        runner.Next();
        Require(!runner.Running, "texture tour: and Done there finishes it without a save");

        // A modded texture with unsaved work from before: never saved, Revert only pointed at.
        world = new FakePlugin { PickedTextureMenu = true, Dirty = true };
        tour = TourCatalog.Find(TourCatalog.Build(world.Seams()), TourCatalog.TextureKey)!;
        runner.Start(tour);
        runner.Tick(_ => true);
        runner.Next();
        world.Opens++;
        world.EditorOpen = true;
        world.HasDocument = true;
        world.Session = Guid.NewGuid();
        runner.Tick(_ => true);
        runner.Next();
        runner.Next();
        runner.Tick(_ => true);
        world.Strokes++;
        runner.Tick(_ => true);
        runner.Next();
        runner.Next();
        runner.Tick(_ => true);
        world.Stack++;
        runner.Tick(_ => true);
        runner.Next();
        runner.Next();
        Require(runner.Step is { Target: TourTargetIds.TexRevert, Kind: TourStepKind.Next } && runner.IsLast,
            "texture tour, modded texture: one with earlier unsaved work skips Save and points at Revert, last");
    }

    public static void RunClipPick()
    {
        var runner = new TourRunner(() => new List<string>(), () => { });
        foreach (var key in new[] { TourCatalog.AnimationKey, TourCatalog.CutsKey, TourCatalog.BonesKey, TourCatalog.PoseKey, TourCatalog.EventsKey,
                     TourCatalog.LoopsKey, TourCatalog.PartnersKey })
        {
            var world = new FakePlugin { GPosing = true, TimelineShown = true };
            runner.Start(TourCatalog.Find(TourCatalog.Build(world.Seams()), key)!);
            runner.Tick(_ => true);
            bool Picking() => runner.Step?.Target == TourTargetIds.Loader;
            runner.Skip();
            Require(Picking(), $"clip pick, {key}: no Skip while no clip is open");

            // The window opens on the idle the character plays.
            world.ClipShown = true;
            runner.Tick(_ => true);
            Require(Picking() && runner.Step!.Skippable, $"clip pick, {key}: a clip that opened by itself doesn't pass the step, and Skip keeps it");
            world.Picks++;
            world.AsksDiscard = true;
            runner.Tick(_ => true);
            Require(Picking() && !runner.Step!.Skippable, $"clip pick, {key}: a pick waits while the Timeline asks about unsaved edits");
            world.AsksDiscard = false;
            world.ClipShown = false;
            runner.Tick(_ => true);
            Require(Picking(), $"clip pick, {key}: a pick waits until its clip is read");
            world.ClipShown = true;
            runner.Tick(_ => true);
            Require(!Picking(), $"clip pick, {key}: a clip the user picked goes on");

            // Started again with that clip open: it still asks, and Skip goes on with it.
            runner.Start(TourCatalog.Find(TourCatalog.Build(world.Seams()), key)!);
            runner.Tick(_ => true);
            runner.Tick(_ => true);
            Require(Picking(), $"clip pick, {key}: a clip open from before still shows the step");
            runner.Skip();
            Require(!Picking(), $"clip pick, {key}: Skip goes on with the open clip");
        }
        runner.End();
    }

    public static void RunMenuReading()
    {
        var runner = new TourRunner(() => new List<string>(), () => { });
        foreach (var (key, pick, last) in new[] { (TourCatalog.PoseKey, TourTargetIds.MenuLayerAmplitude, TourTargetIds.LayerMenu[^1]),
                     (TourCatalog.LoopsKey, TourTargetIds.MenuFixJitter, TourTargetIds.FixMenu[^1]) })
        {
            var world = new FakePlugin { GPosing = true, TimelineShown = true, ClipShown = true };
            var tour = TourCatalog.Find(TourCatalog.Build(world.Seams()), key)!;
            var at = tour.Steps.ToList().FindIndex(step => step.Shows is not null);
            runner.Start(tour with { Steps = [tour.Steps[at], new("end", "End", "Done.")] });
            Require(runner.Step?.Target == pick, $"menu reading, {key}: it starts at the entry to pick");
            foreach (var target in new[] { last, pick, last })
            {
                world.Hovered = target;
                for (var i = 0; i < 200; i++)
                    runner.Tick(_ => true);
                Require(runner.Index == 0 && runner.Step?.Target == target, $"menu reading, {key}: the entry under the mouse stays, up or down the list");
            }
            var read = runner.Step!.Body;
            world.Hovered = null;
            runner.Tick(_ => true);
            Require(runner.Step?.Body == read, $"menu reading, {key}: the mouse off the list keeps what it said last");
            world.Layers++;
            runner.Tick(_ => true);
            Require(runner.Index == 1, $"menu reading, {key}: only the pick goes on");
        }
        runner.End();
    }

    /// <summary> The spawn list closes for a new preset too, with no partner there yet: only a partner, or Skip, goes on. </summary>
    public static void RunPartnerPick()
    {
        var world = new FakePlugin { GPosing = true, TimelineShown = true, ClipShown = true, SpawnOpen = true };
        var tour = TourCatalog.Find(TourCatalog.Build(world.Seams()), TourCatalog.PartnersKey)!;
        var at = tour.Steps.ToList().FindIndex(step => step.Target == TourTargetIds.ActorPresets);
        var runner = new TourRunner(() => new List<string>(), () => { });
        runner.Start(tour with { Steps = [tour.Steps[at], new("end", "End", "Done.")] });
        runner.Tick(_ => true);
        world.SpawnOpen = false;
        for (var i = 0; i < 200; i++)
            runner.Tick(_ => true);
        Require(runner.Index == 0, "partner pick: the list closed without a partner keeps the step");
        world.Partners++;
        runner.Tick(_ => true);
        Require(runner.Index == 1, "partner pick: a spawned partner goes on");
        runner.End();
    }

    public static void RunVanillaOffer()
    {
        var fake = new FakePlugin();
        var rows = false;
        fake.Marked = id => id != TourTargetIds.OnScreenRowMore || rows;
        var basics = TourCatalog.Find(TourCatalog.Build(fake.Seams()), TourCatalog.BasicsKey)!;
        var completed = new List<string>();
        var unticks = 0;
        var saves = 0;
        TourHint? current = null;
        TourVanillaOffer? offer = null;
        var runner = new TourRunner(() => completed, () => { }, ended: tour => offer!.Ended(tour));
        offer = new TourVanillaOffer(() => fake.Vanilla, () =>
            {
                fake.Vanilla = false;
                unticks++;
            }, () => saves++, () => runner.Running, () => true, () => current, hint => current = hint, () => current = null);
        // As the overlay does: the hint goes, then its answer runs.
        void Answer(bool untick)
        {
            var hint = current!;
            current = null;
            (untick ? hint.OnPrimary : hint.OnSecondary)!();
        }
        // Starts the basics tour with no texture row on screen and walks it to Include vanilla.
        void ToVanilla(bool vanilla)
        {
            fake.Vanilla = vanilla;
            fake.Kinds.Clear();
            rows = false;
            runner.Start(basics);
            runner.Tick(_ => true);
            runner.Next();
            runner.Next();
            runner.Tick(_ => true);
            fake.Kinds.Add(ResourceKinds.Texture);
            runner.Tick(_ => true);
            Require((runner.Step?.Target == TourTargetIds.OnScreenVanilla) == !vanilla, "vanilla offer: the basics tour asks for Include vanilla, only while it's off");
        }
        void Tick()
        {
            runner.Tick(_ => true);
            fake.Vanilla = true;
            runner.Tick(_ => true);
            rows = true;
        }
        void Finish()
        {
            for (var i = 0; runner.Running && i < 20; i++)
                runner.Skip();
        }

        ToVanilla(false);
        Tick();
        Finish();
        offer.Tick();
        Require(!runner.Running && current?.Target == TourTargetIds.OnScreenVanilla,
            "vanilla offer: a tour that ticked Include vanilla offers to untick it as it finishes");
        Answer(untick: true);
        offer.Tick();
        Require(!fake.Vanilla && unticks == 1 && saves == 1 && current is null && !offer.Pending, "vanilla offer: Untick unticks it and saves, once");

        ToVanilla(false);
        Tick();
        runner.End();
        offer.Tick();
        Require(current?.Target == TourTargetIds.OnScreenVanilla, "vanilla offer: also when the tour is closed");
        Answer(untick: false);
        offer.Tick();
        Require(fake.Vanilla && unticks == 1 && saves == 1 && current is null && !offer.Pending, "vanilla offer: Keep it leaves it ticked, unsaved");

        // Ticked already: by the earlier run, which a new run doesn't carry over.
        ToVanilla(true);
        rows = true;
        runner.Tick(_ => true);
        Require(runner.Step?.Target == TourTargetIds.OnScreenRowMore, "vanilla offer: ticked already, the step goes on");
        Finish();
        offer.Tick();
        Require(current is null && !offer.Pending, "vanilla offer: none when it was ticked before the step showed");

        ToVanilla(false);
        Tick();
        fake.Vanilla = false;
        Finish();
        offer.Tick();
        Require(current is null && !offer.Pending, "vanilla offer: none when the user unticked it before the end");
        ToVanilla(false);
        Tick();
        Finish();
        offer.Tick();
        fake.Vanilla = false;
        offer.Tick();
        Require(current is null && !offer.Pending, "vanilla offer: unticked while it shows, it goes");
    }

    /// <summary> The plugin as the tours see it: the seams the tests drive over plain fields, the rest at rest. </summary>
    private sealed class FakePlugin
    {
        public bool Vanilla, PickedTextureMenu, EditorOpen, HasDocument, Dirty, NeedsMod, GPosing, TimelineShown, ClipShown, AsksDiscard;
        public int Opens, Stack, Strokes, Picks, Layers, Partners;
        public bool SpawnOpen;
        public string? Hovered;
        public Guid? Session;
        public Func<string, bool> Marked = _ => true;
        public readonly List<ResourceKinds> Kinds = [];

        public TourSeams Seams() => new()
        {
            PenumbraAvailable = () => true,
            BlenderOnline = () => false,
            IsGPosing = () => GPosing,
            OpenMainWindow = () => { },
            ShowTab = _ => { },
            TexturesPicked = () => Kinds.LastOrDefault() == ResourceKinds.Texture,
            TextureMenuOpen = () => PickedTextureMenu,
            IncludeVanilla = () => Vanilla,
            OnScreenReading = () => false,
            Marked = id => Marked(id),
            QuickGroupShown = _ => true,
            PhysicsEditorOpen = () => false,
            HistoryHasRows = () => true,
            TextureSessionsAny = () => false,
            Now = () => new DateTime(2026, 12, 19, 14, 5, 42),
            ShowOnly = Kinds.Add,
            PickedTextureMenuOpen = () => PickedTextureMenu,
            HistorySaves = () => 0,
            HistoryUndos = () => 0,
            TextureModNamePending = () => false,
            PrefillTextureModName = _ => { },
            TextureEditorOpen = () => EditorOpen,
            ReopenTextureEditor = () => EditorOpen = true,
            TextureEditorOpens = () => Opens,
            TextureHasDocument = () => HasDocument,
            TextureDirty = () => Dirty,
            TextureStackCount = () => Stack,
            TexturePaintSteps = () => Strokes,
            TextureSaving = () => false,
            TextureSaves = () => 0,
            TextureSession = () => Session,
            TextureSessionNeedsMod = () => NeedsMod,
            ModelsSent = () => 0,
            LastSentGamePath = () => null,
            LastSentWasGame = () => false,
            NewModExports = () => 0,
            ModExports = () => 0,
            PointAtSource = _ => { },
            MaterialOpens = () => 0,
            MaterialOpen = () => false,
            ReopenMaterial = () => { },
            MaterialLoaded = () => false,
            MaterialEdits = () => 0,
            MaterialDirty = () => false,
            MaterialEditTarget = () => TourTargetIds.MatFirstValue,
            MaterialSourceIsGame = () => false,
            MaterialPresets = () => true,
            MaterialNaming = () => false,
            MaterialSaving = () => false,
            PrefillMaterialModName = _ => { },
            TimelineOpen = () => TimelineShown,
            ShowTimeline = () => { },
            ShowTimelineLoader = () => { },
            ResetTimelineScroll = () => { },
            TimelineClipOpen = () => ClipShown,
            TimelineClipPicks = () => Picks,
            TimelineAsksDiscard = () => AsksDiscard,
            TimelineClip = () => ClipShown ? "clip" : null,
            TimelineKeptHolds = () => false,
            TimelineCutParts = () => 1,
            TimelineClipMenuOpen = () => false,
            TimelineSounds = () => 0,
            TimelineSoundPickerOpen = () => false,
            TimelinePreviewPrint = () => null,
            TimelinePreviewBuilding = () => false,
            TimelineLive = () => false,
            TimelineLiveBlocked = () => null,
            TimelinePaused = () => false,
            TimelinePlaying = () => false,
            TimelinePlayhead = () => 0,
            TimelineLength = () => 120,
            TimelineAddLayerMenuOpen = () => false,
            TimelineOffsetLayers = () => 0,
            TimelineLayersOf = _ => Layers,
            TimelineJitterFixes = () => Layers,
            TimelineMenuHovered = () => Hovered,
            TimelineLayerKind = () => null,
            TimelineLayerAmount = () => null,
            TimelineLookFollow = () => null,
            TimelineDocument = () => null,
            TimelineSavePopupOpen = () => false,
            TimelineLastSave = () => null,
            TimelineSaving = () => false,
            TimelineSavesToNewMod = () => false,
            TimelineModName = () => string.Empty,
            TimelineOfferedModName = () => string.Empty,
            KeepTimelineSaveInNewMod = _ => { },
            TimelineLoops = () => false,
            TimelineCutSelected = () => null,
            TimelineLengthOpen = () => false,
            TimelineSpawnOpen = () => SpawnOpen,
            TimelinePartners = () => Partners,
            BonesOpen = () => false,
            ShowBones = () => { },
            TimelineBone = () => null,
            TimelineBoneKeyed = () => false,
            ShowPhysics = () => { },
            ShowPhysicsSimple = () => { },
            PhysicsSimpleParts = () => 2,
            PhysicsSimplePart = () => PhysicsPart.Chest,
            PhysicsLookMoves = _ => true,
            PhysicsBodyOpen = () => false,
            PhysicsBusy = () => false,
            PhysicsAreas = () => 2,
            PhysicsOpenAreas = () => 0,
            PhysicsFocus = () => PhysicsFocus.ForArea(0),
            PhysicsTab = () => 0,
            PhysicsCanMirror = () => true,
            PhysicsRevision = () => 0,
            PhysicsPreviewOn = () => false,
            PhysicsWalking = () => false,
            PhysicsFits = () => 0,
            PhysicsFitOpen = () => false,
            PhysicsSaveOpen = () => false,
            PhysicsSavesToNewMod = () => false,
            KeepPhysicsSaveInNewMod = _ => { },
            PhysicsSaves = () => 0,
            BuildOpen = () => false,
            OpenBuild = () => { },
            BuildItems = () => 0,
            BuildBrowsing = () => false,
            ShowBuildSetUp = () => { },
            ShowBuildOverview = () => { },
            BuildModName = () => string.Empty,
            BuildDefaultModName = () => string.Empty,
            SetBuildModName = _ => { },
            BuildRunning = () => false,
            BuildBlocked = () => null,
            BuildsSucceeded = () => 0,
        };
    }

    public static void RunOffer()
    {
        Require(TourOffer.AtLoad(setupCompleted: false, offered: false) == TourOfferKind.None, "tours card: a fresh install shows nothing before setup");
        Require(TourOffer.AfterSetup(offered: false) == TourOfferKind.SetUp, "tours card: setup's Finish shows You're set up");
        Require(TourOffer.AtLoad(setupCompleted: true, offered: false) == TourOfferKind.NewTours, "tours card: a user set up before tours gets New: tours");
        Require(TourOffer.AtLoad(setupCompleted: true, offered: true) == TourOfferKind.None && TourOffer.AfterSetup(offered: true) == TourOfferKind.None,
            "tours card: once answered it never shows again, setup run again included");
        Require(!TourOffer.ChangelogOpensAtLoad(false, "", "3.0.4"), "changelog: never opens over first-time setup");
        Require(TourOffer.ChangelogOpensAtLoad(true, "3.0.3", "3.0.4"), "changelog: opens for a new version once set up");
        Require(!TourOffer.ChangelogOpensAtLoad(true, "3.0.4", "3.0.4"), "changelog: stays closed for the version already seen");
    }
}
