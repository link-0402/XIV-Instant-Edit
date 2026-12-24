using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// A group of options in the mod Build mode makes, laid out the way Penumbra shows it: the player
/// picks one of its options (or, for a multi-select group, any number). Its id and its options' ids
/// stay the same from build to build, so Penumbra keeps what the player picked.
/// </summary>
[Serializable]
public class PackGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Group";
    public string Description { get; set; } = string.Empty;

    /// <summary>Whether any number of its options can be picked at once (Penumbra's Multi); otherwise exactly one is (Single).</summary>
    public bool Multi { get; set; }

    /// <summary>
    /// Whether players tick any of <see cref="Choices"/> and each combination of them has files of its own (Penumbra's Combining).
    /// <see cref="Options"/> are then the combinations, one for each: bit n of an option's index is choice n.
    /// </summary>
    public bool Combining { get; set; }

    /// <summary>Set for a group whose <see cref="Choices"/> switch parts of one item (Penumbra's Imc). It carries no files, so it has no <see cref="Options"/>.</summary>
    public PackImc? Imc { get; set; }

    /// <summary>What players tick in a combining or IMC group; empty in any other.</summary>
    public List<PackChoice> Choices { get; set; } = new();

    /// <summary>Whether players pick from <see cref="Choices"/>, not from <see cref="Options"/>.</summary>
    [Newtonsoft.Json.JsonIgnore]
    public bool HasChoices => Combining || Imc != null;

    /// <summary>Penumbra's group priority: of two groups that change one file, the higher wins (the later group at a tie).</summary>
    public int Priority { get; set; }

    /// <summary>The page Penumbra lists the group on, from 0.</summary>
    public int Page { get; set; }

    public List<PackOption> Options { get; set; } = new();

    /// <summary>Names of variant files whose option was taken out: they stay out of the mod rather than getting a new one.</summary>
    public List<string> LeftOut { get; set; } = new();

    public PackOption? Find(Guid option) => Options.FirstOrDefault(o => o.Id == option);

    public bool IsLeftOut(string key) => LeftOut.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether an option is on before the player picks: in a Single group the first one marked, else the first option.</summary>
    public bool StartsOn(PackOption option)
        => Combining ? Options.IndexOf(option) == DefaultSettings()
         : Multi ? option.OnByDefault : ReferenceEquals(option, Options.FirstOrDefault(o => o.OnByDefault) ?? Options.FirstOrDefault());

    /// <summary>The default picks as meta.json has them: a Single group's option index, one bit per option of a Multi group or per choice.</summary>
    public long DefaultSettings()
    {
        if (HasChoices)
            return Choices.Select((choice, i) => choice.OnByDefault ? 1L << i : 0).Sum();
        if (!Multi)
            return Math.Max(0, Options.FindIndex(o => o.OnByDefault));
        long settings = 0;
        for (int i = 0; i < Options.Count && i < 63; i++)
            if (Options[i].OnByDefault)
                settings |= 1L << i;
        return settings;
    }

    /// <summary>Names each combination after the choices in it.</summary>
    public void NameCombinations()
    {
        for (int i = 0; i < Options.Count; i++)
            Options[i].Name = i == 0 ? "(none)" : string.Join(" + ", Choices.Where((_, bit) => (i >> bit & 1) != 0).Select(c => c.Name));
    }

    public PackGroup Clone() => new()
    {
        Combining   = Combining,
        Imc         = Imc?.Clone(),
        Choices     = Choices.Select(c => c.Clone()).ToList(),
        Id          = Id,
        Name        = Name,
        Description = Description,
        Multi       = Multi,
        Priority    = Priority,
        Page        = Page,
        Options     = Options.Select(o => o.Clone()).ToList(),
        LeftOut     = LeftOut.ToList(),
    };
}

/// <summary>The item an IMC group is about.</summary>
[Serializable]
public class PackImc
{
    /// <summary>The item and its own values, as the IMC manipulation meta.json has.</summary>
    public string Item { get; set; } = string.Empty;

    /// <summary>Whether it changes every variant of the item, not only the one picked.</summary>
    public bool AllVariants { get; set; } = true;

    /// <summary>Whether each variant keeps its own material and effects.</summary>
    public bool OnlyAttributes { get; set; } = true;

    public PackImc Clone() => new() { Item = Item, AllVariants = AllVariants, OnlyAttributes = OnlyAttributes };
}

/// <summary>One thing players tick in a combining or IMC <see cref="PackGroup"/>.</summary>
[Serializable]
public class PackChoice
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Option";
    public string Description { get; set; } = string.Empty;
    public bool OnByDefault { get; set; }

    /// <summary>In an IMC group: the parts it switches, bit 0 being A.</summary>
    public int Parts { get; set; }

    public PackChoice Clone() => new() { Id = Id, Name = Name, Description = Description, OnByDefault = OnByDefault, Parts = Parts };
}

/// <summary>One option of a <see cref="PackGroup"/>: what goes into it is set on the items and files themselves.</summary>
[Serializable]
public class PackOption
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Option";
    public string Description { get; set; } = string.Empty;

    /// <summary>Whether it is on before the player picks (see <see cref="PackGroup.StartsOn"/>).</summary>
    public bool OnByDefault { get; set; }

    /// <summary>In a Multi group: of two options that change one file, the higher wins (the earlier option at a tie).</summary>
    public int Priority { get; set; }

    /// <summary>
    /// For an option made from variants: the file name (without extension) it was made for. A variant
    /// file of that name goes into it, from every variant slot of the group, however the option is
    /// renamed. Empty for an option made by hand.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Names of variant files of other options moved into this one (see <c>PortSession.Move</c>): a
    /// variant file named so goes into it too, as one named <see cref="Key"/> does.
    /// </summary>
    public List<string> AlsoKeys { get; set; } = new();

    /// <summary>What it carries beside items: loose files, file swaps and metadata entries.</summary>
    public PackExtras Extras { get; set; } = new();

    /// <summary>Whether a variant file named <paramref name="key"/> goes into it by name (its own or one moved in).</summary>
    public bool Takes(string key)
        => key.Length > 0 && (string.Equals(Key, key, StringComparison.OrdinalIgnoreCase) || AlsoKeys.Contains(key, StringComparer.OrdinalIgnoreCase));

    public PackOption Clone() => new()
    {
        Id = Id, Name = Name, Description = Description, OnByDefault = OnByDefault, Priority = Priority, Key = Key, AlsoKeys = AlsoKeys.ToList(),
        Extras = Extras.Clone(),
    };
}

/// <summary>
/// Where something of the modpack goes in the built mod, as it is saved: null to go wherever what it
/// belongs to goes (a texture with its material, a material or a model with its item), "" for the
/// mod's default files, else "group id/option id".
/// </summary>
public static class PackPlace
{
    public const string Default = "";

    public static string Of(Guid group, Guid option) => $"{group:D}/{option:D}";

    public static bool TryParse(string? place, out Guid group, out Guid option)
    {
        group = option = Guid.Empty;
        if (string.IsNullOrEmpty(place))
            return false;
        int slash = place.IndexOf('/');
        return slash > 0 && Guid.TryParse(place.AsSpan(0, slash), out group) && Guid.TryParse(place.AsSpan(slash + 1), out option);
    }
}
