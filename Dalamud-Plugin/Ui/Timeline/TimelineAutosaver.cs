using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Keeps the open clip's unsaved edits on disk (<see cref="TimelineAutosave"/>) about once a minute and when the
/// plugin unloads, so a reload or a game crash doesn't lose them; the Timeline window offers them back with every
/// actor's at once (<see cref="KeptScene"/>). The kept edits go once this window edits another clip, saves, or the
/// edits are discarded.
/// </summary>
/// <param name="earlierRead">
/// Whether the window has read what an earlier run kept, and no longer offers this workspace's (<see cref="KeptScene.MayKeep"/>): nothing is
/// written over it or removed before.
/// </param>
/// <param name="key">The workspace's kept edits file: null for yours, a partner preset's Id for its own.</param>
internal sealed class TimelineAutosaver(TimelineSession session, Func<bool> earlierRead, string? key = null)
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private Task writing = Task.CompletedTask;
    // The document this run last kept; null while the file holds none of this run's.
    private TimelineDocument? kept;
    private DateTime keptAt;

    /// <summary>Whether the kept edits file holds this run's edits, not an earlier run's.</summary>
    internal bool HoldsFile => kept != null || Parked != null;

    /// <summary>Why edits Edit face parked could not come back onto their timeline; shown until another clip opens.</summary>
    public string? Error { get; set; }

    /// <summary>
    /// The timeline's edits Edit face parked until Back: they hold the kept edits file while the face is open, and the
    /// face's own edits are not kept. Cleared once they are back on their timeline (<see cref="Restored"/>) or let go.
    /// </summary>
    internal TimelineAutosave? Parked { get; set; }

    /// <summary>Every framework update while the window is open: keeps or drops this run's edits, once the window read an earlier run's.</summary>
    public void Poll(TimelineEditor? editor)
    {
        if (session.Animations is not { } service || !writing.IsCompleted || !earlierRead())
            return;
        if (Parked is { } parked)
        {
            if (!ReferenceEquals(kept, parked.Document))
            {
                kept = parked.Document;
                keptAt = DateTime.UtcNow;
                writing = Task.Run(() => Write(service.Journals, parked));
            }
            return;
        }
        if (Unkept(editor))
        {
            // Editing anything writes over an earlier run's edits at once; this run's are kept again a minute later.
            if (kept != null && DateTime.UtcNow - keptAt < Every)
                return;
            var snapshot = Snapshot(editor!);
            kept = snapshot.Document;
            keptAt = DateTime.UtcNow;
            writing = Task.Run(() => Write(service.Journals, snapshot));
        }
        else if (kept != null && !(editor is { Dirty: true } && session.Source?.Document != null))
            Forget(service.Journals);
    }

    /// <summary>The window closed, after its edits were saved or discarded: this run's kept edits go too.</summary>
    public void Closed()
    {
        writing.Wait();
        Parked = null;
        waiting = null;
        if (kept != null && session.Animations is { } service)
            Forget(service.Journals);
    }

    /// <summary>The plugin unloads: keeps the last edits now, not up to a minute late.</summary>
    public void Flush(TimelineEditor? editor)
    {
        writing.Wait();
        if (session.Animations is not { } service || !earlierRead())
            return;
        if (Parked is { } parked)
        {
            if (!ReferenceEquals(kept, parked.Document))
                Write(service.Journals, parked);
        }
        else if (Unkept(editor))
            Write(service.Journals, Snapshot(editor!));
    }

    // Kept edits waiting for their clip's read (Restore, or Back from Edit face with unsaved edits).
    private TimelineAutosave? waiting;

    /// <summary>
    /// <paramref name="kept"/> waits for its clip's read: <see cref="TakeWaiting"/> once it is read, <see cref="DropWaiting"/> when it
    /// won't be. Kept edits that were waiting already won't reach their clip.
    /// </summary>
    internal void Wait(TimelineAutosave kept)
    {
        DropWaiting();
        waiting = kept;
    }

    /// <summary>The kept edits waiting for the clip just read, no longer waiting; null when none wait.</summary>
    internal TimelineAutosave? TakeWaiting()
    {
        var taken = waiting;
        waiting = null;
        return taken;
    }

    /// <summary>
    /// The kept edits waiting won't reach their clip (its read failed, or another clip is opened first): parked ones stop holding the
    /// kept edits file, so this run's edits are kept again, and stay on disk to be offered at the next open.
    /// </summary>
    internal void DropWaiting()
    {
        if (waiting is { } dropped)
            Restored(dropped, offerAgain: true);
        waiting = null;
    }

    /// <summary>
    /// Kept edits were put back onto their clip, or dropped there: parked ones stop holding the file. Parked edits
    /// that no longer fit their clip (<paramref name="offerAgain"/>) stay on disk and are offered at the next open.
    /// </summary>
    internal void Restored(TimelineAutosave restored, bool offerAgain)
    {
        if (!ReferenceEquals(Parked, restored))
            return;
        Parked = null;
        if (offerAgain)
            kept = null;
    }

    // Whether the open clip has unsaved edits that aren't kept yet.
    private bool Unkept(TimelineEditor? editor) =>
        editor is { Dirty: true } && session.Source is { Document: not null } && !session.Busy && !ReferenceEquals(editor.Document, kept);

    /// <summary>The open clip's edits as kept edits: also what Edit face parks its timeline's edits as until Back.</summary>
    internal TimelineAutosave Snapshot(TimelineEditor editor) => Snapshot(session.Source!, editor.Document, session.Imports.Values, session.Rebuild,
        session.Rebuild == null && session.KeepOwnFor == TimelineSession.ClipKey(session.Source!));

    /// <summary>
    /// <paramref name="source"/>'s edits <paramref name="doc"/> as kept edits, with the hashes they come back onto only: an
    /// expression's face session names its face's file and base too. <paramref name="rebuild"/> is the skeleton choice, and
    /// <paramref name="keepOwn"/> whether Keep its own was picked by hand.
    /// </summary>
    internal static TimelineAutosave Snapshot(AnimationTimelineSource source, TimelineDocument doc, IEnumerable<TimelineImport> imports,
        RaceRebuild? rebuild = null, bool keepOwn = false) =>
        new(source.Capture, source.Startup, source.Resource.Hash, source.MotionTarget.BaseHash, PropMotions.RequireWhole(doc),
            [.. doc.SoundEdits.Select(p => (p.Key, p.Value))], [.. imports], DateTime.UtcNow, TimelineAutosave.PlacesFormat, source.Face?.Resource.Hash,
            rebuild?.Target.Standard, rebuild?.Model, rebuild == null && keepOwn, PropBaseHashes(source, doc), source.LoadedAs?.Race);

    /// <summary>The hash of the saved prop motion each As saved prop of <paramref name="doc"/> starts from, by slot set; null when there are none.</summary>
    internal static ImmutableDictionary<ushort, string>? PropBaseHashes(AnimationTimelineSource source, TimelineDocument doc)
    {
        var hashes = ImmutableDictionary<ushort, string>.Empty;
        foreach (var (set, entry) in doc.PropMotion)
            if (entry.Base == PropBase.AsSaved && source.PropBases.TryGetValue(set, out var file))
                hashes = hashes.SetItem(set, file.Hash);
        return hashes.IsEmpty ? null : hashes;
    }

    /// <summary>
    /// Whether <paramref name="kept"/> edits can come back onto <paramref name="loaded"/>: the same files and the same base, and for
    /// each prop that starts from its saved motion, the same saved motion.
    /// </summary>
    internal static bool Fits(AnimationTimelineSource loaded, TimelineAutosave kept) =>
        loaded.Document != null && loaded.Resource.Hash == kept.FileHash && loaded.MotionTarget.BaseHash == kept.BaseHash &&
        (kept.FaceHash == null || loaded.Face?.Resource.Hash == kept.FaceHash) &&
        (kept.PropBaseHashes == null || kept.PropBaseHashes.All(prop =>
            kept.Document.PropMotion.GetValueOrDefault(prop.Key)?.Base != PropBase.AsSaved || loaded.PropBases.GetValueOrDefault(prop.Key)?.Hash == prop.Value));

    /// <summary>
    /// Whether a save state's <paramref name="kept"/> clip can come back onto <paramref name="loaded"/>: any file when its motion replaced the file's
    /// own, its edits moved onto that file's timeline when it isn't the one they were made on (<see cref="SameFile"/>, <see cref="TimelineEdits.OntoTimeline(TimelineDocument, TimelineDocument, bool)"/>).
    /// </summary>
    internal static bool FitsSaveState(AnimationTimelineSource loaded, TimelineAutosave kept) =>
        Fits(loaded, kept) || loaded.Document != null && SaveStateCheck.MotionReplaced(kept);

    /// <summary>
    /// Whether <paramref name="loaded"/> is the very file <paramref name="kept"/> edits were made on, by its hash: a file saved again since, even at the
    /// same lengths, is another, whose own events may differ. The motion's base doesn't count: a replaced motion brings its own.
    /// </summary>
    internal static bool SameFile(AnimationTimelineSource loaded, TimelineAutosave kept) => loaded.Resource.Hash == kept.FileHash;

    private void Write(AnimationJournalStore store, TimelineAutosave snapshot)
    {
        try { store.SaveAutosave(snapshot, key); }
        catch (Exception e) when (e is not OutOfMemoryException) { session.Log.Warning(e, "Could not keep the timeline's unsaved edits."); }
    }

    private void Forget(AnimationJournalStore store)
    {
        kept = null;
        try { store.ClearAutosave(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { session.Log.Warning(e, "Could not remove the kept timeline edits."); }
    }
}
