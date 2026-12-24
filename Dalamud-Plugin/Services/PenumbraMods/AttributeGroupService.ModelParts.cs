using System.Text.Json.Nodes;
using InstantEdit.Services.ModelParts;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> What an item's options say about its toggles, read when its model opens in the Model parts window. </summary>
/// <param name="Toggles">Every toggle an option switches, and the regular ones no option does, which follow the item's own settings.</param>
/// <param name="RegularPrefix">What the slot's regular toggles start with (atr_tv_); null when it has none.</param>
/// <param name="RegularProblem">Why no regular toggle can be added; null when one can.</param>
/// <param name="Taken">The tags the mod's options use for the item.</param>
internal sealed record PartToggleState(IReadOnlyList<ModelToggle> Toggles, string? RegularPrefix, string? RegularProblem, IReadOnlyCollection<string> Taken)
{
    /// <summary> Whether the model can have toggles at all: gear, accessories, hair and faces can. </summary>
    public bool Supported { get; init; } = true;

    /// <summary> What a new group of regular toggles starts from; see AttributeGroupService.PlanImcGroupEntry. </summary>
    public JsonObject? ImcEntry { get; init; }

    public bool OnlyAttributes { get; init; } = true;

    /// <summary> The regular toggles that are on without a group, a bit per letter. </summary>
    public int LiveMask { get; init; }

    /// <summary> Their tags. </summary>
    public IReadOnlyList<string> LiveTags => RegularPrefix is { } prefix ? [.. Enumerable.Range(0, 10).Where(bit => (LiveMask & 1 << bit) != 0).Select(bit => prefix + (char)('a' + bit))] : [];
}

/// <summary> A model file's toggle tags after a save. </summary>
/// <param name="ModelFile">Its path in the mod.</param>
/// <param name="Changed">Whether the save wrote it.</param>
/// <param name="Own">Its toggles are kept apart from the other files' of its game path.</param>
internal sealed record PartToggleFile(string GamePath, string ModelFile, IReadOnlyCollection<string> Tags, bool Changed = true, bool Own = false);

/// <summary> The option groups of the Model parts window: they are the ones an export makes, so both keep each other's toggles. </summary>
internal sealed partial class AttributeGroupService
{
    /// <param name="modFolder">The model's mod; null for a game item.</param>
    /// <param name="manipulations">The mod's enabled edits of the item; null when they couldn't be read.</param>
    /// <param name="variant">The item's variant the character wears: variants can show different parts, and the first toggle keeps what this one shows.</param>
    internal PartToggleState ReadPartToggles(string? modFolder, string gamePath, JsonArray? manipulations, int variant)
        => ReadPartToggles(modFolder, gamePath, manipulations,
            ParseAttributeModelIdentity(gamePath) is { ObjectType: not "Character" } identity ? GameImcEntries(gamePath, identity) : null, variant);

    internal static PartToggleState ReadPartToggles(string? modFolder, string gamePath, JsonArray? manipulations, IReadOnlyList<JsonObject>? gameImcEntries, int variant = 1)
    {
        if (ParseAttributeModelIdentity(gamePath) is not { } identity)
            return new PartToggleState([], null, null, []) { Supported = false };
        var toggles = new Dictionary<string, ModelToggle>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var prefix = VariantFamily(identity.AtrSlot).Family is { Length: > 0 } family ? $"atr_{family}_" : null;
        var plan = prefix is null ? new ImcGroupEntry(null, true) : PlanImcGroupEntry(identity, manipulations, gameImcEntries);
        var problem = prefix is null ? null
            : plan.Error is { } error ? error.StartsWith("attribute_group_imc_mixed", StringComparison.Ordinal) ? "This mod changes the item's variants" : "This mod's settings can't be read"
            : plan.Entry is null ? "The item's settings can't be read" : null;
        var live = prefix is null ? 0
            : JsonIntFlexible((SourceImcEntries(identity, manipulations).GetValueOrDefault(variant) ?? gameImcEntries?.ElementAtOrDefault(variant) ?? gameImcEntries?.FirstOrDefault())?["AttributeMask"]);

        if (modFolder is not null)
        {
            JsonObject meta;
            lock (Studio.Services.Project.ModFiles.Gate)
                meta = LoadV4ModMetadata(modFolder);
            foreach (var group in (meta["Groups"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var options = (group["Options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var defaults = DefaultSetting(group["DefaultSettings"]);
                if (IsImcGroupOf(group, identity))
                {
                    var ours = new ManagedMarker("imc", identity).Matches(JsonString(group["Description"]));
                    problem = ours ? null : "This mod has its own toggles for this item";
                    live = 0;
                    for (var i = 0; i < options.Count && prefix is not null; i++)
                    {
                        var mask = JsonIntFlexible(options[i]["AttributeMask"]);
                        foreach (var letter in Letters.Where(letter => (mask & Bit(letter)) != 0))
                        {
                            taken.Add(prefix + letter);
                            toggles.TryAdd(prefix + letter, new ModelToggle(prefix + letter, JsonString(options[i]["Name"]) ?? "", i < 64 && (defaults & 1UL << i) != 0, ours));
                        }
                    }
                    continue;
                }
                var managed = new ManagedMarker("atr", identity).Matches(JsonString(group["Description"]));
                var single = string.Equals(JsonString(group["Type"]), "Single", StringComparison.OrdinalIgnoreCase);
                for (var i = 0; i < options.Count; i++)
                    foreach (var (tag, on) in ItemTags(options[i], identity))
                    {
                        taken.Add(tag);
                        if (on)
                            toggles.TryAdd(tag, new ModelToggle(tag, JsonString(options[i]["Name"]) ?? tag, single ? defaults == (ulong)i : i < 64 && (defaults & 1UL << i) != 0, managed));
                    }
                foreach (var container in (group["Containers"] as JsonArray ?? []).OfType<JsonObject>())
                    taken.UnionWith(ItemTags(container, identity).Select(item => item.Tag));
            }
            if (meta["DefaultData"] is JsonObject defaultData)
                taken.UnionWith(ItemTags(defaultData, identity).Select(item => item.Tag));
        }
        if (prefix is not null)
            foreach (var letter in Letters)
                toggles.TryAdd(prefix + letter, new ModelToggle(prefix + letter, char.ToUpperInvariant(letter).ToString(), (live & Bit(letter)) != 0, false));
        return new PartToggleState([.. toggles.Values], prefix, problem, taken) { ImcEntry = plan.Entry, OnlyAttributes = plan.OnlyAttributes, LiveMask = live };
    }

    private const string Letters = "abcdefghij";

    private static int Bit(char letter) => 1 << letter - 'a';

    private static bool IsImcGroupOf(JsonObject group, AttributeModelIdentity identity)
        => string.Equals(JsonString(group["Type"]), "Imc", StringComparison.OrdinalIgnoreCase) && group["Identifier"] is JsonObject item &&
           JsonIntFlexible(item["PrimaryId"]) == identity.Id && string.Equals(JsonString(item["ObjectType"]), identity.ObjectType, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(JsonString(item["EquipSlot"]), identity.EquipSlot, StringComparison.OrdinalIgnoreCase);

    /// <summary> The custom toggles of the item an option sets, and whether it turns them on. </summary>
    private static IEnumerable<(string Tag, bool On)> ItemTags(JsonObject container, AttributeModelIdentity identity)
        => (container["Manipulations"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(item => TryGetAtrManipulation(item, out var manipulation, out var tag) && JsonIntFlexible(manipulation["Id"]) == identity.Id &&
                            JsonString(manipulation["Slot"]) == identity.AtrSlot ? (Tag: tag, On: !IsFalse(manipulation["Entry"])) : default)
            .Where(item => item.Tag is not null);

    /// <summary> The options Instant Edit switches the item's toggles with, and whether each is on by default. </summary>
    internal static IReadOnlyList<(string Group, string Option, bool On)> PartOptions(string modFolder, string gamePath)
    {
        if (ParseAttributeModelIdentity(gamePath) is not { } identity)
            return [];
        var result = new List<(string, string, bool)>();
        foreach (var group in (LoadV4ModMetadata(modFolder)["Groups"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!new[] { "atr", "imc" }.Any(kind => new ManagedMarker(kind, identity).Matches(JsonString(group["Description"]))))
                continue;
            var defaults = DefaultSetting(group["DefaultSettings"]);
            result.AddRange((group["Options"] as JsonArray ?? []).OfType<JsonObject>()
                .Select((option, i) => (JsonString(group["Name"]) ?? "", JsonString(option["Name"]) ?? "", i < 64 && (defaults & 1UL << i) != 0)));
        }
        return result;
    }

    /// <summary> The <see cref="PartOptions"/> that weren't there <paramref name="before"/> a save. </summary>
    internal static IReadOnlyList<(string Group, string Option, bool On)> AddedPartOptions(string modFolder, string gamePath, IReadOnlyList<(string Group, string Option, bool On)> before)
        => [.. PartOptions(modFolder, gamePath).Where(option => !before.Any(old => (old.Group, old.Option) == (option.Group, option.Option)))];

    /// <summary> The warning that new options start off, so their parts are gone until they are ticked; nothing when none does. </summary>
    internal static IEnumerable<string> OffWarnings(IEnumerable<(string Group, string Option, bool On)> added)
    {
        var off = added.Where(option => !option.On).Select(option => $"\"{option.Option}\"").ToList();
        if (off.Count > 0)
            yield return off.Count == 1 ? $"{off[0]} is off in Penumbra, so it doesn't show yet." : $"{string.Join(", ", off)} are off in Penumbra, so they don't show yet.";
    }

    /// <summary> The IMC groups a mod has for the model's item, for a new mod made from it. </summary>
    internal static JsonArray ImcGroupsOf(string modFolder, string gamePath)
        => ParseAttributeModelIdentity(gamePath) is { } identity
            ? new JsonArray([.. (LoadV4ModMetadata(modFolder)["Groups"] as JsonArray ?? []).OfType<JsonObject>().Where(group => IsImcGroupOf(group, identity)).Select(group => group.DeepClone())])
            : [];

    /// <summary>
    /// Brings the item's option groups in line with its model files: new toggles get options, ones no file has any more lose theirs, and
    /// what is on by default follows the window. A mod's own groups stay as they are. Writes meta.json only when something changes.
    /// </summary>
    /// <param name="files">The item's model files in the mod as they are now.</param>
    /// <param name="toggles">The edited model's toggles.</param>
    /// <param name="gone">Tags no file of the item has any more.</param>
    /// <param name="newMod">The mod was just made: every toggle gets an option.</param>
    /// <exception cref="InvalidOperationException">The options can't be added; the message is for the user.</exception>
    internal static void WritePartToggles(string modFolder, PartToggleState state, IReadOnlyList<PartToggleFile> files, IReadOnlyList<ModelToggle> toggles,
        IReadOnlyCollection<string> gone, bool newMod = false)
    {
        if (files.Count == 0 || ParseAttributeModelIdentity(files[0].GamePath) is not { } identity)
            return;
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            var meta = LoadV4ModMetadata(modFolder);
            var groups = meta["Groups"] as JsonArray ?? [];
            meta["Groups"] = groups;
            var path = NormalizeGamePath(files[0].GamePath);
            var mappings = AllFileMappings(modFolder);
            var changed = WriteCustomToggles() | WriteRegularToggles();
            if (!changed)
                return;
            TouchV4ModMetadata(meta);
            WriteJsonAtomic(Path.Combine(modFolder, "meta.json"), meta);

            bool WriteCustomToggles()
            {
                var marker = new ManagedMarker("atr", identity);
                var earlier = ManagedAtrTags(groups, marker);
                var known = toggles.Where(toggle => toggle.New).Select(toggle => toggle.Tag).Concat(earlier).ToHashSet(StringComparer.Ordinal);
                var shares = Contributions(groups, marker, false);
                var before = Describe(marker, shares);
                foreach (var file in files.Where(file => file.Changed))
                    SetShare(shares, file, file.Tags.Where(tag => tag.StartsWith("atrx_", StringComparison.Ordinal) && (newMod || known.Contains(tag))));
                Drop(shares, gone);
                if (shares.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal).Count() > MaxMultiOptions)
                    throw new InvalidOperationException($"The item can't have more than {MaxMultiOptions} custom toggles.");
                var rebuilt = Describe(marker, shares) != before;
                if (rebuilt)
                    WriteShares(meta, groups, marker, path, shares, new Dictionary<string, string>());
                return SetOptions(FindManagedGroups(groups, marker).FirstOrDefault(), option => ManagedTags(option).FirstOrDefault(), earlier, _ => true) || rebuilt;
            }

            bool WriteRegularToggles()
            {
                if (state.RegularPrefix is not { } prefix)
                    return false;
                var marker = new ManagedMarker("imc", identity);
                var existing = FindManagedGroups(groups, marker).FirstOrDefault();
                var wanted = toggles.Any(toggle => toggle.New && toggle.Tag.StartsWith(prefix, StringComparison.Ordinal));
                if (groups.OfType<JsonObject>().Any(group => IsImcGroupOf(group, identity) && !marker.Matches(JsonString(group["Description"]))))
                    return wanted ? throw new InvalidOperationException("This mod has its own toggles for this item.") : false;
                if (existing is null && !wanted)
                    return false;
                var entry = existing?["DefaultEntry"] as JsonObject ?? state.ImcEntry
                    ?? throw new InvalidOperationException($"{state.RegularProblem ?? "The item's settings can't be read"}.");
                var earlier = (existing?["Options"] as JsonArray ?? []).OfType<JsonObject>().Select(TagOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var shares = newMod ? new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) : Contributions(groups, marker, true);
                var before = existing is null ? null : Describe(marker, Contributions(groups, marker, true));
                // The first option takes the item's toggles over from its own settings, so every file's come along or their parts would be gone.
                foreach (var file in files.Where(file => file.Changed || existing is null))
                    SetShare(shares, file, file.Tags.Where(tag => IsRegular(tag, prefix)).Select(tag => tag[^1..]));
                Drop(shares, gone.Where(tag => IsRegular(tag, prefix)).Select(tag => tag[^1..]));
                var rebuilt = Describe(marker, shares) != before;
                if (rebuilt)
                {
                    var masks = shares.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal).ToDictionary(suffix => suffix, suffix => Bit(suffix[0]), StringComparer.Ordinal);
                    if (masks.Count == 0)
                        RemoveManagedAttributeGroup(groups, marker);
                    else
                        UpsertAttributeGroup(groups, marker, Describe(marker, shares), GeneratedAttributeGroupName(identity, path, "IMC"),
                            group => BuildImcAttributeGroup(group, identity, masks, entry, existing?["OnlyAttributes"]?.GetValue<bool>() ?? state.OnlyAttributes));
                }
                return SetOptions(FindManagedGroups(groups, marker).FirstOrDefault(), TagOf, earlier, tag => existing is null && (state.LiveMask & Bit(tag[^1])) != 0) || rebuilt;

                string? TagOf(JsonObject option)
                    => Letters.Where(letter => JsonIntFlexible(option["AttributeMask"]) == Bit(letter)).Select(letter => prefix + letter).FirstOrDefault();
            }

            void SetShare(Dictionary<string, HashSet<string>> shares, PartToggleFile file, IEnumerable<string> tags)
            {
                var model = NormalizeGamePath(file.GamePath).ToLowerInvariant();
                var share = Path.GetFileName(model);
                var own = $"{share}@{NormalizeGamePath(file.ModelFile).ToLowerInvariant()}";
                // As in AddAtrToggles: the share without a file is whichever file was exported last.
                if (file.Own || shares.ContainsKey(own) || mappings.GetValueOrDefault(model)?.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    share = own;
                var set = tags.ToHashSet(StringComparer.Ordinal);
                if (set.Count > 0)
                    shares[share] = set;
                else
                    shares.Remove(share);
                KeepUnknownShare(shares);
            }

            // Names and defaults: an option new to the group gets the window's, one already there its default when the window can change it.
            bool SetOptions(JsonObject? group, Func<JsonObject, string?> tagOf, IReadOnlySet<string> earlier, Func<string, bool> fallback)
            {
                if (group?["Options"] is not JsonArray options)
                    return false;
                var old = DefaultSetting(group["DefaultSettings"]);
                var defaults = old;
                var changed = false;
                for (var i = 0; i < options.Count && i < 64; i++)
                {
                    if (options[i] is not JsonObject option || tagOf(option) is not { } tag)
                        continue;
                    var toggle = toggles.FirstOrDefault(toggle => toggle.Tag == tag);
                    var added = !earlier.Contains(tag);
                    if (!added && toggle is not { Ours: true })
                        continue;
                    if (added && toggle is { Name.Length: > 0 })
                    {
                        var others = options.OfType<JsonObject>().Where(other => other != option).Select(other => JsonString(other["Name"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var name = toggle.Name;
                        for (var number = 2; others.Contains(name); number++)
                            name = $"{toggle.Name} ({number})";
                        option["Name"] = name;
                        changed = true;
                    }
                    defaults = toggle?.On ?? fallback(tag) ? defaults | 1UL << i : defaults & ~(1UL << i);
                }
                if (defaults == old && group["DefaultSettings"] is not null)
                    return changed;
                group["DefaultSettings"] = defaults;
                return true;
            }
        }
    }

    private static bool IsRegular(string tag, string prefix)
        => tag.Length == prefix.Length + 1 && tag.StartsWith(prefix, StringComparison.Ordinal) && Letters.Contains(tag[^1]);

    private static void Drop(Dictionary<string, HashSet<string>> shares, IEnumerable<string> gone)
    {
        var tags = gone.ToHashSet(StringComparer.Ordinal);
        foreach (var (share, set) in shares.ToList())
        {
            set.ExceptWith(tags);
            if (set.Count == 0)
                shares.Remove(share);
        }
    }
}
