using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Windows.Build;

internal enum ContentsRowKind { Heading, Section, Note, Place, Group, Item, Root, Part }

/// <summary>
/// A group of options as the left pane lists it: one the draft makes (<see cref="Pack"/>), one the
/// open mod has (<see cref="Mod"/>), or the Parts group made from a gear model's part tags (<see cref="Parts"/>).
/// <see cref="WhyNoOption"/> is null while an option can be added.
/// </summary>
internal sealed record ContentsGroup(string Key, string Name, ModGroupType Type, int OptionCount, int FileSetCount, string? WhyNoOption,
    PackGroup? Pack, ModGroupView? Mod, PartsGroupView? Parts = null)
{
    public bool Multi => Type == ModGroupType.Multi;
}

/// <summary>The default files, or one option (a file set of a Combining group): where items go, as <see cref="PackPlace"/> says it.</summary>
internal sealed record ContentsPlace(string Place, string Name, ContentsGroup? Group, OptionRef? Option, PackOption? Pack)
{
    public bool IsDefault => Group == null;
}

/// <summary>One row of the left pane. A <see cref="ContentsRowKind.Part"/> row is one part of the Parts group <see cref="Group"/>.</summary>
internal sealed record ContentsRow(ContentsRowKind Kind, int Depth = 0, string? Text = null, int Count = 0, ResourceSection Section = default,
    ContentsGroup? Group = null, ContentsPlace? Place = null, PortItem? Item = null, ResourceRoot? Root = null, PartView? Part = null);

/// <summary>What is folded in the left pane: groups, kinds of files and the two headings of an open mod.</summary>
internal sealed class ContentsFolding
{
    private readonly HashSet<string> _folded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Goes up on every change, so a list built from the folding knows to build again.</summary>
    public int Version { get; private set; }

    public bool IsFolded(string key) => _folded.Contains(key);

    public void Toggle(string key)
    {
        if (!_folded.Add(key))
            _folded.Remove(key);
        Version++;
    }

    public static string GroupKey(ContentsGroup group) => $"group:{group.Key}";
    public static string SectionKey(ResourceSection section) => $"section:{(int)section}";
    public const string ItemsHeading = "heading:items";
    public const string OtherHeading = "heading:other";
}

/// <summary>Keeps the last list of rows until what it was built from changes (a mod can have thousands of options).</summary>
internal sealed class ContentsRowCache
{
    private object? _key;
    private List<ContentsRow> _rows = new();

    /// <summary>How many times a list was built.</summary>
    public int Builds { get; private set; }

    /// <param name="key">Everything the rows are built from, as a value tuple.</param>
    public List<ContentsRow> Get(object key, Func<List<ContentsRow>> build)
    {
        if (Builds > 0 && Equals(_key, key))
            return _rows;
        _rows = build();
        _key  = key;
        Builds++;
        return _rows;
    }
}

/// <summary>
/// The rows of the left pane, for the modpack being built or for an open mod: by option (the default
/// files, then each group and its options, every item under the place it goes into) or item by item
/// (for an open mod, then the entries no item takes, as Other files by kind). Filtering keeps what
/// matches: items by name or id, places by name, entries by any game path in them.
/// </summary>
internal static class ContentsRows
{
    public const string ItemsHeading   = "Items";
    public const string OtherHeading   = "Other files";
    public const string ReadingItems   = "Loading game items";
    public const string DefaultName    = "Default files";

    // ── The modpack being built ──────────────────────────────────────────────

    /// <param name="parts">The Parts groups the gear makes, listed by option after the draft's groups.</param>
    public static List<ContentsRow> Draft(IReadOnlyList<PortItem> items, IReadOnlyList<PackGroup> groups, Func<PortItem, string> placeOf,
        bool byOption, string filter, ContentsFolding folding, IReadOnlyList<PartsGroupView>? parts = null)
    {
        filter = filter.Trim();
        if (!byOption)
            return items.Where(i => ItemMatches(i, filter)).Select(i => new ContentsRow(ContentsRowKind.Item, Item: i)).ToList();

        var rows = new List<ContentsRow>();
        var byPlace = items.GroupBy(placeOf).ToDictionary(g => g.Key, g => g.Where(i => ItemMatches(i, filter)).ToList());
        List<PortItem> ItemsIn(string place) => byPlace.GetValueOrDefault(place) ?? new List<PortItem>();

        rows.Add(new ContentsRow(ContentsRowKind.Place, Place: new ContentsPlace(PackPlace.Default, DefaultName, null, OptionRef.Default, null)));
        rows.AddRange(ItemsIn(PackPlace.Default).Select(i => new ContentsRow(ContentsRowKind.Item, Depth: 1, Item: i)));

        foreach (var pack in groups)
        {
            var group = DraftGroup(pack);
            bool groupMatches = filter.Length == 0 || pack.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || pack.Imc != null && pack.Choices.Exists(c => c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
            var options = pack.Options.Where(o => groupMatches || o.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || ItemsIn(PackPlace.Of(pack.Id, o.Id)).Count > 0)
                .ToList();
            if (!groupMatches && options.Count == 0)
                continue;

            rows.Add(new ContentsRow(ContentsRowKind.Group, Group: group));
            if (folding.IsFolded(ContentsFolding.GroupKey(group)) && filter.Length == 0)
                continue;
            if (pack.Imc != null && pack.Choices.Count > 0)
                rows.Add(new ContentsRow(ContentsRowKind.Note, Depth: 1, Text: $"{pack.Choices.Count} attribute option(s), no files", Group: group));
            else if (pack.Options.Count == 0)
                rows.Add(new ContentsRow(ContentsRowKind.Note, Depth: 1, Text: "No options yet — add one with +", Group: group));
            foreach (var option in options)
            {
                var place = PackPlace.Of(pack.Id, option.Id);
                rows.Add(new ContentsRow(ContentsRowKind.Place, Depth: 1, Group: group, Place: new ContentsPlace(place, option.Name, group, null, option)));
                rows.AddRange(ItemsIn(place).Select(i => new ContentsRow(ContentsRowKind.Item, Depth: 2, Item: i)));
            }
        }

        foreach (var view in parts ?? [])
            AddParts(rows, PartsGroup(view), view, filter, folding);
        return rows;
    }

    /// <summary>A Parts group lists its parts as a group its options, while it goes into the mod; <paramref name="group"/> is its row.</summary>
    private static void AddParts(List<ContentsRow> rows, ContentsGroup group, PartsGroupView view, string filter, ContentsFolding folding)
    {
        bool groupMatches = filter.Length == 0 || view.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        var shown = PartsGroupViews.Made(view)
            ? view.Parts.Where(p => groupMatches || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<PartView>();
        if (!groupMatches && shown.Count == 0)
            return;

        rows.Add(new ContentsRow(ContentsRowKind.Group, Group: group));
        if (folding.IsFolded(ContentsFolding.GroupKey(group)) && filter.Length == 0)
            return;
        rows.AddRange(shown.Select(p => new ContentsRow(ContentsRowKind.Part, Depth: 1, Group: group, Part: p)));
    }

    /// <summary>Why a Parts group takes no option of the user's.</summary>
    public const string PartsMadeFromTags = "Made from the model's part tags.";

    /// <summary>A Parts group, as the left pane lists it.</summary>
    public static ContentsGroup PartsGroup(PartsGroupView view)
        => new(view.Id.ToString("D"), view.Name, ModGroupType.Imc, view.Parts.Count, 0, PartsMadeFromTags, null, null, view);

    /// <summary>A group the draft makes, as the left pane lists it.</summary>
    public static ContentsGroup DraftGroup(PackGroup pack)
    {
        var type = pack.Imc != null ? ModGroupType.Imc : pack.Combining ? ModGroupType.Combining : pack.Multi ? ModGroupType.Multi : ModGroupType.Single;
        return new ContentsGroup(pack.Id.ToString("D"), pack.Name, type, pack.HasChoices ? pack.Choices.Count : pack.Options.Count, pack.Options.Count,
            PortSession.WhyNoNewOption(pack), pack, null);
    }

    // ── An open mod ──────────────────────────────────────────────────────────

    /// <param name="items">The mod's items as the window has them (with edits not yet read back).</param>
    /// <param name="reading">Whether the game's items are still being read, so the mod's items are not known yet.</param>
    /// <param name="parts">The Parts groups the items make, listed by option: the mod's own row for one it has, after its groups for one it lacks.</param>
    public static List<ContentsRow> Live(IReadOnlyList<PortItem> items, ModItems read, bool reading, ResourceGraph graph, PenumbraModMeta meta,
        bool byOption, string filter, ContentsFolding folding, IReadOnlyList<PartsGroupView>? parts = null)
    {
        filter = filter.Trim();
        return byOption ? LiveByOption(items, read, reading, graph, meta, filter, folding, parts ?? [])
                        : LiveByItem(items, read, reading, graph, filter, folding);
    }

    /// <summary>A Parts group the open mod has, as the left pane lists it: the mod's group, named and counted as its view says.</summary>
    public static ContentsGroup LivePartsGroup(ModGroupView group, PartsGroupView view)
        => LiveGroup(group) with { Name = view.Name, OptionCount = view.Parts.Count, Parts = view };

    /// <summary>A group of the open mod, as the left pane lists it.</summary>
    public static ContentsGroup LiveGroup(ModGroupView group)
        => new(group.Id, group.Name, group.Type, group.Options.Count, group.FileSets.Count, PenumbraModMeta.WhyNoNewOption(group), null, group);

    private static List<ContentsRow> LiveByItem(IReadOnlyList<PortItem> items, ModItems read, bool reading, ResourceGraph graph, string filter,
        ContentsFolding folding)
    {
        var rows = new List<ContentsRow>();
        IReadOnlyList<ResourceRoot> listed = graph.Roots;
        if (reading)
        {
            rows.Add(new ContentsRow(ContentsRowKind.Note, Text: ReadingItems));
        }
        else
        {
            // The mod's items first, then the entries no item takes, as Other files.
            var others = read.OtherRoots.ToHashSet(StringComparer.OrdinalIgnoreCase);
            listed = graph.Roots.Where(r => others.Contains(r.Id)).ToList();
            var shown = items.Where(i => ItemMatches(i, filter)).ToList();
            if (shown.Count > 0)
            {
                rows.Add(new ContentsRow(ContentsRowKind.Heading, Text: ItemsHeading, Count: shown.Count));
                if (!Folded(folding, ContentsFolding.ItemsHeading, filter))
                    rows.AddRange(shown.Select(i => new ContentsRow(ContentsRowKind.Item, Item: i)));
                int otherCount = listed.Count(r => Matches(r, filter));
                if (otherCount == 0)
                    return rows;
                rows.Add(new ContentsRow(ContentsRowKind.Heading, Text: OtherHeading, Count: otherCount));
                if (Folded(folding, ContentsFolding.OtherHeading, filter))
                    return rows;
            }
        }

        foreach (var section in listed.GroupBy(r => r.Section).OrderBy(g => g.Key))
        {
            var roots = section.Where(r => Matches(r, filter)).ToList();
            if (roots.Count == 0)
                continue;
            rows.Add(new ContentsRow(ContentsRowKind.Section, Count: roots.Count, Section: section.Key));
            if (Folded(folding, ContentsFolding.SectionKey(section.Key), filter))
                continue;
            rows.AddRange(roots.Select(r => new ContentsRow(ContentsRowKind.Root, Section: section.Key, Root: r)));
        }
        return rows;
    }

    private static List<ContentsRow> LiveByOption(IReadOnlyList<PortItem> items, ModItems read, bool reading, ResourceGraph graph, PenumbraModMeta meta,
        string filter, ContentsFolding folding, IReadOnlyList<PartsGroupView> parts)
    {
        var rows = new List<ContentsRow>();

        // The mod's items, each under the option it goes into.
        var itemsAt = reading
            ? new Dictionary<string, List<PortItem>>()
            : items.Where(i => ItemMatches(i, filter)).GroupBy(i => i.Meta.Option ?? PackPlace.Default).ToDictionary(g => g.Key, g => g.ToList());
        List<PortItem> ItemsIn(OptionRef option) => itemsAt.GetValueOrDefault(read.Ids.Place(option)) ?? new List<PortItem>();

        bool OptionMatches(OptionRef option, string name)
            => filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || graph.OptionRoot(option) is { } root && Matches(root, filter)
            || ItemsIn(option).Count > 0;

        void AddPlace(ContentsPlace place, int depth, ContentsGroup? group)
        {
            rows.Add(new ContentsRow(ContentsRowKind.Place, Depth: depth, Group: group, Place: place));
            rows.AddRange(ItemsIn(place.Option!.Value).Select(i => new ContentsRow(ContentsRowKind.Item, Depth: depth + 1, Item: i)));
        }

        if (reading)
            rows.Add(new ContentsRow(ContentsRowKind.Note, Text: ReadingItems));
        if (OptionMatches(OptionRef.Default, DefaultName))
            AddPlace(new ContentsPlace(PackPlace.Default, DefaultName, null, OptionRef.Default, null), 0, null);

        var listed = new HashSet<Guid>();
        foreach (var view in meta.Groups)
        {
            if (Guid.TryParse(view.Id, out var id) && parts.FirstOrDefault(p => p.Id == id) is { } own)
            {
                listed.Add(id);
                AddParts(rows, LivePartsGroup(view, own), own, filter, folding);
                continue;
            }
            var group = LiveGroup(view);
            bool groupMatches = filter.Length > 0 && view.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            var options = view.FileSets.Where(o => groupMatches || OptionMatches(o.Ref, o.Name)).ToList();
            if (filter.Length > 0 && !groupMatches && options.Count == 0)
                continue;

            rows.Add(new ContentsRow(ContentsRowKind.Group, Group: group));
            if (folding.IsFolded(ContentsFolding.GroupKey(group)) && filter.Length == 0)
                continue;
            if (view.Type == ModGroupType.Imc)
                rows.Add(new ContentsRow(ContentsRowKind.Note, Depth: 1, Text: $"{view.Options.Count} attribute option(s), no files", Group: group));
            else if (view.FileSets.Count == 0)
                rows.Add(new ContentsRow(ContentsRowKind.Note, Depth: 1, Text: "No options yet — drop files on the group to create options", Group: group));
            foreach (var option in options)
                AddPlace(new ContentsPlace(read.Ids.Place(option.Ref), option.Name, group, option.Ref, null), 1, group);
        }

        // The Parts groups the mod doesn't have yet (left out, held back, or not saved yet).
        foreach (var view in parts)
            if (!listed.Contains(view.Id))
                AddParts(rows, PartsGroup(view), view, filter, folding);
        return rows;
    }

    // ── Filtering ────────────────────────────────────────────────────────────

    private static bool Folded(ContentsFolding folding, string key, string filter) => filter.Length == 0 && folding.IsFolded(key);

    public static bool ItemMatches(PortItem item, string filter)
        => filter.Length == 0
        || item.Subject.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || item.Subject.IdDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an entry matches: its title or subtitle, or any game path listed under it.</summary>
    public static bool Matches(ResourceRoot root, string filter)
    {
        if (filter.Length == 0)
            return true;
        if (root.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) || root.Subtitle.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;
        var seen = new HashSet<ResourceNode>();
        var stack = new Stack<ResourceNode>(root.Nodes);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node))
                continue;
            if (node.GamePath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (var child in node.Children)
                stack.Push(child.Node);
        }
        return false;
    }
}
