using InstantEdit.Services.Animations.Motion;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string AnimationKey = "animation";
    private const string AnimationTitle = "Your first animation edit";

    /// <summary> The index of the step that picks a clip, in every Timeline tour: one going on with no clip open goes back there. </summary>
    private const int ClipPickStep = 2;

    /// <summary> The lost entry of a step that needs a clip open: the loader, the dock shown on its Animations tab. </summary>
    private static Func<TourLost?> PickFirst(TourSeams s, string text = "Pick an animation in the Timeline.")
        => Lost(text, Loader, s.ShowTimelineLoader);

    /// <summary>
    /// Tour 8, the Timeline: a clip picked, Live turned on and the clip paused on a frame, a bone turned on an offset layer and the clip
    /// trimmed after it, all shown by Live; then played, previewed as a save writes it, and saved. Its save goes into a new mod only: Save
    /// to is New mod under the tour's name while the save steps show, and only a save made after the step began counts. Undo last save
    /// is only pointed at.
    /// </summary>
    private static TourDefinition Animation(TourSeams s)
    {
        var save = new TimelineSaveRun(s, AnimationTitle);
        // The offset layers and the length before the user's step, which its menu step waits on too.
        var offsets = new ClipCount(s, s.TimelineOffsetLayers);
        var length = new ClipCount(s, s.TimelineLength);
        // The clip band's menu opened in the Trim step: skipped, its entry is passed by too.
        var menuOpened = false;
        var liveOff = LiveOff(s);
        TourStep[] steps =
        [
            .. LiveOpening(s),
            PickFrame(s),
            .. OffsetLayerSteps(s, offsets),
            new(BandClip, "Trim", "Cuts shorten, split or repeat the clip. Right-click the clip band well to the right of the playhead, so your turn stays.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Right-click the clip band",
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                Arm = () =>
                {
                    length.Arm();
                    menuOpened = false;
                    return () =>
                    {
                        menuOpened |= s.TimelineClipMenuOpen();
                        return length.Fell() || menuOpened;
                    };
                },
                Lost = PickFirst(s, "Pick a body animation to cut it."),
            },
            // While the clip band's menu is open; passed once the clip is shorter.
            new(MenuRemoveToEnd, "Remove from here to the end", "Trims the clip from where you clicked to its end.",
                TourStepKind.YourTurn)
            {
                InPopup = true,
                YourTurnLabel = "Click it",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = () => !menuOpened || length.Fell(),
                Arm = () => length.Fell,
                Lost = Lost("Right-click the clip band again.", BandClip),
            },
            PlayStep(s, "Press Play to see your turn and your trim in motion."),
            PreviewStep(s, "Live shows bones and cuts. Preview builds the file as Save writes it."),
            .. TimelineSaveSteps(s, save, "Writes your edit into a new mod."),
            UndoSaveStep(s, save),
        ];
        return new(AnimationKey, AnimationTitle, TourIcon.Running, 5, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                save.Reset();
                offsets.Reset();
                length.Reset();
                menuOpened = false;
            },
            ResumeAt = LiveResume(s, steps),
        };
    }

    /// <summary>
    /// An offset layer added on the paused clip, its bones opened in the Bones window, one picked and turned. <paramref name="offsets"/>
    /// counts the offset layers from before the user's step, which its menu step waits on too. With <paramref name="reuse"/>, the later
    /// tours', a selected offset layer and a picked bone pass the steps that make them.
    /// </summary>
    private static TourStep[] OffsetLayerSteps(TourSeams s, ClipCount offsets, bool reuse = false)
    {
        var liveOff = LiveOff(s);
        bool HasLayer() => reuse && s.TimelineLayerKind() == MotionLayerKind.Offset;
        return
        [
            new(LaneAddLayer, "Add layer", "Layers change the motion on top of the clip. The clip itself stays as it is.", TourStepKind.YourTurn)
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
                SkipIf = HasLayer,
                Arm = () =>
                {
                    offsets.Arm();
                    return () => offsets.Rose() || s.TimelineAddLayerMenuOpen();
                },
                // The row scrolls into view by itself: it is missing only with no clip open.
                Lost = PickFirst(s),
            },
            // While the add-layer menu is open; passed once the layer is in.
            new(MenuOffsetLayer, "Offset layer", "An offset layer turns and moves bones. Pick Offset layer in its list.", TourStepKind.YourTurn)
            {
                NoSkip = true,
                InPopup = true,
                YourTurnLabel = "Pick Offset layer",
                Window = s.TimelineOpen,
                Warning = liveOff,
                SkipIf = () => offsets.Rose() || HasLayer(),
                Arm = () => offsets.Rose,
                Lost = Lost("Click + Add layer again.", LaneAddLayer),
            },
            new(LayerPanelPoseInBones, "Pose in Bones window", "Opens your layer's bones on a body map.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Pose in Bones window",
                NoSkip = true,
                Window = s.TimelineOpen,
                Prepare = s.ShowTimeline,
                Warning = liveOff,
                SkipIf = () => reuse && s.BonesOpen(),
                Arm = () => s.BonesOpen,
                Lost = Lost("Select your layer in the Timeline.", LaneLayers),
            },
            new(BonesMap, "Pick a bone", "Click a dot on the body, such as an upper arm.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click a dot",
                NoSkip = true,
                Window = s.BonesOpen,
                Prepare = s.ShowBones,
                Warning = liveOff,
                // A picked head still asks: IK holds it, so it turns less than the ball does.
                SkipIf = () => HasLayer() && s.TimelineBone() is { } picked && picked != "j_kao",
                Arm = () =>
                {
                    var before = s.TimelineBone();
                    return () => s.TimelineBone() is { } bone && bone != before;
                },
                Lost = Lost("Open Map and click a dot.", BonesPageMap),
            },
            TurnStep(s, "Turn it", "Drag the ball, or the gizmo on your character. The turn is keyed at the playhead."),
        ];
    }

    /// <summary> A bone turned with the Bones window's ball; passed once a turn made in the step is keyed at the playhead. </summary>
    private static TourStep TurnStep(TourSeams s, string title, string body) =>
        new(BonesBall, title, body, TourStepKind.YourTurn)
        {
            YourTurnLabel = "Drag the ball",
            Clear = true,
            Window = s.BonesOpen,
            Prepare = s.ShowBones,
            Warning = LiveOff(s),
            Linger = true,
            Arm = () =>
            {
                // A key there from before the step still waits for a turn.
                var before = s.TimelineDocument();
                return () => s.TimelineBoneKeyed() && !ReferenceEquals(s.TimelineDocument(), before);
            },
            Lost = Lost("Pick a bone of your offset layer.", BonesMap),
        };

    /// <summary> A step that only explains a control of the Timeline. </summary>
    private static TourStep TimelineNote(TourSeams s, string target, string title, string body, Func<TourLost?> lost) =>
        new(target, title, body)
        {
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Lost = lost,
        };

    /// <summary> Play, once the edits are made: the clip was paused while they were. </summary>
    private static TourStep PlayStep(TourSeams s, string body) =>
        new(ToolbarPlay, "Play", body, TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Play",
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Warning = LiveOff(s),
            Linger = true,
            Arm = () => s.TimelinePlaying,
            Lost = PickFirst(s),
        };

    /// <summary> Undo last save, only after the tour's own save: it only points. </summary>
    private static TourStep UndoSaveStep(TourSeams s, TimelineSaveRun save) =>
        new(FooterUndo, "Undo last save", "Takes the save back if you change your mind.")
        {
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            SkipIf = () => !save.Saved,
        };

    /// <summary> The selected layer's strength while it is of <paramref name="kind"/>; null otherwise. </summary>
    private static float? LayerAmount(TourSeams s, MotionLayerKind kind) => s.TimelineLayerKind() == kind ? s.TimelineLayerAmount() : null;

    /// <summary> The edits show only through Live: picking another clip, a walk or a save's stop turns it off. </summary>
    private static Func<string?> LiveOff(TourSeams s) => () => s.TimelineLive() ? null : "Turn Live on again.";

    /// <summary>
    /// How the tours that edit under Live begin: GPose, the Timeline opened, a dance picked, Live turned on and the clip paused. The first
    /// tour alone explains picking a frame, Play, Preview and Save: the later ones leave them out (user ruling 2026-12-24). The pick stays at <see cref="ClipPickStep"/>.
    /// </summary>
    private static TourStep[] LiveOpening(TourSeams s) =>
    [
        GPoseGate(s),
        OpenTimeline(s),
        PickClip(s, "Pick an animation", "Choose Dances or search, then click one in the list. It plays on your character and opens here."),
        new(HeaderLive, "Live", "Live shows your edits on your character as you make them. Press Live to turn it on.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Live",
            NoSkip = true,
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Warning = s.TimelineLiveBlocked,
            Arm = () => s.TimelineLive,
            Lost = PickFirst(s),
        },
        new(ToolbarPlay, "Pause", "Pause holds your character on one frame while you edit. Space does the same.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Pause",
            NoSkip = true,
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Warning = LiveOff(s),
            Arm = () => () => s.TimelineLive() && s.TimelinePaused(),
            Lost = PickFirst(s),
        },
    ];

    /// <summary> A frame picked in the ruler on the paused clip. </summary>
    private static TourStep PickFrame(TourSeams s) =>
        new(Ruler, "Pick a frame", "Click near the middle of the ruler. The playhead moves there and your character follows. The arrow keys step one frame.",
            TourStepKind.YourTurn)
        {
            YourTurnLabel = "Click the ruler",
            Clear = true,
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Warning = LiveOff(s),
            Arm = () =>
            {
                var before = s.TimelinePlayhead();
                return () => s.TimelinePlayhead() != before;
            },
            Lost = PickFirst(s),
        };

    /// <summary>
    /// Where a Timeline tour goes on: with no clip open, at the pick; with Live off, back at the Live step, up to Preview in the
    /// tour that has it, as the steps between them show their edits through Live.
    /// </summary>
    private static Func<int, int> LiveResume(TourSeams s, TourStep[] steps)
    {
        var live = Array.FindIndex(steps, step => step.Target == HeaderLive);
        var preview = Array.FindIndex(steps, step => step.Target == HeaderPreview);
        return index => ClipResume(s, index) is var at && at > live && (preview < 0 || at < preview) && !s.TimelineLive() ? live : at;
    }

    /// <summary> Preview, passed once a build made in the step shows. </summary>
    private static TourStep PreviewStep(TourSeams s, string body) =>
        new(HeaderPreview, "Preview", body, TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Preview",
            Window = s.TimelineOpen,
            Prepare = s.ShowTimeline,
            Linger = true,
            Arm = () =>
            {
                // A preview built before the step is of the clip without these edits. Under Live the print can stay the clip's own
                // (a build that bakes nothing binds as the clip does), so a build seen in the step counts too, once it shows.
                var before = s.TimelinePreviewPrint();
                var built = false;
                return () =>
                {
                    if (s.TimelinePreviewBuilding())
                    {
                        built = true;
                        return false;
                    }
                    return s.TimelinePreviewPrint() is { } now && (now != before || built);
                };
            },
            Lost = PickFirst(s),
        };

    /// <summary>
    /// A count on the open clip (its length or offset layers) that a step waits to see go up or down. Its baseline belongs to one
    /// clip: it is taken only once a clip is open, and again when another clip opens, so a count read with no clip open or on
    /// another clip never passes the step.
    /// </summary>
    private sealed class ClipCount(TourSeams s, Func<int> count)
    {
        // The clip the baseline was taken on; null for none yet.
        private string? clip;
        private int baseline;

        /// <summary> Takes the baseline now, on the clip open now; with none open, the first clip that opens takes it. </summary>
        public void Arm()
        {
            clip = s.TimelineClip();
            baseline = count();
        }

        /// <summary> No baseline: the first clip seen takes one. </summary>
        public void Reset() => clip = null;

        /// <summary> The count went up on the clip the baseline was taken on. A clip seen first, or another one, takes a new baseline instead. </summary>
        public bool Rose() => Moved(up: true);

        /// <summary> The count went down on the clip the baseline was taken on, as <see cref="Rose"/>. </summary>
        public bool Fell() => Moved(up: false);

        private bool Moved(bool up)
        {
            if (s.TimelineClip() is not { } now)
                return false;
            if (now != clip)
            {
                clip = now;
                baseline = count();
                return false;
            }
            return up ? count() > baseline : count() < baseline;
        }
    }

    /// <summary> Going on with no clip open goes back to picking one. </summary>
    private static int ClipResume(TourSeams s, int index) => index > ClipPickStep && !s.TimelineClipOpen() ? ClipPickStep : index;

    /// <summary> The Timeline tours begin in GPose, where animations play. </summary>
    private static TourStep GPoseGate(TourSeams s) =>
        new(MainAnimations, "Enter GPose", "Animations play only in GPose. The tour goes on once you're in.", TourStepKind.Gate)
        {
            NoSkip = true,
            Extra = true,
            Prepare = s.OpenMainWindow,
            Arm = () => s.IsGPosing,
            Waiting = "Waiting for GPose",
            Met = "In GPose",
        };

    private static TourStep OpenTimeline(TourSeams s) =>
        new(MainAnimations, "Open the Timeline", "Animations open in their own window.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Animations",
            Prepare = s.OpenMainWindow,
            SkipIf = s.TimelineOpen,
            Arm = () => s.TimelineOpen,
        };

    /// <summary>
    /// Picks a clip in the dock's loader. Only a pick made in the step passes it: the Timeline opens by itself on what the character
    /// plays, mostly an idle pose. Skip keeps the clip that's open.
    /// </summary>
    private static TourStep PickClip(TourSeams s, string title, string body) =>
        new(Loader, title, body, TourStepKind.YourTurn)
        {
            NoSkip = true,
            YourTurnLabel = "Click one in the list",
            Window = s.TimelineOpen,
            Prepare = () =>
            {
                s.ShowTimeline();
                s.ShowTimelineLoader();
            },
            SkipWhen = () => ClipReady(s),
            Arm = () =>
            {
                var before = s.TimelineClipPicks();
                return () => s.TimelineClipPicks() > before && ClipReady(s);
            },
            Lost = PickFirst(s, "Pick one in the Animations tab."),
        };

    private static bool ClipReady(TourSeams s) => s.TimelineClipOpen() && !s.TimelineKeptHolds() && !s.TimelineAsksDiscard();

    /// <summary>
    /// Save, then the save popup's Save to: both keep the save in a new mod under the tour's name every frame they show. The popup's
    /// step goes on only for a save that worked after it began and has ended.
    /// </summary>
    private static TourStep[] TimelineSaveSteps(TourSeams s, TimelineSaveRun save, string body) =>
    [
        new(FooterSave, "Save", body, TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Save",
            Window = s.TimelineOpen,
            Prepare = () =>
            {
                s.ShowTimeline();
                save.Keep();
            },
            Warning = save.Warning,
            Arm = () =>
            {
                save.Opened = false;
                return () =>
                {
                    save.Keep();
                    return save.Opened = s.TimelineSavePopupOpen();
                };
            },
            Lost = PickFirst(s),
        },
        new(SaveDestination, "New mod", "Your edit goes into a new mod. Press Save.", TourStepKind.Pointer)
        {
            InPopup = true,
            Window = s.TimelineOpen,
            Warning = save.Warning,
            // Save skipped: there is no popup to point into.
            SkipIf = () => !save.Opened,
            Arm = save.Watch,
            Lost = Lost("Press Save to open it again.", FooterSave),
        },
    ];

    /// <summary> What a Timeline tour's save steps keep: the new mod's name, made once a run, and whether the save went through. </summary>
    private sealed class TimelineSaveRun(TourSeams s, string title)
    {
        private string? name;

        public bool Saved { get; set; }

        /// <summary> The save popup opened in the Save step. </summary>
        public bool Opened { get; set; }

        public void Reset()
        {
            name = null;
            Saved = false;
            Opened = false;
        }

        /// <summary> Save to New mod, named after the tour unless the user typed a name of their own. </summary>
        public void Keep()
        {
            name ??= NewModName(title, s.Now());
            s.KeepTimelineSaveInNewMod(Prefill(s.TimelineModName(), s.TimelineOfferedModName(), name));
        }

        /// <summary> A check, kept in the new mod every frame, that passes once a save made after now worked and has ended. </summary>
        public Func<bool> Watch()
        {
            Keep();
            var before = s.TimelineLastSave();
            return () =>
            {
                Keep();
                if (!s.TimelineSavesToNewMod() || s.TimelineSaving() || s.TimelineLastSave() is not { } saved || saved == before)
                    return false;
                Saved = true;
                return true;
            };
        }

        /// <summary> The bubble's line when Save to isn't New mod. </summary>
        public string? Warning() => s.TimelineSavesToNewMod() ? null : "Choose New mod.";
    }
}
