using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace InstantEdit.Studio.Models.Nodes;

/// <summary>The sizes a scene is laid out with, in pixels.</summary>
/// <param name="NodeWidth">The width of a column whose names fit.</param>
/// <param name="Widest">The widest a column gets for a long name.</param>
internal readonly record struct NodeMetrics(float NodeWidth, float Header, float Row, float ColumnGap, float Left, float Top, float CardGap, float Button, float Dot,
    float Widest)
{
    /// <summary>The narrowest and the widest a node gets from the room there is, at a 17 px font.</summary>
    public const float MinNodeWidth = 170, MaxNodeWidth = 240;

    /// <summary>The widest a node gets for its name, at a 17 px font.</summary>
    public const float MaxNameWidth = 480;

    /// <summary>The sizes at a 17 px font, times <paramref name="scale"/>.</summary>
    public static NodeMetrics At(float scale, float nodeWidth)
        => new(nodeWidth, 54 * scale, 24 * scale, 26 * scale, 4 * scale, 9 * scale, 11 * scale, 26 * scale, 22 * scale, MaxNameWidth * scale);

    public float ColumnX(int column) => Left + column * (NodeWidth + ColumnGap);

    /// <summary>The width <paramref name="columns"/> columns take.</summary>
    public float Width(int columns) => ColumnX(columns - 1) + NodeWidth + Left;
}

internal readonly record struct NodeRect(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public bool Contains(Vector2 point) => point.X >= X && point.X < Right && point.Y >= Y && point.Y < Bottom;
    public bool Overlaps(NodeRect other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
}

/// <summary>A wire from a socket's dot to the left edge of the node it points at.</summary>
internal sealed record NodeWire(string From, int Socket, string To, Vector2 Start, Vector2 End, bool Lit, bool Dashed, bool Missing);

/// <summary>Where the nodes of a scene are drawn.</summary>
internal sealed class NodeArrangement
{
    public Dictionary<string, NodeRect> Boxes { get; } = new(StringComparer.Ordinal);

    /// <summary>The nodes shown, in the order they were placed.</summary>
    public List<string> Order { get; } = new();

    public HashSet<string> Folded { get; } = new(StringComparer.Ordinal);
    public List<NodeWire> Wires { get; } = new();
    public float Width { get; set; }
    public float Height { get; set; }

    public bool Shows(string id) => Boxes.ContainsKey(id);
}

/// <summary>
/// Places a scene's nodes in columns: a node sits beside the first thing it points at and below
/// whatever its column already holds, so a chain reads left to right and chains stack downwards.
/// </summary>
internal static class NodeLayout
{
    public static int UsedByRows(NodeCard card) => card.UsedBy == null ? 0 : Math.Max(card.UsedBy.Count, 1);

    public static float Height(NodeCard card, bool folded, NodeMetrics m)
        => m.Header + (UsedByRows(card) + (folded ? 1 : card.Sockets.Count)) * m.Row;

    /// <summary>Folded by hand, or by default unless the Files view marks something inside it and its marks lead.</summary>
    public static bool IsFolded(NodeScene scene, NodeViewState state, NodeCard card)
    {
        if (!scene.Children(card).Any())
            return false;
        if (state.Folds.TryGetValue(NodeViewState.FoldKey(scene, card), out var folded))
            return folded;
        return FoldedByDefault(scene, card);
    }

    /// <summary>Whether a node is folded when nothing was set by hand.</summary>
    public static bool FoldedByDefault(NodeScene scene, NodeCard card)
        => card.FoldedByDefault
           && !(scene.Kind == NodeSceneKind.Files && scene.LeadingMarks && scene.Subtree(card).Any(inside => inside.Marked));

    /// <summary>The copy in use among the nodes with one copies key: the one that wins, else the first.</summary>
    public static NodeCard? Winner(NodeScene scene, string copies)
    {
        NodeCard? first = null, winner = null;
        foreach (var card in scene.CopiesOf(copies))
        {
            first ??= card;
            if (card.Wins)
                winner = card;
        }
        return winner ?? first;
    }

    public static List<NodeCard> Copies(NodeScene scene, string copies) => scene.CopiesOf(copies).ToList();

    /// <summary>A copy that is not the one in use (unless its copies are unfolded), or a file from elsewhere with "Whole chain" off.</summary>
    public static bool IsHidden(NodeScene scene, NodeViewState state, NodeCard card)
    {
        if (card.CopiesKey is { } copies && !state.OpenCopies.Contains(NodeViewState.CopiesKey(scene, copies))
            && Winner(scene, copies) != card)
            return true;
        return !state.WholeChain && scene.HasChainTick && NodeRules.External(card);
    }

    /// <param name="focus">The hovered or selected node: the wires of its chain are lit.</param>
    /// <param name="wanted">
    /// The width a node needs for its name and rows to show whole: a column of shown nodes takes its widest,
    /// between the node width and <see cref="NodeMetrics.Widest"/>. Null keeps every column at the node width.
    /// </param>
    public static NodeArrangement Arrange(NodeScene scene, NodeViewState state, NodeMetrics m, string? focus = null, Func<NodeCard, float>? wanted = null)
    {
        var result = new NodeArrangement();
        int columns = Math.Max(3, scene.Cards.Count == 0 ? 0 : scene.Cards.Max(card => card.Column) + 1);
        var next = Enumerable.Repeat(m.Top, columns).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var filter = state.Filter.Trim();

        void Put(NodeCard card, float? beside)
        {
            if (!seen.Add(card.Id))
                return;
            if (IsHidden(scene, state, card))
            {
                foreach (var child in scene.Children(card))
                    Put(child, null);
                return;
            }
            bool folded = IsFolded(scene, state, card);
            var children = folded ? new List<NodeCard>() : scene.Children(card).ToList();
            // A node with something new to its right starts no higher than that column's free row.
            float start = beside ?? (children.Any(child => !seen.Contains(child.Id) && !IsHidden(scene, state, child))
                ? next.Skip(card.Column + 1).DefaultIfEmpty(0).Max()
                : 0);
            float y = Math.Max(next[card.Column], start);
            float height = Height(card, folded, m);
            result.Boxes[card.Id] = new NodeRect(m.ColumnX(card.Column), y, m.NodeWidth, height);
            result.Order.Add(card.Id);
            if (folded)
                result.Folded.Add(card.Id);
            next[card.Column] = y + height + m.CardGap;
            foreach (var child in children)
                Put(child, y);
        }

        var tops = scene.Tops.Select(scene.Find).OfType<NodeCard>().ToList();
        if (filter.Length > 0)
        {
            var matching = tops.Where(top => scene.Subtree(top).Any(card => card.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                .Select(top => top.Id).ToHashSet(StringComparer.Ordinal);
            if (matching.Count > 0)
                tops = tops.Where(top => matching.Contains(top.Id)
                    || state.Revealed is { } asked && scene.Subtree(top).Any(card => card.Id == asked)).ToList();
        }
        if (scene.Kind == NodeSceneKind.Files)
        {
            // Files nothing uses first, then the chains of the place or item picked on the left.
            bool marks = scene.LeadingMarks;
            int Rank(NodeCard top) => top.UsedBy is { Count: 0 } ? 0 : marks && scene.Subtree(top).Any(card => card.Marked) ? 1 : 2;
            tops = tops.Select((top, index) => (top, index)).OrderBy(entry => Rank(entry.top)).ThenBy(entry => entry.index)
                .Select(entry => entry.top).ToList();
        }
        bool unusedBand = scene.Kind == NodeSceneKind.Files;
        foreach (var top in tops.Where(top => !IsHidden(scene, state, top)).Concat(tops.Where(top => IsHidden(scene, state, top))).ToList())
        {
            // Whatever its column, a file in use starts below the files nothing uses.
            if (unusedBand && top.UsedBy is not { Count: 0 })
            {
                Array.Fill(next, next.Max());
                unusedBand = false;
            }
            Put(top, null);
        }

        if (filter.Length == 0)
        {
            // What nothing points at any more (the old target of a moved wire) stays in view.
            var pointedAt = new HashSet<string>(scene.Cards.SelectMany(card => card.Targets), StringComparer.Ordinal);
            foreach (var card in scene.Cards)
                if (!seen.Contains(card.Id) && !pointedAt.Contains(card.Id) && card.Origin is NodeOrigin.Here or NodeOrigin.Swap)
                    Put(card, null);
        }

        result.Width = m.Width(columns);
        result.Height = next.Max();
        if (wanted != null)
            Widen(scene, result, m, columns, wanted);

        var lit = Related(scene, result, focus);
        foreach (var id in result.Order)
        {
            if (result.Folded.Contains(id) || scene.Find(id) is not { } card)
                continue;
            var box = result.Boxes[id];
            int above = UsedByRows(card);
            for (int i = 0; i < card.Sockets.Count; i++)
                foreach (var to in card.Sockets[i].To)
                {
                    if (!result.Boxes.TryGetValue(to, out var target) || scene.Find(to) is not { } child)
                        continue;
                    var start = new Vector2(box.Right, box.Y + m.Header + (above + i + 0.5f) * m.Row);
                    var end = new Vector2(target.X, target.Y + m.Header / 2);
                    result.Wires.Add(new NodeWire(id, i, to, start, end, lit.Contains(id) && lit.Contains(to),
                        child.Origin != NodeOrigin.Here, child.Origin == NodeOrigin.Missing));
                }
        }
        return result;
    }

    /// <summary>Gives each column the width its longest shown name needs and moves the columns after it over.</summary>
    private static void Widen(NodeScene scene, NodeArrangement result, NodeMetrics m, int columns, Func<NodeCard, float> wanted)
    {
        var widths = Enumerable.Repeat(m.NodeWidth, columns).ToArray();
        foreach (var id in result.Order)
            if (scene.Find(id) is { } card)
                widths[card.Column] = Math.Max(widths[card.Column], Math.Min(wanted(card), m.Widest));

        var xs = new float[columns];
        float x = m.Left;
        for (int column = 0; column < columns; column++)
        {
            xs[column] = x;
            x += widths[column] + m.ColumnGap;
        }
        foreach (var id in result.Order)
            if (scene.Find(id) is { } card)
                result.Boxes[id] = result.Boxes[id] with { X = xs[card.Column], W = widths[card.Column] };
        result.Width = x - m.ColumnGap + m.Left;
    }

    /// <summary>A node, what it leads to and what leads to it, through the nodes that are shown and unfolded.</summary>
    public static HashSet<string> Related(NodeScene scene, NodeArrangement arrangement, string? focus)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (focus == null || !arrangement.Shows(focus))
            return found;

        void Down(string id)
        {
            if (!arrangement.Shows(id) || !found.Add(id) || arrangement.Folded.Contains(id) || scene.Find(id) is not { } card)
                return;
            foreach (var child in scene.Children(card))
                Down(child.Id);
        }

        void Up(string id)
        {
            foreach (var parent in arrangement.Order)
            {
                if (found.Contains(parent) || arrangement.Folded.Contains(parent) || scene.Find(parent) is not { } card
                    || !card.Targets.Contains(id))
                    continue;
                found.Add(parent);
                Up(parent);
            }
        }

        Down(focus);
        Up(focus);
        return found;
    }
}
