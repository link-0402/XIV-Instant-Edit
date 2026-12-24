using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>Editor commands the widget maps its shortcuts to.</summary>
internal enum TimelineKey : byte
{
    Undo, Redo, Delete, Duplicate, Copy, Paste, SelectAll, Left, Right, Home, End, Escape, Fit, PlayPause,
    /// <summary>Cuts the motion at the playhead.</summary>
    Cut,
    /// <summary>Removes from the start of the part under the playhead to the playhead.</summary>
    RemoveBefore,
    /// <summary>Removes from the playhead to the end of the part under it.</summary>
    RemoveAfter,
    /// <summary>Turns the selected part into a blend, or back into its own motion (B).</summary>
    Blend,
    /// <summary>Starts scaling the picked keys' timing about the playhead with the mouse (S).</summary>
    ScaleTiming,
}

/// <summary>What on the clip band is selected: a part, a join or the loop seam.</summary>
internal enum TimelineCutTarget : byte { Part, Join, Seam }

/// <summary>A selected part or join of the cut motion by its index, or the loop seam.</summary>
internal readonly record struct TimelineCutSelection(TimelineCutTarget Target, int Index);

/// <summary>What the pointer is doing between a press and its release.</summary>
internal enum TimelineGesture : byte
{
    None,
    /// <summary>Pressed an event that does not move: selects on release, never edits.</summary>
    Select,
    Move,
    ResizeLeft,
    ResizeRight,
    Length,
    Scrub,
    /// <summary>Moves a bone layer with its keys.</summary>
    LayerMove,
    LayerLeft,
    LayerRight,
    LayerFadeIn,
    LayerFadeOut,
    /// <summary>Moves one key of a bone layer.</summary>
    LayerKey,
    /// <summary>Moves one bone's value out of a key of a bone layer, on that bone's row.</summary>
    BoneKey,
    /// <summary>Moves every picked key and bone value of a bone layer together.</summary>
    LayerKeys,
    /// <summary>Picks a layer's keys and bone values inside a box drawn on its rows; never edits.</summary>
    KeyBox,
    /// <summary>Trims the start of a part of the cut motion.</summary>
    TrimLeft,
    /// <summary>Trims the end of a part of the cut motion.</summary>
    TrimRight,
    /// <summary>Sets a join's or the loop seam's blend length by its outer edge.</summary>
    BlendLength,
    /// <summary>Sets how long the loop seam's ease is, by its inner edge.</summary>
    EaseLength,
    /// <summary>Plays a part slower or faster by its end (Shift on a part's right edge).</summary>
    Stretch,
    /// <summary>Moves a part by its body: a blend fills the gap before it.</summary>
    PartMove,
    /// <summary>Scales the picked keys' timing about the playhead as the mouse moves, without a button held (S).</summary>
    ScaleKeys,
    /// <summary>Moves one weight point of a bone layer, its frame and value, or the one a press on its row just added.</summary>
    WeightPoint,
    /// <summary>Moves one weight point of lips made from a sound, its frame and value, or the one a press on their bar just added.</summary>
    LipWeightPoint,
    /// <summary>Moves a bone layer up or down the stack by its name.</summary>
    LayerOrder,
    /// <summary>Cuts the start of a sound by its bar's left edge; the events playing it move so the rest stays in place.</summary>
    SoundCutStart,
    /// <summary>Cuts the end of a sound by its bar's right edge.</summary>
    SoundCutEnd,
    /// <summary>Moves one key of a mouth shapes layer by its chip.</summary>
    MouthKey,
    /// <summary>Marks the section that loops (Shift on the ruler); never edits.</summary>
    LoopNew,
    /// <summary>Moves the looped section's start; never edits.</summary>
    LoopStart,
    /// <summary>Moves the looped section's end; never edits.</summary>
    LoopEnd,
}

/// <summary>
/// All timeline interaction: selection, the playhead, the view, drags and shortcuts. It takes plain
/// values (a hit, modifier flags, the frame under the mouse), so every behaviour is testable
/// without ImGui; the widget only feeds input in and draws. No ImGui or Dalamud dependencies.
/// </summary>
internal sealed partial class TimelineEditor
{
    public const float DefaultMinPixelsPerFrame = .01f;
    public const float DefaultMaxPixelsPerFrame = 40f;

    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private TimelineLayout? layout;
    private Func<TimelineEvent, int>? visibleLength;
    private IReadOnlyDictionary<string, int>? motionFrames;
    // Static so copied events paste into another actor's timeline, as copied keys and layers do.
    private static ImmutableArray<TimelineEvent> clipboard = [];
    private static string? clipboardPack;
    // The imported files the copied events play, from the copying workspace's Imports: a paste adds those its workspace lacks.
    private static ImmutableArray<TimelineImport> clipboardImports = [];
    // The unsaved changes to the sounds the copied events play: a paste into another document brings those it can (PasteSounds).
    private static ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit> clipboardSounds = ImmutableDictionary<TimelineSoundKey, TimelineSoundEdit>.Empty;
    // The document as it was loaded: length changes follow and restore from it, and a copy keeps
    // naming the loaded entry it copies only while the same document is loaded.
    private TimelineDocument loaded;
    private static TimelineDocument? clipboardLoaded;
    private int playhead;
    private bool fitted;
    private double playFraction;

    private TimelineGesture gesture;
    private TimelineDocument? origin;
    private float pressFrame;
    private string? pressKey;
    private int playheadAtPress;
    // The looped section before the drag on it, which Escape goes back to.
    private ((int From, int To)? Span, bool On) sectionAtPress;
    private bool dragged;
    private bool collapseOnClick;
    private ImmutableArray<string> gestureKeys = [];
    private int[] anchors = [];
    private int[] targets = [];
    // The bone layer a layer gesture drags, and for a key drag the key's frame when it began and the bone a bone key drag moves.
    private string? gestureLayer;
    // The rows as they were when a layer's name was pressed, so its places stay put while the layer moves through them.
    private TimelineLayout? orderLayout;
    private int gestureKeyFrame;
    private string? gestureBone;
    // The picks a group key drag or a key box began with, the primary pick a plain click narrows to on release, and the
    // rows the box spans (from its pressed row to the last one under the pointer).
    private ImmutableArray<KeyPick> gesturePicks = [];
    // The Motion keys layer's plan when a drag or scale of its keys began, which every step retimes from; null for other layers.
    private MotionKeyPlan? gesturePlan;
    // The delta the running drag of its keys last retimed by, so a pointer that stays on one frame retimes nothing again.
    private int? gestureDelta;
    // The layer, picks and primary pick before a key box, which Escape goes back to.
    private (string? Layer, ImmutableArray<KeyPick> Picks, KeyPick? Primary) boxBefore = (null, [], null);
    private KeyPick? collapseToPick;
    private int boxRow;
    private int boxLastRow;
    private float boxFrame = float.NaN;
    // A trim's part or a blend drag's join (-1: the seam), and which way a blend edge lengthens it.
    private int gesturePart;
    private int gestureSide;
    // Layers whose bone rows the user hid (every other layer shows them), and the skeleton's bone order for
    // those rows; either changing rebuilds the layout.
    private readonly HashSet<string> folded = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, int>? boneOrder;
    // The Motion keys layer's plan a cut last took and its document (see CutKeys).
    private (TimelineDocument Doc, MotionKeyPlan Plan)? cutKeys;
    // The bones the motion moves, which the Motion keys layer lists as rows even without keys; changing them rebuilds the layout.
    private IReadOnlyList<string> markerBones = [];
    private int layoutStamp;
    private int builtStamp = -1;
    // The documents shown since the last change other than an amend (an edit, undo, redo or load): an amend from a finished read adds to them.
    private readonly List<TimelineDocument> sinceEdit = [];
    private bool amending;

    public TimelineEditor(TimelineDocument document, int capacity = TimelineHistory.DefaultCapacity) : this(new TimelineHistory(document, capacity))
    {
    }

    /// <summary>
    /// An editor on <paramref name="history"/>: a lens onto another editor's history (a bending prop's view, see
    /// <see cref="TimelineHistory(TimelineHistory, Func{TimelineDocument, TimelineDocument}, Func{TimelineDocument, TimelineDocument, TimelineDocument})"/>)
    /// edits that editor's document, with its own selection, view and playhead. It can't load another document (<see cref="Reset"/>),
    /// and it listens to that history until <see cref="Detach"/>.
    /// </summary>
    public TimelineEditor(TimelineHistory history)
    {
        History = history;
        History.Changed += OnDocumentChanged;
        sinceEdit.Add(history.Current);
        loaded = history.Current;
        View = new TimelineView(0, 1, 0);
    }

    /// <summary>Stops listening to its history: for an editor on another editor's history, once its view closes, as that history lives on.</summary>
    public void Detach() => History.Changed -= OnDocumentChanged;

    public TimelineHistory History { get; }
    public TimelineDocument Document => History.Current;
    public bool Dirty => History.Dirty;

    public TimelineView View { get; set; }

    /// <summary>The magnet: drags stick to nearby starts, ends, the length and the playhead. Alt turns it off per drag.</summary>
    public bool Snap { get; set; } = true;

    /// <summary>Whether changing the length moves and stretches the events with it.</summary>
    public bool ScaleEvents { get; set; }

    /// <summary>Whether a new length plays the motion again from its start (a shorter one cuts the end) instead of stretching it.</summary>
    public bool PlayOnLength { get; set; }

    /// <summary>
    /// The length can't change: an expression's timeline has no motion of its own to resample. The
    /// length handle then only scrubs, and <see cref="SetLength"/> does nothing.
    /// </summary>
    public bool FixedLength => Document.Expression && Document.Face == null;

    /// <summary>
    /// The length isn't this editor's to change: <see cref="FixedLength"/>, or a prop's view, which plays its owner's length. The
    /// length handle then only scrubs.
    /// </summary>
    public bool KeepsLength => FixedLength || Document.Prop != null;

    /// <summary>
    /// Whether the Motion band of a prop's view is the selection, which the side panel then shows: in a prop's view, whenever no
    /// layer is selected. Never on another document.
    /// </summary>
    public bool BandSelected => Document.Prop != null && SelectedLayerValue == null;

    public float MinPixelsPerFrame { get; set; } = DefaultMinPixelsPerFrame;
    public float MaxPixelsPerFrame { get; set; } = DefaultMaxPixelsPerFrame;

    /// <summary>How close, in pixels, the magnet pulls. The widget scales it with the UI.</summary>
    public float SnapTolerance { get; set; } = 8;

    /// <summary>The frame the running drag stuck to, for drawing a guide line.</summary>
    public int? SnapGuide { get; private set; }

    /// <summary>Why the last command did nothing, for a short message; null when it worked.</summary>
    public string? LastError { get; private set; }

    /// <summary>What the last add or face change did besides, such as switching expression sets; cleared by the next click or shortcut.</summary>
    public string? LastNotice { get; private set; }

    public bool Playing { get; set; }

    public TimelineGesture Gesture => gesture;

    /// <summary>A gesture is running and the pointer has moved since the press.</summary>
    public bool Dragging => gesture != TimelineGesture.None && dragged;

    /// <summary>The library a save copies faces from several sets into, as the notice names it.</summary>
    public Func<string> MixedLibraryName { get; set; } = () => FaceLibraryMod.AutoLibraryName;

    /// <summary>Extra frames an event visibly takes in its row (see <see cref="TimelineLayout.Build"/>). Set it once, not per frame.</summary>
    public Func<TimelineEvent, int>? VisibleLength
    {
        get => visibleLength;
        set
        {
            if (value == visibleLength)
                return;
            visibleLength = value;
            layout = null;
        }
    }

    /// <summary>
    /// Facial motions' own lengths in frames by motion name, from the player's face files (see
    /// <see cref="TimelineDocument.PlayedFrames"/>); null while unknown. Set a new instance when they change.
    /// </summary>
    public IReadOnlyDictionary<string, int>? MotionFrames
    {
        get => motionFrames;
        set
        {
            if (ReferenceEquals(value, motionFrames))
                return;
            motionFrames = value;
            layout = null;
        }
    }

    /// <summary>
    /// The face and lip motions the face always has loaded, by motion name: they need no expression
    /// library (see <see cref="TimelineEdits.FromPack"/>). Null while unknown, when every face counts.
    /// </summary>
    public IReadOnlySet<string>? ResidentMotions { get; set; }

    /// <summary>The face an expression's face session edits, by motion name (its face events' path); null for every other timeline.</summary>
    public string? FaceMotion { get; set; }

    /// <summary>
    /// Every expression library each face and lip motion is in, by motion name, so a face from another
    /// one can switch the timeline over (see <see cref="ChoosePack"/>). Null while unknown.
    /// </summary>
    public IReadOnlyDictionary<string, ImmutableArray<string>>? MotionPacks { get; set; }

    /// <summary>
    /// The skeleton's bone indices by name, so bone rows list parents first; null while unknown, when
    /// they go by name. Set a new instance when the skeleton changes.
    /// </summary>
    public IReadOnlyDictionary<string, int>? BoneOrder
    {
        get => boneOrder;
        set
        {
            if (ReferenceEquals(value, boneOrder))
                return;
            boneOrder = value;
            layoutStamp++;
        }
    }

    /// <summary>
    /// The motion's key markers found for exactly the current cuts, length and detail (see <see cref="KeyMarkers"/>); null
    /// while they are searched, after the search failed or when unknown.
    /// </summary>
    public MotionMarkerSet? Markers { get; set; }

    /// <summary>
    /// The markers to draw: <see cref="Markers"/>, or while newer ones are searched the last set found for the same
    /// decode, which may be for other cuts, length or detail. Only drawn.
    /// </summary>
    public MotionMarkerSet? ShownMarkers { get; set; }

    /// <summary>The frames each Natural joints and Fix clipping layer changed, by layer key, for the marks on its bar (see <see cref="NaturalMarkers"/>). Only drawn.</summary>
    public IReadOnlyDictionary<string, NaturalMarks>? JointMarks { get; set; }

    /// <summary>Whether <see cref="JointMarks"/> were found for the current document, not the last ones shown while a search runs.</summary>
    public bool JointMarksCurrent { get; set; }

    /// <summary>The bones with markers, for the Motion keys layer's rows. A copy is kept; a different sequence rebuilds the layout.</summary>
    public IReadOnlyList<string> MarkerBones
    {
        get => markerBones;
        set
        {
            if (markerBones.SequenceEqual(value, StringComparer.Ordinal))
                return;
            markerBones = [.. value];
            layoutStamp++;
        }
    }

    /// <summary>The layout of the current document, rebuilt only when the document instance, the folding or the bone order changes.</summary>
    public TimelineLayout Layout
    {
        get
        {
            if (layout is { } current && ReferenceEquals(current.Document, Document) && builtStamp == layoutStamp)
                return current;
            builtStamp = layoutStamp;
            var unfolded = Document.Motion.Select(layer => layer.Key).Where(key => !folded.Contains(key)).ToHashSet(StringComparer.Ordinal);
            return layout = TimelineLayout.Build(Document, visibleLength, motionFrames, unfolded, boneOrder, markerBones, WeightLips);
        }
    }

    /// <summary>Whether the layer with <paramref name="key"/> shows a row per bone under it.</summary>
    public bool IsUnfolded(string key) => !folded.Contains(key) && MotionEdits.Find(Document, key) != null;

    /// <summary>
    /// The layer whose row edits its weight: a click adds a point, a drag moves one, and its keys pause. One layer at a
    /// time; null for none. A view setting, never an undo step.
    /// </summary>
    public string? WeightLayer { get; private set; }

    /// <summary>Turns editing the weight of the layer <paramref name="key"/> on its row on or off; on moves it off any other layer.</summary>
    public void SetWeightEditing(string key, bool on)
    {
        SelectedWeightPoint = null;
        if (on && MotionEdits.Find(Document, key) is { } layer && MotionEdits.TakesWeights(layer))
        {
            WeightLayer = key;
            SetWeightLips(null);
        }
        else if (!on && WeightLayer == key)
            WeightLayer = null;
    }

    /// <summary>
    /// The lips made from a sound whose bar edits their weight (<see cref="LipWeights"/>): a click adds a point, a drag moves one, and the
    /// bar doesn't move. Their row is as tall as a layer's meanwhile. Never at the same time as <see cref="WeightLayer"/>; a view setting.
    /// </summary>
    public string? WeightLips { get; private set; }

    /// <summary>Turns editing the weight of the lips <paramref name="key"/> on their bar on or off; on stops editing any layer's.</summary>
    public void SetLipWeightEditing(string key, bool on)
    {
        SelectedWeightPoint = null;
        if (on && TimelineEdits.Find(Document, key) is { LipsOf: not null, Access: TimelineAccess.Editable })
        {
            WeightLayer = null;
            SetWeightLips(key);
        }
        else if (!on && WeightLips == key)
            SetWeightLips(null);
    }

    // The lips' row is taller while edited, so a change rebuilds the layout.
    private void SetWeightLips(string? key)
    {
        if (WeightLips == key)
            return;
        WeightLips = key;
        layoutStamp++;
    }

    /// <summary>The row of <see cref="WeightLayer"/> or <see cref="WeightLips"/>, whose height a weight drag reads; null when none is edited.</summary>
    public int? WeightRow => WeightLips != null && Layout.IndexOf(WeightLips) is var lips and >= 0 ? Layout.RowOf(lips)
        : MotionEdits.IndexOf(Document, WeightLayer) is var index and >= 0 ? Layout.LayerRow(index) : null;

    /// <summary>Shows every layer's bone rows again and stops editing a weight, for another clip whose layers only share the keys.</summary>
    public void UnfoldAll()
    {
        SelectedWeightPoint = null;
        WeightLayer = null;
        SetWeightLips(null);
        if (folded.Count == 0)
            return;
        folded.Clear();
        layoutStamp++;
    }

    /// <summary>Shows or hides a layer's bone rows. A view setting: never an undo step.</summary>
    public void SetUnfolded(string key, bool show)
    {
        if (show ? folded.Remove(key) : folded.Add(key))
            layoutStamp++;
    }

    public IReadOnlySet<string> Selected => selected;

    /// <summary>The event the properties panel shows and shift-ranges start from.</summary>
    public string? Primary { get; private set; }

    /// <summary>
    /// The selected bone layer, which the properties panel shows. Selecting a layer clears the event
    /// selection and the other way round.
    /// </summary>
    public string? SelectedLayer { get; private set; }

    /// <summary>The frame of the selected layer's selected key, or null.</summary>
    public int? SelectedKey { get; private set; }

    /// <summary>
    /// The bone whose value in the selected key was chosen on its own row, or null when the whole key
    /// was: deleting and nudging then act on that bone alone.
    /// </summary>
    public string? SelectedBone { get; private set; }

    /// <summary>The frame of the selected mouth shapes layer's selected key, or null. One at a time; it never joins the key picks.</summary>
    public int? SelectedMouthKey { get; private set; }

    /// <summary>
    /// The frame of the weight point last pressed or added on <see cref="WeightLayer"/> or <see cref="WeightLips"/> (from the lips' start),
    /// which Delete deletes; null when none is.
    /// </summary>
    public int? SelectedWeightPoint { get; private set; }

    private readonly HashSet<KeyPick> keyPicks = [];

    /// <summary>
    /// Every picked key and bone value of the selected layer, the selected key among them: Ctrl+click adds one, Shift+click
    /// a row's range, a box on the layer's rows those inside. They move, spread, delete and copy together.
    /// </summary>
    public IReadOnlySet<KeyPick> SelectedKeys => keyPicks;

    // PickedKeys for the document and Motion keys plan it was built on; cleared wherever keyPicks changes.
    private (TimelineDocument Doc, MotionKeyPlan? Plan, ImmutableArray<KeyPick> Picks, HashSet<int> Frames)? picked;

    /// <summary>
    /// <see cref="SelectedKeys"/> still in the selected layer, by frame then bone (see <see cref="PicksOf"/>), and their
    /// frames: built once per change of the picks, the document or the Motion keys plan, as the canvas and the panel draw them every frame.
    /// </summary>
    public (ImmutableArray<KeyPick> Picks, IReadOnlySet<int> Frames) PickedKeys
    {
        get
        {
            var plan = KeyPlan;
            if (picked is not { } cache || !ReferenceEquals(cache.Doc, Document) || !ReferenceEquals(cache.Plan, plan))
            {
                ImmutableArray<KeyPick> picks = SelectedLayerValue is { } layer ? PicksOf(Document, layer, keyPicks) : [];
                picked = cache = (Document, plan, picks, picks.Select(pick => pick.Frame).ToHashSet());
            }
            return (cache.Picks, cache.Frames);
        }
    }

    /// <summary>Whether the selected layer's key at <paramref name="frame"/> is picked whole, or with <paramref name="bone"/> that bone's value in it.</summary>
    public bool IsPicked(string layer, int frame, string? bone = null) => SelectedLayer == layer && keyPicks.Contains(new KeyPick(frame, bone));

    /// <summary>The box a key box gesture spans while dragged: frames from and to, first and last row; null otherwise.</summary>
    public (float From, float To, int FirstRow, int LastRow)? KeyBox
    {
        get
        {
            if (gesture != TimelineGesture.KeyBox || !dragged || MotionEdits.IndexOf(Document, gestureLayer) is not (var index and >= 0))
                return null;
            // The box stays on its layer's rows: the layer's own and its bones'.
            var top = Layout.LayerRow(index);
            var bottom = top + Layout.BoneRows(index);
            return (Math.Min(pressFrame, boxFrame), Math.Max(pressFrame, boxFrame),
                Math.Clamp(Math.Min(boxRow, boxLastRow), top, bottom), Math.Clamp(Math.Max(boxRow, boxLastRow), top, bottom));
        }
    }

    public MotionLayer? SelectedLayerValue => MotionEdits.Find(Document, SelectedLayer);

    /// <summary>
    /// The selected part, join or seam of the cut motion, which the properties panel shows. Selecting
    /// one clears the event and layer selection, and the other way round.
    /// </summary>
    public TimelineCutSelection? SelectedCut
    {
        get;
        private set
        {
            field = value;
            selectedCutAt = CutPlace(value);
            var cuts = CutEdits.CutsOf(Document);
            selectedCutCounts = (cuts.Parts.Length, cuts.Joins.Length);
        }
    }

    // Where the selected part starts or the selected join sits, in output frames, and how many parts and joins
    // there were, when it was selected or last kept.
    private double? selectedCutAt;
    private (int Parts, int Joins) selectedCutCounts;

    private double? CutPlace(TimelineCutSelection? cut)
    {
        var cuts = CutEdits.CutsOf(Document);
        return cut switch
        {
            { Target: TimelineCutTarget.Part, Index: var part } when part >= 0 && part < cuts.Parts.Length => cuts.PartStart(part, Document.Length),
            { Target: TimelineCutTarget.Join, Index: var join } when join >= 0 && join < cuts.Joins.Length => cuts.PartEnd(join, Document.Length),
            _ => null,
        };
    }

    /// <summary>Whether the game plays the clip as a loop: only then is there a seam to blend or fix.</summary>
    public bool Loops { get; set; }

    /// <summary>What the last cut command removed with it; cleared by the next click or shortcut.</summary>
    public CutRemoval? LastRemoval { get; private set; }

    public TimelineEvent? PrimaryEvent => TimelineEdits.Find(Document, Primary);

    public bool IsSelected(string key) => selected.Contains(key);

    /// <summary>The frame being previewed, 0 to the length.</summary>
    public int Playhead
    {
        get => playhead;
        set
        {
            var frame = Math.Clamp(value, 0, Math.Max(0, Document.Length));
            if (frame == playhead)
                return;
            playhead = frame;
            PlayheadChanged?.Invoke(frame);
        }
    }

    /// <summary>
    /// The play group's end in frames while another actor's clip, longer than this one, plays on the same playhead: the ruler
    /// goes on to it. Null otherwise.
    /// </summary>
    public int? GroupEnd { get; set; }

    /// <summary>The shared frame while it is past this clip's end (the playhead stands on its last frame then); null otherwise.</summary>
    public int? GroupFrame { get; set; }

    /// <summary>
    /// Where the clip stands while it plays, in frames with their fraction, as the game's clock read it this update; null while
    /// nothing plays. The playhead is drawn there, so it glides instead of stepping a frame at a time.
    /// </summary>
    public float? PlayTime { get; set; }

    /// <summary>Where the playhead is drawn: the play time while playing, else the shared frame past this clip's end, else the playhead.</summary>
    public float ShownPlayhead => PlayTime ?? GroupFrame ?? Playhead;

    /// <summary>
    /// Scrolls with the playhead at <paramref name="time"/> while it plays (see <see cref="TimelineFollow.First"/>); a drag keeps the view.
    /// It follows over the frames that play, so events past the end don't scroll a view the clip fits in.
    /// </summary>
    public void Follow(float time)
    {
        var view = View;
        if (view.Width <= 0 || gesture != TimelineGesture.None)
            return;
        var first = TimelineFollow.First(view.First, time, view.Width / view.Scale, Math.Max(Document.Length, GroupEnd ?? 0));
        if (first != view.First)
            View = (view with { First = first }).Clamp(ViewExtent);
    }

    /// <summary>Where each shorter clip of the play group ends, by its actor, for the ruler's marks.</summary>
    public ImmutableArray<(int Frame, string Actor)> GroupEnds { get; set; } = [];

    /// <summary>The shared frame is past this clip's end: its key edits and gizmo drags wait.</summary>
    public bool PastEnd => GroupFrame != null;

    /// <summary>How far the view may go: the clip and its events, and the play group's end.</summary>
    internal int ViewExtent => Math.Max(TimelineEdits.Extent(Document), GroupEnd ?? 0);

    /// <summary>
    /// Moves the playhead to <paramref name="frame"/>, as a step or a scrub does. Past this clip's end, while a longer clip
    /// plays with it, the shared frame goes on to the group's end and the playhead stands on this clip's last frame.
    /// </summary>
    internal void MoveTo(int frame)
    {
        if (GroupEnd is { } end && frame > Document.Length)
        {
            GroupFrame = Math.Min(frame, end);
            Playhead = Document.Length;
            return;
        }
        GroupFrame = null;
        Playhead = frame;
    }

    /// <summary>Raised with the new frame whenever the playhead moves, so a preview can follow.</summary>
    public event Action<int>? PlayheadChanged;

    public bool CanPaste => !clipboard.IsEmpty;

    public TimelineHit HitTest(TimelineGeometry geometry, Vector2 point) => geometry.HitTest(Document, Layout, View, point, Loops, KeyPlan, WeightLayer, WeightLips,
        SoundCutOf is { } cutOf ? ev => cutOf(ev) != null : null, Section.Span);

    /// <summary>The section that loops while it plays, the play group's one for every actor; an editor without a game has its own.</summary>
    public SectionLoop Section { get; set; } = new();

    // As far as a section goes: this clip, or the longer one playing with it.
    private int SectionLength => Math.Max(Document.Length, GroupEnd ?? 0);

    /// <summary>Starts the looped section at the playhead, or at <paramref name="frame"/> (I).</summary>
    public void LoopFrom(int? frame = null) => Section.SetFrom(frame ?? GroupFrame ?? Playhead, SectionLength);

    /// <summary>Ends the looped section at the playhead, or at <paramref name="frame"/> (O).</summary>
    public void LoopTo(int? frame = null) => Section.SetTo(frame ?? GroupFrame ?? Playhead, SectionLength);

    /// <summary>The selected layer's frames inside the timeline, for Loop selected layer; null with none selected or too short a one.</summary>
    public (int From, int To)? SelectedLayerSpan =>
        MotionEdits.Find(Document, SelectedLayer) is { } layer && MotionEdits.Shown(layer, Document.Length) is var shown &&
        Math.Max(0, shown.Start) is var from && Math.Min(Document.Length, shown.End) is var to && to - from >= SectionLoop.MinFrames ? (from, to) : null;

    /// <summary>Loops the selected layer's frames.</summary>
    public void LoopSelectedLayer()
    {
        if (SelectedLayerSpan is { } span)
            Section.Set(span.From, span.To, SectionLength);
    }

    /// <summary>Loop section on or off; with none set yet, the selected layer's frames or about a second round the playhead.</summary>
    public void ToggleLoop() => Section.Toggle(SectionLength, GroupFrame ?? Playhead, SelectedLayerSpan);

    /// <summary>
    /// For a sound event whose sound can be cut (see <see cref="SoundCutEdits"/>), what its bar's edges drag from; null for any other.
    /// Without it sound bars have no edges.
    /// </summary>
    public Func<TimelineEvent, SoundCutEdits.SoundCut?>? SoundCutOf { get; set; }

    /// <summary>The sound whose cut is being dragged, else null.</summary>
    public SoundCutEdits.SoundCut? CuttingSound => gesture is TimelineGesture.SoundCutStart or TimelineGesture.SoundCutEnd ? soundCut : null;

    private SoundCutEdits.SoundCut? soundCut;

    // Pointer gestures.

    /// <summary>
    /// The mouse went down on <paramref name="hit"/>. Events: a click selects (Ctrl toggles, Shift
    /// selects the range from the primary by start), a body starts a move of the selection and an edge
    /// a resize (with Ctrl or Shift an edge selects like the body). The length handle starts a length
    /// drag, the ruler scrubs (Shift marks the section that loops, whose ends drag too), empty space clears the selection unless Ctrl or Shift is held. Alt
    /// turns the magnet off.
    /// </summary>
    public void Press(TimelineHit hit, bool ctrl = false, bool shift = false, bool alt = false)
    {
        if (gesture != TimelineGesture.None)
            Release();
        LastError = null;
        LastNotice = null;
        LastRemoval = null;
        // The canvas draws before the properties panel, so a field edit this click ends is still
        // open: close it as its own step, on the linked clips too, before this press starts another.
        EndOpenEdit();
        SnapGuide = null;
        dragged = false;
        collapseOnClick = false;
        pressFrame = hit.Frame;
        pressKey = null;
        playheadAtPress = playhead;
        var doc = Document;
        switch (hit.Part)
        {
            case TimelinePart.LengthHandle when KeepsLength:
                gesture = TimelineGesture.Scrub;
                targets = TimelineSnap.Targets(doc, null);
                Scrub(hit.Frame, alt);
                break;
            case TimelinePart.LengthHandle:
            {
                var lasted = Events(loaded).Where(ev => ev.Lane == TimelineLane.Motion && loaded.LastsWhole(ev.Duration))
                    .Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal);
                var followers = Events(doc).Where(ev => ScaleEvents || lasted.Contains(ev.Key))
                    .Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal);
                BeginEdit(TimelineGesture.Length, [], [doc.Length],
                    TimelineSnap.Targets(doc, playhead, followers, length: false, sourceLength: true));
                break;
            }
            case TimelinePart.LoopStart or TimelinePart.LoopEnd:
            case TimelinePart.Ruler when shift:
                gesture = hit.Part switch
                {
                    TimelinePart.LoopStart => TimelineGesture.LoopStart,
                    TimelinePart.LoopEnd => TimelineGesture.LoopEnd,
                    _ => TimelineGesture.LoopNew,
                };
                sectionAtPress = (Section.Span, Section.On);
                targets = TimelineSnap.Targets(doc, playhead);
                break;
            case TimelinePart.Ruler:
                gesture = TimelineGesture.Scrub;
                targets = TimelineSnap.Targets(doc, null);
                Scrub(hit.Frame, alt);
                break;
            case TimelinePart.Body or TimelinePart.LeftEdge or TimelinePart.RightEdge
                when hit.Key is { } key && TimelineEdits.Find(doc, key) is { } ev:
                pressKey = key;
                if (hit.Part != TimelinePart.Body && !ctrl && !shift && ev.Magic == "C063" && SoundCutOf?.Invoke(ev) is { } cut)
                {
                    if (!selected.Contains(key))
                        SelectOnly(key);
                    Primary = key;
                    soundCut = cut;
                    var left = hit.Part == TimelinePart.LeftEdge;
                    // The events playing the sound and their lips move or end with the edge, so none is a snap target.
                    var playing = Events(doc).Where(item => TimelineSoundKey.Of(item) == cut.Key).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                    playing.UnionWith(Events(doc).Where(item => item.LipsOf != null && playing.Contains(item.LipsOf)).Select(item => item.Key).ToList());
                    BeginEdit(left ? TimelineGesture.SoundCutStart : TimelineGesture.SoundCutEnd, [key],
                        [left ? ev.Start : ev.Start + SoundCutEdits.PlayedFrames(cut, cut.Edit)], TimelineSnap.Targets(doc, playhead, playing));
                    break;
                }
                if (hit.Part != TimelinePart.Body && !ctrl && !shift && TimelineEdits.CanResize(ev))
                {
                    if (!selected.Contains(key))
                        SelectOnly(key);
                    Primary = key;
                    var left = hit.Part == TimelinePart.LeftEdge;
                    // A prop's summon takes its parts along (TimelineEdits.ResizeGroup), so none of them is a snap target.
                    var resizing = TimelineEdits.IsGroupSummon(ev) ? GroupOf(doc, key) : new HashSet<string> { key };
                    BeginEdit(left ? TimelineGesture.ResizeLeft : TimelineGesture.ResizeRight, [key],
                        [left ? ev.Start : TimelineEdits.End(ev)], TimelineSnap.Targets(doc, playhead, resizing));
                    break;
                }
                if (ctrl)
                    Toggle(key);
                else if (shift)
                    SelectRange(key);
                else if (selected.Contains(key))
                {
                    // Keep the selection so the group can be dragged; a plain click narrows it on release.
                    collapseOnClick = !GroupOf(doc, key).SetEquals(selected);
                    Primary = key;
                }
                else
                    SelectOnly(key);
                var moving = Events(doc).Where(item => selected.Contains(item.Key) && TimelineEdits.CanMove(item)).ToList();
                if (!selected.Contains(key) || !TimelineEdits.CanMove(ev) || moving.Count == 0)
                {
                    gesture = TimelineGesture.Select;
                    break;
                }
                var keys = moving.Select(item => item.Key).ToImmutableArray();
                BeginEdit(TimelineGesture.Move, keys,
                    [.. moving.SelectMany(item => item.Duration > 0 && !TimelineDocument.OwnPace(item)
                        ? new[] { item.Start, TimelineEdits.End(item) } : [item.Start])],
                    TimelineSnap.Targets(doc, playhead, keys.ToHashSet(StringComparer.Ordinal)));
                break;
            case TimelinePart.MotionLane or TimelinePart.BoneLane when hit.Row >= 0 && MotionEdits.Find(doc, hit.Layer) != null:
            case TimelinePart.LayerBody when (ctrl || shift) && hit.Row >= 0 && MotionEdits.Find(doc, hit.Layer) != null:
                PressBox(hit, hit.Layer!, ctrl || shift);
                break;
            // The Motion band of a prop's view is what shows with no layer selected.
            case TimelinePart.Lane or TimelinePart.None or TimelinePart.MotionLane or TimelinePart.MotionBand:
                if (!ctrl && !shift)
                    ClearSelection();
                break;
            // A layer's own name drags it up or down the stack.
            case TimelinePart.Legend when hit is { Layer: { } ordered, Bone: null } && MotionEdits.Find(doc, ordered) != null && doc.Motion.Length > 1:
                SelectLayer(ordered);
                BeginEdit(TimelineGesture.LayerOrder, [], [], []);
                gestureLayer = ordered;
                orderLayout = Layout;
                break;
            case TimelinePart.Legend or TimelinePart.BoneLane when hit.Layer != null && MotionEdits.Find(doc, hit.Layer) != null:
                SelectLayer(hit.Layer);
                gesture = TimelineGesture.Select;
                break;
            case TimelinePart.LayerUnfold when hit.Layer is { } folding && MotionEdits.Find(doc, folding) != null:
                SetUnfolded(folding, !IsUnfolded(folding));
                break;
            case TimelinePart.WeightPoint or TimelinePart.WeightLane when hit is { Layer: null, Key: { } lipsKey } &&
                TimelineEdits.Find(doc, lipsKey) is { LipsOf: not null } lips:
                PressLipWeight(hit, lipsKey, lips, doc, alt);
                break;
            case TimelinePart.WeightPoint or TimelinePart.WeightLane when hit.Layer is { } weighted && MotionEdits.Find(doc, weighted) is { } layer:
                PressWeight(hit, weighted, layer, doc, alt);
                break;
            case TimelinePart.MouthKey when hit.Layer is { } mouthKey && MotionEdits.Find(doc, mouthKey) is { } mouthLayer &&
                MotionEdits.MouthKeyIndex(mouthLayer, hit.KeyFrame) >= 0:
                PressMouthKey(hit, mouthKey, doc);
                break;
            case TimelinePart.LayerBody or TimelinePart.LayerLeft or TimelinePart.LayerRight or TimelinePart.LayerFadeIn or
                TimelinePart.LayerFadeOut or TimelinePart.LayerKey or TimelinePart.BoneKey when hit.Layer is { } key && MotionEdits.Find(doc, key) is { } layer:
                PressLayer(hit, key, layer, doc, ctrl, shift);
                break;
            case TimelinePart.ClipRow:
                ClearSelection();
                break;
            case TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight or TimelinePart.Join or TimelinePart.JoinEdge or
                TimelinePart.Seam or TimelinePart.SeamEdge or TimelinePart.EaseEdge when doc.HasClip:
                PressClip(hit, doc, shift);
                break;
        }
    }

    /// <summary>
    /// A press on the clip band: a part, join or the seam becomes the selection (a selected blend's body
    /// pressed again selects the part under it); a part's edge starts a trim, a part's right edge with
    /// <paramref name="shift"/> a change of its speed, and a blend's outer edge a change of its length.
    /// </summary>
    private void PressClip(TimelineHit hit, TimelineDocument doc, bool shift)
    {
        var cuts = CutEdits.CutsOf(doc);
        var snap = TimelineSnap.Targets(doc, playhead);
        switch (hit.Part)
        {
            case TimelinePart.ClipRight when shift && hit.Cut >= 0 && hit.Cut < cuts.Parts.Length && !cuts.Parts[hit.Cut].Blend:
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
                gesturePart = hit.Cut;
                BeginEdit(TimelineGesture.Stretch, [], [TimelineSnap.Round(cuts.PartEnd(hit.Cut, doc.Length))], snap);
                break;
            case TimelinePart.ClipLeft or TimelinePart.ClipRight when hit.Cut >= 0 && hit.Cut < cuts.Parts.Length:
            {
                var left = hit.Part == TimelinePart.ClipLeft;
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
                gesturePart = hit.Cut;
                var edge = left ? cuts.PartStart(hit.Cut, doc.Length) : cuts.PartEnd(hit.Cut, doc.Length);
                BeginEdit(left ? TimelineGesture.TrimLeft : TimelineGesture.TrimRight, [], [TimelineSnap.Round(edge)], snap);
                break;
            }
            case TimelinePart.JoinEdge when hit.Cut >= 0 && hit.Cut < cuts.Joins.Length:
            {
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Join, hit.Cut));
                var at = cuts.PartEnd(hit.Cut, doc.Length);
                gesturePart = hit.Cut;
                gestureSide = hit.Frame < at ? -1 : 1;
                var (before, after) = MotionCutter.Window(cuts, hit.Cut, doc.Length);
                BeginEdit(TimelineGesture.BlendLength, [], [TimelineSnap.Round(gestureSide < 0 ? at - before : at + after)], snap);
                break;
            }
            case TimelinePart.SeamEdge when Loops && cuts.Seam != null:
            {
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
                var (before, after) = MotionCutter.Window(cuts, -1, doc.Length);
                gesturePart = -1;
                // The before side ends the clip; the after side starts it.
                gestureSide = before > 0 && Math.Abs(hit.Frame - (doc.Length - before)) <= Math.Abs(hit.Frame - after) || after <= 0 ? -1 : 1;
                BeginEdit(TimelineGesture.BlendLength, [], [TimelineSnap.Round(gestureSide < 0 ? doc.Length - before : after)], snap);
                break;
            }
            case TimelinePart.EaseEdge when Loops && cuts.Ease > 0:
            {
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
                var (from, to) = cuts.EaseSpan(doc.Length);
                BeginEdit(TimelineGesture.EaseLength, [], [TimelineSnap.Round(cuts.EaseEnd ? from : to)], snap);
                break;
            }
            // A motion part's body after the first drags the part; a click without a drag only selects it.
            case TimelinePart.ClipPart when !shift && hit.Cut > 0 && hit.Cut < cuts.Parts.Length && !cuts.Parts[hit.Cut].Blend:
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
                gesturePart = hit.Cut;
                BeginEdit(TimelineGesture.PartMove, [], [TimelineSnap.Round(cuts.PartStart(hit.Cut, doc.Length))], snap);
                break;
            case TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight when hit.Cut >= 0:
                SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
                gesture = TimelineGesture.Select;
                break;
            case TimelinePart.Join or TimelinePart.JoinEdge when hit.Cut >= 0:
            case TimelinePart.Seam or TimelinePart.SeamEdge or TimelinePart.EaseEdge when Loops:
                ClickBlend(hit);
                gesture = TimelineGesture.Select;
                break;
        }
    }

    /// <summary>
    /// A press on a layer's empty rows, or on its bar with Ctrl or Shift, starts a key box: dragged, it picks the keys and
    /// bone values inside it, added to the layer's picks with Ctrl or Shift. Pressed on a bone row (or the bar) the layer
    /// becomes the selection as a click always made it; on its own row the selection clears unless Ctrl or Shift is held.
    /// </summary>
    private void PressBox(TimelineHit hit, string key, bool adding)
    {
        var keep = adding && SelectedLayer == key;
        boxBefore = (SelectedLayer, [.. keyPicks], SelectedKey is { } frame ? new KeyPick(frame, SelectedBone) : null);
        gesturePicks = keep ? boxBefore.Picks : [];
        if (!keep && hit.Part is TimelinePart.BoneLane or TimelinePart.LayerBody)
            SelectLayer(key);
        else if (!keep && !adding)
            ClearSelection();
        gestureLayer = key;
        boxRow = boxLastRow = hit.Row;
        boxFrame = hit.Frame;
        gesture = TimelineGesture.KeyBox;
    }

    /// <summary>Picks the keys and bone values inside the key box on its layer's rows, after those it began with.</summary>
    private void BoxPicks()
    {
        var doc = Document;
        if (gestureLayer is not { } key || MotionEdits.IndexOf(doc, key) is not (var index and >= 0) || KeyBox is not var (from, to, first, last))
            return;
        var layer = doc.Motion[index];
        var rows = Layout;
        var top = rows.LayerRow(index);
        var picks = new List<KeyPick>(gesturePicks);
        if (first == top)
            picks.AddRange(RowKeys(doc, layer, null).Where(frame => frame >= from && frame <= to).Select(frame => new KeyPick(frame)));
        for (var row = Math.Max(first, top + 1); row <= last; row++)
            if (rows.BoneAt(row) is { } entry)
                picks.AddRange(RowKeys(doc, layer, entry.Bone).Where(frame => frame >= from && frame <= to).Select(frame => new KeyPick(frame, entry.Bone)));
        if (SelectedLayer != key)
            SelectLayer(key);
        SetPicks(picks, null);
    }

    /// <summary>
    /// A press on a bone layer: it becomes the selection and the drag that follows moves it, an end, a
    /// fade, a key or one bone's value in a key. A press on a key also moves the playhead there, so the
    /// panel shows that key. On the selected layer Ctrl+click adds a key to the picks or takes it out and
    /// Shift+click picks the row's keys from the selected one to it; a press on a picked key keeps the picks,
    /// so they drag together, and a plain click without a drag narrows them to that key.
    /// </summary>
    private void PressLayer(TimelineHit hit, string key, MotionLayer layer, TimelineDocument doc, bool ctrl, bool shift)
    {
        var onKey = hit.OnKey && (hit.Part == TimelinePart.LayerKey ? HasKey(doc, layer, hit.KeyFrame, null) : hit.Bone is { } named && HasKey(doc, layer, hit.KeyFrame, named));
        var pick = new KeyPick(hit.KeyFrame, hit.Part == TimelinePart.BoneKey ? hit.Bone : null);
        // A bone's value in a whole picked key is picked with it.
        var held = keyPicks.Contains(pick) ? pick : new KeyPick(pick.Frame);
        if (onKey && (ctrl || shift) && SelectedLayer == key)
        {
            if (ctrl)
                TogglePick(pick);
            else
                PickRange(pick);
            gesture = TimelineGesture.Select;
            return;
        }
        if (onKey && SelectedLayer == key && keyPicks.Count > 1 && keyPicks.Contains(held))
        {
            SelectedKey = held.Frame;
            SelectedBone = held.Bone;
            collapseToPick = pick;
        }
        else
            SelectLayer(key, onKey ? hit.KeyFrame : null, onKey && hit.Part == TimelinePart.BoneKey ? hit.Bone : null);
        if (onKey)
            Playhead = hit.KeyFrame;
        var snap = TimelineSnap.Targets(doc, playhead, motion: true, exceptLayer: key);
        gestureLayer = key;
        // The Motion keys layer covers the whole clip: its bar, ends and fades stay put, and its keys retime the motion.
        if (MotionEdits.IsMotionKeys(layer))
        {
            if (onKey)
                PressMotionKey(hit, doc, held, snap);
            else
                gesture = TimelineGesture.Select;
            return;
        }
        // A match is grabbed where it is shown, over the clip's last frames.
        layer = MotionEdits.Shown(layer, doc.Length);
        switch (hit.Part)
        {
            case TimelinePart.LayerBody:
                BeginEdit(TimelineGesture.LayerMove, [], [layer.Start, layer.End], snap);
                break;
            case TimelinePart.LayerLeft:
                BeginEdit(TimelineGesture.LayerLeft, [], [layer.Start], snap);
                break;
            case TimelinePart.LayerRight:
                BeginEdit(TimelineGesture.LayerRight, [], [layer.End], snap);
                break;
            case TimelinePart.LayerFadeIn:
                BeginEdit(TimelineGesture.LayerFadeIn, [], [layer.Start + layer.FadeIn], snap);
                break;
            case TimelinePart.LayerFadeOut:
                BeginEdit(TimelineGesture.LayerFadeOut, [], [layer.End - layer.FadeOut], snap);
                break;
            case TimelinePart.LayerKey or TimelinePart.BoneKey when onKey && keyPicks.Count > 1:
                gestureKeyFrame = hit.KeyFrame;
                gestureBone = held.Bone;
                gesturePicks = [.. keyPicks];
                var picked = keyPicks.Select(item => item.Frame).ToHashSet();
                BeginEdit(TimelineGesture.LayerKeys, [], [hit.KeyFrame],
                    [.. snap.Concat(layer.Keys.Select(item => item.Frame).Where(frame => !picked.Contains(frame))).Distinct().Order()]);
                break;
            case TimelinePart.LayerKey or TimelinePart.BoneKey when onKey:
                gestureKeyFrame = hit.KeyFrame;
                gestureBone = hit.Part == TimelinePart.BoneKey ? hit.Bone : null;
                // The layer's other keys are where this one may land next to; a bone's value joins one it lands on.
                BeginEdit(gestureBone == null ? TimelineGesture.LayerKey : TimelineGesture.BoneKey, [], [hit.KeyFrame],
                    [.. snap.Concat(layer.Keys.Select(item => item.Frame).Where(frame => frame != hit.KeyFrame)).Distinct().Order()]);
                break;
            default:
                gesture = TimelineGesture.Select;
                break;
        }
    }

    /// <summary>
    /// A press on a key of the Motion keys layer: the drag that follows retimes it, with the other picked keys when it is one of
    /// them, every step from the press's document and plan. While the keys are still found it only selects, and says so.
    /// </summary>
    private void PressMotionKey(TimelineHit hit, TimelineDocument doc, KeyPick held, int[] snap)
    {
        if (KeysFor(doc) is not { } plan)
        {
            gesture = TimelineGesture.Select;
            return;
        }
        var group = keyPicks.Count > 1;
        gestureKeyFrame = hit.KeyFrame;
        gestureBone = group ? held.Bone : hit.Part == TimelinePart.BoneKey ? hit.Bone : null;
        gesturePicks = group ? PickedKeys.Picks : [new KeyPick(hit.KeyFrame, gestureBone)];
        gesturePlan = plan;
        gestureDelta = null;
        // A key stops a frame short of its neighbours, so they aren't snapped to.
        BeginEdit(group ? TimelineGesture.LayerKeys : gestureBone == null ? TimelineGesture.LayerKey : TimelineGesture.BoneKey, [], [hit.KeyFrame], snap);
    }

    /// <summary>
    /// A drag of the Motion keys layer's picked keys by <paramref name="delta"/> frames: one retime from the press's document every
    /// step, never from the last step's (a merge loses what it merges), picking where they land. Null, keeping the last step, when refused
    /// or when the delta is the last step's.
    /// </summary>
    private (TimelineDocument Next, int Landed)? DragMotionKeys(TimelineDocument start, string layerKey, int delta)
    {
        if (gestureDelta == delta)
            return null;
        gestureDelta = delta;
        var next = MotionKeyEdits.Retime(start, layerKey, gesturePlan!, gesturePicks, frame => frame + delta, out var landed, out var error);
        LastError = error;
        if (error != null)
            return null;
        var primary = LandedAs(gesturePicks, landed, new KeyPick(gestureKeyFrame, gestureBone));
        PickExactly(landed, primary);
        MotionKeyDrag = primary is { } pick ? (pick.Frame, gestureKeyFrame, pick.Bone) : null;
        return (next, primary?.Frame ?? -1);
    }

    /// <summary>
    /// A press on the row of the layer whose weight is edited: on a point the drag that follows moves it; elsewhere on the
    /// bar it adds a point at the pressed frame (snapped as keys snap, Alt free) and height, and the drag moves that one, the
    /// add and the move one undo step. The layer becomes the selection.
    /// </summary>
    private void PressWeight(TimelineHit hit, string key, MotionLayer layer, TimelineDocument doc, bool alt)
    {
        // A key picked before goes, so Delete takes the point.
        SelectLayer(key);
        var snap = TimelineSnap.Targets(doc, playhead, motion: true);
        gestureLayer = key;
        if (hit.Part == TimelinePart.WeightPoint && MotionEdits.WeightIndex(layer, hit.KeyFrame) >= 0)
        {
            gestureKeyFrame = hit.KeyFrame;
            SelectedWeightPoint = hit.KeyFrame;
            BeginEdit(TimelineGesture.WeightPoint, [], [hit.KeyFrame], snap);
            return;
        }
        var frame = Math.Clamp(TimelineSnap.Snap(hit.Frame, snap, SnapTolerance, View.Scale, Snap && !alt, out _), layer.Start, layer.End);
        var added = MotionEdits.SetWeight(doc, key, frame, hit.Weight);
        // Refused: the layer holds as many points as it may.
        if (ReferenceEquals(added, doc) && MotionEdits.WeightIndex(layer, frame) < 0)
        {
            LastError = $"A layer can have at most {MotionEvaluator.MaxWeights} weight points.";
            gesture = TimelineGesture.Select;
            return;
        }
        gestureKeyFrame = frame;
        SelectedWeightPoint = frame;
        BeginEdit(TimelineGesture.WeightPoint, [], [frame], snap);
        origin = added;
        History.Preview(added);
    }

    /// <summary>
    /// A press on the bar of the lips whose weight is edited: on a point the drag that follows moves it; elsewhere it adds a point at the
    /// pressed frame (snapped as keys snap, Alt free) and height, and the drag moves that one, the add and the move one undo step. The lips
    /// become the selection, so the panel with their Weight tick stays.
    /// </summary>
    private void PressLipWeight(TimelineHit hit, string key, TimelineEvent lips, TimelineDocument doc, bool alt)
    {
        SelectOnly(key);
        var snap = TimelineSnap.Targets(doc, playhead, new HashSet<string>(StringComparer.Ordinal) { key });
        if (hit.Part == TimelinePart.WeightPoint && LipWeights.Index(lips, hit.KeyFrame) >= 0)
        {
            gestureKeyFrame = hit.KeyFrame;
            SelectedWeightPoint = hit.KeyFrame;
            BeginEdit(TimelineGesture.LipWeightPoint, [key], [lips.Start + hit.KeyFrame], snap);
            return;
        }
        var frame = Math.Clamp(TimelineSnap.Snap(hit.Frame, snap, SnapTolerance, View.Scale, Snap && !alt, out _) - lips.Start, 0, Math.Max(0, lips.Duration));
        var added = LipWeights.Set(doc, key, frame, hit.Weight);
        if (ReferenceEquals(added, doc) && LipWeights.Index(lips, frame) < 0)
        {
            LastError = $"Lips can have at most {MotionEvaluator.MaxWeights} weight points.";
            gesture = TimelineGesture.Select;
            return;
        }
        gestureKeyFrame = frame;
        SelectedWeightPoint = frame;
        BeginEdit(TimelineGesture.LipWeightPoint, [key], [lips.Start + frame], snap);
        origin = added;
        History.Preview(added);
    }

    /// <summary>
    /// A press on a mouth key's chip: the layer and that key become the selection, the playhead goes there so the panel and preview show it,
    /// and the drag that follows moves it (snapped as keys snap), one undo step.
    /// </summary>
    private void PressMouthKey(TimelineHit hit, string key, TimelineDocument doc)
    {
        SelectLayer(key);
        SelectedMouthKey = hit.KeyFrame;
        Playhead = hit.KeyFrame;
        gestureLayer = key;
        gestureKeyFrame = hit.KeyFrame;
        BeginEdit(TimelineGesture.MouthKey, [], [hit.KeyFrame], TimelineSnap.Targets(doc, playhead, motion: true));
    }

    /// <summary>
    /// A double-click on a mouth shapes layer's bar: an A key at the clicked frame (snapped, Alt free, inside the layer), selected,
    /// one undo step. False on another layer, a full layer or a frame that has a key.
    /// </summary>
    public bool AddMouthKey(TimelineHit hit, bool alt = false)
    {
        if (gesture != TimelineGesture.None || hit.Layer is not { } key || MotionEdits.Find(Document, key) is not { Mouth: not null })
            return false;
        if (!Commit(MotionEdits.AddMouthKey(Document, key, SnappedFrame(hit.Frame, alt), out var landed)))
            return false;
        SelectLayer(key);
        SelectedMouthKey = landed;
        return true;
    }

    /// <summary>Deletes the mouth key under <paramref name="hit"/> as one undo step; false when there is none.</summary>
    public bool DeleteMouthKey(TimelineHit hit) =>
        hit is { Part: TimelinePart.MouthKey, Layer: { } key } && Commit(MotionEdits.DeleteMouthKey(Document, key, hit.KeyFrame));

    /// <summary>Deletes the weight point under <paramref name="hit"/>, a layer's or lips', as one undo step; false when there is none.</summary>
    public bool DeleteWeight(TimelineHit hit) =>
        hit.Part == TimelinePart.WeightPoint && (hit.Layer is { } key ? Commit(MotionEdits.DeleteWeight(Document, key, hit.KeyFrame))
            : hit.Key is { } lips && Commit(LipWeights.Delete(Document, lips, hit.KeyFrame)));

    /// <summary>Whether Delete means a weight point: only the layer or lips whose weight is edited are selected, with no key of the layer's.</summary>
    private bool DeletesWeight => WeightLayer != null ? SelectedLayer == WeightLayer && keyPicks.Count == 0 && SelectedMouthKey == null
        : WeightLips != null && selected.Count == 1 && selected.Contains(WeightLips);

    /// <summary>Deletes <see cref="SelectedWeightPoint"/> as one undo step; without one nothing goes, and <see cref="LastNotice"/> says how to delete one.</summary>
    private bool DeleteSelectedWeight()
    {
        if (SelectedWeightPoint is { } frame)
            return Commit(WeightLayer is { } layer ? MotionEdits.DeleteWeight(Document, layer, frame) : LipWeights.Delete(Document, WeightLips!, frame));
        LastNotice = "Right-click a point to delete it.";
        return false;
    }

    /// <summary>Whether the layer or lips whose weight is edited have a point at <paramref name="frame"/> in <paramref name="doc"/>.</summary>
    private bool HasWeightPoint(TimelineDocument doc, int frame) =>
        MotionEdits.Find(doc, WeightLayer) is { } layer ? MotionEdits.WeightIndex(layer, frame) >= 0
        : TimelineEdits.Find(doc, WeightLips) is { } lips && LipWeights.Index(lips, frame) >= 0;

    /// <summary>
    /// The mouse moved to <paramref name="frameAtMouse"/> while held. Edits are computed from the
    /// document at the press plus a whole-frame offset, so a long drag never drifts. A weight point's drag
    /// also takes <paramref name="weight"/>, the weight at the pointer's height on its layer's row.
    /// </summary>
    public void Drag(float frameAtMouse, bool alt = false, int row = -1, float weight = float.NaN)
    {
        if (gesture is TimelineGesture.None or TimelineGesture.Select || !float.IsFinite(frameAtMouse))
            return;
        dragged = true;
        if (gesture == TimelineGesture.KeyBox)
        {
            // Off the rows the box keeps its last row.
            if (row >= 0)
                boxLastRow = row;
            boxFrame = frameAtMouse;
            BoxPicks();
            return;
        }
        if (gesture == TimelineGesture.ScaleKeys)
        {
            DragScale(frameAtMouse);
            return;
        }
        if (gesture == TimelineGesture.LayerOrder)
        {
            DragOrder(row);
            return;
        }
        var magnet = Snap && !alt;
        if (gesture == TimelineGesture.Scrub)
        {
            Scrub(frameAtMouse, alt);
            return;
        }
        if (gesture is TimelineGesture.LoopNew or TimelineGesture.LoopStart or TimelineGesture.LoopEnd)
        {
            DragSection(frameAtMouse, magnet);
            return;
        }
        if (origin is not { } start)
            return;
        var delta = TimelineSnap.SnapDelta(frameAtMouse - pressFrame, anchors, targets, SnapTolerance, View.Scale, magnet, out var guide);
        TimelineDocument next;
        int landed;
        // A timing drag, which the clips linked with this one take when it ends.
        TimingStep? timing = null;
        var dragPart = gesturePart;
        switch (gesture)
        {
            case TimelineGesture.Move:
                var applied = TimelineEdits.ClampMoveDelta(start, gestureKeys, delta);
                next = applied == 0 ? start : TimelineEdits.Move(start, gestureKeys, applied);
                landed = applied == delta ? guide ?? -1 : -1;
                break;
            case TimelineGesture.ResizeLeft or TimelineGesture.ResizeRight:
                var left = gesture == TimelineGesture.ResizeLeft;
                next = TimelineEdits.ResizeGroup(start, gestureKeys[0], left, delta);
                var resized = TimelineEdits.Find(next, gestureKeys[0]);
                landed = resized == null ? -1 : left ? resized.Start : TimelineEdits.End(resized);
                break;
            case TimelineGesture.SoundCutStart or TimelineGesture.SoundCutEnd when soundCut is { } cut && TimelineEdits.Find(start, gestureKeys[0]) is { } sound:
            {
                var cutStart = gesture == TimelineGesture.SoundCutStart;
                // Back where it was pressed, the cut is as it was (a typed one needn't sit on a frame).
                if (delta == 0)
                {
                    next = start;
                    landed = anchors[0];
                    break;
                }
                var edit = cutStart ? SoundCutEdits.StartBy(cut, delta) : SoundCutEdits.EndAt(cut, sound.Start, anchors[0] + delta);
                next = SoundCutEdits.Cut(start, cut.Key, edit, cutStart);
                landed = TimelineEdits.Find(next, gestureKeys[0]) is { } cutSound
                    ? cutStart ? cutSound.Start : cutSound.Start + SoundCutEdits.PlayedFrames(cut, edit) : -1;
                break;
            }
            case TimelineGesture.Length when PlayOnLength && start.HasClip:
            {
                var playTo = Math.Clamp(start.Length + delta, TimelineDocument.MinLength, TimelineDocument.MaxLength);
                next = Waited(CutEdits.PlayOn(start, playTo, out var cutOff, CutKeys(start)), cutOff.Refused);
                LastRemoval = cutOff is { Events: 0, Keys: 0 } ? null : cutOff;
                landed = next.Length;
                timing = (_, doc, keys) => new(CutEdits.PlayOn(doc, playTo, out var cut, keys), cut);
                break;
            }
            case TimelineGesture.Length:
            {
                var lengthTo = start.Length + delta;
                var scale = ScaleEvents;
                next = Waited(TimelineEdits.SetLength(start, lengthTo, scale, loaded, CutKeys(start), out var lengthRefused), lengthRefused);
                landed = next.Length;
                timing = (on, doc, keys) => new(TimelineEdits.SetLength(doc, lengthTo, scale, on.loaded, keys, out var no), Refused: no);
                break;
            }
            case TimelineGesture.LayerKey or TimelineGesture.BoneKey or TimelineGesture.LayerKeys when gesturePlan != null && gestureLayer is { } keysKey:
                if (DragMotionKeys(start, keysKey, delta) is not var (retimed, at))
                    return;
                (next, landed) = (retimed, at);
                break;
            case TimelineGesture.LayerMove or TimelineGesture.LayerLeft or TimelineGesture.LayerRight or
                TimelineGesture.LayerFadeIn or TimelineGesture.LayerFadeOut or TimelineGesture.LayerKey or TimelineGesture.BoneKey or TimelineGesture.LayerKeys
                when gestureLayer is { } layerKey:
                (next, landed) = DragLayer(start, layerKey, delta);
                break;
            case TimelineGesture.WeightPoint when gestureLayer is { } weightKey:
                next = MotionEdits.MoveWeight(start, weightKey, gestureKeyFrame, delta, float.IsFinite(weight) ? weight : null, out landed);
                SelectedWeightPoint = landed;
                break;
            case TimelineGesture.MouthKey when gestureLayer is { } mouthKey && MotionEdits.Find(start, mouthKey) is { } mouthLayer:
            {
                // Back on its own frame (a drag past the layer's end clamps there too) it is where it was; onto another key's frame the move
                // is refused and the key stays where the last step put it.
                var to = Math.Clamp(MotionEdits.KeyFrame(start, gestureKeyFrame + delta), mouthLayer.Start, mouthLayer.End);
                next = to == gestureKeyFrame ? start : MotionEdits.MoveMouthKey(start, mouthKey, gestureKeyFrame, to, out landed);
                if (to != gestureKeyFrame && ReferenceEquals(next, start))
                    return;
                landed = to;
                SelectedMouthKey = landed;
                break;
            }
            case TimelineGesture.LipWeightPoint when gestureKeys.Length == 1 && TimelineEdits.Find(start, gestureKeys[0]) is { } weightedLips:
                next = LipWeights.Move(start, gestureKeys[0], gestureKeyFrame, delta, float.IsFinite(weight) ? weight : null, out var lipLanded);
                SelectedWeightPoint = lipLanded;
                landed = weightedLips.Start + lipLanded;
                break;
            case TimelineGesture.TrimLeft or TimelineGesture.TrimRight:
            {
                var trimLeft = gesture == TimelineGesture.TrimLeft;
                next = Waited(CutEdits.TrimPart(start, gesturePart, trimLeft, delta, out var trimmed, CutKeys(start)), trimmed.Refused);
                LastRemoval = trimmed is { Events: 0, Keys: 0 } ? null : trimmed;
                landed = ReferenceEquals(next, start) ? -1 : anchors[0] + delta;
                timing = (_, doc, keys) => new(CutEdits.TrimPart(doc, dragPart, trimLeft, delta, out var cut, keys), cut);
                break;
            }
            case TimelineGesture.Stretch:
                // The part's start stays; its end follows the pointer.
                next = Waited(CutEdits.StretchPart(start, gesturePart, delta, out var merged, CutKeys(start)), merged.Refused);
                LastRemoval = merged is { Events: 0, Keys: 0 } ? null : merged;
                landed = ReferenceEquals(next, start) ? -1 : anchors[0] + delta;
                timing = (_, doc, keys) => new(CutEdits.StretchPart(doc, dragPart, delta, out var cut, keys), cut);
                break;
            case TimelineGesture.PartMove:
            {
                next = Waited(CutEdits.MovePart(start, gesturePart, delta, out var moved, CutKeys(start)), moved.Refused);
                LastRemoval = moved is { Events: 0, Keys: 0 } ? null : moved;
                landed = ReferenceEquals(next, start) ? -1 : anchors[0] + delta;
                timing = (_, doc, keys) => new(CutEdits.MovePart(doc, dragPart, delta, out var cut, keys), cut);
                break;
            }
            case TimelineGesture.BlendLength:
            {
                var cuts = CutEdits.CutsOf(start);
                var blend = gesturePart < 0 ? cuts.Seam : gesturePart < cuts.Joins.Length ? cuts.Joins[gesturePart] : null;
                if (blend == null)
                    return;
                // A centred blend spreads both ways, so its edge moves half as far as its length grows.
                var frames = blend.Frames + gestureSide * delta * (blend.Placement == JoinPlacement.Centered ? 2 : 1);
                var changed = blend with { Frames = Math.Clamp(frames, 0, MotionJoin.MaxFrames) };
                next = gesturePart < 0 ? CutEdits.SetSeam(start, changed) : CutEdits.SetJoin(start, gesturePart, changed);
                landed = anchors[0] + delta;
                timing = (on, doc, _) => dragPart < 0 ? OnLoop(on, doc, () => CutEdits.SetSeam(doc, changed)) : new(CutEdits.SetJoin(doc, dragPart, changed));
                break;
            }
            case TimelineGesture.EaseLength:
            {
                // The end's ease grows to the left, the start's to the right.
                var cuts = CutEdits.CutsOf(start);
                var ease = cuts.Ease + (cuts.EaseEnd ? -delta : delta);
                next = CutEdits.SetEase(start, ease);
                landed = anchors[0] + delta;
                timing = (on, doc, _) => OnLoop(on, doc, () => CutEdits.SetEase(doc, ease));
                break;
            }
            default:
                return;
        }
        if (gesture is TimelineGesture.Move or TimelineGesture.ResizeLeft or TimelineGesture.ResizeRight)
        {
            // Judged against the press, so a vanilla prop moved off Summon 0 goes back once the drag leaves it. Refused, the
            // events stay where they last could be.
            LastError = null;
            if (Slotted(start, next) is not { } slotted)
                return;
            next = slotted;
        }
        if (timing != null && PeersHold(start, next, timing))
            return;
        SnapGuide = guide == landed ? guide : null;
        History.Preview(next);
        // The dragged part's number moves on as a blend comes before it and back as one goes; set after the preview, which checks the selection.
        if (gesture == TimelineGesture.PartMove)
            SelectedCut = new TimelineCutSelection(TimelineCutTarget.Part, gesturePart + CutEdits.CutsOf(next).Parts.Length - CutEdits.CutsOf(start).Parts.Length);
    }

    /// <summary>
    /// A layer's name dragged to <paramref name="row"/>: the layer takes the place of the one drawn there at the press (its own
    /// row or a bone row of it), the first place above the layers and the last below them. Off the rows it stays put.
    /// </summary>
    private void DragOrder(int row)
    {
        if (row < 0 || origin is not { } start || gestureLayer is not { } key || orderLayout is not { LayerCount: > 0 } rows)
            return;
        var target = row < rows.MotionFirstRow ? 0
            : rows.MotionRowAt(row) is { Layer: >= 0 and var at } ? at
            : rows.LayerCount - 1;
        History.Preview(MotionEdits.Reorder(start, key, target - MotionEdits.IndexOf(start, key)));
    }

    /// <summary>The document a layer drag of <paramref name="delta"/> frames makes, and the frame the dragged edge, fade or key lands on.</summary>
    private (TimelineDocument Next, int Landed) DragLayer(TimelineDocument start, string layerKey, int delta)
    {
        switch (gesture)
        {
            case TimelineGesture.LayerMove:
            {
                var next = MotionEdits.Move(start, layerKey, delta);
                return (next, MotionEdits.Find(next, layerKey) is { } moved && MotionEdits.Find(start, layerKey) is { } before &&
                    moved.Start - before.Start == delta ? moved.Start : -1);
            }
            case TimelineGesture.LayerLeft or TimelineGesture.LayerRight:
            {
                var left = gesture == TimelineGesture.LayerLeft;
                var next = MotionEdits.Resize(start, layerKey, left, delta);
                // A match or a close loop lands where it is shown, which a centred close loop's stored start isn't.
                return (next, MotionEdits.Find(next, layerKey) is { } resized && MotionEdits.Shown(resized, next.Length) is var shown
                    ? left ? shown.Start : shown.End : -1);
            }
            case TimelineGesture.LayerFadeIn or TimelineGesture.LayerFadeOut:
            {
                var fadeIn = gesture == TimelineGesture.LayerFadeIn;
                var next = MotionEdits.Fade(start, layerKey, fadeIn, delta);
                return (next, MotionEdits.Find(next, layerKey) is { } faded ? fadeIn ? faded.Start + faded.FadeIn : faded.End - faded.FadeOut : -1);
            }
            case TimelineGesture.LayerKeys:
            {
                var next = MotionEdits.MoveKeys(start, layerKey, gesturePicks, delta, out var landed, out var applied);
                SetPicks(landed, new KeyPick(gestureKeyFrame + applied, gestureBone), next);
                return (next, gestureKeyFrame + applied);
            }
            case TimelineGesture.BoneKey when gestureBone is { } bone:
            {
                var next = MotionEdits.MoveBoneKey(start, layerKey, bone, gestureKeyFrame, delta, out var landed);
                PickOnly(landed, bone);
                return (next, landed);
            }
            default:
            {
                var next = MotionEdits.MoveKey(start, layerKey, gestureKeyFrame, delta, out var landed);
                PickOnly(landed, null);
                return (next, landed);
            }
        }
    }

    /// <summary>Whether <paramref name="kind"/> edits the document, so it is one undo step.</summary>
    private static bool Edits(TimelineGesture kind) => kind is not (TimelineGesture.None or TimelineGesture.Select or TimelineGesture.Scrub or TimelineGesture.KeyBox or
        TimelineGesture.LoopNew or TimelineGesture.LoopStart or TimelineGesture.LoopEnd);

    /// <summary>The mouse was released: a drag becomes one undo step; a click without a drag only selects.</summary>
    public void Release()
    {
        if (Edits(gesture))
            EndOpenEdit();
        if (!dragged && collapseOnClick && pressKey != null && TimelineEdits.Find(Document, pressKey) != null)
            SelectOnly(pressKey);
        if (!dragged && collapseToPick is { } narrowed && SelectedLayer is { } layerKey)
            SelectLayer(layerKey, narrowed.Frame, narrowed.Bone);
        // Shift+click on the ruler marks nothing: the playhead goes there, as with a plain click.
        if (!dragged && gesture == TimelineGesture.LoopNew)
            Scrub(pressFrame, false);
        EndGesture();
        ClampView();
    }

    /// <summary>Escape during a drag: back to the document and playhead from before the press, without a refused step's reason.</summary>
    public void Cancel()
    {
        gestureTiming = null;
        if (Edits(gesture))
            History.Cancel();
        if (gesture != TimelineGesture.None)
            LastError = null;
        if (gesture is TimelineGesture.LayerKey or TimelineGesture.BoneKey)
            PickOnly(gestureKeyFrame, gestureBone);
        if (gesture is TimelineGesture.LayerKeys or TimelineGesture.ScaleKeys)
            SetPicks(gesturePicks, new KeyPick(gestureKeyFrame, gestureBone));
        if (gesture == TimelineGesture.ScaleKeys)
            LastNotice = null;
        if (gesture == TimelineGesture.PartMove)
            SelectedCut = new TimelineCutSelection(TimelineCutTarget.Part, gesturePart);
        if (gesture == TimelineGesture.MouthKey)
            SelectedMouthKey = gestureKeyFrame;
        // A point the press added is gone again.
        if (gesture is TimelineGesture.WeightPoint or TimelineGesture.LipWeightPoint)
            SelectedWeightPoint = HasWeightPoint(Document, gestureKeyFrame) ? gestureKeyFrame : null;
        if (gesture is TimelineGesture.LoopNew or TimelineGesture.LoopStart or TimelineGesture.LoopEnd)
            Section.Restore(sectionAtPress.Span, sectionAtPress.On);
        if (gesture == TimelineGesture.KeyBox && boxBefore.Layer is { } boxLayer)
        {
            if (SelectedLayer != boxLayer)
                SelectLayer(boxLayer);
            SetPicks(boxBefore.Picks, boxBefore.Primary);
        }
        else if (gesture == TimelineGesture.KeyBox && SelectedLayer != null)
            ClearLayerSelection();
        if (gesture != TimelineGesture.None)
            Playhead = playheadAtPress;
        EndGesture();
        ClampView();
    }

    // Shortcuts and commands.

    /// <summary>
    /// Runs a shortcut. Left and Right move the playhead a frame (Shift: ten); with Alt they nudge
    /// the selection instead. Returns whether it did anything. Only Escape works during a drag.
    /// </summary>
    public bool Key(TimelineKey key, bool shift = false, bool alt = false)
    {
        if (gesture != TimelineGesture.None)
        {
            if (key != TimelineKey.Escape)
                return false;
            Cancel();
            return true;
        }
        LastError = null;
        LastNotice = null;
        LastRemoval = null;
        switch (key)
        {
            case TimelineKey.Undo: return Undo();
            case TimelineKey.Redo: return Redo();
            case TimelineKey.Delete when SelectedCut is { Target: TimelineCutTarget.Part }: return RemoveSelectedPart();
            case TimelineKey.Delete when DeletesWeight: return DeleteSelectedWeight();
            case TimelineKey.Delete when SelectedLayer is { } mouthLayer && SelectedMouthKey is { } mouthFrame:
                return Commit(MotionEdits.DeleteMouthKey(Document, mouthLayer, mouthFrame));
            case TimelineKey.Delete: return SelectedLayer != null ? DeleteLayerSelection() : DeleteSelection();
            case TimelineKey.Cut: return CutAtPlayhead();
            case TimelineKey.RemoveBefore: return RemoveBeforePlayhead();
            case TimelineKey.RemoveAfter: return RemoveAfterPlayhead();
            case TimelineKey.Blend: return ToggleSelectedBlend();
            case TimelineKey.Duplicate when SelectedLayer != null && SelectedKey != null: return DuplicateKeys();
            case TimelineKey.Duplicate: return SelectedLayer != null ? DuplicateLayer() : DuplicateSelection();
            case TimelineKey.ScaleTiming: return BeginScaleKeys();
            case TimelineKey.Copy: return SelectedLayer != null ? CopyKeys() : Copy();
            case TimelineKey.Paste: return SelectedLayer != null && CanPasteKeys ? PasteKeys() : Paste();
            case TimelineKey.SelectAll:
                SelectAll();
                return selected.Count > 0 || keyPicks.Count > 0;
            case TimelineKey.Left or TimelineKey.Right:
                var step = (shift ? 10 : 1) * (key == TimelineKey.Left ? -1 : 1);
                if (alt && SelectedLayer is { } nudged)
                    return NudgeLayer(nudged, step);
                if (alt)
                    return Nudge(step);
                var before = playhead;
                var beforeShared = GroupFrame;
                MoveTo((GroupFrame ?? playhead) + step);
                return playhead != before || GroupFrame != beforeShared;
            case TimelineKey.Home:
                MoveTo(0);
                return true;
            case TimelineKey.End:
                MoveTo(Document.Length);
                return true;
            case TimelineKey.Escape:
                var had = selected.Count > 0 || SelectedLayer != null;
                ClearSelection();
                return had;
            case TimelineKey.Fit:
                Fit();
                return true;
            case TimelineKey.PlayPause:
                Playing = !Playing;
                playFraction = 0;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The editor whose history this one's is a lens onto (a bending prop's view's owner); null for an editor with a history of its
    /// own. Undo and Redo go to it once this editor has no gesture running: the steps are its, and only it undoes a step linked to
    /// other actors' clips on all of them. An edit still open here (a field drag) is a gesture on that editor's history, which its
    /// undo ends first, as it ends its own.
    /// </summary>
    public TimelineEditor? Owner { get; init; }

    public bool Undo() => gesture == TimelineGesture.None && (Owner != null ? Owner.Undo() : LinkedUndo());

    public bool Redo() => gesture == TimelineGesture.None && (Owner != null ? Owner.Redo() : LinkedRedo());

    /// <summary>
    /// Makes <paramref name="doc"/> current as one undo step; false when it is the current one. An edit
    /// that took away the last face of the timeline's expression library drops the library too.
    /// </summary>
    public bool Commit(TimelineDocument doc)
    {
        if (gesture != TimelineGesture.None || ReferenceEquals(doc, Document))
            return false;
        History.Commit(TimelineEdits.ReleasePack(Document, doc, ResidentMotions), pendingLink);
        return true;
    }

    /// <summary>Makes <paramref name="doc"/> current within the last undo step (<see cref="TimelineHistory.Amend"/>); false when it is the current one.</summary>
    public bool Amend(TimelineDocument doc)
    {
        if (gesture != TimelineGesture.None || ReferenceEquals(doc, Document))
            return false;
        amending = true;
        try { History.Amend(TimelineEdits.ReleasePack(Document, doc, ResidentMotions)); }
        finally { amending = false; }
        return true;
    }

    /// <summary>
    /// Makes <paramref name="doc"/> current in place, with no undo step and redo kept (<see cref="TimelineHistory.Refresh"/>): a penetration
    /// layer's stroke hits placed anew. False when it is the current one or a gesture runs.
    /// </summary>
    public bool Refresh(TimelineDocument doc)
    {
        if (gesture != TimelineGesture.None || History.InGesture || ReferenceEquals(doc, Document))
            return false;
        amending = true;
        try { History.Refresh(doc); }
        finally { amending = false; }
        return true;
    }

    /// <summary>
    /// Whether the timeline is still <paramref name="since"/>, or only amends (<see cref="Amend"/>) changed it since: no edit, undo, redo
    /// or load did.
    /// </summary>
    public bool Unedited(TimelineDocument since) => sinceEdit.Any(doc => ReferenceEquals(doc, since));

    /// <summary>
    /// Adds events built for an Add and selects them; false with <see cref="LastError"/> when refused.
    /// Events that would start past the end move back together, so an add at the end still plays.
    /// With <paramref name="switchPack"/> (a <see cref="ChoosePack"/> that switches) the timeline takes
    /// <paramref name="pack"/> in place of its expression library in the same undo step, and says so in
    /// <see cref="LastNotice"/>; so does an add that brings faces from a second set (<see cref="MixedFaces"/>).
    /// </summary>
    public bool Add(IEnumerable<TimelineEvent> events, string? pack, bool switchPack = false)
    {
        LastError = null;
        LastNotice = null;
        var switched = switchPack && !string.IsNullOrEmpty(pack) && !string.Equals(pack, Document.FacePack, StringComparison.OrdinalIgnoreCase);
        var doc = switched ? TimelineEdits.SwitchPack(Document, pack!) : Document;
        var mixedBefore = Mixed(Document);
        var added = events.ToList();
        var shift = TimelineEdits.FitShift(doc, added);
        if (shift != 0)
            added = added.ConvertAll(ev => ev with { Start = ev.Start + shift });
        var next = TimelineEdits.Add(doc, added, pack, out var created, out var error, ResidentMotions);
        LastError = error;
        // A switched library alone is no add. A prop from a mod takes Summon 0, moving a vanilla one over it in the same step.
        if (created.IsDefaultOrEmpty || Slotted(doc, next) is not { } slotted || !Commit(slotted))
            return false;
        SelectKeys(created);
        if (switched)
            LastNotice = TimelineEdits.PackSwitched(pack!);
        else if (!mixedBefore && Mixed(Document))
            LastNotice = TimelineEdits.PacksMixed(MixedLibraryName());
        return true;
    }

    /// <summary>Whether <paramref name="doc"/>'s faces come from more than one set (<see cref="TimelineEdits.FromOtherPack"/>).</summary>
    private bool Mixed(TimelineDocument doc) => Events(doc).Any(ev => TimelineEdits.FromOtherPack(doc, ev, ResidentMotions));

    /// <summary>
    /// Sets the length as one undo step: with <see cref="PlayOnLength"/> the motion plays again or its end is cut (past 10 minutes
    /// nothing changes, and <see cref="LastNotice"/> says why), else it stretches, scaling the events when <see cref="ScaleEvents"/> is on.
    /// </summary>
    public bool SetLength(int frames)
    {
        if (FixedLength || Document.Face != null)
            return false;
        LastNotice = null;
        if (!PlayOnLength)
        {
            var scale = ScaleEvents;
            var stretched = Waited(TimelineEdits.SetLength(Document, frames, scale, loaded, KeyPlan, out var refused), refused);
            return Carry(Document, stretched, (on, doc, keys) => new(TimelineEdits.SetLength(doc, frames, scale, on.loaded, keys, out var no), Refused: no),
                () => Commit(stretched));
        }
        if (frames > TimelineDocument.MaxLength)
        {
            LastNotice = TimelineWindowViews.RepeatTooLong;
            return false;
        }
        if (CutEdits.TooManyParts(Document, frames))
        {
            LastNotice = TimelineWindowViews.RepeatTooManyParts;
            return false;
        }
        var played = Waited(CutEdits.PlayOn(Document, frames, out var removed, KeyPlan), removed.Refused);
        return Carry(Document, played, (_, doc, keys) => CutEdits.TooManyParts(doc, frames)
                ? new(doc, Limit: CutLimit.Parts)
                : new(CutEdits.PlayOn(doc, frames, out var cut, keys), cut),
            () => Cutting(played, removed));
    }

    /// <summary>Puts a motion from Blender in place of the clip's, as one undo step (see <see cref="TimelineEdits.ReplaceMotion"/>).</summary>
    public bool ReplaceMotion(MotionReplacement replacement) =>
        !FixedLength && Document.Face == null && Commit(TimelineEdits.ReplaceMotion(Document, replacement, ScaleEvents, loaded));

    /// <summary>A clip appended to the timeline (<see cref="TimelineEdits.AppendMotion"/>), as one undo step: events stay put. The blend before it, if any, is selected.</summary>
    public bool AppendMotion(MotionReplacement replacement, AppendedBlend? blend = null)
    {
        if (FixedLength || Document.Face != null || !Commit(TimelineEdits.AppendMotion(Document, replacement, loaded, blend)))
            return false;
        if (blend != null && Document.Cuts is { Parts.Length: > 1 })
            SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        return true;
    }

    /// <summary>A moving face's new length, as one undo step; a still face gets one only through a hold (<see cref="HoldFace"/>).</summary>
    public bool SetFaceLength(int frames) =>
        Document.Face is { Still: false } && frames > TimelineDocument.PoseFrames &&
        Commit(MotionEdits.FaceLength(Document, frames, MotionFrames, FaceMotion));

    /// <summary>
    /// A face's motion held as <paramref name="held"/> (its first frame, still or for a moving face's length), as one undo
    /// step: the face takes its length and keeps its layers.
    /// </summary>
    public bool HoldFace(MotionReplacement held) =>
        Document.Face != null && Commit(MotionEdits.FaceLength(Document with { Replacement = held }, held.Frames, MotionFrames, FaceMotion));

    /// <summary>
    /// Starts a face from the neutral face (<paramref name="neutral"/>), as one undo step: the rest face becomes its
    /// motion and a pose layer over the face, selected, takes the keys that build the new face.
    /// </summary>
    public bool NeutralFace(MotionReplacement neutral)
    {
        if (Document.Face is not { } face)
            return false;
        LastError = null;
        var held = MotionEdits.FaceLength(Document with { Replacement = neutral, Motion = [] }, neutral.Frames, MotionFrames, FaceMotion);
        var next = MotionEdits.Add(held, MotionLayerKind.Pose, face.Anchor, face.Anchor + Math.Max(TimelineDocument.MinLength, held.Face!.Frames),
            out var key, out var error);
        LastError = error;
        if (!Commit(error == null ? next : held))
            return false;
        if (error == null)
            SelectLayer(key);
        return true;
    }

    /// <summary>
    /// Starts the clip from a still pose, as one undo step: the pose becomes its motion and a pose layer over
    /// the whole clip, selected, takes the keys that build the new motion.
    /// </summary>
    public bool HoldStill(MotionReplacement still)
    {
        if (FixedLength || Document.Face != null)
            return false;
        LastError = null;
        var held = TimelineEdits.ReplaceMotion(Document, still, ScaleEvents, loaded);
        var next = MotionEdits.Add(held, MotionLayerKind.Pose, 0, Math.Max(TimelineDocument.MinLength, held.Length), out var key, out var error);
        LastError = error;
        if (!Commit(error == null ? next : held))
            return false;
        if (error == null)
            SelectLayer(key);
        return true;
    }

    /// <summary>Goes back to the clip's own motion, as one undo step; a mirrored one through <paramref name="flip"/>, its layers mirrored back.</summary>
    public bool DropReplacement(MotionFlip? flip = null) => !FixedLength && Document.Face == null &&
        Commit(TimelineEdits.DropReplacement(flip != null ? MirrorEdits.Unmirror(Document, flip) : Document, ScaleEvents, loaded));

    /// <summary>Plays the clip mirrored, its bone layers changed to match, as one undo step (<see cref="MirrorEdits.Mirror"/>).</summary>
    public bool Mirror(MotionReplacement mirrored, MotionFlip flip) =>
        !FixedLength && Document.Face == null && Commit(MirrorEdits.Mirror(Document, mirrored, flip));

    /// <summary>Plays the clip as it was before <see cref="Mirror"/>, with the edits made since, as one undo step.</summary>
    public bool Unmirror(MotionFlip flip) => Commit(MirrorEdits.Unmirror(Document, flip));

    /// <summary>Moves <paramref name="props"/> of a mirrored clip to the other hand, as one undo step.</summary>
    public bool MirrorProps(IReadOnlyList<StayedProp> props) => Commit(MirrorEdits.MoveProps(Document, props));

    // Cuts.

    /// <summary>Cuts the motion at the playhead, as one undo step.</summary>
    public bool CutAtPlayhead() => CutAt(playhead);

    /// <summary>Cuts the motion at <paramref name="frame"/>, as one undo step.</summary>
    public bool CutAt(int frame)
    {
        var next = CutEdits.CutAt(Document, frame);
        return Carry(Document, next, (_, doc, _) => new(CutEdits.CutAt(doc, frame)), () => Commit(next));
    }

    /// <summary>Removes from the start of the part under the playhead to the playhead, as one undo step.</summary>
    public bool RemoveBeforePlayhead() => RemoveBefore(playhead);

    /// <summary>Removes from the playhead to the end of the part under it, as one undo step: "end the clip here" on the last part.</summary>
    public bool RemoveAfterPlayhead() => RemoveAfter(playhead);

    /// <summary>Removes from the start of the part under <paramref name="frame"/> to it, as one undo step.</summary>
    public bool RemoveBefore(int frame)
    {
        var cuts = CutEdits.CutsOf(Document);
        var part = cuts.PartAt(frame, Document.Length);
        return RemoveRange(TimelineSnap.Round(cuts.PartStart(part, Document.Length)), frame);
    }

    /// <summary>Removes from <paramref name="frame"/> to the end of the part under it, as one undo step.</summary>
    public bool RemoveAfter(int frame)
    {
        var cuts = CutEdits.CutsOf(Document);
        var part = cuts.PartAt(frame, Document.Length);
        return RemoveRange(frame, TimelineSnap.Round(cuts.PartEnd(part, Document.Length)));
    }

    /// <summary>Keeps only output frames <paramref name="from"/> up to <paramref name="to"/>, as one undo step (see <see cref="CutEdits.KeepRange"/>).</summary>
    public bool KeepOnly(int from, int to)
    {
        LastNotice = null;
        var next = Waited(CutEdits.KeepRange(Document, from, to, out var removed, KeyPlan), removed.Refused);
        if (!Carry(Document, next, (_, doc, keys) => new(CutEdits.KeepRange(doc, from, to, out var cut, keys), cut), () => Cutting(next, removed)))
            return false;
        Playhead = 0;
        return true;
    }

    /// <summary>Removes the selected part, as one undo step.</summary>
    public bool RemoveSelectedPart()
    {
        LastNotice = null;
        if (SelectedCut is not { Target: TimelineCutTarget.Part, Index: var part })
            return false;
        var next = Waited(CutEdits.RemovePart(Document, part, out var removed, KeyPlan), removed.Refused);
        if (!Carry(Document, next, (_, doc, keys) => new(CutEdits.RemovePart(doc, part, out var cut, keys), cut), () => Cutting(next, removed)))
            return false;
        SelectedCut = null;
        return true;
    }

    /// <summary>Turns the selected part into a blend part, or a blend part back into its own motion, as one undo step.</summary>
    public bool ToggleSelectedBlend()
    {
        LastNotice = null;
        if (SelectedCut is not { Target: TimelineCutTarget.Part, Index: var part })
            return false;
        var cuts = CutEdits.CutsOf(Document);
        if (part >= cuts.Parts.Length)
            return false;
        var blend = !cuts.Parts[part].Blend;
        var next = Waited(CutEdits.SetBlend(Document, part, blend, out var removed, KeyPlan), removed.Refused);
        return Carry(Document, next, (_, doc, keys) => new(CutEdits.SetBlend(doc, part, blend, out var cut, keys), cut), () => Commit(next));
    }

    /// <summary>How blend part <paramref name="part"/> goes from pose to pose, as one undo step (see <see cref="CutEdits.SetTransition"/>).</summary>
    public bool SetTransition(int part, bool natural, FirstStep first)
    {
        LastNotice = null;
        var next = CutEdits.SetTransition(Document, part, natural, first);
        return Carry(Document, next, (_, doc, _) => new(CutEdits.SetTransition(doc, part, natural, first)), () => Commit(next));
    }

    /// <summary>
    /// Makes blend part <paramref name="part"/> <paramref name="frames"/> frames long, moving what follows: live during a field edit,
    /// else one undo step. A field edit sets it from the document the edit began on, so a shorter number typed on the way doesn't
    /// remove the events and keys it passes over. With <paramref name="atLeast"/> it never comes out shorter (see <see cref="CutEdits.SetBlendLength"/>).
    /// </summary>
    public bool SetBlendLength(int part, int frames, bool atLeast = false)
    {
        LastNotice = null;
        var from = History.GestureStart ?? Document;
        var next = Waited(CutEdits.SetBlendLength(from, part, frames, out var removed, CutKeys(from), atLeast), removed.Refused);
        return Carry(from, next, (_, doc, keys) => new(CutEdits.SetBlendLength(doc, part, frames, out var cut, keys, atLeast), cut), () => Stretching(next, removed));
    }

    /// <summary>
    /// Makes part <paramref name="part"/> play over <paramref name="frames"/> output frames, moving what follows: live during a field
    /// edit, else one undo step. A field edit sets it from the document the edit began on, so each keystroke replaces the last
    /// one's stretch instead of stretching its keys and events again.
    /// </summary>
    public bool SetPartLength(int part, int frames)
    {
        LastNotice = null;
        var from = History.GestureStart ?? Document;
        var next = Waited(CutEdits.SetPartLength(from, part, frames, out var removed, CutKeys(from)), removed.Refused);
        return Carry(from, next, (_, doc, keys) => new(CutEdits.SetPartLength(doc, part, frames, out var cut, keys), cut), () => Stretching(next, removed));
    }

    /// <summary>Plays part <paramref name="part"/> at normal speed again (stretch exactly 1), moving what follows, as one undo step.</summary>
    public bool ResetPartSpeed(int part)
    {
        LastNotice = null;
        var next = Waited(CutEdits.ResetPartSpeed(Document, part, out var removed, KeyPlan), removed.Refused);
        return Carry(Document, next, (_, doc, keys) => new(CutEdits.ResetPartSpeed(doc, part, out var cut, keys), cut), () => Stretching(next, removed));
    }

    /// <summary>Applies a part's new speed or blend length (see <see cref="Change"/>) and remembers what it merged or removed.</summary>
    private bool Stretching(TimelineDocument next, CutRemoval removed)
    {
        if (!Change(next))
            return false;
        LastRemoval = removed is { Events: 0, Keys: 0 } ? null : removed;
        return true;
    }

    /// <summary>Removes output frames <paramref name="from"/> up to <paramref name="to"/>, as one undo step.</summary>
    public bool RemoveRange(int from, int to)
    {
        LastNotice = null;
        var next = Waited(CutEdits.RemoveRange(Document, from, to, out var removed, KeyPlan), removed.Refused);
        return Carry(Document, next, (_, doc, keys) => new(CutEdits.RemoveRange(doc, from, to, out var cut, keys), cut), () => Cutting(next, removed));
    }

    /// <summary>
    /// Plays output frames <paramref name="from"/> up to <paramref name="to"/> again right after them, copying their events and keys
    /// with <paramref name="copy"/>, as one undo step. Past 10 minutes or the most parts nothing changes, and <see cref="LastNotice"/> says why.
    /// </summary>
    public bool Repeat(int from, int to, bool copy)
    {
        LastNotice = null;
        var next = CutEdits.Repeat(Document, from, to, to, copy, out var removed, out var limit, KeyPlan);
        LastNotice = LimitNotice(limit);
        next = Waited(next, removed.Refused);
        // Copied props from mods take Summon 0 as added ones do.
        if (copy)
        {
            if (Slotted(Document, next) is not { } slotted)
                return false;
            next = slotted;
        }
        return Carry(Document, next, (_, doc, keys) => Repeated(doc, CutEdits.Repeat(doc, from, to, to, copy, out var cut, out var stop, keys), cut, stop, copy),
            () => Cutting(next, removed));
    }

    /// <summary>
    /// Plays the selected part again right after itself, exactly its frames and without copying events or keys, as one undo step.
    /// Past 10 minutes or the most parts nothing changes, and <see cref="LastNotice"/> says why.
    /// </summary>
    public bool RepeatSelectedPart()
    {
        LastNotice = null;
        if (SelectedCut is not { Target: TimelineCutTarget.Part, Index: var part })
            return false;
        var next = CutEdits.RepeatPart(Document, part, out var removed, out var limit, KeyPlan);
        LastNotice = LimitNotice(limit);
        next = Waited(next, removed.Refused);
        return Carry(Document, next, (_, doc, keys) => new(CutEdits.RepeatPart(doc, part, out var cut, out var stop, keys), cut, stop), () => Cutting(next, removed));
    }

    private static string? LimitNotice(CutLimit limit) => limit switch
    {
        CutLimit.Length => TimelineWindowViews.RepeatTooLong,
        CutLimit.Parts => TimelineWindowViews.RepeatTooManyParts,
        _ => null,
    };

    /// <summary>Sets join <paramref name="index"/>'s blend: live during a field edit, else one undo step.</summary>
    public bool SetJoin(int index, MotionJoin join)
    {
        var from = FieldStart;
        var next = CutEdits.SetJoin(from, index, join);
        return Carry(from, next, (_, doc, _) => new(CutEdits.SetJoin(doc, index, join)), () => Change(next));
    }

    /// <summary>Sets the loop seam's blend, or removes it with null, on a clip that loops: live during a field edit, else one undo step.</summary>
    public bool SetSeam(MotionJoin? seam)
    {
        if (!Loops)
            return false;
        var from = FieldStart;
        var next = CutEdits.SetSeam(from, seam);
        return Carry(from, next, (on, doc, _) => OnLoop(on, doc, () => CutEdits.SetSeam(doc, seam)), () => Change(next));
    }

    /// <summary>
    /// Sets over how many frames the loop's seam eases (0: none) and, unless null, whether at the end, on a clip
    /// that loops: live during a field edit, else one undo step.
    /// </summary>
    public bool SetEase(int frames, bool? atEnd = null)
    {
        if (!Loops)
            return false;
        var from = FieldStart;
        var next = CutEdits.SetEase(from, frames, atEnd);
        return Carry(from, next, (on, doc, _) => OnLoop(on, doc, () => CutEdits.SetEase(doc, frames, atEnd)), () => Change(next));
    }

    /// <summary>
    /// Whether the sound <paramref name="eventKey"/>, which plays across a cut, is cut with the motion
    /// (true), left whole (false) or not decided (null), as one undo step.
    /// </summary>
    public bool SetSoundCut(string eventKey, bool? cut)
    {
        var doc = Document;
        var cuts = doc.SoundCuts;
        if (cuts.TryGetValue(eventKey, out var was) ? was == cut : cut == null)
            return false;
        return Commit(doc with { SoundCuts = cut is { } value ? cuts.SetItem(eventKey, value) : cuts.Remove(eventKey) });
    }

    /// <summary>Selects a part, join or the seam of the cut motion; the event and layer selection clears.</summary>
    public void SelectCut(TimelineCutSelection? cut)
    {
        selected.Clear();
        Primary = null;
        ClearLayerSelection();
        SelectedCut = cut;
    }

    /// <summary>
    /// Selects the join or seam blend that was clicked, or when its body is clicked while it is already
    /// selected, the part under the pointer, so a short part its blends cover can still be picked.
    /// </summary>
    public void ClickBlend(TimelineHit hit)
    {
        var blend = hit.Part is TimelinePart.Join or TimelinePart.JoinEdge
            ? new TimelineCutSelection(TimelineCutTarget.Join, hit.Cut)
            : new TimelineCutSelection(TimelineCutTarget.Seam, -1);
        var doc = Document;
        var under = hit.Part is TimelinePart.Join or TimelinePart.Seam && SelectedCut == blend && hit.Frame >= 0 && hit.Frame <= doc.Length;
        SelectCut(under ? new TimelineCutSelection(TimelineCutTarget.Part, CutEdits.CutsOf(doc).PartAt(hit.Frame, doc.Length)) : blend);
    }

    /// <summary>
    /// The Motion keys layer's plan for a cut of <paramref name="doc"/>: <see cref="KeyPlan"/> for the document shown, and for a drag
    /// or field edit that cuts from the document it began on every step, the plan that document had (the previews' markers aren't searched).
    /// </summary>
    private MotionKeyPlan? CutKeys(TimelineDocument doc)
    {
        if (cutKeys is { } known && ReferenceEquals(known.Doc, doc))
            return known.Plan;
        if (!ReferenceEquals(doc, Document) || KeyPlan is not { } plan)
            return null;
        cutKeys = (doc, plan);
        return plan;
    }

    /// <summary>
    /// <paramref name="next"/>, a cut or length change; when the Motion keys layer refused it (<see cref="CutEdits.KeysRefusal"/>), says
    /// why, <paramref name="refused"/>, in <see cref="LastNotice"/>.
    /// </summary>
    private TimelineDocument Waited(TimelineDocument next, string? refused)
    {
        if (refused != null)
            LastNotice = refused;
        return next;
    }

    /// <summary>Commits a cut and remembers what it removed with it.</summary>
    private bool Cutting(TimelineDocument next, CutRemoval removed)
    {
        if (!Commit(next))
            return false;
        LastRemoval = removed;
        return true;
    }

    /// <summary>Keeps the face <paramref name="key"/> on, or stops keeping it (see <see cref="TimelineEdits.Keep"/>).</summary>
    public bool Keep(string key, bool keep) => Commit(TimelineEdits.Keep(Document, key, keep, motionFrames));

    /// <summary>Deletes the selected events that can go; a selected stroke hit takes every hit of its layer off, clearing its sound (<see cref="StrokeHits.Release"/>).</summary>
    public bool DeleteSelection() => Commit(TimelineEdits.Delete(StrokeHits.Release(Document, selected), selected));

    /// <summary>
    /// Adds lips made from the sound <paramref name="soundKey"/> (<see cref="LipSyncLinks"/>) as one undo step and selects them;
    /// false when it can't get them.
    /// </summary>
    public bool AddLipSync(string soundKey)
    {
        if (TimelineEdits.Find(Document, soundKey) is not { } sound)
            return false;
        var next = LipSyncLinks.Add(Document, sound, History.SoundFrames?.Invoke(sound) ?? 0, out var key);
        if (key == null || !Commit(next))
            return false;
        SelectKeys([key]);
        return true;
    }

    /// <summary>
    /// Copies the selected editable events right after themselves, or as late as the clip lets them start, and selects the copies; when that
    /// is where they already are, nothing changes and <see cref="LastNotice"/> says so. Lips made from a sound don't copy.
    /// </summary>
    public bool DuplicateSelection()
    {
        LastNotice = null;
        var doc = Document;
        var rows = Layout;
        int first = int.MaxValue, end = int.MinValue;
        var events = Events(doc);
        for (var index = 0; index < events.Length; index++)
            if (selected.Contains(events[index].Key) && Duplicable(events[index]))
            {
                first = Math.Min(first, events[index].Start);
                end = Math.Max(end, rows.EndOf(index));
            }
        if (first == int.MaxValue)
            return false;
        var next = TimelineEdits.Duplicate(doc, selected, end - first, out var created);
        if (Events(next).Where(ev => created.Contains(ev.Key)).Min(ev => ev.Start) == first)
        {
            LastNotice = "No room after it.";
            return false;
        }
        if (Slotted(doc, next) is not { } slotted || !Commit(slotted))
            return false;
        SelectKeys(created);
        return true;
    }

    /// <summary>Whether <see cref="DuplicateSelection"/> has something to copy: a selected editable event that isn't lips made from a sound.</summary>
    public bool CanDuplicateSelection => Events(Document).Any(ev => selected.Contains(ev.Key) && Duplicable(ev));

    private static bool Duplicable(TimelineEvent ev) => TimelineEdits.CanEdit(ev) && ev.LipsOf == null && ev.HitsOf == null;

    /// <summary>Keeps the selected editable events, relative to the earliest, for <see cref="Paste"/>. Lips made from a sound stay behind.</summary>
    public bool Copy()
    {
        var copied = Events(Document).Where(ev => selected.Contains(ev.Key) && TimelineEdits.CanEdit(ev) && ev.LipsOf == null && ev.HitsOf == null).ToList();
        if (copied.Count == 0)
            return false;
        var first = copied.Min(ev => ev.Start);
        // The last copy is what Ctrl+V pastes, even with a layer selected.
        keyClipboard = null;
        clipboard = [.. copied.Select(ev => ev with { Start = ev.Start - first })];
        clipboardLoaded = loaded;
        // Lips from a library need it as a face does; those the face always has loaded don't.
        clipboardPack = copied.Any(ev => ev.Lane == TimelineLane.Expression || TimelineEdits.FromPack(Document, ev, ResidentMotions)) ? Document.FacePack : null;
        clipboardImports = Imports is { } imports
            ? [.. copied.Select(ev => ev.Path).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => imports.GetValueOrDefault(path)).OfType<TimelineImport>()]
            : [];
        var sounds = copied.Select(TimelineSoundKey.Of).ToHashSet();
        clipboardSounds = Document.SoundEdits.Where(pair => sounds.Contains(pair.Key)).ToImmutableDictionary();
        return true;
    }

    /// <summary>
    /// The workspace's imported files by game path (<see cref="TimelineSession.Imports"/>): <see cref="Copy"/> takes those the copied
    /// events play, and <see cref="Paste"/> adds them here when this workspace doesn't have them. Null keeps the paths only.
    /// </summary>
    public Dictionary<string, TimelineImport>? Imports { get; set; }

    /// <summary>Pastes the copied events at the playhead (earlier if they would start past the end) and selects them.</summary>
    public bool Paste()
    {
        if (clipboard.IsEmpty)
            return false;
        // Copied from another clip (or before a save reloaded this one), the entries they name are
        // not this document's: those copies are built like new ones, and a pin names that
        // document's alternatives, so they play any. Pasted into the same clip, a sound or effect follows what was copied.
        var same = ReferenceEquals(clipboardLoaded, loaded);
        var doc = Document;
        if (!Add(clipboard.Select(ev => same ? ev with { Start = ev.Start + playhead, Follows = PastedFollows(doc, ev) }
                : ev with { Start = ev.Start + playhead, Key = "", CloneOf = null, Pin = null, Follows = null }), clipboardPack))
            return false;
        // Into another actor's timeline, a sound or effect imported in the one it was copied from comes too.
        if (Imports is { } imports)
            foreach (var import in clipboardImports)
                imports.TryAdd(import.GamePath, import);
        if (!same)
            PasteSounds(doc);
        return true;
    }

    /// <summary>
    /// After a paste into <paramref name="before"/>, another document than the one copied from: the copied sounds' changes come along in the
    /// paste's undo step where nothing in it played or changed that sound. Changes that add or replace sounds stay behind, as their files
    /// aren't copied. <see cref="LastNotice"/> says when some stayed.
    /// </summary>
    private void PasteSounds(TimelineDocument before)
    {
        var edits = Document.SoundEdits;
        var left = false;
        foreach (var (key, edit) in clipboardSounds)
        {
            if (before.SoundEdits.TryGetValue(key, out var own))
                left |= !own.Equals(edit);
            else if (Events(before).Any(ev => TimelineSoundKey.Of(ev) == key) || edit.Alternatives.IsDefault || edit.Alternatives.Any(a => a.Import != null))
                left = true;
            else
                edits = edits.Add(key, edit);
        }
        if (edits != Document.SoundEdits)
            Amend(Document with { SoundEdits = edits });
        if (left)
            LastNotice = "The sound's changes weren't pasted.";
    }

    /// <summary>
    /// What a paste of <paramref name="copied"/> follows: what a copy of it would, while that event still plays as it did when copied.
    /// An undo brings back an older next key, so the event now under that key can be another one; then the paste is on its own.
    /// </summary>
    private static string? PastedFollows(TimelineDocument doc, TimelineEvent copied) =>
        TimelineCopies.FollowsFor(copied) is { } key && TimelineEdits.Find(doc, key) is { } now && now.Magic == copied.Magic && now.Path == copied.Path &&
        now.Duration == copied.Duration && SameValues(now.Values, copied.Values) && Equals(now.Look, copied.Look) && now.Pin == copied.Pin ? key : null;

    private static bool SameValues(ImmutableDictionary<string, double>? a, ImmutableDictionary<string, double>? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value));

    /// <summary>Makes the copy <paramref name="key"/> an event on its own (see <see cref="TimelineCopies"/>), as one undo step.</summary>
    public bool Unlink(string key) => Commit(TimelineCopies.Unlink(Document, key));

    // Properties panel and context menu.

    /// <summary>A properties field became active: its changes until <see cref="EndFieldEdit"/> make one undo step.</summary>
    public void BeginFieldEdit()
    {
        // A spread that changed nothing leaves the document as it was, but the picks may have changed since.
        spreadFrom = null;
        if (gesture == TimelineGesture.None)
            History.Begin();
    }

    /// <summary>The properties field was left.</summary>
    public void EndFieldEdit()
    {
        if (gesture == TimelineGesture.None)
            EndOpenEdit();
    }

    /// <summary>
    /// The properties panel's start for a selection of several events: they all move, as a drag
    /// moves them, so the primary one starts at <paramref name="frame"/>. Live during a field edit,
    /// else one undo step. False when nothing moved or a drag is running.
    /// </summary>
    public bool MoveSelectionStart(int frame)
    {
        if (gesture != TimelineGesture.None || PrimaryEvent is not { } primary)
            return false;
        var next = TimelineEdits.Move(Document, selected, frame - primary.Start);
        if (ReferenceEquals(next, Document) || Slotted(FieldStart, next) is not { } slotted)
            return false;
        next = slotted;
        if (History.InGesture)
            History.Preview(next);
        else
            History.Commit(next);
        return true;
    }

    /// <summary>
    /// A properties-panel change to the event with <paramref name="ev"/>'s key, as far as its access
    /// allows (see <see cref="TimelineEdits.Replace"/>): live during a field edit, else one undo step.
    /// A prop summon's new length takes its parts along (<see cref="TimelineEdits.ResizeGroup"/>), from
    /// where they were when the field edit began, so typing through a short length squeezes nothing;
    /// its new start moves them all. False when nothing changed or a drag is running.
    /// </summary>
    public bool Replace(TimelineEvent ev)
    {
        if (gesture != TimelineGesture.None)
            return false;
        var next = TimelineEdits.Replace(Document, ev, motionFrames);
        if (TimelineEdits.Find(Document, ev.Key) is { } old && TimelineEdits.IsGroupSummon(old) && TimelineEdits.CanResize(old) &&
            ev.Duration != old.Duration && (History.InGesture ? History.GestureStart : Document) is { } from &&
            TimelineEdits.Find(from, ev.Key) is { } began && began.Group == old.Group)
            next = TimelineEdits.ResizeGroup(TimelineEdits.Replace(from, ev with { Duration = began.Duration }, motionFrames), ev.Key, false,
                Math.Max(1, ev.Duration) - began.Duration);
        // A new start moves its parts along, as dragging its left edge does.
        else if (TimelineEdits.Find(Document, ev.Key) is { } moved && TimelineEdits.IsGroupSummon(moved) && ev.Start != moved.Start &&
                 (History.InGesture ? History.GestureStart : Document) is { } origin && TimelineEdits.Find(origin, ev.Key) is { } first &&
                 first.Group == moved.Group)
            next = TimelineEdits.Move(TimelineEdits.Replace(origin, ev with { Start = first.Start }, motionFrames), GroupOf(origin, ev.Key),
                ev.Start - first.Start);
        if (ReferenceEquals(next, Document) || Slotted(FieldStart, next) is not { } slotted)
            return false;
        next = TimelineEdits.ReleasePack(Document, slotted, ResidentMotions);
        if (History.InGesture)
            History.Preview(next);
        else
            History.Commit(next);
        return true;
    }

    /// <summary>
    /// The expression library a face from <paramref name="packs"/> comes from here (see
    /// <see cref="TimelineEdits.ChoosePack"/>); <paramref name="except"/> is the event it would replace.
    /// </summary>
    public TimelinePackChoice ChoosePack(ImmutableArray<string> packs, string? except = null) =>
        TimelineEdits.ChoosePack(Document, packs, ResidentMotions, MotionPacks, except);

    /// <summary>
    /// Gives a face event another motion, from <paramref name="choice"/>'s library: a library the
    /// timeline doesn't load yet comes with it in the same undo step, and a switch says so in
    /// <see cref="LastNotice"/>; a face from a second set keeps it as its own (<see cref="TimelinePackChoice.Mixes"/>).
    /// False when nothing changed or a drag is running.
    /// </summary>
    public bool ReplaceFace(TimelineEvent ev, TimelinePackChoice choice)
    {
        LastNotice = null;
        if (choice.Pack is not { } pack || string.Equals(pack, Document.FacePack, StringComparison.OrdinalIgnoreCase))
            return Replace(ev with { Pack = null });
        var mixedBefore = Mixed(Document);
        var doc = choice.Switches ? TimelineEdits.SwitchPack(Document, pack)
            : choice.Mixes ? Document
            : Document with { FacePack = pack };
        if (!Commit(TimelineEdits.Replace(doc, ev with { Pack = choice.Mixes ? pack : null }, motionFrames)))
            return false;
        if (choice.Switches)
            LastNotice = TimelineEdits.PackSwitched(pack);
        else if (!mixedBefore && Mixed(Document))
            LastNotice = TimelineEdits.PacksMixed(MixedLibraryName());
        return true;
    }

    /// <summary>
    /// Sets or drops the changes to the sound <paramref name="key"/> (see <see cref="TimelineEdits.SetSound"/>):
    /// live during a field edit, else one undo step. False when nothing changed or a drag is running.
    /// </summary>
    public bool SetSound(TimelineSoundKey key, TimelineSoundEdit? edit)
    {
        if (gesture != TimelineGesture.None)
            return false;
        var next = TimelineEdits.SetSound(Document, key, edit);
        if (ReferenceEquals(next, Document))
            return false;
        if (History.InGesture)
            History.Preview(next);
        else
            History.Commit(next);
        return true;
    }

    /// <summary>
    /// A right click on <paramref name="hit"/>, before the widget opens its menu: an event outside the
    /// selection becomes the selection, so the menu acts on what it was opened on, while one inside
    /// keeps it. Returns the whole frame under the pointer, snapped, for "add here" or "set length here".
    /// </summary>
    public int ContextMenu(TimelineHit hit, bool alt = false)
    {
        if (gesture == TimelineGesture.None && hit.OnEvent && TimelineEdits.Find(Document, hit.Key) != null)
        {
            if (selected.Contains(hit.Key!))
                Primary = hit.Key;
            else
                SelectOnly(hit.Key!);
        }
        else if (gesture == TimelineGesture.None && hit.OnKey && IsPicked(hit.Layer!, hit.KeyFrame, hit.Part == TimelinePart.BoneKey ? hit.Bone : null))
            (SelectedKey, SelectedBone) = (hit.KeyFrame, hit.Part == TimelinePart.BoneKey ? hit.Bone : null);
        else if (gesture == TimelineGesture.None && hit.OnKey && IsPicked(hit.Layer!, hit.KeyFrame))
            (SelectedKey, SelectedBone) = (hit.KeyFrame, null);
        else if (gesture == TimelineGesture.None && hit.OnLayer)
            SelectLayer(hit.Layer!, hit.OnKey ? hit.KeyFrame : null, hit.Part == TimelinePart.BoneKey ? hit.Bone : null);
        else if (gesture == TimelineGesture.None && hit.Part is TimelinePart.BoneLane or TimelinePart.Legend && hit.Layer != null)
            SelectLayer(hit.Layer);
        else if (gesture == TimelineGesture.None && hit.Part is TimelinePart.ClipPart or TimelinePart.ClipLeft or TimelinePart.ClipRight && hit.Cut >= 0)
            SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, hit.Cut));
        return SnappedFrame(hit.Frame, alt);
    }

    /// <summary>
    /// <paramref name="frame"/> as a whole frame from 0 on, pulled to 0, the length, the playhead and
    /// every event's start and end when the magnet is on; for adding at the pointer (double click).
    /// </summary>
    public int SnappedFrame(float frame, bool alt = false) =>
        Math.Max(0, TimelineSnap.Snap(frame, TimelineSnap.Targets(Document, playhead), SnapTolerance, View.Scale, Snap && !alt, out _));

    /// <summary>Moves the selection by <paramref name="delta"/> frames as one undo step.</summary>
    public bool Nudge(int delta) => Slotted(Document, TimelineEdits.Move(Document, selected, delta)) is { } next && Commit(next);

    /// <summary>The document a field edit started from, else the current one: what an edit's summons are judged against.</summary>
    private TimelineDocument FieldStart => History.InGesture && History.GestureStart is { } began ? began : Document;

    /// <summary>
    /// <paramref name="next"/>, an add, move or resize of <paramref name="before"/>, with props from mods on Summon 0
    /// (<see cref="TimelineEdits.ModPropSlots"/>); null with <see cref="LastError"/> when refused.
    /// </summary>
    private TimelineDocument? Slotted(TimelineDocument before, TimelineDocument next)
    {
        var slotted = TimelineEdits.ModPropSlots(before, next, out var error);
        if (error == null)
            return slotted;
        LastError = error;
        return null;
    }

    /// <summary>
    /// Alt+arrows on a selected layer: moves its selected key (or the selected bone's value in it, or its selected mouth shape), else
    /// the whole layer, as one undo step.
    /// </summary>
    private bool NudgeLayer(string key, int step)
    {
        if (SelectedMouthKey is { } mouthFrame)
        {
            if (!Commit(MotionEdits.MoveMouthKey(Document, key, mouthFrame, mouthFrame + step, out var mouthTo)))
                return false;
            SelectedMouthKey = mouthTo;
            return true;
        }
        if (SelectedKey is not { } frame)
            return Commit(MotionEdits.Move(Document, key, step));
        // The commit drops a pick whose frame moved, so the bone is kept from before it.
        var selectedBone = SelectedBone;
        if (IsMotionKeys(Document, key))
        {
            if (KeysFor(Document) is not { } plan)
                return false;
            var keys = PickedKeys.Picks;
            var nudged = MotionKeyEdits.Retime(Document, key, plan, keys, at => at + step, out var nudgedTo, out var error);
            return CommitKeys(nudged, keys, nudgedTo, new KeyPick(frame, selectedBone), error);
        }
        if (keyPicks.Count > 1)
        {
            var moved = MotionEdits.MoveKeys(Document, key, keyPicks, step, out var picks, out var applied);
            if (!Commit(moved))
                return false;
            SetPicks(picks, new KeyPick(frame + applied, selectedBone));
            return true;
        }
        int landed;
        var next = selectedBone is { } bone
            ? MotionEdits.MoveBoneKey(Document, key, bone, frame, step, out landed)
            : MotionEdits.MoveKey(Document, key, frame, step, out landed);
        if (!Commit(next))
            return false;
        PickOnly(landed, selectedBone);
        return true;
    }

    // Bone layers.

    /// <summary>
    /// Makes <paramref name="next"/> current, as a field edit's live change while one is running, else
    /// as one undo step; false when nothing changed or a drag is running. For the layer panels.
    /// </summary>
    public bool Change(TimelineDocument next)
    {
        if (gesture != TimelineGesture.None || ReferenceEquals(next, Document))
            return false;
        if (History.InGesture)
            History.Preview(next);
        else
            History.Commit(next, pendingLink);
        return true;
    }

    /// <summary>
    /// Changes the layer <paramref name="key"/> with <paramref name="with"/>: live during a field edit, else one undo step. A field edit
    /// changes the layer it began on, so a shorter number typed on the way doesn't trim the fades, weight points or repeat blend for good.
    /// </summary>
    public bool SetLayer(string key, Func<MotionLayer, MotionLayer> with)
    {
        var from = FieldStart;
        return MotionEdits.Find(from, key) is { } layer && Change(MotionEdits.Replace(from, with(layer)));
    }

    /// <summary>Adds a bone layer of <paramref name="kind"/> from <paramref name="start"/> to <paramref name="end"/> and selects it.</summary>
    public bool AddLayer(MotionLayerKind kind, int start, int end)
    {
        LastError = null;
        var next = MotionEdits.Add(Document, kind, start, end, out var key, out var error);
        LastError = error;
        if (!Commit(next))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>Make symmetrical: adds a symmetry layer over the whole clip for <paramref name="bones"/> and selects it.</summary>
    public bool AddSymmetry(IEnumerable<string> bones, MotionSide from)
    {
        LastError = null;
        var next = MotionEdits.AddSymmetry(Document, bones, from, out var key, out var error);
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>
    /// Pin feet: adds a pin layer over the whole clip planting both feet, and selects it. Refused with a
    /// reason on a <paramref name="skeleton"/> without both feet, which the layer couldn't apply to.
    /// </summary>
    public bool AddPinFeet(SkeletonDescription? skeleton = null)
    {
        LastError = null;
        if (skeleton != null && !TimelineWindowViews.CanPinFeet(skeleton))
        {
            LastError = TimelineWindowViews.NoFeet;
            return false;
        }
        var next = MotionEdits.AddPinFeet(Document, out var key, out var error);
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>
    /// In a prop's view: adds a link layer in which the prop's <paramref name="bone"/> follows its character's <paramref name="follows"/>
    /// (<see cref="MotionEdits.AddOwnerLink"/>) and selects it, so its panel can pick the bones.
    /// </summary>
    public bool AddOwnerLink(string bone, string follows)
    {
        LastError = null;
        var next = MotionEdits.AddOwnerLink(Document, bone, follows, out var key, out var error);
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>
    /// Edit motion keys: adds the Motion keys layer unless there is one (one undo step, none when it is reused, muted or
    /// not), then moves the playhead to <paramref name="frame"/>, selects the layer and shows its bone rows.
    /// </summary>
    public bool EditMotionKeys(int frame)
    {
        LastError = null;
        var next = MotionEdits.AddMotionKeys(Document, out var key, out var error);
        LastError = error;
        if (error != null)
            return false;
        if (!ReferenceEquals(next, Document) && !Commit(next))
            return false;
        Playhead = frame;
        SelectLayer(key);
        SetUnfolded(key, true);
        return true;
    }

    /// <summary>
    /// The Motion keys layer's plan (<see cref="MotionKeyPlans.For"/>) on <see cref="Markers"/>; null without the layer, or
    /// while the markers are unknown or for another length or detail.
    /// </summary>
    public MotionKeyPlan? KeyPlan => PlanOf(Document);

    /// <summary>
    /// While a key of the Motion keys layer is dragged: the selected key's frame now, its frame at the press and its bone (null for a
    /// key pose), for the tooltip (<see cref="TimelineWindowViews.MotionKeyDragText"/>); null otherwise.
    /// </summary>
    public (int Frame, int Was, string? Bone)? MotionKeyDrag { get; private set; }

    /// <summary>
    /// Add key at the playhead: a key pose there in the Motion keys layer (<see cref="MotionKeyEdits.AddKeyPose"/>), as one undo step,
    /// and picks it; refused with <see cref="LastError"/> where one can't go. False without the layer.
    /// </summary>
    public bool AddMotionKey()
    {
        LastError = null;
        LastNotice = null;
        if (MotionEdits.MotionKeysLayer(Document) is not { } layer || KeysFor(Document) is not { } plan)
            return false;
        var next = MotionKeyEdits.AddKeyPose(Document, layer.Key, plan, playhead, out var error);
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SelectLayer(layer.Key, playhead);
        return true;
    }

    private MotionKeyPlan? PlanOf(TimelineDocument doc) =>
        Markers is { } markers && MotionEdits.MotionKeysLayer(doc) is { Timing: { } timing } layer && markers.Length == layer.End && markers.Detail == timing.Detail
            ? MotionKeyPlans.For(markers, layer)
            : null;

    /// <summary>The Motion keys layer's plan for an edit of its keys in <paramref name="doc"/>; null, saying so in <see cref="LastNotice"/>, while its keys are still found.</summary>
    private MotionKeyPlan? KeysFor(TimelineDocument doc)
    {
        if (PlanOf(doc) is { } plan)
            return plan;
        LastNotice = TimelineWindowViews.MotionKeysPending;
        return null;
    }

    private static bool IsMotionKeys(TimelineDocument doc, string? key) => MotionEdits.Find(doc, key) is { } layer && MotionEdits.IsMotionKeys(layer);

    /// <summary>
    /// <paramref name="picks"/> that still name a key of <paramref name="layer"/> in <paramref name="doc"/>, once each, by frame then bone
    /// (<see cref="MotionEdits.Picks"/>). The Motion keys layer's keys are its plan's, with a value or without: key poses on its row, which
    /// take in their bones' keys, on a loop the first and last together, and each bone's keys on its row. While its keys are still
    /// found the picks stay as they are.
    /// </summary>
    private ImmutableArray<KeyPick> PicksOf(TimelineDocument doc, MotionLayer layer, IEnumerable<KeyPick> picks)
    {
        if (!MotionEdits.IsMotionKeys(layer))
            return MotionEdits.Picks(layer, picks);
        var all = picks.ToHashSet();
        IEnumerable<KeyPick> kept = all;
        if (PlanOf(doc) is { } plan)
        {
            var poses = all.Where(pick => pick.Bone == null && plan.PoseAt(pick.Frame) != null).Select(pick => pick.Frame).ToHashSet();
            if (plan.Loops && plan.Length > 0 && (poses.Contains(0) || poses.Contains(plan.Length)))
                poses.UnionWith([0, plan.Length]);
            kept = poses.Select(frame => new KeyPick(frame))
                .Concat(all.Where(pick => pick.Bone != null && !poses.Contains(pick.Frame) && plan.KeyAt(pick.Bone, pick.Frame) != null));
        }
        return [.. kept.OrderBy(pick => pick.Frame).ThenBy(pick => pick.Bone, StringComparer.Ordinal)];
    }

    /// <summary>Whether <paramref name="layer"/> has a key at <paramref name="frame"/> on its own row, or with <paramref name="bone"/> on that bone's (see <see cref="PicksOf"/>).</summary>
    private bool HasKey(TimelineDocument doc, MotionLayer layer, int frame, string? bone)
    {
        if (MotionEdits.IsMotionKeys(layer))
            return PlanOf(doc) is not { } plan || (bone == null ? plan.PoseAt(frame) != null : plan.KeyAt(bone, frame) != null);
        return MotionEdits.KeyIndex(layer, frame) is var at and >= 0 && (bone == null || layer.Keys[at].Bones.ContainsKey(bone));
    }

    /// <summary>The frames of <paramref name="layer"/>'s keys on its own row, or with <paramref name="bone"/> on that bone's (see <see cref="PicksOf"/>).</summary>
    private IEnumerable<int> RowKeys(TimelineDocument doc, MotionLayer layer, string? bone) =>
        TimelineGeometry.KeyFrames(layer, bone, MotionEdits.IsMotionKeys(layer) ? PlanOf(doc) : null);

    /// <summary>The other end of a looping Motion keys layer for a pick of its first or last key pose; null otherwise.</summary>
    private KeyPick? LoopTwin(KeyPick pick) =>
        pick.Bone == null && IsMotionKeys(Document, SelectedLayer) && PlanOf(Document) is { Loops: true, Length: > 0 } plan && (pick.Frame == 0 || pick.Frame == plan.Length)
            ? new KeyPick(plan.Length - pick.Frame)
            : null;

    /// <summary>Where <paramref name="primary"/>, one of <paramref name="picks"/>, is among <paramref name="landed"/> after a retime: keys keep their order on their row.</summary>
    private static KeyPick? LandedAs(ImmutableArray<KeyPick> picks, ImmutableArray<KeyPick> landed, KeyPick? primary)
    {
        KeyPick? first = landed.IsEmpty ? null : landed[0];
        if (primary is not { } pick || !picks.Contains(pick))
            return first;
        var rank = picks.Count(other => other.Bone == pick.Bone && other.Frame < pick.Frame);
        var row = landed.Where(other => other.Bone == pick.Bone).ToArray();
        return rank < row.Length ? row[rank] : first;
    }

    /// <summary>
    /// Makes <paramref name="next"/>, an edit of the Motion keys layer's <paramref name="picks"/>, current as one undo step and picks
    /// <paramref name="landed"/>, the selected key where <paramref name="primary"/> went; refused with <paramref name="error"/> in <see cref="LastError"/>.
    /// </summary>
    private bool CommitKeys(TimelineDocument next, ImmutableArray<KeyPick> picks, ImmutableArray<KeyPick> landed, KeyPick? primary, string? error)
    {
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        PickExactly(landed, LandedAs(picks, landed, primary));
        return true;
    }

    /// <summary>
    /// <paramref name="next"/> as a write into the Motion keys layer leaves it (<see cref="MotionKeyEdits.Keyed"/>), compared
    /// with the document shown, which the write was made on: a value between a bone's keys adds a key there, once per gesture
    /// as the key an earlier step added is in the plan. Not compared with the document the gesture began from: on a loop the
    /// last frame, which an earlier step set with the first, would count as changed too and keep that step's value.
    /// <paramref name="next"/> itself while <see cref="KeyPlan"/> is unknown. Refused, the document shown with
    /// <see cref="LastError"/>, when the layer has no room for the key; a write that goes through clears it.
    /// </summary>
    public TimelineDocument WithMotionKeys(TimelineDocument next) => Keyed(Document, next);

    /// <summary>
    /// <paramref name="next"/> as a write into the Motion keys layer leaves it, compared with <paramref name="from"/>, the
    /// document the write was made on; for a write that replaces an earlier one (the pose browser's trial picks), not the
    /// document shown. Refused as <see cref="WithMotionKeys(TimelineDocument)"/> is.
    /// </summary>
    public TimelineDocument WithMotionKeys(TimelineDocument from, TimelineDocument next) => Keyed(from, next);

    private TimelineDocument Keyed(TimelineDocument before, TimelineDocument next)
    {
        LastError = null;
        if (PlanOf(before) is not { } plan)
            return next;
        var keyed = MotionKeyEdits.Keyed(before, next, plan, out var error);
        LastError = error;
        return error == null ? keyed : Document;
    }

    /// <summary>
    /// Adds a fix layer holding <paramref name="fix"/> (<see cref="MotionEdits.AddFix"/>, a Close loop over
    /// <paramref name="closeFrames"/> when given) as one undo step, and selects it.
    /// </summary>
    public bool AddFix(MotionFix fix, int? closeFrames = null)
    {
        LastError = null;
        var next = MotionEdits.AddFix(Document, fix, out var key, out var error, closeFrames);
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>
    /// Blend over: sets how many frames the match <paramref name="key"/> blends over, as a field edit's live change
    /// while one runs, else as one undo step, and selects it.
    /// </summary>
    public bool SetFixLength(string key, int frames)
    {
        if (!Change(MotionEdits.SetFixLength(Document, key, frames)))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>
    /// Smooth seam: sets how many frames at the seam the close loop or match <paramref name="key"/> smooths
    /// (<see cref="MotionEdits.SetFixSeam"/>), as a field edit's live change while one runs, else as one undo step, and selects it.
    /// </summary>
    public bool SetFixSeam(string key, int frames)
    {
        if (!Change(MotionEdits.SetFixSeam(Document, key, frames)))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>Sets where the close loop <paramref name="key"/> blends (<see cref="MotionEdits.SetFixPlacement"/>) as one undo step, and selects it.</summary>
    public bool SetFixPlacement(string key, JoinPlacement place)
    {
        if (!Commit(MotionEdits.SetFixPlacement(Document, key, place)))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>Re-read loop: the match <paramref name="key"/> lands on <paramref name="loopPose"/>'s loop pose, as one undo step, and is selected.</summary>
    public bool SetLoopPose(string key, MotionFix loopPose)
    {
        if (!Commit(MotionEdits.SetLoopPose(Document, key, loopPose)))
            return false;
        SelectLayer(key);
        return true;
    }

    /// <summary>Says why something done off the draw, such as reading a loop, changed nothing, in <see cref="LastError"/>.</summary>
    public void Refuse(string error) => LastError = error;

    /// <summary>Says what an edit made from a panel left out, in <see cref="LastNotice"/>.</summary>
    public void Note(string notice) => LastNotice = notice;

    /// <summary>
    /// Pin selected: pins <paramref name="bones"/> in the selected pin layer, or with none selected in a new
    /// pin layer over the whole clip, in one undo step, and selects the layer.
    /// </summary>
    public bool PinSelected(IEnumerable<string> bones)
    {
        LastError = null;
        var picked = bones.Where(bone => !string.IsNullOrEmpty(bone)).ToArray();
        if (picked.Length == 0)
        {
            LastError = "Select a bone to pin.";
            return false;
        }
        var next = Document;
        var key = SelectedLayer;
        if (MotionEdits.Find(next, key) is not { Kind: MotionLayerKind.Pin })
        {
            next = MotionEdits.Add(next, MotionLayerKind.Pin, 0, Math.Max(TimelineDocument.MinLength, next.Length), out var added, out var error);
            LastError = error;
            if (error != null)
                return false;
            key = added;
        }
        if (!Commit(MotionEdits.PinBones(next, key!, picked)))
            return false;
        SelectLayer(key!);
        return true;
    }

    /// <summary>
    /// Selects a bone layer, with <paramref name="keyFrame"/> its key there, and with <paramref name="bone"/>
    /// that bone's value in the key alone; the event selection clears.
    /// </summary>
    public void SelectLayer(string key, int? keyFrame = null, string? bone = null)
    {
        if (MotionEdits.Find(Document, key) is not { } layer)
            return;
        selected.Clear();
        Primary = null;
        SelectedCut = null;
        SelectedLayer = key;
        var doc = Document;
        var boneKeyed = keyFrame is { } frame && bone != null && HasKey(doc, layer, frame, bone);
        SelectedKey = boneKeyed || keyFrame is { } whole && HasKey(doc, layer, whole, null) ? keyFrame : null;
        SelectedBone = boneKeyed ? bone : null;
        SelectedMouthKey = null;
        SelectedWeightPoint = null;
        keyPicks.Clear();
        picked = null;
        if (SelectedKey is { } first)
            keyPicks.UnionWith(PicksOf(doc, layer, [new KeyPick(first, SelectedBone)]));
    }

    /// <summary>Picks <paramref name="picks"/> as they are, where a retime of the Motion keys layer landed them, with <paramref name="primary"/> the selected key.</summary>
    private void PickExactly(ImmutableArray<KeyPick> picks, KeyPick? primary)
    {
        keyPicks.Clear();
        picked = null;
        keyPicks.UnionWith(picks);
        SelectedKey = primary?.Frame;
        SelectedBone = primary?.Bone;
    }

    /// <summary>The selected layer's key at <paramref name="frame"/> (with <paramref name="bone"/>, that bone's value) as the only pick.</summary>
    private void PickOnly(int frame, string? bone)
    {
        SelectedKey = frame;
        SelectedBone = bone;
        keyPicks.Clear();
        picked = null;
        keyPicks.Add(new KeyPick(frame, bone));
    }

    /// <summary>
    /// Picks <paramref name="picks"/> in the selected layer as it is in <paramref name="doc"/> (the current document when
    /// null), <paramref name="primary"/> as the selected key while it is picked, else the first.
    /// </summary>
    private void SetPicks(IEnumerable<KeyPick> picks, KeyPick? primary, TimelineDocument? doc = null)
    {
        var kept = MotionEdits.Find(doc ?? Document, SelectedLayer) is { } layer ? PicksOf(doc ?? Document, layer, picks) : [];
        keyPicks.Clear();
        picked = null;
        keyPicks.UnionWith(kept);
        KeyPick? main = primary is { } wanted && keyPicks.Contains(wanted) ? wanted : kept.IsEmpty ? null : kept[0];
        SelectedKey = main?.Frame;
        SelectedBone = main?.Bone;
    }

    private void TogglePick(KeyPick pick)
    {
        var picks = keyPicks.ToList();
        if (picks.Remove(pick))
        {
            // A looping Motion keys layer's first and last key poses are one key: both go.
            if (LoopTwin(pick) is { } twin)
                picks.Remove(twin);
            SetPicks(picks, SelectedKey is { } frame && new KeyPick(frame, SelectedBone) != pick ? new KeyPick(frame, SelectedBone) : null);
        }
        else
            SetPicks([.. picks, pick], pick);
    }

    /// <summary>Picks the row's keys from the selected key's frame to <paramref name="pick"/>'s: whole keys on the layer's row, that bone's values on a bone's.</summary>
    private void PickRange(KeyPick pick)
    {
        if (SelectedLayerValue is not { } layer)
            return;
        var primary = SelectedKey is { } frame ? new KeyPick(frame, SelectedBone) : pick;
        var (low, high) = (Math.Min(primary.Frame, pick.Frame), Math.Max(primary.Frame, pick.Frame));
        var picks = keyPicks.ToList();
        foreach (var keyed in RowKeys(Document, layer, pick.Bone))
            if (keyed >= low && keyed <= high)
                picks.Add(new KeyPick(keyed, pick.Bone));
        SetPicks(picks, primary);
    }

    /// <summary>
    /// The keys of <paramref name="layer"/> an ease chosen on <paramref name="key"/> goes to: every picked one when it is one of them, else it
    /// alone. A bone's picked value counts as its key: they share the ease. The two ends of a looping Motion keys layer, which one click picks
    /// together, each keep their own.
    /// </summary>
    public ImmutableArray<MotionKey> EaseKeys(MotionLayer layer, MotionKey key)
    {
        var (picks, frames) = PickedKeys;
        if (SelectedLayer != layer.Key || !frames.Contains(key.Frame) ||
            picks.Length == 2 && LoopTwin(new KeyPick(key.Frame)) is { } twin && picks.Contains(twin) && picks.Contains(new KeyPick(key.Frame)))
            return [key];
        return [.. layer.Keys.Where(item => frames.Contains(item.Frame))];
    }

    /// <summary>Sets how <see cref="EaseKeys"/> go to their next keys (<see cref="MotionEdits.SetEase(TimelineDocument, string, IEnumerable{int}, MotionInterpolation?)"/>) as one undo step.</summary>
    public bool SetKeyEase(MotionLayer layer, MotionKey key, MotionInterpolation? ease) =>
        Commit(MotionEdits.SetEase(Document, layer.Key, EaseKeys(layer, key).Select(item => item.Frame), ease));

    // Static so keys carry to another animation, as copied layers do; an event copy clears them and they clear it, so Ctrl+V pastes the last copy.
    private static KeyCopy? keyClipboard;

    public static bool CanPasteKeys => keyClipboard != null;

    /// <summary>
    /// Keeps the picked keys and bone values for <see cref="PasteKeys"/>; the Motion keys layer's through its plan
    /// (<see cref="MotionKeyEdits.Copy"/>). With none picked the last copy stays, and <see cref="LastNotice"/> says so.
    /// </summary>
    public bool CopyKeys()
    {
        LastNotice = null;
        if (SelectedLayer is not { } key)
            return false;
        var copied = !IsMotionKeys(Document, key) ? MotionEdits.CopyKeys(Document, key, keyPicks)
            : KeysFor(Document) is { } plan ? MotionKeyEdits.Copy(Document, key, plan, PickedKeys.Picks)
            : null;
        if (copied is not { } copy)
        {
            LastNotice ??= "Nothing copied. Select keys first.";
            return false;
        }
        keyClipboard = copy;
        clipboard = [];
        clipboardImports = [];
        clipboardSounds = clipboardSounds.Clear();
        return true;
    }

    /// <summary>Keeps <paramref name="copy"/> for <see cref="PasteKeys"/> in place of the last copied keys, as Copy what you see does.</summary>
    public void CopyKeys(KeyCopy copy)
    {
        keyClipboard = copy;
        clipboard = [];
        clipboardImports = [];
        clipboardSounds = clipboardSounds.Clear();
    }

    /// <summary>
    /// Keys the copied keys from the playhead on in the selected layer, which must be of the kind they came from, and picks them; in
    /// the Motion keys layer through its plan (<see cref="MotionKeyEdits.Paste"/>). Keys that don't fit are left out, and
    /// <see cref="LastNotice"/> says how many.
    /// </summary>
    public bool PasteKeys()
    {
        LastError = null;
        LastNotice = null;
        if (SelectedLayerValue is not { } layer || keyClipboard is not { } copy)
            return false;
        if (MotionEdits.IsMotionKeys(layer))
        {
            if (KeysFor(Document) is not { } plan)
                return false;
            var keyed = MotionKeyEdits.Paste(Document, layer.Key, plan, playhead, copy, out var keyedAt, out var refused);
            if (!CommitKeys(keyed, keyedAt, keyedAt, null, refused))
                return false;
            LastNotice = LeftOut(copy.Keys.Count(item => playhead + item.Frame > plan.Length));
            return true;
        }
        if (layer.Kind != copy.Kind)
        {
            LastError = $"Paste these keys into a {MotionEdits.KindName(copy.Kind)} layer.";
            return false;
        }
        var next = MotionEdits.PasteKeys(Document, layer.Key, playhead, copy, out var pasted, out var left);
        if (!Commit(next))
            return false;
        SetPicks(pasted, pasted.IsEmpty ? null : pasted[0]);
        LastNotice = LeftOut(left);
        return true;
    }

    private static string? LeftOut(int keys) =>
        keys == 0 ? null : keys == 1 ? "1 key didn't fit and was left out." : $"{keys} keys didn't fit and were left out.";

    // The document and picks a field edit of Spread over began with.
    private TimelineDocument? spreadFrom;
    private ImmutableArray<KeyPick> spreadPicks = [];
    private KeyPick? spreadPrimary;

    /// <summary>
    /// Spreads the picked keys over <paramref name="frames"/> frames from the first (see <see cref="MotionEdits.ScaleKeys"/>):
    /// live during a field edit, else one undo step; refused with <see cref="LastError"/> when keys would collide. A field
    /// edit spreads the keys it began with, so each number typed replaces the last one's spread.
    /// </summary>
    public bool SpreadKeys(int frames)
    {
        LastError = null;
        LastNotice = null;
        if (SelectedLayer is not { } key)
            return false;
        var from = History.GestureStart ?? Document;
        if (!History.InGesture || !ReferenceEquals(from, spreadFrom))
        {
            spreadFrom = from;
            spreadPicks = MotionEdits.Find(from, key) is { } layer ? PicksOf(from, layer, keyPicks) : [];
            spreadPrimary = SelectedKey is { } frame ? new KeyPick(frame, SelectedBone) : null;
        }
        if (IsMotionKeys(from, key))
            return SpreadMotionKeys(from, key, frames);
        var next = MotionEdits.ScaleKeys(from, key, spreadPicks, frames, out var landed, out var error);
        LastError = error;
        if (error != null || !Change(next))
            return false;
        var at = spreadPrimary is { } primary ? spreadPicks.IndexOf(primary) : -1;
        SetPicks(landed, at >= 0 ? landed[at] : null);
        return true;
    }

    /// <summary>
    /// Spread over in the Motion keys layer: the picks of <paramref name="from"/> retimed over <paramref name="frames"/> from the first,
    /// each stopped a frame short of the keys left either side (<see cref="MotionKeyEdits.Retime"/>).
    /// </summary>
    private bool SpreadMotionKeys(TimelineDocument from, string key, int frames)
    {
        if (spreadPicks.IsEmpty || KeysFor(from) is not { } plan)
            return false;
        var first = spreadPicks[0].Frame;
        var span = spreadPicks[^1].Frame - first;
        if (span == 0)
        {
            LastError = "Select keys on two or more frames to spread them.";
            return false;
        }
        frames = Math.Clamp(frames, 0, plan.Length);
        var next = MotionKeyEdits.Retime(from, key, plan, spreadPicks,
            frame => first + (int)Math.Round((frame - first) * (double)frames / span, MidpointRounding.AwayFromZero), out var landed, out var error);
        LastError = error;
        if (error != null || !Change(next))
            return false;
        PickExactly(landed, LandedAs(spreadPicks, landed, spreadPrimary));
        return true;
    }

    /// <summary>The picked keys of the selected layer, by frame then bone, and the selected key's place among them (-1 when not picked).</summary>
    private (string Layer, ImmutableArray<KeyPick> Picks, int Primary)? TimingPicks()
    {
        if (SelectedLayer is not { } key || PickedKeys.Picks is not { IsEmpty: false } picks)
            return null;
        return (key, picks, SelectedKey is { } frame ? picks.IndexOf(new KeyPick(frame, SelectedBone)) : -1);
    }

    /// <summary>
    /// Makes <paramref name="next"/>, a timing edit of the picks, current as one undo step and picks <paramref name="landed"/>,
    /// the selected key's at <paramref name="primary"/>; refused with <paramref name="error"/> in <see cref="LastError"/>.
    /// </summary>
    private bool CommitTiming(TimelineDocument next, ImmutableArray<KeyPick> landed, int primary, string? error)
    {
        LastError = error;
        if (error != null || !Commit(next))
            return false;
        SetPicks(landed, primary >= 0 && primary < landed.Length ? landed[primary] : null);
        return true;
    }

    /// <summary>Scale timing: scales the picked keys' timing by <paramref name="percent"/> about the playhead (<see cref="MotionEdits.ScaleKeysAbout"/>), one undo step.</summary>
    public bool ScaleTiming(int percent)
    {
        LastError = null;
        LastNotice = null;
        if (TimingPicks() is not var (key, picks, primary))
            return false;
        if (IsMotionKeys(Document, key))
        {
            if (KeysFor(Document) is not { } plan)
                return false;
            var scale = Math.Clamp(percent, KeyTiming.MinPercent, KeyTiming.MaxPercent);
            var scaled = MotionKeyEdits.Retime(Document, key, plan, picks, frame => KeyTiming.Scaled(frame, playhead, scale), out var scaledTo, out var refused);
            return CommitKeys(scaled, picks, scaledTo, primary >= 0 ? picks[primary] : null, refused);
        }
        var next = MotionEdits.ScaleKeysAbout(Document, key, picks, playhead, percent, out var landed, out var error);
        return CommitTiming(next, landed, primary, error);
    }

    /// <summary>Reverse timing: the picked keys play backwards between the first and the last (<see cref="MotionEdits.ReverseKeys"/>), one undo step.</summary>
    public bool ReverseTiming()
    {
        LastError = null;
        LastNotice = null;
        if (IsMotionKeys(Document, SelectedLayer))
        {
            LastNotice = TimelineWindowViews.MotionKeysOrder;
            return false;
        }
        if (TimingPicks() is not var (key, picks, primary))
            return false;
        var next = MotionEdits.ReverseKeys(Document, key, picks, out var landed, out var error);
        return CommitTiming(next, landed, primary, error);
    }

    /// <summary>
    /// Duplicate keys (Ctrl+D): copies the picked keys to the playhead with their spacing and picks the copies, one undo step; in the
    /// Motion keys layer a copy and paste through its plan, which leaves the copied keys as they were.
    /// </summary>
    public bool DuplicateKeys()
    {
        LastError = null;
        LastNotice = null;
        if (TimingPicks() is not var (key, picks, primary))
            return false;
        if (IsMotionKeys(Document, key))
        {
            if (KeysFor(Document) is not { } plan || MotionKeyEdits.Copy(Document, key, plan, picks) is not { } copy)
                return false;
            var pasted = MotionKeyEdits.Paste(Document, key, plan, playhead, copy, out var pastedAt, out var refused);
            return CommitKeys(pasted, pastedAt, pastedAt, null, refused);
        }
        var next = MotionEdits.DuplicateKeys(Document, key, picks, playhead, out var landed, out var error);
        return CommitTiming(next, landed, primary, error);
    }

    /// <summary>
    /// S: starts scaling the picked keys' timing about the playhead with the mouse. The first <see cref="Drag"/> marks where the
    /// mouse began; from then on, as many times as far from the playhead as there is the scale (<see cref="KeyTiming.DragPercent"/>,
    /// never snapped), shown in <see cref="LastNotice"/>. <see cref="Release"/> applies it as one undo step, <see cref="Cancel"/> puts it back.
    /// </summary>
    public bool BeginScaleKeys()
    {
        if (gesture != TimelineGesture.None || TimingPicks() is not var (key, picks, _))
            return false;
        MotionKeyPlan? plan = null;
        if (IsMotionKeys(Document, key) && (plan = KeysFor(Document)) == null)
            return false;
        EndOpenEdit();
        LastError = null;
        dragged = false;
        gestureLayer = key;
        gesturePicks = picks;
        gesturePlan = plan;
        gestureKeyFrame = SelectedKey ?? picks[0].Frame;
        gestureBone = SelectedKey != null ? SelectedBone : picks[0].Bone;
        playheadAtPress = playhead;
        pressFrame = float.NaN;
        scaleTried = 100;
        BeginEdit(TimelineGesture.ScaleKeys, [], [], []);
        LastNotice = ScaleNotice(100);
        return true;
    }

    // The percent the running scale drag last worked out, so a mouse that stays put builds nothing.
    private int scaleTried;

    private static string ScaleNotice(int percent) => $"Scale {percent.ToString(CultureInfo.InvariantCulture)}%";

    /// <summary>A scale drag at <paramref name="frameAtMouse"/>: a refused scale says why and leaves the last one that worked.</summary>
    private void DragScale(float frameAtMouse)
    {
        if (origin is not { } start || gestureLayer is not { } key)
            return;
        if (float.IsNaN(pressFrame))
            pressFrame = frameAtMouse;
        var percent = KeyTiming.DragPercent(playheadAtPress, pressFrame, frameAtMouse, View.Scale);
        if (percent == scaleTried)
            return;
        scaleTried = percent;
        LastNotice = ScaleNotice(percent);
        // The Motion keys layer's keys retime from the press's document, each kept between the keys left either side.
        var next = gesturePlan is { } plan
            ? MotionKeyEdits.Retime(start, key, plan, gesturePicks, frame => KeyTiming.Scaled(frame, playheadAtPress, percent), out var landed, out var error)
            : MotionEdits.ScaleKeysAbout(start, key, gesturePicks, playheadAtPress, percent, out landed, out error);
        LastError = error;
        if (error != null)
            return;
        if (gesturePlan != null)
            PickExactly(landed, LandedAs(gesturePicks, landed, new KeyPick(gestureKeyFrame, gestureBone)));
        else
        {
            var primary = gesturePicks.IndexOf(new KeyPick(gestureKeyFrame, gestureBone));
            SetPicks(landed, primary >= 0 ? landed[primary] : null, next);
        }
        History.Preview(next);
    }

    /// <summary>Deletes the picked keys and bone values, the Motion keys layer's through its plan (<see cref="MotionKeyEdits.Delete"/>), else the selected layer.</summary>
    public bool DeleteLayerSelection()
    {
        LastNotice = null;
        if (SelectedLayer is not { } key)
            return false;
        if (keyPicks.Count > 0 && IsMotionKeys(Document, key))
        {
            if (KeysFor(Document) is not { } plan)
                return false;
            var deleted = MotionKeyEdits.Delete(Document, key, plan, PickedKeys.Picks, out var error);
            LastError = error;
            return error == null && Commit(deleted);
        }
        if (keyPicks.Count > 1)
            return Commit(MotionEdits.DeleteKeys(Document, key, keyPicks));
        if (SelectedKey is not { } frame)
            return Commit(MotionEdits.Remove(Document, key));
        return SelectedBone is { } bone
            ? Commit(MotionEdits.SetKey(Document, key, frame, bone, null))
            : Commit(MotionEdits.DeleteKey(Document, key, frame));
    }

    /// <summary>Copies the selected layer right after itself and selects the copy.</summary>
    public bool DuplicateLayer()
    {
        if (SelectedLayer is not { } key || !Commit(MotionEdits.Duplicate(Document, key, out var created)))
            return false;
        SelectLayer(created);
        return true;
    }

    // Static so a layer setup carries to the next animation the window (or another one) opens.
    private static (ImmutableArray<MotionLayer> Layers, int Length, WorkspaceKey From) layerClipboard = ([], 0, default);

    public static bool CanPasteLayers => !layerClipboard.Layers.IsEmpty;

    /// <summary>Keeps the layer <paramref name="key"/>, or every layer when null, for <see cref="PasteLayers"/>.</summary>
    public bool CopyLayers(string? key = null)
    {
        ImmutableArray<MotionLayer> layers = key == null ? Document.Motion : MotionEdits.Find(Document, key) is { } layer ? [layer] : [];
        if (layers.IsEmpty)
            return false;
        layerClipboard = (layers, Document.Length, Workspace);
        return true;
    }

    /// <summary>Shows why an edit made from here elsewhere was refused, as <see cref="LastError"/>.</summary>
    public void Refused(string? error) => LastError = error;

    /// <summary>Whether this editor's clip is in your own workspace; set by the workspace. Elsewhere pasted Fix clipping layers come unmeasured.</summary>
    public bool SelfWorkspace { get; set; } = true;

    /// <summary>Which workspace this editor's clip is in; set by the workspace. Layers copied in another come without what is their actor's own.</summary>
    public WorkspaceKey Workspace { get; set; }

    /// <summary>Adds the copied layers after this animation's own and selects the first.</summary>
    public bool PasteLayers() => PasteLayers(layerClipboard.Layers, layerClipboard.Length, layerClipboard.From, out _);

    /// <summary>
    /// Adds <paramref name="copied"/>, from a clip <paramref name="length"/> frames long in workspace <paramref name="from"/>, after this
    /// animation's own and selects the first; <paramref name="added"/> counts the layers this clip took.
    /// </summary>
    private bool PasteLayers(ImmutableArray<MotionLayer> copied, int length, WorkspaceKey from, out int added)
    {
        LastError = null;
        added = 0;
        var layers = from == Workspace ? copied : [.. copied.Select(MotionEdits.ForOtherActor)];
        // In a prop's view the bone order is the prop's skeleton's.
        var next = MotionEdits.Paste(Document, layers, length, out var created, out var error, keepBodies: SelfWorkspace,
            propBones: Document.Prop != null ? BoneOrder : null);
        LastError = error;
        if (!Commit(next))
            return false;
        added = created.Length;
        SelectLayer(created[0]);
        return true;
    }

    /// <summary>
    /// The layers a preset keeps of <paramref name="layers"/>, for any clip: without the Motion keys and Match startup to loop layers,
    /// which belong to their own clip (<see cref="LayerShare.Shareable"/>), and without a Fix clipping layer's measured body, an impact's
    /// skin read from its body or a sync: the body may be another by the time it loads.
    /// </summary>
    internal static ImmutableArray<MotionLayer> PresetLayers(IEnumerable<MotionLayer> layers) =>
        [.. layers.Where(LayerShare.Shareable).Select(layer => MotionEdits.Unmeasured(layer) with
        {
            Timing = null,
            Sync = null,
            Impact = layer.Impact is { Body: not null } impact ? impact with { Body = null } : layer.Impact,
        })];

    /// <summary>
    /// The layer <paramref name="key"/>, or every layer when null, as a preset called <paramref name="name"/> (<see cref="PresetLayers"/>).
    /// Null, saying why in <see cref="LastError"/>, when none is left.
    /// </summary>
    public LayerPreset? PresetOf(string name, string? key = null)
    {
        LastError = null;
        ImmutableArray<MotionLayer> layers = key == null ? Document.Motion : MotionEdits.Find(Document, key) is { } layer ? [layer] : [];
        var kept = PresetLayers(layers);
        if (kept.IsEmpty)
        {
            LastError = layers.IsEmpty ? "No layers to save." : "Motion keys and Match layers stay with their clip.";
            return null;
        }
        // A clip is at least that long to a paste too.
        return new LayerPreset(name.Trim(), Math.Max(TimelineDocument.MinLength, Document.Length), Workspace.Preset, kept, DateTime.UtcNow);
    }

    /// <summary>
    /// Adds <paramref name="preset"/>'s layers after this animation's own, each over the same part of this clip as of the one it was saved
    /// from (<see cref="TimelineEdits.ScaledLayers"/>), and selects the first, as one undo step. When this clip takes only some,
    /// <see cref="LastNotice"/> says how many.
    /// </summary>
    public bool LoadPreset(LayerPreset preset)
    {
        LastNotice = null;
        var length = Math.Max(TimelineDocument.MinLength, Document.Length);
        if (!PasteLayers(TimelineEdits.ScaledLayers(preset.Layers, preset.Length, length), length, new WorkspaceKey(preset.Workspace), out var added))
            return false;
        if (added < preset.Layers.Length)
            LastNotice = $"Loaded {added} of {preset.Layers.Length} layers.";
        return true;
    }

    /// <summary>Moves the selection so the primary event starts at <paramref name="frame"/>.</summary>
    public bool MoveSelectionTo(int frame) =>
        PrimaryEvent is { } primary && Slotted(Document, TimelineEdits.Move(Document, selected, frame - primary.Start)) is { } next && Commit(next);

    // Selection.

    /// <summary>Selects an event the way a click does (Ctrl toggles, Shift selects a range), for lists and menus.</summary>
    public void Select(string key, bool ctrl = false, bool shift = false)
    {
        if (TimelineEdits.Find(Document, key) == null)
            return;
        if (ctrl)
            Toggle(key);
        else if (shift)
            SelectRange(key);
        else
            SelectOnly(key);
    }

    /// <summary>Picks every key of the selected layer; with them all picked already, or no layer with keys selected, selects every event instead.</summary>
    public void SelectAll()
    {
        if (SelectedLayerValue is { } layer && PicksOf(Document, layer, RowKeys(Document, layer, null).Select(frame => new KeyPick(frame))) is { IsEmpty: false } all &&
            !keyPicks.SetEquals(all))
        {
            SetPicks(all, SelectedKey is { } frame ? new KeyPick(frame) : null);
            return;
        }
        ClearLayerSelection();
        foreach (var ev in Events(Document))
            selected.Add(ev.Key);
        if (Primary == null || !selected.Contains(Primary))
            Primary = Events(Document).OrderBy(ev => ev.Start).Select(ev => ev.Key).FirstOrDefault();
    }

    /// <summary>Clears the selection of events and of bone layers.</summary>
    public void ClearSelection()
    {
        selected.Clear();
        Primary = null;
        ClearLayerSelection();
    }

    /// <summary>Clears the bone layer selection, and the cut's: either gives way to an event selection.</summary>
    private void ClearLayerSelection()
    {
        SelectedLayer = null;
        SelectedKey = null;
        SelectedBone = null;
        SelectedMouthKey = null;
        SelectedWeightPoint = null;
        keyPicks.Clear();
        picked = null;
        SelectedCut = null;
    }

    // View and playback.

    /// <summary>Zooms around <paramref name="x"/> (track pixels) within the zoom limits.</summary>
    public void Zoom(float x, float factor) =>
        View = View.ZoomAt(x, factor, MinPixelsPerFrame, MaxPixelsPerFrame).Clamp(ViewExtent);

    public void Pan(float dx) => View = View.Pan(dx).Clamp(ViewExtent);

    /// <summary>Shows the whole timeline, within the zoom limits.</summary>
    public void Fit()
    {
        var fit = TimelineView.Fit(Document.Length, View.Width);
        View = (fit with { PixelsPerFrame = Math.Clamp(fit.PixelsPerFrame, MinPixelsPerFrame, Math.Max(MinPixelsPerFrame, MaxPixelsPerFrame)) })
            .Clamp(ViewExtent);
        fitted = View.Width > 0;
    }

    /// <summary>
    /// Called every frame with the track width; the first real width fits the timeline. The view is
    /// not clamped during a drag: a shrinking length would scroll the view under the pointer, which
    /// would shrink it further.
    /// </summary>
    public void SetWidth(float width)
    {
        width = float.IsFinite(width) ? Math.Max(0, width) : 0;
        if (width != View.Width)
            View = View with { Width = width };
        if (!fitted && width > 0)
            Fit();
        else if (gesture == TimelineGesture.None)
            ClampView();
    }

    /// <summary>Scrolls just enough to show <paramref name="frame"/>, for following the playhead.</summary>
    public void Reveal(int frame)
    {
        var view = View;
        if (view.Width <= 0 || frame >= view.First && frame <= view.Last)
            return;
        var margin = view.Width * .1f / view.Scale;
        View = (frame < view.First ? view with { First = frame - margin } : view with { First = frame + margin - view.Width / view.Scale })
            .Clamp(ViewExtent);
    }

    /// <summary>
    /// Moves the playhead by <paramref name="seconds"/> of playback while playing, keeping the
    /// fraction of a frame for the next call. At the end it wraps when <paramref name="loop"/>, else stops.
    /// </summary>
    public void Advance(double seconds, bool loop = true)
    {
        if (!Playing || !double.IsFinite(seconds) || seconds <= 0 || gesture == TimelineGesture.Scrub)
            return;
        playFraction += seconds * TimelineDocument.Fps;
        var whole = (int)Math.Floor(playFraction);
        if (whole == 0)
            return;
        playFraction -= whole;
        var length = Math.Max(1, Document.Length);
        var next = playhead + whole;
        if (next >= length)
        {
            if (loop)
                next %= length;
            else
            {
                next = length;
                Playing = false;
            }
        }
        Playhead = next;
    }

    /// <summary>How many documents <see cref="Reset"/> loaded, so what follows a document (a layer sync) tells a reload from an edit.</summary>
    public int Loads { get; private set; }

    /// <summary>Loads another document: history, selection, playhead, view and any drag start over.</summary>
    public void Reset(TimelineDocument doc)
    {
        // Before anything of the editor changes: a view shows its owner's document and can't load another.
        if (History.IsLens)
            throw new InvalidOperationException("A view can't load another document.");
        Loads++;
        gesture = TimelineGesture.None;
        gestureTiming = null;
        origin = null;
        SnapGuide = null;
        LastError = null;
        Playing = false;
        playFraction = 0;
        ClearSelection();
        loaded = doc;
        History.Reset(doc);
        Playhead = 0;
        fitted = false;
        if (View.Width > 0)
            Fit();
    }

    public void MarkSaved() => History.MarkSaved();

    private void ClampView()
    {
        if (View.Width > 0)
            View = View.Clamp(ViewExtent);
    }

    private void BeginEdit(TimelineGesture kind, ImmutableArray<string> keys, int[] edgeAnchors, int[] snapTargets)
    {
        History.Begin();
        origin = Document;
        gesture = kind;
        gestureKeys = keys;
        anchors = edgeAnchors;
        targets = snapTargets;
    }

    private void EndGesture()
    {
        gesture = TimelineGesture.None;
        origin = null;
        soundCut = null;
        SnapGuide = null;
        dragged = false;
        collapseOnClick = false;
        pressKey = null;
        gestureKeys = [];
        anchors = [];
        targets = [];
        gestureLayer = null;
        orderLayout = null;
        gestureBone = null;
        gesturePicks = [];
        gesturePlan = null;
        gestureDelta = null;
        MotionKeyDrag = null;
        boxBefore = (null, [], null);
        collapseToPick = null;
        boxFrame = float.NaN;
    }

    // The looped section marked or stretched to the pointer. The end that isn't dragged stays; dragged past it, the dragged one stops beside it.
    private void DragSection(float frameAtMouse, bool magnet)
    {
        var frame = TimelineSnap.Snap(frameAtMouse, targets, SnapTolerance, View.Scale, magnet, out var guide);
        SnapGuide = guide;
        if (gesture == TimelineGesture.LoopNew)
        {
            Section.Set(TimelineSnap.Snap(pressFrame, targets, SnapTolerance, View.Scale, magnet, out _), frame, SectionLength);
            return;
        }
        if (sectionAtPress.Span is not { } span)
            return;
        if (gesture == TimelineGesture.LoopStart)
            Section.Set(Math.Min(frame, span.To - SectionLoop.MinFrames), span.To, SectionLength);
        else
            Section.Set(span.From, Math.Max(frame, span.From + SectionLoop.MinFrames), SectionLength);
        // An end dragged while the loop is off moves it without turning it on.
        Section.Restore(Section.Span, sectionAtPress.On);
    }

    private void Scrub(float frame, bool alt)
    {
        var snapped = TimelineSnap.Snap(frame, targets, SnapTolerance, View.Scale, Snap && !alt, out var guide);
        MoveTo(snapped);
        SnapGuide = guide == playhead ? guide : null;
    }

    private void SelectOnly(string key)
    {
        ClearLayerSelection();
        selected.Clear();
        selected.UnionWith(GroupOf(Document, key));
        Primary = key;
    }

    private void Toggle(string key)
    {
        ClearLayerSelection();
        var group = GroupOf(Document, key);
        if (selected.Contains(key))
        {
            selected.ExceptWith(group);
            if (Primary != null && !selected.Contains(Primary))
                Primary = Events(Document).Where(ev => selected.Contains(ev.Key)).Select(ev => ev.Key).FirstOrDefault();
            return;
        }
        selected.UnionWith(group);
        Primary = key;
    }

    /// <summary>Every event whose start lies between the primary's and this one's, across all lanes.</summary>
    private void SelectRange(string key)
    {
        ClearLayerSelection();
        var doc = Document;
        if (TimelineEdits.Find(doc, Primary) is not { } anchor || TimelineEdits.Find(doc, key) is not { } clicked)
        {
            SelectOnly(key);
            return;
        }
        var low = Math.Min(anchor.Start, clicked.Start);
        var high = Math.Max(anchor.Start, clicked.Start);
        selected.Clear();
        foreach (var ev in Events(doc))
            if (ev.Start >= low && ev.Start <= high)
                selected.UnionWith(GroupOf(doc, ev.Key));
    }

    private void SelectKeys(IEnumerable<string> keys)
    {
        ClearLayerSelection();
        selected.Clear();
        selected.UnionWith(keys);
        Primary = selected.Count == 0 ? null : keys.First();
    }

    /// <summary>An event and every event added together with it, which select and move as one.</summary>
    private static HashSet<string> GroupOf(TimelineDocument doc, string key)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { key };
        if (TimelineEdits.Find(doc, key)?.Group is { } group)
            foreach (var ev in Events(doc))
                if (ev.Group == group)
                    keys.Add(ev.Key);
        return keys;
    }

    /// <summary>Drops selected keys an undo removed and keeps the playhead inside the timeline.</summary>
    private void OnDocumentChanged()
    {
        var doc = Document;
        if (!amending)
            sinceEdit.Clear();
        sinceEdit.Add(doc);
        if (SelectedLayer != null)
        {
            if (MotionEdits.Find(doc, SelectedLayer) is not { } layer)
                ClearLayerSelection();
            else if (keyPicks.Count > 0 && gesture is not (TimelineGesture.LayerKey or TimelineGesture.BoneKey or TimelineGesture.LayerKeys))
                SetPicks([.. keyPicks], SelectedKey is { } frame ? new KeyPick(frame, SelectedBone) : null);
            // A drag sets the key it moves; an undo or a delete can take the selected one away.
            if (SelectedMouthKey is { } mouthFrame && gesture != TimelineGesture.MouthKey &&
                (MotionEdits.Find(doc, SelectedLayer) is not { } keyed || MotionEdits.MouthKeyIndex(keyed, mouthFrame) < 0))
                SelectedMouthKey = null;
        }
        // Parts and joins are numbered in order, so a cut that comes or goes before the one selected (an undo, say) gives its number to
        // another: then it stays selected only while its number still starts at the same frame (within half a frame: a length rounds).
        // An edit that keeps every cut (a stretch, a blend length, or its undo) keeps the selection wherever the part moved to.
        if (SelectedCut is { Target: not TimelineCutTarget.Seam } cut)
        {
            var cuts = CutEdits.CutsOf(doc);
            var samePlace = CutPlace(cut) is { } at && selectedCutAt is { } was && Math.Abs(at - was) < .5;
            SelectedCut = samePlace || (cuts.Parts.Length, cuts.Joins.Length) == selectedCutCounts ? cut : null;
        }
        if (folded.RemoveWhere(key => MotionEdits.Find(doc, key) == null) > 0)
            layoutStamp++;
        if (WeightLayer != null && MotionEdits.Find(doc, WeightLayer) == null)
            WeightLayer = null;
        if (WeightLips != null && TimelineEdits.Find(doc, WeightLips) is not { LipsOf: not null })
            SetWeightLips(null);
        // A drag sets the point it moves; a delete or an undo can take it away.
        if (SelectedWeightPoint is { } point && gesture is not (TimelineGesture.WeightPoint or TimelineGesture.LipWeightPoint) && !HasWeightPoint(doc, point))
            SelectedWeightPoint = null;
        if (selected.Count > 0)
        {
            var keys = Events(doc).Select(ev => ev.Key).ToHashSet(StringComparer.Ordinal);
            selected.IntersectWith(keys);
            if (Primary != null && !selected.Contains(Primary))
                Primary = Events(doc).Where(ev => selected.Contains(ev.Key)).Select(ev => ev.Key).FirstOrDefault();
        }
        else
            Primary = null;
        Playhead = playhead;
    }

    private static ImmutableArray<TimelineEvent> Events(TimelineDocument doc) => doc.Events.IsDefault ? [] : doc.Events;
}
