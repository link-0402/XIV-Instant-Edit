using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Physics;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui;

/// <summary>
/// The active selection drawn on the character for <see cref="PhysicsOverlay"/>: the selected area or
/// chain(s), sibling chains dimmed in context, bright selection ring(s) on the selected point (and its
/// mirror twin when Mirror L/R is on), or the selected collision shape lit bright green.
/// Hovering a control lights only the part it affects; clicking a part on the character expands and
/// selects that exact item in the outline and inspector.
/// </summary>
internal sealed partial class PhysicsWindow
{
    private const int RingPoints = 24;
    /// <summary> Straight pieces in each round end of a drawn capsule. </summary>
    private const int CapsuleArcSteps = 12;
    private const float DashPixels = 6, GapPixels = 4, ReachPixels = 8;
    private const int FlashMs = 1000;

    private readonly PhysicsOverlay overlayWindow;
    private readonly ActorPose overlayPose = new();
    // The shown pose without Customize+, which the game applies after physics, so parts draw where physics has them.
    private readonly Dictionary<string, PhysicsFrame> overlayFrames = new(StringComparer.Ordinal);
    // The control the mouse was over while the builder drew this frame; the overlay reads it a frame later.
    private PhysicsOverlayHover overlayHover = PhysicsOverlayHover.None;
    private PhysicsOverlayHover overlayLit = PhysicsOverlayHover.None;
    // The part under the mouse on the character, found while the overlay drew.
    private PhysicsOverlayTarget? overlayPick;
    // Flash state after a click on the character.
    private long flashUntil;
    // A spring's dot being dragged on the character: its chain, where the mouse and the dot were when the drag began,
    // and whether it has moved yet (the undo step is taken then, so a click alone leaves none).
    private (int Simulator, int Chain, Vector2 Mouse, Vector3 Anchor, bool Moved)? springDrag;
    // Kept in sync with focus for TestState and overlay helpers.
    private PhysicsSelection? selection;
    private bool scrollToSelection;
    // How many areas the file had when the selection was made: deleting one moves the others' indices, so the selection re-validates.
    private int selectionAreas;

    internal PhysicsOverlay Overlay => overlayWindow;

    /// <summary> Whether the overlay draws now: the builder is open on a file, the character is found and the eye is on. </summary>
    internal bool OverlayWanted => IsOpen && document != null && target != null && config.PhysicsShowOverlay;

    /// <summary>
    /// Lights <paramref name="part"/> on the character while the last control is hovered; with a point, chain, or link,
    /// only that specific element lights.
    /// </summary>
    private void Lights(PhysicsOverlayPart? part, string? shape = null, PhysicsPoint? point = null, PhysicsLink? link = null, (int Simulator, int Chain)? chain = null)
    {
        if (part is { } lit && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            overlayHover = new PhysicsOverlayHover(lit, shape, chain ?? (point is { } p ? (p.Simulator, p.Chain) : null), point?.Node ?? -1, link);
    }

    /// <summary> Hands this frame's hovered control to the overlay and starts over. </summary>
    private void TakeHover()
    {
        overlayLit = overlayHover;
        overlayHover = PhysicsOverlayHover.None;
    }

    private const string OverlayPopup = "##physics-overlay-popup";

    private static float OverlayButtonWidth
    {
        get
        {
            var style = ImGui.GetStyle();
            return ImGui.GetFrameHeight() + ImGui.CalcTextSize("Overlay").X + style.FramePadding.X * 2 + style.ItemInnerSpacing.X;
        }
    }

    /// <summary> The Overlay button: highlighted while on, opens the layer picker popup. </summary>
    private void DrawOverlayToggle()
    {
        var on = config.PhysicsShowOverlay;
        var p = LinkUi.Theme.Current.Palette;
        var m = LinkUi.Theme.Current.Metrics;
        var size = new Vector2(OverlayButtonWidth, ImGui.GetFrameHeight());
        var clicked = ImGui.InvisibleButton("##physics-overlay", size);
        Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsOverlayButton);
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var fill = on
            ? held && hovered ? p.Selection with { W = p.Selection.W * 0.7f } : hovered ? p.Selection with { W = p.Selection.W * 0.85f } : p.Selection
            : held && hovered ? p.ControlActive : hovered ? p.ControlHovered : p.Control;
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fill), m.FrameRounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(on ? p.AccentBorder : p.Border), m.FrameRounding, ImDrawFlags.None, 1f);
        var midY = (min.Y + max.Y) / 2;
        var textCol = ImGui.GetColorU32(on ? p.SelectionText : p.Text);
        var x = min.X + ImGui.GetStyle().FramePadding.X;
        var glyph = (on ? FontAwesomeIcon.Eye : FontAwesomeIcon.EyeSlash).ToIconString();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var gs = ImGui.CalcTextSize(glyph);
            drawList.AddText(new Vector2(x, midY - gs.Y / 2), textCol, glyph);
            x += gs.X + ImGui.GetStyle().ItemInnerSpacing.X;
        }
        drawList.AddText(new Vector2(x, midY - ImGui.GetTextLineHeight() / 2), textCol, "Overlay");
        Tip("Choose what to show on your character.");
        if (clicked)
            ImGui.OpenPopup(OverlayPopup);
        using var popup = ImRaii.Popup(OverlayPopup);
        if (!popup.Success)
            return;
        if (Lu.Checkbox("Show on your character##overlay-on", ref on))
        {
            config.PhysicsShowOverlay = on;
            saveConfig();
        }
        ImGui.Separator();
        using (ImRaii.Disabled(!on))
        {
            OverlayTick(PhysicsOverlayShown.Chain, "Bones", "Each bone of the selected area or chain and its tip.", Theme.Accent);
            OverlayTick(PhysicsOverlayShown.Tip, "Tip", "The balls that bump into shapes.", Theme.Accent);
            OverlayTick(PhysicsOverlayShown.Cone, "Swing limit", "How far each bone can swing.", Theme.Info);
            OverlayTick(PhysicsOverlayShown.Spring, "Spring", "Where the spring pulls the tip.", Theme.Warning);
            PartDot(Theme.Link);
            var links = config.PhysicsShowLinks;
            if (Lu.Checkbox("Ties and links##overlay-links", ref links))
            {
                config.PhysicsShowLinks = links;
                saveConfig();
            }
            Tip("Ties and connectors between points.");
            OverlayTick(PhysicsOverlayShown.Shapes, "Shapes it collides with", "The shapes ticked under Collides with, in green.", Theme.Success);
            OverlayTick(PhysicsOverlayShown.OtherShapes, "Other shapes", "Every other shape in the file, in grey.", Theme.Inactive);
            OverlayTick(PhysicsOverlayShown.OtherAreas, "Other areas", "The file's other areas, in grey.", Theme.Hint);
        }
        Lu.Hint("Hovering over a setting always highlights its part.");
        Lu.Hint("Click any part on your character to select it.");
    }

    private void OverlayTick(PhysicsOverlayShown part, string label, string tip, Vector4 colour)
    {
        PartDot(colour);
        var shown = (PhysicsOverlayShown)config.PhysicsOverlayShown;
        var on = shown.HasFlag(part);
        if (Lu.Checkbox($"{label}##overlay-{part}", ref on))
        {
            config.PhysicsOverlayShown = (int)(on ? shown | part : shown & ~part);
            saveConfig();
        }
        Tip(tip);
    }

    /// <summary> A dot in a part's colour on the character, starting the line. </summary>
    private static void PartDot(Vector4 colour)
    {
        var height = ImGui.GetFrameHeight();
        var at = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddCircleFilled(at + new Vector2(Theme.Scaled(5), height / 2), Theme.Scaled(4), ImGui.GetColorU32(colour));
        ImGui.Dummy(new Vector2(Theme.Scaled(12), height));
        ImGui.SameLine(0, 0);
    }

    private bool Flashing => Environment.TickCount64 < flashUntil;

    /// <summary>
    /// A click on the character selects what it hit in the outline and inspector: a point (at its link row
    /// when a spring/tie/connector/pin was clicked), or a collision shape.
    /// </summary>
    private void Pick(PhysicsOverlayTarget hit)
    {
        flashUntil = Environment.TickCount64 + FlashMs;
        if (document is { } current && PhysicsSelections.FromHit(current.File, hit) is { } picked)
            Select(picked);
    }

    /// <summary> Selects <paramref name="picked"/> as the single unified focus and expands it in the outline. </summary>
    private void Select(PhysicsSelection picked)
    {
        var next = PhysicsNavigation.FromSelection(picked);
        flashUntil = Environment.TickCount64 + FlashMs;
        SetFocus(next, scrollOutline: true, scrollInspector: true, openLinksTab: picked.Row != null);
    }

    /// <summary> Whether the mouse is free for the character: over no window, field, popup or drag. </summary>
    private static bool MouseOnCharacter()
        => !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsAnyItemActive() &&
           !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) &&
           (!ImGui.IsAnyMouseDown() || ImGui.IsMouseClicked(ImGuiMouseButton.Left));

    /// <summary> The chains of the file's other areas, drawn faint with "Other areas" ticked. </summary>
    private static List<(int Simulator, int Chain)> OtherChains(PhybFile file, int except)
    {
        var all = new List<(int, int)>();
        for (var s = 0; s < file.Simulators.Count; s++)
            if (s != except && !file.Simulators[s].Excluded)
                for (var c = 0; c < file.Simulators[s].Chains.Count; c++)
                    if (file.Simulators[s].Chains[c].Nodes.Count >= 2)
                        all.Add((s, c));
        return all;
    }

    /// <summary> The overlay's whole content; called from its draw, on the framework thread. </summary>
    internal void DrawOverlay()
    {
        var picked = overlayPick;
        overlayPick = null;
        if (document is not { } current || target is not { } found || !service.ReadShownPose(overlayPose) || GameCamera.Read() is not { } camera)
            return;
        overlayFrames.Clear();
        foreach (var (bone, at) in overlayPose.Index)
            overlayFrames[bone] = new PhysicsFrame(overlayPose.Positions[at], overlayPose.Rotations[at], Vector3.One);
        PhysicsPose.Unshape(overlayFrames, found.Character.Skeleton.ParentOf, service.ShownPlus());

        var shapeFocus = focus.Kind == PhysicsFocusKind.Shape;
        var targets = shapeFocus ? AllChains(current.File) : PhysicsNavigation.Targets(current.File, focus, bothSides);
        var shown = shapeFocus ? PhysicsOverlayShown.All : (PhysicsOverlayShown)config.PhysicsOverlayShown;
        // Ties and links have a tick of their own: configs saved before they existed lack their flag.
        shown = config.PhysicsShowLinks || shapeFocus ? shown | PhysicsOverlayShown.Links : shown & ~PhysicsOverlayShown.Links;

        // When a chain or point is focused, draw sibling chains of the same area faintly so selection stands out.
        List<(int Simulator, int Chain)>? others = null;
        if (!shapeFocus)
        {
            var siblings = PhysicsNavigation.SiblingChains(current.File, focus, targets);
            if (siblings.Count > 0)
            {
                others = siblings;
                // Ensure sibling chains draw even if OtherAreas is unticked.
                shown |= PhysicsOverlayShown.OtherAreas;
            }
            if (((PhysicsOverlayShown)config.PhysicsOverlayShown).HasFlag(PhysicsOverlayShown.OtherAreas))
            {
                others ??= [];
                foreach (var item in OtherChains(current.File, focus.Area))
                    if (!targets.Contains(item) && !others.Contains(item))
                        others.Add(item);
            }
        }

        var hovered = overlayLit;
        var lit = hovered.Part != null ? hovered : picked?.Hover ?? PhysicsOverlayHover.None;
        var selectedPoints = PhysicsNavigation.SelectedPoints(current.File, focus, bothSides);
        var shapes = PhysicsOverlayModel.Build(current.File, targets, shapeFocus, lit, found.Character.Skeleton, Frame, shown, others,
            picked: null, selectedPoints: selectedPoints, selectedShape: shapeFocus ? focus.Shape : null);
        if (shapes.IsEmpty)
            return;
        var picker = new PhysicsOverlayPicker(ImGui.GetMousePos(), Theme.Scaled(ReachPixels));
        var viewport = ImGui.GetMainViewport();
        var world = PoseGizmo.World(overlayPose.Position, overlayPose.Rotation, overlayPose.Scale);
        var toClip = camera.View * camera.Projection;
        var right = GameCamera.Right(camera.View);
        var drawList = ImGui.GetWindowDrawList();
        var shadow = ImGui.GetColorU32(new Vector4(0, 0, 0, .5f));

        bool Project(Vector3 model, out Vector2 screen)
            => PoseGizmo.Project(Vector3.Transform(model, world), toClip, viewport.Pos, viewport.Size, out screen);

        // A radius in model space as pixels on the screen, measured across the camera at the point.
        float Pixels(Vector3 model, float radius)
        {
            var at = Vector3.Transform(model, world);
            return PoseGizmo.Project(at, toClip, viewport.Pos, viewport.Size, out var center) &&
                   PoseGizmo.Project(at + right * radius * overlayPose.Scale.X, toClip, viewport.Pos, viewport.Size, out var edge)
                ? Vector2.Distance(center, edge)
                : 0;
        }

        void Line(Vector2 a, Vector2 b, uint colour, float width)
        {
            drawList.AddLine(a, b, shadow, width + Theme.Scaled(1.5f));
            drawList.AddLine(a, b, colour, width);
        }

        void Dashes(Vector2 a, Vector2 b, uint colour, float width)
        {
            var length = Vector2.Distance(a, b);
            if (length < 1)
                return;
            var step = Vector2.Normalize(b - a);
            for (var at = 0f; at < length; at += Theme.Scaled(DashPixels + GapPixels))
                Line(a + step * at, a + step * Math.Min(length, at + Theme.Scaled(DashPixels)), colour, width);
        }

        foreach (var segment in shapes.Segments)
        {
            if (!Project(segment.From, out var a) || !Project(segment.To, out var b))
                continue;
            var (colour, width) = Style(segment.Part, segment.Lit);
            if (segment.Dashed)
                Dashes(a, b, colour, width);
            else
                Line(a, b, colour, width);
            picker.Segment(a, b, new PhysicsOverlayTarget(segment.Part, segment.Simulator, segment.Chain, Node: segment.Node, Link: segment.Link));
        }

        // A capsule's outline as the camera sees it: the two sides and the half of each end ball that faces away from the other.
        void Capsule(Vector2 a, Vector2 b, float ra, float rb, uint colour, float width, PhysicsOverlayTarget owner)
        {
            var along = b - a;
            var length = along.Length();
            if (length <= MathF.Abs(ra - rb) + 0.5f)
            {
                var (center, radius) = ra >= rb ? (a, ra) : (b, rb);
                drawList.AddCircle(center, radius, colour, 0, width);
                picker.Ring(center, radius, owner);
                return;
            }
            var side = new Vector2(-along.Y, along.X) / length;
            var start = MathF.Atan2(side.Y, side.X);
            var outline = new List<Vector2>(2 * (CapsuleArcSteps + 1));
            for (var i = 0; i <= CapsuleArcSteps; i++)
            {
                var t = start - MathF.PI * i / CapsuleArcSteps;
                outline.Add(b + new Vector2(MathF.Cos(t), MathF.Sin(t)) * rb);
            }
            for (var i = 0; i <= CapsuleArcSteps; i++)
            {
                var t = start - MathF.PI - MathF.PI * i / CapsuleArcSteps;
                outline.Add(a + new Vector2(MathF.Cos(t), MathF.Sin(t)) * ra);
            }
            for (var i = 0; i < outline.Count; i++)
            {
                var next = outline[(i + 1) % outline.Count];
                drawList.AddLine(outline[i], next, colour, width);
                picker.Segment(outline[i], next, owner);
            }
        }

        foreach (var capsule in shapes.Capsules)
        {
            if (!Project(capsule.A, out var a) || !Project(capsule.B, out var b))
                continue;
            var (colour, width) = Style(capsule.Part, capsule.Lit);
            Capsule(a, b, Pixels(capsule.A, capsule.Radius), Pixels(capsule.B, capsule.Radius), colour, width,
                new PhysicsOverlayTarget(capsule.Part, Shape: capsule.Name));
            if (capsule.Lit)
                Label((a + b) / 2, PhysicsNavigation.ShapeDisplayName(current.File.Collision, capsule.Name, found.Character.Skeleton), colour);
        }
        foreach (var capsule in shapes.ChainCapsules)
        {
            if (!Project(capsule.A, out var a) || !Project(capsule.B, out var b))
                continue;
            var (colour, width) = Style(capsule.Part, capsule.Lit);
            Capsule(a, b, Pixels(capsule.A, capsule.Radius), Pixels(capsule.B, capsule.Radius), colour, width,
                new PhysicsOverlayTarget(capsule.Part, capsule.Simulator, capsule.Chain, Node: capsule.Node));
        }
        foreach (var sphere in shapes.Spheres)
        {
            if (!Project(sphere.Center, out var at))
                continue;
            var (colour, width) = Style(sphere.Part, sphere.Lit);
            var radius = Pixels(sphere.Center, sphere.Radius);
            drawList.AddCircle(at, radius, colour, 0, width);
            picker.Ring(at, radius, new PhysicsOverlayTarget(sphere.Part, Shape: sphere.Name));
            if (sphere.Lit)
                Label(at, PhysicsNavigation.ShapeDisplayName(current.File.Collision, sphere.Name, found.Character.Skeleton), colour);
        }
        foreach (var circle in shapes.Circles)
        {
            var (colour, width) = Style(circle.Part, circle.Lit);
            var owner = new PhysicsOverlayTarget(circle.Part, circle.Simulator, circle.Chain, Node: circle.Node);
            if (circle.Normal is not { } normal)
            {
                if (Project(circle.Center, out var at))
                {
                    var radius = Pixels(circle.Center, circle.Radius);
                    drawList.AddCircle(at, radius, colour, 0, width);
                    picker.Disc(at, radius, owner);
                }
                continue;
            }
            var (u, v) = PhysicsOverlayModel.Basis(normal);
            Vector2? first = null, previous = null;
            for (var i = 0; i < RingPoints; i++)
            {
                var t = i * MathF.PI * 2 / RingPoints;
                if (!Project(circle.Center + (u * MathF.Cos(t) + v * MathF.Sin(t)) * circle.Radius, out var point))
                {
                    previous = null;
                    continue;
                }
                if (previous is { } last)
                {
                    drawList.AddLine(last, point, colour, width);
                    picker.Segment(last, point, owner);
                }
                first ??= point;
                previous = point;
            }
            if (first is { } start && previous is { } end)
            {
                drawList.AddLine(end, start, colour, width);
                picker.Segment(end, start, owner);
            }
        }
        foreach (var mark in shapes.Marks)
        {
            if (!Project(mark.At, out var at))
                continue;
            var (colour, _) = Style(mark.Part, mark.Lit);
            var radius = Theme.Scaled(mark.Lit ? 4 : 3);
            drawList.AddCircleFilled(at, radius + Theme.Scaled(1.5f), shadow);
            drawList.AddCircleFilled(at, radius, colour);
            var handle = mark.Part == PhysicsOverlayPart.Spring && !shapeFocus && mark.Link is { } spring && spring.Simulator >= 0 &&
                         spring.Simulator < current.File.Simulators.Count && spring.Index < current.File.Simulators[spring.Simulator].Attracts.Count &&
                         ReferenceEquals(current.File.Simulators[spring.Simulator].Attracts[spring.Index], PhysicsKnobs.MainSpring(current.File.Simulators[spring.Simulator], mark.Chain));
            picker.Point(at, new PhysicsOverlayTarget(mark.Part, mark.Simulator, mark.Chain, Handle: handle, Node: mark.Node, Link: mark.Link));
            if (mark.Lit && mark.Label is { } text)
                Label(at, text, colour);
        }

        // A spring's dot being dragged keeps the mouse until it's let go; the camera doesn't turn meanwhile.
        if (springDrag is { } drag)
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
            overlayPick = new PhysicsOverlayTarget(PhysicsOverlayPart.Spring, drag.Simulator, drag.Chain, Handle: true);
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || shapeFocus)
            {
                springDrag = null;
                if (drag.Moved)
                    Edited(current);
                return;
            }
            var turn = Quaternion.Inverse(Quaternion.Normalize(overlayPose.Rotation));
            var up = Vector3.Normalize(new Vector3(camera.View.M12, camera.View.M22, camera.View.M32));
            if (PhysicsOverlayDrag.Move(drag.Anchor, ImGui.GetMousePos() - drag.Mouse, point => Project(point, out var screen) ? screen : null,
                    Vector3.Transform(right, turn), Vector3.Transform(up, turn)) is { } move && (drag.Moved || move.LengthSquared() > 1e-10f))
            {
                if (!drag.Moved)
                {
                    current.Checkpoint("Move the spring");
                    springDrag = drag with { Moved = true };
                }
                MoveSpring(current, drag.Simulator, drag.Chain, drag.Anchor + move, found.Character.Skeleton);
            }
            if (PhysicsOverlayText.Describe(current.File, overlayPick.Value, found.Character.Skeleton, false) is { Length: > 0 } dragging)
                ImGui.SetTooltip(dragging);
            return;
        }

        // The part under the mouse takes it from the game: its name and value in a tooltip, and a click selects it.
        if (!MouseOnCharacter() || picker.Hit is not { } hit)
            return;
        overlayPick = hit;
        ImGui.SetNextFrameWantCaptureMouse(true);
        if (PhysicsOverlayText.Describe(current.File, hit, found.Character.Skeleton, shapeFocus) is { Length: > 0 } tooltip)
            ImGui.SetTooltip(tooltip);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Pick(hit);
            if (hit.Handle && PhysicsKnobs.MainSpring(current.File.Simulators[hit.Simulator], hit.Chain) is { } spring &&
                Frame(spring.Bone.Text)?.Place(spring.Offset) is { } anchor)
                springDrag = (hit.Simulator, hit.Chain, ImGui.GetMousePos(), anchor, false);
        }

        void Label(Vector2 at, string text, uint colour)
        {
            var offset = new Vector2(Theme.Scaled(8), -ImGui.GetTextLineHeight() / 2);
            drawList.AddText(at + offset + new Vector2(1, 1), shadow, text);
            drawList.AddText(at + offset, colour, text);
        }
    }

    /// <summary>
    /// Puts a chain's spring where it's dragged to (model space, as drawn now), and the mirror chain's
    /// spring at the mirrored place when Mirror L/R is on.
    /// </summary>
    private void MoveSpring(PhysicsDocument current, int s, int c, Vector3 anchor, PhysicsSkeleton skeleton)
    {
        var file = current.File;
        if (s < 0 || s >= file.Simulators.Count || PhysicsKnobs.MainSpring(file.Simulators[s], c) is not { } spring || Frame(spring.Bone.Text) is not { } frame)
            return;
        spring.Offset = frame.OffsetTo(anchor);
        var active = PhysicsNavigation.Targets(file, focus, bothSides);
        if (active.Contains((s, c)) && PhysicsKnobs.SpringPlace(file.Simulators[s], spring, skeleton) is { } place)
            foreach (var (os, oc) in active)
                if ((os, oc) != (s, c) && PhysicsKnobs.MainSpring(file.Simulators[os], oc) is { } other)
                    PhysicsKnobs.SetSpringPlace(file.Simulators[os], other, skeleton, place);
        current.Changed();
    }

    /// <summary> Every chain in the file, for when a collision shape is focused and chains are context. </summary>
    private static List<(int Simulator, int Chain)> AllChains(PhybFile file)
    {
        var all = new List<(int, int)>();
        for (var s = 0; s < file.Simulators.Count; s++)
            for (var c = 0; c < file.Simulators[s].Chains.Count; c++)
                if (!file.Simulators[s].Excluded && file.Simulators[s].Chains[c].Nodes.Count >= 2)
                    all.Add((s, c));
        return all;
    }

    /// <summary> A bone's place in the shown character's model space where physics has it (before Customize+); null for a bone it lacks. </summary>
    private PhysicsFrame? Frame(string bone) => overlayFrames.TryGetValue(bone, out var frame) ? frame : null;

    /// <summary> A part's colour and line width: lit parts are bright and thick, dim shapes faint. </summary>
    private static (uint Colour, float Width) Style(PhysicsOverlayPart part, bool lit)
    {
        var colour = part switch
        {
            PhysicsOverlayPart.Chain or PhysicsOverlayPart.Tip => Theme.Accent,
            PhysicsOverlayPart.Cone => Theme.Info,
            PhysicsOverlayPart.Spring => Theme.Warning,
            PhysicsOverlayPart.Link => Theme.Link,
            PhysicsOverlayPart.Shape => Theme.Success,
            PhysicsOverlayPart.OtherArea => Theme.Hint,
            _ => Theme.Inactive,
        };
        var alpha = lit ? 1f : part is PhysicsOverlayPart.OtherShape or PhysicsOverlayPart.OtherArea ? .45f : .72f;
        return (ImGui.GetColorU32(Theme.WithAlpha(colour, alpha)), Theme.Scaled(lit ? 2.5f : 1.5f));
    }
}
