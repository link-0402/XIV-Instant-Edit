using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;

/// <summary>
/// New option saves a copy of the clip into an option of a mod, as New mod does into a mod of its own: journals store it
/// by number, and the option a save goes into and the batch it belongs to travel in the request.
/// </summary>
internal static class OptionTargetFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        check(AnimationBakeRules.IsCopy(AnimationDestination.NewOption) && AnimationBakeRules.IsCopy(AnimationDestination.NewMod) &&
              !AnimationBakeRules.IsCopy(AnimationDestination.InPlace) && !AnimationBakeRules.IsCopy(AnimationDestination.Library),
            "New option saves a copy, like New mod");
        check((int)AnimationDestination.NewOption == 3, "New option is stored as 3");
        Journals(check);
    }

    private static void Journals(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-option-target-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose04_loop.pap", "pose04_loop.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "loop", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);

            // A journal from before New option has neither field: both load as none.
            var older = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Couple Poses", false, AnimationOperation.EditTimeline);
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = older.Id, Request = older });
            var path = Path.Combine(temp, "AnimationEdits", older.Id.ToString("N"), "journal.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var request = json["Request"]!.AsObject();
            check(request.Remove("Option") && request.Remove("Batch"), "a journal stores the option and the batch as Option and Batch");
            File.WriteAllText(path, json.ToJsonString());
            var loaded = new AnimationJournalStore(temp).Load().Single().Request;
            check(loaded.Option == null && loaded.Batch == null, "a journal from before New option loads with no option and no batch");

            var batch = Guid.Parse("6f0c2a4e-93b1-4d7a-8e25-1c9b7d40a3f8");
            var option = new AnimationOptionTarget("Couple Poses", "Instant Edit", "Partner");
            var saved = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewOption, "", false, AnimationOperation.EditTimeline)
                { Option = option, Batch = batch };
            var store = new AnimationJournalStore(Path.Combine(temp, "new"));
            store.Save(new AnimationEditJournal { Id = saved.Id, Request = saved });
            var back = store.Load().Single().Request;
            check(back.Destination == AnimationDestination.NewOption && back.Option == option && back.Batch == batch,
                "a New option journal keeps its destination, option and batch");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }
}
