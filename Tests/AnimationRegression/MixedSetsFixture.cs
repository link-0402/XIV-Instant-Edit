using System.Collections.Immutable;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Faces from several sets: each face and lip event from a set other than the timeline's remembers it, a timeline whose
/// faces come from more than one is mixed, and a save copies every non-resident face into the automatic library, a name
/// the library has for another motion going in as name_2, and plays them all from there.
/// </summary>
internal static class MixedSetsFixture
{
    private static readonly IReadOnlySet<string> Resident = new HashSet<string>(StringComparer.Ordinal) { "cfxf_blink", "cfxl_lip_nor1" };

    public static void Run(Action<bool, string> check)
    {
        Needs(check);
        Placing(check);
        Copies(check);
        Choosing(check);
        Autosave(check);
    }

    private static void Choosing(Action<bool, string> check)
    {
        InstantEditLibrary Library(string name, bool automatic = false) =>
            new(name, Path.Combine("mods", name), new FaceLibraryMarker(FaceLibraryMod.Version, name, FaceLibraryMod.PackName(name)!, automatic));
        var auto = Library("Instant Edit Expressions", true);
        var ring = Library("Ring Faces");
        string? NoProblem(string _) => null;
        bool Free(string _) => false;
        (FaceCopyTarget Target, bool Automatic)? Choose(ExpressionLibrarySetting? setting, IReadOnlyList<InstantEditLibrary> libraries,
            Func<string, string?>? problem = null, Func<string, bool>? taken = null)
        {
            try { return AnimationEditService.ChooseMixedLibrary(setting, libraries, problem ?? NoProblem, taken ?? Free); }
            catch (Exception e) when (e is IOException or InvalidDataException) { return null; }
        }

        check(Choose(null, [ring, auto]) is { Target.Library: var a, Automatic: true } && ReferenceEquals(a, auto) &&
              Choose(new ExpressionLibrarySetting(), [ring]) is { Target: { Library: null, NewName: "Instant Edit Expressions" }, Automatic: true } &&
              Choose(new ExpressionLibrarySetting(), [], taken: name => name == "Instant Edit Expressions") is
                  { Target.NewName: "Instant Edit Expressions 2", Automatic: true },
            "without a choice, faces go into the automatic library, else a new one under the first free name");
        check(Choose(new ExpressionLibrarySetting { ModDirectory = "ring faces", Name = "Ring Faces" }, [auto, ring]) is
                  { Target.Library: var r, Automatic: false } && ReferenceEquals(r, ring) &&
              Choose(new ExpressionLibrarySetting { ModDirectory = "Ring Faces", Name = "Ring Faces", New = true }, [ring]) is { Target.Library: var made } &&
              ReferenceEquals(made, ring),
            "a chosen library is used, also once a new one is made");
        check(Choose(new ExpressionLibrarySetting { ModDirectory = "Party Faces", Name = "Party Faces", New = true }, [auto]) is
                  { Target: { Library: null, NewName: "Party Faces" }, Automatic: false },
            "a new name makes a library that isn't the automatic one");
        check(Choose(new ExpressionLibrarySetting { ModDirectory = "Gone Faces", Name = "Gone Faces" }, [auto]) == null &&
              Choose(new ExpressionLibrarySetting { ModDirectory = "Party Faces", Name = "Party Faces", New = true }, [], taken: _ => true) == null &&
              Choose(new ExpressionLibrarySetting { ModDirectory = "Smile", Name = "Smile", New = true }, [], problem: _ => "The game already uses that name.") == null,
            "a chosen library that isn't installed, a taken folder or a refused name stops the save");
        check(FaceLibraryMod.LibraryName(null) == FaceLibraryMod.AutoLibraryName &&
              FaceLibraryMod.LibraryName(new ExpressionLibrarySetting()) == FaceLibraryMod.AutoLibraryName &&
              FaceLibraryMod.LibraryName(new ExpressionLibrarySetting { ModDirectory = "ring_dir", Name = "Ring Faces" }) == "Ring Faces" &&
              FaceLibraryMod.LibraryName(new ExpressionLibrarySetting { ModDirectory = "Ring Faces" }) == "Ring Faces",
            "texts name the chosen library, or the default one");
    }

    private static void Needs(Action<bool, string> check)
    {
        var one = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_wink", "SET/A"));
        check(MixedFaces.Needs(one, Resident) is { Known: true, Mixed: false, Faces: [{ Motion: "cfxf_grin", Set: "set/a" }, { Motion: "cfxf_wink", Set: "SET/A" }] },
            "faces from one set, named in any case, aren't mixed");

        var two = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_pout", "set/b"));
        check(MixedFaces.Needs(two, Resident) is { Known: true, Mixed: true, Faces: [{ Motion: "cfxf_grin", Set: "set/a" }, { Motion: "cfxf_pout", Set: "set/b" }] },
            "faces from two sets are mixed, and both are listed");

        var resident = Doc("set/a", Face("n1", "cfxf_blink", "set/b"), Lip("n2", "cfxl_lip_nor1", "set/b"), Face("n3", "cfxf_grin"));
        check(MixedFaces.Needs(resident, Resident) is { Mixed: false, Faces: [{ Motion: "cfxf_grin", Set: "set/a" }] },
            "resident faces and lips are never listed, nor count as a set");

        var lips = Doc("set/a", Face("n1", "cfxf_grin"), Lip("n2", "cfxl_lip_ah", "set/b"),
            new TimelineEvent("n3", "C063", TimelineLane.Sound, 0, 0, false, "sound/x.scd", TimelineAccess.Editable, null, false,
                ImmutableDictionary<string, double>.Empty, Pack: "set/c"));
        check(MixedFaces.Needs(lips, Resident) is { Mixed: true, Faces: [{ Motion: "cfxf_grin" }, { Motion: "cfxl_lip_ah", Set: "set/b" }] },
            "lip shapes count, other lanes don't");

        var twice = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_grin"), Face("n3", "cfxf_grin", "set/a"));
        check(MixedFaces.Needs(twice, Resident).Faces is [{ Motion: "cfxf_grin", Set: "set/a" }], "two events of one face are listed once");

        var both = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_grin", "set/b"));
        check(MixedFaces.Needs(both, Resident) is { Mixed: true, Faces: [{ Motion: "cfxf_grin", Set: "set/a" }, { Motion: "cfxf_grin", Set: "set/b" }] },
            "the same motion from two sets is listed for each");

        check(MixedFaces.Needs(two, null) is { Known: false, Mixed: false, Faces.Length: 0 }, "without the resident faces nothing is known yet");

        var lost = Doc(null, Face("n1", "cfxf_grin"), Face("n2", "cfxf_pout", "set/b"));
        check(MixedFaces.Needs(lost, Resident) is { Known: true, Mixed: false, Faces: [{ Motion: "cfxf_pout", Set: "set/b" }] },
            "a face in no set is left out, and isn't a set of its own");
        check(MixedFaces.Needs(new TimelineDocument(30, 30, null, default, 1), Resident) is { Known: true, Mixed: false, Faces.Length: 0 },
            "a timeline without events needs nothing");

        // Expressions to This mod also copies faces from one set when it is one of your Instant Edit libraries.
        var ownNeeds = MixedFaces.Needs(one, Resident);
        check(MixedFaces.OnlySet(ownNeeds) == "set/a" && MixedFaces.OnlySet(MixedFaces.Needs(two, Resident)) == null &&
              MixedFaces.OnlySet(MixedFaces.Needs(new TimelineDocument(30, 30, "set/a", default, 1), Resident)) == null,
            "only one set with faces is the only set");
        check(MixedFaces.Copies(ownNeeds, intoMod: true, ownLibrary: true), "into this mod, faces from one of your libraries are copied");
        check(!MixedFaces.Copies(ownNeeds, intoMod: true, ownLibrary: false), "into this mod, faces from a game set or another mod's set aren't");
        check(!MixedFaces.Copies(ownNeeds, intoMod: false, ownLibrary: true), "into the library, faces from one of your libraries stay as they are");
        var twoNeeds = MixedFaces.Needs(two, Resident);
        check(MixedFaces.Copies(twoNeeds, true, false) && MixedFaces.Copies(twoNeeds, false, false), "faces from two sets are copied either way");
        check(!MixedFaces.Copies(MixedFaces.Needs(new TimelineDocument(30, 30, "set/a", default, 1), Resident), true, true) &&
              !MixedFaces.Copies(MixedFaces.Needs(one, null), true, true),
            "no faces, or faces not known yet, copy nothing");

        // Created events carry the request's set, faces and lips only.
        var face = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Expression, 0, "cfxf_grin", Pack: "emot/laugh"));
        var lip = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.LipSync, 0, "cfxl_lip_ah", Pack: "emot/laugh"));
        var plain = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Expression, 0, "cfxf_grin"));
        var sound = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Sound, 0, "sound/x.scd", Pack: "emot/laugh"));
        check(face is [{ Pack: "emot/laugh" }] && lip is [{ Pack: "emot/laugh" }] && plain is [{ Pack: null }] && sound is [{ Pack: null }],
            "an added face or lip remembers its set, sounds don't");

        var placed = Face("n1", "cfxf_grin", "set/a");
        check(!TimelineEdits.Same(placed, placed with { Pack = "set/b" }) && !TimelineEdits.Same(placed, placed with { Pack = null }) &&
              TimelineEdits.Same(placed, placed with { Values = placed.Values.ToImmutableDictionary() }),
            "events from different sets aren't the same");
    }

    private static void Placing(Action<bool, string> check)
    {
        var grin = Doc("set/a", Face("n1", "cfxf_grin"));
        var pout = Face("", "cfxf_pout", "set/b");
        var mixed = TimelineEdits.Add(grin, [pout], "set/b", out var error, Resident);
        check(error == null && mixed.FacePack == "set/a" && mixed.Events is [{ Pack: null }, { Path: "cfxf_pout", Pack: "set/b" }] &&
              TimelineEdits.FromOtherPack(mixed, mixed.Events[1], Resident) && !TimelineEdits.FromOtherPack(mixed, mixed.Events[0], Resident) &&
              TimelineEdits.PackOf(mixed, mixed.Events[1], Resident) == "set/b" && TimelineEdits.PackOf(mixed, mixed.Events[0], Resident) == "set/a",
            "a face from another set goes in beside the timeline's and keeps its set");
        var same = TimelineEdits.Add(grin, [Face("", "cfxf_wink", "SET/A")], "SET/A", out _, Resident);
        check(same.Events[^1].Pack == null && same.FacePack == "set/a", "a face from the timeline's own set names none");
        var blink = TimelineEdits.Add(grin, [Face("", "cfxf_blink")], "set/b", out _, Resident);
        check(blink.Events[^1].Pack == null, "a resident face never names a set");

        var gone = TimelineEdits.Delete(mixed, ["n1"]);
        var settled = TimelineEdits.ReleasePack(mixed, gone, Resident);
        check(settled.FacePack == "set/b" && settled.Events is [{ Path: "cfxf_pout", Pack: null }],
            "once the timeline's own set has no face left, the other set becomes the timeline's");
        check(ReferenceEquals(TimelineEdits.SettlePacks(mixed, Resident), mixed) && ReferenceEquals(TimelineEdits.SettlePacks(grin, Resident), grin),
            "settled sets give the same document back");
        var switched = TimelineEdits.SwitchPack(mixed, "set/c");
        check(switched.FacePack == "set/c" && switched.Events.All(ev => ev.Pack == null), "a switch to a set with every face drops the faces' own sets");

        var faces = new MixedFaceNeeds(true, true, [new("cfxf_grin", "set/a"), new("cfxf_grin", "set/b")]);
        var both = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_grin", "SET/B"), Face("n3", "cfxf_blink"));
        var into = MixedFaces.Into(both, "instant_edit_expressions",
            new Dictionary<(string, string), string> { [("cfxf_grin", "set/a")] = "cfxf_grin", [("cfxf_grin", "set/b")] = "cfxf_grin_2" }, Resident);
        check(faces.Faces.Length == 2 && into.FacePack == "instant_edit_expressions" &&
              into.Events is [{ Path: "cfxf_grin", Pack: null }, { Path: "cfxf_grin_2", Pack: null }, { Path: "cfxf_blink" }] &&
              !MixedFaces.Needs(into, Resident).Mixed,
            "after the copy every face plays from the library under its name there");
    }

    private static void Copies(Action<bool, string> check)
    {
        byte[] pap = [1];
        FaceCopyEntry Entry(string name, int index, string print) => new(name, index, print, pap);
        FaceCopy Copy(string name, string print) => new(Entry(name, 0, print), name);

        var library = new[] { Entry("cfxf_grin", 0, "A") };
        var plan = FaceLibraryCopy.PlanRenaming(library, [Copy("cfxf_grin", "A"), Copy("cfxf_grin", "B"), Copy("cfxf_pout", "C"), Copy("cfxl_lip_ah", "A")], Resident);
        check(plan.Names.SequenceEqual(["cfxf_grin", "cfxf_grin_2", "cfxf_pout", "cfxl_lip_ah"]) &&
              plan.Added.SequenceEqual(["cfxf_grin_2", "cfxf_pout", "cfxl_lip_ah"]) && plan.Already.SequenceEqual(["cfxf_grin"]) &&
              plan.Build is { Count: 4 } build && build.Select(b => b.Name).SequenceEqual(["cfxf_grin", "cfxf_grin_2", "cfxf_pout", "cfxl_lip_ah"]),
            "the same motion is used from the library, another one under a taken name goes in as name_2, kinds don't match each other");

        var again = FaceLibraryCopy.PlanRenaming([Entry("cfxf_grin", 0, "A"), Entry("cfxf_grin_2", 1, "B")], [Copy("cfxf_grin", "B")], Resident);
        check(again is { Build: null, Added.Length: 0 } && again.Names.SequenceEqual(["cfxf_grin_2"]) && again.Already.SequenceEqual(["cfxf_grin_2"]),
            "a face copied in under another name before is found there again");

        var twins = FaceLibraryCopy.PlanRenaming([], [Copy("cfxf_grin", "A"), Copy("cfxf_grin", "B"), Copy("cfxf_grin", "A")], Resident);
        check(twins.Names.SequenceEqual(["cfxf_grin", "cfxf_grin_2", "cfxf_grin"]) && twins.Build is { Count: 2 },
            "two copies of one name with different motions both go in, the same one once");

        var refused = false;
        try { FaceLibraryCopy.PlanRenaming([], [Copy("cfxf_blink", "A")], Resident); }
        catch (InvalidDataException) { refused = true; }
        check(refused, "a resident face is never copied");

        check(FaceLibraryMod.FreeName("cfxf_smile", new HashSet<string>()) == "cfxf_smile" &&
              FaceLibraryMod.FreeName("cfxf_smile", new HashSet<string> { "cfxf_smile" }) == "cfxf_smile_2" &&
              FaceLibraryMod.FreeName("cfxf_smile", new HashSet<string> { "cfxf_smile", "cfxf_smile_2", "cfxf_smile_3" }) == "cfxf_smile_4" &&
              FaceLibraryMod.FreeName("cfxl_lip_ah", new HashSet<string> { "cfxl_lip_ah" }) == "cfxl_lip_ah_2",
            "a taken name gets the first free _2, _3 suffix");
        var at31 = "cfxf_" + new string('s', 26);
        check(FaceLibraryMod.FreeName(at31, new HashSet<string> { at31 }) == "cfxf_" + new string('s', 24) + "_2",
            "a free name at the byte limit shortens the stem to fit its suffix");
        var wide = "cfxf_" + new string('é', 13);
        check(FaceLibraryMod.FreeName(wide, new HashSet<string> { wide }) is var free && free == "cfxf_" + new string('é', 12) + "_2" &&
              System.Text.Encoding.UTF8.GetByteCount(free) <= 31,
            "free names count bytes, not characters");

        var dir = Path.Combine(Path.GetTempPath(), "ie-mixed-marker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, FaceLibraryMod.MarkerFile),
                FaceLibraryMod.Serialize(new FaceLibraryMarker(FaceLibraryMod.Version, FaceLibraryMod.AutoLibraryName, "instant_edit_expressions", true)));
            check(FaceLibraryMod.TryRead(dir, out var auto) && auto.Automatic && auto.Pack == "instant_edit_expressions",
                "the automatic library's marker says so");
            check(FaceLibraryMod.PlaysAs(dir, "Instant_Edit_Expressions") && !FaceLibraryMod.PlaysAs(dir, "ring_faces") &&
                  !FaceLibraryMod.PlaysAs(null, "instant_edit_expressions") && !FaceLibraryMod.PlaysAs(Path.Combine(dir, "none"), "instant_edit_expressions"),
                "a library plays as its marker's pack, in any case; another pack, no mod or a mod without a marker isn't one of your libraries");
            File.WriteAllText(Path.Combine(dir, FaceLibraryMod.MarkerFile), """{ "Version": 1, "Name": "Ring Faces", "Pack": "ring_faces" }""");
            check(FaceLibraryMod.TryRead(dir, out var older) && !older.Automatic, "a marker written before is no automatic library");
        }
        finally { Directory.Delete(dir, recursive: true); }
        check(FaceLibraryMod.PackName(FaceLibraryMod.AutoLibraryName) == "instant_edit_expressions", "the automatic library plays as instant_edit_expressions");
    }

    private static void Autosave(Action<bool, string> check)
    {
        var both = Doc("set/a", Face("n1", "cfxf_grin"), Face("n2", "cfxf_grin", "set/b"));
        var dir = Path.Combine(Path.GetTempPath(), "ie-mixed-sets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AnimationJournalStore(dir);
            store.SaveAutosave(Snapshot(both));
            var back = store.LoadAutosave()!.Restored;
            check(back.Events is [{ Pack: null }, { Pack: "set/b" }] && MixedFaces.Needs(back, Resident).Mixed,
                "kept edits keep each event's set");

            // An autosave written before events had a set.
            var file = Path.Combine(dir, "AnimationEdits", "timeline-autosave.json");
            var older = JsonNode.Parse(File.ReadAllText(file))!;
            foreach (var name in new[] { "Document", "Restored" })
                if (older[name]?["Events"] is JsonArray events)
                    foreach (var ev in events)
                        if (ev is JsonObject item)
                            item.Remove("Pack");
            check(!older.ToJsonString().Contains("\"Pack\"", StringComparison.Ordinal), "the older autosave has no Pack entries");
            File.WriteAllText(file, older.ToJsonString());
            var olderBack = store.LoadAutosave()!.Restored;
            check(olderBack.Events is [{ Pack: null, Path: "cfxf_grin" }, { Pack: null, Path: "cfxf_grin" }] && olderBack.FacePack == "set/a",
                "an autosave without sets loads with none");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    internal static TimelineDocument Doc(string? pack, params TimelineEvent[] events) => new(90, 90, pack, [.. events], events.Length + 1);

    internal static TimelineEvent Face(string key, string motion, string? pack = null) =>
        new(key, "C010", TimelineLane.Expression, 0, 30, true, motion, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add(TmbEntrySchema.TimeControlField, 1), Pack: pack);

    internal static TimelineEvent Lip(string key, string motion, string? pack = null) =>
        new(key, "C010", TimelineLane.LipSync, 0, 40, true, motion, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add(TmbEntrySchema.TimeControlField, 0), Pack: pack);

    private static TimelineAutosave Snapshot(TimelineDocument doc)
    {
        const string pap = "chara/human/c0801/animation/a0001/bt_common/emote/dance.pap";
        var clip = new AnimationClip(pap, "loop", 0, 0, 42, "chara/test.sklb");
        var capture = new AnimationCapture("cap", 1, 1, Guid.NewGuid(), "Test", "Dance", clip, clip, [clip.GamePath],
            [new AnimationResource(clip.GamePath, "dance.pap", "hash")], DateTime.UtcNow, true);
        return new TimelineAutosave(capture, false, "file", null, doc, [], [], DateTime.UtcNow, TimelineAutosave.PlacesFormat);
    }
}
