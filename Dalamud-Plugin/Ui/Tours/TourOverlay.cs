using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace InstantEdit.Ui.Tours;

/// <summary>
/// Draws the running tour over everything, after every window drew this frame: the dim around the step's target, its
/// outline and the bubble, on the foreground list of the target's viewport (and a full dim over the game window when the
/// target is outside it). The bubble's buttons are hit-tested by hand, so they never take focus or close an open menu;
/// an invisible window under the bubble keeps its clicks off what lies beneath. Also draws hints, which point without a dim.
/// </summary>
internal sealed class TourOverlay
{
    private const string BlockerName = "##ie-tour-bubble";
    private const ImGuiWindowFlags BlockerFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
        | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoBringToFrontOnFocus
        | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoScrollWithMouse;
    private static readonly Vector4 DimColour = new(0, 0, 0, .55f);

    private readonly TourRunner _runner;
    private readonly List<BubbleButton> _buttons = [];
    private readonly List<TourRect> _popups = [];
    private TourHint? _hint;
    // "Tour · n of N", made again only when n or N changes.
    private (int Number, int Count) _headerFor;
    private string _header = string.Empty;

    public TourOverlay(TourRunner runner) => _runner = runner;

    /// <summary> Points at a control until one of the hint's answers is picked. A running tour hides it meanwhile. </summary>
    public void ShowHint(TourHint hint) => _hint = hint;

    public void DismissHint() => _hint = null;

    /// <summary> The hint that shows, or waits behind a running tour; null for none. </summary>
    public TourHint? Hint => _hint;

    /// <summary> Once a frame, after the windows. </summary>
    public void Draw()
    {
        var showing = _runner.Running || _hint is not null;
        var frame = ImGui.GetFrameCount();
        if (ImGui.GetIO().MouseWheel != 0)
            TourTargets.Store.Wheel(Environment.TickCount64);
        TourTargets.Frame = frame;
        // A test run (XIV Bridge's tour_targets) has marks taken without a tour for a while.
        TourTargets.Active = showing || TourTargets.Store.RecordingLeft(Environment.TickCount64) > 0;
        if (!showing)
        {
            TourTargets.Store.Want(null, null);
            return;
        }
        try
        {
            if (_runner.Running)
            {
                // A target its window scrolled away counts as missing until it is scrolled back.
                _runner.Tick(id => TourTargets.Store.TryGetShown(id, frame, TourTargets.MaxAge, out _), ImGui.IsMouseDown(ImGuiMouseButton.Left));
                var step = _runner.Step;
                // The next frame's marks scroll these into view.
                TourTargets.Store.Want(step?.Target, step?.Lost?.Invoke()?.Target);
                if (step is not null)
                    DrawStep(step, frame);
            }
            else if (_hint is { } hint)
            {
                TourTargets.Store.Want(hint.Target, null);
                DrawHint(hint, frame);
            }
        }
        catch
        {
            // A step or hint that throws would throw every frame: the tour ends or the hint goes, and the host logs it.
            if (_runner.Running)
                _runner.End();
            else
                _hint = null;
            throw;
        }
    }

    private void DrawStep(TourStep step, int frame)
    {
        TourMark mark = default;
        var marked = step.Target is { } target && TourTargets.Store.TryGetShown(target, frame, TourTargets.MaxAge, out mark);
        // Nothing until the target shows; once it has been missing a while, its lost entry: the control that brings it back,
        // or the bubble alone in the middle of the game window.
        if (step.Target is not null && !marked && !_runner.ShowFallback)
            return;
        var lost = step.Target is not null && !marked ? step.Lost?.Invoke() : null;
        var pointed = marked || lost?.Target is { } other && TourTargets.Store.TryGetShown(other, frame, TourTargets.MaxAge, out mark);
        var main = ImGui.GetMainViewport();
        var viewport = pointed ? ViewportOf(mark.Viewport) : main;
        var popupOpen = ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        // A menu step whose menu closed shows its lost entry with its Skip and the close button, so the tour can't get stuck there.
        var clickable = !popupOpen && !(step.InPopup && marked);
        // A step the later ones need has no Skip: only doing it, or closing the tour, goes on.
        var skippable = clickable && step.Skippable;

        _buttons.Clear();
        string? bar = null;
        string? status = null;
        var statusColour = Theme.Muted;
        switch (step.Kind)
        {
            // Done, and worth a look: Next once the user has seen it.
            case TourStepKind.YourTurn or TourStepKind.Pointer when _runner.Passed:
                if (clickable)
                    _buttons.Add(new BubbleButton(_runner.IsLast ? "Done" : "Next", true, _runner.Next));
                break;
            case TourStepKind.Next when clickable:
                if (_runner.CanBack)
                    _buttons.Add(new BubbleButton("Back", false, _runner.Back));
                _buttons.Add(new BubbleButton(_runner.IsLast ? "Done" : "Next", true, _runner.Next));
                break;
            case TourStepKind.YourTurn:
                bar = $"Your turn: {step.YourTurnLabel}";
                if (skippable)
                    _buttons.Add(new BubbleButton("Skip", false, _runner.Skip));
                break;
            case TourStepKind.Gate:
                status = _runner.GateMet ? step.Met : step.Waiting;
                statusColour = _runner.GateMet ? Theme.Online : Theme.Muted;
                if (skippable)
                    _buttons.Add(new BubbleButton("Skip", false, _runner.Skip));
                break;
            case TourStepKind.Pointer when skippable:
                _buttons.Add(new BubbleButton("Skip", false, _runner.Skip));
                break;
        }
        if (_headerFor != (_runner.Number, _runner.Count))
        {
            _headerFor = (_runner.Number, _runner.Count);
            _header = $"Tour · {_runner.Number} of {_runner.Count}";
        }
        var text = new BubbleText(_header, clickable, step.Title, marked ? step.Warning?.Invoke() ?? step.Body : lost?.Text ?? step.Body, bar, status, statusColour);

        var area = Area(viewport);
        var size = Measure(text);
        TourRect? hole = pointed ? new TourRect(mark.Min, mark.Max).Expand(Theme.Scaled(4)) : null;
        var position = hole is { } around ? Place(around, mark, size, area, step.InPopup && marked || popupOpen) : TourLayout.Centre(size, area);
        var drawList = ImGui.GetForegroundDrawList(viewport);
        // A step meant for the middle dims the game; one that lost its target and has nothing to point at doesn't.
        // Neither does one that is done: its result shows on the character or in the window.
        if ((pointed || step.Target is null) && !_runner.Passed && !step.Clear)
        {
            Dim(drawList, area, hole);
            if (viewport.ID != main.ID)
                Dim(ImGui.GetForegroundDrawList(main), Area(main), null);
        }
        if (hole is { } outline)
            Outline(drawList, outline);
        var picked = DrawBubble(drawList, position, size, text, clickable, out var closed);
        if (!popupOpen)
            BlockInput(position, size, viewport.ID);
        if (closed)
            _runner.End();
        else
            picked?.Invoke();
    }

    private void DrawHint(TourHint hint, int frame)
    {
        if (!TourTargets.Store.TryGetShown(hint.Target, frame, TourTargets.MaxAge, out var mark))
            return;
        var viewport = ViewportOf(mark.Viewport);
        var popupOpen = ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        _buttons.Clear();
        if (!popupOpen)
        {
            if (hint.Secondary is { } secondary)
                _buttons.Add(new BubbleButton(secondary, false, () =>
                {
                    _hint = null;
                    hint.OnSecondary?.Invoke();
                }));
            _buttons.Add(new BubbleButton(hint.Primary, true, () =>
            {
                _hint = null;
                hint.OnPrimary?.Invoke();
            }));
        }
        var text = new BubbleText(null, false, hint.Title, hint.Body, null, null, Theme.Muted);
        var area = Area(viewport);
        var size = Measure(text);
        var hole = new TourRect(mark.Min, mark.Max).Expand(Theme.Scaled(4));
        var position = Place(hole, mark, size, area, popupOpen);
        var drawList = ImGui.GetForegroundDrawList(viewport);
        Outline(drawList, hole);
        var picked = DrawBubble(drawList, position, size, text, !popupOpen, out _);
        if (!popupOpen)
            BlockInput(position, size, viewport.ID);
        picked?.Invoke();
    }

    /// <summary>
    /// Next to the target; clear of every open popup, menu, submenu and modal while one is open: input isn't blocked under the
    /// bubble then (a click would close the menu), so a bubble over a popup would hide its items and let a click through to them.
    /// </summary>
    private Vector2 Place(TourRect hole, TourMark mark, Vector2 size, TourRect area, bool inPopup)
    {
        _popups.Clear();
        if (inPopup)
        {
            if (mark.Popup is { } own)
                _popups.Add(own);
            AddOpenPopups(_popups);
        }
        return TourLayout.PlaceClear(hole, inPopup && mark.Popup is not null, CollectionsMarshal.AsSpan(_popups), size, area, Theme.Scaled(10));
    }

    /// <summary> The rectangles of the popup windows open now, from ImGui's open popup stack: a menu and each submenu over it. </summary>
    private static unsafe void AddOpenPopups(List<TourRect> into)
    {
        ref var stack = ref ImGui.GetCurrentContext().OpenPopupStack;
        for (var i = 0; i < stack.Size; i++)
        {
            var handle = stack[i].Window;
            if (handle == null)
                continue;
            var window = new ImGuiWindowPtr(handle);
            if (window.Hidden || !window.Active && !window.WasActive)
                continue;
            into.Add(new TourRect(window.Pos, window.Pos + window.Size));
        }
    }

    // ---- Drawing ---------------------------------------------------------------------------------

    private readonly record struct BubbleText(string? Header, bool Closable, string Title, string Body, string? Bar, string? Status, Vector4 StatusColour);

    private readonly record struct BubbleButton(string Label, bool Primary, Action Click);

    private static float Width => Theme.Scaled(300);
    private static float Pad => Theme.Scaled(12);
    private static float Spacing => Theme.Scaled(6);

    private Vector2 Measure(BubbleText text)
    {
        var inner = Width - Pad * 2;
        var line = ImGui.GetTextLineHeight();
        var height = Pad * 2;
        if (text.Header is not null)
            height += line + Spacing;
        height += ImGui.CalcTextSize(text.Title, false, inner).Y + Spacing / 2;
        height += ImGui.CalcTextSize(text.Body, false, inner).Y;
        if (text.Status is not null)
            height += Spacing + line;
        if (text.Bar is not null || _buttons.Count > 0)
            height += Spacing * 1.5f;
        if (text.Bar is { } bar && BarOwnRow(bar))
            height += BarHeight(bar) + (_buttons.Count > 0 ? Spacing + ImGui.GetFrameHeight() : 0);
        else if (text.Bar is not null || _buttons.Count > 0)
            height += ImGui.GetFrameHeight();
        return new Vector2(Width, MathF.Ceiling(height));
    }

    /// <summary> The "Your turn" bar's text is too long to stand beside the buttons: it goes above them, wrapped. </summary>
    private bool BarOwnRow(string bar)
    {
        var padX = ImGui.GetStyle().FramePadding.X;
        var room = Width - Pad * 2 - _buttons.Sum(button => ImGui.CalcTextSize(button.Label).X + padX * 2 + Spacing);
        return ImGui.CalcTextSize(bar).X + padX * 2 > room;
    }

    private static float BarHeight(string bar)
        => ImGui.GetFrameHeight() - ImGui.GetTextLineHeight() + ImGui.CalcTextSize(bar, false, Width - Pad * 2 - ImGui.GetStyle().FramePadding.X * 2).Y;

    /// <summary> Draws the bubble; returns the button clicked this frame. </summary>
    private Action? DrawBubble(ImDrawListPtr drawList, Vector2 min, Vector2 size, BubbleText text, bool clickable, out bool closed)
    {
        closed = false;
        var p = LinkUi.Theme.Current.Palette;
        var max = min + size;
        var rounding = Theme.Scaled(6);
        var hovered = ImGui.IsMouseHoveringRect(min, max, false);
        // Keeps the click off the game, also over its own window when the bubble sits outside one.
        if (hovered)
            ImGui.SetNextFrameWantCaptureMouse(true);
        var clicked = clickable && hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(p.Popup), rounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(p.AccentBorder), rounding, ImDrawFlags.None, Theme.Scaled(1));

        var inner = Width - Pad * 2;
        var line = ImGui.GetTextLineHeight();
        var font = ImGui.GetFont();
        var fontSize = ImGui.GetFontSize();
        var x = min.X + Pad;
        var y = min.Y + Pad;
        if (text.Header is { } header)
        {
            drawList.AddText(new Vector2(x, y), ImGui.GetColorU32(Theme.Accent), header);
            if (text.Closable)
            {
                var closeMin = new Vector2(max.X - Pad - line, y);
                var closeMax = closeMin + new Vector2(line);
                var overClose = ImGui.IsMouseHoveringRect(closeMin, closeMax, false);
                using (LinkUi.Fonts.Icons())
                {
                    var glyph = FontAwesomeIcon.Times.ToIconString();
                    var glyphSize = ImGui.CalcTextSize(glyph);
                    drawList.AddText((closeMin + closeMax - glyphSize) / 2, ImGui.GetColorU32(overClose ? p.Title : p.Muted), glyph);
                }
                closed = clicked && overClose;
            }
            y += line + Spacing;
        }
        drawList.AddText(font, fontSize, new Vector2(x, y), ImGui.GetColorU32(p.Title), text.Title, inner);
        y += ImGui.CalcTextSize(text.Title, false, inner).Y + Spacing / 2;
        drawList.AddText(font, fontSize, new Vector2(x, y), ImGui.GetColorU32(p.Text), text.Body, inner);
        y += ImGui.CalcTextSize(text.Body, false, inner).Y;
        if (text.Status is { } status)
        {
            y += Spacing;
            var radius = Theme.Scaled(3.5f);
            drawList.AddCircleFilled(new Vector2(x + radius, y + line / 2), radius, ImGui.GetColorU32(text.StatusColour));
            drawList.AddText(new Vector2(x + radius * 2 + Spacing, y), ImGui.GetColorU32(text.StatusColour), status);
            y += line;
        }
        if (text.Bar is null && _buttons.Count == 0)
            return null;

        y += Spacing * 1.5f;
        var frame = ImGui.GetFrameHeight();
        var padX = ImGui.GetStyle().FramePadding.X;
        var right = max.X - Pad;
        var ownRow = text.Bar is { } wide && BarOwnRow(wide);
        if (ownRow)
        {
            var height = BarHeight(text.Bar!);
            drawList.AddRectFilled(new Vector2(x, y), new Vector2(right, y + height), ImGui.GetColorU32(Theme.Accent with { W = .16f }), Theme.Scaled(3));
            drawList.AddText(font, fontSize, new Vector2(x + padX, y + (frame - line) / 2), ImGui.GetColorU32(Theme.Accent), text.Bar!, inner - padX * 2);
            y += height + Spacing;
        }
        Action? picked = null;
        for (var i = _buttons.Count - 1; i >= 0; i--)
        {
            var button = _buttons[i];
            var labelSize = ImGui.CalcTextSize(button.Label);
            var buttonMin = new Vector2(right - labelSize.X - padX * 2, y);
            var buttonMax = new Vector2(right, y + frame);
            var over = clickable && ImGui.IsMouseHoveringRect(buttonMin, buttonMax, false);
            var fill = button.Primary ? over ? p.AccentHovered : p.Accent : over ? p.ControlHovered : p.Control;
            drawList.AddRectFilled(buttonMin, buttonMax, ImGui.GetColorU32(fill), Theme.Scaled(3));
            drawList.AddText(new Vector2(buttonMin.X + padX, y + (frame - labelSize.Y) / 2),
                ImGui.GetColorU32(button.Primary ? p.OnAccent : p.Text), button.Label);
            if (over && clicked)
                picked = button.Click;
            right = buttonMin.X - Spacing;
        }
        if (!ownRow && text.Bar is { } bar)
        {
            var barMax = new Vector2(right, y + frame);
            drawList.AddRectFilled(new Vector2(x, y), barMax, ImGui.GetColorU32(Theme.Accent with { W = .16f }), Theme.Scaled(3));
            drawList.PushClipRect(new Vector2(x, y), barMax, true);
            drawList.AddText(new Vector2(x + padX, y + (frame - line) / 2), ImGui.GetColorU32(Theme.Accent), bar);
            drawList.PopClipRect();
        }
        return picked;
    }

    private static void Dim(ImDrawListPtr drawList, TourRect area, TourRect? hole)
    {
        var colour = ImGui.GetColorU32(DimColour);
        if (hole is not { } around)
        {
            drawList.AddRectFilled(area.Min, area.Max, colour);
            return;
        }
        foreach (var rect in TourLayout.DimRects(area, around))
            if (!rect.IsEmpty)
                drawList.AddRectFilled(rect.Min, rect.Max, colour);
    }

    private static void Outline(ImDrawListPtr drawList, TourRect around)
        => drawList.AddRect(around.Min, around.Max, ImGui.GetColorU32(Theme.Accent), Theme.Scaled(4), ImDrawFlags.None, Theme.Scaled(2));

    /// <summary>
    /// An invisible window under the bubble, brought to the front each frame: the windows beneath don't see the mouse
    /// there. Left out while a menu is open, as a click on any window would close it.
    /// </summary>
    private static void BlockInput(Vector2 min, Vector2 size, uint viewport)
    {
        ImGui.SetNextWindowPos(min);
        ImGui.SetNextWindowSize(size);
        ImGui.SetNextWindowViewport(viewport);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        try
        {
            if (ImGui.Begin(BlockerName, BlockerFlags))
                ImGuiP.BringWindowToDisplayFront(ImGuiP.GetCurrentWindow());
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar(3);
        }
    }

    private static TourRect Area(ImGuiViewportPtr viewport) => new(viewport.Pos, viewport.Pos + viewport.Size);

    private static ImGuiViewportPtr ViewportOf(uint id)
    {
        var viewport = ImGui.FindViewportByID(id);
        return viewport.IsNull ? ImGui.GetMainViewport() : viewport;
    }
}
