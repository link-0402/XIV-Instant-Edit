using InstantEdit.Ui.Main;
using PhysicsFocusKind = InstantEdit.Services.Physics.PhysicsFocusKind;
using PhysicsLook = InstantEdit.Services.Physics.PhysicsLook;
using static InstantEdit.Ui.Tours.TourTargetIds;

namespace InstantEdit.Ui.Tours;

internal static partial class TourCatalog
{
    public const string PhysicsSimpleKey = "physics-simple";
    public const string PhysicsKey = "physics";
    public const string PhysicsFitKey = "physics-fit";
    public const string PhysicsPointsKey = "physics-points";
    private const string PhysicsSimpleTitle = "Physics in Simple mode";
    private const string PhysicsTitle = "Physics in Advanced mode";
    private const string PhysicsOldTitle = "Your first physics edit";
    private const string PhysicsFitTitle = "Fit and collisions";
    private const string PhysicsPointsTitle = "Chains, points and links";

    // The physics editor's tabs, as TourSeams.PhysicsTab counts them. The first three are an area's and a chain's.
    private const int CollisionsTab = 1;
    private const int PointsTab = 2;
    private const int AreaSettingsTab = 3;
    private const int LinksTab = 2;

    /// <summary>
    /// The physics editor in Simple: a body part picked, its four sliders and one dragged, the ball that shows it, then tried and saved as
    /// the Advanced tour does. A body without a part Simple can set ends it at the mode's step, which says so.
    /// </summary>
    private static TourDefinition PhysicsSimple(TourSeams seams)
    {
        var s = seams with { ShowPhysics = seams.ShowPhysicsSimple };
        var save = new PhysicsSaveRun(s, PhysicsSimpleTitle);
        var gone = PhysicsGone(s);
        var open = new TourLost("Click Simple.", PhysicsMode);
        TourLost? Closed() => s.PhysicsBodyOpen() ? open : gone();
        bool NoParts() => s.PhysicsBodyOpen() && s.PhysicsSimpleParts() == 0;
        TourStep[] simple =
        [
            new(PhysicsSimpleParts, "Body parts", "One button for each part you can change. Left and right change together.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click another part",
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                SkipIf = () => s.PhysicsBodyOpen() && s.PhysicsSimpleParts() < 2,
                Arm = () =>
                {
                    var before = s.PhysicsSimplePart();
                    return () => s.PhysicsSimplePart() != before;
                },
                Lost = Closed,
            },
            PhysicsNote(s, PhysicsSimpleSag, "Sag", "How far it hangs while you stand still.", Closed) with
            {
                // Thighs have no Sag.
                SkipIf = () => s.PhysicsBodyOpen() && s.PhysicsLookMoves(PhysicsLook.Sag) is null,
            },
            new(PhysicsSimpleBounce, "Bounce", "How much it swings while you walk and run.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Drag Bounce",
                Clear = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Warning = () => s.PhysicsLookMoves(PhysicsLook.Bounce) == false ? "Bounce can't move on this part. Pick another part, or skip this." : null,
                Linger = true,
                Arm = () => PhysicsChanged(s),
                Lost = Closed,
            },
            PhysicsNote(s, PhysicsSimpleBall, "The ball", "Press Walk or Run to see how the part moves. The outline is how you opened it.", Closed),
            PhysicsNote(s, PhysicsSimpleWobble, "Wobble", "How long it swings on after you stop. A slider can't go where it's red: hover there to see why.", Closed),
            PhysicsNote(s, PhysicsSimpleRange, "Range", "How far it can swing at all.", Closed),
            PhysicsNote(s, PhysicsSimpleReset, "Reset", "Puts this part back to how you opened it.", Closed),
            .. PhysicsTry(s),
            .. PhysicsFinish(s, save),
        ];
        TourStep[] steps =
        [
            .. PhysicsOpening(s, "This tour changes how your body moves.",
                "This tour uses Simple: four sliders for how a part looks. Advanced has every setting, and its own tours.",
                () => NoParts() ? "Simple has nothing to set on this body. Take the Advanced tour." : null, files: true),
            .. simple.Select(step => step with { SkipIf = () => NoParts() || step.SkipIf?.Invoke() == true }),
        ];
        return new(PhysicsSimpleKey, PhysicsSimpleTitle, TourIcon.Wave, 3, TourNeeds.None, steps)
        {
            Group = PhysicsGroupName,
            Started = save.Reset,
            ResumeAt = PhysicsResume(s, steps),
        };
    }

    /// <summary>
    /// The physics editor in Advanced: the body's file opened, an area picked, what its settings do and one changed, seen in the preview and
    /// on a walk, then saved as a mod of its own under the tour's name.
    /// </summary>
    private static TourDefinition Physics(TourSeams s)
    {
        var save = new PhysicsSaveRun(s, PhysicsTitle);
        var motion = AreaTabLost(s, PhysicsTabMotion, "Open Motion.");
        TourStep[] steps =
        [
            .. PhysicsOpening(s, "This tour changes how your body moves.", "This tour uses Advanced, which has every setting."),
            PhysicsNote(s, PhysicsAreas, "Areas", "Each area is a part that moves, such as the chest."),
            new(PhysicsArea, "Pick an area", "Click another area. Its settings show on the right.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click an area",
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                SkipIf = () => s.PhysicsBodyOpen() && s.PhysicsAreas() < 2,
                Arm = () =>
                {
                    var before = s.PhysicsFocus();
                    return () => s.PhysicsFocus() is { Kind: PhysicsFocusKind.Area } now && now != before;
                },
                Lost = PhysicsGone(s),
            },
            PhysicsNote(s, PhysicsOverlayButton, "Overlay", "Draws what you picked on your character. Click it to choose what shows.") with { Clear = true },
            PhysicsNote(s, PhysicsAffects, "What changes", "This line says what your next change reaches.", AreaLost(s)),
            PhysicsNote(s, PhysicsMirror, "Mirror L/R", "Ticked, a change on one side goes to the other side too.", AreaLost(s)) with
            {
                SkipIf = () => !s.PhysicsCanMirror(),
            },
            PhysicsNote(s, PhysicsKnobWeight, "Weight", "How hard gravity pulls. More weight hangs lower.", motion),
            PhysicsNote(s, PhysicsKnobSettle, "Settle", "How fast the jiggle dies out. Higher stops sooner.", motion),
            PhysicsNote(s, PhysicsKnobSpeed, "Speed limit", "The fastest it can move, so a quick turn doesn't fling it.", motion),
            PhysicsNote(s, PhysicsKnobSwing, "Swing limit", "How far it can swing out from rest.", motion),
            new(PhysicsKnobFollow, "Follow pose", "How tightly it sticks to the animation. Lower jiggles more, higher is stiffer.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Drag Follow pose",
                Clear = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Linger = true,
                Arm = () => PhysicsChanged(s),
                Lost = motion,
            },
            .. PhysicsFinish(s, save),
        ];
        return new(PhysicsKey, PhysicsTitle, TourIcon.Sliders, 4, TourNeeds.None, steps)
        {
            Group = PhysicsGroupName,
            Started = save.Reset,
            ResumeAt = PhysicsResume(s, steps),
        };
    }

    /// <summary>
    /// What the body bumps into: Fit to my body, the Collisions tab's settings, a collision shape picked and resized, then the preview. It
    /// saves nothing.
    /// </summary>
    private static TourDefinition PhysicsFitting(TourSeams s)
    {
        var collisions = AreaTabLost(s, PhysicsTabCollisions, "Open Collisions.");
        var pickShape = Lost("Click a shape in this list.", PhysicsShape);
        // The ticks show only in a file that has shapes, and a side only beside a ticked one.
        var tick = new TourLost("Tick a shape here first.", PhysicsCollides);
        var makeShape = new TourLost("This file has no shapes yet. Make one here.", PhysicsNewShape);
        TourLost? NoSide() => !s.PhysicsBodyOpen() || s.PhysicsTab() != CollisionsTab || s.PhysicsFocus().Kind is not (PhysicsFocusKind.Area or PhysicsFocusKind.Chain)
            ? collisions()
            : s.Marked(PhysicsCollides) ? tick : makeShape;
        TourStep[] steps =
        [
            .. PhysicsOpening(s, "This tour uses the body's physics."),
            new(PhysicsFit, "Fit to my body", "Measures your body and fits the physics to it. Take your gear off first.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Press Fit to my body",
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Arm = () =>
                {
                    var before = s.PhysicsFits();
                    return () => s.PhysicsFits() > before;
                },
                Lost = PhysicsGone(s),
            },
            // While the fit's popup is open: it goes on once it closes, and at once when the body fits already.
            new(PhysicsFitApply, "Pick what to fit", "Untick what should stay as it is, then press Apply, or Cancel to change nothing.", TourStepKind.Pointer)
            {
                InPopup = true,
                Window = s.PhysicsEditorOpen,
                Arm = () => () => !s.PhysicsFitOpen(),
                Lost = Lost("Press Fit to my body again.", PhysicsFit),
            },
            PhysicsTabStep(s, PhysicsTabCollisions, "Collisions", "What the moving points bump into, so they don't sink into your body.", "Open Collisions",
                CollisionsTab, AreaLost(s), PhysicsFocusKind.Area, PhysicsFocusKind.Chain),
            PhysicsNote(s, PhysicsKnobSize, "Tip size", "The size of the ball at the tip that bumps into things.", collisions),
            PhysicsNote(s, PhysicsPointShape, "Point shape", "Balls bump only at the points. Capsules also bump along the lines between them.", collisions),
            PhysicsNote(s, PhysicsKnobSlide, "Slide", "How much it slows down while it slides along a shape.", collisions),
            PhysicsNote(s, PhysicsKnobBounce, "Bounce loss", "How much speed it loses when it hits a shape.", collisions),
            PhysicsNote(s, PhysicsKnobPush, "Push out", "How far it's pushed back out of a shape. 1 is all the way.", collisions),
            PhysicsNote(s, PhysicsCollides, "Collides with", "Tick the shapes it should bump into.", NoSide),
            PhysicsNote(s, PhysicsCollideType, "Which side", "Stay outside keeps it out of the shape. Stay inside holds it in.", NoSide),
            new(PhysicsShape, "Collision shapes", "Simple shapes stand in for your body, such as an arm or the chest. Click one.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click a shape",
                NoSkip = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Arm = () => () => s.PhysicsFocus().Kind == PhysicsFocusKind.Shape,
                Lost = () => makeShape,
            },
            new(PhysicsRadius, "Radius", "Makes the shape thicker or thinner. The overlay shows it on your character.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Drag Radius",
                Clear = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Linger = true,
                Arm = () => PhysicsChanged(s),
                Lost = pickShape,
            },
            PhysicsNote(s, PhysicsBumping, "Points that bump into it", "Everything that can hit this shape.", pickShape),
            PhysicsNote(s, PhysicsNewShape, "Make your own", "Adds a ball or a capsule on any bone."),
            PhysicsPreviewStep(s),
            PhysicsNote(s, PhysicsFileHair, "Hair", "Hair has physics of its own, and saves into the hair's mod. Fit to my body works there too."),
        ];
        return new(PhysicsFitKey, PhysicsFitTitle, TourIcon.Ruler, 4, TourNeeds.None, steps)
        {
            Group = PhysicsGroupName,
            ResumeAt = PhysicsResume(s, steps),
        };
    }

    /// <summary>
    /// What an area is made of: a chain, its points and their links, then the settings of the whole area. It changes nothing.
    /// </summary>
    private static TourDefinition PhysicsPoints(TourSeams s)
    {
        // A lone point of an area has no other to be tied to.
        var links = new TourLost("Open Links.", PhysicsTabPointLinks);
        var alone = new TourLost("This point has no other to tie to. Go on with Next.", PhysicsTabPointLinks);
        var point = AreaTabLost(s, PhysicsTabPoints, "Open Points and click a point.");
        var openPoints = AreaTabLost(s, PhysicsTabPoints, "Open Points.");
        var rootPicked = new TourLost("The root has no settings of its own. Click a chain, then a point below the root.", PhysicsChain);
        var settings = AreaTabLost(s, PhysicsTabArea, "Open Area settings.");
        TourStep[] steps =
        [
            .. PhysicsOpening(s, "This tour uses the body's physics."),
            new(PhysicsExpand, "Inside an area", "An area is made of chains of bones. This arrow shows or hides them.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the arrow",
                NoSkip = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Arm = () => () => s.PhysicsOpenAreas() > 0,
                Lost = PhysicsGone(s),
            },
            new(PhysicsChain, "A chain", "Click a chain to set it apart from the rest of its area.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click a chain",
                NoSkip = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Arm = () => () => s.PhysicsFocus().Kind == PhysicsFocusKind.Chain,
                Lost = Lost("Click the arrow to show the chains.", PhysicsExpand),
            },
            PhysicsTabStep(s, PhysicsTabPoints, "Points", "Every point along the chain, from its root to its tip.", "Open Points",
                PointsTab, AreaLost(s), PhysicsFocusKind.Area, PhysicsFocusKind.Chain),
            new(PhysicsPointRow, "One point", "Click a point below the root to edit it. With Mirror L/R on, the other side changes too.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click a point",
                NoSkip = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                // The root is placed by the animation and has no tabs.
                Arm = () => () => s.PhysicsFocus() is { Kind: PhysicsFocusKind.Point, Node: > 0 },
                Lost = () => s.PhysicsFocus().Kind == PhysicsFocusKind.Point ? rootPicked : openPoints(),
            },
            PhysicsNote(s, PhysicsTabPointSettings, "Settings", "Size, weight, follow pose, wind and swing limit for this point.", point),
            PhysicsNote(s, PhysicsTabPointCollisions, "Collisions", "What this point bumps into.", point),
            PhysicsTabStep(s, PhysicsTabPointLinks, "Links", "Springs and ties hold the point to something else.", "Open Links",
                LinksTab, point, PhysicsFocusKind.Point),
            PhysicsNote(s, PhysicsAddTie, "Add tie", "Ties two points together, so they move together.",
                () => s.PhysicsFocus().Kind != PhysicsFocusKind.Point ? point() : s.PhysicsTab() == LinksTab ? alone : links),
            PhysicsNote(s, PhysicsPointStep, "Along the chain", "These arrows go to the point before or after.", point),
            new(PhysicsBreadcrumb, "Back to the area", "This path shows where you are. Click the area's name.", TourStepKind.YourTurn)
            {
                YourTurnLabel = "Click the area's name",
                NoSkip = true,
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                // The path shows only for a chain or a point.
                SkipIf = () => s.PhysicsFocus().Kind == PhysicsFocusKind.Area,
                Arm = () => () => s.PhysicsFocus().Kind == PhysicsFocusKind.Area,
                Lost = AreaLost(s),
            },
            PhysicsTabStep(s, PhysicsTabArea, "Area settings", "What the whole area shares.", "Open Area settings",
                AreaSettingsTab, AreaLost(s), PhysicsFocusKind.Area),
            PhysicsNote(s, PhysicsGroup, "Turns off with", "Which gear stops this physics, such as a tight top.", settings),
            PhysicsNote(s, PhysicsGravity, "Gravity", "Which way the area is pulled, and how hard.", settings),
            PhysicsNote(s, PhysicsWind, "Wind direction", "A steady push, like a breeze. All zero is no wind.", settings),
            PhysicsNote(s, PhysicsPasses, "Solver passes", "More passes are steadier and cost a little speed.", settings),
            PhysicsNote(s, PhysicsAddArea, "Add an area", "Gives physics to bones that have none yet."),
        ];
        return new(PhysicsPointsKey, PhysicsPointsTitle, TourIcon.Link, 4, TourNeeds.None, steps)
        {
            Group = PhysicsGroupName,
            ResumeAt = PhysicsResume(s, steps),
        };
    }

    /// <summary>
    /// How the physics tours begin: Penumbra, the editor opened from the main window, the files it lists (<paramref name="files"/>, the first
    /// tour's) and the body's opened; then the mode the tour put it in (<see cref="TourSeams.ShowPhysics"/>), where it says so.
    /// </summary>
    private static TourStep[] PhysicsOpening(TourSeams s, string body,
        string? mode = null, Func<string?>? warning = null, bool files = false) =>
    [
        PenumbraGate(s, MainTab.OnScreen),
        new(MainPhysics, "Open the physics editor", "Physics makes hair and body parts sway and jiggle.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Physics",
            NoSkip = true,
            Prepare = s.OpenMainWindow,
            SkipIf = s.PhysicsEditorOpen,
            Arm = () => s.PhysicsEditorOpen,
        },
        .. files ? new TourStep[]
        {
            new(PhysicsFiles, "Your physics files", "Body, face, hair, headgear and top. Grey ones have no physics.")
            {
                Window = s.PhysicsEditorOpen,
                Prepare = s.ShowPhysics,
                Lost = Lost("Read your character with this button.", PhysicsRefresh),
            },
        } : [],
        new(PhysicsFileBody, "Body", body, TourStepKind.YourTurn)
        {
            YourTurnLabel = "Click Body",
            NoSkip = true,
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            // The window opens it by itself.
            Linger = true,
            Arm = () => s.PhysicsBodyOpen,
            Lost = Lost("Read your character with this button.", PhysicsRefresh),
        },
        .. mode is null ? [] : new[] { PhysicsNote(s, PhysicsMode, "Simple and Advanced", mode) with { Warning = warning } },
    ];

    /// <summary> The change seen in the preview and on a walk. The first tour alone explains these. </summary>
    private static TourStep[] PhysicsTry(TourSeams s) =>
    [
        PhysicsPreviewStep(s),
        PhysicsNote(s, PhysicsAuto, "Auto", "Previews by itself after every change."),
        new(PhysicsWalk, "See it move", "Your character walks in place. The buttons beside it run or stand still.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Walk in place",
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            Warning = () => s.IsGPosing() ? null : "Enter GPose to try this, or skip it.",
            Linger = true,
            Arm = () => s.PhysicsWalking,
            Lost = PhysicsGone(s),
        },
        PhysicsNote(s, PhysicsHistory, "Undo and redo", "Takes your changes back, one at a time."),
    ];

    /// <summary>
    /// How the Simple and the Advanced tour end: the change saved as a mod of its own under the tour's name. Only a save made after the
    /// step began counts.
    /// </summary>
    private static TourStep[] PhysicsFinish(TourSeams s, PhysicsSaveRun save) =>
    [
        new(PhysicsSave, "Save", "Keeps your physics as a mod of its own. The game's own file stays as it is.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Save",
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            // Hair saves only into its own mod, never into a new one.
            SkipIf = () => !s.PhysicsBodyOpen(),
            Arm = () =>
            {
                save.Opened = false;
                return () =>
                {
                    save.Keep();
                    return save.Opened = s.PhysicsSaveOpen();
                };
            },
            Lost = PhysicsGone(s),
        },
        // While the save popup is open; passed once a save made in the step landed.
        new(PhysicsSaveName, "New mod", "The tour named your new mod. Press Save.", TourStepKind.Pointer)
        {
            InPopup = true,
            Window = s.PhysicsEditorOpen,
            Warning = save.Warning,
            // As Save's step: with hair open its way back would lead to a save into the hair's own mod. Passed too when Save was skipped.
            SkipIf = () => !save.Opened || !s.PhysicsBodyOpen() && !s.PhysicsBusy(),
            Arm = () =>
            {
                save.Keep();
                var before = s.PhysicsSaves();
                return () =>
                {
                    save.Keep();
                    if (s.PhysicsSaves() <= before)
                        return false;
                    save.Saved = true;
                    return true;
                };
            },
            Lost = () => s.PhysicsBusy() ? save.Running : save.Again,
        },
        PhysicsNote(s, PhysicsSource, "Your new mod", "Your character uses it now. Turn it off in Penumbra to go back.") with
        {
            SkipIf = () => !save.Saved,
        },
    ];

    /// <summary> A physics tour going on with another file open goes back to the step that opens the body's. </summary>
    private static Func<int, int> PhysicsResume(TourSeams s, TourStep[] steps)
    {
        var body = Array.FindIndex(steps, step => step.Target == PhysicsFileBody);
        return index => index > body && !s.PhysicsBodyOpen() ? body : index;
    }

    /// <summary> A step that only explains a control of the physics editor. </summary>
    private static TourStep PhysicsNote(TourSeams s, string target, string title, string body, Func<TourLost?>? lost = null) =>
        new(target, title, body)
        {
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            Lost = lost ?? PhysicsGone(s),
        };

    /// <summary> A step that opens a tab of what is picked; <paramref name="kinds"/> are the picks that have it. </summary>
    private static TourStep PhysicsTabStep(TourSeams s, string target, string title, string body, string label, int tab, Func<TourLost?> lost,
        params PhysicsFocusKind[] kinds)
    {
        bool Open() => s.PhysicsTab() == tab && kinds.Contains(s.PhysicsFocus().Kind);
        return new(target, title, body, TourStepKind.YourTurn)
        {
            YourTurnLabel = label,
            NoSkip = true,
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            Arm = () => Open,
            Lost = lost,
        };
    }

    private static TourStep PhysicsPreviewStep(TourSeams s) =>
        new(PhysicsPreview, "Preview", "Each press shows your latest changes on your character. Your mods stay as they are.", TourStepKind.YourTurn)
        {
            YourTurnLabel = "Press Preview",
            Window = s.PhysicsEditorOpen,
            Prepare = s.ShowPhysics,
            Linger = true,
            Arm = () => s.PhysicsPreviewOn,
            Lost = PhysicsGone(s),
        };

    /// <summary> Passes once the open physics changed after now. </summary>
    private static Func<bool> PhysicsChanged(TourSeams s)
    {
        var before = s.PhysicsRevision();
        return () => s.PhysicsRevision() != before;
    }

    /// <summary> The way back while no physics file shows: the body's tab, or Refresh while the character wasn't read. </summary>
    private static Func<TourLost?> PhysicsGone(TourSeams s)
    {
        var body = new TourLost("Click Body to open its physics.", PhysicsFileBody);
        var refresh = new TourLost("Read your character with this button.", PhysicsRefresh);
        return () => s.Marked(PhysicsFileBody) ? body : refresh;
    }

    /// <summary> The way back to an area's settings: the list of areas. </summary>
    private static Func<TourLost?> AreaLost(TourSeams s)
    {
        var gone = PhysicsGone(s);
        var pick = new TourLost("Click an area in this list.", PhysicsAreas);
        return () => s.PhysicsBodyOpen() ? pick : gone();
    }

    /// <summary> The way back to a tab of an area or a chain: the tab, or first the list of areas while something else is picked. </summary>
    private static Func<TourLost?> AreaTabLost(TourSeams s, string tab, string text)
    {
        var area = AreaLost(s);
        var open = new TourLost(text, tab);
        return () => s.PhysicsBodyOpen() && s.PhysicsFocus().Kind is PhysicsFocusKind.Area or PhysicsFocusKind.Chain ? open : area();
    }

    /// <summary> What a physics tour's save keeps: the new mod's name, made once a run, and whether the save went through. </summary>
    private sealed class PhysicsSaveRun(TourSeams s, string title)
    {
        private string? name;

        /// <summary> The way back once the popup closed: while its save runs, and with none running. </summary>
        public readonly TourLost Running = new("Saving. This takes a moment.", PhysicsSave);
        public readonly TourLost Again = new("Press Save to open it again.", PhysicsSave);

        public bool Saved { get; set; }

        /// <summary> The save popup opened in the Save step. </summary>
        public bool Opened { get; set; }

        public void Reset()
        {
            name = null;
            Saved = false;
            Opened = false;
        }

        /// <summary> Save as its own mod, named after the tour as the popup opens; a name the user types there stays. </summary>
        public void Keep() => s.KeepPhysicsSaveInNewMod(name ??= NewModName(title, s.Now()));

        /// <summary> The bubble's line when the save would go into a mod that is there already. </summary>
        public string? Warning() => s.PhysicsSavesToNewMod() ? null : "Choose As its own mod.";
    }
}
