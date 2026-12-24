using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string EventsKey = "events";
    private const string EventsTitle = "Add sounds, effects and faces";

    /// <summary>
    /// The Timeline's event lanes: a sound added and what its panel does, then the lanes for effects, faces, mouths and props, and
    /// Preview, which alone shows them. Live shows no events, so this one never asks for it.
    /// </summary>
    private static TourDefinition Events(TourSeams s)
    {
        // The sounds before the user's step, which the picker's step waits on too.
        var sounds = new ClipCount(s, s.TimelineSounds);
        var pickSound = Lost("Click a sound in its lane.", LaneSounds);
        TourStep[] steps =
        [
            GPoseGate(s),
            OpenTimeline(s),
            PickClip(s, "Pick an animation", "Search, or click one in the list. It plays on your character and opens here."),
            new(LaneSounds, "Sounds", "Double-click this lane where a sound should play.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Double-click the Sounds lane",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Arm = () =>
                {
                    sounds.Arm();
                    return () => sounds.Rose() || s.TimelineSoundPickerOpen();
                },
                // The lane scrolls into view by itself: it is missing only with no clip open.
                Lost = PickFirst(s),
            },
            // While the sound picker is open; passed once the sound is in.
            new(PickerList, "Pick a sound", "Type in the search to find one, then click it.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick a sound",
                Window = s.TimelineOpen,
                SkipIf = sounds.Rose,
                Arm = () => sounds.Rose,
                Lost = Lost("Double-click the Sounds lane again.", LaneSounds),
            },
            TimelineNote(s, EventStart, "Start", "The frame the sound starts on. Dragging it in its lane does the same.", pickSound),
            TimelineNote(s, EventSoundPlays, "Plays", "Once plays it one time. Keep looping repeats it while the animation loops.", pickSound),
            TimelineNote(s, EventToPlayhead, "Move to playhead", "Puts it on the frame you're looking at.", pickSound),
            TimelineNote(s, EventDuplicate, "Duplicate", "Makes a second one, such as for the next footstep.", pickSound),
            TimelineNote(s, LaneEffects, "Effects", "Glows, sparks and other game effects. Double-click the lane to add one.", PickFirst(s)),
            TimelineNote(s, LaneExpressions, "Expressions", "Faces, such as a smile. Double-click the lane to add one.", PickFirst(s)),
            TimelineNote(s, LaneLipSync, "Lip sync", "Mouth movement, as if your character talks or sings. Double-click the lane to add one.", PickFirst(s)),
            TimelineNote(s, LaneProps, "Props", "Things to hold, such as a book. Double-click the lane to add one.", PickFirst(s)),
            TimelineNote(s, HeaderPreview, "Preview", "Sounds, effects and faces show only in Preview, not in Live. Press it to hear your sound.", PickFirst(s)) with { Clear = true },
        ];
        return new(EventsKey, EventsTitle, TourIcon.Music, 4, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                sounds.Reset();
            },
            ResumeAt = index => ClipResume(s, index),
        };
    }
}
