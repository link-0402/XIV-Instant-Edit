using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace InstantEdit.Services.PenumbraMods;

/// <summary> <see cref="GroupShrinkReload.IPenumbra"/> through Penumbra's IPC, with the subscribers its owner holds. </summary>
internal sealed class PenumbraGroupShrinkAccess(
    ReloadMod reloadMod,
    GetModDirectory getModDirectory,
    GetAvailableModSettings getAvailableModSettings,
    GetCollections getCollections,
    GetCurrentModSettings getCurrentModSettings,
    TryInheritMod tryInheritMod,
    TrySetMod trySetMod,
    TrySetModPriority trySetModPriority,
    TrySetModSettings trySetModSettings) : GroupShrinkReload.IPenumbra
{
    /// <summary> An access with subscribers of its own, for an owner that holds none of these. </summary>
    internal PenumbraGroupShrinkAccess(Dalamud.Plugin.IDalamudPluginInterface pi)
        : this(new ReloadMod(pi), new GetModDirectory(pi), new GetAvailableModSettings(pi), new GetCollections(pi), new GetCurrentModSettings(pi),
            new TryInheritMod(pi), new TrySetMod(pi), new TrySetModPriority(pi), new TrySetModSettings(pi))
    {
    }

    public PenumbraApiEc Reload(string modDirectory)
        => reloadMod.Invoke(modDirectory);

    public string? FolderOf(string modDirectory)
        => getModDirectory.Invoke() is { Length: > 0 } root ? Path.Combine(root, modDirectory) : null;

    public IReadOnlyDictionary<string, string[]>? LoadedGroups(string modDirectory)
        => getAvailableModSettings.Invoke(modDirectory)?.ToDictionary(pair => pair.Key, pair => pair.Value.Item1);

    public IReadOnlySet<string> SingleGroups(string modDirectory)
        => getAvailableModSettings.Invoke(modDirectory)?.Where(pair => pair.Value.Item2 == GroupType.Single).Select(pair => pair.Key).ToHashSet()
           ?? new HashSet<string>();

    public IEnumerable<Guid> Collections()
        => getCollections.Invoke().Keys;

    public GroupShrinkReload.OwnSettings? Own(Guid collection, string modDirectory)
    {
        var (code, settings) = getCurrentModSettings.Invoke(collection, modDirectory, "", true);
        return code == PenumbraApiEc.Success && settings is { } own && !own.Item4
            ? new GroupShrinkReload.OwnSettings(collection, own.Item1, own.Item2, own.Item3)
            : null;
    }

    public PenumbraApiEc Inherit(Guid collection, string modDirectory, bool inherit)
        => tryInheritMod.Invoke(collection, modDirectory, inherit);

    public PenumbraApiEc SetEnabled(Guid collection, string modDirectory, bool enabled)
        => trySetMod.Invoke(collection, modDirectory, enabled);

    public PenumbraApiEc SetPriority(Guid collection, string modDirectory, int priority)
        => trySetModPriority.Invoke(collection, modDirectory, priority);

    public PenumbraApiEc SetPicks(Guid collection, string modDirectory, string group, IReadOnlyList<string> options)
        => trySetModSettings.Invoke(collection, modDirectory, group, options);
}
