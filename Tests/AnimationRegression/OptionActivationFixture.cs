using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;
using Penumbra.Api.Enums;

/// <summary>
/// A save into an option turns that option on in its actor's collection: the mod on where it was off, raised where another
/// mod would win, the group's other picks kept where it already played; the journal keeps what the collection had for undo.
/// </summary>
internal static class OptionActivationFixture
{
    private static readonly Guid Collection = Guid.Parse("3b7e91d2-5c4a-4f08-9a61-d2e8f0b4c7a5");

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        ExistingOption(check);
        var off = OptionActivation.Plan(new CollectionBefore(Collection, false, 3, ["You"], false), "Partner", null);
        check(off.Enable && off.Priority == null && off.Options.SequenceEqual(["Partner"]),
            "a mod that is off is turned on with only the new option");

        var on = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["You"], false), "Partner", null);
        check(!on.Enable && on.Options.SequenceEqual(["You", "Partner"]),
            "a mod already on keeps the group's other options and adds the new one");

        check(OptionActivation.Plan(new CollectionBefore(Collection, true, 3, [], false), "Partner", 12).Priority == 12,
            "a mod another one outranks is raised above it");
        check(OptionActivation.Plan(new CollectionBefore(Collection, true, 3, [], false), "Partner", 2).Priority == null,
            "a mod already above the others keeps its priority");

        var inheritedOff = OptionActivation.Plan(new CollectionBefore(Collection, false, 3, ["You"], true), "Partner", null);
        check(inheritedOff.Enable && inheritedOff.Options.SequenceEqual(["Partner"]),
            "a mod inherited as off is turned on with only the new option");
        var inheritedOn = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["You"], true), "Partner", null);
        check(!inheritedOn.Enable && inheritedOn.Options.SequenceEqual(["You", "Partner"]),
            "a mod inherited as on keeps the parent's options and adds the new one");
        var batchInherited = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["Old", "You"], true), "Partner", null, elsewhere: ["you"]);
        check(!batchInherited.Enable && batchInherited.Options.SequenceEqual(["Old", "Partner"]),
            "a mod inherited as on leaves out the options the batch turned on for other collections");
        var batchOwn = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["You"], false), "Partner", null, elsewhere: ["You"]);
        check(batchOwn.Options.SequenceEqual(["You", "Partner"]), "the collection's own picks stay, the batch's options among them");
        var outranked = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["You"], false), "Partner", 9);
        check(!outranked.Enable && outranked.Priority == 9 && outranked.Options.SequenceEqual(["Partner"]),
            "a mod on but outranked is raised with only the new option");

        var again = OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["You", "Partner"], false), "Partner", null);
        check(again.Options.SequenceEqual(["You", "Partner"]), "an option already on is listed once");

        Priorities(check);
        GamePaths(check);
        Applying(check, reject);
        Restoring(check, reject);
        Journals(check);
    }

    private static void Priorities(Action<bool, string> check)
    {
        check(ModActivation.PriorityAboveConflicts([(4, () => false), (2, () => false)]) == null,
            "with no mod serving the option's paths there is nothing to go above");
        check(ModActivation.PriorityAboveConflicts([(4, () => false), (7, () => true), (2, () => true)]) == 8,
            "the option goes one above the highest mod serving its paths");
        var below = ModActivation.PriorityAboveConflicts([(-5, () => true)]);
        check(below == -4 && OptionActivation.Plan(new CollectionBefore(Collection, true, 0, [], false), "Partner", below).Priority == null,
            "a mod below the target's priority leaves it where it is");
        check(ModActivation.PriorityAboveConflicts([(int.MaxValue, () => true)]) == int.MaxValue, "a mod at the highest priority is tied");
        check(ModActivation.PriorityAboveConflicts([(4, () => false), (7, () => false)], aboveEvery: true) == 8 &&
              ModActivation.PriorityAboveConflicts([], aboveEvery: true) == null,
            "an option with meta manipulations goes above every enabled mod");
        check(!OptionActivation.RaisesAboveEvery(new AnimationEditJournal { OptionManipulations = ["{\"Type\":\"Atch\"}"] }) &&
              !OptionActivation.RaisesAboveEvery(new AnimationEditJournal { OptionManipulations = ["{\"Type\":\"Atch\"}"], Manipulations = new() }),
            "the collection's manipulations copied into the option don't raise it above every mod");
        check(OptionActivation.RaisesAboveEvery(new AnimationEditJournal { Manipulations = new() { Added = ["{\"Type\":\"Atch\"}"] } }),
            "the edit's own attach overrides raise it above every mod");
        check(ModActivation.NextPriorityAboveConflicts([(-5, () => true)], true) == 1, "a new mod still goes no lower than 1");
        TwoNewMods(check);
    }

    /// <summary>Two new mods saved at once: the second reads the enabled mods only once the first is set, so they don't tie.</summary>
    private static void TwoNewMods(Action<bool, string> check)
    {
        var enabled = new List<int> { 4 };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Configure(Task wait)
        {
            var read = enabled.ToArray();
            await wait;
            var priority = ModActivation.NextPriority(read);
            enabled.Add(priority);
            return priority;
        }
        var first = ModActivation.OneNewModAtATimeAsync(() => Configure(release.Task));
        var second = ModActivation.OneNewModAtATimeAsync(() => Configure(Task.CompletedTask));
        var waited = !second.IsCompleted;
        release.SetResult();
        var priorities = Task.WhenAll(first, second).GetAwaiter().GetResult();
        check(waited && priorities.SequenceEqual([5, 6]), "a second new mod's priority is worked out once the first is set, one above it");
    }

    private static void GamePaths(Action<bool, string> check)
    {
        static AnimationFileChange File(string gamePath, bool raceCopy = false, string? aliasOf = null, bool shared = false) =>
            new(gamePath, "C:/mod/" + gamePath, "Couple Poses", "C:/mod", gamePath, "", "after", "", "", AliasOf: aliasOf, RaceCopy: raceCopy,
                SharedDependency: shared);
        var paths = OptionActivation.GamePaths([
            File("chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap"),
            File("Chara/Human/C0801/Animation/A0001/bt_common/emote/pose04_loop.pap"),
            File("chara/human/c1401/animation/a0001/bt_common/emote/pose04_loop.pap", raceCopy: true),
            File("chara/common/texture/prop_b.tex", aliasOf: "chara/common/texture/prop_a.tex"),
            File("sound/instant_edit/bell_00000000.scd", shared: true),
            File("vfx/spell/texture/spark.atex", shared: true),
        ]);
        check(paths.SetEquals(["chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap", "chara/common/texture/prop_b.tex"]),
            "the option's paths count once each with an alias's, without the race copies nor the library files copied in");
    }

    private static void Applying(Action<bool, string> check, Action<Action, string> reject)
    {
        var calls = new List<string>();
        PenumbraApiEc Call(string name) { calls.Add(name); return PenumbraApiEc.Success; }
        OptionActivation.Apply(new CollectionChange(true, 12, ["You", "Partner"]),
            options => Call("options " + string.Join("+", options)), priority => Call("priority " + priority), enabled => Call("enabled " + enabled));
        check(calls.SequenceEqual(["options You+Partner", "priority 12", "enabled True"]),
            "the options are set first, then the priority, then the mod on");

        calls.Clear();
        OptionActivation.Apply(OptionActivation.OwnOption("You"),
            options => Call("options " + string.Join("+", options)), priority => Call("priority " + priority), enabled => Call("enabled " + enabled));
        check(calls.SequenceEqual(["options You"]), "a new mod picks only its own option");

        reject(() => OptionActivation.Apply(new CollectionChange(true, null, ["Partner"]),
            _ => PenumbraApiEc.Success, _ => PenumbraApiEc.Success, _ => PenumbraApiEc.TemporarySettingDisallowed),
            "a refused setting fails the activation");

        calls.Clear();
        reject(() => OptionActivation.Apply(new CollectionChange(true, 12, ["Partner"]),
            options => Call("options " + string.Join("+", options)), _ => PenumbraApiEc.UnknownError, enabled => Call("enabled " + enabled), () => Call("inherit")),
            "a refused priority fails the activation of an inherited mod");
        check(calls.SequenceEqual(["options Partner", "inherit"]), "an inherited mod is inherited again when its activation fails partway");
    }

    /// <summary>
    /// A save into an option the mod had: a single-select group picks only it, and undo puts the earlier picks back, leaving the option
    /// picked where it was picked before the save.
    /// </summary>
    private static void ExistingOption(Action<bool, string> check)
    {
        check(OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["Default"], false), "Alt sway", null, single: true).Options.SequenceEqual(["Alt sway"]) &&
              OptionActivation.Plan(new CollectionBefore(Collection, true, 3, ["Props"], false), "Hats", null).Options.SequenceEqual(["Props", "Hats"]),
            "a single-select group picks only the option; a multi-select one adds it to the picks");

        var calls = new List<string>();
        PenumbraApiEc Call(string name) { calls.Add(name); return PenumbraApiEc.Success; }
        void Restore(CollectionBefore before, CollectionChange set, CollectionBefore now, string option, bool single)
        {
            calls.Clear();
            OptionActivation.Restore(before, set, "Style", option, now, ["Default", "Alt sway", "Props", "Hats"],
                picked => Call("options " + string.Join("+", picked)), priority => Call("priority " + priority),
                enabled => Call("enabled " + enabled), () => Call("inherit"), _ => { }, existed: true, single: single);
        }
        CollectionBefore Now(bool enabled, string[] options) => new(Collection, enabled, 3, options, false);

        Restore(Now(true, ["Default"]), new CollectionChange(false, null, ["Alt sway"]), Now(true, ["Alt sway"]), "Alt sway", true);
        check(calls.SequenceEqual(["options Default"]), "a single-select group gets its earlier pick back");
        Restore(Now(true, ["Default"]), new CollectionChange(false, null, ["Alt sway"]), Now(true, ["Default"]), "Alt sway", true);
        check(calls.Count == 0, "a single-select pick changed since stays");
        Restore(Now(true, ["Props", "Hats"]), new CollectionChange(false, null, ["Props", "Hats"]), Now(true, ["Props", "Hats"]), "Hats", false);
        check(calls.SequenceEqual(["options Props+Hats"]), "an option picked before the save stays picked");
        Restore(Now(true, ["Props", "Hats"]), new CollectionChange(false, null, ["Props", "Hats"]), Now(true, ["Hats"]), "Hats", false);
        check(calls.Count == 0, "an option picked before the save isn't taken out when the picks changed since");
        Restore(Now(false, ["Props"]), new CollectionChange(true, null, ["Hats"]), Now(true, ["Hats"]), "Hats", false);
        check(calls.SequenceEqual(["options Props", "enabled False"]), "an option not picked before goes, and a mod the save turned on goes off");
    }

    private static void Restoring(Action<bool, string> check, Action<Action, string> reject)
    {
        var calls = new List<string>();
        var warnings = new List<string>();
        PenumbraApiEc Call(string name, PenumbraApiEc result = PenumbraApiEc.Success) { calls.Add(name); return result; }
        string[] inGroup = ["You", "Duo Pose", "Partner", "Second partner"];
        void Restore(CollectionBefore before, CollectionChange set, CollectionBefore? now, PenumbraApiEc options = PenumbraApiEc.Success, string saved = "Partner")
        {
            calls.Clear();
            warnings.Clear();
            OptionActivation.Restore(before, set, "Instant Edit", saved, now, inGroup,
                picked => Call("options " + string.Join("+", picked), options), priority => Call("priority " + priority),
                enabled => Call("enabled " + enabled), () => Call("inherit"), warnings.Add);
        }
        CollectionBefore Now(bool enabled, int priority, string[] options, bool inherited = false) => new(Collection, enabled, priority, options, inherited);

        // Off before: the save turned it on and raised it.
        var off = Now(false, 3, ["You"]);
        var raisedOn = new CollectionChange(true, 12, ["Partner"]);
        Restore(off, raisedOn, Now(true, 12, ["Partner"]));
        check(calls.SequenceEqual(["options You", "priority 3", "enabled False"]),
            "undo puts the group's earlier picks back, the priority back and the mod off");

        // Two saves into one collection on a mod that was off, undone newest first: each puts back the picks from before it.
        var picked = Now(false, 3, ["You", "Duo Pose"]);
        var second = new CollectionChange(false, null, ["Partner", "Second partner"]);
        Restore(Now(true, 12, ["Partner"]), second, Now(true, 12, ["Partner", "Second partner"]), saved: "Second partner");
        var newer = calls.ToList();
        Restore(picked, raisedOn, Now(true, 12, ["Partner"]));
        check(newer.SequenceEqual(["options Partner"]) && calls.SequenceEqual(["options You+Duo Pose", "priority 3", "enabled False"]),
            "two saves undone newest first put the picks back step by step, to those from before the first");

        Restore(off, raisedOn, Now(true, 20, ["Partner", "Duo Pose"]));
        check(calls.SequenceEqual(["options Duo Pose", "enabled False"]), "a priority changed since stays, as do options picked since");

        Restore(off, raisedOn, Now(false, 12, ["You"]));
        check(calls.SequenceEqual(["priority 3"]), "a mod turned off and an option taken out since are left alone");

        // On before: only the option goes.
        Restore(Now(true, 3, ["You"]), new CollectionChange(false, null, ["You", "Partner"]), Now(true, 3, ["You", "Partner"]));
        check(calls.SequenceEqual(["options You"]), "a mod that played keeps its other options and stays on");

        // Inherited or never set before: inherited again only while it is as the save left it, in every group.
        static Dictionary<string, IReadOnlyList<string>> Groups(params (string Group, string[] Picks)[] groups) =>
            groups.ToDictionary(group => group.Group, group => (IReadOnlyList<string>)group.Picks);
        CollectionBefore Picked(bool enabled, Dictionary<string, IReadOnlyList<string>> groups) =>
            Now(enabled, 0, [.. groups.GetValueOrDefault("Instant Edit") ?? []]) with { Groups = groups };
        var unset = Now(false, 0, [], inherited: true);
        var turnedOn = new CollectionChange(true, null, ["Partner"]) { Groups = Groups(("Instant Edit", ["Partner"]), ("Actors", [])) };
        Restore(unset, turnedOn, Picked(true, Groups(("Instant Edit", ["Partner"]), ("Actors", []))));
        check(calls.SequenceEqual(["inherit"]), "a mod never set there is unset again");

        Restore(unset, turnedOn, Picked(true, Groups(("Instant Edit", ["Partner", "You"]), ("Actors", []))));
        check(calls.SequenceEqual(["options You", "enabled False"]), "a mod changed since loses the option and goes off, as the save turned it on");

        Restore(unset, turnedOn, Picked(true, Groups(("Instant Edit", ["Partner"]), ("Actors", ["Duo Pose"]))));
        check(calls.SequenceEqual(["options ", "enabled False"]), "a later save's option in another group of the mod keeps it set, the mod off");

        var twoCases = new CollectionChange(true, null, ["Partner"]) { Groups = Groups(("Instant Edit", ["Partner"]), ("TOP", ["Lace"]), ("Top", ["Plain"])) };
        Restore(unset, twoCases, Picked(true, Groups(("Instant Edit", ["Partner"]), ("TOP", ["Lace"]), ("Top", ["Lace"]))));
        check(!calls.Contains("inherit"), "a changed pick in a group whose name differs from another's only in case keeps the mod's own settings");
        Restore(unset, new CollectionChange(true, null, ["Partner"]), Picked(true, Groups(("Instant Edit", ["Partner"]))));
        check(calls.SequenceEqual(["options ", "enabled False"]), "a save whose picks weren't read loses the option and goes off");

        // Inherited before and changed since: the priority the save raised still goes back, and the mod off.
        var raisedUnset = new CollectionChange(true, 12, ["Partner"]) { Groups = Groups(("Instant Edit", ["Partner"]), ("Actors", [])) };
        Restore(unset, raisedUnset, Now(true, 12, ["Partner", "You"]) with { Groups = Groups(("Instant Edit", ["Partner", "You"]), ("Actors", [])) });
        check(calls.SequenceEqual(["options You", "priority 0", "enabled False"]),
            "a mod inherited before and ticked since still gets its priority back and goes off");
        // A rollback once Penumbra refused turning the mod on: the picks are as set, the priority raised, every group's picks never read.
        Restore(Now(false, 3, ["You"], inherited: true), new CollectionChange(true, 12, ["Partner"]), Now(false, 12, ["Partner"]));
        check(calls.SequenceEqual(["options You", "priority 3"]), "a rollback of an inherited mod puts the raised priority back");

        Restore(unset, turnedOn, Now(true, 0, ["You"], inherited: true));
        check(calls.Count == 0, "a mod inherited again already is left alone");
        Restore(unset, turnedOn, null);
        check(calls.Count == 0, "a mod with no settings there any more is left alone");

        Restore(Now(true, 3, ["You"]), new CollectionChange(false, null, ["You", "Partner"]), Now(true, 3, ["You", "Partner"]), PenumbraApiEc.OptionMissing);
        check(warnings.Count == 1, "an option gone from the group is warned about");

        calls.Clear();
        warnings.Clear();
        OptionActivation.Restore(off, raisedOn, "Instant Edit", "Partner", Now(true, 12, ["Partner"]), ["Partner"],
            picked => Call("options " + string.Join("+", picked), picked.Contains("You") ? PenumbraApiEc.OptionMissing : PenumbraApiEc.Success),
            priority => Call("priority " + priority), enabled => Call("enabled " + enabled), () => Call("inherit"), warnings.Add);
        check(calls.SequenceEqual(["options You", "options ", "priority 3", "enabled False"]) && warnings.Count == 0,
            "an earlier pick gone from the group since still takes the option out");

        calls.Clear();
        warnings.Clear();
        OptionActivation.Restore(picked, raisedOn, "Instant Edit", "Partner", Now(true, 12, ["Partner"]), ["Duo Pose", "Partner"],
            sent => Call("options " + string.Join("+", sent), sent.Contains("You") ? PenumbraApiEc.OptionMissing : PenumbraApiEc.Success),
            priority => Call("priority " + priority), enabled => Call("enabled " + enabled), () => Call("inherit"), warnings.Add);
        check(calls.SequenceEqual(["options You+Duo Pose", "options Duo Pose", "priority 3", "enabled False"]) && warnings.Count == 0,
            "the earlier picks still in the group go back when one of them is gone");

        Restore(Now(true, 3, ["You"]), new CollectionChange(false, null, ["You", "Partner"]), Now(true, 3, ["You", "Partner"]), PenumbraApiEc.OptionGroupMissing);
        check(warnings.Count == 0, "a group gone already leaves nothing to put back");

        reject(() => Restore(Now(true, 3, ["You"]), new CollectionChange(false, null, ["You", "Partner"]), Now(true, 3, ["You", "Partner"]),
            PenumbraApiEc.TemporarySettingDisallowed), "a refused undo fails");
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-option-activation-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap", "pose04_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Collection, "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewOption, "", false, AnimationOperation.EditTimeline)
                { Option = new AnimationOptionTarget("Couple Poses", "Instant Edit", "Partner") };

            // A journal written before collections were recorded loads with none, so undo leaves the collection alone.
            var older = new AnimationJournalStore(temp);
            older.Save(new AnimationEditJournal { Id = request.Id, Request = request });
            var path = Path.Combine(temp, "AnimationEdits", request.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            check(json.Remove("Collection"), "a journal stores the collection's settings as Collection");
            File.WriteAllText(path, json.ToJsonString());
            check(new AnimationJournalStore(temp).Load().Single().Collection == null, "an older journal loads with no collection settings");

            var store = new AnimationJournalStore(Path.Combine(temp, "new"));
            var before = new CollectionBefore(Collection, true, 7, ["You", "Duo Pose"], false);
            store.Save(new AnimationEditJournal { Id = request.Id, Request = request, Collection = before,
                CollectionSet = new CollectionChange(false, 9, ["Partner"])
                    { Groups = new Dictionary<string, IReadOnlyList<string>> { ["Instant Edit"] = ["You", "Partner"], ["Actors"] = [] } } });
            var loaded = store.Load().Single();
            var back = loaded.Collection;
            check(back is { Collection: var id, Enabled: true, Priority: 7, Inherited: false } && id == Collection &&
                  back.GroupOptions.SequenceEqual(["You", "Duo Pose"]),
                "a journal keeps the collection's enabled state, priority, options and inheritance");
            check(loaded.CollectionSet is { Enable: false, Priority: 9, Groups: { } groups } set && set.Options.SequenceEqual(["Partner"]) &&
                  groups["Instant Edit"].SequenceEqual(["You", "Partner"]) && groups["Actors"].Count == 0,
                "a journal keeps what the save set in the collection, in every group");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }
}
