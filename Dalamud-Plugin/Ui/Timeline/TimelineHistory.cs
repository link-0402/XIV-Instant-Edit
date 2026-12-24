using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Undo and redo by whole-document snapshots, which is cheap because documents are small and
/// immutable. A gesture (a drag, typing into a field) previews many documents live and becomes one
/// undo step when it ends. No ImGui or Dalamud dependencies.
/// </summary>
internal sealed class TimelineHistory
{
    public const int DefaultCapacity = 100;

    /// <summary>
    /// Each undo step as the document it began from and the id of the linked edit that made it (0: none), so a timing edit carried to
    /// other actors' clips (<see cref="TimingLinks"/>) is undone on all of them. Redo keeps each step's document after it and its id.
    /// </summary>
    private readonly LinkedList<(TimelineDocument Doc, long Link)> undo = new();
    private readonly Stack<(TimelineDocument Doc, long Link)> redo = new();
    private readonly int capacity;
    private TimelineDocument? gesture;
    private TimelineDocument current;
    private TimelineDocument saved;
    private Action? changed;
    private int gestureSerial;
    private Func<TimelineDocument, TimelineDocument, TimelineDocument>? normalize;
    private Func<TimelineEvent, int>? soundFrames;

    // A lens (see the second constructor): the history it looks through, how it shows that history's documents and how an edit of
    // what it shows goes back into one, and the documents it shows now, by the owner's they show.
    private readonly TimelineHistory? owner;
    private readonly Func<TimelineDocument, TimelineDocument>? project;
    private readonly Func<TimelineDocument, TimelineDocument, TimelineDocument>? merge;
    private readonly List<(TimelineDocument Owner, TimelineDocument View)> views = [];

    public TimelineHistory(TimelineDocument initial, int capacity = DefaultCapacity)
    {
        this.capacity = Math.Max(1, capacity);
        current = saved = initial;
    }

    /// <summary>
    /// A lens onto <paramref name="owner"/>: it has no steps of its own. Every document it gives is <paramref name="project"/> of
    /// the owner's (the same instance for the same owner's document), and every edit made through it lands in the owner's history as
    /// <paramref name="merge"/> of the owner's document and the edited view, so it is one undo step there, settled and normalized as
    /// the owner's own edits are. Undo, redo, gestures and the saved mark are the owner's. For a bending prop's layers, which live in
    /// its owner's document (<see cref="PropMotions.Project"/>, <see cref="PropMotions.Merge"/>).
    /// </summary>
    public TimelineHistory(TimelineHistory owner, Func<TimelineDocument, TimelineDocument> project,
        Func<TimelineDocument, TimelineDocument, TimelineDocument> merge)
    {
        this.owner = owner;
        this.project = project;
        this.merge = merge;
        capacity = owner.capacity;
        current = saved = null!;
    }

    /// <summary>Whether this is a lens onto another history, which keeps the steps.</summary>
    public bool IsLens => owner != null;

    public TimelineDocument Current => owner != null ? Viewed(owner.Current) : current;

    /// <summary>The document as it was last saved or loaded.</summary>
    public TimelineDocument Saved => owner != null ? Viewed(owner.Saved) : saved;

    /// <summary>Unsaved changes. By reference: records holding ImmutableArray compare arrays by reference anyway.</summary>
    public bool Dirty => owner?.Dirty ?? !ReferenceEquals(current, saved);

    public bool InGesture => owner?.InGesture ?? gesture != null;

    /// <summary>The document when the running gesture began.</summary>
    public TimelineDocument? GestureStart => owner == null ? gesture : owner.GestureStart is { } began ? Viewed(began) : null;

    public bool CanUndo => owner?.CanUndo ?? undo.Count > 0 && gesture == null;
    public bool CanRedo => owner?.CanRedo ?? redo.Count > 0 && gesture == null;
    public int UndoCount => owner?.UndoCount ?? undo.Count;
    public int RedoCount => owner?.RedoCount ?? redo.Count;

    /// <summary>The link id of the latest undo step; 0 without one or for a step no linked edit made.</summary>
    public long TopLink => owner?.TopLink ?? undo.Last?.Value.Link ?? 0;

    /// <summary>The link id of the step the next redo brings back; 0 without one or for a step no linked edit made.</summary>
    public long RedoLink => owner != null ? owner.RedoLink : redo.TryPeek(out var next) ? next.Link : 0;

    /// <summary>Whether an undo step carries link id <paramref name="link"/>.</summary>
    public bool Holds(long link) => owner?.Holds(link) ?? link != 0 && undo.Any(step => step.Link == link);

    /// <summary>
    /// A lens's document for the owner's <paramref name="of"/>: one instance per owner document, for as long as the owner holds it as
    /// current, saved or a gesture's start, so what compares documents by reference (a layout, a drag's start) holds through a lens too.
    /// </summary>
    private TimelineDocument Viewed(TimelineDocument of)
    {
        foreach (var pair in views)
            if (ReferenceEquals(pair.Owner, of))
                return pair.View;
        views.RemoveAll(pair => !ReferenceEquals(pair.Owner, owner!.Current) && !ReferenceEquals(pair.Owner, owner.Saved) &&
                                !ReferenceEquals(pair.Owner, owner.GestureStart));
        var view = project!(of);
        views.Add((of, view));
        return view;
    }

    /// <summary>A lens has no steps of its own: a member that reaches them forgot to pass through to the owner.</summary>
    private void OwnOnly()
    {
        if (owner != null)
            throw new InvalidOperationException("A lens keeps no history of its own.");
    }

    /// <summary>
    /// Undoes steps until the one carrying <paramref name="link"/> is undone too; how many later steps went with it, or -1 (nothing
    /// undone) when no step carries it.
    /// </summary>
    public int UndoThrough(long link)
    {
        if (owner != null)
            return owner.UndoThrough(link);
        if (!Holds(link))
            return -1;
        var later = 0;
        while (undo.Last is { } last)
        {
            Undo();
            if (last.Value.Link == link)
                break;
            later++;
        }
        return later;
    }

    /// <summary>Raised after <see cref="Current"/> changes for any reason. A lens's listeners listen to its owner.</summary>
    public event Action? Changed
    {
        add
        {
            if (owner != null) owner.Changed += value;
            else changed += value;
        }
        remove
        {
            if (owner != null) owner.Changed -= value;
            else changed -= value;
        }
    }

    /// <summary>
    /// Applied to each document an edit makes (commit, amend, preview), with the one it changes first, within the same step:
    /// the open clip's <see cref="MotionEdits.Retick"/>. Undo, redo and a reset keep their documents as they were.
    /// Every such document also has its sound and effect copies settled onto their originals (<see cref="TimelineCopies.Settle"/>),
    /// and loses the motion of a bending prop the edit took out (<see cref="PropMotions.Prune"/>), so both go in one step.
    /// A lens reads its owner's, which runs on the merged document; it can't be set through a lens.
    /// </summary>
    public Func<TimelineDocument, TimelineDocument, TimelineDocument>? Normalize
    {
        get => owner != null ? owner.Normalize : normalize;
        set
        {
            OwnOnly();
            normalize = value;
        }
    }

    /// <summary>
    /// How many frames a sound's lips last (<see cref="LipSyncLinks.Settle"/>): its pinned or first alternative's length, 0 while unknown.
    /// Every document an edit makes has its lips settled onto their sounds with it. A lens reads its owner's and can't set it.
    /// </summary>
    public Func<TimelineEvent, int>? SoundFrames
    {
        get => owner != null ? owner.SoundFrames : soundFrames;
        set
        {
            OwnOnly();
            soundFrames = value;
        }
    }

    /// <summary>
    /// The document whose lips are being settled while <see cref="SoundFrames"/> runs, else null: a sound's length is read from its
    /// edits, which the current document may not have yet. A lens reads its owner's.
    /// </summary>
    public TimelineDocument? Settling
    {
        get => owner != null ? owner.Settling : settling;
        private set => settling = value;
    }

    private TimelineDocument? settling;

    /// <summary>
    /// Makes <paramref name="next"/> current as one undo step carrying link id <paramref name="link"/>; a no-op edit (the same
    /// instance) adds none.
    /// </summary>
    public void Commit(TimelineDocument next, long link = 0)
    {
        if (owner != null)
        {
            owner.End();
            owner.Commit(merge!(owner.Current, next), link);
            return;
        }
        End();
        next = Settled(Current, next);
        if (ReferenceEquals(next, Current))
            return;
        Push(Current, link);
        Set(next);
    }

    /// <summary>
    /// Makes <paramref name="next"/> current within the last undo step, so undo goes back to where that step
    /// began; with no step to fold into, a <see cref="Commit"/>.
    /// </summary>
    public void Amend(TimelineDocument next)
    {
        if (owner != null)
        {
            owner.End();
            owner.Amend(merge!(owner.Current, next));
            return;
        }
        End();
        next = Settled(Current, next);
        if (ReferenceEquals(next, Current))
            return;
        if (undo.Count == 0)
            Push(Current, 0);
        else
            redo.Clear();
        Set(next);
    }

    /// <summary>
    /// Makes <paramref name="next"/> current in place, settled as an edit: no undo step is added or dropped, and redo stays. For what the
    /// document's own content decides on a worker (the sounds a penetration layer places on its strokes), which comes again after an
    /// undo or redo. Does nothing while a gesture runs.
    /// </summary>
    public void Refresh(TimelineDocument next)
    {
        if (owner != null)
        {
            owner.Refresh(merge!(owner.Current, next));
            return;
        }
        if (gesture != null)
            return;
        Set(Settled(Current, next));
    }

    /// <summary>Starts a gesture; nothing is recorded until it ends.</summary>
    public void Begin()
    {
        if (owner != null)
        {
            owner.Begin();
            return;
        }
        if (gesture != null)
            return;
        gesture = Current;
        gestureSerial++;
    }

    /// <summary>Counts the gestures begun, so what is kept for one gesture isn't taken for the next, even from the same document.</summary>
    public int GestureSerial => owner?.GestureSerial ?? gestureSerial;

    /// <summary>The document the running gesture began from, else the current one: what a live edit compares against.</summary>
    public TimelineDocument Base => GestureStart ?? Current;

    /// <summary>Shows <paramref name="next"/> while the gesture runs, starting one if needed.</summary>
    public void Preview(TimelineDocument next)
    {
        if (owner != null)
        {
            // Onto where the owner's gesture began, as the owner's own previews are.
            owner.Begin();
            owner.Preview(merge!(owner.GestureStart!, next));
            return;
        }
        Begin();
        // Against where the gesture began, so each preview ticks back the same bones.
        Set(Settled(gesture!, next));
    }

    /// <summary>
    /// <paramref name="next"/> normalized against <paramref name="from"/> and its copies settled; <see cref="Current"/> itself when
    /// settling took back all the edit changed (a copy's own change), so that edit is none.
    /// </summary>
    private TimelineDocument Settled(TimelineDocument from, TimelineDocument next)
    {
        OwnOnly();
        var normalized = Normalize?.Invoke(from, next) ?? next;
        var copied = TimelineCopies.Settle(normalized);
        TimelineDocument settled;
        // Lips take their length from the sound as this document's edits leave it, not as the current one's (a cut changes it).
        Settling = copied;
        try
        {
            settled = StrokeHits.Settle(from, PropMotions.Prune(LipSyncLinks.Settle(from, copied, SoundFrames)));
        }
        finally
        {
            Settling = null;
        }
        return !ReferenceEquals(settled, normalized) && !settled.Events.IsDefault && !Current.Events.IsDefault &&
               settled.Events.SequenceEqual(Current.Events) && (settled with { Events = Current.Events }).Equals(Current) ? Current : settled;
    }

    /// <summary>Ends the gesture as one undo step carrying link id <paramref name="link"/>, or none if it ended where it began.</summary>
    public void End(long link = 0)
    {
        if (owner != null)
        {
            owner.End(link);
            return;
        }
        if (gesture is not { } start)
            return;
        gesture = null;
        if (!ReferenceEquals(start, Current))
            Push(start, link);
    }

    /// <summary>Drops the gesture and goes back to where it began.</summary>
    public void Cancel()
    {
        if (owner != null)
        {
            owner.Cancel();
            return;
        }
        if (gesture is not { } start)
            return;
        gesture = null;
        Set(start);
    }

    public bool Undo()
    {
        if (owner != null)
            return owner.Undo();
        End();
        if (undo.Last is not { } last)
            return false;
        undo.RemoveLast();
        redo.Push((Current, last.Value.Link));
        Set(last.Value.Doc);
        return true;
    }

    public bool Redo()
    {
        if (owner != null)
            return owner.Redo();
        End();
        if (!redo.TryPop(out var next))
            return false;
        undo.AddLast((Current, next.Link));
        Trim();
        Set(next.Doc);
        return true;
    }

    public void MarkSaved()
    {
        if (owner != null)
            owner.MarkSaved();
        else
            saved = current;
    }

    /// <summary>
    /// The save that made <paramref name="marked"/> the saved document was undone while the clip stays as it is: <paramref name="before"/>,
    /// the saved document before that save, is again. Does nothing once another save or a read has set the saved document.
    /// </summary>
    public void UnmarkSaved(TimelineDocument marked, TimelineDocument before)
    {
        OwnOnly();
        if (ReferenceEquals(saved, marked))
            saved = before;
    }

    /// <summary>
    /// Starts over with <paramref name="doc"/> as both current and saved, forgetting all steps. Not through a lens: the steps are
    /// its owner's.
    /// </summary>
    public void Reset(TimelineDocument doc)
    {
        OwnOnly();
        gesture = null;
        undo.Clear();
        redo.Clear();
        saved = doc;
        Set(doc);
    }

    private void Push(TimelineDocument doc, long link)
    {
        OwnOnly();
        undo.AddLast((doc, link));
        Trim();
        redo.Clear();
    }

    private void Trim()
    {
        while (undo.Count > capacity)
            undo.RemoveFirst();
    }

    private void Set(TimelineDocument doc)
    {
        OwnOnly();
        if (ReferenceEquals(doc, Current))
            return;
        current = doc;
        changed?.Invoke();
    }
}
