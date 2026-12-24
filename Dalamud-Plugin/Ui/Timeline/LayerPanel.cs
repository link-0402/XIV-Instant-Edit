using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The selected bone layer in the side panel: its timing, amount and the parts of a bone it changes, its keys and the
/// selected key's ease, a match's length and loop, and a line on the bones it works on with Pose in Bones window, where
/// its bones are picked and posed. A field's changes until it is left are one undo step, and Live shows each change as it
/// is made.
/// </summary>
internal sealed class LayerPanel(TimelineSession session, MotionDecode decode, BonePosing posing, Window bonesWindow, Action pause)
{
    // The layer the selection last started on: a newly chosen layer with nothing selected starts on its first bone.
    private string? selectionLayer;
    // The ease curve handle being dragged: 0 or 1, -1 for none.
    private int easeHandle = -1;
    // The open pin bone list's search; only one combo is open at a time.
    private static string pinFilter = string.Empty;
    private readonly HandShapePanel hands = new(session, posing);
    // The summary line of the layer last drawn, kept while its record, its changed frames and whose character it is on are the same.
    private (MotionLayer? Layer, int? Frames, bool Own, SkeletonDescription? Skeleton, string? Text) summaryShown;
    // The Motion keys summary last drawn, kept while its plan and layer are the same.
    private (MotionKeyPlan? Plan, MotionLayer? Layer, string? Text) keysShown;

    public void Draw(TimelineEditor current, MotionLayer layer, AnimationTimelineSource loaded)
    {
        var readOnly = session.ReadOnly;
        // A prop's layers name the prop's bones.
        var skeleton = session.PropShown ? session.ShownSkeleton() : session.EditingSkeleton(loaded);
        if (skeleton != null)
        {
            posing.KeepSelection(skeleton);
            if (selectionLayer != layer.Key)
            {
                selectionLayer = layer.Key;
                if (posing.Selection.Count == 0 && (layer.Keys.SelectMany(key => key.Bones.Keys).FirstOrDefault() ?? layer.Bones.FirstOrDefault() ?? layer.Pins.FirstOrDefault()?.Bone ?? layer.Link?.Bone ??
                        (layer.Penetration is { } penetration ? PenetrationBone(penetration) : null)) is { } first &&
                    posing.BoneTree(skeleton).Index.ContainsKey(first))
                    posing.Selection.Only(first);
            }
        }

        Lu.Icon(TimelineUi.LayerIcon(layer.Kind), TimelineWindowViews.LayerColour(layer.Kind));
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly))
        {
            var name = layer.Name;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(80), ImGui.GetContentRegionAvail().X - Theme.Scaled(48)));
            var renamed = ImGui.InputText("##layer-name", ref name, MotionEdits.MaxName);
            TrackLayer(current, renamed, renamed ? layer with { Name = name } : null);
            ImGui.SameLine();
            var on = layer.Enabled;
            if (Lu.Checkbox("##layer-on", ref on))
                current.Commit(MotionEdits.SetEnabled(current.Document, layer.Key, on));
            Tours.TourTargets.Mark(Tours.TourTargetIds.LayerPanelOn);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(layer.Enabled ? "On. Untick to preview and save without this layer." : "Off. Tick to apply this layer again.");
        Lu.HintWrapped(TimelineWindowViews.LayerHint(layer));
        ImGui.Spacing();
        if (layer.Kind == MotionLayerKind.Symmetry)
            using (ImRaii.Disabled(readOnly))
                DrawFrom(current, layer);

        // A match ends on the clip's last frame and its blend is its fade: only its length is set. A close loop is anchored the
        // same way, with a place besides, and has no game fade.
        var match = MotionEdits.IsMatch(layer);
        var close = layer.Fix?.Kind == MotionFixKind.CloseLoop;
        var hand = layer.Fix is { Kind: MotionFixKind.HandShape, Hand: { } shape } ? shape : null;
        var reset = layer.Fix?.Kind == MotionFixKind.ResetRoot;
        // A still face is one shape: its layers have no span or fades, only how much they change it. Drawn above the table: a table
        // draws nothing before its first row.
        var still = !match && !close && current.Document.Face is { Still: true };
        if (still)
            Lu.HintWrapped(layer.Kind == MotionLayerKind.MouthShapes ? MouthShapesViews.StillHint
                : TimelineFace.NeedsMoving(layer.Kind) ? "A still face is one shape. Tick Moves under Length to let this layer move it."
                : "A still face holds one shape, so keys go on the first frame.");
        using (var facts = ImRaii.Table("##layer-facts", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                using (ImRaii.Disabled(readOnly))
                {
                    if (layer.Timing is { } timing)
                        DrawMotionKeys(current, layer, timing, loaded);
                    if (match)
                    {
                        DrawBlendOver(current, layer);
                        DrawSmoothSeam(current, layer);
                        DrawGameFade(layer, loaded);
                    }
                    else if (close)
                    {
                        DrawBlendOver(current, layer);
                        DrawSmoothSeam(current, layer);
                        DrawPlace(current, layer, readOnly);
                    }
                    // The Motion keys layer always covers the whole clip: no span or fades to set.
                    else if (!still && layer.Timing == null)
                    {
                        FrameField(current, layer, "Starts", "##layer-start", layer.Start, (began, start) => began with { Start = start });
                        FrameField(current, layer, "Ends", "##layer-end", layer.End, (began, end) => began with { End = end });
                        FrameField(current, layer, "Fade in", "##layer-fade-in", layer.FadeIn, (began, fade) => began with { FadeIn = fade });
                        FrameField(current, layer, "Fade out", "##layer-fade-out", layer.FadeOut, (began, fade) => began with { FadeOut = fade });
                    }
                    DrawAmount(current, layer);
                    // A match or a close loop is anchored to the clip's ends, and a still face has no span to weigh over.
                    if (MotionEdits.TakesWeights(layer) && current.Document.Face is not { Still: true })
                        DrawWeight(current, layer);
                    // A hand shape turns finger bones only, a root reset the root; a pin holds a spot and a turn, whatever parts are set, and a look only turns.
                    if (hand != null)
                        hands.DrawFields(current, layer, hand);
                    else if (reset)
                        DrawAxes(current, layer);
                    else if (layer.Fix?.Kind == MotionFixKind.NaturalJoints)
                        DrawChecks(current, layer);
                    else if (layer.Fix?.Kind == MotionFixKind.Clipping)
                        DrawClipFields(current, layer, loaded, readOnly);
                    // A mix and mouth shapes always turn, move and scale, and a tail only turns.
                    else if (layer.Kind is not (MotionLayerKind.Pin or MotionLayerKind.LookAt or MotionLayerKind.Link or MotionLayerKind.Balance or MotionLayerKind.ExpressionMix or
                             MotionLayerKind.Penetration or MotionLayerKind.MouthShapes or MotionLayerKind.Impact or MotionLayerKind.Tail))
                        DrawComponents(current, layer);
                    if (layer.Kind == MotionLayerKind.Swing)
                        SwingFields.Draw(current, layer, skeleton);
                    else if (layer.Kind == MotionLayerKind.Smooth)
                        SwingFields.DrawWindow(current, layer);
                    else if (layer.Kind == MotionLayerKind.Noise)
                        SwingFields.DrawNoise(current, layer);
                    else if (layer.Kind == MotionLayerKind.Jiggle)
                        SwingFields.DrawJiggle(current, layer, skeleton);
                    else if (layer.Kind == MotionLayerKind.Tail)
                        SwingFields.DrawTail(current, layer, skeleton);
                    else if (layer.Kind == MotionLayerKind.LookAt)
                        LookFields.Draw(current, layer, skeleton, session);
                    else if (layer.Kind == MotionLayerKind.Repeat)
                        RepeatFields.Draw(current, layer);
                    else if (layer.Kind == MotionLayerKind.Balance)
                        BalanceFields.Draw(current, layer);
                    else if (layer.Kind == MotionLayerKind.MouthShapes)
                        DrawMouthBlend(current, layer);
                    // A look that follows a bone has no keys to go between; mouth shapes ease by their own Blend.
                    if (layer.Kind is not (MotionLayerKind.Amplitude or MotionLayerKind.Symmetry or MotionLayerKind.Fix or MotionLayerKind.Idle or MotionLayerKind.Swing or
                        MotionLayerKind.Smooth or MotionLayerKind.Noise or MotionLayerKind.Link or MotionLayerKind.Repeat or MotionLayerKind.Balance or
                        MotionLayerKind.CopyMotion or MotionLayerKind.ExpressionMix or MotionLayerKind.Penetration or MotionLayerKind.MouthShapes or
                        MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail) &&
                        layer.Look?.Follow == null)
                        DrawInterpolation(current, layer);
                    // The Motion keys layer marks the motion's own poses, and a still face is one frame: neither has frames near a key.
                    if (layer is { Kind: MotionLayerKind.Offset, Timing: null } && current.Document.Face is not { Still: true })
                        DrawReach(current, layer);
                }
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        if (match)
        {
            DrawReread(layer, loaded, readOnly);
            ImGui.Spacing();
        }
        else if (close)
        {
            // The evaluator skips a close loop on a clip the game doesn't loop. The pin note is in the layer's hint above.
            if (!current.Loops)
            {
                Lu.HintWrapped("This clip doesn't loop, so this layer does nothing.");
                ImGui.Spacing();
            }
        }
        PollIdle(current);
        PollCopy(current);
        // Bones are picked and posed in the Bones window: here a line on them and the button that opens it.
        if (skeleton == null)
        {
            Lu.HintWrapped(session.Fresh(loaded).Clip.Resolution?.Reason ?? TimelineWindowViews.SkeletonUnknown);
            DrawPosing(layer);
        }
        else if (layer.Kind == MotionLayerKind.Idle)
        {
            DrawIdle(current, layer, loaded, skeleton, readOnly);
            ImGui.Spacing();
            DrawPosing(layer);
        }
        else if (layer.Kind == MotionLayerKind.CopyMotion)
        {
            DrawCopy(current, layer, loaded, skeleton, readOnly);
            ImGui.Spacing();
            DrawPosing(layer);
        }
        // A mix's bones are its face parts and side, so it has no line on them or Pose in Bones window.
        else if (layer.Kind == MotionLayerKind.ExpressionMix)
            DrawExpressionMix(current, layer, skeleton, readOnly);
        // Mouth shapes pick their bones by shape and side too.
        else if (layer.Kind == MotionLayerKind.MouthShapes)
            DrawMouthShapes(current, layer, readOnly);
        else if (hand != null)
        {
            hands.Draw(current, layer, hand, loaded, skeleton, readOnly);
            ImGui.Spacing();
            DrawPosing(layer);
        }
        else if (reset)
        {
            Lu.HintWrapped("Changes the root bone only, so the whole body turns with it.");
            DrawPosing(layer);
        }
        else if (layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Smooth or MotionLayerKind.Symmetry or MotionLayerKind.Repeat)
            DrawPosing(layer);
        else if (layer.Kind is MotionLayerKind.Swing or MotionLayerKind.Noise)
        {
            DrawPosing(layer);
            SwingFields.DrawNotes(layer);
        }
        else if (layer.Kind == MotionLayerKind.Balance)
        {
            BalanceFields.DrawFacts(posing.BoneTree(skeleton).Index, posing.BalanceFacts(loaded, current.Document, layer));
            DrawPosing(layer);
        }
        else if (layer.Kind == MotionLayerKind.LookAt)
        {
            LookFields.DrawState(layer, session);
            DrawPosing(layer);
            if (layer.Look?.Follow == null)
            {
                ImGui.Spacing();
                DrawLayerKeys(current, layer);
                using (ImRaii.Disabled(readOnly))
                    DrawSpread(current, layer);
                if (current.SelectedKey is { } lookKeyFrame && MotionEdits.KeyIndex(layer, lookKeyFrame) is var lookKeyAt and >= 0)
                {
                    ImGui.Spacing();
                    DrawKeyEase(current, layer, layer.Keys[lookKeyAt], readOnly);
                }
            }
        }
        else if (layer.Kind == MotionLayerKind.Link)
        {
            // A prop's link picks one of the prop's bones and one of its character's.
            if (layer.Link is { Owner: true })
                LinkFields.DrawOwner(current, layer, session.Prop?.Data is { } prop ? PropRows.ListedBones(prop.Layout) : [], session.EditingSkeleton(loaded),
                    readOnly);
            else
                LinkFields.Draw(current, layer, skeleton, posing.BoneTree(skeleton).Index, session, readOnly);
            ImGui.Spacing();
            DrawPosing(layer);
        }
        else if (layer.Kind == MotionLayerKind.Penetration)
        {
            PenetrationFields.Draw(current, layer, skeleton, posing.BoneTree(skeleton).Index, session, readOnly);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            DrawPosing(layer);
        }
        else if (layer.Kind == MotionLayerKind.Impact)
        {
            ImpactFields.Draw(current, layer, skeleton, session, readOnly);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            DrawPosing(layer);
        }
        // A jiggle picks its bones by its parts and a tail finds the tail's: its line counts them, and the Bones window shows them.
        else if (layer.Kind is MotionLayerKind.Jiggle or MotionLayerKind.Tail)
            DrawPosing(layer, skeleton);
        else if (layer.Kind == MotionLayerKind.Pin)
        {
            DrawPins(current, layer, skeleton, loaded, readOnly);
            ImGui.Spacing();
            DrawPosing(layer);
            if (layer.Pins.Any(pin => !pin.Planted))
            {
                ImGui.Spacing();
                DrawLayerKeys(current, layer);
                using (ImRaii.Disabled(readOnly))
                    DrawSpread(current, layer);
                if (current.SelectedKey is { } pinKeyFrame && MotionEdits.KeyIndex(layer, pinKeyFrame) is var pinKeyAt and >= 0)
                {
                    ImGui.Spacing();
                    DrawKeyEase(current, layer, layer.Keys[pinKeyAt], readOnly);
                }
            }
        }
        else
        {
            DrawPosing(layer);
            ImGui.Spacing();
            DrawLayerKeys(current, layer);
            using (ImRaii.Disabled(readOnly))
                DrawSpread(current, layer);
            if (current.SelectedKey is { } keyFrame && MotionEdits.KeyIndex(layer, keyFrame) is var keyAt and >= 0)
            {
                ImGui.Spacing();
                DrawKeyEase(current, layer, layer.Keys[keyAt], readOnly);
            }
        }

        ImGui.Spacing();
        using (ImRaii.Disabled(readOnly))
        {
            if (ImGui.Button("Duplicate"))
                current.DuplicateLayer();
            ImGui.SameLine();
            if (ImGui.Button("Delete layer"))
                current.Commit(MotionEdits.Remove(current.Document, layer.Key));
        }
    }

    /// <summary>The bone a penetration layer starts the selection on, one it moves: the shaft's top for giving, the opening's left side for receiving.</summary>
    public static string PenetrationBone(MotionPenetration penetration) =>
        penetration.Role == PenetrationRole.Receiving ? MotionPenetrations.Sides(penetration.Target).Left : MotionPenetrations.ShaftBones[0];

    /// <summary>
    /// One line on the bones the layer works on: how many it is limited to, keys, copies, turns, swings, wobbles, smooths or repeats,
    /// or how many pins it has; for a link the bones it joins, its partner named by <paramref name="nameOf"/>; for a penetration whose
    /// opening it follows or whom it opens for (<see cref="TimelineWindowViews.LayerContent"/>). Null for a hand shape or
    /// a root reset, whose bones are set by what they do, and for the Motion keys layer. A Fix clipping layer counts the
    /// <paramref name="changedFrames"/> its marks cover, once found; where the workspace isn't on your own character (<paramref name="ownBody"/>
    /// false) it never says it waits for a measure.
    /// </summary>
    public static string? Summary(MotionLayer layer, Func<Guid?, string?>? nameOf = null, int? changedFrames = null, bool ownBody = true,
        SkeletonDescription? skeleton = null)
    {
        // The Motion keys layer's line is its own, under Detail.
        if (layer.Fix?.Kind is MotionFixKind.HandShape or MotionFixKind.ResetRoot || layer.Timing != null)
            return null;
        var bones = layer.Bones.IsDefaultOrEmpty ? 0 : layer.Bones.Distinct().Count();
        return layer.Kind switch
        {
            MotionLayerKind.Fix when layer.Fix?.Kind == MotionFixKind.Clipping => layer.Fix.Body == null ? ownBody ? "Every arm bone. Has no effect until the body is measured." : "Every arm bone."
                : changedFrames is { } frames ? $"Every arm bone. Changed {frames} {(frames == 1 ? "frame" : "frames")}." : "Every arm bone.",
            MotionLayerKind.Fix when bones == 0 && layer.Fix?.Kind == MotionFixKind.NaturalJoints => "Every bone except wrists and fingers",
            MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Idle => bones == 0 ? "All bones" : $"Limited to {Count(bones, "bone")}",
            MotionLayerKind.Offset or MotionLayerKind.Pose => Keyed(layer) is var keyed and > 0 ? $"{Count(keyed, "bone")} keyed" : "No bones keyed",
            MotionLayerKind.Symmetry => $"Copies {Count(bones, "bone")}",
            MotionLayerKind.CopyMotion => bones == 0 ? "Copies every bone" : $"Copies {Count(bones, "bone")}",
            MotionLayerKind.ExpressionMix => MotionExpressionMixes.Summary(layer.Mix),
            MotionLayerKind.MouthShapes => MouthShapesViews.Summary(layer.Mouth),
            MotionLayerKind.Pin => layer.Pins.IsDefaultOrEmpty ? "No pins" : Count(layer.Pins.Length, "pin"),
            MotionLayerKind.LookAt => $"Turns {Count(bones, "bone")}",
            MotionLayerKind.Noise => $"Wobbles {Count(bones, "bone")}",
            MotionLayerKind.Swing => $"Swings {Count(bones, "bone")}",
            MotionLayerKind.Smooth => bones == 0 ? "Smooths every bone" : $"Smooths {Count(bones, "bone")}",
            MotionLayerKind.Repeat => bones == 0 ? "Repeats every bone" : $"Repeats {Count(bones, "bone")}",
            MotionLayerKind.Link => layer.Link is { } link ? TimelineWindowViews.LinkSummary(link, nameOf ?? (_ => null)) : null,
            MotionLayerKind.Penetration => layer.Penetration != null ? TimelineWindowViews.LayerContent(layer, nameOf) : null,
            MotionLayerKind.Impact => layer.Impact != null ? TimelineWindowViews.LayerContent(layer, nameOf) : null,
            MotionLayerKind.Jiggle => skeleton != null ? $"Jiggles {Count(MotionJiggles.Moved(skeleton, layer).Length, "bone")}" : null,
            MotionLayerKind.Tail => skeleton == null ? null : MotionTails.Moved(skeleton, layer).Length is var tail and > 0 ? $"Trails {Count(tail, "tail bone")}"
                : NoTail,
            _ => null,
        };
    }

    /// <summary> A tail layer's line on a skeleton without tail bones. </summary>
    public const string NoTail = "This skeleton has no tail.";

    /// <summary> How many bones the layer's keys set, each counted once. </summary>
    private static int Keyed(MotionLayer layer) =>
        layer.Keys.IsDefaultOrEmpty ? 0 : layer.Keys.SelectMany(key => key.Bones.Keys).Distinct().Count();

    /// <summary> "1 bone", "3 bones" or "no bones" for <paramref name="thing"/> "bone". </summary>
    private static string Count(int count, string thing) => count switch
    {
        0 => $"no {thing}s",
        1 => $"1 {thing}",
        _ => $"{count} {thing}s",
    };

    /// <summary>
    /// The summary line in muted text, when the layer has one, and Pose in Bones window, which opens the Bones window or brings it to front.
    /// A jiggle's line counts its bones on <paramref name="skeleton"/>.
    /// </summary>
    private void DrawPosing(MotionLayer layer, SkeletonDescription? skeleton = null)
    {
        // A layer's record changes with every edit, so the same one keeps its line; a Fix clipping's count comes with its marks, later.
        var frames = layer.Fix?.Kind == MotionFixKind.Clipping && session.Editor is { } editor
            ? ClipMeasure.SummaryFrames(editor.JointMarks, editor.JointMarksCurrent, layer.Key) : null;
        var own = layer.Fix?.Kind != MotionFixKind.Clipping || session.OwnBody;
        if (!ReferenceEquals(summaryShown.Layer, layer) || summaryShown.Frames != frames || summaryShown.Own != own || !ReferenceEquals(summaryShown.Skeleton, skeleton))
            summaryShown = (layer, frames, own, skeleton, Summary(layer, session.PartnerName, frames, own, skeleton));
        if (summaryShown.Text is { } summary)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, summary);
        }
        if (ImGui.Button("Pose in Bones window"))
        {
            bonesWindow.IsOpen = true;
            bonesWindow.BringToFront();
        }
        Tours.TourTargets.Mark(Tours.TourTargetIds.LayerPanelPoseInBones);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(session.Editor?.Document.Face != null ? "Pick and pose this layer's face bones." : "Pick and pose this layer's bones on a body map.");
    }

    /// <summary>
    /// A pin layer's pins, one block each: the bone with a button to unpin it, what it holds, what it rides
    /// with, how far up it bends and when it holds; for a planted pin how readily it counts as down and where
    /// the motion has it down. Every change is one undo step. Then why a pin can't do what it should.
    /// </summary>
    private void DrawPins(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, AnimationTimelineSource loaded, bool readOnly)
    {
        if (layer.Pins.IsEmpty)
        {
            Lu.HintWrapped("No pins yet. Select bones and choose Pin selected in the Bones window.");
            return;
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Pins");
        var facts = layer.Pins.Any(pin => pin.Planted) ? posing.PlantedFacts(loaded, current.Document, layer) : null;
        var index = posing.BoneTree(skeleton).Index;
        foreach (var pin in layer.Pins)
        {
            using var id = ImRaii.PushId(pin.Bone);
            ImGui.Spacing();
            using (ImRaii.Disabled(readOnly))
            {
                if (Lu.GhostIconButton("##unpin", Dalamud.Interface.FontAwesomeIcon.Times, "Unpin this bone"))
                    current.Commit(MotionEdits.RemovePin(current.Document, layer.Key, pin.Bone));
            }
            ImGui.SameLine(0, Theme.Gap);
            // A click selects the bone, for Pin here and the gizmo.
            if (ImGui.Selectable(AnimationPresentation.BoneName(pin.Bone), posing.Selection.Contains(pin.Bone)) && index.ContainsKey(pin.Bone))
                posing.Selection.Only(pin.Bone);
            PinChain? chain = null;
            string? problem = null;
            try
            {
                chain = PinLayers.Chain(skeleton, index, pin);
                // What Live and the save would refuse, such as riding a bone the solve moves.
                PinLayers.Check(skeleton, layer with { Pins = [pin] });
            }
            catch (InvalidDataException e)
            {
                problem = e.Message;
            }
            using (ImRaii.Disabled(readOnly))
            using (var table = ImRaii.Table("##pin-settings", 2, ImGuiTableFlags.SizingFixedFit))
            {
                if (table.Success)
                {
                    ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                    DrawPinSettings(current, layer, pin, skeleton, index, chain, session, posing, loaded, readOnly);
                }
            }
            if (problem != null)
                Lu.HintWrapped(problem);
            else if (chain is { Shape: PinChainShape.None })
                Lu.HintWrapped($"{AnimationPresentation.BoneName(pin.Bone)} is directly under the body, so no bones can bend to hold it.");
            if (pin.Planted && problem == null && chain is not { Shape: PinChainShape.None })
                Lu.HintWrapped(facts == null ? "Reading the motion"
                    : facts.TryGetValue(pin.Bone, out var line) ? line
                    : facts.GetValueOrDefault(string.Empty) ?? "Not held anywhere");
        }
        string[] untracked;
        try
        {
            untracked = [.. PinLayers.Untracked(skeleton, layer, posing.DecodedTracks(skeleton))];
        }
        catch (InvalidDataException)
        {
            untracked = [];
        }
        if (untracked.Length > 0)
        {
            var names = string.Join(", ", untracked.Take(3).Select(AnimationPresentation.BoneName)) + (untracked.Length > 3 ? $" and {untracked.Length - 3} more" : "");
            Lu.HintWrapped($"This layer bends {names}, which the clip doesn't move. Saving adds tracks for them, so physics will stop moving them.");
        }
    }

    /// <summary>
    /// One pin's settings, as fact rows: Holds, Fingers for a hand, the Actor row while a partner is there (<see cref="PinPartnerFields"/>), Attached to, Bends up to,
    /// Bend for a hand or a foot, When, Hold Down (and Threshold for Custom) when planted, and Floor for a planted foot held relative to the character.
    /// </summary>
    private static void DrawPinSettings(TimelineEditor current, MotionLayer layer, MotionPin pin, SkeletonDescription skeleton, Dictionary<string, int> index,
        PinChain? chain, TimelineSession session, BonePosing posing, AnimationTimelineSource loaded, bool readOnly)
    {
        PinChoice(current, layer, "Holds", "##pin-holds", "Hold the bone's position, or its turn as well.",
            pin.HoldTurn ? "Position and turn" : "Position", () => [(false, "Position"), (true, "Position and turn")], pin.HoldTurn,
            holds => pin with { HoldTurn = holds });
        if (pin.Bone is PinChains.HandL or PinChains.HandR)
            PinChoice(current, layer, "Fingers", "##pin-fingers", "Hold keeps the fingers' curl while the hand is held.",
                pin.Fingers ? "Hold" : "Follow the motion", () => [(false, "Follow the motion"), (true, "Hold")], pin.Fingers,
                fingers => pin with { Fingers = fingers });

        if (PinPartnerFields.Draw(current, layer, pin, session, posing, loaded, index, readOnly))
        {
            // A bone the pin's own solve moves would chase itself: everything from the chain's top down.
            var top = chain is null ? (index.TryGetValue(pin.Bone, out var own) ? own : -1) : chain.Bones.IsEmpty ? chain.End : chain.Bones[0];
            // A pin on a partner's bone rides none of these: no choice is shown as picked.
            var riding = MotionPins.OwnRelativeTo(pin);
            PinChoice(current, layer, "Attached to", "##pin-relative", "What the pin follows: the character (fixed) or a bone, such as a knee. Changing this removes the pin's keys.",
                pin.Partner != null ? TimelineWindowViews.PinPickBone : riding is { } bone ? AnimationPresentation.BoneName(bone) : "Character",
                () => [(null, "Character"), .. Enumerable.Range(0, skeleton.Bones.Length)
                    .Where(b => b != top && !BonePosing.IsBelow(skeleton, b, top))
                    .Select(b => ((string?)skeleton.Bones[b].Name, AnimationPresentation.BoneName(skeleton.Bones[b].Name)))],
                pin.Partner != null ? NotRiding : riding, relative => pin with { RelativeTo = relative, Partner = null }, true);
        }

        string fallback;
        ImmutableArray<string> choices;
        // Default is offered unless the pin rides a bone the default top would bend.
        var offerDefault = true;
        try
        {
            var usual = PinChains.DefaultTop(skeleton, pin.Bone);
            fallback = usual != null ? $"Default ({AnimationPresentation.BoneName(usual)})" : "Default (nothing bends)";
            choices = PinChains.TopChoices(skeleton, pin.Bone, MotionPins.OwnRelativeTo(pin));
            offerDefault = usual == null || pin.Top == null || choices.Contains(usual);
        }
        catch (InvalidDataException)
        {
            fallback = "Default";
            choices = [];
        }
        PinChoice(current, layer, "Bends up to", "##pin-top", "The highest bone that can bend to hold the pin.",
            pin.Top is { } highest ? AnimationPresentation.BoneName(highest) : fallback,
            () => [.. offerDefault ? new[] { ((string?)null, fallback) } : Array.Empty<(string?, string)>(), .. choices.Select(name => ((string?)name, AnimationPresentation.BoneName(name)))],
            pin.Top, highest => pin with { Top = highest }, true);

        // A limb's knee or elbow bends where the solver picks; Bend turns it about the line to the held spot. One undo step per drag.
        if (chain is { Shape: PinChainShape.Limb })
        {
            TimelineUi.Fact("Bend");
            var bend = pin.Bend;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
            var changed = ImGui.SliderFloat("##pin-bend", ref bend, -180, 180, "%.0f°", ImGuiSliderFlags.AlwaysClamp);
            if (ImGui.IsItemActivated())
                current.BeginFieldEdit();
            if (changed)
                current.Change(MotionEdits.SetPin(current.Document, layer.Key, pin with { Bend = Math.Clamp(bend, -180, 180) }));
            if (ImGui.IsItemDeactivated())
                current.EndFieldEdit();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Turns the knee or elbow around the line to the pin. Ctrl+click to type.");
        }

        PinChoice(current, layer, "When", "##pin-when", "At keys holds where you place keys. When planted holds the bone whenever the motion rests it, such as a foot on the floor.",
            pin.Planted ? "When planted" : "At keys", () => [(false, "At keys"), (true, "When planted")], pin.Planted,
            planted => pin with { Planted = planted });
        if (pin.Planted)
        {
            // Custom (null) sets a threshold, starting from the preset's speed.
            var custom = pin.Threshold > 0;
            PinChoice<PinSensitivity?>(current, layer, "Hold down", "##pin-sensitivity", "Strict holds the bone in place more firmly, even while the limb moves.",
                custom ? "Custom" : TimelineUi.HoldDown(pin.Sensitivity),
                () => [.. TimelineUi.HoldDowns.Select(preset => ((PinSensitivity?)preset, TimelineUi.HoldDown(preset))), ((PinSensitivity?)null, "Custom")],
                custom ? null : pin.Sensitivity,
                sensitivity => sensitivity is { } preset ? pin with { Sensitivity = preset, Threshold = 0 } : pin with { Threshold = PinPlanting.Limits(pin.Sensitivity).Speed });
            if (custom)
                DrawPinThreshold(current, layer, pin);
        }
        if (pin is { Planted: true, RelativeTo: null, Bone: PinChains.FootL or PinChains.FootR })
            PinChoice(current, layer, "Floor", "##pin-floor",
                "On the floor places the foot flat on the ground, unless it is tilted sharply, as when kneeling.",
                pin.Floor ? "On the floor" : "As in the motion", () => [(false, "As in the motion"), (true, "On the floor")], pin.Floor,
                floor => pin with { Floor = floor });
    }

    /// <summary>A planted pin's custom threshold, in cm/s: the speed under which its bone counts as down. One undo step per drag.</summary>
    private static void DrawPinThreshold(TimelineEditor current, MotionLayer layer, MotionPin pin)
    {
        TimelineUi.Fact("Threshold");
        var speed = pin.Threshold * 100;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat("##pin-threshold", ref speed, PinPlanting.MinThreshold * 100, PinPlanting.MaxThreshold * 100, "%.1f cm/s",
            ImGuiSliderFlags.AlwaysClamp);
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.Change(MotionEdits.SetPin(current.Document, layer.Key, pin with { Threshold = Math.Clamp(speed / 100, PinPlanting.MinThreshold, PinPlanting.MaxThreshold) }));
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How fast the bone can move and still count as planted. Higher holds more. Ctrl+click to type.");
    }

    // Attached to's value for a pin on a partner's bone: no choice of this skeleton matches it.
    private const string NotRiding = "\0partner";

    /// <summary>
    /// A fact row with a combo of <paramref name="options"/>, listed only while open; a pick commits the changed pin.
    /// With <paramref name="search"/> (bone lists) a field above the list filters it.
    /// </summary>
    private static void PinChoice<T>(TimelineEditor current, MotionLayer layer, string label, string id, string tooltip, string preview,
        Func<IEnumerable<(T Value, string Name)>> options, T value, Func<T, MotionPin> with, bool search = false)
    {
        TimelineUi.Fact(label);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using (var combo = ImRaii.Combo(id, preview, ImGuiComboFlags.HeightLarge))
        {
            if (combo.Success)
            {
                if (search)
                {
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.IsWindowAppearing())
                    {
                        pinFilter = string.Empty;
                        ImGui.SetKeyboardFocusHere();
                    }
                    ImGui.InputTextWithHint("##pin-search", "Search bones", ref pinFilter, 64);
                }
                var at = 0;
                foreach (var (option, name) in options())
                {
                    at++;
                    if (search && pinFilter.Length > 0 && !name.Contains(pinFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var chosen = EqualityComparer<T>.Default.Equals(option, value);
                    if (ImGui.Selectable($"{name}##{at}", chosen) && !chosen)
                        current.Commit(MotionEdits.SetPin(current.Document, layer.Key, with(option)));
                }
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
    }

    /// <summary>
    /// The layer's weight over time: a tick that edits it on the layer's row in the timeline (a view setting), and Clear
    /// weight, which deletes every point as one undo step.
    /// </summary>
    private static void DrawWeight(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Weight");
        var on = current.WeightLayer == layer.Key;
        if (Lu.Checkbox("##layer-weight", ref on))
            current.SetWeightEditing(layer.Key, on);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Edit this layer's weight on its row.");
        ImGui.SameLine(0, Theme.Scaled(10));
        using (ImRaii.Disabled(layer.Weights.IsEmpty))
            if (ImGui.Button("Clear weight"))
                current.Commit(MotionEdits.ClearWeights(current.Document, layer.Key));
    }

    /// <summary> A frame number field with its time beside it. </summary>
    private static void FrameField(TimelineEditor current, MotionLayer layer, string label, string id, int value, Func<MotionLayer, int, MotionLayer> with)
    {
        TimelineUi.Fact(label);
        var number = value;
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        var changed = ImGui.InputInt(id, ref number, 0, 0);
        TrackLayer(current, changed, layer.Key, began => with(began, Math.Clamp(number, 0, TimelineDocument.MaxFrames)));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, TimelineText.Seconds(value));
    }

    /// <summary>
    /// An anchored layer's length: a match's how many frames before the clip's end it starts blending, a close loop's how many
    /// frames it blends over. One undo step per drag.
    /// </summary>
    private static void DrawBlendOver(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Blend over");
        // The stored length, which cuts, stretches and pastes keep as far as the clip allows.
        var frames = layer.End - layer.Start;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderInt("##fix-length", ref frames, 1, Math.Max(1, current.Document.Length), "%d frames");
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.SetFixLength(layer.Key, frames);
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(layer.Fix?.Kind == MotionFixKind.CloseLoop ? "How many frames to blend over. Ctrl+click to type."
                : "How many frames before the end the blend starts. Ctrl+click to type.");
    }

    /// <summary>
    /// An anchored layer's Smooth seam: how many of its frames at the seam it smooths, at most its length and
    /// <see cref="MotionFix.MaxSeam"/>. One undo step per drag.
    /// </summary>
    private static void DrawSmoothSeam(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact(TimelineWindowViews.SmoothSeamName);
        // Never more than the layer's length: a Blend over shortened since keeps the stored value, but rebuilds no more.
        var most = Math.Min(MotionFix.MaxSeam, layer.End - layer.Start);
        var frames = Math.Min(layer.Fix?.Seam ?? MotionFix.DefaultSeam, most);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderInt("##fix-seam", ref frames, 0, most, "%d frames");
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.SetFixSeam(layer.Key, frames);
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(TimelineWindowViews.SmoothSeamTip);
    }

    /// <summary> A close loop's place: whether it changes the frames before the seam, around it or after it. Each pick is one undo step. </summary>
    private static void DrawPlace(TimelineEditor current, MotionLayer layer, bool readOnly)
    {
        var place = layer.Fix!.Placement;
        TimelineUi.Fact("Placement");
        ImGui.SetNextItemWidth(Theme.Scaled(120));
        using (var combo = ImRaii.Combo("##fix-place", TimelineWindowViews.PlacementName(place)))
        {
            if (combo.Success)
            {
                foreach (var option in Enum.GetValues<JoinPlacement>())
                    if (ImGui.Selectable(TimelineWindowViews.PlacementName(option), option == place) && option != place)
                        current.SetFixPlacement(layer.Key, option);
            }
            else if (!readOnly && LinkUi.ComboWheel.Scroll(Enum.GetValues<JoinPlacement>(), place, out var picked))
                current.SetFixPlacement(layer.Key, picked);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Before blends frames before the loop's end, After blends frames after its start, and Centred does both.");
    }

    // The game fade being dragged, or read after a drag, for the match it belongs to; the layer has the old one until the read lands.
    private (string Layer, int Frames)? fadeEdit;

    /// <summary>
    /// A match's game fade: how many frames before the startup's end the game starts the loop and fades into it. A new
    /// fade reads the loop again at that frame, one undo step. Disabled where Re-read loop is.
    /// </summary>
    private void DrawGameFade(MotionLayer layer, AnimationTimelineSource loaded)
    {
        var reader = session.LoopPose;
        if (fadeEdit is { } stale && (stale.Layer != layer.Key || !reader.Reading && !ImGui.IsAnyItemActive()))
            fadeEdit = null;
        TimelineUi.Fact("Game fade");
        var frames = fadeEdit?.Frames ?? layer.Fix!.Fade;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        using (ImRaii.Disabled(reader.Reading || !loaded.Startup || session.Animations == null))
        {
            if (ImGui.SliderInt("##fix-fade", ref frames, 0, LoopFades.Most, "%d frames"))
                fadeEdit = (layer.Key, Math.Clamp(frames, 0, LoopFades.Most));
            if (ImGui.IsItemDeactivatedAfterEdit() && fadeEdit is { } done && done.Frames != layer.Fix!.Fade)
                reader.Read(loaded, layer.Key, done.Frames);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Frames before the end where the game fades into the loop. Ctrl+click to type.");
    }

    /// <summary> A match's Re-read loop button, whether its game fade was measured, and that it applies last. </summary>
    private void DrawReread(MotionLayer layer, AnimationTimelineSource loaded, bool readOnly)
    {
        Lu.HintWrapped("Applies after every other layer.");
        // The evaluator skips a match on a looping clip.
        if (loaded.Clip.IsLoop)
            Lu.HintWrapped("Only works on a startup that leads into a loop.");
        var reader = session.LoopPose;
        var startup = loaded.Startup && session.Animations != null;
        if (startup)
        {
            if (reader.MeasuredFade(loaded) is not { } measured)
                Lu.HintWrapped($"Game fade not measured yet, using {LoopFades.Default} frames. Play this emote in game once with this window open.");
            else if (measured == layer.Fix!.Fade)
                Lu.HintWrapped("Game fade measured in game.");
            else
            {
                Lu.HintWrapped($"Measured in game: {measured} frames.");
                using (ImRaii.Disabled(readOnly || reader.Reading))
                {
                    if (ImGui.Button("Use measured###fix-measured"))
                        reader.Read(loaded, layer.Key, measured);
                }
            }
        }
        using (ImRaii.Disabled(readOnly || reader.Reading || !startup))
        {
            if (ImGui.Button((reader.Reading ? "Reading the loop" : "Re-read loop") + "###fix-reread"))
                reader.Read(loaded, layer.Key, layer.Fix!.Fade);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(startup ? "Read the loop again after it changes." : TimelineWindowViews.NoLoop);
    }

    private static void DrawAmount(TimelineEditor current, MotionLayer layer)
    {
        var smooth = layer.Fix?.Kind == MotionFixKind.SmoothJitter;
        var natural = layer.Fix?.Kind == MotionFixKind.NaturalJoints;
        var clipping = layer.Fix?.Kind == MotionFixKind.Clipping;
        TimelineUi.Fact(smooth || natural || clipping ? "Strength" : layer.Kind switch
        {
            MotionLayerKind.Link or MotionLayerKind.Penetration => TimelineWindowViews.LinkPullLabel,
            MotionLayerKind.Offset or MotionLayerKind.Idle or MotionLayerKind.Swing or MotionLayerKind.Smooth or MotionLayerKind.Noise or
                MotionLayerKind.LookAt or MotionLayerKind.Repeat or MotionLayerKind.Balance or MotionLayerKind.ExpressionMix or
                MotionLayerKind.MouthShapes or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail => "Strength",
            MotionLayerKind.Amplitude => "Movement",
            MotionLayerKind.Pin => "Pull",
            _ => "Blend",
        });
        var percent = layer.Amount * 100;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat("##layer-amount", ref percent, 0, MotionEdits.MaxAmount(layer.Kind) * 100, "%.0f%%");
        Tours.TourTargets.Mark(Tours.TourTargetIds.LayerPanelAmount);
        TrackLayer(current, changed, changed ? layer with { Amount = percent / 100 } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(layer.Kind switch
            {
                MotionLayerKind.Link when layer.Link is { Owner: true } => TimelineWindowViews.OwnerLinkPullTip,
                MotionLayerKind.Link or MotionLayerKind.Penetration => TimelineWindowViews.LinkPullTip,
                MotionLayerKind.Offset => "How strongly the keyed offsets apply. Ctrl+click to type.",
                MotionLayerKind.Amplitude => "100% keeps the motion as is. Less softens it towards the average pose, more exaggerates it. Ctrl+click to type.",
                MotionLayerKind.Symmetry => "How far the bones blend towards the other side's motion. Ctrl+click to type.",
                MotionLayerKind.Pin => "How strongly the bones pull towards their pins. Ctrl+click to type.",
                MotionLayerKind.Fix when smooth => "How much shake to smooth out. Ctrl+click to type.",
                MotionLayerKind.Fix when layer.Fix?.Kind == MotionFixKind.HandShape => "How far the fingers blend into the shape. Ctrl+click to type.",
                MotionLayerKind.Fix when layer.Fix?.Kind == MotionFixKind.ResetRoot => "How far the root resets. Ctrl+click to type.",
                MotionLayerKind.Fix when natural => "How far joints return to their range. Ctrl+click to type.",
                MotionLayerKind.Fix when clipping => "How far hands and forearms are pushed clear. Ctrl+click to type.",
                MotionLayerKind.Fix => "How far the end blends towards the loop's first frame. Ctrl+click to type.",
                MotionLayerKind.Idle => "Overall strength of the borrowed motion, on top of the sliders below. Ctrl+click to type.",
                MotionLayerKind.CopyMotion => "How much the copied motion replaces the clip's own motion. Ctrl+click to type.",
                MotionLayerKind.ExpressionMix => "How much of the mix applies. Ctrl+click to type.",
                MotionLayerKind.MouthShapes => "How strongly the shapes apply. Ctrl+click to type.",
                MotionLayerKind.Swing => "How much of the swing applies. Ctrl+click to type.",
                MotionLayerKind.Noise => "How much of the wobble applies. Ctrl+click to type.",
                MotionLayerKind.LookAt => "How far the head turns towards the target. Ctrl+click to type.",
                MotionLayerKind.Smooth => "How far the bones blend towards the smoothed motion. Ctrl+click to type.",
                MotionLayerKind.Repeat => "How far the bones blend towards the repeated motion. Ctrl+click to type.",
                MotionLayerKind.Balance => "How far the hips move to keep the weight over the feet. Ctrl+click to type.",
                MotionLayerKind.Impact => "How hard hits jiggle the body. Ctrl+click to type.",
                MotionLayerKind.Jiggle => "How much the parts bounce. Ctrl+click to type.",
                MotionLayerKind.Tail => "How much the tail bends. Ctrl+click to type.",
                _ => "How far the bones blend towards the keyed poses. Ctrl+click to type.",
            });
    }

    /// <summary> A symmetry layer's side: the one whose motion the other side copies. </summary>
    private static void DrawFrom(TimelineEditor current, MotionLayer layer)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Copy from");
        foreach (var side in new[] { MotionSide.Left, MotionSide.Right })
        {
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.RadioButton(side == MotionSide.Left ? "Left##from-left" : "Right##from-right", layer.From == side))
                current.Commit(MotionEdits.SetFrom(current.Document, layer.Key, side));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The side whose motion is copied.");
        }
        ImGui.Spacing();
    }

    /// <summary> A Natural joints fix's checks (bends, twist, stretch, helpers), one checkbox each; a click is one undo step. </summary>
    private static void DrawChecks(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Fixes");
        var fix = layer.Fix!;
        var first = true;
        foreach (var (check, label, tip) in TimelineWindowViews.NaturalParts)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = fix.Checks.HasFlag(check);
            if (Lu.Checkbox(label + "##natural-" + label, ref on))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Fix = fix with { Checks = on ? fix.Checks | check : fix.Checks & ~check } }));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tip);
        }
    }

    /// <summary>
    /// A Fix clipping fix's checks (hands, forearms, hands together), one checkbox each, a click one undo step; its gap in cm, one
    /// undo step per drag; the partner it keeps out of too; and the body it works on, measured on your character, with Measure again for both.
    /// </summary>
    private void DrawClipFields(TimelineEditor current, MotionLayer layer, AnimationTimelineSource loaded, bool readOnly)
    {
        TimelineUi.Fact("Fixes");
        var fix = layer.Fix!;
        var first = true;
        foreach (var (check, label, tip) in TimelineWindowViews.ClipParts)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = fix.Clip.HasFlag(check);
            if (Lu.Checkbox(label + "##clip-" + label, ref on))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Fix = fix with { Clip = on ? fix.Clip | check : fix.Clip & ~check } }));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tip);
        }

        TimelineUi.Fact("Gap");
        var gap = fix.Gap * 100;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat("##clip-gap", ref gap, 0, ClipBody.MaxGap * 100, "%.1f cm", ImGuiSliderFlags.AlwaysClamp);
        TrackLayer(current, changed, changed ? layer with { Fix = fix with { Gap = Math.Clamp(gap / 100, 0, ClipBody.MaxGap) } } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How far hands are kept from the body. Ctrl+click to type.");

        var measures = session.ClipMeasure;
        var own = session.OwnBody;
        // Only your own character's hands are fixed, so only there a partner counts.
        if (own)
            DrawClipPartner(current, layer, loaded);

        TimelineUi.Fact("Body");
        var line = ClipBodyLine.For(own, fix.Body != null, measures.Measuring(layer.Key), measures.Problem(layer.Key),
            fix.Body is not { } body || !measures.Faceless(body));
        DrawClipLine(line);
        if (!line.Button)
            return;
        using (ImRaii.Disabled(readOnly || session.MeasureClipBody == null))
        {
            if (ImGui.Button("Measure again###clip-measure"))
            {
                measures.Start(own, TimelineSession.ClipKey(loaded), layer.Key, null, session.MeasureClipBody);
                if (fix.Partner is { } partner)
                    measures.Start(own, TimelineSession.ClipKey(loaded), layer.Key, null, session.ClipPartnerRead(partner.Workspace), partner);
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.MeasureAgainTip);
    }

    /// <summary>The partner a Fix clipping layer keeps hands out of too, None for none, measured when picked, and why it doesn't count now.</summary>
    private void DrawClipPartner(TimelineEditor current, MotionLayer layer, AnimationTimelineSource loaded)
    {
        var fix = layer.Fix!;
        var name = fix.Partner is { } partner ? session.PartnerName(partner.Workspace) ?? TimelineWindowViews.ImpactPartnerGone : TimelineWindowViews.ImpactNoPartner;
        if (ImpactFields.DrawPartner("##clip-partner", name, session.ImpactPicker, view => ClipPartnerPick.Current(fix.Partner, view), out var picked) &&
            ClipPartnerPick.Picked(fix.Partner, picked, out var next) &&
            current.Commit(MotionEdits.Replace(current.Document, layer with { Fix = fix with { Partner = next } })) && next is { Body: null })
            session.ClipMeasure.Start(session.OwnBody, TimelineSession.ClipKey(loaded), layer.Key, current.Document, session.ClipPartnerRead(next.Workspace), next);
        var off = TimelineWindowViews.ClipPartnerText(session.LinkStates.TryGetValue(layer.Key, out var state) ? state : null, layer, session.PartnerName, session.ActorName());
        if (ClipPartnerPick.Line(fix.Partner, name, session.ClipMeasure.Measuring(layer.Key, partner: true), session.ClipMeasure.Problem(layer.Key, partner: true),
                off, fix.Partner?.Body is not { } body || !session.ClipMeasure.Faceless(body)) is { } line)
            DrawClipLine(line);
        if (ClipPartnerPick.SpotLine(fix.Partner, name, off, fix.Partner != null && session.PartnerElsewhere(fix.Partner.Workspace)) is { } spot)
            DrawClipLine(spot);
    }

    /// <summary>A Fix clipping body's line in its tone, with a spinner while it is measured.</summary>
    private static void DrawClipLine(ClipBodyLine line)
    {
        if (line.Tone == ClipLineTone.Busy)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
        }
        if (line.Text.Length > 0)
            using (ImRaii.TextWrapPos(0))
                ImGui.TextColored(line.Tone == ClipLineTone.Error ? Theme.Error : Theme.Muted, line.Text);
    }

    /// <summary> A root reset's parts (offset, rotation) and its rotation's axes, one checkbox each; a click is one undo step. </summary>
    private static void DrawAxes(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Resets");
        var first = true;
        foreach (var (part, label, tip) in TimelineWindowViews.ResetParts)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = layer.Components.HasFlag(part);
            if (Lu.Checkbox(label + "##reset-" + label, ref on))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Components = on ? layer.Components | part : layer.Components & ~part }));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tip);
        }
        TimelineUi.Fact("Axes");
        var fix = layer.Fix!;
        first = true;
        using (ImRaii.Disabled(!layer.Components.HasFlag(PoseComponents.Rotation)))
            foreach (var (axis, label, tip) in TimelineWindowViews.ResetAxes)
            {
                if (!first)
                    ImGui.SameLine(0, Theme.Scaled(10));
                first = false;
                var on = fix.Axes.HasFlag(axis);
                if (Lu.Checkbox(label + "##axis-" + label, ref on))
                    current.Commit(MotionEdits.Replace(current.Document, layer with { Fix = fix with { Axes = on ? fix.Axes | axis : fix.Axes & ~axis } }));
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(tip);
            }
    }

    private static void DrawComponents(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Changes");
        // A swing only turns its bones.
        PoseComponents[] parts = layer.Kind == MotionLayerKind.Swing ? [PoseComponents.Rotation]
            : layer.Kind is MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Idle or MotionLayerKind.Smooth or MotionLayerKind.Noise or
                MotionLayerKind.Jiggle
            ? [PoseComponents.Rotation, PoseComponents.Position]
            : [PoseComponents.Rotation, PoseComponents.Position, PoseComponents.Scale];
        var first = true;
        foreach (var part in parts)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Scaled(10));
            first = false;
            var on = layer.Components.HasFlag(part);
            if (Lu.Checkbox(part switch { PoseComponents.Rotation => "Rotation", PoseComponents.Position => "Move", _ => "Scale" } + "##part-" + part, ref on))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Components = on ? layer.Components | part : layer.Components & ~part }));
        }
    }

    private static void DrawInterpolation(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Between keys");
        ImGui.SetNextItemWidth(Theme.Scaled(120));
        using (var combo = ImRaii.Combo("##layer-interpolation", TimelineWindowViews.EaseName(layer.Interpolation)))
        {
            if (combo.Success)
            {
                foreach (var mode in TimelineWindowViews.LayerEases)
                {
                    if (ImGui.Selectable(TimelineWindowViews.EaseName(mode), mode == layer.Interpolation) && mode != layer.Interpolation)
                        current.Commit(MotionEdits.Replace(current.Document, layer with { Interpolation = mode }));
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(TimelineWindowViews.EaseHint(mode));
                }
            }
            else if (LinkUi.ComboWheel.Scroll(TimelineWindowViews.LayerEases, layer.Interpolation, out var picked))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Interpolation = picked }));
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How bones move from one key to the next. Individual keys can override this.");
    }

    /// <summary>
    /// An offset's Keys act switch: over the whole layer, or near keys only with a Reach slider. A pick is one undo step, a drag one.
    /// </summary>
    private static void DrawReach(TimelineEditor current, MotionLayer layer)
    {
        TimelineUi.Fact("Key range");
        foreach (var near in new[] { false, true })
        {
            if (near)
                ImGui.SameLine(0, Theme.Scaled(10));
            if (ImGui.RadioButton(near ? "Near keys##reach-near" : "Whole layer##reach-whole", layer.Reach > 0 == near) && layer.Reach > 0 != near)
                current.Commit(MotionEdits.Replace(current.Document, layer with { Reach = near ? MotionEvaluator.DefaultReach : 0 }));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(near ? "Each key changes only the frames near it." : "Keys hold their change across the whole layer.");
        }
        if (layer.Reach <= 0)
            return;
        TimelineUi.Fact("Reach");
        var frames = layer.Reach;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderInt("##layer-reach", ref frames, 1, MotionEvaluator.MaxReach, "%d frames");
        TrackLayer(current, changed, changed ? layer with { Reach = Math.Clamp(frames, 1, MotionEvaluator.MaxReach) } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How many frames before and after a key it fades over. Ctrl+click to type.");
    }

    // The Detail choices in the order they are listed, which is not the enum's.
    private static readonly MarkerDetail[] Details = [MarkerDetail.Fewer, MarkerDetail.Normal, MarkerDetail.More];

    /// <summary>
    /// The Motion keys layer's Detail, how closely its keys follow the motion, and its summary line. The keys are found on the decoded
    /// motion: until it is read the rows give way to its progress, and while the keys are found the summary to a wait line.
    /// </summary>
    private void DrawMotionKeys(TimelineEditor current, MotionLayer layer, MotionKeyTiming timing, AnimationTimelineSource loaded)
    {
        if (decode.DecodedPose(loaded) == null)
        {
            TimelineUi.Fact("Detail");
            decode.DrawWait();
            return;
        }
        TimelineUi.Fact("Detail");
        ImGui.SetNextItemWidth(Theme.Scaled(120));
        using (var combo = ImRaii.Combo("##marker-detail", timing.Detail.ToString()))
        {
            if (combo.Success)
            {
                foreach (var detail in Details)
                    if (ImGui.Selectable(detail.ToString(), detail == timing.Detail) && detail != timing.Detail)
                        current.Commit(MotionEdits.SetDetail(current.Document, layer.Key, detail));
            }
            else if (LinkUi.ComboWheel.Scroll(Details, timing.Detail, out var picked))
                current.Commit(MotionEdits.SetDetail(current.Document, layer.Key, picked));
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How closely the keys follow the motion.");
        TimelineUi.Fact("");
        if (current.KeyPlan is not { } plan)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, TimelineWindowViews.MotionKeysPending);
            return;
        }
        // A layer record changes with every edit, its timing and posed keys included, so the same pair keeps its line.
        if (!ReferenceEquals(keysShown.Plan, plan) || !ReferenceEquals(keysShown.Layer, layer))
            keysShown = (plan, layer, TimelineWindowViews.MotionKeysSummary(plan.Bones.Count, plan.Poses.Length, layer, plan.Loops));
        Lu.HintWrapped(keysShown.Text!);
    }

    /// <summary>
    /// The selected key's way to the next key: the layer's, a preset, or its own curve, drawn below with
    /// two handles to drag. A choice goes to every picked key; dragging a handle makes the curve this key's own.
    /// </summary>
    private void DrawKeyEase(TimelineEditor current, MotionLayer layer, MotionKey key, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, current.SelectedBone is { } bone
            ? $"{AnimationPresentation.BoneName(bone)}'s key at {TimelineWindowViews.FrameText(key.Frame)}"
            : $"Key at {TimelineWindowViews.FrameText(key.Frame)}");
        using (ImRaii.Disabled(readOnly))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("To the next key");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(120), ImGui.GetContentRegionAvail().X));
            var agree = current.EaseKeys(layer, key).All(item => item.Ease == key.Ease);
            var preview = !agree ? "Mixed" : key.Ease is { } own ? TimelineWindowViews.EaseName(own) : $"Layer default ({TimelineWindowViews.EaseName(layer.Interpolation)})";
            using (var combo = ImRaii.Combo("##key-ease", preview))
            {
                if (combo.Success)
                {
                    if (ImGui.Selectable($"Layer default ({TimelineWindowViews.EaseName(layer.Interpolation)})", agree && key.Ease == null))
                        current.SetKeyEase(layer, key, null);
                    foreach (var mode in TimelineWindowViews.LayerEases.Add(MotionInterpolation.Custom))
                    {
                        if (ImGui.Selectable(TimelineWindowViews.EaseName(mode), agree && key.Ease == mode))
                            current.SetKeyEase(layer, key, mode);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(TimelineWindowViews.EaseHint(mode));
                    }
                }
                else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
                {
                    // The layer's way (null) comes first, as in the list.
                    MotionInterpolation?[] modes = [null, .. TimelineWindowViews.LayerEases, MotionInterpolation.Custom];
                    if (LinkUi.ComboWheel.Pick(modes, key.Ease, steps) is var mode && mode != key.Ease)
                        current.SetKeyEase(layer, key, mode);
                }
            }
            DrawEaseCurve(current, layer, key, readOnly);
        }
        if (key.Bones.Count > 1 && current.SelectedBone != null)
            Lu.HintWrapped($"Shared by {key.Bones.Count} bones. Drag this bone's key to its own frame to give it a separate ease.");
        // The ease shapes the way to each bone's next key; with none after it, it changes nothing.
        var last = !layer.Keys.Any(later => later.Frame > key.Frame && later.Bones.Keys.Any(key.Bones.ContainsKey));
        if (last)
            Lu.HintWrapped("No key follows for these bones, so this has no effect yet.");
    }

    /// <summary>
    /// The key's curve from its value (bottom left) to the next key's (top right). Space above and below
    /// shows overshoot. A hold draws its jump and has no handles.
    /// </summary>
    private void DrawEaseCurve(TimelineEditor current, MotionLayer layer, MotionKey key, bool readOnly)
    {
        var curve = MotionEvaluator.CurveOf(layer, key);
        var width = Math.Max(Theme.Scaled(120), ImGui.GetContentRegionAvail().X);
        var height = Theme.Scaled(110);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##ease-curve", new Vector2(width, height));
        var drawList = ImGui.GetWindowDrawList();
        // Y from -0.25 to 1.25 fills the box, so the curve's 0 to 1 sits in its middle two thirds.
        const float low = -.25f, high = 1.25f;
        var margin = Theme.Scaled(10);
        var plotMin = origin + new Vector2(margin, Theme.Scaled(4));
        var plotMax = origin + new Vector2(width - margin, height - Theme.Scaled(4));
        var plot = plotMax - plotMin;
        Vector2 Screen(float x, float y) => new(plotMin.X + x * plot.X, plotMax.Y - (y - low) / (high - low) * plot.Y);
        Vector2 Curve(Vector2 screen) => new(Math.Clamp((screen.X - plotMin.X) / plot.X, 0, 1),
            Math.Clamp(low + (plotMax.Y - screen.Y) / plot.Y * (high - low), low, high));

        drawList.AddRectFilled(origin, origin + new Vector2(width, height), TimelineUi.U32(Theme.RowAlt), Theme.Scaled(3));
        var guide = TimelineUi.U32(Theme.WithAlpha(Theme.TreeLine, .6f));
        drawList.AddLine(Screen(0, 0), Screen(1, 0), guide);
        drawList.AddLine(Screen(0, 1), Screen(1, 1), guide);
        drawList.AddLine(Screen(0, low), Screen(0, high), guide);
        drawList.AddLine(Screen(1, low), Screen(1, high), guide);
        var stroke = TimelineUi.U32(Theme.Accent);
        var thickness = Theme.Scaled(2);
        if (curve == null)
        {
            drawList.AddLine(Screen(0, 0), Screen(1, 0), stroke, thickness);
            drawList.AddLine(Screen(1, 0), Screen(1, 1), stroke, thickness);
            return;
        }
        var previous = Screen(0, 0);
        for (var step = 1; step <= 48; step++)
        {
            var t = step / 48f;
            var next = Screen(t, curve.Ease(t));
            drawList.AddLine(previous, next, stroke, thickness);
            previous = next;
        }
        var handles = new[] { Screen(curve.X1, curve.Y1), Screen(curve.X2, curve.Y2) };
        var handleLine = TimelineUi.U32(Theme.WithAlpha(Theme.Text, .5f));
        drawList.AddLine(Screen(0, 0), handles[0], handleLine);
        drawList.AddLine(Screen(1, 1), handles[1], handleLine);
        var mouse = ImGui.GetIO().MousePos;
        var reach = Theme.Scaled(9);
        if (ImGui.IsItemActivated() && !readOnly)
        {
            easeHandle = Vector2.Distance(mouse, handles[0]) <= reach ? 0 : Vector2.Distance(mouse, handles[1]) <= reach ? 1 : -1;
            if (easeHandle >= 0)
                current.BeginFieldEdit();
        }
        if (easeHandle >= 0 && ImGui.IsItemActive())
        {
            var point = Curve(mouse);
            var moved = easeHandle == 0 ? curve with { X1 = point.X, Y1 = point.Y } : curve with { X2 = point.X, Y2 = point.Y };
            current.Change(MotionEdits.SetEase(current.Document, layer.Key, key.Frame, MotionInterpolation.Custom, moved));
        }
        if (ImGui.IsItemDeactivated() && easeHandle >= 0)
        {
            easeHandle = -1;
            current.EndFieldEdit();
        }
        for (var index = 0; index < 2; index++)
        {
            var hot = easeHandle == index || easeHandle < 0 && ImGui.IsItemHovered() && Vector2.Distance(mouse, handles[index]) <= reach;
            drawList.AddCircleFilled(handles[index], Theme.Scaled(hot ? 6 : 5), TimelineUi.U32(hot ? Theme.Accent : Theme.Text));
        }
        if (ImGui.IsItemHovered() && easeHandle < 0 && !readOnly)
            ImGui.SetTooltip("Drag a handle to shape how bones move to the next key.");
    }

    /// <summary>
    /// With keys picked on two frames or more: how many, and Spread over, the frames from the first picked key to the last.
    /// Fewer play them faster, more slower. One undo step per field edit.
    /// </summary>
    private static void DrawSpread(TimelineEditor current, MotionLayer layer)
    {
        var (picks, picked) = current.PickedKeys;
        if (picked.Count < 2)
            return;
        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, $"{picked.Count} selected · Spread over");
        ImGui.SameLine(0, Theme.Gap);
        var frames = picks[^1].Frame - picks[0].Frame;
        ImGui.SetNextItemWidth(Theme.Scaled(90));
        var changed = ImGui.InputInt("##spread-keys", ref frames, 0, 0);
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.SpreadKeys(Math.Max(1, frames));
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Frames from the first selected key to the last. Fewer is faster, more is slower.");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "frames");
    }

    /// <summary>
    /// The layer's keys: click one to move the playhead there and select it. The Motion keys layer's are its key poses, with a value
    /// or without, once they are found.
    /// </summary>
    private void DrawLayerKeys(TimelineEditor current, MotionLayer layer)
    {
        var poses = MotionEdits.IsMotionKeys(layer) && current.KeyPlan is { } plan ? plan.Poses : default;
        if (!poses.IsDefault)
        {
            DrawKeyChips(current, layer, poses.Select(pose => pose.Frame), frame => $"{TimelineWindowViews.FrameText(frame)} · key pose");
            return;
        }
        // While its keys are found the wait line above stands for them.
        if (layer.Keys.IsEmpty && MotionEdits.IsMotionKeys(layer))
            return;
        if (layer.Keys.IsEmpty)
        {
            // On a line of its own, wrapped, so a narrow panel shows all of it.
            Lu.HintWrapped(layer.Kind switch
            {
                MotionLayerKind.Pin => "No keys yet. Use Pin here in the Bones window to add one.",
                MotionLayerKind.LookAt => "No keys yet. Move the target with the gizmo.",
                _ => "No keys yet. Pose a bone in the Bones window.",
            });
            return;
        }
        DrawKeyChips(current, layer, layer.Keys.Select(key => key.Frame), frame => layer.Keys[MotionEdits.KeyIndex(layer, frame)].Bones.Count is var bones && bones == 1
            ? $"{TimelineWindowViews.FrameText(frame)} · 1 bone"
            : $"{TimelineWindowViews.FrameText(frame)} · {bones} bones");
    }

    /// <summary> "Keys" and a chip per key at its frame, with its <paramref name="tip"/>: a click moves the playhead there and selects it. </summary>
    private void DrawKeyChips(TimelineEditor current, MotionLayer layer, IEnumerable<int> frames, Func<int, string> tip)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Keys");
        var picked = current.PickedKeys.Frames;
        foreach (var frame in frames)
        {
            ImGui.SameLine(0, Theme.Scaled(4));
            if (ImGui.GetContentRegionAvail().X < Theme.Scaled(48))
                ImGui.NewLine();
            var chosen = picked.Contains(frame);
            using var colour = ImRaii.PushColor(ImGuiCol.Button, Theme.Selection, chosen);
            if (ImGui.SmallButton($"{TimelineText.Seconds(frame)}##key-{frame}"))
                LayerStrip.GoToKey(current, layer, frame, pause);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tip(frame));
        }
    }

    /// <summary>
    /// An idle-motion layer's motion: the idle it is borrowed from (a modded or the game's, read on a task), then each body
    /// part's share of it, and Pin feet while the weight shift moves the body over them.
    /// </summary>
    private void DrawIdle(TimelineEditor current, MotionLayer layer, AnimationTimelineSource loaded, SkeletonDescription skeleton, bool readOnly)
    {
        var idle = layer.Idle;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Motion from");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using (ImRaii.Disabled(readOnly || idleReading != null))
        using (var combo = ImRaii.Combo("##idle-donor", idleReading != null ? "Reading the motion" : idle?.Donor ?? "Choose an animation", ImGuiComboFlags.HeightLarge))
        {
            if (combo.Success)
            {
                // Read again each time the list opens, so it follows the mods' current settings.
                if (ImGui.IsWindowAppearing())
                    moddedIdles = session.Animations?.ModdedIdlesAsync(loaded, CancellationToken.None);
                if (moddedIdles is not { IsCompletedSuccessfully: true } modded || modded.Result.IsEmpty)
                {
                    using (ImRaii.Disabled())
                        ImGui.Selectable(moddedIdles is null or { IsCompletedSuccessfully: true } ? "No modded idles" :
                            moddedIdles.IsFaulted ? "Couldn't read modded idles" : "Reading modded idles");
                }
                else
                {
                    foreach (var mod in modded.Result)
                        if (ImGui.Selectable($"{mod.Name}##mod-{mod.GamePath}"))
                            ReadIdle(loaded, layer.Key, mod.Name, (service, token) => service.DecodeModdedIdleAsync(loaded, mod, _ => { }, token));
                }
                ImGui.Separator();
                ImGui.TextColored(Theme.Muted, "From the game");
                var idles = GameIdles(loaded);
                if (idles is not { IsCompletedSuccessfully: true })
                {
                    using (ImRaii.Disabled())
                        ImGui.Selectable(idles?.IsFaulted == true ? "Couldn't read game idles" : idles == null ? "No idles for this race" : "Reading game idles");
                }
                else
                {
                    foreach (var game in idles.Result)
                        if (ImGui.Selectable($"{game.Name}##game-{game.GamePath}"))
                            ReadIdle(loaded, layer.Key, game.Name, (service, token) => service.DecodeGameIdleAsync(loaded, game, _ => { }, token));
                }
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("The idle to borrow motion from: a modded idle or a game idle for your race.");
        if (idleError is { } error)
            Lu.HintWrapped(error);
        if (idle == null)
            return;

        using (ImRaii.Disabled(readOnly))
        using (var table = ImRaii.Table("##idle-shares", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                IdleShare(current, layer, idle, IdleGroup.Spine, "Breathing", "The back, chest, neck and head.");
                IdleShare(current, layer, idle, IdleGroup.Arms, "Arms", "Shoulders, arms and fingers. Keep it low when hands touch something.");
                IdleShare(current, layer, idle, IdleGroup.Balance, "Balance", "Weight shift of the hips and legs.");
                if (idle.Turns.Keys.Any(bone => MotionIdles.Group(bone) == IdleGroup.Tail))
                    IdleShare(current, layer, idle, IdleGroup.Tail, "Tail", "The tail's swing. Above 100% swings it further.");
            }
        }
        if (idle.Balance > 0)
        {
            Lu.HintWrapped("Balance moves the body over the feet. Pin feet after this layer to keep them planted.");
            var feet = TimelineWindowViews.CanPinFeet(skeleton);
            using (ImRaii.Disabled(readOnly || !feet))
            {
                if (ImGui.Button(TimelineWindowViews.PinFeetName + "##idle-pin-feet"))
                    current.AddPinFeet(skeleton);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(TimelineWindowViews.PinFeetTip(skeleton));
        }
    }

    /// <summary> One body part's share of the idle motion, as a percent slider; a drag is one undo step. </summary>
    private static void IdleShare(TimelineEditor current, MotionLayer layer, MotionIdle idle, IdleGroup group, string label, string tooltip)
    {
        TimelineUi.Fact(label);
        var percent = MotionIdles.Share(idle, group) * 100;
        var most = (group == IdleGroup.Tail ? MotionIdles.MaxTailShare : MotionIdles.MaxShare) * 100;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderFloat($"##idle-{group}", ref percent, 0, most, "%.0f%%");
        TrackLayer(current, changed, changed ? layer with { Idle = MotionIdles.WithShare(idle, group, Math.Clamp(percent, 0, most) / 100) } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip + " 100% matches the borrowed motion. Ctrl+click to type.");
    }

    // shortcut: the read waits for this panel to be drawn again before it lands; move it to the session if users lose reads by switching tabs.
    private Task<MotionIdle>? idleReading;
    private CancellationTokenSource? idleCancel;
    private string? idleLayer, idleClip, idleError;
    // The idle loops the character's collection takes from mods, read when the list opens.
    private Task<ImmutableArray<ModdedIdle>>? moddedIdles;
    // The game's idles for the race they were listed for; null while the race has none.
    private Task<ImmutableArray<GameIdle>>? gameIdles;
    private string? gameIdlesRace;

    /// <summary>The game's idles for the race of the character playing <paramref name="loaded"/>, read once per race; null for no race.</summary>
    private Task<ImmutableArray<GameIdle>>? GameIdles(AnimationTimelineSource loaded)
    {
        var race = AnimationEditService.CharacterRace(loaded);
        if (race != gameIdlesRace)
        {
            gameIdlesRace = race;
            gameIdles = race != null && session.Animations is { } service ? service.GameIdlesAsync(race, CancellationToken.None) : null;
        }
        return gameIdles;
    }

    /// <summary>Decodes a donor (<paramref name="read"/>) on a task and borrows its motion for <paramref name="layerKey"/>; one read at a time.</summary>
    private void ReadIdle(AnimationTimelineSource loaded, string layerKey, string name, Func<AnimationEditService, CancellationToken, Task<MotionClip>> read)
    {
        if (idleReading != null || session.Animations is not { } service)
            return;
        idleCancel = new CancellationTokenSource();
        var token = idleCancel.Token;
        idleLayer = layerKey;
        idleClip = TimelineSession.ClipKey(loaded);
        idleError = null;
        idleReading = Task.Run(async () =>
        {
            var clip = await read(service, token).ConfigureAwait(false);
            return MotionIdles.Borrow(clip, name);
        }, token);
    }

    /// <summary>A finished read becomes the layer's motion, keeping its shares; it waits while a drag or field edit runs.</summary>
    private void PollIdle(TimelineEditor current)
    {
        if (idleReading is not { IsCompleted: true } task || session.ReadOnly || current.Gesture != TimelineGesture.None || current.History.InGesture)
            return;
        idleReading = null;
        idleCancel?.Dispose();
        idleCancel = null;
        if (task.IsCanceled || session.Source is not { } open || TimelineSession.ClipKey(open) != idleClip ||
            MotionEdits.Find(current.Document, idleLayer!) is not { Kind: MotionLayerKind.Idle } layer)
            return;
        if (task.IsFaulted)
        {
            idleError = "Couldn't borrow motion: " + TimelineSession.ErrorText(task.Exception);
            return;
        }
        var read = task.Result;
        var kept = layer.Idle is { } old ? read with { Spine = old.Spine, Arms = old.Arms, Balance = old.Balance, Tail = old.Tail } : read;
        current.Commit(MotionEdits.Replace(current.Document, layer with { Idle = kept }));
    }

    private readonly AnimationPicker picker = new(session);
    private Task<MotionCopy>? copyReading;
    private CancellationTokenSource? copyCancel;
    private string? copyLayer, copyClip, copyError;

    /// <summary>Stops the donor reads under way, when the workspace goes.</summary>
    internal void CancelReads()
    {
        idleCancel?.Cancel();
        copyCancel?.Cancel();
    }

    /// <summary>
    /// A copy motion layer's motion: the animation it copies (any the loader lists, read on a task as the collection plays
    /// it), how it fits the clip, a long donor's From frame, and the body-part chips that pick its bones.
    /// </summary>
    private void DrawCopy(TimelineEditor current, MotionLayer layer, AnimationTimelineSource loaded, SkeletonDescription skeleton, bool readOnly)
    {
        var copy = layer.Copy;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Motion from");
        ImGui.SameLine(0, Theme.Gap);
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
        using (ImRaii.Disabled(readOnly || copyReading != null))
        using (var combo = ImRaii.Combo("##copy-donor", copyReading != null ? "Reading the motion" : copy?.Donor ?? "Choose an animation", ImGuiComboFlags.HeightLarge))
        {
            if (combo.Success && picker.Draw() is { } item)
                ReadCopy(loaded, layer.Key, item);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(copy != null ? $"{copy.Donor} · {copy.Key}" : "The animation to copy motion from, as your mods play it.");
        if (copyError is { } error && copyLayer == layer.Key)
            Lu.HintWrapped(error);
        if (copy == null)
            return;

        var loop = current.Loops ? current.Document.Length : 0;
        using (ImRaii.Disabled(readOnly))
        {
            Lu.HintWrapped(CopyMotionViews.Plays(copy, layer, loop));
            // To reaching the donor's last whole frame is stored as 0, the donor's end, so a fractional end still plays.
            var most = Math.Max(1, (int)MathF.Floor(MotionCopies.Frames(copy)));
            var end = copy.To > 0 ? copy.To : most;
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Frames");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.SetNextItemWidth(Theme.Scaled(70));
            var from = Math.Min(copy.From, end - 1);
            var moved = ImGui.DragInt("##copy-from", ref from, 1, 0, end - 1);
            TrackLayer(current, moved, moved ? layer with { Copy = copy with { From = Math.Clamp(from, 0, end - 1) } } : null);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The first frame to copy. Ctrl+click to type.");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "to");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.SetNextItemWidth(Theme.Scaled(70));
            var to = end;
            var ended = ImGui.DragInt("##copy-to", ref to, 1, copy.From + 1, most);
            var last = Math.Clamp(to, Math.Min(copy.From + 1, most), most);
            TrackLayer(current, ended, ended ? layer with { Copy = copy with { To = last >= most ? 0 : last } } : null);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The last frame to copy. Ctrl+click to type.");
            var fit = copy.Fit;
            if (Lu.Checkbox("Fit to clip##copy-fit", ref fit))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Copy = copy with { Fit = fit } }));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Speeds up or slows down the copied frames to play once over the clip.");
            ImGui.Spacing();
            ImGui.TextColored(Theme.Muted, "Bones");
            var first = true;
            foreach (var chip in CopyMotionViews.Chips)
            {
                if (!skeleton.Bones.Any(bone => chip.Contains(bone.Name) && copy.Rotations.ContainsKey(bone.Name)))
                    continue;
                var size = ImGui.CalcTextSize(chip.Name);
                if (!first)
                {
                    ImGui.SameLine();
                    if (ImGui.GetContentRegionAvail().X < size.X + ImGui.GetStyle().ItemSpacing.X)
                        ImGui.NewLine();
                }
                first = false;
                if (ImGui.Selectable($"{chip.Name}##copy-chip", CopyMotionViews.ChipOn(layer, copy, chip, skeleton), ImGuiSelectableFlags.None, size))
                    current.Commit(MotionEdits.SetBones(current.Document, layer.Key, CopyMotionViews.Toggle(layer, copy, chip, skeleton)));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Copy this part's motion.");
            }
            foreach (var line in CopyMotionViews.Missing(layer, copy))
                Lu.HintWrapped(line);
            if (CopyMotionViews.BodyNote(copy, AnimationEditService.CharacterRace(loaded), layer.Components) is { } note)
                Lu.HintWrapped(note);
        }
    }

    /// <summary>Decodes the loader's <paramref name="item"/> on a task and reads the motion to copy for <paramref name="layerKey"/>; one read at a time.</summary>
    private void ReadCopy(AnimationTimelineSource loaded, string layerKey, AnimationLibraryItem item)
    {
        if (copyReading != null || session.Animations is not { } service)
            return;
        copyCancel = new CancellationTokenSource();
        var token = copyCancel.Token;
        copyLayer = layerKey;
        copyClip = TimelineSession.ClipKey(loaded);
        copyError = null;
        copyReading = Task.Run(async () =>
        {
            var (clip, race) = await service.DecodeLibraryClipAsync(loaded, item, _ => { }, token).ConfigureAwait(false);
            return MotionCopies.Read(clip, item.Name, item.Key, race);
        }, token);
    }

    /// <summary>A finished read becomes the layer's motion, keeping its frame range where it fits and Fit; it waits while a drag or field edit runs.</summary>
    private void PollCopy(TimelineEditor current)
    {
        if (copyReading is not { IsCompleted: true } task || session.ReadOnly || current.Gesture != TimelineGesture.None || current.History.InGesture)
            return;
        copyReading = null;
        copyCancel?.Dispose();
        copyCancel = null;
        if (task.IsCanceled || session.Source is not { } open || TimelineSession.ClipKey(open) != copyClip ||
            MotionEdits.Find(current.Document, copyLayer!) is not { Kind: MotionLayerKind.CopyMotion } layer)
            return;
        if (task.IsFaulted)
        {
            copyError = "Couldn't copy motion: " + TimelineSession.ErrorText(task.Exception);
            return;
        }
        current.Commit(MotionEdits.Replace(current.Document, layer with { Copy = CopyMotionViews.Reread(layer.Copy, task.Result) }));
    }

    private static readonly (MotionSide? Side, string Label)[] MixSides =
        [(null, "Both##mix-both"), (MotionSide.Left, "Left##mix-left"), (MotionSide.Right, "Right##mix-right")];
    // The expression list's filter: panel state, not saved.
    private string mixFilter = string.Empty;
    // The open clip and mix layer last drawn (layer keys restart in every document) and the expressions it has used while shown,
    // with their saved changes: one the read doesn't return (a saved layer from another face) or can't read keeps its row and
    // slider, so a drag down to 0 doesn't lose the row before the drag ends (see ExpressionMixViews.Keep).
    private string? mixLayer;
    private readonly List<ExpressionFace> mixKept = [];

    /// <summary>
    /// A pasted expression mix's expressions come without changes: once this face's expressions are read (<paramref name="faces"/>, asked
    /// only while a mix waits) they take its own, within the paste's undo step (<see cref="MotionEdits.FillMixes"/>). One this face can't
    /// play keeps none. It waits while a drag or field edit runs, or while there is something to redo, which the write would throw away.
    /// The workspace runs it every framework update, shown or not, so a save doesn't wait for the panel to be drawn. True when it filled one.
    /// </summary>
    internal static bool FillMixes(TimelineEditor current, bool readOnly, Func<Task<ImmutableArray<ExpressionFace>>?> faces)
    {
        if (readOnly || current.Gesture != TimelineGesture.None || current.History.InGesture || current.History.CanRedo ||
            !current.Document.Motion.Any(other => other.Mix is { } mix && MotionExpressionMixes.Waiting(mix)))
            return false;
        return faces() is { IsCompletedSuccessfully: true } read && current.Amend(MotionEdits.FillMixes(current.Document, read.Result));
    }

    /// <summary>
    /// A new or pasted mouth shapes layer comes without bases: once this face's are read (<paramref name="bases"/>, asked only while a layer
    /// waits) it takes them in place, with no undo step and redo kept (<see cref="MotionEdits.FillMouths"/>, <see cref="TimelineEditor.Refresh"/>):
    /// edits made while the read ran keep their steps, and an undo or redo back to a step without bases fills again. The workspace runs it
    /// every framework update, shown or not. True when it filled one.
    /// </summary>
    internal static bool FillMouths(TimelineEditor current, bool readOnly, Func<Task<MouthShapesRead>?> bases)
    {
        if (readOnly || current.Gesture != TimelineGesture.None || current.History.InGesture ||
            !current.Document.Motion.Any(other => other.Mouth is { } mouth && MotionMouths.Waiting(mouth)))
            return false;
        return bases() is { IsCompletedSuccessfully: true } read && current.Refresh(MotionEdits.FillMouths(current.Document, read.Result.Bases));
    }

    /// <summary>
    /// An expression mix layer's mix: the face part chips and the side it changes, the filter and Reset, a status line, and one
    /// slider per standalone expression as read for the open face (0 to 200%), each drag one undo step. A row the read can't
    /// play is greyed with its reason; the rows wait for the read.
    /// </summary>
    private void DrawExpressionMix(TimelineEditor current, MotionLayer layer, SkeletonDescription skeleton, bool readOnly)
    {
        if (layer.Mix is not { } mix)
            return;
        var shown = (session.Source is { } open ? TimelineSession.ClipKey(open) : "") + "|" + layer.Key;
        if (mixLayer != shown)
        {
            mixLayer = shown;
            mixKept.Clear();
        }
        ExpressionMixViews.Keep(mixKept, mix);

        using (ImRaii.Disabled(readOnly))
        {
            ImGui.TextColored(Theme.Muted, "Face parts");
            var present = skeleton.Bones.Select(bone => MotionExpressionMixes.PartOf(bone.Name)).ToHashSet();
            var first = true;
            for (var i = 0; i < PoseMap.FaceGroups.Length; i++)
            {
                var part = (FacePart)i;
                if (!present.Contains(part))
                    continue;
                var name = PoseMap.FaceGroups[i].Name;
                var size = ImGui.CalcTextSize(name);
                if (!first)
                {
                    ImGui.SameLine();
                    if (ImGui.GetContentRegionAvail().X < size.X + ImGui.GetStyle().ItemSpacing.X)
                        ImGui.NewLine();
                }
                first = false;
                if (ImGui.Selectable($"{name}##mix-part", mix.Parts.Contains(part), ImGuiSelectableFlags.None, size))
                    current.Commit(MotionEdits.Replace(current.Document, layer with { Mix = mix with { Parts = MotionExpressionMixes.Toggle(mix.Parts, part, present) } }));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Mix this part.");
            }
            ImGui.Spacing();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Side");
            foreach (var (side, label) in MixSides)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.RadioButton(label, mix.Side == side) && mix.Side != side)
                    current.Commit(MotionEdits.Replace(current.Document, layer with { Mix = mix with { Side = side } }));
            }
        }

        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, "Expressions");
        ImGui.SameLine(0, Theme.Gap);
        var style = ImGui.GetStyle();
        var resetWidth = ImGui.CalcTextSize("Reset").X + style.FramePadding.X * 2 + style.ItemSpacing.X;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(80), ImGui.GetContentRegionAvail().X - resetWidth));
        ImGui.InputTextWithHint("##mix-filter", "Filter", ref mixFilter, 64);
        ImGui.SameLine();
        using (ImRaii.Disabled(readOnly || mix.Expressions.IsEmpty))
        {
            if (ImGui.Button("Reset##mix-reset"))
                current.Commit(MotionEdits.Replace(current.Document, layer with { Mix = mix with { Expressions = [] } }));
        }

        // Read once per face and clip; until it lands the rows are the layer's own, greyed.
        var faces = session.ExpressionFaces(start: true);
        var state = ExpressionMixViews.State(faces);
        ImmutableArray<ExpressionFace> read = faces is { IsCompletedSuccessfully: true } done ? done.Result : [];
        var status = ExpressionMixViews.Status(state, state == ExpressionReadState.Failed ? TimelineSession.ErrorText(faces?.Exception) : null, mix);
        if (state == ExpressionReadState.Failed)
            Lu.HintWrapped(status);
        else
            Lu.HintWrapped(status);

        using var table = ImRaii.Table("##mix-rows", 2, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("##name", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
        foreach (var face in ExpressionMixViews.Rows(read, mixKept, mixFilter))
            DrawMixRow(current, layer, mix, face, readOnly || ExpressionMixViews.Disabled(face, state, mix, mixKept));
    }

    /// <summary> One expression's row: its name, in the accent colour while used, and its slider; a drag is one undo step. </summary>
    private static void DrawMixRow(TimelineEditor current, MotionLayer layer, MotionExpressionMix mix, ExpressionFace face, bool disabled)
    {
        var weight = 0f;
        foreach (var used in mix.Expressions)
            if (used.Key == face.Key)
                weight = used.Weight;
        ImGui.TableNextRow();
        using (ImRaii.Disabled(disabled))
        {
            ImGui.TableSetColumnIndex(0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(weight > 0 ? Theme.Accent : Theme.Muted, face.Name);
            ImGui.TableSetColumnIndex(1);
            var percent = weight * 100;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
            var changed = ImGui.SliderFloat($"##mix-{face.Key}", ref percent, 0, MotionExpressionMixes.MaxWeight * 100, "%.0f%%");
            TrackLayer(current, changed, changed ? layer with { Mix = MotionExpressionMixes.WithWeight(mix, face, percent / 100) } : null);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(face.Problem ?? $"{face.Name}. 100% is the expression as the game plays it. Ctrl+click to type.");
    }

    private static readonly (MotionSide? Side, string Label)[] MouthSides =
        [(null, "Both##mouth-both"), (MotionSide.Left, "Left##mouth-left"), (MotionSide.Right, "Right##mouth-right")];

    // The shape buttons in the order speech reads them, Rest last.
    private static readonly MouthShape[] MouthShapeButtons = [MouthShape.A, MouthShape.E, MouthShape.Ee, MouthShape.O, MouthShape.Oo, MouthShape.M, MouthShape.Rest];

    /// <summary>A mouth shapes layer's Blend row in the facts table: how many frames each shape eases in over, a drag one undo step.</summary>
    private static void DrawMouthBlend(TimelineEditor current, MotionLayer layer)
    {
        if (layer.Mouth is not { } mouth)
            return;
        TimelineUi.Fact("Blend");
        var frames = mouth.Blend;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
        var changed = ImGui.SliderInt("##mouth-blend", ref frames, MotionMouths.MinBlend, MotionMouths.MaxBlend, "%d frames");
        TrackLayer(current, changed, changed ? layer with { Mouth = mouth with { Blend = Math.Clamp(frames, MotionMouths.MinBlend, MotionMouths.MaxBlend) } } : null);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How many frames each shape eases in over. Ctrl+click to type.");
    }

    /// <summary>
    /// A mouth shapes layer's side, a status line on its face's read, and with a key selected (<see cref="TimelineEditor.SelectedMouthKey"/>)
    /// that key's shape buttons, Amount and Delete, each change one undo step.
    /// </summary>
    private void DrawMouthShapes(TimelineEditor current, MotionLayer layer, bool readOnly)
    {
        if (layer.Mouth is not { } mouth)
            return;
        using (ImRaii.Disabled(readOnly))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Side");
            foreach (var (side, label) in MouthSides)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.RadioButton(label, mouth.Side == side) && mouth.Side != side)
                    current.Commit(MotionEdits.Replace(current.Document, layer with { Mouth = mouth with { Side = side } }));
            }
        }
        ImGui.Spacing();
        var read = session.MouthShapes(start: true);
        Lu.HintWrapped(MouthShapesViews.Status(ExpressionMixViews.State(read), mouth, read is { IsCompletedSuccessfully: true } done ? done.Result : null));
        if (current.SelectedMouthKey is not { } frame || MotionEdits.MouthKeyIndex(layer, frame) is not (var at and >= 0))
            return;

        var key = mouth.Keys[at];
        ImGui.Spacing();
        ImGui.TextColored(Theme.Muted, $"Shape at frame {frame}");
        using (ImRaii.Disabled(readOnly))
        {
            var first = true;
            foreach (var shape in MouthShapeButtons)
            {
                var name = MouthShapesViews.Label(shape);
                var size = ImGui.CalcTextSize(name);
                if (!first)
                {
                    ImGui.SameLine();
                    if (ImGui.GetContentRegionAvail().X < size.X + ImGui.GetStyle().ItemSpacing.X)
                        ImGui.NewLine();
                }
                first = false;
                if (ImGui.Selectable($"{name}##mouth-shape", key.Shape == shape, ImGuiSelectableFlags.None, size) && key.Shape != shape)
                    current.Commit(MotionEdits.SetMouthKey(current.Document, layer.Key, frame, shape, null));
            }
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Amount");
            ImGui.SameLine(0, Theme.Gap);
            var percent = key.Amount * 100;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(90), ImGui.GetContentRegionAvail().X));
            var changed = ImGui.SliderFloat("##mouth-amount", ref percent, 0, MotionMouths.MaxAmount * 100, "%.0f%%");
            TrackLayer(current, changed, changed
                ? layer with { Mouth = mouth with { Keys = mouth.Keys.SetItem(at, key with { Amount = Math.Clamp(percent / 100, 0, MotionMouths.MaxAmount) }) } }
                : null);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How strongly the mouth forms this shape. Ctrl+click to type.");
            if (ImGui.Button("Delete shape"))
                current.Commit(MotionEdits.DeleteMouthKey(current.Document, layer.Key, frame));
        }
    }

    /// <summary> A field edit of the layer's own values: begun when the field activates, one undo step when it is left. </summary>
    internal static void TrackLayer(TimelineEditor current, bool changed, MotionLayer? next)
    {
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed && next != null)
            current.Change(MotionEdits.Replace(current.Document, next));
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
    }

    /// <summary> A field edit of a number other values of the layer are trimmed to fit (<see cref="TimelineEditor.SetLayer"/>). </summary>
    internal static void TrackLayer(TimelineEditor current, bool changed, string layer, Func<MotionLayer, MotionLayer> with)
    {
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed)
            current.SetLayer(layer, with);
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
    }
}
