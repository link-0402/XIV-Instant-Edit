using System.Buffers.Binary;
using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Lips made from a sound follow it: they sit at its start, last as long as it, move with it, go with it,
/// and never copy on their own. Until a save makes their clip they are no face from any set.
/// </summary>
internal static class LipSyncLinksFixture
{
    private const int SoundLength = 63;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        AddPlaces(check);
        Follow(check);
        Editing(check);
        CopyRules(check);
        Fields(check);
        NotAFace(check, reject);
        Rows(check);
        Relink(check);
    }

    /// <summary>A saved clip names its lips' clip; the library records which sound made it, so reopening links them again.</summary>
    private static void Relink(Action<bool, string> check)
    {
        const string name = "cfxl_ring_0123456789";
        var record = new GeneratedLip(name, "sound/test/ring.scd", 0, null, "hash", 1.5f);
        TimelineEvent Plain(int start) => new("t2", "C010", TimelineLane.LipSync, start, 63, true, name, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add(TmbEntrySchema.TimeControlField, 0));
        var saved = Doc(Sound(), Plain(30 - LipSyncLinks.LeadFrames)) with { FacePack = "test/ring" };
        var relinked = LipSyncLinks.Relink(saved, [record]);
        check(Get(relinked, "t2") is { LipsOf: "t1", MouthOpen: 1.5f, Path: name }, "a saved timeline's lips link to their sound again, with their Mouth open");
        check(LipSyncLinks.Relink(Doc(Sound(), Plain(50)), [record]).Events.All(ev => ev.LipsOf == null),
            "lips that don't start with the sound stay on their own");
        var noSound = Doc(Plain(28));
        check(ReferenceEquals(LipSyncLinks.Relink(noSound, [record]), noSound), "lips whose sound is gone stay on their own, playing their clip");
        check(ReferenceEquals(LipSyncLinks.Relink(saved, []), saved), "without the library's records nothing links");
        var otherEntry = Doc(Sound() with { Values = Sound().Values.SetItem("SoundIndex", 1) }, Plain(30 - LipSyncLinks.LeadFrames));
        check(LipSyncLinks.Relink(otherEntry, [record]).Events.All(ev => ev.LipsOf == null), "another sound entry of the same file doesn't link");
        // The same audio in two files makes one clip: the library holds a record for each, and either links.
        var elsewhere = record with { SoundPath = "sound/test/other.scd", MouthOpen = 1 };
        check(Get(LipSyncLinks.Relink(saved, [record, elsewhere]), "t2") is { LipsOf: "t1", MouthOpen: 1.5f } &&
              Get(LipSyncLinks.Relink(saved, [elsewhere, record]), "t2") is { LipsOf: "t1", MouthOpen: 1.5f },
            "a clip made from the same audio in another file still links to this one");
        check(Get(LipSyncLinks.Relink(saved, [record with { Weights = "10:0.5" }]), "t2").Weights is [{ Frame: 10, Value: .5f }] &&
              Get(relinked, "t2").Weights == null, "lips link again with the points they were made with; a record without points gives none");

        // The records come in after the clip opened: an untouched clip stays unchanged, an edited one takes the link in its last step.
        var opened = Editor(saved);
        opened.Playhead = 40;
        LipSyncLinks.ApplyRelink(opened, [record]);
        check(Get(opened.Document, "t2").LipsOf == "t1" && !opened.Dirty && opened.History.UndoCount == 0 && opened.Playhead == 40,
            "lips linked again on an untouched clip leave it unchanged, with no undo step, at the same playhead");
        var early = Editor(Doc(Sound(), Plain(27)) with { FacePack = "test/ring" });
        LipSyncLinks.ApplyRelink(early, [record]);
        check(Get(early.Document, "t2") is { LipsOf: "t1", Start: 27 } && !early.Dirty && early.History.UndoCount == 0,
            "lips linked again a few frames early stay where the file has them, unchanged");
        var edited = Editor(saved);
        edited.Commit(TimelineEdits.Move(saved, ["t1"], 3));
        LipSyncLinks.ApplyRelink(edited, [record]);
        check(Get(edited.Document, "t2").LipsOf == "t1" && edited.Dirty && edited.History.UndoCount == 1,
            "lips linked again on an edited clip join its last undo step");
        // A library face put on an event after Back waits for the link (TimelineWorkspace.ApplyLibraryUse): its own step, whose undo keeps it.
        var switched = Editor(saved);
        LipSyncLinks.ApplyRelink(switched, [record]);
        switched.Commit(TimelineEdits.Move(switched.Document, ["t1"], 3));
        check(switched.Undo() && Get(switched.Document, "t2").LipsOf == "t1" && switched.History.UndoCount == 0,
            "lips linked before the next edit stay linked when that edit is undone");

        // A save makes the lips from the audio it writes: a pinned or edited copy, a file written over, else what was read.
        var linked = LipSyncLinks.Add(Doc(Sound()), Sound(), 63, out _);
        var copy = new TimelineImport("sound/test/ring.scd", ImmutableDictionary<string, byte[]>.Empty.Add("sound/test/ring.scd", [1]), 1);
        var over = new Dictionary<string, TimelineSoundReplacement> { ["sound/test/ring.scd"] = new("base", [2]) };
        check(LipSyncLinks.LipSounds(linked, [copy], over, _ => [3])["sound/test/ring.scd"] is [1] &&
              LipSyncLinks.LipSounds(linked, [], over, _ => [3])["sound/test/ring.scd"] is [2] &&
              LipSyncLinks.LipSounds(linked, [], null, _ => [3])["sound/test/ring.scd"] is [3] &&
              LipSyncLinks.LipSounds(linked, [], null, _ => null).IsEmpty && LipSyncLinks.LipSounds(Doc(Sound()), [copy], null, _ => [3]).IsEmpty,
            "lips follow the audio the save writes: a copy, then a file written over, then the file as read; a sound without lips isn't read");

        var marker = new FaceLibraryMarker(FaceLibraryMod.Version, "Ring Faces", "ring_faces");
        check(!FaceLibraryMod.Serialize(marker).Contains("GeneratedLips", StringComparison.Ordinal), "a library without lips from sounds writes no lip records");
        var dir = Path.Combine(Path.GetTempPath(), "ie-lips-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, FaceLibraryMod.MarkerFile), FaceLibraryMod.Serialize(marker with { GeneratedLips = [record, record with { Name = "cfxl_b", Weights = "3:0.25" }] }));
            check(FaceLibraryMod.TryRead(dir, out var back) && back.GeneratedLips is [{ Name: name, MouthOpen: 1.5f, SoundPath: "sound/test/ring.scd", Weights: null }, { Weights: "3:0.25" }],
                "a library keeps its lips' records, with their points");

            // Another program reading the marker (a search indexer or virus scan, sharing read only) blocks its replace for a moment: in
            // game 2026-11-23 a save lost its lip records that way, and the clip's lips didn't link to their sound when opened again.
            var markerPath = Path.Combine(dir, FaceLibraryMod.MarkerFile);
            File.WriteAllText(markerPath, FaceLibraryMod.Serialize(marker));
            var added = record with { Name = "cfxl_held" };
            var waits = new[] { TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400) };
            bool once, retried, stuck;
            using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                once = FaceLibraryMod.AddLipsAsync(dir, [added], []).GetAwaiter().GetResult();
            check(!once && FaceLibraryMod.TryRead(dir, out var unchanged) && unchanged.GeneratedLips == null,
                "a marker held open by another reader can't be written in one go (the in-game failure)");
            var held = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Delay(120).ContinueWith(_ => held.Dispose());
            retried = FaceLibraryMod.AddLipsAsync(dir, [added], waits).GetAwaiter().GetResult();
            release.Wait();
            check(retried && FaceLibraryMod.TryRead(dir, out var written) && written.GeneratedLips is [{ Name: "cfxl_held" }],
                "lip records wait for a reader holding the marker for a moment, then land");
            using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                stuck = FaceLibraryMod.AddLipsAsync(dir, [record], [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]).GetAwaiter().GetResult();
            check(!stuck && FaceLibraryMod.TryRead(dir, out var kept) && kept.GeneratedLips is [{ Name: "cfxl_held" }],
                "a marker that stays held is left as it was, and says so");
            check(FaceLibraryMod.AddLipsAsync(dir, [added], []).GetAwaiter().GetResult(), "records the marker already holds need no write");
            check(Directory.GetFiles(dir, "*.tmp").Length == 0, "no temporary file is left behind");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static ScdModel Model(ScdCodec codec, int alternatives, bool random = false)
    {
        var model = new ScdModel();
        var sound = new ScdModelSound();
        sound.Head[3] = (byte)(random ? ScdSound.GroupRandom : ScdSound.Normal);
        for (var i = 0; i < alternatives; i++)
        {
            var header = new byte[ScdAudio.HeaderSize];
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), (int)codec);
            model.Audio.Add(new ScdModelAudio { Header = header, Data = [1, 2] });
            sound.Entries.Add(new ScdModelEntry(i, i));
        }
        model.Sounds.Add(sound);
        return model;
    }

    /// <summary>The Lip sync row of a sound and the lips' Mouth open, as the panel shows them.</summary>
    private static void Rows(Action<bool, string> check)
    {
        check(LipSyncRows.State(false, true, Model(ScdCodec.MsAdpcm, 1), 0, 0) == LipSyncRowState.Add &&
              LipSyncRows.State(false, true, Model(ScdCodec.Vorbis, 1), 0, 0) == LipSyncRowState.Add &&
              LipSyncRows.State(false, true, Model(ScdCodec.Pcm, 1), 0, 0) == LipSyncRowState.Add, "PCM, MS-ADPCM and Vorbis sounds can get lips");
        check(LipSyncRows.State(true, true, Model(ScdCodec.Pcm, 1), 0, 0) == LipSyncRowState.Has, "a sound with lips says so");
        check(LipSyncRows.State(false, true, Model(ScdCodec.Hca, 1), 0, 0) == LipSyncRowState.Unreadable &&
              LipSyncRows.State(false, true, null, 0, 0) == LipSyncRowState.Unreadable, "an HCA sound or a file that can't be read can't get lips");
        check(LipSyncRows.State(false, false, null, 0, 0) == LipSyncRowState.Add, "a sound not read yet can get lips");
        var mixed = Model(ScdCodec.Pcm, 2, random: true);
        BinaryPrimitives.WriteInt32LittleEndian(mixed.Audio[1].Header.AsSpan(12), (int)ScdCodec.Hca);
        check(LipSyncRows.State(false, true, mixed, 0, 0) == LipSyncRowState.Add && LipSyncRows.State(false, true, mixed, 0, 1) == LipSyncRowState.Unreadable,
            "the alternative the lips follow decides");
        check(LipSyncRows.MatchesFirstOnly(Model(ScdCodec.Pcm, 3, random: true), 0, pinned: false) &&
              !LipSyncRows.MatchesFirstOnly(Model(ScdCodec.Pcm, 3, random: true), 0, pinned: true) &&
              !LipSyncRows.MatchesFirstOnly(Model(ScdCodec.Pcm, 1), 0, pinned: false), "only an unpinned random set says the lips match its first sound");
        check(LipSyncSource.Alternative(["a", "b", "c"], "c") == 2 && LipSyncSource.Alternative(["a", "b"], null) == 0 &&
              LipSyncSource.Alternative(["a"], "gone") == 0, "lips follow the pinned alternative, else the first");
        var lips = LipSyncLinks.LipsFor(WithLips(out _), "t1")!;
        check(LipSyncRows.MouthOpenPercent(lips) == 100 && LipSyncRows.WithMouthOpen(lips, 100).MouthOpen == null &&
              LipSyncRows.WithMouthOpen(lips, 300).MouthOpen == 2f && LipSyncRows.WithMouthOpen(lips, 10).MouthOpen == .1f &&
              LipSyncRows.WithMouthOpen(lips, -5).MouthOpen == 0 && LipSyncRows.WithMouthOpen(lips, 0).MouthOpen == 0 &&
              LipSyncRows.WithMouthOpen(lips, 152).MouthOpen == 1.5f && LipSyncRows.MouthOpenPercent(lips with { MouthOpen = 1.5f }) == 150,
            "Mouth open shows in percent, 0 to 200 in steps of 5, 100 storing none");
    }

    private static TimelineEvent Sound(string key = "t1", int start = 30) =>
        new(key, "C063", TimelineLane.Sound, start, 0, false, "sound/test/ring.scd", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 0).Add("Loop", 1));

    private static TimelineDocument Doc(params TimelineEvent[] events) => new(300, 300, null, [.. events], 1);

    private static TimelineDocument WithLips(out string lips)
    {
        var doc = LipSyncLinks.Add(Doc(Sound()), Sound(), SoundLength, out var key);
        lips = key!;
        return doc;
    }

    private static TimelineEvent Get(TimelineDocument doc, string key) => doc.Events.Single(ev => ev.Key == key);

    private static TimelineEditor Editor(TimelineDocument doc)
    {
        var editor = new TimelineEditor(doc);
        editor.History.SoundFrames = _ => SoundLength;
        return editor;
    }

    private static void AddPlaces(Action<bool, string> check)
    {
        var doc = WithLips(out var lips);
        check(Get(doc, lips) is { Magic: "C010", Lane: TimelineLane.LipSync, Path: LipSyncLinks.PendingMotion, LipsOf: "t1", Duration: SoundLength, Pack: null } ev &&
              ev.Start == 30 - LipSyncLinks.LeadFrames, "lips start a little before their sound and last as long as it");
        check(!LipSyncLinks.CanAdd(doc, Get(doc, "t1")) && LipSyncLinks.CanAdd(Doc(Sound()), Sound()), "a sound gets lips once");
        check(LipSyncLinks.LipsFor(doc, "t1")?.Key == lips && LipSyncLinks.SoundOf(doc, Get(doc, lips))?.Key == "t1", "the sound and its lips find each other");
        check(LipSyncLinks.Label(Get(doc, "t1")) == "Lips from ring", "lips are named after their sound");
        var early = LipSyncLinks.Add(Doc(Sound(start: 1)), Sound(start: 1), SoundLength, out var at);
        check(Get(early, at!).Start == 0, "lips of a sound at the very start begin at frame 0");

        // Some faces silence every lip from where they play on (measured in game); the lips' panel names the first.
        TimelineEvent Face(string key, string motion, int start) => new(key, "C010", TimelineLane.Expression, start, 75, true, motion,
            TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty);
        check(LipSyncLinks.Blocker(Doc(Sound(), Face("t5", "cfxf_smile", 0))) == null && LipSyncLinks.Blocker(Doc(Sound())) == null,
            "a smile or no face leaves lips playing");
        check(LipSyncLinks.Blocker(Doc(Sound(), Face("t5", "cfxf_smile", 0), Face("t6", "cfxf_angry", 200), Face("t7", "cfxf_happysmile", 90)))?.Key == "t7",
            "the first face that silences lips is the one named");
        check(LipSyncLinks.Blocker(Doc(Face("t5", "cfxl_lip_nor1", 0) with { Lane = TimelineLane.LipSync }, Face("t6", "cfxf_angry", 0) with { Magic = "C009" })) == null,
            "only an expression's face counts");
    }

    private static void Follow(Action<bool, string> check)
    {
        var doc = WithLips(out var lips);
        var moved = LipSyncLinks.Settle(doc, TimelineEdits.Move(doc, ["t1"], 10), _ => SoundLength);
        check(Get(moved, lips).Start == 40 - LipSyncLinks.LeadFrames, "lips move with their sound");
        var dragged = LipSyncLinks.Settle(doc, TimelineEdits.Move(doc, [lips], -5), _ => SoundLength);
        check(Get(dragged, "t1").Start == 25 && Get(dragged, lips).Start == 25 - LipSyncLinks.LeadFrames, "moving the lips moves their sound");
        var longer = LipSyncLinks.Settle(doc, doc, _ => 90);
        check(Get(longer, lips).Duration == 90, "lips take their sound's length");
        var unknown = LipSyncLinks.Settle(doc, doc, _ => 0);
        check(ReferenceEquals(unknown, doc), "a sound whose length isn't known yet leaves its lips as they are");
        var gone = LipSyncLinks.Settle(doc, TimelineEdits.Delete(doc, ["t1"]), _ => SoundLength);
        check(gone.Events.All(ev => ev.LipsOf == null), "lips go with their sound");
        var kept = LipSyncLinks.Settle(doc, TimelineEdits.Delete(doc, [lips]), _ => SoundLength);
        check(kept.Events.Length == 1 && LipSyncLinks.CanAdd(kept, Get(kept, "t1")), "deleting the lips leaves the sound, which can get lips again");
        check(ReferenceEquals(LipSyncLinks.Settle(doc, doc, _ => SoundLength), doc), "settled lips settle to the same document");

        // A sound in a group selects as one with it, so dragging its lips moves the whole group.
        var grouped = LipSyncLinks.Add(Doc(Sound() with { Group = "g1" }, Sound("t2", 50) with { Magic = "C012", Lane = TimelineLane.Effect, Group = "g1" },
            Sound("t3", 60)), Sound() with { Group = "g1" }, SoundLength, out var groupLips);
        var groupDragged = LipSyncLinks.Settle(grouped, TimelineEdits.Move(grouped, [groupLips!], -5), _ => SoundLength);
        check(Get(groupDragged, "t1").Start == 25 && Get(groupDragged, "t2").Start == 45 && Get(groupDragged, "t3").Start == 60 &&
              Get(groupDragged, groupLips!).Start == 25 - LipSyncLinks.LeadFrames, "dragging the lips of a grouped sound moves its group with it, nothing else");

        // Read back in start order, lips can come before their sounds: deleting one sound takes only its lips, the rest stay on theirs.
        var lip = Get(doc, lips);
        var ahead = Doc(lip with { Key = "t3", LipsOf = "t1" }, lip with { Key = "t4", LipsOf = "t2" }, Sound(), Sound("t2", 60));
        var soundGone = LipSyncLinks.Settle(ahead, TimelineEdits.Delete(ahead, ["t2"]), _ => SoundLength);
        check(soundGone.Events.Select(ev => ev.Key).SequenceEqual(["t3", "t1"]) && Get(soundGone, "t3") is { LipsOf: "t1" } kept1 &&
              kept1.Start == 30 - LipSyncLinks.LeadFrames, "lips ahead of their sound: a deleted sound's lips go, the others stay on their sound");
        var firstGone = LipSyncLinks.Settle(ahead, TimelineEdits.Delete(ahead, ["t1"]), _ => SoundLength);
        check(firstGone.Events.Select(ev => ev.Key).SequenceEqual(["t4", "t2"]) && Get(firstGone, "t4") is { LipsOf: "t2" } kept2 &&
              kept2.Start == 60 - LipSyncLinks.LeadFrames, "lips ahead of their sound: deleting the first sound leaves the second's lips on it");
    }

    private static void Editing(Action<bool, string> check)
    {
        var editor = Editor(Doc(Sound()));
        check(editor.AddLipSync("t1") && editor.Document.Events.Length == 2 && editor.Primary is { } lips &&
              Get(editor.Document, lips).LipsOf == "t1", "Add lip sync places the lips and selects them");
        var steps = editor.History.UndoCount;
        editor.Select("t1");
        check(editor.DeleteSelection() && editor.Document.Events.Length == 0 && editor.History.UndoCount == steps + 1,
            "deleting the sound takes its lips in the same undo step");
        check(editor.Undo() && editor.Document.Events.Length == 2 && editor.Document.Events.Any(ev => ev.LipsOf == "t1"),
            "undo brings the sound back with its lips, linked");
        editor.Select("t1");
        check(editor.MoveSelectionTo(100) && LipSyncLinks.LipsFor(editor.Document, "t1")!.Start == 100 - LipSyncLinks.LeadFrames,
            "moving the sound in the editor moves its lips in the same step");
        check(!editor.AddLipSync("t1"), "a sound with lips gets no second lips");
    }

    private static void CopyRules(Action<bool, string> check)
    {
        var editor = Editor(WithLips(out var lips));
        editor.Select("t1");
        check(editor.DuplicateSelection() && editor.Document.Events.Count(ev => ev.LipsOf != null) == 1, "a duplicated sound brings no lips");
        var before = editor.Document;
        editor.Select(lips);
        check(!editor.CanDuplicateSelection && !editor.DuplicateSelection() && ReferenceEquals(editor.Document, before), "lips don't duplicate");
        check(!editor.Copy(), "lips alone don't copy");
        var both = Editor(WithLips(out var bothLips));
        both.Select("t1");
        both.Select(bothLips, ctrl: true);
        check(both.CanDuplicateSelection && both.DuplicateSelection() && both.Document.Events.Count(ev => ev.Magic == "C063") == 2 &&
              both.Document.Events.Count(ev => ev.LipsOf != null) == 1, "a sound selected with its lips duplicates, without the lips");
        editor.Select("t1");
        editor.Select(lips, ctrl: true);
        editor.Copy();
        check(editor.Paste() && editor.Document.Events.Count(ev => ev.LipsOf != null) == 1, "pasting a sound with its lips pastes no lips");
    }

    private static void Fields(Action<bool, string> check)
    {
        var doc = WithLips(out var lips);
        var louder = TimelineEdits.Replace(doc, Get(doc, lips) with { MouthOpen = 1.5f });
        check(!ReferenceEquals(louder, doc) && Get(louder, lips).MouthOpen == 1.5f, "Mouth open alone is an edit");
        check(Get(TimelineEdits.Replace(doc, Get(doc, lips) with { MouthOpen = 3 }), lips).MouthOpen == 2f &&
              Get(TimelineEdits.Replace(doc, Get(doc, lips) with { MouthOpen = -.1f }), lips).MouthOpen == 0, "Mouth open stays within 0 to 200 %");
        check(Get(TimelineEdits.Replace(doc, Get(doc, lips) with { LipsOf = "t9" }), lips).LipsOf == "t1", "an edit doesn't move lips to another sound");
    }

    private static void NotAFace(Action<bool, string> check, Action<Action, string> reject)
    {
        var doc = WithLips(out var lips) with { FacePack = "test/ring" };
        var resident = ImmutableHashSet<string>.Empty;
        check(TimelineEdits.PackOf(doc, Get(doc, lips), resident) == null && MixedFaces.Needs(doc, resident).Faces.IsEmpty,
            "lips not made yet are no face from any set");
        reject(() => LipSyncLinks.RequireMade(doc), "a timeline whose lips weren't made is never written");
        LipSyncLinks.RequireMade(Doc(Sound()));
        check(true, "a timeline without lips to make writes");
    }
}
