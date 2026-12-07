using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// A pin's Actor row, its partner bone list, its state line and the Attach popup, as fact rows of the pin's settings table
/// (<see cref="PinPartners"/> holds the logic). Attach reads the partner bone's track first, then attaches and keys the pin in one
/// undo step; until then the document doesn't change, so closing the popup or Cancel leaves nothing behind.
/// </summary>
internal static class PinPartnerFields
{
    private const string Popup = "##pin-attach";

    // Whose bones each pin's Attached to lists, by workspace, layer and bone: panel state only, never in the document.
    private static readonly Dictionary<(WorkspaceKey Self, string Layer, string Bone), WorkspaceKey> actors = [];
    // The bone picked on a partner, waiting in the popup for Attach.
    private static (WorkspaceKey Self, string Layer, string Bone, WorkspaceKey Partner, string PartnerBone)? picked;
    private static bool snap;
    // The track Attach reads before it changes anything, and where it keys; dropped with the popup.
    private static (Task<LinkTrack> Task, CancellationTokenSource Cancel, int Frame, bool Snap)? reading;
    private static string? failed;

    /// <summary>
    /// The Actor row, while another workspace has a clip to pin to or the pin rides one, and for a partner the bone list and the state
    /// line. True when this actor is picked, so the caller draws this skeleton's Attached to row.
    /// </summary>
    public static bool Draw(TimelineEditor current, MotionLayer layer, MotionPin pin, TimelineSession session, BonePosing posing,
        AnimationTimelineSource loaded, Dictionary<string, int> index, bool readOnly)
    {
        if (session.LinkPicker is not { } picker)
            return true;
        var self = picker.Key;
        var id = (self, layer.Key, pin.Bone);
        var attachedTo = pin.Partner is { } partner ? new WorkspaceKey(partner.Workspace) : self;
        var choices = PinPartners.Actors(self, session.ActorName(), picker.Candidates(), attachedTo, session.PartnerName(attachedTo.Preset)).ToList();
        if (choices.Count < 2)
            return true;
        if (!actors.TryGetValue(id, out var actor) || choices.All(choice => choice.Key != actor))
            actor = attachedTo;
        TimelineUi.Fact(TimelineWindowViews.PinActorLabel);
        var first = true;
        foreach (var (key, name) in choices)
        {
            if (!first)
                ImGui.SameLine(0, Theme.Gap);
            first = false;
            if (ImGui.RadioButton($"{name}##pin-actor-{key.Id}", actor == key))
                actor = key;
        }
        actors[id] = actor;
        if (actor == self)
            return true;

        var actorName = choices.First(choice => choice.Key == actor).Name;
        if (attachedTo == actor)
            DrawState(layer, pin, session);
        // The bones of the clip open there; asking reads that workspace's motion, as the Link picker does.
        var view = picker.Partner(actor.Preset);
        TimelineUi.Fact("Attached to");
        if (LinkFields.BoneCombo("##pin-partner-bone", attachedTo == actor ? pin.RelativeTo : null, () => view?.Played.Skeleton, null,
                TimelineWindowViews.PinNoClip(actorName), out var bone, repick: true) && !readOnly && view != null)
        {
            Drop();
            picked = (self, layer.Key, pin.Bone, actor, bone);
            snap = false;
            ImGui.OpenPopup(Popup);
        }
        DrawPopup(current, layer, pin, session, posing, loaded, index, view, actorName, readOnly);
        return false;
    }

    /// <summary>The state line of a pin on a partner's bone: hint coloured while it follows, warning coloured when it doesn't.</summary>
    private static void DrawState(MotionLayer layer, MotionPin pin, TimelineSession session)
    {
        var key = MotionPins.TrackKey(layer.Key, pin.Bone);
        var state = session.LinkStates.TryGetValue(key, out var known) ? known : (LinkState?)null;
        if (TimelineWindowViews.PinStateText(state, MotionPins.AsLink(pin), session.PartnerName, session.ActorName()) is not { } line)
            return;
        TimelineUi.Fact(string.Empty);
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(state == LinkState.On ? Theme.Hint : Theme.Warning, line);
    }

    private static void DrawPopup(TimelineEditor current, MotionLayer layer, MotionPin pin, TimelineSession session, BonePosing posing,
        AnimationTimelineSource loaded, Dictionary<string, int> index, LinkView? view, string actorName, bool readOnly)
    {
        using var popup = ImRaii.Popup(Popup);
        if (!popup.Success)
        {
            // Closed by a click outside: the read goes with it.
            if (picked is { } gone && gone.Layer == layer.Key && gone.Bone == pin.Bone)
                Drop();
            return;
        }
        if (picked is not { } pick || pick.Layer != layer.Key || pick.Bone != pin.Bone || view == null || view.Key != pick.Partner)
            return;
        // Attaching needs both actors drawn in GPose, where their sizes can be read.
        var mine = session.Playback.ActorScale();
        var blocked = readOnly ? null : mine == null ? TimelineWindowViews.LinkStateText(LinkState.OutOfGPose, MotionPins.AsLink(Attachable(pin, view, pick.PartnerBone)), session.PartnerName, session.ActorName())
            : view.Size == null ? TimelineWindowViews.LinkStateText(LinkState.Despawned, MotionPins.AsLink(Attachable(pin, view, pick.PartnerBone)), session.PartnerName, session.ActorName())
            : null;
        if (reading is { } read && read.Task.IsCompleted && Done(current, layer, pin, posing, loaded, index, view, pick.PartnerBone, read))
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        using var wrap = ImRaii.TextWrapPos(Theme.Scaled(320));
        ImGui.TextColored(Theme.Label, TimelineWindowViews.PinAttachTitle(actorName, pick.PartnerBone));
        ImGui.Separator();
        var waiting = reading != null;
        using (ImRaii.Disabled(waiting))
            ImGui.Checkbox(TimelineWindowViews.PinSnap + "##pin-snap", ref snap);
        ImGui.TextColored(Theme.Muted, snap ? TimelineWindowViews.PinSnaps : TimelineWindowViews.PinKeepsGap);
        if ((blocked ?? failed) is { } why)
            ImGui.TextColored(Theme.Warning, why);
        ImGui.Spacing();
        using (ImRaii.Disabled(waiting || readOnly || blocked != null))
        {
            if (ImGui.Button(TimelineWindowViews.PinAttach + "##pin-attach-go") && !waiting && !readOnly && blocked == null && mine is { } size)
            {
                failed = null;
                var cancel = new CancellationTokenSource();
                var token = cancel.Token;
                var partnerBone = pick.PartnerBone;
                reading = (Task.Run(() => PinPartners.AttachTrack(view, partnerBone, size, token), token), cancel,
                    PinPartners.AttachFrame(layer, current.Playhead), snap);
            }
        }
        if (waiting && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(TimelineWindowViews.PinReading);
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button(TimelineWindowViews.PinCancel + "##pin-attach-cancel"))
        {
            Drop();
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary>The pin as Attach would make it, for the state texts.</summary>
    private static MotionPin Attachable(MotionPin pin, LinkView view, string partnerBone) => PinPartners.Attached(pin, view, partnerBone);

    /// <summary>
    /// The read track came: attaches and keys the pin in one undo step, once the bones' frames are there. True when the popup is done;
    /// a failed read stays open, saying why.
    /// </summary>
    private static bool Done(TimelineEditor current, MotionLayer layer, MotionPin pin, BonePosing posing, AnimationTimelineSource loaded,
        Dictionary<string, int> index, LinkView view, string partnerBone, (Task<LinkTrack> Task, CancellationTokenSource Cancel, int Frame, bool Snap) read)
    {
        if (!read.Task.IsCompletedSuccessfully)
        {
            var missing = read.Task.Exception?.GetBaseException() is InvalidDataException error && error.Message == MotionEvaluator.Missing(partnerBone).Message;
            var link = MotionPins.AsLink(Attachable(pin, view, partnerBone));
            failed = TimelineWindowViews.LinkStateText(missing ? LinkState.NoBone : LinkState.Unreadable, link, _ => view.Name, view.Name);
            Drop(keepFailed: true);
            return false;
        }
        // The spot waits for the bones' frames, as Pin here does.
        if (!index.TryGetValue(pin.Bone, out var bone) || posing.FramesAt(loaded, current.Document, layer, read.Frame) is not { } frames)
            return false;
        var key = PinPartners.AttachSpot(frames.BeforeModel, bone, read.Task.Result, read.Frame, read.Snap);
        // Refused during a drag: it tries again on the next draw.
        if (!current.Commit(PinPartners.Attach(current.Document, layer.Key, pin, view, partnerBone, read.Frame, key)))
            return false;
        Drop();
        return true;
    }

    /// <summary>Ends the popup's read and its pick.</summary>
    private static void Drop(bool keepFailed = false)
    {
        if (reading is { } read)
        {
            read.Cancel.Cancel();
            read.Cancel.Dispose();
        }
        reading = null;
        if (!keepFailed)
        {
            failed = null;
            picked = null;
        }
    }
}
