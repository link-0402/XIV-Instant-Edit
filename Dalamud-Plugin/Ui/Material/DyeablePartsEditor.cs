using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.Previews;

namespace InstantEdit.Ui.Material;

/// <summary> What a parts editor finds the parts from: the diffuse, its UV islands (null: the whole texture) and its masks. </summary>
internal sealed record DyeableInput(DecodedTexture Diffuse, int[]? Domain, IReadOnlyList<DyeablePartMask>? Masks = null);

/// <summary>
/// The body of the Make dyeable popup and of the builder's Edit parts: the picture with its areas to pick, the part list, the edits
/// by hand, Grouping and Keep shading. The parts are found off the draw thread, one run at a time; an edit only runs the quick second
/// half (<see cref="DyeableParts.Finish"/>), with the picture left on screen.
/// </summary>
internal sealed class DyeablePartsEditor(ITextureProvider textures, IPluginLog log, string id)
{
    private const float MaxZoom = 8f;
    private static readonly string[] Views = ["Parts", "Diffuse", "Shading"];

    private sealed record Shown(DyeableView View, IDalamudTextureWrap Parts, IDalamudTextureWrap Shading, IDalamudTextureWrap Diffuse) : IDisposable
    {
        public void Dispose()
        {
            Parts.Dispose();
            Shading.Dispose();
            Diffuse.Dispose();
        }
    }

    private DyeableEditing _editing = new();
    private CancellationTokenSource? _cancel;
    private Task<(DyeableInput? Input, string Problem)>? _loading;
    private DyeableInput? _input;
    private Task<Shown?>? _running;
    private bool _again;
    private Task<int[]?>? _splitting;
    private Shown? _shown;
    private float _grouping;
    private float _found;     // the grouping of the newest run
    private bool _keepShading;
    private bool _oneColour;  // the last Split found nothing to split; until the selection changes

    private int _view;
    private float _zoom = 1f;
    private Vector2 _corner;  // the texture position (0 to 1) at the picture's top left
    private bool _dragged;
    private int? _lit;        // the pair whose list row the mouse is on
    private IDalamudTextureWrap? _overlay;
    private (int? Lit, float Zoom, Vector2 Corner, DyeableSelection? Selection, Shown? Of, Vector2 Size) _overlayFor;
    private readonly List<IDisposable> _retired = [];

    public float Grouping => _grouping;

    public bool KeepShading => _keepShading;

    public DyeableEdits? Edits => _editing.Edits;

    /// <summary> The parts on screen, or null until they are first found. </summary>
    public DyeableView? View => _shown?.View;

    /// <summary> Why the parts could not be found; the popup closes on it. </summary>
    public string? Problem { get; private set; }

    /// <summary> Whether what is on screen is not yet what the settings and edits make. </summary>
    public bool Busy => _loading != null || _running != null || Splitting;

    /// <summary> Whether a split is being worked out: its edits aren't in <see cref="Edits"/> yet. </summary>
    public bool Splitting => _splitting != null;

    private bool Finding => _shown == null || _loading != null || _running != null && _found != _shown.View.Split.Tolerance;

    /// <summary> Starts reading the diffuse, then finding its parts. <paramref name="load"/> runs off the draw thread. </summary>
    public void Open(Func<CancellationToken, Task<(DyeableInput? Input, string Problem)>> load, float grouping, bool keepShading, DyeableEdits? edits, CancellationToken life = default)
    {
        Release();
        _editing     = new DyeableEditing(edits);
        _grouping    = grouping;
        _keepShading = keepShading;
        _view        = 0;
        _zoom        = 1f;
        _corner      = Vector2.Zero;
        _cancel      = CancellationTokenSource.CreateLinkedTokenSource(life);
        var token = _cancel.Token;
        _loading = Task.Run(() => load(token), token);
    }

    /// <summary> Drops everything; work still on its way disposes its textures when it lands. </summary>
    public void Release()
    {
        if (_cancel is { } cancel)
        {
            cancel.Cancel();
            // Disposed once the work holding its token has ended.
            Task.WhenAll(new Task?[] { _loading, _running, _splitting }.OfType<Task>()).ContinueWith(_ => cancel.Dispose(), TaskScheduler.Default);
        }
        _running?.ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully)
                done.Result?.Dispose();
        }, TaskScheduler.Default);
        _cancel    = null;
        _loading   = null;
        _running   = null;
        _splitting = null;
        _input     = null;
        _again     = _oneColour = _dragged = false;
        _lit       = null;
        _shown?.Dispose();
        _shown = null;
        _overlay?.Dispose();
        _overlay    = null;
        _overlayFor = default;
        foreach (var texture in _retired)
            texture.Dispose();
        _retired.Clear();
        _editing = new DyeableEditing();
        Problem  = null;
    }

    /// <summary> Takes what landed since the last frame. Call it each frame before drawing. </summary>
    public void Poll()
    {
        // Drawn last frame at the latest, so nothing shows them any more.
        foreach (var texture in _retired)
            texture.Dispose();
        _retired.Clear();

        if (_loading is { IsCompleted: true } loaded)
        {
            _loading = null;
            if (loaded.IsCompletedSuccessfully && loaded.Result.Input is { } input)
            {
                _input = input;
                StartRun();
            }
            else
                Fail(loaded.Exception, loaded.IsCompletedSuccessfully ? loaded.Result.Problem : null);
        }
        if (_splitting is { IsCompleted: true } split)
        {
            _splitting = null;
            if (!split.IsCompletedSuccessfully)
                log.Warning(split.Exception!, "Make dyeable could not split an area.");
            else if (split.Result is { } labels)
                Edit(() => _editing.ApplySplit(labels));
            else
                _oneColour = true;
        }
        if (_running is not { IsCompleted: true } ran)
            return;
        _running = null;
        if (!ran.IsCompletedSuccessfully)
            Fail(ran.Exception, null);
        else if (ran.Result is not { } shown)
            Problem = "Could not find any colour parts.";
        else if (_again)
            shown.Dispose();
        else
        {
            if (_shown != null)
                _retired.Add(_shown);
            _shown = shown;
            _editing.Show(shown.View);
        }
        if (_again && Problem == null)
        {
            _again = false;
            StartRun();
        }
    }

    private void Fail(AggregateException? exception, string? problem)
    {
        if (exception != null)
            log.Warning(exception, "Make dyeable could not find the parts.");
        Problem = problem ?? $"Could not find parts: {exception?.InnerException?.Message ?? "unknown error"}";
    }

    /// <summary> Makes the view for the grouping and edits as they are now; while a run is on its way, the newest waits for it. </summary>
    private void StartRun()
    {
        if (_input is not { } input || _cancel is not { } cancel)
            return;
        if (_running != null)
        {
            _again = true;
            return;
        }
        var token = cancel.Token;
        var tolerance = DyeableParts.Tolerance(_grouping);
        var edits = _editing.Edits;
        var split = _shown?.View.Split is { } had && had.Tolerance == tolerance ? had : null;
        _found = tolerance;
        _running = Task.Run(async () =>
        {
            var parted = split ?? DyeableParts.Split(input.Diffuse, input.Domain, tolerance, input.Masks, token);
            if (DyeableView.Of(parted, edits, token) is not { } view)
                return null;
            var small = new DecodedTexture(parted.Pixels, parted.Width, parted.Height, parted.Width, parted.Height, 0, 1);
            var shading = DyeablePopupModel.ShadingImage(DyeableTextures.ShadingFactor(small, view.Analysis));
            token.ThrowIfCancellationRequested();
            var made = new List<IDalamudTextureWrap>();
            try
            {
                foreach (var (bgra, name) in new[] { (DyeablePopupModel.PartsImage(view.Analysis), "Parts"), (shading, "Shading"), (parted.Pixels, "Diffuse") })
                    made.Add(await textures.CreateFromRawAsync(RawImageSpecification.Bgra32(parted.Width, parted.Height), bgra, "InstantEdit.Material.Dyeable." + name, token)
                        .ConfigureAwait(false));
                return new Shown(view, made[0], made[1], made[2]);
            }
            catch
            {
                made.ForEach(wrap => wrap.Dispose());
                throw;
            }
        }, token);
    }

    private void Edit(Action edit)
    {
        var before = _editing.Edits;
        edit();
        _oneColour = false;
        if (!ReferenceEquals(before, _editing.Edits))
            StartRun();
    }

    /// <summary> The picture with its views below. </summary>
    public void DrawPicture()
    {
        var box = new Vector2(Theme.Scaled(340));
        using var group = ImRaii.Group();
        if (Finding || _shown is not { } shown)
            DyeablePreview.DrawFindingParts(box);
        else
            DrawImage(shown, box);

        var buttonWidth = (box.X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
        for (var i = 0; i < Views.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();
            var active = _view == i;
            using var colour = ImRaii.PushColor(ImGuiCol.Button, Theme.Selection, active)
                .Push(ImGuiCol.ButtonHovered, Theme.WithAlpha(Theme.Selection, .85f), active);
            if (ImGui.Button($"{Views[i]}##{id}-view", new Vector2(buttonWidth, 0)))
                _view = i;
        }
        var left = ImGui.GetCursorPosX();
        ImGui.TextColored(Theme.Hint, _editing.Selection.Any ? "Ctrl+click adds more" : "Click an area");
        var zoom = _zoom > 1.01f ? $"{_zoom * 100:0}%" : "Scroll to zoom";
        ImGui.SameLine();
        ImGui.SetCursorPosX(left + box.X - ImGui.CalcTextSize(zoom).X);
        ImGui.TextColored(Theme.Hint, zoom);
    }

    private void DrawImage(Shown shown, Vector2 box)
    {
        var wrap = _view switch { 0 => shown.Parts, 1 => shown.Diffuse, _ => shown.Shading };
        var position = ImGui.GetCursorScreenPos();
        var size = new Vector2(wrap.Width, wrap.Height) * Math.Min(box.X / wrap.Width, box.Y / wrap.Height);
        size = new Vector2(MathF.Max(1, MathF.Floor(size.X)), MathF.Max(1, MathF.Floor(size.Y)));
        var origin = position + (box - size) / 2;
        ImGui.InvisibleButton($"##{id}-picture", box);
        TakeMouse(origin, size);

        var span = 1f / _zoom;
        var (uv0, uv1) = (_corner, _corner + new Vector2(span));
        var draw = ImGui.GetWindowDrawList();
        draw.AddImage(wrap.Handle, origin, origin + size, uv0, uv1);
        (int? Lit, float Zoom, Vector2 Corner, DyeableSelection? Selection, Shown? Of, Vector2 Size) wanted = (_lit, _zoom, _corner, _editing.Selection, shown, size);
        if (_lit == null && !_editing.Selection.Any)
            RetireOverlay();
        else if (_overlay == null || !wanted.Equals(_overlayFor))
        {
            RetireOverlay();
            _overlay = textures.CreateFromRaw(RawImageSpecification.Bgra32((int)size.X, (int)size.Y),
                DyeablePopupModel.Overlay(_editing, _lit, (int)size.X, (int)size.Y, _corner.X, _corner.Y, span), "InstantEdit.Material.Dyeable.Overlay");
            _overlayFor = wanted;
        }
        if (_overlay != null)
            draw.AddImage(_overlay.Handle, origin, origin + size);
    }

    private void RetireOverlay()
    {
        if (_overlay != null)
            _retired.Add(_overlay);
        _overlay = null;
    }

    /// <summary> Wheel: zoom around the mouse. Drag: move the picture. Click: pick the area under the mouse. </summary>
    private void TakeMouse(Vector2 origin, Vector2 size)
    {
        var io = ImGui.GetIO();
        var at = (io.MousePos - origin) / size;
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (io.MouseWheel != 0)
            {
                var point = _corner + at / _zoom;
                _zoom   = Math.Clamp(_zoom * (io.MouseWheel > 0 ? 1.25f : 0.8f), 1f, MaxZoom);
                _corner = Kept(point - at / _zoom);
            }
        }
        if (ImGui.IsItemActivated())
            _dragged = false;
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            _dragged = true;
            _corner  = Kept(_corner - io.MouseDelta / size / _zoom);
        }
        if (ImGui.IsItemDeactivated() && !_dragged && !Busy && ImGui.IsItemHovered())
        {
            var point = _corner + at / _zoom;
            var inside = at is { X: >= 0 and < 1, Y: >= 0 and < 1 };
            _editing.PickAt(inside ? point.X : -1, inside ? point.Y : -1, io.KeyCtrl);
            _oneColour = false;
        }
    }

    private Vector2 Kept(Vector2 corner) => Vector2.Clamp(corner, Vector2.Zero, new Vector2(1 - 1 / _zoom));

    /// <summary> The part list, the edits, Grouping and Keep shading, <paramref name="width"/> wide. </summary>
    public void DrawSide(float width)
    {
        var left = ImGui.GetCursorPosX();
        int? lit = null;
        if (_shown is { } shown)
            lit = DrawParts(shown.View, left, width);
        _lit = lit;

        DrawLine(width);
        var plain = _splitting == null && !_oneColour;
        ImGui.TextColored(plain && _editing.Selection.Any ? Theme.Text : Theme.Hint,
            plain ? DyeablePopupModel.SelectionLine(_editing.Selection) : _oneColour ? "Only one colour here" : "Splitting");
        DrawEdits();
        DrawLine(width);

        ImGui.TextColored(Theme.Label, "Grouping");
        ImGui.SetNextItemWidth(width);
        bool grouped;
        using (ImRaii.Disabled(Splitting))
        {
            ImGui.SliderFloat($"##{id}-grouping", ref _grouping, 0f, 1f, string.Empty, ImGuiSliderFlags.AlwaysClamp);
            grouped = ImGui.IsItemDeactivatedAfterEdit();
        }
        if (grouped)
        {
            _editing.ClearSelection();
            _oneColour = false;
            StartRun();
        }
        ImGui.TextColored(Theme.Muted, "Loose");
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + width - ImGui.CalcTextSize("Strict").X));
        ImGui.TextColored(Theme.Muted, "Strict");
        ImGui.Spacing();
        Lu.Checkbox($"Keep shading##{id}-keep-shading", ref _keepShading);
    }

    private static void DrawLine(float width)
    {
        ImGui.Spacing();
        var from = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(from, from + new Vector2(width, 0), ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.Dummy(new Vector2(width, 1));
        ImGui.Spacing();
    }

    /// <summary> The part count and a row per part to pick it by: false colour, pair, row colour and hex (a mask part's mask name), inside,
    /// dye and edited labels, share. Returns the pair whose row the mouse is on. </summary>
    private int? DrawParts(DyeableView view, float left, float width)
    {
        ImGui.TextColored(Theme.Muted, DyeablePopupModel.PartCount(view.Analysis.Parts.Count));
        int? lit = null;
        var swatch = ImGui.GetTextLineHeight();
        var pairWidth = ImGui.CalcTextSize("Pair 16").X;
        var draw = ImGui.GetWindowDrawList();
        foreach (var line in DyeablePopupModel.Lines(view.Analysis, _keepShading))
        {
            var all = _editing.Selection.All.Contains(line.Pair);
            var at = ImGui.GetCursorScreenPos();
            using (ImRaii.PushColor(ImGuiCol.Header, all ? Theme.Selection : Theme.WithAlpha(Theme.Selection, .4f)))
                if (ImGui.Selectable($"##{id}-part{line.Pair}", all || _editing.Selection.Some.Contains(line.Pair), ImGuiSelectableFlags.DontClosePopups, new Vector2(width, 0)) && !Busy)
                {
                    _editing.PickPart(line.Pair, ImGui.GetIO().KeyCtrl);
                    _oneColour = false;
                }
            if (ImGui.IsItemHovered())
                lit = line.Pair;

            float x = 0;
            void Swatch(Vector3 srgb)
            {
                draw.AddRectFilled(at + new Vector2(x, 0), at + new Vector2(x + swatch, swatch), ImGui.GetColorU32(new Vector4(srgb, 1)), Theme.Scaled(2));
                x += swatch + Theme.Gap;
            }
            void Text(string text, Vector4 colour)
            {
                draw.AddText(at + new Vector2(x, 0), ImGui.GetColorU32(colour), text);
                x += ImGui.CalcTextSize(text).X + Theme.Gap;
            }
            Swatch(line.FalseColour);
            Text(line.PairLabel, Theme.Text);
            x = swatch + pairWidth + Theme.Gap * 3;
            Swatch(line.RowSrgb);
            Text(line.Name, Theme.Label);
            if (line.Inside != null)
                Text(line.Inside, Theme.Hint);
            if (line.Dye != null)
                Text(line.Dye, Theme.Accent);
            if (line.Edited)
                Text("edited", Theme.Hint);
            x = Math.Max(x, width - ImGui.CalcTextSize(line.Share).X);
            Text(line.Share, Theme.Muted);
        }
        ImGui.SetCursorPosX(left);
        return lit;
    }

    private void DrawEdits()
    {
        var selection = _editing.Selection;
        using (ImRaii.Disabled(Busy || !selection.Any))
            if (ImGui.Button($"Move to##{id}-move"))
                ImGui.OpenPopup($"##{id}-move-menu");
        ImGui.SameLine();
        using (ImRaii.Disabled(Busy || !_editing.CanSplit))
            if (ImGui.Button($"Split##{id}-split") && _editing.View is { } view && _cancel is { } cancel)
            {
                var picked = _editing.PickedTexels();
                var room = DyeableParts.MaxParts - view.Analysis.Parts.Count;
                var token = cancel.Token;
                _oneColour = false;
                _splitting = Task.Run(() => DyeableEditing.SplitByColour(view.Split, picked, room, token), token);
            }
        Lu.Tooltip("Gives each colour in it a part of its own.");
        ImGui.SameLine();
        using (ImRaii.Disabled(Busy || selection.Whole == null))
            if (ImGui.Button($"Change pair##{id}-pair"))
                ImGui.OpenPopup($"##{id}-pair-menu");

        if (_shown is not { } shown)
            return;
        var lines = DyeablePopupModel.Lines(shown.View.Analysis, _keepShading);
        using (var menu = ImRaii.Popup($"##{id}-move-menu"))
            if (menu)
            {
                int? only = selection.All.Count + selection.Some.Count == 1 ? selection.All.Concat(selection.Some).First() : null;
                foreach (var line in lines)
                    if (line.Pair != only && MenuRow(line.PairLabel, line.FalseColour, line.RowSrgb, line.Name))
                        Edit(() => _editing.MoveTo(line.Pair));
                if (selection.Whole == null)
                    using (ImRaii.Disabled(!_editing.HasRoom))
                        if (MenuRow(_editing.HasRoom ? "New part" : "New part (16 is the most)", null, null, null))
                            Edit(_editing.MoveToNew);
            }
        using (var menu = ImRaii.Popup($"##{id}-pair-menu"))
            if (menu)
                for (var pair = 0; pair < DyeableParts.MaxParts; pair++)
                {
                    var taken = lines.FirstOrDefault(l => l.Pair == pair);
                    if (pair != selection.Whole && MenuRow($"Pair {pair + 1}", null, taken?.RowSrgb, taken != null ? "swaps" : null))
                        Edit(() => _editing.ChangePair(pair));
                }
    }

    /// <summary> A menu entry: false colour, label, row colour and a muted text, each when there is one. </summary>
    private static bool MenuRow(string label, Vector3? falseColour, Vector3? row, string? text)
    {
        var swatch = ImGui.GetTextLineHeight();
        var at = ImGui.GetCursorScreenPos();
        var labelWidth = Math.Max(ImGui.CalcTextSize(label).X, ImGui.CalcTextSize("Pair 16").X);
        var start = falseColour != null ? swatch + Theme.Gap : 0;
        var rowAt = start + labelWidth + Theme.Gap;
        var width = rowAt + (row != null ? swatch + Theme.Gap : 0) + (text != null ? ImGui.CalcTextSize(text).X : 0);
        var clicked = ImGui.Selectable($"##{label}", false, ImGuiSelectableFlags.None, new Vector2(width, 0));
        var draw = ImGui.GetWindowDrawList();
        void Swatch(float x, Vector3 srgb)
            => draw.AddRectFilled(at + new Vector2(x, 0), at + new Vector2(x + swatch, swatch), ImGui.GetColorU32(new Vector4(srgb, 1)), Theme.Scaled(2));
        if (falseColour is { } shown)
            Swatch(0, shown);
        draw.AddText(at + new Vector2(start, 0), ImGui.GetColorU32(ImGuiCol.Text), label);
        if (row is { } colour)
            Swatch(rowAt, colour);
        if (text != null)
            draw.AddText(at + new Vector2(rowAt + (row != null ? swatch + Theme.Gap : 0), 0), ImGui.GetColorU32(Theme.Label), text);
        return clicked;
    }

    /// <summary> Undo and Reset edits, right-aligned on the popup's button row. </summary>
    public void DrawUndo(float right)
    {
        var style = ImGui.GetStyle();
        float Width(string label) => ImGui.CalcTextSize(label).X + style.FramePadding.X * 2;
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right - Width("Undo") - style.ItemSpacing.X - Width("Reset edits")));
        using (ImRaii.Disabled(Busy || !_editing.CanUndo))
            if (ImGui.Button($"Undo##{id}-undo"))
                Edit(_editing.Undo);
        ImGui.SameLine();
        using (ImRaii.Disabled(Busy || _editing.Edits == null))
            if (ImGui.Button($"Reset edits##{id}-reset"))
                Edit(_editing.Reset);
    }
}
