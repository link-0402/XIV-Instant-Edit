using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Main;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The clip's motion to Blender and back, from the dock's Blender tab: Send motion to Blender sends it as the timeline plays
/// it now (cuts and bone layers applied), and Motion from Blender lists the armature's animations in Blender, reads the one
/// picked back and puts it in place of the clip's, as one undo step. A still pose (from the clip band's right-click menu) takes
/// the clip's place the same way, to start it from scratch, and so do a face's holds (still or moving), its neutral face and the
/// timeline with an animation from the loader's list after it.
/// The header's box says which motion plays in place of a clip's; the status line says it for a face.
/// </summary>
internal sealed class BlenderMotionPanel(TimelineSession session, MotionDecode decode)
{
    /// <summary>What a running read makes: a motion from Blender, a still pose, a face's hold or its neutral face, the clip mirrored, or an animation appended.</summary>
    private enum Hold : byte { Blender, Still, Face, Neutral, Mirror, Append }

    private AnimationDelivery? delivery;
    private Task<string>? sending;
    // A read's motion, or null when Blender's changes nothing, and whether Blender's scale was left out.
    private Task<(MotionReplacement? Motion, bool ScaleIgnored)>? reading;
    // The clip a read belongs to; the window may show another one by the time it ends.
    private string? readingClip;
    private CancellationTokenSource? cancel;
    // Cancel was pressed: the read ends at its next check.
    private bool stopping;
    // What the running read makes.
    private Hold hold;
    // The blend the running append puts before its animation.
    private volatile AppendedBlend? blend;
    // What the running mirror mirrors with.
    private MotionFlip? flip;
    private volatile string progress = string.Empty;
    private string? note;
    private bool noteWarns;
    // The picker's list from Blender while it comes (null in it: the add-on can't list, so the shown action is read), and once in.
    private Task<BlenderActionList?>? listing;
    private CancellationTokenSource? listCancel;
    private BlenderActionList? actions;
    private string search = string.Empty;
    // The frame the picker was last drawn: a list that comes after it closed reads nothing.
    private int pickerFrame = -10;
    // The list didn't come (an error, or an add-on without it): the picker closes when next drawn.
    private bool closePicker;
    private const string PickerId = "##blender-actions";

    /// <summary>Sends and reads through the main window's connection to Blender.</summary>
    public void Attach(AnimationDelivery animationDelivery) => delivery = animationDelivery;

    /// <summary>Told after an animation was appended.</summary>
    public Action? Appended { get; init; }

    /// <summary>A read runs: the document must not change until its motion is in.</summary>
    public bool Working => reading != null;

    /// <summary>Stops a read and drops the last message, when the window closes or another clip opens.</summary>
    public void Forget()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        reading = null;
        readingClip = null;
        stopping = false;
        note = null;
        ForgetList();
    }

    private void ForgetList()
    {
        listCancel?.Cancel();
        listCancel?.Dispose();
        listCancel = null;
        listing = null;
        actions = null;
    }

    /// <summary>
    /// The Blender tab's Send motion to Blender and Motion from Blender for <paramref name="current"/>, the open timeline (null
    /// for none), each greyed with why it is unavailable as its tooltip.
    /// </summary>
    public void DrawButtons(TimelineEditor? current)
    {
        var problem = Unavailable(current);
        var width = ImGui.GetContentRegionAvail().X;
        bool send;
        using (ImRaii.PushId("##blender-send"))
        using (ImRaii.Disabled(problem != null || sending != null || reading != null))
            send = ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Upload, "Send motion to Blender", null, null, null, new Vector2(width, 0));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(problem ?? "Send the motion as it plays now, with its cuts and bone layers.");
        if (send && current != null)
            Send(current);
        // ReplaceMotionAsync refuses a rebuilt or repaired clip only after Blender's motion was read.
        var rebuilt = session.Rebuild != null ? "Choose Keep its own under Skeleton first. Motion from Blender can't be applied to a rebuilt or repaired clip yet." : null;
        bool read;
        using (ImRaii.PushId("##blender-read"))
        using (ImRaii.Disabled((problem ?? rebuilt) != null || sending != null || reading != null))
            read = ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Download, "Get motion from Blender", null, null, null, new Vector2(width, 0));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(problem ?? rebuilt ?? "Pick an animation from Blender to replace this clip's motion. Press Ctrl+Z to undo.");
        if (read && current != null)
            List(current);
        DrawPicker(current, problem ?? rebuilt);
    }

    /// <summary>Asks Blender for its animations and opens the picker, which shows them once they come.</summary>
    private void List(TimelineEditor current)
    {
        ForgetList();
        search = string.Empty;
        closePicker = false;
        note = null;
        listCancel = new CancellationTokenSource();
        var token = listCancel.Token;
        var target = delivery!;
        var gamePath = session.Source!.Clip.GamePath;
        listing = Task.Run(() => target.ListActionsAsync(gamePath, token), token);
        ImGui.OpenPopup(PickerId);
    }

    /// <summary>
    /// The picker under Motion from Blender: Blender's animations for the armature, the one it shows marked and those sent
    /// from this clip tagged; a click reads it. <paramref name="problem"/> is why a read can't start now.
    /// </summary>
    private void DrawPicker(TimelineEditor? current, string? problem)
    {
        using var popup = ImRaii.Popup(PickerId);
        if (!popup.Success)
            return;
        pickerFrame = ImGui.GetFrameCount();
        // Nothing coming or in (the window forgot the list): the picker has nothing to show.
        if (current == null || problem != null || closePicker || listing == null && actions == null)
        {
            closePicker = false;
            ImGui.CloseCurrentPopup();
            return;
        }
        if (actions is not { } list)
        {
            Lu.Hint("Loading animations from Blender");
            return;
        }
        ImGui.TextColored(Theme.Muted, list.Armature.Length > 0 ? $"Animations on {list.Armature} in Blender" : "Animations in Blender");
        if (list.Actions.IsEmpty)
        {
            Lu.Hint("No animations affect this armature.");
            return;
        }
        var width = Math.Max(Theme.Scaled(300), ImGui.GetContentRegionAvail().X);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##blender-actions-search", "Search", ref search, 128);
        var shown = list.Actions.Where(a => search.Length == 0 || a.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        var rowHeight = ImGui.GetFrameHeight();
        var height = Math.Min(Math.Max(shown.Length, 1), 12) * (rowHeight + ImGui.GetStyle().ItemSpacing.Y);
        using var rows = ImRaii.Child("##blender-actions-rows", new Vector2(width, height));
        if (!rows.Success)
            return;
        if (shown.Length == 0)
            Lu.Hint("No matching animations.");
        for (var i = 0; i < shown.Length; i++)
            if (DrawAction(shown[i], i))
            {
                ImGui.CloseCurrentPopup();
                Read(current, shown[i].Name);
            }
    }

    /// <summary>One picker row: a dot when Blender shows it, its name, "this clip" when sent from it, and its length on the right.</summary>
    private static bool DrawAction(BlenderAction action, int index)
    {
        var left = ImGui.GetCursorPosX();
        var clicked = ImGui.Selectable($"##blender-action-{index}", false, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight()));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(action.Shown ? $"{action.Name}\nActive in Blender." : action.Name);
        var right = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        var length = $"{action.Frames} frames";
        ImGui.SameLine(left + Theme.Scaled(4));
        if (action.Shown)
            Lu.Icon(FontAwesomeIcon.Circle, Theme.PreviewBuilt);
        else
            ImGui.Dummy(new Vector2(ImGui.GetFontSize(), 0));
        ImGui.SameLine(left + Theme.Scaled(26));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(action.Name);
        if (action.FromClip)
        {
            ImGui.SameLine();
            ImGui.TextColored(Theme.PreviewBuilt, "this clip");
        }
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), right - ImGui.CalcTextSize(length).X - Theme.Scaled(4)));
        ImGui.TextColored(Theme.Muted, length);
        return clicked;
    }

    /// <summary>Why the motion can't go to Blender or come back now; null when it can.</summary>
    private string? Unavailable(TimelineEditor? current)
    {
        if (delivery == null || session.Animations == null)
            return "Blender isn't available.";
        if (current == null || session.Source is not { Document: not null } loaded)
            return "Open an animation first.";
        if (session.Busy)
            return "Wait for the timeline to finish.";
        // A face session opened from an expression is standalone too: it says face.
        if (current.Document.Face != null)
            return "Face animations have no body motion.";
        if (loaded.Standalone)
            return "Expressions have no motion.";
        if (decode.DecodedPose(loaded) is not { } decoded || Blending(current, decoded))
            return "The motion is still loading.";
        return session.BakeWaits(current.Document.Motion) ? "Wait for the timeline to finish." : null;
    }

    /// <summary>
    /// The motion as the timeline plays it now, made on a task: the decode, cut or stretched, with the layers. A Fix clipping layer keeps
    /// out of its partner's body as <paramref name="links"/> has it.
    /// </summary>
    internal static MotionClip Playing(MotionClip output, IReadOnlyList<MotionLayer> layers, MotionLinkSet links, CancellationToken token)
    {
        var playing = output.Clone();
        // The motion as this clip plays it on its own: the partner link isn't part of it.
        MotionEvaluator.Apply(playing, layers, token, ClipPartners.Tracks(layers, links));
        return playing;
    }

    private void Send(TimelineEditor current)
    {
        var loaded = session.Fresh(session.Source!);
        if (decode.DecodedPose(loaded) is not { } decoded)
            return;
        var output = decode.OutputMotion(current, decoded);
        var layers = current.Document.Motion;
        var links = session.Links;
        var clip = loaded.Clip;
        var name = AnimationPresentation.ExportName(loaded.Capture, loaded.Startup);
        var facts = new Dictionary<string, string>
        {
            ["gamePath"] = clip.GamePath,
            ["clip"] = clip.Name,
            ["skeleton"] = clip.Resolution?.Selected?.Source.Resource.GamePath ?? "",
            ["mod"] = loaded.Resource.ModName ?? loaded.Resource.ModDirectory ?? "",
            ["timeline"] = "1",
        };
        var target = delivery!;
        note = null;
        progress = "Sending motion to Blender";
        sending = Task.Run(async () =>
        {
            var take = AnimationTakes.FromMotion(Playing(output, layers, links, CancellationToken.None), name, facts);
            return await target.DeliverAnimationAsync(take, CancellationToken.None);
        });
    }

    /// <summary>Why the clip can't start from a still pose now; null when it can.</summary>
    public string? StillUnavailable(TimelineEditor current)
    {
        if (session.Animations == null || session.Source is not { } loaded || session.ReadOnly)
            return "Wait for the timeline to finish.";
        if (loaded.Standalone || current.FixedLength)
            return "Expressions have no motion.";
        if (reading != null)
            return "Wait for the motion to finish loading.";
        if (session.Rebuild != null)
            return "Choose Keep its own under Skeleton first. A still pose can't be applied to a rebuilt or repaired clip yet.";
        if (session.BakeWaits(current.Document.Motion))
            return "Wait for the timeline to finish.";
        return decode.DecodedPose(loaded) == null ? "The motion is still loading." : null;
    }

    /// <summary>
    /// Start from a still pose: the frame <paramref name="frame"/>, as the timeline plays it now, held for the clip's length
    /// becomes its motion; a pose layer over it then takes the keys (see <see cref="TimelineEditor.HoldStill"/>).
    /// </summary>
    public void HoldStill(TimelineEditor current, int frame)
    {
        var loaded = session.Fresh(session.Source!);
        if (decode.DecodedPose(loaded) is not { } decoded || session.Animations is not { } service)
            return;
        var output = decode.OutputMotion(current, decoded);
        var layers = current.Document.Motion;
        var links = session.Links;
        var frames = current.Document.Length;
        frame = Math.Clamp(frame, 0, frames);
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        stopping = false;
        hold = Hold.Still;
        readingClip = TimelineSession.ClipKey(loaded);
        note = null;
        progress = "Holding the pose";
        reading = Task.Run(async () =>
        {
            var playing = Playing(output, layers, links, token);
            return ((MotionReplacement?)await service.HoldStillAsync(loaded, playing, frame, frames, message => progress = message, token), false);
        }, token);
    }

    /// <summary>Why the clip can't be mirrored while its motion is still read.</summary>
    public const string MotionLoading = "The motion is still loading.";

    /// <summary>The clip is being mirrored.</summary>
    public bool Mirroring => reading != null && hold == Hold.Mirror;

    /// <summary>Why the clip can't be mirrored now; null when it can. Asking starts reading its motion.</summary>
    public string? MirrorUnavailable(TimelineEditor current)
    {
        if (session.Animations == null || session.Source is not { } loaded || session.Busy)
            return "Wait for the timeline to finish.";
        if (loaded.Standalone || current.FixedLength || current.Document.Face != null)
            return "This timeline has no body motion.";
        if (session.Rebuild != null)
            return "Choose Keep its own under Skeleton first. A rebuilt or repaired clip can't be mirrored yet.";
        if (decode.DecodedPose(loaded) is not { } decoded)
            return decode.FailedFor(loaded) ? "Could not read the motion." : MotionLoading;
        return decoded.BlendHint != 0 ? "An additive animation can't be mirrored." : null;
    }

    /// <summary>Mirror animation: the motion under the bone layers, mirrored, becomes the clip's, the layers changed to match (see <see cref="TimelineEditor.Mirror"/>).</summary>
    public void Mirror(TimelineEditor current)
    {
        var loaded = session.Fresh(session.Source!);
        if (MirrorUnavailable(current) != null || decode.DecodedPose(loaded) is not { } decoded || session.Animations is not { } service)
            return;
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        stopping = false;
        hold = Hold.Mirror;
        var mirror = flip = new MotionFlip(decoded.Skeleton);
        readingClip = TimelineSession.ClipKey(loaded);
        note = null;
        progress = "Mirroring the animation";
        reading = Task.Run(async () =>
            ((MotionReplacement?)await service.MirrorMotionAsync(loaded, decoded, mirror, message => progress = message, token), false), token);
    }

    /// <summary>Why no animation can go after the open timeline (<paramref name="current"/>) now; null when one can. Asking starts reading its motion.</summary>
    public string? AppendUnavailable(TimelineEditor? current)
    {
        if (current == null || session.Source is not { Document: not null } loaded)
            return "Open an animation first.";
        if (session.Animations == null || session.Busy)
            return "Wait for the timeline to finish.";
        if (loaded.Standalone || current.FixedLength || current.Document.Face != null)
            return "This timeline has no body motion.";
        if (session.Rebuild != null)
            return "Choose Keep its own under Skeleton first. Nothing can be appended to a rebuilt or repaired clip yet.";
        if (decode.DecodedPose(loaded) is not { } decoded)
            return decode.FailedFor(loaded) ? "Could not read the motion." : MotionLoading;
        // What plays goes into the appended motion, so its own natural blends must be there.
        if (Blending(current, decoded))
            return MotionLoading;
        // So does what a Fix clipping layer makes of its partner, whose track may still be building.
        if (session.BakeWaits(current.Document.Motion))
            return "Wait for the timeline to finish.";
        return decoded.BlendHint != 0 ? "Nothing can be appended to an additive animation." : MotionAppend.Refusal(current.Document.Motion);
    }

    /// <summary>Whether a natural blend of the timeline still waits for the game's transitions.</summary>
    private bool Blending(TimelineEditor current, MotionClip decoded)
    {
        decode.OutputMotion(current, decoded);
        return decode.ReadingGuides;
    }

    /// <summary>
    /// Append in the loader's list: <paramref name="item"/> after the timeline as it plays now, with <paramref name="transition"/> after a
    /// natural blend (see <see cref="TimelineEditor.AppendMotion"/>).
    /// </summary>
    public void Append(TimelineEditor current, AnimationLibraryItem item, bool transition)
    {
        var loaded = session.Fresh(session.Source!);
        if (AppendUnavailable(current) != null || decode.DecodedPose(loaded) is not { } decoded || session.Animations is not { } service)
            return;
        var output = decode.OutputMotion(current, decoded);
        var document = current.Document;
        var links = session.Links;
        var action = MotionAppend.Named(document.Replacement, item.Name);
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        stopping = false;
        hold = Hold.Append;
        readingClip = TimelineSession.ClipKey(loaded);
        note = null;
        progress = $"Appending {item.Name}";
        blend = null;
        reading = Task.Run(async () =>
        {
            (var appended, blend) = await service.AppendLibraryClipAsync(loaded, decoded, output, document.Motion, links, item, action, transition, _ => { }, token);
            return ((MotionReplacement?)appended, false);
        }, token);
    }

    /// <summary>Shows <paramref name="warning"/> on the status line.</summary>
    public void Say(string warning) => Message(warning, true);

    /// <summary>Why the face's length or its neutral face can't be set now; null when it can.</summary>
    public string? FaceUnavailable(TimelineEditor current)
    {
        if (session.Animations == null || session.Source is not { } loaded || session.ReadOnly)
            return "Wait for the timeline to finish.";
        if (current.Document.Face == null || loaded.MotionTarget.Standalone)
            return loaded.FaceProblem ?? "This timeline has no face animation.";
        if (reading != null)
            return "Wait for the motion to finish loading.";
        return decode.DecodedPose(loaded) == null ? "The face animation is still loading." : null;
    }

    /// <summary>
    /// A face's motion held for <paramref name="frames"/> frames (1 makes it still): its first frame, without the layers,
    /// which stay (see <see cref="TimelineEditor.HoldFace"/>).
    /// </summary>
    public void HoldFace(TimelineEditor current, int frames) => StartFace(current, Hold.Face, frames, "Holding the face");

    /// <summary>Starts the face from the neutral face, at its length (see <see cref="TimelineEditor.NeutralFace"/>).</summary>
    public void NeutralFace(TimelineEditor current) => StartFace(current, Hold.Neutral, current.Document.Face?.Frames ?? 1, "Setting the neutral face");

    private void StartFace(TimelineEditor current, Hold kind, int frames, string text)
    {
        var loaded = session.Fresh(session.Source!);
        if (decode.DecodedPose(loaded) is not { } decoded || session.Animations is not { } service)
            return;
        // The face's own motion, its first frame and tracks as decoded (not held for the timeline): the layers stay on top of what it becomes.
        var output = decoded;
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        stopping = false;
        hold = kind;
        readingClip = TimelineSession.ClipKey(loaded);
        note = null;
        progress = text;
        reading = Task.Run(async () => ((MotionReplacement?)(kind == Hold.Neutral
            ? await service.NeutralFaceAsync(loaded, output, frames, message => progress = message, token)
            : await service.HoldStillAsync(loaded, output, 0, frames, message => progress = message, token)), false), token);
    }

    /// <summary>Reads <paramref name="action"/> from Blender, which shows it first; null reads the action Blender shows.</summary>
    private void Read(TimelineEditor current, string? action)
    {
        hold = Hold.Blender;
        var loaded = session.Fresh(session.Source!);
        if (decode.DecodedPose(loaded) is not { } decoded || session.Animations is not { } service)
            return;
        var output = decode.OutputMotion(current, decoded);
        var document = current.Document;
        var layers = document.Motion;
        var links = session.Links;
        var target = delivery!;
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        stopping = false;
        readingClip = TimelineSession.ClipKey(loaded);
        note = null;
        progress = action != null ? $"Loading \"{action}\" from Blender" : "Loading motion from Blender";
        reading = Task.Run(async () =>
        {
            var playing = Playing(output, layers, links, token);
            if (playing.Duration <= 0)
                throw new InvalidOperationException("This animation has no length to replace.");
            var rate = (playing.Samples - 1) / (double)playing.Duration;
            var read = await target.ReadMotionAsync(new AnimationReadRequest(rate, loaded.Clip.GamePath, loaded.Clip.Name, playing.Skeleton, action), token);
            return (await service.ReplaceMotionAsync(loaded, playing, read, document, message => progress = message, token), read.ScaleIgnored);
        }, token);
    }

    /// <summary>Cancel on the progress line: the read stops at its next check, and its motion, if it gets one, is dropped.</summary>
    private void Stop()
    {
        stopping = true;
        cancel?.Cancel();
    }

    /// <summary>
    /// Every frame: takes a finished send or read; a read's motion goes in as one undo step.
    /// </summary>
    public void Poll(TimelineEditor current)
    {
        if (listing is { IsCompleted: true } listed)
        {
            listing = null;
            listCancel?.Dispose();
            listCancel = null;
            // The picker was closed while the list came: nothing to show or read.
            var open = ImGui.GetFrameCount() - pickerFrame <= 2;
            if (listed.IsCompletedSuccessfully && listed.Result is { } list)
                actions = list;
            else
            {
                closePicker = true;
                if (!listed.IsCompletedSuccessfully)
                {
                    if (open && !listed.IsCanceled)
                        Message("Could not list Blender animations: " + TimelineSession.ErrorText(listed.Exception), true);
                }
                // An add-on without the list reads the action Blender shows.
                else if (open && Unavailable(current) == null && session.Rebuild == null)
                    Read(current, null);
            }
        }
        if (sending is { IsCompleted: true } sent)
        {
            sending = null;
            if (sent.IsCompletedSuccessfully)
                Message(sent.Result, false);
            else
                Message("Could not send motion: " + TimelineSession.ErrorText(sent.Exception), true);
        }
        if (reading is not { IsCompleted: true } read)
            return;
        reading = null;
        cancel?.Dispose();
        cancel = null;
        var stopped = stopping;
        stopping = false;
        if (stopped || read.IsCanceled)
            Message("Cancelled.", false);
        else if (!read.IsCompletedSuccessfully)
            Message((hold switch { Hold.Blender => "Could not load motion: ", Hold.Neutral => "Could not set the neutral face: ", Hold.Mirror => "Could not mirror the animation: ",
                        Hold.Append => "Could not append the animation: ", _ => "Could not hold the pose: " }) +
                    TimelineSession.ErrorText(read.Exception), true);
        else if (session.Source is not { } now || TimelineSession.ClipKey(now) != readingClip)
            Message("The clip changed while loading. Try again.", true);
        else if (read.Result.Motion is not { } replacement)
            Message(TimelineWindowViews.BlenderUnchangedLine(read.Result.ScaleIgnored), false);
        else if (session.Busy || !(hold switch
                 {
                     Hold.Still => current.HoldStill(replacement),
                     Hold.Face => current.HoldFace(replacement),
                     Hold.Neutral => current.NeutralFace(replacement),
                     Hold.Mirror => current.Mirror(replacement, flip!),
                     Hold.Append => current.AppendMotion(replacement, blend),
                     _ => current.ReplaceMotion(replacement),
                 }))
            Message(hold == Hold.Blender ? "The timeline is busy. Try again." : "The timeline is busy. Try again.", true);
        else if (hold == Hold.Still)
            Message("Pose held. Add keys or adjust bones in the new pose layer.", false);
        else if (hold == Hold.Neutral)
            Message("Neutral face set. Key the new face in the pose layer.", false);
        else if (hold == Hold.Append)
            Appended?.Invoke();
    }

    private void Message(string text, bool warns)
    {
        note = text;
        noteWarns = warns;
    }

    /// <summary>
    /// The status line's notes: a send or read running, how the last one went, and for a face which motion plays (a clip's
    /// shows in the header's box). <see cref="Poll"/> takes a finished one.
    /// </summary>
    public IEnumerable<StatusNote> Notes(TimelineEditor current)
    {
        var notes = new List<StatusNote>(2);
        if (sending != null || reading != null)
            notes.Add(reading != null && !stopping
                ? new StatusNote("blender", StatusKind.Working, progress, "Cancel", Stop)
                : new StatusNote("blender", StatusKind.Working, stopping ? "Stopping" : progress));
        else if (note is { } text)
            notes.Add(new StatusNote("blender", noteWarns ? StatusKind.Warning : StatusKind.Notice, text));
        // Which motion plays in place of a face's; Ctrl+Z goes back.
        if (current.Document.Replacement?.Origin is { } replacement && !TimelineWindowViews.ReplacementShown(current.Document, current.FixedLength))
            notes.Add(new StatusNote("blender-motion", StatusKind.Notice, TimelineWindowViews.BlenderMotionLine(replacement)));
        return notes;
    }
}
