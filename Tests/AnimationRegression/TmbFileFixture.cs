using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Audio;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The timeline editor's TMB core: structural parse and canonical rewrite, the entry schema, the
/// document round trip with its automatic follow-ups, entry templates and the PAP footer rewrite.
/// Expected timelines are assembled here in VFXEditor's layout, never with TmbFile's own writer.
/// </summary>
internal static partial class TmbFileFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Schema(check);
        var original = Sample();
        Structure(check, reject, original);
        Document(check, reject, original);
        Length(check, original);
        HeaderLength(check, reject);
        Templates(check, reject, original);
        Refusals(check, reject, original);
        Pap(check, reject, original);
        CopiesAndLengths(check, original);
        Cuts(check);
        EffectLoops(check);
        EffectCopies(check, reject);
        EffectLooks(check, reject);
        ItemEffects(check, reject);
        Expressions(check, reject);
        FaceLength(check);
        Props(check, reject);
        LibraryFaceOnEvent(check);
        ExpressionUses(check, reject);
        ExpressionRetimes(check);
    }

    /// <summary>
    /// A face opened on its own and saved moving: each expression whose timeline plays it from its file is retimed to play it whole
    /// (0 to 168 over 168, measured in game 2026-12-12); the game's is added, the saved mod's own written over in place, another mod's left
    /// as it is and named in the message.
    /// </summary>
    private static void ExpressionRetimes(Action<bool, string> check)
    {
        const string smilePap = "chara/human/c0801/animation/f0002/nonresident/smile.pap";
        const string residentPap = "chara/human/c0801/animation/f0002/resident/face.pap";
        var resident = new HashSet<string>(StringComparer.Ordinal) { "cfxf_base" };
        // A vanilla-shaped /smile: its face from its own pack, timed as a pose (0 to 1 over 150 frames), and a blink.
        var smile = new Tmb().Head(150, "smile", 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6)
            .Face(5, 0, 150, 0x08000001, 1, "cfxf_smile").Face(6, 40, 10, 1, 1, "cfxb_blink1").Build();
        check(ExpressionRetime.PlaysFace(smile, "cfxf_smile", smilePap, resident) &&
              ExpressionRetime.PlaysFace(smile, "cfxf_smile", smilePap.Replace('/', '\\').ToUpperInvariant(), resident),
            "retime: /smile plays smile.pap's cfxf_smile from its timeline's pack, however the path is spelled");
        check(!ExpressionRetime.PlaysFace(smile, "cfxf_angry", smilePap, resident) &&
              !ExpressionRetime.PlaysFace(smile, "cfxf_smile", "chara/human/c0801/animation/f0002/nonresident/grin.pap", resident) &&
              !ExpressionRetime.PlaysFace(smile, "cfxf_smile", residentPap, resident),
            "retime: an expression playing another motion, or this one from another file, doesn't play the saved face");
        var alsoResident = new HashSet<string>(StringComparer.Ordinal) { "cfxf_base", "cfxf_smile" };
        check(!ExpressionRetime.PlaysFace(smile, "cfxf_smile", smilePap, alsoResident) && ExpressionRetime.PlaysFace(smile, "cfxf_smile", residentPap, alsoResident),
            "retime: a face the folder always has loaded plays from face.pap, not from the pack");
        var modPack = new Tmb().Head(150, "my_smiles", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_smile").Build();
        check(!ExpressionRetime.PlaysFace(modPack, "cfxf_smile", smilePap, resident) &&
              ExpressionRetime.PlaysFace(modPack, "cfxf_smile", "chara/human/c0801/animation/f0002/nonresident/my_smiles.pap", resident),
            "retime: the file is the one the timeline's own pack names");
        var straight = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_base").Build();
        var unpacked = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_smile").Build();
        check(ExpressionRetime.PlaysFace(straight, "cfxf_base", residentPap, resident) && !ExpressionRetime.PlaysFace(straight, "cfxf_base", smilePap, resident) &&
              !ExpressionRetime.PlaysFace(unpacked, "cfxf_smile", smilePap, resident),
            "retime: an always-loaded face plays from face.pap, and a face in no pack from none");
        var two = new Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4, 5).Face(4, 0, 150, 1, 1, "cfxf_smile").Face(5, 10, 150, 1, 1, "cfxf_b").Build();
        check(!ExpressionRetime.PlaysFace(two, "cfxf_smile", smilePap, resident) && !ExpressionRetime.PlaysFace([1, 2, 3], "cfxf_smile", smilePap, resident) &&
              !ExpressionRetime.PlaysFace(smile, "cfxf_smile", "chara/action/facial/pose/smile.tmb", resident) &&
              !ExpressionRetime.PlaysFace(smile, "cfxf_smile", "chara/human/c0000/animation/f0002/nonresident/smile.pap", resident),
            "retime: a timeline playing two faces or none it can read, and a path that is no face folder's, match nothing");
        check(ExpressionRetime.FolderOf(smilePap) is { Race: 801, Face: "f0002" } && ExpressionRetime.FolderOf("chara/human/c0801/animation/a0001/bt_common/x.pap") == null,
            "retime: a face file's race and face folder come from its path");

        // The retime itself: the vanilla pose timing becomes the whole face over its length; the rest stays.
        var retimed = TmbFile.Parse(TimelineConvert.RetimeFace(smile, "cfxf_smile", 168));
        var face = retimed.Entries.Single(e => e.Text == "cfxf_smile");
        var blink = retimed.Entries.Single(e => e.Text == "cfxb_blink1");
        var gameBlink = TmbFile.Parse(smile).Entries.Single(e => e.Text == "cfxb_blink1");
        check(face.Int32(12) == 168 && face.Single(24) == 0 && face.Single(28) == 168 && (face.Int32(20) & 1) == 1 && retimed.Length == 150 &&
              retimed.FacePack == "smile" && blink.Int32(12) == gameBlink.Int32(12) && blink.Single(28) == gameBlink.Single(28),
            "retime: /smile at 168 frames plays 0 to 168 over 168 with time control, its header and blink as they were");
        var permanent = new Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, -1, 0x08000001, 1, "cfxf_smile").Build();
        var untimed = new Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000000, 1, "cfxf_smile").Build();
        check(ReferenceEquals(TimelineConvert.RetimeFace(permanent, "cfxf_smile", 168), permanent) &&
              ReferenceEquals(TimelineConvert.RetimeFace(untimed, "cfxf_smile", 168), untimed),
            "retime: a face held for good (-1) or without time control is left as it is");
        // A kept face's loop (as Use for or a kept expression saves it) reads back as one face, but its plays are chained at the face's length.
        var looping = ExpressionUse.Build(smile, "cfxf_smile", "smile", 168);
        check(ExpressionRetime.PlaysFace(looping, "cfxf_smile", smilePap, resident) && !ReferenceEquals(TimelineConvert.RetimeFace(looping, "cfxf_smile", 200), looping) &&
              ReferenceEquals(ExpressionRetime.Retime(looping, "cfxf_smile", 200), looping) &&
              TmbFile.Parse(ExpressionRetime.Retime(smile, "cfxf_smile", 168)).Entries.Single(e => e.Text == "cfxf_smile") is var single &&
              single.Int32(12) == 168 && single.Single(28) == 168,
            "retime: a kept face's loop is left to Keep, which chains its plays; one play is retimed");

        // Where each timeline goes: provenance first, then whether the retime changes it.
        static ExpressionRetime.Route Route(InstantEdit.Models.AnimationDestination destination, string? mod, string? into, bool canReplace = true, bool changes = true,
            bool mappedInMod = false, bool shared = false, bool outranked = false) =>
            ExpressionRetime.RouteOf(destination, mod, into, changes, canReplace, mappedInMod, shared, outranked);
        const InstantEdit.Models.AnimationDestination newMod = InstantEdit.Models.AnimationDestination.NewMod;
        const InstantEdit.Models.AnimationDestination inPlace = InstantEdit.Models.AnimationDestination.InPlace;
        const InstantEdit.Models.AnimationDestination newOption = InstantEdit.Models.AnimationDestination.NewOption;
        const InstantEdit.Models.AnimationDestination library = InstantEdit.Models.AnimationDestination.Library;
        check(Route(newMod, null, null) == ExpressionRetime.Route.Add && Route(inPlace, null, "Face Mod") == ExpressionRetime.Route.Add &&
              Route(newOption, null, "Face Mod") == ExpressionRetime.Route.Add,
            "retime: the game's own timeline is added beside the face, wherever it is saved");
        check(Route(inPlace, "Face Mod", "face mod") == ExpressionRetime.Route.Replace && Route(newOption, "Face Mod", "Face Mod") == ExpressionRetime.Route.Add,
            "retime: the saved mod's own timeline is written over in place, and added to a new option of that mod");
        check(Route(inPlace, null, "Face Mod", mappedInMod: true) == ExpressionRetime.Route.Keep &&
              Route(inPlace, "Face Mod", "Face Mod", canReplace: false) == ExpressionRetime.Route.Keep &&
              Route(inPlace, "Face Mod", "Face Mod", shared: true) == ExpressionRetime.Route.Keep &&
              Route(newOption, null, "Face Mod", outranked: true) == ExpressionRetime.Route.Keep && Route(newOption, "Face Mod", "Face Mod", outranked: true) == ExpressionRetime.Route.Keep,
            "retime: the mod's options in the way keep its timeline: in place one the mod maps already, an off option's too, or a file of it other options " +
            "share or that can't be written over; for New option one another option would play over");
        check(Route(newMod, null, null, mappedInMod: true, shared: true, outranked: true) == ExpressionRetime.Route.Add &&
              Route(inPlace, null, "Face Mod", outranked: true, shared: true) == ExpressionRetime.Route.Add &&
              Route(inPlace, "Other Mod", "Face Mod", mappedInMod: true) == ExpressionRetime.Route.Skip &&
              Route(inPlace, "Face Mod", "Face Mod", changes: false, shared: true) == ExpressionRetime.Route.None,
            "retime: each check counts only where its save would trip on it, and provenance and an unchanged timeline come first");
        check(Route(inPlace, "Other Mod", "Face Mod") == ExpressionRetime.Route.Skip && Route(newOption, "Other Mod", "Face Mod") == ExpressionRetime.Route.Skip &&
              Route(newMod, "Face Mod", null) == ExpressionRetime.Route.Skip && Route(inPlace, "Other Mod", "Face Mod", changes: false) == ExpressionRetime.Route.Skip,
            "retime: another mod's timeline is left as it is and named, even one the retime wouldn't change");
        check(Route(newMod, null, null, changes: false) == ExpressionRetime.Route.None && Route(inPlace, "Face Mod", "Face Mod", changes: false) == ExpressionRetime.Route.None &&
              Route(library, null, null) == ExpressionRetime.Route.None && Route(library, "Other Mod", null) == ExpressionRetime.Route.None,
            "retime: a timeline the retime leaves as it is needs nothing, and a library save writes none");
        var one = ExpressionRetime.Note(["Smile", "Smile"], []);
        var several = ExpressionRetime.Note(["Smile", "Grin", "Smile"], []);
        var both = ExpressionRetime.Note(["Smile"], ["Grin", "Grin"]);
        check(ExpressionRetime.Note([], []) == "" && one.StartsWith(" Smile", StringComparison.Ordinal) && one == ExpressionRetime.Note(["Smile"], []) &&
              several.StartsWith(' ') && several.Split("Smile").Length == 2 && several.Contains("Grin", StringComparison.Ordinal) &&
              both.StartsWith(one, StringComparison.Ordinal) && both.Split("Grin").Length == 2 && both != ExpressionRetime.Note([], ["Smile", "Grin"]) &&
              new[] { several, both, ExpressionRetime.UncheckedNote }.All(note => !note.Contains("..", StringComparison.Ordinal) && !note.Contains((char)0x2026)),
            "retime: the message names each expression left to another mod, then each the mod keeps, once each, and says nothing when there is none");

        var catalog = new AnimationCatalog([
            new AnimationCatalog.Timeline(30, "facial/pose/smile", "Smile", 0, false, [30], []),
            new AnimationCatalog.Timeline(31, "facial/pose/smile", "Grin", 0, false, [31], []),
            new AnimationCatalog.Timeline(32, "emote/joy", "Joy", 0, false, [32], []),
            new AnimationCatalog.Timeline(33, "facial/pose/angry", "Angry", 1, false, [33], []),
            new AnimationCatalog.Timeline(34, "facial/pose/angry", "Angry", 0, false, [34], []),
        ]);
        check(catalog.Expressions.SequenceEqual([("facial/pose/smile", "Smile"), ("facial/pose/angry", "Angry")]),
            "retime: the expressions read are the expression timelines, each key once");
    }

    /// <summary>
    /// Use for: an expression's game timeline made to play a face saved into a library from a new mod's own pack, kept and looping, the rest
    /// as the game has it; the expressions offered (those whose timeline plays one face) and the one chosen first (the one playing the face opened).
    /// </summary>
    private static void ExpressionUses(Action<bool, string> check, Action<Action, string> reject)
    {
        // An expression's game timeline: its face from its own pack, and a blink.
        var smile = new Tmb().Head(150, "smile", 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6)
            .Face(5, 0, 150, 0x08000001, 1, "cfxf_smile").Face(6, 40, 10, 1, 1, "cfxb_blink1").Build();
        var before = TmbFile.Parse(smile);
        var file = TmbFile.Parse(ExpressionUse.Build(smile, "cfxf_my_face", "ie_0a1b2c3d", 168));
        var plays = file.Entries.Where(e => e.Magic == "C010" && e.Text == "cfxf_my_face").OrderBy(e => e.Time).ToArray();
        check(plays.Length == 196 && plays.Select(e => (int)e.Time).SequenceEqual(Enumerable.Range(0, 196).Select(i => i * 168)) &&
              plays.All(e => e.Int32(12) == 168 && e.Single(24) == 0 && e.Single(28) == 168) &&
              file.FacePack == "ie_0a1b2c3d" && file.Length == before.Length && !file.Entries.Any(e => e.Text == "cfxf_smile"),
            "use for: the expression plays the face from the new pack, 196 plays of 168 frames from frame 0, its header as the game has it");
        var blink = file.Entries.Single(e => e.Text == "cfxb_blink1");
        var gameBlink = before.Entries.Single(e => e.Text == "cfxb_blink1");
        check(blink.Time == gameBlink.Time && blink.Int32(12) == gameBlink.Int32(12) && blink.Int32(20) == gameBlink.Int32(20) &&
              blink.Single(28) == gameBlink.Single(28) && file.Entries.Count(e => e.Magic == "C010") == 197,
            "use for: the expression's other entries stay as the game has them");
        var reread = TimelineConvert.Read(file, 150) with { Expression = true };
        check(reread.Events.Where(e => e.Path == "cfxf_my_face").ToArray() is [var looping] && TimelineDocument.Loops(looping),
            "use for: the expression reads back as one looping face");
        check(TmbFile.Parse(ExpressionUse.Build(smile, "cfxf_my_face", "ie_0a1b2c3d", 1)).Entries.Where(e => e.Text == "cfxf_my_face").ToArray()
                  is [var held] && held.Int32(12) == TimelineDocument.KeptDuration,
            "use for: a still face is kept, holding");
        var two = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4, 5).Face(4, 0, 150, 1, 1, "cfxf_a").Face(5, 10, 150, 1, 1, "cfxf_b").Build();
        var blinkOnly = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4).Face(4, 0, 10, 1, 1, "cfxb_blink1").Build();
        reject(() => ExpressionUse.Build(two, "cfxf_my_face", "ie_0a1b2c3d", 168), "use for: an expression playing two faces is refused");
        reject(() => ExpressionUse.Build(blinkOnly, "cfxf_my_face", "ie_0a1b2c3d", 168), "use for: an expression playing no face is refused");

        var angry = new Tmb().Head(150, "angry", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_angry").Build();
        var files = new Dictionary<string, byte[]>
        {
            [ExpressionUse.GamePath("facial/pose/smile")] = smile, [ExpressionUse.GamePath("facial/pose/angry")] = angry,
            [ExpressionUse.GamePath("facial/pose/both")] = two, [ExpressionUse.GamePath("facial/pose/blink")] = blinkOnly,
            [ExpressionUse.GamePath("facial/pose/broken")] = [1, 2, 3],
        };
        var choices = ExpressionUse.Choices([("facial/pose/angry", "Angry"), ("facial/pose/both", "Both"), ("facial/pose/blink", "Blink"),
            ("facial/pose/gone", "Gone"), ("facial/pose/broken", "Broken"), ("facial/pose/smile", "Smile")], path => files.GetValueOrDefault(path));
        check(choices.Select(c => (c.Key, c.Name, c.Motion)).SequenceEqual([("facial/pose/angry", "Angry", "cfxf_angry"), ("facial/pose/smile", "Smile", "cfxf_smile")]),
            "use for: only expressions whose game timeline plays one face are offered, in order, each with its face");
        // A file that fails to read (not only one that fails to parse) is left out and heard of; the others are still offered.
        var skipped = new List<string>();
        var unread = ExpressionUse.Choices([("facial/pose/locked", "Locked"), ("facial/pose/broken", "Broken"), ("facial/pose/smile", "Smile")],
            path => path == ExpressionUse.GamePath("facial/pose/locked") ? throw new IOException("locked") : files.GetValueOrDefault(path),
            (key, _) => skipped.Add(key));
        check(unread.Select(c => c.Key).SequenceEqual(["facial/pose/smile"]) && skipped.SequenceEqual(["facial/pose/locked", "facial/pose/broken"]),
            "use for: an expression whose file can't be read or parsed is left out and reported, the rest offered");
        check(ExpressionUse.Chosen(choices, null, "cfxf_smile")?.Key == "facial/pose/smile" &&
              ExpressionUse.Chosen(choices, null, "cfxf_my_face")?.Key == "facial/pose/angry" &&
              ExpressionUse.Chosen(choices, "facial/pose/angry", "cfxf_smile")?.Key == "facial/pose/angry" &&
              ExpressionUse.Chosen(choices, "facial/pose/gone", "cfxf_smile")?.Key == "facial/pose/smile" &&
              ExpressionUse.Chosen([], null, "cfxf_smile") == null && ExpressionUse.Chosen(default, null, "cfxf_smile") == null,
            "use for: the expression chosen, else the one whose game timeline plays the face opened, else the first");
        check(ExpressionUse.ModName("Smile", "cfxf_my_face") == "Smile my_face", "use for: the new mod is named for the expression and the face");
        ExpressionUseFolders(check);
        VanillaExpressionUses(check);
    }

    /// <summary>Use for's face folders: which it covers, how each gets the face, and the files the mod writes.</summary>
    private static void ExpressionUseFolders(Action<bool, string> check)
    {
        string[] faceFolders = ["f0001", "f0002", "f0003", "f0101", "f0102"];
        // c0101 players pick faces of f0001 and f0002 (f0003 only an NPC's); c0201's are unknown; c0801 has f0001 and f0101, but the collection lacks f0101.
        var players = new Dictionary<ushort, IReadOnlySet<ushort>?>
        {
            [101] = new HashSet<ushort> { 1, 2 }, [201] = null, [801] = new HashSet<ushort> { 1, 101 },
        };
        var folders = ExpressionUse.Folders((801, "f0002"), [101, 201, 801], race => players[race], faceFolders,
            (race, face) => !(race == 801 && face == "f0101"));
        check(folders.SequenceEqual([((ushort)801, "f0002"), ((ushort)101, "f0001"), ((ushort)101, "f0002"), ((ushort)801, "f0001")]),
            "use for: the saver's own folder first, then each race's player face folders the collection has, none for a race whose faces are unknown");
        var once = ExpressionUse.Folders((101, "f0001"), [101], race => players[race], faceFolders, (_, _) => true);
        check(once.SequenceEqual([((ushort)101, "f0001"), ((ushort)101, "f0002")]), "use for: the saver's own folder is listed once");
        check(ExpressionUse.Folders((201, "f0001"), [201], race => players[race], faceFolders, (_, _) => true).SequenceEqual([((ushort)201, "f0001")]),
            "use for: the saver's own folder always, even while its race's player faces are unknown");

        const string own = "chara/human/c0101/animation/f0001/nonresident/emot/joy.pap";
        const string game = "chara/human/c0101/animation/f0001/resident/face.pap";
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile")
                .SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: an edited face never takes the folder's copy as the collection gives it, which may hold the edit already");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile", gameBake: own)
                .SequenceEqual([new ExpressionUse.FolderAttempt(own, "cfxf_joy", true), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: an edit made on the game's own file is baked on the folder's game copy, else the folder takes the expression's own face");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile")
                .SequenceEqual([new ExpressionUse.FolderAttempt(own, "cfxf_joy", false), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: a face not edited is the folder's own copy as it is, else the expression's own face");
        check(ExpressionUse.FolderAttempts(null, "cfxf_joy", true, game, "cfxf_smile").SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: a folder without the face the edit was made from takes the expression's own face");
        check(ExpressionUse.FolderAttempts(game, "cfxf_smile", false, game, "cfxf_smile").SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", false)]) &&
              ExpressionUse.FolderAttempts(game, "cfxf_smile", true, game, "cfxf_smile", gameBake: game)
                  .SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", true), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: the expression's own face is tried once when it is the face as it is, after the bake when edited");
        check(ExpressionUse.FolderAttempts(null, "cfxf_joy", false, game, "cfxf_smile").SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for without All races: a folder takes only the expression's own face as it is");
        check(ExpressionUse.FolderAttempts(null, "cfxf_joy", true, null, null).IsEmpty && ExpressionUse.FolderAttempts(null, "cfxf_joy", true, game, null).IsEmpty,
            "use for: a folder with neither face gets no file");
        const string vanilla = "chara/human/c0101/animation/f0001/nonresident/emot/smile.pap";
        (string, string) onSmile = (vanilla, "cfxf_smile");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", onSmile).SequenceEqual([
                new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true), new ExpressionUse.FolderAttempt(own, "cfxf_joy", false),
                new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: a face not edited that differs from its base is carried onto the game's face first, then the folder's own copy, then the expression's face");
        const string joy = "chara/human/c0101/animation/f0001/nonresident/emot/joy.pap";
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", (joy, "cfxf_joy"))[0] == new ExpressionUse.FolderAttempt(joy, "cfxf_joy", false, Transfer: true),
            "use for: the face is carried onto the game's copy of its own motion there when the game has one");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", onSmile, ownFromSaved: true).SequenceEqual([
                new ExpressionUse.FolderAttempt(own, "cfxf_joy", false), new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true),
                new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: a folder whose own copy comes from the same mod or library as the saved face takes that copy first, then the carried face, then the expression's face");
        check(ExpressionUse.FolderAttempts(null, "cfxf_joy", false, game, "cfxf_smile", onSmile, ownFromSaved: true).SequenceEqual([
                new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]) &&
              ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile", onSmile, ownFromSaved: true).SequenceEqual([
                  new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: without an own copy the carried face goes first; an edit made on another file is only carried, whoever gives its copy");
        check(ExpressionUse.FolderAttempts(game, "cfxf_smile", false, game, "cfxf_smile", (game, "cfxf_smile")).SequenceEqual([
                new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, Transfer: true), new ExpressionUse.FolderAttempt(game, "cfxf_smile", false)]),
            "use for: a carried face on the expression's own face keeps the copy as it is after it, once");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile", onSmile, gameBake: own).SequenceEqual([
                new ExpressionUse.FolderAttempt(own, "cfxf_joy", true), new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true),
                new ExpressionUse.FolderAttempt(game, "cfxf_smile", false, true)]),
            "use for: an edit made on the game's own file is baked on the game's copy first, then carried, then the expression's face");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", null)
                .SequenceEqual(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile")),
            "use for: a face the same as its base (nothing to carry) keeps today's attempts");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile", fallback: false).IsEmpty &&
              ExpressionUse.FolderAttempts(own, "cfxf_joy", true, game, "cfxf_smile", onSmile, fallback: false, gameBake: own).SequenceEqual([
                  new ExpressionUse.FolderAttempt(own, "cfxf_joy", true), new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true)]) &&
              ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", onSmile, ownFromSaved: true, fallback: false).SequenceEqual([
                  new ExpressionUse.FolderAttempt(own, "cfxf_joy", false), new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true)]),
            "all races: a library entry never falls back to the expression's own face");
        check(ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", onSmile, fallback: false)
                  .SequenceEqual([new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true)]) &&
              ExpressionUse.FolderAttempts(own, "cfxf_joy", false, game, "cfxf_smile", fallback: false).IsEmpty,
            "all races: a face not edited takes no copy of it from another mod or the game, carried or not");
        check(ExpressionUse.FolderAttempts(null, "cfxf_joy", true, game, "cfxf_smile", fallback: false).IsEmpty &&
              ExpressionUse.FolderAttempts(null, "cfxf_joy", false, null, null, fallback: false).IsEmpty,
            "all races: a folder without the face the edit was made from gets no library entry");
        check(ExpressionUse.FolderAttempts(game, "cfxf_smile", false, game, "cfxf_smile", ownFromSaved: true, fallback: false)
                  .SequenceEqual([new ExpressionUse.FolderAttempt(game, "cfxf_smile", false)]),
            "all races: the folder's own copy from where the saved face comes is kept, also when it is the expression's face");

        check(ExpressionUse.SourcePack(own) == "emot/joy" && ExpressionUse.SourcePack(game) == null && ExpressionUse.SourcePack("chara/human/c0101/animation/f0001/nonresident/ie_0a1b2c3d.pap") == "ie_0a1b2c3d",
            "use for: the pack of the face the edit was made from, none for a resident face");

        // All races into a mod: each other face folder's file goes at the saved face's path there.
        check(ExpressionUse.FolderPath(own, 801, "f0101") == "chara/human/c0801/animation/f0101/nonresident/emot/joy.pap" &&
              ExpressionUse.FolderPath(game, 1401, "f0002") == "chara/human/c1401/animation/f0002/resident/face.pap" &&
              ExpressionUse.FolderPath("chara/human/c0101/animation/a0001/bt_common/emote/joy.pap", 801, "f0101") == null &&
              ExpressionUse.FolderPath("chara/action/facial/pose/smile.tmb", 801, "f0101") == null,
            "all races: the saved face's path in another race's face folder, resident or not; none outside a face folder");
        var there = ExpressionUse.FolderPath(own, 801, "f0101")!;
        check(ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there, "cfxf_joy", true), there, "cfxf_joy") &&
              ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there, "cfxf_joy", false, Transfer: true), there, "cfxf_joy") &&
              ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there.ToUpperInvariant(), "cfxf_joy", false), there, "cfxf_joy"),
            "all races: a face baked, carried or copied at the saved face's path is that folder's whole file");
        check(!ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(vanilla, "cfxf_smile", false, Transfer: true), there, "cfxf_joy") &&
              !ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there, "cfxf_smile", false), there, "cfxf_joy") &&
              !ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there, "cfxf_joy", false, true), there, "cfxf_joy") &&
              !ExpressionUse.WholeFile(new ExpressionUse.FolderAttempt(there, "cfxf_joy", false), null, "cfxf_joy"),
            "all races: a face carried onto another motion or file, or the expression's face, goes alone in a file of its own");
        check(ExpressionUse.FolderFileBase(true, false, false, true) == ExpressionUse.FolderBase.IntoCollection &&
              ExpressionUse.FolderFileBase(true, false, true, true) == ExpressionUse.FolderBase.AsMade &&
              ExpressionUse.FolderFileBase(true, true, false, true) == ExpressionUse.FolderBase.AsMade,
            "all races: a whole file made on the game's goes into the file another mod or an earlier copy gives there; made from that file, or the game's given, it is that file");
        check(ExpressionUse.FolderFileBase(true, false, null, true) == ExpressionUse.FolderBase.Skip &&
              ExpressionUse.FolderFileBase(true, true, null, false) == ExpressionUse.FolderBase.Skip,
            "all races: a whole file with no file there to go into is left out");
        check(ExpressionUse.FolderFileBase(false, false, null, false) == ExpressionUse.FolderBase.Alone &&
              ExpressionUse.FolderFileBase(false, false, null, true) == ExpressionUse.FolderBase.Skip &&
              ExpressionUse.FolderFileBase(false, false, false, false) == ExpressionUse.FolderBase.Skip &&
              ExpressionUse.FolderFileBase(false, false, true, true) == ExpressionUse.FolderBase.Skip,
            "all races: the face alone goes only where neither the collection nor the game has a file");
        check(ExpressionUse.FolderRoute(AnimationDestination.NewMod, true, true) == ExpressionUse.FolderRouting.Added &&
              ExpressionUse.FolderRoute(AnimationDestination.NewOption, true, true) == ExpressionUse.FolderRouting.Added,
            "all races: a new mod or option adds every folder's file");
        check(ExpressionUse.FolderRoute(AnimationDestination.InPlace, true, true) == ExpressionUse.FolderRouting.Output &&
              ExpressionUse.FolderRoute(AnimationDestination.InPlace, true, false) == ExpressionUse.FolderRouting.Skip &&
              ExpressionUse.FolderRoute(AnimationDestination.InPlace, false, false) == ExpressionUse.FolderRouting.Added,
            "all races: in place, a path the option gives is written over, one it maps but something else plays is left out, the rest added");
        check(ExpressionUse.RacesMessage("Face saved.", "Every race", 3, null) == "Every race" &&
              ExpressionUse.RacesMessage("Face saved.", "Every race", 0, null) == "Face saved." &&
              ExpressionUse.RacesMessage("Face saved.", "Every race", 2, ExpressionUse.FacelessText) == "Every race " + ExpressionUse.FacelessText &&
              ExpressionUse.RacesMessage("Face saved.", "Every race", 0, ExpressionUse.FacelessText) == "Face saved. " + ExpressionUse.FacelessText,
            "all races: the save says every race only when another face folder got the face, and whether some races play none");
        var files = ExpressionUse.Files("facial/pose/smile", "ie_0a1b2c3d", folders);
        check(files.SequenceEqual([
                "chara/action/facial/pose/smile.tmb",
                "chara/human/c0801/animation/f0002/nonresident/ie_0a1b2c3d.pap",
                "chara/human/c0101/animation/f0001/nonresident/ie_0a1b2c3d.pap",
                "chara/human/c0101/animation/f0002/nonresident/ie_0a1b2c3d.pap",
                "chara/human/c0801/animation/f0001/nonresident/ie_0a1b2c3d.pap",
            ]), "use for: the mod writes the expression's timeline and one pack per face folder, the saver's first");

        // c0201's player faces are unknown (above); the others known. Every race has face folders in the game besides the saver's.
        var known = new Dictionary<ushort, IReadOnlySet<ushort>?> { [101] = new HashSet<ushort> { 1, 2 }, [801] = new HashSet<ushort> { 1, 101 } };
        check(ExpressionUse.FacelessProblem(0, [101, 801], race => known[race], _ => true) == null,
            "use for: every face folder made says nothing");
        check(ExpressionUse.FacelessProblem(1, [101, 801], race => known[race], _ => true) == ExpressionUse.FacelessText,
            "use for: a face folder that got no face says some races play none");
        check(ExpressionUse.FacelessProblem(0, [101, 201, 801], race => players[race], _ => true) == ExpressionUse.FacelessText,
            "use for: a race left out because its player faces are unknown says some races play none");
        check(ExpressionUse.FacelessProblem(0, [101, 201, 801], _ => null, _ => true) == ExpressionUse.FacelessText,
            "use for: the sheets unreadable, only the saver's folder made while the game has others, says some races play none");
        check(ExpressionUse.FacelessProblem(0, [101, 201, 801], _ => null, _ => false) == null,
            "use for: no face folder in the game besides the saver's says nothing");
    }

    /// <summary>Use for over the installed game's expressions: how many play one face (offered) and which are left out.</summary>
    private static void VanillaExpressionUses(Action<bool, string> check)
    {
        if (!Directory.Exists(GameFolder))
        {
            Console.WriteLine("[SKIP] use for: the game isn't installed where XIVLauncher says, so its expressions aren't read");
            return;
        }
        using var game = new Lumina.GameData(GameFolder, new Lumina.LuminaOptions { PanicOnSheetChecksumMismatch = false });
        var timelines = game.GetExcelSheet<Lumina.Excel.Sheets.ActionTimeline>()!
            .Where(row => row.RowId is > 0 and <= ushort.MaxValue)
            .Select(row => new AnimationLibrary.TimelineRow((ushort)row.RowId, row.Key.ExtractText(), row.LoadType, row.Pause)).ToArray();
        var emotes = game.GetExcelSheet<Lumina.Excel.Sheets.Emote>()!.Select(row => new AnimationLibrary.EmoteRow(row.RowId, row.Name.ExtractText(),
            row.TextCommand.IsValid ? row.TextCommand.Value.Command.ExtractText() : string.Empty, string.Empty,
            [.. row.ActionTimeline.Select(t => t.RowId is > 0 and <= ushort.MaxValue ? (ushort)t.RowId : (ushort)0)])).ToArray();
        var expressions = ExpressionFaces.Standalone(AnimationLibrary.Build(timelines, emotes));
        var choices = ExpressionUse.Choices(expressions, path => game.GetFile(path)?.Data);
        var left = expressions.Where(e => choices.All(c => c.Key != e.Key)).Select(e => $"{e.Name} ({e.Key})").ToArray();
        Console.WriteLine($"[INFO] use for: {choices.Length} of {expressions.Length} game expressions play one face; left out: {(left.Length == 0 ? "none" : string.Join(", ", left))}");
        check(choices.Length > 0 && choices.All(c => c.Motion.StartsWith("cfxf_", StringComparison.Ordinal)),
            "use for: the game's expressions are offered, each with the face it plays");
        // How many face folders the game has for Use for to fill (before the player-face filter, which needs the sheets the plugin reads), and how
        // many of them hold each offered expression's face resident, which a folder falls back on.
        var folders = InstantEdit.Studio.Models.RaceInfo.PlayableCodes.SelectMany(race => Enumerable.Range(1, 10).SelectMany(n => new[] { n, 100 + n, 200 + n })
                .Select(n => (Race: race, Face: $"f{n:D4}")))
            .Select(folder => (folder.Race, folder.Face, Bytes: game.GetFile(ExpressionUse.ResidentPath(folder.Race, folder.Face))?.Data)).Where(folder => folder.Bytes != null)
            .Select(folder => (folder.Race, folder.Face, Names: (IReadOnlySet<string>)new AnimationPap(folder.Bytes!).Entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal)))
            .ToArray();
        var holding = choices.Select(c => folders.Count(folder => folder.Names.Contains(c.Motion))).ToArray();
        Console.WriteLine($"[INFO] use for: the game has {folders.Length} face folders over {InstantEdit.Studio.Models.RaceInfo.PlayableCodes.Count} races; an offered face is resident in " +
                          $"{(holding.Length == 0 ? 0 : holding.Min())} to {(holding.Length == 0 ? 0 : holding.Max())} of them");
        check(folders.Length > InstantEdit.Studio.Models.RaceInfo.PlayableCodes.Count, "use for: the game's races have face folders to fill");
        // The fallback on game data: each folder's own face for the expression, where the expression's timeline would find it, holding it once.
        var lacking = new List<string>();
        foreach (var choice in choices)
        {
            var played = ExpressionUse.PlayedFace(game.GetFile(ExpressionUse.GamePath(choice.Key))!.Data);
            var without = folders.Count(folder =>
            {
                if (played is not { } face || TimelineFace.FacePath(new TimelineCatalogKey(folder.Race, folder.Face), face.Motion, face.Pack, folder.Names) is not { } path ||
                    game.GetFile(path)?.Data is not { } bytes)
                    return true;
                return new AnimationPap(bytes).Entries.Count(e => e.Name == face.Motion && e.Type is 17 or 18 or 19) != 1;
            });
            if (without > 0)
                lacking.Add($"{choice.Name} {without}");
        }
        Console.WriteLine($"[INFO] use for: folders without the expression's own face to fall back on: {(lacking.Count == 0 ? "none" : string.Join(", ", lacking))}");
        check(choices.All(c => ExpressionUse.PlayedFace(game.GetFile(ExpressionUse.GamePath(c.Key))!.Data)?.Motion == c.Motion),
            "use for: the face an expression falls back on is the one its game timeline plays");
    }

    /// <summary>
    /// Use on this event: after Edit face saved a face into a library, the body clip's face event it came from is found again (by key,
    /// else by motion and start) and plays the library's face at its own length, without time control, as one document change.
    /// </summary>
    private static void LibraryFaceOnEvent(Action<bool, string> check)
    {
        // A 168-frame loop with the smile at frame 0 and a blink, from the smile set.
        var body = new Tmb().Head(168, "smile", 2).Actor(2, 3, 4, 5).Track(3, 6).Track(4, 7).Track(5, 8)
            .Motion(6, 168).Face(7, 0, 30, 0x08000001, 1, "cfxf_smile").Face(8, 40, 10, 1, 1, "cfxf_blink").Build();
        var doc = TimelineConvert.Read(TmbFile.Parse(body), 168);
        var smile = doc.Events.Single(ev => ev.Path == "cfxf_smile");
        IReadOnlySet<string> resident = new HashSet<string>(StringComparer.Ordinal) { "cfxf_blink" };
        var origin = new FaceOrigin(smile.Key, "cfxf_smile", 0, "Smile");

        check(TimelineEdits.FindFaceEvent(doc, origin)?.Key == smile.Key, "use on event: the face event is found by its key");
        var twin = TimelineEdits.Add(doc, [smile with { Key = "" }], null, out _);
        var second = twin.Events[^1];
        check(TimelineEdits.FindFaceEvent(twin, origin with { EventKey = second.Key })?.Key == second.Key,
            "use on event: of two like faces, the one with the key is found");
        check(TimelineEdits.FindFaceEvent(doc, origin with { EventKey = "t99" })?.Key == smile.Key,
            "use on event: a key that's gone finds the face with the same motion and start");
        check(TimelineEdits.FindFaceEvent(doc, origin with { EventKey = "t99", Start = 12 }) == null &&
              TimelineEdits.FindFaceEvent(doc, origin with { EventKey = "t99", Motion = "cfxf_angry" }) == null,
            "use on event: another start or motion isn't the event");

        var frames = new Dictionary<string, int> { ["cfxf_licking"] = 168 };
        var choice = TimelineEdits.ChoosePack(doc, ["ring_faces"], resident, null, smile.Key);
        var used = TimelineEdits.UseLibraryFace(doc, smile, "cfxf_licking", "ring_faces", 168, choice, frames);
        var face = used.Events.Single(ev => ev.Key == smile.Key);
        check(choice is { Pack: "ring_faces", Switches: false, Mixes: false } && used.FacePack == "ring_faces" &&
              face is { Path: "cfxf_licking", Duration: 168, Loop: false, Pack: null } && face.Values[TmbEntrySchema.TimeControlField] == 0 &&
              TimelineDocument.OwnPace(face) && used.PlayedFrames(face, frames) == 168 && used.Events.Length == doc.Events.Length,
            "use on event: the event plays the library's face at its own 168 frames without time control, the timeline loading the library");

        // A kept face, and one late in the clip, take the face's own length too.
        var kept = TimelineEdits.Keep(doc, smile.Key, true);
        var keptUsed = TimelineEdits.UseLibraryFace(kept, kept.Events.Single(ev => ev.Key == smile.Key), "cfxf_licking", "ring_faces", 168,
            TimelineEdits.ChoosePack(kept, ["ring_faces"], resident, null, smile.Key), frames).Events.Single(ev => ev.Key == smile.Key);
        var late = TimelineEdits.Replace(doc, smile with { Start = 100 });
        var lateUsed = TimelineEdits.UseLibraryFace(late, late.Events.Single(ev => ev.Key == smile.Key), "cfxf_licking", "ring_faces", 168,
            TimelineEdits.ChoosePack(late, ["ring_faces"], resident, null, smile.Key), frames).Events.Single(ev => ev.Key == smile.Key);
        check(TimelineDocument.Kept(kept.Events.Single(ev => ev.Key == smile.Key)) &&
              keptUsed is { Duration: 168, Loop: false } && !TimelineDocument.Kept(keptUsed) && keptUsed.Values[TmbEntrySchema.TimeControlField] == 0 &&
              lateUsed is { Start: 100, Duration: 168, Loop: false } && lateUsed.Values[TmbEntrySchema.TimeControlField] == 0,
            "use on event: a kept face, or one starting late in the clip, plays the library's face at its own 168 frames");

        var same = TimelineEdits.UseLibraryFace(doc, smile, "cfxf_licking", "SMILE", 168, TimelineEdits.ChoosePack(doc, ["SMILE"], resident, null, smile.Key));
        check(same.FacePack == "smile" && same.Events.Single(ev => ev.Key == smile.Key).Pack == null,
            "use on event: a library the timeline already loads names no set on the event");

        // Another face from the smile set stays: the library's face keeps its own set, and a save copies them into one.
        var other = TimelineEdits.Add(doc, [smile with { Key = "", Start = 90, Path = "cfxf_grin" }], null, out _);
        var mixChoice = TimelineEdits.ChoosePack(other, ["ring_faces"], resident, null, smile.Key);
        var mixed = TimelineEdits.UseLibraryFace(other, smile, "cfxf_licking", "ring_faces", 168, mixChoice, frames);
        check(mixChoice.Mixes && mixed.FacePack == "smile" && mixed.Events.Single(ev => ev.Key == smile.Key).Pack == "ring_faces",
            "use on event: with another face from the timeline's set, the event keeps the library as its own set");
        var switchChoice = TimelineEdits.ChoosePack(other, ["ring_faces"], resident,
            new Dictionary<string, ImmutableArray<string>> { ["cfxf_grin"] = ["smile", "ring_faces"] }, smile.Key);
        var switched = TimelineEdits.UseLibraryFace(other, smile, "cfxf_licking", "ring_faces", 168, switchChoice, frames);
        check(switchChoice.Switches && switched.FacePack == "ring_faces" && switched.Events.All(ev => ev.Pack == null),
            "use on event: a library that has every face takes the timeline over");

        // Saved and read again: no time control, 168 frames, and the range a moving face's save would set left alone.
        var saved = TimelineConvert.Apply(body, used, frames);
        var back = TimelineConvert.Read(TmbFile.Parse(saved), 168);
        var backFace = back.Events.Single(ev => ev.Path == "cfxf_licking");
        var entry = TmbFile.Parse(saved).Find(7)!;
        check(back.FacePack == "ring_faces" && backFace.Duration == 168 && backFace.Values[TmbEntrySchema.TimeControlField] == 0 &&
              (entry.Int32(20) & 1) == 0 && entry.Single(28) == 1,
            "use on event: saved, the face reads back at 168 frames without time control, its range as it was");
    }

    /// <summary>
    /// An expression's own timeline (chara/action/facial/pose/smile.tmb: length 150, one face with
    /// time control 0 to 1 over 150 frames and the 0x08000000 bit vanilla sets) and Keep, which
    /// writes what mods that keep a face on do: the face's length -1, nothing else.
    /// </summary>
    private static void Expressions(Action<bool, string> check, Action<Action, string> reject)
    {
        check(TimelineDocument.ExpressionFrames(150) == 150 && TimelineDocument.ExpressionFrames(-1) == 150 &&
              TimelineDocument.ExpressionFrames(0) == 150 && TimelineDocument.ExpressionFrames(600) == 600,
            "an expression's timeline is edited at its header's length, or the game's 150 frames for an endless header");

        var smile = new Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_smile").Build();
        var doc = TimelineConvert.Read(TmbFile.Parse(smile), TimelineDocument.ExpressionFrames(150));
        var face = doc.Events.Single();
        check(doc is { Length: 150, HeaderLength: 150 } && TimelineDocument.CanKeep(face) && !TimelineDocument.Kept(face) &&
              TimelineEdits.CanResize(face),
            "a vanilla expression's face can be kept and is not kept yet");

        var kept = TimelineEdits.Keep(doc, face.Key, true);
        var keptFace = kept.Events.Single();
        check(keptFace.Duration == TimelineDocument.KeptDuration && TimelineDocument.Kept(keptFace) && !TimelineEdits.CanResize(keptFace) &&
              kept.PlayedFrames(keptFace) == 150 && TimelineLayout.Build(kept).EndOf(0) == 150 &&
              ReferenceEquals(TimelineEdits.Keep(kept, face.Key, true), kept),
            "a kept face has the endless length, is drawn to the end and can't be resized");
        var saved = TimelineConvert.Apply(smile, kept);
        var changed = Enumerable.Range(0, smile.Length).Where(i => saved[i] != smile[i]).ToArray();
        var savedFace = TmbFile.Parse(saved).Entries.Single();
        check(saved.Length == smile.Length && changed.Length == 4 && savedFace.Int32(12) == -1 && savedFace.Int32(20) == 0x08000001 &&
              savedFace.Single(24) == 0 && savedFace.Single(28) == 1 && TmbFile.Parse(saved).Length == 150,
            "keeping a face changes only its length to -1, as mods that keep a face on do");
        var reread = TimelineConvert.Read(TmbFile.Parse(saved), 150);
        check(TimelineDocument.Kept(reread.Events.Single()) &&
              TimelineEdits.Keep(reread, reread.Events.Single().Key, false) is var unkept &&
              unkept.Events.Single().Duration == 150 && TimelineConvert.Apply(saved, unkept).SequenceEqual(smile),
            "a kept face reads back kept, and letting it go holds it to the end again: the vanilla file");

        // Such a mod's own file: the header -1 too.
        var permanent = new Tmb().Head(-1, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, -1, 0x08000001, 1, "cfxf_smile").Build();
        var permanentDoc = TimelineConvert.Read(TmbFile.Parse(permanent), TimelineDocument.ExpressionFrames(-1));
        check(permanentDoc is { Length: 150, HeaderLength: -1, LengthChanged: false } && TimelineDocument.Kept(permanentDoc.Events.Single()) &&
              ReferenceEquals(TimelineConvert.Apply(permanent, permanentDoc), permanent),
            "an endless header reads at 150 frames and an unchanged save gives the file back");
        var moved = TmbFile.Parse(TimelineConvert.Apply(permanent, permanentDoc with
        {
            Events = [permanentDoc.Events.Single() with { Start = 10 }],
        }));
        check(moved.Length == -1 && moved.Entries.Single() is { Time: 10 } movedFace && movedFace.Int32(12) == -1,
            "the endless header stays as it was through an edit");

        // VFXEditor's empty range plays nothing at all; a kept pose gets the vanilla 0 to 1.
        var empty = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 1, 0, "cfxf_bow").Build();
        var emptyDoc = TimelineConvert.Read(TmbFile.Parse(empty), 150);
        var emptySaved = TmbFile.Parse(TimelineConvert.Apply(empty, TimelineEdits.Keep(emptyDoc, emptyDoc.Events[0].Key, true))).Entries.Single();
        check(emptySaved.Int32(12) == -1 && emptySaved.Single(24) == 0 && emptySaved.Single(28) == 1,
            "a kept face with an empty range gets the pose range 0 to 1");

        // A face without time control holds anyway; kept, it gets time control and the endless length.
        var held = new Tmb().Head(100, null, 2).Actor(2, 3).Track(3, 4).Face(4, 5, 10, 0, 0, "cfxf_smile").Build();
        var heldDoc = TimelineConvert.Read(TmbFile.Parse(held), 100);
        var heldKept = TimelineEdits.Keep(heldDoc, heldDoc.Events[0].Key, true);
        var heldSaved = TmbFile.Parse(TimelineConvert.Apply(held, heldKept)).Entries.Single();
        check(heldKept.Events[0].Values[TmbEntrySchema.TimeControlField] == 1 && (heldSaved.Int32(20) & 1) == 1 &&
              heldSaved.Int32(12) == -1 && heldSaved.Single(28) == 1,
            "a held face kept gets time control, the endless length and the pose range");

        // A moving face (a mod's 600-frame loop) let go plays once, at its own length.
        var frames = new Dictionary<string, int> { ["cfxf_comeon"] = 600, ["cfxf_smile"] = 1 };
        var moving = new Tmb().Head(150, "comeon", 2).Actor(2, 3).Track(3, 4).Face(4, 0, -1, 0x08000001, 600, "cfxf_comeon").Build();
        var movingDoc = TimelineConvert.Read(TmbFile.Parse(moving), 150);
        check(TimelineDocument.Moves(movingDoc.Events[0], frames) == 600 && TimelineDocument.Moves(face, frames) == null &&
              TimelineDocument.Moves(movingDoc.Events[0], null) == null &&
              TimelineEdits.Keep(movingDoc, movingDoc.Events[0].Key, false, frames).Events[0].Duration == 600,
            "a moving face let go lasts its own length; a pose holds to the end");

        // A moving face without time control plays once at its own length, longer or shorter than the
        // clip; given time control it keeps that length and its whole range, so its pace stays.
        var lengths = new Dictionary<string, int> { ["cfxf_comeon"] = 600, ["cfxf_chew"] = 20 };
        foreach (var (motion, own) in new[] { ("cfxf_comeon", 600), ("cfxf_chew", 20) })
        {
            var free = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4).Face(4, 10, 10, 0, 0, motion).Build();
            var freeDoc = TimelineConvert.Read(TmbFile.Parse(free));
            var freeFace = freeDoc.Events.Single();
            var ticked = TimelineEdits.Replace(freeDoc, freeFace with { Values = freeFace.Values.SetItem(TmbEntrySchema.TimeControlField, 1) }, lengths);
            var written = TmbFile.Parse(TimelineConvert.Apply(free, ticked, lengths)).Entries.Single();
            check(freeDoc.PlayedFrames(freeFace, lengths) == own && TimelineLayout.Build(freeDoc, null, lengths).EndOf(0) == 10 + own &&
                  freeDoc.PlayedFrames(freeFace) == 140 && ticked.Events.Single().Duration == own &&
                  written.Int32(12) == own && written.Single(24) == 0 && written.Single(28) == own,
                $"a {own}-frame moving face without time control plays its own length, and keeps its pace given time control");
        }

        // Lip sync, blinks and the clip's own motion are never kept.
        var mixed = new Tmb().Head(100, null, 2).Actor(2, 3, 4, 5).Track(3, 6).Track(4, 7).Track(5, 8)
            .Motion(6, 100).Face(7, 0, 40, 1, 40, "cfxl_lip_nor1").Face(8, 0, 8, 1, 8, "cfxb_blink1").Build();
        var mixedDoc = TimelineConvert.Read(TmbFile.Parse(mixed), 100);
        check(mixedDoc.Events.All(e => !TimelineDocument.CanKeep(e) && ReferenceEquals(TimelineEdits.Keep(mixedDoc, e.Key, true), mixedDoc)),
            "only faces can be kept");
        reject(() => TimelineConvert.Apply(mixed, mixedDoc with { Events = [.. mixedDoc.Events.Select(e => e.Key == "t8" ? e with { Duration = -1 } : e)] }),
            "an endless length is refused on anything but a kept face");

        // A kept face can be added and duplicated.
        var added = TimelineTemplates.Create(new(TimelineAddKind.Expression, 30, "cfxf_bow")).Single() with { Duration = TimelineDocument.KeptDuration };
        var withAdded = TimelineEdits.Add(doc, [added], null, out var addError);
        var addedFile = TmbFile.Parse(TimelineConvert.Apply(smile, withAdded));
        check(addError == null && addedFile.Entries.Count(e => e.Magic == "C010") == 2 &&
              addedFile.Entries.Single(e => e.Text == "cfxf_bow") is { Time: 30 } addedFace && addedFace.Int32(12) == -1 && addedFace.Single(28) == 1,
            "a kept face can be added");
        var duplicated = TimelineEdits.Duplicate(kept, [keptFace.Key], 20, out var copies);
        check(copies.Length == 1 && TmbFile.Parse(TimelineConvert.Apply(smile, duplicated)).Entries.Count(e => e.Int32(12) == -1) == 2,
            "a kept face can be duplicated");
        Loops(check, reject);
        FaceRetime(check);
        Carrier(check, reject);
    }

    /// <summary>
    /// A face opened on its own plays through a carrier: a vanilla expression's timeline whose one face entry names the
    /// face, and whose face pack is the face's library (none for an always-loaded face). Everything else stays.
    /// </summary>
    private static void Carrier(Action<bool, string> check, Action<Action, string> reject)
    {
        var vanilla = new Tmb().Head(150, "f_umm", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_f_umm").Build();
        var carried = TmbFile.Parse(FaceCarrier.Build(vanilla, "cfxf_mine", "myfaces"));
        var face = carried.Entries.Single();
        var before = TmbFile.Parse(vanilla).Entries.Single();
        check(face.Text == "cfxf_mine" && carried.FacePack == "myfaces" && face.Time == before.Time && face.Int32(12) == before.Int32(12) &&
              face.Int32(20) == before.Int32(20) && face.Single(28) == before.Single(28) && carried.Length == 150,
            "the carrier plays the face from its library, timed as the vanilla expression");
        check(TmbFile.Parse(FaceCarrier.Build(vanilla, "cfxf_angry", null)).FacePack == null, "an always-loaded face needs no face pack");
        var moving = TmbFile.Parse(FaceCarrier.Build(vanilla, "cfxf_mine", "myfaces", 168)).Entries.Single();
        check(moving.Int32(12) == 168 && moving.Single(24) == 0 && moving.Single(28) == 168 && (moving.Int32(20) & 1) == 1,
            "a moving face plays its whole length through the carrier, not its first frame stretched over it");
        var two = new Tmb().Head(150, null, 2).Actor(2, 3).Track(3, 4, 5).Face(4, 0, 150, 1, 1, "cfxf_a").Face(5, 10, 150, 1, 1, "cfxf_b").Build();
        reject(() => FaceCarrier.Build(two, "cfxf_mine", null), "a timeline with two faces is no carrier");
        check(FaceCarrier.PackOf("chara/human/c0801/animation/f0002/nonresident/myfaces.pap") == "myfaces" &&
              FaceCarrier.PackOf("chara/human/c0801/animation/f0002/resident/face.pap") == null, "a face's library is its file's");
    }

    /// <summary>
    /// A face edited to a new length on an expression's timeline: every vanilla expression times its face (0 to 1 over
    /// 150 frames, time control on), so a moving face put in its place gets its whole range over its own length; a still
    /// one keeps the vanilla timing, and a kept face is left to Keep, which loops it at the edited length.
    /// </summary>
    private static void FaceRetime(Action<bool, string> check)
    {
        var smile = new Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 150, 0x08000001, 1, "cfxf_smile").Build();
        var moving = TmbFile.Parse(TimelineConvert.RetimeFace(smile, "cfxf_smile", 300)).Entries.Single();
        check(moving.Int32(12) == 300 && moving.Single(24) == 0 && moving.Single(28) == 300 && (moving.Int32(20) & 1) == 1,
            "a moving face replacing a still one plays its whole length with time control");
        check(ReferenceEquals(TimelineConvert.RetimeFace(smile, "cfxf_smile", 1), smile), "a still face keeps the vanilla timing");
        check(ReferenceEquals(TimelineConvert.RetimeFace(smile, "cfxf_angry", 300), smile), "another face's entries are left alone");
        var doc = TimelineConvert.Read(TmbFile.Parse(smile), 150) with { Expression = true };
        var kept = TimelineConvert.Apply(smile, TimelineEdits.Keep(doc, "t4", true));
        check(ReferenceEquals(TimelineConvert.RetimeFace(kept, "cfxf_smile", 300), kept), "a kept face is left to Keep");
        var edited = new Dictionary<string, int> { ["cfxf_smile"] = 400 };
        var looping = TimelineConvert.Apply(smile, TimelineEdits.Keep(doc, "t4", true, edited), edited);
        var plays = TmbFile.Parse(looping).Entries.Where(e => e.Magic == "C010").Select(e => (int)e.Time).Order().Take(3).ToArray();
        check(plays.SequenceEqual([0, 400, 800]), "a kept face edited to move loops at its edited length");
        FaceLengths(check, smile, doc, looping);
    }

    /// <summary>
    /// A face session's save of the expression's own timeline: the header as loaded, a loop already saved and a mod's
    /// moving face looped at the face's edited length, and a kept face that starts or stops moving looping or holding.
    /// </summary>
    private static void FaceLengths(Action<bool, string> check, byte[] smile, TimelineDocument doc, byte[] looping)
    {
        static int[] Plays(byte[] tmb) => [.. TmbFile.Parse(tmb).Entries.Where(e => e.Magic == "C010").Select(e => (int)e.Time).Order().Take(3)];
        var moving = TimelineFace.WithFrames(TimelineFace.Open(doc, 0, 1, 150), 300, 150);
        var written = TmbFile.Parse(AnimationEditService.ExpressionTimeline(smile, moving, null, "cfxf_smile"));
        check(written.Length == 150 && written.Entries.Single().Int32(12) == 300, "a face made to move keeps the expression's own length");

        var reread = TimelineConvert.Read(TmbFile.Parse(looping), 150) with { Expression = true };
        var longer = TimelineFace.WithFrames(TimelineFace.Open(reread, 0, 400, 150), 500, 150);
        var rechained = AnimationEditService.ExpressionTimeline(looping, longer, null, "cfxf_smile");
        check(Plays(rechained).SequenceEqual([0, 500, 1000]) &&
              TmbFile.Parse(rechained).Entries.Where(e => e.Magic == "C010").All(e => e.Int32(12) == 500),
            "a saved loop given a longer face loops at the new length");

        var mod = new Tmb().Head(600, "smile", 2).Actor(2, 3).Track(3, 4).Face(4, 0, 600, 0x08000001, 600, "cfxf_smile").Build();
        var modDoc = TimelineConvert.Read(TmbFile.Parse(mod), 600) with { Expression = true };
        var kept = TimelineEdits.Keep(modDoc, "t4", true, new Dictionary<string, int> { ["cfxf_smile"] = 600 });
        var shorter = TimelineFace.WithFrames(TimelineFace.Open(kept, 0, 600, 600), 400, 600);
        check(Plays(AnimationEditService.ExpressionTimeline(mod, shorter, null, "cfxf_smile")).SequenceEqual([0, 400, 800]),
            "a mod's moving face kept and made shorter loops at its new length");

        var still = new TimelineEditor(TimelineFace.Open(TimelineEdits.Keep(doc, "t4", true), 0, 1, 150))
        {
            MotionFrames = new Dictionary<string, int> { ["cfxf_smile"] = 1 }, FaceMotion = "cfxf_smile",
        };
        check(still.HoldFace(new MotionReplacement([1], "p", "h", 400, AnimationEditService.StillPoseFrame(0), "", null, ReplacementKind.Still)) &&
              still.Document.Events.Single(e => e.Key == "t4").Loop, "a kept face made to move loops");
        check(still.HoldFace(new MotionReplacement([1], "p", "h", 1, AnimationEditService.StillPoseFrame(0), "", null, ReplacementKind.Still)) &&
              still.Document.Events.Single(e => e.Key == "t4") is { Loop: false } held && TimelineDocument.Kept(held),
            "a kept face made still again is held, not looped");
    }

    /// <summary>
    /// A kept moving face on an expression's timeline loops: a face mod's 600-frame face
    /// (comeon.tmb: 0 to 600 over 600, header 150) written back to back on its track to the last
    /// frame a timeline reaches, then the face returns to neutral. Seen in game 2026-10-05: copies
    /// past the header play; one entry can't loop (a range past the face's length drops it at once).
    /// </summary>
    private static void Loops(Action<bool, string> check, Action<Action, string> reject)
    {
        var frames = new Dictionary<string, int> { ["cfxf_comeon"] = 600 };
        static byte[] Taunt(int duration, float end) =>
            new Tmb().Head(150, "comeon", 2).Actor(2, 3).Track(3, 4).Face(4, 0, duration, 0x08000001, end, "cfxf_comeon").Build();
        static TimelineDocument Open(byte[] tmb) => TimelineConvert.Read(TmbFile.Parse(tmb), 150) with { Expression = true };
        static C010[] Faces(byte[] tmb) => [.. TmbFile.Parse(tmb).Entries.Where(e => e.Magic == "C010")
            .Select(e => new C010(e.Time, e.Int32(12), e.Int32(20), e.Single(24), e.Single(28))).OrderBy(f => f.Time)];

        var taunt = Taunt(600, 600);
        var doc = Open(taunt);
        var face = doc.Events.Single();
        var looped = TimelineEdits.Keep(doc, face.Key, true, frames);
        check(TimelineEdits.CanLoop(doc, face, frames) && TimelineDocument.Loops(looped.Events.Single()) &&
              !TimelineEdits.CanLoop(doc with { Expression = false }, face, frames) && !TimelineEdits.CanLoop(doc, face, null),
            "a moving face on an expression's timeline loops when kept; elsewhere, or with its length unknown, it doesn't");
        var saved = TimelineConvert.Apply(taunt, looped, frames);
        var file = TmbFile.Parse(saved);
        var faces = Faces(saved);
        check(faces.Length == 55 && faces.Select(f => (int)f.Time).SequenceEqual(Enumerable.Range(0, 55).Select(i => i * 600)) &&
              faces.All(f => f.Duration == 600) &&
              faces.All(f => f is { Flags: 0x08000001, From: 0, To: 600 }) &&
              file.Tracks.Length == 1 && file.Tracks[0].Entries.Length == 55 && file.Length == 150,
            "a looping face is written as 55 plays back to back on its own track, none kept, the header left alone");
        var reread = Open(saved);
        check(reread.Events.Length == 1 && TimelineDocument.Loops(reread.Events[0]) && reread.Events[0].Duration == -1 &&
              ReferenceEquals(TimelineConvert.Apply(saved, reread, frames), saved) &&
              TimelineLayout.Build(reread, null, frames).EndOf(0) == 150,
            "a saved loop reads back as one looping face, drawn to the end, and saves back unchanged");

        var moved = Faces(TimelineConvert.Apply(saved, reread with { Events = [reread.Events[0] with { Start = 30 }] }, frames));
        check(moved.Length == 55 && moved[0].Time == 30 && moved[^1].Time == 30 + 54 * 600 && moved[^1].Duration == 600,
            "a moved loop is written again from its new start");
        var unkept = Faces(TimelineConvert.Apply(saved, TimelineEdits.Keep(reread, reread.Events[0].Key, false, frames), frames));
        check(unkept is [{ Time: 0, Duration: 600, From: 0, To: 600 }],
            "a loop let go plays the face once");
        check(Faces(TimelineConvert.Apply(saved, reread with { Events = [] }, frames)).Length == 0,
            "deleting a loop removes all of its copies");
        var untimed = reread.Events[0] with { Values = reread.Events[0].Values.SetItem(TmbEntrySchema.TimeControlField, 0) };
        check(Faces(TimelineConvert.Apply(saved, reread with { Events = [untimed] }, frames)) is [{ Time: 0, Flags: 0x08000000 }],
            "a loop without time control is one face at its own speed");

        // The mod's other speeds: one holds still until ticked again, another loops at half speed.
        var still = Open(Taunt(-1, 600));
        var stillFace = still.Events.Single();
        check(TimelineDocument.Kept(stillFace) && !TimelineDocument.Loops(stillFace) &&
              Faces(TimelineConvert.Apply(Taunt(-1, 600), TimelineEdits.Keep(still, stillFace.Key, true, frames), frames)) is { Length: 55 } fromStill &&
              fromStill[0] is { Duration: 600, From: 0, To: 600 },
            "a kept moving face that holds still loops once kept again, a play being the face once");
        var half = Open(Taunt(1200, 600));
        check(Faces(TimelineConvert.Apply(Taunt(1200, 600), TimelineEdits.Keep(half, half.Events[0].Key, true, frames), frames)) is { Length: 28 } slow &&
              slow[1] is { Time: 1200, Duration: 1200, To: 600 } && slow[^1].Duration == 1200,
            "a face slowed down by its own length loops at that speed");
        var vanillaRange = Open(Taunt(150, 1));
        check(Faces(TimelineConvert.Apply(Taunt(150, 1), TimelineEdits.Keep(vanillaRange, vanillaRange.Events[0].Key, true, frames), frames))
                  is { Length: 55 } whole && whole[0] is { Duration: 600, From: 0, To: 600 },
            "a moving face with a pose's range loops the whole face once per play");

        // Faces a mod put back to back itself, stopping before the end, stay as they are.
        var authored = new Tmb().Head(1200, null, 2).Actor(2, 3).Track(3, 4, 5)
            .Face(4, 0, 600, 1, 600, "cfxf_comeon").Face(5, 600, 600, 1, 600, "cfxf_comeon").Build();
        check(Open(authored).Events.Length == 2 && !Open(authored).Events.Any(TimelineDocument.Loops),
            "faces back to back that stop before the end are not read as a loop");
        // The first loops (test pack 3) kept their last copy: they still read as one looping face.
        var oldLoop = TmbFile.Parse(saved);
        oldLoop.SetInt32(oldLoop.Entries.Where(e => e.Magic == "C010").MaxBy(e => e.Time)!.Id, 12, -1);
        var oldBytes = oldLoop.ToArray();
        var oldDoc = Open(oldBytes);
        check(oldDoc.Events.Length == 1 && TimelineDocument.Loops(oldDoc.Events[0]) &&
              ReferenceEquals(TimelineConvert.Apply(oldBytes, oldDoc, frames), oldBytes) &&
              Faces(TimelineConvert.Apply(oldBytes, oldDoc with { Events = [oldDoc.Events[0] with { Start = 10 }] }, frames)) is { Length: 55 } redone &&
              redone[^1].Duration == 600,
            "a loop saved with a kept last copy reads as one, and is written again ending in neutral");
        // I'm A Mystery's dance04_loop: smile, a cheer over it, then the smile kept.
        var mystery = new Tmb().Head(219, "cheer", 2).Actor(2, 3).Track(3, 4, 5, 6)
            .Face(4, 0, 100, 1, 1, "cfxf_smile").Face(5, 85, 30, 1, 1, "cfxf_cheer").Face(6, 100, -1, 1, 1, "cfxf_smile").Build();
        check(TimelineConvert.LoopChains(TmbFile.Parse(mystery)).Count == 0 && Open(mystery).Events.Length == 3,
            "a mod's face kept after a play of itself is no loop: a loop runs to the last frame a timeline reaches");
        reject(() => TimelineConvert.Apply(taunt, looped), "a loop whose face has no known length is refused");
        var late = doc with { Events = [face with { Start = 32500 }] };
        check(!TimelineEdits.CanLoop(late, late.Events[0], frames) && !TimelineDocument.Loops(TimelineEdits.Keep(late, face.Key, true, frames).Events[0]),
            "a face too late for a second play is kept without a loop");
        var posed = TimelineEdits.Replace(looped, looped.Events[0] with { Path = "cfxf_smile" }, frames);
        check(!posed.Events[0].Loop && TimelineDocument.Kept(posed.Events[0]) &&
              Faces(TimelineConvert.Apply(taunt, posed, frames)) is [{ Duration: -1 }] &&
              TimelineEdits.Replace(looped, looped.Events[0] with { Start = 30 }).Events[0].Loop,
            "a looping face swapped for a pose stops looping and saves kept; one that keeps its face keeps looping");

        // At most 1000 copies: from frame 0, a 33-frame face loops (992 copies), a 32-frame one (1023) is too short.
        var shortFace = new Dictionary<string, int> { ["cfxf_comeon"] = 32 };
        check(TimelineEdits.CanLoop(doc, face, new Dictionary<string, int> { ["cfxf_comeon"] = 33 }) && !TimelineEdits.TooShortToLoop(doc, face, frames) &&
              !TimelineEdits.CanLoop(doc, face, shortFace) && TimelineEdits.TooShortToLoop(doc, face, shortFace) &&
              TimelineEdits.Keep(doc, face.Key, true, shortFace).Events[0] is { Loop: false } heldStill && TimelineDocument.Kept(heldStill),
            "a face too short to loop is kept holding still");
        var tongue = new Dictionary<string, int> { ["cfxf_comeon"] = 168 };
        var posed150 = Open(Taunt(150, 1));
        var plays = Faces(TimelineConvert.Apply(Taunt(150, 1), TimelineEdits.Keep(posed150, posed150.Events[0].Key, true, tongue), tongue));
        check(TimelineEdits.CanLoop(posed150, posed150.Events[0], tongue) && plays.Length == 196 && plays.All(f => f is { Duration: 168, From: 0, To: 168 }) &&
              plays[^1].Time == 195 * 168,
            "a 168-frame face kept from frame 0 loops as 196 plays back to back");
        var pose = Open(Taunt(150, 1));
        reject(() => TimelineConvert.Apply(Taunt(150, 1), TimelineEdits.Keep(pose, pose.Events[0].Key, true, frames), shortFace),
            "a save refuses a loop of a face too short to loop");
    }

    /// <summary>
    /// A face's own timeline in its PAP at a new length: its header and its whole-face motion entry follow, as mods' moving
    /// faces have them (a vanilla pose says 1 frame, a mod's 455-frame face 455 with its motion 453).
    /// </summary>
    private static void FaceLength(Action<bool, string> check)
    {
        static (int Header, int Motion) Lengths(byte[] tmb) =>
            TmbFile.Parse(tmb) is var file ? (file.Length, file.Entries.Single(e => e.Magic == "C009").Int32(12)) : default;
        var pose = new Tmb().Head(1, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 1).Build();
        var moving = AnimationEditService.FaceTimeline(pose, 1, 300);
        check(Lengths(moving) == (300, 300) && Lengths(AnimationEditService.FaceTimeline(moving, 300, 1)) == (1, 1) &&
              ReferenceEquals(AnimationEditService.FaceTimeline(pose, 1, 1), pose),
            "a still face made to move says its new length in its own timeline, and back");
        var mod = new Tmb().Head(455, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 453).Build();
        check(Lengths(AnimationEditService.FaceTimeline(mod, 453, 600)) == (600, 600), "a mod's face whose header counts two frames more than its motion follows too");
    }

    private readonly record struct C010(short Time, int Duration, int Flags, float From, float To);

    /// <summary>
    /// Async VFX (C173) loop/wait: the editor reads and writes it, and the check finds looping
    /// effects that stop after one loop (1 at frame 0, or a wait) and keeps them looping, as the
    /// one dance mod's 909 needed. Effects that don't loop, aren't read, or already loop pass.
    /// </summary>
    private static void EffectLoops(Action<bool, string> check)
    {
        static Tmb Async(Tmb tmb, short id, int time, int loop, string path) =>
            tmb.Item("C173", 0x44, id, time).I32(12, loop).Text(20, path).Bind(24, 1, 0, -1).I32(28, 3).I32(32, 2);
        var timeline = new Tmb().Head(455, null, 2).Actor(2, 3).Track(3, 4, 5, 6, 7, 8);
        timeline = Async(timeline, 4, 0, 909, "vfx/mod/sparkle.avfx");
        timeline = Async(timeline, 5, 0, 909, "vfx/mod/music.avfx");
        timeline = Async(timeline, 6, 0, 1, "vfx/mod/cloud.avfx");
        timeline = Async(timeline, 7, 20, 1, "vfx/mod/cloud.avfx");
        timeline = Async(timeline, 8, 0, -1, "vfx/mod/props.avfx");
        var bytes = timeline.Build();
        var doc = TimelineConvert.Read(TmbFile.Parse(bytes));
        check(TmbEntrySchema.Get("C173").Fields.Single() is { Name: TimelineEffectCheck.LoopField, Min: -1 } &&
              doc.Events.Select(e => e.Values[TimelineEffectCheck.LoopField]).SequenceEqual([909.0, 909, 1, 1, -1]),
            "an Async VFX entry's loop/wait is an editable field");

        var loops = new Dictionary<string, TimelineEffectInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["vfx/mod/Sparkle.avfx"] = new([(0, 455)]), ["vfx/mod/music.avfx"] = new([]), ["vfx/mod/cloud.avfx"] = new([(0, 130), (10, 40)]),
            ["vfx/mod/props.avfx"] = new([(0, 455)]),
        };
        var problems = TimelineEffectCheck.Find(doc, loops);
        check(problems.Select(p => (p.Key, p.Issue, p.Value, p.Frames)).SequenceEqual(
                  [("t4", TimelineEffectIssue.Pauses, 909, 455), ("t6", TimelineEffectIssue.LoopsOnce, 1, 130)]) &&
              problems[0].Text == "sparkle plays its loop once, then pauses for 30.3 s." && problems[1].Text == "cloud plays its loop once, then stops.",
            "looping effects with a wait, or with 1 at frame 0, stop after their first loop; others pass");
        check(TimelineEffectCheck.Find(doc, new Dictionary<string, TimelineEffectInfo>()).IsEmpty,
            "an effect that couldn't be read is never judged");
        check(InstantEdit.Ui.TimelineWindowViews.EffectLoopWarning(problems) == "2 effects stop after their first loop: sparkle, cloud." &&
              InstantEdit.Ui.TimelineWindowViews.EffectLoopWarning([problems[1]]) == problems[1].Text &&
              InstantEdit.Ui.TimelineWindowViews.EffectLoopWarning([]) == null,
            "the Timeline window names the effects that stop");

        var looping = TimelineEffectCheck.Fix(doc, problems);
        var saved = TimelineConvert.Apply(bytes, looping);
        var changed = Enumerable.Range(0, bytes.Length).Count(i => saved.Length != bytes.Length || saved[i] != bytes[i]);
        check(TmbFile.Parse(saved).Entries.Select(e => e.Int32(12)).SequenceEqual([-1, 909, -1, 1, -1]) && changed == 8 &&
              TimelineEffectCheck.Find(TimelineConvert.Read(TmbFile.Parse(saved)), loops).IsEmpty &&
              ReferenceEquals(TimelineEffectCheck.Fix(looping, []), looping),
            "keeping them looping writes -1 into those entries' loop/wait and changes no other byte");

        var prop = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, 0, "", Prop: new TimelinePropModel(1962, 1, 1, null)));
        var withProp = TimelineEdits.Add(doc, prop, null, out var error);
        check(error == null && prop[0] is { Magic: "C173" } sync && sync.Values[TimelineEffectCheck.LoopField] == 1 &&
              TmbFile.Parse(TimelineConvert.Apply(bytes, withProp)).Entries.Count(e => e.Magic == "C173" && e.Int32(12) == 1) == 3,
            "a new prop's sync effect still plays once, as vanilla's do");

        static byte[] TimelineChunk(int start, int end) => Chunk("TmLn", [.. Chunk("LpSt", Ints(start)), .. Chunk("LpEd", Ints(end)), .. Chunk("BnNo", Ints(-1))]);
        var avfx = Chunk("AVFX", [.. Chunk("Ver", Ints(1)), .. TimelineChunk(0, 0), .. TimelineChunk(0, 455), .. TimelineChunk(-1, 20),
            .. Chunk("Emit", Chunk("LpSt", Ints(0)))]);
        check(AnimationDependencies.ReadVfxLoops(avfx).SequenceEqual([(0, 455)]) &&
              AnimationDependencies.ReadVfxLoops(Chunk("AVFX", Chunk("Ver", Ints(1)))).IsEmpty,
            "an effect loops when one of its timelines has a loop range");
    }

    /// <summary>
    /// Effects that stop even at loop/wait -1, as one dance mod's did: its effects schedule
    /// their own KILL at frame 908 and its music is marked to loop but has no loop points. The check
    /// finds both, and keeping them going swaps in a copy with the kill turned off and the sound
    /// looping, mapped beside the originals. Effects that clean up after themselves are left alone.
    /// </summary>
    private static void EffectCopies(Action<bool, string> check, Action<Action, string> reject)
    {
        const string music = "sound/mod/music.scd";
        static byte[] Field(string name, int value) => Chunk(name, Ints(value));
        static byte[] Entry(byte enabled, int start, int timeline) => [.. Chunk("bEna", [enabled]), .. Field("StTm", start), .. Field("TlNo", timeline)];
        static byte[] Item(int start, int end, int emitter, int clip) => [.. Chunk("bEna", [1]), .. Field("StTm", start), .. Field("EdTm", end),
            .. Field("BdNo", -1), .. Field("EfNo", -1), .. Field("EmNo", emitter), .. Field("Plfm", 0), .. Field("ClNo", clip)];
        // Like VFXEditor writes them: every Item chunk repeats the items before it, every Trgr chunk all items and the triggers so far.
        static byte[] Timeline(int loopEnd, bool kill, params byte[][] items) =>
        [
            .. Field("LpSt", 0), .. Field("LpEd", loopEnd), .. Field("BnNo", -1), .. Field("TICn", items.Length), .. Field("CpCn", kill ? 1 : 0),
            .. items.Select((_, i) => Chunk("Item", [.. items.Take(i + 1).SelectMany(x => x)])).SelectMany(x => x),
            .. (kill ? Chunk("Clip", [.. Ints(0x4B494C4C), .. new byte[160]]) : []),
        ];
        static byte[] Effect(byte killEnabled, int loopEnd, string? sound = null)
        {
            byte[][] items = [Entry(killEnabled, 908, 1), Entry(1, 0, 2)];
            byte[][] triggers = [Entry(1, 0, 1), .. Enumerable.Repeat(Entry(1, 0, -1), 11)];
            var scheduler = Chunk("Schd", [
                .. Field("ItCn", items.Length), .. Field("TrCn", triggers.Length),
                .. items.Select((_, i) => Chunk("Item", [.. items.Take(i + 1).SelectMany(x => x)])).SelectMany(x => x),
                .. triggers.Select((_, i) => Chunk("Trgr", [.. items.SelectMany(x => x), .. triggers.Take(i + 1).SelectMany(x => x)])).SelectMany(x => x)]);
            return Chunk("AVFX", [
                .. Chunk("Ver", Ints(1)), .. scheduler,
                .. Chunk("TmLn", Timeline(0, false, Item(0, -1, 0, -1))),
                .. Chunk("TmLn", Timeline(0, true, Item(0, 1, -1, 0))),
                .. Chunk("TmLn", Timeline(loopEnd, false, Item(213, 347, 1, -1), Item(357, 455, 2, -1))),
                .. Chunk("Emit", [.. Chunk("SdNm", [.. Encoding.ASCII.GetBytes(sound ?? ""), 0]), .. Field("SdNo", 1)])]);
        }

        var carpet = Effect(0xFF, 455, music);
        var killed = TimelineEffectFiles.WithoutScheduledKills(carpet);
        var flipped = Enumerable.Range(0, carpet.Length).Where(i => carpet[i] != killed[i]).ToList();
        check(TimelineEffectFiles.EndsAt(carpet) == 908 && TimelineEffectFiles.EndsAt(killed) == null &&
              flipped.Count == 14 && flipped.All(i => carpet[i] == 0xFF && killed[i] == 0) &&
              AnimationDependencies.ReadVfxLoops(killed).SequenceEqual([(0, 455)]),
            "an effect that keeps going but schedules its own kill ends there; turning off every copy of that item keeps it going");
        check(TimelineEffectFiles.EndsAt(Effect(0, 455)) == null && TimelineEffectFiles.EndsAt(Effect(1, 0)) == null,
            "a kill that is off, or one that cleans up after an effect that ends anyway, doesn't count");

        const string renamedSound = "sound/instant_edit/music_loop_0a1b2c3d.scd";
        var renamed = TimelineEffectFiles.WithSound(carpet, "Sound/Mod/Music.scd", renamedSound);
        static int Padded(string text) => (text.Length + 1 + 3) & ~3;
        check(AnimationDependencies.ReadVfxPaths(renamed).Sounds.SequenceEqual([renamedSound]) &&
              renamed.Length == carpet.Length + Padded(renamedSound) - Padded(music) &&
              TimelineEffectFiles.EndsAt(renamed) == 908 && AnimationDependencies.ReadVfxLoops(renamed).SequenceEqual([(0, 455)]),
            "renaming an emitter's sound rewrites only that name and the sizes around it");
        reject(() => TimelineEffectFiles.WithSound(carpet, "sound/other.scd", renamedSound), "renaming a sound the effect doesn't play is refused");

        var scd = AudioFixture.Template();
        var length = ScdFile.Read(scd).Audio[0].Seconds;
        var looped = TimelineEffectFiles.WithLoopPoints(scd, 0);
        var audio = ScdFile.Read(looped).Audio[0];
        var unmarked = (byte[])scd.Clone();
        unmarked[ScdFile.Read(scd).Sounds[0].Offset + 4] &= 0xFE;
        check(TimelineEffectFiles.UnloopedSeconds(scd, 0) == length && TimelineEffectFiles.UnloopedSeconds(scd, length + 1) == null &&
              TimelineEffectFiles.UnloopedSeconds(unmarked, 0) == null && TimelineEffectFiles.UnloopedSeconds(looped, 0) == null &&
              audio is { LoopStart: 0 } && audio.LoopEnd == (int)Math.Round(length * audio.SampleRate),
            "a sound marked to loop without loop points plays once; loop points over all of it (MS-ADPCM in samples) make it loop");
        var loopedTrack = ScdModel.Read(looped).Tracks[0].Commands.Select(c => c.Type).ToList();
        check(loopedTrack.Contains(ScdTrack.LoopStart) && loopedTrack.Contains(ScdTrack.LoopEnd) && !loopedTrack.Contains(ScdTrack.KeyOff) &&
              ScdModel.Read(TimelineEffectFiles.WithLoopPoints(looped, 0)).Write().SequenceEqual(looped) &&
              TimelineEffectFiles.WithLoopPoints(unmarked, 0).SequenceEqual(unmarked),
            "the looping copy's track loops too, a second pass changes nothing, and a sound not marked to loop is left alone");

        var copy = TimelineEffectFiles.LoopingCopy("vfx/mod/carpet.avfx", carpet, true, [(music, scd)], 0);
        var soundCopy = copy.Files.Keys.Single(k => k.EndsWith(".scd"));
        check(copy.GamePath.StartsWith("vfx/instant_edit/carpet_loop_") && soundCopy.StartsWith("sound/instant_edit/music_loop_") && copy.Files.Count == 2 &&
              copy.Beside is { } beside && beside[copy.GamePath] == "vfx/mod/carpet.avfx" && beside[soundCopy] == music &&
              TimelineEffectFiles.EndsAt(copy.Files[copy.GamePath]) == null &&
              AnimationDependencies.ReadVfxPaths(copy.Files[copy.GamePath]).Sounds.SequenceEqual([soundCopy]) &&
              TimelineEffectFiles.UnloopedSeconds(copy.Files[soundCopy], 0) == null &&
              !ScdModel.Read(copy.Files[soundCopy]).Tracks[0].Commands.Exists(c => c.Type == ScdTrack.KeyOff),
            "the looping copy turns off the kill, plays a looping copy of the sound, and names what each copy replaces");
        // Another option's file of the effect or sound gets its own copy, made the same way.
        var rebuilt = copy.Rebuild![copy.GamePath];
        var silent = rebuilt(Effect(0xFF, 455));
        var unkilled = rebuilt(Effect(0, 455, music));
        check(rebuilt(carpet).SequenceEqual(copy.Files[copy.GamePath]) &&
              TimelineEffectFiles.EndsAt(silent) == null && AnimationDependencies.ReadVfxPaths(silent).Sounds.IsEmpty &&
              AnimationDependencies.ReadVfxPaths(unkilled).Sounds.SequenceEqual([soundCopy]) &&
              copy.Rebuild[soundCopy](scd).SequenceEqual(copy.Files[soundCopy]),
            "the looping copy is made the same way from another file: its kill turned off, the sounds it plays renamed");

        static Tmb Async(Tmb tmb, short id, int time, int loop, string path) =>
            tmb.Item("C173", 0x44, id, time).I32(12, loop).Text(20, path).Bind(24, 1, 0, -1).I32(28, 3).I32(32, 2);
        var timeline = new Tmb().Head(455, null, 2).Actor(2, 3).Track(3, 4, 5, 6, 7);
        timeline = Async(timeline, 4, 0, 909, "vfx/mod/carpet.avfx");
        timeline = Async(timeline, 5, 0, -1, "vfx/mod/nocopy.avfx");
        timeline = Async(timeline, 6, 20, 1, "vfx/mod/carpet.avfx");
        timeline = Async(timeline, 7, 0, 1, "vfx/mod/cloud.avfx");
        var bytes = timeline.Build();
        var doc = TimelineConvert.Read(TmbFile.Parse(bytes));
        var effects = new Dictionary<string, TimelineEffectInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["vfx/mod/carpet.avfx"] = new([(0, 455)], 908, 30.334, copy),
            ["vfx/mod/nocopy.avfx"] = new([(0, 455)], 908),
            ["vfx/mod/cloud.avfx"] = new([(0, 130)]),
        };
        var problems = TimelineEffectCheck.Find(doc, effects);
        check(problems.Select(p => (p.Key, p.Issue, p.Frames)).SequenceEqual([("t4", TimelineEffectIssue.Pauses, 455),
                  ("t4", TimelineEffectIssue.EndsItself, 908), ("t4", TimelineEffectIssue.SoundStops, 910), ("t7", TimelineEffectIssue.LoopsOnce, 130)]) &&
              problems[1].Text == "carpet stops on its own after 30.3 s." && problems[2].Text == "carpet's sound stops after 30.3 s.",
            "an effect that ends itself or whose sound stops is found when a copy that keeps it going exists");
        check(!TimelineEffectCheck.Find(doc, effects, clipLoops: false).Any(p => p.Issue == TimelineEffectIssue.EndsItself) &&
              TimelineEffectCheck.Find(doc with { Length = 1000 }, effects, clipLoops: false).Count(p => p.Issue == TimelineEffectIssue.EndsItself) == 1,
            "a clip that doesn't loop warns of an effect ending itself only when the stop falls inside the clip");
        check(InstantEdit.Ui.TimelineWindowViews.EffectLoopWarning(problems) == "2 effects stop: carpet, cloud." &&
              InstantEdit.Ui.TimelineWindowViews.EffectLoopWarning([.. problems.Take(2)]) ==
                  "carpet plays its loop once, then pauses for 30.3 s. carpet stops on its own after 30.3 s.",
            "the warning names each effect once and says how one effect stops");

        var fixedDoc = TimelineEffectCheck.Fix(doc, problems);
        var saved = TmbFile.Parse(TimelineConvert.Apply(bytes, fixedDoc)).Entries;
        check(saved.Select(e => (e.Text, e.Int32(12))).SequenceEqual([(copy.GamePath, -1), ("vfx/mod/nocopy.avfx", -1), ("vfx/mod/carpet.avfx", 1),
                  ("vfx/mod/cloud.avfx", -1)]) &&
              TimelineEffectCheck.Copies(problems).Single() == copy && TimelineEffectCheck.Find(fixedDoc, effects).IsEmpty,
            "keeping them going plays the copy at -1 instead; entries that restart themselves keep the original");
        var added = InstantEdit.Ui.TimelineWindowViews.AddedFiles(fixedDoc, [copy]);
        var addedBeside = InstantEdit.Ui.TimelineWindowViews.AddedBeside(fixedDoc, [copy]);
        check(added.Count == 2 && addedBeside.Count == 2 && addedBeside[soundCopy] == music &&
              InstantEdit.Ui.TimelineWindowViews.AddedBeside(doc, [copy]).IsEmpty,
            "a save packages the copies and maps each beside its original, only while the timeline uses them");
    }

    /// <summary>An AVFX chunk: the name stored reversed, the payload's size, the payload, padding to 4.</summary>
    private static byte[] Chunk(string name, byte[] payload)
    {
        var chunk = new byte[8 + payload.Length + ((-payload.Length) & 3)];
        Encoding.ASCII.GetBytes(new string(name.Reverse().ToArray())).CopyTo(chunk, 0);
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), payload.Length);
        payload.CopyTo(chunk, 8);
        return chunk;
    }

    /// <summary>
    /// Copies and lengths (fixed in the 2026-10-03 review): a copy keeps every byte of the entry it copies, going back
    /// to the loaded length puts what only scaling moves back, only motions that lasted the loaded
    /// length follow it, and an expression played by a C009 keeps the length the user gave it.
    /// </summary>
    private static void CopiesAndLengths(Action<bool, string> check, byte[] original)
    {
        var doc = TimelineConvert.Read(TmbFile.Parse(original));
        var copied = TimelineEdits.Duplicate(doc, ["t12"], 3, out var made);
        var effects = TmbFile.Parse(TimelineConvert.Apply(original, copied)).Entries.Where(x => x.Magic == "C012").ToList();
        check(made.Length == 1 && copied.Events[^1].CloneOf == "t12" && effects.Count == 2 && effects[1].Time == effects[0].Time + 3 &&
              new[] { 12, 16, 24, 28, 64, 68 }.All(at => effects[0].Int32(at) == effects[1].Int32(at)) &&
              new[] { 32, 40, 48, 56 }.All(at => effects[0].Vector(at).SequenceEqual(effects[1].Vector(at))) &&
              effects[0].Text == effects[1].Text,
            "a copy of a loaded effect keeps every byte of it, only moved");

        var forever = new Tmb().Head(30, null, 2).Actor(2, 3).Track(3, 4).Effect(4).I32(12, 9999999).Build();
        var foreverDoc = TimelineConvert.Read(TmbFile.Parse(forever));
        var foreverCopy = TimelineEdits.Duplicate(foreverDoc, [foreverDoc.Events[0].Key], 2, out _);
        check(TmbFile.Parse(TimelineConvert.Apply(forever, foreverCopy)).Entries.Count(x => x.Magic == "C012" && x.Int32(12) == 9999999) == 2,
            "a copy of an effect that lasts until the end saves");

        var away = TimelineEdits.SetLength(doc, 60, true, doc);
        var back = TimelineEdits.SetLength(away, 100, true, doc);
        check(away.Events.Single(x => x.Key == "t13").Start == 18 &&
              back.Events.Single(x => x.Key == "t13") is { Start: 30, Duration: 8 } && TimelineConvert.Apply(original, back).Length > 0,
            "scaling the length away and back puts a gameplay entry back where it was, and saves");

        ImmutableDictionary<string, double> none = ImmutableDictionary<string, double>.Empty;
        var body = new TimelineEvent("t1", "C009", TimelineLane.Motion, 0, 100, false, "cbem_a", TimelineAccess.Locked, null, false, none);
        var half = body with { Key = "t2", Magic = "C010", Duration = 50, Path = "cbem_b" };
        var motions = new TimelineDocument(100, 100, null, [body, half], 1);
        var steps = TimelineEdits.SetLength(TimelineEdits.SetLength(motions, 50, false, motions), 120, false, motions);
        check(steps.Events[0].Duration == 120 && steps.Events[1].Duration == 50,
            "only motions that lasted the loaded length follow later length changes");

        var expression = new Tmb().Head(40, null, 2).Actor(2, 3).Track(3, 4).Item("C009", 0x18, 4).I32(12, 40).Text(20, "cfxf_x").Build();
        var expressionDoc = TimelineConvert.Read(TmbFile.Parse(expression));
        var shorter = expressionDoc with { Events = [expressionDoc.Events[0] with { Duration = 20 }] };
        check(TmbFile.Parse(TimelineConvert.Apply(expression, shorter)).Entries.Single().Int32(12) == 20,
            "an expression played by a C009 keeps the length the user gave it");
    }

    /// <summary>
    /// A cut moves what can't be moved by hand: the motion lasting the clip gets its new length, and
    /// a locked gameplay entry inside the removed frames goes to the cut.
    /// </summary>
    private static void Cuts(Action<bool, string> check)
    {
        var bytes = new Tmb().Head(100, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6)
            .Motion(5, 100).Item("C013", TmbEntrySchema.Get("C013").Size, 6, 50).Build();
        var doc = TimelineConvert.Read(TmbFile.Parse(bytes));
        var cut = CutEdits.RemoveRange(doc, 40, 60, out _);
        var saved = TimelineConvert.Apply(bytes, cut);
        var entries = TmbFile.Parse(saved).Entries;
        var reread = TimelineConvert.Read(TmbFile.Parse(saved));
        check(doc.Events.Single(e => e.Magic == "C013").Access == TimelineAccess.Locked &&
              entries.Single(e => e.Magic == "C009").Int32(12) == 80 && entries.Single(e => e.Magic == "C013").Time == 40 &&
              reread.Events.Single(e => e.Magic == "C009").Duration == 80 && reread.Events.Single(e => e.Magic == "C013").Start == 40,
            "a cut writes the motion's new length and moves a locked entry inside it to the cut");
        var restretched = TimelineEdits.SetLength(cut, 100, false, doc);
        check(restretched is { Length: 100, Cut: true } &&
              TmbFile.Parse(TimelineConvert.Apply(bytes, restretched)).Entries.Single(e => e.Magic == "C013").Time == 40,
            "a cut stretched back to the loaded length still saves the locked entry where the cut moved it");
    }

    private static readonly byte[] Lua = Ints(8, 1, 0x10, 2, 0);
    private static readonly byte[] SummonFilter = [1, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>
    /// Length 100 with a face pack; one actor, six tracks: the body motion (C009), a sound (C063) on a
    /// track with a Lua condition, a face (C010, no time control, end = duration, an unknown flag bit
    /// set), an effect (C012) with vectors, a gameplay push (C117) driving a curve (TMFC), lip sync
    /// (C010 with time control). Ids 2 to 15, curve last and on no track, as vanilla has them.
    /// </summary>
    internal static byte[] Sample(string? pack = "emot/laugh") => new Tmb().Head(100, pack, 2).Actor(2, 3, 4, 5, 6, 7, 8)
        .Track(3, 9).Track(4, 10).Extra(20, Lua).Track(5, 11).Track(6, 12).Track(7, 13).Track(8, 14)
        .Motion(9, 100).Sound(10, 10).Face(11, 5, 40, 0x08000000, 40, "cfxf_laugh").Effect(12).Push(13, 15)
        .Face(14, 50, 20, 1, 1, "cfxl_lip_nor1").Curve(15).Build();

    private static void Schema(Action<bool, string> check)
    {
        using var stream = typeof(TmbFile).Assembly.GetManifestResourceStream("InstantEdit.Services.Animations.TmbLayouts.json")!;
        var layouts = JsonDocument.Parse(stream).RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetProperty("Size").GetInt32());
        check(layouts.Count == 65 && TmbEntrySchema.Kinds.Count == layouts.Count &&
              layouts.All(l => TmbEntrySchema.Find(l.Key)?.Size == l.Value),
            "the entry schema covers every C-entry kind of TmbLayouts.json with the same sizes");
        check(TmbEntrySchema.Classify("C010", "cfxl_lip_nor1") is (TimelineLane.LipSync, TimelineAccess.Editable, null) &&
              TmbEntrySchema.Classify("C009", "cfxf_smile") is (TimelineLane.Expression, TimelineAccess.Editable, null) &&
              TmbEntrySchema.Classify("C010", "cfxb_blink").Lane == TimelineLane.Expression &&
              TmbEntrySchema.Classify("C010", "cbem_sp50") is (TimelineLane.Motion, TimelineAccess.Locked, TmbEntrySchema.MotionReason) &&
              TmbEntrySchema.Classify("C063", "") is (TimelineLane.Sound, TimelineAccess.Editable, null) &&
              TmbEntrySchema.Classify("C173", "").Lane == TimelineLane.Effect &&
              TmbEntrySchema.Classify("C198", "") is (TimelineLane.Prop, TimelineAccess.Editable, null) &&
              TmbEntrySchema.Classify("C043", "") is (TimelineLane.Prop, TimelineAccess.Movable, not null) &&
              TmbEntrySchema.Classify("C013", "") is (TimelineLane.Other, TimelineAccess.Locked, TmbEntrySchema.GameplayReason) &&
              TmbEntrySchema.Classify("C042", "") is (TimelineLane.Other, TimelineAccess.Movable, not null),
            "entries get their lane and access from their kind, and C009/C010 from the motion they play");
        var sound = TmbEntrySchema.Get("C063");
        check(!sound.HasDuration && TmbEntrySchema.Get("C012").HasDuration && TmbEntrySchema.Get("C094").HasDuration &&
              sound.StringOffset == 20 && TmbEntrySchema.Get("C010").StringOffset == 32 && TmbEntrySchema.Get("C042").StringOffset == -1 &&
              sound.Fields.Single(f => f.Name == "PositionFlags") is { Kind: TimelineFieldKind.Flags } flags &&
              flags.Options.Select(o => o.Value).SequenceEqual([1.0, 2, 4]) &&
              TmbEntrySchema.Get("C012").Fields.Single(f => f.Name == "Visibility").Options.Length == 4 &&
              TmbEntrySchema.Get("C042").Fields.IsEmpty,
            "only understood fields are exposed, and a sound's +12 is its loop, not a length");
    }

    private static void Structure(Action<bool, string> check, Action<Action, string> reject, byte[] original)
    {
        var file = TmbFile.Parse(original);
        check(file.Length == 100 && file.FacePack == "emot/laugh" && !file.Edited &&
              file.Actors.Single() is { Id: 2 } actor && actor.Tracks.SequenceEqual(new short[] { 3, 4, 5, 6, 7, 8 }) &&
              file.Tracks.Select(t => t.Conditional).SequenceEqual([false, true, false, false, false, false]) &&
              file.TrackOf(10)?.Id == 4 && file.TrackOf(15) == null,
            "a timeline reads its length, face pack, actor and tracks with their Lua condition");
        var sound = file.Find(10)!;
        var face = file.Find(11)!;
        var effect = file.Find(12)!;
        check(file.Entries.Select(e => e.Magic).SequenceEqual(["C009", "C063", "C010", "C012", "C117", "C010", "TMFC"]) &&
              sound.Time == 10 && sound.Text == "sound/test/se.scd" && sound.Int32(12) == 1 && sound.Byte(28) == 1 &&
              face.Single(28) == 40 && face.Text == "cfxf_laugh" && face.Int32(36) == 380 &&
              effect.SByte(24) == 1 && effect.Int16(26) == -1 && effect.Vector(48).SequenceEqual([0f, 0.5f, 0f]) &&
              effect.Vector(56).Length == 4 && file.Find(13)!.Int32(TmbFile.CurveIdOffset) == 15 &&
              file.CurveTimes(15).SequenceEqual([0f, 8f]),
            "timeline entries expose their time, string, typed fields, vectors and curve rows");
        check(file.ToArray().AsSpan().SequenceEqual(original) && file.ToCanonicalArray().AsSpan().SequenceEqual(original),
            "an unedited timeline writes its own bytes, and the canonical writer reproduces a canonical timeline");
        byte[] embedded = [1, 2, 3, .. original, 9];
        check(TmbFile.Parse(embedded, 3).ToArray().AsSpan().SequenceEqual(original), "a timeline is read at an offset inside a larger file");

        file.SetTime(10, 10);
        file.SetInt32(10, 24, 0);
        file.SetString(10, "sound/test/se.scd");
        file.SetVector(12, 48, [0f, 0.5f, 0f]);
        file.ScaleCurve(15, 1);
        file.FacePack = "emot/laugh";
        check(!file.Edited, "setting fields to the values they hold is not an edit");
        reject(() => file.SetInt32(10, 20, 0), "an entry's string pointer cannot be set as a plain field");
        reject(() => file.SetInt32(13, 20, 3), "a C117's raw curve id cannot be set as a plain field");
        reject(() => file.SetInt16(10, 8, 3), "an entry's id cannot be set as a plain field");
        reject(() => file.SetString(10, "sound/bad\npath.scd"), "a path with control characters is refused");
        reject(() => file.FacePack = "../laugh", "an unsafe face pack name is refused");
        reject(() => file.ScaleCurve(13, 2), "only a TMFC holds curve rows");

        // A new entry gets a new track right after the first actor's last track, and its entry goes after
        // the entries of the tracks before it; everything renumbers from 2.
        var two = TmbFile.Parse(new Tmb().Head(30, null, 2, 3).Actor(2, 4).Actor(3, 5).Track(4, 6).Track(5, 7)
            .Sound(6, 0).Sound(7, 5).Build());
        var added = two.AddEntry("C063", new byte[0x20]);
        two.SetTime(added, 9);
        two.SetInt32(added, 12, 1);
        two.SetByte(added, 28, 1);
        two.SetString(added, "sound/test/se.scd");
        var expected = new Tmb().Head(30, null, 2, 3).Actor(2, 4, 5).Actor(3, 6).Track(4, 7).Track(5, 8).Track(6, 9)
            .Sound(7, 0).Sound(8, 9).Sound(9, 5).Build();
        check(two.Edited && two.ToArray(out var ids).AsSpan().SequenceEqual(expected) && ids[added] == 8 && ids[7] == 9,
            "an added entry gets its own track after the first actor's tracks and is renumbered in place");
        reject(() => two.AddEntry("C063", new byte[0x1C]), "an added entry of the wrong size is refused");
        reject(() => two.AddEntry("C999", new byte[0x20]), "an added entry of an unknown kind is refused");
    }

    private static void Document(Action<bool, string> check, Action<Action, string> reject, byte[] original)
    {
        var doc = TimelineConvert.Read(TmbFile.Parse(original));
        var e = doc.Events.ToDictionary(x => x.Key);
        check(doc is { Length: 100, SourceLength: 100, FacePack: "emot/laugh", NextKey: 1 } &&
              doc.Events.Select(x => x.Key).SequenceEqual(["t9", "t10", "t11", "t12", "t13", "t14"]),
            "a document has one event per C-entry keyed by its id, without the curve");
        check(e["t9"] is { Lane: TimelineLane.Motion, Access: TimelineAccess.Locked, Duration: 100, Resizable: false, Path: "cbem_test" } &&
              e["t10"] is { Lane: TimelineLane.Sound, Access: TimelineAccess.Editable, Conditional: true, Duration: 0, Resizable: false } &&
              e["t10"].Values["Loop"] == 1 && e["t10"].Values["PositionFlags"] == 1 &&
              e["t11"] is { Lane: TimelineLane.Expression, Access: TimelineAccess.Editable, Resizable: true, Duration: 40, Start: 5 } &&
              e["t11"].Values["TimeControl"] == 0 &&
              e["t12"] is { Lane: TimelineLane.Effect, Duration: 30, Path: "vfx/test/eff/test.avfx" } &&
              e["t12"].Values["Position.Y"] == 0.5 && e["t12"].Values["Bind2.Origin"] == 2 && e["t12"].Values["Visibility"] == 3 &&
              e["t13"] is { Lane: TimelineLane.Other, Access: TimelineAccess.Locked, LockReason: TmbEntrySchema.GameplayReason } &&
              e["t14"] is { Lane: TimelineLane.LipSync, Conditional: false } && e["t14"].Values["TimeControl"] == 1,
            "events carry lane, access, length, path, condition and typed values");
        check(ReferenceEquals(TimelineConvert.Apply(original, doc), original), "an unchanged document gives back the original bytes");

        TimelineDocument With(string key, Func<TimelineEvent, TimelineEvent> change) =>
            doc with { Events = [.. doc.Events.Select(x => x.Key == key ? change(x) : x)] };
        var moved = TimelineConvert.Apply(original, With("t10", x => x with { Start = 12 }));
        var patched = original.ToArray();
        BinaryPrimitives.WriteInt16LittleEndian(patched.AsSpan(At(original, "C063") + 10), 12);
        check(moved.AsSpan().SequenceEqual(patched), "moving an event changes only its time");

        var changed = doc with
        {
            Events = [.. doc.Events.Select(x => x.Key switch
            {
                "t10" => x with { Values = x.Values.SetItem("SoundIndex", 3).SetItem("PositionFlags", 5).SetItem("BindId", 71) },
                "t11" => x with { Path = "cfxf_smile", Values = x.Values.SetItem("TimeControl", 1) },
                "t12" => x with { Path = "vfx/test/eff/other.avfx", Duration = 45, Values = x.Values.SetItem("Scale.X", 2).SetItem("Visibility", 1).SetItem("Bind1.Type", 1) },
                _ => x,
            })],
        };
        var output = TmbFile.Parse(TimelineConvert.Apply(original, changed));
        var reread = TimelineConvert.Read(output).Events.ToDictionary(x => x.Key);
        check(reread["t10"].Values["SoundIndex"] == 3 && reread["t10"].Values["PositionFlags"] == 5 && reread["t10"].Values["BindId"] == 71 &&
              reread["t11"] is { Path: "cfxf_smile" } && output.Find(11)!.Int32(20) == 0x08000001 && output.Find(11)!.Single(28) == 1 &&
              output.Find(11)!.Int32(36) == 380 && reread["t12"] is { Path: "vfx/test/eff/other.avfx", Duration: 45 } &&
              output.Find(12)!.Vector(32).SequenceEqual([2f, 1f, 1f]) && output.Find(12)!.Int32(64) == 1 && output.Find(12)!.SByte(25) == 1 &&
              output.Find(12)!.Int32(68) == 5 && !output.Entries.Any(x => x.Text == "cfxf_laugh"),
            "edited paths and values are written, other bits and unknown fields are kept, unused strings dropped");

        // A holding face with VFXEditor's empty range (0 to 0), given time control, gets the 0 to 1 of vanilla timed faces.
        var held = new Tmb().Head(100, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 100).Face(6, 0, 10, 0, 0, "cfxf_smile").Build();
        var heldDoc = TimelineConvert.Read(TmbFile.Parse(held));
        var timedFace = TmbFile.Parse(TimelineConvert.Apply(held, heldDoc with
        {
            Events = [.. heldDoc.Events.Select(x => x.Key == "t6" ? x with { Duration = 100, Values = x.Values.SetItem(TmbEntrySchema.TimeControlField, 1) } : x)],
        })).Find(6)!;
        check(TimelineDocument.Holds(heldDoc.Events[1]) && timedFace.Int32(12) == 100 && timedFace.Int32(20) == 1 &&
              timedFace.Single(24) == 0 && timedFace.Single(28) == 1 && timedFace.Text == "cfxf_smile",
            "a holding face given time control keeps a range it can play");
        // Mods often store 0 to the length (0 to 10 here); past a pose's own frames, that range would drop it.
        var stored = new Tmb().Head(100, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 100).Face(6, 0, 10, 0, 10, "cfxf_smile").Build();
        var storedDoc = TimelineConvert.Read(TmbFile.Parse(stored));
        var storedFace = TmbFile.Parse(TimelineConvert.Apply(stored, storedDoc with
        {
            Events = [.. storedDoc.Events.Select(x => x.Key == "t6" ? x with { Values = x.Values.SetItem(TmbEntrySchema.TimeControlField, 1) } : x)],
        })).Find(6)!;
        check(storedFace.Single(24) == 0 && storedFace.Single(28) == 1,
            "a holding face of unknown length given time control plays the pose range 0 to 1, whatever range it stored");

        // Lip sync given time control plays its range over its length, so the range must be the whole motion.
        TmbFile.Entry Timed(byte[] bytes, IReadOnlyDictionary<string, int>? lengths)
        {
            var lipDoc = TimelineConvert.Read(TmbFile.Parse(bytes));
            return TmbFile.Parse(TimelineConvert.Apply(bytes, lipDoc with
            {
                Events = [.. lipDoc.Events.Select(x => x.Key == "t6" ? x with { Values = x.Values.SetItem(TmbEntrySchema.TimeControlField, 1) } : x)],
            }, lengths)).Find(6)!;
        }
        byte[] Lip(float end) => new Tmb().Head(100, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 100)
            .Face(6, 0, 25, 0, end, "cfxl_lip_nor1").Build();
        var lengths = new Dictionary<string, int> { ["cfxl_lip_nor1"] = 40 };
        check(Timed(Lip(1), lengths) is { } known && known.Single(24) == 0 && known.Single(28) == 40 && known.Int32(12) == 25 &&
              Timed(Lip(1), null).Single(28) == 1 && Timed(Lip(0), null).Single(28) == 25,
            "lip sync given time control gets the range 0 to its own length; unknown, an empty range becomes 0 to its stored length");

        // A 600-frame moving face on a shorter event plays at its own speed up to the event's end, not all of it squeezed in.
        var pant = new Dictionary<string, int> { ["cfxf_pant"] = 600 };
        byte[] Panting(int duration) => new Tmb().Head(1200, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 1200)
            .Face(6, 0, duration, 1, 600, "cfxf_pant").Build();
        TmbFile.Entry Resized(byte[] bytes, int duration)
        {
            var faceDoc = TimelineConvert.Read(TmbFile.Parse(bytes));
            return TmbFile.Parse(TimelineConvert.Apply(bytes, faceDoc with
            {
                Events = [.. faceDoc.Events.Select(x => x.Key == "t6" ? x with { Duration = duration } : x)],
            }, pant)).Find(6)!;
        }
        var shortened = Resized(Panting(600), 198);
        var lengthened = TimelineConvert.Apply(Panting(600), TimelineConvert.Read(TmbFile.Parse(Panting(600))) is var whole
            ? whole with { Events = [.. whole.Events.Select(x => x.Key == "t6" ? x with { Duration = 198 } : x)] } : null!, pant);
        check(shortened.Int32(12) == 198 && shortened.Single(24) == 0 && shortened.Single(28) == 198 &&
              Resized(lengthened, 600).Single(28) == 600 && Resized(Panting(1200), 900).Single(28) == 450,
            "a moving face made shorter plays at its own speed to its end and gets its whole range back made longer; a slowed one keeps its speed");

        // Speed: read from the range over the length, saved as the range the event plays at it.
        var halfDoc = TimelineConvert.Read(TmbFile.Parse(Panting(1200)));
        TmbFile.Entry Paced(byte[] bytes, int percent)
        {
            var faceDoc = TimelineConvert.Read(TmbFile.Parse(bytes));
            return TmbFile.Parse(TimelineConvert.Apply(bytes, faceDoc with
            {
                Events = [.. faceDoc.Events.Select(x => x.Key == "t6" ? TimelineEdits.WithSpeed(x, percent) : x)],
            }, pant)).Find(6)!;
        }
        check(halfDoc.Events.Single(x => x.Key == "t6").Speed == .5f && TimelineConvert.Read(TmbFile.Parse(Panting(600))).Events.Single(x => x.Key == "t6").Speed == null &&
              TimelineConvert.Read(TmbFile.Parse(Panting(198))).Events.Single(x => x.Key == "t6").Speed is > 3f,
            "a face's speed is its range over its length, none at its own speed");
        // A face squeezed onto 198 frames reads at a rounded 303%; set back to 100%, or made longer, it still follows its speed.
        check(Paced(Panting(198), 100) is { } normal && normal.Int32(12) == 198 && normal.Single(28) == 198 && Resized(Panting(198), 99).Single(28) is > 299.9f and < 300.1f,
            "a face whose read speed was rounded takes a new speed or length");
        var squeezed = TimelineConvert.Read(TmbFile.Parse(Panting(198)));
        var copied = TmbFile.Parse(TimelineConvert.Apply(Panting(198), squeezed with
        {
            Events = squeezed.Events.Add(TimelineEdits.WithSpeed(squeezed.Events.Single(x => x.Key == "t6"), 100) with { Key = "n1", CloneOf = "t6" }),
            NextKey = 2,
        }, pant)).Entries.Where(x => x.Magic == "C010").ToArray();
        check(copied.Length == 2 && copied.Count(x => x.Single(28) == 198) == 1 && copied.Count(x => x.Single(28) == 600) == 1,
            "a pasted copy of a face takes its own speed");
        check(Paced(Panting(600), 50) is { } half && half.Int32(12) == 600 && half.Single(28) == 300 &&
              Paced(Panting(1200), 100).Single(28) == 600 && Paced(Panting(600), 200).Single(28) == 600,
            "a face at half speed plays half its motion over its event; one that would run past its end plays all of it over the event");
        var moving = TimelineConvert.Read(TmbFile.Parse(Panting(600))).Events.Single(x => x.Key == "t6");
        check(TimelineEdits.TakesSpeed(moving, pant) && !TimelineEdits.TakesSpeed(moving, null) &&
              !TimelineEdits.TakesSpeed(moving with { Values = moving.Values.SetItem(TmbEntrySchema.TimeControlField, 0) }, pant) &&
              !TimelineEdits.TakesSpeed(moving with { Duration = TimelineDocument.KeptDuration }, pant) &&
              TimelineEdits.SpeedPercent(TimelineEdits.WithSpeed(moving, 50)) == 50 && TimelineEdits.WithSpeed(moving, 100).Speed == null &&
              TimelineEdits.WithSpeed(moving, 1).Speed == TimelineEdits.MinSpeed / 100f && TimelineEdits.WithSpeed(moving, 9000).Speed == TimelineEdits.MaxSpeed / 100f,
            "only a timed moving face that isn't kept has a speed, in whole percent, 100 storing none");
        var bare6 = new Tmb().Head(1200, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 1200).Build();
        var bareFaceDoc = TimelineConvert.Read(TmbFile.Parse(bare6));
        var placed = TimelineTemplates.Create(new(TimelineAddKind.Expression, 0, "cfxf_pant", 198)).Single() with { Key = "n1" };
        var addedFace = TmbFile.Parse(TimelineConvert.Apply(bare6, bareFaceDoc with { Events = bareFaceDoc.Events.Add(placed), NextKey = 2 }, pant))
            .Entries.Single(x => x.Magic == "C010" && x.Text == "cfxf_pant");
        check(addedFace.Int32(12) == 198 && (addedFace.Int32(20) & 1) == 1 && addedFace.Single(24) == 0 && addedFace.Single(28) == 198,
            "an added moving face shorter than its own length plays at its own speed up to its end");
        var slowPlaced = TimelineConvert.Apply(bare6, bareFaceDoc with { Events = bareFaceDoc.Events.Add(TimelineEdits.WithSpeed(placed, 50)), NextKey = 2 }, pant);
        check(TmbFile.Parse(slowPlaced).Entries.Single(x => x.Magic == "C010" && x.Text == "cfxf_pant").Single(28) == 99,
            "an added face at half speed plays half as many of its frames as its event has");

        // Removing the effect drops its track; the sound's track stays for its condition. Ids close up
        // and the push follows its curve to its new id.
        var removed = TimelineConvert.Apply(original, doc with { Events = doc.Events.RemoveAll(x => x.Key is "t10" or "t12") });
        var expected = new Tmb().Head(100, "emot/laugh", 2).Actor(2, 3, 4, 5, 6, 7)
            .Track(3, 8).Track(4).Extra(20, Lua).Track(5, 9).Track(6, 10).Track(7, 11)
            .Motion(8, 100).Face(9, 5, 40, 0x08000000, 40, "cfxf_laugh").Push(10, 12).Face(11, 50, 20, 1, 1, "cfxl_lip_nor1").Curve(12).Build();
        check(removed.AsSpan().SequenceEqual(expected), "deleting events renumbers ids canonically and remaps the curve id");

        var sound = TimelineTemplates.Create(new(TimelineAddKind.Sound, 40, "sound/test/se.scd")).Single() with { Key = "n1" };
        var added = TimelineConvert.Apply(original, doc with { Events = doc.Events.Add(sound), NextKey = 2 });
        expected = new Tmb().Head(100, "emot/laugh", 2).Actor(2, 3, 4, 5, 6, 7, 8, 9)
            .Track(3, 10).Track(4, 11).Extra(20, Lua).Track(5, 12).Track(6, 13).Track(7, 14).Track(8, 15).Track(9, 16)
            .Motion(10, 100).Sound(11, 10).Face(12, 5, 40, 0x08000000, 40, "cfxf_laugh").Effect(13).Push(14, 17)
            .Face(15, 50, 20, 1, 1, "cfxl_lip_nor1").Sound(16, 40).Curve(17).Build();
        check(added.AsSpan().SequenceEqual(expected), "an added sound gets a track and entry where VFXEditor puts them, before the curve, which is remapped");

        var bare = Sample(null);
        var bareDoc = TimelineConvert.Read(TmbFile.Parse(bare));
        check(TimelineConvert.Apply(original, doc with { FacePack = null }).AsSpan().SequenceEqual(bare) &&
              TimelineConvert.Apply(bare, bareDoc with { FacePack = "emot/laugh" }).AsSpan().SequenceEqual(original),
            "clearing the face pack removes the TMPP and setting one inserts it right after the header");

        reject(() => TimelineConvert.Apply(original, doc with { Events = doc.Events.RemoveAll(x => x.Key == "t13") }), "a gameplay entry cannot be deleted");
        reject(() => TimelineConvert.Apply(original, With("t9", x => x with { Path = "cbem_other" })), "the clip's own motion cannot be renamed");
        reject(() => TimelineConvert.Apply(original, With("t11", x => x with { Path = "cbem_other" })), "a face cannot become a body motion");
        reject(() => TimelineConvert.Apply(original, With("t12", x => x with { Values = x.Values.SetItem("Visibility", 7) })), "a choice outside its options is refused");
        reject(() => TimelineConvert.Apply(original, With("t10", x => x with { Values = x.Values.Remove("BindId") })), "an event missing a field is refused");
        reject(() => TimelineConvert.Apply(original, With("t10", x => x with { Duration = 5 })), "a kind without a length cannot be given one");
        reject(() => TimelineConvert.Apply(original, With("t10", x => x with { Start = -1 })), "a negative start is refused");
        reject(() => TimelineConvert.Apply(original, With("t10", x => x with { Key = "t99" })), "an event the timeline does not have is refused");
        reject(() => TimelineConvert.Apply(original, doc with { Events = doc.Events.Add(doc.Events[1]) }), "two events with one key are refused");
        reject(() => TimelineConvert.Apply(original, doc with { Events = doc.Events.Add(e["t13"] with { Key = "n1" }) }), "a gameplay entry cannot be added");
        // Only length scaling moves a gameplay entry: back at the loaded length it is where it was loaded.
        check(TimelineConvert.Apply(original, With("t13", x => x with { Start = 31 })) == original,
            "a gameplay entry stays put while the length stays");
        reject(() => TimelineConvert.Apply(original, doc with { Length = 1 }), "a length below the minimum is refused");
        reject(() => TimelineConvert.Apply(original, doc with { HeaderLength = 90 }), "a document of another timeline is refused");
        reject(() => TimelineConvert.Apply(original, doc with { SourceLength = 99 }),
            "a document loaded with a motion length its timeline would not take is refused");
        reject(() => TimelineConvert.Apply(original, doc with { FacePack = "a b" }), "an unsafe face pack is refused");

        // A Movable entry (animation blending) moves and goes away, and only takes a new length from a scaled timeline.
        var blend = new Tmb().Head(30, null, 2).Actor(2, 3).Track(3, 4).Item("C088", 0x14, 4, 5).I32(12, 17).Build();
        var blendDoc = TimelineConvert.Read(TmbFile.Parse(blend));
        var blending = blendDoc.Events.Single();
        check(blending is { Access: TimelineAccess.Movable, Resizable: false, Duration: 17 } &&
              TmbFile.Parse(TimelineConvert.Apply(blend, blendDoc with { Events = [blending with { Start = 7 }] })).Find(4)!.Time == 7 &&
              TmbFile.Parse(TimelineConvert.Apply(blend, blendDoc with { Length = 45, Events = [blending with { Start = 8, Duration = 26 }] }))
                  .Find(4) is { Time: 8 } scaledBlend && scaledBlend.Int32(12) == 26 &&
              TmbFile.Parse(TimelineConvert.Apply(blend, blendDoc with { Events = [] })).Entries.IsEmpty,
            "a movable entry moves, is deleted, and scales with the timeline's length");
        check(TimelineConvert.Apply(blend, blendDoc with { Events = [blending with { Duration = 20 }] }) == blend,
            "a movable entry keeps its length while the timeline's length stays");

        // A float a file left as NaN reads back as NaN and is not an edit.
        var nan = Patch(original, b => BitConverter.GetBytes(float.NaN).CopyTo(b, b.AsSpan().IndexOf(BitConverter.GetBytes(0.5f))));
        var nanDoc = TimelineConvert.Read(TmbFile.Parse(nan));
        var nanSound = nanDoc.Events.Single(x => x.Key == "t10");
        check(double.IsNaN(nanDoc.Events.Single(x => x.Key == "t12").Values["Position.Y"]) && ReferenceEquals(TimelineConvert.Apply(nan, nanDoc), nan) &&
              TmbFile.Parse(TimelineConvert.Apply(nan, nanDoc with { Events = nanDoc.Events.Replace(nanSound, nanSound with { Start = 11 }) }))
                  .Find(12)!.Vector(48) is [0f, var y, 0f] && float.IsNaN(y),
            "an unchanged NaN field is kept and does not block other edits");
    }

    private static void Length(Action<bool, string> check, byte[] original)
    {
        // The editor scaled starts and lengths by 1.5; the clip's motion, the face's end frame and the
        // push's curve follow on their own, while the lip sync with time control keeps its 0 to 1 range.
        var doc = TimelineConvert.Read(TmbFile.Parse(original));
        var scaled = doc with
        {
            Length = 150,
            Events = [.. doc.Events.Select(x => x.Key switch
            {
                "t11" => x with { Start = 8, Duration = 60 },
                "t13" => x with { Start = 45, Duration = 12 },
                "t14" => x with { Start = 75, Duration = 30 },
                _ => x,
            })],
        };
        var output = TmbFile.Parse(TimelineConvert.Apply(original, scaled));
        var reread = TimelineConvert.Read(output);
        check(output.Length == 150 && output.Find(9)!.Int32(12) == 150 && reread.Events[0].Duration == 150 &&
              output.Find(11)!.Single(28) == 60 && output.Find(11)!.Time == 8 && output.Find(14)!.Single(28) == 1 &&
              output.Find(13) is { Time: 45 } push && push.Int32(12) == 12 && push.Int32(TmbFile.CurveIdOffset) == 15 &&
              output.CurveTimes(15).SequenceEqual([0f, 12f]),
            "a length change carries the body motion, the face end frame and the curve rows along");
        var shorter = TmbFile.Parse(TimelineConvert.Apply(original, doc with { Length = 80 }));
        check(shorter.Length == 80 && shorter.Find(9)!.Int32(12) == 80 && shorter.Find(11)!.Single(28) == 40 &&
              shorter.CurveTimes(15).SequenceEqual([0f, 8f]),
            "a length change without scaling moves nothing but the motion's length");
    }

    /// <summary>
    /// A mod's header length (TMDH) that isn't its motion's, like one dance mod's: a
    /// 455-frame motion under a header copied from a 30-frame walk, laid out for two loops. The
    /// document takes the motion's length, saving writes the timeline's length into the header, and
    /// a length change retimes the real motion.
    /// </summary>
    private static void HeaderLength(Action<bool, string> check, Action<Action, string> reject)
    {
        check(TimelineDocument.MotionFrames(455 / 30f) == 455 && TimelineDocument.MotionFrames(1 / 60f) == 1 &&
              TimelineDocument.MotionFrames(0) == null && TimelineDocument.MotionFrames(.01f) == null &&
              TimelineDocument.MotionFrames(-1) == null && TimelineDocument.MotionFrames(float.NaN) == null &&
              TimelineDocument.MotionFrames(1200) == null,
            "a motion's length in seconds becomes whole frames, or nothing when unknown or out of range");

        var dance = new Tmb().Head(30, null, 2).Actor(2, 3, 4, 5, 6).Track(3, 7).Track(4, 8, 9).Track(5, 10, 11).Track(6, 12)
            .Motion(7, 455).Sound(8, 0).Sound(9, 200).Face(10, 0, 55, 0, 55, "cfxf_bossy").Face(11, 455, 55, 0, 55, "cfxf_bossy")
            .Sound(12, 907).Build();
        var header = TimelineConvert.Read(TmbFile.Parse(dance));
        var doc = TimelineConvert.Read(TmbFile.Parse(dance), TimelineDocument.MotionFrames(455 / 30f));
        check(header is { Length: 30, SourceLength: 30, HeaderLength: 30 } &&
              doc is { Length: 455, SourceLength: 455, HeaderLength: 30, LengthChanged: false } &&
              doc.Events.Select(e => (e.Key, e.Start, e.Duration)).SequenceEqual(header.Events.Select(e => (e.Key, e.Start, e.Duration))),
            "a timeline takes its motion's length over a header that says otherwise, and the header's without one");
        check(TimelineConvert.Read(TmbFile.Parse(dance), 31) is { Length: 30, HeaderLength: 30 } &&
              TimelineConvert.Read(TmbFile.Parse(dance), 29).Length == 30 && TimelineConvert.Read(TmbFile.Parse(dance), 0).Length == 30,
            "a motion one frame off the header is the header's length counted differently, as in a few vanilla timelines");
        check(TimelineEdits.PastEnd(doc).Select(e => e.Key).SequenceEqual(["t11", "t12"]) && TimelineEdits.PastEnd(header).Length == 3,
            "only events past the motion's end count as past the end");

        check(TmbFile.Parse(TimelineConvert.Apply(dance, doc)) is { Length: 455 } fixedHeader && fixedHeader.Find(7)!.Int32(12) == 455,
            "saving fixes a header the motion disagrees with, even with nothing else changed");
        check(ReferenceEquals(TimelineConvert.Apply(dance, header), dance), "an unchanged document whose header agrees gives back the original bytes");
        var moved = TmbFile.Parse(TimelineConvert.Apply(dance, doc with
        {
            Events = [.. doc.Events.Select(e => e.Key == "t9" ? e with { Start = 210 } : e)],
        }));
        check(moved.Length == 455 && moved.Find(7)!.Int32(12) == 455 && moved.Find(9)!.Time == 210,
            "an edit that keeps the length writes the motion's length into the header");

        var doubled = TimelineEdits.SetLength(doc, 910, false, doc);
        var saved = TmbFile.Parse(TimelineConvert.Apply(dance, doubled));
        check(doubled.Events[0].Duration == 910 && saved.Find(7)!.Int32(12) == 910 && saved.Find(12)!.Time == 907 &&
              AnimationEditService.RetimeSeconds(doubled) is { } seconds && Math.Abs(seconds - 910 / 30f) < 1e-4 &&
              AnimationEditService.RetimeSeconds(doc) == null,
            "doubling the length makes the 15 s motion 30 s, not 2 s from the header's 1 s");
        check(saved.Length == 910 && doubled.SavedHeaderLength == 910,
            "a mod's own header length becomes the new length");
        check(TmbFile.Parse(TimelineConvert.Apply(dance, doc with { Length = 600 })) is { Length: 600 } longer && longer.Find(7)!.Int32(12) == 600,
            "the clip's motion entry follows a length change on its own");
        // A 2 s pose loop whose header and events run past the motion, as some mods lay them out.
        var pose = new Tmb().Head(369, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 60).Sound(6, 351).Build();
        var poseDoc = TimelineConvert.Read(TmbFile.Parse(pose), 60);
        check(poseDoc is { Length: 60, HeaderLength: 369 } &&
              TmbFile.Parse(TimelineConvert.Apply(pose, TimelineEdits.SetLength(poseDoc, 120, true, poseDoc))) is { Length: 120 } posed &&
              posed.Find(6)!.Time == 702 && posed.Find(5)!.Int32(12) == 120,
            "a header longer than its motion becomes the motion's new length; the events laid out past it scale with it");
        var empty = new Tmb().Head(0, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 60).Build();
        check(TimelineEdits.SetLength(TimelineConvert.Read(TmbFile.Parse(dance), 31), 50, false).SavedHeaderLength == 50 &&
              TimelineEdits.SetLength(TimelineConvert.Read(TmbFile.Parse(pose)), 400, false).SavedHeaderLength == 400 &&
              TimelineConvert.Read(TmbFile.Parse(empty), 60) is { Length: 60, HeaderLength: 0 } emptyDoc &&
              TmbFile.Parse(TimelineConvert.Apply(empty, emptyDoc with { Length = 90 })).Length == 90,
            "a header that matched the motion, said 0 or is the only length known becomes the new length");
        var back = TimelineEdits.SetLength(doubled, 455, false, doc);
        check(!back.LengthChanged && TmbFile.Parse(TimelineConvert.Apply(dance, back)) is { Length: 455 } backed && backed.Find(7)!.Int32(12) == 455,
            "going back to the motion's length leaves the motion as it was and fixes the header");

        var counted = new Tmb().Head(30, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 456).Build();
        var countedDoc = TimelineConvert.Read(TmbFile.Parse(counted), 455);
        check(countedDoc.Length == 455 && TimelineEdits.SetLength(countedDoc, 910, false, countedDoc).Events[0].Duration == 910 &&
              TmbFile.Parse(TimelineConvert.Apply(counted, countedDoc with { Length = 910 })) is { Length: 910 } stretched &&
              stretched.Find(4)!.Int32(12) == 910,
            "a motion entry one frame longer than its motion still lasts the whole clip");

        // A 195-frame idle under a 70-frame vanilla timeline whose header an earlier save fixed: its motion entry still
        // says 70, so the pose's face came back every 157 frames (its end) while the motion looped every 195.
        var idle = new Tmb().Head(195, null, 2).Actor(2, 3, 4).Track(3, 5).Track(4, 6).Motion(5, 70).Face(6, 32, 125, 1, 1, "cfxf_test").Build();
        var idleDoc = TimelineConvert.Read(TmbFile.Parse(idle), 195);
        var idleMoved = idleDoc with { Events = [.. idleDoc.Events.Select(e => e.Key == "t6" ? e with { Start = 40 } : e)] };
        check(idleDoc is { Length: 195, HeaderLength: 195 } &&
              TmbFile.Parse(TimelineConvert.Apply(idle, idleMoved, clipMotion: "cbem_test")) is { Length: 195 } idleSaved &&
              idleSaved.Find(5)!.Int32(12) == 195 && idleSaved.Find(6) is { Time: 40 } idleFace && idleFace.Int32(12) == 125 &&
              TimelineConvert.Read(idleSaved).Events.Single(e => e.Key == "t5").Duration == 195,
            "a save writes the clip's own motion entry at the clip's length when the header already agrees");
        var vanillaIdle = new Tmb().Head(70, null, 2).Actor(2, 3).Track(3, 4).Motion(4, 70).Build();
        check(TmbFile.Parse(TimelineConvert.Apply(vanillaIdle, TimelineConvert.Read(TmbFile.Parse(vanillaIdle), 195), clipMotion: "cbem_test"))
                  is { Length: 195 } swapped && swapped.Find(4)!.Int32(12) == 195,
            "a save fixes the header and the clip's own motion entry together");
        check(TmbFile.Parse(TimelineConvert.Apply(idle, idleMoved)).Find(5)!.Int32(12) == 70 &&
              TmbFile.Parse(TimelineConvert.Apply(idle, idleMoved, clipMotion: "cbem_other")).Find(5)!.Int32(12) == 70 &&
              TmbFile.Parse(TimelineConvert.Apply(counted, countedDoc, clipMotion: "cbem_test")).Find(4)!.Int32(12) == 456,
            "another clip's motion entry, or one a frame off the clip's length, stays as loaded");
        // Its face, from a mod's library whose length an earlier save didn't know, was stored with a pose's range.
        static (float From, float To, int Duration) Range(byte[] bytes) =>
            TmbFile.Parse(bytes).Find(6) is { } face ? (face.Single(24), face.Single(28), face.Int32(12)) : default;
        var faceFrames = new Dictionary<string, int> { ["cfxf_test"] = 120 };
        check(Range(TimelineConvert.Apply(idle, idleMoved, faceFrames)) == (0, 120, 125) && Range(TimelineConvert.Apply(idle, idleMoved)) == (0, 1, 125) &&
              Range(TimelineConvert.Apply(idle, idleMoved, new Dictionary<string, int> { ["cfxf_test"] = 2 })) == (0, 1, 125),
            "a save plays a clip's moving face whole over its length where a pose's range was stored, once its length is known");
        check(Range(TimelineConvert.Apply(idle, idleMoved with { Expression = true }, faceFrames)) == (0, 1, 125) &&
              Range(TimelineConvert.Apply(idle, TimelineEdits.Keep(idleDoc, "t6", true, faceFrames), faceFrames)) == (0, 1, -1),
            "an expression's own timeline and a kept face keep the range they have");
        reject(() => TimelineConvert.Apply(dance, doc with { HeaderLength = 455 }), "a document whose header length isn't the file's is refused");
    }

    private static void Templates(Action<bool, string> check, Action<Action, string> reject, byte[] original)
    {
        var sound = TimelineTemplates.Create(new(TimelineAddKind.Sound, 4, "sound/test/se.scd")).Single();
        var effect = TimelineTemplates.Create(new(TimelineAddKind.Effect, 4, "vfx/test/eff/test.avfx")).Single();
        var face = TimelineTemplates.Create(new(TimelineAddKind.Expression, 12, "cfxf_smile", 0, "smile")).Single();
        var lip = TimelineTemplates.Create(new(TimelineAddKind.LipSync, 20, "cfxl_lip_nor1")).Single();
        check(sound is { Key: "", Magic: "C063", Lane: TimelineLane.Sound, Duration: 0, Group: null, Access: TimelineAccess.Editable } &&
              sound.Values["Loop"] == 1 && sound.Values["PositionFlags"] == 1 &&
              effect is { Magic: "C012", Duration: 30, Resizable: true } && effect.Values["Visibility"] == 3 &&
              effect.Values["Bind1.Origin"] == 1 && effect.Values["Bind2.Origin"] == 2 && effect.Values["Scale.Z"] == 1 && effect.Values["Color.A"] == 1 &&
              face is { Magic: "C010", Lane: TimelineLane.Expression, Duration: 30 } && face.Values["TimeControl"] == 1 &&
              lip is { Magic: "C010", Lane: TimelineLane.LipSync, Duration: 40 } && lip.Values["TimeControl"] == 0,
            "templates make sounds, effects, faces and lip sync with vanilla defaults");

        var prop = TimelineTemplates.Create(new(TimelineAddKind.Prop, 10, "", 60, Prop: new TimelinePropModel(1926, 1, 1, 274)));
        var still = TimelineTemplates.Create(new(TimelineAddKind.Prop, 10, "", 0, Prop: new TimelinePropModel(1926, 1, 1, null)));
        check(prop.Select(x => x.Magic).SequenceEqual(["C173", "C198", "C031", "C094", "C094", "C094", "C094"]) &&
              prop.Select(x => x.Group).Distinct().Single() is { } group && still.Select(x => x.Group).Distinct().Single() != group &&
              prop[2].Start == 15 && prop[1].Duration == 60 && still.Select(x => x.Magic).SequenceEqual(["C173", "C198", "C094", "C094"]),
            "a prop is the sync effect and model, plus an animation behind a hide and fade-in, and a fade-out, sharing one group");

        var bare = Sample(null);
        var doc = TimelineConvert.Read(TmbFile.Parse(bare));
        IEnumerable<TimelineEvent> keyed = [.. prop, face, lip];
        var output = TmbFile.Parse(TimelineConvert.Apply(bare, doc with
        {
            FacePack = "smile", Events = doc.Events.AddRange(keyed.Select((x, i) => x with { Key = "n" + (i + 1) })), NextKey = 10,
        }));
        var added = output.Entries.Skip(6).SkipLast(1).ToList();
        check(output.FacePack == "smile" && output.Entries[^1].Magic == "TMFC" && output.Tracks.Length == 15 &&
              output.Entries.Single(x => x.Magic == "C117").Int32(TmbFile.CurveIdOffset) == output.Entries[^1].Id &&
              added.Select(x => x.Magic).SequenceEqual(["C173", "C198", "C031", "C094", "C094", "C094", "C094", "C010", "C010"]) &&
              added[0] is { Text: TimelineTemplates.SyncEffect, Time: 10 } && added[0].Int32(12) == 1 && added[0].Int16(26) == -1 &&
              added[0].Int32(28) == 1 && added[0].Int32(32) == 1 &&
              added[1].Int16(32) == 1926 && added[1].Int16(34) == 1 && added[1].Int32(36) == 1 && added[1].Int32(12) == 60 &&
              added[2] is { Time: 15 } && added[2].UInt16(20) == 274 && added[2].Int16(22) == 2 &&
              added[3].Block(28)!.SequenceEqual(SummonFilter) && added[3].Int32(12) == 5 && added[3].Single(24) == 0 &&
              added[4] is { Time: 15 } && added[4].Int32(12) == 7 && added[4].Single(24) == 1 &&
              added[5] is { Time: 65 } && added[5].Int32(12) == 5 && added[5].Single(20) == 1 && added[5].Single(24) == 0 &&
              added[6] is { Time: 70 } && added[6].Int32(12) == 1 && added[6].Single(24) == 0 && added[6].Block(28)!.SequenceEqual(SummonFilter) &&
              added[7] is { Text: "cfxf_smile", Time: 12 } && added[7].Int32(20) == 1 && added[7].Single(28) == 1 && added[7].Int32(12) == 30 &&
              added[8] is { Text: "cfxl_lip_nor1" } && added[8].Int32(20) == 0 && added[8].Single(28) == 40,
            "added props, faces and lip sync are written with their template bytes and the new face pack");
        var lanes = TimelineConvert.Read(output).Events.Skip(6).Select(x => x.Lane);
        check(lanes.SequenceEqual([TimelineLane.Effect, TimelineLane.Prop, TimelineLane.Prop, TimelineLane.Prop, TimelineLane.Prop,
                  TimelineLane.Prop, TimelineLane.Prop, TimelineLane.Expression, TimelineLane.LipSync]),
            "added entries read back on their lanes");

        // Given time control, an added lip plays its whole motion over its length, as a loaded one does (test 172).
        var stretchedLip = lip with { Key = "n1", Duration = 80, Values = lip.Values.SetItem(TmbEntrySchema.TimeControlField, 1) };
        var addedTimed = TmbFile.Parse(TimelineConvert.Apply(bare, doc with { Events = doc.Events.AddRange(new[] { stretchedLip, face with { Key = "n2" } }), NextKey = 3 },
            new Dictionary<string, int> { ["cfxl_lip_nor1"] = 40, ["cfxf_smile"] = 2 }));
        var addedUnknown = TmbFile.Parse(TimelineConvert.Apply(bare, doc with { Events = doc.Events.Add(stretchedLip), NextKey = 2 }));
        // Added entries come after the sample's own (which has a lip too).
        check(addedTimed.Entries.Last(x => x.Text == "cfxl_lip_nor1") is { } timedLip && timedLip.Int32(20) == 1 && timedLip.Int32(12) == 80 &&
              timedLip.Single(24) == 0 && timedLip.Single(28) == 40 &&
              addedTimed.Entries.Last(x => x.Text == "cfxf_smile") is { } pose && pose.Single(24) == 0 && pose.Single(28) == 1 &&
              addedUnknown.Entries.Last(x => x.Text == "cfxl_lip_nor1").Single(28) == 80,
            "an added lip given time control plays 0 to its own length over its length; unknown, 0 to its length; an added pose keeps 0 to 1");

        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Sound, 0, "vfx/test/eff/test.avfx")), "a sound needs an .scd path");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Effect, 0, "/vfx/x.avfx")), "an effect needs a game path");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Expression, 0, "cfxl_lip_nor1")), "lip sync is not an expression");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.LipSync, 0, "cfxf_smile")), "an expression is not lip sync");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Prop, 0, "")), "a prop needs a model");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Prop, 0, "", 0, Prop: new TimelinePropModel(0, 1, 1, null))), "model 0 is not a prop");
        reject(() => TimelineTemplates.Create(new(TimelineAddKind.Sound, -1, "sound/test/se.scd")), "a negative start is refused");
    }

    private static void Refusals(Action<bool, string> check, Action<Action, string> reject, byte[] original)
    {
        var sound = At(original, "C063");
        reject(() => TmbFile.Parse(Patch(original, b => "C999"u8.CopyTo(b.AsSpan(sound)))), "an unknown entry kind is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, sound + 4, 0x24))), "a known kind of the wrong size is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, sound + 20, 100000))), "a pointer past the timeline is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, sound + 20, -8))), "a pointer back into the entries is refused");
        reject(() => TmbFile.Parse(Patch(original, b => b[^1] = (byte)'x')), "an unterminated string is refused");
        reject(() => TmbFile.Parse(original[..^4]), "a timeline shorter than its size is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, 8, 99))), "an entry count past the timeline is refused");
        reject(() => TmbFile.Parse(Patch(original, b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(sound + 8), 9))), "two entries with one id are refused");
        reject(() => TmbFile.Parse(Patch(original, b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(At(original, "C009") + 8), 99))),
            "a track naming a missing entry is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, At(original, "C012") + 36, 0))), "a vector without values is refused");
        reject(() => TmbFile.Parse(Patch(original, b => "TMAL"u8.CopyTo(b.AsSpan(12)))), "a timeline must start with its header item");
        reject(() => TmbFile.Parse(Patch(original, b => "TMLX"u8.CopyTo(b))), "a timeline must start with TMLB");

        // Curves: the end pointer before the start, and row or group counts that don't match the data.
        var curve = At(original, "TMFC");
        var rows = curve + 12 + Read(original, curve + 12);
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, curve + 24, Read(original, curve + 12) - 4))), "curves ending before they start are refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, rows + 12, 3))).CurveTimes(15), "curve rows not matching the curve data are refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, rows + 12, -1))).CurveTimes(15), "a huge curve row count is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, curve + 16, 1000))).CurveTimes(15), "more curve groups than the data holds are refused");
        // Id lists and condition terms past their limit or past the timeline.
        var track = At(original, "TMTR");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, track + 16, 4097))), "an id list longer than 4096 is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, track + 16, 2000))), "an id list running past the timeline is refused");
        var condition = track + 0x18 + 8 + Read(original, track + 0x18 + 20);
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, condition + 4, 1025))), "a condition of more than 1024 terms is refused");
        reject(() => TmbFile.Parse(Patch(original, b => Int(b, condition + 4, 1000))), "a condition running past the timeline is refused");
        // Several entries pointing at one large range would each copy it.
        var blob = new Tmb().Head(30, null, 2).Actor(2, 3).Track(3).Item("TMFC", 0x20, 4).Extra(12, new byte[4000])
            .Item("TMFC", 0x20, 5).Item("TMFC", 0x20, 6).Build();
        byte[] Share(int count) => Patch(blob, b =>
        {
            var first = At(blob, "TMFC");
            var data = first + 3 * 0x20;
            for (var i = 0; i < 3; i++)
            {
                var at = first + i * 0x20;
                Int(b, at + 12, data - (at + 12));
                Int(b, at + 24, data + (i < count ? 4000 : 0) - (at + 12));
            }
        });
        check(TmbFile.Parse(Share(1)).Entries.Length == 3, "one entry pointing at a large range of data reads");
        reject(() => TmbFile.Parse(Share(2)), "entries sharing one large range of data are refused");
        // Tracks pointing at one long id list would each copy it too.
        var lists = new Tmb().Head(30, null, 2).Actor(2, 3, 4, 5).Track(3, [.. Enumerable.Repeat((short)9, 1000)]).Track(4).Track(5)
            .Sound(9, 0).Build();
        byte[] ShareList(int count) => Patch(lists, b =>
        {
            var first = At(lists, "TMTR");
            var list = first + 8 + Read(lists, first + 12);
            for (var i = 1; i <= count; i++)
            {
                var at = first + i * 0x18;
                Int(b, at + 12, list - (at + 8));
                Int(b, at + 16, 1000);
            }
        });
        check(TmbFile.Parse(ShareList(0)).Tracks.Sum(t => t.Entries.Length) == 1000, "one track with a long id list reads");
        reject(() => TmbFile.Parse(ShareList(2)), "tracks sharing one long id list are refused");
    }

    private static int Read(byte[] bytes, int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));

    private static void Pap(Action<bool, string> check, Action<Action, string> reject, byte[] sample)
    {
        var small = new Tmb().Head(10, "ab").Build();
        var other = new Tmb().Head(10, "abcd").Build();
        byte[] tail = [0xAA, 0xBB, 0xCC];
        (string, short)[] names = [("cbem_a", 0), ("cbem_b", 1), ("cbem_b", 1)];
        var bytes = BuildPap(names, [sample, small, other], false, tail);
        var pap = new AnimationPap(bytes);
        var footer = pap.TimelineOffset;
        var second = footer + sample.Length + (-sample.Length & 3);
        var third = second + small.Length + (-(second - footer + small.Length) & 3);
        check(footer % 4 == 3 && small.Length % 4 == 3 && pap.TimelineBytes(0).SequenceEqual(sample) &&
              pap.TimelineBytes(1).SequenceEqual(small) && pap.TimelineBytes(2).SequenceEqual(other) &&
              bytes.AsSpan(third, other.Length).SequenceEqual(other),
            "PAP timelines are found back to back, padded to 4 from an odd footer offset");
        check(pap.EntryIndex("cbem_a", 0) == 0, "a PAP entry is found by name and binding");
        reject(() => pap.EntryIndex("cbem_a", 1), "a PAP entry with another binding is not found");
        reject(() => pap.EntryIndex("cbem_b", 1), "an ambiguous PAP entry is refused");
        check(pap.WithTimeline(0, sample).AsSpan().SequenceEqual(bytes) && pap.WithTimeline(1, small).AsSpan().SequenceEqual(bytes),
            "writing a timeline back unchanged gives the same PAP");

        var longer = new Tmb().Head(10, "abcdefg").Build();
        var rebuilt = pap.WithTimeline(1, longer);
        var moved = second + longer.Length + (-(second - footer + longer.Length) & 3);
        var again = new AnimationPap(rebuilt);
        check(rebuilt.AsSpan(0, second).SequenceEqual(bytes.AsSpan(0, second)) && again.TimelineBytes(1).SequenceEqual(longer) &&
              again.TimelineBytes(2).SequenceEqual(other) && rebuilt.AsSpan(moved, other.Length).SequenceEqual(other) &&
              rebuilt.AsSpan(moved + other.Length).SequenceEqual(tail) && rebuilt.Length == moved + other.Length + tail.Length &&
              again.Havok.SequenceEqual(pap.Havok) && again.Entries.SequenceEqual(pap.Entries),
            "a replaced timeline moves the ones after it to their new padding and keeps the bytes after the last");
        var doc = TimelineConvert.Read(TmbFile.Parse(sample));
        var edited = TimelineConvert.Apply(sample, doc with { FacePack = null });
        var swapped = new AnimationPap(pap.WithTimeline(0, edited));
        check(swapped.TimelineBytes(0).SequenceEqual(edited) && swapped.TimelineBytes(1).SequenceEqual(small) &&
              swapped.TimelineBytes(2).SequenceEqual(other) && swapped.Havok.SequenceEqual(pap.Havok),
            "an edited first timeline swaps in and the others walk back");
        reject(() => pap.WithTimeline(3, small), "a PAP entry past the last is refused");
        reject(() => pap.WithTimeline(0, [1, 2, 3]), "a replacement that is not a timeline is refused");
        reject(() => pap.WithTimeline(0, Patch(small, b => Int(b, 4, small.Length + 4))), "a replacement whose size is wrong is refused");
        var absolute = new AnimationPap(BuildPap(names, [sample, small, other], true, tail));
        reject(() => absolute.TimelineBytes(1), "timelines padded from the file start instead of the footer are refused");
    }

    /// <summary>A PAP whose footer starts at an odd offset: 3 entries after the 26-byte header, 9 Havok bytes.</summary>
    internal static byte[] BuildPap((string Name, short Binding)[] entries, byte[][] timelines, bool absolute, byte[] tail)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("pap "u8);
        writer.Write(0x20001);
        writer.Write((short)entries.Length);
        writer.Write((short)0x0101);
        writer.Write((byte)0);
        writer.Write((byte)0);
        var offsets = stream.Position;
        writer.Write(0); writer.Write(0); writer.Write(0);
        var info = (int)stream.Position;
        foreach (var (name, binding) in entries)
        {
            var text = Encoding.ASCII.GetBytes(name);
            writer.Write(text); writer.Write(new byte[32 - text.Length]);
            writer.Write((short)7); writer.Write(binding); writer.Write(0);
        }
        var havok = (int)stream.Position;
        writer.Write(new byte[] { 0x57, 0xE0, 0xE0, 0x57, 1, 2, 3, 4, 5 });
        var footer = (int)stream.Position;
        for (var i = 0; i < timelines.Length; i++)
        {
            if (i > 0) writer.Write(new byte[((absolute ? 0 : footer) - (int)stream.Position) & 3]);
            writer.Write(timelines[i]);
        }
        writer.Write(tail);
        stream.Position = offsets;
        writer.Write(info); writer.Write(havok); writer.Write(footer);
        return stream.ToArray();
    }

    private static int At(byte[] bytes, string magic) => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(magic));

    private static byte[] Patch(byte[] bytes, Action<byte[]> change)
    {
        var copy = bytes.ToArray();
        change(copy);
        return copy;
    }

    private static void Int(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);

    private static byte[] Ints(params int[] values) => [.. values.SelectMany(v => BitConverter.GetBytes(v))];

    private static byte[] Floats(params float[] values) => [.. values.SelectMany(v => BitConverter.GetBytes(v))];

    /// <summary>
    /// Assembles a timeline the way VFXEditor writes one: items, then extra data, id lists and strings
    /// stored once, every pointer from its item + 8 (a TMFC's from + 12).
    /// </summary>
    internal sealed class Tmb
    {
        private readonly record struct Pointer(int Offset, int Region, byte[] Data, int Count, bool Curve);
        private readonly List<(byte[] Bytes, List<Pointer> Pointers)> items = [];
        private byte[] Last => items[^1].Bytes;

        public Tmb Head(int length, string? pack, params short[] actors)
        {
            Item("TMDH", 0x10, 1).I16(12, length).I16(14, 3);
            if (pack != null) Item("TMPP", 0x0C).Text(8, pack);
            return Item("TMAL", 0x10).Ids(8, actors);
        }

        public Tmb Actor(short id, params short[] tracks) => Item("TMAC", 0x1C, id).Ids(20, tracks);
        public Tmb Track(short id, params short[] entries) => Item("TMTR", 0x18, id).Ids(12, entries);
        public Tmb Motion(short id, int length, string motion = "cbem_test") => Item("C009", 0x18, id).I32(12, length).Text(20, motion);
        /// <summary>A sound as the template writes one: loop 1, index 0, 3D range, bind 0.</summary>
        public Tmb Sound(short id, int time) => Item("C063", 0x20, id, time).I32(12, 1).Text(20, "sound/test/se.scd").U8(28, 1);
        public Tmb Face(short id, int time, int duration, int flags, float end, string motion) =>
            Item("C010", 0x28, id, time).I32(12, duration).I32(20, flags).F32(28, end).Text(32, motion).I32(36, 380);
        public Tmb Effect(short id) => Item("C012", 0x48, id, 20).I32(12, 30).Text(20, "vfx/test/eff/test.avfx")
            .Bind(24, 1, 0, -1).Bind(28, 2, 0, -1).Vector(32, 1, 1, 1).Vector(40, 0, 0, 0).Vector(48, 0, 0.5f, 0)
            .Vector(56, 1, 1, 1, 1).I32(64, 3).I32(68, 5);
        public Tmb Push(short id, int curve) => Item("C117", 0x18, id, 30).I32(12, 8).I32(20, curve);
        /// <summary>One curve group of two rows at frames 0 and 8 (rows: u32, time, velocity, distance, two more floats).</summary>
        public Tmb Curve(short id) => Item("TMFC", 0x20, id).I32(16, 1)
            .Point(new(12, 0, [.. Ints(1, 0, 0, 2), .. Ints(1), .. Floats(0, 0.125f, 0, 0, 0), .. Ints(1), .. Floats(8, 0, 1, 0, 0)], -1, true));
        /// <summary>The sync effect every animated emote prop plays, as vanilla writes it: loop 1, bind -1, visibility 1, limit 1.</summary>
        public Tmb Sync(short id, int time = 0) =>
            Item("C173", 0x44, id, time).I32(12, 1).Text(20, TimelineTemplates.SyncEffect).I16(26, -1).I32(28, 1).I32(32, 1);
        /// <summary>A summoned model (C198) on summon slot 0 or 1.</summary>
        public Tmb Summon(short id, int time, int duration, int slot, int model) =>
            Item("C198", 0x28, id, time).I32(12, duration).U8(28, slot).I16(32, model).I16(34, 1).I32(36, 1);
        /// <summary>A summoned weapon (C043) given by its id, which vanilla marks with unk2 8.</summary>
        public Tmb Weapon(short id, int time, int duration, int weapon) =>
            Item("C043", 0x20, id, time).I32(12, duration).I32(20, 8).I16(24, weapon).I16(26, 1).I32(28, 1);
        /// <summary>A summon animation (C031): a weapon timeline row played on a target (2 summon 0, 3 summon 1).</summary>
        public Tmb Animation(short id, int time, int timeline, int target) => Item("C031", 0x18, id, time).I32(12, 1).I16(20, timeline).I16(22, target);
        /// <summary>A fade (C094) with a filter block on for <paramref name="flags"/> (8 the summon only, 15 everything); -1 for no block.</summary>
        public Tmb Fade(short id, int time, int frames, float from, float to, int flags = 8)
        {
            Item("C094", 0x20, id, time).I32(12, frames).F32(20, from).F32(24, to);
            return flags < 0 ? this : Extra(28, [.. Ints(1, flags), .. new byte[12]]);
        }
        /// <summary>A removed part (C187).</summary>
        public Tmb Part(short id, int time, int duration, int part) => Item("C187", 0x20, id, time).I32(12, duration).I32(20, part);
        /// <summary>A C014, C015, C174 or C175: +12 1, a state at +20 and the object it acts on at +24.</summary>
        public Tmb Control(string magic, short id, int time, int state, int target) =>
            Item(magic, TmbEntrySchema.Get(magic).Size, id, time).I32(12, 1).I32(20, state).I32(24, target);

        public Tmb Item(string magic, int size, int id = -1, int time = 0)
        {
            var bytes = new byte[size];
            Encoding.ASCII.GetBytes(magic).CopyTo(bytes, 0);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), size);
            if (id >= 0)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(8), (short)id);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(10), (short)time);
            }
            items.Add((bytes, []));
            return this;
        }

        public Tmb I32(int at, int value) { BinaryPrimitives.WriteInt32LittleEndian(Last.AsSpan(at), value); return this; }
        public Tmb I16(int at, int value) { BinaryPrimitives.WriteInt16LittleEndian(Last.AsSpan(at), (short)value); return this; }
        public Tmb F32(int at, float value) { BinaryPrimitives.WriteSingleLittleEndian(Last.AsSpan(at), value); return this; }
        public Tmb U8(int at, int value) { Last[at] = (byte)value; return this; }
        /// <summary>A bind point: origin and type bytes, then the int16 point id.</summary>
        public Tmb Bind(int at, int origin, int type, int point) => U8(at, origin).U8(at + 1, type).I16(at + 2, point);
        public Tmb Text(int at, string text) => Point(new(at, 2, Encoding.ASCII.GetBytes(text), -1, false));
        public Tmb Ids(int at, params short[] ids) => Point(new(at, 1, [.. ids.SelectMany(i => BitConverter.GetBytes(i))], ids.Length, false));
        public Tmb Extra(int at, byte[] data) => Point(new(at, 0, data, -1, false));
        public Tmb Vector(int at, params float[] values) => Point(new(at, 0, Floats(values), values.Length, false));

        private Tmb Point(Pointer pointer)
        {
            items[^1].Pointers.Add(pointer);
            return this;
        }

        public byte[] Build()
        {
            var all = items.SelectMany(i => i.Pointers).ToList();
            var extraAt = 12 + items.Sum(i => i.Bytes.Length);
            var idsAt = extraAt + all.Where(p => p.Region == 0).Sum(p => p.Data.Length);
            var textAt = idsAt + all.Where(p => p.Region == 1).Sum(p => p.Data.Length);
            MemoryStream[] regions = [new(), new(), new()];
            var texts = new Dictionary<string, int>();
            var output = new MemoryStream();
            output.Write("TMLB"u8);
            output.Write(new byte[8]);
            foreach (var (bytes, pointers) in items)
            {
                var position = (int)output.Length;
                foreach (var p in pointers)
                {
                    int target;
                    if (p.Region < 2)
                    {
                        target = (p.Region == 0 ? extraAt : idsAt) + (int)regions[p.Region].Length;
                        regions[p.Region].Write(p.Data);
                    }
                    else
                    {
                        var text = Encoding.ASCII.GetString(p.Data);
                        if (!texts.TryGetValue(text, out var at))
                        {
                            texts[text] = at = (int)regions[2].Length;
                            regions[2].Write(p.Data);
                            regions[2].WriteByte(0);
                        }
                        target = textAt + at;
                    }
                    var value = target - position - (p.Curve ? 12 : 8);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(p.Offset), value);
                    if (p.Count >= 0) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(p.Offset + 4), p.Count);
                    if (p.Curve) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), value + p.Data.Length);
                }
                output.Write(bytes);
            }
            foreach (var region in regions) region.WriteTo(output);
            var result = output.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), items.Count);
            return result;
        }
    }
}
