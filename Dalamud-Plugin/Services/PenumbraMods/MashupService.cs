using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Skeletons;
using Lumina.Data;
using static InstantEdit.Services.PenumbraMods.AttributeGroupService;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;
using static InstantEdit.Services.PenumbraMods.MashupPlanning;
using static InstantEdit.Services.PenumbraMods.ModCleanup;
using static InstantEdit.Services.PenumbraMods.ModFiles;
using static InstantEdit.Services.PenumbraMods.ModJson;
using static InstantEdit.Services.PenumbraMods.ModMetadata;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Builds a mashup: the exported model with the materials and textures each contributor's import
/// captured, as a group in the active mod or as a new mod.
/// </summary>
internal sealed class MashupService
{
    private readonly PenumbraIpc _ipc;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly SemaphoreSlim _exportGate;
    private readonly IDataManager _data;
    private readonly SourceMods _sources;
    private readonly ModActivation _activation;
    private readonly AttributeGroupService _attributes;
    private readonly EstEntryService _est;
    private readonly HairSkeletonService _hair;
    private readonly Func<string?> _author;

    public MashupService(PenumbraIpc ipc, IFramework framework, IPluginLog log, SemaphoreSlim exportGate, IDataManager data,
        SourceMods sources, ModActivation activation, AttributeGroupService attributes, EstEntryService est,
        HairSkeletonService hair, Func<string?>? author = null)
    {
        _author = author ?? (() => null);
        _ipc = ipc;
        _framework = framework;
        _log = log;
        _exportGate = exportGate;
        _data = data;
        _sources = sources;
        _activation = activation;
        _attributes = attributes;
        _est = est;
        _hair = hair;
    }

    public async Task<ExportResult> ApplyMashupAsync(
        InstantEditImportContext activeContext,
        IReadOnlyList<MashupContributor> contributors,
        MashupPlanResult plan,
        string exportedFile,
        string exportId,
        string destination,
        string name,
        bool bundleExternalDependencies = false,
        bool createAttributeGroups = false,
        IReadOnlyList<string>? attributeTags = null,
        IReadOnlyDictionary<string, int>? attributeMasks = null,
        IReadOnlyList<EstEntryRequest>? estEntries = null,
        HairSkeletonRequest? hairSkeleton = null)
    {
        if (!plan.Success || string.IsNullOrWhiteSpace(plan.Fingerprint) ||
            !IsSafeVariantGroupName(name) || exportId.Length is < 8 or > 128 ||
            destination is not ("active_mod" or "new_mod") ||
            !IsValidMashupContributorCount(destination, contributors.Count))
            return new ExportResult(false, ResultCode.InvalidMashup, "The mashup request is invalid.");
        if (contributors.All(item => item.Context.ContextId != activeContext.ContextId))
            return new ExportResult(false, ResultCode.InvalidMashup, "The active model must be included in the mashup.");
        if (contributors.Any(item => item.Context.ResourceManifest?.Version != ResourceDependencyManifest.CurrentVersion))
            return new ExportResult(false, ResultCode.MashupReimportRequired, "Re-import every contributing model before creating a mashup.");
        if (destination == "active_mod" &&
            (activeContext.DestinationState != InstantEditImportContext.ReadyDestination ||
             string.IsNullOrWhiteSpace(activeContext.SourceModDirectory) ||
             string.IsNullOrWhiteSpace(activeContext.TargetFilePath)))
            return new ExportResult(false, ResultCode.DestinationNotReady, "The active model has no Penumbra mod destination.");
        if (destination == "new_mod" &&
            activeContext.DestinationState is not (InstantEditImportContext.ReadyDestination or
                InstantEditImportContext.NewModRequiredDestination))
            return new ExportResult(false, ResultCode.DestinationNotReady, "The active model cannot create a Penumbra mashup mod.");
        if (contributors.Any(item => item.Context.DestinationState is not (
                InstantEditImportContext.ReadyDestination or InstantEditImportContext.NewModRequiredDestination)))
            return new ExportResult(false, ResultCode.DestinationNotReady, "A contributing model is not ready for mashup export.");
        // The mashup's model is new to its mod, so it has no hair skeleton or physics to keep.
        if (hairSkeleton?.KeepSkeleton == true)
            return new ExportResult(false, ResultCode.HairSkeletonFailed,
                destination == "active_mod" ? HairSkeletonFiles.NewOptionNeedsSkeleton : HairSkeletonFiles.NoSkeletonYet);
        if (hairSkeleton?.KeepPhysics == true)
            return new ExportResult(false, ResultCode.HairSkeletonFailed, HairSkeletonFiles.NoPhysicsYet);

        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SourceModTarget? activeTarget = null;
            if (destination == "active_mod")
            {
                var resolution = await _sources.ResolveSourceModTargetAsync(
                    activeContext.SourceModDirectory!,
                    activeContext.TargetFilePath!,
                    activeContext.SourceModRootPath,
                    activeContext.TargetRelativePath,
                    activeContext.SourceModStableId).ConfigureAwait(false);
                if (resolution.Target is null)
                    return new ExportResult(false, resolution.Code,
                        resolution.Error ?? "The active Penumbra mod is no longer available.");
                activeTarget = resolution.Target;
            }

            var modelBytes = await File.ReadAllBytesAsync(exportedFile).ConfigureAwait(false);
            var prepared = await PrepareMashupAsync(
                activeContext, contributors, plan, modelBytes, exportId, bundleExternalDependencies, activeTarget)
                .ConfigureAwait(false);
            if (prepared.Error is not null)
                return new ExportResult(false, prepared.Code, prepared.Error);

            if (createAttributeGroups && attributeTags is { Count: > 0 })
            {
                var attributeRoot = activeTarget?.Folder;
                var attributeError = attributeRoot is not null
                    ? ValidateAttributeGroups(attributeRoot, activeContext.ResolvedGamePath,
                        attributeTags, attributeMasks)
                    : ValidateAttributeGroupRequest(activeContext.ResolvedGamePath,
                        attributeTags, attributeMasks);
                if (attributeError is not null)
                    return new ExportResult(false, AttributeGroupErrorCode(attributeError),
                        AttributeGroupErrorMessage(attributeError));
            }

            var description = FormatMashupDescription(contributors, prepared.RequiredExternalMods);

            return destination == "active_mod"
                ? await CommitMashupToActiveModAsync(activeTarget!, activeContext, prepared, exportId, name, description,
                    createAttributeGroups, attributeTags, attributeMasks, estEntries, hairSkeleton)
                    .ConfigureAwait(false)
                : await CommitMashupToNewModAsync(activeContext, prepared, exportId, name, description,
                    createAttributeGroups, attributeTags, attributeMasks, estEntries, hairSkeleton)
                    .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.Error(e, "Failed to create Penumbra mashup.");
            return new ExportResult(false, ResultCode.MashupFailed, e.Message);
        }
        finally
        {
            _exportGate.Release();
        }
    }

    internal sealed record PreparedMashup(
        byte[] ModelBytes,
        Dictionary<string, byte[]> Files,
        Dictionary<string, string> Mappings,
        Dictionary<string, string> FileSwaps,
        IReadOnlyList<string> RequiredExternalMods,
        ResultCode Code = ResultCode.Accepted,
        string? Error = null,
        IReadOnlyList<PreparedMashupEntry>? Entries = null);

    internal sealed record PreparedMashupEntry(
        MashupContributor Contributor,
        MaterialDependency Material,
        MashupMaterialAssignment Assignment,
        bool BundleExternalDependencies,
        string? RelativeMaterialPath,
        IReadOnlyDictionary<string, string> TextureRewrites);

    private static ResourceDependencyManifest? BuildMashupResourceManifest(
        PreparedMashup prepared,
        string outputModDirectory,
        string outputModRoot,
        ModPathRemap? pathRemap,
        JsonArray? manipulations)
    {
        if (prepared.Entries is not { Count: > 0 })
            return null;

        var materials = new List<MaterialDependency>(prepared.Entries.Count);
        foreach (var entry in prepared.Entries)
        {
            SourceResourceLocator materialLocator;
            string materialGamePath;
            if (entry.RelativeMaterialPath is { } relativeMaterial)
            {
                if (!prepared.Files.TryGetValue(relativeMaterial, out var materialBytes))
                    return null;
                relativeMaterial = RemapOutputRelativePath(relativeMaterial, pathRemap);
                materialGamePath = NormalizeGamePath(entry.Assignment.GamePath);
                materialLocator = OutputResourceLocator(
                    materialGamePath, outputModDirectory, outputModRoot, relativeMaterial, materialBytes);
            }
            else
            {
                // Kept at its file (the active mod's, another mod's, or a game file it is swapped to): the
                // output model loads it from the plan's path, which differs from the file's only for a swap.
                materialGamePath = NormalizeGamePath(
                    entry.Assignment.PassThrough || string.IsNullOrEmpty(entry.Assignment.GamePath)
                        ? entry.Material.GamePath
                        : entry.Assignment.GamePath);
                materialLocator = entry.Material.Resource;
            }

            var textures = new List<TextureDependency>(entry.Material.Textures.Count);
            foreach (var texture in entry.Material.Textures)
            {
                var storedGamePath = entry.TextureRewrites.TryGetValue(
                    NormalizeGamePath(texture.StoredGamePath), out var rewrittenStoredPath)
                    ? NormalizeGamePath(rewrittenStoredPath)
                    : NormalizeGamePath(texture.StoredGamePath);
                var effectiveGamePath = Dx11TexturePath(storedGamePath, texture.Flags);
                var textureLocator = texture.Resource;

                if (TryGetGeneratedTexture(
                        prepared, texture, effectiveGamePath, pathRemap,
                        out var generatedGamePath, out var generatedRelativePath, out var generatedBytes))
                {
                    textureLocator = OutputResourceLocator(
                        generatedGamePath, outputModDirectory, outputModRoot, generatedRelativePath, generatedBytes);
                }
                else if (entry.TextureRewrites.ContainsKey(NormalizeGamePath(texture.StoredGamePath)))
                {
                    // A rewritten material without its corresponding generated
                    // texture would make the manifest appear valid while leaving
                    // the next mashup unable to read the resource.
                    return null;
                }

                textures.Add(texture with
                {
                    StoredGamePath = storedGamePath,
                    EffectiveGamePath = effectiveGamePath,
                    Resource = textureLocator,
                });
            }

            materials.Add(new MaterialDependency
            {
                ModelMaterial = NormalizeModelMaterial(entry.Assignment.Alias),
                GamePath = materialGamePath,
                Resource = materialLocator,
                Textures = textures,
            });
        }

        return new ResourceDependencyManifest
        {
            Materials = materials,
            Manipulations = CloneManipulations(manipulations),
        };
    }

    private static bool TryGetGeneratedTexture(
        PreparedMashup prepared,
        TextureDependency texture,
        string effectiveGamePath,
        ModPathRemap? pathRemap,
        out string generatedGamePath,
        out string generatedRelativePath,
        out byte[] generatedBytes)
    {
        var expectedHash = texture.Resource.Sha256;
        var possiblePaths = new[]
        {
            NormalizeGamePath(effectiveGamePath),
            NormalizeGamePath(texture.Resource.GamePath),
        };
        foreach (var gamePath in possiblePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!prepared.Mappings.TryGetValue(gamePath, out var relative) ||
                !prepared.Files.TryGetValue(relative, out var bytes) ||
                !relative.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(TextureFiles.Hash(bytes), expectedHash, StringComparison.OrdinalIgnoreCase))
                continue;

            generatedGamePath = gamePath;
            generatedRelativePath = RemapOutputRelativePath(relative, pathRemap);
            generatedBytes = bytes;
            return true;
        }

        generatedGamePath = string.Empty;
        generatedRelativePath = string.Empty;
        generatedBytes = Array.Empty<byte>();
        return false;
    }

    private static SourceResourceLocator OutputResourceLocator(
        string gamePath,
        string modDirectory,
        string modRoot,
        string relativePath,
        byte[] bytes)
        => new()
        {
            Kind = InstantEditImportContext.ModSource,
            GamePath = NormalizeGamePath(gamePath),
            SourceModDirectory = modDirectory,
            SourceModStableId = ReadModStableIdentifier(modRoot),
            SourceModRootPath = modRoot,
            SourceRelativePath = relativePath,
            Sha256 = TextureFiles.Hash(bytes).ToLowerInvariant(),
        };

    private static string RemapOutputRelativePath(string relativePath, ModPathRemap? pathRemap)
        => pathRemap?.RelativePaths.TryGetValue(relativePath, out var remapped) == true
            ? remapped
            : relativePath;

    internal async Task<PreparedMashup> PrepareMashupAsync(
        InstantEditImportContext activeContext,
        IReadOnlyList<MashupContributor> contributors,
        MashupPlanResult plan,
        byte[] modelBytes,
        string exportId,
        bool bundleExternalDependencies,
        SourceModTarget? activeTarget = null)
    {
        var existingActivePaths = activeTarget is not null
            ? ModOptionGroups.AllGamePaths(activeTarget.Folder)
            : new HashSet<string>(StringComparer.Ordinal);
        var activeFileMappings = activeTarget is not null
            ? ModOptionGroups.AllFileMappings(activeTarget.Folder)
            : new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
        var activeFileHashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // Reused only when every option of the mod serves this file at that path: another option's
        // different file there would otherwise show on the mashup whenever that option is on.
        bool ReusedFromActiveMod(SourceResourceLocator locator, string targetGamePath)
            => ShouldReuseActiveModFile(activeTarget?.Directory, existingActivePaths, locator, targetGamePath) &&
               ActiveModServesOnly(activeTarget!.Folder, activeFileMappings, targetGamePath, locator.Sha256,
                   activeFileHashes);
        bool LeftToActiveMod(MashupContributor contributor, TextureDependency texture)
            => ReusedFromActiveMod(texture.Resource, texture.EffectiveGamePath) ||
               FollowsActiveModOptions(activeContext.ContextId, contributor.Context.ContextId,
                   activeTarget?.Directory, existingActivePaths, texture);
        var expectedAliases = plan.Assignments
            .Select(item => NormalizeModelMaterial(item.Alias))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fileSwaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var participantDirectories = contributors
            .Select(item => item.Context.SourceModDirectory)
            .Where(IsSafeModName)
            .Select(item => item!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var externalDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var materialEntries = new List<(
            MashupContributor Contributor,
            MaterialDependency Material,
            MashupMaterialAssignment Assignment,
            bool BundleExternalDependencies)>();
        var preparedEntries = new List<PreparedMashupEntry>();

        foreach (var assignment in plan.Assignments)
        {
            var contributor = contributors.FirstOrDefault(item =>
                string.Equals(item.Context.ContextId, assignment.ContextId, StringComparison.Ordinal));
            if (assignment.PassThrough)
            {
                // Keep external pass-through mods listed in RequiredExternalMods / descriptions.
                var passThroughDependency = contributor?.Context.ResourceManifest?.Materials.FirstOrDefault(material =>
                    string.Equals(NormalizeModelMaterial(material.ModelMaterial), assignment.ModelMaterial,
                        StringComparison.OrdinalIgnoreCase));
                if (passThroughDependency is not null)
                {
                    AddExternalMashupDirectory(passThroughDependency.Resource, participantDirectories, externalDirectories);
                    foreach (var texture in passThroughDependency.Textures)
                        AddExternalMashupDirectory(texture.Resource, participantDirectories, externalDirectories);
                    // The output's manifest keeps it, so a mashup of the output finds it.
                    preparedEntries.Add(new PreparedMashupEntry(
                        contributor!,
                        passThroughDependency,
                        assignment,
                        false,
                        null,
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
                }
                continue;
            }
            if (contributor is null)
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupPlanMismatch,
                    "The material plan references an unknown model.");
            var manifest = contributor.Context.ResourceManifest!;
            var dependency = manifest.Materials.FirstOrDefault(material =>
                string.Equals(NormalizeModelMaterial(material.ModelMaterial), assignment.ModelMaterial,
                    StringComparison.OrdinalIgnoreCase));
            if (dependency is null)
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupReimportRequired,
                    $"Material {assignment.ModelMaterial} is missing from the saved dependencies. Re-import that model.");
            if (!IsValidMashupLocator(dependency.Resource, ".mtrl") || !IsConsistentMashupMaterial(dependency))
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupReimportRequired,
                    $"Material {assignment.ModelMaterial} has invalid source data. Re-import that model.");
            var bundleMaterialExternalDependencies = CanBundleExternalMashupDependencies(
                dependency, bundleExternalDependencies);
            foreach (var texture in dependency.Textures)
            {
                if (!IsValidMashupLocator(texture.Resource, ".tex"))
                    return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupReimportRequired,
                        $"Texture {texture.EffectiveGamePath} has invalid source data. Re-import that model.");
                if (!ShouldBundleMashupDependency(
                        participantDirectories, texture.Resource, bundleMaterialExternalDependencies))
                    AddExternalMashupDirectory(texture.Resource, participantDirectories, externalDirectories);
            }
            if (!ShouldBundleMashupDependency(
                    participantDirectories, dependency.Resource, bundleMaterialExternalDependencies))
                AddExternalMashupDirectory(dependency.Resource, participantDirectories, externalDirectories);
            materialEntries.Add((contributor, dependency, assignment, bundleMaterialExternalDependencies));
        }

        var actualAliases = MaterialPreviewBundleBuilder.ReadUsedModelMaterials(modelBytes)
            .Select(NormalizeModelMaterial)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expectedAliases.SetEquals(actualAliases))
            return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupModelMismatch,
                "The exported .mdl material aliases do not match the mashup plan.");

        var texturePhysicalByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var textureHashByGamePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Unbundled textures stay at their game paths (vanilla or external files the
        // materials keep loading), and active-mod textures already mapped in the target
        // mod stay under the target mod's existing options, so a retargeted texture must
        // not claim those paths.
        foreach (var entry in materialEntries)
            foreach (var texture in entry.Material.Textures)
                if (!ShouldBundleMashupDependency(
                        participantDirectories, texture.Resource, entry.BundleExternalDependencies) ||
                    ReusedFromActiveMod(texture.Resource, texture.EffectiveGamePath))
                    textureHashByGamePath.TryAdd(
                        NormalizeGamePath(texture.EffectiveGamePath), texture.Resource.Sha256.ToLowerInvariant());
        // Reserve every other path already mapped by the active mod (alternate options, color groups, etc.)
        // so retargeted incoming textures cannot silently shadow files outside the active manifest.
        foreach (var activePath in existingActivePaths)
            if (activePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                textureHashByGamePath.TryAdd(activePath, "<active-mod>");

        async Task<string?> BundleTextureAtOriginalPathAsync(TextureDependency texture)
        {
            var textureBytes = await ReadManifestResourceAsync(texture.Resource).ConfigureAwait(false);
            if (textureBytes is null)
                return $"Texture source changed or is missing: {texture.Resource.GamePath}. Re-import the model.";
            var hash = texture.Resource.Sha256.ToLowerInvariant();
            if (!texturePhysicalByHash.TryGetValue(hash, out var relativeTexture))
            {
                relativeTexture = $"Files/xiv-instant-edit/mashups/{exportId[..12]}/textures/{hash[..24]}.tex";
                texturePhysicalByHash[hash] = relativeTexture;
                files[relativeTexture] = textureBytes;
            }
            var gamePath = NormalizeGamePath(texture.Resource.GamePath);
            if (textureHashByGamePath.TryGetValue(gamePath, out var existingHash) &&
                !string.Equals(existingHash, hash, StringComparison.OrdinalIgnoreCase))
                return $"Different bundled textures target {gamePath}.";
            if (fileSwaps.ContainsKey(gamePath))
                return $"A bundled texture conflicts with a file swap at {gamePath}.";
            textureHashByGamePath[gamePath] = hash;
            mappings[gamePath] = relativeTexture;
            return null;
        }

        foreach (var entry in materialEntries)
        {
            var bundleMaterial = ShouldBundleMashupDependency(
                participantDirectories, entry.Material.Resource, entry.BundleExternalDependencies);
            if (!bundleMaterial)
            {
                var target = NormalizeGamePath(entry.Assignment.GamePath);
                // The file's own path: a mashup output's Context records a swapped game file under the swap's path.
                var source = NormalizeGamePath(entry.Material.Resource.GamePath);
                if (!string.Equals(target, source, StringComparison.OrdinalIgnoreCase))
                {
                    if (mappings.ContainsKey(target) ||
                        (fileSwaps.TryGetValue(target, out var existingSwap) &&
                         !string.Equals(existingSwap, source, StringComparison.OrdinalIgnoreCase)))
                        return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [],
                            ResultCode.MashupMaterialPathConflict, $"An unbundled material conflicts at {target}.");
                    fileSwaps[target] = source;
                }

                foreach (var texture in entry.Material.Textures.Where(texture =>
                             ShouldBundleMashupDependency(
                                 participantDirectories, texture.Resource, entry.BundleExternalDependencies) &&
                             !LeftToActiveMod(entry.Contributor, texture)))
                {
                    var textureError = await BundleTextureAtOriginalPathAsync(texture).ConfigureAwait(false);
                    if (textureError is not null)
                        return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [],
                            ResultCode.MashupTextureConflict, textureError);
                }
                preparedEntries.Add(new PreparedMashupEntry(
                    entry.Contributor,
                    entry.Material,
                    entry.Assignment,
                    entry.BundleExternalDependencies,
                    null,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
                continue;
            }

            // When saving into the active mod, keep the mod's own material and textures under
            // its existing options (such as color groups) instead of re-mapping copies at higher
            // priority in the new mashup group.
            if (ReusedFromActiveMod(entry.Material.Resource, entry.Assignment.GamePath) &&
                entry.Material.Textures.All(texture =>
                    !ShouldBundleMashupDependency(
                        participantDirectories, texture.Resource, entry.BundleExternalDependencies) ||
                    ReusedFromActiveMod(texture.Resource, texture.EffectiveGamePath)))
            {
                preparedEntries.Add(new PreparedMashupEntry(
                    entry.Contributor,
                    entry.Material,
                    entry.Assignment,
                    entry.BundleExternalDependencies,
                    null,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
                continue;
            }

            var materialBytes = await ReadManifestResourceAsync(entry.Material.Resource).ConfigureAwait(false);
            if (materialBytes is null)
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupSourceChanged,
                    $"Material source changed or is missing: {entry.Material.GamePath}. Re-import the model.");

            var rewrites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var usages = MaterialPreviewBundleBuilder.ReadTextureUsages(materialBytes);
            var indexedTextures = entry.Material.Textures
                .Select((texture, index) => (Texture: texture, Index: index))
                .GroupBy(item => NormalizeGamePath(item.Texture.StoredGamePath), StringComparer.OrdinalIgnoreCase);
            foreach (var storedGroup in indexedTextures)
            {
                var owned = storedGroup
                    .Where(item => ShouldBundleMashupDependency(
                        participantDirectories, item.Texture.Resource, entry.BundleExternalDependencies))
                    .ToArray();
                if (owned.Length > 0 && owned.Length == storedGroup.Count() &&
                    owned.All(item => ReusedFromActiveMod(item.Texture.Resource, item.Texture.EffectiveGamePath)))
                    continue;
                if (owned.Length != storedGroup.Count())
                {
                    foreach (var item in owned)
                    {
                        if (LeftToActiveMod(entry.Contributor, item.Texture))
                            continue;
                        var textureError = await BundleTextureAtOriginalPathAsync(item.Texture).ConfigureAwait(false);
                        if (textureError is not null)
                            return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [],
                                ResultCode.MashupTextureConflict, textureError);
                    }
                    continue;
                }

                var captured = new List<(TextureDependency Texture, int Index, string Hash, string Relative)>();
                foreach (var item in owned)
                {
                    var textureBytes = await ReadManifestResourceAsync(item.Texture.Resource).ConfigureAwait(false);
                    if (textureBytes is null)
                        return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupSourceChanged,
                            $"Texture source changed or is missing: {item.Texture.EffectiveGamePath}. Re-import the model.");
                    var hash = item.Texture.Resource.Sha256.ToLowerInvariant();
                    if (!texturePhysicalByHash.TryGetValue(hash, out var relativeTexture))
                    {
                        relativeTexture = $"Files/xiv-instant-edit/mashups/{exportId[..12]}/textures/{hash[..24]}.tex";
                        texturePhysicalByHash[hash] = relativeTexture;
                        files[relativeTexture] = textureBytes;
                    }
                    captured.Add((item.Texture, item.Index, hash, relativeTexture));
                }

                string storedAlias;
                try
                {
                    var usage = captured
                        .Select(item => item.Index < usages.Count ? usages[item.Index] : "other")
                        .FirstOrDefault(item => item != "other") ?? "other";
                    storedAlias = PlanMashupTexturePath(
                        activeContext.GamePath,
                        entry.Contributor.Context.GamePath,
                        storedGroup.Key,
                        entry.Assignment.Slot,
                        usage,
                        captured[0].Index,
                        captured.Select(item => (item.Texture.Flags, item.Hash)).ToArray(),
                        textureHashByGamePath,
                        mappings);
                    rewrites[storedGroup.Key] = storedAlias;
                }
                catch (Exception e)
                {
                    return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupTextureConflict,
                        $"Could not retarget texture {storedGroup.Key}: {e.Message}");
                }

                foreach (var item in captured)
                {
                    var effective = Dx11TexturePath(storedAlias, item.Texture.Flags);
                    if (textureHashByGamePath.TryGetValue(effective, out var existingHash) &&
                        !string.Equals(existingHash, item.Hash, StringComparison.OrdinalIgnoreCase))
                        return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupTextureConflict,
                            $"The generated texture path still conflicts: {effective}.");
                    textureHashByGamePath[effective] = item.Hash;
                    mappings[effective] = item.Relative;
                }
            }

            byte[] rewritten;
            try
            {
                rewritten = RewriteMaterialTexturePaths(materialBytes, rewrites);
            }
            catch (Exception e)
            {
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupMaterialRewriteFailed,
                    $"Could not rewrite {entry.Material.GamePath}: {e.Message}");
            }
            var relativeMaterial = ContentAddressedMashupMaterialPath(exportId, rewritten);
            if (files.TryGetValue(relativeMaterial, out var existingMaterial) &&
                !existingMaterial.AsSpan().SequenceEqual(rewritten))
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupMaterialHashConflict,
                    "Two rewritten materials produced the same file hash with different contents.");
            files[relativeMaterial] = rewritten;
            if (mappings.TryGetValue(entry.Assignment.GamePath, out var existingMapping) &&
                !string.Equals(existingMapping, relativeMaterial, StringComparison.Ordinal))
                return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupMaterialPathConflict,
                    $"More than one rewritten material targets {entry.Assignment.GamePath}.");
            mappings[entry.Assignment.GamePath] = relativeMaterial;
            preparedEntries.Add(new PreparedMashupEntry(
                entry.Contributor,
                entry.Material,
                entry.Assignment,
                entry.BundleExternalDependencies,
                relativeMaterial,
                rewrites));
        }

        var relativeModel = $"Files/xiv-instant-edit/mashups/{exportId[..12]}/model.mdl";
        files[relativeModel] = modelBytes;
        mappings[NormalizeGamePath(activeContext.GamePath)] = relativeModel;
        if (mappings.Keys.Any(fileSwaps.ContainsKey))
            return new PreparedMashup(modelBytes, files, mappings, fileSwaps, [], ResultCode.MashupMappingConflict,
                "A generated file mapping conflicts with a file swap.");
        IReadOnlyList<string> requiredExternalMods = externalDirectories.Count == 0
            ? []
            : await ResolveExternalMashupModNamesAsync(externalDirectories).ConfigureAwait(false);
        return new PreparedMashup(modelBytes, files, mappings, fileSwaps, requiredExternalMods,
            Entries: preparedEntries);
    }

    private async Task<IReadOnlyList<string>> ResolveExternalMashupModNamesAsync(
        IReadOnlyCollection<string> directories)
    {
        var mods = await _framework.RunOnFrameworkThread(_ipc.GetMods).ConfigureAwait(false);
        // The caller commits the mashup (writes, hashing) right after this returns.
        await LeaveFrameworkThread();
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        {
            var value = mods.FirstOrDefault(mod => string.Equals(
                mod.Directory, directory, StringComparison.OrdinalIgnoreCase))?.Name ?? directory;
            value = new string(value.Where(character => !char.IsControl(character)).ToArray())
                .Replace('"', '\'').Trim();
            if (!string.IsNullOrWhiteSpace(value))
                names.Add(value[..Math.Min(value.Length, 160)]);
        }
        return names.ToArray();
    }

    private static void AddExternalMashupDirectory(
        SourceResourceLocator locator,
        IReadOnlySet<string> participantDirectories,
        ISet<string> externalDirectories)
    {
        if (string.Equals(locator.Kind, InstantEditImportContext.ModSource, StringComparison.OrdinalIgnoreCase) &&
            IsSafeModName(locator.SourceModDirectory) &&
            !participantDirectories.Contains(locator.SourceModDirectory!))
            externalDirectories.Add(locator.SourceModDirectory!);
    }

    internal static bool ShouldReuseActiveModFile(
        string? activeModDirectory,
        IReadOnlySet<string> existingActivePaths,
        SourceResourceLocator locator,
        string targetGamePath)
    {
        if (string.IsNullOrWhiteSpace(activeModDirectory) ||
            !string.Equals(locator.Kind, InstantEditImportContext.ModSource, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(locator.SourceModDirectory, activeModDirectory, StringComparison.OrdinalIgnoreCase))
            return false;
        var normalizedTarget = NormalizeGamePath(targetGamePath);
        return string.Equals(NormalizeGamePath(locator.GamePath), normalizedTarget,
                   StringComparison.OrdinalIgnoreCase) &&
               existingActivePaths.Contains(normalizedTarget.ToLowerInvariant());
    }

    /// <summary>
    /// Whether a texture that keeps its game path in the mashup is the active model's own and mapped there by the
    /// active mod. The mod's options then colour the mashup as they colour the original model, whichever files they
    /// map. A part from another model was captured under one option, so it can't follow them.
    /// </summary>
    internal static bool FollowsActiveModOptions(
        string activeContextId,
        string contributorContextId,
        string? activeModDirectory,
        IReadOnlySet<string> existingActivePaths,
        TextureDependency texture)
        => string.Equals(activeContextId, contributorContextId, StringComparison.Ordinal) &&
           ShouldReuseActiveModFile(activeModDirectory, existingActivePaths, texture.Resource, texture.EffectiveGamePath);

    /// <summary>
    /// Whether every mapping of <paramref name="gamePath"/> in the mod, under any option, points at a file with
    /// <paramref name="sha256"/>. A swap, a missing or unsafe file, or a different file means the path can show
    /// something else, so the mashup can't rely on it.
    /// </summary>
    internal static bool ActiveModServesOnly(
        string modFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> fileMappings,
        string gamePath,
        string sha256,
        IDictionary<string, string?> hashCache)
    {
        if (!fileMappings.TryGetValue(NormalizeGamePath(gamePath).ToLowerInvariant(), out var relatives) ||
            relatives.Count == 0)
            return false;
        var root = Path.GetFullPath(modFolder);
        foreach (var relative in relatives)
        {
            if (relative is null)
                return false;
            if (!hashCache.TryGetValue(relative, out var hash))
            {
                hash = null;
                var file = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (IsPathWithin(file, root) && File.Exists(file) && !HasReparsePointInPath(root, file))
                    hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
                hashCache[relative] = hash;
            }
            if (!string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static bool ShouldBundleMashupDependency(
        IReadOnlySet<string> participantDirectories,
        SourceResourceLocator locator,
        bool bundleExternalDependencies)
        => string.Equals(locator.Kind, InstantEditImportContext.ModSource, StringComparison.OrdinalIgnoreCase) &&
           IsSafeModName(locator.SourceModDirectory) &&
           IsSafeRelativeResourcePath(locator.SourceRelativePath) &&
           (participantDirectories.Contains(locator.SourceModDirectory!) || bundleExternalDependencies);

    internal static bool CanBundleExternalMashupDependencies(
        MaterialDependency material,
        bool bundleExternalDependencies)
        => bundleExternalDependencies &&
           !MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial(material.ModelMaterial) &&
           !MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial(material.GamePath) &&
           !MaterialPreviewBundleBuilder.IsBodyOrGeneralMaterial(material.Resource.GamePath);

    internal static string ContentAddressedMashupMaterialPath(string exportId, byte[] materialBytes)
    {
        if (exportId.Length < 12 || materialBytes.Length == 0)
            throw new InvalidDataException("The mashup material path is invalid.");
        var hash = Convert.ToHexString(SHA256.HashData(materialBytes)).ToLowerInvariant();
        return $"Files/xiv-instant-edit/mashups/{exportId[..12]}/materials/{hash}.mtrl";
    }

    /// <summary>A file of the game's own data, or null when it has none at <paramref name="gamePath"/>.</summary>
    internal async Task<byte[]?> ReadGameFileAsync(string gamePath)
        => (await _data.GetFileAsync<FileResource>(gamePath, CancellationToken.None).ConfigureAwait(false))?.Data;

    private async Task<byte[]?> ReadManifestResourceAsync(SourceResourceLocator locator)
    {
        byte[]? bytes = null;
        if (locator.Kind == "game")
        {
            try
            {
                bytes = await ReadGameFileAsync(locator.GamePath).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _log.Debug(e, "Could not read mashup game resource {GamePath}.", locator.GamePath);
            }
        }
        else if (locator.Kind == "mod" && IsSafeModName(locator.SourceModDirectory) &&
                 IsSafeRelativeResourcePath(locator.SourceRelativePath))
        {
            var roots = await _sources.GetRegisteredManifestRootsAsync(
                locator.SourceModDirectory!, locator.SourceModStableId).ConfigureAwait(false);
            if (roots.Length == 0)
                return null;
            return await ReadVerifiedModManifestResourceAsync(locator, roots).ConfigureAwait(false);
        }

        if (bytes is not { Length: > 0 })
            return null;
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
        return string.Equals(actualHash, locator.Sha256, StringComparison.OrdinalIgnoreCase) ? bytes : null;
    }

    internal static async Task<byte[]?> ReadVerifiedModManifestResourceAsync(
        SourceResourceLocator locator,
        IEnumerable<string> authorizedRoots)
    {
        if (locator.Kind != "mod" || !IsSafeModName(locator.SourceModDirectory) ||
            !IsSafeRelativeResourcePath(locator.SourceRelativePath) ||
            locator.Sha256.Length != 64 || locator.Sha256.Any(character => !Uri.IsHexDigit(character)))
            return null;

        foreach (var candidate in authorizedRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var root = NormalizePhysicalPath(candidate);
            if (root is null || !Directory.Exists(root) ||
                (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                continue;

            var file = Path.GetFullPath(Path.Combine(
                root, locator.SourceRelativePath!.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathWithin(file, root) || !File.Exists(file) ||
                HasReparsePointInPath(root, file) ||
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                continue;

            var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
            if (string.Equals(actualHash, locator.Sha256, StringComparison.OrdinalIgnoreCase))
                return bytes;
        }

        return null;
    }

    private async Task<ExportResult> CommitMashupToActiveModAsync(
        SourceModTarget target,
        InstantEditImportContext activeContext,
        PreparedMashup prepared,
        string exportId,
        string requestedName,
        string description,
        bool createAttributeGroups,
        IReadOnlyList<string>? attributeTags,
        IReadOnlyDictionary<string, int>? attributeMasks,
        IReadOnlyList<EstEntryRequest>? estEntries,
        HairSkeletonRequest? hairSkeleton)
    {
        _ = LoadV4ModMetadata(target.Folder);
        var outputManipulations = createAttributeGroups && attributeTags is { Count: > 0 }
            ? ManipulationsWithAtrDefaults(
                activeContext.ResourceManifest?.Manipulations,
                activeContext.ResolvedGamePath,
                attributeTags)
            : CloneManipulations(activeContext.ResourceManifest?.Manipulations);
        // The group sits above every other group, so entries the mod already sets (its part toggles, IMC
        // options) would freeze there; the toggles' off defaults go to the mod's default data with the toggles.
        var groupManipulations = ModOptionGroups.ManipulationsMissingFromMod(activeContext.ResourceManifest?.Manipulations, target.Folder);
        var namespaceRelative = $"Files/xiv-instant-edit/mashups/{exportId[..12]}";
        var namespaceFolder = Path.Combine(target.Folder, namespaceRelative.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(namespaceFolder))
            return new ExportResult(false, ResultCode.MashupDestinationExists, "The mashup folder already exists.");
        var committed = false;
        ModPathRemap? pathRemap = null;
        var actualName = requestedName;
        try
        {
            foreach (var file in prepared.Files)
                WriteBytesAtomic(target.Folder, file.Key, file.Value);
            actualName = UniqueMashupGroupName(target.Folder, requestedName);
            var groupError = WriteMashupGroup(
                target.Folder,
                actualName,
                prepared.Mappings,
                description,
                groupManipulations,
                prepared.FileSwaps);
            if (groupError is not null)
                throw new InvalidDataException(groupError);
            committed = true;

            var warnings = ExternalMashupWarnings(prepared.RequiredExternalMods).ToList();
            // Only the group just written is laid out: the user's own mappings and files stay where they are.
            var cleanup = NormalizeAndDeduplicateMod(target.Folder, target.Directory, actualName);
            pathRemap = cleanup.PathRemap;
            warnings.AddRange(cleanup.Warnings);
            var mashupModel = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
            if (cleanup.PathRemap?.RelativePaths.TryGetValue(mashupModel, out var remappedMashupModel) == true)
                mashupModel = remappedMashupModel;
            // The mashup's toggles are its own share of the item's groups, keyed by its laid-out model file:
            // the original model's share stays, and exports into the mashup option keep this one.
            IReadOnlyList<(string Group, string Option)> turnOn = [];
            if (createAttributeGroups && attributeTags is { Count: > 0 })
                turnOn = _attributes.WriteExportGroups(target.Folder, activeContext.ResolvedGamePath, attributeTags,
                    attributeMasks, KnownManipulations(activeContext), warnings, mashupModel, ownShare: true);
            // The new group maps the model only now, so its hair skeleton can only be built after the write.
            if (hairSkeleton is not null)
            {
                var hair = await _hair.PrepareAsync(hairSkeleton, target.Folder, target.Directory, mashupModel)
                    .ConfigureAwait(false);
                if (hair.Error is not null)
                    warnings.Add(hair.Error);
                else
                    warnings.AddRange(_hair.TryApply(hair.Plan!, target.Folder, target.Directory, mashupModel));
            }
            warnings.AddRange(_est.TryUpdateEstEntries(target.Folder, target.Directory, mashupModel, estEntries));
            try
            {
                var reloadError = await _framework.RunOnFrameworkThread(
                    () => _activation.ReloadModOnFramework(target.Directory, turnOn)).ConfigureAwait(false);
                if (reloadError is not null)
                    warnings.Add(reloadError.Message);
                else
                {
                    var redraw = await _framework.RunOnFrameworkThread(
                        _activation.RedrawPlayerOwnedEntitiesOnFramework).ConfigureAwait(false);
                    if (redraw is not null)
                        warnings.Add(redraw);
                }
            }
            catch (Exception e)
            {
                warnings.Add($"The mashup was saved, but the Penumbra refresh failed: {e.Message}");
            }
            // The manifest below reads meta.json files.
            await LeaveFrameworkThread();
            var modelRelative = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
            if (cleanup.PathRemap?.RelativePaths.TryGetValue(modelRelative, out var remappedModel) == true)
                modelRelative = remappedModel;
            var modelPath = Path.Combine(target.Folder, modelRelative.Replace('/', Path.DirectorySeparatorChar));
            return new ExportResult(true,
                warnings.Count == 0 ? ResultCode.MashupApplied : ResultCode.MashupAppliedWithWarnings,
                $"Created mashup group {actualName} in {target.Directory}.", warnings, modelPath, actualName,
                cleanup.PathRemap, prepared.RequiredExternalMods,
                OutputModDirectory: target.Directory,
                OutputModRootPath: target.Folder,
                OutputTargetRelativePath: modelRelative,
                OutputResourceManifest: BuildMashupResourceManifest(
                    prepared, target.Directory, target.Folder, cleanup.PathRemap,
                    outputManipulations));
        }
        catch (Exception e)
        {
            if (!committed)
            {
                TryDeleteMashupNamespace(target.Folder, namespaceFolder);
                return new ExportResult(false, ResultCode.MashupWriteFailed, e.Message);
            }
            var modelRelative = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
            if (pathRemap?.RelativePaths.TryGetValue(modelRelative, out var remappedModel) == true)
                modelRelative = remappedModel;
            var modelPath = Path.Combine(target.Folder, modelRelative.Replace('/', Path.DirectorySeparatorChar));
            var warnings = ExternalMashupWarnings(prepared.RequiredExternalMods)
                .Append($"The mashup was saved, but the Penumbra refresh failed: {e.Message}")
                .ToArray();
            return new ExportResult(true, ResultCode.MashupAppliedWithWarnings,
                $"Created mashup group {actualName} in {target.Directory}.",
                warnings, modelPath, actualName, pathRemap, RequiredExternalMods: prepared.RequiredExternalMods,
                OutputModDirectory: target.Directory,
                OutputModRootPath: target.Folder,
                OutputTargetRelativePath: modelRelative,
                OutputResourceManifest: BuildMashupResourceManifest(
                    prepared, target.Directory, target.Folder, pathRemap,
                    outputManipulations));
        }
    }

    private async Task<ExportResult> CommitMashupToNewModAsync(
        InstantEditImportContext activeContext,
        PreparedMashup prepared,
        string exportId,
        string modName,
        string description,
        bool createAttributeGroups,
        IReadOnlyList<string>? attributeTags,
        IReadOnlyDictionary<string, int>? attributeMasks,
        IReadOnlyList<EstEntryRequest>? estEntries,
        HairSkeletonRequest? hairSkeleton)
    {
        if (!IsSafeNewModName(modName))
            return new ExportResult(false, ResultCode.InvalidModName, "The Penumbra mod name is invalid.");
        var root = await _framework.RunOnFrameworkThread(_ipc.GetModDirectory).ConfigureAwait(false);
        await LeaveFrameworkThread();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new ExportResult(false, ResultCode.PenumbraRootMissing, "The Penumbra mod folder is unavailable.");
        var modList = await _framework.RunOnFrameworkThread(() =>
            _ipc.TryGetModList(out var mods) ? mods : null).ConfigureAwait(false);
        if (modList is null)
            return new ExportResult(false, ResultCode.PenumbraUnavailable, "Could not retrieve the Penumbra mod list.");
        await LeaveFrameworkThread();
        var conflicts = modList.Keys.Any(key =>
            string.Equals(key, modName, StringComparison.OrdinalIgnoreCase));
        var finalFolder = Path.Combine(root, modName);
        if (conflicts || Directory.Exists(finalFolder) || File.Exists(finalFolder))
            return new ExportResult(false, ResultCode.MashupModExists, "A Penumbra mod or folder with this name already exists.");

        var outputManipulations = createAttributeGroups && attributeTags is { Count: > 0 }
            ? ManipulationsWithAtrDefaults(
                WithoutAtrToggles(activeContext.ResourceManifest?.Manipulations, activeContext.ResolvedGamePath),
                activeContext.ResolvedGamePath,
                attributeTags)
            : CloneManipulations(activeContext.ResourceManifest?.Manipulations);
        LeftoverTemps.SweepOnce(root);
        var staging = Path.Combine(root, $".instant-edit-mashup-{Guid.NewGuid():N}.tmp");
        var committed = false;
        ModPathRemap? pathRemap = null;
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var file in prepared.Files)
                WriteBytesAtomic(staging, file.Key, file.Value);
            WriteJsonAtomic(Path.Combine(staging, "meta.json"), CreateV4ModMetadata(
                modName,
                AuthorOrDefault(_author()),
                description,
                "",
                // The manipulations the staged mod is checked against below, not the source's raw ones: a source
                // exported before 2.0.0 keeps its hair/face toggles on the invalid Unknown slot, and staging those
                // as they are would never match the converted list this mashup reports.
                CreateMashupDefaultData(
                    prepared.Mappings,
                    outputManipulations,
                    prepared.FileSwaps)));
            if (createAttributeGroups && attributeTags is { Count: > 0 })
            {
                var attributeError = _attributes.WriteAttributeGroups(
                    staging, activeContext.ResolvedGamePath, attributeTags, attributeMasks,
                    KnownManipulations(activeContext));
                if (attributeError is not null)
                    throw new InvalidDataException(attributeError);
            }
            ValidateStagedMashupMod(
                staging,
                modName,
                prepared.Mappings,
                outputManipulations,
                prepared.FileSwaps);
            // Built in the staged mod, whose meta.json already has the identifier that keys the record,
            // so a rig that can't be built leaves no mod behind. Written once the mod is in place.
            HairSkeletonPlan? hairPlan = null;
            if (hairSkeleton is not null)
            {
                var hair = await _hair.PrepareAsync(hairSkeleton, staging, modName,
                    prepared.Mappings[NormalizeGamePath(activeContext.GamePath)]).ConfigureAwait(false);
                if (hair.Error is not null)
                {
                    TryDeleteMashupNamespace(root, staging);
                    return new ExportResult(false, ResultCode.HairSkeletonFailed, hair.Error);
                }
                hairPlan = hair.Plan;
            }
            Directory.Move(staging, finalFolder);
            committed = true;

            var warnings = ExternalMashupWarnings(prepared.RequiredExternalMods).ToList();
            warnings.AddRange(OffWarnings(PartOptions(finalFolder, activeContext.ResolvedGamePath)));
            var cleanup = NormalizeAndDeduplicateMod(finalFolder, modName);
            pathRemap = cleanup.PathRemap;
            warnings.AddRange(cleanup.Warnings);
            var mashupModel = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
            if (cleanup.PathRemap?.RelativePaths.TryGetValue(mashupModel, out var remappedMashupModel) == true)
                mashupModel = remappedMashupModel;
            // Cleanup may have moved the model. The plan's files are game paths, so only its model follows.
            if (hairPlan is not null)
                warnings.AddRange(_hair.TryApply(hairPlan with { Model = PathRules.NormalizeGamePath(mashupModel) },
                    finalFolder, modName, mashupModel));
            warnings.AddRange(_est.TryUpdateEstEntries(finalFolder, modName, mashupModel, estEntries));
            try
            {
                var addError = await _activation.AddNewModAsync(modName).ConfigureAwait(false);
                if (addError is not null)
                    warnings.Add(addError.Message);
                else
                {
                    // Enable it in the collection captured with the Context, like a new-mod export:
                    // the object index may belong to another actor, or none, by now.
                    var configure = activeContext.TargetCollectionId is { } collectionId && collectionId != Guid.Empty
                        ? await _activation.ConfigureModForCollectionAsync(
                            modName,
                            collectionId,
                            activeContext.TargetCollectionName ?? "the saved collection").ConfigureAwait(false)
                        : await _activation.ConfigureModAsync(modName, activeContext.ObjectIndex).ConfigureAwait(false);
                    if (!configure.Success)
                        warnings.Add(configure.Message);
                    else
                        warnings.AddRange(configure.WarningList);
                }
            }
            catch (Exception e)
            {
                warnings.Add($"The mashup mod was saved, but Penumbra setup failed: {e.Message}");
            }
            // The manifest below reads meta.json files.
            await LeaveFrameworkThread();
            var modelRelative = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
            if (cleanup.PathRemap?.RelativePaths.TryGetValue(modelRelative, out var remappedModel) == true)
                modelRelative = remappedModel;
            var modelPath = Path.Combine(finalFolder, modelRelative.Replace('/', Path.DirectorySeparatorChar));
            var stableId = ReadModStableIdentifier(finalFolder);
            return new ExportResult(true,
                warnings.Count == 0 ? ResultCode.MashupModCreated : ResultCode.MashupModCreatedWithWarnings,
                $"Created Penumbra mashup mod {modName}.", warnings, modelPath, modName,
                RequiredExternalMods: prepared.RequiredExternalMods,
                OutputModDirectory: modName,
                OutputModRootPath: finalFolder,
                OutputTargetRelativePath: modelRelative,
                OutputResourceManifest: BuildMashupResourceManifest(
                    prepared, modName, finalFolder, cleanup.PathRemap,
                    outputManipulations),
                OutputModStableId: stableId);
        }
        catch (Exception e)
        {
            if (Directory.Exists(staging))
                TryDeleteMashupNamespace(root, staging);
            if (committed)
            {
                var modelRelative = prepared.Mappings[NormalizeGamePath(activeContext.GamePath)];
                if (pathRemap?.RelativePaths.TryGetValue(modelRelative, out var remappedModel) == true)
                    modelRelative = remappedModel;
                var modelPath = Path.Combine(finalFolder, modelRelative.Replace('/', Path.DirectorySeparatorChar));
                var stableId = ReadModStableIdentifier(finalFolder);
                var warnings = ExternalMashupWarnings(prepared.RequiredExternalMods)
                    .Append($"The mashup mod was saved, but Penumbra setup failed: {e.Message}")
                    .ToArray();
                return new ExportResult(true, ResultCode.MashupModCreatedWithWarnings,
                    $"Created Penumbra mashup mod {modName}.",
                    warnings, modelPath, modName, pathRemap, RequiredExternalMods: prepared.RequiredExternalMods,
                    OutputModDirectory: modName,
                    OutputModRootPath: finalFolder,
                    OutputTargetRelativePath: modelRelative,
                    OutputResourceManifest: BuildMashupResourceManifest(
                        prepared, modName, finalFolder, pathRemap,
                        outputManipulations),
                    OutputModStableId: stableId);
            }
            return new ExportResult(false, ResultCode.MashupModCreateFailed, e.Message);
        }
    }

}
