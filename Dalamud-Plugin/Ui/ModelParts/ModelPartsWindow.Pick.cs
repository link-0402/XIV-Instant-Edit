using System.Collections.Concurrent;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using InstantEdit.Services.Materials;
using InstantEdit.Services.ModelParts;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.ModelParts;

/// <summary>
/// Parts on the character: the selected and hovered ones are outlined, and while Pick on character is on, a click on the model selects the
/// part under the mouse. The mouse is taken from the game only over the model, so the camera still turns everywhere else.
/// </summary>
internal sealed partial class ModelPartsWindow
{
    private const int PoseMilliseconds = 40;
    private static readonly VirtualKey[] PickKeys = [VirtualKey.ESCAPE];

    /// <summary> What one look at the character found. </summary>
    private sealed record Sight(IReadOnlyList<OutlineLine> Selected, IReadOnlyList<OutlineLine> Hovered, DraftPart? UnderMouse);

    private static readonly Sight Nothing = new([], [], null);

    private bool picking;
    private bool holdsMouse;
    private bool holdsEscape;
    private DraftPart? hovered;
    private Sight sight = Nothing;
    private Task<Sight>? looking;
    private long nextLook;
    // The outlines' edges by part, for the open model.
    private ConcurrentDictionary<string, ModelPartsOutline> outlines = new();

    /// <summary> There are lines to draw on the character. </summary>
    internal bool OverlayWanted => IsOpen && item != null && (sight.Selected.Count > 0 || sight.Hovered.Count > 0);

    private void StopPicking()
    {
        picking = false;
        hovered = null;
        sight = Nothing;
        RespectCloseHotkey = true;
    }

    /// <summary> While picking: the mouse and Escape over the game. </summary>
    private void DrawPick(ModelPartsDraft draft, bool enabled)
    {
        if (picking && keys.Pressed(ImGuiKey.Escape, VirtualKey.ESCAPE))
        {
            picking = false;
            holdsEscape = true;
        }
        if (picking && enabled && MouseOnGame())
        {
            hovered = sight.UnderMouse;
            if (hovered is { } part)
            {
                // It applies a frame late, so it is asked for while the mouse is over the model, not only on the click.
                ImGui.SetNextFrameWantCaptureMouse(true);
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    draft.Click(part, keys.Ctrl);
                    holdsMouse = true;
                }
            }
        }
        // The game must not get the click's release.
        holdsMouse &= ImGui.IsAnyMouseDown();
        if (holdsMouse)
            ImGui.SetNextFrameWantCaptureMouse(true);
        // The Escape that ends the mode must not also close the window or reach the game.
        holdsEscape &= ShortcutKeys.Down(VirtualKey.ESCAPE);
        if (picking || holdsEscape)
            keys.ClaimOnly(PickKeys);
        RespectCloseHotkey = !picking && !holdsEscape;
    }

    /// <summary> The mouse is over the game: no window or popup has it and no control is held. </summary>
    private static bool MouseOnGame()
        => !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsAnyItemActive()
           && !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

    /// <summary> Looks at the character again once the last look is done, while a part is outlined or picked. </summary>
    private void PumpSight(ModelPartsItem open)
    {
        if (looking is { IsCompleted: true } done)
        {
            looking = null;
            if (done.IsCompletedSuccessfully)
                sight = done.Result;
            else
            {
                sight = Nothing;
                if (done.Exception?.GetBaseException() is { } e and not OperationCanceledException)
                    log.Debug(e, "Could not outline the model's parts.");
            }
        }
        var draft = open.Draft;
        var selected = draft.Selection;
        var mouse = picking && MouseOnGame();
        if (selected.Count == 0 && hovered == null && !mouse)
        {
            sight = Nothing;
            return;
        }
        if (looking != null || Environment.TickCount64 < nextLook || GameCamera.Read() is not { } camera)
            return;
        nextLook = Environment.TickCount64 + PoseMilliseconds;
        var viewport = ImGui.GetMainViewport();
        var (eye, direction) = PickMath.Ray(camera.View, camera.Projection, ImGui.GetMousePos(), viewport.Pos, viewport.Size);
        // The part under the mouse is hovered already.
        var over = hovered is { } part && !selected.Any(other => other.Id == part.Id) ? part : null;
        var shown = mouse ? draft.Parts.Where(other => !other.Removed && !draft.Hidden(other)).ToList() : [];
        var meshes = mouse ? null : selected.Append(over).OfType<DraftPart>().Select(other => other.Mesh).ToHashSet();
        looking = LookAsync(open, outlines, selected, over, shown, meshes, eye, direction);
    }

    private async Task<Sight> LookAsync(ModelPartsItem open, ConcurrentDictionary<string, ModelPartsOutline> edges, IReadOnlyList<DraftPart> selected, DraftPart? over,
        IReadOnlyList<DraftPart> shown, IReadOnlySet<int>? meshes, Vector3 eye, Vector3 direction)
    {
        if (await service.PoseAsync(open, meshes).ConfigureAwait(false) is not { } posed)
            return Nothing;
        return await Task.Run(() =>
        {
            var draft = open.Draft;
            var hit = ModelPartsOutline.Hit(shown.Where(part => !part.Attributes.Any(posed.Off.Contains)).Select(part => (part, draft.Corners(part))),
                part => posed.Meshes.GetValueOrDefault(part.Mesh), eye, direction);
            return new Sight([.. selected.SelectMany(Lines)], over is null ? [] : Lines(over), hit);

            IReadOnlyList<OutlineLine> Lines(DraftPart part) => posed.Meshes.GetValueOrDefault(part.Mesh) is not { } places ? []
                : edges.GetOrAdd(part.Id, _ => new ModelPartsOutline(draft.File.Geometry(part.Mesh).Positions, draft.Corners(part))).Lines(places, eye);
        }).ConfigureAwait(false);
    }

    /// <summary> Draws the outlines through the camera as it is this frame. </summary>
    internal void DrawOutlines()
    {
        if (GameCamera.Read() is not { } camera)
            return;
        var toClip = camera.View * camera.Projection;
        var viewport = ImGui.GetMainViewport();
        var drawList = ImGui.GetWindowDrawList();
        Draw(sight.Selected, ImGui.GetColorU32(Theme.GameSource));
        Draw(sight.Hovered, ImGui.GetColorU32(Theme.Highlight));

        void Draw(IReadOnlyList<OutlineLine> lines, uint colour)
        {
            var step = Math.Max(1, (int)Math.Ceiling(lines.Count / (float)ModelPartsOutline.MaxLines));
            var points = new List<(Vector2 From, Vector2 To)>();
            for (var i = 0; i < lines.Count; i += step)
                if (PoseGizmo.Project(lines[i].From, toClip, viewport.Pos, viewport.Size, out var from) && PoseGizmo.Project(lines[i].To, toClip, viewport.Pos, viewport.Size, out var to))
                    points.Add((from, to));
            var under = ImGui.GetColorU32(new Vector4(0, 0, 0, .55f));
            foreach (var (from, to) in points)
                drawList.AddLine(from, to, under, Theme.Scaled(3.5f));
            foreach (var (from, to) in points)
                drawList.AddLine(from, to, colour, Theme.Scaled(1.5f));
        }
    }
}
