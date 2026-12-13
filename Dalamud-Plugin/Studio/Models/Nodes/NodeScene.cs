using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models.Nodes;

/// <summary>What a node stands for: it picks the icon and which sockets may point at it.</summary>
internal enum NodeKind { Model, Material, Texture, Effect, Metadata, Animation, Timeline, Sound, Other, Add }

/// <summary>Where a node's file is, seen from the place the view shows.</summary>
internal enum NodeOrigin
{
    /// <summary>The place carries the file itself.</summary>
    Here,
    /// <summary>Another place of the mod carries it; <see cref="NodeCard.From"/> names that place.</summary>
    Elsewhere,
    Game,
    BodyMod,
    Swap,
    Missing,
    /// <summary>An add node ("+ Material"): no file yet.</summary>
    Add,
    /// <summary>A slot of a set-up that has nothing in it yet.</summary>
    Empty,
    /// <summary>
    /// In an option's view, a part of a place underneath it (the default files, another group's option) that applies
    /// there while the option has none of its own; <see cref="NodeCard.From"/> names that place.
    /// </summary>
    Beneath,
}

/// <summary>Another group whose part applies over an option's own: the group, its options that do, and the first of them.</summary>
internal sealed record NodeOutranked(string Group, IReadOnlyList<NodePlace> With, NodePlace Winner);

/// <summary>What a scene shows: the files of one place, a group's options, every file of the mod, or an item's set-up.</summary>
internal enum NodeSceneKind { Option, Group, Files, Item }

/// <summary>
/// A place of a mod (the default files, an option, a combination): its key for "Go to", its full label and its short one,
/// and whether the collection has it on (null when not known).
/// </summary>
internal sealed record NodePlace(string Key, string Label, string Short, bool? On = null);

/// <summary>One row of a node with a dot at its right end: a material slot of a model, a texture slot of a material.</summary>
internal sealed class NodeSocket
{
    public required string Label { get; init; }

    /// <summary>Short text at the row's right end.</summary>
    public string Note { get; init; } = string.Empty;

    public bool NoteIsProblem { get; init; }

    /// <summary>The cards this socket points at.</summary>
    public List<string> To { get; init; } = new();

    /// <summary>The kind of node a wire from here may be dropped on; null for a socket no wire sets.</summary>
    public NodeKind? Takes { get; init; }

    /// <summary>A row that only adds something ("+ New material"): it has no dot.</summary>
    public bool Placeholder { get; init; }

    /// <summary>
    /// What a wire from here re-points: the material name the meshes behind a model's socket carry, or
    /// the role of a material's texture slot in a mod's file view. Empty where the row itself says it.
    /// </summary>
    public string Slot { get; init; } = string.Empty;

    /// <summary>Why no wire can set this socket although its node is the place's own; null when one can.</summary>
    public string? Blocked { get; init; }
}

/// <summary>One node of a scene.</summary>
internal sealed class NodeCard
{
    public required string Id { get; init; }
    public required NodeKind Kind { get; init; }

    /// <summary>The column the node sits in, from 0.</summary>
    public required int Column { get; init; }

    public required string Title { get; init; }
    public string Sub { get; init; } = string.Empty;
    public NodeOrigin Origin { get; init; } = NodeOrigin.Here;

    /// <summary>The place a file from elsewhere lives in.</summary>
    public NodePlace? From { get; init; }

    /// <summary>The places that carry this file, where the view lists them on the node (a group's view, Files).</summary>
    public List<NodePlace> Places { get; init; } = new();

    /// <summary>Another place whose entry is this same file on disk.</summary>
    public NodePlace? SharedWith { get; init; }

    /// <summary>How many places have an entry for this same file on disk, this one included; 0 when only one does.</summary>
    public int SharedCount { get; init; }

    /// <summary>A file of the place that is not used: another place that is on has the game path too, and its copy wins.</summary>
    public NodePlace? UsedInstead { get; init; }

    /// <summary>Another place that has the game path as a file of its own, which this copy replaces.</summary>
    public NodePlace? Replaces { get; init; }

    /// <summary>Set on every copy of one game path that several places have; one of them is the one in use.</summary>
    public string? CopiesKey { get; init; }

    /// <summary>The copy in use among those with the same <see cref="CopiesKey"/>.</summary>
    public bool Wins { get; init; }

    public bool FoldedByDefault { get; init; }

    /// <summary>An option's own part that other places on with it have too: the option it is only in.</summary>
    public NodePlace? OnlyIn { get; init; }

    /// <summary>An option's own part whose copy in another group applies over it.</summary>
    public NodeOutranked? OutrankedBy { get; init; }

    /// <summary>The options that change this part with a copy or a file of their own.</summary>
    public List<NodePlace> ChangedBy { get; init; } = new();

    /// <summary>The places using the file, one row each, in the Files view; empty when nothing uses it, null in other views.</summary>
    public List<NodePlace>? UsedBy { get; init; }

    /// <summary>Marked in the Files view: a file of the place or item picked on the left.</summary>
    public bool Marked { get; init; }

    /// <summary>A wire of this node was changed here: its materials were reassigned, or its texture slots edited.</summary>
    public bool Rewired { get; init; }

    /// <summary>A node no wire may be dropped on, such as a texture nothing in the pack writes.</summary>
    public bool RefusesWire { get; init; }

    public List<NodeSocket> Sockets { get; init; } = new();

    /// <summary>What the page maps this node's actions to.</summary>
    public object? Tag { get; init; }

    public IEnumerable<string> Targets => Sockets.SelectMany(socket => socket.To);
}

/// <summary>The nodes of one view and the order of its chains.</summary>
internal sealed class NodeScene
{
    private readonly Dictionary<string, NodeCard> _byId = new(StringComparer.Ordinal);
    private readonly List<NodeCard> _cards = new();
    private readonly Dictionary<string, List<NodeCard>> _copies = new(StringComparer.Ordinal);

    public required NodeSceneKind Kind { get; init; }

    /// <summary>A build window scene: nothing of it is on disk yet, so no file is shared and none is made unique.</summary>
    public bool Draft { get; init; }

    /// <summary>Folds and unfolded copies are remembered under this key.</summary>
    public required string Key { get; init; }

    /// <summary>What the view says instead of nodes when it has none ("No files yet"); null otherwise.</summary>
    public string? Note { get; init; }

    /// <summary>An option's view of what it could change: the place it shows (see <c>SetupSceneBuilder.ForOptionView</c>); null otherwise.</summary>
    public string? Viewed { get; init; }

    public IReadOnlyList<NodeCard> Cards => _cards;

    /// <summary>The first node of each chain, in the order the chains are laid out.</summary>
    public List<string> Tops { get; } = new();

    /// <summary>Whether "Whole chain" applies: the view of a place can hide what the place only uses.</summary>
    public bool HasChainTick => Kind is NodeSceneKind.Option or NodeSceneKind.Group;

    /// <summary>Whether a node is marked: a file of what is picked on the left, in the Files view.</summary>
    public bool HasMarks => _hasMarks ??= _cards.Any(card => card.Marked);
    private bool? _hasMarks;

    /// <summary>
    /// Whether the marked nodes come first and unfold what hides them. False for a pick that holds
    /// most of a mod (the default files): its nodes are only highlighted.
    /// </summary>
    public bool MarksLead { get; init; } = true;

    public bool LeadingMarks => MarksLead && HasMarks;

    /// <summary>The places picked on the left, by entry id: their rows are lit on the nodes of the Files view.</summary>
    public IReadOnlySet<string> MarkedPlaces { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public void Add(NodeCard card, bool top = false)
    {
        _byId.Add(card.Id, card);
        _cards.Add(card);
        _hasMarks = null;
        if (card.CopiesKey is { } copies)
        {
            if (!_copies.TryGetValue(copies, out var same))
                _copies[copies] = same = new List<NodeCard>();
            same.Add(card);
        }
        if (top)
            Tops.Add(card.Id);
    }

    /// <summary>The nodes with one copies key, in the order they were added.</summary>
    public IReadOnlyList<NodeCard> CopiesOf(string copies) => _copies.TryGetValue(copies, out var same) ? same : Array.Empty<NodeCard>();

    public NodeCard? Find(string? id) => id != null && _byId.TryGetValue(id, out var card) ? card : null;

    /// <summary>The cards a node points at that the scene has, each once.</summary>
    public IEnumerable<NodeCard> Children(NodeCard card)
        => card.Targets.Distinct(StringComparer.Ordinal).Select(Find).OfType<NodeCard>();

    /// <summary>A node and everything it leads to.</summary>
    public List<NodeCard> Subtree(NodeCard card)
    {
        var found = new List<NodeCard>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(NodeCard at)
        {
            if (!seen.Add(at.Id))
                return;
            found.Add(at);
            foreach (var child in Children(at))
                Walk(child);
        }
        Walk(card);
        return found;
    }
}

/// <summary>What the user set in a node view: folds, unfolded copies, the filter and the "Whole chain" tick.</summary>
internal sealed class NodeViewState
{
    /// <summary>Folded (true) or unfolded (false) by hand, by scene key and node id.</summary>
    public Dictionary<string, bool> Folds { get; } = new(StringComparer.Ordinal);

    /// <summary>The copies shown in full ("Show every option that has it"), by scene key and copies key.</summary>
    public HashSet<string> OpenCopies { get; } = new(StringComparer.Ordinal);

    public string Filter { get; set; } = string.Empty;
    public bool WholeChain { get; set; } = true;

    /// <summary>The node last asked into view (a "Go to", a check's finding): its chain shows whatever the filter says.</summary>
    public string? Revealed { get; set; }

    public static string FoldKey(NodeScene scene, NodeCard card) => scene.Key + "|" + card.Id;
    public static string CopiesKey(NodeScene scene, string copies) => scene.Key + "|" + copies;

    private const string FoldedMark = "n+|", UnfoldedMark = "n-|", CopiesMark = "nc|";

    /// <summary>When each fold and unfolded copies key was last set, so the newest are kept when the saved list is cut.</summary>
    private readonly Dictionary<string, long> _foldSet = new(StringComparer.Ordinal), _copiesSet = new(StringComparer.Ordinal);
    private long _clock;

    /// <summary>
    /// Folds or unfolds a node; a setting that is what the node does anyway is not kept. A chain that starts
    /// folded and that the Files pick opened keeps an unfold, so it stays open when the pick moves.
    /// </summary>
    public void SetFold(NodeScene scene, NodeCard card, bool folded)
    {
        var key = FoldKey(scene, card);
        if (folded == NodeLayout.FoldedByDefault(scene, card) && folded == card.FoldedByDefault)
        {
            Folds.Remove(key);
            _foldSet.Remove(key);
            return;
        }
        Folds[key] = folded;
        _foldSet[key] = ++_clock;
    }

    /// <summary>Shows every copy with one copies key, or only the one in use (which is not kept).</summary>
    public void ShowCopies(NodeScene scene, string copies, bool all)
    {
        var key = CopiesKey(scene, copies);
        if (all)
        {
            OpenCopies.Add(key);
            _copiesSet[key] = ++_clock;
        }
        else
        {
            OpenCopies.Remove(key);
            _copiesSet.Remove(key);
        }
    }

    /// <summary>
    /// The folds and unfolded copies as kept with a mod, oldest first, the newest <paramref name="most"/> of them.
    /// A key follows its mark whole: node ids have the separator in them.
    /// </summary>
    public List<string> Saved(int most)
        => Folds.Select(fold => (Entry: (fold.Value ? FoldedMark : UnfoldedMark) + fold.Key, Set: _foldSet.GetValueOrDefault(fold.Key)))
            .Concat(OpenCopies.Select(copies => (Entry: CopiesMark + copies, Set: _copiesSet.GetValueOrDefault(copies))))
            .OrderBy(entry => entry.Set)
            .TakeLast(most).Select(entry => entry.Entry).ToList();

    /// <summary>
    /// Takes the folds and unfolded copies kept with a mod in place of the current ones, in the order they were
    /// set; entries of another kind are skipped.
    /// </summary>
    public void Load(IEnumerable<string> saved)
    {
        Folds.Clear();
        OpenCopies.Clear();
        _foldSet.Clear();
        _copiesSet.Clear();
        _clock = 0;
        foreach (var entry in saved)
        {
            if (entry.StartsWith(FoldedMark, StringComparison.Ordinal))
                Fold(entry[FoldedMark.Length..], true);
            else if (entry.StartsWith(UnfoldedMark, StringComparison.Ordinal))
                Fold(entry[UnfoldedMark.Length..], false);
            else if (entry.StartsWith(CopiesMark, StringComparison.Ordinal))
            {
                OpenCopies.Add(entry[CopiesMark.Length..]);
                _copiesSet[entry[CopiesMark.Length..]] = ++_clock;
            }
        }

        void Fold(string key, bool folded)
        {
            Folds[key] = folded;
            _foldSet[key] = ++_clock;
        }
    }
}
