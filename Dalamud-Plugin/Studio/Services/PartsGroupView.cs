using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>One part of a Parts group: the letter of its tag, the tag, its option's name and whether it starts on.</summary>
internal sealed record PartView(char Letter, string Tag, string Name, bool On);

/// <summary>
/// The Parts group a build makes for one gear model (see <see cref="PartToggleGroups"/>), as the build window and the mod
/// windows show it. <see cref="Id"/> is <see cref="PartToggleGroups.IdFor"/>; <see cref="Items"/> are the items of the model
/// it is made for, <see cref="ItemName"/> the name of the one it is named after (<see cref="PartToggleGroups.NamingItem"/>). <see cref="Name"/> is the name the group gets, <see cref="DefaultName"/>
/// the one it gets without a name of its own. <see cref="Parts"/> are listed also when the group is left out or can't be
/// made (<see cref="Problem"/>); <see cref="ItemsInOption"/> are the items an <see cref="PartsProblem.InOption"/> is about.
/// </summary>
internal sealed record PartsGroupView(Guid Id, EquipSlot Slot, ushort SetId, IReadOnlyList<uint> Items, string ItemName, string Name, string DefaultName,
    IReadOnlyList<PartView> Parts, bool LeftOut, PartsProblem Problem, IReadOnlyList<string> OtherSlotTags, IReadOnlyList<uint> ItemsInOption);

/// <summary>
/// How a mod window lists its Parts groups, as its saves make them (the build window has none of these): <see cref="TakenNames"/> are the
/// names of the mod's groups a Parts group can't take; <see cref="InOption"/> says whether an item sits in an option; an item with
/// <see cref="HasOwnGroup"/> has a toggle group of the mod's own and gets no Parts group; <see cref="Stamp"/> changes with the mod.
/// </summary>
internal sealed record PartsGroupRules(Func<IEnumerable<string>> TakenNames, Func<ItemBuildRequest, bool> InOption, Func<uint, bool> HasOwnGroup,
    Func<int> Stamp);

/// <summary>The part tags of one item's models: the letters of the slot's own, and the tags of another slot with the name each needs here.</summary>
internal sealed record PartTags(IReadOnlyList<char> Letters, IReadOnlyList<(string Tag, string RenameTo)> OtherSlot);

/// <summary>The Parts groups of a set-up's items, and the edits the user makes to them. Dalamud-free.</summary>
internal static class PartsGroupViews
{
    /// <summary>
    /// One view per gear model whose models carry its slot's tags, in item order, worked out as a build makes the groups
    /// (<see cref="PartToggleGroups.ForModel"/>). <paramref name="groupNames"/> are the names of the mod's other groups;
    /// <paramref name="inOption"/> says whether an item sits in an option.
    /// </summary>
    public static List<PartsGroupView> Build(IReadOnlyList<ItemBuildRequest> requests, IEnumerable<string> groupNames, Func<ItemBuildRequest, bool> inOption)
    {
        // As a build notes them: gear items with a model of their own, by slot and set.
        var models = new Dictionary<(EquipSlot Slot, ushort SetId), List<ItemBuildRequest>>();
        foreach (var request in requests)
        {
            if (request.Subject is not GearSubject gear || !request.Models.Any(m => !m.UseDummy))
                continue;
            var key = (gear.Item.Slot, gear.Item.ModelId);
            if (!models.TryGetValue(key, out var items))
                models[key] = items = new List<ItemBuildRequest>();
            items.Add(request);
        }

        var taken = new HashSet<string>(groupNames, StringComparer.OrdinalIgnoreCase);
        var views = new List<PartsGroupView>();
        foreach (var ((slot, setId), items) in models)
        {
            var itemName = PartToggleGroups.ItemNameOf(items[0]);
            var defaultName = PartToggleGroups.GroupName(null, itemName, taken);
            var plan = PartToggleGroups.ForModel(slot, setId, items, items.SelectMany(i => i.PartAttributes), taken, 0, inOption);
            if (plan.Tags.Count == 0)
                continue;

            var setup = PartToggleGroups.SetupOf(items);
            var prefix = SlotInfo.VariantAttributePrefix(slot);
            var parts = plan.Tags.Select(letter => new PartView(letter, $"{prefix}{letter}", PartToggleGroups.PartName(setup, letter), PartToggleGroups.IsOn(setup, letter))).ToList();
            var inOptionItems = plan.Kind == PartsProblem.InOption
                ? items.Where(i => i.WritesImc && inOption(i)).Select(i => i.Subject.Key).ToList()
                : new List<uint>();
            views.Add(new PartsGroupView(PartToggleGroups.IdFor(slot, setId), slot, setId, items.Select(i => i.Subject.Key).ToList(), itemName,
                plan.Name, defaultName, parts, plan.LeftOut, plan.Kind, plan.OtherSlotTags, inOptionItems));
        }
        return views;
    }

    /// <summary>The part tags of one item's models (gear; none for anything else).</summary>
    public static PartTags TagsOf(ItemBuildRequest request)
        => request.Subject is GearSubject gear ? TagsOf(gear.Item.Slot, request.PartAttributes) : new PartTags([], []);

    /// <summary>The part tags among a model's <paramref name="attributes"/>, for a model of <paramref name="slot"/>.</summary>
    public static PartTags TagsOf(EquipSlot slot, IEnumerable<string> attributes)
    {
        var (letters, other) = PartToggleGroups.Tags(slot, attributes);
        return new PartTags(letters, other.Select(tag => (tag, PartToggleGroups.Renamed(slot, tag))).ToList());
    }

    /// <summary>Whether the group goes into the mod: not left out, and nothing holds it back.</summary>
    public static bool Made(PartsGroupView view) => !view.LeftOut && view.Problem == PartsProblem.None;

    /// <summary>
    /// What a selection becomes with <paramref name="views"/> as the Parts groups: a group neither the mod's own
    /// (<paramref name="isPackGroup"/>) nor a Parts group any more is unselected, as a removed group is; a part no longer
    /// listed (its group left out or held back, or fewer parts) falls back to its group. Anything else stays.
    /// </summary>
    public static Target? Follow(Target? selection, Func<Guid, bool> isPackGroup, IReadOnlyList<PartsGroupView> views)
    {
        if (selection is not { Kind: TargetKind.Group } group || !Guid.TryParse(group.Root, out var id) || isPackGroup(id))
            return selection;
        if (views.FirstOrDefault(v => v.Id == id) is not { } view)
            return null;
        if (group.Index >= 0 && (!Made(view) || group.Index >= view.Parts.Count))
            return Target.ForPackGroup(id);
        return selection;
    }

    /// <summary>The selection of one part of a Parts group: the group, with the part's position as <see cref="Target.Index"/>.</summary>
    public static Target PartTarget(PartsGroupView view, PartView part)
        => Target.ForPackGroup(view.Id) with { Index = Math.Max(0, IndexOf(view, part.Letter)) };

    public static int IndexOf(PartsGroupView view, char letter)
    {
        for (int i = 0; i < view.Parts.Count; i++)
            if (view.Parts[i].Letter == letter)
                return i;
        return -1;
    }

    /// <summary>Leaves the group out, or makes it again, for every item of it (<paramref name="items"/>).</summary>
    public static void SetLeftOut(IEnumerable<PortItem> items, PartsGroupView view, bool leftOut)
        => Write(items, view, setup => setup.LeftOut = leftOut);

    /// <summary>
    /// Names the group; empty for its default name. False, with nothing changed, when another group has the name: one of
    /// <paramref name="groupNames"/> (the mod's other groups) or another of <paramref name="views"/>.
    /// </summary>
    public static bool SetName(IEnumerable<PortItem> items, PartsGroupView view, string name, IEnumerable<string> groupNames, IEnumerable<PartsGroupView> views)
    {
        name = name.Trim();
        var taken = groupNames.Concat(views.Where(v => v.Id != view.Id).Select(v => v.Name));
        if (name.Length > 0 && taken.Any(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase)))
            return false;
        Write(items, view, setup => setup.Name = name);
        return true;
    }

    /// <summary>Names a part's option; empty for its letter. False, with nothing changed, when another part of the group has the name.</summary>
    public static bool SetPartName(IEnumerable<PortItem> items, PartsGroupView view, char letter, string name)
    {
        name = name.Trim();
        var shown = name.Length > 0 ? name : char.ToUpperInvariant(letter).ToString();
        if (view.Parts.Any(p => p.Letter != letter && string.Equals(p.Name, shown, StringComparison.OrdinalIgnoreCase)))
            return false;
        Write(items, view, setup => Part(setup, letter).Name = name);
        return true;
    }

    /// <summary>Whether a part starts on.</summary>
    public static void SetPartOn(IEnumerable<PortItem> items, PartsGroupView view, char letter, bool on)
        => Write(items, view, setup => Part(setup, letter).Off = !on);

    private static PartSetup Part(PartToggleSetup setup, char letter)
    {
        var key = letter.ToString();
        if (!setup.Parts.TryGetValue(key, out var part))
            setup.Parts[key] = part = new PartSetup();
        return part;
    }

    /// <summary>Changes the group's set-up (the first its items have) and writes it, normalised, to every one of them.</summary>
    private static void Write(IEnumerable<PortItem> items, PartsGroupView view, Action<PartToggleSetup> change)
    {
        var list = items.ToList();
        var setup = list.Select(i => i.Meta.Parts).FirstOrDefault(p => p != null)?.Clone() ?? new PartToggleSetup();
        change(setup);
        var normal = PartToggleSetup.Normalised(setup, PartToggleGroups.DefaultName(view.ItemName));
        foreach (var item in list)
            item.Meta.Parts = normal?.Clone();
    }
}

/// <summary>
/// The Parts groups of a set-up, kept until it changes: made once per revision, not per frame, since the requests they are
/// made from are deep copies. Every <see cref="RecheckEvery"/> a stamp of the models' tags is read again, so a model
/// re-exported with other part tags shows without an edit. Dalamud-free.
/// </summary>
internal sealed class PartsGroupCache
{
    /// <summary>How often the tags on disk are compared while nothing changed, as the build window checks its issues.</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(2);

    private readonly Func<TimeSpan> _now;
    private int _revision;
    private int _stamp;
    private TimeSpan _checked;

    /// <param name="now">The time, for reading the stamp again; a stopwatch by default.</param>
    public PartsGroupCache(Func<TimeSpan>? now = null)
    {
        if (now == null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            now = () => clock.Elapsed;
        }
        _now = now;
    }

    /// <summary>The views last made; none before the first.</summary>
    public IReadOnlyList<PartsGroupView> Views { get; private set; } = [];

    /// <summary>How many times they were made.</summary>
    public int Builds { get; private set; }

    /// <summary>Why making them last failed, for the log; null when it didn't. A failure lists none until the next revision.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>
    /// Makes the views with <paramref name="take"/> for a new <paramref name="revision"/>, or when <paramref name="stamp"/>
    /// (the part tags of the models on disk; null for none) differs from what it was when they were last made.
    /// </summary>
    public IReadOnlyList<PartsGroupView> Get(int revision, Func<IReadOnlyList<PartsGroupView>> take, Func<int>? stamp = null)
    {
        if (Builds > 0 && revision == _revision)
        {
            if (stamp == null || Failure != null || _now() - _checked < RecheckEvery)
                return Views;
            _checked = _now();
            if (stamp() == _stamp)
                return Views;
        }
        _revision = revision;
        _checked  = _now();
        Builds++;
        try
        {
            _stamp  = stamp?.Invoke() ?? 0;
            Views   = take();
            Failure = null;
        }
        catch (Exception ex)
        {
            Views   = [];
            Failure = ex;
        }
        return Views;
    }

    public PartsGroupView? Find(Guid id) => Views.FirstOrDefault(v => v.Id == id);
}
