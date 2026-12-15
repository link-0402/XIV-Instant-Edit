using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What the preview shows, for <see cref="TimelinePreview"/>, the shell over the playback rules: the built preview (its document, skeleton
/// choice, link prints, where its copied faces go, its files and props), the content half of a preview's start, whether the document was
/// edited since the build, the effect looks shown and the wait before a look update, and what Live's display starts on. It holds no playback
/// state: the shell hands in what the rules hold and carries every order, rules step and port call out itself. Framework thread.
/// </summary>
internal sealed class PreviewContent
{
    private readonly TimelineSession session;
    private readonly EffectLookEditor effectLooks;
    private readonly SoundFiles soundFiles;
    // Where copied faces go now (the shell's FacesChoice: Expressions to, and the next save's destination), asked where it was asked before.
    private readonly Func<(bool IntoMod, AnimationDestination SaveTo)> facesChoice;

    internal PreviewContent(TimelineSession session, EffectLookEditor effectLooks, SoundFiles soundFiles,
        Func<(bool IntoMod, AnimationDestination SaveTo)> facesChoice)
    {
        this.session = session;
        this.effectLooks = effectLooks;
        this.soundFiles = soundFiles;
        this.facesChoice = facesChoice;
    }

    private TimelineDocument? previewDocument;
    // The decoded motion the display was started on; a motion from Blender put in or taken out decodes another.
    private MotionClip? liveDecoded;
    // What the shown preview was built with besides its document: the skeleton choice, as rebuild model and standard.
    private (string? Model, SkeletonStandard? Standard, SkeletonStandard? Repair)? previewSkeleton;
    // The document the preview was built from. previewDocument follows it to later documents the preview shows as well
    // (other looks, and under Live other bone layers); Live turned off goes back to this one.
    private TimelineDocument? builtDocument;
    // The content of the partner tracks the preview baked its active link layers with: another snapshot makes it stale.
    private ImmutableDictionary<string, string> builtPrints = MotionLinks.NoPrints;
    // Where the preview took copied faces to go (Expressions to, and the save's destination): another choice makes it stale.
    private (bool IntoMod, AnimationDestination SaveTo) builtFaces;

    // Looks shown in game while Preview or Live runs: each effect's own path points at an edited copy in
    // the preview's temporary mod (see TimelineEffectLooks.Redirectable). A playing timeline loads its effects
    // and sounds once, when its resources load, and keeps them through every loop (in game 2026-10-29: a tint
    // changed while the preview played never showed), so each update redraws the character and starts the
    // clip again (the shell's ShowAndReload), without building it again. Sound changes don't: they wait for Preview.
    // The preview's files without the looks, and the previewed document without the looks it redirects.
    private ImmutableDictionary<string, byte[]>? previewBaseFiles;
    // The placed props' attach overrides the preview's mod carries, encoded; a look update keeps them.
    private string previewManipulations = string.Empty;
    private TimelineDocument? previewRest;
    private ImmutableDictionary<string, TimelineEffectEdit> shownLooks = ImmutableDictionary<string, TimelineEffectEdit>.Empty;
    // A look edit waits until the document stays the same this long, so dragging a colour doesn't redraw every frame.
    private TimelineDocument? lookPending;
    private long lookPendingAt;
    internal const long LookSettleMs = 400;
    // The document last compared with the preview, and the one whose looks were last shown or found unshowable.
    private TimelineDocument? staleChecked;
    private TimelineDocument? lookChecked;
    private bool previewStale;
    // What the shown preview's timeline was written from, so moved VFX events show by writing it again (TimelineEffectPlaces).
    private TimelineEffectPlaces.Written? builtWritten;
    // The document last checked whose only change beyond its looks is VFX events moved, and those events, shown with the next look update.
    private (TimelineDocument Document, ImmutableArray<TimelineEvent> Moved)? placing;
    // The clip a full preview was last built and shown for (TimelineSession.ClipKey); the Preview button marks it.
    private string? builtFor;
    // LiveLength of the previewed document, the built preview's changed length, kept for the document it was worked out for: the extras
    // are read at every step, and a cut document's length sums its parts. Documents don't change; another one is worked out again.
    private (TimelineDocument? Document, int? Frames) builtLength;

    /// <summary>The decoded motion Live's display was started on; null once forgotten.</summary>
    internal MotionClip? LiveDecoded => liveDecoded;

    /// <summary>The length in frames of the document the preview was built from; null for none.</summary>
    internal int? BuiltFrames => builtDocument?.Length;

    /// <summary>The frames the built preview plays (<see cref="PlayedFrames"/>); null for none.</summary>
    internal int? BuiltPlayedFrames => builtDocument is { } doc ? PlayedFrames(doc) : null;

    /// <summary>The face of the document the preview was built from; null for none or a clip's.</summary>
    internal TimelineFace? BuiltFace => builtDocument?.Face;

    /// <summary>The previewed document changed since its build in more than its looks, as last checked (<see cref="CheckStale"/>).</summary>
    internal bool PreviewStale => previewStale;

    /// <summary>A full preview was built and shown for <paramref name="loaded"/>'s clip since the window opened.</summary>
    internal bool BuiltOnce(AnimationTimelineSource loaded) => builtFor == TimelineSession.ClipKey(loaded);

    /// <summary>The window closes, or its workspace goes: no preview was built since it opened.</summary>
    internal void WindowClosed() => builtFor = null;

    /// <summary>
    /// The shown preview's own files and document (with <paramref name="face"/>, a face's preview with its face): with the rules' state and the
    /// mod, whether a built preview plays.
    /// </summary>
    internal bool HasBuilt(bool face) => previewBaseFiles != null && previewDocument != null && (!face || previewDocument.Face != null);

    /// <summary>The previewed document's changed length (<see cref="LiveLength"/>), kept for its document; null for none or unchanged.</summary>
    internal int? PreviewLength() => previewDocument is { } doc ? BuiltLength(doc) : null;

    private int? BuiltLength(TimelineDocument doc)
    {
        if (!ReferenceEquals(builtLength.Document, doc))
            builtLength = (doc, LiveLength(doc) is > 0 and var frames ? frames : null);
        return builtLength.Frames;
    }

    /// <summary>
    /// The content half of a preview's start for the GPose actor at <paramref name="index"/> (the rules' Prepare): the documents, looks,
    /// sounds and places it shows, and the game paths, which another actor previewing on the collection may hold. What the run's Build takes;
    /// else the refusal's text when it can't start. Reads only.
    /// </summary>
    internal (string? Refusal, PreviewPrepared? Prepared) Prepare(TimelineEditor current, AnimationTimelineSource loaded, ushort index)
    {
        var document = current.Document;
        var target = session.Fresh(loaded);
        var clip = target.Clip;
        TimelineDocument rest, shown;
        ImmutableDictionary<string, byte[]> added, lookFiles;
        ImmutableDictionary<string, TimelineEffectEdit> looks;
        ImmutableArray<AtchManipulation> placed;
        string manipulations;
        ImmutableDictionary<string, byte[]> lipSounds;
        var types = session.Animations!.PropTypes;
        try
        {
            if ((effectLooks.LookMissing(document) ?? soundFiles.SoundMissing(document) ?? soundFiles.SoundCutMissing(document)) is { } missing)
                throw new InvalidDataException(missing);
            // Effect looks point the effect's own path at an edited copy: the game may keep playing the clip's
            // loaded file, which names that path, and later look changes then show without building again.
            (rest, looks) = TimelineEffectLooks.Redirectable(document);
            lookFiles = TimelineEffectLooks.Redirected(looks, effectLooks.EffectBytes);
            // Looks that differ between events of one effect, sound changes and pins play from copies, as a save writes them.
            (shown, var used) = effectLooks.WithLooks(rest);
            var sounds = soundFiles.WithSoundCuts(soundFiles.WithSounds(shown, _ => TimelineSoundRoute.Copy), shown, soundFiles.SoundBytes);
            shown = sounds.Document;
            used.AddRange(sounds.Copies);
            // Lips made from sounds follow the audio the preview plays: taken here, as the build runs on a worker.
            lipSounds = LipSyncLinks.LipSounds(shown, sounds.Copies, null, soundFiles.SoundBytes);
            added = TimelineWindowViews.AddedFiles(shown, used);
            // Placed props show in place: their attach overrides for the actor's race ride in the preview's mod. A prop
            // whose attach point is still unknown is left out; this preview learns it (the shell's LearnProps).
            // Places as loaded are the mod's own overrides, which the collection applies already.
            var opened = session.Source?.Document;
            placed = document.Events.Concat(opened?.Events ?? []).Any(e => e.Place != null) && session.Playback.ActorRace(index) is { } race
                ? TimelinePropPlaces.Manipulations(document, [race],
                    r => session.AttachTable(r) ?? throw new InvalidDataException($"The game has no attach table for c{r:D4}."), types, skipUnlearned: true,
                    opened, session.Source?.ModAttachOverrides)
                : [];
            manipulations = placed.IsEmpty ? string.Empty : PenumbraMetaEncoder.Encode(placed);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            return (e.Message, null);
        }
        // Penumbra gives a collection one file per game path: another actor previewing this file there keeps it.
        // A bending prop's game prop slot files are built with the clip; the slot's skeleton stands for them.
        // A face over the body's build carries the body's files in its mod too (Underlay).
        var under = FaceOverUnderlay(target, shown) ? Underlay!.Files.Keys : [];
        string[] gamePaths = [clip.GamePath, .. added.Keys, .. lookFiles.Keys,
            .. shown.Events.IsDefault ? [] : shown.Events.Select(e => e.Source?.Slot).OfType<GearPropSlot>().Distinct().Select(s => GearPropSlots.SkeletonPath(s.Set)),
            .. under];
        if (session.Files?.Holder(target.Capture.CollectionId, gamePaths, session.WorkspaceId) is { } holder)
            return (PreviewFiles.Refusal(holder), null);
        return (null, new PreviewPrepared(index, document, target, rest, shown, added, lookFiles, looks, placed, manipulations, lipSounds, types, gamePaths));
    }

    /// <summary>The content half took <paramref name="prepared"/>'s game paths on the collection for this workspace, while <paramref name="held"/> says so (the rules' SetFiles).</summary>
    internal void HoldFiles(PreviewPrepared prepared, Func<bool> held) =>
        session.Files?.Set(session.WorkspaceId, session.ActorName(), prepared.Target.Capture.CollectionId, prepared.GamePaths, held);

    /// <summary>
    /// A build starts on <paramref name="document"/> (the shell's Build, on the framework thread): the preview shows it from now, with
    /// <paramref name="target"/>'s skeleton choice and <paramref name="rest"/>, its rest without the looks. The link tracks and where copied
    /// faces go are taken here, on the framework thread, as the build runs on a worker: what it builds with.
    /// </summary>
    internal (MotionLinkSet? Links, (bool IntoMod, AnimationDestination SaveTo) Faces) StartBuild(TimelineDocument document, AnimationTimelineSource target,
        SkeletonStandard? repair, TimelineDocument rest)
    {
        previewDocument = builtDocument = document;
        previewSkeleton = SkeletonChoice(target, repair);
        previewRest = rest;
        // Moves are worked out against the build's own timeline, once it plays.
        builtWritten = null;
        placing = null;
        var links = LiveLinks(document, session.Links);
        builtPrints = MotionLinks.Prints(document.Motion, links);
        builtFaces = facesChoice();
        return (links, builtFaces);
    }

    /// <summary>The build plays (the rules' Publish): its files, props and looks are the preview's now, and its clip is marked built.</summary>
    internal void Publish(BuildShown build)
    {
        previewBaseFiles = build.Files;
        previewManipulations = build.Manipulations;
        shownLooks = build.Looks;
        // Only the build's own file is written again: a face's, or one a face's body build lacks, isn't.
        builtWritten = build.Written is { } written && build.Files.ContainsKey(written.GamePath) ? written : null;
        // A move made while it was built is checked against it.
        staleChecked = null;
        builtFor = TimelineSession.ClipKey(build.Target);
        // A body build of its own replaces the body a face played over.
        if (!build.Target.Standalone && build.Document.Face == null)
            Underlay = null;
    }

    /// <summary>The body's built preview a face plays over (<see cref="TakeUnderlay"/>); null when none.</summary>
    internal PreviewUnderlay? Underlay { get; private set; }

    /// <summary>A body clip's build is shown, with its files, so a face can play over it (<see cref="TakeUnderlay"/>).</summary>
    internal bool BodyBuilt => previewBaseFiles != null && builtDocument is { Face: null, Expression: false };

    /// <summary>
    /// A face opens over the body's build, which plays on (the rules' HandOver): its files, the looks shown on it and its props are kept
    /// for the face's builds, under <paramref name="name"/>, the body clip's name, with the binding the game plays it on
    /// (<paramref name="fingerprint"/>) and its length (<paramref name="seconds"/>) for the play group. Nothing without a body build shown.
    /// </summary>
    internal void TakeUnderlay(string name, string fingerprint, float seconds)
    {
        if (!BodyBuilt)
            return;
        // A look whose effect can't be read any more leaves the looks out: the body still plays its build.
        ImmutableDictionary<string, byte[]> looks;
        try { looks = TimelineEffectLooks.Redirected(shownLooks, effectLooks.EffectBytes); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException) { looks = ImmutableDictionary<string, byte[]>.Empty; }
        Underlay = new PreviewUnderlay(previewBaseFiles!.SetItems(looks), previewManipulations, name, fingerprint, seconds);
    }

    /// <summary>The body a face played over is let go: a full stop, or another clip opened.</summary>
    internal void DropUnderlay() => Underlay = null;

    /// <summary>
    /// The files and props a face's build shows: <paramref name="files"/> over <paramref name="under"/>'s, the body's props only when the
    /// face places none of its own (the mod takes one set). Without a body under it, the face's own.
    /// </summary>
    internal static (ImmutableDictionary<string, byte[]> Files, string Manipulations) OverUnderlay(PreviewUnderlay? under,
        ImmutableDictionary<string, byte[]> files, string manipulations) =>
        under == null ? (files, manipulations)
            : (under.Files.SetItems(files), string.IsNullOrEmpty(manipulations) ? under.Manipulations : manipulations);

    /// <summary>
    /// A look update ended on its epoch (the rules' ShowLooks): <paramref name="looks"/> are shown, and with <paramref name="placed"/> the
    /// VFX events it moved: its files, rest and timeline are the preview's now.
    /// </summary>
    internal void ShowLooks(ImmutableDictionary<string, TimelineEffectEdit> looks, PlacesShown? placed)
    {
        shownLooks = looks;
        if (placed == null)
            return;
        previewBaseFiles = placed.Files;
        previewRest = placed.Rest;
        builtWritten = placed.Written;
        placing = null;
        staleChecked = null;
    }

    /// <summary>The previewed document and its skeleton choice are forgotten (the rules' ForgetDocument).</summary>
    internal void ForgetDocument()
    {
        previewDocument = null;
        previewSkeleton = null;
    }

    /// <summary>The previewed document is forgotten (the rules' DropDocument).</summary>
    internal void DropDocument() => previewDocument = null;

    /// <summary>What the preview was built with is forgotten (the rules' ForgetBuilt).</summary>
    internal void ForgetBuilt()
    {
        previewSkeleton = null;
        builtDocument = null;
        builtPrints = MotionLinks.NoPrints;
    }

    /// <summary>The preview shows the bone layers it was built with again (the rules' BackToBuilt): its document is checked anew.</summary>
    internal void BackToBuilt()
    {
        previewDocument = builtDocument;
        staleChecked = null;
    }

    /// <summary>The preview's files, props and looks are forgotten (the rules' ForgetLooks), with every check of them.</summary>
    internal void ForgetLooks()
    {
        previewBaseFiles = null;
        previewManipulations = string.Empty;
        previewRest = null;
        shownLooks = ImmutableDictionary<string, TimelineEffectEdit>.Empty;
        staleChecked = null;
        lookChecked = null;
        lookPending = null;
        previewStale = false;
        builtWritten = null;
        placing = null;
    }

    /// <summary>The document is compared with the preview again (the rules' ForgetStale).</summary>
    internal void ForgetStale() => staleChecked = null;

    /// <summary>A look update's job ended: the document's looks are checked again.</summary>
    internal void ForgetLookCheck() => lookChecked = null;

    /// <summary>Live's display was started on <paramref name="decoded"/>.</summary>
    internal void DisplayStarted(MotionClip decoded) => liveDecoded = decoded;

    /// <summary>The decoded motion is forgotten (the rules' ForgetMotion): the next one starts the display again.</summary>
    internal void ForgetMotion() => liveDecoded = null;

    /// <summary>Whether the looks go in beside a built preview's files: the rules say the preview shows (<paramref name="shows"/>) and it has its files and rest.</summary>
    internal bool Previewing(bool shows) => shows && previewBaseFiles != null && previewRest != null;

    /// <summary>
    /// Whether <paramref name="doc"/> changed since the build in more than its looks and its VFX events' places, once per document: only
    /// those changed, the preview shows the document once they are in (moved events by writing the built timeline again). Any sound change
    /// waits for Preview. Live over the preview (<paramref name="liveOver"/>) shows the bone layers and the bones left out too.
    /// </summary>
    internal void CheckStale(TimelineDocument doc, bool liveOver)
    {
        if (ReferenceEquals(doc, staleChecked))
            return;
        staleChecked = doc;
        var rest = TimelineEffectLooks.Redirectable(doc).Document;
        previewStale = !PreviewShows(rest, previewRest!, liveOver);
        placing = null;
        if (previewStale && builtWritten != null && TimelineEffectPlaces.Moves(rest, previewRest!) is { Moved.IsEmpty: false } moves &&
            PreviewShows(moves.Unmoved, previewRest!, liveOver))
        {
            previewStale = false;
            placing = (doc, moves.Moved);
        }
        if (!previewStale)
            previewDocument = doc;
    }

    /// <summary><paramref name="doc"/>'s looks were last shown or found unshowable.</summary>
    internal bool LooksChecked(TimelineDocument doc) => ReferenceEquals(doc, lookChecked);

    /// <summary>A look of <paramref name="doc"/>'s can't be shown yet (its effect not read).</summary>
    internal bool LookMissing(TimelineDocument doc) => effectLooks.LookMissing(doc) != null;

    /// <summary>
    /// Each look update redraws the character: an edit is shown once <paramref name="doc"/> stayed the same <see cref="LookSettleMs"/> to
    /// <paramref name="now"/> (ms of Environment.TickCount64). Then the update for <paramref name="actor"/>, with the preview's files when
    /// <paramref name="previewing"/>; nothing while it settles or when its looks are shown already; or the files' refusal.
    /// </summary>
    internal (LooksReload? Reload, string? Refusal) SettleLooks(TimelineDocument doc, bool previewing, ushort actor, long now)
    {
        if (!ReferenceEquals(doc, lookPending))
        {
            lookPending = doc;
            lookPendingAt = now;
            return (null, null);
        }
        if (now - lookPendingAt < LookSettleMs)
            return (null, null);
        lookChecked = doc;
        var looks = TimelineEffectLooks.Redirectable(doc).Looks;
        // VFX events moved since the build go in with the looks, in the built file written again.
        var moving = previewing && placing is { } pending && ReferenceEquals(pending.Document, doc) ? placing : null;
        if (TimelineEffectLooks.SameLooks(looks, shownLooks) && moving == null)
            return (null, null);
        ImmutableDictionary<string, byte[]> files;
        PlacesShown? placed = null;
        try
        {
            var baseFiles = previewing ? previewBaseFiles! : ImmutableDictionary<string, byte[]>.Empty;
            if (moving is { } move)
            {
                var written = builtWritten!;
                var document = TimelineEffectPlaces.Placed(written.Document, move.Moved);
                var file = baseFiles.TryGetValue(written.GamePath, out var built) ? built
                    : throw new InvalidDataException("The preview's animation file is missing. Press Preview again.");
                baseFiles = baseFiles.SetItem(written.GamePath, TimelineEffectPlaces.Rewrite(file, written, document));
                // The built rest with the moves: under Live over the preview the document's own rest has bone layers the build lacks.
                placed = new PlacesShown(baseFiles, TimelineEffectPlaces.Placed(previewRest!, move.Moved), written with { Document = document });
            }
            files = baseFiles.SetItems(TimelineEffectLooks.Redirected(looks, effectLooks.EffectBytes));
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            return (null, e.Message);
        }
        return (new LooksReload(actor, looks, files, previewing ? previewManipulations : string.Empty, placed), null);
    }

    /// <summary>
    /// Why the character doesn't show the document as it is: changed since the preview was built, the skeleton chosen
    /// otherwise, or with no preview, edits or a rebuild (the one picked for your race too) that only a build shows. Null when
    /// nothing waits. Live without a preview shows the bone layers itself, and the shell asks nothing then. The rules' state as the
    /// shell reads it: a preview or Live plays (<paramref name="shown"/>), Live is on (<paramref name="live"/>).
    /// </summary>
    internal string? PreviewNeeded(TimelineEditor current, AnimationTimelineSource loaded, SkeletonStandard? repair, bool shown, bool live)
    {
        var fresh = session.Fresh(loaded);
        if (shown && previewDocument != null && session.Preview.Active)
            // Live over the preview shows the links itself; the built file holds them as the preview took them.
            return StillShows(current.Document, fresh, repair, live) ? null : TimelineWindowViews.PreviewStale;
        // After a save the game plays the saved file, rebuilt or repaired as it was saved. Another race's motion plays only through a preview.
        return current.Dirty || fresh.Rebuild != null && fresh.BaseMotion == null || RaceLoads.NeedsPreview(fresh) ? TimelineWindowViews.PreviewNeeded : null;
    }

    /// <summary>
    /// The preview still shows <paramref name="doc"/>: the previewed document itself, built with <paramref name="fresh"/>'s skeleton choice, its
    /// links as the preview took them (Live over the preview, <paramref name="live"/>, shows the links itself), and its copied faces going where
    /// they go now.
    /// </summary>
    internal bool StillShows(TimelineDocument doc, AnimationTimelineSource fresh, SkeletonStandard? repair, bool live) =>
        ReferenceEquals(previewDocument, doc) && previewSkeleton == SkeletonChoice(fresh, repair) &&
        (live || !LinksStale(builtPrints, doc, session.Links)) && !FacesStale(builtFaces, facesChoice(), doc);

    /// <summary>
    /// What Live's display starts on for <paramref name="doc"/> on <paramref name="actor"/>, as the shell hands it to the port: over a built
    /// preview (<paramref name="over"/>, its binding and changed length) the built file; else the clip's own.
    /// </summary>
    internal DisplayArgs Display(TimelineDocument doc, AnimationTimelineSource fresh, ushort actor, (string Print, int? Frames)? over)
    {
        // Over a built preview the game plays the built file, on the skeleton the motion was decoded for, with nothing to
        // convert. That file holds the layers as they were built, so a copy always shows: the motion with the layers as they are now.
        // An expression's motion is its face's.
        var motion = fresh.MotionTarget;
        var links = LiveLinks(doc, session.Links);
        return over is { } built
            ? new DisplayArgs(built.Print, [], LiveLayers(doc), doc.ExcludedBones, doc.Cuts, LiveLength(doc),
                built.Frames is { } frames ? frames / (float)TimelineDocument.Fps : null, BaseDiffers: true, PlayedOn: null, PlayedTracks: default,
                SameRace: false, links, OwnTracks: default)
            // After a save the game plays either file until it reloads the clip: the one saved or the one before.
            : new DisplayArgs(motion.Clip.BindingFingerprint, [motion.FileFingerprint, motion.BaseFingerprint ?? string.Empty],
                LiveLayers(doc), doc.ExcludedBones, doc.Cuts, LiveLength(doc),
                // Edited again, the game plays the saved file, as long as the edit made it.
                motion.BaseMotion != null ? motion.Clip.Duration : null,
                // The game plays the clip's own file; a motion from Blender, a rebuild or the motion from before a save with layers
                // shows only in a copy, so layers turned off after that save show too.
                BaseDiffers: doc.Replacement != null || fresh.Rebuild != null || motion.BaseMotion != null,
                // A repair's copy goes onto the character's own skeleton by name, so bones the clip's skeleton lacks show too;
                // a rebuild's onto the clip's own, which the game converts for the character's race.
                PlayedOn: fresh.Rebuild is { Model: null } ? session.Playback.ActorSkeleton(actor) ?? fresh.Clip.Resolution!.Selected!.Skeleton
                    : fresh.Rebuild != null ? fresh.Clip.Resolution!.Selected!.Skeleton : null,
                PlayedTracks: fresh.Rebuild != null ? fresh.Clip.Resolution!.TrackBones : default,
                SameRace: fresh.Rebuild is { Model: null }, links,
                // A motion put in the clip's place may lack a track the clip's own file has: the game plays that file.
                OwnTracks: doc.Replacement != null && fresh.Rebuild == null ? motion.Clip.Resolution?.TrackBones ?? default : default);
    }

    /// <summary>
    /// The length Live plays the motion at: the document's when cut or stretched, else 0 for the clip's own. A face plays
    /// its own length once it changed.
    /// </summary>
    internal static int LiveLength(TimelineDocument doc) =>
        doc.Face is { } face ? face.LengthChanged || doc.Replacement != null ? face.Frames : 0
        : doc.Cut || doc.Stretched ? doc.Length : 0;

    /// <summary>
    /// The frames a build of <paramref name="doc"/> plays: a face its own length once it changed (an expression's timeline keeps its
    /// 150-frame bar), else the document's.
    /// </summary>
    internal static int PlayedFrames(TimelineDocument doc) => LiveLength(doc) is > 0 and var frames ? frames : doc.Length;

    /// <summary>The layers Live shows: a face's in the face's own frames (a still face's as one shape, as its bake applies them), a clip's as they are.</summary>
    internal static ImmutableArray<MotionLayer> LiveLayers(TimelineDocument doc) =>
        doc.Face is { } face ? TimelineFace.Played(doc.Motion, face) : doc.Motion;

    /// <summary>
    /// The partner tracks Live and the preview apply <paramref name="doc"/>'s link layers with: none for a face, whose links are never
    /// on, and none for a set without tracks, so a clip without links shows as it did before links (callers that ask
    /// <see cref="MotionLiveDisplay.Shows"/> without links still match).
    /// </summary>
    internal static MotionLinkSet? LiveLinks(TimelineDocument doc, MotionLinkSet links) => doc.Face != null || links.Tracks.IsEmpty ? null : links;

    /// <summary>
    /// Whether a preview built with the link prints <paramref name="built"/> no longer shows <paramref name="doc"/>'s links as
    /// <paramref name="links"/> has them: a link's partner track has other content, or a link turned on or off.
    /// </summary>
    internal static bool LinksStale(IReadOnlyDictionary<string, string> built, TimelineDocument doc, MotionLinkSet links) =>
        !MotionLinks.SamePrints(built, MotionLinks.Prints(doc.Motion, LiveLinks(doc, links)));

    /// <summary>
    /// Whether the character still shows <paramref name="rest"/> (the document's rest after looks and sound redirects) over the
    /// preview built from <paramref name="built"/>. With Live over the preview, Live shows the bone layers, the bones left out
    /// and the motion in place of the clip's (from Blender, or a still pose) itself; a new length or cut still needs a build.
    /// </summary>
    internal static bool PreviewShows(TimelineDocument rest, TimelineDocument built, bool live) =>
        TimelineEdits.Same(live ? rest with { Motion = built.Motion, ExcludedBones = built.ExcludedBones, Replacement = built.Replacement } : rest, built);

    /// <summary>
    /// Whether a preview built with <paramref name="built"/> shows <paramref name="doc"/>'s copied faces elsewhere than <paramref name="now"/> says:
    /// only a document with faces from a set or lips from sounds copies any, and the destination counts only into the mod.
    /// </summary>
    internal static bool FacesStale((bool IntoMod, AnimationDestination SaveTo) built, (bool IntoMod, AnimationDestination SaveTo) now, TimelineDocument doc) =>
        (built.IntoMod != now.IntoMod || now.IntoMod && built.SaveTo != now.SaveTo) &&
        !doc.Events.IsDefault && doc.Events.Any(ev => ev.LipsOf != null || !string.IsNullOrEmpty(ev.Pack));

    /// <summary>Whether a build of <paramref name="target"/> showing <paramref name="shown"/> is a face's that plays over the body's build (<see cref="Underlay"/>).</summary>
    internal bool FaceOverUnderlay(AnimationTimelineSource target, TimelineDocument shown) => Underlay != null && (target.Standalone || shown.Face != null);

    /// <summary>Whether <paramref name="loaded"/> is a face opened on its own, which plays through the carrier (<see cref="FaceCarrier"/>).</summary>
    internal static bool Carried(AnimationTimelineSource loaded) => !loaded.Standalone && loaded.Document?.Face != null;

    /// <summary>
    /// Whether a face opened on its own, built as <paramref name="built"/>, is built again to show as <paramref name="now"/>: its carrier plays
    /// a still face as a pose and a moving one over its length (<see cref="FaceCarrier.Build"/>), which Live's display can't change.
    /// </summary>
    internal static bool Retimed(TimelineFace? built, TimelineFace? now) =>
        built != null && now != null && (built.Still ? 0 : built.Frames) != (now.Still ? 0 : now.Frames);

    /// <summary>
    /// The face the game plays under Live for a face that is <paramref name="now"/>: the one the preview Live runs over was built with
    /// (<paramref name="built"/>), or with no build the face's own file, as long as it was when loaded. An expression's own timeline plays
    /// its file as it is, so Moves or a new length under Live showed none of the face's layers until a build (measured 2026-12-02).
    /// </summary>
    internal static TimelineFace? PlayedFace(bool overBuild, TimelineFace? built, TimelineFace? now) =>
        overBuild ? built : now == null ? null : now with { Frames = now.SourceFrames };

    /// <summary>The skeleton choice a preview of <paramref name="source"/> builds with: the rebuild's race and standard, and the repair.</summary>
    internal static (string? Model, SkeletonStandard? Standard, SkeletonStandard? Repair) SkeletonChoice(AnimationTimelineSource source, SkeletonStandard? repair) =>
        (source.Rebuild?.Model, source.Rebuild?.Target.Standard, repair);

    // What Live's display starts on, in the port's order: the binding and the ones it also accepts, the layers, the bones left out, the cuts
    // and the length, the saved file's length, whether the base differs, the skeleton and tracks it plays on, the same race, the links and
    // the clip's own tracks.
    internal readonly record struct DisplayArgs(string Print, IEnumerable<string> Also, ImmutableArray<MotionLayer> Layers, ImmutableArray<string> Excluded,
        MotionCuts? Cuts, int Length, float? SavedDuration, bool BaseDiffers, SkeletonDescription? PlayedOn, ImmutableArray<short> PlayedTracks, bool SameRace,
        MotionLinkSet? Links, ImmutableArray<short> OwnTracks);

    // What the build's job shows once the rules play it: its files and manipulations, the looks redirected, its clip, the document its
    // props start in and the prop types to learn.
    internal sealed record BuildShown(ImmutableDictionary<string, byte[]> Files, string Manipulations, ImmutableDictionary<string, TimelineEffectEdit> Looks,
        AnimationTimelineSource Target, TimelineDocument Document, PropAttachTypes Types, TimelineEffectPlaces.Written? Written = null);

    // What a preview's content half took for its build, on the framework thread before the build starts: the actor, the document and the
    // clip's latest, the document's rest without its looks and the one shown, the added and the look files, the looks, the props placed and
    // their manipulations, the lips' sounds, the prop types and the game paths held on the collection.
    internal sealed record PreviewPrepared(ushort Index, TimelineDocument Document, AnimationTimelineSource Target, TimelineDocument Rest, TimelineDocument Shown,
        ImmutableDictionary<string, byte[]> Added, ImmutableDictionary<string, byte[]> LookFiles, ImmutableDictionary<string, TimelineEffectEdit> Looks,
        ImmutableArray<AtchManipulation> Placed, string Manipulations, ImmutableDictionary<string, byte[]> LipSounds, PropAttachTypes Types, string[] GamePaths);

    // The body's built preview a face plays over: its files with the looks shown on it, its props' manipulations and the body clip's name; the
    // binding the game plays the body on and its length, which the play group follows while the face is open.
    internal sealed record PreviewUnderlay(ImmutableDictionary<string, byte[]> Files, string Manipulations, string Name, string Fingerprint, float Seconds);

    // A look update's actor, looks, files and manipulations, as the content settled them, and the VFX events it moves.
    internal sealed record LooksReload(ushort Actor, ImmutableDictionary<string, TimelineEffectEdit> Looks, ImmutableDictionary<string, byte[]> Files, string Manipulations,
        PlacesShown? Placed = null);

    // What a look update that moves VFX events leaves the preview once shown: its files without the looks, the built rest with the moves and
    // what its timeline was written from.
    internal sealed record PlacesShown(ImmutableDictionary<string, byte[]> Files, TimelineDocument Rest, TimelineEffectPlaces.Written Written);
}
