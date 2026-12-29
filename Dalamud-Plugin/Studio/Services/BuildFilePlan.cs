using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>One file a build writes, or skips, as the build window's Files view shows it.</summary>
internal sealed record PlannedFile
{
    /// <summary>The place it goes into, as the build knows it: "" for the default files, else an option of the pack.</summary>
    public required string Place { get; init; }

    public required string GamePath { get; init; }

    /// <summary>Where it is written in the mod folder.</summary>
    public required string Rel { get; init; }

    public required ResourceReplacement Recipe { get; init; }

    /// <summary>The item it is made for (its subject key) and the item's name.</summary>
    public required uint Item { get; init; }
    public required string ItemName { get; init; }

    /// <summary>The part of the item's set-up it is made from: a model, a material or a texture by index, the effect, or the whole item.</summary>
    public required Target Part { get; init; }

    /// <summary>That part in words: a model's race, a material's name, a texture's material and kind; empty for the whole item.</summary>
    public string PartName { get; init; } = string.Empty;

    /// <summary>The line under the node's name: a model's race, a material's preset, a texture's image.</summary>
    public string Sub { get; init; } = string.Empty;

    /// <summary>What it is made from, in words.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Why the build skips it; null when the build writes it.</summary>
    public string? Skip { get; init; }

    /// <summary>An earlier file with the same bytes: the build writes one file for both, and this game path points at it.</summary>
    public PlannedFile? SameFile { get; init; }
}

/// <summary>
/// Every file a build of the pack will write, without writing any: each item compiled as an open mod saves it
/// (<see cref="LiveCompiler"/>), each place as the build knows it (an option that is gone is the default files), and
/// each file at the path the build writes it (<see cref="BuildPaths"/>), with the placeholders the build writes once
/// and the files whose source is missing, which it skips. A material path two items write is the first one's, as the
/// build writes it once. Hair skeletons are left out: their names come from a random id at build time. Dalamud-free.
/// </summary>
internal static class BuildFilePlan
{
    public const string MadeByBuild = "Made by Build";
    private const string NotFound = "not found: Build skips this file";
    private const string NoTexture = "no texture made: Build skips this file";

    /// <param name="presetPath">The bundled preset a material is made from (MaterialPresetLibrary.FindPresetPath), null for none.</param>
    /// <param name="extras">What the default files carry beside items; an option's is on it.</param>
    public static List<PlannedFile> Plan(IReadOnlyList<ItemBuildRequest> items, IReadOnlyList<PackGroup> groups, Func<MaterialSetup, string?> presetPath,
        PackExtras? extras = null)
    {
        var paths = new BuildPaths(groups);
        var inputs = new LiveCompileInputs
        {
            OptionOf   = place => OptionRef.Parse(paths.Known(place)),
            PresetPath = presetPath,
            Groups     = groups,
        };

        var files = new List<PlannedFile>();
        // Where each place and game path is planned, by index into files. A material claims its path whatever comes of
        // it, as Build's writtenMaterials does. A known difference: Build claims a material's path before it finds the
        // material has no texture to point at, where the compile drops that material, so a later item's material at
        // the same path is planned while Build skips it. Any other file the build skips claims nothing: Build dedupes
        // (an effect's other files) only against what it placed, so a later item's file at the path is planned instead.
        var taken = new Dictionary<string, int>(StringComparer.Ordinal);
        var placeholders = new Dictionary<string, PlannedFile>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var compile = LiveCompiler.Compile(item, inputs);
            var made = new HashSet<(int Material, int Texture)>();
            foreach (var (key, recipe) in compile.Files)
            {
                var part = compile.Parts[key];
                var place = paths.Known(recipe.Option);
                var file = new PlannedFile
                {
                    Place = place, GamePath = recipe.GamePath, Rel = paths.RelFor(place, recipe.GamePath), Recipe = recipe,
                    Item = item.Subject.Key, ItemName = item.Subject.DisplayName, Part = part, PartName = PartNameOf(part, item),
                };
                file = part.Kind switch
                {
                    TargetKind.Model    => Model(file, item, paths),
                    TargetKind.Texture  => Texture(file, item, paths, placeholders),
                    TargetKind.Material => Material(file, item, presetPath, made),
                    TargetKind.Effect   => Effect(file, item),
                    _                   => Copied(file),
                };
                if (part.Kind == TargetKind.Texture && file.Skip == null)
                    made.Add((part.Index, part.SubIndex));

                // A file at a path another item writes into the same place is that item's: the build writes it once.
                var at = WriteConflict.KeyFor(OptionRef.Parse(place), file.GamePath);
                if (!taken.TryGetValue(at, out var index))
                {
                    taken[at] = files.Count;
                    files.Add(file);
                }
                else if (files[index] is { Skip: not null, Part.Kind: not TargetKind.Material })
                {
                    files[index] = file;
                }
            }
        }

        // Loose files come after the items', which keep their paths.
        foreach (var (place, own) in groups.SelectMany(g => g.Options.Select(o => (PackPlace.Of(g.Id, o.Id), o.Extras))).Prepend((PackPlace.Default, extras ?? new PackExtras())))
            foreach (var loose in own.Files)
                if (taken.TryAdd(WriteConflict.KeyFor(OptionRef.Parse(place), loose.GamePath), files.Count))
                    files.Add(Copied(new PlannedFile
                    {
                        Place = place, GamePath = loose.GamePath, Rel = paths.RelFor(place, loose.GamePath), Item = 0, ItemName = LooseFile,
                        Recipe = new ResourceReplacement { Option = place, GamePath = loose.GamePath, SourcePath = loose.Source },
                        Part = Target.ForPackOption(place),
                    }));
        return files;
    }

    /// <summary>What a file of no item is said to be set up in: the option's own list.</summary>
    public const string LooseFile = "added files";

    /// <summary>A model copied from its file, one of a slot of variants (its own name under modelvariants), or made from the game's.</summary>
    private static PlannedFile Model(PlannedFile file, ItemBuildRequest item, BuildPaths paths)
    {
        var model = item.Models[file.Part.Index];
        var race = model.RaceGender.DisplayName;
        if (model.UseDummy)
            return file with { Sub = race, Source = MadeByBuild };

        var source = file.Recipe.SourcePath;
        bool missing = BuildPaths.Missing(source);
        var rel = file.Rel;
        if (model.UseVariants)
        {
            var name = $"{model.RaceGender.RaceCode}_{MaterialNaming.SanitizeFileName(Path.GetFileNameWithoutExtension(source))}";
            rel = missing ? $"modelvariants/{name}.mdl" : paths.VariantFiles.Claim("modelvariants", name, ".mdl");
        }
        return file with { Rel = rel, Sub = race, Source = Path.GetFileName(source), Skip = missing ? NotFound : null };
    }

    /// <summary>
    /// A texture: one image of a slot of variants (its own name under variants), a placeholder (written once where the
    /// same one is loaded too), one made from a material made dyeable, or converted from its image.
    /// </summary>
    private static PlannedFile Texture(PlannedFile file, ItemBuildRequest item, BuildPaths paths, Dictionary<string, PlannedFile> placeholders)
    {
        var material = item.Materials[file.Part.Index];
        var recipe = file.Recipe;
        // An option's change of the slot is made from the slot as that option has it (TextureSlot.WithChange).
        var tex = recipe.Generated?.Slot ?? material.Textures[file.Part.SubIndex];
        if (recipe.Generated == null)
        {
            var image = recipe.SourcePath;
            bool missing = BuildPaths.Missing(image);
            var name = $"{MaterialNaming.SanitizeFileName(MaterialNaming.ComposeTextureName(material.Name, tex.Postfix))}_{MaterialNaming.SanitizeFileName(Path.GetFileNameWithoutExtension(image))}";
            var rel = missing ? $"variants/{name}.tex" : paths.VariantFiles.Claim("variants", name, ".tex");
            return file with { Rel = rel, Sub = Path.GetFileName(image), Source = Path.GetFileName(image), Skip = missing ? NotFound : null };
        }

        // Made from a dyeable diffuse: the build reads the diffuse first, and fails what it makes when it is gone.
        if (recipe.Generated.Dyeable is { } dyeable)
        {
            var from = Path.GetFileName(dyeable.DiffusePath);
            return file with { Sub = from, Source = from, Skip = BuildPaths.Missing(dyeable.DiffusePath) ? NotFound : null };
        }

        // A normal taking a dyeable diffuse's alpha is made from both, never one placeholder written once. Known
        // difference: a fully opaque diffuse gives no alpha, and Build writes the plain placeholder (deduped) instead.
        if (recipe.Generated.OpacityFrom is { Length: > 0 } opacityFrom)
        {
            var diffuse = Path.GetFileName(opacityFrom);
            var skip = BuildPaths.Missing(opacityFrom) ? $"{diffuse} {NotFound}"
                : !tex.UseWhiteDummy && BuildPaths.Missing(tex.SourcePath) ? NotFound
                : null;
            var normal = tex.UseWhiteDummy ? "Placeholder" : Path.GetFileName(tex.SourcePath);
            return file with { Sub = $"Alpha from {diffuse}", Source = $"{normal} with the alpha of {diffuse}", Skip = skip };
        }
        if (tex.UseWhiteDummy)
        {
            var colour = DummyTextureLibrary.Resolve(tex.Type, tex.DummyPreset).Label.ToLowerInvariant();
            file = file with { Sub = $"Placeholder · {colour}", Source = $"Placeholder, {colour}" };

            // The same bytes written already where this one is loaded too (the default files, or its own place): pointed at that file.
            var key = BuildPaths.PlaceholderKey(tex);
            if (placeholders.TryGetValue(key, out var earlier) && (earlier.Place.Length == 0 || earlier.Place == file.Place)
                && !PathNormalizer.SameGamePath(earlier.GamePath, file.GamePath))
                return file with { Rel = earlier.Rel, SameFile = earlier };
            if (earlier == null || earlier.Place.Length > 0 && file.Place.Length == 0)
                placeholders[key] = file;
            return file;
        }
        if (BuildPaths.MadeMask(tex))
            return file with { Sub = MadeByBuild, Source = MadeByBuild };

        var own = Path.GetFileName(tex.SourcePath);
        return file with { Sub = own, Source = own, Skip = BuildPaths.Missing(tex) ? NotFound : null };
    }

    /// <summary>A material: from its own file, its preset, or the game's material it copies. The build skips one without a file none of whose own textures it made.</summary>
    private static PlannedFile Material(PlannedFile file, ItemBuildRequest item, Func<MaterialSetup, string?> presetPath, HashSet<(int, int)> made)
    {
        int m = file.Part.Index;
        var material = item.Materials[m];
        if (material.SourcePath.Length > 0)
        {
            var own = Path.GetFileName(material.SourcePath);
            return file with { Sub = own, Source = own, Skip = BuildPaths.Missing(material.SourcePath) ? NotFound : null };
        }
        var source = file.Recipe.CloneGameMaterial || file.Recipe.CloneModMaterial ? Path.GetFileName(file.Recipe.TemplatePath)
            : presetPath(material) != null ? $"{ShaderInfo.DisplayName(material.ShaderType)} preset"
            : MadeByBuild;
        var dyeable = DyeableSetup.SourceFor(item, m);
        bool any = material.Textures.Where((tex, t) => tex.IsShared && !DyeableSetup.DropsSharedDiffuse(dyeable, tex) || made.Contains((m, t))).Any();
        // A material made dyeable from a diffuse that is gone fails, as its analysis does.
        var skip = !any ? NoTexture
            : dyeable != null && BuildPaths.Missing(dyeable.DiffusePath) ? $"dyeable diffuse {Path.GetFileName(dyeable.DiffusePath)} {NotFound}"
            : null;
        return file with { Sub = source, Source = source, Skip = skip };
    }

    /// <summary>The item's effect file, a copy of the game's or the user's own, or a file it needs beside it.</summary>
    private static PlannedFile Effect(PlannedFile file, ItemBuildRequest item)
    {
        var effect = item.Effect!;
        bool main = PathNormalizer.SameGamePath(file.GamePath, effect.GamePath);
        var source = main ? effect.SourcePath : file.Recipe.SourcePath;
        bool missing = main ? BuildPaths.Missing(source, effect.Content) : BuildPaths.Missing(source);
        var name = Path.GetFileName(main && source.Length == 0 ? effect.GameSource : source);
        return file with { Sub = name, Source = name, Skip = missing ? NotFound : null };
    }

    /// <summary>A file copied as it is: an animation's.</summary>
    private static PlannedFile Copied(PlannedFile file)
    {
        var name = Path.GetFileName(file.Recipe.SourcePath);
        return file with { Sub = name, Source = name, Skip = BuildPaths.Missing(file.Recipe.SourcePath) ? NotFound : null };
    }

    private static string PartNameOf(Target part, ItemBuildRequest item) => part.Kind switch
    {
        TargetKind.Model    => item.Models[part.Index].RaceGender.DisplayName,
        TargetKind.Material => item.Materials[part.Index].Name,
        TargetKind.Texture  => $"{item.Materials[part.Index].Name}, {item.Materials[part.Index].Textures[part.SubIndex].Type}",
        TargetKind.Effect   => "Effect",
        _                   => string.Empty,
    };

    // ── What the Files view shows of a file ─────────────────────────────────

    /// <summary>The item a file is set up in, as a place "Go to" leads to.</summary>
    public static NodePlace ItemPlace(PlannedFile file) => new("item:" + file.Item, file.ItemName, file.ItemName);

    /// <summary>
    /// The inspector's rows for a file, as (label, value, whether it is a problem): where it goes, the file it
    /// is one file with, the place it goes into, what it is made from and the part of the set-up it is made in.
    /// </summary>
    public static List<(string Label, string Value, bool Problem)> Rows(PlannedFile file, Func<string, string> placeLabel)
    {
        var rows = new List<(string, string, bool)>
        {
            ("Game path", file.GamePath, false),
            ("Mod path", file.Rel, false),
        };
        if (file.SameFile is { } same)
            rows.Add(("One file with", $"{Path.GetFileName(same.GamePath)} of {same.ItemName}", false));
        rows.Add(("Goes into", placeLabel(file.Place), false));
        rows.Add(("Made from", file.Skip is { } skip ? $"{file.Source}, {skip}" : file.Source, file.Skip != null));
        rows.Add(("Set up in", file.PartName.Length > 0 ? $"{file.ItemName} › {file.PartName}" : file.ItemName, false));
        return rows;
    }

    /// <summary>
    /// What "Go to" a file's item selects: the part it is made from, or the item itself where that part is not
    /// one of the item's own (a material copy the build adds, past the item's <paramref name="materials"/>).
    /// </summary>
    public static Target GoTo(PlannedFile file, int materials)
        => file.Part.Kind is TargetKind.Material or TargetKind.Texture && file.Part.Index >= materials
            ? new Target(TargetKind.Item, file.Item)
            : file.Part;

    /// <summary>How many files the view lists: "1 file", "12 files".</summary>
    public static string CountText(int count) => count == 1 ? "1 file" : $"{count} files";

    /// <summary>
    /// Whether a "Go to" (an issue, a report row) leaves the Files view for the set-up: one naming a part does. A
    /// pick on the left (an item, an option, a group) only marks its files there.
    /// </summary>
    public static bool LeavesFiles(Target reveal) => reveal.Kind is TargetKind.Model or TargetKind.Material or TargetKind.Texture or TargetKind.Effect or TargetKind.Meta;

    /// <summary>The first marked node, in the order the chains are laid out; null when none is.</summary>
    public static string? FirstMarked(NodeScene scene)
    {
        if (!scene.HasMarks)
            return null;
        foreach (var top in scene.Tops)
            if (scene.Find(top) is { } card && scene.Subtree(card).FirstOrDefault(inside => inside.Marked) is { } marked)
                return marked.Id;
        return null;
    }

    /// <summary>The key of what <paramref name="selection"/> marks (<see cref="FilePick.Key"/>), without making the pick.</summary>
    public static string PickKey(Target? selection) => selection switch
    {
        { Kind: TargetKind.Option } option                                          => "opt:" + option.Option,
        { Kind: TargetKind.Group } group when Guid.TryParse(group.Root, out var id) => "grp:" + id,
        { Item: > 0 } item                                                          => "item:" + item.Item,
        _                                                                           => FilePick.None.Key,
    };

    /// <summary>Whether two plans list the same files, each the same way: one planned again with nothing changed is the same.</summary>
    public static bool SameFiles(IReadOnlyList<PlannedFile> a, IReadOnlyList<PlannedFile> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
            if (Signature(a[i]) != Signature(b[i]))
                return false;
        return true;

        static (string, string, string, uint, Target, string, string, string, string?, string?, string?) Signature(PlannedFile f)
            => (f.Place, f.GamePath, f.Rel, f.Item, f.Part, f.PartName, f.Sub, f.Source, f.Skip, f.SameFile?.Place, f.SameFile?.GamePath);
    }

    /// <summary>What a selection on the left marks: an option's or a group's files, or those of the item it lies in.</summary>
    public static FilePick PickFor(Target? selection, IReadOnlyList<PlannedFile> plan, Func<string, NodePlace> placeOf) => selection switch
    {
        { Kind: TargetKind.Option } option                                            => FilePick.ForBuildPlace(option.Option, plan, placeOf),
        { Kind: TargetKind.Group } group when Guid.TryParse(group.Root, out var id)   => FilePick.ForBuildGroup(id, plan, placeOf),
        { Item: > 0 } item                                                            => FilePick.ForBuildItem(item.Item, plan),
        _                                                                             => FilePick.None,
    };
}

/// <summary>What the build window's Files view lists, taken on the render thread: each item's request and the pack's groups.</summary>
internal sealed record BuildFilesInput(IReadOnlyList<ItemBuildRequest> Items, IReadOnlyList<PackGroup> Groups, PackExtras? Extras = null);

/// <summary>
/// The build window's Files view: the plan of the pack's files, worked out on a worker while the view is shown, and
/// the scene of it with the pick on the left marked. The set-up is read once per state of the pack (its revision);
/// the files are planned again from what was read every few seconds, for source files that came or went on disk.
/// Dalamud-free.
/// </summary>
internal sealed class BuildFilesState
{
    /// <summary>How often the files are planned again while nothing changed, as the build window checks its issues.</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(2);

    private readonly Func<Func<List<PlannedFile>>, Task<List<PlannedFile>>> _run;
    private readonly Func<TimeSpan> _now;
    private Task<List<PlannedFile>>? _task;
    private int _asked = int.MinValue;
    private BuildFilesInput? _input;
    private TimeSpan _started;
    private NodeScene? _scene;
    private List<PlannedFile>? _scenePlan;
    private string? _scenePick;
    private FilePick? _pick;
    private List<PlannedFile>? _pickPlan;

    /// <param name="run">Runs the planning; a worker task by default.</param>
    /// <param name="now">The time, for planning again; a stopwatch by default.</param>
    public BuildFilesState(Func<Func<List<PlannedFile>>, Task<List<PlannedFile>>>? run = null, Func<TimeSpan>? now = null)
    {
        _run = run ?? (work => Task.Run(work));
        if (now == null)
        {
            var clock = Stopwatch.StartNew();
            now = () => clock.Elapsed;
        }
        _now = now;
    }

    /// <summary>The latest plan worked out; null before the first. A planning that finds the same files keeps the plan it had.</summary>
    public List<PlannedFile>? Plan { get; private set; }

    /// <summary>What the view says before the first plan is in.</summary>
    public const string Listing = "Listing the files";

    /// <summary>What it says when reading the set-up or planning failed.</summary>
    public const string Failed = "The files could not be listed.";

    /// <summary>Why reading the set-up or the latest planning failed, for the log; null when neither did.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>What the view says instead of a scene: null once a plan is in and nothing failed since.</summary>
    public string? Note => Failure != null ? Failed : Plan == null ? Listing : null;

    /// <summary>Whether a planning is running.</summary>
    public bool Busy => _task != null;

    /// <summary>The key of the pick the scene was last marked for (<see cref="BuildFilePlan.PickKey"/>).</summary>
    public string PickKey => _pick?.Key ?? string.Empty;

    /// <summary>
    /// Takes in a finished planning, and starts one: for a new <paramref name="revision"/>, from what
    /// <paramref name="take"/> copies on the caller's thread (once per revision); else from what it copied last,
    /// every <see cref="RecheckEvery"/>. A <paramref name="take"/> that throws is a failure until the next revision.
    /// </summary>
    public void Refresh(int revision, Func<BuildFilesInput> take)
    {
        TakeIn();
        if (_task != null)
            return;
        if (revision != _asked)
        {
            _asked = revision;
            try
            {
                _input = take();
            }
            catch (Exception ex)
            {
                _input = null;
                Failure = ex;
                return;
            }
        }
        else if (_input == null || _now() - _started < RecheckEvery)
        {
            return;
        }

        var input = _input;
        _started = _now();
        _task = _run(() => BuildFilePlan.Plan(input.Items, input.Groups, MaterialPresetLibrary.FindPresetPath, input.Extras));
        TakeIn();   // one that finished at once is shown at once
    }

    private void TakeIn()
    {
        if (_task is not { IsCompleted: true } done)
            return;
        _task = null;
        if (done.IsCompletedSuccessfully)
        {
            if (Plan == null || !BuildFilePlan.SameFiles(Plan, done.Result))
                Plan = done.Result;
            Failure = null;
        }
        else
        {
            Failure = done.Exception?.InnerException ?? (Exception?)done.Exception ?? new OperationCanceledException();
        }
    }

    /// <summary>What <paramref name="selection"/> marks in the plan, made again only when either changes.</summary>
    public FilePick Pick(Target? selection, Func<string, NodePlace> placeOf)
    {
        if (Plan is not { } plan)
            return FilePick.None;
        if (_pick == null || !ReferenceEquals(_pickPlan, plan) || _pick.Key != BuildFilePlan.PickKey(selection))
        {
            _pick = BuildFilePlan.PickFor(selection, plan, placeOf);
            _pickPlan = plan;
        }
        return _pick;
    }

    /// <summary>The plan's scene with <paramref name="selection"/>'s files marked, built again when either changes.</summary>
    public NodeScene? Scene(Target? selection, Func<string, NodePlace> placeOf)
    {
        if (Plan is not { } plan)
            return null;
        var pick = Pick(selection, placeOf);
        if (_scene == null || !ReferenceEquals(_scenePlan, plan) || _scenePick != pick.Key)
        {
            _scene = FileSceneBuilder.ForDraft(plan, placeOf, pick);
            _scenePlan = plan;
            _scenePick = pick.Key;
        }
        return _scene;
    }
}
