using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Project;

/// <summary>
/// The options of combining and IMC groups, which carry no files themselves: a combining group's files sit in one
/// container per combination of its options, an IMC group's options switch parts of one item. They are addressed by
/// their place in the group.
/// </summary>
internal sealed partial class PenumbraModMeta
{
    /// <summary>How many options a group of this type can have, also where they carry no files (see <see cref="MaxOptions"/>).</summary>
    public static int MaxChoices(ModGroupType type) => type switch
    {
        ModGroupType.Combining => 8,   // one container per combination: 256 of them
        ModGroupType.Imc       => 32,
        _                      => MaxOptions(type),
    };

    /// <summary>Why no option can be added to a group, or null when one can; files are another matter (<see cref="WhyNoNewOption"/>).</summary>
    public static string? WhyNoNewChoice(ModGroupView group)
        => group.Options.Count < MaxChoices(group.Type) ? null
         : MaxChoices(group.Type) == 0 ? "This group type is not recognised."
         : $"This group can have at most {MaxChoices(group.Type)} options.";

    /// <summary>
    /// Adds an option to a combining or IMC group. Each combination with it starts with what the same one without it
    /// has, so picking it changes nothing until its files do. False when the group is of another kind or full.
    /// </summary>
    public bool AddChoice(string groupId, string name)
    {
        if (Choices(groupId) is not { } at || WhyNoNewChoice(at.View) != null)
            return false;
        var (group, view, options) = at;
        var option = new JObject();
        if (options.Count > 0 ? options.OfType<JObject>().Any(o => o["Id"] != null) : group["Id"] != null)
            option["Id"] = Guid.NewGuid().ToString();
        option["Name"] = name;
        if (view.Type == ModGroupType.Imc)
            option["AttributeMask"] = 0;
        else
        {
            var containers = Containers(group, options.Count);
            foreach (var without in containers.ToList())
            {
                var with = (JObject)without.DeepClone();
                with.Remove("Id");
                with.Remove("Name");
                containers.Add(with);
            }
        }
        options.Add(option);
        Touch();
        return true;
    }

    /// <summary>
    /// Takes an option out of a combining or IMC group, with every combination it was in; <paramref name="gone"/> are those,
    /// <paramref name="moved"/> as for <see cref="RemoveOption"/>.
    /// </summary>
    public bool RemoveChoice(string groupId, int index, out List<OptionRef> gone, out Dictionary<OptionRef, OptionRef> moved)
    {
        gone  = [];
        moved = new Dictionary<OptionRef, OptionRef>();
        if (Choices(groupId) is not { } at || index < 0 || index >= at.Options.Count)
            return false;
        var (group, view, options) = at;
        var containers = view.Type == ModGroupType.Combining ? Containers(group, options.Count) : null;
        for (int c = 0; containers != null && c < containers.Count; c++)
            if ((c >> index & 1) != 0)
                gone.Add(new OptionRef(view.Id, $"c#{c}"));
        moved = Moves(() =>
        {
            for (int c = (containers?.Count ?? 0) - 1; c >= 0; c--)
                if ((c >> index & 1) != 0)
                    containers!.RemoveAt(c);
            options.RemoveAt(index);
            DropDefault(group, view.Type, index);
        });
        Touch();
        return true;
    }

    /// <summary>Moves an option of a combining or IMC group one place, its combinations and default pick along; <paramref name="moved"/> as for <see cref="MoveOption"/>.</summary>
    public bool MoveChoice(string groupId, int index, int delta, out Dictionary<OptionRef, OptionRef> moved)
    {
        moved = new Dictionary<OptionRef, OptionRef>();
        int to = index + delta;
        if (delta is not (1 or -1) || Choices(groupId) is not { } at || index < 0 || to < 0 || Math.Max(index, to) >= at.Options.Count)
            return false;
        var (group, view, options) = at;
        moved = Moves(() =>
        {
            var option = options[index];
            options.RemoveAt(index);
            options.Insert(to, option);
            if (view.Type == ModGroupType.Combining)
            {
                var containers = Containers(group, options.Count);
                var before = containers.ToList();
                containers.Clear();
                for (int c = 0; c < before.Count; c++)
                    containers.Add(before[(int)Swapped(c, index, to)]);
            }
            if (group["DefaultSettings"] is JValue { Type: JTokenType.Integer } value)
                group["DefaultSettings"] = Swapped((long)value, index, to);
        });
        Touch();
        return true;
    }

    public bool RenameChoice(string groupId, int index, string name)
        => SetChoice(groupId, index, option =>
        {
            if ((string?)option["Name"] == name)
                return false;
            SetOrInsert(option, "Name", name, "Description", "AttributeMask", "IsDisableSubMod");
            return true;
        });

    /// <summary>The description Penumbra shows for an option of a combining or IMC group ("" for none).</summary>
    public string ChoiceDescription(string groupId, int index)
        => ((FindGroupObject(groupId)?["Options"] as JArray)?.ElementAtOrDefault(index) as JObject)?.Value<string>("Description") ?? string.Empty;

    public bool SetChoiceDescription(string groupId, int index, string description)
        => ChoiceDescription(groupId, index) != description && SetChoice(groupId, index, option =>
        {
            SetOrInsert(option, "Description", description, "AttributeMask", "IsDisableSubMod");
            return true;
        });

    // ── IMC groups ───────────────────────────────────────────────────────────

    /// <summary>
    /// Adds a group whose options switch parts of the item <paramref name="imc"/> (an IMC manipulation as meta.json has one)
    /// is about, for every variant of it, keeping each variant's other values; returns its id.
    /// </summary>
    public string AddImcGroup(string name, JObject imc)
    {
        var id = AddGroupObject(name, "Imc", new JProperty("AllVariants", true), new JProperty("OnlyAttributes", true));
        SetImcOf(id, imc);
        return id;
    }

    /// <summary>The item an IMC group is about and its values, as an IMC manipulation; null for another kind of group.</summary>
    public JObject? ImcOf(string groupId)
    {
        if (Choices(groupId) is not { View.Type: ModGroupType.Imc } at || at.Group["Identifier"] is not JObject identifier || at.Group["DefaultEntry"] is not JObject entry)
            return null;
        var body = new JObject { ["Entry"] = entry.DeepClone() };
        body.Merge(identifier);
        return new JObject { ["Type"] = "Imc", ["Manipulation"] = body };
    }

    public bool SetImcOf(string groupId, JObject imc)
    {
        if (Choices(groupId) is not { View.Type: ModGroupType.Imc } at || SplitImc(imc) is not { } split)
            return false;
        if (JToken.DeepEquals(at.Group["Identifier"], split.Identifier) && JToken.DeepEquals(at.Group["DefaultEntry"], split.Entry))
            return false;
        SetOrInsert(at.Group, "Identifier", split.Identifier, "DefaultEntry", "Options");
        SetOrInsert(at.Group, "DefaultEntry", split.Entry, "Options");
        Touch();
        return true;
    }

    /// <summary>An IMC manipulation as an IMC group has it: its item and its values apart. Null for one without values.</summary>
    internal static (JObject Identifier, JObject Entry)? SplitImc(JObject imc)
    {
        if (imc["Manipulation"] is not JObject body || body["Entry"] is not JObject entry)
            return null;
        var identifier = (JObject)body.DeepClone();
        identifier.Remove("Entry");
        var values = (JObject)entry.DeepClone();
        if (Check.JsonNumbers.GetInt(values["MaterialId"], 0) == 0)
            values["MaterialId"] = 1;   // Penumbra drops an IMC group without a material set
        return (identifier, values);
    }

    /// <summary>A yes or no of an IMC group: "AllVariants" or "OnlyAttributes".</summary>
    public bool ImcFlag(string groupId, string key) => (bool?)(FindGroupObject(groupId)?[key] as JValue) ?? false;

    public bool SetImcFlag(string groupId, string key, bool on)
    {
        if (Choices(groupId) is not { View.Type: ModGroupType.Imc } at || ImcFlag(groupId, key) == on)
            return false;
        SetOrInsert(at.Group, key, on, "Identifier", "DefaultEntry", "Options");
        Touch();
        return true;
    }

    /// <summary>The parts an option of an IMC group switches (bit 0 is A); null for the one that turns the whole item off.</summary>
    public int? PartsOf(string groupId, int index)
        => Choices(groupId) is { } at && index >= 0 && index < at.Options.Count && at.Options[index] is JObject option && (bool?)(option["IsDisableSubMod"] as JValue) != true
            ? Check.JsonNumbers.GetInt(option["AttributeMask"], 0)
            : null;

    /// <summary>Sets the parts an option switches; false when another option has one of them, as Penumbra drops the later of two such options.</summary>
    public bool SetPartsOf(string groupId, int index, int parts)
        => PartsOf(groupId, index) is { } now && now != parts && (parts & OtherParts(groupId, index)) == 0 && SetChoice(groupId, index, option =>
        {
            SetOrInsert(option, "AttributeMask", parts);
            return true;
        });

    /// <summary>The parts the group's other options switch.</summary>
    public int OtherParts(string groupId, int index)
        => Enumerable.Range(0, FindGroupView(groupId)?.Options.Count ?? 0).Where(i => i != index).Aggregate(0, (all, i) => all | (PartsOf(groupId, i) ?? 0));

    // ── Shared ───────────────────────────────────────────────────────────────

    private (JObject Group, ModGroupView View, JArray Options)? Choices(string groupId)
    {
        if (FindGroupObject(groupId) is not { } group || FindGroupView(groupId) is not { Type: ModGroupType.Combining or ModGroupType.Imc } view)
            return null;
        if (group["Options"] is not JArray options)
        {
            options = new JArray();
            SetOrInsert(group, "Options", options);
        }
        return (group, view, options);
    }

    private bool SetChoice(string groupId, int index, Func<JObject, bool> edit)
    {
        if (Choices(groupId) is not { } at || index < 0 || index >= at.Options.Count || at.Options[index] is not JObject option || !edit(option))
            return false;
        Touch();
        return true;
    }

    /// <summary>A combining group's containers, one per combination of <paramref name="options"/> options, as Penumbra fills them up on reading.</summary>
    private static JArray Containers(JObject group, int options)
    {
        if (group["Containers"] is not JArray containers)
        {
            containers = new JArray();
            SetOrInsert(group, "Containers", containers);
        }
        while (containers.Count < 1 << options)
            containers.Add(new JObject());
        while (containers.Count > 1 << options)
            containers.RemoveAt(containers.Count - 1);
        return containers;
    }

    private static long Swapped(long bits, int a, int b)
        => (bits >> a & 1) == (bits >> b & 1) ? bits : bits ^ (1L << a | 1L << b);

    private string AddGroupObject(string name, string type, params JProperty[] more)
    {
        if (Root[GroupsKey] is not JArray groups)
        {
            groups = new JArray();
            SetOrInsert(Root, GroupsKey, groups);
        }
        var id = Guid.NewGuid().ToString();
        var group = new JObject { ["Type"] = type, ["Id"] = id, ["Name"] = name };
        foreach (var property in more)
            group.Add(property);
        group["Options"] = new JArray();
        groups.Add(group);
        Touch();
        return id;
    }
}
