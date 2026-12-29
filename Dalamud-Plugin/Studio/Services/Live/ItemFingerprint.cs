using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// What an item is set up to make, as one string: equal for two reads of the same mod, different
/// once anything that is saved changes. Material ids are left out and a mesh part linked to another
/// item's material names it by that item and position, since the reader makes new ids on every read.
/// </summary>
internal static class ItemFingerprint
{
    private static readonly JsonSerializer Serializer = new();

    /// <summary>
    /// How a mesh part linked to the material at <paramref name="index"/> of <paramref name="item"/> names it: by the item and
    /// position, and for a material made dyeable also by what it is made from, so the copy's item is saved again when the
    /// original's Make dyeable changes (the copy takes its colour table and drops its diffuse).
    /// </summary>
    public static string MaterialRef(PortItem item, int index)
        => DyeableSetup.SourceFor(item, index, race => race) is { } dyeable ? $"{item.Key}:{index}:dyeable:{dyeable.Key()}" : $"{item.Key}:{index}";

    /// <summary>
    /// What a material of <paramref name="items"/> pasted with Keep texture paths from a dyeable one is made dyeable from, by
    /// <see cref="DyeableBuildSource.Key"/> (see <see cref="DyeableSetup.TakePasted"/>), or null for any other material.
    /// </summary>
    public static Func<MaterialSetup, string?> PastedDyeables(IReadOnlyList<PortItem> items)
    {
        var paths = DyeableSetup.DiffusePaths(items);
        return mat => paths.Count > 0 && DyeableSetup.PastedFrom(mat, paths) is { } from
                      && DyeableSetup.SourceFor(from.Item, from.Material, race => race) is { } source ? source.Key() : null;
    }

    /// <summary>
    /// With <paramref name="pastedDyeable"/>, a material pasted from a dyeable one also carries what that is made from, so its
    /// item is saved again when the original's Make dyeable changes.
    /// </summary>
    public static string Of(PortItem item, IReadOnlyList<ModelMaterialSlot> slots, Func<Guid, string?> materialRef,
        Func<MaterialSetup, string?>? pastedDyeable = null)
    {
        var json = new JObject
        {
            ["Models"]    = JArray.FromObject(item.Models, Serializer),
            ["Materials"] = JArray.FromObject(item.Materials, Serializer),
            ["Slots"]     = JArray.FromObject(slots, Serializer),
            ["Meta"]      = JObject.FromObject(item.Meta, Serializer),
            ["Animation"] = item.Animation == null ? JValue.CreateNull() : JObject.FromObject(item.Animation, Serializer),
        };

        var materials = json["Materials"]!.Children<JObject>().ToList();
        for (int m = 0; m < materials.Count; m++)
        {
            materials[m].Remove(nameof(MaterialSetup.Id));
            if (pastedDyeable?.Invoke(item.Materials[m]) is { } dyeable)
                materials[m]["PastedDyeable"] = dyeable;
        }
        foreach (var link in json.SelectTokens("Models[*].SharedLinks[*]").OfType<JObject>())
            if (link[nameof(SharedMaterialLink.Material)]?.ToString() is { } text && Guid.TryParse(text, out var id))
                link[nameof(SharedMaterialLink.Material)] = materialRef(id) ?? text;

        // Sets and maps in a fixed order: an edit adds to them in its own order.
        foreach (var changes in json.SelectTokens("Materials[*].Textures[*].Changes").OfType<JArray>().ToList())
            changes.Replace(new JArray(changes.Children<JObject>().OrderBy(c => c[nameof(TextureChange.Place)]?.ToString(), StringComparer.Ordinal)));
        // An option added to a timeline changes nothing until it has a file.
        foreach (var changes in json.SelectTokens("Animation.Timelines[*].Changes").OfType<JArray>().ToList())
            changes.Replace(new JArray(changes.Children<JObject>()
                .Where(c => c[nameof(AnimationChange.PapSource)]?.ToString() is { Length: > 0 } || c[nameof(AnimationChange.TmbSource)]?.ToString() is { Length: > 0 })
                .OrderBy(c => c[nameof(AnimationChange.Place)]?.ToString(), StringComparer.Ordinal)));
        var meta = (JObject)json["Meta"]!;
        if (meta[nameof(ItemMeta.VanillaModelsOff)] is JArray off)
            meta[nameof(ItemMeta.VanillaModelsOff)] = new JArray(off.Select(t => t.ToString()).Order(StringComparer.Ordinal));
        if (meta[nameof(ItemMeta.EstByRace)] is JObject est)
            meta[nameof(ItemMeta.EstByRace)] = new JObject(est.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));
        if (meta[nameof(ItemMeta.CoveredEqp)] is JObject covered)
            meta[nameof(ItemMeta.CoveredEqp)] = new JObject(covered.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));
        if (meta[nameof(ItemMeta.InPlaces)] is JArray places)
        {
            foreach (var rows in places.Children<JObject>())
                if (rows[nameof(PlaceMeta.CoveredEqp)] is JObject placeCovered)
                    rows[nameof(PlaceMeta.CoveredEqp)] = new JObject(placeCovered.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));
            foreach (var rows in places.Children<JObject>())
                if (rows[nameof(PlaceMeta.EstByRace)] is JObject placeEst)
                    rows[nameof(PlaceMeta.EstByRace)] = new JObject(placeEst.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));
            places.Replace(new JArray(places.Children<JObject>().OrderBy(p => p[nameof(PlaceMeta.Place)]?.ToString(), StringComparer.Ordinal)));
        }
        if (meta[nameof(ItemMeta.Effect)] is JObject effect && effect[nameof(ItemEffectSetup.Files)] is JObject effectFiles)
            effect[nameof(ItemEffectSetup.Files)] = new JObject(effectFiles.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));

        return json.ToString(Formatting.None);
    }
}
