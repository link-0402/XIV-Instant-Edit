using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Penumbra.Api.Enums;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Reloads a mod in Penumbra around a Penumbra 1.7.2.1 crash: a reload that leaves the mod with fewer
/// option groups throws while any collection has its own settings for it, and drops the mod from every
/// collection cache (vault: Penumbra IPC). When the folder has fewer groups than Penumbra has loaded, or a
/// plain reload throws, each collection's own settings are noted and set aside (inherit), the mod is
/// reloaded, and the settings are put back by group and option name. Penumbra keeps picks by position, so a
/// reload whose files moved a group or option puts the picks back by name too. Penumbra answers Success also when it
/// refused the mod's meta.json and took the mod off its list: that throws here. Run on the framework thread.
/// </summary>
internal static class GroupShrinkReload
{
    internal sealed record OwnSettings(Guid Collection, bool Enabled, int Priority, IReadOnlyDictionary<string, List<string>> Picks);

    /// <summary> The Penumbra calls the reload needs; a seam so the regression suite can stand in for Penumbra. </summary>
    internal interface IPenumbra
    {
        PenumbraApiEc Reload(string modDirectory);
        /// <summary> The mod's folder on disk; null when Penumbra's mod directory is unknown. </summary>
        string? FolderOf(string modDirectory);
        /// <summary> The mod's groups as Penumbra has them loaded, in its order, with their option names; null when Penumbra doesn't know the mod. </summary>
        IReadOnlyDictionary<string, string[]>? LoadedGroups(string modDirectory);
        /// <summary> The names of the mod's single-select groups as Penumbra has them loaded. </summary>
        IReadOnlySet<string> SingleGroups(string modDirectory);
        IEnumerable<Guid> Collections();
        /// <summary> The collection's own settings for the mod; null when it inherits them or has none. </summary>
        OwnSettings? Own(Guid collection, string modDirectory);
        PenumbraApiEc Inherit(Guid collection, string modDirectory, bool inherit);
        PenumbraApiEc SetEnabled(Guid collection, string modDirectory, bool enabled);
        PenumbraApiEc SetPriority(Guid collection, string modDirectory, int priority);
        PenumbraApiEc SetPicks(Guid collection, string modDirectory, string group, IReadOnlyList<string> options);
    }

    /// <summary>
    /// Reloads the mod; throws what Penumbra throws, after putting any set-aside settings back. Where the files put a group or
    /// option at another place than Penumbra has it, each collection's picks are kept by name (<see cref="RunKeepingPicks"/>).
    /// </summary>
    internal static PenumbraApiEc Run(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
        => Kept(penumbra, modDirectory, () => RunCore(penumbra, modDirectory, warn, error));

    /// <summary> Runs a reload; throws when Penumbra knew the mod before it, says it went well and doesn't know the mod any more, though its files are there. </summary>
    private static PenumbraApiEc Kept(IPenumbra penumbra, string modDirectory, Func<PenumbraApiEc> reload)
    {
        var known = penumbra.LoadedGroups(modDirectory) is not null;
        var result = reload();
        if (known && result is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged && penumbra.LoadedGroups(modDirectory) is null
            && penumbra.FolderOf(modDirectory) is { } folder && File.Exists(Path.Combine(folder, "meta.json")))
            throw new InvalidDataException("Penumbra could not read the mod and took it off its list. Its log says why.");
        return result;
    }

    private static PenumbraApiEc RunCore(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
    {
        var folder = penumbra.FolderOf(modDirectory);
        var loaded = penumbra.LoadedGroups(modDirectory);
        var (onDisk, groups) = folder is null ? (null, null) : GroupsOnDisk(folder);
        if (!(loaded is { Count: var before } && onDisk is { } after && after < before))
        {
            if (loaded is not null && groups is not null && Moved(loaded, groups))
                return KeepingPicks(penumbra, modDirectory, warn, error);
            try
            {
                return penumbra.Reload(modDirectory);
            }
            catch (Exception e)
            {
                // An earlier reload already lowered the count: Penumbra throws on every reload until the settings are fixed.
                var stuck = Note(penumbra, modDirectory);
                if (stuck.Count == 0)
                    throw;
                warn($"Penumbra failed to reload {modDirectory} ({e.Message}); reloading it with the settings of {stuck.Count} collection(s) set aside. Picks go back by name as Penumbra reads them now.");
                return ReloadAside(penumbra, modDirectory, stuck, error);
            }
        }

        var saved = Note(penumbra, modDirectory);
        return saved.Count == 0 ? penumbra.Reload(modDirectory) : ReloadAside(penumbra, modDirectory, saved, error);
    }

    /// <summary>
    /// Reloads a mod whose groups or options changed order. Penumbra keeps each collection's picks by position, so a
    /// plain reload would leave other options picked: each collection's own picks are noted first and put back by
    /// group and option name after it. A group whose options all stayed in place is left alone, as Penumbra keeps those
    /// picks itself, also between two options of one name. Throws what Penumbra throws, as <see cref="Run"/> does.
    /// </summary>
    internal static PenumbraApiEc RunKeepingPicks(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
        => Kept(penumbra, modDirectory, () => KeepingPicks(penumbra, modDirectory, warn, error));

    private static PenumbraApiEc KeepingPicks(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
    {
        var saved = Note(penumbra, modDirectory);
        var before = saved.Count == 0 ? null : penumbra.LoadedGroups(modDirectory);
        var singleBefore = saved.Count == 0 ? null : penumbra.SingleGroups(modDirectory);
        PenumbraApiEc result;
        try
        {
            result = penumbra.Reload(modDirectory);
        }
        catch (Exception e)
        {
            if (saved.Count == 0)
                throw;
            warn($"Penumbra failed to reload {modDirectory} ({e.Message}); reloading it with the settings of {saved.Count} collection(s) set aside. Picks go back by name.");
            return ReloadAside(penumbra, modDirectory, saved, error);
        }

        if (saved.Count == 0)
            return result;
        var (groups, single) = Reloaded(penumbra, modDirectory);
        var fresh = FreshDefaults(penumbra, modDirectory, before?.Keys.ToList(), groups);
        foreach (var settings in saved)
        {
            var picks = new Dictionary<string, List<string>>();
            foreach (var (group, names) in settings.Picks)
                if (before is null || groups is null || !before.TryGetValue(group, out var was) || !groups.TryGetValue(group, out var now))
                    picks[group] = names;
                else if (PlaceOf(before, group) != PlaceOf(groups, group) || !now.Take(was.Length).SequenceEqual(was)
                         || singleBefore!.Contains(group) != single.Contains(group))
                    picks[group] = names.Select(name => NameNow(name, was, now)).ToList();
            foreach (var (group, names) in fresh)
                picks[group] = names;
            if (Succeeded(() => SetPicks(penumbra, modDirectory, settings with { Picks = picks }, groups, single, clear: true)))
                continue;
            error($"Could not put back the picks of {modDirectory} in collection {settings.Collection}: "
                  + string.Join("; ", settings.Picks.Select(pair => $"{pair.Key} = {string.Join(", ", pair.Value)}")) + ".");
        }
        return result;
    }

    /// <summary>
    /// Turns options a reload brought into a group on, in every collection with its own settings for the mod: Penumbra keeps an option
    /// that is new to a group off there, so its parts would be gone. Every other pick stays.
    /// </summary>
    internal static void TurnOn(IPenumbra penumbra, string modDirectory, IReadOnlyList<(string Group, string Option)> options)
    {
        foreach (var collection in penumbra.Collections())
            foreach (var group in options.GroupBy(option => option.Group, option => option.Option))
                if (penumbra.Own(collection, modDirectory) is { } own && own.Picks.TryGetValue(group.Key, out var picks) && group.Except(picks).Any())
                    penumbra.SetPicks(collection, modDirectory, group.Key, [.. picks.Union(group)]);
    }

    private static int PlaceOf(IReadOnlyDictionary<string, string[]> groups, string name)
        => groups.Keys.ToList().IndexOf(name);

    /// <summary> An option's name after the reload: one that is gone, with an option new to the group in its place, was renamed. </summary>
    private static string NameNow(string name, string[] was, string[] now)
        => !now.Contains(name) && Array.IndexOf(was, name) is >= 0 and var at && at < now.Length && !was.Contains(now[at]) ? now[at] : name;

    /// <summary> The number of option groups in a mod folder: meta.json's Groups (Penumbra 1.7), else its group_*.json files; null when unreadable. </summary>
    internal static int? GroupCountOnDisk(string folder)
        => GroupsOnDisk(folder).Count;

    /// <summary> <see cref="GroupCountOnDisk"/>, with meta.json's Groups; null groups when it has none. </summary>
    private static (int? Count, JsonArray? Groups) GroupsOnDisk(string folder)
    {
        try
        {
            var meta = Path.Combine(folder, "meta.json");
            if (File.Exists(meta) && JsonNode.Parse(File.ReadAllText(meta)) is JsonObject root && root["Groups"] is JsonArray groups)
                return (groups.Count, groups);
            return (Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "group_*.json").Count() : null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Whether a group Penumbra has loaded, or an option of one, is at another place in the files. A combining group that lost
    /// options counts too: Penumbra cuts its pick to the highest combination left, which turns on options nobody picked.
    /// </summary>
    private static bool Moved(IReadOnlyDictionary<string, string[]> loaded, JsonArray onDisk)
    {
        var names = loaded.Keys.ToList();
        for (var index = 0; index < onDisk.Count; index++)
        {
            if (onDisk[index] is not JsonObject group || ModJson.JsonString(group["Name"]) is not { } name || !loaded.TryGetValue(name, out var options))
                continue;
            if (names.IndexOf(name) != index)
                return true;
            var now = (group["Options"] as JsonArray ?? []).OfType<JsonObject>().Select(option => ModJson.JsonString(option["Name"]) ?? "").ToList();
            if (options.Any(option => now.IndexOf(option) is >= 0 and var at && at != Array.IndexOf(options, option)))
                return true;
            if (now.Count < options.Length && "Combining".Equals(ModJson.JsonString(group["Type"]), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The default picks of the groups new to the mod at a place where one of its other groups was: a collection reads that
    /// group's setting there otherwise. A group whose place held one the mod no longer has may be that one renamed, so it's left.
    /// </summary>
    private static Dictionary<string, List<string>> FreshDefaults(IPenumbra penumbra, string modDirectory, List<string>? before,
        IReadOnlyDictionary<string, string[]>? groups)
    {
        if (before is null || groups is null)
            return [];
        var fresh = groups.Keys.Zip(before).Where(place => !before.Contains(place.First) && groups.ContainsKey(place.Second))
            .Select(place => place.First).ToList();
        if (fresh.Count == 0 || penumbra.FolderOf(modDirectory) is not { } folder)
            return [];
        try
        {
            var defaults = ModOptionGroups.Selection(folder, null);
            return fresh.Where(defaults.ContainsKey).ToDictionary(name => name, name => defaults[name].ToList());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return [];
        }
    }

    private static List<OwnSettings> Note(IPenumbra penumbra, string modDirectory)
        => penumbra.Collections().Select(collection => penumbra.Own(collection, modDirectory)).OfType<OwnSettings>().ToList();

    /// <summary> The mod's groups after a reload; null where Penumbra can't say, so noted picks count as not put back. </summary>
    private static (IReadOnlyDictionary<string, string[]>? Groups, IReadOnlySet<string> Single) Reloaded(IPenumbra penumbra, string modDirectory)
    {
        try
        {
            return (penumbra.LoadedGroups(modDirectory), penumbra.SingleGroups(modDirectory));
        }
        catch (Exception)
        {
            return (null, new HashSet<string>());
        }
    }

    /// <summary> Whether every call of one collection went through; one that throws must not keep the next collection's settings from going back. </summary>
    private static bool Succeeded(Func<IEnumerable<PenumbraApiEc>> calls)
    {
        try
        {
            return calls().All(code => code is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static PenumbraApiEc ReloadAside(IPenumbra penumbra, string modDirectory, List<OwnSettings> saved, Action<string> error)
    {
        var aside = new List<OwnSettings>();
        Exception? thrown = null;
        var result = PenumbraApiEc.UnknownError;
        try
        {
            foreach (var settings in saved)
            {
                // Listed first: a call that throws may have cleared the settings already.
                aside.Add(settings);
                penumbra.Inherit(settings.Collection, modDirectory, true);
            }
            result = penumbra.Reload(modDirectory);
        }
        catch (Exception e)
        {
            thrown = e;
        }

        var (groups, single) = Reloaded(penumbra, modDirectory);
        var lost = aside.Where(settings => !Succeeded(() => Restore(penumbra, modDirectory, settings, groups, single))).ToList();
        foreach (var settings in lost)
            error($"Could not put back the settings of {modDirectory} in collection {settings.Collection}: enabled {settings.Enabled}, priority {settings.Priority}, picks "
                  + string.Join("; ", settings.Picks.Select(pair => $"{pair.Key} = {string.Join(", ", pair.Value)}")) + ".");

        if (thrown is not null)
            ExceptionDispatchInfo.Throw(thrown);
        return lost.Count > 0 && result is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged ? PenumbraApiEc.UnknownError : result;
    }

    private static List<PenumbraApiEc> Restore(IPenumbra penumbra, string modDirectory, OwnSettings settings, IReadOnlyDictionary<string, string[]>? groups,
        IReadOnlySet<string> single)
        =>
        [
            penumbra.Inherit(settings.Collection, modDirectory, false),
            penumbra.SetEnabled(settings.Collection, modDirectory, settings.Enabled),
            penumbra.SetPriority(settings.Collection, modDirectory, settings.Priority),
            .. SetPicks(penumbra, modDirectory, settings, groups, single),
        ];

    /// <summary>
    /// Sets a collection's noted picks again, by group and option name, in the groups the mod still has. A single-select
    /// group (<paramref name="single"/>; one just switched from multi-select) gets the first of them in its option order.
    /// With <paramref name="clear"/>, a multi-select group that lost every noted pick gets none, as its setting still
    /// holds their old places.
    /// </summary>
    private static List<PenumbraApiEc> SetPicks(IPenumbra penumbra, string modDirectory, OwnSettings settings, IReadOnlyDictionary<string, string[]>? groups,
        IReadOnlySet<string> single, bool clear = false)
    {
        if (groups is null)
            return settings.Picks.Count > 0 ? [PenumbraApiEc.ModMissing] : [];
        var codes = new List<PenumbraApiEc>();
        foreach (var (group, picks) in settings.Picks)
        {
            if (!groups.TryGetValue(group, out var options))
                continue;
            // One unknown name makes Penumbra skip the whole group, so keep only options the group still has.
            var kept = picks.Where(options.Contains).ToList();
            if (picks.Count > 0 && kept.Count == 0 && !(clear && !single.Contains(group)))
                continue;
            if (single.Contains(group))
            {
                // Penumbra takes a single-select group's last name and refuses none; with none it stays on its first option.
                if (kept.Count == 0)
                    continue;
                kept = [options.First(kept.Contains)];
            }
            codes.Add(penumbra.SetPicks(settings.Collection, modDirectory, group, kept));
        }
        return codes;
    }
}
