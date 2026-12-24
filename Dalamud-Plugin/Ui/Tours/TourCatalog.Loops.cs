using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Timeline;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string LoopsKey = "loops";
    private const string LoopsTitle = "Smooth loops and fix motion";

    /// <summary> Fix layer's own list on a body clip, in its order (<see cref="TourTargetIds.FixMenu"/>), and what the tour says of each. </summary>
    internal static readonly (string Target, string Title, string Body)[] FixKinds =
    [
        (MenuFixMatch, "Match startup to loop", "For a clip that leads into a loop, such as sitting down. Blends its end into the loop."),
        (MenuFixClose, "Close loop", "Blends a loop's end into its start, for one that jumps or stops there."),
        (MenuFixJitter, "Smooth jitter", "Takes out small shakes and keeps the quick moves. Pick it to try it on any clip."),
        (MenuFixRoot, "Reset to root", "Brings your character back to where it stood and which way it faced."),
        (MenuFixJoints, "Natural joints", "Brings bent, twisted or stretched joints back to what a body can do."),
        (MenuFixClipping, "Fix clipping", "Moves hands and forearms out of the body."),
    ];

    /// <summary>
    /// What repairs a motion: the loop badge, the motion's own keys, Fix layer's list read by moving the mouse over it, and a
    /// Smooth jitter layer added and turned up.
    /// </summary>
    private static TourDefinition Loops(TourSeams s)
    {
        // Taken as the menu first opens, so one picked there while reading counts and ends the reading. Another fix doesn't: the steps after
        // it are about Smooth jitter.
        var fixes = new ClipCount(s, s.TimelineJitterFixes);
        var liveOff = LiveOff(s);
        var menuShut = new TourLost("Click + Add layer again.", LaneAddLayer);
        var listShut = new TourLost("Move to Fix layer again.", MenuLayerFix);
        // The list closes with the menu, or alone once the mouse leaves Fix layer.
        TourLost? ReadOn() => s.TimelineAddLayerMenuOpen() ? listShut : menuShut;
        var selectFix = Lost("Select your Smooth jitter layer.", LaneLayers);
        TourStep[] steps =
        [
            .. LiveOpening(s),
            new(BandSeam, "Does it loop?", "This says how the clip's end meets its start. Loops cleanly is fine, Pops is a jump, Stalls is a stop. Click it to read more.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the badge",
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                SkipIf = () => !s.TimelineLoops(),
                // Clicked, it says more on the right.
                Linger = true,
                Arm = () => () => s.TimelineCutSelected() == TimelineCutTarget.Seam,
                Lost = Lost("It shows at the clip's end once the motion is read.", BandClip),
            },
            new(BandClip, "The motion's own keys", "One repair is in the clip band's menu. Right-click the band.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Right-click the clip band",
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Arm = () => s.TimelineClipMenuOpen,
                Lost = PickFirst(s),
            },
            // While the clip band's menu is open: it goes on once the menu closes, picked or not.
            new(MenuMotionKeys, "Edit motion keys", "Finds the clip's main poses, to change or delete a bad one. Pick it, or click outside to go on.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.TimelineOpen,
                Arm = () => () => !s.TimelineClipMenuOpen(),
                Lost = Lost("Right-click the clip band again.", BandClip),
            },
            new(LaneAddLayer, "Other repairs are layers", "A fix goes on top of the clip, so you can turn it off again. Click + Add layer.", TourStepKind.YourTurn)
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
                    fixes.Arm();
                    return () => fixes.Rose() || s.TimelineAddLayerMenuOpen();
                },
                Lost = PickFirst(s),
            },
            // While the add-layer menu is open; passed once Fix layer's own list shows.
            new(MenuLayerFix, "Fix layer", "The other repairs are in here. Move the mouse onto it.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = fixes.Rose,
                Arm = () => () => s.Marked(MenuFixMatch),
                Lost = () => menuShut,
            },
            ReadList(s, FixKinds, new(MenuFixJitter, "Fixes", "Move the mouse over a fix to read what it does. Then pick Smooth jitter to try it.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick Smooth jitter",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = fixes.Rose,
                Arm = () => fixes.Rose,
                Lost = ReadOn,
            }),
            new(LayerPanelAmount, "Strength", "How much it takes out. Drag it, then press Space to see a calmer motion.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Drag Strength",
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Linger = true,
                Arm = () =>
                {
                    var before = LayerAmount(s, MotionLayerKind.Fix);
                    return () => LayerAmount(s, MotionLayerKind.Fix) is { } now && now != before;
                },
                Lost = selectFix,
            },
            TimelineNote(s, LayerPanelOn, "Compare", "Untick this box to see the motion without the fix, then tick it again.", selectFix) with
            {
                Clear = true,
                Warning = liveOff,
            },
        ];
        return new(LoopsKey, LoopsTitle, TourIcon.Loop, 5, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                fixes.Reset();
            },
            ResumeAt = LiveResume(s, steps),
        };
    }
}
