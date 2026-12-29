using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models;

/// <summary>The models an item from the game brings into a mod window.</summary>
internal static class AddedItemModels
{
    /// <summary>
    /// The model paths to list: one per race with its own model (gear, hair), the feature's own race,
    /// or a weapon's one model, which every race shares. An animation has none, nor has a body.
    /// </summary>
    public static List<string> Paths(PortSubject subject, IEnumerable<RaceGender> nativeRaces)
    {
        if (subject is AnimationSubject || subject.MaterialsOnly)
            return new List<string>();
        IEnumerable<RaceGender> races = !subject.HasRaces ? new[] { RaceInfo.BaseFor(PlayerGender.Male) }
            : subject.MultiRace ? nativeRaces.OrderBy(r => r.RaceCode, StringComparer.Ordinal)
            : subject.BaseRace is { } race ? new[] { race }
            : Array.Empty<RaceGender>();
        return races.Select(subject.ModelGamePath).Select(PathNormalizer.GamePath).Distinct(StringComparer.Ordinal).ToList();
    }
}
