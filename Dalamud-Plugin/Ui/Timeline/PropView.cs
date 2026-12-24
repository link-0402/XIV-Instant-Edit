using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The view of one bending prop of the open clip: an editor on a lens onto the clip's editor, so the prop's layers are edited as a
/// timeline of their own while every edit lands in the clip's document, and what those layers are edited on (the prop's skeleton and
/// the motion it starts from), read on a task. Draw thread; only the read runs elsewhere.
/// </summary>
internal sealed class PropView(TimelineSession session, MotionDecode decode)
{
    // Its own bake and search: the clip's are kept for one set of layers and one motion each, and would be redone every frame if shared.
    private readonly LayerBake bake = new();
    private readonly MarkerSearch search = new();
    private TimelineEditor? owner;
    private (string Key, Task<PropViewData> Task, CancellationTokenSource Cancel)? read;
    private string? dataKey;
    private (MotionClip Body, PropBase Kind, PropViewData Data, MotionClip? Clip)? baseCache;
    private int baseVersion;
    private (MotionClip Base, ImmutableArray<MotionLayer> Layers, MotionLinkSet Links)? linkCache;
    private int playhead;
    private TimelineView frames;
    // What a click asked to show (null: the clip's own timeline), taken by the next Poll.
    private bool asking;
    private ushort? asked;
    private (TimelineDocument Doc, ImmutableArray<PropRow> Rows)? rowCache;

    /// <summary>
    /// The clip's document while its props can be animated on their own: a clip whose save writes its own motion (not an
    /// expression's timeline file), with its editor.
    /// </summary>
    private TimelineDocument? Clip => session.Source is { Document: not null, Standalone: false } && session.Editor is { } current ? current.Document : null;

    /// <summary>The props of the open clip that can be shown, one row each (<see cref="PropRows.Of"/>); the same array while the clip's document stays.</summary>
    public ImmutableArray<PropRow> Rows()
    {
        if (Clip is not { } doc)
            return [];
        if (rowCache is { } cached && ReferenceEquals(cached.Doc, doc))
            return cached.Rows;
        var rows = PropRows.Of(doc);
        rowCache = (doc, rows);
        return rows;
    }

    /// <summary>Whether the prop on <paramref name="set"/> can be shown: the open clip has a row for it.</summary>
    public bool Offers(ushort set) => PropRows.Has(Clip, set);

    /// <summary>
    /// Asks for the prop on <paramref name="set"/>, or for the clip's own timeline (null), from a click: the next <see cref="Poll"/>
    /// shows it, so nothing drawn this frame changes its editor half-way.
    /// </summary>
    public void Ask(ushort? set)
    {
        asking = true;
        asked = set;
    }

    /// <summary>The slot set of the prop shown; null while the clip's own timeline shows.</summary>
    public ushort? Set { get; private set; }

    /// <summary>The editor of the prop's layers, a lens onto the clip's editor; null while no prop is shown.</summary>
    public TimelineEditor? Editor { get; private set; }

    /// <summary>What the prop's layers are edited on; null while it is read or when the read failed (<see cref="Error"/>).</summary>
    public PropViewData? Data { get; private set; }

    /// <summary>The prop's skeleton: the slot's bones, then the item's. Null while it is read.</summary>
    public SkeletonDescription? Skeleton => Data?.Skeleton;

    /// <summary>
    /// The bones the prop's layers may name, list and select, by name with their skeleton index (<see cref="PropRows.ListedIndex"/>);
    /// the same instance while the data stays. Null while it is read.
    /// </summary>
    public IReadOnlyDictionary<string, int>? Listed
    {
        get
        {
            if (Data is not { } data)
                return null;
            if (listedCache is not { } cached || !ReferenceEquals(cached.Data, data))
                listedCache = cached = (data, PropRows.ListedIndex(data.Layout));
            return cached.Index;
        }
    }

    private (PropViewData Data, Dictionary<string, int> Index)? listedCache;
    private (SkeletonDescription Skeleton, Dictionary<string, int> Index)? ownerBones;

    /// <summary>Whether the prop can start from its motion in the mod: the mod holds a clip for it that fits its skeleton.</summary>
    public bool AsSavedOffered => Data?.AsSavedOffered == true;

    /// <summary>Why the prop's skeleton or motion can't be shown; null when it can, and while it is read.</summary>
    public string? Error { get; private set; }

    /// <summary>The clip's editor the view is on, which a change of the prop's base is committed to; null while no prop is shown.</summary>
    public TimelineEditor? Owner => owner;

    /// <summary>The shown prop's name, its mod's; null while no prop is shown.</summary>
    public string? Name
    {
        get
        {
            foreach (var row in Rows())
                if (row.Set == Set)
                    return row.Name;
            return null;
        }
    }

    /// <summary>The partner whose clip holds the prop, as the view's texts name them; null for your own character.</summary>
    public string? Partner => session.IsSelf ? null : session.ActorName();

    /// <summary>
    /// What the shown prop's motion starts from: its entry's base, Follows without one, and Follows for As saved while the mod has
    /// no clip for it (<see cref="PropMotions.Effective"/>).
    /// </summary>
    public PropBase ShownBase => owner is { } current && Set is { } set
        ? PropMotions.Effective(PropMotions.Of(current.Document, set)?.Base ?? PropBase.Follows, AsSavedOffered)
        : PropBase.Follows;

    /// <summary>The source of the summon riding slot set <paramref name="set"/> in <paramref name="doc"/>, with bones to bend; null when no prop of the document does.</summary>
    internal static TimelinePropSource? SourceOf(TimelineDocument? doc, ushort set)
    {
        if (doc == null || doc.Events.IsDefault)
            return null;
        foreach (var ev in doc.Events)
            if (ev.Source is { Slot: { } slot, ItemBones.IsEmpty: false } source && slot.Set == set)
                return source;
        return null;
    }

    /// <summary>
    /// The motion the prop's layers apply to, for <paramref name="body"/> (its owner's motion with the owner's layers): the base
    /// <paramref name="entry"/> names, Follows without one, and Follows for As saved when the mod has no clip for it.
    /// </summary>
    /// <exception cref="InvalidDataException">The owner's skeleton lacks a bone the base needs.</exception>
    internal static MotionClip BaseOf(MotionClip body, PropViewData data, PropMotion? entry) =>
        GearPropMotion.Base(body, data.Skeleton, data.Layout, data.Attach, PropMotions.Effective(entry?.Base ?? PropBase.Follows, data.AsSavedOffered),
            data.Saved);

    /// <summary>Shows the prop on <paramref name="set"/>; false, and nothing changes, when the open clip has no editable prop there.</summary>
    public bool Show(ushort set)
    {
        if (!Offers(set) || session.Editor is not { } current)
            return false;
        if (Set == set && Editor != null && ReferenceEquals(owner, current))
            return true;
        Leave();
        owner = current;
        Set = set;
        Editor = new TimelineEditor(new TimelineHistory(current.History, doc => PropMotions.Project(doc, set), Merge))
        {
            Owner = current, Section = current.Section, Imports = session.Imports, SelfWorkspace = session.IsSelf, View = current.View, Playhead = current.Playhead,
        };
        playhead = current.Playhead;
        frames = current.View;
        return true;
    }

    /// <summary>
    /// The lens's merge: the view's layers into the clip's document, refused when they would give the prop a layer it can't hold, a
    /// bone it doesn't list (once read) or a link to a bone its character lacks, which the save would refuse or leave still. The refusal
    /// shows as the view's error.
    /// </summary>
    private TimelineDocument Merge(TimelineDocument doc, TimelineDocument view)
    {
        var character = session.EditingSkeleton();
        if (character != null && (ownerBones is not { } known || !ReferenceEquals(known.Skeleton, character)))
            ownerBones = (character, MotionEvaluator.Index(character));
        var followed = character != null ? ownerBones?.Index : null;
        var merged = PropMotions.Merge(doc, view, Listed, followed, Partner, out var refused);
        if (refused != null)
            Editor?.Refused(refused);
        return merged;
    }

    /// <summary>Back to the clip's own timeline: the view's editor stops listening to the clip's history, which lives on.</summary>
    public void Leave()
    {
        Editor?.Detach();
        Editor = null;
        owner = null;
        Set = null;
        asking = false;
        Data = null;
        Error = null;
        dataKey = null;
        baseCache = null;
        linkCache = null;
        if (read is { } running)
        {
            running.Cancel.Cancel();
            running.Cancel.Dispose();
            // Read so a failure isn't reported as unobserved once it ends.
            _ = running.Task.ContinueWith(task => _ = task.Exception, TaskScheduler.Default);
        }
        read = null;
    }

    /// <summary>
    /// Every frame: leaves when the clip, its editor or the prop is gone, takes a finished read, and reads again when the clip's file,
    /// the prop or the mod's prop motion changed. The playhead is one with the clip's: a scrub in the view moves the clip's, else the
    /// view follows. So are the zoom and the scroll.
    /// </summary>
    public void Poll()
    {
        if (asking)
        {
            asking = false;
            if (asked is { } wanted)
                Show(wanted);
            else
                Leave();
        }
        if (Set is not { } set)
            return;
        if (session.Source is not { } loaded || session.Editor is not { } current || !ReferenceEquals(current, owner) ||
            Editor is not { } view || !Offers(set) || SourceOf(current.Document, set) is not { } prop)
        {
            Leave();
            return;
        }
        if (view.Playhead != playhead)
            current.Playhead = view.Playhead;
        else if (current.Playhead != playhead)
            view.Playhead = current.Playhead;
        playhead = view.Playhead;
        // The zoom and scroll too, so the clip's timeline comes back where the prop's was left.
        if (view.View != frames)
            current.View = view.View;
        else if (current.View != frames)
            view.View = current.View;
        frames = view.View;

        var key = $"{TimelineSession.ClipKey(loaded)}|{loaded.Resource.Hash}|{RuntimeHelpers.GetHashCode(prop)}|{RuntimeHelpers.GetHashCode(loaded.PropBases)}";
        if (read is { Task.IsCompleted: true } done)
        {
            read = null;
            done.Cancel.Dispose();
            if (done.Key == key && !done.Task.IsCanceled)
            {
                dataKey = key;
                Data = done.Task.IsCompletedSuccessfully ? done.Task.Result : null;
                Error = done.Task.IsCompletedSuccessfully ? null : TimelineSession.ErrorText(done.Task.Exception);
            }
            else
                _ = done.Task.Exception;
        }
        if (dataKey == key || read is { } running && running.Key == key || session.Animations is not { } service)
            return;
        if (read is { } stale)
        {
            stale.Cancel.Cancel();
            stale.Cancel.Dispose();
            _ = stale.Task.ContinueWith(task => _ = task.Exception, TaskScheduler.Default);
        }
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        read = (key, Task.Run(() => service.PropViewAsync(loaded, prop, token), token), cancel);
    }

    /// <summary>
    /// The motion the prop's layers apply to: its base (<see cref="BaseOf"/>) on the clip's output motion with the clip's own layers
    /// baked in, as a save bakes it. Null while the clip's motion or the prop's data is read, and when the base can't be made
    /// (<see cref="Error"/>). The same instance while the clip's motion, its layers and the prop's base stay.
    /// </summary>
    public MotionClip? Base() => Based()?.Clip;

    private (MotionClip Body, MotionClip? Clip)? Based()
    {
        if (Data is not { } data || owner is not { } current || Set is not { } set || session.Source is not { } loaded ||
            decode.DecodedPose(loaded) is not { } decoded)
            return null;
        var output = decode.OutputMotion(current, decoded);
        var body = output;
        var layers = current.Document.Motion;
        if (!layers.IsEmpty)
            try
            {
                body = bake.Get(output, [.. layers], session.Links, MotionEvaluator.Closes(output, layers),
                    current.Gesture != TimelineGesture.None || current.History.InGesture, out _);
            }
            catch (InvalidDataException)
            {
                // A layer of the clip names a bone its skeleton lacks: the prop then starts from the clip's motion without its layers.
            }
        var entry = PropMotions.Of(current.Document, set);
        var kind = PropMotions.Effective(entry?.Base ?? PropBase.Follows, data.AsSavedOffered);
        if (baseCache is { } cached && ReferenceEquals(cached.Body, body) && cached.Kind == kind && ReferenceEquals(cached.Data, data))
            return (cached.Body, cached.Clip);
        MotionClip? clip = null;
        try
        {
            clip = BaseOf(body, data, entry);
            Error = null;
        }
        catch (InvalidDataException e)
        {
            Error = e.Message;
        }
        baseCache = (body, kind, data, clip);
        baseVersion++;
        return (body, clip);
    }

    /// <summary>
    /// The tracks of the view's links to its owner's bones (<see cref="GearPropMotion.Links"/>), which the layer engine follows as a
    /// clip's links follow a partner: the same instance while the base and the view's layers stay. Empty while the base is read.
    /// </summary>
    public MotionLinkSet Links()
    {
        if (Based() is not { Clip: { } clip } based || Editor is not { } view || Data is not { } data)
            return MotionLinkSet.Empty;
        var layers = view.Document.Motion;
        if (linkCache is { } cached && ReferenceEquals(cached.Base, clip) && cached.Layers == layers)
            return cached.Links;
        MotionLinkSet links;
        try { links = GearPropMotion.Links(based.Body, clip, data.Attach, layers); }
        catch (InvalidDataException) { links = MotionLinkSet.Empty; }
        linkCache = (clip, layers, links);
        return links;
    }

    /// <summary>
    /// The key markers of the prop's base motion for the view's Edit motion keys layer, as <see cref="KeyMarkers.For"/> gives the
    /// clip's: Current when found for this base, Shown the last found for it. Both null while the base is read. Searched again
    /// whenever the base is made again, since the clip's layers and the prop's base change it.
    /// </summary>
    public (MotionMarkerSet? Current, MotionMarkerSet? Shown) Markers()
    {
        if (Editor is not { } view || Base() is not { } clip)
            return (null, null);
        var doc = view.Document;
        var keys = MotionEdits.MotionKeysLayer(doc);
        var gesture = view.Gesture != TimelineGesture.None || view.History.InGesture;
        var key = "prop|" + baseVersion;
        var found = search.Find(key, clip, doc, keys?.Timing?.Detail ?? MarkerDetail.Normal, gesture, keys?.End ?? doc.Length);
        return (found, found ?? search.Last(key));
    }
}
