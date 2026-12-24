using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string BonesKey = "bones";
    private const string BonesTitle = "Pose with bones and keys";

    /// <summary>
    /// The Bones window: a bone turned on an offset layer at one frame and again at another, then every key and pose button, the lists of
    /// bones and the curves.
    /// </summary>
    private static TourDefinition Bones(TourSeams s)
    {
        var offsets = new ClipCount(s, s.TimelineOffsetLayers);
        var liveOff = LiveOff(s);
        // The Map tab always shows; the map itself only on its page.
        var pickBone = Lost("Open Map and pick a bone.", BonesPageMap);
        TourStep[] steps =
        [
            .. LiveOpening(s),
            .. OffsetLayerSteps(s, offsets, reuse: true),
            new(BonesStrip, "Keys over time", "This strip is the clip, with a diamond at each key. Click it somewhere else.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the strip",
                Window = s.BonesOpen,
                Prepare = s.ShowBones,
                Warning = liveOff,
                Arm = () =>
                {
                    var before = s.TimelinePlayhead();
                    return () => s.TimelinePlayhead() != before;
                },
                Lost = Lost("Select your layer in the Timeline.", LaneLayers),
            },
            TurnStep(s, "Turn it here too", "Drag the ball another way. The bone moves from one key to the next by itself."),
            BonesNote(s, BonesKeyButton, "Key", "Keys the bone as it is now, to hold it here.", pickBone),
            BonesNote(s, BonesDeleteKey, "Delete key", "Takes this bone's key away at the playhead.", pickBone),
            BonesNote(s, BonesReset, "Reset", "Keys no change here, so the clip's own motion shows.", pickBone),
            BonesNote(s, BonesCopyPose, "Copy pose", "Copies the bone to paste at another frame, or in another clip.", pickBone),
            BonesNote(s, BonesPasteMirrored, "Paste mirrored", "Pastes it onto the other side, such as from the left arm to the right.", pickBone),
            BonesNote(s, BonesMirror, "Mirror", "Copies all the bone's keys to the other side at once.", pickBone),
            BonesNote(s, BonesBreakdown, "In between", "Tween makes a key between two others. Push / pull exaggerates it, Relax calms it.", pickBone),
            BonesNote(s, BonesPageAll, "All bones", "Every bone in a list you can search, fingers and hair too.", pickBone),
            BonesNote(s, BonesPageKept, "Kept", "The bones a save writes. Untick hair to leave it to physics.", pickBone),
            BonesNote(s, BonesSelect, "Select", "Picks a whole group of bones at once.", pickBone),
            BonesNote(s, BonesView, "View", "Shows bones on your character. Onion skins show the keys around you, Paths show where a bone goes.", pickBone),
            BonesNote(s, BonesSavePose, "Save pose", "Keeps this pose as a file to use in any clip.", pickBone),
            TimelineNote(s, ToolbarCurves, "Curves", "Draws the bone's turns as lines under the lanes. A steep line is a fast move.", PickFirst(s)),
        ];
        return new(BonesKey, BonesTitle, TourIcon.Bone, 5, TourNeeds.GPose, steps)
        {
            Group = AnimationGroup,
            Started = () =>
            {
                offsets.Reset();
            },
            ResumeAt = LiveResume(s, steps),
        };
    }

    /// <summary> A step that only explains a control of the Bones window. </summary>
    private static TourStep BonesNote(TourSeams s, string target, string title, string body, Func<TourLost?> lost) =>
        new(target, title, body)
        {
            Window = s.BonesOpen,
            Prepare = s.ShowBones,
            Lost = lost,
        };
}
