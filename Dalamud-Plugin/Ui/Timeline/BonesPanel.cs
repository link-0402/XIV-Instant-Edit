using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Bones window's content, drawn for <see cref="BonesWindow"/>: the body's bone map (Brio's artwork)
/// and a list of every bone to select bones on, and the panel with the rotation ball that turns, moves
/// and scales them in the Timeline window's selected bone layer at the playhead. The selection is
/// shared with the properties panel's bone picker and the bones on the character.
/// </summary>
internal sealed class BonesPanel(TimelineSession session, string? animationError, BonePosing posing, BoneEditor boneEditor,
    PoseSourcePanel poseSources, TimelinePreview timelinePreview, PlayBar playBar, IBonesOverlay overlay,
    ITextureProvider textures, ShortcutKeys keys, Action savePose, BonesKeptPage bonesKept, LayerMenu layerMenu)
{
    private enum BonesPage : byte { Map, List, Kept }

    private const string BonesHelp =
        "Click a dot to select a bone. Ctrl+click toggles a bone; Shift+click selects every bone below it.\nEdits apply to the selected bone " +
        "layer at the playhead.\nDrag or scroll a ring on the rotation ball to turn. Hold Shift for finer steps.\nWhen Live is on and paused, drag " +
        "the gizmo on the character to turn or move bones.";

    // Made once: the layer strip calls it whenever it moves the playhead.
    private readonly Action pauseForStep = timelinePreview.PauseForStep;
    private BonesPage bonesPage = BonesPage.Map;
    private static readonly string[] BonesPageLabels = ["Map", "All bones", "Kept"];

    // The pages' tabs, for the guided tours.
    private static readonly string[] BonesPageTargets = [Tours.TourTargetIds.BonesPageMap, Tours.TourTargetIds.BonesPageAll, Tours.TourTargetIds.BonesPageKept];
    private static readonly Action<int, Vector2, Vector2> MarkPage = static (index, min, max) => Tours.TourTargets.MarkRect(BonesPageTargets[index], min, max);
    private bool swapSides;

    /// <summary>The View menu's Mirror view, off while <see cref="SwapSides"/> is on.</summary>
    internal bool SwapSides { get => swapSides; set => swapSides = value; }

    /// <summary>Called after the View menu draws, so a changed switch can be saved.</summary>
    internal Action? ViewChanged { get; set; }
    // Save pose and the help tip's width, measured on the last draw, to right-align them on the tools row.
    private float saveWidth;
    private string boneSearch = string.Empty;
    // The character's bone names by index, read once per draw of the map or list (see LiveFor).
    private string[]? live;
    // The bones only a bigger standard has, for the skeleton, match and rebuild race they were worked out for.
    private (SkeletonDescription Skeleton, SkeletonResolution? Resolution, string? Model, Dictionary<string, string> Choices)? wider;

    /// <summary>The Bones window's whole content; called from its draw.</summary>
    public void Draw()
    {
        if (session.Animations == null)
        {
            Lu.Banner("##bones-unavailable", LinkUi.Severity.Warning, animationError ?? "Animation editing is unavailable.");
            return;
        }
        if (session.Source is not { Document: not null } loaded || session.Editor is not { } clipEditor)
        {
            Lu.EmptyState(FontAwesomeIcon.Child, "No timeline open",
                "Open or load an animation in the Timeline window to pose its bones here.");
            return;
        }
        if (loaded.MotionTarget.Standalone)
        {
            Lu.EmptyState(FontAwesomeIcon.Smile, "Expression", loaded.FaceProblem ?? "This expression's face can't be edited.");
            return;
        }
        var fresh = session.Fresh(loaded);
        // A prop's view poses the prop: its layers' editor, its skeleton, and only the bones it lists. Nothing here keeps the selection
        // on the clip's skeleton meanwhile, or the prop's bones would be dropped from it.
        var prop = session.PropShown ? session.Prop : null;
        var current = prop?.Editor ?? clipEditor;
        var listed = prop?.Listed;
        SkeletonDescription skeleton;
        if (prop != null)
        {
            if (prop.Skeleton is not { } propSkeleton || listed == null)
            {
                DrawPropWait(prop);
                return;
            }
            skeleton = propSkeleton;
        }
        else if (session.EditingSkeleton(loaded) is { } editing)
            skeleton = editing;
        else
        {
            if (fresh.Clip.Resolution is { State: SkeletonResolutionState.Ambiguous, Candidates.Length: > 0 } open)
            {
                Lu.EmptyState(FontAwesomeIcon.Child, "Choose the skeleton",
                    "Several skeletons fit this animation. Choose the one it was made for.");
                DrawSkeletonChoice(fresh, open);
            }
            else
                Lu.EmptyState(FontAwesomeIcon.Child, "Skeleton unknown",
                    fresh.Clip.Resolution?.Reason ?? TimelineWindowViews.SkeletonUnknown);
            return;
        }
        posing.KeepSelection(skeleton);
        var layer = current.SelectedLayerValue;
        // A prop has only the All bones page: the map is a body's, Kept the clip's.
        var page = prop != null ? BonesPage.List : bonesPage;
        DrawBonesHeader(current, loaded);
        DrawBonesTools(skeleton, layer, listed);

        var avail = ImGui.GetContentRegionAvail();
        var panelWidth = Math.Clamp(avail.X * .34f, Theme.Scaled(250), Theme.Scaled(340));
        var pagesWidth = Math.Max(Theme.Scaled(160), avail.X - panelWidth - ImGui.GetStyle().ItemSpacing.X);
        using (var pages = ImRaii.Child("##bones-pages", new Vector2(pagesWidth, avail.Y), false,
                   ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (pages.Success)
            {
                if (page == BonesPage.Map)
                    DrawBoneMap(skeleton, layer, current.Playhead, fresh, ImGui.GetContentRegionAvail());
                else if (page == BonesPage.List)
                    DrawBoneList(skeleton, layer, current.Playhead, fresh, listed);
                else
                    bonesKept.Draw(current, loaded);
            }
        }
        ImGui.SameLine();
        using (var panel = ImRaii.Child("##bones-panel", new Vector2(0, avail.Y), true, ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (panel.Success)
                DrawBonesPanel(current, loaded, layer, skeleton);
        }
        HandleBonesKeys(current);
        // The link picker this window's Add layer menu asked for, at the window's own level.
        session.LinkPicker?.Draw(current, true);
        session.PenetrationPicker?.Draw(current, true);
        session.ImpactPicker?.Draw(current, true);
    }

    /// <summary>While a prop's skeleton and motion are read: the spinner and its line, or why it can't be read.</summary>
    private static void DrawPropWait(PropView prop)
    {
        if (prop.Error is { } error)
        {
            Lu.Banner("##bones-prop-error", LinkUi.Severity.Error, error);
            return;
        }
        Lu.Spinner();
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, PropRows.Reading);
    }

    /// <summary>
    /// The skeletons that fit the clip equally well (their reference poses differ, so the clip decodes differently on
    /// each), to choose the one it was made for. Shown only in that rare tie.
    /// </summary>
    private void DrawSkeletonChoice(AnimationTimelineSource fresh, SkeletonResolution resolution)
    {
        ImGui.Spacing();
        var width = Math.Min(Theme.Scaled(480), ImGui.GetContentRegionAvail().X);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2));
        ImGui.SetNextItemWidth(width);
        using (ImRaii.Disabled(session.Animations!.Busy))
        using (var combo = ImRaii.Combo("##bones-skeleton", "Choose a skeleton"))
        {
            if (combo.Success)
                foreach (var candidate in resolution.Candidates)
                {
                    if (ImGui.Selectable($"{AnimationPresentation.SkeletonLabel(candidate)} · {Path.GetFileName(candidate.Source.Resource.ResolvedPath)}##{AnimationSkeletonIndex.SelectionId(candidate)}"))
                        posing.ChooseSkeleton(fresh, candidate);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(candidate.Rationale + "\n" + candidate.Source.Resource.ResolvedPath);
                }
        }
        if (posing.ChoiceError is { } choiceError)
            Lu.HintWrapped(choiceError);
    }

    /// <summary> Undo and redo, then the layer strip on a line of its own. Playing, Preview and Live are in the Timeline window. </summary>
    private void DrawBonesHeader(TimelineEditor current, AnimationTimelineSource loaded)
    {
        TimelineUi.DrawUndoRedo("##bones", current, session.ReadOnly);
        var strip = ImGui.GetCursorScreenPos();
        LayerStrip.Draw(current, "##bones-strip", pauseForStep);
        Tours.TourTargets.MarkRect(Tours.TourTargetIds.BonesStrip, strip, ImGui.GetItemRectMax());
    }

    /// <summary>
    /// Map or list, the selection's groups, the View menu, Clear and the selection, then Save pose and the help on
    /// the right. A short row cuts the selection's text off, so Save pose always shows.
    /// </summary>
    private void DrawBonesTools(SkeletonDescription skeleton, MotionLayer? layer, IReadOnlyDictionary<string, int>? listed)
    {
        // A prop's view: no pages, and its bones don't show on the character, so no View menu (dots, gizmo, onion skins and paths
        // are drawn there).
        var prop = listed != null;
        if (!prop)
        {
            var page = (int)bonesPage;
            if (Lu.TabStrip("##bones-page", BonesPageLabels, ref page, MarkPage))
                bonesPage = (BonesPage)page;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Bones kept when saving. Untick any to leave out, such as hair for physics.");
            ImGui.SameLine(0, Theme.Scaled(12));
        }
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ObjectGroup, "Select", null, null, null, null))
            ImGui.OpenPopup("##bones-groups");
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesSelect);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Select a group of bones. Hold Ctrl to add them to the selection.");
        DrawGroupMenu(skeleton, layer, listed);
        ImGui.SameLine(0, Theme.Scaled(2));
        if (prop)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, PropRows.ShowsInPreview);
        }
        else
        {
            if (ImGui.Button("View"))
                ImGui.OpenPopup("##bones-view");
            Tours.TourTargets.Mark(Tours.TourTargetIds.BonesView);
            DrawViewMenu();
        }
        ImGui.SameLine(0, Theme.Scaled(2));
        if (Lu.IconButton("##bones-clear", FontAwesomeIcon.Times, "Clear selection", posing.Selection.Count > 0))
            posing.Selection.Clear();

        ImGui.SameLine(0, Theme.Gap);
        var start = ImGui.GetCursorPosX();
        // Before the first draw has measured them, about Save pose and the help tip's width.
        var right = Math.Max(start, ImGui.GetContentRegionMax().X - (saveWidth > 0 ? saveWidth : Theme.Scaled(120)));
        var room = right - Theme.Scaled(12) - start;
        if (room > 0)
            DrawSelectionText(room);
        ImGui.SameLine(right);
        var saveStart = ImGui.GetCursorScreenPos().X;
        var face = session.Editor?.Document.Face != null;
        // A .pose file holds a character's bones.
        using (ImRaii.Disabled(face || prop))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Save, "Save pose", null, null, null, null))
                savePose();
            Tours.TourTargets.Mark(Tours.TourTargetIds.BonesSavePose);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(prop ? PropRows.NoPose : face ? "Face animations can't be saved as a pose." : "Save the pose at the playhead as a .pose file in the pose browser.");
        ImGui.SameLine(0, Theme.Gap);
        Lu.HelpTip(BonesHelp);
        saveWidth = ImGui.GetItemRectMax().X - saveStart;
    }

    /// <summary>
    /// The selection's bone name or size, with the paths note when Paths draws fewer bones than are selected, cut off
    /// at <paramref name="room"/>. Hovering a cut-off text shows all of it.
    /// </summary>
    private void DrawSelectionText(float room)
    {
        var text = posing.Selection.Count switch
        {
            0 => "Nothing selected",
            1 => AnimationPresentation.BoneName(posing.Selection.Primary!),
            _ => $"{posing.Selection.Count} bones selected",
        };
        if (posing.Paths && posing.Selection.Count > MotionPaths.MaxBones)
            text += $"  (paths for the first {MotionPaths.MaxBones})";
        ImGui.AlignTextToFramePadding();
        var at = ImGui.GetCursorScreenPos();
        ImGui.PushClipRect(at, at + new Vector2(room, ImGui.GetFrameHeight()), true);
        ImGui.TextColored(Theme.Muted, text);
        if (ImGui.CalcTextSize(text).X > room && ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
        ImGui.PopClipRect();
    }

    /// <summary>
    /// The View menu: whether the bones show on the character (off, the selected ones or all), Every bone and Mirror
    /// view for the map, Onion skins and Paths with its frames. Ticking an item leaves the menu open.
    /// </summary>
    private void DrawViewMenu()
    {
        using var popup = ImRaii.Popup("##bones-view");
        if (!popup.Success)
            return;
        // Several switches change in one go: no item closes the menu.
        ImGuiP.PushItemFlag(ImGuiItemFlags.SelectableDontClosePopup, true);
        try
        {
            ImGui.TextColored(Theme.Muted, "Bone overlay");
            DrawOnCharacterItem("Off", BoneOverlayMode.Off, "Hide bones on the character.");
            DrawOnCharacterItem("Selected", BoneOverlayMode.Selected,
                "Show only selected bones and the gizmo on the character in GPose.");
            DrawOnCharacterItem("All", BoneOverlayMode.All,
                "Show all bones on the character in GPose so you can select and pose them with the gizmo.");
            ImGui.Separator();
            if (bonesPage == BonesPage.Map)
            {
                if (ImGui.MenuItem("Every bone", "", posing.EveryBone))
                    posing.EveryBone = !posing.EveryBone;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(posing.EveryBone
                        ? "Showing every bone. Click to show only bones used by your character or moved by the animation."
                        : "Showing only bones used by your character or moved by the animation. Click to show every bone.");
                if (ImGui.MenuItem("Mirror view", "", !swapSides))
                    swapSides = !swapSides;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(swapSides
                        ? "Left-side bones appear on the right (front view). Click to mirror them."
                        : "Left-side bones appear on the left (mirror view). Click to switch to front view.");
                ImGui.Separator();
            }
            if (ImGui.MenuItem("Onion skins", "", posing.Ghosts))
                posing.Ghosts = !posing.Ghosts;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip((posing.Ghosts
                    ? "Onion skins show the layer's previous key (blue) and next key (orange). Click to hide them."
                    : "Show the layer's previous and next keys as onion skins.") +
                    "\nExcludes amplitude layers, fix layers and planted pins.");
            DrawPathsItem();
        }
        finally
        {
            ImGuiP.PopItemFlag();
        }
        // A frames drag is saved once, when it lets go.
        if (!draggingRange)
            ViewChanged?.Invoke();
    }

    // Whether the Paths frames field is being dragged.
    private bool draggingRange;

    /// <summary> One of Bone Overlay's choices, ticked while it is the one in use. </summary>
    private void DrawOnCharacterItem(string label, BoneOverlayMode mode, string tooltip)
    {
        if (ImGui.MenuItem(label, "", overlay.OnCharacter == mode))
            overlay.OnCharacter = mode;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
    }

    /// <summary>
    /// The Paths item, with its frames field on the same line while Paths is on. The field is drawn before the item,
    /// so it keeps the mouse from the item under it, and letting go of a drag over the label leaves Paths on.
    /// </summary>
    private void DrawPathsItem()
    {
        var row = ImGui.GetCursorPos();
        var letGo = false;
        draggingRange = false;
        if (posing.Paths)
        {
            var style = ImGui.GetStyle();
            ImGui.SetCursorPos(row + new Vector2(ImGui.CalcTextSize("Paths").X + style.ItemSpacing.X, 0));
            var range = posing.PathRange;
            ImGui.SetNextItemWidth(Theme.Scaled(36));
            // As tall as the item's line.
            using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(style.FramePadding.X, 0)))
            {
                if (ImGui.DragInt("##bones-path-range", ref range, .2f, MotionPaths.MinRange, MotionPaths.MaxRange, "%d"))
                    posing.PathRange = range;
            }
            letGo = ImGui.IsItemDeactivated();
            draggingRange = ImGui.IsItemActive();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Number of frames shown before and after the playhead.");
            // Room for the item's tick right of the field.
            ImGui.SameLine(0, 0);
            ImGui.Dummy(new Vector2(ImGui.GetFontSize() * 1.2f + style.ItemSpacing.X, ImGui.GetFontSize()));
            ImGui.SetCursorPos(row);
        }
        if (ImGui.MenuItem("Paths", "", posing.Paths) && !letGo)
        {
            posing.Paths = !posing.Paths;
            if (!posing.Paths)
                posing.HidePaths();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip((posing.Paths
                ? "Showing selected bones' motion paths around the playhead (blue before, orange after). Click to hide."
                : "Show the selected bones' motion paths around the playhead.") +
                "\nExcludes amplitude layers, fix layers and planted pins.");
    }

    private void DrawGroupMenu(SkeletonDescription skeleton, MotionLayer? layer, IReadOnlyDictionary<string, int>? listed)
    {
        using var popup = ImRaii.Popup("##bones-groups");
        if (!popup.Success)
            return;
        var add = ImGui.GetIO().KeyCtrl;
        // A prop's view selects only the bones its prop lists.
        var bones = skeleton.Bones.Select(bone => bone.Name).Where(bone => listed == null || listed.ContainsKey(bone)).ToArray();
        if (layer != null)
        {
            var layerBones = posing.BonesOf(layer, skeleton);
            string[] changed = [.. bones.Where(bone => layerBones?.Pinned.Contains(bone) == true || PoseEdits.Changes(layer, bone, layerBones?.Changed))];
            using (ImRaii.Disabled(changed.Length == 0))
            {
                if (ImGui.MenuItem("Bones this layer changes"))
                    posing.Selection.Set(changed, add);
            }
            ImGui.Separator();
        }
        foreach (var group in session.Editor?.Document.Face != null ? PoseMap.FaceGroups : PoseMap.Groups)
        {
            string[] members = [.. bones.Where(group.Contains)];
            if (members.Length > 0 && ImGui.MenuItem(group.Name))
                posing.Selection.Set(members, add);
        }
    }

    /// <summary>
    /// The bones a bigger standard skeleton has and the editing one lacks, with the skeleton choice that adds them;
    /// worked out again only when the skeleton, the match or the rebuild's race changes.
    /// </summary>
    private Dictionary<string, string> WiderBones(SkeletonDescription skeleton, AnimationClip clip)
    {
        var model = session.Rebuild?.Model;
        if (wider is { } known && ReferenceEquals(known.Skeleton, skeleton) && ReferenceEquals(known.Resolution, clip.Resolution) && known.Model == model)
            return known.Choices;
        var choices = AnimationBones.WiderChoices(clip, skeleton, model);
        wider = (skeleton, clip.Resolution, model, choices);
        return choices;
    }

    /// <summary>
    /// Brio's bone map: the body, its armor and its hands with toes and tail, each bone a dot over the
    /// artwork joined to the nearest dot above it. The bones below the primary one, which move with it,
    /// have their lines lit. Bones only a bigger standard skeleton has show greyed out, their hover naming
    /// the skeleton choice that adds them. A chest model weighted to iv_c_mune_l/r rather than j_mune_l/r has the breasts'
    /// dots on those. Only the bones the character uses or the clip moves show (see
    /// <see cref="BonePosing.MapBones"/>), and the selected ones and the ones the layer changes, unless the
    /// View menu's Every bone is on. A click on empty space clears the selection.
    /// </summary>
    private void DrawBoneMap(SkeletonDescription skeleton, MotionLayer? layer, int frame, AnimationTimelineSource fresh, Vector2 size)
    {
        var clip = fresh.Clip;
        // A face shows its race's head picture, every dot on it.
        var face = session.Editor?.Document.Face != null;
        var (index, _) = posing.BoneTree(skeleton);
        var animated = posing.Moving(fresh, skeleton);
        var widerBones = face ? new Dictionary<string, string>() : WiderBones(skeleton, clip);
        var used = face ? null : posing.MapBones(fresh, skeleton);
        var layerBones = posing.BonesOf(layer, skeleton);
        // A selected bone and one the layer changes keep their dot, so an edit never loses it.
        bool Kept(string bone) => posing.Selection.Contains(bone) ||
                                  layer != null && (layerBones?.Pinned.Contains(bone) == true || PoseEdits.Changes(layer, bone, layerBones?.Changed));
        bool Shown(string bone) => (index.ContainsKey(bone) || widerBones.ContainsKey(bone)) && PoseMap.Shows(bone, used, Kept(bone));
        live = LiveFor(clip, skeleton);
        var origin = ImGui.GetCursorScreenPos();
        size = Vector2.Max(size, new Vector2(1));
        ImGui.InvisibleButton("##bone-map", size);
        Tours.TourTargets.Mark(Tours.TourTargetIds.BonesMap);
        var hovered = ImGui.IsItemHovered();
        var clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var drawList = ImGui.GetWindowDrawList();

        List<PosePlacement> placements;
        if (face)
            placements = PoseMap.FaceLayout(PoseMap.FaceSection(clip.GamePath.Split('/') is [_, _, var race, ..] ? race : "", skeleton), size);
        else
        {
            var (armor, toes, groin, tail) = PoseMap.Extras(Shown);
            var body = posing.IvBreasts(index.ContainsKey) ? PoseMap.IvBreastBody : PoseMap.Body;
            placements = PoseMap.Layout(size, Theme.Gap, armor, toes, groin, tail, body);
        }
        var dots = new List<(string Bone, Vector2 At, int Section, bool Handle)>();
        var greyed = new List<(string Bone, Vector2 At)>();
        for (var p = 0; p < placements.Count; p++)
        {
            var placement = placements[p];
            var min = origin + placement.Origin;
            var image = textures.GetFromManifestResource(typeof(TimelineWindow).Assembly, PoseMap.Resource(placement.Section)).GetWrapOrEmpty();
            drawList.AddImage(image.Handle, min, min + placement.Section.Size * placement.Scale);
            foreach (var spot in PoseMap.Place(placement.Section, swapSides))
            {
                if (!Shown(spot.Bone))
                    continue;
                if (Has(index, spot.Bone))
                    dots.Add((spot.Bone, min + spot.Position * placement.Scale, p, spot.Handle));
                else if (!spot.Handle)
                    greyed.Add((spot.Bone, min + spot.Position * placement.Scale));
            }
        }

        var mouse = ImGui.GetMousePos();
        var reach = Theme.Scaled(14);
        string? hover = null;
        var hoverGreyed = false;
        var best = float.MaxValue;
        if (hovered)
        {
            foreach (var dot in dots)
            {
                var distance = Vector2.Distance(dot.At, mouse);
                if (distance < reach && distance < best)
                {
                    best = distance;
                    hover = dot.Bone;
                }
            }
            foreach (var dot in greyed)
            {
                var distance = Vector2.Distance(dot.At, mouse);
                if (distance < reach && distance < best)
                {
                    best = distance;
                    hover = dot.Bone;
                    hoverGreyed = true;
                }
            }
        }

        // Lines first, from each dot to the nearest dot above it on the same picture.
        var placed = new Dictionary<(int, string), Vector2>();
        foreach (var dot in dots)
            if (!dot.Handle)
                placed[(dot.Section, dot.Bone)] = dot.At;
        var primary = posing.Selection.Primary is { } chosen && index.TryGetValue(chosen, out var chosenIndex) ? chosenIndex : -1;
        var lineColour = ImGui.GetColorU32(Theme.WithAlpha(Theme.Label, .35f));
        var litColour = ImGui.GetColorU32(Theme.WithAlpha(Theme.Accent, .85f));
        var radius = Theme.Scaled(6);
        foreach (var dot in dots)
        {
            if (dot.Handle)
                continue;
            var bone = index[dot.Bone];
            for (var parent = skeleton.Bones[bone].Parent; parent >= 0; parent = skeleton.Bones[parent].Parent)
            {
                if (!placed.TryGetValue((dot.Section, skeleton.Bones[parent].Name), out var above))
                    continue;
                var along = above - dot.At;
                if (along.LengthSquared() > radius * radius * 4)
                {
                    var step = Vector2.Normalize(along) * radius;
                    // A lit line: the bone moves with the primary bone.
                    var lit = BonePosing.IsBelow(skeleton, bone, primary);
                    drawList.AddLine(dot.At + step, above - step, lit ? litColour : lineColour, Theme.Scaled(lit ? 2 : 1));
                }
                break;
            }
        }
        if (dots.Count == 0)
        {
            ImGui.SetCursorScreenPos(origin + new Vector2(Theme.Gap));
            Lu.HintWrapped("This skeleton has none of the map's bones. Pick them under All bones.");
        }

        // Bones only a bigger standard has: faint and hollow, never selected.
        var greyedColour = ImGui.GetColorU32(Theme.WithAlpha(Theme.Muted, .45f));
        foreach (var dot in greyed)
        {
            drawList.AddCircleFilled(dot.At, radius, ImGui.GetColorU32(Theme.WithAlpha(Theme.PanelBg, .6f)));
            drawList.AddCircle(dot.At, radius, greyedColour, 0, Theme.Scaled(1));
            if (dot.Bone == hover)
                drawList.AddCircle(dot.At, radius + Theme.Scaled(1), ImGui.GetColorU32(Theme.Muted), 0, Theme.Scaled(1.5f));
        }

        foreach (var dot in dots)
        {
            var state = BonePosing.StateOf(dot.Bone, layer, frame, animated, layerBones);
            var colour = ImGui.GetColorU32(BonePosing.StateColour(state, layer));
            var selected = posing.Selection.Contains(dot.Bone);
            var isPrimary = selected && string.Equals(posing.Selection.Primary, dot.Bone, StringComparison.Ordinal);
            if (state == BoneState.Pinned)
            {
                // A pinned bone is a square.
                var corner = new Vector2(radius);
                drawList.AddRectFilled(dot.At - corner - new Vector2(Theme.Scaled(1.5f)), dot.At + corner + new Vector2(Theme.Scaled(1.5f)), 0xC0000000);
                drawList.AddRectFilled(dot.At - corner, dot.At + corner, ImGui.GetColorU32(selected ? Theme.WithAlpha(Theme.Accent, .85f) : Theme.PanelBg));
                drawList.AddRect(dot.At - corner, dot.At + corner, colour, 0, ImDrawFlags.None, Theme.Scaled(2.5f));
            }
            else
            {
                drawList.AddCircleFilled(dot.At, radius + Theme.Scaled(1.5f), 0xC0000000);
                drawList.AddCircleFilled(dot.At, radius, ImGui.GetColorU32(Theme.PanelBg));
                if (selected)
                    drawList.AddCircleFilled(dot.At, radius - Theme.Scaled(1.5f), ImGui.GetColorU32(Theme.WithAlpha(Theme.Accent, .85f)));
                drawList.AddCircle(dot.At, radius, colour, 0, Theme.Scaled(state is BoneState.Changed or BoneState.Keyed ? 2.5f : 1.5f));
            }
            if (state == BoneState.Keyed)
                drawList.AddCircleFilled(dot.At, radius * .45f, colour);
            if (TimelineWindowViews.LandsElsewhere(dot.Bone, index[dot.Bone], live))
                drawList.AddCircle(dot.At, radius + Theme.Scaled(isPrimary ? 5 : 3), ImGui.GetColorU32(Theme.Warning), 0, Theme.Scaled(1.5f));
            if (isPrimary)
                drawList.AddCircle(dot.At, radius + Theme.Scaled(3), ImGui.GetColorU32(Theme.Accent), 0, Theme.Scaled(1.5f));
            if (dot.Bone == hover)
                drawList.AddCircle(dot.At, radius + Theme.Scaled(1), ImGui.GetColorU32(Theme.Text), 0, Theme.Scaled(1.5f));
        }

        if (hover != null && hoverGreyed)
            ImGui.SetTooltip(TimelineWindowViews.WiderBoneHint(AnimationPresentation.BoneName(hover), widerBones[hover]));
        else if (hover != null)
        {
            var text = $"{AnimationPresentation.BoneName(hover)}\n{BonePosing.StateText(BonePosing.StateOf(hover, layer, frame, animated, layerBones), layer)}";
            if (TimelineWindowViews.LandsElsewhere(hover, index[hover], live))
                text += "\n" + TimelineWindowViews.LandsElsewhereHint(index[hover], live!);
            ImGui.SetTooltip(text);
            if (clicked)
                posing.ClickBone(hover, skeleton);
        }
        else if (clicked && !ImGui.GetIO().KeyCtrl && !ImGui.GetIO().KeyShift)
            posing.Selection.Clear();
    }

    private static bool Has(Dictionary<string, int> index, string bone) => index.ContainsKey(bone);

    /// <summary>
    /// The character's body skeleton's bone names by index, to mark bones whose index there is another bone; null when
    /// no character is drawn. None for a clip borrowed from another race and kept: the game converts it for the character's race.
    /// A face's tracks index the character's face skeleton, so a face (<paramref name="skeleton"/>) reads that one.
    /// </summary>
    private string[]? LiveFor(AnimationClip clip, SkeletonDescription skeleton)
    {
        if (clip.Resolution?.ActorModel != null && session.Rebuild?.Model == null)
            return null;
        var face = PoseEdits.FaceSkeleton(skeleton) ? skeleton.Bones.First(bone => bone.Name.StartsWith("j_f_", StringComparison.Ordinal)).Name : null;
        try { return session.Playback.ActorBoneNames(face); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Every bone of the skeleton as a tree, or the ones a search finds as a flat list, coloured like the map's dots. In a prop's view
    /// only the bones it lists (<paramref name="listed"/>), each shown as moving: its base moves them all.
    /// </summary>
    private void DrawBoneList(SkeletonDescription skeleton, MotionLayer? layer, int frame, AnimationTimelineSource fresh, IReadOnlyDictionary<string, int>? listed)
    {
        var (_, children) = posing.BoneTree(skeleton);
        var animated = listed != null ? null : posing.Moving(fresh, skeleton);
        // The character's bone order says nothing about a prop's.
        live = listed != null ? null : LiveFor(fresh.Clip, skeleton);
        Lu.SearchBox("##bones-search", ref boneSearch, "Search bones");
        using var list = ImRaii.Child("##bones-list", Vector2.Zero, false);
        if (!list.Success)
            return;
        if (boneSearch.Length > 0)
        {
            for (var b = 0; b < skeleton.Bones.Length; b++)
            {
                var name = skeleton.Bones[b].Name;
                if (listed?.ContainsKey(name) == false || !AnimationPresentation.BoneName(name).Contains(boneSearch, StringComparison.OrdinalIgnoreCase))
                    continue;
                DrawBoneRow(skeleton, b, layer, frame, animated, ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen);
            }
            return;
        }
        for (var b = 0; b < skeleton.Bones.Length; b++)
            if (skeleton.Bones[b].Parent < 0)
                DrawBoneBranch(skeleton, children, b, 0, layer, frame, animated, listed);
    }

    /// <summary>A bone's row and, while it is open, its children's; a bone <paramref name="listed"/> leaves out goes with the bones below it.</summary>
    private void DrawBoneBranch(SkeletonDescription skeleton, int[][] children, int bone, int depth, MotionLayer? layer, int frame,
        IReadOnlySet<string>? animated, IReadOnlyDictionary<string, int>? listed)
    {
        if (listed?.ContainsKey(skeleton.Bones[bone].Name) == false)
            return;
        var shown = listed == null ? children[bone] : [.. children[bone].Where(child => listed.ContainsKey(skeleton.Bones[child].Name))];
        var leaf = shown.Length == 0;
        var flags = leaf ? ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen
            : depth < 3 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        if (!DrawBoneRow(skeleton, bone, layer, frame, animated, flags) || leaf)
            return;
        foreach (var child in shown)
            DrawBoneBranch(skeleton, children, child, depth + 1, layer, frame, animated, listed);
        ImGui.TreePop();
    }

    /// <summary>One bone's row; true when it is open and its children follow.</summary>
    private bool DrawBoneRow(SkeletonDescription skeleton, int bone, MotionLayer? layer, int frame, IReadOnlySet<string>? animated,
        ImGuiTreeNodeFlags flags)
    {
        var name = skeleton.Bones[bone].Name;
        var state = BonePosing.StateOf(name, layer, frame, animated, posing.BonesOf(layer, skeleton));
        if (posing.Selection.Contains(name))
            flags |= ImGuiTreeNodeFlags.Selected;
        var elsewhere = TimelineWindowViews.LandsElsewhere(name, bone, live);
        bool open;
        using (ImRaii.PushColor(ImGuiCol.Text, elsewhere ? Theme.Warning : BonePosing.StateColour(state, layer), elsewhere || state != BoneState.Animated))
            open = ImGui.TreeNodeEx($"{AnimationPresentation.BoneName(name)}{(state == BoneState.Keyed ? "  · key" : "")}##bone-{bone}",
                flags | ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && !ImGui.IsItemToggledOpen())
            posing.ClickBone(name, skeleton);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(elsewhere ? BonePosing.StateText(state, layer) + "\n" + TimelineWindowViews.LandsElsewhereHint(bone, live!) : BonePosing.StateText(state, layer));
        return open;
    }

    /// <summary> The panel beside the map: the bone editor with the ball, an amplitude's bones, or how to start. </summary>
    private void DrawBonesPanel(TimelineEditor current, AnimationTimelineSource loaded, MotionLayer? layer, SkeletonDescription skeleton)
    {
        var readOnly = session.ReadOnly;
        if (layer == null)
        {
            Lu.HintWrapped("Select a bone layer in the timeline to pose its bones, or add one over the whole clip.");
            ImGui.Spacing();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plus, "Add layer", null, null, null, null))
                ImGui.OpenPopup("##bones-add-layer");
            DrawAddLayerMenu(current, readOnly);
            return;
        }
        Lu.Icon(TimelineUi.LayerIcon(layer.Kind), TimelineWindowViews.LayerColour(layer.Kind));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, MotionEdits.KindName(layer.Kind));
        ImGui.Spacing();
        if (layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Idle or MotionLayerKind.Swing or MotionLayerKind.Smooth or MotionLayerKind.Noise or
            MotionLayerKind.Repeat or MotionLayerKind.CopyMotion && layer.Fix?.Kind != MotionFixKind.Clipping)
            boneEditor.DrawLimit(current, layer, skeleton, readOnly);
        // Fix clipping always works on every arm bone: nothing to pick or key.
        else if (layer.Fix?.Kind == MotionFixKind.Clipping)
            Lu.HintWrapped(TimelineWindowViews.FixClippingHint);
        // A balance always works on the hips and the feet: nothing to pick or key.
        else if (layer.Kind == MotionLayerKind.Balance)
            Lu.HintWrapped("Moves the hips over the feet.");
        // A mix picks its bones by face part and side in the layer panel: nothing to pick or key here.
        else if (layer.Kind is MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes)
            Lu.HintWrapped(TimelineWindowViews.LayerKindHint(layer.Kind));
        // A jiggle picks its bones by its parts in the layer panel, and a tail finds the tail's bones itself: nothing to pick or key here.
        else if (layer.Kind is MotionLayerKind.Jiggle or MotionLayerKind.Tail)
            Lu.HintWrapped(TimelineWindowViews.LayerKindHint(layer.Kind));
        else if (layer.Kind == MotionLayerKind.LookAt)
        {
            LookFields.DrawBones(current, layer, readOnly);
            Lu.HintWrapped(layer.Look?.Follow is { } follow
                ? $"Follows {AnimationPresentation.BoneName(follow)}."
                : "Move the target on the character with the gizmo to key it at the playhead.");
            boneEditor.DrawGizmoWaits(layer, current.Playhead, skeleton);
        }
        else if (layer.Kind == MotionLayerKind.Symmetry)
        {
            if (posing.Selection.Primary is { } primary && posing.BonesOf(layer, skeleton)?.Changed.Contains(primary) == true)
                Lu.HintWrapped("Copied from the other side. Add an Offset layer above this one to adjust it.");
            boneEditor.DrawSymmetryBones(current, layer, skeleton, readOnly);
        }
        else if (layer.Kind == MotionLayerKind.Pin)
            // Its own hint says what to select; a pin holding its turn gets the ball for its key's turn; with the bones on the
            // character the gizmo choice says what the gizmo waits for.
            boneEditor.DrawPinButtons(current, layer, skeleton, loaded, readOnly);
        // A prop's link follows its character's bone: no keys here, and its bones are picked in the layer panel.
        else if (layer.Link is { Owner: true } owned)
            Lu.HintWrapped(TimelineWindowViews.OwnerLinkText(owned));
        else if (layer.Kind == MotionLayerKind.Link)
        {
            // A link follows its partner: no keys here; the gizmo says to edit a layer above.
            LinkFields.DrawState(layer, session);
            boneEditor.DrawGizmoWaits(layer, current.Playhead, skeleton);
        }
        else if (layer.Kind == MotionLayerKind.Penetration)
        {
            // A penetration layer follows its partner too: its state line, no keys.
            PenetrationFields.DrawState(layer, session);
            boneEditor.DrawGizmoWaits(layer, current.Playhead, skeleton);
        }
        else if (layer.Kind == MotionLayerKind.Impact)
            // An impact finds its own hits: its state line, no keys.
            ImpactFields.DrawState(layer, session);
        else
            boneEditor.Draw(current, layer, skeleton, loaded, readOnly);
        if (BoneEditor.ShowsBreakdown(layer.Kind))
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            boneEditor.DrawBreakdown(current, layer, skeleton, loaded, readOnly);
        }
        // Saved poses and the pose library hold a character's bones, not a prop's.
        if (layer.Kind == MotionLayerKind.Pose && !session.PropShown)
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            poseSources.Draw(current, layer, skeleton, loaded, readOnly);
        }
    }

    /// <summary> The Add layer menu: the Timeline's layer menu, with a link's picker opening in this window. </summary>
    private void DrawAddLayerMenu(TimelineEditor current, bool readOnly)
    {
        using var popup = ImRaii.Popup("##bones-add-layer");
        if (popup.Success)
            layerMenu.Draw(current, bones: true);
    }

    /// <summary> In the Bones window: undo and redo, the arrows step the playhead, Space plays or pauses. </summary>
    private void HandleBonesKeys(TimelineEditor current)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            return;
        var io = ImGui.GetIO();
        if (io.WantTextInput)
            return;
        // The arrows step the playhead here; the game must not take them as well.
        ImGui.SetNextFrameWantCaptureKeyboard(true);
        keys.Claim();
        if (ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;
        var readOnly = session.ReadOnly;
        if (keys.Ctrl && keys.Pressed(ImGuiKey.Z, VirtualKey.Z, ctrl: true))
        {
            if (!readOnly)
                current.Key(keys.Shift ? TimelineKey.Redo : TimelineKey.Undo);
        }
        else if (keys.Ctrl && keys.Pressed(ImGuiKey.Y, VirtualKey.Y, ctrl: true))
        {
            if (!readOnly)
                current.Key(TimelineKey.Redo);
        }
        else if (!keys.Alt && keys.Pressed(ImGuiKey.LeftArrow, VirtualKey.LEFT, true))
        {
            if (current.Key(TimelineKey.Left, keys.Shift))
                timelinePreview.PauseForStep();
        }
        else if (!keys.Alt && keys.Pressed(ImGuiKey.RightArrow, VirtualKey.RIGHT, true))
        {
            if (current.Key(TimelineKey.Right, keys.Shift))
                timelinePreview.PauseForStep();
        }
        else if (!keys.Ctrl && !keys.Alt && keys.Pressed(ImGuiKey.Space, VirtualKey.SPACE, ctrl: false))
            playBar.PlayKey();
    }
}
