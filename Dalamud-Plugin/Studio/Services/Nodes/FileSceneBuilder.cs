using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>What a mod window's node scenes are built from: its resource graph, its meta.json and the collection's picks.</summary>
internal sealed record FileSceneSource(ResourceGraph Graph, PenumbraModMeta Meta, OptionPrecedence Precedence)
{
    /// <summary>
    /// The IMC file a gear item's rows are read from in a place: the mod's own when it has one, else the
    /// game's. Without it no model gets an Effect row.
    /// </summary>
    public Func<OptionRef, ItemEffectTarget, byte[]?>? Imc { get; init; }
}

/// <summary>
/// Which node of a scene shows a file of a place, looked up as a selection names it: by game path and
/// option. A node standing for one file in several places (a group's view) is found by each of them.
/// </summary>
internal sealed class FileSceneIndex
{
    private readonly Dictionary<(string Path, OptionRef Option), string> _cards = new();

    public FileSceneIndex(NodeScene scene)
    {
        foreach (var card in scene.Cards)
        {
            if (card.Tag is not ResourceNode node)
                continue;
            _cards.TryAdd(Key(node.GamePath, node.Option), card.Id);
            foreach (var place in card.Places)
                if (ResourceGraph.OptionOf(place.Key) is { } option)
                    _cards.TryAdd(Key(node.GamePath, option), card.Id);
        }
    }

    /// <summary>The node's id, or null when the scene has no node for that file there.</summary>
    public string? Find(string? gamePath, OptionRef option)
        => !string.IsNullOrEmpty(gamePath) && _cards.TryGetValue(Key(gamePath, option), out var id) ? id : null;

    private static (string Path, OptionRef Option) Key(string gamePath, OptionRef option) => (gamePath.ToLowerInvariant(), option);

    /// <summary>What "Go to" an option from an item's set-up picks: the file where the option carries it, else the option alone.</summary>
    public static Target TargetFor(PenumbraModMeta meta, OptionRef option, string? gamePath)
        => !string.IsNullOrEmpty(gamePath) && meta.TryGetFile(option, gamePath, out _)
            ? Target.ForResource(ResourceGraph.OptionRootId(option), PathNormalizer.GamePath(gamePath), option.Serialize())
            : Target.ForRoot(ResourceGraph.OptionRootId(option));
}

/// <summary>
/// What is picked on the left of a mod window, as the files it marks in the whole mod's scene: an
/// option's or a group's own files, the files under an entry by kind, or an item's files. Dalamud-free.
/// </summary>
internal sealed class FilePick
{
    /// <summary>Nothing picked: no file is marked.</summary>
    public static readonly FilePick None = new(string.Empty, false, [], []);

    private readonly HashSet<(OptionRef Option, string Path)> _files;

    private FilePick(string key, bool leads, IEnumerable<(OptionRef Option, string GamePath)> files, IEnumerable<string> places)
    {
        Key    = key;
        Leads  = leads;
        _files = files.Select(file => (file.Option, PathNormalizer.GamePath(file.GamePath))).ToHashSet();
        Places = places.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Tells one pick from another: the scene is built again when it changes.</summary>
    public string Key { get; }

    /// <summary>
    /// Whether the marked files come first and unfold their chains. The default files hold most of a
    /// mod, so they only highlight theirs.
    /// </summary>
    public bool Leads { get; }

    /// <summary>The entries of the options picked: their rows are lit on every node that names them.</summary>
    public IReadOnlySet<string> Places { get; }

    public bool IsEmpty => _files.Count == 0;

    /// <summary>Whether the pick has the file <paramref name="option"/> carries at <paramref name="gamePath"/>.</summary>
    public bool Has(OptionRef option, string gamePath) => _files.Count > 0 && _files.Contains((option, PathNormalizer.GamePath(gamePath)));

    /// <summary>
    /// The pick of what the Set-up tree shows for <paramref name="scopeId"/> (the selection's
    /// <c>Target.Root</c>): an option's own files, those of all options of a group, or every file under
    /// an entry by kind. Nothing is marked for a scope that is gone.
    /// </summary>
    public static FilePick ForScope(string? scopeId, FileSceneSource source)
    {
        if (string.IsNullOrEmpty(scopeId))
            return None;
        var key = "scope:" + scopeId;
        if (ResourceGraph.GroupOf(scopeId) is { } groupId)
        {
            if (source.Meta.FindGroupView(groupId) is not { } group)
                return new FilePick(key, true, [], []);
            var options = group.FileSets.Select(set => set.Ref).ToHashSet();
            return new FilePick(key, true, Carried(source.Graph, options.Contains), options.Select(ResourceGraph.OptionRootId));
        }
        if (ResourceGraph.OptionOf(scopeId) is { } option)
        {
            return source.Meta.OptionExists(option)
                ? new FilePick(key, !option.IsDefault, Carried(source.Graph, carrier => carrier == option), [ResourceGraph.OptionRootId(option)])
                : new FilePick(key, true, [], []);
        }
        return ForRoots(key, [scopeId], source.Graph);
    }

    /// <summary>An item's files, by the option carrying each and its game path.</summary>
    public static FilePick ForFiles(string key, IEnumerable<(OptionRef Option, string GamePath)> files) => new(key, true, files, []);

    /// <summary>The files a build writes for an item of the pack.</summary>
    public static FilePick ForBuildItem(uint item, IEnumerable<PlannedFile> plan)
        => ForFiles("item:" + item, plan.Where(file => file.Item == item).Select(Of));

    /// <summary>
    /// The files a build writes into a place of the pack (<see cref="PackPlace"/>), its row lit on them. The
    /// default files hold most of a pack, so they only highlight theirs.
    /// </summary>
    public static FilePick ForBuildPlace(string place, IEnumerable<PlannedFile> plan, Func<string, NodePlace> placeOf)
        => new("opt:" + place, place.Length > 0, plan.Where(file => file.Place == place).Select(Of), [placeOf(place).Key]);

    /// <summary>The files a build writes into the options of a group of the pack, their rows lit.</summary>
    public static FilePick ForBuildGroup(Guid group, IEnumerable<PlannedFile> plan, Func<string, NodePlace> placeOf)
    {
        var files = plan.Where(file => PackPlace.TryParse(file.Place, out var of, out _) && of == group).ToList();
        return new("grp:" + group, true, files.Select(Of), files.Select(file => placeOf(file.Place).Key).Distinct(StringComparer.Ordinal));
    }

    private static (OptionRef Option, string GamePath) Of(PlannedFile file) => (OptionRef.Parse(file.Place), file.GamePath);

    /// <summary>Every file of the mod listed under the entries by kind <paramref name="rootIds"/>; an entry that is gone lists none.</summary>
    public static FilePick ForRoots(string key, IEnumerable<string> rootIds, ResourceGraph graph)
    {
        var files = new List<(OptionRef Option, string GamePath)>();
        var seen = new HashSet<ResourceNode>();
        foreach (var id in rootIds)
        {
            if (graph.FindRoot(id) is not { } root)
                continue;
            var stack = new Stack<ResourceNode>(root.Nodes);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!seen.Add(node))
                    continue;
                if (node.Origin == OriginKind.ModFile)
                    files.Add((node.Option, node.GamePath));
                foreach (var link in node.Children)
                    stack.Push(link.Node);
            }
        }
        return new FilePick(key, true, files, []);
    }

    private static IEnumerable<(OptionRef Option, string GamePath)> Carried(ResourceGraph graph, Func<OptionRef, bool> carrier)
        => graph.Nodes.Values.Where(node => node.Origin == OriginKind.ModFile && carrier(node.Option)).Select(node => (node.Option, node.GamePath));
}

/// <summary>The whole mod as nodes (see <see cref="FileSceneBuilder.ForMod"/>), with what a page looks up in it.</summary>
internal sealed class FilesScene
{
    private readonly Dictionary<string, List<ResourceNode>> _entries;
    private readonly Dictionary<(string Path, OptionRef Option), string> _cards = new();

    public FilesScene(NodeScene scene, Dictionary<string, List<ResourceNode>> entries, int unusedCount)
    {
        Scene       = scene;
        UnusedCount = unusedCount;
        _entries    = entries;
        foreach (var (id, named) in entries)
            foreach (var entry in named)
                _cards.TryAdd((PathNormalizer.GamePath(entry.GamePath), entry.Option), id);
    }

    public NodeScene Scene { get; }

    /// <summary>How many of its nodes are files no option uses.</summary>
    public int UnusedCount { get; }

    /// <summary>Every entry of meta.json naming a node's file, in the mod's order; none for a file no option uses.</summary>
    public IReadOnlyList<ResourceNode> EntriesOf(string? card)
        => card != null && _entries.TryGetValue(card, out var named) ? named : Array.Empty<ResourceNode>();

    /// <summary>
    /// The node of the file <paramref name="option"/> carries at <paramref name="gamePath"/>; null when it
    /// carries none there (it uses another place's or the game's, or a file swap serves the path).
    /// </summary>
    public string? Find(string? gamePath, OptionRef option)
        => !string.IsNullOrEmpty(gamePath) && _cards.TryGetValue((PathNormalizer.GamePath(gamePath), option), out var id) ? id : null;
}

/// <summary>
/// An open mod's files as node scenes, one per view the Set-up tree shows: an option (or the default
/// files, or a combination), a group, an entry by kind, and the whole mod.
///
/// A place's scene holds its whole chain: the files it carries, what those use from elsewhere, and
/// what leads to them from elsewhere (an option holding only a texture shows the model and material
/// that load it). Links are followed by game path, not by the graph's own picks: where the place has
/// a file at a path it is the place's own node; else each other place's copy is a node, one key for
/// all of them, and <see cref="OptionPrecedence"/> says which one is in use. Only the chain of the
/// copy in use is followed. Dalamud-free.
/// </summary>
internal static class FileSceneBuilder
{
    /// <summary>A scene with more nodes than this starts with every chain after the first folded.</summary>
    public const int FoldAbove = 40;

    /// <summary>The key of the whole mod's scene.</summary>
    public const string FilesKey = "files";

    /// <summary>
    /// The scene of what the Set-up tree shows for <paramref name="scopeId"/> (the selection's
    /// <c>Target.Root</c>): an option's entry ("opt:" ids), a group ("grp:" ids) or an entry by kind; null
    /// when the scope is gone.
    /// </summary>
    public static NodeScene? ForScope(string scopeId, FileSceneSource source)
    {
        if (ResourceGraph.GroupOf(scopeId) is { } groupId)
            return source.Meta.FindGroupView(groupId) is { } group ? ForGroup(group, source) : null;
        if (ResourceGraph.OptionOf(scopeId) is { } option)
            return source.Meta.OptionExists(option) ? ForOption(option, source) : null;
        return source.Graph.FindRoot(scopeId) is { } root ? ForEntry(root, source) : null;
    }

    /// <summary>What one place (the default files, an option, a combination) carries, with its whole chain.</summary>
    public static NodeScene ForOption(OptionRef option, FileSceneSource source)
    {
        var builder = new Builder(source, NodeSceneKind.Option, ResourceGraph.OptionRootId(option), [option], option, followGraph: false);
        var root = source.Graph.OptionRoot(option);
        if (root != null)
            builder.AddTops(root.Nodes, option);
        builder.AddMeta(option);
        return builder.Finish(root is { ManipulationCount: > 0 } ? $"{root.ManipulationCount} manipulation(s), no files" : "No files yet");
    }

    /// <summary>
    /// Every option of a group (a combining group's combinations), each file once with the options
    /// that carry it. An IMC group carries no files: its scene is a note.
    /// </summary>
    public static NodeScene ForGroup(ModGroupView group, FileSceneSource source)
    {
        var key = ResourceGraph.GroupRootId(group.Id);
        if (group.Type == ModGroupType.Imc)
            return new NodeScene { Kind = NodeSceneKind.Group, Key = key, Note = $"{group.Options.Count} attribute option(s), no files" };

        var places = group.FileSets.Select(set => set.Ref).ToList();
        var builder = new Builder(source, NodeSceneKind.Group, key, places, null, followGraph: false);
        foreach (var place in places)
        {
            if (source.Graph.OptionRoot(place) is { } root)
                builder.AddTops(root.Nodes, place);
            builder.AddMeta(place);
        }
        return builder.Finish(places.Count == 0 ? "No options yet" : "No files yet");
    }

    /// <summary>An entry by kind (a model set, a file, a folder, the metadata): its files as the tree lists them, each naming its option.</summary>
    public static NodeScene ForEntry(ResourceRoot root, FileSceneSource source)
    {
        var builder = new Builder(source, NodeSceneKind.Option, root.Id, null, null, followGraph: true);
        builder.AddTops(root.Nodes, null);
        if (root.Section == ResourceSection.Metadata)
            builder.AddEveryMeta();
        return builder.Finish(root.Subtitle.Length > 0 ? root.Subtitle : "No files yet");
    }

    /// <summary>
    /// Every file in the mod's folder, once each: the files no option uses first, then the ones meta.json
    /// names, each with the places using it. <paramref name="pick"/> marks the files of what is picked on the left.
    /// </summary>
    public static FilesScene ForMod(FileSceneSource source, FilePick? pick = null) => new FilesBuilder(source).Build(pick ?? FilePick.None);

    /// <summary>The key of the build window's Files scene.</summary>
    public const string BuildFilesKey = "build-files";

    /// <summary>
    /// Every file a build of the pack will write (<see cref="BuildFilePlan"/>), one node per place and game path,
    /// with the place it goes into, wired as the items' set-ups link them: a model to the materials it loads and
    /// to its item's effect, a material to its textures, an effect to the files it needs. Nothing here takes a
    /// wire. A file the build skips is a missing node. <paramref name="pick"/> marks the files of what is picked on the left.
    /// </summary>
    public static NodeScene ForDraft(IReadOnlyList<PlannedFile> plan, Func<string, NodePlace> placeOf, FilePick? pick = null)
    {
        pick ??= FilePick.None;
        var ids = plan.ToDictionary(file => file, IdOf, (IEqualityComparer<PlannedFile>)ReferenceEqualityComparer.Instance);
        var atPath = plan.GroupBy(file => PathNormalizer.GamePath(file.GamePath), StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => same.ToList(), StringComparer.Ordinal);
        var byName = plan.Where(file => file.Part.Kind == TargetKind.Material)
            .GroupBy(file => Path.GetFileName(file.GamePath).ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => same.ToList(), StringComparer.Ordinal);

        // A link goes to the file in the linking file's place, else to the default files' (every option loads them), else to every option's.
        List<string> Nearest(List<PlannedFile>? found, string place)
        {
            if (found == null || found.Count == 0)
                return new List<string>();
            var near = found.Where(f => f.Place == place).ToList();
            if (near.Count == 0)
                near = found.Where(f => f.Place.Length == 0).ToList();
            return (near.Count > 0 ? near : found).Select(f => ids[f]).Distinct(StringComparer.Ordinal).ToList();
        }

        List<NodeSocket> SocketsOf(PlannedFile file)
        {
            var sockets = new List<NodeSocket>();
            var recipe = file.Recipe;
            switch (file.Part.Kind)
            {
                case TargetKind.Model:
                    var names = recipe.Generated?.WrittenNames ?? new List<string>();
                    for (int i = 0; i < names.Count; i++)
                    {
                        var name = Path.GetFileName(names[i].Replace('\\', '/')).ToLowerInvariant();
                        sockets.Add(new NodeSocket { Label = $"{i + 1} {ShortMaterialName(name)}", To = Nearest(byName.GetValueOrDefault(name), file.Place) });
                    }
                    var effects = plan.Where(f => f.Item == file.Item && f.Part.Kind == TargetKind.Effect && f.GamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (effects.Count > 0)
                        sockets.Add(new NodeSocket { Label = "Effect", To = Nearest(effects, file.Place) });
                    break;
                case TargetKind.Material when recipe.Authored is { } material:
                    foreach (var slot in material.Textures.Where(slot => slot.IsShared))
                        sockets.Add(new NodeSocket { Label = slot.Type.ToString(), To = Nearest(atPath.GetValueOrDefault(PathNormalizer.GamePath(slot.SharedGamePath)), file.Place) });
                    break;
                case TargetKind.Effect when file.GamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase):
                    foreach (var needed in plan.Where(f => f.Item == file.Item && f.Part.Kind == TargetKind.Effect && !ReferenceEquals(f, file)))
                        sockets.Add(new NodeSocket { Label = Path.GetFileName(needed.GamePath), To = [ids[needed]] });
                    break;
            }
            return sockets;
        }

        var sockets = plan.ToDictionary(file => file, SocketsOf, (IEqualityComparer<PlannedFile>)ReferenceEqualityComparer.Instance);
        var pointed = sockets.Values.SelectMany(list => list).SelectMany(socket => socket.To).ToHashSet(StringComparer.Ordinal);
        bool IsChain(PlannedFile file) => !pointed.Contains(ids[file]) && sockets[file].Any(socket => socket.To.Count > 0);
        var firstChain = plan.FirstOrDefault(IsChain);
        bool large = plan.Count > FoldAbove;

        var places = new Dictionary<string, NodePlace>(StringComparer.Ordinal);
        NodePlace Place(string place)
        {
            if (!places.TryGetValue(place, out var found))
                places[place] = found = placeOf(place);
            return found;
        }

        var scene = new NodeScene
        {
            Kind = NodeSceneKind.Files, Draft = true, Key = BuildFilesKey, Note = plan.Count == 0 ? "Nothing to build yet" : null,
            MarksLead = pick.Leads, MarkedPlaces = pick.Places,
        };
        foreach (var file in plan)
        {
            var kind = KindOf(ResourceKinds.FromGamePath(file.GamePath), file.GamePath);
            scene.Add(new NodeCard
            {
                Id = ids[file], Kind = kind, Column = ColumnOf(kind), Title = Path.GetFileName(file.GamePath), Sub = file.Sub,
                Origin = file.Skip != null ? NodeOrigin.Missing : NodeOrigin.Here,
                UsedBy = [Place(file.Place)], Marked = !pick.IsEmpty && pick.Has(OptionRef.Parse(file.Place), file.GamePath),
                RefusesWire = true, Sockets = sockets[file], Tag = file,
                FoldedByDefault = large && file != firstChain && IsChain(file),
            }, top: !pointed.Contains(ids[file]));
        }
        return scene;
    }

    /// <summary>The id of a planned file's node: one per place and game path.</summary>
    public static string IdOf(PlannedFile file) => $"build|{file.Place}|{PathNormalizer.GamePath(file.GamePath)}";

    /// <summary>A size in bytes as the views say it: "812 B", "1.5 KiB".</summary>
    public static string SizeText(long bytes) => bytes switch
    {
        < 1024                => $"{bytes} B",
        < 1024 * 1024         => $"{bytes / 1024.0:0.#} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MiB",
        _                     => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GiB",
    };

    /// <summary>A place as nodes name it: "Go to" goes to its entry, and it says whether the collection has it on.</summary>
    public static NodePlace Place(OptionRef option, FileSceneSource source)
        => new(ResourceGraph.OptionRootId(option), source.Meta.OptionLabel(option),
            option.IsDefault ? source.Meta.OptionLabel(option) : source.Meta.OptionName(option), source.Precedence.IsOn(option));

    public static NodeKind KindOf(ResourceKind kind, string gamePath) => kind switch
    {
        ResourceKind.Model                               => NodeKind.Model,
        ResourceKind.Material                            => NodeKind.Material,
        ResourceKind.Texture or ResourceKind.VfxTexture  => NodeKind.Texture,
        ResourceKind.Interface when gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) => NodeKind.Texture,
        ResourceKind.Vfx                                 => NodeKind.Effect,
        ResourceKind.Animation                           => NodeKind.Animation,
        ResourceKind.Timeline                            => NodeKind.Timeline,
        ResourceKind.Sound                               => NodeKind.Sound,
        _                                                => NodeKind.Other,
    };

    /// <summary>Models, animations, timelines and other files first; materials, effects, sounds and metadata next; textures last.</summary>
    public static int ColumnOf(NodeKind kind) => kind switch
    {
        NodeKind.Material or NodeKind.Effect or NodeKind.Sound or NodeKind.Metadata => 1,
        NodeKind.Texture => 2,
        _                => 0,
    };

    private static readonly Regex SetPrefix = new(@"^c\d{4}[a-z]\d{4}_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A material's name without its folder, "mt_", set and extension: "/mt_c0201e6000_top_a.mtrl" is "top_a".</summary>
    public static string ShortMaterialName(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name.Replace('\\', '/').TrimStart('/'));
        var trimmed = stem.StartsWith("mt_", StringComparison.OrdinalIgnoreCase) ? stem[3..] : stem;
        trimmed = SetPrefix.Replace(trimmed, string.Empty);
        return trimmed.Length > 0 ? trimmed : stem;
    }

    /// <summary>Why a model the item's set-up makes starts no wire.</summary>
    private const string MadeBySetup = "Set in the item's set-up";

    /// <summary>The materials a model loads, by slot: what is reassigned here, the names a model made here writes, else its file's.</summary>
    private static List<string> MaterialNames(ResourceNode model)
    {
        IEnumerable<string> names = model.Replacement switch
        {
            { Generated: { Kind: Models.Project.GeneratedKind.Model or Models.Project.GeneratedKind.DummyModel } generated } => generated.WrittenNames.Distinct(StringComparer.OrdinalIgnoreCase),
            { ReassignsMaterials: true } => Enumerable.Range(0, model.MeshSlots.Count).Select(model.EffectiveMaterial).Distinct(StringComparer.OrdinalIgnoreCase),
            _ => model.MaterialSlots,
        };
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
    }

    /// <summary>
    /// The sockets of a node: a model's material slots ("1 top_a"), a material's texture slots by role,
    /// and the files any other file names inside it. A wire sets the first two (<see cref="FileWires"/>),
    /// where there is a name to write: not a model the item's set-up makes (its links are set there), not
    /// a link no mesh names, not a texture without a role or a second one of its role. Those take the
    /// kind they link to with the reason in <see cref="NodeSocket.Blocked"/>, so their dot says why.
    /// </summary>
    private static List<NodeSocket> SocketsOf(ResourceNode node, Func<ResourceNode, List<string>> targets, Func<ResourceNode, string>? note, bool addRow)
    {
        var sockets = new List<NodeSocket>();
        var links = node.Children.ToList();
        if (node.Kind == ResourceKind.Model)
        {
            var names = MaterialNames(node);
            bool made = node.Replacement?.Generated is { Kind: Models.Project.GeneratedKind.Model or Models.Project.GeneratedKind.DummyModel };
            var used = new HashSet<ResourceLink>();
            for (int i = 0; i < names.Count; i++)
            {
                var file = Path.GetFileName(names[i].Replace('\\', '/').TrimStart('/'));
                var matched = links.Where(l => l.Node.Kind == ResourceKind.Material && string.Equals(l.Node.FileName, file, StringComparison.OrdinalIgnoreCase)).ToList();
                used.UnionWith(matched);
                sockets.Add(Socket($"{i + 1} {ShortMaterialName(names[i])}", matched, NodeKind.Material, made ? string.Empty : names[i], made ? MadeBySetup : null));
            }
            foreach (var link in links.Where(l => l.Node.Kind == ResourceKind.Material && !used.Contains(l)).ToList())
            {
                used.Add(link);
                sockets.Add(Socket($"{sockets.Count + 1} {ShortMaterialName(link.Node.FileName)}", [link], NodeKind.Material, string.Empty,
                    made ? MadeBySetup : "No mesh loads this material"));
            }
            links.RemoveAll(used.Contains);
        }
        var roles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            bool texture = node.Kind == ResourceKind.Material && KindOf(link.Node.Kind, link.Node.GamePath) == NodeKind.Texture;
            bool known = texture && FileWires.RoleOf(link.Role) != null;
            bool wired = known && roles.Add(link.Role!);
            // A texture link that starts no wire says why on its dot.
            var blocked = !texture || wired ? null : known ? "Another slot has this role" : "This slot's role is not known";
            sockets.Add(Socket(link.Role ?? ResourceKinds.Label(link.Node.Kind), [link], texture ? NodeKind.Texture : null, wired ? link.Role! : string.Empty, blocked));
        }
        if (addRow)
            sockets.Add(new NodeSocket { Label = "+ New material", Placeholder = true, Takes = NodeKind.Material });
        return sockets;

        NodeSocket Socket(string label, List<ResourceLink> to, NodeKind? takes, string slot, string? blocked)
        {
            var ids = to.SelectMany(l => targets(l.Node)).Distinct(StringComparer.Ordinal).ToList();
            var text = ids.Count == 0 && note != null && to.Count > 0 ? note(to[0].Node) : string.Empty;
            return new NodeSocket { Label = label, To = ids, Takes = takes, Slot = slot, Note = text, NoteIsProblem = text == "missing", Blocked = blocked };
        }
    }

    /// <summary>
    /// The Effect row of a gear model: the effect files its item loads, else that it has none or that
    /// only the game has the one its IMC rows name (<paramref name="named"/>). No file names that link:
    /// it is read from the item's IMC rows, and a wire from the row saves an effect for the item.
    /// </summary>
    private static NodeSocket EffectSocket(List<string> to, bool named, string? blocked)
        => new() { Label = "Effect", Takes = NodeKind.Effect, To = to, Blocked = blocked, Note = to.Count > 0 ? string.Empty : named ? "game file" : "None" };

    private static bool Rewired(ResourceNode node) => node.Replacement is { ReassignsMaterials: true } || node.Replacement?.Authored != null;

    /// <summary>The words under a node's name: where a swap leads, a texture's format and size.</summary>
    private static string SubOf(ResourceNode node)
        => node.Origin == OriginKind.Swap ? "to " + Path.GetFileName(node.SwapTarget)
            : node.Texture is { } texture ? $"{texture.FormatName} {texture.Size}"
            : string.Empty;

    private static NodeOrigin OriginOf(ResourceNode node) => node.Origin switch
    {
        OriginKind.Swap    => NodeOrigin.Swap,
        OriginKind.Vanilla => NodeOrigin.Game,
        OriginKind.Shared  => NodeOrigin.BodyMod,
        OriginKind.Missing => NodeOrigin.Missing,
        _                  => NodeOrigin.Here,
    };

    // ── The views of places and entries ──────────────────────────────────────

    private sealed class Draft
    {
        public required string Id { get; init; }
        public required ResourceNode Node { get; init; }
        public required NodeOrigin Origin { get; init; }
        public NodePlace? From { get; init; }
        public string? CopiesKey { get; init; }
        public bool Wins { get; init; }

        /// <summary>A copy not in use: its sockets only point at nodes others brought in, so its own chain is not followed.</summary>
        public bool Loser { get; init; }

        public List<NodeSocket> Sockets { get; set; } = new();
    }

    private sealed class Builder
    {
        private readonly FileSceneSource _source;
        private readonly NodeSceneKind _kind;
        private readonly string _key;

        /// <summary>The places the view shows as its own; null for an entry, whose every file is its own.</summary>
        private readonly HashSet<OptionRef>? _viewed;

        /// <summary>The same places in the order given.</summary>
        private readonly List<OptionRef>? _shown;

        /// <summary>The one place an option's view looks at: it counts as on.</summary>
        private readonly OptionRef? _single;

        /// <summary>An entry follows the graph's links as the tree does, instead of by game path.</summary>
        private readonly bool _followGraph;

        private readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);
        private readonly List<Draft> _order = new();
        private readonly List<string> _tops = new();
        private readonly HashSet<string> _isTop = new(StringComparer.Ordinal);
        private readonly Queue<Draft> _pending = new();
        private readonly List<(ResourceNode Node, OptionRef? Place)> _climbed = new();
        private Dictionary<string, List<ResourceNode>>? _parents;
        private Dictionary<string, List<ResourceNode>>? _byRel;
        private readonly Dictionary<OptionRef, NodePlace> _places = new();

        // Effects and metadata: links no file names (FileExtras), and the Metadata nodes by id in the order they came up.
        private readonly FileExtras _extras;
        private readonly Dictionary<string, FileMeta> _metas = new(StringComparer.Ordinal);
        private readonly List<string> _metaOrder = new();
        private readonly List<OptionRef> _metaPlaces = new();
        private List<(string Path, ItemEffectTarget Item)>? _gear;
        private Dictionary<MetaItem, List<string>>? _modelsOf;

        public Builder(FileSceneSource source, NodeSceneKind kind, string key, IEnumerable<OptionRef>? viewed, OptionRef? single, bool followGraph)
        {
            _source = source;
            _kind = kind;
            _key = key;
            _shown = viewed?.ToList();
            _viewed = _shown?.ToHashSet();
            _single = single;
            _followGraph = followGraph;
            _extras = new FileExtras(source);
        }

        private ResourceGraph Graph => _source.Graph;
        private OptionPrecedence Precedence => _source.Precedence;

        private bool Viewed(OptionRef option) => _viewed == null || _viewed.Contains(option);

        private NodePlace Place(OptionRef option)
        {
            if (!_places.TryGetValue(option, out var place))
                _places[option] = place = FileSceneBuilder.Place(option, _source);
            return place;
        }

        /// <summary>The top files of a place, in the tree's order; a file something elsewhere loads starts its chain there.</summary>
        public void AddTops(IEnumerable<ResourceNode> nodes, OptionRef? place)
        {
            foreach (var node in nodes)
            {
                var climbed = _followGraph ? new List<string>() : Climb(node.GamePath, place);
                if (climbed.Count > 0)
                {
                    foreach (var path in climbed)
                        foreach (var id in ResolvePath(path, null, place, create: true))
                            AddTop(id);
                    _climbed.Add((node, place));
                }
                else if (Own(node, create: true) is { } id)
                {
                    AddTop(id);
                }
            }
            Expand();
        }

        private void AddTop(string id)
        {
            if (_isTop.Add(id))
                _tops.Add(id);
        }

        private void Expand()
        {
            while (_pending.Count > 0)
            {
                var draft = _pending.Dequeue();
                var node = draft.Node;
                OptionRef? near = node.IsModContent ? node.Option : null;
                bool addRow = draft.Origin == NodeOrigin.Here && node.Kind == ResourceKind.Model && node.MaterialSlots.Count > 0;
                draft.Sockets = SocketsOf(node, child => Resolve(child, near, create: !draft.Loser), null, addRow);
                AddExtras(draft, create: !draft.Loser);
            }
        }

        // ── Effects and metadata ───────────────────────────────────────────

        /// <summary>
        /// The Effect and Metadata rows of a model. The effect is the one its item loads in each place
        /// shown; the rows are those the places shown and the default files have for the item. A wire
        /// from the Effect row saves into the model's own place, which may not be able to take it.
        /// </summary>
        private void AddExtras(Draft draft, bool create)
        {
            var node = draft.Node;
            if (node.Kind != ResourceKind.Model)
                return;
            if (_extras.ReadsEffects && ItemEffectTarget.FromModel(node.GamePath) is { } gear)
            {
                var named = EffectPlaces().Select(place => (Place: place, Path: _extras.EffectPath(place, gear))).Where(effect => effect.Path != null).ToList();
                var to = named.SelectMany(effect => EffectNodes(effect.Path!, effect.Place, create)).Distinct(StringComparer.Ordinal).ToList();
                draft.Sockets.Add(EffectSocket(to, named.Count > 0, draft.Origin == NodeOrigin.Here ? _extras.Block(node.Option, gear) : null));
            }
            if (MetaItem.OfModel(node.GamePath) is { } item)
            {
                var to = MetaPlaces().Select(place => _extras.MetaOf(place, item)).OfType<FileMeta>().Select(meta => Meta(meta, create)).OfType<string>().ToList();
                if (to.Count > 0)
                    draft.Sockets.Add(new NodeSocket { Label = "Metadata", To = to });
            }
        }

        /// <summary>The places an item's effect is read for: the one looked at, a group's options, or (an entry) every place that can change it.</summary>
        private IEnumerable<OptionRef> EffectPlaces()
            => _single is { } single ? [single] : _shown ?? _extras.ImcPlaces;

        /// <summary>The places whose rows hang on a model: those shown, and the default files every option builds on.</summary>
        private IEnumerable<OptionRef> MetaPlaces()
            => _shown == null ? _extras.Carriers : _viewed!.Contains(OptionRef.Default) ? _shown : _shown.Prepend(OptionRef.Default);

        /// <summary>The nodes of the effect file a place loads at <paramref name="path"/>; none when only the game has it.</summary>
        private List<string> EffectNodes(string path, OptionRef place, bool create)
        {
            if (!_followGraph)
                return ResolvePath(path, null, place, create);
            var copies = Copies(path);
            var used = copies.FirstOrDefault(copy => copy.Option == place) ?? copies.FirstOrDefault(copy => copy.Option.IsDefault);
            return used != null && Own(used, create) is { } id ? [id] : [];
        }

        /// <summary>The Metadata node of one place's rows for one item.</summary>
        private string? Meta(FileMeta meta, bool create)
        {
            var id = FileExtras.CardId(meta);
            if (_metas.ContainsKey(id))
                return id;
            if (!create)
                return null;
            _metas[id] = meta;
            _metaOrder.Add(id);
            return id;
        }

        /// <summary>
        /// The rows of a place the view shows as its own. Each item's hang on the models of that item,
        /// which start a chain here when only the rows are the place's; rows no model leads to are
        /// chains of their own (see <see cref="Finish"/>).
        /// </summary>
        public void AddMeta(OptionRef place)
        {
            _metaPlaces.Add(place);
            foreach (var meta in _extras.MetaOf(place))
                if (meta.Item is { } item)
                    foreach (var path in ModelsOf(item))
                        foreach (var id in ResolvePath(path, null, place, create: true))
                            AddTop(id);
            Expand();
        }

        /// <summary>The metadata entry: every place's rows, item by item.</summary>
        public void AddEveryMeta() => _metaPlaces.AddRange(_extras.Carriers);

        /// <summary>The game paths of the mod's models of an item, every race's.</summary>
        private List<string> ModelsOf(MetaItem item)
        {
            if (_modelsOf == null)
            {
                _modelsOf = new Dictionary<MetaItem, List<string>>();
                foreach (var node in Graph.Nodes.Values)
                {
                    if (!node.IsModContent || node.Kind != ResourceKind.Model || MetaItem.OfModel(node.GamePath) is not { } of)
                        continue;
                    if (!_modelsOf.TryGetValue(of, out var paths))
                        _modelsOf[of] = paths = new List<string>();
                    if (!paths.Contains(node.GamePath))
                        paths.Add(node.GamePath);
                }
            }
            return _modelsOf.TryGetValue(item, out var found) ? found : new List<string>();
        }

        /// <summary>The gear models whose item loads the effect file at <paramref name="path"/>, as <paramref name="place"/> gives its IMC rows.</summary>
        private List<string> EffectModels(string path, OptionRef place)
        {
            if (!_extras.ReadsEffects || !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                return new List<string>();
            _gear ??= Graph.Nodes.Values.Where(node => node.IsModContent && node.Kind == ResourceKind.Model)
                .Select(node => (Path: node.GamePath, Item: ItemEffectTarget.FromModel(node.GamePath)))
                .Where(model => model.Item != null).DistinctBy(model => model.Path)
                .Select(model => (model.Path, model.Item!)).ToList();
            return _gear.Where(model => _extras.EffectPath(place, model.Item) is { } loaded && PathNormalizer.SameGamePath(loaded, path))
                .Select(model => model.Path).ToList();
        }

        // ── Resolving a link to the nodes it shows ─────────────────────────

        /// <summary>The node of a file of the view's own places (or, in an entry, any file).</summary>
        private string? Own(ResourceNode node, bool create)
            => node.IsModContent ? Here(node, create) : Other(node, create);

        private List<string> Resolve(ResourceNode child, OptionRef? near, bool create)
            => _followGraph ? (Own(child, create) is { } id ? [id] : []) : ResolvePath(child.GamePath, child, near, create);

        /// <summary>
        /// The nodes a link to <paramref name="path"/> shows: the view's own file there (the one in the
        /// referencing file's place first); else every other place's copy, one key for all; else the
        /// game's file, the body mod's or a missing one (<paramref name="fallback"/>).
        /// </summary>
        private List<string> ResolvePath(string path, ResourceNode? fallback, OptionRef? near, bool create)
        {
            var copies = Copies(path);
            if (copies.Count == 0)
            {
                fallback ??= Graph.FindAll(path).FirstOrDefault();
                return fallback != null && Other(fallback, create) is { } other ? [other] : [];
            }

            var own = copies.Where(c => Viewed(c.Option)).ToList();
            if (own.Count > 0)
            {
                var mine = near is { } n ? own.Where(c => c.Option == n).ToList() : new List<ResourceNode>();
                return (mine.Count > 0 ? mine : own).Select(c => Here(c, create)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            }

            if (copies.Count == 1)
                return Elsewhere(copies[0], null, true, create) is { } single ? [single] : [];
            var winner = Precedence.Winner(copies, _single, near);
            return copies.Select(c => Elsewhere(c, path, c == winner, create)).OfType<string>().ToList();
        }

        /// <summary>The mod's own files and file swaps at a game path, in every place.</summary>
        private List<ResourceNode> Copies(string path)
            => Graph.FindAll(path).Where(n => n.IsModContent).OrderBy(n => Precedence.Order(n.Option)).ToList();

        private string HereId(ResourceNode node)
            => _kind == NodeSceneKind.Group && node.Origin == OriginKind.ModFile ? $"file|{PathNormalizer.RelKey(node.RelPath)}|{node.GamePath}" : node.Id;

        private string? Here(ResourceNode node, bool create)
        {
            var id = HereId(node);
            if (_drafts.ContainsKey(id))
                return id;
            if (!create)
                return null;
            return Add(new Draft { Id = id, Node = node, Origin = node.Origin == OriginKind.Swap ? NodeOrigin.Swap : NodeOrigin.Here });
        }

        private string? Elsewhere(ResourceNode node, string? copiesKey, bool wins, bool create)
        {
            if (_drafts.ContainsKey(node.Id))
                return node.Id;
            if (!create)
                return null;
            return Add(new Draft
            {
                Id = node.Id, Node = node, Origin = NodeOrigin.Elsewhere, From = Place(node.Option),
                CopiesKey = copiesKey, Wins = wins, Loser = copiesKey != null && !wins,
            });
        }

        private string? Other(ResourceNode node, bool create)
        {
            if (_drafts.ContainsKey(node.Id))
                return node.Id;
            return create ? Add(new Draft { Id = node.Id, Node = node, Origin = OriginOf(node) }) : null;
        }

        private string Add(Draft draft)
        {
            _drafts[draft.Id] = draft;
            _order.Add(draft);
            _pending.Enqueue(draft);
            return draft.Id;
        }

        // ── What leads to a file from elsewhere ─────────────────────────────

        /// <summary>
        /// The game paths at the top of what loads <paramref name="path"/>, found by game path (any
        /// place's file at a path counts): empty when nothing does. An effect file is loaded by the gear
        /// models whose item names it in <paramref name="place"/>, the place that carries it.
        /// </summary>
        private List<string> Climb(string path, OptionRef? place)
        {
            var tops = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { path };
            var frontier = new List<string> { path };
            for (int depth = 0; depth < 8 && frontier.Count > 0; depth++)
            {
                var next = new List<string>();
                foreach (var at in frontier)
                {
                    var parents = ParentPaths(at);
                    if (depth == 0 && place is { } carrier)
                        parents.AddRange(EffectModels(at, carrier).Where(model => !parents.Contains(model)));
                    if (parents.Count == 0)
                    {
                        if (at != path && !tops.Contains(at))
                            tops.Add(at);
                        continue;
                    }
                    next.AddRange(parents.Where(seen.Add));
                }
                frontier = next;
            }
            return tops;
        }

        private List<string> ParentPaths(string path)
        {
            if (_parents == null)
            {
                _parents = new Dictionary<string, List<ResourceNode>>(StringComparer.Ordinal);
                foreach (var node in Graph.Nodes.Values)
                    foreach (var link in node.Children)
                    {
                        if (!_parents.TryGetValue(link.Node.GamePath, out var list))
                            _parents[link.Node.GamePath] = list = new List<ResourceNode>();
                        if (!list.Contains(node))
                            list.Add(node);
                    }
            }
            return _parents.TryGetValue(path, out var found)
                ? found.Select(n => n.GamePath).Where(p => p != path).Distinct(StringComparer.Ordinal).ToList()
                : new List<string>();
        }

        // ── Finishing ──────────────────────────────────────────────────────

        /// <summary>The places whose entries point at the same file on disk as <paramref name="node"/>, in the mod's order.</summary>
        private List<ResourceNode> SameFile(ResourceNode node)
        {
            if (node.Origin != OriginKind.ModFile || node.RelPath.Length == 0)
                return new List<ResourceNode> { node };
            _byRel ??= Graph.Nodes.Values.Where(n => n.Origin == OriginKind.ModFile && n.RelPath.Length > 0)
                .GroupBy(n => PathNormalizer.RelKey(n.RelPath), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderBy(n => Precedence.Order(n.Option)).ToList(), StringComparer.Ordinal);
            return _byRel.TryGetValue(PathNormalizer.RelKey(node.RelPath), out var list) ? list : new List<ResourceNode> { node };
        }

        public NodeScene Finish(string emptyNote)
        {
            // A file of the place that no chain reached (what loads it elsewhere leads to another copy) is a top of its own.
            foreach (var (node, place) in _climbed)
                if (!_drafts.ContainsKey(HereId(node)) && Own(node, create: true) is { } id)
                    AddTop(id);
            Expand();

            // The copies not in use point only at what the rest brought in.
            foreach (var draft in _order.Where(d => d.Loser))
            {
                var node = draft.Node;
                OptionRef? near = node.IsModContent ? node.Option : null;
                draft.Sockets = SocketsOf(node, child => Resolve(child, near, create: false), null, addRow: false);
                AddExtras(draft, create: false);
            }

            // An effect an entry lists beside the model whose item loads it hangs on that model.
            if (_followGraph)
            {
                var loaded = _order.SelectMany(d => d.Sockets).Where(socket => socket.Takes == NodeKind.Effect).SelectMany(socket => socket.To).ToHashSet(StringComparer.Ordinal);
                if (_tops.RemoveAll(loaded.Contains) > 0)
                    _isTop.ExceptWith(loaded);
            }

            // The rows of the view's own places that no model leads to are chains of their own.
            var pointed = _order.SelectMany(d => d.Sockets).SelectMany(socket => socket.To).ToHashSet(StringComparer.Ordinal);
            foreach (var place in _metaPlaces)
                foreach (var meta in _extras.MetaOf(place))
                    if (Meta(meta, create: true) is { } id && !pointed.Contains(id))
                        AddTop(id);

            var scene = new NodeScene { Kind = _kind, Key = _key, Note = _order.Count == 0 && _metaOrder.Count == 0 ? emptyNote : null };
            bool large = _order.Count > FoldAbove;
            foreach (var draft in _order)
            {
                bool top = _isTop.Contains(draft.Id);
                scene.Add(Card(draft, large && top && _tops[0] != draft.Id));
            }
            foreach (var id in _metaOrder)
                scene.Add(MetaCard(id, _metas[id], pointed.Contains(id)));
            scene.Tops.AddRange(_tops);
            return scene;
        }

        /// <summary>
        /// A place's rows for one item as a node: the rows by type under its name, and what they apply to
        /// where no model beside it says so.
        /// </summary>
        private NodeCard MetaCard(string id, FileMeta meta, bool linked)
        {
            bool own = Viewed(meta.Option);
            return new NodeCard
            {
                Id = id, Kind = NodeKind.Metadata, Column = ColumnOf(NodeKind.Metadata), Title = "Metadata",
                Sub = linked ? meta.Counts : $"{meta.AppliesTo} · {meta.Counts}",
                Origin = own ? NodeOrigin.Here : NodeOrigin.Elsewhere, From = own ? null : Place(meta.Option),
                Places = own && (_kind == NodeSceneKind.Group || _followGraph) ? [Place(meta.Option)] : [],
                Tag = meta,
            };
        }

        private NodeCard Card(Draft draft, bool folded)
        {
            var node = draft.Node;
            var places = new List<OptionRef>();
            NodePlace? sharedWith = null, usedInstead = null, replaces = null;
            int sharedCount = 0;

            if (draft.Origin is NodeOrigin.Here or NodeOrigin.Swap)
            {
                var same = SameFile(node);
                var mine = _followGraph ? [node.Option]
                    : same.Where(n => n.GamePath == node.GamePath && Viewed(n.Option)).Select(n => n.Option).Distinct().ToList();
                if (!mine.Contains(node.Option))
                    mine.Insert(0, node.Option);
                if (_kind == NodeSceneKind.Group || _followGraph)
                    places = mine;

                var sharing = same.Select(n => n.Option).Distinct().ToList();
                sharedCount = sharing.Count > 1 ? sharing.Count : 0;
                var outside = sharing.Where(o => !mine.Contains(o)).ToList();
                if (outside.Count > 0)
                    sharedWith = Place(outside[0]);

                var copies = Copies(node.GamePath);
                var rel = node.RelPath.Length > 0 ? PathNormalizer.RelKey(node.RelPath) : null;
                bool SameAsThis(ResourceNode n) => mine.Contains(n.Option) || rel != null && n.Origin == OriginKind.ModFile && PathNormalizer.RelKey(n.RelPath) == rel;
                if (Precedence.InUse(copies, _single) is { } used && !SameAsThis(used) && mine.Any(p => Precedence.IsOn(p, _single) == true))
                    usedInstead = Place(used.Option);
                if (!_followGraph && draft.Origin == NodeOrigin.Here)
                {
                    var others = copies.Where(n => !SameAsThis(n)).ToList();
                    if ((others.FirstOrDefault(n => n.Option.IsDefault) ?? others.FirstOrDefault()) is { } replaced)
                        replaces = Place(replaced.Option);
                }
            }

            foreach (var socket in draft.Sockets)
                socket.To.RemoveAll(id => !_drafts.ContainsKey(id) && !_metas.ContainsKey(id));

            var kind = KindOf(node.Kind, node.GamePath);
            return new NodeCard
            {
                Id = draft.Id, Kind = kind, Column = ColumnOf(kind), Title = node.FileName,
                Sub = SubOf(node),
                Origin = draft.Origin, From = draft.From, CopiesKey = draft.CopiesKey, Wins = draft.Wins,
                Places = places.Select(Place).ToList(), SharedWith = sharedWith, SharedCount = sharedCount,
                UsedInstead = usedInstead, Replaces = replaces, Rewired = Rewired(node), FoldedByDefault = folded,
                Sockets = draft.Sockets, Tag = node,
            };
        }
    }

    // ── The whole mod ─────────────────────────────────────────────────────────

    /// <summary>One node per file on disk; a slot leads to every file at its game path, and says so when only the game has it.</summary>
    private sealed class FilesBuilder
    {
        private readonly FileSceneSource _source;

        public FilesBuilder(FileSceneSource source) => _source = source;

        private static string IdOf(string relPath) => "file|" + PathNormalizer.RelKey(relPath);
        private static string IdOf(ResourceNode node) => IdOf(node.RelPath);

        /// <summary>Under a file's name: its folder inside the mod and its size.</summary>
        private static string SubOf(string rel, long size)
        {
            int slash = rel.LastIndexOf('/');
            var folder = slash > 0 ? rel[..(slash + 1)] : string.Empty;
            return size < 0 ? folder : folder.Length > 0 ? $"{folder} · {SizeText(size)}" : SizeText(size);
        }

        public FilesScene Build(FilePick pick)
        {
            var graph = _source.Graph;
            var files = graph.Nodes.Values.Where(n => n.Origin == OriginKind.ModFile && n.RelPath.Length > 0).ToList();

            // Files in the order the entries list them, then the rest by path.
            var order = new List<ResourceNode>();
            var seen = new HashSet<ResourceNode>();
            void Walk(ResourceNode node)
            {
                if (!seen.Add(node))
                    return;
                order.Add(node);
                foreach (var link in node.Children)
                    Walk(link.Node);
            }
            foreach (var root in graph.Roots.Concat(graph.OptionRoots))
                foreach (var top in root.Nodes)
                    Walk(top);
            var listed = order.Where(n => n.Origin == OriginKind.ModFile && n.RelPath.Length > 0)
                .Concat(files.OrderBy(n => n.GamePath, StringComparer.Ordinal))
                .ToList();

            var byFile = new Dictionary<string, List<ResourceNode>>(StringComparer.Ordinal);
            var cardOrder = new List<string>();
            foreach (var node in listed)
            {
                var id = IdOf(node);
                if (!byFile.TryGetValue(id, out var list))
                {
                    byFile[id] = list = new List<ResourceNode>();
                    cardOrder.Add(id);
                }
                if (!list.Contains(node))
                    list.Add(node);
            }

            var atPath = files.GroupBy(n => n.GamePath, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(IdOf).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            List<string> Targets(ResourceNode child) => atPath.TryGetValue(child.GamePath, out var ids) ? ids : new List<string>();
            static string Note(ResourceNode child) => child.Origin switch
            {
                OriginKind.Vanilla => "game file",
                OriginKind.Shared  => "body mod",
                OriginKind.Missing => "missing",
                _                  => string.Empty,
            };

            // A file's entries in the mod's order: the first one stands for the file.
            foreach (var id in cardOrder)
                byFile[id] = byFile[id].OrderBy(n => _source.Precedence.Order(n.Option)).ToList();
            var sockets = cardOrder.ToDictionary(id => id, id => SocketsOf(byFile[id][0], Targets, Note, addRow: false), StringComparer.Ordinal);

            // A gear model leads to every effect file a place makes its item load.
            var extras = new FileExtras(_source);
            if (extras.ReadsEffects)
                foreach (var id in cardOrder)
                {
                    if (byFile[id][0].Kind != ResourceKind.Model || ItemEffectTarget.FromModel(byFile[id][0].GamePath) is not { } gear)
                        continue;
                    var named = extras.ImcPlaces.Select(place => extras.EffectPath(place, gear)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                    var to = named.SelectMany(path => atPath.TryGetValue(PathNormalizer.GamePath(path), out var ids) ? ids : new List<string>())
                        .Distinct(StringComparer.Ordinal).ToList();
                    sockets[id].Add(EffectSocket(to, named.Count > 0, null));
                }

            // The files no option uses, by path. One that a card stands for already is not listed twice.
            var unused = graph.Unused
                .Select(file => (File: file, Rel: file.RelPath.Replace('\\', '/')))
                .Where(file => !byFile.ContainsKey(IdOf(file.Rel)))
                .GroupBy(file => IdOf(file.Rel), StringComparer.Ordinal).Select(same => same.First())
                .OrderBy(file => file.Rel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // In a large mod every chain after the first starts folded.
            var pointed = new HashSet<string>(sockets.Values.SelectMany(list => list).SelectMany(socket => socket.To), StringComparer.Ordinal);
            bool IsChain(string id) => !pointed.Contains(id) && sockets[id].Any(socket => socket.To.Count > 0);
            bool large = cardOrder.Count + unused.Count > FoldAbove;
            var firstChain = cardOrder.FirstOrDefault(IsChain);

            var places = new Dictionary<OptionRef, NodePlace>();
            NodePlace PlaceOf(OptionRef option)
            {
                if (!places.TryGetValue(option, out var place))
                    places[option] = place = Place(option, _source);
                return place;
            }

            var scene = new NodeScene
            {
                Kind = NodeSceneKind.Files, Key = FilesKey, Note = cardOrder.Count + unused.Count == 0 ? "No files yet" : null,
                MarksLead = pick.Leads, MarkedPlaces = pick.Places,
            };
            foreach (var (file, rel) in unused)
            {
                var kind = KindOf(ResourceKinds.FromGamePath(rel), rel);
                scene.Add(new NodeCard
                {
                    Id = IdOf(rel), Kind = kind, Column = ColumnOf(kind), Title = Path.GetFileName(rel), Sub = SubOf(rel, file.Size),
                    UsedBy = new List<NodePlace>(), Tag = file,
                }, top: true);
            }
            foreach (var id in cardOrder)
            {
                var entries = byFile[id];
                var node = entries[0];
                var kind = KindOf(node.Kind, node.GamePath);
                var rel = node.RelPath.Replace('\\', '/');
                scene.Add(new NodeCard
                {
                    Id = id, Kind = kind, Column = ColumnOf(kind), Title = Path.GetFileName(rel), Sub = SubOf(rel, node.Size),
                    UsedBy = entries.Select(n => n.Option).Distinct().Select(PlaceOf).ToList(),
                    Marked = !pick.IsEmpty && entries.Any(entry => pick.Has(entry.Option, entry.GamePath)),
                    Rewired = entries.Any(Rewired), Sockets = sockets[id], Tag = node,
                    FoldedByDefault = large && id != firstChain && IsChain(id),
                }, top: !pointed.Contains(id));
            }
            return new FilesScene(scene, byFile, unused.Count);
        }
    }
}
