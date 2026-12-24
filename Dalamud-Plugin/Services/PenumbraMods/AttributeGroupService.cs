using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using Lumina.Data.Files;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The Penumbra groups an export generates from a model's attributes: an IMC group for the slot's
/// part toggles (atr_mv_a and the like) and a Multi group of custom atrx_ toggles.
/// </summary>
internal sealed partial class AttributeGroupService
{
    internal sealed record AttributeModelIdentity(
        int Id, int RaceCode, string AtrSlot, string ObjectType, string EquipSlot, string BodySlot);

    private sealed record AttributeGroupWrite(string Path, JsonObject Document);

    internal const string AttributeGroupDescriptionPrefix ="Managed by XIV Instant Edit attribute group v1: ";

    private static readonly string[] AttributeGroupFamilies =
        ["mv", "tv", "gv", "dv", "sv", "ev", "nv", "wv", "rv"];

    // Every other attribute the game's own gear, accessory, body, hair, face, tail
    // and ear models use, typos included (surveyed from the game data 2026-09-28).
    // The game drives them itself, so they never get a generated group. Keep in
    // sync with GAME_ATTRIBUTE_NAMES in the Blender add-on's materials.py.
    private static readonly HashSet<string> GameAttributeNames = new(StringComparer.Ordinal)
    {
        "atr_ar", "atr_arm", "atr_arm1", "atr_arm2", "atr_arm3", "atr_armc", "atr_armhh",
        "atr_bak", "atr_bak1", "atr_bak3", "atr_bak4", "atr_bakh", "atr_blt", "atr_bv_a",
        "atr_cn_ankle", "atr_cn_neck", "atr_cn_waist", "atr_cn_wrist", "atr_del",
        "atr_hair", "atr_head", "atr_hig", "atr_hij", "atr_hij1", "atr_hiz", "atr_hiz1", "atr_hrn",
        "atr_inr", "atr_kam", "atr_kam1", "atr_kam4", "atr_kam23", "atr_kam24",
        "atr_kao", "atr_kao1", "atr_kao2", "atr_kao3", "atr_kod", "atr_kod1", "atr_kod2",
        "atr_leg", "atr_leg1", "atr_lod", "atr_lod1", "atr_lod2", "atr_lod12",
        "atr_lod117", "atr_lod118", "atr_lod119", "atr_lod120", "atr_lpd", "atr_mim", "atr_mv_a1",
        "atr_nek", "atr_nek2", "atr_sne", "atr_sne1", "atr_st", "atr_sta", "atr_star",
        "atr_tlh", "atr_tls", "atr_top", "atr_top1", "atr_top3", "atr_tv_h1", "atr_ude", "atr_ude1", "atr_vsr",
    };

    private readonly IDataManager _data;
    private readonly IPluginLog _log;

    public AttributeGroupService(IDataManager data, IPluginLog log)
    {
        _data = data;
        _log = log;
    }

    internal static string? ValidateAttributeGroupRequest(
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks)
    {
        return NormalizeAttributeGroupInput(
            resolvedGamePath, tags, masks, out _, out _, out _);
    }

    internal static string? ValidateAttributeGroups(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks)
    {
        var inputError = NormalizeAttributeGroupInput(
            resolvedGamePath, tags, masks, out _, out _, out var customTags);
        if (inputError is not null)
            return inputError;

        if (customTags.Count == 0)
            return null;

        var identity = ParseAttributeModelIdentity(resolvedGamePath);
        if (identity is null)
            return "attribute_group_invalid: This isn't a supported gear, accessory, hair or face model path.";
        var meta = LoadV4ModMetadata(modFolder);
        var marker = new ManagedMarker("atr", identity);
        var groups = meta["Groups"] as JsonArray ?? new JsonArray();
        var previousManagedAtrTags = ManagedAtrTags(groups, marker);
        var compatibleDefaultTags = new HashSet<string>(previousManagedAtrTags, StringComparer.Ordinal);
        compatibleDefaultTags.UnionWith(customTags);
        return HasUnmanagedAtrConflict(meta, marker, identity, compatibleDefaultTags)
            ? "attribute_group_conflict: A Penumbra option already has an atrx_ toggle for this model ID and slot. Remove it, then export again."
            : null;
    }

    /// <summary>
    /// The import's own meta entries that attribute groups must keep. A game model has no mod of its own
    /// behind it: its mod is the one its exports create, so none are unknown even when the import's
    /// capture failed. Null only for a mod whose entries the import couldn't read.
    /// </summary>
    internal static JsonArray? KnownManipulations(InstantEditImportContext context)
        => context.ResourceManifest?.Manipulations ??
           (context.SourceKind == InstantEditImportContext.GameSource ? new JsonArray() : null);

    internal string? WriteAttributeGroups(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        JsonArray? sourceManipulations,
        string? modelFile = null,
        bool ownShare = false)
        => WriteAttributeGroupsCore(
            modFolder, resolvedGamePath, tags, masks,
            identity => PlanImcGroupEntry(identity, sourceManipulations, GameImcEntries(resolvedGamePath, identity)),
            modelFile, ownShare);

    /// <summary>
    /// <see cref="WriteAttributeGroups"/> for an export into a mod Penumbra has: <paramref name="warnings"/> gets why it failed, and which
    /// new options start off.
    /// </summary>
    /// <returns>The new options that start on, for the reload to turn on (<see cref="ModActivation.ReloadModOnFramework"/>).</returns>
    internal IReadOnlyList<(string Group, string Option)> WriteExportGroups(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        JsonArray? sourceManipulations,
        List<string> warnings,
        string? modelFile = null,
        bool ownShare = false)
        => AddExportOptions(modFolder, resolvedGamePath, warnings,
            () => WriteAttributeGroups(modFolder, resolvedGamePath, tags, masks, sourceManipulations, modelFile, ownShare));

    /// <param name="write">Writes the groups; an error text, or null.</param>
    internal static IReadOnlyList<(string Group, string Option)> AddExportOptions(
        string modFolder, string resolvedGamePath, List<string> warnings, Func<string?> write)
    {
        string? error = null;
        IReadOnlyList<(string Group, string Option, bool On)> added = [];
        try
        {
            var before = PartOptions(modFolder, resolvedGamePath);
            error = write();
            added = AddedPartOptions(modFolder, resolvedGamePath, before);
        }
        catch (Exception e)
        {
            // The model is written by now, so this is a warning beside it, not the end of the export's other steps.
            error ??= $"attribute_group_write_failed: {e.Message}";
        }
        if (error is not null)
            warnings.Add($"Penumbra attribute group setup failed: {AttributeGroupErrorMessage(error)}");
        warnings.AddRange(OffWarnings(added));
        return [.. added.Where(option => option.On).Select(option => (option.Group, option.Option))];
    }

    /// <summary> The entry a generated IMC group starts from; with <see cref="OnlyAttributes"/> Penumbra takes everything but the mask from the game's file. </summary>
    private sealed record ImcGroupEntry(JsonObject? Entry, bool OnlyAttributes, string? Error = null);

    private static string? WriteAttributeGroupsCore(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        Func<AttributeModelIdentity, ImcGroupEntry> resolveImcEntry,
        string? modelFile,
        bool ownShare)
    {
        var inputError = NormalizeAttributeGroupInput(
            resolvedGamePath, tags, masks, out var identity, out var suffixMasks, out _);
        if (inputError is not null)
            return inputError;
        ImcGroupEntry? imcEntry = null;
        string? refusal = null;
        if (identity is not null && suffixMasks.Count > 0)
        {
            imcEntry = resolveImcEntry(identity);
            // Part toggles the checks refuse get no IMC group, and the item's group goes too, other races' shares
            // included, or it would keep undoing the mod's variants; the atrx_ toggles are still written. The refusal is the warning.
            if (imcEntry.Error is not null)
                (refusal, imcEntry) = (imcEntry.Error, null);
            else if (imcEntry.Entry is null)
                return "attribute_group_imc_unavailable: Couldn't read this model's current IMC entry. Re-import it with game data available, then export again.";
        }

        // meta.json is read and written as one step under the gate Studio's writers take too.
        lock (Studio.Services.Project.ModFiles.Gate)
        {
            try
            {
                var error = PrepareAttributeGroups(
                    modFolder, resolvedGamePath, tags, masks, imcEntry, out var prepared, withoutImc: refusal is not null,
                    modelFile, ownShare);
                if (error is not null)
                    return error;
                return (prepared is null ? null : CommitAttributeGroups(prepared)) ?? refusal;
            }
            catch (Exception error)
            {
                // The model is written by now, so this is a warning beside it, not the end of the export's other steps.
                return $"attribute_group_write_failed: {error.Message}";
            }
        }
    }

    /// <summary>
    /// Plans a generated IMC group. Penumbra writes it to every variant of the game's file, before the
    /// mod's own IMC entries, so those would be lost. A mod without IMC changes of its own keeps the
    /// game's entries (OnlyAttributes). A mod that changes them, such as a swap pointing every variant
    /// at its one material, gets its entries written into the group when they're all the same; when
    /// they differ, no single group can keep them and none is made. <paramref name="gameEntries"/> holds
    /// the game's entries by variant, 0 to the file's count; without it, only the mod's variant 1 is known.
    /// Null <paramref name="sourceManipulations"/> means the import couldn't read the mod's entries: then a model
    /// with variants gets no group, since it could undo entries nobody knows.
    /// </summary>
    private static ImcGroupEntry PlanImcGroupEntry(
        AttributeModelIdentity identity,
        JsonArray? sourceManipulations,
        IReadOnlyList<JsonObject>? gameEntries)
    {
        var own = SourceImcEntries(identity, sourceManipulations);
        if (gameEntries is not { Count: > 1 })
            return Usable(new ImcGroupEntry(own.GetValueOrDefault(1) ?? gameEntries?.FirstOrDefault(), true));
        if (sourceManipulations is null)
            return new ImcGroupEntry(null, false,
                "attribute_group_imc_unknown: The import didn't read this mod's variant settings, so a part toggle group could undo them. " +
                "Import the model again, then export.");

        var count = gameEntries.Count - 1;
        if (own.All(pair => pair.Key < 1 || pair.Key > count || SameImcEntry(pair.Value, gameEntries[pair.Key])))
            return Usable(new ImcGroupEntry(gameEntries[1], true));
        var effective = Enumerable.Range(1, count)
            .Select(variant => own.GetValueOrDefault(variant) ?? gameEntries[variant])
            .ToList();
        if (effective.All(entry => SameImcEntry(entry, effective[0])))
            return Usable(new ImcGroupEntry(effective[0], false));
        // Variants that differ only in their effect still get a group, with the most common one: gear often
        // keeps a leftover VfxId from the item it was made from, and losing it is no reason to refuse the toggles.
        if (effective.All(entry => SameImcEntry(entry, effective[0], ignoreVfx: true)))
        {
            var entry = effective[0].DeepClone().AsObject();
            entry["VfxId"] = effective
                .GroupBy(item => JsonIntFlexible(item["VfxId"]))
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key)
                .First().Key;
            return Usable(new ImcGroupEntry(entry, false));
        }
        return new ImcGroupEntry(null, false,
            "attribute_group_imc_mixed: This mod changes the materials, decals or sounds of some variants, " +
            "and a part toggle group would undo that. Set up the part toggles in Penumbra instead.");

        static ImcGroupEntry Usable(ImcGroupEntry plan)
            => plan.Entry is not null && JsonIntFlexible(plan.Entry["MaterialId"]) is >= 1 and <= byte.MaxValue ? plan : plan with { Entry = null };
    }

    private static bool SameImcEntry(JsonObject first, JsonObject second, bool ignoreVfx = false)
        => new[] { "MaterialId", "DecalId", "VfxId", "MaterialAnimationId", "SoundId" }
            .All(key => (ignoreVfx && key == "VfxId") || JsonIntFlexible(first[key]) == JsonIntFlexible(second[key]));

    /// <summary> The game's IMC entries of the model's part, by variant from 0 to the file's count; null when there's no file. </summary>
    private IReadOnlyList<JsonObject>? GameImcEntries(string resolvedGamePath, AttributeModelIdentity identity)
    {
        try
        {
            var path = NormalizeGamePath(resolvedGamePath);
            var modelIndex = path.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase);
            if (modelIndex <= 0)
                return null;
            var folder = path[..modelIndex];
            var folderName = folder[(folder.LastIndexOf('/') + 1)..];
            var imc = _data.GetFile<ImcFile>($"{folder}/{folderName}.imc");
            if (imc is null)
                return null;

            var logicalPart = identity.AtrSlot switch
            {
                "Head" or "Ears" => 0,
                "Body" or "Neck" => 1,
                "Hands" or "Wrists" => 2,
                "Legs" or "RFinger" => 3,
                "Feet" or "LFinger" => 4,
                _ => -1,
            };
            if (logicalPart < 0 || (imc.PartMask & (1 << logicalPart)) == 0)
                return null;
            var partIndex = 0;
            for (var bit = 0; bit < logicalPart; ++bit)
                if ((imc.PartMask & (1 << bit)) != 0)
                    ++partIndex;

            var entries = new List<JsonObject> { Entry(imc.GetDefaultVariant(partIndex)) };
            for (var variant = 0; variant < imc.Count; ++variant)
                entries.Add(Entry(imc.GetVariant(partIndex, variant)));
            return entries;
        }
        catch (Exception error)
        {
            _log.Debug(error, "Could not resolve the game IMC entry for {GamePath}.", resolvedGamePath);
            return null;
        }

        static JsonObject Entry(ImcFile.ImageChangeData entry)
            => ImcEntry(
                entry.MaterialId,
                entry.DecalId,
                entry.VfxId,
                entry.MaterialAnimationId,
                entry.AttributeMask,
                entry.SoundId > 0x3F ? entry.SoundId >> 10 : entry.SoundId);
    }

    /// <summary> The mod's own IMC entries for the model's part, by variant; the first one captured for a variant wins, as in Penumbra. </summary>
    private static Dictionary<int, JsonObject> SourceImcEntries(
        AttributeModelIdentity identity,
        JsonArray? sourceManipulations)
    {
        var result = new Dictionary<int, JsonObject>();
        if (sourceManipulations is null)
            return result;
        foreach (var item in sourceManipulations.OfType<JsonObject>())
        {
            if (!string.Equals(JsonString(item["Type"]), "Imc", StringComparison.OrdinalIgnoreCase) ||
                item["Manipulation"] is not JsonObject manipulation ||
                manipulation["Entry"] is not JsonObject entry ||
                !string.Equals(JsonString(manipulation["ObjectType"]), identity.ObjectType,
                    StringComparison.OrdinalIgnoreCase) ||
                JsonIntFlexible(manipulation["PrimaryId"]) != identity.Id ||
                result.ContainsKey(JsonIntFlexible(manipulation["Variant"])))
                continue;
            if (identity.ObjectType is "Equipment" or "Accessory")
            {
                if (!string.Equals(JsonString(manipulation["EquipSlot"]), identity.EquipSlot,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else if (!string.Equals(JsonString(manipulation["BodySlot"]), identity.BodySlot,
                         StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var materialId = JsonIntFlexible(entry["MaterialId"]);
            if (materialId is < 1 or > byte.MaxValue)
                continue;
            result[JsonIntFlexible(manipulation["Variant"])] = ImcEntry(
                materialId,
                JsonByteOrZero(entry["DecalId"]),
                JsonByteOrZero(entry["VfxId"]),
                JsonByteOrZero(entry["MaterialAnimationId"]),
                JsonIntFlexible(entry["AttributeMask"]),
                Math.Clamp(JsonIntFlexible(entry["SoundId"]), 0, 0x3F));
        }
        return result;
    }

    private static int JsonByteOrZero(JsonNode? node)
    {
        var value = JsonIntFlexible(node);
        return value is >= byte.MinValue and <= byte.MaxValue ? value : 0;
    }

    private static string? PrepareAttributeGroups(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        ImcGroupEntry? imcEntry,
        out AttributeGroupWrite? prepared,
        bool withoutImc = false,
        string? modelFile = null,
        bool ownShare = false)
    {
        prepared = null;
        var inputError = NormalizeAttributeGroupInput(
            resolvedGamePath, tags, masks, out var identity, out var suffixMasks, out var customTags);
        if (inputError is not null)
            return inputError;
        // An export without tags only takes its model's share out of the item's groups; a model they can't hold has none.
        var withoutTags = tags is not { Count: > 0 };
        if (withoutTags)
            identity = IsSafeGamePath(resolvedGamePath) ? ParseAttributeModelIdentity(resolvedGamePath) : null;
        if (identity is null)
            return withoutTags ? null : "attribute_group_invalid: This isn't a supported gear, accessory, hair or face model path.";

        var metaPath = Path.Combine(modFolder, "meta.json");
        var meta = LoadV4ModMetadata(modFolder);
        var groups = meta["Groups"] as JsonArray ?? new JsonArray();
        meta["Groups"] = groups;
        var markerPath = NormalizeGamePath(resolvedGamePath);
        var atrMarker = new ManagedMarker("atr", identity);
        var imcMarker = new ManagedMarker("imc", identity);
        var previousManagedAtrTags = ManagedAtrTags(groups, atrMarker);
        var compatibleDefaultTags = new HashSet<string>(previousManagedAtrTags, StringComparer.Ordinal);
        compatibleDefaultTags.UnionWith(customTags);
        if (customTags.Count > 0 && HasUnmanagedAtrConflict(
                meta, atrMarker, identity, compatibleDefaultTags))
            return "attribute_group_conflict: A Penumbra option already has an atrx_ toggle for this model ID and slot. Remove it, then export again.";

        // The groups belong to the item (set ID and slot), shared by every race's model of it. Each model
        // keeps its own tags in them: an export replaces only its model's share, and a group goes once
        // no model has anything left in it. A mashup group's model shares the original's game path, so its
        // share is keyed by its own file too, also when it has no tags yet or lost them all.
        var model = Path.GetFileName(markerPath).ToLowerInvariant();
        var atrShares = Contributions(groups, atrMarker, false);
        var imcShares = Contributions(groups, imcMarker, true);
        if (modelFile is not null)
        {
            var ownKey = $"{model}@{NormalizeGamePath(modelFile).ToLowerInvariant()}";
            if (ownShare || atrShares.ContainsKey(ownKey) || imcShares.ContainsKey(ownKey) || MashupMaps(groups, modelFile))
                model = ownKey;
        }
        if (withoutTags && !atrShares.ContainsKey(model) && !imcShares.ContainsKey(model))
            return null;
        if (customTags.Count > 0)
            atrShares[model] = new HashSet<string>(customTags, StringComparer.Ordinal);
        else
            atrShares.Remove(model);
        KeepUnknownShare(atrShares);
        var mergedAtrTags = atrShares.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal)
            .OrderBy(tag => tag, StringComparer.Ordinal).ToList();
        UpdateManagedAtrDefaults(meta, identity, previousManagedAtrTags, mergedAtrTags);

        var ownsImc = suffixMasks.Count > 0 && !withoutImc;
        if (ownsImc && imcEntry?.Entry is null)
            return "attribute_group_imc_unavailable: No current IMC entry was supplied for the generated group.";
        if (withoutImc)
            // The refusal is about the item's IMC file, the same for every race's model of it.
            imcShares.Clear();
        else if (ownsImc)
            imcShares[model] = new HashSet<string>(suffixMasks.Keys, StringComparer.Ordinal);
        else
            imcShares.Remove(model);
        KeepUnknownShare(imcShares);
        var mergedSuffixes = imcShares.Values.SelectMany(set => set).Distinct(StringComparer.Ordinal)
            .Where(suffix => suffix.Length == 1 && suffix[0] is >= 'a' and <= 'j').ToList();
        if (mergedSuffixes.Count > 0)
        {
            var mergedMasks = mergedSuffixes.ToDictionary(suffix => suffix, suffix => 1 << (suffix[0] - 'a'), StringComparer.Ordinal);
            UpsertAttributeGroup(
                groups,
                imcMarker,
                Describe(imcMarker, imcShares),
                GeneratedAttributeGroupName(identity, markerPath, "IMC"),
                existing =>
                {
                    // Another model's toggles stay when this one has none: keep the group's own entry.
                    var entry = ownsImc ? imcEntry!.Entry! : existing?["DefaultEntry"]?.DeepClone() as JsonObject;
                    var only = ownsImc ? imcEntry!.OnlyAttributes : existing?["OnlyAttributes"]?.GetValue<bool>() ?? true;
                    return BuildImcAttributeGroup(existing, identity, mergedMasks, entry!, only);
                });
        }
        else
        {
            RemoveManagedAttributeGroup(groups, imcMarker);
        }
        if (mergedAtrTags.Count > 0)
        {
            UpsertAttributeGroup(
                groups,
                atrMarker,
                Describe(atrMarker, atrShares),
                GeneratedAttributeGroupName(identity, markerPath, "ATR"),
                existing => BuildAtrAttributeGroup(existing, identity, mergedAtrTags));
        }
        else
        {
            RemoveManagedAttributeGroup(groups, atrMarker);
        }
        TouchV4ModMetadata(meta);
        prepared = new AttributeGroupWrite(metaPath, meta);
        return null;
    }

    /// <summary> Whether a mashup group maps <paramref name="modelFile"/>. </summary>
    private static bool MashupMaps(JsonArray groups, string modelFile)
        => groups.OfType<JsonObject>().Any(group =>
            JsonString(group["Description"])?.StartsWith(MashupPlanning.MashupDescriptionPrefix, StringComparison.Ordinal) == true &&
            (group["Options"] as JsonArray ?? []).Any(option => MapsFile(option, modelFile.Replace('\\', '/'))));

    private static string? CommitAttributeGroups(AttributeGroupWrite prepared)
    {
        try
        {
            WriteJsonAtomic(prepared.Path, prepared.Document);
            return null;
        }
        catch (Exception error)
        {
            return $"attribute_group_write_failed: {error.Message}";
        }
    }

    internal static string? WriteAttributeGroupsForRegression(
        string modFolder,
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        JsonArray? sourceManipulations = null,
        IReadOnlyList<JsonObject>? gameImcEntries = null,
        string? modelFile = null,
        bool ownShare = false)
        => WriteAttributeGroupsCore(
            modFolder, resolvedGamePath, tags, masks,
            identity => PlanImcGroupEntry(identity, sourceManipulations, gameImcEntries),
            modelFile, ownShare);

    private static string? NormalizeAttributeGroupInput(
        string resolvedGamePath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, int>? masks,
        out AttributeModelIdentity? identity,
        out Dictionary<string, int> suffixMasks,
        out List<string> customTags)
    {
        identity = null;
        suffixMasks = new Dictionary<string, int>(StringComparer.Ordinal);
        customTags = [];
        if (tags is null || tags.Count == 0)
            return null;
        if (!IsSafeGamePath(resolvedGamePath))
            return "attribute_group_invalid: The model path is invalid.";

        identity = ParseAttributeModelIdentity(resolvedGamePath);
        if (identity is null)
            return "attribute_group_invalid: This isn't a supported gear, accessory, hair or face model path.";
        if (tags.Count > 512)
            return "attribute_group_invalid: Too many model attributes.";

        var (family, slotName) = VariantFamily(identity.AtrSlot);
        var otherFamily = new List<string>();
        foreach (var tag in tags.Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 128 ||
                !Regex.IsMatch(tag, "^[a-z0-9_]+$", RegexOptions.CultureInvariant))
                return "attribute_group_invalid: Attribute names can only use lowercase letters, numbers and underscores.";

            if (TryGetStandardAttributeSuffix(tag, out var suffix))
            {
                // The game has no IMC file for hair or faces, and Penumbra
                // cannot load an IMC group for them.
                if (identity.ObjectType == "Character")
                    continue;
                // A model's IMC entry only toggles its own slot's tags, such as
                // atr_nv_ on a necklace; another slot's tags would never hide.
                if (!tag.StartsWith($"atr_{family}_", StringComparison.Ordinal))
                {
                    otherFamily.Add(tag);
                    continue;
                }
                // IMC columns are semantic suffix bits, not positions in the
                // model's attribute table. Canonicalize this here as well as
                // in Blender so older payloads cannot shift A/B/C to D/E/F.
                suffixMasks[suffix] = 1 << (suffix[0] - 'a');
                continue;
            }

            if (tag.StartsWith("atrx_", StringComparison.Ordinal))
            {
                if (tag.Length is < 5 or > 30)
                    return $"attribute_group_invalid: Custom attribute {tag} must be 5 to 30 characters long.";
                customTags.Add(tag);
                continue;
            }

            // The game's own attributes, including the hair variants and the face
            // toggles that Glamourer and character creation drive, are valid model
            // attributes but are deliberately not part of the generated Penumbra
            // groups. Add-ons before 2.0.0 still send atr_hv_.
            if (GameAttributeNames.Contains(tag) ||
                Regex.IsMatch(tag, "^atr_(?:hv_[a-h]|fv_[a-g])$", RegexOptions.CultureInvariant))
                continue;

            return $"attribute_group_invalid: Custom attribute {tag} must start with atrx_, so it wasn't added as a Penumbra toggle.";
        }

        if (otherFamily.Count > 0)
        {
            otherFamily.Sort(StringComparer.Ordinal);
            return $"attribute_group_invalid: {(slotName[0] == 'e' ? "An" : "A")} {slotName} model only toggles atr_{family}_ tags, so {string.Join(", ", otherFamily)} " +
                   $"would never hide. Rename {(otherFamily.Count == 1 ? "it" : "them")} to " +
                   $"{string.Join(", ", otherFamily.Select(tag => $"atr_{family}_{tag[^1]}"))}.";
        }

        customTags = customTags.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        return null;
    }

    /// <summary> The variant tag family a gear or accessory slot's IMC entry toggles, and the slot's name for messages. </summary>
    private static (string Family, string SlotName) VariantFamily(string atrSlot) => atrSlot switch
    {
        "Head" => ("mv", "head"),
        "Body" => ("tv", "body"),
        "Hands" => ("gv", "glove"),
        "Legs" => ("dv", "leg"),
        "Feet" => ("sv", "shoe"),
        "Ears" => ("ev", "earring"),
        "Neck" => ("nv", "necklace"),
        "Wrists" => ("wv", "bracelet"),
        "RFinger" or "LFinger" => ("rv", "ring"),
        _ => ("", atrSlot),
    };

    private static bool TryGetStandardAttributeSuffix(string tag, out string suffix)
    {
        suffix = "";
        // IMC attribute masks have ten bits, _a to _j.
        var match = Regex.Match(
            tag,
            "^atr_(?:" + string.Join("|", AttributeGroupFamilies) + ")_(?<suffix>[a-j])$",
            RegexOptions.CultureInvariant);
        if (!match.Success)
            return false;
        suffix = match.Groups["suffix"].Value;
        return true;
    }

    internal static AttributeModelIdentity? ParseAttributeModelIdentity(string gamePath)
    {
        var path = NormalizeGamePath(gamePath);
        Match match;
        string slot;
        string objectType;
        string equipSlot;
        string bodySlot;
        if (path.StartsWith("chara/equipment/", StringComparison.OrdinalIgnoreCase))
        {
            match = Regex.Match(path,
                @"^chara/equipment/e(?<id>\d{4})/model/c(?<race>\d{4})e\k<id>_(?<slot>met|top|glv|dwn|sho)\.mdl$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            objectType = "Equipment";
            bodySlot = "Unknown";
            equipSlot = slot = match.Success ? match.Groups["slot"].Value.ToLowerInvariant() : "";
        }
        else if (path.StartsWith("chara/accessory/", StringComparison.OrdinalIgnoreCase))
        {
            match = Regex.Match(path,
                @"^chara/accessory/a(?<id>\d{4})/model/c(?<race>\d{4})a\k<id>_(?<slot>ear|nek|wrs|rir|ril)\.mdl$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            objectType = "Accessory";
            bodySlot = "Unknown";
            equipSlot = slot = match.Success ? match.Groups["slot"].Value.ToLowerInvariant() : "";
        }
        else if (path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
        {
            match = Regex.Match(path,
                @"^chara/human/c(?<race>\d{4})/obj/(?<kind>hair|face)/(?<kindId>[hf])(?<id>\d{4})/model/c\k<race>\k<kindId>\k<id>_(?<slot>hir|fac)\.mdl$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            objectType = "Character";
            equipSlot = "Nothing";
            slot = match.Success && match.Groups["kind"].Value.Equals("face", StringComparison.OrdinalIgnoreCase)
                ? "Face" : "Hair";
            bodySlot = slot;
        }
        else
        {
            return null;
        }

        if (!match.Success || !int.TryParse(match.Groups["race"].Value, out var raceCode) ||
            !int.TryParse(match.Groups["id"].Value, out var id) ||
            raceCode is < 101 or > 1801 || raceCode % 100 != 1)
            return null;

        var atrSlot = slot switch
        {
            "met" => "Head",
            "top" => "Body",
            "glv" => "Hands",
            "dwn" => "Legs",
            "sho" => "Feet",
            "ear" => "Ears",
            "nek" => "Neck",
            "wrs" => "Wrists",
            "rir" => "RFinger",
            "ril" => "LFinger",
            // The human branch already names its slot after Penumbra's HumanSlot.
            "Hair" or "Face" => slot,
            _ => "Unknown",
        };
        equipSlot = equipSlot switch
        {
            "met" => "Head",
            "top" => "Body",
            "glv" => "Hands",
            "dwn" => "Legs",
            "sho" => "Feet",
            "ear" => "Ears",
            "nek" => "Neck",
            "wrs" => "Wrists",
            "rir" => "RFinger",
            "ril" => "LFinger",
            _ => equipSlot,
        };
        return new AttributeModelIdentity(id, raceCode, atrSlot, objectType, equipSlot, bodySlot);
    }

    /// <summary>
    /// What marks a generated group as ours: the group kind (atr or imc) with the object kind, set ID and
    /// slot, so every race's model of an item shares one group. Builds before this wrote the model path
    /// (atr|chara/.../c0201e0123_top.mdl) instead; those groups still match for the same set ID and slot.
    /// </summary>
    private sealed record ManagedMarker(string Kind, AttributeModelIdentity Identity)
    {
        public string Canonical =>
            $"{AttributeGroupDescriptionPrefix}{Kind}|{Identity.ObjectType}|{Identity.Id:D4}|{Identity.AtrSlot}";

        public bool Matches(string? description)
        {
            if (description is null)
                return false;
            if (string.Equals(description, Canonical, StringComparison.Ordinal))
                return true;
            description = FirstLine(description);
            if (string.Equals(description, Canonical, StringComparison.Ordinal))
                return true;
            var head = $"{AttributeGroupDescriptionPrefix}{Kind}|";
            if (!description.StartsWith(head, StringComparison.Ordinal))
                return false;
            var legacy = ParseAttributeModelIdentity(description[head.Length..]);
            return legacy is not null && legacy.ObjectType == Identity.ObjectType &&
                   legacy.Id == Identity.Id && legacy.AtrSlot == Identity.AtrSlot;
        }
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOf('\n');
        return (end < 0 ? text : text[..end]).TrimEnd('\r');
    }

    // The marker line, then one "from|model|tag,tag" line per model that put toggles in the group ("from||" for no known model).
    private static string Describe(ManagedMarker marker, Dictionary<string, HashSet<string>> shares)
        => marker.Canonical + string.Concat(shares.Where(pair => pair.Value.Count > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"\nfrom|{pair.Key}|{string.Join(',', pair.Value.OrderBy(tag => tag, StringComparer.Ordinal))}"));

    /// <summary>
    /// A group whose from lines were lost (its description edited in Penumbra) credits its tags to no known model (""). They stay
    /// until a model exports them: then they are that model's, and it can drop them.
    /// </summary>
    private static void KeepUnknownShare(Dictionary<string, HashSet<string>> shares)
    {
        if (!shares.TryGetValue("", out var unknown))
            return;
        foreach (var (model, tags) in shares)
            if (model.Length > 0)
                unknown.ExceptWith(tags);
        if (unknown.Count == 0)
            shares.Remove("");
    }

    /// <summary>
    /// The tags (IMC: suffixes) each model contributed to the item's group, by model file name. A group of
    /// an earlier build has no from lines: its tags count as those of the model path in its marker.
    /// </summary>
    private static Dictionary<string, HashSet<string>> Contributions(JsonArray groups, ManagedMarker marker, bool imc)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string model, IEnumerable<string> tags)
        {
            if (!result.TryGetValue(model, out var set))
                result[model] = set = new HashSet<string>(StringComparer.Ordinal);
            set.UnionWith(tags);
        }
        foreach (var group in FindManagedGroups(groups, marker))
        {
            var lines = (JsonString(group["Description"]) ?? "").Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            var from = lines.Skip(1).Where(line => line.StartsWith("from|", StringComparison.Ordinal))
                .Select(line => line.Split('|', 3)).Where(parts => parts.Length == 3).ToList();
            if (from.Count > 0)
            {
                foreach (var parts in from)
                    Add(parts[1], parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries));
                continue;
            }
            var head = $"{AttributeGroupDescriptionPrefix}{marker.Kind}|";
            var model = lines[0].StartsWith(head, StringComparison.Ordinal) && lines[0] != marker.Canonical
                ? Path.GetFileName(lines[0][head.Length..]).ToLowerInvariant()
                : "";
            IEnumerable<string> tags = imc
                ? (group["Options"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(option => JsonString(option["Name"])?.ToLowerInvariant() ?? "")
                : DescendantObjects(group)
                    .Where(item => string.Equals(JsonString(item["Type"]), "Atr", StringComparison.OrdinalIgnoreCase) &&
                                   item["Manipulation"] is JsonObject)
                    .Select(item => JsonString(((JsonObject)item["Manipulation"]!)["Attribute"]) ?? "")
                    .Where(tag => tag.StartsWith("atrx_", StringComparison.Ordinal));
            Add(model, tags);
        }
        return result;
    }

    private static List<JsonObject> FindManagedGroups(JsonArray groups, ManagedMarker marker)
        => groups.OfType<JsonObject>().Where(group => marker.Matches(JsonString(group["Description"]))).ToList();

    private static string GeneratedAttributeGroupName(
        AttributeModelIdentity identity, string path, string kind)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var baseName = $"XIV Instant Edit {stem} Parts ({kind})";
        return baseName.Length <= 120 ? baseName : baseName[..120].TrimEnd();
    }

    private static void UpsertAttributeGroup(
        JsonArray groups,
        ManagedMarker marker,
        string description,
        string requestedName,
        Func<JsonObject?, JsonObject> builder)
    {
        var existingIndex = -1;
        JsonObject? existing = null;
        for (var index = 0; index < groups.Count; ++index)
        {
            if (groups[index] is not JsonObject group || !marker.Matches(JsonString(group["Description"])))
                continue;
            if (existing is null)
            {
                existing = group;
                existingIndex = index;
            }
            else
            {
                // A second group for the same item (one per race, from earlier builds) was merged into the
                // first by the caller; Penumbra would only use one of them.
                groups.RemoveAt(index--);
            }
        }

        var name = existing is null
            ? UniqueAttributeGroupName(groups, requestedName)
            : JsonString(existing["Name"]) ?? requestedName;
        var priority = existing is null
            ? NextAttributeGroupPriority(groups)
            : JsonInt(existing["Priority"]);
        var result = builder(existing);
        result["Id"] = ReadGuid(existing?["Id"])?.ToString("D") ?? Guid.NewGuid().ToString("D");
        result["Name"] = name;
        result["Description"] = description;
        result["Priority"] = priority;
        if (existingIndex >= 0)
            groups[existingIndex] = result;
        else
            groups.Add(result);
    }

    private static void RemoveManagedAttributeGroup(JsonArray groups, ManagedMarker marker)
    {
        for (var index = groups.Count - 1; index >= 0; --index)
        {
            if (groups[index] is JsonObject group && marker.Matches(JsonString(group["Description"])))
                groups.RemoveAt(index);
        }
    }

    private static int NextAttributeGroupPriority(JsonArray groups)
    {
        var highest = groups.OfType<JsonObject>().Select(group => JsonInt(group["Priority"]))
            .DefaultIfEmpty(0).Max();
        if (highest == int.MaxValue)
            throw new InvalidDataException("attribute_group_priority_exhausted");
        return highest + 1;
    }

    /// <summary>
    /// The options' names, in their order. One already there keeps its name, as the user may have renamed it and a reload puts
    /// each collection's picks back by name; a new one whose name such an option has gets a number after it.
    /// </summary>
    private static string[] OptionNames<T>(IReadOnlyList<T> order, Func<T, int> earlierIndex, IReadOnlyList<JsonObject> earlier, Func<T, string> nameOf)
    {
        var names = order.Select(key => earlierIndex(key) is >= 0 and var at ? JsonString(earlier[at]["Name"]) : null).ToArray();
        var used = names.OfType<string>().ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < names.Length; index++)
        {
            if (names[index] is { Length: > 0 })
                continue;
            var name = nameOf(order[index]);
            for (var number = 2; !used.Add(name); number++)
                name = $"{nameOf(order[index])} ({number})";
            names[index] = name;
        }
        return names!;
    }

    private static string UniqueAttributeGroupName(JsonArray groups, string requested)
    {
        var names = groups.OfType<JsonObject>()
            .Select(group => JsonString(group["Name"]))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(requested))
            return requested;
        for (var suffix = 2; suffix < 10000; ++suffix)
        {
            var suffixText = $" ({suffix})";
            var prefix = requested[..Math.Min(requested.Length, 120 - suffixText.Length)].TrimEnd();
            var candidate = prefix + suffixText;
            if (!names.Contains(candidate))
                return candidate;
        }
        throw new InvalidDataException("Couldn't find a free Penumbra attribute group name.");
    }

    private static JsonObject BuildImcAttributeGroup(
        JsonObject? existing,
        AttributeModelIdentity identity,
        IReadOnlyDictionary<string, int> suffixMasks,
        JsonObject defaultImcEntry,
        bool onlyAttributes)
    {
        var result = existing?.DeepClone() as JsonObject ?? new JsonObject();
        result["Type"] = "Imc";
        result["AllVariants"] = true;
        // With OnlyAttributes, only the attribute mask changes and every variant keeps the game's materials,
        // decals and VFX. Without it, every variant gets the default entry: the one the mod gives them all.
        result["OnlyAttributes"] = onlyAttributes;
        result["Identifier"] = new JsonObject
        {
            ["PrimaryId"] = identity.Id,
            ["SecondaryId"] = 0,
            ["Variant"] = 1,
            ["ObjectType"] = identity.ObjectType,
            ["EquipSlot"] = identity.EquipSlot,
            ["BodySlot"] = identity.BodySlot,
        };
        var groupEntry = defaultImcEntry.DeepClone().AsObject();
        groupEntry["AttributeMask"] = 0;
        result["DefaultEntry"] = groupEntry;
        // Penumbra keeps an Imc group's settings as a bitmask by option too, so the options keep their places
        // (found by their mask, one bit per suffix) and new suffixes go last, switched on.
        var options = (existing?["Options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var earlier = options
            .Select(option => option["AttributeMask"] is JsonValue mask && mask.TryGetValue<int>(out var bits) ? bits : 0).ToList();
        var order = earlier.Where(bits => suffixMasks.Values.Contains(bits)).Distinct()
            .Concat(suffixMasks.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).Where(bits => !earlier.Contains(bits)))
            .ToList();
        var suffixOf = suffixMasks.ToDictionary(pair => pair.Value, pair => pair.Key);
        var names = OptionNames(order, earlier.IndexOf, options, bits => suffixOf[bits].ToUpperInvariant());
        result["Options"] = new JsonArray(order.Select((bits, index) => (JsonNode)new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["Name"] = names[index],
            ["Description"] = $"Enable model parts tagged with suffix _{suffixOf[bits]}.",
            ["AttributeMask"] = bits,
        }).ToArray());
        result["DefaultSettings"] = existing?["DefaultSettings"] is JsonValue value && value.TryGetValue<ulong>(out var old)
            ? (int)MovedDefaults(order, earlier.IndexOf, old, true)
            : (1 << order.Count) - 1;
        return result;
    }

    /// <summary>
    /// A group's default settings with each option's bit moved to its new place in <paramref name="order"/>;
    /// an option new to the group is on when <paramref name="fresh"/>.
    /// </summary>
    private static ulong MovedDefaults<T>(IReadOnlyList<T> order, Func<T, int> earlierIndex, ulong old, bool fresh)
    {
        ulong moved = 0;
        for (var index = 0; index < order.Count && index < 64; index++)
        {
            var from = earlierIndex(order[index]);
            if (from < 0 ? fresh : from < 64 && (old & (1UL << from)) != 0)
                moved |= 1UL << index;
        }
        return moved;
    }

    internal static JsonObject ImcEntry(
        int materialId,
        int decalId,
        int vfxId,
        int materialAnimationId,
        int attributeMask,
        int soundId)
        => new()
        {
            ["MaterialId"] = materialId,
            ["DecalId"] = decalId,
            ["VfxId"] = vfxId,
            ["MaterialAnimationId"] = materialAnimationId,
            ["AttributeMask"] = attributeMask,
            ["SoundId"] = soundId,
        };

    /// <param name="turnOn">Names for tags whose options, when new, start on; an export's new options start off, named after their tag.</param>
    private static JsonObject BuildAtrAttributeGroup(
        JsonObject? existing,
        AttributeModelIdentity identity,
        IReadOnlyList<string> customTags,
        IReadOnlyDictionary<string, string>? turnOn = null)
    {
        var result = existing?.DeepClone() as JsonObject ?? new JsonObject();
        result["Type"] = "Multi";
        // Penumbra keeps a Multi group's settings as a bitmask by option, so the options keep their places
        // (found by the tag they toggle, as the user may rename them) and new tags go last.
        var options = (existing?["Options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var earlier = options.Select(OptionTag).ToList();
        var order = earlier.OfType<string>().Where(tag => customTags.Contains(tag)).Distinct(StringComparer.Ordinal)
            .Concat(customTags.Where(tag => !earlier.Contains(tag)).OrderBy(tag => tag, StringComparer.Ordinal)).ToList();
        ulong? defaults = existing?["DefaultSettings"] is JsonValue value && value.TryGetValue<ulong>(out var mask) ? mask : null;
        var names = OptionNames(order, tag => earlier.IndexOf(tag), options, tag => turnOn?.GetValueOrDefault(tag) ?? tag);
        result["Options"] = new JsonArray(order.Select((tag, index) => (JsonNode)new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["Name"] = names[index],
            ["Description"] = $"Enable {tag}.",
            ["Manipulations"] = new JsonArray(BuildAtrManipulation(identity, tag, true)),
        }).ToArray());
        foreach (var property in new[] { "AllVariants", "OnlyAttributes", "Identifier", "DefaultEntry", "DefaultSettings" })
            result.Remove(property);
        if (defaults is not null || turnOn is not null)
        {
            // The default settings follow their options to their new places.
            var moved = MovedDefaults(order, earlier.IndexOf, defaults ?? 0, false);
            for (var index = 0; index < order.Count && index < 64; index++)
                if (turnOn?.ContainsKey(order[index]) == true && !earlier.Contains(order[index]))
                    moved |= 1UL << index;
            result["DefaultSettings"] = moved;
        }
        return result;

        static string? OptionTag(JsonObject option)
            => DescendantObjects(option["Manipulations"])
                   .Select(item => TryGetAtrManipulation(item, out _, out var attribute) ? attribute : null)
                   .FirstOrDefault(attribute => attribute is not null) ?? JsonString(option["Name"]);
    }

    private static JsonObject BuildAtrManipulation(
        AttributeModelIdentity identity,
        string tag,
        bool enabled)
        => new()
        {
            ["Type"] = "Atr",
            ["Manipulation"] = new JsonObject
            {
                ["Entry"] = enabled,
                ["Attribute"] = tag,
                ["Slot"] = identity.AtrSlot,
                ["Id"] = identity.Id,
                // Penumbra serializes Any Gender & Race as GenderRace.Unknown.
                ["GenderRaceCondition"] = 0,
            },
        };

    private static HashSet<string> ManagedAtrTags(JsonArray groups, ManagedMarker managedMarker)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in FindManagedGroups(groups, managedMarker).SelectMany(DescendantObjects))
            if (string.Equals(JsonString(item["Type"]), "Atr", StringComparison.OrdinalIgnoreCase) &&
                item["Manipulation"] is JsonObject manipulation &&
                JsonString(manipulation["Attribute"]) is { } attribute &&
                attribute.StartsWith("atrx_", StringComparison.Ordinal))
                result.Add(attribute);
        return result;
    }

    private static void UpdateManagedAtrDefaults(
        JsonObject meta,
        AttributeModelIdentity identity,
        IReadOnlySet<string> previousTags,
        IReadOnlyList<string> currentTags)
    {
        if (previousTags.Count == 0 && currentTags.Count == 0)
            return;
        var defaultData = meta["DefaultData"] as JsonObject;
        if (defaultData is null)
        {
            defaultData = new JsonObject
            {
                ["Files"] = new JsonObject(),
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray(),
            };
            meta["DefaultData"] = defaultData;
        }
        var manipulations = defaultData["Manipulations"] as JsonArray ?? new JsonArray();
        defaultData["Manipulations"] = manipulations;

        for (var index = manipulations.Count - 1; index >= 0; --index)
        {
            if (manipulations[index] is not JsonObject item ||
                !TryGetAtrManipulation(item, out var manipulation, out var attribute) ||
                !previousTags.Contains(attribute) ||
                !(AtrManipulationMatchesIdentity(manipulation, identity) ||
                  IsLegacyHumanAtrManipulation(manipulation, identity)) ||
                !IsFalse(manipulation["Entry"]))
                continue;
            manipulations.RemoveAt(index);
        }
        foreach (var tag in currentTags)
            if (!manipulations.OfType<JsonObject>().Any(item =>
                    TryGetAtrManipulation(item, out var manipulation, out var attribute) &&
                    string.Equals(attribute, tag, StringComparison.Ordinal) &&
                    AtrManipulationMatchesIdentity(manipulation, identity) &&
                    IsFalse(manipulation["Entry"])))
                manipulations.Add(BuildAtrManipulation(identity, tag, false));
    }

    /// <summary>
    /// <paramref name="manipulations"/> without the atrx_ toggles of the model at <paramref name="resolvedGamePath"/>, for a new mod that
    /// gets toggle groups of its own: the import captured them as they were switched in the source mod, and in the default data
    /// they would count as someone else's toggles for the same model.
    /// </summary>
    internal static JsonArray WithoutAtrToggles(JsonArray? manipulations, string resolvedGamePath)
    {
        var result = CloneManipulations(manipulations);
        if (ParseAttributeModelIdentity(resolvedGamePath) is not { } identity)
            return result;
        for (var index = result.Count - 1; index >= 0; --index)
            if (result[index] is JsonObject item && TryGetAtrManipulation(item, out var manipulation, out _) &&
                (IsLegacyHumanAtrManipulation(manipulation, identity) ||
                 (string.Equals(JsonString(manipulation["Slot"]), identity.AtrSlot, StringComparison.Ordinal) &&
                  JsonIntFlexible(manipulation["Id"]) == identity.Id)))
                result.RemoveAt(index);
        return result;
    }

    internal static JsonArray ManipulationsWithAtrDefaults(
        JsonArray? sourceManipulations,
        string resolvedGamePath,
        IReadOnlyList<string>? tags)
    {
        var result = CloneManipulations(sourceManipulations);
        var identity = ParseAttributeModelIdentity(resolvedGamePath);
        if (identity is null || tags is null)
            return result;
        // Source mods exported by older versions carry this model's toggles on
        // the invalid Unknown slot; move them to the real one so they apply.
        foreach (var item in result.OfType<JsonObject>())
            if (TryGetAtrManipulation(item, out var manipulation, out var attribute) &&
                tags.Contains(attribute, StringComparer.Ordinal) &&
                IsLegacyHumanAtrManipulation(manipulation, identity))
                manipulation["Slot"] = identity.AtrSlot;
        foreach (var tag in tags.Where(tag => tag.StartsWith("atrx_", StringComparison.Ordinal))
                     .Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal))
            if (!result.OfType<JsonObject>().Any(item =>
                    TryGetAtrManipulation(item, out var manipulation, out var attribute) &&
                    string.Equals(attribute, tag, StringComparison.Ordinal) &&
                    AtrManipulationMatchesIdentity(manipulation, identity) &&
                    IsFalse(manipulation["Entry"])))
                result.Add(BuildAtrManipulation(identity, tag, false));
        return result;
    }

    private static bool TryGetAtrManipulation(
        JsonObject item,
        out JsonObject manipulation,
        out string attribute)
    {
        manipulation = null!;
        attribute = "";
        if (!string.Equals(JsonString(item["Type"]), "Atr", StringComparison.OrdinalIgnoreCase) ||
            item["Manipulation"] is not JsonObject value ||
            JsonString(value["Attribute"]) is not { } name ||
            !name.StartsWith("atrx_", StringComparison.Ordinal))
            return false;
        manipulation = value;
        attribute = name;
        return true;
    }

    private static bool AtrManipulationMatchesIdentity(
        JsonObject manipulation,
        AttributeModelIdentity identity)
        => string.Equals(JsonString(manipulation["Slot"]), identity.AtrSlot, StringComparison.Ordinal) &&
           JsonIntFlexible(manipulation["Id"]) == identity.Id &&
           JsonIntFlexible(manipulation["GenderRaceCondition"]) == 0;

    // Before 2.0.0, hair and face exports wrote Slot "Unknown" with the model ID.
    // Penumbra drops that combination as invalid, so these entries never did anything.
    private static bool IsLegacyHumanAtrManipulation(
        JsonObject manipulation,
        AttributeModelIdentity identity)
        => identity.ObjectType == "Character" &&
           string.Equals(JsonString(manipulation["Slot"]), "Unknown", StringComparison.Ordinal) &&
           JsonIntFlexible(manipulation["Id"]) == identity.Id &&
           JsonIntFlexible(manipulation["GenderRaceCondition"]) == 0;

    private static bool IsFalse(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var result) && !result;

    private static bool HasUnmanagedAtrConflict(
        JsonObject meta,
        ManagedMarker managedMarker,
        AttributeModelIdentity identity,
        IReadOnlySet<string>? managedDefaultTags = null)
    {
        foreach (var group in (meta["Groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (managedMarker.Matches(JsonString(group["Description"])))
                continue;
            foreach (var item in DescendantObjects(group))
            {
                var attribute = item["Manipulation"] is JsonObject value
                    ? JsonString(value["Attribute"])
                    : null;
                if (!string.Equals(JsonString(item["Type"]), "Atr", StringComparison.OrdinalIgnoreCase) ||
                    item["Manipulation"] is not JsonObject manipulation ||
                    attribute is null || !attribute.StartsWith("atrx_", StringComparison.Ordinal))
                    continue;
                if (string.Equals(JsonString(manipulation["Slot"]), identity.AtrSlot, StringComparison.Ordinal) &&
                    JsonIntFlexible(manipulation["Id"]) == identity.Id)
                    return true;
            }
        }
        if (meta["DefaultData"]?["Manipulations"] is not JsonArray defaultManipulations)
            return false;
        foreach (var item in defaultManipulations.OfType<JsonObject>())
        {
            if (!TryGetAtrManipulation(item, out var manipulation, out var attribute) ||
                !string.Equals(JsonString(manipulation["Slot"]), identity.AtrSlot, StringComparison.Ordinal) ||
                JsonIntFlexible(manipulation["Id"]) != identity.Id)
                continue;
            if (managedDefaultTags?.Contains(attribute) == true &&
                AtrManipulationMatchesIdentity(manipulation, identity) &&
                IsFalse(manipulation["Entry"]))
                continue;
            return true;
        }
        return false;
    }

    private static IEnumerable<JsonObject> DescendantObjects(JsonNode? node)
    {
        if (node is JsonObject objectNode)
        {
            yield return objectNode;
            foreach (var property in objectNode)
                foreach (var child in DescendantObjects(property.Value))
                    yield return child;
        }
        else if (node is JsonArray arrayNode)
        {
            foreach (var item in arrayNode)
                foreach (var child in DescendantObjects(item))
                    yield return child;
        }
    }

    internal static ResultCode AttributeGroupErrorCode(string error)
        => error.StartsWith("attribute_group_conflict:", StringComparison.Ordinal)
            ? ResultCode.AttributeGroupConflict
            : error.StartsWith("attribute_group_write_failed:", StringComparison.Ordinal)
                ? ResultCode.AttributeGroupWriteFailed
                : ResultCode.InvalidAttributeGroups;

    internal static string AttributeGroupErrorMessage(string error)
    {
        var separator = error.IndexOf(": ", StringComparison.Ordinal);
        return separator >= 0 ? error[(separator + 2)..] : error;
    }

}
