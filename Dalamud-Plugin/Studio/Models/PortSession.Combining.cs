using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// Combining and IMC groups of the modpack. In a combining group the player ticks any of its choices, and each combination of
/// them is an option of its own here (see <see cref="PackGroup.Combining"/>). The combinations follow the choices; they are
/// never added, taken out, renamed or moved by themselves. In an IMC group each choice switches parts of one item.
/// </summary>
internal sealed partial class PortSession
{
    /// <summary>What an edit of a combination by itself is refused with.</summary>
    public const string FixedCombination = "Combinations follow the group's options.";

    /// <summary>What putting anything into an IMC group is refused with.</summary>
    public const string NoFiles = "This group switches parts and carries no files.";

    /// <summary>How many choices a combining group can have: each one doubles its combinations.</summary>
    public static int MaxChoices => PenumbraModMeta.MaxChoices(ModGroupType.Combining);

    /// <summary>Whether an option is a combination of a combining group.</summary>
    private bool IsCombination(PackOption option) => Groups.Exists(g => g.Combining && g.Options.Contains(option));

    /// <summary>Why an option can't be added to a group, or null when one can.</summary>
    public static string? WhyNoNewOption(PackGroup group)
        => group.Combining && group.Choices.Count >= MaxChoices ? $"A combining group can have at most {MaxChoices} options."
         : group.Imc != null && group.Choices.Count >= PenumbraModMeta.MaxChoices(ModGroupType.Imc) ? $"An IMC group can have at most {PenumbraModMeta.MaxChoices(ModGroupType.Imc)} options."
         : group.Multi && group.Options.Count >= MaxMultiOptions ? $"A multi-select group can have at most {MaxMultiOptions} options."
         : null;

    /// <summary>The names the player picks from: the choices of a group that has them, else the options.</summary>
    public static IEnumerable<string> PickNames(PackGroup group) => group.HasChoices ? group.Choices.Select(c => c.Name) : group.Options.Select(o => o.Name);

    public PackGroup AddCombiningGroup(string name)
    {
        var group = new PackGroup { Name = name.Trim(), Combining = true, Options = [new PackOption()] };
        group.NameCombinations();
        Groups.Add(group);
        MarkDirty();
        return group;
    }

    /// <summary>Adds a group whose choices switch parts of the item <paramref name="imc"/>, an IMC manipulation as meta.json has one, is about.</summary>
    public PackGroup AddImcGroup(string name, JObject imc)
    {
        var group = new PackGroup { Name = name.Trim(), Imc = new PackImc { Item = imc.ToString(Formatting.None) } };
        Groups.Add(group);
        MarkDirty();
        return group;
    }

    /// <summary>The item an IMC group is about, as an IMC manipulation; null for another kind of group, or one that can't be read.</summary>
    public static JObject? ImcOf(PackGroup group)
    {
        try { return group.Imc is { } imc ? JObject.Parse(imc.Item) : null; }
        catch (JsonException) { return null; }
    }

    public void SetImc(PackGroup group, JObject item, bool allVariants, bool onlyAttributes)
    {
        if (group.Imc == null)
            return;
        group.Imc = new PackImc { Item = item.ToString(Formatting.None), AllVariants = allVariants, OnlyAttributes = onlyAttributes };
        MarkDirty();
    }

    /// <summary>The parts the group's other choices switch: Penumbra drops an option that has one of another's.</summary>
    public static int OtherParts(PackGroup group, PackChoice choice) => group.Choices.Where(c => c != choice).Aggregate(0, (all, c) => all | c.Parts);

    /// <summary>Sets the parts a choice of an IMC group switches; refused (false) when another choice has one of them.</summary>
    public bool SetParts(PackGroup group, PackChoice choice, int parts)
    {
        if (group.Imc == null || choice.Parts == parts || (parts & OtherParts(group, choice)) != 0)
            return false;
        choice.Parts = parts;
        MarkDirty();
        return true;
    }

    /// <summary>
    /// Adds a choice to a combining or IMC group, or null when it is full. Each combination with it starts with what the same one without
    /// it changes and carries, so ticking it changes nothing until its own files are set. What was put into a combination whole stays there alone, which the
    /// status says.
    /// </summary>
    public PackChoice? AddChoice(PackGroup group, string name)
    {
        if (!group.HasChoices || WhyNoNewOption(group) != null)
            return null;
        var places = group.Options.Select(o => PackPlace.Of(group.Id, o.Id)).ToHashSet();
        var whole = Items.Where(i => places.Contains(PlaceOf(i)) || i.Models.Exists(m => !IsCopy(i, m) && places.Contains(PlaceOf(i, m)))
                                     || i.Materials.Exists(m => !IsCopy(i, m) && places.Contains(PlaceOf(i, m)))).ToList();
        var choice = new PackChoice { Name = name.Trim() };
        group.Choices.Add(choice);
        foreach (var without in group.Options.ToList())
        {
            var with = new PackOption { Extras = without.Extras.Clone() };
            group.Options.Add(with);
            CopyChanges(PackPlace.Of(group.Id, without.Id), PackPlace.Of(group.Id, with.Id));
        }
        group.NameCombinations();
        MarkDirty();
        if (whole.Count > 0)
            Notify($"{(whole.Count == 1 ? $"{whole[0].Subject.DisplayName} is" : $"{whole.Count} items are")} not in the combinations with {choice.Name}.", Severity.Warning);
        return choice;
    }

    /// <summary>Takes a choice out of its group, with every combination it is in; what was put into those goes back as <see cref="RemoveOption"/> says.</summary>
    public void RemoveChoice(PackGroup group, PackChoice choice)
    {
        int bit = group.Choices.IndexOf(choice);
        if (bit < 0)
            return;
        var gone = group.Options.Where((_, combination) => (combination >> bit & 1) != 0).Select(o => o.Id).ToHashSet();
        group.Choices.RemoveAt(bit);
        group.Options.RemoveAll(o => gone.Contains(o.Id));
        group.NameCombinations();
        Forget(p => PackPlace.TryParse(p, out var g, out var o) && g == group.Id && gone.Contains(o));
        if (Selection is { Kind: TargetKind.Option } s && PackPlace.TryParse(s.Option, out var at, out var picked) && at == group.Id && gone.Contains(picked))
            Selection = Target.ForPackGroup(group.Id);
        MarkDirty();
    }

    /// <summary>Moves a choice any number of places in its group; its combinations keep what is in them.</summary>
    public void MoveChoice(PackGroup group, int index, int delta)
    {
        int to = index + delta;
        if (delta == 0 || index < 0 || index >= group.Choices.Count || to < 0 || to >= group.Choices.Count)
            return;
        var before = group.Choices.ToList();
        var choice = before[index];
        group.Choices.RemoveAt(index);
        group.Choices.Insert(to, choice);

        var bits = before.Select(c => group.Choices.IndexOf(c)).ToList();
        var moved = new PackOption[group.Options.Count];
        for (int combination = 0; combination < moved.Length; combination++)
        {
            int now = 0;
            for (int bit = 0; bit < bits.Count; bit++)
                if ((combination >> bit & 1) != 0)
                    now |= 1 << bits[bit];
            moved[now] = group.Options[combination];
        }
        group.Options.Clear();
        group.Options.AddRange(moved);
        group.NameCombinations();
        MarkDirty();
    }

    public void RenameChoice(PackGroup group, PackChoice choice, string name)
    {
        if (choice.Name == name.Trim())
            return;
        choice.Name = name.Trim();
        group.NameCombinations();
        MarkDirty();
    }

    public void SetChoiceDescription(PackChoice choice, string description)
    {
        choice.Description = description;
        MarkDirty();
    }

    /// <summary>Sets whether a choice is ticked before the player picks.</summary>
    public void SetChoiceOn(PackChoice choice, bool on)
    {
        if (choice.OnByDefault == on)
            return;
        choice.OnByDefault = on;
        MarkDirty();
    }
}
