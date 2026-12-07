using System.Collections.Immutable;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The game prop slots a gear model that bends rides on: the shipped list, the stable start of the search, the walk
/// past busy and clashing slots, and the busy and clash rules.
/// </summary>
internal static class GearPropSlotsFixture
{
    public static void Run(Action<bool, string> check)
    {
        try { Slots(check); }
        catch (Exception ex) { check(false, $"gear prop slots: {ex.GetType().Name}: {ex.Message}"); }
        try { Rows(check); }
        catch (Exception ex) { check(false, $"gear prop rows: {ex.GetType().Name}: {ex.Message}"); }
        try { Bones(check); }
        catch (Exception ex) { check(false, $"gear prop bones: {ex.GetType().Name}: {ex.Message}"); }
        try { Imc(check); }
        catch (Exception ex) { check(false, $"gear prop imc: {ex.GetType().Name}: {ex.Message}"); }
        try { Tmlb(check); }
        catch (Exception ex) { check(false, $"gear prop timeline: {ex.GetType().Name}: {ex.Message}"); }
        try { Picks(check); }
        catch (Exception ex) { check(false, $"gear prop picks: {ex.GetType().Name}: {ex.Message}"); }
        try { Whole(check); }
        catch (Exception ex) { check(false, $"gear prop whole clip: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// A slot prop lasts the whole clip from frame 0 in every build, as vanilla loops hold theirs (seen in game 2026-11-21: one starting
    /// at 1 or ending a frame short is gone after the first pass); in a loop its fades go. Ordinary props stay as they are.
    /// </summary>
    private static void Whole(Action<bool, string> check)
    {
        static byte[] Clip(int header) => new TmbFileFixture.Tmb().Head(header, null, 2).Actor(2, 3).Track(3, 9).Motion(9, header).Build();
        static TimelineDocument With(TimelineDocument doc, ImmutableArray<TimelineEvent> made) =>
            doc with { Events = [.. doc.Events, .. made.Select((e, i) => e with { Key = "n" + (doc.NextKey + i) })], NextKey = doc.NextKey + made.Length };
        static TmbFile.Entry Summon(TmbFile file) => file.Entries.Single(e => e.Magic == "C198");

        var source = SlotSource("ring mod", RingModel);
        var bytes = Clip(60);
        var loaded = TimelineConvert.Read(TmbFile.Parse(bytes));
        // What the picker asks for: the prop from PropStart to the clip's end.
        var made = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, TimelineTemplates.PropStart, "", loaded.Length - TimelineTemplates.PropStart,
            Prop: GearPropRows.PropModel(source, 801), ClipLength: loaded.Length));
        check(made.Single(e => e.Magic == "C198") is { Start: 0, Duration: 60 } && made.Single(e => e.Magic == "C173").Start == 0 &&
              made.Single(e => e.Magic == "C031").Start == TimelineTemplates.AnimationDelay,
            "a slot prop from the picker starts on 0 and lasts the clip, its animation 5 frames in");
        check(made.Where(e => e.Magic == "C094").Select(e => (e.Start, e.Duration)).SequenceEqual([(0, 5), (5, 7)]),
            "a slot prop gets the hide and fade-in vanilla one-shots open with, and no fade-out");
        var doc = With(loaded, made);

        var saved = TmbFile.Parse(TimelineConvert.Apply(bytes, GearPropRows.Whole(doc, true)));
        check(Summon(saved) is { Time: 0 } summon && summon.Int32(12) == saved.Length && saved.Length == 60,
            "a loop's slot prop is written from frame 0 for the header's length");
        check(saved.Entries.All(e => e.Magic != "C094") && saved.Entries.Single(e => e.Magic == "C173").Time == 0 &&
              saved.Entries.Single(e => e.Magic == "C031").Time == TimelineTemplates.AnimationDelay,
            "in a loop the slot prop keeps no fades, as vanilla loops (sp65_loop, sp72_loop) hold none");
        var once = TimelineConvert.Read(TmbFile.Parse(TimelineConvert.Apply(bytes, GearPropRows.Whole(doc, false))));
        check(once.Events.Single(e => e.Magic == "C198") is { Start: 0, Duration: 60 } && once.Events.Count(e => e.Magic == "C094") == 2,
            "outside a loop the slot prop keeps its hide and fade-in");

        var key = doc.Events.Single(e => e.Magic == "C198").Key;
        var group = doc.Events.Single(e => e.Magic == "C198").Group!;
        var shortened = TimelineEdits.ResizeGroup(doc, key, false, -20);
        var moved = TimelineEdits.Move(shortened, shortened.Events.Where(e => e.Group == group).Select(e => e.Key), 10);
        check(moved.Events.Single(e => e.Magic == "C198") is { Start: 10, Duration: 40 } && moved.Events.Single(e => e.Magic == "C031").Start == 15 &&
              moved.Events.Where(e => e.Magic == "C094").Select(e => e.Start).SequenceEqual([10, 15]),
            "the user can still shorten and move a slot prop in the editor, its parts with it");
        var pinned = TmbFile.Parse(TimelineConvert.Apply(bytes, GearPropRows.Whole(moved, true)));
        check(Summon(pinned) is { Time: 0 } dragged && dragged.Int32(12) == 60 && pinned.Entries.All(e => e.Magic != "C094") &&
              pinned.Entries.Single(e => e.Magic == "C173").Time == 0 && pinned.Entries.Single(e => e.Magic == "C031").Time == TimelineTemplates.AnimationDelay,
            "a shortened, moved slot prop is still written from frame 0 for the whole loop, without fades, its animation 5 frames in");
        var oneShot = TimelineConvert.Read(TmbFile.Parse(TimelineConvert.Apply(bytes, GearPropRows.Whole(moved, false))));
        check(oneShot.Events.Single(e => e.Magic == "C198") is { Start: 0, Duration: 60 } && oneShot.Events.Single(e => e.Magic == "C031").Start == TimelineTemplates.AnimationDelay &&
              oneShot.Events.Where(e => e.Magic == "C094").OrderBy(e => e.Start).Select(e => (e.Start, e.Duration)).SequenceEqual([(0, 5), (5, 7)]),
            "outside a loop a moved slot prop's hide and fade-in go back to 0 and 5, in step with its animation");

        // Another length than the one it was added at: a changed clip length, or a build whose header says otherwise.
        var longer = TmbFile.Parse(TimelineConvert.Apply(bytes, GearPropRows.Whole(doc with { Length = 80 }, true)));
        check(longer.Length == 80 && Summon(longer).Time == 0 && Summon(longer).Int32(12) == 80, "a clip made longer gets a slot prop as long as its new length");
        var mismatched = Clip(70);
        var motion = TimelineConvert.Read(TmbFile.Parse(mismatched), 60);
        check(motion.Length == 60 && motion.HeaderLength == 70, "a header that disagrees with the motion reads at the motion's length");
        var fixedHeader = TmbFile.Parse(TimelineConvert.Apply(mismatched, GearPropRows.Whole(With(motion, made), true)));
        check(fixedHeader.Length == 60 && Summon(fixedHeader).Int32(12) == fixedHeader.Length,
            "the slot prop lasts the length the save writes into the header, not the header it was loaded with");

        // Saved before this rule (start 1, a frame short): every build puts it back to the whole clip.
        var old = new TmbFileFixture.Tmb().Head(60, null, 2).Actor(2, 3).Track(3, 9, 12, 13, 14, 15, 16)
            .Motion(9, 60).Sync(12, 1).Summon(13, 1, 59, 0, 1912).Animation(14, 6, 281, 2).Fade(15, 1, 5, 0, 0).Fade(16, 6, 7, 0, 1).Build();
        var reopened = TimelineConvert.Read(TmbFile.Parse(old));
        var resaved = TmbFile.Parse(TimelineConvert.Apply(old, GearPropRows.Whole(reopened, true)));
        check(Summon(resaved) is { Time: 0 } back && back.Int32(12) == 60 && resaved.Entries.Single(e => e.Magic == "C173").Time == 0 &&
              resaved.Entries.All(e => e.Magic != "C094"),
            "a slot prop saved from frame 1 is written again from 0 for the whole loop, without its fades");
        var regrouped = TimelineConvert.Read(resaved);
        check(regrouped.Events.Where(e => e.Magic is "C173" or "C198" or "C031").Select(e => e.Group).Distinct().Count() == 1,
            "it reads back as one prop");

        // An ordinary prop keeps its frames and fades.
        var plain = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, TimelineTemplates.PropStart, "", 60,
            Prop: new TimelinePropModel(1922, 1, 1, 235), ClipLength: 60));
        var plainDoc = With(loaded, plain);
        check(plain.Single(e => e.Magic == "C198") is { Start: 0, Duration: 60 } && ReferenceEquals(GearPropRows.Whole(plainDoc, true), plainDoc),
            "an ordinary prop is added and built as before");

        // Beside an ordinary prop: read back, the whole-clip summon takes the other prop's fades into its group; they stay.
        var second = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, 10, "", 30,
            Prop: new TimelinePropModel(1922, 1, 1, 235), ClipLength: 60, Summon: 1));
        var fades = second.Count(e => e.Magic == "C094");
        var both = With(doc, second);
        var first = TimelineConvert.Apply(bytes, GearPropRows.Whole(both, true));
        check(TmbFile.Parse(first).Entries.Count(e => e.Magic == "C094") == fades, "beside an ordinary prop, only the slot prop's added fades go");
        var again = TmbFile.Parse(TimelineConvert.Apply(first, GearPropRows.Whole(TimelineConvert.Read(TmbFile.Parse(first)), true)));
        check(fades == 4 && again.Entries.Count(e => e.Magic == "C094") == fades && Summon1(again) is { Time: 10 } other && other.Int32(12) == 30 &&
              again.Entries.Single(e => e.Magic == "C198" && e.Byte(28) == 0) is { Time: 0 } slotSummon && slotSummon.Int32(12) == 60,
            "saved and built again, the ordinary prop keeps its fades and frames");
        static TmbFile.Entry Summon1(TmbFile file) => file.Entries.Single(e => e.Magic == "C198" && e.Byte(28) == 1);

        // Saved before this rule beside an ordinary prop: the slot prop's opening fades go, the ordinary prop's stay.
        var oldBoth = new TmbFileFixture.Tmb().Head(60, null, 2).Actor(2, 3).Track(3, 9, 12, 13, 14, 15, 16, 17, 18, 19, 20)
            .Motion(9, 60).Sync(12, 1).Summon(13, 1, 59, 0, 1912).Animation(14, 6, 281, 2).Fade(15, 1, 5, 0, 0).Fade(16, 6, 7, 0, 1)
            .Summon(17, 10, 30, 1, 1922).Animation(18, 15, 235, 3).Fade(19, 10, 5, 0, 0).Fade(20, 15, 7, 0, 1).Build();
        var oldBothSaved = TmbFile.Parse(TimelineConvert.Apply(oldBoth, GearPropRows.Whole(TimelineConvert.Read(TmbFile.Parse(oldBoth)), true)));
        check(oldBothSaved.Entries.Where(e => e.Magic == "C094").Select(e => (int)e.Time).Order().SequenceEqual([10, 15]) &&
              SummonOn(oldBothSaved, 0) is { Time: 0 } oldSlot && oldSlot.Int32(12) == 60 && SummonOn(oldBothSaved, 1) is { Time: 10 } oldOther && oldOther.Int32(12) == 30 &&
              oldBothSaved.Entries.Where(e => e.Magic == "C031").Select(e => ((int)e.Time, (int)e.Int16(22))).Order().SequenceEqual([(5, 2), (15, 3)]),
            "a slot prop saved from frame 1 beside an ordinary prop loses its opening fades; the ordinary prop keeps its own and its frames");
        static TmbFile.Entry SummonOn(TmbFile file, int slot) => file.Entries.Single(e => e.Magic == "C198" && e.Byte(28) == slot);
        var unmodelled = reopened with { Events = reopened.Events.Add(Ev("n9", "C043", TimelineLane.Prop, ("Model", 0), ("Body", 0), ("Variant", 0)) with { Start = 3 }) };
        check(GearPropRows.Whole(unmodelled, true).Events.All(e => e.Magic != "C094"),
            "a C043 without a model is no other summon: the slot prop's old fades still go");

        // A face session grows the canvas but writes the expression's header as loaded: the slot prop lasts that.
        var expression = new TmbFileFixture.Tmb().Head(150, "smile", 2).Actor(2, 3).Track(3, 4, 5)
            .Face(4, 0, 150, 0x08000001, 1, "cfxf_smile").Summon(5, 1, 149, 0, 1912).Build();
        var faceDoc = TimelineConvert.Read(TmbFile.Parse(expression), 150) with { Expression = true };
        var grown = TimelineFace.WithFrames(TimelineFace.Open(faceDoc, 0, 1, 150), 300, 150);
        var faceSaved = TmbFile.Parse(InstantEdit.Services.Animations.AnimationEditService.ExpressionTimeline(expression,
            GearPropRows.Whole(grown, false, headerAsLoaded: true), null, "cfxf_smile"));
        check(grown.SavedHeaderLength != 150 && faceSaved.Length == 150 && Summon(faceSaved) is { Time: 0 } faceSummon && faceSummon.Int32(12) == 150,
            "in a face session the slot prop lasts the header as loaded, not the grown canvas");
    }

    private const string RingModel = "chara/accessory/a0131/model/c0101a0131_ril.mdl";

    private static TimelinePropSource SlotSource(string mod, string model) =>
        new(mod, "Ring Mod", model, 1912, 1, ImmutableDictionary<string, string>.Empty, ImmutableDictionary<string, string>.Empty,
            GearPropSlots.All[0], ["j_te_l"]);

    /// <summary> A pick that bends: the slot a timeline already gives the same item, the sets other items hold, and the events an Add makes. </summary>
    private static void Picks(Action<bool, string> check)
    {
        var slot = GearPropSlots.All[0];
        var onSlot = Ev("n1", "C198", TimelineLane.Prop, ("Model", 1912), ("Body", 1), ("SummonId", 0)) with { Source = SlotSource("ring mod", RingModel) };
        var privateBody = Ev("n2", "C198", TimelineLane.Prop, ("Model", 9901), ("Body", 9000), ("SummonId", 0)) with
        {
            Source = new TimelinePropSource("ring mod", "Ring Mod", "chara/accessory/a0132/model/c0101a0132_ril.mdl", 9901, 9000,
                ImmutableDictionary<string, string>.Empty, ImmutableDictionary<string, string>.Empty),
        };
        var doc = new TimelineDocument(60, 60, null, [onSlot, privateBody], 3);
        check(GearPropSlots.Existing(doc, "Ring Mod", RingModel.ToUpperInvariant()) == slot,
            "picking the same mod and model again reuses its slot, the mod in any case and the path in any case");
        check(GearPropSlots.Existing(doc, "Ring Mod", "chara/accessory/a0132/model/c0101a0132_ril.mdl") is null &&
              GearPropSlots.Existing(doc, "Other Mod", RingModel) is null && GearPropSlots.Existing(doc with { Events = default }, "Ring Mod", RingModel) is null,
            "another model, a prop on a private body, another mod or no events reuse no slot");
        check(GearPropSlots.Held(doc, "ring mod", RingModel).Count == 0 && GearPropSlots.Held(doc, "Other Mod", RingModel).SetEquals([(ushort)1912]) &&
              GearPropSlots.Held(doc, "ring mod", "chara/accessory/a0133/model/c0101a0133_ril.mdl").SetEquals([(ushort)1912]),
            "a slot the same item rides isn't held against it; another item's is");

        static TimelineEvent Only(ImmutableArray<TimelineEvent> events, string magic) => events.Single(e => e.Magic == magic);
        var source = SlotSource("ring mod", RingModel);
        var made = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, 1, "", 59, Prop: GearPropRows.PropModel(source, 801), ClipLength: 60));
        var summon = Only(made, "C198");
        check(summon.Values["AtchState"] == 3 && summon.Values["Model"] == 1912 && summon.Values["Body"] == 1 && summon.Values["Variant"] == 1 &&
              ReferenceEquals(summon.Source, source), "a slot prop's summon rides State_2 (3) on the slot's body and keeps its source");
        var plays = Only(made, "C031");
        check(plays.Values["WeaponTimeline"] == 281 && plays.Values["TargetType"] == 2, "a slot prop plays race 801's row, 281, on Summon 0");
        var empty = new TimelineDocument(60, 60, null, [], 0);
        var added = TimelineEdits.ModPropSlots(empty, empty with { Events = [.. made.Select((e, i) => e with { Key = "n" + i })] }, out var refused);
        check(refused is null && Only(added.Events, "C198").Values is { } kept && kept["SummonId"] == 0 && kept["AtchState"] == 3 &&
              Only(added.Events, "C031").Values is { } played && played["WeaponTimeline"] == 281 && played["TargetType"] == 2,
            "the summon rule for props from mods keeps a slot prop's summon on 0, State_2, and its C031");
        var noRow = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, 1, "", 59, Prop: GearPropRows.PropModel(source, 1201), ClipLength: 60));
        check(Only(noRow, "C031").Values["WeaponTimeline"] == 274 && Only(noRow, "C198").Values["AtchState"] == 3,
            "for c1201, with no row, the slot prop still gets its C031, on the family's first row (274)");
        check(GearPropRows.PropModel(source, null).WeaponTimeline == 274, "no race known plays the first row too");
        var noRowDoc = new TimelineDocument(60, 60, null, [.. noRow.Select((e, i) => e with { Key = "n" + i })], noRow.Length);
        check(GearPropRows.Retarget(noRowDoc, 1201).Events.All(e => e.Magic != "C031") && GearPropRows.Retarget(noRowDoc, 801).Events.Count(e => e.Magic == "C031" && e.Values["WeaponTimeline"] == 281) == 1,
            "a build for c1201 drops that C031; one for c0801 points it at row 281");
        var plainSource = privateBody.Source!;
        var plain = TimelineTemplates.Create(new TimelineAddRequest(TimelineAddKind.Prop, 1, "", 59,
            Prop: new TimelinePropModel(9901, 9000, 1, null, plainSource), ClipLength: 60));
        check(Only(plain, "C198").Values["AtchState"] == 0 && plain.All(e => e.Magic != "C031"), "a prop on a private body stays Drawn (0) and still");

        Finding(check);
    }

    /// <summary> The search for a slot: who serves its skeleton, whether the document holds it, and whether its bones clash. </summary>
    private static void Finding(Action<bool, string> check)
    {
        var slot = GearPropSlots.All[0];
        var path = GearPropSlots.SkeletonPath(slot.Set);
        const string root = @"C:\mods\Ring Mod";
        var own = @"C:\mods\Ring Mod\chara\weapon\w1912\skeleton\base\b0001\skl_w1912b0001.sklb";
        const string other = @"C:\mods\Other Mod\skl.sklb";
        check(!GearPropSlots.Busy(path, path, null, false) && !GearPropSlots.Busy(path.ToUpperInvariant(), path, root, false), "unchanged by Penumbra is free, in any case");
        check(!GearPropSlots.Busy(own, path, root, true) && !GearPropSlots.Busy(own.ToUpperInvariant(), path, root + @"\", true),
            "served from the own mod's folder while the document holds the slot is free");
        check(GearPropSlots.Busy(own, path, root, false), "served from the own mod's folder for a document that doesn't hold it is busy: another clip of the mod has it");
        check(GearPropSlots.Busy(other, path, root, true) && GearPropSlots.Busy(own, path, null, true) && GearPropSlots.Busy(@"C:\mods\Ring Mod 2\skl.sklb", path, root, true),
            "another mod's file is busy, as is the own mod's when it can't be saved in place or a folder that only starts the same");
        var session = Path.Combine(@"C:\cache\XIV Instant Edit", "animation-preview", "0123456789abcdef");
        var previewed = Path.Combine(session, "2", "chara", "weapon", "w1912", "skeleton", "base", "b0001", "skl_w1912b0001.sklb");
        check(!GearPropSlots.Busy(previewed, path, null, false, session) && !GearPropSlots.Busy(previewed, path, root, false, session + @"\"),
            "for a preview, its own running session's file is free: Preview pressed again over one rebuilds it");
        check(GearPropSlots.Busy(previewed, path, root, true) && GearPropSlots.Busy(previewed, path, null, false),
            "for a save or a pick, a running preview's file is busy, as any file the collection gives that isn't the own mod's");
        var otherSession = Path.Combine(@"C:\cache\XIV Instant Edit", "animation-preview", "fedcba9876543210");
        check(GearPropSlots.Busy(previewed, path, null, false, otherSession) && GearPropSlots.Busy(previewed, path, root, true, session + "0"),
            "another workspace's preview session's file is busy, as is a folder that only starts the same");
        check(GearPropSlots.Busy(previewed, path, null, false, "animation-preview"),
            "a preview folder that isn't a full path frees nothing");

        IReadOnlyList<string>? Bones(GearPropSlot _) => ["n_root", "n_buki"];
        Task<IReadOnlyList<string>?> Read(GearPropSlot s) => Task.FromResult(Bones(s));
        Task<string> Serve(string answer) => Task.FromResult(answer);
        GearPropSlot? Run(TimelineDocument doc, string model, string answer, Func<GearPropSlot, Task<IReadOnlyList<string>?>>? read = null, string[]? item = null)
            => GearPropSlots.Find(doc, "Ring Mod", model, item ?? ["j_te_l"], root, _ => Serve(answer), read ?? Read).GetAwaiter().GetResult();

        var empty = new TimelineDocument(60, 60, null, [], 0);
        var saved = Ev("s1", "C198", TimelineLane.Prop, ("Model", 1912), ("Body", 1), ("SummonId", 0));
        var reopened = new TimelineDocument(60, 60, null, [saved], 1);
        check(Run(empty, RingModel, path) == slot, "a slot no mod serves is found");
        check(Run(empty, RingModel, other) is null, "a slot another mod serves is busy");
        check(Run(empty, RingModel, own) is null, "a slot the own mod serves for another clip is busy");
        check(GearPropSlots.Holds(reopened, slot) && !GearPropSlots.Holds(empty, slot) && GearPropSlots.Held(reopened, "Ring Mod", RingModel).SetEquals([(ushort)1912]),
            "a saved summon on the slot, without a source, holds it");
        check(Run(reopened, "chara/accessory/a0133/model/c0101a0133_ril.mdl", own) is null && Run(reopened, "chara/accessory/a0133/model/c0101a0133_ril.mdl", path) is null,
            "with a saved summon on the slot another item is refused, whoever serves the skeleton");
        var withSource = new TimelineDocument(60, 60, null, [saved with { Source = SlotSource("ring mod", RingModel) }], 1);
        check(Run(withSource, RingModel, other) == slot, "the same item again reuses its slot without a search");
        check(Run(empty, RingModel, path, item: ["n_buki"]) is null, "a slot whose bones clash with the item's is not usable");
        check(Run(empty, RingModel, path, _ => Task.FromResult<IReadOnlyList<string>?>(null)) is null, "a slot whose skeleton can't be read is not usable");
        var asked = 0;
        Run(empty, RingModel, other, s => { asked++; return Read(s); });
        check(asked == 0, "a busy slot's skeleton isn't read");

        // Opened from disk: the summon's source comes back from the mod's own slot files, and a pick of that item reuses its slot.
        var modelPath = PropModelSources.ModelPath(slot.Set, slot.Body);
        var effective = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [modelPath] = @"C:\mods\Ring Mod\instant_edit\model.mdl",
            ["chara/weapon/w1912/obj/body/b0001/material/v0001/mt_a.mtrl"] = @"C:\mods\Ring Mod\instant_edit\a.mtrl",
            ["chara/weapon/w1912/obj/body/b0001/material/v0002/mt_a.mtrl"] = @"C:\mods\Ring Mod\instant_edit\a.mtrl",
            ["chara/weapon/w1912/obj/body/b0001/texture/a_d.tex"] = @"C:\mods\Ring Mod\instant_edit\a_d.tex",
            [path] = @"C:\mods\Ring Mod\instant_edit\skl.sklb",
            ["chara/weapon/w1912/obj/body/b0002/model/w1912b0002.mdl"] = @"C:\mods\Ring Mod\other.mdl",
        };
        var rebuilt = PropModelSources.SlotSource("Ring Mod", "Ring Mod", slot, effective, ["n_root", "n_buki", "j_te_l", "j_te_b_l"], ["n_root", "n_buki"]);
        check(rebuilt != null && rebuilt.Slot == slot && rebuilt.SourceModel == modelPath && rebuilt.Set == 1912 && rebuilt.Body == 1 &&
              rebuilt.ItemBones.SequenceEqual(["j_te_l", "j_te_b_l"]) && rebuilt.Files.Count == 3 && rebuilt.Files[modelPath] == "file:" + effective[modelPath] &&
              rebuilt.Textures.IsEmpty,
            "a summon opened from disk gets its source back: the mod's slot model, v0001 materials and textures, and the bones its slot skeleton adds");
        check(PropModelSources.SlotSource("Ring Mod", "Ring Mod", slot, effective.Where(p => p.Key != modelPath).ToDictionary(), ["n_root", "j_te_l"], ["n_root"]) is null &&
              PropModelSources.SlotSource("Ring Mod", "Ring Mod", slot, effective, ["n_root", "n_buki"], ["n_root", "n_buki"]) is null,
            "no source comes back without the mod's slot model, or when the mod's slot skeleton adds no bones");
        var opened = new TimelineDocument(60, 60, null, [saved with { Source = rebuilt }], 1);
        check(Run(opened, modelPath, own) == slot && GearPropSlots.Held(opened, "Ring Mod", modelPath).Count == 0 &&
              PropModelSources.FromMod(opened.Events[0]) && PropModelSources.Taken(opened).Contains(((ushort)1912, (ushort)1)),
            "opened from disk with the own mod serving the slot's skeleton, picking that item again reuses its slot; the summon counts as a prop from a mod");
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private static void Tmlb(Action<bool, string> check)
    {
        var template = TmbFileFixture.Sample();
        static string? Clip(byte[] tmlb) => TmbFile.Parse(tmlb).Entries.Single(e => e.Magic == "C009").Text;

        var named = PropTmlb.Named(template, "cbew_sp54_c0801", 100);
        check(Clip(named) == "cbew_sp54_c0801", "a prop timeline's C009 names the clip");
        check(BitConverter.ToInt32(named, 4) == named.Length, "the named timeline's length field is its byte length");

        var long24 = new string('x', 24);
        var longer = PropTmlb.Named(template, long24, 100);
        check(Clip(longer) == long24 && BitConverter.ToInt32(longer, 4) == longer.Length, "a 24 character clip name fits");
        var edge = new string('y', 31);
        check(Clip(PropTmlb.Named(template, edge, 100)) == edge, "a 31 character clip name fits");
        check(Throws(() => PropTmlb.Named(template, new string('z', 32), 100)), "a 32 character clip name is refused");

        var before = TmbFile.Parse(template).Entries.Select(e => e.Magic).ToArray();
        check(TmbFile.Parse(named).Entries.Select(e => e.Magic).SequenceEqual(before), "the other entries stay");
        check(Clip(template) == "cbem_test", "the template bytes are not changed");

        var none = TmbFile.Parse(template);
        none.RemoveEntry(none.Entries.Single(e => e.Magic == "C009").Id);
        check(Throws(() => PropTmlb.Named(none.ToArray(), "cbew_sp54_c0801", 100)), "a template without a C009 is refused");
        var two = TmbFile.Parse(template);
        two.CloneEntry(two.Entries.Single(e => e.Magic == "C009").Id);
        check(Throws(() => PropTmlb.Named(two.ToArray(), "cbew_sp54_c0801", 100)), "a template with two C009 is refused");

        // The slot's own entry (w1912 cbbw_msg_cocking) lasts 5 frames; a prop clip's timeline lasts the clip, as vanilla's do.
        var cocking = new TmbFileFixture.Tmb().Head(5, null, 2).Actor(2, 3).Track(3, 9).Motion(9, 5).Build();
        foreach (var frames in new[] { 70, 260 })
        {
            var clip = TmbFile.Parse(PropTmlb.Named(cocking, "cbew_sp54_c0801", frames));
            check(clip.Length == frames && clip.Entries.Single(e => e.Magic == "C009") is { Time: 0 } motion && motion.Int32(12) == frames &&
                  motion.Text == "cbew_sp54_c0801", $"a {frames}-frame prop clip's timeline and motion entry last {frames} frames, not the template's 5");
        }
        check(TmbFile.Parse(cocking).Length == 5 && Throws(() => PropTmlb.Named(cocking, "cbew_sp54_c0801", 0)) &&
              Throws(() => PropTmlb.Named(cocking, "cbew_sp54_c0801", TimelineDocument.MaxFrames + 1)),
            "the template stays as it was; a length of 0 or past the last frame is refused");
        check(PropTmlb.Frames(70 / 30f) == 70 && PropTmlb.Frames(269 / 30f) == 269 && PropTmlb.Frames(0) == 1 && PropTmlb.Frames(float.NaN) == 1,
            "a clip's Havok seconds become its frames at 30 per second, at least 1");
    }

    private static void Imc(Action<bool, string> check)
    {
        var slot = GearPropSlots.All[0];
        check(GearPropSlots.ImcFor(slot) == new ImcManipulation(1912, 1, 1, 1, 0, 0x3FF, 0, 0, 0), "a slot's IMC edit is variant 1, material 1, every attribute");

        // Preview: the temporary mod holds every slot file, each alias with its target's bytes, and the IMC edit beside the attach overrides.
        const string material = "chara/weapon/w1912/obj/body/b0001/material/v0001/mt_w1912b0001_a.mtrl";
        const string alias = "chara/weapon/w1912/obj/body/b0001/material/v0002/mt_w1912b0001_a.mtrl";
        var sklb = GearPropSlots.SkeletonPath(slot.Set);
        var gear = new GearPropFiles(ImmutableDictionary<string, byte[]>.Empty.Add(sklb, [1]).Add(material, [2, 3]),
            ImmutableDictionary<string, string>.Empty.Add(alias, material), [GearPropSlots.ImcFor(slot)]);
        check(gear.Flat.Count == 3 && gear.Flat[sklb].SequenceEqual(new byte[] { 1 }) && gear.Flat[alias].SequenceEqual(new byte[] { 2, 3 }),
            "a preview holds the slot files, each alias with its target's bytes");
        AtchManipulation[] placed = [new(801, "tsl", 2, new AtchEntry("n_buki_r", 1, new System.Numerics.Vector3(0, .05f, 0), System.Numerics.Vector3.Zero))];
        check(gear.Manipulations([]) == PenumbraMetaEncoder.Encode([], [GearPropSlots.ImcFor(slot)]) && gear.Manipulations([]).Length > 0 &&
              gear.Manipulations(placed) == PenumbraMetaEncoder.Encode(placed, [GearPropSlots.ImcFor(slot)]),
            "a preview's meta is the IMC edit, beside the placed props' attach overrides");
        check(GearPropFiles.None.Manipulations([]) == string.Empty && GearPropFiles.None.Manipulations(placed) == PenumbraMetaEncoder.Encode(placed) &&
              GearPropFiles.None.Flat.IsEmpty, "without a bending prop the preview's meta is the attach overrides alone, or nothing");
    }

    private static TimelineEvent Ev(string key, string magic, TimelineLane lane, params (string, double)[] values)
        => new(key, magic, lane, 0, 1, false, "", TimelineAccess.Editable, null, false,
            values.ToImmutableDictionary(v => v.Item1, v => v.Item2));

    private static void Rows(Action<bool, string> check)
    {
        check(GearPropRows.For(801) is (281, "cbew_sp54_c0801"), "race 801 is row 281");
        check(GearPropRows.For(101) is (274, "cbew_sp54_c0101"), "race 101 is row 274");
        check(GearPropRows.For(1801) is (290, "cbew_sp54_c1801"), "race 1801 is row 290");
        check(GearPropRows.For(1301) is (285, "cbew_sp54_c1301"), "race 1301 follows 1101 at row 285");
        check(GearPropRows.For(1201) is null && GearPropRows.For(999) is null, "no row for c1201 or an unknown race");

        var doc = new TimelineDocument(30, 30, null,
        [
            Ev("n1", "C198", TimelineLane.Prop, ("Model", 1912), ("Body", 1), ("SummonId", 0)),
            Ev("n2", "C031", TimelineLane.Prop, ("WeaponTimeline", 281), ("TargetType", 2)),
            Ev("n3", "C198", TimelineLane.Prop, ("Model", 5), ("Body", 1), ("SummonId", 1)),
            Ev("n4", "C031", TimelineLane.Prop, ("WeaponTimeline", 281), ("TargetType", 3)),
        ], 5);

        var other = GearPropRows.Retarget(doc, 201);
        check(other.Events.Length == 4 && other.Events[1].Values["WeaponTimeline"] == 275 && other.Events[1].Values["TargetType"] == 2, "a slot prop's C031 takes the race's row");
        check(other.Events[3].Values["WeaponTimeline"] == 281, "a non-slot prop's C031 is untouched");
        check(doc.Events[1].Values["WeaponTimeline"] == 281, "the source document is not changed");

        var none = GearPropRows.Retarget(doc, 1201);
        check(none.Events.Length == 3 && none.Events.All(e => e.Key != "n2") && none.Events.Any(e => e.Key == "n4"), "a race without a row drops the slot prop's C031 only");
        check(ReferenceEquals(GearPropRows.Retarget(doc, 801), doc) || GearPropRows.Retarget(doc, 801).Events.SequenceEqual(doc.Events), "a row that already matches changes nothing");

        // Another prop on the same summon number after a shortened slot prop: its C031 is its own group's, not the slot prop's.
        var shared = new TimelineDocument(60, 60, null,
        [
            Ev("n1", "C198", TimelineLane.Prop, ("Model", 1912), ("Body", 1), ("SummonId", 0)) with { Group = "slot", Duration = 20 },
            Ev("n2", "C031", TimelineLane.Prop, ("WeaponTimeline", 281), ("TargetType", 2)) with { Group = "slot", Start = 5 },
            Ev("n3", "C198", TimelineLane.Prop, ("Model", 1922), ("Body", 1), ("SummonId", 0)) with { Group = "other", Start = 30, Duration = 20 },
            Ev("n4", "C031", TimelineLane.Prop, ("WeaponTimeline", 235), ("TargetType", 2)) with { Group = "other", Start = 35 },
        ], 5);
        var sharedRetarget = GearPropRows.Retarget(shared, 201);
        var sharedWhole = GearPropRows.Whole(shared, false);
        check(sharedRetarget.Events.Single(e => e.Key == "n2").Values["WeaponTimeline"] == 275 && sharedRetarget.Events.Single(e => e.Key == "n4").Values["WeaponTimeline"] == 235 &&
              sharedWhole.Events.Single(e => e.Key == "n4").Start == 35 && GearPropRows.Retarget(shared, 1201).Events.Any(e => e.Key == "n4"),
            "another prop's C031 on the slot prop's summon number keeps its row and frame");

        // A save that bakes fewer races carries the mod's other races' clips over, while the slot skeleton is bone for bone the same.
        string[] entries = ["cbbw_msg_cocking", "cbew_sp54_c0101", "cbew_sp54_c0801", "cbew_sp55_c0201", "cbew_sp54_c0201", "cbew_sp54_c0201"];
        string[] bones = ["n_root", "n_buki", "j_te_l"];
        check(GearPropRows.Kept(entries, 1, ["cbew_sp54_c0801"], bones, bones).SequenceEqual([1, 4]),
            "the other races' sp54 clips are kept, once each; the slot's own entry, the baked race and other families aren't");
        check(GearPropRows.Kept(entries, 1, [], bones, ["n_root", "j_te_l", "n_buki"]).Count == 0 &&
              GearPropRows.Kept(entries, 1, [], bones, ["n_root", "n_buki", "j_te_l", "j_te_b_l"]).Count == 0,
            "with the slot skeleton's bones changed or reordered no old clip is kept");
        check(GearPropRows.Kept(entries, 2, [], bones, bones).SequenceEqual([2, 4]), "entries within the slot's own count are never taken");

        // An in-place save drops the files of the slots the clip was opened with, but a summon still without its source keeps its own.
        var withSource = Ev("s1", "C198", TimelineLane.Prop, ("Model", 1912), ("Body", 1), ("SummonId", 0)) with { Source = SlotSource("ring mod", RingModel) };
        var bare = withSource with { Source = null };
        var opened = new TimelineDocument(30, 30, null, [bare], 1);
        check(InstantEdit.Services.Animations.AnimationEditService.SlotsToDrop(opened, opened).IsEmpty &&
              InstantEdit.Services.Animations.AnimationEditService.SlotsToDrop(opened, opened with { Events = [withSource] }).Single() == GearPropSlots.All[0] &&
              InstantEdit.Services.Animations.AnimationEditService.SlotsToDrop(opened, opened with { Events = [] }).Single() == GearPropSlots.All[0] &&
              InstantEdit.Services.Animations.AnimationEditService.SlotsToDrop(null, opened).IsEmpty,
            "a summon saved still without its source keeps its slot's files; one with its source back, or removed, drops them");
    }

    private static void Bones(Action<bool, string> check)
    {
        (string Name, short Parent)[] slot = [("n_root", -1), ("n_hara", 0), ("n_body", 1)];
        var parents = new Dictionary<string, string> { ["a"] = "j_te_l", ["b"] = "a", ["c"] = "b", ["x"] = "j_te_r", ["y"] = "x" };
        string? Actor(string n) => parents.GetValueOrDefault(n);

        var chain = GearPropBones.Layout(slot, ["a", "b", "c"], Actor);
        check(chain.Length == 6, "the superset is the slot bones plus the item bones");
        check(chain[0] == new GearPropBone("n_root", -1, false) && chain[1] == new GearPropBone("n_hara", 0, false) && chain[2] == new GearPropBone("n_body", 1, false), "the slot's bones stay unchanged");
        check(chain[3] == new GearPropBone("a", 0, true) && chain[4] == new GearPropBone("b", 3, false) && chain[5] == new GearPropBone("c", 4, false), "a chain gets indices 3 to 5, parents 0, 3, 4, only the first top-level");

        var reversed = GearPropBones.Layout(slot, ["c", "a", "b"], Actor);
        check(reversed.Skip(3).Select(b => b.Name).SequenceEqual(["a", "b", "c"]) && reversed[4].Parent == 3 && reversed[5].Parent == 4, "child-first item bones still come out parent first");

        var two = GearPropBones.Layout(slot, ["a", "x"], Actor);
        check(two[3].Parent == 0 && two[4].Parent == 0 && two[3].TopLevel && two[4].TopLevel, "two separate top-level bones both get parent 0");

        var withRoot = GearPropBones.Layout(slot, ["n_root", "a"], Actor);
        check(withRoot.Length == 4 && withRoot.Count(b => b.Name == "n_root") == 1, "n_root among the item bones is dropped");
    }

    private static void Slots(Action<bool, string> check)
    {
        check(GearPropSlots.All.Length == 1 && GearPropSlots.All[0] == new GearPropSlot(1912, 1, "msg"), "the shipped slot list is w1912 b0001, code msg");
        check(GearPropSlots.SkeletonPath(1912) == "chara/weapon/w1912/skeleton/base/b0001/skl_w1912b0001.sklb", "a slot's skeleton path");
        check(GearPropSlots.PapPath(1912) == "chara/weapon/w1912/animation/a0001/wp_common/resident/weapon.pap", "a slot's pap path");
        check(GearPropSlots.Of(1912, 1) == GearPropSlots.All[0] && GearPropSlots.Of(1912, 2) is null && GearPropSlots.Of(1, 1) is null, "a slot is found by set and body");

        var first = GearPropSlots.Start("Ring Mod", "chara/equipment/e0001/model/c0101e0001_top.mdl");
        check(first == GearPropSlots.Start("Ring Mod", "chara/equipment/e0001/model/c0101e0001_top.mdl"), "the start is stable for the same input");
        check(first >= 0 && first < GearPropSlots.All.Length, "the start is inside the list");
        var two = ImmutableArray.Create(new GearPropSlot(1, 1, "aaa"), new GearPropSlot(2, 1, "bbb"));
        check(GearPropSlots.Start("", "") == (int)(2166136261u % (uint)GearPropSlots.All.Length), "the empty input hashes to the FNV offset");

        var s0 = two[0];
        var s1 = two[1];
        check(GearPropSlots.Choose(0, _ => false, _ => false, two) == s0, "a free list starts at the start");
        check(GearPropSlots.Choose(1, _ => false, _ => false, two) == s1, "a start at the second slot picks it");
        check(GearPropSlots.Choose(0, s => s == s0, _ => false, two) == s1, "a busy slot is skipped");
        check(GearPropSlots.Choose(1, s => s == s1, _ => false, two) == s0, "the walk wraps");
        check(GearPropSlots.Choose(0, _ => false, s => s == s0, two) == s1, "a clashing slot is skipped");
        check(GearPropSlots.Choose(1, s => s == s1, s => s == s0, two) is null, "busy and clashing together leave none");
        check(GearPropSlots.Choose(0, _ => true, _ => false, two) is null, "all busy gives none");
        check(GearPropSlots.Choose(5, _ => false, _ => false, two) == s1, "a start past the end wraps by modulo");
        check(GearPropSlots.Choose(0, _ => false, _ => false, ImmutableArray<GearPropSlot>.Empty) is null, "an empty list gives none");
        check(GearPropSlots.Choose(0, _ => false, _ => false) == GearPropSlots.All[0], "no override uses the shipped list");

        var path = GearPropSlots.SkeletonPath(1912);
        check(!GearPropSlots.Busy(path, path, null, false), "unchanged by Penumbra is free");
        check(GearPropSlots.Busy("G:/Penumbra/Other/skl.sklb", path, null, false), "resolved to another file is busy");

        check(GearPropSlots.Clashes(["n_root", "n_hara", "n_body"], ["n_root", "n_hara", "nf_a"]), "a shared bone other than n_root clashes");
        check(!GearPropSlots.Clashes(["n_root", "n_body"], ["n_root", "nf_a"]), "only n_root shared does not clash");
        check(!GearPropSlots.Clashes([], ["n_root"]), "no slot bones do not clash");
    }
}
