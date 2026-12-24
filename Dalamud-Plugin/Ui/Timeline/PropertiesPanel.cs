using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The properties panel: the selected event's start, length, file and fields. Each field edit is
/// one undo step (BeginFieldEdit when it activates, a live Replace per change, EndFieldEdit when it
/// is left). Locked and move-only events show their reason and read-only values. A bone layer, a
/// part of the clip band, an effect's place and look, a prop's place and a sound's file have panels of their own, drawn here.
/// </summary>
internal sealed class PropertiesPanel(TimelineSession session, EffectPlaceEditor effectPlace, PropPlaceEditor propPlace, EffectLookEditor effectLooks, SoundInspector soundInspector, CutPanel cutPanel,
    LayerPanel layerPanel, TimelineTexts texts, TimelinePickers pickers)
{
    // The File field of a sound or effect: its text while typed in and its last refusal.
    private string? pathFieldKey;
    private string pathFieldText = string.Empty;
    private bool pathFieldActive;
    private string? pathFieldError;

    /// <summary>
    /// The selection's <paramref name="view"/>, picked by <see cref="SidePanel.ViewFor"/>: the cut panel, the layer's
    /// settings, the event's properties or the several events'. The clip view is the side panel's own.
    /// </summary>
    public void Draw(TimelineEditor current, SideView view)
    {
        var readOnly = session.ReadOnly;
        switch (view)
        {
            case SideView.Cut:
                cutPanel.Draw(current);
                break;
            case SideView.Layer when current.SelectedLayerValue is { } layer && session.Source != null:
                layerPanel.Draw(current, layer, session.Source);
                break;
            case SideView.Several:
                DrawSelection(current, current.Selected.Count, readOnly);
                break;
            case SideView.Event when current.PrimaryEvent is { } primary:
                DrawEventProperties(current, primary, current.Selected.Count, readOnly);
                break;
        }
    }

    private static void DrawSelection(TimelineEditor current, int count, bool readOnly)
    {
        Lu.EmptyState(FontAwesomeIcon.LayerGroup, $"{count} selected", "Drag any one to move them all.");
        ImGui.Spacing();
        using (ImRaii.Disabled(readOnly || !current.CanDuplicateSelection))
        {
            if (ImGui.Button("Duplicate"))
                current.DuplicateSelection();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(readOnly || !TimelineCanvas.CanDeleteSelection(current)))
        {
            if (ImGui.Button("Delete"))
                current.DeleteSelection();
        }
    }

    private void DrawEventProperties(TimelineEditor current, TimelineEvent ev, int count, bool readOnly)
    {
        var kind = TmbEntrySchema.Find(ev.Magic);
        var duplicable = !readOnly && TimelineEdits.CanEdit(ev);
        var movable = !readOnly && TimelineEdits.CanMove(ev);
        // A stroke hit goes with every hit of its layer, though it doesn't move on its own.
        var deletable = movable || !readOnly && ev.HitsOf != null;
        // A copy that follows its original takes every setting from it: only its start is its own.
        var original = TimelineCopies.OriginalOf(current.Document, ev);
        var editable = duplicable && original == null;

        Lu.Icon(TimelineUi.LaneIcon(ev.Lane), TimelineWindowViews.LaneColour(ev.Lane));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, texts.LabelOf(current.Document, ev));
        if (ev.Access != TimelineAccess.Editable)
        {
            ImGui.SameLine(0, Theme.Gap);
            Lu.Badge(ev.Access == TimelineAccess.Locked ? "locked" : "move only", Theme.Muted);
            if (ImGui.IsItemHovered() && ev.LockReason is { } reason)
                ImGui.SetTooltip(reason);
        }
        if (ev.LockReason is { Length: > 0 } why)
            Lu.HintWrapped(ev.Access == TimelineAccess.Locked ? $"{why}. It is shown but never changed." : $"{why}. Its other values stay as they are.");
        // A grouped prop control is Movable, yet its group's place is edited here.
        propPlace.Draw(current, ev, !readOnly);
        if (count > 1)
            Lu.HintWrapped($"Part of a group of {count} events. They move together.");
        if (ev.Conditional)
            Lu.HintWrapped("Plays only under a condition.");
        if (LipSyncLinks.SoundOf(current.Document, ev) is { } lipSound)
        {
            DrawLipsOf(current, lipSound);
            if (LipSyncLinks.Blocker(current.Document) is { } blocker)
                Lu.HintWrapped($"{TimelineWindowViews.EventLabel(blocker)} stops lip sync once it plays.");
        }
        if (current.Document.FirstLoopOnly(ev, session.Source?.Clip.IsLoop == true))
            DrawFirstLoopOnly(current, ev, editable);
        if (StrokeHits.LayerOf(current.Document, ev) is { } strokeLayer)
            DrawHitOf(current, strokeLayer);
        if (original != null)
            DrawCopyOf(current, ev, original, readOnly);
        else if (TimelineCopies.Links(ev) && TimelineCopies.CopiesOf(current.Document, ev.Key) is > 0 and var copies)
            Lu.HintWrapped(copies == 1 ? "1 copy follows it." : $"{copies} copies follow it.");
        ImGui.Spacing();

        using (var facts = ImRaii.Table("##timeline-event-facts", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                TimelineUi.Fact("Kind");
                ImGui.TextUnformatted(TimelineWindowViews.KindName(ev.Magic));
                TimelineUi.Fact("Lane");
                ImGui.TextUnformatted(TimelineWindowViews.LaneName(ev.Lane));
                if (TimelinePainter.FromPack(current, ev))
                {
                    var other = TimelineEdits.FromOtherPack(current.Document, ev, current.ResidentMotions);
                    TimelineUi.Fact("Set");
                    ImGui.TextUnformatted(TimelineEdits.PackOf(current.Document, ev, current.ResidentMotions));
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(other
                            ? $"This face is from another set.\nSaving copies the faces into {session.CopiedFacesPlace()}."
                            : "This face is from the timeline's expression set.\nThe set is removed once its last face is gone.");
                }
                if (ev.LipsOf != null)
                {
                    // Lips made from a sound: their timing is their sound's, their motion is made from it.
                    DrawLipsTiming(current, ev, editable);
                    TimelineUi.Fact("Motion");
                    ImGui.TextColored(Theme.Muted, "Made from the sound when you save or preview");
                }
                else
                {
                    DrawTiming(current, ev, editable, movable);
                    // A copy's file is its original's: Choose and the path field change it for every linked entry. A stroke hit's is its layer's.
                    DrawPath(current, original ?? ev, kind, ev.HitsOf == null && (original != null ? duplicable : editable));
                }
                var placed = propPlace.Shows(current.Document, ev);
                // A sound's options say what they do instead of showing its raw fields.
                if (ev.Magic == "C063")
                    // A stroke hit plays once, the entry and alternative its layer gives: only its file's settings below are its own.
                    soundInspector.DrawEvent(current, ev, editable && ev.HitsOf == null, duplicable && LipSyncLinks.CanAdd(current.Document, ev));
                else if (kind != null && ev.LipsOf == null)
                    foreach (var field in kind.Fields)
                    {
                        // A VFX event's position, rotation and scale are in Place.
                        // A grouped prop's attach state is in Place; the rows that would split the group only read.
                        var row = PropPlaceEditor.RawRow(ev, field, placed);
                        if (EffectPlaceEditor.Placed(ev, field) || row == PropRawRow.Hidden)
                            continue;
                        TimelineUi.Fact(field.Label);
                        using var id = ImRaii.PushId(field.Name);
                        var value = ev.Values?.GetValueOrDefault(field.Name) ?? 0;
                        if (editable && row == PropRawRow.Editable)
                            DrawField(current, ev, field, value);
                        else
                            ImGui.TextUnformatted(TimelineWindowViews.FieldText(field, value));
                    }
            }
        }

        ImGui.Spacing();
        using (ImRaii.Disabled(!movable))
        {
            if (ImGui.Button("Move to playhead"))
                current.MoveSelectionTo(current.Playhead);
            Tours.TourTargets.Mark(Tours.TourTargetIds.EventToPlayhead);
        }
        if (ev.Magic == "C063")
        {
            ImGui.SameLine();
            soundInspector.DrawEndAtPlayhead(current, ev, editable);
        }
        ImGui.SameLine();
        var canCopy = current.CanDuplicateSelection;
        using (ImRaii.Disabled(readOnly || !canCopy))
        {
            if (ImGui.Button("Duplicate"))
                current.DuplicateSelection();
            Tours.TourTargets.Mark(Tours.TourTargetIds.EventDuplicate);
        }
        if (!canCopy && ev.LipsOf != null)
            TimelineUi.Tip(TimelineWindowViews.LipsCopyTip);
        ImGui.SameLine();
        using (ImRaii.Disabled(!deletable))
        {
            if (ImGui.Button("Delete"))
                current.DeleteSelection();
        }
        if (ev.HitsOf != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Removes every hit.");
        effectPlace.Draw(current, ev, editable);
        effectLooks.Draw(current, ev, editable);
        soundInspector.DrawFile(current, ev, editable);
    }

    /// <summary> Lips' line: the sound they follow, with Go to sound. </summary>
    private static void DrawLipsOf(TimelineEditor current, TimelineEvent sound)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, $"Follows the sound at {TimelineText.Seconds(sound.Start)}");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton("Go to sound"))
        {
            current.Select(sound.Key);
            current.Reveal(sound.Start);
        }
    }

    /// <summary> A stroke hit's lines: the layer that placed it, with Go to layer, and how many hits share its sound. </summary>
    private static void DrawHitOf(TimelineEditor current, MotionLayer layer)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, layer.Kind == MotionLayerKind.Impact ? TimelineWindowViews.ImpactHitPlaced(layer.Name) : TimelineWindowViews.StrokeHitPlaced(layer.Name));
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton("Go to layer"))
            current.SelectLayer(layer.Key);
        Lu.HintWrapped(TimelineWindowViews.StrokeHitsShare(StrokeHits.Of(current.Document, layer.Key).Count()));
    }

    /// <summary> Lips' start and length, which are their sound's, and their Mouth open. </summary>
    private static void DrawLipsTiming(TimelineEditor current, TimelineEvent lips, bool editable)
    {
        TimelineUi.Fact("Start");
        ImGui.TextUnformatted(TimelineWindowViews.FrameText(lips.Start));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, $"{TimelineText.Seconds(lips.Start)}, with its sound");
        TimelineUi.Fact("Length");
        ImGui.TextUnformatted(TimelineWindowViews.DurationText(lips.Duration));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, "as long as its sound");
        TimelineUi.Fact("Mouth open");
        var percent = LipSyncRows.MouthOpenPercent(lips);
        using (ImRaii.Disabled(!editable))
        {
            ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(170), ImGui.GetContentRegionAvail().X));
            var changed = ImGui.SliderInt("##mouth-open", ref percent, LipSyncRows.MinPercent, LipSyncRows.MaxPercent, "%d%%");
            TimelineUi.TrackField(current, changed, changed ? LipSyncRows.WithMouthOpen(lips, percent) : null);
        }
        TimelineUi.Tip("How wide the mouth opens at the loudest moments.");
        // Mouth open over time: a tick that edits the lips' weight on their row (a view setting), and Clear weight as one undo step.
        TimelineUi.Fact("Weight");
        using (ImRaii.Disabled(!editable))
        {
            var on = current.WeightLips == lips.Key;
            if (Lu.Checkbox("##lips-weight", ref on))
                current.SetLipWeightEditing(lips.Key, on);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Edit the lips' weight on their row.");
            ImGui.SameLine(0, Theme.Scaled(10));
            using (ImRaii.Disabled(lips.Weights == null))
                if (ImGui.Button("Clear weight"))
                    current.Commit(LipWeights.Clear(current.Document, lips.Key));
        }
    }

    /// <summary> A face that shows on the first loop only: why, and Start on frame 1, which plays it on every loop. </summary>
    private static void DrawFirstLoopOnly(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, "Plays on the first loop only: a later face takes over.");
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(!editable))
        {
            if (ImGui.SmallButton("Start on frame 1"))
                current.Commit(TimelineEdits.StartOnFrameOne(current.Document, ev.Key, current.MotionFrames));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Plays it on every loop.");
    }

    /// <summary> A copy's line: the event it follows, Go to original, and Unlink to edit it on its own. </summary>
    private static void DrawCopyOf(TimelineEditor current, TimelineEvent ev, TimelineEvent original, bool readOnly)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, TimelineCopies.CopyText(original));
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.SmallButton("Go to original"))
        {
            current.Select(original.Key);
            current.Reveal(original.Start);
        }
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(readOnly))
        {
            if (ImGui.SmallButton("Unlink"))
                current.Unlink(ev.Key);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Edit this copy on its own.");
    }

    private static void DrawTiming(TimelineEditor current, TimelineEvent ev, bool editable, bool movable)
    {
        TimelineUi.Fact("Start");
        if (movable)
        {
            var start = ev.Start;
            ImGui.SetNextItemWidth(Theme.Scaled(90));
            var changed = ImGui.InputInt("##start", ref start, 0, 0);
            Tours.TourTargets.Mark(Tours.TourTargetIds.EventStart);
            if (current.Selected.Count > 1)
            {
                // Several selected, such as a prop's parts: they move together, as a drag moves them.
                if (ImGui.IsItemActivated())
                    current.BeginFieldEdit();
                if (changed)
                    current.MoveSelectionStart(Math.Clamp(start, 0, TimelineDocument.MaxFrames));
                if (ImGui.IsItemDeactivated())
                    current.EndFieldEdit();
            }
            else
                TimelineUi.TrackField(current, changed, changed ? ev with { Start = Math.Clamp(start, 0, TimelineDocument.MaxFrames) } : null);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, TimelineText.Seconds(ev.Start));
        }
        else
            ImGui.TextUnformatted(TimelineWindowViews.FrameText(ev.Start));

        if (ev.Duration <= 0 && !ev.Resizable)
            return;
        TimelineUi.Fact("Length");
        if (TimelineDocument.Kept(ev))
        {
            var loops = TimelineDocument.Loops(ev);
            ImGui.TextUnformatted(loops ? $"Loops for about {TimelineWindowViews.LoopMinutes(ev)} min"
                : TimelineDocument.Moves(ev, current.MotionFrames) != null ? "Holds still" : "Until replaced");
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "kept");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip((loops ? TimelineWindowViews.LoopText(ev) : TimelineWindowViews.KeptText) + ".");
        }
        else if (TimelineDocument.Holds(ev) && TimelineDocument.Moves(ev, current.MotionFrames) == null)
        {
            // The game ignores the stored length; show how long the pose really shows. A moving face plays its own length.
            ImGui.TextUnformatted(TimelineWindowViews.DurationText(current.Document.HeldEnd(ev) - ev.Start));
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "held");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(TimelineWindowViews.HoldText(current.Document, ev) + ". Turn on Time control to set a length.");
        }
        else if (TimelineDocument.OwnPace(ev))
        {
            ImGui.TextUnformatted(TimelineWindowViews.DurationText(current.Document.PlayedFrames(ev, current.MotionFrames)));
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, "own speed");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Plays at its own speed. Turn on Time control to set a length.");
        }
        else if (editable && TimelineEdits.CanResize(ev) && ev.Duration <= TimelineDocument.MaxFrames)
        {
            var duration = ev.Duration;
            ImGui.SetNextItemWidth(Theme.Scaled(90));
            var changed = ImGui.InputInt("##duration", ref duration, 0, 0);
            if (ev.Magic == "C012")
                TimelineUi.Tip("Only a looping effect with triggers uses this.");
            TimelineUi.TrackField(current, changed, changed ? ev with { Duration = Math.Clamp(duration, 1, TimelineDocument.MaxFrames) } : null);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.TextColored(Theme.Muted, TimelineText.Seconds(ev.Duration));
        }
        else
            ImGui.TextUnformatted(TimelineWindowViews.DurationText(ev.Duration));
        if (TimelineEdits.TakesSpeed(ev, current.MotionFrames))
            DrawSpeed(current, ev, editable);
        if (TimelineDocument.CanKeep(ev))
            DrawKeep(current, ev, editable);
    }

    /// <summary> A moving face's speed in percent of its own: 50 plays it at half speed. </summary>
    private static void DrawSpeed(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        TimelineUi.Fact("Speed");
        var percent = TimelineEdits.SpeedPercent(ev);
        using (ImRaii.Disabled(!editable))
        {
            ImGui.SetNextItemWidth(Theme.Scaled(90));
            var changed = ImGui.InputInt("##face-speed", ref percent, 0, 0);
            TimelineUi.Tip("How fast the face plays. 100% is normal speed.");
            TimelineUi.TrackField(current, changed, changed ? TimelineEdits.WithSpeed(ev, percent) : null);
        }
        ImGui.SameLine(0, Theme.Gap);
        ImGui.TextColored(Theme.Muted, "%");
    }

    /// <summary> The Keep switch of a face: on, the game keeps showing it after the timeline ends. </summary>
    private static void DrawKeep(TimelineEditor current, TimelineEvent ev, bool editable)
    {
        TimelineUi.Fact("Keep");
        // A kept moving face that could loop but holds still (as some mods write it)
        // shows unticked, so ticking it makes it loop.
        var loops = TimelineEdits.CanLoop(current.Document, ev, current.MotionFrames);
        var kept = TimelineDocument.Kept(ev) && (ev.Loop || !loops);
        using (ImRaii.Disabled(!editable))
        {
            if (Lu.Checkbox("##keep", ref kept))
                current.Keep(ev.Key, kept);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.KeepTip(ev, TimelineDocument.Moves(ev, current.MotionFrames) != null, loops,
                TimelineEdits.TooShortToLoop(current.Document, ev, current.MotionFrames)));
    }

    /// <summary> The event's file or motion, or a prop's model, with Choose for one that can take another. </summary>
    private void DrawPath(TimelineEditor current, TimelineEvent ev, TmbEntryKind? kind, bool editable)
    {
        var picker = TimelineWindowViews.PickerFor(ev);
        var hasPath = ev.Path.Length > 0 || kind is { StringOffset: >= 0 };
        if (!hasPath && picker != TimelineAddKind.Prop)
            return;
        TimelineUi.Fact(picker == TimelineAddKind.Prop ? "Model" : ev.Lane is TimelineLane.Motion or TimelineLane.Expression or TimelineLane.LipSync ? "Motion" : "File");
        if (editable && picker is { } choose)
        {
            if (ImGui.SmallButton("Choose"))
                pickers.Request(choose, current.Playhead, ev.Key);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(choose == TimelineAddKind.Prop ? "Pick another prop model."
                    : TimelineCopies.ChooseTip(TimelineWindowViews.AddKindName(choose).ToLowerInvariant(), TimelineCopies.LinkedWith(current.Document, ev)));
            ImGui.SameLine(0, Theme.Gap);
        }
        if (picker == TimelineAddKind.Prop && !hasPath)
        {
            ImGui.TextUnformatted(texts.LabelOf(current.Document, ev));
            return;
        }
        if (editable && picker is TimelineAddKind.Sound or TimelineAddKind.Effect)
        {
            DrawPathField(current, ev);
            return;
        }
        if (ev.Path.Length == 0)
            ImGui.TextColored(Theme.Hint, "None");
        else
            LocalWidgets.PathText(texts.LabelOf(current.Document, ev), ev.Path);
        if (ev.Magic == "C010" && ev.Path.StartsWith("cfxf_", StringComparison.Ordinal))
            DrawEditFace(current, ev);
    }

    /// <summary>Opens a face event's face on its own (Edit face), which Back returns from, with the event it came from; set by the window.</summary>
    public Action<string, string, FaceOrigin>? OpenFace { get; set; }

    /// <summary>Edit face: the face a face event plays, opened on its own for your character's race and face.</summary>
    private void DrawEditFace(TimelineEditor current, TimelineEvent ev)
    {
        // An expression's own face is the one already open.
        if (session.Source is { Standalone: true } open && open.Clip.Name == ev.Path)
            return;
        var path = session.CatalogKey is { } key ? TimelineFace.FacePath(key, ev.Path, TimelineEdits.PackOf(current.Document, ev, null),
            current.ResidentMotions ?? (IReadOnlySet<string>)new HashSet<string>(), session.Source?.Capture.FacePacks,
            current.MotionPacks?.GetValueOrDefault(ev.Path) ?? default) : null;
        var reason = OpenFace == null || session.Animations == null ? "Face editing is unavailable."
            : session.ReadOnly ? "Wait for the timeline to finish."
            : session.CatalogKey == null ? "Your character's face isn't known yet."
            : path == null ? "This face isn't in your character's files."
            : null;
        using (ImRaii.Disabled(reason != null))
        {
            if (ImGui.SmallButton("Edit face") && path != null)
                OpenFace!(path, ev.Path, new FaceOrigin(ev.Key, ev.Path, ev.Start, texts.LabelOf(current.Document, ev)));
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(reason ?? "Edit this face's bones on its own. Back returns here.");
    }

    /// <summary>
    /// A sound's or effect's game path as a text field: Enter or leaving it applies the typed path as
    /// one undo step. Under it, the friendly name and where the collection gets the file.
    /// </summary>
    private void DrawPathField(TimelineEditor current, TimelineEvent ev)
    {
        // The buffer follows the event until the field is being typed in.
        if (pathFieldKey != ev.Key)
        {
            pathFieldKey = ev.Key;
            pathFieldActive = false;
            pathFieldError = null;
        }
        if (!pathFieldActive)
            pathFieldText = ev.Path;
        ImGui.SetNextItemWidth(Math.Min(Theme.Scaled(300), ImGui.GetContentRegionAvail().X));
        bool entered;
        using (ImRaii.PushFont(UiBuilder.MonoFont))
            entered = ImGui.InputText("##path", ref pathFieldText, 256, ImGuiInputTextFlags.EnterReturnsTrue);
        pathFieldActive = ImGui.IsItemActive();
        // A long path doesn't fit the field: hovering shows all of it.
        if (!pathFieldActive && ImGui.IsItemHovered() && ImGui.CalcTextSize(ev.Path).X > ImGui.GetItemRectSize().X)
            ImGui.SetTooltip(ev.Path);
        if (ImGui.IsItemActivated())
            pathFieldError = null;
        if (entered || ImGui.IsItemDeactivatedAfterEdit())
        {
            var next = TimelineWindowViews.WithPath(ev, pathFieldText, out pathFieldError);
            if (next != null && !ReferenceEquals(next, ev))
            {
                current.BeginFieldEdit();
                // A pending library import moves to a free path with every event that plays it; a taken path is a file that exists, so the event repoints.
                if (session.Imports.TryGetValue(ev.Path, out var import) && TimelineLibraries.Pending(import) && import.Library is { } directory &&
                    TimelineWindowViews.RenamesImport(pickers.LibraryFiles(directory), session.Imports.Keys, session.GameFileExists, next.Path))
                {
                    session.Imports[next.Path] = TimelineLibraries.Retarget(import, next.Path, directory);
                    if (import.Seconds > 0)
                        session.Catalog.RememberSeconds(next.Path, import.Seconds);
                    // One step: looks, pins and sound edits move with the path.
                    current.Change(TimelineWindowViews.Renamed(current.Document, ev.Path, next.Path));
                    pickers.ImportRenamed(ev.Path, next.Path);
                }
                else
                    current.Replace(next);
                current.EndFieldEdit();
            }
            pathFieldText = next?.Path ?? pathFieldText;
        }
        if (pathFieldError != null)
        {
            using var wrap = ImRaii.TextWrapPos(0f);
            ImGui.TextColored(Theme.Warning, pathFieldError);
        }
        ImGui.TextColored(Theme.Hint, texts.LabelOf(current.Document, ev));
        if (TimelineLibraries.SavesInto(current.Document, ev, session.Imports) is { } saveInto)
            Lu.HintWrapped($"Saved into {pickers.LibraryName(saveInto)} with the animation.");
        if (PathOrigin(ev) is { } origin)
        {
            if (origin.Warn)
            {
                using var wrap = ImRaii.TextWrapPos(0f);
                ImGui.TextColored(Theme.Warning, origin.Text);
            }
            else
                Lu.HintWrapped(origin.Text);
        }
    }

    /// <summary>
    /// Where the collection gets <paramref name="ev"/>'s path, once read (<see cref="TimelineSession.PathOrigin"/>); null until then. A warning
    /// when it plays an Instant Edit copy no mod has and the next save doesn't add (<see cref="TimelineWindowViews.MissingCopyText"/>).
    /// </summary>
    private (string Text, bool Warn)? PathOrigin(TimelineEvent ev)
    {
        if (session.PathOrigin(ev.Path) is not { IsCompleted: true } read)
            return null;
        if (!read.IsCompletedSuccessfully)
            return (TimelineSession.ErrorText(read.Exception), false);
        var (origin, mod) = read.Result;
        return origin == TimelinePathOrigin.Missing && TimelineWindowViews.IsOwnCopy(ev.Path) && !session.Imports.ContainsKey(ev.Path)
            ? (TimelineWindowViews.MissingCopyText(ev.Lane == TimelineLane.Effect), true)
            : (TimelineWindowViews.PathOriginText(origin, mod), false);
    }

    /// <summary> One field's control; its edits until it is left make one undo step. </summary>
    private static void DrawField(TimelineEditor current, TimelineEvent ev, TimelineField field, double value)
    {
        switch (field.Kind)
        {
            case TimelineFieldKind.Int:
            {
                var number = (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);
                ImGui.SetNextItemWidth(Theme.Scaled(110));
                var changed = ImGui.InputInt("##value", ref number, 0, 0);
                TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, field, Math.Clamp(number, field.Min, field.Max)) : null);
                break;
            }
            case TimelineFieldKind.Float:
            {
                var number = (float)value;
                ImGui.SetNextItemWidth(Theme.Scaled(110));
                var changed = ImGui.InputFloat("##value", ref number, 0, 0, "%.3f") && float.IsFinite(number);
                TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, field, Math.Clamp(number, field.Min, field.Max)) : null);
                break;
            }
            case TimelineFieldKind.Bool:
            {
                var on = value != 0;
                var changed = Lu.Checkbox("##value", ref on);
                TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, field, on ? 1 : 0) : null);
                break;
            }
            case TimelineFieldKind.Choice:
            {
                ImGui.SetNextItemWidth(Theme.Scaled(170));
                using var combo = ImRaii.Combo("##value", TimelineWindowViews.FieldText(field, value));
                if (!combo.Success)
                {
                    if (LinkUi.ComboWheel.Steps() is var steps and not 0 && field.Options.Length > 0
                        && LinkUi.ComboWheel.Pick(field.Options, entry => entry.Value == value, steps).Value is var picked && picked != value)
                        current.Replace(TimelineUi.With(ev, field, picked));
                    break;
                }
                foreach (var (label, option) in field.Options)
                    if (ImGui.Selectable(label, option == value) && option != value)
                        current.Replace(TimelineUi.With(ev, field, option));
                break;
            }
            case TimelineFieldKind.Flags:
            {
                var bits = (long)value;
                foreach (var (label, option) in field.Options)
                {
                    var bit = (long)option;
                    var set = (bits & bit) != 0;
                    var changed = Lu.Checkbox(label, ref set);
                    TimelineUi.TrackField(current, changed, changed ? TimelineUi.With(ev, field, set ? bits | bit : bits & ~bit) : null);
                }
                break;
            }
        }
    }
}
