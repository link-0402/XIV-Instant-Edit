using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// Focused inspector views for a single Point (Settings, Collisions, Links; or Root swing cone)
/// and for a single Collision Shape (Geometry and colliding points). Chain-wide settings stay on
/// the Chain view with a one-click jump instead of duplicating sliders here.
/// </summary>
internal sealed partial class PhysicsWindow
{
    private bool pointTiltOpen;

    // ---- Point ----

    private List<(int Simulator, int Chain)> PointChainTargets(PhybFile file, PhysicsPoint point)
        => PhysicsNavigation.Targets(file, PhysicsFocus.ForPoint(point), bothSides);

    /// <summary> Writes a point's value, and with Mirror L/R its twin's; the document is marked changed. </summary>
    private void SetPoint(PhysicsDocument current, PhysicsPoint point, Action<PhybNode> set)
    {
        var file = current.File;
        if (!PhysicsLinks.Exists(file, point))
            return;
        set(file.Simulators[point.Simulator].Chains[point.Chain].Nodes[point.Node]);
        if (bothSides && PhysicsLinks.Twin(file, point) is { } twin)
            set(file.Simulators[twin.Simulator].Chains[twin.Chain].Nodes[twin.Node]);
        current.Changed();
    }

    /// <summary> Runs <paramref name="act"/> on a link and, with Mirror L/R, on its twin (found before anything changes). </summary>
    private void ForLink(PhybFile file, PhysicsLink link, Action<PhysicsLink> act)
    {
        var twin = bothSides ? PhysicsLinkEdits.TwinLink(file, link) : null;
        act(link);
        if (twin is { } other)
            act(other);
    }

    private void PointSlider(PhysicsDocument current, PhysicsPoint point, string label, string tip, float value, float min, float max, string format,
        ImGuiSliderFlags flags, PhysicsOverlayPart part, Action<PhybNode, float> set)
    {
        if (Slider(current, label, tip, ref value, min, max, format, flags, part: part))
            SetPoint(current, point, node => set(node, value));
        Lights(part, point: point);
    }

    private void DrawPointTabBody(PhysicsDocument current, PhysicsPoint point)
    {
        using var id = ImRaii.PushId("inspector");
        if (point.Node == 0)
        {
            DrawRootView(current, point);
            return;
        }
        switch (pointTab)
        {
            case PointTabSettings:
                DrawPointSettingsTab(current, point);
                break;
            case PointTabCollisions:
                DrawPointCollisionsTab(current, point);
                break;
            case PointTabLinks:
                DrawPointLinksTab(current, point);
                break;
        }
    }

    private void DrawRootView(PhysicsDocument current, PhysicsPoint point)
    {
        var file = current.File;
        var sim = file.Simulators[point.Simulator];
        var chain = sim.Chains[point.Chain];
        var node = chain.Nodes[0];
        var links = PhysicsLinks.For(file, point);
        var skeleton = target?.Character.Skeleton;

        Lu.Banner("##root-note", LinkUi.Severity.Info, "Root point is placed by the animation. Only swing cone settings apply here.");
        ImGui.Spacing();

        SectionDot("Swing cone", Theme.Info, PhysicsOverlayPart.Cone, "Limits how far this bone swings from rest");
        PointSlider(current, point, "Swing limit", "The furthest the bone swings from the cone's centre.",
            PhysicsTemplates.Degrees(node.ConeMaxAngle), 0, 180, "%.0f°",
            ImGuiSliderFlags.None, PhysicsOverlayPart.Cone, (n, value) => n.ConeMaxAngle = PhysicsTemplates.Radians(value));
        DrawConeCentre(current, PointChainTargets(file, point), ref pointTiltOpen, point);

        if (links.Links.Count > 0)
        {
            ImGui.Spacing();
            DrawPointLinksList(current, point, links, skeleton);
        }

        DrawJumpToChainFooter(file, point);
    }

    private void DrawPointSettingsTab(PhysicsDocument current, PhysicsPoint point)
    {
        var file = current.File;
        var chain = file.Simulators[point.Simulator].Chains[point.Chain];
        var node = chain.Nodes[point.Node];
        var tip = point.Node == PhysicsKnobs.TipIndex(chain);

        SectionDot("This point", Theme.Accent, PhysicsOverlayPart.Tip, "Changes only this point (and its mirror when Mirror L/R is on)");
        PointSlider(current, point, "Ball size", "Radius of this point's collision ball.",
            node.Radius * 100, 0, 50, "%.1f cm", ImGuiSliderFlags.None,
            PhysicsOverlayPart.Tip, (n, value) => n.Radius = value / 100);
        PointSlider(current, point, "Weight", "How hard gravity pulls this point.",
            node.GravityScale, 0, 5, "%.2f", ImGuiSliderFlags.None,
            PhysicsOverlayPart.Chain, (n, value) => n.GravityScale = value);
        PointSlider(current, point, "Follow pose", "How strongly the animation pulls this point back. Higher is stiffer.",
            node.AttractByAnimation, 0, 1, "%.3f",
            ImGuiSliderFlags.Logarithmic, PhysicsOverlayPart.Chain, (n, value) => n.AttractByAnimation = value);
        PointSlider(current, point, "Wind", "How much wind moves this point.",
            node.WindScale, 0, 0.2f, "%.4f", ImGuiSliderFlags.Logarithmic,
            PhysicsOverlayPart.Chain, (n, value) => n.WindScale = value);
        PointSlider(current, point, "Swing limit", "How far this point can swing.",
            PhysicsTemplates.Degrees(node.ConeMaxAngle), 0, 180, "%.0f°", ImGuiSliderFlags.None,
            PhysicsOverlayPart.Cone, (n, value) => n.ConeMaxAngle = PhysicsTemplates.Radians(value));

        if (tip)
        {
            ImGui.Spacing();
            SectionDot("Tip position", Theme.Accent, PhysicsOverlayPart.Tip, "Offset of the tip from the last bone");
            DrawTipPlace(current, PointChainTargets(file, point), point);
        }

        DrawJumpToChainFooter(file, point);
    }

    private void DrawJumpToChainFooter(PhybFile file, PhysicsPoint point)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        var chainLabel = PhysicsNavigation.ChainLabels(file.Simulators[point.Simulator])[point.Chain];
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, $"Chain-wide settings (Settle, Speed limit, Friction, Point shape) are on {chainLabel}.");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton($"Edit {chainLabel}##jump-chain"))
            SetFocus(PhysicsFocus.ForChain(point.Simulator, point.Chain), scrollOutline: true);
    }

    private void DrawPointCollisionsTab(PhysicsDocument current, PhysicsPoint point)
    {
        var file = current.File;
        var links = PhysicsLinks.For(file, point);
        var skeleton = target?.Character.Skeleton;
        var names = file.Collision.Names.Select(name => name.Text).Distinct(StringComparer.Ordinal).ToList();

        SectionDot("Shapes this point bumps into", Theme.Success, PhysicsOverlayPart.Shape,
            bothSides && links.Twin != null ? "Applies to this point and its L/R mirror" : "Applies to this point only");

        if (names.Count == 0)
        {
            Lu.HintWrapped("This file has no collision shapes yet.");
            if (ImGui.SmallButton("+ Create a collision shape"))
                openNewShape = true;
            return;
        }

        var displayNames = PhysicsNavigation.ShapeDisplayNames(file.Collision, names, skeleton);
        var btn = ImGui.GetFrameHeight();
        var rightX = ImGui.GetWindowContentRegionMax().X;

        foreach (var name in names)
        {
            using var row = ImRaii.PushId($"bump-{name}");
            var on = links.Shapes.Contains(name);
            var display = displayNames[name];
            if (Lu.Checkbox($"{display}##tick", ref on))
            {
                var twin = bothSides ? links.Twin : null;
                var twinName = PhysicsNavigation.MirrorShape(file.Collision, name) is { } mirror && names.Contains(mirror) ? mirror : name;
                if (on && (!PhysicsCollisions.CanAddPoint(file, point, name) || twin is { } t && !PhysicsCollisions.CanAddPoint(file, t, twinName)))
                    Say(FeedbackSeverity.Warning, $"A chain can collide with up to {PhysicsCollisions.MaxShapes} shapes.");
                else
                    Change(current, () =>
                    {
                        if (on)
                        {
                            PhysicsCollisions.AddPoint(file, point, name);
                            if (twin is { } other)
                                PhysicsCollisions.AddPoint(file, other, twinName);
                        }
                        else
                        {
                            PhysicsCollisions.RemovePoint(file, point, name);
                            if (twin is { } other)
                                PhysicsCollisions.RemovePoint(file, other, twinName);
                        }
                    }, on ? $"Bump into {display}" : $"Stop bumping into {display}");
            }
            Lights(PhysicsOverlayPart.Shape, name);
            Tip($"{display} ({name})");
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), rightX - btn));
            if (Lu.GhostIconButton("##go-shape", FontAwesomeIcon.ArrowRight, $"Inspect {display}", size: new Vector2(btn)))
                SetFocus(PhysicsFocus.ForShape(name), scrollOutline: true);
            Lights(PhysicsOverlayPart.Shape, name);
        }
    }

    private void DrawPointLinksTab(PhysicsDocument current, PhysicsPoint point)
    {
        var file = current.File;
        var simulator = file.Simulators[point.Simulator];
        var links = PhysicsLinks.For(file, point);
        var skeleton = target?.Character.Skeleton;

        if (links.Links.Count == 0)
            Lu.HintWrapped("No springs, ties, connectors or pins attached to this point yet.");
        else
            DrawPointLinksList(current, point, links, skeleton);

        // Add a tie to another moving point in the same area
        var candidates = new List<PhysicsPoint>();
        for (var c = 0; c < simulator.Chains.Count; c++)
            for (var n = 1; n < simulator.Chains[c].Nodes.Count; n++)
            {
                var other = new PhysicsPoint(point.Simulator, c, n);
                if (other != point && !links.Links.Any(link => link.Kind == PhysicsLinkKind.Tie && PhysicsLinks.Ends(file, link).Contains(other)))
                    candidates.Add(other);
            }
        if (candidates.Count == 0)
            return;

        ImGui.Spacing();
        SectionDot("Add tie", Theme.Link, PhysicsOverlayPart.Link, "Tie this point to another point in the same area");
        var chainLabels = PhysicsNavigation.ChainLabels(simulator);
        Tours.TourTargets.MarkNext(Tours.TourTargetIds.PhysicsAddTie, Theme.Scaled(280));
        ImGui.SetNextItemWidth(Theme.Scaled(280));
        using var combo = ImRaii.Combo("##add-tie", "Pick a point to tie to");
        Tip("Ties this point to another so they move together.");
        if (!combo.Success)
            return;
        foreach (var other in candidates)
        {
            var otherChain = simulator.Chains[other.Chain];
            var label = $"{chainLabels[other.Chain]}, {PhysicsNavigation.PointLabel(otherChain, other.Node)}";
            if (ImGui.Selectable($"{label}##tie-{other.Chain}-{other.Node}"))
            {
                Change(current, () => PhysicsLinkEdits.AddTie(file, point, other, bothSides), "Add a tie");
                break;
            }
        }
    }

    private void DrawPointLinksList(PhysicsDocument current, PhysicsPoint point, PhysicsPointLinks links, PhysicsSkeleton? skeleton)
    {
        var file = current.File;
        var simulator = file.Simulators[point.Simulator];
        PhysicsLinkKind? shown = null;
        foreach (var link in links.Links)
        {
            if (shown != link.Kind)
            {
                if (shown != null)
                    ImGui.Spacing();
                shown = link.Kind;
                SectionDot(link.Kind switch
                {
                    PhysicsLinkKind.Spring => "Springs",
                    PhysicsLinkKind.Tie => "Ties",
                    PhysicsLinkKind.Connector => "Connectors",
                    PhysicsLinkKind.Pin => "Pins",
                    _ => "Alignments",
                }, link.Kind == PhysicsLinkKind.Spring ? Theme.Warning : Theme.Link,
                    link.Kind == PhysicsLinkKind.Spring ? PhysicsOverlayPart.Spring : PhysicsOverlayPart.Link);
            }
            using var row = ImRaii.PushId($"{link.Kind}-{link.Index}");
            if (scrollToSelection && focus.Row == link)
                ImGui.SetScrollHereY(0.3f);
            if (DrawLink(current, point, link, simulator, skeleton))
                return;
        }
    }

    /// <summary> One link's row: its name (the other end of a tie or connector opens that point), remove, and its values. True when it was removed. </summary>
    private bool DrawLink(PhysicsDocument current, PhysicsPoint point, PhysicsLink link, PhybSimulator simulator, PhysicsSkeleton? skeleton)
    {
        var file = current.File;
        var chainLabels = PhysicsNavigation.ChainLabels(simulator);
        var framed = focus.Row == link && Flashing;
        var ends = PhysicsLinks.Ends(file, link);
        var other = ends.Count == 2 ? ends[0] == point ? ends[1] : ends[0] : (PhysicsPoint?)null;
        var title = link.Kind switch
        {
            PhysicsLinkKind.Spring => skeleton != null ? PhysicsKnobs.SpringName(simulator, simulator.Attracts[link.Index], skeleton) : "Spring",
            PhysicsLinkKind.Pin => $"Pinned to {PhysicsNavigation.BonePlainName(simulator.Pins[link.Index].Bone.Text)}",
            PhysicsLinkKind.PostAlignment => $"Aligned to {PhysicsNavigation.ShapeDisplayName(file.Collision, simulator.PostAlignments[link.Index].CollisionName.Text, skeleton)}",
            _ => other is { } end ? $"To {chainLabels[end.Chain]}, {PhysicsNavigation.PointLabel(simulator.Chains[end.Chain], end.Node)}" : "",
        };
        var part = link.Kind == PhysicsLinkKind.Spring ? PhysicsOverlayPart.Spring : PhysicsOverlayPart.Link;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(framed ? Theme.Link : other != null ? Theme.Info : Theme.Text, title);
        Lights(part, point: point, link: link);
        if (other is { } target2 && ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            Tip("Click to jump to the other end of this link.");
            if (ImGui.IsItemClicked())
                SetFocus(PhysicsFocus.ForPoint(target2, link), scrollOutline: true, scrollInspector: true, openLinksTab: true);
        }
        else if (link.Kind == PhysicsLinkKind.Pin)
            Tip(simulator.Pins[link.Index].Bone.Text);
        var button = ImGui.GetFrameHeight();
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - button));
        if (Lu.GhostIconButton("##remove", FontAwesomeIcon.Times, "Remove", size: new Vector2(button)))
        {
            Change(current, () => PhysicsLinkEdits.Remove(file, link, bothSides), link.Kind switch
            {
                PhysicsLinkKind.Spring => "Remove a spring",
                PhysicsLinkKind.Tie => "Remove a tie",
                PhysicsLinkKind.Connector => "Remove a connector",
                PhysicsLinkKind.Pin => "Remove a pin",
                _ => "Remove an alignment",
            });
            return true;
        }

        switch (link.Kind)
        {
            case PhysicsLinkKind.Spring:
            {
                var attract = simulator.Attracts[link.Index];
                var stiffness = attract.Stiffness;
                if (Slider(current, "Strength", "How hard it pulls. Negative pushes away.", ref stiffness, -0.2f, 0.2f, "%.4f", ImGuiSliderFlags.Logarithmic, part: part))
                {
                    ForLink(file, link, l => file.Simulators[l.Simulator].Attracts[l.Index].Stiffness = stiffness);
                    current.Changed();
                }
                Lights(part, point: point, link: link);
                if (skeleton == null)
                    break;
                if (PhysicsKnobs.CanAimAtRest(simulator, attract, skeleton))
                {
                    ImGui.SameLine(0, Theme.Gap);
                    if (ImGui.SmallButton("Aim at rest"))
                        Change(current, () => ForLink(file, link, l =>
                        {
                            var owner = file.Simulators[l.Simulator];
                            if (PhysicsKnobs.CanAimAtRest(owner, owner.Attracts[l.Index], skeleton))
                                PhysicsKnobs.AimAtRest(owner, owner.Attracts[l.Index], skeleton);
                        }), "Aim at rest");
                    Tip("Aims the spring at the point's rest position, keeping its strength.");
                }
                SpringPlaceField(current, simulator, attract, skeleton, attract.Stiffness < 0 ? "Pushes away" : "Pulls toward", "##place",
                    "Where it pulls the point, in cm from rest (Out, Up, Forward).",
                    place =>
                    {
                        ForLink(file, link, l => PhysicsKnobs.SetSpringPlace(file.Simulators[l.Simulator], file.Simulators[l.Simulator].Attracts[l.Index], skeleton, place));
                        current.Changed();
                    }, point, link);
                break;
            }
            case PhysicsLinkKind.Tie:
            {
                var tie = simulator.Springs[link.Index];
                var stretch = tie.StretchStiffness;
                if (Slider(current, "Stretch", "How hard it pulls the two points back together.", ref stretch, 0, 10, "%.2f", ImGuiSliderFlags.Logarithmic, part: part))
                {
                    PhysicsLinkEdits.SetTie(file, link, stretch, null, bothSides);
                    current.Changed();
                }
                Lights(part, point: point, link: link);
                var compress = tie.CompressStiffness;
                if (Slider(current, "Compress", "How hard it pushes them apart when they're closer than at rest.", ref compress, 0, 10, "%.2f", ImGuiSliderFlags.Logarithmic,
                        part: part))
                {
                    PhysicsLinkEdits.SetTie(file, link, null, compress, bothSides);
                    current.Changed();
                }
                Lights(part, point: point, link: link);
                break;
            }
            case PhysicsLinkKind.Connector:
            {
                var connector = simulator.Connectors[link.Index];
                void Value(string label, string tip, float value, float min, float max, string format, Action<PhybConnector, float> set)
                {
                    if (Slider(current, label, tip, ref value, min, max, format, part: part))
                    {
                        ForLink(file, link, l => set(file.Simulators[l.Simulator].Connectors[l.Index], value));
                        current.Changed();
                    }
                    Lights(part, point: point, link: link);
                }
                Value("Size", "Collision radius of the line between the two points.", connector.CollisionRadius * 100, 0, 20, "%.1f cm", (c, v) => c.CollisionRadius = v / 100);
                Value("Slide", "Slows the connector while sliding along a shape.", connector.Friction, 0, 1, "%.3f", (c, v) => c.Friction = v);
                Value("Bounce loss", "Speed lost on impact with a shape.", connector.Dampening, 0, 1, "%.3f", (c, v) => c.Dampening = v);
                Value("Push out", "How far a shape pushes the connector out.", connector.Repulsion, 0, 1, "%.3f", (c, v) => c.Repulsion = v);
                break;
            }
            case PhysicsLinkKind.Pin:
            {
                var pin = simulator.Pins[link.Index];
                LabeledVec3(current, "Offset", "##pin-offset", "X", "Y", "Z", "Offset from the pinned bone in cm.",
                    pin.Offset * 100, 0.05f, -200, 200, "%.1f cm",
                    value => pin.Offset = value / 100, part, point, link);
                break;
            }
        }
        return false;
    }

    // ---- Collision Shape view ----

    private void DrawShapeView(PhysicsDocument current, string name)
    {
        using var id = ImRaii.PushId("inspector");
        var file = current.File;
        var collision = file.Collision;
        var skeleton = target?.Character.Skeleton;
        var capsule = collision.Capsules.FirstOrDefault(shape => shape.Name.Text == name);
        var sphere = collision.Spheres.FirstOrDefault(shape => shape.Name.Text == name);

        SectionDot("Geometry", Theme.Success, PhysicsOverlayPart.Shape, "Sizes and offsets in cm, relative to each bone");

        if (capsule != null)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Label, "Attached bones");
            ImGui.SameLine(LabelWidth);
            ImGui.TextColored(Theme.Text, $"{PhysicsNavigation.BonePlainName(capsule.StartBone.Text)} to {PhysicsNavigation.BonePlainName(capsule.EndBone.Text)}");
            Tip($"{capsule.StartBone.Text} to {capsule.EndBone.Text}");

            ShapeDrag(current, "Radius", capsule.Radius * 100, 0.05f, 0, 100, "%.1f cm", value => capsule.Radius = value / 100, name);
            LabeledVec3(current, "Start offset", "##start", "X", "Y", "Z",
                $"Offset from {capsule.StartBone.Text} in cm.",
                capsule.StartOffset * 100, 0.05f, -200, 200, "%.1f cm",
                value => capsule.StartOffset = value / 100, PhysicsOverlayPart.Shape, shape: name);
            LabeledVec3(current, "End offset", "##end", "X", "Y", "Z",
                $"Offset from {capsule.EndBone.Text} in cm.",
                capsule.EndOffset * 100, 0.05f, -200, 200, "%.1f cm",
                value => capsule.EndOffset = value / 100, PhysicsOverlayPart.Shape, shape: name);
        }
        else if (sphere != null)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Label, "Attached bone");
            ImGui.SameLine(LabelWidth);
            ImGui.TextColored(Theme.Text, PhysicsNavigation.BonePlainName(sphere.Bone.Text));
            Tip(sphere.Bone.Text);

            ShapeDrag(current, "Radius", sphere.Thickness * 100, 0.05f, 0, 100, "%.1f cm", value => sphere.Thickness = value / 100, name);
            LabeledVec3(current, "Offset", "##place", "X", "Y", "Z",
                $"Offset from {sphere.Bone.Text} in cm.",
                sphere.Offset * 100, 0.05f, -200, 200, "%.1f cm",
                value => sphere.Offset = value / 100, PhysicsOverlayPart.Shape, shape: name);
        }
        else
            Lu.Hint("This shape type (plane or ellipsoid) is kept as-is.");

        if (PhysicsNavigation.MirrorShape(collision, name) is { } mirrorName)
        {
            var mirrorLabel = PhysicsNavigation.ShapeDisplayName(collision, mirrorName, skeleton);
            ImGui.Spacing();
            if (ImGui.SmallButton($"Go to {mirrorLabel} (other side)##jump-mirror-shape"))
                SetFocus(PhysicsFocus.ForShape(mirrorName), scrollOutline: true);
            Lights(PhysicsOverlayPart.Shape, mirrorName);
        }

        ImGui.Spacing();
        var bumping = PhysicsLinks.Bumping(file, name);
        var section = ImGui.GetCursorScreenPos();
        SectionDot("Points that bump into it", Theme.Accent, null,
            bumping.Count == 0 ? "None" : $"{bumping.Count} chain{(bumping.Count == 1 ? "" : "s")}");
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.PhysicsBumping, section, new Vector2(section.X + ImGui.GetContentRegionAvail().X, ImGui.GetCursorScreenPos().Y));
        if (bumping.Count == 0)
        {
            Lu.HintWrapped("No active points collide with this shape. Select an area or point and tick this shape under Collisions.");
            return;
        }
        var areaLabels = PhysicsAreas.Labels(file);
        foreach (var (s, c, nodes) in bumping)
        {
            var sim = file.Simulators[s];
            var chain = sim.Chains[c];
            var chainLabel = PhysicsNavigation.ChainLabels(sim)[c];
            var owner = $"{areaLabels[s]} > {chainLabel}";
            var reference = sim.Collisions.Concat(chain.Collisions).FirstOrDefault(r => r.Name.Text == name);
            foreach (var run in Runs(nodes))
            {
                using var rowId = ImRaii.PushId($"bumping-{s}-{c}-{run[0]}");
                var text = run.Count == 1 ? PhysicsNavigation.PointLabel(chain, run[0])
                    : $"{PhysicsNavigation.PointLabel(chain, run[0])} to {PhysicsNavigation.PointLabel(chain, run[^1])}";
                ImGui.TextColored(Theme.Info, $"{owner}: {text}");
                Lights(PhysicsOverlayPart.Tip, point: new PhysicsPoint(s, c, run[0]));
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    Tip("Click to inspect this point.");
                    if (ImGui.IsItemClicked())
                        SetFocus(PhysicsFocus.ForPoint(new PhysicsPoint(s, c, run[0])), scrollOutline: true);
                }
                if (reference != null)
                {
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextColored(Theme.Muted, TypeLabel(reference.Type));
                }
            }
        }
    }

    private void ShapeDrag(PhysicsDocument current, string label, float value, float speed, float min, float max, string format, Action<float> set, string shapeName)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, label);
        Lights(PhysicsOverlayPart.Shape, shapeName);
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Theme.Scaled(150));
        var changed = ImGui.DragFloat($"##{label}", ref value, speed, min, max, format);
        if (label == "Radius")
            Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsRadius);
        if (ImGui.IsItemActivated())
            current.Checkpoint();
        if (changed)
        {
            set(value);
            current.Changed();
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            Edited(current);
        Lights(PhysicsOverlayPart.Shape, shapeName);
    }

    /// <summary> Runs of consecutive point indices: [1, 2, 3, 5] is [1, 2, 3] and [5]. </summary>
    private static List<List<int>> Runs(IReadOnlyList<int> nodes)
    {
        var runs = new List<List<int>>();
        foreach (var node in nodes)
        {
            if (runs.Count > 0 && runs[^1][^1] == node - 1)
                runs[^1].Add(node);
            else
                runs.Add([node]);
        }
        return runs;
    }
}
