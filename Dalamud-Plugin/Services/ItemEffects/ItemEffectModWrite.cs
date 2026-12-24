using System.Text.Json.Nodes;
using InstantEdit.Services.Animations;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Services.ItemEffects;

/// <summary>
/// An item effect edit to save into a mod: the item's rows and the change made on them, and the game's IMC file for the item (the
/// rows a mod's option gives it are worked out from it at the save).
/// </summary>
internal sealed record ItemEffectSave(ItemEffectRows Rows, ItemEffectChange Change, byte[] GameImc)
{
    /// <summary>The game paths the save writes files to, else the IMC file's (what an option's Block is checked on).</summary>
    public IReadOnlyList<string> Paths => [.. ItemEffectPlan.Write(Rows, Change).Files.Keys.DefaultIfEmpty(Rows.Target.ImcPath)];
}

/// <summary>
/// The mod an item's shown effect comes from, or that a save made: its folder's name in Penumbra, its name, its folder on disk and the
/// effect's file in it (empty when it has none).
/// </summary>
internal sealed record ItemEffectMod(string Directory, string Name, string Folder, string RelPath = "")
{
    /// <summary>The mod of <paramref name="mods"/> (folder name to name) under <paramref name="root"/> that <paramref name="file"/> lies in; null for a game file or one outside them.</summary>
    public static ItemEffectMod? Of(string file, string? root, IReadOnlyDictionary<string, string>? mods)
    {
        if (string.IsNullOrWhiteSpace(root) || mods == null || !Path.IsPathFullyQualified(file) || !PathRules.IsPathWithin(file, root))
            return null;
        var parts = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, 2);
        return parts.Length == 2 && mods.FirstOrDefault(mod => string.Equals(mod.Key, parts[0], StringComparison.OrdinalIgnoreCase)) is { Key: { } directory } found
            ? new ItemEffectMod(directory, found.Value, Path.Combine(root, directory), parts[1])
            : null;
    }

    /// <summary>
    /// The mod a save is offered into before the gear's own (<paramref name="gear"/>, its folder's name), which it wins over: the one the
    /// effect <paramref name="shown"/> comes from, else the one a save <paramref name="made"/> for the item; null without either.
    /// </summary>
    public static ItemEffectMod? Above(ItemEffectMod? shown, ItemEffectMod? made, string? gear)
        => shown != null && !string.Equals(shown.Directory, gear, StringComparison.OrdinalIgnoreCase) ? shown : made;
}

/// <summary>
/// Writes an item effect change into a mod: its files as new files of one option and its IMC edits into that option (replacing
/// the option's edits of the same rows), or as a mod of its own. Reads and writes files: off the framework thread.
/// </summary>
internal static class ItemEffectModWrite
{
    /// <summary>The IMC edits of <paramref name="write"/> as meta.json writes them.</summary>
    public static IEnumerable<JObject> Manipulations(ItemEffectWrite write) => write.Imc.Select(m => JObject.Parse(m.Json()));

    /// <summary>
    /// Why <paramref name="option"/> of the mod can't take the item's IMC edits, or null. Penumbra builds an edited IMC file from the
    /// game's, so a mod's own IMC file for the item would be lost; an IMC group or another option that edits the item's rows and
    /// applies first (a higher or equal group priority, or any group over the default files) would hide the save; and one that applies
    /// after it (a lower priority) would lose its edits under the save's whole rows. Only an option of the same single-choice group passes.
    /// <paramref name="ownGroup"/> is the id of an IMC group that passes too: the item's part toggle group made here, which a set-up
    /// rewrites together with the rows.
    /// </summary>
    public static string? Problem(PenumbraModMeta meta, OptionRef option, ItemEffectTarget target, string? ownGroup = null)
    {
        if (meta.FileCarriers().Any(carrier => meta.TryGetFile(carrier, target.ImcPath, out _)))
            return "This mod has its own IMC file for the item.";
        var groups = meta.Root["Groups"] as JArray;
        foreach (var group in meta.Groups)
        {
            if (groups?[group.Index] is not JObject json)
                continue;
            var same = !option.IsDefault && string.Equals(group.Id, option.Group, StringComparison.OrdinalIgnoreCase);
            if (same && group.Type == ModGroupType.Single)
                continue;
            if (group.Type == ModGroupType.Imc)
            {
                bool own = ownGroup != null && Guid.TryParse(group.Id, out var id) && Guid.TryParse(ownGroup, out var made) && id == made;
                if (!own && Edits(json["Identifier"], target))
                    return $"The {group.Name} group also sets this item's IMC rows.";
                continue;
            }
            foreach (var set in group.FileSets)
                if (set.Ref != option && meta.Manipulations(set.Ref).Any(m => (string?)m["Type"] == "Imc" && Edits(m["Manipulation"], target)))
                    return $"{ModHandoffCopies.Label(meta, set.Ref)} also sets this item's IMC rows.";
        }
        return null;
    }

    /// <summary>An IMC identifier (an edit's or an IMC group's) of the target's set, kind and slot.</summary>
    private static bool Edits(JToken? identifier, ItemEffectTarget target)
        => identifier is JObject m && (string?)m["ObjectType"] == (target.IsAccessory ? "Accessory" : "Equipment") &&
           m["PrimaryId"]?.Type == JTokenType.Integer && (int)m["PrimaryId"]! == target.Set &&
           string.Equals((string?)m["EquipSlot"], target.Slot.ToString(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What <paramref name="save"/> writes into <paramref name="option"/>: the change over the rows that place gives the item (the
    /// game's IMC file under the default files' and the option's edits), so it keeps that place's other fields.
    /// </summary>
    public static ItemEffectWrite Plan(PenumbraModMeta meta, OptionRef option, ItemEffectSave save)
        => ItemEffectPlan.Write(save.Rows, save.Change, ItemEffectRows.From(save.Rows.Target, save.GameImc, Overrides(meta, option)));

    /// <summary>
    /// Puts <paramref name="save"/> into <paramref name="option"/> of <paramref name="meta"/> (see <see cref="Plan"/>): its files as
    /// new files of the mod (none is written over; see <see cref="ModHandoffCopies.Write"/>) and its IMC edits. Saving meta.json is the
    /// caller's; when anything fails, the files written are deleted again and the error is thrown.
    /// </summary>
    /// <exception cref="InvalidOperationException">The option is gone or can't take the edit (<see cref="Problem"/>); the message is for the user.</exception>
    public static IReadOnlyList<ModHandoffCopiedFile> Apply(string modFolder, PenumbraModMeta meta, OptionRef option, ItemEffectSave save,
        IReadOnlySet<string> inUse)
    {
        if (!meta.OptionExists(option))
            throw new InvalidOperationException("That option is no longer in the mod.");
        if (Problem(meta, option, save.Rows.Target) is { } problem)
            throw new InvalidOperationException(problem);
        var write = Plan(meta, option, save);
        var written = write.Files.Count == 0
            ? []
            : ModHandoffCopies.Write(modFolder, meta, option, [.. write.Files.Select(file => (file.Key, file.Value))], inUse);
        try
        {
            foreach (var manipulation in Manipulations(write))
                meta.UpsertManipulation(option, manipulation);
        }
        catch
        {
            ModHandoffCopies.Delete(written);
            throw;
        }
        return written;
    }

    /// <summary>
    /// The IMC edits <paramref name="option"/> makes with the mod's default files (the option's last, as they win), in the form
    /// <see cref="ItemEffectRows.From"/> reads.
    /// </summary>
    public static IReadOnlyList<JsonNode?> Overrides(PenumbraModMeta meta, OptionRef option)
        => [.. (option.IsDefault ? new[] { OptionRef.Default } : new[] { OptionRef.Default, option }).SelectMany(meta.Manipulations)
            .Select(m => JsonNode.Parse(m.ToString(Formatting.None)))];

    /// <summary>The file a mod's <paramref name="option"/> maps <paramref name="gamePath"/> to, else the default files'; null when neither does.</summary>
    public static string? MappedFile(string modFolder, PenumbraModMeta meta, OptionRef option, string gamePath)
        => meta.TryGetFile(option, gamePath, out var rel) || meta.TryGetFile(OptionRef.Default, gamePath, out rel)
            ? PathNormalizer.ToDiskPath(modFolder, rel)
            : null;

    /// <summary>
    /// A new mod's files and meta.json in the empty <paramref name="folder"/>: the change's files in the default files at their
    /// own game paths, and its IMC edits.
    /// </summary>
    public static void CreateMod(string folder, string name, string author, string description, ItemEffectWrite write)
    {
        var files = NewModWriter.WriteFiles(folder, write.Files);
        var manipulations = new JsonArray([.. write.Imc.Select(m => JsonNode.Parse(m.Json()))]);
        ModMetadata.WriteJsonAtomic(Path.Combine(folder, "meta.json"), ModMetadata.CreateV4ModMetadata(name, author, description, "",
            new JsonObject { ["Files"] = files, ["FileSwaps"] = new JsonObject(), ["Manipulations"] = manipulations }));
    }
}
