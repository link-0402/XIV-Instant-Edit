using InstantEdit.Services.Animations.Motion;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string PoseKey = "pose";
    private const string PoseTitle = "Advanced Animation Editing";
    /// <summary> The pose tour's title before: the new mods its saves named still count as a tour's. </summary>
    private const string PoseOldTitle = "Pose your character";

    /// <summary> The add-layer menu's entries on a body clip, in its order (<see cref="TourTargetIds.LayerMenu"/>), and what the pose tour says of each. </summary>
    internal static readonly (string Target, string Title, string Body)[] LayerKinds =
    [
        (MenuLayerPose, "Pose layer", "Blends toward a pose you key: a .pose file, your current pose or a frame of an animation."),
        (MenuOffsetLayer, "Offset layer", "Turns, moves or scales bones by keys you set in the Bones window. The first animation tour shows how."),
        (MenuLayerLookAt, "Look at layer", "Turns the head toward a spot you move, or a bone it follows, a partner's too."),
        (MenuLayerHandShape, "Hand shape", "Sets the fingers to a hand shape. Curl and Spread change it."),
        (MenuLayerPin, "Pin layer", "Holds a bone at a spot, such as a foot on the floor. Pin feet plants both feet."),
        (MenuLayerBalance, "Balance layer", "Moves the hips to keep the body's weight over the feet."),
        (MenuLayerMotionKeys, "Motion keys", "The motion's own key poses. Edit, move or delete them like any other keys."),
        (MenuLayerAmplitude, "Amplitude layer", "Calms or exaggerates the motion. Pick it to try it."),
        (MenuLayerSmooth, "Smooth motion layer", "Evens out sudden movements, for a shaky or snappy clip."),
        (MenuLayerSwing, "Swing layer", "Swings bones back and forth, with a direction, tilt and twist."),
        (MenuLayerNoise, "Noise layer", "Adds a random wobble to bones, like a tail or a trembling hand."),
        (MenuLayerJiggle, "Jiggle layer", "Makes breasts, butt and belly bounce as the body moves."),
        (MenuLayerTail, "Tail layer", "Makes the tail trail the body's motion and swing on when it stops."),
        (MenuLayerRepeat, "Repeat layer", "Repeats a section of the motion: From, To and how many times it Plays."),
        (MenuLayerIdle, "Idle motion layer", "Adds breathing and weight shift from another animation, such as an idle."),
        (MenuLayerCopyMotion, "Copy motion layer", "Plays chosen bones as another animation moves them, such as one arm from another dance."),
        (MenuLayerSymmetry, "Symmetry layer", "Mirrors one side's motion onto the other."),
        (MenuLayerLink, "Link layer", "Joins a bone to a partner's bone, such as two held hands. Moving one moves the other."),
        (MenuLayerPenetration, "Penetration layer", "For two actors with IVCS bones: aims at a partner's opening, or opens for one."),
        (MenuLayerImpact, "Impact layer", "Jiggles breasts and butt when hands, hips or a partner hit them."),
        (MenuLayerFix, "Fix layer", "Repairs the motion: closes a loop, smooths jitter, or fixes joints and clipping."),
    ];

    /// <summary>
    /// Tour 11, the Timeline's layers: it opens as the animation tour does (a dance picked, Live on, paused), has the add-layer
    /// menu read by moving the mouse over it, then adds an Amplitude layer and turns it up, and a Look at layer that follows a
    /// hand, all shown by Live.
    /// </summary>
    private static TourDefinition Pose(TourSeams s)
    {
        // Taken as the menu first opens, so a layer picked there during the walk still counts.
        var amplitudes = new ClipCount(s, () => s.TimelineLayersOf(MotionLayerKind.Amplitude));
        var looks = new ClipCount(s, () => s.TimelineLayersOf(MotionLayerKind.LookAt));
        var liveOff = LiveOff(s);
        var addAgain = Lost("Click + Add layer again.", LaneAddLayer);
        var selectAmplitude = Lost("Select your Amplitude layer.", LaneLayers);
        var selectLook = new TourLost("Select your Look at layer.", LaneLayers);
        var pressYou = new TourLost("Press You first.", LayerPanelLookYou);
        TourStep[] steps =
        [
            .. LiveOpening(s),
            new(LaneAddLayer, "Add layer", "Layers change the motion on top of the clip. Click + Add layer to see every kind.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click + Add layer",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = () =>
                {
                    s.ShowTimeline();
                    s.ResetTimelineScroll();
                },
                Warning = liveOff,
                Arm = () =>
                {
                    amplitudes.Arm();
                    looks.Arm();
                    return s.TimelineAddLayerMenuOpen;
                },
                // The row scrolls into view by itself: it is missing only with no clip open.
                Lost = PickFirst(s),
            },
            // While the add-layer menu is open; passed once the layer is in.
            ReadList(s, LayerKinds, new(MenuLayerAmplitude, "Every layer", "Move the mouse over a layer to read what it does. Then pick Amplitude layer to try it.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick Amplitude layer",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = amplitudes.Rose,
                Arm = () => amplitudes.Rose,
                Lost = addAgain,
            }),
            new(LayerPanelAmount, "Movement", "100% keeps the motion as it is. Drag Movement higher, then press Space to see a bigger dance.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Drag Movement",
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Linger = true,
                Arm = () =>
                {
                    var before = LayerAmount(s, MotionLayerKind.Amplitude);
                    return () => LayerAmount(s, MotionLayerKind.Amplitude) is { } now && now != before;
                },
                Lost = selectAmplitude,
            },
            new(LaneAddLayer, "Add another", "Layers stack: each works on the motion the ones above it made. Click + Add layer.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click + Add layer",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = () =>
                {
                    s.ShowTimeline();
                    s.ResetTimelineScroll();
                },
                Warning = liveOff,
                SkipIf = looks.Rose,
                Arm = () => () => looks.Rose() || s.TimelineAddLayerMenuOpen(),
                Lost = PickFirst(s),
            },
            new(MenuLayerLookAt, "Try Look at", "Pick Look at layer. It turns the head toward what you choose next.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick Look at layer",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = looks.Rose,
                Arm = () => looks.Rose,
                Lost = addAgain,
            },
            new(LayerPanelLookYou, "Looks at", "Spot looks at a point you move with the gizmo. Press You to follow one of your own bones.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press You",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                // You shows the Bone list; a look that follows a bone is past it too.
                Arm = () => () => s.Marked(LayerPanelLookBone) || s.TimelineLookFollow() is not null,
                Lost = () => selectLook,
            },
            new(LayerPanelLookBone, "Bone", "Type hand in its search and pick a hand. The head follows it as the dance plays. If it's paused, press Space.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Pick a hand",
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Linger = true,
                Arm = () =>
                {
                    var before = s.TimelineLookFollow();
                    return () => s.TimelineLookFollow() is { } bone && bone != before;
                },
                Lost = () => s.Marked(LayerPanelLookYou) ? pressYou : selectLook,
            },
            new(LayerPanelOn, "Compare", "Untick this box to see the dance without the layer, then tick it again.")
            {
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Lost = () => selectLook,
            },
        ];
        return new(PoseKey, PoseTitle, TourIcon.Layers, 6, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                amplitudes.Reset();
                looks.Reset();
            },
            ResumeAt = LiveResume(s, steps),
        };
    }

    /// <summary>
    /// A step in an open menu that has it read before <paramref name="pick"/> is picked: the bubble says what the entry under the mouse does
    /// (<paramref name="kinds"/>), in any order, and keeps saying it until the mouse is on another one. Only the pick goes on: a step that
    /// went on by hovering left before it could be read (user report 2026-12-24).
    /// </summary>
    private static TourStep ReadList(TourSeams s, (string Target, string Title, string Body)[] kinds, TourStep pick)
    {
        var entries = kinds.ToDictionary(kind => kind.Target, kind => pick with { Target = kind.Target, Title = kind.Title, Body = kind.Body });
        TourStep? read = null;
        return pick with
        {
            Shows = () => read = s.TimelineMenuHovered() is { } hovered && entries.TryGetValue(hovered, out var entry) ? entry : read,
            Arm = () =>
            {
                read = null;
                return pick.Arm!();
            },
        };
    }
}
