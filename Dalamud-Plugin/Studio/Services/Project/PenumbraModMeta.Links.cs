using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// What groups and options say about each other by id: a group's ParentSetting (the group or option it is shown under) and the
/// Condition of a group or option (the options that have to be on). Penumbra refuses a mod with one that points at nothing, at the
/// object's own group or, in a single-select group, at another option of it, and takes the mod off its list.
/// </summary>
internal sealed partial class PenumbraModMeta
{
    /// <summary>
    /// Takes out the parents and conditions Penumbra would refuse the mod for, after an edit that took groups or options away,
    /// brought some in or put them in another group. A condition keeps its other parts; one with none left goes.
    /// </summary>
    private void MendLinks()
    {
        if (Root[GroupsKey] is not JArray all)
            return;
        var groups = all.OfType<JObject>().ToList();
        // Every group and option by id, with the group it belongs to (a group: itself).
        var owners = new Dictionary<Guid, (JObject Object, JObject Group)>();
        foreach (var group in groups)
            foreach (var obj in OptionObjects(group).Prepend(group))
                if (LinkId(obj["Id"]) is { } id)
                    owners.TryAdd(id, (obj, group));

        foreach (var group in groups)
        {
            if (group["ParentSetting"] is { } parent && (LinkId(parent) is not { } parentId || !owners.ContainsKey(parentId)))
                group.Remove("ParentSetting");
            foreach (var obj in OptionObjects(group).Prepend(group))
            {
                if (obj["Condition"] is not JObject condition)
                    continue;
                bool Refused(Guid id) => !owners.TryGetValue(id, out var named) || ReferenceEquals(named.Object, named.Group)
                    || ReferenceEquals(named.Object, obj) || ReferenceEquals(named.Group, group) && (ReferenceEquals(obj, group) || IsSingle(group));
                if (!KeepsCondition(condition, Refused))
                    obj.Remove("Condition");
            }
        }

        // A group moved under its own option, directly or through the groups between.
        foreach (var group in groups)
        {
            var seen = new HashSet<JObject>(ReferenceEqualityComparer.Instance);
            var at = group;
            while (at != null && seen.Add(at))
                at = LinkId(at["ParentSetting"]) is { } id && owners.TryGetValue(id, out var above) ? above.Group : null;
            if (ReferenceEquals(at, group))
                group.Remove("ParentSetting");
        }
    }

    /// <summary>
    /// Gives a copied group's options (<paramref name="renewed"/>: old id to new) their new ids in the parents and conditions of
    /// <paramref name="group"/> too, so the copy's options depend on each other and not on the originals.
    /// </summary>
    internal static void RenewLinks(JObject group, IReadOnlyDictionary<string, string> renewed)
    {
        var ids = renewed.Where(pair => Guid.TryParse(pair.Key, out _)).ToDictionary(pair => Guid.Parse(pair.Key), pair => pair.Value);
        foreach (var obj in OptionObjects(group).Prepend(group))
            if (obj["Condition"] is JObject condition)
                foreach (var setting in condition.DescendantsAndSelf().OfType<JProperty>().Where(p => p.Name == "Setting").ToList())
                    if (LinkId(setting.Value) is { } id && ids.TryGetValue(id, out var now))
                        setting.Value = now;
    }

    /// <summary>Why a multi-select group can't become single-select, or null when it can: options of it depend on each other, which Penumbra refuses there.</summary>
    public string? WhyNotSingle(ModGroupView group)
    {
        if (FindGroupObject(group.Id) is not { } found || IsSingle(found))
            return null;
        var options = OptionObjects(found).ToList();
        var ids = options.Select(o => LinkId(o["Id"])).OfType<Guid>().ToHashSet();
        return options.Any(o => o["Condition"] is JObject condition
                                && condition.DescendantsAndSelf().OfType<JProperty>().Any(p => p.Name == "Setting" && LinkId(p.Value) is { } id && ids.Contains(id)))
            ? "Its options depend on each other."
            : null;
    }

    /// <summary>Whether anything is left of a condition once the settings Penumbra refuses are out of it.</summary>
    private static bool KeepsCondition(JObject condition, Func<Guid, bool> refused)
    {
        switch ((string?)condition["Type"])
        {
            case "Setting":
                return LinkId(condition["Setting"]) is { } id && !refused(id);
            case "Not":
                return condition["Condition"] is JObject inner && KeepsCondition(inner, refused);
            case "And" or "Or" when condition["Conditions"] is JArray { Count: > 0 } parts:
                foreach (var part in parts.OfType<JObject>().Where(part => !KeepsCondition(part, refused)).ToList())
                    part.Remove();
                return parts.Count > 0;
            default:
                return true;
        }
    }

    private static IEnumerable<JObject> OptionObjects(JObject group) => (group["Options"] as JArray ?? []).OfType<JObject>();

    // Without a type a group is single-select, as Penumbra reads it.
    private static bool IsSingle(JObject group) => string.Equals((string?)group["Type"] ?? "Single", "Single", StringComparison.OrdinalIgnoreCase);

    private static Guid? LinkId(JToken? id) => id is JValue { Type: JTokenType.String or JTokenType.Guid } && Guid.TryParse((string?)id, out var value) ? value : null;
}
