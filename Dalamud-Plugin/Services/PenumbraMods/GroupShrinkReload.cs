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
/// reloaded, and the settings are put back by group and option name. Run on the framework thread.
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
        /// <summary> The mod's groups as Penumbra has them loaded, with their option names; null when Penumbra doesn't know the mod. </summary>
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

    /// <summary> Reloads the mod; throws what Penumbra throws, after putting any set-aside settings back. </summary>
    internal static PenumbraApiEc Run(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
    {
        var folder = penumbra.FolderOf(modDirectory);
        var loaded = penumbra.LoadedGroups(modDirectory)?.Count;
        var onDisk = folder is null ? null : GroupCountOnDisk(folder);
        if (!(loaded is { } before && onDisk is { } after && after < before))
        {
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
    /// group and option name after it. Throws what Penumbra throws, as <see cref="Run"/> does.
    /// </summary>
    internal static PenumbraApiEc RunKeepingPicks(IPenumbra penumbra, string modDirectory, Action<string> warn, Action<string> error)
    {
        var saved = Note(penumbra, modDirectory);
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

        var groups = penumbra.LoadedGroups(modDirectory);
        var single = penumbra.SingleGroups(modDirectory);
        foreach (var settings in saved)
        {
            if (SetPicks(penumbra, modDirectory, settings, groups, single).All(code => code is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                continue;
            error($"Could not put back the picks of {modDirectory} in collection {settings.Collection}: "
                  + string.Join("; ", settings.Picks.Select(pair => $"{pair.Key} = {string.Join(", ", pair.Value)}")) + ".");
        }
        return result;
    }

    /// <summary> The number of option groups in a mod folder: meta.json's Groups (Penumbra 1.7), else its group_*.json files; null when unreadable. </summary>
    internal static int? GroupCountOnDisk(string folder)
    {
        try
        {
            var meta = Path.Combine(folder, "meta.json");
            if (File.Exists(meta) && JsonNode.Parse(File.ReadAllText(meta)) is JsonObject root && root["Groups"] is JsonArray groups)
                return groups.Count;
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "group_*.json").Count() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static List<OwnSettings> Note(IPenumbra penumbra, string modDirectory)
        => penumbra.Collections().Select(collection => penumbra.Own(collection, modDirectory)).OfType<OwnSettings>().ToList();

    private static PenumbraApiEc ReloadAside(IPenumbra penumbra, string modDirectory, List<OwnSettings> saved, Action<string> error)
    {
        foreach (var settings in saved)
            penumbra.Inherit(settings.Collection, modDirectory, true);

        Exception? thrown = null;
        var result = PenumbraApiEc.UnknownError;
        try
        {
            result = penumbra.Reload(modDirectory);
        }
        catch (Exception e)
        {
            thrown = e;
        }

        var groups = penumbra.LoadedGroups(modDirectory);
        var single = penumbra.SingleGroups(modDirectory);
        var lost = saved.Where(settings => !Restore(penumbra, modDirectory, settings, groups, single)).ToList();
        foreach (var settings in lost)
            error($"Could not put back the settings of {modDirectory} in collection {settings.Collection}: enabled {settings.Enabled}, priority {settings.Priority}, picks "
                  + string.Join("; ", settings.Picks.Select(pair => $"{pair.Key} = {string.Join(", ", pair.Value)}")) + ".");

        if (thrown is not null)
            ExceptionDispatchInfo.Throw(thrown);
        return lost.Count > 0 && result is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged ? PenumbraApiEc.UnknownError : result;
    }

    private static bool Restore(IPenumbra penumbra, string modDirectory, OwnSettings settings, IReadOnlyDictionary<string, string[]>? groups,
        IReadOnlySet<string> single)
    {
        var codes = new List<PenumbraApiEc>
        {
            penumbra.Inherit(settings.Collection, modDirectory, false),
            penumbra.SetEnabled(settings.Collection, modDirectory, settings.Enabled),
            penumbra.SetPriority(settings.Collection, modDirectory, settings.Priority),
        };
        codes.AddRange(SetPicks(penumbra, modDirectory, settings, groups, single));
        return codes.All(code => code is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged);
    }

    /// <summary>
    /// Sets a collection's noted picks again, by group and option name, in the groups the mod still has. A single-select
    /// group (<paramref name="single"/>; one just switched from multi-select) gets the first of them in its option order.
    /// </summary>
    private static List<PenumbraApiEc> SetPicks(IPenumbra penumbra, string modDirectory, OwnSettings settings, IReadOnlyDictionary<string, string[]>? groups,
        IReadOnlySet<string> single)
    {
        var codes = new List<PenumbraApiEc>();
        foreach (var (group, picks) in settings.Picks)
        {
            if (groups is null || !groups.TryGetValue(group, out var options))
                continue;
            // One unknown name makes Penumbra skip the whole group, so keep only options the group still has.
            var kept = picks.Where(options.Contains).ToList();
            if (picks.Count > 0 && kept.Count == 0)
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
