using System.Reflection;

namespace InstantEdit.Ui.Tours;

/// <summary> The names of the controls tours point at; each is marked where the control is drawn. </summary>
internal static class TourTargetIds
{
    // The main window's header, tabs and toolbar.
    public const string MainHeaderTours = "main.header.tours";
    public const string MainTabOnScreen = "main.tab.onscreen";
    public const string MainTabModBrowser = "main.tab.modbrowser";
    public const string MainTabGameFiles = "main.tab.gamefiles";
    public const string MainTabHistory = "main.tab.history";
    public const string MainTabQuick = "main.tab.quick";
    public const string MainAnimations = "main.animations";
    public const string MainPhysics = "main.physics";
    public const string MainDotPenumbra = "main.dot.penumbra";
    public const string MainDotBlender = "main.dot.blender";
    /// <summary> The Penumbra and Blender dots together. </summary>
    public const string MainDots = "main.dots";

    // On Screen.
    public const string OnScreenChips = "onscreen.chips";
    public const string OnScreenVanilla = "onscreen.vanilla";
    public const string OnScreenSourceColumn = "onscreen.col.source";
    /// <summary> The list of files, as much as shows. </summary>
    public const string OnScreenList = "onscreen.list";
    /// <summary> The ⋯ button of the first texture row of your character that Edit here can open. </summary>
    public const string OnScreenRowMore = "onscreen.row.more";
    public const string OnScreenEditHere = "onscreen.menu.edit-here";
    /// <summary>
    /// The ⋯, pencil and palette of the texture, model and material rows the tours that edit start from: one of each, on your
    /// character's best shown gear (<see cref="TourPicks"/>), modded or Game data.
    /// </summary>
    public const string OnScreenRowMorePick = "onscreen.row.more.pick";
    public const string OnScreenRowPencilPick = "onscreen.row.pencil.pick";
    public const string OnScreenRowPalettePick = "onscreen.row.palette.pick";
    /// <summary> The Source of the row of the model last sent to Blender. </summary>
    public const string OnScreenRowSource = "onscreen.row.source";

    // The Texture Editor, and the main window's "New texture mod" dialog it opens with.
    public const string TexNewModName = "tex.newmod.name";
    public const string TexViewRow = "tex.view.row";
    public const string TexViewBefore = "tex.view.before";
    public const string TexToolBrush = "tex.tool.brush";
    public const string TexCanvas = "tex.canvas";
    public const string TexAdjustmentAdd = "tex.adj.add";
    public const string TexUndo = "tex.footer.undo";
    public const string TexSave = "tex.footer.save";
    public const string TexRevert = "tex.footer.revert";

    // The material window the last material opened in.
    public const string MatShader = "mat.shader";
    /// <summary> The Values tab, on a material that also has colour rows. </summary>
    public const string MatValuesTab = "mat.tab.values";
    /// <summary> The first colour shown on Values, else its first slider, else its first other field. </summary>
    public const string MatFirstValue = "mat.value.first";
    /// <summary> The Colour rows tab, and the Base colour of the first row the index texture uses there. </summary>
    public const string MatRowsTab = "mat.tab.rows";
    public const string MatRowBaseColour = "mat.row.base";
    public const string MatPresets = "mat.presets.btn";
    public const string MatSave = "mat.save";
    public const string MatNewModName = "mat.newmod.name";
    public const string MatMenu = "mat.menu";

    // The Timeline window. The clip band, the lanes and "+ Add layer" are painted on its canvas.
    /// <summary> The dock's animations: their search, group and list together. </summary>
    public const string Loader = "loader";
    public const string BandClip = "band.clip";
    /// <summary> The ruler over the clip band, where a click moves the playhead. </summary>
    public const string Ruler = "ruler";
    public const string MenuCutHere = "menu.cutHere";
    /// <summary> Remove from here to the end, in the clip band's menu. </summary>
    public const string MenuRemoveToEnd = "menu.removeToEnd";
    public const string HeaderLive = "header.live";
    /// <summary> The play bar's Play/Pause button. </summary>
    public const string ToolbarPlay = "toolbar.play";
    public const string LaneSounds = "lane.sounds";
    /// <summary> The list of the sound picker the Sounds lane opens. </summary>
    public const string PickerList = "picker.list";
    public const string HeaderPreview = "header.preview";
    public const string LaneAddLayer = "lane.addLayer";
    /// <summary> The layers' rows above "+ Add layer", as much as shows. </summary>
    public const string LaneLayers = "lane.layers";
    /// <summary> Offset layer in the add-layer menu. </summary>
    public const string MenuOffsetLayer = "menu.offsetLayer";
    // The add-layer menu's other entries on a body clip.
    public const string MenuLayerPose = "menu.layer.pose";
    public const string MenuLayerLookAt = "menu.layer.lookAt";
    public const string MenuLayerHandShape = "menu.layer.handShape";
    public const string MenuLayerPin = "menu.layer.pin";
    public const string MenuLayerBalance = "menu.layer.balance";
    public const string MenuLayerMotionKeys = "menu.layer.motionKeys";
    public const string MenuLayerAmplitude = "menu.layer.amplitude";
    public const string MenuLayerSmooth = "menu.layer.smooth";
    public const string MenuLayerSwing = "menu.layer.swing";
    public const string MenuLayerNoise = "menu.layer.noise";
    public const string MenuLayerJiggle = "menu.layer.jiggle";
    public const string MenuLayerTail = "menu.layer.tail";
    public const string MenuLayerRepeat = "menu.layer.repeat";
    public const string MenuLayerIdle = "menu.layer.idle";
    public const string MenuLayerCopyMotion = "menu.layer.copyMotion";
    public const string MenuLayerSymmetry = "menu.layer.symmetry";
    public const string MenuLayerLink = "menu.layer.link";
    public const string MenuLayerPenetration = "menu.layer.penetration";
    public const string MenuLayerImpact = "menu.layer.impact";
    public const string MenuLayerFix = "menu.layer.fix";
    public const string LayerPanelPoseInBones = "layerPanel.poseInBones";
    /// <summary> The selected layer's on tick, and its strength slider (Movement on an amplitude layer). </summary>
    public const string LayerPanelOn = "layerPanel.on";
    public const string LayerPanelAmount = "layerPanel.amount";
    /// <summary> A look-at layer's Looks at choice for your own bones, and its Bone list. </summary>
    public const string LayerPanelLookYou = "layerPanel.look.you";
    public const string LayerPanelLookBone = "layerPanel.look.bone";
    public const string FooterSave = "footer.save";
    /// <summary> Save to and the new mod's name, in the save popup. </summary>
    public const string SaveDestination = "save.destination";
    public const string FooterUndo = "footer.undo";
    /// <summary> The clip band's first part that shows (the whole clip while uncut), its first join, and the loop badge at its end. </summary>
    public const string BandPart = "band.part";
    public const string BandJoin = "band.join";
    public const string BandSeam = "band.seam";
    /// <summary> Edit motion keys, in the clip band's menu. </summary>
    public const string MenuMotionKeys = "menu.motionKeys";
    // The panel of a part of the clip band, then of a join.
    public const string CutPlaysOver = "cut.playsOver";
    public const string CutNormalSpeed = "cut.normalSpeed";
    public const string CutRemoveFrames = "cut.removeFrames";
    public const string CutRepeatFrames = "cut.repeatFrames";
    public const string CutReplaceBlend = "cut.replaceBlend";
    public const string CutBlend = "cut.blend";
    public const string CutPlacement = "cut.placement";
    /// <summary> The frame and time in the header, and the seconds in the popup they open. </summary>
    public const string HeaderTime = "header.time";
    public const string LengthSeconds = "length.seconds";
    /// <summary> Undo and Redo together. </summary>
    public const string ToolbarHistory = "toolbar.history";
    public const string ToolbarSpeed = "toolbar.speed";
    public const string ToolbarCurves = "toolbar.curves";
    public const string LaneExpressions = "lane.expressions";
    public const string LaneLipSync = "lane.lipSync";
    public const string LaneEffects = "lane.effects";
    public const string LaneProps = "lane.props";
    // The panel of a selected event, and a sound's Plays.
    public const string EventStart = "event.start";
    public const string EventToPlayhead = "event.toPlayhead";
    public const string EventDuplicate = "event.duplicate";
    public const string EventSoundPlays = "event.sound.plays";
    // The entries of Fix layer's own list on a body clip.
    public const string MenuFixMatch = "menu.fix.match";
    public const string MenuFixClose = "menu.fix.close";
    public const string MenuFixJitter = "menu.fix.jitter";
    public const string MenuFixRoot = "menu.fix.root";
    public const string MenuFixJoints = "menu.fix.joints";
    public const string MenuFixClipping = "menu.fix.clipping";
    // The dock's actors: the + button and New preset in its popup, the rows, and Save state with Load state.
    public const string ActorAdd = "actor.add";
    public const string ActorPresets = "actor.presets";
    public const string ActorRows = "actor.rows";
    public const string ActorState = "actor.state";
    public const string FooterSkeleton = "footer.skeleton";
    /// <summary> All races, in the save popup. </summary>
    public const string SaveAllRaces = "save.allRaces";

    // The Bones window.
    /// <summary> The Map page's tab. </summary>
    public const string BonesPageMap = "bones.page.map";
    public const string BonesMap = "bones.map";
    public const string BonesBall = "bones.ball";
    public const string BonesStrip = "bones.strip";
    public const string BonesCopyPose = "bones.copyPose";
    public const string BonesPageAll = "bones.page.all";
    public const string BonesPageKept = "bones.page.kept";
    public const string BonesSelect = "bones.select";
    public const string BonesView = "bones.view";
    public const string BonesSavePose = "bones.savePose";
    public const string BonesKeyButton = "bones.key";
    public const string BonesDeleteKey = "bones.deleteKey";
    public const string BonesReset = "bones.reset";
    public const string BonesPasteMirrored = "bones.pasteMirrored";
    public const string BonesMirror = "bones.mirror";
    /// <summary> The row that makes a key from the ones around it: Tween, Push / pull or Relax. </summary>
    public const string BonesBreakdown = "bones.breakdown";

    // The Mod Browser's build tile, and the build window. Only the draft's window marks these, never a mod's own window.
    public const string LibBuildTile = "lib.tile.build";
    public const string BuildLeft = "build.left";
    public const string BuildCanvas = "build.canvas";
    public const string BuildInspector = "build.inspector";
    public const string BuildAddFromGame = "build.left.addfromgame";
    /// <summary> The first item tile Add from game shows. </summary>
    public const string BuildBrowseTile = "build.browse.tile";
    /// <summary> Start over, which empties the draft. </summary>
    public const string BuildStartOver = "build.startOver";
    public const string BuildName = "build.overview.name";
    /// <summary> Build mod, or the progress bar in its place while a build runs. </summary>
    public const string BuildButton = "build.status.buildbtn";

    // The Tour buttons in the headers of the windows that have a tour.
    public const string TimelineHeaderTour = "timeline.header.tour";
    public const string BonesHeaderTour = "bones.header.tour";
    public const string TextureHeaderTour = "texture.header.tour";
    public const string MaterialHeaderTour = "material.header.tour";
    public const string BuildHeaderTour = "build.header.tour";
    public const string PhysicsHeaderTour = "physics.header.tour";

    // Quick Actions.
    /// <summary> The automatic cards together, and the one-time cards. </summary>
    public const string QuickGroupAuto = "quick.group.auto";
    public const string QuickGroupOnce = "quick.group.once";
    /// <summary> The bin of the first card shown. </summary>
    public const string QuickCardTrash = "quick.card.trash";
    /// <summary> The + button that brings removed cards back. </summary>
    public const string QuickAdd = "quick.add";

    // History.
    /// <summary> The History section, header to last row, as much as shows. </summary>
    public const string HistoryListArea = "history.list";
    /// <summary> The first save that can be undone, and its Undo button. </summary>
    public const string HistoryFirstRow = "history.row";
    public const string HistoryRowUndo = "history.row.undo";
    /// <summary> The open texture sessions above the History section. </summary>
    public const string HistorySessions = "history.sessions";

    // The physics editor.
    public const string PhysicsRefresh = "physics.refresh";
    /// <summary> The strip of files, and its Body and Hair tabs. </summary>
    public const string PhysicsFiles = "physics.files";
    public const string PhysicsFileBody = "physics.file.body";
    public const string PhysicsFileHair = "physics.file.hair";
    /// <summary> Simple and Advanced together. </summary>
    public const string PhysicsMode = "physics.mode";
    /// <summary> Simple mode: its part buttons together, a slider's row each, the ball with its buttons, and Reset. </summary>
    public const string PhysicsSimpleParts = "physics.simple.parts";
    public const string PhysicsSimpleSag = "physics.simple.sag";
    public const string PhysicsSimpleBounce = "physics.simple.bounce";
    public const string PhysicsSimpleWobble = "physics.simple.wobble";
    public const string PhysicsSimpleRange = "physics.simple.range";
    public const string PhysicsSimpleBall = "physics.simple.ball";
    public const string PhysicsSimpleReset = "physics.simple.reset";
    /// <summary> Where the open file comes from. </summary>
    public const string PhysicsSource = "physics.source";
    public const string PhysicsFit = "physics.fit";
    public const string PhysicsFitApply = "physics.fit.apply";
    public const string PhysicsOverlayButton = "physics.overlay";
    public const string PhysicsWalk = "physics.walk";
    /// <summary> Undo and Redo together. </summary>
    public const string PhysicsHistory = "physics.history";
    /// <summary> The list of areas, as much as shows, and its first area that isn't picked. </summary>
    public const string PhysicsAreas = "physics.areas";
    public const string PhysicsArea = "physics.area";
    public const string PhysicsAddArea = "physics.area.add";
    /// <summary> The arrow of the first area that has chains, and the first chain that shows. </summary>
    public const string PhysicsExpand = "physics.area.expand";
    public const string PhysicsChain = "physics.chain";
    /// <summary> The first collision shape in the list, and + New. </summary>
    public const string PhysicsShape = "physics.shape";
    public const string PhysicsNewShape = "physics.shape.new";
    // What is picked, over its tabs: the area in the path to it, what a change reaches, Mirror L/R and a point's arrows.
    public const string PhysicsBreadcrumb = "physics.path.area";
    public const string PhysicsAffects = "physics.affects";
    public const string PhysicsMirror = "physics.mirror";
    public const string PhysicsPointStep = "physics.point.step";
    // The tabs of an area or a chain, then of a point.
    public const string PhysicsTabMotion = "physics.tab.motion";
    public const string PhysicsTabCollisions = "physics.tab.collisions";
    public const string PhysicsTabPoints = "physics.tab.points";
    public const string PhysicsTabArea = "physics.tab.area";
    public const string PhysicsTabPointSettings = "physics.point.tab.settings";
    public const string PhysicsTabPointCollisions = "physics.point.tab.collisions";
    public const string PhysicsTabPointLinks = "physics.point.tab.links";
    // The sliders of a chain, by their labels.
    public const string PhysicsKnobWeight = "physics.knob.weight";
    public const string PhysicsKnobSettle = "physics.knob.settle";
    public const string PhysicsKnobFollow = "physics.knob.follow";
    public const string PhysicsKnobSpeed = "physics.knob.speed";
    public const string PhysicsKnobSwing = "physics.knob.swing";
    public const string PhysicsKnobSize = "physics.knob.size";
    public const string PhysicsKnobSlide = "physics.knob.slide";
    public const string PhysicsKnobBounce = "physics.knob.bounce";
    public const string PhysicsKnobPush = "physics.knob.push";
    public const string PhysicsPointShape = "physics.pointShape";
    /// <summary> The first shape under Collides with, and the first choice of a side there. </summary>
    public const string PhysicsCollides = "physics.collides";
    public const string PhysicsCollideType = "physics.collides.type";
    /// <summary> The Points tab's first point after the root. </summary>
    public const string PhysicsPointRow = "physics.point.row";
    public const string PhysicsAddTie = "physics.tie.add";
    // The Area settings tab.
    public const string PhysicsGroup = "physics.group";
    public const string PhysicsGravity = "physics.gravity";
    public const string PhysicsWind = "physics.wind";
    public const string PhysicsPasses = "physics.passes";
    // A collision shape's settings.
    public const string PhysicsRadius = "physics.shape.radius";
    public const string PhysicsBumping = "physics.shape.bumping";
    public const string PhysicsPreview = "physics.preview";
    public const string PhysicsAuto = "physics.auto";
    public const string PhysicsSave = "physics.save";
    /// <summary> The new mod's name, in the save popup. </summary>
    public const string PhysicsSaveName = "physics.save.name";

    /// <summary> The main window's first tab strip, by segment. </summary>
    public static readonly string[] MainTabs = [MainTabOnScreen, MainTabModBrowser, MainTabGameFiles, MainTabHistory];

    /// <summary> The add-layer menu's entries on a body clip, in the menu's order (Add key at the playhead left out: it shows only at times). </summary>
    public static readonly string[] LayerMenu =
    [
        MenuLayerPose, MenuOffsetLayer, MenuLayerLookAt, MenuLayerHandShape, MenuLayerPin, MenuLayerBalance, MenuLayerMotionKeys,
        MenuLayerAmplitude, MenuLayerSmooth, MenuLayerSwing, MenuLayerNoise, MenuLayerJiggle, MenuLayerTail, MenuLayerRepeat, MenuLayerIdle,
        MenuLayerCopyMotion, MenuLayerSymmetry, MenuLayerLink, MenuLayerPenetration, MenuLayerImpact, MenuLayerFix,
    ];

    /// <summary> Fix layer's own list on a body clip, in its order. </summary>
    public static readonly string[] FixMenu = [MenuFixMatch, MenuFixClose, MenuFixJitter, MenuFixRoot, MenuFixJoints, MenuFixClipping];

    /// <summary> Every id above. </summary>
    public static readonly IReadOnlySet<string> All = typeof(TourTargetIds)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral && field.FieldType == typeof(string))
        .Select(field => (string)field.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);
}
