using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.ModJson;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Where copied faces and lip sync go when a save puts them into the mod itself: a face pack, one PAP per face folder, mapped in
/// the On option of a single-select "Expressions and lip sync" group at the end of the mod's groups; Off maps nothing. Pure JSON
/// on a copy, no files written; every change is a <see cref="SilentTwinMeta.TwinEdit"/> so an undo can take it back by meaning.
/// </summary>
internal static class ModFacePackMeta
{
    internal const string Group = "Expressions and lip sync", On = "On", Off = "Off", Folder = "instant_edit/faces/";

    /// <summary>The Description the group is made with: the group is recognised by it alone.</summary>
    internal const string Description = "Added by Instant Edit. Off plays these animations without the expressions and lip sync it copied.";

    /// <summary>Why a save is refused while the collection has the group on Off.</summary>
    internal const string RefuseOff = "Turn Expressions and lip sync on in Penumbra to save this animation.";

    private const int MaxDraws = 32;

    /// <summary>The group as its undo knows it: saves map into On, and its own files are in <see cref="Folder"/>.</summary>
    private static readonly SilentTwinMeta.Switch Toggle = new(Group, Description, On, IsPackFile);

    /// <summary>Whether <paramref name="group"/> is an Expressions and lip sync group Instant Edit made.</summary>
    internal static bool IsGroup(JsonObject group) => Toggle.Is(group);

    // A pack's name may have folder levels ("emot/laugh"), each a safe part (TmbFile.IsSafePackName).
    private static readonly Regex PackPath = new(@"^chara/human/c\d{4}/animation/f\d{4}/nonresident/(?<pack>.+)\.pap$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Match PackMatch(string gamePath) =>
        PackPath.Match(gamePath.Trim().Replace('\\', '/').TrimStart('/')) is { Success: true } match &&
        Animations.Timeline.TmbFile.IsSafePackName(match.Groups["pack"].Value) ? match : Match.Empty;

    /// <summary>
    /// A copy of <paramref name="meta"/> with each of <paramref name="packs"/> mapped in the group's On option, the group made at the end
    /// of the groups when the mod has none (a look-alike of the mod's own makes it "Expressions and lip sync 2"). A pack mapped there to
    /// its relative already changes nothing.
    /// </summary>
    internal static (JsonObject Meta, List<SilentTwinMeta.TwinEdit> Edits) Place(JsonObject meta, IReadOnlyList<(string GamePath, string Relative)> packs)
    {
        var result = (JsonObject)meta.DeepClone();
        var edits = new List<SilentTwinMeta.TwinEdit>();
        if (packs.Count == 0)
            return (result, edits);
        var (group, name) = Toggle.Find(result);
        if (group is null)
        {
            group = AnimationOptionMeta.NewGroup(name, "Single", 0);
            group["Description"] = Description;
            ((JsonArray)group["Options"]!).Add(AnimationOptionMeta.NewOption(On, 0, new JsonObject(), new JsonArray()));
            ((JsonArray)group["Options"]!).Add(AnimationOptionMeta.NewOption(Off, 1, new JsonObject(), new JsonArray()));
            // Penumbra leaves Groups out of a mod with none: undo takes the key out again once it is empty.
            if (result["Groups"] is not JsonArray)
                edits.Add(new("groups", "", null, packs[0].GamePath, null, null));
            SilentTwinMeta.Groups(result).Add(group);
            edits.Add(new("group", name, null, packs[0].GamePath, null, null));
        }
        // A group whose On option the user took out gets no pack.
        if (SilentTwinMeta.FindOption(group, On) is { } on)
            foreach (var (gamePath, relative) in packs)
                SilentTwinMeta.Set(edits, "map", name, on, gamePath, relative);
        return (result, edits);
    }

    /// <summary>A copy of <paramref name="meta"/> with <paramref name="edits"/> taken back; the group goes once it maps nothing and is last. Throws when the mod changed since.</summary>
    internal static JsonObject Reverse(JsonObject meta, IReadOnlyList<SilentTwinMeta.TwinEdit> edits) => SilentTwinMeta.Reverse(meta, edits, Toggle);

    /// <summary>Why <paramref name="edits"/> can't be taken back from <paramref name="meta"/>, or null when they can.</summary>
    internal static string? ReverseProblem(JsonObject meta, IReadOnlyList<SilentTwinMeta.TwinEdit> edits) => SilentTwinMeta.ReverseProblem(meta, edits, Toggle);

    /// <summary>The pack the group's On option maps (the name of a face folder's nonresident PAP), or null when the mod has no such group or pack.</summary>
    internal static string? PackOf(JsonObject meta) => GroupPacks(meta).FirstOrDefault();

    /// <summary>Every pack name the group's On option maps, lower case, each once, in the order mapped.</summary>
    internal static IReadOnlyList<string> GroupPacks(JsonObject meta) =>
        [.. OnFiles(meta).Select(pair => PackMatch(pair.Key)).Where(match => match.Success)
            .Select(match => match.Groups["pack"].Value.ToLowerInvariant()).Distinct()];

    /// <summary>Whether the mod's default files or any option but the group's map <paramref name="pack"/> for some face folder: the mod's own pack too.</summary>
    internal static bool OwnMapsPack(JsonObject meta, string pack) => OtherContainers(meta).Any(container => SilentTwinMeta.ReadFiles(container)
        .Any(pair => PackMatch(pair.Key) is { Success: true } match && string.Equals(match.Groups["pack"].Value, pack, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Whether the mod maps <paramref name="gamePath"/> from more than one file (silent twins and the group's packs aside): options that share
    /// the game path, whose lip records name it alike.
    /// </summary>
    internal static bool SharedGamePath(JsonObject meta, string gamePath) => OtherContainers(meta)
        .SelectMany(container => SilentTwinMeta.ReadFiles(container).Where(pair => ModPaths.SameGamePath(pair.Key, gamePath)).Select(pair => JsonString(pair.Value)))
        .OfType<string>().Where(relative => !SilentTwinMeta.IsTwinPath(relative))
        .Select(relative => relative.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant()).Distinct().Skip(1).Any();

    /// <summary>The default files and every option and combining container but the group's.</summary>
    private static IEnumerable<JsonObject> OtherContainers(JsonObject meta)
    {
        if (meta["DefaultData"] is JsonObject data)
            yield return data;
        var ours = Toggle.Find(meta).Group;
        foreach (var group in (meta["Groups"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (!ReferenceEquals(group, ours))
                foreach (var container in new[] { group["Options"], group["Containers"] }.OfType<JsonArray>().SelectMany(list => list.OfType<JsonObject>()))
                    yield return container;
    }

    /// <summary>Whether the mod has the group but the user took its On option out: a pack staged for it would be mapped nowhere.</summary>
    internal static bool OnMissing(JsonObject meta) => Toggle.Find(meta).Group is { } group && SilentTwinMeta.FindOption(group, On) is null;

    /// <summary>Whether <paramref name="gamePath"/> is a face folder's nonresident PAP, the game path of a face pack.</summary>
    internal static bool IsPackPath(string gamePath) => PackMatch(gamePath).Success;

    /// <summary>What the group's On option maps, game path to relative path; empty without the group.</summary>
    internal static IReadOnlyDictionary<string, string> PackFiles(JsonObject meta)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in OnFiles(meta))
            if (JsonString(pair.Value) is { } relative)
                files.TryAdd(pair.Key, relative);
        return files;
    }

    /// <summary>
    /// The pack a save into this mod writes, and whether it is the mod's own (written over where the mod maps it): in place, the
    /// timeline's pack when it is the mod's own, or one the group maps already; else the group's (first) pack; else <paramref name="newPack"/>.
    /// A new option never takes the mod's own pack: of the group's packs the first the mod's own options don't map too. A new mod (no meta
    /// yet) gets a new one, and a later row of the same new mod its group's.
    /// </summary>
    internal static (string Pack, bool OwnPack) Choose(AnimationDestination d, JsonObject? meta, string? timelinePack, bool timelinePackIsModsOwn,
        Func<string> newPack)
    {
        if (d == AnimationDestination.InPlace && timelinePackIsModsOwn && !string.IsNullOrEmpty(timelinePack))
            return (timelinePack, true);
        var packs = meta is null ? [] : GroupPacks(meta);
        // In place keeps the group's pack its timeline plays: a group can hold several (a new option's beside an All races save's).
        if (d == AnimationDestination.InPlace && !string.IsNullOrEmpty(timelinePack) &&
            packs.FirstOrDefault(pack => string.Equals(pack, timelinePack, StringComparison.OrdinalIgnoreCase)) is { } played)
            return (played, false);
        // A new option takes no pack the mod's own options map too (an All races save may have put the mod's pack name in the group).
        foreach (var pack in packs)
            if (d != AnimationDestination.NewOption || !OwnMapsPack(meta!, pack))
                return (pack, false);
        return (newPack(), false);
    }

    /// <summary>A new pack name, "ie_" and 8 random lowercase hex digits, drawn again while <paramref name="refused"/>; throws after 32 draws.</summary>
    internal static string NewPack(Func<string, bool> refused, Func<uint> random)
    {
        for (var draw = 0; draw < MaxDraws; draw++)
        {
            var pack = "ie_" + random().ToString("x8");
            if (!refused(pack))
                return pack;
        }
        throw new IOException("Could not find a free name for the mod's expressions.");
    }

    private static IEnumerable<KeyValuePair<string, JsonNode?>> OnFiles(JsonObject meta)
        => Toggle.Find(meta).Group is { } group && SilentTwinMeta.FindOption(group, On) is { } on ? SilentTwinMeta.ReadFiles(on) : [];

    /// <summary>Whether <paramref name="relative"/> is a pack file the group's saves write, in <see cref="Folder"/>.</summary>
    internal static bool IsPackFile(string? relative)
        => relative is not null && ("/" + relative.Trim().Replace('\\', '/')).Contains("/" + Folder, StringComparison.OrdinalIgnoreCase);
}
