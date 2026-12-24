using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Build;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's Undo and Redo (<see cref="DraftUndo"/>): the step stack on its own, then through a draft
/// session, where every undo puts back the very draft each step started from and every redo the one it ended with.
/// </summary>
internal static class DraftUndoScenarios
{
    public static void Run()
    {
        StackSteps();
        StackCoalesces();
        StackFocusMoves();
        StackFollowUps();
        StackCapacity();
        StackSizeCap();
        SessionWalk();
        VariantGroupInTheStep();
        SelectionFollowsMovedMaterial();
        AuthorStaysOutOfUndo();
        SpentModIdStaysGone();
        PartsEditIsOneStep();
        OptionChangesAreSteps();
        UndoKeepsTheOptionView();
    }

    // ── The stack ────────────────────────────────────────────────────────────

    private static void StackSteps()
    {
        var undo = new DraftUndo();
        undo.Edited();
        undo.Tick(0, () => "B");
        Require(!undo.CanUndo && undo.UndoCount == 0, "draft undo: nothing is recorded before the draft has loaded");

        undo.Settle("A");
        Require(!undo.CanUndo && !undo.CanRedo && undo.Settled == "A", "draft undo: a load makes no step");

        undo.Edited();
        undo.Tick(0, () => "B");
        undo.Edited();
        undo.Tick(0, () => "B");
        Require(undo.UndoCount == 1 && undo.Settled == "B", "draft undo: an edit is a step, and one that changed nothing is none");

        undo.Edited();
        undo.Tick(0, () => "C");
        Require(undo.Undo(() => "C") == "B" && undo.Undo(() => "B") == "A" && undo.Undo(() => "A") == null,
            "draft undo: undo walks back step by step, and stops at the start");
        Require(undo.CanRedo && undo.Redo(() => "A") == "B" && undo.RedoCount == 1, "draft undo: redo goes forward again");

        undo.Edited();
        Require(!undo.CanRedo, "draft undo: no redo while an edit is open");
        undo.Tick(0, () => "D");
        Require(undo.RedoCount == 0 && undo.UndoCount == 2 && undo.Settled == "D", "draft undo: a new step clears what was undone");

        undo.Edited();
        Require(undo.Undo(() => "E") == "D" && undo.RedoCount == 1 && undo.Settled == "D",
            "draft undo: undo closes an open edit as a step first, and undoes it");
    }

    private static void StackCoalesces()
    {
        var undo = new DraftUndo();
        undo.Settle("A");
        undo.Edited();
        undo.Tick(5, () => "A1");
        undo.Edited();
        undo.Tick(5, () => "A12");
        Require(undo.UndoCount == 0 && undo.CanUndo, "draft undo: a step stays open while a box is typed into or a slider held");
        undo.Tick(0, () => "A123");
        Require(undo.UndoCount == 1 && undo.Settled == "A123" && undo.Undo(() => "A123") == "A",
            "draft undo: typing or a drag is one step once let go");
    }

    /// <summary>ImGui hands the focus from one box straight to the next (a click, Tab): no frame holds nothing, yet those are two steps.</summary>
    private static void StackFocusMoves()
    {
        var undo = new DraftUndo();
        undo.Settle("A");
        undo.Edited();
        undo.Tick(5, () => "name");
        undo.Edited();
        undo.Tick(5, () => "name typed");
        undo.Tick(7, () => "name typed");
        Require(undo.UndoCount == 1 && undo.Settled == "name typed", "draft undo: moving to another box closes the step of the one left");
        undo.Edited();
        undo.Tick(7, () => "description");
        undo.Edited();
        undo.Tick(7, () => "description typed");
        Require(undo.UndoCount == 1, "draft undo: the next box's typing stays one open step");
        undo.Tick(0, () => "description typed");
        Require(undo.UndoCount == 2 && undo.Undo(() => "description typed") == "name typed" && undo.Undo(() => "name typed") == "A",
            "draft undo: edits under two items held one after the other are two steps");
    }

    /// <summary>Besides the count, the kept snapshots' total size is capped: the oldest undo steps go first, then the oldest redo ones.</summary>
    private static void StackSizeCap()
    {
        var undo = new DraftUndo(maxChars: 10);
        undo.Settle("s000");
        foreach (var state in new[] { "s001", "s002", "s003" })
        {
            undo.Edited();
            undo.Tick(0, () => state);
        }
        Require(undo.UndoCount == 2 && undo.Undo(() => "s003") == "s002" && undo.Undo(() => "s002") == "s001" && undo.Undo(() => "s001") == null,
            $"draft undo: past the size cap the oldest undo step goes ({undo.UndoCount} left)");

        var big = new DraftUndo(maxChars: 6);
        big.Settle("a");
        big.Edited();
        big.Tick(0, () => "bbbbbbb");
        Require(big.Undo(() => "bbbbbbb") == "a" && !big.CanRedo && big.RedoCount == 0,
            "draft undo: with no undo step left to drop, the oldest redo one goes");
    }

    private static void StackFollowUps()
    {
        var undo = new DraftUndo();
        undo.Settle("A");
        undo.FollowedUp();
        undo.Tick(5, () => "A+group");
        Require(undo.UndoCount == 0 && undo.Settled == "A+group" && !undo.CanUndo,
            "draft undo: a change the plugin makes on its own moves the start without a step");

        undo.Edited();
        undo.Tick(5, () => "typing");
        undo.FollowedUp();
        undo.Tick(5, () => "typing+group");
        undo.Tick(0, () => "typed+group");
        Require(undo.UndoCount == 1 && undo.Undo(() => "typed+group") == "A+group",
            "draft undo: a change of the plugin's while an edit is open goes into that step");
    }

    private static void StackCapacity()
    {
        var undo = new DraftUndo();
        undo.Settle("0");
        for (int i = 1; i <= 150; i++)
        {
            undo.Edited();
            undo.Tick(0, () => i.ToString());
        }
        string current = "150";
        string? last = null;
        int undone = 0;
        while (undo.Undo(() => current) is { } earlier)
        {
            last = current = earlier;
            undone++;
        }
        Require(undone == DraftUndo.Capacity && last == "50", $"draft undo: the last {DraftUndo.Capacity} steps are kept ({undone}, back to {last})");
    }

    // ── Through a draft session ──────────────────────────────────────────────

    private static PortItem Gear(uint key, string name, ushort model, EquipSlot slot)
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = key, Name = name, ModelId = model, Slot = slot }));
        item.Models.Add(new RaceModelEntry { Race = PlayerRace.Midlander, Gender = PlayerGender.Female, SourcePath = $@"C:\made\up\{name}.mdl" });
        item.Materials.Add(new MaterialSetup { Name = $"mt_c0201e{model}_a" });
        return item;
    }

    /// <summary>A draft with one item in it, loaded: what the build window holds after <see cref="PortSession.EnsureLoaded"/>.</summary>
    private static (StudioSettings Settings, DraftStore Store, PortSession Session) Loaded(PortItem first)
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        store.Add(first.Key);
        store.Save([first], string.Empty, string.Empty);
        var session = new PortSession(null!, store);
        session.KeepUndo();
        session.Items.Add(store.Restore(first.Subject, out _));
        session.SettleUndo();   // as the end of a load
        return (settings, store, session);
    }

    private static string Now(DraftStore store, PortSession session) => store.Snapshot(session.Items, session.ModName, session.ModDescription);

    /// <summary>The frame after an edit, with nothing held.</summary>
    private static void Frame(PortSession session) => session.TickUndo(activeItem: 0);

    private static void SessionWalk()
    {
        var (settings, store, session) = Loaded(Gear(1, "Top", 6000, EquipSlot.Body));
        var states = new List<string> { Now(store, session) };
        Require(!session.CanUndo, "draft undo: the loaded modpack has nothing to undo");

        // 1: an item added (as AddItem does it).
        var gloves = Gear(2, "Gloves", 6001, EquipSlot.Hands);
        session.Items.Add(gloves);
        store.Add(gloves.Key);
        session.MarkDirty();
        Frame(session);
        states.Add(Now(store, session));

        // 2: a material renamed, typed letter by letter.
        var top = session.FindItem(1)!;
        foreach (var name in new[] { "mt_c0201e6000_b", "mt_c0201e6000_bo", "mt_c0201e6000_body" })
        {
            top.Materials[0].Name = name;
            session.MarkDirty();
            session.TickUndo(activeItem: 5);
        }
        Frame(session);
        states.Add(Now(store, session));

        // 3: an item taken out.
        session.RemoveItem(gloves.Key);
        Frame(session);
        states.Add(Now(store, session));

        // 4: a group with an option, then 5: the option renamed.
        var group = session.AddGroup("Colour", multi: false);
        var option = session.AddOption(group, "Red")!;
        Frame(session);
        states.Add(Now(store, session));
        session.Rename(option, "Blue");
        Frame(session);
        states.Add(Now(store, session));

        // 6: the name set in the Overview, with the mod id a failed build made.
        var modId = store.GetOrCreateModId();
        new DraftDetails(session, settings).Set(ModDetail.Name, "Ring Mod");
        Frame(session);
        states.Add(Now(store, session));

        // 7: Start over.
        session.ResetModpack();
        Frame(session);
        states.Add(Now(store, session));

        Require(states.Distinct().Count() == states.Count && session.CanUndo && !session.CanRedo,
            $"draft undo: each edit is a step of its own ({states.Distinct().Count()} distinct of {states.Count})");

        // Back to the start, one step at a time.
        for (int step = states.Count - 1; step > 0; step--)
        {
            if (step == 5)
                session.Selection = new Target(TargetKind.Model, 1, 7);
            if (step == 2)
                session.Selection = new Target(TargetKind.Material, 1, 0);
            if (step == 1)
                session.Selection = new Target(TargetKind.Item, 2);

            bool undone = session.Undo();
            Frame(session);
            Require(undone && Now(store, session) == states[step - 1], $"draft undo: undoing step {step} puts back the draft it started from");

            if (step == 7)
                Require(session.Items.Count == 1 && session.ModName == "Ring Mod" && settings.ModId == modId && store.Groups.Count == 1,
                    "draft undo: undoing Start over brings back the items, name, mod id and groups");
            if (step == 5)
                Require(session.Selection == new Target(TargetKind.Item, 1), $"draft undo: a selection no longer there falls back to its item ({session.Selection})");
            if (step == 3)
                Require(session.FindItem(gloves.Key) is { Materials.Count: 1 } && store.Keys.SequenceEqual([1u, 2u]),
                    "draft undo: undoing a remove puts the item back with its set-up");
            if (step == 2)
                Require(session.Selection == new Target(TargetKind.Material, 1, 0) && session.FindItem(1)!.Materials[0].Name == "mt_c0201e6000_a",
                    "draft undo: the material's name comes back, and a selection still there stays");
            if (step == 1)
                Require(session.Selection == null && session.Items.Count == 1 && !store.HasSavedSetup(gloves.Key),
                    "draft undo: an item's first add undone deselects it and leaves no set-up behind");
        }
        Require(!session.CanUndo && session.CanRedo, "draft undo: at the start nothing is left to undo, and restoring made no step");

        // And forward again.
        for (int step = 1; step < states.Count; step++)
        {
            bool redone = session.Redo();
            Frame(session);
            Require(redone && Now(store, session) == states[step], $"draft undo: redoing step {step} puts back the draft it ended with");
            if (step == 3)
                Require(session.FindItem(gloves.Key) == null && store.HasSavedSetup(gloves.Key),
                    "draft undo: redoing a remove takes the item out and keeps its set-up, as removing does");
        }
        Require(!session.CanRedo && session.Items.Count == 0 && settings.ModId == null && !store.HasSavedSetup(gloves.Key),
            "draft undo: redoing Start over empties the modpack again, the set-up kept for the removed item too");

        // A redo is cleared by a new edit.
        session.Undo();
        Frame(session);
        session.FindItem(1)!.Materials[0].Name = "mt_c0201e6000_other";
        session.MarkDirty();
        Frame(session);
        Require(!session.CanRedo && session.CanUndo, "draft undo: an edit after an undo drops the steps to redo");
    }

    /// <summary>Variant files set on a slot: the group the plugin makes for them is part of the same step, and comes and goes with it.</summary>
    private static void VariantGroupInTheStep()
    {
        var (_, store, session) = Loaded(Gear(1, "Top", 6000, EquipSlot.Body));
        var before = Now(store, session);
        session.FindItem(1)!.Materials[0].Textures.Add(new TextureSlot
        {
            Type = TextureType.Diffuse,
            Compression = TextureCompression.Auto,   // as AddTexture makes it: a slot still on the old flag reads back with the format set
            UseVariants = true,
            VariantPaths = [@"C:\made\up\Colours\red.tex", @"C:\made\up\Colours\blue.tex"],
        });
        session.MarkDirty();
        Frame(session);
        var after = Now(store, session);
        Require(store.Groups is [{ Options.Count: 2 }], $"draft undo: the group variant files need is made with their step ({store.Groups.Count} group(s))");

        session.Undo();
        Frame(session);
        Require(store.Groups.Count == 0 && Now(store, session) == before && !session.SyncVariantGroups() && !session.CanUndo,
            "draft undo: undoing the variant files takes their group out too, in one step");

        session.Redo();
        Frame(session);
        bool same = Now(store, session) == after, synced = session.SyncVariantGroups();
        Require(same && !synced && !session.CanRedo,
            $"draft undo: redo brings back the same group, and syncing makes no other (same {same}, synced {synced}, redo {session.CanRedo})");
    }

    /// <summary>
    /// An option's changes of the parts underneath (its own model, material copy, texture file and metadata) and a Let win
    /// are steps like any other: each undone puts back the draft it started from, each redone the one it ended with.
    /// </summary>
    private static void OptionChangesAreSteps()
    {
        var first = Gear(1, "Top", 6000, EquipSlot.Body);
        // As AddTexture makes it: a slot still on the old flag reads back with the format set.
        first.Materials[0].Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = @"C:\made\up\Top_d.png", Compression = TextureCompression.Auto });
        var (_, store, session) = Loaded(first);
        var colour = session.AddGroup("Colour", multi: false);
        var red = PackPlace.Of(colour.Id, session.AddOption(colour, "Red")!.Id);
        var extras = session.AddGroup("Extras", multi: true);
        var shine = PackPlace.Of(extras.Id, session.AddOption(extras, "Shine")!.Id);
        Frame(session);
        var states = new List<string> { Now(store, session) };

        PortItem Top() => session.FindItem(1)!;
        void Step(Action edit)
        {
            edit();
            Frame(session);
            states.Add(Now(store, session));
        }
        Step(() => session.ChangeModelIn(Top(), 0, red, @"C:\made\up\Top_red.mdl"));
        Step(() => session.ChangeMaterialIn(Top(), 0, shine));
        Step(() => session.ChangeTextureIn(Top(), 0, 0, red, @"C:\made\up\Top_red_d.png"));
        Step(() => session.ChangeMetaIn(Top(), red));
        Step(() => session.LetWin(red, shine));
        bool Changed() => Top() is { Models.Count: 2, Materials.Count: 2 } top && top.Materials[0].Textures[0].Changes.Count == 1 && top.Meta.In(red) != null
                          && store.Groups.IndexOf(store.Groups.First(g => g.Id == colour.Id)) > store.Groups.IndexOf(store.Groups.First(g => g.Id == extras.Id));
        Require(states.Distinct().Count() == states.Count && Changed(), $"option changes undo: each change is a step of its own ({states.Distinct().Count()} distinct of {states.Count})");

        for (int step = states.Count - 1; step > 0; step--)
        {
            bool undone = session.Undo();
            Frame(session);
            Require(undone && Now(store, session) == states[step - 1], $"option changes undo: undoing step {step} puts back the draft it started from{Difference(Now(store, session), states[step - 1])}");
        }
        Require(Top() is { Models.Count: 1, Materials.Count: 1 } top && top.Materials[0].Textures[0].Changes.Count == 0 && top.Meta.InPlaces.Count == 0,
            "option changes undo: at the start the item has nothing changed in an option");

        for (int step = 1; step < states.Count; step++)
        {
            bool redone = session.Redo();
            Frame(session);
            Require(redone && Now(store, session) == states[step], $"option changes undo: redoing step {step} puts back the draft it ended with");
        }
        Require(Changed(), "option changes undo: redone, every change and the Let win are back");
    }

    /// <summary>
    /// A part picked in an option's view stays picked there across Undo and Redo while it is still there; once the
    /// undo takes it away, the option itself is picked, so the view stays.
    /// </summary>
    private static void UndoKeepsTheOptionView()
    {
        var first = Gear(1, "Top", 6000, EquipSlot.Body);
        var (_, _, session) = Loaded(first);
        var colour = session.AddGroup("Colour", multi: false);
        var red = PackPlace.Of(colour.Id, session.AddOption(colour, "Red")!.Id);
        Frame(session);
        var material = new Target(TargetKind.Material, 1, 0);
        session.SelectIn(material, red);
        session.ChangeModelIn(session.FindItem(1)!, 0, red, @"C:\made\up\Top_red.mdl");
        Frame(session);
        session.SelectIn(material, red);

        Require(session.Undo() && session.Selection == material && session.SelectedIn == red,
            $"option view undo: the part picked in the option stays picked there ({session.Selection}, {session.SelectedIn})");
        Require(session.Redo() && session.Selection == material && session.SelectedIn == red,
            $"option view redo: and after a redo ({session.Selection}, {session.SelectedIn})");

        var copy = new Target(TargetKind.Model, 1, 1);
        Require(session.FindItem(1)!.Models.Count == 2, "option view undo: the option has its own model");
        session.SelectIn(copy, red);
        Require(session.Undo() && session.Selection == Target.ForPackOption(red),
            $"option view undo: a part the undo takes away leaves the option picked ({session.Selection}, {session.SelectedIn})");
    }

    /// <summary>Where two drafts first differ, for a failure's message; empty when they are the same.</summary>
    private static string Difference(string now, string expected)
    {
        int at = 0;
        while (at < now.Length && at < expected.Length && now[at] == expected[at])
            at++;
        if (at == now.Length && at == expected.Length)
            return string.Empty;
        int from = Math.Max(0, at - 80);
        string Around(string text) => text.Substring(from, Math.Min(text.Length - from, 240));
        return $" (at {at}: now ...{Around(now)}... / expected ...{Around(expected)}...)";
    }

    /// <summary>A material moved up and selected: undoing the move puts it back, and the selection goes with it, not with its old place.</summary>
    private static void SelectionFollowsMovedMaterial()
    {
        var top = Gear(1, "Top", 6000, EquipSlot.Body);
        top.Materials.Add(new MaterialSetup { Name = "mt_c0201e6000_b" });
        top.Materials.Add(new MaterialSetup { Name = "mt_c0201e6000_c" });
        var (_, _, session) = Loaded(top);
        var item = session.FindItem(1)!;
        session.MoveMaterial(item, 2, -1);   // selects it, now at 1
        Frame(session);
        session.Undo();
        var back = session.FindItem(1)!;
        Require(session.Selection == new Target(TargetKind.Material, 1, 2) && back.Materials[2].Name == "mt_c0201e6000_c",
            $"draft undo: a selected material moved back keeps the selection ({session.Selection})");
    }

    /// <summary>The author, version and website are shared by every mod you build, and Settings sets them too: no step, and an undo leaves them.</summary>
    private static void AuthorStaysOutOfUndo()
    {
        var (settings, _, session) = Loaded(Gear(1, "Top", 6000, EquipSlot.Body));
        session.FindItem(1)!.Materials[0].Name = "mt_c0201e6000_b";
        session.MarkDirty();
        Frame(session);
        var details = new DraftDetails(session, settings);
        details.Set(ModDetail.Author, "Ring Mod Author");
        details.Set(ModDetail.Version, "2.0");
        Frame(session);
        settings.ModWebsite = "https://example.invalid";   // as Settings sets it, with no edit recorded
        Frame(session);
        session.Undo();
        Require(!session.CanUndo && session.FindItem(1)!.Materials[0].Name == "mt_c0201e6000_a",
            "draft undo: changing the author or version makes no step");
        Require(settings.ModAuthor == "Ring Mod Author" && settings.ModVersion == "2.0" && settings.ModWebsite == "https://example.invalid",
            "draft undo: an undo leaves the author, version and website alone");
    }

    /// <summary>A mod id a clean build used isn't given back to the modpack by an undo: the next build makes a mod of its own.</summary>
    private static void SpentModIdStaysGone()
    {
        var (settings, store, session) = Loaded(Gear(1, "Top", 6000, EquipSlot.Body));
        var used = store.GetOrCreateModId();
        foreach (var name in new[] { "mt_c0201e6000_b", "mt_c0201e6000_c" })
        {
            session.FindItem(1)!.Materials[0].Name = name;
            session.MarkDirty();
            Frame(session);
        }
        session.ForgetModId();   // the build was clean
        Frame(session);
        // One undo goes back past the last edit: forgetting the id made no step of its own.
        session.Undo();
        Require(settings.ModId == null && session.FindItem(1)!.Materials[0].Name == "mt_c0201e6000_b",
            $"draft undo: forgetting the mod id makes no step, and undoing past a clean build leaves its mod id behind ({settings.ModId}, not {used})");
    }

    /// <summary>A Parts group set up on the two items of one model: one step, and undoing it puts back the set-up before.</summary>
    private static void PartsEditIsOneStep()
    {
        var (_, store, session) = Loaded(Gear(1, "Top", 6000, EquipSlot.Body));
        var dyed = Gear(7, "Dyed Top", 6000, EquipSlot.Body);
        session.Items.Add(dyed);
        store.Add(dyed.Key);
        session.FindItem(1)!.Meta.Parts = new PartToggleSetup { Name = "Layers" };
        dyed.Meta.Parts = new PartToggleSetup { Name = "Layers" };
        session.MarkDirty();
        Frame(session);
        var before = Now(store, session);

        foreach (var item in session.Items)
            item.Meta.Parts = new PartToggleSetup { Name = "Layers", Parts = { ["a"] = new PartSetup { Off = true } } };
        session.MarkDirty();
        Frame(session);
        var after = Now(store, session);
        Require(after != before, "draft undo: a Parts edit changes the draft");

        Require(session.Undo(), "draft undo: a Parts edit is a step");
        Frame(session);
        Require(Now(store, session) == before && session.Items.All(i => i.Meta.Parts is { Name: "Layers", Parts.Count: 0 }),
            "draft undo: undoing it puts back the set-up before, on both items, in one step");
        bool redone = session.Redo();
        Frame(session);
        Require(redone && Now(store, session) == after && session.FindItem(7)?.Meta.Parts?.Parts.GetValueOrDefault("a") is { Off: true },
            "draft undo: redo brings the edit back");
    }
}
