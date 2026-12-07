using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Timeline;
using static InstantEdit.Ui.Timeline.SaveBatchRules;

/// <summary>
/// Save every actor's popup: when it shows, its rows and why one is greyed, the shared collection warning, its header and
/// title, and why Save waits.
/// </summary>
internal static class SaveBatchFixture
{
    private const string Mod = "Couple Poses";
    private const string Pose = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";
    private const string Sit = "chara/human/c0801/animation/a0001/bt_common/emote/sit_loop.pap";
    private static readonly WorkspaceKey PartnerKey = new(new Guid("5d3f9a2e-7c41-4b8e-9f06-2a8c1e4b7d93"));
    private static readonly WorkspaceKey DuoKey = new(new Guid("b81e4c70-3a95-4f2d-8e6b-0c7d9a1f5e24"));
    private static readonly Guid Yours = new("e2a7c913-6b4d-4f80-a35e-91d0c8f42b67");
    private static readonly Guid Theirs = new("47c0b9e8-1d26-4a5f-b3e9-8f6a2c0d1e75");

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Popup(check);
        Order(check);
        Reasons(check);
        Notes(check);
        Conflicts(check);
        Texts(check);
        Problems(check);
        Steps(check);
        Targets(check);
        UndoTurns(check);
        SameFiles(check);
        BatchReads(check);
        LastBut(check);
        Paths(check);
        HiddenTicks(check);
        CancelWhileRunning(check);
        SaveTooltips(check);
        Existing(check);
        NewGroups(check);
    }

    /// <summary>
    /// New option into a new group: the group's name must be typed and no group of the mod's, its option name is checked only against the
    /// rows going into that new group, it takes no room in a full Instant Edit group, and its turn saves a new option of that group.
    /// </summary>
    private static void NewGroups(Action<bool, string> check)
    {
        static bool Free(string name) => true;
        var rows = RowsOf(AnimationDestination.NewOption, You(), Partner());
        var full = Meta(("Style", "Single", ["Default"]), ("Instant Edit", "Multi", Poses(32)));
        var names = new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "Pose 1", [PartnerKey] = "Pose 1" };
        Dictionary<WorkspaceKey, string> Groups(params (WorkspaceKey Key, string Name)[] typed) => typed.ToDictionary(pick => pick.Key, pick => pick.Name);

        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, full, newGroups: Groups((WorkspaceKey.Self, "Poses"), (PartnerKey, "Partner poses"))) == null,
            "NewGroups: rows going into new groups take no room in a full Instant Edit group, and Pose 1 is free in each");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, full, newGroups: Groups((WorkspaceKey.Self, "  "), (PartnerKey, "Partner poses"))) ==
              "Enter a group name.",
            "NewGroups: a blank group name holds Save");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, full, newGroups: Groups((WorkspaceKey.Self, " style "), (PartnerKey, "Partner poses"))) ==
              "That group name is taken.",
            "NewGroups: a group the mod has, whatever its case and spaces, can't be a new group");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, full, newGroups: Groups((WorkspaceKey.Self, "Poses"), (PartnerKey, "poses"))) ==
              "That option name is taken." &&
              Problem(rows, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "Pose 1", [PartnerKey] = "Pose 2" }, AnimationDestination.NewOption, "", Free,
                  Mod, full, newGroups: Groups((WorkspaceKey.Self, "Poses"), (PartnerKey, "poses"))) == null,
            "NewGroups: two rows typing one new group share it, so their option names must differ");
        check(Problem([rows[0], rows[1] with { Ticked = false }], names, AnimationDestination.NewOption, "", Free, Mod, full,
                  newGroups: Groups((WorkspaceKey.Self, "Poses"), (PartnerKey, ""))) == null,
            "NewGroups: an unticked row's blank group name holds nothing");
        check(Problem(rows, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "", [PartnerKey] = "Pose 1" }, AnimationDestination.NewOption, "", Free, Mod,
                  Meta(("Style", "Single", ["Default", "Alt sway"])), new Dictionary<WorkspaceKey, AnimationOptionMeta.ExistingOption>
                  { [WorkspaceKey.Self] = new("Style", "Alt sway", true) }, newGroups: Groups((PartnerKey, "Poses"))) == null,
            "NewGroups: one row into an existing option, another into a new group");
        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Free, null, null, newGroups: Groups((WorkspaceKey.Self, ""))) == "That option name is taken.",
            "NewGroups: New mod leaves the new groups aside");

        check(GroupOf(You(), Mod, full, " Poses ") == "Poses" && GroupOf(You(), Mod, full, null) == AnimationOptionMeta.EditGroup,
            "NewGroups: a row's group is its typed new group, trimmed, else the clip's own group");
        check(SaveBatchRun.For(AnimationDestination.NewOption, 0, "Pose 1", "Duo Pose", null, "couple_poses", Mod, group: "Poses").Option ==
              new AnimationOptionTarget("couple_poses", "Poses", "Pose 1"),
            "NewGroups: the turn saves a new option of the new group");
        var (added, created) = AnimationOptionMeta.AddOption(full, new AnimationOptionTarget("couple_poses", "Poses", "Pose 1"), new JsonObject(), new JsonArray());
        check(created && AnimationOptionMeta.GroupOptions(added, "Poses") is ["Pose 1"],
            "NewGroups: the save makes the group with its option in it");
    }

    /// <summary>
    /// New option into options the mod has: a row going into one needs no name and takes no room in the Instant Edit group, the option must
    /// still be in the mod and no other ticked row's; its turn saves into that option; the texts name it.
    /// </summary>
    private static void Existing(Action<bool, string> check)
    {
        static bool Free(string name) => true;
        var rows = RowsOf(AnimationDestination.NewOption, You(), Partner());
        var names = new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "", [PartnerKey] = "Partner" };
        var target = Meta(("Style", "Single", ["Default", "Alt sway"]), ("Instant Edit", "Multi", Poses(31)));
        var alt = new AnimationOptionMeta.ExistingOption("Style", "Alt sway", true);
        Dictionary<WorkspaceKey, AnimationOptionMeta.ExistingOption> Into(params (WorkspaceKey Key, AnimationOptionMeta.ExistingOption Option)[] picks) =>
            picks.ToDictionary(pick => pick.Key, pick => pick.Option);

        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target, Into((WorkspaceKey.Self, alt))) == null,
            "a row into an existing option needs no name and takes no room in the Instant Edit group");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target) == "The mod's Instant Edit group has room for 1 more option.",
            "without the pick both rows need room");
        var both = Into((WorkspaceKey.Self, alt), (PartnerKey, alt with { Option = "alt SWAY" }));
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target, both) == "Pick a different option for each actor.",
            "two rows can't go into one option");
        check(Problem([rows[0], rows[1] with { Ticked = false }], names, AnimationDestination.NewOption, "", Free, Mod, target, both) == null,
            "an unticked row's pick takes nothing");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target, Into((WorkspaceKey.Self, alt with { Option = "Gone" }))) ==
              AnimationOptionMeta.OptionGone,
            "an option no longer in the mod holds Save");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target, Into((PartnerKey, alt)), (row, _) => row.Actor.Key == PartnerKey) ==
              "Another option in this mod overrides Alt sway." &&
              Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target, Into((WorkspaceKey.Self, alt)), (row, _) => row.Actor.Key == PartnerKey) == null,
            "an option another option of the mod plays over holds Save, only for the row it is picked in");
        var styles = Meta(("Style", "Single", ["Default", "Alt sway", "Slow sway"]), ("Instant Edit", "Multi", Poses(30)));
        var apart = Into((WorkspaceKey.Self, alt), (PartnerKey, alt with { Option = "Slow sway" }));
        var oneCollection = RowsOf(AnimationDestination.NewOption, You(), Partner(Yours));
        check(Problem(oneCollection, names, AnimationDestination.NewOption, "", Free, Mod, styles, apart) == "Only one actor per collection can go into Style." &&
              Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, styles, apart) == null,
            "two actors of one collection can't go into options of one single-select group; of two collections they can");
        var styleSource = Meta(("Style", "Single", ["Default", "Alt sway"]), ("Instant Edit", "Multi", Poses(30)));
        styleSource["Groups"]![0]!["Options"]![0]!["Files"] = new JsonObject { [Pose] = "default/" + Pose };
        var fromStyle = You() with { SourceGamePath = Pose, SourceFile = "default\\" + Pose.Replace('/', '\\') };
        check(Problem(RowsOf(AnimationDestination.NewOption, fromStyle, Partner(Yours)), names, AnimationDestination.NewOption, "", Free, Mod, styleSource,
                  Into((PartnerKey, alt))) == "Only one actor per collection can go into Style.",
            "a new option in the clip's own single-select group and another actor's existing option there clash too");

        var variants = Meta(("Actors", "Single", ["100% Intensity"]), ("Instant Edit", "Multi", ["150%"]));
        variants["Groups"]![0]!["Options"]![0]!["Files"] = new JsonObject { [Pose] = "100_ Intensity/" + Pose };
        var own = You() with { SourceGamePath = Pose, SourceFile = "100_ Intensity\\" + Pose.Replace('/', '\\') };
        check(NewOptionGroup(own, Mod, variants) == "Actors" && NewOptionGroup(own, "Other Mod", variants) == AnimationOptionMeta.EditGroup &&
              NewOptionGroup(Partner(), Mod, variants) == AnimationOptionMeta.EditGroup,
            "a new option goes into the group of the option its clip plays from, else the Instant Edit group");
        var sourced = RowsOf(AnimationDestination.NewOption, own, Partner());
        check(Problem(sourced, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "150%", [PartnerKey] = "200%" },
                  AnimationDestination.NewOption, "", Free, Mod, variants) == null &&
              Problem(sourced, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "100% intensity", [PartnerKey] = "200%" },
                  AnimationDestination.NewOption, "", Free, Mod, variants) == "That option name is taken." &&
              Problem(sourced, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "200%", [PartnerKey] = "150%" },
                  AnimationDestination.NewOption, "", Free, Mod, variants) == "That option name is taken.",
            "each row's name is checked against its own group: 150% is free in Actors, taken in the Instant Edit group");
        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Free, null, null, Into((WorkspaceKey.Self, alt))) == "Enter an option name.",
            "New mod leaves the picks aside");

        check(SaveBatchRun.For(AnimationDestination.NewOption, 0, "", "Duo Pose", null, "couple_poses", Mod, alt) ==
              new SaveBatchRun.Target(AnimationDestination.NewOption, Mod, new AnimationOptionTarget("couple_poses", "Style", "Alt sway", Existing: true)),
            "a turn into an existing option saves into that option of the pressed clip's mod");
        check(SaveBatchRun.For(AnimationDestination.NewMod, 0, "You", "Duo Pose", null, Mod, Mod, alt).Option is { Existing: false, Group: AnimationOptionMeta.ActorsGroup },
            "New mod makes its own option whatever was picked");

        check(Header(AnimationDestination.NewOption, "Duo Pose", Mod, into: "Alt sway", anyExisting: true) == "Into Couple Poses, option Alt sway" &&
              Header(AnimationDestination.NewOption, "Duo Pose", Mod, anyExisting: true) == "Into Couple Poses",
            "the header names the existing option, and drops new options when any row goes into one");
        check(Title(1, AnimationDestination.NewOption, existing: true) == "Save" && Title(2, AnimationDestination.NewOption, existing: true) == "Save every actor",
            "one actor into an existing option is a plain Save");
        check(SaveTooltip(AnimationDestination.NewOption, true, null, "Alt sway", true) == "Save into the option Alt sway." &&
              SaveTooltip(AnimationDestination.NewOption, true, null, null, true) == "Save each ticked actor into its option in the mod.",
            "Save's tooltip names the option, or each actor's");
        check(SaveFooter.SavedLine("Animation saved.", false, true, true) == "Saved into the option.", "the saved line says it went into the option");
    }

    /// <summary>
    /// One actor, New option, its tick taken off, then Save to switched to New mod or In place: the rows go, and the tick no row shows
    /// no longer holds Save. With the rows shown, a tick taken off stays off.
    /// </summary>
    private static void HiddenTicks(Action<bool, string> check)
    {
        var names = new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "You" };
        static bool Off(WorkspaceKey _) => false;
        var option = Ticked(RowsOf(AnimationDestination.NewOption, You()), AnimationDestination.NewOption, Off);
        check(option is [{ Ticked: false }] &&
              Problem(option, names, AnimationDestination.NewOption, "", _ => true, Mod, Meta()) == "Tick an actor to save.",
            "HiddenTicks: New option shows its row, and a tick taken off there holds Save");
        foreach (var d in new[] { AnimationDestination.NewMod, AnimationDestination.InPlace })
        {
            var rows = Ticked(RowsOf(d, You()), d, Off);
            check(rows is [{ Ticked: true }] &&
                  HiddenRowProblem(rows, ShowRows(rows.Length, d), Problem(rows, names, d, "Duo Pose", _ => true, null, null)) == null,
                $"HiddenTicks: switched to {d}, no row shows and the tick taken off doesn't hold Save");
        }
        var two = Ticked(RowsOf(AnimationDestination.NewMod, You(), Partner()), AnimationDestination.NewMod, key => key != PartnerKey);
        check(two is [{ Ticked: true }, { Ticked: false }], "HiddenTicks: with rows, the tick taken off stays off");
        var greyed = Ticked(RowsOf(AnimationDestination.InPlace, You(), Partner(edited: false)), AnimationDestination.InPlace, _ => true);
        check(greyed[1] is { Enabled: false, Ticked: false }, "HiddenTicks: a greyed row stays as it is");
    }

    /// <summary>
    /// Cancel while the saves run: a one-turn run can be stopped while its turn waits or asks (a link track, a question) and ends; once its save
    /// runs only the save's own Cancel stops it. A run of several stops before the next actor.
    /// </summary>
    private static void CancelWhileRunning(Action<bool, string> check)
    {
        check(Cancel(cancels: false, stopping: false, alone: true, running: false) is (true, not null),
            "CancelWhileRunning: one actor whose turn still waits can cancel");
        check(Cancel(cancels: false, stopping: false, alone: true, running: true) is (false, { } why) && why != Cancel(true, false, true, true).Tooltip,
            "CancelWhileRunning: one actor whose save runs and can't stop: greyed, saying why, not that it stops the save");
        check(Cancel(cancels: true, stopping: false, alone: true, running: true) is (true, not null) &&
              Cancel(cancels: true, stopping: true, alone: false, running: true) is (true, not null),
            "CancelWhileRunning: a save that can stop can always be cancelled");
        check(Cancel(cancels: false, stopping: false, alone: false, running: true) is (true, not null) &&
              Cancel(cancels: false, stopping: false, alone: false, running: false) is (true, not null),
            "CancelWhileRunning: several actors stop before the next one");
        check(Cancel(cancels: false, stopping: true, alone: false, running: true) is (false, not null) &&
              Cancel(cancels: false, stopping: true, alone: true, running: false) is (false, null),
            "CancelWhileRunning: once stopping, greyed; a run of several says it stops after this actor");
    }

    /// <summary>Save's tooltip: with rows it speaks of each ticked actor, without them of the one actor; one face into a library names where.</summary>
    private static void SaveTooltips(Action<bool, string> check)
    {
        foreach (var d in new[] { AnimationDestination.NewMod, AnimationDestination.InPlace, AnimationDestination.Library })
            check(SaveTooltip(d, false, null) != SaveTooltip(d, true, null), $"SaveTooltips: {d} has a one-actor wording");
        const string Named = "Save the face into My Faces as cfxf_grin.";
        check(SaveTooltip(AnimationDestination.Library, false, Named) == Named && SaveTooltip(AnimationDestination.Library, true, Named) != Named &&
              SaveTooltip(AnimationDestination.NewMod, false, Named) != Named,
            "SaveTooltips: one face into a library says which library and name; rows and other places don't");
    }

    private static void Paths(Action<bool, string> check)
    {
        const string Startup = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_start.pap";
        const string Copy = "chara/human/c1401/animation/a0001/bt_common/emote/pose04_loop.pap";
        const string Kept = "chara/human/c0101/animation/a0001/bt_common/emote/pose04_loop.pap";
        var plan = new RaceCopyPlan([new RaceFile(Pose, 801, [801], RaceFileAction.Edited), new RaceFile(Copy, 1401, [1401], RaceFileAction.Rebuild),
            new RaceFile(Kept, 101, [101], RaceFileAction.Kept, InEditedMod: true)]);
        var own = new TimelineImport("vfx/own.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/own.avfx", [1]).Add("vfx/own_tex.atex", [2]), 1);
        var library = new TimelineImport("vfx/lib.avfx", ImmutableDictionary<string, byte[]>.Empty.Add("vfx/lib.avfx", [3]), 1, Library: "sound_library");
        var (conflict, option) = SaveFooter.BatchPaths([Pose.ToUpperInvariant()], [plan], [own, library], Startup);
        check(conflict.SetEquals([Pose, Copy, "vfx/own.avfx", "vfx/own_tex.atex"]),
            "the shared collection warning compares the clip, its race copies and its own added files, not a library's");
        check(option.SetEquals([Pose, Kept, Startup, "vfx/own.avfx", "vfx/own_tex.atex"]),
            "the New option note reads what activation reads: no race copies, with the other half and the mod's own other race files");
        var bare = SaveFooter.BatchPaths([Pose], [], [], null);
        check(bare.Conflict.SetEquals([Pose]) && bare.Option.SetEquals([Pose]), "a clip alone maps only itself");
    }

    private static void SameFiles(Action<bool, string> check)
    {
        var duo = Actor(DuoKey, "Duo", Theirs);
        var rows = RowsOf(AnimationDestination.InPlace, You(), Partner(), duo);
        string? File(WorkspaceKey key) => key == DuoKey ? "partner.pap" : key == PartnerKey ? "PARTNER.pap" : "you.pap";
        var same = SameFile(rows, File);
        check(same[0] is { Enabled: true, Ticked: true } && same[1] is { Enabled: true, Ticked: true } &&
              same[2] is { Enabled: false, Ticked: false, Reason: "Already saved with Partner." },
            "In place greys a second row on a file an earlier ticked row saves");
        var partnerOff = SameFile([rows[0], rows[1] with { Ticked = false }, rows[2]], File);
        check(partnerOff[2] is { Enabled: true, Ticked: true }, "with the first row unticked, the second saves the file");
        check(SameFile(rows, _ => null).SequenceEqual(rows), "a row whose file isn't known stays as it is");
    }

    private static void BatchReads(Action<bool, string> check)
    {
        var mods = Path.Combine(Path.GetTempPath(), "SaveBatchFixture", "Mods");
        var before = new AnimationResource(Pose, Path.Combine(mods, Mod, "pose.pap"), "hash-before", "couple_poses", Path.Combine(mods, Mod), "pose.pap", Mod);
        var written = Path.Combine(mods, "Duo Pose", "You", "pose_1.pap");
        var sources = new BatchSources();
        sources.Read(Yours, before);
        sources.Read(Yours, before with { ResolvedPath = written, Hash = "hash-after" });
        check(sources.Original(Yours, Pose, written) == null, "a file no save of the batch wrote is read as it resolves");
        sources.Wrote([new AnimationFileChange(Pose, written, "Duo Pose", Path.Combine(mods, "Duo Pose"), "You/pose_1.pap", "", "hash-after", "", "")]);
        check(sources.Original(Yours, Pose.ToUpperInvariant(), written.ToUpperInvariant()) == before,
            "a path resolving to a file an earlier save of the batch wrote stands for the file it resolved to first");
        check(sources.IsWritten(Pose, written) && !sources.IsWritten(Pose, before.ResolvedPath) && !sources.IsWritten(Sit, written),
            "the batch knows the files it wrote, by game path and file");
        check(sources.Original(Theirs, Pose, written) == null && sources.Original(Yours, Sit, written) == null &&
              sources.Original(Yours, Pose, before.ResolvedPath) == null,
            "not in a collection that read nothing before, nor for another game path or file");
        // A collection inheriting the one the option went on in plays the batch's file too: its own file from before stands for it.
        var theirsBefore = before with { ResolvedPath = Path.Combine(mods, "Other Pose", "pose.pap"), Hash = "hash-theirs", ModDirectory = "other_pose" };
        check(!sources.HasRead(Theirs, Pose), "the other collection hasn't read the path yet");
        sources.Read(Theirs, theirsBefore);
        check(sources.HasRead(Theirs, Pose.ToUpperInvariant()) && sources.Original(Theirs, Pose, written) == theirsBefore,
            "an inheriting collection resolving to the batch's file stands for its own file from before");

        // The options the batch turned on, by collection: another collection's are left out of what this one inherits.
        sources.TurnedOn(Yours, "Duo Pose", AnimationOptionMeta.ActorsGroup, "You");
        sources.TurnedOn(Theirs, "Duo Pose", AnimationOptionMeta.ActorsGroup, "Partner");
        check(sources.Elsewhere(Theirs, "duo pose", AnimationOptionMeta.ActorsGroup).SequenceEqual(["You"]) &&
              sources.Elsewhere(Yours, "Duo Pose", AnimationOptionMeta.ActorsGroup).SequenceEqual(["Partner"]) &&
              sources.Elsewhere(Theirs, "Duo Pose", AnimationOptionMeta.EditGroup).Count == 0 && sources.Elsewhere(Theirs, "Other", AnimationOptionMeta.ActorsGroup).Count == 0,
            "the batch's options in other collections, by mod and group");

        // The read itself: the file from before is read in place of the one the batch wrote, and must still be as first read.
        byte[] first = [1, 2, 3];
        var firstRead = before with { Hash = AnimationPap.Hash(first) };
        var swap = new BatchSources();
        swap.Read(Yours, firstRead);
        swap.Wrote([new AnimationFileChange(Pose, written, "Duo Pose", Path.Combine(mods, "Duo Pose"), "You/pose_1.pap", "", "hash-after", "", "")]);
        string? asked = null;
        (AnimationResource Resource, byte[] Bytes)? Read(BatchSources? batch, Guid collection, string gamePath, string resolved, byte[] onDisk) =>
            BatchSources.ReadOriginalAsync(batch, collection, gamePath, resolved, path => { asked = path; return Task.FromResult(onDisk); }).GetAwaiter().GetResult();
        check(Read(swap, Yours, Pose, written, first) is { } swapped && swapped.Resource == firstRead && swapped.Bytes == first && asked == firstRead.ResolvedPath,
            "a path resolving to a file the batch wrote reads the file it resolved to first, as first read");
        asked = null;
        check(Read(null, Yours, Pose, written, first) == null && Read(swap, Yours, Pose, before.ResolvedPath, first) == null &&
              Read(swap, Theirs, Pose, written, first) == null && Read(swap, Yours, Sit, written, first) == null && asked == null,
            "outside a batch, for another file, a collection that read nothing before or another game path, nothing is swapped or read");
        byte[] theirs = [4, 5];
        var theirsRead = firstRead with { ResolvedPath = Path.Combine(mods, "Other Pose", "pose.pap"), Hash = AnimationPap.Hash(theirs) };
        swap.Read(Theirs, theirsRead);
        check(Read(swap, Theirs, Pose, written, theirs) is { } inherited && inherited.Resource == theirsRead && asked == theirsRead.ResolvedPath,
            "an inheriting collection reads its own file from before in place of the batch's");
        check(Read(swap, Theirs, Pose.ToUpperInvariant(), written, theirs) is { } asAsked && asAsked.Resource == theirsRead with { GamePath = Pose.ToUpperInvariant() },
            "the file from before carries the game path as asked, as a read of it does");
        string? changed = null;
        try { Read(swap, Yours, Pose, written, [9]); }
        catch (IOException e) { changed = e.Message; }
        check(changed == Pose + " changed. Refresh the capture and retry.", "the file from before, changed since the batch first read it, refuses the read");
    }

    private static void LastBut(Action<bool, string> check)
    {
        var meta = Meta(("Actors", "Multi", ["Old", "You", "Partner"]), ("Instant Edit", "Multi", ["Partner"]));
        AnimationOptionTarget Option(string group, string name) => new(Mod, group, name);
        check(AnimationOptionMeta.IsLastBut(meta, Option("Actors", "You"), [Option("Actors", "Partner")]) &&
              AnimationOptionMeta.IsLastBut(meta, Option("Actors", "Partner"), []),
            "an option is last but for the batch's newer options after it");
        check(!AnimationOptionMeta.IsLastBut(meta, Option("Actors", "Old"), [Option("Actors", "Partner")]),
            "an older option ahead of the batch's isn't");
        check(!AnimationOptionMeta.IsLastBut(meta, Option("Actors", "You"), [Option("Instant Edit", "Partner")]),
            "a newer option of the same name in another group doesn't count");
    }

    private static void Steps(Action<bool, string> check)
    {
        static int? Next(params BatchStep[] steps) => SaveBatchRun.Next([.. steps]);
        check(Next(BatchStep.Saved, BatchStep.Waiting) == 1 && Next(BatchStep.Skipped, BatchStep.Waiting) == 1 && Next(BatchStep.Waiting) == 0,
            "the next row starts once the ones before it saved or were skipped");
        check(Next(BatchStep.Running, BatchStep.Waiting) == null && Next(BatchStep.Asking, BatchStep.Waiting) == null,
            "no row starts while one runs or asks");
        check(Next(BatchStep.Failed, BatchStep.Waiting) == null && Next(BatchStep.Saved, BatchStep.Failed, BatchStep.Waiting) == null,
            "a failure stops the rows after it");
        check(Next(BatchStep.Saved, BatchStep.Saved) == null && Next() == null, "nothing starts once every row is done");
        check(SaveBatchRun.Done([BatchStep.Saved, BatchStep.Skipped]) && SaveBatchRun.Done([BatchStep.Saved, BatchStep.Failed, BatchStep.Waiting]) &&
              !SaveBatchRun.Done([BatchStep.Saved, BatchStep.Running]) && !SaveBatchRun.Done([BatchStep.Saved, BatchStep.Waiting]),
            "the batch is done once nothing runs and nothing more starts");

        check(SaveBatchRun.Alone(1) && !SaveBatchRun.Alone(2) && !SaveBatchRun.Alone(3),
            "a batch of one turn (one actor, or one ticked of several) saves on its own, without a batch id");
        check(!SaveBatchRun.UndoesWhole(AnimationDestination.NewMod, [BatchStep.Saved]) && !SaveBatchRun.UndoesWhole(AnimationDestination.InPlace, [BatchStep.Saved]) &&
              !SaveBatchRun.UndoesWhole(AnimationDestination.NewOption, [BatchStep.Saved]),
            "Undo last save undoes a batch of one as its own save");
        check(SaveBatchRun.UndoesWhole(AnimationDestination.NewMod, [BatchStep.Saved, BatchStep.Failed]) &&
              SaveBatchRun.UndoesWhole(AnimationDestination.InPlace, [BatchStep.Saved, BatchStep.Saved]) &&
              !SaveBatchRun.UndoesWhole(AnimationDestination.NewMod, [BatchStep.Failed, BatchStep.Waiting]) &&
              !SaveBatchRun.UndoesWhole(AnimationDestination.Library, [BatchStep.Saved, BatchStep.Saved]),
            "a batch of several undoes whole once one saved, but not into a library");
        check(SaveBatchRun.For(AnimationDestination.NewMod, 0, "You", "Duo Pose", null, Mod, Mod) is { Alone: false },
            "a target is part of its batch unless the batch marks it alone");
    }

    private static void Targets(Action<bool, string> check)
    {
        var first = SaveBatchRun.For(AnimationDestination.NewMod, 0, " You ", "Duo Pose", null, Mod, Mod);
        var later = SaveBatchRun.For(AnimationDestination.NewMod, 1, "Partner", "Duo Pose", "Duo Pose", Mod, Mod);
        check(first == new SaveBatchRun.Target(AnimationDestination.NewMod, "Duo Pose", new("Duo Pose", AnimationOptionMeta.ActorsGroup, "You")) &&
              later == new SaveBatchRun.Target(AnimationDestination.NewOption, "Duo Pose", new("Duo Pose", AnimationOptionMeta.ActorsGroup, "Partner")),
            "New mod: the first row makes the mod with its option, later rows add theirs to its Actors group");
        check(SaveBatchRun.For(AnimationDestination.NewMod, 2, "Duo", "Duo Pose", "duo pose_2", Mod, Mod).Option!.ModDirectory == "duo pose_2",
            "later rows go into the folder the first row's save made");
        var partner = new SaveBatchRun.Target(AnimationDestination.NewOption, "Couple Poses", new("couple_poses", AnimationOptionMeta.EditGroup, "Partner"));
        check(SaveBatchRun.For(AnimationDestination.NewOption, 0, "Partner", "Duo Pose", null, "couple_poses", Mod) == partner &&
              SaveBatchRun.For(AnimationDestination.NewOption, 1, "Partner", "Duo Pose", null, "couple_poses", Mod) == partner,
            "New option: every row goes into the pressed clip's mod, its Instant Edit group");
        check(SaveBatchRun.For(AnimationDestination.NewOption, 0, "150%", "Duo Pose", null, "couple_poses", Mod, group: "Actors").Option ==
              new AnimationOptionTarget("couple_poses", "Actors", "150%"),
            "New option: a row with its clip's own group goes into that group");
        check(SaveBatchRun.For(AnimationDestination.NewMod, 0, "You", "Duo Pose", null, Mod, Mod, alone: true).Option is { Single: true, Group: AnimationOptionMeta.ActorsGroup } &&
              SaveBatchRun.For(AnimationDestination.NewMod, 1, "Partner", "Duo Pose", "Duo Pose", Mod, Mod, alone: true).Option is { Single: false } &&
              SaveFooter.OptionFor(AnimationDestination.NewMod, "Duo Pose", "You") is { Single: true },
            "New mod: one actor's save makes a single-select group, several actors' a multi-select one");
        check((SaveBatchRun.For(AnimationDestination.NewMod, 1, "Partner", "Duo Pose", null, Mod, Mod) with { AllRaces = true }) is { AllRaces: true, Place: AnimationDestination.NewOption },
            "All races as Save found it goes with every row's target");
        check(SaveBatchRun.For(AnimationDestination.InPlace, 1, "Partner", "Duo Pose", null, Mod, Mod) == new SaveBatchRun.Target(AnimationDestination.InPlace, "Duo Pose", null) &&
              SaveBatchRun.For(AnimationDestination.Library, 0, "You", "Duo Pose", null, Mod, Mod).Option == null,
            "In place and Library have no option");
    }

    private static void UndoTurns(Action<bool, string> check)
    {
        var batch = new Guid("c3e81f5a-29d4-4b7c-8a60-f1d72b9e0c48");
        var now = DateTime.UtcNow;
        AnimationEditJournal Journal(string state, int minutes, Guid? of) => new()
        {
            Id = Guid.NewGuid(), State = state, CreatedUtc = now.AddMinutes(minutes),
            Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.NewOption, "", false, AnimationOperation.EditTimeline) { Batch = of },
        };
        var you = Journal("Completed", 0, batch);
        var partner = Journal("Completed", 2, batch);
        var duo = Journal("Completed", 1, batch);
        var undone = Journal("Undone", 3, batch);
        var rolledBack = Journal("FilesUndone", 4, batch);
        var other = Journal("Completed", 5, null);
        var turns = AnimationEditService.BatchJournals([you, other, partner, undone, duo, rolledBack], batch);
        check(turns.SequenceEqual([partner, duo, you]), "a batch undoes its saves newest first, leaving out those already undone and other saves");

        var order = new List<AnimationEditJournal>();
        IReadOnlyList<AnimationEditJournal>? checkedAll = null;
        AnimationEditService.UndoInTurnAsync(turns, all =>
            {
                checkedAll = all;
                check(order.Count == 0, "every save is checked before any is undone");
                return Task.CompletedTask;
            },
            journal => { order.Add(journal); return Task.CompletedTask; }).GetAwaiter().GetResult();
        check(checkedAll is { Count: 3 } && order.SequenceEqual(turns), "then each is undone in turn, newest first");

        order.Clear();
        string? refused = null;
        try
        {
            AnimationEditService.UndoInTurnAsync(turns, _ => throw new IOException("The mod changed after this save."),
                journal => { order.Add(journal); return Task.CompletedTask; }).GetAwaiter().GetResult();
        }
        catch (IOException e) { refused = e.Message; }
        check(refused == "The mod changed after this save." && order.Count == 0, "a save that fails its check stops the batch's undo before anything is undone");
    }

    private static BatchActor Actor(WorkspaceKey key, string name, Guid collection, string? sourceMod = Mod, bool face = false,
        bool edited = true, bool loading = false, string? saveProblem = null, string[]? paths = null) =>
        new(key, name, "pose04_loop.pap", sourceMod, sourceMod, collection, edited, loading, saveProblem,
            (paths ?? [Pose]).ToHashSet(), face);

    private static BatchActor You(Guid? collection = null, bool edited = true, string? sourceMod = Mod, string[]? paths = null) =>
        Actor(WorkspaceKey.Self, "You", collection ?? Yours, sourceMod, edited: edited, paths: paths);

    private static BatchActor Partner(Guid? collection = null, bool edited = true, string? sourceMod = Mod, string[]? paths = null) =>
        Actor(PartnerKey, "Partner", collection ?? Theirs, sourceMod, edited: edited, paths: paths);

    private static ImmutableArray<BatchRow> RowsOf(AnimationDestination d, params BatchActor[] actors) =>
        Rows(actors, d, actors[0], (_, _, _) => null);

    private static void Popup(Action<bool, string> check)
    {
        check(!ShowRows(1, AnimationDestination.NewMod) && !ShowRows(1, AnimationDestination.InPlace) && !ShowRows(1, AnimationDestination.Library),
            "one actor: no actor rows for New mod, In place, Library");
        check(ShowRows(1, AnimationDestination.NewOption), "one actor's New option shows its option name row");
        check(ShowRows(2, AnimationDestination.NewMod) && ShowRows(2, AnimationDestination.InPlace) && ShowRows(3, AnimationDestination.NewOption),
            "more than one clip shows the rows");
        check(Title(1, AnimationDestination.NewMod) == "Save" && Title(1, AnimationDestination.Library) == "Save", "one actor's popup is Save");
        check(Title(1, AnimationDestination.NewOption) == "Save as a new option", "one actor's New option keeps its title");
        check(Title(2, AnimationDestination.InPlace) == "Save every actor", "several actors");

        var unchanged = RowsOf(AnimationDestination.InPlace, You(edited: false));
        check(HiddenRowProblem(unchanged, false, Problem(unchanged, new Dictionary<WorkspaceKey, string>(), AnimationDestination.InPlace, "", _ => true, null, null)) ==
              "Nothing changed", "without rows Save says why the one actor's clip can't save there");
        var mine = RowsOf(AnimationDestination.NewMod, You());
        check(HiddenRowProblem(mine, false, "Enter a valid mod name.") == "Enter a valid mod name." &&
              HiddenRowProblem(unchanged, true, "Tick an actor to save.") == "Tick an actor to save.",
            "a row that can save, or rows shown, keep the popup's own reason");
    }

    private static void Order(Action<bool, string> check)
    {
        var duo = Actor(DuoKey, "Duo", Theirs);
        var rows = RowsOf(AnimationDestination.NewMod, Partner(), duo, You());
        check(rows.Length == 3 && rows[0].Actor.Key == WorkspaceKey.Self && rows[1].Actor.Key == PartnerKey && rows[2].Actor.Key == DuoKey,
            "You come first, then the partners as listed");
        var swapped = RowsOf(AnimationDestination.NewMod, duo, Partner(), You());
        check(swapped[1].Actor.Key == DuoKey && swapped[2].Actor.Key == PartnerKey, "the partners keep their own order");
        check(rows.All(row => row is { Enabled: true, Ticked: true, Reason: null, Note: null }), "a row that can save starts ticked");
    }

    private static void Reasons(Action<bool, string> check)
    {
        static BatchRow Only(AnimationDestination d, BatchActor actor) => Rows([actor], d, actor, (_, _, _) => null)[0];
        static bool Greyed(BatchRow row, string reason) => row is { Enabled: false, Ticked: false } && row.Reason == reason;

        var loading = Actor(PartnerKey, "Partner", Theirs, sourceMod: null, edited: false, loading: true, saveProblem: "The clip is read-only.");
        check(Only(AnimationDestination.NewMod, loading) is { Enabled: true, Ticked: true, Reason: "Reading the timeline." } &&
              Only(AnimationDestination.InPlace, loading) is { Enabled: true, Ticked: true, Reason: "Reading the timeline." },
            "a timeline still loading stays ticked and says so, before any other reason");
        var problem = Actor(PartnerKey, "Partner", Theirs, sourceMod: null, saveProblem: "The clip is read-only.");
        check(Greyed(Only(AnimationDestination.NewMod, problem), "The clip is read-only.") &&
              Greyed(Only(AnimationDestination.InPlace, problem), "The clip is read-only."),
            "the footer's save problem greys the row");

        check(Greyed(Only(AnimationDestination.InPlace, Partner(sourceMod: null)), "Not from a mod") &&
              Greyed(Only(AnimationDestination.InPlace, Partner(sourceMod: null, edited: false)), "Not from a mod"),
            "In place greys a clip from game files");
        check(Greyed(Only(AnimationDestination.InPlace, Partner(edited: false)), "Nothing changed"), "In place greys an unedited clip");
        check(Only(AnimationDestination.InPlace, Partner()) is { Enabled: true, Ticked: true, Reason: null },
            "In place saves an edited clip from a mod");

        check(Only(AnimationDestination.NewMod, Partner(edited: false, sourceMod: null)) is { Enabled: true, Ticked: true, Reason: null } &&
              Only(AnimationDestination.NewOption, Partner(edited: false)) is { Enabled: true, Ticked: true, Reason: null },
            "an unedited clip stays ticked for New mod and New option");

        check(Greyed(Only(AnimationDestination.Library, Partner()), "Only faces can be saved to a library."), "Library greys a body clip");
        check(Only(AnimationDestination.Library, Actor(PartnerKey, "Partner", Theirs, face: true)) is { Enabled: true, Ticked: true, Reason: null },
            "Library takes a face");
    }

    private static void Notes(Action<bool, string> check)
    {
        var asked = new List<(Guid Collection, string Mod, IReadOnlySet<string> Paths)>();
        string? Note(Guid collection, string mod, IReadOnlySet<string> paths)
        {
            asked.Add((collection, mod, paths));
            return collection == Theirs ? CollectionNote(true, "Couple Poses", "Partner's Collection") : null;
        }

        var you = You();
        var partner = Partner(sourceMod: "Duo Pose", paths: [Sit]);
        var rows = Rows([you, partner], AnimationDestination.NewOption, you, Note);
        check(rows[0].Note == null && rows[1].Note == "Turns on Couple Poses in Partner's Collection",
            "New option notes a collection that doesn't play the target mod");
        check(asked.Count == 2 && asked[1].Collection == Theirs && asked[1].Mod == Mod && asked[1].Paths.SetEquals([Sit]),
            "the note is asked for the row's collection and game paths, with the pressed actor's mod");
        check(CollectionNote(true, "Couple Poses", "Partner's Collection") == "Turns on Couple Poses in Partner's Collection" &&
              CollectionNote(false, "Couple Poses", "Partner's Collection") == "Raises priority of Couple Poses in Partner's Collection",
            "the note turns the mod on where it's off, raises it where another mod wins");

        asked.Clear();
        Rows([you, partner], AnimationDestination.NewMod, you, Note);
        Rows([you, partner], AnimationDestination.InPlace, you, Note);
        check(asked.Count == 0, "only New option has notes");
        var loading = Actor(PartnerKey, "Partner", Theirs, loading: true);
        check(Rows([you, loading], AnimationDestination.NewOption, you, Note)[1].Note == null && asked.All(a => a.Collection != Theirs),
            "a row still loading has no note yet");
        asked.Clear();
        var noted = partner with { OptionPaths = new HashSet<string> { Pose } };
        Rows([you, noted], AnimationDestination.NewOption, you, Note);
        check(asked[1].Paths.SetEquals([Pose]), "the note is asked for the paths activation reads, when the row has them");
        asked.Clear();
        var fromGame = You(sourceMod: null);
        check(Rows([fromGame, partner], AnimationDestination.NewOption, fromGame, Note).All(row => row.Note == null) && asked.Count == 0,
            "no notes without a target mod");
    }

    private static void Conflicts(Action<bool, string> check)
    {
        const string Warning = "You and Partner share a collection and files. Both will play the higher-priority option.";
        check(Conflict(RowsOf(AnimationDestination.NewMod, Partner(Yours), You())) == Warning,
            "two ticked rows in one collection with a game path in common get the warning, named in row order");
        check(Conflict(RowsOf(AnimationDestination.NewMod, You(), Partner(Yours, paths: [Sit]))) == null,
            "one collection, different game paths: no warning");
        check(Conflict(RowsOf(AnimationDestination.NewMod, You(), Partner())) == null, "different collections: no warning");
        var rows = RowsOf(AnimationDestination.NewMod, You(), Partner(Yours));
        check(Conflict([rows[0], rows[1] with { Ticked = false }]) == null, "an unticked row has no part in it");
        check(Conflict([rows[0], rows[1] with { Enabled = false, Ticked = true }]) == null, "a greyed row has no part in it, even ticked");
        var three = RowsOf(AnimationDestination.NewMod, You(), Partner(paths: [Sit]), Actor(DuoKey, "Duo", Theirs, paths: [Pose, Sit]));
        check(Conflict(three) == "Partner and Duo share a collection and files. Both will play the higher-priority option.",
            "the first pair that shares a collection and files is named");
    }

    private static void Texts(Action<bool, string> check)
    {
        check(Header(AnimationDestination.NewMod, "Duo Pose", Mod) == "Into the new mod Duo Pose" &&
              Header(AnimationDestination.NewOption, "Duo Pose", Mod) == "Into Couple Poses as new options" &&
              Header(AnimationDestination.InPlace, "Duo Pose", Mod) == "Into the mod each clip comes from" &&
              Header(AnimationDestination.Library, "Duo Pose", Mod) == "Into a library",
            "the header names where the clips go");
        check(Header(AnimationDestination.InPlace, "Duo Pose", Mod, alone: true) == "Into the mod it comes from: Couple Poses" &&
              Header(AnimationDestination.InPlace, "Duo Pose", null, alone: true) == "Into the mod it comes from" &&
              Header(AnimationDestination.InPlace, "Duo Pose", Mod, alone: false) == "Into the mod each clip comes from" &&
              Header(AnimationDestination.NewMod, "Duo Pose", Mod, alone: true) == "Into the new mod Duo Pose",
            "one actor's In place names the clip's mod; several actors keep each clip's own");
        check(Title(1, AnimationDestination.NewOption) == "Save as a new option" &&
              Title(2, AnimationDestination.NewOption) == "Save every actor" &&
              Title(1, AnimationDestination.NewMod) == "Save" && Title(3, AnimationDestination.InPlace) == "Save every actor",
            "one actor's New option is a save as a new option, one actor's other saves are Save, several actors save every actor");
    }

    private static void Problems(Action<bool, string> check)
    {
        var rows = RowsOf(AnimationDestination.NewMod, You(), Partner());
        var names = new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "You", [PartnerKey] = "Partner" };
        static bool Free(string name) => true;
        static bool Taken(string name) => false;

        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == null &&
              Problem(rows, names, AnimationDestination.NewOption, "", Taken, Mod, Meta()) == null,
            "ticked rows with names of their own can save");
        check(Problem([rows[0] with { Ticked = false }, rows[1] with { Ticked = false }], names, AnimationDestination.NewMod, "Duo Pose",
                  Free, null, null) == "Tick an actor to save.",
            "nothing ticked asks for a tick");
        var greyed = RowsOf(AnimationDestination.InPlace, You(edited: false));
        check(greyed[0] is { Enabled: false } &&
              Problem([greyed[0] with { Ticked = true }], names, AnimationDestination.InPlace, "", Free, null, null) == "Tick an actor to save.",
            "a greyed row doesn't count as ticked, even ticked");
        var reading = RowsOf(AnimationDestination.NewMod, You(), Actor(PartnerKey, "Partner", Theirs, loading: true));
        check(Problem(reading, names, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == "Reading the timeline.",
            "Save waits for a ticked row still reading its timeline");
        check(Problem([reading[0], reading[1] with { Ticked = false }], names, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == null,
            "a row unticked while it reads doesn't hold Save");
        var running = new TaskCompletionSource().Task;
        check(SaveFooter.PlanReading(true, running) && !SaveFooter.PlanReading(false, running) && !SaveFooter.PlanReading(true, null) &&
              !SaveFooter.PlanReading(true, Task.CompletedTask) && !SaveFooter.PlanReading(true, Task.FromException(new IOException("No skeleton."))) &&
              !SaveFooter.PlanReading(true, Task.FromCanceled(new CancellationToken(true))),
            "a row reads its All races plan only while the plan runs: one that failed or was cancelled has ended");
        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Taken, null, null) == "Enter a valid mod name." &&
              Problem(rows, names, AnimationDestination.NewMod, "  ", Free, null, null) == "Enter a valid mod name.",
            "New mod needs a valid, free mod name");

        var same = new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "You", [PartnerKey] = " you " };
        check(Problem(rows, same, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == "That option name is taken.",
            "two rows can't share an option name");
        check(Problem([rows[0], rows[1] with { Ticked = false }], same, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == null,
            "an unticked row's name takes nothing");
        check(Problem(rows, new Dictionary<WorkspaceKey, string> { [WorkspaceKey.Self] = "You" }, AnimationDestination.NewMod,
                  "Duo Pose", Free, null, null) == "Enter an option name.",
            "a row without a name asks for one");
        var inPlace = RowsOf(AnimationDestination.InPlace, You(), Partner());
        check(Problem(inPlace, same, AnimationDestination.InPlace, "", Taken, null, null) == null, "In place has no names to check");

        var target = Meta(("Instant Edit", "Multi", ["Partner"]));
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, target) == "That option name is taken.",
            "New option checks the names already in the mod's Instant Edit group");
        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Free, Mod, target) == null,
            "New mod doesn't check the target mod's names");
        check(Problem(rows, same, AnimationDestination.NewOption, "", Free, null, target) == "This clip isn't from a mod.",
            "New option needs the pressed clip to come from a mod, before the group and names");
        check(Problem(rows, same, AnimationDestination.NewOption, "", Free, Mod, null) == "Reading the mod.",
            "New option waits for the target mod's meta, before the group and names");
        check(Problem(rows, names, AnimationDestination.NewMod, "Duo Pose", Free, null, null) == null,
            "New mod needs no target mod");
        var full = Meta(("Instant Edit", "Multi", Poses(32)));
        check(Problem(rows, same, AnimationDestination.NewOption, "", Free, Mod, full) == "The mod's Instant Edit group is full.",
            "a full Instant Edit group blocks New option before the names");
        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, Meta(("Instant Edit", "Single", ["None"]))) == null &&
              Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, Meta(("Instant Edit", "Combining", ["None"]))) ==
              "The mod's Instant Edit group can't take options.",
            "a single-select group takes new options, a combining one blocks New option");

        check(Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, Meta(("Instant Edit", "Multi", Poses(31)))) ==
              "The mod's Instant Edit group has room for 1 more option." &&
              Problem(rows, names, AnimationDestination.NewOption, "", Free, Mod, Meta(("Instant Edit", "Multi", Poses(30)))) == null &&
              Problem([rows[0]], names, AnimationDestination.NewOption, "", Free, Mod, Meta(("Instant Edit", "Multi", Poses(31)))) == null,
            "New option counts every ticked row against the group's room");
        check(AnimationOptionMeta.GroupProblem(Meta(("Instant Edit", "Multi", Poses(31))), "Instant Edit", 2) ==
              "The mod's Instant Edit group has room for 1 more option." &&
              AnimationOptionMeta.GroupProblem(Meta(("Instant Edit", "Multi", Poses(30))), "Instant Edit", 2) == null &&
              AnimationOptionMeta.GroupProblem(Meta(("Instant Edit", "Multi", Poses(29))), "Instant Edit", 5) ==
              "The mod's Instant Edit group has room for 3 more options." &&
              AnimationOptionMeta.GroupProblem(Meta(("Instant Edit", "Multi", Poses(32))), "Instant Edit", 1) ==
              "The mod's Instant Edit group is full." &&
              AnimationOptionMeta.GroupProblem(Meta(("Instant Edit", "Multi", Poses(31))), "Instant Edit") == null,
            "the group's room: 31 + 2 has room for 1, 30 + 2 fits, 32 + 1 is full, one option by default");
    }

    private static string[] Poses(int count) => Enumerable.Range(1, count).Select(i => "Pose " + i).ToArray();

    private static JsonObject Meta(params (string Name, string Type, string[] Options)[] groups)
    {
        var list = new JsonArray();
        foreach (var (name, type, options) in groups)
            list.Add(new JsonObject
            {
                ["Name"] = name, ["Type"] = type,
                ["Options"] = new JsonArray(options.Select(option => (JsonNode)new JsonObject { ["Name"] = option }).ToArray()),
            });
        return new JsonObject { ["Name"] = Mod, ["Groups"] = list };
    }
}
