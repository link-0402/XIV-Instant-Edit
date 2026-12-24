using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using static InstantEdit.Services.PenumbraMods.ModMetadata;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The Penumbra side of animation edits: resolving the player's animation files, the mod an edit
/// writes, enabling it above every other provider, and the redraws that load the new files.
/// </summary>
internal sealed class AnimationModService
{
    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly SemaphoreSlim _exportGate;
    private readonly ModActivation _activation;
    private readonly GetModDirectory _getModDirectory;
    private readonly GetModList _getModList;
    private readonly GetCollectionForObject _getCollectionForObject;
    private readonly GetCurrentModSettings _getCurrentModSettings;
    private readonly TrySetMod _trySetMod;
    private readonly TrySetModPriority _trySetModPriority;
    private readonly TrySetModSettings _trySetModSettings;
    private readonly TryInheritMod _tryInheritMod;

    public AnimationModService(PenumbraIpc ipc, IFramework framework, IObjectTable objects, SemaphoreSlim exportGate,
        ModActivation activation)
    {
        _ipc = ipc;
        _framework = framework;
        _objects = objects;
        _exportGate = exportGate;
        _activation = activation;
        _getModDirectory = ipc.ModDirectorySubscriber;
        _getModList = ipc.ModListSubscriber;
        _getCollectionForObject = ipc.GetCollectionForObject;
        _getCurrentModSettings = ipc.GetCurrentModSettings;
        _trySetMod = ipc.TrySetMod;
        _trySetModPriority = ipc.TrySetModPriority;
        _trySetModSettings = ipc.TrySetModSettings;
        _tryInheritMod = ipc.TryInheritMod;
    }

    internal Task<(string Directory, string Root)[]> AnimationSkeletonRootsAsync() => _framework.RunOnFrameworkThread(() =>
    {
        using var mods = _ipc.GetModListAdapter();
        return mods.Select(m => (m.Identifier, m.ModPath.FullName)).ToArray();
    });
    /// <summary>Every installed mod's folder name, display name and folder, for the expression set list.</summary>
    internal Task<(string Directory, string Name, string Root)[]> FaceLibraryRootsAsync() => _framework.RunOnFrameworkThread(() =>
    {
        using var mods = _ipc.GetModListAdapter();
        return mods.Select(m => (m.Identifier, m.Name, m.ModPath.FullName)).ToArray();
    });
    /// <summary>
    /// A mod's current option settings in <paramref name="collection"/> (group to picked options), whether the mod is
    /// on or off; null when the collection has no settings for it. Throws when Penumbra can't tell.
    /// </summary>
    internal Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> ModSettingsAsync(Guid collection, string modDirectory) =>
        _framework.RunOnFrameworkThread(() =>
        {
            var (code, settings) = _getCurrentModSettings.Invoke(collection, modDirectory, string.Empty, false);
            if (code != PenumbraApiEc.Success)
                throw new IOException($"Penumbra could not read the settings of {modDirectory} ({code}).");
            return settings is { } found
                ? found.Item3.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal)
                : (IReadOnlyDictionary<string, IReadOnlyList<string>>?)null;
        });

    /// <summary>Whether a mod is on in <paramref name="collection"/>. Throws when Penumbra can't tell.</summary>
    internal Task<bool> ModEnabledAsync(Guid collection, string modDirectory) =>
        _framework.RunOnFrameworkThread(() =>
        {
            var (code, settings) = _getCurrentModSettings.Invoke(collection, modDirectory, string.Empty, false);
            if (code != PenumbraApiEc.Success)
                throw new IOException($"Penumbra could not read the settings of {modDirectory} ({code}).");
            return settings is { Item1: true };
        });

    /// <summary>
    /// Whether a mod is on in <paramref name="collection"/> as it plays now: its temporary settings (a test's, a plugin's) over the stored
    /// ones; temporary settings another plugin locked aren't readable and count as the stored ones. Throws when Penumbra can't tell.
    /// </summary>
    internal Task<bool> ModPlaysAsync(Guid collection, string modDirectory) =>
        _framework.RunOnFrameworkThread(() =>
        {
            var (code, settings) = _ipc.GetCurrentModSettingsWithTemp.Invoke(collection, modDirectory, string.Empty, false, false, 0);
            if (code != PenumbraApiEc.Success)
                throw new IOException($"Penumbra could not read the settings of {modDirectory} ({code}).");
            return settings is { Item1: true };
        });

    internal void CheckAnimationCollectionOnFramework(ushort objectIndex, Guid collection)
    {
        var current = _getCollectionForObject.Invoke(objectIndex);
        if (!current.ObjectValid || current.EffectiveCollection.Id != collection)
            throw new IOException("The player's collection changed.");
    }
    internal async Task<string> ResolveAnimationPathAsync(Guid collection, string gamePath)
    {
        if (collection == Guid.Empty || !AnimationDependencies.SafeGamePath(gamePath))
            throw new InvalidDataException("Invalid animation collection or game path.");
        return await _framework.RunOnFrameworkThread(() => ResolveAnimationPathOnFramework(collection, gamePath));
    }

    /// <summary><see cref="ResolveAnimationPathAsync"/> for each of <paramref name="gamePaths"/>, in one framework call; by game path.</summary>
    internal async Task<Dictionary<string, string>> ResolveAnimationPathsAsync(Guid collection, IEnumerable<string> gamePaths)
    {
        var paths = gamePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        return await _framework.RunOnFrameworkThread(() =>
            paths.ToDictionary(path => path, path => ResolveAnimationPathOnFramework(collection, path), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary> <see cref="ResolveAnimationPathAsync"/> for a caller already on the framework thread. </summary>
    internal string ResolveAnimationPathOnFramework(Guid collection, string gamePath)
    {
        if (collection == Guid.Empty || !AnimationDependencies.SafeGamePath(gamePath))
            throw new InvalidDataException("Invalid animation collection or game path.");
        var result = _ipc.ResolvePath(collection, gamePath, out var resolved);
        // ResolvePath knows saved collections only: a temporary one (another plugin's, a test partner's) is asked through its object.
        if (result == PenumbraApiEc.CollectionMissing && _ipc.ResolveThroughObject(collection, gamePath) is { } through)
            return through;
        if (result != PenumbraApiEc.Success || string.IsNullOrWhiteSpace(resolved))
            throw new IOException($"Penumbra could not resolve {gamePath} ({result}).");
        return resolved;
    }

    internal async Task AnimationExportAsync(Func<Task> action, CancellationToken token)
    {
        await _exportGate.WaitAsync(token);
        try { await action(); }
        finally { _exportGate.Release(); }
    }

    internal Task<string> AnimationModRootAsync() => _framework.RunOnFrameworkThread(() =>
        _getModDirectory.Invoke() ?? throw new IOException("Penumbra has no mod directory."));

    /// <summary>The meta manipulations the clip's actor at <paramref name="objectIndex"/> gets from <paramref name="collection"/>, for a new mod.</summary>
    internal Task<string> AnimationMetadataAsync(Guid collection, ushort objectIndex) => _framework.RunOnFrameworkThread(() =>
    {
        if (_objects[objectIndex] is not { Address: not 0 }) throw new IOException("The player is unavailable.");
        var target = _getCollectionForObject.Invoke(objectIndex);
        if (!target.ObjectValid || target.EffectiveCollection.Id != collection) throw new IOException("The player's collection changed.");
        return _ipc.GetMetaManipulations(objectIndex);
    });

    internal async Task CheckAnimationModRootAsync(string mod, string root)
    {
        await _framework.RunOnFrameworkThread(() =>
        {
            var registered = RegisteredAnimationModRootOnFramework(mod);
            if (!PathRules.SamePhysicalPath(registered, root))
                throw new IOException($"{mod} has moved in Penumbra, so recovery won't write to the old folder.");
        });
        _ = LoadV4ModMetadata(root);
    }

    /// <param name="saved">Saves the journal: called once a New option save recorded the collection's settings, before any change there,
    /// and again once it recorded what it left there.</param>
    internal async Task ActivateAnimationAsync(AnimationEditJournal journal, Action? saved = null)
    {
        if (journal.Request.Destination == AnimationDestination.NewMod)
        {
            var add = await _activation.AddNewModAsync(journal.ModDirectory);
            if (add is { Success: false }) throw new IOException(add.Message);
        }
        // An expression library the save made is a new mod too; its paths are its own, so it needs no priority.
        if (journal.Library is { Created: true } created)
        {
            var add = await _activation.AddNewModAsync(created.ModDirectory);
            if (add is { Success: false }) throw new IOException(add.Message);
        }
        // New option: the collection's settings are recorded before anything changes there, so undo (or a rollback) puts them back.
        var option = journal.Request is { Destination: AnimationDestination.NewOption, Option: { } target } ? target : null;
        if (option != null)
        {
            var before = await CollectionBeforeAsync(journal.Request.Capture.CollectionId, journal.ModDirectory, option.Group).ConfigureAwait(false);
            var above = await _activation.PriorityAboveAsync(journal.Request.Capture.CollectionId, journal.ModDirectory,
                OptionActivation.GamePaths(journal.Files), OptionActivation.RaisesAboveEvery(journal)).ConfigureAwait(false);
            var (on, raise, options) = OptionActivation.Plan(before, option.Option, above, journal.OptionSingle, journal.BatchOthers);
            (journal.Collection, journal.CollectionSet) = (before, new CollectionChange(on, raise, options));
            saved?.Invoke();
        }
        // A new mod's priority is worked out and set one new mod at a time, so two saving at once don't tie.
        if (journal.Request.Destination == AnimationDestination.NewMod)
            await ModActivation.OneNewModAtATimeAsync(() => SettleAsync(journal, option));
        else
            await SettleAsync(journal, option);
        // The redraw that comes next can crash the game: recovery then still knows whether the mod can be inherited again.
        if (option != null)
            saved?.Invoke();
    }

    /// <summary>
    /// <see cref="ActivateAnimationAsync"/>'s Penumbra settings once the new mods are added: the save's mods reloaded, a made library on,
    /// a new mod raised and on with its own option, a New option save's option on (<paramref name="option"/>).
    /// </summary>
    private async Task SettleAsync(AnimationEditJournal journal, AnimationOptionTarget? option)
    {
        // Worked out before the framework call: the conflict search reads every enabled mod's files.
        var next = journal.Request.Destination == AnimationDestination.NewMod
            ? await _activation.NextPriorityAsync(journal.Request.Capture.CollectionId, journal.ModDirectory)
            : 0;
        await _framework.RunOnFrameworkThread(() =>
        {
            foreach (var mod in journal.Files.Select(f => f.ModDirectory).Concat(journal.Library is { } library ? new[] { library.ModDirectory } : Array.Empty<string>())
                         .Concat(journal.LibraryFiles.Select(f => f.ModDirectory)).Distinct())
            {
                var reload = _activation.ReloadModOnFramework(mod);
                if (reload is { Success: false }) throw new IOException(reload.Message);
            }
            if (journal.Library is { Created: true } made)
            {
                var enable = _trySetMod.Invoke(journal.Request.Capture.CollectionId, made.ModDirectory, true, made.ModDirectory);
                if (enable is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                    throw new IOException($"Penumbra could not enable the expression library ({enable}).");
            }
            if (journal.Request.Destination == AnimationDestination.NewMod)
            {
                var priority =_trySetModPriority.Invoke(journal.Request.Capture.CollectionId, journal.ModDirectory, next, journal.ModDirectory);
                if (priority is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                    throw new IOException($"Penumbra could not prioritise the edited mod ({priority}).");
                var enable = _trySetMod.Invoke(journal.Request.Capture.CollectionId, journal.ModDirectory, true, journal.ModDirectory);
                if (enable is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                    throw new IOException($"Penumbra could not enable the edited mod ({enable}).");
                // Only the save's own option of the new mod's group is on in its collection.
                if (journal.Request.Option is { } own)
                    ApplyOnFramework(journal.Request.Capture.CollectionId, journal.ModDirectory, own.Group, OptionActivation.OwnOption(own.Option));
            }
            if (option != null)
            {
                ApplyOnFramework(journal.Request.Capture.CollectionId, journal.ModDirectory, option.Group, journal.CollectionSet!,
                    journal.Collection is { Inherited: true });
                // Every group's picks as the save left them, so undo can tell whether anything changed there since.
                journal.CollectionSet = journal.CollectionSet! with
                {
                    Groups = SettingsOnFramework(journal.Request.Capture.CollectionId, journal.ModDirectory, option.Group).Settings?.Groups,
                };
            }
        });
    }

    /// <summary>Sets <paramref name="set"/> for the mod in <paramref name="collection"/>, <paramref name="group"/> being the option's multi-select group;
    /// a mod that was <paramref name="inherited"/> is again when that fails.</summary>
    private void ApplyOnFramework(Guid collection, string modDirectory, string group, CollectionChange set, bool inherited = false) => OptionActivation.Apply(set,
        options => _trySetModSettings.Invoke(collection, modDirectory, group, options, modDirectory),
        priority => _trySetModPriority.Invoke(collection, modDirectory, priority, modDirectory),
        enabled => _trySetMod.Invoke(collection, modDirectory, enabled, modDirectory),
        inherited ? () => _tryInheritMod.Invoke(collection, modDirectory, true, modDirectory) : null);

    /// <summary>
    /// The mod's settings in <paramref name="collection"/> as Penumbra has them now, with the options picked in <paramref name="group"/>;
    /// null settings when the mod has none there or in a parent.
    /// </summary>
    private (PenumbraApiEc Code, CollectionBefore? Settings) SettingsOnFramework(Guid collection, string modDirectory, string group)
    {
        var (code, settings) = _getCurrentModSettings.Invoke(collection, modDirectory, string.Empty, false);
        if (code != PenumbraApiEc.Success || settings is not { } found)
            return (code, null);
        var (enabled, priority, options, inherited) = found;
        var picked = options.FirstOrDefault(pair => string.Equals(pair.Key, group, StringComparison.OrdinalIgnoreCase)).Value;
        return (code, new CollectionBefore(collection, enabled, priority, picked?.ToArray() ?? [], inherited)
        {
            Groups = options.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal),
        });
    }

    /// <summary>
    /// <see cref="SettingsOnFramework"/> before a save changes them. A mod with no settings there or in a parent counts as
    /// inherited, so undo leaves it unset again.
    /// </summary>
    private Task<CollectionBefore> CollectionBeforeAsync(Guid collection, string modDirectory, string group) => _framework.RunOnFrameworkThread(() =>
    {
        var (code, settings) = SettingsOnFramework(collection, modDirectory, group);
        if (code != PenumbraApiEc.Success)
            throw new IOException($"Penumbra could not read the settings of {modDirectory} ({code}).");
        return settings ?? new CollectionBefore(collection, false, 0, [], true);
    });

    /// <summary>
    /// What a New option save of <paramref name="modDirectory"/>'s <paramref name="group"/> mapping <paramref name="gamePaths"/> would change in
    /// <paramref name="collection"/>, as activation decides it (<see cref="OptionActivation.Plan"/>): whether it turns the mod on there, and
    /// whether it raises the mod above mods that would win those paths, or above every enabled mod with <paramref name="aboveEvery"/> (the save
    /// adds attach overrides of its own, see <see cref="OptionActivation.RaisesAboveEvery"/>); and every group's picks there now (null: the mod
    /// has none). The settings are read on the framework thread, the conflicts off it.
    /// </summary>
    internal async Task<(bool TurnsOn, bool Raises, IReadOnlyDictionary<string, IReadOnlyList<string>>? Picks)> OptionChangeAsync(Guid collection,
        string modDirectory, string group, IReadOnlySet<string> gamePaths, bool aboveEvery = false)
    {
        var before = await CollectionBeforeAsync(collection, modDirectory, group).ConfigureAwait(false);
        var above = await _activation.PriorityAboveAsync(collection, modDirectory, gamePaths, aboveEvery).ConfigureAwait(false);
        var (enable, raise, _) = OptionActivation.Plan(before, group, above);
        return (enable, raise != null, before.Groups);
    }

    /// <summary>Every collection Penumbra has, by Id, with its name.</summary>
    internal Task<IReadOnlyDictionary<Guid, string>> CollectionNamesAsync() => _framework.RunOnFrameworkThread(_ipc.CollectionsOnFramework);

    /// <summary>
    /// Takes back what a New option save set in its actor's collection (<see cref="AnimationEditJournal.CollectionSet"/>), as
    /// <see cref="OptionActivation.Restore"/> decides from the settings there now and <paramref name="inGroup"/>, the group's options as
    /// the mod has them now. Nothing without a record, or where the collection or the mod is gone.
    /// </summary>
    internal Task RestoreOptionCollectionAsync(AnimationEditJournal journal, IReadOnlyCollection<string> inGroup) => _framework.RunOnFrameworkThread(() =>
    {
        if (journal is not { Collection: { } before, CollectionSet: { } set, Request.Option: { } option }) return;
        var (mod, collection) = (journal.ModDirectory, before.Collection);
        var (code, now) = SettingsOnFramework(collection, mod, option.Group);
        if (code is PenumbraApiEc.CollectionMissing or PenumbraApiEc.ModMissing) return;
        if (code != PenumbraApiEc.Success)
            throw new IOException($"Penumbra could not read the settings of {mod} ({code}).");
        OptionActivation.Restore(before, set, option.Group, option.Option, now, inGroup,
            options => _trySetModSettings.Invoke(collection, mod, option.Group, options, mod),
            priority => _trySetModPriority.Invoke(collection, mod, priority, mod),
            enabled => _trySetMod.Invoke(collection, mod, enabled, mod),
            () => _tryInheritMod.Invoke(collection, mod, true, mod),
            message => _ipc.Log.Warning("{Mod}: {Message}", mod, message), option.Existing, journal.OptionSingle);
    });

    private string? RegisteredAnimationModRootOnFramework(string directory)
    {
        // GetModPath is Penumbra's virtual UI folder/sort path. ModPath from the
        // synchronized mod adapter is the actual registered directory on disk.
        using var mods = _ipc.GetModListAdapter();
        foreach (var mod in mods)
            if (string.Equals(mod.Identifier, directory, StringComparison.Ordinal)) return mod.ModPath.FullName;
        return null;
    }

    /// <summary>Redraws you and what you own, and <paramref name="actor"/>, the clip's GPose actor, such as a partner.</summary>
    internal Task RedrawAnimationAsync(ushort? actor = null) => _framework.RunOnFrameworkThread(() =>
    {
        if (_activation.RedrawPlayerOwnedEntitiesOnFramework(actor) is { } error) throw new IOException(error);
    });

    /// <summary>
    /// Redraws one object and waits until Penumbra drew it again, at most <paramref name="timeout"/>, so
    /// it has loaded its animation files anew. Null when it was redrawn, else why not.
    /// </summary>
    internal async Task<string?> RedrawObjectAndWaitAsync(int objectIndex, TimeSpan timeout, CancellationToken token)
    {
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRedrawn(int index)
        {
            if (index == objectIndex)
                drawn.TrySetResult();
        }
        _ipc.ObjectRedrawn += OnRedrawn;
        try
        {
            if (await _ipc.RedrawObjectAsync(objectIndex).ConfigureAwait(false) is { } error)
                return error;
            try { await drawn.Task.WaitAsync(timeout, token).ConfigureAwait(false); }
            catch (TimeoutException) { return "The character was not redrawn in time."; }
            return null;
        }
        finally
        {
            _ipc.ObjectRedrawn -= OnRedrawn;
        }
    }

    internal Task DisableAnimationModAsync(AnimationEditJournal journal, ushort? actor = null) =>
        DisableAnimationModAsync(journal.ModDirectory, journal.ModRoot, journal.Request.Capture.CollectionId, actor);

    /// <summary>Disables the mod a save made (its own, or an expression library) in <paramref name="collection"/>; nothing when Penumbra doesn't list it.</summary>
    internal Task DisableAnimationModAsync(string modDirectory, string modRoot, Guid collection, ushort? actor = null) => _framework.RunOnFrameworkThread(() =>
    {
        if (!_getModList.Invoke().ContainsKey(modDirectory)) return;
        var registered = RegisteredAnimationModRootOnFramework(modDirectory);
        if (!PathRules.SamePhysicalPath(registered, modRoot))
            throw new IOException("The created mod's folder changed, so recovery won't disable another mod.");
        var result = _trySetMod.Invoke(collection, modDirectory, false, modDirectory);
        if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            throw new IOException($"Penumbra could not disable the edited mod ({result}).");
        if (_activation.RedrawPlayerOwnedEntitiesOnFramework(actor) is { } error) throw new IOException(error);
    });

    internal Task ReloadAnimationSourcesAsync(IEnumerable<string> mods, ushort? actor = null, bool redraw = true) => _framework.RunOnFrameworkThread(() =>
    {
        foreach (var mod in mods.Distinct())
            if (_activation.ReloadModOnFramework(mod) is { Success: false } error) throw new IOException(error.Message);
        if (redraw && _activation.RedrawPlayerOwnedEntitiesOnFramework(actor) is { } warning) throw new IOException(warning);
    });
}
