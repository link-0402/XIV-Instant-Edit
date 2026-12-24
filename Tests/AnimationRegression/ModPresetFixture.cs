using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Apply preset to a mod: the animations read from a mod's meta.json, the clip a row stands for, what of a preset lands, the list's notes and
/// ticks, and a run's saves, failures, retry and cancel. The saves themselves are SilentTwinCommitFixture's and OptionCommitFixture's.
/// </summary>
internal static class ModPresetFixture
{
    private const string Midlander = "chara/human/c0101/animation/a0001/bt_common/";
    private const string Female = "chara/human/c0201/animation/a0001/bt_common/";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Lists(check);
        Names(check);
        Clips(check);
        SavedLayers(check);
        Pinned(check, reject);
        Presets(check);
        Adds(check, reject);
        Notes(check);
        Runs(check);
    }

    private static JsonObject Files(params (string Path, string File)[] files) =>
        new(files.Select(file => KeyValuePair.Create(file.Path, (JsonNode?)JsonValue.Create(file.File))));

    private static JsonObject Option(string? name, params (string Path, string File)[] files)
    {
        var option = new JsonObject { ["Files"] = Files(files) };
        if (name != null)
            option["Name"] = name;
        return option;
    }

    private static JsonObject Group(string name, string type, params JsonObject[] options) =>
        new() { ["Name"] = name, ["Type"] = type, ["Options"] = new JsonArray([.. options]) };

    private static ImmutableArray<ModAnimationGroup> Read(JsonObject meta) => ModAnimationList.Read(meta,
        key => key switch { "emote/step_loop" or "emote/step_start" => "Step dance", "emote/harvest" => "Harvest dance", _ => key.Split('/')[^1] },
        path => path.Contains("c0101") ? [101, 301] : path.Contains("c0201") ? [201, 401] : []);

    private static void Lists(Action<bool, string> check)
    {
        const string loop = "d/loop.pap", loopTwin = SilentTwinMeta.Folder + Midlander + "emote/step_loop.ie01234567.pap";
        var combining = Group("Extras", "Combining", Option("Hat"), Option("Scarf"));
        combining["Containers"] = new JsonArray(Option(null), Option(null, (Midlander + "emote/extra.pap", "x/one.pap")), Option(null, (Midlander + "emote/extra.pap", "x/two.pap")));
        var meta = new JsonObject
        {
            ["DefaultData"] = Option(null, (Midlander + "emote/step_loop.pap", loop), (Midlander + "emote/step_start.pap", "d/start.pap"),
                (Female + "emote/step_loop.pap", loop), ("chara/human/c0101/animation/f0001/resident/face.pap", "d/face.pap"),
                ("chara/weapon/w0101/animation/a0001/wp_common/resident/weapon.pap", "d/weapon.pap"), (Midlander + "emote/bad.pap", "../bad.pap"),
                ("chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl", "d/top.mdl")),
            ["Groups"] = new JsonArray(
                Group("Style", "Single", Option("Slow", (Midlander + "emote/harvest.pap", @"slow\harvest.pap"), (Female + "emote/harvest.pap", "slow/harvest_f.pap")),
                    Option("Fast", (Midlander + "emote/harvest.pap", "fast/harvest.pap"), (Midlander + "emote/step_loop.pap", loop))),
                combining),
        };
        meta = SilentTwinMeta.Place(meta, Midlander + "emote/step_loop.pap", loop, loopTwin).Meta;
        var groups = Read(meta);
        check(groups.Select(group => group.Title).SequenceEqual([ModAnimationList.DefaultTitle, "Style: Slow", "Style: Fast", "Extras"]),
            $"mod animations: one heading per option that maps some, the switch and the (no sounds) options left out ({string.Join(", ", groups.Select(group => group.Title))})");
        if (groups.Length != 4)
            return;
        check(groups[0] is { Group: null, Option: null } && groups[1] is { Group: "Style", Option: "Slow" } && groups[3] is { Group: "Extras", Option: null },
            "mod animations: a heading knows its group and option, a combination only its group");
        check(groups[0].Rows is [{ Name: "Step dance", Key: "emote/step_loop" } step, { Name: "Step dance start", Key: "emote/step_start" }] &&
              step.Files is [{ RelativePath: loop, GamePaths: { Length: 2 } paths }] && paths.Contains(Midlander + "emote/step_loop.pap") && paths.Contains(Female + "emote/step_loop.pap"),
            "mod animations: a file two races share is one file with both game paths; a startup says so; faces, weapons, models and unsafe paths stay out");
        check(groups[0].Rows[0].Races.SequenceEqual(new ushort[] { 101, 201, 301, 401 }), "mod animations: a row lists the races that load any of its paths");
        check(groups[1].Rows is [{ Name: "Harvest dance", Files: { Length: 2 } files }] && files[0].RelativePath == "slow/harvest.pap",
            "mod animations: the races' own files of one animation are one row, its paths in forward slashes");
        check(groups[2].Rows is [{ Files: [{ RelativePath: "fast/harvest.pap" }] }], "mod animations: a file the default files map already isn't listed again under an option");
        check(groups[3].Rows is [{ Files.Length: 2 }], "mod animations: a group's combinations share its heading");
        check(groups.SelectMany(group => group.Rows).Select(row => row.Id).Distinct().Count() == 5 &&
              !groups.SelectMany(group => group.Rows).SelectMany(row => row.Files).Any(file => file.RelativePath.Contains("no_sounds")),
            "mod animations: every row has an id of its own, and no twin is listed");
        check(Read(new JsonObject()).IsEmpty && Read(new JsonObject { ["DefaultData"] = Option(null), ["Groups"] = new JsonArray() }).IsEmpty,
            "mod animations: a mod without animations gives no headings");
    }

    private static void Names(Action<bool, string> check)
    {
        var rows = Read(new JsonObject
        {
            ["DefaultData"] = Option(null, (Midlander + "emote/pose.pap", "a.pap"), (Midlander + "normal/pose.pap", "b.pap"),
                (Midlander.Replace("bt_common", "bt_swd_sld") + "emote/pose.pap", "c.pap"), (Midlander + "emote/other.pap", "d.pap")),
        })[0].Rows.Select(row => row.Name).ToList();
        check(rows.Count == 4 && rows.Distinct().Count() >= 3 && rows.Contains("other") && rows.Any(name => name.Contains("bt_swd_sld")),
            $"mod animations: rows of one name are told apart by their folder ({string.Join(", ", rows)})");
        check(ModAnimationList.RaceOf(Female + "emote/pose.pap") == 201 && ModAnimationList.RaceOf("chara/weapon/w0101/x.pap") == null,
            "mod animations: a game path's race is read from its folder");
    }

    private static void Clips(Action<bool, string> check)
    {
        check(ModAnimationList.BodyClip([("cbem_a", false), ("face", true)], _ => false) == 0, "mod clip: a file's only body clip is it, whatever its name");
        check(ModAnimationList.BodyClip([("cbem_a", false), ("cbem_b", false)], name => name == "cbem_b") == 1, "mod clip: of several, the one its timeline plays");
        check(ModAnimationList.BodyClip([("cbem_a", false), ("cbem_b", false)], _ => false) == null &&
              ModAnimationList.BodyClip([("cbem_a", false), ("cbem_a", false)], _ => true) == null && ModAnimationList.BodyClip([("face", true)], _ => true) == null,
            "mod clip: none for several it can't tell apart, or a face alone");
    }

    private static AnimationEditJournal Saved(string hash, AnimationTimelineEdit edit, string gamePath, string state = "Completed") => new()
    {
        Id = Guid.NewGuid(), State = state, ModDirectory = "Mod", ModRoot = @"D:\Mods\Mod",
        Files = { new AnimationFileChange(gamePath, @"D:\Mods\Mod\a.pap", "Mod", @"D:\Mods\Mod", "a.pap", "old", hash, "", "") },
        Request = new AnimationBakeRequest(Guid.NewGuid(), null!, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline, Timeline: edit),
    };

    private static void SavedLayers(Action<bool, string> check)
    {
        const string path = Midlander + "emote/pose.pap", other = Female + "emote/pose.pap";
        var edit = new AnimationTimelineEdit(false, 0, null, [Offset("m1")], "base");
        var newest = Saved("now", edit, path);
        AnimationEditJournal[] journals = [Saved("now", edit, path, "Undone"), newest, Saved("now", edit, path), Saved("then", edit, path)];
        check(AnimationEditService.SavedModLayers(journals, [other, path], "now") is { GamePath: path, Returns: true } found && ReferenceEquals(found.Journal, newest),
            "mod clip: the layers come back from the newest finished save that wrote the file as it is");
        check(AnimationEditService.SavedModLayers(journals, [path], "changed") == null && AnimationEditService.SavedModLayers(journals, [other], "now") == null,
            "mod clip: none for a file changed since, or saved at another game path");
        check(AnimationEditService.SavedModLayers([Saved("now", edit with { CutSounds = ImmutableDictionary<string, string>.Empty }, path)], [path], "now") is { Returns: false } &&
              AnimationEditService.SavedModLayers([Saved("now", edit with { Motion = [Partner("m1")] }, path)], [path], "now") is { Returns: false },
            "mod clip: an edit that cut sounds or follows a partner stays in the motion");
    }

    private static void Pinned(Action<bool, string> check, Action<Action, string> reject)
    {
        var root = Path.Combine(Path.GetTempPath(), "PinnedMod");
        var file = new PinnedModFile("Mod", root, "Mod", "a/pose.pap", [Midlander + "emote/pose.pap"]);
        check(file.Has((Midlander + "emote/pose.pap").ToUpperInvariant()) && !file.Has(Female + "emote/pose.pap") && file.FullPath() == Path.GetFullPath(Path.Combine(root, "a", "pose.pap")),
            "mod file: stands for its own game paths only, inside its mod");
        reject(() => (file with { RelativePath = "../pose.pap" }).FullPath(), "mod file: a path outside the mod is refused");
    }

    private static MotionLayer Offset(string key, string? name = null, int start = 0, int end = 100) =>
        new(key, MotionLayerKind.Offset, name ?? "Offset " + key, start, end, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, ["j_kubi"],
            [new MotionKey(start, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kubi",
                new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f), Vector3.One)))]);

    private static MotionLayer Partner(string key) => new(key, MotionLayerKind.Link, "Link " + key, 0, 100, 0, 0, 1, PoseComponents.Position, MotionInterpolation.Smooth,
        Link: new MotionLink("j_te_r", Guid.NewGuid(), "j_te_l", "chara/test.pap", 0));

    private static MotionLayer Clipping(string key) => new(key, MotionLayerKind.Fix, "Fix clipping", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Smooth,
        Fix: new MotionFix(MotionFixKind.Clipping));

    private static MotionLayer Impact(string key) => new(key, MotionLayerKind.Impact, "Impact 1", 0, 100, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position,
        MotionInterpolation.Smooth, Impact: new MotionImpact(ImpactAreas.Breasts, Sound: new StrokeSound("sound/test/hit.scd")));

    private static LayerPreset Preset(params MotionLayer[] layers) => new("Mine", 100, null, [.. layers], DateTime.UtcNow);

    private static void Presets(Action<bool, string> check)
    {
        check(ModPresetLayers.Usable(Preset(Offset("m1"), Partner("m2"))) is { Layers: [{ Key: "m1" }], Partner: 1 }, "mod preset: partner layers are left out");
        check(ModPresetLayers.NeedsBody([Clipping("m1")]) && !ModPresetLayers.NeedsBody([Offset("m1")]) && ModPresetLayers.NeedsSkin([Impact("m1")]) && !ModPresetLayers.NeedsSkin([Clipping("m1")]),
            "mod preset: only Fix clipping needs the body, only impacts the skin");
        check(ModPresetLayers.Applied([(MotionLayerKind.Offset, "A"), (MotionLayerKind.Swing, "B")], [Offset("m1", "A")]) &&
              !ModPresetLayers.Applied([(MotionLayerKind.Offset, "A")], [Offset("m1", "A"), Offset("m2", "A")]) && !ModPresetLayers.Applied([(MotionLayerKind.Offset, "A")], []),
            "mod preset: applied means a layer of the same kind and name for each of the preset's");
    }

    private static void Adds(Action<bool, string> check, Action<Action, string> reject)
    {
        var doc = new TimelineDocument(200, 200, null, [], 5) with { Motion = [Offset("m1", "Old", 0, 200)] };
        var body = new ClipBody(ClipBody.CurrentVersion, [], null, Vector3.Zero, []);
        var skin = new ImpactBody([]);
        var preset = Preset(Offset("m1", "New", 10, 50), Clipping("m2"), Impact("m3"));
        var added = ModPresetLayers.Add(doc, preset, preset.Layers, body, skin);
        check(added.Motion is [{ Name: "Old" }, { Name: "New", Start: 20, End: 100 }, { Fix.Body: not null }, { Impact: { Body: not null, Sound: null } }],
            "mod preset: the layers land after the clip's own, stretched to its length, with the body and skin read and no hit sound");
        check(added.Motion.Select(layer => layer.Key).Distinct().Count() == 4, "mod preset: every layer has a key of its own");
        reject(() => ModPresetLayers.Add(doc with { Motion = [.. Enumerable.Range(0, MotionEvaluator.MaxLayers).Select(i => Offset("x" + i))] }, preset, preset.Layers, body, skin),
            "mod preset: a clip already at the most layers is refused");
    }

    private static ModAnimationRow Row(string name, params string[] files) =>
        new(name, name, "emote/" + name, [.. files.Select(file => new ModAnimationFile(file, [Midlander + "emote/" + name + ".pap"]))], [101]);

    private static void Notes(Action<bool, string> check)
    {
        var (step, spin, pair, open) = (Row("step", "a.pap"), Row("spin", "b.pap"), Row("pair", "c.pap", "d.pap"), Row("open", "e.pap"));
        var list = new ModPresetList([new ModAnimationGroup(ModAnimationList.DefaultTitle, null, null, [step, spin, pair, open])]);
        ImmutableArray<MotionLayer> layers = [Offset("m1", "New")];
        string? Blocked(ModAnimationRow row) => row == open ? "Open" : null;
        check(list.Rows.All(row => list.Note(row, layers, _ => null) == null && list.Seconds(row) == null) && list.CanTick(step, Blocked),
            "mod list: a file not read yet has no note and can be ticked");
        list.Post("a.pap", new ModAnimationInfo(5.3f, [(MotionLayerKind.Offset, "New")], false, null));
        list.Post("b.pap", ModAnimationInfo.Unusable("No skeleton", 2));
        list.Post("c.pap", new ModAnimationInfo(4, [(MotionLayerKind.Swing, "Old"), (MotionLayerKind.Offset, "Old")], true, null));
        list.Post("d.pap", ModAnimationInfo.Unusable("Several"));
        check(list.Note(step, layers, Blocked) is { Problem: false } && list.Applied(step, layers) && !list.Applied(step, [Offset("m1", "Else")]),
            "mod list: a row knows the preset it has applied already, which is no problem, from one it hasn't");
        check(list.Note(spin, layers, Blocked) is { Text: "No skeleton", Problem: true } && !list.CanTick(spin, Blocked) && list.Seconds(spin) == 2,
            "mod list: a file that can't be used says why and can't be ticked");
        check(list.Note(pair, layers, Blocked) is { Problem: true } && list.CanTick(pair, Blocked) && list.Files(pair) is [{ RelativePath: "c.pap" }],
            "mod list: a row with one usable file saves that one");
        check(list.Note(open, layers, Blocked) is { Text: "Open", Problem: true } && !list.CanTick(open, Blocked), "mod list: a blocked row can't be ticked");
        list.TickAll(layers, Blocked);
        check(list.Chosen(Blocked).SequenceEqual([pair]), "mod list: All leaves out what can't be saved and what has the preset already");
        list.Tick(step, true);
        check(list.Chosen(Blocked).SequenceEqual([step, pair]), "mod list: a row with the preset already can still be ticked");
        var again = new ModPresetList(list.Groups);
        again.TakeTicks(list);
        list.TickNone();
        check(list.Chosen(Blocked).IsEmpty && again.Chosen(_ => null).SequenceEqual([step, pair]), "mod list: None clears the ticks, a list read again keeps them");
    }

    private static void Runs(Action<bool, string> check)
    {
        var (step, pair, spin) = (Row("step", "a.pap"), Row("pair", "b.pap", "c.pap"), Row("spin", "d.pap"));
        (ModAnimationRow, ImmutableArray<ModAnimationFile>)[] rows = [(step, step.Files), (pair, pair.Files), (spin, spin.Files)];
        var saves = new List<(string File, Guid Batch)>();
        var bad = new HashSet<string> { "c.pap" };
        var redraws = 0;
        ModPresetRun? run = null;
        var during = new List<ModPresetState>();
        run = new ModPresetRun(rows, (row, file, batch, _) =>
        {
            during.Add(run!.Find(row)!.Value.State);
            saves.Add((file.RelativePath, batch));
            return file.RelativePath == "d.pap" && bad.Contains("d.pap") ? throw new IOException("Broken.") : Task.FromResult(bad.Contains(file.RelativePath) ? "Changed." : null);
        }, () => { redraws++; return Task.CompletedTask; });
        check(run is { Running: false, Saved: 0, AnySaved: false, Total: 3 } && run.Find(step)!.Value.State == ModPresetState.Waiting && run.Find(Row("else", "z.pap")) == null,
            "mod run: nothing is saved before it starts, and a row outside it has no state");
        run.Start();
        run.Ended.GetAwaiter().GetResult();
        check(saves.Select(save => save.File).SequenceEqual(["a.pap", "b.pap", "c.pap", "d.pap"]) && saves.All(save => save.Batch == run.Batch) && during.All(state => state == ModPresetState.Saving),
            "mod run: every file is saved in turn under one batch, its row shown as saving");
        check(run is { Saved: 2, Failed: 1, AnySaved: true } && run.Find(pair) is (ModPresetState.Failed, "Changed.") && run.Find(spin)!.Value.State == ModPresetState.Saved && redraws == 1,
            "mod run: a failed file fails its row and stops none after it, and one redraw follows");

        saves.Clear();
        bad.Clear();
        run.Start();
        run.Ended.GetAwaiter().GetResult();
        check(saves.Select(save => save.File).SequenceEqual(["c.pap"]) && run is { Saved: 3, Failed: 0 } && redraws == 2, "mod run: Try again saves only what isn't saved");

        bad.UnionWith(["a.pap", "b.pap", "c.pap", "d.pap"]);
        var failing = new ModPresetRun(rows, (_, file, _, _) => file.RelativePath == "d.pap" ? throw new IOException("Broken.") : Task.FromResult<string?>("Changed."),
            () => { redraws++; return Task.CompletedTask; });
        failing.Start();
        failing.Ended.GetAwaiter().GetResult();
        check(failing is { Saved: 0, Failed: 3, AnySaved: false } && failing.Find(spin) is (ModPresetState.Failed, "Broken.") && redraws == 2,
            "mod run: a thrown error is the row's reason, and nothing saved redraws nothing");

        ModPresetRun? stopped = null;
        stopped = new ModPresetRun(rows, (_, file, _, token) =>
        {
            if (file.RelativePath == "b.pap")
            {
                stopped!.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult<string?>(null);
        }, () => Task.CompletedTask);
        stopped.Start();
        stopped.Ended.GetAwaiter().GetResult();
        check(stopped is { Saved: 1, Failed: 0, Running: false } && stopped.Find(pair)!.Value.State == ModPresetState.Waiting && stopped.Find(spin)!.Value.State == ModPresetState.Waiting,
            "mod run: Cancel keeps what is saved and leaves the rest waiting, not failed");
    }
}
