using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Expressions to on This mod: which pack a save writes for the character's face folder (the mod's own in place, its group's, or a new one),
/// the refusal while the group is Off where the actor plays, where each pack file goes, the old lips a save drops, and when a running
/// preview built with another choice is stale.
/// </summary>
internal static class ModPackTargetFixture
{
    private const string Mod = "Smiling Poses";
    private const string Race = "c0801";
    private const string Face = "f0001";
    private const string GroupPack = "ie_0000abcd";
    private const string OwnPack = "smile_set";
    private const string NewPack = "ie_1234abcd";

    private static readonly string GroupPath = AnimationEditService.FacePackPath(Race, Face, GroupPack);
    private static readonly string GroupRelative = ModFacePackMeta.Folder + GroupPath;
    private static readonly string OwnPath = AnimationEditService.FacePackPath(Race, Face, OwnPack);

    public static void Run(Action<bool, string> check)
    {
        ChoosesPack(check);
        RefusesOff(check);
        OwnNameInGroup(check);
        SharedPaths(check);
        RoutesPacks(check);
        DropsKeepPlayed(check);
        PreviewStaleOnChoice(check);
    }

    /// <summary>A mod whose Expressions and lip sync group maps <see cref="GroupPack"/> for the face folder, or one without the group.</summary>
    private static JsonObject ModMeta(bool group = true)
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A", "B"]));
        return group ? ModFacePackMeta.Place(meta, [(GroupPath, GroupRelative)]).Meta : meta;
    }

    private static Func<string, PackSource?> Given(params (string Path, PackSource? Source)[] sources) =>
        path => sources.FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase)).Source;

    private static readonly PackSource OwnFile = new(Mod, "faces/smile_set.pap");
    private static readonly PackSource GroupFile = new(Mod, GroupRelative.Replace('/', '\\'));

    private static (string Pack, bool OwnPack) Pick(AnimationDestination d, JsonObject? meta, string? timelinePack, Func<string, PackSource?> given,
        bool preview = false) =>
        AnimationEditService.ModPackFor(d, meta, Mod, Race, Face, timelinePack, given, () => NewPack, preview);

    private static string? Refusal(Action action)
    {
        try { action(); return null; }
        catch (InvalidOperationException e) { return e.Message; }
    }

    private static void ChoosesPack(Action<bool, string> check)
    {
        check(Pick(AnimationDestination.NewMod, null, OwnPack, Given((OwnPath, OwnFile))) == (NewPack, false),
            "New mod: a new pack, whatever the timeline plays");
        check(Pick(AnimationDestination.InPlace, ModMeta(), OwnPack, Given((OwnPath, OwnFile), (GroupPath, GroupFile))) == (OwnPack, true),
            "In place: the timeline's pack when the mod gives it from a file of its own the group doesn't map");
        check(Pick(AnimationDestination.InPlace, ModMeta(), GroupPack, Given((GroupPath, GroupFile))) == (GroupPack, false),
            "In place: a timeline already on the group's pack keeps it as the group's, not the mod's own");
        check(Pick(AnimationDestination.InPlace, ModMeta(), OwnPack, Given((OwnPath, new PackSource("Other Mod", "faces/smile_set.pap")), (GroupPath, GroupFile))) ==
              (GroupPack, false),
            "In place: a timeline pack another mod gives is not the mod's own: the group's pack");
        check(Pick(AnimationDestination.InPlace, ModMeta(group: false), OwnPack, Given()) == (NewPack, false),
            "In place: a timeline pack the game gives, in a mod without the group: a new pack");
        check(Pick(AnimationDestination.NewOption, ModMeta(), OwnPack, Given((OwnPath, OwnFile), (GroupPath, GroupFile))) == (GroupPack, false),
            "New option: never the mod's own pack, the group's");
        check(Pick(AnimationDestination.NewOption, ModMeta(group: false), OwnPack, Given((OwnPath, OwnFile))) == (NewPack, false),
            "New option without the group: a new pack, never the mod's own");
    }

    private static void RefusesOff(Action<bool, string> check)
    {
        check(Refusal(() => Pick(AnimationDestination.InPlace, ModMeta(), null, Given((GroupPath, new PackSource("Other Mod", "x.pap"))))) == ModFacePackMeta.RefuseOff,
            "the group's pack given by another mod where the actor plays is refused as Off");
        check(Refusal(() => Pick(AnimationDestination.NewOption, ModMeta(), null, Given())) == ModFacePackMeta.RefuseOff,
            "the group's pack given by nothing (the group Off) is refused");
        check(Refusal(() => Pick(AnimationDestination.InPlace, ModMeta(), null, Given((GroupPath, new PackSource(Mod, "faces/other.pap"))))) == ModFacePackMeta.RefuseOff,
            "the group's pack given by another file of the same mod is refused: the group's file doesn't play");
        check(Refusal(() => Pick(AnimationDestination.InPlace, ModMeta(), null, Given(), preview: true)) == null,
            "a preview is never refused for Off");
        check(Refusal(() => Pick(AnimationDestination.InPlace, ModMeta(), OwnPack, Given((OwnPath, OwnFile)))) == null,
            "the mod's own pack is written whatever the group's setting");

        var onOnly = ModMeta();
        var options = onOnly["Groups"]!.AsArray().OfType<JsonObject>().Single(g => g["Name"]!.GetValue<string>() == ModFacePackMeta.Group)["Options"]!.AsArray();
        options.Remove(options.OfType<JsonObject>().Single(o => o["Name"]!.GetValue<string>() == ModFacePackMeta.On));
        check(ModFacePackMeta.OnMissing(onOnly) && !ModFacePackMeta.OnMissing(ModMeta()) && !ModFacePackMeta.OnMissing(ModMeta(group: false)),
            "OnMissing: only a group whose On option was taken out");
        check(Refusal(() => Pick(AnimationDestination.InPlace, onOnly, null, Given())) == ModFacePackMeta.RefuseOff,
            "a group without its On option is refused: its pack would be mapped nowhere");
        check(Refusal(() => Pick(AnimationDestination.InPlace, onOnly, null, Given(), preview: true)) == null, "but not for a preview");

        var otherPath = AnimationEditService.FacePackPath(Race, "f0002", GroupPack);
        var otherFace = ModFacePackMeta.Place(AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A"])),
            [(otherPath, ModFacePackMeta.Folder + "f0002.pap")]).Meta;
        check(Refusal(() => Pick(AnimationDestination.InPlace, otherFace, null, Given())) == ModFacePackMeta.RefuseOff,
            "a group mapping the pack only for another face folder is Off when that folder's file doesn't play either: refused");
        check(Pick(AnimationDestination.InPlace, otherFace, null, Given((otherPath, new PackSource(Mod, ModFacePackMeta.Folder + "f0002.pap")))) == (GroupPack, false),
            "one that plays another face folder's file is on: this face's pack goes into it, unrefused");

        // A New option into a mod off in the actor's collection: the save turns the mod on, so its group's setting there doesn't count.
        check(Refusal(() => AnimationEditService.ModPackFor(AnimationDestination.NewOption, ModMeta(), Mod, Race, Face, null, Given(), () => NewPack,
                  modOn: false)) == null &&
              AnimationEditService.ModPackFor(AnimationDestination.NewOption, ModMeta(), Mod, Race, Face, null, Given(), () => NewPack, modOn: false) == (GroupPack, false),
            "a save into a mod off in the collection is not refused and takes the group's pack");
        check(Refusal(() => AnimationEditService.ModPackFor(AnimationDestination.NewOption, onOnly, Mod, Race, Face, null, Given(), () => NewPack, modOn: false)) ==
              ModFacePackMeta.RefuseOff,
            "but a group without its On option still is");

        // The refusal as a value (ModPackChoice, FacesOff): a save of faces from one of your libraries alone leaves them there instead.
        check(AnimationEditService.ModPackChoice(AnimationDestination.NewOption, ModMeta(), Mod, Race, Face, null, Given(), () => NewPack) == (GroupPack, false, true) &&
              AnimationEditService.ModPackChoice(AnimationDestination.InPlace, ModMeta(), Mod, Race, Face, null, Given((GroupPath, GroupFile)), () => NewPack) ==
              (GroupPack, false, false),
            "ModPackChoice says Off where ModPackFor refuses, and not where the group's file plays");
        check(AnimationEditService.ModPackChoice(AnimationDestination.InPlace, ModMeta(), Mod, Race, Face, OwnPack, Given((OwnPath, OwnFile)), () => NewPack) ==
              (OwnPack, true, false) &&
              !AnimationEditService.ModPackChoice(AnimationDestination.InPlace, onOnly, Mod, Race, Face, null, Given(), () => NewPack, preview: true).Off,
            "the mod's own pack and a preview are never Off");
        check(AnimationEditService.FacesOff(onOnly, false, _ => false) && AnimationEditService.FacesOff(ModMeta(), true, _ => false) &&
              !AnimationEditService.FacesOff(ModMeta(), true, path => path == GroupPath) && !AnimationEditService.FacesOff(ModMeta(), false, _ => false) &&
              !AnimationEditService.FacesOff(ModMeta(group: false), true, _ => false) && !AnimationEditService.FacesOff(null, true, _ => false),
            "FacesOff: no On option, or the mod on and none of the group's packs playing from it; a mod off, without the group, or new is not");
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ring Faces" };
        var faces = new OwnLibraryFaces(own, InPlaceOff: true, OptionMod: Mod, OptionOff: false);
        var optionOff = new OwnLibraryFaces(own, InPlaceOff: false, OptionMod: Mod, OptionOff: true);
        check(faces.For(AnimationDestination.InPlace, null).Count == 0 && faces.For(AnimationDestination.NewOption, Mod).Contains("ring faces") &&
              faces.For(AnimationDestination.NewMod, null).Count == 1 && optionOff.For(AnimationDestination.NewOption, Mod).Count == 0,
            "faces from your libraries count for a save only where the mod's Expressions and lip sync isn't Off");
        check(optionOff.For(AnimationDestination.NewOption, "Ring Mod").Count == 1 && optionOff.For(AnimationDestination.InPlace, null).Count == 1,
            "a new option into another mod than the one read (a later row of a New mod batch) still counts them");
    }

    /// <summary>
    /// Ruling R8: an All races save may have put the mod's own pack name in the group. A New option then takes a new pack, never one the
    /// mod's own options map; In place keeps the group's. A pack name may have folder levels.
    /// </summary>
    private static void OwnNameInGroup(Action<bool, string> check)
    {
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Pose", "Single", 0, ["A"]));
        meta["Groups"]![0]!["Options"]![0]!["Files"] = new JsonObject { [OwnPath] = "faces/smile_set.pap" };
        var otherRace = AnimationEditService.FacePackPath("c1401", Face, OwnPack);
        meta = ModFacePackMeta.Place(meta, [(otherRace, ModFacePackMeta.Folder + otherRace)]).Meta;
        var groupPlays = Given((otherRace, new PackSource(Mod, ModFacePackMeta.Folder + otherRace)));
        check(ModFacePackMeta.PackOf(meta) == OwnPack && ModFacePackMeta.OwnMapsPack(meta, OwnPack) && !ModFacePackMeta.OwnMapsPack(ModMeta(), GroupPack),
            "OwnMapsPack: the group's pack name is also mapped by the mod's own option");
        check(Pick(AnimationDestination.NewOption, meta, null, groupPlays) == (NewPack, false),
            "a New option never takes a group pack the mod's own options map too: a new pack");
        check(Pick(AnimationDestination.InPlace, meta, null, groupPlays) == (OwnPack, false),
            "In place keeps the group's pack");

        // That New option's pack joins the group after the mod's name: later saves keep to it.
        var both = ModFacePackMeta.Place(meta, [(GroupPath, GroupRelative)]).Meta;
        check(ModFacePackMeta.GroupPacks(both).SequenceEqual([OwnPack, GroupPack]), "the group holds the mod's name first, the new option's pack after");
        check(Pick(AnimationDestination.InPlace, both, GroupPack, groupPlays) == (GroupPack, false),
            "an In place resave of the new option's timeline keeps the group pack it plays, not the group's first");
        check(Pick(AnimationDestination.NewOption, both, null, groupPlays) == (GroupPack, false),
            "a later New option takes the first group pack the mod's own options don't map, drawing no new one");

        var nested = AnimationEditService.FacePackPath(Race, Face, "emot/laugh");
        check(ModFacePackMeta.IsPackPath(nested) && !ModFacePackMeta.IsPackPath(AnimationEditService.FacePackPath(Race, Face, "emot/../laugh")) &&
              ModFacePackMeta.PackOf(ModFacePackMeta.Place(ModMeta(group: false), [(nested, ModFacePackMeta.Folder + nested)]).Meta) == "emot/laugh",
            "a pack name with folder levels is a pack path, each level a safe name");
    }

    /// <summary>Options sharing a game path (several files mapped at it): their lip records can't be told apart.</summary>
    private static void SharedPaths(Action<bool, string> check)
    {
        const string clip = "chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap";
        var meta = AnimationOptionMetaFixture.ModWithGroups(("Actors", "Single", 0, ["You", "Partner"]));
        meta["Groups"]![0]!["Options"]![0]!["Files"] = new JsonObject { [clip] = "you/pose.pap" };
        check(!ModFacePackMeta.SharedGamePath(meta, clip), "one option mapping the game path shares it with none");
        meta["Groups"]![0]!["Options"]![1]!["Files"] = new JsonObject { [clip] = "partner/pose.pap" };
        check(ModFacePackMeta.SharedGamePath(meta, clip.ToUpperInvariant()), "two options mapping it from two files share it");
        meta["Groups"]![0]!["Options"]![1]!["Files"] = new JsonObject { [clip] = "you/no_sounds/pose.pap" };
        check(!ModFacePackMeta.SharedGamePath(meta, clip), "a silent twin of the same clip is no other option's file");
    }

    private static void RoutesPacks(Action<bool, string> check)
    {
        var other = AnimationEditService.FacePackPath("c1401", Face, OwnPack);
        ImmutableArray<(string GamePath, byte[] Bytes)> files = [(OwnPath, [1]), (other, [2])];
        var (outputs, group) = AnimationEditService.RoutePacks(files, true, path => path == OwnPath);
        check(outputs.Select(f => f.GamePath).SequenceEqual([OwnPath]) && group.Select(f => f.GamePath).SequenceEqual([other]),
            "the mod's own pack: files the mod gives itself are written over there, the others go into the group");
        (outputs, group) = AnimationEditService.RoutePacks(files, false, _ => true);
        check(outputs.Count == 0 && group.Count == 2, "any other pack goes wholly into the group");
    }

    private static void DropsKeepPlayed(Action<bool, string> check)
    {
        var target = new ModPackTarget(Mod, @"D:\Mods\Smiling Poses", GroupPack, false, new HashSet<string> { "cfxl_old", "cfxl_kept" });
        check(AnimationEditService.DropsFor(target, ["cfxl_kept"]).SetEquals(["cfxl_old"]), "an old lip the save still plays is never dropped");
        check(AnimationEditService.DropsFor(null, []).Count == 0 && AnimationEditService.DropsFor(target with { DropLips = new HashSet<string>() }, []).Count == 0,
            "nothing drops without a target or old lips");

        ModLipRecord[] held = [new("chara/a.pap", Lip("cfxl_old")), new("chara/a.pap", Lip("cfxl_shared")), new("chara/b.pap", Lip("cfxl_shared"))];
        var drops = ModLipRecords.Drops([.. held], ["chara/a.pap"], new HashSet<string>());
        var merged = LipLibraryMerge.Build(null,
            [new FaceCopyEntry("cfxf_smile", 0, "p0", [1]), new FaceCopyEntry("cfxl_old", 1, "p1", [1]), new FaceCopyEntry("cfxl_shared", 2, "p2", [1])], [], drops);
        check(merged?.Select(b => b.Name).SequenceEqual(["cfxf_smile", "cfxl_shared"]) == true,
            "a resave's old lip leaves the pack; one another timeline's record names stays, and so do the faces");
    }

    private static GeneratedLip Lip(string name) => new(name, "sound/voice_lines/" + name + ".scd", 0, null, "hash-" + name, 1f);

    private static void PreviewStaleOnChoice(Action<bool, string> check)
    {
        static TimelineEvent Event(TimelineLane lane, string path, string? lipsOf = null) =>
            new("n1", "C010", lane, 0, 10, true, path, TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty, LipsOf: lipsOf);
        var lips = new TimelineDocument(60, 60, null, [Event(TimelineLane.LipSync, "cfxl_x", "n0")], 2);
        var plain = new TimelineDocument(60, 60, "emot/smile", [Event(TimelineLane.Expression, "cfxf_smile")], 2);
        (bool, AnimationDestination) mod = (true, AnimationDestination.InPlace), library = (false, AnimationDestination.InPlace);
        check(PreviewContent.FacesStale(mod, library, lips) && PreviewContent.FacesStale(library, mod, lips),
            "a preview with lips built with another Expressions to choice is stale");
        check(PreviewContent.FacesStale(mod, (true, AnimationDestination.NewMod), lips) && !PreviewContent.FacesStale(library, (false, AnimationDestination.NewMod), lips),
            "into the mod, another destination makes it stale; into the library it doesn't");
        check(!PreviewContent.FacesStale(mod, library, plain) && !PreviewContent.FacesStale(mod, mod, lips),
            "a document copying no faces, or the same choice, is not stale");
    }
}
