using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

// How the Parts group a build makes for a gear model is set up (ItemMeta.Parts).
internal sealed partial class PortSession
{
    private readonly PartsGroupCache _partsGroups = new();

    /// <summary>Suites: an item's request for the Parts groups, instead of <see cref="ItemRequest"/>, which reads game data.</summary>
    internal Func<PortItem, ItemBuildRequest?>? PartsRequestForRegression { get; set; }

    /// <summary>A mod window's rules for its Parts groups (see <see cref="PartsGroupRules"/>); null in the build window.</summary>
    public PartsGroupRules? PartsRules { get; set; }

    /// <summary>
    /// The Parts group set-up a gear item builds with: its own, else the first another item of the session of the same
    /// model has (two items of one model share one group, and one added later has none of its own). What the mod has of
    /// an item (a read copy, compiled as the baseline of a save) stands on its own.
    /// </summary>
    public PartToggleSetup? PartsSetup(PortItem item)
    {
        if (item.Meta.Parts != null || item.Subject is not GearSubject gear || !ReferenceEquals(FindItem(item.Key), item))
            return item.Meta.Parts;
        return Items.Where(i => i.Subject is GearSubject other && other.Item.Slot == gear.Item.Slot && other.Item.ModelId == gear.Item.ModelId)
            .Select(i => i.Meta.Parts).FirstOrDefault(p => p != null);
    }

    /// <summary>The name of the item a gear item's Parts group is named after, among the session's items (<see cref="PartToggleGroups.NamingItem"/>).</summary>
    public string PartsNamedAfter(PortItem item) => PartToggleGroups.NamingName(Items, item);

    /// <summary>
    /// The Parts groups the session's gear makes, as a build makes them (<see cref="PartsGroupViews.Build"/>): made once per
    /// edit, and again when a model's tags change on disk. A Parts group selected whose view is gone is unselected, as a
    /// removed group is; a part no longer listed falls back to its group (<see cref="PartsGroupViews.Follow"/>). In a mod window
    /// they are made again when the mod changes too.
    /// </summary>
    public IReadOnlyList<PartsGroupView> PartsGroups()
    {
        int builds = _partsGroups.Builds;
        int revision = PartsRules is { } rules ? HashCode.Combine(Revision, rules.Stamp()) : Revision;
        var views = _partsGroups.Get(revision, TakePartsGroups, PartsRequestForRegression == null ? PartTagStamp : null);
        if (_partsGroups.Builds != builds && _partsGroups.Failure is { } failure)
            LogPartsFailure(failure);
        var followed = PartsGroupViews.Follow(Selection, id => FindGroup(id) != null, views);
        if (followed != Selection)
            Selection = followed;
        return views;
    }

    public PartsGroupView? FindPartsGroup(Guid id) => PartsGroups().FirstOrDefault(v => v.Id == id);

    /// <summary>Every item of the session a Parts group is made for: its slot and model, also an item with no model of its own yet.</summary>
    public List<PortItem> PartsItems(PartsGroupView view)
        => Items.Where(i => i.Subject is GearSubject gear && gear.Item.Slot == view.Slot && gear.Item.ModelId == view.SetId).ToList();

    /// <summary>
    /// Puts the items holding a Parts group back (<see cref="PartsGroupView.ItemsInOption"/>) into the default files. One that
    /// can't go there (see <see cref="WhyNotPlace(PortItem, string)"/>) stays, with the reason in the status. The items moved.
    /// </summary>
    public List<PortItem> MoveToDefault(PartsGroupView view)
    {
        var moved = new List<PortItem>();
        foreach (var key in view.ItemsInOption)
            if (FindItem(key) is { } item && PlaceOf(item) != PackPlace.Default && SetPlace(item, PackPlace.Default))
                moved.Add(item);
        return moved;
    }

    /// <summary>
    /// After a mod window took groups (<paramref name="groupIds"/>) out of the mod: the items a Parts group among them was made
    /// for leave it out, as a read of the mod now has them, so the next save does not make it again. True when any did.
    /// </summary>
    public bool LeaveOutParts(IEnumerable<string> groupIds)
    {
        var ids = groupIds.Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet();
        bool any = false;
        foreach (var item in Items)
        {
            if (item.Subject is not GearSubject gear || !ids.Contains(PartToggleGroups.IdFor(gear.Item.Slot, gear.Item.ModelId)))
                continue;
            item.Meta.Parts = new PartToggleSetup { LeftOut = true };
            any = true;
        }
        if (any)
            MarkDirty();
        return any;
    }

    // Its own method, so the suites never compile the log's Dalamud types.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void LogPartsFailure(Exception failure) => StudioServices.Log.Warning(failure, "[Studio] Could not list the Parts groups");

    /// <summary>Whether a Parts group of the last views made has <paramref name="id"/>: an undo keeps it selected.</summary>
    private bool IsPartsGroup(Guid id) => _partsGroups.Find(id) != null;

    private static bool HasPartsModel(PortItem item) => item.Subject is GearSubject && item.Models.Any(m => !m.UseDummy);

    private IReadOnlyList<PartsGroupView> TakePartsGroups()
    {
        var request = PartsRequestForRegression ?? ItemRequest;
        var rules = PartsRules;
        var requests = Items.Where(i => HasPartsModel(i) && rules?.HasOwnGroup(i.Key) != true).Select(request).OfType<ItemBuildRequest>().ToList();
        return rules == null
            ? PartsGroupViews.Build(requests, Groups.Select(g => g.Name), r => Find(r.Option) != null)
            : PartsGroupViews.Build(requests, rules.TakenNames(), rules.InOption);
    }

    /// <summary>The attributes of the gear models' files, as <see cref="ItemRequest"/> reads them: changes when one is exported again with others.</summary>
    private int PartTagStamp()
    {
        var hash = new HashCode();
        foreach (var model in Items.Where(HasPartsModel).SelectMany(i => i.Models).Where(m => !m.UseDummy))
            foreach (var path in model.UseVariants ? model.VariantPaths : [model.SourcePath])
                if (!string.IsNullOrWhiteSpace(path))
                    foreach (var attribute in _host.ModelFiles.Read(path).Attributes)
                        hash.Add(attribute, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
