using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>One option as <see cref="PlacePrecedence"/> reads it: its place (see <see cref="PackPlace"/>), name, priority, and in the build window whether it starts on.</summary>
internal sealed record PrecedenceOption(string Place, string Name, int Priority, bool StartsOn = false);

/// <summary>One group as <see cref="PlacePrecedence"/> reads it: its name, priority, whether any number of its options can be on, and its options in order.</summary>
internal sealed record PrecedenceGroup(string Name, int Priority, bool Multi, IReadOnlyList<PrecedenceOption> Options);

/// <summary>
/// Which places of a mod can be on together and which one's part applies when two are, in Penumbra's order inside one
/// mod: any option beats the default files; of two groups the higher priority, then the later group; inside a pick-any
/// group the higher option priority, then the earlier option. Exactly one option of a pick-one group is on, so its
/// options are never on together. Built from the build window's groups or a mod's meta.json.
/// Places are <see cref="PackPlace"/> strings; the default files are "". Dalamud-free.
/// </summary>
internal sealed class PlacePrecedence
{
    private readonly List<PrecedenceGroup> _groups;
    private readonly Dictionary<string, (int Group, int Option)> _at = new(StringComparer.OrdinalIgnoreCase);

    public PlacePrecedence(IEnumerable<PrecedenceGroup> groups)
    {
        _groups = groups.ToList();
        for (int g = 0; g < _groups.Count; g++)
            for (int o = 0; o < _groups[g].Options.Count; o++)
                _at.TryAdd(_groups[g].Options[o].Place, (g, o));
    }

    /// <summary>The build window's groups, with their priorities and default picks.</summary>
    public static PlacePrecedence ForDraft(IEnumerable<PackGroup> groups)
        => new(groups.Select(group => new PrecedenceGroup(group.Name, group.Priority, group.Multi,
            group.Options.Select(option => new PrecedenceOption(PackPlace.Of(group.Id, option.Id), option.Name,
                group.Multi ? option.Priority : 0, group.StartsOn(option))).ToList())));

    /// <summary>An open mod's groups with the priorities its meta.json gives them.</summary>
    /// <param name="folder">The mod's folder (only used to tell which files meta.json names).</param>
    public static PlacePrecedence ForMod(PenumbraModMeta meta, string folder)
    {
        var ids = new PackIds(meta.Groups);
        var names = meta.Groups.SelectMany(group => group.Options.Select(option => (option.Ref, Group: group.Name, Option: option.Name)))
            .GroupBy(entry => entry.Ref).ToDictionary(same => same.Key, same => same.First());
        return ForContainers(CheckModel.Build(meta, folder).Containers, ids.Place,
            option => names.TryGetValue(option, out var named) ? (named.Group, named.Option) : (string.Empty, string.Empty));
    }

    /// <summary>
    /// The options of a mod's pick-one and pick-any groups as the check reads them (<see cref="CheckContainer"/>), in the
    /// mod's order, each placed with <paramref name="placeOf"/> and named with <paramref name="nameOf"/>.
    /// </summary>
    internal static PlacePrecedence ForContainers(IEnumerable<CheckContainer> containers, Func<OptionRef, string> placeOf,
        Func<OptionRef, (string Group, string Option)> nameOf)
        => new(containers.Where(c => c.Kind is ContainerKind.SingleOption or ContainerKind.MultiOption)
            .GroupBy(c => c.GroupIndex).OrderBy(group => group.Key)
            .Select(group =>
            {
                var options = group.OrderBy(c => c.OptionIndex).ToList();
                return new PrecedenceGroup(nameOf(options[0].Option).Group, options[0].GroupPriority, options[0].Kind == ContainerKind.MultiOption,
                    options.Select(c => new PrecedenceOption(placeOf(c.Option), nameOf(c.Option).Option, c.OptionPriority)).ToList());
            }));

    public IReadOnlyList<PrecedenceGroup> Groups => _groups;

    /// <summary>The group a place is an option of; null for the default files and a place the mod has no option for.</summary>
    public PrecedenceGroup? GroupOf(string? place) => place != null && _at.TryGetValue(place, out var at) ? _groups[at.Group] : null;

    /// <summary>Whether two places can be on at once: one place, the default files with anything, options of different groups, or of one pick-any group.</summary>
    public bool Together(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || a.Length == 0 || b.Length == 0)
            return true;
        if (!_at.TryGetValue(a, out var first) || !_at.TryGetValue(b, out var second))
            return true;
        return first.Group != second.Group || _groups[first.Group].Multi;
    }

    /// <summary>Whether <paramref name="a"/>'s part applies over <paramref name="b"/>'s when both are on.</summary>
    public bool Outranks(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
            return a.Length > 0 && b.Length == 0;
        if (!_at.TryGetValue(a, out var first) || !_at.TryGetValue(b, out var second) || first == second)
            return false;
        if (first.Group != second.Group)
        {
            int pa = _groups[first.Group].Priority, pb = _groups[second.Group].Priority;
            return pa != pb ? pa > pb : first.Group > second.Group;
        }
        var options = _groups[first.Group].Options;
        int oa = options[first.Option].Priority, ob = options[second.Option].Priority;
        return oa != ob ? oa > ob : first.Option < second.Option;
    }

    /// <summary>The places of <paramref name="places"/> in the order they apply, the one that wins first.</summary>
    public List<string> Ranked(IEnumerable<string> places)
    {
        var list = places.ToList();
        list.Sort((a, b) => Outranks(a, b) ? -1 : Outranks(b, a) ? 1 : 0);
        return list;
    }

    /// <summary>The build window's picks: the default files and the options that start on.</summary>
    public HashSet<string> DraftPicks()
        => new(_groups.SelectMany(group => group.Options).Where(option => option.StartsOn).Select(option => option.Place).Prepend(PackPlace.Default),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// An open mod's picks as places: the default files, and each option of its Single and Multi groups the collection has picked
    /// (<paramref name="isOn"/>, <c>ActiveSettings.Picked</c>, also while the mod is turned off). Where that isn't known (no collection, Penumbra away), the mod's own
    /// defaults from meta.json: a Single group's DefaultSettings index (its first option without one, its last past the end), a
    /// Multi group's DefaultSettings bits.
    /// </summary>
    public static HashSet<string> ModPicks(PenumbraModMeta meta, Func<OptionRef, bool?>? isOn)
    {
        var ids = new PackIds(meta.Groups);
        var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PackPlace.Default };
        foreach (var group in meta.Groups.Where(g => g.Type is ModGroupType.Single or ModGroupType.Multi && g.Options.Count > 0))
        {
            var token = meta.CopyGroup(group.Id)?["DefaultSettings"];
            bool known = JsonNumbers.TryGetInt(token, out var settings);
            // A pick-any group's bits: its 32nd option's is past an int.
            long bits = token is JValue { Value: long whole } ? whole : settings;
            for (int i = 0; i < group.Options.Count; i++)
            {
                bool byDefault = group.Type == ModGroupType.Single
                    ? i == (known ? Math.Clamp(settings, 0, group.Options.Count - 1) : 0)
                    : i < 64 && (bits >> i & 1) != 0;
                if (isOn?.Invoke(group.Options[i].Ref) ?? byDefault)
                    on.Add(ids.Place(group.Options[i].Ref));
            }
        }
        return on;
    }

    /// <summary>The places on while <paramref name="viewed"/> is looked at: <paramref name="picks"/> with it on and its pick-one siblings off.</summary>
    public HashSet<string> SeenFrom(string viewed, IEnumerable<string> picks)
    {
        var on = new HashSet<string>(picks, StringComparer.OrdinalIgnoreCase) { PackPlace.Default, viewed };
        on.RemoveWhere(place => !Together(place, viewed));
        return on;
    }
}
