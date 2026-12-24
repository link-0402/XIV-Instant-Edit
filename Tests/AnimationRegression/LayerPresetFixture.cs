using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>Layer presets: the library's files, what a save keeps, and how a load lands on a clip of another length.</summary>
internal static class LayerPresetFixture
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    public static void Run(Action<bool, string> check)
    {
        Library(check);
        Files(check);
        Defaults(check);
        Workspaces(check);
        Kept(check);
        Scaled(check);
        Landing(check);
    }

    private static void Library(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-layer-presets-regression-" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnings = new List<string>();
            var library = new LayerPresetLibrary(temp, warnings.Add);
            check(library.List.Count == 0 && library.Get("Walk") == null && !Directory.Exists(temp), "presets: a new library is empty and makes no folder until a save");

            var partner = Guid.Parse("5d0c7a8e-2b41-4f6e-9a13-c84e1f07b2d9");
            var preset = new LayerPreset("  Walk ", 100, partner, Mixed(), new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc));
            var saved = library.Save(preset, false, out var error);
            var again = new LayerPresetLibrary(temp, warnings.Add);
            var back = again.Get("WALK");
            check(saved && error == null && again.List.SequenceEqual([new LayerPresetEntry("Walk", preset.Layers.Length)]) && back != null &&
                  back.Name == "Walk" && back.Length == 100 && back.Workspace == partner && back.SavedUtc == preset.SavedUtc &&
                  JsonSerializer.Serialize(back.Layers, Json) == JsonSerializer.Serialize(preset.Layers, Json) && warnings.Count == 0,
                "presets: a saved preset is trimmed, kept in its file and read back by a new library with every layer field, ignoring case" + Failed(error));

            check(!library.Save(preset with { Name = "walk" }, false, out var clash) && clash != null && library.Get("Walk")!.Name == "Walk",
                "presets: saving under a name that exists in another case is refused without replace");
            check(library.Save(preset with { Name = "walk", Layers = [Offset("m1", 0, 10)] }, true, out _) &&
                  library.List.SequenceEqual([new LayerPresetEntry("walk", 1)]) && Directory.GetFiles(temp, "*.json").Length == 1 &&
                  new LayerPresetLibrary(temp, warnings.Add).List.SequenceEqual([new LayerPresetEntry("walk", 1)]),
                "presets: replacing 'Walk' with 'walk' keeps one preset and one file, under the new name");

            var refused = new[] { "", "   ", new string('a', LayerPresetLibrary.MaxName + 1) }
                .Where(name => library.Save(preset with { Name = name }, true, out var why) || why == null).ToArray();
            check(refused.Length == 0 && !library.Save(preset with { Name = "Empty", Layers = [] }, true, out var empty) && empty != null,
                "presets: an empty or too long name and a preset without layers are refused with a message" + Failed(string.Join('|', refused)));

            library.Save(preset with { Name = "zed" }, false, out _);
            library.Save(preset with { Name = "Alpha" }, false, out _);
            check(library.Delete("ZED") && !library.Delete("zed") && library.Get("zed") == null &&
                  new LayerPresetLibrary(temp, warnings.Add).List.Select(entry => entry.Name).SequenceEqual(["Alpha", "walk"]) &&
                  Directory.GetFiles(temp, "*.json").Length == 2,
                "presets: a deleted preset leaves the list and its file, and deleting it again does nothing");
            check(new LayerPresetLibrary(null).Save(preset, false, out _) && warnings.Count == 0, "presets: without a folder a preset is kept in memory");
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, true);
        }
    }

    private static void Files(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-layer-presets-regression-" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnings = new List<string>();
            var library = new LayerPresetLibrary(temp, warnings.Add);
            var preset = new LayerPreset("x", 100, null, [Offset("m1", 0, 10), Offset("m2", 10, 20)], DateTime.UtcNow);
            var names = new[] { "a/b", "a_b", "A_B.", "CON", "nul.txt", "x:y*z?" };
            var saved = names.All(name => library.Save(preset with { Name = name }, false, out _));
            var read = new LayerPresetLibrary(temp, warnings.Add);
            check(saved && LayerPresetLibrary.FileStem("CON") == "_CON" && LayerPresetLibrary.FileStem("a/b") == "a_b" && LayerPresetLibrary.FileStem("...") == "preset" &&
                  Directory.GetFiles(temp, "*.json").Length == names.Length && names.All(name => read.Get(name) is { } kept && kept.Name == name.Trim()) && warnings.Count == 0,
                "preset files: names that share a file name, hold characters a file can't or are device names each get a file of their own and read back");

            var file = Directory.GetFiles(temp, "*.json").First(path => Path.GetFileName(path) == "a_b.json");
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            var layers = node["Layers"]!.AsArray();
            var removed = JsonNode.Parse(layers[0]!.ToJsonString())!;
            removed["Kind"] = 13;
            var unknown = JsonNode.Parse(layers[0]!.ToJsonString())!;
            unknown["Kind"] = 200;
            var invalid = JsonNode.Parse(layers[0]!.ToJsonString())!;
            invalid["End"] = -5;
            layers.Add(removed);
            layers.Add(unknown);
            layers.Add(invalid);
            layers.Add(JsonValue.Create(5));
            File.WriteAllText(file, node.ToJsonString());
            File.WriteAllText(Path.Combine(temp, "broken.json"), "{ not json");
            File.WriteAllText(Path.Combine(temp, "future.json"), new JsonObject { ["Format"] = 99, ["Name"] = "Future", ["Length"] = 100, ["Layers"] = new JsonArray() }.ToJsonString());
            var none = JsonNode.Parse(node.ToJsonString())!;
            none["Name"] = "Nothing";
            none["Layers"] = new JsonArray(JsonNode.Parse(removed.ToJsonString()));
            File.WriteAllText(Path.Combine(temp, "nothing.json"), none.ToJsonString());
            var dup = JsonNode.Parse(node.ToJsonString())!;
            File.WriteAllText(Path.Combine(temp, "zz copy.json"), dup.ToJsonString());
            File.WriteAllText(Path.Combine(temp, "ignored.txt"), "{ not json");

            warnings.Clear();
            var partial = new LayerPresetLibrary(temp, warnings.Add);
            check(partial.Get("a/b") is { Layers.Length: 2 } && partial.List.Count == names.Length && partial.Get("Future") == null && partial.Get("Nothing") == null &&
                  warnings.Count == 5,
                $"preset files: a bad file, another format, a file of only unknown layers or a second file of a name is skipped, and unknown, removed or invalid layers are left out, each with a warning ({warnings.Count})");
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, true);
        }
    }

    /// <summary>Every layer the menus add, fresh, on a body and a face, and a clip too short to scale from, read back after a restart.</summary>
    private static void Defaults(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-layer-presets-regression-" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnings = new List<string>();
            var library = new LayerPresetLibrary(temp, warnings.Add);
            var face = TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 1, 150);
            var saved = new List<string>();
            foreach (var start in new[] { new TimelineDocument(100, 100, null, [], 1), face })
            {
                var doc = start;
                foreach (var kind in Enum.GetValues<MotionLayerKind>().Where(kind => kind != MotionLayerKind.Fix))
                    doc = MotionEdits.Add(doc, kind, 10, 60, out _, out _);
                foreach (var fix in Enum.GetValues<MotionFixKind>())
                    doc = MotionEdits.AddFix(doc, new MotionFix(fix, Hand: fix == MotionFixKind.HandShape ? new MotionHand(MotionHandSide.Right, "fist") : null), out _, out _);
                var name = doc.Face == null ? "Body" : "Face";
                var preset = new TimelineEditor(doc).PresetOf(name);
                string? error = null;
                if (preset != null && library.Save(preset, false, out error))
                    saved.Add($"{name} {preset.Layers.Length}");
                else
                    saved.Add($"{name} refused: {error ?? "nothing kept"}");
            }
            var shortClip = new TimelineEditor(new TimelineDocument(1, 1, null, [], 2) with { Motion = [Offset("m1", 0, 1)] }).PresetOf("Short");
            var shortSaved = shortClip != null && library.Save(shortClip, false, out _);
            var read = new LayerPresetLibrary(temp, warnings.Add);
            var back = read.List.Select(entry => $"{entry.Name} {entry.Layers}").ToArray();
            check(saved.All(line => !line.Contains("refused", StringComparison.Ordinal)) && back.SequenceEqual([.. saved.Order(StringComparer.OrdinalIgnoreCase), "Short 1"]) &&
                  shortSaved && shortClip!.Length == TimelineDocument.MinLength && warnings.Count == 0,
                "preset files: every fresh layer the menus add on a body or face, and a clip shorter than two frames, saves and reads back whole" +
                Failed($"{string.Join('|', saved)} / {string.Join('|', back)} / {string.Join('|', warnings)}"));
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, true);
        }
    }

    /// <summary>A preset saved in another workspace lands as a paste from there does: an impact without its skin and hit sound.</summary>
    private static void Workspaces(Action<bool, string> check)
    {
        var impact = new MotionLayer("m1", MotionLayerKind.Impact, "Impact 1", 0, 100, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Impact: new MotionImpact(ImpactAreas.Breasts, Sound: new StrokeSound("sound/test/hit.scd"), Body: new ImpactBody([])));
        var mine = new LayerPreset("Mine", 100, null, [impact], DateTime.UtcNow);
        var partner = mine with { Workspace = Guid.Parse("a3f19c62-7e05-4d8b-b1c4-2f6e90d7a815") };
        var own = new TimelineEditor(new TimelineDocument(100, 100, null, [], 1));
        var other = new TimelineEditor(new TimelineDocument(100, 100, null, [], 1));
        check(own.LoadPreset(mine) && own.Document.Motion is [{ Impact: { Body: not null, Sound: not null } }] &&
              other.LoadPreset(partner) && other.Document.Motion is [{ Impact: { Body: null, Sound: null } }],
            "preset load: from your own workspace an impact keeps its skin and sound, from a partner's it comes without them");
    }

    private static void Kept(Action<bool, string> check)
    {
        var body = new ClipBody(ClipBody.CurrentVersion, [], null, Vector3.Zero, []);
        var keysLayer = Offset("m1", 0, 100) with { Timing = new MotionKeyTiming() };
        var match = Fix("m2", new MotionFix(MotionFixKind.MatchLoop), 0, 20);
        var clipping = Fix("m3", new MotionFix(MotionFixKind.Clipping, Body: body), 0, 100) with { Sync = "twins" };
        var offset = Offset("m4", 10, 40, 20);
        var doc = new TimelineDocument(100, 100, null, [], 5) with { Motion = [keysLayer, match, clipping, offset] };

        var kept = TimelineEditor.PresetLayers(doc.Motion);
        var hit = new MotionLayer("m9", MotionLayerKind.Impact, "Impact 1", 0, 100, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Impact: new MotionImpact(ImpactAreas.Breasts, Sound: new StrokeSound("sound/test/hit.scd"), Body: new ImpactBody([])));
        check(TimelineEditor.PresetLayers([hit]) is [{ Impact: { Body: null, Sound: not null } }], "preset save: an impact loses the skin read from its body, keeps its sound");
        check(kept is [{ Key: "m3", Fix.Body: null, Sync: null }, { Key: "m4" }],"preset save: the Motion keys and Match layers stay out, a Fix clipping layer loses its body and sync");

        var editor = new TimelineEditor(doc);
        var all = editor.PresetOf(" Mine ");
        check(all is { Name: "Mine", Length: 100, Workspace: null, Layers.Length: 2 } && editor.LastError == null, "preset save: a preset of all layers keeps the clip's length and workspace");
        check(editor.PresetOf("One", "m4") is { Layers: [{ Key: "m4" }] } && editor.PresetOf("Keys", "m1") == null && editor.LastError != null &&
              new TimelineEditor(doc with { Motion = [keysLayer, match] }).PresetOf("None") == null,
            "preset save: one layer saves alone; a Motion keys layer alone or a clip of only clip-bound layers is refused with a message");
    }

    private static void Scaled(Action<bool, string> check)
    {
        var layer = Offset("m1", 20, 60, 30, 50) with { FadeIn = 4, FadeOut = 6, Reach = 7, Weights = [new MotionWeight(25, .5f), new MotionWeight(40, 1)] };
        var whole = Offset("m2", 0, 100, 0, 99) with { FadeIn = 1 };
        var doc = new TimelineDocument(100, 100, null, [], 3) with { Motion = [layer, whole] };
        var editor = new TimelineEditor(doc);
        editor.AddFix(new MotionFix(MotionFixKind.CloseLoop));
        var preset = editor.PresetOf("Stretch")!;

        var target = new TimelineEditor(new TimelineDocument(250, 250, null, [], 1) with { Motion = [Offset("m1", 0, 30)] });
        var before = target.Document;
        var loaded = target.LoadPreset(preset);
        var motion = target.Document.Motion;
        check(loaded && motion.Length == 4 && motion[0].Key == "m1" && motion.Skip(1).All(item => item.Key != "m1") && target.SelectedLayer == motion[1].Key &&
              target.LastNotice == null && target.LastError == null,
            "preset load: the layers come after the clip's own with new keys, the first selected, nothing left out");
        check(motion[1] is { Start: 50, End: 150, FadeIn: 10, FadeOut: 15, Reach: 7 } && motion[1].Keys.Select(key => key.Frame).SequenceEqual([75, 125]) &&
              motion[1].Weights.Select(weight => weight.Frame).SequenceEqual([63, 100]),
            "preset load: a layer at 20-60 of 100 frames lands at 50-150 of 250, its fades, keys and weight points scaled, its reach not");
        check(motion[2] is { Start: 0, End: 250 } && motion[3] is { Fix.Kind: MotionFixKind.CloseLoop, End: 250 } close && close.End - close.Start == 8,
            "preset load: a whole-clip layer covers the whole clip and a Close loop sits on its end at its own length");
        check(target.Undo() && target.Document.Motion is [{ Key: "m1" }] && target.Document.Length == before.Length, "preset load: one undo step takes it back");

        var shrunk = new TimelineEditor(new TimelineDocument(5, 5, null, [], 1));
        var shrunkLoaded = shrunk.LoadPreset(preset);
        string? invalid = null;
        foreach (var item in shrunk.Document.Motion)
        {
            try { MotionEvaluator.Validate(item); }
            catch (InvalidDataException e) { invalid ??= $"{item.Key}: {e.Message}"; }
            if (item.End > 5)
                invalid ??= $"{item.Key} ends at {item.End}";
        }
        check(shrunkLoaded && shrunk.Document.Motion.Length == 3 && invalid == null, "preset load: onto 5 frames from 100 every layer stays valid inside the clip" + Failed(invalid));

        var resized = TimelineEdits.SetLength(doc, 250, true);
        check(JsonSerializer.Serialize(resized.Motion, Json) == JsonSerializer.Serialize(TimelineEdits.ScaledLayers(doc.Motion, 100, 250), Json) &&
              TimelineEdits.ScaledLayers(doc.Motion, 100, 100) == doc.Motion,
            "preset load: layers scale exactly as a length change that scales events does");

        // A layer may end past the clip, where its motion does: cut back to the new end, its fades and weight points come inside with it.
        var past = Offset("m1", 0, 102, 30) with { FadeIn = 52, FadeOut = 50, Weights = [new MotionWeight(10, .5f), new MotionWeight(102, 1)] };
        var halved = TimelineEdits.ScaledLayers([past], 100, 50).Single();
        string? broken = null;
        try { MotionEvaluator.Validate(halved); }
        catch (InvalidDataException e) { broken = e.Message; }
        check(broken == null && halved is { End: 50, FadeIn: 26, FadeOut: 24 } && halved.Weights.Select(weight => weight.Frame).SequenceEqual([5, 50]),
            "scaled layers: one ending past the clip stays valid at the new end" + Failed(broken));
    }

    private static void Landing(Action<bool, string> check)
    {
        var preset = new LayerPreset("Sync", 100, null, [Offset("m1", 0, 50, 10) with { Sync = "twins" }], DateTime.UtcNow);
        var editor = new TimelineEditor(new TimelineDocument(100, 100, null, [], 2) with { Motion = [Offset("m1", 0, 10)] });
        check(editor.LoadPreset(preset) && editor.Document.Motion is [_, { Sync: null } added] && added.Key != "m1",
            "preset load: a loaded layer gets a new key and no sync");

        var full = new TimelineDocument(100, 100, null, [], 1) with { Motion = [.. Enumerable.Range(1, MotionEvaluator.MaxLayers - 1).Select(i => Offset("m" + i, 0, 10))] };
        var crowded = new TimelineEditor(full);
        var two = preset with { Layers = [Offset("m1", 0, 10), Offset("m2", 0, 10)] };
        check(!crowded.LoadPreset(two) && ReferenceEquals(crowded.Document, full) && crowded.LastError != null,
            "preset load: past the layer limit nothing is added, with a message");

        var face = new TimelineEditor(TimelineFace.Open(new TimelineDocument(150, 150, null, [], 1), 0, 1, 150));
        var mixed = preset with { Layers = [new MotionLayer("m1", MotionLayerKind.Pin, "Pin 1", 0, 10, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth), Offset("m2", 0, 10)] };
        check(face.LoadPreset(mixed) && face.Document.Motion is [{ Kind: MotionLayerKind.Offset }] && face.LastNotice != null,
            "preset load: a face takes the layers it can and says how many of all");
        check(!face.LoadPreset(preset with { Layers = [mixed.Layers[0]] }) && face.LastError != null, "preset load: a face that can use none of them refuses with a message");
    }

    /// <summary>Layers of a few kinds with settings of their own: an offset with keys and weights, a jiggle, a tail and an impact.</summary>
    private static ImmutableArray<MotionLayer> Mixed() =>
    [
        Offset("m1", 5, 60, 10, 40) with { Weights = [new MotionWeight(20, .25f)], Reach = 6, Interpolation = MotionInterpolation.Linear },
        new MotionLayer("m2", MotionLayerKind.Jiggle, "Jiggle 1", 0, 100, 0, 0, .8f, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Jiggle: new MotionJiggle(MotionJiggles.DefaultParts.SetItem(0, MotionJiggles.DefaultParts[0] with { Strength = .5f }))),
        new MotionLayer("m3", MotionLayerKind.Tail, "Tail 1", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Smooth, Tail: new MotionTail(.3f, .7f)),
        new MotionLayer("m4", MotionLayerKind.Impact, "Impact 1", 0, 100, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth,
            Impact: new MotionImpact(ImpactAreas.Breasts, OwnHands: false)),
    ];

    private static MotionLayer Offset(string key, int start, int end, params int[] frames) =>
        new(key, MotionLayerKind.Offset, "Offset " + key, start, end, 0, 0, 1, PoseComponents.All, MotionInterpolation.Smooth, ["j_kubi"],
            [.. frames.Select(frame => new MotionKey(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kubi",
                new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f), Vector3.One))))]);

    private static MotionLayer Fix(string key, MotionFix fix, int start, int end) =>
        new(key, MotionLayerKind.Fix, "Fix " + key, start, end, 0, 0, 1, PoseComponents.Rotation | PoseComponents.Position, MotionInterpolation.Smooth, Fix: fix);

    private static string Failed(string? detail) => string.IsNullOrEmpty(detail) ? "" : $" ({detail})";
}
