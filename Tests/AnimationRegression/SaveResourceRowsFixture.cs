using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;
using static InstantEdit.Ui.Timeline.SaveResourceRows;

/// <summary>
/// The save popup's resource rows: Expressions to with its faces and lips, Sounds to and Effects to with their new files and where
/// they go, none for a library save or a save that copies nothing.
/// </summary>
internal static class SaveResourceRowsFixture
{
    private static readonly IReadOnlySet<string> Resident = new HashSet<string>(StringComparer.Ordinal) { "cfxf_blink", "cfxl_lip_nor1" };

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Expressions(check);
        Files(check);
        Files_Count_SaysSounds(check);
        DefaultPick_StartsOnTheLibrary(check);
        PlaysFromLibrary_FacesOfItsPack(check);
        Counts(check);
        KeepExpressions_OnlyWhenUnchanged(check);
    }

    /// <summary>The Expressions tick may be off only where faces, lips and the sounds lips follow are as last saved.</summary>
    private static void KeepExpressions_OnlyWhenUnchanged(Action<bool, string> check)
    {
        var sound = new TimelineEvent("s1", "C063", TimelineLane.Sound, 10, 40, false, "sound/x.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var other = sound with { Key = "s2", Path = "sound/y.scd" };
        var lips = MixedSetsFixture.Lip("n3", "cfxl_x_0123456789", "party_faces") with { Start = 8, LipsOf = "s1", MouthOpen = 1f };
        var face = MixedSetsFixture.Face("n1", "cfxf_grin", "party_faces");
        var saved = MixedSetsFixture.Doc("set/a", face, sound, other, lips);
        TimelineDocument With(params TimelineEvent[] events) => saved with { Events = [.. events] };

        check(KeepExpressionsProblem(AnimationDestination.InPlace, true, saved, saved) == null, "KeepExpressions: unchanged, In place keeps them");
        check(KeepExpressionsProblem(AnimationDestination.NewMod, false, saved, saved, keptInLibrary: true) == null &&
              KeepExpressionsProblem(AnimationDestination.Library, false, saved, saved, keptInLibrary: true) == null,
            "KeepExpressions: playing from the expression library, a new mod or a library save keeps them");
        check(KeepExpressionsProblem(AnimationDestination.NewMod, false, saved, saved) is { Length: > 0 } &&
              KeepExpressionsProblem(AnimationDestination.NewOption, false, saved, saved) is { Length: > 0 } &&
              KeepExpressionsProblem(AnimationDestination.Library, true, saved, saved) is { Length: > 0 },
            "KeepExpressions: kept in this mod's own pack, a copy anywhere else builds them, whatever the Expressions line says");
        check(KeepExpressionsProblem(AnimationDestination.NewMod, true, saved, saved) is { Length: > 0 } &&
              KeepExpressionsProblem(AnimationDestination.NewOption, true, saved, saved) is { Length: > 0 },
            "KeepExpressions: a new mod or option with them in it builds its own copy");
        check(KeepExpressionsProblem(AnimationDestination.InPlace, true, saved, saved, allRaces: true, racesBuilt: true) == null,
            "KeepExpressions: All races keeps them after a save built them for every race");
        check(KeepExpressionsProblem(AnimationDestination.InPlace, true, saved, saved, allRaces: true, racesBuilt: false) is { Length: > 0 },
            "KeepExpressions: All races builds them when no save built them for every race yet");
        check(KeepExpressionsProblem(AnimationDestination.InPlace, true, saved, saved, allRaces: true, racesBuilt: true, faces: 1) is { Length: > 0 },
            "KeepExpressions: All races builds them when faces are copied, as each race names them its own way");
        check(KeepExpressionsProblem(AnimationDestination.InPlace, true, saved, saved, allRaces: false, racesBuilt: false, faces: 1) == null,
            "KeepExpressions: without All races, copied faces may stay");
        check(ExpressionsUnchanged(saved, With(face, sound with { Start = 20 }, other, lips with { Start = 18 })),
            "KeepExpressions: a sound moved with its lips keeps them");
        check(ExpressionsUnchanged(saved, With(face, sound, other with { Start = 5, Duration = 9 }, lips)),
            "KeepExpressions: a sound no lips follow changed keeps them");
        check(!ExpressionsUnchanged(saved, With(face, sound, other, lips with { MouthOpen = 0.5f })), "KeepExpressions: a new Mouth open builds them");
        check(!ExpressionsUnchanged(saved, With(face, sound, other, lips with { Duration = 60 })), "KeepExpressions: longer lips build them");
        check(!ExpressionsUnchanged(saved, With(face, sound with { Path = "sound/z.scd" }, other, lips)), "KeepExpressions: lips on another sound build them");
        check(!ExpressionsUnchanged(saved, With(face, sound, other, lips, MixedSetsFixture.Face("n4", "cfxf_pout", "set/b"))),
            "KeepExpressions: a face placed since builds them");
        check(!ExpressionsUnchanged(saved, With(sound, other, lips)), "KeepExpressions: a face removed since builds them");
        check(!ExpressionsUnchanged(saved, saved with { FacePack = "set/b" }), "KeepExpressions: another face set builds them");
        check(!ExpressionsUnchanged(saved, With(face, sound, other, lips with { Path = LipSyncLinks.PendingMotion })),
            "KeepExpressions: lips not made yet build them");
        var edit = new TimelineSoundEdit([], false, Volume: 0.5f);
        check(!ExpressionsUnchanged(saved, saved with { SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty.Add(new("sound/x.scd", 0), edit) }),
            "KeepExpressions: an edit to the sound lips follow builds them");
        check(ExpressionsUnchanged(saved, saved with { SoundEdits = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty.Add(new("sound/y.scd", 0), edit) }),
            "KeepExpressions: an edit to another sound keeps them");
    }

    /// <summary>Expressions to starts on the library when every face from a set is from its pack, or the timeline loads it without such faces.</summary>
    private static void PlaysFromLibrary_FacesOfItsPack(Action<bool, string> check)
    {
        var sound = new TimelineEvent("s1", "C063", TimelineLane.Sound, 0, 0, false, "sound/x.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var ours = MixedSetsFixture.Doc("party_faces", MixedSetsFixture.Face("n1", "cfxf_grin"), MixedSetsFixture.Face("n2", "cfxf_pout", "Party_Faces"));
        check(PlaysFromLibrary(ours, Resident, "party_faces"), "PlaysFromLibrary: every face from the library's pack, in any case");
        var mixed = MixedSetsFixture.Doc("party_faces", MixedSetsFixture.Face("n1", "cfxf_grin"), MixedSetsFixture.Face("n2", "cfxf_pout", "set/b"));
        check(!PlaysFromLibrary(mixed, Resident, "party_faces"), "PlaysFromLibrary: a face from another set");
        var lipsOnly = MixedSetsFixture.Doc("party_faces", MixedSetsFixture.Face("n1", "cfxf_blink"), sound,
            MixedSetsFixture.Lip("n3", "cfxl_lip_ah") with { LipsOf = "s1" });
        check(PlaysFromLibrary(lipsOnly, Resident, "party_faces"), "PlaysFromLibrary: lips only, the timeline loads the library");
        check(!PlaysFromLibrary(lipsOnly with { FacePack = "set/a" }, Resident, "party_faces"), "PlaysFromLibrary: lips only, the timeline loads another set");
        check(!PlaysFromLibrary(ours, Resident, null), "PlaysFromLibrary: no library installed");
        check(!PlaysFromLibrary(ours, null, "party_faces"), "PlaysFromLibrary: resident faces not read yet");
    }

    /// <summary>Sounds to and Effects to start on the library when every file plays from it, else on this mod.</summary>
    private static void DefaultPick_StartsOnTheLibrary(Action<bool, string> check)
    {
        string[] choices = ["chime_dir", "bells_dir"];
        check(DefaultPick([new("a.scd", null, "Chime_Dir"), new("b.scd", "Chime Sounds", "chime_dir")], choices) == "chime_dir",
            "DefaultPick: copies and new files of one library start on it, in any case");
        check(DefaultPick([new("a.scd", null, "chime_dir"), new("b.scd", null)], choices) == null,
            "DefaultPick: an own file of this mod starts on this mod");
        check(DefaultPick([new("a.scd", null, "chime_dir"), new("b.scd", null, "bells_dir")], choices) == null,
            "DefaultPick: two libraries start on this mod");
        check(DefaultPick([new("x.avfx", null, "gone_dir")], choices) == null,
            "DefaultPick: a library the line doesn't offer starts on this mod");
        check(DefaultPick([], choices) == null, "DefaultPick: no files, no pick");
    }

    private static void Expressions(Action<bool, string> check)
    {
        check(SaveResourceRows.Expressions(AnimationDestination.Library, true, "Lib", 3, 1) == null, "no Expressions row for a library save");
        check(SaveResourceRows.Expressions(AnimationDestination.NewMod, true, "Lib", 0, 0) == null, "nothing copied, no row");
        check(SaveResourceRows.Expressions(AnimationDestination.InPlace, true, "Lib", 3, 1) is { Value: "This mod", Count: "3 faces, 1 lip sync" },
            "into the mod");
        check(SaveResourceRows.Expressions(AnimationDestination.NewOption, false, "Party Faces", 0, 2) is { Value: "Party Faces", Count: "2 lip syncs" },
            "into the library");
        check(SaveResourceRows.Expressions(AnimationDestination.NewMod, true, "Lib", 1, 0) is { Label: "Expressions to", Count: "1 face", Tooltip: not null },
            "one face, with the row's label and tooltip");
    }

    private static void Files(Action<bool, string> check)
    {
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.NewMod, [new("a.scd", null), new("b.scd", null)], null, false) is
                { Label: "Sounds to", Value: "This mod", Count: "2 sounds", Tooltip: null },
            "all to this mod");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.NewMod, [new("a.scd", "Voice Lines"), new("b.scd", null)], null, false) is
                { Value: "Several places" } row && row.Tooltip == "a.scd into Voice Lines\nb.scd into this mod",
            "mixed places listed");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.InPlace, [new("a.scd", "Voice Lines"), new("b.scd", "Voice Lines")], null, false) is
                { Value: "Voice Lines", Count: "2 sounds", Tooltip: null },
            "every file into one library names it");
        check(SaveResourceRows.Files(TimelineAddKind.Effect, AnimationDestination.InPlace, [new("x.avfx", null)], "SFX Pack", true) is
                { Label: "Effects to", Value: "SFX Pack", Count: "1 effect" },
            "a held pick shows");
        check(SaveResourceRows.Files(TimelineAddKind.Effect, AnimationDestination.NewOption, [new("x.avfx", "SFX Pack")], null, true) is { Value: "This mod" },
            "a held pick of this mod shows it");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.Library, [new("a.scd", null)], null, false) == null,
            "no file rows for a library save");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.NewMod, [], null, false) == null, "no new files, no row");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.InPlace, [], "Chime Sounds", true) is
                { Label: "Sounds to", Value: "Chime Sounds", Count: "" },
            "a held pick that leaves nothing to write keeps its line, without a count");
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.Library, [], "Chime Sounds", true) == null,
            "still no row for a library save");
    }

    /// <summary>The count says sounds or effects, not new ones: library files the save copies count too.</summary>
    private static void Files_Count_SaysSounds(Action<bool, string> check)
    {
        check(SaveResourceRows.Files(TimelineAddKind.Sound, AnimationDestination.NewMod, [new("a.scd", null), new("ring.scd", null)], null, false) is
                { Count: "2 sounds" },
            "Files_Count_SaysSounds: two sounds");
        check(SaveResourceRows.Files(TimelineAddKind.Effect, AnimationDestination.InPlace, [new("x.avfx", null)], null, false) is { Count: "1 effect" },
            "Files_Count_SaysSounds: one effect");
    }

    private static void Counts(Action<bool, string> check)
    {
        var sound = new TimelineEvent("s1", "C063", TimelineLane.Sound, 0, 0, false, "sound/x.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty);
        var two = MixedSetsFixture.Doc("set/a", MixedSetsFixture.Face("n1", "cfxf_grin"), MixedSetsFixture.Face("n2", "cfxf_pout", "set/b"));
        check(ExpressionCounts(two, Resident) == (2, 0), "faces from two sets are counted");
        var lipped = MixedSetsFixture.Doc("set/a", MixedSetsFixture.Face("n1", "cfxf_grin"), sound,
            MixedSetsFixture.Lip("n3", "cfxl_lip_ah") with { LipsOf = "s1" });
        check(ExpressionCounts(lipped, Resident) == (1, 1), "one set with lips from a sound counts its faces and the lips");
        var one = MixedSetsFixture.Doc("set/a", MixedSetsFixture.Face("n1", "cfxf_grin"), MixedSetsFixture.Face("n2", "cfxf_wink"));
        check(ExpressionCounts(one, Resident) == (0, 0), "one set without lips copies nothing");
        check(ExpressionCounts(lipped, null) == (0, 1), "lips count before the resident faces are read, faces don't");

        // Into this mod, faces from one of your libraries (their packs) are copied too; a game set or another mod's set isn't.
        IReadOnlySet<string> own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "party_faces" };
        var library = MixedSetsFixture.Doc("Party_Faces", MixedSetsFixture.Face("n1", "cfxf_grin"), MixedSetsFixture.Face("n2", "cfxf_wink"));
        check(ExpressionCounts(library, Resident, intoMod: true, ownPacks: own) == (2, 0), "one of your libraries into this mod counts its faces");
        check(ExpressionCounts(library, Resident, intoMod: false, ownPacks: own) == (0, 0), "one of your libraries into the library copies nothing");
        var game = MixedSetsFixture.Doc("emot/smile", MixedSetsFixture.Face("n1", "cfxf_grin"));
        check(ExpressionCounts(game, Resident, intoMod: true, ownPacks: own) == (0, 0), "a game set into this mod copies nothing");
        check(ExpressionCounts(one, Resident, intoMod: true, ownPacks: own) == (0, 0), "another mod's set into this mod copies nothing");
        check(ExpressionCounts(library, Resident, intoMod: true) == (0, 0), "without your libraries read, one set copies nothing");
        check(ExpressionCounts(two, Resident, intoMod: true, ownPacks: own) == (2, 0) && ExpressionCounts(two, Resident, intoMod: false, ownPacks: own) == (2, 0),
            "faces from two sets count either way");
    }
}
