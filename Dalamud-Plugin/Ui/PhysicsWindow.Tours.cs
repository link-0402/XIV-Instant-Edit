using System.Numerics;
using Dalamud.Bindings.ImGui;
using InstantEdit.Services.Physics;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui;

/// <summary> What the guided tours read and do in the physics editor (<see cref="TourSeams"/>), and the marks its tabs and sliders share. </summary>
internal sealed partial class PhysicsWindow
{
    private static readonly Action<int, Vector2, Vector2> MarkAreaTab = MarkTabs(
        TourTargetIds.PhysicsTabMotion, TourTargetIds.PhysicsTabCollisions, TourTargetIds.PhysicsTabPoints, TourTargetIds.PhysicsTabArea);
    private static readonly Action<int, Vector2, Vector2> MarkPointTab = MarkTabs(
        TourTargetIds.PhysicsTabPointSettings, TourTargetIds.PhysicsTabPointCollisions, TourTargetIds.PhysicsTabPointLinks);

    // The frames the save popup and the fit's drew last.
    private int saveShownFrame = -10;
    private int fitShownFrame = -10;
    // Fits measured, and saves as a mod of their own that landed, so far.
    private int fitsDone;
    private int ownSaves;
    private bool canMirror;
    // The name a tour's save offers, kept only while its step asks for it.
    private string? tourSaveName;
    private long tourSaveUntil;

    private static Action<int, Vector2, Vector2> MarkTabs(params string[] ids) => (index, min, max) =>
    {
        if (index < ids.Length)
            TourTargets.MarkRect(ids[index], min, max);
    };

    /// <summary> Marks the slider just drawn for <paramref name="knob"/>. </summary>
    private static void MarkKnob(PhysicsKnob? knob)
    {
        var id = knob switch
        {
            PhysicsKnob.Weight => TourTargetIds.PhysicsKnobWeight,
            PhysicsKnob.Damping => TourTargetIds.PhysicsKnobSettle,
            PhysicsKnob.Follow => TourTargetIds.PhysicsKnobFollow,
            PhysicsKnob.MaxSpeed => TourTargetIds.PhysicsKnobSpeed,
            PhysicsKnob.Swing => TourTargetIds.PhysicsKnobSwing,
            PhysicsKnob.Size => TourTargetIds.PhysicsKnobSize,
            PhysicsKnob.Friction => TourTargetIds.PhysicsKnobSlide,
            PhysicsKnob.BumpDamping => TourTargetIds.PhysicsKnobBounce,
            PhysicsKnob.PushBack => TourTargetIds.PhysicsKnobPush,
            _ => null,
        };
        if (id != null)
            TourTargets.Mark(id);
    }

    /// <summary> Marks the row just drawn for one of Simple mode's sliders. </summary>
    private static void MarkLook(PhysicsLook look, Vector2 min, Vector2 max) => TourTargets.MarkRect(look switch
    {
        PhysicsLook.Sag => TourTargetIds.PhysicsSimpleSag,
        PhysicsLook.Bounce => TourTargetIds.PhysicsSimpleBounce,
        PhysicsLook.Wobble => TourTargetIds.PhysicsSimpleWobble,
        _ => TourTargetIds.PhysicsSimpleRange,
    }, min, max);

    /// <summary> Opens the window, or brings it to front with what it has open, in the mode the tour is about until it's next opened. </summary>
    internal void ShowForTour(bool inSimple = false)
    {
        if (!IsOpen)
            Open();
        tourSimple = inSimple;
        simple = inSimple;
        BringToFront();
    }

    /// <summary> It shows Simple, or will once its file is read. </summary>
    internal bool InSimple => document == null ? simple : SimpleShown;

    /// <summary> The parts of the open file that Simple can set. </summary>
    internal int SimpleParts => SimpleFits ? simpleModel.Parts.Count : 0;

    internal PhysicsPart? SimplePart => simpleModel.Part;

    /// <summary> The picked part's slider can move; null when the part has no such slider. </summary>
    internal bool? LookMoves(PhysicsLook look) => SimpleFits && simpleModel.Looks.Contains(look) ? simpleModel.Slide(look).Off == null : null;

    internal bool BodyOpen => document?.Slot == PhysicsSlot.Body;

    /// <summary> Something is read, measured, previewed or saved now. </summary>
    internal bool Working => Busy;

    internal PhysicsFocus Focused => focus;

    internal int AreaCount => document?.File.Simulators.Count ?? 0;

    /// <summary> Areas whose chains the outline shows. </summary>
    internal int OpenAreas => document == null ? 0 : expandedAreas.Count;

    /// <summary> The open tab of what is picked; -1 where it has none (a shape, a chain's root). </summary>
    internal int FocusTab => focus.Kind switch
    {
        PhysicsFocusKind.Area => areaTab,
        PhysicsFocusKind.Chain => chainTab,
        PhysicsFocusKind.Point when focus.Node > 0 => pointTab,
        _ => -1,
    };

    internal bool CanMirror => canMirror;

    /// <summary> Goes up with every change to the open physics. </summary>
    internal int DocumentRevision => document?.Revision ?? 0;

    internal bool PreviewShown => service.Preview.Active && !Busy;

    internal bool WalkingNow => Moving;

    internal int FitsDone => fitsDone;
    internal bool FitPopupShown => ImGui.GetFrameCount() - fitShownFrame <= 1;

    internal bool SavePopupShown => ImGui.GetFrameCount() - saveShownFrame <= 1;
    internal bool SavesToNewMod => !saveInto || intoFile is null;
    internal int OwnSaves => ownSaves;

    /// <summary> A guided tour's save: as its own mod, which the popup names <paramref name="name"/> as it opens. Hair has no save of its own. </summary>
    internal void KeepSaveInNewMod(string name)
    {
        if (document?.Slot != PhysicsSlot.Hair)
            saveInto = false;
        tourSaveName = name;
        tourSaveUntil = Environment.TickCount64 + 500;
    }

    private string? TourSaveName => Environment.TickCount64 < tourSaveUntil ? tourSaveName : null;
}
