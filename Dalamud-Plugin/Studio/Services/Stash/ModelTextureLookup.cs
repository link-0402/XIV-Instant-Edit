using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using InstantEdit.Services.Previews;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Sims;

namespace InstantEdit.Studio.Services.Stash;

/// <summary>
/// What a model's material finds in the stash: one texture per purpose, and every diffuse it could take as full
/// paths, the one in <paramref name="Textures"/> first (its colour variants follow, see <see cref="ModelTextureLookup.Find"/>).
/// </summary>
internal sealed record FoundTextures(IReadOnlyDictionary<TexturePurpose, string> Textures, IReadOnlyList<string> Diffuses)
{
    public static readonly FoundTextures None = new(new Dictionary<TexturePurpose, string>(), Array.Empty<string>());

    /// <summary>
    /// The other textures the stash material itself uses, as full paths, its own first (a Unity material's opacity or
    /// roughness map kept in a folder of its own). No slot takes them; the fit reads from them the set's maps that neither
    /// the stash's picks nor the diffuse's folder had (see <see cref="SetMaps.Find"/>).
    /// </summary>
    public IReadOnlyList<string> Used { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The files named as part masks the material's set lists, as full paths, shortest file name first: Make dyeable can
    /// make each white area a part of its own (see <see cref="ModelTextureLookup.Find"/>). Their images are not read yet: a
    /// mask that isn't black and white is dropped where it is read.
    /// </summary>
    public IReadOnlyList<string> PartMasks { get; init; } = Array.Empty<string>();

    /// <summary>The set's own index map in the game's format ("top_id.tex"), as a full path.</summary>
    public string? Index { get; init; }

    /// <summary>
    /// The files a normal, mask or index slot could take equally well, as full paths, the one picked first: a set in several looks
    /// has the same file in a folder for each ("Original/top_norm", "Worn/top_norm"). Only slots with more than one that differ.
    /// </summary>
    public IReadOnlyDictionary<TextureType, IReadOnlyList<string>> Looks { get; init; } = new Dictionary<TextureType, IReadOnlyList<string>>();

    /// <summary>The file the material itself is cut out by, as a full path, whatever its name (see <see cref="StashMaterial.Opacity"/>).</summary>
    public string? Opacity { get; init; }

    /// <summary>The colour ("#D81F21") of a material without a diffuse that is one plain colour, and whether it is metal (see <see cref="StashMaterial.Color"/>).</summary>
    public string? Color { get; init; }
    public bool Metal { get; init; }

    /// <summary>Textures with no variants: the diffuse among them, if any, is the only one.</summary>
    public static FoundTextures Of(IReadOnlyDictionary<TexturePurpose, string> textures)
        => new(textures, textures.TryGetValue(TexturePurpose.Diffuse, out var diffuse) ? new[] { diffuse } : Array.Empty<string>());
}

/// <summary>
/// The stash's textures for the materials a model names: a model Blender saved into the stash (or any
/// model of a stash folder) dropped on a Build item finds each material's textures in the package it
/// came from, by the material's name or else by where the model's UVs lie. Reads the stash's files and the
/// model, and nothing of the game or the session.
/// </summary>
internal sealed class ModelTextureLookup
{
    /// <summary>The number Blender gives a second material of the same name ("Body.001").</summary>
    private static readonly Regex BlenderSuffix = new(@"\.\d{3}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// What a Sims extraction's model and its material are named with after the CAS part: its LOD ("_lod0", "_lodx")
    /// and the number of a repeated name ("_lod0_2"), see <see cref="SimsPackageInspector"/>'s mesh export.
    /// </summary>
    private static readonly Regex SimsLod = new(@"_lod(\d+|x)(_\d+)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// How much of a material's UV layout a texture set's islands must hold to be its set, and how far ahead of
    /// any set of another name. Measured on a Substance Painter outfit (2026-10-30): a material's own set held all
    /// of it, every other set at most 0.88.
    /// </summary>
    private const double UvMatch = 0.9, UvMargin = 0.1;

    /// <summary>Words of an opacity map's name: its islands are where the part is see-through, not where it is painted.</summary>
    private static readonly HashSet<string> OpacityWords = new(StringComparer.Ordinal) { "opacity", "alpha", "transparency" };

    /// <summary>
    /// How much of a mesh's UV points a .dae must hold to say anything about it, and how close to the most counts as
    /// as much. Measured on 109 rips and 10 models made from them (2026-12-22): the .dae a mesh came from holds all of them
    /// (half when two were merged, 0.02 to 0.27 with 88 % of the faces decimated away), another piece's under 0.01.
    /// </summary>
    private const double MinShare = 0.02, NearlyBest = 0.9;

    /// <summary>
    /// How much of its UV points a .dae's material must hold to be the one of a mesh whose material no .dae names, and how many
    /// points the mesh needs: small trims (a box, a ring) are laid out alike in many rips.
    /// </summary>
    private const double RenamedShare = 0.5;
    private const int RenamedPoints = 16;

    /// <summary>The source model's entry: its Unity material remap, when it has one.</summary>
    private readonly StashEntry? _source;
    /// <summary>The model file the materials are for, whose UV layouts a material's name can't tell are read from.</summary>
    private readonly string? _model;
    /// <summary>The folders of the model and its source model, where a stash material of its name is looked for first.</summary>
    private readonly string[] _homes;
    private readonly CancellationToken _cancel;
    private (TextureItemList Items, TextureItemNames Names)? _items;
    private ILookup<string, ModelMeshPart>? _meshes;
    private Dictionary<string, TextureItems.Layout>? _uvs;
    private Dictionary<string, HashSet<uint>>? _points;
    private List<Dae>? _daes;
    private HashSet<string>? _names;
    private readonly Dictionary<TextureItem, TextureItems.Layout?> _islands = new();

    private ModelTextureLookup(string? folder, StashManifest? manifest, StashEntry? source, string? model, CancellationToken cancel)
    {
        Folder   = folder;
        Manifest = manifest;
        _source  = source;
        _model   = model;
        _cancel  = cancel;
        _homes   = new[] { model, folder != null && source != null ? Full(Path.Combine(folder, source.Path.Replace('/', Path.DirectorySeparatorChar))) : null }
            .Select(f => f == null ? null : Path.GetDirectoryName(f)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The stash folder the textures come from; null when the model is in none, so no material finds any.</summary>
    public string? Folder { get; }

    /// <summary>That folder's files: its stash.json (or a scan of it) with Blender's models added.</summary>
    public StashManifest? Manifest { get; }

    /// <summary>
    /// The lookup for <paramref name="modelPath"/>. The textures come from, first that applies: the stash
    /// folder holding the first source of a model Blender saved (the package it came from), the stash
    /// folder holding the model, or none; with the folders the user merged with that folder or the model's.
    /// </summary>
    /// <param name="stashRoots">The folders extractions sit in: the importer's output folder and the cache's package-imports.</param>
    /// <param name="openedFolders">The folders of loose files the user opened in the stash.</param>
    /// <param name="mergedFolders">The stash folders the user merged, by group (see <see cref="StashFolders.Merged"/>).</param>
    public static ModelTextureLookup Open(string modelPath, IEnumerable<string> stashRoots, IEnumerable<string> openedFolders,
        CancellationToken cancel = default, IReadOnlyList<IReadOnlyList<string>>? mergedFolders = null)
    {
        var roots  = stashRoots.ToList();
        var opened = openedFolders.ToList();
        if (Full(modelPath) is not { } model || FolderHolding(model, roots, opened) is not { } modelFolder)
            return new ModelTextureLookup(null, null, null, null, cancel);

        string folder = modelFolder, source = model;
        if (ExportOf(modelFolder, model) is { Sources.Count: > 0 } export && Full(export.Sources[0]) is { } first
            && FolderHolding(first, roots, opened) is { } sourceFolder)
        {
            folder = sourceFolder;
            source = first;
        }

        var manifest = ReadManifest(folder);
        if (manifest != null && mergedFolders != null)
            foreach (var partner in StashFolders.PartnersOf(mergedFolders, folder).Concat(StashFolders.PartnersOf(mergedFolders, modelFolder))
                         .Where(p => !string.Equals(p, folder, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (ReadManifest(partner) is { } other)
                    manifest.Absorb(other, partner);
        var relative = Relative(folder, source);
        var entry = manifest?.Entries.FirstOrDefault(e => string.Equals(e.Path, relative, StringComparison.OrdinalIgnoreCase));
        return new ModelTextureLookup(folder, manifest, entry, model, cancel);
    }

    /// <summary>
    /// The stash folder <paramref name="file"/> is in: the extraction right inside one of
    /// <paramref name="stashRoots"/> that holds it, else the deepest opened folder holding it; null for none.
    /// </summary>
    public static string? FolderHolding(string file, IReadOnlyList<string> stashRoots, IReadOnlyList<string> openedFolders)
    {
        if (Full(file) is not { } full)
            return null;
        foreach (var root in stashRoots)
        {
            if (Full(root) is not { } top || Inside(top, full) is not { } relative)
                continue;
            int cut = relative.IndexOf(Path.DirectorySeparatorChar);
            if (cut <= 0)
                continue;
            var folder = Path.Combine(top, relative[..cut]);
            if (StashFolders.IsExtraction(folder))
                return folder;
        }
        return openedFolders.Select(Full).OfType<string>()
                            .Where(o => Inside(o, full) != null)
                            .OrderByDescending(o => o.Length)
                            .FirstOrDefault();
    }

    /// <summary>A model's material as the stash names it: its file name without .mtrl ("/Body.mtrl" → "Body").</summary>
    public static string NameOf(string referenced)
    {
        var name = referenced.Trim().Replace('\\', '/').Split('/')[^1];
        return name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ? name[..^".mtrl".Length] : name;
    }

    /// <summary>
    /// The textures for one of the model's materials, by purpose, as full paths. First that has it: the
    /// Unity material the source model's remap gives the name, the stash material of the same name
    /// (ignoring case and Blender's ".001"; of several .dae files', the one the meshes came from, see <see cref="FromItsDae"/>),
    /// a Sims extraction's part material (see <see cref="SimsPartNamed"/>),
    /// one named the same and more ("Thigh" → "Thigh Highs"), the
    /// texture set the name's telling words point at (see <see cref="TextureItemNames"/>), the diffuse file of the very
    /// name, the set of the very name (see <see cref="BySetName"/>), the .dae material the meshes came from (see <see cref="FromAnyDae"/>), the texture set
    /// whose UV islands the model's meshes of the material lie on (see <see cref="ByUvs"/>). A stash material
    /// counts only while a texture of it fills a slot (a matcap alone fills none) or it is one plain colour (after a longer or a file's name with a diffuse, unless it is metal), and what it leaves out
    /// comes from the texture set its textures are in. Empty when none does, and for meshes from a .dae whose texture isn't on disk.
    /// </summary>
    public IReadOnlyDictionary<TexturePurpose, string> TexturesFor(string referenced) => Find(referenced).Textures;

    /// <summary>
    /// <see cref="TexturesFor"/>, with every diffuse file the material could take: the one picked, then the other
    /// diffuses of the texture set it is in (of those that joined it by layout, only ones named like the pick: others may
    /// be another part's look-alike), those named like the pick in sets of the same name in other folders, and for a
    /// material found by a longer name, those of the other stash materials named so ("UV1 1" beside "UV1 Black Gold").
    /// Files on disk only, each file name once per folder: each becomes an option. A stash material's set also gives its
    /// part masks (see <see cref="FoundTextures.PartMasks"/>).
    /// </summary>
    public FoundTextures Find(string referenced)
    {
        if (Folder == null || Manifest == null)
            return FoundTextures.None;
        var name = NameOf(referenced);
        var names = BlenderSuffix.IsMatch(name) ? new[] { name, BlenderSuffix.Replace(name, string.Empty) } : new[] { name };

        if (_source?.MaterialNames is { } remap)
            foreach (var candidate in names)
                foreach (var (model, unity) in remap)
                    if (string.Equals(model, candidate, StringComparison.OrdinalIgnoreCase) && MaterialNamed(unity, name, out var remapped))
                        return remapped == null ? FoundTextures.None : WithItsSet(remapped);
        foreach (var candidate in names)
            if (MaterialNamed(candidate, name, out var named))
                return named == null ? FoundTextures.None
                     : named is { Color: not null, Metal: false } && !FillsASlot(named) && (ByLongerName(names) ?? ByFileName(names)) is { Diffuses.Count: > 0 } textured ? textured
                     : WithItsSet(named);
        foreach (var candidate in names)
            if (SimsPartNamed(candidate) is { } part)
                return WithItsSet(part);
        if (ByLongerName(names) is { } byLongerName)
            return byLongerName;
        var byWords = ByWords(name);
        if (byWords.Textures.Count > 0)
            return byWords;
        if (ByFileName(names) is { } byFileName)
            return byFileName;
        if (BySetName(names) is { } bySetName)
            return bySetName;
        if (FromAnyDae(name, out var own))
            return own == null ? FoundTextures.None : WithItsSet(own);
        return ByUvs(name);
    }

    /// <summary>The textures of the material named so and more words, with the others named so as its variants (see <see cref="MaterialNamedLonger"/>).</summary>
    private FoundTextures? ByLongerName(string[] names)
    {
        foreach (var candidate in names)
            if (MaterialNamedLonger(candidate) is { } longer)
                return WithItsSet(longer, Manifest!.Materials.Where(m => NamedLonger(m, candidate)));
        return null;
    }

    /// <summary>The textures of the set the diffuse file named so is in.</summary>
    private FoundTextures? ByFileName(string[] names)
    {
        foreach (var candidate in names)
            if (DiffuseFileNamed(candidate) is { } file)
                return WithItsSet(new StashMaterial { Name = candidate, Textures = { [TexturePurpose.Diffuse] = file.Path }, From = file.From }, looks: true);
        return null;
    }

    /// <summary>
    /// The textures of the set with the very name, for a stash whose every set has it: one look per folder ("Original/top_norm",
    /// "Worn/top_norm"), so the name's words tell none apart. Of several, one beside the model, then the plain look, then the first folder.
    /// </summary>
    private FoundTextures? BySetName(string[] names)
    {
        var (list, _) = Items();
        foreach (var candidate in names)
        {
            var item = list.Items.Where(i => string.Equals(i.Name, candidate, StringComparison.OrdinalIgnoreCase))
                .Select(i => (Item: i, First: i.Textures.Where(t => !i.ByLayout.Contains(t)).Select(t => t.Path).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()))
                .Where(i => i.First != null)
                .OrderBy(i => InAHome(i.First!) ? 0 : 1)
                .ThenBy(i => PlainLooks.Contains(StashManifest.FolderOf(i.First!).Split('/')[^1]) ? 0 : 1)
                .ThenBy(i => i.First, StringComparer.OrdinalIgnoreCase)
                .Select(i => i.Item)
                .FirstOrDefault();
            if (item != null && OfItem(item) is { Textures.Count: > 0 } found)
                return found;
        }
        return null;
    }

    /// <summary>What a folder with a set's plain look is called, beside its other looks.</summary>
    private static readonly HashSet<string> PlainLooks = new(StringComparer.OrdinalIgnoreCase) { "original", "default", "base", "clean" };

    /// <summary>An item's textures, one per purpose, its own before those that joined it by layout.</summary>
    private FoundTextures OfItem(TextureItem item)
    {
        var textures = new Dictionary<TexturePurpose, string>();
        foreach (var texture in item.Textures.Where(t => t.Purpose is not (TexturePurpose.Other or TexturePurpose.Matcap))
                                             .OrderBy(t => item.ByLayout.Contains(t) ? 1 : 0))
            textures.TryAdd(texture.Purpose, texture.Path);
        return Found(textures, item, looks: true);
    }

    /// <summary>
    /// The textures as full paths, with the diffuse files: the one among them, then those of <paramref name="variants"/>
    /// and of <paramref name="item"/>'s own. None when the one among them isn't a file on disk (a folder of swatches is
    /// variants already).
    /// </summary>
    /// <param name="looks">Whether the set was told by a name alone, so the other folders' sets of that name fit as well (see <see cref="WithLooks"/>).</param>
    private FoundTextures Found(IReadOnlyDictionary<TexturePurpose, string> textures, TextureItem? item, IEnumerable<string>? variants = null, bool looks = false)
    {
        var found = WithDiffuses(textures, item, variants);
        return looks && item != null ? WithLooks(found, item) : found;
    }

    /// <summary>
    /// <paramref name="found"/> with the set's index map, and the files named like each slot's pick in sets of the same name in
    /// other folders (see <see cref="FoundTextures.Looks"/>). A pick beside the model fits better than one elsewhere, so only
    /// others there join it. Copies alike to the byte are no looks.
    /// </summary>
    private FoundTextures WithLooks(FoundTextures found, TextureItem item)
    {
        static bool IsIndex(StashEntry texture)
            => TextureSources.IsTex(texture.Path) && TexturePurposes.Words(Path.GetFileNameWithoutExtension(texture.Path)) is { Count: > 0 } words
               && words[^1] is "id" or "index";
        string? OnDisk(StashEntry texture)
            => Full(Path.Combine(Folder!, texture.Path.Replace('/', Path.DirectorySeparatorChar))) is { } file && File.Exists(file) ? file : null;
        bool Home(string file) => _homes.Any(home => Inside(home, file) != null);
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        var index = item.Textures.Where(t => !item.ByLayout.Contains(t) && IsIndex(t)).Select(OnDisk).FirstOrDefault(f => f != null);
        var (list, _) = Items();
        var files = list.Items.Where(i => i == item || Same(i.Name, item.Name))
            .SelectMany(i => i.Textures.Where(t => !i.ByLayout.Contains(t))).Select(OnDisk).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList();
        var looks = new Dictionary<TextureType, IReadOnlyList<string>>();
        foreach (var (type, pick) in new[]
                 {
                     (TextureType.Normal, found.Textures.GetValueOrDefault(TexturePurpose.Normal)),
                     (TextureType.Mask, found.Textures.GetValueOrDefault(TexturePurpose.Mask)),
                     (TextureType.Index, index),
                 })
        {
            if (pick == null || !File.Exists(pick))
                continue;
            var fits = files.Where(f => Same(Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(pick)) && Home(f) == Home(pick))
                .GroupBy(f => Path.GetDirectoryName(f), StringComparer.OrdinalIgnoreCase)
                .Where(folder => !Same(folder.Key, Path.GetDirectoryName(pick)))
                .Select(folder => folder.OrderBy(f => Same(Path.GetExtension(f), Path.GetExtension(pick)) ? 0 : 1).First())
                .Prepend(pick).ToList();
            if (fits.Skip(1).Any(f => !SameContents(pick, f)))
                looks[type] = fits;
        }
        return found with { Index = index, Looks = looks };
    }

    /// <summary>Whether two files hold the same bytes; not when one can't be read.</summary>
    private bool SameContents(string a, string b)
    {
        try
        {
            using var first = File.OpenRead(a);
            using var second = File.OpenRead(b);
            if (first.Length != second.Length)
                return false;
            var (x, y) = (new byte[1 << 16], new byte[1 << 16]);
            while (true)
            {
                _cancel.ThrowIfCancellationRequested();
                int read = first.ReadAtLeast(x, x.Length, throwOnEndOfStream: false);
                if (read != second.ReadAtLeast(y, y.Length, throwOnEndOfStream: false) || !x.AsSpan(0, read).SequenceEqual(y.AsSpan(0, read)))
                    return false;
                if (read < x.Length)
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private FoundTextures WithDiffuses(IReadOnlyDictionary<TexturePurpose, string> textures, TextureItem? item, IEnumerable<string>? variants)
    {
        var full = Absolute(textures);
        var diffuses = new List<string>();
        static string Stem(string file) => Path.GetFileNameWithoutExtension(file);
        void Add(string path)
        {
            if (Full(Path.Combine(Folder!, path.Replace('/', Path.DirectorySeparatorChar))) is { } file && File.Exists(file)
                && !diffuses.Exists(d => string.Equals(Stem(d), Stem(file), StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(Path.GetDirectoryName(d), Path.GetDirectoryName(file), StringComparison.OrdinalIgnoreCase)))
                diffuses.Add(file);
        }
        if (full.TryGetValue(TexturePurpose.Diffuse, out var picked))
            Add(picked);
        if (diffuses.Count == 0)
            return new FoundTextures(full, diffuses);
        foreach (var path in variants ?? Enumerable.Empty<string>())
            Add(path);
        if (item != null)
        {
            foreach (var texture in item.Textures.Where(t => t.Purpose == TexturePurpose.Diffuse && !item.ByLayout.Contains(t)))
                Add(texture.Path);
            // A diffuse named like the pick, in a set of the same name in another folder or one that joined by layout,
            // is the same map in another colour (Substance's Red/ folder).
            var (list, _) = Items();
            foreach (var set in list.Items.Where(i => i == item || string.Equals(i.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                foreach (var texture in set.Textures.Where(t => t.Purpose == TexturePurpose.Diffuse
                                                                && string.Equals(Stem(t.Path), Stem(diffuses[0]), StringComparison.OrdinalIgnoreCase)))
                    Add(texture.Path);
        }
        return new FoundTextures(full, diffuses);
    }

    /// <summary>
    /// The alpha map of a hair's material where the stash keeps its alpha maps in a folder of their own, as a Sims
    /// extraction does (textures/alpha/): of the stash's textures named as opacity maps, not diffuses, the one
    /// whose painted part lies where the model's meshes of the material do (see <see cref="BestAlpha"/>). Null
    /// for none, or a model whose UVs can't be read.
    /// </summary>
    public string? HairAlphaFor(string referenced)
    {
        if (Folder == null || Manifest == null || Uvs().GetValueOrDefault(NameOf(referenced)) is not { } mesh)
            return null;
        var maps = Manifest.Entries
            .Where(e => e.Kind == StashKind.Texture && e.Purpose != TexturePurpose.Diffuse && !TexturePurposes.IsPreview(e.Path)
                        && TexturePurposes.Words(Path.GetFileNameWithoutExtension(e.Path)).Any(OpacityWords.Contains))
            .Take(MaxAlphaMaps)
            .Select(e => Full(Path.Combine(Folder, e.Path.Replace('/', Path.DirectorySeparatorChar))))
            .OfType<string>()
            .Where(File.Exists)
            .Select(file => (file, TextureItems.IslandsOf(file, _cancel)))
            .ToList();
        return BestAlpha(mesh, maps);
    }

    /// <summary>The most opacity maps <see cref="HairAlphaFor"/> reads.</summary>
    private const int MaxAlphaMaps = 40;

    /// <summary>
    /// How much a hair's UV layout and an alpha map's painted part must overlap (intersection over union) for the map
    /// to be the hair's, and how far ahead of the next map. Measured on a Sims hair (2026-11-12): its own alpha 0.69,
    /// the other part's 0.22. (One-way cover won't do: UVs all over the sheet lie on any map.)
    /// </summary>
    private const double AlphaMatch = 0.6, AlphaMargin = 0.1;

    /// <summary>Of <paramref name="maps"/>, the one whose painted part overlaps <paramref name="mesh"/> clearly the most; null for none.</summary>
    internal static string? BestAlpha(TextureItems.Layout mesh, IEnumerable<(string Path, TextureItems.Layout? Islands)> maps)
    {
        var ranked = maps.Where(m => m.Islands != null)
                         .Select(m => (m.Path, Overlap: m.Islands!.Overlap(mesh)))
                         .OrderByDescending(r => r.Overlap)
                         .ToList();
        if (ranked.Count == 0 || ranked[0].Overlap < AlphaMatch)
            return null;
        return ranked.Count == 1 || ranked[0].Overlap - ranked[1].Overlap >= AlphaMargin ? ranked[0].Path : null;
    }

    /// <summary>
    /// The textures of the item whose UV islands hold the model's meshes of the material, for a material whose
    /// name tells nothing (Blender's "4.0 Ribbon" on a dress painted as "ASD"): one holding at least
    /// <see cref="UvMatch"/> of the cells the meshes' UVs cover, by <see cref="UvMargin"/> more than any item
    /// of another name. An item's islands come from its maps with a flat background (see
    /// <see cref="TextureItems.IslandsOf"/>); an item with none of those can't be found this way.
    /// </summary>
    private FoundTextures ByUvs(string name)
    {
        if (Uvs().GetValueOrDefault(name) is not { } mesh)
            return FoundTextures.None;
        var (list, _) = Items();
        var ranked = list.Items.Select(i => (Item: i, Share: IslandsOf(i)?.Covers(mesh) ?? 0))
                               .Where(r => r.Share > 0)
                               .OrderByDescending(r => r.Share)
                               .ToList();
        if (ranked.Count == 0)
            return FoundTextures.None;
        var second = ranked.Skip(1).FirstOrDefault(r => !string.Equals(r.Item.Name, ranked[0].Item.Name, StringComparison.OrdinalIgnoreCase)).Share;
        if (ranked[0].Share < UvMatch || ranked[0].Share - second < UvMargin)
            return FoundTextures.None;

        return OfItem(ranked[0].Item);
    }

    /// <summary>
    /// Where an item's UV islands are: the cells any of its maps with a flat background paints. Its colour,
    /// normal and opacity maps are left out, and so are textures that joined it by their layout. Read once.
    /// A finished mod's colour maps aren't dilated, but one painted over most of the image holds nearly any
    /// mesh: with them, a Penumbra mod's stockings went to its choker (2026-10-30).
    /// </summary>
    private TextureItems.Layout? IslandsOf(TextureItem item)
    {
        if (_islands.TryGetValue(item, out var known))
            return known;
        bool[]? cells = null;
        foreach (var texture in item.Textures)
        {
            if (item.ByLayout.Contains(texture) || texture.Purpose is TexturePurpose.Diffuse or TexturePurpose.Normal or TexturePurpose.Matcap
                || TexturePurposes.Words(Path.GetFileNameWithoutExtension(texture.Path)).Any(OpacityWords.Contains))
                continue;
            if (TextureItems.IslandsOf(Path.Combine(Folder!, texture.Path.Replace('/', Path.DirectorySeparatorChar)), _cancel) is not { } islands)
                continue;
            cells ??= new bool[islands.Cells.Length];
            for (int i = 0; i < cells.Length; i++)
                cells[i] |= islands.Cells[i];
        }
        return _islands[item] = cells == null ? null : new TextureItems.Layout(cells);
    }

    /// <summary>
    /// The UV layout of each of the model's materials, by its name as <see cref="NameOf"/> gives it: where its
    /// LOD 0 meshes' first UV map lies. Read once; empty for a model that can't be read.
    /// </summary>
    private Dictionary<string, TextureItems.Layout> Uvs()
    {
        if (_uvs != null)
            return _uvs;
        _uvs = new Dictionary<string, TextureItems.Layout>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Meshes())
            _uvs[group.Key] = TextureItems.Layout.FromUvTriangles(group.SelectMany(Triangles));
        return _uvs;
    }

    /// <summary>The model's LOD 0 meshes by their material's name, as <see cref="NameOf"/> gives it. Read once; none for a model that can't be read.</summary>
    private ILookup<string, ModelMeshPart> Meshes()
    {
        if (_meshes != null)
            return _meshes;
        ModelMesh? model = null;
        try
        {
            if (_model != null)
                model = ModelMeshReader.Read(File.ReadAllBytes(_model));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException
                                      or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            // a model that can't be read just tells nothing by its UVs
        }
        return _meshes = (model?.Meshes ?? []).ToLookup(m => NameOf(model!.Materials[m.MaterialIndex]), StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<(Vector2 A, Vector2 B, Vector2 C)> Triangles(ModelMeshPart mesh)
    {
        foreach (var submesh in mesh.Submeshes)
            for (int i = 0; i + 2 < submesh.Indices.Length; i += 3)
                yield return (mesh.Uvs[submesh.Indices[i]], mesh.Uvs[submesh.Indices[i + 1]], mesh.Uvs[submesh.Indices[i + 2]]);
    }

    /// <summary>
    /// A stash material's textures, with the purposes it leaves out taken from the item that holds most of
    /// them: a Unity material lists only the maps its shader reads ("Thigh Highs" a diffuse and a normal,
    /// beside the set's metallic mask). <paramref name="variants"/>' diffuses are its colour variants. The other maps the
    /// material uses come along as <see cref="FoundTextures.Used"/> (see <see cref="UsedBy"/>). A material of one plain colour
    /// takes nothing from a set: its own small textures (a chain's normal) lie like any other item's.
    /// </summary>
    private FoundTextures WithItsSet(StashMaterial material, IEnumerable<StashMaterial>? variants = null, bool looks = false)
    {
        var textures = new Dictionary<TexturePurpose, string>(material.Textures);
        var paths = material.Textures.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (list, _) = Items();
        var item = list.Items.Select(i => (Item: i, Holds: i.Textures.Count(t => paths.Contains(t.Path))))
                             .Where(i => i.Holds > 0)
                             .OrderByDescending(i => i.Holds)
                             .Select(i => i.Item)
                             .FirstOrDefault();
        if (item != null && material.Color == null)
            foreach (var texture in item.Textures.Where(t => t.Purpose is not (TexturePurpose.Other or TexturePurpose.Matcap))
                                                 .OrderBy(t => item.ByLayout.Contains(t) ? 1 : 0))
                textures.TryAdd(texture.Purpose, texture.Path);
        var found = Found(textures, item, variants?.Where(m => m != material).Select(m => m.Textures.GetValueOrDefault(TexturePurpose.Diffuse)).OfType<string>(), looks);
        var picked = found.Textures.GetValueOrDefault(TexturePurpose.Diffuse) ?? found.Textures.GetValueOrDefault(TexturePurpose.Normal);
        var opacity = material.Opacity == null ? null : Full(Path.Combine(Folder!, material.Opacity.Replace('/', Path.DirectorySeparatorChar)));
        return found with
        {
            Used      = UsedBy(material, picked),
            PartMasks = PartMasksOf(material, variants, found).Where(m => !string.Equals(m, opacity, StringComparison.OrdinalIgnoreCase)).ToList(),
            Opacity   = opacity, Color = material.Color, Metal = material.Metal,
        };
    }

    /// <summary>
    /// The part masks of the material's set, as full paths: the stash's mask, occlusion and other textures of the material's stash folder
    /// whose groups name a material of the set and no other stash material of its folder (a prefab's name in the groups can
    /// match a material of the set; a mask shared with another set is left out), named as masks (see
    /// <see cref="PartMasks.NamedAsMask"/>), no diffuse or normal of the set, and on disk. Their images are not read here:
    /// whether one is black and white is told where it is read (see <see cref="DyeableDomain.UsedMasks(IReadOnlyList{string}, IReadOnlyList{DyeableModelRef}, int, string)"/>).
    /// The set is the material, its <paramref name="variants"/>, and the other materials of its folder whose diffuse is one of
    /// <paramref name="found"/>'s: a pack may list its masks only under its colour variants. Shortest file name first, then by
    /// name, which is the order overlaps are settled in.
    /// </summary>
    private List<string> PartMasksOf(StashMaterial material, IEnumerable<StashMaterial>? variants, FoundTextures found)
    {
        var diffuses = found.Diffuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var materials = Manifest!.Materials.Where(m => string.Equals(m.From, material.From, StringComparison.OrdinalIgnoreCase)).ToList();
        var members = new List<StashMaterial> { material };
        members.AddRange(variants ?? Enumerable.Empty<StashMaterial>());
        foreach (var other in materials)
            if (other.Textures.TryGetValue(TexturePurpose.Diffuse, out var diffuse)
                && Full(Path.Combine(Folder!, diffuse.Replace('/', Path.DirectorySeparatorChar))) is { } file && diffuses.Contains(file))
                members.Add(other);
        var set = members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var others = materials.Select(m => m.Name).Where(name => !set.Contains(name)).ToHashSet(StringComparer.Ordinal);

        // A Mask or occlusion pick can be a part mask (the set-up leaves such a file out of the game's mask); a diffuse or normal can't.
        var picked = new HashSet<string>(diffuses, StringComparer.OrdinalIgnoreCase);
        foreach (var purpose in new[] { TexturePurpose.Diffuse, TexturePurpose.Normal })
        {
            if (found.Textures.GetValueOrDefault(purpose) is { } own)
                picked.Add(own);
            foreach (var member in members)
                if (member.Textures.GetValueOrDefault(purpose) is { } path && Full(Path.Combine(Folder!, path.Replace('/', Path.DirectorySeparatorChar))) is { } file)
                    picked.Add(file);
        }

        var masks = new List<string>();
        // A file's purpose comes from how its materials use it: a Unity material's occlusion pick is an Occlusion.
        foreach (var entry in Manifest.Entries.Where(e => e.Kind == StashKind.Texture && e.Purpose is (TexturePurpose.Mask or TexturePurpose.Occlusion or TexturePurpose.Other)
                                                          && !TexturePurposes.IsPreview(e.Path) && string.Equals(e.From, material.From, StringComparison.OrdinalIgnoreCase)
                                                          && e.Groups.Any(set.Contains) && !e.Groups.Any(others.Contains) && PartMasks.NamedAsMask(e.Path)))
        {
            if (Full(Path.Combine(Folder!, entry.Path.Replace('/', Path.DirectorySeparatorChar))) is { } file && !picked.Contains(file)
                && !masks.Contains(file, StringComparer.OrdinalIgnoreCase) && File.Exists(file))
                masks.Add(file);
        }
        return masks.OrderBy(f => Path.GetFileName(f).Length).ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The maps the material uses, as full paths: the masks, occlusions and other textures whose groups name it, listed
    /// by the same stash folder as the material (a merged folder's material of the same name has its own). A lilToon
    /// material's _AlphaMask opacity is listed as Other. A diffuse is never one, whatever its name ("Body_Alpha").
    /// Its own come first, as <paramref name="picked"/> (its diffuse, else its normal) tells them: the one named most like
    /// it ("UV3_Opacity" beside "UV3_Default"), then the one in the deepest folder they share (one base's Texture/Opacity,
    /// not another's), then the one fewest other materials use (a prefab's groups name every material it holds), then the
    /// shortest name.
    /// </summary>
    private List<string> UsedBy(StashMaterial material, string? picked)
    {
        var others = Manifest!.Materials.Where(m => m.Name != material.Name && string.Equals(m.From, material.From, StringComparison.OrdinalIgnoreCase))
                                        .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var stem = picked == null ? string.Empty : Path.GetFileNameWithoutExtension(picked);
        var folders = (picked == null ? null : Path.GetDirectoryName(picked))?.Split(Path.DirectorySeparatorChar) ?? Array.Empty<string>();
        int NamedAlike(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            int n = 0;
            while (n < name.Length && n < stem.Length && char.ToUpperInvariant(name[n]) == char.ToUpperInvariant(stem[n]))
                n++;
            return n;
        }
        int FoldersShared(string file)
        {
            var parts = Path.GetDirectoryName(file)?.Split(Path.DirectorySeparatorChar) ?? Array.Empty<string>();
            int n = 0;
            while (n < parts.Length && n < folders.Length && string.Equals(parts[n], folders[n], StringComparison.OrdinalIgnoreCase))
                n++;
            return n;
        }
        return Manifest.Entries
                       .Where(e => e.Kind == StashKind.Texture && e.Purpose is (TexturePurpose.Mask or TexturePurpose.Occlusion or TexturePurpose.Other)
                                   && !TexturePurposes.IsPreview(e.Path) && string.Equals(e.From, material.From, StringComparison.OrdinalIgnoreCase)
                                   && e.Groups.Contains(material.Name))
                       .Select(e => (e.Groups, File: Full(Path.Combine(Folder!, e.Path.Replace('/', Path.DirectorySeparatorChar)))))
                       .Where(u => u.File != null)
                       .OrderByDescending(u => NamedAlike(u.File!))
                       .ThenByDescending(u => FoldersShared(u.File!))
                       .ThenBy(u => u.Groups.Count(others.Contains))
                       .ThenBy(u => Path.GetFileName(u.File!).Length)
                       .ThenBy(u => u.File, StringComparer.OrdinalIgnoreCase)
                       .Select(u => u.File!)
                       .ToList();
    }

    /// <summary>
    /// Whether a stash material whose textures fill a slot has the name, else one of a plain colour, and which one: the same case first. Rips side by side
    /// all name theirs Material0-material, so of several .dae files' it is the one the model's meshes of <paramref name="mesh"/>
    /// came from (see <see cref="FromItsDae"/>), null when that one's texture isn't on disk. Where the UVs don't tell: of those whose
    /// diffuse is in the model's folder or below it, if any, one named in the .dae the model was made from by its record or file
    /// name, else in the .dae that names the most of the model's materials (see <see cref="ModelNamesIn"/>).
    /// </summary>
    private bool MaterialNamed(string name, string mesh, out StashMaterial? material)
    {
        var alike = Manifest!.Materials.Where(m => m.Name == name)
                             .Concat(Manifest.Materials.Where(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
                             .Distinct()
                             .ToList();
        var named = alike.Exists(FillsASlot) ? alike.Where(FillsASlot).ToList() : alike.Where(m => m.Color != null).ToList();
        material = named.FirstOrDefault();
        if (named.Exists(m => m.NamedIn.Count > 0) && FromItsDae(name, mesh, out var own))
            material = own;
        else if (named.Count > 1)
            material = (named.Exists(InAHome) ? named.Where(InAHome) : named)
                .OrderByDescending(m => m.NamedIn.Exists(MadeInto))
                .ThenByDescending(m => m.NamedIn.Select(ModelNamesIn).DefaultIfEmpty(0).Max()).First();
        return named.Count > 0;
    }

    /// <summary>A .dae of the stash, by its path there, and the UV points of each of its materials' meshes.</summary>
    /// <param name="ModelShare">How much of the whole model's UV points it holds, 0 below <see cref="MinShare"/>.</param>
    private sealed record Dae(string Path, Dictionary<string, HashSet<uint>> Points, double ModelShare);

    /// <summary>
    /// Which of the .dae files that name a material <paramref name="name"/> the model's meshes of <paramref name="mesh"/> came from:
    /// the one whose meshes of it hold the most of their UV points, which fitting a model to a body doesn't change. Where several hold about as many
    /// (a small trim, one mesh in two colours), the one that holds the most of the whole model, then the one the model was made from by its
    /// record or file name. False when no .dae has a say; a material without a texture on disk is null.
    /// </summary>
    private bool FromItsDae(string name, string mesh, out StashMaterial? material)
    {
        material = null;
        if (Points().GetValueOrDefault(mesh) is not { Count: > 0 } points || DaeFiles() is not { Count: > 1 })
            return false;
        // The files that name it with the same diffuse are one candidate: the model may hold pieces of each.
        var candidates = Daes().Where(d => d.Points.ContainsKey(name))
            .Select(d => (Dae: d, Material: MaterialOf(d, name)))
            .GroupBy(c => (object?)c.Material ?? c.Dae)
            .Select(g => (g.First().Material, Daes: g.Select(c => c.Dae).ToList(), Share: Share(points, g.Select(c => c.Dae.Points[name]).ToList())))
            .ToList();
        if (candidates.Count == 0)
            return false;
        var best = candidates.Max(c => c.Share);
        if (best < MinShare && candidates.All(c => c.Daes.All(d => d.ModelShare == 0)))
            return false;
        material = candidates.Where(c => best < MinShare || c.Share >= best * NearlyBest)
            .OrderByDescending(c => c.Daes.Max(d => d.ModelShare))
            .ThenByDescending(c => c.Daes.Exists(d => MadeInto(d.Path)))
            .First().Material;
        return true;
    }

    /// <summary>
    /// The .dae material the model's meshes of <paramref name="mesh"/> came from, for a name no .dae has (one renamed in Blender): the
    /// one whose meshes hold most of their UV points, of several about as good one with the fewest others, then one of the .dae that holds the
    /// most of the whole model. False when none holds enough, or those left are laid out alike with different textures; a material without a
    /// texture on disk is null.
    /// </summary>
    private bool FromAnyDae(string mesh, out StashMaterial? material)
    {
        material = null;
        if (ModelMaterialLinks.IsSharedFeature(mesh) || DaeFiles().Count == 0 || Points().GetValueOrDefault(mesh) is not { Count: >= RenamedPoints } points)
            return false;
        var candidates = Daes().SelectMany(d => d.Points.Select(p => (Dae: d, Material: MaterialOf(d, p.Key), Share: Share(points, [p.Value]), Size: p.Value.Count))).ToList();
        var best = candidates.Select(c => c.Share).DefaultIfEmpty(0).Max();
        if (best < RenamedShare)
            return false;
        candidates.RemoveAll(c => c.Share < best * NearlyBest);
        var size = candidates.Min(c => c.Size);
        candidates.RemoveAll(c => c.Size * NearlyBest > size);
        var share = candidates.Max(c => c.Dae.ModelShare);
        var left = candidates.Where(c => c.Dae.ModelShare == share).Select(c => c.Material)
                             .DistinctBy(m => m?.Textures.GetValueOrDefault(TexturePurpose.Diffuse), StringComparer.OrdinalIgnoreCase).ToList();
        material = left[0];
        return left.Count == 1;
    }

    /// <summary>The share of <paramref name="points"/> that is in any of <paramref name="sets"/>.</summary>
    private static double Share(HashSet<uint> points, IReadOnlyList<HashSet<uint>> sets)
        => points.Count == 0 ? 0 : points.Count(p => sets.Any(s => s.Contains(p))) / (double)points.Count;

    /// <summary>The stash material the .dae names <paramref name="name"/>; null when it has no texture on disk.</summary>
    private StashMaterial? MaterialOf(Dae dae, string name)
        => Manifest!.Materials.Find(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)
                                         && m.NamedIn.Contains(dae.Path, StringComparer.OrdinalIgnoreCase) && FillsASlot(m));

    /// <summary>Whether the model was made from the .dae: Blender's record says so, or both files are named alike.</summary>
    private bool MadeInto(string dae)
        => string.Equals(_source?.Path, dae, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFileNameWithoutExtension(_model), Path.GetFileNameWithoutExtension(dae), StringComparison.OrdinalIgnoreCase);

    /// <summary>The UV points of each of the model's materials, by its name as <see cref="NameOf"/> gives it. Read once.</summary>
    private Dictionary<string, HashSet<uint>> Points()
        => _points ??= Meshes().ToDictionary(g => g.Key, g => g.SelectMany(m => m.Uvs).Select(ColladaFile.UvPoint).OfType<uint>().ToHashSet(),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>The stash's .dae files the model can be from: those in its folder or naming a texture there, else all.</summary>
    private List<string> DaeFiles()
    {
        var all = Manifest!.Entries.Where(e => e.Kind == StashKind.Model && e.Path.EndsWith(".dae", StringComparison.OrdinalIgnoreCase)).Select(e => e.Path).ToList();
        if (all.Count < 2)
            return all;
        var named = Manifest.Materials.Where(m => m.NamedIn.Count > 0 && InAHome(m)).SelectMany(m => m.NamedIn).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var near = all.Where(d => named.Contains(d) || InAHome(d)).ToList();
        return near.Count > 0 ? near : all;
    }

    /// <summary>The <see cref="DaeFiles"/> with their UV points. Read once, on first use: they run to megabytes.</summary>
    private List<Dae> Daes()
    {
        if (_daes != null)
            return _daes;
        // The body parts a model has beside its own say nothing about where it came from.
        var model = Points().Where(p => !ModelMaterialLinks.IsSharedFeature(p.Key)).SelectMany(p => p.Value).ToHashSet();
        var daes = new List<Dae>();
        foreach (var dae in DaeFiles())
        {
            _cancel.ThrowIfCancellationRequested();
            var points = Full(Path.Combine(Folder!, dae.Replace('/', Path.DirectorySeparatorChar))) is { } file ? ColladaFile.UvPoints(file, _cancel) : new();
            var share = Share(model, points.Values.ToList());
            daes.Add(new Dae(dae, points, share < MinShare ? 0 : share));
        }
        return _daes = daes;
    }

    /// <summary>The stash's diffuse file named <paramref name="name"/>, as a material can be to say which texture is its own; one in the model's folder first.</summary>
    private StashEntry? DiffuseFileNamed(string name)
        => Manifest!.Entries.Where(e => e.Kind == StashKind.Texture && e.Purpose == TexturePurpose.Diffuse
                                        && string.Equals(Path.GetFileNameWithoutExtension(e.Path), name, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(e => InAHome(e.Path) ? 0 : 1)
                            .FirstOrDefault();

    /// <summary>How many of the model's material names the .dae names a material of, with textures that fill a slot.</summary>
    private int ModelNamesIn(string dae)
        => ModelNames().Count(name => Manifest!.Materials.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)
                                                                 && m.NamedIn.Contains(dae, StringComparer.OrdinalIgnoreCase) && FillsASlot(m)));

    /// <summary>The model's material names as <see cref="NameOf"/> gives them. Read once; empty for a model that can't be read.</summary>
    private HashSet<string> ModelNames()
    {
        if (_names != null)
            return _names;
        var facts = _model == null ? null : new ModelFileCache().Read(_model);
        return _names = facts is { Ok: true }
            ? facts.Materials.Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The material of a Sims extraction's CAS part, for a model of it: the model names its material after the part's
    /// file-safe name and LOD ("Fluffy_Style_lod0"), the stash after the part itself ("Fluffy Style").
    /// </summary>
    private StashMaterial? SimsPartNamed(string name)
    {
        if (Manifest!.SourceKind != "sims" || SimsLod.Match(name) is not { Success: true } lod)
            return null;
        var part = name[..lod.Index];
        return Manifest.Materials.Where(m => string.Equals(SimsPackageInspector.MakeSafeName(m.Name), part, StringComparison.OrdinalIgnoreCase))
                                 .FirstOrDefault(FillsASlot);
    }

    /// <summary>Whether the material's diffuse is in the model's or its source model's folder, or below it.</summary>
    private bool InAHome(StashMaterial material)
        => material.Textures.TryGetValue(TexturePurpose.Diffuse, out var diffuse) && InAHome(diffuse);

    private bool InAHome(string path)
        => Full(Path.Combine(Folder!, path.Replace('/', Path.DirectorySeparatorChar))) is { } file && _homes.Any(home => Inside(home, file) != null);

    /// <summary>
    /// A stash material named <paramref name="name"/> and more words, as a Unity creator names a model's
    /// material's colour variants ("UV1" → "UV1 1", "UV1 Black Gold"): of several, one with a diffuse, then the
    /// one that fills the most slots, then the first.
    /// </summary>
    private StashMaterial? MaterialNamedLonger(string name)
    {
        StashMaterial? best = null;
        (bool Diffuse, int Slots) most = (false, 0);
        foreach (var material in Manifest!.Materials)
        {
            if (!NamedLonger(material, name))
                continue;
            var slots = Slots(material);
            var rank = (slots.Exists(s => s.Type == TextureType.Diffuse), slots.Count);
            if (rank.CompareTo(most) > 0)
                (best, most) = (material, rank);
        }
        return best;
    }

    /// <summary>Whether the material is named <paramref name="name"/> and more words ("UV1 1", not "UV10").</summary>
    private static bool NamedLonger(StashMaterial material, string name)
        => material.Name.Length > name.Length && !char.IsLetterOrDigit(material.Name[name.Length])
        && material.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase);

    private bool FillsASlot(StashMaterial material) => Slots(material).Count > 0;

    /// <summary>The slots a stash material's textures fill, of those on disk.</summary>
    private List<(TextureType Type, string Path, bool Folder)> Slots(StashMaterial material)
        => StashApply.Plan(Absolute(material.Textures), Array.Empty<TextureType>())
                     .Where(p => p.Folder ? Directory.Exists(p.Path) : File.Exists(p.Path))
                     .ToList();

    /// <summary>
    /// The textures of the item the name's telling words point at: of several, one with a diffuse, then
    /// the one with a texture named in the fewest words. Of each purpose, a texture whose name holds the
    /// telling words comes first (the "Cow" of a set with a plain and a cow diffuse), of those the one
    /// named in the fewest words.
    /// </summary>
    private FoundTextures ByWords(string name)
    {
        var (list, names) = Items();
        var (telling, numbered) = names.TellingWords(name);
        bool Holds(StashEntry texture) => telling.All(TextureItemNames.WordsOf(texture.Path, numbered).Contains);
        int Words(StashEntry texture) => TextureItemNames.WordsOf(texture.Path, numbered).Count;

        TextureItem? best = null;
        (bool NoDiffuse, int Words) fewest = (true, int.MaxValue);
        foreach (var item in list.Items.Where(i => names.Names(name, i)))
        {
            var rank = (!item.Textures.Exists(t => t.Purpose == TexturePurpose.Diffuse), item.Textures.Where(Holds).Min(Words));
            if (best == null || rank.CompareTo(fewest) < 0)
                (best, fewest) = (item, rank);
        }
        if (best == null)
            return FoundTextures.None;

        var textures = new Dictionary<TexturePurpose, string>();
        foreach (var texture in best.Textures.Where(t => t.Purpose is not (TexturePurpose.Other or TexturePurpose.Matcap))
                                             .OrderBy(t => Holds(t) ? 0 : 1).ThenBy(t => Holds(t) ? Words(t) : 0))
            textures.TryAdd(texture.Purpose, texture.Path);
        return Found(textures, best, looks: true);
    }

    /// <summary>The folder's textures by item, sorted once on first use: reading their images takes a moment.</summary>
    private (TextureItemList Items, TextureItemNames Names) Items()
    {
        if (_items is { } done)
            return done;
        TextureItemList list;
        try
        {
            list = TextureItems.Build(Manifest!, Folder!, layout: true, _cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            list = new TextureItemList();   // a folder that can't be sorted just names nothing by words
        }
        _items = (list, new TextureItemNames(list.Items));
        return _items.Value;
    }

    private IReadOnlyDictionary<TexturePurpose, string> Absolute(IReadOnlyDictionary<TexturePurpose, string> textures)
    {
        var full = new Dictionary<TexturePurpose, string>();
        foreach (var (purpose, path) in textures)
            if (Full(Path.Combine(Folder!, path.Replace('/', Path.DirectorySeparatorChar))) is { } absolute)
                full[purpose] = absolute;
        return full;
    }

    /// <summary>The Blender sidecar's entry for <paramref name="model"/>, saved into <paramref name="folder"/>.</summary>
    private static BlenderExport? ExportOf(string folder, string model)
    {
        var relative = Relative(folder, model);
        return BlenderExports.Read(folder).FirstOrDefault(e => string.Equals(e.File, relative, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The folder's stash.json, or a scan of it, with Blender's models added; null when it can't be read.</summary>
    private static StashManifest? ReadManifest(string folder)
    {
        try
        {
            var manifest = StashManifest.Read(folder) ?? StashManifest.Scan(folder);
            BlenderExports.Merge(manifest, folder);
            return manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Relative(string folder, string file) => Path.GetRelativePath(folder, file).Replace('\\', '/');

    /// <summary><paramref name="full"/>'s path inside <paramref name="folder"/>, or null when it isn't in it.</summary>
    private static string? Inside(string folder, string full)
    {
        var root = folder + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length ? full[root.Length..] : null;
    }

    /// <summary>A typed path made full, without a trailing separator; null for one that can't be read.</summary>
    private static string? Full(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
