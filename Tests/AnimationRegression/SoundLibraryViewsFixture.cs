using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui;
using InstantEdit.Ui.SoundLibrary;

/// <summary>The Sound library window's list, banners and footer state, and the sound it shows for an edit, without ImGui.</summary>
internal static class SoundLibraryViewsFixture
{
    private const string Library = "Spell Pack";
    private const string Rain = "sound/spellpack/rain.scd", Thunder = "sound/spellpack/thunder_set.scd", Wind = "sound/spellpack/wind/gust.scd";
    private const string Shared = "sound/spellpack/shared.scd", Optioned = "sound/spellpack/optioned.scd";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var texts = new List<string>();
        Counts(check, texts);
        Lists(check, texts);
        BannersAndSave(check, texts);
        PlaceBatches(check, texts);
        Shown(check);
        check(texts.All(text => !text.Contains("...", StringComparison.Ordinal) && !text.Contains('…')), "SoundLibraryViews: the window's texts never use an ellipsis");
    }

    // A root that doesn't exist: nothing here reads the library's files. Sorted by game path, as a read gives them.
    private static SoundLibraryContents Contents(string? problem = null) =>
        new("spell_pack", Library, Path.Combine(Path.GetTempPath(), "ie-sound-library-views-" + Guid.NewGuid().ToString("N")),
            [File(Optioned, SoundLibraryBlock.InOptions), File(Rain), File(Shared, SoundLibraryBlock.Shared), File(Thunder), File(Wind)], problem);

    private static SoundLibraryFile File(string gamePath, SoundLibraryBlock block = SoundLibraryBlock.None) =>
        new(gamePath, gamePath.Replace('/', '\\'), Path.Combine(Path.GetTempPath(), "ie-missing", Path.GetFileName(gamePath)), "", block);

    private static TimelineSoundEdit SomeEdit => new([new TimelineSoundAlternative("o0", 0, null, 100, 0, 0, 0.5f, null)], false);

    /// <summary>A random set of 17 sounds, one more than the game plays.</summary>
    private static byte[] Seventeen()
    {
        var model = ScdModel.Read(ScdModelFixture.RandomSet(16));
        ScdEdits.Add(model, 0, ScdEdits.Clips(AudioFixture.Template())[0], maxSounds: 17);
        return model.Write();
    }

    private static void Counts(Action<bool, string> check, List<string> texts)
    {
        var sixteen = SoundLibraryViews.Facts(ScdModel.Read(ScdModelFixture.RandomSet(16)));
        var seventeen = SoundLibraryViews.Facts(ScdModel.Read(Seventeen()));
        var oneShot = SoundLibraryViews.Facts(ScdModel.Read(AudioFixture.Template()));
        check(SoundLibraryViews.CountText(sixteen) == "16 sounds" && sixteen is { PastPlayed: false } &&
              SoundLibraryViews.CountText(seventeen) == "17 sounds" && seventeen is { PastPlayed: true },
            "SoundLibraryViewsCounts: a random set says how many sounds it has, and one past 16 is marked");
        check(SoundLibraryViews.CountText(oneShot) == "1 sound" && oneShot is { PastPlayed: false }, "SoundLibraryViewsCounts: a one-shot is one sound");
        check(SoundLibraryViews.CountText(new SoundFileFacts(3, ScdSound.GroupRandom, 4, false)) == "3 sounds in file" &&
              SoundLibraryViews.CountText(new SoundFileFacts(1, ScdSound.Cycle, 2, false)) == "Cycle" && SoundLibraryViews.CountText(null) == "",
            "SoundLibraryViewsCounts: a file with several sound entries says so, a cycle is named, an unread file says nothing");
        check(SoundLibraryViews.Editable(ScdSound.Normal) && SoundLibraryViews.Editable(ScdSound.GroupRandom) && !SoundLibraryViews.Editable(ScdSound.Cycle) &&
              !SoundLibraryViews.Editable(ScdSound.Empty), "SoundLibraryViewsCounts: only one-shots and random sets get controls");
        texts.AddRange(["16 sounds", "1 sound", "3 sounds in file", "Cycle", SoundLibraryViews.CantEdit, SoundLibraryViews.DropHint]);
    }

    private static void Lists(Action<bool, string> check, List<string> texts)
    {
        var edits = new SoundLibraryEdits(Contents(), _ => false);
        var facts = new Dictionary<string, SoundFileFacts?>(StringComparer.OrdinalIgnoreCase)
        {
            [Rain] = new SoundFileFacts(1, ScdSound.Normal, 1, false),
            [Thunder] = new SoundFileFacts(1, ScdSound.GroupRandom, 17, true),
        };
        edits.SetEdit(new TimelineSoundKey(Rain, 0), SomeEdit);
        edits.Remove(Wind);
        var converting = edits.StartAdd("Drizzle.wav");
        var failed = edits.StartAdd("Broken.mp3");
        edits.FailAdd(failed, "Download the sound tools in Settings to use this file type.");
        var groups = SoundLibraryViews.Groups(edits, path => facts.GetValueOrDefault(path), "");
        var rows = groups.SelectMany(group => group.Rows).ToDictionary(row => row.GamePath, StringComparer.OrdinalIgnoreCase);
        check(groups.Select(group => group.Folder).SequenceEqual(["sound/spellpack", "sound/spellpack/wind"]) &&
              groups[0].Rows.Select(row => row.GamePath).SequenceEqual(groups[0].Rows.Select(row => row.GamePath).Order(StringComparer.OrdinalIgnoreCase)),
            "SoundLibraryViewsList: files are grouped by folder, in path order");
        check(rows[Rain] is { Edited: true, Removed: false, New: false, Count: "1 sound", Warning: false } &&
              rows[Thunder] is { Edited: false, Count: "17 sounds", Warning: true } && rows[Wind] is { Removed: true, Count: "" },
            "SoundLibraryViewsList: an edited file is marked, a set past 16 warns, a file marked for removal shows it");
        check(rows[converting] is { New: true, Converting: true, Count: "Converting", Failed: null } &&
              rows[failed] is { New: true, Converting: false, Count: "Failed", Failed: "Download the sound tools in Settings to use this file type." },
            "SoundLibraryViewsList: new sounds show while converting, and a failed one with why");
        var filtered = SoundLibraryViews.Groups(edits, path => facts.GetValueOrDefault(path), "THUN");
        check(filtered.Length == 1 && filtered[0].Rows.Single().GamePath == Thunder, "SoundLibraryViewsList: the filter matches file names, ignoring case");
        check(!SoundLibraryViews.CanRemove(rows[Optioned]) && SoundLibraryViews.CanRemove(rows[Shared]) && !SoundLibraryViews.CanRemove(rows[Wind]) &&
              SoundLibraryViews.CanRemove(rows[converting]), "SoundLibraryViewsList: Remove is offered except on a file in options or one already marked");
        check(SoundLibraryViews.Folder("sound/a.scd") == "sound" && SoundLibraryViews.Folder("a.scd") == "" && SoundLibraryViews.Folder("sound\\x\\a.scd") == "sound/x",
            "SoundLibraryViewsList: a path's folder");
        texts.AddRange(["Converting", "Failed", "No sounds match.", "No sounds yet.", "Select a sound on the left.", "Removed from the library when you save.",
            "Keep", "Remove", "new", "remove", "Changed", "Add sounds", "Filter", "Revert", "Save", "Saving", "Discard", "Keep editing",
            "Adds audio or video files as new sounds.", "Discards unsaved changes and reloads the library.", "Libraries with Sounds ticked in Settings.",
            "Where the game finds the sound.", "Wait for the save to finish.", "Add, edit or remove sounds in this library.", "Loading library",
            "No library open", "Open one from Settings > Cache > Libraries.", "Sound entry"]);
    }

    private static void BannersAndSave(Action<bool, string> check, List<string> texts)
    {
        var clean = new SoundLibraryEdits(Contents(), _ => false);
        check(SoundLibraryViews.Banners(clean, []).IsEmpty && !SoundLibraryViews.CanSave(clean, false, []), "SoundLibraryViewsSave: nothing pending, nothing to save");
        var refused = new SoundLibraryEdits(Contents("Open Spell Pack in Penumbra once to update it."), _ => false);
        check(SoundLibraryViews.Banners(refused, []).SequenceEqual(["Open Spell Pack in Penumbra once to update it."]),
            "SoundLibraryViewsSave: the library's own problem stands as a banner");

        var edits = new SoundLibraryEdits(Contents(), _ => false);
        edits.SetEdit(new TimelineSoundKey(Rain, 0), SomeEdit);
        check(edits.Dirty && SoundLibraryViews.CanSave(edits, false, []) && !SoundLibraryViews.CanSave(edits, true, []) &&
              !SoundLibraryViews.CanSave(edits, false, ["thunder_set changed in Spell Pack. Revert to reload it."]),
            "SoundLibraryViewsSave: Save waits while a save runs and while a banner stands");
        var adding = edits.StartAdd("Drizzle.wav");
        check(!SoundLibraryViews.CanSave(edits, false, []), "SoundLibraryViewsSave: Save waits for a new sound to finish converting");
        edits.FinishAdd(adding, ScdModelFixture.RandomSet(2));
        check(SoundLibraryViews.CanSave(edits, false, []), "SoundLibraryViewsSave: Save is back once it converted");
        check(!SoundLibraryViews.CanSave(edits, false, [], placing: true) && SoundLibraryViews.Waiting("rain") == "Wait for rain to finish converting.",
            "SoundLibraryViewsSave: Save waits for a sound still being added to a set");
        texts.Add(SoundLibraryViews.Waiting("the sound"));

        edits.SetEdit(new TimelineSoundKey(Optioned, 0), SomeEdit);
        edits.SetEdit(new TimelineSoundKey(Shared, 0), SomeEdit);
        var changed = "thunder_set changed in Spell Pack. Revert to reload it.";
        check(SoundLibraryViews.Banners(edits, [changed, changed]).SequenceEqual([
                "optioned is used by options in Spell Pack, so it can't be changed here.",
                "shared is shared with other paths in Spell Pack, so it can't be changed here.",
                changed]),
            "SoundLibraryViewsSave: an edited file in options or shared stands as a banner, with what the save found, each once");
        var removed = new SoundLibraryEdits(Contents(), _ => false);
        removed.Remove(Shared);
        check(SoundLibraryViews.Banners(removed, []).IsEmpty, "SoundLibraryViewsSave: removing a shared file only takes out its path, with no banner");
        check(SoundLibraryViews.Blocked(File(Optioned, SoundLibraryBlock.InOptions), Library) == "optioned is used by options in Spell Pack, so it can't be changed here." &&
              SoundLibraryViews.Blocked(File(Rain), Library) == null, "SoundLibraryViewsSave: a blocked file says why its controls only show it");
        check(SoundLibraryViews.DiscardQuestion(Library) == "Discard changes to Spell Pack?" &&
              SoundLibraryViews.GoesInto(Library) == "Added to Spell Pack when you save.", "SoundLibraryViewsSave: the question and the new sound's line");
        texts.AddRange([SoundLibraryViews.DiscardQuestion(Library), SoundLibraryViews.GoesInto(Library), SoundLibraryPlanner.Asks(Library),
            SoundLibraryViews.Blocked(File(Shared, SoundLibraryBlock.Shared), Library)!, "Save to library", "Discard changes"]);
    }

    /// <summary>Files picked for a sound's set: one converted at a time, the rest dropped unconverted once the set is full, one line for all.</summary>
    private static void PlaceBatches(Action<bool, string> check, List<string> texts)
    {
        var key = new TimelineSoundKey(Thunder, 0);
        var folder = Path.Combine(Path.GetTempPath(), "picked");
        var four = new SoundPlaceBatch(1, key, null, [.. new[] { "a.wav", "b.wav", "c.wav", "d.wav" }.Select(name => Path.Combine(folder, name))]);
        var first = four.Next();
        var named = four.Name;
        four.Placed("a.wav", true, null);
        var second = four.Next();
        four.Placed("b.wav", false, TimelineWindowViews.SetFullError("b.wav"));
        check(first == Path.Combine(folder, "a.wav") && named == "b.wav" && second == Path.Combine(folder, "b.wav") && four.Next() == null && four.Name == null &&
              four.Note() is { Error: true, Text: "Added 1 of 4 sounds. The game plays at most 16. Not added: b.wav, c.wav, d.wav." },
            "SoundPlaceBatchFull: once the set is full the files left aren't converted, and one line names every file left out");

        var failing = new SoundPlaceBatch(1, key, null, ["a.wav", "b.wav", "c.wav"]);
        while (failing.Next() is { } file)
            failing.Placed(file, file != "b.wav", file == "b.wav" ? "b.wav could not be imported. The file is broken." : null);
        check(failing.Note() is { Error: true, Text: "Added 2 of 3 sounds. b.wav could not be imported. The file is broken." },
            "SoundPlaceBatchFailed: a file that failed is named with why in the batch's one line");

        var all = new SoundPlaceBatch(1, key, null, ["a.wav", "b.wav"]);
        while (all.Next() is { } file)
            all.Placed(file, true, null);
        var cancelled = new SoundPlaceBatch(1, key, null, ["a.wav", "b.wav"]);
        while (cancelled.Next() is { } file)
            cancelled.Placed(file, false, null);
        var one = new SoundPlaceBatch(1, key, "o0", ["a.wav"]);
        one.Placed(one.Next()!, false, "a.wav can't be added.");
        check(all.Note() is { Error: false, Text: "Added 2 sounds." } && cancelled.Note() == null && one.Note() == null,
            "SoundPlaceBatchNote: every file added says so; nothing placed or failed says nothing; one file's own line is the window's");
        texts.AddRange([four.Note()!.Value.Text, all.Note()!.Value.Text, SoundLibraryViews.SavingBlock]);
    }

    private static void Shown(Action<bool, string> check)
    {
        var bytes = Seventeen();
        var shown = new SoundLibraryShown();
        var key = new TimelineSoundKey(Thunder, 0);
        var all = shown.Shown(key, bytes, null, _ => null);
        var version = shown.Version;
        check(all is { Model: not null, Working: false } && all.Ids.Length == 17 && all.Seconds.Length == 17,
            "SoundLibraryShownPast16: a set of 17 as read shows all 17 sounds");
        var initial = TimelineSoundEdits.Initial(ScdModel.Read(bytes), 0);
        var even = TimelineWindowViews.EvenShares(16);
        var trimmed = initial with { Custom = false, Alternatives = [.. initial.Alternatives.Take(16).Select((a, i) => a with { Share = even[i] })] };
        var fixedSet = shown.Shown(key, bytes, trimmed, _ => null);
        var remade = shown.Version;
        check(fixedSet is { Error: null, Working: false, Model: { } model } && fixedSet.Ids.Length == 16 && model.Sounds[0].Entries.Count == 16 &&
              ReferenceEquals(shown.Shown(key, bytes, trimmed, _ => null), fixedSet) && ReferenceEquals(shown.Last(key), fixedSet),
            "SoundLibraryShownPast16: the 17th removed shows 16 sounds, made once for the same edit");
        check(remade > version && shown.Version == remade && SoundLibraryViews.Facts(shown.Last(key)!.Model!) is { Entries: 16, PastPlayed: false },
            "SoundLibraryShownVersion: a sound made again bumps the version the list's cache keys on, the same edit again doesn't, and its facts follow");
        check(shown.Shown(new TimelineSoundKey(Thunder, 3), bytes, null, _ => null) is { Model: null, Error: "The file has no sound at this entry." },
            "SoundLibraryShown: a sound entry the file doesn't have says so");
    }
}
