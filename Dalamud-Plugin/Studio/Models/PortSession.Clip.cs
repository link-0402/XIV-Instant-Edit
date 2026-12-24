using System;
using System.Linq;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models;

/// <summary>What was copied or cut in the modpack's list: a group, or one option of it. <see cref="Cut"/>: pasting moves it.</summary>
internal readonly record struct PackClip(Guid Group, Guid? Option, bool Cut);

/// <summary>Where a paste goes: beside the groups (neither set), into a group, or into a place (an option, or the default files as "").</summary>
internal readonly record struct PackPaste(Guid? Group, string? Place)
{
    public static PackPaste NewGroup => new(null, null);
    public static PackPaste Into(Guid group) => new(group, null);
    public static PackPaste IntoPlace(string place) => new(null, place);
}

/// <summary>
/// Copy, Cut and Paste in the modpack's list. Nothing is built yet, so a copy has no files to take: a
/// copied group or option is pasted with the same names and descriptions, and each pasted option gets
/// its own clones of the copies and texture changes its original has (see <see cref="CopyChanges"/>); what
/// was put into the original whole stays there alone. A cut option is moved
/// with what was put into it, as a drag moves it (see <see cref="Move"/>).
/// </summary>
internal sealed partial class PortSession
{
    private const string CopyFirst    = "Copy or cut a group or an option first.";
    private const string OptionOnMod  = "An option goes into a group.";
    private const string GroupInPlace = "A group goes beside the other groups.";
    private const string EmptyCopy    = "Copies go onto a group or into an empty option. Cut an option to move what is in it.";

    private PackClip? _clip;

    /// <summary>What was last copied or cut here, while it is still in the modpack and nothing was copied in a mod window since.</summary>
    public PackClip? Clip => ModCopy == null && _clip is { } clip && Clipped(clip) != null ? clip : null;

    /// <summary>The group and option a clip names, or null when one of them is gone.</summary>
    private (PackGroup Group, PackOption? Option)? Clipped(PackClip clip)
    {
        if (FindGroup(clip.Group) is not { } group)
            return null;
        if (clip.Option is not { } id)
            return (group, null);
        return group.Find(id) is { } option ? (group, option) : null;
    }

    public void CopyGroup(PackGroup group)
    {
        ModCopy = null;
        _clip = new PackClip(group.Id, null, false);
        Notify($"Copied the group {group.Name}. Right-click the mod or a group to paste it.", Severity.Info);
    }

    public void CopyOption(PackGroup group, PackOption option)
    {
        ModCopy = null;
        _clip = new PackClip(group.Id, option.Id, false);
        Notify($"Copied {option.Name}. Right-click a group to paste it.", Severity.Info);
    }

    public void CutOption(PackGroup group, PackOption option)
    {
        ModCopy = null;
        _clip = new PackClip(group.Id, option.Id, true);
        Notify($"Cut {option.Name}. Right-click a group or an option to paste it.", Severity.Info);
    }

    /// <summary>What pasting onto <paramref name="target"/> does, as a menu entry.</summary>
    public string PasteLabel(PackPaste target)
    {
        if (ModCopy is { } copy)
            return PasteLabel(copy, target);
        if (Clip is not { } clip || Clipped(clip) is not { } clipped)
            return "Paste";
        if (clipped.Option is not { } option)
            return target.Place == null ? $"Paste the group {clipped.Group.Name}" : "Paste";
        if (target.Place != null)
            return $"Paste {option.Name} into it";
        if (target.Group is not { } groupId || FindGroup(groupId) is not { } into)
            return "Paste";
        return clip.Cut && into != clipped.Group && Match(into, option) is { } match
            ? $"Paste {option.Name} into its {match.Name}"
            : $"Paste {option.Name} as an option";
    }

    /// <summary>Why what was copied or cut can't be pasted onto <paramref name="target"/>, or null when it can.</summary>
    public string? WhyNotPaste(PackPaste target)
    {
        if (ModCopy is { } copy)
            return WhyNotPaste(copy, target);
        if (Clip is not { } clip || Clipped(clip) is not { } clipped)
            return CopyFirst;
        if (clipped.Option is not { } option)
            return target.Place == null ? null : GroupInPlace;
        if (target.Place == null && target.Group == null)
            return OptionOnMod;

        var entry = new PackEntry(clipped.Group.Id, option.Id, option.Name);
        if (clip.Cut)
            return WhyNotMove(entry, target.Place != null ? new PackDrop(target.Place, null) : new PackDrop(null, target.Group));
        if (target.Place is { } place)
            return place.Length > 0 && Exists(place) && !HasContents(place) ? null : EmptyCopy;
        if (FindGroup(target.Group!.Value) is not { } into)
            return GroupGone;
        return WhyNoDuplicate(into);
    }

    /// <summary>What to ask before a paste that empties a cut option into another one (see <see cref="AskBeforeMove"/>), or null.</summary>
    public string? AskBeforePaste(PackPaste target)
        => Clip is { Cut: true, Option: { } option } clip && Clipped(clip) != null
            ? AskBeforeMove(new PackEntry(clip.Group, option, string.Empty), target.Place != null ? new PackDrop(target.Place, null) : new PackDrop(null, target.Group))
            : null;

    /// <summary>
    /// Ctrl+V on an option: a copied or cut option takes the place after it. False, with nothing done, when something else (or nothing) was copied.
    /// </summary>
    public bool PasteAfter(PackGroup group, PackOption beside)
    {
        if (ModCopy is { } copy)
            return PasteAfter(copy, group, beside);
        if (Clip is not { Option: not null } clip || Clipped(clip) is not { Option: { } option } clipped)
            return false;
        if (clip.Cut)
        {
            var drop = new PackDrop(PackPlace.Of(group.Id, beside.Id), null, DropAt.After);
            if (WhyNotMove(new PackEntry(clip.Group, option.Id, option.Name), drop) == null)
                _clip = null;
            Move(new PackEntry(clip.Group, option.Id, option.Name), drop);
        }
        else if (group.Combining)
            Paste(PackPaste.IntoPlace(PackPlace.Of(group.Id, beside.Id)));
        else if (WhyNoDuplicate(group) is { } why)
            Notify(why, Severity.Warning);
        else
            AddCopy(clipped.Group, option, group, group.Options.IndexOf(beside) + 1, "Pasted");
        return true;
    }

    /// <summary>Pastes what was copied or cut onto <paramref name="target"/>, or says in the status why it can't.</summary>
    public void Paste(PackPaste target)
    {
        if (WhyNotPaste(target) is { } why)
        {
            Notify(why, Severity.Warning);
            return;
        }
        if (ModCopy is { } copy)
        {
            Paste(copy, target);
            return;
        }
        if (Clip is not { } clip || Clipped(clip) is not { } clipped)
            return;

        if (clipped.Option is not { } option)
        {
            AddCopy(clipped.Group, Groups.Count, "Pasted");
            return;
        }

        if (clip.Cut)
        {
            _clip = null;
            var entry = new PackEntry(clipped.Group.Id, option.Id, option.Name);
            Move(entry, target.Place != null ? new PackDrop(target.Place, null) : new PackDrop(null, target.Group));
            return;
        }

        if (target.Place is { } empty)
        {
            var from = PackPlace.Of(clipped.Group.Id, option.Id);
            ExtrasOf(empty).Put(option.Extras.Clone());
            CopyChanges(from, empty);
            MarkDirty();
            Focus(Target.ForPackOption(empty));
            Notify($"Pasted {option.Name} into {Label(empty)}.{Stayed([from])}", Severity.Info);
            return;
        }

        var into = FindGroup(target.Group!.Value)!;
        AddCopy(clipped.Group, option, into, into.Options.Count, "Pasted");
    }

    /// <summary>Copies a group with its options right after it, as <see cref="Paste"/> copies one.</summary>
    public void Duplicate(PackGroup group) => AddCopy(group, Groups.IndexOf(group) + 1, "Duplicated");

    /// <summary>Copies an option right after it in its group, or says in the status why it can't.</summary>
    public void Duplicate(PackGroup group, PackOption option)
    {
        if (WhyNoDuplicate(group) is { } why)
            Notify(why, Severity.Warning);
        else
            AddCopy(group, option, group, group.Options.IndexOf(option) + 1, "Duplicated");
    }

    /// <summary>Why a group's options can't be duplicated, or null when they can.</summary>
    public static string? WhyNoDuplicate(PackGroup group)
        => WhyNotInto(group) is { } fixedGroup ? fixedGroup
         : group.Multi && group.Options.Count >= MaxMultiOptions ? $"{group.Name} can't take more than {MaxMultiOptions} options." : null;

    private void AddCopy(PackGroup from, int at, string verb)
    {
        var made = new PackGroup
        {
            Name        = ModPaste.UniqueName(Groups.Select(g => g.Name), from.Name),
            Description = from.Description,
            Multi       = from.Multi,
            Combining   = from.Combining,
            Imc         = from.Imc?.Clone(),
            Choices     = from.Choices.Select(c => new PackChoice { Name = c.Name, Description = c.Description, OnByDefault = c.OnByDefault, Parts = c.Parts }).ToList(),
            Priority    = from.Priority,
            Page        = from.Page,
            Options     = from.Options.Select(o => new PackOption
            {
                Name = o.Name, Description = o.Description, OnByDefault = o.OnByDefault, Priority = o.Priority, Extras = o.Extras.Clone(),
            }).ToList(),
        };
        Groups.Insert(at, made);
        for (int i = 0; i < from.Options.Count; i++)
            CopyChanges(PackPlace.Of(from.Id, from.Options[i].Id), PackPlace.Of(made.Id, made.Options[i].Id));
        MarkDirty();
        Focus(Target.ForPackGroup(made.Id));
        Notify($"{verb} the group {made.Name}.{Stayed(from.Options.Select(o => PackPlace.Of(from.Id, o.Id)))}", Severity.Info);
    }

    private void AddCopy(PackGroup from, PackOption option, PackGroup into, int at, string verb)
    {
        var copy = new PackOption
        {
            Name = ModPaste.UniqueName(into.Options.Select(o => o.Name), option.Name), Description = option.Description, Priority = option.Priority,
            Extras = option.Extras.Clone(),
        };
        into.Options.Insert(at, copy);
        CopyChanges(PackPlace.Of(from.Id, option.Id), PackPlace.Of(into.Id, copy.Id));
        MarkDirty();
        Focus(Target.ForPackOption(PackPlace.Of(into.Id, copy.Id)));
        Notify($"{verb} {copy.Name}{(into == from ? "" : $" into {into.Name}")}.{Stayed([PackPlace.Of(from.Id, option.Id)])}", Severity.Info);
    }

    /// <summary>The items a copy left where they are (an item goes into one place), as the end of the status line; "" for none.</summary>
    private string Stayed(IEnumerable<string> places)
    {
        var from = places.ToHashSet();
        var names = Items.Where(i => from.Contains(PlaceOf(i))).Select(i => i.Subject.DisplayName).ToList();
        return names.Count switch
        {
            0 => string.Empty,
            1 => $" {names[0]} stays in the original.",
            _ => $" {names[0]} and {names.Count - 1} more stay in the original.",
        };
    }
}
