using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Nodes;

/// <summary>What a node shows besides its name and sockets, and what it takes. Built per visible node per frame.</summary>
internal sealed class NodeSpec
{
    /// <summary>The line under the name: pills, then plain words.</summary>
    public IReadOnlyList<NodeChip>? Chips { get; init; }

    /// <summary>The icon when no thumbnail is drawn; by the node's kind when null.</summary>
    public FontAwesomeIcon? Icon { get; init; }
    public Vector4? IconColor { get; init; }

    /// <summary>Draws a thumbnail of the given side at the cursor.</summary>
    public Action<float>? DrawThumb { get; init; }

    public bool Dimmed { get; init; }
    public Severity? Issue { get; init; }
    public string? IssueText { get; init; }

    /// <summary>Files dropped onto the node from Explorer or the Sims importer.</summary>
    public FileDropRule? Drop { get; init; }

    /// <summary>What a drop the node takes does there, where the page knows it; null leaves it to <see cref="NodeRules.FileDropHint"/>.</summary>
    public Func<DroppedPaths, string?>? DropHint { get; init; }

    /// <summary>An option or a file of the mod dropped here to move it: why it can't go here, or null when it can.</summary>
    public Func<ModEntry, string?>? MoveReject { get; init; }
    public Func<ModEntry, string>? MoveHint { get; init; }

    /// <summary>An option or a group of the modpack dropped here to move it.</summary>
    public Func<PackEntry, string?>? PackMoveReject { get; init; }
    public Func<PackEntry, string>? PackMoveHint { get; init; }

    /// <summary>Called right after the node's button, while it is still the last item: a drag source goes here.</summary>
    public Action? AfterButton { get; init; }

    /// <summary>Shown over the node's name.</summary>
    public string? Tooltip { get; init; }
}

/// <summary>What happened on a node canvas this frame.</summary>
internal struct NodeCanvasResult
{
    public string? Clicked;

    /// <summary>The socket row of the clicked node the click was on; null on its name.</summary>
    public int? ClickedRow;

    public string? DoubleClicked;
    public string? RightClicked;

    /// <summary>The socket row the right click was on (an add row too); null on the node's name.</summary>
    public int? RightClickedRow;

    /// <summary>The menu button of this node was pressed.</summary>
    public string? Menu;

    /// <summary>A chip that does something was pressed.</summary>
    public (string Card, NodeChip Chip)? Chip;

    public string? Hovered;

    /// <summary>The dot of a socket that starts no wire was pressed: the page says where the file lives.</summary>
    public (string Card, int Socket)? Locked;

    /// <summary>A row that adds something was pressed.</summary>
    public (string Card, int Socket)? AddRow;

    /// <summary>A wire was dragged from a socket onto a node it may point at.</summary>
    public (string From, int Socket, string To)? Wired;

    /// <summary>Files were dropped on a node; its own drop rule has already run.</summary>
    public string? Dropped;

    public (string Card, ModEntry Entry)? Moved;
    public (string Card, PackEntry Entry)? PackMoved;

    /// <summary>The empty canvas was clicked.</summary>
    public bool BackgroundClicked;

    /// <summary>The empty canvas was right-clicked.</summary>
    public bool BackgroundRightClicked;

    /// <summary>An entry was dropped on the empty canvas.</summary>
    public ModEntry? BackgroundMoved;
    public PackEntry? BackgroundPackMoved;

    /// <summary>The arrow keys moved to this node.</summary>
    public string? Navigated;

    /// <summary>Delete was pressed with this node selected.</summary>
    public string? Delete;
}

/// <summary>
/// Draws a <see cref="NodeScene"/>: nodes in columns, wires between sockets and the nodes they point
/// at, folds, and a wire dragged from a socket. What a node shows beyond its sockets (thumbnail,
/// chips, issue mark, drop rules, drag source) comes from the page as a <see cref="NodeSpec"/>.
/// </summary>
internal sealed class NodeCanvas
{
    /// <summary>
    /// A scene as last arranged, kept until the scene, the node width or what is folded changes: a mod
    /// can hold tens of thousands of files, and only the nodes in view are drawn.
    /// </summary>
    private sealed class Layout
    {
        public required NodeScene Scene { get; init; }
        public required NodeMetrics Metrics { get; init; }
        public required string Filter { get; init; }
        public required bool WholeChain { get; init; }
        public required int Stamp { get; init; }
        public required NodeArrangement Arrangement { get; init; }

        /// <summary>The shown nodes of each column, top to bottom.</summary>
        public required List<List<(NodeCard Card, NodeRect Box)>> Columns { get; init; }

        /// <summary>How many nodes share a copies key, and the one in use.</summary>
        public required Dictionary<string, (int Count, NodeCard Winner)> Copies { get; init; }

        /// <summary>Whether a shown node could be folded.</summary>
        public required bool AnyUnfolded { get; init; }

        /// <summary>The folded nodes that hide a marked one: they carry its mark.</summary>
        public required HashSet<string> MarkedInside { get; init; }

        public Dictionary<string, string> FoldedTexts { get; } = new(StringComparer.Ordinal);
    }

    private Layout? _layout;

    /// <summary>Goes up whenever a fold or the copies shown change, so the scene is arranged again.</summary>
    private int _stamp;

    private Layout? _litLayout;
    private string? _litFocus;
    private HashSet<string> _lit = new(StringComparer.Ordinal);

    private (string Card, int Socket)? _drag;

    /// <summary>The frame and the view (child id and scene key) the canvas last drew: a wire held over another view is dropped.</summary>
    private int _drawnFrame = -2;
    private string? _drawnView;

    /// <summary>A wire was dropped while the button is still down: the held dot starts no new one until it is let go.</summary>
    private bool _wireSpent;

    private string? _hovered;
    private string? _scrollTo;
    private bool _scrollKeep;

    /// <summary>Where the zoom is kept, so every node view shares it.</summary>
    private readonly StudioSettings _settings;

    // The zoom as last drawn, the scroll and the canvas's place then, and whether the mouse was on it: Ctrl and
    // the wheel zoom about the point under the mouse.
    private float _drawnZoom = 1;
    private Vector2 _scroll;
    private Vector2 _canvasPos;
    private bool _overCanvas;

    /// <summary>Ctrl and the wheel changed the zoom; it is saved once Ctrl is let go.</summary>
    private bool _zoomUnsaved;

    // The width each node needs unzoomed (folded or not), for one scene at one font size.
    private readonly Dictionary<(string Card, bool Folded), float> _needs = new();
    private NodeScene? _needsScene;
    private float _needsScale;

    public NodeCanvas(StudioSettings settings) => _settings = settings;

    /// <summary>The filter and the "Whole chain" tick are set here; folds and copies through the methods below.</summary>
    public NodeViewState State { get; } = new();

    /// <summary>Whether a wire can be dragged from a socket.</summary>
    public bool Wiring { get; set; }

    /// <summary>What the page's own write needs of a drop, beyond <see cref="NodeRules.CanDrop"/>; null when nothing more.</summary>
    public Func<NodeCard, NodeSocket, NodeCard, bool>? CanWire { get; set; }

    /// <summary>A wire is held: Escape drops it, so the host window should not also close on that press.</summary>
    public bool WireHeld => _drag != null;

    /// <summary>The last frame on which any canvas held a wire: a window keeps its close key off from then until Escape is let go.</summary>
    public static int WireHeldFrame { get; private set; } = -1;

    /// <summary>The page's sentence for a node that takes no wire from that socket; null for none.</summary>
    public Func<NodeCard, NodeSocket, NodeCard, string?>? WhyNot { get; set; }

    private bool Fits(NodeCard from, NodeSocket socket, NodeCard target)
        => NodeRules.CanDrop(from, socket, target) && CanWire?.Invoke(from, socket, target) != false;

    /// <summary>Sizes follow the font: the mockup's numbers are for the game's 17 px font.</summary>
    private static float Scale => ImGui.GetFontSize() / 17f;

    /// <summary>The centre width a node view asks the window for: three columns of the narrowest nodes.</summary>
    public static float WantedWidth
        => NodeFit.Wanted(ImGui.GetStyle().WindowPadding.X * 2 + ImGui.GetStyle().ScrollbarSize + 2, Scale);

    /// <summary>Goes up with every change of the folds and the copies shown, so a page knows when to save them.</summary>
    public int FoldStamp => _stamp;

    /// <summary>Takes the folds and unfolded copies kept with a mod.</summary>
    public void LoadFolds(IEnumerable<string> saved)
    {
        State.Load(saved);
        _stamp++;
    }

    /// <summary>Scrolls to a node on the next frame, unfolding what hides it.</summary>
    public void Reveal(NodeScene scene, string card)
    {
        if (scene.Find(card) is { } shown && NodeRules.External(shown))
            State.WholeChain = true;
        foreach (var other in scene.Cards)
            if (other.Id != card && scene.Subtree(other).Any(inside => inside.Id == card))
                State.SetFold(scene, other, false);
        if (scene.Find(card) is { CopiesKey: { } copies } hidden && NodeLayout.Winner(scene, copies) != hidden)
            State.ShowCopies(scene, copies, true);
        State.Revealed = card;
        _stamp++;
        _scrollTo = card;
        _scrollKeep = false;
    }

    /// <summary>Scrolls to a node on the next frame if it is shown; nothing is unfolded for it.</summary>
    public void ScrollTo(string card)
    {
        _scrollTo = card;
        _scrollKeep = false;
    }

    public bool IsFolded(NodeScene scene, NodeCard card) => NodeLayout.IsFolded(scene, State, card);

    public void SetFolded(NodeScene scene, NodeCard card, bool folded)
    {
        State.SetFold(scene, card, folded);
        _stamp++;
    }

    public void FoldAll(NodeScene scene, bool folded)
    {
        foreach (var card in scene.Cards)
            if (scene.Children(card).Any())
                State.SetFold(scene, card, folded);
        _stamp++;
    }

    /// <summary>Whether a shown node of the scene is unfolded ("Fold all") or all are folded ("Unfold all"); null when none folds.</summary>
    public bool? AnyUnfolded(NodeScene scene)
    {
        if (_layout is not { } layout || !ReferenceEquals(layout.Scene, scene))
            return null;
        return layout.AnyUnfolded ? true : layout.Arrangement.Folded.Count > 0 ? false : null;
    }

    /// <summary>Whether every option's copy of a file is shown, not only the one in use.</summary>
    public bool ShowsCopies(NodeScene scene, string copies) => State.OpenCopies.Contains(NodeViewState.CopiesKey(scene, copies));

    public void ShowCopies(NodeScene scene, string copies, bool all)
    {
        State.ShowCopies(scene, copies, all);
        _stamp++;
    }

    private Layout Arranged(NodeScene scene, NodeMetrics m, float scale, float zoom)
    {
        if (_layout is { } kept && ReferenceEquals(kept.Scene, scene) && kept.Metrics == m && kept.Filter == State.Filter
            && kept.WholeChain == State.WholeChain && kept.Stamp == _stamp)
            return kept;

        var arrangement = NodeLayout.Arrange(scene, State, m, wanted: card => Wanted(scene, card, scale, zoom));
        var columns = new List<List<(NodeCard Card, NodeRect Box)>>();
        bool anyUnfolded = false;
        // A column's nodes are placed top to bottom, so each list is already in that order.
        foreach (var id in arrangement.Order)
        {
            if (scene.Find(id) is not { } card)
                continue;
            while (columns.Count <= card.Column)
                columns.Add(new List<(NodeCard Card, NodeRect Box)>());
            columns[card.Column].Add((card, arrangement.Boxes[id]));
            anyUnfolded |= !arrangement.Folded.Contains(id) && scene.Children(card).Any();
        }

        var copies = new Dictionary<string, (int Count, NodeCard Winner)>(StringComparer.Ordinal);
        foreach (var card in scene.Cards)
        {
            if (card.CopiesKey is not { } key)
                continue;
            copies[key] = copies.TryGetValue(key, out var seen)
                ? (seen.Count + 1, card.Wins ? card : seen.Winner)
                : (1, card);
        }

        var markedInside = new HashSet<string>(StringComparer.Ordinal);
        if (scene.HasMarks)
            foreach (var id in arrangement.Folded)
                if (scene.Find(id) is { } folded && scene.Subtree(folded).Any(inside => inside.Marked))
                    markedInside.Add(id);

        return _layout = new Layout
        {
            Scene = scene, Metrics = m, Filter = State.Filter, WholeChain = State.WholeChain, Stamp = _stamp,
            Arrangement = arrangement, Columns = columns, Copies = copies, AnyUnfolded = anyUnfolded, MarkedInside = markedInside,
        };
    }

    /// <summary>
    /// How wide a node has to be for its name and each shown row's label and note to show whole. Every part of it
    /// follows the zoom, so it is measured once unzoomed per scene and font size: a splitter dragged arranges the
    /// scene again on every frame.
    /// </summary>
    private float Wanted(NodeScene scene, NodeCard card, float scale, float zoom)
    {
        if (!ReferenceEquals(_needsScene, scene) || _needsScale != scale)
        {
            _needs.Clear();
            _needsScene = scene;
            _needsScale = scale;
        }
        bool folded = NodeLayout.IsFolded(scene, State, card);
        if (!_needs.TryGetValue((card.Id, folded), out var need))
            _needs[(card.Id, folded)] = need = Need(scene, card, folded, NodeMetrics.At(scale, 0));
        return need * zoom;
    }

    /// <summary>What <see cref="Wanted"/> measures, in the font the canvas is drawn in before its zoom.</summary>
    private static float Need(NodeScene scene, NodeCard card, bool folded, NodeMetrics m)
    {
        float pad = 6 * m.Row / 24;
        float Text(string text) => ImGui.CalcTextSize(text).X;
        // Room for an issue mark too: whether a node has one is only known while it is drawn.
        float buttons = (scene.Children(card).Any() ? m.Button : 0) + (NodeHit.HasMenu(card) ? m.Button : 0) + 18 * m.Row / 24;
        float width = m.Header + Text(card.Title) + pad + buttons;
        if (card.UsedBy is { } usedBy)
            foreach (var place in usedBy)
                width = Math.Max(width, pad * 2 + Text(place.On == false ? place.Label + " · off" : place.Label));
        if (!folded)
            foreach (var socket in card.Sockets)
                width = Math.Max(width, pad * 2 + Text(socket.Label) + (socket.Note.Length > 0 ? Text(socket.Note) + pad * 2 : 0)
                    + (socket.Placeholder ? 0 : m.Dot));
        return width;
    }

    /// <summary>The nodes whose wires are lit: the chain of the node the mouse is on, else of the selected one.</summary>
    private HashSet<string> Lit(Layout layout, string? focus)
    {
        if (!ReferenceEquals(_litLayout, layout) || _litFocus != focus)
        {
            _lit = NodeLayout.Related(layout.Scene, layout.Arrangement, focus);
            _litLayout = layout;
            _litFocus = focus;
        }
        return _lit;
    }

    /// <param name="selected">The selected node, whose chain's wires are lit.</param>
    /// <param name="specFor">What a node shows besides its sockets; null for a plain node.</param>
    /// <param name="background">What the empty canvas takes: its drop rule and move targets.</param>
    /// <param name="emptyText">What a view without nodes says.</param>
    public NodeCanvasResult Draw(string id, NodeScene scene, string? selected, Func<NodeCard, NodeSpec?> specFor, NodeSpec? background = null,
        string? emptyText = null)
    {
        var result = new NodeCanvasResult();
        var size = ImGui.GetContentRegionAvail();
        var io = ImGui.GetIO();
        int frame = ImGui.GetFrameCount();
        var view = id + "|" + scene.Key;
        bool drawnBefore = _drawnFrame >= frame - 1 && _drawnView == view;

        // Ctrl and the wheel zoom about the mouse; the zoom is saved once Ctrl is let go. The room the view asks the
        // window for and the node width from that room are worked out unzoomed, so the scene only gets larger.
        Vector2? anchor = null;
        if (drawnBefore && _overCanvas && io.KeyCtrl && io.MouseWheel != 0)
        {
            anchor = io.MousePos - _canvasPos;
            _settings.NodeZoom = NodeFit.Zoomed(_settings.NodeZoom, io.MouseWheel);
            _zoomUnsaved = true;
        }
        else if (_zoomUnsaved && !io.KeyCtrl)
        {
            _settings.Save();
            _zoomUnsaved = false;
        }
        float zoom = NodeFit.ClampZoom(_settings.NodeZoom);
        float scale = Scale;
        var m = NodeMetrics.At(scale * zoom, NodeFit.NodeWidth(size.X, ImGui.GetStyle().ScrollbarSize + 2, scale) * zoom);
        var layout = Arranged(scene, m, scale, zoom);
        var arrangement = layout.Arrangement;
        // Inside the canvas, sizes follow the zoom as well.
        float zoomed = m.Row / 24f;

        // The point under the mouse (the view's top left corner for the Settings slider) stays where it was. Also set
        // at a zoom limit, where the child would scroll instead; with the new content size, or the scroll stops at the old.
        if (drawnBefore && (anchor != null || zoom != _drawnZoom))
        {
            ImGui.SetNextWindowContentSize(new Vector2(arrangement.Width, arrangement.Height));
            ImGuiP.SetNextWindowScroll(NodeFit.ScrollAfterZoom(_scroll, anchor ?? Vector2.Zero, zoom / _drawnZoom));
        }

        if (!ImGui.BeginChild(id, size, false, ImGuiWindowFlags.HorizontalScrollbar))
        {
            ImGui.EndChild();
            return result;
        }
        ImGui.SetWindowFontScale(zoom);

        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var content = Vector2.Max(new Vector2(arrangement.Width, arrangement.Height), ImGui.GetContentRegionAvail());
        var mouse = ImGui.GetMousePos();

        // What the mouse is on, looked up only when something asks: it walks every node.
        NodeHitResult? found = null;
        NodeHitResult Hit() => found ??= NodeHit.At(scene, arrangement, m, mouse - origin);

        // Under everything: a click on empty canvas, and the size the child scrolls over.
        bool backPressed = ImGui.InvisibleButton("##back", Vector2.Max(content, Vector2.One));
        ImGui.SetItemAllowOverlap();
        // A node is the smaller target, so without this a file over a node that takes none would land here.
        if (background != null && !ImGui.GetDragDropPayload().IsNull && Hit().Card == null)
        {
            if (background.Drop is { } rule && FileDrop.Target(rule.Reject, out var files))
                rule.OnDrop(files);
            if (background.MoveReject != null && ModEntryDrop.Target(background.MoveReject, background.MoveHint) is { } moved)
                result.BackgroundMoved = moved;
            if (background.PackMoveReject != null && PackEntryDrop.Target(background.PackMoveReject, background.PackMoveHint) is { } packMoved)
                result.BackgroundPackMoved = packMoved;
        }

        if (emptyText != null && arrangement.Order.Count == 0)
            draw.AddText(origin + new Vector2(m.Left + 6 * zoomed, m.Top), ImGui.GetColorU32(Theme.Faint), emptyText);

        var visibleMin = ImGui.GetWindowPos() - origin;
        var visibleMax = visibleMin + ImGui.GetWindowSize();

        // A wire lands only where the user sees it: on the canvas itself, inside what it shows (not under a scrollbar).
        // One held over a view the canvas stopped drawing, or let go anywhere else, is dropped, as is one Escape cancels.
        _drawnFrame = frame;
        _drawnView = view;
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            _wireSpent = false;
        float scrollbar = ImGui.GetStyle().ScrollbarSize;
        var shown = new NodeRect(visibleMin.X, visibleMin.Y, ImGui.GetWindowWidth() - (ImGui.GetScrollMaxY() > 0 ? scrollbar : 0),
            ImGui.GetWindowHeight() - (ImGui.GetScrollMaxX() > 0 ? scrollbar : 0));
        bool overCanvas = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        bool inView = NodeHit.InView(overCanvas, mouse - origin, shown);
        var step = NodeWireStep.Hold;
        if (_drag != null)
        {
            WireHeldFrame = frame;
            step = NodeHit.WireStep(drawnBefore, ImGui.IsKeyPressed(ImGuiKey.Escape), ImGui.IsMouseDown(ImGuiMouseButton.Left), overCanvas,
                mouse - origin, shown);
            if (step == NodeWireStep.Cancel)
            {
                _drag = null;
                _wireSpent = true;
            }
        }

        if (_scrollTo != null && arrangement.Boxes.TryGetValue(_scrollTo, out var reveal))
        {
            float height = ImGui.GetWindowHeight() - ImGui.GetStyle().ScrollbarSize;
            if (!_scrollKeep || reveal.Y < visibleMin.Y)
                ImGui.SetScrollY(Math.Max(0, reveal.Y - m.CardGap));
            else if (reveal.Bottom > visibleMin.Y + height)
                ImGui.SetScrollY(Math.Max(0, reveal.Bottom + m.CardGap - height));
            // A node wider than the view shows from its left edge, where its name starts.
            float width = ImGui.GetWindowWidth() - (ImGui.GetScrollMaxY() > 0 ? ImGui.GetStyle().ScrollbarSize : 0);
            if (reveal.X < visibleMin.X || reveal.W + m.Left * 2 > width)
                ImGui.SetScrollX(Math.Max(0, reveal.X - m.Left));
            else if (reveal.Right > visibleMin.X + width)
                ImGui.SetScrollX(Math.Max(0, reveal.Right + m.Left - width));
        }
        _scrollTo = null;

        // Wires in view, the lit ones over the others.
        var lit = Lit(layout, _drag?.Card ?? _hovered ?? selected);
        List<NodeWire>? litWires = null;
        foreach (var wire in arrangement.Wires)
        {
            if (Math.Max(wire.Start.Y, wire.End.Y) < visibleMin.Y || Math.Min(wire.Start.Y, wire.End.Y) > visibleMax.Y
                || Math.Max(wire.Start.X, wire.End.X) < visibleMin.X || Math.Min(wire.Start.X, wire.End.X) > visibleMax.X)
                continue;
            if (lit.Contains(wire.From) && lit.Contains(wire.To))
                (litWires ??= new List<NodeWire>()).Add(wire);
            else
                DrawWire(draw, origin + wire.Start, origin + wire.End, ImGui.GetColorU32(wire.Missing ? Theme.Bad : Theme.TreeLine), 1.3f * zoomed, wire.Dashed, zoomed);
        }
        if (litWires != null)
            foreach (var wire in litWires)
                DrawWire(draw, origin + wire.Start, origin + wire.End, ImGui.GetColorU32(Theme.Accent), 2f * zoomed, wire.Dashed, zoomed);

        var dragCard = _drag is { } held ? scene.Find(held.Card) : null;
        var dragSocket = dragCard != null && _drag!.Value.Socket < dragCard.Sockets.Count ? dragCard.Sockets[_drag.Value.Socket] : null;
        string? hoveredNow = null;
        foreach (var column in layout.Columns)
        {
            if (column.Count == 0 || column[0].Box.Right < visibleMin.X || column[0].Box.X > visibleMax.X)
                continue;
            for (int i = FirstInView(column, visibleMin.Y); i < column.Count && column[i].Box.Y <= visibleMax.Y; i++)
            {
                var (card, box) = column[i];
                var min = origin + new Vector2(box.X, box.Y);
                var max = min + new Vector2(box.W, box.H);
                var wireHint = dragCard != null && dragSocket != null && Fits(dragCard, dragSocket, card) ? NodeRules.DropHint(dragSocket) : null;
                if (DrawCard(layout, card, specFor(card), min, max, arrangement.Folded.Contains(card.Id), selected == card.Id, wireHint, draw, ref result))
                    hoveredNow = card.Id;
            }
        }
        _hovered = hoveredNow;
        result.Hovered = hoveredNow;
        if (result.Clicked != null && Hit() is { Socket: >= 0 } clickedOn && clickedOn.Card == result.Clicked)
            result.ClickedRow = clickedOn.Socket;

        if (_drag is { } drag)
        {
            // Looked up again: a wire whose drag started on a node in this frame's loop has no card above.
            var heldCard = scene.Find(drag.Card);
            var heldSocket = heldCard != null && drag.Socket < heldCard.Sockets.Count ? heldCard.Sockets[drag.Socket] : null;
            if (heldCard == null || heldSocket == null || !arrangement.Boxes.TryGetValue(drag.Card, out var from))
            {
                _drag = null;
            }
            else
            {
                var start = origin + new Vector2(from.Right, from.Y + m.Header + (NodeLayout.UsedByRows(heldCard) + drag.Socket + 0.5f) * m.Row);
                DrawWire(draw, start, mouse, ImGui.GetColorU32(Theme.Accent), 2f * zoomed, dashed: true, zoomed);
                var target = inView ? scene.Find(Hit().Card) : null;
                bool fits = target != null && Fits(heldCard, heldSocket, target);
                if (fits)
                    ImGui.SetTooltip(NodeRules.DropHint(heldSocket));
                else if (target != null && target.Id != heldCard.Id && target.Kind == heldSocket.Takes
                         && (WhyNot?.Invoke(heldCard, heldSocket, target) ?? NodeRules.WhyNotDrop(heldCard, heldSocket, target)) is { } why)
                    ImGui.SetTooltip(why);
                if (step == NodeWireStep.Land)
                {
                    if (fits)
                        result.Wired = (drag.Card, drag.Socket, target!.Id);
                    _drag = null;
                }
            }
        }

        // Right and double clicks go by what is under the mouse, so one on the fold caret is not one on the node.
        if (overCanvas)
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                if (Hit() is { Card: { } rightOn, Part: not NodeHitPart.Caret } rightHit)
                {
                    result.RightClicked = rightOn;
                    if (rightHit.Socket >= 0)
                        result.RightClickedRow = rightHit.Socket;
                }
                else if (Hit().Card == null && inView)
                {
                    result.BackgroundRightClicked = true;
                }
            }
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && Hit() is { Card: { } doubleOn, Part: NodeHitPart.Card })
                result.DoubleClicked = doubleOn;
        }
        result.BackgroundClicked = backPressed && Hit().Card == null;

        if (ImGui.IsWindowFocused() && !ImGui.IsAnyItemActive())
            HandleKeys(scene, arrangement, selected, ref result);

        _drawnZoom = zoom;
        _scroll = new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());
        _canvasPos = ImGui.GetWindowPos();
        _overCanvas = overCanvas;
        ImGui.EndChild();
        return result;
    }

    /// <summary>Arrow keys move the selection along columns and wires (right also unfolds); Delete asks to remove the selected node.</summary>
    private void HandleKeys(NodeScene scene, NodeArrangement arrangement, string? selected, ref NodeCanvasResult result)
    {
        NodeDirection? pressed = ImGui.IsKeyPressed(ImGuiKey.DownArrow) ? NodeDirection.Down
            : ImGui.IsKeyPressed(ImGuiKey.UpArrow) ? NodeDirection.Up
            : ImGui.IsKeyPressed(ImGuiKey.RightArrow) ? NodeDirection.Right
            : ImGui.IsKeyPressed(ImGuiKey.LeftArrow) ? NodeDirection.Left
            : null;
        if (pressed is { } direction)
        {
            if (direction == NodeDirection.Right && selected != null && arrangement.Folded.Contains(selected) && scene.Find(selected) is { } folded)
            {
                SetFolded(scene, folded, false);
            }
            else if (NodeNav.Move(scene, arrangement, selected, direction) is { } next && next != selected)
            {
                result.Navigated = next;
                _scrollTo = next;
                _scrollKeep = true;
            }
        }
        else if (selected != null && !ReadOnlyUi.Active && ImGui.IsKeyPressed(ImGuiKey.Delete))
        {
            result.Delete = selected;
        }
    }

    /// <summary>The first node of a column that reaches down to <paramref name="y"/>.</summary>
    private static int FirstInView(List<(NodeCard Card, NodeRect Box)> column, float y)
    {
        int low = 0, high = column.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (column[middle].Box.Bottom < y)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    /// <returns>Whether the mouse is over the node.</returns>
    private bool DrawCard(Layout layout, NodeCard card, NodeSpec? spec, Vector2 min, Vector2 max, bool folded, bool selected,
        string? wireHint, ImDrawListPtr draw, ref NodeCanvasResult result)
    {
        var scene = layout.Scene;
        var m = layout.Metrics;
        bool takesWire = wireHint != null;
        float scale = m.Row / 24f;
        float pad = 6 * scale;
        bool linked = card.Origin is not (NodeOrigin.Here or NodeOrigin.Missing or NodeOrigin.Add or NodeOrigin.Empty);
        bool hasChildren = scene.Children(card).Any();
        bool dimmed = linked || spec?.Dimmed == true;

        ImGui.PushID(card.Id);
        ImGui.SetCursorScreenPos(min);
        bool clicked = ImGui.InvisibleButton("##card", max - min);
        bool hovered = ImGui.IsItemHovered();
        ImGui.SetItemAllowOverlap();
        spec?.AfterButton?.Invoke();
        if (spec?.Drop is { } rule && FileDrop.Target(rule.Reject, out var dropped))
        {
            rule.OnDrop(dropped);
            result.Dropped = card.Id;
        }
        if (spec?.MoveReject != null && ModEntryDrop.Target(spec.MoveReject, spec.MoveHint) is { } moved)
            result.Moved = (card.Id, moved);
        if (spec?.PackMoveReject != null && PackEntryDrop.Target(spec.PackMoveReject, spec.PackMoveHint) is { } packMoved)
            result.PackMoved = (card.Id, packMoved);

        // ── The card: opaque, so the wires that pass behind it do not show through ──
        float rounding = Theme.TileRounding;
        var copies = card.CopiesKey is { } key && layout.Copies.TryGetValue(key, out var same) ? same : default;
        bool stacked = copies.Count > 1 && !ShowsCopies(scene, card.CopiesKey!);
        uint solid = ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg] with { W = 1f });
        if (stacked)
        {
            var shift = new Vector2(3 * scale);
            draw.AddRectFilled(min + shift, max + shift, solid, rounding);
            draw.AddRect(min + shift, max + shift, ImGui.GetColorU32(Theme.TileBorder), rounding);
        }
        draw.AddRectFilled(min, max, solid, rounding);
        draw.AddRectFilled(min, max, ImGui.GetColorU32(selected ? Theme.TileSelected : hovered ? Theme.TileHovered : linked ? Theme.Band : Theme.Tile), rounding);
        if (selected)
            draw.AddRect(min, max, ImGui.GetColorU32(Theme.Accent with { W = 0.8f }), rounding, ImDrawFlags.None, 1.5f * scale);
        else if (card.Origin == NodeOrigin.Missing)
            draw.AddRect(min, max, ImGui.GetColorU32(Theme.Bad with { W = 0.8f }), rounding);
        else if (linked || card.Origin is NodeOrigin.Add or NodeOrigin.Empty)
            DashedRect(draw, min, max, ImGui.GetColorU32(Theme.TreeLine with { W = 0.8f }), scale);
        else
            draw.AddRect(min, max, ImGui.GetColorU32(Theme.TileBorder), rounding);
        if (card.Marked || folded && layout.MarkedInside.Contains(card.Id))
            draw.AddRectFilled(min, new Vector2(min.X + 3 * scale, max.Y), ImGui.GetColorU32(Theme.Accent), rounding, ImDrawFlags.RoundCornersLeft);
        if (takesWire)
            DashedRect(draw, min - new Vector2(2 * scale), max + new Vector2(2 * scale), ImGui.GetColorU32(Theme.Accent), scale);

        // ── Header: thumbnail or icon, name, badges; issue mark, menu button and fold caret on the right ──
        float side = m.Header - pad * 2;
        var iconPos = min + new Vector2(pad, pad);
        if (spec?.DrawThumb != null)
        {
            ImGui.SetCursorScreenPos(iconPos);
            spec.DrawThumb(side);
        }
        else
        {
            draw.AddRectFilled(iconPos, iconPos + new Vector2(side), ImGui.GetColorU32(Theme.Band), 4 * scale);
            Tile.DrawIcon(draw, spec?.Icon ?? IconFor(card.Kind), iconPos, new Vector2(side), dimmed ? Theme.Faint : spec?.IconColor ?? Theme.Muted, side * 0.45f);
        }

        // The caret and the menu button sit where NodeHit looks for them.
        float right = max.X;
        if (hasChildren)
        {
            right -= m.Button;
            ImGui.SetCursorScreenPos(new Vector2(right, min.Y));
            if (ImGui.InvisibleButton("##fold", new Vector2(m.Button, m.Header)))
                SetFolded(scene, card, !folded);
            bool hot = ImGui.IsItemHovered();
            Lu.Tooltip(folded ? "Unfold" : "Fold");
            Tile.DrawIcon(draw, folded ? FontAwesomeIcon.CaretRight : FontAwesomeIcon.CaretDown, new Vector2(right, min.Y), new Vector2(m.Button, m.Header),
                hot ? Theme.Accent : Theme.Muted);
        }
        if (NodeHit.HasMenu(card) && !ReadOnlyUi.Active)
        {
            right -= m.Button;
            ImGui.SetCursorScreenPos(new Vector2(right, min.Y));
            if (ImGui.InvisibleButton("##menu", new Vector2(m.Button, m.Header)))
                result.Menu = card.Id;
            bool hot = ImGui.IsItemHovered();
            Lu.Tooltip("Menu");
            Tile.DrawIcon(draw, FontAwesomeIcon.EllipsisV, new Vector2(right, min.Y), new Vector2(m.Button, m.Header), hot ? Theme.Accent : Theme.Faint);
        }
        if (spec?.Issue is { } severity)
        {
            float glyph = 18 * scale;
            right -= glyph;
            var pos = new Vector2(right, min.Y + pad);
            Tile.DrawIcon(draw, Panels.IssueList.IconFor(severity), pos, new Vector2(glyph), LocalWidgets.SeverityColor(severity));
            if (spec.IssueText != null && ImGui.IsMouseHoveringRect(pos, pos + new Vector2(glyph)))
                ImGui.SetTooltip(spec.IssueText);
        }

        float textX = iconPos.X + side + pad;
        float lineH = ImGui.GetTextLineHeight();
        float textY = min.Y + (m.Header - lineH * 2 - 2 * scale) / 2;
        float lineY = textY + lineH + 2 * scale;
        float x = textX;

        var titleColor = card.Origin == NodeOrigin.Missing ? Theme.Bad : dimmed ? Theme.Muted : new Vector4(1, 1, 1, 0.95f);
        // Long names are cut at the node's edge, with no ellipsis.
        draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(right, min.Y + m.Header), true);
        draw.AddText(new Vector2(textX, textY), ImGui.GetColorU32(titleColor), card.Title);
        if (takesWire)
            draw.AddText(new Vector2(x, lineY), ImGui.GetColorU32(Theme.Accent), wireHint);
        else if (spec?.Chips is { } chips)
            DrawChips(card, chips, new Vector2(x, lineY), right, scale, hovered, draw, ref result);
        else if (card.Sub.Length > 0)
            draw.AddText(new Vector2(x, lineY), ImGui.GetColorU32(Theme.Faint), card.Sub);
        draw.PopClipRect();
        if (hovered && ImGui.IsMouseHoveringRect(new Vector2(textX, textY), new Vector2(right, textY + lineH)))
        {
            // The page's tooltip, else a name cut at the node's edge in full.
            if (spec?.Tooltip != null)
                ImGui.SetTooltip(spec.Tooltip);
            else if (ImGui.CalcTextSize(card.Title).X > right - textX)
                ImGui.SetTooltip(card.Title);
        }

        // ── Rows: the places using the file (Files view), then the sockets ──
        float y = min.Y + m.Header;
        float rowText = (m.Row - lineH) / 2;
        draw.PushClipRect(new Vector2(min.X, y), max, true);
        if (card.UsedBy is { } usedBy)
        {
            if (usedBy.Count == 0)
            {
                draw.AddText(new Vector2(min.X + pad, y + rowText), ImGui.GetColorU32(Theme.Warn), "Not used by any option");
                y += m.Row;
            }
            foreach (var place in usedBy)
            {
                // The place picked on the left is lit; one the collection has off is faint and says so.
                var color = scene.MarkedPlaces.Contains(place.Key) ? Theme.Accent : place.On == false ? Theme.Faint : Theme.Muted;
                draw.AddText(new Vector2(min.X + pad, y + rowText), ImGui.GetColorU32(color), place.On == false ? place.Label + " · off" : place.Label);
                y += m.Row;
            }
        }
        if (folded)
        {
            draw.AddText(new Vector2(min.X + pad, y + rowText), ImGui.GetColorU32(Theme.Faint), FoldedText(layout, card));
            draw.AddCircle(new Vector2(max.X - m.Dot / 2, y + m.Row / 2), 4 * scale, ImGui.GetColorU32(Theme.TreeLine));
        }
        draw.PopClipRect();

        if (!folded)
            for (int i = 0; i < card.Sockets.Count; i++, y += m.Row)
            {
                var socket = card.Sockets[i];
                float rowRight = max.X - (socket.Placeholder ? 0 : m.Dot);
                float noteW = socket.Note.Length > 0 ? ImGui.CalcTextSize(socket.Note).X + 2 * scale : 0;
                draw.PushClipRect(new Vector2(min.X, y), new Vector2(rowRight, y + m.Row), true);
                draw.AddText(new Vector2(min.X + pad, y + rowText), ImGui.GetColorU32(socket.Placeholder ? Theme.Faint : Theme.Muted), socket.Label);
                if (socket.Note.Length > 0)
                    draw.AddText(new Vector2(max.X - m.Dot - noteW, y + rowText), ImGui.GetColorU32(socket.NoteIsProblem ? Theme.Bad : Theme.Faint), socket.Note);
                draw.PopClipRect();
                // A label cut at the dot, or running under its note, shows in full.
                bool LabelCut() => ImGui.CalcTextSize(socket.Label).X > rowRight - noteW - (min.X + pad);

                if (socket.Placeholder)
                {
                    ImGui.SetCursorScreenPos(new Vector2(min.X, y));
                    if (ImGui.InvisibleButton($"##add{i}", new Vector2(max.X - min.X, m.Row)) && !ReadOnlyUi.Active)
                        result.AddRow = (card.Id, i);
                    if (ImGui.IsItemHovered() && LabelCut())
                        ImGui.SetTooltip(socket.Label);
                    continue;
                }
                if (hovered && ImGui.IsMouseHoveringRect(new Vector2(min.X, y), new Vector2(rowRight, y + m.Row)) && LabelCut())
                    ImGui.SetTooltip(socket.Label);

                var dot = new Vector2(max.X - m.Dot / 2, y + m.Row / 2);
                var mode = ReadOnlyUi.Active ? NodeSocketMode.None : NodeRules.Mode(card, socket, scene);
                if (mode == NodeSocketMode.Drag && !Wiring)
                    mode = NodeSocketMode.None;
                bool dotHot = false;
                if (mode != NodeSocketMode.None)
                {
                    ImGui.SetCursorScreenPos(new Vector2(max.X - m.Dot, y));
                    bool pressed = ImGui.InvisibleButton($"##dot{i}", new Vector2(m.Dot, m.Row));
                    dotHot = ImGui.IsItemHovered();
                    if (mode == NodeSocketMode.Drag)
                    {
                        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 3 * scale) && !_wireSpent)
                            _drag = (card.Id, i);
                        Lu.Tooltip("Drag onto a node to use it for this slot");
                    }
                    else
                    {
                        if (pressed)
                            result.Locked = (card.Id, i);
                        Lu.Tooltip(NodeRules.LockedHint(card, socket, scene));
                    }
                }
                uint dotColor = ImGui.GetColorU32(dotHot || _drag == (card.Id, i) ? Theme.Accent : mode == NodeSocketMode.Drag ? Theme.Muted : Theme.TreeLine);
                if (socket.To.Count > 0)
                    draw.AddCircleFilled(dot, 4 * scale, dotColor);
                else
                    draw.AddCircle(dot, 4 * scale, dotColor);
            }

        // Files dragged onto a node that takes them: why they can't go there, or what one file does there. Last, so
        // no hover tooltip of the node covers it; the drop targets above have already used the card as the last item.
        if (spec?.Drop is { } fileRule && !ReadOnlyUi.Active && FileDrop.Dragged is { } paths && ImGui.IsMouseHoveringRect(min, max)
            && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)
            && (fileRule.Reject(paths) ?? spec?.DropHint?.Invoke(paths)
                ?? (paths is { Files.Count: 1, Folders.Count: 0 } ? NodeRules.FileDropHint(card, scene) : null)) is { } dropText)
            ImGui.SetTooltip(dropText);

        if (clicked)
            result.Clicked = card.Id;
        ImGui.PopID();
        return hovered;
    }

    /// <summary>
    /// The line under a node's name: pills as far as they fit (the first always), then the plain words,
    /// cut at the node's edge. A pill that does something is a button of its own.
    /// </summary>
    private static void DrawChips(NodeCard card, IReadOnlyList<NodeChip> chips, Vector2 at, float right, float scale, bool cardHovered,
        ImDrawListPtr draw, ref NodeCanvasResult result)
    {
        float x = at.X;
        float lineH = ImGui.GetTextLineHeight();
        float gap = 4 * scale;
        bool first = true;
        for (int i = 0; i < chips.Count; i++)
        {
            var chip = chips[i];
            if (chip.Tone == NodeChipTone.Text)
            {
                if (x < right)
                    draw.AddText(new Vector2(x, at.Y), ImGui.GetColorU32(Theme.Faint), chip.Text);
                x += ImGui.CalcTextSize(chip.Text).X + gap;
                continue;
            }

            float dot = chip.Dot != null ? 9 * scale : 0;
            float width = ImGui.CalcTextSize(chip.Text).X + 8 * scale + dot;
            if (!first && x + width > right)
                continue;
            first = false;

            var min = new Vector2(x, at.Y);
            var max = new Vector2(Math.Min(x + width, right), at.Y + lineH);
            bool hot;
            if (chip.Action != NodeChipAction.None && !ReadOnlyUi.Active && max.X > min.X)
            {
                ImGui.SetCursorScreenPos(min);
                if (ImGui.InvisibleButton($"##chip{i}", max - min))
                    result.Chip = (card.Id, chip);
                hot = ImGui.IsItemHovered();
            }
            else
            {
                hot = false;
            }
            if (chip.Tooltip != null && (hot || cardHovered && ImGui.IsMouseHoveringRect(min, max)))
                ImGui.SetTooltip(chip.Tooltip);

            var color = chip.Tone switch
            {
                NodeChipTone.Accent => Theme.Accent,
                NodeChipTone.Good   => Theme.Good,
                NodeChipTone.Warn   => Theme.Warn,
                NodeChipTone.Bad    => Theme.Bad,
                NodeChipTone.Faint  => Theme.Faint,
                _                   => Theme.Muted,
            };
            draw.AddRectFilled(min, new Vector2(x + width, at.Y + lineH), ImGui.GetColorU32(color with { W = hot ? 0.38f : 0.20f }), lineH * 0.5f);
            if (chip.Dot is { } on)
            {
                var centre = new Vector2(x + 4 * scale + 3 * scale, at.Y + lineH * 0.5f);
                if (on)
                    draw.AddCircleFilled(centre, 3 * scale, ImGui.GetColorU32(Theme.Good));
                else
                    draw.AddCircle(centre, 3 * scale, ImGui.GetColorU32(Theme.Faint));
            }
            draw.AddText(new Vector2(x + 4 * scale + dot, at.Y), ImGui.GetColorU32(hot ? new Vector4(1, 1, 1, 0.95f) : color), chip.Text);
            x += width + gap;
        }
    }

    /// <summary>What a folded node says it hides: "3 textures".</summary>
    private string FoldedText(Layout layout, NodeCard card)
    {
        if (layout.FoldedTexts.TryGetValue(card.Id, out var text))
            return text;
        int count = layout.Scene.Children(card).Count(child => !NodeLayout.IsHidden(layout.Scene, State, child));
        var what = card.Kind == NodeKind.Material ? "textures"
            : card.Kind == NodeKind.Model && card.Sockets.All(socket => socket.Takes is null or NodeKind.Material) ? "materials"
            : "linked";
        return layout.FoldedTexts[card.Id] = $"{count} {what}";
    }

    private static FontAwesomeIcon IconFor(NodeKind kind) => kind switch
    {
        NodeKind.Model     => FontAwesomeIcon.Cube,
        NodeKind.Material  => FontAwesomeIcon.Palette,
        NodeKind.Texture   => FontAwesomeIcon.Image,
        NodeKind.Effect    => FontAwesomeIcon.Magic,
        NodeKind.Metadata  => FontAwesomeIcon.SlidersH,
        NodeKind.Animation => FontAwesomeIcon.Running,
        NodeKind.Timeline  => FontAwesomeIcon.Film,
        NodeKind.Sound     => FontAwesomeIcon.VolumeUp,
        NodeKind.Add       => FontAwesomeIcon.Plus,
        _                  => FontAwesomeIcon.File,
    };

    /// <summary>A wire: leaves its socket to the right and enters its node from the left.</summary>
    private static void DrawWire(ImDrawListPtr draw, Vector2 start, Vector2 end, uint color, float thickness, bool dashed, float scale)
    {
        const int Steps = 24;
        float pull = Math.Max(20 * scale, Math.Abs(end.X - start.X) * 0.4f);
        Vector2 a = start + new Vector2(pull, 0), b = end - new Vector2(pull, 0);
        Vector2 At(float t)
        {
            float u = 1 - t;
            return u * u * u * start + 3 * u * u * t * a + 3 * u * t * t * b + t * t * t * end;
        }
        if (!dashed)
        {
            for (int i = 0; i <= Steps; i++)
                draw.PathLineTo(At(i / (float)Steps));
            draw.PathStroke(color, ImDrawFlags.None, thickness);
            return;
        }
        for (int i = 0; i < Steps; i += 2)
            draw.AddLine(At(i / (float)Steps), At((i + 1) / (float)Steps), color, thickness);
    }

    private static void DashedRect(ImDrawListPtr draw, Vector2 min, Vector2 max, uint color, float scale)
    {
        float dash = 6 * scale, gap = 4 * scale;
        void Line(Vector2 from, Vector2 to)
        {
            var direction = to - from;
            float length = direction.Length();
            if (length <= 0)
                return;
            direction /= length;
            for (float t = 0; t < length; t += dash + gap)
                draw.AddLine(from + direction * t, from + direction * MathF.Min(t + dash, length), color, 1f);
        }
        Line(min, new Vector2(max.X, min.Y));
        Line(new Vector2(max.X, min.Y), max);
        Line(max, new Vector2(min.X, max.Y));
        Line(new Vector2(min.X, max.Y), min);
    }
}
