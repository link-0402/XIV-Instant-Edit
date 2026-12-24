using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string PartnersKey = "partners";
    private const string PartnersTitle = "Partners and save options";

    /// <summary>
    /// The actor list (a partner, whose clip shows, a saved state) and what a save can do besides: another skeleton, every race. Its save is
    /// kept in a new mod as the other tours keep theirs, but closing the popup goes on too: a clip opened as it is may have nothing to save.
    /// </summary>
    private static TourDefinition Partners(TourSeams s)
    {
        var save = new TimelineSaveRun(s, PartnersTitle);
        var openDock = Lost("Pick an animation in the Animations tab.", Loader, s.ShowTimelineLoader);
        var saving = TimelineSaveSteps(s, save, "Opens the save options. Nothing is written yet.");
        void ShowActors()
        {
            s.ShowTimeline();
            s.ShowTimelineLoader();
        }
        TourStep[] steps =
        [
            GPoseGate(s),
            OpenTimeline(s),
            PickClip(s, "Pick an animation", "Search, or click one in the list. It plays on your character and opens here."),
            new(ActorAdd, "Spawn a partner", "A partner is a second character to dance or pose with. Only you see it.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press the + button",
                Window = s.TimelineOpen,
                Prepare = ShowActors,
                Arm = () => s.TimelineSpawnOpen,
                Lost = openDock,
            },
            // While the partners' popup is open. Making a preset closes it with no partner there yet: only one spawned, or Skip, goes on.
            new(ActorPresets, "Pick a partner", "Click a preset to spawn it. None yet? Make one with New preset, then open this list again and click it.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.TimelineOpen,
                Arm = () =>
                {
                    var before = s.TimelinePartners();
                    return () => s.TimelinePartners() > before;
                },
                Lost = Lost("Press the + button again and click your preset, or skip this.", ActorAdd),
            },
            TimelineNote(s, ActorRows, "Who you edit", "Each has a clip of their own. Click a name to edit theirs, right-click a partner to despawn it.", openDock) with
            {
                Prepare = ShowActors,
            },
            TimelineNote(s, ActorState, "Save state", "Keeps every actor and edit in one file. The folder beside it loads it again.", openDock) with
            {
                Prepare = ShowActors,
            },
            TimelineNote(s, FooterSkeleton, "Skeleton", "Keep its own is right for most clips. Repair one that looks broken on other players.", PickFirst(s)),
            saving[0],
            saving[1] with
            {
                Target = SaveAllRaces,
                Title = "All races",
                Body = "Ticked, the save works on every race, not only yours. Press Save to make a new mod, or Cancel to finish without.",
                SkipIf = () => save.Saved || !save.Opened,
                Arm = () =>
                {
                    var landed = save.Watch();
                    return () => landed() || !s.TimelineSavePopupOpen() && !s.TimelineSaving();
                },
            },
        ];
        return new(PartnersKey, PartnersTitle, TourIcon.People, 4, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = save.Reset,
            ResumeAt = index => ClipResume(s, index),
        };
    }
}
