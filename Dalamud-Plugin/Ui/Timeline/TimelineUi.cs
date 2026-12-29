using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary> Small drawing helpers the Timeline window's parts share: fact rows, tooltips, field edits, icons and colours. </summary>
internal static class TimelineUi
{
    public static readonly FontAwesomeIcon[] LaneIcons =
    [
        FontAwesomeIcon.Running, FontAwesomeIcon.Smile, FontAwesomeIcon.CommentDots, FontAwesomeIcon.VolumeUp,
        FontAwesomeIcon.Magic, FontAwesomeIcon.Toolbox, FontAwesomeIcon.EllipsisH,
    ];
    // Offset, amplitude, pose, symmetry, pin, fix, idle, swing, smooth motion, noise, look-at, link, repeat, balance, copy motion, expression mix,
    // penetration, mouth shapes, jiggle, impact and tail layers, by kind number; the removed kinds 13 and 15 (MotionLayerKinds.Removed) keep their slots, which nothing shows.
    public static readonly FontAwesomeIcon[] LayerIcons =
    [
        FontAwesomeIcon.Bone, FontAwesomeIcon.WaveSquare, FontAwesomeIcon.StreetView, FontAwesomeIcon.ArrowsAltH, FontAwesomeIcon.Thumbtack, FontAwesomeIcon.Wrench,
        FontAwesomeIcon.Wind, FontAwesomeIcon.Sync, FontAwesomeIcon.Feather, FontAwesomeIcon.Random, FontAwesomeIcon.Eye, FontAwesomeIcon.Handshake,
        FontAwesomeIcon.Redo, FontAwesomeIcon.Water, FontAwesomeIcon.BalanceScale, FontAwesomeIcon.Water, FontAwesomeIcon.Clone, FontAwesomeIcon.Smile,
        FontAwesomeIcon.Bullseye, FontAwesomeIcon.Surprise, FontAwesomeIcon.Heartbeat, FontAwesomeIcon.HandPaper, FontAwesomeIcon.Cat,
    ];

    public static FontAwesomeIcon LaneIcon(TimelineLane lane) => LaneIcons[Math.Min((int)lane, LaneIcons.Length - 1)];

    public static FontAwesomeIcon LayerIcon(MotionLayerKind kind) => LayerIcons[Math.Min((int)kind, LayerIcons.Length - 1)];

    /// <summary>A balance layer's Allowed Lift presets, least first.</summary>
    public static readonly PinSensitivity[] Drifts = [PinSensitivity.Strict, PinSensitivity.Normal, PinSensitivity.Loose];

    /// <summary>An Allowed Lift preset's name: Small counts the fewest feet as down, Large the most.</summary>
    public static string Drift(PinSensitivity drift) => drift switch
    {
        PinSensitivity.Strict => "Small",
        PinSensitivity.Loose => "Large",
        _ => "Normal",
    };

    /// <summary>
    /// A planted pin's Hold Down presets, the firmest first. The names run opposite to the presets': Strict holds the bone the most,
    /// so it is the widest preset, <see cref="PinSensitivity.Loose"/>.
    /// </summary>
    public static readonly PinSensitivity[] HoldDowns = [PinSensitivity.Loose, PinSensitivity.Normal, PinSensitivity.Strict];

    /// <summary>A Hold Down preset's name (see <see cref="HoldDowns"/>).</summary>
    public static string HoldDown(PinSensitivity preset) => preset switch
    {
        PinSensitivity.Loose => "Strict",
        PinSensitivity.Strict => "Loose",
        _ => "Normal",
    };

    public static uint U32(Vector4 colour) => ImGui.GetColorU32(colour);

    /// <summary> A pixel-snapped x for crisp one-pixel lines. </summary>
    public static float Crisp(float x) => MathF.Floor(x) + .5f;

    /// <summary> Starts a fact row: its muted label, then the value's cell. </summary>
    public static void Fact(string label)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Muted, label);
        ImGui.TableSetColumnIndex(1);
        ImGui.AlignTextToFramePadding();
    }

    public static void Tip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }

    /// <summary> A short coloured message with an optional dismiss button; true when dismissed. </summary>
    public static bool Note(string? dismissId, Vector4 colour, string text)
    {
        var dismissed = false;
        if (dismissId != null)
        {
            dismissed = Lu.GhostIconButton(dismissId, FontAwesomeIcon.Times, "Dismiss");
            ImGui.SameLine(0, Theme.Gap);
        }
        ImGui.AlignTextToFramePadding();
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(colour, text);
        return dismissed;
    }

    /// <summary>
    /// Undo and Redo for <paramref name="current"/>'s history, on one line. <paramref name="id"/> starts both ids, so the
    /// Timeline and the Bones window each draw their own; both are disabled while <paramref name="readOnly"/>.
    /// </summary>
    public static void DrawUndoRedo(string id, TimelineEditor current, bool readOnly)
    {
        var history = current.History;
        if (Lu.IconButton(id + "-undo", FontAwesomeIcon.Undo, "Undo (Ctrl+Z)", !readOnly && history.CanUndo))
            current.Undo();
        ImGui.SameLine(0, Theme.Scaled(2));
        if (Lu.IconButton(id + "-redo", FontAwesomeIcon.Redo, "Redo (Ctrl+Y)", !readOnly && history.CanRedo))
            current.Redo();
    }

    /// <summary> The Bones window switch's tooltip, on the action bar's Bones and the View menu's Bones window. </summary>
    public static string BonesWindowTip(bool open, bool face) =>
        open ? "Close the Bones window."
        : face ? "Open the Bones window to pick and pose face bones in the selected bone layer."
        : "Open the Bones window to pick bones on a body map and pose them in the selected bone layer.";

    /// <summary> Scale events with length's tooltip, on the action bar and in the length popup. </summary>
    public static string ScaleEventsTip(bool on) => on
        ? "Scale events with length is on. Changing the length also moves and stretches events."
        : "Scale events with length is off. Changing the length leaves events where they are.";

    /// <summary> Opens <paramref name="window"/> in front, or closes it. </summary>
    public static void Toggle(Window window)
    {
        window.IsOpen = !window.IsOpen;
        if (window.IsOpen)
            window.BringToFront();
    }

    /// <summary> Makes the last control's changes one undo step: begun when it activates, ended when it is left. </summary>
    public static void TrackField(TimelineEditor current, bool changed, TimelineEvent? next)
    {
        if (ImGui.IsItemActivated())
            current.BeginFieldEdit();
        if (changed && next != null)
            current.Replace(next);
        if (ImGui.IsItemDeactivated())
            current.EndFieldEdit();
    }

    public static TimelineEvent With(TimelineEvent ev, TimelineField field, double value) => With(ev, field.Name, value);

    /// <summary> The event with <paramref name="field"/> set; an Async VFX's Keep looping clears its Stops at (<see cref="TimelineEffectCheck.WithLoop"/>). </summary>
    public static TimelineEvent With(TimelineEvent ev, string field, double value) =>
        ev.Magic == "C173" && field == TimelineEffectCheck.LoopField
            ? TimelineEffectCheck.WithLoop(ev, value)
            : ev with { Values = (ev.Values ?? ImmutableDictionary<string, double>.Empty).SetItem(field, value) };
}
