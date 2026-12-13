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
/// with what was put into it, as a drag moves it (see <see cref="Move"/>), and a group without an option of
/// its name takes it as a new option, which a drag refuses.
/// </summary>
internal sealed partial class PortSession
{
    private const string CopyFirst    = "Copy or cut a group or an option first.";
    private const string OptionOnMod  = "An option goes into a group.";
    private const string GroupInPlace = "A group goes beside the other groups.";
    private const string EmptyCopy    = "Paste a copy onto a group. Cut an option to move what is in it.";

    private PackClip? _clip;

    /// <summary>What was last copied or cut here, while it is still in the modpack.</summary>
    public PackClip? Clip => _clip is { } clip && Clipped(clip) != null ? clip : null;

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
        _clip = new PackClip(group.Id, null, false);
        Notify($"Copied the group {group.Name}. Right-click the mod or a group to paste it.", Severity.Info);
    }

    public void CopyOption(PackGroup group, PackOption option)
    {
        _clip = new PackClip(group.Id, option.Id, false);
        Notify($"Copied {option.Name}. Right-click a group to paste it.", Severity.Info);
    }

    public void CutOption(PackGroup group, PackOption option)
    {
        _clip = new PackClip(group.Id, option.Id, true);
        Notify($"Cut {option.Name}. Right-click a group or an option to paste it.", Severity.Info);
    }

    /// <summary>What pasting onto <paramref name="target"/> does, as a menu entry.</summary>
    public string PasteLabel(PackPaste target)
    {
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
        if (Clip is not { } clip || Clipped(clip) is not { } clipped)
            return CopyFirst;
        if (clipped.Option is not { } option)
            return target.Place == null ? null : GroupInPlace;
        if (target.Place == null && target.Group == null)
            return OptionOnMod;

        var entry = new PackEntry(clipped.Group.Id, option.Id, option.Name);
        if (clip.Cut)
            return target.Place != null ? WhyNotMove(entry, new PackDrop(target.Place, null)) : WhyNotMove(entry, new PackDrop(null, target.Group), bring: true);
        if (target.Place != null)
            return EmptyCopy;
        if (FindGroup(target.Group!.Value) is not { } into)
            return GroupGone;
        return into.Multi && into.Options.Count >= MaxMultiOptions ? $"{into.Name} can't take more than {MaxMultiOptions} options." : null;
    }

    /// <summary>Pastes what was copied or cut onto <paramref name="target"/>, or says in the status why it can't.</summary>
    public void Paste(PackPaste target)
    {
        if (WhyNotPaste(target) is { } why)
        {
            Notify(why, Severity.Warning);
            return;
        }
        if (Clip is not { } clip || Clipped(clip) is not { } clipped)
            return;

        if (clipped.Option is not { } option)
        {
            var from = clipped.Group;
            var made = new PackGroup
            {
                Name        = ModPaste.UniqueName(Groups.Select(g => g.Name), from.Name),
                Description = from.Description,
                Multi       = from.Multi,
                Options     = from.Options.Select(o => new PackOption { Name = o.Name, Description = o.Description }).ToList(),
            };
            Groups.Add(made);
            for (int i = 0; i < from.Options.Count; i++)
                CopyChanges(PackPlace.Of(from.Id, from.Options[i].Id), PackPlace.Of(made.Id, made.Options[i].Id));
            MarkDirty();
            Focus(Target.ForPackGroup(made.Id));
            Notify($"Pasted the group {made.Name}.", Severity.Info);
            return;
        }

        if (clip.Cut)
        {
            _clip = null;
            var entry = new PackEntry(clipped.Group.Id, option.Id, option.Name);
            if (target.Place != null)
                Move(entry, new PackDrop(target.Place, null));
            else
                Move(entry, new PackDrop(null, target.Group), bring: true);
            return;
        }

        var into = FindGroup(target.Group!.Value)!;
        var copy = new PackOption { Name = ModPaste.UniqueName(into.Options.Select(o => o.Name), option.Name), Description = option.Description };
        into.Options.Add(copy);
        CopyChanges(PackPlace.Of(clipped.Group.Id, option.Id), PackPlace.Of(into.Id, copy.Id));
        MarkDirty();
        Focus(Target.ForPackOption(PackPlace.Of(into.Id, copy.Id)));
        Notify($"Pasted {copy.Name} into {into.Name}.", Severity.Info);
    }
}
