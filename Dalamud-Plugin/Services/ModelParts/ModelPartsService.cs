using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Studio;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using Lumina.Data;
using Penumbra.Api.Enums;
using ModFiles = InstantEdit.Studio.Services.Project.ModFiles;
using ModPaths = InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.ModelParts;

/// <summary> The model an On Screen row shows. </summary>
/// <param name="Resources">The game paths of its materials and textures, without a body mod's.</param>
internal sealed record ModelPartsTarget(int ObjectIndex, string GamePath, string ItemName, IReadOnlyList<string> Resources);

/// <summary> A model of an installed mod. </summary>
/// <param name="Folder">The folder with the mod's meta.json.</param>
/// <param name="Option">The option the model is used from.</param>
/// <param name="Groups">The groups a variant can join.</param>
/// <param name="GroupNames">Every group's name.</param>
/// <param name="OtherItems">How many other items use the model's files too.</param>
internal sealed record ModelPartsSource(string Directory, string Name, string Folder, OptionRef Option, IReadOnlyList<VariantGroup> Groups, IReadOnlyList<string> GroupNames, int OtherItems);

/// <summary> A model open in the Model parts window. </summary>
/// <param name="ActualPath">The file it is read from, or its game path.</param>
/// <param name="Mod">Null for the game's own model.</param>
internal sealed record ModelPartsItem(ModelPartsTarget Target, string ActualPath, string Hash, ItemModelFile File, ModelPartsDraft Draft, PartToggleState State, ModelPartsSource? Mod);

/// <param name="Entry">The save history's row, which undoes it; null when it has none.</param>
internal sealed record ModelPartsSaved(string Text, string? Entry, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads a worn model for the Model parts window, shows edits on the character through a temporary mod, and saves them into the mod or as a
/// new one. Nothing here touches the window's state; every call works on tasks.
/// </summary>
internal sealed class ModelPartsService(PenumbraIpc penumbra, SourceMods sources, ResourceSourceAttributor attributor, ModActivation activation, NewModWriter newMods,
    MaterialPreviewService preview, LookPicker picker, ModBackupStore backups, IReadOnlyList<IPreviewModRegistry> previews, IDataManager data, IObjectTable objects, IFramework framework,
    IPluginLog log, SemaphoreSlim exportGate, Func<string> cacheRoot, Func<string> author) : IDisposable
{
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const int ResolveAttempts = 10;
    private static readonly TimeSpan ResolveDelay = TimeSpan.FromMilliseconds(100);

    private readonly AttributeGroupService _attributes = new(data, log);
    private readonly CancellationTokenSource _lifetime = new();
    // The attributes of the previewed file, in its order, which the game's enabled attributes count in.
    private volatile IReadOnlyList<string> _previewAttributes = [];
    private volatile Task _showing = Task.CompletedTask;

    public bool Previewing => preview.Active;

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary> Reads the model the character's collection has for the row now. </summary>
    /// <exception cref="NotSupportedException">The model can't be edited here; the message is for the user.</exception>
    /// <exception cref="IOException">It can't be read; the message is for the user.</exception>
    public async Task<ModelPartsItem> ReadAsync(ModelPartsTarget target)
    {
        var collection = await penumbra.GetCollectionTargetAsync(target.ObjectIndex).ConfigureAwait(false)
            ?? throw new IOException("Your character's Penumbra collection is unavailable.");
        var actual = (await penumbra.ResolveCollectionPathsAsync(collection.Id, [target.GamePath]).ConfigureAwait(false))[0] ?? target.GamePath;
        await FrameworkThread.LeaveFrameworkThread();
        var bytes = Read(actual) ?? throw new IOException("The model can't be read.");
        ModelPartsFile file;
        try { file = new ModelPartsFile(bytes); }
        catch (InvalidDataException e)
        {
            log.Debug(e, "Could not read the parts of {Path}.", actual);
            throw new IOException("The model can't be read.");
        }

        ModelPartsSource? mod = null;
        JsonArray? manipulations = null;
        var modelFile = new ItemModelFile(PathNormalizer.GamePath(target.GamePath), string.Empty);
        if (Path.IsPathRooted(actual))
        {
            var source = attributor.AttributionFor(actual);
            if (source is not { State: ResourceSourceState.LoadedMod, ModDirectory: { Length: > 0 } directory, ModRootPath: { Length: > 0 } root })
                throw new IOException("This model isn't from an installed mod.");
            if (previews.Any(store => store.HoldsMod(directory)))
                throw new IOException("This model is part of a preview. Apply or discard it first.");
            var folder = ModFolder(root);
            if (!ModPaths.IsSafeModResourceFile(folder, actual))
                throw new IOException("This model isn't from an installed mod.");
            var picked = await framework.RunOnFrameworkThread(() => penumbra.GetCurrentModSettings.Invoke(collection.Id, directory, string.Empty, false).Item2?.Item3).ConfigureAwait(false);
            await FrameworkThread.LeaveFrameworkThread();
            modelFile = modelFile with { RelPath = Path.GetRelativePath(folder, actual).Replace('\\', '/') };
            var meta = LoadMeta(folder);
            try
            {
                mod = new ModelPartsSource(directory, source.ModName ?? directory, folder, ModelPartsMod.OptionOf(meta, modelFile, picked),
                    ModelPartsMod.Groups(meta, modelFile.GamePath), [.. meta.Groups.Select(group => group.Name)], ModelPartsMod.OtherItems(meta, modelFile.GamePath));
            }
            catch (InvalidOperationException e) { throw new IOException(e.Message); }
            manipulations = await sources.CaptureEffectiveManipulationsAsync(collection.Id, directory, folder, target.GamePath).ConfigureAwait(false);
            await FrameworkThread.LeaveFrameworkThread();
        }
        // Without a mod nothing in it says how the item's toggles are set: the game's own entry does.
        var variant = ItemEffectTarget.FromModel(modelFile.GamePath) is { } gear
            ? await framework.RunOnFrameworkThread(() => ItemEffectService.WornVariantOnFramework(objects, target.ObjectIndex, gear)).ConfigureAwait(false)
            : null;
        await FrameworkThread.LeaveFrameworkThread();
        var state = _attributes.ReadPartToggles(mod?.Folder, modelFile.GamePath, mod is null ? [] : manipulations, variant ?? 1);
        // A new letter is off in the other item's own settings, so the part would be gone there. A custom toggle just stays on.
        if (mod is { OtherItems: > 0 } && state is { RegularPrefix: not null, RegularProblem: null })
            state = state with { RegularProblem = "Another item uses this model too" };
        var draft = new ModelPartsDraft(file, state.Toggles, state.RegularPrefix, state.RegularProblem, state.Taken, state.Supported);
        return new ModelPartsItem(target, actual, PreviewSource.Hash(bytes), modelFile, draft, state, mod);
    }

    /// <summary> The mod's other model files of the item: its other sizes and races. </summary>
    public Task<IReadOnlyList<ItemModel>> ReadOthersAsync(ModelPartsItem item, CancellationToken token) => Task.Run<IReadOnlyList<ItemModel>>(() =>
    {
        if (item.Mod is not { } mod)
            return [];
        return Others(mod.Folder, item, token);
    }, token);

    private IReadOnlyList<ItemModel> Others(string folder, ModelPartsItem item, CancellationToken token)
    {
        return [.. ModelPartsMod.ItemFiles(LoadMeta(folder), item.File.GamePath).Where(file => !PathNormalizer.SameRel(file.RelPath, item.File.RelPath))
            .AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 4)).WithCancellation(token)
            .Select(file => new ItemModel(file, () => Open(folder, file), Tags(file)))];

        // A file that isn't there has no parts to keep.
        IReadOnlyCollection<string>? Tags(ItemModelFile file)
            => !File.Exists(PathNormalizer.ToDiskPath(folder, file.RelPath)) ? [] : Open(folder, file) is { } model ? item.Draft.TogglesOf(model) : null;
    }

    private ModelPartsFile? Open(string folder, ItemModelFile file)
    {
        try
        {
            return Read(PathNormalizer.ToDiskPath(folder, file.RelPath)) is { } bytes ? new ModelPartsFile(bytes) : null;
        }
        // A damaged file can fail anywhere; the others are still fine.
        catch (Exception e)
        {
            log.Debug(e, "Could not read the parts of {Path}.", file.RelPath);
            return null;
        }
    }

    private static PenumbraModMeta LoadMeta(string folder)
    {
        try
        {
            lock (ModFiles.Gate)
                return PenumbraModMeta.Load(folder);
        }
        catch (Exception e) when (e is InvalidDataException or Newtonsoft.Json.JsonException)
        {
            throw new IOException("The mod's meta.json can't be read.");
        }
    }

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
            log.Debug(e, "Could not read {Path} for the Model parts window.", path);
            return null;
        }
    }

    // ── On the character ─────────────────────────────────────────────────────

    /// <summary> Shows the model with only these parts. </summary>
    public Task ShowAsync(ModelPartsItem item, IReadOnlyList<ModelPartWrite> writes) => _showing = Task.Run(async () =>
    {
        var bytes = item.Draft.File.Write(writes);
        _previewAttributes = new ModelPartsFile(bytes).Attributes;
        await preview.ShowAsync(item.Target.ObjectIndex, new Dictionary<string, byte[]> { [item.Target.GamePath] = bytes }, _lifetime.Token).ConfigureAwait(false);
    });

    /// <summary> Takes the preview off; with <paramref name="redraw"/> the character at that index shows its own model again. </summary>
    public async Task StopAsync(int? redraw)
    {
        // One still on its way would show after the stop.
        await _showing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await preview.StopAsync(redraw).ConfigureAwait(false);
    }

    /// <summary> The model's parts where the character's pose puts them; null while the character doesn't show the model. Reads the pose at once on the framework thread. </summary>
    /// <param name="meshes">The meshes to pose, by their place in LOD 0; null for all.</param>
    public async Task<PosedParts?> PoseAsync(ModelPartsItem item, IReadOnlySet<int>? meshes)
    {
        var first = item.Draft.File.Mesh.Lod0MeshIndex;
        var previewed = preview.FileFor(item.Target.GamePath);
        var attributes = _previewAttributes;
        var posed = await picker.PoseAsync(item.Target.ObjectIndex, previewed is null ? [item.ActualPath] : [item.ActualPath, previewed], item.Target.GamePath, item.Draft.File.Mesh,
            meshes?.Select(mesh => mesh + first).ToHashSet()).ConfigureAwait(false);
        if (posed is null)
            return null;
        // An attribute the loaded file doesn't have yet switches nothing.
        var off = (posed.File == previewed ? attributes : item.Draft.File.Attributes).Where((_, bit) => bit < ModelPartsFile.MaxAttributes && (posed.Attributes & (1u << bit)) == 0);
        return new PosedParts(posed.Meshes.ToDictionary(mesh => mesh.Key - first, mesh => mesh.Value), off.ToHashSet(StringComparer.Ordinal));
    }

    // ── Saving ───────────────────────────────────────────────────────────────

    /// <summary> Saves the edit into the model's mod: over its file, or as an option at <paramref name="place"/>. </summary>
    /// <param name="all">Whether the other sizes and races get the same edit.</param>
    /// <exception cref="Exception">Nothing was saved.</exception>
    public async Task<ModelPartsSaved> SaveAsync(ModelPartsItem item, bool all, VariantPlace? place)
    {
        var mod = item.Mod ?? throw new InvalidOperationException("The game's own models can only be saved as a new mod.");
        await StopAsync(null).ConfigureAwait(false);
        WrittenVariant? variant = null;
        List<(string Group, string Option)> on = [];
        int files;
        string? entry;
        await exportGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            await FrameworkThread.LeaveFrameworkThread();
            if (!ModPaths.IsSafeModName(mod.Directory) || !Directory.Exists(mod.Folder))
                throw new IOException("The mod is no longer installed.");
            // An export may have changed the other files since the model was opened, and given one a tag a new toggle has.
            var others = Others(mod.Folder, item, _lifetime.Token);
            if (Read(item.ActualPath) is not { } bytes || PreviewSource.Hash(bytes) != item.Hash ||
                item.Draft.SavedToggles.Any(toggle => toggle.New && others.Any(other => other.Tags?.Contains(toggle.Tag) == true)))
                throw new IOException("The mod has changed since. Open the model again.");
            var save = ModelPartsMod.Plan(item.File, item.Draft, item.State, others, all);
            files = save.Changes.Count;
            var before = AttributeGroupService.PartOptions(mod.Folder, item.File.GamePath);
            using var backup = backups.Begin(mod.Folder, ModBackupStore.IdOf(mod.Folder), "Model parts", cacheRoot());
            if (place is null)
                ModelPartsMod.SaveOver(mod.Folder, backup, save);
            else
                variant = ModelPartsMod.SaveVariant(mod.Folder, backup, save, mod.Option, place);
            var unrecorded = backup.CommitDone();
            if (unrecorded is not null)
                log.Warning(unrecorded, "The backup of a model parts save couldn't be recorded.");
            entry = unrecorded is null ? backup.Entry.Id.ToString("N") : null;
            try
            {
                on = [.. AttributeGroupService.AddedPartOptions(mod.Folder, item.File.GamePath, before).Where(option => option.On).Select(option => (option.Group, option.Option))];
            }
            // The save is done, so this can't fail it.
            catch (Exception e) { log.Warning(e, "Could not read a saved mod's toggles again."); }
        }
        finally
        {
            exportGate.Release();
        }

        var warnings = await framework.RunOnFrameworkThread(() => ApplyOnFramework(item.Target.ObjectIndex, mod.Directory, on, variant)).ConfigureAwait(false);
        if (entry is null)
            warnings.Add(ModBackupStore.NotSaved);
        if (variant is not null)
            await LoadedAsync(item.Target, PathNormalizer.ToDiskPath(mod.Folder, variant.File.RelPath)).ConfigureAwait(false);
        if (await penumbra.RedrawObjectAsync(item.Target.ObjectIndex).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        var text = variant is not null ? $"Saved {variant.OptionName} in {variant.Group}" : files > 1 ? $"Saved {files} files" : "Saved";
        return new ModelPartsSaved(text, entry, warnings);
    }

    /// <summary> Lets Penumbra read the mod again, turns the new toggles on where the mod has settings of its own, and picks the variant for the character. </summary>
    private List<string> ApplyOnFramework(int objectIndex, string modDirectory, IReadOnlyList<(string Group, string Option)> on, WrittenVariant? variant)
    {
        var warnings = new List<string>();
        try
        {
            if (activation.ReloadModOnFramework(modDirectory, on) is { } failed)
            {
                warnings.Add(failed.Message);
                return warnings;
            }
            if (variant is not null &&
                (penumbra.GetCollectionTargetOnFramework(objectIndex) is not { } target ||
                 penumbra.TrySetModSetting.Invoke(target.Id, modDirectory, variant.Group, variant.OptionName) is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)))
                warnings.Add($"Pick {variant.OptionName} in Penumbra to see it.");
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not show saved model parts through Penumbra.");
            warnings.Add("Penumbra couldn't be reached. Reload the mod there.");
        }
        return warnings;
    }

    /// <summary> Waits a moment until the character's collection has a file for the model. </summary>
    private async Task LoadedAsync(ModelPartsTarget target, string file)
    {
        for (var attempt = 0; attempt < ResolveAttempts; attempt++)
        {
            if (await penumbra.GetCollectionTargetAsync(target.ObjectIndex).ConfigureAwait(false) is not { } collection ||
                PathRules.SamePhysicalPath((await penumbra.ResolveCollectionPathsAsync(collection.Id, [target.GamePath]).ConfigureAwait(false))[0], file))
                return;
            await Task.Delay(ResolveDelay, _lifetime.Token).ConfigureAwait(false);
        }
    }

    /// <summary> Saves the edit as a mod of its own, with the materials and textures its mod has for it, and turns it on for the character. </summary>
    /// <exception cref="Exception">Nothing was saved.</exception>
    public async Task<ModelPartsSaved> SaveNewModAsync(ModelPartsItem item, string name)
    {
        name = name.Trim();
        var index = item.Target.ObjectIndex;
        await StopAsync(null).ConfigureAwait(false);
        await FrameworkThread.LeaveFrameworkThread();
        if (Read(item.ActualPath) is not { } bytes || PreviewSource.Hash(bytes) != item.Hash)
            throw new IOException("The mod has changed since. Open the model again.");
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        JsonArray? manipulations = null;
        var missing = 0;
        if (item.Mod is { } mod)
        {
            var collection = await penumbra.GetCollectionTargetAsync(index).ConfigureAwait(false) ?? throw new IOException("Your character's Penumbra collection is unavailable.");
            manipulations = await sources.CaptureEffectiveManipulationsAsync(collection.Id, mod.Directory, mod.Folder, item.Target.GamePath).ConfigureAwait(false);
            var resolved = await penumbra.ResolveCollectionPathsAsync(collection.Id, item.Target.Resources).ConfigureAwait(false);
            await FrameworkThread.LeaveFrameworkThread();
            for (var i = 0; i < resolved.Length; i++)
            {
                // The rest comes from the game or another mod, as it does now.
                if (resolved[i] is not { } file || !Path.IsPathRooted(file) || !PathRules.IsPathWithin(Path.GetFullPath(file), mod.Folder))
                    continue;
                if (Read(file) is { } content)
                    files[item.Target.Resources[i]] = content;
                else
                    missing++;
            }
        }
        var save = ModelPartsMod.Plan(item.File, item.Draft, item.State, [], false);
        var warnings = (await newMods.CreateAsync(name, index, folder =>
            ModelPartsMod.CreateMod(folder, name, ModMetadata.AuthorOrDefault(author()), save, files, manipulations, item.Mod?.Folder)).ConfigureAwait(false)).ToList();
        if (missing > 0)
            warnings.Add(missing == 1 ? "A material or texture couldn't be copied." : $"{missing} materials and textures couldn't be copied.");
        if (await penumbra.RedrawObjectAsync(index).ConfigureAwait(false) is { } redraw)
            warnings.Add(redraw);
        return new ModelPartsSaved($"Saved new mod {name}", null, warnings);
    }

    public Task<string?> RedrawAsync(int objectIndex) => penumbra.RedrawObjectAsync(objectIndex);

    public void Dispose()
    {
        _lifetime.Cancel();
        preview.Dispose();
    }
}

/// <summary> A model's parts on the character. </summary>
/// <param name="Meshes">The posed vertices by the mesh's place in LOD 0.</param>
/// <param name="Off">The attributes the game has off: parts with one aren't drawn.</param>
internal sealed record PosedParts(IReadOnlyDictionary<int, System.Numerics.Vector3[]> Meshes, IReadOnlySet<string> Off);
