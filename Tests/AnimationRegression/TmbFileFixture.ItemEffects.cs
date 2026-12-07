using System.Numerics;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Services;
using InstantEdit.Ui.ItemEffects;

internal static partial class TmbFileFixture
{
    /// <summary>
    /// The item effect editor's file changes: the bone each binder sits on read from its property blocks' bind point ids,
    /// re-attaching rewrites only those ids, an effect on several bones refuses it, and a move plus a re-attach build together.
    /// </summary>
    private static void ItemEffects(Action<bool, string> check, Action<Action, string> reject)
    {
        static byte[] Leaf(string name, int value) => BinderEffects.Leaf(name, value);
        static byte[] Block(string name, int bone) => Chunk(name, [.. Leaf("BPT", 0), .. Leaf("BPTP", 3), .. Leaf("BPID", bone),
            .. Chunk("Pos", [.. Leaf("ACT", 0), .. Leaf("ACTR", 0)])]);
        var timeline = BinderEffects.Timeline(-1, BinderEffects.Entry(0));

        var head = BinderEffects.Effect(timeline, Chunk("Bind", [.. Leaf("BnVr", 0), .. Block("PrpS", 26), .. Block("Prp1", 26)]));
        check(ItemEffectFile.Bones(head) is [26, 26] && ItemEffectFile.Bone(head) == 26, "a gear effect's bone is its property blocks' one bind point id");

        var waist = ItemEffectFile.Reattach(head, 30);
        var ids = Found(head, "Bind", "PrpS", "BPID").Concat(Found(head, "Bind", "Prp1", "BPID")).Select(f => f.At).ToList();
        check(waist.Length == head.Length && ItemEffectFile.Bone(waist) == 30 &&
              Differing(head, waist).All(i => ids.Any(at => i >= at && i < at + 4)),
            "re-attaching rewrites only the bind point ids");

        var spread = BinderEffects.Effect(timeline, Chunk("Bind", Block("PrpS", 30)), Chunk("Bind", Block("PrpS", 8)));
        check(ItemEffectFile.Bones(spread) is [30, 8] && ItemEffectFile.Bone(spread) == null, "an effect on several bones has no one bone");
        reject(() => ItemEffectFile.Reattach(spread, 26), "an effect on several bones isn't re-attached");
        var loose = BinderEffects.Effect(BinderEffects.Timeline(-1));
        check(ItemEffectFile.Bone(loose) == null, "an effect without binders has no bone");
        reject(() => ItemEffectFile.Reattach(loose, 26), "an effect without binders isn't re-attached");

        var built = ItemEffectFile.Build(head, new Vector3(0, .12f, -.035f), 30);
        check(ItemEffectFile.Bone(built) == 30 &&
              TimelineEffectLooks.Read(built) is { BinderPositions: [{ Constant: { } first }, { Constant: { } second }] } &&
              Vector3.Distance(first, new Vector3(0, .12f, -.035f)) < 1e-5f && Vector3.Distance(second, first) < 1e-5f,
            "a move and a re-attach build together: every block moves, then sits on the new bone");
        check(ReferenceEquals(ItemEffectFile.Build(head, Vector3.Zero, 26), head), "no move and the same bone keep the file as it is");
        check(ItemEffectFile.Bone(ItemEffectFile.Build(spread, new Vector3(0, .1f, 0), null)) == null,
            "an effect on several bones still moves as a whole");

        // The window's edit: no change writes nothing; a move, a bone, a removal, another effect or a sound each write what they change.
        var target = new ItemEffectTarget(2, ItemEffectSlot.Head);
        var rows = new ItemEffectRows(target, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 0, 3, 0)), new ItemEffectRow(1, new ImcEntry(2, 0, 0x3FF, 0, 3, 0))],
            new HashSet<byte> { 1 });
        var view = new ItemEffectsView(target, "Hat", new ItemEffectState(rows, head));
        check(!view.Changed && view.ShownBone == 26 && !view.SeveralBones && view.CanRemove, "an item opened as it is changes nothing");
        view.SetMove(new Vector3(0, .05f, 0));
        check(view.Changed && view.Plan() is { Write: { VfxId: 3, Imc: [{ VfxId: 3 }, { VfxId: 3, MaterialId: 2 }] } moved } &&
              moved.Files.Keys.SingleOrDefault() == target.EffectPath(3) && TimelineEffectLooks.Read(moved.Files[target.EffectPath(3)]).BinderPositions.Length > 0,
            "a move writes the item's effect again under its own id");
        view.SetMove(Vector3.Zero);
        view.Attach(26);
        check(!view.Changed && view.Bone == null, "attaching to the effect's own bone is no change");
        view.Attach(30);
        check(view.Plan() is { Write.Files: var files } && ItemEffectFile.Bone(files[target.EffectPath(3)]) == 30, "a bone change writes the effect on that bone");
        view.Remove();
        check(view.Plan() is { Write: { Files.Count: 0, Imc: [{ VfxId: 0 }, { VfxId: 0 }] } } && !view.CanRemove && view.Effect == null,
            "removing writes effect 0 on every row and no file");
        view.Choose(new ItemEffectSource(waist, new Dictionary<string, byte[]> { ["vfx/instant_edit/glow.atex"] = [1] }), "Glow");
        check(view.Plan() is { Write.Files: var chosen } && chosen.ContainsKey("vfx/instant_edit/glow.atex") && ItemEffectFile.Bone(chosen[target.EffectPath(3)]) == 30 &&
              view.EffectLabel == "Glow",
            "another effect is written with its own files, on its own bone");
        view.Revert();
        check(!view.Changed && view.EffectLabel == "This item's effect", "Revert drops every change");
        var bodyView = new ItemEffectsView(new ItemEffectTarget(2, ItemEffectSlot.Body), "Top",
            new ItemEffectState(new ItemEffectRows(new ItemEffectTarget(2, ItemEffectSlot.Body), [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 2, 0, 0))], new HashSet<byte>()), null));
        bodyView.SetSound(2);
        check(!bodyView.Changed && !bodyView.CanRemove && bodyView.EffectLabel == "None", "the item's own sound is no change; an item without an effect has none to remove");
        bodyView.SetSound(5);
        check(bodyView.Plan() is { Write: { Files.Count: 0, Imc: [{ SoundId: 5, VfxId: 0 }] } }, "a sound change alone writes the rows' sound");

        // The item's own effect, read from id 3, moved: only the rows showing it change; a variant with another effect keeps it.
        var mixed = rows with { Rows = [.. rows.Rows, new ItemEffectRow(2, new ImcEntry(1, 0, 0x3FF, 0, 4, 0))] };
        var own = new ItemEffectsView(target, "Hat", new ItemEffectState(mixed, head, 3));
        own.SetMove(new Vector3(0, .05f, 0));
        check(own.Plan() is { Write: { VfxId: 3, Imc: [{ Variant: 0, VfxId: 3 }, { Variant: 1, VfxId: 3 }] } },
            "moving the item's own effect writes only the rows that show it");
        own.Choose(new ItemEffectSource(waist, new Dictionary<string, byte[]>()), "Glow");
        check(own.Plan() is { Write.Imc: [{ VfxId: 3 }, { VfxId: 3 }, { Variant: 2, VfxId: 3 }] }, "another effect goes on every row");
        var broken = new ItemEffectsView(target, "Hat", new ItemEffectState(rows, [1, 2, 3], 3));
        check(broken.EffectBone == null && !broken.SeveralBones && !broken.Changed, "an effect file that can't be read has no bone");
        broken.SetMove(new Vector3(0, .05f, 0));
        check(broken.Plan() is { Write: null, Error: not null }, "an effect file that can't be read can't be moved");

        Sounds(check, reject);

        check(ItemEffectBones.All.Select(b => b.Id).Distinct().Count() == ItemEffectBones.All.Count &&
              ItemEffectBones.Find(26)?.Measured == true && ItemEffectBones.Find(30)?.Anchor == "n_hara" && ItemEffectBones.Find(3) == null,
            "the editor's bones have one entry per bind point; weapon points aren't offered");
    }

    /// <summary>
    /// An effect's sounds: a soundless effect gets one on the emitter its timeline starts first (its number set to 0), a played sound
    /// is renamed on every emitter playing it, and everything else in the file stays byte for byte.
    /// </summary>
    private static void Sounds(Action<bool, string> check, Action<Action, string> reject)
    {
        static byte[] Leaf(string name, int value) => BinderEffects.Leaf(name, value);
        static byte[] Named(string sound) => Chunk("SdNm", [.. System.Text.Encoding.ASCII.GetBytes(sound), 0]);
        static byte[] Emitter(int number, string? sound = null) => Chunk("Emit", [.. sound == null ? [] : Named(sound), .. Leaf("SdNo", number),
            .. Leaf("LpSt", 0), .. Leaf("LpEd", 0)]);
        static int[] Numbers(byte[] avfx) => [.. Found(avfx, "Emit", "SdNo").Select(f => BitConverter.ToInt32(avfx, f.At))];
        static byte[] Item(int emitter) => [.. Leaf("bEna", 1), .. Leaf("StTm", 0), .. Leaf("EdTm", 30), .. Leaf("BdNo", -1), .. Leaf("EmNo", emitter)];
        const string toot = "sound/instant_edit/toot_1a2b3c4d.scd";

        var timeline = Chunk("TmLn", [.. Leaf("BnNo", -1), .. Chunk("Item", Item(2)), .. Chunk("Item", [.. Item(2), .. Item(1)])]);
        var quiet = BinderEffects.Effect(timeline, Emitter(-1), Emitter(-1), Emitter(-1));
        check(ItemEffectFile.Sounds(quiet).Count == 0, "an effect without a sound name plays no sound");

        var added = ItemEffectFile.AddSound(quiet, toot);
        check(ItemEffectFile.Sounds(added) is [toot] && Numbers(added) is [-1, 0, -1] &&
              Found(added, "Emit", "SdNm").Count == 1 && Found(added, "TmLn").Single().Size == Found(quiet, "TmLn").Single().Size,
            "a sound goes on the emitter the timeline starts first, as its sound 0");
        var emitters = Found(added, "Emit");
        check(AnimationDependencies.Chunks(added, emitters[1].At, emitters[1].At + emitters[1].Size).Select(c => c.Name).Take(3).SequenceEqual(["SdNm", "SdNo", "LpSt"]),
            "the added sound name comes first in its emitter, like the game writes it");
        var untimed = BinderEffects.Effect(Emitter(-1), Emitter(-1));
        check(Numbers(ItemEffectFile.AddSound(untimed, toot)) is [0, -1], "without a timeline the first emitter takes the sound");

        var played = BinderEffects.Effect(timeline, Emitter(3, "sound/se_one.scd"), Emitter(-1), Emitter(1, "sound/se_one.scd"), Emitter(0, "sound/se_two.scd"));
        var swapped = ItemEffectFile.SwapSound(played, "SOUND/se_one.scd", toot);
        check(ItemEffectFile.Sounds(swapped) is [toot, "sound/se_two.scd"] && Numbers(swapped) is [0, -1, 0, 0],
            "a swap renames every emitter playing the sound and plays the new file's first sound");
        check(ItemEffectFile.SwapSound(swapped, toot, "sound/se_one.scd") is var back && back.Length == played.Length &&
              ItemEffectFile.Sounds(back) is ["sound/se_one.scd", "sound/se_two.scd"],
            "a swap back gives a file of the first one's size again");
        check(Found(swapped, "TmLn").Single().Size == Found(played, "TmLn").Single().Size, "a swap leaves the timeline as it is");

        // The window's edit: a picked sound goes in the effect copy, its file beside it; a game sound brings no file.
        var target = new ItemEffectTarget(2, ItemEffectSlot.Head);
        var rows = new ItemEffectRows(target, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 0, 3, 0))], new HashSet<byte>());
        var view = new ItemEffectsView(target, "Hat", new ItemEffectState(rows, played, 3));
        check(view.SoundSlots is ["sound/se_one.scd", "sound/se_two.scd"] && view.SoundFor("sound/se_one.scd") == null && !view.Changed,
            "an effect's sound slots are the sounds it plays");
        view.SetEffectSound("sound/se_one.scd", new ItemEffectSound("toot.ogg", toot, [5, 5]));
        check(view.Plan() is { Write: { VfxId: 3, Files: var written } } && written.TryGetValue(toot, out var tootFile) && tootFile is [5, 5] &&
              ItemEffectFile.Sounds(written[target.EffectPath(3)]) is [toot, "sound/se_two.scd"],
            "a picked file is written beside the effect, which plays it from its own path");
        view.SetEffectSound("sound/se_two.scd", new ItemEffectSound("se_emote_clap", "sound/se_emote_clap.scd", null));
        check(view.Plan() is { Write.Files: var both } && both.Count == 2 && ItemEffectFile.Sounds(both[target.EffectPath(3)]) is [toot, "sound/se_emote_clap.scd"],
            "a game sound is played from the game's path and brings no file");
        view.SetEffectSound("sound/se_one.scd", null);
        view.SetEffectSound("sound/se_two.scd", null);
        check(!view.Changed, "going back to the effect's own sounds is no change");
        view.SetEffectSound("sound/se_one.scd", new ItemEffectSound("toot.ogg", toot, [5]));
        view.Choose(new ItemEffectSource(quiet, new Dictionary<string, byte[]>()), "Quiet");
        check(view.SoundFor("sound/se_one.scd") == null && view.SoundSlots is [ItemEffectsView.NoSound], "another effect starts from its own sounds; one playing none offers a slot to add one");
        view.SetEffectSound(ItemEffectsView.NoSound, new ItemEffectSound("toot.ogg", toot, [5]));
        check(view.Plan() is { Write.Files: var quietFiles } && ItemEffectFile.Sounds(quietFiles[target.EffectPath(3)]) is [toot] && quietFiles.ContainsKey(toot),
            "a sound picked for an effect playing none is added to it");
        view.Choose(new ItemEffectSource(played, new Dictionary<string, byte[]> { ["sound/se_one.scd"] = [7], ["vfx/glow.atex"] = [8] }), "Library");
        view.SetEffectSound("sound/se_one.scd", new ItemEffectSound("se_emote_clap", "sound/se_emote_clap.scd", null));
        check(view.Plan() is { Write.Files: var library } && !library.ContainsKey("sound/se_one.scd") && library.ContainsKey("vfx/glow.atex"),
            "a library effect's own copy of a replaced sound isn't written, its other files are");

        // The sound-only carrier: one emitter its one timeline starts, nothing to draw, on the bone asked for.
        var carrier = ItemEffectFile.SoundCarrier(30);
        check(BitConverter.ToInt32(carrier, 4) == carrier.Length - 8 && ItemEffectFile.Sounds(carrier).Count == 0 &&
              AnimationDependencies.ReadVfxPaths(carrier) is { Textures.Length: 0, Problems.Length: 0 } && ItemEffectFile.Bone(carrier) == 30 &&
              Found(carrier, "Emit").Count == 1 && Found(carrier, "Ptcl").Count == 0 && Numbers(carrier) is [-1] &&
              Found(carrier, "TmLn", "Item").Count == 1 && Found(carrier, "Schd", "Trgr").Count == 12,
            "the sound-only carrier has one soundless emitter, no particles or textures, and sits on its bone");
        var carried = ItemEffectFile.AddSound(carrier, toot);
        check(ItemEffectFile.Sounds(carried) is [toot] && Numbers(carried) is [0] && ItemEffectFile.Bone(ItemEffectFile.Reattach(carried, 26)) == 26,
            "the carrier's emitter takes a sound and its binder can move to another bone");
        view.ChooseSoundOnly();
        check(view.SoundOnly && view.EffectLabel == ItemEffectsView.SoundOnlyLabel && view.SoundSlots is [ItemEffectsView.NoSound] &&
              view.Plan() is { Write: null, Error: not null } && view.Changed,
            "Sound only offers one sound slot and can't be written without a sound");
        view.SetEffectSound(ItemEffectsView.NoSound, new ItemEffectSound("toot.ogg", toot, [5]));
        check(view.Plan() is { Write: { VfxId: 3, Files: var carrierFiles } } && carrierFiles.ContainsKey(toot) &&
              ItemEffectFile.Sounds(carrierFiles[target.EffectPath(3)]) is [toot] && Found(carrierFiles[target.EffectPath(3)], "Ptcl").Count == 0,
            "a sound picked for Sound only is written in the carrier, which draws nothing");
        view.Choose(new ItemEffectSource(quiet, new Dictionary<string, byte[]>()), "Quiet");
        check(!view.SoundOnly, "choosing another effect leaves Sound only");
        view.Revert();
        check(view.SoundFor(ItemEffectsView.NoSound) == null && !view.Changed, "Revert drops picked sounds");
        check(new ItemEffectsView(target, "Hat", new ItemEffectState(rows, [1, 2, 3], 3)).SoundSlots.Count == 0, "an effect file that can't be read has no sound slots");
        view.Remove();
        check(view.SoundSlots.Count == 0, "a removed effect has no sound slots");

        SoundEdits(check, played, rows, toot);

        reject(() => ItemEffectFile.SwapSound(quiet, "sound/se_one.scd", toot), "a sound the effect doesn't play isn't swapped");
        reject(() => ItemEffectFile.AddSound(BinderEffects.Effect(timeline), toot), "an effect without emitters takes no sound");
        reject(() => ItemEffectFile.AddSound(quiet, "../sound/escape.scd"), "a sound path the game can't load is refused");
        reject(() => ItemEffectFile.AddSound(quiet, "sound/not_a_sound.atex"), "only an .scd can be an effect's sound");
    }

    /// <summary>
    /// An effect sound edited with the Timeline's sound controls: written as a new file under its own path, which the effect plays, so
    /// the sound it was made from stays as it is for everything else. <paramref name="played"/> plays sound/se_one.scd and se_two.scd.
    /// </summary>
    private static void SoundEdits(Action<bool, string> check, byte[] played, ItemEffectRows rows, string toot)
    {
        const string one = "sound/se_one.scd";
        var target = rows.Target;
        static float Peak(byte[] file) => ScdModel.Read(file) is var m ? ScdAudioCut.Decode(m.Audio[m.Sounds[0].Entries[0].Audio]).Samples.Max(Math.Abs) : 0;
        // As quiet as an imported sound can be: peaks at about -27 dBFS.
        var scd = SoundVolumeFixture.SineScd(.045f);
        var initial = TimelineSoundEdits.Initial(ScdModel.Read(scd), 0);
        var louder = initial with { VolumeDb = 18 };
        var made = TimelineSoundEdits.Apply(scd, 0, louder, _ => null).Bytes;
        var madePath = TimelineImports.SoundPath(Path.GetFileName(one), made);

        var view = new ItemEffectsView(target, "Hat", new ItemEffectState(rows, played, 3));
        check(view.SoundPath(one) == one && view.KnownSoundFile(one) == null && view.SoundEditFor(one) == null,
            "the effect's own sound is read where the character finds it");
        var before = view.Revision;
        view.SetSoundEdit(one, scd, louder);
        check(view.Revision > before && view.SoundEditFor(one) is { } kept && ReferenceEquals(kept.Original, scd) && ReferenceEquals(kept.Edit, louder),
            "an edit is kept with the sound it starts from");
        check(view.Plan() is { Write: { VfxId: 3, Files: var louderFiles } } && louderFiles.Count == 2 && louderFiles.TryGetValue(madePath, out var madeFile) &&
              madeFile.SequenceEqual(made) && madePath.StartsWith("sound/instant_edit/", StringComparison.Ordinal) && !louderFiles.ContainsKey(one) &&
              ItemEffectFile.Sounds(louderFiles[target.EffectPath(3)]) is [var playedPath, "sound/se_two.scd"] && playedPath == madePath,
            "a louder sound is written as a new file the effect plays; the sound it was made from isn't mapped");
        check(view.Plan() is { Write.Files: var peakFiles } && peakFiles.TryGetValue(madePath, out var raised) && Peak(raised) > Peak(scd) * 6 &&
              Peak(raised) <= ScdGain.Factor(ScdGain.CeilingDb) + .01f, "+18 dB raises the copy's peak about eightfold, under the limiter's ceiling");
        view.SetSoundEdit(one, scd, initial);
        check(!view.Changed, "an edit back to the sound as it was writes nothing new");

        // Sounds added to the set come from the imports the window keeps.
        const string added = "sound/instant_edit/added_1a2b3c4d.scd";
        view.AddSoundImport(added, SoundVolumeFixture.SineScd(.05f));
        view.SetSoundEdit(one, scd, initial with
        {
            Random = true,
            Alternatives = [initial.Alternatives[0] with { Share = 50 }, new TimelineSoundAlternative("a1", 0, added, 50, 0, 0, null, null)],
        });
        check(view.Plan() is { Write.Files: var setFiles } && setFiles.Keys.SingleOrDefault(path => path.StartsWith("sound/instant_edit/se_one_", StringComparison.Ordinal)) is { } setPath &&
              ScdModel.Read(setFiles[setPath]).Sounds[0].Entries.Count == 2 && !setFiles.ContainsKey(added),
            "a sound added to the set is written into the new file, not mapped on its own");

        // A new pick, another effect and Revert each drop the edit.
        view.SetSoundEdit(one, scd, louder);
        view.SetEffectSound(one, new ItemEffectSound("se_emote_clap", "sound/se_emote_clap.scd", null));
        check(view.SoundEditFor(one) == null && view.SoundPath(one) == "sound/se_emote_clap.scd" && view.KnownSoundFile(one) == null,
            "a new pick drops the slot's edit and is read where the character finds it");
        view.SetSoundEdit(one, scd, louder);
        view.Choose(new ItemEffectSource(played, new Dictionary<string, byte[]> { [one] = scd }), "Library");
        check(view.SoundEditFor(one) == null && ReferenceEquals(view.KnownSoundFile(one), scd), "another effect drops the edit; a library effect's own sound is read from its files");
        view.SetSoundEdit(one, scd, louder);
        check(view.Plan() is { Write.Files: var libraryFiles } && !libraryFiles.ContainsKey(one) && libraryFiles.ContainsKey(madePath),
            "an edited library sound replaces the library's own copy");
        view.Revert();
        check(view.SoundEditFor(one) == null && !view.Changed, "Revert drops sound edits");

        // Sound only with an edited pick: the carrier plays the edited file, the pick as it was isn't written.
        view.ChooseSoundOnly();
        view.SetEffectSound(ItemEffectsView.NoSound, new ItemEffectSound("toot.ogg", toot, scd));
        check(ReferenceEquals(view.KnownSoundFile(ItemEffectsView.NoSound), scd) && view.SoundPath(ItemEffectsView.NoSound) == toot, "a picked file is read from itself");
        view.SetSoundEdit(ItemEffectsView.NoSound, scd, louder);
        var tootMade = TimelineImports.SoundPath(Path.GetFileName(toot), made);
        check(view.Plan() is { Write.Files: var carrierFiles } && carrierFiles.TryGetValue(tootMade, out var carried) && carried.SequenceEqual(made) &&
              !carrierFiles.ContainsKey(toot) && ItemEffectFile.Sounds(carrierFiles[target.EffectPath(3)]) is [var carrierSound] && carrierSound == tootMade,
            "Sound only plays the edited pick from its own new path");
        view.SetSoundEdit(ItemEffectsView.NoSound, scd, initial);
        check(view.Plan() is { Write.Files: var pickFiles } && pickFiles.ContainsKey(toot) && !pickFiles.ContainsKey(tootMade),
            "a pick whose edit is back as it was is written as picked");
        view.KeepOwn();
        check(view.SoundEditFor(ItemEffectsView.NoSound) == null, "the item's own effect drops the edit");
    }
}
