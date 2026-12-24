using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>What is dragged in the modpack's list: an option of a group, or the whole group (<see cref="Option"/> null).</summary>
internal readonly record struct PackEntry(Guid Group, Guid? Option, string Label);

/// <summary>Where it is dropped: on a place (an option, or the default files as ""), or on a group. Exactly one is set.</summary>
/// <param name="At">Beside it instead of into it: an option beside an option, a group beside a group.</param>
internal readonly record struct PackDrop(string? Place, Guid? Group, DropAt At = DropAt.Into);

/// <summary>
/// Dragging an option or a group of the modpack onto another option or group, as an open mod's options
/// are dragged (see <c>OptionMove</c>). What was put into an option goes with it; its variant files go
/// with it by name (<see cref="PackOption.AlsoKeys"/>). An option dropped on a group joins the group's
/// option of the same name, or becomes an option of it; a group dropped on a group joins each of its options to the one of the same
/// name there, or brings it along, and the slots of variants that filled it fill that group. Emptied
/// options and groups go. Dropped between two rows (<see cref="PackDrop.At"/>), an option or a group takes that place.
/// </summary>
internal sealed partial class PortSession
{
    private const string HereAlready = "It is already here.";
    private const string GroupGone   = "That group is no longer in the modpack.";
    private const string OptionGone  = "That option is no longer in the modpack.";

    /// <summary>
    /// A move worked out: <see cref="Why"/> it can't happen, or what goes where (<see cref="To"/> null: into the default files;
    /// an option with <see cref="To"/> and no <see cref="Target"/>: it becomes an option of that group). <see cref="At"/>: it goes
    /// beside <see cref="Beside"/>, or a group beside <see cref="To"/>.
    /// </summary>
    private sealed record PackMove(string? Why, PackGroup? From = null, PackOption? Option = null, PackGroup? To = null, PackOption? Target = null,
        DropAt At = DropAt.Into, PackOption? Beside = null);

    /// <summary>Why <paramref name="entry"/> can't be dropped on <paramref name="drop"/>, or null. Asked every frame a drag hovers.</summary>
    public string? WhyNotMove(PackEntry entry, PackDrop drop) => PlanMove(entry, drop).Why;

    /// <summary>What to ask before a drop that empties an option or a group into another one, or null when nothing goes that way.</summary>
    public string? AskBeforeMove(PackEntry entry, PackDrop drop) => PlanMove(entry, drop) switch
    {
        { Why: not null } or { At: not DropAt.Into }              => null,
        { Option: null, From: { } from, To: { } to }              => $"Merge {from.Name} into {to.Name}? {from.Name} is removed.",
        { Option: { } option, Target: { } target }                => $"Merge {option.Name} into {target.Name}? {option.Name} is removed.",
        { Option: { } option, To: null }                          => $"Move everything in {option.Name} into the default files? {option.Name} is removed.",
        _                                                         => null,
    };

    /// <summary>What dropping <paramref name="entry"/> on <paramref name="drop"/> does, for its tooltip.</summary>
    public string MoveHint(PackEntry entry, PackDrop drop)
    {
        var plan = PlanMove(entry, drop);
        return plan switch
        {
            { Why: not null }                => string.Empty,
            { At: not DropAt.Into, Option: null } => "Move here",
            { At: not DropAt.Into } p        => p.To == p.From ? "Move here" : $"Move here, into {p.To!.Name}",
            { Option: null, To: { } to }     => $"Merge into {to.Name}",
            { To: null }                     => "Move into the default files",
            { To: { } to, Target: { } t }    => $"Merge into {to.Name} › {t.Name}",
            { To: { } to }                   => $"Move into {to.Name}",
        };
    }

    /// <summary>Moves <paramref name="entry"/> onto <paramref name="drop"/>, or says in the status why it can't.</summary>
    public void Move(PackEntry entry, PackDrop drop)
    {
        RefreshVariantFiles();
        var plan = PlanMove(entry, drop);
        if (plan.Why != null || plan.From is not { } from)
        {
            Notify(plan.Why ?? OptionGone, Severity.Warning);
            return;
        }
        // Between two rows of the list it is in: only the order changes.
        if (plan.At != DropAt.Into && (plan.Option == null || plan.To == from))
        {
            if (plan.Option is { } reordered ? DropPlaces.Put(from.Options, reordered, plan.Beside!, plan.At) : DropPlaces.Put(Groups, from, plan.To!, plan.At))
                MarkDirty();
            return;
        }

        Dictionary<string, string> places;
        int leftOut = 0;
        if (plan.Option is not { } option)
        {
            var to = plan.To!;
            places = MergeGroup(from, to, ref leftOut);
            // Every slot pointing at it, those on a placeholder for now too (as RemoveGroup counts them).
            foreach (var item in Items)
            {
                foreach (var model in item.Models.Where(m => m.VariantGroup == from.Id))
                    model.VariantGroup = to.Id;
                foreach (var tex in item.Materials.SelectMany(m => m.Textures).Where(t => t.VariantGroup == from.Id))
                    tex.VariantGroup = to.Id;
            }
            if (Selection == Target.ForPackGroup(from.Id))
                Selection = Target.ForPackGroup(to.Id);
        }
        else
        {
            if (plan.To is { } to && plan.Target is { } target)
                places = MergeOption(from, option, to, target, ref leftOut);
            else if (plan.To is { } into)
            {
                from.Options.Remove(option);
                into.Options.Add(option);
                if (!into.Multi)
                    option.OnByDefault = false;   // that group starts on its own pick
                if (plan.Beside is { } beside)
                    DropPlaces.Put(into.Options, option, beside, plan.At);
                places = new() { [PackPlace.Of(from.Id, option.Id)] = PackPlace.Of(into.Id, option.Id) };
            }
            else
            {
                from.Options.Remove(option);
                leftOut = _store.Extras.Take(option.Extras);
                places = new() { [PackPlace.Of(from.Id, option.Id)] = PackPlace.Default };
            }
        }

        foreach (var item in Items)
        {
            if (Moved(item.Meta.Option) is { } itemPlace)
                item.Meta.Option = itemPlace.Length == 0 ? null : itemPlace;
            foreach (var model in item.Models)
                model.Option = Moved(model.Option) ?? model.Option;
            foreach (var material in item.Materials)
            {
                material.Option = Moved(material.Option) ?? material.Option;
                material.CopiedFrom = Moved(material.CopiedFrom) ?? material.CopiedFrom;
                foreach (var tex in material.Textures)
                {
                    tex.Option = Moved(tex.Option) ?? tex.Option;
                    foreach (var change in tex.Changes)
                        change.Place = Moved(change.Place) ?? change.Place;
                }
            }
            foreach (var rows in item.Meta.InPlaces)
                rows.Place = Moved(rows.Place) ?? rows.Place;
            foreach (var change in AnimationChanges(item))
                change.Place = Moved(change.Place) ?? change.Place;
            JoinOwnAnimations(item);
        }
        if (Selection is { Kind: TargetKind.Option } picked && Moved(picked.Option) is { } pickedPlace)
            Selection = Target.ForPackOption(pickedPlace);

        // An emptied group goes, unless slots of variants still fill it.
        if (from.Options.Count == 0 && VariantSlotsOf(from).Count == 0 && Groups.Contains(from))
            RemoveGroup(from);
        MarkDirty();
        SyncVariantGroups();
        Notify((plan.Option == null ? $"Merged {from.Name} into {plan.To!.Name}." : $"Moved {plan.Option.Name} into {Label(places.Values.First())}.")
            + (leftOut > 0 ? $" Dropped {leftOut} added file(s) or entries it already had." : string.Empty), Severity.Info);

        string? Moved(string? place) => place != null && places.TryGetValue(place, out var to) ? to : null;
    }

    /// <summary>Moves several options onto one place, in their order: between two rows, one after the other. The place itself, when it is one of them, stays.</summary>
    public void Move(IReadOnlyList<PackEntry> entries, PackDrop drop)
    {
        foreach (var entry in entries)
        {
            if (entry.Option is { } own && drop.Place == PackPlace.Of(entry.Group, own))
                continue;
            bool goes = WhyNotMove(entry, drop) == null;
            Move(entry, drop);
            if (goes && drop.At != DropAt.Into && entry.Option is { } id && Groups.Find(g => g.Find(id) != null) is { } now)
                drop = new PackDrop(PackPlace.Of(now.Id, id), null, DropAt.After);
        }
    }

    /// <summary>Why no option can be put into a group whose options follow its choices, or null for any other.</summary>
    private static string? WhyNotInto(PackGroup into) => into.Imc != null ? NoFiles : into.Combining ? FixedCombination : null;

    /// <summary>Why <paramref name="option"/> can't become an option of <paramref name="into"/>, or null when it can.</summary>
    private string? WhyNotBring(PackGroup from, PackOption option, PackGroup into)
        => WhyNotInto(into) is { } fixedGroup ? fixedGroup
         : HasVariantFiles(from, option) ? $"Its variant files fill {from.Name}. Drag the whole group."
         : into.Options.Exists(o => string.Equals(o.Name.Trim(), option.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                                         ? $"{into.Name} already has an option named {option.Name}."
         : into.Multi && into.Options.Count >= MaxMultiOptions
                                         ? $"{into.Name} can't take more than {MaxMultiOptions} options."
         : null;

    private PackMove PlanMove(PackEntry entry, PackDrop drop)
    {
        if (FindGroup(entry.Group) is not { } from)
            return new(GroupGone);
        PackOption? option = null;
        if (entry.Option is { } id && (option = from.Find(id)) == null)
            return new(OptionGone);

        if (option == null)
        {
            if (drop.Group is not { } groupId)
                return new("Drop a group onto another group.");
            if (groupId == from.Id)
                return new(HereAlready);
            if (FindGroup(groupId) is not { } into)
                return new(GroupGone);
            if (drop.At != DropAt.Into)
                return new(null, from, null, into, At: drop.At);
            if (from.Imc != null || into.Imc != null)
                return new("An IMC group can't be merged.");
            if (from.Combining || into.Combining)
                return new("A combining group can't be merged.");
            int made = from.Options.Count(o => Match(into, o) == null);
            if (into.Multi && into.Options.Count + made > MaxMultiOptions)
                return new($"{into.Name} can have at most {MaxMultiOptions} options.");
            return Checked(new(null, from, null, into));
        }

        if (from.Combining)
            return new(FixedCombination);

        if (drop.At != DropAt.Into && Find(drop.Place) is { } next)
        {
            var move = new PackMove(null, from, option, next.Group, At: drop.At, Beside: next.Option);
            return next.Option == option                                    ? new(HereAlready)
                 : next.Group == from                                       ? move
                 : WhyNotBring(from, option, next.Group) is { } refused     ? new(refused)
                 : Checked(move);
        }

        if (drop.Group is { } dropGroup)
        {
            if (FindGroup(dropGroup) is not { } into)
                return new(GroupGone);
            if (WhyNotInto(into) is { } fixedGroup)
                return new(fixedGroup);
            if (Match(into, option) is not { } match)
                return WhyNotBring(from, option, into) is { } refused ? new(refused) : Checked(new(null, from, option, into));
            if (match == option)
                return new(HereAlready);
            return into != from && HasVariantFiles(from, option)
                ? new($"This option's variant files belong to {from.Name}. Drag the whole group instead.")
                : Checked(new(null, from, option, into, match));
        }

        if (string.IsNullOrEmpty(drop.Place))
            return HasVariantFiles(from, option) ? new("Variant files can only be placed in options.") : Checked(new(null, from, option));
        if (Find(drop.Place) is not { } found)
            return new(OptionGone);
        if (found.Option == option)
            return new(HereAlready);
        return found.Group != from && HasVariantFiles(from, option)
            ? new($"This option's variant files belong to {from.Name}. Drag the whole group instead.")
            : Checked(new(null, from, option, found.Group, found.Option));
    }

    /// <summary>
    /// The move tried on copies of the two groups: refused when a slot of variants would get two of its files
    /// into one option (the same game file twice), or when an item's model or material would meet its own copy
    /// in one place (see <see cref="WhyNotPlace(PortItem, string)"/>), else returned as it was.
    /// </summary>
    private PackMove Checked(PackMove plan)
    {
        // Into the default files: only the option's place changes.
        if (plan.To == null)
            return Clash(new Dictionary<string, string> { [PackPlace.Of(plan.From!.Id, plan.Option!.Id)] = PackPlace.Default }) is { } why ? new(why) : plan;

        var from = plan.From!.Clone();
        var to = plan.To == plan.From ? from : plan.To.Clone();
        Dictionary<string, string> places;
        int leftOut = 0;
        if (plan.Option == null)
            places = MergeGroup(from, to, ref leftOut);
        else if (plan.Target == null)
        {
            var brought = from.Find(plan.Option.Id)!;
            from.Options.Remove(brought);
            to.Options.Add(brought);
            places = new() { [PackPlace.Of(from.Id, brought.Id)] = PackPlace.Of(to.Id, brought.Id) };
        }
        else
            places = MergeOption(from, from.Find(plan.Option.Id)!, to, to.Find(plan.Target.Id)!, ref leftOut);

        foreach (var slot in VariantSlots().Where(s => s.Group == plan.From!.Id || s.Group == plan.To!.Id))
        {
            var before = FindGroup(slot.Group!.Value)!;
            var after = slot.Group == plan.To!.Id || plan.Option == null ? to : from;
            if (SharesAnOption(after, slot.Slot) && !SharesAnOption(before, slot.Slot))
                return new($"This would put two {slot.Label} files in the same option.");
        }
        return Clash(places) is { } clash ? new(clash) : plan;
    }

    /// <summary>Why moving places (old place to new) would bring an item's model or material together with its own copy, or null.</summary>
    private string? Clash(Dictionary<string, string> places) => WhyNotMove(places, _ => true);

    /// <summary>
    /// Why moving places (old place to new) would bring a part of an item <paramref name="counts"/> together with its own copy
    /// (see <see cref="WhyNotPlace(PortItem, string)"/>), or null. An open mod's window counts only the items it shows as the user has them.
    /// </summary>
    public string? WhyNotMove(IReadOnlyDictionary<string, string> places, Func<PortItem, bool> counts)
    {
        foreach (var item in Items)
            if (Clash(item, (_, set) => set != null && places.TryGetValue(set, out var to) ? to : set) is { } why && counts(item))
                return why;
        return null;
    }

    /// <summary>Whether two variant files of <paramref name="slot"/> go into the same option of <paramref name="group"/>.</summary>
    private bool SharesAnOption(PackGroup group, object slot)
    {
        var files = VariantFiles(slot);
        var keys = VariantKeysOf(slot);
        var seen = new HashSet<Guid>();
        foreach (var file in files)
            if (!group.IsLeftOut(keys[file]) && OptionFor(group, keys[file]) is { } option && !seen.Add(option.Id))
                return true;
        return false;
    }

    /// <summary>Whether a variant file goes into <paramref name="option"/> of <paramref name="group"/>.</summary>
    private bool HasVariantFiles(PackGroup group, PackOption option)
        => VariantSlots().Where(s => s.Group == group.Id).Any(s => FilesIn(group, option, s.Slot).Any());

    /// <summary>The option of <paramref name="group"/> another option joins: the one its variant files go into, else the one of its name.</summary>
    private static PackOption? Match(PackGroup group, PackOption option)
        => (option.Key.Length > 0 ? group.Options.FirstOrDefault(o => o.Takes(option.Key)) : null)
        ?? group.Options.FirstOrDefault(o => string.Equals(o.Name.Trim(), option.Name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Joins <paramref name="option"/> to <paramref name="target"/>: its variant names go along and it leaves its group. Returns where its place went.</summary>
    private static Dictionary<string, string> MergeOption(PackGroup from, PackOption option, PackGroup to, PackOption target, ref int leftOut)
    {
        foreach (var key in option.AlsoKeys.Prepend(option.Key).Where(k => k.Length > 0 && !target.Takes(k)))
            target.AlsoKeys.Add(key);
        leftOut += target.Extras.Take(option.Extras);
        from.Options.Remove(option);
        return new() { [PackPlace.Of(from.Id, option.Id)] = PackPlace.Of(to.Id, target.Id) };
    }

    /// <summary>Joins each option of <paramref name="from"/> to the one of <paramref name="to"/> it matches, or moves it there. Returns where their places went.</summary>
    private static Dictionary<string, string> MergeGroup(PackGroup from, PackGroup to, ref int leftOut)
    {
        var places = new Dictionary<string, string>();
        foreach (var option in from.Options.ToList())
        {
            if (Match(to, option) is { } target)
            {
                foreach (var moved in MergeOption(from, option, to, target, ref leftOut))
                    places[moved.Key] = moved.Value;
                continue;
            }
            from.Options.Remove(option);
            to.Options.Add(option);
            places[PackPlace.Of(from.Id, option.Id)] = PackPlace.Of(to.Id, option.Id);
        }
        // Variant files left out stay out, unless the group they join has an option for them.
        foreach (var key in from.LeftOut.Where(k => !to.IsLeftOut(k) && OptionFor(to, k) == null).ToList())
            to.LeftOut.Add(key);
        return places;
    }

    /// <summary>Every slot of variants (as <see cref="SyncVariantGroups"/> counts them), the group it fills, and a label.</summary>
    private IEnumerable<(object Slot, Guid? Group, string Label)> VariantSlots()
    {
        foreach (var item in Items)
        {
            foreach (var model in item.Models.Where(m => m.UseVariants && !m.UseDummy))
                yield return (model, model.VariantGroup, $"{item.Subject.DisplayName} · {model.RaceGender.DisplayName} model");
            foreach (var material in item.Materials)
                foreach (var tex in material.Textures.Where(t => t.UseVariants && !t.UseWhiteDummy && !t.IsShared))
                    yield return (tex, tex.VariantGroup, $"{material.Name} · {TextureTypeInfo.DisplayName(tex.Type)}");
        }
    }
}
