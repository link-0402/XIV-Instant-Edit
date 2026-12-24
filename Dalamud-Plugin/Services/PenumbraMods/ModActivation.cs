using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Puts a written mod into effect: adds a new mod to Penumbra or reloads a changed one, enables it in
/// a collection, and redraws the local player and what they own. The *OnFramework calls must run on
/// the framework thread.
/// </summary>
internal sealed class ModActivation
{
    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IObjectTable _objects;
    private readonly AddMod _addMod;
    private readonly GetCollectionForObject _getCollectionForObject;
    private readonly TrySetMod _trySetMod;
    private readonly TrySetModPriority _trySetModPriority;
    private readonly RedrawObject _redrawObject;

    public ModActivation(PenumbraIpc ipc, IFramework framework, IPluginLog log, IObjectTable objects)
    {
        _ipc = ipc;
        _framework = framework;
        _log = log;
        _objects = objects;
        _addMod = ipc.AddMod;
        _getCollectionForObject = ipc.GetCollectionForObject;
        _trySetMod = ipc.TrySetMod;
        _trySetModPriority = ipc.TrySetModPriority;
        _redrawObject = ipc.RedrawObject;
    }

    /// <param name="turnOn">New toggle options, turned on where a collection has its own settings for the mod.</param>
    internal ExportResult? ReloadModOnFramework(string modName, IReadOnlyList<(string Group, string Option)>? turnOn = null)
    {
        PenumbraApiEc modResult;
        try
        {
            modResult = GroupShrinkReload.Run(_ipc.GroupShrink, modName, message => _log.Warning(message), message => _log.Error(message));
            if (turnOn is { Count: > 0 } && modResult is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)
                GroupShrinkReload.TurnOn(_ipc.GroupShrink, modName, turnOn);
        }
        catch (Exception e)
        {
            _log.Error(e, "Penumbra failed to reload the XIV Instant Edit mod.");
            return new ExportResult(false, $"Penumbra reload failed: {e.Message}");
        }

        if (modResult is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            return new ExportResult(false, $"Penumbra rejected the mod ({modResult}).");

        return null;
    }

    internal async Task<ExportResult?> AddNewModAsync(string modName)
    {
        var added = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventSubscriber<string>? subscription = null;

        try
        {
            subscription = _ipc.SubscribeModAdded(directory =>
            {
                if (string.Equals(directory, modName, StringComparison.OrdinalIgnoreCase))
                    added.TrySetResult(directory);
            });
            subscription.Enable();

            // AddMod only queues discovery. Do not wait for its event from this
            // callback; the continuation waits on a thread-pool context instead.
            var addResult = await _framework.RunOnFrameworkThread(
                () => AddModOnFramework(modName)).ConfigureAwait(false);
            if (addResult is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                return new ExportResult(false, $"Penumbra rejected adding the mod ({addResult}).");

            try
            {
                await added.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new ExportResult(false, $"Timed out waiting for Penumbra to add '{modName}'.");
            }

            return null;
        }
        catch (Exception e)
        {
            _log.Error(e, "Penumbra failed to add the XIV Instant Edit mod.");
            return new ExportResult(false, $"Could not add the mod to Penumbra: {e.Message}");
        }
        finally
        {
            if (subscription is not null)
            {
                try
                {
                    subscription.Disable();
                }
                catch (Exception e)
                {
                    _log.Debug($"Could not disable Penumbra mod-added subscription: {e.Message}");
                }

                try
                {
                    subscription.Dispose();
                }
                catch (Exception e)
                {
                    _log.Debug($"Could not dispose Penumbra mod-added subscription: {e.Message}");
                }
            }
        }
    }

    private PenumbraApiEc AddModOnFramework(string modName)
        => _addMod.Invoke(modName);

    internal ExportResult ConfigureModOnFramework(
        string modName,
        int objectIndex,
        bool setPriority = true,
        int priority = int.MaxValue)
    {
        var (id, name, error) = CollectionForObjectOnFramework(objectIndex);
        return error ?? ConfigureModForCollectionOnFramework(modName, id, name, setPriority, priority);
    }

    /// <summary>
    /// Enables the new mod <paramref name="modName"/> in the collection of <paramref name="objectIndex"/>, one above the highest
    /// enabled mod it conflicts with (<see cref="ConfigureModForCollectionAsync"/>).
    /// </summary>
    internal async Task<ExportResult> ConfigureModAsync(string modName, int objectIndex)
    {
        var (id, name, error) = await _framework.RunOnFrameworkThread(() => CollectionForObjectOnFramework(objectIndex)).ConfigureAwait(false);
        return error ?? await ConfigureModForCollectionAsync(modName, id, name).ConfigureAwait(false);
    }

    /// <summary>The collection Penumbra uses for <paramref name="objectIndex"/>, or why there is none.</summary>
    private (Guid Id, string Name, ExportResult? Error) CollectionForObjectOnFramework(int objectIndex)
    {
        (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) EffectiveCollection) collection;
        try
        {
            collection = _getCollectionForObject.Invoke(objectIndex);
        }
        catch (Exception e)
        {
            _log.Error(e, "Could not retrieve the target Penumbra collection.");
            return (Guid.Empty, "", new ExportResult(false, $"Could not retrieve the target collection: {e.Message}"));
        }

        if (!collection.ObjectValid || collection.EffectiveCollection.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(collection.EffectiveCollection.Name))
            return (Guid.Empty, "", new ExportResult(false, "The target object has no valid Penumbra collection."));

        return (collection.EffectiveCollection.Id, collection.EffectiveCollection.Name, null);
    }

    internal ExportResult ConfigureModForCollectionOnFramework(
        string modName,
        Guid collectionId,
        string collectionName,
        bool setPriority = true,
        int priority = int.MaxValue,
        bool redraw = true)
        => ApplyModToCollection(
            modName,
            collectionName,
            () => _trySetMod.Invoke(collectionId, modName, true, modName),
            setPriority ? () => _trySetModPriority.Invoke(collectionId, modName, priority, modName) : null,
            redraw ? RedrawPlayerOwnedEntitiesOnFramework : null,
            (message, error) => _log.Error(error, message));

    /// <summary>
    /// Enables the new mod <paramref name="modName"/> in a collection, one above the highest enabled mod it conflicts with
    /// (<see cref="NextPriorityAsync"/>), worked out before the framework call so the game never waits on the mods' files.
    /// </summary>
    internal Task<ExportResult> ConfigureModForCollectionAsync(string modName, Guid collectionId, string collectionName, bool redraw = true) =>
        OneNewModAtATimeAsync(() => ConfigureNewModAsync(modName, collectionId, collectionName, redraw));

    private async Task<ExportResult> ConfigureNewModAsync(string modName, Guid collectionId, string collectionName, bool redraw)
    {
        int priority;
        try
        {
            priority = await NextPriorityAsync(collectionId, modName).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Still turned on, as when Penumbra refuses the priority itself.
            _log.Error(e, "Could not work out the XIV Instant Edit mod's priority.");
            var enabled = await _framework.RunOnFrameworkThread(
                () => ConfigureModForCollectionOnFramework(modName, collectionId, collectionName, false, 0, false)).ConfigureAwait(false);
            return enabled.Success ? new ExportResult(false, $"Could not set mod priority in Penumbra: {e.Message}") : enabled;
        }
        return await _framework.RunOnFrameworkThread(
            () => ConfigureModForCollectionOnFramework(modName, collectionId, collectionName, true, priority, redraw)).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns a mod on or off in a collection for the Mod Browser, then redraws the player. A mod without settings there yet gets a
    /// priority above what it conflicts with, as a new export does; one with settings keeps the priority and options picked for it.
    /// </summary>
    internal async Task<ExportResult> TurnModAsync(string modName, bool on, Guid collectionId, string collectionName)
    {
        var known = await _framework.RunOnFrameworkThread(() =>
        {
            var settings = _ipc.GetCurrentModSettings.Invoke(collectionId, modName, "", false);
            return settings.Item1 == PenumbraApiEc.Success && settings.Item2 is not null;
        }).ConfigureAwait(false);
        if (on && !known)
            return await ConfigureModForCollectionAsync(modName, collectionId, collectionName).ConfigureAwait(false);
        return await _framework.RunOnFrameworkThread(() => ApplyModToCollection(
            modName, collectionName, () => _trySetMod.Invoke(collectionId, modName, on, modName), null, RedrawPlayerOwnedEntitiesOnFramework,
            (message, error) => _log.Error(error, message))).ConfigureAwait(false);
    }

    /// <summary>
    /// One new mod's priority at a time, from reading the enabled mods to setting it: two new mods worked out together would
    /// both go one above the same mod and tie. Awaited, never waited on, so the framework thread doesn't block on it.
    /// </summary>
    private static readonly SemaphoreSlim NewModPriority = new(1, 1);

    /// <summary>
    /// Runs <paramref name="work"/>, which works out a new mod's priority (<see cref="NextPriorityAsync"/>) and sets it, while no other
    /// new mod's does. Not re-entrant: <paramref name="work"/> never calls it again.
    /// </summary>
    internal static async Task<T> OneNewModAtATimeAsync<T>(Func<Task<T>> work)
    {
        await NewModPriority.WaitAsync().ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { NewModPriority.Release(); }
    }

    /// <inheritdoc cref="OneNewModAtATimeAsync{T}"/>
    internal static Task OneNewModAtATimeAsync(Func<Task> work) => OneNewModAtATimeAsync(async () =>
    {
        await work().ConfigureAwait(false);
        return true;
    });

    /// <summary>
    /// One above the highest priority of the enabled mods (inherited settings included) that serve a game path the
    /// new mod <paramref name="modDirectory"/> serves, by a file or a file swap, under their current options, so the
    /// new mod wins every conflict. When the new mod's paths can't be read, or it carries meta manipulations, one above
    /// the highest enabled mod. Penumbra is asked on the framework thread; the mods' files are read on the thread pool,
    /// as a large library takes seconds.
    /// </summary>
    internal async Task<int> NextPriorityAsync(Guid collectionId, string modDirectory)
    {
        var (root, enabled) = await _framework.RunOnFrameworkThread(() => EnabledModsOnFramework(collectionId, modDirectory)).ConfigureAwait(false);
        return await Task.Run(() => NextPriorityIn(root, modDirectory, enabled, (e, message) =>
        {
            if (e != null)
                _log.Warning(e, "{Message}", message);
            else
                _log.Warning("{Message}", message);
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="NextPriorityAsync"/> once Penumbra was asked: <paramref name="enabled"/> under the mod folder
    /// <paramref name="root"/>, the new mod in <paramref name="modDirectory"/> there. <paramref name="warn"/> is told
    /// when the new mod can't be read and when it ties another mod at the highest priority.
    /// </summary>
    internal static int NextPriorityIn(string root, string modDirectory, IReadOnlyList<EnabledMod> enabled, Action<Exception?, string> warn)
    {
        var folder = Path.Combine(root, modDirectory);
        IReadOnlySet<string> served;
        bool manipulates;
        try
        {
            served = ModOptionGroups.AllGamePaths(folder);
            manipulates = ModOptionGroups.HasManipulations(folder);
        }
        catch (Exception e)
        {
            warn(e, $"Could not read the new mod {modDirectory}; its priority goes above every enabled mod.");
            served = new HashSet<string>();
            manipulates = false;
        }

        // Meta manipulations (EQP, EQDP, IMC and the like) are not compared with other mods': a mod with any goes above every enabled mod.
        var priority = NextPriorityAboveConflicts(
            [.. enabled.Select(mod => (mod.Priority, (Func<bool>)(() => ServesAny(Path.Combine(root, mod.Directory), mod.Options, served))))],
            served.Count > 0 && !manipulates);
        if (priority == int.MaxValue && enabled.Any(mod => mod.Priority == int.MaxValue))
            warn(null, $"{modDirectory} ties another mod at the highest priority; Penumbra decides which one wins.");
        return priority;
    }

    /// <summary>An enabled mod as <see cref="NextPriorityAsync"/> reads it: its priority and its selected options.</summary>
    internal sealed record EnabledMod(int Priority, string Directory, IReadOnlyDictionary<string, IReadOnlyList<string>> Options);

    private (string Root, List<EnabledMod> Enabled) EnabledModsOnFramework(Guid collectionId, string modDirectory)
    {
        var enabled = new List<EnabledMod>();
        foreach (var mod in _ipc.ModListSubscriber.Invoke().Keys.Where(m => m != modDirectory))
        {
            // A mod Penumbra can't read (one removed since the list, say) can't outrank the new one.
            var settings = _ipc.GetCurrentModSettings.Invoke(collectionId, mod, "", false);
            if (settings.Item1 != PenumbraApiEc.Success || settings.Item2 is not { } current || !current.Item1)
                continue;
            enabled.Add(new EnabledMod(current.Item2, mod, current.Item3.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value)));
        }
        return (_ipc.ModDirectorySubscriber.Invoke(), enabled);
    }

    private static bool ServesAny(string folder, IReadOnlyDictionary<string, IReadOnlyList<string>> options, IReadOnlySet<string> paths)
    {
        try { return ModOptionGroups.ServedGamePaths(folder, ModOptionGroups.Selection(folder, options)).Overlaps(paths); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// One above the highest enabled mod whose <c>Conflicts</c> is true (the mods are asked from the highest priority
    /// down, until one is); with none, <see cref="NextPriority"/> of 0. When <paramref name="conflictsKnown"/> is false,
    /// every enabled mod counts as a conflict.
    /// </summary>
    internal static int NextPriorityAboveConflicts(IReadOnlyList<(int Priority, Func<bool> Conflicts)> enabled, bool conflictsKnown)
    {
        if (!conflictsKnown)
            return NextPriority(enabled.Select(mod => mod.Priority));
        // A new mod starts at 0, so it goes no lower than 1.
        return PriorityAboveConflicts(enabled) is { } above ? Math.Max(above, 1) : NextPriority([]);
    }

    /// <summary>
    /// One above the highest enabled mod whose <c>Conflicts</c> is true (int.MaxValue stays a tie there), null when none is.
    /// With <paramref name="aboveEvery"/> (meta manipulations, which aren't compared with other mods'), every enabled mod counts.
    /// </summary>
    internal static int? PriorityAboveConflicts(IReadOnlyList<(int Priority, Func<bool> Conflicts)> enabled, bool aboveEvery = false)
    {
        foreach (var (priority, conflicts) in enabled.OrderByDescending(mod => mod.Priority))
            if (aboveEvery || conflicts())
                return priority == int.MaxValue ? priority : priority + 1;
        return null;
    }

    /// <summary>
    /// One above the highest priority of the enabled mods in <paramref name="collectionId"/> other than
    /// <paramref name="modDirectory"/> that serve any of <paramref name="gamePaths"/> under their current options, or of every
    /// enabled mod when the option carries meta manipulations (<paramref name="manipulates"/>); null when none does. For an
    /// existing mod whose new option has to win those paths. Read as <see cref="NextPriorityAsync"/> reads.
    /// </summary>
    internal async Task<int?> PriorityAboveAsync(Guid collectionId, string modDirectory, IReadOnlySet<string> gamePaths, bool manipulates = false)
    {
        var (root, enabled) = await _framework.RunOnFrameworkThread(() => EnabledModsOnFramework(collectionId, modDirectory)).ConfigureAwait(false);
        return await Task.Run(() => PriorityAboveConflicts(
            [.. enabled.Select(mod => (mod.Priority, (Func<bool>)(() => ServesAny(Path.Combine(root, mod.Directory), mod.Options, gamePaths))))],
            manipulates)).ConfigureAwait(false);
    }

    /// <summary>
    /// One above the highest of <paramref name="enabled"/> (at least 1), or a tie at int.MaxValue when a mod
    /// already holds it, as releases before 2.0 set on every export.
    /// </summary>
    internal static int NextPriority(IEnumerable<int> enabled)
    {
        var highest = enabled.Aggregate(0, Math.Max);
        return highest == int.MaxValue ? highest : highest + 1;
    }

    /// <summary>
    /// Enables a mod in a collection, optionally sets its priority, and optionally redraws the
    /// player-owned entities afterwards. The steps are delegates so the sequencing can be
    /// regression-tested without Penumbra: skipping the redraw must never skip the enable.
    /// </summary>
    internal static ExportResult ApplyModToCollection(
        string modName,
        string collectionName,
        Func<PenumbraApiEc> enable,
        Func<PenumbraApiEc>? setPriority,
        Func<string?>? redraw,
        Action<string, Exception>? logError = null)
    {
        PenumbraApiEc enabledResult;
        try
        {
            enabledResult = enable();
        }
        catch (Exception e)
        {
            logError?.Invoke("Could not enable the XIV Instant Edit mod in Penumbra.", e);
            return new ExportResult(false, $"Could not enable the mod in Penumbra: {e.Message}");
        }

        if (enabledResult is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            return new ExportResult(false, $"Penumbra rejected enabling the mod ({enabledResult}).");

        if (setPriority is not null)
        {
            PenumbraApiEc priorityResult;
            try
            {
                priorityResult = setPriority();
            }
            catch (Exception e)
            {
                logError?.Invoke("Could not prioritize the XIV Instant Edit mod in Penumbra.", e);
                return new ExportResult(false, $"Could not set mod priority in Penumbra: {e.Message}");
            }

            if (priorityResult is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                return new ExportResult(false, $"Penumbra rejected the mod priority ({priorityResult}).");
        }

        var applied = $"Applied {modName} to {collectionName}.";
        if (redraw is null)
            return new ExportResult(true, applied);

        try
        {
            var redrawWarning = redraw();
            return redrawWarning is null
                ? new ExportResult(true, applied)
                : new ExportResult(true, ResultCode.ExportAppliedWithWarnings, applied, [redrawWarning]);
        }
        catch (Exception e)
        {
            logError?.Invoke("Penumbra redraw failed after applying export.", e);
            return new ExportResult(false, $"Penumbra redraw failed: {e.Message}");
        }
    }

    /// <summary>Redraw the local player and the currently spawned entities they own.</summary>
    internal string? RedrawPlayerOwnedEntitiesOnFramework() => RedrawPlayerOwnedEntitiesOnFramework(null);

    /// <summary>
    /// Redraw the local player and the currently spawned entities they own, and <paramref name="also"/>, a GPose actor such as
    /// a partner whose clip was saved.
    /// </summary>
    internal string? RedrawPlayerOwnedEntitiesOnFramework(ushort? also)
    {
        if (_objects.LocalPlayer is not { Address: not 0 } localPlayer)
            return "Couldn't find your character, so the redraw was skipped.";

        var targets = new HashSet<ushort> { localPlayer.ObjectIndex };
        if (also is >= 200 and var actor && _objects[actor] is { Address: not 0 })
            targets.Add(actor);
        var warnings = new List<string>();
        try
        {
            if (localPlayer.EntityId != 0)
            {
                var localOwnerId = localPlayer.EntityId;
                foreach (var candidate in _objects)
                {
                    if (candidate is null || candidate.Address == nint.Zero ||
                        candidate.ObjectIndex == localPlayer.ObjectIndex ||
                        candidate.OwnerId != localOwnerId)
                        continue;

                    if (candidate.ObjectKind is ObjectKind.Companion or ObjectKind.Mount or ObjectKind.FollowMount ||
                        candidate is IBattleNpc { BattleNpcKind: BattleNpcSubKind.Pet })
                        targets.Add(candidate.ObjectIndex);
                }
            }
            else
            {
                warnings.Add("Only your character was redrawn; their owned objects couldn't be found.");
            }
        }
        catch (Exception e)
        {
            _log.Error(e, "Could not enumerate player-owned entities for redraw.");
            warnings.Add("Couldn't find all your character's owned objects; redrew the ones found.");
        }

        var failed = 0;
        foreach (var objectIndex in targets)
        {
            try
            {
                _redrawObject.Invoke(objectIndex);
            }
            catch (Exception e)
            {
                failed++;
                _log.Error(e, "Penumbra redraw failed for player-owned object {ObjectIndex}.", objectIndex);
            }
        }

        if (failed > 0)
            warnings.Add($"Penumbra redraw failed for {failed} owned object(s).");
        return warnings.Count == 0 ? null : string.Join(" ", warnings);
    }
}
