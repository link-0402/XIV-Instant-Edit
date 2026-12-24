using System.Text.Json.Nodes;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> The on/off options <see cref="AttributeGroupService.AddAtrToggles"/> gave a model, and what takes them back. </summary>
/// <param name="GamePath">The model's game path.</param>
/// <param name="Share">Which model's part of the item's group they are in.</param>
/// <param name="Tags">The attributes that model had no option for before.</param>
/// <param name="Group">The group's name.</param>
/// <param name="Options">The new options' names.</param>
/// <param name="Kept">The names of the options that were there before: they stay on or off as they were.</param>
internal sealed record AddedToggles(string GamePath, string Share, IReadOnlyList<string> Tags, string Group, IReadOnlyList<string> Options, IReadOnlyList<string> Kept);

/// <summary> Options for parts added to a model outside an export: they join the item's own group, beside what its exports put there. </summary>
internal sealed partial class AttributeGroupService
{
    /// <summary> Penumbra reads no more options than this from a Multi group. </summary>
    private const int MaxMultiOptions = 32;

    /// <summary>
    /// Gives each attribute an option in the item's toggle group; new ones are on by default. The other toggles of this model and of the
    /// item's other models stay as they are, and so does the item's IMC group.
    /// </summary>
    /// <param name="modelFile">The model's file in the mod: a mod with several files for the path keeps each file's toggles apart.</param>
    /// <param name="toggles">The attributes (atrx_), with the names their options get.</param>
    /// <returns>An error text, or null when the options are there.</returns>
    internal static string? AddAtrToggles(string modFolder, string gamePath, string modelFile, IReadOnlyDictionary<string, string> toggles, out AddedToggles? added)
    {
        added = null;
        if (NormalizeAttributeGroupInput(gamePath, [.. toggles.Keys], null, out var identity, out _, out var tags) is { } invalid)
            return AttributeGroupErrorMessage(invalid);
        if (identity is null || tags.Count == 0)
            return "This model can't have on/off options.";
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            try
            {
                var meta = LoadV4ModMetadata(modFolder);
                var groups = meta["Groups"] as JsonArray ?? [];
                meta["Groups"] = groups;
                var marker = new ManagedMarker("atr", identity);
                // The same check as an export's, which would refuse this model from then on.
                var earlier = ManagedAtrTags(groups, marker);
                if (HasUnmanagedAtrConflict(meta, marker, identity, new HashSet<string>(earlier.Concat(tags), StringComparer.Ordinal)))
                    return "The mod has its own for this item. Add the parts without them.";
                var shares = Contributions(groups, marker, false);
                var path = NormalizeGamePath(gamePath);
                var share = Path.GetFileName(path).ToLowerInvariant();
                var ownShare = $"{share}@{NormalizeGamePath(modelFile).ToLowerInvariant()}";
                // The share without a file is whichever file was exported last: the next export of another file replaces it.
                if (shares.ContainsKey(ownShare) ||
                    AllFileMappings(modFolder).GetValueOrDefault(path.ToLowerInvariant())?.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    share = ownShare;
                var had = shares.GetValueOrDefault(share) ?? [];
                var introduced = tags.Where(tag => !had.Contains(tag)).Order(StringComparer.Ordinal).ToList();
                shares[share] = [.. had, .. tags];
                var group = WriteShares(meta, groups, marker, path, shares, toggles);
                if (group!["Options"]!.AsArray().Count > MaxMultiOptions)
                    return $"The item's toggle group can't have more than {MaxMultiOptions} options.";
                WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);
                var options = group["Options"]!.AsArray().OfType<JsonObject>().Where(option => ManagedTags(option).Any(tags.Contains))
                    .ToLookup(option => ManagedTags(option).Any(earlier.Contains), option => JsonString(option["Name"]) ?? "");
                added = new AddedToggles(path, share, introduced, JsonString(group["Name"]) ?? "", [.. options[false]], [.. options[true]]);
                return null;
            }
            catch (Exception error)
            {
                return error.Message;
            }
        }
    }

    /// <summary>
    /// Takes back the options <see cref="AddAtrToggles"/> made: an attribute another model still has keeps its option, and a group without
    /// any left goes.
    /// </summary>
    /// <returns>An error text, or null when they are gone.</returns>
    internal static string? RemoveAtrToggles(string modFolder, AddedToggles added)
    {
        if (added.Tags.Count == 0 || ParseAttributeModelIdentity(added.GamePath) is not { } identity)
            return null;
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            try
            {
                var meta = LoadV4ModMetadata(modFolder);
                if (meta["Groups"] is not JsonArray groups)
                    return null;
                var marker = new ManagedMarker("atr", identity);
                var shares = Contributions(groups, marker, false);
                if (!shares.TryGetValue(added.Share, out var own) || !own.Overlaps(added.Tags))
                    return null;
                own.ExceptWith(added.Tags);
                if (own.Count == 0)
                    shares.Remove(added.Share);
                WriteShares(meta, groups, marker, added.GamePath, shares, null);
                WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);
                return null;
            }
            catch (Exception error)
            {
                return error.Message;
            }
        }
    }

    /// <summary> Rebuilds the item's toggle group from what each model has in it. </summary>
    /// <returns>The group, or null when no model has any toggles left.</returns>
    private static JsonObject? WriteShares(JsonObject meta, JsonArray groups, ManagedMarker marker, string path, Dictionary<string, HashSet<string>> shares,
        IReadOnlyDictionary<string, string>? turnOn)
    {
        var previous = ManagedAtrTags(groups, marker);
        KeepUnknownShare(shares);
        var merged = shares.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        UpdateManagedAtrDefaults(meta, marker.Identity, previous, merged);
        if (merged.Count > 0)
            UpsertAttributeGroup(groups, marker, Describe(marker, shares), GeneratedAttributeGroupName(marker.Identity, path, "ATR"),
                existing => BuildAtrAttributeGroup(existing, marker.Identity, merged, turnOn));
        else
            RemoveManagedAttributeGroup(groups, marker);
        TouchV4ModMetadata(meta);
        return FindManagedGroups(groups, marker).FirstOrDefault();
    }

    private static IEnumerable<string> ManagedTags(JsonObject option)
        => DescendantObjects(option["Manipulations"]).Select(item => TryGetAtrManipulation(item, out _, out var attribute) ? attribute : null).OfType<string>();
}
