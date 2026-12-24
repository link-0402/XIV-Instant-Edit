using System.Text.Json;
using InstantEdit.Services;
using InstantEdit.Services.Actors;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Services.FaceAsymmetry;
using InstantEdit.Services.PreviewMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Your character's real name never leaves the plugin: it is You (and Character in Blender), a character send's key
/// doesn't hold it, and records saved with it still count as yours.
/// </summary>
internal static class ActorLabelScenarios
{
    private const string PlayerName = "Firstname Lastname";
    private const string PartnerName = "Partner One";

    public static void Run(string testRoot)
    {
        CheckLabels();
        CheckCharacterSend();
        CheckOldPreviews(testRoot);
    }

    private static void CheckLabels()
    {
        Require(ActorLabels.Label(PlayerName, PlayerName) == ActorLabels.You && ActorLabels.Label(PartnerName, PlayerName) == PartnerName &&
                ActorLabels.Label(PlayerName, null) == PlayerName && ActorLabels.Label("", "") == "",
            "actor labels: a game object named like your character is You, others keep their names");
    }

    private static void CheckCharacterSend()
    {
        var key = CharacterSendPlan.Key(PlayerName, 73);
        var entry = JsonSerializer.Serialize(new CharacterImportEntry(new string('a', 32), key, ActorLabels.Character,
            CharacterImportEntry.BodyRole, "Skeleton"));
        Require(!entry.Contains("Firstname", StringComparison.OrdinalIgnoreCase) && !entry.Contains("Lastname", StringComparison.OrdinalIgnoreCase) &&
                entry.Contains("\"name\":\"Character\"", StringComparison.Ordinal),
            "character send: Blender gets Character and a key without your character's name");
        Require(key.Length == 16 && key.All(Uri.IsHexDigit) && key == CharacterSendPlan.Key(PlayerName, 73) && key != CharacterSendPlan.Key(PlayerName, 0),
            "character send: the key is a short hash, the same for each send of one character, so a send replaces the earlier ones");
    }

    private static void CheckOldPreviews(string testRoot)
    {
        var folder = Path.Combine(testRoot, "ActorLabelPreviews");
        Directory.CreateDirectory(folder);
        var store = new FaceAsymmetryPreviewStore(folder);
        PreviewMod Preview(string actor) => new()
        {
            Id = Guid.NewGuid(), ModDirectory = "IE - Face Asymmetry Preview", ModIdentifier = Guid.NewGuid(), CollectionId = Guid.NewGuid(),
            CollectionName = "Default", ActorName = actor, ObjectIndex = 0, Created = DateTimeOffset.UtcNow, Files = [],
        };
        var old = Preview(PlayerName);
        store.Add(old);
        Require(store.PreviewFor(ActorLabels.You) == old,
            "preview records: one saved with your character's real name is found for You, so it can still be applied or discarded");
        var current = Preview(ActorLabels.You);
        store.Add(current);
        Require(store.PreviewFor(ActorLabels.You) == current && store.PreviewFor(PlayerName) == old,
            "preview records: the newest is yours, and a record's own name still finds it");
    }
}
