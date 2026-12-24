using InstantEdit.Services;
using InstantEdit.Services.Actors;
using Penumbra.Api.Enums;

/// <summary>Partners: the player-name rule, a preset's name problems, the preset store, the spawn and despawn sequence and the plugin codes.</summary>
internal static class PartnerFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Names(check);
        Problems(check);
        Store(check);
        Service(check);
        Outcomes(check);
    }

    private static void Outcomes(Action<bool, string> check)
    {
        LinkOutcome applied = new(LinkStatus.Applied), missing = new(LinkStatus.Missing);
        check(PartnerCollections.Outcome(PenumbraApiEc.Success) == applied && PartnerCollections.Outcome(PenumbraApiEc.NothingChanged) == applied &&
              PartnerCollections.Outcome(PenumbraApiEc.CollectionMissing) == missing &&
              PartnerCollections.Outcome(PenumbraApiEc.InvalidIdentifier) == new LinkOutcome(LinkStatus.Failed, (int)PenumbraApiEc.InvalidIdentifier),
            "partner links: Penumbra's success and nothing changed apply, a missing collection is missing, anything else fails with its code");
        var users = Guid.NewGuid();
        check(PartnerCollections.ToAssignment(true, true, Guid.Empty) == new CollectionAssignment(true, Guid.Empty) &&
              PartnerCollections.ToAssignment(false, true, users) == null && PartnerCollections.ToAssignment(true, false, users) == new CollectionAssignment(false, users),
            "partner links: Penumbra's None (an empty Guid) is an individual assignment, an invalid object has none, and an inherited one isn't individual");
        check(GlamourerIpc.Outcome(0) == applied && GlamourerIpc.Outcome(1) == applied && GlamourerIpc.Outcome(4) == missing &&
              GlamourerIpc.Outcome(6) == new LinkOutcome(LinkStatus.Failed, 6),
            "partner links: Glamourer's success and nothing done apply, a missing design is missing, anything else fails with its code");
        check(CustomizePlusProfiles.Outcome(0) == applied && CustomizePlusProfiles.Outcome(3) == missing &&
              CustomizePlusProfiles.Outcome(255) == new LinkOutcome(LinkStatus.Failed, 255),
            "partner links: Customize+'s success applies, a missing profile is missing, anything else fails with its code");
    }

    private static void Names(Action<bool, string> check)
    {
        var good = new[] { "Partner One", "Xb Yq", "Partner One-two", "O'neil One", "Abcdefghij Klmnopqrst" };
        var bad = new[]
        {
            "Partner", "partner One", "XIVBridgeTest Partner", "A One", "Abcdefghijklmnop One", "Abcdefghijk Klmnopqrst",
            "Partner O--ne", "Partner O-'ne", "Partner  One", "Partner One Two", "Partner One-Two",
        };
        var wrong = good.Where(name => !PartnerNames.IsPlayerName(name)).Concat(bad.Where(PartnerNames.IsPlayerName)).ToArray();
        check(wrong.Length == 0, "partner names: player names are two capitalised parts of 2-15 letters, 21 characters at most" + Failed(string.Join('|', wrong)));
    }

    private static void Problems(Action<bool, string> check)
    {
        var id = Guid.NewGuid();
        var other = new PartnerPreset(Guid.NewGuid(), "Partner One", null, null, null);
        check(PartnerNames.Problem("  Partner One ", [], id, "Player One") == null, "partner problem: a trimmed free player name has no problem");
        check(PartnerNames.Problem("player one", [], id, "Player One") == PartnerNames.Yours, "partner problem: your own name, case ignored, is refused");
        check(PartnerNames.Problem("partner one", [other], id, null) == PartnerNames.Taken, "partner problem: another preset's name, case ignored, is taken");
        check(PartnerNames.Problem("Partner One", [other], other.Id, null) == null, "partner problem: a preset keeps its own name");
        check(PartnerNames.Problem("Partner", [], id, null) == PartnerNames.FirstLast, "partner problem: one name asks for a first and last name");
    }

    private static void Store(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-partner-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var warnings = new List<string>();
            var file = Path.Combine(temp, PartnerPresetStore.FileName);
            var store = new PartnerPresetStore(temp, warnings.Add);
            check(store.Presets.IsEmpty && warnings.Count == 0, "partner store: a new store is empty");

            var preset = new PartnerPreset(Guid.NewGuid(), " Partner One ", new PartnerLink(Guid.NewGuid(), "Partner mods"),
                new PartnerLink(Guid.NewGuid(), "Summer look"), new PartnerLink(Guid.NewGuid(), "Tall"));
            var saved = store.Save(preset, "Player One", out var error);
            var kept = preset with { Name = "Partner One" };
            check(saved && error == null && store.Presets.SequenceEqual([kept]) && new PartnerPresetStore(temp, warnings.Add).Presets.SequenceEqual([kept]) && warnings.Count == 0,
                "partner store: a saved preset with all three links is trimmed and read back equal by a new store");

            var renamed = kept with { Name = "Partner Two" };
            check(store.Save(renamed, null, out _) && store.Presets.SequenceEqual([renamed]) && new PartnerPresetStore(temp, warnings.Add).Presets.SequenceEqual([renamed]),
                "partner store: saving the same Id with a new name replaces it");
            check(!store.Save(renamed with { Name = "Partner" }, null, out var refused) && refused == PartnerNames.FirstLast && store.Presets.SequenceEqual([renamed]),
                "partner store: a name that isn't a player name is refused and nothing changes");
            check(!store.Save(new PartnerPreset(Guid.NewGuid(), "partner two", null, null, null), null, out var taken) && taken == PartnerNames.Taken,
                "partner store: another preset's name is refused");

            check(store.Delete(renamed.Id) && !store.Delete(renamed.Id) && store.Presets.IsEmpty && new PartnerPresetStore(temp, warnings.Add).Presets.IsEmpty,
                "partner store: delete removes the preset from memory and the file, and again does nothing");

            var goodId = Guid.NewGuid();
            File.WriteAllText(file, $$"""{ "Version": 1, "Presets": [ { "Id": "{{goodId}}", "Name": "Partner One", "Collection": null, "Design": null, "Profile": null }, { "Name": "Partner Two" } ], "OwnedAssignments": [] }""");
            warnings.Clear();
            var partial = new PartnerPresetStore(temp, warnings.Add);
            check(partial.Presets.Length == 1 && partial.Presets[0].Id == goodId && warnings.Count == 1 && File.Exists(file + ".bak"),
                "partner store load: an entry without an Id is skipped with one warning and the file is kept as .bak");

            File.Delete(file + ".bak");
            File.WriteAllText(file, "not json");
            warnings.Clear();
            var broken = new PartnerPresetStore(temp, warnings.Add);
            check(broken.Presets.IsEmpty && warnings.Count == 1 && File.Exists(file + ".bak") && File.ReadAllText(file + ".bak") == "not json",
                "partner store load: a file that isn't JSON loads empty, warns and is kept as .bak");

            broken.SetOwnsAssignment("Partner One", true);
            check(broken.OwnsAssignment("PARTNER ONE") && new PartnerPresetStore(temp, warnings.Add).OwnsAssignment("partner one"),
                "partner store: an owned assignment survives a reload, case ignored");
            broken.SetOwnsAssignment("partner one", false);
            check(!broken.OwnsAssignment("Partner One") && !new PartnerPresetStore(temp, warnings.Add).OwnsAssignment("Partner One"),
                "partner store: an assignment no longer owned is gone after a reload");

            // Two game clients keep the file open at once: each one's change goes onto what the other saved.
            File.Delete(file);
            warnings.Clear();
            PartnerPresetStore one = new(temp, warnings.Add), two = new(temp, warnings.Add);
            PartnerPreset ours = new(Guid.NewGuid(), "Partner One", null, null, null), theirs = new(Guid.NewGuid(), "Partner Two", null, null, null);
            one.Save(ours, null, out _);
            one.SetOwnsAssignment("Partner One", true);
            two.Save(theirs, null, out _);
            two.SetOwnsAssignment("Partner Two", true);
            one.Delete(ours.Id);
            var both = new PartnerPresetStore(temp, warnings.Add);
            check(both.Presets.SequenceEqual([theirs]) && both.OwnedAssignments.SequenceEqual(["Partner One", "Partner Two"]) && one.Presets.SequenceEqual([theirs]),
                "partner store: a change keeps what another game client saved since" + Failed(string.Join('|', both.Presets.Select(item => item.Name).Concat(both.OwnedAssignments))));
            check(!one.Save(new PartnerPreset(Guid.NewGuid(), "Partner Two", null, null, null), null, out var clash) && clash == PartnerNames.Taken,
                "partner store: a name another game client took is taken");
            two.Save(ours, null, out _);
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                one.Save(theirs with { Name = "Partner Three" }, null, out _);
            check(warnings.Count == 1 && new PartnerPresetStore(temp).Presets.SequenceEqual([theirs, ours]),
                "partner store: a changed file that can't be opened is left as it is, with a warning" + Failed(string.Join('|', warnings)));

            var memory = new PartnerPresetStore(null);
            check(memory.Save(new PartnerPreset(Guid.NewGuid(), "Partner One", null, null, null), null, out _) && memory.Presets.Length == 1,
                "partner store memory: without a folder presets are kept in memory");
            check(warnings.Count == 1, "partner store: nothing past the bad files warned" + Failed(warnings.Count == 1 ? null : string.Join('|', warnings)));
        }
        finally { Directory.Delete(temp, true); }
    }

    /// <summary>A check whose detail (the calls so far) is shown only when it fails.</summary>
    private delegate void Check(bool ok, string message, string? detail = null);

    private static void Service(Action<bool, string> report)
    {
        Check check = (ok, message, detail) => report(ok, message + (ok ? "" : Failed(detail)));

        Spawn_RefusedOutsideGPose(check);
        Spawn_RefusesYourName(check);
        Spawn_FullOrder(check);
        Spawn_ParentNotSelf(check);
        Spawn_ParentUnknown(check);
        Despawn_UndoesExactly(check);
        Despawn_RestoresPrevious(check);
        Spawn_LeftoverTreatedAsOurs(check);
        Spawn_LinkFailuresContinue(check);
        Spawn_DrawnLate(check);
        Spawn_LateStillWaitsForCollection(check);
        Spawn_AlreadySpawned(check);
        Spawn_NoSlot(check);
        GPoseEnd_DespawnsAll(check);
        LostActor_CleansWhatItCan(check);
        LostActor_UndoneLater(check);
        Despawn_AfterRename_UsesSpawnName(check);
        Despawn_PenumbraGone_KeepsLeftover(check);
        Delete_DespawnsFirst(check);
        Dispose_DespawnsOnFramework(check);
        GPoseEnd_LostActor_TakesLostPath(check);
        Spawn_AssignThrows_DeletesActor(check);
        Despawn_ReleaseThrows_StillDeletes(check);
        Update_ApplyThrows_OthersGoOn(check);
        Dispose_Throws_StillUnsubscribes(check);
        Despawn_RestoresNone(check);
        Spawn_NameAlreadySpawned(check);
        Despawn_RestoreFails_Warns(check);
        Spawn_NoCollectionLink(check);
        Spawn_CountsSpawns(check);
        PresetAt_TracksIndex(check);
        MoveToYou_MovesOnlyThePartner(check);
        Lift_RemovesTemp(check);
        PutBack_AppliesAgain(check);
        PutBack_Missing(check);
        Lift_NoProfile(check);
        Lift_NotPartner(check);
    }

    private static void Lift_RemovesTemp(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        var lifted = rig.Service.Lift(202);
        check(lifted && rig.Since(before).SequenceEqual(["remove T"]) && rig.Service.Find(preset.Id)?.TemporaryProfile == null,
            "partner recording: the preset's profile comes off for the recording", rig.Log);
    }

    private static void PutBack_AppliesAgain(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Service.Lift(202);
        var before = rig.Calls.Count;
        rig.Service.PutBack(202);
        var back = rig.Service.Find(preset.Id)?.TemporaryProfile;
        var put = rig.Since(before);
        before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(put.SequenceEqual(["profile 202 P"]) && back == TemporaryId && rig.Since(before).Contains("remove T"),
            "partner recording: the profile goes back on from its link afterwards, and Despawn removes that one", rig.Log);
    }

    private static void PutBack_Missing(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Service.Lift(202);
        rig.Profiles.Outcome = new LinkOutcome(LinkStatus.Missing);
        rig.Service.PutBack(202);
        var view = rig.Service.Find(preset.Id);
        check(view is { TemporaryProfile: null } && !view.Problems.IsEmpty,
            "partner recording: a profile that can't go back on is listed on the partner's row", rig.Log);
    }

    private static void Lift_NoProfile(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset() with { Profile = null };
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        check(!rig.Service.Lift(202) && rig.Calls.Count == before, "partner recording: a partner without a profile records with today's pause", rig.Log);
    }

    private static void Lift_NotPartner(Check check)
    {
        var rig = new Rig();
        rig.SpawnReady(FirstPreset());
        var before = rig.Calls.Count;
        check(!rig.Service.Lift(201) && rig.Calls.Count == before, "partner recording: your own character is left to today's pause", rig.Log);
    }

    private static void Spawn_CountsSpawns(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var first = rig.Service.Find(preset.Id)?.Spawn;
        rig.Service.Despawn(preset.Id);
        rig.SpawnReady(preset);
        var second = rig.Service.Find(preset.Id)?.Spawn;
        check(first == 1 && second == 2, "partner spawn: every spawn of a preset has a new number, so a respawn is told apart", $"{first} {second}");
    }

    private static void PresetAt_TracksIndex(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.Service.Spawn(preset);
        var waiting = rig.Service.PresetAt(202);
        rig.Ticks(PartnerService.CollectionFrames + 2);
        var ready = rig.Service.PresetAt(202);
        var other = rig.Service.PresetAt(201);
        rig.Service.Despawn(preset.Id);
        check(waiting == preset.Id && ready == preset.Id && other == null && rig.Service.PresetAt(202) == null,
            "partner index: the preset at an index while it spawns and once Ready, none for 201 or after Despawn", rig.Log);
    }

    private static void MoveToYou_MovesOnlyThePartner(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        var start = rig.Calls.Count;
        var unspawned = rig.Service.MoveToYou(preset.Id);
        var none = rig.Calls.Count - start;
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        var moved = rig.Service.MoveToYou(preset.Id);
        var calls = rig.Since(before).ToList();
        rig.Actors.MoveProblem = "Your GPose character isn't loaded yet";
        var refused = rig.Service.MoveToYou(preset.Id);
        check(unspawned == null && none == 0 && moved == null && calls.SequenceEqual(["move 202"]) && refused == "Your GPose character isn't loaded yet" &&
              rig.Service.Find(preset.Id) != null,
            "partner move: only a spawned partner moves, nothing else is called, and why a move was refused comes back; the partner stays", rig.Log);
    }

    private static void Despawn_RestoresNone(Check check)
    {
        var rig = new Rig();
        rig.Collections.Assignment = new CollectionAssignment(true, Guid.Empty);
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var ownedWhileSpawned = rig.Store.OwnsAssignment("Partner One");
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", $"assign 202 {Guid.Empty} false false", "delete 202"]) && !ownedWhileSpawned &&
              !rig.Store.OwnsAssignment("Partner One"),
            "partner despawn: the user's None assignment is put back and never recorded as ours", rig.Log);
    }

    private static void Spawn_NameAlreadySpawned(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        var saved = rig.Store.Save(preset, null, out _);
        rig.SpawnReady(preset);
        var renamed = rig.Store.Save(preset with { Name = "Partner Renamed" }, null, out _);
        var second = FirstPreset();
        var savedSecond = rig.Store.Save(second, null, out _);
        var refused = rig.Service.Spawn(second);
        check(saved && renamed && savedSecond && refused == PartnerNames.Taken && rig.Calls.Count(call => call.StartsWith("spawn ")) == 1 &&
              rig.Service.Find(second.Id) == null && rig.Service.Find(preset.Id)?.Name == "Partner One",
            "partner spawn: a name a spawned partner still has is taken, even after its preset was renamed", rig.Log);
    }

    private static void Despawn_RestoreFails_Warns(Check check)
    {
        var rig = new Rig();
        rig.Collections.Assignment = new CollectionAssignment(true, UsersId);
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Collections.AssignOutcome = new LinkOutcome(LinkStatus.Failed, 7);
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", "assign 202 X false false", "delete 202"]) && rig.Warnings.Count == 1 &&
              rig.Warnings[0].Contains("Partner One") && rig.Warnings[0].Contains("Failed") && rig.Service.Find(preset.Id) == null,
            "partner despawn: a restore Penumbra refuses is warned once and the actor is still deleted", rig.Log + " / " + string.Join('|', rig.Warnings));
    }

    private static void Spawn_NoCollectionLink(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset() with { Collection = null };
        var refused = rig.SpawnReady(preset);
        var view = rig.Service.Find(preset.Id);
        check(refused == null && rig.Calls.SequenceEqual(["spawn Partner One", "parent 202", "ready 202", "draw 202", "look 202 D", "profile 202 P"]) &&
              view is { Stage: PartnerStage.Ready } && view.Problems.IsEmpty && !rig.Store.OwnsAssignment("Partner One"),
            "partner spawn: a preset without a collection checks the parent but never reads or sets an assignment", rig.Log);
    }

    private static void GPoseEnd_LostActor_TakesLostPath(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Actors.Lost = true;
        rig.Actors.InGPose = false;
        var before = rig.Calls.Count;
        rig.Actors.Tick();
        check(rig.Since(before).SequenceEqual(["remove T"]) && rig.Store.OwnsAssignment("Partner One") && rig.Service.Find(preset.Id) == null,
            "partner despawn: an actor already gone when GPose ends only has its profile removed; its index is never touched", rig.Log);
    }

    private static void Spawn_AssignThrows_DeletesActor(Check check)
    {
        var rig = new Rig();
        rig.Collections.ThrowOnAssign = true;
        var preset = FirstPreset();
        var threw = false;
        try { rig.Service.Spawn(preset); }
        catch (InvalidOperationException) { threw = true; }
        rig.Actors.Tick();
        check(threw && rig.Calls.SequenceEqual(["spawn Partner One", "parent 202", "current 202", "assign 202 C true true", "delete 202"]) &&
              rig.Service.Find(preset.Id) == null && !rig.Store.OwnsAssignment("Partner One") && rig.Warnings.Count == 1,
            "partner spawn: a call that throws during the spawn deletes the actor, tracks nothing, warns and rethrows", rig.Log + " / " + string.Join('|', rig.Warnings));
    }

    private static void Despawn_ReleaseThrows_StillDeletes(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Looks.ThrowOnRelease = true;
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", "assign 202 null false true", "delete 202"]) && !rig.Store.OwnsAssignment("Partner One") &&
              rig.Service.Find(preset.Id) == null && rig.Warnings.Count == 1 && rig.Warnings[0].Contains("InvalidOperationException") && rig.Warnings[0].Contains("release"),
            "partner despawn: a step that throws is warned once and the later steps and the delete still run", rig.Log + " / " + string.Join('|', rig.Warnings));
    }

    private static void Update_ApplyThrows_OthersGoOn(Check check)
    {
        var rig = new Rig();
        var partnerOne = FirstPreset();
        var partnerTwo = FirstPreset() with { Name = "Partner Two" };
        rig.Service.Spawn(partnerOne);
        rig.Service.Spawn(partnerTwo);
        // The second partner, the last spawned, is stepped first each frame, so a throw there would starve the first without the isolation.
        rig.Looks.ThrowOnApply = 203;
        rig.Ticks(PartnerService.CollectionFrames + 2);
        var looksAfterTwo = rig.Calls.Count(call => call == "look 203 D");
        rig.Actors.Tick();
        var failed = rig.Service.Find(partnerTwo.Id);
        var other = rig.Service.Find(partnerOne.Id);
        check(failed is { Stage: PartnerStage.Ready } && failed.Problems.SequenceEqual([PartnerService.LinksFailed]) &&
              other is { Stage: PartnerStage.Ready, TemporaryProfile: not null } && other.Problems.IsEmpty &&
              looksAfterTwo == 1 && rig.Calls.Count(call => call == "look 203 D") == 1 && !rig.Calls.Contains("profile 203 P") && rig.Warnings.Count == 1,
            "partner frame: a partner whose link call throws is Ready with Could not apply partner links, never retried, and the other still gets ready",
            rig.Log + " / " + string.Join('|', rig.Warnings));
        var before = rig.Calls.Count;
        rig.Service.Despawn(partnerTwo.Id);
        check(rig.Since(before).SequenceEqual(["assign 203 null false true", "delete 203"]),
            "partner despawn: a look that threw is not released", rig.Log);
    }

    private static void Dispose_Throws_StillUnsubscribes(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Actors.Deleting = () => throw new InvalidOperationException("delete");
        var threw = false;
        try { rig.Service.Dispose(); }
        catch (InvalidOperationException) { threw = true; }
        var before = rig.Calls.Count;
        rig.Actors.Tick();
        check(threw && !rig.Actors.Subscribed && rig.Calls.Count == before,
            "partner dispose: a despawn that throws still drops the frame callback, so later frames do nothing", rig.Log);
    }

    private static void Spawn_RefusedOutsideGPose(Check check)
    {
        var rig = new Rig();
        rig.Actors.InGPose = false;
        var preset = FirstPreset();
        var refused = rig.Service.Spawn(preset);
        check(refused == PartnerService.NotInGPose && rig.Calls.Count == 0 && rig.Service.Find(preset.Id) == null,
            "partner spawn: out of GPose it is refused and nothing is called", rig.Log);
    }

    private static void Spawn_RefusesYourName(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset() with { Name = "Player One" };
        var refused = rig.Service.Spawn(preset);
        check(refused == PartnerNames.Yours && rig.Calls.Count == 0 && rig.Service.Find(preset.Id) == null,
            "partner spawn: your own character's name is refused before any actor is made", rig.Log);
    }

    private static void Spawn_FullOrder(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        var refused = rig.Service.Spawn(preset);
        var waiting = rig.Service.Find(preset.Id)?.Stage;
        rig.Ticks(PartnerService.CollectionFrames);
        var whileBuilding = rig.Calls.ToArray();
        var stillWaiting = rig.Service.Find(preset.Id)?.Stage;
        rig.Actors.Tick();
        var afterDraw = rig.Calls.ToArray();
        var drawn = rig.Service.Find(preset.Id)?.Stage;
        rig.Ticks(3);
        string[] assigned = ["spawn Partner One", "parent 202", "current 202", "assign 202 C true true"];
        string[] spawned = [.. assigned, "ready 202", "draw 202"];
        check(refused == null && whileBuilding.SequenceEqual(assigned) && stillWaiting == PartnerStage.Waiting && afterDraw.SequenceEqual(spawned) &&
              rig.Calls.SequenceEqual([.. spawned, "look 202 D", "profile 202 P", "ground 202"]),
            "partner spawn: spawn, parent check, previous assignment, assign, two frames for Penumbra's file list, ready, draw, the look and profile only once drawn, then the draw offset off once, a frame after", rig.Log);
        var view = rig.Service.Find(preset.Id);
        check(waiting == PartnerStage.Waiting && drawn == PartnerStage.Drawn && view is { Stage: PartnerStage.Ready, ObjectIndex: 202, Name: "Partner One" } &&
              view.PresetId == preset.Id && view.Problems.IsEmpty && view.TemporaryProfile == TemporaryId && rig.Store.OwnsAssignment("Partner One"),
            "partner spawn: the partner goes Waiting, Drawn, Ready with no problems, keeps the temporary profile and owns the new assignment");
    }

    private static void Spawn_ParentNotSelf(Check check)
    {
        var rig = new Rig();
        rig.Collections.Parent = 201;
        var preset = FirstPreset();
        var refused = rig.Service.Spawn(preset);
        rig.Actors.Tick();
        check(refused == PartnerService.TreatedAsYou && rig.Calls.SequenceEqual(["spawn Partner One", "parent 202", "delete 202"]) &&
              rig.Service.Find(preset.Id) == null && !rig.Store.OwnsAssignment("Partner One"),
            "partner spawn: an actor Penumbra parents to you is deleted before any assignment", rig.Log);
    }

    private static void Spawn_ParentUnknown(Check check)
    {
        var rig = new Rig();
        rig.Collections.Parent = int.MinValue;
        var preset = FirstPreset();
        var refused = rig.Service.Spawn(preset);
        rig.Actors.Tick();
        check(refused == PartnerService.TreatedAsYou && rig.Calls.SequenceEqual(["spawn Partner One", "parent 202", "delete 202"]) &&
              rig.Service.Find(preset.Id) == null && !rig.Store.OwnsAssignment("Partner One"),
            "partner spawn: a parent Penumbra couldn't read refuses the spawn and deletes the actor before any assignment", rig.Log);
    }

    private static void Despawn_UndoesExactly(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        var undone = rig.Since(before);
        rig.Service.Despawn(preset.Id);
        check(undone.SequenceEqual(["remove T", "release 202", "assign 202 null false true", "delete 202"]) && rig.Calls.Count == before + 4 &&
              !rig.Store.OwnsAssignment("Partner One") && rig.Service.Find(preset.Id) == null,
            "partner despawn: removes the profile, releases the look, removes our assignment, deletes the actor, and again does nothing", rig.Log);
    }

    private static void Despawn_RestoresPrevious(Check check)
    {
        var rig = new Rig();
        rig.Collections.Assignment = new CollectionAssignment(true, UsersId);
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var ownedWhileSpawned = rig.Store.OwnsAssignment("Partner One");
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", "assign 202 X false false", "delete 202"]) && !ownedWhileSpawned &&
              !rig.Store.OwnsAssignment("Partner One"),
            "partner despawn: the user's own assignment is put back and never recorded as ours", rig.Log);
    }

    private static void Spawn_LeftoverTreatedAsOurs(Check check)
    {
        var rig = new Rig();
        rig.Store.SetOwnsAssignment("Partner One", true);
        rig.Collections.Assignment = new CollectionAssignment(true, OldId);
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", "assign 202 null false true", "delete 202"]) && !rig.Store.OwnsAssignment("Partner One"),
            "partner despawn: an assignment left by a crash is removed, not put back", rig.Log);
    }

    private static void Spawn_LinkFailuresContinue(Check check)
    {
        var rig = new Rig();
        rig.Collections.Available = false;
        rig.Looks.Outcome = new LinkOutcome(LinkStatus.Missing);
        rig.Profiles.Outcome = new LinkOutcome(LinkStatus.Failed, 255);
        var preset = FirstPreset();
        var refused = rig.SpawnReady(preset);
        var view = rig.Service.Find(preset.Id);
        check(refused == null && view is { Stage: PartnerStage.Ready, TemporaryProfile: null } &&
              view.Problems.Length == 3 &&
              rig.Calls.SequenceEqual(["spawn Partner One", "ready 202", "draw 202", "look 202 D", "profile 202 P"]),
            "partner spawn: links that fail are listed and the next step still runs; without Penumbra no collection call is made",
            rig.Log + (view == null ? "" : " / " + string.Join('|', view.Problems)));
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["delete 202"]),
            "partner despawn: only what applied is undone, so a failed look, profile and collection leave just the delete", rig.Log);
    }

    private static void Spawn_DrawnLate(Check check)
    {
        var rig = new Rig();
        rig.Actors.NeverReady = true;
        rig.Actors.NeverDrawn = true;
        var preset = FirstPreset();
        rig.Service.Spawn(preset);
        rig.Ticks(PartnerService.CollectionFrames + 1);
        var waiting = rig.Service.Find(preset.Id)?.Stage == PartnerStage.Waiting && !rig.Calls.Contains("draw 202");
        rig.Now = TimeSpan.FromSeconds(1.5);
        rig.Actors.Tick();
        var late = rig.Service.Find(preset.Id);
        var drawnLate = late is { Stage: PartnerStage.Drawn } && late.Problems.SequenceEqual([PartnerService.DrawnLate]) && rig.Calls[^1] == "draw 202";
        rig.Now = TimeSpan.FromSeconds(2);
        rig.Actors.Tick();
        var stillDrawn = rig.Service.Find(preset.Id)?.Stage == PartnerStage.Drawn && !rig.Calls.Contains("look 202 D");
        rig.Now = TimeSpan.FromSeconds(2.6);
        rig.Actors.Tick();
        var view = rig.Service.Find(preset.Id);
        check(waiting && drawnLate && stillDrawn && view is { Stage: PartnerStage.Ready } && view.Problems.SequenceEqual([PartnerService.DrawnLate]) &&
              rig.Calls.Contains("look 202 D") && rig.Calls.Contains("profile 202 P"),
            "partner spawn: an actor never ready is drawn after 1 s, one more second without a draw object applies the links anyway, and Drawn late shows once", rig.Log);
    }

    private static void Spawn_LateStillWaitsForCollection(Check check)
    {
        var rig = new Rig();
        rig.Actors.NeverReady = true;
        var preset = FirstPreset();
        rig.Service.Spawn(preset);
        // A hitch: the first frames after the spawn come a second late.
        rig.Now = TimeSpan.FromSeconds(5);
        rig.Ticks(PartnerService.CollectionFrames);
        var held = !rig.Calls.Contains("draw 202") && rig.Service.Find(preset.Id) is { Stage: PartnerStage.Waiting, Problems.IsEmpty: true };
        rig.Actors.Tick();
        check(held && rig.Calls[^1] == "draw 202" && rig.Service.Find(preset.Id)?.Problems.SequenceEqual([PartnerService.DrawnLate]) == true,
            "partner spawn: a draw that timed out still waits the frames Penumbra needs for the assigned collection", rig.Log);
    }

    private static void Spawn_AlreadySpawned(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var before = rig.Calls.Count;
        var again = rig.Service.Spawn(preset);
        check(again == null && rig.Calls.Count == before && rig.Service.Find(preset.Id)?.ObjectIndex == 202,
            "partner spawn: a preset already spawned spawns nothing more", rig.Log);
    }

    private static void Spawn_NoSlot(Check check)
    {
        var rig = new Rig();
        rig.Actors.SpawnProblem = "No free actor slotss";
        var preset = FirstPreset();
        var refused = rig.Service.Spawn(preset);
        rig.Actors.Tick();
        check(refused == "No free actor slotss" && rig.Calls.SequenceEqual(["spawn Partner One"]) && rig.Service.Find(preset.Id) == null,
            "partner spawn: the actor's own refusal is returned and nothing else is called", rig.Log);
    }

    private static void GPoseEnd_DespawnsAll(Check check)
    {
        var rig = new Rig();
        var partnerOne = FirstPreset();
        var partnerTwo = FirstPreset() with { Name = "Partner Two" };
        rig.Service.Spawn(partnerOne);
        rig.Service.Spawn(partnerTwo);
        rig.Ticks(PartnerService.CollectionFrames + 2);
        var bothReady = rig.Service.Find(partnerOne.Id)?.Stage == PartnerStage.Ready && rig.Service.Find(partnerTwo.Id) is { Stage: PartnerStage.Ready, ObjectIndex: 203 };
        rig.Actors.InGPose = false;
        var before = rig.Calls.Count;
        rig.Actors.Tick();
        var undone = rig.Since(before);
        check(bothReady && undone.Contains("delete 202") && undone.Contains("delete 203") && undone.Count(call => call.StartsWith("remove ")) == 2 &&
              rig.Service.Find(partnerOne.Id) == null && rig.Service.Find(partnerTwo.Id) == null &&
              !rig.Store.OwnsAssignment("Partner One") && !rig.Store.OwnsAssignment("Partner Two"),
            "partner despawn: the first frame out of GPose despawns every partner", rig.Log);
    }

    private static void LostActor_CleansWhatItCan(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Actors.Lost = true;
        var before = rig.Calls.Count;
        rig.Actors.Tick();
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T"]) && rig.Store.OwnsAssignment("Partner One") && rig.Service.Find(preset.Id) == null,
            "partner lost: an actor gone by itself only has its profile removed, and the assignment stays recorded as ours", rig.Log);
    }

    private static void LostActor_UndoneLater(Check check)
    {
        // A partner goes by itself and its preset is deleted: the next despawn takes its assignment off, through the actor leaving then.
        var rig = new Rig();
        PartnerPreset gone = FirstPreset(), kept = FirstPreset() with { Id = Guid.NewGuid(), Name = "Partner Two" },
            other = new(Guid.NewGuid(), "Partner Three", null, null, null);
        void Vanish(PartnerPreset preset)
        {
            rig.SpawnReady(preset);
            rig.Actors.Lost = true;
            rig.Actors.Tick();
            rig.Actors.Lost = false;
        }
        foreach (var preset in new[] { gone, kept, other })
            rig.Store.Save(preset, null, out _);
        Vanish(gone);
        Vanish(kept);
        rig.Service.Delete(gone.Id);
        rig.SpawnReady(other);
        var before = rig.Calls.Count;
        rig.Service.Despawn(other.Id);
        check(rig.Since(before).SequenceEqual(["rename 204 Partner One", "assign 204 null false true", "delete 204"]) &&
              !rig.Store.OwnsAssignment("Partner One") && rig.Store.OwnsAssignment("Partner Two"),
            "partner lost: once its preset is deleted the next despawn removes its assignment; one with a preset waits for its own spawn", rig.Log);

        // The user's own collection for the name comes back too, through a respawn or, without the preset, through another partner.
        foreach (var deleted in new[] { false, true })
        {
            rig = new Rig();
            rig.Store.Save(gone, null, out _);
            rig.Collections.Assignment = new CollectionAssignment(true, UsersId);
            Vanish(gone);
            rig.Collections.Assignment = new CollectionAssignment(true, CollectionId);
            if (deleted)
                rig.Service.Delete(gone.Id);
            var next = deleted ? other : gone;
            rig.SpawnReady(next);
            before = rig.Calls.Count;
            rig.Service.Despawn(next.Id);
            check(rig.Since(before).Contains("assign 203 X false false") && rig.Since(before).Contains("rename 203 Partner One") == deleted &&
                  !rig.Store.OwnsAssignment("Partner One"),
                "partner lost: the user's own assignment is put back later" + (deleted ? ", its preset deleted" : ""), rig.Log);
        }
    }

    private static void Despawn_AfterRename_UsesSpawnName(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.Store.Save(preset, null, out _);
        rig.SpawnReady(preset);
        var owned = rig.Store.OwnsAssignment("Partner One");
        rig.Store.Save(preset with { Name = "Partner Renamed" }, null, out _);
        var name = rig.Service.Find(preset.Id)?.Name;
        rig.Service.Despawn(preset.Id);
        check(owned && name == "Partner One" && !rig.Store.OwnsAssignment("Partner One") && !rig.Store.OwnsAssignment("Partner Renamed") && rig.Calls[^1] == "delete 202",
            "partner despawn: a preset renamed while spawned clears the assignment of the name it spawned with", rig.Log);
    }

    private static void Despawn_PenumbraGone_KeepsLeftover(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        rig.Collections.AssignOutcome = new LinkOutcome(LinkStatus.NotLoaded);
        var before = rig.Calls.Count;
        rig.Service.Despawn(preset.Id);
        check(rig.Since(before).SequenceEqual(["remove T", "release 202", "assign 202 null false true", "delete 202"]) && rig.Store.OwnsAssignment("Partner One") &&
              rig.Service.Find(preset.Id) == null,
            "partner despawn: an assignment Penumbra couldn't remove stays recorded as ours and the actor is still deleted", rig.Log);
    }

    private static void Delete_DespawnsFirst(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.Store.Save(preset, null, out _);
        rig.SpawnReady(preset);
        int? listedAtDelete = null;
        rig.Actors.Deleting = () => listedAtDelete = rig.Store.Presets.Length;
        rig.Service.Delete(preset.Id);
        check(listedAtDelete == 1 && rig.Calls[^1] == "delete 202" && rig.Store.Presets.IsEmpty && rig.Service.Find(preset.Id) == null,
            "partner delete: a spawned preset is despawned, then removed from the store", rig.Log);
    }

    private static void Dispose_DespawnsOnFramework(Check check)
    {
        var rig = new Rig();
        var preset = FirstPreset();
        rig.SpawnReady(preset);
        var subscribed = rig.Actors.Subscribed;
        var before = rig.Calls.Count;
        rig.Service.Dispose();
        check(subscribed && !rig.Actors.Subscribed &&
              rig.Since(before).SequenceEqual(["onframework", "remove T", "release 202", "assign 202 null false true", "delete 202"]) &&
              rig.Service.Find(preset.Id) == null,
            "partner dispose: every partner is despawned on the framework thread and the frame callback is dropped", rig.Log);
    }

    private static readonly Guid CollectionId = Guid.NewGuid(), DesignId = Guid.NewGuid(), ProfileId = Guid.NewGuid(), TemporaryId = Guid.NewGuid(),
        UsersId = Guid.NewGuid(), OldId = Guid.NewGuid();

    /// <summary>A preset named Partner One with all three links: collection C "Duo", design D "Partner", profile P "Tall".</summary>
    private static PartnerPreset FirstPreset() => new(Guid.NewGuid(), "Partner One", new PartnerLink(CollectionId, "Duo"), new PartnerLink(DesignId, "Partner"),
        new PartnerLink(ProfileId, "Tall"));

    /// <summary>How the calls name an id: C, D, P, T (the temporary profile), X (the user's collection), Old (a leftover), or null.</summary>
    private static string Label(Guid? id) =>
        id == null ? "null" : id == CollectionId ? "C" : id == DesignId ? "D" : id == ProfileId ? "P" : id == TemporaryId ? "T" : id == UsersId ? "X" : id == OldId ? "Old" : id.Value.ToString();

    private static string Flag(bool value) => value ? "true" : "false";

    /// <summary>A service over fakes that log every game and plugin call to one list, and a clock the scenario sets.</summary>
    private sealed class Rig
    {
        public readonly List<string> Calls = [];
        public readonly List<string> Warnings = [];
        public readonly PartnerPresetStore Store = new(null);
        public readonly FakeActors Actors;
        public readonly FakeCollections Collections;
        public readonly FakeLooks Looks;
        public readonly FakeProfiles Profiles;
        public readonly PartnerService Service;
        public TimeSpan Now;

        public Rig()
        {
            Actors = new FakeActors(Calls);
            Collections = new FakeCollections(Calls);
            Looks = new FakeLooks(Calls);
            Profiles = new FakeProfiles(Calls);
            Service = new PartnerService(Store, Actors, Collections, Looks, Profiles, () => Now, Warnings.Add);
        }

        /// <summary>Spawns, then runs the frames that wait for the collection, draw it and apply its links.</summary>
        public string? SpawnReady(PartnerPreset preset)
        {
            var refused = Service.Spawn(preset);
            for (var frame = 0; frame < 10 && Service.Find(preset.Id) is { Stage: not PartnerStage.Ready }; frame++)
                Actors.Tick();
            return refused;
        }

        public void Ticks(int frames)
        {
            for (var frame = 0; frame < frames; frame++)
                Actors.Tick();
        }

        public string[] Since(int count) => Calls.Skip(count).ToArray();

        public string Log => string.Join('|', Calls);
    }

    /// <summary>Hands out object indices from 202; the draw object shows the frame after the draw.</summary>
    private sealed class FakeActors(List<string> calls) : IPartnerActors
    {
        public event Action? Updated;
        public bool InGPose { get; set; } = true;
        public string? PlayerName { get; set; } = "Player One";
        public string? SpawnProblem;
        public bool Lost, NeverReady, NeverDrawn;
        public Action? Deleting;
        private readonly Dictionary<ushort, int> drawnOn = [];
        private ushort next = 202;
        private int frame;

        public bool Subscribed => Updated != null;

        public void Tick()
        {
            frame++;
            Updated?.Invoke();
        }

        public (SpawnedActor? Actor, string? Problem) Spawn(string name)
        {
            calls.Add("spawn " + name);
            if (SpawnProblem != null)
                return (null, SpawnProblem);
            var index = next++;
            return (new SpawnedActor((uint)(index - 200), index, 0x10000 + index), null);
        }

        public bool Exists(SpawnedActor actor) => !Lost;

        public (System.Numerics.Vector3 Offset, float Yaw)? Placement(SpawnedActor actor) => null;

        public string? Place(SpawnedActor actor, System.Numerics.Vector3 offset, float yaw)
        {
            calls.Add("place");
            return null;
        }

        public bool ReadyToDraw(SpawnedActor actor)
        {
            calls.Add($"ready {actor.ObjectIndex}");
            return !NeverReady;
        }

        public void Draw(SpawnedActor actor)
        {
            calls.Add($"draw {actor.ObjectIndex}");
            drawnOn[actor.ObjectIndex] = frame;
        }

        public bool IsDrawn(SpawnedActor actor) => !NeverDrawn && drawnOn.TryGetValue(actor.ObjectIndex, out var drawn) && frame > drawn;

        public void ClearDrawOffset(SpawnedActor actor) => calls.Add($"ground {actor.ObjectIndex}");

        public bool? Visible(ushort objectIndex) => null;

        public void SetVisible(ushort objectIndex, bool visible) => calls.Add($"{(visible ? "show" : "hide")} {objectIndex}");

        public void ShowAll() => calls.Add("show all");

        public string? MoveProblem;

        public string? MoveToYou(SpawnedActor actor)
        {
            calls.Add($"move {actor.ObjectIndex}");
            return MoveProblem;
        }

        public void Rename(SpawnedActor actor, string name) => calls.Add($"rename {actor.ObjectIndex} {name}");

        public void Delete(SpawnedActor actor)
        {
            Deleting?.Invoke();
            calls.Add($"delete {actor.ObjectIndex}");
        }

        public void OnFramework(Action action)
        {
            calls.Add("onframework");
            action();
        }
    }

    /// <summary>Parents each actor to itself and reports no individual assignment unless the scenario sets one.</summary>
    private sealed class FakeCollections(List<string> calls) : IPartnerCollections
    {
        public bool Available { get; set; } = true;
        public int? Parent;
        public CollectionAssignment? Assignment;
        public LinkOutcome AssignOutcome = new(LinkStatus.Applied);
        public bool ThrowOnAssign;

        public IReadOnlyList<PartnerLink> List() => [];

        public int ParentOf(int objectIndex)
        {
            calls.Add($"parent {objectIndex}");
            return Parent ?? objectIndex;
        }

        public CollectionAssignment? Current(int objectIndex)
        {
            calls.Add($"current {objectIndex}");
            return Assignment;
        }

        public LinkOutcome Assign(int objectIndex, Guid? collection, bool allowCreate, bool allowDelete)
        {
            calls.Add($"assign {objectIndex} {Label(collection)} {Flag(allowCreate)} {Flag(allowDelete)}");
            return ThrowOnAssign ? throw new InvalidOperationException("assign") : AssignOutcome;
        }
    }

    private sealed class FakeLooks(List<string> calls) : IPartnerLooks
    {
        public bool Available => true;
        public LinkOutcome Outcome = new(LinkStatus.Applied);
        public int? ThrowOnApply;
        public bool ThrowOnRelease;

        public IReadOnlyList<PartnerLink> List() => [];

        public LinkOutcome Apply(int objectIndex, Guid design)
        {
            calls.Add($"look {objectIndex} {Label(design)}");
            return objectIndex == ThrowOnApply ? throw new InvalidOperationException("look") : Outcome;
        }

        public void Release(int objectIndex)
        {
            calls.Add($"release {objectIndex}");
            if (ThrowOnRelease)
                throw new InvalidOperationException("release");
        }
    }

    /// <summary>Hands out the temporary profile T when the apply succeeds.</summary>
    private sealed class FakeProfiles(List<string> calls) : IPartnerProfiles
    {
        public bool Available => true;
        public LinkOutcome Outcome = new(LinkStatus.Applied);

        public IReadOnlyList<PartnerLink> List() => [];

        public (LinkOutcome Outcome, Guid? Temporary) Apply(ushort objectIndex, Guid profile)
        {
            calls.Add($"profile {objectIndex} {Label(profile)}");
            return (Outcome, Outcome.Status == LinkStatus.Applied ? TemporaryId : null);
        }

        public void Remove(Guid temporary) => calls.Add("remove " + Label(temporary));
    }

    private static string Failed(string? detail) => string.IsNullOrEmpty(detail) ? "" : $" ({detail})";
}
