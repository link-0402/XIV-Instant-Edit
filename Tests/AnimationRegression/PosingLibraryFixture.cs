using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;

/// <summary>
/// What the posing solvers' move into APE must not change: records and skeletons saved before it (<c>Fixtures/Posing</c>, written by
/// the last build with solvers of its own) load and are written back the same, and refusals name the same bone.
/// </summary>
internal static class PosingLibraryFixture
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Posing");

    public static void Run(Action<bool, string> check)
    {
        Record(check);
        Skeleton(check);
        Rig(check);
        Texts(check);
    }

    private static void Record(Action<bool, string> check)
    {
        var old = File.ReadAllText(Path.Combine(Folder, "journal.json"));
        var id = JsonNode.Parse(old)!["Id"]!.GetValue<Guid>();
        var temp = Path.Combine(Path.GetTempPath(), "ie-posing-library-regression-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(temp, "AnimationEdits", id.ToString("N"), "journal.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, old);
            // The record has its real date: kept however old it gets.
            var store = new AnimationJournalStore(temp, retention: () => TimeSpan.FromDays(36500));
            var loaded = store.Load().Single();
            var layers = loaded.Request.Timeline!.Motion;
            check(loaded.Request.Capture.Clip.TargetSkeleton is { } target && target.Bones.SequenceEqual(TurnIkFixture.Body().Bones) &&
                  layers.Select(layer => layer.From).SequenceEqual([MotionSide.Left, MotionSide.Right, MotionSide.Left, MotionSide.Left, MotionSide.Left]) &&
                  layers[2].Pins is [{ Bone: "j_te_l", Top: "j_sako_l", RelativeTo: "j_sebo_c", Bend: 30 }, { Bone: "j_asi_d_r", Planted: true }] &&
                  layers[3].Fix!.Hand is { Shape: "My fist", Curl: .5f, Turns.Count: 2 } && layers[4].Mix!.Side == MotionSide.Right,
                "a record from before APE loads with its skeleton, sides, pins and hand shape");
            File.Delete(path);
            store.Save(loaded);
            check(JsonNode.DeepEquals(JsonNode.Parse(old), JsonNode.Parse(File.ReadAllText(path))), "a record from before APE is written back the same");
        }
        finally { Directory.Delete(temp, true); }
    }

    /// <summary>The skeleton index's own cached type and options, so the file is read and written as the plugin does it.</summary>
    private static void Skeleton(Action<bool, string> check)
    {
        var old = File.ReadAllText(Path.Combine(Folder, "skeleton.json"));
        var type = typeof(AnimationSkeletonIndex).GetNestedType("CachedSkeleton", BindingFlags.NonPublic)!;
        var options = (JsonSerializerOptions)typeof(AnimationSkeletonIndex).GetField("Json", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var cached = JsonSerializer.Deserialize(old, type, options)!;
        var skeleton = (SkeletonDescription)type.GetProperty("Skeleton")!.GetValue(cached)!;
        PoseRig rig = skeleton;
        check(rig.Bones.Length == skeleton.Bones.Length && JsonSerializer.Serialize(cached, type, options) == old,
            "a cached skeleton from before APE is written back letter for letter, its rig made or not");
    }

    private static void Rig(Action<bool, string> check)
    {
        var body = TurnIkFixture.Body();
        PoseRig rig = body, again = body, copy = body with { Name = "copy" };
        check(ReferenceEquals(rig, again) && !ReferenceEquals(rig, copy) && copy.Name == "copy", "a skeleton's rig is made once, a changed copy's anew");
        check(rig.Bones.Length == body.Bones.Length && rig.Bones.Zip(body.Bones).All(pair => pair.First.Name == pair.Second.Name &&
              pair.First.Parent == pair.Second.Parent && pair.First.Reference == MotionTransform.From(pair.Second.Reference)), "a rig holds the skeleton's names, parents and rest pose");
        // Equal records stay equal: the rig is no part of them.
        check(body == body with { } && body.GetHashCode() == (body with { }).GetHashCode(), "a skeleton with a rig still equals its copy");
    }

    private static void Texts(Action<bool, string> check)
    {
        var body = TurnIkFixture.Body();
        string Said(MotionPin pin)
        {
            var layer = new MotionLayer("m1", MotionLayerKind.Pin, "Hold", 0, 10, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear, Pins: [pin]);
            try { PinLayers.Check(body, layer); }
            catch (InvalidDataException e) { return e.Message; }
            return "";
        }
        check(Said(new("j_nothing", Top: "j_none", RelativeTo: "j_gone")) == MotionEvaluator.Missing("j_nothing").Message, "a missing pinned bone is named first");
        check(Said(new("j_te_l", Top: "j_none", RelativeTo: "j_gone")) == MotionEvaluator.Missing("j_gone").Message, "then a missing bone it rides");
        check(Said(new("j_te_l", Top: "j_none")) == MotionEvaluator.Missing("j_none").Message, "then a missing top");
    }
}
