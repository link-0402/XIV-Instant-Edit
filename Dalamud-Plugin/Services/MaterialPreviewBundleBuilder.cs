using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using InstantEdit.Services.PenumbraMods;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Structs;
using InstantEdit.Models;

namespace InstantEdit.Services;

public sealed record MaterialResourceCandidate(
    string GamePath,
    string ActualPath,
    string? SourceModDirectory = null,
    string? SourceModRootPath = null,
    string? SourceRelativePath = null,
    IReadOnlyList<string>? OptionMemberships = null,
    string? OptionLabel = null,
    Guid? SourceModStableId = null);

public sealed record MaterialPreviewBundleResult(string? ManifestPath, IReadOnlyList<string> Warnings)
{
    public string WarningSummary
        => Warnings.Count == 0 ? string.Empty : string.Join("; ", Warnings.Take(3)) + (Warnings.Count > 3 ? $" (+{Warnings.Count - 3} more)" : string.Empty);
}

public sealed record MaterialImportBundleResult(
    ResourceDependencyManifest? ResourceManifest,
    MaterialPreviewBundleResult? Preview,
    IReadOnlyList<string> DependencyWarnings);

/// <summary>
/// Builds a display-only material package from the exact resources resolved by Penumbra.
/// The HTTP bridge transports only the manifest path; all bundle paths are relative and
/// validated again by the Blender add-on.
/// </summary>
public sealed partial class MaterialPreviewBundleBuilder
{
    public const string Schema = "instant-edit.material-preview";
    public const int Version = 1;

    private const int MaxMaterials = 256;
    private const int MaxTextures = 1024;
    private const int MaxDimension = 8192;
    private const long MaxDecodedBytes = 512L * 1024 * 1024;
    private const long MaxMaterialBytes = 16L * 1024 * 1024;
    private const long MaxTextureBytes = 512L * 1024 * 1024;
    private const int MaxManifestBytes = 1024 * 1024;
    private static readonly Regex SharedBodyMaterial = new(
        @"^mt_c\d{4}b0001(?:_[a-z0-9_]+)?\.mtrl$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RacialMaterialName = new(
        @"^mt_c\d{4}(?<identity>.+\.mtrl)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Skin materials the game loads under a face or body id shifted by hundreds: second-clan faces (f0101-f0104)
    // for f0001-f0004 models, Au Ra b0101 skin (often another race code too) for b0001 names.
    private static readonly Regex ShiftedSkinMaterialName = new(
        @"^mt_c\d{4}(?<kind>[fb])\d{2}(?<id>\d{2})(?<rest>.*\.mtrl)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FaceModelPath = new(
        @"^chara/human/c\d{4}/obj/face/f\d{4}/",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FaceMaterialName = new(
        @"^mt_c\d{4}f\d{4}(?<rest>_.+\.mtrl)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly ResourceSourceAttributor? _sourceAttributor;

    public MaterialPreviewBundleBuilder(
        IDataManager data,
        IPluginLog log,
        ResourceSourceAttributor? sourceAttributor = null)
    {
        _data = data;
        _log = log;
        _sourceAttributor = sourceAttributor;
    }

    public async Task<MaterialImportBundleResult> BuildImportBundleAsync(
        byte[] modelBytes,
        string modelGamePath,
        IReadOnlyCollection<MaterialResourceCandidate> candidates,
        string bundleDirectory,
        bool buildPreview,
        bool excludeBodyAndGeneralMaterials,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? preferredOptionMemberships = null,
        IReadOnlyCollection<MaterialResourceCandidate>? previewCandidates = null)
    {
        var dependencyWarnings = new List<string>();
        var scopedCandidates = ScopeResourceCandidates(
            candidates, preferredOptionMemberships, dependencyWarnings);
        var resourceCache = new Dictionary<string, ResolvedResource?>(StringComparer.OrdinalIgnoreCase);
        var dependencies = await BuildDependencyManifestAsync(
            modelBytes, modelGamePath, scopedCandidates, resourceCache,
            dependencyWarnings, cancellationToken).ConfigureAwait(false);
        // The preview may read other resources than the dependencies, such as a vanilla model's
        // materials as a character wears them; the cache is keyed by game path, so it isn't shared then.
        var preview = buildPreview
            ? await BuildAsync(
                modelBytes, modelGamePath, previewCandidates ?? scopedCandidates, bundleDirectory,
                excludeBodyAndGeneralMaterials, previewCandidates is null ? resourceCache : null,
                cancellationToken).ConfigureAwait(false)
            : null;
        return new MaterialImportBundleResult(dependencies, preview, dependencyWarnings);
    }

    private async Task<ResourceDependencyManifest?> BuildDependencyManifestAsync(
        byte[] modelBytes,
        string modelGamePath,
        IReadOnlyCollection<MaterialResourceCandidate> candidates,
        Dictionary<string, ResolvedResource?> resourceCache,
        List<string> warnings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var resources = BuildResourceMap(candidates, warnings);
            var materialNames = ReadUsedModelMaterials(modelBytes)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxMaterials + 1)
                .ToArray();
            if (materialNames.Length is 0 or > MaxMaterials)
                return null;

            var materials = new List<MaterialDependency>(materialNames.Length);
            foreach (var modelMaterial in materialNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var materialPath = ResolveMaterialPath(modelGamePath, modelMaterial, resources, warnings);
                if (materialPath is null)
                {
                    _log.Warning("Mashup capture could not resolve model material {Material} for {ModelPath}.",
                        modelMaterial, modelGamePath);
                    return null;
                }
                var resolvedMaterial = await ResolveResourceAsync(
                    materialPath, resources, MaxMaterialBytes, resourceCache, cancellationToken).ConfigureAwait(false);
                if (resolvedMaterial is null)
                {
                    warnings.Add($"Could not read material: {materialPath}");
                    return null;
                }
                var mtrl = LooseLuminaFile.Load<MtrlFile>(resolvedMaterial.Value.Bytes);
                var materialLocator = CreateLocator(materialPath, resolvedMaterial.Value, candidates);
                if (materialLocator is null)
                {
                    warnings.Add($"Could not record the source of material: {materialPath}");
                    return null;
                }

                var textures = new List<TextureDependency>();
                foreach (var textureOffset in mtrl.TextureOffsets)
                {
                    var storedPath = NormaliseGamePath(ReadString(mtrl.Strings, textureOffset.Offset));
                    if (!IsSafeGameResourcePath(storedPath, ".tex"))
                    {
                        warnings.Add($"Material has an invalid texture path: {storedPath}");
                        return null;
                    }
                    var effectivePath = Dx11TexturePath(storedPath, textureOffset.Flags);
                    var resourceGamePath = effectivePath;
                    var resolvedTexture = await ResolveResourceAsync(
                        effectivePath, resources, MaxTextureBytes, resourceCache, cancellationToken).ConfigureAwait(false);
                    if (resolvedTexture is null &&
                        !effectivePath.Equals(storedPath, StringComparison.OrdinalIgnoreCase) &&
                        !resources.ContainsKey(effectivePath))
                    {
                        resolvedTexture = await ResolveResourceAsync(
                            storedPath, resources, MaxTextureBytes, resourceCache, cancellationToken).ConfigureAwait(false);
                        resourceGamePath = storedPath;
                    }
                    if (resolvedTexture is null)
                    {
                        warnings.Add($"Could not read texture: {effectivePath}");
                        return null;
                    }
                    var textureLocator = CreateLocator(resourceGamePath, resolvedTexture.Value, candidates);
                    if (textureLocator is null)
                    {
                        warnings.Add($"Could not record the source of texture: {resourceGamePath}");
                        return null;
                    }
                    textures.Add(new TextureDependency
                    {
                        StoredGamePath = storedPath,
                        EffectiveGamePath = effectivePath,
                        Flags = textureOffset.Flags,
                        Resource = textureLocator,
                    });
                }

                materials.Add(new MaterialDependency
                {
                    ModelMaterial = modelMaterial,
                    GamePath = materialPath,
                    Resource = materialLocator,
                    Textures = textures,
                });
            }

            return new ResourceDependencyManifest
            {
                Materials = materials,
                Manipulations = new System.Text.Json.Nodes.JsonArray(),
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Warning(e, "Could not capture mashup resource dependencies.");
            warnings.Add($"Could not collect dependencies: {e.Message}");
            return null;
        }
    }

    internal static IReadOnlyList<MaterialResourceCandidate> ScopeResourceCandidates(
        IReadOnlyCollection<MaterialResourceCandidate> candidates,
        IReadOnlyCollection<string>? preferredOptionMemberships,
        ICollection<string> warnings)
    {
        if (preferredOptionMemberships is null)
            return candidates.ToArray();

        var preferred = preferredOptionMemberships.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scoped = new List<MaterialResourceCandidate>();
        foreach (var group in candidates.GroupBy(
                     candidate => NormaliseGamePath(candidate.GamePath),
                     StringComparer.OrdinalIgnoreCase))
        {
            var unique = group
                .GroupBy(candidate => candidate.ActualPath, StringComparer.OrdinalIgnoreCase)
                .Select(items => items.First())
                .ToArray();
            var selected = unique.Where(candidate =>
                    candidate.OptionMemberships?.Any(preferred.Contains) == true)
                .ToArray();
            if (selected.Length == 0)
                selected = unique.Where(candidate =>
                        candidate.OptionMemberships?.Contains("default", StringComparer.OrdinalIgnoreCase) == true)
                    .ToArray();
            if (selected.Length == 0)
                selected = unique.Where(candidate => candidate.OptionMemberships is null ||
                                                      candidate.OptionMemberships.Count == 0)
                    .ToArray();

            if (selected.Length > 1)
            {
                var labels = selected
                    .Select(candidate => string.IsNullOrWhiteSpace(candidate.OptionLabel)
                        ? "Unmapped"
                        : candidate.OptionLabel!)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                warnings.Add(
                    $"Multiple files match {group.Key} in options: {string.Join(", ", labels)}");
            }
            scoped.AddRange(selected);
        }
        return scoped;
    }

    private async Task<MaterialPreviewBundleResult> BuildAsync(
        byte[] modelBytes,
        string modelGamePath,
        IReadOnlyCollection<MaterialResourceCandidate> candidates,
        string bundleDirectory,
        bool excludeBodyAndGeneralMaterials = false,
        Dictionary<string, ResolvedResource?>? resourceCache = null,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        try
        {
            Directory.CreateDirectory(bundleDirectory);
            var textureDirectory = Path.Combine(bundleDirectory, "textures");
            Directory.CreateDirectory(textureDirectory);

            var resources = BuildResourceMap(candidates, warnings);
            var materialNames = ReadUsedModelMaterials(modelBytes)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxMaterials + 1)
                .ToArray();
            if (materialNames.Length > MaxMaterials)
                throw new InvalidDataException($"The model uses more than {MaxMaterials} materials.");
            var excludedMaterials = excludeBodyAndGeneralMaterials
                ? materialNames.Where(IsBodyOrGeneralMaterial).ToArray()
                : [];
            var excludedMaterialKeys = excludedMaterials.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var manifestMaterials = new List<(string ModelMaterial, object Entry)>();
            var textureCount = 0;
            long decodedBytes = 0;
            var writtenTextures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var modelMaterial in materialNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (excludedMaterialKeys.Contains(modelMaterial))
                    continue;
                var materialPath = ResolveMaterialPath(modelGamePath, modelMaterial, resources, warnings);
                if (materialPath is null)
                    continue;

                var materialBytes = await ReadResourceAsync(
                    materialPath, resources, MaxMaterialBytes, resourceCache, cancellationToken).ConfigureAwait(false);
                if (materialBytes is null)
                {
                    warnings.Add($"Material not found: {FileName(modelMaterial)}");
                    continue;
                }

                MtrlFile mtrl;
                MaterialMetadata metadata;
                try
                {
                    mtrl = LooseLuminaFile.Load<MtrlFile>(materialBytes);
                    metadata = ReadMaterialMetadata(materialBytes, mtrl);
                }
                catch (Exception e)
                {
                    warnings.Add($"Could not read {FileName(modelMaterial)}: {e.Message}");
                    continue;
                }

                var textures = new List<object>();
                foreach (var sampler in metadata.Samplers)
                {
                    if (sampler.TextureIndex == byte.MaxValue || sampler.TextureIndex >= mtrl.TextureOffsets.Length)
                        continue;
                    if (++textureCount > MaxTextures)
                    {
                        warnings.Add($"Texture limit of {MaxTextures} reached.");
                        break;
                    }

                    var textureOffset = mtrl.TextureOffsets[sampler.TextureIndex];
                    var logicalPath = ReadString(mtrl.Strings, textureOffset.Offset);
                    if (!IsSafeGameResourcePath(logicalPath, ".tex"))
                    {
                        warnings.Add($"Invalid texture path in {FileName(modelMaterial)}.");
                        continue;
                    }
                    var resolvedTexturePath = Dx11TexturePath(logicalPath, textureOffset.Flags);
                    var textureBytes = await ReadResourceAsync(
                            resolvedTexturePath, resources, MaxTextureBytes, resourceCache, cancellationToken).ConfigureAwait(false)
                        ?? (resolvedTexturePath.Equals(logicalPath, StringComparison.OrdinalIgnoreCase) || resources.ContainsKey(resolvedTexturePath)
                            ? null
                            : await ReadResourceAsync(
                                logicalPath, resources, MaxTextureBytes, resourceCache, cancellationToken).ConfigureAwait(false));
                    if (textureBytes is null)
                    {
                        warnings.Add($"Texture not found: {FileName(logicalPath)}");
                        continue;
                    }

                    try
                    {
                        var tex = LooseLuminaFile.Load<TexFile>(TextureFiles.NormalizeMipOffsets(textureBytes));
                        var width = (int)tex.Header.Width;
                        var height = (int)tex.Header.Height;
                        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension)
                            throw new InvalidDataException("texture size is not supported");
                        var rgba = tex.GetRgbaImageData();
                        var expected = checked(width * height * 4);
                        if (rgba.Length != expected)
                            throw new InvalidDataException("unexpected texture size");
                        decodedBytes += rgba.Length;
                        if (decodedBytes > MaxDecodedBytes)
                            throw new InvalidDataException("preview textures exceed 512 MiB");

                        var hash = Convert.ToHexString(SHA256.HashData(rgba)).ToLowerInvariant();
                        if (!writtenTextures.TryGetValue(hash, out var relativeFile))
                        {
                            relativeFile = $"textures/{hash}.rgba";
                            await File.WriteAllBytesAsync(Path.Combine(bundleDirectory, relativeFile.Replace('/', Path.DirectorySeparatorChar)), rgba, cancellationToken).ConfigureAwait(false);
                            writtenTextures.Add(hash, relativeFile);
                        }

                        var usage = TextureUsage(sampler.SamplerId);
                        textures.Add(new
                        {
                            usage,
                            samplerId = sampler.SamplerId,
                            samplerFlags = sampler.Flags,
                            gamePath = resolvedTexturePath,
                            file = relativeFile,
                            width,
                            height,
                            uvSet = TextureUvSet(sampler.SamplerId),
                            colorSpace = usage == "diffuse" ? "sRGB" : "Non-Color",
                        });
                    }
                    catch (Exception e)
                    {
                        warnings.Add($"Could not decode {FileName(logicalPath)}: {e.Message}");
                    }
                }

                manifestMaterials.Add((modelMaterial, new
                {
                    modelMaterial,
                    gamePath = materialPath,
                    shaderPackage = ReadString(mtrl.Strings, mtrl.FileHeader.ShaderPackageNameOffset),
                    materialFlags = metadata.Flags,
                    additionalData = ReadAdditionalData(materialBytes, mtrl),
                    shaderKeys = metadata.ShaderKeys,
                    shaderConstants = metadata.ShaderConstants,
                    colorSet = ReadColorSet(materialBytes, mtrl),
                    textures,
                }));
            }

            var (json, safeWarnings) = SerializeManifest(
                modelGamePath, manifestMaterials, excludedMaterials, warnings);
            var manifestPath = Path.Combine(bundleDirectory, "materials.json");
            await File.WriteAllBytesAsync(manifestPath, json, cancellationToken).ConfigureAwait(false);
            return new MaterialPreviewBundleResult(manifestPath, safeWarnings);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Warning(e, "Could not build the Blender material preview bundle.");
            warnings.Add(e.Message);
            // When the directory itself is still usable, provide a valid empty
            // manifest. Blender can then import the geometry, surface the warning,
            // and safely remove the nonce directory after validating ownership.
            try
            {
                Directory.CreateDirectory(bundleDirectory);
                var manifestPath = Path.Combine(bundleDirectory, "materials.json");
                var (json, safeWarnings) = SerializeManifest(modelGamePath, [], [], warnings);
                await File.WriteAllBytesAsync(manifestPath, json, cancellationToken).ConfigureAwait(false);
                return new MaterialPreviewBundleResult(manifestPath, safeWarnings);
            }
            catch (Exception manifestError) when (manifestError is not OperationCanceledException)
            {
                _log.Warning(manifestError, "Could not write the fallback Blender material preview manifest.");
                return new MaterialPreviewBundleResult(null, warnings);
            }
        }
    }

    private static IReadOnlyList<string> BoundWarnings(IEnumerable<string> warnings)
        => warnings
            .Where(warning => !string.IsNullOrWhiteSpace(warning))
            .Select(warning => warning.Length <= 512 ? warning : warning[..512])
            .Take(256)
            .ToArray();

    /// <summary>
    /// Serializes the manifest as compact UTF-8 JSON (no BOM) of at most <paramref name="maxBytes"/>,
    /// the Blender add-on's cap. Materials are kept in order until the next one would not fit; the
    /// rest are named in a warning, so one oversized import still previews its first materials.
    /// </summary>
    internal static (byte[] Json, IReadOnlyList<string> Warnings) SerializeManifest(
        string modelGamePath,
        IReadOnlyList<(string ModelMaterial, object Entry)> materials,
        IReadOnlyList<string> excludedMaterials,
        IReadOnlyList<string> warnings,
        int maxBytes = MaxManifestBytes)
    {
        // Compact JSON writes an array element exactly as it writes the value on its own, so the
        // manifest's size is the envelope's plus each kept material's plus the commas between them.
        var sizes = materials
            .Select(material => (long)JsonSerializer.SerializeToUtf8Bytes(material.Entry).Length)
            .ToArray();
        var kept = materials.Count;
        while (true)
        {
            var safeWarnings = BoundWarnings(kept < materials.Count
                ? warnings.Prepend(SkippedMaterialsWarning(materials.Skip(kept).Select(m => m.ModelMaterial).ToArray()))
                : warnings);
            long total = SerializeManifestJson(modelGamePath, [], excludedMaterials, safeWarnings).Length;
            if (total > maxBytes)
                throw new InvalidDataException("The material preview data exceeds 1 MiB.");
            var fit = 0;
            for (; fit < kept && total + sizes[fit] + (fit > 0 ? 1 : 0) <= maxBytes; fit++)
                total += sizes[fit] + (fit > 0 ? 1 : 0);
            if (fit < kept)
            {
                // The skipped-materials warning grows the envelope, so measure again.
                kept = fit;
                continue;
            }

            var json = SerializeManifestJson(
                modelGamePath, materials.Take(kept).Select(m => m.Entry).ToArray(), excludedMaterials, safeWarnings);
            if (json.Length > maxBytes)
                throw new InvalidDataException("The material preview data exceeds 1 MiB.");
            return (json, safeWarnings);
        }
    }

    private static byte[] SerializeManifestJson(
        string modelGamePath,
        object[] materials,
        IReadOnlyList<string> excludedMaterials,
        IReadOnlyList<string> warnings)
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = Schema,
            version = Version,
            modelGamePath = NormaliseGamePath(modelGamePath),
            materials,
            excludedMaterials,
            warnings,
        });

    private static string SkippedMaterialsWarning(IReadOnlyList<string> skipped)
    {
        const int maxNames = 8;
        var names = string.Join(", ", skipped.Take(maxNames).Select(FileName));
        var more = skipped.Count > maxNames ? $" (+{skipped.Count - maxNames} more)" : string.Empty;
        return $"Preview limit reached; skipped {skipped.Count} material(s): {names}{more}";
    }

    private static Dictionary<string, List<string>> BuildResourceMap(
        IEnumerable<MaterialResourceCandidate> candidates,
        ICollection<string> warnings)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var gamePath = NormaliseGamePath(candidate.GamePath);
            if (!IsSafeGameResourcePath(gamePath, ".mtrl", ".tex"))
                continue;
            if (!result.TryGetValue(gamePath, out var actualPaths))
                result.Add(gamePath, actualPaths = []);
            var actualPath = string.IsNullOrWhiteSpace(candidate.ActualPath) ? gamePath : candidate.ActualPath;
            if (!actualPaths.Contains(actualPath, StringComparer.OrdinalIgnoreCase))
                actualPaths.Add(actualPath);
        }
        foreach (var (gamePath, actualPaths) in result.Where(pair => pair.Value.Count > 1))
            warnings.Add($"Multiple files match {FileName(gamePath)}");
        return result;
    }

    internal static IReadOnlyList<string> ReadModelMaterials(byte[] bytes)
    {
        // Lumina builds bundled with some Dalamud versions still read the V6
        // model header as the older layout and can run past the end of otherwise
        // valid Dawntrail MDLs. The material strings are available in the
        // version-stable leading string table, before the layout diverges.
        const uint mdlV5 = 0x01000005;
        const uint mdlV6 = 0x01000006;
        const int fileHeaderSize = 68;
        const int vertexDeclarationSize = 17 * 8;
        const int stringHeaderSize = 8;
        const int maxVertexDeclarations = 256;
        const int maxStrings = 16_384;
        const int maxStringBytes = 16 * 1024 * 1024;

        if (bytes.Length < fileHeaderSize + stringHeaderSize)
            throw new InvalidDataException("The MDL file is incomplete.");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        if (version is not (mdlV5 or mdlV6))
            throw new InvalidDataException($"Unsupported MDL version 0x{version:X8}.");

        var declarationCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12, 2));
        var materialCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(14, 2));
        if (declarationCount > maxVertexDeclarations || materialCount > MaxMaterials)
            throw new InvalidDataException("The MDL file exceeds supported limits.");

        var stringHeaderOffset = checked(fileHeaderSize + declarationCount * vertexDeclarationSize);
        if (stringHeaderOffset > bytes.Length - stringHeaderSize)
            throw new InvalidDataException("The MDL file is damaged.");
        var stringCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(stringHeaderOffset, 2));
        var stringSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(stringHeaderOffset + 4, 4));
        if (stringCount > maxStrings || stringSize > maxStringBytes ||
            stringSize > bytes.Length - stringHeaderOffset - stringHeaderSize)
            throw new InvalidDataException("The MDL file is damaged or too large.");

        var tableStart = stringHeaderOffset + stringHeaderSize;
        var start = tableStart;
        var end = checked(start + (int)stringSize);
        var materials = new List<string>(materialCount);
        var stringsByOffset = new Dictionary<int, string>();
        var strictUtf8 = new UTF8Encoding(false, true);
        for (var index = 0; index < stringCount; index++)
        {
            var terminator = Array.IndexOf(bytes, (byte)0, start, end - start);
            if (terminator < 0)
                throw new InvalidDataException("The MDL file is damaged.");
            var value = strictUtf8.GetString(bytes, start, terminator - start);
            stringsByOffset[start - tableStart] = value;
            if (value.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) &&
                IsSafeGameResourcePath(value, ".mtrl"))
                materials.Add(value);
            start = terminator + 1;
        }

        if (materials.Count == materialCount)
            return materials;

        // Tools that delete mesh groups can leave the removed mesh's material name
        // in the string table. The game only reaches names through the material
        // offset table, so read the slots from there when the counts disagree.
        if (TryReadMeshLayout(bytes, materialCount, out var layout))
        {
            var slots = new List<string>(materialCount);
            for (var index = 0; index < materialCount; index++)
            {
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(
                    bytes.AsSpan(layout.MaterialTableOffset + index * 4, 4));
                if (offset > int.MaxValue ||
                    !stringsByOffset.TryGetValue((int)offset, out var value) ||
                    !value.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ||
                    !IsSafeGameResourcePath(value, ".mtrl"))
                    break;
                slots.Add(value);
            }
            if (slots.Count == materialCount)
                return slots;
        }

        throw new InvalidDataException(
            $"The MDL lists {materialCount} materials, but only {materials.Count} valid material paths were found.");
    }

    /// <summary>
    /// Returns only materials attached to renderable meshes. MDLs can retain
    /// placeholder material names for empty meshes; those names are not runtime
    /// dependencies and may not have a corresponding MTRL in either the mod or
    /// the game data.
    /// </summary>
    internal static IReadOnlyList<string> ReadUsedModelMaterials(byte[] bytes)
    {
        var materials = ReadModelMaterials(bytes);
        if (!TryReadRenderableMaterialIndices(bytes, materials.Count, out var usedIndices))
            return materials;

        return materials
            .Where((_, index) => usedIndices.Contains(index))
            .ToArray();
    }

    private static bool TryReadRenderableMaterialIndices(
        byte[] bytes,
        int materialCount,
        out HashSet<int> usedIndices)
    {
        usedIndices = [];
        if (!TryReadMeshLayout(bytes, materialCount, out var layout))
            return false;

        const int meshSize = 36;
        for (var index = 0; index < layout.MeshCount; index++)
        {
            var offset = layout.MeshTableOffset + index * meshSize;
            var vertexCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
            var indexCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            var materialIndex = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 8, 2));
            if (materialIndex >= materialCount)
                return false;
            if (vertexCount > 0 && indexCount > 0)
                usedIndices.Add(materialIndex);
        }
        return true;
    }

    private readonly record struct MeshLayout(int MeshTableOffset, int MeshCount, int MaterialTableOffset);

    /// <summary>
    /// Locates the mesh table and the material-name offset table. Both lie inside the
    /// file when this returns true.
    /// </summary>
    private static bool TryReadMeshLayout(byte[] bytes, int materialCount, out MeshLayout layout)
    {
        layout = default;
        const int fileHeaderSize = 68;
        const int vertexDeclarationSize = 17 * 8;
        const int stringHeaderSize = 8;
        const int meshHeaderSize = 56;
        const int elementIdSize = 32;
        const int lodSize = 60;
        const int extraLodSize = 20 * 2;
        const int meshSize = 36;
        const int terrainShadowMeshSize = 24;
        const int submeshSize = 16;
        const int terrainShadowSubmeshSize = 12;

        try
        {
            if (bytes.Length < fileHeaderSize + stringHeaderSize || materialCount == 0)
                return false;

            var declarationCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12, 2));
            var stringHeaderOffset = checked(fileHeaderSize + declarationCount * vertexDeclarationSize);
            if (stringHeaderOffset > bytes.Length - stringHeaderSize)
                return false;

            var stringSize = BinaryPrimitives.ReadUInt32LittleEndian(
                bytes.AsSpan(stringHeaderOffset + 4, 4));
            if (stringSize > bytes.Length - stringHeaderOffset - stringHeaderSize)
                return false;
            var meshHeaderOffset = checked(stringHeaderOffset + stringHeaderSize + (int)stringSize);
            if (meshHeaderOffset > bytes.Length - meshHeaderSize)
                return false;

            var meshCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(meshHeaderOffset + 4, 2));
            var attributeCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(meshHeaderOffset + 6, 2));
            var headerMaterialCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(meshHeaderOffset + 10, 2));
            var elementIdCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(meshHeaderOffset + 24, 2));
            var terrainShadowMeshCount = bytes[meshHeaderOffset + 26];
            var flags2 = bytes[meshHeaderOffset + 27];
            var terrainShadowSubmeshCount = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes.AsSpan(meshHeaderOffset + 38, 2));
            if (headerMaterialCount != materialCount)
                return false;

            var meshTableOffset = checked(meshHeaderOffset + meshHeaderSize + elementIdCount * elementIdSize +
                                           3 * lodSize +
                                           ((flags2 & 0x10) != 0 ? 3 * extraLodSize : 0));
            var meshTableBytes = checked(meshCount * meshSize);
            if (meshTableOffset > bytes.Length - meshTableBytes)
                return false;

            var materialTableOffset = checked(meshTableOffset + meshTableBytes +
                                               attributeCount * 4 +
                                               terrainShadowMeshCount * terrainShadowMeshSize +
                                               BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(meshHeaderOffset + 8, 2)) * submeshSize +
                                               terrainShadowSubmeshCount * terrainShadowSubmeshSize);
            if (materialTableOffset > bytes.Length - materialCount * 4)
                return false;
            layout = new MeshLayout(meshTableOffset, meshCount, materialTableOffset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal static string? ResolveMaterialPath(
        string modelGamePath,
        string modelMaterial,
        IReadOnlyDictionary<string, List<string>> resources,
        ICollection<string> warnings)
    {
        var normalizedMaterial = NormaliseGamePath(modelMaterial).TrimStart('/');
        if (normalizedMaterial.Contains('/') && IsSafeGameResourcePath(normalizedMaterial, ".mtrl") && resources.TryGetValue(normalizedMaterial, out var exactPaths))
        {
            if (exactPaths.Count == 1)
                return normalizedMaterial;
            warnings.Add($"Multiple files match material {FileName(normalizedMaterial)}");
            return null;
        }

        var fileName = FileName(normalizedMaterial);
        var candidates = resources.Keys
            .Where(path => FileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (candidates.Length == 1 && resources[candidates[0]].Count == 1)
            return candidates[0];
        if (candidates.Length > 0)
        {
            warnings.Add($"Multiple files match material {fileName}");
            return null;
        }

        var racialIdentity = RacialMaterialIdentity(fileName);
        if (racialIdentity is not null)
        {
            var racialCandidates = resources.Keys
                .Where(path => string.Equals(
                    RacialMaterialIdentity(FileName(path)), racialIdentity,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (racialCandidates.Length == 1 && resources[racialCandidates[0]].Count == 1)
                return racialCandidates[0];
            if (racialCandidates.Length > 0)
            {
                warnings.Add($"Multiple files match material {fileName} after race remapping");
                return null;
            }
        }

        // Only a single loaded candidate counts; none or several keep the old fallback.
        var shiftedIdentity = ShiftedSkinMaterialIdentity(fileName);
        if (shiftedIdentity is not null)
        {
            var shiftedCandidates = resources.Keys
                .Where(path => string.Equals(
                    ShiftedSkinMaterialIdentity(FileName(path)), shiftedIdentity,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (shiftedCandidates.Length == 1 && resources[shiftedCandidates[0]].Count == 1)
                return shiftedCandidates[0];
        }

        // FFXIV's face slot overwrites race and face id digits, so a multi-face sculpt or second-clan
        // face can load under any face id while keeping the material's suffix (_fac_a.mtrl, _etc_a.mtrl).
        if (FaceModelPath.IsMatch(NormaliseGamePath(modelGamePath)) && FaceMaterialSuffix(fileName) is { } faceSuffix)
        {
            var faceCandidates = resources.Keys
                .Where(path => string.Equals(FaceMaterialSuffix(FileName(path)), faceSuffix, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (faceCandidates.Length == 1 && resources[faceCandidates[0]].Count == 1)
                return faceCandidates[0];
        }

        var fallback = DeriveMaterialPath(modelGamePath, modelMaterial);
        if (!IsSafeGameResourcePath(fallback, ".mtrl"))
            return null;
        if (resources.TryGetValue(fallback, out var fallbackPaths) && fallbackPaths.Count != 1)
        {
            warnings.Add($"Multiple files match material {fileName}");
            return null;
        }
        return fallback;
    }

    private static string? RacialMaterialIdentity(string fileName)
    {
        var match = RacialMaterialName.Match(fileName);
        return match.Success ? match.Groups["identity"].Value : null;
    }

    private static string? ShiftedSkinMaterialIdentity(string fileName)
    {
        var match = ShiftedSkinMaterialName.Match(fileName);
        return match.Success ? match.Groups["kind"].Value + match.Groups["id"].Value + match.Groups["rest"].Value : null;
    }

    private static string? FaceMaterialSuffix(string fileName)
    {
        var match = FaceMaterialName.Match(fileName);
        return match.Success ? match.Groups["rest"].Value : null;
    }

    private async Task<byte[]?> ReadResourceAsync(
        string gamePath,
        IReadOnlyDictionary<string, List<string>> resources,
        long maxBytes,
        Dictionary<string, ResolvedResource?>? resourceCache,
        CancellationToken cancellationToken)
        => (await ResolveResourceAsync(gamePath, resources, maxBytes, resourceCache, cancellationToken)
            .ConfigureAwait(false))?.Bytes;

    private readonly record struct ResolvedResource(byte[] Bytes, string? ActualPath);

    private async Task<ResolvedResource?> ResolveResourceAsync(
        string gamePath,
        IReadOnlyDictionary<string, List<string>> resources,
        long maxBytes,
        Dictionary<string, ResolvedResource?>? resourceCache,
        CancellationToken cancellationToken,
        bool allowGameData = true)
    {
        gamePath = NormaliseGamePath(gamePath);
        var cacheKey = $"{maxBytes}:{allowGameData}:{gamePath}";
        if (resourceCache is not null && resourceCache.TryGetValue(cacheKey, out var cached))
            return cached;

        ResolvedResource? resolved = null;
        if (resources.TryGetValue(gamePath, out var actualPaths))
        {
            if (actualPaths.Count != 1)
                return null;
            var actual = actualPaths[0];
            if (Path.IsPathRooted(actual))
            {
                var info = new FileInfo(actual);
                if (!info.Exists || info.Length <= 0 || info.Length > maxBytes)
                    return null;
                resolved = new ResolvedResource(
                    await File.ReadAllBytesAsync(info.FullName, cancellationToken).ConfigureAwait(false),
                    info.FullName);
            }
        }

        if (resolved is null && allowGameData)
        {
            try
            {
                var gameFile = await _data.GetFileAsync<FileResource>(gamePath, cancellationToken).ConfigureAwait(false);
                resolved = gameFile?.Data is { Length: > 0 } data && data.LongLength <= maxBytes
                    ? new ResolvedResource(data, null)
                    : null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Missing or malformed game resources are expected for some custom
                // model material names. Keep the failure local to that material so
                // later materials can still contribute a preview.
                _log.Debug(e, "Could not read preview resource {GamePath}.", gamePath);
            }
        }

        if (resourceCache is not null)
            resourceCache[cacheKey] = resolved;
        return resolved;
    }

    private SourceResourceLocator? CreateLocator(
        string gamePath,
        ResolvedResource resource,
        IReadOnlyCollection<MaterialResourceCandidate> candidates)
    {
        var hash = Convert.ToHexString(SHA256.HashData(resource.Bytes)).ToLowerInvariant();
        if (resource.ActualPath is null)
        {
            return new SourceResourceLocator
            {
                Kind = "game",
                GamePath = NormaliseGamePath(gamePath),
                Sha256 = hash,
            };
        }

        var knownSource = candidates.FirstOrDefault(candidate =>
            string.Equals(NormaliseGamePath(candidate.GamePath), NormaliseGamePath(gamePath),
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.ActualPath, resource.ActualPath, StringComparison.OrdinalIgnoreCase));
        var knownLocator = CreateKnownSourceLocator(gamePath, knownSource, hash);
        if (knownLocator is not null)
            return knownLocator;

        var source = _sourceAttributor?.AttributionFor(resource.ActualPath);
        if (source is not { State: ResourceSourceState.LoadedMod } ||
            string.IsNullOrWhiteSpace(source.ModDirectory) ||
            string.IsNullOrWhiteSpace(source.RelativePath))
            return null;
        return new SourceResourceLocator
        {
            Kind = "mod",
            GamePath = NormaliseGamePath(gamePath),
            SourceModDirectory = source.ModDirectory,
            SourceModStableId = source.ModStableId,
            SourceModRootPath = source.ModRootPath,
            SourceRelativePath = source.RelativePath,
            Sha256 = hash,
        };
    }

    internal static SourceResourceLocator? CreateKnownSourceLocator(
        string gamePath,
        MaterialResourceCandidate? source,
        string hash)
    {
        if (source is null ||
            string.IsNullOrWhiteSpace(source.SourceModDirectory) ||
            string.IsNullOrWhiteSpace(source.SourceRelativePath))
            return null;
        return new SourceResourceLocator
        {
            Kind = "mod",
            GamePath = NormaliseGamePath(gamePath),
            SourceModDirectory = source.SourceModDirectory,
            SourceModStableId = source.SourceModStableId,
            SourceModRootPath = source.SourceModRootPath,
            SourceRelativePath = source.SourceRelativePath,
            Sha256 = hash,
        };
    }

    // The game's own place for the material, with gear in its first material variant.
    private static string DeriveMaterialPath(string mdlPath, string materialName)
        => GameFiles.VanillaMaterialPaths.Resolve(mdlPath, materialName) ?? string.Empty;

    /// <param name="Flags">
    /// Shader-header material flags: 0x01 hides backfaces and 0x10 enables
    /// translucency (alpha blending instead of an alpha-threshold cutout).
    /// </param>
    internal sealed record MaterialMetadata(
        ParsedSampler[] Samplers,
        object[] ShaderKeys,
        object[] ShaderConstants,
        uint Flags);

    internal readonly record struct ParsedSampler(uint SamplerId, uint Flags, byte TextureIndex);

    /// <summary>
    /// Reads the shader section independently of Lumina's MtrlFile parser.
    /// Lumina versions shipped by some Dalamud installations assume the old
    /// colorset sizes and position the material header incorrectly for the
    /// Dawntrail 0x800/0x880 datasets. The leading file header, string table,
    /// and texture offsets remain usable, but its Samplers array is then empty.
    /// </summary>
    internal static MaterialMetadata ReadMaterialMetadata(byte[] bytes, MtrlFile mtrl)
    {
        const int materialHeaderSize = 12;
        const int shaderKeySize = 8;
        const int constantSize = 8;
        const int samplerSize = 12;
        const int maxShaderKeys = 256;
        const int maxConstants = 256;
        const int maxSamplers = 64;

        var headerOffset = checked(DataSetOffset(mtrl) + mtrl.FileHeader.DataSetSize);
        if (headerOffset < 0 || headerOffset + materialHeaderSize > bytes.Length)
            throw new InvalidDataException("shader data is incomplete");

        var shaderValueByteSize = BitConverter.ToUInt16(bytes, headerOffset);
        var shaderKeyCount = BitConverter.ToUInt16(bytes, headerOffset + 2);
        var constantCount = BitConverter.ToUInt16(bytes, headerOffset + 4);
        var samplerCount = BitConverter.ToUInt16(bytes, headerOffset + 6);
        var flags = BitConverter.ToUInt32(bytes, headerOffset + 8);
        if (shaderKeyCount > maxShaderKeys || constantCount > maxConstants || samplerCount > maxSamplers)
            throw new InvalidDataException("shader data exceeds supported limits");
        if (shaderValueByteSize % sizeof(float) != 0)
            throw new InvalidDataException("shader data is damaged");

        var cursor = checked(headerOffset + materialHeaderSize);
        var requiredSize = checked(
            shaderKeyCount * shaderKeySize
            + constantCount * constantSize
            + samplerCount * samplerSize
            + shaderValueByteSize);
        if (cursor + requiredSize > bytes.Length)
            throw new InvalidDataException("shader data is incomplete");

        var shaderKeys = new object[shaderKeyCount];
        for (var i = 0; i < shaderKeyCount; i++, cursor += shaderKeySize)
        {
            var category = BitConverter.ToUInt32(bytes, cursor);
            var value = BitConverter.ToUInt32(bytes, cursor + 4);
            shaderKeys[i] = new { category, value };
        }

        var constants = new (uint Id, ushort Offset, ushort Size)[constantCount];
        for (var i = 0; i < constantCount; i++, cursor += constantSize)
        {
            constants[i] = (
                BitConverter.ToUInt32(bytes, cursor),
                BitConverter.ToUInt16(bytes, cursor + 4),
                BitConverter.ToUInt16(bytes, cursor + 6));
        }

        var samplers = new ParsedSampler[samplerCount];
        for (var i = 0; i < samplerCount; i++, cursor += samplerSize)
        {
            samplers[i] = new ParsedSampler(
                BitConverter.ToUInt32(bytes, cursor),
                BitConverter.ToUInt32(bytes, cursor + 4),
                bytes[cursor + 8]);
        }

        var shaderValuesOffset = cursor;
        var shaderConstants = new object[constantCount];
        for (var i = 0; i < constants.Length; i++)
        {
            var constant = constants[i];
            if (constant.Offset % sizeof(float) != 0 || constant.Size % sizeof(float) != 0 ||
                constant.Offset + constant.Size > shaderValueByteSize)
                throw new InvalidDataException("shader data is damaged");
            var count = constant.Size / sizeof(float);
            var values = new float[count];
            for (var j = 0; j < count; j++)
                values[j] = JsonSafe(BitConverter.ToSingle(bytes, shaderValuesOffset + constant.Offset + j * sizeof(float)), float.MaxValue);
            shaderConstants[i] = new { id = constant.Id, values };
        }

        return new MaterialMetadata(samplers, shaderKeys, shaderConstants, flags);
    }

    internal static IReadOnlyList<string> ReadTextureUsages(byte[] materialBytes)
    {
        try
        {
            return TextureUsages(materialBytes, LooseLuminaFile.Load<MtrlFile>(materialBytes));
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string[] TextureUsages(byte[] materialBytes, MtrlFile mtrl)
    {
        var usages = Enumerable.Repeat("other", mtrl.TextureOffsets.Length).ToArray();
        var metadata = ReadMaterialMetadata(materialBytes, mtrl);

        foreach (var sampler in metadata.Samplers)
        {
            if (sampler.TextureIndex == byte.MaxValue || sampler.TextureIndex >= usages.Length)
                continue;
            var usage = TextureUsage(sampler.SamplerId);
            if (usages[sampler.TextureIndex] == "other" || usage != "other")
                usages[sampler.TextureIndex] = usage;
        }
        return usages;
    }

    /// <summary>
    /// A texture a material lists: the path it stores, the file the game loads for it (the DX11
    /// <c>--</c> file when the entry's flag says so) and the usage of the sampler that reads it,
    /// "other" when none does or the shader section can't be read.
    /// </summary>
    internal sealed record MaterialTextureReference(string StoredPath, string Dx11Path, string Usage);

    /// <summary>The textures a material lists, in its texture-table order, leaving out unsafe paths.</summary>
    internal static IReadOnlyList<MaterialTextureReference> ReadMaterialTextures(byte[] materialBytes)
    {
        var mtrl = LooseLuminaFile.Load<MtrlFile>(materialBytes);
        string[] usages;
        try { usages = TextureUsages(materialBytes, mtrl); }
        catch { usages = []; }
        var textures = new List<MaterialTextureReference>(mtrl.TextureOffsets.Length);
        for (var index = 0; index < mtrl.TextureOffsets.Length && index < MaxTextures; index++)
        {
            var offset = mtrl.TextureOffsets[index];
            var stored = NormaliseGamePath(ReadString(mtrl.Strings, offset.Offset));
            if (!IsSafeGameResourcePath(stored, ".tex"))
                continue;
            textures.Add(new MaterialTextureReference(stored, Dx11TexturePath(stored, offset.Flags),
                index < usages.Length ? usages[index] : "other"));
        }
        return textures;
    }

    private static int DataSetOffset(MtrlFile mtrl)
        => checked(16
            + 4 * (mtrl.FileHeader.TextureCount + mtrl.FileHeader.UvSetCount + mtrl.FileHeader.ColorSetCount)
            + mtrl.FileHeader.StringTableSize
            + mtrl.FileHeader.AdditionalDataSize);

    /// <summary>
    /// Materials can legitimately store IEEE infinities or NaN (for example a
    /// colorset half of 0x7C00), which JSON cannot represent. Infinities keep
    /// their sign at the largest finite value of the source type.
    /// </summary>
    internal static float JsonSafe(float value, float limit)
        => float.IsNaN(value) ? 0f : Math.Clamp(value, -limit, limit);

    internal static object? ReadColorSet(byte[] bytes, MtrlFile mtrl)
    {
        var size = mtrl.FileHeader.DataSetSize;
        var (tableSize, width, height) = size switch
        {
            512 => (512, 4, 16),       // Legacy 16-row colorset.
            544 => (512, 4, 16),       // Legacy colorset + 32-byte dye table.
            1024 => (1024, 4, 32),     // Legacy 32-row colorset.
            2048 => (2048, 8, 32),     // Dawntrail expanded colorset.
            2112 => (2048, 8, 32),     // Expanded colorset + 64-byte dye table.
            2176 => (2048, 8, 32),     // Expanded colorset + 128-byte dye table.
            _ => (0, 0, 0),
        };
        if (tableSize == 0)
            return null;
        var offset = DataSetOffset(mtrl);
        if (offset < 0 || offset + size > bytes.Length)
            return null;
        var values = new float[tableSize / 2];
        for (var i = 0; i < values.Length; i++)
            values[i] = JsonSafe((float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(bytes, offset + i * 2)), (float)Half.MaxValue);
        return new { width, height, values };
    }

    private static string ReadAdditionalData(byte[] bytes, MtrlFile mtrl)
    {
        var size = mtrl.FileHeader.AdditionalDataSize;
        var offset = 16 + 4 * (mtrl.FileHeader.TextureCount + mtrl.FileHeader.UvSetCount + mtrl.FileHeader.ColorSetCount)
                     + mtrl.FileHeader.StringTableSize;
        return size > 0 && offset >= 0 && offset + size <= bytes.Length
            ? Convert.ToHexString(bytes.AsSpan(offset, size)).ToLowerInvariant()
            : string.Empty;
    }

    private static string TextureUsage(uint samplerId)
        => samplerId switch
        {
            0x0C5EC1F1 or 0xAAB4D9E9 or 0xDDB3E97F or 0x0261CDCB or 0x92F03E53 => "normal",
            0x8A4E82B6 or 0xB3F13975 or 0x800BE99B => "mask",
            0x565F8FD8 => "index",
            0x115306BE or 0x1E6FEF9C or 0x6968DF0A => "diffuse",
            0x2B99E025 or 0x1BBC2F12 or 0x6CBB1F84 => "specular",
            0x32667BD7 => "occlusion",
            0xA7E197F6 => "flow",
            0x0237CB94 => "decal",
            _ => "other",
        };

    private static int TextureUvSet(uint samplerId)
        => samplerId is 0xDDB3E97F or 0x6CBB1F84 or 0x6968DF0A or 0xE5338C17 ? 1 : 0;

    private static string Dx11TexturePath(string path, ushort flags)
        => PathRules.Dx11TexturePath(path, flags);

    private static string ReadString(byte[] strings, int offset)
        => PathRules.ReadNullTerminated(strings, offset);

    private static string NormaliseGamePath(string path)
        => PathRules.NormalizeGamePath(path);

    private static string FileName(string path)
        => NormaliseGamePath(path).Split('/').LastOrDefault() ?? string.Empty;

    internal static bool IsBodyOrGeneralMaterial(string materialName)
    {
        var fileName = FileName(materialName);
        return SharedBodyMaterial.IsMatch(fileName) ||
               fileName.Contains("piercing", StringComparison.OrdinalIgnoreCase) ||
               fileName.Contains("pube", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeGameResourcePath(string path, params string[] extensions)
        => ModPaths.IsSafeGameResourcePath(NormaliseGamePath(path), extensions);

    internal static class LooseLuminaFile
    {
        private static readonly PropertyInfo DataProperty = typeof(FileResource).GetProperty(nameof(FileResource.Data), BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException(typeof(FileResource).FullName, nameof(FileResource.Data));
        private static readonly PropertyInfo ReaderProperty = typeof(FileResource).GetProperty(nameof(FileResource.Reader), BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException(typeof(FileResource).FullName, nameof(FileResource.Reader));

        public static T Load<T>(byte[] bytes) where T : FileResource, new()
        {
            if (bytes.Length == 0)
                throw new InvalidDataException("file is empty");
            var file = new T();
            DataProperty.SetValue(file, bytes);
            ReaderProperty.SetValue(file, new LuminaBinaryReader(bytes, PlatformId.Win32));
            file.LoadFile();
            return file;
        }
    }
}
