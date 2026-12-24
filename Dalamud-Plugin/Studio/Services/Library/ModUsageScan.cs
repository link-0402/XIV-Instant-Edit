using System;
using System.Collections.Generic;

namespace InstantEdit.Studio.Services.Library;

/// <summary>The folder names of the mods enabled in at least one collection, and how many collections were read and couldn't be.</summary>
internal sealed record ModUsage(IReadOnlySet<string> Used, int Collections, int Unread = 0)
{
    /// <summary>Whether every collection was read. Until then a mod in none of them may be on in one that wasn't.</summary>
    public bool Complete => Unread == 0 && Collections > 0;

    /// <summary>Whether a mod is enabled nowhere; never said of any mod while a collection couldn't be read.</summary>
    public bool IsUnused(string folderName) => Complete && !Used.Contains(folderName);
}

/// <summary>
/// Which mods are enabled anywhere. The caller's settings call decides what counts: Penumbra's
/// settings with inheritance on and temporary settings off, so a mod only another plugin turned on
/// for a while counts as unused. Mod Optimizer's usage scan, rebuilt here. Dalamud-free.
/// </summary>
internal static class ModUsageScan
{
    /// <param name="collections">Every collection by id.</param>
    /// <param name="enabledByMod">A collection's mods by folder name with whether each is enabled; null when it can't be read.</param>
    public static ModUsage From(IReadOnlyDictionary<Guid, string> collections, Func<Guid, IReadOnlyDictionary<string, bool>?> enabledByMod)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unread = 0;
        foreach (var collection in collections.Keys)
        {
            if (enabledByMod(collection) is not { } settings)
            {
                unread++;
                continue;
            }
            foreach (var (mod, enabled) in settings)
                if (enabled)
                    used.Add(mod);
        }
        return new ModUsage(used, collections.Count - unread, unread);
    }
}
