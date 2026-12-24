using InstantEdit.Ui.Timeline;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string CutsKey = "cuts";
    private const string CutsTitle = "Cut and retime an animation";

    /// <summary>
    /// The clip band: a dance cut in two, a part slowed down, what else its panel does, the join smoothed, then the whole clip's length,
    /// all shown by Live.
    /// </summary>
    private static TourDefinition Cuts(TourSeams s)
    {
        var parts = new ClipCount(s, s.TimelineCutParts);
        var liveOff = LiveOff(s);
        var pickPart = Lost("Click a part of the clip band.", BandPart);
        var pickJoin = Lost("Click the line where two parts meet.", BandJoin);
        TourStep[] steps =
        [
            .. LiveOpening(s),
            new(BandClip, "The clip band", "This band is the whole clip. Right-click its middle, where you want a cut.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Right-click the clip band",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Arm = () =>
                {
                    parts.Arm();
                    return () => parts.Rose() || s.TimelineClipMenuOpen();
                },
                Lost = PickFirst(s, "Pick a body animation to cut it."),
            },
            // While the clip band's menu is open; passed once the clip has a part more.
            new(MenuCutHere, "Cut here", "Splits the clip in two where you clicked. Nothing is lost.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick Cut here",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = parts.Rose,
                Arm = () => parts.Rose,
                Lost = Lost("Right-click the clip band again.", BandClip),
            },
            new(BandPart, "Two parts", "Each part can be changed on its own. The one you clicked is selected; click a part to pick it.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click a part",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Arm = () => () => s.TimelineCutSelected() == TimelineCutTarget.Part,
                Lost = PickFirst(s),
            },
            new(CutPlaysOver, "Speed", "These settings are for the selected part. More frames slow it down, fewer speed it up.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Change Plays over",
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Linger = true,
                Arm = () =>
                {
                    var before = s.TimelineLength();
                    return () => s.TimelineLength() != before;
                },
                Lost = pickPart,
            },
            TimelineNote(s, CutNormalSpeed, "Normal speed", "Plays the part at its own speed again.", pickPart),
            TimelineNote(s, CutRemoveFrames, "Remove frames", "Takes these frames out. What follows moves earlier.", pickPart),
            TimelineNote(s, CutRepeatFrames, "Repeat frames", "Plays these frames again right after. What follows moves later.", pickPart),
            TimelineNote(s, CutReplaceBlend, "Replace with blend", "Swaps a part between two others for one smooth move. It needs a second cut, so it's grey for now.", pickPart),
            new(BandJoin, "The join", "Two parts meet at this line, already blended a little. Click it to change the blend.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the join",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Arm = () => () => s.TimelineCutSelected() == TimelineCutTarget.Join,
                Lost = Lost("Cut the clip again to make a join.", BandClip),
            },
            new(CutBlend, "Blend", "Over this many frames, one part melts into the next. Zero is a hard cut.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Change Blend",
                Clear = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Linger = true,
                Arm = () =>
                {
                    var before = s.TimelineDocument();
                    return () => !ReferenceEquals(s.TimelineDocument(), before);
                },
                Lost = pickJoin,
            },
            TimelineNote(s, CutPlacement, "Placement", "Puts the blend before the join, after it, or half on each side.", pickJoin),
            new(HeaderTime, "Clip length", "Click the time to change how long the whole clip plays.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the time",
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Arm = () => s.TimelineLengthOpen,
                Lost = PickFirst(s),
            },
            // While the length popup is open: it goes on once the popup closes.
            new(LengthSeconds, "Seconds", "Type a length and press Enter. Longer stretches the motion or plays it again. Click outside to go on.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.TimelineOpen,
                Arm = () => () => !s.TimelineLengthOpen(),
                Lost = Lost("Click the time again.", HeaderTime),
            },
            TimelineNote(s, ToolbarHistory, "Undo and redo", "Takes back any edit, one step at a time. Ctrl+Z does the same.", PickFirst(s)),
            TimelineNote(s, ToolbarSpeed, "Playback speed", "Slows playback to check a cut. The saved clip keeps its own speed.", PickFirst(s)),
        ];
        return new(CutsKey, CutsTitle, TourIcon.Cut, 4, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                parts.Reset();
            },
            ResumeAt = LiveResume(s, steps),
        };
    }
}
