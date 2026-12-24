using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

internal sealed partial class PhysicsWindow
{
    private const string AddAreaPopup = "##physics-add-area";
    private const string ImportPopup = "##physics-import";
    private const int PointTabSettings = 0;
    private const int PointTabCollisions = 1;
    private const int PointTabLinks = 2;

    private static readonly string[] AreaTabs = ["Motion", "Collisions", "Points", "Area settings"];
    private static readonly string[] ChainTabs = ["Motion", "Collisions", "Points"];

    private float listWidth;
    private bool bothSides = true;
    private int areaTab;
    private int chainTab;
    private int pointTab;
    private readonly HashSet<int> expandedAreas = [];
    private readonly HashSet<(int Area, int Chain)> expandedChains = [];
    private bool scrollOutlineToFocus;
    private bool openAddArea;
    private bool openNewShape;
    private bool coneTiltOpen;
    private bool gravityOpen;

    // ---- Main workspace: Left Outline | Splitter | Right Focused Inspector ----

    private void DrawWorkspace(PhysicsDocument current, float height)
    {
        focus = PhysicsNavigation.Validate(current.File, focus);
        SyncSelectionFromFocus();
        // Again after the toolbar: its Undo and Redo change the file in this frame.
        ShowSimple(current);
        if (SimpleShown)
        {
            DrawSimple(current, height);
            return;
        }

        if (listWidth <= 0)
            listWidth = Theme.Scaled(260);
        using (var list = ImRaii.Child("##physics-areas", new Vector2(listWidth, height), true))
        {
            if (list.Success)
                DrawOutline(current);
        }
        ImGui.SameLine(0, 0);
        Lu.Splitter("##physics-split", ref listWidth, Theme.Scaled(190), Theme.Scaled(440), height);
        ImGui.SameLine(0, 0);
        using var right = ImRaii.Child("##physics-right", new Vector2(0, height), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (right.Success)
            DrawRightPane(current);
        scrollOutlineToFocus = false;
        scrollToSelection = false;
    }

    // ---- Left Outline (Areas > Chains > Points + Collision shapes) ----

    private void DrawOutline(PhysicsDocument current)
    {
        var file = current.File;
        var simulators = file.Simulators;
        var allIssues = Issues(current);
        var body = current.Slot == PhysicsSlot.Body;
        var skeleton = target?.Character.Skeleton;

        // Areas header + compact "+ Add" button
        var areasTop = ImGui.GetCursorScreenPos();
        DrawOutlineHeader("Areas", simulators.Count, "+ Add##open-add-area", "Add a physics area for your skeleton or import from a file", () => openAddArea = true,
            Tours.TourTargetIds.PhysicsAddArea);

        var outsideChest = allIssues.Where(issue => issue.Fix == PhysicsFix.ChestGroup).Select(issue => issue.Simulator).Distinct().ToList();
        if (body && outsideChest.Count > 1)
        {
            if (ImGui.SmallButton($"Move {outsideChest.Count} body areas to Chest group"))
                Change(current, () =>
                {
                    foreach (var index in outsideChest)
                        PhysicsValidation.Apply(current.File, PhysicsFix.ChestGroup, index);
                }, "Move body areas to Chest group");
            Tip($"{outsideChest.Count} body areas aren't in the chest group, so tops that turn off breast physics don't stop them.");
            ImGui.Spacing();
        }

        if (simulators.Count == 0)
            Lu.Hint("No physics areas yet.");

        var areaLabels = PhysicsAreas.Labels(file);
        var mirrorChain = focus.Kind == PhysicsFocusKind.Chain && bothSides
            ? PhysicsAreas.MirrorChain(file, focus.Area, focus.Chain)
            : null;
        var mirrorPoint = focus.Kind == PhysicsFocusKind.Point && bothSides && focus.Point is { } fp
            ? PhysicsLinks.Twin(file, fp)
            : null;

        for (var s = 0; s < simulators.Count; s++)
        {
            using var areaId = ImRaii.PushId($"area-{s}");
            var sim = simulators[s];
            var hasChains = sim.Chains.Count > 0;
            var expanded = hasChains && expandedAreas.Contains(s);
            var isSelected = focus.Kind == PhysicsFocusKind.Area && focus.Area == s;
            var hasSelectedDescendant = !expanded && focus.Kind is PhysicsFocusKind.Chain or PhysicsFocusKind.Point && focus.Area == s;
            var level = allIssues.Where(issue => issue.Simulator == s).Select(issue => (PhysicsIssueLevel?)issue.Level).Min();

            if (scrollOutlineToFocus && isSelected)
                ImGui.SetScrollHereY(0.35f);

            // Expand caret
            if (hasChains)
            {
                if (Lu.GhostIconButton("##exp", expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight,
                        expanded ? "Hide chains" : "Show chains", size: new Vector2(Theme.Scaled(18), ImGui.GetFrameHeight())))
                {
                    if (expanded)
                        expandedAreas.Remove(s);
                    else
                        expandedAreas.Add(s);
                }
                Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsExpand);
            }
            else
                ImGui.Dummy(new Vector2(Theme.Scaled(18), ImGui.GetFrameHeight()));

            ImGui.SameLine(0, Theme.Scaled(2));
            var on = !sim.Excluded;
            if (Lu.Checkbox("##on", ref on))
                Change(current, () => sim.Excluded = !on);
            Tip(on ? "Enabled. Untick to leave this area out of the file." : "Disabled and left out of the file. Tick to enable.");

            ImGui.SameLine(0, Theme.Scaled(4));
            var textCol = sim.Excluded ? Theme.Inactive : level == PhysicsIssueLevel.Error ? Theme.Error : Theme.Text;
            var clicked = DrawOutlineRow($"{areaLabels[s]}##area", isSelected, mirrored: false, textCol,
                badge: sim.Chains.Count.ToString(CultureInfo.InvariantCulture),
                warning: !sim.Excluded && level == PhysicsIssueLevel.Warning,
                error: !sim.Excluded && level == PhysicsIssueLevel.Error,
                descendantDot: hasSelectedDescendant);
            if (!isSelected)
                Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsArea);
            if (clicked)
                SetFocus(PhysicsFocus.ForArea(s));
            if (ImGui.IsItemHovered())
            {
                var info = PhysicsAreas.Classify(sim);
                var bones = string.Join(", ", info.Bones.Distinct().Take(8));
                var extra = info.Bones.Distinct().Count() > 8 ? " and more" : "";
                ImGui.SetTooltip($"{areaLabels[s]} ({sim.Chains.Count} chain{(sim.Chains.Count == 1 ? "" : "s")})\n" +
                                 $"Bones: {bones}{extra}\nTurns off with: {PhysicsGroups.Label(sim.Group)}");
            }

            if (!expanded)
                continue;

            var chainLabels = PhysicsNavigation.ChainLabels(sim);
            var indent1 = Theme.Scaled(18);
            var guideX1 = ImGui.GetCursorScreenPos().X + Theme.Scaled(8);
            var listStartY1 = ImGui.GetCursorScreenPos().Y;

            for (var c = 0; c < sim.Chains.Count; c++)
            {
                using var chainId = ImRaii.PushId($"chain-{c}");
                var chain = sim.Chains[c];
                var hasPoints = chain.Nodes.Count > 0;
                var chainExpanded = hasPoints && expandedChains.Contains((s, c));
                var chainSelected = focus.Kind == PhysicsFocusKind.Chain && focus.Area == s && focus.Chain == c;
                var chainMirrored = mirrorChain is { } mc && mc.Simulator == s && mc.Chain == c;
                var chainHasDescendant = !chainExpanded && focus.Kind == PhysicsFocusKind.Point && focus.Area == s && focus.Chain == c;

                if (scrollOutlineToFocus && chainSelected)
                    ImGui.SetScrollHereY(0.35f);

                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + indent1);
                if (hasPoints)
                {
                    if (Lu.GhostIconButton("##cexp", chainExpanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight,
                            chainExpanded ? "Hide points" : "Show points", size: new Vector2(Theme.Scaled(16), ImGui.GetFrameHeight())))
                    {
                        if (chainExpanded)
                            expandedChains.Remove((s, c));
                        else
                            expandedChains.Add((s, c));
                    }
                }
                else
                    ImGui.Dummy(new Vector2(Theme.Scaled(16), ImGui.GetFrameHeight()));

                ImGui.SameLine(0, Theme.Scaled(2));
                var chainCol = sim.Excluded ? Theme.Inactive : Theme.Text;
                if (DrawOutlineRow($"{chainLabels[c]}##chain", chainSelected, chainMirrored, chainCol,
                        badge: chainMirrored ? "L/R" : $"{chain.Nodes.Count} pt",
                        descendantDot: chainHasDescendant))
                    SetFocus(PhysicsFocus.ForChain(s, c));
                Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsChain);
                Lights(PhysicsOverlayPart.Chain, chain: (s, c));
                if (ImGui.IsItemHovered())
                {
                    var rootBone = chain.Nodes.Count > 0 ? chain.Nodes[0].Bone.Text : "";
                    var tip = rootBone.Length > 0 ? $"{chainLabels[c]} ({rootBone})" : chainLabels[c];
                    tip += $"\n{chain.Nodes.Count} point{(chain.Nodes.Count == 1 ? "" : "s")}";
                    if (chainMirrored)
                        tip += "\nMirrored with the selected chain (Mirror L/R is on)";
                    ImGui.SetTooltip(tip);
                }

                if (!chainExpanded)
                    continue;

                var indent2 = indent1 + Theme.Scaled(18);
                var guideX2 = ImGui.GetCursorScreenPos().X + indent1 + Theme.Scaled(7);
                var listStartY2 = ImGui.GetCursorScreenPos().Y;
                var tipIndex = PhysicsKnobs.TipIndex(chain);

                for (var n = 0; n < chain.Nodes.Count; n++)
                {
                    using var nodeId = ImRaii.PushId($"node-{n}");
                    var point = new PhysicsPoint(s, c, n);
                    var ptSelected = focus.Kind == PhysicsFocusKind.Point && focus.Point == point;
                    var ptMirrored = mirrorPoint is { } mp && mp == point;
                    var ptLabel = PhysicsNavigation.PointLabel(chain, n);
                    var links = PhysicsLinks.For(file, point);
                    var hasSpring = links.Links.Any(l => l.Kind == PhysicsLinkKind.Spring);
                    var hasLink = links.Links.Any(l => l.Kind != PhysicsLinkKind.Spring);

                    if (scrollOutlineToFocus && ptSelected)
                        ImGui.SetScrollHereY(0.35f);

                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + indent2);
                    var dotCol = sim.Excluded ? Theme.Inactive : n == 0 ? Theme.Info : n == tipIndex ? Theme.Accent : Theme.Muted;
                    var ptCol = sim.Excluded ? Theme.Inactive : n == 0 ? Theme.Muted : Theme.Text;
                    if (DrawOutlineRow($"{ptLabel}##pt", ptSelected, ptMirrored, ptCol,
                            leadingDot: dotCol,
                            badge: ptMirrored ? "L/R" : null,
                            springDot: hasSpring,
                            linkDot: hasLink))
                        SetFocus(PhysicsFocus.ForPoint(point));
                    Lights(n == 0 ? PhysicsOverlayPart.Cone : PhysicsOverlayPart.Tip, point: point);
                    if (ImGui.IsItemHovered())
                    {
                        var node = chain.Nodes[n];
                        var lines = new List<string> { node.Bone.IsEmpty ? ptLabel : $"{ptLabel} ({node.Bone.Text})" };
                        if (n == 0)
                            lines.Add("Root point (placed by animation)");
                        else
                            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Ball {node.Radius * 100:0.0} cm · Weight {node.GravityScale:0.00}"));
                        if (links.Links.Count > 0)
                            lines.Add($"{links.Links.Count} attached link{(links.Links.Count == 1 ? "" : "s")}");
                        if (ptMirrored)
                            lines.Add("Mirrored with the selected point (Mirror L/R is on)");
                        ImGui.SetTooltip(string.Join("\n", lines));
                    }
                }

                var listEndY2 = ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y;
                if (listEndY2 > listStartY2)
                    ImGui.GetWindowDrawList().AddLine(new Vector2(guideX2, listStartY2), new Vector2(guideX2, listEndY2), ImGui.GetColorU32(Theme.TreeLine), 1f);
            }

            var listEndY1 = ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y;
            if (listEndY1 > listStartY1)
                ImGui.GetWindowDrawList().AddLine(new Vector2(guideX1, listStartY1), new Vector2(guideX1, listEndY1), ImGui.GetColorU32(Theme.TreeLine), 1f);
        }

        Tours.TourTargets.MarkVisibleRect(Tours.TourTargetIds.PhysicsAreas, areasTop, new Vector2(areasTop.X + ImGui.GetContentRegionAvail().X, ImGui.GetCursorScreenPos().Y));

        // Collision shapes section
        ImGui.Spacing();
        var collision = file.Collision;
        var editableShapes = collision.Capsules.Select(c => (Name: c.Name.Text, Kind: "cap", Detail: $"{PhysicsNavigation.BonePlainName(c.StartBone.Text)} to {PhysicsNavigation.BonePlainName(c.EndBone.Text)}", Radius: c.Radius))
            .Concat(collision.Spheres.Select(s => (Name: s.Name.Text, Kind: "sph", Detail: $"on {PhysicsNavigation.BonePlainName(s.Bone.Text)}", Radius: s.Thickness)))
            .ToList();
        var displayNames = PhysicsNavigation.ShapeDisplayNames(collision, editableShapes.Select(s => s.Name).ToList(), skeleton);

        DrawOutlineHeader("Collision shapes", editableShapes.Count, "+ New##open-new-shape", "Create a new collision capsule or sphere", () => openNewShape = true,
            Tours.TourTargetIds.PhysicsNewShape);

        if (editableShapes.Count == 0)
            Lu.Hint("No collision shapes in this file.");

        for (var i = 0; i < editableShapes.Count; i++)
        {
            var shape = editableShapes[i];
            using var shapeId = ImRaii.PushId($"shape-{i}");
            var isSelected = focus.Kind == PhysicsFocusKind.Shape && string.Equals(focus.Shape, shape.Name, StringComparison.Ordinal);
            var users = PhysicsNavigation.ShapeUsers(file, shape.Name);
            var used = users.Count > 0;
            var label = displayNames[shape.Name];

            if (scrollOutlineToFocus && isSelected)
                ImGui.SetScrollHereY(0.35f);

            if (DrawOutlineRow($"{label}##shape", isSelected, mirrored: false, used ? Theme.Text : Theme.Muted,
                    leadingDot: used ? Theme.Success : Theme.Inactive,
                    badge: shape.Kind))
                SetFocus(PhysicsFocus.ForShape(shape.Name));
            Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsShape);
            Lights(PhysicsOverlayPart.Shape, shape.Name);
            if (ImGui.IsItemHovered())
            {
                var lines = new List<string>
                {
                    $"{label} ({shape.Name})",
                    string.Create(CultureInfo.InvariantCulture, $"{(shape.Kind == "cap" ? "Capsule" : "Sphere")}, radius {shape.Radius * 100:0.0} cm, {shape.Detail}"),
                    used ? $"Used by: {string.Join(", ", users)}" : "Unused",
                };
                ImGui.SetTooltip(string.Join("\n", lines));
            }
        }

        var otherCount = collision.Ellipsoids.Count + collision.NormalPlanes.Count + collision.ThreePointPlanes.Count;
        if (otherCount > 0)
        {
            ImGui.Spacing();
            Lu.HintWrapped($"{otherCount} other shape{(otherCount == 1 ? "" : "s")} (ellipsoids or planes) kept as-is.");
        }
    }

    private static string VisibleLabel(string text)
        => text.IndexOf("##", StringComparison.Ordinal) is var at and >= 0 ? text[..at] : text;

    private static void DrawOutlineHeader(string title, int count, string actionLabel, string actionTip, Action onAction, string tourTarget)
    {
        var buttonText = VisibleLabel(actionLabel);
        var buttonWidth = ImGui.CalcTextSize(buttonText).X + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, title);
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Hint, count.ToString(CultureInfo.InvariantCulture));
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - buttonWidth));
        if (ImGui.SmallButton(actionLabel))
            onAction();
        Tours.TourTargets.Mark(tourTarget);
        Tip(actionTip);
        ImGui.Separator();
    }

    /// <summary>
    /// One selectable row in the outline: crisp accent fill + 3px left accent bar when selected,
    /// subtle tint when mirrored, optional leading dot and right-aligned muted badge/indicators.
    /// </summary>
    private static bool DrawOutlineRow(string idLabel, bool isSelected, bool mirrored, Vector4 textColour,
        Vector4? leadingDot = null, string? badge = null, bool warning = false, bool error = false,
        bool descendantDot = false, bool springDot = false, bool linkDot = false)
    {
        var visible = VisibleLabel(idLabel);
        var height = ImGui.GetFrameHeight();
        var avail = Math.Max(Theme.Scaled(40), ImGui.GetContentRegionAvail().X);
        var clicked = ImGui.InvisibleButton(idLabel, new Vector2(avail, height));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = LinkUi.Theme.Current.Metrics.FrameRounding;
        var p = LinkUi.Theme.Current.Palette;

        if (isSelected)
        {
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(p.Selection), rounding);
            drawList.AddRectFilled(min, new Vector2(min.X + Theme.Scaled(3), max.Y), ImGui.GetColorU32(p.Accent), rounding, ImDrawFlags.RoundCornersLeft);
        }
        else if (mirrored)
        {
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(Theme.Accent with { W = hovered ? 0.16f : 0.10f }), rounding);
            drawList.AddRectFilled(min, new Vector2(min.X + Theme.Scaled(2), max.Y), ImGui.GetColorU32(Theme.Accent with { W = 0.55f }), rounding, ImDrawFlags.RoundCornersLeft);
        }
        else if (hovered)
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(p.FrameHovered), rounding);

        var midY = (min.Y + max.Y) / 2;
        var rightX = max.X - Theme.Scaled(6);

        // Right-side indicators
        if (error)
        {
            var g = "✕";
            var gw = ImGui.CalcTextSize(g).X;
            rightX -= gw;
            drawList.AddText(new Vector2(rightX, midY - ImGui.GetTextLineHeight() / 2), ImGui.GetColorU32(Theme.Error), g);
            rightX -= Theme.Scaled(4);
        }
        else if (warning)
        {
            var g = "⚠";
            var gw = ImGui.CalcTextSize(g).X;
            rightX -= gw;
            drawList.AddText(new Vector2(rightX, midY - ImGui.GetTextLineHeight() / 2), ImGui.GetColorU32(Theme.Warning), g);
            rightX -= Theme.Scaled(4);
        }
        if (badge is { Length: > 0 })
        {
            var bw = ImGui.CalcTextSize(badge).X;
            rightX -= bw;
            var badgeCol = mirrored ? Theme.Accent : isSelected ? p.SelectionText with { W = 0.75f } : Theme.Hint;
            drawList.AddText(new Vector2(rightX, midY - ImGui.GetTextLineHeight() / 2), ImGui.GetColorU32(badgeCol), badge);
            rightX -= Theme.Scaled(5);
        }
        if (linkDot)
        {
            rightX -= Theme.Scaled(4);
            drawList.AddCircleFilled(new Vector2(rightX, midY), Theme.Scaled(3), ImGui.GetColorU32(Theme.Link));
            rightX -= Theme.Scaled(5);
        }
        if (springDot)
        {
            rightX -= Theme.Scaled(4);
            drawList.AddCircleFilled(new Vector2(rightX, midY), Theme.Scaled(3), ImGui.GetColorU32(Theme.Warning));
            rightX -= Theme.Scaled(5);
        }
        if (descendantDot)
        {
            rightX -= Theme.Scaled(4);
            drawList.AddCircleFilled(new Vector2(rightX, midY), Theme.Scaled(3), ImGui.GetColorU32(Theme.Accent));
            rightX -= Theme.Scaled(5);
        }

        // Left dot + label, clipped before right indicators
        var leftX = min.X + Theme.Scaled(7);
        if (leadingDot is { } dot)
        {
            var r = Theme.Scaled(3.5f);
            drawList.AddCircleFilled(new Vector2(leftX + r, midY), r, ImGui.GetColorU32(dot));
            leftX += r * 2 + Theme.Scaled(6);
        }
        var labelCol = isSelected ? p.SelectionText : textColour;
        drawList.PushClipRect(new Vector2(leftX, min.Y), new Vector2(Math.Max(leftX, rightX), max.Y), true);
        drawList.AddText(new Vector2(leftX, midY - ImGui.GetTextLineHeight() / 2), ImGui.GetColorU32(labelCol), visible);
        drawList.PopClipRect();
        return clicked;
    }

    // ---- Add area & Import popups ----

    private void DrawAddAreaPopup(PhysicsDocument current)
    {
        if (openAddArea)
        {
            openAddArea = false;
            ImGui.OpenPopup(AddAreaPopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(280, 0), Theme.Scaled(440, 460));
        using var popup = ImRaii.Popup(AddAreaPopup);
        if (!popup.Success)
            return;

        ImGui.TextColored(Theme.Label, "Add a physics area");
        Lu.HintWrapped("Areas with bones on your skeleton that this file doesn't move yet.");
        ImGui.Spacing();

        var body = current.Slot == PhysicsSlot.Body;
        if (target is { } found)
        {
            var slot = current.Slot;
            var addable = PhysicsSlots.Addable(current.File, slot, found.Character.Skeleton, found.Character.PartialBones[(int)slot],
                PhysicsSlots.Elsewhere(found.Moved, slot));
            foreach (var kind in addable)
            {
                using var id = ImRaii.PushId(kind.Key);
                var label = kind.Skeleton == "Vanilla" ? kind.Label : $"{kind.Label} ({kind.Skeleton})";
                if (ImGui.Selectable($"+ {label}##add"))
                {
                    Change(current, () =>
                    {
                        if (current.AddArea(kind, found.Character.Skeleton) is { } index)
                            SetFocus(PhysicsFocus.ForArea(index), scrollOutline: true);
                    }, $"Add {label}");
                    ImGui.CloseCurrentPopup();
                }
                Tip($"New physics for {string.Join(", ", PhysicsTemplates.Bones(kind, found.Character.Skeleton).Select(bone => bone.Name))}, measured on your skeleton.");
            }
            var game = body ? service.GameFile(current.Race) : null;
            IReadOnlyList<int> fromGame = game is null ? [] : PhysicsTemplates.AddableFromGame(current.File, game);
            if (addable.Count == 0 && fromGame.Count == 0)
                Lu.Hint("No other areas to add to this file.");
            if (game is not null)
            {
                var gameLabels = PhysicsAreas.Labels(game);
                foreach (var index in fromGame)
                {
                    using var id = ImRaii.PushId($"game-{index}");
                    var label = gameLabels[index];
                    if (ImGui.Selectable($"+ {label} (game default)##add-game"))
                    {
                        var idx = index;
                        Change(current, () =>
                        {
                            var added = current.ImportArea(game, idx);
                            SetFocus(PhysicsFocus.ForArea(added), scrollOutline: true);
                        }, $"Add {label}");
                        Say(FeedbackSeverity.Info, $"Added {label.ToLowerInvariant()} (game default).");
                        ImGui.CloseCurrentPopup();
                    }
                    Tip($"The game's default physics for {string.Join(", ", PhysicsAreas.RootBones(game.Simulators[index]).Distinct())}, including its collision shapes.");
                }
            }
        }
        ImGui.Separator();
        using (ImRaii.Disabled(Busy))
        {
            if (ImGui.Selectable("Import from a .phyb file##import"))
            {
                OpenFileDialog();
                ImGui.CloseCurrentPopup();
            }
        }
        Tip("Copy an area from another physics file, such as the butt from one preset and the chest from another.");
    }

    private void DrawImportPopup(PhysicsDocument current)
    {
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(320, 0), Theme.Scaled(520, 480));
        using var popup = ImRaii.Popup(ImportPopup);
        if (!popup.Success)
            return;
        if (importFile is not { } file)
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        ImGui.TextColored(Theme.Label, $"Import from {importName}");
        if (file.Simulators.Count == 0)
            Lu.Hint("This file has no areas.");
        var moved = current.File.Simulators.Where(s => !s.Excluded).SelectMany(PhysicsAreas.RootBones).ToHashSet(StringComparer.Ordinal);
        var labels = PhysicsAreas.Labels(file);
        for (var i = 0; i < file.Simulators.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            var info = PhysicsAreas.Classify(file.Simulators[i]);
            var label = labels[i];
            var overlap = info.Bones.Any(moved.Contains);
            if (ImGui.Selectable($"{label}{(overlap ? "  (bones already moved)" : "")}##pick"))
            {
                var index = i;
                Change(current, () =>
                {
                    var added = current.ImportArea(file, index);
                    SetFocus(PhysicsFocus.ForArea(added), scrollOutline: true);
                }, $"Import {label} from {importName}");
                Say(FeedbackSeverity.Info, overlap
                    ? $"Imported {label}. Turn off your old area for these bones, or both will move them."
                    : $"Imported {label} from {importName}.");
                importFile = null;
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join(", ", info.Bones.Distinct().Take(12)));
        }
        ImGui.Spacing();
        if (ImGui.Button("Cancel##physics-import-cancel"))
        {
            importFile = null;
            ImGui.CloseCurrentPopup();
        }
    }

    // ---- Right Pane: Pinned Context Header + Focused Tabbed Editor ----

    private void DrawRightPane(PhysicsDocument current)
    {
        var file = current.File;
        var skeleton = target?.Character.Skeleton;

        if (focus.Kind == PhysicsFocusKind.None)
        {
            using var empty = ImRaii.Child("##physics-editor", Vector2.Zero, true);
            if (empty.Success)
                Lu.EmptyState(FontAwesomeIcon.HandPointer, "Pick an item from the outline", "Or click + Add to create a physics area for your skeleton.");
            return;
        }

        var scope = PhysicsNavigation.DescribeScope(file, focus, bothSides, skeleton);

        // Pinned context header (never scrolls away)
        if (!DrawContextHeader(current, scope))
            return;

        // Pinned issues / disabled banners for the active area
        if (focus.Kind is PhysicsFocusKind.Area or PhysicsFocusKind.Chain or PhysicsFocusKind.Point && focus.Area >= 0 && focus.Area < file.Simulators.Count)
        {
            var sim = file.Simulators[focus.Area];
            if (sim.Excluded)
            {
                ImGui.Spacing();
                ImGui.TextColored(Theme.Warning, "⚠ This area is turned off and will be left out of the file.");
                ImGui.SameLine();
                if (ImGui.SmallButton("Turn on##enable-area"))
                    Change(current, () => sim.Excluded = false);
            }
            foreach (var issue in Issues(current).Where(issue => issue.Simulator == focus.Area))
                DrawIssue(current, issue);
        }

        // Pinned tab strip for the current focus level
        DrawFocusTabs(current);

        // Scrollable inspector body
        using var editor = ImRaii.Child("##physics-editor", Vector2.Zero, true);
        if (!editor.Success)
            return;

        switch (focus.Kind)
        {
            case PhysicsFocusKind.Area:
                DrawAreaTabBody(current, focus.Area);
                break;
            case PhysicsFocusKind.Chain:
                DrawChainTabBody(current, focus.Area, focus.Chain);
                break;
            case PhysicsFocusKind.Point when focus.Point is { } point:
                DrawPointTabBody(current, point);
                break;
            case PhysicsFocusKind.Shape when focus.Shape is { Length: > 0 } shapeName:
                DrawShapeView(current, shapeName);
                break;
        }
    }

    /// <summary>
    /// Draws the non-scrolling breadcrumb, kind pill, actions, and explicit "Affects" + Mirror L/R bar.
    /// Returns false if the focused element was deleted this frame.
    /// </summary>
    private bool DrawContextHeader(PhysicsDocument current, PhysicsScopeInfo scope)
    {
        var file = current.File;
        var p = LinkUi.Theme.Current.Palette;
        var kindColour = focus.Kind switch
        {
            PhysicsFocusKind.Shape => Theme.Success,
            PhysicsFocusKind.Point when focus.Node == 0 => Theme.Info,
            _ => Theme.Accent,
        };

        var startPos = ImGui.GetCursorScreenPos();
        var availW = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();
        var pad = Theme.Scaled(8);

        // Reserve subtle band behind the two header rows
        var headerHeight = ImGui.GetFrameHeight() * 2 + ImGui.GetStyle().ItemSpacing.Y + pad * 2;
        drawList.AddRectFilled(startPos, startPos + new Vector2(availW, headerHeight),
            ImGui.GetColorU32(p.Panel), LinkUi.Theme.Current.Metrics.FrameRounding);
        drawList.AddRect(startPos, startPos + new Vector2(availW, headerHeight),
            ImGui.GetColorU32(p.Border), LinkUi.Theme.Current.Metrics.FrameRounding, ImDrawFlags.None, 1f);
        // Left accent stripe matching kind colour
        drawList.AddRectFilled(startPos, startPos + new Vector2(Theme.Scaled(3), headerHeight),
            ImGui.GetColorU32(kindColour), LinkUi.Theme.Current.Metrics.FrameRounding, ImDrawFlags.RoundCornersLeft);

        ImGui.SetCursorScreenPos(startPos + new Vector2(pad + Theme.Scaled(3), pad));
        using (var group = ImRaii.Group())
        {
            // Line 1: Clickable breadcrumb + Kind pill + Title + Subtitle + right action buttons
            var areaLabels = PhysicsAreas.Labels(file);
            if (focus.Kind is PhysicsFocusKind.Chain or PhysicsFocusKind.Point && focus.Area >= 0 && focus.Area < areaLabels.Count)
            {
                var toArea = BreadcrumbLink($"{areaLabels[focus.Area]}##bc-area");
                Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsBreadcrumb);
                if (toArea)
                    SetFocus(PhysicsFocus.ForArea(focus.Area), scrollOutline: true);
                BreadcrumbChevron();
            }
            if (focus.Kind == PhysicsFocusKind.Point && focus.Area >= 0 && focus.Area < file.Simulators.Count &&
                focus.Chain >= 0 && focus.Chain < file.Simulators[focus.Area].Chains.Count)
            {
                var chainLabel = PhysicsNavigation.ChainLabels(file.Simulators[focus.Area])[focus.Chain];
                if (BreadcrumbLink($"{chainLabel}##bc-chain"))
                    SetFocus(PhysicsFocus.ForChain(focus.Area, focus.Chain), scrollOutline: true);
                BreadcrumbChevron();
            }
            if (focus.Kind == PhysicsFocusKind.Shape)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Muted, "Collision shapes");
                BreadcrumbChevron();
            }

            Lu.Badge(scope.KindLabel, kindColour);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(p.Title, scope.Title);
            if (scope.Subtitle.Length > 0)
            {
                ImGui.SameLine(0, Theme.Gap);
                ImGui.TextColored(Theme.Hint, scope.Subtitle);
            }

            // Right-aligned header actions
            var btn = ImGui.GetFrameHeight();
            var rightEdge = startPos.X + availW - pad;
            if (focus.Kind == PhysicsFocusKind.Area)
            {
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(Math.Max(ImGui.GetCursorScreenPos().X, rightEdge - btn), ImGui.GetCursorScreenPos().Y));
                if (Lu.GhostIconButton("##remove-area", FontAwesomeIcon.Trash, "Delete this area. Untick it in the outline to disable it instead.", size: new Vector2(btn)))
                {
                    var areaToRemove = focus.Area;
                    Change(current, () =>
                    {
                        current.RemoveArea(areaToRemove);
                        ShiftExpandedAfterAreaRemoved(areaToRemove);
                    }, $"Delete {scope.Title}");
                    return false;
                }
            }
            else if (focus.Kind == PhysicsFocusKind.Point && focus.Point is { } pt)
            {
                var prev = PhysicsSelections.Step(file, pt, -1);
                var next = PhysicsSelections.Step(file, pt, 1);
                var navWidth = btn * 2 + ImGui.GetStyle().ItemSpacing.X;
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(Math.Max(ImGui.GetCursorScreenPos().X, rightEdge - navWidth), ImGui.GetCursorScreenPos().Y));
                var arrows = ImGui.GetCursorScreenPos();
                if (Lu.IconButton("##pt-prev", FontAwesomeIcon.ChevronLeft, "Previous point along chain", prev != null) && prev is { } pPrev)
                    SetFocus(PhysicsFocus.ForPoint(pPrev), scrollOutline: true);
                ImGui.SameLine();
                if (Lu.IconButton("##pt-next", FontAwesomeIcon.ChevronRight, "Next point along chain", next != null) && next is { } pNext)
                    SetFocus(PhysicsFocus.ForPoint(pNext), scrollOutline: true);
                Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsPointStep, arrows);
            }
            else if (focus.Kind == PhysicsFocusKind.Shape && focus.Shape is { Length: > 0 } shapeName)
            {
                var used = PhysicsNavigation.AnyAreaUsesShape(file, shapeName);
                if (!used)
                {
                    ImGui.SameLine();
                    ImGui.SetCursorScreenPos(new Vector2(Math.Max(ImGui.GetCursorScreenPos().X, rightEdge - btn), ImGui.GetCursorScreenPos().Y));
                    if (Lu.GhostIconButton("##remove-shape", FontAwesomeIcon.Trash, "Delete this unused shape", size: new Vector2(btn)))
                    {
                        Change(current, () =>
                        {
                            file.Collision.Capsules.RemoveAll(c => c.Name.Text == shapeName);
                            file.Collision.Spheres.RemoveAll(s => s.Name.Text == shapeName);
                        }, $"Delete shape {scope.Title}");
                        return false;
                    }
                }
            }

            // Line 2: Explicit "Affects" scope line + Mirror L/R toggle
            ImGui.SetCursorScreenPos(new Vector2(startPos.X + pad + Theme.Scaled(3), startPos.Y + pad + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y));
            ImGui.AlignTextToFramePadding();
            Lu.Icon(scope.MirrorActive ? FontAwesomeIcon.ExchangeAlt : FontAwesomeIcon.Bullseye, scope.MirrorActive ? Theme.Accent : Theme.Muted);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(scope.MirrorActive ? Theme.Accent : Theme.Muted, scope.Affects);
            Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsAffects);

            canMirror = scope.CanMirror;
            if (scope.CanMirror)
            {
                var toggleLabel = "Mirror L/R";
                var toggleW = ImGui.CalcTextSize(toggleLabel).X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + Theme.Scaled(4);
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(Math.Max(ImGui.GetCursorScreenPos().X, rightEdge - toggleW), ImGui.GetCursorScreenPos().Y));
                Lu.Checkbox($"{toggleLabel}##physics-mirror", ref bothSides);
                Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsMirror);
                Tip("Keep left and right sides in sync. Changes apply to both sides together.");
            }
        }

        ImGui.SetCursorScreenPos(new Vector2(startPos.X, startPos.Y + headerHeight + Theme.Scaled(4)));
        return true;
    }

    private static bool BreadcrumbLink(string idLabel)
    {
        var visible = VisibleLabel(idLabel);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Info, visible);
        if (!ImGui.IsItemHovered())
            return false;
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y), new Vector2(max.X, max.Y), ImGui.GetColorU32(Theme.Info), 1f);
        return ImGui.IsItemClicked();
    }

    private void ShiftExpandedAfterAreaRemoved(int removed)
    {
        var areas = expandedAreas.Where(a => a != removed).Select(a => a > removed ? a - 1 : a).ToList();
        expandedAreas.Clear();
        foreach (var a in areas)
            expandedAreas.Add(a);
        var chains = expandedChains.Where(c => c.Area != removed).Select(c => c.Area > removed ? (c.Area - 1, c.Chain) : c).ToList();
        expandedChains.Clear();
        foreach (var c in chains)
            expandedChains.Add(c);
    }

    private static void BreadcrumbChevron()
    {
        ImGui.SameLine(0, Theme.Scaled(5));
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, ">");
        ImGui.SameLine(0, Theme.Scaled(5));
    }

    private void DrawFocusTabs(PhysicsDocument current)
    {
        switch (focus.Kind)
        {
            case PhysicsFocusKind.Area:
                areaTab = Math.Clamp(areaTab, 0, AreaTabs.Length - 1);
                Lu.TabStrip("##area-tabs", AreaTabs, ref areaTab, MarkAreaTab);
                break;
            case PhysicsFocusKind.Chain:
                chainTab = Math.Clamp(chainTab, 0, ChainTabs.Length - 1);
                Lu.TabStrip("##chain-tabs", ChainTabs, ref chainTab, MarkAreaTab);
                break;
            case PhysicsFocusKind.Point when focus.Point is { } pt && pt.Node > 0:
                var links = PhysicsLinks.For(current.File, pt);
                string[] tabs =
                [
                    "Settings",
                    $"Collisions ({links.Shapes.Count})",
                    $"Links ({links.Links.Count})",
                ];
                pointTab = Math.Clamp(pointTab, 0, tabs.Length - 1);
                Lu.TabStrip("##point-tabs", tabs, ref pointTab, MarkPointTab);
                break;
        }
    }

    // ---- Area & Chain tab dispatch ----

    private void DrawAreaTabBody(PhysicsDocument current, int areaIndex)
    {
        var sim = current.File.Simulators[areaIndex];
        using var id = ImRaii.PushId($"area-{areaIndex}");

        if (areaTab == 3)
        {
            DrawAreaSettingsTab(current, sim);
            return;
        }
        if (sim.Chains.Count == 0)
        {
            Lu.EmptyState(FontAwesomeIcon.Link, "No chains in this area", "This area has no bone chains, so it doesn't move anything.");
            return;
        }
        var targets = PhysicsNavigation.Targets(current.File, focus, bothSides);
        if (targets.Count == 0)
        {
            Lu.HintWrapped("No movable chains (each chain needs a root bone and at least one moving point).");
            return;
        }
        SetSliderStart(current, targets);
        switch (areaTab)
        {
            case 0:
                DrawMotionTab(current, areaIndex, targets, isArea: true);
                break;
            case 1:
                DrawCollisionsTab(current, targets);
                break;
            case 2:
                DrawPointsTab(current, areaIndex, onlyChain: null);
                break;
        }
    }

    private void DrawChainTabBody(PhysicsDocument current, int areaIndex, int chainIndex)
    {
        var chain = current.File.Simulators[areaIndex].Chains[chainIndex];
        using var id = ImRaii.PushId($"chain-{areaIndex}-{chainIndex}");

        if (chain.Nodes.Count < 2)
        {
            Lu.EmptyState(FontAwesomeIcon.Link, "Chain has no moving points", "A chain needs a root bone and at least one moving point.");
            return;
        }
        var targets = PhysicsNavigation.Targets(current.File, focus, bothSides);
        if (targets.Count == 0)
            return;
        SetSliderStart(current, targets);
        switch (chainTab)
        {
            case 0:
                DrawMotionTab(current, areaIndex, targets, isArea: false);
                break;
            case 1:
                DrawCollisionsTab(current, targets);
                break;
            case 2:
                DrawPointsTab(current, areaIndex, onlyChain: chainIndex);
                break;
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        var areaLabel = PhysicsAreas.Labels(current.File)[areaIndex];
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, $"Gravity, wind direction, solver passes and gear group are set on {areaLabel}.");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton($"Open {areaLabel}##jump-area"))
        {
            areaTab = 3;
            SetFocus(PhysicsFocus.ForArea(areaIndex), scrollOutline: true);
        }
    }

    // ---- Motion tab (Area & Chain) ----

    private void DrawMotionTab(PhysicsDocument current, int areaIndex, List<(int Simulator, int Chain)> targets, bool isArea)
    {
        var file = current.File;
        var sim = file.Simulators[areaIndex];

        SectionDot("Movement", Theme.Accent, PhysicsOverlayPart.Chain,
            isArea && targets.Count > 1 ? $"Scales across {targets.Count} chains" : "Chain motion and gravity");
        KnobSlider(current, targets, PhysicsKnob.Weight, "How hard gravity pulls the moving points.", 0, 2, "%.2f", part: PhysicsOverlayPart.Chain);
        KnobSlider(current, targets, PhysicsKnob.Damping, "How fast the jiggle dies out. Higher settles sooner.", 0, 1, "%.3f", part: PhysicsOverlayPart.Chain);
        KnobSlider(current, targets, PhysicsKnob.Follow, "How strongly the animation pulls it back. Higher is stiffer.", 0, 1, "%.3f",
            ImGuiSliderFlags.Logarithmic, part: PhysicsOverlayPart.Chain);
        KnobSlider(current, targets, PhysicsKnob.MaxSpeed, "Caps how fast it can move, so a sudden turn won't fling it.",
            0.1f, 10, "%.1f m/s", part: PhysicsOverlayPart.Chain);
        KnobSlider(current, targets, PhysicsKnob.Wind, "How much wind moves it. Set wind direction under Area settings.", 0, 0.2f, "%.4f", ImGuiSliderFlags.Logarithmic,
            part: PhysicsOverlayPart.Chain);

        ImGui.Spacing();
        SectionDot("Swing limit", Theme.Info, PhysicsOverlayPart.Cone, "How far the bone can swing from rest");
        KnobSlider(current, targets, PhysicsKnob.Swing, "The furthest it swings from the cone's centre.", 0, 180, "%.0f°", part: PhysicsOverlayPart.Cone);
        DrawConeCentre(current, targets, ref coneTiltOpen);

        ImGui.Spacing();
        SectionDot("Spring", Theme.Warning, PhysicsOverlayPart.Spring, "Pulls the tip towards a target point");
        DrawSpring(current, areaIndex, targets);

        var chainsInArea = targets.Where(t => t.Simulator == areaIndex).Select(t => t.Chain).ToList();
        var tiePairs = PhysicsLinks.TiePairs(sim, chainsInArea);
        if (tiePairs.Count > 0)
        {
            ImGui.Spacing();
            SectionDot("Ties between chains", Theme.Link, PhysicsOverlayPart.Link, "Holds neighbouring chains together");
            DrawTies(current, areaIndex, tiePairs);
        }
    }

    // ---- Collisions tab (Area & Chain) ----

    private void DrawCollisionsTab(PhysicsDocument current, List<(int Simulator, int Chain)> targets)
    {
        var file = current.File;
        var (s0, c0) = targets[0];

        SectionDot("Collider & bounce", Theme.Accent, PhysicsOverlayPart.Tip, "Shape of the moving points and how they bounce");
        KnobSlider(current, targets, PhysicsKnob.Size, "Radius of the ball at the tip that bumps into shapes.", 0, 20, "%.1f cm", part: PhysicsOverlayPart.Tip);
        DrawTipPlace(current, targets);

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Point shape");
        ImGui.SameLine(LabelWidth);
        var capsule = file.Simulators[s0].Chains[c0].Type == 1;
        var choices = ImGui.GetCursorScreenPos();
        if (ImGui.RadioButton("Balls##shape-balls", !capsule) && capsule)
            Change(current, () => { foreach (var (s, c) in targets) file.Simulators[s].Chains[c].Type = 0; });
        Tip("Only the points themselves collide.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Capsules##shape-caps", capsule) && !capsule)
            Change(current, () => { foreach (var (s, c) in targets) file.Simulators[s].Chains[c].Type = 1; });
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsPointShape, choices);
        Tip("Also collides along the lines between consecutive points.");

        KnobSlider(current, targets, PhysicsKnob.Friction, "Slows it while sliding along a collision shape.", 0, 1, "%.3f", part: PhysicsOverlayPart.Tip);
        KnobSlider(current, targets, PhysicsKnob.BumpDamping, "Speed lost on impact with a collision shape.", 0, 1, "%.3f", part: PhysicsOverlayPart.Tip);
        KnobSlider(current, targets, PhysicsKnob.PushBack, "How far a collision shape pushes it out each step. 1 is full push-out.", 0, 1, "%.3f", part: PhysicsOverlayPart.Tip);

        ImGui.Spacing();
        var names = file.Collision.Names.Select(name => name.Text).Distinct(StringComparer.Ordinal).ToList();
        var activeCount = names.Count(name => PhysicsCollisions.State(file, targets, name) != PhysicsBumps.None);
        SectionDot("Collides with", Theme.Success, PhysicsOverlayPart.Shape,
            names.Count == 0 ? "No collision shapes in this file" : $"{activeCount} of {names.Count} active");

        if (names.Count == 0)
        {
            Lu.HintWrapped("This file has no collision shapes yet.");
            if (ImGui.SmallButton("+ Create a collision shape"))
                openNewShape = true;
            return;
        }
        DrawShapeTicks(current, targets, names);
    }

    // ---- Points tab (Area & Chain) ----

    private void DrawPointsTab(PhysicsDocument current, int areaIndex, int? onlyChain)
    {
        var file = current.File;
        var sim = file.Simulators[areaIndex];
        var chainLabels = PhysicsNavigation.ChainLabels(sim);
        IEnumerable<int> indices = onlyChain is { } single ? [single] : Enumerable.Range(0, sim.Chains.Count);
        var shown = indices.Where(c => sim.Chains[c].Nodes.Count >= 2).ToList();

        Lu.HintWrapped("Click any point to inspect its individual collisions, springs and ties.");
        ImGui.Spacing();

        foreach (var c in shown)
        {
            using var id = ImRaii.PushId($"pts-chain-{c}");
            var chain = sim.Chains[c];
            var rootBone = chain.Nodes[0].Bone.Text;

            if (onlyChain is null)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Text, chainLabels[c]);
                if (rootBone.Length > 0)
                {
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.TextColored(Theme.Hint, rootBone);
                }
                var jumpLabel = $"Select chain##jump-c-{c}";
                var jumpW = ImGui.CalcTextSize("Select chain").X + ImGui.GetStyle().FramePadding.X * 2;
                ImGui.SameLine();
                ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - jumpW));
                if (ImGui.SmallButton(jumpLabel))
                    SetFocus(PhysicsFocus.ForChain(areaIndex, c), scrollOutline: true);
            }

            using var table = ImRaii.Table("##points", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
            if (!table.Success)
                continue;
            ImGui.TableSetupColumn("Point", ImGuiTableColumnFlags.WidthStretch, 2.0f);
            ImGui.TableSetupColumn("Size cm", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Weight", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Follow", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Swing °", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableHeadersRow();

            for (var n = 0; n < chain.Nodes.Count; n++)
            {
                using var row = ImRaii.PushId(n);
                var node = chain.Nodes[n];
                var point = new PhysicsPoint(areaIndex, c, n);
                var ptLabel = PhysicsNavigation.PointLabel(chain, n);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                using (ImRaii.PushColor(ImGuiCol.Text, n == 0 ? Theme.Info : Theme.Text))
                {
                    if (ImGui.Selectable($"{ptLabel}##point", false))
                        SetFocus(PhysicsFocus.ForPoint(point), scrollOutline: true);
                }
                if (n > 0)
                    Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsPointRow);
                Lights(n == 0 ? PhysicsOverlayPart.Cone : PhysicsOverlayPart.Tip, point: point);
                if (ImGui.IsItemHovered() && !node.Bone.IsEmpty)
                    ImGui.SetTooltip($"{ptLabel} ({node.Bone.Text})\nClick to edit this point");

                if (n == 0)
                {
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Hint, "-");
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Hint, "-");
                    ImGui.TableNextColumn();
                    ImGui.TextColored(Theme.Hint, "-");
                    Cell(current, "##swing", PhysicsTemplates.Degrees(node.ConeMaxAngle), 0.5f, 0, 180, "%.0f",
                        value => SetPoint(current, point, targetNode => targetNode.ConeMaxAngle = PhysicsTemplates.Radians(value)));
                }
                else
                {
                    Cell(current, "##size", node.Radius * 100, 0.05f, 0, 50, "%.1f",
                        value => SetPoint(current, point, targetNode => targetNode.Radius = value / 100));
                    Cell(current, "##weight", node.GravityScale, 0.01f, 0, 5, "%.2f",
                        value => SetPoint(current, point, targetNode => targetNode.GravityScale = value));
                    Cell(current, "##follow", node.AttractByAnimation, 0.001f, 0, 1, "%.3f",
                        value => SetPoint(current, point, targetNode => targetNode.AttractByAnimation = value));
                    Cell(current, "##swing", PhysicsTemplates.Degrees(node.ConeMaxAngle), 0.5f, 0, 180, "%.0f",
                        value => SetPoint(current, point, targetNode => targetNode.ConeMaxAngle = PhysicsTemplates.Radians(value)));
                }
            }
            ImGui.Spacing();
        }
    }

    // ---- Area settings tab (Simulator-wide) ----

    private void DrawAreaSettingsTab(PhysicsDocument current, PhybSimulator simulator)
    {
        Lu.HintWrapped("These settings apply to the entire area.");
        ImGui.Spacing();

        SectionDot("Gear interaction", Theme.Muted, null, "When gear turns this area off");
        DrawGroup(current, simulator);

        ImGui.Spacing();
        SectionDot("Forces", Theme.Muted, null, "World gravity and wind direction");
        var gravity = simulator.Gravity;
        var down = MathF.Abs(gravity.X) < 1e-4f && MathF.Abs(gravity.Z) < 1e-4f && gravity.Y < 0;
        var gravityRow = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Gravity");
        Tip("Direction and strength of gravity on this area.");
        ImGui.SameLine(LabelWidth);
        ImGui.TextColored(Theme.Text, down
            ? $"Straight down ({(-gravity.Y).ToString("0.00", CultureInfo.InvariantCulture)})"
            : string.Create(CultureInfo.InvariantCulture, $"Custom ({gravity.X:0.00}, {gravity.Y:0.00}, {gravity.Z:0.00})"));
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton(gravityOpen ? "Done##gravity-change" : "Customise##gravity-change"))
            gravityOpen = !gravityOpen;
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsGravity, gravityRow);
        if (!down)
        {
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.SmallButton("Reset to down##gravity-reset"))
                Change(current, () => simulator.Gravity = new Vector3(0, -9.8f, 0), "Reset gravity");
        }
        if (gravityOpen)
            LabeledVec3(current, "", "##gravity", "X", "Y", "Z", "Direction and strength of gravity on this area.",
                gravity, 0.05f, -50, 50, "%.2f", value => simulator.Gravity = value);

        var windRow = ImGui.GetCursorScreenPos();
        LabeledVec3(current, "Wind direction", "##wind-vector", "X", "Y", "Z",
            "Direction and strength of wind blowing on this area. All zero means no wind.",
            simulator.Wind, 0.05f, -50, 50, "%.2f", value => simulator.Wind = value);
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsWind, windRow);

        ImGui.Spacing();
        SectionDot("Solver & collision", Theme.Muted, null, "Simulation accuracy and collision switches");

        var constraintSteps = (int)simulator.ConstraintLoop;
        var passes = ImGui.GetCursorScreenPos();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Solver passes");
        Tip("More passes per frame increase stability at a small CPU cost.");
        ImGui.SameLine(LabelWidth);
        ImGui.TextColored(Theme.Muted, "Constraint");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Theme.Scaled(80));
        if (ImGui.InputInt("##constraint-loop", ref constraintSteps))
            Change(current, () => simulator.ConstraintLoop = (short)Math.Clamp(constraintSteps, 1, 8));
        Tip("Settle passes per frame. Game default is 2.");

        ImGui.SameLine(0, Theme.Gap * 2);
        ImGui.TextColored(Theme.Muted, "Collision");
        ImGui.SameLine(0, Theme.Gap);
        var collisionSteps = (int)simulator.CollisionLoop;
        ImGui.SetNextItemWidth(Theme.Scaled(80));
        if (ImGui.InputInt("##collision-loop", ref collisionSteps))
            Change(current, () => simulator.CollisionLoop = (short)Math.Clamp(collisionSteps, 1, 8));
        Tours.TourTargets.MarkFrom(Tours.TourTargetIds.PhysicsPasses, passes);
        Tip("Collision passes per frame. Game default is 1.");

        ImGui.Spacing();
        Flag(current, simulator, PhybSimulatorFlags.CollisionsHandled, "Enable collisions", "When off, chains pass straight through every shape.");
        Flag(current, simulator, PhybSimulatorFlags.ContinuousCollisions, "Catch fast hits (continuous)", "Checks for collisions between frames at a higher CPU cost.");
        Flag(current, simulator, PhybSimulatorFlags.UsingGroundPlane, "Stay above floor", "Stops points from dipping below the character's ground level.");
    }

    private void DrawGroup(PhysicsDocument current, PhybSimulator simulator)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Turns off with");
        ImGui.SameLine(LabelWidth);
        Tours.TourTargets.MarkNext(Tours.TourTargetIds.PhysicsGroup, Theme.Scaled(220));
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        using (var combo = ImRaii.Combo("##group", PhysicsGroups.Label(simulator.Group)))
        {
            if (combo.Success)
            {
                foreach (var (group, label, detail) in PhysicsGroups.Choices)
                {
                    if (ImGui.Selectable($"{label} ({group})", simulator.Group == group) && simulator.Group != group)
                        Change(current, () => simulator.Group = group);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(detail);
                }
            }
            else if (LinkUi.ComboWheel.Steps() is var steps and not 0
                     && LinkUi.ComboWheel.Pick(PhysicsGroups.Choices, choice => choice.Group == simulator.Group, steps).Group is var picked && picked != simulator.Group)
                Change(current, () => simulator.Group = picked);
        }
        Tip("The game turns physics off by group: tops can turn off chest physics, and hats can turn off hair physics.");
        var known = PhysicsGroups.Choices.FirstOrDefault(choice => choice.Group == simulator.Group);
        if (known.Label != null)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + LabelWidth);
            Lu.HintWrapped(known.Detail);
        }
    }

    private void DrawIssue(PhysicsDocument current, PhysicsIssue issue)
    {
        var colour = issue.Level == PhysicsIssueLevel.Error ? Theme.Error : Theme.Warning;
        ImGui.TextColored(colour, issue.Level == PhysicsIssueLevel.Error ? "✕" : "⚠");
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.TextWrapPos(ImGui.GetContentRegionMax().X - Theme.Scaled(60)))
            ImGui.TextColored(Theme.Text, issue.Text);
        if (issue.Fix == PhysicsFix.None)
            return;
        ImGui.SameLine();
        using var id = ImRaii.PushId(issue.Text);
        var fix = issue.Fix switch
        {
            PhysicsFix.ChestGroup => "Move this area to the Chest group.",
            PhysicsFix.RemoveBroken => "Remove links to missing targets.",
            PhysicsFix.TailFollow => "Raise Follow pose to match the game's tail default.",
            _ => "Keep swing between 0° and 180°.",
        };
        if (ImGui.SmallButton("Fix"))
            Change(current, () => PhysicsValidation.Apply(current.File, issue.Fix, issue.Simulator, GameBody(current)), $"Fix: {fix.TrimEnd('.')}");
        Tip(fix);
    }

    // ---- Shared controls & helpers ----

    private float LabelWidth => Theme.Scaled(136);

    /// <summary> A section header with a colour dot matching the 3D overlay, optional subtle scope hint, and hover lighting. </summary>
    private void SectionDot(string title, Vector4 colour, PhysicsOverlayPart? part, string? detail = null)
    {
        PartDot(colour);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Text, title);
        Lights(part);
        if (detail is { Length: > 0 })
        {
            ImGui.SameLine(0, Theme.Gap * 1.5f);
            ImGui.TextColored(Theme.Hint, detail);
        }
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var startX = max.X + Theme.Scaled(8);
        var endX = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        if (endX > startX)
        {
            var y = MathF.Floor((min.Y + max.Y) / 2) + 0.5f;
            ImGui.GetWindowDrawList().AddLine(new Vector2(startX, y), new Vector2(endX, y), ImGui.GetColorU32(LinkUi.Theme.Current.Palette.Hairline), 1f);
        }
    }

    /// <summary>
    /// A discrete change: one undo step, then the views and the automatic preview catch up. A name says
    /// what a change of many settings was, for undo and redo.
    /// </summary>
    private void Change(PhysicsDocument current, Action edit, string? name = null)
    {
        current.Checkpoint(name);
        edit();
        current.Changed();
        Edited(current);
    }

    /// <summary> One strength per pair of tied chains, setting stretch and compress of each of their ties (the other side's too with Mirror L/R). </summary>
    private void DrawTies(PhysicsDocument current, int areaIndex, IReadOnlyList<(int Chain1, int Chain2, IReadOnlyList<int> Ties)> tiePairs)
    {
        var file = current.File;
        var simulator = file.Simulators[areaIndex];
        var chainLabels = PhysicsNavigation.ChainLabels(simulator);
        foreach (var (a, b, ties) in tiePairs)
        {
            using var id = ImRaii.PushId($"ties-{a}-{b}");
            ImGui.TextColored(Theme.Muted, $"{chainLabels[a]} & {chainLabels[b]} ({ties.Count} tie{(ties.Count == 1 ? "" : "s")})");
            var value = simulator.Springs[ties[0]].StretchStiffness;
            if (Slider(current, "Strength", "How hard these chains hold together. Lower lets them flow apart.", ref value, 0, 10, "%.2f", ImGuiSliderFlags.Logarithmic,
                    part: PhysicsOverlayPart.Link))
            {
                var twins = bothSides ? ties.Select(tie => PhysicsLinkEdits.TwinLink(file, new PhysicsLink(PhysicsLinkKind.Tie, areaIndex, tie))).OfType<PhysicsLink>().ToList() : [];
                PhysicsLinkEdits.SetTiePair(simulator, ties, value);
                foreach (var group in twins.GroupBy(twin => twin.Simulator))
                    PhysicsLinkEdits.SetTiePair(file.Simulators[group.Key], group.Select(twin => twin.Index).ToList(), value);
                current.Changed();
            }
        }
    }

    /// <summary> Which way the first chain's root cone opens, with Straighten and a typed direction for every target chain (mirrored when Mirror L/R is on). </summary>
    private void DrawConeCentre(PhysicsDocument current, List<(int Simulator, int Chain)> targets, ref bool tiltOpen, PhysicsPoint? point = null)
    {
        var file = current.File;
        var (s0, c0) = targets[0];
        var first = file.Simulators[s0].Chains[c0];
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Cone centre");
        Tip("Which way the swing cone opens. Along the bone is where the bone rests.");
        Lights(PhysicsOverlayPart.Cone, point: point);
        ImGui.SameLine(LabelWidth);
        var skeleton = target?.Character.Skeleton;
        var tilt = skeleton != null ? PhysicsKnobs.ConeTilt(first, skeleton) : null;
        ImGui.TextColored(Theme.Text, tilt is not { } degrees ? "Unknown" : degrees < 1 ? "Along the bone" : $"Tilted {degrees.ToString("0", CultureInfo.InvariantCulture)}°");
        if (tilt >= 1 && skeleton != null)
        {
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.SmallButton("Straighten"))
                Change(current, () =>
                {
                    foreach (var (s, c) in targets)
                        PhysicsKnobs.StraightenCone(file.Simulators[s].Chains[c], skeleton);
                }, "Straighten the cone");
            Tip("Points the cone along the bone again.");
        }
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton(tiltOpen ? "Done##tilt" : "Edit direction##tilt"))
            tiltOpen = !tiltOpen;
        Tip("Edit the cone's direction.");
        if (!tiltOpen)
            return;

        LabeledVec3(current, "", "##axis", "X", "Y", "Z",
            "Cone direction relative to the parent bone. The other side mirrors it.",
            first.Nodes[0].ConeAxisOffset, 0.005f, -10, 10, "%.3f",
            axis =>
            {
                var rest = RestPose();
                var from = first.Nodes[0].Bone.Text;
                foreach (var (s, c) in targets)
                {
                    var node = file.Simulators[s].Chains[c].Nodes[0];
                    var to = node.Bone.Text;
                    if (string.Equals(from, to, StringComparison.Ordinal))
                        node.ConeAxisOffset = axis;
                    else if (rest != null && skeleton != null && PhysicsAreas.Opposite(from, to) &&
                             skeleton.Get(from)?.Parent is { Length: > 0 } parent && skeleton.Get(to)?.Parent is { Length: > 0 } twinParent)
                        node.ConeAxisOffset = PhysicsAreas.MirrorOffset(axis, parent, twinParent, rest);
                }
            }, PhysicsOverlayPart.Cone, point);
    }

    private void DrawSpring(PhysicsDocument current, int areaIndex, List<(int Simulator, int Chain)> targets)
    {
        var file = current.File;
        var (s0, c0) = targets[0];
        var first = file.Simulators[s0].Chains[c0];

        if (PhysicsKnobs.MainSpring(file.Simulators[s0], c0) is { } spring)
        {
            var name = target is { } aimed ? PhysicsKnobs.SpringName(file.Simulators[s0], spring, aimed.Character.Skeleton) : "Firmness";
            KnobSlider(current, targets, PhysicsKnob.Firmness, SpringTip(name), 0, 0.2f, "%.4f", ImGuiSliderFlags.Logarithmic, name, PhysicsOverlayPart.Spring);
            if (target is { } found && PhysicsKnobs.CanAimAtRest(file.Simulators[s0], spring, found.Character.Skeleton))
            {
                var skeleton = found.Character.Skeleton;
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton("Aim at rest"))
                    Change(current, () =>
                    {
                        foreach (var (s, c) in targets)
                            if (PhysicsKnobs.MainSpring(file.Simulators[s], c) is { } main && PhysicsKnobs.CanAimAtRest(file.Simulators[s], main, skeleton))
                                PhysicsKnobs.AimAtRest(file.Simulators[s], main, skeleton);
                    }, "Aim at rest");
                Tip($"Aims the spring back at the tip's rest position without changing its strength. Currently {PhysicsKnobs.SpringAim(file.Simulators[s0], spring, skeleton):F0}° off.");
            }
            if (target is { } placed)
                SpringPlaceField(current, file.Simulators[s0], spring, placed.Character.Skeleton, spring.Stiffness < 0 ? "Pushes away" : "Pulls toward", "##spring-place",
                    "Where the spring pulls the tip, in cm from rest (Out, Up, Forward). Drag the yellow dot on your character to move it.",
                    place => Apply(current, targets, (simulator, _, c) =>
                    {
                        if (PhysicsKnobs.MainSpring(simulator, c) is { } main)
                            PhysicsKnobs.SetSpringPlace(simulator, main, placed.Character.Skeleton, place);
                    }));
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Label, "Firmness");
            ImGui.SameLine(LabelWidth);
            ImGui.TextColored(Theme.Hint, "No spring pulls it back.");
            if (target is { } found && PhysicsTemplates.RestSpring(first, (short)c0, found.Character.Skeleton, 0.04f) != null)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.SmallButton("Add spring"))
                    Change(current, () =>
                    {
                        foreach (var (s, c) in targets)
                            if (PhysicsKnobs.MainSpring(file.Simulators[s], c) == null &&
                                PhysicsTemplates.RestSpring(file.Simulators[s].Chains[c], (short)c, found.Character.Skeleton, 0.04f) is { } added)
                                file.Simulators[s].Attracts.Add(added);
                    }, "Add spring");
                Tip("Adds a spring that pulls the tip back to where it rests.");
            }
        }
        var simulator = file.Simulators[areaIndex];
        var others = simulator.Attracts.Count(attract => targets.Contains((areaIndex, attract.Chain)) && !ReferenceEquals(attract, PhysicsKnobs.MainSpring(simulator, attract.Chain)));
        if (others > 0)
            Lu.Hint($"{others} extra spring{(others == 1 ? "" : "s")} on individual points. Select a point in the outline or Points tab to edit.");
    }

    /// <summary> A spring's place as three labelled cm numbers (Out, Up, Fwd) from where its point rests. </summary>
    private void SpringPlaceField(PhysicsDocument current, PhybSimulator simulator, PhybAttract spring, PhysicsSkeleton skeleton, string label, string id, string tip,
        Action<Vector3> set, PhysicsPoint? point = null, PhysicsLink? link = null)
    {
        if (PhysicsKnobs.SpringPlace(simulator, spring, skeleton) is not { } place)
            return;
        LabeledVec3(current, label, id, "Out", "Up", "Fwd", tip, place * 100, 0.05f, -200, 200, "%.1f cm",
            shown => set(shown / 100), PhysicsOverlayPart.Spring, point, link);
    }

    private static string SpringTip(string name) => name switch
    {
        "Firmness" => "How hard it springs back to where it rests. Higher settles faster.",
        "Spring" => "How hard its spring pulls it.",
        _ => $"How hard its spring {name.ToLowerInvariant() switch
        {
            "lift" => "lifts it",
            "pull back" => "pulls it back toward the body",
            "pull together" => "pulls the sides together",
            "pull apart" => "pulls the sides apart",
            var other => other.Replace("pull ", "pulls it "),
        }}. Follow pose is what springs it back.",
    };

    /// <summary>
    /// A slider for a knob of the edited chains: shows the first's value and sets them all.
    /// Flags differing chains with a subtle "varies" tag and range tooltip.
    /// </summary>
    private void KnobSlider(PhysicsDocument current, List<(int Simulator, int Chain)> targets, PhysicsKnob knob, string tip,
        float min, float max, string format, ImGuiSliderFlags flags = ImGuiSliderFlags.None, string? label = null, PhysicsOverlayPart? part = null)
    {
        var range = PhysicsNavigation.KnobRange(current.File, targets, knob);
        var value = range.First;
        if (Slider(current, label ?? PhysicsKnobs.Label(knob), tip, ref value, min, max, format, flags, knob, part))
            Apply(current, targets, (simulator, _, index) => PhysicsKnobs.Write(simulator, index, knob, value));
        if (range.Varies)
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Badge("varies", Theme.Info);
            var (_, decimals, unit) = PhysicsKnobs.Describe(knob);
            var fmt = "F" + decimals;
            Tip($"Values vary from {range.Min.ToString(fmt, CultureInfo.InvariantCulture)}{unit} to {range.Max.ToString(fmt, CultureInfo.InvariantCulture)}{unit}.\nDragging sets all {range.Count} chains.");
        }
    }

    /// <summary>
    /// A labelled slider; the drag is one undo step and previews when let go. With a knob, a mark under
    /// it shows where the value started. Returns whether the value changed.
    /// </summary>
    private bool Slider(PhysicsDocument current, string label, string tip, ref float value, float min, float max, string format,
        ImGuiSliderFlags flags = ImGuiSliderFlags.None, PhysicsKnob? knob = null, PhysicsOverlayPart? part = null)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, label);
        Tip(tip);
        Lights(part);
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(300), Math.Max(Theme.Scaled(120), ImGui.GetContentRegionAvail().X - Theme.Scaled(58))));
        var changed = ImGui.SliderFloat($"##{knob?.ToString() ?? label}", ref value, min, max, format, flags);
        MarkKnob(knob);
        if (ImGui.IsItemActivated())
            current.Checkpoint();
        if (ImGui.IsItemDeactivatedAfterEdit())
            Edited(current);
        Lights(part);
        if (knob is { } shown)
            DrawStartMark(shown, min, max, format, (flags & ImGuiSliderFlags.Logarithmic) != 0);
        return changed;
    }

    /// <summary> Three compact, axis-labelled drag fields in one aligned row; each drag is one undo step. </summary>
    private void LabeledVec3(PhysicsDocument current, string label, string id, string ax, string ay, string az, string tip,
        Vector3 value, float speed, float min, float max, string format, Action<Vector3> set,
        PhysicsOverlayPart? part = null, PhysicsPoint? point = null, PhysicsLink? link = null, string? shape = null)
    {
        using var scope = ImRaii.PushId(id);
        if (label.Length > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Label, label);
            Tip(tip);
            Lights(part, shape, point, link);
            ImGui.SameLine(LabelWidth);
        }
        else
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + LabelWidth);

        var totalW = Math.Min(Theme.Scaled(340), Math.Max(Theme.Scaled(180), ImGui.GetContentRegionAvail().X));
        var gap = Theme.Scaled(6);
        var eachW = Math.Max(Theme.Scaled(52), (totalW - gap * 2) / 3f);

        bool Axis(string axisName, ref float component)
        {
            var tagW = ImGui.CalcTextSize(axisName).X + Theme.Scaled(4);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Hint, axisName);
            ImGui.SameLine(0, Theme.Scaled(4));
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(36), eachW - tagW));
            var edited = ImGui.DragFloat($"##{axisName}", ref component, speed, min, max, format);
            if (ImGui.IsItemActivated())
                current.Checkpoint();
            if (ImGui.IsItemDeactivatedAfterEdit())
                Edited(current);
            Tip(tip);
            Lights(part, shape, point, link);
            return edited;
        }

        var x = value.X;
        var y = value.Y;
        var z = value.Z;
        var changed = Axis(ax, ref x);
        ImGui.SameLine(0, gap);
        changed |= Axis(ay, ref y);
        ImGui.SameLine(0, gap);
        changed |= Axis(az, ref z);
        if (changed)
        {
            set(new Vector3(x, y, z));
            current.Changed();
        }
    }

    /// <summary> Applies a change to every target chain, then marks the document changed. </summary>
    private static void Apply(PhysicsDocument current, List<(int Simulator, int Chain)> targets, Action<PhybSimulator, PhybChain, int> apply)
    {
        foreach (var (s, c) in targets)
            apply(current.File.Simulators[s], current.File.Simulators[s].Chains[c], c);
        current.Changed();
    }

    // ---- Collision checklist ----

    private void DrawShapeTicks(PhysicsDocument current, List<(int Simulator, int Chain)> targets, List<string> names)
    {
        var file = current.File;
        var skeleton = target?.Character.Skeleton;
        var displayNames = PhysicsNavigation.ShapeDisplayNames(file.Collision, names, skeleton);

        foreach (var name in names)
        {
            using var id = ImRaii.PushId(name);
            var state = PhysicsCollisions.State(file, targets, name);
            var bits = state switch
            {
                PhysicsBumps.All => 3u,
                PhysicsBumps.Some => 1u,
                _ => 0u,
            };
            var display = displayNames[name];
            bool clicked;
            // Lu.Checkbox has no half-ticked state, so this one takes its outline by hand.
            using (ImRaii.PushColor(ImGuiCol.Border, LinkUi.Theme.Current.Palette.Outline))
                clicked = ImGui.CheckboxFlags($"{display}##check", ref bits, 3u);
            if (clicked)
            {
                var on = bits == 3u;
                if (!PhysicsCollisions.HasPoints(file, targets))
                    Say(FeedbackSeverity.Warning, "These chains have no moving points to collide.");
                else if (on && !PhysicsCollisions.CanAdd(file, targets, name))
                    Say(FeedbackSeverity.Warning, $"A chain can collide with up to {PhysicsCollisions.MaxShapes} shapes.");
                else
                    Change(current, () =>
                    {
                        if (on)
                            PhysicsCollisions.Add(file, targets, name);
                        else
                            PhysicsCollisions.Remove(file, targets, name);
                    });
            }
            Tours.TourTargets.Mark(Tours.TourTargetIds.PhysicsCollides);
            Lights(PhysicsOverlayPart.Shape, name);
            if (state == PhysicsBumps.Some)
                Tip($"{display} ({name})\nOnly some points collide with this shape ({string.Join(", ", Bumping(file, targets, name))}). Tick to apply to all.");
            else
                Tip($"{display} ({name})");

            var references = targets.Select(t => t.Simulator).Distinct()
                .SelectMany(s => file.Simulators[s].Collisions.Where(reference => reference.Name.Text == name))
                .Concat(targets.SelectMany(t => file.Simulators[t.Simulator].Chains[t.Chain].Collisions.Where(reference => reference.Name.Text == name)))
                .ToList();

            var btn = ImGui.GetFrameHeight();
            var rightX = ImGui.GetWindowContentRegionMax().X;
            if (state != PhysicsBumps.None && references.Count > 0)
            {
                var comboW = Theme.Scaled(120);
                ImGui.SameLine();
                ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), rightX - comboW - btn - Theme.Gap));
                Tours.TourTargets.MarkNext(Tours.TourTargetIds.PhysicsCollideType, comboW);
                ImGui.SetNextItemWidth(comboW);
                using var combo = ImRaii.Combo("##type", TypeLabel(references[0].Type));
                if (combo.Success)
                {
                    foreach (var type in Enum.GetValues<PhybCollisionType>())
                        if (ImGui.Selectable(TypeLabel(type), references[0].Type == type) && references.Any(reference => reference.Type != type))
                            Change(current, () => references.ForEach(reference => reference.Type = type));
                }
                else if (LinkUi.ComboWheel.Scroll(Enum.GetValues<PhybCollisionType>(), references[0].Type, out var picked))
                    Change(current, () => references.ForEach(reference => reference.Type = picked));
            }
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), rightX - btn));
            if (Lu.GhostIconButton("##inspect-shape", FontAwesomeIcon.ArrowRight, $"Inspect {display}", size: new Vector2(btn)))
                SetFocus(PhysicsFocus.ForShape(name), scrollOutline: true);
            Lights(PhysicsOverlayPart.Shape, name);
        }
    }

    private static IEnumerable<string> Bumping(PhybFile file, List<(int Simulator, int Chain)> targets, string name)
        => targets.Where(t => PhysicsCollisions.State(file, [t], name) != PhysicsBumps.None)
            .Select(t => PhysicsNavigation.ChainLabels(file.Simulators[t.Simulator])[t.Chain]);

    private static string TypeLabel(PhybCollisionType type) => type switch
    {
        PhybCollisionType.Outside => "Stay outside",
        PhybCollisionType.Inside => "Stay inside",
        _ => "Stick to surface",
    };

    private PhysicsSkeleton? restPoseOf;
    private Dictionary<string, PhysicsFrame>? restPose;

    /// <summary> Your skeleton's rest pose, which mirrors one side's places onto the other; null before your character is read. </summary>
    private Dictionary<string, PhysicsFrame>? RestPose()
    {
        if (target?.Character.Skeleton is not { } skeleton)
            return null;
        if (!ReferenceEquals(skeleton, restPoseOf))
        {
            restPose = PhysicsBody.RestPose(skeleton);
            restPoseOf = skeleton;
        }
        return restPose;
    }

    /// <summary> A drag field in a table cell; one undo step per drag. </summary>
    private void Cell(PhysicsDocument current, string id, float value, float speed, float min, float max, string format, Action<float> set)
    {
        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1);
        var changed = ImGui.DragFloat(id, ref value, speed, min, max, format);
        if (ImGui.IsItemActivated())
            current.Checkpoint();
        if (changed)
        {
            set(value);
            current.Changed();
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            Edited(current);
    }

    /// <summary> Where the first chain's tip sits, set on every target chain ending in the same bone and mirrored onto the other side's. </summary>
    private void DrawTipPlace(PhysicsDocument current, List<(int Simulator, int Chain)> targets, PhysicsPoint? point = null)
    {
        var file = current.File;
        var (s0, c0) = targets[0];
        var first = file.Simulators[s0].Chains[c0];
        LabeledVec3(current, "Tip offset", "##tip", "X", "Y", "Z",
            "Where the tip sits relative to the last bone, in cm. Mirrors across left and right chains.",
            first.LastBoneOffset * 100, 0.05f, -100, 100, "%.1f cm",
            tipPlace =>
            {
                var rest = RestPose();
                var from = first.Nodes[PhysicsKnobs.TipIndex(first) - 1].Bone.Text;
                foreach (var (s, c) in targets)
                {
                    var chain = file.Simulators[s].Chains[c];
                    var to = chain.Nodes[PhysicsKnobs.TipIndex(chain) - 1].Bone.Text;
                    if (string.Equals(from, to, StringComparison.Ordinal))
                        chain.LastBoneOffset = tipPlace / 100;
                    else if (rest != null && PhysicsAreas.Opposite(from, to))
                        chain.LastBoneOffset = PhysicsAreas.MirrorOffset(tipPlace / 100, from, to, rest);
                }
            }, PhysicsOverlayPart.Tip, point);
    }

    private void Flag(PhysicsDocument current, PhybSimulator simulator, PhybSimulatorFlags flag, string label, string tip)
    {
        var on = simulator.Flags.HasFlag(flag);
        if (Lu.Checkbox($"{label}##flag-{flag}", ref on))
            Change(current, () => simulator.Flags = on ? simulator.Flags | flag : simulator.Flags & ~flag);
        Tip(tip);
    }
}
