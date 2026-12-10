using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using InstantEdit.Studio.Services.Sims;
using InstantEdit.Studio.Services.Unity;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>Which tab of the stash a file is listed under.</summary>
public enum StashKind { Model, Texture, Material, Animation, Other }

/// <summary>One file of an extraction, as the stash lists it.</summary>
internal sealed class StashEntry
{
    /// <summary>Relative to the extraction folder, with '/'.</summary>
    public string Path { get; set; } = string.Empty;
    public StashKind Kind { get; set; }
    public TexturePurpose Purpose { get; set; } = TexturePurpose.Other;

    /// <summary>The materials, prefabs or CAS parts the file belongs to.</summary>
    public List<string> Groups { get; set; } = new();
    public string Detail { get; set; } = string.Empty;

    /// <summary>A model that has to be turned into a .mdl (in Blender) before the game can use it.</summary>
    public bool NeedsConversion { get; set; }

    /// <summary>
    /// A Unity model's materials: each material name of the model → the name of the Unity material
    /// its meta file assigns it. Null (and not written) when it has none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? MaterialNames { get; set; }

    /// <summary>
    /// The merged stash folder the file was absorbed from, empty for the manifest's own.
    /// Only <see cref="StashManifest.Absorb"/> sets it, so it isn't written.
    /// </summary>
    [JsonIgnore]
    public string From { get; set; } = string.Empty;
}

/// <summary>A material of the source (a Unity material, a Sims CAS part) and its textures by purpose.</summary>
internal sealed class StashMaterial
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Purpose → path relative to the extraction folder.</summary>
    public Dictionary<TexturePurpose, string> Textures { get; set; } = new();

    /// <summary>
    /// The .dae files that name the material, relative like <see cref="Textures"/>: those of a Second Life rip's material.
    /// Only a folder scan fills it, so it isn't written.
    /// </summary>
    [JsonIgnore]
    public List<string> NamedIn { get; set; } = new();

    /// <summary>
    /// The merged stash folder the material was absorbed from, empty for the manifest's own.
    /// Only <see cref="StashManifest.Absorb"/> sets it, so it isn't written.
    /// </summary>
    [JsonIgnore]
    public string From { get; set; } = string.Empty;
}

/// <summary>
/// stash.json: what an extraction wrote and what each file is for. The import window lists an
/// extraction from it; a folder without one (older extractions) is scanned instead.
/// </summary>
internal sealed class StashManifest
{
    public const string FileName = "stash.json";
    private const string ReportName = "extract-report.txt";

    public int Version { get; set; } = 1;
    public string Source { get; set; } = string.Empty;

    /// <summary>Every package of an extraction made from several at once, <see cref="Source"/> first; empty for one package.</summary>
    public List<string> Sources { get; set; } = new();

    /// <summary>The packages this extraction came from: <see cref="Sources"/>, or just <see cref="Source"/>.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> AllSources => Sources.Count > 0 ? Sources : new[] { Source };

    /// <summary>"unity", "sims", or "folder" for one scanned without a manifest.</summary>
    public string SourceKind { get; set; } = string.Empty;
    public DateTime ExtractedUtc { get; set; }
    public List<StashEntry> Entries { get; set; } = new();
    public List<StashMaterial> Materials { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The folder's stash.json, or null when it has none or it can't be read.</summary>
    public static StashManifest? Read(string folder)
    {
        try
        {
            var path = System.IO.Path.Combine(folder, FileName);
            if (!File.Exists(path))
                return null;
            var manifest = JsonSerializer.Deserialize<StashManifest>(File.ReadAllText(path), Json);
            // A hand-edited stash.json may hold null lists or entries: they read as none.
            if (manifest != null)
            {
                manifest.Sources = manifest.Sources?.Where(s => s != null).ToList() ?? new();
                manifest.Entries = manifest.Entries?.Where(e => e != null).ToList() ?? new();
                manifest.Materials = manifest.Materials?.Where(m => m != null).ToList() ?? new();
            }
            return manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public void Write(string folder)
    {
        var path = System.IO.Path.Combine(folder, FileName);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* a stray .tmp is harmless */ }
        }
    }

    /// <summary>How many files a folder scan lists at most.</summary>
    public const int MaxScanFiles = 5000;

    /// <summary>Unity text larger than this (a huge prefab or scene) is not read for material references.</summary>
    private const long MaxYamlBytes = 8 * 1024 * 1024;

    /// <summary>Set when a folder scan stopped at its cap; not saved.</summary>
    [JsonIgnore]
    public bool Truncated { get; private set; }

    /// <summary>Folders (relative, "" for the top) that list a texture other than a diffuse; worked out on first use.</summary>
    private HashSet<string>? _mixedFolders;

    /// <summary>
    /// Whether every texture listed directly in <paramref name="relativeFolder"/> ('/'-separated, ""
    /// for the top) is a diffuse: a folder of swatches that can go in as variants, not a texture set
    /// whose normals, masks and matcaps would go in with them.
    /// </summary>
    public bool HoldsOnlyDiffuses(string relativeFolder)
    {
        _mixedFolders ??= Entries.Where(e => e.Kind == StashKind.Texture && e.Purpose != TexturePurpose.Diffuse)
                                 .Select(e => FolderOf(e.Path))
                                 .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !_mixedFolders.Contains(relativeFolder);
    }

    /// <summary>
    /// Adds the files and materials of <paramref name="other"/>, the manifest of <paramref name="otherFolder"/>, a stash
    /// folder merged with this one. Their paths become full ('/'-separated), so joined to this folder they still name
    /// them, each file's detail says which folder it is from, and each file and material keeps that folder in its From.
    /// A manifest that absorbed another is never written.
    /// </summary>
    public void Absorb(StashManifest other, string otherFolder)
    {
        string Full(string relative)
            => System.IO.Path.GetFullPath(System.IO.Path.Combine(otherFolder, relative.Replace('/', System.IO.Path.DirectorySeparatorChar))).Replace('\\', '/');
        var from = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(otherFolder));
        foreach (var entry in other.Entries)
            Entries.Add(new StashEntry
            {
                Path            = Full(entry.Path),
                Kind            = entry.Kind,
                Purpose         = entry.Purpose,
                Groups          = new List<string>(entry.Groups),
                Detail          = entry.Detail.Length > 0 ? $"{entry.Detail} · {from}" : from,
                NeedsConversion = entry.NeedsConversion,
                MaterialNames   = entry.MaterialNames,
                From            = otherFolder,
            });
        foreach (var material in other.Materials)
            Materials.Add(new StashMaterial
            {
                Name = material.Name, Textures = material.Textures.ToDictionary(t => t.Key, t => Full(t.Value)), NamedIn = material.NamedIn.Select(Full).ToList(),
                From = otherFolder,
            });
        Truncated |= other.Truncated;
        _mixedFolders = null;
    }

    /// <summary>The folder part of an entry's relative path, "" for the top.</summary>
    public static string FolderOf(string relativePath)
    {
        int slash = relativePath.LastIndexOf('/');
        return slash < 0 ? string.Empty : relativePath[..slash];
    }

    /// <summary>
    /// The files a folder holds, for one without a manifest (an older extraction, or a folder of loose
    /// files the user opened): kinds by extension, purposes by folder and name. Hidden folders are
    /// skipped. Where Unity's .meta files sit beside the files, as in a VRChat avatar's resources, its
    /// .mat materials and prefabs are read too, so textures take the purpose their material gives them,
    /// and a model's meta gives the Unity material each of its materials maps to. Collada .dae files (a
    /// Second Life rip's) name each material's diffuse, so those textures are diffuses and their materials listed.
    /// </summary>
    public static StashManifest Scan(string folder, int maxFiles = MaxScanFiles)
    {
        var manifest = new StashManifest { Source = folder, SourceKind = "folder", ExtractedUtc = Directory.GetLastWriteTimeUtc(folder) };
        var files = new List<string>();
        var metas = new List<string>();
        foreach (var file in EnumerateVisible(folder).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = System.IO.Path.GetFileName(file);
            if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                metas.Add(file);
                continue;
            }
            if (IsBookkeeping(name))
                continue;
            if (files.Count == maxFiles)
            {
                manifest.Truncated = true;
                break;
            }
            files.Add(file);
        }

        var unity = metas.Count > 0 ? UnityFolder.Read(files, metas) : null;
        var collada = ColladaFolder.Read(files);
        // Names are read from the folder down: the folders above it ("Downloads\Matcap test") say nothing about its files.
        var byName = TexturePurposes.FromFileNames(files.Where(f => KindOf(f) == StashKind.Texture).Select(f => Relative(folder, f)));
        foreach (var file in files)
        {
            var entry = NewEntry(folder, file);
            var used = unity?.UsesOf(file) ?? new List<(string Group, TexturePurpose? Purpose)>();
            foreach (var (group, _) in used)
                if (!entry.Groups.Contains(group))
                    entry.Groups.Add(group);
            if (entry.Kind == StashKind.Texture)
            {
                var named = byName[entry.Path];
                entry.Purpose = unity != null
                    ? TexturePurposes.Classify(null, TexturePurposes.MostCommon(used.Select(u => u.Purpose)), unity.TextureTypeOf(file), named)
                    : FromFolder(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(entry.Path)) ?? "") ?? named;
                if (collada?.IsDiffuse(file) == true)
                    entry.Purpose = TexturePurpose.Diffuse;
            }
            else if (entry.Kind == StashKind.Model)
                entry.MaterialNames = unity?.MaterialNamesOf(file);
            manifest.Entries.Add(entry);
        }
        if (unity != null)
            manifest.Materials.AddRange(unity.Materials(folder));
        if (collada != null)
            manifest.Materials.AddRange(collada.Materials(folder));
        return manifest;
    }

    /// <summary>Every file under <paramref name="folder"/>, skipping folders whose name starts with a dot (.git and the like).</summary>
    private static IEnumerable<string> EnumerateVisible(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(current, "*", options))
                yield return file;
            foreach (var sub in Directory.EnumerateDirectories(current, "*", options))
                if (!System.IO.Path.GetFileName(sub).StartsWith('.'))
                    pending.Push(sub);
        }
    }

    /// <summary>The Unity side of a folder scan: GUIDs from .meta files, then the materials and prefabs that use them.</summary>
    private sealed class UnityFolder
    {
        private readonly Dictionary<string, string> _fileByGuid = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _textureType = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<UnityMaterial> _materials = new();
        private readonly Dictionary<string, List<(string Group, TexturePurpose? Purpose)>> _uses = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _remaps = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _materialNames = new(StringComparer.OrdinalIgnoreCase);

        public static UnityFolder Read(IReadOnlyList<string> files, IReadOnlyList<string> metas)
        {
            var unity = new UnityFolder();
            foreach (var meta in metas)
            {
                var file = System.IO.Path.GetFullPath(meta[..^".meta".Length]);
                // A model's meta runs long: its rig and clips follow the material remap.
                bool model = KindOf(file) == StashKind.Model;
                var text = ReadSmall(meta, model ? MaxYamlBytes : 64 * 1024) ?? "";
                var (guid, type) = UnityYaml.ReadMeta(text);
                if (guid == null || !File.Exists(file))
                    continue;
                unity._fileByGuid[guid] = file;
                unity._textureType[file] = type;
                if (model)
                    unity._remaps[file] = UnityYaml.ReadMaterialRemap(text);
            }
            var guidOf = unity._fileByGuid.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files.Where(f => System.IO.Path.GetExtension(f).Equals(".mat", StringComparison.OrdinalIgnoreCase)))
                if (ReadSmall(file, MaxYamlBytes) is { } text
                    && UnityYaml.ReadMaterial(guidOf.GetValueOrDefault(System.IO.Path.GetFullPath(file)) ?? file, text) is { } material)
                    unity._materials.Add(material);
            foreach (var material in unity._materials)
                unity._materialNames.TryAdd(material.Guid, material.Name);

            var prefabsOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.Where(f => System.IO.Path.GetExtension(f).Equals(".prefab", StringComparison.OrdinalIgnoreCase)))
            {
                if (ReadSmall(file, MaxYamlBytes) is not { } text)
                    continue;
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                foreach (var material in UnityYaml.ReadPrefabMaterials(text))
                {
                    if (!prefabsOf.TryGetValue(material, out var names))
                        prefabsOf[material] = names = new();
                    if (!names.Contains(name))
                        names.Add(name);
                }
            }

            foreach (var material in unity._materials)
                foreach (var (property, texture) in material.Textures)
                {
                    if (!unity._fileByGuid.TryGetValue(texture, out var file))
                        continue;
                    if (!unity._uses.TryGetValue(file, out var list))
                        unity._uses[file] = list = new();
                    list.Add((material.Name, TexturePurposes.FromUnityProperty(property)));
                    foreach (var prefab in prefabsOf.GetValueOrDefault(material.Guid) ?? new())
                        list.Add((prefab, null));
                }
            return unity;
        }

        public List<(string Group, TexturePurpose? Purpose)> UsesOf(string file)
            => _uses.GetValueOrDefault(System.IO.Path.GetFullPath(file)) ?? new();

        public int TextureTypeOf(string file) => _textureType.GetValueOrDefault(System.IO.Path.GetFullPath(file), -1);

        public Dictionary<string, string>? MaterialNamesOf(string file)
            => ResolveMaterialNames(_remaps.GetValueOrDefault(System.IO.Path.GetFullPath(file)), _materialNames);

        public IEnumerable<StashMaterial> Materials(string root)
        {
            foreach (var material in _materials)
            {
                var listed = new StashMaterial { Name = material.Name };
                foreach (var (property, texture) in material.Textures)
                    if (TexturePurposes.FromUnityProperty(property) is { } purpose && _fileByGuid.TryGetValue(texture, out var file))
                        listed.Textures.TryAdd(purpose, Relative(root, file));
                if (listed.Textures.Count > 0)
                    yield return listed;
            }
        }

        private static string? ReadSmall(string path, long max)
        {
            try { return new FileInfo(path).Length <= max ? File.ReadAllText(path) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>
    /// The Collada side of a folder scan (a Second Life rip): the diffuse each .dae material's effect samples. Second Life
    /// names every rip's materials alike (Material0-material), so a material is listed once for each diffuse of its name,
    /// with the .dae files that name it; the lookup tells them apart. An image not beside its .dae is the scan's file of
    /// its name, as when the user sorted a folder of rips' textures into a folder per piece.
    /// </summary>
    private sealed class ColladaFolder
    {
        /// <summary>How deep a .dae may nest: Collada's libraries need about 10 levels.</summary>
        private const int MaxDepth = 64;
        private const long MaxCharacters = 256L * 1024 * 1024;

        private readonly List<(string Name, string File, List<string> NamedIn)> _materials = new();
        private readonly HashSet<string> _diffuses = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The folder's .dae files read, or null when it has none.</summary>
        public static ColladaFolder? Read(IReadOnlyList<string> files)
        {
            var daes = files.Where(f => System.IO.Path.GetExtension(f).Equals(".dae", StringComparison.OrdinalIgnoreCase)).ToList();
            if (daes.Count == 0)
                return null;
            var listed = files.Select(f => System.IO.Path.GetFullPath(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Of several files of a name (Second Life names a texture by its asset id), the first in the scan's order.
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                byName.TryAdd(System.IO.Path.GetFileName(file), System.IO.Path.GetFullPath(file));
            var collada = new ColladaFolder();
            foreach (var dae in daes)
                foreach (var (material, image) in DiffusesOf(dae))
                {
                    // An image whose file isn't here (one a .dae for another body uses) is skipped.
                    if (FileOf(dae, image) is not { } beside
                        || (listed.Contains(beside) ? beside : byName.GetValueOrDefault(System.IO.Path.GetFileName(beside))) is not { } file)
                        continue;
                    collada._diffuses.Add(file);
                    var known = collada._materials.FindIndex(m => m.Name == material && string.Equals(m.File, file, StringComparison.OrdinalIgnoreCase));
                    if (known < 0)
                        collada._materials.Add((material, file, new List<string> { dae }));
                    else if (!collada._materials[known].NamedIn.Contains(dae, StringComparer.OrdinalIgnoreCase))
                        collada._materials[known].NamedIn.Add(dae);
                }
            return collada;
        }

        public bool IsDiffuse(string file) => _diffuses.Contains(System.IO.Path.GetFullPath(file));

        public IEnumerable<StashMaterial> Materials(string root)
            => _materials.Select(m => new StashMaterial
            {
                Name = m.Name, Textures = { [TexturePurpose.Diffuse] = Relative(root, m.File) }, NamedIn = m.NamedIn.Select(d => Relative(root, d)).ToList(),
            });

        /// <summary>
        /// Each material of the .dae with the image its diffuse samples, as the image names its file: the material's
        /// instance_effect, the effect's diffuse texture, its sampler and surface, the image. Only the image, effect and
        /// material libraries are read (they follow megabytes of geometry). None for a file that can't be read.
        /// </summary>
        private static List<(string Material, string Image)> DiffusesOf(string dae)
        {
            var libraries = new List<XElement>();
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true, MaxCharactersInDocument = MaxCharacters,
                };
                using var stream = File.OpenRead(dae);
                // A first pass only measures: reading a file nested deeper than Collada ever is would overflow the stack.
                using (var probe = XmlReader.Create(stream, settings))
                    while (probe.Read())
                        if (probe.Depth > MaxDepth)
                            return new();
                stream.Position = 0;
                using var reader = XmlReader.Create(stream, settings);
                if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "COLLADA" || reader.IsEmptyElement)
                    return new();
                reader.Read();
                while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
                {
                    if (reader.NodeType != XmlNodeType.Element)
                        reader.Read();
                    else if (reader.LocalName is "library_images" or "library_effects" or "library_materials")
                        libraries.Add((XElement)XNode.ReadFrom(reader));
                    else
                        reader.Skip();
                }
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return new();
            }

            static IEnumerable<XElement> All(XContainer container, string name) => container.Descendants().Where(e => e.Name.LocalName == name);
            static string? Id(XElement element, string attribute) => element.Attribute(attribute)?.Value.Trim();
            var images = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var image in libraries.SelectMany(l => All(l, "image")))
                if (Id(image, "id") is { Length: > 0 } id && All(image, "init_from").FirstOrDefault()?.Value.Trim() is { Length: > 0 } file)
                    images.TryAdd(id, file);
            var effects = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var effect in libraries.SelectMany(l => All(l, "effect")))
            {
                if (Id(effect, "id") is not { Length: > 0 } id
                    || All(effect, "diffuse").SelectMany(d => d.Elements()).FirstOrDefault(e => e.Name.LocalName == "texture") is not { } texture
                    || Id(texture, "texture") is not { Length: > 0 } sampler)
                    continue;
                var parameters = new Dictionary<string, XElement>(StringComparer.Ordinal);
                foreach (var parameter in All(effect, "newparam"))
                    if (Id(parameter, "sid") is { Length: > 0 } sid)
                        parameters.TryAdd(sid, parameter);
                string? Param(string sid, string child) => parameters.GetValueOrDefault(sid) is { } p ? All(p, child).FirstOrDefault()?.Value.Trim() : null;
                // The texture names a sampler, its source a surface, and that the image; some exporters name the image itself.
                var image = Param(sampler, "source") is { } surface ? Param(surface, "init_from") : sampler;
                if (image is { Length: > 0 })
                    effects.TryAdd(id, image);
            }
            var found = new List<(string Material, string Image)>();
            foreach (var material in libraries.SelectMany(l => All(l, "material")))
                if (Id(material, "id") is { Length: > 0 } id
                    && All(material, "instance_effect").FirstOrDefault() is { } instance && Id(instance, "url") is { } url
                    && effects.TryGetValue(url.TrimStart('#'), out var image) && images.TryGetValue(image, out var file))
                    found.Add((id, file));
            return found;
        }

        /// <summary>The full path an image's init_from names, relative to the .dae's folder; null for one that can't be a path.</summary>
        private static string? FileOf(string dae, string reference)
        {
            try
            {
                var path = Uri.TryCreate(reference, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : Uri.UnescapeDataString(reference);
                return System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dae))!, path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
            {
                return null;
            }
        }
    }

    /// <summary>The <see cref="Sources"/> of an extraction from these packages: none for a single one.</summary>
    public static List<string> SourcesOf(IReadOnlyList<string> packagePaths)
        => packagePaths.Count > 1 ? packagePaths.Select(p => System.IO.Path.GetFullPath(p)).ToList() : new();

    public static StashManifest ForUnity(UnityScanResult scan, UnityExtraction extraction) => ForUnity(new[] { scan }, extraction);

    /// <summary>
    /// A Unity extraction: textures by the material properties that use them, grouped under materials and
    /// prefabs, and models with the Unity material each of their materials maps to. Several packages are
    /// read as one, so a material in one can name a texture (or a model's remap a material) of another.
    /// </summary>
    public static StashManifest ForUnity(IReadOnlyList<UnityScanResult> scans, UnityExtraction extraction)
    {
        var root = extraction.RootFolder;
        var manifest = new StashManifest
        {
            Source = System.IO.Path.GetFullPath(scans[0].PackagePath), Sources = SourcesOf(scans.Select(s => s.PackagePath).ToList()),
            SourceKind = "unity", ExtractedUtc = DateTime.UtcNow,
        };
        // An asset or material shipped in two packages has the same GUID in both: the first package's is kept.
        var materials = scans.SelectMany(s => s.Materials).DistinctBy(m => m.Guid, StringComparer.OrdinalIgnoreCase).ToList();
        var prefabs = scans.SelectMany(s => s.Prefabs).DistinctBy(p => p.Guid, StringComparer.OrdinalIgnoreCase).ToList();

        // Texture GUID → (material, property purpose) for every material property that uses it.
        var uses = new Dictionary<string, List<(UnityMaterial Material, TexturePurpose? Purpose)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var material in materials)
            foreach (var (property, texture) in material.Textures)
            {
                if (!uses.TryGetValue(texture, out var list))
                    uses[texture] = list = new();
                list.Add((material, TexturePurposes.FromUnityProperty(property)));
            }
        var prefabsOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var prefab in prefabs)
            foreach (var material in prefab.MaterialGuids)
            {
                if (!prefabsOf.TryGetValue(material, out var names))
                    prefabsOf[material] = names = new();
                if (!names.Contains(prefab.Name))
                    names.Add(prefab.Name);
            }
        // Material GUID → name, for the models' material remaps.
        var materialNames = materials.ToDictionary(m => m.Guid, m => m.Name, StringComparer.OrdinalIgnoreCase);

        var assets = scans.SelectMany(s => s.Assets).DistinctBy(a => a.Guid, StringComparer.OrdinalIgnoreCase).ToDictionary(a => a.Guid, StringComparer.OrdinalIgnoreCase);
        var byName = TexturePurposes.FromFileNames(extraction.FileByGuid.Values.Where(f => KindOf(f) == StashKind.Texture).Select(f => Relative(root, f)));
        foreach (var (guid, file) in extraction.FileByGuid.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase))
        {
            var entry = NewEntry(root, file);
            var used = uses.GetValueOrDefault(guid) ?? new();
            foreach (var (material, _) in used)
            {
                if (!entry.Groups.Contains(material.Name)) entry.Groups.Add(material.Name);
                foreach (var prefab in prefabsOf.GetValueOrDefault(material.Guid) ?? new())
                    if (!entry.Groups.Contains(prefab)) entry.Groups.Add(prefab);
            }
            if (entry.Kind == StashKind.Texture)
            {
                entry.Purpose = TexturePurposes.Classify(null, TexturePurposes.MostCommon(used.Select(u => u.Purpose)),
                    assets.GetValueOrDefault(guid)?.TextureType ?? -1, byName[entry.Path]);
            }
            else if (entry.Kind == StashKind.Model)
                entry.MaterialNames = ResolveMaterialNames(assets.GetValueOrDefault(guid)?.MaterialRemap, materialNames);
            manifest.Entries.Add(entry);
        }

        foreach (var material in materials)
        {
            var listed = new StashMaterial { Name = material.Name };
            foreach (var (property, texture) in material.Textures)
                if (TexturePurposes.FromUnityProperty(property) is { } purpose && extraction.FileByGuid.TryGetValue(texture, out var file))
                    listed.Textures.TryAdd(purpose, Relative(root, file));
            if (listed.Textures.Count > 0)
                manifest.Materials.Add(listed);
        }
        return manifest;
    }

    /// <summary>
    /// A model's material remap (its material name → .mat GUID) with each GUID turned into that
    /// material's name. GUIDs of materials not at hand are dropped; null when none is left.
    /// </summary>
    private static Dictionary<string, string>? ResolveMaterialNames(IReadOnlyDictionary<string, string>? remap, IReadOnlyDictionary<string, string> nameByGuid)
    {
        if (remap == null)
            return null;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (model, guid) in remap)
            if (nameByGuid.TryGetValue(guid, out var name) && name.Length > 0)
                names.TryAdd(model, name);
        return names.Count > 0 ? names : null;
    }

    public static StashManifest ForSims(string packagePath, SimsPackageInspector.ExtractionResult extraction) => ForSims(new[] { packagePath }, extraction);

    /// <summary>A Sims extraction (of one package or several): textures by their CAS part's role, grouped under the CAS part.</summary>
    public static StashManifest ForSims(IReadOnlyList<string> packagePaths, SimsPackageInspector.ExtractionResult extraction)
    {
        var root = extraction.RootFolder;
        var manifest = new StashManifest
        {
            Source = System.IO.Path.GetFullPath(packagePaths[0]), Sources = SourcesOf(packagePaths), SourceKind = "sims", ExtractedUtc = DateTime.UtcNow,
        };
        var textures = extraction.Textures.ToDictionary(t => System.IO.Path.GetFullPath(t.File), StringComparer.OrdinalIgnoreCase);
        var parts = new Dictionary<string, StashMaterial>(StringComparer.Ordinal);

        foreach (var file in extraction.WrittenFiles.Where(File.Exists).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (IsBookkeeping(System.IO.Path.GetFileName(file)))
                continue;
            var entry = NewEntry(root, file);
            if (entry.Kind == StashKind.Texture)
            {
                if (textures.TryGetValue(System.IO.Path.GetFullPath(file), out var texture))
                {
                    entry.Purpose = TexturePurposes.FromSimsRole(texture.Role) ?? TexturePurposes.FromFileName(entry.Path);
                    if (texture.Part.Length > 0)
                    {
                        entry.Groups.Add(texture.Part);
                        if (!parts.TryGetValue(texture.Part, out var part))
                            parts[texture.Part] = part = new StashMaterial { Name = texture.Part };
                        part.Textures.TryAdd(entry.Purpose, entry.Path);
                    }
                }
                else
                {
                    entry.Purpose = TexturePurposes.FromFileName(entry.Path);
                }
            }
            manifest.Entries.Add(entry);
        }
        manifest.Materials.AddRange(parts.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
        return manifest;
    }

    // ─────────────────────────────────────────────────────────────────────────

    private static readonly HashSet<string> ModelExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mdl", ".fbx", ".obj", ".glb", ".gltf", ".blend", ".dae" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".tga", ".psd", ".bmp", ".tif", ".tiff", ".exr", ".dds", ".tex" };

    public static StashKind KindOf(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        if (ModelExtensions.Contains(ext)) return StashKind.Model;
        if (ImageExtensions.Contains(ext)) return StashKind.Texture;
        return ext.ToLowerInvariant() switch
        {
            ".mtrl"         => StashKind.Material,
            ".pap" or ".tmb" => StashKind.Animation,
            _               => StashKind.Other,
        };
    }

    /// <summary>Files the extraction (or Blender) writes for itself, never listed.</summary>
    public static bool IsBookkeeping(string fileName)
        => fileName.Equals(FileName, StringComparison.OrdinalIgnoreCase)
        || fileName.Equals(FileName + ".tmp", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals(ReportName, StringComparison.OrdinalIgnoreCase)
        || fileName.Equals(SimsPackageInspector.ManifestName, StringComparison.OrdinalIgnoreCase)
        || fileName.Equals(BlenderExports.FileName, StringComparison.OrdinalIgnoreCase)
        || fileName.Equals(BlenderExports.FileName + ".tmp", StringComparison.OrdinalIgnoreCase);

    private static StashEntry NewEntry(string root, string file)
    {
        var kind = KindOf(file);
        bool convert = kind == StashKind.Model && !System.IO.Path.GetExtension(file).Equals(".mdl", StringComparison.OrdinalIgnoreCase);
        return new StashEntry
        {
            Path            = Relative(root, file),
            Kind            = kind,
            NeedsConversion = convert,
            Detail          = convert ? "convert to .mdl in Blender first" : string.Empty,
        };
    }

    private static string Relative(string root, string file) => System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');

    /// <summary>The Sims importer's role folders (textures/diffuse, textures/normal, textures/specular).</summary>
    private static TexturePurpose? FromFolder(string folder) => folder.ToLowerInvariant() switch
    {
        "diffuse"  => TexturePurpose.Diffuse,
        "normal"   => TexturePurpose.Normal,
        "specular" => TexturePurpose.Mask,
        _          => null,
    };
}
