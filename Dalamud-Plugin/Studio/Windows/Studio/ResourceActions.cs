using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Studio.Services.Stash;
using InstantEdit.Studio.Windows.UI;
using LocalWidgets = InstantEdit.Ui.LocalWidgets;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// Replacing and adding the mod's own resources, and shaping its groups and options: a file dropped on
/// (or picked for) a tile replaces that resource; files dropped on an entry, an option, a group or the
/// contents pane are added, after asking where each one goes in the game and which option carries it —
/// one option for all of them, a new option of a group for each, or each its own. Each change is
/// written into the mod a moment later, and again whenever the file itself changes.
/// </summary>
internal sealed class ResourceActions
{
    private const string AddPopupId          = "Add files to the mod##StudioAddFiles";
    private const string RemovePopupId       = "Remove from the mod?##StudioRemoveFile";
    private const string NewMaterialPopupId  = "New material##StudioNewMaterial";
    private const string RemoveItemPopupId   = "Remove item?##StudioRemoveItem";
    private const string NewGroupPopupId     = "New group##StudioNewGroup";
    private const string NewOptionPopupId    = "New option##StudioNewOption";
    private const string RenamePopupId       = "Rename##StudioRename";
    private const string RemoveOptionPopupId = "Remove option?##StudioRemoveOption";
    private const string RemoveGroupPopupId  = "Remove group?##StudioRemoveGroup";
    private const string ClearPopupId        = "Discard material?##StudioClearMaterial";

    private readonly StudioHost _host;
    private readonly ModSession _session;

    /// <summary>Where the files being added go: all into one place, each into a new option of a group, or each where its row says.</summary>
    private enum AddMode { Together, OwnOptions, PerFile }

    private sealed class PendingAdd
    {
        public required string Source;
        public string GamePath = string.Empty;

        /// <summary>The path guessed from where the file was dropped, and the one last filled in for it: a row still holding that may be filled again.</summary>
        public string Guess = string.Empty, Auto = string.Empty;

        /// <summary>The path comes from the file's own folders (<see cref="DroppedGamePaths"/>), so nothing is filled in over it.</summary>
        public bool FromFolders;
        public OptionRef Option;
        public string OptionName = string.Empty;
    }

    private readonly List<PendingAdd> _adds = new();
    private AddMode _addMode;
    private OptionRef _addOption;
    private string? _addGroup;               // OwnOptions: the group the new options go into; null for a new group
    private string _newGroupName = string.Empty;
    private bool _newGroupMulti;
    private bool _samePath;
    private string _sharedPath = string.Empty;
    private ResourceRoot? _addContext;
    private bool _openAdd;

    /// <summary>Where the files went when their paths were last filled in from the group's pattern, and the looks being read for it.</summary>
    private int? _patternKey;
    private Task<List<(PendingAdd Row, string Path)>>? _looks;
    private CancellationTokenSource? _looksCancel;

    /// <summary>The most textures (new ones, and paths of a group) whose looks are read for one drop.</summary>
    private const int MaxLooks = 16;

    /// <summary>A group being made, or an option being added to one.</summary>
    private string _newName = string.Empty;
    private ModGroupType _newType;
    private readonly MetaEntryEditor _newItem;
    private string _newOptionGroup = string.Empty;
    private bool _openNewGroup, _openNewOption;

    /// <summary>A group (by id) or an option being renamed.</summary>
    private string? _renameGroup;
    private OptionRef? _renameOption;
    private string _renameText = string.Empty;
    private bool _openRename;

    private IReadOnlyList<OptionRef> _removeOptions = [];
    private string? _removeGroup;
    private bool _removeOptionFiles;
    private bool _openRemoveOption, _openRemoveGroup;

    private (string GamePath, IReadOnlyList<OptionRef> Options, string RelPath)? _remove;
    private bool _removeDeletes;
    private bool _openRemove;

    /// <summary>A material made here about to be thrown away, once confirmed.</summary>
    private (string GamePath, OptionRef Option, string FileName, bool Added)? _clear;
    private bool _openClear;

    /// <summary>Set when a dialog's change of meta.json could not be written; the dialog stays open and says so.</summary>
    private bool _writeFailed;

    /// <summary>A material being made, and the model meshes it is for (if any).</summary>
    private sealed class PendingMaterial
    {
        public string Folder = string.Empty;
        public string Name = string.Empty;
        public OptionRef Option;
        public string? CopyOf;
        public int Start;          // the copy first (when there is one), then each preset
        public string ModelPath = string.Empty;
        public OptionRef ModelOption;

        /// <summary>Which meshes of the model load it once made, with the material each has now.</summary>
        public bool[] Meshes = Array.Empty<bool>();
        public string[] MeshMaterials = Array.Empty<string>();
    }

    private PendingMaterial? _material;
    private bool _openMaterial;

    private AddedItem? _removeItem;
    private bool _removeItemFiles = true;
    private bool _openRemoveItem;

    public ResourceActions(StudioHost host, ModSession session)
    {
        _host  = host;
        _session = session;
        _newItem = new MetaEntryEditor(host.GameData);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Replacing
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Whether a node stands for a file the mod (or the game) has that a local file may replace.</summary>
    public static bool CanReplace(ResourceNode node)
        => node.Origin is OriginKind.ModFile or OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared or OriginKind.Added
        && ResourceKinds.AcceptedSources(node.GamePath).Count > 0;

    /// <summary>
    /// Puts <paramref name="source"/> where <paramref name="node"/> is: in each of <paramref name="options"/> where one
    /// node of a group's view stands for the file in several (<see cref="NodeActions.OptionsOf"/>).
    /// </summary>
    public void Replace(ResourceNode node, string source, IReadOnlyList<OptionRef>? options = null)
    {
        if (!ResourceKinds.Accepts(node.GamePath, source))
        {
            _session.Notify($"{Path.GetFileName(source)} can't replace {node.FileName}.", Severity.Warning);
            return;
        }
        if (options is { Count: > 1 })
        {
            _session.ReplaceFile(node.GamePath, options, source);
            return;
        }

        // A game file the mod only references (or a missing one) is provided through the default files
        // — or the option of the item added from the game it belongs to.
        var option = _session.OptionFor(node);
        if (_session.ReplaceFile(node.GamePath, option, source, vanilla: node.Origin == OriginKind.Vanilla))
            return;

        bool adds = node.Origin is OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared
                 || node.Origin == OriginKind.Added && node.Replacement?.IsNew == true;
        _session.SetReplacement(node.GamePath, option, source, adds);
        _session.Notify($"{node.FileName} ← {Path.GetFileName(source)}", Severity.Info);
        if (!option.IsDefault && !node.IsModContent)
            _session.Focus(Target.ForResource(string.Empty, PathNormalizer.GamePath(node.GamePath), option.Serialize()));
    }

    /// <summary>
    /// One file dropped on a tile replaces it; several become options at its game path, one each. Neither on a shared blank texture.
    /// On one file in several options (<paramref name="options"/>) one file replaces it in each, and several are refused
    /// with <paramref name="oneOnly"/>: they would become options of one.
    /// </summary>
    public FileDropRule DropRuleFor(ResourceNode node, IReadOnlyList<OptionRef>? options = null, string? oneOnly = null)
        => new(p => ModFileReplace.Block(node.GamePath, node.Origin == OriginKind.Vanilla) is { Length: > 0 } blocked ? blocked
                : p.Files.Count > 1 && p.Folders.Count == 0
                ? oneOnly ?? (p.Files.All(f => ResourceKinds.Accepts(node.GamePath, f)) ? null
                  : $"Each file must be able to replace {node.FileName}. Drop {string.Join(" / ", ResourceKinds.AcceptedSources(node.GamePath))} files.")
                : FileDrop.RejectForResource(p, node.GamePath),
            p =>
            {
                if (p.Files.Count > 1)
                    BeginAddAsOptions(p.Files, node);
                else
                    Replace(node, p.Files[0], options);
            });

    public void BrowseReplacement(ResourceNode node, IReadOnlyList<OptionRef>? options = null)
    {
        void Done(bool ok, List<string> paths)
        {
            if (ok && paths.Count > 0)
                Replace(node, paths[0], options);
        }

        LocalWidgets.Dialogs.OpenFileDialog($"Replace {node.FileName}", ResourceKinds.DialogFilter(node.GamePath), Done, 1);
    }

    /// <summary>
    /// Drops what is set up here for a resource. A material made here (its shader and every slot's
    /// image) is only thrown away after asking; anything else goes at once.
    /// </summary>
    public void ClearReplacement(ResourceNode node)
    {
        var option = _session.OptionFor(node);
        if (_session.FindReplacement(node.GamePath, option) is { Authored: not null })
        {
            _clear = (node.GamePath, option, node.FileName, node.Origin == OriginKind.Added);
            _openClear = true;
            return;
        }
        Clear(node.GamePath, option, node.FileName, node.Origin == OriginKind.Added);
    }

    /// <summary>
    /// Revert on one file in several options (a node of a group's view): what is set up for it goes in
    /// each. A material made here in one of them is thrown away only from that option's own view.
    /// </summary>
    public void ClearReplacements(ResourceNode node, IReadOnlyList<OptionRef> options)
    {
        var set = options.Where(option => _session.FindReplacement(node.GamePath, option) != null).ToList();
        foreach (var made in set)
        {
            if (_session.FindReplacement(node.GamePath, made) is { Authored: not null })
            {
                _session.Notify($"Open {_session.Project?.Meta.OptionLabel(made)} to revert the material made there.", Severity.Warning);
                return;
            }
        }
        var cleared = set.Where(option => _session.ClearReplacement(node.GamePath, option)).ToList();
        if (cleared.Count > 0 && _session.Project is { } project)
            _session.Notify($"Reverted {node.FileName} in {string.Join(", ", cleared.Select(project.Meta.OptionLabel))}.", Severity.Info);
    }

    private void Clear(string gamePath, OptionRef option, string fileName, bool added)
    {
        if (_session.ClearReplacement(gamePath, option))
            _session.Notify(added ? $"Removed {fileName} from the mod." : $"Reverted {fileName} to the mod's file.", Severity.Info);
    }

    /// <summary>Whether a file's game path can be typed anew: a file of the mod's own, not one still being written or made here.</summary>
    public bool CanChangeGamePath(ResourceNode node)
        => node.Origin == OriginKind.ModFile && node.IsModContent && !node.Pinned && node.AuthoredSlot == null
        && _session.FindReplacement(node.GamePath, _session.OptionFor(node)) == null;

    /// <summary>
    /// Points a file of the mod at the game path typed for it, in each of <paramref name="options"/> (its own option without
    /// them); the file stays where it is.
    /// </summary>
    public void ChangeGamePath(ResourceNode node, string typed, IReadOnlyList<OptionRef>? options = null)
    {
        var path = PathNormalizer.GamePath(typed);
        if (PathNormalizer.SameGamePath(path, node.GamePath))
            return;
        if (PathProblem(path, node.RelPath) is { } problem)
        {
            _session.Notify(problem, Severity.Warning);
            return;
        }
        var option = _session.OptionFor(node);
        if (options is not { Count: > 1 })
            options = [option];
        if (!_session.ChangeGamePath(options, node.GamePath, path, node.RelPath))
            return;
        _session.Notify(options.Count > 1 ? $"{node.FileName} now loads at {path} in {options.Count} options." : $"{node.FileName} now loads at {path}.", Severity.Info);
        // A group's view stays open: its one node stands for the file in several options.
        var root = options.Count > 1 && _session.Selection is { } picked && ResourceGraph.GroupOf(picked.Root) != null ? picked.Root : string.Empty;
        _session.Focus(Target.ForResource(root, path, option.Serialize()));
    }

    /// <summary>
    /// Asks before taking a file out of its option, or out of each of <paramref name="options"/> where one node
    /// of a group's view stands for the file in several (<see cref="NodeActions.OptionsOf"/>).
    /// </summary>
    public void AskRemove(ResourceNode node, IReadOnlyList<OptionRef>? options = null)
    {
        if (node.Origin != OriginKind.ModFile)
            return;
        _remove = (node.GamePath, options is { Count: > 0 } ? options : [node.Option], node.RelPath);
        _removeDeletes = false;
        _openRemove = true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // New materials and added items
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts making a new material for a model: in the folder its mesh's material lives in (or the
    /// model set's), named like that material with the next free letter, from a preset or as a copy
    /// of it — and, for a mesh (or a model with only one), loaded by that mesh once made.
    /// </summary>
    public void BeginNewMaterial(ResourceNode model, int mesh)
    {
        if (_session.Project == null)
            return;

        var current = mesh >= 0 ? model.EffectiveMaterial(mesh) : model.MaterialSlots.FirstOrDefault(n => n.Length > 0) ?? string.Empty;
        var resolved = ResolvedMaterial(model, current);
        int meshes = model.MeshSlots.Count;
        Start(model, resolved, current, m => m == mesh || meshes == 1);
    }

    /// <summary>
    /// Starts making a new material as a copy of <paramref name="material"/>, beside it — for the
    /// model that uses it, whose meshes on it now are ticked to load the new one.
    /// </summary>
    public void BeginNewMaterialFrom(ResourceNode material)
    {
        if (_session.Project == null || material.Kind != ResourceKind.Material)
            return;
        var model = _session.Graph.ParentsOf(material).FirstOrDefault(n => n.Kind == ResourceKind.Model);
        if (model == null)
        {
            var folder = Path.GetDirectoryName(material.GamePath)?.Replace('\\', '/') ?? string.Empty;
            _material = new PendingMaterial
            {
                Folder = folder,
                Name   = NextName(folder, Path.GetFileNameWithoutExtension(material.GamePath), material),
                Option = _session.OptionFor(material),
                CopyOf = material.GamePath,
            };
            _openMaterial = true;
            return;
        }
        Start(model, material, material.FileName, m =>
            string.Equals(Path.GetFileName(model.EffectiveMaterial(m)), material.FileName, StringComparison.OrdinalIgnoreCase));
    }

    private void Start(ResourceNode model, ResourceNode? copyOf, string like, Func<int, bool> ticked)
    {
        var folder = copyOf != null
            ? Path.GetDirectoryName(copyOf.GamePath)?.Replace('\\', '/') ?? string.Empty
            : ResourceNaming.MaterialFolder(Path.GetFileName(like)) ?? ResourceNaming.FallbackMaterialFolder(model.GamePath);

        var option = _session.OptionFor(model);
        int meshes = model.MeshSlots.Count;
        _material = new PendingMaterial
        {
            Folder        = folder,
            Name          = NextName(folder, Path.GetFileNameWithoutExtension(like), model),
            Option        = option,
            CopyOf        = copyOf?.GamePath,
            ModelPath     = model.GamePath,
            ModelOption   = option,
            Meshes        = Enumerable.Range(0, meshes).Select(ticked).ToArray(),
            MeshMaterials = Enumerable.Range(0, meshes).Select(model.EffectiveMaterial).ToArray(),
        };
        _openMaterial = true;
    }

    /// <summary>The material node a model's slot name resolves to in the graph, if any.</summary>
    public static ResourceNode? ResolvedMaterial(ResourceNode model, string name)
    {
        if (name.Length == 0)
            return null;
        var file = Path.GetFileName(name.Replace('\\', '/'));
        return model.Children.Select(c => c.Node)
            .FirstOrDefault(n => n.Kind == ResourceKind.Material && string.Equals(n.FileName, file, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A name for a new material: <paramref name="like"/> with its letter moved on until neither the mod nor the game has it yet.</summary>
    private string NextName(string folder, string like, ResourceNode model)
    {
        if (like.Length == 0)
            like = $"mt_{Path.GetFileNameWithoutExtension(model.GamePath)}_a";
        var stem = like.Length > 2 && like[^2] == '_' && char.IsLetter(like[^1]) ? like[..^1] : like + "_";
        for (char letter = 'a'; letter <= 'z'; letter++)
        {
            var name = stem + letter;
            var path = $"{folder}/{name}.mtrl";
            if (!TakenByMod(path) && !InGame(path))
                return name;
        }
        return stem + "new";
    }

    /// <summary>Whether the mod (or a replacement) already has a file at this game path.</summary>
    private bool TakenByMod(string gamePath)
    {
        var path = PathNormalizer.GamePath(gamePath);
        return _session.Graph.FindAll(path).Any(n => n.IsModContent)
            || _session.Project?.Sidecar.Replacements.Any(r => PathNormalizer.SameGamePath(r.GamePath, path)) == true;
    }

    /// <summary>Whether the game has a file at this path: a new material there would stand in for it everywhere it is used.</summary>
    private bool InGame(string gamePath) => _host.GameData.VanillaFiles.Exists(PathNormalizer.GamePath(gamePath));

    /// <summary>The note on a typed game path the game has no file at (<see cref="DroppedGamePaths.Note"/>), or null.</summary>
    public string? GamePathNote(string typed)
        => DroppedGamePaths.Note(typed, path => _session.Graph.FindAll(path).Count > 0 || TakenByMod(path), InGame);

    /// <summary>Asks before taking an item added from the game back out of the mod.</summary>
    public void AskRemoveItem(AddedItem item)
    {
        _removeItem = item;
        _removeItemFiles = true;
        _openRemoveItem = true;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Adding
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts adding files; asks where each goes, prefilled from <paramref name="context"/> (the entry
    /// they were dropped on), all into <paramref name="option"/> (the default files when not given).
    /// A folder among <paramref name="files"/> adds the files in it.
    /// </summary>
    public void BeginAdd(IEnumerable<string> files, ResourceRoot? context, OptionRef? option = null)
    {
        if (!StartAdd(files, context))
            return;
        _addMode   = AddMode.Together;
        _addOption = option ?? context?.Option ?? OptionRef.Default;
        _openAdd   = true;
    }

    /// <summary>Starts adding files as new options of a group, one each, at the game path the group's options share when they share one.</summary>
    public void BeginAddToGroup(IEnumerable<string> files, string groupId)
    {
        var meta = _session.Project?.Meta;
        var group = meta?.FindGroupView(groupId);
        var sample = group?.FileSets.Select(o => _session.Graph.OptionRoot(o.Ref)).FirstOrDefault(r => r is { Nodes.Count: > 0 });
        if (meta == null || group == null || !StartAdd(files, sample))
            return;
        _addMode  = AddMode.OwnOptions;
        _addGroup = PenumbraModMeta.TakesOptions(group) ? group.Id : null;
        SuggestSharedPath(meta, group);
        _openAdd  = true;
    }

    /// <summary>
    /// Several files dropped on one file of the mod: each becomes an option at its game path — of the
    /// group the file's option is in, or of a new group named after the file.
    /// </summary>
    public void BeginAddAsOptions(IEnumerable<string> files, ResourceNode node)
    {
        var meta = _session.Project?.Meta;
        if (meta == null || !StartAdd(files, _session.Graph.FindRoot(node.RootId)))
            return;
        var option = _session.OptionFor(node);
        var group = option.IsDefault ? null : meta.FindGroupView(option.Group);
        _addMode      = AddMode.OwnOptions;
        _addGroup     = group != null && PenumbraModMeta.TakesOptions(group) ? group.Id : null;
        _newGroupName = Path.GetFileNameWithoutExtension(node.GamePath);
        _newGroupMulti = false;
        _samePath     = true;
        _sharedPath   = node.GamePath;
        _openAdd      = true;
    }

    /// <summary>
    /// The files to add, those in dropped folders included, with where each goes: what its own folders say
    /// (<see cref="DroppedGamePaths.Of"/>), else a guess. False (and a message) when none is left.
    /// </summary>
    private bool StartAdd(IEnumerable<string> dropped, ResourceRoot? context)
    {
        if (_session.Project == null)
            return false;
        var paths = dropped.ToList();
        var files = paths.Concat(DroppedGamePaths.FilesIn(paths.Where(Directory.Exists), out bool more));
        _adds.Clear();
        _addContext   = context;
        _addGroup     = null;
        _newGroupName = string.Empty;
        _newGroupMulti = false;
        _samePath     = false;
        _sharedPath   = string.Empty;
        _patternKey   = null;
        StopLooks();
        foreach (var file in files.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var own = DroppedGamePaths.Of(file, InGame);
            var guess = own?.Path ?? GuessGamePath(file, context);
            _adds.Add(new PendingAdd
            {
                Source      = file,
                GamePath    = guess,
                Guess       = guess,
                Auto        = guess,
                FromFolders = own is { Sure: true },
                Option      = context?.Option ?? OptionRef.Default,
                OptionName  = Path.GetFileNameWithoutExtension(file),
            });
        }
        if (_adds.Count == 0)
            _session.Notify("No files to add there.", Severity.Warning);
        else if (more)
            _session.Notify($"Only the first {_adds.Count} files were listed.", Severity.Warning);
        return _adds.Count > 0;
    }

    /// <summary>
    /// When most of a group's options carry a file at the same game path that every file being added
    /// can stand in for (a texture switched between looks), the new options go there too. Files named as
    /// different textures (a mask and a normal) share no path, nor do files whose own folders say where each goes.
    /// </summary>
    private void SuggestSharedPath(PenumbraModMeta meta, ModGroupView group)
    {
        if (_adds.Any(a => a.FromFolders))
            return;
        var shared = AddPathPattern.Of(meta, group).FirstOrDefault(p => _adds.All(a => AddPathPattern.Fits(a.Source, p)));
        if (shared != null && shared.Options * 2 >= group.FileSets.Count)
        {
            _samePath   = true;
            _sharedPath = shared.GamePath;
        }
    }

    /// <summary>The group whose options show where a row's file goes: the one its option is in, or the one its new option joins.</summary>
    private ModGroupView? PatternGroup(PenumbraModMeta meta, PendingAdd add)
    {
        if (_addMode == AddMode.OwnOptions)
            return _addGroup != null ? meta.FindGroupView(_addGroup) : null;
        var option = _addMode == AddMode.Together ? _addOption : add.Option;
        return option.IsDefault ? null : meta.FindGroupView(option.Group);
    }

    /// <summary>What the pattern's paths depend on: where the files go.</summary>
    private int PatternKey()
    {
        var key = new HashCode();
        key.Add(_addMode);
        key.Add(_adds.Count);
        key.Add(_addMode == AddMode.Together ? _addOption : default);
        key.Add(_addMode == AddMode.OwnOptions ? _addGroup : null);
        if (_addMode == AddMode.PerFile)
            foreach (var add in _adds)
                key.Add(add.Option);
        return key.ToHashCode();
    }

    /// <summary>
    /// Fills the rows nobody typed into with the game paths the group they go into already uses (see
    /// <see cref="AddPathPattern"/>): by the files' names at once, and for textures the names leave open by
    /// their look, read in the background. A row the pattern says nothing for takes what the whole mod's paths
    /// say (<see cref="AddPathPattern.FromMod"/>), else goes back to its first guess.
    /// </summary>
    private void FillFromPattern(PenumbraModMeta meta, string modFolder)
    {
        StopLooks();
        bool distinct = _addMode != AddMode.OwnOptions;
        var modPaths = AddPathPattern.OfMod(meta);
        var open = new List<(List<PendingAdd> Rows, List<string> Sources, List<PatternPath> Paths, int[] Picked)>();
        foreach (var place in _adds.Where(a => a.GamePath == a.Auto && !a.FromFolders)
                     .GroupBy(a => (Group: PatternGroup(meta, a)?.Id, Option: _addMode == AddMode.PerFile ? a.Option : default)))
        {
            var rows = place.ToList();
            var sources = rows.Select(a => a.Source).ToList();
            var paths = place.Key.Group != null && meta.FindGroupView(place.Key.Group) is { } group ? AddPathPattern.Of(meta, group) : new List<PatternPath>();
            var picked = AddPathPattern.ByName(sources, paths, distinct);
            var left = Enumerable.Range(0, rows.Count).Where(i => picked[i] < 0).ToList();
            var fromMod = AddPathPattern.FromMod(left.Select(i => sources[i]).ToList(), left.Select(i => rows[i].Guess).ToList(), modPaths,
                picked.Where(p => p >= 0).Select(p => paths[p].GamePath).ToList(), distinct);
            for (int i = 0; i < rows.Count; i++)
                rows[i].GamePath = rows[i].Auto = picked[i] >= 0 ? paths[picked[i]].GamePath : fromMod[left.IndexOf(i)];

            int textures = Enumerable.Range(0, rows.Count).Count(i => picked[i] < 0 && AddPathPattern.IsTexture(sources[i]));
            if (textures is > 0 and <= MaxLooks && paths.Count(p => AddPathPattern.IsTexture(p.GamePath)) is > 0 and <= MaxLooks)
                open.Add((rows, sources, paths, picked));
        }
        if (open.Count == 0)
            return;

        var cancel = _looksCancel = new CancellationTokenSource();
        var token = cancel.Token;
        _looks = Task.Run(() =>
        {
            var filled = new List<(PendingAdd Row, string Path)>();
            foreach (var (rows, sources, paths, picked) in open)
            {
                var looks = sources.Select((s, i) => picked[i] < 0 && AddPathPattern.IsTexture(s) ? TextureLook.Of(s, token) : null).ToList();
                if (looks.All(l => l == null))
                    continue;
                var byLook = AddPathPattern.ByLook(picked, sources, paths, distinct, looks, AddPathPattern.LooksOf(paths, modFolder, token));
                for (int i = 0; i < rows.Count; i++)
                    if (picked[i] < 0 && byLook[i] >= 0)
                        filled.Add((rows[i], paths[byLook[i]].GamePath));
            }
            return filled;
        }, token);
    }

    /// <summary>Puts the paths the looks gave into their rows, those still untouched, once they are read.</summary>
    private void TakeLooks()
    {
        if (_looks is not { IsCompleted: true } looks)
            return;
        _looks = null;
        if (looks.Status != TaskStatus.RanToCompletion)
        {
            _ = looks.Exception;   // a look that could not be read fills nothing
            return;
        }
        foreach (var (row, path) in looks.Result)
            if (row.GamePath == row.Auto && _adds.Contains(row))
                row.GamePath = row.Auto = path;
    }

    private void StopLooks()
    {
        _looksCancel?.Cancel();
        _looksCancel = null;
        _looks = null;
    }

    public void BrowseAdd(ResourceRoot? context, OptionRef? option = null)
    {
        void Done(bool ok, List<string> paths)
        {
            if (ok && paths.Count > 0)
                BeginAdd(paths, context, option);
        }
        LocalWidgets.Dialogs.OpenFileDialog("Add files to the mod", ".*", Done, 64);
    }

    public void BrowseAddToGroup(string groupId)
    {
        void Done(bool ok, List<string> paths)
        {
            if (ok && paths.Count > 0)
                BeginAddToGroup(paths, groupId);
        }
        LocalWidgets.Dialogs.OpenFileDialog("Add files as separate options", ".*", Done, 256);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Groups and options
    // ─────────────────────────────────────────────────────────────────────────

    public void BeginNewGroup()
    {
        if (_session.Project == null)
            return;
        _newName = string.Empty;
        _newType = ModGroupType.Single;
        _newItem.Start(MetaEntryForm.New(global::InstantEdit.Studio.Services.Check.MetaType.Imc), isNew: true);
        _openNewGroup = true;
    }

    public void BeginNewOption(string groupId)
    {
        if (_session.Project?.Meta.FindGroupView(groupId) is not { } group)
            return;
        if (PenumbraModMeta.WhyNoNewChoice(group) is { } why)
        {
            _session.Notify(why, Severity.Warning);
            return;
        }
        _newOptionGroup = groupId;
        _newName = string.Empty;
        _justAdded = null;
        _openNewOption = true;
    }

    public void BeginRenameGroup(string groupId)
    {
        if (_session.Project?.Meta.FindGroupView(groupId) is not { } group)
            return;
        _renameGroup  = groupId;
        _renameOption = null;
        _renameText   = group.Name;
        _openRename   = true;
    }

    public void BeginRenameOption(OptionRef option)
    {
        if (_session.Project?.Meta is not { } meta || option.IsDefault)
            return;
        _renameGroup  = null;
        _renameOption = option;
        _renameText   = meta.OptionName(option);
        _openRename   = true;
    }

    // The option the New option box added last with "Add another", and whether its field takes the keyboard again.
    private string? _justAdded;
    private bool _focusName;

    public void AskRemoveOption(OptionRef option) => AskRemoveOptions([option]);

    public void AskRemoveOptions(IReadOnlyList<OptionRef> options)
    {
        if (options.Count == 0 || options.Any(o => o.IsDefault))
            return;
        _removeOptions = options;
        _removeOptionFiles = false;
        _openRemoveOption = true;
    }

    public void AskRemoveGroup(string groupId)
    {
        _removeGroup = groupId;
        _removeOptionFiles = false;
        _openRemoveGroup = true;
    }

    /// <summary>
    /// Where a file probably goes: an image becomes a .tex, and lands in the entry's model set folder
    /// (textures under texture/, materials under material/v0001/ or material/, models under model/) or next to the
    /// entry's other files. Without an entry the user types the path.
    /// </summary>
    private static string GuessGamePath(string source, ResourceRoot? context)
    {
        var name = Path.GetFileName(source).ToLowerInvariant();
        var ext = Path.GetExtension(name);
        if (ext is ".png" or ".jpg" or ".jpeg" or ".tga" or ".dds")
            name = Path.ChangeExtension(name, ".tex");
        var target = Path.GetExtension(name);

        var sample = context?.Nodes.FirstOrDefault(n => n.IsModContent)?.GamePath
                  ?? context?.Nodes.FirstOrDefault()?.GamePath;
        if (sample == null)
            return string.Empty;

        if (ResourceNaming.SetKey(sample) != null)
        {
            // The set folder of a real path (with its race code), not the grouping key.
            var set = sample;
            foreach (var marker in new[] { "/model/", "/material/", "/texture/", "/vfx/", "/animation/" })
            {
                int at = set.IndexOf(marker, StringComparison.Ordinal);
                if (at > 0)
                {
                    set = set[..at];
                    break;
                }
            }
            return target switch
            {
                ".tex"  => $"{set}/texture/{name}",
                ".mtrl" => $"{ResourceNaming.FallbackMaterialFolder($"{set}/model/{name}")}/{name}",   // faces and ears have no v0001
                ".mdl"  => $"{set}/model/{name}",
                _       => $"{set}/{name}",
            };
        }

        int slash = sample.LastIndexOf('/');
        return slash > 0 ? $"{sample[..slash]}/{name}" : name;
    }

    private const string BadSegments = "Game paths can't contain \".\" or \"..\" folders, or : * ? \" < > |.";

    private static string? PathProblem(string gamePath, string source)
    {
        var path = PathNormalizer.GamePath(gamePath);
        if (path.Length == 0)
            return "Enter a game path.";
        if (!PathNormalizer.LooksLikeGamePath(path))
            return "Not a valid game path (use folder/name.ext with forward slashes).";
        if (!PathNormalizer.HasStorableSegments(path))
            return BadSegments;
        if (!ResourceKinds.Accepts(path, source))
        {
            var accepted = ResourceKinds.AcceptedSources(path);
            return accepted.Count == 0
                ? "Files can't be added at that type of path."
                : $"{Path.GetExtension(source)} files can't be used for {Path.GetExtension(path)}. Use {string.Join(" / ", accepted)}.";
        }
        return null;
    }

    /// <summary>The game path a row's file goes to: the one shared by every file, or its own.</summary>
    private string PathOf(PendingAdd add) => PathNormalizer.GamePath(_samePath ? _sharedPath : add.GamePath);

    // ─────────────────────────────────────────────────────────────────────────
    // Popups
    // ─────────────────────────────────────────────────────────────────────────

    public void DrawPopups()
    {
        Open(ref _openAdd, AddPopupId);
        Open(ref _openRemove, RemovePopupId);
        Open(ref _openMaterial, NewMaterialPopupId);
        Open(ref _openRemoveItem, RemoveItemPopupId);
        Open(ref _openNewGroup, NewGroupPopupId);
        Open(ref _openNewOption, NewOptionPopupId);
        Open(ref _openRename, RenamePopupId);
        Open(ref _openRemoveOption, RemoveOptionPopupId);
        Open(ref _openRemoveGroup, RemoveGroupPopupId);
        Open(ref _openClear, ClearPopupId);

        DrawAddPopup();
        DrawRemovePopup();
        DrawNewMaterialPopup();
        DrawRemoveItemPopup();
        DrawNewGroupPopup();
        DrawNewOptionPopup();
        DrawRenamePopup();
        DrawRemoveOptionPopup();
        DrawRemoveGroupPopup();
        DrawClearPopup();

        void Open(ref bool flag, string id)
        {
            if (!flag)
                return;
            ImGui.OpenPopup(id);
            flag = false;
            _writeFailed = false;
        }
    }

    /// <summary>
    /// Makes a dialog's change of meta.json; true when the dialog can close. When it could not be
    /// written nothing changed: the dialog stays open and says so (the status line says why).
    /// </summary>
    private bool Wrote(Action change)
    {
        _session.StructureFailed = false;
        change();
        _writeFailed = _session.StructureFailed;
        return !_writeFailed;
    }

    /// <summary>The line a dialog shows after its change could not be written.</summary>
    private void DrawWriteFailure()
    {
        if (_writeFailed)
            ImGui.TextColored(Theme.Bad, "Could not save meta.json, so nothing changed. Try again.");
    }

    private void DrawClearPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(ClearPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        if (_session.Project == null || _clear is not { } clear)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted($"Discard the material set up for {clear.FileName}?");
        ImGui.TextColored(Theme.Muted, "Its shader and all texture slot images will be removed. This can't be undone.");
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        bool confirmed = ImGui.Button("Discard", new Vector2(Theme.S(130), 0));
        ImGui.PopStyleColor();
        if (confirmed)
        {
            Clear(clear.GamePath, clear.Option, clear.FileName, clear.Added);
            _clear = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || key == DialogKey.Cancel)
        {
            _clear = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    // ── Groups and options ───────────────────────────────────────────────────

    private void DrawNewGroupPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(NewGroupPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys(fieldFirst: true);
        if (_session.Project is not { } project)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        Lu.HintWrapped("Creates a Penumbra option group. Drop files onto it afterwards to turn each into an option.");
        ImGui.Spacing();
        Lu.Label("Name");
        ImGui.SetNextItemWidth(Theme.S(320));
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        bool enter = ImGui.InputText("##groupname", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue) || key == DialogKey.Confirm;
        DrawNewGroupType();
        bool imc = _newType == ModGroupType.Imc;
        if (imc)
            _newItem.Draw();

        var name = _newName.Trim();
        string? problem = name.Length == 0 ? "Enter a name."
                        : project.Meta.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)) ? "The mod already has a group with that name."
                        : imc ? MetaEntryForm.Problem(_newItem.Json)
                        : null;
        if (problem != null)
        {
            Lu.Label(string.Empty);
            ImGui.TextColored(Theme.Warn, problem);
        }

        DrawWriteFailure();
        ImGui.Spacing();
        using (Lu.Disabled(problem != null))
        {
            if ((Lu.PrimaryButton("Create", FontAwesomeIcon.FolderPlus, width: Theme.S(140)) || enter) && problem == null)
            {
                string? id = null;
                if (Wrote(() => id = imc ? _session.AddImcGroup(name, _newItem.Json) : _session.AddGroup(name, _newType)) && id != null)
                {
                    ListByOption();
                    _session.Notify(_newType is ModGroupType.Single or ModGroupType.Multi ? $"Created group {name}. Drop files onto it to add options."
                        : $"Created group {name}. Add its options on the right.", Severity.Info);
                    _session.FocusGroup(id);
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>A group was made: listed by item the list shows no groups, so it turns to options, where the new one is.</summary>
    private void ListByOption()
    {
        var cfg = _host.Configuration;
        if (cfg.ContentsByOption)
            return;
        cfg.ContentsByOption = true;
        cfg.Save();
    }

    /// <summary>The four kinds of group, as radio buttons after a label.</summary>
    private void DrawNewGroupType()
    {
        Lu.Label("Selection type");
        foreach (var type in new[] { ModGroupType.Single, ModGroupType.Multi, ModGroupType.Combining, ModGroupType.Imc })
        {
            if (type != ModGroupType.Single)
                ImGui.SameLine();
            var label = type switch { ModGroupType.Single => "single", ModGroupType.Multi => "multiple", _ => ResourceStyle.GroupTypeLabel(type) };
            if (ImGui.RadioButton($"{label}##type{type}", _newType == type))
                _newType = type;
            Lu.Tooltip(ResourceStyle.GroupTypeHelp(type));
        }
    }

    /// <summary>Pick one (Single) or pick any (Multi), as two radio buttons after a label.</summary>
    private static void DrawGroupTypeChoice(ref bool multi)
    {
        Lu.Label("Selection type", "Single: one option at a time. Multi: any number, up to 32 options.");
        if (ImGui.RadioButton("single##single", !multi))
            multi = false;
        Lu.Tooltip(ResourceStyle.GroupTypeHelp(ModGroupType.Single));
        ImGui.SameLine();
        if (ImGui.RadioButton("multiple##multi", multi))
            multi = true;
        Lu.Tooltip(ResourceStyle.GroupTypeHelp(ModGroupType.Multi));
    }

    private void DrawNewOptionPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(NewOptionPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        if (_session.Project?.Meta.FindGroupView(_newOptionGroup) is not { } group)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        // An option of a combining or IMC group has no files, so there is nothing to open afterwards.
        bool bare = group.Type is ModGroupType.Combining or ModGroupType.Imc;
        ImGui.TextUnformatted($"New option in {group.Name}");
        if (_justAdded != null)
            ImGui.TextColored(Theme.Good, $"Added {_justAdded}.");
        else
            ImGui.TextColored(Theme.Muted, group.Type == ModGroupType.Imc ? "Pick the parts it switches afterwards."
                : bare ? "Its combinations start with the files they have without it."
                : "Starts empty. Drop files onto it to add them.");
        ImGui.Spacing();
        Lu.Label("Name");
        ImGui.SetNextItemWidth(Theme.S(320));
        if (ImGui.IsWindowAppearing() || _focusName)
            ImGui.SetKeyboardFocusHere();
        _focusName = false;
        bool enter = ImGui.InputTextWithHint("##optionname", "Red, Short, Matte", ref _newName, 128, ImGuiInputTextFlags.EnterReturnsTrue) || key == DialogKey.Confirm;

        var name = _newName.Trim();
        string? problem = name.Length == 0 ? "Enter a name."
                        : group.Options.Any(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) ? $"{group.Name} already has an option with that name."
                        : PenumbraModMeta.WhyNoNewChoice(group);
        if (problem != null)
        {
            Lu.Label(string.Empty);
            ImGui.TextColored(Theme.Warn, problem);
        }

        List<OptionRef>? Make() => bare ? _session.AddChoice(group.Id, name) ? [] : null : _session.MakeOptions(group.Id, null, new[] { name });

        DrawWriteFailure();
        ImGui.Spacing();
        using (Lu.Disabled(problem != null))
        {
            if ((Lu.PrimaryButton("Add", FontAwesomeIcon.Plus, width: Theme.S(140)) || enter) && problem == null)
            {
                List<OptionRef>? made = null;
                if (Wrote(() => made = Make()))
                {
                    if (made is [var option])
                        _session.FocusOption(option);
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Add another", new Vector2(Theme.S(120), 0)) && problem == null)
            {
                List<OptionRef>? made = null;
                if (Wrote(() => made = Make()) && made != null)
                {
                    _justAdded = name;
                    _newName = string.Empty;
                    _focusName = true;
                }
            }
        }
        Lu.Tooltip("Adds this option and stays open for the next.");
        ImGui.SameLine();
        if (ImGui.Button(_justAdded != null ? "Done" : "Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawRenamePopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(RenamePopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        var meta = _session.Project?.Meta;
        var group = _renameGroup != null ? meta?.FindGroupView(_renameGroup) : _renameOption is { } o ? meta?.FindGroupView(o.Group) : null;
        if (meta == null || group == null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted(_renameOption is { } renaming ? $"Rename {meta.OptionLabel(renaming)}" : $"Rename group {group.Name}");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(Theme.S(360));
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        bool enter = ImGui.InputText("##rename", ref _renameText, 128, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll)
                     || key == DialogKey.Confirm;

        var name = _renameText.Trim();
        string? problem = name.Length == 0 ? "Enter a name."
                        : _renameOption is { } option
                            ? group.Options.Any(x => x.Ref != option && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) ? $"{group.Name} already has an option with that name." : null
                            : meta.Groups.Any(g => g.Id != group.Id && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)) ? "The mod already has a group with that name." : null;
        if (problem != null)
            ImGui.TextColored(Theme.Warn, problem);
        else if (_renameOption == null)
            ImGui.TextColored(Theme.Faint, "Collections store selections by group name, so renaming may reset them.");

        DrawWriteFailure();
        ImGui.Spacing();
        using (Lu.Disabled(problem != null))
        {
            if ((Lu.PrimaryButton("Rename", FontAwesomeIcon.Check, width: Theme.S(120)) || enter) && problem == null)
            {
                var renamed = _renameOption;
                if (Wrote(() =>
                    {
                        if (renamed is { } option)
                            _session.RenameOption(option, name);
                        else
                            _session.RenameGroup(group.Id, name);
                    }))
                    ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawRemoveOptionPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(RemoveOptionPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var project = _session.Project;
        if (project == null || _removeOptions.Count == 0 || !_removeOptions.All(project.Meta.OptionExists))
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var options = _removeOptions;
        ImGui.TextUnformatted($"Remove {(options.Count == 1 ? project.Meta.OptionLabel(options[0]) : $"{options.Count} options")} from the mod?");
        int files = options.Sum(o => project.Meta.FilesOf(o).Count());
        int yours = project.Sidecar.Replacements.Count(r => options.Contains(OptionRef.Parse(r.Option)));
        DrawRemoveDetails(files, yours);

        if (ConfirmRemove() && Wrote(() => _session.RemoveOptions(options, _removeOptionFiles)))
        {
            _removeOptions = [];
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawRemoveGroupPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(RemoveGroupPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var project = _session.Project;
        if (project == null || _removeGroup == null || project.Meta.FindGroupView(_removeGroup) is not { } group)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted($"Remove group {group.Name} and its {group.Options.Count} option(s) from the mod?");
        var sets = group.FileSets.Select(o => o.Ref).ToHashSet();
        int files = sets.Sum(o => project.Meta.FilesOf(o).Count());
        int yours = project.Sidecar.Replacements.Count(r => sets.Contains(OptionRef.Parse(r.Option)));
        DrawRemoveDetails(files, yours);

        if (ConfirmRemove(RemoveGroupBlock?.Invoke(group.Id)) && Wrote(() => _session.RemoveGroup(group.Id, _removeOptionFiles)))
        {
            _removeGroup = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawRemoveDetails(int files, int yours)
    {
        ImGui.TextColored(Theme.Muted, files == 0 ? "Has no files." : $"Its {files} file(s) will no longer be used.");
        if (yours > 0)
            ImGui.TextColored(Theme.Muted, $"Your {yours} file(s) set up for it will also be removed.");
        ImGui.TextColored(Theme.Muted, "You can undo this in Save history.");
        if (files > 0)
            Lu.Checkbox("Also delete its unused files from the mod folder", ref _removeOptionFiles);
        DrawWriteFailure();
        ImGui.Spacing();
    }

    /// <summary>Why a group can't be removed now (set by the window); null when it can.</summary>
    public Func<string, string?>? RemoveGroupBlock { get; set; }

    /// <summary>
    /// A red Remove button and Cancel; true when Remove was clicked (Cancel or Escape closes the popup itself). Remove waits while
    /// <paramref name="block"/> says why.
    /// </summary>
    private bool ConfirmRemove(string? block = null)
    {
        // A move or a file on its way in is worked out by the options' places: none goes until it is in.
        var why = _session.EntriesBlock ?? block;
        bool confirmed;
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        using (Lu.Disabled(why != null))
            confirmed = ImGui.Button("Remove", new Vector2(Theme.S(110), 0)) && why == null;
        ImGui.PopStyleColor();
        if (why != null)
            Lu.Tooltip(why);
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || Confirm.Keys() == DialogKey.Cancel)
        {
            _removeOptions = [];
            _removeGroup = null;
            ImGui.CloseCurrentPopup();
        }
        return confirmed;
    }

    private void DrawNewMaterialPopup()
    {
        Lu.CenterNextPopup();
        ImGui.SetNextWindowSizeConstraints(new Vector2(Theme.S(520), 0), new Vector2(Theme.S(900), Theme.S(700)));
        if (!ImGui.BeginPopupModal(NewMaterialPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();

        var project = _session.Project;
        if (project == null || _material is not { } m)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        Lu.HintWrapped("Creates a new material in the mod. Assign it to a model slot to use it.");
        ImGui.Spacing();

        Lu.Label("Name", "File name without .mtrl. Keep the item name prefix (mt_c0201e6114_a) so the game can find gear and feature materials.");
        ImGui.SetNextItemWidth(Theme.S(360));
        ImGui.InputText("##mtrlname", ref m.Name, 128);
        Lu.Label("Folder", "Game path to the model set's material folder for this item variant.");
        ImGui.SetNextItemWidth(Theme.S(360));
        ImGui.InputText("##mtrlfolder", ref m.Folder, 256);

        var name = MaterialNaming.SanitizeFileName(m.Name.Trim());
        if (name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            name = name[..^5];
        var path = PathNormalizer.GamePath($"{m.Folder.Trim().TrimEnd('/')}/{name}.mtrl");
        string? problem = name.Length == 0 ? "Enter a name."
                        : !PathNormalizer.LooksLikeGamePath(path) ? "Not a valid game path (use forward slashes and no drive letter)."
                        : !PathNormalizer.HasStorableSegments(path) ? BadSegments
                        : TakenByMod(path) ? "The mod already has a material there. Edit it or pick another name."
                        : InGame(path) ? "The game already has a material with that name. Pick another name."
                        : null;
        Lu.Label(string.Empty);
        ImGui.TextColored(problem != null ? Theme.Warn : Theme.Faint, problem ?? path);

        ImGui.Spacing();
        Lu.Label("Start from", "A copy keeps the original's shader, colour table and textures. A preset starts clean.");
        var starts = new List<string>();
        if (m.CopyOf != null)
            starts.Add($"Copy of {Path.GetFileName(m.CopyOf)}");
        starts.AddRange(MaterialPresets.Names.Select(n => $"Preset: {n}"));
        m.Start = Math.Clamp(m.Start, 0, starts.Count - 1);
        ImGui.SetNextItemWidth(Theme.S(360));
        Lu.Combo("##mtrlstart", ref m.Start, starts.ToArray());

        Lu.Label("Destination", "Where to add it in the mod: default files or a group option.");
        DrawOptionCombo("##mtrloption", project.Meta, ref m.Option);

        if (m.Meshes.Length > 0)
        {
            Lu.Label("Assign to", $"Meshes on {Path.GetFileName(m.ModelPath)} that will use this material. Meshes sharing a material can be split.");
            ImGui.BeginGroup();
            for (int i = 0; i < m.Meshes.Length; i++)
            {
                var now = Path.GetFileNameWithoutExtension(m.MeshMaterials[i]);
                Lu.Checkbox($"Mesh {i}##usefor{i}", ref m.Meshes[i]);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, now.Length > 0 ? $"currently {now}" : "no material");
            }
            ImGui.EndGroup();
        }

        ImGui.Spacing();
        using (Lu.Disabled(problem != null))
        {
            if ((Lu.PrimaryButton("Create", FontAwesomeIcon.Plus, width: Theme.S(140)) || key == DialogKey.Confirm) && problem == null)
            {
                bool copy = m.CopyOf != null && m.Start == 0;
                var preset = copy ? null : MaterialPresets.All[Math.Clamp(m.Start - (m.CopyOf != null ? 1 : 0), 0, MaterialPresets.All.Count - 1)];
                if (_session.NewMaterial(path, m.Option, preset, copy ? m.CopyOf : null) != null)
                {
                    var assigned = new List<int>();
                    if (m.Meshes.Any(t => t) && _session.Graph.Find(m.ModelPath, m.ModelOption) is { } model)
                    {
                        for (int i = 0; i < m.Meshes.Length; i++)
                        {
                            if (!m.Meshes[i])
                                continue;
                            // Named the way the mesh names its material now: by file name, or by full path.
                            var reference = m.MeshMaterials[i].TrimStart('/').Contains('/') ? path : $"/{name}.mtrl";
                            _session.ReassignMaterial(model, i, reference);
                            assigned.Add(i);
                        }
                    }
                    var loadedBy = assigned.Count == 0 ? string.Empty
                                 : assigned.Count == 1 ? $", assigned to mesh {assigned[0]}"
                                 : $", assigned to meshes {string.Join(", ", assigned)}";
                    _session.Notify($"Added {name}.mtrl to the mod{loadedBy}. Set up its textures.", Severity.Info);
                    _session.Focus(Target.ForResource(string.Empty, path, m.Option.Serialize()));
                    _material = null;
                    ImGui.CloseCurrentPopup();
                }
                // Not made: the dialog stays open with what was typed; the session said why.
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
        {
            _material = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawRemoveItemPopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(RemoveItemPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();

        if (_session.Project == null || _removeItem is not { } item)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted($"Remove {item.Name} from the mod?");
        var files = _session.FilesAddedFor(item);
        if (files.Count > 0)
        {
            Lu.Checkbox($"Also remove the {files.Count} file(s) added for it", ref _removeItemFiles);
            Lu.Tooltip(string.Join("\n", files.Take(30).Select(r => r.GamePath)));
            if (!_removeItemFiles)
                ImGui.TextColored(Theme.Muted, "Your files stay in the mod; only the game files are removed from the list.");
        }
        else
        {
            ImGui.TextColored(Theme.Muted, "Its game files will be removed from the list. Nothing in the mod changes.");
        }

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        bool confirmed = ImGui.Button("Remove", new Vector2(Theme.S(120), 0));
        ImGui.PopStyleColor();
        if (confirmed)
        {
            _session.RemoveAddedItem(item, _removeItemFiles && files.Count > 0);
            _removeItem = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || key == DialogKey.Cancel)
        {
            _removeItem = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawAddPopup()
    {
        Lu.CenterNextPopup();
        ImGui.SetNextWindowSizeConstraints(new Vector2(Theme.S(640), 0), new Vector2(Theme.S(1200), Theme.S(760)));
        if (!ImGui.BeginPopupModal(AddPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        // Many fields: a key pressed in one only leaves it, so what is typed in the others stays.
        var pressed = Confirm.Keys(fieldFirst: true);

        var project = _session.Project;
        if (project == null || _adds.Count == 0)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        var meta = project.Meta;
        if (PatternKey() is var key && key != _patternKey)
        {
            _patternKey = key;
            FillFromPattern(meta, project.FolderPath);
        }
        TakeLooks();

        Lu.HintWrapped("Set each file's game path and where it goes in the mod.");
        ImGui.Spacing();

        // ── Where they go in the mod ─────────────────────────────────────────
        Lu.Label("Add to", "Where the files go: one destination for all, a new option each, or a destination per file.");
        if (ImGui.RadioButton("One destination##together", _addMode == AddMode.Together))
            _addMode = AddMode.Together;
        ImGui.SameLine();
        if (ImGui.RadioButton("New option each##own", _addMode == AddMode.OwnOptions))
        {
            _addMode = AddMode.OwnOptions;
            if (_addGroup != null && meta.FindGroupView(_addGroup) is { } current && !_samePath)
                SuggestSharedPath(meta, current);
        }
        Lu.Tooltip("Each file becomes an option in a group, named after the file.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Choose per file##perfile", _addMode == AddMode.PerFile))
            _addMode = AddMode.PerFile;

        ModGroupView? group = null;
        switch (_addMode)
        {
            case AddMode.Together:
                Lu.Label("Destination", "Default files (always on) or a group option.");
                DrawOptionCombo("##addoption", meta, ref _addOption);
                break;

            case AddMode.OwnOptions:
                group = DrawGroupPicker(meta);
                break;
        }

        // ── Where they go in the game ────────────────────────────────────────
        ImGui.Spacing();
        Lu.Label("Game path", "Game path for the added files.");
        Lu.Checkbox("Same for every file", ref _samePath);
        if (_samePath)
        {
            Lu.Label(string.Empty);
            if (_sharedPath.Length == 0 && _adds.Count > 0)
                _sharedPath = _adds[0].GamePath;
            ImGui.SetNextItemWidth(Theme.S(460));
            ImGui.InputTextWithHint("##sharedpath", "chara/common/texture/name.tex", ref _sharedPath, 512);
            ImGui.SameLine();
            DrawPathSuggestions(meta, PatternGroup(meta, _adds[0]), ref _sharedPath, null);
            if (GamePathNote(_sharedPath) is { } unknown)
            {
                Lu.Label(string.Empty);
                ImGui.TextColored(Theme.Muted, unknown);
            }
        }

        // ── The files ────────────────────────────────────────────────────────
        ImGui.Spacing();
        var problems = new Dictionary<int, string>();
        var notes = new Dictionary<int, string>();
        Check(meta, group, problems, notes);
        string? general = GeneralProblem(meta, group);

        int remove = -1;
        int columns = 2 + (_samePath ? 0 : 1) + (_addMode == AddMode.Together ? 0 : 1);
        float tableH = Math.Min(Theme.S(420), (ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing()) * (_adds.Count + 1));
        if (ImGui.BeginTable("##adds", columns, ImGuiTableFlags.RowBg | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(Math.Max(Theme.S(620), ImGui.GetContentRegionAvail().X), tableH)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("File", ImGuiTableColumnFlags.WidthFixed, Theme.S(200));
            if (!_samePath)
                ImGui.TableSetupColumn("Game path", ImGuiTableColumnFlags.WidthStretch, 1f);
            if (_addMode == AddMode.OwnOptions)
                ImGui.TableSetupColumn("Option", ImGuiTableColumnFlags.WidthStretch, _samePath ? 1f : 0.6f);
            else if (_addMode == AddMode.PerFile)
                ImGui.TableSetupColumn("Destination", ImGuiTableColumnFlags.WidthStretch, _samePath ? 1f : 0.6f);
            ImGui.TableSetupColumn("##x", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight());
            ImGui.TableHeadersRow();

            for (int i = 0; i < _adds.Count; i++)
            {
                var add = _adds[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(ResourceStyle.Fit(Path.GetFileName(add.Source), Theme.S(196)));
                Lu.Tooltip(add.Source);

                if (!_samePath)
                {
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X));
                    ImGui.InputTextWithHint("##path", "chara/equipment/e0000/texture/name.tex", ref add.GamePath, 512);
                    ImGui.SameLine();
                    DrawPathSuggestions(meta, PatternGroup(meta, add), ref add.GamePath, add);
                }
                if (_addMode == AddMode.OwnOptions)
                {
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1);
                    ImGui.InputTextWithHint("##optname", "Option name", ref add.OptionName, 128);
                }
                else if (_addMode == AddMode.PerFile)
                {
                    ImGui.TableNextColumn();
                    DrawOptionCombo("##into", meta, ref add.Option, -1);
                }

                ImGui.TableSetColumnIndex(columns - 1);
                if (Lu.IconButton("drop", FontAwesomeIcon.Times, "Remove from list"))
                    remove = i;

                // What is wrong (or worth knowing) about the row, on a line of its own under it.
                if (problems.TryGetValue(i, out var message) || notes.TryGetValue(i, out message))
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(Math.Min(1, columns - 2));
                    ImGui.TextColored(problems.ContainsKey(i) ? Theme.Warn : Theme.Muted, message);
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        if (remove >= 0)
            _adds.RemoveAt(remove);

        if (general != null)
            ImGui.TextColored(Theme.Warn, general);
        DrawWriteFailure();

        ImGui.Spacing();
        bool allGood = problems.Count == 0 && general == null && _adds.Count > 0;
        using (Lu.Disabled(!allGood))
        {
            var label = _addMode == AddMode.OwnOptions ? $"Add {_adds.Count} option(s)" : $"Add {_adds.Count} file(s)";
            if ((Lu.PrimaryButton(label, FontAwesomeIcon.Plus, width: Theme.S(170)) || pressed == DialogKey.Confirm) && allGood)
            {
                bool done = false;
                if (Wrote(() => done = Commit(meta, group)) && done)
                {
                    _adds.Clear();
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || pressed == DialogKey.Cancel)
        {
            _adds.Clear();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    /// <summary>The group new options go into: one of the mod's that can take them, or a new one (named and typed here).</summary>
    private ModGroupView? DrawGroupPicker(PenumbraModMeta meta)
    {
        var group = _addGroup != null ? meta.FindGroupView(_addGroup) : null;
        if (group == null)
            _addGroup = null;

        Lu.Label("Group", "The group for the new options.");
        ImGui.SetNextItemWidth(Theme.S(320));
        if (ImGui.BeginCombo("##addgroup", group != null ? $"{group.Name}  ({group.Options.Count} options)" : "New group"))
        {
            if (ImGui.Selectable("New group", group == null))
                _addGroup = null;
            foreach (var g in meta.Groups)
            {
                var why = PenumbraModMeta.WhyNoNewOption(g);
                using (Lu.Disabled(why != null))
                {
                    if (ImGui.Selectable($"{g.Name}  ({g.Options.Count} options, {ResourceStyle.GroupTypeLabel(g.Type)})##{g.Id}", g == group) && why == null)
                    {
                        _addGroup = g.Id;
                        SuggestSharedPath(meta, g);
                    }
                }
                if (why != null)
                    Lu.Tooltip(why);
            }
            ImGui.EndCombo();
        }
        else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
        {
            // "A new group" (null), then the groups that can take new options.
            ModGroupView?[] choices = [null, .. meta.Groups.Where(g => PenumbraModMeta.WhyNoNewOption(g) == null)];
            if (LinkUi.ComboWheel.Pick(choices, g => g?.Id == group?.Id, steps) is var picked && picked?.Id != group?.Id)
            {
                _addGroup = picked?.Id;
                if (picked != null)
                    SuggestSharedPath(meta, picked);
            }
        }

        if (group == null)
        {
            Lu.Label("Group name");
            ImGui.SetNextItemWidth(Theme.S(320));
            ImGui.InputTextWithHint("##addgroupname", "Colour, Style, Texture Slot A", ref _newGroupName, 128);
            DrawGroupTypeChoice(ref _newGroupMulti);
        }
        else
        {
            Lu.Label(string.Empty);
            ImGui.TextColored(Theme.Faint, $"{ResourceStyle.GroupTypeHelp(group.Type)} Each file becomes a new option in this group.");
        }
        return group;
    }

    /// <summary>
    /// A small menu beside a path field of the game paths that fit <paramref name="only"/> (every file, without
    /// one); Ctrl and the wheel over its button step through them.
    /// </summary>
    private void DrawPathSuggestions(PenumbraModMeta meta, ModGroupView? group, ref string path, PendingAdd? only)
    {
        bool open = Lu.IconButton("pathsuggest", FontAwesomeIcon.CaretDown, "Game paths already used here");
        int steps = LinkUi.ComboWheel.Steps();
        if (open)
            ImGui.OpenPopup("##pathsuggestions");
        bool shown = ImGui.BeginPopup("##pathsuggestions");
        if (!shown && steps == 0)
            return;

        var current = PathNormalizer.GamePath(path);
        var paths = PathSuggestions(meta, group, only);
        if (steps != 0 && paths.Count > 0)
            path = LinkUi.ComboWheel.Pick(paths, p => p.Path == current, steps).Path;
        if (!shown)
            return;

        if (paths.Count == 0)
            ImGui.TextColored(Theme.Muted, "No matching game paths found.");
        foreach (var (suggested, options) in paths)
        {
            if (ImGui.Selectable(suggested, suggested == current))
                path = suggested;
            if (options > 1)
            {
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, $"{options} options");
            }
        }
        ImGui.EndPopup();
    }

    /// <summary>
    /// The game paths a file could go to: those the group's options use (the most used first), else those of the entry the
    /// files were dropped on; then the rest of the mod's paths and those its files use (see <see cref="AddPathPattern.MenuPaths"/>).
    /// </summary>
    private List<(string Path, int Options)> PathSuggestions(PenumbraModMeta meta, ModGroupView? group, PendingAdd? only)
    {
        var first = group != null
            ? AddPathPattern.Of(meta, group).Select(p => (Path: p.GamePath, p.Options))
            : (_addContext != null ? ContextPaths(_addContext) : Enumerable.Empty<string>())
                .GroupBy(p => p)
                .Select(g => (Path: g.Key, Options: g.Count()))
                .OrderByDescending(p => p.Options)
                .ThenBy(p => p.Path, StringComparer.Ordinal);
        var own = meta.FileCarriers().SelectMany(o => meta.FilesOf(o)).Select(f => f.GamePath);
        var used = _session.Graph.Nodes.Values.Select(n => n.GamePath);
        return AddPathPattern.MenuPaths(first, own, used,
            p => only != null ? ResourceKinds.Accepts(p, only.Source) : _adds.All(a => ResourceKinds.Accepts(p, a.Source)), 40);
    }

    /// <summary>The game paths of the mod's own files listed under an entry.</summary>
    private static IEnumerable<string> ContextPaths(ResourceRoot root)
    {
        var seen = new HashSet<ResourceNode>();
        var stack = new Stack<ResourceNode>(root.Nodes);
        while (stack.Count > 0 && seen.Count < 2000)
        {
            var node = stack.Pop();
            if (!seen.Add(node))
                continue;
            if (node.IsModContent)
                yield return node.GamePath;
            foreach (var child in node.Children)
                stack.Push(child.Node);
        }
    }

    /// <summary>What is wrong with each row (it cannot be added like that), and what is worth saying about it.</summary>
    private void Check(PenumbraModMeta meta, ModGroupView? group, Dictionary<int, string> problems, Dictionary<int, string> notes)
    {
        var places = new Dictionary<(OptionRef, string), int>();
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _adds.Count; i++)
        {
            var add = _adds[i];
            var path = PathOf(add);
            if (PathProblem(path, add.Source) is { } problem)
            {
                problems[i] = problem;
                continue;
            }
            // The shared path has the note under its own field.
            if (!_samePath && GamePathNote(path) is { } unknown)
                notes[i] = unknown;

            if (_addMode == AddMode.OwnOptions)
            {
                var name = add.OptionName.Trim();
                if (name.Length == 0)
                    problems[i] = "Enter an option name.";
                else if (group != null && group.Options.Any(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
                    problems[i] = $"{group.Name} already has an option called {name}.";
                else if (names.TryGetValue(name, out var other))
                    problems[i] = $"{Path.GetFileName(_adds[other].Source)} already uses that option name.";
                else
                    names[name] = i;
                continue;
            }

            var option = _addMode == AddMode.Together ? _addOption : add.Option;
            if (places.TryGetValue((option, path), out var first))
                problems[i] = $"{Path.GetFileName(_adds[first].Source)} uses the same game path. An option can only hold one file per game path.";
            else
            {
                places[(option, path)] = i;
                if (meta.TryGetFile(option, path, out _))
                    notes[i] = $"{meta.OptionLabel(option)} already has this file; it will be replaced.";
            }
        }
    }

    /// <summary>What stops the whole set from being added, if anything.</summary>
    private string? GeneralProblem(PenumbraModMeta meta, ModGroupView? group)
    {
        if (_addMode == AddMode.Together && !meta.OptionExists(_addOption))
            return "The selected option is no longer in the mod.";
        if (_addMode == AddMode.PerFile && _adds.FirstOrDefault(a => !meta.OptionExists(a.Option)) is { } gone)
            return $"The selected option for {Path.GetFileName(gone.Source)} is no longer in the mod.";
        if (_addMode != AddMode.OwnOptions)
            return null;

        if (group == null)
        {
            var name = _newGroupName.Trim();
            if (name.Length == 0)
                return "Enter a name for the new group.";
            if (meta.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                return "The mod already has a group with that name. Select it above.";
            if (_newGroupMulti && _adds.Count > PenumbraModMeta.MaxOptions(ModGroupType.Multi))
                return $"A multi-select group can have at most {PenumbraModMeta.MaxOptions(ModGroupType.Multi)} options.";
            return null;
        }
        if (group.Options.Count + _adds.Count > PenumbraModMeta.MaxOptions(group.Type))
            return $"{group.Name} can have at most {PenumbraModMeta.MaxOptions(group.Type)} options; it has {group.Options.Count}.";
        return null;
    }

    /// <summary>Makes what the dialog says: new options first when it asks for them, then a replacement for each file. False when nothing was done.</summary>
    private bool Commit(PenumbraModMeta meta, ModGroupView? group)
    {
        if (_addMode == AddMode.OwnOptions)
        {
            var names = _adds.Select(a => a.OptionName.Trim()).ToList();
            var made = _session.MakeOptions(group?.Id,
                group == null ? (_newGroupName.Trim(), _newGroupMulti ? ModGroupType.Multi : ModGroupType.Single) : null, names);
            if (made == null || made.Count != _adds.Count)
                return false;
            for (int i = 0; i < _adds.Count; i++)
                _session.SetReplacement(PathOf(_adds[i]), made[i], _adds[i].Source, isNew: true);
            var groupName = group?.Name ?? _newGroupName.Trim();
            _session.Notify($"Added {made.Count} option(s) to {groupName}, one per file.", Severity.Info);
            if (group == null)
                ListByOption();
            _session.FocusGroup(made[0].Group);
            return true;
        }

        foreach (var add in _adds)
        {
            var option = _addMode == AddMode.Together ? _addOption : add.Option;
            var path = PathOf(add);
            _session.SetReplacement(path, option, add.Source, isNew: !meta.TryGetFile(option, path, out _));
        }
        _session.Notify(_addMode == AddMode.Together
            ? $"Adding {_adds.Count} file(s) to {meta.OptionLabel(_addOption)}."
            : $"Adding {_adds.Count} file(s) to the mod.", Severity.Info);
        if (_adds.Count == 1)
            _session.Focus(Target.ForResource(string.Empty, PathOf(_adds[0]), (_addMode == AddMode.Together ? _addOption : _adds[0].Option).Serialize()));
        else if (_addMode == AddMode.Together && _session.ByOption)
            _session.FocusOption(_addOption);
        return true;
    }

    /// <summary>A combo of every place a file can go: the default files, then each group's options.</summary>
    public static bool DrawOptionCombo(string id, PenumbraModMeta meta, ref OptionRef option, float width = 0)
    {
        bool changed = false;
        ImGui.SetNextItemWidth(width != 0 ? width : Theme.S(320));
        if (ImGui.BeginCombo(id, meta.OptionLabel(option), ImGuiComboFlags.HeightLarge))
        {
            foreach (var carrier in meta.FileCarriers())
            {
                if (ImGui.Selectable(meta.OptionLabel(carrier), carrier == option))
                {
                    option = carrier;
                    changed = true;
                }
            }
            ImGui.EndCombo();
        }
        else if (LinkUi.ComboWheel.Steps() is var steps and not 0 && meta.FileCarriers().ToList() is { Count: > 0 } carriers)
        {
            var current = option;
            var picked = LinkUi.ComboWheel.Pick(carriers, carrier => carrier == current, steps);
            changed = picked != current;
            option = picked;
        }
        return changed;
    }

    private void DrawRemovePopup()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(RemovePopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();

        var project = _session.Project;
        var options = _remove is { } asked && project != null
            ? asked.Options.Where(option => project.Meta.TryGetFile(option, asked.GamePath, out _)).ToList()
            : [];
        if (project == null || _remove is not { } remove || options.Count == 0)
        {
            _remove = null;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var where = string.Join(", ", options.Select(project.Meta.OptionLabel));
        ImGui.TextUnformatted($"Remove {Path.GetFileName(remove.GamePath)} from {where}?");
        ImGui.TextColored(Theme.Muted, remove.GamePath);
        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, "You can undo this in Save history.");
        // Another entry may use the same file (the ones removed here aside), or an entry repointed here goes back to it later.
        bool shared = NodeActions.StillUsedAfterRemoving(project, options, remove.GamePath, remove.RelPath);
        using (Lu.Disabled(shared))
            Lu.Checkbox("Also delete the file from the mod folder", ref _removeDeletes);
        if (shared)
            Lu.Tooltip("Another entry still uses this file, so it won't be deleted.");
        DrawWriteFailure();

        ImGui.Spacing();
        var busy = _session.EntriesBlock;
        bool confirmed;
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        using (Lu.Disabled(busy != null))
            confirmed = ImGui.Button("Remove", new Vector2(Theme.S(110), 0)) && busy == null;
        ImGui.PopStyleColor();
        if (busy != null)
            Lu.Tooltip(busy);
        // One write for every option, so it goes from all of them or none.
        if (confirmed && Wrote(() => _session.RemoveModFile(remove.GamePath, options, _removeDeletes && !shared, remove.RelPath)))
        {
            _remove = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || key == DialogKey.Cancel)
        {
            _remove = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
}
