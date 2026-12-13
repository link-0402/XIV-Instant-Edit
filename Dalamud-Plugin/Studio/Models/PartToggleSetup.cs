using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// How the user set up the Parts group a build makes for a gear model's part tags (see
/// <c>PartToggleGroups</c>): its name, each part's name and whether it starts on, or no group at all.
/// Kept normalised (<see cref="Normalised"/>): null means the group as made by default, under the
/// default name, its parts named after their letters and all on.
/// </summary>
[Serializable]
public class PartToggleSetup
{
    /// <summary>No Parts group is made for the model.</summary>
    public bool LeftOut { get; set; }

    /// <summary>The group's name; empty for the default one ("&lt;item&gt; Parts").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The parts set up, by their tag's letter ("a" to "j"); a part not listed keeps its letter and starts on.</summary>
    public Dictionary<string, PartSetup> Parts { get; set; } = new();

    public PartToggleSetup Clone() => new()
    {
        LeftOut = LeftOut,
        Name    = Name,
        Parts   = Parts.ToDictionary(p => p.Key, p => p.Value.Clone()),
    };

    /// <summary>
    /// The set-up as it is kept: names trimmed, a name equal to its default emptied, parts left at their
    /// defaults dropped, the rest in letter order, and null for a set-up that is all default and not left
    /// out. Two set-ups that mean the same then read the same. <paramref name="defaultName"/> is the
    /// group's default name.
    /// </summary>
    public static PartToggleSetup? Normalised(PartToggleSetup? setup, string defaultName)
    {
        if (setup == null)
            return null;
        var name = setup.Name?.Trim() ?? string.Empty;
        if (name == defaultName.Trim())
            name = string.Empty;

        var parts = new Dictionary<string, PartSetup>();
        foreach (var (key, part) in setup.Parts.Select(p => (Key: p.Key.Trim().ToLowerInvariant(), p.Value)).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var partName = part.Name?.Trim() ?? string.Empty;
            if (partName == key.ToUpperInvariant())
                partName = string.Empty;
            if (partName.Length > 0 || part.Off)
                parts[key] = new PartSetup { Name = partName, Off = part.Off };
        }

        return !setup.LeftOut && name.Length == 0 && parts.Count == 0
            ? null
            : new PartToggleSetup { LeftOut = setup.LeftOut, Name = name, Parts = parts };
    }
}

/// <summary>One part of a Parts group as the user set it up.</summary>
[Serializable]
public class PartSetup
{
    /// <summary>The option's name; empty for the letter in upper case.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The part starts hidden.</summary>
    public bool Off { get; set; }

    public PartSetup Clone() => new() { Name = Name, Off = Off };
}
