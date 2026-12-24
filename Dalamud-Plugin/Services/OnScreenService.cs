using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace InstantEdit.Services;

/// <summary>
/// Captures the local player's and their currently spawned owned-object Penumbra resource
/// trees. Penumbra selects the candidate indices; missing owned-object trees are recovered
/// explicitly, then each is joined to the object table and admitted by supported object-kind
/// checks before its immutable, pruned snapshot is published.
/// </summary>
/// <remarks>
/// Collection runs on a worker that makes one framework visit. Penumbra's tree IPCs must be
/// called inside that visit: they read each character's ObjectIndex on the calling thread,
/// which Dalamud rejects off the main thread (with Dev Mode on since 15.0.3.6, always from
/// API 16). Pruning and source attribution stay on the worker.
/// </remarks>
public sealed class OnScreenService : IDisposable
{
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly IFramework _framework;
    private readonly PenumbraIpc _penumbra;
    private readonly ResourceSourceAttributor _sourceAttributor;
    private readonly IPluginLog _log;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SnapshotFreshness _freshness = new();
    // The collections whose mod settings changed since the last look; Penumbra tells on its thread.
    private readonly ConcurrentDictionary<Guid, byte> _changedCollections = new();
    private volatile bool _modsChanged;

    /// <summary> How long a capture that got nothing from Penumbra waits before the next try. </summary>
    private const long RetryMs = 5000;

    private IReadOnlyList<OnScreenObject> _items = Array.Empty<OnScreenObject>();
    private bool _refreshing;
    // A refresh was asked for by hand while another ran.
    private bool _again;
    // What the game had loaded when the last capture was made; null before the first, after a failed one and without Penumbra.
    private ulong? _captured;
    private long _nextLook;

    internal OnScreenService(
        IObjectTable objects,
        IClientState clientState,
        IFramework framework,
        PenumbraIpc penumbra,
        ResourceSourceAttributor sourceAttributor,
        IPluginLog log)
    {
        _objects = objects;
        _clientState = clientState;
        _framework = framework;
        _penumbra = penumbra;
        _sourceAttributor = sourceAttributor;
        _log = log;
        _penumbra.ModSettingChanged += OnModSettingChanged;
        _penumbra.ModsChanged += OnModsChanged;
    }

    /// <summary> The item a worn model shows; null until the Mod Browser's game data is there. </summary>
    internal Func<WornModel, string?>? ItemName { get; set; }

    public void Dispose()
    {
        _penumbra.ModSettingChanged -= OnModSettingChanged;
        _penumbra.ModsChanged -= OnModsChanged;
        _lifetime.Cancel();
    }

    private void OnModSettingChanged(Guid collection, string mod) => _changedCollections.TryAdd(collection, 0);

    private void OnModsChanged() => _modsChanged = true;

    public bool IsRefreshing
    {
        get { lock (_lock) return _refreshing; }
    }

    public IReadOnlyList<OnScreenObject> Items
    {
        get { lock (_lock) return _items; }
    }

    /// <summary>
    /// Refreshes the snapshot once it no longer matches what the game has loaded, or a mod setting of the listed
    /// actors' collections changed. Call every frame a window that shows it is drawn; it looks four times a second.
    /// </summary>
    public void KeepFresh()
    {
        var now = Environment.TickCount64;
        if (now < _nextLook || IsRefreshing)
            return;
        _nextLook = now + SnapshotFreshness.SampleMs;
        var asked = TakeModChange();
        ulong? captured;
        lock (_lock)
            captured = _captured;
        if (_freshness.Due(now, LoadedResources.Read(_clientState.IsGPosing), captured, asked))
            RequestRefresh();
    }

    /// <summary> Whether mods, or the settings of a collection a listed actor uses, changed since the last call. Sync plugins change other players' all the time. </summary>
    private bool TakeModChange()
    {
        var changed = _modsChanged;
        _modsChanged = false;
        if (_changedCollections.IsEmpty)
            return changed;
        var collections = _changedCollections.Keys.ToArray();
        foreach (var collection in collections)
            _changedCollections.TryRemove(collection, out _);
        // A change without a collection applies to all of them.
        return changed || collections.Contains(Guid.Empty) ||
               Items.Select(item => (int)item.ObjectIndex).Prepend(0).Distinct().Any(index => _penumbra.CollectionIdOnFramework(index) is { } used && collections.Contains(used));
    }

    /// <summary> Collects a new snapshot; with <paramref name="fresh"/> (a refresh you asked for) one that starts after this call. </summary>
    public void RequestRefresh(bool fresh = false)
    {
        lock (_lock)
        {
            if (_refreshing)
            {
                _again |= fresh;
                return;
            }
            _refreshing = true;
        }

        try
        {
            // Requests arrive from ImGui and chat commands on the main thread, where
            // RunOnFrameworkThread runs inline: starting the collection with it would stall
            // the frame for the whole build, so it starts on a worker instead.
            Task.Run(CollectSnapshot, _lifetime.Token)
                .ContinueWith(OnCollected, TaskScheduler.Default);
        }
        catch (Exception e)
        {
            lock (_lock)
                _refreshing = false;
            _log.Debug($"Could not schedule on-screen refresh: {e.Message}");
        }
    }

    private void OnCollected(Task<(List<OnScreenObject> Items, ulong? Loaded)> task)
    {
        if (task.IsFaulted && !_lifetime.IsCancellationRequested)
            ReportOnce("collect", $"Could not collect the player's resource trees: {task.Exception?.GetBaseException().Message}");

        bool again;
        lock (_lock)
        {
            // A failed capture keeps the list it would have replaced, and is tried again.
            _captured = null;
            if (task.IsCompletedSuccessfully)
                (_items, _captured) = task.Result;
            if (_captured is null)
                _nextLook = Environment.TickCount64 + RetryMs;
            _refreshing = false;
            again = _again;
            _again = false;
        }
        if (again && !_lifetime.IsCancellationRequested)
            RequestRefresh(fresh: true);
    }

    /// <summary> Runs on a worker; only <see cref="CollectTrees"/> visits the framework thread. </summary>
    private (List<OnScreenObject> Items, ulong? Loaded) CollectSnapshot()
    {
        var token = _lifetime.Token;

        // Block this worker, not the frame, until the next framework tick. Awaiting instead
        // would resume the pruning below inline on the framework thread that completes it.
        var (joined, loaded) = _framework.RunOnTick(CollectTrees, cancellationToken: token)
            .GetAwaiter().GetResult();

        var result = new List<OnScreenObject>(joined.Count);
        foreach (var entry in joined)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (ToOnScreenObject(entry) is { } item)
                    result.Add(item);
            }
            catch (Exception e)
            {
                _log.Debug($"Could not copy player resource tree for object {entry.ObjectIndex}: {e.Message}");
            }
        }

        return (result, loaded);
    }

    /// <summary>
    /// Captures the local player's resource tree alone, without replacing the On Screen snapshot.
    /// Blocks the calling worker for one framework visit, so call it off the framework thread.
    /// </summary>
    public OnScreenObject? CaptureLocalPlayer(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        var entry = _framework.RunOnTick(CollectLocalPlayerTree, cancellationToken: linked.Token)
            .GetAwaiter().GetResult();
        return entry is null ? null : ToOnScreenObject(entry);
    }

    /// <summary> The local player's tree alone, fetched on the framework thread like <see cref="CollectTrees"/>. </summary>
    private JoinedTree? CollectLocalPlayerTree()
    {
        if (_lifetime.IsCancellationRequested || !_clientState.IsLoggedIn ||
            _objects.LocalPlayer is not { Address: not 0 } localPlayer)
            return null;
        ushort[] index = [localPlayer.ObjectIndex];
        if (_penumbra.GetResourceTrees(index, withUiData: false) is not [{ } tree])
            return null;
        var paths = _penumbra.GetResourcePaths(index);
        return new JoinedTree(localPlayer.ObjectIndex, localPlayer.Address, Actors.ActorLabels.You,
            ActorPresentationCategory.Player, tree, paths.Length > 0 ? paths[0] : null, HiddenGearOf(localPlayer),
            SlotSkinMaterialsOf(localPlayer), WornNamesOf(tree, localPlayer));
    }

    /// <summary> An immutable, pruned and attributed copy of one joined tree; null when nothing in it is kept. </summary>
    private OnScreenObject? ToOnScreenObject(JoinedTree entry)
    {
        var names = ResourceNames.Of(entry.Tree, entry.Worn, model => ItemName?.Invoke(model),
            entry.Category == ActorPresentationCategory.Player ? null : entry.Name);
        IReadOnlyList<ResourceNode> roots = (entry.Tree.Nodes ?? [])
            .Select(node => CopyPrunedNode(node, names, entry.HiddenGear, entry.SlotSkinMaterials))
            .Where(node => node is not null)
            .Cast<ResourceNode>()
            .OrderBy(node => SectionOrder(node.ResourceSection))
            .ThenBy(node => node.SortOrder)
            .ToArray();
        var treeRootCount = roots.Count;
        roots = AddMissingResolvedModels(roots, entry.ResolvedPaths, _sourceAttributor.AttributionFor, entry.HiddenGear.Files);
        if (roots.Count > treeRootCount)
            _log.Debug($"Supplemented {roots.Count - treeRootCount} model resource(s) omitted from Penumbra's tree DTO for object {entry.ObjectIndex}.");
        if (roots.Count == 0)
            return null;

        return new OnScreenObject
        {
            ObjectIndex = entry.ObjectIndex,
            Address = entry.Address,
            Name = entry.Name,
            PresentationCategory = entry.Category,
            ResourceRoots = roots,
        };
    }

    /// <summary>
    /// Fetches Penumbra's player trees on the framework thread, joins them to the object
    /// table and recovers missing owned objects. Only plain values leave this method.
    /// </summary>
    private (List<JoinedTree> Trees, ulong? Loaded) CollectTrees()
    {
        // IClientState has no LocalPlayer property in the installed Dalamud API. It is
        // injected to gate snapshots on a live client; IObjectTable.LocalPlayer is the
        // supported local-player identity source for this API version.
        if (_lifetime.IsCancellationRequested || !_clientState.IsLoggedIn ||
            _objects.LocalPlayer is not { Address: not 0 } localPlayer)
            return ([], 0);

        // In the same visit as the trees, so anything that loads later counts as a change.
        var loaded = LoadedResources.Read(_clientState.IsGPosing).Signature;
        // Without Penumbra the list is empty, and tried again until it is back.
        if (!_penumbra.Available)
            return ([], null);
        var trees = _penumbra.GetPlayerResourceTrees(withUiData: false);
        var resolvedPaths = _penumbra.GetPlayerResourcePaths();

        var treeEntries = trees
            .Select(entry => new TreeEntry(entry.Key, entry.Value, resolvedPaths.GetValueOrDefault(entry.Key)))
            .ToList();
        AddMissingOwnedTrees(treeEntries, localPlayer);
        if (trees.Count == 0 && HasDrawObject(localPlayer))
            throw new InvalidOperationException("Penumbra returned no resource tree for your character.");

        var joined = new List<JoinedTree>(treeEntries.Count);
        foreach (var (index, tree, paths) in treeEntries)
        {
            try
            {
                var candidate = _objects[index];
                if (candidate is null || candidate.Address == nint.Zero)
                {
                    ReportOnce("missing-candidate", "A Penumbra player-tree candidate was absent from the object table.");
                    continue;
                }

                if (!TryClassifyCandidate(candidate, localPlayer, out var category))
                    continue;

                // Your character is You; a minion, mount or summon keeps its game name.
                var name = category == ActorPresentationCategory.Player ? Actors.ActorLabels.You : candidate.Name.TextValue ?? "Unknown";
                joined.Add(new JoinedTree(index, candidate.Address, name, category, tree, paths,
                    HiddenGearOf(candidate), SlotSkinMaterialsOf(candidate), WornNamesOf(tree, candidate)));
            }
            catch (Exception e)
            {
                _log.Debug($"Could not join player resource tree for object {index}: {e.Message}");
            }
        }

        return (joined, loaded);
    }

    private void AddMissingOwnedTrees(List<TreeEntry> treeEntries, IGameObject localPlayer)
    {
        var existing = treeEntries.Select(entry => entry.ObjectIndex).ToHashSet();
        var missing = new List<ushort>();
        try
        {
            foreach (var candidate in _objects)
            {
                if (candidate is null || candidate.Address == nint.Zero ||
                    existing.Contains(candidate.ObjectIndex) ||
                    !IsSupportedOwnedObject(candidate) ||
                    !IsOwnedByLocalPlayer(candidate, localPlayer))
                    continue;

                missing.Add(candidate.ObjectIndex);
                existing.Add(candidate.ObjectIndex);
            }
        }
        catch (Exception e)
        {
            _log.Debug($"Could not enumerate owned objects for resource-tree fallback: {e.Message}");
            return;
        }

        if (missing.Count == 0)
            return;

        // Penumbra's per-object tree and path IPCs index Dalamud's object table, so these
        // rare recoveries (usually one mount or minion) stay in the framework visit.
        var indices = missing.ToArray();
        var recovered = _penumbra.GetResourceTrees(indices, withUiData: false);
        var recoveredPaths = _penumbra.GetResourcePaths(indices);
        for (var i = 0; i < missing.Count && i < recovered.Length; i++)
        {
            var recoveredTree = recovered[i];
            if (recoveredTree is not null)
                treeEntries.Add(new TreeEntry(missing[i], recoveredTree, i < recoveredPaths.Length ? recoveredPaths[i] : null));
        }
    }

    /// <summary> The gear models other gear hides on a character; none when it isn't drawn as a person. Call on the framework thread. </summary>
    private static unsafe HiddenGearModels HiddenGearOf(IGameObject candidate)
        => candidate is ICharacter && candidate.Address != nint.Zero
            ? ModelVisibility.HiddenGear(((NativeCharacter*)candidate.Address)->GetCharacterBase())
            : HiddenGearModels.None;

    /// <summary> A character's per-slot skin materials (<see cref="ModelVisibility.SlotSkinMaterials"/>); none when it isn't drawn as a person. Call on the framework thread. </summary>
    private static unsafe IReadOnlyDictionary<nint, nint> SlotSkinMaterialsOf(IGameObject candidate)
        => candidate is ICharacter && candidate.Address != nint.Zero
            ? ModelVisibility.SlotSkinMaterials(((NativeCharacter*)candidate.Address)->GetCharacterBase())
            : new Dictionary<nint, nint>();

    /// <summary> What the names of a character's rows need from its draw object. Call on the framework thread, in the visit that fetched the tree. </summary>
    private static unsafe WornNames WornNamesOf(ResourceTreeDto tree, IGameObject candidate)
        => candidate is ICharacter && candidate.Address != nint.Zero
            ? ResourceNames.Read(tree, ((NativeCharacter*)candidate.Address)->GetCharacterBase())
            : WornNames.None;

    private static unsafe bool HasDrawObject(IGameObject candidate)
        => ((NativeCharacter*)candidate.Address)->GetCharacterBase() != null;

    private static bool IsSupportedOwnedObject(IGameObject candidate)
        => candidate.ObjectKind is ObjectKind.Companion or ObjectKind.Mount or ObjectKind.FollowMount ||
           candidate is IBattleNpc { BattleNpcKind: BattleNpcSubKind.Pet };

    private static bool IsOwnedByLocalPlayer(IGameObject candidate, IGameObject localPlayer)
        => candidate.OwnerId == localPlayer.EntityId ||
           (localPlayer.GameObjectId <= uint.MaxValue && candidate.OwnerId == (uint)localPlayer.GameObjectId);

    private bool TryClassifyCandidate(
        IGameObject candidate,
        IGameObject localPlayer,
        out ActorPresentationCategory category)
    {
        if (candidate.ObjectIndex == localPlayer.ObjectIndex && candidate.Address == localPlayer.Address)
        {
            category = ActorPresentationCategory.Player;
            return true;
        }

        // GetPlayerResourceTrees is already scoped by Penumbra to the player and their
        // owned objects. Do not apply a second OwnerId filter here: minion and mount
        // entries can expose an owner representation that differs from the local
        // player's object-table identity even though Penumbra returned their tree.
        switch (candidate.ObjectKind)
        {
            case ObjectKind.Companion:
                category = ActorPresentationCategory.Minion;
                return true;
            case ObjectKind.Mount:
            case ObjectKind.FollowMount:
                category = ActorPresentationCategory.Mount;
                return true;
            case ObjectKind.BattleNpc when candidate is IBattleNpc { BattleNpcKind: BattleNpcSubKind.Pet }:
                category = ActorPresentationCategory.Summon;
                return true;
            default:
                ReportOnce($"unsupported:{candidate.ObjectKind}:{candidate.SubKind}", $"Omitting unsupported player-tree candidate {candidate.ObjectKind}/{candidate.SubKind}.");
                category = default;
                return false;
        }
    }

    private sealed record TreeEntry(
        ushort ObjectIndex,
        ResourceTreeDto Tree,
        Dictionary<string, HashSet<string>>? ResolvedPaths);

    private sealed record JoinedTree(
        ushort ObjectIndex,
        nint Address,
        string Name,
        ActorPresentationCategory Category,
        ResourceTreeDto Tree,
        Dictionary<string, HashSet<string>>? ResolvedPaths,
        HiddenGearModels HiddenGear,
        IReadOnlyDictionary<nint, nint> SlotSkinMaterials,
        WornNames Worn);

    /// <summary>
    /// Penumbra's tree DTO serializes its hierarchy and exposes a game path only when
    /// a node has exactly one possible path. The resource-path IPC walks the flat node
    /// set and retains every mapping, so use it to restore only missing, positively
    /// attributed model edit targets.
    /// </summary>
    /// <param name="hiddenFiles">Normalized files of models other gear hides (<see cref="HiddenGearModels.Files"/>), which are marked hidden.</param>
    internal static IReadOnlyList<ResourceNode> AddMissingResolvedModels(
        IReadOnlyList<ResourceNode> roots,
        Dictionary<string, HashSet<string>>? resolvedPaths,
        Func<string?, ResourceSource> attributeSource,
        IReadOnlySet<string>? hiddenFiles = null)
    {
        if (resolvedPaths is null || resolvedPaths.Count == 0)
            return roots;

        var represented = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in Flatten(roots))
        {
            if (IsModelPath(node.GamePath) && IsModelPath(node.ActualPath))
                represented.Add(ModelKey(node.ActualPath, node.GamePath));
        }

        var supplemented = new List<ResourceNode>();
        foreach (var (actualPath, gamePaths) in resolvedPaths)
        {
            if (!IsModelPath(actualPath))
                continue;

            var source = attributeSource(actualPath);
            var normalizedActualPath = NormalizeActualPath(actualPath, source.State);
            var safeModModel = source.State == ResourceSourceState.LoadedMod && Path.IsPathRooted(actualPath);
            var safeGameModel = source.State == ResourceSourceState.GameData &&
                                !Path.IsPathRooted(normalizedActualPath) &&
                                ModPaths.IsSafeGamePath(normalizedActualPath);
            if (!safeModModel && !safeGameModel)
                continue;
            var hidden = hiddenFiles?.Contains(PainterVisibility.NormalizePath(actualPath)) == true;

            foreach (var rawGamePath in gamePaths)
            {
                var gamePath = rawGamePath.Replace('\\', '/').TrimStart('/');
                if (!IsModelPath(gamePath) || !represented.Add(ModelKey(normalizedActualPath, gamePath)))
                    continue;

                var presentation = ResourcePresentation.For("Mdl", string.Empty, string.Empty, gamePath);
                supplemented.Add(new ResourceNode
                {
                    Type = "Mdl",
                    Icon = string.Empty,
                    Name = FileName(gamePath),
                    GamePath = gamePath,
                    ActualPath = normalizedActualPath,
                    Children = Array.Empty<ResourceNode>(),
                    SourceState = source.State,
                    SourceLabel = source.Label,
                    SourceModName = source.ModName,
                    SourceModDirectory = source.ModDirectory,
                    SourceModStableId = source.ModStableId,
                    SourceModRootPath = source.ModRootPath,
                    SourceRelativePath = source.State == ResourceSourceState.GameData
                        ? normalizedActualPath
                        : source.RelativePath,
                    SlotLabel = presentation.SlotLabel,
                    ResourceSection = presentation.Section,
                    SortOrder = presentation.SortOrder,
                    Hidden = hidden,
                });
            }
        }

        if (supplemented.Count == 0)
            return roots;

        return roots.Concat(supplemented)
            .OrderBy(node => SectionOrder(node.ResourceSection))
            .ThenBy(node => node.SortOrder)
            .ThenBy(node => node.GamePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsModelPath(string path)
        => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

    private static string ModelKey(string actualPath, string gamePath)
        => $"{actualPath.Replace('\\', '/')}\n{gamePath.Replace('\\', '/')}";

    private static string FileName(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? path : path[(separator + 1)..];
    }

    /// <summary> What On Screen lists: no models other gear hides, and without <paramref name="includeVanilla"/> no game files, keeping modded descendants. </summary>
    internal static IReadOnlyList<ResourceNode> ProjectVisibleResourceNodes(
        IEnumerable<ResourceNode> roots,
        bool includeVanilla)
        => roots.SelectMany(node => ProjectVisibleResourceNode(node, includeVanilla)).ToArray();

    private static IEnumerable<ResourceNode> ProjectVisibleResourceNode(
        ResourceNode node,
        bool includeVanilla)
    {
        if (node.Hidden)
            return [];
        if (includeVanilla)
            return [node];

        var children = ProjectVisibleResourceNodes(node.Children, false);
        if (node.SourceState == ResourceSourceState.GameData)
            return children;
        if (node.Children.Count > 0 && children.Count == 0 &&
            node.SourceState != ResourceSourceState.LoadedMod)
            return [];
        return [node with { Children = children }];
    }

    internal static string NormalizeActualPath(string actualPath, ResourceSourceState sourceState)
        => sourceState == ResourceSourceState.GameData
            ? PathRules.NormalizeGamePath(actualPath)
            : actualPath;

    private ResourceNode? CopyPrunedNode(ResourceNodeDto node, IReadOnlyDictionary<ResourceNodeDto, (string Name, string Icon)> names,
        HiddenGearModels hiddenGear, IReadOnlyDictionary<nint, nint> slotSkinMaterials)
    {
        // Penumbra lists a gear slot's skin material under its model, though none of the model's meshes use it.
        var skinMaterial = node.Type == ResourceType.Mdl ? slotSkinMaterials.GetValueOrDefault(node.ObjectAddress) : nint.Zero;
        var children = (node.Children ?? [])
            .Where(child => skinMaterial == nint.Zero || child.Type != ResourceType.Mtrl || child.ObjectAddress != skinMaterial)
            .Select(child => CopyPrunedNode(child, names, hiddenGear, slotSkinMaterials))
            .Where(child => child is not null)
            .Cast<ResourceNode>()
            .OrderBy(child => SectionOrder(child.ResourceSection))
            .ThenBy(child => child.SortOrder)
            .ToArray();
        var source = _sourceAttributor.AttributionFor(node.ActualPath);
        // A file outside every mod stays, as one of a preview: the character draws it.
        if (source.State == ResourceSourceState.SourceUnavailable && children.Length == 0)
            return null;

        var actualPath = NormalizeActualPath(node.ActualPath ?? string.Empty, source.State);
        var gamePath = PathRules.NormalizeGamePath(node.GamePath);
        var (name, icon) = names[node];
        var presentation = ResourcePresentation.For(node.Type.ToString(), name, icon, gamePath);
        return new ResourceNode
        {
            Type = node.Type.ToString(),
            Icon = icon,
            Name = name,
            GamePath = gamePath,
            ActualPath = actualPath,
            Children = children,
            SourceState = source.State,
            SourceLabel = source.Label,
            SourceModName = source.ModName,
            SourceModDirectory = source.ModDirectory,
            SourceModStableId = source.ModStableId,
            SourceModRootPath = source.ModRootPath,
            SourceRelativePath = source.State == ResourceSourceState.GameData
                ? actualPath
                : source.RelativePath,
            SlotLabel = presentation.SlotLabel,
            ResourceSection = presentation.Section,
            SortOrder = presentation.SortOrder,
            // A model node's object is the slot's render model.
            Hidden = node.Type == ResourceType.Mdl && hiddenGear.Models.Contains(node.ObjectAddress),
        };
    }

    private void ReportOnce(string key, string message)
    {
        lock (_reported)
        {
            if (!_reported.Add(key))
                return;
        }

        _log.Debug(message);
    }

    private static int SectionOrder(ResourceSection section)
        => section switch
        {
            ResourceSection.CharacterFeatures => 0,
            ResourceSection.Gear => 1,
            _ => 2,
        };

    private static IEnumerable<ResourceNode> Flatten(IEnumerable<ResourceNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
                yield return child;
        }
    }
}

/// <summary>
/// Presentation adapter for Penumbra's resource tree.  A resource's game-path
/// namespace is the authoritative discriminator: a human-body model is a linked
/// body/skin resource, not an equipped body-slot item.  Labels remain a fallback
/// only for equipment IMC nodes, whose paths deliberately do not encode a slot.
/// </summary>
internal static class ResourcePresentation
{
    public static (string SlotLabel, ResourceSection Section, int SortOrder) For(string type, string name, string icon, string gamePath)
    {
        var path = gamePath.Replace('\\', '/').ToLowerInvariant();
        if (path.Contains("/obj/face/")) return ("Face", ResourceSection.CharacterFeatures, 0);
        if (path.Contains("/obj/hair/")) return ("Hair", ResourceSection.CharacterFeatures, 1);
        if (path.Contains("/obj/zear/")) return ("Ears", ResourceSection.CharacterFeatures, 2);
        if (path.Contains("/obj/tail/")) return ("Tail", ResourceSection.CharacterFeatures, 3);

        // Penumbra shows all top-level trees, including these connector resources.
        // XIV Instant Edit intentionally keeps them out of Gear: they are not the model
        // occupying an equipment slot and are therefore listed under Other instead.
        if (path.StartsWith("chara/equipment/", StringComparison.Ordinal) ||
            path.StartsWith("chara/accessory/", StringComparison.Ordinal) ||
            path.StartsWith("chara/weapon/", StringComparison.Ordinal))
            return GearPresentation(path, name, icon, type);

        return (string.IsNullOrWhiteSpace(name) ? "Other" : name, ResourceSection.Other, int.MaxValue);
    }

    private static (string SlotLabel, ResourceSection Section, int SortOrder) GearPresentation(string path, string name, string icon, string type)
    {
        if (path.EndsWith("_met.mdl", StringComparison.Ordinal)) return ("Head", ResourceSection.Gear, 0);
        if (path.EndsWith("_top.mdl", StringComparison.Ordinal)) return ("Body", ResourceSection.Gear, 1);
        if (path.EndsWith("_glv.mdl", StringComparison.Ordinal)) return ("Hands", ResourceSection.Gear, 2);
        if (path.EndsWith("_dwn.mdl", StringComparison.Ordinal)) return ("Legs", ResourceSection.Gear, 3);
        if (path.EndsWith("_sho.mdl", StringComparison.Ordinal)) return ("Feet", ResourceSection.Gear, 4);
        if (path.EndsWith("_ear.mdl", StringComparison.Ordinal)) return ("Earrings", ResourceSection.Gear, 5);
        if (path.EndsWith("_nek.mdl", StringComparison.Ordinal)) return ("Necklace", ResourceSection.Gear, 6);
        if (path.EndsWith("_wrs.mdl", StringComparison.Ordinal)) return ("Bracelet", ResourceSection.Gear, 7);
        if (path.EndsWith("_rir.mdl", StringComparison.Ordinal)) return ("Right Ring", ResourceSection.Gear, 8);
        if (path.EndsWith("_ril.mdl", StringComparison.Ordinal)) return ("Left Ring", ResourceSection.Gear, 9);

        // IMC nodes have no slot suffix. Their UI name is the same metadata
        // Penumbra displays, so use it only inside a canonical gear namespace.
        var semantic = $"{name} {icon} {type}".ToLowerInvariant();
        if (Contains(semantic, "head")) return ("Head", ResourceSection.Gear, 0);
        if (Contains(semantic, "body")) return ("Body", ResourceSection.Gear, 1);
        if (Contains(semantic, "hand")) return ("Hands", ResourceSection.Gear, 2);
        if (Contains(semantic, "leg")) return ("Legs", ResourceSection.Gear, 3);
        if (Contains(semantic, "feet") || Contains(semantic, "foot")) return ("Feet", ResourceSection.Gear, 4);
        if (Contains(semantic, "earring")) return ("Earrings", ResourceSection.Gear, 5);
        if (Contains(semantic, "necklace") || Contains(semantic, "neck")) return ("Necklace", ResourceSection.Gear, 6);
        if (Contains(semantic, "bracelet") || Contains(semantic, "wrist")) return ("Bracelet", ResourceSection.Gear, 7);
        if (Contains(semantic, "right ring")) return ("Right Ring", ResourceSection.Gear, 8);
        if (Contains(semantic, "left ring")) return ("Left Ring", ResourceSection.Gear, 9);
        return ("Weapon", ResourceSection.Gear, 10);
    }

    private static bool Contains(string text, string value)
        => text.Contains(value, StringComparison.Ordinal);
}
