using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services;

/// <summary>What keeps an IMC group made by hand from showing the material and effects an item of the modpack sets up.</summary>
internal enum ImcLookProblem
{
    None,

    /// <summary>The item is in an option, while the group always applies.</summary>
    InOption,

    /// <summary>The variants the group changes differ, and it has one entry for all of them.</summary>
    VariantsDiffer,

    /// <summary>The group was given a material or effects of its own.</summary>
    OwnLook,
}

/// <summary>
/// IMC groups made by hand for an item the modpack sets up. Penumbra takes a group's entry over the item's own rows, and one that
/// changes parts only starts from the game's entry, not from those rows. So the group is written with what the item's rows say,
/// as the group of an item's own part tags is (<see cref="PartToggleGroups"/>).
/// </summary>
internal static class ImcGroupLook
{
    private static readonly string[] LookFields = ["MaterialId", "DecalId", "VfxId", "MaterialAnimationId", "SoundId"];

    /// <summary>
    /// The group's item as the build writes it. <paramref name="Item"/> names the item whose look it takes, or can't take
    /// (<paramref name="Problem"/>); null when no item of the modpack writes one.
    /// </summary>
    public readonly record struct Result(PackImc Imc, ImcLookProblem Problem, string? Item);

    public static Result For(PackImc imc, IEnumerable<ItemBuildRequest> items, Func<ItemBuildRequest, bool> inOption)
    {
        if (Parse(imc) is not { } json || json["Manipulation"]?["Entry"] is not JObject)
            return new(imc, ImcLookProblem.None, null);

        var about = About(json);
        var writers = new List<ItemBuildRequest>();
        var entries = new List<JObject>();
        foreach (var item in items.Where(i => i.WritesImc))
        {
            var rows = ModMetaWriter.ManipulationJsons([], item.ImcOverrides!, [], []).Select(JObject.Parse)
                .Where(row => About(row) == about && (imc.AllVariants || Variant(row) == Variant(json))).ToList();
            if (rows.Count == 0)
                continue;
            writers.Add(item);
            entries.AddRange(rows.Select(row => (JObject)row["Manipulation"]!["Entry"]!));
        }
        if (writers.Count == 0)
            return new(imc, ImcLookProblem.None, null);

        var name = writers[0].Subject.DisplayName;
        if (writers.FirstOrDefault(inOption) is { } optional)
            return new(imc, ImcLookProblem.InOption, optional.Subject.DisplayName);
        if (entries.Skip(1).Any(e => !SameLook(e, entries[0])))
            return new(imc, ImcLookProblem.VariantsDiffer, name);
        if (!imc.OnlyAttributes)
            return new(imc, SameLook((JObject)json["Manipulation"]!["Entry"]!, entries[0]) ? ImcLookProblem.None : ImcLookProblem.OwnLook, name);

        foreach (var field in LookFields)
            json["Manipulation"]!["Entry"]![field] = entries[0][field];
        return new(new PackImc { Item = json.ToString(Formatting.None), AllVariants = imc.AllVariants, OnlyAttributes = false }, ImcLookProblem.None, name);
    }

    /// <summary>
    /// The item of a mod's IMC group with the look the mod's default files give it, or null when there is none to take: no rows for
    /// all of the item's variants the group changes, rows that differ, or a group that shows their look already.
    /// </summary>
    /// <param name="game">The game's entries of an IMC manipulation's item, variant 1 first (<see cref="GameRows"/>).</param>
    public static JObject? InMod(PenumbraModMeta meta, string groupId, Func<JObject, IReadOnlyList<ImcEntry>> game)
    {
        if (meta.ImcOf(groupId) is not { } imc)
            return null;
        var (about, variant, all) = (About(imc), Variant(imc), meta.ImcFlag(groupId, "AllVariants"));
        var rows = meta.Manipulations(OptionRef.Default)
            .Where(m => (string?)m["Type"] == "Imc" && m["Manipulation"]?["Entry"] is JObject && About(m) == about && (all ? Variant(m) > 0 : Variant(m) == variant))
            .Select(m => (JObject)m["Manipulation"]!["Entry"]!).ToList();
        var own = (JObject)imc["Manipulation"]!["Entry"]!;
        if (rows.Count == 0 || rows.Skip(1).Any(r => !SameLook(r, rows[0])))
            return null;
        // With parts only every variant shows the game's entry, whatever the mod's rows say.
        var shown = game(imc);
        if (rows.Count < (all ? shown.Count : 1) || shown.Count == 0)
            return null;
        if (meta.ImcFlag(groupId, "OnlyAttributes")
                ? !(all ? shown : shown.Skip(variant - 1).Take(1)).Any(entry => !SameLook(Json(entry), rows[0]))
                : SameLook(own, rows[0]))
            return null;
        foreach (var field in LookFields)
            own[field] = Check.JsonNumbers.GetInt(rows[0][field], 0);
        return imc;
    }

    /// <summary>Points out the groups of an open mod that change parts only and so hide what the mod's rows say, with the fix.</summary>
    public static void AddIssues(ModSession session, Func<JObject, IReadOnlyList<ImcEntry>> game, List<PortIssue> issues)
    {
        if (session.Project?.Meta is not { } meta)
            return;
        foreach (var group in meta.Groups.Where(g => g.Type == ModGroupType.Imc && meta.ImcFlag(g.Id, "OnlyAttributes")))
            if (InMod(meta, group.Id, game) is { } look)
                issues.Add(new(Severity.Warning, Target.ForRoot(Models.Resources.ResourceGraph.GroupRootId(group.Id)),
                    $"Group {group.Name}: hides the material and effects the mod gives its item.", new PortFix("Use the item's look.", () => session.UseItemLook(group.Id, look))));
    }

    /// <summary>The game's IMC entries of a gear item, variant 1 first; none when the manipulation is about something else or the file can't be read.</summary>
    public static IReadOnlyList<ImcEntry> GameRows(GameDataService gameData, JObject imc)
    {
        if (MetaEntryForm.ItemSlot(imc) is not { } slot
            || gameData.VanillaFiles.TryReadBytes(MaterialNaming.ImcGamePath(slot, (ushort)MetaEntryForm.ItemSet(imc))) is not { } bytes || ImcReader.Parse(bytes) is not { } table)
            return [];
        return [.. Enumerable.Range(1, table.VariantCount).Select(v => table.Entry(SlotInfo.ImcPartIndex(slot), v)).OfType<ImcEntry>()];
    }

    private static JObject Json(ImcEntry entry) => new()
    {
        ["MaterialId"] = entry.MaterialId, ["DecalId"] = entry.DecalId, ["VfxId"] = entry.VfxId, ["MaterialAnimationId"] = entry.MaterialAnimationId, ["SoundId"] = entry.SoundId,
    };

    /// <summary>What an IMC manipulation is about, whichever its variant.</summary>
    public static string About(JObject imc)
    {
        var any = (JObject)imc.DeepClone();
        (any["Manipulation"] as JObject)?.Remove("Variant");
        return PenumbraModMeta.IdentityOf(any);
    }

    public static int Variant(JObject imc) => Check.JsonNumbers.GetInt(imc["Manipulation"]?["Variant"], 0);

    private static bool SameLook(JObject a, JObject b)
        => LookFields.All(field => Check.JsonNumbers.GetInt(a[field], 0) == Check.JsonNumbers.GetInt(b[field], 0));

    private static JObject? Parse(PackImc imc)
    {
        try { return JObject.Parse(imc.Item); }
        catch (JsonException) { return null; }
    }
}
