using InstantEdit.Models;
using Penumbra.Api.Enums;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// How a save into an option turns that option on in its actor's collection, from what the collection has now, and how
/// undo takes back what it set. Penumbra's calls come in as delegates: <see cref="AnimationModService"/> passes the IPC.
/// </summary>
internal static class OptionActivation
{
    /// <summary>
    /// What to set: the mod turned on where it is off; raised to <paramref name="priorityAbove"/> (one above the highest mod
    /// that would win the option's paths) only when that is higher than now; the group's options with <paramref name="option"/>
    /// added where the mod plays (on and not outranked, inherited included), else only <paramref name="option"/>. A
    /// <paramref name="single"/>-select group picks only <paramref name="option"/>. Picks inherited from a parent collection leave out
    /// <paramref name="elsewhere"/>: the options a Save every actor batch turned on for its actors in other collections.
    /// </summary>
    internal static (bool Enable, int? Priority, IReadOnlyList<string> Options) Plan(CollectionBefore now, string option, int? priorityAbove, bool single = false,
        IReadOnlyCollection<string>? elsewhere = null)
    {
        var raise = priorityAbove > now.Priority ? priorityAbove : null;
        var played = now.Enabled && raise == null;
        IReadOnlyList<string> picks = now.Inherited && elsewhere is { Count: > 0 }
            ? [.. now.GroupOptions.Where(picked => !elsewhere.Contains(picked, StringComparer.OrdinalIgnoreCase))]
            : now.GroupOptions;
        IReadOnlyList<string> options = !played || single ? [option]
            : picks.Contains(option, StringComparer.OrdinalIgnoreCase) ? picks
            : [.. picks, option];
        return (!now.Enabled, raise, options);
    }

    /// <summary>A new mod's own option: priority and the mod on are set as for any new mod, then only this option is picked.</summary>
    internal static CollectionChange OwnOption(string option) => new(false, null, [option]);

    /// <summary>
    /// Every game path a save's option maps, an alias's too (activation resolves those), once each; not the race copies nor the
    /// library files copied in (<see cref="AnimationFileChange.SharedDependency"/>), which another mod may outrank (Penumbra's
    /// decision, as activation's check says).
    /// </summary>
    internal static IReadOnlySet<string> GamePaths(IEnumerable<AnimationFileChange> files) =>
        OptionPaths(files.Select(file => (file.GamePath, file.RaceCopy || file.SharedDependency)));

    /// <summary>
    /// <see cref="GamePaths"/> for files by game path and whether each is left out (a race copy): before a save, what Save every actor's note reads
    /// (see <see cref="Ui.Timeline.SaveFooter.BatchPaths"/>).
    /// </summary>
    internal static IReadOnlySet<string> OptionPaths(IEnumerable<(string GamePath, bool RaceCopy)> files) =>
        files.Where(file => !file.RaceCopy).Select(file => PathRules.NormalizeGamePath(file.GamePath).ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Sets <paramref name="set"/>: the group's options first (an inherited mod gets its own settings there), then the
    /// priority, then the mod on, so it only plays once set up. When one of them fails, <paramref name="inherit"/> (for a mod
    /// that was inherited) makes it inherited again.
    /// </summary>
    internal static void Apply(CollectionChange set, Func<IReadOnlyList<string>, PenumbraApiEc> options, Func<int, PenumbraApiEc> priority,
        Func<bool, PenumbraApiEc> enabled, Func<PenumbraApiEc>? inherit = null)
    {
        try
        {
            Require(options(set.Options), "Penumbra could not turn on the option");
            if (set.Priority is { } raised)
                Require(priority(raised), "Penumbra could not raise the mod");
            if (set.Enable)
                Require(enabled(true), "Penumbra could not turn on the mod");
        }
        catch when (inherit != null)
        {
            inherit();
            throw;
        }
    }

    private static void Require(PenumbraApiEc result, string failed)
    {
        if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            throw new IOException($"{failed} ({result}).");
    }

    /// <summary>
    /// Takes back what <paramref name="set"/> changed, from the settings the collection has <paramref name="now"/> (null: none
    /// there any more), leaving what other saves or the user changed since: the group's picks back to those from before the save
    /// while they are still the ones it set (a save into a mod that was off or outranked set only its option), else only the option
    /// out of the group's current list; the mod off only when this save turned it on, the priority back only while it is still the one
    /// this save raised it to. A mod that was inherited or never set goes back to that only while it is still exactly as this save set
    /// it; changed since, it gets the same steps as any other. Nothing where it is inherited again already, or where the collection, the
    /// mod or the group is gone. <paramref name="inGroup"/> is the group's options as the mod has them now: an earlier pick gone from it
    /// since is left out of the picks put back. An option the mod had before the save (<paramref name="existed"/>) stays picked where it was
    /// picked before; a <paramref name="single"/>-select group gets its earlier pick back only while the save's pick is still the one there.
    /// </summary>
    internal static void Restore(CollectionBefore before, CollectionChange set, string group, string option, CollectionBefore? now,
        IReadOnlyCollection<string> inGroup, Func<IReadOnlyList<string>, PenumbraApiEc> options, Func<int, PenumbraApiEc> priority,
        Func<bool, PenumbraApiEc> enabled, Func<PenumbraApiEc> inherit, Action<string> warn, bool existed = false, bool single = false)
    {
        if (now is null || now.Inherited)
            return;
        if (before.Inherited && AsSet(now, before, set))
        {
            PutBack(inherit(), group, warn);
            return;
        }
        var wasPicked = existed && before.GroupOptions.Contains(option, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> Without(IEnumerable<string> picks, string option) =>
            [.. picks.Where(picked => wasPicked || !string.Equals(picked, option, StringComparison.OrdinalIgnoreCase))];
        if (SamePicks(now.GroupOptions, set.Options))
        {
            // An earlier pick gone from the group since (Penumbra then writes nothing): the others still go back, and the option comes out.
            // A single-select group never goes without a pick.
            var back = Without(before.GroupOptions, option);
            if (!single || back.Count > 0)
            {
                var result = options(back);
                PutBack(result == PenumbraApiEc.OptionMissing && !single
                    ? options(Without(before.GroupOptions.Where(picked => inGroup.Contains(picked, StringComparer.OrdinalIgnoreCase)), option))
                    : result, group, warn);
            }
        }
        else if (!single && !wasPicked && now.GroupOptions.Contains(option, StringComparer.OrdinalIgnoreCase))
            PutBack(options(Without(now.GroupOptions, option)), group, warn);
        // Each compares with what the save set, so they run for a mod that was inherited and changed since too.
        if (set.Priority is { } raised && now.Priority == raised)
            PutBack(priority(before.Priority), group, warn);
        if (set.Enable && now.Enabled)
            PutBack(enabled(false), group, warn);
    }

    /// <summary>
    /// Whether the mod's settings are still exactly what the save left: its on state, priority and every group's picks (as
    /// another save into another group of the mod may have changed them), groups whose names differ only in case each on their own.
    /// Not when the save's picks weren't read.
    /// </summary>
    private static bool AsSet(CollectionBefore now, CollectionBefore before, CollectionChange set) =>
        now.Enabled == (before.Enabled || set.Enable) && now.Priority == (set.Priority ?? before.Priority) &&
        set.Groups is { } left && now.Groups is { } groups &&
        left.Keys.Concat(groups.Keys).Distinct(StringComparer.Ordinal).All(group => SamePicks(Picks(left, group), Picks(groups, group)));

    private static IReadOnlyList<string> Picks(IReadOnlyDictionary<string, IReadOnlyList<string>> groups, string group) =>
        groups.FirstOrDefault(pair => string.Equals(pair.Key, group, StringComparison.Ordinal)).Value ?? [];

    private static bool SamePicks(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Count == b.Count && a.All(picked => b.Contains(picked, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a save's option goes above every enabled mod: only for the meta manipulations the edit adds itself (a placed
    /// prop's attach overrides), which aren't compared with other mods'. The collection's own, copied into the option, are
    /// already in effect there, so they don't count.
    /// </summary>
    internal static bool RaisesAboveEvery(AnimationEditJournal journal) => journal.Manipulations?.Added is { Count: > 0 };

    private static void PutBack(PenumbraApiEc result, string group, Action<string> warn)
    {
        if (result == PenumbraApiEc.OptionMissing)
            warn($"An option in {group} is missing, so its selections were left unchanged.");
        else if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged or PenumbraApiEc.CollectionMissing or PenumbraApiEc.ModMissing
                 or PenumbraApiEc.OptionGroupMissing))
            throw new IOException($"Penumbra could not restore the mod's settings ({result}).");
    }
}
