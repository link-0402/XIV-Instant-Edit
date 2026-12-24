using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Models;
using InstantEdit.Services.Heels;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.Painter;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using Lumina.Data;

namespace InstantEdit.Services.BodyParts;

/// <summary> A body or legs model the local player wears. </summary>
/// <param name="ModelFile">The drawn file, as <see cref="PainterVisibility.NormalizePath"/> writes it.</param>
/// <param name="Name">The mod it is from.</param>
/// <param name="Source">The mod file parts are added to; null when there is none.</param>
/// <param name="Blocked">Why nothing can be added to it; null when it can.</param>
internal sealed record WornBodyGear(HeelsSlot Slot, string ModelFile, string GamePath, string Name, PreviewSource? Source, byte[] Bytes, string? Blocked);

/// <summary> A part of the body mod on worn gear. </summary>
/// <param name="Blocked">Why it can't be added; null when it can.</param>
internal sealed record BodyPartOffer(WornBodyGear Gear, BodyPartMatch Match, string? Blocked)
{
    public string Id => $"{Match.Part.Key}@{Gear.Slot}";

    /// <summary>
    /// The other collections in use that load the same gear file but have no file for the part's material: the game hides a whole model
    /// when one of its materials is missing, so with the part the gear is gone there.
    /// </summary>
    public IReadOnlyList<string> HiddenIn { get; init; } = [];
}

/// <summary> What the worn gear has and misses of the body mod's parts. </summary>
/// <param name="BodyMod">The mod the bare body is from; null when it is the game's own.</param>
/// <param name="BodyHasParts">Whether that body has any piercings or pubes.</param>
internal sealed record BodyPartsCheck(ushort ObjectIndex, IReadOnlyList<WornBodyGear> Gear, IReadOnlyList<BodyPartOffer> Parts, string? BodyMod, bool BodyHasParts);

/// <param name="Entry">The save history's row, which undoes it; null when it has none.</param>
internal sealed record BodyPartsResult(IReadOnlyList<string> Parts, string ModName, bool Toggles, Guid? Entry, IReadOnlyList<string> Warnings)
{
    public bool Undone { get; init; }
}

/// <summary> The on/off options a save added to one mod, as its history row keeps them for the undo. </summary>
internal sealed record BodyPartToggles(string ModDirectory, string ModFolder, AddedToggles Added);

/// <summary>
/// Adds the piercings and pubes of the player's body mod to the body and legs gear they wear: finds what the gear leaves out
/// (<see cref="BodyPartFinder"/>) and writes it into the worn model's own mod file, with a backup. The mod can get options that turn each
/// part on or off.
/// </summary>
internal sealed class BodyPartsService(IFramework framework, IObjectTable objects, IDataManager data, PenumbraIpc penumbra, ModActivation activation,
    PreviewModWriter previewMods, ResourceSourceAttributor sources, IReadOnlyList<IPreviewModRegistry> previews, IPluginLog log) : IDisposable
{
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const int PollMilliseconds = 500;
    /// <summary> Body mods have tens of sizes; more files than this for one model aren't sizes. </summary>
    private const int MaxSizes = 64;
    private const string WaitForParts = "Wait until the body parts are added.";

    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _lock = new();
    private int _busy;
    private int _polling;
    private long _nextPoll;
    private IReadOnlyList<string>? _live;
    private BodyPartsCheck? _check;
    private BodyPartsResult? _last;
    private string? _lastError;

    public bool Busy => Volatile.Read(ref _busy) != 0;

    /// <summary> The last check; null before one, after an error and once its parts were added. </summary>
    public BodyPartsCheck? Checked
    {
        get { lock (_lock) return _check; }
    }

    /// <summary> What was added last; null after a new check. </summary>
    public BodyPartsResult? Last
    {
        get { lock (_lock) return _last; }
    }

    public string? LastError
    {
        get { lock (_lock) return _lastError; }
    }

    /// <summary> Whether the player wears other models than the ones checked. </summary>
    public bool OutfitChanged
    {
        get
        {
            lock (_lock)
                return _check is { } check && _live is { } live && !live.SequenceEqual(check.Gear.Select(gear => gear.ModelFile));
        }
    }

    public void Dispose() => _lifetime.Cancel();

    /// <summary> While the card shows a check: reads what the player wears twice a second, for <see cref="OutfitChanged"/>. </summary>
    public void Watch()
    {
        var now = Environment.TickCount64;
        if (now < _nextPoll || Interlocked.CompareExchange(ref _polling, 1, 0) != 0)
            return;
        _nextPoll = now + PollMilliseconds;
        _ = framework.RunOnFrameworkThread(() =>
        {
            try
            {
                var files = ReadLive(out _)?.Models.Select(model => model.File).ToList();
                lock (_lock)
                    _live = files;
            }
            catch (Exception e)
            {
                log.Debug(e, "Could not read the local player's gear models.");
            }
            finally
            {
                Interlocked.Exchange(ref _polling, 0);
            }
        });
    }

    /// <summary> Looks for the body mod's parts on the worn gear. False while the service is busy. </summary>
    public bool Check() => Start("Could not check the gear for body parts.", async token =>
    {
        var check = await CheckAsync(token).ConfigureAwait(false);
        lock (_lock)
            (_check, _last, _live) = (check, null, null);
    });

    /// <summary> Adds parts of the last check to their models. False while the service is busy. </summary>
    /// <param name="toggles">Whether the mod gets an option for each part.</param>
    public bool Add(IReadOnlyList<BodyPartOffer> parts, bool toggles)
    {
        var writing = false;
        return Checked is { } check && parts.Count > 0 && Start("Could not add the body parts.", async token =>
        {
            var result = await AddAsync(check, parts, toggles, () => writing = true, token).ConfigureAwait(false);
            lock (_lock)
                (_check, _last) = (null, result);
        }, keepCheck: () => !writing);
    }

    /// <param name="keepCheck">Whether the check still holds after a failure.</param>
    private bool Start(string failure, Func<CancellationToken, Task> run, Func<bool>? keepCheck = null)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return false;
        _ = Task.Run(async () =>
        {
            try
            {
                await run(_lifetime.Token).ConfigureAwait(false);
                lock (_lock)
                    _lastError = null;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                log.Warning(error, failure);
                lock (_lock)
                    (_check, _last, _lastError) = (keepCheck?.Invoke() == true ? _check : null, null, error.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
        return true;
    }

    private sealed record DrawnModel(HeelsSlot Slot, string File, uint Attributes, uint Shapes);

    private sealed record LiveBody(ushort ObjectIndex, IReadOnlyList<DrawnModel> Models);

    /// <summary> The local player's drawn body and legs models. Call on the framework thread. Null, with why, when there are none. </summary>
    private unsafe LiveBody? ReadLive(out string problem)
    {
        problem = "Your character isn't loaded.";
        if (objects.LocalPlayer is not { Address: not 0 } player)
            return null;
        var drawObject = ((Character*)player.Address)->GetCharacterBase();
        if (drawObject == null || drawObject->GetModelType() != CharacterBase.ModelType.Human)
        {
            problem = "Your character isn't drawn as a person right now.";
            return null;
        }
        if (!BodyPartRaces.Allowed(((Human*)drawObject)->RaceSexId))
        {
            problem = "Body parts aren't available for this race.";
            return null;
        }
        var models = new List<DrawnModel>();
        foreach (var slot in new[] { HeelsSlot.Top, HeelsSlot.Legs })
        {
            if (drawObject->Models == null || drawObject->SlotCount <= (int)slot)
                continue;
            var model = drawObject->Models[(int)slot];
            if (model == null || model->ModelResourceHandle == null || !ModelVisibility.IsDrawn(model))
                continue;
            models.Add(new DrawnModel(slot, PainterVisibility.NormalizePath(model->ModelResourceHandle->FileName.Utf8()),
                model->EnabledAttributeIndexMask, model->EnabledShapeKeyIndexMask));
        }
        problem = "Your character has no visible body or legs model right now.";
        return models.Count == 0 ? null : new LiveBody(player.ObjectIndex, models);
    }

    private async Task<BodyPartsCheck> CheckAsync(CancellationToken token)
    {
        var (live, resolved, collection) = await framework.RunOnFrameworkThread(() =>
        {
            var body = ReadLive(out var problem) ?? throw new InvalidOperationException(problem);
            return (body, penumbra.GetResourcePaths(body.ObjectIndex), penumbra.GetCollectionTargetOnFramework(body.ObjectIndex));
        }).ConfigureAwait(false);
        if (resolved is null || collection is null)
            throw new InvalidOperationException("Penumbra didn't answer. Check that it is on, then try again.");

        var gear = new List<WornBodyGear>();
        var worn = new List<WornGear?>();
        foreach (var model in live.Models)
        {
            var (actualPath, gamePath) = HeelsMeasure.Resolve(resolved, model.File, model.Slot)
                ?? throw new InvalidOperationException($"Penumbra doesn't list the {model.Slot.Name()} model your character is wearing. Redraw your character and try again.");
            token.ThrowIfCancellationRequested();
            var bytes = Read(actualPath) ?? throw new IOException($"Could not read {Path.GetFileName(actualPath)}.");
            var item = Describe(model, actualPath, gamePath, bytes);
            try
            {
                worn.Add(new WornGear(SkinModel.Read(bytes, model.Attributes, model.Shapes), SkinModel.Read(bytes)));
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                log.Debug(e, "Could not read the gear model {Path}.", actualPath);
                item = item with { Source = null, Blocked = item.Blocked ?? e.Message };
                worn.Add(null);
            }
            gear.Add(item);
        }

        // Gear is made for a race's body, whose skin sits elsewhere than another race's: each race's gear is matched with that race's body.
        var matches = new List<(WornBodyGear Gear, BodyPartMatch Match)>();
        var bodyMods = new List<string>();
        var hasParts = false;
        foreach (var race in gear.Where((_, i) => worn[i] is not null).GroupBy(item => BodyPartRaces.OfPath(item.GamePath)))
        {
            if (race.Key is not { } code || !BodyPartRaces.Allowed(code))
                continue;
            var sizes = new List<BodySize>();
            foreach (var legs in new[] { false, true })
            {
                token.ThrowIfCancellationRequested();
                var (mod, read) = await ReadBodyAsync(collection.Id, (legs ? PainterBodySlot.Legs : PainterBodySlot.Body).ModelPath(code), legs, token).ConfigureAwait(false);
                if (mod is not null && !bodyMods.Contains(mod))
                    bodyMods.Add(mod);
                sizes.AddRange(read);
            }
            hasParts |= sizes.Any(size => size.Parts.Count > 0);
            var items = race.ToList();
            matches.AddRange(BodyPartFinder.Find([.. items.Select(item => worn[gear.IndexOf(item)]!)], sizes).Select(match => (items[match.Gear], match)));
        }

        var materials = MaterialPaths(resolved, matches.Select(pair => pair.Match.Part.Material));
        var loaded = await LoadedMaterialsAsync(collection.Id, materials).ConfigureAwait(false);
        var others = await OtherCollectionsAsync(collection.Id, [.. matches.Select(pair => pair.Gear.Source).OfType<PreviewSource>().Distinct()], materials).ConfigureAwait(false);
        return new BodyPartsCheck(live.ObjectIndex, gear,
            [.. matches.Select(pair => new BodyPartOffer(pair.Gear, pair.Match, loaded.Contains(pair.Match.Part.Material) ? null : "Its material isn't loaded in your collection.")
            {
                HiddenIn = [.. others.Where(other => other.Gear.Contains(pair.Gear.GamePath) && !other.Materials.Contains(pair.Match.Part.Material)).Select(other => other.Name)],
            })],
            bodyMods.Count == 0 ? null : string.Join(" and ", bodyMods), hasParts);
    }

    private static bool IsUnreadable(Exception e) => e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException;

    private WornBodyGear Describe(DrawnModel model, string actualPath, string gamePath, byte[] bytes)
    {
        var source = sources.AttributionFor(actualPath);
        var name = source.ModName ?? source.ModDirectory ?? "game data";
        if (source.State != ResourceSourceState.LoadedMod || !Path.IsPathRooted(actualPath))
            return new WornBodyGear(model.Slot, model.File, gamePath, name, null, bytes,
                source.State == ResourceSourceState.GameData ? "This is a game file, which Instant Edit doesn't change." : "This model isn't from an installed mod.");
        if (source.ModDirectory is { } directory && previews.Any(store => store.HoldsMod(directory)))
            return new WornBodyGear(model.Slot, model.File, gamePath, name, null, bytes, "This model is part of a preview. Apply or discard it first.");
        return new WornBodyGear(model.Slot, model.File, gamePath, name, new PreviewSource
        {
            GamePath = gamePath,
            ActualPath = actualPath,
            State = source.State,
            ModName = source.ModName ?? string.Empty,
            ModDirectory = source.ModDirectory ?? string.Empty,
            ModRootPath = source.ModRootPath ?? string.Empty,
            RelativePath = (source.RelativePath ?? string.Empty).Replace('\\', '/'),
            ModStableId = source.ModStableId,
            Sha256 = PreviewSource.Hash(bytes),
        }, bytes, null);
    }

    /// <summary> The body mod's bare model in every size, the one in use first; none, without a mod, when the game's own is in use. </summary>
    private async Task<(string? Mod, IReadOnlyList<BodySize> Sizes)> ReadBodyAsync(Guid collection, string gamePath, bool legs, CancellationToken token)
    {
        var active = (await penumbra.ResolveCollectionPathsAsync(collection, [gamePath]).ConfigureAwait(false))[0];
        if (active is null || !Path.IsPathRooted(active))
            return (null, []);
        var source = sources.AttributionFor(active);
        var files = new List<(string File, string Name)> { (active, string.Empty) };
        if (source.State == ResourceSourceState.LoadedMod && source.ModRootPath is { Length: > 0 } root)
            try
            {
                files = BodySizeFiles(ModFolder(root), gamePath, active);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            {
                log.Debug(e, "Could not read the sizes of {Mod}.", source.ModDirectory ?? root);
            }

        var sizes = new BodySize?[Math.Min(files.Count, MaxSizes)];
        Parallel.For(0, sizes.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = token }, i =>
        {
            try
            {
                if (Read(files[i].File) is { } bytes)
                    sizes[i] = BodyPartFinder.ReadSize(bytes, files.Count > 1 ? files[i].Name : string.Empty, i == 0, legs);
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                log.Debug(e, "Could not read the body model {Path}.", files[i].File);
            }
        });
        return (source.ModName ?? source.ModDirectory ?? Path.GetFileName(active), [.. sizes.OfType<BodySize>()]);
    }

    /// <summary> Every file the mod's options have for a game path, with the option's name, the one in use first. </summary>
    internal static List<(string File, string Name)> BodySizeFiles(string modFolder, string gamePath, string active)
    {
        var files = new List<(string File, string Name)> { (active, string.Empty) };
        foreach (var container in ModMetadata.DataContainers(ModMetadata.LoadV4ModMetadata(modFolder)))
        {
            var name = ModJson.JsonString(container["Name"]) ?? string.Empty;
            foreach (var (path, value) in container["Files"] as JsonObject ?? [])
            {
                if (!string.Equals(PathRules.NormalizeGamePath(path), gamePath, StringComparison.OrdinalIgnoreCase) || ModJson.JsonString(value) is not { Length: > 0 } relative)
                    continue;
                var file = Path.GetFullPath(Path.Combine(modFolder, relative.Replace('\\', '/')));
                var known = files.FindIndex(other => string.Equals(Path.GetFullPath(other.File), file, StringComparison.OrdinalIgnoreCase));
                if (known >= 0)
                    files[known] = (files[known].File, files[known].Name.Length > 0 ? files[known].Name : name);
                else if (ModPaths.IsSafeModResourceFile(modFolder, file) && File.Exists(file))
                    files.Add((file, name));
            }
        }
        return files;
    }

    /// <summary> The materials' game paths in the skin folder the character uses, by the name models give them. </summary>
    private static List<(string Name, string Path)> MaterialPaths(IReadOnlyDictionary<string, HashSet<string>> resolved, IEnumerable<string> materials)
    {
        var folder = PainterSmallclothes.SkinFolder(resolved.Values.SelectMany(paths => paths));
        return [.. materials.Distinct().Select(name => (Name: name, Folder: folder ?? PainterSmallclothes.FolderOfName(name)))
            .Where(item => item.Folder is not null)
            .Select(item => (item.Name, Path: PainterSmallclothes.SkinMaterialPath(item.Name, item.Folder!)!))
            .Where(item => item.Path is not null)];
    }

    /// <summary> The materials a collection has a file for: the game hides a whole model when one of its materials is missing. </summary>
    private async Task<HashSet<string>> LoadedMaterialsAsync(Guid collection, IReadOnlyList<(string Name, string Path)> materials)
    {
        if (materials.Count == 0)
            return [];
        var files = await penumbra.ResolveCollectionPathsAsync(collection, [.. materials.Select(item => item.Path)]).ConfigureAwait(false);
        return [.. materials.Where((_, i) => files[i] is { } file && (Path.IsPathRooted(file) ? File.Exists(file) : data.FileExists(file))).Select(item => item.Name)];
    }

    /// <param name="Gear">The game paths of the worn gear this collection loads from the same files.</param>
    private sealed record OtherCollection(string Name, IReadOnlySet<string> Gear, IReadOnlySet<string> Materials);

    /// <summary> The other collections that load the same gear files, with the materials they have. Collections no one uses resolve nothing. </summary>
    private async Task<IReadOnlyList<OtherCollection>> OtherCollectionsAsync(Guid own, IReadOnlyList<PreviewSource> gear, IReadOnlyList<(string Name, string Path)> materials)
    {
        if (gear.Count == 0 || materials.Count == 0)
            return [];
        var collections = await framework.RunOnFrameworkThread(penumbra.CollectionsOnFramework).ConfigureAwait(false);
        var read = await Task.WhenAll(collections.Where(collection => collection.Key != own).Select(async collection =>
        {
            var files = await penumbra.ResolveCollectionPathsAsync(collection.Key, [.. gear.Select(source => source.GamePath)]).ConfigureAwait(false);
            var same = gear.Where((source, i) => files[i] is { } file && Path.IsPathRooted(file) &&
                string.Equals(Path.GetFullPath(file), Path.GetFullPath(source.ActualPath), StringComparison.OrdinalIgnoreCase)).Select(source => source.GamePath).ToHashSet();
            return same.Count == 0 ? null : new OtherCollection(collection.Value, same, await LoadedMaterialsAsync(collection.Key, materials).ConfigureAwait(false));
        })).ConfigureAwait(false);
        return [.. read.OfType<OtherCollection>()];
    }

    /// <param name="writing">Called once the models are made, before the first file changes.</param>
    private async Task<BodyPartsResult> AddAsync(BodyPartsCheck check, IReadOnlyList<BodyPartOffer> parts, bool toggles, Action writing, CancellationToken token)
    {
        var writes = new List<(PreviewSource Source, byte[] Bytes)>();
        foreach (var model in parts.GroupBy(part => part.Gear))
        {
            var source = model.Key.Source ?? throw new InvalidOperationException(model.Key.Blocked);
            writes.Add((source, BodyPartModel.Append(model.Key.Bytes, BodyPartFinder.Meshes(model.Select(part => part.Match), toggles), CharacterBase.MaterialsPerSlot)));
        }

        // Nothing is written once the plugin unloads.
        token.ThrowIfCancellationRequested();
        writing();
        var added = new List<BodyPartToggles>();
        var changed = new List<HistoryFile>();
        IReadOnlyList<string> warnings;
        try
        {
            var off = toggles ? await AddTogglesAsync(check.ObjectIndex, parts, added).ConfigureAwait(false) : [];
            warnings = [.. off.Select(option => $"\"{option}\" is off in Penumbra, so it doesn't show yet."),
                .. await previewMods.WritePreviewSourcesAsync(writes, check.ObjectIndex, "Check your gear again", changed: changed).ConfigureAwait(false)];
        }
        catch
        {
            foreach (var warning in await RemoveTogglesAsync(added).ConfigureAwait(false))
                log.Warning("Body parts: {Warning}", warning);
            throw;
        }

        HistoryEntry? entry = null;
        if (changed.Count > 0 && previewMods.History is { } history)
        {
            entry = HistoryEntries.Preview(new HistoryNote(HistorySource.BodyParts, "Added body parts"), changed, DateTimeOffset.UtcNow);
            if (added.Count > 0)
                entry.Record = JsonSerializer.Serialize(added);
            entry = history.Add(entry);
        }
        return new BodyPartsResult([.. parts.Select(part => part.Match.Part.Label)], string.Join(" and ", writes.Select(write => write.Source.ModName).Distinct()),
            toggles, entry?.Id, warnings);
    }

    /// <summary> Gives the mods an option per part before their models change, so the parts show as soon as the models do. </summary>
    /// <param name="added">Gets each mod's options as they are written.</param>
    /// <returns>The options that were there before and are off for this character.</returns>
    private async Task<IReadOnlyList<string>> AddTogglesAsync(ushort objectIndex, IReadOnlyList<BodyPartOffer> parts, List<BodyPartToggles> added)
    {
        foreach (var model in parts.GroupBy(part => part.Gear))
        {
            var source = model.Key.Source!;
            var folder = ModFolder(source.ModRootPath);
            var names = model.GroupBy(part => part.Match.Part.Attribute).ToDictionary(group => group.Key, group => group.First().Match.Part.Label);
            if (AttributeGroupService.AddAtrToggles(folder, source.GamePath, Path.GetRelativePath(folder, source.ActualPath), names, out var options) is { } error)
                throw new InvalidOperationException($"The on/off options couldn't be added: {error}");
            added.Add(new BodyPartToggles(source.ModDirectory, folder, options!));
        }
        var off = new List<string>();
        foreach (var mod in added.GroupBy(item => item.ModDirectory, StringComparer.OrdinalIgnoreCase))
            await framework.RunOnFrameworkThread(() =>
            {
                if (activation.ReloadModOnFramework(mod.Key) is { } failed)
                    throw new IOException(failed.Message);
                foreach (var item in mod)
                {
                    TurnOn(mod.Key, item.Added);
                    off.AddRange(KeptOff(objectIndex, mod.Key, item.Added));
                }
            }).ConfigureAwait(false);
        return off;
    }

    /// <summary> The options that were there before and are off for this character: they stay as the user set them, so their parts don't show. </summary>
    private IEnumerable<string> KeptOff(ushort objectIndex, string modDirectory, AddedToggles added)
    {
        if (added.Kept.Count == 0 || penumbra.GetCollectionTargetOnFramework(objectIndex) is not { } collection)
            return [];
        var (_, settings) = penumbra.GetCurrentModSettings.Invoke(collection.Id, modDirectory, string.Empty, false);
        return settings is { } current ? added.Kept.Except(current.Item3.GetValueOrDefault(added.Group) ?? []) : [];
    }

    /// <summary> Collections with their own settings for the mod keep an option that is new to a group off: a part just added should show. </summary>
    private void TurnOn(string modDirectory, AddedToggles added)
    {
        var settings = penumbra.GroupShrink;
        foreach (var collection in settings.Collections())
            if (settings.Own(collection, modDirectory) is { } own && own.Picks.TryGetValue(added.Group, out var picks) && added.Options.Except(picks).Any())
                settings.SetPicks(collection, modDirectory, added.Group, [.. picks.Union(added.Options)]);
    }

    private async Task<IReadOnlyList<string>> RemoveTogglesAsync(IReadOnlyList<BodyPartToggles> added)
    {
        var warnings = new List<string>();
        foreach (var mod in added.Reverse().GroupBy(item => item.ModDirectory, StringComparer.OrdinalIgnoreCase))
            try
            {
                foreach (var item in mod)
                    if (AttributeGroupService.RemoveAtrToggles(item.ModFolder, item.Added) is { } error)
                        warnings.Add($"The on/off options of {mod.Key} are still there: {error}");
                if (await framework.RunOnFrameworkThread(() => activation.ReloadModOnFramework(mod.Key)).ConfigureAwait(false) is { } failed)
                    warnings.Add(failed.Message);
            }
            catch (Exception error)
            {
                log.Warning(error, "Could not remove the body parts' on/off options.");
                warnings.Add($"The on/off options of {mod.Key} are still there: {error.Message}");
            }
        return warnings;
    }

    /// <summary> Why the save history can't undo added parts now; null when it can. </summary>
    public string? HistoryUndoBlock => Busy ? WaitForParts : null;

    /// <summary>
    /// The save history is about to undo a row: the service is busy until the returned end is called (once), told whether the files went back.
    /// Throws while the service is busy.
    /// </summary>
    public Action<bool, IReadOnlyList<string>> HistoryUndoStarting(HistoryEntry entry)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException(WaitForParts);
        var ended = 0;
        return (undone, warnings) =>
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
                return;
            lock (_lock)
                if (undone)
                {
                    // What was checked had the files as they were before the undo.
                    _check = null;
                    if (_last is { } last && last.Entry == entry.Id)
                        _last = last with { Undone = true, Warnings = warnings };
                }
            Interlocked.Exchange(ref _busy, 0);
        };
    }

    /// <summary> Takes back the on/off options a history row added, after its models went back. Returns warnings. </summary>
    public Task<IReadOnlyList<string>> UndoTogglesAsync(string record)
        => RemoveTogglesAsync(JsonSerializer.Deserialize<List<BodyPartToggles>>(record) ?? []);

    /// <summary> The folder with the mod's meta.json: a mod's files can sit in a Files folder beside it. </summary>
    private static string ModFolder(string root)
        => !File.Exists(Path.Combine(root, "meta.json")) && Directory.GetParent(root) is { } parent && File.Exists(Path.Combine(parent.FullName, "meta.json"))
            ? parent.FullName
            : root;

    private byte[]? Read(string path)
    {
        try
        {
            if (!Path.IsPathRooted(path))
                return data.GetFile<FileResource>(PathRules.NormalizeGamePath(path))?.Data;
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 and <= MaxFileBytes ? File.ReadAllBytes(info.FullName) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            log.Debug(e, "Could not read {Path} for the body parts.", path);
            return null;
        }
    }
}
